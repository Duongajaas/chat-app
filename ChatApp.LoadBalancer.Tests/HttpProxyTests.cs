using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ChatApp.LoadBalancer.Backends;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

public class HttpProxyTests
{
    [Fact]
    public async Task Requests_rotate_and_failed_backends_leave_and_rejoin()
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var b = await TestBackend.StartAsync("b");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address), ("b", b.Address)]);
        Assert.Equal(["a", "b", "a", "b"], [await lb.InstanceAsync(), await lb.InstanceAsync(), await lb.InstanceAsync(), await lb.InstanceAsync()]);

        a.HealthStatus = 503;
        await TestBalancer.Eventually(() => lb.Pool.Backends[0].Health == HealthState.Unhealthy);
        for (var i = 0; i < 4; i++) Assert.Equal("b", await lb.InstanceAsync());
        Assert.Equal(HttpStatusCode.OK, (await lb.Client.GetAsync("/lb/health/ready")).StatusCode);

        b.HealthStatus = 503;
        await TestBalancer.Eventually(() => !lb.Pool.HasAvailable);
        var down = await lb.Client.GetAsync("/api/x");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.NotNull(down.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await lb.Client.GetAsync("/lb/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await lb.Client.GetAsync("/lb/health/live")).StatusCode);
        await TestBalancer.Eventually(() => lb.Logs.Any(l => l.Contains("shared PostgreSQL/Redis")));

        a.HealthStatus = b.HealthStatus = 200;
        await TestBalancer.Eventually(() => lb.Pool.Backends.All(x => x.Health == HealthState.Healthy));
        Assert.NotEqual(await lb.InstanceAsync(), await lb.InstanceAsync());
    }

    [Fact]
    public async Task Headers_query_and_cookies_are_preserved_and_spoofed_ones_replaced()
    {
        IHeaderDictionary? seen = null;
        string? target = null;
        await using var a = await TestBackend.StartAsync("a", app => app.MapGet("/api/echo/{**rest}", (HttpContext c) =>
        {
            seen = new HeaderDictionary(c.Request.Headers.ToDictionary()); // Kestrel tái sử dụng object gốc.
            target = c.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
            c.Response.Headers.Append("Set-Cookie", "one=1; Path=/");
            c.Response.Headers.Append("Set-Cookie", "two=2; Expires=Wed, 21 Oct 2026 07:28:00 GMT");
            c.Response.Headers.ContentDisposition = "attachment; filename=\"a, b.txt\"";
            c.Response.Headers.Connection = "X-Internal";
            c.Response.Headers["X-Internal"] = "secret";
            return Results.Text("ok", statusCode: 418);
        }));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(lb.Public + "api/echo/a%2Fb?q=%2B+x&q=2&empty=",
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token");
        request.Headers.Add("Cookie", "keep=1; CHAT_LB_AFFINITY=x; other=2");
        request.Headers.Add("X-Forwarded-For", "6.6.6.6");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Real-IP", "6.6.6.6");
        request.Headers.Add("Connection", "X-Hop");
        request.Headers.Add("X-Hop", "1");
        request.Headers.Add("X-Custom", "kept");
        request.Headers.Host = "chat.example";
        using var response = await lb.Client.SendAsync(request);

        Assert.Equal("/api/echo/a%2Fb?q=%2B+x&q=2&empty=", target);
        Assert.Equal("Bearer token", seen!.Authorization);
        Assert.Equal("keep=1; other=2", seen.Cookie);
        Assert.Equal("127.0.0.1", seen["X-Forwarded-For"]);
        Assert.Equal("http", seen["X-Forwarded-Proto"]);
        Assert.Equal("chat.example", seen["X-Forwarded-Host"]);
        Assert.Equal("chat.example", seen.Host);
        Assert.Equal("kept", seen["X-Custom"]);
        Assert.False(seen.ContainsKey("X-Hop"));
        Assert.False(seen.ContainsKey("X-Real-IP"));

        Assert.Equal(418, (int)response.StatusCode);
        Assert.Equal(2, response.Headers.GetValues("Set-Cookie").Count());
        Assert.Equal("attachment; filename=\"a, b.txt\"", response.Content.Headers.NonValidated["Content-Disposition"].ToString());
        Assert.False(response.Headers.Contains("X-Internal"));
        Assert.Equal("lb-test", response.Headers.GetValues("X-LB-Node").Single());
    }

    [Theory]
    [InlineData("GET")] [InlineData("POST")] [InlineData("PUT")] [InlineData("PATCH")] [InlineData("DELETE")] [InlineData("OPTIONS")] [InlineData("HEAD")]
    public async Task Every_method_reaches_the_backend_once(string method)
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        using var response = await lb.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/m"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([$"{method} /api/m"], a.Requests);
    }

    [Fact]
    public async Task Large_upload_and_download_are_streamed_intact()
    {
        var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        await using var a = await TestBackend.StartAsync("a", app =>
        {
            app.MapPost("/api/files/upload", async (HttpRequest r) => Convert.ToHexString(await SHA256.HashDataAsync(r.Body)));
            app.MapGet("/api/file", () => Results.Bytes(data, "image/png", "x.png"));
        });
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)], new() { ["BodyLimits:/api/files/upload"] = "4000000" });
        var hash = Convert.ToHexString(SHA256.HashData(data));
        using var known = await lb.Client.PostAsync("/api/files/upload", new ByteArrayContent(data));
        Assert.Equal(hash, await known.Content.ReadAsStringAsync());
        using var chunked = new HttpRequestMessage(HttpMethod.Post, "/api/files/upload") { Content = new ByteArrayContent(data) };
        chunked.Headers.TransferEncodingChunked = true;
        Assert.Equal(hash, await (await lb.Client.SendAsync(chunked)).Content.ReadAsStringAsync());
        Assert.Equal(data, await lb.Client.GetByteArrayAsync("/api/file"));
        await lb.IdleAsync();
        Assert.Equal(data.Length * 2, lb.Pool.Backends[0].BytesSent);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Oversized_bodies_get_413_without_blaming_the_backend(bool chunked)
    {
        await using var a = await TestBackend.StartAsync("a", app => app.MapPost("/api/post", async (HttpRequest r) => { await r.Body.CopyToAsync(Stream.Null); return "ok"; }));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)], new() { ["DefaultMaxBodyBytes"] = "1000", ["CircuitBreaker:FailureThreshold"] = "1" });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/post") { Content = new ByteArrayContent(new byte[5000]) };
        request.Headers.TransferEncodingChunked = chunked;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await lb.Client.SendAsync(request)).StatusCode);
        await lb.IdleAsync();
        Assert.Equal(CircuitState.Closed, lb.Pool.Backends[0].Breaker.State);
        Assert.Equal(0, lb.Pool.Backends[0].Failed);
    }

    [Fact]
    public async Task Server_sent_events_arrive_before_the_response_ends()
    {
        var next = new SemaphoreSlim(0);
        await using var a = await TestBackend.StartAsync("a", app => app.MapGet("/api/events", async (HttpContext c) =>
        {
            c.Response.ContentType = "text/event-stream";
            await c.Response.Body.FlushAsync();
            for (var i = 0; i < 2; i++) { await next.WaitAsync(c.RequestAborted); await c.Response.WriteAsync($"data: {i}\n\n"); }
            await next.WaitAsync(c.RequestAborted);
        }));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        // Header phải tới ngay cả khi backend chưa gửi sự kiện nào.
        using var response = await lb.Client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        for (var i = 0; i < 2; i++)
        {
            next.Release();
            Assert.Equal($"data: {i}", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await reader.ReadLineAsync();
        }
        next.Release();
        Assert.Null(await reader.ReadLineAsync());
    }

    [Fact]
    public async Task Slow_backend_gives_504_and_a_stream_that_keeps_moving_is_not_cut()
    {
        await using var a = await TestBackend.StartAsync("a", app =>
        {
            app.MapGet("/api/hang", (HttpContext c) => Task.Delay(Timeout.Infinite, c.RequestAborted));
            app.MapGet("/api/drip", async (HttpContext c) => { for (var i = 0; i < 10; i++) { await c.Response.WriteAsync("x"); await c.Response.Body.FlushAsync(); await Task.Delay(150); } });
        });
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)],
            new() { ["Timeouts:ResponseHeadersSeconds"] = "0.7", ["Timeouts:StreamIdleSeconds"] = "0.7" });
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await lb.Client.GetAsync("/api/hang")).StatusCode);
        Assert.Single(a.Requests); // Timeout không được retry.
        Assert.Equal("xxxxxxxxxx", await lb.Client.GetStringAsync("/api/drip")); // Tổng 1.5s, dài hơn timeout.
        await lb.IdleAsync();
    }

    [Fact]
    public async Task Client_disconnect_cancels_the_backend_request_and_is_not_a_backend_failure()
    {
        var entered = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        await using var a = await TestBackend.StartAsync("a", app => app.MapGet("/api/hang", async (HttpContext c) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, c.RequestAborted); } finally { cancelled.SetResult(); }
        }));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)], new() { ["CircuitBreaker:FailureThreshold"] = "1" });
        using var abort = new CancellationTokenSource();
        var pending = lb.Client.GetAsync("/api/hang", abort.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, lb.Pool.Backends[0].ActiveHttp);
        abort.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await lb.IdleAsync();
        Assert.Equal(CircuitState.Closed, lb.Pool.Backends[0].Breaker.State);
        Assert.Equal(0, lb.Pool.Backends[0].Failed);
    }

    [Fact]
    public async Task Truncated_backend_response_aborts_the_client_connection()
    {
        await using var a = await TestBackend.StartAsync("a", app => app.MapGet("/api/cut", async (HttpContext c) =>
        {
            c.Response.ContentLength = 100;
            await c.Response.WriteAsync("partial");
            await c.Response.Body.FlushAsync();
            c.Abort();
        }));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        await Assert.ThrowsAnyAsync<Exception>(() => lb.Client.GetStringAsync("/api/cut"));
        await lb.IdleAsync();
        Assert.Equal(1, lb.Pool.Backends[0].Failed);
    }

    /// <summary>
    /// Mô phỏng SSH tunnel còn sống nhưng API phía sau đã chết: kết nối được chấp nhận, request được
    /// nhận trọn vẹn, rồi bị đóng mà không có response. Health check vẫn trả 200.
    /// </summary>
    private sealed class DeadTunnel : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public string Address => "http://" + _listener.LocalEndpoint;
        public DeadTunnel() { _listener.Start(); _ = AcceptAsync(); }
        private async Task AcceptAsync()
        {
            try { while (true) _ = HandleAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException) { }
        }
        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var text = "";
                var buffer = new byte[4096];
                while (!text.Contains("\r\n\r\n") || (text.Contains("body=") && !text.EndsWith("END")))
                {
                    var read = await client.GetStream().ReadAsync(buffer);
                    if (read == 0) return;
                    text += Encoding.ASCII.GetString(buffer, 0, read);
                    if (!text.StartsWith("GET /health/ready") || !text.EndsWith("\r\n\r\n")) continue;
                    await client.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                    text = "";
                }
                Interlocked.Increment(ref _requests);
            }
        }
        public void Dispose() => _listener.Stop();
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task Writes_are_never_sent_twice_when_the_connection_drops(bool withBody)
    {
        using var dead = new DeadTunnel();
        await using var good = await TestBackend.StartAsync("good");
        await using var lb = await TestBalancer.StartAsync([("a-dead", dead.Address), ("good", good.Address)]);
        using var response = await lb.Client.PostAsync("/api/messages", withBody ? new StringContent("body=1 END") : null);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(1, dead.Requests);
        Assert.Empty(good.Requests);
        await lb.IdleAsync();
    }

    [Fact]
    public async Task Reads_move_to_another_backend_and_the_breaker_isolates_the_dead_one()
    {
        using var dead = new DeadTunnel();
        await using var good = await TestBackend.StartAsync("good");
        await using var lb = await TestBalancer.StartAsync([("a-dead", dead.Address), ("good", good.Address)],
            new() { ["CircuitBreaker:FailureThreshold"] = "2", ["CircuitBreaker:CooldownSeconds"] = "60" });
        for (var i = 0; i < 10; i++) Assert.Equal("good", await lb.InstanceAsync());
        Assert.Equal(CircuitState.Open, lb.Pool.Backends[0].Breaker.State);
        Assert.Equal(2, lb.Pool.Backends[0].TotalRequests);
        await lb.IdleAsync();
    }

    [Fact]
    public async Task Connection_refused_gives_502_when_no_other_backend_exists()
    {
        await using var lb = await TestBalancer.StartAsync([("a", "http://127.0.0.1:1")], expectHealthy: 0);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await lb.Client.GetAsync("/api/x")).StatusCode);
        // Ép health thành tốt để request thật sự gặp cổng đóng trước khi health check kịp phát hiện lại.
        lb.Pool.Backends[0].Health = HealthState.Healthy;
        lb.Pool.Backends[0].ConsecutiveFailures = -1000;
        Assert.Equal(HttpStatusCode.BadGateway, (await lb.Client.PostAsync("/api/x", null)).StatusCode);
    }

    [Theory] [InlineData(400)] [InlineData(401)] [InlineData(404)] [InlineData(500)] [InlineData(503)]
    public async Task Application_errors_pass_through_and_do_not_open_the_breaker(int status)
    {
        await using var a = await TestBackend.StartAsync("a", app => app.MapGet("/api/e", () => Results.StatusCode(status)));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)], new() { ["CircuitBreaker:FailureThreshold"] = "1" });
        for (var i = 0; i < 3; i++) Assert.Equal(status, (int)(await lb.Client.GetAsync("/api/e")).StatusCode);
        Assert.Equal(3, a.Requests.Count);
    }

    [Theory]
    [InlineData("GET http://169.254.169.254/api/latest HTTP/1.1\r\nHost: 169.254.169.254\r\nConnection: close\r\n\r\n", "a")]
    [InlineData("GET /api/@evil.example/ HTTP/1.1\r\nHost: evil.example\r\nConnection: close\r\n\r\n", "a")]
    [InlineData("GET /api/../lb/status HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n", "404")]
    public async Task Client_cannot_choose_the_destination(string raw, string expected)
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, lb.Public.Port);
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(raw));
        var response = await new StreamReader(tcp.GetStream()).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if (expected == "404") { Assert.StartsWith("HTTP/1.1 404", response); Assert.Empty(a.Requests); }
        else Assert.Contains("X-Server-Instance: a", response);
    }
}

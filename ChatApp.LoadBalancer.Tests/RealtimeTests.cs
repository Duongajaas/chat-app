using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using ChatApp.LoadBalancer.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

public class RealtimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly AffinityOptions Affinity = new() { Key = TestBalancer.AffinityKey };

    // ---------- WebSocket thuần ----------

    private static Uri WsUri(TestBalancer lb, string path = "/hubs/ws") => new UriBuilder(new Uri(lb.Public, path)) { Scheme = "ws" }.Uri;

    private static async Task<(TestBackend Backend, TestBalancer Lb, ClientWebSocket Client, WebSocket Server, TaskCompletionSource Release)> OpenAsync()
    {
        var accepted = new TaskCompletionSource<WebSocket>();
        var release = new TaskCompletionSource();
        var backend = await TestBackend.StartAsync("a", app => app.Map("/hubs/ws", async (HttpContext c) =>
        {
            accepted.SetResult(await c.WebSockets.AcceptWebSocketAsync("chat.v2"));
            await release.Task;
        }));
        var lb = await TestBalancer.StartAsync([("a", backend.Address)]);
        var client = new ClientWebSocket();
        client.Options.AddSubProtocol("chat.v1");
        client.Options.AddSubProtocol("chat.v2");
        await client.ConnectAsync(WsUri(lb), CancellationToken.None).WaitAsync(Limit);
        return (backend, lb, client, await accepted.Task.WaitAsync(Limit), release);
    }

    private static async Task<(byte[] Data, WebSocketMessageType Type)> ReadMessageAsync(WebSocket socket)
    {
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).AsTask().WaitAsync(Limit);
            data.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return (data.ToArray(), part.MessageType);
        }
    }

    [Fact]
    public async Task Websocket_relays_text_binary_and_fragments_both_ways()
    {
        var (backend, lb, client, server, release) = await OpenAsync();
        await using (backend) await using (lb) using (client)
        {
            Assert.Equal("chat.v2", client.SubProtocol);
            Assert.Equal((1L, 0L), (lb.Pool.Backends[0].ActiveWebSockets, lb.Pool.Backends[0].ActiveHttp));
            var binary = RandomNumberGenerator.GetBytes(200_000);
            foreach (var (from, to) in new (WebSocket, WebSocket)[] { (client, server), (server, client) })
            {
                await from.SendAsync("xin chào 👋"u8.ToArray(), WebSocketMessageType.Text, true, default);
                var text = await ReadMessageAsync(to);
                Assert.Equal(("xin chào 👋", WebSocketMessageType.Text), (Encoding.UTF8.GetString(text.Data), text.Type));

                await from.SendAsync(binary, WebSocketMessageType.Binary, true, default);
                var received = await ReadMessageAsync(to);
                Assert.Equal(WebSocketMessageType.Binary, received.Type);
                Assert.Equal(binary, received.Data);

                // Mảnh đầu phải tới nơi trước khi message kết thúc.
                await from.SendAsync("mot "u8.ToArray(), WebSocketMessageType.Text, false, default);
                var part = await to.ReceiveAsync(new byte[100].AsMemory(), default).AsTask().WaitAsync(Limit);
                Assert.Equal((4, false), (part.Count, part.EndOfMessage));
                await from.SendAsync("hai"u8.ToArray(), WebSocketMessageType.Text, true, default);
                Assert.Equal("hai"u8.ToArray(), (await ReadMessageAsync(to)).Data);
            }
            release.SetResult();
        }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task Close_handshake_carries_status_and_reason(bool clientCloses)
    {
        var (backend, lb, client, server, release) = await OpenAsync();
        await using (backend) await using (lb) using (client)
        {
            var (first, second) = clientCloses ? ((WebSocket)client, server) : (server, client);
            var closing = first.CloseAsync((WebSocketCloseStatus)4001, "bye", default);
            var seen = await second.ReceiveAsync(new byte[10].AsMemory(), default).AsTask().WaitAsync(Limit);
            Assert.Equal(WebSocketMessageType.Close, seen.MessageType);
            Assert.Equal((4001, "bye"), ((int)second.CloseStatus!, second.CloseStatusDescription));
            await second.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
            await closing.WaitAsync(Limit);
            await lb.IdleAsync();
            release.SetResult();
        }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task Abrupt_disconnect_releases_the_other_side(bool clientDies)
    {
        var (backend, lb, client, server, release) = await OpenAsync();
        await using (backend) await using (lb) using (client)
        {
            var (dead, alive) = clientDies ? ((WebSocket)client, server) : (server, client);
            var receiving = alive.ReceiveAsync(new byte[10].AsMemory(), default).AsTask();
            dead.Abort();
            Assert.Equal(WebSocketMessageType.Close, (await receiving.WaitAsync(Limit)).MessageType);
            Assert.NotEqual(WebSocketCloseStatus.NormalClosure, alive.CloseStatus);
            await lb.IdleAsync();
            release.SetResult();
        }
    }

    [Fact]
    public async Task Shutdown_tells_websocket_clients_to_go_elsewhere()
    {
        var (backend, lb, client, _, release) = await OpenAsync();
        await using (backend) await using (lb) using (client)
        {
            var receiving = client.ReceiveAsync(new byte[10].AsMemory(), default).AsTask();
            var stopping = lb.StopAsync();
            Assert.Equal(WebSocketMessageType.Close, (await receiving.WaitAsync(Limit)).MessageType);
            Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, client.CloseStatus);
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
            await stopping.WaitAsync(Limit);
            release.SetResult();
        }
    }

    [Fact]
    public async Task Rejected_upgrade_returns_the_backend_status_and_secrets_stay_out_of_logs()
    {
        await using var a = await TestBackend.StartAsync("a", app => app.Map("/hubs/ws", () => Results.Unauthorized()));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        using var client = new ClientWebSocket();
        client.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(WsUri(lb, "/hubs/ws?access_token=SECRET-JWT"), default));
        Assert.Equal(HttpStatusCode.Unauthorized, client.HttpStatusCode);
        await lb.Client.GetAsync("/hubs/none?access_token=SECRET-JWT");
        await lb.IdleAsync();
        Assert.NotEmpty(lb.Logs);
        Assert.DoesNotContain(lb.Logs, l => l.Contains("SECRET-JWT"));
    }

    // ---------- Cookie affinity ----------

    private static async Task<(string Instance, string? Cookie)> NegotiateAsync(TestBalancer lb, string? cookie = null, string query = "")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hubs/chat/negotiate" + query);
        if (cookie != null) request.Headers.Add("Cookie", "CHAT_LB_AFFINITY=" + cookie);
        using var response = await lb.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var set = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Single() : null;
        return (response.Headers.GetValues("X-Server-Instance").Single(), set?.Split(';')[0]["CHAT_LB_AFFINITY=".Length..]);
    }

    [Fact]
    public async Task Affinity_sticks_works_across_balancers_and_rejects_forgery()
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var b = await TestBackend.StartAsync("b");
        var backends = new[] { ("a", a.Address), ("b", b.Address) };
        await using var lb1 = await TestBalancer.StartAsync(backends);
        await using var lb2 = await TestBalancer.StartAsync(backends);
        var (instance, cookie) = await NegotiateAsync(lb1);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal((instance, null), await NegotiateAsync(lb1, cookie));
            Assert.Equal((instance, null), await NegotiateAsync(lb2, cookie));
        }
        // /api không dùng affinity.
        Assert.NotEqual(await lb1.InstanceAsync(), await lb1.InstanceAsync());

        var other = instance == "a" ? "b" : "a";
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes(other)).TrimEnd('=') + cookie![cookie.IndexOf('.')..];
        foreach (var bad in new[] { forged, cookie + "x", "garbage", "a.b.c", "..", new string('x', 600) })
            Assert.NotNull((await NegotiateAsync(lb1, bad)).Cookie);
    }

    [Fact]
    public void Expired_or_foreign_cookies_are_not_accepted()
    {
        var pool = AlgorithmTests.Pool(Algorithms.AlgorithmKind.RoundRobin, 1);
        var affinity = new SessionAffinity(pool, null!, TimeProvider.System);
        Assert.Equal("b0", affinity.Read(affinity.Create("b0", Affinity), Affinity)?.BackendId);
        Assert.Null(affinity.Read(affinity.Create("b0", new AffinityOptions { Key = Affinity.Key, LifetimeMinutes = -1 }), Affinity));
        Assert.Null(affinity.Read(affinity.Create("b0", new AffinityOptions { Key = new string('z', 32) }), Affinity));
    }

    [Fact]
    public async Task Affinity_leaves_a_dead_backend_and_respects_draining()
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var b = await TestBackend.StartAsync("b");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address), ("b", b.Address)]);
        string cookie;
        do { var next = await NegotiateAsync(lb); cookie = next.Cookie!; if (next.Instance == "a") break; } while (true);

        lb.Reload(("Backends:a:Draining", "true"));
        Assert.Equal("a", (await NegotiateAsync(lb, cookie, "?id=existing")).Instance); // Phiên cũ vẫn được phục vụ.
        Assert.Equal("b", (await NegotiateAsync(lb, cookie)).Instance);                 // Phiên mới sang nơi khác.
        lb.Reload(("Backends:a:Draining", "false"));
        Assert.Equal("a", (await NegotiateAsync(lb, cookie)).Instance);

        a.HealthStatus = 500;
        await TestBalancer.Eventually(() => lb.Pool.Backends[0].Health == HealthState.Unhealthy);
        var moved = await NegotiateAsync(lb, cookie);
        Assert.Equal("b", moved.Instance);
        Assert.NotNull(moved.Cookie);
    }

    // ---------- SignalR thật ----------

    private sealed class EchoHub : Hub
    {
        public string Echo(string text) => text;
        public Task<string> Instance() => Task.FromResult(Context.GetHttpContext()!.Connection.LocalPort.ToString());
    }

    private static Task<TestBackend> HubBackend(string name, int port = 0) =>
        TestBackend.StartAsync(name, app => app.MapHub<EchoHub>("/hubs/chat"), s => s.AddSignalR(), port);

    [Theory]
    [InlineData(HttpTransportType.WebSockets)] [InlineData(HttpTransportType.ServerSentEvents)] [InlineData(HttpTransportType.LongPolling)]
    public async Task Signalr_works_on_every_transport(HttpTransportType transport)
    {
        await using var a = await HubBackend("a");
        await using var b = await HubBackend("b");
        await using var c = await HubBackend("c");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address), ("b", b.Address), ("c", c.Address)]);
        // Round robin + nhiều request mỗi phiên: thiếu sticky thì gần như chắc chắn thất bại.
        for (var i = 0; i < 4; i++)
        {
            await using var hub = new HubConnectionBuilder().WithUrl(new Uri(lb.Public, "/hubs/chat"), transport).Build();
            await hub.StartAsync().WaitAsync(Limit);
            for (var n = 0; n < 5; n++) Assert.Equal($"tin {n}", await hub.InvokeAsync<string>("Echo", $"tin {n}").WaitAsync(Limit));
            await hub.StopAsync().WaitAsync(Limit);
        }
        await lb.IdleAsync();
        Assert.All(lb.Pool.Backends, x => Assert.True(x.TotalRequests + x.TotalWebSockets > 0));
    }

    [Fact]
    public async Task Signalr_reconnects_to_a_healthy_backend_after_a_crash()
    {
        var servers = new Dictionary<string, TestBackend> { ["a"] = await HubBackend("a"), ["b"] = await HubBackend("b") };
        await using var lb = await TestBalancer.StartAsync(servers.Select(s => (s.Key, s.Value.Address)));
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(lb.Public, "/hubs/chat"))
            .WithAutomaticReconnect(Enumerable.Repeat(TimeSpan.FromMilliseconds(200), 50).ToArray()).Build();
        var reconnected = Channel.CreateUnbounded<string?>();
        hub.Reconnected += id => { reconnected.Writer.TryWrite(id); return Task.CompletedTask; };
        await hub.StartAsync();
        var port = int.Parse(await hub.InvokeAsync<string>("Instance"));
        var (victim, survivor) = servers["a"].Port == port ? ("a", "b") : ("b", "a");
        await servers[victim].DisposeAsync();
        await reconnected.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(servers[survivor].Port.ToString(), await hub.InvokeAsync<string>("Instance"));

        // Backend trở lại trên đúng địa chỉ cũ thì được đưa vào pool.
        await using var back = await HubBackend(victim, port);
        await TestBalancer.Eventually(() => lb.Pool.Backends.All(x => x.Health == HealthState.Healthy));
        await hub.StopAsync();
        await servers[survivor].DisposeAsync();
    }
}

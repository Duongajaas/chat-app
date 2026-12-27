using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using ChatApp.LoadBalancer.Configuration;
using ChatApp.LoadBalancer.Failover;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

public class FailoverTests
{
    private const string Vip = "/subscriptions/s/resourceGroups/g/providers/Microsoft.Network/publicIPAddresses/vip";
    private static string Nic(string node) => $"/subscriptions/s/resourceGroups/g/providers/Microsoft.Network/networkInterfaces/{node}";
    private static string IpConfig(string node) => Nic(node) + "/ipConfigurations/vip";

    private static FailoverOptions Options(string self, string peer) => new()
    { VipUrl = "http://192.0.2.1", PublicIpId = Vip, IpConfigId = IpConfig(self), PeerIpConfigId = IpConfig(peer), FailureThreshold = 3 };

    private static FailoverMonitor Monitor(IVirtualIp ip, string self, string peer, Func<bool>? ready = null) =>
        new(ip, Options(self, peer), ready ?? (() => true), new HttpMessageInvoker(new FakeAzure("lb1")), NullLogger<FailoverMonitor>.Instance);

    private static async Task Steps(FailoverMonitor monitor, int count, string? node = null)
    {
        for (var i = 0; i < count; i++) await monitor.StepAsync(node, default);
    }

    [Fact]
    public async Task Standby_takes_the_ip_after_the_threshold_and_not_before()
    {
        var azure = new FakeAzure("lb1");
        var standby = Monitor(azure.Ip("lb2", "lb1"), "lb2", "lb1");
        await Steps(standby, 1, "lb1");
        Assert.Equal("Standby", standby.State);
        await Steps(standby, 2);
        await Steps(standby, 1, "lb1"); // Một lần thành công xóa bộ đếm lỗi.
        await Steps(standby, 2);
        Assert.Equal("lb1", azure.Holder);
        await Steps(standby, 1);
        Assert.Equal("lb2", azure.Holder);
        Assert.Equal("Active", standby.State);
    }

    [Fact]
    public async Task Holder_does_nothing_and_an_unready_standby_does_not_take_over()
    {
        var azure = new FakeAzure("lb1");
        var holder = Monitor(azure.Ip("lb1", "lb2"), "lb1", "lb2");
        var unready = Monitor(azure.Ip("lb2", "lb1"), "lb2", "lb1", () => false);
        await Steps(holder, 1, "lb1");
        await Steps(unready, 1, "lb1");
        await Steps(holder, 50);
        await Steps(unready, 50);
        Assert.Equal("lb1", azure.Holder);
        Assert.Equal(0, azure.Writes);
    }

    [Fact]
    public async Task Old_holder_does_not_steal_the_ip_back_while_it_is_moving()
    {
        var azure = new FakeAzure("lb1");
        var old = Monitor(azure.Ip("lb1", "lb2"), "lb1", "lb2");
        await Steps(old, 1, "lb1");
        await Steps(old, 2);
        azure.Holder = "lb2";
        await Steps(old, 10);
        Assert.Equal("lb2", azure.Holder);
        // Sau khi đã thấy lb2 hoạt động thì nó lại là máy dự phòng bình thường.
        await Steps(old, 1, "lb2");
        await Steps(old, 3);
        Assert.Equal("lb1", azure.Holder);
    }

    [Fact]
    public async Task Never_healthy_vip_is_taken_only_after_a_long_wait()
    {
        var azure = new FakeAzure("lb1");
        var standby = Monitor(azure.Ip("lb2", "lb1"), "lb2", "lb1");
        await Steps(standby, 29);
        Assert.Equal("lb1", azure.Holder);
        await Steps(standby, 1);
        Assert.Equal("lb2", azure.Holder);
    }

    [Fact]
    public async Task Move_interrupted_halfway_is_completed_later()
    {
        var azure = new FakeAzure("lb1") { FailWritesTo = "lb2" };
        var standby = Monitor(azure.Ip("lb2", "lb1"), "lb2", "lb1");
        await Steps(standby, 1, "lb1");
        await Steps(standby, 3);
        Assert.Null(azure.Holder);
        Assert.Contains("500", standby.LastError);
        Assert.DoesNotContain("secret-detail", standby.LastError);
        azure.FailWritesTo = null;
        await Steps(standby, 4);
        Assert.Equal("lb2", azure.Holder);
        Assert.Null(standby.LastError);
    }

    [Fact]
    public async Task Ip_attached_to_something_unexpected_is_left_alone()
    {
        var azure = new FakeAzure("other");
        var standby = Monitor(azure.Ip("lb2", "lb1"), "lb2", "lb1");
        await Steps(standby, 40);
        Assert.Equal("other", azure.Holder);
        Assert.Contains("unexpected", standby.LastError);
    }

    [Fact]
    public async Task Azure_client_keeps_other_nic_settings_and_waits_for_completion()
    {
        var azure = new FakeAzure("lb1") { SlowReads = 2 };
        await azure.Ip("lb2", "lb1").TakeAsync(IpConfig("lb1"), default);
        Assert.Equal("lb2", azure.Holder);
        Assert.Equal(2, azure.Writes);
        Assert.All(azure.Bodies, b =>
        {
            Assert.Equal("keep", (string?)b["properties"]!["networkSecurityGroup"]!["id"]);
            Assert.Equal("ssh-ip", (string?)b["properties"]!["ipConfigurations"]![0]!["properties"]!["publicIPAddress"]!["id"]);
        });
        Assert.Equal(1, azure.TokenRequests);
    }

    [Fact]
    public async Task Two_real_balancers_fail_over_when_the_active_one_stops()
    {
        await using var backend = await TestBackend.StartAsync("a");
        await using var lb1 = await TestBalancer.StartAsync([("a", backend.Address)], new() { ["NodeId"] = "lb1" });
        await using var lb2 = await TestBalancer.StartAsync([("a", backend.Address)], new() { ["NodeId"] = "lb2" });
        var azure = new FakeAzure("lb1");
        // Đóng vai mạng Azure: request tới IP chung đi tới LB đang giữ nó.
        using var network = new HttpMessageInvoker(new VipHandler(() => azure.Holder switch { "lb1" => lb1.Public, "lb2" => lb2.Public, _ => null }));
        var options = Options("lb2", "lb1");
        options.IntervalSeconds = 0.05;
        using var monitor = new FailoverMonitor(azure.Ip("lb2", "lb1"), options, () => lb2.Pool.HasAvailable, network, NullLogger<FailoverMonitor>.Instance);
        await monitor.StartAsync(default);
        await TestBalancer.Eventually(() => monitor.State == "Standby");
        await lb1.StopAsync();
        await TestBalancer.Eventually(() => azure.Holder == "lb2" && monitor.State == "Active");
        await monitor.StopAsync(default);
    }

    [Fact]
    public async Task Https_serves_api_and_websocket_and_http_only_redirects()
    {
        var directory = Directory.CreateTempSubdirectory("lb-tls-");
        try
        {
            string cert = Path.Combine(directory.FullName, "cert.pem"), key = Path.Combine(directory.FullName, "key.pem");
            var challenge = Directory.CreateDirectory(Path.Combine(directory.FullName, ".well-known", "acme-challenge"));
            await File.WriteAllTextAsync(Path.Combine(challenge.FullName, "tok_en-1"), "answer");
            var time = new ManualTime();
            var tls = new TlsCertificate(new HttpsOptions { Listen = "https://127.0.0.1:0", CertificatePath = cert, KeyPath = key }, time, NullLogger<TlsCertificate>.Instance);
            Assert.False(tls.IsUsable); // Chưa có file thì chưa sẵn sàng, nhưng không ném lỗi.
            WriteCertificate(cert, key);
            time.Now += TimeSpan.FromMinutes(1);
            Assert.True(tls.IsUsable);
            var first = tls.Current;
            WriteCertificate(cert, key);
            time.Now += TimeSpan.FromMinutes(1);
            Assert.NotSame(first, tls.Current);

            await using var a = await TestBackend.StartAsync("a", app =>
            {
                app.MapGet("/api/scheme", (HttpRequest r) => r.Headers["X-Forwarded-Proto"].ToString());
                app.Map("/hubs/echo", async (HttpContext c) =>
                {
                    using var socket = await c.WebSockets.AcceptWebSocketAsync();
                    var buffer = new byte[64];
                    var got = await socket.ReceiveAsync(buffer, c.RequestAborted);
                    await socket.SendAsync(buffer.AsMemory(0, got.Count), WebSocketMessageType.Text, true, c.RequestAborted);
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, c.RequestAborted);
                });
            });
            await using var lb = await TestBalancer.StartAsync([("a", a.Address)], new()
            { ["Https:Listen"] = "https://127.0.0.1:0", ["Https:CertificatePath"] = cert, ["Https:KeyPath"] = key, ["Https:AcmeRoot"] = directory.FullName });

            using var redirect = await lb.Client.GetAsync("/api/x%2Fy?q=1");
            Assert.Equal(HttpStatusCode.PermanentRedirect, redirect.StatusCode);
            Assert.StartsWith("https://127.0.0.1", redirect.Headers.Location!.OriginalString);
            Assert.EndsWith("/api/x%2Fy?q=1", redirect.Headers.Location!.OriginalString);
            Assert.Empty(a.Requests);
            Assert.Equal(HttpStatusCode.OK, (await lb.Client.GetAsync("/lb/health/ready")).StatusCode);
            Assert.Equal("answer", await lb.Client.GetStringAsync("/.well-known/acme-challenge/tok_en-1"));
            Assert.Equal(HttpStatusCode.NotFound, (await lb.Client.GetAsync("/.well-known/acme-challenge/..%2F..%2Fkey.pem")).StatusCode);

            using var secure = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } });
            Assert.Equal("https", await secure.GetStringAsync(new Uri(lb.Https!, "/api/scheme")));
            using var client = new ClientWebSocket();
            client.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(new UriBuilder(new Uri(lb.Https!, "/hubs/echo")) { Scheme = "wss" }.Uri, limit.Token);
            await client.SendAsync("hi"u8.ToArray(), WebSocketMessageType.Text, true, limit.Token);
            var reply = new byte[16];
            Assert.Equal(2, (await client.ReceiveAsync(reply, limit.Token)).Count);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Missing_certificate_makes_the_balancer_unready_but_keeps_http_alive()
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)], new()
        { ["Https:Listen"] = "https://127.0.0.1:0", ["Https:CertificatePath"] = "missing.pem", ["Https:KeyPath"] = "missing.key" });
        Assert.Equal(HttpStatusCode.OK, (await lb.Client.GetAsync("/lb/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await lb.Client.GetAsync("/lb/health/ready")).StatusCode);
    }

    private static void WriteCertificate(string cert, string key)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllText(cert, certificate.ExportCertificatePem());
        File.WriteAllText(key, rsa.ExportPkcs8PrivateKeyPem());
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class VipHandler(Func<Uri?> target) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(new SocketsHttpHandler { UseProxy = false });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new Uri(target() ?? throw new HttpRequestException("detached"), request.RequestUri!.PathAndQuery);
            return _inner.SendAsync(request, ct);
        }
        protected override void Dispose(bool disposing) => _inner.Dispose();
    }

    /// <summary>Giả lập phần Azure REST API được dùng, kể cả ETag và việc cập nhật chưa xong ngay.</summary>
    private sealed class FakeAzure(string? holder) : HttpMessageHandler
    {
        private int _version, _pending;
        public volatile string? Holder = holder;
        public string? FailWritesTo;
        public int SlowReads, Writes, TokenRequests;
        public List<JsonNode> Bodies { get; } = [];

        public AzureVirtualIp Ip(string self, string peer) => new(new HttpMessageInvoker(this), Options(self, peer), TimeProvider.System);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "169.254.169.254")
            {
                Assert.Equal("true", request.Headers.GetValues("Metadata").Single());
                TokenRequests++;
                return Json(new JsonObject { ["access_token"] = "t", ["expires_in"] = "86400" });
            }
            Assert.Equal("Bearer t", request.Headers.Authorization!.ToString());
            var path = request.RequestUri.AbsolutePath;
            if (path == Vip)
                return Json(new JsonObject { ["properties"] = Holder == null ? new JsonObject() : new JsonObject { ["ipConfiguration"] = new JsonObject { ["id"] = IpConfig(Holder) } } });

            var node = path.Split('/')[^1];
            if (request.Method == HttpMethod.Get) return Json(NicBody(node, _pending-- > 0 ? "Updating" : "Succeeded"));
            if (node == FailWritesTo)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = JsonContent.Create(new { error = new { code = "Broken", message = "secret-detail" } }) };
            var body = (await request.Content!.ReadFromJsonAsync<JsonNode>(ct))!;
            if (request.Headers.GetValues("If-Match").Single() != Etag) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed) { Content = new StringContent("") };
            var attach = body["properties"]!["ipConfigurations"]![1]!["properties"]!["publicIPAddress"] != null;
            if (attach && Holder != null) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("") };
            Holder = attach ? node : null;
            Bodies.Add(body);
            (_version, Writes, _pending) = (_version + 1, Writes + 1, SlowReads);
            return Json(NicBody(node, "Updating"));
        }

        private string Etag => $"W/\"{_version}\"";

        private JsonObject NicBody(string node, string state)
        {
            var vip = new JsonObject { ["privateIPAddress"] = "172.16.0.5" };
            if (Holder == node) vip["publicIPAddress"] = new JsonObject { ["id"] = Vip };
            return new JsonObject
            {
                ["id"] = Nic(node), ["etag"] = Etag,
                ["properties"] = new JsonObject
                {
                    ["provisioningState"] = state,
                    ["networkSecurityGroup"] = new JsonObject { ["id"] = "keep" },
                    ["ipConfigurations"] = new JsonArray(
                        new JsonObject { ["id"] = Nic(node) + "/ipConfigurations/main", ["properties"] = new JsonObject { ["publicIPAddress"] = new JsonObject { ["id"] = "ssh-ip" } } },
                        new JsonObject { ["id"] = IpConfig(node), ["properties"] = vip })
                }
            };
        }

        private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}

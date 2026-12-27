using System.Net;
using System.Text.Json;
using ChatApp.LoadBalancer.Algorithms;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

public class OperationsTests
{
    [Fact]
    public async Task Status_is_only_served_on_the_admin_port()
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        await lb.InstanceAsync();
        using var spoofed = new HttpRequestMessage(HttpMethod.Get, "/lb/status");
        spoofed.Headers.Host = lb.Admin.Authority;
        Assert.Equal(HttpStatusCode.NotFound, (await lb.Client.SendAsync(spoofed)).StatusCode);
        using var status = JsonDocument.Parse(await lb.Client.GetStringAsync(new Uri(lb.Admin, "/lb/status")));
        var backend = status.RootElement.GetProperty("backends")[0];
        Assert.Equal("Healthy", backend.GetProperty("health").GetString());
        Assert.Equal(1, backend.GetProperty("totalRequests").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, (await lb.Client.GetAsync(new Uri(lb.Admin, "/api/x"))).StatusCode);
    }

    [Fact]
    public async Task Reload_applies_valid_settings_and_keeps_the_old_ones_when_invalid()
    {
        await using var a = await TestBackend.StartAsync("a");
        await using var b = await TestBackend.StartAsync("b");
        await using var lb = await TestBalancer.StartAsync([("a", a.Address), ("b", b.Address)]);
        await lb.InstanceAsync();
        lb.Reload(("Algorithm", "WeightedRoundRobin"), ("Backends:a:Weight", "3"), ("Backends:b:Weight", "1"));
        Assert.Equal(1, lb.Pool.Backends.Sum(x => x.TotalRequests)); // Thống kê không mất khi reload.
        var picked = new List<string>();
        for (var i = 0; i < 8; i++) picked.Add(await lb.InstanceAsync());
        Assert.Equal(6, picked.Count(x => x == "a"));

        lb.Reload(("Backends:a:Weight", "-5"));
        Assert.Equal(3, lb.Pool.Backends[0].Weight);
        Assert.Contains(lb.Logs, l => l.Contains("Rejected new configuration"));
        lb.Reload(("Backends:a:Weight", "1"), ("Backends:a:Draining", "true"));
        for (var i = 0; i < 4; i++) Assert.Equal("b", await lb.InstanceAsync());
    }

    [Fact]
    public async Task Broken_runtime_file_is_ignored_until_it_is_fixed()
    {
        var directory = Directory.CreateTempSubdirectory("lb-test-");
        try
        {
            var file = Path.Combine(directory.FullName, "loadbalancer.json");
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LoadBalancer:NodeId"] = "n", ["LoadBalancer:Affinity:Key"] = TestBalancer.AffinityKey, ["LoadBalancer:Backends:a:Address"] = "http://127.0.0.1:9001"
            });
            configuration.AddJsonFile(file, optional: true, reloadOnChange: true);
            using var settings = new SettingsStore(configuration, NullLogger<SettingsStore>.Instance);
            Assert.Equal(AlgorithmKind.LeastConnections, settings.Current.Algorithm);
            await File.WriteAllTextAsync(file, """{ "LoadBalancer": { "Algorithm": "Random" } }""");
            await TestBalancer.Eventually(() => settings.Current.Algorithm == AlgorithmKind.Random);
            await File.WriteAllTextAsync(file, "{ broken");
            await Task.Delay(1000); // Không có sự kiện nào để chờ: chỉ cần xác nhận không có gì thay đổi.
            Assert.Equal(AlgorithmKind.Random, settings.Current.Algorithm);
            await File.WriteAllTextAsync(file, """{ "LoadBalancer": { "Algorithm": "RoundRobin" } }""");
            await TestBalancer.Eventually(() => settings.Current.Algorithm == AlgorithmKind.RoundRobin);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Shutdown_lets_a_running_request_finish()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var a = await TestBackend.StartAsync("a", app => app.MapGet("/api/slow", async () => { entered.SetResult(); await release.Task; return "done"; }));
        await using var lb = await TestBalancer.StartAsync([("a", a.Address)]);
        var pending = lb.Client.GetStringAsync("/api/slow");
        await entered.Task;
        var stopping = lb.StopAsync();
        await Task.Delay(200);
        Assert.False(stopping.IsCompleted);
        release.SetResult();
        Assert.Equal("done", await pending);
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Static_site_serves_the_spa_with_nginx_equivalent_rules()
    {
        var root = Directory.CreateTempSubdirectory("lb-site-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "assets"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "index.html"), "<html>spa</html>");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "assets", "app-123.js"), "js");
            await using var a = await TestBackend.StartAsync("a");
            await using (var lb = await TestBalancer.StartAsync([("a", a.Address)], new() { ["StaticRoot"] = root.FullName, ["StaticContentSecurityPolicy"] = "default-src 'self'" }))
            {
                foreach (var path in new[] { "/", "/index.html", "/chat/123" })
                {
                    using var page = await lb.Client.GetAsync(path);
                    Assert.Equal("<html>spa</html>", await page.Content.ReadAsStringAsync());
                    Assert.True(page.Headers.CacheControl!.NoStore);
                    Assert.Equal("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
                }
                using var asset = await lb.Client.GetAsync("/assets/app-123.js");
                Assert.Equal("text/javascript", asset.Content.Headers.ContentType!.MediaType);
                Assert.Contains("immutable", asset.Headers.CacheControl!.ToString());
                Assert.Equal(HttpStatusCode.NotFound, (await lb.Client.GetAsync("/assets/missing.js")).StatusCode);
                Assert.Empty(a.Requests);
            }
            await using var bare = await TestBalancer.StartAsync([("a", a.Address)]);
            Assert.Equal(HttpStatusCode.NotFound, (await bare.Client.GetAsync("/")).StatusCode);
        }
        finally { root.Delete(true); }
    }
}

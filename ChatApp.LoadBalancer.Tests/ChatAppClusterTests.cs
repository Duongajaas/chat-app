using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ChatApp.DTOs;
using ChatApp.Models;
using ChatApp.Options;
using ChatApp.Services;
using ChatApp.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

/// <summary>Báo Skip kèm lý do khi thiếu PostgreSQL/Redis, thay vì thất bại hoặc im lặng bỏ qua.</summary>
public sealed class ClusterTheoryAttribute : TheoryAttribute
{
    public ClusterTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("CHATAPP_TEST_POSTGRES") == null || Environment.GetEnvironmentVariable("CHATAPP_TEST_REDIS") == null)
            Skip = "Set CHATAPP_TEST_POSTGRES and CHATAPP_TEST_REDIS to run the real ChatApp cluster.";
    }
}

/// <summary>Hai API ChatApp thật và một worker, dùng chung PostgreSQL + Redis, phía sau load balancer.</summary>
public class ChatAppClusterTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private const string Key = "integration-test-only-signing-key-0123456789";
    private static string Token(User user) => new TokenService(Microsoft.Extensions.Options.Options.Create(
        new JwtOptions { SecretKey = Key, Issuer = "tests", Audience = "tests" })).GenerateAccessToken(user, user.Id).Token;

    private static (WebApplicationFactory<global::Program> Factory, string Address) StartChatApp(string database, string prefix, string role)
    {
        var factory = new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseUrls("http://127.0.0.1:0"); // Cổng TCP thật, vì load balancer đi qua mạng.
            builder.ConfigureLogging(log => log.ClearProviders());
            builder.UseSetting("Redis:Enabled", "true");
            builder.UseSetting("Redis:ChannelPrefix", prefix);
            builder.UseSetting("ConnectionStrings:Redis", Environment.GetEnvironmentVariable("CHATAPP_TEST_REDIS"));
            builder.UseSetting("Runtime:Role", role);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = database,
                ["Jwt:SecretKey"] = Key, ["Jwt:Issuer"] = "tests", ["Jwt:Audience"] = "tests",
                ["Cors:AllowedOrigins:0"] = "https://localhost"
            }));
        });
        factory.UseKestrel();
        factory.StartServer();
        return (factory, factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    [ClusterTheory]
    [InlineData(HttpTransportType.WebSockets)] [InlineData(HttpTransportType.LongPolling)]
    public async Task Two_users_on_different_backends_chat_in_realtime(HttpTransportType transport)
    {
        var fixture = new PostgresFixture();
        await fixture.InitializeAsync();
        try
        {
            var users = Enumerable.Range(0, 2).Select(_ => new User { Username = Guid.NewGuid().ToString("N"), FullName = "Integration" }).ToArray();
            await using (var db = fixture.Open())
            {
                db.Users.AddRange(users);
                db.RefreshTokens.AddRange(users.Select(u => new RefreshToken { UserId = u.Id, FamilyId = u.Id, TokenHash = Guid.NewGuid().ToString(), ExpiresAt = DateTime.UtcNow.AddDays(1) }));
                await db.SaveChangesAsync();
            }
            var prefix = "chatapp-test-" + Guid.NewGuid().ToString("N");
            var (api1, address1) = StartChatApp(fixture.ConnectionString, prefix, "api");
            var (api2, address2) = StartChatApp(fixture.ConnectionString, prefix, "api");
            var (worker, _) = StartChatApp(fixture.ConnectionString, prefix, "worker");
            await using var d1 = api1; await using var d2 = api2; await using var d3 = worker;
            await using var lb = await TestBalancer.StartAsync([("api1", address1), ("api2", address2)],
                new() { ["Algorithm"] = "LeastConnections", ["HealthCheck:IntervalSeconds"] = "2", ["HealthCheck:TimeoutSeconds"] = "1.9" });

            var hubs = new List<HubConnection>();
            var received = Channel.CreateUnbounded<MessageResponse>();
            for (var i = 0; i < 2; i++)
            {
                var user = users[i];
                var hub = new HubConnectionBuilder().WithUrl(new Uri(lb.Public, "/hubs/chat"), o =>
                { o.Transports = transport; o.AccessTokenProvider = () => Task.FromResult<string?>(Token(user)); }).Build();
                hubs.Add(hub);
                if (i == 1) hub.On<MessageResponse>("ReceiveMessage", m => received.Writer.TryWrite(m));
                await hub.StartAsync();
            }
            if (transport == HttpTransportType.WebSockets)
                Assert.All(lb.Pool.Backends, b => Assert.Equal(1, b.ActiveWebSockets)); // Mỗi người một backend.

            using var sender = new HttpClient { BaseAddress = lb.Public };
            sender.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(users[0]));
            sender.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var direct = await sender.PostAsJsonAsync("/api/conversations/direct", new { otherUserId = users[1].Id });
            direct.EnsureSuccessStatusCode();
            var room = (await direct.Content.ReadFromJsonAsync<ConversationSummaryResponse>(Json))!.Id;
            for (var n = 0; n < 4; n++)
            {
                var sent = await sender.PostAsJsonAsync($"/api/conversations/{room}/messages", new { clientMessageId = Guid.NewGuid(), content = $"tin {n} 👋" });
                sent.EnsureSuccessStatusCode();
                Assert.Equal($"tin {n} 👋", (await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15))).Content);
            }
            foreach (var hub in hubs) await hub.DisposeAsync();
            await lb.IdleAsync();
            Assert.All(lb.Pool.Backends, b => Assert.True(b.Succeeded > 0));
        }
        finally { await fixture.DisposeAsync(); }
    }
}

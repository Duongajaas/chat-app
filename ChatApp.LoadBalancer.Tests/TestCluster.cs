using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ChatApp.LoadBalancer.Tests;

/// <summary>Backend Kestrel thật trên cổng ngẫu nhiên.</summary>
public sealed class TestBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string Address { get; private set; } = "";
    public volatile int HealthStatus = 200;
    public ConcurrentQueue<string> Requests { get; } = new();

    private TestBackend(WebApplication app) => _app = app;

    public static async Task<TestBackend> StartAsync(string name, Action<WebApplication>? map = null, Action<IServiceCollection>? services = null, int port = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => { k.Listen(IPAddress.Loopback, port); k.Limits.MaxRequestBodySize = null; });
        services?.Invoke(builder.Services);
        var app = builder.Build();
        var self = new TestBackend(app);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/health/ready") { context.Response.StatusCode = self.HealthStatus; return; }
            self.Requests.Enqueue($"{context.Request.Method} {context.Request.Path}");
            context.Response.Headers["X-Server-Instance"] = name;
            await next(context);
        });
        app.UseWebSockets();
        app.UseRouting();
        map?.Invoke(app);
        app.MapFallback(() => name);
        await app.StartAsync();
        self.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return self;
    }

    public int Port => new Uri(Address).Port;
    public async ValueTask DisposeAsync()
    {
        using var now = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await _app.StopAsync(now.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }
}

/// <summary>Load balancer thật chạy trong process của test, với cấu hình nằm hoàn toàn trong bộ nhớ.</summary>
public sealed class TestBalancer : IAsyncDisposable
{
    public const string AffinityKey = "load-balancer-tests-only-key-0123456789";
    private readonly WebApplication _app;
    private readonly IConfigurationRoot _configuration;
    public ConcurrentQueue<string> Logs { get; }
    public Uri Public { get; }
    public Uri Admin { get; }
    public Uri? Https { get; }
    public HttpClient Client { get; }
    public BackendPool Pool => _app.Services.GetRequiredService<BackendPool>();
    public SettingsStore Settings => _app.Services.GetRequiredService<SettingsStore>();

    private TestBalancer(WebApplication app, IConfigurationRoot configuration, ConcurrentQueue<string> logs)
    {
        (_app, _configuration, Logs) = (app, configuration, logs);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
        (Public, Admin, Https) = (new Uri(addresses[0]), new Uri(addresses[1]), addresses.Length > 2 ? new Uri(addresses[2]) : null);
        Client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) { BaseAddress = Public };
    }

    /// <summary>Khởi động và chờ tới khi số backend healthy đúng như mong đợi.</summary>
    public static async Task<TestBalancer> StartAsync(IEnumerable<(string Id, string Address)> backends, Dictionary<string, string?>? overrides = null, int? expectHealthy = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["LoadBalancer:NodeId"] = "lb-test",
            ["LoadBalancer:Listen"] = "http://127.0.0.1:0",
            ["LoadBalancer:AdminListen"] = "http://127.0.0.1:0",
            ["LoadBalancer:Algorithm"] = "RoundRobin",
            ["LoadBalancer:HealthCheck:IntervalSeconds"] = "0.1",
            ["LoadBalancer:HealthCheck:TimeoutSeconds"] = "0.09",
            ["LoadBalancer:Affinity:Key"] = AffinityKey,
            // Client .NET không coi 127.0.0.1 là an toàn như trình duyệt nên sẽ không gửi cookie Secure.
            ["LoadBalancer:Affinity:SecureCookie"] = "false",
            ["LoadBalancer:Timeouts:CloseSeconds"] = "3",
            ["LoadBalancer:Timeouts:ShutdownSeconds"] = "5"
        };
        var list = backends.ToList();
        foreach (var (id, address) in list) values[$"LoadBalancer:Backends:{id}:Address"] = address;
        foreach (var (key, value) in overrides ?? []) values["LoadBalancer:" + key] = value;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(values);
        var logs = new ConcurrentQueue<string>();
        builder.Logging.ClearProviders().AddProvider(new QueueLogger(logs)).SetMinimumLevel(LogLevel.Trace);
        var app = LoadBalancerApp.Build(builder);
        await app.StartAsync();
        var balancer = new TestBalancer(app, builder.Configuration, logs);
        await Eventually(() => balancer.Pool.Backends.Count(b => b.Health == HealthState.Healthy) == (expectHealthy ?? list.Count));
        return balancer;
    }

    public void Reload(params (string Key, string? Value)[] changes)
    {
        foreach (var (key, value) in changes) _configuration["LoadBalancer:" + key] = value;
        _configuration.Reload();
    }

    public Task StopAsync() => _app.StopAsync();

    public async Task<string> InstanceAsync(string path = "/api/x")
    {
        using var response = await Client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-Server-Instance").Single();
    }

    /// <summary>Chờ theo điều kiện thay vì sleep cố định.</summary>
    public static async Task Eventually(Func<bool> condition, int seconds = 10)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > seconds) throw new TimeoutException("Condition was not reached.");
            await Task.Delay(10);
        }
    }

    public Task IdleAsync() => Eventually(() => Pool.Backends.All(b => b.Load == 0));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }

    private sealed class QueueLogger(ConcurrentQueue<string> logs) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}

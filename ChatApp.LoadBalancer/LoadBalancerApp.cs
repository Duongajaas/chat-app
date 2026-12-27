using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Serialization;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using ChatApp.LoadBalancer.Failover;
using ChatApp.LoadBalancer.Proxy;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace ChatApp.LoadBalancer;

public static class LoadBalancerApp
{
    private static readonly object AdminMarker = new();

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var startup = SettingsStore.Load(builder.Configuration);
        LoadBalancerOptions.TryParseEndpoint(startup.Listen, out var publicEndpoint);
        LoadBalancerOptions.TryParseEndpoint(startup.AdminListen, out var adminEndpoint);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxConcurrentConnections = startup.MaxConnections;
            kestrel.Limits.MaxConcurrentUpgradedConnections = startup.MaxConnections;
            // Latin1 ở cả hai chặng giữ nguyên từng byte của header có ký tự ngoài ASCII.
            kestrel.RequestHeaderEncodingSelector = _ => Encoding.Latin1;
            kestrel.ResponseHeaderEncodingSelector = _ => Encoding.Latin1;
            kestrel.Listen(publicEndpoint);
            // Đánh dấu kết nối vào cổng quản trị. Client không thể giả dấu này bằng header.
            kestrel.Listen(adminEndpoint, listen => listen.Use(next => connection =>
            {
                connection.Items[AdminMarker] = true;
                return next(connection);
            }));
            if (startup.Https.Enabled)
            {
                LoadBalancerOptions.TryParseEndpoint(startup.Https.Listen, out var httpsEndpoint, "https");
                kestrel.Listen(httpsEndpoint, listen =>
                {
                    // Giống nginx hiện tại. HTTP/2 sẽ đưa WebSocket qua một đường khác chưa được kiểm thử.
                    listen.Protocols = HttpProtocols.Http1;
                    var certificate = listen.ApplicationServices.GetRequiredService<TlsCertificate>();
                    listen.UseHttps(new TlsHandshakeCallbackOptions
                    {
                        OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions
                        {
                            ServerCertificateContext = certificate.Current ?? throw new AuthenticationException("No TLS certificate is loaded."),
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        })
                    });
                });
            }
        });
        // Log mặc định của ASP.NET Core in cả query string, nơi SignalR đặt access_token.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(startup.Timeouts.ShutdownSeconds));

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<SettingsStore>();
        builder.Services.AddSingleton<BackendPool>();
        builder.Services.AddSingleton<SessionAffinity>();
        builder.Services.AddSingleton<HttpProxy>();
        builder.Services.AddSingleton<WebSocketProxy>();
        builder.Services.AddHostedService<HealthChecker>();
        builder.Services.AddSingleton(startup.Https);
        builder.Services.AddSingleton<TlsCertificate>();
        if (startup.Failover.Enabled)
        {
            builder.Services.AddSingleton(services => new FailoverMonitor(
                new AzureVirtualIp(DirectClient(), startup.Failover, services.GetRequiredService<TimeProvider>()),
                startup.Failover, () => IsReady(services), DirectClient(), services.GetRequiredService<ILogger<FailoverMonitor>>()));
            builder.Services.AddHostedService(services => services.GetRequiredService<FailoverMonitor>());
        }
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var app = builder.Build();
        var settings = app.Services.GetRequiredService<SettingsStore>();
        var pool = app.Services.GetRequiredService<BackendPool>();
        var http = app.Services.GetRequiredService<HttpProxy>();
        var webSockets = app.Services.GetRequiredService<WebSocketProxy>();
        var startedAt = DateTimeOffset.UtcNow;

        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            context.Response.Headers["X-LB-Node"] = startup.NodeId;
            if (context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(AdminMarker) == true)
            {
                if (path == "/lb/status") await context.Response.WriteAsJsonAsync(Status(settings.Current, pool, startedAt, app.Services));
                else context.Response.StatusCode = StatusCodes.Status404NotFound;
            }
            else if (path == "/lb/health/live") context.Response.StatusCode = StatusCodes.Status200OK;
            else if (path == "/lb/health/ready")
                context.Response.StatusCode = IsReady(app.Services) && !app.Lifetime.ApplicationStopping.IsCancellationRequested
                    ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
            else if (path.StartsWithSegments("/lb")) context.Response.StatusCode = StatusCodes.Status404NotFound;
            else if (startup.Https.Enabled && !context.Request.IsHttps)
            {
                if (path.StartsWithSegments("/.well-known/acme-challenge", out var token)) await SendAcmeAnswerAsync(context, startup.Https.AcmeRoot, token);
                else RedirectToHttps(context, startup.Https);
            }
            else if (path.StartsWithSegments("/hubs"))
            {
                // Đúng cho cả WebSocket trên HTTP/2, vốn không dùng header Upgrade.
                if (context.WebSockets.IsWebSocketRequest) await webSockets.ForwardAsync(context);
                else await http.ForwardAsync(context, isHub: true);
            }
            else if (path.StartsWithSegments("/api")) await http.ForwardAsync(context, isHub: false);
            else await next(context);
        });
        app.UseStaticSite(startup);
        return app;
    }

    private static HttpMessageInvoker DirectClient() => new(new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10), ActivityHeadersPropagator = null });

    /// <summary>Phục vụ được người dùng: có backend và, nếu bật HTTPS, có chứng chỉ còn hạn.</summary>
    private static bool IsReady(IServiceProvider services) =>
        services.GetRequiredService<BackendPool>().HasAvailable
        && (!services.GetRequiredService<HttpsOptions>().Enabled || services.GetRequiredService<TlsCertificate>().IsUsable);

    private static void RedirectToHttps(HttpContext context, HttpsOptions https)
    {
        var port = new Uri(https.Listen).Port;
        var host = context.Request.Host.Host + (port == 443 ? "" : ":" + port);
        // 308 giữ nguyên phương thức và body, khác với 301.
        context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        context.Response.Headers.Location = $"https://{host}{context.Request.Path.ToUriComponent()}{context.Request.QueryString}";
    }

    private static Task SendAcmeAnswerAsync(HttpContext context, string root, PathString token)
    {
        var name = token.Value?.TrimStart('/') ?? "";
        var file = Path.Combine(root, ".well-known", "acme-challenge", name);
        // Token chỉ gồm các ký tự base64url, nên tên hợp lệ không thể trỏ ra ngoài thư mục.
        if (root != "" && name != "" && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && File.Exists(file))
            return context.Response.SendFileAsync(Path.GetFullPath(file));
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private static object Status(LoadBalancerOptions settings, BackendPool pool, DateTimeOffset startedAt, IServiceProvider services) => new
    {
        node = settings.NodeId,
        algorithm = settings.Algorithm,
        startedAt,
        ready = IsReady(services),
        certificateExpiresAt = settings.Https.Enabled ? services.GetRequiredService<TlsCertificate>().ExpiresAt : null,
        failover = services.GetService<FailoverMonitor>() is { } f ? new { f.State, f.LastError, f.LastTakeoverAt } : null,
        backends = pool.Backends.Select(b => new
        {
            b.Id, b.Address, b.Weight, b.Enabled, b.Draining,
            health = b.Health, b.HealthChangedAt, b.LastCheckAt, b.LastCheckMs, b.LastCheckError, b.ConsecutiveFailures, b.ConsecutiveSuccesses,
            circuit = b.Breaker.State,
            b.ActiveHttp, b.ActiveWebSockets, b.TotalRequests, b.TotalWebSockets, b.Succeeded, b.Failed,
            b.BytesSent, b.BytesReceived, b.AverageResponseMs, b.LastResponseMs
        })
    };
}

using System.Diagnostics;
using System.Net;
using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Backends;

public sealed class HealthChecker(BackendPool pool, SettingsStore settings, ILogger<HealthChecker> logger) : BackgroundService
{
    private const int MaxParallelChecks = 8;
    private bool _allBusy;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Pool kết nối riêng để health check không phải xếp hàng sau traffic thật.
        using var client = new HttpMessageInvoker(new SocketsHttpHandler
        { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ActivityHeadersPropagator = null });
        try
        {
            while (true)
            {
                var started = Stopwatch.GetTimestamp();
                // Chờ cả vòng xong mới bắt đầu vòng mới nên các vòng không chồng nhau. Kết quả của từng
                // backend được ghi ngay khi có, không phải chờ backend chậm.
                await Parallel.ForEachAsync(pool.Backends.Where(b => b.Enabled),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxParallelChecks, CancellationToken = stoppingToken },
                    (backend, ct) => CheckAsync(client, backend, ct));
                WarnIfSharedDependencyIsDown();
                var wait = TimeSpan.FromSeconds(settings.Current.HealthCheck.IntervalSeconds) - Stopwatch.GetElapsedTime(started);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async ValueTask CheckAsync(HttpMessageInvoker client, Backend backend, CancellationToken stoppingToken)
    {
        var options = settings.Current.HealthCheck;
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        string? error;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(backend.Address, options.Path));
            using var response = await client.SendAsync(request, timeout.Token);
            error = response.IsSuccessStatusCode ? null : "HTTP " + (int)response.StatusCode;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { error = "timeout"; }
        catch (HttpRequestException ex) { error = ex.HttpRequestError.ToString(); }
        pool.RecordHealth(backend, error, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>
    /// /health/ready của ChatApp kiểm tra PostgreSQL và Redis dùng chung. Mọi backend cùng trả 503 thì
    /// nguyên nhân gần như chắc chắn nằm ở đó, không phải ở từng backend.
    /// </summary>
    private void WarnIfSharedDependencyIsDown()
    {
        var checkedBackends = pool.Backends.Where(b => b.Enabled).ToList();
        var allBusy = checkedBackends.Count > 1 && checkedBackends.All(b => b.LastCheckError == "HTTP " + (int)HttpStatusCode.ServiceUnavailable);
        if (allBusy && !_allBusy)
            logger.LogError("Every backend answers 503 on its health check: suspect the shared PostgreSQL/Redis, not the backends.");
        _allBusy = allBusy;
    }
}

using System.Diagnostics;
using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Failover;

/// <summary>
/// Chạy giống hệt nhau trên cả hai LB. Mỗi máy tự hỏi IP chung "còn phục vụ được không" theo đúng đường
/// người dùng đi; máy không giữ IP sẽ kéo IP về khi câu trả lời là không. Không tự trả IP lại cho máy cũ.
/// Azure là trọng tài duy nhất: IP chỉ gắn được vào một máy, nên không thể có hai máy cùng giữ.
/// </summary>
public sealed class FailoverMonitor(IVirtualIp virtualIp, FailoverOptions options, Func<bool> selfReady,
    HttpMessageInvoker http, ILogger<FailoverMonitor> logger) : BackgroundService
{
    // Khi chưa từng thấy máy đang giữ IP hoạt động thì chờ lâu hơn nhiều. Nếu lỗi nằm ở chỗ chuyển IP
    // không giúp được (ví dụ tường lửa chưa mở cổng), hai máy sẽ không giành IP qua lại liên tục.
    private const int UnseenMultiplier = 10;
    private static readonly TimeSpan AzureTimeout = TimeSpan.FromSeconds(90);
    private int _failures;
    private bool _seenHealthy, _holderKnown;
    private string? _holder, _node;

    /// <summary>Hiện trong /lb/status.</summary>
    public string State { get; private set; } = "Unknown";
    public string? LastError { get; private set; }
    public DateTimeOffset? LastTakeoverAt { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var started = Stopwatch.GetTimestamp();
                await StepAsync(await ProbeAsync(stoppingToken), stoppingToken);
                var wait = TimeSpan.FromSeconds(options.IntervalSeconds) - Stopwatch.GetElapsedTime(started);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>Tên LB đang trả lời sau IP chung, hoặc null nếu không phục vụ được.</summary>
    private async Task<string?> ProbeAsync(CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(options.VipUrl), "/lb/health/ready"));
            // Kết nối cũ vẫn dính vào máy trước khi chuyển IP, nên mỗi lần hỏi phải mở kết nối mới.
            request.Headers.ConnectionClose = true;
            using var response = await http.SendAsync(request, timeout.Token);
            return response.IsSuccessStatusCode && response.Headers.TryGetValues("X-LB-Node", out var node) ? node.First() : null;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
    }

    internal async Task StepAsync(string? healthyNode, CancellationToken stoppingToken)
    {
        using var azure = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        azure.CancelAfter(AzureTimeout);
        try
        {
            if (healthyNode != null)
            {
                (_failures, _seenHealthy) = (0, true);
                if (healthyNode == _node) return;
                Remember(await virtualIp.HolderAsync(azure.Token));
                (_node, LastError) = (healthyNode, null);
                return;
            }

            if (++_failures < options.FailureThreshold) return;
            var holder = await virtualIp.HolderAsync(azure.Token);
            if (!_holderKnown) Remember(holder);
            else if (!Same(holder, _holder))
            {
                // Máy kia vừa nhận IP: cho nó thời gian bắt đầu phục vụ thay vì giành lại ngay.
                Remember(holder);
                (_failures, _seenHealthy) = (0, false);
                return;
            }
            if (Same(holder, options.IpConfigId)) return;
            // IP không gắn vào đâu nghĩa là lần chuyển trước bị đứt giữa chừng: không cần chờ lâu.
            if (!_seenHealthy && holder != null && _failures < options.FailureThreshold * UnseenMultiplier) return;
            // Máy này cũng không phục vụ được (ví dụ database chết) thì chuyển IP sang chẳng ích gì.
            if (!selfReady()) return;

            logger.LogWarning("The virtual IP failed {Count} checks in a row; taking it over.", _failures);
            var started = Stopwatch.GetTimestamp();
            await virtualIp.TakeAsync(holder, azure.Token);
            Remember(options.IpConfigId);
            (_failures, _seenHealthy, _node, LastError, LastTakeoverAt) = (0, false, null, null, DateTimeOffset.UtcNow);
            logger.LogWarning("Took over the virtual IP in {Seconds:F1} s.", Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
        // Mọi lỗi khác đều không được làm dừng việc theo dõi: vòng sau đọc lại trạng thái từ Azure rồi thử tiếp.
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            LastError = ex is OperationCanceledException ? "Azure timed out" : ex.Message;
            logger.LogError("Failover step failed: {Error}", LastError);
        }
    }

    private void Remember(string? holder)
    {
        (_holder, _holderKnown) = (holder, true);
        State = holder == null ? "Detached" : Same(holder, options.IpConfigId) ? "Active" : "Standby";
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

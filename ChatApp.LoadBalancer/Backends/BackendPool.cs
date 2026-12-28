using ChatApp.LoadBalancer.Algorithms;
using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Backends;

/// <summary>
/// Danh sách backend và nơi duy nhất quyết định backend nào được nhận request. Một lock ngắn bảo vệ
/// việc chọn + giữ chỗ, health và breaker; lock không bao giờ bao quanh thao tác mạng.
/// </summary>
public sealed class BackendPool : IDisposable
{
    private readonly Lock _gate = new();
    private readonly SettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<BackendPool> _logger;
    private List<Backend> _backends = [];
    private ILoadBalancingAlgorithm _algorithm = null!;
    private long _sequence;

    public BackendPool(SettingsStore settings, TimeProvider time, ILogger<BackendPool> logger)
    {
        (_settings, _time, _logger) = (settings, time, logger);
        Apply(settings.Current);
        settings.Changed += Apply;
    }

    public IReadOnlyList<Backend> Backends { get { lock (_gate) return [.. _backends]; } }

    public bool HasAvailable { get { lock (_gate) return _backends.Any(b => CanAccept(b, existingSession: false)); } }

    /// <summary>Quy tắc duy nhất: kết hợp ý định của người vận hành, health check và circuit breaker.</summary>
    private bool CanAccept(Backend backend, bool existingSession) =>
        backend.Enabled
        && (!backend.Draining || existingSession)
        && backend.Health == HealthState.Healthy
        && backend.Breaker.CanPass(_settings.Current.CircuitBreaker);

    /// <summary>Chọn backend và giữ chỗ trong cùng một thao tác nguyên tử. Null nếu không còn backend.</summary>
    /// <param name="webSocket">Tính vào bộ đếm WebSocket thay vì HTTP.</param>
    /// <param name="preferredId">Backend trong cookie affinity; bị bỏ qua nếu không còn dùng được.</param>
    /// <param name="existingSession">Request thuộc phiên SignalR đã negotiate, được vào backend đang draining.</param>
    /// <param name="exclude">Backend vừa lỗi, không chọn lại khi retry.</param>
    public BackendLease? Acquire(bool webSocket = false, string? preferredId = null, bool existingSession = false, Backend? exclude = null)
    {
        lock (_gate)
        {
            var chosen = preferredId == null ? null
                : _backends.Find(b => b.Id == preferredId && b != exclude && CanAccept(b, existingSession));
            if (chosen == null)
            {
                var candidates = _backends.FindAll(b => b != exclude && CanAccept(b, existingSession: false));
                if (candidates.Count == 0) return null;
                chosen = _algorithm.Select(candidates);
            }
            chosen.LastPicked = ++_sequence;
            return new BackendLease(this, chosen, webSocket, chosen.Breaker.Begin());
        }
    }

    internal void Report(BackendLease lease, bool success)
    {
        lock (_gate)
        {
            var breaker = lease.Backend.Breaker;
            var before = breaker.State;
            breaker.Record(lease.Trial, success, _settings.Current.CircuitBreaker);
            if (breaker.State != before)
                _logger.LogWarning("Circuit of {Backend}: {Before} -> {After}", lease.Backend.Id, before, breaker.State);
        }
    }

    internal void EndTrial(BackendLease lease)
    {
        if (lease.Trial is not int trial) return;
        lock (_gate) lease.Backend.Breaker.EndTrial(trial);
    }

    public void RecordHealth(Backend backend, string? error, TimeSpan elapsed)
    {
        var options = _settings.Current.HealthCheck;
        lock (_gate)
        {
            backend.LastCheckAt = _time.GetUtcNow();
            backend.LastCheckMs = elapsed.TotalMilliseconds;
            backend.LastCheckError = error;
            var success = error == null;
            backend.ConsecutiveFailures = success ? 0 : backend.ConsecutiveFailures + 1;
            backend.ConsecutiveSuccesses = success ? backend.ConsecutiveSuccesses + 1 : 0;

            var before = backend.Health;
            var after = (before, success) switch
            {
                // Lần kiểm tra đầu tiên quyết định ngay, để LB sẵn sàng nhanh sau khi khởi động.
                (HealthState.Unknown, true) => HealthState.Healthy,
                (HealthState.Unknown, false) => HealthState.Unhealthy,
                (HealthState.Healthy, false) when backend.ConsecutiveFailures >= options.FailureThreshold => HealthState.Unhealthy,
                (HealthState.Unhealthy or HealthState.Recovering, true) =>
                    backend.ConsecutiveSuccesses >= options.RecoveryThreshold ? HealthState.Healthy : HealthState.Recovering,
                (HealthState.Recovering, false) => HealthState.Unhealthy,
                _ => before
            };
            if (after == before) return;
            backend.Health = after;
            backend.HealthChangedAt = _time.GetUtcNow();
            // Backend vừa phục hồi qua nhiều lần kiểm tra; giữ mạch mở nữa sẽ mâu thuẫn với health.
            if (after == HealthState.Healthy) backend.Breaker.Reset();
            _logger.LogWarning("Health of {Backend}: {Before} -> {After} ({Reason})", backend.Id, before, after, error ?? "check passed");
        }
    }

    private void Apply(LoadBalancerOptions options)
    {
        lock (_gate)
        {
            _backends = options.Backends.OrderBy(b => b.Key, StringComparer.Ordinal).Select(entry =>
            {
                var address = new Uri(entry.Value.Address);
                // Đổi địa chỉ nghĩa là một server khác: bắt đầu lại từ Unknown. Request đang chạy vẫn giữ
                // tham chiếu tới object cũ nên kết thúc bình thường.
                var backend = _backends.Find(b => b.Id == entry.Key && b.Address == address) ?? new Backend(entry.Key, address, _time);
                backend.Apply(entry.Value);
                return backend;
            }).ToList();
            _algorithm = LoadBalancingAlgorithms.Create(options.Algorithm);
        }
    }

    public void Dispose() => _settings.Changed -= Apply;
}

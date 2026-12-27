using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Backends;

public enum HealthState { Unknown, Healthy, Unhealthy, Recovering }

/// <summary>
/// Trạng thái của một backend. Hai nhóm dữ liệu:
/// - Trạng thái quyết định việc điều phối (health, breaker, cấu hình): chỉ đổi trong lock của BackendPool.
/// - Bộ đếm thống kê: cập nhật bằng Interlocked, đọc bất kỳ lúc nào.
/// </summary>
public sealed class Backend(string id, Uri address, TimeProvider time)
{
    public string Id { get; } = id;
    public Uri Address { get; } = address;

    // Cấu hình, có thể đổi khi reload.
    public int Weight { get; internal set; } = 1;
    public bool Enabled { get; internal set; } = true;
    public bool Draining { get; internal set; }

    // Health check.
    public HealthState Health { get; internal set; } = HealthState.Unknown;
    public DateTimeOffset HealthChangedAt { get; internal set; } = time.GetUtcNow();
    public DateTimeOffset? LastCheckAt { get; internal set; }
    public double LastCheckMs { get; internal set; }
    public string? LastCheckError { get; internal set; }
    public int ConsecutiveFailures { get; internal set; }
    public int ConsecutiveSuccesses { get; internal set; }

    public CircuitBreaker Breaker { get; } = new(time);
    /// <summary>Số thứ tự của lần được chọn gần nhất, dùng để phân xử khi bằng tải.</summary>
    public long LastPicked { get; internal set; }

    private long _activeHttp, _activeWebSockets, _totalRequests, _totalWebSockets, _succeeded, _failed;
    private long _bytesSent, _bytesReceived, _responses, _responseTicks, _lastResponseTicks;

    public long ActiveHttp => Interlocked.Read(ref _activeHttp);
    public long ActiveWebSockets => Interlocked.Read(ref _activeWebSockets);
    /// <summary>Đại lượng "số kết nối" mà các thuật toán so sánh.</summary>
    public long Load => ActiveHttp + ActiveWebSockets;
    public long TotalRequests => Interlocked.Read(ref _totalRequests);
    public long TotalWebSockets => Interlocked.Read(ref _totalWebSockets);
    public long Succeeded => Interlocked.Read(ref _succeeded);
    public long Failed => Interlocked.Read(ref _failed);
    /// <summary>Số byte body LB gửi tới backend.</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    /// <summary>Số byte body LB nhận từ backend.</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public double LastResponseMs => TimeSpan.FromTicks(Interlocked.Read(ref _lastResponseTicks)).TotalMilliseconds;
    public double AverageResponseMs
    {
        get
        {
            var count = Interlocked.Read(ref _responses);
            return count == 0 ? 0 : TimeSpan.FromTicks(Interlocked.Read(ref _responseTicks) / count).TotalMilliseconds;
        }
    }

    internal void Apply(BackendOptions options) => (Weight, Enabled, Draining) = (options.Weight, options.Enabled, options.Draining);

    internal void Begin(bool webSocket)
    {
        Interlocked.Increment(ref webSocket ? ref _activeWebSockets : ref _activeHttp);
        Interlocked.Increment(ref webSocket ? ref _totalWebSockets : ref _totalRequests);
    }

    internal void End(bool webSocket) => Interlocked.Decrement(ref webSocket ? ref _activeWebSockets : ref _activeHttp);
    internal void CountResult(bool success) => Interlocked.Increment(ref success ? ref _succeeded : ref _failed);
    internal void AddSent(long bytes) => Interlocked.Add(ref _bytesSent, bytes);
    internal void AddReceived(long bytes) => Interlocked.Add(ref _bytesReceived, bytes);
    internal void AddResponseTime(TimeSpan elapsed)
    {
        Interlocked.Add(ref _responseTicks, elapsed.Ticks);
        Interlocked.Increment(ref _responses);
        Interlocked.Exchange(ref _lastResponseTicks, elapsed.Ticks);
    }
}

namespace ChatApp.LoadBalancer.Backends;

/// <summary>
/// Một "chỗ" đã giữ trên backend. Bộ đếm tăng lúc tạo và giảm đúng một lần khi Dispose, kể cả khi
/// request lỗi hoặc Dispose bị gọi nhiều lần.
/// </summary>
public sealed class BackendLease : IDisposable
{
    private readonly BackendPool _pool;
    private readonly bool _webSocket;
    private int _disposed;

    internal BackendLease(BackendPool pool, Backend backend, bool webSocket, int? trial)
    {
        _pool = pool;
        _webSocket = webSocket;
        Backend = backend;
        Trial = trial;
        backend.Begin(webSocket);
    }

    public Backend Backend { get; }
    internal int? Trial { get; }

    /// <summary>
    /// Báo cho circuit breaker biết backend phản hồi được hay không. Không gọi khi không kết luận được,
    /// ví dụ client tự ngắt.
    /// </summary>
    public void Report(bool backendResponded) => _pool.Report(this, backendResponded);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Backend.End(_webSocket);
        _pool.EndTrial(this);
    }
}

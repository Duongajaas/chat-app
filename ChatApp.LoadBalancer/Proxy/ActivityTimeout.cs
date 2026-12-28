namespace ChatApp.LoadBalancer.Proxy;

/// <summary>
/// Timeout tính theo khoảng im lặng, không theo tổng thời gian, để upload/download lớn và SSE không bị
/// cắt giữa chừng. Restart mỗi khi bắt đầu chờ backend, Pause khi đang chờ client.
/// </summary>
public sealed class ActivityTimeout(TimeSpan limit) : IDisposable
{
    private readonly CancellationTokenSource _source = new(limit);

    public CancellationToken Token => _source.Token;
    public bool Expired => _source.IsCancellationRequested;
    public void Restart(TimeSpan limit) => _source.CancelAfter(limit);
    public void Pause() => _source.CancelAfter(Timeout.InfiniteTimeSpan);
    public void Dispose() => _source.Dispose();
}

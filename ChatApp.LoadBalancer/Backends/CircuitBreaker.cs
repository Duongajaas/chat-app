using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Backends;

public enum CircuitState { Closed, Open, HalfOpen }

/// <summary>
/// Closed: cho qua. Open: chặn hết cho tới khi hết cooldown. HalfOpen: chỉ cho vài request thử.
/// Mọi phương thức được gọi bên trong lock của BackendPool.
/// </summary>
public sealed class CircuitBreaker(TimeProvider time)
{
    private int _failures;
    private int _trials;
    private int _generation;
    private long _openedAt;

    public CircuitState State { get; private set; } = CircuitState.Closed;

    public bool CanPass(CircuitBreakerOptions options) => State switch
    {
        CircuitState.Closed => true,
        CircuitState.Open => time.GetElapsedTime(_openedAt).TotalSeconds >= options.CooldownSeconds,
        _ => _trials < options.HalfOpenMaxRequests
    };

    /// <summary>Gọi khi backend đã được chọn. Trả về mã đợt thử nếu đây là request thử nghiệm.</summary>
    public int? Begin()
    {
        if (State == CircuitState.Closed) return null;
        if (State == CircuitState.Open)
        {
            State = CircuitState.HalfOpen;
            _trials = 0;
            _generation++;
        }
        _trials++;
        return _generation;
    }

    public void Record(int? trial, bool success, CircuitBreakerOptions options)
    {
        if (State == CircuitState.Closed)
        {
            if (success) _failures = 0;
            else if (++_failures >= options.FailureThreshold) Open();
        }
        // Kết quả của request cũ (gửi từ trước khi mạch mở) không được quyết định đợt thử hiện tại.
        else if (State == CircuitState.HalfOpen && trial == _generation)
        {
            if (success) Reset();
            else Open();
        }
    }

    public void EndTrial(int trial)
    {
        if (State == CircuitState.HalfOpen && trial == _generation) _trials--;
    }

    public void Reset()
    {
        State = CircuitState.Closed;
        _failures = 0;
    }

    private void Open()
    {
        State = CircuitState.Open;
        _failures = 0;
        _openedAt = time.GetTimestamp();
    }
}

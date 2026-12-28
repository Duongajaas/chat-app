using ChatApp.LoadBalancer.Algorithms;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

public class HealthAndBreakerTests
{
    private sealed class FakeTime : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(double seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private static void Fail(BackendPool pool, int times)
    {
        for (var i = 0; i < times; i++) using (var lease = pool.Acquire()!) lease.Report(false);
    }

    [Fact]
    public void Health_needs_three_failures_to_drop_and_two_successes_to_return()
    {
        var pool = AlgorithmTests.Pool(AlgorithmKind.RoundRobin, 1);
        var backend = pool.Backends[0];
        void Check(string? error, HealthState expected) { pool.RecordHealth(backend, error, TimeSpan.Zero); Assert.Equal(expected, backend.Health); }
        Check("x", HealthState.Healthy); Check("x", HealthState.Healthy); Check(null, HealthState.Healthy);
        Check("x", HealthState.Healthy); Check("x", HealthState.Healthy); Check("x", HealthState.Unhealthy);
        Assert.Null(pool.Acquire());
        Check(null, HealthState.Recovering);
        Assert.Null(pool.Acquire());
        Check("x", HealthState.Unhealthy);
        Check(null, HealthState.Recovering); Check(null, HealthState.Healthy);
        using var lease = pool.Acquire();
        Assert.NotNull(lease);
    }

    [Fact]
    public void Breaker_opens_cools_down_and_admits_one_trial()
    {
        var time = new FakeTime();
        var pool = AlgorithmTests.Pool(AlgorithmKind.RoundRobin, time, 1);
        var breaker = pool.Backends[0].Breaker;
        Fail(pool, 4);
        using (var ok = pool.Acquire()!) ok.Report(true); // Thành công xen giữa xóa chuỗi lỗi.
        Fail(pool, 4);
        Assert.Equal(CircuitState.Closed, breaker.State);
        Fail(pool, 1);
        Assert.Equal(CircuitState.Open, breaker.State);
        time.Advance(9.9);
        Assert.Null(pool.Acquire());
        time.Advance(0.2);
        using (var trial = pool.Acquire()!)
        {
            Assert.Equal(CircuitState.HalfOpen, breaker.State);
            Assert.Null(pool.Acquire());
            trial.Report(false);
        }
        Assert.Equal(CircuitState.Open, breaker.State);
        time.Advance(10);
        using (var trial = pool.Acquire()!) trial.Report(true);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void An_abandoned_trial_frees_its_slot_and_stale_results_are_ignored()
    {
        var time = new FakeTime();
        var pool = AlgorithmTests.Pool(AlgorithmKind.RoundRobin, time, 1);
        using var old = pool.Acquire()!; // Gửi đi từ trước khi mạch mở.
        Fail(pool, 5);
        time.Advance(10);
        pool.Acquire()!.Dispose(); // Client tự ngắt: không báo kết quả.
        using var trial = pool.Acquire();
        Assert.NotNull(trial);
        old.Report(true);
        Assert.Equal(CircuitState.HalfOpen, pool.Backends[0].Breaker.State);
    }

    [Fact]
    public void Recovery_through_health_checks_closes_the_breaker()
    {
        var pool = AlgorithmTests.Pool(AlgorithmKind.RoundRobin, new FakeTime(), 1);
        Fail(pool, 5);
        foreach (var error in new[] { "x", "x", "x", null, null }) pool.RecordHealth(pool.Backends[0], error, TimeSpan.Zero);
        Assert.Equal(CircuitState.Closed, pool.Backends[0].Breaker.State);
    }

    [Theory]
    [InlineData("Listen", "http://example.com:80")]
    [InlineData("AdminListen", "http://0.0.0.0:8089")]
    [InlineData("Affinity:Key", "short")]
    [InlineData("Backends:b0:Weight", "0")]
    [InlineData("Backends:b0:Address", "file:///etc/passwd")]
    [InlineData("Algorithm", "Fastest")]
    [InlineData("Algoritm", "Random")]
    [InlineData("HealthCheck:TimeoutSeconds", "5")]
    public async Task Invalid_configuration_stops_startup(string key, string value) =>
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            TestBalancer.StartAsync([("b0", "http://127.0.0.1:1")], new() { [key] = value }));
}

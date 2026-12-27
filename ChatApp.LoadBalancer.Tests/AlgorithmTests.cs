using ChatApp.LoadBalancer.Algorithms;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ChatApp.LoadBalancer.Tests;

public class AlgorithmTests
{
    internal static BackendPool Pool(AlgorithmKind algorithm, params int[] weights) => Pool(algorithm, TimeProvider.System, weights);

    internal static BackendPool Pool(AlgorithmKind algorithm, TimeProvider time, params int[] weights)
    {
        var values = new Dictionary<string, string?>
        {
            ["LoadBalancer:NodeId"] = "unit", ["LoadBalancer:Algorithm"] = algorithm.ToString(), ["LoadBalancer:Affinity:Key"] = TestBalancer.AffinityKey
        };
        for (var i = 0; i < weights.Length; i++)
        {
            values[$"LoadBalancer:Backends:b{i}:Address"] = $"http://127.0.0.1:{9001 + i}";
            values[$"LoadBalancer:Backends:b{i}:Weight"] = weights[i].ToString();
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var pool = new BackendPool(new SettingsStore(configuration, NullLogger<SettingsStore>.Instance), time, NullLogger<BackendPool>.Instance);
        foreach (var backend in pool.Backends) pool.RecordHealth(backend, null, TimeSpan.Zero);
        return pool;
    }

    private static string Next(BackendPool pool) { using var lease = pool.Acquire()!; return lease.Backend.Id; }
    private static Dictionary<string, int> Count(BackendPool pool, int requests) =>
        Enumerable.Range(0, requests).Select(_ => Next(pool)).CountBy(id => id).ToDictionary();

    [Fact]
    public void Round_robin_rotates_and_survives_a_shrinking_list()
    {
        var pool = Pool(AlgorithmKind.RoundRobin, 1, 1, 1);
        Assert.Equal(["b0", "b1", "b2", "b0"], Enumerable.Range(0, 4).Select(_ => Next(pool)));
        pool.Backends[2].Enabled = false;
        Assert.Equal(new() { ["b0"] = 5, ["b1"] = 5 }, Count(pool, 10));
    }

    [Fact]
    public void Weighted_round_robin_is_exact_and_interleaved()
    {
        var pool = Pool(AlgorithmKind.WeightedRoundRobin, 5, 3, 2);
        var order = Enumerable.Range(0, 1000).Select(_ => Next(pool)).ToArray();
        Assert.Equal((500, 300, 200), (order.Count(x => x == "b0"), order.Count(x => x == "b1"), order.Count(x => x == "b2")));
        var longestRun = 1;
        for (int i = 1, run = 1; i < order.Length; i++) longestRun = Math.Max(longestRun, run = order[i] == order[i - 1] ? run + 1 : 1);
        Assert.True(longestRun <= 2, $"Longest run was {longestRun}");
    }

    [Fact]
    public void Least_connections_picks_the_least_loaded_and_counts_websockets()
    {
        var pool = Pool(AlgorithmKind.LeastConnections, 1, 1, 1);
        var b = pool.Backends;
        for (var i = 0; i < 15; i++) b[0].Begin(webSocket: true);
        for (var i = 0; i < 8; i++) b[1].Begin(webSocket: false);
        for (var i = 0; i < 12; i++) b[2].Begin(webSocket: true);
        Assert.Equal("b1", Next(pool));
    }

    [Theory]
    [InlineData(AlgorithmKind.LeastConnections)]
    [InlineData(AlgorithmKind.WeightedLeastConnections)]
    public void Equal_load_is_shared_fairly(AlgorithmKind algorithm)
    {
        var pool = Pool(algorithm, 1, 1, 1);
        pool.Backends[0].Begin(false); // b0 bận: hai backend còn lại phải chia đều, không lệch 2:1.
        Assert.Equal(new() { ["b1"] = 50, ["b2"] = 50 }, Count(pool, 100));
    }

    [Fact]
    public void Weighted_least_connections_compares_load_divided_by_weight()
    {
        var pool = Pool(AlgorithmKind.WeightedLeastConnections, 3, 2);
        for (var i = 0; i < 4; i++) pool.Backends[0].Begin(false); // 4/3 = 1.33
        for (var i = 0; i < 3; i++) pool.Backends[1].Begin(false); // 3/2 = 1.5; chia số nguyên sẽ coi là bằng nhau
        Assert.Equal("b0", Next(pool));

        var held = Pool(AlgorithmKind.WeightedLeastConnections, 5, 3, 2);
        for (var i = 0; i < 100; i++) held.Acquire();
        Assert.Equal([50L, 30L, 20L], held.Backends.Select(x => x.Load));
    }

    [Fact]
    public void Random_uses_every_backend_roughly_equally()
    {
        var counts = Count(Pool(AlgorithmKind.Random, 1, 1, 1), 30_000);
        Assert.Equal(3, counts.Count);
        Assert.All(counts.Values, c => Assert.InRange(c, 9_000, 11_000));
    }

    [Fact]
    public void Power_of_two_never_picks_the_most_loaded_and_handles_one_backend()
    {
        var pool = Pool(AlgorithmKind.PowerOfTwoChoices, 1, 1, 1);
        for (var i = 0; i < 10; i++) pool.Backends[0].Begin(false);
        var counts = Count(pool, 3_000);
        // b0 luôn thua dù được bốc cùng backend nào.
        Assert.Equal(["b1", "b2"], counts.Keys.Order());
        Assert.All(counts.Values, c => Assert.InRange(c, 1_200, 1_800));
        Assert.Equal("b0", Next(Pool(AlgorithmKind.PowerOfTwoChoices, 1)));
    }

    public static TheoryData<AlgorithmKind> All => [.. Enum.GetValues<AlgorithmKind>()];

    [Theory, MemberData(nameof(All))]
    public void Only_eligible_backends_are_chosen(AlgorithmKind algorithm)
    {
        var pool = Pool(algorithm, 1, 1, 1, 1);
        pool.Backends[0].Enabled = false;
        pool.Backends[1].Draining = true;
        for (var i = 0; i < 3; i++) pool.RecordHealth(pool.Backends[2], "down", TimeSpan.Zero);
        Assert.Equal(new() { ["b3"] = 200 }, Count(pool, 200));
        pool.Backends[3].Enabled = false;
        Assert.Null(pool.Acquire());
        Assert.False(pool.HasAvailable);
    }

    [Theory, MemberData(nameof(All))]
    public async Task Concurrent_requests_never_corrupt_the_counters(AlgorithmKind algorithm)
    {
        var pool = Pool(algorithm, 1, 1, 1);
        var negative = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 2_000; i++)
            {
                var lease = pool.Acquire(webSocket: i % 2 == 0)!;
                if (i % 50 == 0) await Task.Yield();
                if (lease.Backend.ActiveHttp < 0 || lease.Backend.ActiveWebSockets < 0) Interlocked.Increment(ref negative);
                lease.Dispose();
                lease.Dispose(); // Dispose hai lần chỉ được giảm một lần.
            }
        })));
        Assert.Equal(0, negative);
        Assert.All(pool.Backends, b => Assert.Equal(0, b.Load));
        Assert.Equal(32_000, pool.Backends.Sum(b => b.TotalRequests + b.TotalWebSockets));
    }

    [Fact]
    public async Task Simultaneous_least_connections_requests_do_not_pile_onto_one_backend()
    {
        var pool = Pool(AlgorithmKind.LeastConnections, 1, 1, 1);
        // Chọn và tăng bộ đếm là một bước nguyên tử nên 300 request giữ chỗ cùng lúc chia đúng 100 mỗi nơi.
        await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => Task.Run(() => pool.Acquire())));
        Assert.All(pool.Backends, b => Assert.Equal(100, b.Load));
    }
}

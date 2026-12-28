using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

public sealed class RoundRobinAlgorithm : ILoadBalancingAlgorithm
{
    private int _next;

    public Backend Select(IReadOnlyList<Backend> candidates)
    {
        // _next luôn nằm trong [0, Count] nên không thể tràn số; phép chia dư xử lý khi danh sách ngắn lại.
        var index = _next % candidates.Count;
        _next = index + 1;
        return candidates[index];
    }
}

using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

public sealed class RandomAlgorithm : ILoadBalancingAlgorithm
{
    public Backend Select(IReadOnlyList<Backend> candidates) => candidates[Random.Shared.Next(candidates.Count)];
}

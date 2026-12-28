using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

/// <summary>Chọn backend có Score = Load / Weight nhỏ nhất.</summary>
public sealed class WeightedLeastConnectionsAlgorithm : ILoadBalancingAlgorithm
{
    public Backend Select(IReadOnlyList<Backend> candidates)
    {
        var best = candidates[0];
        for (var i = 1; i < candidates.Count; i++)
        {
            var other = candidates[i];
            // a/wa < b/wb tương đương a*wb < b*wa: so sánh chính xác, không có phép chia số nguyên.
            var otherScore = other.Load * best.Weight;
            var bestScore = best.Load * other.Weight;
            if (otherScore < bestScore || (otherScore == bestScore && other.LastPicked < best.LastPicked)) best = other;
        }
        return best;
    }
}

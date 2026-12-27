using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

/// <summary>Chọn backend có Load (HTTP đang xử lý + WebSocket đang mở) nhỏ nhất.</summary>
public sealed class LeastConnectionsAlgorithm : ILoadBalancingAlgorithm
{
    public Backend Select(IReadOnlyList<Backend> candidates)
    {
        var best = candidates[0];
        for (var i = 1; i < candidates.Count; i++)
        {
            var other = candidates[i];
            // Bằng tải thì chọn backend lâu chưa được chọn nhất, tương đương chia luân phiên.
            if (other.Load < best.Load || (other.Load == best.Load && other.LastPicked < best.LastPicked)) best = other;
        }
        return best;
    }
}

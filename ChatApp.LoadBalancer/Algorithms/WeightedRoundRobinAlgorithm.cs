using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

/// <summary>
/// Smooth Weighted Round Robin: mỗi lượt cộng weight vào điểm của từng backend, chọn điểm cao nhất rồi
/// trừ tổng weight khỏi backend đó. Weight 5/3/2 cho đúng 5/3/2 lượt trong mỗi chu kỳ 10, xen kẽ nhau.
/// </summary>
public sealed class WeightedRoundRobinAlgorithm : ILoadBalancingAlgorithm
{
    // Pool tạo thuật toán mới khi cấu hình đổi, nên dictionary không giữ backend đã bị gỡ.
    private readonly Dictionary<Backend, long> _scores = [];

    public Backend Select(IReadOnlyList<Backend> candidates)
    {
        Backend? best = null;
        long bestScore = 0, total = 0;
        foreach (var backend in candidates)
        {
            var score = _scores.GetValueOrDefault(backend) + backend.Weight;
            _scores[backend] = score;
            total += backend.Weight;
            if (best == null || score > bestScore) (best, bestScore) = (backend, score);
        }
        _scores[best!] = bestScore - total;
        return best!;
    }
}

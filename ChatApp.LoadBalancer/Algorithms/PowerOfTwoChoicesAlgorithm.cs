using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

/// <summary>Bốc ngẫu nhiên hai backend khác nhau rồi chọn backend có Load nhỏ hơn.</summary>
public sealed class PowerOfTwoChoicesAlgorithm : ILoadBalancingAlgorithm
{
    public Backend Select(IReadOnlyList<Backend> candidates)
    {
        if (candidates.Count == 1) return candidates[0];
        var first = Random.Shared.Next(candidates.Count);
        // Bốc trong n-1 vị trí còn lại rồi dịch qua vị trí đầu, nên hai lựa chọn không bao giờ trùng.
        var second = Random.Shared.Next(candidates.Count - 1);
        if (second >= first) second++;
        // Thứ tự hai lựa chọn đã ngẫu nhiên nên khi bằng tải, chọn cái đầu vẫn công bằng.
        return candidates[second].Load < candidates[first].Load ? candidates[second] : candidates[first];
    }
}

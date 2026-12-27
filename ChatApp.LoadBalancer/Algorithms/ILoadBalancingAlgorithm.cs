using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Algorithms;

public enum AlgorithmKind { RoundRobin, WeightedRoundRobin, LeastConnections, WeightedLeastConnections, Random, PowerOfTwoChoices }

/// <summary>
/// BackendPool gọi Select bên trong lock của nó, rồi tăng bộ đếm của backend được chọn trước khi nhả
/// lock. Nhờ vậy thuật toán không cần tự đồng bộ, và request kế tiếp luôn thấy bộ đếm mới nhất.
/// </summary>
public interface ILoadBalancingAlgorithm
{
    /// <param name="candidates">Các backend được phép nhận request; luôn có ít nhất một phần tử.</param>
    Backend Select(IReadOnlyList<Backend> candidates);
}

public static class LoadBalancingAlgorithms
{
    public static ILoadBalancingAlgorithm Create(AlgorithmKind kind) => kind switch
    {
        AlgorithmKind.RoundRobin => new RoundRobinAlgorithm(),
        AlgorithmKind.WeightedRoundRobin => new WeightedRoundRobinAlgorithm(),
        AlgorithmKind.LeastConnections => new LeastConnectionsAlgorithm(),
        AlgorithmKind.WeightedLeastConnections => new WeightedLeastConnectionsAlgorithm(),
        AlgorithmKind.Random => new RandomAlgorithm(),
        AlgorithmKind.PowerOfTwoChoices => new PowerOfTwoChoicesAlgorithm(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

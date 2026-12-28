namespace ChatApp.LoadBalancer;

// Class có namespace riêng thay cho top-level statements, để không trùng tên với Program của ChatApp trong test.
internal static class Program
{
    private static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        // File tùy chọn, đọc sau cùng nên thắng cả biến môi trường: sửa file này để đổi thuật toán, weight
        // hoặc draining khi LB đang chạy.
        builder.Configuration.AddJsonFile(Path.GetFullPath(builder.Configuration["RuntimeConfig"] ?? "runtime/loadbalancer.json"),
            optional: true, reloadOnChange: true);
        await LoadBalancerApp.Build(builder).RunAsync();
    }
}

using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Primitives;

namespace ChatApp.LoadBalancer.Configuration;

/// <summary>
/// Giữ cấu hình hợp lệ gần nhất. Không dùng IOptionsMonitor vì khi file reload bị sai, nó ném lỗi
/// ngay trong callback theo dõi file; ở đây cấu hình sai chỉ bị ghi log và bỏ qua.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<SettingsStore> _logger;
    private readonly IDisposable _subscription;
    private readonly Lock _reloadGate = new();
    private volatile LoadBalancerOptions _current;

    public LoadBalancerOptions Current => _current;
    public event Action<LoadBalancerOptions>? Changed;

    public SettingsStore(IConfiguration configuration, ILogger<SettingsStore> logger)
    {
        _configuration = configuration;
        _logger = logger;
        _current = Load(configuration);

        // File JSON hỏng cú pháp lúc reload: bỏ qua để provider không ném lỗi ở luồng nền. Dữ liệu
        // của nó bị xóa trắng nên giữ nguyên cấu hình cũ là việc của Reload bên dưới.
        if (configuration is IConfigurationBuilder builder)
            foreach (var source in builder.Sources.OfType<JsonConfigurationSource>())
                source.OnLoadException = context =>
                {
                    context.Ignore = true;
                    _fileBroken = true;
                    _logger.LogError("Cannot read {File}: {Error}. Keeping the previous configuration.",
                        source.Path, context.Exception.GetBaseException().Message);
                };
        _subscription = ChangeToken.OnChange(configuration.GetReloadToken, Reload);
    }

    private volatile bool _fileBroken;

    public static LoadBalancerOptions Load(IConfiguration configuration)
    {
        // Gõ sai tên thuộc tính phải báo lỗi thay vì âm thầm dùng giá trị mặc định.
        var options = configuration.GetSection("LoadBalancer")
            .Get<LoadBalancerOptions>(binder => binder.ErrorOnUnknownConfiguration = true) ?? new LoadBalancerOptions();
        options.Validate();
        return options;
    }

    private void Reload()
    {
        lock (_reloadGate)
        {
            if (_fileBroken) { _fileBroken = false; return; }
            try
            {
                var next = Load(_configuration);
                _current = next;
                Changed?.Invoke(next);
                _logger.LogInformation("Configuration reloaded: algorithm {Algorithm}, {Count} backends", next.Algorithm, next.Backends.Count);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
            {
                _logger.LogError("Rejected new configuration, keeping the previous one: {Error}", ex.GetBaseException().Message);
            }
        }
    }

    public void Dispose() => _subscription.Dispose();
}

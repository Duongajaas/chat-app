using System.Net;
using System.Text;
using ChatApp.LoadBalancer.Algorithms;

namespace ChatApp.LoadBalancer.Configuration;

/// <summary>Section "LoadBalancer". Các mục ghi "cần restart" không áp dụng khi reload.</summary>
public sealed class LoadBalancerOptions
{
    public string NodeId { get; set; } = "";
    /// <summary>Địa chỉ public, dạng http://ip:port. Cần restart.</summary>
    public string Listen { get; set; } = "http://127.0.0.1:8088";
    /// <summary>Địa chỉ quản trị (/lb/status), bắt buộc là loopback. Cần restart.</summary>
    public string AdminListen { get; set; } = "http://127.0.0.1:8089";
    /// <summary>Thư mục React build; để trống thì không phục vụ frontend. Cần restart.</summary>
    public string StaticRoot { get; set; } = "";
    public string StaticContentSecurityPolicy { get; set; } = "";
    /// <summary>Số kết nối client tối đa để bảo vệ RAM. Cần restart.</summary>
    public int MaxConnections { get; set; } = 5000;

    public AlgorithmKind Algorithm { get; set; } = AlgorithmKind.LeastConnections;
    /// <summary>Key là id backend, nhờ vậy file runtime có thể ghi đè từng thuộc tính.</summary>
    public Dictionary<string, BackendOptions> Backends { get; set; } = [];
    public HealthCheckOptions HealthCheck { get; set; } = new();
    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();
    public AffinityOptions Affinity { get; set; } = new();
    public TimeoutOptions Timeouts { get; set; } = new();
    /// <summary>Cần restart.</summary>
    public HttpsOptions Https { get; set; } = new();
    /// <summary>Cần restart.</summary>
    public FailoverOptions Failover { get; set; } = new();
    public long DefaultMaxBodyBytes { get; set; } = 64 * 1024;
    /// <summary>Giới hạn body riêng theo đúng đường dẫn (không phải tiền tố).</summary>
    public Dictionary<string, long> BodyLimits { get; set; } = [];

    public long MaxBodyBytesFor(string path)
    {
        path = path.TrimEnd('/');
        foreach (var (route, limit) in BodyLimits)
            if (string.Equals(route, path, StringComparison.OrdinalIgnoreCase)) return limit;
        return DefaultMaxBodyBytes;
    }

    /// <summary>Ném lỗi với toàn bộ vấn đề tìm thấy; dùng khi khởi động và mỗi lần reload.</summary>
    public void Validate()
    {
        var errors = new List<string>();
        void Require(bool ok, string message) { if (!ok) errors.Add(message); }

        Require(!string.IsNullOrWhiteSpace(NodeId), "NodeId is required");
        Require(TryParseEndpoint(Listen, out _), "Listen must look like http://127.0.0.1:8088");
        Require(TryParseEndpoint(AdminListen, out var admin) && IPAddress.IsLoopback(admin.Address), "AdminListen must be a loopback http address");
        Require(MaxConnections > 0, "MaxConnections must be positive");
        Require(Enum.IsDefined(Algorithm), "Algorithm is unknown");
        Require(DefaultMaxBodyBytes > 0 && BodyLimits.Values.All(v => v > 0), "Body limits must be positive");

        Require(Backends.Count > 0, "At least one backend is required");
        foreach (var (id, backend) in Backends)
        {
            Require(Uri.TryCreate(backend.Address, UriKind.Absolute, out var uri) && uri.Scheme == "http" && uri.PathAndQuery == "/" && uri.UserInfo == "",
                $"Backend '{id}' needs an address like http://127.0.0.1:9001");
            Require(backend.Weight is >= 1 and <= 1000, $"Backend '{id}' weight must be 1-1000");
        }

        Require(HealthCheck.Path.StartsWith('/'), "HealthCheck.Path must start with /");
        Require(HealthCheck.IntervalSeconds > 0 && HealthCheck.TimeoutSeconds > 0 && HealthCheck.TimeoutSeconds < HealthCheck.IntervalSeconds,
            "HealthCheck timeout must be positive and shorter than the interval");
        Require(HealthCheck.FailureThreshold > 0 && HealthCheck.RecoveryThreshold > 0, "HealthCheck thresholds must be positive");
        Require(CircuitBreaker.FailureThreshold > 0 && CircuitBreaker.CooldownSeconds > 0 && CircuitBreaker.HalfOpenMaxRequests > 0,
            "CircuitBreaker values must be positive");
        Require(Encoding.UTF8.GetByteCount(Affinity.Key) >= 32, "Affinity.Key must contain at least 32 bytes (set LoadBalancer__Affinity__Key)");
        Require(Affinity.LifetimeMinutes > 0 && !string.IsNullOrWhiteSpace(Affinity.CookieName), "Affinity cookie settings are invalid");
        Require(new[] { Timeouts.ConnectSeconds, Timeouts.ResponseHeadersSeconds, Timeouts.StreamIdleSeconds, Timeouts.HubSeconds, Timeouts.CloseSeconds, Timeouts.ShutdownSeconds }.All(s => s > 0),
            "Timeouts must be positive");

        Require(!Https.Enabled || TryParseEndpoint(Https.Listen, out _, "https"), "Https.Listen must look like https://0.0.0.0:443");
        Require(!Https.Enabled || (Https.CertificatePath != "" && Https.KeyPath != ""), "Https needs CertificatePath and KeyPath");
        if (Failover.Enabled)
        {
            Require(Uri.TryCreate(Failover.VipUrl, UriKind.Absolute, out var vip) && vip.Scheme == "http", "Failover.VipUrl must look like http://203.0.113.10");
            Require(Failover.PublicIpId.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase), "Failover.PublicIpId must be an Azure resource id");
            Require(new[] { Failover.IpConfigId, Failover.PeerIpConfigId }.All(id => id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase)
                && id.Contains("/ipConfigurations/", StringComparison.OrdinalIgnoreCase)), "Failover.IpConfigId and PeerIpConfigId must be Azure ip-config ids");
            Require(!Failover.IpConfigId.Equals(Failover.PeerIpConfigId, StringComparison.OrdinalIgnoreCase), "Failover.IpConfigId and PeerIpConfigId must differ");
            Require(Failover.IntervalSeconds > 0 && Failover.TimeoutSeconds > 0 && Failover.FailureThreshold > 0, "Failover values must be positive");
        }

        if (errors.Count > 0) throw new InvalidOperationException("Invalid LoadBalancer configuration: " + string.Join("; ", errors) + ".");
    }

    public static bool TryParseEndpoint(string value, out IPEndPoint endpoint, string scheme = "http")
    {
        endpoint = new IPEndPoint(IPAddress.None, 0);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != scheme || !IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)) return false;
        endpoint = new IPEndPoint(ip, uri.Port);
        return true;
    }
}

public sealed class BackendOptions
{
    public string Address { get; set; } = "";
    public int Weight { get; set; } = 1;
    /// <summary>false: ngừng nhận mọi request mới.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>true: ngừng nhận phiên mới, phiên SignalR đang có vẫn được phục vụ.</summary>
    public bool Draining { get; set; }
}

public sealed class HealthCheckOptions
{
    public string Path { get; set; } = "/health/ready";
    public double IntervalSeconds { get; set; } = 5;
    public double TimeoutSeconds { get; set; } = 3;
    public int FailureThreshold { get; set; } = 3;
    public int RecoveryThreshold { get; set; } = 2;
}

public sealed class CircuitBreakerOptions
{
    /// <summary>Số lỗi liên tiếp để mở mạch.</summary>
    public int FailureThreshold { get; set; } = 5;
    public double CooldownSeconds { get; set; } = 10;
    public int HalfOpenMaxRequests { get; set; } = 1;
}

public sealed class AffinityOptions
{
    public string CookieName { get; set; } = "CHAT_LB_AFFINITY";
    public double LifetimeMinutes { get; set; } = 60 * 24;
    /// <summary>Chỉ tắt khi thử bằng HTTP thuần với client không coi localhost là an toàn.</summary>
    public bool SecureCookie { get; set; } = true;
    /// <summary>Khóa HMAC, giống nhau trên lb1 và lb2. Chỉ đặt qua biến môi trường.</summary>
    public string Key { get; set; } = "";
}

public sealed class TimeoutOptions
{
    /// <summary>Cần restart.</summary>
    public double ConnectSeconds { get; set; } = 3;
    /// <summary>Backend im lặng bao lâu trước khi có response header.</summary>
    public double ResponseHeadersSeconds { get; set; } = 60;
    /// <summary>Backend im lặng bao lâu giữa hai lần gửi dữ liệu.</summary>
    public double StreamIdleSeconds { get; set; } = 60;
    /// <summary>Thay cho hai giá trị trên ở /hubs: long polling giữ request 90 giây.</summary>
    public double HubSeconds { get; set; } = 120;
    /// <summary>Chờ close handshake của WebSocket. Nên trên 2 giây: .NET tự chờ thêm 1 giây để server đóng TCP.</summary>
    public double CloseSeconds { get; set; } = 5;
    /// <summary>Chờ request đang chạy khi tắt. Cần restart.</summary>
    public double ShutdownSeconds { get; set; } = 20;
}

/// <summary>Khi bật, cổng Listen chỉ còn chuyển hướng sang HTTPS, trả health check và xác minh Let's Encrypt.</summary>
public sealed class HttpsOptions
{
    /// <summary>Dạng https://ip:port. Để trống thì tắt HTTPS.</summary>
    public string Listen { get; set; } = "";
    public string CertificatePath { get; set; } = "";
    public string KeyPath { get; set; } = "";
    /// <summary>Thư mục webroot của certbot; để trống nếu không dùng.</summary>
    public string AcmeRoot { get; set; } = "";
    public bool Enabled => Listen != "";
}

/// <summary>Chuyển IP public dùng chung giữa hai LB trên Azure. PublicIpId trống thì tắt.</summary>
public sealed class FailoverOptions
{
    /// <summary>http://IP-chung, trùng với cổng Listen của LB.</summary>
    public string VipUrl { get; set; } = "";
    public string PublicIpId { get; set; } = "";
    /// <summary>ip-config nhận IP chung trên máy này.</summary>
    public string IpConfigId { get; set; } = "";
    /// <summary>ip-config tương ứng trên LB còn lại.</summary>
    public string PeerIpConfigId { get; set; } = "";
    public double IntervalSeconds { get; set; } = 3;
    public double TimeoutSeconds { get; set; } = 2;
    public int FailureThreshold { get; set; } = 4;
    public bool Enabled => PublicIpId != "";
}

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer;

/// <summary>
/// Chứng chỉ PEM đọc lại từ đĩa khi nội dung đổi, nên gia hạn không cần restart. Thiếu file không làm LB
/// dừng: cổng HTTP vẫn phải chạy để Let's Encrypt cấp được chứng chỉ đầu tiên.
/// </summary>
public sealed class TlsCertificate(HttpsOptions options, TimeProvider time, ILogger<TlsCertificate> logger)
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    private readonly Lock _gate = new();
    private SslStreamCertificateContext? _current;
    private string _loadedPem = "";
    private string? _lastError;
    private DateTimeOffset _nextCheck;

    public bool IsUsable => Current is { } c && c.TargetCertificate.NotAfter.ToUniversalTime() > time.GetUtcNow().UtcDateTime;
    public DateTimeOffset? ExpiresAt => Current?.TargetCertificate.NotAfter;

    public SslStreamCertificateContext? Current
    {
        get
        {
            lock (_gate)
            {
                if (time.GetUtcNow() < _nextCheck) return _current;
                _nextCheck = time.GetUtcNow() + CheckEvery;
                try
                {
                    var (certificate, key) = (File.ReadAllText(options.CertificatePath), File.ReadAllText(options.KeyPath));
                    if (certificate + key == _loadedPem) return _current;
                    using var pem = X509Certificate2.CreateFromPem(certificate, key);
                    var chain = new X509Certificate2Collection();
                    chain.ImportFromPem(certificate);
                    // Đi qua PKCS#12 vì Windows không dùng được khóa vừa đọc từ PEM cho TLS.
                    var leaf = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
                    _current = SslStreamCertificateContext.Create(leaf, chain, offline: true);
                    (_loadedPem, _lastError) = (certificate + key, null);
                    logger.LogInformation("TLS certificate loaded, valid until {Expires:u}", leaf.NotAfter.ToUniversalTime());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
                {
                    if (ex.Message != _lastError) logger.LogError("Cannot load the TLS certificate: {Error}", ex.Message);
                    _lastError = ex.Message;
                }
                return _current;
            }
        }
    }
}

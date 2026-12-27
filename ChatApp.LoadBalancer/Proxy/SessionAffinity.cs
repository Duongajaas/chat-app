using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Proxy;

/// <summary>
/// Giữ các request của một phiên SignalR (negotiate rồi kết nối) trên cùng backend. Cookie có dạng
/// base64url(id).hạn-dùng.base64url(HMAC): không có trạng thái phía server, nên LB nào có cùng khóa
/// cũng xác minh được cookie do LB kia cấp.
/// </summary>
public sealed class SessionAffinity(BackendPool pool, SettingsStore settings, TimeProvider time)
{
    public BackendLease? Acquire(HttpContext context, bool webSocket, Backend? exclude = null)
    {
        var options = settings.Current.Affinity;
        var cookie = Read(context.Request.Cookies[options.CookieName], options);
        // SignalR gắn ?id= sau khi negotiate: đây là phiên đang có, được phép vào backend đang draining.
        var existingSession = context.Request.Query.ContainsKey("id");
        var lease = pool.Acquire(webSocket, cookie?.BackendId, existingSession, exclude);
        if (lease == null) return null;

        var halfLife = TimeSpan.FromMinutes(options.LifetimeMinutes / 2);
        if (cookie?.BackendId != lease.Backend.Id || cookie.Value.Expires - time.GetUtcNow() < halfLife)
            context.Response.Cookies.Append(options.CookieName, Create(lease.Backend.Id, options), new CookieOptions
            {
                HttpOnly = true,
                Secure = options.SecureCookie,
                SameSite = SameSiteMode.Lax,
                Path = "/hubs",
                MaxAge = TimeSpan.FromMinutes(options.LifetimeMinutes)
            });
        return lease;
    }

    internal string Create(string backendId, AffinityOptions options)
    {
        var expires = time.GetUtcNow().AddMinutes(options.LifetimeMinutes).ToUnixTimeSeconds();
        var payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(backendId)) + "." + expires.ToString(CultureInfo.InvariantCulture);
        return payload + "." + Base64Url.EncodeToString(Sign(payload, options));
    }

    /// <summary>Null nếu cookie thiếu, bị sửa hoặc hết hạn.</summary>
    internal (string BackendId, DateTimeOffset Expires)? Read(string? cookie, AffinityOptions options)
    {
        if (cookie is not { Length: > 0 and < 512 } || cookie.Split('.') is not [var id, var expires, var signature]) return null;
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(Base64Url.DecodeFromChars(signature), Sign(id + "." + expires, options))) return null;
            // Từ đây nội dung do chính LB tạo ra nên có thể tin tưởng.
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(expires, CultureInfo.InvariantCulture));
            return expiresAt <= time.GetUtcNow() ? null : (Encoding.UTF8.GetString(Base64Url.DecodeFromChars(id)), expiresAt);
        }
        catch (FormatException) { return null; }
    }

    private static byte[] Sign(string payload, AffinityOptions options) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.Key), Encoding.UTF8.GetBytes(payload));
}

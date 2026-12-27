using System.Net;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace ChatApp.LoadBalancer.Proxy;

/// <summary>Quy tắc header dùng chung cho HTTP và WebSocket.</summary>
public static class ProxyHeaders
{
    // Header chỉ có nghĩa trên một chặng kết nối (RFC 9110, mục 7.6.1).
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "HTTP2-Settings"
    };

    // LB tự đặt lại các header này. Giá trị client gửi lên không đáng tin nên bị bỏ.
    private static readonly HashSet<string> Replaced = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Expect", "Forwarded", "X-Real-IP",
        "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Forwarded-Port", "X-Forwarded-Prefix"
    };

    /// <summary>Các header của client được chuyển tới backend, kèm X-Forwarded-* do LB đặt.</summary>
    public static IEnumerable<KeyValuePair<string, string[]>> ForBackend(HttpContext context, string affinityCookie)
    {
        var connection = ConnectionTokens(context.Request.Headers.Connection);
        foreach (var (name, values) in context.Request.Headers)
        {
            if (name.StartsWith(':') || HopByHop.Contains(name) || Replaced.Contains(name) || connection.Contains(name)) continue;
            if (name.Equals(HeaderNames.Cookie, StringComparison.OrdinalIgnoreCase))
            {
                if (WithoutCookie(values, affinityCookie) is { Length: > 0 } cookies) yield return new(name, [cookies]);
                continue;
            }
            yield return new(name, values.Select(v => v ?? "").ToArray());
        }
        // Ghi đè chứ không nối thêm: backend chỉ tin một hop và dùng IP này để rate limit.
        if (ClientIp(context) is { } ip) yield return new("X-Forwarded-For", [ip]);
        yield return new("X-Forwarded-Proto", [context.Request.Scheme]);
        yield return new("X-Forwarded-Host", [context.Request.Host.Value ?? ""]);
    }

    public static void CopyToClient(HttpResponseMessage source, HttpResponse target)
    {
        source.Headers.NonValidated.TryGetValues(HeaderNames.Connection, out var raw);
        var connection = ConnectionTokens(new StringValues(raw.ToArray()));
        foreach (var headers in new[] { source.Headers.NonValidated, source.Content.Headers.NonValidated })
            foreach (var (name, values) in headers)
                // Gán cả mảng để nhiều Set-Cookie vẫn là nhiều dòng riêng.
                if (!HopByHop.Contains(name) && !connection.Contains(name)) target.Headers[name] = values.ToArray();
    }

    /// <summary>
    /// Ghép địa chỉ backend với đường dẫn nguyên bản của client. Host luôn đến từ cấu hình; phần của
    /// client luôn bắt đầu bằng '/', nên không thể đổi đích.
    /// </summary>
    public static Uri BackendUri(Uri backend, HttpContext context, string rawTarget, string? scheme = null)
    {
        var target = rawTarget.StartsWith('/') ? rawTarget
            : context.Request.PathBase.Add(context.Request.Path).ToUriComponent() + context.Request.QueryString.ToUriComponent();
        // Tắt chuẩn hóa để %2F, dấu + ... trong query tới backend đúng từng ký tự.
        return new Uri($"{scheme ?? backend.Scheme}://{backend.Authority}{target}",
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
    }

    private static string? ClientIp(HttpContext context)
    {
        IPAddress? ip = context.Connection.RemoteIpAddress;
        return ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4().ToString() : ip?.ToString();
    }

    private static HashSet<string> ConnectionTokens(StringValues values) => values
        .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string WithoutCookie(StringValues values, string excluded) => string.Join("; ", values
        .SelectMany(v => (v ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .Where(pair => !pair.StartsWith(excluded + "=", StringComparison.Ordinal)));
}

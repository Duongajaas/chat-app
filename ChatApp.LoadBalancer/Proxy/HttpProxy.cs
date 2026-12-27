using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using Microsoft.AspNetCore.Http.Features;

namespace ChatApp.LoadBalancer.Proxy;

public sealed class HttpProxy : IDisposable
{
    private readonly BackendPool _pool;
    private readonly SettingsStore _settings;
    private readonly SessionAffinity _affinity;
    private readonly CancellationToken _stopping;
    private readonly ILogger<HttpProxy> _logger;

    // Một HttpMessageInvoker dùng chung cho cả vòng đời process: tái sử dụng kết nối tới backend và trả
    // response ngay khi có header (không buffer, tương đương HttpCompletionOption.ResponseHeadersRead).
    private readonly HttpMessageInvoker _client;

    public HttpProxy(BackendPool pool, SettingsStore settings, SessionAffinity affinity, IHostApplicationLifetime lifetime, ILogger<HttpProxy> logger)
    {
        (_pool, _settings, _affinity, _stopping, _logger) = (pool, settings, affinity, lifetime.ApplicationStopping, logger);
        _client = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(settings.Current.Timeouts.ConnectSeconds),
            // Ngắn hơn keep-alive 130 giây của Kestrel để hiếm khi dùng phải kết nối backend vừa đóng.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            RequestHeaderEncodingSelector = (_, _) => Encoding.Latin1,
            ResponseHeaderEncodingSelector = (_, _) => Encoding.Latin1
        });
    }

    public async Task ForwardAsync(HttpContext context, bool isHub)
    {
        var settings = _settings.Current;
        var request = context.Request;
        var maxBody = settings.MaxBodyBytesFor(request.Path.Value ?? "");
        if (request.ContentLength > maxBody)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Nội dung gửi lên quá lớn.");
            return;
        }
        // Chặn cả body dạng chunked, vốn không khai báo trước kích thước.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = maxBody;

        var hasBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? request.ContentLength > 0;
        var canRetry = !hasBody && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method));

        Backend? failed = null;
        while (true)
        {
            using var lease = isHub ? _affinity.Acquire(context, webSocket: false, failed) : _pool.Acquire(exclude: failed);
            if (lease == null)
            {
                if (failed != null) await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "Máy chủ không phản hồi.");
                else await WriteUnavailableAsync(context);
                return;
            }
            // Chỉ thử lại đúng một lần, trên backend khác, khi chưa có gì được gửi cho client.
            if (await TryForwardAsync(context, lease, settings, isHub, hasBody, mayRetry: canRetry && failed == null)) return;
            failed = lease.Backend;
        }
    }

    /// <returns>false nếu backend lỗi và request được phép thử lại trên backend khác.</returns>
    private async Task<bool> TryForwardAsync(HttpContext context, BackendLease lease, LoadBalancerOptions settings, bool isHub, bool hasBody, bool mayRetry)
    {
        var backend = lease.Backend;
        var headerLimit = TimeSpan.FromSeconds(isHub ? settings.Timeouts.HubSeconds : settings.Timeouts.ResponseHeadersSeconds);
        var idleLimit = TimeSpan.FromSeconds(isHub ? settings.Timeouts.HubSeconds : settings.Timeouts.StreamIdleSeconds);
        using var timeout = new ActivityTimeout(headerLimit);
        // Long polling và SSE có thể mở vô hạn, nên phải tự kết thúc khi LB đang tắt.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, timeout.Token,
            isHub ? _stopping : CancellationToken.None);
        var body = hasBody ? new StreamingRequestContent(context.Request, backend, timeout, headerLimit) : null;
        using var message = CreateRequest(context, backend, settings, body);
        var started = Stopwatch.GetTimestamp();
        var responseReceived = false;
        try
        {
            using var response = await _client.SendAsync(message, cancel.Token);
            responseReceived = true;
            backend.AddResponseTime(Stopwatch.GetElapsedTime(started));
            // 502/504 do backend trả về cũng là lỗi hạ tầng. 500 và 503 thì không tính: đó là lỗi ứng dụng
            // hoặc lỗi PostgreSQL/Redis dùng chung, nếu mở mạch vì chúng thì cả ba backend bị loại cùng lúc.
            lease.Report(response.StatusCode is not (HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout));

            context.Response.StatusCode = (int)response.StatusCode;
            ProxyHeaders.CopyToClient(response, context.Response);
            await CopyBodyAsync(response, context, backend, timeout, idleLimit, cancel.Token);
            backend.CountResult((int)response.StatusCode < 500);
            return true;
        }
        catch (Exception ex)
        {
            if (body?.ClientError is { } clientError && !timeout.Expired)
            {
                // Lỗi ở phía client: vượt giới hạn body, gửi quá chậm hoặc ngắt giữa chừng.
                if (clientError is BadHttpRequestException bad && !context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
                    await WriteErrorAsync(context, bad.StatusCode, "Yêu cầu không hợp lệ.");
                else context.Abort();
                return true;
            }
            if (context.RequestAborted.IsCancellationRequested) return true;
            if (isHub && _stopping.IsCancellationRequested) { context.Abort(); return true; }

            var timedOut = timeout.Expired || ex is OperationCanceledException;
            if (!timedOut && ex is not (HttpRequestException or IOException)) throw;

            lease.Report(false);
            backend.CountResult(false);
            _logger.LogWarning("{Method} {Path} failed on {Backend}: {Reason}", context.Request.Method, context.Request.Path,
                backend.Id, timedOut ? "timeout" : (ex as HttpRequestException)?.HttpRequestError.ToString() ?? "connection lost");

            // Response đã bắt đầu rồi đứt giữa chừng: ngắt hẳn để client biết dữ liệu bị thiếu.
            if (responseReceived) { context.Abort(); return true; }
            if (mayRetry && !timedOut) return false;
            await WriteErrorAsync(context, timedOut ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway, "Máy chủ không phản hồi.");
            return true;
        }
    }

    private static HttpRequestMessage CreateRequest(HttpContext context, Backend backend, LoadBalancerOptions settings, HttpContent? body)
    {
        var rawTarget = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        var message = new HttpRequestMessage(HttpMethod.Parse(context.Request.Method), ProxyHeaders.BackendUri(backend.Address, context, rawTarget))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = body
        };
        // SocketsHttpHandler tự gửi lại request không có Content nếu kết nối đứt trước khi có response.
        // Qua SSH tunnel, backend có thể đã xử lý xong lúc đó, nên thao tác ghi không body (ví dụ chấp
        // nhận lời mời) sẽ bị thực hiện hai lần. Gắn một body rỗng để tắt hành vi này.
        var method = context.Request.Method;
        if (body == null && !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method)))
            message.Content = new ByteArrayContent([]);

        message.Headers.Host = context.Request.Host.Value;
        foreach (var (name, values) in ProxyHeaders.ForBackend(context, settings.Affinity.CookieName))
            if (!message.Headers.TryAddWithoutValidation(name, values)) message.Content?.Headers.TryAddWithoutValidation(name, values);
        return message;
    }

    private static async Task CopyBodyAsync(HttpResponseMessage response, HttpContext context, Backend backend, ActivityTimeout timeout, TimeSpan idleLimit, CancellationToken ct)
    {
        timeout.Restart(idleLimit);
        // Không biết trước độ dài, ví dụ SSE: gửi header ngay vì dữ liệu đầu tiên có thể đến rất muộn.
        if (response.Content.Headers.ContentLength == null) await context.Response.Body.FlushAsync(ct);

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamingRequestContent.BufferSize);
        try
        {
            while (true)
            {
                timeout.Restart(idleLimit);
                var read = await source.ReadAsync(buffer, ct);
                timeout.Pause();
                if (read == 0) return;
                backend.AddReceived(read);
                // Kestrel đẩy dữ liệu ra socket sau mỗi lần ghi, và chờ ở đây nếu client nhận chậm.
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static Task WriteUnavailableAsync(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "5";
        return WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Dịch vụ tạm thời gián đoạn. Vui lòng thử lại.");
    }

    /// <summary>Cùng dạng JSON { message } mà frontend đang đọc từ ChatApp.</summary>
    public static async Task WriteErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { message }, context.RequestAborted);
    }

    public void Dispose() => _client.Dispose();
}

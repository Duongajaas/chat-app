using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using ChatApp.LoadBalancer.Backends;
using ChatApp.LoadBalancer.Configuration;
using Microsoft.AspNetCore.Http.Features;

namespace ChatApp.LoadBalancer.Proxy;

public sealed class WebSocketProxy : IDisposable
{
    private const int BufferSize = 4 * 1024;
    private readonly SettingsStore _settings;
    private readonly SessionAffinity _affinity;
    private readonly CancellationToken _stopping;
    private readonly ILogger<WebSocketProxy> _logger;
    private readonly HttpMessageInvoker _client;

    public WebSocketProxy(SettingsStore settings, SessionAffinity affinity, IHostApplicationLifetime lifetime, ILogger<WebSocketProxy> logger)
    {
        (_settings, _affinity, _stopping, _logger) = (settings, affinity, lifetime.ApplicationStopping, logger);
        _client = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(settings.Current.Timeouts.ConnectSeconds),
            RequestHeaderEncodingSelector = (_, _) => Encoding.Latin1
        });
    }

    public async Task ForwardAsync(HttpContext context)
    {
        var settings = _settings.Current;
        using var lease = _affinity.Acquire(context, webSocket: true);
        if (lease == null) { await HttpProxy.WriteUnavailableAsync(context); return; }

        // Kết nối backend trước, chấp nhận client sau: nếu backend từ chối, client vẫn nhận mã HTTP đúng.
        using var backend = await ConnectAsync(context, lease, settings);
        if (backend == null) return;
        using var client = await context.WebSockets.AcceptWebSocketAsync(backend.SubProtocol);
        await RelayAsync(client, backend, lease.Backend, settings);
        lease.Backend.CountResult(true);
    }

    private async Task<ClientWebSocket?> ConnectAsync(HttpContext context, BackendLease lease, LoadBalancerOptions settings)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols) socket.Options.AddSubProtocol(protocol);
        foreach (var (name, values) in ProxyHeaders.ForBackend(context, settings.Affinity.CookieName))
            // Sec-WebSocket-* thuộc về từng chặng; ClientWebSocket tự tạo bộ của nó.
            if (!name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase))
                socket.Options.SetRequestHeader(name, string.Join(", ", values));
        socket.Options.SetRequestHeader("Host", context.Request.Host.Value);

        using var timeout = new ActivityTimeout(TimeSpan.FromSeconds(settings.Timeouts.ResponseHeadersSeconds));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, timeout.Token, _stopping);
        var rawTarget = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        var started = Stopwatch.GetTimestamp();
        try
        {
            await socket.ConnectAsync(ProxyHeaders.BackendUri(lease.Backend.Address, context, rawTarget, "ws"), _client, cancel.Token);
            lease.Backend.AddResponseTime(Stopwatch.GetElapsedTime(started));
            lease.Report(true);
            return socket;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpRequestException or IOException)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            if (context.RequestAborted.IsCancellationRequested) return null;
            if (_stopping.IsCancellationRequested) { await HttpProxy.WriteUnavailableAsync(context); return null; }

            // Backend có trả lời nhưng từ chối nâng cấp (401, 404...): chuyển nguyên mã đó cho client.
            if (status >= 400 && status is not (StatusCodes.Status502BadGateway or StatusCodes.Status504GatewayTimeout))
            {
                lease.Report(true);
                lease.Backend.CountResult(status < 500);
                context.Response.StatusCode = status;
                return null;
            }
            var timedOut = timeout.Expired || ex.InnerException is OperationCanceledException;
            lease.Report(false);
            lease.Backend.CountResult(false);
            _logger.LogWarning("WebSocket {Path} failed on {Backend}: {Reason}", context.Request.Path, lease.Backend.Id, timedOut ? "timeout" : "connection failed");
            await HttpProxy.WriteErrorAsync(context, timedOut ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway, "Máy chủ không phản hồi.");
            return null;
        }
    }

    /// <summary>
    /// Hai vòng lặp độc lập, mỗi vòng đọc một socket và là nơi duy nhất ghi vào socket kia. Nhờ vậy mỗi
    /// socket không bao giờ có hai thao tác đọc hoặc hai thao tác ghi cùng lúc.
    /// </summary>
    private async Task RelayAsync(WebSocket client, WebSocket backend, Backend stats, LoadBalancerOptions settings)
    {
        var idleLimit = TimeSpan.FromSeconds(settings.Timeouts.HubSeconds);
        using var idle = new ActivityTimeout(idleLimit);
        // Không gắn RequestAborted: client rớt thì thao tác đọc tự báo lỗi, và backend vẫn cần nhận close frame.
        using var session = CancellationTokenSource.CreateLinkedTokenSource(idle.Token);
        // Khi LB tắt, chỉ ngừng đọc từ backend: vòng backend->client vẫn gửi được close frame cho client.
        using var fromBackend = CancellationTokenSource.CreateLinkedTokenSource(session.Token, _stopping);

        var upstream = PumpAsync(client, backend, stats.AddSent, session.Token, session.Token);
        var downstream = PumpAsync(backend, client, stats.AddReceived, fromBackend.Token, session.Token);
        await Task.WhenAny(upstream, downstream);
        // Một chiều đã xong: chiều còn lại chỉ có thêm ít giây để hoàn tất close handshake.
        session.CancelAfter(TimeSpan.FromSeconds(settings.Timeouts.CloseSeconds));
        await Task.WhenAll(upstream, downstream);

        async Task PumpAsync(WebSocket source, WebSocket target, Action<long> count, CancellationToken receive, CancellationToken send)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (true)
                {
                    ValueWebSocketReceiveResult result;
                    try { result = await source.ReceiveAsync(buffer.AsMemory(), receive); }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
                    {
                        // Phía nguồn đứt đột ngột: báo cho phía kia. Mã khác 1000 khiến SignalR tự reconnect.
                        await CloseAsync(target, WebSocketCloseStatus.EndpointUnavailable, null, send);
                        return;
                    }
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await CloseAsync(target, source.CloseStatus, source.CloseStatusDescription, send);
                        return;
                    }
                    idle.Restart(idleLimit);
                    count(result.Count);
                    // Giữ nguyên loại và cờ EndOfMessage nên ranh giới message không đổi.
                    await target.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, send);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Không ghi được vào phía đích: hủy luôn nguồn để vòng lặp còn lại kết thúc.
                target.Abort();
                source.Abort();
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus? status, string? description, CancellationToken ct)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        // 1005 (Empty) nghĩa là "không kèm mã", và API yêu cầu description phải là null.
        var empty = status is null or WebSocketCloseStatus.Empty;
        await socket.CloseOutputAsync(empty ? WebSocketCloseStatus.Empty : status!.Value, empty ? null : description, ct);
    }

    public void Dispose() => _client.Dispose();
}

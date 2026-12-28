using System.Buffers;
using System.Net;
using ChatApp.LoadBalancer.Backends;

namespace ChatApp.LoadBalancer.Proxy;

/// <summary>
/// Chuyển body của client sang backend theo từng khối nhỏ. Chỉ đọc khối tiếp theo khi khối trước đã
/// được ghi xong, nên backend chậm sẽ làm chậm client (backpressure) thay vì dồn dữ liệu vào RAM.
/// </summary>
internal sealed class StreamingRequestContent(HttpRequest request, Backend backend, ActivityTimeout timeout, TimeSpan limit) : HttpContent
{
    internal const int BufferSize = 16 * 1024;

    /// <summary>Lỗi khi đọc từ client (ngắt kết nối, vượt giới hạn...): không phải lỗi của backend.</summary>
    public Exception? ClientError { get; private set; }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                int read;
                timeout.Pause();
                try { read = await request.Body.ReadAsync(buffer, cancellationToken); }
                catch (Exception ex) { ClientError = ex; throw; }
                timeout.Restart(limit);
                if (read == 0) return;
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                backend.AddSent(read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override bool TryComputeLength(out long length)
    {
        length = request.ContentLength ?? 0;
        return request.ContentLength.HasValue;
    }
}

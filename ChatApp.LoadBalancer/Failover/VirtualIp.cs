using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using ChatApp.LoadBalancer.Configuration;

namespace ChatApp.LoadBalancer.Failover;

/// <summary>IP public dùng chung: tại một thời điểm chỉ gắn vào một ip-config của một máy.</summary>
public interface IVirtualIp
{
    /// <summary>Id của ip-config đang giữ IP; null nếu IP không gắn vào đâu.</summary>
    Task<string?> HolderAsync(CancellationToken ct);
    /// <summary>Gỡ IP khỏi máy đang giữ (nếu có) rồi gắn vào máy này.</summary>
    Task TakeAsync(string? holder, CancellationToken ct);
}

/// <summary>
/// Gọi thẳng Azure REST API bằng managed identity của VM, nên không có mật khẩu nào nằm trên máy.
/// Tương đương hai lệnh "az network nic ip-config update".
/// </summary>
public sealed class AzureVirtualIp(HttpMessageInvoker http, FailoverOptions options, TimeProvider time) : IVirtualIp
{
    private const string ApiVersion = "?api-version=2023-09-01";
    private const string TokenUrl = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fmanagement.azure.com%2F";
    private string _token = "";
    private DateTimeOffset _tokenExpires;

    public async Task<string?> HolderAsync(CancellationToken ct) =>
        (string?)(await SendAsync(HttpMethod.Get, options.PublicIpId, null, ct))["properties"]?["ipConfiguration"]?["id"];

    public async Task TakeAsync(string? holder, CancellationToken ct)
    {
        // Chỉ được gỡ IP khỏi đúng máy kia; IP nằm ở chỗ lạ nghĩa là có người đang thay đổi hạ tầng.
        if (holder != null)
        {
            if (!holder.Equals(options.PeerIpConfigId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The virtual IP is attached to an unexpected resource; refusing to move it.");
            await SetPublicIpAsync(holder, null, ct);
        }
        await SetPublicIpAsync(options.IpConfigId, options.PublicIpId, ct);
    }

    private async Task SetPublicIpAsync(string ipConfigId, string? publicIpId, CancellationToken ct)
    {
        var nicId = ipConfigId[..ipConfigId.IndexOf("/ipConfigurations/", StringComparison.OrdinalIgnoreCase)];
        var nic = await SendAsync(HttpMethod.Get, nicId, null, ct);
        var ipConfig = nic["properties"]!["ipConfigurations"]!.AsArray()
            .Single(c => ipConfigId.Equals((string?)c!["id"], StringComparison.OrdinalIgnoreCase))!["properties"]!.AsObject();
        if (publicIpId == null) ipConfig.Remove("publicIPAddress");
        else ipConfig["publicIPAddress"] = new JsonObject { ["id"] = publicIpId };

        // PUT ghi đè cả card mạng: If-Match bảo đảm không xóa mất thay đổi của người khác giữa GET và PUT.
        await SendAsync(HttpMethod.Put, nicId, nic, ct);
        // Azure trả lời trước khi làm xong. Phải chờ, vì IP chưa gỡ hẳn thì không gắn được vào máy khác.
        while ((string?)(nic = await SendAsync(HttpMethod.Get, nicId, null, ct))["properties"]!["provisioningState"] is var state && state != "Succeeded")
        {
            if (state is "Failed" or "Canceled") throw new InvalidOperationException($"Azure could not update the network interface: {state}.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), time, ct);
        }
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string id, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "https://management.azure.com" + id + ApiVersion);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        if (body != null)
        {
            request.Content = new StringContent(body.ToJsonString(), new MediaTypeHeaderValue("application/json"));
            if ((string?)body["etag"] is { } etag) request.Headers.TryAddWithoutValidation("If-Match", etag);
        }
        return await ReadAsync(request, ct);
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (time.GetUtcNow() < _tokenExpires) return _token;
        using var request = new HttpRequestMessage(HttpMethod.Get, TokenUrl);
        request.Headers.Add("Metadata", "true");
        var answer = await ReadAsync(request, ct);
        _token = (string)answer["access_token"]!;
        _tokenExpires = time.GetUtcNow().AddSeconds(double.Parse((string)answer["expires_in"]!, System.Globalization.CultureInfo.InvariantCulture) - 300);
        return _token;
    }

    private async Task<JsonNode> ReadAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode) return JsonNode.Parse(text)!;
        // Chỉ đưa mã lỗi vào log; phần message của Azure chứa subscription id.
        string? code = null;
        try { code = JsonNode.Parse(text)?["error"] is JsonObject error ? (string?)error["code"] : null; } catch (System.Text.Json.JsonException) { }
        throw new HttpRequestException($"{request.RequestUri!.Host} answered {(int)response.StatusCode} {code} to {request.Method}.");
    }
}

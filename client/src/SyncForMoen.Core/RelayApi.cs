using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SyncForMoen.Core;

/// <summary>中繼站的 HTTP 部分：建立診所、登記配對碼、用配對碼加入。</summary>
public sealed class RelayApi(HttpClient http)
{
    public RelayApi() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(20) }) { }

    /// <summary>第一台電腦：用管理員密碼建立診所，同時產生診所金鑰。</summary>
    public async Task<DeviceConfig> CreateClinicAsync(string relayUrl, string adminToken, string deviceName, CancellationToken ct = default)
    {
        var baseUrl = NormalizeUrl(relayUrl);
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/clinics") { Content = JsonContent.Create(new { deviceName }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken.Trim());
        var res = await SendAsync<CreatedDevice>(req, ct);
        return new DeviceConfig
        {
            RelayUrl = baseUrl, ClinicId = res.ClinicId!, DeviceId = res.DeviceId, Token = res.Token,
            DeviceName = deviceName, ClinicKey = ClinicCrypto.NewClinicKey(),
        };
    }

    /// <summary>已加入的電腦產生一組配對碼（10 分鐘有效、只能用一次）。</summary>
    public async Task<string> CreatePairingCodeAsync(DeviceConfig config, CancellationToken ct = default)
    {
        var code = Pairing.NewCode();
        var lookupId = await Task.Run(() => Pairing.LookupId(code), ct);
        var (salt, wrapped) = await Task.Run(() => Pairing.WrapClinicKey(code, config.ClinicKey), ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, config.RelayUrl + "/api/pairing")
        {
            Content = JsonContent.Create(new { lookupId, salt, wrappedKey = wrapped }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Credential);
        await SendAsync<JsonElement>(req, ct);
        return code;
    }

    /// <summary>新電腦輸入配對碼加入診所。</summary>
    public async Task<(DeviceConfig Config, long LatestSeq)> JoinAsync(string relayUrl, string code, string deviceName, CancellationToken ct = default)
    {
        var normalized = Pairing.Normalize(code) ?? throw new RelayApiException("code_format", "配對碼格式不對，應該是 8 個英文字母或數字");
        var baseUrl = NormalizeUrl(relayUrl);
        var lookupId = await Task.Run(() => Pairing.LookupId(normalized), ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/pairing/redeem")
        {
            Content = JsonContent.Create(new { lookupId, deviceName }),
        };
        var res = await SendAsync<CreatedDevice>(req, ct);
        var key = await Task.Run(() => Pairing.UnwrapClinicKey(normalized, res.Salt!, res.WrappedKey!), ct);
        var config = new DeviceConfig
        {
            RelayUrl = baseUrl, ClinicId = res.ClinicId!, DeviceId = res.DeviceId, Token = res.Token,
            DeviceName = deviceName, ClinicKey = key,
        };
        return (config, res.LatestSeq);
    }

    public static string NormalizeUrl(string url)
    {
        var u = url.Trim().TrimEnd('/');
        if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            u = "https://" + u;
        return Uri.TryCreate(u, UriKind.Absolute, out _) ? u : throw new RelayApiException("bad_url", "中繼站網址格式不對");
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage req, CancellationToken ct)
    {
        HttpResponseMessage res;
        try { res = await http.SendAsync(req, ct); }
        catch (HttpRequestException e) { throw new RelayApiException("network", "連不上中繼站，請檢查網路和網址", e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new RelayApiException("timeout", "中繼站沒有回應，請稍後再試", e); }

        using (res)
        {
            if (res.IsSuccessStatusCode)
                return (await res.Content.ReadFromJsonAsync<T>(JsonOptions.Default, ct))!;
            string? code = null;
            try { code = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString(); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { }
            throw res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new RelayApiException("unauthorized", "密碼或憑證不對"),
                HttpStatusCode.NotFound when code == "code_not_found" => new RelayApiException(code, "找不到這組配對碼，可能打錯、已過期（10 分鐘）或已經用過"),
                _ when code == "bad_name" => new RelayApiException(code, "電腦名稱要 1 到 40 字"),
                _ => new RelayApiException(code ?? "http_" + (int)res.StatusCode, $"中繼站回覆錯誤（{(int)res.StatusCode}）"),
            };
        }
    }

    private sealed record CreatedDevice(string? ClinicId, string DeviceId, string Token, long LatestSeq, string? Salt, string? WrappedKey);
}

public sealed class RelayApiException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

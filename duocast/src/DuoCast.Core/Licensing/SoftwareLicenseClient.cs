using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DuoCast.Licensing;

public sealed record LicenseCallResult(bool Ok, LicenseLease? Lease, string? DeviceToken, string Message, bool NetworkError);

/// <summary>
/// 授权 API 客户端：POST {base}/api/software-licenses/{trial,activate,refresh,deactivate}。
/// body 契约：productId/deviceId/deviceName，activate 加 code，refresh/deactivate 加 deviceToken；
/// 返回 lease + deviceToken。无硬编码密钥，deviceToken 只存本机。
/// </summary>
public sealed class SoftwareLicenseClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public SoftwareLicenseClient(HttpClient? http = null, string? baseUrl = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _baseUrl = SoftwareLicense.ResolveBaseUrl(baseUrl);
    }

    public string BaseUrl => _baseUrl;

    public Task<LicenseCallResult> TrialAsync(string deviceId, string deviceName, CancellationToken ct = default) =>
        PostAsync("trial", deviceId, deviceName, code: null, deviceToken: null, ct);

    public Task<LicenseCallResult> ActivateAsync(string deviceId, string deviceName, string code, CancellationToken ct = default) =>
        PostAsync("activate", deviceId, deviceName, code.Trim(), deviceToken: null, ct);

    public Task<LicenseCallResult> RefreshAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default) =>
        PostAsync("refresh", deviceId, deviceName, code: null, deviceToken, ct);

    public Task<LicenseCallResult> DeactivateAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default) =>
        PostAsync("deactivate", deviceId, deviceName, code: null, deviceToken, ct);

    private async Task<LicenseCallResult> PostAsync(
        string action, string deviceId, string deviceName, string? code, string? deviceToken, CancellationToken ct)
    {
        var payload = new System.Collections.Generic.Dictionary<string, string>
        {
            ["productId"] = SoftwareLicense.ProductId,
            ["deviceId"] = deviceId,
            ["deviceName"] = deviceName
        };
        if (code != null)
        {
            payload["code"] = code;
        }

        if (deviceToken != null)
        {
            payload["deviceToken"] = deviceToken;
        }

        try
        {
            using var content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(
                $"{_baseUrl}/api/software-licenses/{action}", content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new LicenseCallResult(false, null, null,
                    SoftwareLicense.DescribeError((int)response.StatusCode, body), NetworkError: false);
            }

            // deactivate 成功可能不回 lease：只要 2xx 就算解绑完成。
            if (action == "deactivate")
            {
                return new LicenseCallResult(true, null, null, "本机已解绑，激活名额已释放。", NetworkError: false);
            }

            return SoftwareLicense.TryParseResponse(body, out var lease, out var token)
                ? new LicenseCallResult(true, lease, token, "授权已更新。", NetworkError: false)
                : new LicenseCallResult(false, null, null,
                    "授权服务器返回了无法识别的数据，请稍后再试。", NetworkError: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new LicenseCallResult(false, null, null,
                "暂时联系不上授权服务器，请检查网络后重试。", NetworkError: true);
        }
    }
}

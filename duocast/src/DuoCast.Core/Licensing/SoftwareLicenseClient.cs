using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DuoCast.Licensing;

/// <summary>一次授权 API 调用的结果。</summary>
public sealed record LicenseCallResult(
    bool Ok,
    int StatusCode,
    string? Lease,
    string? DeviceToken,
    string? ErrorCode,
    string Message,
    bool NetworkError);

public interface ILicenseApi
{
    Task<LicenseCallResult> TrialAsync(string deviceId, string deviceName, CancellationToken ct = default);
    Task<LicenseCallResult> ActivateAsync(string deviceId, string deviceName, string code, CancellationToken ct = default);
    Task<LicenseCallResult> RefreshAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default);
    Task<LicenseCallResult> DeactivateAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default);
}

/// <summary>
/// Meteor Store 授权 API 客户端：<c>POST {base}/api/software-licenses/{trial,activate,refresh,deactivate}</c>。
/// 请求体：productId/deviceId/deviceName（activate 加 code；refresh/deactivate 加 deviceToken）。
/// 成功返回 <c>{ "lease": "MSL1...", "deviceToken": "..." }</c>，deactivate 只要求 2xx。
/// 只用无凭据 HTTPS、15 秒超时、64 KiB 响应上限、拒绝重定向（对齐 XNook/XIsland 客户端约束）。
/// </summary>
public sealed class SoftwareLicenseClient : ILicenseApi
{
    private const int MaxResponseBytes = SoftwareLicense.MaxResponseBytes;
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public SoftwareLicenseClient(HttpMessageHandler? handler = null, string? baseUrl = null, TimeSpan? timeout = null)
    {
        var httpHandler = handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        _http = new HttpClient(httpHandler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(15)
        };
        _baseUrl = SoftwareLicense.ResolveBaseUrl(baseUrl);
    }

    public SoftwareLicenseClient(HttpClient http, string? baseUrl = null)
    {
        _http = http;
        _baseUrl = SoftwareLicense.ResolveBaseUrl(baseUrl);
    }

    public string BaseUrl => _baseUrl;

    public Task<LicenseCallResult> TrialAsync(string deviceId, string deviceName, CancellationToken ct = default) =>
        PostAsync("trial", deviceId, deviceName, code: null, deviceToken: null, ct);

    public Task<LicenseCallResult> ActivateAsync(string deviceId, string deviceName, string code, CancellationToken ct = default) =>
        PostAsync("activate", deviceId, deviceName, code: code.Trim(), deviceToken: null, ct);

    public Task<LicenseCallResult> RefreshAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default) =>
        PostAsync("refresh", deviceId, deviceName, code: null, deviceToken, ct);

    public Task<LicenseCallResult> DeactivateAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default) =>
        PostAsync("deactivate", deviceId, deviceName, code: null, deviceToken, ct);

    private async Task<LicenseCallResult> PostAsync(
        string action,
        string deviceId,
        string deviceName,
        string? code,
        string? deviceToken,
        CancellationToken ct)
    {
        if (!TryValidateBaseUrl(_baseUrl, out var baseError))
        {
            return Invalid(baseError);
        }

        var payload = new Dictionary<string, string>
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
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/software-licenses/{action}");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;

            if (status is >= 300 and < 400)
            {
                return Invalid("授权服务返回重定向，已拒绝。");
            }

            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            {
                return Invalid("授权服务响应过大。");
            }

            var body = await ReadBodyLimitedAsync(response.Content, ct).ConfigureAwait(false);
            if (body == null)
            {
                return Invalid("授权服务响应过大。");
            }

            if (status is < 200 or >= 300)
            {
                var (errorCode, serverMessage) = ParseError(body);
                return new LicenseCallResult(
                    false, status, null, null, errorCode,
                    SoftwareLicense.DescribeError(status, errorCode, serverMessage),
                    NetworkError: false);
            }

            if (action == "deactivate")
            {
                return new LicenseCallResult(true, status, null, null, null, "本机已解绑，激活名额已释放。", false);
            }

            if (!TryParseLeaseResponse(body, out var lease, out var token))
            {
                return Invalid("授权服务器返回了无法识别的数据，请稍后再试。");
            }

            return new LicenseCallResult(true, status, lease, token, null, "授权已更新。", false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new LicenseCallResult(
                false, 0, null, null, null,
                "暂时无法连接授权服务；已有授权可在离线期限内继续使用。",
                NetworkError: true);
        }
    }

    private static async Task<string?> ReadBodyLimitedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static bool TryParseLeaseResponse(string body, out string lease, out string deviceToken)
    {
        lease = string.Empty;
        deviceToken = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("lease", out var leaseNode) || leaseNode.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("deviceToken", out var tokenNode) || tokenNode.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            lease = leaseNode.GetString() ?? string.Empty;
            deviceToken = tokenNode.GetString() ?? string.Empty;
            return lease.Length is > 0 and <= SoftwareLicense.MaxLeaseBytes
                && deviceToken.Length is > 0 and <= 4096;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (string? Code, string? Message) ParseError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var code = root.TryGetProperty("code", out var codeNode) && codeNode.ValueKind == JsonValueKind.String
                ? codeNode.GetString()
                : null;
            var message = root.TryGetProperty("message", out var messageNode) && messageNode.ValueKind == JsonValueKind.String
                ? messageNode.GetString()
                : root.TryGetProperty("error", out var errorNode) && errorNode.ValueKind == JsonValueKind.String
                    ? errorNode.GetString()
                    : null;
            return (code, message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static bool TryValidateBaseUrl(string baseUrl, out string error)
    {
        error = string.Empty;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            error = "授权服务地址无效。";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "授权服务必须使用无凭据的 HTTPS 地址。";
            return false;
        }

        return true;
    }

    private static LicenseCallResult Invalid(string message) =>
        new(false, 0, null, null, null, message, NetworkError: false);
}
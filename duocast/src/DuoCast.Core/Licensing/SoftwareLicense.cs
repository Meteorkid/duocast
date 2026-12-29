using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DuoCast.Licensing;

/// <summary>服务端签发的离线租约载荷（MSL1）。时间为 Unix 秒。</summary>
public sealed class LicensePayload
{
    public int Version { get; init; }
    public string ProductId { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public string LicenseId { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public double IssuedAt { get; init; }
    public double ExpiresAt { get; init; }
    public double? EntitlementExpiresAt { get; init; }

    /// <summary>离线可用截止 = 租约到期与使用权到期中较早者。</summary>
    public double Deadline => Math.Min(ExpiresAt, EntitlementExpiresAt ?? ExpiresAt);

    public bool IsTrial => string.Equals(Kind, "trial", StringComparison.Ordinal);
}

public sealed class LicenseLeaseException : Exception
{
    public LicenseLeaseException(string message) : base(message) { }
}

public enum LicenseStateKind
{
    /// <summary>当前构建未配置授权公钥（开发/自行构建），不启用激活门。</summary>
    Unconfigured,

    /// <summary>本机还没有可用的签名租约，需要联网开始试用或输入激活码。</summary>
    NeedsConnection,

    /// <summary>试用期内。</summary>
    Trial,

    /// <summary>已激活（月/年/永久）且租约有效。</summary>
    Paid,

    /// <summary>租约或使用权已到期。</summary>
    Expired,

    /// <summary>授权被服务端拒绝（解绑/撤销）或本地状态异常。</summary>
    Invalid
}

/// <summary>授权状态（给界面展示用）。只有 Trial / Paid 放行核心功能。</summary>
public sealed record LicenseStatus(
    LicenseStateKind State,
    string Kind,
    string Message,
    DateTimeOffset? Deadline,
    DateTimeOffset? EntitlementEndsAt,
    int DaysLeft,
    bool CanDeactivate,
    bool Enforcement)
{
    /// <summary>是否放行核心功能：试用/已激活/未配置公钥（开发构建）放行；到期、需联网、被拒绝都不放行。</summary>
    public bool Allowed => State is LicenseStateKind.Unconfigured or LicenseStateKind.Trial or LicenseStateKind.Paid;
}

/// <summary>本机持久化的授权记录，存 %AppData%\DuoCast\license.json（与 settings.json 分开）。</summary>
public sealed class LicenseRecord
{
    public string? Lease { get; set; }
    public string? DeviceToken { get; set; }
    public double LastSeen { get; set; }
    public bool ServerBlocked { get; set; }
    public string? ServerBlockedReason { get; set; }
}

/// <summary>
/// Meteor Store 统一授权协议（MSL1）的客户端侧校验。
///
/// 官方构建内置生产公钥（公钥不是密钥）；租约格式
/// <c>MSL1.&lt;base64url(JSON)&gt;.&lt;base64url(Ed25519 签名)&gt;</c>，
/// 签名原文是 ASCII <c>MSL1.</c> 与原始 payload 段拼接。客户端先验签，
/// 再校验产品、设备、字段和时间关系，不信任本地文件里的明文。
/// 源码按 GPL-3.0 开放：任何人都可以 fork 去掉激活门自行构建分发。
/// </summary>
public static class SoftwareLicense
{
    public const string ProductId = "duocast";
    public const int MaxDevices = 3;
    public const int TrialDays = 7;
    public const int OfflineLeaseDays = 7;
    public const double MaxLeaseSeconds = 7 * 86400.0;
    public const double TrialSeconds = 7 * 86400.0;
    public const double ClockToleranceSeconds = 300.0;
    public const int MaxLeaseBytes = 16 * 1024;
    public const int MaxResponseBytes = 64 * 1024;
    public const string DefaultBaseUrl = "https://www.imagentx.top";

    /// <summary>
    /// 官方构建的生产公钥：32 字节 Ed25519 原始公钥的 Base64。
    /// SHA-256 指纹 feea02bdbb70c8aad874eb326b3ba601f825a3ceaf039254aaa1091288ca424e，
    /// 与 XIsland / XNook 使用的是同一把网站公钥。公钥不是密钥，私钥只在网站服务端。
    /// </summary>
    public const string DefaultPublicKeyBase64 = "0oTFwKPqO6tnzKLB0mRnayEzlCZFN2POgvKY1MTB918=";

    public const string PublicKeyEnv = "DUOCAST_LICENSE_PUBLIC_KEY";
    public const string ApiBaseEnv = "DUOCAST_LICENSE_API_BASE";
    public const string ApiBaseAltEnv = "DUOCAST_LICENSE_API_BASE_URL";

    /// <summary>API 根地址：显式参数 &gt; 环境变量 &gt; 生产默认值。</summary>
    public static string ResolveBaseUrl(string? configured = null)
    {
        var value = FirstNonEmpty(
            configured,
            Environment.GetEnvironmentVariable(ApiBaseEnv),
            Environment.GetEnvironmentVariable(ApiBaseAltEnv));
        return value == null ? DefaultBaseUrl : value.Trim().TrimEnd('/');
    }

    /// <summary>
    /// 解析 Ed25519 公钥（32 字节原始公钥的 Base64）。显式参数/环境变量可覆盖默认生产公钥；
    /// 环境变量设为空/"none"/"off" 或给了无效值时返回 null（视为未配置的开发构建）。
    /// </summary>
    public static byte[]? ResolvePublicKey(string? configured = null)
    {
        var raw = configured;
        var fromEnv = false;
        if (raw == null)
        {
            raw = Environment.GetEnvironmentVariable(PublicKeyEnv);
            fromEnv = raw != null;
        }

        if (raw != null)
        {
            var trimmed = raw.Trim();
            if (fromEnv && (trimmed.Length == 0
                || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
        }
        else
        {
            raw = DefaultPublicKeyBase64;
        }

        try
        {
            var bytes = Convert.FromBase64String(raw.Trim());
            if (bytes.Length != 32)
            {
                return null;
            }

            foreach (var b in bytes)
            {
                if (b != 0)
                {
                    return bytes;
                }
            }

            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string PublicKeyFingerprint(byte[] publicKey) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(publicKey)).ToLowerInvariant();

    /// <summary>校验 MSL1 租约签名与字段。失败抛 <see cref="LicenseLeaseException"/>。</summary>
    public static LicensePayload VerifyLease(string lease, byte[] publicKey, string expectedDeviceId)
    {
        if (string.IsNullOrEmpty(lease) || lease.Length > MaxLeaseBytes)
        {
            throw new LicenseLeaseException("授权凭证长度无效");
        }

        var parts = lease.Split('.');
        if (parts.Length != 3 || parts[0] != "MSL1")
        {
            throw new LicenseLeaseException("授权凭证版本无效");
        }

        var segment = parts[1];
        if (segment.Length == 0)
        {
            throw new LicenseLeaseException("授权凭证缺少载荷");
        }

        var signatureBytes = DecodeBase64Url(parts[2]);
        if (signatureBytes == null)
        {
            throw new LicenseLeaseException("授权凭证签名编码无效");
        }

        if (signatureBytes.Length != 64)
        {
            throw new LicenseLeaseException("授权凭证签名格式无效");
        }

        var payloadBytes = DecodeBase64Url(segment);
        if (payloadBytes == null)
        {
            throw new LicenseLeaseException("授权凭证载荷编码无效");
        }

        if (publicKey == null || publicKey.Length != 32)
        {
            throw new LicenseLeaseException("授权公钥无效");
        }

        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
        var message = Encoding.ASCII.GetBytes("MSL1." + segment);
        verifier.BlockUpdate(message, 0, message.Length);
        if (!verifier.VerifySignature(signatureBytes))
        {
            throw new LicenseLeaseException("授权凭证签名校验失败");
        }

        return ParsePayload(payloadBytes, expectedDeviceId);
    }

    private static LicensePayload ParsePayload(byte[] payloadBytes, string expectedDeviceId)
    {
        LicensePayload payload;
        try
        {
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new LicenseLeaseException("授权凭证载荷格式无效");
            }

            payload = new LicensePayload
            {
                Version = GetInt(root, "version") ?? 0,
                ProductId = GetString(root, "productId") ?? string.Empty,
                DeviceId = GetString(root, "deviceId") ?? string.Empty,
                LicenseId = GetString(root, "licenseId") ?? string.Empty,
                Kind = GetString(root, "kind") ?? string.Empty,
                IssuedAt = GetDouble(root, "issuedAt") ?? double.NaN,
                ExpiresAt = GetDouble(root, "expiresAt") ?? double.NaN,
                EntitlementExpiresAt = GetOptionalDouble(root, "entitlementExpiresAt")
            };
        }
        catch (JsonException)
        {
            throw new LicenseLeaseException("授权凭证载荷格式无效");
        }

        if (payload.Version != 1
            || payload.ProductId != ProductId
            || payload.DeviceId != expectedDeviceId
            || string.IsNullOrEmpty(payload.LicenseId)
            || payload.LicenseId.Length > 200
            || !double.IsFinite(payload.IssuedAt)
            || !double.IsFinite(payload.ExpiresAt)
            || payload.IssuedAt <= 0
            || payload.ExpiresAt <= payload.IssuedAt
            || payload.ExpiresAt - payload.IssuedAt > MaxLeaseSeconds)
        {
            throw new LicenseLeaseException("授权凭证字段无效");
        }

        if (payload.Kind == "lifetime")
        {
            if (payload.EntitlementExpiresAt != null)
            {
                throw new LicenseLeaseException("永久授权不应有使用权截止时间");
            }
        }
        else
        {
            if (payload.Kind is not ("trial" or "monthly" or "annual"))
            {
                throw new LicenseLeaseException("授权类型无效");
            }

            var end = payload.EntitlementExpiresAt;
            if (end == null || !double.IsFinite(end.Value) || end.Value <= payload.IssuedAt)
            {
                throw new LicenseLeaseException("授权凭证缺少使用权截止时间");
            }

            if (payload.ExpiresAt > end.Value)
            {
                throw new LicenseLeaseException("授权凭证超过使用权期限");
            }

            if (payload.Kind == "trial" && end.Value - payload.IssuedAt > TrialSeconds)
            {
                throw new LicenseLeaseException("试用凭证超过 7 天");
            }
        }

        return payload;
    }

    /// <summary>把服务端业务错误码/HTTP 状态翻译成可操作的中文提示。</summary>
    public static string DescribeError(int statusCode, string? code, string? serverMessage)
    {
        switch (code)
        {
            case "invalid_code":
            case "code_not_found":
            case "license_not_found":
                return "激活码无效或不适用于 DuoCast，请核对后重试。";
            case "device_limit":
            case "device_limit_exceeded":
            case "too_many_devices":
                return $"这个激活码已绑满 {MaxDevices} 台设备。请先在旧设备上解绑或到网站账户页移除旧设备，再回来激活。";
            case "already_activated":
                return "该设备已激活，请关闭后重新打开软件自动刷新授权。";
            case "trial_used":
            case "invalid_trial":
            case "trial_expired":
                return "本机试用已结束，请输入激活码继续使用。";
            case "expired":
            case "license_expired":
                return "授权已到期，请输入新的激活码或续费。";
            case "device_revoked":
            case "revoked":
            case "license_revoked":
                return "授权已撤销或已解绑，请重新输入激活码。";
            case "product_mismatch":
                return "该激活码不适用于 DuoCast，请核对产品后重试。";
            case "rate_limited":
                return "请求过于频繁，请稍后再试。";
            case "unavailable":
                return "授权服务暂不可用，请稍后再试；你的设置与数据不受影响。";
        }

        if (!string.IsNullOrWhiteSpace(serverMessage) && ContainsCjk(serverMessage))
        {
            return serverMessage.Trim();
        }

        return statusCode switch
        {
            400 or 404 or 422 => "授权请求无效，请核对激活码后重试。",
            401 or 403 => "授权校验未通过，请重新输入激活码。",
            409 => "授权状态冲突，请稍后再试或到网站账户页查看设备。",
            429 => "请求过于频繁，请稍后再试。",
            >= 500 => "授权服务暂不可用，请稍后再试；你的设置与数据不受影响。",
            _ => "授权服务器返回异常，请稍后再试。"
        };
    }

    internal static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var c in text)
        {
            if (c >= '\u4e00' && c <= '\u9fff')
            {
                return true;
            }
        }

        return false;
    }

    private static byte[]? DecodeBase64Url(string value)
    {
        if (value.Length == 0)
        {
            return null;
        }

        foreach (var c in value)
        {
            var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok)
            {
                return null;
            }
        }

        var standard = value.Replace('-', '+').Replace('_', '/');
        var padded = standard + new string('=', (4 - standard.Length % 4) % 4);
        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement node, string name)
    {
        if (node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static int? GetInt(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (value.TryGetInt32(out var result))
        {
            return result;
        }

        return null;
    }

    private static double? GetDouble(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return value.TryGetDouble(out var result) ? result : null;
    }

    private static double? GetOptionalDouble(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number)
        {
            return double.NaN;
        }

        return value.TryGetDouble(out var result) ? result : double.NaN;
    }

    public static string FormatUnixTime(double seconds) =>
        DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(seconds)).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
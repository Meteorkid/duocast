using System;
using System.Text.Json;

namespace DuoCast.Licensing;

/// <summary>
/// 官方构建的授权租约（lease）。源码按 GPL-3.0 开放：这道门只定位官方构建 /
/// 支持权益，任何人都可以 fork 源码、去掉激活门后按 GPL-3.0 自行分发（见 README）。
/// </summary>
public sealed class LicenseLease
{
    public string ProductId { get; set; } = SoftwareLicense.ProductId;

    /// <summary>trial（7 天试用）或 paid（激活码激活）；未知值按 trial 处理，不放宽。</summary>
    public string Kind { get; set; } = "trial";

    public DateTimeOffset? IssuedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public int MaxDevices { get; set; } = SoftwareLicense.MaxDevices;

    public int? DeviceCount { get; set; }

    public bool IsPaid => string.Equals(Kind, "paid", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Kind, "activated", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Kind, "permanent", StringComparison.OrdinalIgnoreCase);
}

public enum LicenseAccess
{
    /// <summary>试用期内。</summary>
    Trial,

    /// <summary>已激活且租约有效。</summary>
    Paid,

    /// <summary>租约刚过期且联系不上服务器，离线宽限期内先放行。</summary>
    OfflineGrace,

    /// <summary>锁定核心功能；设置与数据保留，激活入口保留。</summary>
    Locked
}

public sealed record LicenseDecision(LicenseAccess Access, string Message)
{
    public bool Allowed => Access != LicenseAccess.Locked;
}

/// <summary>本机持久化的授权状态。与 settings.json 分开存，锁定永不碰用户设置。</summary>
public sealed class LicenseState
{
    public string DeviceId { get; set; } = string.Empty;

    public string? DeviceToken { get; set; }

    public LicenseLease? Lease { get; set; }

    /// <summary>首次运行（本地）时间：服务器不可达时本地 7 天试用的起点。</summary>
    public DateTimeOffset? FirstSeenAt { get; set; }

    public DateTimeOffset? LastRefreshAt { get; set; }
}

public static class SoftwareLicense
{
    public const string ProductId = "duocast";
    public const int TrialDays = 7;
    public const int MaxDevices = 3;

    /// <summary>租约过期后联系不上服务器时的离线宽限天数。</summary>
    public const int OfflineGraceDays = 7;

    public const string DefaultBaseUrl = "https://www.imagentx.top";

    /// <summary>base URL 可配置（环境变量 DUOCAST_LICENSE_API_BASE），无硬编码密钥。</summary>
    public static string ResolveBaseUrl(string? configured)
    {
        var value = string.IsNullOrWhiteSpace(configured)
            ? Environment.GetEnvironmentVariable("DUOCAST_LICENSE_API_BASE")
            : configured;
        return string.IsNullOrWhiteSpace(value) ? DefaultBaseUrl : value.Trim().TrimEnd('/');
    }

    /// <summary>
    /// 判定当前能否使用核心功能。serverReachable=false 表示刚尝试联系服务器失败；
    /// 此时过期租约在宽限期内放行，试用则按本地首次运行时间算 7 天。
    /// </summary>
    public static LicenseDecision Evaluate(LicenseState state, DateTimeOffset now, bool serverReachable)
    {
        var lease = state.Lease;
        if (lease?.ExpiresAt is DateTimeOffset expires)
        {
            if (now < expires)
            {
                return lease.IsPaid
                    ? new LicenseDecision(LicenseAccess.Paid, "已激活，感谢支持。")
                    : new LicenseDecision(LicenseAccess.Trial,
                        $"免费试用中，到期日 {expires.LocalDateTime:yyyy-MM-dd}。输入激活码可长期使用（最多 {MaxDevices} 台设备）。");
            }

            if (!serverReachable && now < expires.AddDays(OfflineGraceDays))
            {
                return new LicenseDecision(LicenseAccess.OfflineGrace,
                    "暂时联系不上授权服务器，离线宽限期内可继续使用；联网后会自动刷新。");
            }

            return new LicenseDecision(LicenseAccess.Locked, lease.IsPaid
                ? "授权已到期或已被解绑。你的设置与数据都还在，重新输入激活码即可恢复。"
                : $"7 天试用已结束。你的设置与数据都还在，输入激活码即可继续使用（最多 {MaxDevices} 台设备，可解绑换机）。");
        }

        // 还没有服务器租约：本地首次运行起 7 天试用，避免离线首装被直接锁死；
        // 联网后以服务器 trial 租约为准（同一 deviceId 不会重复发试用）。
        var firstSeen = state.FirstSeenAt ?? now;
        if (now < firstSeen.AddDays(TrialDays))
        {
            return new LicenseDecision(LicenseAccess.Trial,
                $"免费试用中（共 {TrialDays} 天）。输入激活码可长期使用（最多 {MaxDevices} 台设备）。");
        }

        return new LicenseDecision(LicenseAccess.Locked,
            $"7 天试用已结束。你的设置与数据都还在，输入激活码即可继续使用（最多 {MaxDevices} 台设备，可解绑换机）。");
    }

    /// <summary>容错解析服务器响应：{ lease: {...}, deviceToken } 或平铺字段。</summary>
    public static bool TryParseResponse(string json, out LicenseLease? lease, out string? deviceToken)
    {
        lease = null;
        deviceToken = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            deviceToken = GetString(root, "deviceToken") ?? GetString(root, "device_token");
            var node = root.TryGetProperty("lease", out var inner) && inner.ValueKind == JsonValueKind.Object
                ? inner
                : root;

            var expires = GetDate(node, "expiresAt") ?? GetDate(node, "expires_at")
                ?? GetDate(node, "validUntil") ?? GetDate(node, "trialEndsAt") ?? GetDate(node, "trial_ends_at");
            var kind = GetString(node, "kind") ?? GetString(node, "type") ?? GetString(node, "status") ?? "trial";

            // 永久激活可能不给 expiresAt：按远未来处理，但仍靠 refresh 校验解绑/吊销。
            if (expires == null && (kind.Contains("paid", StringComparison.OrdinalIgnoreCase)
                || kind.Contains("permanent", StringComparison.OrdinalIgnoreCase)
                || kind.Contains("activated", StringComparison.OrdinalIgnoreCase)))
            {
                expires = DateTimeOffset.UtcNow.AddYears(100);
            }

            if (expires == null)
            {
                return false;
            }

            lease = new LicenseLease
            {
                ProductId = GetString(node, "productId") ?? ProductId,
                Kind = kind,
                IssuedAt = GetDate(node, "issuedAt") ?? GetDate(node, "issued_at"),
                ExpiresAt = expires,
                MaxDevices = GetInt(node, "maxDevices") ?? MaxDevices,
                DeviceCount = GetInt(node, "deviceCount") ?? GetInt(node, "devices")
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>把服务器错误翻译成可操作的中文提示。</summary>
    public static string DescribeError(int statusCode, string body)
    {
        var text = body ?? string.Empty;
        if (statusCode == 409 || text.Contains("device_limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("max_devices", StringComparison.OrdinalIgnoreCase)
            || text.Contains("too_many_devices", StringComparison.OrdinalIgnoreCase))
        {
            return $"这个激活码已绑满 {MaxDevices} 台设备。请先在旧设备上点「解绑本机」，再回来激活。";
        }

        if (statusCode is 400 or 404 or 422
            || text.Contains("invalid_code", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not_found", StringComparison.OrdinalIgnoreCase))
        {
            return "激活码无效，请核对后重试（注意不要多复制空格）。";
        }

        if (statusCode is 401 or 403)
        {
            return "授权校验未通过（可能已解绑或被吊销），请重新输入激活码。";
        }

        return "授权服务器暂时不可用，请稍后再试；你的设置与数据不受影响。";
    }

    private static string? GetString(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var result)
            ? result
            : null;

    private static DateTimeOffset? GetDate(JsonElement node, string name)
    {
        var text = GetString(node, name);
        return text != null && DateTimeOffset.TryParse(text, out var parsed) ? parsed : null;
    }
}

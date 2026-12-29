using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace DuoCast.Licensing;

/// <summary>授权状态读取结果：Error 非空表示读盘失败（不等于"没有记录"）。</summary>
public sealed record LicenseLoadResult(LicenseRecord? Record, string? Error);

/// <summary>本地授权记录存储（生产实现存 %AppData%\DuoCast\license.json，测试用内存实现）。</summary>
public interface ILicenseStore
{
    LicenseLoadResult Load();

    /// <summary>原子保存；成功返回 null，失败返回错误信息。</summary>
    string? Save(LicenseRecord record);
}

public sealed record LicenseActionResult(bool Ok, string Message, LicenseStatus Status);

/// <summary>
/// 授权会话：判断、申请试用、刷新、激活、解绑。语义对齐 XIsland/XNook 的 MeteorLicenseCore：
/// 启动先恢复并验签离线租约，再联网刷新；只有当前有效且通过 Ed25519 验签的租约才放行；
/// 服务端明确拒绝（401/403/404/410）立即持久化阻止状态；时钟回拨不能复活过期租约；
/// 本地状态读/写失败时阻止放行，避免把已撤销/已解绑的旧租约重新读回来。
/// </summary>
public sealed class LicenseSession
{
    private enum StateKind
    {
        Unconfigured,
        NeedsConnection,
        Active,
        Expired,
        Invalid
    }

    private readonly ILicenseStore _store;
    private readonly ILicenseApi _api;
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly byte[]? _publicKey;
    private readonly Func<double> _nowSeconds;
    private readonly Stopwatch _anchorInstant = Stopwatch.StartNew();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LicenseRecord _record;
    private double _anchorTime;
    private bool _storageFailed;
    private bool _needsReload;
    private string? _lastError;
    private StateKind _state = StateKind.Unconfigured;
    private LicensePayload? _active;
    private string? _invalidReason;

    public LicenseSession(
        ILicenseStore store,
        ILicenseApi api,
        string deviceId,
        string deviceName,
        byte[]? publicKey,
        Func<double>? nowSeconds = null)
    {
        _store = store;
        _api = api;
        _deviceId = deviceId ?? string.Empty;
        _deviceName = Truncate(deviceName ?? "Windows", 100);
        _publicKey = publicKey;
        _nowSeconds = nowSeconds ?? DefaultNow;

        var now = _nowSeconds();
        var load = _store.Load();
        if (load.Error != null)
        {
            _record = new LicenseRecord { LastSeen = now };
            _storageFailed = true;
            _needsReload = true;
            _lastError = load.Error;
        }
        else
        {
            _record = load.Record ?? new LicenseRecord { LastSeen = now };
        }

        _anchorTime = Math.Max(now, _record.LastSeen);
        CheckAccess();
    }

    public string DeviceId => _deviceId;

    public LicenseStatus Status => BuildStatus();

    /// <summary>重新读盘恢复（若之前失败）并按当前时间重算状态。</summary>
    public LicenseStatus RefreshStatus()
    {
        RecoverStorage();
        CheckAccess();
        return BuildStatus();
    }

    /// <summary>启动流程：先验本地租约，再联网刷新（有设备令牌）或申请 7 天试用（没有令牌）。</summary>
    public async Task<LicenseActionResult> StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            RecoverStorage();
            CheckAccess();
            if (_publicKey == null || string.IsNullOrEmpty(_deviceId) || _storageFailed || _record.ServerBlocked)
            {
                return new LicenseActionResult(Status.Allowed, Status.Message, Status);
            }

            var result = !string.IsNullOrEmpty(_record.DeviceToken)
                ? await RefreshInnerAsync(ct).ConfigureAwait(true)
                : await TrialInnerAsync(ct).ConfigureAwait(true);

            RecoverStorage();
            CheckAccess();
            return new LicenseActionResult(result.Ok, result.Message, Status);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>联网刷新已有租约（需要设备令牌）。</summary>
    public async Task<LicenseActionResult> RefreshAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            RecoverStorage();
            CheckAccess();
            if (_publicKey == null || string.IsNullOrEmpty(_deviceId) || _storageFailed || _record.ServerBlocked
                || string.IsNullOrEmpty(_record.DeviceToken))
            {
                return new LicenseActionResult(false, Status.Message, Status);
            }

            var result = await RefreshInnerAsync(ct).ConfigureAwait(true);
            CheckAccess();
            return new LicenseActionResult(result.Ok, result.Message, Status);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>用激活码激活本机。</summary>
    public async Task<LicenseActionResult> ActivateAsync(string code, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            RecoverStorage();
            if (_storageFailed)
            {
                CheckAccess();
                return new LicenseActionResult(false, _lastError ?? "授权状态不可读，请稍后再试。", Status);
            }

            var trimmed = (code ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return new LicenseActionResult(false, "请先输入激活码。", Status);
            }

            if (trimmed.Length > 512)
            {
                return new LicenseActionResult(false, "激活码长度无效。", Status);
            }

            if (_publicKey == null)
            {
                return new LicenseActionResult(false, "此版本尚未配置授权公钥，请联系开发者获取正式版本。", Status);
            }

            if (string.IsNullOrEmpty(_deviceId))
            {
                return new LicenseActionResult(false, "无法建立本机设备标识。", Status);
            }

            var result = await _api.ActivateAsync(_deviceId, _deviceName, trimmed, ct).ConfigureAwait(true);
            if (!result.Ok)
            {
                _lastError = result.Message;
                CheckAccess();
                return new LicenseActionResult(false, result.Message, Status);
            }

            var error = Accept(result.Lease!, result.DeviceToken!);
            return error == null
                ? new LicenseActionResult(true, "激活成功，本机已绑定（最多 3 台，可随时解绑换机）。", Status)
                : new LicenseActionResult(false, error, Status);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>解绑本机（需要联网由服务端确认；成功后必须重新激活）。</summary>
    public async Task<LicenseActionResult> DeactivateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            RecoverStorage();
            if (_storageFailed)
            {
                CheckAccess();
                return new LicenseActionResult(false, _lastError ?? "授权状态不可读，请稍后再试。", Status);
            }

            var token = _record.DeviceToken;
            if (string.IsNullOrEmpty(token))
            {
                _lastError = "当前设备没有可解绑的授权。";
                CheckAccess();
                return new LicenseActionResult(false, _lastError, Status);
            }

            if (string.IsNullOrEmpty(_deviceId))
            {
                return new LicenseActionResult(false, "无法建立本机设备标识。", Status);
            }

            var result = await _api.DeactivateAsync(_deviceId, _deviceName, token, ct).ConfigureAwait(true);
            if (result.Ok)
            {
                _record.Lease = null;
                _record.DeviceToken = null;
                _record.ServerBlocked = true;
                _record.ServerBlockedReason = "本机授权已解绑，输入激活码重新绑定。";
                _lastError = _record.ServerBlockedReason;
                _active = null;
                _state = StateKind.NeedsConnection;
                var saveError = _store.Save(_record);
                if (saveError != null)
                {
                    _storageFailed = true;
                    _lastError = saveError;
                    CheckAccess();
                    return new LicenseActionResult(false, saveError, Status);
                }

                CheckAccess();
                return new LicenseActionResult(
                    true, "本机已解绑，名额已释放。设置与数据都保留，重新激活即可恢复。", Status);
            }

            _lastError = result.Message;
            if (!result.NetworkError && result.StatusCode is 401 or 403 or 404 or 410)
            {
                _record.ServerBlocked = true;
                _record.ServerBlockedReason = result.Message;
                var saveError = _store.Save(_record);
                if (saveError != null)
                {
                    _storageFailed = true;
                    _lastError = saveError;
                }
            }

            CheckAccess();
            return new LicenseActionResult(false, result.Message, Status);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LicenseActionResult> TrialInnerAsync(CancellationToken ct)
    {
        var result = await _api.TrialAsync(_deviceId, _deviceName, ct).ConfigureAwait(true);
        if (!result.Ok)
        {
            _lastError = result.Message;
            return new LicenseActionResult(false, result.Message, Status);
        }

        var error = Accept(result.Lease!, result.DeviceToken!);
        return error == null
            ? new LicenseActionResult(true, "已开始 7 天免费试用。", Status)
            : new LicenseActionResult(false, error, Status);
    }

    private async Task<LicenseActionResult> RefreshInnerAsync(CancellationToken ct)
    {
        if (_publicKey == null)
        {
            return new LicenseActionResult(false, "此版本尚未配置授权公钥，请联系开发者获取正式版本。", Status);
        }

        if (_storageFailed)
        {
            return new LicenseActionResult(false, _lastError ?? "授权状态不可读，已阻止覆盖。", Status);
        }

        if (_record.ServerBlocked)
        {
            return new LicenseActionResult(
                false, _lastError ?? _record.ServerBlockedReason ?? "授权已失效，请重新激活或联系管理员。", Status);
        }

        var token = _record.DeviceToken;
        if (string.IsNullOrEmpty(token))
        {
            return new LicenseActionResult(false, "没有可刷新的设备令牌。", Status);
        }

        var result = await _api.RefreshAsync(_deviceId, _deviceName, token, ct).ConfigureAwait(true);
        if (result.Ok)
        {
            var error = Accept(result.Lease!, string.IsNullOrEmpty(result.DeviceToken) ? token : result.DeviceToken);
            return error == null
                ? new LicenseActionResult(true, "授权已刷新。", Status)
                : new LicenseActionResult(false, error, Status);
        }

        _lastError = result.Message;
        if (!result.NetworkError && result.StatusCode is 401 or 403 or 404 or 410)
        {
            _record.ServerBlocked = true;
            _record.ServerBlockedReason = result.Message;
            var saveError = _store.Save(_record);
            if (saveError != null)
            {
                _storageFailed = true;
                _lastError = saveError;
            }
        }

        return new LicenseActionResult(false, _lastError!, Status);
    }

    private string? Accept(string lease, string deviceToken)
    {
        if (_publicKey == null)
        {
            _lastError = "当前构建未配置授权公钥。";
            return _lastError;
        }

        LicensePayload payload;
        try
        {
            payload = SoftwareLicense.VerifyLease(lease, _publicKey, _deviceId);
        }
        catch (LicenseLeaseException ex)
        {
            _lastError = ex.Message;
            return _lastError;
        }

        var localNow = _nowSeconds();
        if (Math.Abs(localNow - payload.IssuedAt) > SoftwareLicense.ClockToleranceSeconds)
        {
            _lastError = "本机时间与授权服务器不一致，请校准系统时间后重试。";
            return _lastError;
        }

        var now = Math.Max(localNow, payload.IssuedAt);
        if (now >= payload.Deadline)
        {
            _lastError = "授权或离线使用期限已到，请联网验证或续费。";
            return _lastError;
        }

        var record = new LicenseRecord
        {
            Lease = lease,
            DeviceToken = deviceToken,
            LastSeen = now,
            ServerBlocked = false,
            ServerBlockedReason = null
        };
        var saveError = _store.Save(record);
        if (saveError != null)
        {
            _storageFailed = true;
            _lastError = saveError;
            _state = StateKind.Invalid;
            _invalidReason = saveError;
            _active = null;
            return saveError;
        }

        _record = record;
        _anchorTime = now;
        _anchorInstant.Restart();
        _lastError = null;
        _state = StateKind.Active;
        _active = payload;
        _invalidReason = null;
        return null;
    }

    /// <summary>初次读取失败时重新读盘；写入失败时只重试保存内存记录，绝不重新读旧文件覆盖已撤销状态。</summary>
    private void RecoverStorage()
    {
        if (!_storageFailed)
        {
            return;
        }

        if (_needsReload)
        {
            var load = _store.Load();
            if (load.Error == null)
            {
                var now = _nowSeconds();
                _record = load.Record ?? new LicenseRecord { LastSeen = now };
                _storageFailed = false;
                _needsReload = false;
                _lastError = null;
                _anchorTime = Math.Max(now, _record.LastSeen);
                _anchorInstant.Restart();
            }
            else
            {
                _lastError = load.Error;
            }

            return;
        }

        var saveError = _store.Save(_record);
        if (saveError == null)
        {
            _storageFailed = false;
            _lastError = null;
        }
        else
        {
            _lastError = saveError;
        }
    }

    private double EffectiveNow()
    {
        var elapsed = Math.Max(0.0, _anchorInstant.Elapsed.TotalSeconds);
        return Math.Max(_nowSeconds(), Math.Max(_record.LastSeen, _anchorTime + elapsed));
    }

    private void CheckAccess()
    {
        if (_publicKey == null)
        {
            _state = StateKind.Unconfigured;
            _active = null;
            return;
        }

        if (string.IsNullOrEmpty(_deviceId))
        {
            SetInvalid(_lastError ?? "无法建立本机设备标识。");
            return;
        }

        if (_storageFailed)
        {
            SetInvalid(_lastError ?? "无法读取授权状态。");
            return;
        }

        if (_record.ServerBlocked)
        {
            SetInvalid(_lastError ?? _record.ServerBlockedReason ?? "授权已失效，请重新激活或联系管理员。");
            return;
        }

        var effective = EffectiveNow();
        if (effective > _record.LastSeen)
        {
            _record.LastSeen = effective;
            var saveError = _store.Save(_record);
            if (saveError != null)
            {
                _storageFailed = true;
                _lastError = saveError;
                SetInvalid(saveError);
                return;
            }
        }

        if (string.IsNullOrEmpty(_record.Lease))
        {
            _state = StateKind.NeedsConnection;
            _active = null;
            return;
        }

        try
        {
            var payload = SoftwareLicense.VerifyLease(_record.Lease, _publicKey, _deviceId);
            if (effective < payload.Deadline)
            {
                _state = StateKind.Active;
                _active = payload;
                _invalidReason = null;
            }
            else
            {
                _state = StateKind.Expired;
                _active = null;
            }
        }
        catch (LicenseLeaseException ex)
        {
            _lastError = ex.Message;
            SetInvalid(ex.Message);
        }
    }

    private void SetInvalid(string reason)
    {
        _state = StateKind.Invalid;
        _active = null;
        _invalidReason = reason;
    }

    private LicenseStatus BuildStatus()
    {
        var enforcement = _publicKey != null;
        var canDeactivate = enforcement && !_storageFailed && !_record.ServerBlocked
            && !string.IsNullOrEmpty(_record.DeviceToken);

        switch (_state)
        {
            case StateKind.Unconfigured:
                return new LicenseStatus(
                    LicenseStateKind.Unconfigured, "trial",
                    "此版本尚未配置授权公钥，未启用试用/激活限制。",
                    null, null, 0, false, false);

            case StateKind.NeedsConnection:
                return new LicenseStatus(
                    LicenseStateKind.NeedsConnection, "trial",
                    _lastError ?? "请联网开始 7 天试用，或输入激活码。",
                    null, null, 0, canDeactivate, enforcement);

            case StateKind.Expired:
                return new LicenseStatus(
                    LicenseStateKind.Expired, _active?.Kind ?? "trial",
                    "授权或离线使用期限已到，请联网验证或续费；你的设置与数据都还在。",
                    null, null, 0, canDeactivate, enforcement);

            case StateKind.Invalid:
                return new LicenseStatus(
                    LicenseStateKind.Invalid, "trial",
                    _invalidReason ?? "授权已失效，请重新激活或联系管理员。",
                    null, null, 0, canDeactivate, enforcement);

            case StateKind.Active:
                var payload = _active!;
                var effective = EffectiveNow();
                var deadline = Unix(payload.Deadline);
                var entitlement = payload.EntitlementExpiresAt is double end ? Unix(end) : (DateTimeOffset?)null;
                if (payload.IsTrial)
                {
                    var remaining = Math.Max(0.0, payload.Deadline - effective);
                    var days = (int)Math.Ceiling(remaining / 86400.0);
                    var message = days > 0
                        ? $"免费试用中 · 剩余 {days} 天（至 {SoftwareLicense.FormatUnixTime(payload.Deadline)}）。输入激活码可长期使用（最多 {SoftwareLicense.MaxDevices} 台设备）。"
                        : $"免费试用中。输入激活码可长期使用（最多 {SoftwareLicense.MaxDevices} 台设备）。";
                    return new LicenseStatus(
                        LicenseStateKind.Trial, "trial", message, deadline, entitlement, days,
                        !string.IsNullOrEmpty(_record.DeviceToken), enforcement);
                }

                var licensed = payload.Kind switch
                {
                    "lifetime" => "已激活 · 永久授权，感谢支持。",
                    "annual" => $"已激活 · 一年授权（至 {SoftwareLicense.FormatUnixTime(payload.Deadline)}）。",
                    "monthly" => $"已激活 · 一个月授权（至 {SoftwareLicense.FormatUnixTime(payload.Deadline)}）。",
                    _ => "已激活，感谢支持。"
                };
                return new LicenseStatus(
                    LicenseStateKind.Paid, payload.Kind, licensed, deadline, entitlement, 0,
                    !string.IsNullOrEmpty(_record.DeviceToken), enforcement);

            default:
                return new LicenseStatus(
                    LicenseStateKind.Invalid, "trial", "授权状态异常。", null, null, 0, false, enforcement);
        }
    }

    private static DateTimeOffset Unix(double seconds) =>
        DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(seconds));

    private static double DefaultNow() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value.Substring(0, max);
}
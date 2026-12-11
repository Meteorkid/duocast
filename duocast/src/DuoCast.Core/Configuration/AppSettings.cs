using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DuoCast;

/// <summary>
/// 单个通道的会话状态。通道与设备是一对一绑定：设备为空表示这个槽位没插满。
/// 参数从「按设备记忆」里来（见 <see cref="AppSettings.Devices"/>），这里只是当前生效值。
/// </summary>
public sealed class ChannelState
{
    public string? DeviceId { get; set; }

    public double Volume { get; set; } = 52;

    public int DelayMs { get; set; }

    public float[] Eq { get; set; } = new float[Audio.TenBandEqualizer.BandCount];

    /// <summary>
    /// 会话内的静音状态。刻意标 JsonIgnore：只用于本次运行中通道数变化时保持 UI
    /// 与引擎一致，不写入设置，避免下次启动突然没声音。
    /// </summary>
    [JsonIgnore]
    public bool Muted { get; set; }

    public ChannelState Clone()
    {
        return new ChannelState
        {
            DeviceId = DeviceId,
            Volume = Volume,
            DelayMs = DelayMs,
            Eq = Eq.ToArray(),
            Muted = Muted
        };
    }
}

/// <summary>
/// 按端点（<c>MMDevice.ID</c>）记忆的音量 / 延迟 / EQ。
/// 键是稳定 ID，不是序号也不是友好名——插拔一次 <c>AudioDeviceID</c> 会变，<c>MMDevice.ID</c> 不会。
/// </summary>
public sealed class DeviceSettings
{
    public double Volume { get; set; } = 52;

    public int DelayMs { get; set; }

    public float[] Eq { get; set; } = new float[Audio.TenBandEqualizer.BandCount];

    /// <summary>
    /// 这台设备默认套用的 EQ 档案名（见 <see cref="AppSettings.EqProfiles"/>）。
    /// 有绑定就以档案曲线为准，没有才用 <see cref="Eq"/>。
    /// </summary>
    public string? EqProfile { get; set; }

    public DeviceSettings Clone()
    {
        return new DeviceSettings
        {
            Volume = Volume,
            DelayMs = DelayMs,
            Eq = Eq.ToArray(),
            EqProfile = EqProfile
        };
    }
}

/// <summary>采集范围：整机混音，或只采选定的几个进程。</summary>
public enum TapScope
{
    All = 0,
    Apps = 1
}

/// <summary>
/// 会话状态：下次启动要恢复的东西。
/// 只存「用户显式选择过」的内容，不存运行态（是否正在分发、电平、欠载计数等）。
/// 静音也刻意不存：静音是临时动作，下次启动突然没声音，人第一反应是「软件坏了」。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 设置 schema 版本。旧文件没有该字段时为 0，Normalize 会迁到当前版本 5。
    /// 新增字段时先加版本，再写迁移，不要靠“字段缺失猜默认值”。
    /// </summary>
    public int SchemaVersion { get; set; }

    public const int CurrentSchemaVersion = 5;

    // ── 全局项 ────────────────────────────────────────────────
    public int ChannelCount { get; set; } = 2;

    /// <summary>
    /// 环形缓冲目标水位（毫秒）= 端到端延迟。名字沿用旧字段以便旧配置平滑升级。
    /// 默认 50：与 mac 0.2 的默认值一致。WASAPI 的 50 ms 档位曾担心 15.6 ms
    /// 定时器边界，2026-12-09 在真机跑了 12.7 分钟（761 个采样秒）零欠载、
    /// 最大水位 58.1 ms，故把默认从 60 收到 50；老配置里已存的 60 不动。
    /// </summary>
    public int BufferMs { get; set; } = 50;

    public bool DriftCompensation { get; set; } = true;

    public bool LoopFile { get; set; } = true;

    public bool EqEnabled { get; set; } = true;

    /// <summary>
    /// 分发时是否静音「原输出」（默认关闭）。
    ///
    /// 默认关掉是有教训的：Windows 上静音会话会让回环数据一起归零（系统回环与进程回环都如此），
    /// 所以这个功能本来就要靠自检判「可不可用」，结论不稳定；更麻烦的是它**会留下状态**——
    /// 进程被强制结束 / 崩溃时来不及恢复，播放器就一直静音，
    /// 用户关掉 DuoCast、把默认设备切回耳机也没声音（实测遗留了 5 个会话的静音）。
    /// 需要它的人可以手动在 settings.json 里把它设成 true。
    /// </summary>
    public bool MuteOriginal { get; set; }

    /// <summary>
    /// 「中转端点」id（null = 不启用）。
    ///
    /// 干什么用：系统回环只能采**默认输出**，所以只要播放器往扬声器播，扬声器就必然出声，
    /// 程序无法既采又不让它响（静音会连采集一起失掉，已实测）。
    /// 唯一干净的解法是把播放器的输出搬到一个不出声的端点上，再分发到耳机——
    /// 而这个搬运动作如果靠用户手动改系统默认，随时会被 Windows/驱动改回去
    /// （实测 4 小时里就被改回扬声器，用户以为程序坏了）。
    ///
    /// 所以：启动分发时程序自己把默认切到它，停止/退出时切回原来的设备。
    /// 推荐值是显示器 HDMI 端点，或者虚拟声卡；**不要**填要出声的那台设备。
    /// </summary>
    public string? RelayDeviceId { get; set; }

    /// <summary>
    /// 切到中转端点前，系统默认输出的端点 id。
    ///
    /// 必须落盘：进程被强杀/崩溃时，内存里的 <c>_relayPreviousDefault</c> 会一起消失，
    /// 系统默认就永远留在不出声的中转端点上。下次启动先看这个字段，把默认搬回去。
    /// 正常停止/退出恢复后清空。
    /// </summary>
    public string? RelayPreviousDefaultId { get; set; }

    /// <summary>中转端点恢复时用于日志/提示的友好名，可为空。</summary>
    public string? RelayPreviousDefaultName { get; set; }

    public int Mode { get; set; }

    public string? CaptureDeviceId { get; set; }

    public string? LastFile { get; set; }

    public TapScope TapScope { get; set; } = TapScope.All;

    /// <summary>
    /// 只采这些 App。键优先是进程可执行文件的完整路径（小写），拿不到路径时退回进程名。
    ///
    /// 为什么不再把 PID 当持久身份：PID 会被系统复用，上次保存的 1234 这次可能属于
    /// 另一个完全无关的进程；按进程名恢复又会把「所有 chrome.exe」混成一个 App。
    /// 路径 + 显示名既能把同一 App 的多个进程归并，也能在重启后准确找回。
    /// </summary>
    public List<string> TapAppKeys { get; set; } = new();

    /// <summary>App 的显示名（如 “Google Chrome”），用于状态栏和找不到路径时的兜底匹配。</summary>
    public List<string> TapAppNames { get; set; } = new();

    /// <summary>只采这些进程（PID）。仅作运行态/旧配置兼容，启动恢复以 <see cref="TapAppKeys"/> 为准。</summary>
    public List<int> TapPids { get; set; } = new();

    /// <summary>旧版的进程名列表，只用于从 v2 及更早配置迁移。</summary>
    public List<string> TapProcessNames { get; set; } = new();

    public uint HotKeyModifiers { get; set; } = HotKeyDefaults.DefaultModifiers;

    public uint HotKeyKey { get; set; } = HotKeyDefaults.DefaultKey;

    public string HotKeyLabel { get; set; } = HotKeyDefaults.DefaultLabel;

    public bool StopOnLock { get; set; } = true;

    /// <summary>
    /// 登录 Windows 时自动启动到托盘（默认关闭）。
    ///
    /// 只启动控制面板，不会自动开始分发：登录后突然出声比不开机自启更糟。
    /// 注册项写在 HKCU\...\Run，不需要管理员；程序换路径后下次启动会修正。
    /// </summary>
    public bool StartWithWindows { get; set; }

    /// <summary>
    /// 连续多少分钟没有音频就自动停止分发（0 = 不自动停止）。
    /// 只提供 5 / 10 / 30 三档：给一个连续滑杆反而让人纠结，
    /// 而「放着不管」是这类后台程序的常态，默认必须关闭。
    /// </summary>
    public int IdleStopMinutes { get; set; }

    /// <summary>
    /// 命名的 EQ 档案：名字 → 10 段增益。
    /// 与「按设备记忆」分开：设备记忆是这台设备上次的临时状态，
    /// 档案是用户显式保存、可以绑给多台设备的曲线。
    /// </summary>
    public Dictionary<string, float[]> EqProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ── 按通道 / 按设备 ───────────────────────────────────────
    public List<ChannelState> Channels { get; set; } = new();

    public Dictionary<string, DeviceSettings> Devices { get; set; } = new(StringComparer.Ordinal);

    // ── 旧版（A/B 平铺）字段，只用于迁移 ───────────────────────
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OffsetA { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OffsetB { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? VolumeA { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? VolumeB { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? EqA { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? EqB { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceAId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceBId { get; set; }

    /// <summary>
    /// 把手改过的 json（或旧版本文件）收进合法范围。
    /// 任何一项越界都退回默认值，不让一个坏值把启动流程带崩。
    /// </summary>
    public void Normalize()
    {
        SchemaVersion = CurrentSchemaVersion;

        ChannelCount = Math.Clamp(ChannelCount <= 0 ? 2 : ChannelCount, 1, AudioLimits.MaxChannels);
        BufferMs = BufferMs switch
        {
            <= 45 => 40,
            <= 55 => 50,
            <= 70 => 60,
            <= 100 => 80,
            _ => 120,
        };
        Mode = Mode is >= 0 and <= 2 ? Mode : 0;

        if (string.IsNullOrWhiteSpace(HotKeyLabel))
        {
            HotKeyLabel = HotKeyDefaults.DefaultLabel;
            HotKeyModifiers = HotKeyDefaults.DefaultModifiers;
            HotKeyKey = HotKeyDefaults.DefaultKey;
        }

        if ((int)TapScope is not (0 or 1))
        {
            TapScope = TapScope.All;
        }

        TapPids ??= new List<int>();
        TapProcessNames ??= new List<string>();
        TapAppKeys ??= new List<string>();
        TapAppNames ??= new List<string>();

        TapPids = TapPids.Where(pid => pid > 0).Distinct().ToList();
        TapAppKeys = TapAppKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        TapAppNames = TapAppNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // v2 及更早只存了进程名。把它们迁成 App 键的“名字兜底”：
        // 老配置第一次启动仍能按名字找到 App，用户不用重新选一遍。
        if (TapAppKeys.Count == 0 && TapProcessNames.Count > 0)
        {
            TapAppKeys = TapProcessNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            TapAppNames = TapAppKeys.ToList();
        }

        if (TapScope == TapScope.Apps && TapAppKeys.Count == 0 && TapAppNames.Count == 0)
        {
            TapScope = TapScope.All;
        }

        RelayDeviceId = string.IsNullOrWhiteSpace(RelayDeviceId) ? null : RelayDeviceId.Trim();
        RelayPreviousDefaultId = string.IsNullOrWhiteSpace(RelayPreviousDefaultId)
            ? null
            : RelayPreviousDefaultId.Trim();
        RelayPreviousDefaultName = string.IsNullOrWhiteSpace(RelayPreviousDefaultName)
            ? null
            : RelayPreviousDefaultName.Trim();

        IdleStopMinutes = IdleStopMinutes is 5 or 10 or 30 ? IdleStopMinutes : 0;

        EqProfiles ??= new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

        var profiles = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in EqProfiles)
        {
            var name = pair.Key?.Trim();

            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (name.Length > 24)
            {
                name = name[..24];
            }

            // 上限只是防止设置文件被写成几千条把下拉框拖垮，正常用不到。
            if (profiles.Count >= 24 && !profiles.ContainsKey(name))
            {
                break;
            }

            profiles[name] = NormalizeBands(pair.Value);
        }

        EqProfiles = profiles;

        Devices ??= new Dictionary<string, DeviceSettings>(StringComparer.Ordinal);

        MigrateLegacy();

        Channels ??= new List<ChannelState>();

        // 通道数决定槽位数量；多出来的截断，缺的补默认值（A=78%，其余 52%）。
        while (Channels.Count < ChannelCount)
        {
            Channels.Add(new ChannelState { Volume = Channels.Count == 0 ? 78 : 52 });
        }

        if (Channels.Count > ChannelCount)
        {
            Channels.RemoveRange(ChannelCount, Channels.Count - ChannelCount);
        }

        for (var i = 0; i < Channels.Count; i++)
        {
            var channel = Channels[i];

            // 手改过的 json 可能出现 "channels": [null]，不能让它把启动流程带崩。
            if (channel == null)
            {
                channel = new ChannelState { Volume = i == 0 ? 78 : 52 };
                Channels[i] = channel;
            }

            channel.Volume = double.IsNaN(channel.Volume) ? (i == 0 ? 78 : 52) : Math.Clamp(channel.Volume, 0, 120);
            channel.DelayMs = Math.Clamp(channel.DelayMs, 0, 300);
            channel.Eq = NormalizeBands(channel.Eq);
        }

        foreach (var key in Devices.Keys.ToList())
        {
            var entry = Devices[key];
            if (entry == null)
            {
                Devices.Remove(key);
                continue;
            }

            entry.Volume = double.IsNaN(entry.Volume) ? 52 : Math.Clamp(entry.Volume, 0, 120);
            entry.DelayMs = Math.Clamp(entry.DelayMs, 0, 300);
            entry.Eq = NormalizeBands(entry.Eq);
            entry.EqProfile = string.IsNullOrWhiteSpace(entry.EqProfile) ? null : entry.EqProfile.Trim();

            // 档案被删掉后，绑定必须一起失效，否则下次接设备会找不到曲线。
            if (entry.EqProfile != null && !EqProfiles.ContainsKey(entry.EqProfile))
            {
                entry.EqProfile = null;
            }
        }
    }

    /// <summary>
    /// 旧版把 A / B 平铺成一堆标量字段。这里把它们折叠成「两个通道 + 两台设备的记忆」，
    /// 升级后的第一次启动不至于把用户调好的参数清零。
    /// </summary>
    private void MigrateLegacy()
    {
        var hasLegacy = VolumeA != null || VolumeB != null || DeviceAId != null || DeviceBId != null;

        if (!hasLegacy)
        {
            return;
        }

        ChannelCount = Math.Max(ChannelCount, 2);

        var legacy = new[]
        {
            new ChannelState
            {
                DeviceId = DeviceAId,
                Volume = VolumeA ?? 78,
                DelayMs = OffsetA ?? 0,
                Eq = NormalizeBands(EqA)
            },
            new ChannelState
            {
                DeviceId = DeviceBId,
                Volume = VolumeB ?? 52,
                DelayMs = OffsetB ?? 0,
                Eq = NormalizeBands(EqB)
            }
        };

        if (Channels.Count == 0)
        {
            Channels.AddRange(legacy);
        }

        foreach (var channel in legacy)
        {
            if (string.IsNullOrEmpty(channel.DeviceId))
            {
                continue;
            }

            if (!Devices.ContainsKey(channel.DeviceId))
            {
                Devices[channel.DeviceId] = new DeviceSettings
                {
                    Volume = channel.Volume,
                    DelayMs = channel.DelayMs,
                    Eq = channel.Eq.ToArray()
                };
            }
        }

        VolumeA = null;
        VolumeB = null;
        OffsetA = null;
        OffsetB = null;
        EqA = null;
        EqB = null;
        DeviceAId = null;
        DeviceBId = null;
    }

    public static float[] NormalizeBands(float[]? source)
    {
        var result = new float[Audio.TenBandEqualizer.BandCount];

        if (source == null)
        {
            return result;
        }

        for (var i = 0; i < result.Length && i < source.Length; i++)
        {
            var value = source[i];
            result[i] = float.IsNaN(value) ? 0f : Math.Clamp(value, -12f, 12f);
        }

        return result;
    }
}


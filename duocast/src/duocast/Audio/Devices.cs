using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace DuoCast.Audio;

public sealed class DeviceEntry
{
    public DeviceEntry(string id, string name, bool isDefault, string? formatText = null)
    {
        Id = id;
        Name = name;
        IsDefault = isDefault;
        FormatText = formatText;
    }

    public string Id { get; }

    public string Name { get; }

    public bool IsDefault { get; }

    /// <summary>采集端点的原生格式，如「48000 Hz · 2 ch」；渲染端点通常为 null。</summary>
    public string? FormatText { get; }

    /// <summary>名称启发式判断的蓝牙端点。WASAPI 不暴露传输类型，只能这么猜。</summary>
    public bool IsBluetooth => Devices.LooksBluetooth(Name);

    public string DisplayName => IsDefault ? Name + "（默认）" : Name;

    /// <summary>菜单里显示名称 + 原生格式，对齐 macOS 采集设备菜单的「采样率 · 声道数」。</summary>
    public string MenuLabel => string.IsNullOrEmpty(FormatText) ? DisplayName : DisplayName + " · " + FormatText;

    public override string ToString() => DisplayName;
}

/// <summary>音频端点枚举：只返回当前处于 Active 状态的设备，系统默认设备排在最前。</summary>
public static class Devices
{
    private static readonly string[] BluetoothKeywords =
    {
        "bluetooth", "蓝牙", "airpods", "hands-free", "handsfree", "buds", "beats",
        "wh-1000", "wf-1000", "bose", "soundcore", "enco", "freebuds"
    };

    /// <summary>
    /// 端点名启发式判断是否为蓝牙设备。WASAPI 不暴露传输类型，
    /// 只能靠名称匹配（Windows 蓝牙端点通常含 "Bluetooth" / "蓝牙" 或耳机型号）。
    /// </summary>
    public static bool LooksBluetooth(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var lower = name.ToLowerInvariant();
        return BluetoothKeywords.Any(keyword => lower.Contains(keyword, StringComparison.Ordinal));
    }

    public static List<DeviceEntry> Render()
    {
        var result = new List<DeviceEntry>();
        var defaultId = string.Empty;

        using var enumerator = new MMDeviceEnumerator();

        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }
        catch
        {
            // 没有默认输出设备时忽略。
        }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                result.Add(new DeviceEntry(device.ID, device.FriendlyName, device.ID == defaultId));
            }
        }

        // 系统默认设备优先：新接入的蓝牙耳机通常会被系统设为默认输出，于是优先被空槽接住。
        return result
            .OrderByDescending(device => device.IsDefault)
            .ThenBy(device => device.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    public static List<DeviceEntry> Capture()
    {
        var result = new List<DeviceEntry>();
        var defaultId = string.Empty;

        using var enumerator = new MMDeviceEnumerator();

        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }
        catch
        {
            // 没有默认录音设备时忽略。
        }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device)
            {
                result.Add(new DeviceEntry(device.ID, device.FriendlyName, device.ID == defaultId, ReadFormat(device)));
            }
        }

        return result;
    }

    /// <summary>读取端点混音格式；设备正被独占或驱动异常时返回 null，不影响枚举本身。</summary>
    private static string? ReadFormat(MMDevice device)
    {
        try
        {
            var format = device.AudioClient.MixFormat;
            if (format == null || format.SampleRate <= 0 || format.Channels <= 0)
            {
                return null;
            }

            return format.SampleRate + " Hz · " + format.Channels + " ch";
        }
        catch
        {
            return null;
        }
    }

    public static DeviceEntry? Find(string id)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(id);
            return device == null ? null : new DeviceEntry(device.ID, device.FriendlyName, false);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 端点热插拔监听。<c>IMMNotificationClient</c> 的回调来自 COM 的任意线程，
/// 而一次插拔会连发多条通知（Added / StateChanged / DefaultChanged / PropertyChanged），
/// 所以这里做 350 ms 去抖，只把「稳定下来之后的一次变化」抛给界面。
/// </summary>
public sealed class EndpointWatcher : IMMNotificationClient, IDisposable
{
    private const int DebounceMs = 350;

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly Timer _timer;
    private readonly object _gate = new();

    private bool _registered;
    private int _pending;

    public EndpointWatcher()
    {
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);

        try
        {
            _enumerator.RegisterEndpointNotificationCallback(this);
            _registered = true;
        }
        catch
        {
            // 注册失败时界面还有 3 秒一次的兜底轮询，不至于完全失去热插拔。
            _registered = false;
        }
    }

    /// <summary>设备集合可能变了（已去抖）。回调在后台线程。</summary>
    public event Action? DevicesChanged;

    public bool IsRegistered => _registered;

    private void Bump()
    {
        lock (_gate)
        {
            // 同一轮里既有新增又有移除时，按「先断后接」处理：消费方拉全量列表自然满足。
            Interlocked.Exchange(ref _pending, 1);
            _timer.Change(DebounceMs, Timeout.Infinite);
        }
    }

    private void Flush()
    {
        if (Interlocked.Exchange(ref _pending, 0) == 0)
        {
            return;
        }

        try
        {
            DevicesChanged?.Invoke();
        }
        catch
        {
            // 消费方异常不能顺着 COM 回调线程抛出去。
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Bump();

    public void OnDeviceAdded(string pwstrDeviceId) => Bump();

    public void OnDeviceRemoved(string deviceId) => Bump();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render)
        {
            Bump();
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => Bump();

    public void Dispose()
    {
        lock (_gate)
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (_registered)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(this);
            }
            catch
            {
                // 忽略。
            }

            _registered = false;
        }

        _timer.Dispose();
        _enumerator.Dispose();
    }
}

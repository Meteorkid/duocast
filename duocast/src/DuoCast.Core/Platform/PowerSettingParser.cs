using System;

namespace DuoCast;

/// <summary>
/// 解析 WM_POWERBROADCAST(PBT_POWERSETTINGCHANGE) 的 POWERBROADCAST_SETTING 负载：
/// { GUID PowerSetting(16); DWORD DataLength(4); BYTE Data[DataLength] }。
/// 单独放在 Core 里，状态 0/1/2、别的 GUID、截断负载都能单测，不用真的关显示器。
/// </summary>
public static class PowerSettingParser
{
    /// <summary>控制台显示器状态 GUID_CONSOLE_DISPLAY_STATE。</summary>
    public static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    /// <summary>负载至少包含 GUID(16) + DataLength(4) + 4 字节状态值。</summary>
    public const int DisplayStatePayloadSize = 24;

    /// <summary>
    /// 是否为「显示器关闭 / 休眠」：GUID 为 GUID_CONSOLE_DISPLAY_STATE、DataLength ≥ 4、状态值 = 0。
    /// 1 = 点亮、2 = 变暗都不算休眠，与 mac 只在 screensDidSleepNotification 时停分发一致。
    /// </summary>
    public static bool IsDisplaySleep(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < DisplayStatePayloadSize)
        {
            return false;
        }

        var guid = new Guid(payload.Slice(0, 16));
        if (guid != ConsoleDisplayState)
        {
            return false;
        }

        uint length = BitConverter.ToUInt32(payload.Slice(16, 4));
        if (length < 4)
        {
            return false;
        }

        return BitConverter.ToInt32(payload.Slice(20, 4)) == 0;
    }
}
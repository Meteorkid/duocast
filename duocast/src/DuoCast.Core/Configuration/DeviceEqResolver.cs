using System;
using System.Collections.Generic;

namespace DuoCast;

/// <summary>
/// 设备 EQ 的取值规则：设备绑了档案就以档案曲线为准，否则用它上次的临时曲线。
/// 档案是用户显式保存的「这台设备应该怎么调」，优先级高于临时状态。
/// 纯逻辑放在 Core，避免这条优先级只存在于 WPF 窗口里、没法回归。
/// </summary>
public static class DeviceEqResolver
{
    public static float[] Resolve(DeviceSettings memory, IReadOnlyDictionary<string, float[]>? profiles)
    {
        ArgumentNullException.ThrowIfNull(memory);

        if (!string.IsNullOrWhiteSpace(memory.EqProfile) &&
            profiles != null &&
            profiles.TryGetValue(memory.EqProfile, out var archived))
        {
            return AppSettings.NormalizeBands(archived);
        }

        // 统一收成 10 段：旧存档可能少于 10 段，引擎按固定段数下发。
        return AppSettings.NormalizeBands(memory.Eq);
    }
}

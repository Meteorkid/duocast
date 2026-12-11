using System;

namespace DuoCast.Audio;

/// <summary>
/// 采集端「是否收到过真实信号」的判定。纯函数，便于单测覆盖数字静音、极底噪、
/// 只有负半轴有信号这些边界，不用真的接一台不说话的设备。
///
/// 与 mac 版 <c>SystemTapSource.detectAudio</c> 保持同一阈值（1e-6 ≈ -120 dBFS）：
/// 只用来排除「整块都是 0」和极低底噪，不做任何音量判断。
/// </summary>
public static class SilenceDetector
{
    /// <summary>≈ -120 dBFS：低于这个量级当作数字静音。</summary>
    public const float SignalThreshold = 1e-6f;

    /// <summary>缓冲区里是否存在超过阈值的采样（看绝对值，负半轴同样算信号）。</summary>
    public static bool HasSignal(float[] buffer, int count, float threshold = SignalThreshold)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        var limit = Math.Min(count, buffer.Length);

        for (var i = 0; i < limit; i++)
        {
            if (Math.Abs(buffer[i]) > threshold)
            {
                return true;
            }
        }

        return false;
    }
}

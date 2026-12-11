using System;

namespace DuoCast.Audio;

/// <summary>
/// 有界重连策略：最多 5 次，退避 1s / 2s / 5s / 10s / 30s。
/// 与 macOS 0.2 的自动重连状态机一致：蓝牙链路被系统挂起时往往要等十几秒
/// 才会恢复，只重试 3 次（约 8 秒）会在链路回来之前就放弃。
/// 纯逻辑，便于单测。
/// </summary>
public sealed class ReconnectPolicy
{
    public int MaxAttempts { get; }

    public ReconnectPolicy(int maxAttempts = 5)
    {
        MaxAttempts = Math.Max(1, maxAttempts);
    }

    public bool CanRetry(int attempt) => attempt < MaxAttempts;

    public TimeSpan DelayFor(int attempt)
    {
        return attempt switch
        {
            <= 0 => TimeSpan.FromSeconds(1),
            1 => TimeSpan.FromSeconds(2),
            2 => TimeSpan.FromSeconds(5),
            3 => TimeSpan.FromSeconds(10),
            _ => TimeSpan.FromSeconds(30)
        };
    }
}

using System;

namespace DuoCast.Audio;

/// <summary>
/// 空闲自动停止的计时器。纯逻辑，时间由调用方传入，便于单测覆盖「刚好到点」
/// 「中途来声音」「系统时间回拨」这些边界，不用真的等 5 分钟。
/// </summary>
public sealed class IdleStopTracker
{
    /// <summary>0.0005 ≈ -66 dBFS：低于这个值当作真的没声音，底噪不会把计时器一直清零。</summary>
    public const float DefaultSilenceThreshold = 0.0005f;

    private DateTime? _silentSinceUtc;

    /// <summary>当前这段「连续无声」的起点；有声音或未启用时为 null。</summary>
    public DateTime? SilentSinceUtc => _silentSinceUtc;

    /// <summary>
    /// 喂一次当前峰值，返回是否应该停止分发。
    /// 返回 true 时内部计时器已清零，下一次无声会重新开始计时。
    /// </summary>
    public bool ShouldStop(float peakLevel, DateTime utcNow, int minutes, float silenceThreshold = DefaultSilenceThreshold)
    {
        if (minutes <= 0)
        {
            _silentSinceUtc = null;
            return false;
        }

        if (peakLevel > silenceThreshold)
        {
            _silentSinceUtc = null;
            return false;
        }

        // 系统时间被回拨时，以当前时间为新起点，避免出现负的已空闲时长。
        if (_silentSinceUtc == null || utcNow < _silentSinceUtc.Value)
        {
            _silentSinceUtc = utcNow;
            return false;
        }

        if ((utcNow - _silentSinceUtc.Value).TotalMinutes < minutes)
        {
            return false;
        }

        _silentSinceUtc = null;
        return true;
    }

    public void Reset()
    {
        _silentSinceUtc = null;
    }
}

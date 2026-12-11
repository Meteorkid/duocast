namespace DuoCast.Audio;

/// <summary>
/// 引擎生命周期状态。UI 可以只显示 State，不用组合 IsRunning / 通道状态去猜。
/// </summary>
public enum AudioEngineState
{
    Idle,
    Starting,
    Running,
    Degraded,
    Reconnecting,
    Faulted
}

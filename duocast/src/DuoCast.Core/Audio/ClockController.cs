using System;

namespace DuoCast.Audio;

/// <summary>
/// 环形水位 PI 控制器。输入是「当前水位 - 目标水位」的毫秒误差，输出是读取速率的
/// 相对修正量（±0.2%）。P 项负责快速拉回，I 项负责消除长期偏差；积分带抗饱和。
/// </summary>
public sealed class ClockController
{
    public const double MaxCorrection = 0.002;
    private const double ProportionalGain = 0.00004; // 50ms 误差 → 0.002
    private const double IntegralGain = 0.0000004;  // 50ms 误差持续 1s → 0.00002
    private const double MaxIntegral = 0.0005;

    private double _integral;

    public double Correction { get; private set; }

    public double CorrectionPpm => Correction * 1_000_000.0;

    public void Reset()
    {
        _integral = 0;
        Correction = 0;
    }

    public double Update(double errorMs, double elapsedSeconds)
    {
        if (double.IsNaN(errorMs) || double.IsInfinity(errorMs))
        {
            Reset();
            return 0;
        }

        var dt = Math.Clamp(elapsedSeconds, 0.001, 1.0);
        var proportional = errorMs * ProportionalGain;

        _integral += errorMs * IntegralGain * dt;
        _integral = Math.Clamp(_integral, -MaxIntegral, MaxIntegral);

        Correction = Math.Clamp(proportional + _integral, -MaxCorrection, MaxCorrection);
        return Correction;
    }
}

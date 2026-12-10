using System.Globalization;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

/// <summary>
/// 智能温控计算器（纯 PC 端）：中值尖峰过滤 → 死区/策略增益 → 学习偏移 → 升降速限制。
/// 输出占空比由 #DUTY 直控下发，设备立即执行，所以升降速只靠这里限制。
/// </summary>
public sealed class SmartControlEngine
{
    private readonly Queue<float> _samples = new();
    private DateTime _lastEvaluate = DateTime.MinValue;
    private int? _lastOutput;

    public void Reset()
    {
        _samples.Clear();
        _lastEvaluate = DateTime.MinValue;
        _lastOutput = null;
    }

    /// <summary>
    /// 新建一个独立实例，专供离线 / 暂停的“干跑”（计划 1.3）：不共享在线实例的尖峰过滤样本、
    /// 学习偏移与升降速基准；算出的 Duty 只用来显示智能条目标，绝不写回学习偏移、不下发 #DUTY。
    /// </summary>
    public static SmartControlEngine CreatePreview() => new();

    /// <summary>
    /// 只清升降速率基准，保留尖峰过滤样本（改目标/策略/速率时用）。
    /// </summary>
    public void ResetRamp()
    {
        _lastEvaluate = DateTime.MinValue;
        _lastOutput = null;
    }

    /// <summary>
    /// 限速续算的起点：输出从 startDuty 接着算，第一拍的时间差按 firstStepSeconds（一个采样周期）计，
    /// 所以第一拍只受这一个周期的升降速限额约束。只写 _lastOutput 和 _lastEvaluate：
    /// 尖峰过滤样本和学习偏移都保留，引擎不复位。
    /// </summary>
    public void ResumeFrom(int startDuty, double firstStepSeconds)
    {
        double seconds = double.IsFinite(firstStepSeconds) ? Math.Clamp(firstStepSeconds, 0.2, 30) : 1;
        _lastOutput = Math.Clamp(startDuty, 0, 100);
        _lastEvaluate = DateTime.Now - TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// 计算一拍输出：中值过滤 → 死区/策略增益 → 学习偏移 → 升降速限制。
    /// 在线直控与离线/暂停干跑共用（计划 1.3）：干跑请用独立实例（<see cref="CreatePreview"/>），
    /// 只取 <see cref="SmartDecision.Duty"/>；NextLearningOffsetPercent 由调用方决定是否写回，
    /// 本方法不改任何持久化状态，也不会发 #DUTY。
    /// </summary>
    public SmartDecision Evaluate(
        SmartControlSettings settings,
        float? temperatureC,
        int baseDuty,
        DateTime now,
        NoiseCalibrationProfile? noise = null)
    {
        baseDuty = Math.Clamp(baseDuty, 0, 100);

        int? noiseCeiling = settings.NoiseAwareEnabled &&
                            settings.Strategy == SmartStrategy.QuietFirst &&
                            noise is { IsUsable: true }
            ? noise.QuietCeilingDuty
            : null;

        if (!temperatureC.HasValue)
        {
            int hold = _lastOutput ?? baseDuty;
            return new SmartDecision(
                hold,
                baseDuty,
                double.NaN,
                double.NaN,
                settings.LearningOffsetPercent,
                settings.LearningOffsetPercent,
                settings.TargetTemperatureC,
                "无有效温度，保持当前输出")
            {
                NoiseCeilingDuty = noiseCeiling
            };
        }

        double raw = temperatureC.Value;
        double filtered = Filter(settings.SpikeFilterSamples, raw);
        double elapsed = ResolveElapsedSeconds(now);

        (double kp, int targetOffsetC, int quietCap) = StrategyParameters(settings.Strategy);
        int effectiveQuietCap = noiseCeiling is int ceiling
            ? Math.Min(quietCap, ceiling)
            : quietCap;
        int effectiveTarget = Math.Clamp(settings.TargetTemperatureC + targetOffsetC, 0, 110);
        double error = filtered - effectiveTarget;
        double deadband = Math.Max(1, settings.HysteresisC);
        double offset = Math.Clamp(settings.LearningOffsetPercent, -SmartControlSettings.MaxLearningOffset, SmartControlSettings.MaxLearningOffset);

        double desired;
        string note;
        if (error > deadband)
        {
            desired = baseDuty + (kp * error) + offset;
            note = string.Create(CultureInfo.InvariantCulture, $"高于目标 {error:F1}°C，加力");
        }
        else if (error < -deadband)
        {
            desired = baseDuty + (kp * error) + offset;
            note = string.Create(CultureInfo.InvariantCulture, $"低于目标 {-error:F1}°C，回落");
        }
        else
        {
            // 死区：回到“基准 + 学习偏移”，避免围绕目标来回抖
            desired = baseDuty + offset;
            note = string.Create(CultureInfo.InvariantCulture, $"目标 ±{deadband:F0}°C 内，保持基准");
        }

        int cap = settings.Strategy == SmartStrategy.QuietFirst && error < 8 ? effectiveQuietCap : 100;
        desired = Math.Clamp(desired, 0, cap);

        int duty = ApplyRamp(desired, elapsed, settings.MaxRisePercentPerSecond, settings.MaxFallPercentPerSecond);

        double nextOffset = offset;
        if (settings.LearningEnabled &&
            Math.Abs(error) >= 0.5 &&
            Math.Abs(error) <= 15 &&
            duty > 0 &&
            duty < cap)
        {
            // 慢积分学习：持续偏高时逐步抬高偏移，持续偏低时逐步回落，最终夹在 ±10%
            double step = kp * error * 0.02 * Math.Clamp(elapsed, 0.5, 5);
            nextOffset = Math.Round(
                Math.Clamp(offset + step, -SmartControlSettings.MaxLearningOffset, SmartControlSettings.MaxLearningOffset),
                2);
        }

        _lastOutput = duty;
        _lastEvaluate = now;

        return new SmartDecision(
            duty,
            baseDuty,
            Math.Round(filtered, 1),
            Math.Round(error, 1),
            Math.Round(offset, 2),
            nextOffset,
            effectiveTarget,
            note)
        {
            NoiseCeilingDuty = noiseCeiling
        };
    }

    private static (double Kp, int TargetOffsetC, int QuietCap) StrategyParameters(SmartStrategy strategy) => strategy switch
    {
        SmartStrategy.CoolingFirst => (6.0, -1, 100),
        SmartStrategy.QuietFirst => (2.5, 2, 92),
        _ => (4.0, 0, 100)
    };

    /// <summary>3/5 采样中值过滤：既压住单点尖峰，又不会引入明显滞后。</summary>
    private double Filter(int sampleCount, double raw)
    {
        int capacity = Math.Clamp(sampleCount, 0, 9);
        if (capacity <= 1)
        {
            _samples.Clear();
            return raw;
        }

        _samples.Enqueue((float)raw);
        while (_samples.Count > capacity)
        {
            _samples.Dequeue();
        }

        float[] ordered = _samples.ToArray();
        Array.Sort(ordered);
        return ordered[ordered.Length / 2];
    }

    private double ResolveElapsedSeconds(DateTime now)
    {
        if (_lastEvaluate == DateTime.MinValue)
        {
            return 1;
        }

        return Math.Clamp((now - _lastEvaluate).TotalSeconds, 0.2, 30);
    }

    private int ApplyRamp(double desired, double elapsedSeconds, double maxRisePerSecond, double maxFallPerSecond)
    {
        int target = (int)Math.Round(desired, MidpointRounding.AwayFromZero);
        if (_lastOutput is not int previous)
        {
            return Math.Clamp(target, 0, 100);
        }

        double step = target - previous;
        double rise = Math.Max(1, maxRisePerSecond) * elapsedSeconds;
        double fall = Math.Max(1, maxFallPerSecond) * elapsedSeconds;
        step = Math.Clamp(step, -fall, rise);
        int output = (int)Math.Round(previous + step, MidpointRounding.AwayFromZero);
        return Math.Clamp(output, 0, 100);
    }
}

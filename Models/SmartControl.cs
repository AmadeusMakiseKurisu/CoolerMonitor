using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace CoolerMonitor.Models;

/// <summary>智能调节策略：只影响增益、死区偏移与升降速上限，不改变设备协议。</summary>
public enum SmartStrategy
{
    Balanced,
    CoolingFirst,
    QuietFirst
}

public static class SmartStrategyInfo
{
    public static string DisplayName(SmartStrategy strategy) => strategy switch
    {
        SmartStrategy.CoolingFirst => "散热优先",
        SmartStrategy.QuietFirst => "静音优先",
        _ => "均衡"
    };

    public static string Description(SmartStrategy strategy) => strategy switch
    {
        SmartStrategy.CoolingFirst => "更早提速、更快响应，允许比目标低 1°C 就开始加力",
        SmartStrategy.QuietFirst => "更晚提速、回降更快，允许比目标高 2°C 才开始加力",
        _ => "目标温度附近小幅修正，兼顾噪音与温度"
    };
}

/// <summary>
/// 智能调节的全局策略（v4）：目标温度、策略、迟滞、过滤、升降速率、噪音偏好和全局开关。
/// 学习状态不再随这份配置持久化，而是按基础身份（ProfileId / GearId / manual）存在
/// <see cref="CurveLibrary.LearningStates"/> 里；<see cref="LearningOffsetPercent"/> 只是运行时
/// 合成出来的当前基础偏移，JSON 不保存。PC 算出的占空比经 #DUTY 直控下发，升降速只由 PC 端限额约束。
/// </summary>
public sealed class SmartControlSettings : INotifyPropertyChanged
{
    public const int DefaultTargetC = 75;
    public const int DefaultHysteresisC = 2;
    public const double MaxLearningOffset = 10.0;
    public const int MinTargetC = 40;
    public const int MaxTargetC = 95;

    private bool _enabled;
    private int _targetTemperatureC = DefaultTargetC;
    private SmartStrategy _strategy = SmartStrategy.Balanced;
    private int _hysteresisC = DefaultHysteresisC;
    private int _spikeFilterSamples = 3;
    private double _maxRisePercentPerSecond = 8;
    private double _maxFallPercentPerSecond = 4;
    private bool _learningEnabled = true;
    private double _learningOffsetPercent;
    private bool _noiseAwareEnabled = true;

    /// <summary>全局智能开关：开启后 PC 在设备当前的基础之上按温控结果持续下发 #DUTY。时段只保留三态覆盖。</summary>
    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }

    /// <summary>目标温度（°C），默认 75。</summary>
    public int TargetTemperatureC
    {
        get => _targetTemperatureC;
        set
        {
            if (Set(ref _targetTemperatureC, Math.Clamp(value, MinTargetC, MaxTargetC)))
            {
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    public SmartStrategy Strategy
    {
        get => _strategy;
        set
        {
            if (Set(ref _strategy, value))
            {
                OnPropertyChanged(nameof(StrategyText));
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    /// <summary>迟滞带（°C），默认 2：目标 ±2°C 内不主动加力，回到带内回落到基准。</summary>
    public int HysteresisC
    {
        get => _hysteresisC;
        set => Set(ref _hysteresisC, Math.Clamp(value, 1, 10));
    }

    /// <summary>尖峰过滤采样数：0/1 = 关闭，3/5 = 取中值。</summary>
    public int SpikeFilterSamples
    {
        get => _spikeFilterSamples;
        set => Set(ref _spikeFilterSamples, Math.Clamp(value, 0, 9));
    }

    /// <summary>升速上限（占空比 %/s），只由 PC 端限制。</summary>
    public double MaxRisePercentPerSecond
    {
        get => _maxRisePercentPerSecond;
        set => Set(ref _maxRisePercentPerSecond, Math.Clamp(value, 1, 30));
    }

    /// <summary>降速上限（占空比 %/s）。</summary>
    public double MaxFallPercentPerSecond
    {
        get => _maxFallPercentPerSecond;
        set => Set(ref _maxFallPercentPerSecond, Math.Clamp(value, 1, 30));
    }

    /// <summary>全局学习开关：是否累计学习偏移（±10% 占空比）。仍随全局策略持久化。</summary>
    public bool LearningEnabled
    {
        get => _learningEnabled;
        set
        {
            if (Set(ref _learningEnabled, value))
            {
                OnPropertyChanged(nameof(OffsetText));
            }
        }
    }

    /// <summary>
    /// 当前基础的学习偏移（占空比百分点），限制在 ±10。
    /// v4 起只作为运行时合成值：持久化在 CurveLibrary.LearningStates（按槽位位置/GearId/manual），
    /// 这里不写进 profiles.json，避免全局策略再夹带一份学习状态。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double LearningOffsetPercent
    {
        get => _learningOffsetPercent;
        set
        {
            double clamped = Math.Round(Math.Clamp(value, -MaxLearningOffset, MaxLearningOffset), 2);
            if (Set(ref _learningOffsetPercent, clamped))
            {
                OnPropertyChanged(nameof(OffsetText));
            }
        }
    }

    /// <summary>
    /// 静音优先是否使用本机噪音校准的“噪音拐点”作为输出上限。
    /// 无校准数据时自动退回固定 92% 上限；高温（误差 ≥ 8°C）时仍会解除。
    /// </summary>
    public bool NoiseAwareEnabled
    {
        get => _noiseAwareEnabled;
        set => Set(ref _noiseAwareEnabled, value);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string StrategyText => SmartStrategyInfo.DisplayName(_strategy);

    [System.Text.Json.Serialization.JsonIgnore]
    public string TargetText => string.Create(CultureInfo.InvariantCulture, $"{_targetTemperatureC} °C");

    [System.Text.Json.Serialization.JsonIgnore]
    public string OffsetText => string.Create(CultureInfo.InvariantCulture, $"{_learningOffsetPercent:+0.0;-0.0;0.0}% / ±{MaxLearningOffset:0}%");

    [System.Text.Json.Serialization.JsonIgnore]
    public string SummaryText =>
        $"目标 {_targetTemperatureC}°C · {SmartStrategyInfo.DisplayName(_strategy)} · 迟滞 {_hysteresisC}°C";

    /// <summary>坏数据自修复：保证目标、迟滞、速率、偏移都在可用范围内。</summary>
    public void Normalize()
    {
        TargetTemperatureC = _targetTemperatureC == 0 ? DefaultTargetC : _targetTemperatureC;
        HysteresisC = _hysteresisC <= 0 ? DefaultHysteresisC : _hysteresisC;
        MaxRisePercentPerSecond = _maxRisePercentPerSecond <= 0 ? 8 : _maxRisePercentPerSecond;
        MaxFallPercentPerSecond = _maxFallPercentPerSecond <= 0 ? 4 : _maxFallPercentPerSecond;
        LearningOffsetPercent = _learningOffsetPercent;
        SpikeFilterSamples = _spikeFilterSamples;
        if (!Enum.IsDefined(_strategy))
        {
            Strategy = SmartStrategy.Balanced;
        }
    }

    /// <summary>深拷贝全局策略字段（不含学习偏移）：基础覆盖合成时用它做基底。</summary>
    public SmartControlSettings ClonePolicy()
    {
        return new SmartControlSettings
        {
            Enabled = _enabled,
            TargetTemperatureC = _targetTemperatureC,
            Strategy = _strategy,
            HysteresisC = _hysteresisC,
            SpikeFilterSamples = _spikeFilterSamples,
            MaxRisePercentPerSecond = _maxRisePercentPerSecond,
            MaxFallPercentPerSecond = _maxFallPercentPerSecond,
            LearningEnabled = _learningEnabled,
            NoiseAwareEnabled = _noiseAwareEnabled
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged(string? propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>单次智能计算结果，UI 与日志都用它来解释“为什么是这个占空比”。</summary>
public sealed record SmartDecision(
    int Duty,
    int BaseDuty,
    double FilteredTemperatureC,
    double ErrorC,
    double LearningOffsetPercent,
    double NextLearningOffsetPercent,
    int EffectiveTargetC,
    string Note)
{
    public int Rpm => FanCurve.DutyToRpm(Duty);

    /// <summary>静音优先时生效的噪音拐点上限（占空比 %）；null 表示未使用校准曲线。</summary>
    public int? NoiseCeilingDuty { get; init; }
}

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
/// 智能调节设置。全部字段都会随 profiles.json（v3）持久化；
/// 设备端不做改动，PC 计算出的占空比仍按 #DUTY 下发，设备侧继续 2%/s 平滑。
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
    private int _baseSlotNumber;
    private int _baseGearNumber;

    /// <summary>启用后 PC 接管为手动模式，按温控结果持续下发 #DUTY。</summary>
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

    /// <summary>升速上限（占空比 %/s，PC 端限制；设备端仍有 2%/s 平滑）。</summary>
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

    /// <summary>是否累计学习偏移（±10% 占空比）。</summary>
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

    /// <summary>学习偏移（占空比百分点），限制在 ±10。</summary>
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

    /// <summary>调节基准槽位：0 = 跟随当前生效槽位，1–8 = 固定槽位。</summary>
    public int BaseSlotNumber
    {
        get => _baseSlotNumber;
        set => Set(ref _baseSlotNumber, Math.Clamp(value, 0, NameRules.MaxSlots));
    }

    /// <summary>调节基准挡位：0 = 不使用挡位，1–8 = 以挡位占空比作为基准。</summary>
    public int BaseGearNumber
    {
        get => _baseGearNumber;
        set => Set(ref _baseGearNumber, Math.Clamp(value, 0, NameRules.MaxGears));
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
        BaseSlotNumber = _baseSlotNumber;
        BaseGearNumber = _baseGearNumber;
        if (!Enum.IsDefined(_strategy))
        {
            Strategy = SmartStrategy.Balanced;
        }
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

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;

namespace CoolerMonitor.Models;

/// <summary>
/// 曲线节点：温度与目标占空比（0–100%）。RPM 只作为界面辅助值，
/// 设备协议/固件都直接使用占空比。
/// </summary>
public sealed class FanCurvePoint
{
    public int TemperatureC { get; set; }

    private int _dutyPercent;

    /// <summary>v3 曲线库的主存储值：占空比 0–100%；setter 统一夹取。</summary>
    public int DutyPercent
    {
        get => _dutyPercent;
        set => _dutyPercent = Math.Clamp(value, 0, 100);
    }

    /// <summary>界面辅助值；读写都会换算到占空比。JSON 不保存。</summary>
    [JsonIgnore]
    public int Rpm
    {
        get => FanCurve.DutyToRpm(DutyPercent);
        set => DutyPercent = FanCurve.RpmToDuty(value);
    }

    public FanCurvePoint()
    {
    }

    /// <summary>兼容旧调用：第二个参数按 RPM 解释，内部存为占空比。</summary>
    public FanCurvePoint(int temperatureC, int rpm)
    {
        TemperatureC = temperatureC;
        Rpm = rpm;
    }

    public FanCurvePoint Clone() => new()
    {
        TemperatureC = TemperatureC,
        DutyPercent = DutyPercent
    };
}

/// <summary>
/// 固定 5 点的温度→转速曲线。电脑预览与固件使用同一套分段线性插值；
/// 曲线库以占空比为准，RPM 仅由 FanSpec 统一换算用于展示。
/// </summary>
public static class FanCurve
{
    public const int PointCount = 5;

    public static List<FanCurvePoint> CreateQuiet() =>
    [
        new(0, FanCurve.DutyToRpm(10)),
        new(25, FanCurve.DutyToRpm(30)),
        new(50, FanCurve.DutyToRpm(50)),
        new(75, FanCurve.DutyToRpm(70)),
        new(100, FanCurve.DutyToRpm(90))
    ];

    public static List<FanCurvePoint> CreateBalanced() =>
    [
        new(0, FanCurve.DutyToRpm(15)),
        new(30, FanCurve.DutyToRpm(44)),
        new(60, FanCurve.DutyToRpm(72)),
        new(90, FanCurve.DutyToRpm(100)),
        new(100, FanCurve.DutyToRpm(100))
    ];

    public static List<FanCurvePoint> CreateTurbo() =>
    [
        new(0, FanCurve.DutyToRpm(20)),
        new(25, FanCurve.DutyToRpm(49)),
        new(50, FanCurve.DutyToRpm(78)),
        new(70, FanCurve.DutyToRpm(100)),
        new(100, FanCurve.DutyToRpm(100))
    ];

    public static List<FanCurvePoint> CreatePreset(string? name)
    {
        if (string.Equals(name, "QUIET", StringComparison.OrdinalIgnoreCase))
        {
            return CreateQuiet();
        }

        if (string.Equals(name, "TURBO", StringComparison.OrdinalIgnoreCase))
        {
            return CreateTurbo();
        }

        return CreateBalanced();
    }

    /// <summary>RPM → 设备占空比；统一委托 FanSpec，避免多处舍入规则漂移。</summary>
    public static int RpmToDuty(int rpm) => FanSpec.DutyFromRpm(rpm);

    /// <summary>设备占空比 → RPM；统一委托 FanSpec（四舍五入到 10 RPM）。</summary>
    public static int DutyToRpm(int dutyPercent) => FanSpec.EstimateRpm(dutyPercent);

    public static List<FanCurvePoint> Clone(IReadOnlyList<FanCurvePoint> points)
    {
        var copy = new List<FanCurvePoint>(points.Count);
        foreach (FanCurvePoint point in points)
        {
            copy.Add(point.Clone());
        }

        return copy;
    }

    public static bool IsValid(IReadOnlyList<FanCurvePoint>? points, out string? error)
    {
        if (points is null || points.Count != PointCount)
        {
            error = $"曲线必须正好 {PointCount} 个点";
            return false;
        }

        for (int i = 0; i < points.Count; i++)
        {
            FanCurvePoint point = points[i];
            if (point.TemperatureC < 0 || point.TemperatureC > 100)
            {
                error = "温度必须在 0–100°C";
                return false;
            }

            if (point.Rpm < 0 || point.Rpm > FanSpec.MaxRpm)
            {
                error = $"转速必须在 0–{FanSpec.MaxRpm} RPM";
                return false;
            }

            if (i > 0)
            {
                if (point.TemperatureC <= points[i - 1].TemperatureC)
                {
                    error = "温度必须严格递增";
                    return false;
                }

                if (point.Rpm < points[i - 1].Rpm)
                {
                    error = "转速不能随温度下降";
                    return false;
                }
            }
        }

        error = null;
        return true;
    }

    /// <summary>按温度分段线性插值，返回目标 RPM。</summary>
    public static int Evaluate(IReadOnlyList<FanCurvePoint> points, float temperatureC)
    {
        if (points.Count == 0)
        {
            return 0;
        }

        if (temperatureC <= points[0].TemperatureC)
        {
            return points[0].Rpm;
        }

        if (temperatureC >= points[^1].TemperatureC)
        {
            return points[^1].Rpm;
        }

        for (int i = 0; i < points.Count - 1; i++)
        {
            FanCurvePoint left = points[i];
            FanCurvePoint right = points[i + 1];
            if (temperatureC > right.TemperatureC)
            {
                continue;
            }

            int span = right.TemperatureC - left.TemperatureC;
            if (span <= 0)
            {
                return right.Rpm;
            }

            float ratio = (temperatureC - left.TemperatureC) / span;
            return (int)Math.Round(left.Rpm + ratio * (right.Rpm - left.Rpm), MidpointRounding.AwayFromZero);
        }

        return points[^1].Rpm;
    }

    /// <summary>固件协议：温度:占空比；RPM 在这里换算成 duty。</summary>
    public static string ToProtocol(IReadOnlyList<FanCurvePoint> points)
    {
        var sb = new StringBuilder(points.Count * 8);
        for (int i = 0; i < points.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(points[i].TemperatureC.ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(points[i].DutyPercent.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>解析固件回传的 温度:占空比，占空比由 FanSpec 统一还原为 RPM。</summary>
    public static bool TryParse(string? text, out List<FanCurvePoint> points, out string? error)
    {
        points = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "曲线为空";
            return false;
        }

        string[] segments = text.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != PointCount)
        {
            error = $"曲线必须正好 {PointCount} 个点";
            return false;
        }

        foreach (string segment in segments)
        {
            string[] parts = segment.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d))
            {
                error = "曲线格式应为 温度:占空比";
                points = [];
                return false;
            }

            points.Add(new FanCurvePoint(t, DutyToRpm(d)));
        }

        return IsValid(points, out error);
    }

    public static string Summary(IReadOnlyList<FanCurvePoint> points)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < points.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(" · ");
            }

            sb.Append(points[i].TemperatureC);
            sb.Append('→');
            sb.Append(points[i].DutyPercent);
            sb.Append('%');
        }

        return sb.ToString();
    }

    /// <summary>
    /// 设备只保存占空比，因此比较曲线时按占空比归一化，
    /// 避免 1234 RPM 与回读的 1248 RPM 被判成不同步。
    /// </summary>
    public static bool AreEqual(IReadOnlyList<FanCurvePoint>? a, IReadOnlyList<FanCurvePoint>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].TemperatureC != b[i].TemperatureC || a[i].DutyPercent != b[i].DutyPercent)
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class CurveProfile : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private List<FanCurvePoint> _points = [];

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value;
            OnPropertyChanged();
        }
    }

    public List<FanCurvePoint> Points
    {
        get => _points;
        set
        {
            _points = value ?? [];
            OnPropertyChanged();
            OnPropertyChanged(nameof(Summary));
        }
    }

    [JsonIgnore]
    public string Summary => FanCurve.Summary(_points);

    /// <summary>最高点 RPM，用于列表右侧的快速预览。</summary>
    [JsonIgnore]
    public string MaxRpmText
    {
        get
        {
            if (_points.Count == 0)
            {
                return "--";
            }

            int maxRpm = _points.Max(p => p.Rpm);
            return $"{FanCurve.RpmToDuty(maxRpm)}% · {maxRpm:N0} RPM";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RaisePointsChanged()
    {
        OnPropertyChanged(nameof(Points));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(MaxRpmText));
    }

    public CurveProfile Clone(string name, string id)
    {
        return new CurveProfile
        {
            Id = id,
            Name = name,
            Points = FanCurve.Clone(_points)
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 手动挡位：预设的手动基础风速。选挡位 = 发 #BASE 序号 风速，设备记成“带序号的手动基础”；
/// RPM 只是换算出来的辅助值。
/// </summary>
public sealed class GearProfile : INotifyPropertyChanged
{
    private int _no;
    private string _name = string.Empty;
    private int _dutyPercent;
    private bool _deleteArmed;
    private bool _isActiveBase;
    private bool _isScheduleTarget;

    /// <summary>
    /// 稳定身份：v4 起挡位按 Id 归属学习状态/基础覆盖；拖动重排只改 No，不改 Id。
    /// v3 迁移时按原序号生成 legacy-gear-{No}。
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public GearProfile()
    {
    }

    public GearProfile(int no, string name, int rpm)
    {
        _no = no;
        _name = name;
        Rpm = rpm;
    }

    public int No
    {
        get => _no;
        set
        {
            if (_no == value)
            {
                return;
            }

            _no = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DutyText));
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value;
            OnPropertyChanged();
        }
    }

    /// <summary>v3 挡位主存储值：占空比 0–100%。</summary>
    public int DutyPercent
    {
        get => _dutyPercent;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_dutyPercent == clamped)
            {
                return;
            }

            _dutyPercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Rpm));
            OnPropertyChanged(nameof(DutyText));
            OnPropertyChanged(nameof(RpmText));
        }
    }

    /// <summary>界面辅助值；读写都会换算到占空比。JSON 不保存。</summary>
    [JsonIgnore]
    public int Rpm
    {
        get => FanCurve.DutyToRpm(_dutyPercent);
        set => DutyPercent = FanCurve.RpmToDuty(value);
    }

    /// <summary>挡位表“下发”一列：点“应用”时发给设备的命令（基础设为该挡位，智能开关不变）。</summary>
    [JsonIgnore]
    public string DutyText => string.Create(CultureInfo.InvariantCulture, $"#BASE {No} {DutyPercent}");

    [JsonIgnore]
    public string RpmText => string.Create(CultureInfo.InvariantCulture, $"{Rpm:N0} RPM");

    /// <summary>
    /// 行删除按钮的两步确认状态（只用于界面，不持久化）：第一次点为 true（显示红色 ×），
    /// 第二次才真正删除；无超时，点页面其它位置复位。与槽位/时间表行共用同一套交互。
    /// </summary>
    [JsonIgnore]
    public bool DeleteArmed
    {
        get => _deleteArmed;
        set
        {
            if (_deleteArmed == value)
            {
                return;
            }

            _deleteArmed = value;
            OnPropertyChanged(nameof(DeleteArmed));
            OnPropertyChanged(nameof(DeleteLabel));
        }
    }

    [JsonIgnore]
    public string DeleteLabel => _deleteArmed ? "×" : "−";

    /// <summary>
    /// 行首绿色活动条（只用于界面，不持久化）：v3.3.2 起挡位行也标出“当前基础”和“时间表接管目标”。
    /// 由 MainWindow.UpdateRowActivityIndicators 按设备状态与 _scheduleOccurrence 写入。
    /// </summary>
    [JsonIgnore]
    public bool IsActiveBase
    {
        get => _isActiveBase;
        set
        {
            if (_isActiveBase == value)
            {
                return;
            }

            _isActiveBase = value;
            OnPropertyChanged(nameof(IsActiveBase));
        }
    }

    /// <summary>当前时间表接管目标是否指向这个挡位（只用于界面，不持久化）。</summary>
    [JsonIgnore]
    public bool IsScheduleTarget
    {
        get => _isScheduleTarget;
        set
        {
            if (_isScheduleTarget == value)
            {
                return;
            }

            _isScheduleTarget = value;
            OnPropertyChanged(nameof(IsScheduleTarget));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class SlotAssignment
{
    public string ProfileId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public SlotAssignment()
    {
    }

    public SlotAssignment(string profileId, string name)
    {
        ProfileId = profileId;
        Name = name;
    }

    public SlotAssignment Clone() => new(ProfileId, Name);
}

/// <summary>
/// 基础身份键（v4）：学习状态和基础覆盖共用同一套键。
/// 槽位按位置（s:序号）归属——槽位是设备模式顺序上的独立基础，绑定同一条曲线的两个槽位
/// 各自有目标覆盖与学习偏移；挡位按稳定 GearId（拖动重排不变）；手动固定为 manual。
/// </summary>
public static class SmartBaseKey
{
    public const string Manual = "manual";

    /// <summary>槽位基础键：按位置（1 起），与设备模式顺序一致。</summary>
    public static string ForSlot(int slotNumber) =>
        slotNumber < 1 ? string.Empty : "s:" + slotNumber.ToString(CultureInfo.InvariantCulture);

    public static string ForGear(string? gearId) =>
        string.IsNullOrWhiteSpace(gearId) ? string.Empty : "g:" + gearId;

    public static bool IsValid(string? key) =>
        !string.IsNullOrWhiteSpace(key) &&
        (string.Equals(key, Manual, StringComparison.OrdinalIgnoreCase) ||
         key.StartsWith("s:", StringComparison.OrdinalIgnoreCase) ||
         key.StartsWith("g:", StringComparison.OrdinalIgnoreCase));
}

/// <summary>智能页“基础覆盖”下拉框的选项：Key 是基础身份键，Display 是槽位/挡位/手动描述。</summary>
public sealed record SmartBaseOption(string Key, string Display);

/// <summary>
/// 基础覆盖（v4）：只覆盖目标温度和策略，其余策略继承全局；两个字段都为空表示完全跟随全局。
/// 不设独立的智能开关，开关只由全局 Smart.Enabled 和时间表三态决定。
/// </summary>
public sealed class BaseOverride
{
    public string Key { get; set; } = string.Empty;

    /// <summary>null = 跟随全局；否则 40–95°C。</summary>
    public int? TargetTemperatureC { get; set; }

    /// <summary>null = 跟随全局。</summary>
    public SmartStrategy? Strategy { get; set; }

    [JsonIgnore]
    public bool FollowsGlobal => !TargetTemperatureC.HasValue && !Strategy.HasValue;

    public BaseOverride Clone() => new()
    {
        Key = Key,
        TargetTemperatureC = TargetTemperatureC,
        Strategy = Strategy
    };
}

/// <summary>
/// 基础学习状态（v4）：按基础身份持久化学习偏移，替代 v3 夹在全局/时段配置里的 +10/−10。
/// </summary>
public sealed class BaseLearningState
{
    public string Key { get; set; } = string.Empty;

    /// <summary>学习偏移（占空比百分点），限制在 ±10。</summary>
    public double OffsetPercent { get; set; }

    public BaseLearningState Clone() => new()
    {
        Key = Key,
        OffsetPercent = OffsetPercent
    };
}

public sealed class CurveLibrary
{
    /// <summary>v4：全局策略 + 按基础的学习状态/覆盖 + 时间表三态。</summary>
    public const int CurrentVersion = 4;

    public int Version { get; set; } = CurrentVersion;

    public ObservableCollection<CurveProfile> Profiles { get; set; } = [];

    public ObservableCollection<SlotAssignment> Slots { get; set; } = [];

    /// <summary>手动挡位表，独立于自动槽位。</summary>
    public ObservableCollection<GearProfile> Gears { get; set; } = [];

    /// <summary>智能调节的全局策略（PC 端计算）。</summary>
    public SmartControlSettings Smart { get; set; } = new();

    /// <summary>基础覆盖（v4）：按槽位位置 / GearId / manual 归属，只含目标温度 + 策略。</summary>
    public ObservableCollection<BaseOverride> BaseOverrides { get; set; } = [];

    /// <summary>基础学习状态（v4）：按槽位位置 / GearId / manual 归属。</summary>
    public ObservableCollection<BaseLearningState> LearningStates { get; set; } = [];

    /// <summary>时间表条目（v2 新增）；到点由 PC 下发 #SCHED 接管。</summary>
    public ObservableCollection<ScheduleEntry> Schedules { get; set; } = [];

    /// <summary>
    /// 时间表总开关（v3.2.0）：关闭时计划仍可计算用于预览，但不再评估/接管；
    /// 旧配置没有这个键时为 true。
    /// </summary>
    public bool ScheduleMasterEnabled { get; set; } = true;

    public CurveProfile? GetProfile(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        foreach (CurveProfile profile in Profiles)
        {
            if (string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return profile;
            }
        }

        return null;
    }

    /// <summary>槽位按位置取身份键；越界返回 null。绑定的曲线换了不影响该槽位自己的覆盖/学习。</summary>
    public string? GetSlotBaseKey(int slotNumber) =>
        slotNumber >= 1 && slotNumber <= Slots.Count ? SmartBaseKey.ForSlot(slotNumber) : null;

    /// <summary>挡位按稳定 Id 取身份键；序号越界时返回 null。</summary>
    public string? GetGearBaseKey(int gearNo)
    {
        GearProfile? gear = Gears.FirstOrDefault(g => g.No == gearNo);
        return gear is null ? null : SmartBaseKey.ForGear(gear.Id);
    }

    public BaseOverride? GetBaseOverride(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        return BaseOverrides.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 写基础覆盖：目标温度/策略传 null 表示跟随全局；两者都为 null 等价于清除该基础覆盖。
    /// 基础覆盖不包含智能开关，智能开关只由全局 Smart.Enabled 和时间表三态决定。
    /// </summary>
    public void SetBaseOverride(string? key, int? targetTemperatureC, SmartStrategy? strategy)
    {
        if (string.IsNullOrWhiteSpace(key) || !IsKnownBaseKey(key))
        {
            return;
        }

        int? target = targetTemperatureC is int value && value > 0
            ? Math.Clamp(value, SmartControlSettings.MinTargetC, SmartControlSettings.MaxTargetC)
            : null;
        SmartStrategy? normalizedStrategy = strategy is { } s && Enum.IsDefined(s) ? s : null;
        BaseOverride? existing = GetBaseOverride(key);
        if (!target.HasValue && !normalizedStrategy.HasValue)
        {
            if (existing is not null)
            {
                BaseOverrides.Remove(existing);
            }

            return;
        }

        if (existing is null)
        {
            BaseOverrides.Add(new BaseOverride
            {
                Key = key,
                TargetTemperatureC = target,
                Strategy = normalizedStrategy
            });
            return;
        }

        existing.TargetTemperatureC = target;
        existing.Strategy = normalizedStrategy;
    }

    /// <summary>清除某个基础的目标/策略覆盖，恢复完全跟随全局。</summary>
    public void ClearBaseOverride(string? key)
    {
        BaseOverride? existing = GetBaseOverride(key);
        if (existing is not null)
        {
            BaseOverrides.Remove(existing);
        }
    }

    public BaseLearningState? GetLearningState(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        return LearningStates.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public double GetLearningOffset(string? key) => GetLearningState(key)?.OffsetPercent ?? 0;

    /// <summary>写回当前基础的学习偏移；key 为空时忽略（保持从 0 开始，不往全局策略里塞）。</summary>
    public void SetLearningOffset(string? key, double offset)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        double clamped = Math.Round(
            Math.Clamp(offset, -SmartControlSettings.MaxLearningOffset, SmartControlSettings.MaxLearningOffset),
            2);
        BaseLearningState? state = GetLearningState(key);
        if (state is null)
        {
            LearningStates.Add(new BaseLearningState { Key = key, OffsetPercent = clamped });
            return;
        }

        state.OffsetPercent = clamped;
    }

    /// <summary>清零某个基础的学习偏移：编辑曲线/挡位、复制基础、用户点“清零”时用。</summary>
    public void ResetLearning(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        BaseLearningState? state = GetLearningState(key);
        if (state is not null)
        {
            state.OffsetPercent = 0;
        }
    }

    /// <summary>
    /// 合成某一基础的有效智能策略：全局策略为基底 → 基础覆盖（目标/策略）→ 该基础的学习偏移。
    /// 时间表三态只负责开关，不改变这里的目标/策略；结果是一份运行时副本，改动不会写回全局。
    /// </summary>
    public SmartControlSettings BuildEffectiveSmart(string? baseKey)
    {
        SmartControlSettings effective = Smart.ClonePolicy();
        BaseOverride? overrides = GetBaseOverride(baseKey);
        if (overrides is not null)
        {
            if (overrides.TargetTemperatureC is int target)
            {
                effective.TargetTemperatureC = target;
            }

            if (overrides.Strategy is SmartStrategy strategy)
            {
                effective.Strategy = strategy;
            }
        }

        effective.LearningOffsetPercent = GetLearningOffset(baseKey);
        return effective;
    }

    /// <summary>
    /// 曲线点被改后重置所有绑定到这条曲线的槽位的学习偏移（槽位身份按位置，所以按绑定关系找）。
    /// 同一曲线被多个槽位使用时，这些槽位各自的学习都作废——它们的基准曲线一起变了。
    /// </summary>
    public void ResetLearningForProfileCurve(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return;
        }

        for (int i = 0; i < Slots.Count; i++)
        {
            if (string.Equals(Slots[i].ProfileId, profileId, StringComparison.OrdinalIgnoreCase))
            {
                ResetLearning(SmartBaseKey.ForSlot(i + 1));
            }
        }
    }

    /// <summary>基础身份键是否仍有对应的槽位/挡位；manual 永远有效。</summary>
    private bool IsKnownBaseKey(string key)
    {
        if (string.Equals(key, SmartBaseKey.Manual, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (key.StartsWith("s:", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(key[2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotNumber) &&
                   slotNumber >= 1 &&
                   slotNumber <= Slots.Count;
        }

        if (key.StartsWith("g:", StringComparison.OrdinalIgnoreCase))
        {
            string gearId = key[2..];
            return Gears.Any(g => string.Equals(g.Id, gearId, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    public static List<GearProfile> CreateDefaultGears() =>
    [
        new(1, "低", FanCurve.DutyToRpm(30)),
        new(2, "中", FanCurve.DutyToRpm(60)),
        new(3, "高", FanCurve.DutyToRpm(100))
    ];

    public static CurveLibrary CreateDefault()
    {
        var library = new CurveLibrary { Version = CurrentVersion };
        var quiet = new CurveProfile { Id = Guid.NewGuid().ToString("N"), Name = "QUIET", Points = FanCurve.CreateQuiet() };
        var balanced = new CurveProfile { Id = Guid.NewGuid().ToString("N"), Name = "BALANCED", Points = FanCurve.CreateBalanced() };
        var turbo = new CurveProfile { Id = Guid.NewGuid().ToString("N"), Name = "TURBO", Points = FanCurve.CreateTurbo() };
        library.Profiles.Add(quiet);
        library.Profiles.Add(balanced);
        library.Profiles.Add(turbo);
        library.Slots.Add(new SlotAssignment(quiet.Id, "QUIET"));
        library.Slots.Add(new SlotAssignment(balanced.Id, "BALANCED"));
        library.Slots.Add(new SlotAssignment(turbo.Id, "TURBO"));
        library.Gears = new ObservableCollection<GearProfile>(CreateDefaultGears());
        library.Smart = new SmartControlSettings();
        library.BaseOverrides = [];
        library.LearningStates = [];
        library.Schedules = [];
        return library;
    }

    /// <summary>
    /// 读取损坏/手改过的 profiles.json 后做一次自修复，绝不因坏数据崩溃。
    /// v4：保留挡位稳定 Id，清理已没有对应曲线/挡位的基础覆盖与学习状态。
    /// </summary>
    public void Normalize()
    {
        Version = CurrentVersion;
        Profiles ??= [];
        Slots ??= [];
        Gears ??= [];
        Schedules ??= [];
        BaseOverrides ??= [];
        LearningStates ??= [];
        Smart ??= new SmartControlSettings();
        Smart.Normalize();

        if (Profiles.Count == 0)
        {
            CurveLibrary defaults = CreateDefault();
            ReplaceAll(Profiles, defaults.Profiles);
            ReplaceAll(Slots, defaults.Slots);
            ReplaceAll(Gears, defaults.Gears);
            BaseOverrides.Clear();
            LearningStates.Clear();
            NormalizeSchedules();
            return;
        }

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedProfileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Profiles.Count; i++)
        {
            CurveProfile profile = Profiles[i];
            if (string.IsNullOrWhiteSpace(profile.Id) || !usedIds.Add(profile.Id))
            {
                profile.Id = Guid.NewGuid().ToString("N");
                usedIds.Add(profile.Id);
            }

            if (!NameRules.IsValidProfileName(profile.Name, out _))
            {
                profile.Name = MakeUniqueProfileName($"CURVE{i + 1}", usedProfileNames);
            }
            else if (!usedProfileNames.Add(profile.Name))
            {
                profile.Name = MakeUniqueProfileName(profile.Name, usedProfileNames);
            }

            if (!FanCurve.IsValid(profile.Points, out _))
            {
                profile.Points = FanCurve.CreateBalanced();
            }
        }

        var validSlots = new List<SlotAssignment>();
        var usedSlotNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SlotAssignment slot in Slots)
        {
            CurveProfile? profile = GetProfile(slot.ProfileId);
            if (profile is null)
            {
                continue;
            }

            string name = slot.Name?.Trim() ?? string.Empty;
            if (!NameRules.IsValidSlotName(name, out _))
            {
                name = MakeUniqueSlotName($"SLOT{validSlots.Count + 1}", usedSlotNames);
            }
            else if (!usedSlotNames.Add(name))
            {
                name = MakeUniqueSlotName(name, usedSlotNames);
            }

            validSlots.Add(new SlotAssignment(profile.Id, name));
            if (validSlots.Count >= NameRules.MaxSlots)
            {
                break;
            }
        }

        // 设备支持 3–8 个自动槽位：不足 3 个时用库中曲线补齐，保证模式顺序稳定。
        int padIndex = 0;
        while (validSlots.Count < NameRules.MinSlots)
        {
            CurveProfile profile = Profiles[padIndex % Profiles.Count];
            padIndex++;
            string name = MakeUniqueSlotName($"SLOT{validSlots.Count + 1}", usedSlotNames);
            validSlots.Add(new SlotAssignment(profile.Id, name));
        }

        ReplaceAll(Slots, validSlots);

        if (Gears.Count == 0)
        {
            ReplaceAll(Gears, CreateDefaultGears());
            BaseOverrides.Clear();
            LearningStates.Clear();
            NormalizeSchedules();
            return;
        }

        var normalizedGears = new List<GearProfile>();
        var usedGearNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedGearIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GearProfile gear in Gears)
        {
            if (normalizedGears.Count >= NameRules.MaxGears)
            {
                break;
            }

            string name = gear.Name?.Trim() ?? string.Empty;
            if (!NameRules.IsValidGearName(name, out _))
            {
                // 默认名用 PRESET n：界面已经带“GEAR 序号”前缀，避免“GEAR n · GEAR n”重复（v3.3.2 终审）
                name = MakeUniqueGearName($"PRESET {normalizedGears.Count + 1}", usedGearNames);
            }
            else if (!usedGearNames.Add(name))
            {
                name = MakeUniqueGearName(name, usedGearNames);
            }

            // Id 是学习状态/覆盖的稳定键：重排、改名、改占空比都不动它；
            // 只有缺失或重复时才补一个新的（v3→v4 的 legacy-gear-{No} 已在迁移时写入）。
            string id = gear.Id?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id) || !usedGearIds.Add(id))
            {
                id = Guid.NewGuid().ToString("N");
                usedGearIds.Add(id);
            }

            var normalized = new GearProfile
            {
                Id = id,
                No = normalizedGears.Count + 1,
                Name = name,
                DutyPercent = Math.Clamp(gear.DutyPercent, 0, 100)
            };
            normalizedGears.Add(normalized);
        }

        ReplaceAll(Gears, normalizedGears);

        NormalizeSchedules();
        NormalizeSmartBaseStates();
    }

    /// <summary>
    /// 基础覆盖/学习状态自修复：去掉空键和已没有对应曲线或挡位的条目，按基础身份去重，
    /// 目标温度限制在 40–95，偏移限制在 ±10。
    /// </summary>
    private void NormalizeSmartBaseStates()
    {
        var overrides = new List<BaseOverride>();
        var seenOverrideKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (BaseOverride? item in BaseOverrides)
        {
            if (item is null ||
                !SmartBaseKey.IsValid(item.Key) ||
                !seenOverrideKeys.Add(item.Key) ||
                !IsKnownBaseKey(item.Key))
            {
                continue;
            }

            int? target = item.TargetTemperatureC;
            if (target.HasValue && target.Value <= 0)
            {
                target = null;
            }
            else if (target.HasValue)
            {
                target = Math.Clamp(target.Value, SmartControlSettings.MinTargetC, SmartControlSettings.MaxTargetC);
            }

            SmartStrategy? strategy = item.Strategy;
            if (strategy.HasValue && !Enum.IsDefined(strategy.Value))
            {
                strategy = null;
            }

            var normalized = new BaseOverride
            {
                Key = item.Key,
                TargetTemperatureC = target,
                Strategy = strategy
            };
            // 两个字段都跟随全局的覆盖没有意义，保留它只会增加“这里到底设了什么”的疑问
            if (!normalized.FollowsGlobal)
            {
                overrides.Add(normalized);
            }
        }

        ReplaceAll(BaseOverrides, overrides);

        var learning = new List<BaseLearningState>();
        var seenLearningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (BaseLearningState? item in LearningStates)
        {
            if (item is null ||
                !SmartBaseKey.IsValid(item.Key) ||
                !seenLearningKeys.Add(item.Key) ||
                !IsKnownBaseKey(item.Key))
            {
                continue;
            }

            double offset = Math.Round(
                Math.Clamp(item.OffsetPercent, -SmartControlSettings.MaxLearningOffset, SmartControlSettings.MaxLearningOffset),
                2);
            learning.Add(new BaseLearningState { Key = item.Key, OffsetPercent = offset });
        }

        ReplaceAll(LearningStates, learning);
    }

    /// <summary>时间表自修复：补 Id、修时间、清理失效目标；没带标记的失效目标回退到第一个槽位/挡位。</summary>
    private void NormalizeSchedules()
    {
        var result = new List<ScheduleEntry>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ScheduleEntry? entry in Schedules)
        {
            if (entry is null || result.Count >= ScheduleEntry.MaxEntries)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Id) || !usedIds.Add(entry.Id))
            {
                entry.Id = Guid.NewGuid().ToString("N");
                usedIds.Add(entry.Id);
            }

            entry.Normalize();

            // v4：时间表不再持有完整智能配置；旧 SmartConfig 在迁移/反序列化时被丢弃，
            // 时段只保留三态（Inherit/ForceOn/ForceOff），学习状态归基础。

            // 目标已被删除的条目保留原目标键和标记，等用户在那一行重新选目标（E10）；这里只修没带标记的失效目标
            if (!entry.TargetMissing &&
                (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) ||
                 (kind == ScheduleTargetKind.Slot && number > Slots.Count) ||
                 (kind == ScheduleTargetKind.Gear && Gears.All(g => g.No != number))))
            {
                entry.Target = Slots.Count > 0
                    ? ScheduleTarget.SlotKey(1)
                    : ScheduleTarget.GearKey(Gears.Count > 0 ? Gears[0].No : 1);
            }

            result.Add(entry);
        }

        ReplaceAll(Schedules, result);
    }

    private static void ReplaceAll<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        var items = source.ToList();
        bool same = items.Count == target.Count;
        if (same)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (!ReferenceEquals(items[i], target[i]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (same)
        {
            // 内容引用未变时不重建集合，避免每次保存都刷新界面、打断输入
            return;
        }

        target.Clear();
        foreach (T item in items)
        {
            target.Add(item);
        }
    }

    public static string MakeUniqueProfileName(string baseName, ISet<string> used)
    {
        string candidate = baseName;
        int suffix = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{baseName}{suffix++}";
        }

        return candidate;
    }

    public static string MakeUniqueSlotName(string baseName, ISet<string> used)
    {
        string candidate = baseName.Length > NameRules.SlotNameMax
            ? baseName[..NameRules.SlotNameMax]
            : baseName;
        int suffix = 2;
        while (!used.Add(candidate))
        {
            string tail = suffix++.ToString(CultureInfo.InvariantCulture);
            int keep = Math.Max(1, NameRules.SlotNameMax - tail.Length);
            candidate = (baseName.Length > keep ? baseName[..keep] : baseName) + tail;
        }

        return candidate;
    }

    public static string MakeUniqueGearName(string baseName, ISet<string> used)
    {
        if (baseName.Length > NameRules.GearNameMax)
        {
            baseName = baseName[..NameRules.GearNameMax];
        }

        string candidate = baseName;
        int suffix = 2;
        while (!used.Add(candidate))
        {
            string tail = suffix++.ToString(CultureInfo.InvariantCulture);
            int keep = Math.Max(1, NameRules.GearNameMax - tail.Length);
            candidate = (baseName.Length > keep ? baseName[..keep] : baseName) + tail;
        }

        return candidate;
    }
}

public sealed class CoolerSlotState
{
    public string Name { get; init; } = string.Empty;

    public List<FanCurvePoint> Points { get; init; } = [];

    public string Summary => FanCurve.Summary(Points);
}

/// <summary>
/// 设备端时间表显示状态（协议 v4 的 #STATE sstate）。由 PC 计算后经 #SSTATE 下发，设备只负责画时钟；
/// 设备回显原值。Unknown 只用于 v3 帧缺字段。
/// </summary>
public enum DeviceScheduleState
{
    Unknown,
    Off,
    Idle,
    Active,
    Yielded
}

/// <summary>
/// 设备按键请求（协议 v4 的 #STATE kact/kseq 或 req=action:seq）。
/// 设备只发请求、不改本地状态；PC 处理成功后再下发 #SMART / #SCHED。
/// </summary>
public sealed record DeviceRequest(string Action, int Sequence);

public sealed class CoolerDeviceState
{
    public bool IsManual { get; init; }

    public int SlotNumber { get; init; }

    public int SlotCount { get; init; }

    public List<CoolerSlotState> Slots { get; init; } = [];

    /// <summary>设备当前的实际输出（%）。</summary>
    public int Duty { get; init; }

    /// <summary>手动基准风速（%）：基础为 MANUAL 时设备按它出风。</summary>
    public int ManualDuty { get; init; }

    /// <summary>手动基准来自 PC 的挡位序号（1–8）；0 表示自定义手动，不是来自挡位。</summary>
    public int GearNumber { get; init; }

    /// <summary>附加开关：智能调节在运行（设备 direct 为 1，输出由 PC 下发）。</summary>
    public bool SmartOn { get; init; }

    /// <summary>附加开关：时间表接管中（设备 direct 为 2）。</summary>
    public bool SchedOn { get; init; }

    /// <summary>时间表当前时段是否开智能。</summary>
    public bool SchedSmart { get; init; }

    /// <summary>校准接管：0 无，1 CALIB，2 AMBIENT。</summary>
    public int Calibration { get; init; }

    /// <summary>设备最近一次基础变化的来源：p 电脑，k 设备按键。</summary>
    public char LastSource { get; init; }

    public int FrequencyHz { get; init; }

    public int PeriodSeconds { get; init; }

    public int OffDuty { get; init; }

    public bool PcConnected { get; init; }

    /// <summary>设备 OLED 是否点亮（协议 v4 的 oled=1/0）。v3 帧缺字段时按点亮处理。</summary>
    public bool DisplayOn { get; init; } = true;

    /// <summary>时间表总开关回显（协议 v4 的 smaster=1/0）；v3 帧缺字段时为 null（未知）。</summary>
    public bool? ScheduleMasterOn { get; init; }

    /// <summary>
    /// 电脑是否已通过 #PAUSE 1 暂停推送（协议 v4 的 paused=1/0）。
    /// null 表示设备帧里没有这个字段（v3 旧固件），即旧固件不支持暂停命令。
    /// </summary>
    public bool? Paused { get; init; }

    /// <summary>设备绘制时钟用的时间表状态（协议 v4 的 sstate）；v3 帧缺字段为 Unknown。</summary>
    public DeviceScheduleState ScheduleState { get; init; } = DeviceScheduleState.Unknown;

    /// <summary>设备按键请求；只在设备发出后的 2 秒窗口内出现在状态帧里。</summary>
    public DeviceRequest? Request { get; init; }

    public DateTime UpdatedAt { get; init; }
}

public static class NameRules
{
    public const int SlotNameMax = 8;
    public const int ProfileNameMax = 12;
    public const int GearNameMax = 12;
    public const int MaxSlots = 8;
    public const int MinSlots = 3;
    public const int MaxGears = 8;

    public static bool IsValidSlotName(string? name, out string? error)
    {
        return IsValidAsciiName(name, SlotNameMax, out error) &&
               !string.Equals(name, "MANUAL", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidProfileName(string? name, out string? error)
    {
        return IsValidAsciiName(name, ProfileNameMax, out error);
    }

    /// <summary>挡位名称只用于界面，允许中文，限制长度且不含控制字符。</summary>
    public static bool IsValidGearName(string? name, out string? error)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            error = "GEAR 名称不能为空";
            return false;
        }

        if (trimmed.Length > GearNameMax)
        {
            error = $"GEAR 名称最多 {GearNameMax} 个字符";
            return false;
        }

        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                error = "GEAR 名称不能包含控制字符";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool IsValidAsciiName(string? name, int maxLength, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "名称不能为空";
            return false;
        }

        if (name.Length > maxLength)
        {
            error = $"名称最多 {maxLength} 个字符";
            return false;
        }

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
            {
                error = "仅允许 ASCII 字母、数字、_、-";
                return false;
            }
        }

        error = null;
        return true;
    }
}

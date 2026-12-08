using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace CoolerMonitor.Models;

/// <summary>
/// 时间表时段的智能三态（v4）：默认继承全局；ForceOn/ForceOff 覆盖全局开关。
/// 时段不再持有完整智能配置，也不独立保存学习状态。
/// </summary>
public enum ScheduleSmartMode
{
    Inherit,
    ForceOn,
    ForceOff
}

/// <summary>时间表行三态下拉框的选项：Mode 绑定到 ScheduleEntry.SmartMode，Display 是中文文案。</summary>
public sealed record ScheduleSmartOption(ScheduleSmartMode Mode, string Display);

public static class ScheduleSmartInfo
{
    public static string DisplayName(ScheduleSmartMode mode) => mode switch
    {
        ScheduleSmartMode.ForceOn => "强制开",
        ScheduleSmartMode.ForceOff => "强制关",
        _ => "继承"
    };

    /// <summary>计划卡片里的短后缀；“继承”不写，避免每行都堆一句。</summary>
    public static string PlanSuffix(ScheduleSmartMode mode) => mode switch
    {
        ScheduleSmartMode.ForceOn => "（智能强制开）",
        ScheduleSmartMode.ForceOff => "（智能强制关）",
        _ => string.Empty
    };

    /// <summary>时间表行下拉框用的固定选项，顺序即“继承 / 强制开 / 强制关”。</summary>
    public static IReadOnlyList<ScheduleSmartOption> Options { get; } =
    [
        new(ScheduleSmartMode.Inherit, DisplayName(ScheduleSmartMode.Inherit)),
        new(ScheduleSmartMode.ForceOn, DisplayName(ScheduleSmartMode.ForceOn)),
        new(ScheduleSmartMode.ForceOff, DisplayName(ScheduleSmartMode.ForceOff))
    ];
}

/// <summary>
/// 时间表条目：星期 + 开始/结束时间 + 目标（自动槽位或手动挡位）+ 启用 + 智能三态。
/// 时间存为 "HH:mm" 字符串，便于手改 profiles.json；跨午夜由 Start &gt; End 表示。
/// </summary>
public sealed class ScheduleEntry : INotifyPropertyChanged
{
    /// <summary>时间表条目上限；UI 与加载自修复共用同一常量。</summary>
    public const int MaxEntries = 32;

    private bool _enabled = true;
    private string _startText = "08:00";
    private string _endText = "18:00";
    private string _target = "S1";
    private ScheduleSmartMode _smartMode = ScheduleSmartMode.Inherit;
    private bool _targetMissing;
    private bool _mon = true;
    private bool _tue = true;
    private bool _wed = true;
    private bool _thu = true;
    private bool _fri = true;
    private bool _sat;
    private bool _sun;
    private string _statusText = "—";
    private SchedulePlanStatus _planStatus = SchedulePlanStatus.Disabled;
    private string _rowAccentKey = "None";
    private bool _deleteArmed;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }

    public string StartText
    {
        get => _startText;
        set
        {
            if (Set(ref _startText, value ?? string.Empty))
            {
                RaiseWindowChanged();
            }
        }
    }

    public string EndText
    {
        get => _endText;
        set
        {
            if (Set(ref _endText, value ?? string.Empty))
            {
                RaiseWindowChanged();
            }
        }
    }

    /// <summary>目标键：S1–S8 表示自动槽位，G1–G8 表示手动挡位。</summary>
    public string Target
    {
        get => _target;
        set
        {
            if (Set(ref _target, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(TargetText));
                OnPropertyChanged(nameof(TargetDisplayKey));
            }
        }
    }

    /// <summary>
    /// 时间表行目标下拉框用的键。目标被删后加一个“!”后缀：下拉框里显示成“槽位 2（已删除）”这样的占位项，
    /// 不会把同序号的新槽位/挡位当成这一行还在用的目标。
    /// </summary>
    [JsonIgnore]
    public string TargetDisplayKey => _targetMissing ? _target + MissingTargetSuffix : _target;

    /// <summary>占位项键的后缀；带它的键不是合法的目标键，TryParse 会拒绝。</summary>
    public const string MissingTargetSuffix = "!";

    /// <summary>
    /// 该时段的智能三态（v4）：Inherit 用全局 Smart.Enabled，ForceOn/ForceOff 覆盖全局。
    /// 旧文件没有这个键时默认继承；旧 SmartEnabled 布尔字段不再读取（v3 迁移统一重置为继承）。
    /// </summary>
    public ScheduleSmartMode SmartMode
    {
        get => _smartMode;
        set
        {
            if (Set(ref _smartMode, value))
            {
                OnPropertyChanged(nameof(SmartModeText));
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    [JsonIgnore]
    public string SmartModeText => ScheduleSmartInfo.DisplayName(_smartMode);

    /// <summary>
    /// 持久化标记：目标槽位或挡位已被删除。保留原目标键，不改指其它目标；
    /// 用户在这一行重新选目标时清除。
    /// </summary>
    public bool TargetMissing
    {
        get => _targetMissing;
        set
        {
            if (Set(ref _targetMissing, value))
            {
                OnPropertyChanged(nameof(TargetDisplayKey));
                OnPropertyChanged(nameof(TargetText));
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    public bool Mon
    {
        get => _mon;
        set
        {
            if (Set(ref _mon, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    public bool Tue
    {
        get => _tue;
        set
        {
            if (Set(ref _tue, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    public bool Wed
    {
        get => _wed;
        set
        {
            if (Set(ref _wed, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    public bool Thu
    {
        get => _thu;
        set
        {
            if (Set(ref _thu, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    public bool Fri
    {
        get => _fri;
        set
        {
            if (Set(ref _fri, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    public bool Sat
    {
        get => _sat;
        set
        {
            if (Set(ref _sat, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    public bool Sun
    {
        get => _sun;
        set
        {
            if (Set(ref _sun, value))
            {
                RaiseDaysChanged();
            }
        }
    }

    [JsonIgnore]
    public bool HasAnyDay => _mon || _tue || _wed || _thu || _fri || _sat || _sun;

    [JsonIgnore]
    public bool CrossesMidnight =>
        ScheduleTime.TryParse(_startText, out TimeOnly start) &&
        ScheduleTime.TryParse(_endText, out TimeOnly end) &&
        start > end;

    [JsonIgnore]
    public string WindowText => CrossesMidnight
        ? $"{_startText} → 次日 {_endText}"
        : $"{_startText} – {_endText}";

    [JsonIgnore]
    public string DaysText
    {
        get
        {
            if (_mon && _tue && _wed && _thu && _fri && _sat && _sun)
            {
                return "每天";
            }

            if (_mon && _tue && _wed && _thu && _fri && !_sat && !_sun)
            {
                return "工作日";
            }

            if (!_mon && !_tue && !_wed && !_thu && !_fri && _sat && _sun)
            {
                return "周末";
            }

            var parts = new List<string>(7);
            if (_mon) parts.Add("一");
            if (_tue) parts.Add("二");
            if (_wed) parts.Add("三");
            if (_thu) parts.Add("四");
            if (_fri) parts.Add("五");
            if (_sat) parts.Add("六");
            if (_sun) parts.Add("日");
            return parts.Count == 0 ? "未选择" : "周" + string.Join("、", parts);
        }
    }

    /// <summary>目标的通用描述（不带槽位/挡位名称）；目标已被删除时带上“（已删除）”。</summary>
    [JsonIgnore]
    public string TargetText => ScheduleTarget.Describe(_target, null) + (_targetMissing ? "（已删除）" : string.Empty);

    [JsonIgnore]
    public string SummaryText => $"{DaysText} · {WindowText} · {TargetText}";

    /// <summary>界面状态列：接管中 / 已让出 / 目标已删除 / 待应用 / 应生效 / —。</summary>
    [JsonIgnore]
    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value ?? "—");
    }

    /// <summary>
    /// 最终执行计划里的状态（绿/橙/红/灰），只用于界面着色，不写进 profiles.json。
    /// 由 SchedulePlan.Build 在计划刷新时写入并触发属性通知。
    /// </summary>
    [JsonIgnore]
    public SchedulePlanStatus PlanStatus
    {
        get => _planStatus;
        set
        {
            if (Set(ref _planStatus, value))
            {
                OnPropertyChanged(nameof(PlanStatusText));
                OnPropertyChanged(nameof(PlanDotColorKey));
            }
        }
    }

    /// <summary>状态点的可读文字（完全应用 / 部分被覆盖 / 完全被覆盖 / 停用 …）。</summary>
    [JsonIgnore]
    public string PlanStatusText => SchedulePlanStatusInfo.Text(_planStatus);

    /// <summary>状态点颜色键：Green / Orange / Red / Grey，界面据此选画刷。</summary>
    [JsonIgnore]
    public string PlanDotColorKey => SchedulePlanStatusInfo.ColorKey(_planStatus);

    /// <summary>
    /// 行左侧 3px 竖条（只用于当前时段高亮，不持久化）：Green = 正在接管，Amber = 当前时段但未执行，None = 普通行。
    /// 由 UpdateScheduleUi 按计划写入。
    /// </summary>
    [JsonIgnore]
    public string RowAccentKey
    {
        get => _rowAccentKey;
        set
        {
            if (Set(ref _rowAccentKey, value ?? "None"))
            {
                OnPropertyChanged(nameof(RowAccentVisible));
            }
        }
    }

    [JsonIgnore]
    public bool RowAccentVisible => _rowAccentKey is "Green" or "Amber";

    /// <summary>
    /// 时间表行删除按钮的两步确认状态（只用于界面，不持久化）。
    /// 第一次点为 true（显示红色 ×），第二次才真正删除；点页面其它位置复位。
    /// </summary>
    [JsonIgnore]
    public bool DeleteArmed
    {
        get => _deleteArmed;
        set
        {
            if (Set(ref _deleteArmed, value))
            {
                OnPropertyChanged(nameof(DeleteLabel));
            }
        }
    }

    [JsonIgnore]
    public string DeleteLabel => _deleteArmed ? "×" : "−";

    public bool IsDayEnabled(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => _mon,
        DayOfWeek.Tuesday => _tue,
        DayOfWeek.Wednesday => _wed,
        DayOfWeek.Thursday => _thu,
        DayOfWeek.Friday => _fri,
        DayOfWeek.Saturday => _sat,
        _ => _sun
    };

    /// <summary>返回包含 now 的窗口；跨午夜时窗口可能从前一天开始。</summary>
    public bool TryGetActiveWindow(DateTime now, out DateTime windowStart, out DateTime windowEnd)
    {
        windowStart = default;
        windowEnd = default;
        if (!ScheduleTime.TryParse(_startText, out TimeOnly start) ||
            !ScheduleTime.TryParse(_endText, out TimeOnly end) ||
            start == end)
        {
            return false;
        }

        TimeOnly time = TimeOnly.FromDateTime(now);

        if (start < end)
        {
            if (!IsDayEnabled(now.DayOfWeek) || time < start || time >= end)
            {
                return false;
            }

            windowStart = now.Date + start.ToTimeSpan();
            windowEnd = now.Date + end.ToTimeSpan();
            return true;
        }

        // 跨午夜：今天在时段内，或昨天开始、今天结束
        if (IsDayEnabled(now.DayOfWeek) && time >= start)
        {
            windowStart = now.Date + start.ToTimeSpan();
            windowEnd = windowStart.AddDays(1).Date + end.ToTimeSpan();
            return true;
        }

        DayOfWeek yesterday = now.AddDays(-1).DayOfWeek;
        if (IsDayEnabled(yesterday) && time < end)
        {
            windowStart = now.Date.AddDays(-1) + start.ToTimeSpan();
            windowEnd = now.Date + end.ToTimeSpan();
            return true;
        }

        return false;
    }

    /// <summary>下一次开始时间（今天起 8 天内），跨午夜时结束时间自动顺延到次日。</summary>
    public DateTime? GetNextStart(DateTime now)
    {
        if (!ScheduleTime.TryParse(_startText, out TimeOnly start) ||
            !ScheduleTime.TryParse(_endText, out TimeOnly end) ||
            start == end)
        {
            return null;
        }

        for (int offset = 0; offset <= 8; offset++)
        {
            DateTime day = now.Date.AddDays(offset);
            if (!IsDayEnabled(day.DayOfWeek))
            {
                continue;
            }

            DateTime candidate = day + start.ToTimeSpan();
            if (candidate > now)
            {
                return candidate;
            }
        }

        return null;
    }

    public bool TryGetWindowForStart(DateTime start, out DateTime windowEnd)
    {
        windowEnd = default;
        if (!ScheduleTime.TryParse(_endText, out TimeOnly end))
        {
            return false;
        }

        windowEnd = start.Date + end.ToTimeSpan();
        if (windowEnd <= start)
        {
            windowEnd = windowEnd.AddDays(1);
        }

        return true;
    }

    public void Normalize()
    {
        if (!ScheduleTime.TryParse(_startText, out TimeOnly start))
        {
            start = new TimeOnly(8, 0);
            _startText = "08:00";
        }

        if (!ScheduleTime.TryParse(_endText, out TimeOnly end))
        {
            end = new TimeOnly(18, 0);
            _endText = "18:00";
        }

        if (start == end)
        {
            end = start.Add(TimeSpan.FromHours(1));
            _endText = end.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        Target = ScheduleTarget.NormalizeKey(_target);
        if (!Enum.IsDefined(_smartMode))
        {
            SmartMode = ScheduleSmartMode.Inherit;
        }
        // v3.2.0：允许一个星期一都不选；未选星期的条目保存后不参与计划与覆盖计算，
        // 不再强制改成一至五（旧行为会让用户无法表达“暂时不生效”的条目）。

        OnPropertyChanged(string.Empty);
    }

    public ScheduleEntry Clone()
    {
        return new ScheduleEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            Enabled = Enabled,
            StartText = StartText,
            EndText = EndText,
            Target = Target,
            Mon = Mon,
            Tue = Tue,
            Wed = Wed,
            Thu = Thu,
            Fri = Fri,
            Sat = Sat,
            Sun = Sun,
            SmartMode = SmartMode,
            TargetMissing = TargetMissing
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void RaiseWindowChanged()
    {
        OnPropertyChanged(nameof(CrossesMidnight));
        OnPropertyChanged(nameof(WindowText));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(TargetText));
    }

    private void RaiseDaysChanged()
    {
        OnPropertyChanged(nameof(HasAnyDay));
        OnPropertyChanged(nameof(DaysText));
        OnPropertyChanged(nameof(SummaryText));
    }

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
        if (propertyName is null)
        {
            return;
        }

        if (propertyName.Length == 0)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
            return;
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 时间表条目在最终执行计划里的状态。灰色 = 不参与计划；红/橙/绿 = 参与后被完全覆盖/部分覆盖/完全应用。
/// 只用于界面显示，不持久化。
/// </summary>
public enum SchedulePlanStatus
{
    Disabled,
    TargetMissing,
    NoDays,
    InvalidTime,
    FullyCovered,
    PartiallyCovered,
    Applied
}

public static class SchedulePlanStatusInfo
{
    /// <summary>灰色：停用 / 目标已删除 / 未选星期 / 时间无效，不参与计划和覆盖计算。</summary>
    public static bool IsGrey(SchedulePlanStatus status) =>
        status is SchedulePlanStatus.Disabled or SchedulePlanStatus.TargetMissing
            or SchedulePlanStatus.NoDays or SchedulePlanStatus.InvalidTime;

    public static string Text(SchedulePlanStatus status) => status switch
    {
        SchedulePlanStatus.Disabled => "已停用",
        SchedulePlanStatus.TargetMissing => "目标已删除",
        SchedulePlanStatus.NoDays => "未选星期",
        SchedulePlanStatus.InvalidTime => "时间无效",
        SchedulePlanStatus.FullyCovered => "完全被覆盖",
        SchedulePlanStatus.PartiallyCovered => "部分被覆盖",
        _ => "完全应用"
    };

    /// <summary>界面用的颜色键；Grey / Red / Orange / Green。</summary>
    public static string ColorKey(SchedulePlanStatus status) => status switch
    {
        SchedulePlanStatus.Applied => "Green",
        SchedulePlanStatus.PartiallyCovered => "Orange",
        SchedulePlanStatus.FullyCovered => "Red",
        _ => "Grey"
    };
}

/// <summary>
/// “本时段已让出”的持久化键："{entry.Id}|{windowStart:yyyyMMddHHmm}"。
/// 键随 config.json（AppSettings.ScheduleYieldKeys）保存；这里只提供生成/解析/清理，
/// 不依赖存储位置，算法和 UI 都能复用。
/// </summary>
public static class ScheduleYield
{
    /// <summary>窗口开始时间早于“现在 − 8 天”的键会被清理。</summary>
    public const int RetentionDays = 8;

    /// <summary>最多保留的让出键数量。</summary>
    public const int MaxKeys = 200;

    private const string StampFormat = "yyyyMMddHHmm";

    public static string CreateKey(ScheduleEntry entry, DateTime windowStart) =>
        CreateKey(entry.Id, windowStart);

    public static string CreateKey(string? entryId, DateTime windowStart) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{entryId}|{windowStart:yyyyMMddHHmm}");

    public static bool TryParse(string? key, out string entryId, out DateTime windowStart)
    {
        entryId = string.Empty;
        windowStart = default;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        int separator = key.IndexOf('|');
        if (separator <= 0 || separator != key.LastIndexOf('|'))
        {
            return false;
        }

        string id = key[..separator];
        string stamp = key[(separator + 1)..];
        if (id.Length == 0 ||
            stamp.Length != StampFormat.Length ||
            !DateTime.TryParseExact(
                stamp,
                StampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out windowStart))
        {
            windowStart = default;
            return false;
        }

        entryId = id;
        return true;
    }

    /// <summary>
    /// 原地规范化：删掉格式错误/超过 8 天的键、去重、最多保留 200 条（优先保留窗口开始时间最新的）。
    /// 传 now 便于自测；正式启动时用 DateTime.Now。
    /// </summary>
    public static void Normalize(IList<string>? keys, DateTime now)
    {
        if (keys is null)
        {
            return;
        }

        DateTime cutoff = now.AddDays(-RetentionDays);
        var parsed = new List<(string Key, DateTime Start)>(keys.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? key in keys)
        {
            if (!TryParse(key, out _, out DateTime start) || start < cutoff)
            {
                continue;
            }

            if (!seen.Add(key!))
            {
                continue;
            }

            parsed.Add((key!, start));
        }

        if (parsed.Count > MaxKeys)
        {
            var indices = new List<int>(parsed.Count);
            for (int i = 0; i < parsed.Count; i++)
            {
                indices.Add(i);
            }

            indices.Sort((a, b) => parsed[b].Start.CompareTo(parsed[a].Start));
            indices.RemoveRange(MaxKeys, indices.Count - MaxKeys);
            indices.Sort();

            var trimmed = new List<(string Key, DateTime Start)>(MaxKeys);
            foreach (int index in indices)
            {
                trimmed.Add(parsed[index]);
            }

            parsed = trimmed;
        }

        keys.Clear();
        foreach ((string key, _) in parsed)
        {
            keys.Add(key);
        }
    }
}

public static class ScheduleTime
{
    /// <summary>接受 "HH:mm" / "H:mm"，返回 0–23:59 范围内的时间。</summary>
    public static bool TryParse(string? text, out TimeOnly time)
    {
        time = default;
        string trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length is < 4 or > 5)
        {
            return false;
        }

        string[] parts = trimmed.Split(':');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minute) ||
            hour is < 0 or > 23 ||
            minute is < 0 or > 59)
        {
            return false;
        }

        time = new TimeOnly(hour, minute);
        return true;
    }

    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
}

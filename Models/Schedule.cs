using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace CoolerMonitor.Models;

/// <summary>
/// 时间表条目：星期 + 开始/结束时间 + 目标（自动槽位或手动挡位）+ 启用 + 该时段自己的智能开关与配置。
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
    private bool _smartEnabled;
    private SmartControlSettings? _smartConfig;
    private bool _targetMissing;
    private bool _mon = true;
    private bool _tue = true;
    private bool _wed = true;
    private bool _thu = true;
    private bool _fri = true;
    private bool _sat;
    private bool _sun;
    private string _statusText = "—";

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

    /// <summary>该时段是否开智能；旧文件没有这个键时读出来是关。开关本身只由这一位决定。</summary>
    public bool SmartEnabled
    {
        get => _smartEnabled;
        set => Set(ref _smartEnabled, value);
    }

    /// <summary>
    /// 该时段自己的智能配置：首次打开智能时复制一份当时的全局设置，之后两者互不影响。
    /// 没开过智能时为 null；其中的 Enabled 不用，开关看 SmartEnabled。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SmartControlSettings? SmartConfig
    {
        get => _smartConfig;
        set => Set(ref _smartConfig, value);
    }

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
        if (!HasAnyDay)
        {
            _mon = _tue = _wed = _thu = _fri = true;
        }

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
            SmartEnabled = SmartEnabled,
            SmartConfig = SmartConfig?.Clone(),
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

using System.Globalization;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

public sealed record ScheduleOccurrence(ScheduleEntry Entry, DateTime Start, DateTime End)
{
    /// <summary>
    /// 用于判断“同一窗口只应用一次”的稳定键；把目标/结束时间/星期/该时段的智能开关也纳入，
    /// 这样编辑当前生效时段的字段后能立即重新下发，而不是继续沿用旧目标。
    /// </summary>
    public string Key => string.Create(
        CultureInfo.InvariantCulture,
        $"{Entry.Id}|{Start:yyyyMMddHHmm}|{End:yyyyMMddHHmm}|{Entry.Target}|{Entry.DaysText}|{Entry.SmartEnabled}");
}

/// <summary>时间表计算：活动窗口、下一次生效时间。跨午夜窗口按前一天开始计算。</summary>
public static class ScheduleService
{
    /// <summary>返回 now 所处窗口；重叠时选择最近开始的那条。目标已被删除的条目不会执行，跳过。</summary>
    public static ScheduleOccurrence? GetActive(IEnumerable<ScheduleEntry> entries, DateTime now)
    {
        ScheduleOccurrence? best = null;
        foreach (ScheduleEntry entry in entries)
        {
            if (!entry.Enabled || entry.TargetMissing)
            {
                continue;
            }

            if (!entry.TryGetActiveWindow(now, out DateTime start, out DateTime end))
            {
                continue;
            }

            if (best is null || start > best.Start)
            {
                best = new ScheduleOccurrence(entry, start, end);
            }
        }

        return best;
    }

    /// <summary>返回未来 8 天内最近的一次开始；没有可用条目时返回 null。</summary>
    public static ScheduleOccurrence? GetNext(IEnumerable<ScheduleEntry> entries, DateTime now)
    {
        ScheduleOccurrence? best = null;
        foreach (ScheduleEntry entry in entries)
        {
            if (!entry.Enabled || entry.TargetMissing)
            {
                continue;
            }

            DateTime? start = entry.GetNextStart(now);
            if (start is null)
            {
                continue;
            }

            if (!entry.TryGetWindowForStart(start.Value, out DateTime end))
            {
                continue;
            }

            if (best is null || start.Value < best.Start)
            {
                best = new ScheduleOccurrence(entry, start.Value, end);
            }
        }

        return best;
    }

    /// <summary>“明天 08:00”这样的紧凑时间描述。</summary>
    public static string FormatRelative(DateTime target, DateTime now)
    {
        TimeSpan delta = target - now;
        string dayText = (target.Date - now.Date).Days switch
        {
            <= 0 => "今天",
            1 => "明天",
            2 => "后天",
            _ => target.ToString("M月d日", CultureInfo.InvariantCulture)
        };

        string timeText = target.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (delta > TimeSpan.Zero && delta < TimeSpan.FromHours(1))
        {
            return $"{dayText} {timeText}（{Math.Max(1, (int)delta.TotalMinutes)} 分钟后）";
        }

        return $"{dayText} {timeText}";
    }

    public static string FormatRemaining(DateTime end, DateTime now)
    {
        TimeSpan left = end - now;
        if (left <= TimeSpan.Zero)
        {
            return "即将结束";
        }

        return left.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"剩余 {left.Hours} 小时 {left.Minutes} 分")
            : string.Create(CultureInfo.InvariantCulture, $"剩余 {Math.Max(1, (int)left.TotalMinutes)} 分钟");
    }
}

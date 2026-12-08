using System.Globalization;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

public sealed record ScheduleOccurrence(ScheduleEntry Entry, DateTime Start, DateTime End)
{
    /// <summary>
    /// 用于判断“同一窗口只应用一次”的稳定键；把目标/结束时间/星期/该时段的智能三态也纳入，
    /// 这样编辑当前生效时段的字段后能立即重新下发，而不是继续沿用旧目标。
    /// </summary>
    public string Key => string.Create(
        CultureInfo.InvariantCulture,
        $"{Entry.Id}|{Start:yyyyMMddHHmm}|{End:yyyyMMddHHmm}|{Entry.Target}|{Entry.DaysText}|{(int)Entry.SmartMode}");
}

/// <summary>
/// 时间表的时间格式化辅助。活动窗口/下一时段统一由 <see cref="SchedulePlan"/> 计算，
/// 这里的旧 GetActive/GetNext 已删除，避免两套算法不一致。
/// </summary>
public static class ScheduleService
{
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

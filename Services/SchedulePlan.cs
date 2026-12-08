using System.Globalization;
using System.Text;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

/// <summary>周内的一个原始区间：绝对起始分钟（周一 00:00 起算）+ 长度（分钟）。</summary>
internal readonly record struct SchedulePlanSegment(int Start, int Length);

/// <summary>
/// 最终执行计划里的“星期位掩码”：bit0 = 周一 … bit6 = 周日。
/// 计划分组、重复检测和界面文案共用。
/// </summary>
public static class ScheduleDayMasks
{
    public const int All = 0x7F;
    public const int Weekdays = 0x1F;
    public const int Weekend = 0x60;

    public static int FromEntry(ScheduleEntry entry)
    {
        int mask = 0;
        if (entry.Mon) mask |= 1 << 0;
        if (entry.Tue) mask |= 1 << 1;
        if (entry.Wed) mask |= 1 << 2;
        if (entry.Thu) mask |= 1 << 3;
        if (entry.Fri) mask |= 1 << 4;
        if (entry.Sat) mask |= 1 << 5;
        if (entry.Sun) mask |= 1 << 6;
        return mask;
    }

    public static string Describe(int mask)
    {
        mask &= All;
        return mask switch
        {
            0 => "未选择",
            All => "每天",
            Weekdays => "工作日",
            Weekend => "周末",
            _ => JoinDays(mask)
        };
    }

    private static string JoinDays(int mask)
    {
        var parts = new List<string>(7);
        for (int day = 0; day < SchedulePlan.DaysPerWeek; day++)
        {
            if ((mask & (1 << day)) != 0)
            {
                parts.Add(SchedulePlan.WeekdayName(day));
            }
        }

        return string.Join("、", parts);
    }
}

/// <summary>
/// 最终执行计划里的一条连续区间。StartMinute/LengthMinutes 是周内绝对分钟（周一 00:00 = 0），
/// LengthMinutes 可能跨过周日 24:00 回到周一（跨周）。
/// </summary>
public sealed class SchedulePlanRun
{
    internal SchedulePlanRun(ScheduleEntry entry, int entryIndex, int startMinute, int lengthMinutes)
    {
        Entry = entry;
        EntryIndex = entryIndex;
        StartMinute = startMinute;
        LengthMinutes = lengthMinutes;
    }

    public ScheduleEntry Entry { get; }

    public int EntryIndex { get; }

    /// <summary>周内绝对起始分钟，0–10079。</summary>
    public int StartMinute { get; }

    public int LengthMinutes { get; }

    /// <summary>绝对结束分钟；跨周时会大于 10080。</summary>
    public int EndMinuteAbs => StartMinute + LengthMinutes;

    /// <summary>起始日偏移：0 = 周一 … 6 = 周日。</summary>
    public int StartDayOffset => StartMinute / SchedulePlan.MinutesPerDay;

    public int StartMinuteOfDay => StartMinute % SchedulePlan.MinutesPerDay;

    public int EndDayOffset => EndMinuteAbs / SchedulePlan.MinutesPerDay;

    public int EndMinuteOfDay => EndMinuteAbs % SchedulePlan.MinutesPerDay;

    public DayOfWeek StartDayOfWeek => SchedulePlan.DayFromOffset(StartDayOffset);

    public bool CrossesMidnight => EndDayOffset > StartDayOffset;

    /// <summary>“08:00 – 18:00”或“22:00 → 次日 06:00”（周日跨周写成“→ 周一 06:00”）。</summary>
    public string WindowText => SchedulePlan.FormatWindow(StartMinuteOfDay, LengthMinutes, StartDayOffset);

    /// <summary>“周一 08:00 – 18:00”这样的单条描述。</summary>
    public string DisplayText =>
        $"{SchedulePlan.WeekdayName(StartDayOffset)} {WindowText}";
}

/// <summary>
/// 按“相同星期组合 + 相同时刻 + 相同长度”归并后的显示分组，例如
/// “工作日 08:00 – 18:00 → 槽位 1（智能开）”。界面直接绑定这组不可变数据。
/// </summary>
public sealed class SchedulePlanGroup
{
    internal SchedulePlanGroup(
        ScheduleEntry entry,
        int startMinuteOfDay,
        int lengthMinutes,
        int dayMask,
        IReadOnlyList<SchedulePlanRun> runs)
    {
        Entry = entry;
        StartMinuteOfDay = startMinuteOfDay;
        LengthMinutes = lengthMinutes;
        DayMask = dayMask & ScheduleDayMasks.All;
        Runs = runs;
    }

    public ScheduleEntry Entry { get; }

    public int StartMinuteOfDay { get; }

    public int LengthMinutes { get; }

    /// <summary>组内实际生效的星期组合（bit0 = 周一）。</summary>
    public int DayMask { get; }

    public IReadOnlyList<SchedulePlanRun> Runs { get; }

    public string DaysText => ScheduleDayMasks.Describe(DayMask);

    public string WindowText =>
        SchedulePlan.FormatGroupWindow(StartMinuteOfDay, LengthMinutes, DayMask);

    public string TargetKey => Entry.Target;

    /// <summary>该时段的智能三态（继承/强制开/强制关）；有效开关还要看全局 Smart.Enabled。</summary>
    public ScheduleSmartMode SmartMode => Entry.SmartMode;

    public string SmartModeText => ScheduleSmartInfo.DisplayName(Entry.SmartMode);

    /// <summary>不带槽位/挡位名称的通用目标描述（界面可再用 CurveLibrary 换成带名称的版本）。</summary>
    public string TargetText => ScheduleTarget.Describe(Entry.Target, null);

    /// <summary>“工作日 08:00 – 18:00 → 槽位 1（智能强制开）”。</summary>
    public string SummaryText =>
        $"{DaysText} {WindowText} → {TargetText}{ScheduleSmartInfo.PlanSuffix(Entry.SmartMode)}";
}

/// <summary>单条时间表条目在计划里的统计。</summary>
public sealed class SchedulePlanEntryStats
{
    internal SchedulePlanEntryStats(
        ScheduleEntry entry,
        int index,
        int totalMinutes,
        int coveredMinutes,
        int assignedMinutes,
        SchedulePlanStatus status)
    {
        Entry = entry;
        Index = index;
        TotalMinutes = totalMinutes;
        CoveredMinutes = coveredMinutes;
        AssignedMinutes = assignedMinutes;
        Status = status;
    }

    public ScheduleEntry Entry { get; }

    /// <summary>在输入列表里的下标（也是 Owner 数组里的值）。</summary>
    public int Index { get; }

    /// <summary>该条目自己所有区间覆盖的分钟数（跨午夜已拆段、按周内分钟去重）。</summary>
    public int TotalMinutes { get; }

    /// <summary>总分钟里被更高优先级条目拿走的分钟数。</summary>
    public int CoveredMinutes { get; }

    /// <summary>总分钟里最终分配给该条目的分钟数。</summary>
    public int AssignedMinutes { get; }

    public SchedulePlanStatus Status { get; }

    /// <summary>参与计划（非灰点）。</summary>
    public bool Participating => !SchedulePlanStatusInfo.IsGrey(Status);

    /// <summary>被应用比例，0–1；灰点或无窗口时为 0。</summary>
    public double AppliedRatio =>
        TotalMinutes <= 0 ? 0 : (double)AssignedMinutes / TotalMinutes;
}

public enum SchedulePlanConflictKind
{
    /// <summary>完全重复：星期组合和开始/结束时间都相同。</summary>
    Duplicate,

    /// <summary>覆盖冲突：低优先级条目的部分或全部分钟被更高优先级拿走。</summary>
    Overlap
}

public sealed record SchedulePlanConflict(
    SchedulePlanConflictKind Kind,
    IReadOnlyList<string> EntryIds,
    string Text);

/// <summary>
/// 一周 10080 分钟的计划结果（不可变快照）。同一时刻只有 owner 数组里的一个条目生效；
/// 让出（yield）是运行时附加信息，不参与 Build，只在 GetActive/GetNext 时传入。
/// </summary>
public sealed class SchedulePlanResult
{
    private readonly IReadOnlyList<ScheduleEntry> _entries;
    private readonly IReadOnlyList<SchedulePlanSegment>[] _segments;
    private readonly int[] _owner;
    private readonly Dictionary<string, SchedulePlanEntryStats> _statsById;

    internal SchedulePlanResult(
        IReadOnlyList<ScheduleEntry> entries,
        IReadOnlyList<SchedulePlanSegment>[] segments,
        int[] owner,
        IReadOnlyList<SchedulePlanEntryStats> stats,
        IReadOnlyList<SchedulePlanRun> runs,
        IReadOnlyList<SchedulePlanGroup> groups,
        IReadOnlyList<SchedulePlanConflict> conflicts,
        bool masterEnabled,
        string signature)
    {
        _entries = entries;
        _segments = segments;
        _owner = owner;
        Entries = stats;
        Runs = runs;
        Groups = groups;
        Conflicts = conflicts;
        MasterEnabled = masterEnabled;
        Signature = signature;

        _statsById = new Dictionary<string, SchedulePlanEntryStats>(StringComparer.OrdinalIgnoreCase);
        foreach (SchedulePlanEntryStats stat in stats)
        {
            if (!string.IsNullOrEmpty(stat.Entry.Id))
            {
                _statsById[stat.Entry.Id] = stat;
            }
        }

        ParticipatingCount = stats.Count(s => s.Participating);
        FullyCoveredCount = stats.Count(s => s.Status == SchedulePlanStatus.FullyCovered);
        PartiallyCoveredCount = stats.Count(s => s.Status == SchedulePlanStatus.PartiallyCovered);
        ConflictSummary = BuildConflictSummary(stats, conflicts);
    }

    /// <summary>总开关：false 时计划仍可预览，但 GetActive/GetNext 返回 null。</summary>
    public bool MasterEnabled { get; }

    /// <summary>
    /// 长度 10080 的周内 owner 数组：值 = 条目在输入列表里的下标，-1 = 没有条目。
    /// 只读使用；不要在外部改动。
    /// </summary>
    public int[] Owner => _owner;

    /// <summary>与输入列表一一对应（包含灰点条目），下标同 Owner 数组的值。</summary>
    public IReadOnlyList<SchedulePlanEntryStats> Entries { get; }

    /// <summary>被实际分配的连续区间（已合并；跨周区间会合并成一条）。</summary>
    public IReadOnlyList<SchedulePlanRun> Runs { get; }

    /// <summary>按“相同星期组合 + 相同时刻”分组后的显示数据。</summary>
    public IReadOnlyList<SchedulePlanGroup> Groups { get; }

    public IReadOnlyList<SchedulePlanConflict> Conflicts { get; }

    public int ParticipatingCount { get; }

    public int FullyCoveredCount { get; }

    public int PartiallyCoveredCount { get; }

    /// <summary>“冲突：1 条被完全覆盖、2 条部分被覆盖”或“无冲突”。</summary>
    public string ConflictSummary { get; }

    public string Signature { get; }

    public SchedulePlanEntryStats? GetStats(string? entryId)
    {
        if (string.IsNullOrEmpty(entryId))
        {
            return null;
        }

        return _statsById.TryGetValue(entryId, out SchedulePlanEntryStats? stat) ? stat : null;
    }

    /// <summary>now 的周内 owner（忽略让出和总开关；总开关关闭时仍返回，便于界面显示“当前时段”）。</summary>
    public ScheduleEntry? GetOwnerAt(DateTime now)
    {
        int index = _owner[SchedulePlan.ToWeekMinute(now)];
        return index < 0 ? null : _entries[index];
    }

    /// <summary>
    /// 当前接管的时段：最终计划此刻的 owner（不是“最近开始”，也不 fall through 到被覆盖的条目）。
    /// 返回的 Start/End 用该条目自己的原始窗口（跨午夜时 Start 可能在前一天）。
    /// 注意：这里和 <see cref="GetCoveringOccurrences"/> 的 End 是原始窗口结束；
    /// <see cref="GetNext"/> 的 End 是覆盖后的生效段结束，两者不可互换。
    /// owner 已让出时返回 null（本窗口整段不接管）；总开关关闭时返回 null。
    /// </summary>
    public ScheduleOccurrence? GetActive(DateTime now, ISet<string>? yieldedKeys = null)
    {
        if (!MasterEnabled)
        {
            return null;
        }

        return FindActive(now, yieldedKeys);
    }

    /// <summary>忽略总开关和让出的“当前时段”，用于“当前但不执行”的琥珀色高亮。</summary>
    public ScheduleOccurrence? GetRawActive(DateTime now) => FindActive(now, null);

    /// <summary>
    /// 未来 horizon（默认 8 天）内最早“‘最终计划’切换到某条目”的时刻：
    /// 从合并后的计划区间（Runs）取起点，而不是各条目的原始窗口起点——部分被更高优先级
    /// 覆盖的条目只有等覆盖结束后才真正生效，它的原始窗口起点可能早于 now。
    /// 被完全覆盖的条目不拥有任何分钟，不会出现在 Runs 里；被让出的窗口按
    /// “条目 Id + 原始窗口开始”整体跳过（同一窗口只让出一次，下一窗口照常）。
    /// 返回的 Start 是真实接管时刻（run 起点），End 是覆盖后的生效段结束
    /// （candidate + 该 run 的长度），不是条目原始窗口的结束。
    /// 总开关关闭时返回 null。
    /// </summary>
    public ScheduleOccurrence? GetNext(
        DateTime now,
        TimeSpan? horizon = null,
        ISet<string>? yieldedKeys = null)
    {
        if (!MasterEnabled)
        {
            return null;
        }

        return FindNext(now, horizon ?? DefaultHorizon, yieldedKeys);
    }

    /// <summary>忽略总开关的“下一条生效”，供总开关关闭时的页面摘要按最终计划显示。</summary>
    public ScheduleOccurrence? GetRawNext(DateTime now, TimeSpan? horizon = null) =>
        FindNext(now, horizon ?? DefaultHorizon, null);

    private static readonly TimeSpan DefaultHorizon = TimeSpan.FromDays(8);

    private ScheduleOccurrence? FindNext(DateTime now, TimeSpan horizon, ISet<string>? yieldedKeys)
    {
        if (horizon <= TimeSpan.Zero)
        {
            return null;
        }

        // 分钟粒度：now 落在某一分钟中间时，该分钟的区间起点算“已经过去”。
        DateTime anchor = SchedulePlan.TruncateToMinute(now);
        int anchorMinute = SchedulePlan.ToWeekMinute(anchor);
        DateTime limit = anchor + horizon;
        ScheduleOccurrence? best = null;

        foreach (SchedulePlanRun run in Runs)
        {
            int delta = run.StartMinute - anchorMinute;
            if (delta <= 0)
            {
                delta += SchedulePlan.WeekMinutes;
            }

            DateTime candidate = anchor.AddMinutes(delta);

            // 8 天窗口最多跨两个七天的重复周期；同一窗口被让出后检查下一周的同一起点。
            for (int repeat = 0; repeat < 2 && candidate <= limit; repeat++)
            {
                ScheduleEntry entry = run.Entry;
                if (!entry.TryGetActiveWindow(candidate, out DateTime windowStart, out _))
                {
                    break;
                }

                if (yieldedKeys is { Count: > 0 } &&
                    yieldedKeys.Contains(ScheduleYield.CreateKey(entry, windowStart)))
                {
                    candidate = candidate.AddMinutes(SchedulePlan.WeekMinutes);
                    continue;
                }

                if (best is null || candidate < best.Start)
                {
                    // End 用覆盖后的生效段结束（该 run 的长度），不是条目原始窗口结束；
                    // 界面因此显示“12:00–13:00”而不是“11:00–13:00”。
                    best = new ScheduleOccurrence(entry, candidate, candidate.AddMinutes(run.LengthMinutes));
                }

                break;
            }
        }

        return best;
    }

    /// <summary>
    /// 此刻原始窗口覆盖 now 的所有参与条目（按优先级从高到低，忽略总开关和让出）。
    /// 只用于显示和自测；运行时接管（GetActive）和让出都只认 owner。
    /// </summary>
    public IReadOnlyList<ScheduleOccurrence> GetCoveringOccurrences(DateTime now)
    {
        int weekMinute = SchedulePlan.ToWeekMinute(now);
        var covering = new List<ScheduleOccurrence>();

        for (int i = 0; i < _entries.Count; i++)
        {
            if (SchedulePlanStatusInfo.IsGrey(Entries[i].Status) || !Covers(i, weekMinute))
            {
                continue;
            }

            ScheduleEntry entry = _entries[i];
            if (entry.TryGetActiveWindow(now, out DateTime start, out DateTime end))
            {
                covering.Add(new ScheduleOccurrence(entry, start, end));
            }
        }

        return covering;
    }

    private ScheduleOccurrence? FindActive(DateTime now, ISet<string>? yieldedKeys)
    {
        // 只认最终计划此刻的 owner：被更高优先级覆盖的条目虽然原始窗口也覆盖 now，
        // 但它并没有在执行。owner 让出时本窗口整段不接管，不能 fall through 到其它原始覆盖条目
        // （否则 10 秒评估会向被覆盖的条目发 #SCHED，让“本时段不再接管”失效）。
        if (GetOwnerAt(now) is not { } owner ||
            !owner.TryGetActiveWindow(now, out DateTime windowStart, out DateTime windowEnd))
        {
            return null;
        }

        return IsYielded(owner, windowStart, yieldedKeys)
            ? null
            : new ScheduleOccurrence(owner, windowStart, windowEnd);
    }

    private static bool IsYielded(
        ScheduleEntry entry,
        DateTime windowStart,
        ISet<string>? yieldedKeys) =>
        yieldedKeys is { Count: > 0 } &&
        yieldedKeys.Contains(ScheduleYield.CreateKey(entry, windowStart));

    private bool Covers(int index, int weekMinute)
    {
        IReadOnlyList<SchedulePlanSegment> segments = _segments[index];
        for (int i = 0; i < segments.Count; i++)
        {
            int delta = weekMinute - segments[i].Start;
            if (delta < 0)
            {
                delta += SchedulePlan.WeekMinutes;
            }

            if (delta < segments[i].Length)
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildConflictSummary(
        IReadOnlyList<SchedulePlanEntryStats> stats,
        IReadOnlyList<SchedulePlanConflict> conflicts)
    {
        if (!stats.Any(s => s.Participating))
        {
            return "没有参与计划的时间段";
        }

        int fully = stats.Count(s => s.Status == SchedulePlanStatus.FullyCovered);
        int partial = stats.Count(s => s.Status == SchedulePlanStatus.PartiallyCovered);
        int duplicateGroups = conflicts.Count(c => c.Kind == SchedulePlanConflictKind.Duplicate);

        var parts = new List<string>(3);
        if (fully > 0) parts.Add($"{fully} 条被完全覆盖");
        if (partial > 0) parts.Add($"{partial} 条部分被覆盖");
        if (duplicateGroups > 0) parts.Add($"{duplicateGroups} 组完全重复");

        return parts.Count == 0 ? "无冲突" : "冲突：" + string.Join("、", parts);
    }
}

/// <summary>
/// 时间表计划引擎（纯算法，无 UI/串口依赖）：
/// 以一周 10080 分钟为周期，按列表顺序（上 = 高优先级）分配每个分钟，
/// 输出 owner 数组、每条统计（总/被覆盖/实际分配 → 绿橙红灰）、合并后的连续区间、按星期组合分组的显示数据。
/// </summary>
public static class SchedulePlan
{
    public const int MinutesPerDay = 24 * 60;
    public const int DaysPerWeek = 7;
    public const int WeekMinutes = MinutesPerDay * DaysPerWeek; // 10080

    private static readonly object CacheLock = new();
    private static SchedulePlanResult? _cache;
    private static ScheduleEntry[]? _cacheEntries;

    /// <summary>
    /// 计算计划。entries 的列表顺序就是优先级（第一个最高）。
    /// masterEnabled 只影响结果里的 GetActive/GetNext，不影响 Build 预览。
    /// </summary>
    public static SchedulePlanResult Build(IReadOnlyList<ScheduleEntry> entries, bool masterEnabled)
    {
        // 结果持有自己的快照：调用方之后增删/重排 ObservableCollection 也不会让
        // GetActive/GetOwnerAt/GetNext 越界或取错条目。
        ScheduleEntry[] snapshot = CopyReferences(entries);
        string signature = BuildSignature(snapshot, masterEnabled);
        lock (CacheLock)
        {
            if (_cache is not null &&
                string.Equals(_cache.Signature, signature, StringComparison.Ordinal) &&
                SameEntryReferences(_cacheEntries, snapshot))
            {
                return _cache;
            }
        }

        SchedulePlanResult result = BuildCore(snapshot, masterEnabled, signature);
        lock (CacheLock)
        {
            _cache = result;
            _cacheEntries = snapshot;
        }

        return result;
    }

    private static bool SameEntryReferences(ScheduleEntry[]? cached, IReadOnlyList<ScheduleEntry> entries)
    {
        if (cached is null || cached.Length != entries.Count)
        {
            return false;
        }

        for (int i = 0; i < cached.Length; i++)
        {
            if (!ReferenceEquals(cached[i], entries[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static ScheduleEntry[] CopyReferences(IReadOnlyList<ScheduleEntry> entries)
    {
        var copy = new ScheduleEntry[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            copy[i] = entries[i];
        }

        return copy;
    }

    private static string BuildSignature(IReadOnlyList<ScheduleEntry> entries, bool masterEnabled)
    {
        var sb = new StringBuilder(entries.Count * 72 + 8);
        sb.Append(masterEnabled ? '1' : '0');
        foreach (ScheduleEntry entry in entries)
        {
            sb.Append('|')
              .Append(entry.Id)
              .Append(';')
              .Append(entry.Enabled ? '1' : '0')
              .Append(entry.TargetMissing ? '1' : '0')
              .Append(ScheduleDayMasks.FromEntry(entry).ToString("X2", CultureInfo.InvariantCulture))
              .Append(',')
              .Append(entry.StartText)
              .Append(',')
              .Append(entry.EndText)
              .Append(',')
              .Append(entry.Target)
              .Append((int)entry.SmartMode);
        }

        return sb.ToString();
    }

    private static SchedulePlanResult BuildCore(
        IReadOnlyList<ScheduleEntry> entries,
        bool masterEnabled,
        string signature)
    {
        int count = entries.Count;
        var owner = new int[WeekMinutes];
        Array.Fill(owner, -1);

        var stats = new SchedulePlanEntryStats[count];
        var segments = new List<SchedulePlanSegment>[count];
        var mine = new byte[WeekMinutes];

        for (int i = 0; i < count; i++)
        {
            ScheduleEntry entry = entries[i];
            // 分开解析，保证 start/end 在 participating 分支里一定已赋值（&& 短路会让编译器无法证明）。
            bool startOk = ScheduleTime.TryParse(entry.StartText, out TimeOnly start);
            bool endOk = ScheduleTime.TryParse(entry.EndText, out TimeOnly end);
            bool timesOk = startOk && endOk && start != end;

            bool participating = entry.Enabled && !entry.TargetMissing && entry.HasAnyDay && timesOk;

            SchedulePlanStatus status;
            if (!entry.Enabled)
            {
                status = SchedulePlanStatus.Disabled;
            }
            else if (entry.TargetMissing)
            {
                status = SchedulePlanStatus.TargetMissing;
            }
            else if (!entry.HasAnyDay)
            {
                status = SchedulePlanStatus.NoDays;
            }
            else if (!timesOk)
            {
                status = SchedulePlanStatus.InvalidTime;
            }
            else
            {
                status = SchedulePlanStatus.PartiallyCovered; // 下面按统计结果覆盖
            }

            var entrySegments = new List<SchedulePlanSegment>(DaysPerWeek);
            int total = 0;
            int covered = 0;
            int assigned = 0;

            if (participating)
            {
                Array.Clear(mine);
                int startMinute = start.Hour * 60 + start.Minute;
                int endMinute = end.Hour * 60 + end.Minute;
                // 跨午夜：end <= start 时长度 = 当天 start→24:00 + 次日 00:00→end
                int length = endMinute > startMinute
                    ? endMinute - startMinute
                    : MinutesPerDay - startMinute + endMinute;

                for (int day = 0; day < DaysPerWeek; day++)
                {
                    if (!entry.IsDayEnabled(DayFromOffset(day)))
                    {
                        continue;
                    }

                    int absoluteStart = day * MinutesPerDay + startMinute;
                    entrySegments.Add(new SchedulePlanSegment(absoluteStart, length));

                    for (int offset = 0; offset < length; offset++)
                    {
                        int index = absoluteStart + offset;
                        if (index >= WeekMinutes)
                        {
                            index -= WeekMinutes; // 跨周：周日 24:00 之后回到周一
                        }

                        if (mine[index] != 0)
                        {
                            continue; // 同一星期组合内理论上不会自重叠，稳妥去重
                        }

                        mine[index] = 1;
                        total++;
                        if (owner[index] < 0)
                        {
                            owner[index] = i;
                            assigned++;
                        }
                        else
                        {
                            covered++;
                        }
                    }
                }

                // assigned + covered == total；上面的覆盖统计就是“被更高优先级覆盖”的分钟数
                status = assigned == 0
                    ? SchedulePlanStatus.FullyCovered
                    : assigned >= total
                        ? SchedulePlanStatus.Applied
                        : SchedulePlanStatus.PartiallyCovered;
            }

            segments[i] = entrySegments;
            stats[i] = new SchedulePlanEntryStats(entry, i, total, covered, assigned, status);

            // 状态点由计划刷新统一写入；不持久化，但会触发属性通知让界面立即更新
            entry.PlanStatus = status;
        }

        List<SchedulePlanRun> runs = BuildRuns(entries, owner);
        List<SchedulePlanGroup> groups = BuildGroups(entries, runs);
        List<SchedulePlanConflict> conflicts = BuildConflicts(entries, stats);

        return new SchedulePlanResult(
            entries,
            segments,
            owner,
            stats,
            runs,
            groups,
            conflicts,
            masterEnabled,
            signature);
    }

    private static List<SchedulePlanRun> BuildRuns(IReadOnlyList<ScheduleEntry> entries, int[] owner)
    {
        var runs = new List<SchedulePlanRun>();
        int cursor = 0;
        while (cursor < WeekMinutes)
        {
            int ownerIndex = owner[cursor];
            if (ownerIndex < 0)
            {
                cursor++;
                continue;
            }

            int start = cursor;
            while (cursor < WeekMinutes && owner[cursor] == ownerIndex)
            {
                cursor++;
            }

            runs.Add(new SchedulePlanRun(entries[ownerIndex], ownerIndex, start, cursor - start));
        }

        if (runs.Count > 1 &&
            runs[0].StartMinute == 0 &&
            runs[^1].EndMinuteAbs == WeekMinutes &&
            runs[^1].EntryIndex == runs[0].EntryIndex)
        {
            // 周日 22:00 → 周一 06:00 这种跨周区间在 owner 数组里被切成两段，合并回一条
            SchedulePlanRun first = runs[0];
            SchedulePlanRun last = runs[^1];
            runs.RemoveAt(runs.Count - 1);
            runs.RemoveAt(0);
            runs.Insert(0, new SchedulePlanRun(
                last.Entry,
                last.EntryIndex,
                last.StartMinute,
                last.LengthMinutes + first.LengthMinutes));
            runs.Sort((a, b) => a.StartMinute.CompareTo(b.StartMinute));
        }

        return runs;
    }

    private static List<SchedulePlanGroup> BuildGroups(
        IReadOnlyList<ScheduleEntry> entries,
        List<SchedulePlanRun> runs)
    {
        var buckets = new Dictionary<(int EntryIndex, int StartMinuteOfDay, int Length), List<SchedulePlanRun>>();
        var order = new List<(int EntryIndex, int StartMinuteOfDay, int Length)>(runs.Count);
        foreach (SchedulePlanRun run in runs)
        {
            var key = (run.EntryIndex, run.StartMinuteOfDay, run.LengthMinutes);
            if (!buckets.TryGetValue(key, out List<SchedulePlanRun>? bucket))
            {
                bucket = [];
                buckets[key] = bucket;
                order.Add(key);
            }

            bucket.Add(run);
        }

        var groups = new List<SchedulePlanGroup>(buckets.Count);
        foreach (var key in order)
        {
            int entryIndex = key.EntryIndex;
            int startMinuteOfDay = key.StartMinuteOfDay;
            int length = key.Length;
            List<SchedulePlanRun> bucket = buckets[key];
            bucket.Sort((a, b) => a.StartMinute.CompareTo(b.StartMinute));
            int dayMask = 0;
            foreach (SchedulePlanRun run in bucket)
            {
                dayMask |= 1 << run.StartDayOffset;
            }

            groups.Add(new SchedulePlanGroup(
                entries[entryIndex],
                startMinuteOfDay,
                length,
                dayMask,
                bucket));
        }

        groups.Sort((a, b) =>
        {
            int compare = a.StartMinuteOfDay.CompareTo(b.StartMinuteOfDay);
            if (compare != 0)
            {
                return compare;
            }

            compare = a.LengthMinutes.CompareTo(b.LengthMinutes);
            if (compare != 0)
            {
                return compare;
            }

            // 同一时刻的不同条目按输入优先级排，刷新时顺序稳定不抖动。
            return a.Runs[0].EntryIndex.CompareTo(b.Runs[0].EntryIndex);
        });
        return groups;
    }

    private static List<SchedulePlanConflict> BuildConflicts(
        IReadOnlyList<ScheduleEntry> entries,
        IReadOnlyList<SchedulePlanEntryStats> stats)
    {
        var conflicts = new List<SchedulePlanConflict>();

        // 覆盖冲突：每条红/橙条目给出被覆盖的分钟数，界面上做“冲突汇总”
        for (int i = 0; i < stats.Count; i++)
        {
            SchedulePlanEntryStats stat = stats[i];
            if (stat.CoveredMinutes <= 0)
            {
                continue;
            }

            conflicts.Add(new SchedulePlanConflict(
                SchedulePlanConflictKind.Overlap,
                [entries[i].Id],
                stat.Status == SchedulePlanStatus.FullyCovered
                    ? $"{entries[i].DaysText} {entries[i].WindowText} 被更高优先级完全覆盖"
                    : $"{entries[i].DaysText} {entries[i].WindowText} 被更高优先级覆盖 {stat.CoveredMinutes} 分钟"));
        }

        // 完全重复：星期组合 + 开始/结束都相同（不拦截，只提示）
        var duplicates = new Dictionary<string, List<ScheduleEntry>>(StringComparer.Ordinal);
        var duplicateOrder = new List<string>();
        foreach (SchedulePlanEntryStats stat in stats)
        {
            if (!stat.Participating)
            {
                continue;
            }

            ScheduleEntry entry = stat.Entry;
            if (!ScheduleTime.TryParse(entry.StartText, out TimeOnly start) ||
                !ScheduleTime.TryParse(entry.EndText, out TimeOnly end))
            {
                continue;
            }

            string key = string.Create(
                CultureInfo.InvariantCulture,
                $"{ScheduleDayMasks.FromEntry(entry):X2}|{start.Hour * 60 + start.Minute:0000}|{end.Hour * 60 + end.Minute:0000}");
            if (!duplicates.TryGetValue(key, out List<ScheduleEntry>? bucket))
            {
                bucket = [];
                duplicates[key] = bucket;
                duplicateOrder.Add(key);
            }

            bucket.Add(entry);
        }

        foreach (string key in duplicateOrder)
        {
            List<ScheduleEntry> bucket = duplicates[key];
            if (bucket.Count < 2)
            {
                continue;
            }

            var ids = new List<string>(bucket.Count);
            foreach (ScheduleEntry entry in bucket)
            {
                ids.Add(entry.Id);
            }

            conflicts.Add(new SchedulePlanConflict(
                SchedulePlanConflictKind.Duplicate,
                ids,
                $"{bucket.Count} 条时间段完全相同（{bucket[0].DaysText} {bucket[0].WindowText}）"));
        }

        return conflicts;
    }

    /// <summary>DateTime → 周内绝对分钟（周一 00:00 = 0，周日 23:59 = 10079）。</summary>
    public static int ToWeekMinute(DateTime time)
    {
        int day = ((int)time.DayOfWeek + 6) % DaysPerWeek;
        return day * MinutesPerDay + time.Hour * 60 + time.Minute;
    }

    /// <summary>0 = 周一 … 6 = 周日；7 会回到周一（用于跨周结束日）。</summary>
    public static DayOfWeek DayFromOffset(int offset)
    {
        int normalized = offset % DaysPerWeek;
        if (normalized < 0)
        {
            normalized += DaysPerWeek;
        }

        return (DayOfWeek)((normalized + 1) % DaysPerWeek);
    }

    public static string WeekdayName(int dayOffset)
    {
        string[] names = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];
        int normalized = dayOffset % DaysPerWeek;
        if (normalized < 0)
        {
            normalized += DaysPerWeek;
        }

        return names[normalized];
    }

    public static DateTime TruncateToMinute(DateTime time) =>
        new(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0, time.Kind);

    /// <summary>周内时刻文本；跨午夜按“次日/周一”标注，startDayOffset 为 -1 表示组内有多个起始星期。</summary>
    public static string FormatWindow(int startMinuteOfDay, int lengthMinutes, int startDayOffset)
    {
        int endAbsolute = startMinuteOfDay + lengthMinutes;
        int endDayOffset = endAbsolute / MinutesPerDay;
        int endMinuteOfDay = endAbsolute % MinutesPerDay;

        if (endDayOffset == 0)
        {
            return $"{Clock(startMinuteOfDay)} – {Clock(endMinuteOfDay)}";
        }

        string marker;
        if (startDayOffset < 0)
        {
            marker = "次日";
        }
        else if (startDayOffset == DaysPerWeek - 1 && endDayOffset == 1)
        {
            marker = WeekdayName(DaysPerWeek); // 周日跨周写成“周一”
        }
        else if (endDayOffset == 1)
        {
            marker = "次日";
        }
        else
        {
            marker = WeekdayName(startDayOffset + endDayOffset);
        }

        return $"{Clock(startMinuteOfDay)} → {marker} {Clock(endMinuteOfDay)}";
    }

    public static string FormatGroupWindow(int startMinuteOfDay, int lengthMinutes, int dayMask)
    {
        int singleDay = dayMask switch
        {
            1 => 0,
            2 => 1,
            4 => 2,
            8 => 3,
            16 => 4,
            32 => 5,
            64 => 6,
            _ => -1
        };

        return FormatWindow(startMinuteOfDay, lengthMinutes, singleDay);
    }

    public static string Clock(int minuteOfDay)
    {
        int clamped = ((minuteOfDay % MinutesPerDay) + MinutesPerDay) % MinutesPerDay;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{clamped / 60:00}:{clamped % 60:00}");
    }
}

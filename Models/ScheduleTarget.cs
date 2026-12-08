using System.Globalization;

namespace CoolerMonitor.Models;

public enum ScheduleTargetKind
{
    Slot,
    Gear
}

/// <summary>时间表行目标下拉项的键值与显示文本。</summary>
public sealed record ScheduleTargetOption(string Key, string Display);

/// <summary>时间表目标键：S1–S8 = 自动槽位，G1–G8 = 手动挡位。</summary>
public static class ScheduleTarget
{
    public static string SlotKey(int number) =>
        "S" + Math.Clamp(number, 1, NameRules.MaxSlots).ToString(CultureInfo.InvariantCulture);

    public static string GearKey(int number) =>
        "G" + Math.Clamp(number, 1, NameRules.MaxGears).ToString(CultureInfo.InvariantCulture);

    public static bool TryParse(string? key, out ScheduleTargetKind kind, out int number)
    {
        kind = ScheduleTargetKind.Slot;
        number = 0;

        string trimmed = key?.Trim().ToUpperInvariant() ?? string.Empty;
        if (trimmed.Length < 2 || (trimmed[0] != 'S' && trimmed[0] != 'G'))
        {
            return false;
        }

        if (!int.TryParse(trimmed[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return false;
        }

        kind = trimmed[0] == 'G' ? ScheduleTargetKind.Gear : ScheduleTargetKind.Slot;
        int max = kind == ScheduleTargetKind.Slot ? NameRules.MaxSlots : NameRules.MaxGears;
        return number >= 1 && number <= max;
    }

    public static string NormalizeKey(string? key) =>
        TryParse(key, out ScheduleTargetKind kind, out int number)
            ? (kind == ScheduleTargetKind.Slot ? SlotKey(number) : GearKey(number))
            : SlotKey(1);

    /// <summary>用于界面提示；library 为空时给出不带名称的通用描述。</summary>
    public static string Describe(string? key, CurveLibrary? library)
    {
        if (!TryParse(key, out ScheduleTargetKind kind, out int number))
        {
            return "目标无效";
        }

        if (kind == ScheduleTargetKind.Slot)
        {
            if (library is null)
            {
                return $"SLOT {number}";
            }

            if (number <= library.Slots.Count)
            {
                SlotAssignment slot = library.Slots[number - 1];
                CurveProfile? profile = library.GetProfile(slot.ProfileId);
                // 槽位名和曲线名相同时只显示一次，避免“QUIET（QUIET）”
                return profile is null || string.Equals(profile.Name, slot.Name, StringComparison.Ordinal)
                    ? $"SLOT {number} · {slot.Name}"
                    : $"SLOT {number} · {slot.Name}（{profile.Name}）";
            }

            return $"SLOT {number}（不存在）";
        }

        if (library is null)
        {
            return $"GEAR {number}";
        }

        GearProfile? gear = library.Gears.FirstOrDefault(g => g.No == number);
        return gear is null
            ? $"GEAR {number}（不存在）"
            : $"GEAR {number} · {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM）";
    }
}

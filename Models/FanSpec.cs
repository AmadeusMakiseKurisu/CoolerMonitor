namespace CoolerMonitor.Models;

/// <summary>
/// 风扇规格与转速估算。
/// BFB1012SHA01：75 mm 4-wire PWM 鼓风机（Vega / Gigabyte GPU 用），
/// 零售规格约 3,900 RPM 满速；没有接 tach 测速线，界面按占空比线性估算。
/// 若实测满速不同，只改这里的 MaxRpm（固件对应 FAN_MAX_RPM）。
/// </summary>
public static class FanSpec
{
    public const int MaxRpm = 3900;

    /// <summary>唯一的占空比 → RPM 估算；与固件一致，四舍五入到 10 RPM。</summary>
    public static int EstimateRpm(int dutyPercent)
    {
        int duty = Math.Clamp(dutyPercent, 0, 100);
        double raw = duty * MaxRpm / 100.0;
        return (int)Math.Round(raw / 10.0, MidpointRounding.AwayFromZero) * 10;
    }

    /// <summary>唯一的 RPM → 占空比换算，夹在 0–100%。</summary>
    public static int DutyFromRpm(int rpm)
    {
        double duty = Math.Clamp(rpm, 0, MaxRpm) * 100.0 / MaxRpm;
        return Math.Clamp((int)Math.Round(duty, MidpointRounding.AwayFromZero), 0, 100);
    }

}

using System.Globalization;
using System.Text.Json.Serialization;

namespace CoolerMonitor.Models;

/// <summary>
/// 单个阶梯的实测噪音点。Dbfs 是麦克风原始数字电平（0 dBFS = 满幅，
/// 未做声压级校准）；RelativeDb 是相对环境底噪的差值，仅用于本机比较。
/// 设备端不读取该数据。
/// </summary>
public sealed class NoiseSamplePoint
{
    public int DutyPercent { get; set; }

    public int Rpm { get; set; }

    /// <summary>该档实测 RMS 对应的 dBFS（麦克风数字电平，不是绝对声压级）。</summary>
    public double Dbfs { get; set; }

    /// <summary>相对环境底噪的 dB 差值：20*log10(RMS档位 / RMS底噪)。</summary>
    public double RelativeDb { get; set; }

    public NoiseSamplePoint()
    {
    }

    public NoiseSamplePoint(int dutyPercent, int rpm, double dbfs, double relativeDb)
    {
        DutyPercent = dutyPercent;
        Rpm = rpm;
        Dbfs = dbfs;
        RelativeDb = relativeDb;
    }

    public NoiseSamplePoint Clone() => new(DutyPercent, Rpm, Dbfs, RelativeDb);
}

/// <summary>
/// 本机噪音校准结果（RPM → 相对噪音）。只保存在
/// %APPDATA%\CoolerMonitor\noise-calibration.json，不下发、不参与固件。
/// 静音优先的 SmartControl 会用“噪音拐点”作为输出上限的参考。
/// </summary>
public sealed class NoiseCalibrationProfile
{
    public const int CurrentVersion = 1;

    /// <summary>至少 3 个有效阶梯才认为曲线可用。</summary>
    public const int MinUsablePoints = 3;

    /// <summary>拐点判据：每 10% 占空比相对噪音上升超过 2.5 dB 视为明显变吵。</summary>
    public const double KneeSlopeDbPer10Percent = 2.5;

    /// <summary>拐点判据：相对底噪不足 6 dB 的段不参与拐点判定，避免底噪抖动误判。</summary>
    public const double KneeMinRelativeDb = 6.0;

    /// <summary>静音上限的最低占空比：再低可能无法维持基本风量。</summary>
    public const int MinQuietCeilingDuty = 30;

    public int Version { get; set; } = CurrentVersion;

    public string MicrophoneId { get; set; } = string.Empty;

    public string MicrophoneName { get; set; } = string.Empty;

    public DateTime CalibratedAtLocal { get; set; } = DateTime.Now;

    /// <summary>环境底噪（风扇停止时）的麦克风数字电平 dBFS。</summary>
    public double AmbientDbfs { get; set; }

    /// <summary>环境底噪对应的 RMS 线性值，用于计算相对 dB；不参与显示。</summary>
    public double AmbientRms { get; set; }

    public int SampleDurationMs { get; set; } = 3000;

    public List<NoiseSamplePoint> Points { get; set; } = [];

    [JsonIgnore]
    public bool IsUsable =>
        Points is { Count: >= MinUsablePoints } &&
        Points.Any(p => p is not null && p.RelativeDb > 0.5) &&
        double.IsFinite(AmbientDbfs);

    /// <summary>
    /// 噪音拐点占空比：第一个“再加速就明显变吵”的档位。
    /// 静音优先把它当作输出上限；高温（误差 ≥ 8°C）时由 SmartControl 解除。
    /// </summary>
    [JsonIgnore]
    public int? QuietCeilingDuty => CalculateQuietCeilingDuty();

    [JsonIgnore]
    public string AmbientText =>
        double.IsFinite(AmbientDbfs)
            ? string.Create(CultureInfo.InvariantCulture, $"环境底噪 {AmbientDbfs:F1} dBFS")
            : "环境底噪未测";

    [JsonIgnore]
    public string CalibratedText => CalibratedAtLocal == default
        ? "尚未校准"
        : CalibratedAtLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>按 RPM 线性插值相对噪音；曲线外取端点值。</summary>
    public double? RelativeDbAtRpm(int rpm)
    {
        if (Points is not { Count: > 0 })
        {
            return null;
        }

        List<NoiseSamplePoint> ordered = Points
            .Where(p => p is { Rpm: > 0 })
            .OrderBy(p => p.Rpm)
            .ToList();
        if (ordered.Count == 0)
        {
            return null;
        }

        int clamped = Math.Clamp(rpm, 0, FanSpec.MaxRpm);
        if (clamped <= ordered[0].Rpm)
        {
            return ordered[0].RelativeDb;
        }

        if (clamped >= ordered[^1].Rpm)
        {
            return ordered[^1].RelativeDb;
        }

        for (int i = 1; i < ordered.Count; i++)
        {
            NoiseSamplePoint right = ordered[i];
            if (clamped > right.Rpm)
            {
                continue;
            }

            NoiseSamplePoint left = ordered[i - 1];
            int span = right.Rpm - left.Rpm;
            if (span <= 0)
            {
                return right.RelativeDb;
            }

            double ratio = (clamped - left.Rpm) / (double)span;
            return left.RelativeDb + (right.RelativeDb - left.RelativeDb) * ratio;
        }

        return ordered[^1].RelativeDb;
    }

    /// <summary>曲线编辑器/提示用的短文本；无可用数据时返回 null。</summary>
    public string? FormatRelativeNoiseAtRpm(int rpm)
    {
        if (!IsUsable)
        {
            return null;
        }

        double? value = RelativeDbAtRpm(rpm);
        if (value is not double db)
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{db:+0.0;-0.0;0.0} dB");
    }

    /// <summary>数据自修复：排序、去重、范围钳制，绝不因为坏数据崩溃。</summary>
    public void Normalize()
    {
        Version = CurrentVersion;
        MicrophoneId ??= string.Empty;
        MicrophoneName ??= string.Empty;
        Points ??= [];

        if (!double.IsFinite(AmbientDbfs))
        {
            AmbientDbfs = 0;
        }

        if (!double.IsFinite(AmbientRms) || AmbientRms < 0)
        {
            AmbientRms = 0;
        }

        SampleDurationMs = Math.Clamp(SampleDurationMs, 500, 30000);

        var cleaned = new List<NoiseSamplePoint>();
        foreach (NoiseSamplePoint point in Points)
        {
            if (point is null)
            {
                continue;
            }

            int duty = Math.Clamp(point.DutyPercent, 0, 100);
            int rpm = Math.Clamp(point.Rpm, 0, FanSpec.MaxRpm);
            double dbfs = double.IsFinite(point.Dbfs) ? Math.Clamp(point.Dbfs, -160, 0) : -160;
            double relative = double.IsFinite(point.RelativeDb) ? Math.Clamp(point.RelativeDb, -40, 80) : 0;
            cleaned.Add(new NoiseSamplePoint(duty, rpm, dbfs, relative));
        }

        Points = cleaned
            .GroupBy(p => p.DutyPercent)
            .Select(g => g.Last())
            .OrderBy(p => p.DutyPercent)
            .ToList();

        if (CalibratedAtLocal == default)
        {
            CalibratedAtLocal = DateTime.Now;
        }
    }

    private int? CalculateQuietCeilingDuty()
    {
        if (!IsUsable)
        {
            return null;
        }

        List<NoiseSamplePoint> ordered = Points
            .Where(p => p is not null)
            .OrderBy(p => p.DutyPercent)
            .ToList();
        for (int i = 1; i < ordered.Count; i++)
        {
            NoiseSamplePoint previous = ordered[i - 1];
            NoiseSamplePoint current = ordered[i];
            int dutySpan = current.DutyPercent - previous.DutyPercent;
            if (dutySpan <= 0)
            {
                continue;
            }

            double slopePer10 = (current.RelativeDb - previous.RelativeDb) / dutySpan * 10.0;
            if (slopePer10 >= KneeSlopeDbPer10Percent && current.RelativeDb >= KneeMinRelativeDb)
            {
                return Math.Clamp(previous.DutyPercent, MinQuietCeilingDuty, 100);
            }
        }

        // 没有明显拐点：整条曲线都还算安静，上限取实测最高档。
        return Math.Clamp(ordered[^1].DutyPercent, MinQuietCeilingDuty, 100);
    }
}

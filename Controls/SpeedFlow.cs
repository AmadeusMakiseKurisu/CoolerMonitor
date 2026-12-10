using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace CoolerMonitor.Controls;

/// <summary>
/// 风速条统一绘制内核（v3.3.3 / 计划 1.1–1.3）的常量与取色函数。
/// 所有颜色、尺寸、时间都写死成常量，方便按设计值核对与后续微调。
/// 渐变按 (x - shift) 采样：正向 + 镜像折返组成 640px 的空间周期，整条左右无缝衔接。
/// </summary>
internal static class SpeedFlowPalette
{
    // 色相弧（HSL）
    public const double HueStart = 195;                 // 青蓝起点
    public const double Saturation = 0.82;
    public const double Lightness = 0.63;
    public const double DimSaturationScale = 0.12;      // 离线/暂停：饱和度 ×0.12
    public const double DimLightnessScale = 0.70;       // 离线/暂停：亮度 ×0.70
    public const double HueSpanMin = 25;                // 色相跨度下限
    public const double HueSpanMax = 175;               // 色相跨度上限（100% 时 +200°）

    // 颜色空间
    public const double Wavelength = 320;               // 一个色相弧的波长（正向段）
    public const double SolidSampleX = Wavelength / 2;  // 静止纯色的采样点：镜像折返 t=0.5（色相弧中点）
    public const double MirrorPeriod = Wavelength * 2;  // 正向 + 镜像折返 = 640px 空间周期
    public const double CycleSeconds = 6;               // 颜色走完一个整周期的时间
    public const double StopSpacing = 8;                // 色标间距（640 / 8 = 80 段）
    public const int StopSegments = (int)(MirrorPeriod / StopSpacing);

    // 绕行线
    public const double CurveWavelength = 60;           // 固定波长；圈数 = 填充长度 ÷ 60，不设上限
    public const double TurnSeconds = 6;                // 绕行 6 秒/圈
    public const int LineCount = 3;                     // 三条线，几何相位差 120°
    public const double LineThickness = 1.6;
    public const double LineAlpha = 0.95;
    public const double LineAmplitude = 7;
    public const double LeftRampRatio = 0.05;           // 左端 5% 可用宽度内振幅从 0 展开
    public const double RightRampRatio = 0.12;          // 右端 12% 可用宽度内收拢到滑块圆心
    public const double SampleStep = 2.0;               // 采样步长（像素）
    public const double LineStartX = 1.5;

    // 轨道与滑块
    public const double TrackHeight = 4;
    public const double TrackCornerRadius = 2;
    public const double ThumbSize = 14;
    public const double SmartFillOpacity = 0.60;        // 智能条填充：60% 不透明度
    public const double PresetFillOpacity = 1.00;       // 预设条填充：100%

    // 两条风速条共用同一支时钟：同一占空比、同一帧的流动色完全一致（否则两控件各自计时会差几毫秒）
    private static readonly Stopwatch SharedClock = Stopwatch.StartNew();

    /// <summary>共享相位时钟（秒），从进程启动开始计时。</summary>
    public static double NowSeconds => SharedClock.Elapsed.TotalSeconds;

    /// <summary>色相跨度 = 25° + 175° × (duty/100)^1.3；20%≈47°、60%≈115°、100%=200°。</summary>
    public static double HueSpan(double duty)
    {
        double normalized = Math.Clamp(duty, 0.0, 100.0) / 100.0;
        return HueSpanMin + HueSpanMax * Math.Pow(normalized, 1.3);
    }

    /// <summary>now 时刻的整条平移量：一个 6 秒周期走完 640px，按整周期回绕。</summary>
    public static double FlowShift(double nowSeconds)
    {
        double phase = nowSeconds / CycleSeconds;
        return (phase - Math.Floor(phase)) * MirrorPeriod;
    }

    /// <summary>
    /// 位置 x 处的流动色：先减去平移量，按 640px 周期回绕，再用三角波做镜像折返，
    /// 色相 = 195° + 跨度 × t。dim 时饱和度 ×0.12、亮度 ×0.70。
    /// </summary>
    public static Color ColorAt(double x, double shift, double span, bool dim)
    {
        double position = (x - shift) / MirrorPeriod;
        position -= Math.Floor(position);
        double t = position < 0.5 ? position * 2.0 : 2.0 - position * 2.0;

        double saturation = dim ? Saturation * DimSaturationScale : Saturation;
        double lightness = dim ? Lightness * DimLightnessScale : Lightness;
        return HslToRgb(HueStart + span * t, saturation, lightness);
    }

    /// <summary>
    /// 静止（离线 / 暂停 / 从未连接）时的纯色（计划 1.4）：固定相位 0、在 160px 处取样
    /// （镜像折返 t=0.5，即该占空比色相弧的中点），只随 duty 变化；dim 时仍按 S×0.12、L×0.70 降饱和。
    /// </summary>
    public static Color SolidDutyColor(double duty, bool dim) =>
        ColorAt(SolidSampleX, 0.0, HueSpan(duty), dim);

    /// <summary>曲线角度：2π·x / 60px + 该线的相位差 + 时间项（6 秒一圈）。</summary>
    public static double AngleAt(double x, double angleOffset, double timeAngle) =>
        Math.Tau * x / CurveWavelength + angleOffset - timeAngle;

    /// <summary>HSL → RGB（hue 度数，自动回绕到 0–360）。</summary>
    public static Color HslToRgb(double hue, double saturation, double lightness)
    {
        hue = (hue % 360.0 + 360.0) % 360.0;
        double c = (1.0 - Math.Abs(2.0 * lightness - 1.0)) * saturation;
        double hp = hue / 60.0;
        double x = c * (1.0 - Math.Abs(hp % 2.0 - 1.0));
        double m = lightness - c / 2.0;

        double r;
        double g;
        double b;
        switch ((int)Math.Floor(hp) % 6)
        {
            case 0:
                (r, g, b) = (c, x, 0);
                break;
            case 1:
                (r, g, b) = (x, c, 0);
                break;
            case 2:
                (r, g, b) = (0, c, x);
                break;
            case 3:
                (r, g, b) = (0, x, c);
                break;
            case 4:
                (r, g, b) = (x, 0, c);
                break;
            default:
                (r, g, b) = (c, 0, x);
                break;
        }

        return Color.FromRgb(
            (byte)Math.Round(Math.Clamp(r + m, 0.0, 1.0) * 255.0),
            (byte)Math.Round(Math.Clamp(g + m, 0.0, 1.0) * 255.0),
            (byte)Math.Round(Math.Clamp(b + m, 0.0, 1.0) * 255.0));
    }
}

/// <summary>
/// 一条覆盖整条的流动渐变画刷：StartPoint(0,0.5) / EndPoint(640,0.5)、Absolute、Repeat，
/// 色标每 8px 一个（末色 = 首色），只改 TranslateTransform.X 来流动。
/// 色标实例只建一次，跨度或 dim 变化时原地改颜色，动画期间不新建托管对象。
/// </summary>
internal sealed class SpeedFlowBrush
{
    private readonly LinearGradientBrush _brush;
    private readonly TranslateTransform _shift = new();
    private readonly GradientStop[] _stops = new GradientStop[SpeedFlowPalette.StopSegments + 1];
    private readonly byte _alpha;
    private double _span = double.NaN;
    private bool _dim;
    private bool _stopsReady;

    public SpeedFlowBrush(byte alpha)
    {
        _alpha = alpha;
        _brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(SpeedFlowPalette.MirrorPeriod, 0.5),
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Repeat,
            Transform = _shift
        };

        for (int i = 0; i <= SpeedFlowPalette.StopSegments; i++)
        {
            _stops[i] = new GradientStop(Colors.Transparent, i / (double)SpeedFlowPalette.StopSegments);
            _brush.GradientStops.Add(_stops[i]);
        }
    }

    /// <summary>绘制用的画刷实例；保持未冻结，允许每帧改平移。</summary>
    public Brush Brush => _brush;

    /// <summary>每帧调用：跨度 / dim 变化时才重建色标，其余只改平移量。</summary>
    public void Update(double span, bool dim, double shiftX)
    {
        if (!_stopsReady || dim != _dim || Math.Abs(span - _span) >= 0.5)
        {
            _span = span;
            _dim = dim;
            _stopsReady = true;
            RebuildStops();
        }

        _shift.X = shiftX;
    }

    private void RebuildStops()
    {
        for (int i = 0; i <= SpeedFlowPalette.StopSegments; i++)
        {
            Color color = SpeedFlowPalette.ColorAt(i * SpeedFlowPalette.StopSpacing, 0.0, _span, _dim);
            _stops[i].Color = Color.FromArgb(_alpha, color.R, color.G, color.B);
        }
    }
}

/// <summary>
/// 风速条的绘制执行器：轨道 → 后段线 → 填充 → 前段线 → 滑块。
/// 三条绕行线按 cos 深度拆成前 / 后 run，每个 run 单独 BeginFigure，
/// 同一根线一会在条前、一会在条后；线宽、透明度、颜色速度全程恒定。
/// 画刷、画笔、折点集合与 run 列表复用，色标原地改色；折线形状每帧变化，
/// 因此仍要重写 StreamGeometry（每次 Open 会创建绘制上下文对象，这是 WPF 的标准做法，
/// 不是“零分配”）；评审已实测约 26.8 KB/帧（600px、60%、缠绕线开）。
/// </summary>
internal sealed class SpeedFlowPainter
{
    private const byte LineAlpha = (byte)(SpeedFlowPalette.LineAlpha * 255);

    private readonly SpeedFlowBrush _fillBrush = new(255);
    private readonly SolidColorBrush _solidFill = new(Colors.Transparent);   // 未冻结，suspended 时改 Color
    private readonly LineScene[] _lines = new LineScene[SpeedFlowPalette.LineCount];
    private readonly SolidColorBrush _thumbFill = new(Colors.Transparent);   // 未冻结，每帧改 Color
    private readonly Pen _thumbPen = new(Brushes.Transparent, 2);

    public SpeedFlowPainter()
    {
        for (int i = 0; i < _lines.Length; i++)
        {
            _lines[i] = new LineScene(i);
        }
    }

    /// <summary>
    /// 画一整条：value 为 0–100 的占空比（决定填充长度与色相跨度），
    /// nowSeconds 决定流动相位；dim 时取色降饱和；suspended 为真时画纯色、相位固定、不画绕行线
    /// （离线 / 暂停 / 从未连接）；drawLines 为 false 时不画绕行线（关闭动效时）。
    /// </summary>
    public void Paint(
        DrawingContext dc,
        double width,
        double height,
        double value,
        double nowSeconds,
        bool dim,
        bool suspended,
        bool drawLines,
        double lineOpacity,
        double fillOpacity,
        Brush trackBrush,
        Brush thumbStrokeBrush)
    {
        double centerY = height / 2.0;
        double trackTop = centerY - SpeedFlowPalette.TrackHeight / 2.0;
        double usable = Math.Max(0.0, width - SpeedFlowPalette.ThumbSize);
        double ratio = Math.Clamp(value, 0.0, 100.0) / 100.0;
        double thumbX = SpeedFlowPalette.ThumbSize / 2.0 + usable * ratio;
        double flowShift = suspended ? 0.0 : SpeedFlowPalette.FlowShift(nowSeconds);
        double span = SpeedFlowPalette.HueSpan(value);

        bool lines = !suspended && drawLines && lineOpacity > 0.01 && thumbX - SpeedFlowPalette.LineStartX >= 4.0;
        if (lines)
        {
            UpdateLines(thumbX, centerY, width, nowSeconds, span, dim, flowShift);
            dc.PushOpacity(lineOpacity);
            DrawLinePass(dc, front: false);
            dc.Pop();
        }

        // 轨道是唯一的遮挡体：后段线之后画，压住条后的半圈
        dc.DrawRoundedRectangle(
            trackBrush,
            null,
            new Rect(0, trackTop, width, SpeedFlowPalette.TrackHeight),
            SpeedFlowPalette.TrackCornerRadius,
            SpeedFlowPalette.TrackCornerRadius);

        // 填充：渐变覆盖整条（不是从填充末端起铺），宽度只裁剪可见范围。
        // suspended 时改用固定相位的纯色，占空比变化才换色。
        if (thumbX > 0.5)
        {
            double fillWidth = Math.Min(thumbX, width);
            Brush fillBrush;
            if (suspended)
            {
                _solidFill.Color = SpeedFlowPalette.SolidDutyColor(value, dim);
                fillBrush = _solidFill;
            }
            else
            {
                _fillBrush.Update(span, dim, flowShift);
                fillBrush = _fillBrush.Brush;
            }

            dc.PushOpacity(fillOpacity);
            dc.DrawRoundedRectangle(
                fillBrush,
                null,
                new Rect(0, trackTop, fillWidth, SpeedFlowPalette.TrackHeight),
                SpeedFlowPalette.TrackCornerRadius,
                SpeedFlowPalette.TrackCornerRadius);
            dc.Pop();
        }

        if (lines)
        {
            dc.PushOpacity(lineOpacity);
            DrawLinePass(dc, front: true);
            dc.Pop();
        }

        // 滑块填充 = 该位置的流动色；suspended 时和填充用同一个纯色
        _thumbFill.Color = suspended
            ? SpeedFlowPalette.SolidDutyColor(value, dim)
            : SpeedFlowPalette.ColorAt(thumbX, flowShift, span, dim);
        if (!ReferenceEquals(_thumbPen.Brush, thumbStrokeBrush))
        {
            _thumbPen.Brush = thumbStrokeBrush;
        }

        dc.DrawEllipse(
            _thumbFill,
            _thumbPen,
            new Point(thumbX, centerY),
            SpeedFlowPalette.ThumbSize / 2.0 - 1.0,
            SpeedFlowPalette.ThumbSize / 2.0 - 1.0);
    }

    /// <summary>每帧重建三条线的折点与前后段几何，并同步各线的颜色相位（差 1/3 周期）。</summary>
    private void UpdateLines(
        double fillEnd,
        double centerY,
        double width,
        double nowSeconds,
        double span,
        bool dim,
        double flowShift)
    {
        double usable = Math.Max(1.0, width - SpeedFlowPalette.ThumbSize);
        double leftRamp = Math.Max(1e-3, SpeedFlowPalette.LeftRampRatio * usable);
        double rightRamp = Math.Max(1e-3, SpeedFlowPalette.RightRampRatio * usable);
        double startX = SpeedFlowPalette.LineStartX;
        double length = fillEnd - startX;
        int steps = Math.Max(2, (int)Math.Ceiling(length / SpeedFlowPalette.SampleStep));
        double timeAngle = nowSeconds * Math.Tau / SpeedFlowPalette.TurnSeconds;

        for (int line = 0; line < _lines.Length; line++)
        {
            LineScene scene = _lines[line];
            BuildLine(scene, startX, length, steps, centerY, timeAngle, fillEnd, leftRamp, rightRamp);
            RebuildGeometry(scene.BackGeometry, scene.Points, scene.BackRuns);
            RebuildGeometry(scene.FrontGeometry, scene.Points, scene.FrontRuns);
            // 每条线的颜色相位差 1/3 周期
            scene.Brush.Update(span, dim, flowShift + line * SpeedFlowPalette.MirrorPeriod / SpeedFlowPalette.LineCount);
        }
    }

    /// <summary>
    /// 采样一条线：x 处角度 = 2π·x/60 + 相位 + 时间项，
    /// 振幅 = 7px，左端 5%、右端 12%（按可用宽度）线性展开 / 收拢，右端收到滑块圆心（振幅 0）。
    /// 按 cos 零点拆前/后段，接缝共用交点，每段一个 run；折点与区间写进复用集合。
    /// </summary>
    private static void BuildLine(
        LineScene scene,
        double startX,
        double length,
        int steps,
        double centerY,
        double timeAngle,
        double fillEnd,
        double leftRamp,
        double rightRamp)
    {
        List<Point> points = scene.Points;
        List<(int Start, int Count)> frontRuns = scene.FrontRuns;
        List<(int Start, int Count)> backRuns = scene.BackRuns;
        points.Clear();
        frontRuns.Clear();
        backRuns.Clear();

        double angleOffset = scene.Index * Math.Tau / SpeedFlowPalette.LineCount;
        double previousAngle = SpeedFlowPalette.AngleAt(startX, angleOffset, timeAngle);
        double previousDepth = Math.Cos(previousAngle);
        double previousX = startX;
        double previousY = centerY + SpeedFlowPalette.LineAmplitude * Envelope(startX, startX, fillEnd, leftRamp, rightRamp) * Math.Sin(previousAngle);
        bool runIsFront = previousDepth >= 0;
        int runStart = 0;
        points.Add(new Point(previousX, previousY));

        for (int i = 1; i <= steps; i++)
        {
            double u = i / (double)steps;
            double x = startX + length * u;
            double angle = SpeedFlowPalette.AngleAt(x, angleOffset, timeAngle);
            double depth = Math.Cos(angle);
            double amplitude = Envelope(x, startX, fillEnd, leftRamp, rightRamp);
            double y = centerY + SpeedFlowPalette.LineAmplitude * amplitude * Math.Sin(angle);

            if ((depth >= 0) == runIsFront)
            {
                points.Add(new Point(x, y));
            }
            else
            {
                // 余弦零点处拆分：前后两段共用交点，接缝不会断开
                double denominator = previousDepth - depth;
                double fraction = Math.Abs(denominator) < 1e-9 ? 0.5 : previousDepth / denominator;
                fraction = Math.Clamp(fraction, 0.0, 1.0);
                points.Add(new Point(
                    previousX + (x - previousX) * fraction,
                    previousY + (y - previousY) * fraction));

                int runCount = points.Count - runStart;
                if (runCount >= 2)
                {
                    (runIsFront ? frontRuns : backRuns).Add((runStart, runCount));
                }

                runIsFront = !runIsFront;
                runStart = points.Count - 1;
                points.Add(new Point(x, y));
            }

            previousX = x;
            previousY = y;
            previousDepth = depth;
        }

        int tailCount = points.Count - runStart;
        if (tailCount >= 2)
        {
            (runIsFront ? frontRuns : backRuns).Add((runStart, tailCount));
        }
    }

    /// <summary>两端振幅包络：0..1，中间为 1，两端线性收到 0。</summary>
    private static double Envelope(double x, double startX, double fillEnd, double leftRamp, double rightRamp)
    {
        double left = (x - startX) / leftRamp;
        double right = (fillEnd - x) / rightRamp;
        double envelope = Math.Min(1.0, Math.Min(left, right));
        return envelope < 0.0 ? 0.0 : envelope;
    }

    /// <summary>每个 run 单独 BeginFigure，避免把前后点连成一条折线画出跳线。</summary>
    private static void RebuildGeometry(StreamGeometry geometry, List<Point> points, List<(int Start, int Count)> runs)
    {
        using (StreamGeometryContext context = geometry.Open())
        {
            foreach ((int start, int count) in runs)
            {
                context.BeginFigure(points[start], false, false);
                for (int i = 1; i < count; i++)
                {
                    context.LineTo(points[start + i], true, true);
                }
            }
        }
    }

    private void DrawLinePass(DrawingContext dc, bool front)
    {
        for (int i = 0; i < _lines.Length; i++)
        {
            LineScene scene = _lines[i];
            dc.DrawGeometry(null, scene.Pen, front ? scene.FrontGeometry : scene.BackGeometry);
        }
    }

    /// <summary>一条线的可复用资源：共享的颜色画刷 + 一支固定线宽的圆头画笔 + 前后两个几何。</summary>
    private sealed class LineScene
    {
        public int Index { get; }
        public SpeedFlowBrush Brush { get; } = new(LineAlpha);
        public Pen Pen { get; }
        public StreamGeometry FrontGeometry { get; } = new();
        public StreamGeometry BackGeometry { get; } = new();
        public List<Point> Points { get; } = new();
        public List<(int Start, int Count)> FrontRuns { get; } = new();
        public List<(int Start, int Count)> BackRuns { get; } = new();

        public LineScene(int index)
        {
            Index = index;
            Pen = new Pen(Brush.Brush, SpeedFlowPalette.LineThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
        }
    }
}

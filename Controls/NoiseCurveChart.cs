using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CoolerMonitor.Models;

namespace CoolerMonitor.Controls;

/// <summary>
/// 噪音校准曲线：横轴 RPM、纵轴相对环境底噪的 dB 差值。
/// 虚线标出静音优先使用的“噪音拐点”，没有校准时显示占位说明。
/// </summary>
public sealed class NoiseCurveChart : FrameworkElement
{
    public static readonly DependencyProperty ProfileProperty = DependencyProperty.Register(
        nameof(Profile),
        typeof(NoiseCalibrationProfile),
        typeof(NoiseCurveChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(NoiseCurveChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x66, 0xCC, 0xFF)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush),
        typeof(Brush),
        typeof(NoiseCurveChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(40, 148, 163, 184)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush),
        typeof(Brush),
        typeof(NoiseCurveChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(148, 163, 184)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty KneeBrushProperty = DependencyProperty.Register(
        nameof(KneeBrush),
        typeof(Brush),
        typeof(NoiseCurveChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(245, 158, 11)), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>校准进行中：有几档就画几档并连线，不画拐点，也不要求曲线已“可用”。</summary>
    public static readonly DependencyProperty IsLiveProperty = DependencyProperty.Register(
        nameof(IsLive),
        typeof(bool),
        typeof(NoiseCurveChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double PadLeft = 44;
    private const double PadRight = 16;
    private const double PadTop = 20;
    private const double PadBottom = 24;

    public NoiseCalibrationProfile? Profile
    {
        get => (NoiseCalibrationProfile?)GetValue(ProfileProperty);
        set => SetValue(ProfileProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public Brush TextBrush
    {
        get => (Brush)GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    public Brush KneeBrush
    {
        get => (Brush)GetValue(KneeBrushProperty);
        set => SetValue(KneeBrushProperty, value);
    }

    public bool IsLive
    {
        get => (bool)GetValue(IsLiveProperty);
        set => SetValue(IsLiveProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 80 || height < 70)
        {
            return;
        }

        Brush textBrush = TextBrush ?? Brushes.Gray;
        Brush gridBrush = GridBrush ?? Brushes.DimGray;
        var typeface = new Typeface("Segoe UI, Microsoft YaHei UI");

        double plotLeft = PadLeft;
        double plotRight = width - PadRight;
        double plotTop = PadTop;
        double plotBottom = height - PadBottom;
        double plotWidth = plotRight - plotLeft;
        double plotHeight = plotBottom - plotTop;
        if (plotWidth < 30 || plotHeight < 30)
        {
            return;
        }

        var gridPen = new Pen(gridBrush, 1);
        gridPen.Freeze();
        for (int step = 0; step <= 4; step++)
        {
            int rpm = FanSpec.MaxRpm * step / 4;
            double x = plotLeft + plotWidth * step / 4.0;
            dc.DrawLine(gridPen, new Point(x, plotTop), new Point(x, plotBottom));
            FormattedText label = FormatText(rpm.ToString("N0", CultureInfo.InvariantCulture), typeface, 9.5, textBrush);
            double lx = Math.Min(Math.Max(2, x - label.Width / 2), plotRight - label.Width);
            dc.DrawText(label, new Point(lx, plotBottom + 5));
        }

        NoiseCalibrationProfile? profile = Profile;
        List<NoiseSamplePoint> points = profile?.Points
            .Where(p => p.Rpm > 0)
            .OrderBy(p => p.Rpm)
            .ToList() ?? [];

        bool hasData = IsLive ? points.Count >= 1 : profile is { IsUsable: true } && points.Count >= 2;
        if (profile is null || !hasData)
        {
            var hint = FormatText(
                IsLive ? "校准进行中：等待第一个采样点…" : "尚无校准数据：先在左侧完成一次噪音采样",
                typeface,
                10.5,
                textBrush);
            dc.DrawText(hint, new Point(
                Math.Max(4, (width - hint.Width) / 2),
                Math.Max(4, (height - hint.Height) / 2)));
            FormattedText axis = FormatText("RPM", typeface, 9.5, textBrush);
            dc.DrawText(axis, new Point(Math.Max(4, width - axis.Width - 4), 2));
            return;
        }

        double maxDb = Math.Max(12, Math.Ceiling(points.Max(p => p.RelativeDb) / 5.0) * 5.0 + 2);
        for (int step = 0; step <= 4; step++)
        {
            double db = maxDb * step / 4.0;
            double y = plotBottom - plotHeight * step / 4.0;
            dc.DrawLine(gridPen, new Point(plotLeft, y), new Point(plotRight, y));
            FormattedText label = FormatText(
                string.Create(CultureInfo.InvariantCulture, $"{db:F0}"),
                typeface,
                9.5,
                textBrush);
            dc.DrawText(label, new Point(plotLeft - label.Width - 5, y - label.Height / 2));
        }

        DrawText(dc, "dB", typeface, 9.5, textBrush, new Point(6, 2));
        FormattedText rpmAxis = FormatText("RPM", typeface, 9.5, textBrush);
        dc.DrawText(rpmAxis, new Point(plotRight - rpmAxis.Width, 2));

        Point[] screen = new Point[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            double x = plotLeft + plotWidth * Math.Clamp(points[i].Rpm, 0, FanSpec.MaxRpm) / (double)FanSpec.MaxRpm;
            double y = plotBottom - plotHeight * Math.Clamp(points[i].RelativeDb, 0, maxDb) / maxDb;
            screen[i] = new Point(x, y);
        }

        // 只有一个点时没有可连的线，只画点
        if (screen.Length >= 2)
        {
            var fillGeometry = new StreamGeometry();
            using (StreamGeometryContext ctx = fillGeometry.Open())
            {
                ctx.BeginFigure(new Point(screen[0].X, plotBottom), true, true);
                ctx.LineTo(screen[0], false, false);
                for (int i = 1; i < screen.Length; i++)
                {
                    ctx.LineTo(screen[i], true, true);
                }

                ctx.LineTo(new Point(screen[^1].X, plotBottom), false, false);
            }

            fillGeometry.Freeze();

            Color accent = AccentBrush is SolidColorBrush scb ? scb.Color : Color.FromRgb(0x66, 0xCC, 0xFF);
            var areaBrush = new LinearGradientBrush(
                Color.FromArgb(70, accent.R, accent.G, accent.B),
                Color.FromArgb(4, accent.R, accent.G, accent.B),
                new Point(0, 0),
                new Point(0, 1));
            areaBrush.Freeze();
            dc.DrawGeometry(areaBrush, null, fillGeometry);

            var lineGeometry = new StreamGeometry();
            using (StreamGeometryContext ctx = lineGeometry.Open())
            {
                ctx.BeginFigure(screen[0], false, false);
                for (int i = 1; i < screen.Length; i++)
                {
                    ctx.LineTo(screen[i], true, true);
                }
            }

            lineGeometry.Freeze();
            var linePen = new Pen(AccentBrush, 2.2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            linePen.Freeze();
            dc.DrawGeometry(null, linePen, lineGeometry);
        }

        foreach (Point point in screen)
        {
            dc.DrawEllipse(AccentBrush, null, point, 3.4, 3.4);
        }

        // 拐点要等整条曲线采完才有意义
        if (!IsLive && profile.QuietCeilingDuty is int ceiling)
        {
            int rpm = FanCurve.DutyToRpm(ceiling);
            double x = plotLeft + plotWidth * Math.Clamp(rpm, 0, FanSpec.MaxRpm) / (double)FanSpec.MaxRpm;
            var kneePen = new Pen(KneeBrush, 1.2)
            {
                DashStyle = new DashStyle([4, 3], 0)
            };
            kneePen.Freeze();
            dc.DrawLine(kneePen, new Point(x, plotTop), new Point(x, plotBottom));

            FormattedText label = FormatText(
                string.Create(CultureInfo.InvariantCulture, $"静音拐点 {ceiling}%"),
                typeface,
                9.5,
                KneeBrush);
            double lx = x + 5;
            if (lx + label.Width > plotRight)
            {
                lx = x - label.Width - 5;
            }

            dc.DrawText(label, new Point(Math.Max(plotLeft, lx), plotTop + 2));
        }
    }

    private static void DrawText(
        DrawingContext dc,
        string text,
        Typeface typeface,
        double size,
        Brush brush,
        Point origin)
    {
        dc.DrawText(FormatText(text, typeface, size, brush), origin);
    }

    private static FormattedText FormatText(string text, Typeface typeface, double size, Brush brush)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush,
            1.0);
    }
}

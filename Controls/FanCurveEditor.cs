using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CoolerMonitor.Models;

namespace CoolerMonitor.Controls;

/// <summary>
/// 5 点温度—占空比曲线编辑器：纵轴为 0–100%，节点标签同时显示 RPM 辅助值。
/// 内部存储占空比；RPM 由 FanSpec 统一换算，下发时由 FanCurve.ToProtocol 生成占空比。
/// </summary>
public sealed class FanCurveEditor : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points),
        typeof(List<FanCurvePoint>),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnPointsChanged));

    public static readonly DependencyProperty CurrentTemperatureProperty = DependencyProperty.Register(
        nameof(CurrentTemperature),
        typeof(double?),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex),
        typeof(int),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, OnSelectedIndexChanged));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x66, 0xCC, 0xFF)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush),
        typeof(Brush),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(40, 148, 163, 184)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush),
        typeof(Brush),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(148, 163, 184)), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>可选的噪音校准结果；有数据时在节点/当前转速旁显示“相对底噪 +X dB”。</summary>
    public static readonly DependencyProperty NoiseProfileProperty = DependencyProperty.Register(
        nameof(NoiseProfile),
        typeof(NoiseCalibrationProfile),
        typeof(FanCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double PadLeft = 44;
    private const double PadRight = 16;
    private const double PadTop = 26;
    private const double PadBottom = 24;

    private bool _dragging;
    private int _dragIndex = -1;

    public List<FanCurvePoint>? Points
    {
        get => (List<FanCurvePoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public double? CurrentTemperature
    {
        get => (double?)GetValue(CurrentTemperatureProperty);
        set => SetValue(CurrentTemperatureProperty, value);
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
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

    public NoiseCalibrationProfile? NoiseProfile
    {
        get => (NoiseCalibrationProfile?)GetValue(NoiseProfileProperty);
        set => SetValue(NoiseProfileProperty, value);
    }

    public event EventHandler? CurveChanging;
    public event EventHandler? CurveCommitted;
    public event EventHandler? SelectedPointChanged;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 80 || height < 70)
        {
            return;
        }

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

        Brush textBrush = TextBrush ?? Brushes.Gray;
        Brush gridBrush = GridBrush ?? Brushes.DimGray;
        var typeface = new Typeface("Segoe UI, Microsoft YaHei UI");

        // 网格与刻度
        var gridPen = new Pen(gridBrush, 1);
        gridPen.Freeze();
        for (int x = 0; x <= 100; x += 20)
        {
            double px = plotLeft + plotWidth * x / 100.0;
            dc.DrawLine(gridPen, new Point(px, plotTop), new Point(px, plotBottom));
            DrawText(dc, x.ToString(CultureInfo.InvariantCulture), typeface, 9.5, textBrush,
                new Point(px - 6, plotBottom + 5));
        }

        for (int step = 0; step <= 5; step++)
        {
            int duty = step * 20;
            double py = plotBottom - plotHeight * step / 5.0;
            dc.DrawLine(gridPen, new Point(plotLeft, py), new Point(plotRight, py));
            string label = duty.ToString(CultureInfo.InvariantCulture);
            FormattedText ft = FormatText(label, typeface, 9.5, textBrush);
            dc.DrawText(ft, new Point(plotLeft - ft.Width - 5, py - ft.Height / 2));
        }

        DrawText(dc, "°C", typeface, 9.5, textBrush, new Point(2, plotBottom + 5));
        DrawText(dc, "%", typeface, 9.5, textBrush, new Point(4, 3));

        List<FanCurvePoint>? points = Points;
        if (points is null || points.Count != FanCurve.PointCount)
        {
            return;
        }

        Point[] screen = new Point[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            screen[i] = new Point(
                plotLeft + plotWidth * points[i].TemperatureC / 100.0,
                plotBottom - plotHeight * points[i].DutyPercent / 100.0);
        }

        // 曲线下方渐变填充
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

        // 折线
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

        // 当前温度竖线与交点
        if (CurrentTemperature is double current)
        {
            double clamped = Math.Clamp(current, 0, 100);
            double x = plotLeft + plotWidth * clamped / 100.0;
            var markerPen = new Pen(textBrush, 1)
            {
                DashStyle = new DashStyle([3, 3], 0)
            };
            markerPen.Freeze();
            dc.DrawLine(markerPen, new Point(x, plotTop), new Point(x, plotBottom));

            int target = FanCurve.Evaluate(points, (float)clamped);
            int targetDuty = FanCurve.RpmToDuty(target);
            double y = plotBottom - plotHeight * targetDuty / 100.0;
            dc.DrawEllipse(AccentBrush, null, new Point(x, y), 3.2, 3.2);

            string markerText = string.Create(CultureInfo.InvariantCulture, $"{clamped:F0}°C → {targetDuty}% · {target} RPM");
            if (NoiseProfile?.FormatRelativeNoiseAtRpm(target) is string targetNoise)
            {
                markerText += string.Create(CultureInfo.InvariantCulture, $" · 噪 {targetNoise}");
            }
            FormattedText ft = FormatText(markerText, typeface, 9.5, textBrush);
            double tx = x + 6;
            if (tx + ft.Width > plotRight)
            {
                tx = Math.Max(plotLeft, x - ft.Width - 6);
            }

            dc.DrawText(ft, new Point(tx, plotTop + 2));
        }

        // 节点
        for (int i = 0; i < screen.Length; i++)
        {
            bool selected = i == SelectedIndex;
            double radius = selected ? 5.6 : 4.2;
            if (selected)
            {
                var ringPen = new Pen(textBrush, 1.4);
                ringPen.Freeze();
                dc.DrawEllipse(AccentBrush, ringPen, screen[i], radius, radius);
            }
            else
            {
                dc.DrawEllipse(AccentBrush, null, screen[i], radius, radius);
            }
        }

        // 选中节点数值
        if (SelectedIndex >= 0 && SelectedIndex < points.Count)
        {
            FanCurvePoint point = points[SelectedIndex];
            string label = string.Create(CultureInfo.InvariantCulture, $"{point.TemperatureC}°C · {point.DutyPercent}% · {point.Rpm} RPM");
            if (NoiseProfile?.FormatRelativeNoiseAtRpm(point.Rpm) is string noise)
            {
                label += string.Create(CultureInfo.InvariantCulture, $" · 噪 {noise}");
            }
            FormattedText ft = FormatText(label, typeface, 10, textBrush);
            double lx = screen[SelectedIndex].X + 8;
            double ly = screen[SelectedIndex].Y - ft.Height - 6;
            if (lx + ft.Width > plotRight)
            {
                lx = screen[SelectedIndex].X - ft.Width - 8;
            }

            if (ly < plotTop)
            {
                ly = screen[SelectedIndex].Y + 8;
            }

            dc.DrawText(ft, new Point(Math.Max(plotLeft, lx), ly));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Points is not { Count: FanCurve.PointCount } points)
        {
            return;
        }

        Point position = e.GetPosition(this);
        int hit = HitTestPoint(points, position);
        if (hit < 0)
        {
            return;
        }

        SelectedIndex = hit;
        _dragIndex = hit;
        _dragging = true;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging || Points is not { Count: FanCurve.PointCount } points)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        Point position = e.GetPosition(this);
        (double plotLeft, double plotTop, double plotWidth, double plotHeight) = GetPlot();
        if (plotWidth <= 0 || plotHeight <= 0)
        {
            return;
        }

        int index = _dragIndex;
        int minTemp = index > 0 ? points[index - 1].TemperatureC + 1 : 0;
        int maxTemp = index < points.Count - 1 ? points[index + 1].TemperatureC - 1 : 100;
        int minDuty = index > 0 ? points[index - 1].DutyPercent : 0;
        int maxDuty = index < points.Count - 1 ? points[index + 1].DutyPercent : 100;

        int temp = (int)Math.Round((position.X - plotLeft) / plotWidth * 100.0);
        int duty = (int)Math.Round((plotHeight - (position.Y - plotTop)) / plotHeight * 100.0);
        temp = Math.Clamp(temp, minTemp, maxTemp);
        duty = Math.Clamp(duty, minDuty, maxDuty);

        FanCurvePoint point = points[index];
        if (point.TemperatureC == temp && point.DutyPercent == duty)
        {
            return;
        }

        point.TemperatureC = temp;
        point.Rpm = FanCurve.DutyToRpm(duty);
        CurveChanging?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndDrag();
    }

    public void SetSelectedPoint(int temperatureC, int dutyPercent)
    {
        if (Points is not { Count: FanCurve.PointCount } points)
        {
            return;
        }

        int index = Math.Clamp(SelectedIndex, 0, points.Count - 1);
        int minTemp = index > 0 ? points[index - 1].TemperatureC + 1 : 0;
        int maxTemp = index < points.Count - 1 ? points[index + 1].TemperatureC - 1 : 100;
        int minDuty = index > 0 ? points[index - 1].DutyPercent : 0;
        int maxDuty = index < points.Count - 1 ? points[index + 1].DutyPercent : 100;

        int temp = Math.Clamp(temperatureC, minTemp, maxTemp);
        int duty = Math.Clamp(dutyPercent, minDuty, maxDuty);
        FanCurvePoint point = points[index];
        if (point.TemperatureC == temp && point.DutyPercent == duty)
        {
            return;
        }

        point.TemperatureC = temp;
        point.Rpm = FanCurve.DutyToRpm(duty);
        CurveChanging?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        CurveCommitted?.Invoke(this, EventArgs.Empty);
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        _dragIndex = -1;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        CurveCommitted?.Invoke(this, EventArgs.Empty);
    }

    private int HitTestPoint(IReadOnlyList<FanCurvePoint> points, Point position)
    {
        (double plotLeft, double plotTop, double plotWidth, double plotHeight) = GetPlot();
        if (plotWidth <= 0 || plotHeight <= 0)
        {
            return -1;
        }

        int best = -1;
        double bestDistance = 13;
        for (int i = 0; i < points.Count; i++)
        {
            double x = plotLeft + plotWidth * points[i].TemperatureC / 100.0;
            double y = plotTop + plotHeight * (1.0 - points[i].DutyPercent / 100.0);
            double dx = position.X - x;
            double dy = position.Y - y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    private (double Left, double Top, double Width, double Height) GetPlot()
    {
        double width = ActualWidth;
        double height = ActualHeight;
        double left = PadLeft;
        double top = PadTop;
        double plotWidth = width - PadLeft - PadRight;
        double plotHeight = height - PadTop - PadBottom;
        return (left, top, plotWidth, plotHeight);
    }

    private static void DrawText(DrawingContext dc, string text, Typeface typeface, double size, Brush brush, Point origin)
    {
        FormattedText formatted = FormatText(text, typeface, size, brush);
        dc.DrawText(formatted, origin);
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

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FanCurveEditor editor)
        {
            if (editor.SelectedIndex >= (editor.Points?.Count ?? 0))
            {
                editor.SelectedIndex = 0;
            }

            editor.InvalidateVisual();
            editor.SelectedPointChanged?.Invoke(editor, EventArgs.Empty);
        }
    }

    private static void OnSelectedIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FanCurveEditor editor)
        {
            editor.InvalidateVisual();
            editor.SelectedPointChanged?.Invoke(editor, EventArgs.Empty);
        }
    }
}

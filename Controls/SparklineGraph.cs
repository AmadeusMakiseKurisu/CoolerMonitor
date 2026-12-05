using System.Windows;
using System.Windows.Media;

namespace CoolerMonitor.Controls;

public sealed class SparklineGraph : FrameworkElement
{
    public static readonly DependencyProperty StrokeBrushProperty =
        DependencyProperty.Register(
            nameof(StrokeBrush),
            typeof(Brush),
            typeof(SparklineGraph),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x66, 0xCC, 0xFF)), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush StrokeBrush
    {
        get => (Brush)GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    private readonly List<float> _values = new(160);
    private const int MaxPoints = 140;

    public void PushValue(float value)
    {
        _values.Add(value);
        if (_values.Count > MaxPoints)
        {
            _values.RemoveAt(0);
        }
        InvalidateVisual();
    }

    public void ClearValues()
    {
        _values.Clear();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 4 || h <= 4)
        {
            return;
        }

        // 微弱水平参考网格线，增强仪表质感
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(26, 148, 163, 184)), 1)
        {
            DashStyle = new DashStyle([3, 3], 0)
        };
        gridPen.Freeze();
        dc.DrawLine(gridPen, new Point(0, h * 0.32), new Point(w, h * 0.32));
        dc.DrawLine(gridPen, new Point(0, h * 0.72), new Point(w, h * 0.72));

        // 无足够样本点时仅保留参考线
        if (_values.Count < 2)
        {
            return;
        }

        float minVal = MathF.Min(30f, _values.Min() - 5f);
        float maxVal = MathF.Max(85f, _values.Max() + 5f);
        float span = MathF.Max(10f, maxVal - minVal);

        double padTop = 3;
        double padBottom = 3;
        double usableH = Math.Max(4, h - padTop - padBottom);
        double stepX = w / (MaxPoints - 1);
        double startX = w - (_values.Count - 1) * stepX;

        var points = new Point[_values.Count];
        for (int i = 0; i < _values.Count; i++)
        {
            double x = startX + i * stepX;
            double norm = (_values[i] - minVal) / span;
            double y = padTop + usableH * (1.0 - Math.Clamp(norm, 0.0, 1.0));
            points[i] = new Point(x, y);
        }

        // 折线几何
        var lineGeo = new StreamGeometry();
        using (StreamGeometryContext ctx = lineGeo.Open())
        {
            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
            ctx.PolyLineTo(points.Skip(1).ToList(), isStroked: true, isSmoothJoin: true);
        }
        lineGeo.Freeze();

        // 渐变填充区域几何
        var fillGeo = new StreamGeometry();
        using (StreamGeometryContext ctx = fillGeo.Open())
        {
            ctx.BeginFigure(new Point(points[0].X, h), isFilled: true, isClosed: true);
            ctx.LineTo(points[0], isStroked: false, isSmoothJoin: false);
            ctx.PolyLineTo(points.Skip(1).ToList(), isStroked: false, isSmoothJoin: true);
            ctx.LineTo(new Point(points[^1].X, h), isStroked: false, isSmoothJoin: false);
        }
        fillGeo.Freeze();

        Color baseColor = StrokeBrush is SolidColorBrush scb ? scb.Color : Color.FromRgb(0x66, 0xCC, 0xFF);
        var areaBrush = new LinearGradientBrush(
            Color.FromArgb(72, baseColor.R, baseColor.G, baseColor.B),
            Color.FromArgb(4, baseColor.R, baseColor.G, baseColor.B),
            new Point(0, 0),
            new Point(0, 1));
        areaBrush.Freeze();

        dc.DrawGeometry(areaBrush, null, fillGeo);

        var pen = new Pen(StrokeBrush, 1.8)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeo);

        // 最新点高亮圆点
        Point last = points[^1];
        dc.DrawEllipse(StrokeBrush, null, last, 2.8, 2.8);
    }
}

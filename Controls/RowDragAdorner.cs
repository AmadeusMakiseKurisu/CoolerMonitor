using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace CoolerMonitor.Controls;

/// <summary>
/// 拖动槽位行时的浮动快照：整行截图 + 高斯模糊 + 半透明，跟随鼠标。
/// </summary>
public sealed class RowDragAdorner : Adorner
{
    private readonly ImageBrush _brush;
    private readonly Size _rowSize;
    private Point _position;

    public RowDragAdorner(UIElement adornedElement, FrameworkElement row) : base(adornedElement)
    {
        IsHitTestVisible = false;
        Opacity = 0.88;

        var dpi = VisualTreeHelper.GetDpi(row);
        int pixelWidth = Math.Max(1, (int)Math.Ceiling(row.ActualWidth * dpi.DpiScaleX));
        int pixelHeight = Math.Max(1, (int)Math.Ceiling(row.ActualHeight * dpi.DpiScaleY));

        var bitmap = new RenderTargetBitmap(
            pixelWidth,
            pixelHeight,
            96 * dpi.DpiScaleX,
            96 * dpi.DpiScaleY,
            PixelFormats.Pbgra32);
        bitmap.Render(row);
        bitmap.Freeze();

        _brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill };
        _brush.Freeze();
        _rowSize = new Size(row.ActualWidth, row.ActualHeight);

        Effect = new BlurEffect
        {
            Radius = 4.5,
            KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
            RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance
        };
    }

    public void SetPosition(Point position)
    {
        _position = position;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        // 轻微投影，让整块浮起来
        var shadow = new SolidColorBrush(Color.FromArgb(55, 0, 0, 0));
        shadow.Freeze();
        dc.DrawRoundedRectangle(
            shadow,
            null,
            new Rect(_position.X + 3, _position.Y + 6, _rowSize.Width, _rowSize.Height),
            9,
            9);

        dc.DrawRoundedRectangle(_brush, null, new Rect(_position, _rowSize), 9, 9);
    }
}

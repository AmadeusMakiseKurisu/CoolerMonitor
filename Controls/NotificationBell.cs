using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CoolerMonitor.Controls;

/// <summary>
/// 标题栏铃铛按钮：矢量 Path 画的铃铛轮廓 + 未读红点。
/// 图标线条跟随按钮 Foreground；红点贴在铃铛轮廓右上角，带一圈卡片底色的描边。
/// 外观（32×28、悬停底色）交给 TitleBarButtonStyle。
/// </summary>
public sealed class NotificationBell : Button
{
    public static readonly DependencyProperty HasUnreadProperty = DependencyProperty.Register(
        nameof(HasUnread),
        typeof(bool),
        typeof(NotificationBell),
        new PropertyMetadata(false, OnHasUnreadChanged));

    private const string BellGeometryKey = "TitleBarBellGeometry";

    private static readonly Geometry FallbackBellGeometry = CreateFallbackGeometry();

    private readonly Ellipse _unreadDot;

    public NotificationBell()
    {
        var iconBox = new Grid
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = new Path
        {
            Data = ResolveGeometry(),
            IsHitTestVisible = false
        };

        // 统一使用标题栏图标样式：16×16 视觉框、1.4 像素圆头描边、颜色跟随按钮 Foreground。
        if (Application.Current?.TryFindResource("TitleBarIconPathStyle") is Style iconStyle)
        {
            icon.Style = iconStyle;
        }
        else
        {
            icon.Width = 16;
            icon.Height = 16;
            icon.Stretch = Stretch.None;
            icon.StrokeThickness = 1.4;
            icon.StrokeStartLineCap = PenLineCap.Round;
            icon.StrokeEndLineCap = PenLineCap.Round;
            icon.StrokeLineJoin = PenLineJoin.Round;
            icon.SetBinding(
                Shape.StrokeProperty,
                new Binding(nameof(Foreground))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
                });
        }

        _unreadDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -1, -1, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _unreadDot.SetResourceReference(Shape.StrokeProperty, "CardBackgroundBrush");

        iconBox.Children.Add(icon);
        iconBox.Children.Add(_unreadDot);
        Content = iconBox;
    }

    /// <summary>为真时右上角显示红色小圆点。</summary>
    public bool HasUnread
    {
        get => (bool)GetValue(HasUnreadProperty);
        set => SetValue(HasUnreadProperty, value);
    }

    private static void OnHasUnreadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NotificationBell bell)
        {
            bell._unreadDot.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static Geometry ResolveGeometry()
    {
        if (Application.Current?.TryFindResource(BellGeometryKey) is Geometry geometry)
        {
            return geometry;
        }

        return FallbackBellGeometry;
    }

    private static Geometry CreateFallbackGeometry()
    {
        // 与 Themes/Controls.xaml 里的 TitleBarBellGeometry 保持一致（16×16 设计框）。
        Geometry geometry = Geometry.Parse(
            "M 2.175,10.217 A 0.667,0.667 0 0 0 2.667,11.333 H 13.333 " +
            "A 0.667,0.667 0 0 0 13.826,10.218 C 12.94,9.304 12,8.333 12,5.333 " +
            "A 4,4 0 0 0 4,5.333 C 4,8.332 3.059,9.304 2.175,10.217 " +
            "M 6.845,13.6 A 1.333,1.333 0 0 0 9.154,13.6");
        geometry.Freeze();
        return geometry;
    }
}

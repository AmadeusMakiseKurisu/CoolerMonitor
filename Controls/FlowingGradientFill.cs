using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace CoolerMonitor.Controls;

/// <summary>
/// 流动渐变的全局开关：由设置页的「风速条动效」统一控制，
/// 最小化 / 收托盘由各部件自行按窗口状态挂起，不需要额外调整这里。
/// </summary>
public static class FlowingGradientAnimation
{
    private static bool _isEnabled = true;

    /// <summary>true 时所有可见的流动填充持续流动；false 时全部停在静止渐变上。</summary>
    public static bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            IsEnabledChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static event EventHandler? IsEnabledChanged;
}

/// <summary>
/// 由主题强调色派生 5 个蓝系邻近色（色相左右各约 26°，饱和度/亮度轻微起伏），
/// 组成一条可无缝循环的横向渐变。SmartSpeedBar 与预设风速滑杆（FlowingSliderStyle）的填充共用这套配色。
/// </summary>
internal static class FlowingAccentPalette
{
    public const double FlowPeriodSeconds = 2.4;

    private static readonly double[] HueOffsets = [-26, -13, 0, 13, 26];
    private static readonly double[] SaturationScales = [1.05, 0.98, 1.0, 1.04, 1.02];
    private static readonly double[] ValueScales = [0.95, 1.0, 1.03, 0.98, 1.0];

    /// <summary>按主题色派生 5 个邻近色；首尾相接用于 Repeat 无缝循环。</summary>
    public static Color[] Derive(Color baseColor)
    {
        var colors = new Color[HueOffsets.Length];
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = ShiftHsv(baseColor, HueOffsets[i], SaturationScales[i], ValueScales[i]);
        }

        return colors;
    }

    private static Color ShiftHsv(Color color, double hueDegrees, double saturationScale, double valueScale)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        double hue;
        if (delta < 1e-6)
        {
            hue = 0;
        }
        else if (max == r)
        {
            hue = 60 * (((g - b) / delta) % 6);
        }
        else if (max == g)
        {
            hue = 60 * ((b - r) / delta + 2);
        }
        else
        {
            hue = 60 * ((r - g) / delta + 4);
        }

        if (hue < 0)
        {
            hue += 360;
        }

        double saturation = max <= 0 ? 0 : delta / max;
        double value = max;

        hue = (hue + hueDegrees) % 360;
        if (hue < 0)
        {
            hue += 360;
        }

        saturation = Math.Clamp(saturation * saturationScale, 0, 1);
        value = Math.Clamp(value * valueScale, 0, 1);

        double c = value * saturation;
        double x = c * (1 - Math.Abs(hue / 60.0 % 2 - 1));
        double m = value - c;
        double r1;
        double g1;
        double b1;
        switch ((int)Math.Floor(hue / 60.0) % 6)
        {
            case 0:
                (r1, g1, b1) = (c, x, 0);
                break;
            case 1:
                (r1, g1, b1) = (x, c, 0);
                break;
            case 2:
                (r1, g1, b1) = (0, c, x);
                break;
            case 3:
                (r1, g1, b1) = (0, x, c);
                break;
            case 4:
                (r1, g1, b1) = (x, 0, c);
                break;
            default:
                (r1, g1, b1) = (c, 0, x);
                break;
        }

        return Color.FromRgb(
            (byte)Math.Round(Math.Clamp(r1 + m, 0, 1) * 255),
            (byte)Math.Round(Math.Clamp(g1 + m, 0, 1) * 255),
            (byte)Math.Round(Math.Clamp(b1 + m, 0, 1) * 255));
    }
}

/// <summary>
/// 可复用的流动渐变画刷：画刷与色标只在首次使用时创建，之后每帧只更新平移偏移
/// （主题色或宽度变化时才改色标 / 终点），动画期间不再新建托管对象，避免 GC 卡顿。
/// </summary>
internal sealed class FlowingAccentBrush
{
    private readonly LinearGradientBrush _brush;
    private readonly TranslateTransform _shift = new();
    private Color _accent;
    private double _width;
    private bool _stopsReady;

    public FlowingAccentBrush()
    {
        _brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Repeat,
            Transform = _shift
        };
    }

    /// <summary>渲染用的画刷实例；保持未冻结，允许每帧改偏移。</summary>
    public Brush Brush => _brush;

    /// <summary>每帧调用：phase 为 0..1（可超出，内部回绕）的周期内相位，偏移让色标持续向右流动。</summary>
    public void Update(Color accent, double width, double phase)
    {
        if (!_stopsReady || accent != _accent)
        {
            // 主题强调色变化（含首次使用）时才重建色标
            _accent = accent;
            _stopsReady = true;
            ApplyStops();
        }

        if (Math.Abs(width - _width) >= 0.5)
        {
            // 终点 X 即渐变周期的像素长度，跟随实际宽度
            _width = Math.Max(1.0, width);
            _brush.EndPoint = new Point(_width, 0.5);
        }

        double wrapped = phase - Math.Floor(phase);
        _shift.X = wrapped * _width;
    }

    private void ApplyStops()
    {
        _brush.GradientStops.Clear();
        Color[] colors = FlowingAccentPalette.Derive(_accent);
        for (int i = 0; i < colors.Length; i++)
        {
            _brush.GradientStops.Add(new GradientStop(colors[i], i / (double)colors.Length));
        }

        // 收尾回到首色，Repeat 循环处没有断色
        _brush.GradientStops.Add(new GradientStop(colors[0], 1.0));
    }
}

/// <summary>
/// 滑杆已填充部分的流动渐变填充：铺满自身范围、高度通常为 4 像素的圆角条。
/// 只在可见、窗口未最小化、动效开启且全局开关打开时订阅渲染事件，否则一帧都不订阅。
/// 渲染用的画刷与色标只建一次，每帧只更新流动偏移，不新建托管对象。
/// </summary>
public sealed class FlowingGradientFill : FrameworkElement
{
    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsAnimationEnabledProperty = DependencyProperty.Register(
        nameof(IsAnimationEnabled),
        typeof(bool),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnAnimationSettingChanged));

    private static readonly Color FallbackAccent = Color.FromRgb(0x66, 0xCC, 0xFF);

    private readonly Stopwatch _clock = new();
    private readonly FlowingAccentBrush _fillBrush = new();
    private Window? _window;
    private bool _isAnimating;

    public FlowingGradientFill()
    {
        SetResourceReference(AccentBrushProperty, "AccentBrush");

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateAnimationSubscription();
    }

    /// <summary>配色来源，通常由模板绑定到滑杆填充的 Background（主题强调色）。</summary>
    public Brush? AccentBrush
    {
        get => (Brush?)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    /// <summary>单实例动效开关，默认开启；整体开关见 FlowingGradientAnimation.IsEnabled。</summary>
    public bool IsAnimationEnabled
    {
        get => (bool)GetValue(IsAnimationEnabledProperty);
        set => SetValue(IsAnimationEnabledProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0.5 || height <= 0.5)
        {
            return;
        }

        Color accent = AccentBrush is SolidColorBrush solid ? solid.Color : FallbackAccent;
        double phase = _isAnimating
            ? _clock.Elapsed.TotalSeconds % FlowingAccentPalette.FlowPeriodSeconds / FlowingAccentPalette.FlowPeriodSeconds
            : 0.0;

        // 画刷与色标已复用，这里只更新流动偏移（必要时改终点 / 色标）
        _fillBrush.Update(accent, width, phase);
        double radius = Math.Min(2.0, height / 2);
        dc.DrawRoundedRectangle(_fillBrush.Brush, null, new Rect(0, 0, width, height), radius, radius);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Window? owner = Window.GetWindow(this);
        if (!ReferenceEquals(_window, owner))
        {
            DetachWindow();
            _window = owner;
            if (_window is not null)
            {
                _window.StateChanged += OnWindowStateChanged;
                _window.IsVisibleChanged += OnWindowVisibilityChanged;
            }
        }

        FlowingGradientAnimation.IsEnabledChanged -= OnGlobalAnimationChanged;
        FlowingGradientAnimation.IsEnabledChanged += OnGlobalAnimationChanged;
        UpdateAnimationSubscription();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        FlowingGradientAnimation.IsEnabledChanged -= OnGlobalAnimationChanged;
        DetachWindow();
        UpdateAnimationSubscription();
    }

    private void DetachWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.StateChanged -= OnWindowStateChanged;
        _window.IsVisibleChanged -= OnWindowVisibilityChanged;
        _window = null;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateAnimationSubscription();
    }

    private void OnWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateAnimationSubscription();
    }

    private void OnGlobalAnimationChanged(object? sender, EventArgs e)
    {
        UpdateAnimationSubscription();
    }

    private static void OnAnimationSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((FlowingGradientFill)d).UpdateAnimationSubscription();
    }

    private void UpdateAnimationSubscription()
    {
        Window? owner = _window ?? Window.GetWindow(this);
        bool windowReady = owner is null || (owner.IsVisible && owner.WindowState != WindowState.Minimized);
        bool shouldAnimate = IsLoaded && IsVisible && IsAnimationEnabled
            && FlowingGradientAnimation.IsEnabled && windowReady;

        if (shouldAnimate == _isAnimating)
        {
            return;
        }

        _isAnimating = shouldAnimate;
        if (shouldAnimate)
        {
            _clock.Restart();
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _clock.Stop();
            InvalidateVisual();
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        InvalidateVisual();
    }
}

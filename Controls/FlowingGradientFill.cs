using System.Windows;
using System.Windows.Media;

namespace CoolerMonitor.Controls;

/// <summary>
/// 流动渐变的全局开关：由设置页的「风速条动效」统一控制，
/// 最小化 / 收托盘由各部件自行按窗口状态挂起，不需要额外调整这里。
/// <see cref="IsDimmed"/> 是离线 / 暂停时的“冻结 + 降饱和”总标记（计划 1.5）：
/// 置真后两条风速条都停止动效并按 S×0.12、L×0.70 取色。
/// <see cref="IsSuspended"/> 是更早的“纯色”总标记（计划 1.4）：置真后两条风速条画固定相位的纯色、
/// 不订阅渲染事件，与降饱和正交——离线 / 暂停 / 从未连接都置真。
/// </summary>
public static class FlowingGradientAnimation
{
    private static bool _isEnabled = true;
    private static bool _isDimmed;
    private static bool _isSuspended;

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

    /// <summary>true 时两条风速条统一降饱和并停止动效（离线 / 暂停的冻结表现）。</summary>
    public static bool IsDimmed
    {
        get => _isDimmed;
        set
        {
            if (_isDimmed == value)
            {
                return;
            }

            _isDimmed = value;
            IsDimmedChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static event EventHandler? IsEnabledChanged;

    public static event EventHandler? IsDimmedChanged;

    /// <summary>
    /// true 时两条风速条都画纯色、不流动（离线 / 暂停 / 从未连接，计划 1.4）。
    /// 与 <see cref="IsDimmed"/> 正交：suspend 决定纯色 + 停动效，dim 决定取色是否降饱和。
    /// </summary>
    public static bool IsSuspended
    {
        get => _isSuspended;
        set
        {
            if (_isSuspended == value)
            {
                return;
            }

            _isSuspended = value;
            IsSuspendedChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static event EventHandler? IsSuspendedChanged;
}

/// <summary>
/// 整条风速条的覆盖层（计划 1.4 / 1.2）：预设风速滑杆的模板用 IsHitTestVisible=False 的全宽覆盖层
/// 画出 4px 轨道、整条流动渐变填充、缠绕线与滑块，点击仍穿透到 Track / Thumb。
/// 与智能条共用 <see cref="SpeedFlowPainter"/>，同一占空比下颜色完全一致。
/// 只在可见、窗口未最小化、动效开启且未降饱和时订阅渲染事件，渲染资源全部复用。
/// </summary>
public sealed class FlowingGradientFill : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum),
        typeof(double),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowLinesProperty = DependencyProperty.Register(
        nameof(ShowLines),
        typeof(bool),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillOpacityProperty = DependencyProperty.Register(
        nameof(FillOpacity),
        typeof(double),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(
            SpeedFlowPalette.PresetFillOpacity,
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThumbStrokeBrushProperty = DependencyProperty.Register(
        nameof(ThumbStrokeBrush),
        typeof(Brush),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsAnimationEnabledProperty = DependencyProperty.Register(
        nameof(IsAnimationEnabled),
        typeof(bool),
        typeof(FlowingGradientFill),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnAnimationSettingChanged));

    private static readonly Brush FallbackTrackBrush = CreateFrozenBrush(0x27, 0x31, 0x45);
    private static readonly Brush FallbackThumbStrokeBrush = CreateFrozenBrush(0x1B, 0x21, 0x2E);

    private readonly SpeedFlowPainter _painter = new();
    private Window? _window;
    private bool _isAnimating;
    private double _lastNowSeconds;      // 停动效时沿用上一帧相位，冻结瞬间颜色不跳

    public FlowingGradientFill()
    {
        SetResourceReference(TrackBrushProperty, "TrackBackgroundBrush");
        SetResourceReference(ThumbStrokeBrushProperty, "CardBackgroundBrush");

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateAnimationSubscription();
    }

    /// <summary>滑杆当前值（模板绑定 Slider.Value）。</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>滑杆最小值，用来换算填充比例。</summary>
    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    /// <summary>滑杆最大值，用来换算填充比例。</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>是否画 3 条绕行线；预设风速条固定为 false，只保留整条渐变与滑块取色。</summary>
    public bool ShowLines
    {
        get => (bool)GetValue(ShowLinesProperty);
        set => SetValue(ShowLinesProperty, value);
    }

    /// <summary>填充不透明度：预设条 1.0，智能条由 SmartSpeedBar 自己传 0.6。</summary>
    public double FillOpacity
    {
        get => (double)GetValue(FillOpacityProperty);
        set => SetValue(FillOpacityProperty, value);
    }

    public Brush? TrackBrush
    {
        get => (Brush?)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    /// <summary>滑块描边用的卡片底色，与滑杆模板里的圆点描边一致。</summary>
    public Brush? ThumbStrokeBrush
    {
        get => (Brush?)GetValue(ThumbStrokeBrushProperty);
        set => SetValue(ThumbStrokeBrushProperty, value);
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

        double range = Maximum - Minimum;
        double percent = range > 0
            ? Math.Clamp((Value - Minimum) / range, 0.0, 1.0) * 100.0
            : 0.0;

        // 画序：后段 run → 轨道 → 填充 → 前段 run → 滑块
        // 相位用共享时钟：与智能条在同一占空比下取到完全相同的流动色
        _painter.Paint(
            dc,
            width,
            height,
            percent,
            _isAnimating ? SpeedFlowPalette.NowSeconds : _lastNowSeconds,
            FlowingGradientAnimation.IsDimmed,
            FlowingGradientAnimation.IsSuspended,
            ShowLines && _isAnimating,
            1.0,
            FillOpacity,
            TrackBrush ?? FallbackTrackBrush,
            ThumbStrokeBrush ?? FallbackThumbStrokeBrush);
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
        FlowingGradientAnimation.IsDimmedChanged -= OnDimChanged;
        FlowingGradientAnimation.IsDimmedChanged += OnDimChanged;
        FlowingGradientAnimation.IsSuspendedChanged -= OnSuspendedChanged;
        FlowingGradientAnimation.IsSuspendedChanged += OnSuspendedChanged;
        UpdateAnimationSubscription();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        FlowingGradientAnimation.IsEnabledChanged -= OnGlobalAnimationChanged;
        FlowingGradientAnimation.IsDimmedChanged -= OnDimChanged;
        FlowingGradientAnimation.IsSuspendedChanged -= OnSuspendedChanged;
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

    private void OnWindowVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateAnimationSubscription();
    }

    private void OnGlobalAnimationChanged(object? sender, EventArgs e)
    {
        UpdateAnimationSubscription();
    }

    private void OnDimChanged(object? sender, EventArgs e)
    {
        // 降饱和会换一套色标，即使订阅状态没变也要重绘一帧
        UpdateAnimationSubscription();
        InvalidateVisual();
    }

    private void OnSuspendedChanged(object? sender, EventArgs e)
    {
        // 纯色 / 流动切换也只改绘制方式，值没变也要重绘一帧
        UpdateAnimationSubscription();
        InvalidateVisual();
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
            && FlowingGradientAnimation.IsEnabled && !FlowingGradientAnimation.IsDimmed
            && !FlowingGradientAnimation.IsSuspended && windowReady;

        if (shouldAnimate == _isAnimating)
        {
            return;
        }

        _isAnimating = shouldAnimate;
        if (shouldAnimate)
        {
            // 相位直接接共享时钟；停止时保留 _lastNowSeconds，所以重新开始不会从 0 跳相位
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            InvalidateVisual();
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        _lastNowSeconds = SpeedFlowPalette.NowSeconds;
        InvalidateVisual();
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace CoolerMonitor.Controls;

/// <summary>
/// 只读风速条：轨道 4 像素、末端 14 像素圆点，风格与 FluentSliderStyle 对齐（计划 1.1–1.3）。
/// 填充是用 <see cref="SpeedFlowPainter"/> 绘制的整条流动渐变（智能条 60% 不透明度），
/// 智能生效时再叠 3 条按深度分前后段、按 run 分别描边的绕行线。
/// 只在可见、窗口未最小化、动效开启且未降饱和 / 未挂起时订阅渲染事件。
/// 离线 / 暂停 / 从未连接时（<see cref="FlowingGradientAnimation.IsSuspended"/>）画纯色、无缠绕线。
/// 画刷、画笔、折点与 run 集合复用，色标原地改色；折线形状每帧变化，StreamGeometry 每帧重写
/// （WPF 每次 Open 会创建绘制上下文对象，见 SpeedFlowPainter 的说明）。
/// </summary>
public sealed class SmartSpeedBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(SmartSpeedBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender,
            null,
            CoerceValue));

    public static readonly DependencyProperty IsSmartActiveProperty = DependencyProperty.Register(
        nameof(IsSmartActive),
        typeof(bool),
        typeof(SmartSpeedBar),
        new FrameworkPropertyMetadata(
            false,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnSmartActiveChanged));

    public static readonly DependencyProperty IsAnimationEnabledProperty = DependencyProperty.Register(
        nameof(IsAnimationEnabled),
        typeof(bool),
        typeof(SmartSpeedBar),
        new FrameworkPropertyMetadata(
            true,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnAnimationSettingChanged));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(SmartSpeedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>圆点描边用的卡片底色（与 FluentSliderStyle 的滑块描边一致），内部使用。</summary>
    private static readonly DependencyProperty ThumbStrokeBrushProperty = DependencyProperty.Register(
        nameof(ThumbStrokeBrush),
        typeof(Brush),
        typeof(SmartSpeedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush FallbackTrackBrush = CreateFrozenBrush(0x27, 0x31, 0x45);
    private static readonly Brush FallbackThumbStrokeBrush = CreateFrozenBrush(0x1B, 0x21, 0x2E);

    private const double ExtendSeconds = 0.45;
    private const double SpiralFadeSeconds = 0.5;

    private readonly Stopwatch _clock = new();
    private readonly SpeedFlowPainter _painter = new();
    private bool _isAnimating;
    private bool _isExtending;
    private bool _pendingEntry;
    private double _displayValue;
    private double _extendStartSeconds;
    private double _spiralOpacity;
    private double _spiralFadeFrom;
    private double _spiralFadeStartSeconds;
    private double _lastTickSeconds;
    private double _lastNowSeconds;      // 停动效 / 降饱和时沿用上一帧相位，冻结瞬间曲线不跳相位
    private Window? _window;

    public SmartSpeedBar()
    {
        // 与现有滑杆行等高
        Height = 22;

        // 主题切换时画刷跟着资源字典走，不在代码里写死主题色
        SetResourceReference(TrackBrushProperty, "TrackBackgroundBrush");
        SetResourceReference(ThumbStrokeBrushProperty, "CardBackgroundBrush");

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateAnimationSubscription();
    }

    /// <summary>当前风速 0 到 100。</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>智能调节是否正在运行：为真时显示缠绕线，并在刚变真时从 0 伸展开。</summary>
    public bool IsSmartActive
    {
        get => (bool)GetValue(IsSmartActiveProperty);
        set => SetValue(IsSmartActiveProperty, value);
    }

    /// <summary>设置页的「风速条动效」开关，默认开启；关闭时渐变静止、缠绕线不绘制。</summary>
    public bool IsAnimationEnabled
    {
        get => (bool)GetValue(IsAnimationEnabledProperty);
        set => SetValue(IsAnimationEnabledProperty, value);
    }

    public Brush? TrackBrush
    {
        get => (Brush?)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    private Brush? ThumbStrokeBrush
    {
        get => (Brush?)GetValue(ThumbStrokeBrushProperty);
        set => SetValue(ThumbStrokeBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 8 || height < 6)
        {
            return;
        }

        double display = _isAnimating ? _displayValue : ClampValue(Value);
        // 相位用共享时钟：与预设条在同一占空比下取到完全相同的流动色
        double now = _isAnimating ? SpeedFlowPalette.NowSeconds : _lastNowSeconds;
        // 关闭智能后 _spiralOpacity 会在 0.5 秒内降到 0，这里不能再用 IsSmartActive 提前截断
        double spiralOpacity = _isAnimating ? _spiralOpacity : 0.0;

        // 画序：后段 run → 轨道 → 填充 → 前段 run → 滑块（由内核统一执行）
        _painter.Paint(
            dc,
            width,
            height,
            display,
            now,
            FlowingGradientAnimation.IsDimmed,
            FlowingGradientAnimation.IsSuspended,
            spiralOpacity > 0.01,
            spiralOpacity,
            SpeedFlowPalette.SmartFillOpacity,
            TrackBrush ?? FallbackTrackBrush,
            ThumbStrokeBrush ?? FallbackThumbStrokeBrush);
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastTickSeconds;
        _lastTickSeconds = now;
        _lastNowSeconds = SpeedFlowPalette.NowSeconds;
        if (dt <= 0)
        {
            dt = 1.0 / 60.0;
        }
        else if (dt > 0.1)
        {
            dt = 0.1;
        }

        if (_isExtending)
        {
            // 智能刚打开：从 0 按缓出曲线伸展到当前值
            double progress = Math.Clamp((now - _extendStartSeconds) / ExtendSeconds, 0.0, 1.0);
            _displayValue = ClampValue(Value) * EaseOut(progress);
            if (progress >= 1.0)
            {
                _isExtending = false;
                _displayValue = ClampValue(Value);
            }
        }
        else
        {
            // 其余时候每拍缓动到实际值，不跳变
            double target = ClampValue(Value);
            _displayValue += (target - _displayValue) * (1.0 - Math.Exp(-dt / 0.10));
            if (Math.Abs(target - _displayValue) < 0.05)
            {
                _displayValue = target;
            }
        }

        double spiralTarget = IsSmartActive ? 1.0 : 0.0;
        double fadeProgress = Math.Clamp((now - _spiralFadeStartSeconds) / SpiralFadeSeconds, 0.0, 1.0);
        _spiralOpacity = _spiralFadeFrom + (spiralTarget - _spiralFadeFrom) * EaseInOut(fadeProgress);

        InvalidateVisual();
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
        if (FlowingGradientAnimation.IsEnabled)
        {
            // 动效从关闭变为开启时直接同步当前值，不重播伸展
            _pendingEntry = false;
        }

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

    private static void OnSmartActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((SmartSpeedBar)d).HandleSmartActiveChanged((bool)e.NewValue);
    }

    private void HandleSmartActiveChanged(bool active)
    {
        if (_isAnimating)
        {
            double now = _clock.Elapsed.TotalSeconds;
            _spiralFadeFrom = _spiralOpacity;
            _spiralFadeStartSeconds = now;
            _pendingEntry = false;

            if (active && !FlowingGradientAnimation.IsDimmed)
            {
                _displayValue = 0;
                _isExtending = true;
                _extendStartSeconds = now;
            }
            else
            {
                // 关闭智能 / 降饱和：条停在当前值，缠绕线淡出
                _isExtending = false;
                _displayValue = ClampValue(Value);
            }
        }
        else
        {
            // 不可见 / 被挂起 / 降饱和时先记住一次入场动画，等真正开始渲染时再播放。
            // 离线/暂停（IsSuspended）不记入场动画：恢复连接时条应直接显示当前值，不从 0 伸展。
            _pendingEntry = active && IsAnimationEnabled && FlowingGradientAnimation.IsEnabled
                            && !FlowingGradientAnimation.IsDimmed && !FlowingGradientAnimation.IsSuspended;
            _isExtending = false;
            _displayValue = _pendingEntry ? 0 : ClampValue(Value);
            _spiralOpacity = 0;
            _spiralFadeFrom = 0;
            _spiralFadeStartSeconds = 0;
        }

        InvalidateVisual();
    }

    private static void OnAnimationSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (SmartSpeedBar)d;
        // 动效从关到开时显示值直接同步成当前值，不重播伸展
        bar._pendingEntry = false;
        bar.UpdateAnimationSubscription();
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
            _clock.Restart();
            _lastTickSeconds = 0;
            // 相位接共享时钟，_lastNowSeconds 保留停止时的值，冻结 / 恢复都不跳相位

            if (_pendingEntry)
            {
                _pendingEntry = false;
                _displayValue = 0;
                _isExtending = true;
                _extendStartSeconds = 0;
                _spiralOpacity = 0;
                _spiralFadeFrom = 0;
                _spiralFadeStartSeconds = 0;
            }
            else
            {
                _isExtending = false;
                _displayValue = ClampValue(Value);
                _spiralOpacity = IsSmartActive ? 1.0 : 0.0;
                _spiralFadeFrom = _spiralOpacity;
                _spiralFadeStartSeconds = 0;
            }

            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _clock.Stop();
            _pendingEntry = false;
            _isExtending = false;
            _displayValue = ClampValue(Value);
            _spiralOpacity = 0;
            _spiralFadeFrom = 0;
            _spiralFadeStartSeconds = 0;
        }

        InvalidateVisual();
    }

    private static double ClampValue(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 0.0;
        }

        return Math.Clamp(value, 0.0, 100.0);
    }

    private static double EaseOut(double progress)
    {
        double inverse = 1.0 - progress;
        return 1.0 - inverse * inverse * inverse;
    }

    private static double EaseInOut(double progress)
    {
        return progress < 0.5
            ? 2.0 * progress * progress
            : 1.0 - Math.Pow(-2.0 * progress + 2.0, 2) / 2.0;
    }

    private static object CoerceValue(DependencyObject d, object baseValue)
    {
        double value = (double)baseValue;
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 0.0;
        }

        return Math.Clamp(value, 0.0, 100.0);
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

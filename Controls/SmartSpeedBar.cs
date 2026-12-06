using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace CoolerMonitor.Controls;

/// <summary>
/// 只读风速条：轨道 4 像素、末端 14 像素圆点，风格与 FluentSliderStyle 对齐。
/// 填充是沿条流动的主题色邻近渐变；智能生效时再叠 3 条绕柱面缠绕的彩色细线。
/// 只在可见、窗口未最小化、动效开启时订阅渲染事件。
/// 渲染用的画刷、画笔、几何与折点集合全部复用，每帧只改偏移或重填内容，不新建托管对象。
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

    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(
        nameof(BarBrush),
        typeof(Brush),
        typeof(SmartSpeedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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

    private static readonly Brush FallbackBarBrush = CreateFrozenBrush(0x66, 0xCC, 0xFF);
    private static readonly Brush FallbackTrackBrush = CreateFrozenBrush(0x27, 0x31, 0x45);
    private static readonly Brush FallbackThumbStrokeBrush = CreateFrozenBrush(0x1B, 0x21, 0x2E);
    private static readonly Color FallbackAccent = Color.FromRgb(0x66, 0xCC, 0xFF);

    private static readonly Color SpiralTeal = Color.FromRgb(0x5E, 0xEA, 0xD4);
    private static readonly Color SpiralViolet = Color.FromRgb(0xA7, 0x8B, 0xFA);
    private static readonly Color SpiralPink = Color.FromRgb(0xF4, 0x72, 0xB6);

    private const double TrackHeight = 4;
    private const double ThumbSize = 14;
    private const double ExtendSeconds = 0.45;
    private const double SpiralFadeSeconds = 0.5;
    private const double SpiralRotateSeconds = 1.6;
    private const double SpiralRadius = 7.0;
    private const double SpiralFullTurns = 3.0;
    private const double SpiralSampleStep = 3.5;
    private const double SpiralStartX = 1.5;
    private const double SpiralColorSpeed = 0.22;
    private const int SpiralLineCount = 3;
    private const int SpiralColorStops = 24;

    private readonly Stopwatch _clock = new();
    private bool _isAnimating;
    private bool _isExtending;
    private bool _pendingEntry;
    private double _displayValue;
    private double _extendStartSeconds;
    private double _spiralOpacity;
    private double _spiralFadeFrom;
    private double _spiralFadeStartSeconds;
    private double _lastTickSeconds;
    private Window? _window;

    // 复用的绘制资源：画刷 / 画笔 / 几何 / 折点集合只建一次，动画时每帧只改偏移或重填内容
    private readonly FlowingAccentBrush _fillBrush = new();
    private readonly Pen _thumbPen = new(FallbackThumbStrokeBrush, 2);
    private readonly SpiralLineResources[] _spiralLines = new SpiralLineResources[SpiralLineCount];
    private double _spiralSpan;

    public SmartSpeedBar()
    {
        // 与现有滑杆行等高
        Height = 22;

        // 主题切换时画刷跟着资源字典走，不在代码里写死主题色
        SetResourceReference(BarBrushProperty, "AccentBrush");
        SetResourceReference(TrackBrushProperty, "TrackBackgroundBrush");
        SetResourceReference(ThumbStrokeBrushProperty, "CardBackgroundBrush");

        // 每条缠绕线一套可复用资源：共享平移偏移，光晕 / 芯线 / 背线各一套画刷和画笔
        for (int line = 0; line < SpiralLineCount; line++)
        {
            _spiralLines[line] = new SpiralLineResources(line);
        }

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

    public Brush? BarBrush
    {
        get => (Brush?)GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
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

        double radius = ThumbSize / 2;
        double usable = Math.Max(0, width - ThumbSize);
        double display = _isAnimating ? _displayValue : ClampValue(Value);
        double ratio = Math.Clamp(display, 0.0, 100.0) / 100.0;
        double centerY = height / 2;
        double thumbX = radius + usable * ratio;
        double trackTop = centerY - TrackHeight / 2;

        Brush bar = BarBrush ?? FallbackBarBrush;
        Brush track = TrackBrush ?? FallbackTrackBrush;

        double now = _isAnimating ? _clock.Elapsed.TotalSeconds : 0.0;
        // 关闭智能后 _spiralOpacity 会在 0.5 秒内降到 0，这里不能再用 IsSmartActive 提前截断
        double spiralOpacity = _isAnimating ? _spiralOpacity : 0.0;
        bool drawSpiral = spiralOpacity > 0.01 && thumbX - SpiralStartX >= 4.0;

        // 缠绕线可见时先重建复用缓冲：折点、几何与画刷偏移，前后两半共用一份采样
        if (drawSpiral)
        {
            UpdateSpiralScene(thumbX, centerY, now);
        }

        // 柱面后方的线段先画，会被轨道与填充盖住一部分
        if (drawSpiral)
        {
            DrawSpiralPass(dc, spiralOpacity, front: false);
        }

        dc.DrawRoundedRectangle(track, null, new Rect(0, trackTop, width, TrackHeight), 2, 2);

        if (thumbX > 0.5)
        {
            // 填充渐变与预设风速滑杆共用同一套配色，宽度取已填充长度
            Color accent = bar is SolidColorBrush solid ? solid.Color : FallbackAccent;
            double fillWidth = Math.Max(1.0, Math.Min(thumbX, width));
            double phase = now % FlowingAccentPalette.FlowPeriodSeconds / FlowingAccentPalette.FlowPeriodSeconds;
            _fillBrush.Update(accent, fillWidth, phase);
            dc.DrawRoundedRectangle(_fillBrush.Brush, null, new Rect(0, trackTop, fillWidth, TrackHeight), 2, 2);
        }

        // 柱面前方的线段压在条上，末端的圆点再盖在最上层
        if (drawSpiral)
        {
            DrawSpiralPass(dc, spiralOpacity, front: true);
        }

        Brush stroke = ThumbStrokeBrush ?? FallbackThumbStrokeBrush;
        if (!ReferenceEquals(_thumbPen.Brush, stroke))
        {
            // 主题切换时只换画笔引用的画刷，画笔本身一直复用
            _thumbPen.Brush = stroke;
        }

        dc.DrawEllipse(bar, _thumbPen, new Point(thumbX, centerY), radius - 1, radius - 1);
    }

    /// <summary>
    /// 每帧重建缠绕线的绘制数据：折点与几何写进各线的复用缓冲，
    /// 画刷只更新平移偏移（长度变化时才改终点），前后两半共用一份采样。
    /// </summary>
    private void UpdateSpiralScene(double endX, double centerY, double now)
    {
        double length = endX - SpiralStartX;
        UpdateSpiralBrushes(length, now);

        double fullLength = Math.Max(1.0, ActualWidth - ThumbSize);
        double turns = SpiralFullTurns * Math.Clamp(length / fullLength, 0.0, 1.0);
        double timeAngle = now * Math.Tau / SpiralRotateSeconds;
        int steps = Math.Max(2, (int)Math.Ceiling(length / SpiralSampleStep));

        for (int line = 0; line < SpiralLineCount; line++)
        {
            SpiralLineResources scene = _spiralLines[line];
            BuildSpiralLine(scene, length, centerY, turns, timeAngle, steps);
            RebuildSpiralGeometry(scene.BackGeometry, scene.Points, scene.BackRuns);
            RebuildSpiralGeometry(scene.FrontGeometry, scene.Points, scene.FrontRuns);
        }
    }

    /// <summary>更新缠绕线画刷：每帧只改平移偏移，长度变化时才改渐变终点。</summary>
    private void UpdateSpiralBrushes(double length, double now)
    {
        double span = Math.Max(1.0, length);
        if (Math.Abs(span - _spiralSpan) >= 0.5)
        {
            // 终点 X 决定颜色循环的波长（铺满当前已填充长度）
            _spiralSpan = span;
            for (int line = 0; line < SpiralLineCount; line++)
            {
                _spiralLines[line].SetSpan(SpiralStartX + span);
            }
        }

        for (int line = 0; line < SpiralLineCount; line++)
        {
            // 第 k 条线的颜色相位落后 k/3 个周期；三条线颜色速度相同，保证同一位置永远不同色
            double offset = (now * SpiralColorSpeed + line / (double)SpiralLineCount) % 1.0;
            _spiralLines[line].Shift.X = SpiralStartX + offset * span;
        }
    }

    /// <summary>
    /// 采样一条缠绕线：x 处角度 = 2π·圈数·u + 时间项 + k·2π/3，
    /// y = 中心 + R·sin(角度)，深度 = cos(角度)；按余弦零点拆段，前后共用交点，
    /// 折点与分段区间写进复用集合，每帧 Clear 后重填，不分批新建。
    /// </summary>
    private static void BuildSpiralLine(
        SpiralLineResources scene,
        double length,
        double centerY,
        double turns,
        double timeAngle,
        int steps)
    {
        List<Point> points = scene.Points;
        List<(int Start, int Count)> frontRuns = scene.FrontRuns;
        List<(int Start, int Count)> backRuns = scene.BackRuns;
        points.Clear();
        frontRuns.Clear();
        backRuns.Clear();

        double angleOffset = scene.Line * Math.Tau / SpiralLineCount;
        double previousAngle = angleOffset - timeAngle;
        double previousDepth = Math.Cos(previousAngle);
        double previousX = SpiralStartX;
        double previousY = centerY + Math.Sin(previousAngle) * SpiralRadius;
        bool runIsFront = previousDepth >= 0;
        int runStart = 0;
        points.Add(new Point(previousX, previousY));

        for (int i = 1; i <= steps; i++)
        {
            double u = i / (double)steps;
            double x = SpiralStartX + length * u;
            double angle = u * Math.Tau * turns + angleOffset - timeAngle;
            double depth = Math.Cos(angle);
            double y = centerY + Math.Sin(angle) * SpiralRadius;

            if ((depth >= 0) == runIsFront)
            {
                points.Add(new Point(x, y));
            }
            else
            {
                // 在余弦零点处拆分：前后两段共用同一个交点，接缝处不会断开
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

    /// <summary>把一条线的所有连续折线段写进复用的 StreamGeometry（每段一个 figure），每帧整体重写。</summary>
    private static void RebuildSpiralGeometry(StreamGeometry geometry, List<Point> points, List<(int Start, int Count)> runs)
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

    /// <summary>
    /// 画 3 条缠绕线的前半段或后半段：折点与几何每帧已重建好，这里只按透明度实际绘制。
    /// 光晕 / 芯线 / 背线的相对透明度烘焙在各自色标里，淡入淡出系数由 PushOpacity 统一乘上。
    /// </summary>
    private void DrawSpiralPass(DrawingContext dc, double opacity, bool front)
    {
        dc.PushOpacity(opacity);
        for (int line = 0; line < SpiralLineCount; line++)
        {
            SpiralLineResources scene = _spiralLines[line];
            StreamGeometry geometry = front ? scene.FrontGeometry : scene.BackGeometry;
            if (front)
            {
                // 柱面前方：先光晕后芯线，压在条上
                dc.DrawGeometry(null, scene.GlowPen, geometry);
                dc.DrawGeometry(null, scene.CorePen, geometry);
            }
            else
            {
                // 柱面后方：细、暗、没有光晕
                dc.DrawGeometry(null, scene.BackPen, geometry);
            }
        }

        dc.Pop();
    }

    /// <summary>
    /// 固定色标的缠绕线渐变画刷：青→紫→粉循环铺满一个波长，透明度烘焙进色标，
    /// Repeat 保证平移后无缝循环；颜色随时间的流动由共享的平移偏移承担，画刷保持未冻结。
    /// </summary>
    private static LinearGradientBrush CreateSpiralBrush(TranslateTransform shift, double alpha)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(SpiralStartX, 0.5),
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Repeat,
            Transform = shift
        };

        for (int i = 0; i <= SpiralColorStops; i++)
        {
            double u = i / (double)SpiralColorStops;
            brush.GradientStops.Add(new GradientStop(WithAlpha(SpiralColor(u), alpha), u));
        }

        return brush;
    }

    /// <summary>圆头画笔只建一次；因引用未冻结的画刷，画笔本身也保持未冻结。</summary>
    private static Pen CreateRoundPen(Brush brush, double thickness)
    {
        return new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
    }

    /// <summary>
    /// 一条缠绕线的可复用绘制资源：共享平移偏移，光晕 / 芯线 / 背线各一套画刷和画笔，
    /// 前后两半各一个几何；折点与分段集合每帧 Clear 后重填，全部只建一次。
    /// </summary>
    private sealed class SpiralLineResources
    {
        public int Line { get; }
        public TranslateTransform Shift { get; } = new();
        public LinearGradientBrush GlowBrush { get; }
        public LinearGradientBrush CoreBrush { get; }
        public LinearGradientBrush BackBrush { get; }
        public Pen GlowPen { get; }
        public Pen CorePen { get; }
        public Pen BackPen { get; }
        public StreamGeometry FrontGeometry { get; } = new();
        public StreamGeometry BackGeometry { get; } = new();
        public List<Point> Points { get; } = new();
        public List<(int Start, int Count)> FrontRuns { get; } = new();
        public List<(int Start, int Count)> BackRuns { get; } = new();

        public SpiralLineResources(int line)
        {
            Line = line;
            // 色标固定为青→紫→粉循环（各线的相位差由平移偏移承担），
            // 光晕 / 芯线 / 背线的透明度差烘焙进色标
            GlowBrush = CreateSpiralBrush(Shift, 0.16);
            CoreBrush = CreateSpiralBrush(Shift, 0.92);
            BackBrush = CreateSpiralBrush(Shift, 0.40);
            GlowPen = CreateRoundPen(GlowBrush, 6.0);
            CorePen = CreateRoundPen(CoreBrush, 2.2);
            BackPen = CreateRoundPen(BackBrush, 1.2);
        }

        /// <summary>长度变化时同步三支画刷的渐变终点（X 即波长，从 SpiralStartX 起铺一个周期）。</summary>
        public void SetSpan(double endX)
        {
            var endPoint = new Point(endX, 0.5);
            GlowBrush.EndPoint = endPoint;
            CoreBrush.EndPoint = endPoint;
            BackBrush.EndPoint = endPoint;
        }
    }

    /// <summary>青 → 紫 → 粉 → 青 平滑循环取色，position 每 +1 走完一圈。</summary>
    private static Color SpiralColor(double position)
    {
        double wrapped = position - Math.Floor(position);
        double scaled = wrapped * 3.0;
        int index = (int)Math.Floor(scaled) % 3;
        double blend = scaled - Math.Floor(scaled);

        return index switch
        {
            0 => Blend(SpiralTeal, SpiralViolet, blend),
            1 => Blend(SpiralViolet, SpiralPink, blend),
            _ => Blend(SpiralPink, SpiralTeal, blend)
        };
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static Color WithAlpha(Color color, double alpha)
    {
        return Color.FromArgb(
            (byte)Math.Clamp((int)Math.Round(alpha * 255), 0, 255),
            color.R,
            color.G,
            color.B);
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastTickSeconds;
        _lastTickSeconds = now;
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
        if (FlowingGradientAnimation.IsEnabled)
        {
            // 动效从关闭变为开启时直接同步当前值，不重播伸展
            _pendingEntry = false;
        }

        UpdateAnimationSubscription();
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

            if (active)
            {
                _displayValue = 0;
                _isExtending = true;
                _extendStartSeconds = now;
            }
            else
            {
                // 关闭智能：条停在实际值，缠绕线淡出
                _isExtending = false;
                _displayValue = ClampValue(Value);
            }
        }
        else
        {
            // 不可见 / 被挂起时先记住一次入场动画，等真正开始渲染时再播放
            _pendingEntry = active && IsAnimationEnabled && FlowingGradientAnimation.IsEnabled;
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
            && FlowingGradientAnimation.IsEnabled && windowReady;

        if (shouldAnimate == _isAnimating)
        {
            return;
        }

        _isAnimating = shouldAnimate;
        if (shouldAnimate)
        {
            _clock.Restart();
            _lastTickSeconds = 0;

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

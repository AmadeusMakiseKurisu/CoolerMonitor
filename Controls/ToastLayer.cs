using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace CoolerMonitor.Controls;

/// <summary>浮窗色调：绿=成功，琥珀=需要你知道，蓝=告知。</summary>
public enum ToastTone
{
    Success,
    Warning,
    Info
}

/// <summary>浮窗色调对应的颜色，画刷缓存复用；通知面板的小圆点共用同一套颜色。</summary>
internal static class ToastPalette
{
    private static readonly Brush SuccessBrush = CreateBrush(0x34, 0xD3, 0x99);
    private static readonly Brush WarningBrush = CreateBrush(0xF5, 0x9E, 0x0B);
    private static readonly Brush InfoBrush = CreateBrush(0x38, 0xBD, 0xF8);

    private static readonly Brush SuccessTint = CreateTint(0x34, 0xD3, 0x99);
    private static readonly Brush WarningTint = CreateTint(0xF5, 0x9E, 0x0B);
    private static readonly Brush InfoTint = CreateTint(0x38, 0xBD, 0xF8);

    public static Brush BrushOf(ToastTone tone) => tone switch
    {
        ToastTone.Success => SuccessBrush,
        ToastTone.Warning => WarningBrush,
        _ => InfoBrush
    };

    /// <summary>叠在卡片背景色上的淡淡色调。</summary>
    public static Brush TintOf(ToastTone tone) => tone switch
    {
        ToastTone.Success => SuccessTint,
        ToastTone.Warning => WarningTint,
        _ => InfoTint
    };

    public static Color ColorOf(ToastTone tone) => ((SolidColorBrush)BrushOf(tone)).Color;

    private static Brush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateTint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(0x1E, r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// 浮窗层：铺满内容区，卡片只在顶部居中弹出、距顶 10 像素。
/// 最新一条完整显示；旧条被推到下面，收拢成 30 像素标题条，向上一条的底边重叠 6 像素，
/// 越靠下越窄越淡（深度 0/1/2 的透明度 1 / 0.78 / 0.56），最多 3 条；
/// 第 4 条到达时最早一条立即开始退场动画，退场结束再移除。
/// 鼠标移到这一叠上时全部展开并暂停计时，移开后重新收拢。
/// </summary>
public sealed class ToastLayer : Grid
{
    private const int MaxToasts = 3;
    private const double TopMargin = 10;
    private const double CardWidth = 420;
    private const double CollapsedHeight = 30;
    private const double StackOverlap = 6;
    private const double ExpandedGap = 6;
    private const double StackScale = 0.96;
    private const double FadeInSeconds = 0.2;
    private const double HoldSeconds = 4;
    private const double FadeOutSeconds = 0.25;
    private const double SlideDistance = 8;
    private const double StackStepSeconds = 0.18;
    private const double ExpandSeconds = 0.2;

    /// <summary>层叠深度对应的透明度：越早的越淡。</summary>
    private static readonly double[] DepthOpacities = [1.0, 0.78, 0.56];

    private sealed class ToastEntry
    {
        public required NoticeCardView View;
        public required ScaleTransform Scale;
        public required TranslateTransform Push;
        public required TranslateTransform Slide;
        public required DispatcherTimer HoldTimer;
        public required DispatcherTimer DismissTimer;
        public readonly Stopwatch Clock = new();
        public double RemainingMs = (FadeInSeconds + HoldSeconds) * 1000;
        public double FullHeight = CollapsedHeight;
        public double TargetOpacity;
        public bool IsClosing;

        public Border Card => View.Card;
    }

    private readonly StackPanel _stack;
    private readonly List<ToastEntry> _toasts = [];
    private bool _isHovered;

    public ToastLayer()
    {
        // 背景透明且不参与命中测试；只有顶部这一叠卡片本身会接收鼠标
        Background = null;
        ClipToBounds = false;

        _stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, TopMargin, 0, 0),
            Background = Brushes.Transparent
        };
        _stack.MouseEnter += (_, _) => SetHovered(true);
        _stack.MouseLeave += (_, _) => SetHovered(false);
        Children.Add(_stack);
    }

    /// <summary>
    /// 弹出一条浮窗。每条通知独立显示、独立计时，不再按 mergeKey 合并（v3.2.0 起相同
    /// key 或相同文案也各自成条）；mergeKey 仅为兼容调用方保留，不再参与合并。
    /// source 是卡片顶部显示的来源文字（时间表、智能调节、设备端、系统等），为空时显示「系统」。
    /// </summary>
    public void ShowToast(string message, ToastTone tone, string? mergeKey = null, string source = "系统")
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ShowToast(message, tone, mergeKey, source)));
            return;
        }

        AddToast(message ?? string.Empty, tone, source);
    }

    private void AddToast(string message, ToastTone tone, string source)
    {
        NoticeCardView view = NoticeCardView.Create(tone, source, DateTime.Now, message);
        Border card = view.Card;
        card.Width = CardWidth;
        card.Height = double.NaN;
        card.Margin = new Thickness(0);
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.RenderTransformOrigin = new Point(0.5, 0);

        var scale = new ScaleTransform(1, 1);
        var push = new TranslateTransform();
        var slide = new TranslateTransform();
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(push);
        group.Children.Add(slide);
        card.RenderTransform = group;

        var entry = new ToastEntry
        {
            View = view,
            Scale = scale,
            Push = push,
            Slide = slide,
            HoldTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(80)
            },
            DismissTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(FadeOutSeconds)
            }
        };
        entry.HoldTimer.Tick += (_, _) => OnHoldTick(entry);
        entry.DismissTimer.Tick += (_, _) => OnDismissTimer(entry);

        Dictionary<ToastEntry, double> oldTops = SnapshotTops();

        _toasts.Insert(0, entry);
        _stack.Children.Insert(0, card);

        // 最多 3 条可见：第 4 条到达时最早一条立即开始退场动画（不等它的 4 秒计时），
        // 由 DismissTimer 在退场动画结束后再移除；正在退场的条不重复触发
        if (_toasts.Count(t => !t.IsClosing) > MaxToasts)
        {
            ToastEntry? oldest = _toasts.LastOrDefault(t => !t.IsClosing);
            if (oldest is not null)
            {
                BeginDismiss(oldest);
            }
        }

        // 量出完整卡片高度，随后由层叠状态决定实际高度（完整或 30 像素标题条）
        card.Measure(new Size(CardWidth, double.PositiveInfinity));
        entry.FullHeight = Math.Max(CollapsedHeight, card.DesiredSize.Height);
        card.Height = entry.FullHeight;

        int visibleDepth = 0;
        for (int i = 0; i < _toasts.Count; i++)
        {
            ToastEntry current = _toasts[i];
            ApplyVisualState(current, i, visibleDepth, animate: i != 0);
            if (!current.IsClosing)
            {
                visibleDepth++;
            }
        }

        _stack.UpdateLayout();
        AnimatePushFrom(oldTops);

        // 新条淡入并向下滑 8 像素，0.2 秒
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        entry.Card.Opacity = 0;
        entry.TargetOpacity = 1;
        entry.Card.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromSeconds(FadeInSeconds)) { EasingFunction = ease });
        entry.Slide.Y = -SlideDistance;
        entry.Slide.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(0, TimeSpan.FromSeconds(FadeInSeconds)) { EasingFunction = ease });

        StartHold(entry);
    }

    /// <summary>层叠状态：完整或收拢、展开或叠放、缩放与淡出程度。</summary>
    /// <param name="depth">布局槽深度（含正在退场的条），决定高度、外边距、缩放和 Z 序。</param>
    /// <param name="opacityDepth">可见条深度（不含正在退场的条），决定 1 / 0.78 / 0.56 的透明度。</param>
    private void ApplyVisualState(ToastEntry entry, int depth, int opacityDepth, bool animate, double seconds = StackStepSeconds)
    {
        bool expanded = _isHovered;
        double targetHeight = expanded || depth == 0 ? entry.FullHeight : CollapsedHeight;
        double targetMarginTop = depth == 0 ? 0 : expanded ? ExpandedGap : -StackOverlap;
        var targetMargin = new Thickness(0, targetMarginTop, 0, 0);
        double targetScale = expanded ? 1 : Math.Pow(StackScale, depth);
        double targetOpacity = entry.IsClosing
            ? 0
            : expanded
                ? 1
                : DepthOpacity(opacityDepth);

        Panel.SetZIndex(entry.Card, 100 - depth);

        if (!animate)
        {
            entry.Card.BeginAnimation(HeightProperty, null);
            entry.Card.BeginAnimation(MarginProperty, null);
            entry.Card.Height = targetHeight;
            entry.Card.Margin = targetMargin;
            entry.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            entry.Scale.ScaleX = targetScale;
            entry.TargetOpacity = targetOpacity;
            if (!entry.IsClosing)
            {
                entry.Card.BeginAnimation(OpacityProperty, null);
                entry.Card.Opacity = targetOpacity;
            }

            return;
        }

        AnimateHeight(entry, targetHeight, seconds);
        AnimateMargin(entry, targetMargin, seconds);
        AnimateScale(entry, targetScale, seconds);
        if (!entry.IsClosing)
        {
            AnimateOpacity(entry, targetOpacity, seconds);
        }
    }

    private static void AnimateHeight(ToastEntry entry, double target, double seconds)
    {
        double from = entry.Card.Height;
        if (double.IsNaN(from))
        {
            from = target;
        }

        entry.Card.Height = target;
        entry.Card.BeginAnimation(
            HeightProperty,
            new DoubleAnimation(from, target, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private static void AnimateMargin(ToastEntry entry, Thickness target, double seconds)
    {
        Thickness from = entry.Card.Margin;
        entry.Card.Margin = target;
        entry.Card.BeginAnimation(
            MarginProperty,
            new ThicknessAnimation(from, target, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private static void AnimateScale(ToastEntry entry, double target, double seconds)
    {
        double from = entry.Scale.ScaleX;
        entry.Scale.ScaleX = target;
        entry.Scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(from, target, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private static void AnimateOpacity(ToastEntry entry, double target, double seconds)
    {
        double from = entry.Card.Opacity;
        entry.Card.Opacity = target;
        entry.TargetOpacity = target;
        entry.Card.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(from, target, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>记录每张卡当前的布局槽位置，用于新条插入/旧条移除后的缓动补偿。</summary>
    private Dictionary<ToastEntry, double> SnapshotTops()
    {
        var tops = new Dictionary<ToastEntry, double>(_toasts.Count);
        foreach (ToastEntry entry in _toasts)
        {
            Rect slot = LayoutInformation.GetLayoutSlot(entry.Card);
            tops[entry] = slot.IsEmpty ? 0 : slot.Top;
        }

        return tops;
    }

    /// <summary>
    /// 布局槽已经跳变后，用 Push 位移把卡片先留在原视觉位置，再用 0.18 秒缓动归位。
    /// 这样新条把旧条压下去、旧条移除后往上收，都不会跳。
    /// </summary>
    private void AnimatePushFrom(Dictionary<ToastEntry, double> oldTops)
    {
        if (oldTops.Count == 0)
        {
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        foreach (ToastEntry entry in _toasts)
        {
            if (!oldTops.TryGetValue(entry, out double oldTop))
            {
                continue;
            }

            Rect slot = LayoutInformation.GetLayoutSlot(entry.Card);
            double newTop = slot.IsEmpty ? 0 : slot.Top;
            double delta = oldTop - newTop;
            if (Math.Abs(delta) < 0.01)
            {
                continue;
            }

            double from = entry.Push.Y + delta;
            entry.Push.Y = from;
            entry.Push.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(from, 0, TimeSpan.FromSeconds(StackStepSeconds)) { EasingFunction = ease });
        }
    }

    /// <summary>可见深度对应的透明度：深度 0/1/2 = 1 / 0.78 / 0.56。</summary>
    private static double DepthOpacity(int depth) =>
        depth < DepthOpacities.Length ? DepthOpacities[depth] : DepthOpacities[^1];

    /// <summary>按当前层叠状态刷新所有卡片；可见深度不计正在退场的条。</summary>
    private void ApplyAllVisuals(bool animate, double seconds = StackStepSeconds)
    {
        int visibleDepth = 0;
        for (int i = 0; i < _toasts.Count; i++)
        {
            ToastEntry entry = _toasts[i];
            ApplyVisualState(entry, i, visibleDepth, animate, seconds);
            if (!entry.IsClosing)
            {
                visibleDepth++;
            }
        }
    }

    private void SetHovered(bool hovered)
    {
        if (_isHovered == hovered)
        {
            return;
        }

        _isHovered = hovered;
        if (hovered)
        {
            PauseAllHolds();
        }
        else
        {
            ResumeAllHolds();
        }

        ApplyAllVisuals(animate: true, seconds: ExpandSeconds);
    }

    private void PauseAllHolds()
    {
        foreach (ToastEntry entry in _toasts)
        {
            if (entry.IsClosing)
            {
                continue;
            }

            entry.RemainingMs = Math.Max(0, entry.RemainingMs - entry.Clock.ElapsedMilliseconds);
            entry.Clock.Reset();
            entry.HoldTimer.Stop();
        }
    }

    private void ResumeAllHolds()
    {
        foreach (ToastEntry entry in _toasts)
        {
            if (entry.IsClosing)
            {
                continue;
            }

            entry.Clock.Restart();
            entry.HoldTimer.Start();
        }
    }

    private void StartHold(ToastEntry entry)
    {
        if (entry.IsClosing)
        {
            return;
        }

        // 新建的浮窗从淡入开始就计时：0.2 秒淡入 + 4 秒停留
        entry.RemainingMs = (FadeInSeconds + HoldSeconds) * 1000;
        entry.Clock.Reset();
        if (_isHovered)
        {
            entry.HoldTimer.Stop();
            return;
        }

        entry.Clock.Start();
        entry.HoldTimer.Start();
    }

    private void OnHoldTick(ToastEntry entry)
    {
        if (entry.IsClosing || _isHovered)
        {
            return;
        }

        if (entry.Clock.ElapsedMilliseconds >= entry.RemainingMs)
        {
            BeginDismiss(entry);
        }
    }

    private void BeginDismiss(ToastEntry entry)
    {
        if (entry.IsClosing)
        {
            return;
        }

        entry.IsClosing = true;
        entry.HoldTimer.Stop();

        double fromOpacity = entry.Card.Opacity;
        entry.Card.Opacity = 0;
        entry.TargetOpacity = 0;
        entry.Card.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(fromOpacity, 0, TimeSpan.FromSeconds(FadeOutSeconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            });

        // 退场同时向下滑一小段；动画结束后由 DismissTimer 移除
        double fromSlide = entry.Slide.Y;
        entry.Slide.Y = fromSlide;
        entry.Slide.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(fromSlide, SlideDistance, TimeSpan.FromSeconds(FadeOutSeconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            });

        entry.DismissTimer.Stop();
        entry.DismissTimer.Start();
    }

    private void OnDismissTimer(ToastEntry entry)
    {
        entry.DismissTimer.Stop();
        if (entry.IsClosing)
        {
            RemoveToast(entry);
        }
    }

    private void RemoveToast(ToastEntry entry)
    {
        int index = _toasts.IndexOf(entry);
        if (index < 0)
        {
            return;
        }

        Dictionary<ToastEntry, double> oldTops = SnapshotTops();
        entry.HoldTimer.Stop();
        entry.DismissTimer.Stop();
        _toasts.RemoveAt(index);
        _stack.Children.Remove(entry.Card);

        ApplyAllVisuals(animate: true);

        _stack.UpdateLayout();
        AnimatePushFrom(oldTops);
    }
}

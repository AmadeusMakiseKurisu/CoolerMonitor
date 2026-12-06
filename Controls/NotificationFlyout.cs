using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using CoolerMonitor.Services;

namespace CoolerMonitor.Controls;

/// <summary>
/// 通知面板：宽 360、最大高 480，自己用代码搭出可视树。
/// 打开时从右侧滑入；点外面关闭与 Esc 关闭由集成方处理。
/// </summary>
public sealed class NotificationFlyout : Border
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(NotificationFlyout),
        new PropertyMetadata(false, OnIsOpenChanged));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable),
        typeof(NotificationFlyout),
        new PropertyMetadata(null, OnItemsSourceChanged));

    private readonly TranslateTransform _slide = new();
    private readonly StackPanel _list = new();
    private readonly ScrollViewer _listScroll;
    private readonly TextBlock _emptyText = new();
    private readonly Button _clearButton;
    private INotifyCollectionChanged? _observedSource;

    public NotificationFlyout()
    {
        Width = 360;
        MaxHeight = 480;
        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(0);
        SetResourceReference(BackgroundProperty, "PopupBackgroundBrush");
        SetResourceReference(BorderBrushProperty, "ControlBorderBrush");
        Effect = new DropShadowEffect
        {
            BlurRadius = 24,
            ShadowDepth = 6,
            Direction = 270,
            Color = Colors.Black,
            Opacity = 0.28
        };

        RenderTransform = _slide;
        RenderTransformOrigin = new Point(0.5, 0.5);
        Opacity = 0;
        Visibility = Visibility.Collapsed;

        var root = new Grid { Margin = new Thickness(14, 12, 14, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 顶部：标题 + 清空
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "通知",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        header.Children.Add(title);

        _clearButton = new Button
        {
            Content = "清空",
            Height = 26,
            FontSize = 11,
            Padding = new Thickness(8, 0, 8, 0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        _clearButton.SetResourceReference(StyleProperty, "SmallSubtleButtonStyle");
        _clearButton.Click += (_, _) => ClearRequested?.Invoke(this, EventArgs.Empty);
        Grid.SetColumn(_clearButton, 1);
        header.Children.Add(_clearButton);

        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // 列表区域：可滚动，空列表时显示占位文字
        _listScroll = new ScrollViewer
        {
            Content = _list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false
        };

        _emptyText.Text = "暂无通知";
        _emptyText.FontSize = 12;
        _emptyText.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyText.VerticalAlignment = VerticalAlignment.Center;
        _emptyText.Margin = new Thickness(0, 18, 0, 18);
        _emptyText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var listHost = new Grid { MinHeight = 60 };
        listHost.Children.Add(_listScroll);
        listHost.Children.Add(_emptyText);
        Grid.SetRow(listHost, 1);
        root.Children.Add(listHost);

        Child = root;
        Rebuild();
    }

    /// <summary>面板是否打开；打开时从右侧滑入，关闭时收起。</summary>
    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    /// <summary>通知列表，通常直接绑定 NotificationCenter.Items（最新在前）。</summary>
    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    /// <summary>点「清空」时触发；真正的清理由集成方调用 NotificationCenter.Clear()。</summary>
    public event EventHandler? ClearRequested;

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NotificationFlyout flyout)
        {
            flyout.AnimateOpen((bool)e.NewValue);
        }
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NotificationFlyout flyout)
        {
            flyout.AttachItemsSource(e.NewValue as IEnumerable);
        }
    }

    private void AttachItemsSource(IEnumerable? source)
    {
        if (_observedSource is not null)
        {
            _observedSource.CollectionChanged -= OnItemsCollectionChanged;
            _observedSource = null;
        }

        if (source is INotifyCollectionChanged observable)
        {
            _observedSource = observable;
            _observedSource.CollectionChanged += OnItemsCollectionChanged;
        }

        Rebuild();
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Rebuild();
    }

    private void Rebuild()
    {
        _list.Children.Clear();
        int count = 0;
        if (ItemsSource is not null)
        {
            foreach (object item in ItemsSource)
            {
                _list.Children.Add(CreateRow(item));
                count++;
            }
        }

        _listScroll.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _emptyText.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _clearButton.IsEnabled = count > 0;
    }

    private static FrameworkElement CreateRow(object item)
    {
        NoticeItem? notice = item as NoticeItem;
        NoticeCardView view = NoticeCardView.Create(
            notice?.Tone ?? ToastTone.Info,
            notice?.Source,
            notice?.Time ?? DateTime.Now,
            notice?.Text ?? item?.ToString() ?? string.Empty);
        view.Card.Margin = new Thickness(0, 0, 0, 8);
        return view.Card;
    }

    private void AnimateOpen(bool open)
    {
        if (open)
        {
            Visibility = Visibility.Visible;
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.2)) { EasingFunction = ease });
            _slide.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(40, 0, TimeSpan.FromSeconds(0.2)) { EasingFunction = ease });
            return;
        }

        var fadeOut = new DoubleAnimation(0, TimeSpan.FromSeconds(0.2))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            // 淡出期间可能又被重新打开，此时不要收起
            if (!IsOpen)
            {
                Visibility = Visibility.Collapsed;
            }
        };

        BeginAnimation(OpacityProperty, fadeOut);
        _slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40, TimeSpan.FromSeconds(0.2)));
    }
}

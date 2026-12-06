using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CoolerMonitor.Controls;

/// <summary>
/// 一条通知卡片的可视元素，浮窗与铃铛面板共用同一套格式：
/// 顶部一行是色调圆点、来源文字、右对齐的时间；下面是正文。
/// 卡片圆角 10、1 像素色调描边、底色为卡片背景色叠加淡淡的色调。
/// </summary>
internal sealed class NoticeCardView
{
    private NoticeCardView(
        Border card,
        Border tintLayer,
        Ellipse dot,
        TextBlock sourceText,
        TextBlock timeText,
        TextBlock bodyText)
    {
        Card = card;
        TintLayer = tintLayer;
        Dot = dot;
        SourceText = sourceText;
        TimeText = timeText;
        BodyText = bodyText;
    }

    public Border Card { get; }

    public Border TintLayer { get; }

    public Ellipse Dot { get; }

    public TextBlock SourceText { get; }

    public TextBlock TimeText { get; }

    public TextBlock BodyText { get; }

    public ToastTone Tone { get; private set; }

    /// <summary>来源为空时统一显示为「系统」。</summary>
    public static string NormalizeSource(string? source) =>
        string.IsNullOrWhiteSpace(source) ? "系统" : source.Trim();

    public static NoticeCardView Create(ToastTone tone, string? source, DateTime time, string? body)
    {
        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            IsHitTestVisible = false
        };

        var sourceText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 10, 0)
        };
        sourceText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var timeText = new TextBlock
        {
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        timeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var header = new Grid
        {
            Height = 24,
            Margin = new Thickness(12, 0, 12, 0)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(dot);
        Grid.SetColumn(sourceText, 1);
        header.Children.Add(sourceText);
        Grid.SetColumn(timeText, 2);
        header.Children.Add(timeText);

        var bodyText = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 4, 12, 10)
        };
        bodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        // 顶部留 4 像素：收拢成标题条时，这段会被上一条的底边盖住，露出的正好是 24 像素标题行。
        var content = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.Children.Add(header);
        Grid.SetRow(bodyText, 1);
        content.Children.Add(bodyText);

        var tintLayer = new Border
        {
            CornerRadius = new CornerRadius(9),
            IsHitTestVisible = false
        };

        var layers = new Grid();
        layers.Children.Add(tintLayer);
        layers.Children.Add(content);

        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = layers
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");

        var view = new NoticeCardView(card, tintLayer, dot, sourceText, timeText, bodyText);
        view.ApplyTone(tone);
        view.Update(source, time, body);
        return view;
    }

    public void ApplyTone(ToastTone tone)
    {
        Tone = tone;
        Color color = ToastPalette.ColorOf(tone);
        var borderBrush = new SolidColorBrush(color);
        borderBrush.Freeze();
        Card.BorderBrush = borderBrush;
        Dot.Fill = ToastPalette.BrushOf(tone);
        TintLayer.Background = ToastPalette.TintOf(tone);
    }

    public void Update(string? source, DateTime time, string? body)
    {
        SourceText.Text = NormalizeSource(source);
        TimeText.Text = time.ToString("HH:mm:ss");
        BodyText.Text = body ?? string.Empty;
    }
}

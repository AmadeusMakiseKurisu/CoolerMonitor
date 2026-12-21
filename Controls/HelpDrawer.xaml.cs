using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Highlighting;
using MdXaml;
using MdXaml.Ext;

namespace CoolerMonitor.Controls;

/// <summary>
/// 使用说明抽屉：铺满整个窗口（含标题栏），右侧一块约 560 宽的面板加一层半透明遮罩，
/// 打开时从右滑入、关闭时滑出；点遮罩、点关闭按钮关闭，F1 与 Esc 由主窗口的 PreviewKeyDown 处理。
/// 正文用 MdXaml 渲染内嵌的 docs/使用指南.md：颜色全部走 DynamicResource 跟随应用主题，
/// 目录取自指南的二级标题，每次打开滚到当前页面对应的章节。
/// </summary>
public partial class HelpDrawer : UserControl
{
    private const double DrawerWidth = 560;
    private const double ShadowWidth = 28;
    /// <summary>窗口再窄也给遮罩留出这么宽的一条，抽屉不会盖住整个窗口。</summary>
    private const double MinShadeWidth = 72;
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(200));
    /// <summary>目录与章节定位都认二级标题（MdXaml 渲染成 Tag == "Heading2" 的 Paragraph）。</summary>
    private const int SectionLevel = 2;
    /// <summary>滚到章节时标题离视口顶部的距离。</summary>
    private const double SectionTopMargin = 12;

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(HelpDrawer),
        new PropertyMetadata(false, OnIsOpenChanged));

    /// <summary>指南的第一个二级标题：没有对应章节的页面（或页面名不认识）都落到这里。</summary>
    public const string DefaultSection = "快速上手";

    /// <summary>页面名（主窗口 ShowPage 用的字符串）→ 指南二级标题。</summary>
    public static readonly IReadOnlyDictionary<string, string> PageSectionMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Monitor"] = "监控页",
            ["Curve"] = "曲线与挡位",
            ["Smart"] = "智能调节",
            ["Schedule"] = "时间表",
            ["Noise"] = "噪音校准",
            ["Settings"] = "设置与开机启动",
            ["StartupConfig"] = "设置与开机启动",
            ["Log"] = "日志与排障"
        };

    /// <summary>
    /// 内嵌指南的 pack URI。写法带程序集名（CoolerMonitor;component），这样即使入口程序集不是本程序
    /// （例如自测进程直接引用本 DLL 创建主窗口）也能读到资源。
    /// </summary>
    public static readonly Uri GuideSourceUri = CreateGuideUri();

    private bool _documentReady;
    private bool _documentFailed;

    /// <summary>打开前键盘焦点所在的元素：关闭后还给调用方，避免"查一下说明再接着填"时输入跑到标题栏。</summary>
    private IInputElement? _previousFocus;
    /// <summary>左键是否按在遮罩上：只有"按在遮罩、也在遮罩上松开"才算点外面，避免从面板拖到遮罩松开时误关。</summary>
    private bool _shadePressed;
    /// <summary>刚滑入的这段时间里忽略遮罩点击：双击问号时第二次的松开会落在遮罩上，不能把刚打开的抽屉关掉。</summary>
    private DateTime _shadeIgnoreUntilUtc;

    public HelpDrawer()
    {
        InitializeComponent();

        ExternalLinkOpener = OpenInSystemBrowser;

        // 链接接管必须在渲染之前设好：文档渲染后再换 Command，已经生成的 Hyperlink 还拿着旧的
        Viewer.Engine.HyperlinkCommand = new LinkCommand(HandleLink);

        // 正文字体沿用窗口：FlowDocument 的系统默认样式会强制 Georgia，所以把宿主控件继承到的 FontFamily
        // 显式绑给文档样式（绑定在代码里给，XAML 里用 RelativeSource 找宿主要等文档挂进可视树之后才生效，
        // 第一次打开会先按默认字体排一版再重排，章节定位跟着偏掉）
        if (FindResource("HelpMarkdownStyle") is Style documentStyle)
        {
            documentStyle.Setters.Add(new Setter(
                FlowDocument.FontFamilyProperty,
                new Binding(nameof(FontFamily)) { Source = Viewer }));
        }

        SizeChanged += (_, _) => UpdateDrawerWidth();
    }

    /// <summary>抽屉是否打开；打开时从右滑入，关闭时滑出。</summary>
    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    /// <summary>抽屉收起（滑出动画结束、已经 Collapsed）时触发；主窗口用它把焦点还回去。</summary>
    public event EventHandler? Closed;

    /// <summary>打开前键盘焦点所在的元素；主窗口在关闭后用它把焦点还回去。</summary>
    public IInputElement? FocusBeforeOpen => _previousFocus;

    /// <summary>真正打开外部链接的动作，默认交给系统默认浏览器；自测可以换成不启动进程的实现。</summary>
    public Action<string> ExternalLinkOpener { get; set; }

    /// <summary>抽屉渲染哪份文档，默认是内嵌指南；自测可以换成别的 pack URI（例如一个不存在的资源）验证降级提示。</summary>
    public Uri GuideSource { get; set; } = GuideSourceUri;

    /// <summary>页面名对应的指南二级标题；没登记的页面回落到 <see cref="DefaultSection"/>。</summary>
    public static string SectionForPage(string? page) =>
        page is not null && PageSectionMap.TryGetValue(page, out string? section) ? section : DefaultSection;

    /// <summary>
    /// 把指南里写的相对图片路径（images/xx.png）映射成 pack URI。规则与 MdXaml 渲染时一致：
    /// 以 <see cref="GuideSourceUri"/> 为基准做相对解析（MdXaml 打开 Source 后把 AssetPathRoot 设成同一个 URI）。
    /// </summary>
    public static Uri ResolveImageUri(string relativePath) => new(GuideSourceUri, relativePath);

    /// <summary>
    /// 自测入口：指南里的相对图片路径 → pack URI 与资源流。资源存在返回 true；
    /// 缺失或读不出来返回 false，不抛异常。
    /// </summary>
    public static bool TryResolveImage(string relativePath, out Uri packUri, out Stream? stream)
    {
        packUri = ResolveImageUri(relativePath);
        try
        {
            stream = Application.GetResourceStream(packUri)?.Stream;
        }
        catch (Exception)
        {
            // 资源不存在时 GetResourceStream 抛 IOException（找不到资源），这里一律按缺失处理
            stream = null;
        }

        return stream is not null;
    }

    /// <summary>打开抽屉并滚到指定章节（指南二级标题的原文）；找不到章节时退回第一节。</summary>
    public void Open(string? section = null)
    {
        EnsureDocument();
        StatusText.Visibility = Visibility.Collapsed;
        UpdateDrawerWidth();
        _previousFocus = Keyboard.FocusedElement;
        IsOpen = true;

        // 第一次打开时整棵可视树才展开：先把模板套上、正文排好版，下面才量得到标题的位置
        UpdateLayout();

        if (_documentReady)
        {
            if (string.IsNullOrEmpty(section) || !ScrollToHeading(section))
            {
                ScrollToHeading(DefaultSection);
            }
        }

        // 焦点挪进抽屉：页面上的输入框被遮住了，不能还在后台接收按键
        if (!Viewer.Focus())
        {
            CloseButton.Focus();
        }
    }

    /// <summary>关闭抽屉（滑出动画约 200 毫秒）；没打开时什么也不做。</summary>
    public void Close()
    {
        IsOpen = false;
    }

    /// <summary>
    /// 自测入口：不读内嵌指南，直接渲染一段给定的 Markdown（图片等相对资源仍以内嵌指南所在的目录为基准），
    /// 之后照常 Open。指南里没用到的语法（链接、围栏代码块、引用块、缺失的图片）靠它验证渲染与点击。
    /// </summary>
    public void RenderMarkdown(string markdown)
    {
        Viewer.AssetPathRoot = GuideSourceUri.AbsoluteUri;
        Viewer.Markdown = markdown;
        ThemeMissingImages();
        RebuildToc();
        _documentReady = true;
        _documentFailed = false;
    }

    /// <summary>
    /// 正文里的链接点击。MdXaml 渲染出的 Hyperlink 不设 NavigateUri，命令在渲染前已经换成这里，
    /// 所以程序内不会发生任何导航：# 开头是站内锚点，其余只认 http/https 并交给系统浏览器。
    /// </summary>
    public void HandleLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (url.StartsWith('#'))
        {
            string anchor = url[1..];
            if (!ScrollToAnchor(anchor))
            {
                ShowStatus($"指南里没有找到「{anchor}」这一节。");
            }
            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            ExternalLinkOpener(url);
            return;
        }

        ShowStatus($"只在系统浏览器里打开网页链接（http / https），没有处理：{url}");
    }

    /// <summary>用系统默认浏览器打开网址；.NET 上必须 UseShellExecute 才会交给系统。打不开时在抽屉里提示。</summary>
    public void OpenInSystemBrowser(string url)
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus($"无法用系统浏览器打开链接：{ex.Message}");
        }
    }

    /// <summary>按标题原文滚到指定层级的标题；返回是否找到。不依赖 MdXaml 的锚点 id 规则（它会丢掉标点）。</summary>
    public bool ScrollToHeading(string headingText, int level = SectionLevel)
    {
        Paragraph? target = Viewer.Document?.Blocks.OfType<Paragraph>().FirstOrDefault(p =>
            (p.Tag as string) == "Heading" + level &&
            HeadingText(p) == headingText);
        return target is not null && ScrollToParagraph(target);
    }

    /// <summary>按 Markdown 里写的锚点 id（[xx](#id) 的 id）滚到标题；同样自己滚，绕开 Fragment 属性"同值只生效一次"的问题。</summary>
    public bool ScrollToAnchor(string anchorId) =>
        Viewer.Document is not null &&
        DocumentAnchor.FindAnchor(Viewer.Document, anchorId) is Paragraph paragraph &&
        ScrollToParagraph(paragraph);

    /// <summary>
    /// 把某个文本元素（标题段落）滚到视口顶部。GetCharacterRect 的参照系是滚动视口，
    /// 所以内容坐标 = rect.Top + VerticalOffset；不用 BringIntoView，目标已经在视口里时它不会动。
    /// </summary>
    public bool ScrollToParagraph(TextElement target)
    {
        ScrollViewer? scroll = FindInnerScrollViewer(Viewer);
        if (scroll is null)
        {
            return false;
        }

        Viewer.UpdateLayout();
        Rect rect = target.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty)
        {
            // 还没量出来：先回到顶部，下一帧再把它带进视口
            scroll.ScrollToTop();
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () => target.BringIntoView());
            return true;
        }

        scroll.ScrollToVerticalOffset(Math.Max(0, rect.Top + scroll.VerticalOffset - SectionTopMargin));
        return true;
    }

    private static Uri CreateGuideUri()
    {
        // pack:// 这个协议由 WPF 注册：先访问一次 Application，保证下面构造 Uri 时协议已经可用
        _ = Application.Current;
        return new Uri($"pack://application:,,,/{typeof(HelpDrawer).Assembly.GetName().Name};component/docs/使用指南.md");
    }

    private static string HeadingText(Paragraph paragraph) =>
        new TextRange(paragraph.ElementStart, paragraph.ElementEnd).Text.Trim();

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HelpDrawer drawer)
        {
            drawer.AnimateOpen((bool)e.NewValue);
        }
    }

    /// <summary>
    /// 第一次打开才渲染（整篇指南约 0.1 秒），之后一直复用同一个 FlowDocument：
    /// 它只能有一个父级，所以不做"渲染一次、多处挂载"的缓存。
    /// 资源缺失或渲染失败时在抽屉里给出一句提示，不往外抛。
    /// </summary>
    private void EnsureDocument()
    {
        if (_documentReady || _documentFailed)
        {
            return;
        }

        try
        {
            // MdXaml 自己读资源、把 AssetPathRoot 设成这个 URI 并渲染；读不出来时它不抛异常，Markdown 留空
            Viewer.Source = GuideSource;
            if (string.IsNullOrWhiteSpace(Viewer.Markdown) || Viewer.Document is not { Blocks.Count: > 0 })
            {
                throw new InvalidOperationException("内嵌的使用指南资源缺失或内容为空。");
            }

            ThemeMissingImages();
            RebuildToc();
            _documentReady = true;
        }
        catch (Exception ex)
        {
            _documentFailed = true;
            Viewer.Visibility = Visibility.Collapsed;
            ErrorText.Text = $"内置的使用指南没能显示出来：{ex.Message}";
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// 图片加载失败时 MdXaml 用写死的红色标出来（一段红字，或一个红字 Label），不跟随主题。
    /// 这里把它们换成主题里的 DangerBrush，和程序其它地方的报错色一致。
    /// </summary>
    private void ThemeMissingImages()
    {
        if (Viewer.Document is not { } document)
        {
            return;
        }

        foreach (TextElement element in TextElements(document))
        {
            if (element is Run { Foreground: var runBrush } run && ReferenceEquals(runBrush, Brushes.Red))
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "DangerBrush");
            }
            else if (element is InlineUIContainer { Child: Label { Foreground: var labelBrush } label } &&
                     ReferenceEquals(labelBrush, Brushes.Red))
            {
                label.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
            }
        }
    }

    /// <summary>文档里的全部文本元素，按逻辑树深度优先（段落里的 Span、Run，表格、列表里的块都在内）。</summary>
    private static IEnumerable<TextElement> TextElements(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is TextElement element)
            {
                yield return element;
                foreach (TextElement descendant in TextElements(element))
                {
                    yield return descendant;
                }
            }
        }
    }

    /// <summary>目录 = 指南里所有二级标题；每项点了就滚到对应章节。</summary>
    private void RebuildToc()
    {
        TocPanel.Children.Clear();
        if (Viewer.Document is null)
        {
            return;
        }

        var itemStyle = (Style)FindResource("HelpTocItemStyle");
        foreach (Paragraph paragraph in Viewer.Document.Blocks.OfType<Paragraph>())
        {
            if ((paragraph.Tag as string) != "Heading" + SectionLevel)
            {
                continue;
            }

            string text = HeadingText(paragraph);
            var item = new Button
            {
                Content = text,
                Style = itemStyle,
                ToolTip = text
            };
            item.Click += (_, _) => ScrollToHeading(text);
            TocPanel.Children.Add(item);
        }
    }

    private void AnimateOpen(bool open)
    {
        // 从当前值出发：滑入/滑出中途反向时不会跳一下
        double x0 = Slide.X;
        double opacity0 = Shade.Opacity;
        if (open)
        {
            Visibility = Visibility.Visible;
            Shade.IsHitTestVisible = true;
            _shadePressed = false;
            // 双击问号：第一次松开在按钮上打开了抽屉，第二次的松开会落在遮罩上，滑入结束前不算"点外面"
            _shadeIgnoreUntilUtc = DateTime.UtcNow + TimeSpan.FromMilliseconds(220);
            var easeOut = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            Shade.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity0, 1, SlideDuration) { EasingFunction = easeOut });
            Slide.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(x0, 0, SlideDuration) { EasingFunction = easeOut });
            return;
        }

        // 收起过程中别让透明的遮罩继续吞点击：Esc 关掉后马上点页面按钮，第一次点击要能落到页面
        Shade.IsHitTestVisible = false;
        _shadePressed = false;
        var easeIn = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(opacity0, 0, SlideDuration) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            // 滑出期间可能又被重新打开，此时不要收起、也不要算"已关闭"
            if (IsOpen)
            {
                return;
            }

            Visibility = Visibility.Collapsed;
            Closed?.Invoke(this, EventArgs.Empty);
        };

        Shade.BeginAnimation(OpacityProperty, fadeOut);
        Slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x0, Slider.Width, SlideDuration) { EasingFunction = easeIn });
    }

    /// <summary>面板宽度：约 560；窗口比 560 + 投影 + 遮罩最小宽度还窄时按窗口宽度收窄。</summary>
    private void UpdateDrawerWidth()
    {
        if (ActualWidth <= 0)
        {
            // 还没量过（第一次打开前），布局完 SizeChanged 会再来一次
            return;
        }

        double drawer = Math.Min(DrawerWidth, ActualWidth - ShadowWidth - MinShadeWidth);
        Slider.Width = drawer + ShadowWidth;
    }

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private static ScrollViewer? FindInnerScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            if (FindInnerScrollViewer(child) is ScrollViewer inner)
            {
                return inner;
            }
        }

        return null;
    }

    /// <summary>
    /// 记下这一下左键是按在遮罩上还是按在面板上（从面板拖到遮罩松开时不该关）。
    /// 这里用 PreviewMouseDown（隧道事件）：PreviewMouseLeftButtonDown 是 Direct 事件，不会传到本控件。
    /// </summary>
    private void Drawer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _shadePressed = e.OriginalSource is DependencyObject source &&
                        (ReferenceEquals(source, Shade) || Shade.IsAncestorOf(source));
    }

    private void Shade_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool pressedOnShade = _shadePressed;
        _shadePressed = false;
        if (!pressedOnShade || DateTime.UtcNow < _shadeIgnoreUntilUtc)
        {
            return;
        }

        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>MdXaml 要的 ICommand：Execute 的参数就是链接地址。</summary>
    private sealed class LinkCommand : ICommand
    {
        private readonly Action<string?> _execute;

        public LinkCommand(Action<string?> execute)
        {
            _execute = execute;
        }

        public bool CanExecute(object? parameter) => !string.IsNullOrEmpty(parameter as string);

        public void Execute(object? parameter) => _execute(parameter as string);

        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}

/// <summary>
/// 代码块语法高亮适配：MultiBinding(TextEditor.Foreground, TextEditor.Tag = 语言) → 高亮定义。
/// 用 MdXaml 公开的 HighlightWrapper 按前景色重新调色，深色主题下关键字、注释、字符串才看得清。
/// 这个 Setter 会覆盖 MdXaml 自己给 TextEditor 设的高亮，所以语言名 → 定义的查找要覆盖 MdXaml
/// 内部的全部别名（InternalHighlightManager），否则像 ```powershell 这种反而会丢掉高亮。
/// </summary>
public sealed class HelpSyntaxHighlightConverter : IMultiValueConverter
{
    // 与 MdXaml.InternalHighlightManager 相同的别名表（定义名 -> 别名）
    private static readonly (string Name, string[] Aliases)[] Aliases =
    {
        ("ASP/XHTML", new[] { "asp/xhtml" }),
        ("Boo", new[] { "boo" }),
        ("Coco", new[] { "coco" }),
        ("C++", new[] { "c++" }),
        ("C#", new[] { "csharp", "c#" }),
        ("JavaScript", new[] { "javascript" }),
        ("HTML", new[] { "html" }),
        ("MarkDown", new[] { "markdown" }),
        ("PowerShell", new[] { "powershell", "posh", "microsoftshell", "msshel", "ps1" }),
        ("Python", new[] { "python", "py" }),
        ("TSQL", new[] { "tsql" }),
        ("Json", new[] { "json" }),
        ("XML", new[] { "xml", "xaml" }),
        ("CSS", new[] { "css" }),
        ("Java", new[] { "java" }),
        ("PHP", new[] { "php" }),
        ("VB", new[] { "vb" })
    };

    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        string? lang = values.Length > 1 && values[1] is string text ? text.Trim() : null;
        if (string.IsNullOrEmpty(lang))
        {
            return null;
        }

        IHighlightingDefinition? definition = Resolve(lang);
        if (definition is null)
        {
            return null;
        }

        // 前景色不是纯色画刷时退回主题的正文色，不能写死黑色：深色主题下代码块会变成黑底黑字
        SolidColorBrush? textBrush = values.Length > 0 ? values[0] as SolidColorBrush : null;
        Color foreground = (textBrush ?? Application.Current?.TryFindResource("TextPrimaryBrush") as SolidColorBrush)?.Color ?? Colors.Black;
        try
        {
            return new HighlightWrapper(definition, foreground);
        }
        catch
        {
            return definition;
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static IHighlightingDefinition? Resolve(string lang)
    {
        var manager = HighlightingManager.Instance;
        return manager.GetDefinitionByExtension("." + lang)
               ?? manager.GetDefinition(lang)
               // 定义名大小写不敏感匹配
               ?? manager.HighlightingDefinitions.FirstOrDefault(d => string.Equals(d.Name, lang, StringComparison.OrdinalIgnoreCase))
               // 别名表
               ?? Aliases.Where(a => a.Aliases.Contains(lang, StringComparer.OrdinalIgnoreCase))
                         .Select(a => manager.GetDefinition(a.Name))
                         .FirstOrDefault(d => d is not null);
    }
}

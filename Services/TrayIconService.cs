using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using CoolerMonitor.Models;

namespace CoolerMonitor.Services;

public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _connectMenuItem;
    private readonly ToolStripMenuItem _pauseMenuItem;
    private readonly Icon _defaultIcon;
    private readonly System.Windows.Forms.Timer _flashTimer = new() { Interval = 500 };
    private Icon? _dynamicIcon;
    private Icon? _flashIcon;
    private Icon? _shownIcon;
    private string? _lastBadgeKey;
    private bool _isFlashing;
    private bool _flashOn;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleConnectRequested;
    public event Action? TogglePauseRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _defaultIcon = LoadEmbeddedIcon();

        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("打开主界面");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        _connectMenuItem = new ToolStripMenuItem("连接蓝牙散热器");
        _connectMenuItem.Click += (_, _) => ToggleConnectRequested?.Invoke();

        _pauseMenuItem = new ToolStripMenuItem("暂停温度推送");
        _pauseMenuItem.Click += (_, _) => TogglePauseRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出程序");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_connectMenuItem);
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _defaultIcon,
            Text = "压风式散热器助手",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OpenRequested?.Invoke();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();

        // 闪动用自己的定时器，不掺进 UpdateState：UpdateState 会被 5Hz 的转速刷新频繁调用
        _flashTimer.Tick += (_, _) => OnFlashTick();
        _shownIcon = _defaultIcon;
    }

    /// <summary>
    /// 托盘图标开始闪动（主界面最小化或收在托盘、又有设备端操作的通知时由主窗口调用）。
    /// 独立于 UpdateState 的定时器，约 2Hz 在主图标和一个红点图标之间切换。
    /// </summary>
    public void StartFlashing()
    {
        if (_disposed || _isFlashing)
        {
            return;
        }

        _isFlashing = true;
        _flashOn = false;
        _flashIcon ??= RenderAttentionIcon();
        _flashTimer.Start();
    }

    /// <summary>停止托盘闪动并恢复成当前的正常图标。</summary>
    public void StopFlashing()
    {
        if (!_isFlashing && !_flashTimer.Enabled)
        {
            return;
        }

        _isFlashing = false;
        _flashOn = false;
        _flashTimer.Stop();
        if (!_disposed)
        {
            _notifyIcon.Icon = _shownIcon ?? _defaultIcon;
        }
    }

    private void OnFlashTick()
    {
        if (_disposed || !_isFlashing)
        {
            return;
        }

        _flashOn = !_flashOn;
        _notifyIcon.Icon = _flashOn ? _flashIcon! : (_shownIcon ?? _defaultIcon);
    }

    /// <summary>替换托盘图标；闪动期间不打断当前帧，由闪动定时器接着切。</summary>
    private void ApplyTrayIcon(Icon icon)
    {
        _shownIcon = icon;
        if (!_isFlashing || !_flashOn)
        {
            _notifyIcon.Icon = icon;
        }
    }

    /// <summary>
    /// 刷新托盘悬停文字和图标（计划 1.7）。modeName 是与 OLED 一致的紧凑写法
    /// （2/3 BALANCED+、SCHED+、GEAR、MANUAL），由主窗口的“基础 + 附加”共用拼法给出；悬停文字总长不超过 63 字符。
    /// 图标三态：未连接/断开/从未连接 = 默认图标（无绿点）；已连接但暂停推送 / 握手未出首帧 / 关闭数字 =
    /// 默认图标 + 绿点；已连接且推送中 = 风速百分比 + 按百分比取色 + 绿点。
    /// showPercentBadge 对应设置项 ShowTempInTray（键名保留，语义改为“是否画百分比数字”）。
    /// </summary>
    public void UpdateState(
        float? cpuTemp,
        float? gpuTemp,
        int? dutyCycle,
        int? rpm,
        ConnectionState connState,
        string? portName,
        string? modeName,
        bool isPaused,
        bool showPercentBadge)
    {
        if (_disposed)
        {
            return;
        }

        string cpuStr = cpuTemp.HasValue ? $"{cpuTemp.Value:F0}°C" : "--";
        string gpuStr = gpuTemp.HasValue ? $"{gpuTemp.Value:F0}°C" : "--";
        string modePart = string.IsNullOrWhiteSpace(modeName) ? string.Empty : $" · {modeName}";
        string fanLine;
        if (dutyCycle.HasValue)
        {
            string rpmPart = rpm.HasValue ? $" {rpm.Value}RPM" : string.Empty;
            fanLine = $"风扇转速 {dutyCycle.Value}%{rpmPart}";
        }
        else
        {
            fanLine = connState == ConnectionState.Connected ? "风扇转速: 等待回传" : "风扇转速: --";
        }
        string stateStr = connState switch
        {
            ConnectionState.Connected => $"{portName ?? "蓝牙"} 已连接",
            ConnectionState.Connecting => "蓝牙连接中",
            ConnectionState.Reconnecting => "蓝牙重连中",
            _ => "蓝牙未连接"
        };

        if (isPaused)
        {
            stateStr = $"{stateStr} (已暂停)";
        }

        // 三行清晰排版，风扇转速单独一行。WinForms NotifyIcon.Text 上限 63 字符：
        // 温度行和连接状态行优先保留，放不下就先去掉模式，再截风扇行
        string head = $"CPU {cpuStr} | GPU {gpuStr}\n";
        string tail = $"\n{stateStr}";
        int room = 63 - head.Length - tail.Length;
        string tip;
        if (room > 0)
        {
            string fanRoom = fanLine.Length + modePart.Length <= room
                ? fanLine + modePart
                : fanLine.Length <= room
                    ? fanLine
                    : fanLine[..room];
            tip = head + fanRoom + tail;
        }
        else
        {
            // 端口名异常长时退回整体截断
            tip = $"{head}{fanLine}{modePart}{tail}";
            if (tip.Length > 63)
            {
                tip = tip[..63];
            }
        }

        _notifyIcon.Text = tip;

        _connectMenuItem.Text = connState is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting
            ? "断开蓝牙连接"
            : "连接蓝牙散热器";

        _pauseMenuItem.Text = isPaused ? "恢复温度推送" : "暂停温度推送";

        // 三态图标（计划 1.7）：数字改为风扇风速百分比，与主页“实际 xx%”同源（_actualDutyCycle）
        bool online = connState == ConnectionState.Connected;

        // 未连接 / 断开 / 从未连接（含 Connecting / Reconnecting）：默认应用图标，不置灰、无绿点
        if (!online)
        {
            ApplyDefaultIcon(noDot: true);
            return;
        }

        // 已连接但暂停推送 / 握手未出首帧 / 设置里关掉数字：默认图标 + 绿点
        if (isPaused || !showPercentBadge || dutyCycle is not int duty)
        {
            ApplyDefaultIcon(noDot: false);
            return;
        }

        int percent = Math.Clamp(duty, 0, 100);

        // ≥80% 红、≥50% 琥珀、其余青
        (Color topColor, Color bottomColor) = percent >= 80
            ? (Color.FromArgb(251, 113, 133), Color.FromArgb(225, 29, 72))
            : percent >= 50
                ? (Color.FromArgb(251, 191, 36), Color.FromArgb(217, 119, 6))
                : (Color.FromArgb(34, 211, 238), Color.FromArgb(29, 78, 216));

        string key = $"PCT_{percent}_{topColor.ToArgb()}_{bottomColor.ToArgb()}_dot";
        if (key == _lastBadgeKey)
        {
            return;
        }

        Icon newIcon = RenderPercentBadgeIcon(
            percent.ToString(CultureInfo.InvariantCulture),
            topColor,
            bottomColor);
        Icon? oldDynamic = _dynamicIcon;
        _dynamicIcon = newIcon;
        ApplyTrayIcon(newIcon);
        oldDynamic?.Dispose();
        _lastBadgeKey = key;
    }

    /// <summary>
    /// 默认图标的两种变体：未连接用原图标；已连接（暂停 / 无数字）在右上角叠加绿点。
    /// default+dot 也走 _dynamicIcon 的 Apply / Dispose 路径，关闭或换图标时统一释放 HICON，不泄漏。
    /// </summary>
    private void ApplyDefaultIcon(bool noDot)
    {
        string key = noDot ? "DEFAULT" : "DEFAULT+DOT";
        if (key == _lastBadgeKey)
        {
            return;
        }

        Icon icon;
        Icon? oldDynamic = _dynamicIcon;
        if (noDot)
        {
            icon = _defaultIcon;
            _dynamicIcon = null;
        }
        else
        {
            icon = RenderDefaultWithDotIcon();
            _dynamicIcon = icon;
        }

        // 先换图标再释放旧的动态图标，避免 NotifyIcon 还指向已销毁的 HICON
        ApplyTrayIcon(icon);
        oldDynamic?.Dispose();
        _lastBadgeKey = key;
    }

    /// <summary>默认应用图标铺满 32×32，右上角加连接绿点（已连接但暂停 / 无数字时用）。</summary>
    private Icon RenderDefaultWithDotIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.Clear(Color.Transparent);

        using (Bitmap source = _defaultIcon.ToBitmap())
        {
            g.DrawImage(source, new Rectangle(0, 0, 32, 32));
        }

        using (var dotBrush = new SolidBrush(Color.FromArgb(52, 211, 153)))
        {
            g.FillEllipse(dotBrush, 23f, 3.5f, 5.5f, 5.5f);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            // 立即释放非托管 HICON，杜绝 GDI 句柄泄漏
            DestroyIcon(hIcon);
        }
    }

    /// <summary>闪动用的图标：与正常图标同形状，换成正红底色，看一眼就知道要点开。</summary>
    private static Icon RenderAttentionIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        float pad = 1.6f;
        float box = 32f - pad * 2f;
        float rad = box * 0.24f;
        using (var path = CreateRoundedRect(pad, pad, box, box, rad))
        {
            using (var bgBrush = new LinearGradientBrush(
                new PointF(pad, pad),
                new PointF(pad + box, pad + box),
                Color.FromArgb(248, 113, 113),
                Color.FromArgb(220, 38, 38)))
            {
                g.FillPath(bgBrush, path);
            }

            using var rimPen = new Pen(Color.FromArgb(90, 255, 255, 255), 1.0f);
            g.DrawPath(rimPen, path);
        }

        using var font = new Font("Segoe UI", 18f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        g.DrawString("!", font, textBrush, new RectangleF(0f, 1f, 32f, 30f), sf);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    /// <summary>风速百分比角标：与默认图标同形状的圆角方底 + 对角渐变 + 右上角绿点 + 白色百分比数字。</summary>
    private static Icon RenderPercentBadgeIcon(string text, Color topColor, Color bottomColor)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        // 与主应用图标完全一致的圆角方底比例 + 对角 Fluent 渐变 + 微光边框
        float pad = 1.6f;
        float box = 32f - pad * 2f;
        float rad = box * 0.24f;
        using (var path = CreateRoundedRect(pad, pad, box, box, rad))
        {
            using (var bgBrush = new LinearGradientBrush(
                new PointF(pad, pad),
                new PointF(pad + box, pad + box),
                topColor,
                bottomColor))
            {
                g.FillPath(bgBrush, path);
            }

            using var rimPen = new Pen(Color.FromArgb(75, 255, 255, 255), 1.0f);
            g.DrawPath(rimPen, path);
        }

        // 右上角连接状态绿点（数字角标只在“已连接且推送中”出现，所以恒有绿点）
        using (var dotBrush = new SolidBrush(Color.FromArgb(52, 211, 153)))
        {
            g.FillEllipse(dotBrush, 23f, 3.5f, 5.5f, 5.5f);
        }

        // 清晰居中的白色百分比数字
        float fontSize = text.Length >= 3 ? 11.5f : 15.5f;
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        g.DrawString(text, font, textBrush, new RectangleF(0f, 1.5f, 32f, 30f), sf);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            // 立即释放非托管 HICON，杜绝 GDI 句柄泄漏
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180f, 90f);
        path.AddArc(x + w - d, y, d, d, 270f, 90f);
        path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
        path.AddArc(x, y + h - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    private static Icon LoadEmbeddedIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo is not null)
            {
                using Stream s = streamInfo.Stream;
                return new Icon(s);
            }
        }
        catch
        {
            // fallback
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _flashTimer.Stop();
        _flashTimer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _flashIcon?.Dispose();
        _dynamicIcon?.Dispose();
        _defaultIcon.Dispose();
    }
}

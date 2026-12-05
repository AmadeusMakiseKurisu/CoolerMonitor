using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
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
    private Icon? _dynamicIcon;
    private string? _lastBadgeKey;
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
    }

    public void UpdateState(
        float? cpuTemp,
        float? gpuTemp,
        int? dutyCycle,
        int? rpm,
        ConnectionState connState,
        string? portName,
        string? modeName,
        bool isPaused,
        bool showTempBadge)
    {
        if (_disposed)
        {
            return;
        }

        string cpuStr = cpuTemp.HasValue ? $"{cpuTemp.Value:F0}°C" : "--";
        string gpuStr = gpuTemp.HasValue ? $"{gpuTemp.Value:F0}°C" : "--";
        string fanLine;
        if (dutyCycle.HasValue)
        {
            string rpmPart = rpm.HasValue ? $" {rpm.Value}RPM" : string.Empty;
            fanLine = string.IsNullOrWhiteSpace(modeName)
                ? $"风扇转速 {dutyCycle.Value}%{rpmPart}"
                : $"风扇转速 {dutyCycle.Value}%{rpmPart} · {modeName}";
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

        // 三行清晰排版，风扇转速单独一行；WinForms NotifyIcon.Text 上限 63 字符，严格保护防越界
        string tip = $"CPU {cpuStr} | GPU {gpuStr}\n{fanLine}\n{stateStr}";
        if (tip.Length > 63)
        {
            tip = tip[..63];
        }
        _notifyIcon.Text = tip;

        _connectMenuItem.Text = connState is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting
            ? "断开蓝牙连接"
            : "连接蓝牙散热器";

        _pauseMenuItem.Text = isPaused ? "恢复温度推送" : "暂停温度推送";

        if (!showTempBadge)
        {
            if (_lastBadgeKey != "DEFAULT")
            {
                _notifyIcon.Icon = _defaultIcon;
                _dynamicIcon?.Dispose();
                _dynamicIcon = null;
                _lastBadgeKey = "DEFAULT";
            }
            return;
        }

        float? maxTemp = (cpuTemp, gpuTemp) switch
        {
            (not null, not null) => MathF.Max(cpuTemp.Value, gpuTemp.Value),
            (not null, null) => cpuTemp.Value,
            (null, not null) => gpuTemp.Value,
            _ => null
        };

        string badgeText = maxTemp.HasValue
            ? Math.Clamp((int)MathF.Round(maxTemp.Value), 0, 99).ToString()
            : "--";

        (Color topColor, Color bottomColor) = isPaused
            ? (Color.FromArgb(148, 163, 184), Color.FromArgb(71, 85, 105))
            : maxTemp switch
            {
                null => (Color.FromArgb(100, 116, 139), Color.FromArgb(51, 65, 85)),
                >= 75f => (Color.FromArgb(251, 113, 133), Color.FromArgb(225, 29, 72)),
                >= 58f => (Color.FromArgb(251, 191, 36), Color.FromArgb(217, 119, 6)),
                _ => (Color.FromArgb(34, 211, 238), Color.FromArgb(29, 78, 216))
            };

        bool isOnline = connState == ConnectionState.Connected;
        string key = $"{badgeText}_{topColor.ToArgb()}_{bottomColor.ToArgb()}_{isOnline}";
        if (key == _lastBadgeKey)
        {
            return;
        }

        Icon newIcon = RenderTemperatureBadgeIcon(badgeText, topColor, bottomColor, isOnline);
        Icon? oldDynamic = _dynamicIcon;
        _dynamicIcon = newIcon;
        _notifyIcon.Icon = newIcon;
        oldDynamic?.Dispose();
        _lastBadgeKey = key;
    }

    private static Icon RenderTemperatureBadgeIcon(string text, Color topColor, Color bottomColor, bool isOnline)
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

        // 右上角连接状态绿点
        if (isOnline)
        {
            using var dotBrush = new SolidBrush(Color.FromArgb(52, 211, 153));
            g.FillEllipse(dotBrush, 23f, 3.5f, 5.5f, 5.5f);
        }

        // 清晰居中的白色温度数字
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
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _dynamicIcon?.Dispose();
        _defaultIcon.Dispose();
    }
}

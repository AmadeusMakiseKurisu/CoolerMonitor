using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CoolerMonitor.Controls;

namespace CoolerMonitor.Services;

/// <summary>一条通知：时间、来源、文字、色调。列表里只保留本次运行的通知。</summary>
/// <param name="Source">卡片顶部显示的来源（时间表、智能调节、设备端、系统等），空值已归一为「系统」。</param>
public sealed record NoticeItem(
    DateTime Time,
    string Text,
    ToastTone Tone,
    string Source = "系统")
{
    public string TimeText => Time.ToString("HH:mm:ss");
}

/// <summary>
/// 通知中心的唯一职责是记录与未读状态：最新在前、最多 200 条。
/// 「什么时候亮红点、什么时候闪任务栏」由集成方结合窗口可见性判断，
/// 需要不记红点的通知传入 markUnread: false。
/// </summary>
public sealed class NotificationCenter
{
    public const int MaxItems = 200;

    private bool _hasUnread;

    /// <summary>最新在前，供通知面板直接绑定；变更时抛出 CollectionChanged。</summary>
    public ObservableCollection<NoticeItem> Items { get; } = new();

    /// <summary>是否存在未读通知，点开铃铛面板后清除。</summary>
    public bool HasUnread
    {
        get => _hasUnread;
        private set
        {
            if (_hasUnread == value)
            {
                return;
            }

            _hasUnread = value;
            UnreadChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>未读状态变化（true → false 或 false → true）。</summary>
    public event EventHandler? UnreadChanged;

    /// <summary>有新通知加入（列表头），参数就是新条目；浮窗播放由集成方决定。</summary>
    public event Action<NoticeItem>? Shown;

    /// <summary>
    /// 卡片正文去重（v3.3.2）：卡片顶部已经显示来源标签时，正文里同名的“设备端：”“电脑端：”前缀
    /// 是重复信息，去掉再显示；日志仍用调用方传入的原文（带前缀）。其它来源不动。
    /// </summary>
    public static string StripSourcePrefix(string? text, string? source)
    {
        string content = text ?? string.Empty;
        string normalizedSource = string.IsNullOrWhiteSpace(source) ? "系统" : source.Trim();
        if (normalizedSource is "设备端" or "电脑端")
        {
            string prefix = normalizedSource + "：";
            if (content.StartsWith(prefix, StringComparison.Ordinal))
            {
                return content[prefix.Length..].TrimStart();
            }
        }

        return content;
    }

    /// <param name="source">卡片顶部显示的来源（时间表、智能调节、设备端、系统等），为空时按「系统」处理。</param>
    public void Notify(string text, ToastTone tone = ToastTone.Info, bool markUnread = true, string source = "系统")
    {
        string content = text ?? string.Empty;
        string normalizedSource = string.IsNullOrWhiteSpace(source) ? "系统" : source.Trim();

        // 采集/通信线程也会调用，统一回到 UI 线程改集合
        if (Application.Current is { } app && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(new Action(() => Notify(content, tone, markUnread, normalizedSource)));
            return;
        }

        var item = new NoticeItem(DateTime.Now, content, tone, normalizedSource);
        Items.Insert(0, item);
        while (Items.Count > MaxItems)
        {
            Items.RemoveAt(Items.Count - 1);
        }

        if (markUnread)
        {
            HasUnread = true;
        }

        Shown?.Invoke(item);
    }

    /// <summary>打开通知面板时调用：清红点，不清列表。</summary>
    public void MarkAllRead()
    {
        HasUnread = false;
    }

    /// <summary>清空本次运行的通知列表。</summary>
    public void Clear()
    {
        Items.Clear();
        HasUnread = false;
    }
}

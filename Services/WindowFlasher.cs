using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CoolerMonitor.Services;

/// <summary>
/// 任务栏图标闪动：FlashWindowEx + FLASHW_TIMERNOFG（一直闪到窗口进入前台）。
/// 同一窗口重复 Start 只刷新闪动；窗口 Activated 或显式 Stop 时停止并移除订阅。
/// </summary>
public static class WindowFlasher
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    private const uint FLASHW_STOP = 0;
    private const uint FLASHW_ALL = 3;
    private const uint FLASHW_TIMERNOFG = 12;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    private static readonly ConditionalWeakTable<Window, EventHandler> ActivationHandlers = new();
    private static readonly HashSet<Window> FlashingWindows = [];

    public static void Start(Window? window)
    {
        if (window is null)
        {
            return;
        }

        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(new Action(() => Start(window)));
            return;
        }

        if (!TryGetHandle(window, out IntPtr handle))
        {
            // 窗口句柄还没建好（此时通常也还没最小化），交给集成方在窗口显示后重试
            return;
        }

        if (FlashingWindows.Add(window))
        {
            EventHandler handler = (_, _) => Stop(window);
            ActivationHandlers.AddOrUpdate(window, handler);
            window.Activated += handler;
            window.Closed += handler;
        }

        Flash(handle, FLASHW_ALL | FLASHW_TIMERNOFG);
    }

    public static void Stop(Window? window)
    {
        if (window is null)
        {
            return;
        }

        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(new Action(() => Stop(window)));
            return;
        }

        if (ActivationHandlers.TryGetValue(window, out EventHandler? handler))
        {
            window.Activated -= handler;
            window.Closed -= handler;
            ActivationHandlers.Remove(window);
        }

        FlashingWindows.Remove(window);

        if (TryGetHandle(window, out IntPtr handle))
        {
            Flash(handle, FLASHW_STOP);
        }
    }

    /// <summary>窗口关闭过程中句柄可能已失效，取不到就当作无需闪动。</summary>
    private static bool TryGetHandle(Window window, out IntPtr handle)
    {
        try
        {
            handle = new WindowInteropHelper(window).Handle;
            return handle != IntPtr.Zero;
        }
        catch
        {
            handle = IntPtr.Zero;
            return false;
        }
    }

    private static void Flash(IntPtr handle, uint flags)
    {
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = handle,
            dwFlags = flags,
            uCount = uint.MaxValue,
            dwTimeout = 0
        };

        try
        {
            FlashWindowEx(ref info);
        }
        catch
        {
            // 闪动失败不影响主流程
        }
    }
}

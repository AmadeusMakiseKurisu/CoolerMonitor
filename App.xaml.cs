using System.Windows;
using CoolerMonitor.Models;
using CoolerMonitor.Services;

namespace CoolerMonitor;

public partial class App : Application
{
    private SingleInstanceGuard? _instanceGuard;
    private MainWindow? _mainWindow;

    public static void ApplyTheme(bool isDark)
    {
        var dicts = Current.Resources.MergedDictionaries;
        if (dicts.Count > 0)
        {
            dicts[0] = new ResourceDictionary
            {
                Source = new Uri(isDark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative)
            };
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 全局未捕获异常兜底，绝不直接崩溃或无限弹窗
        DispatcherUnhandledException += (_, args) =>
        {
            _mainWindow?.AppendLog(LogLevel.Error, $"界面异常已拦截: {args.Exception.Message}");
            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
        };

        bool requestedStartupConfig = e.Args.Any(a =>
            a.Equals("--startup-config", StringComparison.OrdinalIgnoreCase));

        _instanceGuard = new SingleInstanceGuard();
        if (!_instanceGuard.IsPrimaryInstance)
        {
            _instanceGuard.SignalExistingInstance(requestedStartupConfig);
            _instanceGuard.Dispose();
            Shutdown(0);
            return;
        }

        AppSettings settings = SettingsStore.Load();
        ApplyTheme(settings.IsDarkTheme);

        bool argMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-m", StringComparison.OrdinalIgnoreCase));
        bool argShow = e.Args.Any(a =>
            a.Equals("--show", StringComparison.OrdinalIgnoreCase));
        bool argNoConnect = e.Args.Any(a =>
            a.Equals("--no-autoconnect", StringComparison.OrdinalIgnoreCase));

        if (requestedStartupConfig)
        {
            // --startup-config：直接进入单窗口内「设置 → 开机启动配置」子页；配置模式不主动连接散热器
            _mainWindow = new MainWindow(settings, startHidden: false, skipAutoConnect: true, initialPage: "StartupConfig", exitOnClose: true);
            MainWindow = _mainWindow;

            _instanceGuard.StartListening(
                () => Dispatcher.InvokeAsync(() => _mainWindow?.ShowAndActivate()),
                () => Dispatcher.InvokeAsync(() => _mainWindow?.ShowStartupConfigPage()));

            SessionEnding += async (_, _) =>
            {
                await _mainWindow.ExitApplicationAsync();
            };

            _mainWindow.Show();
            return;
        }

        bool startHidden = !argShow && (argMinimized || settings.StartMinimized);

        _mainWindow = new MainWindow(settings, startHidden, argNoConnect);
        MainWindow = _mainWindow;

        _instanceGuard.StartListening(
            () => Dispatcher.InvokeAsync(() => _mainWindow?.ShowAndActivate()),
            () => Dispatcher.InvokeAsync(() => _mainWindow?.ShowStartupConfigPage()));

        SessionEnding += async (_, _) =>
        {
            if (_mainWindow is not null)
            {
                await _mainWindow.ExitApplicationAsync();
            }
        };

        if (!startHidden)
        {
            _mainWindow.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceGuard?.Dispose();
        base.OnExit(e);
    }
}

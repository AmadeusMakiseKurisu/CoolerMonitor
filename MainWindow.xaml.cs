using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CoolerMonitor.Controls;
using CoolerMonitor.Models;
using CoolerMonitor.Providers;
using CoolerMonitor.Services;
using CoolerMonitor.Transport;

namespace CoolerMonitor;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly CurveLibrary _library;
    private readonly TemperatureAggregator _aggregator = new();
    private readonly CoolerSerialClient _serialClient = new();
    private readonly TrayIconService _trayService = new();
    private readonly ObservableCollection<string> _logs = new();
    private readonly CancellationTokenSource _appCts = new();
    private CancellationTokenSource _intervalSignalCts = new();
    private readonly DispatcherTimer _dutyDebounceTimer;
    private readonly DispatcherTimer _offDutyDebounceTimer;

    private List<SerialPortOption> _portOptions = new();
    private List<SensorOption> _cpuSensorOptions = new();
    private List<SensorOption> _gpuSensorOptions = new();
    private string _lastSensorSignature = string.Empty;
    private string? _lastDiagnosticLogged;
    private int _gpuMissingStreak;

    private float? _lastCpuTemp;
    private float? _lastGpuTemp;
    private int? _lastDutyCycle;
    private int? _lastRpm;
    private bool _isPaused;
    private bool _isInitializing = true;
    private bool _isExiting;
    private readonly bool _skipAutoConnect;
    private readonly bool _exitOnClose;

    private CoolerDeviceState? _deviceState;
    private bool _isEnhanced;
    private bool _probePending;
    private bool _syncingFromState;
    private bool _rebuildingModeButtons;
    private bool _lastSampleHadData;
    private DateTime _dutyLocalEditUntil;
    private DateTime _offDutyLocalEditUntil;

    // 开机启动配置页（原 StartupConfigDialog 内容）
    private readonly string _startupExePath;
    private readonly string _startupScript;
    private readonly string _startupAiPrompt;
    private ScheduledTaskInspection _taskInspection = new(ScheduledTaskState.NotFound, null, null, false);
    private bool _isStartupInitializing = true;

    // 曲线与挡位页
    private readonly DispatcherTimer _curveDeleteTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private CurveProfile? _selectedCurve;
    private SlotRowViewModel? _selectedSlotRow;
    private bool _curveUiLoading = true;
    private bool _curveDeleteArmed;
    private CurveProfile? _curveDeleteTarget;
    private bool _curveRenameActive;

    // 槽位拖动排序
    private SlotRowViewModel? _dragSlotRow;
    private Point _slotDragStartPoint;
    private Point _slotDragGrabOffset;
    private bool _slotDragActive;
    private List<SlotRowViewModel>? _slotDragOriginalOrder;
    private RowDragAdorner? _slotDragAdorner;
    private AdornerLayer? _slotDragLayer;
    private ListBoxItem? _slotDragRowElement;

    // 智能调节与时间表（PC 端计算，profiles.json v3 持久化）
    private readonly SmartControlEngine _smartEngine = new();
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _slotsSyncTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _librarySaveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private string? _pendingSlotsSyncReason;
    private string? _lastAutoSlotsCommand;
    private int? _pendingModeAfterSlotsSync;
    private bool _smartUiLoading = true;
    private bool _scheduleUiLoading = true;
    private bool _smartModeArmed;
    private int _smartBaseSlot;
    private int? _lastSmartSentDuty;
    private SmartDecision? _lastSmartDecision;
    private string? _appliedScheduleKey;
    private string _scheduleTargetsSignature = string.Empty;
    private ScheduleEntry? _pendingScheduleEntry;
    private bool _scheduleApplying;
    private RestoreMode? _restoreMode;
    private RestoreMode? _pendingRestoreMode;
    private string _pendingRestoreReason = string.Empty;

    // 页面右上角按钮的操作结果提示（几秒后自动隐藏）
    private readonly DispatcherTimer _headerFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private Border? _headerFeedbackHost;

    // 噪音校准（本机 WASAPI 采集；结果只存 noise-calibration.json，不进入固件）
    private readonly NoiseCalibrationService _noiseService = new();
    private readonly ObservableCollection<MicrophoneDeviceInfo> _microphones = new();
    private NoiseCalibrationProfile? _noiseProfile;
    private NoiseCalibrationProfile? _noiseLiveProfile;
    private CancellationTokenSource? _noiseCts;
    private bool _noiseCalibrationRunning;
    private bool _noiseUiLoading = true;
    private int _noiseSettleSeconds = 6;
    private int _noiseSampleSeconds = 3;

    private static readonly int[] NoiseStepDuties = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];

    public string AppVersionText => AppInfo.DisplayVersion;

    public string AppTitleWithVersion => $"压风式散热器助手 {AppVersionText}";

    public string ScheduleSubtitleText =>
        $"按星期与时段切换曲线槽位或手动挡位；支持跨午夜，设备离线时只记录待应用；最多 {ScheduleEntry.MaxEntries} 条。";

    public string ScheduleAddToolTip => $"最多 {ScheduleEntry.MaxEntries} 条时段";

    public ObservableCollection<CurveProfile> Profiles => _library.Profiles;

    public ObservableCollection<GearProfile> Gears => _library.Gears;

    public ObservableCollection<SlotRowViewModel> CurveSlots { get; } = [];

    public SmartControlSettings Smart => _library.Smart;

    public ObservableCollection<ScheduleEntry> Schedules => _library.Schedules;

    public ObservableCollection<ScheduleTargetOption> ScheduleTargets { get; } = [];

    private sealed record RestoreMode(bool IsManual, int SlotNumber, int Duty);

    public MainWindow(AppSettings settings, bool startHidden, bool skipAutoConnect = false, string initialPage = "Monitor", bool exitOnClose = false)
    {
        _settings = settings;
        _skipAutoConnect = skipAutoConnect;
        _exitOnClose = exitOnClose;
        _library = CurveLibraryStore.Load();
        _noiseProfile = NoiseCalibrationStore.Load();

        InitializeComponent();
        DataContext = this;
        Loaded += MainWindow_Loaded;
        _library.Smart.PropertyChanged += (_, _) => UpdateSmartUi();

        _curveDeleteTimer.Tick += (_, _) => DisarmCurveDelete();
        _librarySaveTimer.Tick += (_, _) =>
        {
            _librarySaveTimer.Stop();
            CurveLibraryStore.SaveLight(_library);
        };
        _scheduleTimer.Tick += async (_, _) => await EvaluateScheduleAsync();
        _slotsSyncTimer.Tick += async (_, _) =>
        {
            _slotsSyncTimer.Stop();
            await FlushAutoSyncSlotsAsync();
        };
        _headerFeedbackTimer.Tick += (_, _) =>
        {
            _headerFeedbackTimer.Stop();
            if (_headerFeedbackHost is not null)
            {
                _headerFeedbackHost.Visibility = Visibility.Collapsed;
            }
        };

        _startupExePath = ScheduledTaskHelper.GetCurrentExePath();
        _startupScript = ScheduledTaskHelper.BuildCreateTaskScript(_startupExePath);
        _startupAiPrompt = ScheduledTaskHelper.BuildAiPrompt(_startupExePath);
        CurrentPathText.Text = $"自动绑定当前程序路径: {_startupExePath}";
        StartupCommandTextBox.Text = _startupScript;
        StartupNormalAutostartCheckBox.IsChecked = StartupService.IsEnabled();
        StartupSilentToTrayCheckBox.IsChecked = _settings.StartMinimized;
        _isStartupInitializing = false;

        _dutyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _dutyDebounceTimer.Tick += async (_, _) =>
        {
            _dutyDebounceTimer.Stop();
            await SendDutyAsync();
        };
        _offDutyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _offDutyDebounceTimer.Tick += async (_, _) =>
        {
            _offDutyDebounceTimer.Stop();
            await SendOffDutyAsync();
        };

        PageLogListBox.ItemsSource = _logs;
        ApplySettingsToUi();
        WireEvents();
        RebuildModeButtons();
        UpdateCurveRow();
        UpdateControlAvailability();
        UpdateSyncBadge();
        UpdateSyncBanner();

        _isInitializing = false;
        InitializeCurvePage();
        InitializeSmartPage();
        InitializeSchedulePage();
        InitializeNoisePage();

        // 默认进入监控页；--startup-config 等场景可直接落到指定页面
        NavigateTo(initialPage);

        AppendLog(LogLevel.Info, $"程序已启动 v{AppInfo.Version}（配置文件: {SettingsStore.SettingsFilePath}）");
        if (startHidden)
        {
            AppendLog(LogLevel.Info, "已以静默模式在系统托盘运行");
        }

        _ = InitializeBackgroundAsync();

        // 静默启动（--minimized / 开机自启）时窗口不会触发 Loaded；
        // 时间表必须在这里启动，否则这类用户的时间表永远不会执行。
        _scheduleTimer.Start();
        _ = EvaluateScheduleAsync();
    }

    // === 单窗口导航 ===

    private void NavItem_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            ShowPage(tag);
        }
    }

    private void NavItem_Click(object sender, RoutedEventArgs e)
    {
        // 已选中的导航项再次点击时不会触发 Checked，这里保证能回到对应页面
        if (sender is RadioButton { Tag: string tag })
        {
            ShowPage(tag);
        }
    }

    /// <summary>切换到指定内容页；未知页面回落到监控页。</summary>
    private void NavigateTo(string page)
    {
        switch (page)
        {
            case "Curve": NavCurveItem.IsChecked = true; break;
            case "Smart": NavSmartItem.IsChecked = true; break;
            case "Schedule": NavScheduleItem.IsChecked = true; break;
            case "Noise": NavNoiseItem.IsChecked = true; break;
            case "Settings": NavSettingsItem.IsChecked = true; break;
            case "Log": NavLogItem.IsChecked = true; break;
            case "StartupConfig":
                // 开机启动配置作为设置页的子页，导航仍高亮“设置”
                NavSettingsItem.IsChecked = true;
                break;
            default: NavMonitorItem.IsChecked = true; break;
        }

        ShowPage(page);
    }

    private void ShowPage(string page)
    {
        if (PageContainer is null)
        {
            return;
        }

        MonitorPage.Visibility = page == "Monitor" ? Visibility.Visible : Visibility.Collapsed;
        CurvePage.Visibility = page == "Curve" ? Visibility.Visible : Visibility.Collapsed;
        SmartPage.Visibility = page == "Smart" ? Visibility.Visible : Visibility.Collapsed;
        SchedulePage.Visibility = page == "Schedule" ? Visibility.Visible : Visibility.Collapsed;
        NoisePage.Visibility = page == "Noise" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        StartupConfigPage.Visibility = page == "StartupConfig" ? Visibility.Visible : Visibility.Collapsed;
        LogPage.Visibility = page == "Log" ? Visibility.Visible : Visibility.Collapsed;

        if (page == "StartupConfig")
        {
            // 每次进入都重新检测计划任务/普通自启状态，避免显示过期结果
            _ = RefreshStartupStatusesAsync();
        }

        if (page == "Log" && PageLogListBox.Items.Count > 0)
        {
            PageLogListBox.ScrollIntoView(PageLogListBox.Items[^1]);
        }

        if (page == "Smart")
        {
            RebuildScheduleTargets();
            RebuildSmartBaseCombo();
            UpdateSmartUi();
        }

        if (page == "Schedule")
        {
            RebuildScheduleTargets();
            RebuildSmartBaseCombo();
            UpdateScheduleUi();
        }

        if (page == "Noise")
        {
            UpdateNoiseUi();
            if (_microphones.Count == 0 && !_noiseCalibrationRunning)
            {
                _ = RefreshMicrophonesAsync();
            }
        }
    }

    private void BackToSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateTo("Settings");
    }

    private void WireEvents()
    {
        _serialClient.StateChanged += (state, detail) =>
        {
            Dispatcher.InvokeAsync(() => UpdateConnectionUi(state, detail));
        };

        _serialClient.DutyCycleUpdated += (duty, time) =>
        {
            Dispatcher.InvokeAsync(() => UpdateLegacyDuty(duty));
        };

        _serialClient.RpmUpdated += (duty, rpm) =>
        {
            Dispatcher.InvokeAsync(() => UpdateLiveRpm(duty, rpm));
        };

        _serialClient.DeviceStateUpdated += state =>
        {
            Dispatcher.InvokeAsync(() => UpdateDeviceState(state));
        };

        _serialClient.EnhancedProtocolChanged += enhanced =>
        {
            Dispatcher.InvokeAsync(() => SetEnhancedProtocol(enhanced));
        };

        _serialClient.LogEmitted += (level, msg) =>
        {
            Dispatcher.InvokeAsync(() => AppendLog(level, msg));
        };

        _trayService.OpenRequested += () => Dispatcher.InvokeAsync(ShowAndActivate);
        _trayService.ToggleConnectRequested += () => Dispatcher.InvokeAsync(() => _ = ToggleConnectAsync());
        _trayService.TogglePauseRequested += () => Dispatcher.InvokeAsync(TogglePause);
        _trayService.ExitRequested += () => Dispatcher.InvokeAsync(() => _ = ExitApplicationAsync());
    }

    private void ApplySettingsToUi()
    {
        ThemeIconText.Text = _settings.IsDarkTheme ? "☀" : "🌙";
        _noiseSettleSeconds = Math.Clamp(_settings.NoiseSettleSeconds, 3, 20);
        _noiseSampleSeconds = Math.Clamp(_settings.NoiseSampleSeconds, 2, 10);

        SelectComboByTag(DataSourceComboBox, _settings.DataSource.ToString());
        SelectComboByTag(IntervalComboBox, _settings.RefreshIntervalSeconds.ToString());

        AutoReconnectCheckBox.IsChecked = _settings.AutoReconnect;
        MinimizeToTrayOnCloseCheckBox.IsChecked = _settings.MinimizeToTrayOnClose;
        StartMinimizedCheckBox.IsChecked = _settings.StartMinimized;
        TrayTempIconCheckBox.IsChecked = _settings.ShowTempInTray;
        UpdateCloseButtonTooltip();

        _settings.StartWithWindows = StartupService.IsEnabled();
        _ = RefreshStartupStatusesAsync();
    }

    /// <summary>统一刷新设置页摘要与开机启动子页（计划任务 + 普通自启）的全部状态。</summary>
    private async Task RefreshStartupStatusesAsync()
    {
        ScheduledTaskInspection task = await ScheduledTaskHelper.InspectTaskAsync(_startupExePath);
        bool hasNormal = StartupService.IsEnabled();
        _taskInspection = task;
        _settings.StartWithWindows = hasNormal;

        await Dispatcher.InvokeAsync(() =>
        {
            // 设置页摘要
            if (task.HasActiveTask && hasNormal)
            {
                StartupSummaryText.Text = $"计划任务 (\\{task.TaskName}) + 普通自启（建议二选一）";
                StartupSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            }
            else if (task.State == ScheduledTaskState.ConfiguredPathMismatch)
            {
                StartupSummaryText.Text = $"计划任务 (\\{task.TaskName}) 路径已变化，点右侧更新";
                StartupSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            }
            else if (task.HasActiveTask)
            {
                StartupSummaryText.Text = $"插电计划任务 (\\{task.TaskName}) ✓";
                StartupSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            }
            else if (hasNormal)
            {
                StartupSummaryText.Text = "普通开机自启 ✓";
                StartupSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
            }
            else
            {
                StartupSummaryText.Text = "未开启";
                StartupSummaryText.Foreground = (Brush)FindResource("TextMutedBrush");
            }

            UpdateStartupConfigPage(task, hasNormal);
        });
    }

    /// <summary>把开机启动页内的状态徽标、说明与按钮文案同步到最新检测结果。</summary>
    private void UpdateStartupConfigPage(ScheduledTaskInspection task, bool normalEnabled)
    {
        _isStartupInitializing = true;
        StartupNormalAutostartCheckBox.IsChecked = normalEnabled;
        StartupSilentToTrayCheckBox.IsChecked = _settings.StartMinimized;
        _isStartupInitializing = false;

        switch (task.State)
        {
            case ScheduledTaskState.ConfiguredExact:
                Method1StateText.Text = $"已配置 (\\{task.TaskName}) ✓";
                Method1StateText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                StartupCreateTaskButton.Content = "覆盖更新计划任务 (需 UAC)";
                StartupDeleteTaskButton.Visibility = Visibility.Visible;
                break;

            case ScheduledTaskState.ConfiguredCustomName:
                Method1StateText.Text = $"已生效 (自定义 \\{task.TaskName}) ✓";
                Method1StateText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                StartupCreateTaskButton.Content = "创建标准 \\CoolerMonitor (需 UAC)";
                StartupDeleteTaskButton.Visibility = Visibility.Visible;
                break;

            case ScheduledTaskState.ConfiguredPathMismatch:
                Method1StateText.Text = "路径已变化，请覆盖更新";
                Method1StateText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                StartupCreateTaskButton.Content = "更新任务路径 (需 UAC)";
                StartupDeleteTaskButton.Visibility = Visibility.Visible;
                SetStartupFeedback($"检测到 \\{task.TaskName} 当前指向旧路径 ({task.ConfiguredCommand})，点击「更新任务路径」即可同步为当前位置。", isWarning: true);
                break;

            case ScheduledTaskState.Disabled:
                Method1StateText.Text = "任务已禁用";
                Method1StateText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                StartupCreateTaskButton.Content = "重新启用并覆盖 (需 UAC)";
                StartupDeleteTaskButton.Visibility = Visibility.Visible;
                break;

            default:
                Method1StateText.Text = "未配置";
                Method1StateText.Foreground = (Brush)FindResource("TextMutedBrush");
                StartupCreateTaskButton.Content = "一键创建计划任务 (需 UAC)";
                StartupDeleteTaskButton.Visibility = Visibility.Collapsed;
                break;
        }

        if (task.HasActiveTask && normalEnabled)
        {
            OverallStartupStatusText.Text = "两种自启同时开启（建议二选一）";
            OverallStartupStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            OverallStartupStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 245, 158, 11));
            OverallStartupStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 245, 158, 11));
        }
        else if (task.HasActiveTask)
        {
            OverallStartupStatusText.Text = $"当前: 方法一 (\\{task.TaskName}) ✓";
            OverallStartupStatusText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            OverallStartupStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 16, 185, 129));
            OverallStartupStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 16, 185, 129));
        }
        else if (normalEnabled)
        {
            OverallStartupStatusText.Text = "当前: 方法二 (普通自启) ✓";
            OverallStartupStatusText.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
            OverallStartupStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 59, 130, 246));
            OverallStartupStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 59, 130, 246));
        }
        else
        {
            OverallStartupStatusText.Text = "未启用开机自启";
            OverallStartupStatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            OverallStartupStatusBadge.Background = new SolidColorBrush(Color.FromArgb(26, 100, 116, 139));
            OverallStartupStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(64, 100, 116, 139));
        }
    }

    private async Task InitializeBackgroundAsync()
    {
        await RefreshPortsAsync(selectPreferred: true);

        // 先立即采样一次，填充传感器下拉框与初始温度
        await SampleAndSendOnceAsync(_appCts.Token, allowSend: false);

        if (_settings.AutoConnectOnStart && !_skipAutoConnect)
        {
            SerialPortOption? target = PortComboBox.SelectedItem as SerialPortOption;
            if (target is not null && !target.IsIncomingPort)
            {
                _ = _serialClient.ConnectAsync(target.PortName, target.BluetoothMac, target.DisplayName, _settings.AutoReconnect);
            }
            else
            {
                UpdateConnectionUi(ConnectionState.Disconnected, "未找到目标散热器端口，请手动选择后点击连接");
            }
        }
        else
        {
            UpdateConnectionUi(ConnectionState.Disconnected, "已就绪，点击「连接」开始同步温度");
        }

        _ = RunMonitorLoopAsync(_appCts.Token);
    }

    private async Task RunMonitorLoopAsync(CancellationToken appToken)
    {
        while (!appToken.IsCancellationRequested)
        {
            try
            {
                await SampleAndSendOnceAsync(appToken, allowSend: !_isPaused);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(() => AppendLog(LogLevel.Error, $"采集循环异常已隔离: {ex.Message}"));
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(appToken, _intervalSignalCts.Token);
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_settings.RefreshIntervalSeconds, 1, 30)), linked.Token);
            }
            catch (OperationCanceledException) when (!appToken.IsCancellationRequested)
            {
                // 用户修改了刷新间隔或手动刷新，立刻进入下一轮
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SampleAndSendOnceAsync(CancellationToken ct, bool allowSend)
    {
        TemperatureReading reading = await Task.Run(
            () => _aggregator.Sample(_settings.DataSource, _settings.CpuSensorId, _settings.GpuSensorId),
            ct);

        List<SensorOption> allSensors = _aggregator.LastKnownSensors;

        if (reading.GpuTemp.HasValue)
        {
            _gpuMissingStreak = 0;
        }
        else if (reading.HasSourceData)
        {
            _gpuMissingStreak++;
        }

        bool hasValidTemperature = reading.CpuTemp.HasValue || reading.GpuTemp.HasValue;
        bool sendZeroGpu = _settings.SendZeroWhenGpuSleeps && reading.GpuSleeping && _gpuMissingStreak >= 2;
        bool sent = false;
        if (allowSend && hasValidTemperature && _serialClient.State == ConnectionState.Connected)
        {
            sent = await _serialClient.SendTemperaturesAsync(reading.CpuTemp, reading.GpuTemp, sendZeroGpu, ct);
            await ApplySmartControlAsync(MaxTemperature(reading.CpuTemp, reading.GpuTemp), ct);
        }

        _lastSampleHadData = hasValidTemperature;
        _serialClient.SetHeartbeatEnabled(
            !_isPaused &&
            _lastSampleHadData &&
            _serialClient.State == ConnectionState.Connected);

        await Dispatcher.InvokeAsync(() =>
        {
            SyncSensorCombosIfChanged(allSensors);
            UpdateTemperatureUi(reading, sent);
            RefreshTray();
        });
    }

    private void SyncSensorCombosIfChanged(List<SensorOption> allSensors)
    {
        if (allSensors.Count == 0)
        {
            return;
        }

        string signature = string.Join("|", allSensors.Select(s => s.Id));
        if (signature == _lastSensorSignature)
        {
            return;
        }

        _lastSensorSignature = signature;
        bool prevInit = _isInitializing;
        _isInitializing = true;

        try
        {
            // 仅显示真正的 CPU / GPU 传感器，屏蔽硬盘 (HDD/SSD)、主板 PCH 等无关项
            var cpuCandidates = allSensors
                .Where(s => s.IsCpuCandidate)
                .OrderBy(GetCpuSensorRank)
                .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var gpuCandidates = allSensors
                .Where(s => s.IsGpuCandidate)
                .OrderBy(GetGpuSensorRank)
                .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 若笔记本独显处于休眠导致暂未上报 GPU 传感器，保留已选传感器占位，避免误选其他项
            if (gpuCandidates.Count == 0 && !string.IsNullOrWhiteSpace(_settings.GpuSensorId))
            {
                var (tag, hint) = Aida64RegistrySource.DescribeSensor(_settings.GpuSensorId, _settings.GpuSensorId, isCpu: false, isGpu: true);
                gpuCandidates.Add(new SensorOption(
                    _settings.GpuSensorId,
                    "独显休眠中",
                    0f,
                    IsCpuCandidate: false,
                    IsGpuCandidate: true,
                    ShortTag: string.IsNullOrEmpty(tag) ? "休眠" : tag,
                    HintText: string.IsNullOrEmpty(hint) ? "独显当前节能休眠，唤醒后自动恢复" : $"{hint} · 休眠中"));
            }

            _cpuSensorOptions = cpuCandidates.Count > 0 ? cpuCandidates : allSensors;
            _gpuSensorOptions = gpuCandidates;

            CpuSensorComboBox.ItemsSource = _cpuSensorOptions;
            GpuSensorComboBox.ItemsSource = _gpuSensorOptions;

            SensorOption? selectedCpu =
                _cpuSensorOptions.FirstOrDefault(s => s.Id.Equals(_settings.CpuSensorId, StringComparison.OrdinalIgnoreCase))
                ?? _cpuSensorOptions.FirstOrDefault(s => s.Id.Equals("TCPUPKG", StringComparison.OrdinalIgnoreCase))
                ?? _cpuSensorOptions.FirstOrDefault(s => s.Id.Equals("TCPUDIE", StringComparison.OrdinalIgnoreCase))
                ?? _cpuSensorOptions.FirstOrDefault();

            SensorOption? selectedGpu =
                _gpuSensorOptions.FirstOrDefault(s => s.Id.Equals(_settings.GpuSensorId, StringComparison.OrdinalIgnoreCase))
                ?? _gpuSensorOptions.FirstOrDefault(s => s.Id.Equals("TGPU1DIO", StringComparison.OrdinalIgnoreCase))
                ?? _gpuSensorOptions.FirstOrDefault(s => s.Id.Equals("TGPU1HOT", StringComparison.OrdinalIgnoreCase))
                ?? _gpuSensorOptions.FirstOrDefault();

            CpuSensorComboBox.SelectedItem = selectedCpu;
            GpuSensorComboBox.SelectedItem = selectedGpu;
            UpdateSensorHints(selectedCpu, selectedGpu);

            if (selectedCpu is not null) _settings.CpuSensorId = selectedCpu.Id;
            if (selectedGpu is not null) _settings.GpuSensorId = selectedGpu.Id;
        }
        finally
        {
            _isInitializing = prevInit;
        }
    }

    private void UpdateSensorHints(SensorOption? cpu, SensorOption? gpu)
    {
        if (cpu is not null)
        {
            CpuSensorHintText.Text = cpu.FullHint;
            CpuSensorComboBox.ToolTip = cpu.FullHint;
        }
        else
        {
            CpuSensorHintText.Text = "等待 AIDA64 上报 CPU 传感器...";
            CpuSensorComboBox.ToolTip = null;
        }

        if (gpu is not null)
        {
            GpuSensorHintText.Text = gpu.FullHint;
            GpuSensorComboBox.ToolTip = gpu.FullHint;
        }
        else
        {
            GpuSensorHintText.Text = "等待 AIDA64 上报 GPU 传感器...";
            GpuSensorComboBox.ToolTip = null;
        }
    }

    private static int GetCpuSensorRank(SensorOption s)
    {
        if (s.Id.Equals("TCPUPKG", StringComparison.OrdinalIgnoreCase)) return 0;
        if (s.Id.Equals("TCPUDIE", StringComparison.OrdinalIgnoreCase) || s.Id.Equals("TCPUCCD1", StringComparison.OrdinalIgnoreCase)) return 1;
        if (s.Id.Equals("TCPUIAC", StringComparison.OrdinalIgnoreCase)) return 2;
        if (s.Id.Equals("TCPU", StringComparison.OrdinalIgnoreCase)) return 3;
        if (s.Id.StartsWith("TCC", StringComparison.OrdinalIgnoreCase)) return 4;
        if (s.Id.Equals("TCPUGTC", StringComparison.OrdinalIgnoreCase)) return 5;
        return 6;
    }

    private static int GetGpuSensorRank(SensorOption s)
    {
        if (s.Id.Equals("TGPU1DIO", StringComparison.OrdinalIgnoreCase)) return 0;
        if (s.Id.Equals("TGPU1HOT", StringComparison.OrdinalIgnoreCase)) return 1;
        if (s.Id.Equals("TGPU1", StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    private void UpdateTemperatureUi(TemperatureReading reading, bool sent)
    {
        _lastCpuTemp = reading.CpuTemp;
        _lastGpuTemp = reading.GpuTemp;

        CpuSensorNameText.Text = reading.CpuSensorLabel;
        if (reading.CpuTemp.HasValue)
        {
            Brush cpuBrush = GetThermalBrush(reading.CpuTemp.Value, isGpu: false);
            CpuTempValueText.Text = reading.CpuTemp.Value.ToString("F1");
            CpuTempValueText.Foreground = cpuBrush;
            CpuTempUnitText.Visibility = Visibility.Visible;
            CpuSparkline.StrokeBrush = cpuBrush;
            CpuSparkline.PushValue(reading.CpuTemp.Value);
        }
        else
        {
            CpuTempValueText.Text = "--";
            CpuTempValueText.Foreground = (Brush)FindResource("TextMutedBrush");
            CpuTempUnitText.Visibility = Visibility.Visible;
        }

        GpuSensorNameText.Text = reading.GpuSensorLabel;
        if (reading.GpuTemp.HasValue)
        {
            Brush gpuBrush = GetThermalBrush(reading.GpuTemp.Value, isGpu: true);
            GpuTempValueText.Text = reading.GpuTemp.Value.ToString("F1");
            GpuTempValueText.Foreground = gpuBrush;
            GpuTempUnitText.Visibility = Visibility.Visible;
            GpuSparkline.StrokeBrush = gpuBrush;
            GpuSparkline.PushValue(reading.GpuTemp.Value);
        }
        else if (reading.GpuSleeping)
        {
            GpuTempValueText.Text = "休眠";
            GpuTempValueText.Foreground = (Brush)FindResource("TextMutedBrush");
            GpuTempUnitText.Visibility = Visibility.Collapsed;
        }
        else
        {
            GpuTempValueText.Text = "--";
            GpuTempValueText.Foreground = (Brush)FindResource("TextMutedBrush");
            GpuTempUnitText.Visibility = Visibility.Visible;
        }

        // 顶部统一状态条的温度摘要（与卡片使用同一温度色规则，不新增色值）
        TopCpuTempText.Text = reading.CpuTemp.HasValue ? $"{reading.CpuTemp.Value:F1}°" : "--";
        TopCpuTempText.Foreground = reading.CpuTemp.HasValue
            ? GetThermalBrush(reading.CpuTemp.Value, isGpu: false)
            : (Brush)FindResource("TextMutedBrush");

        TopGpuTempText.Text = reading.GpuTemp.HasValue
            ? $"{reading.GpuTemp.Value:F1}°"
            : (reading.GpuSleeping ? "休眠" : "--");
        TopGpuTempText.Foreground = reading.GpuTemp.HasValue
            ? GetThermalBrush(reading.GpuTemp.Value, isGpu: true)
            : (Brush)FindResource("TextMutedBrush");

        if (!reading.HasSourceData)
        {
            FooterStatusText.Text = reading.DiagnosticMessage ?? "等待温度数据源...";
            if (reading.DiagnosticMessage != _lastDiagnosticLogged)
            {
                _lastDiagnosticLogged = reading.DiagnosticMessage;
                AppendLog(LogLevel.Warning, FooterStatusText.Text);
            }
        }
        else
        {
            if (_lastDiagnosticLogged is not null)
            {
                _lastDiagnosticLogged = null;
                AppendLog(LogLevel.Success, $"温度数据源已恢复 ({reading.ActiveSourceName})");
            }

            string cpuPart = reading.CpuTemp.HasValue ? $"CPU {reading.CpuTemp.Value:F1}°C" : "CPU --";
            string gpuPart = reading.GpuTemp.HasValue ? $"GPU {reading.GpuTemp.Value:F1}°C" : (reading.GpuSleeping ? "GPU 休眠" : "GPU --");
            string pushTag = _isPaused ? "已暂停推送" : (sent ? "已推送" : "仅本地监测");
            FooterStatusText.Text = $"{reading.Timestamp:HH:mm:ss} · {reading.ActiveSourceName} · {cpuPart} / {gpuPart} ({pushTag})";
        }

        UpdateCurvePageLive();
        UpdateSmartUi();
    }

    private void UpdateConnectionUi(ConnectionState state, string detail)
    {
        ConnectionDetailText.Text = detail;
        TopStatusDetailText.Text = detail;

        switch (state)
        {
            case ConnectionState.Connected:
                HeaderStatusText.Text = $"已连接 · {_serialClient.ActivePortName}";
                HeaderStatusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                HeaderStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 16, 185, 129));
                HeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 16, 185, 129));
                ConnectButton.Content = "断开";
                ConnectButton.Style = (Style)FindResource("DangerButtonStyle");
                ConnectButton.IsEnabled = true;
                PortComboBox.IsEnabled = false;
                _probePending = true;
                _lastAutoSlotsCommand = null;
                break;

            case ConnectionState.Connecting:
                HeaderStatusText.Text = "连接中...";
                HeaderStatusDot.Fill = new SolidColorBrush(Color.FromRgb(59, 130, 246));
                HeaderStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 59, 130, 246));
                HeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 59, 130, 246));
                ConnectButton.Content = "连接中";
                ConnectButton.Style = (Style)FindResource("PrimaryButtonStyle");
                ConnectButton.IsEnabled = false;
                PortComboBox.IsEnabled = false;
                _probePending = false;
                break;

            case ConnectionState.Reconnecting:
                HeaderStatusText.Text = "自动重连中";
                HeaderStatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                HeaderStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 245, 158, 11));
                HeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 245, 158, 11));
                ConnectButton.Content = "停止重连";
                ConnectButton.Style = (Style)FindResource("DangerButtonStyle");
                ConnectButton.IsEnabled = true;
                PortComboBox.IsEnabled = false;
                _probePending = false;
                break;

            default:
                HeaderStatusText.Text = "未连接";
                HeaderStatusDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
                HeaderStatusBadge.Background = new SolidColorBrush(Color.FromArgb(26, 100, 116, 139));
                HeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(64, 100, 116, 139));
                ConnectButton.Content = "连接";
                ConnectButton.Style = (Style)FindResource("PrimaryButtonStyle");
                ConnectButton.IsEnabled = true;
                PortComboBox.IsEnabled = true;
                _deviceState = null;
                _lastDutyCycle = null;
                _lastRpm = null;
                _isEnhanced = false;
                _probePending = false;
                _lastAutoSlotsCommand = null;
                _pendingModeAfterSlotsSync = null;
                _slotsSyncTimer.Stop();
                DutyValueText.Text = "--";
                SetRpmDisplays(null, null);
                PwmText.Text = "--";
                SetDutySliderValue(0);
                _smartModeArmed = false;
                _lastSmartSentDuty = null;
                _lastSmartDecision = null;
                _smartEngine.Reset();
                break;
        }

        UpdateControlAvailability();
        UpdateSyncBadge();
        UpdateSyncBanner();
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
        UpdateSmartUi();
        UpdateScheduleUi();

        if (state == ConnectionState.Connected)
        {
            _ = TryApplyPendingScheduleAsync();
        }
    }

    private void SetEnhancedProtocol(bool enhanced)
    {
        _isEnhanced = enhanced;
        _probePending = false;
        if (!enhanced)
        {
            _deviceState = null;
            _lastDutyCycle = null;
        }

        UpdateControlAvailability();
        UpdateSyncBadge();
        UpdateSyncBanner();
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
        UpdateSmartUi();
        UpdateScheduleUi();

        if (enhanced)
        {
            _ = TryApplyPendingScheduleAsync();
        }
    }

    private void UpdateDeviceState(CoolerDeviceState state)
    {
        _deviceState = state;
        _isEnhanced = true;
        _probePending = false;
        _lastDutyCycle = state.Duty;
        _lastRpm = FanCurve.DutyToRpm(state.Duty);

        if (_smartBaseSlot <= 0 && !state.IsManual && state.SlotNumber >= 1)
        {
            _smartBaseSlot = state.SlotNumber;
        }

        _syncingFromState = true;
        try
        {
            if (DateTime.Now >= _dutyLocalEditUntil && !_dutyDebounceTimer.IsEnabled)
            {
                DutySlider.Value = state.Duty;
            }

            DutyValueText.Text = $"{state.Duty}%";
            SetRpmDisplays(state.Duty, FanSpec.EstimateRpm(state.Duty));
            if (DateTime.Now >= _offDutyLocalEditUntil && !_offDutyDebounceTimer.IsEnabled)
            {
                OffDutySlider.Value = state.OffDuty;
                OffDutyValueText.Text = $"{state.OffDuty}%";
            }

            if (!PeriodTextBox.IsKeyboardFocusWithin)
            {
                PeriodTextBox.Text = state.PeriodSeconds.ToString(CultureInfo.InvariantCulture);
            }

            if (!FrequencyTextBox.IsKeyboardFocusWithin)
            {
                FrequencyTextBox.Text = state.FrequencyHz.ToString(CultureInfo.InvariantCulture);
            }

            PwmText.Text = FormatFrequency(state.FrequencyHz);
        }
        finally
        {
            _syncingFromState = false;
        }

        UpdateModeButtonsFromState();
        UpdateControlAvailability();
        UpdateSyncBadge();
        UpdateSyncBanner();
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
        UpdateSmartUi();
        UpdateScheduleUi();

        if (_pendingRestoreMode is not null)
        {
            _ = TryApplyPendingRestoreAsync();
        }
    }

    private void SetRpmDisplays(int? duty, int? rpm)
    {
        RpmText.Text = rpm.HasValue ? $"{rpm.Value:N0} RPM" : "-- RPM";
        if (TopRpmText is not null)
        {
            TopRpmText.Text = duty.HasValue && rpm.HasValue
                ? $"{duty.Value}% · {rpm.Value:N0} RPM"
                : "--";
        }
    }

    private void UpdateLiveRpm(int duty, int rpm)
    {
        _lastDutyCycle = duty;
        // 设备只回传占空比；RPM 统一由 FanSpec 换算，与固件保持同一舍入规则。
        int convertedRpm = FanCurve.DutyToRpm(duty);
        _lastRpm = convertedRpm;

        // 手动滑杆拖动/防抖期间让用户自己的数值占优，等下一次稳定上报再对齐
        if (DateTime.Now < _dutyLocalEditUntil || _dutyDebounceTimer.IsEnabled)
        {
            UpdateCurvePageLive();
            return;
        }

        SetDutySliderValue(duty);
        DutyValueText.Text = $"{duty}%";
        SetRpmDisplays(duty, convertedRpm);
        RefreshTray();
        UpdateCurvePageLive();
    }

    private void UpdateLegacyDuty(int duty)
    {
        _lastDutyCycle = duty;
        _lastRpm = FanCurve.DutyToRpm(duty);
        if (_isEnhanced)
        {
            return;
        }

        DutyValueText.Text = $"{duty}%";
        SetRpmDisplays(duty, FanCurve.DutyToRpm(duty));
        SetDutySliderValue(duty);
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
    }

    private static string FormatFrequency(int hz)
    {
        return hz >= 1000
            ? string.Create(CultureInfo.InvariantCulture, $"PWM {hz / 1000.0:F1} kHz")
            : string.Create(CultureInfo.InvariantCulture, $"PWM {hz} Hz");
    }

    private void SetDutySliderValue(double value)
    {
        _syncingFromState = true;
        DutySlider.Value = Math.Clamp(value, 0, 100);
        _syncingFromState = false;
    }

    private void UpdateControlAvailability()
    {
        bool enhanced = _isEnhanced && _serialClient.State == ConnectionState.Connected;
        ModeButtonsPanel.IsEnabled = enhanced;
        DutySlider.IsEnabled = enhanced && _deviceState?.IsManual == true;
        OffDutySlider.IsEnabled = enhanced;
        PeriodTextBox.IsEnabled = enhanced;
        FrequencyTextBox.IsEnabled = enhanced;
        EditCurveButton.IsEnabled = true;
    }

    private void UpdateSyncBadge()
    {
        if (SyncBadgeText is null || SyncDot is null)
        {
            return;
        }

        if (_serialClient.State != ConnectionState.Connected)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            SyncBadgeText.Text = _serialClient.State == ConnectionState.Reconnecting ? "重连中" : "未连接";
            SyncBadgeText.Foreground = (Brush)FindResource("TextMutedBrush");
            return;
        }

        if (!_isEnhanced)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            SyncBadgeText.Text = _probePending ? "检测中" : "仅温度";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            return;
        }

        if (_deviceState is null)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            SyncBadgeText.Text = "等待状态";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            return;
        }

        if (_pendingScheduleEntry is not null)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            SyncBadgeText.Text = "待应用";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            return;
        }

        if (_pendingRestoreMode is not null)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            SyncBadgeText.Text = "待恢复";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            return;
        }

        // “已同步”只表示槽位表一致；Smart/时间表正在接管时显示控制权，
        // 设备与本地槽位不一致时显示待同步，避免与下方同步提示条矛盾。
        if (!LibraryMatchesDevice())
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            SyncBadgeText.Text = "待同步";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            return;
        }

        if (_appliedScheduleKey is not null)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(102, 204, 255));
            SyncBadgeText.Text = "时间表控制";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(102, 204, 255));
            return;
        }

        if (Smart.Enabled)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(102, 204, 255));
            SyncBadgeText.Text = "智能调控";
            SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(102, 204, 255));
            return;
        }

        SyncDot.Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        SyncBadgeText.Text = "已同步";
        SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
    }

    private void UpdateSyncBanner()
    {
        bool mismatch = _isEnhanced &&
                        _serialClient.State == ConnectionState.Connected &&
                        _deviceState is not null &&
                        !LibraryMatchesDevice();
        SyncBanner.Visibility = mismatch ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool LibraryMatchesDevice()
    {
        if (_deviceState is null || _deviceState.SlotCount != _library.Slots.Count)
        {
            return false;
        }

        for (int i = 0; i < _library.Slots.Count; i++)
        {
            SlotAssignment assignment = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(assignment.ProfileId);
            if (profile is null ||
                !string.Equals(_deviceState.Slots[i].Name, assignment.Name, StringComparison.Ordinal) ||
                !FanCurve.AreEqual(_deviceState.Slots[i].Points, profile.Points))
            {
                return false;
            }
        }

        return true;
    }

    private void RebuildModeButtons()
    {
        _rebuildingModeButtons = true;
        ModeButtonsPanel.Children.Clear();

        for (int i = 0; i < _library.Slots.Count; i++)
        {
            SlotAssignment slot = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            var button = new RadioButton
            {
                Style = (Style)FindResource("FluentSegmentStyle"),
                GroupName = "CoolerMode",
                Content = slot.Name,
                Tag = (i + 1).ToString(CultureInfo.InvariantCulture),
                ToolTip = profile is null ? slot.Name : $"{slot.Name} · {profile.Name}"
            };
            button.Checked += ModeButton_Checked;
            ModeButtonsPanel.Children.Add(button);
        }

        var manualButton = new RadioButton
        {
            Style = (Style)FindResource("FluentSegmentStyle"),
            GroupName = "CoolerMode",
            Content = "手动",
            Tag = "M",
            ToolTip = "手动模式固定在最后一档"
        };
        manualButton.Checked += ModeButton_Checked;
        ModeButtonsPanel.Children.Add(manualButton);

        _rebuildingModeButtons = false;
        UpdateModeButtonsFromState();
    }

    private void UpdateModeButtonsFromState()
    {
        string? active = _deviceState is null
            ? null
            : _deviceState.IsManual
                ? "M"
                : _deviceState.SlotNumber.ToString(CultureInfo.InvariantCulture);

        _rebuildingModeButtons = true;
        foreach (object child in ModeButtonsPanel.Children)
        {
            if (child is RadioButton button)
            {
                button.IsChecked = string.Equals(button.Tag?.ToString(), active, StringComparison.Ordinal);
            }
        }

        _rebuildingModeButtons = false;
    }

    private async void ModeButton_Checked(object sender, RoutedEventArgs e)
    {
        if (_rebuildingModeButtons || _isInitializing)
        {
            return;
        }

        if (_noiseCalibrationRunning)
        {
            UpdateModeButtonsFromState();
            return;
        }

        if (Smart.Enabled)
        {
            UpdateCurveStatus("智能调节运行中，请先关闭智能调节再切换设备模式");
            UpdateModeButtonsFromState();
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        if ((sender as FrameworkElement)?.Tag is not string tag)
        {
            return;
        }

        string command = tag == "M" ? "#MODE M" : $"#MODE {tag}";
        bool ok = await _serialClient.SendCommandAsync(command);
        if (!ok)
        {
            AppendLog(LogLevel.Warning, $"模式切换指令发送失败: {command}");
            UpdateModeButtonsFromState();
            return;
        }

        if (Smart.Enabled && tag != "M")
        {
            _smartModeArmed = false;
            AppendLog(LogLevel.Info, "智能调节正在运行：将在下一次采样时接管为手动并下发修正后的 #DUTY");
        }
    }

    private void UpdateCurveRow()
    {
        if (_deviceState?.IsManual == true)
        {
            CurveProfileNameText.Text = "手动模式";
            CurveSummaryText.Text = "不执行自动曲线";
            return;
        }

        if (_deviceState is null)
        {
            if (_serialClient.State == ConnectionState.Connected && !_isEnhanced)
            {
                CurveProfileNameText.Text = "旧固件";
                CurveSummaryText.Text = "仅温度回传，刷入增强固件后可调控";
                return;
            }

            if (_library.Slots.Count > 0)
            {
                CurveProfile? first = _library.GetProfile(_library.Slots[0].ProfileId);
                CurveProfileNameText.Text = first?.Name ?? "--";
                CurveSummaryText.Text = first?.Summary ?? string.Empty;
            }
            else
            {
                CurveProfileNameText.Text = "无自动槽位";
                CurveSummaryText.Text = "点击“编辑…”添加槽位与曲线";
            }

            return;
        }

        if (_deviceState.SlotNumber >= 1 && _deviceState.SlotNumber <= _library.Slots.Count)
        {
            SlotAssignment slot = _library.Slots[_deviceState.SlotNumber - 1];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            CurveProfileNameText.Text = profile?.Name ?? slot.Name;
            CurveSummaryText.Text = profile?.Summary ?? string.Empty;
            return;
        }

        CurveProfileNameText.Text = "--";
        CurveSummaryText.Text = string.Empty;
    }

    // === 曲线与挡位页 ===

    private void InitializeCurvePage()
    {
        _curveUiLoading = true;
        RebuildCurveSlots();
        CurveEditor.CurrentTemperature = GetCurveTemperature();
        CurveProfile? profile = _selectedSlotRow?.Profile ?? _library.Profiles.FirstOrDefault();
        CurveSelectCombo.SelectedItem = profile;
        LoadCurveEditor(profile);
        _curveUiLoading = false;
        UpdateCurveSyncHint();
        UpdateCurveTempStatus();
        UpdateCurveStatus($"本地曲线库 v{_library.Version}（占空比编辑）· {_library.Profiles.Count} 条曲线 / {CurveSlots.Count} 个槽位");
    }

    private void RebuildCurveSlots()
    {
        bool previous = _curveUiLoading;
        _curveUiLoading = true;
        CurveSlots.Clear();
        foreach (SlotAssignment assignment in _library.Slots)
        {
            CurveProfile? profile = _library.GetProfile(assignment.ProfileId);
            if (profile is null)
            {
                continue;
            }

            var row = new SlotRowViewModel
            {
                Position = CurveSlots.Count + 1,
                Profile = profile,
                SlotName = assignment.Name
            };
            row.SetNameValidation(true, null);
            CurveSlots.Add(row);
        }

        int index = 0;
        if (_deviceState is { IsManual: false, SlotNumber: >= 1 } && _deviceState.SlotNumber <= CurveSlots.Count)
        {
            index = _deviceState.SlotNumber - 1;
        }

        _selectedSlotRow = CurveSlots.Count > 0 ? CurveSlots[index] : null;
        CurveSlotListBox.SelectedItem = _selectedSlotRow;
        _curveUiLoading = previous;
    }

    private void LoadCurveEditor(CurveProfile? profile)
    {
        if (_curveRenameActive)
        {
            EndCurveRename(false);
        }

        if (_curveDeleteArmed && !ReferenceEquals(_curveDeleteTarget, profile))
        {
            DisarmCurveDelete();
        }

        bool previous = _curveUiLoading;
        _curveUiLoading = true;
        _selectedCurve = profile;
        CurveSelectCombo.SelectedItem = profile;
        CurveEditor.Points = profile?.Points;
        CurveEditor.SelectedIndex = 0;
        PointSelector.SelectedIndex = 0;
        UpdatePointBoxes();

        bool hasProfile = profile is not null;
        CurveEditor.IsEnabled = hasProfile;
        CurveSelectCombo.IsEnabled = hasProfile;
        PointSelector.IsEnabled = hasProfile;
        PointTempBox.IsEnabled = hasProfile;
        PointRpmBox.IsEnabled = hasProfile;
        DeleteCurveButton.IsEnabled = hasProfile;
        _curveUiLoading = previous;
    }

    private void CurveSelectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_curveUiLoading)
        {
            return;
        }

        if (CurveSelectCombo.SelectedItem is CurveProfile profile && !ReferenceEquals(profile, _selectedCurve))
        {
            LoadCurveEditor(profile);
            UpdateCurveTempStatus();
        }
    }

    private void CurveSlotListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_curveUiLoading)
        {
            return;
        }

        _selectedSlotRow = CurveSlotListBox.SelectedItem as SlotRowViewModel;
        if (_selectedSlotRow?.Profile is CurveProfile profile)
        {
            CurveSelectCombo.SelectedItem = profile;
            LoadCurveEditor(profile);
        }

        UpdateCurveTempStatus();
    }

    private void SlotCurveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_curveUiLoading || _isInitializing)
        {
            return;
        }

        if (sender is ComboBox { DataContext: SlotRowViewModel row, SelectedItem: CurveProfile profile })
        {
            if (!ReferenceEquals(row.Profile, profile))
            {
                row.Profile = profile;
            }

            row.RefreshCurveSummary();
            if (ReferenceEquals(row, _selectedSlotRow))
            {
                CurveSelectCombo.SelectedItem = profile;
                LoadCurveEditor(profile);
            }

            CommitSlots("槽位曲线已更新");
        }
    }

    private void SlotNameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_curveUiLoading)
        {
            return;
        }

        if (!ValidateCurveSlotNames())
        {
            UpdateCurveStatus("槽位名称不合法，尚未保存（ASCII、最多 8 字符、不可重复、不可为 MANUAL）");
            return;
        }

        CommitSlots("槽位名称已更新");
    }

    private bool ValidateCurveSlotNames()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool allValid = true;
        foreach (SlotRowViewModel row in CurveSlots)
        {
            string name = row.SlotName.Trim();
            if (!NameRules.IsValidSlotName(name, out string? error))
            {
                row.SetNameValidation(false, error);
                allValid = false;
                continue;
            }

            if (!used.Add(name))
            {
                row.SetNameValidation(false, "槽位名称不能重复");
                allValid = false;
                continue;
            }

            row.SetNameValidation(true, null);
        }

        return allValid;
    }

    private void AddSlotButton_Click(object sender, RoutedEventArgs e)
    {
        if (CurveSlots.Count >= NameRules.MaxSlots)
        {
            UpdateCurveStatus($"最多 {NameRules.MaxSlots} 个自动槽位");
            return;
        }

        CurveProfile? profile = _selectedSlotRow?.Profile ?? _selectedCurve ?? _library.Profiles.FirstOrDefault();
        if (profile is null)
        {
            UpdateCurveStatus("曲线库为空，无法添加槽位");
            return;
        }

        var used = new HashSet<string>(CurveSlots.Select(r => r.SlotName), StringComparer.OrdinalIgnoreCase);
        string name = CurveLibrary.MakeUniqueSlotName($"SLOT{CurveSlots.Count + 1}", used);
        var row = new SlotRowViewModel
        {
            Position = CurveSlots.Count + 1,
            Profile = profile,
            SlotName = name
        };
        row.SetNameValidation(true, null);
        CurveSlots.Add(row);
        CurveSlotListBox.SelectedItem = row;
        CommitSlots("已添加槽位");
    }

    private void DeleteSlotButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SlotRowViewModel row)
        {
            return;
        }

        if (CurveSlots.Count <= NameRules.MinSlots)
        {
            UpdateCurveStatus($"至少保留 {NameRules.MinSlots} 个自动槽位");
            return;
        }

        int removedIndex = CurveSlots.IndexOf(row);
        int? activeSlot = _deviceState is { IsManual: false, SlotNumber: >= 1 } &&
                          _deviceState.SlotNumber <= CurveSlots.Count
            ? _deviceState.SlotNumber
            : null;

        var oldOrder = CurveSlots.ToList();
        CurveSlots.Remove(row);
        RenumberCurveSlots();
        RemapSlotTargets(oldOrder);

        if (activeSlot.HasValue)
        {
            int newMode = activeSlot.Value;
            if (removedIndex + 1 == activeSlot.Value)
            {
                // 删除的是当前槽位：停在同一位置，取后继槽位；删的是最后一个则取新的最后一个。
                newMode = Math.Min(activeSlot.Value, CurveSlots.Count);
            }
            else if (removedIndex + 1 < activeSlot.Value)
            {
                // 删除的是当前槽位之前的槽位：当前曲线整体前移一位。
                newMode--;
            }

            newMode = Math.Clamp(newMode, 1, Math.Max(1, CurveSlots.Count));
            if (newMode != activeSlot.Value)
            {
                _pendingModeAfterSlotsSync = newMode;
            }
        }

        if (ReferenceEquals(row, _selectedSlotRow))
        {
            _selectedSlotRow = CurveSlots.FirstOrDefault();
            CurveSlotListBox.SelectedItem = _selectedSlotRow;
        }

        bool committed = CommitSlots("槽位已删除");
        if (!committed || !_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            _pendingModeAfterSlotsSync = null;
        }
    }

    private void RemapGearTargets(int removedIndex)
    {
        if (removedIndex < 0)
        {
            return;
        }

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) ||
                kind != ScheduleTargetKind.Gear)
            {
                continue;
            }

            int oldIndex = number - 1;
            if (oldIndex == removedIndex)
            {
                entry.Enabled = false;
                entry.Target = ScheduleTarget.GearKey(1);
            }
            else if (oldIndex > removedIndex)
            {
                entry.Target = ScheduleTarget.GearKey(number - 1);
            }
        }

        if (Smart.BaseGearNumber > 0)
        {
            int oldIndex = Smart.BaseGearNumber - 1;
            if (oldIndex == removedIndex)
            {
                Smart.BaseGearNumber = 0;
            }
            else if (oldIndex > removedIndex)
            {
                Smart.BaseGearNumber--;
            }
        }

        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        UpdateScheduleUi();
        UpdateSmartUi();
    }

    private void RemapSlotTargets(IReadOnlyList<SlotRowViewModel>? oldOrder)
    {
        if (oldOrder is null || oldOrder.Count == 0)
        {
            return;
        }

        var newIndex = new Dictionary<SlotRowViewModel, int>();
        for (int i = 0; i < CurveSlots.Count; i++)
        {
            newIndex[CurveSlots[i]] = i;
        }

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) ||
                kind != ScheduleTargetKind.Slot)
            {
                continue;
            }

            int oldIndex = number - 1;
            if (oldIndex < 0 || oldIndex >= oldOrder.Count)
            {
                continue;
            }

            SlotRowViewModel row = oldOrder[oldIndex];
            if (newIndex.TryGetValue(row, out int updated))
            {
                entry.Target = ScheduleTarget.SlotKey(updated + 1);
            }
            else
            {
                // 目标槽位被删除：停用该条时间表，避免静默指向另一条曲线。
                entry.Enabled = false;
                entry.Target = ScheduleTarget.SlotKey(1);
            }
        }

        if (Smart.BaseSlotNumber > 0)
        {
            int oldIndex = Smart.BaseSlotNumber - 1;
            if (oldIndex >= 0 && oldIndex < oldOrder.Count &&
                newIndex.TryGetValue(oldOrder[oldIndex], out int updated))
            {
                Smart.BaseSlotNumber = updated + 1;
            }
            else
            {
                Smart.BaseSlotNumber = 0;
            }
        }

        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        UpdateScheduleUi();
        UpdateSmartUi();
    }

    private void PreserveActiveSlotAfterReorder(IReadOnlyList<SlotRowViewModel>? oldOrder)
    {
        if (oldOrder is null ||
            _deviceState is not { IsManual: false, SlotNumber: >= 1 } ||
            _deviceState.SlotNumber > oldOrder.Count)
        {
            return;
        }

        SlotRowViewModel activeRow = oldOrder[_deviceState.SlotNumber - 1];
        int newIndex = CurveSlots.IndexOf(activeRow);
        if (newIndex >= 0 && newIndex + 1 != _deviceState.SlotNumber)
        {
            _pendingModeAfterSlotsSync = newIndex + 1;
        }
    }

    private void RestoreSlotOrder(IReadOnlyList<SlotRowViewModel> order)
    {
        if (order.Count != CurveSlots.Count)
        {
            return;
        }

        for (int i = 0; i < order.Count; i++)
        {
            int current = CurveSlots.IndexOf(order[i]);
            if (current >= 0 && current != i)
            {
                CurveSlots.Move(current, i);
            }
        }

        RenumberCurveSlots();
    }

    private static FrameworkElement? FindDragHandle(object? source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement { Tag: "SlotDragHandle" } handle)
            {
                return handle;
            }

            if (current is ListBox)
            {
                break;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void CurveSlotListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_curveUiLoading || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (FindDragHandle(e.OriginalSource)?.DataContext is not SlotRowViewModel row)
        {
            return;
        }

        _dragSlotRow = row;
        _slotDragStartPoint = e.GetPosition(CurveSlotListBox);
        if (CurveSlotListBox.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem container)
        {
            Point origin = container.TranslatePoint(new Point(0, 0), CurveSlotListBox);
            _slotDragGrabOffset = new Point(
                _slotDragStartPoint.X - origin.X,
                _slotDragStartPoint.Y - origin.Y);
        }
        else
        {
            _slotDragGrabOffset = new Point(24, 22);
        }

        _slotDragOriginalOrder = CurveSlots.ToList();
        _slotDragActive = false;
        CurveSlotListBox.CaptureMouse();
        e.Handled = true;
    }

    private void CurveSlotListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragSlotRow is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndSlotDrag(false);
            return;
        }

        Point position = e.GetPosition(CurveSlotListBox);
        if (!_slotDragActive)
        {
            if (Math.Abs(position.X - _slotDragStartPoint.X) < 4 &&
                Math.Abs(position.Y - _slotDragStartPoint.Y) < 4)
            {
                return;
            }

            BeginSlotDrag();
        }

        // 让鼠标下的三线手柄保持在快照中的原位置，而不是把整行左边缘绑到鼠标。
        _slotDragAdorner?.SetPosition(new Point(
            position.X - _slotDragGrabOffset.X,
            position.Y - _slotDragGrabOffset.Y));
        int target = GetSlotDropIndex(position);
        int current = CurveSlots.IndexOf(_dragSlotRow);
        if (target >= 0 && target != current)
        {
            CurveSlots.Move(current, target);
            RenumberCurveSlots();
            if (CurveSlotListBox.ItemContainerGenerator.ContainerFromItem(_dragSlotRow) is ListBoxItem item)
            {
                item.Opacity = 0.35;
            }
        }

        e.Handled = true;
    }

    private void CurveSlotListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragSlotRow is null)
        {
            return;
        }

        EndSlotDrag(true);
        e.Handled = true;
    }

    private void CurveSlotListBox_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragSlotRow is not null)
        {
            EndSlotDrag(false);
        }
    }

    private void BeginSlotDrag()
    {
        if (_dragSlotRow is null)
        {
            return;
        }

        _slotDragActive = true;
        _slotDragRowElement = CurveSlotListBox.ItemContainerGenerator.ContainerFromItem(_dragSlotRow) as ListBoxItem;
        _slotDragLayer = AdornerLayer.GetAdornerLayer(CurveSlotListBox) ?? AdornerLayer.GetAdornerLayer(this);
        if (_slotDragRowElement is null || _slotDragLayer is null)
        {
            return;
        }

        _slotDragAdorner = new RowDragAdorner(CurveSlotListBox, _slotDragRowElement);
        _slotDragLayer.Add(_slotDragAdorner);
        _slotDragRowElement.Opacity = 0.35;
        _selectedSlotRow = _dragSlotRow;
        CurveSlotListBox.SelectedItem = _dragSlotRow;
    }

    private int GetSlotDropIndex(Point position)
    {
        int count = CurveSlots.Count;
        if (count == 0)
        {
            return -1;
        }

        for (int i = 0; i < count; i++)
        {
            if (CurveSlotListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item)
            {
                Point top = item.TranslatePoint(new Point(0, 0), CurveSlotListBox);
                double middle = top.Y + item.ActualHeight / 2;
                if (position.Y < middle)
                {
                    return i;
                }
            }
        }

        return count - 1;
    }

    private void EndSlotDrag(bool commit)
    {
        SlotRowViewModel? row = _dragSlotRow;
        _dragSlotRow = null;
        bool wasActive = _slotDragActive;
        _slotDragActive = false;

        if (_slotDragAdorner is not null && _slotDragLayer is not null)
        {
            _slotDragLayer.Remove(_slotDragAdorner);
        }

        _slotDragAdorner = null;
        _slotDragLayer = null;

        if (_slotDragRowElement is not null)
        {
            _slotDragRowElement.Opacity = 1.0;
            _slotDragRowElement = null;
        }

        if (commit && wasActive && row is not null)
        {
            PreserveActiveSlotAfterReorder(_slotDragOriginalOrder);
            RemapSlotTargets(_slotDragOriginalOrder);
            CommitSlots("槽位顺序已更新");
        }
        else if (!commit && wasActive && _slotDragOriginalOrder is not null)
        {
            RestoreSlotOrder(_slotDragOriginalOrder);
        }

        _slotDragOriginalOrder = null;
        CurveSlotListBox.ReleaseMouseCapture();
    }

    private void RenumberCurveSlots()
    {
        for (int i = 0; i < CurveSlots.Count; i++)
        {
            CurveSlots[i].Position = i + 1;
        }
    }

    private bool CommitSlots(string message)
    {
        if (!ValidateCurveSlotNames())
        {
            UpdateCurveStatus("槽位名称不合法，尚未保存");
            return false;
        }

        _library.Slots.Clear();
        foreach (SlotRowViewModel row in CurveSlots)
        {
            if (row.Profile is null)
            {
                continue;
            }

            _library.Slots.Add(new SlotAssignment(row.Profile.Id, row.SlotName.Trim()));
        }

        bool saved = CurveLibraryStore.Save(_library);
        RebuildModeButtons();
        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        UpdateScheduleUi();
        UpdateCurveRow();
        UpdateSyncBanner();
        UpdateCurveStatus(saved ? $"{message} · 已保存本地" : $"{message} · 本地保存失败，请检查磁盘/权限");
        UpdateCurveSyncHint();
        QueueAutoSyncSlots(message);
        return true;
    }

    private void CurveEditor_CurveChanging(object? sender, EventArgs e)
    {
        if (_curveUiLoading || _selectedCurve is null)
        {
            return;
        }

        _selectedCurve.RaisePointsChanged();
        RefreshCurveSummaries();
        UpdatePointBoxes();
        UpdateCurveTempStatus();
    }

    private void CurveEditor_CurveCommitted(object? sender, EventArgs e)
    {
        if (_curveUiLoading || _selectedCurve is null)
        {
            return;
        }

        _selectedCurve.RaisePointsChanged();
        RefreshCurveSummaries();
        UpdatePointBoxes();
        UpdateCurveTempStatus();
        CommitCurveLibrary("曲线已更新");
    }

    private void RefreshCurveSummaries()
    {
        foreach (SlotRowViewModel row in CurveSlots)
        {
            if (ReferenceEquals(row.Profile, _selectedCurve))
            {
                row.RefreshCurveSummary();
            }
        }
    }

    private void CurveEditor_SelectedPointChanged(object? sender, EventArgs e)
    {
        if (_curveUiLoading)
        {
            return;
        }

        _curveUiLoading = true;
        PointSelector.SelectedIndex = Math.Clamp(CurveEditor.SelectedIndex, 0, FanCurve.PointCount - 1);
        UpdatePointBoxes();
        _curveUiLoading = false;
    }

    private void PointSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_curveUiLoading)
        {
            return;
        }

        if (PointSelector.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            CurveEditor.SelectedIndex = index;
            UpdatePointBoxes();
        }
    }

    private void UpdatePointBoxes()
    {
        if (CurveEditor.Points is not { Count: FanCurve.PointCount } points)
        {
            PointTempBox.Text = string.Empty;
            PointRpmBox.Text = string.Empty;
            PointRpmHintText.Text = string.Empty;
            return;
        }

        int index = Math.Clamp(CurveEditor.SelectedIndex, 0, points.Count - 1);
        FanCurvePoint point = points[index];
        PointTempBox.Text = point.TemperatureC.ToString(CultureInfo.InvariantCulture);
        PointRpmBox.Text = point.DutyPercent.ToString(CultureInfo.InvariantCulture);
        PointRpmHintText.Text = string.Create(CultureInfo.InvariantCulture, $"{point.Rpm:N0} RPM");
    }

    private void PointBox_LostFocus(object sender, RoutedEventArgs e)
    {
        ApplyPointBoxes();
    }

    private void PointBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyPointBoxes();
            e.Handled = true;
        }
    }

    private void ApplyPointBoxes()
    {
        if (_selectedCurve is null)
        {
            return;
        }

        if (!int.TryParse(PointTempBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int temp) ||
            !int.TryParse(PointRpmBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int duty))
        {
            UpdatePointBoxes();
            UpdateCurveStatus("节点数值必须是整数");
            return;
        }

        if (duty < 0 || duty > 100)
        {
            UpdatePointBoxes();
            UpdateCurveStatus("占空比必须在 0–100%");
            return;
        }

        CurveEditor.SetSelectedPoint(temp, duty);
        UpdatePointBoxes();
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCurve is null)
        {
            UpdateCurveStatus("请先选择一条曲线");
            return;
        }

        string preset = (sender as FrameworkElement)?.Tag?.ToString() ?? "BALANCED";
        _selectedCurve.Points = FanCurve.CreatePreset(preset);
        _selectedCurve.RaisePointsChanged();
        LoadCurveEditor(_selectedCurve);
        RefreshCurveSummaries();
        CommitCurveLibrary($"已应用 {preset} 预设");
    }

    private void RenameCurveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCurve is null)
        {
            UpdateCurveStatus("请先选择一条曲线");
            return;
        }

        _curveRenameActive = true;
        CurveRenameBox.Text = _selectedCurve.Name;
        CurveSelectCombo.Visibility = Visibility.Collapsed;
        CurveRenameBox.Visibility = Visibility.Visible;
        CurveRenameBox.Focus();
        CurveRenameBox.SelectAll();
    }

    private void CurveRenameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_curveRenameActive)
        {
            CommitCurveRename();
        }
    }

    private void CurveRenameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitCurveRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            EndCurveRename(false);
            e.Handled = true;
        }
    }

    private void CommitCurveRename()
    {
        if (!_curveRenameActive || _selectedCurve is null)
        {
            return;
        }

        string name = CurveRenameBox.Text.Trim();
        bool valid = NameRules.IsValidProfileName(name, out string? error);
        if (valid)
        {
            foreach (CurveProfile other in _library.Profiles)
            {
                if (!ReferenceEquals(other, _selectedCurve) &&
                    string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    valid = false;
                    error = "曲线名称已存在";
                    break;
                }
            }
        }

        if (!valid)
        {
            UpdateCurveStatus($"曲线名称不合法：{error}");
            CurveRenameBox.Focus();
            CurveRenameBox.SelectAll();
            return;
        }

        if (!string.Equals(_selectedCurve.Name, name, StringComparison.Ordinal))
        {
            _selectedCurve.Name = name;
            RefreshCurveSummaries();
            CurveSelectCombo.SelectedItem = _selectedCurve;
            CommitCurveLibrary("曲线已重命名");
        }

        EndCurveRename(true);
    }

    private void EndCurveRename(bool committed)
    {
        _curveRenameActive = false;
        CurveRenameBox.Visibility = Visibility.Collapsed;
        CurveSelectCombo.Visibility = Visibility.Visible;
        if (!committed)
        {
            CurveRenameBox.Text = _selectedCurve?.Name ?? string.Empty;
        }
    }

    private void NewCurveButton_Click(object sender, RoutedEventArgs e)
    {
        CurveProfile? source = _selectedCurve ?? _library.Profiles.FirstOrDefault();
        if (source is null)
        {
            return;
        }

        var used = new HashSet<string>(_library.Profiles.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        string name = CurveLibrary.MakeUniqueProfileName("CUSTOM", used);
        CurveProfile copy = source.Clone(name, Guid.NewGuid().ToString("N"));
        _library.Profiles.Add(copy);
        CurveSelectCombo.SelectedItem = copy;
        LoadCurveEditor(copy);
        CommitCurveLibrary("已新建曲线");
    }

    private void DeleteCurveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCurve is null)
        {
            return;
        }

        if (!_curveDeleteArmed)
        {
            _curveDeleteArmed = true;
            _curveDeleteTarget = _selectedCurve;
            DeleteCurveButton.Content = "确认删除";
            UpdateCurveStatus("再次点击“确认删除”将移除该曲线，并使用它的槽位改分配其他曲线");
            _curveDeleteTimer.Stop();
            _curveDeleteTimer.Start();
            return;
        }

        CurveProfile? target = _curveDeleteTarget;
        DisarmCurveDelete();
        if (target is null || !ReferenceEquals(target, _selectedCurve))
        {
            UpdateCurveStatus("曲线已切换，删除已取消");
            return;
        }
        CurveProfile? fallback = _library.Profiles.FirstOrDefault(p => !ReferenceEquals(p, target));
        if (fallback is null)
        {
            fallback = new CurveProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "BALANCED",
                Points = FanCurve.CreateBalanced()
            };
            _library.Profiles.Add(fallback);
        }

        foreach (SlotRowViewModel row in CurveSlots)
        {
            if (ReferenceEquals(row.Profile, target))
            {
                row.Profile = fallback;
                row.RefreshCurveSummary();
            }
        }

        _library.Profiles.Remove(target);
        CurveSelectCombo.SelectedItem = fallback;
        LoadCurveEditor(fallback);
        CommitSlots("已删除曲线并重新分配槽位");
    }

    private void DisarmCurveDelete()
    {
        _curveDeleteTimer.Stop();
        _curveDeleteArmed = false;
        _curveDeleteTarget = null;
        if (DeleteCurveButton is not null)
        {
            DeleteCurveButton.Content = "删除";
        }
    }

    private void CommitCurveLibrary(string message)
    {
        if (_selectedCurve is not null && !FanCurve.IsValid(_selectedCurve.Points, out string? error))
        {
            UpdateCurveStatus($"曲线未保存：{error}");
            return;
        }

        bool saved = CurveLibraryStore.Save(_library);
        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        UpdateScheduleUi();
        UpdateCurveRow();
        UpdateSyncBanner();
        UpdateCurveStatus(saved ? $"{message} · 已保存本地" : $"{message} · 本地保存失败，请检查磁盘/权限");
        UpdateCurveSyncHint();
        QueueAutoSyncSlots(message);
    }

    // === 挡位 ===

    private void AddGearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_library.Gears.Count >= NameRules.MaxGears)
        {
            UpdateCurveStatus($"最多 {NameRules.MaxGears} 个挡位");
            return;
        }

        var used = new HashSet<string>(_library.Gears.Select(g => g.Name), StringComparer.OrdinalIgnoreCase);
        string name = CurveLibrary.MakeUniqueGearName($"挡位{_library.Gears.Count + 1}", used);
        _library.Gears.Add(new GearProfile(_library.Gears.Count + 1, name, FanCurve.DutyToRpm(50)));
        SaveGearChanges("已添加挡位");
    }

    private void GearDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GearProfile gear)
        {
            return;
        }

        if (_library.Gears.Count <= 1)
        {
            UpdateCurveStatus("至少保留 1 个挡位");
            return;
        }

        int removedIndex = _library.Gears.IndexOf(gear);
        _library.Gears.Remove(gear);
        for (int i = 0; i < _library.Gears.Count; i++)
        {
            _library.Gears[i].No = i + 1;
        }

        RemapGearTargets(removedIndex);
        SaveGearChanges("挡位已删除");
    }

    private void GearNameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitGearName(sender as TextBox);
    }

    private void GearDutyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitGearDuty(sender as TextBox);
    }

    private void GearBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box)
        {
            return;
        }

        if (string.Equals(box.Tag?.ToString(), "Duty", StringComparison.Ordinal))
        {
            CommitGearDuty(box);
        }
        else
        {
            CommitGearName(box);
        }

        e.Handled = true;
    }

    private void CommitGearName(TextBox? box)
    {
        if (box?.DataContext is not GearProfile gear)
        {
            return;
        }

        string name = box.Text.Trim();
        if (!NameRules.IsValidGearName(name, out string? error))
        {
            box.Text = gear.Name;
            UpdateCurveStatus($"挡位名称不合法：{error}");
            return;
        }

        foreach (GearProfile other in _library.Gears)
        {
            if (!ReferenceEquals(other, gear) &&
                string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                box.Text = gear.Name;
                UpdateCurveStatus("挡位名称已存在");
                return;
            }
        }

        if (!string.Equals(gear.Name, name, StringComparison.Ordinal))
        {
            gear.Name = name;
            SaveGearChanges("挡位已重命名");
        }
    }

    private void CommitGearDuty(TextBox? box)
    {
        if (box?.DataContext is not GearProfile gear)
        {
            return;
        }

        if (!int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int duty) ||
            duty < 0 ||
            duty > 100)
        {
            box.Text = gear.DutyPercent.ToString(CultureInfo.InvariantCulture);
            UpdateCurveStatus("挡位占空比必须是 0–100 的整数");
            return;
        }

        int rpm = FanCurve.DutyToRpm(duty);
        if (gear.Rpm != rpm)
        {
            gear.Rpm = rpm;
            SaveGearChanges($"挡位已更新为 {duty}% · {rpm:N0} RPM");
        }
    }

    private void SaveGearChanges(string message)
    {
        bool saved = CurveLibraryStore.Save(_library);
        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        UpdateScheduleUi();
        UpdateCurveStatus(saved ? $"{message} · 已保存本地" : $"{message} · 本地保存失败，请检查磁盘/权限");
    }

    private async void GearApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GearProfile gear)
        {
            await ApplyGearAsync(gear);
        }
    }

    private async Task ApplyGearAsync(GearProfile gear)
    {
        if (_noiseCalibrationRunning)
        {
            UpdateCurveStatus("噪音校准进行中，暂不能应用挡位");
            return;
        }

        if (Smart.Enabled)
        {
            UpdateCurveStatus("智能调节运行中，请先关闭智能调节再应用挡位");
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            UpdateCurveStatus($"设备未连接，无法应用挡位 {gear.Name}");
            return;
        }

        int duty = gear.DutyPercent;
        bool modeOk = await _serialClient.SendCommandAsync("#MODE M");
        bool dutyOk = modeOk &&
                      await _serialClient.SendCommandAsync("#DUTY " + duty.ToString(CultureInfo.InvariantCulture));
        if (!modeOk || !dutyOk)
        {
            UpdateCurveStatus($"挡位 {gear.Name} 下发失败");
            AppendLog(LogLevel.Warning, $"挡位 {gear.Name} 下发失败（#MODE M / #DUTY {duty}）");
            return;
        }

        _lastDutyCycle = duty;
        _lastRpm = FanCurve.DutyToRpm(duty);
        _lastSmartSentDuty = null;
        SetDutySliderValue(duty);
        DutyValueText.Text = $"{duty}%";
            SetRpmDisplays(duty, _lastRpm);
        _rebuildingModeButtons = true;
        foreach (object child in ModeButtonsPanel.Children)
        {
            if (child is RadioButton { Tag: "M" } manualButton)
            {
                manualButton.IsChecked = true;
            }
        }

        _rebuildingModeButtons = false;
        UpdateCurveTempStatus();
        UpdateCurveStatus($"已应用挡位 {gear.Name}：手动模式 · {gear.DutyPercent}% · {gear.Rpm:N0} RPM → #DUTY {duty}");
        AppendLog(LogLevel.Info, $"挡位 {gear.Name} 已应用：手动模式 / {gear.DutyPercent}% · {gear.Rpm:N0} RPM → #DUTY {duty}");
    }

    // === 智能调节 ===

    private void InitializeSmartPage()
    {
        _smartUiLoading = true;
        SmartTargetSlider.Value = Smart.TargetTemperatureC;
        SmartTargetValueText.Text = Smart.TargetText;
        SmartHysteresisText.Text = string.Create(CultureInfo.InvariantCulture, $"{Smart.HysteresisC} °C");
        SmartEnabledCheckBox.IsChecked = Smart.Enabled;
        SmartLearningCheckBox.IsChecked = Smart.LearningEnabled;
        SmartNoiseAwareCheckBox.IsChecked = Smart.NoiseAwareEnabled;
        SmartFilterComboBox.SelectedIndex = Smart.SpikeFilterSamples switch
        {
            <= 0 => 0,
            >= 5 => 2,
            _ => 1
        };
        SmartRiseBox.Text = Smart.MaxRisePercentPerSecond.ToString("0.#", CultureInfo.InvariantCulture);
        SmartFallBox.Text = Smart.MaxFallPercentPerSecond.ToString("0.#", CultureInfo.InvariantCulture);
        ApplyStrategySelection();
        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        _smartUiLoading = false;
        UpdateSmartUi();
    }

    private void ApplyStrategySelection()
    {
        if (SmartStrategyPanel is null)
        {
            return;
        }

        foreach (object child in SmartStrategyPanel.Children)
        {
            if (child is RadioButton button)
            {
                button.IsChecked = string.Equals(button.Tag?.ToString(), Smart.Strategy.ToString(), StringComparison.Ordinal);
            }
        }
    }

    private async void SmartEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_smartUiLoading || SmartEnabledCheckBox is null)
        {
            return;
        }

        if (_noiseCalibrationRunning)
        {
            // 校准期间不允许切换智能调节，避免与阶梯下发互相抢控制权
            _smartUiLoading = true;
            SmartEnabledCheckBox.IsChecked = Smart.Enabled;
            _smartUiLoading = false;
            return;
        }

        bool enabled = SmartEnabledCheckBox.IsChecked == true;
        if (Smart.Enabled == enabled)
        {
            return;
        }

        Smart.Enabled = enabled;
        _smartEngine.Reset();
        _smartModeArmed = false;
        _lastSmartSentDuty = null;
        _lastSmartDecision = null;
        if (enabled && _deviceState is { IsManual: false, SlotNumber: >= 1 })
        {
            _smartBaseSlot = _deviceState.SlotNumber;
        }

        CurveLibraryStore.SaveLight(_library);

        if (enabled)
        {
            AppendLog(LogLevel.Info, $"智能调节已启用：目标 {Smart.TargetTemperatureC}°C · {Smart.StrategyText} · 基准 {DescribeSmartBase()}");
        }
        else
        {
            AppendLog(LogLevel.Info, "智能调节已关闭，恢复基础曲线");
            await RestoreBaseAsync("关闭智能调节");
        }

        UpdateSmartUi();
        UpdateCurveRow();
    }

    private void SmartTargetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_smartUiLoading || SmartTargetValueText is null)
        {
            return;
        }

        Smart.TargetTemperatureC = (int)Math.Round(e.NewValue);
        SmartTargetValueText.Text = Smart.TargetText;
        _smartEngine.ResetRamp();
        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartStrategy_Checked(object sender, RoutedEventArgs e)
    {
        if (_smartUiLoading || (sender as FrameworkElement)?.Tag is not string tag)
        {
            return;
        }

        if (!Enum.TryParse(tag, out SmartStrategy strategy) || Smart.Strategy == strategy)
        {
            return;
        }

        Smart.Strategy = strategy;
        _smartEngine.ResetRamp();
        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_smartUiLoading || SmartFilterComboBox is null)
        {
            return;
        }

        int samples = SmartFilterComboBox.SelectedIndex switch
        {
            0 => 0,
            2 => 5,
            _ => 3
        };
        if (Smart.SpikeFilterSamples == samples)
        {
            return;
        }

        Smart.SpikeFilterSamples = samples;
        _smartEngine.Reset();
        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartRateBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_smartUiLoading || sender is not TextBox box)
        {
            return;
        }

        bool isRise = string.Equals(box.Tag?.ToString(), "Rise", StringComparison.Ordinal);
        double fallback = isRise ? 8 : 4;
        if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        {
            value = fallback;
        }

        value = Math.Clamp(value, 1, 30);
        box.Text = value.ToString("0.#", CultureInfo.InvariantCulture);
        if (isRise)
        {
            Smart.MaxRisePercentPerSecond = value;
        }
        else
        {
            Smart.MaxFallPercentPerSecond = value;
        }

        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartRateBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SmartRateBox_LostFocus(sender, e);
            e.Handled = true;
        }
    }

    private void SmartLearning_Changed(object sender, RoutedEventArgs e)
    {
        if (_smartUiLoading || SmartLearningCheckBox is null)
        {
            return;
        }

        Smart.LearningEnabled = SmartLearningCheckBox.IsChecked == true;
        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartNoiseAware_Changed(object sender, RoutedEventArgs e)
    {
        if (_smartUiLoading || SmartNoiseAwareCheckBox is null)
        {
            return;
        }

        Smart.NoiseAwareEnabled = SmartNoiseAwareCheckBox.IsChecked == true;
        _smartEngine.ResetRamp();
        _lastSmartSentDuty = null;
        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartBase_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_smartUiLoading || SmartBaseCombo?.SelectedValue is not string key)
        {
            return;
        }

        if (string.Equals(key, "AUTO", StringComparison.Ordinal))
        {
            Smart.BaseSlotNumber = 0;
            Smart.BaseGearNumber = 0;
        }
        else if (ScheduleTarget.TryParse(key, out ScheduleTargetKind kind, out int number))
        {
            Smart.BaseSlotNumber = kind == ScheduleTargetKind.Slot ? number : 0;
            Smart.BaseGearNumber = kind == ScheduleTargetKind.Gear ? number : 0;
        }

        _smartEngine.ResetRamp();
        PersistLibrarySoon();
        UpdateSmartUi();
    }

    private void SmartResetOffset_Click(object sender, RoutedEventArgs e)
    {
        Smart.LearningOffsetPercent = 0;
        _smartEngine.ResetRamp();
        CurveLibraryStore.SaveLight(_library);
        AppendLog(LogLevel.Info, "学习偏移已清零");
        UpdateSmartUi();
    }

    private async void SmartRestoreBase_Click(object sender, RoutedEventArgs e)
    {
        Smart.LearningOffsetPercent = 0;
        _smartEngine.Reset();
        _lastSmartSentDuty = null;
        _lastSmartDecision = null;
        CurveLibraryStore.SaveLight(_library);
        await RestoreBaseAsync("恢复基础曲线");
        UpdateSmartUi();
    }

    private async void SmartApplyNow_Click(object sender, RoutedEventArgs e)
    {
        await ApplySmartControlAsync(GetCurveTemperature(), CancellationToken.None);
    }

    private async Task ApplySmartControlAsync(float? temperatureC, CancellationToken ct)
    {
        if (!Smart.Enabled || _isPaused || _noiseCalibrationRunning)
        {
            return;
        }

        if (_appliedScheduleKey is not null || _pendingScheduleEntry is not null)
        {
            UpdateSmartUi(null, "时间表生效中，智能调节暂停");
            return;
        }

        if (_serialClient.State != ConnectionState.Connected)
        {
            UpdateSmartUi();
            return;
        }

        if (!_isEnhanced)
        {
            UpdateSmartUi(null, "设备未报告增强协议，智能调节未下发");
            return;
        }

        if (!temperatureC.HasValue)
        {
            UpdateSmartUi(null, "无有效温度，保持当前输出");
            return;
        }

        int baseDuty = ResolveSmartBaseDuty(temperatureC.Value);
        SmartDecision decision = _smartEngine.Evaluate(Smart, temperatureC, baseDuty, DateTime.Now, _noiseProfile);

        if (_smartBaseSlot <= 0 && _deviceState is { IsManual: false, SlotNumber: >= 1 })
        {
            _smartBaseSlot = _deviceState.SlotNumber;
        }

        if (Math.Abs(decision.NextLearningOffsetPercent - Smart.LearningOffsetPercent) >= 0.01)
        {
            Smart.LearningOffsetPercent = decision.NextLearningOffsetPercent;
            PersistLibrarySoon();
        }

        if (_deviceState?.IsManual != true || !_smartModeArmed)
        {
            bool modeOk = await _serialClient.SendCommandAsync("#MODE M", ct);
            _smartModeArmed = modeOk;
            _lastSmartSentDuty = null;
            if (!modeOk)
            {
                UpdateSmartUi(decision, "切换到手动模式失败");
                return;
            }
        }

        bool sent = false;
        bool deviceDutyDiffers = _deviceState is { IsManual: true } && _deviceState.Duty != decision.Duty;
        if (_lastSmartSentDuty != decision.Duty || deviceDutyDiffers)
        {
            bool dutyOk = await _serialClient.SendCommandAsync(
                "#DUTY " + decision.Duty.ToString(CultureInfo.InvariantCulture), ct);
            if (dutyOk)
            {
                sent = true;
                _lastSmartSentDuty = decision.Duty;
                _lastDutyCycle = decision.Duty;
                _lastRpm = FanCurve.DutyToRpm(decision.Duty);
            }
        }

        UpdateSmartUi(decision, null, sent);
    }

    private int ResolveSmartBaseDuty(float temperatureC)
    {
        if (Smart.BaseGearNumber > 0 &&
            _library.Gears.FirstOrDefault(g => g.No == Smart.BaseGearNumber) is GearProfile gear)
        {
            return gear.DutyPercent;
        }

        int slot = ResolveSmartBaseSlotNumber();
        if (slot >= 1 && slot <= _library.Slots.Count)
        {
            CurveProfile? profile = _library.GetProfile(_library.Slots[slot - 1].ProfileId);
            if (profile is not null)
            {
                return FanCurve.RpmToDuty(FanCurve.Evaluate(profile.Points, temperatureC));
            }
        }

        return _lastDutyCycle ?? _deviceState?.Duty ?? 0;
    }

    private int ResolveSmartBaseSlotNumber()
    {
        if (Smart.BaseSlotNumber > 0)
        {
            return Smart.BaseSlotNumber;
        }

        if (_deviceState is { IsManual: false, SlotNumber: >= 1 })
        {
            return _deviceState.SlotNumber;
        }

        if (_smartBaseSlot > 0)
        {
            return _smartBaseSlot;
        }

        return _library.Slots.Count > 0 ? 1 : 0;
    }

    private string DescribeSmartBase()
    {
        if (Smart.BaseGearNumber > 0)
        {
            GearProfile? gear = _library.Gears.FirstOrDefault(g => g.No == Smart.BaseGearNumber);
            return gear is null ? "挡位已失效" : $"挡位 {gear.No} · {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM）";
        }

        int slot = ResolveSmartBaseSlotNumber();
        if (slot >= 1 && slot <= _library.Slots.Count)
        {
            SlotAssignment assignment = _library.Slots[slot - 1];
            CurveProfile? profile = _library.GetProfile(assignment.ProfileId);
            return profile is null
                ? $"槽位 {slot} · {assignment.Name}"
                : $"槽位 {slot} · {assignment.Name}（{profile.Name}）";
        }

        return "当前占空比";
    }

    private async Task RestoreBaseAsync(string reason)
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        _smartModeArmed = false;
        _lastSmartSentDuty = null;
        _lastSmartDecision = null;

        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
        {
            if (Smart.BaseGearNumber > 0 &&
                _library.Gears.FirstOrDefault(g => g.No == Smart.BaseGearNumber) is GearProfile pendingGear)
            {
                _pendingRestoreMode = new RestoreMode(true, 0, pendingGear.DutyPercent);
            }
            else
            {
                int pendingSlot = ResolveSmartBaseSlotNumber();
                if (pendingSlot >= 1)
                {
                    _pendingRestoreMode = new RestoreMode(false, pendingSlot, 0);
                }
            }

            _pendingRestoreReason = reason;
            AppendLog(LogLevel.Info, $"{reason}：设备未连接，已记为待恢复");
            UpdateSmartUi();
            return;
        }

        if (Smart.BaseGearNumber > 0 &&
            _library.Gears.FirstOrDefault(g => g.No == Smart.BaseGearNumber) is GearProfile gear)
        {
            bool modeOk = await _serialClient.SendCommandAsync("#MODE M");
            bool dutyOk = modeOk && await _serialClient.SendCommandAsync(
                "#DUTY " + gear.DutyPercent.ToString(CultureInfo.InvariantCulture));
            _smartModeArmed = modeOk;
            _lastSmartSentDuty = dutyOk ? gear.DutyPercent : null;
            AppendLog(
                dutyOk ? LogLevel.Info : LogLevel.Warning,
                dutyOk
                    ? $"{reason}：已恢复挡位 {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM / #DUTY {gear.DutyPercent}）"
                    : $"{reason}：恢复挡位 {gear.Name} 失败");
            UpdateSmartUi();
            return;
        }

        int slot = ResolveSmartBaseSlotNumber();
        if (slot >= 1 && slot <= _library.Slots.Count)
        {
            bool ok = await _serialClient.SendCommandAsync("#MODE " + slot.ToString(CultureInfo.InvariantCulture));
            AppendLog(
                ok ? LogLevel.Info : LogLevel.Warning,
                ok
                    ? $"{reason}：已恢复基础曲线 槽位 {slot}（{_library.Slots[slot - 1].Name}）"
                    : $"{reason}：恢复基础曲线 槽位 {slot} 失败");
            UpdateSmartUi();
            return;
        }

        AppendLog(LogLevel.Warning, $"{reason}：没有可恢复的基础槽位");
        UpdateSmartUi();
    }

    private void UpdateSmartUi(SmartDecision? decision = null, string? note = null, bool sent = false)
    {
        if (SmartStateText is null)
        {
            return;
        }

        if (decision is not null)
        {
            _lastSmartDecision = decision;
        }
        else
        {
            decision = _lastSmartDecision;
        }

        bool pausedBySchedule = Smart.Enabled &&
                                (_appliedScheduleKey is not null || _pendingScheduleEntry is not null);
        bool smartConnected = _serialClient.State == ConnectionState.Connected;
        SmartStateText.Text = !Smart.Enabled
            ? "已关闭"
            : pausedBySchedule
                ? "已暂停（时间表生效）"
                : smartConnected
                    ? "运行中"
                    : "已启用（等待连接）";
        SmartStateText.Foreground = !Smart.Enabled
            ? (Brush)FindResource("TextMutedBrush")
            : pausedBySchedule || !smartConnected
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : new SolidColorBrush(Color.FromRgb(52, 211, 153));

        string smartPauseSuffix = pausedBySchedule ? " · 时间表生效时暂停" : string.Empty;
        SmartTargetHintText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"目标 {Smart.TargetTemperatureC}°C · 迟滞 ±{Smart.HysteresisC}°C · {Smart.StrategyText}{smartPauseSuffix}");

        float? temp = GetCurveTemperature();
        if (decision is not null && !double.IsNaN(decision.FilteredTemperatureC))
        {
            SmartLiveText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"当前 {(temp.HasValue ? temp.Value.ToString("F1", CultureInfo.InvariantCulture) : "--")}°C · 滤波 {decision.FilteredTemperatureC:F1}°C · 误差 {decision.ErrorC:+0.0;-0.0;0.0}°C");
            SmartBaseText.Text = $"基准 {decision.BaseDuty}% · {DescribeSmartBase()}";
            SmartOutputText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"输出 {decision.Duty}% {decision.Rpm:N0} RPM{(sent ? $" · 已下发 #DUTY {decision.Duty}" : string.Empty)}");
            SmartEffectiveText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"有效目标 {decision.EffectiveTargetC}°C（含策略偏移）");
            SmartNoteText.Text = note ?? decision.Note;
        }
        else
        {
            SmartLiveText.Text = temp.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"当前 {temp.Value:F1}°C · 等待计算")
                : "当前 --°C";
            SmartBaseText.Text = $"基准：{DescribeSmartBase()}";
            SmartOutputText.Text = "输出 --";
            SmartEffectiveText.Text = $"有效目标 {Smart.TargetTemperatureC}°C";
            SmartNoteText.Text = note ?? (Smart.Enabled ? "等待有效温度" : "启用后由 PC 计算并下发占空比");
        }

        SmartOffsetText.Text = $"学习偏移 {Smart.OffsetText}";
        SmartDeviceText.Text = _deviceState is null
            ? (_serialClient.State == ConnectionState.Connected ? "设备状态等待中" : "设备未连接")
            : $"设备：{(_deviceState.IsManual ? "手动" : $"槽位 {_deviceState.SlotNumber}")} · {_deviceState.Duty}% · {_deviceState.SlotCount} 个自动槽位";

        int? noiseCeiling = _noiseProfile is { IsUsable: true } profile
            ? profile.QuietCeilingDuty
            : null;
        if (SmartNoiseHintText is not null)
        {
            SmartNoiseHintText.Text = !Smart.NoiseAwareEnabled
                ? "已关闭：静音优先使用固定 92% 上限"
                : noiseCeiling is int hintCeiling
                    ? $"使用实测拐点 {hintCeiling}% 作为静音上限（误差 ≥ 8°C 自动解除）"
                    : "未校准：静音优先上限 92%；可在“噪音校准”页采样";
        }

        if (SmartNoiseText is not null)
        {
            if (!Smart.NoiseAwareEnabled)
            {
                SmartNoiseText.Text = "噪音上限：已关闭（固定 92%）";
            }
            else if (noiseCeiling is int ceiling)
            {
                string active = Smart.Strategy == SmartStrategy.QuietFirst &&
                                decision?.NoiseCeilingDuty is int applied
                    ? $" · 当前生效 {applied}%"
                    : string.Empty;
                SmartNoiseText.Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"噪音上限：实测拐点 {ceiling}%（{FanCurve.DutyToRpm(ceiling):N0} RPM）{active}");
            }
            else
            {
                SmartNoiseText.Text = "噪音上限：未校准（固定 92%）";
            }
        }

        if (pausedBySchedule)
        {
            SmartNoteText.Text = "时间表时段生效：智能调节暂停，结束后自动恢复。";
        }

        UpdateSyncBadge();
    }

    // === 噪音校准（本机 WASAPI，不参与固件） ===

    private enum NoiseMessageTone
    {
        Info,
        Warning,
        Error
    }

    private void InitializeNoisePage()
    {
        _noiseUiLoading = true;
        NoiseMicComboBox.ItemsSource = _microphones;
        NoiseSettleSecondsBox.Text = _noiseSettleSeconds.ToString(CultureInfo.InvariantCulture);
        NoiseSampleSecondsBox.Text = _noiseSampleSeconds.ToString(CultureInfo.InvariantCulture);
        _noiseUiLoading = false;

        if (_noiseProfile is { IsUsable: true } profile)
        {
            AppendLog(LogLevel.Info,
                $"已加载本机噪音校准：{profile.Points.Count} 档 · 拐点 {profile.QuietCeilingDuty?.ToString(CultureInfo.InvariantCulture) ?? "--"}% · {profile.CalibratedText}");
        }

        UpdateNoiseUi();
        _ = RefreshMicrophonesAsync();
    }

    private async Task RefreshMicrophonesAsync()
    {
        if (NoiseMicHintText is null)
        {
            return;
        }

        string? preferredId = (NoiseMicComboBox.SelectedItem as MicrophoneDeviceInfo)?.Id;
        if (string.IsNullOrWhiteSpace(preferredId))
        {
            preferredId = _settings.NoiseMicrophoneId;
        }

        if (string.IsNullOrWhiteSpace(preferredId))
        {
            preferredId = _noiseProfile?.MicrophoneId;
        }
        NoiseMicHintText.Text = "正在扫描麦克风...";
        NoiseRefreshMicButton.IsEnabled = false;

        try
        {
            var (microphones, error) = await Task.Run(() =>
            {
                IReadOnlyList<MicrophoneDeviceInfo> list = NoiseCalibrationService.EnumerateMicrophones(out string? enumerateError);
                return (list, enumerateError);
            });

            _noiseUiLoading = true;
            _microphones.Clear();
            foreach (MicrophoneDeviceInfo microphone in microphones)
            {
                _microphones.Add(microphone);
            }

            MicrophoneDeviceInfo? preferred = string.IsNullOrEmpty(preferredId)
                ? null
                : _microphones.FirstOrDefault(m => string.Equals(m.Id, preferredId, StringComparison.OrdinalIgnoreCase));
            NoiseMicComboBox.SelectedItem = preferred
                ?? _microphones.FirstOrDefault(m => m.IsDefault)
                ?? _microphones.FirstOrDefault();
            _noiseUiLoading = false;
            RememberNoiseMicrophone(NoiseMicComboBox.SelectedItem as MicrophoneDeviceInfo);

            if (_microphones.Count == 0)
            {
                NoiseMicHintText.Text = error ?? "未检测到可用的麦克风。";
                ShowNoiseMessage(error ?? "未检测到可用的麦克风，无法进行噪音校准。", NoiseMessageTone.Error);
            }
            else
            {
                UpdateNoiseMicHint();
                if (error is not null)
                {
                    ShowNoiseMessage(error, NoiseMessageTone.Warning);
                }
            }
        }
        catch (Exception ex)
        {
            NoiseMicHintText.Text = "麦克风枚举失败。";
            ShowNoiseMessage($"麦克风枚举失败：{ex.Message}", NoiseMessageTone.Error);
        }
        finally
        {
            _noiseUiLoading = false;
            NoiseRefreshMicButton.IsEnabled = !_noiseCalibrationRunning;
            UpdateNoiseUi();
        }
    }

    private void NoiseRefreshMicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        _ = RefreshMicrophonesAsync();
    }

    private void NoiseMicComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_noiseUiLoading)
        {
            return;
        }

        RememberNoiseMicrophone(NoiseMicComboBox.SelectedItem as MicrophoneDeviceInfo);
        UpdateNoiseMicHint();
    }

    private void RememberNoiseMicrophone(MicrophoneDeviceInfo? microphone)
    {
        if (microphone is null ||
            string.IsNullOrWhiteSpace(microphone.Id) ||
            string.Equals(_settings.NoiseMicrophoneId, microphone.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.NoiseMicrophoneId = microphone.Id;
        SettingsStore.Save(_settings);
    }

    private void UpdateNoiseMicHint()
    {
        MicrophoneDeviceInfo? microphone = NoiseMicComboBox.SelectedItem as MicrophoneDeviceInfo;
        if (microphone is null)
        {
            NoiseMicHintText.Text = _microphones.Count == 0
                ? "未检测到麦克风。请插入设备，并在系统隐私设置中允许桌面应用访问麦克风。"
                : "请选择一个麦克风。";
            return;
        }

        if (_noiseProfile is { IsUsable: true } profile &&
            string.Equals(profile.MicrophoneId, microphone.Id, StringComparison.OrdinalIgnoreCase))
        {
            NoiseMicHintText.Text = $"该麦克风已有校准：{profile.AmbientText} · {profile.CalibratedText}";
            return;
        }

        NoiseMicHintText.Text = _noiseProfile is { IsUsable: true }
            ? "当前麦克风与已保存校准不同；重新校准会覆盖原结果。结果只保存在本机。"
            : "将用此麦克风测量；结果只保存在本机。";
    }

    private void NoiseSettingBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        bool isSettle = string.Equals(box.Tag?.ToString(), "Settle", StringComparison.Ordinal);
        int fallback = isSettle ? 6 : 3;
        int minimum = isSettle ? 3 : 2;
        int maximum = isSettle ? 20 : 10;
        if (!int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds))
        {
            seconds = fallback;
        }

        seconds = Math.Clamp(seconds, minimum, maximum);
        box.Text = seconds.ToString(CultureInfo.InvariantCulture);
        bool changed;
        if (isSettle)
        {
            changed = _noiseSettleSeconds != seconds;
            _noiseSettleSeconds = seconds;
        }
        else
        {
            changed = _noiseSampleSeconds != seconds;
            _noiseSampleSeconds = seconds;
        }

        if (changed)
        {
            _settings.NoiseSettleSeconds = _noiseSettleSeconds;
            _settings.NoiseSampleSeconds = _noiseSampleSeconds;
            SettingsStore.Save(_settings);
        }
    }

    private void NoiseSettingBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NoiseSettingBox_LostFocus(sender, e);
            e.Handled = true;
        }
    }

    private void NoiseCancelButton_Click(object sender, RoutedEventArgs e)
    {
        _noiseCts?.Cancel();
        NoiseProgressText.Text = "正在取消...";
    }

    private async void NoiseAmbientButton_Click(object sender, RoutedEventArgs e)
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        MicrophoneDeviceInfo? microphone = NoiseMicComboBox.SelectedItem as MicrophoneDeviceInfo;
        if (microphone is null)
        {
            ShowNoiseMessage("未检测到可用麦克风，无法测量环境底噪。", NoiseMessageTone.Error);
            return;
        }

        CancellationTokenSource cts = BeginNoiseOperation("准备测环境底噪...");
        bool deviceReady = _serialClient.State == ConnectionState.Connected && _isEnhanced;
        RestoreMode? restore = deviceReady ? CaptureRestoreMode() : null;

        try
        {
            if (deviceReady)
            {
                NoiseProgressText.Text = "风扇停转中（约 5 秒）...";
                bool modeOk = await _serialClient.SendCommandAsync("#MODE M", cts.Token);
                bool dutyOk = modeOk &&
                              await _serialClient.SendCommandAsync("#DUTY 0", cts.Token);
                if (!dutyOk)
                {
                    ShowNoiseMessage("无法让风扇停转（#MODE M / #DUTY 0 下发失败），环境底噪可能包含风扇声。", NoiseMessageTone.Warning);
                }
                else
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                }
            }
            else
            {
                ShowNoiseMessage("散热器未连接：当前测的是环境电平，风扇可能仍在转；正式校准会自动先停扇。", NoiseMessageTone.Warning);
            }

            NoiseProgressText.Text = "环境底噪采样 4 秒...";
            NoiseCaptureResult result = await _noiseService.CaptureAsync(
                microphone.Id,
                TimeSpan.FromSeconds(4),
                cts.Token);

            if (!result.Success)
            {
                if (cts.Token.IsCancellationRequested)
                {
                    NoiseProgressText.Text = "已取消";
                    ShowNoiseMessage("已取消环境底噪测量。", NoiseMessageTone.Warning);
                    return;
                }

                ShowNoiseMessage(result.Message, NoiseMessageTone.Error);
                AppendLog(LogLevel.Warning, $"环境底噪测量失败：{result.Message}");
                return;
            }

            NoiseProgressBar.Value = 100;
            NoiseProgressText.Text = "环境底噪测量完成";
            ShowNoiseMessage(
                string.Create(CultureInfo.InvariantCulture,
                    $"当前环境电平 {result.Dbfs:F1} dBFS。正式校准会先停扇再以此作为 0 dB 基准。"),
                NoiseMessageTone.Info);
            AppendLog(LogLevel.Info,
                string.Create(CultureInfo.InvariantCulture,
                    $"环境底噪测量完成：{result.Dbfs:F1} dBFS（{microphone.Display}）"));
        }
        catch (OperationCanceledException)
        {
            NoiseProgressText.Text = "已取消";
            ShowNoiseMessage("已取消环境底噪测量。", NoiseMessageTone.Warning);
        }
        catch (Exception ex)
        {
            ShowNoiseMessage($"环境底噪测量失败：{ex.Message}", NoiseMessageTone.Error);
            AppendLog(LogLevel.Warning, $"环境底噪测量异常：{ex.Message}");
        }
        finally
        {
            await RestoreNoiseDeviceAsync(restore, "环境底噪测量结束");
            EndNoiseOperation();
        }
    }

    private async void NoiseCalibrateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        MicrophoneDeviceInfo? microphone = NoiseMicComboBox.SelectedItem as MicrophoneDeviceInfo;
        if (microphone is null)
        {
            ShowNoiseMessage("未检测到可用麦克风，无法校准。请刷新设备列表并检查系统隐私设置。", NoiseMessageTone.Error);
            return;
        }

        if (_serialClient.State != ConnectionState.Connected)
        {
            ShowNoiseMessage("请先在“监控”页连接散热器，再进行噪音校准（校准需要控制风扇转速）。", NoiseMessageTone.Warning);
            return;
        }

        if (!_isEnhanced)
        {
            ShowNoiseMessage("当前固件不支持手动占空比（#MODE M / #DUTY），无法按阶梯采样。", NoiseMessageTone.Warning);
            return;
        }

        CancellationTokenSource cts = BeginNoiseOperation("准备停扇测底噪...");
        RestoreMode? restore = CaptureRestoreMode();
        var points = new List<NoiseSamplePoint>();
        double ambientRms = 0;
        double ambientDbfs = 0;

        // 一开始就切到实时视图；底噪未测出前传 NaN，界面显示“环境底噪未测”
        ShowNoiseLiveProfile(microphone, points, double.NaN, 0);

        try
        {
            NoiseProgressText.Text = "切换到手动模式并停扇...";
            bool modeOk = await _serialClient.SendCommandAsync("#MODE M", cts.Token);
            bool stopOk = modeOk && await _serialClient.SendCommandAsync("#DUTY 0", cts.Token);
            if (!stopOk)
            {
                cts.Token.ThrowIfCancellationRequested();
                ShowNoiseMessage("无法让风扇停转（#MODE M / #DUTY 0 下发失败），请检查连接后重试。", NoiseMessageTone.Error);
                return;
            }

            NoiseProgressText.Text = "风扇停转中（约 5 秒）...";
            NoiseProgressBar.Value = 2;
            await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);

            NoiseProgressText.Text = "测量环境底噪 4 秒...";
            NoiseCaptureResult ambient = await _noiseService.CaptureAsync(
                microphone.Id,
                TimeSpan.FromSeconds(4),
                cts.Token);
            if (!ambient.Success)
            {
                if (cts.Token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cts.Token);
                }

                ShowNoiseMessage("环境底噪测量失败：" + ambient.Message, NoiseMessageTone.Error);
                AppendLog(LogLevel.Warning, $"噪音校准中止：{ambient.Message}");
                return;
            }

            if (ambient.Rms < 1e-6)
            {
                ShowNoiseMessage("环境底噪过低，无法建立可靠的相对基准。请确认麦克风未静音、增益正常。", NoiseMessageTone.Error);
                return;
            }

            ambientRms = ambient.Rms;
            ambientDbfs = ambient.Dbfs;
            ShowNoiseLiveProfile(microphone, points, ambientDbfs, ambientRms);
            NoiseProgressBar.Value = 5;
            AppendLog(LogLevel.Info,
                string.Create(CultureInfo.InvariantCulture,
                    $"噪音校准开始：{microphone.Display} · 环境 {ambient.Dbfs:F1} dBFS · {NoiseStepDuties.Length} 档"));

            int total = NoiseStepDuties.Length;
            for (int i = 0; i < total; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                int duty = NoiseStepDuties[i];
                double baseProgress = 5 + 90.0 * i / total;

                bool dutyOk = await _serialClient.SendCommandAsync(
                    "#DUTY " + duty.ToString(CultureInfo.InvariantCulture),
                    cts.Token);
                if (!dutyOk)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException($"第 {i + 1} 档（{duty}%）下发失败，设备可能已断开。");
                }

                NoiseProgressBar.Value = baseProgress + 2;
                NoiseProgressText.Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"第 {i + 1}/{total} 档 {duty}%：稳定 {_noiseSettleSeconds} 秒...");
                await Task.Delay(TimeSpan.FromSeconds(_noiseSettleSeconds), cts.Token);

                NoiseProgressBar.Value = baseProgress + 90.0 / total * 0.5;
                NoiseProgressText.Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"第 {i + 1}/{total} 档 {duty}%：采样 {_noiseSampleSeconds} 秒...");
                NoiseCaptureResult measured = await _noiseService.CaptureAsync(
                    microphone.Id,
                    TimeSpan.FromSeconds(_noiseSampleSeconds),
                    cts.Token);
                if (!measured.Success)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException($"第 {i + 1} 档采样失败：{measured.Message}");
                }

                double relative = 20 * Math.Log10(measured.Rms / ambientRms);
                relative = Math.Clamp(relative, -40, 80);
                points.Add(new NoiseSamplePoint(
                    duty,
                    FanCurve.DutyToRpm(duty),
                    measured.Dbfs,
                    relative));
                ShowNoiseLiveProfile(microphone, points, ambientDbfs, ambientRms);
            }

            var profile = new NoiseCalibrationProfile
            {
                MicrophoneId = microphone.Id,
                MicrophoneName = microphone.Name,
                CalibratedAtLocal = DateTime.Now,
                AmbientDbfs = ambientDbfs,
                AmbientRms = ambientRms,
                SampleDurationMs = _noiseSampleSeconds * 1000,
                Points = points
            };
            profile.Normalize();

            if (!profile.IsUsable)
            {
                throw new InvalidOperationException("采样结果波动过大，未形成可用曲线；请降低环境噪声后重试。");
            }

            _noiseProfile = profile;
            _lastSmartSentDuty = null;
            _smartEngine.ResetRamp();

            bool saved = NoiseCalibrationStore.Save(profile);
            NoiseProgressBar.Value = 100;
            NoiseProgressText.Text = "校准完成";

            if (saved)
            {
                ShowNoiseMessage(
                    string.Create(CultureInfo.InvariantCulture,
                        $"校准完成：{profile.Points.Count} 档，噪音拐点 {profile.QuietCeilingDuty?.ToString(CultureInfo.InvariantCulture) ?? "--"}%。已在“智能调节 → 静音优先”中生效。"),
                    NoiseMessageTone.Info);
            }
            else
            {
                ShowNoiseMessage("曲线已生成，但写入本机文件失败（磁盘或权限问题）；本次运行内仍可使用。", NoiseMessageTone.Error);
            }

            AppendLog(LogLevel.Info,
                string.Create(CultureInfo.InvariantCulture,
                    $"噪音校准完成：{profile.Points.Count} 档 · 环境 {profile.AmbientDbfs:F1} dBFS · 拐点 {profile.QuietCeilingDuty?.ToString(CultureInfo.InvariantCulture) ?? "--"}% · 已保存本机={saved}"));
        }
        catch (OperationCanceledException)
        {
            NoiseProgressText.Text = "已取消";
            ShowNoiseMessage("噪音校准已取消，未保存本次结果。", NoiseMessageTone.Warning);
            AppendLog(LogLevel.Info, "噪音校准已取消");
        }
        catch (Exception ex)
        {
            NoiseProgressText.Text = "校准失败";
            ShowNoiseMessage($"噪音校准失败：{ex.Message}", NoiseMessageTone.Error);
            AppendLog(LogLevel.Warning, $"噪音校准失败：{ex.Message}");
        }
        finally
        {
            _noiseLiveProfile = null;
            await RestoreNoiseDeviceAsync(restore, "噪音校准结束");
            EndNoiseOperation();
        }
    }

    private void NoiseClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        if (_noiseProfile is null)
        {
            ShowNoiseMessage("当前没有本机噪音校准。", NoiseMessageTone.Warning);
            return;
        }

        bool deleted = NoiseCalibrationStore.Delete();
        _noiseProfile = null;
        _lastSmartSentDuty = null;
        _smartEngine.ResetRamp();
        NoiseProgressBar.Value = 0;
        NoiseProgressText.Text = "空闲";
        UpdateNoiseUi();
        UpdateNoiseMicHint();

        if (deleted)
        {
            ShowNoiseMessage("已清除本机噪音校准。静音优先退回固定 92% 上限。", NoiseMessageTone.Info);
            AppendLog(LogLevel.Info, "已清除本机噪音校准");
        }
        else
        {
            ShowNoiseMessage("校准数据已从本次运行移除，但删除本机文件失败。", NoiseMessageTone.Warning);
        }
    }

    private CancellationTokenSource BeginNoiseOperation(string startText)
    {
        _noiseCts?.Dispose();
        _noiseCts = new CancellationTokenSource();
        _noiseCalibrationRunning = true;
        SetNoiseBusyState(true);
        NoiseProgressBar.Value = 0;
        NoiseProgressText.Text = startText;
        HideNoiseMessage();
        return _noiseCts;
    }

    private void EndNoiseOperation()
    {
        _noiseCalibrationRunning = false;
        SetNoiseBusyState(false);
        _noiseCts?.Dispose();
        _noiseCts = null;
        UpdateNoiseUi();
    }

    private void SetNoiseBusyState(bool busy)
    {
        NoiseCalibrateButton.IsEnabled = !busy;
        NoiseAmbientButton.IsEnabled = !busy;
        NoiseRefreshMicButton.IsEnabled = !busy;
        NoiseMicComboBox.IsEnabled = !busy;
        NoiseSettleSecondsBox.IsEnabled = !busy;
        NoiseSampleSecondsBox.IsEnabled = !busy;
        NoiseClearButton.IsEnabled = !busy && _noiseProfile is not null;
        NoiseCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        NoiseCancelButton.IsEnabled = busy;
    }

    /// <summary>校准中每采完一档就用已采的点生成一份实时曲线快照，立即画到图上，不等全部完成。</summary>
    private void ShowNoiseLiveProfile(
        MicrophoneDeviceInfo microphone,
        List<NoiseSamplePoint> points,
        double ambientDbfs,
        double ambientRms)
    {
        // 每次都是新对象：图表和列表只在引用变化时刷新
        _noiseLiveProfile = new NoiseCalibrationProfile
        {
            MicrophoneId = microphone.Id,
            MicrophoneName = microphone.Name,
            AmbientDbfs = ambientDbfs,
            AmbientRms = ambientRms,
            SampleDurationMs = _noiseSampleSeconds * 1000,
            Points = [.. points]
        };
        UpdateNoiseUi();
    }

    private async Task RestoreNoiseDeviceAsync(RestoreMode? restore, string reason)
    {
        if (restore is null)
        {
            return;
        }

        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
        {
            _pendingRestoreMode = restore;
            _pendingRestoreReason = reason;
            AppendLog(LogLevel.Info, $"{reason}：设备未连接，已记为待恢复");
            return;
        }

        bool ok;
        string description;
        if (restore.IsManual)
        {
            bool modeOk = await _serialClient.SendCommandAsync("#MODE M");
            ok = modeOk && await _serialClient.SendCommandAsync(
                "#DUTY " + restore.Duty.ToString(CultureInfo.InvariantCulture));
            description = $"恢复手动 {restore.Duty}%";
            if (ok)
            {
                _lastDutyCycle = restore.Duty;
                _lastRpm = FanCurve.DutyToRpm(restore.Duty);
            }
        }
        else if (restore.SlotNumber >= 1)
        {
            ok = await _serialClient.SendCommandAsync(
                "#MODE " + restore.SlotNumber.ToString(CultureInfo.InvariantCulture));
            description = $"恢复槽位 {restore.SlotNumber}";
        }
        else
        {
            return;
        }

        _lastSmartSentDuty = null;
        _smartModeArmed = false;
        AppendLog(ok ? LogLevel.Info : LogLevel.Warning, $"{reason}：{description}{(ok ? string.Empty : " 失败")}");
        if (!ok)
        {
            _pendingRestoreMode = restore;
            _pendingRestoreReason = reason;
        }
    }

    private void UpdateNoiseUi()
    {
        if (NoiseStateText is null)
        {
            return;
        }

        bool usable = _noiseProfile is { IsUsable: true };
        NoiseCalibrationProfile? live = _noiseLiveProfile;
        NoiseStateText.Text = live is not null ? "校准中" : usable ? "已校准" : "未校准";
        NoiseStateText.Foreground = live is not null
            ? (Brush)FindResource("AccentBrush")
            : usable
                ? new SolidColorBrush(Color.FromRgb(52, 211, 153))
                : (Brush)FindResource("TextMutedBrush");

        NoiseProfileChart.IsLive = live is not null;
        NoiseProfileChart.Profile = live ?? _noiseProfile;
        CurveEditor.NoiseProfile = _noiseProfile;
        NoisePointsList.ItemsSource = live?.Points ?? _noiseProfile?.Points;
        NoiseEmptyText.Visibility = usable || live is not null ? Visibility.Collapsed : Visibility.Visible;
        NoiseClearButton.IsEnabled = !_noiseCalibrationRunning && _noiseProfile is not null;

        if (live is not null)
        {
            string microphoneName = string.IsNullOrWhiteSpace(live.MicrophoneName)
                ? "麦克风"
                : live.MicrophoneName;
            NoiseSummaryText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{microphoneName} · 校准中：已采样 {live.Points.Count}/{NoiseStepDuties.Length} 档 · {live.AmbientText} · {live.SampleDurationMs / 1000.0:0.#} 秒/档");
            NoiseKneeText.Text = "静音拐点：校准完成后计算";
        }
        else if (_noiseProfile is { IsUsable: true } profile)
        {
            string microphoneName = string.IsNullOrWhiteSpace(profile.MicrophoneName)
                ? "麦克风"
                : profile.MicrophoneName;
            NoiseSummaryText.Text =
                $"{microphoneName} · {profile.AmbientText} · {profile.SampleDurationMs / 1000.0:0.#} 秒/档 · {profile.CalibratedText}";
            NoiseKneeText.Text = profile.QuietCeilingDuty is int ceiling
                ? string.Create(CultureInfo.InvariantCulture,
                    $"静音拐点：{ceiling}%（{FanCurve.DutyToRpm(ceiling):N0} RPM）。静音优先以它为输出上限，误差 ≥ 8°C 时自动解除。")
                : "静音拐点：数据不足";
        }
        else
        {
            NoiseSummaryText.Text = "尚未校准。完成一次采样后会显示曲线、环境底噪与静音拐点。";
            NoiseKneeText.Text = "静音拐点：--";
        }

        UpdateSmartUi();
    }

    private void ShowNoiseMessage(string message, NoiseMessageTone tone)
    {
        if (NoiseMessageBorder is null)
        {
            return;
        }

        (Color text, byte backgroundAlpha) = tone switch
        {
            NoiseMessageTone.Error => (Color.FromRgb(248, 113, 113), (byte)26),
            NoiseMessageTone.Warning => (Color.FromRgb(245, 158, 11), (byte)26),
            _ => (Color.FromRgb(52, 211, 153), (byte)26)
        };

        NoiseMessageText.Text = message;
        NoiseMessageText.Foreground = new SolidColorBrush(text);
        NoiseMessageBorder.Background = new SolidColorBrush(Color.FromArgb(backgroundAlpha, text.R, text.G, text.B));
        NoiseMessageBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(90, text.R, text.G, text.B));
        NoiseMessageBorder.Visibility = Visibility.Visible;
    }

    private void HideNoiseMessage()
    {
        if (NoiseMessageBorder is not null)
        {
            NoiseMessageBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void PersistLibrarySoon()
    {
        _librarySaveTimer.Stop();
        _librarySaveTimer.Start();
    }

    // === 时间表 ===

    private void InitializeSchedulePage()
    {
        _scheduleUiLoading = true;
        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        _scheduleUiLoading = false;
        UpdateScheduleUi();
    }

    private void RebuildScheduleTargets()
    {
        var signatureBuilder = new StringBuilder();
        for (int i = 0; i < _library.Slots.Count; i++)
        {
            SlotAssignment slot = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            signatureBuilder.Append(i).Append('|').Append(slot.Name).Append('|').Append(profile?.Name).Append(';');
        }

        foreach (GearProfile gear in _library.Gears)
        {
            signatureBuilder.Append(gear.No).Append('|').Append(gear.Name).Append('|').Append(gear.Rpm).Append(';');
        }

        string signature = signatureBuilder.ToString();
        if (string.Equals(signature, _scheduleTargetsSignature, StringComparison.Ordinal))
        {
            return;
        }

        _scheduleTargetsSignature = signature;
        ScheduleTargets.Clear();
        for (int i = 0; i < _library.Slots.Count; i++)
        {
            SlotAssignment slot = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            ScheduleTargets.Add(new ScheduleTargetOption(
                ScheduleTarget.SlotKey(i + 1),
                profile is null
                    ? $"槽位 {i + 1} · {slot.Name}"
                    : $"槽位 {i + 1} · {slot.Name}（{profile.Name}）"));
        }

        foreach (GearProfile gear in _library.Gears)
        {
            ScheduleTargets.Add(new ScheduleTargetOption(
                ScheduleTarget.GearKey(gear.No),
                $"挡位 {gear.No} · {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM）"));
        }
    }

    private void RebuildSmartBaseCombo()
    {
        if (SmartBaseCombo is null)
        {
            return;
        }

        bool previous = _smartUiLoading;
        _smartUiLoading = true;
        var options = new List<ScheduleTargetOption> { new("AUTO", "跟随当前生效槽位") };
        options.AddRange(ScheduleTargets);
        SmartBaseCombo.ItemsSource = options;
        SmartBaseCombo.SelectedValue = Smart.BaseGearNumber > 0
            ? ScheduleTarget.GearKey(Smart.BaseGearNumber)
            : Smart.BaseSlotNumber > 0
                ? ScheduleTarget.SlotKey(Smart.BaseSlotNumber)
                : "AUTO";
        _smartUiLoading = previous;
    }

    private bool EnsureScheduleCapacity()
    {
        if (_library.Schedules.Count < ScheduleEntry.MaxEntries)
        {
            return true;
        }

        AppendLog(LogLevel.Warning, $"时间表最多 {ScheduleEntry.MaxEntries} 条，请先删除不用的时段");
        return false;
    }

    private void AddScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureScheduleCapacity())
        {
            return;
        }

        string target = ScheduleTargets.Count > 0 ? ScheduleTargets[0].Key : ScheduleTarget.SlotKey(1);
        _library.Schedules.Add(new ScheduleEntry { Target = target });
        CurveLibraryStore.SaveLight(_library);
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
        AppendLog(LogLevel.Info, "已添加时间表时段（默认 08:00–18:00 工作日）");
    }

    private void ScheduleField_Changed(object sender, RoutedEventArgs e)
    {
        if (_scheduleUiLoading)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: ScheduleEntry entry } &&
            !ScheduleTarget.TryParse(entry.Target, out _, out _))
        {
            return;
        }

        CurveLibraryStore.SaveLight(_library);
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    private void ScheduleTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_scheduleUiLoading ||
            sender is not ComboBox { DataContext: ScheduleEntry entry, SelectedValue: string key })
        {
            return;
        }

        if (!ScheduleTarget.TryParse(key, out _, out _) ||
            string.Equals(entry.Target, key, StringComparison.Ordinal))
        {
            return;
        }

        entry.Target = key;
        CurveLibraryStore.SaveLight(_library);
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    private void ScheduleTimeBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ScheduleTimeBox_LostFocus(sender, e);
            e.Handled = true;
        }
    }

    private void ScheduleTimeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_scheduleUiLoading || sender is not TextBox box || box.DataContext is not ScheduleEntry entry)
        {
            return;
        }

        bool isStart = string.Equals(box.Tag?.ToString(), "Start", StringComparison.Ordinal);
        if (ScheduleTime.TryParse(box.Text, out TimeOnly time))
        {
            string formatted = ScheduleTime.Format(time);
            if (isStart)
            {
                entry.StartText = formatted;
            }
            else
            {
                entry.EndText = formatted;
            }

            box.Text = formatted;
        }
        else
        {
            AppendLog(LogLevel.Warning, "时间格式应为 HH:mm（例如 08:30）");
            entry.Normalize();
            box.Text = isStart ? entry.StartText : entry.EndText;
        }

        if (ScheduleTime.TryParse(entry.StartText, out TimeOnly start) &&
            ScheduleTime.TryParse(entry.EndText, out TimeOnly end) &&
            start == end)
        {
            entry.Normalize();
            box.Text = isStart ? entry.StartText : entry.EndText;
            AppendLog(LogLevel.Warning, "开始与结束时间不能相同，已自动顺延 1 小时");
        }

        CurveLibraryStore.Save(_library);
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    private void ScheduleCopyButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ScheduleEntry entry ||
            !EnsureScheduleCapacity())
        {
            return;
        }

        _library.Schedules.Add(entry.Clone());
        CurveLibraryStore.SaveLight(_library);
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    private void ScheduleDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ScheduleEntry entry)
        {
            return;
        }

        _library.Schedules.Remove(entry);
        if (ReferenceEquals(_pendingScheduleEntry, entry))
        {
            _pendingScheduleEntry = null;
        }

        CurveLibraryStore.SaveLight(_library);
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    /// <summary>一次时间表评估的结果；供“应用当前时段”在按钮旁给出反馈。</summary>
    private enum ScheduleApplyResult
    {
        Applied,
        NoActivePeriod,
        DeviceNotReady,
        Busy,
        Failed
    }

    private async void ScheduleApplyNow_Click(object sender, RoutedEventArgs e)
    {
        ScheduleApplyResult result = await EvaluateScheduleAsync(force: true);

        // 定时评估是静默的；手动点击必须说清楚做了什么、为什么没做
        if (result == ScheduleApplyResult.NoActivePeriod)
        {
            AppendLog(LogLevel.Info, "手动应用当前时段：当前没有生效中的时段，无需下发");
        }

        (string message, bool ok) = result switch
        {
            ScheduleApplyResult.Applied => ("已重新下发当前时段", true),
            ScheduleApplyResult.NoActivePeriod => ("当前没有生效中的时段", false),
            ScheduleApplyResult.DeviceNotReady => ("设备未连接，已记为待应用", false),
            ScheduleApplyResult.Busy => ("正在执行其他操作，稍后重试", false),
            _ => ("应用失败，详见日志", false)
        };
        ShowHeaderFeedback(ScheduleHeaderFeedback, ScheduleHeaderFeedbackText, message, ok);
    }

    private async Task TryApplyPendingScheduleAsync()
    {
        if (_pendingScheduleEntry is null || _scheduleApplying)
        {
            return;
        }

        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
        {
            return;
        }

        await EvaluateScheduleAsync(force: true);
    }

    private async Task<ScheduleApplyResult> EvaluateScheduleAsync(bool force = false)
    {
        if (_scheduleApplying || _noiseCalibrationRunning)
        {
            return ScheduleApplyResult.Busy;
        }

        _scheduleApplying = true;
        try
        {
            DateTime now = DateTime.Now;
            ScheduleOccurrence? active = ScheduleService.GetActive(_library.Schedules, now);

            if (active is null)
            {
                if (_pendingScheduleEntry is not null)
                {
                    _pendingScheduleEntry = null;
                    AppendLog(LogLevel.Info, "待应用的时间表时段已结束，待应用记录已清除");
                }

                if (_appliedScheduleKey is not null)
                {
                    _appliedScheduleKey = null;
                    AppendLog(LogLevel.Info, "时间表时段结束");
                    if (!Smart.Enabled)
                    {
                        await RestoreModeAfterScheduleAsync();
                    }

                    _restoreMode = null;
                    UpdateCurveRow();
                }

                UpdateScheduleUi();
                UpdateSmartUi();
                return ScheduleApplyResult.NoActivePeriod;
            }

            if (!force && string.Equals(active.Key, _appliedScheduleKey, StringComparison.Ordinal))
            {
                UpdateScheduleUi();
                return ScheduleApplyResult.Applied;
            }

            if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
            {
                bool alreadyPending = ReferenceEquals(_pendingScheduleEntry, active.Entry);
                _pendingScheduleEntry = active.Entry;
                if (!alreadyPending)
                {
                    AppendLog(
                        LogLevel.Info,
                        $"时间表到点（{active.Entry.WindowText} → {ScheduleTarget.Describe(active.Entry.Target, _library)}），设备未就绪，记为待应用");
                }

                UpdateScheduleUi();
                return ScheduleApplyResult.DeviceNotReady;
            }

            return await ApplyScheduleOccurrenceAsync(active)
                ? ScheduleApplyResult.Applied
                : ScheduleApplyResult.Failed;
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Warning, $"时间表执行异常已隔离: {ex.Message}");
            return ScheduleApplyResult.Failed;
        }
        finally
        {
            _scheduleApplying = false;
        }
    }

    /// <summary>下发一个时段的目标；返回是否已成功应用（失败原因已写入日志）。</summary>
    private async Task<bool> ApplyScheduleOccurrenceAsync(ScheduleOccurrence occurrence)
    {
        ScheduleEntry entry = occurrence.Entry;
        if (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number))
        {
            AppendLog(LogLevel.Warning, $"时间表目标无效：{entry.Target}");
            return false;
        }

        if (_restoreMode is null)
        {
            _restoreMode = CaptureRestoreMode();
        }

        bool ok;
        string applied;
        if (kind == ScheduleTargetKind.Slot)
        {
            if (number < 1 || number > _library.Slots.Count)
            {
                AppendLog(LogLevel.Warning, $"时间表目标槽位 {number} 不存在，已跳过");
                return false;
            }

            _smartBaseSlot = number;
            ok = await _serialClient.SendCommandAsync("#MODE " + number.ToString(CultureInfo.InvariantCulture));
            applied = $"切换到槽位 {number}（{_library.Slots[number - 1].Name}）";
        }
        else
        {
            GearProfile? gear = _library.Gears.FirstOrDefault(g => g.No == number);
            if (gear is null)
            {
                AppendLog(LogLevel.Warning, $"时间表目标挡位 {number} 不存在，已跳过");
                return false;
            }

            bool modeOk = await _serialClient.SendCommandAsync("#MODE M");
            ok = modeOk && await _serialClient.SendCommandAsync(
                "#DUTY " + gear.DutyPercent.ToString(CultureInfo.InvariantCulture));
            applied = $"切换到挡位 {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM / #DUTY {gear.DutyPercent}）";
        }

        if (!ok)
        {
            _pendingScheduleEntry = entry;
            AppendLog(LogLevel.Warning, $"时间表下发失败：{applied}，已记为待应用");
            UpdateScheduleUi();
            return false;
        }

        _appliedScheduleKey = occurrence.Key;
        _pendingScheduleEntry = null;
        _smartModeArmed = false;
        _lastSmartSentDuty = null;

        AppendLog(LogLevel.Info, $"时间表已应用 {entry.DaysText} {entry.WindowText}：{applied}");
        UpdateCurveRow();
        UpdateScheduleUi();

        if (Smart.Enabled)
        {
            _smartEngine.ResetRamp();
            await ApplySmartControlAsync(GetCurveTemperature(), CancellationToken.None);
        }

        return true;
    }

    private RestoreMode? CaptureRestoreMode()
    {
        if (_deviceState is not null)
        {
            return new RestoreMode(_deviceState.IsManual, _deviceState.SlotNumber, _deviceState.Duty);
        }

        int slot = ResolveSmartBaseSlotNumber();
        return slot >= 1 ? new RestoreMode(false, slot, _lastDutyCycle ?? 0) : null;
    }

    private async Task RestoreModeAfterScheduleAsync()
    {
        if (_restoreMode is null)
        {
            return;
        }

        RestoreMode restore = _restoreMode;
        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
        {
            _pendingRestoreMode = restore;
            _pendingRestoreReason = "时间表结束";
            AppendLog(LogLevel.Info, "时间表结束：设备未连接，已记为待恢复");
            return;
        }

        if (restore.IsManual)
        {
            bool modeOk = await _serialClient.SendCommandAsync("#MODE M");
            bool dutyOk = modeOk && await _serialClient.SendCommandAsync(
                "#DUTY " + restore.Duty.ToString(CultureInfo.InvariantCulture));
            AppendLog(
                dutyOk ? LogLevel.Info : LogLevel.Warning,
                dutyOk ? $"时间表结束：已恢复手动 {restore.Duty}%" : "时间表结束：恢复手动模式失败");
            if (!dutyOk)
            {
                _pendingRestoreMode = restore;
                _pendingRestoreReason = "时间表结束";
            }

            return;
        }

        if (restore.SlotNumber >= 1)
        {
            bool ok = await _serialClient.SendCommandAsync("#MODE " + restore.SlotNumber.ToString(CultureInfo.InvariantCulture));
            AppendLog(
                ok ? LogLevel.Info : LogLevel.Warning,
                ok ? $"时间表结束：已恢复槽位 {restore.SlotNumber}" : "时间表结束：恢复槽位失败");
            if (!ok)
            {
                _pendingRestoreMode = restore;
                _pendingRestoreReason = "时间表结束";
            }
        }
    }

    private async Task TryApplyPendingRestoreAsync()
    {
        if (_pendingRestoreMode is not { } restore ||
            _serialClient.State != ConnectionState.Connected ||
            !_isEnhanced)
        {
            return;
        }

        _pendingRestoreMode = null;
        bool ok;
        if (restore.IsManual)
        {
            bool modeOk = await _serialClient.SendCommandAsync("#MODE M");
            ok = modeOk && await _serialClient.SendCommandAsync(
                "#DUTY " + restore.Duty.ToString(CultureInfo.InvariantCulture));
            if (ok)
            {
                _lastDutyCycle = restore.Duty;
                _lastRpm = FanCurve.DutyToRpm(restore.Duty);
            }
        }
        else if (restore.SlotNumber >= 1)
        {
            ok = await _serialClient.SendCommandAsync(
                "#MODE " + restore.SlotNumber.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            return;
        }

        _lastSmartSentDuty = null;
        _smartModeArmed = false;
        if (!ok)
        {
            _pendingRestoreMode = restore;
        }

        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            $"{_pendingRestoreReason}：{(ok ? "已补恢复" : "补恢复失败，保留待恢复")}");
    }

    private void UpdateScheduleUi()
    {
        if (ScheduleNextText is null)
        {
            return;
        }

        DateTime now = DateTime.Now;
        ScheduleOccurrence? active = ScheduleService.GetActive(_library.Schedules, now);
        ScheduleOccurrence? next = ScheduleService.GetNext(_library.Schedules, now);

        if (ScheduleEmptyText is not null)
        {
            ScheduleEmptyText.Visibility = _library.Schedules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (_pendingScheduleEntry is not null && ReferenceEquals(entry, _pendingScheduleEntry))
            {
                entry.StatusText = "待应用（未连接）";
            }
            else if (active is not null && ReferenceEquals(entry, active.Entry) &&
                     string.Equals(active.Key, _appliedScheduleKey, StringComparison.Ordinal))
            {
                entry.StatusText = "生效中";
            }
            else if (active is not null && ReferenceEquals(entry, active.Entry))
            {
                entry.StatusText = "应生效（待下发）";
            }
            else
            {
                entry.StatusText = "—";
            }
        }

        ScheduleActiveText.Text = active is null
            ? "当前时段：无（保持现有模式）"
            : $"当前时段：{active.Entry.DaysText} · {active.Entry.WindowText} · {ScheduleTarget.Describe(active.Entry.Target, _library)} · {ScheduleService.FormatRemaining(active.End, now)}";

        ScheduleNextText.Text = next is null
            ? "下一条生效：没有启用的时段"
            : $"下一条生效：{ScheduleService.FormatRelative(next.Start, now)} · {next.Entry.DaysText} · {ScheduleTarget.Describe(next.Entry.Target, _library)}";

        if (_pendingScheduleEntry is not null)
        {
            SchedulePendingText.Visibility = Visibility.Visible;
            SchedulePendingText.Text =
                $"待应用：{_pendingScheduleEntry.WindowText} → {ScheduleTarget.Describe(_pendingScheduleEntry.Target, _library)}（设备就绪后自动补发）";
        }
        else
        {
            SchedulePendingText.Visibility = Visibility.Collapsed;
        }

        ScheduleDeviceText.Text = _serialClient.State == ConnectionState.Connected
            ? (_isEnhanced ? "设备已就绪：到点下发 #MODE / #DUTY" : "设备已连接，但固件仅支持温度回传")
            : "设备未连接：到点只记录待应用，重连后补发";

        UpdateSyncBadge();
    }

    // === 曲线页同步提示 ===

    private float? GetCurveTemperature() => MaxTemperature(_lastCpuTemp, _lastGpuTemp);

    private static float? MaxTemperature(float? cpu, float? gpu)
    {
        if (cpu.HasValue && gpu.HasValue)
        {
            return Math.Max(cpu.Value, gpu.Value);
        }

        return cpu ?? gpu;
    }

    private void UpdateCurvePageLive()
    {
        if (CurveTempStatusText is null)
        {
            return;
        }

        CurveEditor.CurrentTemperature = GetCurveTemperature();
        UpdateCurveTempStatus();
        UpdateCurveSyncHint();
    }

    private void UpdateCurveTempStatus()
    {
        if (CurveTempStatusText is null)
        {
            return;
        }

        CurveProfile? profile = _selectedCurve;
        if (profile is null || profile.Points.Count == 0)
        {
            CurveTempStatusText.Text = "当前温度: -- · 目标 --% · 实际 --%";
            return;
        }

        float? temp = GetCurveTemperature();
        string tempText = temp.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{temp.Value:F0}°C")
            : "--";
        string targetText = "--%";
        if (temp.HasValue)
        {
            int targetRpm = FanCurve.Evaluate(profile.Points, temp.Value);
            int targetDuty = FanCurve.RpmToDuty(targetRpm);
            targetText = string.Create(CultureInfo.InvariantCulture, $"{targetDuty}% · {targetRpm:N0} RPM");
        }

        (int? actual, string suffix) = GetActualCurveRpm(profile);
        string actualText = "--%";
        if (actual.HasValue)
        {
            int actualDuty = FanCurve.RpmToDuty(actual.Value);
            actualText = string.Create(CultureInfo.InvariantCulture, $"{actualDuty}% · {actual.Value:N0} RPM");
        }

        string suffixText = string.IsNullOrEmpty(suffix) ? string.Empty : $"（{suffix}）";
        CurveTempStatusText.Text = $"当前 {tempText} · 目标 {targetText} · 实际 {actualText}{suffixText}";
    }

    private (int? Rpm, string Suffix) GetActualCurveRpm(CurveProfile profile)
    {
        if (_serialClient.State != ConnectionState.Connected)
        {
            return (null, "设备未连接");
        }

        if (!_isEnhanced || _deviceState is null)
        {
            return (_lastRpm, _lastRpm.HasValue ? "仅温度" : "等待状态");
        }

        int duty = _lastDutyCycle ?? _deviceState.Duty;
        int rpm = _lastRpm ?? FanCurve.DutyToRpm(duty);
        if (_deviceState.IsManual)
        {
            return (rpm, "手动");
        }

        if (_deviceState.SlotNumber >= 1 && _deviceState.SlotNumber <= CurveSlots.Count)
        {
            SlotRowViewModel activeRow = CurveSlots[_deviceState.SlotNumber - 1];
            if (ReferenceEquals(activeRow.Profile, profile))
            {
                return (rpm, "运行中");
            }
        }

        return (rpm, "预览");
    }

    private void UpdateCurveSyncHint()
    {
        if (CurveSyncHintText is null)
        {
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            CurveSyncHintText.Text = "设备未连接：修改只保存在本地 profiles.json（v3，界面按占空比编辑）。";
            return;
        }

        if (_deviceState is null)
        {
            CurveSyncHintText.Text = "等待设备状态…";
            return;
        }

        CurveSyncHintText.Text = LibraryMatchesDevice()
            ? "设备槽位与本地曲线库一致；界面按占空比编辑，RPM 为辅助预览。"
            : "设备与本地不一致：点“同步到设备（#SLOTS）”下发，或从设备导入。";
    }

    private void UpdateCurveStatus(string message)
    {
        if (CurveStatusText is not null)
        {
            CurveStatusText.Text = message;
        }
    }

    private async void CurveSyncButton_Click(object sender, RoutedEventArgs e)
    {
        bool ready = _isEnhanced && _serialClient.State == ConnectionState.Connected;
        bool ok = await SendSlotsAsync("曲线页手动同步");
        ShowHeaderFeedback(
            CurveHeaderFeedback,
            CurveHeaderFeedbackText,
            !ready ? "设备未连接，无法同步" : ok ? "已同步到设备" : "同步失败，详见日志",
            ok);
    }

    private void CurveImportButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasConsistent = LibraryMatchesDevice();
        int imported = ImportSlotsFromDevice();
        ShowHeaderFeedback(
            CurveHeaderFeedback,
            CurveHeaderFeedbackText,
            imported < 0
                ? "设备未就绪，无法导入"
                : wasConsistent ? "已导入：与本地一致" : $"已从设备导入 {imported} 个槽位",
            imported >= 0);
    }

    private void EditCurveButton_Click(object sender, RoutedEventArgs e)
    {
        // 旧的模态 CurveSlotDialog 入口已改为单窗口内容页，不再 ShowDialog
        AppendLog(LogLevel.Info, "切换到调速曲线与挡位页面");
        NavigateTo("Curve");
    }

    private string BuildSlotsCommand()
    {
        var sb = new StringBuilder("#SLOTS ");
        sb.Append(_library.Slots.Count.ToString(CultureInfo.InvariantCulture));
        foreach (SlotAssignment slot in _library.Slots)
        {
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            if (profile is null)
            {
                continue;
            }

            sb.Append('|');
            sb.Append(slot.Name);
            sb.Append(';');
            sb.Append(FanCurve.ToProtocol(profile.Points));
        }

        return sb.ToString();
    }

    private void QueueAutoSyncSlots(string reason)
    {
        // 未连接时保留“已保存本地”的提示，不覆盖成“设备未连接”；
        // 连续编辑/页面初始化会多次调用，用 300 ms 合并成一次下发。
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        _pendingSlotsSyncReason = reason;
        _slotsSyncTimer.Stop();
        _slotsSyncTimer.Start();
    }

    private async Task FlushAutoSyncSlotsAsync()
    {
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        // 设备已经一致时不必重复下发，但仍要补发删除槽位后的 #MODE。
        if (LibraryMatchesDevice())
        {
            await ApplyPendingModeAfterSlotsAsync();
            return;
        }

        string command = BuildSlotsCommand();
        if (string.Equals(command, _lastAutoSlotsCommand, StringComparison.Ordinal))
        {
            await ApplyPendingModeAfterSlotsAsync();
            return;
        }

        _lastAutoSlotsCommand = command;
        bool ok = await SendSlotsAsync(_pendingSlotsSyncReason ?? "自动同步");
        if (!ok)
        {
            _lastAutoSlotsCommand = null;
        }
    }

    private async Task<bool> ApplyPendingModeAfterSlotsAsync()
    {
        if (_pendingModeAfterSlotsSync is not int mode)
        {
            return true;
        }

        int target = Math.Clamp(mode, 1, Math.Max(1, CurveSlots.Count));
        bool ok = await _serialClient.SendCommandAsync(
            "#MODE " + target.ToString(CultureInfo.InvariantCulture));
        if (ok)
        {
            _pendingModeAfterSlotsSync = null;
            AppendLog(LogLevel.Info, $"槽位同步后已切换模式 {target}");
        }
        else
        {
            AppendLog(LogLevel.Warning, "槽位表已同步，但删除槽位后的 #MODE 切换失败；待下次同步重试");
        }

        return ok;
    }

    private async Task<bool> SendSlotsAsync(string reason)
    {
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            UpdateCurveStatus("设备未连接，槽位仅保存在本地");
            UpdateCurveSyncHint();
            AppendLog(LogLevel.Warning, $"槽位表未下发（{reason}）：设备未连接");
            return false;
        }

        string command = BuildSlotsCommand();
        bool ok = await _serialClient.SendCommandAsync(command);
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok ? $"已同步槽位表到设备（{reason}）" : $"槽位表同步失败（{reason}）");
        UpdateCurveStatus(ok ? $"已同步到设备（{reason}）" : $"同步失败（{reason}）");
        UpdateCurveSyncHint();
        if (ok)
        {
            await ApplyPendingModeAfterSlotsAsync();
        }

        return ok;
    }

    private void SyncToDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SendSlotsAsync("手动同步");
    }

    private void ImportFromDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        ImportSlotsFromDevice();
    }

    /// <summary>把设备当前槽位表读回本地曲线库；返回导入的槽位数，设备状态未就绪时返回 -1。</summary>
    private int ImportSlotsFromDevice()
    {
        if (_deviceState is null)
        {
            AppendLog(LogLevel.Warning, "从设备导入已跳过：尚未收到设备状态");
            return -1;
        }

        var usedNames = new HashSet<string>(_library.Profiles.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var imported = new List<SlotAssignment>();
        for (int i = 0; i < _deviceState.Slots.Count; i++)
        {
            CoolerSlotState slot = _deviceState.Slots[i];

            // 多条曲线点完全相同时，优先保留该槽位现在绑定的那条；
            // 否则导入会把槽位悄悄改绑到另一条点相同的曲线上。
            CurveProfile? profile = FindCurrentSlotProfile(slot, i) ??
                                    _library.Profiles.FirstOrDefault(p => FanCurve.AreEqual(p.Points, slot.Points));
            if (profile is null)
            {
                string name = CurveLibrary.MakeUniqueProfileName("IMP", usedNames);
                profile = new CurveProfile
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = name,
                    Points = FanCurve.Clone(slot.Points)
                };
                _library.Profiles.Add(profile);
            }

            imported.Add(new SlotAssignment(profile.Id, slot.Name));
        }

        _library.Slots.Clear();
        foreach (SlotAssignment assignment in imported)
        {
            _library.Slots.Add(assignment);
        }

        CurveLibraryStore.Save(_library);
        RebuildModeButtons();
        RebuildCurveSlots();
        RebuildScheduleTargets();
        RebuildSmartBaseCombo();
        UpdateScheduleUi();
        if (_selectedSlotRow?.Profile is CurveProfile selectedImport)
        {
            CurveSelectCombo.SelectedItem = selectedImport;
            LoadCurveEditor(selectedImport);
        }

        UpdateCurveRow();
        UpdateSyncBanner();
        RefreshTray();
        UpdateCurvePageLive();
        UpdateCurveStatus("已从设备导入槽位");
        AppendLog(LogLevel.Info, "已从设备导入槽位表到本地曲线库");
        return imported.Count;
    }

    /// <summary>设备槽位在本地当前绑定的曲线（按槽位名，退而按序号）；点不一致时视为没有。</summary>
    private CurveProfile? FindCurrentSlotProfile(CoolerSlotState slot, int index)
    {
        SlotAssignment? current = _library.Slots.FirstOrDefault(s =>
            string.Equals(s.Name, slot.Name, StringComparison.Ordinal));
        current ??= index < _library.Slots.Count ? _library.Slots[index] : null;
        if (current is null)
        {
            return null;
        }

        CurveProfile? profile = _library.GetProfile(current.ProfileId);
        return profile is not null && FanCurve.AreEqual(profile.Points, slot.Points) ? profile : null;
    }

    private async Task SendDutyAsync()
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        if (!_isEnhanced ||
            _serialClient.State != ConnectionState.Connected ||
            _deviceState?.IsManual != true)
        {
            return;
        }

        int duty = (int)Math.Round(DutySlider.Value);
        await _serialClient.SendCommandAsync("#DUTY " + duty.ToString(CultureInfo.InvariantCulture));
        // 用户手动拨动滑杆后，让智能调节在下一拍重新接管
        _lastSmartSentDuty = null;
    }

    private async Task SendOffDutyAsync()
    {
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        int duty = (int)Math.Round(OffDutySlider.Value);
        await _serialClient.SendCommandAsync("#OFFDUTY " + duty.ToString(CultureInfo.InvariantCulture));
    }

    private void DutySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || _syncingFromState)
        {
            return;
        }

        int duty = (int)Math.Round(e.NewValue);
        DutyValueText.Text = $"{duty}%";
        SetRpmDisplays(duty, FanCurve.DutyToRpm(duty));
        _lastRpm = FanSpec.EstimateRpm(duty);
        if (!_isEnhanced ||
            _serialClient.State != ConnectionState.Connected ||
            _deviceState?.IsManual != true)
        {
            return;
        }

        _dutyLocalEditUntil = DateTime.Now.AddMilliseconds(700);
        _dutyDebounceTimer.Stop();
        _dutyDebounceTimer.Start();
    }

    private void OffDutySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || _syncingFromState)
        {
            return;
        }

        int duty = (int)Math.Round(e.NewValue);
        OffDutyValueText.Text = $"{duty}%";
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        _offDutyLocalEditUntil = DateTime.Now.AddMilliseconds(700);
        _offDutyDebounceTimer.Stop();
        _offDutyDebounceTimer.Start();
    }

    private void PeriodTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitPeriod();
    }

    private void PeriodTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPeriod();
            e.Handled = true;
        }
    }

    private void CommitPeriod()
    {
        if (!int.TryParse(PeriodTextBox.Text, out int period) || period is < 1 or > 60)
        {
            PeriodTextBox.Text = (_deviceState?.PeriodSeconds ?? 5).ToString(CultureInfo.InvariantCulture);
            AppendLog(LogLevel.Warning, "调速周期必须是 1–60 秒");
            return;
        }

        if (_deviceState?.PeriodSeconds == period)
        {
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            PeriodTextBox.Text = (_deviceState?.PeriodSeconds ?? 5).ToString(CultureInfo.InvariantCulture);
            return;
        }

        _ = SendPeriodAsync(period);
    }

    private async Task SendPeriodAsync(int period)
    {
        bool ok = await _serialClient.SendCommandAsync("#PERIOD " + period.ToString(CultureInfo.InvariantCulture));
        if (!ok)
        {
            AppendLog(LogLevel.Warning, "调速周期发送失败");
        }
    }

    private void FrequencyTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitFrequency();
    }

    private void FrequencyTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitFrequency();
            e.Handled = true;
        }
    }

    private void CommitFrequency()
    {
        if (!int.TryParse(FrequencyTextBox.Text, out int frequency) || frequency is < 400 or > 40000)
        {
            FrequencyTextBox.Text = (_deviceState?.FrequencyHz ?? 15000).ToString(CultureInfo.InvariantCulture);
            AppendLog(LogLevel.Warning, "PWM 频率必须在 400–40000 Hz");
            return;
        }

        if (_deviceState?.FrequencyHz == frequency)
        {
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            FrequencyTextBox.Text = (_deviceState?.FrequencyHz ?? 15000).ToString(CultureInfo.InvariantCulture);
            return;
        }

        _ = SendFrequencyAsync(frequency);
    }

    private async Task SendFrequencyAsync(int frequency)
    {
        bool ok = await _serialClient.SendCommandAsync("#FREQ " + frequency.ToString(CultureInfo.InvariantCulture));
        if (!ok)
        {
            AppendLog(LogLevel.Warning, "PWM 频率发送失败");
        }
    }

    private void RefreshTray()
    {
        string? modeName = null;
        if (_deviceState is not null)
        {
            if (_deviceState.IsManual)
            {
                modeName = "手动";
            }
            else if (_deviceState.SlotNumber >= 1 && _deviceState.SlotNumber <= _library.Slots.Count)
            {
                modeName = _library.Slots[_deviceState.SlotNumber - 1].Name;
            }
        }

        _trayService.UpdateState(
            _lastCpuTemp,
            _lastGpuTemp,
            _lastDutyCycle,
            _lastRpm,
            _serialClient.State,
            _serialClient.ActivePortName,
            modeName,
            _isPaused,
            _settings.ShowTempInTray);

        TopModeText.Text = modeName is null ? "模式 --" : $"模式 {modeName}";
    }

    private async Task RefreshPortsAsync(bool selectPreferred)
    {
        RefreshPortsButton.IsEnabled = false;
        try
        {
            string? currentPort = (PortComboBox.SelectedItem as SerialPortOption)?.PortName ?? _settings.PreferredPort;
            _portOptions = await BluetoothPortResolver.DiscoverPortsAsync(_settings.PreferredBluetoothMac, currentPort);

            bool prevInit = _isInitializing;
            _isInitializing = true;
            try
            {
                PortComboBox.ItemsSource = _portOptions;

                SerialPortOption? pick = null;
                if (selectPreferred)
                {
                    if (!string.IsNullOrEmpty(_settings.PreferredBluetoothMac))
                    {
                        pick = _portOptions.FirstOrDefault(p =>
                            !string.IsNullOrEmpty(p.BluetoothMac) &&
                            p.BluetoothMac.Equals(_settings.PreferredBluetoothMac, StringComparison.OrdinalIgnoreCase));
                    }

                    pick ??= _portOptions.FirstOrDefault(p =>
                        p.PortName.Equals(_settings.PreferredPort, StringComparison.OrdinalIgnoreCase));
                }
                else if (!string.IsNullOrEmpty(currentPort))
                {
                    pick = _portOptions.FirstOrDefault(p =>
                        p.PortName.Equals(currentPort, StringComparison.OrdinalIgnoreCase));
                }

                pick ??= _portOptions.FirstOrDefault();
                PortComboBox.SelectedItem = pick;

                if (pick is not null)
                {
                    bool changed = !string.Equals(_settings.PreferredPort, pick.PortName, StringComparison.OrdinalIgnoreCase)
                                   || (!string.IsNullOrEmpty(pick.BluetoothMac) &&
                                       !string.Equals(_settings.PreferredBluetoothMac, pick.BluetoothMac, StringComparison.OrdinalIgnoreCase));
                    _settings.PreferredPort = pick.PortName;
                    if (!string.IsNullOrEmpty(pick.BluetoothMac))
                    {
                        _settings.PreferredBluetoothMac = pick.BluetoothMac;
                    }
                    if (changed)
                    {
                        SettingsStore.Save(_settings);
                    }
                }
            }
            finally
            {
                _isInitializing = prevInit;
            }

            AppendLog(LogLevel.Info, $"扫描到 {_portOptions.Count} 个串口设备" +
                                     (_portOptions.FirstOrDefault() is { } top ? $"，优先推荐: {top.DisplayName}" : string.Empty));
        }
        finally
        {
            RefreshPortsButton.IsEnabled = true;
        }
    }

    private async Task ToggleConnectAsync()
    {
        if (_serialClient.State is ConnectionState.Connected or ConnectionState.Reconnecting)
        {
            await _serialClient.DisconnectAsync();
            return;
        }

        if (_serialClient.State == ConnectionState.Connecting)
        {
            return;
        }

        if (PortComboBox.SelectedItem is not SerialPortOption selected)
        {
            AppendLog(LogLevel.Warning, "请先在下拉框中选择一个串口设备");
            ConnectionDetailText.Text = "请先选择目标串口设备";
            return;
        }

        _settings.PreferredPort = selected.PortName;
        _settings.PreferredBluetoothMac = selected.BluetoothMac ?? string.Empty;
        SettingsStore.Save(_settings);

        await _serialClient.ConnectAsync(selected.PortName, selected.BluetoothMac, selected.DisplayName, _settings.AutoReconnect);
    }

    private void TogglePause()
    {
        _isPaused = !_isPaused;
        _serialClient.SetHeartbeatEnabled(
            !_isPaused &&
            _lastSampleHadData &&
            _serialClient.State == ConnectionState.Connected);
        AppendLog(LogLevel.Info, _isPaused ? "已暂停向散热器推送温度（仅保留本地监测）" : "已恢复向散热器推送温度");
        RefreshTray();
    }

    private void SignalIntervalChanged()
    {
        CancellationTokenSource old = Interlocked.Exchange(ref _intervalSignalCts, new CancellationTokenSource());
        try { old.Cancel(); } catch { }
        old.Dispose();
    }

    public void AppendLog(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        _logs.Add($"[{entry.TimeText}] [{entry.LevelTag}] {entry.Message}");
        while (_logs.Count > 120)
        {
            _logs.RemoveAt(0);
        }

        if (LogPage is not null && LogPage.Visibility == Visibility.Visible && _logs.Count > 0)
        {
            PageLogListBox.ScrollIntoView(_logs[^1]);
        }

        if (ToggleLogButton is not null)
        {
            ToggleLogButton.Content = $"日志 ({_logs.Count})";
        }
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void ShowStartupConfigPage()
    {
        ShowAndActivate();
        NavigateTo("StartupConfig");
    }

    public async Task ExitApplicationAsync()
    {
        if (_isExiting)
        {
            return;
        }
        _isExiting = true;

        _scheduleTimer.Stop();
        _slotsSyncTimer.Stop();
        _librarySaveTimer.Stop();
        _dutyDebounceTimer.Stop();
        _offDutyDebounceTimer.Stop();
        _curveDeleteTimer.Stop();
        SettingsStore.Save(_settings);
        CurveLibraryStore.Save(_library);
        try { _appCts.Cancel(); } catch { }
        try { _noiseCts?.Cancel(); } catch { }
        try { _intervalSignalCts.Cancel(); } catch { }
        await _serialClient.DisposeAsync();
        _trayService.Dispose();
        _appCts.Dispose();
        _intervalSignalCts.Dispose();
        Application.Current.Shutdown(0);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExiting)
        {
            if (_exitOnClose)
            {
                e.Cancel = true;
                _ = ExitApplicationAsync();
                return;
            }

            if (_settings.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            e.Cancel = true;
            _ = ExitApplicationAsync();
            return;
        }
        base.OnClosing(e);
    }

    private void UpdateCloseButtonTooltip()
    {
        CloseWindowButton.ToolTip = _settings.MinimizeToTrayOnClose
            ? "最小化到系统托盘（右键托盘图标可退出）"
            : "退出程序";
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Rect workArea = SystemParameters.WorkArea;
        // 壳层可缩放，但最大不超过当前工作区；最小尺寸由 XAML 的 MinWidth/MinHeight 保证
        MaxHeight = Math.Max(MinHeight, workArea.Height - 4);
        MaxWidth = Math.Max(MinWidth, workArea.Width - 4);
        Top = workArea.Top + Math.Max(0, (workArea.Height - ActualHeight) / 2);
        Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
        ClampToWorkArea();
        SizeChanged += (_, _) => ClampToWorkArea();
    }

    private void ClampToWorkArea()
    {
        if (!IsLoaded)
        {
            return;
        }

        Rect workArea = SystemParameters.WorkArea;
        double maxTop = workArea.Bottom - ActualHeight;
        if (Top > maxTop)
        {
            Top = Math.Max(workArea.Top, maxTop);
        }

        if (Top < workArea.Top)
        {
            Top = workArea.Top;
        }

        double maxLeft = workArea.Right - ActualWidth;
        if (Left > maxLeft)
        {
            Left = Math.Max(workArea.Left, maxLeft);
        }

        if (Left < workArea.Left)
        {
            Left = workArea.Left;
        }
    }

    /// <summary>
    /// 页面级 ScrollViewer 的滚轮接管。内层的 ListBox / 下拉框 / 文本框自带 ScrollViewer，
    /// 即使自己滚不动也会把滚轮事件标记为已处理，页面就收不到。这里在隧道阶段先判断：
    /// 鼠标下方没有能朝该方向滚动的内层 ScrollViewer 时，由页面滚动并截断事件。
    /// </summary>
    private void PageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled ||
            sender is not ScrollViewer page ||
            page.ScrollableHeight <= 0 ||
            !CanScrollToward(page, e.Delta))
        {
            return;
        }

        ScrollViewer? inner = FindNearestScrollViewer(e.OriginalSource as DependencyObject, page);
        if (inner is not null && inner != page && CanScrollToward(inner, e.Delta))
        {
            // 内层自己能滚，保持默认行为
            return;
        }

        e.Handled = true;
        page.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = page
        });
    }

    /// <summary>滚轮向下（delta &lt; 0）/ 向上（delta &gt; 0）时是否还有可滚的余量。</summary>
    private static bool CanScrollToward(ScrollViewer viewer, double delta)
    {
        return delta < 0
            ? viewer.VerticalOffset < viewer.ScrollableHeight - 0.5
            : viewer.VerticalOffset > 0.5;
    }

    /// <summary>从事件源向上找最近的 ScrollViewer；先遇到 stop 或到顶则视为没有。</summary>
    private static ScrollViewer? FindNearestScrollViewer(DependencyObject? source, DependencyObject stop)
    {
        for (DependencyObject? node = source; node is not null && node != stop; node = GetParentNode(node))
        {
            if (node is ScrollViewer viewer)
            {
                return viewer;
            }
        }

        return null;
    }

    private static DependencyObject? GetParentNode(DependencyObject node) =>
        node is Visual visual ? VisualTreeHelper.GetParent(visual) : LogicalTreeHelper.GetParent(node);

    /// <summary>在页面右上角的按钮旁短暂显示一次操作结果，几秒后自动隐藏；同一时刻只保留一个。</summary>
    private void ShowHeaderFeedback(Border host, TextBlock text, string message, bool ok)
    {
        Color tone = ok ? Color.FromRgb(52, 211, 153) : Color.FromRgb(245, 158, 11);
        text.Text = message;
        text.Foreground = new SolidColorBrush(tone);
        host.Background = new SolidColorBrush(Color.FromArgb(26, tone.R, tone.G, tone.B));
        host.BorderBrush = new SolidColorBrush(Color.FromArgb(64, tone.R, tone.G, tone.B));
        host.Visibility = Visibility.Visible;

        if (_headerFeedbackHost is not null && !ReferenceEquals(_headerFeedbackHost, host))
        {
            _headerFeedbackHost.Visibility = Visibility.Collapsed;
        }

        _headerFeedbackHost = host;
        _headerFeedbackTimer.Stop();
        _headerFeedbackTimer.Start();
    }

    // === UI 事件处理 ===

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.IsDarkTheme = !_settings.IsDarkTheme;
        App.ApplyTheme(_settings.IsDarkTheme);
        ThemeIconText.Text = _settings.IsDarkTheme ? "☀" : "🌙";
        SettingsStore.Save(_settings);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseToTrayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.MinimizeToTrayOnClose)
        {
            Hide();
        }
        else
        {
            _ = ExitApplicationAsync();
        }
    }

    private async void RefreshPortsButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshPortsAsync(selectPreferred: false);
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        await ToggleConnectAsync();
    }

    private void RefreshSensorsButton_Click(object sender, RoutedEventArgs e)
    {
        _lastSensorSignature = string.Empty;
        SignalIntervalChanged();
        AppendLog(LogLevel.Info, "已手动触发传感器列表刷新");
    }

    private void PortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || PortComboBox.SelectedItem is not SerialPortOption opt)
        {
            return;
        }

        _settings.PreferredPort = opt.PortName;
        _settings.PreferredBluetoothMac = opt.BluetoothMac ?? string.Empty;
        SettingsStore.Save(_settings);

        if (opt.IsIncomingPort)
        {
            ConnectionDetailText.Text = "提示: 此项为蓝牙传入端口，通常无法主动连接散热器，请选择带设备名的端口";
        }
        else
        {
            ConnectionDetailText.Text = $"已选择 {opt.DisplayName}，点击「连接」生效";
        }
    }

    private void DataSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || DataSourceComboBox.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        if (Enum.TryParse(item.Tag?.ToString(), out DataSourceMode mode))
        {
            _settings.DataSource = mode;
            _lastSensorSignature = string.Empty;
            _lastDiagnosticLogged = null;
            SettingsStore.Save(_settings);
            AppendLog(LogLevel.Info, $"切换数据源为: {item.Content}");
            SignalIntervalChanged();
        }
    }

    private void IntervalComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || IntervalComboBox.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        if (int.TryParse(item.Tag?.ToString(), out int seconds))
        {
            _settings.RefreshIntervalSeconds = Math.Clamp(seconds, 1, 30);
            SettingsStore.Save(_settings);
            AppendLog(LogLevel.Info, $"刷新与推送间隔已即时更新为 {_settings.RefreshIntervalSeconds} 秒");
            SignalIntervalChanged();
        }
    }

    private void CpuSensorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CpuSensorComboBox.SelectedItem is not SensorOption opt)
        {
            return;
        }

        _settings.CpuSensorId = opt.Id;
        CpuSparkline.ClearValues();
        UpdateSensorHints(opt, GpuSensorComboBox.SelectedItem as SensorOption);
        SettingsStore.Save(_settings);
        AppendLog(LogLevel.Info, $"CPU 传感器已切换为: {opt.DisplayName}");
        SignalIntervalChanged();
    }

    private void GpuSensorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || GpuSensorComboBox.SelectedItem is not SensorOption opt)
        {
            return;
        }

        _settings.GpuSensorId = opt.Id;
        GpuSparkline.ClearValues();
        UpdateSensorHints(CpuSensorComboBox.SelectedItem as SensorOption, opt);
        SettingsStore.Save(_settings);
        AppendLog(LogLevel.Info, $"GPU 传感器已切换为: {opt.DisplayName}");
        SignalIntervalChanged();
    }

    private void OptionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _settings.AutoReconnect = AutoReconnectCheckBox.IsChecked == true;
        _settings.MinimizeToTrayOnClose = MinimizeToTrayOnCloseCheckBox.IsChecked == true;
        _settings.StartMinimized = StartMinimizedCheckBox.IsChecked == true;
        _settings.ShowTempInTray = TrayTempIconCheckBox.IsChecked == true;

        _serialClient.SetAutoReconnect(_settings.AutoReconnect);
        UpdateCloseButtonTooltip();

        // 开机启动子页的静默开关与设置页开关保持同一状态
        _isStartupInitializing = true;
        StartupSilentToTrayCheckBox.IsChecked = _settings.StartMinimized;
        _isStartupInitializing = false;

        SettingsStore.Save(_settings);
        RefreshTray();
    }

    private void StartupConfigButton_Click(object sender, RoutedEventArgs e)
    {
        // 原 StartupConfigDialog 已完整迁移为设置页内的内容子页
        AppendLog(LogLevel.Info, "切换到开机启动配置页面");
        NavigateTo("StartupConfig");
    }

    private void ToggleLogButton_Click(object sender, RoutedEventArgs e)
    {
        // 原底部日志抽屉已改为完整日志页
        NavigateTo("Log");
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
        ToggleLogButton.Content = "日志 (0)";
    }

    // === 开机启动配置（原 StartupConfigDialog） ===

    private async void StartupCreateTaskButton_Click(object sender, RoutedEventArgs e)
    {
        StartupCreateTaskButton.IsEnabled = false;
        StartupDeleteTaskButton.IsEnabled = false;
        SetStartupFeedback("正在请求管理员授权并创建计划任务...", isNeutral: true);

        var (success, message) = await ScheduledTaskHelper.CreateTaskElevatedAsync(_startupExePath);
        if (success)
        {
            // 若原本开了方法二普通自启，自动关闭防止重复
            if (StartupService.IsEnabled())
            {
                StartupService.SetEnabled(false, out _);
                _settings.StartWithWindows = false;
                SettingsStore.Save(_settings);
                message += "，并已自动关闭方法二避免重复";
            }
            SetStartupFeedback(message, isSuccess: true);
            AppendLog(LogLevel.Success, $"开机启动计划任务已配置: {message}");
            await RefreshStartupStatusesAsync();
        }
        else
        {
            SetStartupFeedback(message, isWarning: true);
            AppendLog(LogLevel.Warning, $"创建开机启动计划任务失败: {message}");
        }

        StartupCreateTaskButton.IsEnabled = true;
        StartupDeleteTaskButton.IsEnabled = true;
    }

    private async void StartupDeleteTaskButton_Click(object sender, RoutedEventArgs e)
    {
        StartupCreateTaskButton.IsEnabled = false;
        StartupDeleteTaskButton.IsEnabled = false;
        SetStartupFeedback("正在请求管理员授权并移除计划任务...", isNeutral: true);

        var (success, message) = await ScheduledTaskHelper.DeleteTaskElevatedAsync(_taskInspection.TaskName);
        if (success)
        {
            SetStartupFeedback(message, isSuccess: true);
            AppendLog(LogLevel.Info, message);
            await RefreshStartupStatusesAsync();
        }
        else
        {
            SetStartupFeedback(message, isWarning: true);
            AppendLog(LogLevel.Warning, $"移除开机启动计划任务失败: {message}");
        }

        StartupCreateTaskButton.IsEnabled = true;
        StartupDeleteTaskButton.IsEnabled = true;
    }

    private void CopyStartupCommandButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_startupScript);
            SetStartupFeedback("已复制 PowerShell 命令 ✓（以管理员身份打开 Windows PowerShell 粘贴回车即可执行）", isSuccess: true);
        }
        catch (Exception ex)
        {
            SetStartupFeedback($"复制失败: {ex.Message}，请直接全选上方文本框复制", isWarning: true);
        }
    }

    private void CopyAiPromptButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_startupAiPrompt);
            SetStartupFeedback("已复制 AI 专属复刻 Prompt ✓（换新电脑时直接发给任意 AI 助手即可按本机规则自动配好）", isSuccess: true);
        }
        catch (Exception ex)
        {
            SetStartupFeedback($"复制 AI Prompt 失败: {ex.Message}", isWarning: true);
        }
    }

    private async void StartupNormalAutostartCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isStartupInitializing)
        {
            return;
        }

        bool enable = StartupNormalAutostartCheckBox.IsChecked == true;
        if (StartupService.SetEnabled(enable, out string? error))
        {
            _settings.StartWithWindows = enable;
            SettingsStore.Save(_settings);

            if (enable)
            {
                string tip = _taskInspection.HasActiveTask
                    ? $"已开启方法二普通自启（提示: 方法一计划任务 \\{_taskInspection.TaskName} 也在运行，建议只保留一种）"
                    : (_settings.StartMinimized
                        ? "已开启方法二普通自启，并已配合「启动时静默到托盘」生效 ✓"
                        : "已开启方法二普通自启；建议同时勾选上方「启动时静默到托盘」体验更佳");
                SetStartupFeedback(tip, isSuccess: !_taskInspection.HasActiveTask, isWarning: _taskInspection.HasActiveTask);
            }
            else
            {
                SetStartupFeedback("已关闭方法二普通开机自启", isNeutral: true);
            }

            AppendLog(LogLevel.Info, enable ? "已开启普通开机自启" : "已关闭普通开机自启");
            await RefreshStartupStatusesAsync();
        }
        else
        {
            _isStartupInitializing = true;
            StartupNormalAutostartCheckBox.IsChecked = !enable;
            _isStartupInitializing = false;
            SetStartupFeedback($"修改普通开机自启失败: {error}", isWarning: true);
        }
    }

    private void StartupSilentToTrayCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isStartupInitializing)
        {
            return;
        }

        _settings.StartMinimized = StartupSilentToTrayCheckBox.IsChecked == true;
        SettingsStore.Save(_settings);

        // 与设置页的「启动时静默到托盘」保持同步
        _isInitializing = true;
        StartMinimizedCheckBox.IsChecked = _settings.StartMinimized;
        _isInitializing = false;

        SetStartupFeedback(_settings.StartMinimized
            ? "已开启「启动时静默到托盘」（方法二普通自启与手动双击时均将直接进入托盘）"
            : "已关闭「启动时静默到托盘」（方法二普通自启与手动双击时将展示主窗口）", isNeutral: true);
    }

    private void SetStartupFeedback(string text, bool isSuccess = false, bool isWarning = false, bool isNeutral = false)
    {
        StartupActionFeedbackText.Text = text;
        if (isSuccess)
        {
            StartupActionFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }
        else if (isWarning)
        {
            StartupActionFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        }
        else if (isNeutral)
        {
            StartupActionFeedbackText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        }
        else
        {
            StartupActionFeedbackText.Foreground = (Brush)FindResource("TextMutedBrush");
        }
    }

    // === 辅助样式工具 ===

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private static Brush GetThermalBrush(float temp, bool isGpu)
    {
        if (temp >= 78f)
        {
            return new SolidColorBrush(Color.FromRgb(244, 63, 94)); // Coral Red
        }
        if (temp >= 60f)
        {
            return new SolidColorBrush(Color.FromRgb(245, 158, 11)); // Warm Amber
        }
        return isGpu
            ? new SolidColorBrush(Color.FromRgb(192, 132, 252)) // Soft Violet
            : new SolidColorBrush(Color.FromRgb(56, 189, 248)); // Sky Cyan
    }
}

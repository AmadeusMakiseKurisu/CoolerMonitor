using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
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
    private int? _actualDutyCycle;   // 设备上报的实际输出（只有设备状态/回传会更新）
    private int? _actualRpm;         // 由实际输出换算的转速
    private bool _isPaused;
    private bool _isInitializing = true;
    private bool _isExiting;
    private readonly bool _skipAutoConnect;
    private readonly bool _exitOnClose;
    private double _normalMaxWidth = double.PositiveInfinity;   // 还原时恢复的最大尺寸（工作区减 4）
    private double _normalMaxHeight = double.PositiveInfinity;
    private WindowState _lastNonMinimizedState = WindowState.Normal;  // 从托盘/最小化恢复时回到这个状态
    private bool _maximizeReapplyPending;   // 已排定一次“还原再最大化”的补应用，避免连环触发
    private bool _isStateTransitioning;     // 最大化/还原的过渡期间为 true，期间不做工作区钳制

    private CoolerDeviceState? _deviceState;
    private bool _isEnhanced;
    private bool _probePending;
    private bool _syncingFromState;
    private bool _rebuildingModeButtons;
    private bool _lastSampleHadData;
    private DateTime _dutyLocalEditUntil;
    private DateTime _offDutyLocalEditUntil;

    // v3.3.2 离线高级调控：断开时编辑先存 config.json，重连对账按保存值下发。
    // 这些标记在“保存值还没和设备对过账”时为 true，避免设备状态帧把本地编辑盖掉。
    private bool _offDutySyncPending;
    private bool _periodSyncPending;
    private bool _manualPresetSyncPending;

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

    // 行删除的两步确认（槽位 / 挡位 / 时间表共用同一套交互：无超时，点页面其它位置复位）
    private SlotRowViewModel? _slotDeleteTarget;
    private GearProfile? _gearDeleteTarget;

    // 槽位拖动排序
    private SlotRowViewModel? _dragSlotRow;
    private Point _slotDragStartPoint;
    private Point _slotDragGrabOffset;
    private bool _slotDragActive;
    private List<SlotRowViewModel>? _slotDragOriginalOrder;
    private RowDragAdorner? _slotDragAdorner;
    private AdornerLayer? _slotDragLayer;
    private ListBoxItem? _slotDragRowElement;

    // 挡位拖动排序
    private GearProfile? _dragGear;
    private Point _gearDragStartPoint;
    private Point _gearDragGrabOffset;
    private bool _gearDragActive;
    private List<GearProfile>? _gearDragOriginalOrder;
    private RowDragAdorner? _gearDragAdorner;
    private AdornerLayer? _gearDragLayer;
    private FrameworkElement? _gearDragRowElement;

    // 智能调节与时间表（PC 端计算，profiles.json v4 持久化：全局策略 + 按基础学习/覆盖 + 时段三态）
    private readonly SmartControlEngine _smartEngine = new();
    private readonly SmartControlEngine _previewEngine = SmartControlEngine.CreatePreview();   // 离线/暂停干跑（计划 1.3）
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _slotsSyncTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _librarySaveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private bool _libraryPersistDeferred;   // 拖动期间被推迟的轻量保存
    private string? _pendingSlotsSyncReason;
    private string? _lastAutoSlotsCommand;
    private int? _pendingModeAfterSlotsSync;
    private bool _smartUiLoading = true;
    private bool _scheduleUiLoading = true;
    private int? _lastSmartSentDuty;
    private SmartDecision? _lastSmartDecision;
    private bool _baseDutyDragging;      // 基准风速条拖动中：采样循环跳过智能计算，设备保持当前风速
    private bool? _smartVisualOverride;  // 点 AUTO 后先按“即将生效”显示；设备回显匹配或超时后清掉
    private DateTime _smartVisualOverrideUntil = DateTime.MinValue;

    // 时间表接管的运行态（只在内存里）：设备自己不记时段，重连后由电脑按开关和时间表重新下发
    private ScheduleOccurrence? _scheduleOccurrence;                  // 当前接管的时段；null 表示没在接管
    private string? _appliedScheduleKey;                              // 已下发时段的键，时间表页的“生效中”用它判断
    private ScheduleEntry? _pendingScheduleEntry;                     // 设备未就绪时记下的待接管时段
    private bool _pendingScheduleSendFailed;                          // 待接管是“已连接但 #SCHED 下发失败”造成的
    private bool _scheduleApplying;
    private bool _scheduleChainActive;                                // 连续接管：从第一个时段开始到最后一个结束
    private DateTime _scheduleExitInFlightUntil = DateTime.MinValue;  // 电脑已发退出命令、等设备回显的窗口
    private readonly HashSet<string> _scheduleYieldKeys = [];         // 本窗口已让出的时段（时段 Id + 窗口开始时间）
    private ScheduleEntry? _scheduleDeleteTarget;                     // 时间表行“两步删除”已确认的那一条
    private string _schedulePlanSignature = string.Empty;             // 当前显示的计划数据签名（计划 + 目标名称）
    private bool _deviceSessionReconciled = true;                     // 连上后收到首帧 #STATE 时对账
    private int _controlCommandsInFlight;                             // 在途的电脑控制命令条数
    private DateTime _lastControlCommandAt = DateTime.MinValue;       // 最近一条控制命令发出的时间
    private string? _lastControlCommand;                              // 最近一条控制命令
    private DeviceFrameMark? _previousDeviceFrame;                    // 上一帧的基础/接管/校准字段，用来识别设备端操作
    private string _scheduleTargetsSignature = string.Empty;
    private GearResync? _pendingGearResync;                         // 挡位列表变动后欠设备的一次 #BASE（E8），接管中或没连上时先记着
    private int _gearResyncAttempts;                                // 这一次补发已经试了几次
    private bool _gearResyncInFlight;                               // 正在发，避免每帧状态到来时重复发

    // 时间表拖动排序（列表从上到下 = 优先级从高到低；松手才刷新计划/点/冲突）
    private ScheduleEntry? _dragSchedule;
    private Point _scheduleDragStartPoint;
    private Point _scheduleDragGrabOffset;
    private bool _scheduleDragActive;
    private List<ScheduleEntry>? _scheduleDragOriginalOrder;
    private RowDragAdorner? _scheduleDragAdorner;
    private AdornerLayer? _scheduleDragLayer;
    private FrameworkElement? _scheduleDragRowElement;
    private int _deviceSmartOffFrames;                              // 设备连续上报 smart=0 的帧数：电脑超时离线被设备结束智能后补发 #SMART 1 用
    private bool _deviceSmartResendTried;                           // 这一轮已经补发过一次 #SMART 1，不再反复补发
    private bool _deviceSmartResendWarned;                          // 补发后设备仍报 smart=0 的警告只记一条
    private bool _deviceSmartResendBusy;                            // 正在补发，状态帧密集到来时不重复发也不急着告警

    // v4 设备键请求（kact/kseq）：序号去重；首帧/重连帧不处理。设备只发请求，PC 处理成功后再下发命令。
    private int _lastDeviceRequestSeq;
    private bool _deviceRequestHandling;
    private DeviceRequest? _queuedDeviceRequest;

    // 电脑最后一条成功下发的“基础”指令（#MODE/#BASE）。重连时按它覆盖设备的离线改动（20.2）；
    // 设备风速长按 0/100 后清空，重连不再把用户刚设的手动基础拉回旧槽位/挡位。
    private ComputerBase? _computerBase;

    // v4 时间表临时 ssmart：只存当前 occurrence 的覆盖，不写 profiles.json；进入/退出/切段/重启清空。
    private string? _scheduleSmartOverrideKey;                      // 覆盖绑定的 occurrence Key
    private bool? _scheduleSmartOverride;                           // null = 没有临时覆盖

    // v4 OLED：PC 状态持久化到 config.json；下发光标期间不把回显当成设备长按。
    private bool _oledUiLoading;
    private DateTime _oledCommandEchoUntil = DateTime.MinValue;
    private bool _oledToggleBusy;
    private string? _lastScheduleDisplaySignature;                 // 上次下发的 #SSTATE 内容，避免每帧重发
    private DateTime _scheduleDisplayRetryAfter = DateTime.MinValue; // #SSTATE 失败后的退避，避免逐帧重试被 NAK
    private string? _smartOverrideBasesSignature;                  // 基础覆盖下拉框的槽位/挡位签名
    private bool _smartOverrideUiLoading = true;                   // 装载基础覆盖控件时不回写配置
    private string? _selectedSmartOverrideKey;                     // 当前正在编辑的基础身份键

    // 通知与监控页的两条风速
    private readonly NotificationCenter _notifications = new();
    private const double SmartSpeedRowHeight = 24;                  // 智能风速行展开后的高度
    private const double ModeRowDimOpacity = 0.55;                  // 模式行离线/暂停时的变暗程度（计划 1.6）
    private bool _smartSpeedRowShown;                               // 智能风速行当前是否展开

    // 内置使用说明抽屉：打开时按当前页面滚到指南里对应的章节
    private string _currentPage = "Monitor";                         // ShowPage 最后收到的页面名

    // v3.3.3 风速条冻结（计划 1.5）：live 时每帧写快照，中途断开/暂停后一律显示这份最后的数值
    private bool _speedFlowSnapshotValid;      // 是否已经有可冻结的实时快照
    private int? _presetTargetDuty;            // 预设条的基础目标（计划 1.3）；null = 还没有过目标
    private int _speedFlowActualDuty;          // 最后一帧在线的实际风速
    private int? _speedFlowActualRpm;          // 最后一帧在线的转速

    // 智能条的目标值（计划 1.3）：在线由 ApplySmartControlAsync 写本拍 decision.Duty；
    // 离线/暂停由独立的预览引擎干跑，只取 Duty，不改变在线 ramp、不写学习偏移、不发 #DUTY。
    private int? _smartTargetDuty;
    private bool _smartPreviewActive;          // 正在离线/暂停干跑
    private bool _smartPreviewSeeded;          // 预览引擎已按 _smartTargetDuty 续算过

    // 预设滑杆的“用户自己动过”标记：_manualPresetSyncPending 在启动时也会被置上（待对账），
    // 不能拿它当编辑中的依据，否则从未连接时会显示“预设 0%”而不是“预设 --”（评审 finding 1）。
    private bool _presetDutyUserEdit;

    // v3.3.5：断开时冻结最后一次在线的基础段标签。断开/暂停后的模式行要“保留连接时的状态”，
    // 没有电脑基础记录（基础是设备按键改的、PC 从没下发过）时用它点亮，避免整段熄灭。
    private string? _offlineBaseTag;

    // v3.3.5（计划 1.3）：最后一帧在线的基础，只在内存里。断开/暂停且电脑记忆 _computerBase 为空
    // （普通会话 PC 没下发过任何基础命令）时，用它继续按离线算式算预设/智能目标，与在线同规则。
    private PresetBaseRef? _lastLiveBaseRef;

    /// <summary>
    /// 电脑最后一条成功下发的基础（槽位/挡位/手动基准）。重连对账时用它覆盖设备的离线改动；
    /// 设备的 #STATE 只用来判断“是否已经是这个基础”，不反向采纳设备离线时的修改。
    /// Manual + GearNumber=0 + Duty=-1 表示只切到手动（#MODE M），风速保持设备当前值，重连不写死风速。
    /// </summary>
    private readonly record struct ComputerBase(bool Manual, int SlotNumber, int GearNumber, int Duty)
    {
        public static ComputerBase ForSlot(int slotNumber) => new(false, slotNumber, 0, 0);

        public static ComputerBase ForGear(int gearNumber, int duty) => new(true, 0, gearNumber, duty);

        public static ComputerBase ForManual(int duty) => new(true, 0, 0, duty);

        /// <summary>只切到手动、不改风速（#MODE M）：设备保持进入时的当前输出。</summary>
        public static ComputerBase ForManualMode() => new(true, 0, 0, -1);

        /// <summary>把持久化的命令文本解析回记录；空/非法返回 null（不恢复）。</summary>
        public static ComputerBase? Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string[] parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                return null;
            }

            string mode = parts[0].ToUpperInvariant();
            if (mode == "#MODE")
            {
                if (string.Equals(parts[1], "M", StringComparison.OrdinalIgnoreCase))
                {
                    return ForManualMode();
                }

                return int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot) && slot >= 1
                    ? ForSlot(slot)
                    : null;
            }

            if (mode != "#BASE" ||
                parts.Length < 3 ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ||
                number < 0 ||
                !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int duty) ||
                duty is < 0 or > 100)
            {
                return null;
            }

            return number > 0 ? ForGear(number, duty) : ForManual(duty);
        }

        public string Command => Manual
            ? (GearNumber > 0
                ? $"#BASE {GearNumber.ToString(CultureInfo.InvariantCulture)} {Duty.ToString(CultureInfo.InvariantCulture)}"
                : Duty < 0
                    ? "#MODE M"
                    : $"#BASE 0 {Duty.ToString(CultureInfo.InvariantCulture)}")
            : "#MODE " + SlotNumber.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// 设备此刻是否已经是这条基础。挡位只比序号：挡位占空比由挡位表/ GearResync 负责，
        /// 这里再比 duty 会和序号修正互相覆盖；手动（gear=0）要比风速，离线改风速也要恢复电脑端值；
        /// Duty=-1 的“只切手动”不比风速，任何手动风速都算匹配。
        /// </summary>
        public bool Matches(CoolerDeviceState state) => Manual
            ? state.IsManual &&
              state.GearNumber == GearNumber &&
              (GearNumber > 0 || Duty < 0 || state.ManualDuty == Duty)
            : !state.IsManual && state.SlotNumber == SlotNumber;
    }

    /// <summary>
    /// 两条风速条解析“基础目标”时的统一输入（计划 1.3）：设备帧与电脑记忆都折叠成这一种形状。
    /// Duty 对 Manual/Gear 是固定风速；-1 表示“只切了手动、风速未知”（#MODE M，视为无值）。
    /// </summary>
    private readonly record struct PresetBaseRef(bool Manual, int SlotNumber, int GearNumber, int Duty)
    {
        public static PresetBaseRef FromState(CoolerDeviceState state) => state.IsManual
            ? new PresetBaseRef(true, 0, state.GearNumber, state.ManualDuty)
            : new PresetBaseRef(false, state.SlotNumber, 0, 0);

        public static PresetBaseRef FromComputerBase(ComputerBase value) =>
            new PresetBaseRef(value.Manual, value.SlotNumber, value.GearNumber, value.Duty);
    }

    /// <summary>
    /// 记下电脑端最后下发的基础并持久化到 config.json（重启后第一次连接也能按 20.2 恢复）；
    /// 传 null 表示清除（设备端风速长按 0/100 后不再由电脑端基础覆盖）。
    /// 自定义 MANUAL 基础同时更新预设风速（v3.3.2），让“预设 = 电脑端手动基准”，重连对账用同一个值。
    /// </summary>
    private void SetComputerBase(ComputerBase? value)
    {
        _computerBase = value;
        if (value is { Manual: true, GearNumber: 0, Duty: >= 0 } manualBase)
        {
            _settings.ManualPresetDutyPercent = manualBase.Duty;
        }

        string text = value?.Command ?? string.Empty;
        if (string.Equals(_settings.LastComputerBaseCommand, text, StringComparison.Ordinal))
        {
            return;
        }

        _settings.LastComputerBaseCommand = text;
        SettingsStore.Save(_settings);
    }

    /// <summary>
    /// 重连对账：把电脑最后下发的基础补回去（设备离线时按键改过基础也不采纳）。
    /// 挡位序号还在和设备核对时不抢（避免和 GearResync 互相覆盖）；
    /// 挡位基础重发时用挡位表里的当前占空比，不用记录的旧值。
    /// </summary>
    private async Task ReconcileComputerBaseAsync(CoolerDeviceState state)
    {
        if (_computerBase is not { } baseCommand ||
            _pendingGearResync is not null ||
            _noiseCalibrationRunning)
        {
            return;
        }

        // 挡位序号不一致：交给 GearResync 修正，别在这里抢着发
        if (baseCommand.Manual && baseCommand.GearNumber > 0 &&
            state.IsManual && state.GearNumber > 0 &&
            state.GearNumber != baseCommand.GearNumber)
        {
            return;
        }

        // 持久化的命令可能来自更早的槽位/挡位表：目标已不存在就丢弃，不能重连时发无效命令。
        // 先校验再比对，避免设备还停在旧表时“恰好匹配”而把无效记录留着。
        if (!baseCommand.Manual &&
            (baseCommand.SlotNumber < 1 || baseCommand.SlotNumber > _library.Slots.Count))
        {
            SetComputerBase(null);
            AppendLog(
                LogLevel.Warning,
                $"连接对账：已保存的电脑端基础（{baseCommand.Command}）超出当前 SLOT 表，已丢弃");
            return;
        }

        if (baseCommand.Manual && baseCommand.GearNumber > 0 &&
            _library.Gears.All(g => g.No != baseCommand.GearNumber))
        {
            SetComputerBase(null);
            AppendLog(
                LogLevel.Warning,
                $"连接对账：已保存的电脑端基础（{baseCommand.Command}）对应的 GEAR 已不存在，已丢弃");
            return;
        }

        if (baseCommand.Matches(state))
        {
            return;
        }

        string command = baseCommand.Manual && baseCommand.GearNumber > 0 &&
                         _library.Gears.FirstOrDefault(g => g.No == baseCommand.GearNumber) is { } gear
            ? $"#BASE {gear.No.ToString(CultureInfo.InvariantCulture)} {gear.DutyPercent.ToString(CultureInfo.InvariantCulture)}"
            : baseCommand.Command;
        bool ok = await SendControlCommandAsync(command);
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok
                ? $"连接对账：设备离线时基础被改动，已恢复电脑端基础（{command}）"
                : $"连接对账：恢复电脑端基础失败（{command}）");
    }

    /// <summary>识别设备端操作要比较的字段：基础（模式、手动风速、挡位）、时间表接管和校准。</summary>
    private readonly record struct DeviceFrameMark(
        bool IsManual,
        int SlotNumber,
        int ManualDuty,
        int GearNumber,
        bool SchedOn,
        int Calibration,
        bool DisplayOn)
    {
        public static DeviceFrameMark Of(CoolerDeviceState state) =>
            new(
                state.IsManual,
                state.SlotNumber,
                state.ManualDuty,
                state.GearNumber,
                state.SchedOn,
                state.Calibration,
                state.DisplayOn);
    }

    /// <summary>
    /// 挡位列表变动后设备该怎么改记它记住的挡位序号（E8）：OldGearNo 是设备此刻上报的序号，NewGearNo 是改记后的序号
    /// （0 表示改成自定义手动），Duty 是当时的基准风速；AfterGearNo 大于 0 表示前一条补发已经生效时设备也可能停在那个序号上。
    /// </summary>
    private readonly record struct GearResync(int OldGearNo, int NewGearNo, int Duty, int AfterGearNo = 0);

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
    private bool _noiseTakeoverActive;      // #CAL 已被设备确认，结束时才需要发 #CAL 0
    private bool _noiseDirectBefore;        // 校准前设备处于智能或时间表直控
    private int _noiseOutputBefore;         // 校准前的实际输出

    private static readonly int[] NoiseStepDuties = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];

    // 设备端操作的识别与通知
    /// <summary>「当前没有生效中的时段」在两处提示，用同一个语义键；浮窗已不合并，键只表达同一类提示。</summary>
    private const string NoPeriodNoticeKey = "no-period";
    private const string ReconcileSource = "连接对账";
    /// <summary>退出命令发出后给设备回显留的窗口：超过它仍未收到 sched=0 就不再算在途。</summary>
    private static readonly TimeSpan ScheduleExitEchoWindow = TimeSpan.FromSeconds(3);
    /// <summary>电脑刚发过会改基础、接管或校准的指令：这段时间里设备的状态变化不算设备端操作。</summary>
    private static readonly TimeSpan ControlCommandEchoWindow = TimeSpan.FromMilliseconds(1500);
    /// <summary>固件把电脑静默满 20 秒算作离线（OFFLINE_MS = 20000）：这时它会自己清掉时间表接管。</summary>
    private static readonly TimeSpan DeviceOfflineAfter = TimeSpan.FromSeconds(20);
    /// <summary>设备连续上报 smart=0 达到这个帧数才补发 #SMART 1：单帧可能是离线结束瞬间的回显，两帧才算稳定。</summary>
    private const int DeviceSmartResendFrames = 2;

    /// <summary>
    /// 时间表总开关（绑定用）：关闭时行里的启用开关置灰但保留勾选。
    /// 值同 <see cref="CurveLibrary.ScheduleMasterEnabled"/>，持久化在 profiles.json。
    /// </summary>
    public static readonly DependencyProperty ScheduleMasterEnabledProperty =
        DependencyProperty.Register(
            nameof(ScheduleMasterEnabled),
            typeof(bool),
            typeof(MainWindow),
            new PropertyMetadata(true));

    public bool ScheduleMasterEnabled
    {
        get => (bool)GetValue(ScheduleMasterEnabledProperty);
        set => SetValue(ScheduleMasterEnabledProperty, value);
    }

    /// <summary>“最终执行计划”卡片的显示行（按星期组合分组的最终区间）。</summary>
    public ObservableCollection<string> SchedulePlanRows { get; } = [];

    // 模式行
    /// <summary>每段文字的最大宽度，超过省略，全名放在悬停提示里。</summary>
    private const double ModeSegmentTextMaxWidth = 110;
    private const string ModeTagSlot = "slot:";
    private const string ModeTagGear = "gear:";
    private const string ModeTagManual = "manual";
    private const string ModeTagAuto = "auto";
    private const string ModeTagSched = "sched";
    /// <summary>模式行配色用的画刷键：接管中在面板资源里换成同序号的橘色系画刷。</summary>
    private static readonly string[] ModeRowBrushKeys =
    [
        "SegmentIdleBrush", "SegmentIdleBorderBrush", "SegmentIdleTextBrush", "SegmentHoverBrush", "SegmentOnBrush", "SegmentOnTextBrush"
    ];
    private static readonly string[] ModeRowTakeoverBrushKeys =
    [
        "SegmentTakeoverIdleBrush", "SegmentTakeoverBorderBrush", "SegmentTakeoverIdleTextBrush",
        "SegmentTakeoverHoverBrush", "SegmentTakeoverOnBrush", "SegmentTakeoverOnTextBrush"
    ];

    /// <summary>
    /// 槽位/挡位页“应用”按钮是否可用：连接、握手成功、非校准、非时间表接管时可用。
    /// 用依赖属性让 DataTemplate 里的按钮自动跟随 UpdateControlAvailability。
    /// </summary>
    public static readonly DependencyProperty BaseApplyEnabledProperty = DependencyProperty.Register(
        nameof(BaseApplyEnabled),
        typeof(bool),
        typeof(MainWindow),
        new PropertyMetadata(false));

    public bool BaseApplyEnabled
    {
        get => (bool)GetValue(BaseApplyEnabledProperty);
        set => SetValue(BaseApplyEnabledProperty, value);
    }

    public string AppVersionText => AppInfo.DisplayVersion;

    public string AppTitleWithVersion => $"压风式散热器助手 {AppVersionText}";

    public string ScheduleSubtitleText =>
        $"按星期与时段接管设备基础，目标可以是自动 SLOT 或 MANUAL GEAR；每个时段只选智能三态（继承全局/强制开/强制关），不再复制完整策略；支持跨午夜，设备离线时只记录待应用；最多 {ScheduleEntry.MaxEntries} 条。";

    public string ScheduleAddToolTip => $"最多 {ScheduleEntry.MaxEntries} 条时段";

    public ObservableCollection<CurveProfile> Profiles => _library.Profiles;

    public ObservableCollection<GearProfile> Gears => _library.Gears;

    public ObservableCollection<SlotRowViewModel> CurveSlots { get; } = [];

    public SmartControlSettings Smart => _library.Smart;

    public ObservableCollection<ScheduleEntry> Schedules => _library.Schedules;

    public ObservableCollection<ScheduleTargetOption> ScheduleTargets { get; } = [];

    /// <summary>时间表行“智能”三态下拉框的固定选项（继承 / 强制开 / 强制关）。</summary>
    public IReadOnlyList<ScheduleSmartOption> ScheduleSmartModes => ScheduleSmartInfo.Options;

    /// <summary>智能页“基础覆盖”下拉框的选项（所有槽位 + 所有挡位 + 手动）。</summary>
    public ObservableCollection<SmartBaseOption> SmartOverrideBases { get; } = [];

    public MainWindow(AppSettings settings, bool startHidden, bool skipAutoConnect = false, string initialPage = "Monitor", bool exitOnClose = false)
    {
        _settings = settings;
        _skipAutoConnect = skipAutoConnect;
        _exitOnClose = exitOnClose;
        _library = CurveLibraryStore.Load();
        _noiseProfile = NoiseCalibrationStore.Load();

        // 时间表让出键随 config.json 持久化：启动时载入，保证同一窗口重启后仍不接管
        foreach (string key in _settings.ScheduleYieldKeys)
        {
            _scheduleYieldKeys.Add(key);
        }

        ScheduleMasterEnabled = _library.ScheduleMasterEnabled;

        // 重启后第一次连接也按电脑端最后下发的基础恢复（20.2）；空/非法命令不恢复
        _computerBase = ComputerBase.Parse(_settings.LastComputerBaseCommand);

        // 保存过的高级调控值在首帧对账前优先显示；pending 在 ReconcileAdvancedControlsAsync 里清掉
        _offDutySyncPending = _settings.OffDutyPercent.HasValue;
        _periodSyncPending = _settings.SmartPeriodSeconds.HasValue;
        _manualPresetSyncPending = _settings.ManualPresetDutyPercent.HasValue;

        InitializeComponent();
        DataContext = this;
        Loaded += MainWindow_Loaded;

        // 通知：铃铛红点跟随未读状态；面板直接绑定本次运行的通知列表
        _notifications.UnreadChanged += (_, _) => NotificationBell.HasUnread = _notifications.HasUnread;
        NotificationFlyout.ItemsSource = _notifications.Items;

        // 使用说明抽屉：收起后把键盘焦点还给打开前的控件（没有可还的就回到问号按钮）
        HelpDrawer.Closed += (_, _) => RestoreFocusAfterHelp();
        StateChanged += (_, _) =>
        {
            UpdateWindowStateUi();
            OnMainWindowVisibilityChanged();
        };
        IsVisibleChanged += (_, _) => OnMainWindowVisibilityChanged();
        Activated += (_, _) => StopAttentionFlash();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        PreviewMouseDown += MainWindow_PreviewMouseDown;
        _library.Smart.PropertyChanged += (_, _) => UpdateSmartUi();

        _curveDeleteTimer.Tick += (_, _) => DisarmCurveDelete();
        _librarySaveTimer.Tick += (_, _) =>
        {
            _librarySaveTimer.Stop();
            SaveLibraryLight();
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
        if (!string.IsNullOrWhiteSpace(CurveLibraryStore.LastLoadReport))
        {
            AppendLog(
                CurveLibraryStore.LastLoadFailed ? LogLevel.Warning : LogLevel.Info,
                CurveLibraryStore.LastLoadReport);
        }
        if (startHidden)
        {
            AppendLog(LogLevel.Info, "已以静默模式在系统托盘运行");
        }

        _ = InitializeBackgroundAsync();

        // 静默启动（--minimized / 开机自启）时窗口不会触发 Loaded；
        // 时间表必须在这里启动，否则这类用户的时间表永远不会执行。
        // 总开关关闭时只停评估，界面仍可在时间表页预览计划。
        if (_library.ScheduleMasterEnabled)
        {
            _scheduleTimer.Start();
        }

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

        _currentPage = page;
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
            // 进入智能页：全局卡重新装载为全局策略；当前基础的学习偏移另行按基础查表显示
            LoadSmartControls();
            UpdateSmartUi();
        }

        if (page == "Schedule")
        {
            RebuildScheduleTargets();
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

        _serialClient.FirmwareRejected += () =>
        {
            Dispatcher.InvokeAsync(() => OnFirmwareRejected());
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
        UpdateThemeIcon();
        _noiseSettleSeconds = Math.Clamp(_settings.NoiseSettleSeconds, 3, 20);
        _noiseSampleSeconds = Math.Clamp(_settings.NoiseSampleSeconds, 2, 10);

        SelectComboByTag(DataSourceComboBox, _settings.DataSource.ToString());
        SelectComboByTag(IntervalComboBox, _settings.RefreshIntervalSeconds.ToString());

        AutoConnectCheckBox.IsChecked = _settings.AutoConnectOnStart;
        AutoReconnectCheckBox.IsChecked = _settings.AutoReconnect;
        MinimizeToTrayOnCloseCheckBox.IsChecked = _settings.MinimizeToTrayOnClose;
        StartMinimizedCheckBox.IsChecked = _settings.StartMinimized;
        TrayTempIconCheckBox.IsChecked = _settings.ShowTempInTray;
        SmartSpeedAnimationCheckBox.IsChecked = _settings.SmartSpeedAnimation;
        // 预设风速条的流动渐变和智能风速条动效共用这一个全局开关
        FlowingGradientAnimation.IsEnabled = _settings.SmartSpeedAnimation;
        UpdateCloseButtonTooltip();
        UpdateOledUi();
        // 未连接时也要显示持久化的 PWM 频率（默认 25.0），不能一直停在 XAML 的初值
        if (FrequencyTextBox is not null)
        {
            FrequencyTextBox.Text = FormatFrequencyKilohertz(_settings.PwmFrequencyKilohertz * 1000);
        }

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
                AppendLog(LogLevel.Warning, "没有找到可连接的散热器串口，已跳过自动连接：请确认散热器已配对、已上电，再手动选择端口点击连接");
                UpdateConnectionUi(ConnectionState.Disconnected, "未找到目标散热器端口，请手动选择后点击连接");
            }
        }
        else
        {
            // 没连的原因要留痕：开关关闭时顶部连接说明和日志都写明，不能只留一句“已就绪”让人猜（v3.3.11）
            bool disabledBySetting = !_skipAutoConnect;
            AppendLog(LogLevel.Info, disabledBySetting
                ? "自动连接已在设置里关闭（启动时自动连接散热器）：需要连接时点击「连接」"
                : "本次启动按命令行参数或开机启动配置模式跳过自动连接：需要连接时点击「连接」");
            UpdateConnectionUi(ConnectionState.Disconnected, disabledBySetting
                ? "自动连接已关闭，点击「连接」开始同步温度"
                : "已就绪，点击「连接」开始同步温度");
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
        _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());

        await Dispatcher.InvokeAsync(() =>
        {
            SyncSensorCombosIfChanged(allSensors);
            UpdateTemperatureUi(reading, sent);
            RefreshTray();
        });
    }

    /// <summary>
    /// 电脑端只在“已连接、未暂停、最近一次采样有有效温度”时发送心跳，
    /// 用于避免 20 秒推送间隔时设备误判离线，同时保留 AIDA64 失效后的降速保护。
    /// 例外是校准：设备 20 秒收不到任何联系就会清掉 cal 并回到基础，所以校准期间无条件保持心跳。
    /// </summary>
    private bool ShouldSendHeartbeat()
    {
        if (_serialClient.State != ConnectionState.Connected)
        {
            return false;
        }

        if (_noiseCalibrationRunning || _deviceState is { Calibration: > 0 })
        {
            return true;
        }

        return !_isPaused && _lastSampleHadData;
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

        // 计划 1.3：温度采样是两条风速条目标值的唯一驱动（离线/暂停也在采样），
        // 放在 UpdateSpeedBars（经 UpdateSmartUi）之前，并保证 5Hz 的 #STATE/#RPM 不重复步进智能干跑。
        UpdateSmartTargetPreview();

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
                // 新连接：清掉断开时冻结的基础段标签，避免“断开→重连→暂停”时旧标签压过仍在推送的设备帧
                _offlineBaseTag = null;
                // 新连接：设备重连后会清掉智能、时间表接管和校准，收到首帧 #STATE 时按开关和时间表对账
                _deviceSessionReconciled = false;
                _baseDutyDragging = false;
                ClearSmartOverride();
                // 新会话还没有任何一帧：不能让托盘沿用上次会话的占空比画百分比（计划 1.7 的
                // “握手未出首帧 → 默认图标 + 绿点”）。风速条本身仍显示冻结快照，首帧到齐后转实时。
                _actualDutyCycle = null;
                _actualRpm = null;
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
                // v3.3.5：冻结最后一次在线的基础段标签，断开后模式行保留连接时的状态（变暗）。
                // 只在还有设备帧时写：启动/反复 UpdateConnectionUi(Disconnected) 不覆盖上一次的有效冻结值。
                if (_deviceState is { } frozenState)
                {
                    _offlineBaseTag = GetBaseTag(frozenState);
                }

                _deviceState = null;
                _previousDeviceFrame = null;
                _isEnhanced = false;
                _probePending = false;
                _lastAutoSlotsCommand = null;
                _pendingModeAfterSlotsSync = null;
                _slotsSyncTimer.Stop();
                // 断开后不硬回 “--”/0：有实时快照就保留最后一帧（计划 1.5），冻结与降饱和由 UpdateSpeedBars 处理。
                // 从未连接时才回显保存的关闭占空比/周期/频率；预设风速仍留在配置里，重连对账下发。
                if (!_speedFlowSnapshotValid)
                {
                    ApplySavedAdvancedControlValues();
                }

                _lastSmartSentDuty = null;
                _lastSmartDecision = null;
                // 跨会话不保留智能目标（评审 finding 5）：重连后首个采样前应显示实际值，而不是旧目标
                _smartTargetDuty = null;
                StopSmartPreview();
                _baseDutyDragging = false;
                _smartEngine.Reset();
                ResetDeviceSmartResend();
                ClearSmartOverride();
                // 断开后保留接管记忆（计划 1.3）：_scheduleOccurrence / _appliedScheduleKey /
                // _pendingScheduleEntry / _scheduleChainActive / 让出键都留着，模式行整体变暗显示当前接管；
                // 只复位链路上的瞬时状态，重连由 ReconcileAfterReconnectAsync 按窗口重算。
                SuspendScheduleTakeoverState();
                _lastScheduleDisplaySignature = null;
                _scheduleDisplayRetryAfter = DateTime.MinValue;
                _lastDeviceRequestSeq = 0;
                _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());
                // 断开后按离线规则重画模式行：保留的接管记忆仍点亮 SCHED 与目标，AUTO 改按电脑记忆/该时段
                // 有效智能显示；整行变暗由 UpdateControlAvailability 的 canSendBase 负责。
                UpdateModeButtonsFromState();
                break;
        }

        UpdateControlAvailability();
        UpdateHeaderStatus();
        UpdateRowActivityIndicators();
        UpdateSyncBadge();
        UpdateSyncBanner();
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
        UpdateSmartUi();
        UpdateScheduleUi();
    }

    /// <summary>
    /// 顶栏状态点（v3.3.2）：暂停推送时变次色并写“已暂停 · 仅本地监测”，恢复后自动复原成绿色“已连接 · 端口”。
    /// 非连接态的表头由 <see cref="UpdateConnectionUi"/> 自己写，这里只在已连接时覆盖。
    /// </summary>
    private void UpdateHeaderStatus()
    {
        if (_serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        if (_isPaused)
        {
            HeaderStatusText.Text = "已暂停 · 仅本地监测";
            HeaderStatusDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            HeaderStatusBadge.Background = new SolidColorBrush(Color.FromArgb(26, 100, 116, 139));
            HeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(64, 100, 116, 139));
            return;
        }

        HeaderStatusText.Text = $"已连接 · {_serialClient.ActivePortName}";
        HeaderStatusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
        HeaderStatusBadge.Background = new SolidColorBrush(Color.FromArgb(30, 16, 185, 129));
        HeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 16, 185, 129));
    }

    /// <summary>固件握手被拒（版本不在 v3–v4）：连接保留，徽标常驻显示“固件过旧”，并提示一次升级固件。</summary>
    private void OnFirmwareRejected()
    {
        UpdateControlAvailability();
        UpdateOledUi();
        UpdateSyncBadge();
        UpdateCurveRow();
        UpdateScheduleUi();
        ShowNotice("固件协议版本不受支持（需要 v3 或 v4），请升级固件", ToastTone.Warning, "firmware-old", source: "系统");
    }

    private void SetEnhancedProtocol(bool enhanced)
    {
        _isEnhanced = enhanced;
        _probePending = false;
        if (!enhanced)
        {
            _deviceState = null;
            _previousDeviceFrame = null;
            ClearSmartOverride();
        }

        UpdateControlAvailability();
        UpdateSyncBadge();
        UpdateSyncBanner();
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
        UpdateSmartUi();
        UpdateScheduleUi();
    }

    private void UpdateDeviceState(CoolerDeviceState state)
    {
        // 重连后的首帧不与断开前的旧帧比较：设备重连时会清掉智能和时间表接管，
        // 那是设备自己的复位，不是设备端操作
        bool firstFrameOfSession = !_deviceSessionReconciled;
        DeviceFrameMark? previous = firstFrameOfSession ? null : _previousDeviceFrame;

        _deviceState = state;

        // AUTO 点击后的乐观显示：设备回显匹配就交还给设备状态；对账首帧和暂停时一律以设备为准
        if (_isPaused || firstFrameOfSession)
        {
            ClearSmartOverride();
        }
        else if (_smartVisualOverride is { } desired)
        {
            if (IsSmartActive(state) == desired)
            {
                ClearSmartOverride();
            }
            else if (DateTime.Now >= _smartVisualOverrideUntil)
            {
                ClearSmartOverride();
                AppendLog(LogLevel.Warning, "智能开关没有按预期生效，界面已按设备状态显示");
            }
        }

        _previousDeviceFrame = DeviceFrameMark.Of(state);
        _isEnhanced = true;
        _probePending = false;
        _actualDutyCycle = state.Duty;
        _actualRpm = FanSpec.EstimateRpm(state.Duty);

        _syncingFromState = true;
        try
        {
            // 暂停推送期间设备仍每 200ms 发 #STATE：两条风速条的数值只在实时状态下更新，
            // 否则冻结会被 5Hz 的帧冲掉（计划 1.5，坑 #5）
            if (IsSpeedFlowLive)
            {
                // 计划 1.3：记下最后一帧在线基础，断开/暂停且电脑记忆为空时离线照样能算目标
                _lastLiveBaseRef = PresetBaseRef.FromState(state);

                // 本地改过、还没和设备对过账的值（v3.3.2 离线高级调控）：不要被设备旧值盖掉
                if (!_manualPresetSyncPending &&
                    !_baseDutyDragging &&
                    DateTime.Now >= _dutyLocalEditUntil &&
                    !_dutyDebounceTimer.IsEnabled)
                {
                    SetBaseDutySliderValue(ResolvePresetDutyForSlider());
                }

                DutyValueText.Text = $"实际 {state.Duty}%";
                SetRpmDisplays(state.Duty, _actualRpm);
            }

            if (!_offDutySyncPending &&
                DateTime.Now >= _offDutyLocalEditUntil &&
                !_offDutyDebounceTimer.IsEnabled)
            {
                OffDutySlider.Value = state.OffDuty;
                OffDutyValueText.Text = $"{state.OffDuty}%";
            }

            if (!_periodSyncPending && !PeriodTextBox.IsKeyboardFocusWithin)
            {
                PeriodTextBox.Text = state.PeriodSeconds.ToString(CultureInfo.InvariantCulture);
            }

            if (!FrequencyTextBox.IsKeyboardFocusWithin)
            {
                FrequencyTextBox.Text = FormatFrequencyKilohertz(state.FrequencyHz);
            }
        }
        finally
        {
            _syncingFromState = false;
        }

        if (firstFrameOfSession)
        {
            // E7：握手后首帧 #STATE —— 按电脑这边的开关和时间表重新下发。
            // 首帧/重连帧里携带的旧设备请求不执行，只记序号让后续重发帧也去重。
            if (state.Request is { } initialRequest)
            {
                _lastDeviceRequestSeq = initialRequest.Sequence;
            }

            _deviceSessionReconciled = true;
            ResetDeviceSmartResend();
            _ = ReconcileAfterReconnectAsync(state);
        }
        else
        {
            // v4 设备请求优先处理：设备只发请求，PC 处理成功后再下发命令；首帧/重连帧在上面分支直接忽略
            if (state.Request is { } request)
            {
                _ = HandleDeviceRequestAsync(request, state);
            }

            HandleDeviceSideChanges(previous, state);
            _ = ResendSmartAfterDeviceOfflineAsync(state);
        }

        _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());

        // 挡位重新编号后欠设备的 #BASE（E8）：等到不在接管、不在校准时再发
        if (_pendingGearResync is not null && !IsScheduleTakeoverActive && !_noiseCalibrationRunning)
        {
            _ = FlushGearResyncAsync();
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
        UpdateOledUi();
        UpdateRowActivityIndicators();
        _ = SyncScheduleDisplayStateAsync();
    }

    /// <summary>
    /// 槽位/挡位行首活动条（v3.3.2）：当前基础标绿，时间表接管目标标浅绿。
    /// 接管目标只取 _scheduleOccurrence（电脑认可的接管），不看设备残留的 sched；
    /// 基础在接管中仍按设备实际基础标出。
    /// </summary>
    private void UpdateRowActivityIndicators()
    {
        int activeSlot = _deviceState is { IsManual: false, SlotNumber: >= 1 } slotState ? slotState.SlotNumber : 0;
        int activeGear = _deviceState is { IsManual: true, GearNumber: > 0 } gearState ? gearState.GearNumber : 0;

        int takeoverSlot = 0;
        int takeoverGear = 0;
        if (_scheduleOccurrence is { } current &&
            !current.Entry.TargetMissing &&
            ScheduleTarget.TryParse(current.Entry.Target, out ScheduleTargetKind kind, out int targetNumber))
        {
            if (kind == ScheduleTargetKind.Slot)
            {
                takeoverSlot = targetNumber;
            }
            else
            {
                takeoverGear = targetNumber;
            }
        }

        for (int i = 0; i < CurveSlots.Count; i++)
        {
            SlotRowViewModel row = CurveSlots[i];
            row.IsActiveBase = activeSlot == i + 1;
            row.IsScheduleTarget = takeoverSlot == i + 1;
        }

        foreach (GearProfile gear in _library.Gears)
        {
            gear.IsActiveBase = activeGear == gear.No;
            gear.IsScheduleTarget = takeoverGear == gear.No;
        }
    }

    /// <summary>
    /// 设备端引起的变化（E5、E6）：只有基础、时间表接管或校准字段相对上一帧变了、来源是按键、
    /// 并且电脑没有在途的控制命令时才算设备端操作。调速键连按只更新同一条提示。
    /// v3.3.2：暂停推送期间设备端的任何修改都不同步到主机端（不写 config.json、不让出、不弹通知），
    /// 只在日志里记一条“暂停中，设备修改已忽略”；恢复后按电脑状态覆盖（21.5/21.6）。
    /// </summary>
    private void HandleDeviceSideChanges(DeviceFrameMark? previous, CoolerDeviceState state)
    {
        if (previous is not { } last)
        {
            return;
        }

        // 基础相对上一帧确实变了才算“设备按键改了基础”。提前算好：下面 sched 1→0 的分支要用它
        // 把 20 秒边界上的真实按键和固件的离线清理区分开
        bool baseChanged = last.IsManual != state.IsManual ||
                           last.SlotNumber != state.SlotNumber ||
                           last.ManualDuty != state.ManualDuty ||
                           last.GearNumber != state.GearNumber;

        // 设备模式键长按改了 OLED：PC 自己下发的回显窗口内不算设备操作；校准强制点亮不算
        bool displayChanged = last.DisplayOn != state.DisplayOn &&
                              DateTime.Now >= _oledCommandEchoUntil &&
                              !_noiseCalibrationRunning;

        // 时间表接管被结束（sched 1→0）
        bool schedEnded = last.SchedOn && !state.SchedOn;

        // 暂停推送期间：设备端的修改一律不采纳到主机端，只记日志（不落盘、不让出、不弹通知）。
        // 恢复时 #PAUSE 0 的 ACK 还没回来（或设备还没补发新帧）的窗口里，设备仍上报 paused=1，
        // 这段也算暂停，避免把恢复窗口内到达的按键/状态采纳进来（21.6 #1）。
        bool deviceStillPaused = _isPaused || state.Paused == true;
        if (deviceStillPaused && (baseChanged || displayChanged || schedEnded))
        {
            var ignored = new List<string>(3);
            if (baseChanged)
            {
                ignored.Add($"基础 {DescribeBase(state)}");
            }

            if (displayChanged)
            {
                ignored.Add(state.DisplayOn ? "OLED 点亮" : "OLED 关闭");
            }

            if (schedEnded)
            {
                ignored.Add("时间表接管结束");
            }

            AppendLog(LogLevel.Info, $"暂停中，设备修改已忽略（{string.Join("、", ignored)}）");
            return;
        }

        // 设备模式键长按改了 OLED：PC 同步持久化（校准强制点亮不算）
        if (displayChanged)
        {
            _settings.OledDisplayEnabled = state.DisplayOn;
            SettingsStore.Save(_settings);
            AppendLog(LogLevel.Info, $"设备端：OLED 已{(state.DisplayOn ? "点亮" : "关闭")}（已同步电脑设置）");
            ShowNotice(
                $"OLED 已{(state.DisplayOn ? "点亮" : "关闭")}（已同步电脑设置）",
                ToastTone.Info,
                "device-oled",
                deviceOrigin: true,
                writeLog: false,
                source: "设备端");
            UpdateOledUi();
        }

        // 时间表接管被结束：电脑自己发的退出命令有在途窗口，不算设备端让出
        if (schedEnded)
        {
            if (IsScheduleExitInFlight)
            {
                _scheduleExitInFlightUntil = DateTime.MinValue;
            }
            else if (ScheduleEndedByOtherControlCommand)
            {
                // #MODE 或换槽位表会顺带结束接管；不是让出，下一轮评估照常
                AppendLog(LogLevel.Info, "时间表接管已被电脑指令结束");
                ClearScheduleTakeoverState();
            }
            else if (IsScheduleTakeoverActive)
            {
                // 固件 4.1.1：电脑静默满 20 秒后设备会自己清掉时间表接管（保持当时的实际输出）。
                // 那不是设备端操作：src 只是“最近一次基础变化的来源”，可能残留为 'k'（用户之前按过键），
                // 不能仅凭 src 判让出。用电脑自己最后一条下发的时间判断设备是否因此离线。
                // 用帧的接收时间 state.UpdatedAt 而不是 DateTime.Now：UI 线程排队时，设备按键发生的那一帧
                // 可能已经到达、却晚很久才处理；用处理时刻算静默时长会把真正的按键误判成离线。
                // 但 src='k' 且基础相对上一帧确实变了（baseChanged）时，这一帧本身就是按键结果：
                // 哪怕电脑静默 ≥20 秒也按设备按键让出，不能把 20 秒边界上的真实按键当成离线清理。
                // 固件在 SCHED 下第一下风速键会把 man 改写成当前输出（自由手动基础也一样），
                // 所以这类真实按键一定能在 baseChanged 上看到，不会退化成离线清理。
                bool endedByDeviceOffline = _serialClient.LastSendTime is { } lastSent &&
                                            state.UpdatedAt - lastSent >= DeviceOfflineAfter;
                if (state.LastSource == 'k' && (baseChanged || !endedByDeviceOffline))
                {
                    // 真正的设备按键（改基础并结束接管）：记本时段已让出并持久化
                    YieldScheduleToDevice(state);
                    return;
                }

                // 暂停、无温度导致心跳关闭、电脑自身卡顿等引起的 sched 1→0：只清电脑侧接管标记，
                // 不写让出键、不改 config.json、不提示“设备端操作”。时段仍然有效，设备重新联系上后再次下发
                AppendLog(LogLevel.Info, "设备离线结束时间表接管，不是让出：本时段仍然有效，设备重新联系上后会再次下发");
                ClearScheduleTakeoverState();
            }
            else
            {
                // 电脑这边已经不在接管（例如退出指令没等到 ACK）：设备只是迟一步跟上，不算设备端让出
                AppendLog(LogLevel.Info, "时间表接管：设备已确认结束");
            }
        }

        if (!baseChanged || state.LastSource != 'k' || ControlCommandEchoPending)
        {
            return;
        }

        // 设备按键引起的变化只在这处写一条日志，浮窗本身不再重复写。
        // 卡片顶部已有“设备端”来源标签，正文不再写“设备端已切换到…”（v3.3.2 通知去重）。
        AppendLog(LogLevel.Info, $"设备按键：基础切换到{DescribeBase(state)}");
        ShowNotice($"已切换到{DescribeBase(state)}", ToastTone.Info, "device-base", deviceOrigin: true, writeLog: false, source: "设备端");
    }

    /// <summary>
    /// v4 设备请求入口：按 kseq 去重（设备在 2 秒窗口内每 250 ms 重发同一请求），
    /// 处理期间再来新请求先排队一条，避免连按两下丢掉后一个。
    /// </summary>
    private async Task HandleDeviceRequestAsync(DeviceRequest request, CoolerDeviceState state)
    {
        if (request.Sequence <= 0 || request.Sequence == _lastDeviceRequestSeq)
        {
            return;
        }

        _lastDeviceRequestSeq = request.Sequence;
        string action = request.Action.ToLowerInvariant();

        // 暂停推送期间设备端的任何请求都不处理（21.6 #1）：不更新 _computerBase、不持久化 Smart.Enabled、
        // 不弹通知；恢复时走连接对账按电脑状态覆盖。只记一条日志，序号照常去重。
        // state.Paused==true 覆盖恢复时 #PAUSE 0 的 ACK 还没回来的窗口（设备仍停在暂停态）。
        if (_isPaused || state.Paused == true)
        {
            AppendLog(LogLevel.Info, $"暂停中，设备修改已忽略（{request.Action}#{request.Sequence}）");
            return;
        }

        // 风速长按的 smart_off 必须先处理：设备已本地 0/100 并退出直控，即使 PC 正在校准，
        // 也要把全局开关持久化为关；否则恢复后补发的 #SMART 1 会把用户刚设的手动基础重新交给智能
        if (action == "smart_off")
        {
            await HandleDeviceSmartOffRequestAsync();
            return;
        }

        // mode/manual 是设备已执行的基础变化通知：采纳为电脑端基础，
        // 否则重连对账会拿旧记录把用户刚设的手动 0/100 拉回旧槽位/挡位。只记状态，不下发命令。
        if (action is "mode" or "manual")
        {
            AcceptDeviceBaseRequest(action, state);
            return;
        }

        if (_deviceRequestHandling)
        {
            _queuedDeviceRequest = request;
            return;
        }

        await RunDeviceRequestAsync(request, state);
    }

    /// <summary>
    /// 设备端已执行的基础变化（模式键短按、手动预览提交、智能本来关时的风速长按）。
    /// 采纳为电脑端基础并持久化，重连对账按它恢复；不下发命令、不改输出。
    /// 暂停推送期间不会走到这里（HandleDeviceRequestAsync 在入口就忽略），校准/未连接仍照样记录。
    /// </summary>
    private void AcceptDeviceBaseRequest(string action, CoolerDeviceState state)
    {
        if (!_isEnhanced)
        {
            AppendLog(LogLevel.Warning, $"设备 {action} 请求已忽略：协议未就绪");
            return;
        }

        ComputerBase next = state.IsManual
            ? (state.GearNumber > 0
                ? ComputerBase.ForGear(state.GearNumber, state.ManualDuty)
                : ComputerBase.ForManual(state.ManualDuty))
            : ComputerBase.ForSlot(state.SlotNumber);
        SetComputerBase(next);
        AppendLog(
            LogLevel.Info,
            action == "mode"
                ? "设备端：模式键请求（基础已由设备切换，记为电脑端基础）"
                : "设备端：MANUAL 基础请求（预览已提交/风速长按，记为电脑端基础）");
    }

    /// <summary>
    /// 设备风速长按：设备已把输出设为 0/100 并退出直控。PC 只把全局智能开关持久化为关，
    /// 不再记“电脑端基础”（否则重连对账会把用户刚设的手动基础拉回旧槽位/挡位）。
    /// 暂停推送期间不会走到这里（请求在入口被忽略，21.6 #1 已取消“暂停中 smart_off 也落盘”）；
    /// 校准时只保存设置、不下发命令；正常连接时补一条 #SMART 0 让设备确认直控已结束。
    /// </summary>
    private async Task HandleDeviceSmartOffRequestAsync()
    {
        bool wasEnabled = Smart.Enabled;
        Smart.Enabled = false;
        // 清掉并持久化空记录：重连/重启都不再拿旧基础覆盖设备刚设的 0/100
        SetComputerBase(null);
        ClearSmartOverride();
        if (wasEnabled)
        {
            SaveLibraryLight();
        }

        SyncSmartEnabledCheckBox();
        UpdateModeButtonsFromState();
        UpdateSmartUi();
        RefreshTray();

        bool connected = _serialClient.State == ConnectionState.Connected && _isEnhanced;
        bool canSend = connected && !_isPaused && !_noiseCalibrationRunning;
        bool ok = true;
        if (canSend)
        {
            ok = await SendControlCommandAsync("#SMART 0");
        }

        AppendLog(
            canSend && ok ? LogLevel.Info : LogLevel.Warning,
            canSend
                ? (ok
                    ? "设备端：风速长按，全局智能已关闭（#SMART 0 已确认）"
                    : "设备端：风速长按，全局智能已关闭；#SMART 0 下发失败，设备已自行退出直控")
                : "设备端：风速长按，全局智能已关闭（校准/未连接：只保存设置，不下发命令）");
        ShowNotice(
            "设备端：风速长按，智能已关闭",
            ToastTone.Info,
            "device-smart-off",
            source: "设备端",
            deviceOrigin: true,
            writeLog: false);
    }

    private async Task RunDeviceRequestAsync(DeviceRequest request, CoolerDeviceState state)
    {
        _deviceRequestHandling = true;
        try
        {
            if (_isPaused ||
                _noiseCalibrationRunning ||
                !_isEnhanced ||
                _serialClient.State != ConnectionState.Connected)
            {
                // 暂停已在 HandleDeviceRequestAsync 入口拦下；这里是校准/未连接等其余兜底
                AppendLog(LogLevel.Warning, _isPaused
                    ? $"暂停中，设备修改已忽略（{request.Action}#{request.Sequence}）"
                    : $"设备请求 {request.Action}#{request.Sequence} 已忽略（校准/未连接）");
                return;
            }

            switch (request.Action.ToLowerInvariant())
            {
                case "smart":
                    if (IsScheduleTakeoverActive)
                    {
                        AppendLog(LogLevel.Warning, "设备智能键请求已忽略：当前在时间表接管中，应使用时段 ssmart");
                        return;
                    }

                    await SetSmartEnabledAsync(!Smart.Enabled, "设备端");
                    break;

                case "smart_off":
                    // 正常连接时由 HandleDeviceRequestAsync 提前处理；暂停推送时那里已在入口忽略（21.6 #1），
                    // 这里只兜底校准等未拦截的情况
                    await HandleDeviceSmartOffRequestAsync();
                    break;

                case "ssmart":
                    await HandleDeviceSsmartRequestAsync();
                    break;

                case "ssmartsave":
                    HandleDeviceSsmartSaveRequest();
                    break;

                case "sched":
                    await ToggleScheduleTakeoverAsync("设备端", deviceOrigin: true);
                    break;

                case "schedmaster":
                    await ApplyScheduleMasterAsync(!_library.ScheduleMasterEnabled, "设备端", deviceOrigin: true);
                    break;

                case "mode":
                case "manual":
                    // 已由 HandleDeviceRequestAsync 提前按基础变化通知处理；暂停推送时那里已在入口忽略，这里不再重复
                    break;

                default:
                    AppendLog(LogLevel.Warning, $"设备请求 {request.Action}#{request.Sequence} 不受支持，已忽略");
                    break;
            }
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Warning, $"处理设备请求 {request.Action}#{request.Sequence} 失败：{ex.Message}");
        }
        finally
        {
            _deviceRequestHandling = false;
            if (_queuedDeviceRequest is { } queued)
            {
                _queuedDeviceRequest = null;
                _ = RunDeviceRequestAsync(queued, _deviceState ?? state);
            }
        }
    }

    /// <summary>
    /// SCHED 中按智能键：只切换当前 occurrence 的临时 ssmart，立即用 #SCHED 重发；不写 profiles.json。
    /// 下发失败回滚临时值并记录日志。
    /// </summary>
    private async Task HandleDeviceSsmartRequestAsync()
    {
        if (!IsScheduleTakeoverActive || _scheduleOccurrence is not { } occurrence)
        {
            AppendLog(LogLevel.Info, "设备 ssmart 请求已忽略：当前不在时间表接管中");
            return;
        }

        bool next = !CurrentScheduleSmart;
        _scheduleSmartOverrideKey = occurrence.Key;
        _scheduleSmartOverride = next;
        bool ok = await EnterScheduleTakeoverAsync(occurrence, "设备端");
        if (!ok)
        {
            ClearScheduleSmartOverride();
            UpdateModeButtonsFromState();
            UpdateSmartUi();
            AppendLog(LogLevel.Warning, "设备 ssmart 请求下发失败，临时状态已回滚");
            ShowNotice("本时段临时智能切换失败，已回退", ToastTone.Warning, "device-ssmart-fail", source: "设备端", deviceOrigin: true, writeLog: false);
            return;
        }

        AppendLog(
            LogLevel.Info,
            $"设备端：本时段临时智能已{(next ? "开启" : "关闭")}（仅本次时段，未写入配置）");
        ShowNotice(
            next ? "设备端：本时段临时开智能" : "设备端：本时段临时关智能",
            ToastTone.Info,
            "device-ssmart",
            source: "设备端",
            deviceOrigin: true,
            writeLog: false);
    }

    /// <summary>
    /// SCHED 中长按智能键：把当前生效状态保存到条目（写入 ForceOn/ForceOff），不改全局开关；
    /// 保存后设备显示不变，临时覆盖清掉。
    /// </summary>
    private void HandleDeviceSsmartSaveRequest()
    {
        if (!IsScheduleTakeoverActive || _scheduleOccurrence is not { } occurrence)
        {
            AppendLog(LogLevel.Info, "设备 ssmartsave 请求已忽略：当前不在时间表接管中");
            return;
        }

        bool effective = CurrentScheduleSmart;
        occurrence.Entry.SmartMode = effective ? ScheduleSmartMode.ForceOn : ScheduleSmartMode.ForceOff;
        ClearScheduleSmartOverride();
        // 条目三态变了，occurrence.Key 也随之变化：更新已应用键，避免下一轮评估再重发
        _appliedScheduleKey = occurrence.Key;
        SaveLibraryLight();
        AppendLog(
            LogLevel.Info,
            $"设备端：已把当前状态保存到本时段（{ScheduleSmartInfo.DisplayName(occurrence.Entry.SmartMode)}）");
        ShowNotice(
            "已保存到当前时段",
            ToastTone.Success,
            "device-ssmartsave",
            source: "设备端",
            deviceOrigin: true,
            writeLog: false);
        SyncSmartEnabledCheckBox();
        UpdateModeButtonsFromState();
        UpdateSmartUi();
        UpdateScheduleUi();
    }

    /// <summary>
    /// 设备端按键结束了时间表接管：本时段标记为已让出（下一时段照常），
    /// 智能回到接管前的开关状态，接管前开着就补发 #SMART 1。
    /// </summary>
    private void YieldScheduleToDevice(CoolerDeviceState state)
    {
        if (_scheduleOccurrence is { } occurrence)
        {
            AppendLog(
                LogLevel.Warning,
                $"设备按键：时间表接管被结束（{occurrence.Entry.WindowText}），基础切换到{DescribeBase(state)}，本时段不再接管");
        }

        YieldCurrentOccurrence();
        ClearScheduleTakeoverState();
        ShowNotice("已退出时间表模式：设备端操作，本时段不再接管，下一时段照常执行", ToastTone.Warning, "sched-yield", deviceOrigin: true, writeLog: false, source: "设备端");

        if (Smart.Enabled && _serialClient.State == ConnectionState.Connected)
        {
            _ = ResumeSmartAfterTakeoverAsync("设备端操作结束了时间表接管");
        }

        _ = SyncScheduleDisplayStateAsync();
    }

    private bool IsScheduleExitInFlight => _scheduleExitInFlightUntil > DateTime.Now;

    private bool ControlCommandEchoPending =>
        _controlCommandsInFlight > 0 || _lastControlCommandAt + ControlCommandEchoWindow > DateTime.Now;

    /// <summary>刚发过、而且会顺带结束时间表接管的电脑指令：#MODE 和换槽位表（#SLOTS）。</summary>
    private bool ScheduleEndedByOtherControlCommand =>
        ControlCommandEchoPending &&
        _lastControlCommand is { } command &&
        (command.StartsWith("#MODE", StringComparison.Ordinal) ||
         command.StartsWith("#SLOTS", StringComparison.Ordinal));

    /// <summary>
    /// E7 连接对账：设备每次重连都会回到基础（智能、时间表接管、校准都被它清掉），
    /// 电脑按自己的开关和时间表重新下发。接管期间绝不为全局智能发 #SMART 1 或 #MODE。
    /// v3.3.2：暂停推送期间对账只同步 #PAUSE 1，不恢复基础/智能/时间表；恢复时先 #PAUSE 0 再按电脑状态覆盖。
    /// </summary>
    private async Task ReconcileAfterReconnectAsync(CoolerDeviceState firstState, bool pauseAlreadyCleared = false)
    {
        // 重连后设备会清掉接管/智能/校准；#SSTATE 缓存和失败退避都清掉，补一次设备时钟状态
        _lastScheduleDisplaySignature = null;
        _scheduleDisplayRetryAfter = DateTime.MinValue;

        // 暂停推送期间连上（或暂停中设备主动重连）：保持设备暂停，不恢复基础/智能/时间表。
        // 恢复时由 TogglePause 发 #PAUSE 0 后走同一条对账路径（21.5 #2、21.6 #1）。
        if (_isPaused)
        {
            bool pauseSynced = await _serialClient.SendPauseAsync(true);
            AppendLog(
                pauseSynced ? LogLevel.Info : LogLevel.Warning,
                pauseSynced
                    ? "连接对账：暂停推送中，已同步设备暂停（不恢复基础/智能/时间表）"
                    : "连接对账：暂停推送中；设备不支持暂停命令或下发失败，仍然不恢复基础/智能/时间表");
            return;
        }

        // 设备还停在暂停态（电脑已恢复推送，但设备帧还没刷新，或上一次 #PAUSE 0 失败）：
        // 先真正清掉暂停再往下对账；清不掉就停在这里，不能发会被固件 #ERR paused 拒收的控制命令。
        if (!pauseAlreadyCleared && firstState.Paused == true)
        {
            bool resumed = await _serialClient.SendPauseAsync(false);
            if (!resumed && _serialClient.SupportsPause)
            {
                AppendLog(
                    LogLevel.Warning,
                    "连接对账：设备仍处于暂停态，#PAUSE 0 下发失败；跳过基础/智能/时间表对账，下次重连再试");
                return;
            }

            AppendLog(
                LogLevel.Info,
                resumed
                    ? "连接对账：设备仍处于暂停态，已发送 #PAUSE 0 恢复"
                    : "连接对账：设备仍处于暂停态，但当前固件不支持暂停命令，按未暂停继续");
        }

        // 设备把挡位序号存在自己的 NVS 里，电脑改过挡位表或重启后可能对不上：先按上报的 man 和 gear 核对
        QueueGearCheckFromDevice(firstState);

        // 频率按 config.json 对账：旧设备 NVS 里可能是 15 kHz，PC 默认 25 kHz 时在这一步写回；
        // 关闭占空比/周期/预设风速这三个离线可编辑项也在这一步按保存值下发（v3.3.2）
        await ReconcileFrequencyAsync(firstState);
        await ReconcileAdvancedControlsAsync(firstState);
        // 首帧已读到设备 oled；先把 PC 持久化状态应用下去，避免出现“PC 显示关、设备开”
        if (firstState.DisplayOn != _settings.OledDisplayEnabled)
        {
            AppendLog(
                LogLevel.Info,
                $"连接对账：设备 OLED 当前{(firstState.DisplayOn ? "点亮" : "关闭")}，按电脑设置{(_settings.OledDisplayEnabled ? "点亮" : "关闭")}");
        }

        await ApplyOledStateAsync("连接对账");

        // 20.2：设备离线时按过键也不采纳，按电脑最后下发的基础补回去（有记录时才发）
        await ReconcileComputerBaseAsync(firstState);

        ScheduleOccurrence? active = GetScheduleCandidate(DateTime.Now);
        if (active is not null)
        {
            AppendLog(LogLevel.Info, $"连接对账：{active.Entry.WindowText} 的时段仍在生效，重新交给时间表");
            await EnterScheduleTakeoverAsync(active, ReconcileSource);
            return;
        }

        _scheduleChainActive = false;
        bool wasInTakeover = IsScheduleTakeoverActive;
        if (wasInTakeover || firstState.SchedOn)
        {
            // 没有生效时段了：电脑还记着接管，或设备上还残留着 sched，都结束掉
            AppendLog(LogLevel.Info, "连接对账：当前没有生效中的时段，结束时间表接管");
            await ExitScheduleTakeoverAsync(ReconcileSource, yieldPeriod: false);
        }
        else if (_pendingScheduleEntry is not null)
        {
            // 断开期间保留的待接管记录已经失效（没有生效窗口、设备也没有接管）：清掉，避免时间表页
            // 继续显示“待接管…设备就绪后自动接管”，也避免挡住设备智能的离线补发。
            ClearPendingScheduleEntry();
            AppendLog(LogLevel.Info, "连接对账：当前没有生效中的时段，已清除断开期间保留的待接管记录");
        }

        // 刚退出接管的那一步已按接管前的开关决定发不发 #SMART 1，不重复发。
        // 其余情况：不在接管、全局智能开、设备 smart 为 0 才恢复；接管期间绝不为全局智能发 #SMART 1（它会结束接管）
        if (!wasInTakeover && !firstState.SmartOn && Smart.Enabled)
        {
            AppendLog(LogLevel.Info, "连接对账：全局智能开关是开的，恢复智能调节");
            await ResumeSmartAfterTakeoverAsync(ReconcileSource);
        }

        _ = SyncScheduleDisplayStateAsync();
    }

    /// <summary>设备上的智能恢复（或电脑这边已关掉）后清掉补发计数：下一次离线结束重新数两帧。</summary>
    private void ResetDeviceSmartResend()
    {
        _deviceSmartOffFrames = 0;
        _deviceSmartResendTried = false;
        _deviceSmartResendWarned = false;
        _deviceSmartResendBusy = false;
    }

    /// <summary>
    /// 电脑超过 20 秒没有联系（暂停、卡顿）但蓝牙没断时，设备会自己结束智能并保持风速，
    /// 连接对账不会触发，而开关还开着。协议正常、没有暂停、没有校准、没有时间表接管、
    /// 没有待处理的智能切换时，连续两帧 #STATE 都是 smart=0 就按连接对账恢复智能的路径
    /// 补发一次 #SMART 1（不改 Smart.Enabled）；补发后设备仍不认就只警告一次，
    /// 等重连对账或用户手动切换。
    /// </summary>
    private async Task ResendSmartAfterDeviceOfflineAsync(CoolerDeviceState state)
    {
        if (IsSmartActive(state) || !Smart.Enabled)
        {
            // 设备上的智能回来了，或电脑这边已经关掉：这一轮结束，计数和标记全部清掉
            ResetDeviceSmartResend();
            return;
        }

        if (_deviceSmartResendBusy ||
            _isPaused ||
            state.Paused == true ||
            !_isEnhanced ||
            _serialClient.State != ConnectionState.Connected ||
            _noiseCalibrationRunning ||
            state.Calibration != 0 ||
            IsScheduleTakeoverActive ||
            _pendingScheduleEntry is not null ||
            IsScheduleExitInFlight ||
            ControlCommandEchoPending ||
            state.SchedOn ||
            _smartVisualOverride is not null)
        {
            // 条件不齐（暂停、校准、接管及其建立/退出回显窗口、在途的智能切换）不计数，条件齐了再重新数两帧；
            // 控制命令回显未到（ControlCommandEchoPending）也不计数：#SCHED 的 await 期间和发出后 1.5 秒内设备仍上报 smart=0，
            // 数满两帧会误补发 #SMART 1、把刚建立的接管打掉；#SCHED 成功后 _scheduleOccurrence 立刻写入、
            // 由 IsScheduleTakeoverActive 继续挡住，发送失败由 _pendingScheduleEntry 挡住
            _deviceSmartOffFrames = 0;
            return;
        }

        _deviceSmartOffFrames++;
        if (_deviceSmartResendTried)
        {
            // 补发过一次设备还是 smart=0：只警告一次并停下，等重连对账或用户手动切换
            if (!_deviceSmartResendWarned)
            {
                _deviceSmartResendWarned = true;
                AppendLog(LogLevel.Warning, "设备端仍上报 smart=0，不再补发，等重连对账或手动切换");
            }

            return;
        }

        if (_deviceSmartOffFrames < DeviceSmartResendFrames)
        {
            return;
        }

        _deviceSmartResendTried = true;
        _deviceSmartResendBusy = true;
        try
        {
            // 和连接对账恢复智能同一条路径：#SMART 1 加引擎续算，不改 Smart.Enabled
            bool ok = await SendSmartOnAsync();
            AppendLog(
                ok ? LogLevel.Info : LogLevel.Warning,
                ok ? "设备端已结束智能（电脑离线），已重新开启智能调节" : "设备端已结束智能（电脑离线），补发 #SMART 1 失败，等重连对账或手动切换");
            if (!ok)
            {
                // 发送本身没成功也算这一轮结束：只留这一条警告，不再反复补发
                _deviceSmartResendWarned = true;
            }
        }
        finally
        {
            _deviceSmartResendBusy = false;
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
        _actualDutyCycle = duty;
        // 设备只回传占空比；RPM 统一由 FanSpec 换算，与固件保持同一舍入规则。
        int convertedRpm = FanSpec.EstimateRpm(duty);
        _actualRpm = convertedRpm;

        // 实际输出始终显示；基准条在拖动或防抖期间让用户自己的数值占优，等下一次稳定上报再对齐。
        // 暂停推送时设备仍每 200ms 发 #RPM，界面数值只在实时状态更新（计划 1.5，坑 #5）
        if (IsSpeedFlowLive)
        {
            DutyValueText.Text = $"实际 {duty}%";
            SetRpmDisplays(duty, convertedRpm);
            if (!_baseDutyDragging && DateTime.Now >= _dutyLocalEditUntil && !_dutyDebounceTimer.IsEnabled)
            {
                SetBaseDutySliderValue(ResolvePresetDutyForSlider());
            }
        }

        RefreshTray();
        UpdateCurvePageLive();
    }

    private void UpdateLegacyDuty(int duty)
    {
        _actualDutyCycle = duty;
        _actualRpm = FanSpec.EstimateRpm(duty);
        if (_isEnhanced)
        {
            return;
        }

        DutyValueText.Text = $"实际 {duty}%";
        SetRpmDisplays(duty, FanCurve.DutyToRpm(duty));
        SmartSpeedBar.Value = duty;
        SetBaseDutySliderValue(duty);
        UpdateCurveRow();
        RefreshTray();
        UpdateCurvePageLive();
    }

    private static string FormatFrequencyKilohertz(double hz) =>
        string.Create(CultureInfo.InvariantCulture, $"{hz / 1000.0:0.0}");

    private void SetBaseDutySliderValue(double value)
    {
        if (_baseDutyDragging)
        {
            return;
        }

        // 可能是在 UpdateDeviceState 的同步块里调用的：保留外层的标志，别把它提前清掉
        bool previous = _syncingFromState;
        _syncingFromState = true;
        BaseDutySlider.Value = Math.Clamp(value, 0, 100);
        _syncingFromState = previous;
    }

    /// <summary>
    /// OLED 开关状态：PC 状态持久化在 config.json；未连接/校准强制点亮，v3 旧固件不支持电脑端开关。
    /// </summary>
    private void UpdateOledUi()
    {
        if (OledDisplayCheckBox is null || OledStateText is null)
        {
            return;
        }

        bool connected = _serialClient.State == ConnectionState.Connected;
        bool v4 = connected && _isEnhanced && _serialClient.SupportsFirmwareV4;
        bool v3 = connected && _isEnhanced && _serialClient.IsDegradedV3;
        bool calibrating = _noiseCalibrationRunning;
        bool savedOn = _settings.OledDisplayEnabled;

        _oledUiLoading = true;
        try
        {
            OledDisplayCheckBox.IsChecked = savedOn;
            // v3.3.6：未连接/暂停也能先改（只写 config），重连或恢复推送后由对账下发；
            // 只有“连接着但还没握手”和 v3 旧固件才禁用。
            OledDisplayCheckBox.IsEnabled = !calibrating && !_oledToggleBusy && !v3 && (!connected || v4);
        }
        finally
        {
            _oledUiLoading = false;
        }

        OledStateText.Text = calibrating
            ? "校准中：强制点亮（电脑开关禁用）"
            : !connected
                ? $"设备未连接（强制点亮），恢复后按此设置{savedOn switch { true => "开启", false => "关闭" }}"
                : v3
                    ? "固件不支持（协议 v3）"
                    : !_isEnhanced
                        ? "等待固件握手"
                        : _isPaused
                            ? $"已暂停，恢复推送后按此设置{savedOn switch { true => "开启", false => "关闭" }}"
                            : (_deviceState?.DisplayOn ?? savedOn)
                                ? "已开启"
                                : "已关闭";

        if (OledFirmwareHintText is not null)
        {
            OledFirmwareHintText.Visibility = v3 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void OledDisplay_Changed(object sender, RoutedEventArgs e)
    {
        if (_oledUiLoading || _oledToggleBusy || OledDisplayCheckBox is null)
        {
            return;
        }

        bool desired = OledDisplayCheckBox.IsChecked == true;
        bool connected = _serialClient.State == ConnectionState.Connected && _isEnhanced;
        if (_noiseCalibrationRunning || (connected && !_serialClient.SupportsFirmwareV4))
        {
            // 校准中 / 连接着但固件不支持（v3 或还没握手）：开关应已置灰，兜底把界面拨回持久化值
            _oledUiLoading = true;
            try
            {
                OledDisplayCheckBox.IsChecked = _settings.OledDisplayEnabled;
            }
            finally
            {
                _oledUiLoading = false;
            }

            return;
        }

        // v3.3.6：未连接/暂停时与其它离线编辑一致——只写 config，命令延后。
        // 重连或恢复推送后由 ReconcileAfterReconnectAsync 的 ApplyOledStateAsync 下发。
        if (!connected || _isPaused)
        {
            _settings.OledDisplayEnabled = desired;
            SettingsStore.Save(_settings);
            AppendLog(
                LogLevel.Info,
                $"设备 OLED 已设置为{(desired ? "开启" : "关闭")}（{(!connected ? "重连后" : "恢复推送后")}下发）");
            UpdateOledUi();
            return;
        }

        bool previous = _settings.OledDisplayEnabled;
        _oledToggleBusy = true;
        _oledCommandEchoUntil = DateTime.Now.AddSeconds(2);
        UpdateOledUi();
        bool ok = await _serialClient.SendOledAsync(desired);
        _oledToggleBusy = false;
        if (ok)
        {
            _settings.OledDisplayEnabled = desired;
            SettingsStore.Save(_settings);
            AppendLog(LogLevel.Info, $"设备 OLED 已{(desired ? "开启" : "关闭")}（已保存到 config.json）");
        }
        else
        {
            _settings.OledDisplayEnabled = previous;
            AppendLog(LogLevel.Warning, "设备 OLED 开关下发失败，已回退电脑设置");
            ShowNotice("OLED 开关下发失败，已回退", ToastTone.Warning, "oled-toggle-fail", source: "设置");
        }

        UpdateOledUi();
    }

    /// <summary>
    /// 把电脑持久化的 OLED 状态应用到设备（连接对账后、校准结束后）。forceOn 用于校准期间强制点亮。
    /// v3 旧固件直接跳过。
    /// </summary>
    private async Task ApplyOledStateAsync(string reason, bool forceOn = false)
    {
        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced || !_serialClient.SupportsFirmwareV4)
        {
            UpdateOledUi();
            return;
        }

        bool desired = forceOn || _settings.OledDisplayEnabled;
        _oledCommandEchoUntil = DateTime.Now.AddSeconds(2);
        bool ok = await _serialClient.SendOledAsync(desired);
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok
                ? $"{reason}：OLED 已按电脑状态{(desired ? "点亮" : "关闭")}"
                : $"{reason}：OLED 状态下发失败");
        UpdateOledUi();
    }

    private void UpdateControlAvailability()
    {
        bool connected = _isEnhanced && _serialClient.State == ConnectionState.Connected;
        // v3.3.2：可编辑与可下发拆开——断开连接时高级调控仍可编辑并保存，重连后按保存值对账下发。
        // 校准或测底噪期间输出归校准，全部不可编辑。
        bool canEdit = !_noiseCalibrationRunning;
        bool canSend = canEdit && connected;
        // 暂停推送时设备控制层面等同离线：基础/智能/时间表都不能下发（#MODE/#BASE/#SMART/#SCHED 会被拒）
        bool canSendBase = canSend && !_isPaused;

        // 模式行（计划 1.6）：只有校准期禁用；离线/暂停一律保持可编辑，只做变暗。
        ModeButtonsPanel.IsEnabled = canEdit;
        ModeButtonsPanel.Opacity = canSendBase ? 1.0 : ModeRowDimOpacity;
        // 基准风速条：在线时只在基础是 MANUAL 且不是挡位时能拖；离线/暂停/从未连接仍允许编辑预设值
        BaseDutySlider.IsEnabled = CanDragPresetDuty();
        OffDutySlider.IsEnabled = canEdit;
        PeriodTextBox.IsEnabled = canEdit;
        FrequencyTextBox.IsEnabled = canEdit;
        EditCurveButton.IsEnabled = true;
        BaseApplyEnabled = canSendBase &&
                           !IsScheduleTakeoverActive &&
                           _deviceState is not null;
        UpdateOledUi();
        UpdateSpeedBars();
    }

    /// <summary>
    /// 启动/断开时把保存的高级调控值显示到控件上（v3.3.2）：关闭占空比、周期、频率。
    /// v3.3.3（计划 1.5）：预设风速不再在这里回显——从未连接时两条风速条一律 0 / “--”，
    /// 保存值仍留在 config.json 里，重连对账时下发；用户拖动后立即显示当前值。
    /// </summary>
    private void ApplySavedAdvancedControlValues()
    {
        if (OffDutySlider is null || PeriodTextBox is null || FrequencyTextBox is null)
        {
            return;
        }

        bool previous = _syncingFromState;
        _syncingFromState = true;
        try
        {
            if (_settings.OffDutyPercent is int offDuty)
            {
                OffDutySlider.Value = offDuty;
                OffDutyValueText.Text = $"{offDuty}%";
            }

            if (_settings.SmartPeriodSeconds is int period)
            {
                PeriodTextBox.Text = period.ToString(CultureInfo.InvariantCulture);
            }

            FrequencyTextBox.Text = FormatFrequencyKilohertz(_settings.PwmFrequencyKilohertz * 1000);
        }
        finally
        {
            _syncingFromState = previous;
        }
    }

    /// <summary>
    /// 当前基础身份（计划 1.3）：实时看设备帧；暂停/断开看电脑记忆 _computerBase（电脑记忆为空时
    /// 退回最后一帧设备状态）；都没有（从未连接、无任何基础记录）返回 null。
    /// </summary>
    private PresetBaseRef? ResolveBaseRef()
    {
        if (IsSpeedFlowLive && _deviceState is { } liveState)
        {
            return PresetBaseRef.FromState(liveState);
        }

        if (_computerBase is { } recorded)
        {
            return PresetBaseRef.FromComputerBase(recorded);
        }

        // 电脑记忆为空（普通会话 PC 从没下发过基础）：用最后一帧在线基础，保证断开后与在线同规则
        if (_lastLiveBaseRef is { } lastLive)
        {
            return lastLive;
        }

        if (_deviceState is { } cached)
        {
            return PresetBaseRef.FromState(cached);
        }

        return null;
    }

    /// <summary>
    /// 预设风速条要显示的基础目标（计划 1.3）：算不出（没有温度 / 曲线不可得 / 无记录）时返回 null，
    /// 调用方保持最后一次显示值（_presetTargetDuty），再没有就显示 “--” / 0。
    /// 接管中该时段目标优先（槽位按曲线、挡位按挡位表）；离线/暂停与在线同一算式，只是数据来自电脑记忆。
    /// </summary>
    private int? ResolvePresetTarget()
    {
        PresetBaseRef? resolvedRef = ResolveBaseRef();
        if (resolvedRef is not { } baseRef)
        {
            return null;
        }

        ScheduleEntry? target = IsScheduleTakeoverActive ? _scheduleOccurrence?.Entry : null;
        ScheduleTargetKind? targetKind = null;
        int targetNumber = 0;
        if (target is not null &&
            ScheduleTarget.TryParse(target.Target, out ScheduleTargetKind kind, out int number))
        {
            targetKind = kind;
            targetNumber = number;
        }

        if (targetKind == ScheduleTargetKind.Gear)
        {
            // 时段目标是挡位：固定风速，与温度无关；挡位被删时保持最后值
            return _library.Gears.FirstOrDefault(g => g.No == targetNumber)?.DutyPercent;
        }

        if (targetKind is null && baseRef.Manual && baseRef.GearNumber > 0)
        {
            // 基础来自挡位：预设取挡位表里的风速，和温度无关（挡位被删时退回记录值）
            return _library.Gears.FirstOrDefault(g => g.No == baseRef.GearNumber)?.DutyPercent
                   ?? (baseRef.Duty >= 0 ? baseRef.Duty : null);
        }

        if (targetKind is null && baseRef.Manual)
        {
            return ResolveManualPresetDuty(baseRef);
        }

        // 槽位（接管目标或基础）：按当前温度取曲线。优先用设备上报的那份（暂停期间 _deviceState
        // 仍在刷新，与在线同一份曲线，避免暂停瞬间目标跳变）；没有设备帧才退回本地曲线库。
        float? temperature = GetCurveTemperature();
        if (!temperature.HasValue)
        {
            return null;
        }

        int slotNumber = targetKind == ScheduleTargetKind.Slot ? targetNumber : baseRef.SlotNumber;
        IReadOnlyList<FanCurvePoint>? points = GetSlotPoints(_deviceState, slotNumber);
        return points is null
            ? null
            : FanCurve.RpmToDuty(FanCurve.Evaluate(points, temperature.Value));
    }

    /// <summary>
    /// 本次会话离线拖动过、但还没对账的手动预设值：只写了 config.json，
    /// _computerBase 里的 Duty 仍是旧值（评审 finding 2），所以目标与智能基准都要先用它。
    /// </summary>
    private int? ResolvePendingManualDuty() =>
        !IsSpeedFlowLive &&
        _presetDutyUserEdit &&
        _manualPresetSyncPending &&
        _settings.ManualPresetDutyPercent is int pendingDuty
            ? pendingDuty
            : null;

    /// <summary>
    /// 自由手动的基础目标（计划 1.3）：离线拖动只写 config.json、不写 _computerBase，
    /// 所以会话内动过且仍欠对账时优先用配置里的预设值；其余按记录值。
    /// #MODE M（Duty=-1）表示“只切手动、风速保持”，重连对账会按 config 预设下发（评审终审 finding 1），
    /// 所以有保存的预设时它就是最终目标，不能当成“无值”；两者都没有才算无值（停最后值）。
    /// </summary>
    private int? ResolveManualPresetDuty(PresetBaseRef baseRef) =>
        ResolvePendingManualDuty()
        ?? (baseRef.Duty >= 0
            ? baseRef.Duty
            : _settings.ManualPresetDutyPercent ?? _deviceState?.ManualDuty);

    /// <summary>预设滑杆显示值：基础目标；算不出时保持最后一次目标，从未有过目标为 0（计划 1.3）。</summary>
    private int ResolvePresetDutyForSlider() => ResolvePresetTarget() ?? _presetTargetDuty ?? 0;

    /// <summary>
    /// 风速条是否处于“实时”状态（计划 1.5）：已连接、握手通过、有设备状态且没有暂停推送。
    /// 只有实时帧才更新快照；暂停时设备仍每 200ms 发 #STATE/#RPM，不能让它把冻结值冲掉。
    /// </summary>
    private bool IsSpeedFlowLive =>
        _isEnhanced &&
        _serialClient.State == ConnectionState.Connected &&
        _deviceState is not null &&
        !_isPaused;

    /// <summary>
    /// 预设风速条能否拖动（v3.3.5：与在线同一规则）：接管中（含断开/暂停保留的接管记忆）与校准期锁定；
    /// 其余情况只有基础是自由手动才允许。离线/暂停没有设备帧时按电脑记忆的基础判断，
    /// 没有任何基础记录（刚启动、从未连接）时允许先把预设设好。
    /// </summary>
    private bool CanDragPresetDuty() =>
        !IsScheduleTakeoverActive &&
        !_noiseCalibrationRunning &&
        IsPresetDutyEditableBase();

    /// <summary>当前基础是否自由手动：与预设目标用同一份解析（实时设备帧 / 电脑记忆 / 最后一帧在线）。</summary>
    private bool IsPresetDutyEditableBase()
    {
        if (IsSpeedFlowLive && _deviceState is { } state)
        {
            return state.IsManual && state.GearNumber == 0;
        }

        // 离线/暂停与在线同规则：解不出基础（从未连接、无任何记录）时允许先把预设设好
        return ResolveBaseRef() is not { } baseRef || (baseRef.Manual && baseRef.GearNumber == 0);
    }

    /// <summary>预设风速的文字读数；hasValue=false 时统一显示 “--”。</summary>
    private void SetPresetDisplay(int duty, bool hasValue)
    {
        if (PresetDutyText is not null)
        {
            PresetDutyText.Text = hasValue ? $"预设 {duty}%" : "预设 --";
        }

        if (PresetRpmText is not null)
        {
            PresetRpmText.Text = hasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{FanSpec.EstimateRpm(duty):N0} RPM")
                : "-- RPM";
        }
    }

    /// <summary>
    /// 两条风速条（计划 1.3 / 1.4）：预设条显示“基础目标”，智能条显示“智能目标”；
    /// “实际 xx%”、右上 FAN 与托盘仍是设备实际输出（离线/暂停冻结在最后一帧）。
    /// 智能条是否展开只看智能开关，离线/暂停照常显示（校准期保持隐藏）；用户拖动优先于目标值。
    /// </summary>
    private void UpdateSpeedBars()
    {
        if (SmartSpeedBar is null || BaseDutySlider is null || SmartSpeedRow is null)
        {
            return;
        }

        CoolerDeviceState? state = _deviceState;
        bool live = IsSpeedFlowLive;

        // 用户自己的数值占优，别被还没回显的旧设备状态顶回去（v3.3.2 离线编辑）。
        // 注意 _manualPresetSyncPending 在启动时也会为真（只是“待对账”标记），
        // 不能单独把它当成编辑中，否则从未连接时会显示“预设 0%”而不是“预设 --”：
        // 只有实时状态下还欠对账、或用户真的动过滑杆时才算编辑优先。
        bool presetEditInFlight = _baseDutyDragging ||
                                  DateTime.Now < _dutyLocalEditUntil ||
                                  _dutyDebounceTimer.IsEnabled;
        bool localPresetEdit = presetEditInFlight ||
                               (_presetDutyUserEdit && (!live || _manualPresetSyncPending));

        // 预设条 = 基础目标（在线/离线同一算式）：解析出目标才更新“最后一次显示值”，
        // 没有温度/曲线不可得时停在最后值；从未连接且没有任何基础记录时显示 0 / “--”。
        int? resolvedPresetTarget = ResolvePresetTarget();
        if (resolvedPresetTarget.HasValue)
        {
            _presetTargetDuty = resolvedPresetTarget;
        }

        int? presetTarget = resolvedPresetTarget ?? _presetTargetDuty;
        int presetDuty = presetTarget ?? 0;

        if (localPresetEdit)
        {
            // 冻结态下用户仍可拖动（v3.3.2 离线编辑）：显示滑杆当前值，松手后持久化、重连对账下发
            SetPresetDisplay((int)Math.Round(BaseDutySlider.Value), true);
        }
        else
        {
            SetBaseDutySliderValue(presetDuty);
            SetPresetDisplay(presetDuty, presetTarget.HasValue);
        }

        // 实时且不需要用户值占优：本地编辑已经结束，清掉标记，之后按目标显示
        if (live && !localPresetEdit)
        {
            _presetDutyUserEdit = false;
        }

        // 智能风速行的百分比、RPM 必须来自同一份设备实际值（不是目标值）：
        // 实时优先 _actualDutyCycle/_actualRpm（#RPM 可能比 #STATE 新），没有实际值时才退回 #STATE；
        // 冻结态用快照；从未连接不显示数值。
        int? actualDutyForDisplay;
        int? actualRpm;
        if (live)
        {
            actualDutyForDisplay = _actualDutyCycle;
            if (actualDutyForDisplay is null && state is not null)
            {
                actualDutyForDisplay = state.Duty;
            }

            actualRpm = _actualRpm;
            if (actualRpm is null && actualDutyForDisplay.HasValue)
            {
                actualRpm = FanSpec.EstimateRpm(actualDutyForDisplay.Value);
            }
        }
        else if (_speedFlowSnapshotValid)
        {
            actualDutyForDisplay = _speedFlowActualDuty;
            actualRpm = _speedFlowActualRpm;
        }
        else
        {
            actualDutyForDisplay = null;
            actualRpm = null;
        }

        // 快照只在实时帧里写；冻结期间 #STATE/#RPM 继续到来也不会改这份值
        if (live && actualDutyForDisplay.HasValue)
        {
            _speedFlowActualDuty = actualDutyForDisplay.Value;
            _speedFlowActualRpm = actualRpm;
            _speedFlowSnapshotValid = true;
        }

        int actualDuty = actualDutyForDisplay ?? 0;
        if (DutyValueText is not null)
        {
            DutyValueText.Text = actualDutyForDisplay.HasValue ? $"实际 {actualDuty}%" : "实际 --";
        }

        // 同一行的转速和右上角 FAN 卡片也用这份实际值，避免百分比与 RPM 来自不同帧
        SetRpmDisplays(actualDutyForDisplay, actualRpm);

        BaseDutySlider.IsEnabled = CanDragPresetDuty();

        // 智能条 = 智能目标（计划 1.3）：在线是本拍 decision.Duty，离线/暂停是干跑值；
        // 还没有目标时（从未连接 / 等第一拍）退回实际值，再没有就是 0。
        bool smartVisible = IsAutoSegmentLit && (state is null || state.Calibration == 0);
        if (!smartVisible)
        {
            // 智能关 / 本时段强制关：停掉干跑并复位预览引擎（不影响在线 ramp）
            StopSmartPreview();
        }

        int smartTargetDuty = _smartTargetDuty ?? actualDutyForDisplay ?? 0;
        SmartSpeedBar.Value = smartTargetDuty;
        SmartSpeedBar.IsSmartActive = smartVisible;
        SmartSpeedBar.IsAnimationEnabled = _settings.SmartSpeedAnimation && IsMainWindowOpen;
        UpdateSmartSpeedRow(smartVisible);

        // 离线/暂停/从未连接：两条条画纯色、无流动（计划 1.4）；
        // 降饱和仍只在“曾经实时、现在不是”时生效，从未连接不降饱和。
        FlowingGradientAnimation.IsSuspended = !live;
        FlowingGradientAnimation.IsDimmed = _speedFlowSnapshotValid && !live;
    }

    /// <summary>智能风速行的展开 / 收起：0.3 秒展开并淡入，0.25 秒淡出并收拢，下方控件跟着平滑移动。</summary>
    private void UpdateSmartSpeedRow(bool visible)
    {
        if (visible == _smartSpeedRowShown)
        {
            return;
        }

        _smartSpeedRowShown = visible;
        double from = double.IsNaN(SmartSpeedRow.Height) ? 0 : SmartSpeedRow.Height;
        if (visible)
        {
            SmartSpeedRow.Visibility = Visibility.Visible;
            SmartSpeedRow.BeginAnimation(
                HeightProperty,
                new DoubleAnimation(from, SmartSpeedRowHeight, TimeSpan.FromSeconds(0.3))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            SmartSpeedRow.BeginAnimation(OpacityProperty, new DoubleAnimation(SmartSpeedRow.Opacity, 1, TimeSpan.FromSeconds(0.3)));
            return;
        }

        var fade = new DoubleAnimation(SmartSpeedRow.Opacity, 0, TimeSpan.FromSeconds(0.25));
        var shrink = new DoubleAnimation(from, 0, TimeSpan.FromSeconds(0.25))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        shrink.Completed += (_, _) =>
        {
            if (!_smartSpeedRowShown)
            {
                SmartSpeedRow.Visibility = Visibility.Collapsed;
            }
        };
        SmartSpeedRow.BeginAnimation(HeightProperty, shrink);
        SmartSpeedRow.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>同步徽标只表示同步类状态（连接、固件握手、槽位表是否一致）；谁在控制由模式行和顶部状态条表达。</summary>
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

        if (_serialClient.IsFirmwareRejected)
        {
            SetSyncBadge(true, "固件过旧");
            return;
        }

        if (!_isEnhanced)
        {
            SetSyncBadge(true, _probePending ? "检测中" : "等待握手");
            return;
        }

        if (_deviceState is null)
        {
            SetSyncBadge(true, "等待状态");
            return;
        }

        if (_deviceState.Calibration != 0)
        {
            SetSyncBadge(true, "校准中");
            return;
        }

        // “已同步”只表示槽位表一致；设备与本地槽位不一致时显示待同步，避免与下方同步提示条矛盾。
        if (!LibraryMatchesDevice())
        {
            SetSyncBadge(true, "待同步");
            return;
        }

        SetSyncBadge(false, "已同步");
    }

    private void SetSyncBadge(bool warning, string text)
    {
        byte r = (byte)(warning ? 245 : 52);
        byte g = (byte)(warning ? 158 : 211);
        byte b = (byte)(warning ? 11 : 153);
        SyncDot.Fill = new SolidColorBrush(Color.FromRgb(r, g, b));
        SyncBadgeText.Text = text;
        SyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(r, g, b));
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

    // === 模式行：基础组（槽位 / 挡位 / MANUAL，单选）+ 细分隔线 + 附加组（AUTO、SCHED 两个独立开关） ===

    private bool _modeRowTakeoverPalette;

    private static TextBlock CreateSegmentText(string text) => new()
    {
        Text = text,
        MaxWidth = ModeSegmentTextMaxWidth,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private void RebuildModeButtons()
    {
        _rebuildingModeButtons = true;
        ModeButtonsPanel.Children.Clear();

        int slotTotal = _library.Slots.Count;
        var slotGroup = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < slotTotal; i++)
        {
            SlotAssignment slot = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            string position = (i + 1).ToString(CultureInfo.InvariantCulture);
            slotGroup.Children.Add(new RadioButton
            {
                Style = (Style)FindResource("ModeSegmentStyle"),
                GroupName = "CoolerMode",
                Content = CreateSegmentText(slot.Name),
                Tag = ModeTagSlot + position,
                ToolTip = profile is null || string.Equals(profile.Name, slot.Name, StringComparison.Ordinal)
                    ? $"SLOT {position}/{slotTotal} · {slot.Name} · 按曲线出风"
                    : $"SLOT {position}/{slotTotal} · {slot.Name}（{profile.Name}）· 按曲线出风"
            });
        }

        ModeButtonsPanel.Children.Add(slotGroup);
        ModeButtonsPanel.Children.Add(CreateModeDivider(new Thickness(4, 0, 4, 0)));

        var gearGroup = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        foreach (GearProfile gear in _library.Gears)
        {
            gearGroup.Children.Add(new RadioButton
            {
                Style = (Style)FindResource("ModeSegmentStyle"),
                GroupName = "CoolerMode",
                Content = CreateSegmentText(gear.Name),
                Tag = ModeTagGear + gear.No.ToString(CultureInfo.InvariantCulture),
                ToolTip = $"GEAR {gear.No} · {gear.Name} · 固定风速 {gear.DutyPercent}%（{gear.Rpm:N0} RPM）"
            });
        }

        ModeButtonsPanel.Children.Add(gearGroup);
        ModeButtonsPanel.Children.Add(CreateModeDivider(new Thickness(4, 0, 4, 0)));

        var manualGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        manualGroup.Children.Add(new RadioButton
        {
            Style = (Style)FindResource("ModeSegmentStyle"),
            GroupName = "CoolerMode",
            Content = CreateSegmentText("MANUAL"),
            Tag = ModeTagManual,
            ToolTip = "MANUAL：自己调出来的风速"
        });

        ModeButtonsPanel.Children.Add(manualGroup);
        ModeButtonsPanel.Children.Add(CreateModeDivider(new Thickness(8, 0, 8, 0)));

        var toggleGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggleGroup.Children.Add(new ToggleButton
        {
            Style = (Style)FindResource("ModeSegmentToggleStyle"),
            Content = CreateSegmentText("AUTO"),
            Tag = ModeTagAuto
        });
        toggleGroup.Children.Add(new ToggleButton
        {
            Style = (Style)FindResource("ModeSegmentToggleStyle"),
            Content = CreateSegmentText("SCHED"),
            Tag = ModeTagSched
        });

        ModeButtonsPanel.Children.Add(toggleGroup);

        foreach (FrameworkElement element in EnumerateModeSegments())
        {
            if (element is RadioButton segment)
            {
                segment.Checked += ModeSegment_Checked;
            }
            else if (element is ToggleButton toggle)
            {
                toggle.Click += ModeToggle_Click;
            }

            ApplyModeSegmentAutomationId(element);
        }

        _rebuildingModeButtons = false;
        UpdateModeButtonsFromState();
    }

    /// <summary>遍历模式行里的所有段（分组容器里的一层），分隔线也会返回，由调用处按类型忽略。</summary>
    private IEnumerable<FrameworkElement> EnumerateModeSegments()
    {
        foreach (object child in ModeButtonsPanel.Children)
        {
            if (child is Panel panel)
            {
                foreach (object grandChild in panel.Children)
                {
                    if (grandChild is FrameworkElement element)
                    {
                        yield return element;
                    }
                }
            }
            else if (child is FrameworkElement element)
            {
                yield return element;
            }
        }
    }

    private Border CreateModeDivider(Thickness margin) => new()
    {
        Width = 1,
        Height = 16,
        Background = (Brush)FindResource("DividerBrush"),
        Margin = margin,
        VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>只加自动化标识，外观和行为都不变。</summary>
    private static void ApplyModeSegmentAutomationId(FrameworkElement element)
    {
        if (element.Tag is not string automationTag)
        {
            return;
        }

        if (automationTag.StartsWith(ModeTagSlot, StringComparison.Ordinal) &&
            int.TryParse(automationTag[ModeTagSlot.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int autoSlot))
        {
            AutomationProperties.SetAutomationId(element, "ModeSlot" + autoSlot.ToString(CultureInfo.InvariantCulture));
        }
        else if (automationTag.StartsWith(ModeTagGear, StringComparison.Ordinal) &&
                 int.TryParse(automationTag[ModeTagGear.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int autoGear))
        {
            AutomationProperties.SetAutomationId(element, "ModeGear" + autoGear.ToString(CultureInfo.InvariantCulture));
        }
        else if (automationTag == ModeTagManual)
        {
            AutomationProperties.SetAutomationId(element, "ModeManual");
        }
        else if (automationTag == ModeTagAuto)
        {
            AutomationProperties.SetAutomationId(element, "ModeAuto");
        }
        else if (automationTag == ModeTagSched)
        {
            AutomationProperties.SetAutomationId(element, "ModeSched");
        }
    }

    /// <summary>设备当前的基础对应模式行里的哪一段：槽位；挡位只有设备报了 gear 才算；其余是 MANUAL。</summary>
    private static string GetBaseTag(CoolerDeviceState state) =>
        state.IsManual
            ? (state.GearNumber > 0
                ? ModeTagGear + state.GearNumber.ToString(CultureInfo.InvariantCulture)
                : ModeTagManual)
            : ModeTagSlot + state.SlotNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// 电脑记忆中的基础对应模式行里的哪一段（离线/暂停时点亮用，计划 1.6）：
    /// Slot → slot n、Gear → gear n、Manual → manual。没有电脑记录时退回当前设备帧
    /// （暂停期间设备仍发 #STATE，这样显示与在线一致，不会整段熄灭）；离线且无状态时不点亮。
    /// </summary>
    private string? GetComputerBaseTag() =>
        _computerBase is { } recorded
            ? recorded.Manual
                ? (recorded.GearNumber > 0
                    ? ModeTagGear + recorded.GearNumber.ToString(CultureInfo.InvariantCulture)
                    : ModeTagManual)
                : ModeTagSlot + recorded.SlotNumber.ToString(CultureInfo.InvariantCulture)
            : _offlineBaseTag ?? (_deviceState is { } state ? GetBaseTag(state) : null);

    /// <summary>时间表目标对应模式行里的哪一段。</summary>
    private static string? GetTakeoverTargetTag(ScheduleEntry entry)
    {
        if (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number))
        {
            return null;
        }

        return kind == ScheduleTargetKind.Slot
            ? ModeTagSlot + number.ToString(CultureInfo.InvariantCulture)
            : ModeTagGear + number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 点击 AUTO 后先按“即将生效”显示：AUTO 段、SCHED+ 和智能风速行用这个值，
    /// 设备回显匹配或 3 秒超时后清掉，回到以设备上报为准；暂停、断开、对账时不使用。
    /// </summary>
    private bool? EffectiveSmartOverride =>
        !_isPaused &&
        _isEnhanced &&
        _serialClient.State == ConnectionState.Connected &&
        _deviceState is not null &&
        _smartVisualOverride is bool overrideValue &&
        DateTime.Now < _smartVisualOverrideUntil
            ? overrideValue
            : null;

    private void BeginSmartOverride(bool enabled)
    {
        if (!_isPaused && _isEnhanced && _serialClient.State == ConnectionState.Connected && _deviceState is not null)
        {
            _smartVisualOverride = enabled;
            _smartVisualOverrideUntil = DateTime.Now.AddSeconds(3);
        }
    }

    private void ClearSmartOverride()
    {
        _smartVisualOverride = null;
        _smartVisualOverrideUntil = DateTime.MinValue;
    }

    /// <summary>界面上的智能是否生效：优先用点击后的“即将生效”值，否则看设备上报。</summary>
    private bool IsSmartActiveForUi(CoolerDeviceState state) => EffectiveSmartOverride ?? IsSmartActive(state);

    /// <summary>设备基础是否可作界面依据（计划 1.6）：已连接、握手通过且没有暂停推送。</summary>
    private bool IsDeviceAuthoritative =>
        _isEnhanced &&
        _serialClient.State == ConnectionState.Connected &&
        !_isPaused;

    /// <summary>
    /// AUTO 段是否点亮：设备为实时依据时按设备上报（含点击后的“即将生效”值）；
    /// 接管中（含离线/暂停保留的接管记忆）按该时段三态解析出的有效值——与智能页开关一致；
    /// 其余（离线/暂停/从未连接且不在接管）按全局 Smart.Enabled（计划 1.6）。
    /// </summary>
    private bool IsAutoSegmentLit =>
        IsDeviceAuthoritative && _deviceState is { } state
            ? IsSmartActiveForUi(state)
            : _scheduleOccurrence is { } current
                ? ResolveScheduleSmart(current.Entry)
                : Smart.Enabled;

    /// <summary>
    /// 按设备上报点亮：基础段只亮一个，接管中改亮该时段的目标；AUTO、SCHED 各自独立；
    /// 接管中整行换成橘色系。设备不是实时依据（离线/暂停）时改按电脑记忆的基础点亮，
    /// 这样离线点的选择不会被下一帧 #STATE 弹回（计划 1.6）。
    /// </summary>
    private void UpdateModeButtonsFromState()
    {
        bool authoritative = IsDeviceAuthoritative;
        CoolerDeviceState? state = authoritative ? _deviceState : null;
        bool takeover = IsScheduleTakeoverActive;
        string? activeTag = takeover && _scheduleOccurrence is { } current
            ? GetTakeoverTargetTag(current.Entry)
            : state is null ? GetComputerBaseTag() : GetBaseTag(state);

        _rebuildingModeButtons = true;
        foreach (FrameworkElement element in EnumerateModeSegments())
        {
            if (element is RadioButton segment)
            {
                segment.IsChecked = string.Equals(segment.Tag as string, activeTag, StringComparison.Ordinal);
            }
            else if (element is ToggleButton toggle)
            {
                if (string.Equals(toggle.Tag as string, ModeTagAuto, StringComparison.Ordinal))
                {
                    toggle.IsChecked = IsAutoSegmentLit;
                    // 接管中（含离线/暂停保留的接管记忆）AUTO 显示该时段的有效智能，提示写清三态语义；
                    // 其余离线/暂停按全局开关点亮（仍可点击修改），提示写明何时下发
                    SetSegmentToolTip(toggle, takeover
                        ? "该时段的智能三态：继承/强制开/强制关；全局开关只编辑全局值"
                        : state is null
                            ? _isPaused
                                ? (Smart.Enabled
                                    ? "全局智能已开启，恢复推送后生效"
                                    : "智能调节已关闭；恢复推送后可开启")
                                : (Smart.Enabled
                                    ? "全局智能已开启，连接设备后生效"
                                    : "智能调节已关闭；连接设备后可开启")
                            : "智能调节开关，与智能调节页的开关是同一个");
                }
                else if (string.Equals(toggle.Tag as string, ModeTagSched, StringComparison.Ordinal))
                {
                    toggle.IsChecked = takeover;
                    // 总开关关闭时 SCHED 段置灰；置灰状态下也要能悬停看到原因
                    toggle.IsEnabled = _library.ScheduleMasterEnabled;
                    ToolTipService.SetShowOnDisabled(toggle, true);
                    SetSegmentToolTip(toggle, _library.ScheduleMasterEnabled
                        ? (takeover ? GetSchedTakeoverToolTip() : GetSchedIdleToolTip())
                        : "时间表总开关已关闭，请到时间表页开启");
                }
            }
        }

        _rebuildingModeButtons = false;

        // 接管中整行换成橘色系；切换主题后由 ThemeToggleButton_Click 重新套一次
        if (takeover != _modeRowTakeoverPalette)
        {
            _modeRowTakeoverPalette = takeover;
            ApplyModeRowPalette();
        }
    }

    private static void SetSegmentToolTip(FrameworkElement element, string toolTip)
    {
        if (!string.Equals(element.ToolTip as string, toolTip, StringComparison.Ordinal))
        {
            element.ToolTip = toolTip;
        }
    }

    private string GetSchedTakeoverToolTip() =>
        _scheduleOccurrence is { } current
            ? $"时间表接管中：{current.Entry.WindowText} → {ScheduleTarget.Describe(current.Entry.Target, _library)}。再点一下结束接管，本时段不再接管"
            : "时间表接管中：再点一下结束接管，本时段不再接管";

    /// <summary>SCHED 没点亮时提示下一时段几点开始；总开关关闭时说明不能接管。</summary>
    private string GetSchedIdleToolTip()
    {
        if (!_library.ScheduleMasterEnabled)
        {
            return "时间表总开关已关闭，请到时间表页开启";
        }

        SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, masterEnabled: true);
        ScheduleOccurrence? next = plan.GetNext(DateTime.Now, yieldedKeys: _scheduleYieldKeys);
        return next is null
            ? "交给时间表接管：当前没有启用的时段"
            : $"交给时间表接管：下一时段 {ScheduleService.FormatRelative(next.Start, DateTime.Now)} 开始（{ScheduleService.FormatOccurrenceWindow(next.Start, next.End)}）";
    }

    /// <summary>模式行配色：常规蓝色系，时间表接管中整行换成橘色系。用面板级资源覆盖，样式不用改。</summary>
    private void ApplyModeRowPalette()
    {
        ResourceDictionary resources = ModeButtonsPanel.Resources;
        for (int i = 0; i < ModeRowBrushKeys.Length; i++)
        {
            if (_modeRowTakeoverPalette)
            {
                resources[ModeRowBrushKeys[i]] = FindResource(ModeRowTakeoverBrushKeys[i]);
            }
            else
            {
                resources.Remove(ModeRowBrushKeys[i]);
            }
        }
    }

    private async void ModeSegment_Checked(object sender, RoutedEventArgs e)
    {
        if (_rebuildingModeButtons || _isInitializing)
        {
            return;
        }

        if (_noiseCalibrationRunning || (sender as FrameworkElement)?.Tag is not string tag)
        {
            UpdateModeButtonsFromState();
            return;
        }

        bool ok;
        if (tag == ModeTagManual)
        {
            ok = await SwitchToManualAsync("软件操作");
        }
        else if (tag.StartsWith(ModeTagSlot, StringComparison.Ordinal) &&
                 int.TryParse(tag[ModeTagSlot.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot))
        {
            ok = await SwitchToSlotAsync(slot, "软件操作");
        }
        else if (tag.StartsWith(ModeTagGear, StringComparison.Ordinal) &&
                 int.TryParse(tag[ModeTagGear.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gearNo))
        {
            ok = _library.Gears.FirstOrDefault(g => g.No == gearNo) is { } gear && await SwitchToGearAsync(gear, "软件操作");
        }
        else
        {
            ok = false;
        }

        if (!ok)
        {
            // 没有切换成功（或被接管锁定）就按设备上报点回去
            UpdateModeButtonsFromState();
        }
    }

    private async void ModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_rebuildingModeButtons || _isInitializing || (sender as FrameworkElement)?.Tag is not string tag)
        {
            return;
        }

        if (_noiseCalibrationRunning)
        {
            UpdateModeButtonsFromState();
            return;
        }

        if (tag == ModeTagAuto)
        {
            // AUTO 已点亮时再点等于关闭智能；点亮跟随实际的智能开关（接管中是该时段的，否则是全局的）
            bool smartOn = IsScheduleTakeoverActive && _scheduleOccurrence is { } current
                ? ResolveScheduleSmart(current.Entry)
                : Smart.Enabled;
            await SetSmartEnabledAsync(!smartOn, "软件操作");
        }
        else if (tag == ModeTagSched)
        {
            await ToggleScheduleTakeoverAsync("软件操作");
        }

        UpdateModeButtonsFromState();
    }

    // === 统一的切换入口：基础、智能开关、时间表接管都只从这里发命令，后面的页面都调用它们 ===

    /// <summary>能改设备基础的前提：已连接、握手通过、有设备状态，且不在校准。</summary>
    private bool CanChangeBase() =>
        !_noiseCalibrationRunning &&
        _serialClient.State == ConnectionState.Connected &&
        _isEnhanced &&
        _deviceState is not null;

    /// <summary>此刻能否真的把基础命令发给设备：已连接且没有暂停推送（暂停时固件拒收 #MODE/#BASE）。</summary>
    private bool CanSendBaseCommand() => CanChangeBase() && !_isPaused;

    /// <summary>
    /// 离线/暂停时把基础记为待应用（计划 1.6）：持久化到 config.json，重连/恢复推送后
    /// 由 ReconcileComputerBaseAsync 按这条记录下发；界面保持选中并暗显。
    /// </summary>
    private void RecordPendingBase(ComputerBase record, string description, string source)
    {
        SetComputerBase(record);
        // 计划 1.3：离线/暂停点基础段后，预设条/智能条按新的电脑记忆立即重算目标，不等下一次采样
        UpdateSpeedBars();
        AppendLog(
            LogLevel.Info,
            $"{source}：{description}已记为待应用，连接或恢复推送后下发（{record.Command}）");
        ShowNotice("已记为待应用，连接或恢复推送后下发", ToastTone.Info, "pending-base", writeLog: false, source: "模式");
    }

    /// <summary>电脑记忆中的时间表接管；设备上报的 sched 只用来核对，不单独作为“接管中”的依据。</summary>
    private bool IsScheduleTakeoverActive => _scheduleOccurrence is not null;

    /// <summary>
    /// 接管中锁定基础：点基础段、拖基准风速条、应用挡位都不生效，只提示。
    /// v3.3.5：与在线一致——断开/暂停保留的接管记忆同样锁定（整行已变暗），只是命令记为待应用。
    /// </summary>
    private bool BlockBaseChangeByTakeover()
    {
        if (!IsScheduleTakeoverActive)
        {
            return false;
        }

        ShowNotice("当前被时间表接管，点 SCHED 结束接管后再切换", ToastTone.Warning, "takeover-block", source: "时间表");
        return true;
    }

    /// <summary>
    /// 所有会改基础、接管或校准的指令都从这里发出：记下在途条数、时间和命令本身，
    /// 用来把设备对这些指令的回显和设备端按键区分开（E6）。
    /// v3.3.2：暂停推送期间固件拒收 #MODE/#BASE/#SMART/#SCHED/#CAL，这里直接拦下，
    /// 避免把必然失败的命令发出去（恢复时由 TogglePause 的对账路径重新下发）。
    /// </summary>
    private async Task<bool> SendControlCommandAsync(string command, CancellationToken ct = default)
    {
        if (_isPaused)
        {
            AppendLog(LogLevel.Info, $"暂停推送中，控制命令已忽略（{command}）");
            return false;
        }

        _controlCommandsInFlight++;
        _lastControlCommandAt = DateTime.Now;
        _lastControlCommand = command;
        try
        {
            return await _serialClient.SendCommandAsync(command, ct);
        }
        finally
        {
            _controlCommandsInFlight--;
        }
    }

    /// <summary>点槽位段：只换基础（#MODE），智能开关不变。离线/暂停时记为待应用（计划 1.6）。</summary>
    private async Task<bool> SwitchToSlotAsync(int slotNumber, string source)
    {
        if (_noiseCalibrationRunning || BlockBaseChangeByTakeover())
        {
            return false;
        }

        if (slotNumber < 1 || slotNumber > _library.Slots.Count)
        {
            return false;
        }

        string name = _library.Slots[slotNumber - 1].Name;
        if (!CanSendBaseCommand())
        {
            RecordPendingBase(ComputerBase.ForSlot(slotNumber), $"SLOT {slotNumber}/{_library.Slots.Count}（{name}）", source);
            return true;
        }

        bool ok = await SendControlCommandAsync("#MODE " + slotNumber.ToString(CultureInfo.InvariantCulture));
        if (ok)
        {
            // 重连对账按这条记录恢复电脑端基础（20.2：不采纳设备离线时的改动）
            SetComputerBase(ComputerBase.ForSlot(slotNumber));
        }

        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok
                ? $"{source}：基础切换到 SLOT {slotNumber}/{_library.Slots.Count}（{name}），智能开关不变"
                : $"{source}：切换到 SLOT {slotNumber}（{name}）失败");
        return ok;
    }

    /// <summary>
    /// 点 MANUAL 段：发 #MODE M。设备从槽位进入手动时保持当前风速；智能开着时取该槽位曲线在当前温度下的值，
    /// 保证输出不跳。从挡位进入只清掉挡位标记，风速不变。离线/暂停时记为待应用（计划 1.6）。
    /// </summary>
    private async Task<bool> SwitchToManualAsync(string source)
    {
        if (_noiseCalibrationRunning || BlockBaseChangeByTakeover())
        {
            return false;
        }

        // 固件 enterManual：从槽位/挡位进入时 manualDuty = 当时的实际输出；已是自由手动时保留原 manualDuty。
        // 按这个值记录，重连时恢复的是点击时的风速，而不是 0 占位或智能的瞬时输出。
        // 离线且没有设备状态时用“只切手动”（#MODE M），不要写死 0%。
        ComputerBase record = _deviceState switch
        {
            { IsManual: true, GearNumber: 0 } current => ComputerBase.ForManual(current.ManualDuty),
            { } current => ComputerBase.ForManual(current.Duty),
            _ => ComputerBase.ForManualMode()
        };

        if (!CanSendBaseCommand())
        {
            RecordPendingBase(record, "基础切换 MANUAL", source);
            return true;
        }

        bool ok = await SendControlCommandAsync("#MODE M");
        if (ok)
        {
            SetComputerBase(record);
        }

        AppendLog(ok ? LogLevel.Info : LogLevel.Warning, ok ? $"{source}：基础切换到 MANUAL，智能开关不变" : $"{source}：切换到 MANUAL 失败");
        return ok;
    }

    /// <summary>点挡位段或曲线页的“应用”：发 #BASE 序号 风速。智能开着也能用，输出仍由智能决定。
    /// 离线/暂停时记为待应用（计划 1.6）。</summary>
    private async Task<bool> SwitchToGearAsync(GearProfile gear, string source)
    {
        if (_noiseCalibrationRunning || BlockBaseChangeByTakeover())
        {
            return false;
        }

        if (!CanSendBaseCommand())
        {
            RecordPendingBase(
                ComputerBase.ForGear(gear.No, gear.DutyPercent),
                $"GEAR {gear.No}（{gear.Name} · {gear.DutyPercent}%）",
                source);
            return true;
        }

        string duty = gear.DutyPercent.ToString(CultureInfo.InvariantCulture);
        bool ok = await SendControlCommandAsync($"#BASE {gear.No.ToString(CultureInfo.InvariantCulture)} {duty}");
        if (ok)
        {
            SetComputerBase(ComputerBase.ForGear(gear.No, gear.DutyPercent));
        }
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok
                ? $"{source}：基础切换到 GEAR {gear.No}（{gear.Name} · {gear.DutyPercent}% · {gear.Rpm:N0} RPM），智能开关不变"
                : $"{source}：应用 GEAR {gear.No}（{gear.Name}）失败");
        return ok;
    }

    /// <summary>
    /// 改手动基准风速：智能开着时发 #BASE 0 风速（基础变成 MANUAL，输出仍由智能决定），
    /// 否则发 #DUTY 风速，和原来一样立即生效。
    /// </summary>
    private async Task<bool> SetManualDutyAsync(int duty, string source)
    {
        duty = Math.Clamp(duty, 0, 100);
        if (_noiseCalibrationRunning || !CanChangeBase() || BlockBaseChangeByTakeover())
        {
            return false;
        }

        string value = duty.ToString(CultureInfo.InvariantCulture);
        bool smartOn = _deviceState is { SmartOn: true };
        bool ok = await SendControlCommandAsync(smartOn ? $"#BASE 0 {value}" : $"#DUTY {value}");
        if (ok)
        {
            // 用户自己改了基准，让智能调节在下一拍按新基准重新计算
            _lastSmartSentDuty = null;
            SetComputerBase(ComputerBase.ForManual(duty));
            AppendLog(LogLevel.Info, smartOn ? $"{source}：MANUAL 基准改为 {duty}%（智能调节继续）" : $"{source}：MANUAL 风速改为 {duty}%");
        }

        return ok;
    }

    /// <summary>
    /// 记下预设风速（v3.3.2）：在线改基准由 <see cref="SetComputerBase"/> 顺带写入；
    /// 断开连接时拖预设条走这里直接写 config.json，并标记 pending——重连时由
    /// ReconcileAdvancedControlsAsync 按它和设备对账，期间设备状态不覆盖滑杆。
    /// </summary>
    private void SaveManualPresetDuty(int duty, bool pending)
    {
        duty = Math.Clamp(duty, 0, 100);
        if (pending)
        {
            _manualPresetSyncPending = true;
        }

        if (_settings.ManualPresetDutyPercent == duty)
        {
            return;
        }

        _settings.ManualPresetDutyPercent = duty;
        SettingsStore.Save(_settings);
    }

    /// <summary>发 #SMART 1，并让引擎从设备当前输出限速续算（设备会把直控值设为当前输出，保持到第一条 #DUTY）。</summary>
    private async Task<bool> SendSmartOnAsync()
    {
        bool ok = await SendControlCommandAsync("#SMART 1");
        if (ok)
        {
            _lastSmartSentDuty = null;
            _lastSmartDecision = null;
            _smartEngine.ResumeFrom(_deviceState?.Duty ?? 0, SamplePeriodSeconds);
        }

        return ok;
    }

    /// <summary>接管结束或重连后让智能调节接着跑：reason 写明是什么触发的（连接对账、设备端操作…）。</summary>
    private async Task ResumeSmartAfterTakeoverAsync(string reason)
    {
        bool ok = await SendSmartOnAsync();
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok ? $"智能调节：{reason}，已恢复运行（#SMART 1）" : $"智能调节：{reason}，恢复失败");
    }

    /// <summary>
    /// 时段的有效智能开关：设备临时 ssmart 覆盖（只在当前 occurrence 且键匹配时）> 时段三态 > 全局。
    /// 三态里 Inherit 用全局 Smart.Enabled；ForceOn/ForceOff 覆盖全局。
    /// </summary>
    private bool ResolveScheduleSmart(ScheduleEntry entry)
    {
        if (_scheduleSmartOverride is bool over &&
            _scheduleOccurrence is { } current &&
            ReferenceEquals(current.Entry, entry) &&
            string.Equals(_scheduleSmartOverrideKey, current.Key, StringComparison.Ordinal))
        {
            return over;
        }

        return entry.SmartMode switch
        {
            ScheduleSmartMode.ForceOn => true,
            ScheduleSmartMode.ForceOff => false,
            _ => Smart.Enabled
        };
    }

    /// <summary>清掉设备临时 ssmart：进入/退出接管、换时段、重启、撤销失败时调用。</summary>
    private void ClearScheduleSmartOverride()
    {
        _scheduleSmartOverride = null;
        _scheduleSmartOverrideKey = null;
    }

    /// <summary>
    /// 临时 ssmart 是否仍绑定当前接管中的 occurrence。条目被编辑（三态/目标/星期/时间）后
    /// <see cref="ScheduleOccurrence.Key"/> 变了，覆盖随之失效——不能只看 <c>_scheduleSmartOverride.HasValue</c>。
    /// </summary>
    private bool HasActiveScheduleSmartOverride =>
        _scheduleSmartOverride.HasValue &&
        _scheduleOccurrence is { } current &&
        string.Equals(_scheduleSmartOverrideKey, current.Key, StringComparison.Ordinal);

    /// <summary>条目/时段被编辑后丢弃已失效的临时覆盖，避免横幅和 Inherit 判据继续把它当有效。</summary>
    private void DropStaleScheduleSmartOverride()
    {
        if (_scheduleSmartOverride.HasValue && !HasActiveScheduleSmartOverride)
        {
            ClearScheduleSmartOverride();
        }
    }

    /// <summary>当前 occurrence 的有效智能（用于 SCHED+、请求处理和 #SSTATE）。</summary>
    private bool CurrentScheduleSmart =>
        _scheduleOccurrence is { } current && ResolveScheduleSmart(current.Entry);

    /// <summary>
    /// PC 计算设备 OLED 时钟要画的时间表状态（协议 v4 的 sstate）：
    /// off = 总开关关；active = 正在接管或设备已 sched=1；yielded = 当前时段已让出；idle = 其余（含待应用）。
    /// </summary>
    private DeviceScheduleState ResolveScheduleDisplayState()
    {
        bool master = _library.ScheduleMasterEnabled;
        if (!master)
        {
            return DeviceScheduleState.Off;
        }

        if (IsScheduleTakeoverActive || _deviceState is { SchedOn: true })
        {
            return DeviceScheduleState.Active;
        }

        SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, master);
        if (plan.GetRawActive(DateTime.Now) is not { } rawActive)
        {
            return DeviceScheduleState.Idle;
        }

        return _scheduleYieldKeys.Contains(ScheduleYieldKey(rawActive.Entry, rawActive.Start))
            ? DeviceScheduleState.Yielded
            : DeviceScheduleState.Idle;
    }

    /// <summary>
    /// 把 PC 计算的 sstate 下发给 v4 设备（#SSTATE），内容不变不重发。
    /// v3 降级固件没有这条命令，直接跳过；连接建立后由对账路径主动补一次。
    /// </summary>
    private async Task SyncScheduleDisplayStateAsync()
    {
        if (_serialClient.State != ConnectionState.Connected ||
            !_isEnhanced ||
            !_serialClient.SupportsFirmwareV4)
        {
            return;
        }

        // 失败后先等几秒再试：不能每个状态帧都重发一条会被 NAK 的命令
        if (DateTime.Now < _scheduleDisplayRetryAfter)
        {
            return;
        }

        DeviceScheduleState state = ResolveScheduleDisplayState();
        bool master = _library.ScheduleMasterEnabled;
        string signature = $"{(int)state}|{(master ? 1 : 0)}";
        if (string.Equals(signature, _lastScheduleDisplaySignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastScheduleDisplaySignature = signature;
        if (!await _serialClient.SendScheduleStateAsync(state, master))
        {
            // 失败允许稍后重试（带退避）
            _lastScheduleDisplaySignature = null;
            _scheduleDisplayRetryAfter = DateTime.Now.AddSeconds(3);
            AppendLog(LogLevel.Warning, "设备时间表时钟状态（#SSTATE）下发失败，3 秒后重试");
        }
    }

    /// <summary>
    /// 切 AUTO（模式行的 AUTO 段和智能页的开关是同一个开关）。
    /// v4：这里永远只改全局 Smart.Enabled，不再把开关写进时间表条目。
    /// 接管中是否真正运行由“时间表三态 > 全局”合成：Inherit 时重发 #SCHED 让设备跟上；ForceOn/ForceOff 时
    /// 全局开关被该时段覆盖，只记录日志并按有效状态显示。
    /// </summary>
    private async Task SetSmartEnabledAsync(bool enabled, string source)
    {
        if (_noiseCalibrationRunning)
        {
            // 校准期间不允许切换智能调节，避免与阶梯下发互相抢控制权
            SyncSmartEnabledCheckBox();
            return;
        }

        ScheduleOccurrence? takeover = IsScheduleTakeoverActive ? _scheduleOccurrence : null;
        bool previousGlobal = Smart.Enabled;
        bool globalChanged = previousGlobal != enabled;
        if (globalChanged)
        {
            Smart.Enabled = enabled;
            // 开关切换后旧目标没有本拍决策作依据（评审 finding 5）：清掉，先按实际值显示
            _smartTargetDuty = null;
            SaveLibraryLight();
            AppendLog(
                LogLevel.Info,
                enabled
                    ? $"{source}：全局智能已开启（目标 {Smart.TargetTemperatureC}°C · {Smart.StrategyText}）"
                    : $"{source}：全局智能已关闭，设备回到基础");
        }

        // 暂停推送时固件拒收 #SMART，等同离线：只改全局开关并保存，恢复推送/重连时由对账补 #SMART 1（计划 1.6）
        bool connected = _serialClient.State == ConnectionState.Connected && _isEnhanced && !_isPaused;
        bool ok = true;

        if (takeover is { } occurrence)
        {
            if (occurrence.Entry.SmartMode == ScheduleSmartMode.Inherit && !HasActiveScheduleSmartOverride)
            {
                // 继承：有效开关随全局变化，重发当前 #SCHED（末位用新的有效值），设备才跟着换
                BeginSmartOverride(enabled);
                SyncSmartEnabledCheckBox();
                UpdateModeButtonsFromState();
                UpdateSmartUi();
                if (connected)
                {
                    _lastSmartSentDuty = null;
                    if (enabled)
                    {
                        _smartEngine.Reset();
                    }

                    ok = await EnterScheduleTakeoverAsync(occurrence, source);
                }

                if (!ok)
                {
                    Smart.Enabled = previousGlobal;
                    SaveLibraryLight();
                    ClearSmartOverride();
                    AppendLog(LogLevel.Warning, $"{source}：时间表重发失败，全局智能开关已回滚");
                    ShowNotice("切换智能失败，智能开关已回滚", ToastTone.Warning, "smart-toggle-fail", source: "智能调节");
                }
                else if (globalChanged)
                {
                    if (connected)
                    {
                        ShowNotice(enabled ? "已开启全局智能，本时段继承生效" : "已关闭全局智能，本时段继承生效", ToastTone.Success, "smart-toggle", source: "智能调节");
                    }
                    else
                    {
                        NotifySmartPending(source);
                    }
                }
            }
            else
            {
                // 强制开/关（含设备临时 ssmart）：本时段覆盖全局，改全局不会改变当前输出，只记录说明
                string forcedText = HasActiveScheduleSmartOverride
                    ? (CurrentScheduleSmart ? "临时开" : "临时关")
                    : occurrence.Entry.SmartMode == ScheduleSmartMode.ForceOn ? "强制开" : "强制关";
                AppendLog(
                    LogLevel.Info,
                    connected
                        ? $"{source}：本时段智能为“{forcedText}”，全局智能开关已{(enabled ? "开启" : "关闭")}但被该时段覆盖，当前仍按强制值运行"
                        : $"{source}：本时段智能为“{forcedText}”，全局智能开关已{(enabled ? "开启" : "关闭")}，已记为待应用，连接或恢复推送后按该时段生效");
                if (globalChanged)
                {
                    if (connected)
                    {
                        ShowNotice($"本时段{forcedText}，全局开关被覆盖", ToastTone.Info, "smart-forced", source: "智能调节");
                    }
                    else
                    {
                        NotifySmartPending(source);
                    }
                }
            }
        }
        else
        {
            if (!globalChanged)
            {
                SyncSmartEnabledCheckBox();
                UpdateSmartUi();
                return;
            }

            // 点击后立刻按“即将生效”的状态点亮 AUTO、展开或收起智能风速行，不等 #SMART 的应答
            BeginSmartOverride(enabled);
            SyncSmartEnabledCheckBox();
            UpdateModeButtonsFromState();
            UpdateSmartUi();
            RefreshTray();

            if (connected)
            {
                if (enabled)
                {
                    _smartEngine.Reset();
                    ok = await SendSmartOnAsync();
                }
                else
                {
                    ok = await SendControlCommandAsync("#SMART 0");
                    _lastSmartSentDuty = null;
                }
            }

            if (ok)
            {
                if (connected)
                {
                    ShowNotice(enabled ? "已开启智能调节" : "已关闭智能调节", ToastTone.Success, "smart-toggle", source: "智能调节");
                }
                else
                {
                    NotifySmartPending(source);
                }
            }
            else
            {
                // 发送失败：全局开关回滚到设备实际状态并保存，避免“开关开着但 AUTO 不亮”的错误状态
                bool actual = _deviceState is { } failedState ? failedState.SmartOn : previousGlobal;
                Smart.Enabled = actual;
                SaveLibraryLight();
                ClearSmartOverride();
                ShowNotice("切换智能失败，智能开关已按设备实际状态显示", ToastTone.Warning, "smart-toggle-fail", source: "智能调节");
            }
        }

        SyncSmartEnabledCheckBox();
        UpdateModeButtonsFromState();
        UpdateCurveRow();
        UpdateSmartUi();
        RefreshTray();
    }

    /// <summary>
    /// 离线/暂停下改智能开关只写电脑记忆：与 SLOT/MANUAL/GEAR 的待应用语义一致（计划 1.6），
    /// 真正下发由重连 / ReconcileAfterReconnectAsync 的 #SMART 1 负责。
    /// </summary>
    private void NotifySmartPending(string source)
    {
        AppendLog(
            LogLevel.Info,
            $"{source}：全局智能开关已记为待应用（{(Smart.Enabled ? "开" : "关")}），连接或恢复推送后按电脑状态下发");
        ShowNotice("已记为待应用，连接或恢复推送后下发", ToastTone.Info, "pending-smart", writeLog: false, source: "智能调节");
    }

    /// <summary>
    /// 改某个时段的智能三态并写入时间表（v4）：接管中当前时段立即重发 #SCHED，其它时段只准备以后的配置。
    /// 不再复制全局配置，也不再写该时段的完整策略——时段只保留 Inherit/ForceOn/ForceOff。
    /// </summary>
    private async Task SetScheduleEntrySmartModeAsync(ScheduleEntry entry, ScheduleSmartMode mode, string source)
    {
        if (entry.SmartMode == mode)
        {
            return;
        }

        ScheduleSmartMode previous = entry.SmartMode;
        entry.SmartMode = mode;
        SaveLibraryLight();
        AppendLog(
            LogLevel.Info,
            $"{source}：时间表时段 {entry.WindowText} 的智能已改为“{ScheduleSmartInfo.DisplayName(mode)}”，已写入时间表");

        bool current = IsScheduleTakeoverActive && ReferenceEquals(_scheduleOccurrence?.Entry, entry);
        if (current)
        {
            // 用户在电脑上显式改当前条目的三态：条目存储值优先，丢弃设备端临时 ssmart
            ClearScheduleSmartOverride();
        }

        bool effective = ResolveScheduleSmart(entry);
        if (current)
        {
            // 接管中：立刻按“即将生效”的有效开关切换 AUTO / SCHED+ 和智能风速行，不等 #SCHED 的应答
            BeginSmartOverride(effective);
            SyncSmartEnabledCheckBox();
            UpdateModeButtonsFromState();
            UpdateSmartUi();
            UpdateScheduleUi();
            RefreshTray();
        }

        // 接管中改当前条目：实时连接就重发 #SCHED；暂停/未连接走 Enter 的 localOnly 分支，
        // 只刷新待接管记录（返回 true），不会因为“发不出去”把三态回滚成失败。
        if (current && _scheduleOccurrence is { } occurrence)
        {
            bool ok = await EnterScheduleTakeoverAsync(occurrence, source, localOnly: true);
            if (!ok)
            {
                // 重发失败：三态回滚到改之前，避免界面停在失败值
                entry.SmartMode = previous;
                SaveLibraryLight();
                if (ReferenceEquals(_pendingScheduleEntry, entry))
                {
                    ClearPendingScheduleEntry();
                }

                ClearSmartOverride();
                ShowNotice("该时段的智能模式下发失败，已回滚", ToastTone.Warning, "period-smart-fail", source: "时间表");
                SyncSmartEnabledCheckBox();
                UpdateModeButtonsFromState();
                UpdateSmartUi();
                UpdateScheduleUi();
                RefreshTray();
                return;
            }
        }

        // 接管中的那一条改完要提示；其它时段只是在准备以后的配置，行上的控件本身就是反馈
        if (current)
        {
            ShowNotice(
                effective ? "本时段智能已开启，已写入时间表" : "本时段智能已关闭，已写入时间表",
                ToastTone.Success,
                "period-smart",
                source: "时间表");
        }

        SyncSmartEnabledCheckBox();
        UpdateModeButtonsFromState();
        UpdateSmartUi();
        UpdateScheduleUi();
    }

    /// <summary>让智能页的开关跟上有效的智能开关（接管中是三态解析结果，否则是全局的）。</summary>
    private void SyncSmartEnabledCheckBox()
    {
        if (SmartEnabledCheckBox is null)
        {
            return;
        }

        bool current = IsScheduleTakeoverActive && _scheduleOccurrence is { } occurrence
            ? ResolveScheduleSmart(occurrence.Entry)
            : Smart.Enabled;
        bool previous = _smartUiLoading;
        _smartUiLoading = true;
        SmartEnabledCheckBox.IsChecked = current;
        _smartUiLoading = previous;
    }

    /// <summary>
    /// 点 SCHED：没在接管且当前有生效时段就交给时间表；已在接管就结束接管并回到接管前的状态，
    /// 本时段不再接管；没有生效时段时提示。让出后再点可以重新交给时间表。
    /// </summary>
    private async Task ToggleScheduleTakeoverAsync(string source, bool deviceOrigin = false)
    {
        if (_noiseCalibrationRunning)
        {
            return;
        }

        if (!_library.ScheduleMasterEnabled)
        {
            AppendLog(LogLevel.Info, $"{source}：时间表总开关已关闭，短按无操作");
            ShowNotice(
                deviceOrigin ? "时间表总开关已关闭；设备端短按无操作，请长按时间表键开启" : "时间表总开关已关闭，请到时间表页开启",
                ToastTone.Warning,
                "sched-master-off",
                source: deviceOrigin ? "设备端" : "时间表",
                deviceOrigin: deviceOrigin,
                writeLog: !deviceOrigin);
            return;
        }

        if (IsScheduleTakeoverActive)
        {
            AppendLog(LogLevel.Info, $"{source}：结束时间表接管，本时段不再接管");
            // 暂停/离线时 10 秒评估可能还没把跨过边界的过期记忆换掉：这时让出键要记在当前窗口上，
            // 否则只让出已结束的旧窗口，恢复推送/重连后当前窗口又会被接管。
            if (!IsSpeedFlowLive &&
                _scheduleOccurrence is { } shown &&
                GetScheduleCandidate(DateTime.Now, includeYielded: true) is { } currentNow &&
                !string.Equals(ScheduleYieldKey(shown), ScheduleYieldKey(currentNow), StringComparison.Ordinal))
            {
                AddScheduleYieldKey(ScheduleYieldKey(currentNow));
            }

            ShowNotice(
                deviceOrigin
                    ? "设备端：已退出时间表接管，本时段记让出"
                    : IsSpeedFlowLive
                        ? "已退出时间表模式"
                        : "已退出，恢复后按电脑状态对账",
                ToastTone.Warning,
                "sched-exit",
                source: deviceOrigin ? "设备端" : "时间表",
                deviceOrigin: deviceOrigin,
                writeLog: !deviceOrigin);
            await ExitScheduleTakeoverAsync(source, yieldPeriod: true);
            UpdateModeButtonsFromState();
            return;
        }

        // 让出后再点 SCHED：这一窗口重新交给时间表，所以已让出的时段在这里也算候选。
        // 进入不再要求已连接（计划 1.2）：离线/暂停时由 Enter 的 local 分支本地记待接管。
        ScheduleOccurrence? active = GetScheduleCandidate(DateTime.Now) ?? GetScheduleCandidate(DateTime.Now, includeYielded: true);
        if (active is null)
        {
            AppendLog(LogLevel.Info, $"{source}：当前没有生效中的时段，时间表短按无操作");
            ShowNotice(
                deviceOrigin ? "设备端：当前没有生效中的时段，短按无操作" : "当前没有生效中的时段",
                ToastTone.Warning,
                NoPeriodNoticeKey,
                source: deviceOrigin ? "设备端" : "时间表",
                deviceOrigin: deviceOrigin,
                writeLog: !deviceOrigin);
            return;
        }

        RemoveScheduleYieldKey(ScheduleYieldKey(active));
        AppendLog(LogLevel.Info, $"{source}：交给时间表");
        bool entered = await EnterScheduleTakeoverAsync(active, source, localOnly: true);
        if (!entered)
        {
            ShowNotice(
                deviceOrigin ? "设备端：交给时间表失败，详见日志" : "交给时间表失败，详见日志",
                ToastTone.Warning,
                "sched-enter-fail",
                source: deviceOrigin ? "设备端" : "时间表",
                deviceOrigin: deviceOrigin,
                writeLog: !deviceOrigin);
        }

        UpdateModeButtonsFromState();
    }

    /// <summary>
    /// 进入（或重新下发）时间表接管：目标是槽位发 #SCHED s 序号 末位，是挡位发 #SCHED d 风速 末位，
    /// 末位是该时段三态解析出的有效智能开关（继承 = 全局 Smart.Enabled）。
    /// localOnly：点 SCHED 这类用户操作在离线/暂停时允许“本地接管”——只写电脑侧记忆并记待接管，
    /// 不发命令；恢复推送/重连后由 ReconcileAfterReconnectAsync 按窗口重算。
    /// </summary>
    private async Task<bool> EnterScheduleTakeoverAsync(ScheduleOccurrence occurrence, string source, bool localOnly = false)
    {
        // 总开关关闭：所有入口（定时评估、连接对账、暂停恢复、点 SCHED、槽位同步等）都不接管
        if (!_library.ScheduleMasterEnabled)
        {
            return false;
        }

        // 换时段、条目被编辑（三态/目标/星期/时间让 occurrence.Key 变化）都丢弃已失效的临时 ssmart；
        // 同一 occurrence 原样重发时保留那份内存覆盖
        DropStaleScheduleSmartOverride();

        ScheduleEntry entry = occurrence.Entry;
        if (!TryBuildScheduleCommand(entry, out string command, out string description))
        {
            AppendLog(LogLevel.Warning, $"时间表目标无效：{ScheduleTarget.Describe(entry.Target, _library)}");
            return false;
        }

        // 实时 = 已连接 + 握手通过 + 没有暂停推送；离线/暂停时 #SCHED 会被固件或 SendControlCommandAsync 丢弃
        bool live = _serialClient.State == ConnectionState.Connected && _isEnhanced && !_isPaused;
        if (!live && localOnly)
        {
            // 本地接管（计划 1.2）：模式行点亮、记待接管，不发命令。
            // 不调 _smartEngine.ResumeFrom——离线没有设备帧，会把续算起点设成陈旧 Duty；恢复后的真发送路径再续算。
            RemoveScheduleYieldKey(ScheduleYieldKey(occurrence));
            _scheduleOccurrence = occurrence;
            // “已成功下发”标记必须留空：否则 EvaluateScheduleAsync 的同一 occurrence 短路会清掉待接管记录
            _appliedScheduleKey = null;
            _pendingScheduleEntry = entry;
            _pendingScheduleSendFailed = false;
            _scheduleChainActive = true;
            _lastSmartSentDuty = null;
            _lastSmartDecision = null;
            LoadSmartControls();
            UpdateModeButtonsFromState();
            UpdateControlAvailability();
            UpdateCurveRow();
            UpdateSmartUi();
            UpdateScheduleUi();
            AppendLog(
                LogLevel.Info,
                $"{source}：时间表目标 {description} 已记为待接管，连接或恢复推送后下发");
            ShowNotice(
                "已记为待接管，连接或恢复推送后下发",
                ToastTone.Info,
                "sched-pending",
                writeLog: false,
                source: "时间表");
            return true;
        }

        if (!live)
        {
            if (_scheduleOccurrence is null)
            {
                _pendingScheduleEntry = entry;
                _pendingScheduleSendFailed = false;
            }

            AppendLog(
                LogLevel.Info,
                $"{source}：时间表目标 {description} 的设备未连接/未就绪，已记为待接管");
            UpdateScheduleUi();
            return false;
        }

        bool newChain = !_scheduleChainActive;
        bool entering = _scheduleOccurrence is null;
        bool ok = await SendControlCommandAsync(command);
        if (!ok)
        {
            bool alreadyInTakeover = _scheduleOccurrence is not null;
            if (!alreadyInTakeover)
            {
                _pendingScheduleEntry = entry;
                // 设备是连着的，只是命令没下发成功：运行态要写“下发失败”，不能写“设备未连接”
                _pendingScheduleSendFailed = true;
            }

            AppendLog(
                LogLevel.Warning,
                alreadyInTakeover
                    ? $"{source}：时间表重发失败（{description}），设备仍在该时段接管中，已按设备状态显示"
                    : $"{source}：时间表下发失败（{description}），已记为待应用");
            UpdateScheduleUi();
            return false;
        }

        // await 期间总开关可能被关闭：那时 ScheduleMaster_Changed 已经跑完，它退出时
        // _scheduleOccurrence 还是 null、设备也还没回报 sched=1，不会有人再退出。
        // 这里必须把刚建立的接管退掉，否则设备会一直留在 SCHED。
        if (!_library.ScheduleMasterEnabled)
        {
            ClearPendingScheduleEntry();
            AppendLog(LogLevel.Info, $"{source}：时间表下发期间总开关被关闭，结束刚建立的时间表接管（不记让出）");
            await ExitScheduleTakeoverAsync("时间表总开关关闭", yieldPeriod: false);
            return false;
        }

        if (newChain)
        {
            _scheduleChainActive = true;
        }

        // 让出后再进来的情况：这一窗口重新算数
        RemoveScheduleYieldKey(ScheduleYieldKey(occurrence));
        _scheduleOccurrence = occurrence;
        _appliedScheduleKey = occurrence.Key;
        ClearPendingScheduleEntry();
        _lastSmartSentDuty = null;
        _lastSmartDecision = null;
        // 接管标记一写入就点亮模式行：设备回显可能早于 #SCHED 的 ACK 续体，不能等下一次 #STATE
        UpdateModeButtonsFromState();
        // 智能页换成该时段的配置显示和改写
        LoadSmartControls();

        // 接管边界：引擎只换续算起点，样本和学习偏移都保留（E4、E21）
        _smartEngine.ResumeFrom(_deviceState?.Duty ?? 0, SamplePeriodSeconds);

        AppendLog(
            LogLevel.Info,
            $"{source}：时间表接管 {entry.DaysText} {entry.WindowText} → {description}（智能：{ScheduleSmartInfo.DisplayName(entry.SmartMode)}）");
        // 连续时段直接切换、重发同一条、连接对账都不再提示；只有刚交给时间表时提示一次
        if (entering && source != ReconcileSource)
        {
            ShowNotice("已交给时间表", ToastTone.Success, "sched-enter", source: "时间表");
        }

        if (ResolveScheduleSmart(entry))
        {
            // ACK 回来就先按该时段的合成配置算一拍并下发，不等下一个采样周期（E7）
            await ApplySmartControlAsync(GetCurveTemperature(), CancellationToken.None, takeoverOverride: occurrence);
        }

        UpdateControlAvailability();
        UpdateCurveRow();
        UpdateSmartUi();
        UpdateScheduleUi();
        _ = SyncScheduleDisplayStateAsync();
        return true;
    }

    /// <summary>时间表目标的下发命令和说明；目标无效时返回 false。</summary>
    private bool TryBuildScheduleCommand(ScheduleEntry entry, out string command, out string description)
    {
        command = string.Empty;
        description = string.Empty;
        if (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number))
        {
            return false;
        }

        // #SCHED 末位是有效智能：继承时用全局开关，强制开/关覆盖全局
        string flag = ResolveScheduleSmart(entry) ? "1" : "0";
        if (kind == ScheduleTargetKind.Slot)
        {
            if (number < 1 || number > _library.Slots.Count)
            {
                return false;
            }

            command = $"#SCHED s{number.ToString(CultureInfo.InvariantCulture)} {flag}";
            description = $"SLOT {number}（{_library.Slots[number - 1].Name}）";
            return true;
        }

        if (_library.Gears.FirstOrDefault(g => g.No == number) is not { } gear)
        {
            return false;
        }

        string duty = gear.DutyPercent.ToString(CultureInfo.InvariantCulture);
        command = $"#SCHED d{duty} {flag}";
        description = $"GEAR {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM）";
        return true;
    }

    /// <summary>
    /// 退出时间表接管的唯一出口：时段结束、点 SCHED、取消启用、目标被删、连接对账都走这里。
    /// 接管前智能开着就发 #SMART 1（协议保证它结束接管并保持输出），否则发 #SCHED 0。
    /// 电脑自己发起时先清掉接管标记并留出回显窗口，随后的 sched 1→0 不会被当成设备端让出（E5）。
    /// </summary>
    private async Task ExitScheduleTakeoverAsync(string reason, bool yieldPeriod)
    {
        if (yieldPeriod)
        {
            YieldCurrentOccurrence();
        }

        // 退出接管回到接管前的底层基础；智能是否恢复看当前全局开关（时间表强制值随接管结束失效）。
        // 这两步必须在下面的离线/暂停早退之前算：早退也不能丢让出键或接管前的智能状态。
        bool restoreSmart = Smart.Enabled && _scheduleOccurrence is not null;
        ClearScheduleTakeoverState();
        UpdateControlAvailability();

        // 暂停或未连接时只本地退出（计划 1.2）：不记“待恢复智能”标志，恢复推送/重连由
        // ReconcileAfterReconnectAsync 按电脑状态对账。
        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced || _isPaused)
        {
            AppendLog(
                LogLevel.Info,
                _isPaused
                    ? $"{reason}：暂停推送中，已本地退出时间表接管（未下发命令，恢复后按电脑状态对账）"
                    : $"{reason}：设备未连接，已本地退出时间表接管（未下发命令，恢复后按电脑状态对账）");
            UpdateModeButtonsFromState();
            UpdateCurveRow();
            UpdateSmartUi();
            UpdateScheduleUi();
            RefreshTray();
            return;
        }

        AppendLog(LogLevel.Info, $"{reason}：时间表接管已结束");
        _scheduleExitInFlightUntil = DateTime.Now.Add(ScheduleExitEchoWindow);
        bool ok;
        if (restoreSmart)
        {
            ok = await SendSmartOnAsync();
        }
        else
        {
            ok = await SendControlCommandAsync("#SCHED 0");
        }

        if (ok)
        {
            AppendLog(LogLevel.Info, restoreSmart ? $"{reason}：回到接管前的状态，智能调节继续" : $"{reason}：设备回到基础");
        }
        else
        {
            _scheduleExitInFlightUntil = DateTime.MinValue;
            AppendLog(LogLevel.Warning, $"{reason}：退出时间表接管的指令发送失败");
        }

        UpdateModeButtonsFromState();
        UpdateCurveRow();
        UpdateSmartUi();
        UpdateScheduleUi();
        RefreshTray();
        _ = SyncScheduleDisplayStateAsync();
    }

    /// <summary>
    /// 断开连接时保留接管记忆（计划 1.3）：_scheduleOccurrence（接管记忆本体）、_appliedScheduleKey（已成功下发标记）、
    /// _pendingScheduleEntry（待下发记录）、_scheduleChainActive 和持久化的让出键都不动，
    /// 只复位链路瞬时的“退出回显窗口”和“下发失败”标记，重连后由 ReconcileAfterReconnectAsync 按窗口重算。
    /// 设备端的临时 ssmart 覆盖属于上一个设备会话（v3.3.3 断开时本就会清），这里显式清掉，
    /// 避免重连落在同一 occurrence 时把设备端的临时智能状态静默重发。
    /// </summary>
    private void SuspendScheduleTakeoverState()
    {
        _scheduleExitInFlightUntil = DateTime.MinValue;
        _pendingScheduleSendFailed = false;
        ClearScheduleSmartOverride();
    }

    /// <summary>
    /// 清掉电脑侧的接管标记，不动让出记录；设备的基础自己会保留。
    /// 所有退出接管的路径都经过这里，所以智能页的参数控件也在这里换回全局配置。
    /// </summary>
    private void ClearScheduleTakeoverState()
    {
        _scheduleOccurrence = null;
        _appliedScheduleKey = null;
        _scheduleChainActive = false;
        _scheduleExitInFlightUntil = DateTime.MinValue;
        ClearScheduleSmartOverride();
        // 退出接管后“待接管”不再有意义：失败/关闭/退出/删除路径统一从这里清
        ClearPendingScheduleEntry();
        _lastSmartSentDuty = null;
        _lastSmartDecision = null;
        LoadSmartControls();
        // 接管标记已清：模式行立刻按“不在接管”点亮，不等下一次设备状态
        UpdateModeButtonsFromState();
    }

    /// <summary>
    /// 正被接管的时段，它的目标刚被删除（调用处已先把那一条标成 TargetMissing）：退出接管并提示（E10）。
    /// 退出走统一的方法，回到接管前的状态；这一条不再参与评估，直到用户在那一行重新选目标。
    /// 噪音校准期间不动时间表：提示照给，退出交给校准结束后的第一次评估（它看到 TargetMissing 同样退出）。
    /// </summary>
    private async Task ExitTakeoverIfTargetDeletedAsync(string what)
    {
        if (!IsScheduleTakeoverActive || _scheduleOccurrence?.Entry.TargetMissing != true)
        {
            return;
        }

        if (_noiseCalibrationRunning)
        {
            ShowNotice($"时间表的目标（{what}）已删除，噪音校准结束后退出时间表接管", ToastTone.Warning, "target-deleted", source: "时间表");
            return;
        }

        ShowNotice($"时间表的目标（{what}）已删除，已退出时间表接管", ToastTone.Warning, "target-deleted", source: "时间表");
        await ExitScheduleTakeoverAsync($"时间表目标被删除（{what}）", yieldPeriod: false);
    }

    /// <summary>
    /// 现在该由时间表接管的时段：用最终执行计划（列表顺序 = 优先级，重叠时上面的赢）取当前生效项，
    /// 让出键来自 config.json 持久化的记录（includeYielded 为真时已让出的也算，用于点 SCHED 恢复）。
    /// </summary>
    private ScheduleOccurrence? GetScheduleCandidate(DateTime now, bool includeYielded = false)
    {
        SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, _library.ScheduleMasterEnabled);
        return plan.GetActive(now, includeYielded ? null : _scheduleYieldKeys);
    }

    /// <summary>让出标记按时段 Id 加窗口开始时间记（持久化到 config.json，同一窗口重启后仍让出）。</summary>
    private static string ScheduleYieldKey(ScheduleEntry entry, DateTime windowStart) =>
        string.Create(CultureInfo.InvariantCulture, $"{entry.Id}|{windowStart:yyyyMMddHHmm}");

    private static string ScheduleYieldKey(ScheduleOccurrence occurrence) =>
        ScheduleYieldKey(occurrence.Entry, occurrence.Start);

    /// <summary>
    /// 让出当前这个时间窗口。优先用电脑正在接管的时段 _scheduleOccurrence：设备按键或退出路径排队到
    /// UI 线程时可能已经跨过时段边界，用 DateTime.Now 取 owner 会把让出键记到下一窗口（错窗口）。
    /// 没有接管时才回退到最终计划此刻的 owner（唯一真正生效的条目）——重叠条目里只有 owner 在执行，
    /// 被更高优先级覆盖的条目并没有接管，不能一并记成让出。
    /// 让出键同时写入 config.json，同一窗口重启后仍不接管，下一窗口照常。
    /// </summary>
    private void YieldCurrentOccurrence()
    {
        if (_scheduleOccurrence is { } occurrence)
        {
            AddScheduleYieldKey(ScheduleYieldKey(occurrence));
            return;
        }

        SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, _library.ScheduleMasterEnabled);
        if (plan.GetRawActive(DateTime.Now) is { } owner)
        {
            AddScheduleYieldKey(ScheduleYieldKey(owner));
        }
    }

    /// <summary>记一个让出键并持久化到 config.json（列表内容变化时才写盘）。</summary>
    private void AddScheduleYieldKey(string key)
    {
        if (_scheduleYieldKeys.Add(key))
        {
            PersistScheduleYieldKeys();
        }
    }

    /// <summary>清掉一个让出键并持久化（点 SCHED 重新接管同一窗口时用）。</summary>
    private void RemoveScheduleYieldKey(string key)
    {
        if (_scheduleYieldKeys.Remove(key))
        {
            PersistScheduleYieldKeys();
        }
    }

    /// <summary>把内存里的让出键写回 config.json；落盘前统一做去重/过期清理。</summary>
    private void PersistScheduleYieldKeys()
    {
        _settings.ScheduleYieldKeys = [.. _scheduleYieldKeys];
        _settings.NormalizeScheduleYields();
        _scheduleYieldKeys.Clear();
        foreach (string key in _settings.ScheduleYieldKeys)
        {
            _scheduleYieldKeys.Add(key);
        }

        SettingsStore.Save(_settings);
    }

    /// <summary>
    /// 集中发通知：方案里凡写「提示」的地方都走这里，绿色 = 成功，琥珀 = 需要你知道，蓝色 = 告知。
    /// 日志照写；主界面开着就弹浮窗，最小化或收在托盘时不补播，只把设备端操作记成未读并让图标闪动（E20）。
    /// mergeKey 仅表达通知语义；v3.2.0 起浮窗不再合并，相同 key 或相同文案也各显示一条。
    /// source 是卡片顶部显示的来源文字（时间表、智能调节、设备端、系统等），具体值由各调用点按语义传入。
    /// v3.3.2：卡片已有来源标签时，正文去掉重复的“设备端：/电脑端：”前缀（cardText）；日志保留原文。
    /// </summary>
    private void ShowNotice(string text, ToastTone tone, string? mergeKey = null, bool deviceOrigin = false, bool writeLog = true, string source = "系统")
    {
        if (writeLog)
        {
            LogLevel level = tone switch
            {
                ToastTone.Success => LogLevel.Success,
                ToastTone.Warning => LogLevel.Warning,
                _ => LogLevel.Info
            };
            AppendLog(level, text);
        }

        string cardText = NotificationCenter.StripSourcePrefix(text, source);
        bool open = IsMainWindowOpen;
        _notifications.Notify(cardText, tone, markUnread: deviceOrigin && !open, source: source);
        if (open)
        {
            ToastLayer.ShowToast(cardText, tone, mergeKey, source);
        }
        else if (deviceOrigin)
        {
            StartAttentionFlash();
        }
    }

    /// <summary>主界面是否打开：最小化或收在托盘都算没打开（E20）。</summary>
    private bool IsMainWindowOpen => IsVisible && WindowState != WindowState.Minimized;

    /// <summary>设备端操作的通知在界面没打开时才需要引起注意：最小化闪任务栏，收在托盘闪托盘图标。</summary>
    private void StartAttentionFlash()
    {
        if (IsMainWindowOpen)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowFlasher.Start(this);
        }
        else
        {
            _trayService.StartFlashing();
        }
    }

    private void StopAttentionFlash()
    {
        WindowFlasher.Stop(this);
        _trayService.StopFlashing();
    }

    /// <summary>主窗口显示状态变化：界面打开时停止闪动并停掉风速条动效（最小化不会改变 IsVisible，只能靠 StateChanged）。</summary>
    private void OnMainWindowVisibilityChanged()
    {
        UpdateSmartSpeedAnimationState();
        if (IsMainWindowOpen)
        {
            StopAttentionFlash();
        }
        else if (NotificationFlyout.IsOpen)
        {
            NotificationFlyout.IsOpen = false;
        }
    }

    private void UpdateSmartSpeedAnimationState()
    {
        // 预设条的流动（FlowingGradientFill）只认这个全局开关；它自己按窗口状态暂停
        FlowingGradientAnimation.IsEnabled = _settings.SmartSpeedAnimation;
        if (SmartSpeedBar is null)
        {
            return;
        }

        // 智能条同时看设置值和主界面是否打开（最小化不会改变 IsVisible）
        SmartSpeedBar.IsAnimationEnabled = _settings.SmartSpeedAnimation && IsMainWindowOpen;
    }

    private void NotificationBell_Click(object sender, RoutedEventArgs e)
    {
        bool open = !NotificationFlyout.IsOpen;
        NotificationFlyout.IsOpen = open;
        if (open)
        {
            // 打开面板即清除红点，列表保留
            _notifications.MarkAllRead();
        }
    }

    private void NotificationFlyout_ClearRequested(object sender, EventArgs e)
    {
        _notifications.Clear();
    }

    /// <summary>
    /// 打开使用说明并滚到当前页面对应的章节；问号按钮与 F1 共用。
    /// 通知面板同时收起，免得开着却被抽屉盖住。
    /// </summary>
    public void OpenHelp()
    {
        NotificationFlyout.IsOpen = false;
        HelpDrawer.Open(HelpDrawer.SectionForPage(_currentPage));
    }

    /// <summary>关闭使用说明抽屉；没打开时什么也不做。</summary>
    public void CloseHelp()
    {
        HelpDrawer.Close();
    }

    /// <summary>
    /// 抽屉收起后把键盘焦点还给打开前的元素：常见流程是"在输入框里干活 → F1 查说明 → Esc 关掉 → 接着输入"，
    /// 焦点如果留在标题栏按钮上，后续键入会被静默丢弃；按空格/回车还会又打开抽屉。
    /// 页面已切走、控件已隐藏、或焦点本来就在抽屉里时，退回问号按钮。
    /// </summary>
    private void RestoreFocusAfterHelp()
    {
        if (HelpDrawer.FocusBeforeOpen is FrameworkElement target &&
            target.IsVisible &&
            !HelpDrawer.IsAncestorOf(target) &&
            IsAncestorOf(target))
        {
            Keyboard.Focus(target);
            if (ReferenceEquals(Keyboard.FocusedElement, target))
            {
                return;
            }
        }

        HelpButton.Focus();
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        OpenHelp();
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // F1 开关使用说明。F1 不是可输入的字符，文本框里按它不影响输入
        if (e.Key == Key.F1)
        {
            // 按住 F1 的键盘自动重复会让抽屉反复开关；拖动排序中也不打断（否则 Esc 会先结束拖动、抽屉关不掉）
            if (e.IsRepeat ||
                _dragSlotRow is not null ||
                _dragGear is not null ||
                _dragSchedule is not null)
            {
                e.Handled = true;
                return;
            }

            if (HelpDrawer.IsOpen)
            {
                CloseHelp();
            }
            else
            {
                OpenHelp();
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _dragSlotRow is not null)
        {
            EndSlotDrag(false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _dragGear is not null)
        {
            EndGearDrag(false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _dragSchedule is not null)
        {
            EndScheduleDrag(false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && HelpDrawer.IsOpen)
        {
            HelpDrawer.Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && NotificationFlyout.IsOpen)
        {
            NotificationFlyout.IsOpen = false;
            e.Handled = true;
        }
    }

    /// <summary>点通知面板外面关闭；点铃铛本身不算（它自己负责开关）。</summary>
    private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 行删除的两步确认：点页面其它任何地方都复位（再点同一个删除按钮除外）
        if (_scheduleDeleteTarget is not null || _slotDeleteTarget is not null || _gearDeleteTarget is not null)
        {
            Button? button = FindAncestorButton(e.OriginalSource as DependencyObject);
            string? tag = button?.Tag as string;
            bool sameDeleteButton =
                (string.Equals(tag, "ScheduleDelete", StringComparison.Ordinal) &&
                 ReferenceEquals(button?.DataContext, _scheduleDeleteTarget)) ||
                (string.Equals(tag, "SlotDelete", StringComparison.Ordinal) &&
                 ReferenceEquals(button?.DataContext, _slotDeleteTarget)) ||
                (string.Equals(tag, "GearDelete", StringComparison.Ordinal) &&
                 ReferenceEquals(button?.DataContext, _gearDeleteTarget));
            if (!sameDeleteButton)
            {
                DisarmRowDeletes();
            }
        }

        if (!NotificationFlyout.IsOpen || NotificationFlyout.IsMouseOver || NotificationBell.IsMouseOver)
        {
            return;
        }

        NotificationFlyout.IsOpen = false;
    }

    private static Button? FindAncestorButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Button button)
            {
                return button;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    /// <summary>一个采样周期的秒数：引擎续算时第一拍的时间差。</summary>
    private double SamplePeriodSeconds => Math.Clamp(_settings.RefreshIntervalSeconds, 1, 30);

    /// <summary>智能是否在设备上生效：全局智能在跑，或时间表接管中且该时段开了智能。</summary>
    private static bool IsSmartActive(CoolerDeviceState state) =>
        state.SmartOn || (state.SchedOn && state.SchedSmart);

    /// <summary>基础的文字：槽位 2/3 BALANCED、挡位 2 中（60%）、手动 45%。</summary>
    private string DescribeBase(CoolerDeviceState state)
    {
        if (!state.IsManual)
        {
            string name = state.SlotNumber >= 1 && state.SlotNumber <= state.Slots.Count
                ? $" {state.Slots[state.SlotNumber - 1].Name}"
                : string.Empty;
            return $"SLOT {state.SlotNumber}/{state.SlotCount}{name}";
        }

        if (state.GearNumber > 0)
        {
            GearProfile? gear = _library.Gears.FirstOrDefault(g => g.No == state.GearNumber);
            return gear is null
                ? $"GEAR {state.GearNumber}（{state.ManualDuty}%）"
                : $"GEAR {state.GearNumber} {gear.Name}（{state.ManualDuty}%）";
        }

        return $"MANUAL {state.ManualDuty}%";
    }

    /// <summary>
    /// 顶部状态条、托盘悬停和日志共用的“基础 + 附加”文字。校准时只显示 CALIB 或 AMBIENT。
    /// compact 为真时用与 OLED 一致的紧凑写法（2/3 BALANCED+、SCHED+、GEAR、MANUAL），托盘有 63 字符上限。
    /// </summary>
    private string DescribeControlState(CoolerDeviceState state, bool compact)
    {
        if (state.Calibration == 1)
        {
            return "CALIB";
        }

        if (state.Calibration == 2)
        {
            return "AMBIENT";
        }

        bool smart = IsSmartActiveForUi(state);
        bool schedSmart = EffectiveSmartOverride ?? state.SchedSmart;
        string smartMark = smart ? "+" : string.Empty;
        if (state.SchedOn)
        {
            if (compact)
            {
                return $"SCHED{smartMark}";
            }

            string target = _scheduleOccurrence is { } current
                ? $" · 目标 {ScheduleTarget.Describe(current.Entry.Target, _library)}"
                : string.Empty;
            return $"时间表接管{target}{(schedSmart ? "（该时段开智能）" : string.Empty)}";
        }

        if (compact)
        {
            if (state.IsManual)
            {
                return state.GearNumber > 0 ? $"GEAR{smartMark}" : $"MANUAL{smartMark}";
            }

            string slotName = state.SlotNumber >= 1 && state.SlotNumber <= state.Slots.Count
                ? $" {state.Slots[state.SlotNumber - 1].Name}"
                : string.Empty;
            return $"{state.SlotNumber}/{state.SlotCount}{slotName}{smartMark}";
        }

        string basis = DescribeBase(state);
        return smart ? $"{basis} + 智能调节" : basis;
    }

    private void UpdateCurveRow()
    {
        if (IsScheduleTakeoverActive && _scheduleOccurrence is { } takeoverEntry)
        {
            UpdateCurveRowForTakeover(takeoverEntry);
            return;
        }

        if (_deviceState?.IsManual == true)
        {
            CurveProfileNameText.Text = DescribeBase(_deviceState);
            CurveSummaryText.Text = _deviceState.SmartOn
                ? "固定风速 · 智能调节在此基础上计算"
                : "固定风速，不执行自动曲线";
            return;
        }

        if (_deviceState is null)
        {
            if (_serialClient.State == ConnectionState.Connected && !_isEnhanced)
            {
                bool rejected = _serialClient.IsFirmwareRejected;
                CurveProfileNameText.Text = rejected ? "固件过旧" : "检测中";
                CurveSummaryText.Text = rejected
                    ? "固件协议版本不受支持（需要 v3/v4）；连接保留，但不会下发任何指令"
                    : "正在确认固件版本…";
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
                CurveProfileNameText.Text = "无自动 SLOT";
                CurveSummaryText.Text = "点击“编辑…”添加 SLOT 与曲线";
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

    /// <summary>
    /// 时间表接管期间，「曲线」一行显示该时段的目标：槽位显示该槽位的曲线，挡位显示挡位风速；
    /// 接管结束后 UpdateCurveRow 会回到设备基础。
    /// </summary>
    private void UpdateCurveRowForTakeover(ScheduleOccurrence occurrence)
    {
        ScheduleEntry entry = occurrence.Entry;
        if (!ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number))
        {
            CurveProfileNameText.Text = "时间表目标";
            CurveSummaryText.Text = ScheduleTarget.Describe(entry.Target, _library);
            return;
        }

        if (kind == ScheduleTargetKind.Slot &&
            number >= 1 &&
            number <= _library.Slots.Count)
        {
            SlotAssignment slot = _library.Slots[number - 1];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            CurveProfileNameText.Text = profile?.Name ?? slot.Name;
            CurveSummaryText.Text = profile is null || string.Equals(profile.Name, slot.Name, StringComparison.Ordinal)
                ? $"SLOT {number} · {slot.Name} · 时间表目标"
                : $"SLOT {number} · {slot.Name}（{profile.Name}）· 时间表目标";
            return;
        }

        if (kind == ScheduleTargetKind.Gear &&
            _library.Gears.FirstOrDefault(g => g.No == number) is { } gear)
        {
            CurveProfileNameText.Text = $"GEAR {gear.No} · {gear.Name}";
            CurveSummaryText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{gear.DutyPercent}% · {gear.Rpm:N0} RPM · 时间表目标");
            return;
        }

        CurveProfileNameText.Text = "时间表目标";
        CurveSummaryText.Text = ScheduleTarget.Describe(entry.Target, _library);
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
        UpdateCurveStatus($"本地曲线库 v{_library.Version}（占空比编辑）· {_library.Profiles.Count} 条曲线 / {CurveSlots.Count} 个 SLOT");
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

            // 槽位按位置归属：这个位置换了曲线，旧的基准变了，学习偏移从 0 开始
            int position = CurveSlots.IndexOf(row);
            if (position >= 0)
            {
                _library.ResetLearning(SmartBaseKey.ForSlot(position + 1));
            }

            CommitSlots("SLOT 曲线已更新");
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
            UpdateCurveStatus("SLOT 名称不合法，尚未保存（ASCII、最多 8 字符、不可重复、不可为 MANUAL）");
            return;
        }

        CommitSlots("SLOT 名称已更新");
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
                row.SetNameValidation(false, "SLOT 名称不能重复");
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
            UpdateCurveStatus($"最多 {NameRules.MaxSlots} 个自动 SLOT");
            return;
        }

        CurveProfile? profile = _selectedSlotRow?.Profile ?? _selectedCurve ?? _library.Profiles.FirstOrDefault();
        if (profile is null)
        {
            UpdateCurveStatus("曲线库为空，无法添加 SLOT");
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
        CommitSlots("已添加 SLOT");
    }

    /// <summary>
    /// 槽位行“应用”：等于点模式行的槽位段（#MODE 序号），只切基础、不改智能开关。
    /// 时间表接管中/校准中/设备未连接时拒绝，并说明原因。
    /// </summary>
    private async void SlotApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SlotRowViewModel row)
        {
            return;
        }

        int slotNumber = CurveSlots.IndexOf(row) + 1;
        if (slotNumber <= 0)
        {
            return;
        }

        if (_noiseCalibrationRunning)
        {
            UpdateCurveStatus("噪音校准进行中，暂不能应用 SLOT");
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected || _deviceState is null)
        {
            UpdateCurveStatus($"设备未连接，无法应用 SLOT {row.SlotName}");
            return;
        }

        if (await SwitchToSlotAsync(slotNumber, "软件操作"))
        {
            UpdateCurveStatus($"已应用 SLOT {slotNumber}（{row.SlotName}）→ #MODE {slotNumber}，智能开关保持");
            UpdateCurveTempStatus();
            return;
        }

        // 接管中被锁定时统一的切换入口已经弹过提示，这里只把页面状态写清楚
        UpdateCurveStatus(IsScheduleTakeoverActive
            ? "当前被时间表接管，点 SCHED 结束接管后再切换"
            : $"应用 SLOT {slotNumber}（{row.SlotName}）失败");
    }

    /// <summary>
    /// 槽位是否正在使用（v3.3.2）：当前设备基础是它、电脑端记录的基础是它，
    /// 或任一时间表条目的目标是它（停用的条目也算——“以后要切回来”的目标同样不能被删）。
    /// </summary>
    private bool IsSlotInUse(int slotNumber)
    {
        if (slotNumber < 1)
        {
            return false;
        }

        if (_deviceState is { IsManual: false, SlotNumber: >= 1 } current && current.SlotNumber == slotNumber)
        {
            return true;
        }

        if (_computerBase is { } recorded && !recorded.Manual && recorded.SlotNumber == slotNumber)
        {
            return true;
        }

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (!entry.TargetMissing &&
                ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) &&
                kind == ScheduleTargetKind.Slot &&
                number == slotNumber)
            {
                return true;
            }
        }

        return false;
    }

    private void DeleteSlotButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SlotRowViewModel row)
        {
            return;
        }

        if (CurveSlots.Count <= NameRules.MinSlots)
        {
            UpdateCurveStatus($"至少保留 {NameRules.MinSlots} 个自动 SLOT");
            return;
        }

        // v3.3.2：正在使用的槽位拒绝删除（当前基础 + 任一时间表条目的目标，含已停用的条目）。
        // 必须在两步确认之前判断：不能让用户先点成 × 再被拒，也不能进入删除后的重映射。
        int slotNumber = CurveSlots.IndexOf(row) + 1;
        if (slotNumber >= 1 && IsSlotInUse(slotNumber))
        {
            // 拒绝删除时顺便复位两步确认，避免其它行残留上一次点出来的 ×
            DisarmRowDeletes();
            ShowNotice(
                "该槽位正在使用，请先切换到其他模式或修改时间表目标后再删除",
                ToastTone.Warning,
                "slot-in-use",
                source: "曲线");
            return;
        }

        // 两步确认：第一次点只把 − 变成红色 ×；第二次点才真正删除。无超时，点页面其它位置复位。
        if (!ReferenceEquals(_slotDeleteTarget, row))
        {
            DisarmRowDeletes();
            _slotDeleteTarget = row;
            row.DeleteArmed = true;
            return;
        }

        DisarmRowDeletes();

        int removedIndex = CurveSlots.IndexOf(row);
        int? activeSlot = _deviceState is { IsManual: false, SlotNumber: >= 1 } &&
                          _deviceState.SlotNumber <= CurveSlots.Count
            ? _deviceState.SlotNumber
            : null;

        var oldOrder = CurveSlots.ToList();
        CurveSlots.Remove(row);
        RenumberCurveSlots();
        ResetSlotLearningWhereCurveChanged(oldOrder.Select(r => (string?)r.Profile?.Id).ToList());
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

        bool committed = CommitSlots("SLOT 已删除");
        if (!committed || !_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            _pendingModeAfterSlotsSync = null;
        }
    }

    /// <summary>
    /// 删除挡位后整理时间表目标（E10）：目标是它的条目标“目标已删除”，保留原目标键等用户重选，不再停用也不改指别的挡位；
    /// 目标排在它后面的条目跟着改成新序号，已经标了“目标已删除”的条目连原目标键也不动。正被接管的时段目标被删：退出接管并提示。
    /// </summary>
    private void RemapGearTargets(int removedIndex)
    {
        if (removedIndex < 0)
        {
            return;
        }

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (entry.TargetMissing ||
                !ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) ||
                kind != ScheduleTargetKind.Gear)
            {
                continue;
            }

            int oldIndex = number - 1;
            if (oldIndex == removedIndex)
            {
                entry.TargetMissing = true;
            }
            else if (oldIndex > removedIndex)
            {
                entry.Target = ScheduleTarget.GearKey(number - 1);
            }
        }

        RebuildScheduleTargets();
        _ = ExitTakeoverIfTargetDeletedAsync("GEAR");
        UpdateScheduleUi();
        UpdateSmartUi();
    }

    /// <summary>
    /// 删除或拖动排序槽位后整理时间表目标（E10）：目标槽位还在的改成新序号；被删的标“目标已删除”，
    /// 保留原目标键等用户重选，之后排序也不动它。正被接管的时段目标被删：退出接管并提示。
    /// </summary>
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
            if (entry.TargetMissing ||
                !ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) ||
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
                entry.TargetMissing = true;
            }
        }

        RebuildScheduleTargets();
        _ = ExitTakeoverIfTargetDeletedAsync("SLOT");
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

    // 拖动换位时其它行的平滑滑动：150–200ms、ease-out（WPF 动画用 RenderTransform，不影响布局）
    private const double RowReorderAnimationMs = 170;

    /// <summary>记录每行当前屏幕上的 Y（包含上一次动画尚未走完的位移），用于下一次换位时接着滑。</summary>
    private static Dictionary<object, double> CaptureRowTops(ItemsControl control)
    {
        var tops = new Dictionary<object, double>();
        for (int i = 0; i < control.Items.Count; i++)
        {
            object item = control.Items[i];
            if (control.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
            {
                tops[item] = container.TranslatePoint(new Point(0, 0), control).Y;
            }
        }

        return tops;
    }

    /// <summary>
    /// 列表已用 ObservableCollection.Move 实时换位后，让除拖动行以外的每一行从旧位置滑到新位置。
    /// 拖动行本身不滑：它由浮层快照跟随鼠标，原位只留 35% 透明度的占位。
    /// </summary>
    private static void AnimateRowReorder(ItemsControl control, IReadOnlyDictionary<object, double> oldTops, object? draggedItem)
    {
        control.UpdateLayout();
        foreach (KeyValuePair<object, double> pair in oldTops)
        {
            if (ReferenceEquals(pair.Key, draggedItem))
            {
                continue;
            }

            if (control.ItemContainerGenerator.ContainerFromItem(pair.Key) is not FrameworkElement container)
            {
                continue;
            }

            if (container.RenderTransform is not TranslateTransform transform)
            {
                transform = new TranslateTransform();
                container.RenderTransform = transform;
            }

            // 先清掉上一段动画，按当前布局位置量出新行位置，再设置“旧视觉位置 - 新布局位置”的偏移并滑到 0。
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
            double newTop = container.TranslatePoint(new Point(0, 0), control).Y;
            double offset = pair.Value - newTop;
            if (Math.Abs(offset) < 0.5)
            {
                continue;
            }

            transform.Y = offset;
            transform.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(RowReorderAnimationMs))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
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
        // Move 是“先删后插”，target 是原列表里的落点下标；向下拖动时删掉当前行后，
        // 目标行前移一位，插入下标要减 1 才和悬停行一致。
        int insertIndex = target > current ? target - 1 : target;
        if (insertIndex >= 0 && insertIndex != current)
        {
            Dictionary<object, double> tops = CaptureRowTops(CurveSlotListBox);
            CurveSlots.Move(current, insertIndex);
            RenumberCurveSlots();
            AnimateRowReorder(CurveSlotListBox, tops, _dragSlotRow);
            // 行移动后容器会被复用：先把上一轮的容器透明度复位，再指向新容器（v3.3.2 修整列变暗）
            if (_slotDragRowElement is not null)
            {
                _slotDragRowElement.Opacity = 1.0;
                _slotDragRowElement = null;
            }

            if (CurveSlotListBox.ItemContainerGenerator.ContainerFromItem(_dragSlotRow) is ListBoxItem item)
            {
                _slotDragRowElement = item;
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

        return count; // 指针在所有行以下：插到末尾（Move 的插入下标由调用方按先删后插换算）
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

        // 容器复用后可能仍有旧容器留着 0.35（行移动时被复用给别的槽位）：统一复位所有已实现的容器
        ResetSlotRowOpacities();

        if (commit && wasActive && row is not null)
        {
            // 槽位按位置归属：位置上的曲线变了，这个位置的旧学习从 0 开始
            ResetSlotLearningWhereCurveChanged(
                _slotDragOriginalOrder?.Select(r => (string?)r.Profile?.Id).ToList());
            PreserveActiveSlotAfterReorder(_slotDragOriginalOrder);
            RemapSlotTargets(_slotDragOriginalOrder);
            CommitSlots("SLOT 顺序已更新");
            _libraryPersistDeferred = false;
            _librarySaveTimer.Stop();
        }
        else if (!commit && wasActive && _slotDragOriginalOrder is not null)
        {
            Dictionary<object, double> tops = CaptureRowTops(CurveSlotListBox);
            RestoreSlotOrder(_slotDragOriginalOrder);
            AnimateRowReorder(CurveSlotListBox, tops, null);
            FlushDeferredLibrarySave();
        }

        _slotDragOriginalOrder = null;
        CurveSlotListBox.ReleaseMouseCapture();
    }

    /// <summary>
    /// 把槽位列表里所有已实现容器的透明度复位（v3.3.2）：拖动时用 0.35 表示“正在拖动的行”，
    /// 但 ListBox 会在行移动后复用容器，旧容器可能留给别的槽位并保留 0.35，看起来像整列变暗。
    /// </summary>
    private void ResetSlotRowOpacities()
    {
        for (int i = 0; i < CurveSlots.Count; i++)
        {
            if (CurveSlotListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
            {
                container.Opacity = 1.0;
            }
        }
    }

    private static FrameworkElement? FindGearDragHandle(object? source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement { Tag: "GearDragHandle" } handle)
            {
                return handle;
            }

            if (current is ItemsControl)
            {
                break;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void GearItemsControl_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_curveUiLoading || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (FindGearDragHandle(e.OriginalSource)?.DataContext is not GearProfile gear)
        {
            return;
        }

        _dragGear = gear;
        _gearDragStartPoint = e.GetPosition(GearItemsControl);
        if (GearItemsControl.ItemContainerGenerator.ContainerFromItem(gear) is FrameworkElement container)
        {
            Point origin = container.TranslatePoint(new Point(0, 0), GearItemsControl);
            _gearDragGrabOffset = new Point(
                _gearDragStartPoint.X - origin.X,
                _gearDragStartPoint.Y - origin.Y);
        }
        else
        {
            _gearDragGrabOffset = new Point(24, 22);
        }

        _gearDragOriginalOrder = _library.Gears.ToList();
        _gearDragActive = false;
        GearItemsControl.CaptureMouse();
        e.Handled = true;
    }

    private void GearItemsControl_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragGear is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndGearDrag(false);
            return;
        }

        Point position = e.GetPosition(GearItemsControl);
        if (!_gearDragActive)
        {
            if (Math.Abs(position.X - _gearDragStartPoint.X) < 4 &&
                Math.Abs(position.Y - _gearDragStartPoint.Y) < 4)
            {
                return;
            }

            BeginGearDrag();
        }

        // 拖出挡位表范围视为取消，和槽位拖动的手感一致
        if (_gearDragActive &&
            (position.X < 0 || position.Y < 0 ||
             position.X > GearItemsControl.ActualWidth || position.Y > GearItemsControl.ActualHeight))
        {
            EndGearDrag(false);
            e.Handled = true;
            return;
        }

        _gearDragAdorner?.SetPosition(new Point(
            position.X - _gearDragGrabOffset.X,
            position.Y - _gearDragGrabOffset.Y));

        int target = GetGearDropIndex(position);
        int current = _library.Gears.IndexOf(_dragGear);
        // 同槽位拖动：Move 先删后插，向下拖动时插入下标要减 1。
        int insertIndex = target > current ? target - 1 : target;
        if (insertIndex >= 0 && insertIndex != current)
        {
            Dictionary<object, double> tops = CaptureRowTops(GearItemsControl);
            _library.Gears.Move(current, insertIndex);
            AnimateRowReorder(GearItemsControl, tops, _dragGear);
            if (GearItemsControl.ItemContainerGenerator.ContainerFromItem(_dragGear) is FrameworkElement item)
            {
                item.Opacity = 0.35;
            }
        }

        e.Handled = true;
    }

    private void GearItemsControl_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragGear is null)
        {
            return;
        }

        EndGearDrag(true);
        e.Handled = true;
    }

    private void GearItemsControl_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragGear is not null)
        {
            EndGearDrag(false);
        }
    }

    private void BeginGearDrag()
    {
        if (_dragGear is null)
        {
            return;
        }

        _gearDragActive = true;
        _gearDragRowElement = GearItemsControl.ItemContainerGenerator.ContainerFromItem(_dragGear) as FrameworkElement;
        _gearDragLayer = AdornerLayer.GetAdornerLayer(GearItemsControl) ?? AdornerLayer.GetAdornerLayer(this);
        if (_gearDragRowElement is null || _gearDragLayer is null)
        {
            return;
        }

        _gearDragAdorner = new RowDragAdorner(GearItemsControl, _gearDragRowElement);
        _gearDragLayer.Add(_gearDragAdorner);
        _gearDragRowElement.Opacity = 0.35;
    }

    private int GetGearDropIndex(Point position)
    {
        int count = _library.Gears.Count;
        if (count == 0)
        {
            return -1;
        }

        for (int i = 0; i < count; i++)
        {
            if (GearItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement item)
            {
                Point top = item.TranslatePoint(new Point(0, 0), GearItemsControl);
                double middle = top.Y + item.ActualHeight / 2;
                if (position.Y < middle)
                {
                    return i;
                }
            }
        }

        return count; // 指针在所有行以下：插到末尾（Move 的插入下标由调用方按先删后插换算）
    }

    private void EndGearDrag(bool commit)
    {
        GearProfile? gear = _dragGear;
        _dragGear = null;
        bool wasActive = _gearDragActive;
        _gearDragActive = false;

        if (_gearDragAdorner is not null && _gearDragLayer is not null)
        {
            _gearDragLayer.Remove(_gearDragAdorner);
        }

        _gearDragAdorner = null;
        _gearDragLayer = null;

        if (_gearDragRowElement is not null)
        {
            _gearDragRowElement.Opacity = 1.0;
            _gearDragRowElement = null;
        }

        if (commit && wasActive && gear is not null && _gearDragOriginalOrder is { } oldOrder)
        {
            for (int i = 0; i < _library.Gears.Count; i++)
            {
                _library.Gears[i].No = i + 1;
            }

            RemapGearOrderTargets(oldOrder);
            // 目标已是新序号：接管中目标是挡位时，模式行和曲线行立即跟着刷新，不等下一次 #STATE
            UpdateModeButtonsFromState();
            UpdateCurveRow();
            QueueGearReorderResync(oldOrder);
            AppendLog(LogLevel.Info, "软件操作：GEAR 顺序已更新");
            SaveGearChanges("GEAR 顺序已更新");
            // 提交时 SaveGearChanges 已经完整落盘，清掉拖动期间积压的轻量保存
            _libraryPersistDeferred = false;
            _librarySaveTimer.Stop();
        }
        else if (!commit && wasActive && _gearDragOriginalOrder is not null)
        {
            Dictionary<object, double> tops = CaptureRowTops(GearItemsControl);
            RestoreGearOrder(_gearDragOriginalOrder);
            AnimateRowReorder(GearItemsControl, tops, null);
            FlushDeferredLibrarySave();
        }

        _gearDragOriginalOrder = null;
        GearItemsControl.ReleaseMouseCapture();
    }

    private void RestoreGearOrder(IReadOnlyList<GearProfile> order)
    {
        if (order.Count != _library.Gears.Count)
        {
            return;
        }

        for (int i = 0; i < order.Count; i++)
        {
            int current = _library.Gears.IndexOf(order[i]);
            if (current >= 0 && current != i)
            {
                _library.Gears.Move(current, i);
            }
        }

        for (int i = 0; i < _library.Gears.Count; i++)
        {
            _library.Gears[i].No = i + 1;
        }
    }

    /// <summary>时间表行拖动：列表从左到右/从上到下就是优先级，实时换位，松手才保存并刷新计划/点/冲突。</summary>
    private static FrameworkElement? FindScheduleDragHandle(object? source)
    {
        DependencyObject? current = source as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement { Tag: "ScheduleDragHandle" } handle)
            {
                return handle;
            }

            if (current is ItemsControl)
            {
                break;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void ScheduleItemsControl_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_scheduleUiLoading || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (FindScheduleDragHandle(e.OriginalSource)?.DataContext is not ScheduleEntry entry)
        {
            return;
        }

        _dragSchedule = entry;
        _scheduleDragStartPoint = e.GetPosition(ScheduleItemsControl);
        if (ScheduleItemsControl.ItemContainerGenerator.ContainerFromItem(entry) is FrameworkElement container)
        {
            Point origin = container.TranslatePoint(new Point(0, 0), ScheduleItemsControl);
            _scheduleDragGrabOffset = new Point(
                _scheduleDragStartPoint.X - origin.X,
                _scheduleDragStartPoint.Y - origin.Y);
        }
        else
        {
            _scheduleDragGrabOffset = new Point(24, 22);
        }

        _scheduleDragOriginalOrder = _library.Schedules.ToList();
        _scheduleDragActive = false;
        ScheduleItemsControl.CaptureMouse();
        e.Handled = true;
    }

    private void ScheduleItemsControl_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragSchedule is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndScheduleDrag(false);
            return;
        }

        Point position = e.GetPosition(ScheduleItemsControl);
        if (!_scheduleDragActive)
        {
            if (Math.Abs(position.X - _scheduleDragStartPoint.X) < 4 &&
                Math.Abs(position.Y - _scheduleDragStartPoint.Y) < 4)
            {
                return;
            }

            BeginScheduleDrag();
        }

        _scheduleDragAdorner?.SetPosition(new Point(
            position.X - _scheduleDragGrabOffset.X,
            position.Y - _scheduleDragGrabOffset.Y));

        int target = GetScheduleDropIndex(position);
        int current = _library.Schedules.IndexOf(_dragSchedule);
        // Move 先删后插：向下拖动时插入下标减 1，落点才等于用户悬停的那一行。
        int insertIndex = target > current ? target - 1 : target;
        if (insertIndex >= 0 && insertIndex != current)
        {
            // 拖动期间只做实时换位和滑动动效，不刷新计划/点/冲突提示——松手时才刷新。
            Dictionary<object, double> tops = CaptureRowTops(ScheduleItemsControl);
            _library.Schedules.Move(current, insertIndex);
            AnimateRowReorder(ScheduleItemsControl, tops, _dragSchedule);
            if (ScheduleItemsControl.ItemContainerGenerator.ContainerFromItem(_dragSchedule) is FrameworkElement item)
            {
                item.Opacity = 0.35;
            }
        }

        e.Handled = true;
    }

    private void ScheduleItemsControl_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragSchedule is null)
        {
            return;
        }

        EndScheduleDrag(true);
        e.Handled = true;
    }

    private void ScheduleItemsControl_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragSchedule is not null)
        {
            EndScheduleDrag(false);
        }
    }

    private void BeginScheduleDrag()
    {
        if (_dragSchedule is null)
        {
            return;
        }

        _scheduleDragActive = true;
        _scheduleDragRowElement =
            ScheduleItemsControl.ItemContainerGenerator.ContainerFromItem(_dragSchedule) as FrameworkElement;
        _scheduleDragLayer = AdornerLayer.GetAdornerLayer(ScheduleItemsControl) ?? AdornerLayer.GetAdornerLayer(this);
        if (_scheduleDragRowElement is null || _scheduleDragLayer is null)
        {
            return;
        }

        _scheduleDragAdorner = new RowDragAdorner(ScheduleItemsControl, _scheduleDragRowElement);
        _scheduleDragLayer.Add(_scheduleDragAdorner);
        _scheduleDragRowElement.Opacity = 0.35;
    }

    private int GetScheduleDropIndex(Point position)
    {
        int count = _library.Schedules.Count;
        if (count == 0)
        {
            return -1;
        }

        for (int i = 0; i < count; i++)
        {
            if (ScheduleItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement item)
            {
                Point top = item.TranslatePoint(new Point(0, 0), ScheduleItemsControl);
                double middle = top.Y + item.ActualHeight / 2;
                if (position.Y < middle)
                {
                    return i;
                }
            }
        }

        return count; // 指针在所有行以下：插到末尾（Move 的插入下标由调用方按先删后插换算）
    }

    private void RestoreScheduleOrder(IReadOnlyList<ScheduleEntry> order)
    {
        if (order.Count != _library.Schedules.Count)
        {
            return;
        }

        for (int i = 0; i < order.Count; i++)
        {
            int current = _library.Schedules.IndexOf(order[i]);
            if (current >= 0 && current != i)
            {
                _library.Schedules.Move(current, i);
            }
        }
    }

    /// <summary>
    /// 结束时间表拖动：实时换位只在内存里；松手（commit=true）才保存并刷新最终计划/点/冲突提示，
    /// Esc/失去捕获（commit=false）还原原顺序，不落盘。
    /// </summary>
    private void EndScheduleDrag(bool commit)
    {
        ScheduleEntry? entry = _dragSchedule;
        _dragSchedule = null;
        bool wasActive = _scheduleDragActive;
        _scheduleDragActive = false;

        if (_scheduleDragAdorner is not null && _scheduleDragLayer is not null)
        {
            _scheduleDragLayer.Remove(_scheduleDragAdorner);
        }

        _scheduleDragAdorner = null;
        _scheduleDragLayer = null;

        if (_scheduleDragRowElement is not null)
        {
            _scheduleDragRowElement.Opacity = 1.0;
            _scheduleDragRowElement = null;
        }

        if (commit && wasActive && entry is not null && _scheduleDragOriginalOrder is not null)
        {
            SaveLibraryLight();
            UpdateScheduleUi();
            _ = EvaluateScheduleAsync();
        }
        else if (!commit && wasActive && _scheduleDragOriginalOrder is not null)
        {
            Dictionary<object, double> tops = CaptureRowTops(ScheduleItemsControl);
            RestoreScheduleOrder(_scheduleDragOriginalOrder);
            AnimateRowReorder(ScheduleItemsControl, tops, null);
        }

        _scheduleDragOriginalOrder = null;
        ScheduleItemsControl.ReleaseMouseCapture();
    }

    /// <summary>挡位拖动排序后，时间表里目标是挡位的条目跟着改成新序号（目标已删除的条目不动）。</summary>
    private void RemapGearOrderTargets(IReadOnlyList<GearProfile> oldOrder)
    {
        if (oldOrder.Count == 0)
        {
            return;
        }

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (entry.TargetMissing ||
                !ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) ||
                kind != ScheduleTargetKind.Gear ||
                number < 1 ||
                number > oldOrder.Count)
            {
                continue;
            }

            GearProfile gear = oldOrder[number - 1];
            int newIndex = _library.Gears.IndexOf(gear);
            if (newIndex >= 0)
            {
                entry.Target = ScheduleTarget.GearKey(newIndex + 1);
            }
        }

        RebuildScheduleTargets();
        UpdateScheduleUi();
        UpdateSmartUi();
    }

    /// <summary>
    /// 挡位拖动排序后设备该怎么改记（E8 的同一机制）：设备基础来自某个挡位时，
    /// 按这个挡位在旧表里的位置找到它，再算新序号；不在接管/校准中时立刻发 #BASE 新序号 风速，
    /// 否则留在 _pendingGearResync 里，等条件满足后由每帧状态补发。
    /// 上一条还没发成时设备仍停在它的起点（或前一条改到的序号）上，报上来的序号是前一套表的坐标，
    /// 改记要接在它后面算（同 QueueGearResync）：目标是上一条要改到的那个挡位在这次排序后的序号。
    /// </summary>
    private void QueueGearReorderResync(IReadOnlyList<GearProfile> oldOrder)
    {
        if (_deviceState is not { } state || !state.IsManual)
        {
            return;
        }

        GearResync? previous = _pendingGearResync;
        int fromNo = previous is { } pending ? pending.NewGearNo : state.GearNumber;
        if (fromNo <= 0 || fromNo > oldOrder.Count)
        {
            return;
        }

        GearProfile lit = oldOrder[fromNo - 1];
        int newNo = _library.Gears.IndexOf(lit) + 1;
        if (newNo <= 0 || newNo == fromNo)
        {
            return;
        }

        _pendingGearResync = previous is { } ahead
            ? new GearResync(ahead.OldGearNo, newNo, ahead.Duty, ahead.AfterGearNo)
            : new GearResync(state.GearNumber, newNo, state.ManualDuty);
        _gearResyncAttempts = 0;
        _ = FlushGearResyncAsync();
    }

    private void RenumberCurveSlots()
    {
        for (int i = 0; i < CurveSlots.Count; i++)
        {
            CurveSlots[i].Position = i + 1;
        }
    }

    /// <summary>
    /// 槽位按位置归属：重排/删除/新增后，某个位置绑定的曲线变了，这个位置的旧学习偏移不再适用，
    /// 从 0 开始；位置没变则保留。previousProfileIds 是变动前按原位置排列的 ProfileId。
    /// 必须在 CommitSlots 之前调用，让新的学习状态跟着同一次保存落盘。
    /// </summary>
    private void ResetSlotLearningWhereCurveChanged(IReadOnlyList<string?>? previousProfileIds)
    {
        if (previousProfileIds is null)
        {
            return;
        }

        for (int i = 0; i < CurveSlots.Count; i++)
        {
            string now = CurveSlots[i].Profile?.Id ?? string.Empty;
            string before = i < previousProfileIds.Count ? previousProfileIds[i] ?? string.Empty : string.Empty;
            if (!string.Equals(now, before, StringComparison.OrdinalIgnoreCase))
            {
                _library.ResetLearning(SmartBaseKey.ForSlot(i + 1));
            }
        }
    }

    private bool CommitSlots(string message)
    {
        if (!ValidateCurveSlotNames())
        {
            UpdateCurveStatus("SLOT 名称不合法，尚未保存");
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
        // v4：曲线的点变了，所有绑定这条曲线的槽位学习偏移一并作废（槽位按位置归属）
        _library.ResetLearningForProfileCurve(_selectedCurve.Id);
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
        // v4：预设也重写曲线点，绑定这条曲线的槽位学习偏移同样作废
        _library.ResetLearningForProfileCurve(_selectedCurve.Id);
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
            // 使用说明抽屉打开时不抢回焦点：否则焦点留在被遮罩盖住的输入框里，
            // 继续键入会改看不见的名字，Tab 也会跑出抽屉
            if (!HelpDrawer.IsOpen)
            {
                CurveRenameBox.Focus();
                CurveRenameBox.SelectAll();
            }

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
        string newId = Guid.NewGuid().ToString("N");
        CurveProfile copy = source.Clone(name, newId);
        _library.Profiles.Add(copy);

        // v4 复制基础：槽位是按位置归属的基础，曲线本身不是基础。新曲线还没有绑定槽位，
        // 所以不复制任何覆盖/学习；绑定到槽位后从 0 开始，之后在“基础覆盖”里单独设置。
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
            UpdateCurveStatus("再次点击“确认删除”将移除该曲线，并使用它的 SLOT 改分配其他曲线");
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
        CommitSlots("已删除曲线并重新分配 SLOT");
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
            UpdateCurveStatus($"最多 {NameRules.MaxGears} 个 GEAR");
            return;
        }

        var used = new HashSet<string>(_library.Gears.Select(g => g.Name), StringComparer.OrdinalIgnoreCase);
        // 默认名用 PRESET n 而不是 GEAR n：界面各处已经带“GEAR 序号”前缀，再叫 GEAR n
        // 会显示成“GEAR 3 · GEAR 3（60%）”这种重复标签（v3.3.2 终审）。
        string name = CurveLibrary.MakeUniqueGearName($"PRESET {_library.Gears.Count + 1}", used);
        _library.Gears.Add(new GearProfile(_library.Gears.Count + 1, name, FanCurve.DutyToRpm(50)));
        SaveGearChanges("已添加 GEAR");
    }

    private void GearDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GearProfile gear)
        {
            return;
        }

        if (_library.Gears.Count <= 1)
        {
            UpdateCurveStatus("至少保留 1 个 GEAR");
            return;
        }

        // 两步确认：第一次点只把 − 变成红色 ×；第二次点才真正删除。无超时，点页面其它位置复位。
        if (!ReferenceEquals(_gearDeleteTarget, gear))
        {
            DisarmRowDeletes();
            _gearDeleteTarget = gear;
            gear.DeleteArmed = true;
            return;
        }

        DisarmRowDeletes();

        int removedIndex = _library.Gears.IndexOf(gear);
        // 要在改动挡位列表之前算：设备上报的 gear 还是旧序号
        GearResync? resync = GearResyncForRemovedGear(removedIndex);
        _library.Gears.Remove(gear);
        for (int i = 0; i < _library.Gears.Count; i++)
        {
            _library.Gears[i].No = i + 1;
        }

        RemapGearTargets(removedIndex);
        SaveGearChanges("GEAR 已删除");
        QueueGearResync(resync, removedIndex);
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
            UpdateCurveStatus($"GEAR 名称不合法：{error}");
            return;
        }

        foreach (GearProfile other in _library.Gears)
        {
            if (!ReferenceEquals(other, gear) &&
                string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                box.Text = gear.Name;
                UpdateCurveStatus("GEAR 名称已存在");
                return;
            }
        }

        if (!string.Equals(gear.Name, name, StringComparison.Ordinal))
        {
            gear.Name = name;
            SaveGearChanges("GEAR 已重命名");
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
            UpdateCurveStatus("GEAR 占空比必须是 0–100 的整数");
            return;
        }

        int rpm = FanCurve.DutyToRpm(duty);
        if (gear.Rpm != rpm)
        {
            gear.Rpm = rpm;
            // v4：挡位占空比变了，按稳定 GearId 归属的学习偏移作废
            _library.ResetLearning(SmartBaseKey.ForGear(gear.Id));
            SaveGearChanges($"GEAR 已更新为 {duty}% · {rpm:N0} RPM");
            _ = SyncGearEditToDeviceAsync(gear);
        }
    }

    /// <summary>
    /// 挡位的占空比改了之后让设备跟着用新值（C16、E9）：时间表接管中以它为目标的时段重发 #SCHED d新值 原来的末位；
    /// 不在接管时，设备正以它为基础（上报的 gear 序号对得上）就补发 #BASE 序号 新风速——智能开着时输出仍由智能决定，
    /// 设备记住的基础风速已经是新值。没连接或在校准中就只存本地。
    /// </summary>
    private async Task SyncGearEditToDeviceAsync(GearProfile gear)
    {
        if (!_isEnhanced ||
            _serialClient.State != ConnectionState.Connected ||
            _deviceState is null ||
            _noiseCalibrationRunning)
        {
            return;
        }

        if (IsScheduleTakeoverActive)
        {
            if (_scheduleOccurrence is { } current && IsGearTarget(current.Entry, gear.No))
            {
                AppendLog(LogLevel.Info, $"软件操作：接管目标 GEAR {gear.No} 改为 {gear.DutyPercent}%，重发 #SCHED");
                await EnterScheduleTakeoverAsync(current, "软件操作");
            }

            return;
        }

        if (_deviceState is { IsManual: true, GearNumber: var lit } && lit == gear.No)
        {
            string no = gear.No.ToString(CultureInfo.InvariantCulture);
            string dutyText = gear.DutyPercent.ToString(CultureInfo.InvariantCulture);
            bool ok = await SendControlCommandAsync($"#BASE {no} {dutyText}");
            if (ok)
            {
                // 设备当前基础就是这个挡位：电脑端记录同步成新风速，重连不会拿旧值恢复
                SetComputerBase(ComputerBase.ForGear(gear.No, gear.DutyPercent));
            }

            AppendLog(
                ok ? LogLevel.Info : LogLevel.Warning,
                ok
                    ? $"软件操作：点亮的 GEAR {no} 已改为 {dutyText}%（#BASE {no} {dutyText}）"
                    : $"GEAR {no} 的新风速下发失败，设备仍是旧值");
        }
    }

    /// <summary>时间表条目的目标是不是这个挡位。</summary>
    private static bool IsGearTarget(ScheduleEntry entry, int gearNo) =>
        ScheduleTarget.TryParse(entry.Target, out ScheduleTargetKind kind, out int number) &&
        kind == ScheduleTargetKind.Gear &&
        number == gearNo;

    /// <summary>
    /// 删除挡位后设备该怎么改记（E8），要在挡位列表改动之前算：设备当前基础来自挡位时，
    /// 被删的正是它就保持风速、改记成自定义手动（#BASE 0 风速）；它排在被删的后面就把序号前移一位（#BASE 新序号 风速）。
    /// </summary>
    private GearResync? GearResyncForRemovedGear(int removedIndex)
    {
        if (_deviceState is not { IsManual: true, GearNumber: > 0 and var deviceGear } state ||
            removedIndex < 0 ||
            removedIndex + 1 > _library.Gears.Count)
        {
            return null;
        }

        if (deviceGear == removedIndex + 1)
        {
            return new GearResync(deviceGear, 0, state.ManualDuty);
        }

        return deviceGear > removedIndex + 1
            ? new GearResync(deviceGear, deviceGear - 1, state.ManualDuty)
            : null;
    }

    /// <summary>
    /// 连接时按设备上报的 man 和 gear 核对（评审 P9、固件自述的风险 6）：设备记的挡位序号在表里不存在，
    /// 就改成自定义手动（#BASE 0 原风速）；挡位存在但风速和表里不一致，就按表里的风速补发 #BASE。
    /// 一致或设备是自定义手动时什么都不做。接管中交给每帧状态的补发时机，不打断接管。
    /// </summary>
    private void QueueGearCheckFromDevice(CoolerDeviceState state)
    {
        if (!state.IsManual || state.GearNumber <= 0)
        {
            return;
        }

        GearProfile? gear = _library.Gears.FirstOrDefault(g => g.No == state.GearNumber);
        if (gear is not null && gear.DutyPercent == state.ManualDuty)
        {
            return;
        }

        _pendingGearResync = gear is null
            ? new GearResync(state.GearNumber, 0, state.ManualDuty)
            : new GearResync(state.GearNumber, gear.No, gear.DutyPercent);
        _gearResyncAttempts = 0;
        _ = FlushGearResyncAsync();
    }

    /// <summary>
    /// 记下欠设备的 #BASE 并马上试一次；接管中不能发（E8），发不了的留着，之后每帧状态到来时条件满足再补。
    /// 上一条还没发成时设备仍停在它的起点上（或刚被它改到新序号），这一次的改记要接在它后面算，不能各算各的。
    /// </summary>
    private void QueueGearResync(GearResync? resync, int removedIndex)
    {
        if (_pendingGearResync is { } previous)
        {
            // 上一条要改到的序号同样受这一次删除影响：正是被删的那个就成了自定义手动，排在后面的再前移一位
            int ahead = previous.NewGearNo;
            int chained = ahead == 0 ? 0
                : ahead == removedIndex + 1 ? 0
                : ahead > removedIndex + 1 ? ahead - 1
                : ahead;
            resync = new GearResync(previous.OldGearNo, chained, previous.Duty, ahead);
        }

        if (resync is null)
        {
            return;
        }

        _pendingGearResync = resync;
        _gearResyncAttempts = 0;
        _ = FlushGearResyncAsync();
    }

    /// <summary>
    /// 把设备记住的挡位序号对回电脑的挡位表（E8）：不在时间表接管中、不在校准中、已连接时才发 #BASE。
    /// 设备的基础已经不是旧序号那个挡位（例如接管期间被按键改过）就作废；连发 3 次失败也作废并记日志。
    /// </summary>
    private async Task FlushGearResyncAsync()
    {
        if (_pendingGearResync is not { } pending ||
            _gearResyncInFlight ||
            IsScheduleTakeoverActive ||
            _noiseCalibrationRunning ||
            // 暂停推送期间固件拒收 #BASE；等恢复对账后再补（v3.3.2）
            _isPaused ||
            !_isEnhanced ||
            _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        if (_deviceState is not { IsManual: true, GearNumber: var deviceGear })
        {
            _pendingGearResync = null;
            return;
        }

        // 设备还在起点上，或者前一条补发已生效、停在了它改到的序号上，都对得上
        if (deviceGear != pending.OldGearNo &&
            (pending.AfterGearNo == 0 || deviceGear != pending.AfterGearNo))
        {
            _pendingGearResync = null;
            return;
        }

        _gearResyncInFlight = true;
        try
        {
            string command = $"#BASE {pending.NewGearNo.ToString(CultureInfo.InvariantCulture)} {pending.Duty.ToString(CultureInfo.InvariantCulture)}";
            bool ok = await SendControlCommandAsync(command);
            if (ok)
            {
                // 挡位重新编号/删除后设备的基础已改记：同步更新电脑端基础记录，重连不再拿旧序号恢复
                SetComputerBase(pending.NewGearNo == 0
                    ? ComputerBase.ForManual(pending.Duty)
                    : ComputerBase.ForGear(pending.NewGearNo, pending.Duty));

                // 发送期间又排进来新的一条（接着又删了挡位）时保留新的，下一帧状态到来再补
                if (_pendingGearResync == pending)
                {
                    _pendingGearResync = null;
                }

                AppendLog(
                    LogLevel.Info,
                    pending.NewGearNo == 0
                        ? $"软件操作：GEAR 已删除，设备保持 {pending.Duty}%，基础改记为 MANUAL（{command}）"
                        : $"软件操作：GEAR 重新编号，设备的基础改记为 GEAR {pending.NewGearNo}（{command}）");
            }
            else if (_pendingGearResync == pending && ++_gearResyncAttempts >= 3)
            {
                _pendingGearResync = null;
                AppendLog(LogLevel.Warning, $"GEAR 重新编号后的 {command} 连续 3 次下发失败，已放弃；重新应用一次 GEAR 即可对上");
            }
        }
        finally
        {
            _gearResyncInFlight = false;
        }
    }

    private void SaveGearChanges(string message)
    {
        bool saved = CurveLibraryStore.Save(_library);
        RebuildModeButtons();
        RebuildScheduleTargets();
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

    /// <summary>
    /// 曲线页挡位的“应用”等于点模式行的挡位段：走统一的切换入口发 #BASE，
    /// 智能开着也能用（输出仍由智能决定），接管中只提示，校准中拒绝。
    /// </summary>
    private async Task ApplyGearAsync(GearProfile gear)
    {
        if (_noiseCalibrationRunning)
        {
            UpdateCurveStatus("噪音校准进行中，暂不能应用 GEAR");
            return;
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected || _deviceState is null)
        {
            UpdateCurveStatus($"设备未连接，无法应用 GEAR {gear.Name}");
            return;
        }

        if (await SwitchToGearAsync(gear, "软件操作"))
        {
            UpdateCurveTempStatus();
            UpdateCurveStatus($"已应用 GEAR {gear.Name}：{gear.DutyPercent}% · {gear.Rpm:N0} RPM → #BASE {gear.No} {gear.DutyPercent}");
            return;
        }

        // 接管中被锁定时统一的入口已经弹过提示，这里只把页面状态写清楚
        UpdateCurveStatus(IsScheduleTakeoverActive
            ? "当前被时间表接管，点 SCHED 结束接管后再切换"
            : $"GEAR {gear.Name} 下发失败");
    }

    // === 智能调节 ===

    /// <summary>
    /// 把时间表目标或设备基础解析成基础身份键。
    /// 切换基础只换查表：旧基础的偏移不会带到新基础。
    /// </summary>
    private string? ResolveSmartBaseKey(ScheduleEntry? target, CoolerDeviceState? state)
    {
        if (target is not null &&
            ScheduleTarget.TryParse(target.Target, out ScheduleTargetKind kind, out int number))
        {
            return kind == ScheduleTargetKind.Slot
                ? _library.GetSlotBaseKey(number)
                : _library.GetGearBaseKey(number);
        }

        if (state is null)
        {
            return null;
        }

        if (state.IsManual)
        {
            return state.GearNumber > 0
                ? _library.GetGearBaseKey(state.GearNumber)
                : SmartBaseKey.Manual;
        }

        return _library.GetSlotBaseKey(state.SlotNumber);
    }

    /// <summary>
    /// 离线/暂停干跑用（计划 1.3）：基础身份改从 <see cref="PresetBaseRef"/> 解析
    /// （Slot→s:n、Gear→g:n、Manual→manual），与在线 ResolveSmartBaseKey 同一套键。
    /// </summary>
    private string? ResolveSmartBaseKey(ScheduleEntry? target, PresetBaseRef baseRef)
    {
        if (target is not null &&
            ScheduleTarget.TryParse(target.Target, out ScheduleTargetKind kind, out int number))
        {
            return kind == ScheduleTargetKind.Slot
                ? _library.GetSlotBaseKey(number)
                : _library.GetGearBaseKey(number);
        }

        if (baseRef.Manual)
        {
            return baseRef.GearNumber > 0
                ? _library.GetGearBaseKey(baseRef.GearNumber)
                : SmartBaseKey.Manual;
        }

        return _library.GetSlotBaseKey(baseRef.SlotNumber);
    }

    /// <summary>
    /// 停掉离线/暂停的智能干跑并复位预览引擎（不影响在线 _smartEngine 的样本与 ramp）。
    /// </summary>
    private void StopSmartPreview()
    {
        if (!_smartPreviewActive && !_smartPreviewSeeded)
        {
            return;
        }

        _smartPreviewActive = false;
        _smartPreviewSeeded = false;
        _previewEngine.Reset();
    }

    /// <summary>
    /// 智能条目标值的离线/暂停干跑（计划 1.3）：只在温度采样回调里每拍调用一次，保证 5Hz 的
    /// #STATE/#RPM 不会重复步进。用独立引擎，只取 Duty——不写学习偏移、不发 #DUTY、
    /// 不碰在线 _smartEngine；没有温度或没有基础时直接 return，保持最后显示值。
    /// </summary>
    private void UpdateSmartTargetPreview()
    {
        if (IsSpeedFlowLive)
        {
            // 在线由 ApplySmartControlAsync 写 _smartTargetDuty；回到在线就结束干跑会话
            StopSmartPreview();
            return;
        }

        if (!IsAutoSegmentLit)
        {
            StopSmartPreview();
            return;
        }

        float? temperature = GetCurveTemperature();
        PresetBaseRef? baseRef = ResolveBaseRef();
        if (!temperature.HasValue || baseRef is not { } resolvedBase)
        {
            return;
        }

        ScheduleEntry? target = IsScheduleTakeoverActive ? _scheduleOccurrence?.Entry : null;
        string? baseKey = ResolveSmartBaseKey(target, resolvedBase);
        SmartControlSettings settings = _library.BuildEffectiveSmart(baseKey);
        // 暂停时 _deviceState 仍在刷新：槽位优先用它上报的曲线、手动用它当前风速，与在线同一份；
        // 断开后为 null，槽位走 _library。基础风速未知时保持最后值，不能按 0% 算（评审 finding 1/4）。
        int? resolvedBaseDuty = ResolveBaseDuty(temperature.Value, resolvedBase, target, _deviceState);
        if (resolvedBaseDuty is not int baseDuty)
        {
            return;
        }

        if (!_smartPreviewActive)
        {
            _previewEngine.Reset();
            _smartPreviewActive = true;
        }

        if (!_smartPreviewSeeded)
        {
            // 进入干跑首拍：从最后显示值（没有就从基础目标）续算，第一拍只受一个采样周期的限额约束
            _previewEngine.ResumeFrom(_smartTargetDuty ?? baseDuty, SamplePeriodSeconds);
            _smartPreviewSeeded = true;
        }

        SmartDecision decision = _previewEngine.Evaluate(settings, temperature, baseDuty, DateTime.Now, _noiseProfile);
        _smartTargetDuty = decision.Duty;   // 只取 Duty；NextLearningOffsetPercent 不写回
    }

    /// <summary>
    /// 重建“基础覆盖”下拉框：所有槽位（按位置各自独立）、所有挡位（按稳定 Id）、手动。
    /// 只有槽位/挡位/曲线名称变化时才重建，避免每次状态帧刷新打断正在编辑的下拉框。
    /// </summary>
    private void RebuildSmartOverrideBases()
    {
        if (SmartOverrideBaseCombo is null)
        {
            return;
        }

        var signature = new System.Text.StringBuilder();
        signature.Append("S|").Append(_library.Slots.Count);
        for (int i = 0; i < _library.Slots.Count; i++)
        {
            SlotAssignment slot = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            signature.Append(';').Append(i).Append(':').Append(slot.ProfileId).Append('/').Append(slot.Name).Append('/').Append(profile?.Name);
        }

        signature.Append("|G|").Append(_library.Gears.Count);
        foreach (GearProfile gear in _library.Gears)
        {
            signature.Append(';').Append(gear.Id).Append(':').Append(gear.No).Append('/').Append(gear.Name).Append('/').Append(gear.DutyPercent);
        }

        string text = signature.ToString();
        if (string.Equals(text, _smartOverrideBasesSignature, StringComparison.Ordinal) &&
            SmartOverrideBases.Count > 0)
        {
            return;
        }

        _smartOverrideBasesSignature = text;
        string? keep = _selectedSmartOverrideKey;

        SmartOverrideBases.Clear();
        // 槽位按位置是独立基础：绑定同一条曲线的两个槽位也各自出现在下拉里（决策说明 1.2）
        for (int i = 0; i < _library.Slots.Count; i++)
        {
            string? key = _library.GetSlotBaseKey(i + 1);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            SlotAssignment slot = _library.Slots[i];
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            string display = profile is null || string.Equals(profile.Name, slot.Name, StringComparison.Ordinal)
                ? $"SLOT {i + 1} · {slot.Name}"
                : $"SLOT {i + 1} · {slot.Name}（{profile.Name}）";
            SmartOverrideBases.Add(new SmartBaseOption(key, display));
        }

        foreach (GearProfile gear in _library.Gears)
        {
            string? key = _library.GetGearBaseKey(gear.No);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            SmartOverrideBases.Add(new SmartBaseOption(key, $"GEAR {gear.No} · {gear.Name}（{gear.DutyPercent}%）"));
        }

        SmartOverrideBases.Add(new SmartBaseOption(SmartBaseKey.Manual, "MANUAL（自定义风速）"));

        string? selected = keep is not null && SmartOverrideBases.Any(o => string.Equals(o.Key, keep, StringComparison.OrdinalIgnoreCase))
            ? keep
            : SmartOverrideBases.FirstOrDefault()?.Key;
        _selectedSmartOverrideKey = selected;
        SmartOverrideBaseCombo.SelectedValue = selected;
        LoadSmartOverrideEditor();
    }

    /// <summary>把选中的基础覆盖装载到控件：目标温度可跟随全局，策略可跟随全局，学习偏移只读显示。</summary>
    private void LoadSmartOverrideEditor()
    {
        if (SmartOverrideFollowTargetCheckBox is null)
        {
            return;
        }

        string? key = _selectedSmartOverrideKey;
        bool valid = key is not null && SmartBaseKey.IsValid(key);

        _smartOverrideUiLoading = true;
        try
        {
            BaseOverride? overrides = valid ? _library.GetBaseOverride(key) : null;
            int? target = overrides?.TargetTemperatureC;
            bool followTarget = !target.HasValue;
            SmartOverrideFollowTargetCheckBox.IsChecked = followTarget;
            SmartOverrideFollowTargetCheckBox.IsEnabled = valid;
            SmartOverrideTargetSlider.Value = target ?? Smart.TargetTemperatureC;
            SmartOverrideTargetSlider.IsEnabled = valid && !followTarget;
            SmartOverrideTargetValueText.Text = followTarget
                ? string.Create(CultureInfo.InvariantCulture, $"跟随全局（{Smart.TargetTemperatureC} °C）")
                : string.Create(CultureInfo.InvariantCulture, $"{target} °C");

            SmartOverrideStrategyCombo.SelectedIndex = overrides?.Strategy switch
            {
                SmartStrategy.Balanced => 1,
                SmartStrategy.CoolingFirst => 2,
                SmartStrategy.QuietFirst => 3,
                _ => 0
            };
            SmartOverrideStrategyCombo.IsEnabled = valid;
            SmartOverrideLearningText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"学习偏移 {_library.GetLearningOffset(key):+0.0;-0.0;0.0}% / ±{SmartControlSettings.MaxLearningOffset:0}%");
        }
        finally
        {
            _smartOverrideUiLoading = false;
        }
    }

    private SmartStrategy? ParseOverrideStrategySelection() => SmartOverrideStrategyCombo.SelectedIndex switch
    {
        1 => SmartStrategy.Balanced,
        2 => SmartStrategy.CoolingFirst,
        3 => SmartStrategy.QuietFirst,
        _ => null
    };

    private void SmartOverrideBase_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_smartOverrideUiLoading ||
            sender is not ComboBox { SelectedValue: string key } ||
            key == _selectedSmartOverrideKey)
        {
            return;
        }

        _selectedSmartOverrideKey = key;
        LoadSmartOverrideEditor();
    }

    private void SmartOverrideFollowTarget_Changed(object sender, RoutedEventArgs e)
    {
        if (_smartOverrideUiLoading || _selectedSmartOverrideKey is not { } key || !SmartBaseKey.IsValid(key))
        {
            return;
        }

        bool follow = SmartOverrideFollowTargetCheckBox.IsChecked == true;
        int? target = follow ? null : (int)Math.Round(SmartOverrideTargetSlider.Value);
        _library.SetBaseOverride(key, target, ParseOverrideStrategySelection());
        SaveLibraryLight();
        _smartEngine.ResetRamp();
        _lastSmartSentDuty = null;
        AppendLog(
            LogLevel.Info,
            follow
                ? $"基础 {key} 的目标温度恢复跟随全局"
                : $"基础 {key} 的目标温度覆盖为 {target}°C");
        LoadSmartOverrideEditor();
    }

    private void SmartOverrideTargetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_smartOverrideUiLoading ||
            SmartOverrideFollowTargetCheckBox is null ||
            SmartOverrideFollowTargetCheckBox.IsChecked == true ||
            _selectedSmartOverrideKey is not { } key ||
            !SmartBaseKey.IsValid(key))
        {
            return;
        }

        int target = (int)Math.Round(e.NewValue);
        _library.SetBaseOverride(key, target, ParseOverrideStrategySelection());
        SmartOverrideTargetValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{target} °C");
        _smartEngine.ResetRamp();
        _lastSmartSentDuty = null;
        PersistLibrarySoon();
    }

    private void SmartOverrideStrategy_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_smartOverrideUiLoading || _selectedSmartOverrideKey is not { } key || !SmartBaseKey.IsValid(key))
        {
            return;
        }

        SmartStrategy? strategy = ParseOverrideStrategySelection();
        int? target = SmartOverrideFollowTargetCheckBox.IsChecked == true
            ? null
            : (int)Math.Round(SmartOverrideTargetSlider.Value);
        _library.SetBaseOverride(key, target, strategy);
        SaveLibraryLight();
        _smartEngine.ResetRamp();
        _lastSmartSentDuty = null;
        AppendLog(
            LogLevel.Info,
            strategy is null
                ? $"基础 {key} 的策略恢复跟随全局"
                : $"基础 {key} 的策略覆盖为{SmartStrategyInfo.DisplayName(strategy.Value)}");
    }

    private void SmartOverrideResetLearning_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSmartOverrideKey is not { } key || !SmartBaseKey.IsValid(key))
        {
            return;
        }

        _library.ResetLearning(key);
        SaveLibraryLight();
        _smartEngine.ResetRamp();
        _smartEngine.Reset();
        _lastSmartSentDuty = null;
        AppendLog(LogLevel.Info, $"已清零基础 {key} 的学习偏移（其它基础不受影响）");
        LoadSmartOverrideEditor();
        UpdateSmartUi();
    }

    private void SmartOverrideClear_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSmartOverrideKey is not { } key || !SmartBaseKey.IsValid(key))
        {
            return;
        }

        _library.ClearBaseOverride(key);
        SaveLibraryLight();
        _smartEngine.ResetRamp();
        _lastSmartSentDuty = null;
        AppendLog(LogLevel.Info, $"已清除基础 {key} 的目标/策略覆盖（学习偏移保留）");
        LoadSmartOverrideEditor();
        UpdateSmartUi();
    }

    /// <summary>状态帧/全局目标变化时只刷新标签，不重设正在拖动的滑块。</summary>
    private void RefreshSmartOverrideLabels()
    {
        if (SmartOverrideBaseCombo is null || SmartOverrideLearningText is null)
        {
            return;
        }

        RebuildSmartOverrideBases();
        string? key = _selectedSmartOverrideKey;
        BaseOverride? overrides = _library.GetBaseOverride(key);
        if (SmartOverrideFollowTargetCheckBox.IsChecked == true)
        {
            SmartOverrideTargetValueText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"跟随全局（{Smart.TargetTemperatureC} °C）");
        }
        else if (overrides?.TargetTemperatureC is int target)
        {
            SmartOverrideTargetValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{target} °C");
        }

        SmartOverrideLearningText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"学习偏移 {_library.GetLearningOffset(key):+0.0;-0.0;0.0}% / ±{SmartControlSettings.MaxLearningOffset:0}%");
        SmartOverrideSummaryText.Text = _library.BaseOverrides.Count == 0
            ? "未做覆盖的 SLOT / GEAR / MANUAL 都继承全局策略；覆盖只含目标温度与策略，不改变智能开关。"
            : $"未做覆盖的基础继承全局策略；当前有 {_library.BaseOverrides.Count} 个基础做了目标/策略覆盖。";
    }

    private void InitializeSmartPage()
    {
        LoadSmartControls();
        _smartOverrideUiLoading = false;
        UpdateSmartUi();
    }

    /// <summary>
    /// 把智能页装载为全局策略（v4：全局卡只编辑全局值；基础覆盖由单独的按基础模块编辑）。
    /// 接管中不要在这里换成时段配置——学习偏移按当前基础另外查表显示。
    /// 装载期间置 _smartUiLoading，控件事件不会反过来写配置；开关不在这里装，由 SyncSmartEnabledCheckBox 同步。
    /// </summary>
    private void LoadSmartControls()
    {
        if (SmartTargetSlider is null)
        {
            return;
        }

        SmartControlSettings config = Smart;
        _smartUiLoading = true;
        try
        {
            SmartTargetSlider.Value = config.TargetTemperatureC;
            SmartTargetValueText.Text = config.TargetText;
            SmartHysteresisText.Text = string.Create(CultureInfo.InvariantCulture, $"{config.HysteresisC} °C");
            SmartLearningCheckBox.IsChecked = config.LearningEnabled;
            SmartNoiseAwareCheckBox.IsChecked = config.NoiseAwareEnabled;
            SmartFilterComboBox.SelectedIndex = config.SpikeFilterSamples switch
            {
                <= 0 => 0,
                >= 5 => 2,
                _ => 1
            };
            SmartRiseBox.Text = config.MaxRisePercentPerSecond.ToString("0.#", CultureInfo.InvariantCulture);
            SmartFallBox.Text = config.MaxFallPercentPerSecond.ToString("0.#", CultureInfo.InvariantCulture);
            ApplyStrategySelection(config.Strategy);
        }
        finally
        {
            // 装载结束必须解除守卫：字段初始值就是 true，只在装载期间置真。
            // 恢复成 previousLoading 会让它永远是 true，智能页所有控件事件被静默丢弃。
            _smartUiLoading = false;
        }
    }

    private void ApplyStrategySelection(SmartStrategy strategy)
    {
        if (SmartStrategyPanel is null)
        {
            return;
        }

        foreach (object child in SmartStrategyPanel.Children)
        {
            if (child is RadioButton button)
            {
                button.IsChecked = string.Equals(button.Tag?.ToString(), strategy.ToString(), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>智能页的开关和模式行的 AUTO 段是同一个开关，都走 SetSmartEnabledAsync。</summary>
    private async void SmartEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_smartUiLoading || SmartEnabledCheckBox is null)
        {
            return;
        }

        await SetSmartEnabledAsync(SmartEnabledCheckBox.IsChecked == true, "软件操作");
    }

    private void SmartTargetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_smartUiLoading || SmartTargetValueText is null)
        {
            return;
        }

        SmartControlSettings config = Smart;
        config.TargetTemperatureC = (int)Math.Round(e.NewValue);
        SmartTargetValueText.Text = config.TargetText;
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

        SmartControlSettings config = Smart;
        if (!Enum.TryParse(tag, out SmartStrategy strategy) || config.Strategy == strategy)
        {
            return;
        }

        config.Strategy = strategy;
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
        SmartControlSettings config = Smart;
        if (config.SpikeFilterSamples == samples)
        {
            return;
        }

        config.SpikeFilterSamples = samples;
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
        SmartControlSettings config = Smart;
        if (isRise)
        {
            config.MaxRisePercentPerSecond = value;
        }
        else
        {
            config.MaxFallPercentPerSecond = value;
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

    private async void SmartApplyNow_Click(object sender, RoutedEventArgs e)
    {
        await ApplySmartControlAsync(GetCurveTemperature(), CancellationToken.None);
    }

    /// <summary>
    /// 基准风速条开始拖动（Thumb 的 DragStarted 里调用，接线在监控页拆成两条风速条之后）。
    /// 之后采样循环跳过智能计算：智能开着时设备保持当前风速，不会一边拖一边被智能改回去。
    /// 必须和 EndBaseDutyDragAsync 成对调用。
    /// </summary>
    private void BeginBaseDutyDrag()
    {
        if (_baseDutyDragging)
        {
            return;
        }

        _baseDutyDragging = true;
        UpdateSmartUi();
    }

    /// <summary>
    /// 基准风速条松手后的恢复（新基准已经用 #BASE 同步给设备之后调用，baseDuty 是刚下发的新基准）：
    /// 清掉拖动标志；全局智能开着时引擎只换续算起点——ResumeFrom，第一拍按一个采样周期的升降速限额过渡，
    /// 尖峰过滤和学习偏移都保留（E4）；然后立刻按新基准算一拍，不等下一个采样周期
    /// （设备对新基准的回显可能还没到，所以把新基准直接告诉这一拍）。
    /// 智能关着或已断开时只清标志，设备按新基准出风，不需要恢复。
    /// </summary>
    private async Task EndBaseDutyDragAsync(int baseDuty)
    {
        if (!_baseDutyDragging)
        {
            return;
        }

        _baseDutyDragging = false;
        // 只有实时才走在线续算；暂停/断开时 _deviceState 可能还在且残留 SmartOn，
        // 不能拿它改在线引擎的 ramp——离线只保存预设，交给干跑/恢复后的对账（计划 1.3）。
        if (IsSpeedFlowLive && _deviceState is { SmartOn: true } state)
        {
            _lastSmartSentDuty = null;
            _smartEngine.ResumeFrom(state.Duty, SamplePeriodSeconds);
            await ApplySmartControlAsync(GetCurveTemperature(), CancellationToken.None, baseDutyOverride: baseDuty);
        }

        UpdateSmartUi();
    }

    /// <summary>
    /// 智能调节的一拍：设备 smart 为 1（全局智能）或 sched 为 1 且该时段开了智能时才计算并发 #DUTY，
    /// 不再切换设备模式。takeoverOverride 用于 #SCHED 的 ACK 已到、状态回显还没到的那一帧；
    /// baseDutyOverride 用于基准风速条刚松手、设备还没报回新基准的那一拍。
    /// </summary>
    private async Task ApplySmartControlAsync(
        float? temperatureC,
        CancellationToken ct,
        ScheduleOccurrence? takeoverOverride = null,
        int? baseDutyOverride = null)
    {
        CoolerDeviceState? state = _deviceState;
        if (_isPaused ||
            _baseDutyDragging ||
            _noiseCalibrationRunning ||
            state is null ||
            _serialClient.State != ConnectionState.Connected ||
            !_isEnhanced)
        {
            return;
        }

        // 时间表接管中用该时段自己的配置，其余时候用全局配置
        ScheduleEntry? periodEntry = takeoverOverride?.Entry ?? (state.SchedOn ? _scheduleOccurrence?.Entry : null);
        bool running = state.SmartOn || (state.SchedOn && state.SchedSmart) || takeoverOverride is not null;
        if (!running)
        {
            UpdateSmartUi();
            return;
        }

        if (!temperatureC.HasValue)
        {
            UpdateSmartUi(null, "无有效温度，保持当前输出");
            return;
        }

        // 合成当前基础的有效策略：全局策略 → 基础覆盖（目标/策略）→ 该基础的学习偏移。
        // 时间表接管中基础取该时段目标；不在接管时取设备上报的底层基础。
        string? baseKey = ResolveSmartBaseKey(periodEntry, state);
        SmartControlSettings settings = _library.BuildEffectiveSmart(baseKey);
        // 不在接管时设备报的基础可能落后一帧，拖动松手的那一拍用电脑刚下发的新基准
        int baseDuty = periodEntry is null && baseDutyOverride is int draggedBase
            ? draggedBase
            : ResolveBaseDuty(temperatureC.Value, state, periodEntry);
        SmartDecision decision = _smartEngine.Evaluate(settings, temperatureC, baseDuty, DateTime.Now, _noiseProfile);
        // 智能条显示本拍目标（计划 1.3）：爬升/限速瞬间可与设备实际输出不同
        _smartTargetDuty = decision.Duty;

        // 学习偏移写回当前基础的身份，不写全局策略、也不跨基础搬
        if (Math.Abs(decision.NextLearningOffsetPercent - settings.LearningOffsetPercent) >= 0.01)
        {
            _library.SetLearningOffset(baseKey, decision.NextLearningOffsetPercent);
            PersistLibrarySoon();
        }

        // 直控时输出就是电脑最后一次下发的值；设备报的不是它（例如刚恢复运行）就重发一帧
        bool sent = false;
        if (_lastSmartSentDuty != decision.Duty || state.Duty != decision.Duty)
        {
            bool dutyOk = await _serialClient.SendCommandAsync(
                "#DUTY " + decision.Duty.ToString(CultureInfo.InvariantCulture), ct);
            if (dutyOk)
            {
                sent = true;
                _lastSmartSentDuty = decision.Duty;
            }
        }

        UpdateSmartUi(decision, null, sent);
    }

    /// <summary>
    /// 智能调节的基准值：槽位取曲线在当前温度下的值，挡位和手动取固定风速；
    /// 时间表接管中取该时段的目标（槽位目标按曲线，挡位目标按挡位风速）。
    /// 风速条和智能页也用这个方法，保证三处看到的基准一致。
    /// </summary>
    private int ResolveBaseDuty(float temperatureC, CoolerDeviceState state, ScheduleEntry? takeoverTarget) =>
        ResolveBaseDuty(temperatureC, PresetBaseRef.FromState(state), takeoverTarget, state) ?? state.Duty;

    /// <summary>
    /// 基础目标的基准值（计划 1.3）：同一算式供在线与离线/暂停干跑共用。
    /// 槽位曲线优先用 deviceState 上报的那份，没有就退回 _library；挡位优先挡位表，手动用记录值。
    /// 返回 null 表示“这一刻基础风速未知”（#MODE M 且无预设、槽位曲线缺失），
    /// 调用方必须保持最后值，不能按 0% 算（评审 finding 1）。
    /// </summary>
    private int? ResolveBaseDuty(
        float temperatureC,
        PresetBaseRef baseRef,
        ScheduleEntry? takeoverTarget,
        CoolerDeviceState? deviceState)
    {
        int slot = 0;
        int? fixedDuty = null;
        if (takeoverTarget is not null &&
            ScheduleTarget.TryParse(takeoverTarget.Target, out ScheduleTargetKind kind, out int number))
        {
            if (kind == ScheduleTargetKind.Slot)
            {
                slot = number;
            }
            else if (_library.Gears.FirstOrDefault(g => g.No == number) is { } targetGear)
            {
                fixedDuty = targetGear.DutyPercent;
            }
        }
        else if (baseRef.Manual)
        {
            if (baseRef.GearNumber > 0)
            {
                // 挡位基础优先挡位表，挡位被删时退回记录值
                fixedDuty = _library.Gears.FirstOrDefault(g => g.No == baseRef.GearNumber)?.DutyPercent
                            ?? (baseRef.Duty >= 0 ? baseRef.Duty : null);
            }
            else
            {
                // 先看本次会话离线拖动但未对账的预设（_computerBase 里还是旧值），再看记录值；
                // #MODE M（Duty=-1）优先用保存的预设（重连对账按它下发），没有预设才用设备当前手动风速。
                fixedDuty = ResolvePendingManualDuty()
                            ?? (baseRef.Duty >= 0
                                ? baseRef.Duty
                                : _settings.ManualPresetDutyPercent ?? deviceState?.ManualDuty);
            }
        }
        else
        {
            slot = baseRef.SlotNumber;
        }

        if (fixedDuty.HasValue)
        {
            return fixedDuty.Value;
        }

        IReadOnlyList<FanCurvePoint>? points = GetSlotPoints(deviceState, slot);
        if (points is null)
        {
            // 没有设备帧、也没有可用曲线：基础风速未知，交给调用方保持最后值，不能按 0% 算
            return deviceState?.Duty;
        }

        return FanCurve.RpmToDuty(FanCurve.Evaluate(points, temperatureC));
    }

    /// <summary>槽位的曲线点：优先用设备上报的那份（设备实际按它出风），没有再退回本地曲线库。</summary>
    private IReadOnlyList<FanCurvePoint>? GetSlotPoints(CoolerDeviceState? state, int slotNumber)
    {
        if (state is not null && slotNumber >= 1 && slotNumber <= state.Slots.Count)
        {
            return state.Slots[slotNumber - 1].Points;
        }

        if (slotNumber >= 1 && slotNumber <= _library.Slots.Count)
        {
            return _library.GetProfile(_library.Slots[slotNumber - 1].ProfileId)?.Points;
        }

        return null;
    }

    /// <summary>智能页「基准」一行的文字：当前基础；时间表接管中显示该时段的目标。</summary>
    private string DescribeSmartBase()
    {
        if (_deviceState is not { } state)
        {
            return "设备未连接";
        }

        if (IsScheduleTakeoverActive && _scheduleOccurrence is { } current)
        {
            return $"时间表目标：{ScheduleTarget.Describe(current.Entry.Target, _library)}";
        }

        return state.IsManual
            ? $"{DescribeBase(state)}（固定风速）"
            : $"{DescribeBase(state)}（按曲线）";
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

        // v4：智能页的全局卡显示/编辑全局策略；接管中是否运行由三态解析，学习偏移按当前基础查表
        bool takeover = IsScheduleTakeoverActive;
        SmartControlSettings config = Smart;
        // 条目被编辑后 occurrence.Key 变化，过期的临时覆盖先丢掉，横幅/forced/Inherit 判据才一致
        DropStaleScheduleSmartOverride();
        bool enabled = takeover && _scheduleOccurrence is { } currentEntry
            ? ResolveScheduleSmart(currentEntry.Entry)
            : Smart.Enabled;
        bool forced = takeover &&
                      (_scheduleOccurrence?.Entry.SmartMode is ScheduleSmartMode.ForceOn or ScheduleSmartMode.ForceOff ||
                       HasActiveScheduleSmartOverride);
        // 智能页的开关和模式行的 AUTO 段是同一个开关，接管开始、结束时跟着换
        SyncSmartEnabledCheckBox();
        bool smartConnected = _serialClient.State == ConnectionState.Connected;
        bool running = smartConnected && _deviceState is { } device && IsSmartActiveForUi(device);
        bool dragging = running && _baseDutyDragging;
        SmartStateText.Text = dragging
            ? "拖动基准中（智能暂停）"
            : running
                ? (forced ? "运行中（本时段强制开）" : takeover ? "运行中（时间表时段）" : "运行中")
                : !enabled
                    ? (forced ? "已挂起（本时段强制关）" : takeover ? "已挂起（本时段智能关）" : "已关闭")
                    : smartConnected
                        ? "已启用（等待设备确认）"
                        : "已启用（等待连接）";
        SmartStateText.Foreground = running && !dragging
            ? new SolidColorBrush(Color.FromRgb(52, 211, 153))
            : enabled
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : (Brush)FindResource("TextMutedBrush");

        // 常驻提示：接管中显示实际目标基础和智能覆盖来源；全局卡只编辑全局值
        if (SmartTakeoverBanner is not null)
        {
            if (takeover && _scheduleOccurrence is { } current)
            {
                string target = ScheduleTarget.Describe(current.Entry.Target, _library);
                SmartTakeoverBanner.Visibility = Visibility.Visible;
                bool effectiveSmart = ResolveScheduleSmart(current.Entry);
                SmartTakeoverText.Text = HasActiveScheduleSmartOverride
                    ? $"由时间表接管：{current.Entry.WindowText} → {target}。本时段临时{(effectiveSmart ? "开" : "关")}智能（仅本次，未保存到条目）；全局开关被本时段临时覆盖。"
                    : current.Entry.SmartMode switch
                    {
                        ScheduleSmartMode.ForceOn =>
                            $"由时间表接管：{current.Entry.WindowText} → {target}。本时段强制开智能，全局开关被本时段覆盖；这里的参数是全局策略，改完在接管结束后继续生效。",
                        ScheduleSmartMode.ForceOff =>
                            $"由时间表接管：{current.Entry.WindowText} → {target}。本时段强制关智能，全局开关被本时段覆盖，设备按目标基础出风。",
                        _ =>
                            $"由时间表接管：{current.Entry.WindowText} → {target}。本时段继承全局智能（当前{(Smart.Enabled ? "开" : "关")}）；这里的参数是全局策略。"
                    };
            }
            else
            {
                SmartTakeoverBanner.Visibility = Visibility.Collapsed;
            }
        }

        SmartTargetHintText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"目标 {config.TargetTemperatureC}°C · 迟滞 ±{config.HysteresisC}°C · {config.StrategyText}");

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
            SmartEffectiveText.Text = $"有效目标 {config.TargetTemperatureC}°C";
            SmartNoteText.Text = note ?? (running ? "等待有效温度" : "启用后由 PC 计算并下发占空比");
        }

        if (dragging)
        {
            SmartNoteText.Text = "正在拖动预设风速：智能暂停计算，设备保持当前风速；松手后按新的预设继续";
        }

        RefreshSmartOverrideLabels();
        SmartDeviceText.Text = _deviceState is null
            ? (_serialClient.State == ConnectionState.Connected ? "设备状态等待中" : "设备未连接")
            : $"设备：{DescribeControlState(_deviceState, compact: false)} · {_deviceState.Duty}% · {_deviceState.SlotCount} 个自动 SLOT";

        int? noiseCeiling = _noiseProfile is { IsUsable: true } profile
            ? profile.QuietCeilingDuty
            : null;
        if (SmartNoiseHintText is not null)
        {
            SmartNoiseHintText.Text = !config.NoiseAwareEnabled
                ? "已关闭：静音优先使用固定 92% 上限"
                : noiseCeiling is int hintCeiling
                    ? $"使用实测拐点 {hintCeiling}% 作为静音上限（误差 ≥ 8°C 自动解除）"
                    : "未校准：静音优先上限 92%；可在“噪音校准”页采样";
        }

        if (SmartNoiseText is not null)
        {
            if (!config.NoiseAwareEnabled)
            {
                SmartNoiseText.Text = "噪音上限：已关闭（固定 92%）";
            }
            else if (noiseCeiling is int ceiling)
            {
                string active = config.Strategy == SmartStrategy.QuietFirst &&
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

        UpdateSpeedBars();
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
        bool deviceReady = _serialClient.State == ConnectionState.Connected && _isEnhanced && _deviceState is not null;

        try
        {
            if (deviceReady)
            {
                NoiseProgressText.Text = "风扇停转中（约 5 秒）...";
                bool calOk = await BeginNoiseTakeoverAsync(2, cts.Token);
                bool dutyOk = calOk && await _serialClient.SendCommandAsync("#DUTY 0", cts.Token);
                if (!dutyOk)
                {
                    ShowNoiseMessage("无法让风扇停转（#CAL 2 / #DUTY 0 下发失败），环境底噪可能包含风扇声。", NoiseMessageTone.Warning);
                }
                else
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                }
            }
            else if (_serialClient.State == ConnectionState.Connected && _serialClient.IsFirmwareRejected)
            {
                ShowNoiseMessage("固件版本过旧，请先升级固件：现在无法停扇，测到的可能包含风扇声。", NoiseMessageTone.Warning);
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
            await EndNoiseTakeoverAsync();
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

        if (!_isEnhanced || _deviceState is null)
        {
            ShowNoiseMessage(
                _serialClient.IsFirmwareRejected
                    ? "固件版本过旧，请先升级固件后再校准。"
                    : "设备尚未就绪（等待固件握手），无法按阶梯采样。",
                NoiseMessageTone.Warning);
            return;
        }

        CancellationTokenSource cts = BeginNoiseOperation("准备停扇测底噪...");
        var points = new List<NoiseSamplePoint>();
        double ambientRms = 0;
        double ambientDbfs = 0;

        // 一开始就切到实时视图；底噪未测出前传 NaN，界面显示“环境底噪未测”
        ShowNoiseLiveProfile(microphone, points, double.NaN, 0);

        try
        {
            NoiseProgressText.Text = "接管风扇输出并停扇...";
            bool calOk = await BeginNoiseTakeoverAsync(1, cts.Token);
            bool stopOk = calOk && await _serialClient.SendCommandAsync("#DUTY 0", cts.Token);
            if (!stopOk)
            {
                cts.Token.ThrowIfCancellationRequested();
                ShowNoiseMessage("无法让风扇停转（#CAL 1 / #DUTY 0 下发失败），请检查连接后重试。", NoiseMessageTone.Error);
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
            await EndNoiseTakeoverAsync();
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
        // 校准期间无条件保持 #PING 心跳，不受温度有效性和暂停影响
        _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());
        UpdateControlAvailability();
        return _noiseCts;
    }

    private void EndNoiseOperation()
    {
        _noiseCalibrationRunning = false;
        SetNoiseBusyState(false);
        _noiseCts?.Dispose();
        _noiseCts = null;
        _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());
        UpdateControlAvailability();
        UpdateOledUi();
        UpdateNoiseUi();
    }

    /// <summary>
    /// 校准接管开始：#CAL 2 测底噪、#CAL 1 校准。设备只把输出交给电脑，基础、智能开关、时间表接管都不动，
    /// 所以这里只记下校准前是不是电脑直控（智能或时间表）以及当时的实际输出，结束后据此接回去。
    /// </summary>
    private async Task<bool> BeginNoiseTakeoverAsync(int calMode, CancellationToken ct)
    {
        CoolerDeviceState? state = _deviceState;
        _noiseDirectBefore = state is { SmartOn: true } or { SchedOn: true };
        _noiseOutputBefore = state?.Duty ?? 0;
        bool ok = await SendControlCommandAsync("#CAL " + calMode.ToString(CultureInfo.InvariantCulture), ct);
        _noiseTakeoverActive = ok;
        if (ok)
        {
            // 校准期间设备强制点亮、PC 开关禁用；这里补发一次点亮，校准结束后再恢复持久化状态
            _ = ApplyOledStateAsync("校准开始", forceOn: true);
        }

        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok
                ? $"噪音校准：已接管风扇输出（{(calMode == 2 ? "AMBIENT" : "CALIB")}），校准前输出 {_noiseOutputBefore}%"
                : "噪音校准：#CAL 下发失败，设备输出未被接管");
        return ok;
    }

    /// <summary>
    /// 校准接管结束：发 #CAL 0，设备自己回到校准前的样子。校准前设备处于智能或时间表直控时，
    /// 立刻补发一帧校准前实际输出的 #DUTY，并让引擎从它限速续算，不等下一个采样周期（E7）。
    /// </summary>
    private async Task EndNoiseTakeoverAsync()
    {
        if (!_noiseTakeoverActive)
        {
            return;
        }

        _noiseTakeoverActive = false;
        if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
        {
            AppendLog(LogLevel.Warning, "噪音校准结束：设备未连接，#CAL 0 未发出；设备离线后会自行退出校准");
            return;
        }

        bool ok = await SendControlCommandAsync("#CAL 0");
        AppendLog(ok ? LogLevel.Info : LogLevel.Warning, ok ? "噪音校准：已结束接管（#CAL 0）" : "噪音校准：#CAL 0 下发失败，设备离线后会自行退出校准");
        if (ok)
        {
            // 校准结束：设备从强制点亮恢复，PC 重新下发自己的持久化状态
            _ = ApplyOledStateAsync("校准结束");
        }

        if (!ok || !_noiseDirectBefore)
        {
            return;
        }

        int output = _noiseOutputBefore;
        bool dutyOk = await _serialClient.SendCommandAsync("#DUTY " + output.ToString(CultureInfo.InvariantCulture));
        if (dutyOk)
        {
            _lastSmartSentDuty = output;
        }

        // 引擎不复位：尖峰过滤和学习偏移都保留，第一拍按一个采样周期的升降速限额过渡
        _smartEngine.ResumeFrom(output, SamplePeriodSeconds);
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

    /// <summary>拖动排序进行中：不把拖到一半（或已取消但还没恢复）的顺序写进 profiles.json。</summary>
    private bool IsProfileDragActive => _gearDragActive || _slotDragActive || _scheduleDragActive;

    /// <summary>拖拽期间的轻量保存全部推迟，等提交/取消后统一落盘。</summary>
    private void SaveLibraryLight()
    {
        if (IsProfileDragActive)
        {
            _libraryPersistDeferred = true;
            _librarySaveTimer.Stop();
            return;
        }

        CurveLibraryStore.SaveLight(_library);
    }

    private void FlushDeferredLibrarySave()
    {
        if (!_libraryPersistDeferred)
        {
            return;
        }

        _libraryPersistDeferred = false;
        if (IsProfileDragActive)
        {
            return;
        }

        CurveLibraryStore.SaveLight(_library);
    }

    private void PersistLibrarySoon()
    {
        if (IsProfileDragActive)
        {
            _libraryPersistDeferred = true;
            _librarySaveTimer.Stop();
            return;
        }

        _librarySaveTimer.Stop();
        _librarySaveTimer.Start();
    }

    // === 时间表 ===

    private void InitializeSchedulePage()
    {
        _scheduleUiLoading = true;
        ScheduleMasterEnabled = _library.ScheduleMasterEnabled;
        ScheduleMasterToggle.IsChecked = _library.ScheduleMasterEnabled;
        RebuildScheduleTargets();
        _scheduleUiLoading = false;
        UpdateScheduleUi();
    }

    /// <summary>时间表行目标下拉的选项：槽位、挡位，外加目标已被删除的条目用的“（已删除）”占位项；内容没变时不重建。</summary>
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

        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (entry.TargetMissing)
            {
                signatureBuilder.Append('!').Append(entry.TargetDisplayKey).Append(';');
            }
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
                    ? $"SLOT {i + 1} · {slot.Name}"
                    : $"SLOT {i + 1} · {slot.Name}（{profile.Name}）"));
        }

        foreach (GearProfile gear in _library.Gears)
        {
            ScheduleTargets.Add(new ScheduleTargetOption(
                ScheduleTarget.GearKey(gear.No),
                $"GEAR {gear.No} · {gear.Name}（{gear.DutyPercent}% · {gear.Rpm:N0} RPM）"));
        }

        // 目标已被删除的条目：给一个“（已删除）”占位项，下拉框不会把同序号的新槽位/挡位当成它还在用的目标（E10）
        var placeholderKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (ScheduleEntry entry in _library.Schedules)
        {
            if (entry.TargetMissing && placeholderKeys.Add(entry.TargetDisplayKey))
            {
                ScheduleTargets.Add(new ScheduleTargetOption(entry.TargetDisplayKey, entry.TargetText));
            }
        }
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

    /// <summary>
    /// 时间表总开关：关闭立即退出接管（不记让出）、停止评估、行开关只读、计划保留预览；
    /// 打开时立即重新评估（在时段内且未让出就接管），不动已让出记录。
    /// </summary>
    private async void ScheduleMaster_Changed(object sender, RoutedEventArgs e)
    {
        if (_scheduleUiLoading || ScheduleMasterToggle is null)
        {
            return;
        }

        await ApplyScheduleMasterAsync(ScheduleMasterToggle.IsChecked == true, "软件操作", deviceOrigin: false);
    }

    /// <summary>
    /// 时间表总开关的共用入口（页面开关和设备端长按请求都走这里）：
    /// 关→开：启动定时器并立即评估，不清让出键；开→关：停止评估、清待接管，接管中退出但不记让出、保留已有让出键。
    /// </summary>
    private async Task ApplyScheduleMasterAsync(bool enabled, string source, bool deviceOrigin)
    {
        if (_library.ScheduleMasterEnabled == enabled)
        {
            return;
        }

        _library.ScheduleMasterEnabled = enabled;
        ScheduleMasterEnabled = enabled;
        _scheduleUiLoading = true;
        try
        {
            ScheduleMasterToggle.IsChecked = enabled;
        }
        finally
        {
            _scheduleUiLoading = false;
        }

        ScheduleMasterStateText.Text = enabled ? "已启用" : "已关闭";
        ScheduleApplyNowButton.IsEnabled = enabled && IsScheduleTakeoverActive;
        SaveLibraryLight();

        string notice;
        ToastTone tone = ToastTone.Info;
        if (enabled)
        {
            _scheduleTimer.Start();
            AppendLog(LogLevel.Info, $"{source}：时间表总开关已打开，立即重新评估");
            await EvaluateScheduleAsync();

            DeviceScheduleState display = ResolveScheduleDisplayState();
            bool yielded = display == DeviceScheduleState.Yielded;
            SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, masterEnabled: true);
            bool hasActive = plan.GetRawActive(DateTime.Now) is not null;
            notice = yielded
                ? "时间表总开关已开启；当前时段已让出，不会接管"
                : hasActive
                    ? "时间表总开关已开启，立即接管当前时段"
                    : "时间表总开关已开启；当前无生效时段，等待下一时段";
            if (!hasActive)
            {
                tone = ToastTone.Info;
            }
        }
        else
        {
            _scheduleTimer.Stop();
            ClearPendingScheduleEntry();
            AppendLog(LogLevel.Info, $"{source}：时间表总开关已关闭，停止评估并退出接管（不记让出）");

            bool deviceStillInSched =
                _serialClient.State == ConnectionState.Connected && _deviceState is { SchedOn: true };
            bool wasInTakeover = IsScheduleTakeoverActive || deviceStillInSched;
            if (wasInTakeover)
            {
                await ExitScheduleTakeoverAsync("时间表总开关关闭", yieldPeriod: false);
            }

            SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, masterEnabled: false);
            ScheduleOccurrence? rawActive = plan.GetRawActive(DateTime.Now);
            bool hasActive = rawActive is not null;
            bool yielded = rawActive is { } activeNow &&
                           _scheduleYieldKeys.Contains(ScheduleYieldKey(activeNow));
            notice = wasInTakeover
                ? "时间表总开关已关闭，已退出当前接管（未记让出）"
                : yielded
                    ? "时间表总开关已关闭；当前时段已让出，让出状态保留"
                    : hasActive
                        ? "时间表总开关已关闭；当前时段不再执行"
                        : "时间表总开关已关闭；当前无生效时段";
            tone = ToastTone.Warning;
        }

        AppendLog(LogLevel.Info, $"{source}：{notice}");
        if (deviceOrigin)
        {
            ShowNotice(notice, tone, "device-schedmaster", source: "设备端", deviceOrigin: true, writeLog: false);
        }

        UpdateModeButtonsFromState();
        UpdateScheduleUi();
        UpdateSmartUi();
        _ = SyncScheduleDisplayStateAsync();
    }

    /// <summary>
    /// 清“待接管”及它的失败标记。总开关关闭、下发失败、退出接管（<see cref="ClearScheduleTakeoverState"/>）、
    /// 删除条目、重连对账发现没有生效窗口、关闭程序都走这里，避免残留“待应用”提示。
    /// 断开连接不清（计划 1.3：保留待接管记录，到重连时再按时段对账）。
    /// </summary>
    private void ClearPendingScheduleEntry()
    {
        _pendingScheduleEntry = null;
        _pendingScheduleSendFailed = false;
    }

    private void AddScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureScheduleCapacity())
        {
            return;
        }

        string target = ScheduleTargets.Count > 0 ? ScheduleTargets[0].Key : ScheduleTarget.SlotKey(1);
        _library.Schedules.Add(new ScheduleEntry { Target = target });
        SaveLibraryLight();
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
        AppendLog(LogLevel.Info, "已添加时间表时段（默认 08:00–18:00 工作日，排在列表末尾）");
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

        SaveLibraryLight();
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    /// <summary>
    /// 时间表行的“智能”三态下拉框：继承 = 跟随全局开关，强制开/强制关 = 覆盖全局。
    /// 这一条正被接管时立即重发 #SCHED；其它时段只是把三态记进时间表。
    /// 下拉框用 OneWay 绑定，写入由这里统一完成，失败时能回滚到改之前的值。
    /// </summary>
    private async void ScheduleSmartMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_scheduleUiLoading ||
            sender is not ComboBox { DataContext: ScheduleEntry entry } box ||
            box.SelectedValue is not ScheduleSmartMode mode ||
            mode == entry.SmartMode)
        {
            // 绑定刷新回来的同一个值不重复保存；未变化时也不重发 #SCHED
            return;
        }

        // 校准期间输出归校准管，不改智能三态：把下拉框拨回条目当前值
        if (_noiseCalibrationRunning)
        {
            box.SelectedValue = entry.SmartMode;
            AppendLog(LogLevel.Info, "校准期间不改时间表智能三态，已忽略");
            return;
        }

        await SetScheduleEntrySmartModeAsync(entry, mode, "软件操作");
    }

    /// <summary>用户在时间表行重新选目标：写入并清除“目标已删除”（E10）；选回同一个序号也算，这时那个序号已是别的槽位或挡位。</summary>
    private void ScheduleTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_scheduleUiLoading ||
            sender is not ComboBox { DataContext: ScheduleEntry entry, SelectedValue: string key })
        {
            return;
        }

        if (!ScheduleTarget.TryParse(key, out _, out _) ||
            (!entry.TargetMissing && string.Equals(entry.Target, key, StringComparison.Ordinal)))
        {
            return;
        }

        entry.Target = key;
        entry.TargetMissing = false;
        SaveLibraryLight();
        RebuildScheduleTargets();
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

        // 复制插入原条目正下方（同优先级相邻，新增才放列表末尾）
        int index = _library.Schedules.IndexOf(entry);
        ScheduleEntry copy = entry.Clone();
        if (index >= 0)
        {
            _library.Schedules.Insert(index + 1, copy);
        }
        else
        {
            _library.Schedules.Add(copy);
        }

        SaveLibraryLight();
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    /// <summary>
    /// 时间表行两步删除：第一次点 − 变成红色 ×，第二次点才删除；无超时，点页面其它位置复位。
    /// 删除按钮在卡片外，所以这里只需要处理这一行。
    /// </summary>
    private void ScheduleDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ScheduleEntry entry)
        {
            return;
        }

        if (!ReferenceEquals(_scheduleDeleteTarget, entry))
        {
            DisarmScheduleDelete();
            _scheduleDeleteTarget = entry;
            entry.DeleteArmed = true;
            return;
        }

        DisarmScheduleDelete();
        _library.Schedules.Remove(entry);
        if (ReferenceEquals(_pendingScheduleEntry, entry))
        {
            ClearPendingScheduleEntry();
        }

        SaveLibraryLight();
        UpdateScheduleUi();
        _ = EvaluateScheduleAsync();
    }

    private void DisarmScheduleDelete()
    {
        if (_scheduleDeleteTarget is not null)
        {
            _scheduleDeleteTarget.DeleteArmed = false;
            _scheduleDeleteTarget = null;
        }
    }

    /// <summary>
    /// 复位所有行的两步删除（槽位/挡位/时间表共用）；点页面其它位置时调用。
    /// 没有超时计时器，只有再点一次同一个删除按钮或点别处才会复位。
    /// </summary>
    private void DisarmRowDeletes()
    {
        DisarmScheduleDelete();

        if (_slotDeleteTarget is not null)
        {
            _slotDeleteTarget.DeleteArmed = false;
            _slotDeleteTarget = null;
        }

        if (_gearDeleteTarget is not null)
        {
            _gearDeleteTarget.DeleteArmed = false;
            _gearDeleteTarget = null;
        }
    }

    /// <summary>一次时间表评估的结果；供“重新下发当前时段”在按钮旁给出反馈。</summary>
    private enum ScheduleApplyResult
    {
        Applied,
        NoActivePeriod,
        NotInTakeover,
        DeviceNotReady,
        Busy,
        Paused,
        Failed
    }

    /// <summary>“重新下发当前时段”：只在接管中可用（按钮随之启用/禁用）；点的时候没有生效时段则提示。</summary>
    private async void ScheduleApplyNow_Click(object sender, RoutedEventArgs e)
    {
        ScheduleApplyResult result = await EvaluateScheduleAsync(force: true);

        // 定时评估是静默的；手动点击必须说清楚做了什么、为什么没做
        if (result == ScheduleApplyResult.NoActivePeriod)
        {
            ShowNotice("当前没有生效中的时段", ToastTone.Warning, NoPeriodNoticeKey, source: "时间表");
        }

        (string message, bool ok) = result switch
        {
            ScheduleApplyResult.Applied => ("已重新下发当前时段", true),
            ScheduleApplyResult.NoActivePeriod => ("当前没有生效中的时段", false),
            ScheduleApplyResult.NotInTakeover => ("当前不在时间表接管中，没有可重新下发的时段", false),
            ScheduleApplyResult.DeviceNotReady => ("设备未连接", false),
            ScheduleApplyResult.Busy => ("正在执行其他操作，稍后重试", false),
            ScheduleApplyResult.Paused => ("已暂停或没有有效温度，时间表暂不评估", false),
            _ => ("下发失败，详见日志", false)
        };
        ShowHeaderFeedback(ScheduleHeaderFeedback, ScheduleHeaderFeedbackText, message, ok);
    }

    /// <summary>
    /// 定时评估（每 10 秒）：有该接管的时段就进入，连续时段直接切换；没有了就退出接管。
    /// 设备未就绪时记为待应用，连上后由首帧 #STATE 的对账重新下发。
    /// </summary>
    private async Task<ScheduleApplyResult> EvaluateScheduleAsync(bool force = false)
    {
        if (_scheduleApplying || _noiseCalibrationRunning)
        {
            return ScheduleApplyResult.Busy;
        }

        // 拖动排序期间不评估：列表顺序仍是临时的，松手保存后统一刷新（避免接管目标跟着鼠标跳）
        if (_scheduleDragActive)
        {
            return ScheduleApplyResult.Busy;
        }

        // 总开关关闭：不评估、不到点接管（界面保留计划预览）
        if (!_library.ScheduleMasterEnabled)
        {
            UpdateScheduleUi();
            return ScheduleApplyResult.NoActivePeriod;
        }

        _scheduleApplying = true;
        try
        {
            // 槽位表正在等同步：目标的新序号要等设备换上新表才有意义，同步完成后由 SendSlotsAsync 重发
            if (!force && _slotsSyncTimer.IsEnabled)
            {
                return ScheduleApplyResult.Busy;
            }

            DateTime now = DateTime.Now;
            ScheduleOccurrence? active = GetScheduleCandidate(now);

            // 接管记忆和当前窗口脱节（暂停/离线期间跨过了时段边界）：旧窗口已经结束，不能继续把它显示成“接管中”，
            // 否则点 SCHED 只让出过期窗口的键，恢复后当前窗口又被接管。实时可下发时由后面的 Enter 直接覆盖（保持原行为）；
            // 这里只处理不能下发的状态：本地结束旧接管，当前窗口记待应用或等用户点 SCHED 本地进入
            //（进入接管仍要求实时连接，计划 1.3）。没有有效温度时也不能进入接管，所以和暂停一样按非实时处理；
            // 退出本身允许下发（Exit 自己的门禁只看连接与暂停）。
            // 比较用让出键（时段 Id + 窗口开始），不用 occurrence.Key：后者含目标/三态，编辑当前时段会让 Key 变但窗口没变。
            bool canPush = _serialClient.State == ConnectionState.Connected && _isEnhanced && !_isPaused && _lastSampleHadData;
            if (!canPush &&
                active is not null &&
                _scheduleOccurrence is { } staleOccurrence &&
                !string.Equals(ScheduleYieldKey(staleOccurrence), ScheduleYieldKey(active), StringComparison.Ordinal))
            {
                AppendLog(
                    LogLevel.Info,
                    $"时间表：接管记忆里的窗口（{staleOccurrence.Entry.WindowText}）已不是当前窗口（{active.Entry.WindowText}），本地结束旧接管");
                await ExitScheduleTakeoverAsync("时间表窗口已变化", yieldPeriod: false);
                _pendingScheduleEntry = active.Entry;
                _pendingScheduleSendFailed = false;
                UpdateScheduleUi();
            }

            // 接管中的时段出了变故、又没有别的时段可接时的退出原因。被取消启用的和点 SCHED 退出一样记让出，
            // 本窗口不再接管；被删除的条目不会再是候选；目标被删的等用户在那一行重新选目标（E10、E13）
            string exitReason = "时间表时段结束";
            if (_scheduleOccurrence is { } currentEntry)
            {
                if (!_library.Schedules.Contains(currentEntry.Entry))
                {
                    exitReason = "时间表时段被删除";
                }
                else if (!currentEntry.Entry.Enabled)
                {
                    exitReason = "时间表时段被取消启用";
                    AddScheduleYieldKey(ScheduleYieldKey(currentEntry));
                }
                else if (currentEntry.Entry.TargetMissing)
                {
                    exitReason = "时间表目标被删除";
                }
            }

            if (active is null)
            {
                // 退出命令刚发出、设备的回显还没到的那几秒不算：那时设备上报的 sched 还是 1
                bool deviceStillInSched = _serialClient.State == ConnectionState.Connected &&
                                          _deviceState is { SchedOn: true } &&
                                          !IsScheduleExitInFlight;
                bool inTakeover = IsScheduleTakeoverActive || deviceStillInSched;
                if (_pendingScheduleEntry is not null)
                {
                    ClearPendingScheduleEntry();
                    AppendLog(LogLevel.Info, "待应用的时间表时段已结束或已让出，待应用记录已清除");
                }

                if (inTakeover)
                {
                    await ExitScheduleTakeoverAsync(exitReason, yieldPeriod: false);
                }

                UpdateScheduleUi();
                UpdateSmartUi();
                return ScheduleApplyResult.NoActivePeriod;
            }

            // 暂停推送或最近一次采样没有温度时心跳是关的，设备满 20 秒会自己清掉时间表接管（固件 4.1.1）。
            // 这个门禁只挡“进入接管”，必须放在 active 为空（窗口已过）的分支之后：那时允许本地结束接管，
            // 否则过期窗口会一直亮着 SCHED；也不能整个删掉 !_lastSampleHadData，否则没有温度时又自动接管，
            // 与设备 20 秒自动清接管形成重入循环。恢复推送后由 TogglePause 触发一次评估；
            // 重连接管仍由 ReconcileAfterReconnectAsync 负责。
            if (_isPaused || !_lastSampleHadData)
            {
                return ScheduleApplyResult.Paused;
            }

            // “重新下发当前时段”只在接管中可用：有生效时段但没在接管（例如已让出）时什么都不做
            if (force && !IsScheduleTakeoverActive)
            {
                return ScheduleApplyResult.NotInTakeover;
            }

            if (!force &&
                _scheduleOccurrence is not null &&
                string.Equals(_appliedScheduleKey, active.Key, StringComparison.Ordinal))
            {
                // 已经接管且同一时段：设备状态就是准的，清掉可能残留的“待应用”记录
                ClearPendingScheduleEntry();
                UpdateScheduleUi();
                return ScheduleApplyResult.Applied;
            }

            if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
            {
                bool alreadyPending = ReferenceEquals(_pendingScheduleEntry, active.Entry);
                _pendingScheduleEntry = active.Entry;
                _pendingScheduleSendFailed = false;
                if (!alreadyPending)
                {
                    AppendLog(
                        LogLevel.Info,
                        $"时间表到点（{active.Entry.WindowText} → {ScheduleTarget.Describe(active.Entry.Target, _library)}），设备未就绪，记为待应用");
                }

                UpdateScheduleUi();
                return ScheduleApplyResult.DeviceNotReady;
            }

            bool applied = await EnterScheduleTakeoverAsync(active, force ? "软件操作" : "时间表");
            if (applied && !_library.ScheduleMasterEnabled)
            {
                // 下发期间总开关被关闭：立刻退出（不记让出），避免“关掉后又被评估拉回接管”
                await ExitScheduleTakeoverAsync("时间表总开关关闭", yieldPeriod: false);
                return ScheduleApplyResult.NoActivePeriod;
            }

            return applied ? ScheduleApplyResult.Applied : ScheduleApplyResult.Failed;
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

    private void UpdateScheduleUi()
    {
        if (ScheduleNextText is null)
        {
            return;
        }

        // 拖动排序期间保持原计划卡片不动，松手后再刷新（点/冲突提示同理）
        if (_scheduleDragActive)
        {
            return;
        }

        // 运行时和界面共用同一套最终计划：列表顺序 = 优先级，让出键来自 config.json
        SchedulePlanResult plan = SchedulePlan.Build(_library.Schedules, _library.ScheduleMasterEnabled);
        bool master = _library.ScheduleMasterEnabled;
        DateTime now = DateTime.Now;
        // 条目被编辑后 occurrence.Key 变化，过期的临时 ssmart 先丢掉，避免摘要与实际一致性问题
        DropStaleScheduleSmartOverride();

        ScheduleOccurrence? rawActive = plan.GetRawActive(now);      // 当前时段（忽略总开关/让出）
        ScheduleOccurrence? next = master
            ? plan.GetNext(now, yieldedKeys: _scheduleYieldKeys)
            : plan.GetRawNext(now);

        ScheduleMasterStateText.Text = master ? "已启用" : "已关闭";
        ScheduleApplyNowButton.IsEnabled = master && IsScheduleTakeoverActive;
        ScheduleApplyNowButton.ToolTip = master
            ? "只在时间表接管中可用：把当前时段的目标和智能开关重新下发给设备"
            : "时间表总开关已关闭，重新下发不可用";

        if (ScheduleEmptyText is not null)
        {
            ScheduleEmptyText.Visibility = _library.Schedules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // 行左侧竖条：只高亮一行。绿 = 正在接管，琥珀 = 当前时段但未执行（让出/待应用/总开关关闭）
        bool takeoverHighlight = IsScheduleTakeoverActive && master;
        ScheduleEntry? accentEntry = takeoverHighlight
            ? _scheduleOccurrence?.Entry
            : rawActive?.Entry;
        string accentKey = takeoverHighlight ? "Green" : rawActive is null ? "None" : "Amber";
        foreach (ScheduleEntry entry in _library.Schedules)
        {
            entry.RowAccentKey = ReferenceEquals(entry, accentEntry) ? accentKey : "None";
        }

        // 摘要计数（按最终计划统计；停用/目标已删除/未选星期不参与覆盖计算）
        // “启用 N 条”的四个分项只统计启用条目：有效/部分/完全被覆盖 + 未生效（目标已删除、
        // 未选星期、时间无效），四项之和恰好等于 N；停用条目单独计数，不混进分项。
        int enabledCount = _library.Schedules.Count(e => e.Enabled);
        int appliedCount = plan.Entries.Count(s => s.Status == SchedulePlanStatus.Applied);
        int partialCount = plan.Entries.Count(s => s.Status == SchedulePlanStatus.PartiallyCovered);
        int fullyCount = plan.Entries.Count(s => s.Status == SchedulePlanStatus.FullyCovered);
        int disabledCount = _library.Schedules.Count(e => !e.Enabled);
        int inactiveCount = enabledCount - appliedCount - partialCount - fullyCount;
        int missingCount = _library.Schedules.Count(e => e.TargetMissing);
        int noDaysCount = _library.Schedules.Count(e => !e.TargetMissing && !e.HasAnyDay);

        ScheduleSummaryText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"总开关：{(master ? "已启用" : "已关闭")} · 启用 {enabledCount} 条（有效 {appliedCount} / 部分 {partialCount} / 完全被覆盖 {fullyCount} / 未生效 {inactiveCount}）· 停用 {disabledCount} 条 · 目标已删除 {missingCount} 条 · 未选星期 {noDaysCount} 条");

        string runState;
        if (!master)
        {
            runState = "总开关已关闭，不执行";
        }
        else if (IsScheduleTakeoverActive)
        {
            runState = "接管中";
        }
        else if (rawActive is null)
        {
            runState = _library.Schedules.Count > 0 && _library.Schedules.All(e => !e.Enabled)
                ? "全部停用"
                : "无生效时段";
        }
        else if (_scheduleYieldKeys.Contains(ScheduleYieldKey(rawActive.Entry, rawActive.Start)))
        {
            runState = "已让出（本时段不再接管）";
        }
        else if (_serialClient.State != ConnectionState.Connected || !_isEnhanced)
        {
            runState = "待应用（设备未连接）";
        }
        else if (_pendingScheduleEntry is not null)
        {
            // 连接正常却下发失败：不能写成“设备未连接”，否则用户会去查连接
            runState = _pendingScheduleSendFailed
                ? "待应用（下发失败，稍后重试）"
                : "待应用";
        }
        else
        {
            runState = "待应用";
        }

        if (rawActive is null)
        {
            ScheduleActiveText.Text = $"当前时段：无（保持现有基础） · 运行态：{runState}";
        }
        else
        {
            // 总开关关闭时 runState 已经是“总开关已关闭，不执行”，末尾只标注预览，避免同一句话重复两次
            string activeTail = master
                ? ScheduleService.FormatRemaining(rawActive.End, now)
                : $"{ScheduleService.FormatRemaining(rawActive.End, now)}（仅预览）";
            ScheduleActiveText.Text =
                $"当前时段：{rawActive.Entry.DaysText} · {rawActive.Entry.WindowText} · " +
                $"{ScheduleTarget.Describe(rawActive.Entry.Target, _library)} · 运行态：{runState} · " +
                activeTail;
        }

        if (next is null)
        {
            ScheduleNextText.Text = master
                ? "下一条生效：没有启用的时段"
                : "下一条生效：没有参与计划的时间段（不执行）";
        }
        else
        {
            ScheduleNextText.Text =
                $"下一条生效{(master ? string.Empty : "（不执行）")}：" +
                $"{ScheduleService.FormatRelative(next.Start, now)} · {next.Entry.DaysText} · " +
                $"{ScheduleService.FormatOccurrenceWindow(next.Start, next.End)} · " +
                $"{ScheduleTarget.Describe(next.Entry.Target, _library)}";
        }

        if (master && _pendingScheduleEntry is not null && _scheduleOccurrence is null)
        {
            SchedulePendingText.Visibility = Visibility.Visible;
            SchedulePendingText.Text =
                $"待接管：{_pendingScheduleEntry.WindowText} → {ScheduleTarget.Describe(_pendingScheduleEntry.Target, _library)}（设备就绪后自动接管）";
        }
        else
        {
            SchedulePendingText.Visibility = Visibility.Collapsed;
        }

        ScheduleDeviceText.Text = !master
            ? "总开关已关闭：时间表不评估、不接管；行启用开关只读"
            : _serialClient.State != ConnectionState.Connected
                ? "设备未连接：到点只记录待接管，连上后补发"
                : !_isEnhanced
                    ? (_serialClient.IsFirmwareRejected ? "固件版本过旧：时间表无法下发" : "设备已连接：等待固件握手")
                    : "设备已就绪：到点由时间表接管";

        UpdateSchedulePlanCard(plan, master);
        UpdateSyncBadge();
        UpdateRowActivityIndicators();
    }

    /// <summary>
    /// “最终执行计划”卡片：按星期组合分组的最终区间 + 冲突汇总。计划或目标名称变化时才重建行，
    /// 避免每帧设备状态都重排界面。
    /// </summary>
    private void UpdateSchedulePlanCard(SchedulePlanResult plan, bool master)
    {
        string planKey = plan.Signature + "|" + _scheduleTargetsSignature;
        if (!string.Equals(planKey, _schedulePlanSignature, StringComparison.Ordinal))
        {
            _schedulePlanSignature = planKey;
            SchedulePlanRows.Clear();
            foreach (SchedulePlanGroup group in plan.Groups)
            {
                string target = ScheduleTarget.Describe(group.Entry.Target, _library);
                SchedulePlanRows.Add(
                    $"{group.DaysText} {group.WindowText} → {target}{ScheduleSmartInfo.PlanSuffix(group.SmartMode)}");
            }
        }

        SchedulePlanEmptyText.Visibility = plan.Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SchedulePlanMasterOffText.Visibility = master ? Visibility.Collapsed : Visibility.Visible;
        SchedulePlanConflictText.Text = plan.ConflictSummary;
        SchedulePlanConflictText.Foreground = plan.Conflicts.Count == 0
            ? (Brush)FindResource("TextMutedBrush")
            : (Brush)FindResource("SegmentTakeoverOnBrush");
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
            return (_actualRpm, _actualRpm.HasValue
                ? (_serialClient.IsFirmwareRejected ? "固件过旧" : "等待状态")
                : "等待状态");
        }

        int duty = _actualDutyCycle ?? _deviceState.Duty;
        int rpm = _actualRpm ?? FanSpec.EstimateRpm(duty);

        // 谁在决定输出看设备的附加状态：校准 > 时间表 > 智能，最后才看基础是不是手动
        if (_deviceState.Calibration != 0)
        {
            return (rpm, "校准中");
        }

        if (_deviceState.SchedOn)
        {
            return (rpm, "时间表接管");
        }

        if (_deviceState.SmartOn)
        {
            return (rpm, "智能调节");
        }

        if (_deviceState.IsManual)
        {
            return (rpm, "MANUAL");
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
            ? "设备 SLOT 与本地曲线库一致；界面按占空比编辑，RPM 为辅助预览。"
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
                : wasConsistent ? "已导入：与本地一致" : $"已从设备导入 {imported} 个 SLOT",
            imported >= 0);
    }

    private void EditCurveButton_Click(object sender, RoutedEventArgs e)
    {
        // 旧的模态 CurveSlotDialog 入口已改为单窗口内容页，不再 ShowDialog
        AppendLog(LogLevel.Info, "切换到调速曲线与 GEAR 页面");
        NavigateTo("Curve");
    }

    private string BuildSlotsCommand()
    {
        // 先按实际能下发的槽位组条目，再写条数：缺曲线的槽位会被跳过，
        // 如果先用 _library.Slots.Count 写死条数，设备解析到的条数和声明值不一致，
        // 后面所有槽位序号都会错位（槽位身份按名字找回，但 #MODE 是按下标）。
        var entries = new List<string>(_library.Slots.Count);
        foreach (SlotAssignment slot in _library.Slots)
        {
            CurveProfile? profile = _library.GetProfile(slot.ProfileId);
            if (profile is null)
            {
                continue;
            }

            entries.Add($"|{slot.Name};{FanCurve.ToProtocol(profile.Points)}");
        }

        var sb = new StringBuilder("#SLOTS ");
        sb.Append(entries.Count.ToString(CultureInfo.InvariantCulture));
        foreach (string entry in entries)
        {
            sb.Append(entry);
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

    /// <summary>
    /// 槽位表同步后补发删除或排序槽位算出的模式。设备正由智能、时间表接管或校准控制输出时不发（E8）：
    /// #MODE 会结束接管；固件换槽位表时已经按槽位名保持基础，基础槽位被删则自己改成手动。
    /// </summary>
    private async Task<bool> ApplyPendingModeAfterSlotsAsync()
    {
        if (_pendingModeAfterSlotsSync is not int mode)
        {
            return true;
        }

        int target = Math.Clamp(mode, 1, Math.Max(1, CurveSlots.Count));
        if (_deviceState is { SmartOn: true } or { SchedOn: true } or { Calibration: > 0 })
        {
            // 不补发 #MODE（会结束接管/打断校准），但槽位已经重排，电脑端基础要记成新序号：
            // 否则重连对账还会按旧序号恢复，切到错误槽位或发无效 #MODE
            SetComputerBase(ComputerBase.ForSlot(target));
            _pendingModeAfterSlotsSync = null;
            AppendLog(
                LogLevel.Info,
                $"SLOT 表已同步；设备正由智能、时间表或校准控制输出，不补发 #MODE {target}，电脑端基础已改记为 SLOT {target}");
            return true;
        }

        bool ok = await SendControlCommandAsync(
            "#MODE " + target.ToString(CultureInfo.InvariantCulture));
        if (ok)
        {
            // 槽位重排/删除后电脑端基础也换成了新序号：记录它，重连不再按旧序号恢复
            SetComputerBase(ComputerBase.ForSlot(target));
            _pendingModeAfterSlotsSync = null;
            AppendLog(LogLevel.Info, $"SLOT 同步后已切换模式 {target}");
        }
        else
        {
            AppendLog(LogLevel.Warning, "SLOT 表已同步，但删除 SLOT 后的 #MODE 切换失败；待下次同步重试");
        }

        return ok;
    }

    private async Task<bool> SendSlotsAsync(string reason)
    {
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            UpdateCurveStatus("设备未连接，SLOT 仅保存在本地");
            UpdateCurveSyncHint();
            AppendLog(LogLevel.Warning, $"SLOT 表未下发（{reason}）：设备未连接");
            return false;
        }

        string command = BuildSlotsCommand();
        bool ok = await SendControlCommandAsync(command);
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok ? $"已同步 SLOT 表到设备（{reason}）" : $"SLOT 表同步失败（{reason}）");
        UpdateCurveStatus(ok ? $"已同步到设备（{reason}）" : $"同步失败（{reason}）");
        UpdateCurveSyncHint();
        if (ok)
        {
            await ResendScheduleAfterSlotsSyncAsync();
            await ApplyPendingModeAfterSlotsAsync();
        }

        return ok;
    }

    /// <summary>
    /// 槽位表刚同步到设备：时间表接管中且目标是槽位时重发 #SCHED 新序号 智能开关（E8）。
    /// 目标的新序号在整理时间表目标时已经写进条目；这一发以设备换好的新表为准。
    /// </summary>
    private async Task ResendScheduleAfterSlotsSyncAsync()
    {
        if (!IsScheduleTakeoverActive || _scheduleOccurrence is not { Entry: { TargetMissing: false } } current)
        {
            return;
        }

        if (!ScheduleTarget.TryParse(current.Entry.Target, out ScheduleTargetKind kind, out _) ||
            kind != ScheduleTargetKind.Slot)
        {
            return;
        }

        await EnterScheduleTakeoverAsync(current, "SLOT 表已更新");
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
        UpdateCurveStatus("已从设备导入 SLOT");
        AppendLog(LogLevel.Info, "已从设备导入 SLOT 表到本地曲线库");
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

        int duty = (int)Math.Round(BaseDutySlider.Value);

        // 离线或暂停推送（设备拒收 #BASE/#DUTY）：只保存预设风速，重连/恢复后由对账下发（v3.3.2）
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected || _isPaused)
        {
            SaveManualPresetDuty(duty, pending: true);
            UpdateSpeedBars();
            return;
        }

        if (_deviceState?.IsManual != true)
        {
            return;
        }

        // 统一入口：智能关着发 #DUTY（基础立即生效），智能开着发 #BASE 0（只改基准，输出仍由智能决定，E17）
        await SetManualDutyAsync(duty, "软件操作");
        UpdateSpeedBars();
    }

    private void BaseDutyThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        // 拖动开始：清掉还没发的键盘改值，智能开着时这期间设备保持当前风速
        _dutyDebounceTimer.Stop();
        BeginBaseDutyDrag();
    }

    private async void BaseDutyThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        int duty = (int)Math.Round(BaseDutySlider.Value);
        _dutyDebounceTimer.Stop();
        if (!_noiseCalibrationRunning)
        {
            if (!_isEnhanced || _serialClient.State != ConnectionState.Connected || _isPaused)
            {
                // 离线/暂停：松手即保存预设值，不发命令
                SaveManualPresetDuty(duty, pending: true);
            }
            else
            {
                await SetManualDutyAsync(duty, "软件操作");
            }

            _dutyLocalEditUntil = DateTime.Now.AddMilliseconds(700);
        }

        // 清掉暂停标志；智能开着就换续算起点并按新基准算一拍
        await EndBaseDutyDragAsync(duty);
        UpdateSpeedBars();
    }

    private async Task SendOffDutyAsync()
    {
        int duty = (int)Math.Round(OffDutySlider.Value);
        _offDutySyncPending = true;
        if (_settings.OffDutyPercent != duty)
        {
            _settings.OffDutyPercent = duty;
            SettingsStore.Save(_settings);
        }

        // 断开连接：只保存，重连对账按它下发
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        bool ok = await _serialClient.SendCommandAsync("#OFFDUTY " + duty.ToString(CultureInfo.InvariantCulture));
        if (ok)
        {
            _offDutySyncPending = false;
        }
        else
        {
            AppendLog(LogLevel.Warning, $"关闭占空比 {duty}% 下发失败");
        }
    }

    private void BaseDutySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || _syncingFromState)
        {
            return;
        }

        // 用户动过滑杆：冻结态下优先显示这个值，而不是快照 / “--”
        _presetDutyUserEdit = true;

        // 预设读数跟着滑杆走，别等下一帧设备状态
        int presetDuty = (int)Math.Round(e.NewValue);
        if (PresetDutyText is not null)
        {
            PresetDutyText.Text = $"预设 {presetDuty}%";
        }

        if (PresetRpmText is not null)
        {
            PresetRpmText.Text = string.Create(CultureInfo.InvariantCulture, $"{FanSpec.EstimateRpm(presetDuty):N0} RPM");
        }

        // 离线或暂停：不要求设备状态是 MANUAL，防抖结束后只保存预设值（v3.3.2）
        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected || _isPaused)
        {
            _dutyLocalEditUntil = DateTime.Now.AddMilliseconds(700);
            _dutyDebounceTimer.Stop();
            _dutyDebounceTimer.Start();
            return;
        }

        // 智能开着时拖动期间不发，松手后发一次 #BASE 0 v 再恢复计算；智能关着沿用实时下发和防抖
        if (_baseDutyDragging && _deviceState is { SmartOn: true })
        {
            return;
        }

        if (_deviceState is not { IsManual: true })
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

        // 断开连接也走同一个防抖：到点只保存（v3.3.2），连上后照旧下发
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
            PeriodTextBox.Text = (_deviceState?.PeriodSeconds ?? _settings.SmartPeriodSeconds ?? 5).ToString(CultureInfo.InvariantCulture);
            AppendLog(LogLevel.Warning, "调速周期必须是 1–60 秒");
            return;
        }

        PeriodTextBox.Text = period.ToString(CultureInfo.InvariantCulture);

        // 保存值总是更新（离线编辑后重连对账下发，v3.3.2）
        bool changed = _settings.SmartPeriodSeconds != period;
        _settings.SmartPeriodSeconds = period;
        if (changed)
        {
            SettingsStore.Save(_settings);
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            _periodSyncPending = true;
            if (changed)
            {
                AppendLog(LogLevel.Info, $"调速周期已保存为 {period} 秒（未连接，重连后自动下发）");
            }

            return;
        }

        if (_deviceState?.PeriodSeconds == period)
        {
            _periodSyncPending = false;
            return;
        }

        _periodSyncPending = true;
        _ = SendPeriodAsync(period);
    }

    private async Task SendPeriodAsync(int period)
    {
        bool ok = await _serialClient.SendCommandAsync("#PERIOD " + period.ToString(CultureInfo.InvariantCulture));
        if (ok)
        {
            _periodSyncPending = false;
        }
        else
        {
            _periodSyncPending = true;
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

    private const double MinFrequencyKilohertz = 21.0;
    private const double MaxFrequencyKilohertz = 28.0;
    private const double DefaultFrequencyKilohertz = 25.0;

    private void CommitFrequency()
    {
        string text = FrequencyTextBox.Text.Trim().Replace(',', '.');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double kilohertz) ||
            kilohertz < MinFrequencyKilohertz ||
            kilohertz > MaxFrequencyKilohertz)
        {
            FrequencyTextBox.Text = _deviceState is { } shown
                ? FormatFrequencyKilohertz(shown.FrequencyHz)
                : FormatFrequencyKilohertz(_settings.PwmFrequencyKilohertz * 1000);
            AppendLog(LogLevel.Warning, "PWM 频率必须在 21–28 kHz");
            return;
        }

        kilohertz = Math.Round(kilohertz, 1);
        int hertz = (int)Math.Round(kilohertz * 1000);
        FrequencyTextBox.Text = FormatFrequencyKilohertz(hertz);
        if (_settings.PwmFrequencyKilohertz != kilohertz)
        {
            _settings.PwmFrequencyKilohertz = kilohertz;
            SettingsStore.Save(_settings);
            AppendLog(LogLevel.Info, $"PWM 频率已设为 {kilohertz:0.0} kHz（已保存到 config.json）");
        }

        if (!_isEnhanced || _serialClient.State != ConnectionState.Connected)
        {
            return;
        }

        if (_deviceState?.FrequencyHz == hertz)
        {
            return;
        }

        _ = SendFrequencyAsync(hertz);
    }

    private async Task SendFrequencyAsync(int hertz)
    {
        bool ok = await _serialClient.SendCommandAsync("#FREQ " + hertz.ToString(CultureInfo.InvariantCulture));
        if (!ok)
        {
            AppendLog(LogLevel.Warning, "PWM 频率发送失败");
        }
    }

    /// <summary>
    /// 连接对账：设备 NVS 里可能是旧值（15 kHz）；按 config.json 的 PC 设置（默认 25 kHz）写回，
    /// #FREQ 在 v4 固件里立即落 NVS。
    /// </summary>
    private async Task ReconcileFrequencyAsync(CoolerDeviceState state)
    {
        double kilohertz = _settings.PwmFrequencyKilohertz;
        if (kilohertz < MinFrequencyKilohertz || kilohertz > MaxFrequencyKilohertz)
        {
            kilohertz = DefaultFrequencyKilohertz;
            _settings.PwmFrequencyKilohertz = kilohertz;
            SettingsStore.Save(_settings);
        }

        int targetHz = (int)Math.Round(kilohertz * 1000);
        if (state.FrequencyHz == targetHz)
        {
            return;
        }

        bool ok = await _serialClient.SendCommandAsync("#FREQ " + targetHz.ToString(CultureInfo.InvariantCulture));
        AppendLog(
            ok ? LogLevel.Info : LogLevel.Warning,
            ok
                ? $"连接对账：PWM 频率 {FormatFrequencyKilohertz(state.FrequencyHz)} → {kilohertz:0.0} kHz"
                : $"连接对账：PWM 频率写回 {kilohertz:0.0} kHz 失败");
    }

    /// <summary>
    /// 连接对账：把 config.json 里保存的高级调控值下发到设备（v3.3.2）。
    /// 关闭占空比和周期由设备 NVS 保存，设备换了/重置了会回到默认；预设风速只在电脑端基础是 MANUAL 时应用，
    /// 基础是 SLOT/GEAR 时只保留保存值（切到 MANUAL 时再用），避免对账把自动槽位改成手动。
    /// 下发成功或设备已是该值时清掉对应的 pending 标记。
    /// </summary>
    private async Task ReconcileAdvancedControlsAsync(CoolerDeviceState firstState)
    {
        if (_settings.OffDutyPercent is int offDuty &&
            firstState.OffDuty != Math.Clamp(offDuty, 0, 100))
        {
            _offDutySyncPending = false;
            int target = Math.Clamp(offDuty, 0, 100);
            bool ok = await _serialClient.SendCommandAsync("#OFFDUTY " + target.ToString(CultureInfo.InvariantCulture));
            if (!ok)
            {
                _offDutySyncPending = true;
            }

            AppendLog(
                ok ? LogLevel.Info : LogLevel.Warning,
                ok
                    ? $"连接对账：关闭占空比 {firstState.OffDuty}% → {target}%"
                    : $"连接对账：关闭占空比写回 {target}% 失败");
        }
        else
        {
            _offDutySyncPending = false;
        }

        if (_settings.SmartPeriodSeconds is int period && firstState.PeriodSeconds != Math.Clamp(period, 1, 60))
        {
            _periodSyncPending = false;
            int target = Math.Clamp(period, 1, 60);
            bool ok = await _serialClient.SendCommandAsync("#PERIOD " + target.ToString(CultureInfo.InvariantCulture));
            if (!ok)
            {
                _periodSyncPending = true;
            }

            AppendLog(
                ok ? LogLevel.Info : LogLevel.Warning,
                ok
                    ? $"连接对账：调速周期 {firstState.PeriodSeconds} 秒 → {target} 秒"
                    : $"连接对账：调速周期写回 {target} 秒失败");
        }
        else
        {
            _periodSyncPending = false;
        }

        if (_settings.ManualPresetDutyPercent is not int preset)
        {
            _manualPresetSyncPending = false;
            return;
        }

        preset = Math.Clamp(preset, 0, 100);
        // 基础不是 MANUAL（电脑记录是槽位/挡位，或没有记录而设备停在槽位/挡位）时不动设备基础：
        // #BASE/#DUTY 会顺带把基础改成手动，那不是“对账”，是覆盖用户选好的模式。
        // 注意 GEAR 帧的 IsManual 也是 true（GearNumber>0），必须再排掉挡位基础。
        bool appliesToManual = _computerBase is { } recorded
            ? recorded.Manual && recorded.GearNumber == 0
            : firstState.IsManual && firstState.GearNumber == 0;
        if (!appliesToManual)
        {
            _manualPresetSyncPending = false;
            AppendLog(LogLevel.Info, $"连接对账：预设风速 {preset}% 已保存，当前基础不是 MANUAL，不覆盖设备");
            return;
        }

        _manualPresetSyncPending = false;
        bool alreadyManual = firstState.IsManual && firstState.GearNumber == 0 && firstState.ManualDuty == preset;
        if (alreadyManual)
        {
            // 设备已是这个预设：只把电脑端基础记录对齐，不再发命令
            if (_computerBase is null || _computerBase.Value.Duty != preset)
            {
                SetComputerBase(ComputerBase.ForManual(preset));
            }

            return;
        }

        if (_computerBase is null || _computerBase.Value.Duty != preset)
        {
            SetComputerBase(ComputerBase.ForManual(preset));
        }

        string command = firstState.SmartOn
            ? $"#BASE 0 {preset.ToString(CultureInfo.InvariantCulture)}"
            : $"#DUTY {preset.ToString(CultureInfo.InvariantCulture)}";
        bool presetOk = await _serialClient.SendCommandAsync(command);
        if (!presetOk)
        {
            _manualPresetSyncPending = true;
        }

        AppendLog(
            presetOk ? LogLevel.Info : LogLevel.Warning,
            presetOk
                ? $"连接对账：预设风速 {firstState.ManualDuty}% → {preset}%（{command}）"
                : $"连接对账：预设风速写回 {preset}% 失败（{command}）");
    }

    private void RefreshTray()
    {
        // 顶部状态条和托盘悬停共用同一个“基础 + 附加”拼法：状态条用完整写法，托盘用 OLED 式紧凑写法
        string? modeName = _deviceState is { } state ? DescribeControlState(state, compact: true) : null;

        // 计划 1.3：托盘百分比/转速与窗口内“实际 xx%”一致——实时跟设备，断开/暂停冻结在最后一帧。
        // 暂停期间 #STATE/#RPM 仍在刷新 _actualDutyCycle/_actualRpm，不能直接读它们，否则托盘会继续跳。
        // 但“已连接、握手还没出首帧 / 固件被拒”不能沿用上一会话快照：那时窗口内是“实际 --”，
        // 托盘也必须回到 TrayIconService 的默认图标 + 绿点（评审 finding 3）。
        bool live = IsSpeedFlowLive;
        bool freeze = !live && _speedFlowSnapshotValid &&
                      (_serialClient.State != ConnectionState.Connected || _isPaused);
        int? trayDuty = live
            ? _actualDutyCycle
            : (freeze ? _speedFlowActualDuty : _actualDutyCycle);
        int? trayRpm = live
            ? _actualRpm
            : (freeze ? _speedFlowActualRpm : _actualRpm);

        _trayService.UpdateState(
            _lastCpuTemp,
            _lastGpuTemp,
            trayDuty,
            trayRpm,
            _serialClient.State,
            _serialClient.ActivePortName,
            modeName,
            _isPaused,
            _settings.ShowTempInTray);

        TopModeText.Text = _deviceState is { } current
            ? $"模式 {DescribeControlState(current, compact: false)}"
            : "模式 --";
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

    /// <summary>
    /// 托盘「暂停推送温度」（v3.3.2）：只停温度推送与智能计算，蓝牙保持连接，设备 Mode 行显示 PAUSE。
    /// 暂停开始：发 #PAUSE 1（仅 v4 且设备回显 paused 时），本地不落盘、不弹通知，只记日志；
    /// 恢复：先发 #PAUSE 0，再走连接对账同一条路径按电脑状态重新下发基础/智能/时间表。
    /// 暂停状态不持久化：重启程序自动恢复推送（21.6 #2）。
    /// </summary>
    private async void TogglePause()
    {
        try
        {
            if (_noiseCalibrationRunning)
            {
                AppendLog(LogLevel.Warning, "噪音校准进行中，不能暂停或恢复温度推送");
                return;
            }

            bool resuming = _isPaused;
            _isPaused = !_isPaused;
            ClearSmartOverride();
            _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());
            // 未连接/还没握手时 SendPauseAsync 直接返回 false，不能把它说成“固件不支持暂停命令”
            bool connected = _serialClient.State == ConnectionState.Connected && _isEnhanced;

            if (!resuming)
            {
                bool sent = await _serialClient.SendPauseAsync(true);
                if (sent)
                {
                    AppendLog(LogLevel.Info, "已暂停向散热器推送温度（仅保留本地监测，已发送 #PAUSE 1）");
                }
                else if (!connected)
                {
                    AppendLog(LogLevel.Info, "已暂停向散热器推送温度（仅保留本地监测；未连接，未发送 #PAUSE 1）");
                }
                else if (_serialClient.SupportsPause)
                {
                    AppendLog(LogLevel.Warning, "已暂停向散热器推送温度（仅保留本地监测；#PAUSE 1 下发失败，设备可能晚一步进入暂停）");
                }
                else
                {
                    AppendLog(LogLevel.Info, "已暂停向散热器推送温度（仅保留本地监测；固件不支持暂停命令，未发送 #PAUSE）");
                }
            }
            else
            {
                bool cleared = await _serialClient.SendPauseAsync(false);
                if (cleared)
                {
                    AppendLog(LogLevel.Info, "已恢复向散热器推送温度（已发送 #PAUSE 0，按电脑状态重新下发）");
                }
                else if (!connected)
                {
                    AppendLog(LogLevel.Info, "已恢复向散热器推送温度（未连接，无需 #PAUSE 0；连上后按电脑状态对账）");
                }
                else if (_serialClient.SupportsPause)
                {
                    AppendLog(LogLevel.Warning, "恢复失败：#PAUSE 0 未确认，保持暂停状态；请稍后重试或重新连接");
                }
                else
                {
                    AppendLog(LogLevel.Info, "已恢复向散热器推送温度（固件不支持暂停命令，无需 #PAUSE 0）");
                }

                // 已连接且固件支持暂停，但 #PAUSE 0 没确认：设备仍会拒收 #MODE/#BASE/#DUTY，
                // 不能按“已恢复”继续对账。把本地也退回暂停态，两端一致，等用户重试或重连。
                if (!cleared && connected && _serialClient.SupportsPause)
                {
                    _isPaused = true;
                    _serialClient.SetHeartbeatEnabled(ShouldSendHeartbeat());
                    RefreshTray();
                    UpdateModeButtonsFromState();
                    UpdateSmartUi();
                    UpdateHeaderStatus();
                    UpdateControlAvailability();
                    return;
                }

                if (_deviceState is { } state && connected)
                {
                    // 同一条对账路径：按电脑端基础/智能/时间表覆盖设备暂停期间的改动
                    await ReconcileAfterReconnectAsync(state, pauseAlreadyCleared: cleared);
                }
                else
                {
                    // 没有设备状态（未连接/还没握手）：只做本地时间表评估兜底
                    ResendScheduleAfterPauseResume();
                }
            }

            RefreshTray();
            UpdateModeButtonsFromState();
            UpdateSmartUi();
            UpdateHeaderStatus();
            UpdateControlAvailability();
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Warning, $"暂停/恢复温度推送失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 暂停期间电脑静默满 20 秒，设备会自己清掉时间表接管（固件 4.1.1）；恢复推送后按当前时段重新下发，
    /// 不用等下一次 10 秒定时评估。总开关关闭或设备未就绪都不做事。
    /// 电脑这边还记着接管（暂停期间可能没收到设备的 sched=0）时用 force 重发当前时段；
    /// 否则走正常评估进入接管。force 不会重复弹“已交给时间表”（只有新进入接管才提示）。
    /// </summary>
    private void ResendScheduleAfterPauseResume()
    {
        if (_isPaused ||
            !_library.ScheduleMasterEnabled ||
            _serialClient.State != ConnectionState.Connected ||
            !_isEnhanced)
        {
            return;
        }

        _ = EvaluateScheduleAsync(force: IsScheduleTakeoverActive);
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
        bool wasHidden = !IsVisible;
        if (wasHidden)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = _lastNonMinimizedState == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
        }
        else if (wasHidden &&
                 WindowState == WindowState.Normal &&
                 _lastNonMinimizedState == WindowState.Maximized)
        {
            // 个别情况下 Hide 会把状态退回 Normal；收托盘前是最大化就恢复最大化
            WindowState = WindowState.Maximized;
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

        // 拖动到一半时退出：先把顺序恢复成提交前的样子，退出时的 Save 才不会写进半截顺序
        if (_dragGear is not null)
        {
            EndGearDrag(false);
        }

        if (_dragSlotRow is not null)
        {
            EndSlotDrag(false);
        }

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

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProcMaximizeWorkArea);
        }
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
        // 壳层可缩放，但普通状态最大不超过当前工作区；最小尺寸由 XAML 的 MinWidth/MinHeight 保证。
        // 最大化时这两项会被临时放开，见 UpdateWindowStateUi。
        _normalMaxHeight = Math.Max(MinHeight, workArea.Height - 4);
        _normalMaxWidth = Math.Max(MinWidth, workArea.Width - 4);
        MaxHeight = _normalMaxHeight;
        MaxWidth = _normalMaxWidth;
        Top = workArea.Top + Math.Max(0, (workArea.Height - ActualHeight) / 2);
        Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
        ClampToWorkArea();
        SizeChanged += (_, _) => ClampToWorkArea();
        UpdateWindowStateUi();

        // 基准风速条的拖动起止只能从模板里的 Thumb 拿到：拖动中暂停智能，松手后恢复
        BaseDutySlider.ApplyTemplate();
        if (BaseDutySlider.Template?.FindName("ThumbElement", BaseDutySlider) is Thumb thumb)
        {
            thumb.DragStarted += BaseDutyThumb_DragStarted;
            thumb.DragCompleted += BaseDutyThumb_DragCompleted;
        }

        // 启动时先把保存的高级调控值显示出来（v3.3.2）：未连接也能看到并继续编辑
        ApplySavedAdvancedControlValues();
    }

    private void ClampToWorkArea()
    {
        // 最大化时窗口本来就铺满工作区，不能再把 Top/Left 拉回，否则会破坏最大化布局；
        // 最大化/还原的过渡期间布局还在落定，同样不做钳制
        if (!IsLoaded || WindowState != WindowState.Normal || _isStateTransitioning)
        {
            return;
        }

        // 按窗口当前所在屏幕的工作区钳制，不用主屏的 SystemParameters.WorkArea，
        // 否则窗口在副屏上会被主屏的边界拉回去
        Rect workArea = GetCurrentMonitorWorkArea();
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

    /// <summary>取窗口当前所在屏幕的工作区；取不到时退回主屏工作区。</summary>
    private Rect GetCurrentMonitorWorkArea()
    {
        if (!IsLoaded)
        {
            return SystemParameters.WorkArea;
        }

        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        if (screen is null)
        {
            return SystemParameters.WorkArea;
        }

        // 进程按 WPF 默认运行在 System DPI Aware，Screen.WorkingArea 返回的是物理像素，
        // 除以窗口的 DPI 比例才得到 WPF 的 DIP 坐标；DPI 未启用的进程里比例是 1，结果同样正确
        var dpi = VisualTreeHelper.GetDpi(this);
        System.Drawing.Rectangle ra = screen.WorkingArea;
        return new Rect(ra.X / dpi.DpiScaleX, ra.Y / dpi.DpiScaleY, ra.Width / dpi.DpiScaleX, ra.Height / dpi.DpiScaleY);
    }

    /// <summary>最大化后的窗口是否盖住了当前屏幕的工作区（被旧的限制值裁出一条缝时返回 false）。</summary>
    private bool CoversMonitorWorkArea()
    {
        Rect workArea = GetCurrentMonitorWorkArea();
        const double tolerance = 1.0;   // 容忍坐标取整带来的舍入误差
        return ActualWidth >= workArea.Width - tolerance
            && ActualHeight >= workArea.Height - tolerance;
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
        UpdateThemeIcon();
        // 模式行接管中的橘色系是按主题取的画刷，换主题后要重新套一次
        ApplyModeRowPalette();
        SettingsStore.Save(_settings);
    }

    /// <summary>主题切换按钮显示「切换到另一边」的图标：深色时是太阳，浅色时是月亮。</summary>
    private void UpdateThemeIcon()
    {
        Visibility sunVisibility = _settings.IsDarkTheme ? Visibility.Visible : Visibility.Collapsed;
        ThemeSunIcon.Visibility = sunVisibility;
        ThemeMoonIcon.Visibility = _settings.IsDarkTheme ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        // WPF 会按 MaxWidth/MaxHeight 裁剪最大化尺寸，先放开再切状态，最大化才能铺满工作区
        MaxWidth = double.PositiveInfinity;
        MaxHeight = double.PositiveInfinity;
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    /// <summary>
    /// 最大化/还原时同步标题栏图标、根元素描边和窗口尺寸限制。
    /// 最大化时去掉 1 像素描边；最大化矩形已严格等于工作区，内容直接铺满，不再用负边距抵消调整边框。
    /// </summary>
    private void UpdateWindowStateUi()
    {
        bool maximized = WindowState == WindowState.Maximized;
        WindowState previousState = _lastNonMinimizedState;

        RootWindowBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
        RootWindowBorder.Margin = new Thickness(0);
        // 普通状态才套普通状态的限值；最大化和最小化都放开。最小化时如果收回限值，
        // 之后从最小化直接恢复成最大化（托盘、任务栏）就带着限值，会被裁小
        bool limitNormal = WindowState == WindowState.Normal;
        MaxWidth = limitNormal ? _normalMaxWidth : double.PositiveInfinity;
        MaxHeight = limitNormal ? _normalMaxHeight : double.PositiveInfinity;

        if (maximized && previousState != WindowState.Maximized)
        {
            // 刚进入最大化时 ActualWidth/ActualHeight 还可能是还原状态的旧值，同步判断不可靠，
            // 排到 Loaded 再确认：双击标题栏走系统的最大化路径时 MaxWidth/MaxHeight 还停留在
            // 普通状态的限值，WPF 会按它把最大化窗口裁小、留出一条缝。没盖住工作区就放开限值，
            // 走一次“还原再最大化”，让 WPF 重新取一次不受限的最大化尺寸。
            if (!_maximizeReapplyPending)
            {
                _maximizeReapplyPending = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (WindowState == WindowState.Maximized && !CoversMonitorWorkArea())
                    {
                        // 必须先还原再放开限值：Normal 赋值会同步触发 StateChanged → UpdateWindowStateUi，
                        // 把 MaxWidth/MaxHeight 无条件设回普通限值，放开若放在还原之前就会被收回，
                        // 再最大化仍被裁剪。嵌套调用时 _maximizeReapplyPending 还是 true，不会再排新回调。
                        WindowState = WindowState.Normal;
                        MaxWidth = double.PositiveInfinity;
                        MaxHeight = double.PositiveInfinity;
                        WindowState = WindowState.Maximized;
                    }
                    _maximizeReapplyPending = false;
                }));
            }
        }

        if (previousState != WindowState &&
            (previousState == WindowState.Maximized || maximized))
        {
            // 进入/退出最大化的过渡期间布局还在落定，挂起工作区钳制，
            // 避免还原过程中的中间位置被当成普通窗口拉回屏幕内
            _isStateTransitioning = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => _isStateTransitioning = false));
        }

        if (MaximizeIcon is not null && RestoreIcon is not null && MaximizeRestoreButton is not null)
        {
            MaximizeIcon.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
            RestoreIcon.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
            MaximizeRestoreButton.ToolTip = maximized ? "还原" : "最大化";
        }

        if (WindowState != WindowState.Minimized)
        {
            _lastNonMinimizedState = WindowState;
        }
    }

    /// <summary>
    /// 自绘标题栏（WindowChrome）的窗口最大化时，系统默认按整个显示器的大小来铺，会盖住任务栏。
    /// 这里把最大化的矩形严格设成工作区：位置取工作区相对显示器原点的偏移，尺寸取工作区大小，
    /// 不再加减调整边框（加减会让窗口比工作区多出一圈，标题栏顶部被切到屏幕外）。
    /// 只改最大化的位置和尺寸；WPF 按 MinWidth/MaxWidth 算出的拖动范围不动，限值裁剪由补应用回调照常处理。
    /// </summary>
    private IntPtr WndProcMaximizeWorkArea(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        const int MONITOR_DEFAULTTONEAREST = 0x00000002;
        if (msg != WM_GETMINMAXINFO)
        {
            return IntPtr.Zero;
        }

        var monitorInfo = new NativeMonitorInfo { cbSize = Marshal.SizeOf<NativeMonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref monitorInfo))
        {
            NativeMinMaxInfo mmi = Marshal.PtrToStructure<NativeMinMaxInfo>(lParam);
            mmi.ptMaxPosition.X = monitorInfo.rcWork.Left - monitorInfo.rcMonitor.Left;
            mmi.ptMaxPosition.Y = monitorInfo.rcWork.Top - monitorInfo.rcMonitor.Top;
            mmi.ptMaxSize.X = monitorInfo.rcWork.Right - monitorInfo.rcWork.Left;
            mmi.ptMaxSize.Y = monitorInfo.rcWork.Bottom - monitorInfo.rcWork.Top;
            Marshal.StructureToPtr(mmi, lParam, false);
        }

        // handled 保持 false：WPF 自己对 MinWidth/MaxWidth 的处理照常进行
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo monitorInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMinMaxInfo
    {
        public NativePoint ptReserved;
        public NativePoint ptMaxSize;
        public NativePoint ptMaxPosition;
        public NativePoint ptMinTrackSize;
        public NativePoint ptMaxTrackSize;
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

        _settings.AutoConnectOnStart = AutoConnectCheckBox.IsChecked == true;
        _settings.AutoReconnect = AutoReconnectCheckBox.IsChecked == true;
        _settings.MinimizeToTrayOnClose = MinimizeToTrayOnCloseCheckBox.IsChecked == true;
        _settings.StartMinimized = StartMinimizedCheckBox.IsChecked == true;
        _settings.ShowTempInTray = TrayTempIconCheckBox.IsChecked == true;
        _settings.SmartSpeedAnimation = SmartSpeedAnimationCheckBox.IsChecked == true;

        _serialClient.SetAutoReconnect(_settings.AutoReconnect);
        UpdateSmartSpeedAnimationState();
        UpdateSpeedBars();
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

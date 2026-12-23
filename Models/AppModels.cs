using System.Text.Json.Serialization;

namespace CoolerMonitor.Models;

/// <summary>程序版本的唯一来源：界面与程序集版本保持一致，避免硬编码漂移。</summary>
public static class AppInfo
{
    private static readonly Version AssemblyVersion =
        typeof(AppInfo).Assembly.GetName().Version ?? new Version(3, 0, 0, 0);

    /// <summary>完整版本号，例如 3.0.0。</summary>
    public static string Version =>
        $"{AssemblyVersion.Major}.{AssemblyVersion.Minor}.{Math.Max(AssemblyVersion.Build, 0)}";

    /// <summary>界面展示的版本号，例如 v3.3.11（与程序集/ csproj 的 Version 一致，能区分补丁号）。</summary>
    public static string DisplayVersion => $"v{Version}";
}

public enum DataSourceMode
{
    Auto,
    Aida64Registry,
    Aida64SharedMemory
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record SensorOption(
    string Id,
    string Label,
    float Value,
    bool IsCpuCandidate,
    bool IsGpuCandidate,
    string ShortTag = "",
    string HintText = "")
{
    public string DisplayName => string.IsNullOrWhiteSpace(ShortTag)
        ? $"{Label} ({Id})"
        : $"{Label} · {ShortTag}";

    public string FullHint => string.IsNullOrWhiteSpace(HintText)
        ? $"传感器 ID: {Id}"
        : $"{HintText} ({Id})";

    public override string ToString() => DisplayName;
}

public sealed record SerialPortOption(
    string PortName,
    string DeviceName,
    string? BluetoothMac,
    bool IsBluetooth,
    bool IsIncomingPort,
    int SortPriority)
{
    public string DisplayName => string.IsNullOrWhiteSpace(DeviceName)
        ? PortName
        : $"{PortName} — {DeviceName}";

    public override string ToString() => DisplayName;
}

public sealed record TemperatureReading(
    float? CpuTemp,
    float? GpuTemp,
    string CpuSensorLabel,
    string GpuSensorLabel,
    bool GpuSleeping,
    bool HasSourceData,
    string ActiveSourceName,
    string? DiagnosticMessage,
    DateTime Timestamp);

public sealed record LogEntry(
    DateTime Timestamp,
    LogLevel Level,
    string Message)
{
    public string TimeText => Timestamp.ToString("HH:mm:ss");
    public string LevelTag => Level switch
    {
        LogLevel.Success => "OK",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERR",
        _ => "INFO"
    };
}

public sealed class AppSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DataSourceMode DataSource { get; set; } = DataSourceMode.Auto;

    public int RefreshIntervalSeconds { get; set; } = 3;

    public string CpuSensorId { get; set; } = "TCPUPKG";

    public string GpuSensorId { get; set; } = "TGPU1HOT";

    public string PreferredPort { get; set; } = string.Empty;

    public string PreferredBluetoothMac { get; set; } = string.Empty;

    public bool AutoConnectOnStart { get; set; } = true;

    public bool AutoReconnect { get; set; } = true;

    public bool StartMinimized { get; set; } = false;

    public bool MinimizeToTrayOnClose { get; set; } = true;

    public bool StartWithWindows { get; set; } = false;

    public bool ShowTempInTray { get; set; } = true;

    public bool IsDarkTheme { get; set; } = true;

    public bool SendZeroWhenGpuSleeps { get; set; } = true;

    /// <summary>噪音校准稳定等待秒数；0 表示旧配置未设置，按默认值处理。</summary>
    public int NoiseSettleSeconds { get; set; } = 6;

    /// <summary>噪音校准采样秒数；0 表示旧配置未设置，按默认值处理。</summary>
    public int NoiseSampleSeconds { get; set; } = 3;

    /// <summary>上次选择的录音设备 ID，重新启动后优先恢复。</summary>
    public string NoiseMicrophoneId { get; set; } = string.Empty;

    /// <summary>监控页“智能风速”条的光点动效；旧配置没有这个键时默认开启。</summary>
    public bool SmartSpeedAnimation { get; set; } = true;

    /// <summary>
    /// 设备 OLED 显示开关（v3.3.0）：持久化到 config.json，程序启动默认点亮；
    /// 连接期间按这里的状态下发给设备，断开/未连接时设备自己点亮，校准期间强制点亮。
    /// 旧配置没有这个键时反序列化保持默认 true。
    /// </summary>
    public bool OledDisplayEnabled { get; set; } = true;

    /// <summary>
    /// PWM 频率（kHz，协议 v4 只允许 21–28）。持久化到 config.json，连接建立后按它和设备对账并写回设备；
    /// 旧配置没有这个键时默认 25.0 kHz。设备上的 #STATE freq 只用于内部同步，不再用 Hz 编辑。
    /// </summary>
    public double PwmFrequencyKilohertz { get; set; } = 25.0;

    /// <summary>
    /// 预设风速（手动基础占空比，0–100%）。null = 未设置，跟随设备；旧 config.json 没有这个键时保持 null。
    /// 断开连接时拖预设风速条只写这里，重连对账按它下发（当前基础是 MANUAL 时才应用）。
    /// </summary>
    public int? ManualPresetDutyPercent { get; set; }

    /// <summary>
    /// 关闭（0%）时的占空比（0–100%）。null = 未设置，跟随设备；旧 config.json 没有这个键时保持 null。
    /// 断开连接时改它只写这里，重连对账按它下发。
    /// </summary>
    public int? OffDutyPercent { get; set; }

    /// <summary>
    /// 调速周期（秒，1–60）。null = 未设置，跟随设备；旧 config.json 没有这个键时保持 null。
    /// 断开连接时改它只写这里，重连对账按它下发。
    /// </summary>
    public int? SmartPeriodSeconds { get; set; }

    /// <summary>
    /// 电脑最后一次成功下发的基础指令（"#MODE 2" / "#MODE M" / "#BASE 3 60"）。重连/重启后按它恢复电脑端基础
    /// （20.2：不采纳设备离线时的修改）；空表示没有可恢复的基础。设备端风速长按 0/100 后清空。
    /// </summary>
    public string LastComputerBaseCommand { get; set; } = string.Empty;

    /// <summary>
    /// 时间表“本时段已让出”的键："{entry.Id}|{windowStart:yyyyMMddHHmm}"。
    /// 随 config.json 持久化（v3.2.0）；同一个窗口重启后仍不接管，下一窗口照常。
    /// </summary>
    public List<string> ScheduleYieldKeys { get; set; } = [];

    /// <summary>启动/保存时清理让出键：补空、去重、删除早于“现在 − 8 天”的键、最多 200 条。</summary>
    public void NormalizeScheduleYields() => NormalizeScheduleYields(DateTime.Now);

    /// <summary>带时间参数的重载，便于自测；规则与无参版本完全一致。</summary>
    public void NormalizeScheduleYields(DateTime now)
    {
        ScheduleYieldKeys ??= [];
        ScheduleYield.Normalize(ScheduleYieldKeys, now);
    }
}

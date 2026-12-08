using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using CoolerMonitor.Models;
using CoolerMonitor.Providers;
using Microsoft.Win32;

namespace CoolerMonitor.Services;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolerMonitor");

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "config.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.RefreshIntervalSeconds = Math.Clamp(loaded.RefreshIntervalSeconds, 1, 30);
                    loaded.CpuSensorId = TemperatureAggregator.NormalizeSensorId(loaded.CpuSensorId);
                    loaded.GpuSensorId = TemperatureAggregator.NormalizeSensorId(loaded.GpuSensorId);
                    loaded.NoiseSettleSeconds = int.IsNegative(loaded.NoiseSettleSeconds) || loaded.NoiseSettleSeconds == 0
                        ? 6
                        : Math.Clamp(loaded.NoiseSettleSeconds, 3, 20);
                    loaded.NoiseSampleSeconds = int.IsNegative(loaded.NoiseSampleSeconds) || loaded.NoiseSampleSeconds == 0
                        ? 3
                        : Math.Clamp(loaded.NoiseSampleSeconds, 2, 10);
                    if (string.IsNullOrWhiteSpace(loaded.NoiseMicrophoneId))
                    {
                        loaded.NoiseMicrophoneId = string.Empty;
                    }
                    loaded.LastComputerBaseCommand = loaded.LastComputerBaseCommand?.Trim() ?? string.Empty;
                    // PWM 频率只接受 21–28 kHz；旧配置没有这个键时反序列化已是默认 25.0
                    if (double.IsNaN(loaded.PwmFrequencyKilohertz) ||
                        loaded.PwmFrequencyKilohertz < 21.0 ||
                        loaded.PwmFrequencyKilohertz > 28.0)
                    {
                        loaded.PwmFrequencyKilohertz = 25.0;
                    }
                    // 时间表让出键：去重、清理超过 8 天、最多 200 条（键随 config.json 保存）
                    loaded.NormalizeScheduleYields();
                    return loaded;
                }
            }
        }
        catch
        {
            // 配置损坏时安全回退默认配置，绝不崩溃
        }

        // 首次运行时，尝试无感继承旧版程序配置（只读）并落盘
        var defaults = new AppSettings();
        TryMigrateFromLegacyConfig(defaults);
        Save(defaults);
        return defaults;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            // 让出键在落盘前也做一次规范化：长会话里累积的过期/重复键不会写进 config.json。
            settings.NormalizeScheduleYields();
            Directory.CreateDirectory(SettingsDirectory);
            string tempPath = SettingsFilePath + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
        catch
        {
            // 磁盘只读/权限异常时不打断运行
        }
    }

    private static void TryMigrateFromLegacyConfig(AppSettings target)
    {
        string[] candidatePaths =
        [
            Path.Combine(AppContext.BaseDirectory, "CPUwenduhuoqu.exe.Config"),
            @"D:\Software\Hardware Monitor\CPUwenduhuoqu.exe.Config"
        ];

        foreach (string path in candidatePaths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                XDocument doc = XDocument.Load(path);
                var pairs = doc.Descendants("appSettings")
                    .Elements("add")
                    .Where(e => e.Attribute("key") is not null)
                    .ToDictionary(
                        e => e.Attribute("key")!.Value,
                        e => e.Attribute("value")?.Value ?? string.Empty,
                        StringComparer.OrdinalIgnoreCase);

                if (pairs.TryGetValue("SelectedSensor", out string? sensorPair))
                {
                    string[] parts = sensorPair.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length == 2)
                    {
                        target.CpuSensorId = TemperatureAggregator.NormalizeSensorId(parts[0]);
                        target.GpuSensorId = TemperatureAggregator.NormalizeSensorId(parts[1]);
                    }
                }

                if (pairs.TryGetValue("serialPorts", out string? port) && !string.IsNullOrWhiteSpace(port))
                {
                    target.PreferredPort = port.Trim().ToUpperInvariant();
                }

                // 刷新间隔不再从旧版迁移：新程序默认 3 秒，用户可在界面自行调整。
                return;
            }
            catch
            {
                // 忽略旧配置解析失败
            }
        }
    }
}

public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "CoolerMonitor";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            string? val = key?.GetValue(AppValueName)?.ToString();
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enable, out string? error)
    {
        error = null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                error = "无法打开用户启动项注册表";
                return false;
            }

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    exePath = Process.GetCurrentProcess().MainModule?.FileName;
                }

                if (string.IsNullOrWhiteSpace(exePath))
                {
                    error = "无法获取当前可执行文件路径";
                    return false;
                }

                // 普通自启不硬编码 --minimized，由主界面「启动时静默到托盘」开关统一控制
                key.SetValue(AppValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\CoolerMonitor_SingleInstance_Mutex_v2";
    private const string ActivateEventName = @"Local\CoolerMonitor_Activate_Event_v2";
    private const string StartupConfigEventName = @"Local\CoolerMonitor_StartupConfig_Event_v2";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly EventWaitHandle _startupConfigEvent;
    private readonly CancellationTokenSource _cts = new();

    public bool IsPrimaryInstance { get; }

    public SingleInstanceGuard()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _startupConfigEvent = new EventWaitHandle(false, EventResetMode.AutoReset, StartupConfigEventName);
    }

    public void SignalExistingInstance(bool startupConfig = false)
    {
        try
        {
            (startupConfig ? _startupConfigEvent : _activateEvent).Set();
        }
        catch
        {
            // ignore
        }
    }

    public void StartListening(Action onActivateRequested, Action? onStartupConfigRequested = null)
    {
        if (!IsPrimaryInstance)
        {
            return;
        }

        Task.Run(() =>
        {
            WaitHandle[] handles = [_activateEvent, _startupConfigEvent, _cts.Token.WaitHandle];
            while (!_cts.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    onActivateRequested();
                }
                else if (signaled == 1)
                {
                    if (onStartupConfigRequested is not null)
                    {
                        onStartupConfigRequested();
                    }
                    else
                    {
                        onActivateRequested();
                    }
                }
                else
                {
                    break;
                }
            }
        });
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _activateEvent.Dispose();
        _startupConfigEvent.Dispose();
        if (IsPrimaryInstance)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex.Dispose();
        _cts.Dispose();
    }
}

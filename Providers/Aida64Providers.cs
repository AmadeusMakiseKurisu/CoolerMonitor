using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Xml.Linq;
using CoolerMonitor.Models;
using Microsoft.Win32;

namespace CoolerMonitor.Providers;

public interface ITemperatureSensorSource
{
    string SourceName { get; }
    bool TryReadAllTemperatures(out List<SensorOption> sensors, out string? diagnostic);
}

public sealed class Aida64RegistrySource : ITemperatureSensorSource
{
    private const string RegistryPath = @"Software\FinalWire\AIDA64\SensorValues";

    public string SourceName => "AIDA64 注册表";

    public bool TryReadAllTemperatures(out List<SensorOption> sensors, out string? diagnostic)
    {
        sensors = new List<SensorOption>();
        diagnostic = null;

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
            if (key is null)
            {
                diagnostic = "未检测到 AIDA64 注册表数据，请确认 AIDA64 已启动并勾选「允许将监测数据写入注册表」";
                return false;
            }

            string[] valueNames = key.GetValueNames();
            if (valueNames.Length == 0)
            {
                diagnostic = "AIDA64 注册表节点为空，等待传感器写入...";
                return false;
            }

            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawName in valueNames)
            {
                // 避免 AIDA64 刷新间隙删除键值时触发空引用
                object? rawObj = key.GetValue(rawName);
                string? rawText = rawObj?.ToString()?.Trim();
                if (string.IsNullOrEmpty(rawText))
                {
                    continue;
                }

                if (rawName.StartsWith("Label.", StringComparison.OrdinalIgnoreCase))
                {
                    string id = rawName.Substring(6);
                    if (id.StartsWith("T", StringComparison.OrdinalIgnoreCase))
                    {
                        labels[id] = rawText;
                    }
                }
                else if (rawName.StartsWith("Value.", StringComparison.OrdinalIgnoreCase))
                {
                    string id = rawName.Substring(6);
                    if (id.StartsWith("T", StringComparison.OrdinalIgnoreCase) &&
                        float.TryParse(rawText, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                    {
                        values[id] = parsed;
                    }
                }
            }

            foreach (var kv in values)
            {
                string id = kv.Key;
                string label = labels.TryGetValue(id, out string? lbl) ? lbl : id;
                sensors.Add(BuildOption(id, label, kv.Value));
            }

            if (sensors.Count == 0)
            {
                diagnostic = "AIDA64 注册表中暂无有效温度项，等待数据刷新...";
                return false;
            }

            sensors.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"读取 AIDA64 注册表异常: {ex.Message}";
            return false;
        }
    }

    internal static SensorOption BuildOption(string id, string label, float value)
    {
        bool isExcluded = id.StartsWith("THDD", StringComparison.OrdinalIgnoreCase)
                          || id.StartsWith("TSSD", StringComparison.OrdinalIgnoreCase)
                          || id.StartsWith("TPCH", StringComparison.OrdinalIgnoreCase)
                          || id.StartsWith("TMOBO", StringComparison.OrdinalIgnoreCase)
                          || id.StartsWith("TDIMM", StringComparison.OrdinalIgnoreCase)
                          || id.StartsWith("TAMB", StringComparison.OrdinalIgnoreCase)
                          || label.Contains("HDD", StringComparison.OrdinalIgnoreCase)
                          || label.Contains("SSD", StringComparison.OrdinalIgnoreCase)
                          || label.Contains("NVMe", StringComparison.OrdinalIgnoreCase)
                          || label.Contains("PCH", StringComparison.OrdinalIgnoreCase);

        bool isCpu = !isExcluded && (
            id.StartsWith("TC", StringComparison.OrdinalIgnoreCase)
            || label.Contains("CPU", StringComparison.OrdinalIgnoreCase));

        bool isGpu = !isExcluded && !isCpu && (
            id.StartsWith("TG", StringComparison.OrdinalIgnoreCase)
            || label.Contains("GPU", StringComparison.OrdinalIgnoreCase));

        var (shortTag, hintText) = DescribeSensor(id, label, isCpu, isGpu);
        return new SensorOption(id, label, value, isCpu, isGpu, shortTag, hintText);
    }

    public static (string ShortTag, string HintText) DescribeSensor(string id, string label, bool isCpu, bool isGpu)
    {
        string upperId = id.ToUpperInvariant();
        string upperLabel = label.ToUpperInvariant();

        if (isCpu)
        {
            if (upperId == "TCPUPKG" || upperLabel.Contains("PACKAGE"))
                return ("推荐", "封装综合最高温，控温最稳");

            if (upperId is "TCPUDIE" or "TCPUCCD1" or "TCPUCCD2" || upperLabel.Contains("TDIE") || upperLabel.Contains("CCD"))
                return ("推荐", "锐龙核心真实温，控温首选");

            if (upperId == "TCPUIAC" || upperLabel.Contains("IA CORES"))
                return ("核心区", "计算核心区温度，可作备选");

            if (upperId == "TCPUGTC" || upperLabel.Contains("GT CORES") || upperLabel.Contains("IGPU"))
                return ("核显", "核显温度，不建议作 CPU 主控");

            if (upperId == "TCPUIOD" || upperLabel.Contains("I/O DIE"))
                return ("IO芯片", "辅助芯片温度，不建议作主控");

            if (upperId.StartsWith("TCC") || upperLabel.Contains("CORE #"))
                return ("单核", "单核温度，易低估整体发热");

            if (upperId == "TCPU")
                return ("表面温", "主板估算表面温，略偏低滞后");

            return ("CPU", "CPU 温度传感器");
        }

        if (isGpu)
        {
            if (upperId.Contains("HOT") || upperLabel.Contains("HOTSPOT") || upperLabel.Contains("HOT SPOT"))
                return ("激进高温", "最热点高 10~15°C，压温激进");

            if (upperId.Contains("DIO") || upperId is "TGPU1" or "TGPU2" or "TGPU" || upperLabel.Contains("DIODE"))
                return ("均衡推荐", "核心常规温，静音与散热均衡");

            if (upperId.Contains("MEM") || upperLabel.Contains("MEM"))
                return ("显存", "显存温度，一般不作主控");

            if (upperId.Contains("VRM") || upperLabel.Contains("VRM"))
                return ("供电", "供电模块温度，一般不作主控");

            return ("GPU", "显卡温度传感器");
        }

        return (string.Empty, "温度传感器");
    }
}

public sealed class Aida64SharedMemorySource : ITemperatureSensorSource
{
    private const string MapName = "AIDA64_SensorValues";
    private const int MaxReadBytes = 256 * 1024;

    public string SourceName => "AIDA64 共享内存";

    public bool TryReadAllTemperatures(out List<SensorOption> sensors, out string? diagnostic)
    {
        sensors = new List<SensorOption>();
        diagnostic = null;

        try
        {
            using MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using MemoryMappedViewStream stream = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read);

            int length = (int)Math.Min(stream.Length, MaxReadBytes);
            byte[] buffer = new byte[length];
            int read = stream.Read(buffer, 0, length);
            int nullIdx = Array.IndexOf(buffer, (byte)0, 0, read);
            int validLen = nullIdx >= 0 ? nullIdx : read;

            if (validLen <= 0)
            {
                diagnostic = "AIDA64 共享内存为空";
                return false;
            }

            // AIDA64 共享内存为无根节点 XML 片段，按当前系统编码解码（兼容性最好）
            string xmlFragment = Encoding.Default.GetString(buffer, 0, validLen);
            if (!xmlFragment.Contains("<temp>", StringComparison.OrdinalIgnoreCase))
            {
                diagnostic = "AIDA64 共享内存中暂无温度节点";
                return false;
            }

            XDocument doc = XDocument.Parse($"<root>{xmlFragment}</root>");
            foreach (XElement elem in doc.Descendants("temp"))
            {
                string? id = elem.Element("id")?.Value?.Trim();
                string? label = elem.Element("label")?.Value?.Trim();
                string? valText = elem.Element("value")?.Value?.Trim();

                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(valText))
                {
                    continue;
                }

                if (float.TryParse(valText, NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
                {
                    sensors.Add(Aida64RegistrySource.BuildOption(id, string.IsNullOrEmpty(label) ? id : label, val));
                }
            }

            if (sensors.Count == 0)
            {
                diagnostic = "AIDA64 共享内存解析到 0 个有效温度传感器";
                return false;
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            diagnostic = "未开启 AIDA64 共享内存（可在 AIDA64 → 外部程序中勾选「启用共享内存」）";
            return false;
        }
        catch (Exception ex)
        {
            diagnostic = $"读取 AIDA64 共享内存异常: {ex.Message}";
            return false;
        }
    }
}

public sealed class TemperatureAggregator
{
    private readonly Aida64RegistrySource _registrySource = new();
    private readonly Aida64SharedMemorySource _sharedMemorySource = new();

    public List<SensorOption> LastKnownSensors { get; private set; } = new();

    public TemperatureReading Sample(DataSourceMode mode, string cpuSensorId, string gpuSensorId)
    {
        List<SensorOption> sensors;
        string? diag;
        string usedSource;
        bool ok;

        switch (mode)
        {
            case DataSourceMode.Aida64SharedMemory:
                ok = _sharedMemorySource.TryReadAllTemperatures(out sensors, out diag);
                usedSource = _sharedMemorySource.SourceName;
                break;

            case DataSourceMode.Aida64Registry:
                ok = _registrySource.TryReadAllTemperatures(out sensors, out diag);
                usedSource = _registrySource.SourceName;
                break;

            default: // Auto: 优先共享内存（零注册表写入开销），不可用则静默回退注册表
                if (_sharedMemorySource.TryReadAllTemperatures(out sensors, out _))
                {
                    ok = true;
                    diag = null;
                    usedSource = _sharedMemorySource.SourceName;
                }
                else
                {
                    ok = _registrySource.TryReadAllTemperatures(out sensors, out diag);
                    usedSource = _registrySource.SourceName;
                }
                break;
        }

        if (!ok)
        {
            return new TemperatureReading(
                CpuTemp: null,
                GpuTemp: null,
                CpuSensorLabel: cpuSensorId,
                GpuSensorLabel: gpuSensorId,
                GpuSleeping: false,
                HasSourceData: false,
                ActiveSourceName: usedSource,
                DiagnosticMessage: diag,
                Timestamp: DateTime.Now);
        }

        LastKnownSensors = sensors;

        string normalizedCpu = NormalizeSensorId(cpuSensorId);
        string normalizedGpu = NormalizeSensorId(gpuSensorId);

        SensorOption? cpu = sensors.FirstOrDefault(s => s.Id.Equals(normalizedCpu, StringComparison.OrdinalIgnoreCase))
                            ?? sensors.FirstOrDefault(s => s.IsCpuCandidate);
        SensorOption? gpu = sensors.FirstOrDefault(s => s.Id.Equals(normalizedGpu, StringComparison.OrdinalIgnoreCase));

        // 笔记本独显空闲休眠时，AIDA64 会暂时停止上报 GPU 温度，此时不报错、不关闭模式
        bool gpuSleeping = gpu is null && cpu is not null;

        return new TemperatureReading(
            CpuTemp: cpu is not null ? MathF.Round(cpu.Value, 1) : null,
            GpuTemp: gpu is not null ? MathF.Round(gpu.Value, 1) : null,
            CpuSensorLabel: cpu?.Label ?? (string.IsNullOrWhiteSpace(normalizedCpu) ? "未选择" : normalizedCpu),
            GpuSensorLabel: gpu?.Label ?? (gpuSleeping ? "独显休眠" : (string.IsNullOrWhiteSpace(normalizedGpu) ? "未选择" : normalizedGpu)),
            GpuSleeping: gpuSleeping,
            HasSourceData: true,
            ActiveSourceName: usedSource,
            DiagnosticMessage: gpuSleeping ? "GPU 传感器暂离线（独显可能处于节能休眠），继续上报 CPU 温度" : null,
            Timestamp: DateTime.Now);
    }

    public static string NormalizeSensorId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("Label.", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Value.", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Substring(6);
        }

        return trimmed;
    }
}

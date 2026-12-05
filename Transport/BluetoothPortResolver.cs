using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;
using CoolerMonitor.Models;

namespace CoolerMonitor.Transport;

public static partial class BluetoothPortResolver
{
    [GeneratedRegex(@"\((COM\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ComPortRegex();

    [GeneratedRegex(@"DEV_([0-9A-Fa-f]{12})", RegexOptions.IgnoreCase)]
    private static partial Regex BtDeviceMacRegex();

    [GeneratedRegex(@"BTHENUM\\.*&([0-9A-Fa-f]{12})_", RegexOptions.IgnoreCase)]
    private static partial Regex BtPortMacRegex();

    public static Task<List<SerialPortOption>> DiscoverPortsAsync(string? preferredMac = null, string? preferredPort = null)
    {
        return Task.Run(() => DiscoverPorts(preferredMac, preferredPort));
    }

    public static List<SerialPortOption> DiscoverPorts(string? preferredMac = null, string? preferredPort = null)
    {
        var btNamesByMac = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var discovered = new Dictionary<string, SerialPortOption>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // 1. 先枚举所有已配对蓝牙设备，建立 MAC -> 友好名称 映射（如 AABBCCDDEEFF -> 压风式散热器）
            using (var btSearcher = new ManagementObjectSearcher(
                "SELECT Name, DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'BTHENUM\\\\DEV_%'"))
            using (ManagementObjectCollection results = btSearcher.Get())
            {
                foreach (ManagementBaseObject obj in results)
                {
                    using (obj)
                    {
                        string? name = obj["Name"]?.ToString()?.Trim();
                        string? deviceId = obj["DeviceID"]?.ToString();
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(deviceId))
                        {
                            continue;
                        }

                        Match m = BtDeviceMacRegex().Match(deviceId);
                        if (m.Success)
                        {
                            string mac = m.Groups[1].Value.ToUpperInvariant();
                            if (!btNamesByMac.TryGetValue(mac, out string? existing) || PreferBluetoothName(name, existing))
                            {
                                btNamesByMac[mac] = name;
                            }
                        }
                    }
                }
            }

            // 2. 再枚举所有串口设备，将蓝牙虚拟 COM 口与真实设备名对应起来
            using (var portSearcher = new ManagementObjectSearcher(
                "SELECT Name, DeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'"))
            using (ManagementObjectCollection results = portSearcher.Get())
            {
                foreach (ManagementBaseObject obj in results)
                {
                    using (obj)
                    {
                        string? rawName = obj["Name"]?.ToString()?.Trim();
                        string? deviceId = obj["DeviceID"]?.ToString() ?? string.Empty;
                        if (string.IsNullOrEmpty(rawName))
                        {
                            continue;
                        }

                        Match comMatch = ComPortRegex().Match(rawName);
                        if (!comMatch.Success)
                        {
                            continue;
                        }

                        string portName = comMatch.Groups[1].Value.ToUpperInvariant();
                        bool isBt = deviceId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase);
                        string? mac = null;
                        bool isIncoming = false;
                        string friendlyName;

                        if (isBt)
                        {
                            Match macMatch = BtPortMacRegex().Match(deviceId);
                            if (macMatch.Success)
                            {
                                mac = macMatch.Groups[1].Value.ToUpperInvariant();
                                if (mac == "000000000000")
                                {
                                    isIncoming = true;
                                    mac = null;
                                    friendlyName = "蓝牙传入端口 (未绑定设备)";
                                }
                                else if (btNamesByMac.TryGetValue(mac, out string? btName))
                                {
                                    friendlyName = btName;
                                }
                                else
                                {
                                    friendlyName = $"蓝牙串口 ({mac[^4..]})";
                                }
                            }
                            else
                            {
                                friendlyName = "蓝牙标准串行";
                            }
                        }
                        else
                        {
                            // 去掉括号里的 (COMx) 避免重复显示
                            friendlyName = ComPortRegex().Replace(rawName, string.Empty).Trim();
                        }

                        int priority = ComputePriority(portName, friendlyName, mac, isBt, isIncoming, preferredMac, preferredPort);
                        discovered[portName] = new SerialPortOption(portName, friendlyName, mac, isBt, isIncoming, priority);
                    }
                }
            }
        }
        catch
        {
            // WMI 偶发异常时回退到系统 SerialPort.GetPortNames()，绝不崩溃
        }

        // 3. 补全 SerialPort.GetPortNames() 中可能未被 WMI 覆盖到的端口
        try
        {
            foreach (string rawPort in SerialPort.GetPortNames())
            {
                string portName = rawPort.Trim().ToUpperInvariant();
                if (!discovered.ContainsKey(portName))
                {
                    int priority = ComputePriority(portName, "串行端口", null, false, false, preferredMac, preferredPort);
                    discovered[portName] = new SerialPortOption(portName, "串行端口", null, false, false, priority);
                }
            }
        }
        catch
        {
            // 忽略枚举异常
        }

        return discovered.Values
            .OrderBy(p => p.SortPriority)
            .ThenBy(p => ExtractPortNumber(p.PortName))
            .ToList();
    }

    private static bool PreferBluetoothName(string candidate, string existing)
    {
        int candidateScore = ScoreBluetoothName(candidate);
        int existingScore = ScoreBluetoothName(existing);
        return candidateScore > existingScore;
    }

    private static int ScoreBluetoothName(string name)
    {
        if (name.Contains("压风式散热器", StringComparison.OrdinalIgnoreCase))
        {
            return 4;
        }

        if (name.Contains("散热器", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Cooler", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ESP32", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (name.Contains("标准串行", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Standard Serial", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    private static int ComputePriority(
        string portName,
        string friendlyName,
        string? mac,
        bool isBt,
        bool isIncoming,
        string? preferredMac,
        string? preferredPort)
    {
        if (!string.IsNullOrEmpty(preferredMac) &&
            !string.IsNullOrEmpty(mac) &&
            mac.Equals(preferredMac, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (friendlyName.Contains("散热器", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Cooler", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("ESP32", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (!string.IsNullOrEmpty(preferredPort) &&
            portName.Equals(preferredPort, StringComparison.OrdinalIgnoreCase) &&
            !isIncoming)
        {
            return 2;
        }

        if (isBt && !isIncoming)
        {
            return 3;
        }

        if (!isBt)
        {
            return 4;
        }

        return 5; // 蓝牙传入端口沉底，避免误选
    }

    private static int ExtractPortNumber(string portName)
    {
        return portName.Length > 3 && int.TryParse(portName.AsSpan(3), out int num) ? num : 999;
    }
}

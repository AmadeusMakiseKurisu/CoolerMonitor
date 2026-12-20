using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace CoolerMonitor.Services;

public enum ScheduledTaskState
{
    NotFound,
    ConfiguredExact,
    ConfiguredPathMismatch,
    ConfiguredCustomName,
    Disabled
}

public sealed record ScheduledTaskInspection(
    ScheduledTaskState State,
    string? TaskName,
    string? ConfiguredCommand,
    bool IsEnabled)
{
    public bool HasActiveTask => State is ScheduledTaskState.ConfiguredExact
        or ScheduledTaskState.ConfiguredPathMismatch
        or ScheduledTaskState.ConfiguredCustomName;
}

public static class ScheduledTaskHelper
{
    public const string TaskName = "CoolerMonitor";

    public static string GetCurrentExePath()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            exe = Process.GetCurrentProcess().MainModule?.FileName;
        }
        return string.IsNullOrWhiteSpace(exe) ? Path.Combine(AppContext.BaseDirectory, "CoolerMonitor.exe") : exe;
    }

    public static string BuildCreateTaskScript(string exePath)
    {
        string safeExe = exePath.Replace("'", "''");
        string dir = Path.GetDirectoryName(exePath) ?? string.Empty;
        string safeDir = dir.Replace("'", "''");

        return $"""
                $exe = '{safeExe}'
                $dir = '{safeDir}'
                $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
                $action = New-ScheduledTaskAction -Execute $exe -Argument '--minimized' -WorkingDirectory $dir
                $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
                $trigger.Delay = 'PT15S'
                $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries:$false -DontStopIfGoingOnBatteries:$false -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
                $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
                Register-ScheduledTask -TaskName '{TaskName}' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description '压风式散热器助手（仅插电启动，拔电自动停止）' -Force
                """;
    }

    public static string BuildAiPrompt(string exePath)
    {
        string dir = Path.GetDirectoryName(exePath) ?? string.Empty;
        return $"""
                请帮我在当前这台 Windows 电脑上为压风式散热器配套程序配置「仅插电开机自启」的计划任务，要求如下：

                1. 程序路径：{exePath}
                   工作目录：{dir}
                   启动参数：--minimized（启动后静默最小化到系统托盘）
                2. 计划任务名称：\{TaskName}
                3. 触发条件：当前登录用户登录时（AtLogOn），延迟 15 秒（PT15S）启动
                4. 电源策略：仅在接通交流电源时启动（DisallowStartIfOnBatteries = true），切换到电池供电时自动停止（StopIfGoingOnBatteries = true）
                5. 运行规则：普通用户权限即可（RunLevel = Limited / LeastPrivilege，InteractiveToken），不要勾选管理员；取消 72 小时自动终止限制（ExecutionTimeLimit = PT0S）；多实例策略设为 IgnoreNew
                6. 防重复检查：同时检查并清理 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 中名为 CoolerMonitor 的普通自启项，避免重复启动
                7. 验证：创建完成后导出计划任务 XML 核对上述全部字段无误，并告诉我是否需要额外安装配套（提示：此程序为单文件版，温度来源需确认本机已运行 AIDA64 并在「设置→硬件监视工具→外部程序」开启「启用共享内存」或「写入注册表」，且 Windows 蓝牙已配对压风式散热器）。
                """;
    }

    public static Task<ScheduledTaskInspection> InspectTaskAsync(string? currentExePath = null)
    {
        string expectedPath = NormalizePath(currentExePath ?? GetCurrentExePath());
        return Task.Run(() => InspectViaCom(expectedPath) ?? InspectViaSchtasksFallback(expectedPath));
    }

    private static ScheduledTaskInspection? InspectViaCom(string expectedPath)
    {
        object? svcObj = null;
        object? rootObj = null;
        object? tasksObj = null;
        var taskObjects = new List<object>();
        try
        {
            Type? comType = Type.GetTypeFromProgID("Schedule.Service");
            if (comType is null)
            {
                return null;
            }

            svcObj = Activator.CreateInstance(comType);
            if (svcObj is null)
            {
                return null;
            }

            dynamic svc = svcObj;
            svc.Connect();
            rootObj = svc.GetFolder(@"\");
            dynamic root = rootObj;
            tasksObj = root.GetTasks(0);
            dynamic tasks = tasksObj;

            ScheduledTaskInspection? exactCandidate = null;
            ScheduledTaskInspection? customCandidate = null;

            foreach (dynamic task in tasks)
            {
                object taskObj = (object)task;
                taskObjects.Add(taskObj);
                try
                {
                    string name = (string)task.Name;
                    bool enabled = (bool)task.Enabled;
                    string xml = (string)task.Xml;
                    string? rawCmd = ExtractExecCommandFromXml(xml);
                    string normalizedCmd = NormalizePath(rawCmd);

                    bool pointsToCurrentExe = !string.IsNullOrEmpty(normalizedCmd) &&
                                              normalizedCmd.Equals(expectedPath, StringComparison.OrdinalIgnoreCase);

                    if (name.Equals(TaskName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!enabled)
                        {
                            exactCandidate = new ScheduledTaskInspection(ScheduledTaskState.Disabled, name, rawCmd, false);
                        }
                        else if (pointsToCurrentExe)
                        {
                            exactCandidate = new ScheduledTaskInspection(ScheduledTaskState.ConfiguredExact, name, rawCmd, true);
                        }
                        else
                        {
                            exactCandidate = new ScheduledTaskInspection(ScheduledTaskState.ConfiguredPathMismatch, name, rawCmd, true);
                        }
                    }
                    else if (enabled && pointsToCurrentExe)
                    {
                        customCandidate = new ScheduledTaskInspection(ScheduledTaskState.ConfiguredCustomName, name, rawCmd, true);
                    }
                }
                catch
                {
                    // 单条任务无权读取时跳过
                }
            }

            return exactCandidate
                   ?? customCandidate
                   ?? new ScheduledTaskInspection(ScheduledTaskState.NotFound, null, null, false);
        }
        catch
        {
            return null;
        }
        finally
        {
            // 计划任务 COM 集合会为每个任务创建 RCW；逐个释放，避免长期运行后累积。
            foreach (object taskObj in taskObjects)
            {
                ReleaseComObject(taskObj);
            }

            ReleaseComObject(tasksObj);
            ReleaseComObject(rootObj);
            ReleaseComObject(svcObj);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is null || !Marshal.IsComObject(value))
        {
            return;
        }

        try
        {
            Marshal.FinalReleaseComObject(value);
        }
        catch
        {
            // 已释放或进程退出阶段忽略
        }
    }

    private static ScheduledTaskInspection InspectViaSchtasksFallback(string expectedPath)
    {
        string? xml = QueryTaskXmlViaSchtasks(TaskName);
        if (string.IsNullOrEmpty(xml))
        {
            return new ScheduledTaskInspection(ScheduledTaskState.NotFound, null, null, false);
        }

        string? rawCmd = ExtractExecCommandFromXml(xml);
        string normalizedCmd = NormalizePath(rawCmd);
        bool matches = normalizedCmd.Equals(expectedPath, StringComparison.OrdinalIgnoreCase);

        return new ScheduledTaskInspection(
            matches ? ScheduledTaskState.ConfiguredExact : ScheduledTaskState.ConfiguredPathMismatch,
            TaskName,
            rawCmd,
            true);
    }

    private static string? QueryTaskXmlViaSchtasks(string name)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Query /TN \"\\{name}\" /XML",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractExecCommandFromXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            XDocument doc = XDocument.Parse(xml);
            XElement? cmd = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Command");
            return cmd?.Value?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string trimmed = raw.Trim().Trim('"');
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    public static async Task<(bool Success, string Message)> CreateTaskElevatedAsync(string exePath)
    {
        string script = BuildCreateTaskScript(exePath);
        string wrapped = $"$ErrorActionPreference='Stop'; {script}";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };

            proc.Start();
            await proc.WaitForExitAsync();

            if (proc.ExitCode == 0)
            {
                return (true, $"已成功创建/更新计划任务 \\{TaskName}（仅插电启动 · 拔电停止 · 永不超时 · 延迟15秒）");
            }

            return (false, $"创建未完成（退出码 {proc.ExitCode}），可点击「复制命令」在管理员 PowerShell 中手动执行");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权，未修改系统计划任务");
        }
        catch (Exception ex)
        {
            return (false, $"拉起管理员 PowerShell 失败: {ex.Message}");
        }
    }

    public static async Task<(bool Success, string Message)> DeleteTaskElevatedAsync(string? taskName = null)
    {
        string target = string.IsNullOrWhiteSpace(taskName) ? TaskName : taskName;
        string safeTarget = target.Replace("'", "''");
        string wrapped = $"$ErrorActionPreference='Stop'; Unregister-ScheduledTask -TaskName '{safeTarget}' -Confirm:$false";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };

            proc.Start();
            await proc.WaitForExitAsync();

            return proc.ExitCode == 0
                ? (true, $"已删除计划任务 \\{target}")
                : (false, $"删除未完成（退出码 {proc.ExitCode}）");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权，未删除计划任务");
        }
        catch (Exception ex)
        {
            return (false, $"拉起管理员 PowerShell 失败: {ex.Message}");
        }
    }
}

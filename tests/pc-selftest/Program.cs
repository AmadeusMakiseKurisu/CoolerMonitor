using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CoolerMonitor.Models;
using CoolerMonitor.Services;
using CoolerMonitor.Transport;

// 自测（tests/）：直接引用 Release 构建的 CoolerMonitor.dll，用反射覆盖纯逻辑部分。
// 加 `gui` 参数时走另一条路径：在 STA 线程里真实创建 MainWindow、渲染曲线页并验证
// 槽位行容器透明度复位与选中描边（不连接设备、不写入配置）。

int failures = 0;

if (args.Contains("gui"))
{
    return GuiSmoke.Run();
}

void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail is null ? string.Empty : "  → " + detail)}");
    if (!ok)
    {
        failures++;
    }
}

var clientType = typeof(CoolerSerialClient);
MethodInfo tryParseState = clientType.GetMethod("TryParseState", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("TryParseState not found");
MethodInfo buildSignature = clientType.GetMethod("BuildStateSignature", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("BuildStateSignature not found");
MethodInfo describeState = clientType.GetMethod("DescribeState", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("DescribeState not found");

const string slots = "slots=2|QUIET;0:10,25:30,50:50,75:70,100:90|BAL;0:20,30:44,60:72,90:100,100:100";
string v4 = $"#STATE mode=2 duty=42 man=33 gear=0 smart=1 sched=0 ssmart=0 cal=0 src=p freq=25000 {slots} period=5 offduty=10 pc=1 paused=1 oled=1 smaster=1 sstate=idle";
string v4NoPause = v4.Replace("paused=1", "paused=0");
string v3 = $"#STATE mode=M duty=50 man=50 gear=3 smart=0 sched=0 ssmart=0 cal=0 src=k freq=15000 {slots} period=5 offduty=0";

CoolerDeviceState? Parse(string line)
{
    object?[] args = [line, null];
    bool ok = (bool)tryParseState.Invoke(null, args)!;
    return ok ? (CoolerDeviceState?)args[1] : null;
}

// 1. #STATE paused= 解析
var s4 = Parse(v4);
Check("v4 帧解析成功", s4 is not null);
Check("paused=1 → Paused == true", s4?.Paused == true, $"Paused={s4?.Paused?.ToString() ?? "null"}");
Check("paused=0 → Paused == false", Parse(v4NoPause)?.Paused == false);
Check("v3 帧缺 paused → Paused == null（旧固件不支持暂停）", Parse(v3)?.Paused is null);
Check("v3 帧其余字段仍解析", Parse(v3) is { IsManual: true, GearNumber: 3, ManualDuty: 50 });

// 2. 状态签名包含 paused
string sigPaused = (string)buildSignature.Invoke(null, [s4!])!;
string sigResumed = (string)buildSignature.Invoke(null, [Parse(v4NoPause)!])!;
Check("BuildStateSignature 区分 paused 1/0", !string.Equals(sigPaused, sigResumed, StringComparison.Ordinal));
Check("BuildStateSignature 含 |paused 段", sigPaused.Contains("|paused", StringComparison.Ordinal), sigPaused);

// 3. DescribeState 命名与暂停
string describe = (string)describeState.Invoke(null, [s4!])!;
Check("DescribeState 基础用 SLOT", describe.Contains("SLOT 2/2", StringComparison.Ordinal), describe);
Check("DescribeState 标出电脑暂停推送", describe.Contains("电脑暂停推送", StringComparison.Ordinal), describe);
string describeGear = (string)describeState.Invoke(null, [Parse(v3)!])!;
Check("DescribeState 挡位用 GEAR", describeGear.Contains("GEAR 3", StringComparison.Ordinal), describeGear);

// MANUAL 基础
string v4Manual = v4.Replace("mode=2", "mode=M").Replace("man=33", "man=33");
string describeManual = (string)describeState.Invoke(null, [Parse(v4Manual)!])!;
Check("DescribeState MANUAL 基础", describeManual.Contains("MANUAL 33%", StringComparison.Ordinal), describeManual);

// 4. 通知正文去重
Check("设备端：前缀在 source=设备端 时去掉",
    NotificationCenter.StripSourcePrefix("设备端：已退出时间表接管", "设备端") == "已退出时间表接管");
Check("电脑端：前缀在 source=电脑端 时去掉",
    NotificationCenter.StripSourcePrefix("电脑端：OLED 已关闭", "电脑端") == "OLED 已关闭");
Check("source 不同时保留前缀",
    NotificationCenter.StripSourcePrefix("设备端：已退出时间表接管", "时间表") == "设备端：已退出时间表接管");
Check("无前缀文本不变",
    NotificationCenter.StripSourcePrefix("已交给时间表", "时间表") == "已交给时间表");

// 5. config.json 缺键 → null；有值 → 解析
var empty = JsonSerializer.Deserialize<AppSettings>("{}")!;
Check("旧 config 缺键时三个可选字段为 null",
    empty.ManualPresetDutyPercent is null && empty.OffDutyPercent is null && empty.SmartPeriodSeconds is null);
var filled = JsonSerializer.Deserialize<AppSettings>(
    "{\"ManualPresetDutyPercent\":45,\"OffDutyPercent\":0,\"SmartPeriodSeconds\":8}")!;
Check("config 有值时解析正确",
    filled.ManualPresetDutyPercent == 45 && filled.OffDutyPercent == 0 && filled.SmartPeriodSeconds == 8);

// 6. #PAUSE 命令文本（SendPauseAsync 的能力门禁由 SupportsPause 决定，未连接无法实测发送）
var sendPause = clientType.GetMethod("SendPauseAsync");
Check("存在 SendPauseAsync(bool)", sendPause is not null);
var supportsPause = clientType.GetProperty("SupportsPause");
Check("存在 SupportsPause 属性", supportsPause is not null);

var lastStateProp = clientType.GetProperty("LastDeviceState");
var client = new CoolerSerialClient();
lastStateProp!.SetValue(client, s4);
Check("SupportsPause = true（最新帧带 paused）", (bool)supportsPause!.GetValue(client)!);
lastStateProp.SetValue(client, Parse(v3));
Check("SupportsPause = false（旧固件帧缺 paused）", !(bool)supportsPause.GetValue(client)!);
lastStateProp.SetValue(client, null);
Check("SupportsPause = false（还没有状态帧）", !(bool)supportsPause.GetValue(client)!);
var pauseTask = (Task<bool>)sendPause!.Invoke(client, [true, default(CancellationToken)])!;
Check("未握手时 SendPauseAsync 直接返回 false（不向旧设备发 #PAUSE）", !pauseTask.Result);

// 7. 行首活动条属性不在 JSON 里
var gearJson = JsonSerializer.Serialize(new GearProfile(1, "低", 600));
Check("GearProfile 的 IsActiveBase/IsScheduleTarget 不写进 JSON",
    !gearJson.Contains("IsActiveBase", StringComparison.Ordinal) &&
    !gearJson.Contains("IsScheduleTarget", StringComparison.Ordinal));

// 版本：界面短版本必须带补丁号，能区分 3.3.6/3.3.7
Check("AppInfo.Version == 3.3.7", AppInfo.Version == "3.3.7", AppInfo.Version);
Check("AppInfo.DisplayVersion == v3.3.7", AppInfo.DisplayVersion == "v3.3.7", AppInfo.DisplayVersion);

// 8. 时间表 21.4 #3/#4 的候选集合语义（EvaluateScheduleAsync 依赖 GetRawActive 判“当前时段”）
static ScheduleEntry NewEntry(string start, string end)
{
    var entry = new ScheduleEntry
    {
        StartText = start,
        EndText = end,
        Target = "S1"
    };
    entry.Mon = entry.Tue = entry.Wed = entry.Thu = entry.Fri = entry.Sat = entry.Sun = true;
    return entry;
}

DateTime now = DateTime.Now;
var covering = NewEntry("00:00", "23:59");
Check("#4 覆盖当前的条目 → GetRawActive 命中",
    SchedulePlan.Build([covering], masterEnabled: true).GetRawActive(now) is not null);

var nonCovering = NewEntry(
    now.AddHours(2).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
    now.AddHours(3).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
Check("#4 未生效条目（时间不覆盖当前）→ GetRawActive 为空",
    SchedulePlan.Build([nonCovering], masterEnabled: true).GetRawActive(now) is null);

// #4：把同一条改成覆盖当前 → 下一次评估立即命中（编辑入口会立即 EvaluateScheduleAsync）
nonCovering.StartText = "00:00";
nonCovering.EndText = "23:59";
Check("#4 改成覆盖当前后 → GetRawActive 立即命中",
    SchedulePlan.Build([nonCovering], masterEnabled: true).GetRawActive(now) is not null);

// #3：生效条目改成不覆盖当前 → 候选消失，EvaluateScheduleAsync 走 active == null 的退出分支（yieldPeriod:false）
covering.StartText = now.AddHours(2).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
covering.EndText = now.AddHours(3).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
Check("#3 生效条目改成不覆盖当前 → 候选消失（退出分支不记让出）",
    SchedulePlan.Build([covering], masterEnabled: true).GetRawActive(now) is null);

// 停用条目同样不会成为候选（生效条目被取消启用 → 退出并记让出，由 EvaluateScheduleAsync 处理）
covering.StartText = "00:00";
covering.EndText = "23:59";
covering.Enabled = false;
Check("停用条目不参与候选", SchedulePlan.Build([covering], masterEnabled: true).GetRawActive(now) is null);

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

/// <summary>
/// GUI 冒烟：真实创建 MainWindow（不连接设备、不保存配置），渲染曲线页，
/// 复现“拖动后整列变暗”的容器透明度残留并验证 ResetSlotRowOpacities 能把所有容器复位，
/// 同时确认 ListBoxItem 模板不再带默认选中样式、选中行用描边标出。
/// 该进程末尾直接 Environment.Exit，不触发 ExitApplicationAsync，因此不会写 config.json / profiles.json。
/// </summary>
internal static class GuiSmoke
{
    private static readonly string OutDir =
        Path.Combine(AppContext.BaseDirectory, "shots");

    public static int Run()
    {
        int rc = 1;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CoolerMonitor;component/Themes/DarkTheme.xaml")
                });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CoolerMonitor;component/Themes/Controls.xaml")
                });

                AppSettings settings = SettingsStore.Load();
                var window = new CoolerMonitor.MainWindow(
                    settings,
                    startHidden: false,
                    skipAutoConnect: true,
                    initialPage: "Curve");
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -4000;
                window.Top = -4000;
                window.Width = 1500;
                window.Height = 950;
                window.ShowInTaskbar = false;
                window.Show();
                DoEvents();
                window.UpdateLayout();
                DoEvents();

                if (window.FindName("CurveSlotListBox") is not ListBox list)
                {
                    throw new InvalidOperationException("CurveSlotListBox not found");
                }

                Directory.CreateDirectory(OutDir);
                int rows = window.CurveSlots.Count;
                Console.WriteLine($"INFO  CurveSlots.Count = {rows}");
                if (rows < 3)
                {
                    throw new InvalidOperationException("曲线库槽位不足 3 个，无法验证拖动");
                }

                ListBoxItem? Container(int index) =>
                    list.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;

                int realized = 0;
                for (int i = 0; i < rows; i++)
                {
                    if (Container(i) is { } c)
                    {
                        realized++;
                        Console.WriteLine($"INFO  row[{i}] opacity={c.Opacity:0.00}");
                    }
                }

                bool allOpaque = realized == rows &&
                                 Enumerable.Range(0, rows).All(i => Container(i) is { Opacity: >= 0.999 });
                Console.WriteLine($"{(allOpaque ? "PASS" : "FAIL")}  初始所有已实现容器透明度 = 1（realized={realized}/{rows}）");

                // 1) 模拟容器复用留下的残留：把已实现容器都设成拖动中的 0.35（旧实现只在 EndSlotDrag
                //    复位最后记录的那一个容器，其余被复用/换代的容器会一直保持 0.35 → 整列变暗）
                for (int i = 0; i < rows; i++)
                {
                    if (Container(i) is { } c)
                    {
                        c.Opacity = 0.35;
                    }
                }

                int dimRows = Enumerable.Range(0, rows).Count(i => Container(i) is { } c && Math.Abs(c.Opacity - 0.35) < 0.001);
                SaveShot(window, Path.Combine(OutDir, "curve-before-fix.png"));
                Console.WriteLine($"INFO  模拟残留后变暗行数 = {dimRows}/{rows}");
                Console.WriteLine($"{(dimRows == rows ? "PASS" : "FAIL")}  模拟容器复用残留：所有行都处于 0.35");

                // 2) 调用修复方法（EndSlotDrag 内部同样会调用它）
                MethodInfo reset = typeof(CoolerMonitor.MainWindow).GetMethod(
                    "ResetSlotRowOpacities",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("ResetSlotRowOpacities not found");
                reset.Invoke(window, null);
                window.UpdateLayout();
                DoEvents();

                int stillDim = Enumerable.Range(0, rows).Count(i => Container(i) is { } c && Math.Abs(c.Opacity - 1.0) > 0.001);
                Console.WriteLine($"{(stillDim == 0 ? "PASS" : "FAIL")}  ResetSlotRowOpacities 后所有容器透明度 = 1（残留 {stillDim} 行）");

                // 3) 模板：ListBoxItem 只含 ContentPresenter，但保留选中描边
                var style = list.ItemContainerStyle;
                bool hasTemplate = style?.Setters.OfType<Setter>().Any(s => s.Property == Control.TemplateProperty) == true;
                Console.WriteLine($"{(hasTemplate ? "PASS" : "FAIL")}  ListBoxItem 使用自定义模板（无默认选中高亮）");

                list.SelectedItem = window.CurveSlots[1];
                window.UpdateLayout();
                DoEvents();
                SaveShot(window, Path.Combine(OutDir, "curve-after-fix.png"));

                // 4) 行首活动条：IsActiveBase / IsScheduleTarget → DataTrigger 显示 3px 竖条
                window.CurveSlots[0].IsActiveBase = true;
                window.CurveSlots[1].IsScheduleTarget = true;
                window.UpdateLayout();
                DoEvents();

                var activeBar = FindByName(Container(0), "SlotActiveBar");
                var scheduleBar = FindByName(Container(1), "SlotScheduleBar");
                bool activeVisible = activeBar?.Visibility == Visibility.Visible;
                bool scheduleVisible = scheduleBar?.Visibility == Visibility.Visible;
                Console.WriteLine($"{(activeVisible ? "PASS" : "FAIL")}  当前基础行显示绿色活动条（SlotActiveBar.Visibility={activeBar?.Visibility.ToString() ?? "null"}）");
                Console.WriteLine($"{(scheduleVisible ? "PASS" : "FAIL")}  时间表接管目标行显示浅绿活动条（SlotScheduleBar.Visibility={scheduleBar?.Visibility.ToString() ?? "null"}）");
                SaveShot(window, Path.Combine(OutDir, "curve-activity-bars.png"));

                // 5) 新建挡位的默认名不能与界面上的“GEAR 序号”前缀重复（v3.3.2 终审）
                MethodInfo addGear = typeof(CoolerMonitor.MainWindow).GetMethod(
                    "AddGearButton_Click",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("AddGearButton_Click not found");
                int gearsBefore = window.Gears.Count;
                addGear.Invoke(window, [null!, new RoutedEventArgs()]);
                window.UpdateLayout();
                DoEvents();
                string? newGearName = window.Gears.Count == gearsBefore + 1
                    ? window.Gears[window.Gears.Count - 1].Name
                    : null;
                bool noDuplicate = newGearName is not null &&
                                   newGearName.StartsWith("PRESET ", StringComparison.Ordinal) &&
                                   !newGearName.Replace(" ", string.Empty).Contains("GEAR", StringComparison.OrdinalIgnoreCase);
                Console.WriteLine($"{(noDuplicate ? "PASS" : "FAIL")}  新建挡位默认名不与 GEAR 前缀重复（name={newGearName ?? "null"}）");

                Console.WriteLine($"INFO  截图目录: {OutDir}");
                Console.WriteLine("GUI OK");
                rc = 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GUI FAIL: {ex}");
                rc = 2;
            }
            finally
            {
                Console.Out.Flush();
                Environment.Exit(rc);
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return rc;
    }

    private static FrameworkElement? FindByName(DependencyObject? root, string name)
    {
        if (root is null)
        {
            return null;
        }

        if (root is FrameworkElement element && string.Equals(element.Name, name, StringComparison.Ordinal))
        {
            return element;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindByName(VisualTreeHelper.GetChild(root, i), name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void SaveShot(Window window, string path)
    {
        int width = (int)Math.Ceiling(window.ActualWidth > 1 ? window.ActualWidth : window.Width);
        int height = (int)Math.Ceiling(window.ActualHeight > 1 ? window.ActualHeight : window.Height);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"INFO  saved {path} ({width}x{height})");
    }

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}

using System.Collections;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Resources;
using System.Windows.Threading;
using CoolerMonitor.Controls;
using CoolerMonitor.Models;
using CoolerMonitor.Services;
using CoolerMonitor.Transport;

// 自测（tests/）：直接引用 Release 构建的 CoolerMonitor.dll，用反射覆盖纯逻辑部分。
// 加 `gui` 参数时走另一条路径：在 STA 线程里真实创建 MainWindow、渲染曲线页并验证
// 槽位行容器透明度复位与选中描边（不连接设备、不写入配置）。
// v3.3.8 使用说明抽屉：纯逻辑部分追加内嵌指南、页面→章节映射、图片解析入口、问号按钮与 F1 注册的断言；
// gui 部分追加监控页未连接整窗截图、问号按钮 / F1 / Esc 的真实行为，以及浅色、深色主题下
// 抽屉打开的整窗截图（都写在 bin 下的 shots/ 目录）。
// v3.3.11 设置页「启动时自动连接散热器」开关：gui 部分追加开关与配置一致的只读断言，以及跳过自动连接时日志留痕的断言。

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

// 版本：界面短版本必须带补丁号，能区分 3.3.8/3.3.9/3.3.8
Check("AppInfo.Version == 3.3.11", AppInfo.Version == "3.3.11", AppInfo.Version);
Check("AppInfo.DisplayVersion == v3.3.11", AppInfo.DisplayVersion == "v3.3.11", AppInfo.DisplayVersion);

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

// 9. 使用说明抽屉（v3.3.8）：内嵌指南、页面→章节映射、图片解析入口、问号按钮与 F1 的注册。
//    抽屉 / 按钮 / 快捷键在真实窗口上的行为和截图在 gui 路径里验证。
string[] guideSections =
[
    "快速上手", "核心概念", "监控页", "曲线与挡位", "智能调节", "时间表", "噪音校准",
    "设置与开机启动", "异常状态与风扇行为", "日志与排障", "常见问题"
];

// 9.1 内嵌资源 docs/使用指南.md 能从主程序集读出来，且包含全部二级标题
Uri guideUri = HelpDrawer.GuideSourceUri;
Check("HelpDrawer.GuideSourceUri 指向主程序集内嵌的 docs/使用指南.md",
    guideUri.Scheme == "pack" &&
    Uri.UnescapeDataString(guideUri.AbsolutePath) ==
    $"/{typeof(HelpDrawer).Assembly.GetName().Name};component/docs/使用指南.md",
    guideUri.AbsoluteUri);

string? guide = GuideChecks.ReadText(guideUri, out string? guideError);
Check("内嵌资源 docs/使用指南.md 能从主程序集读出来",
    guide is { Length: > 0 },
    guideError ?? $"字符数={guide?.Length}");

List<string> headings = GuideChecks.SecondLevelHeadings(guide ?? string.Empty);
string[] missingSections = guideSections.Where(heading => !headings.Contains(heading)).ToArray();
Check("指南包含全部 11 个二级标题",
    missingSections.Length == 0,
    missingSections.Length == 0
        ? $"资源内二级标题共 {headings.Count} 个"
        : $"资源内二级标题共 {headings.Count} 个；缺少：{string.Join("、", missingSections)}");

// 9.2 页面→章节映射覆盖所有页面，且映射到的标题都在指南里
string[] pages = ["Monitor", "Curve", "Smart", "Schedule", "Noise", "Settings", "StartupConfig", "Log"];
var agreedMap = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["Monitor"] = "监控页",
    ["Curve"] = "曲线与挡位",
    ["Smart"] = "智能调节",
    ["Schedule"] = "时间表",
    ["Noise"] = "噪音校准",
    ["Settings"] = "设置与开机启动",
    ["StartupConfig"] = "设置与开机启动",
    ["Log"] = "日志与排障"
};
IReadOnlyDictionary<string, string> sectionMap = HelpDrawer.PageSectionMap;
string[] unmappedPages = pages.Where(page => !sectionMap.ContainsKey(page)).ToArray();
Check("页面→章节映射覆盖全部 8 个页面（Monitor…Log）",
    unmappedPages.Length == 0,
    unmappedPages.Length == 0
        ? string.Join("，", pages.Select(page => $"{page}→{sectionMap[page]}"))
        : $"没有登记：{string.Join("、", unmappedPages)}");

string[] danglingSections = sectionMap
    .Where(pair => !headings.Contains(pair.Value))
    .Select(pair => $"{pair.Key}→{pair.Value}")
    .ToArray();
Check("映射到的章节标题都在指南的二级标题里",
    danglingSections.Length == 0,
    danglingSections.Length == 0 ? $"已核对 {sectionMap.Count} 条" : $"指南里没有：{string.Join("、", danglingSections)}");

string[] mismatched = agreedMap
    .Where(pair =>
        !sectionMap.TryGetValue(pair.Key, out string? section) ||
        !string.Equals(section, pair.Value, StringComparison.Ordinal))
    .Select(pair => sectionMap.TryGetValue(pair.Key, out string? actual)
        ? $"{pair.Key}→{actual}（约定 {pair.Value}）"
        : $"{pair.Key} 未登记（约定 {pair.Value}）")
    .ToArray();
Check("各页面的映射与约定一致",
    mismatched.Length == 0,
    mismatched.Length == 0 ? null : string.Join("、", mismatched));

Check("未登记页面 / null 回落到 DefaultSection（快速上手）",
    HelpDrawer.DefaultSection == "快速上手" &&
    HelpDrawer.SectionForPage(null) == "快速上手" &&
    HelpDrawer.SectionForPage("not-a-page") == "快速上手",
    $"DefaultSection={HelpDrawer.DefaultSection}，SectionForPage(null)={HelpDrawer.SectionForPage(null)}");
Check("SectionForPage 逐页结果与映射表一致",
    pages.All(page => HelpDrawer.SectionForPage(page) == sectionMap[page]));

// 9.3 指南里每个 ![](images/xx.png) 引用都能经 HelpDrawer.TryResolveImage 得到非空 ImageSource
List<string> imageSources = GuideChecks.ImageSources(guide ?? string.Empty);
var imageProblems = new List<string>();
foreach (string relativePath in imageSources)
{
    if (!GuideChecks.ResolvesToImage(relativePath, out string reason))
    {
        imageProblems.Add($"{relativePath}（{reason}）");
    }
}
Check("指南里每个 ![](images/xx.png) 引用都能解析成非空 ImageSource",
    imageProblems.Count == 0,
    imageSources.Count == 0
        ? "指南里当前没有图片引用（自然通过）"
        : imageProblems.Count == 0
            ? $"引用 {imageSources.Count} 处，全部解码成功"
            : string.Join("；", imageProblems));

// 解析入口自己要分得出“有 / 没有”：缺失资源必须返回 false 且不抛异常，否则上一条恒真
Check("图片解析入口对缺失资源返回 false（不抛异常）",
    !HelpDrawer.TryResolveImage("images/selftest-missing.png", out _, out _));

// 主程序集里已内嵌的 docs/images/*.png 也都走同一入口解析出来（仓库里还没有图片时为 0 个）
string[] embeddedImages = GuideChecks.EmbeddedImageKeys(typeof(HelpDrawer).Assembly);
string[] embeddedBroken = embeddedImages
    .Where(key => !GuideChecks.ResolvesToImage(key["docs/".Length..], out _))
    .ToArray();
Check("主程序集内嵌的 docs/images/*.png 都能经同一入口解析",
    embeddedBroken.Length == 0,
    embeddedBroken.Length == 0 ? $"内嵌图片 {embeddedImages.Length} 个" : $"解析失败：{string.Join("、", embeddedBroken)}");

// 9.4 主窗口能找到问号按钮与帮助抽屉；F1 已注册到窗口的 PreviewKeyDown。
//    这里读构造函数 / 处理方法的 IL：方法存在不等于已经 += 到事件上。
Type mainWindowType = typeof(CoolerMonitor.MainWindow);
FieldInfo? helpButtonField = mainWindowType.GetField("HelpButton", BindingFlags.NonPublic | BindingFlags.Instance);
FieldInfo? helpDrawerField = mainWindowType.GetField("HelpDrawer", BindingFlags.NonPublic | BindingFlags.Instance);
Check("主窗口有 x:Name=HelpButton（问号按钮，Button）",
    helpButtonField?.FieldType == typeof(Button),
    helpButtonField?.FieldType.ToString() ?? "没有这个字段");
Check("主窗口有 x:Name=HelpDrawer（使用说明抽屉，HelpDrawer）",
    helpDrawerField?.FieldType == typeof(HelpDrawer),
    helpDrawerField?.FieldType.ToString() ?? "没有这个字段");

ConstructorInfo? windowCtor = mainWindowType.GetConstructor(
    [typeof(AppSettings), typeof(bool), typeof(bool), typeof(string), typeof(bool)]);
MethodInfo? previewKeyDown = mainWindowType.GetMethod(
    "MainWindow_PreviewKeyDown",
    BindingFlags.NonPublic | BindingFlags.Instance);
List<ILInstruction> ctorIL = windowCtor is null ? [] : GuideChecks.ReadIL(windowCtor);
bool previewWired = ctorIL.Any(instruction => instruction.Method?.Name == "add_PreviewKeyDown");
bool handlerReferenced = previewKeyDown is not null &&
                         ctorIL.Any(instruction => instruction.LoadsAddressOf(previewKeyDown));
Check("F1 快捷键已注册：构造函数里 PreviewKeyDown += MainWindow_PreviewKeyDown",
    previewWired && handlerReferenced,
    previewWired && handlerReferenced
        ? null
        : previewWired ? "没有把 MainWindow_PreviewKeyDown 挂到事件上" : "构造函数里没有 add_PreviewKeyDown");

bool handlesF1 = previewKeyDown is not null &&
                 GuideChecks.ReadIL(previewKeyDown).Any(instruction => instruction.LoadsConstant((int)Key.F1));
Check("MainWindow_PreviewKeyDown 处理的是 Key.F1",
    handlesF1,
    previewKeyDown is null ? "没有这个方法" : handlesF1 ? null : "方法体里没有 Key.F1 常量");

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

/// <summary>
/// 使用说明相关的纯逻辑检查用到的工具：读 pack 资源、解析 Markdown、解码图片、读方法体的 IL。
/// </summary>
internal static class GuideChecks
{
    private static readonly Regex ClosingHashes = new(@"\s#+$", RegexOptions.Compiled);
    private static readonly Regex ImagePattern =
        new(@"!\[[^\]]*\]\(\s*(?<url>[^)\s]+)(?:\s+[^)]*)?\s*\)", RegexOptions.Compiled);

    private static readonly Regex AbsoluteUri = new(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:", RegexOptions.Compiled);
    private static readonly Dictionary<short, OpCode> OpcodeTable = BuildOpcodeTable();

    /// <summary>按 pack URI 读内嵌资源的文本；读不出来时返回 null，error 说明原因。</summary>
    public static string? ReadText(Uri packUri, out string? error)
    {
        try
        {
            StreamResourceInfo? info = Application.GetResourceStream(packUri);
            if (info is null)
            {
                error = $"GetResourceStream({packUri.AbsoluteUri}) 返回 null";
                return null;
            }

            using StreamReader reader = new(info.Stream, Encoding.UTF8);
            error = null;
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>代码围栏之外以“## ”开头的行；结尾的闭合 # 串按 CommonMark 规则去掉。</summary>
    public static List<string> SecondLevelHeadings(string markdown)
    {
        var headings = new List<string>();
        bool fenced = false;
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (fenced || !line.StartsWith("## ", StringComparison.Ordinal))
            {
                continue;
            }

            headings.Add(ClosingHashes.Replace(line[3..].Trim(), string.Empty).Trim());
        }

        return headings;
    }

    /// <summary>图片语法里写的相对路径（images/xx.png 这类）；http(s)、data: 等绝对地址不经资源解析，不收。</summary>
    public static List<string> ImageSources(string markdown) =>
        ImagePattern.Matches(markdown)
            .Select(match => match.Groups["url"].Value)
            .Where(url => !AbsoluteUri.IsMatch(url))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>经 HelpDrawer.TryResolveImage 取资源流并解码成 ImageSource；成功时 reason 是像素尺寸。</summary>
    public static bool ResolvesToImage(string relativePath, out string reason)
    {
        try
        {
            if (!HelpDrawer.TryResolveImage(relativePath, out Uri packUri, out Stream? stream) || stream is null)
            {
                reason = $"资源缺失（{packUri.AbsoluteUri}）";
                return false;
            }

            using (stream)
            {
                if (stream.Length == 0)
                {
                    reason = "资源流为空";
                    return false;
                }

                BitmapFrame frame = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad).Frames[0];
                ImageSource source = frame;
                if (source.Width <= 0 || source.Height <= 0 || frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
                {
                    reason = "ImageSource 尺寸为 0";
                    return false;
                }

                reason = $"{frame.PixelWidth}×{frame.PixelHeight}";
                return true;
            }
        }
        catch (Exception ex)
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>主程序集 .g.resources 里位于 docs/images/ 下的键（csproj 的 Resource Include="docs\images\*.png"）。</summary>
    public static string[] EmbeddedImageKeys(Assembly assembly)
    {
        using Stream? resources = assembly.GetManifestResourceStream(assembly.GetName().Name + ".g.resources");
        if (resources is null)
        {
            return [];
        }

        var keys = new List<string>();
        using System.Resources.ResourceReader reader = new(resources);
        foreach (DictionaryEntry entry in reader)
        {
            if (entry.Key is string key && key.StartsWith("docs/images/", StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(key);
            }
        }

        return [.. keys];
    }

    private static Dictionary<short, OpCode> BuildOpcodeTable()
    {
        var table = new Dictionary<short, OpCode>();
        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.FieldType == typeof(OpCode) && field.GetValue(null) is OpCode code)
            {
                table[code.Value] = code;
            }
        }

        return table;
    }

    /// <summary>顺序走一遍方法体的 IL；带成员操作数的指令解析出目标方法 / 字段。</summary>
    public static List<ILInstruction> ReadIL(MethodBase method)
    {
        var instructions = new List<ILInstruction>();
        byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            return instructions;
        }

        Module module = method.Module;
        Type[]? typeArguments = method.DeclaringType is { IsGenericType: true } declaring
            ? declaring.GetGenericArguments()
            : null;
        Type[]? methodArguments = method is MethodInfo { IsGenericMethod: true } generic
            ? generic.GetGenericArguments()
            : null;
        int position = 0;

        int SignedByte() => (sbyte)il[position++];

        int Int32()
        {
            int value = BitConverter.ToInt32(il, position);
            position += 4;
            return value;
        }

        object? ResolveMember(int token)
        {
            try
            {
                return module.ResolveMethod(token, typeArguments, methodArguments);
            }
            catch
            {
                // ldtoken / ldsfld 等的操作数是字段
                try
                {
                    return module.ResolveField(token, typeArguments, methodArguments);
                }
                catch
                {
                    return null;
                }
            }
        }

        while (position < il.Length)
        {
            short value = il[position++];
            if (value == 0xFE)
            {
                value = (short)(0xFE00 | il[position++]);
            }

            OpCode code = OpcodeTable[value];
            object? operand = null;
            switch (code.OperandType)
            {
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                    operand = SignedByte();
                    break;
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineTok:
                    int token = Int32();
                    if (code.OperandType == OperandType.InlineMethod || code == OpCodes.Ldtoken)
                    {
                        operand = ResolveMember(token);
                    }
                    break;
                case OperandType.InlineI:
                case OperandType.InlineBrTarget:
                case OperandType.InlineString:
                case OperandType.InlineSig:
                case OperandType.InlineType:
                case OperandType.ShortInlineR:
                    position += 4;
                    break;
                case OperandType.InlineSwitch:
                    position += 4 * Int32();
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
            }

            instructions.Add(new ILInstruction(code, operand));
        }

        return instructions;
    }
}

/// <summary>一条 IL 指令：操作码与已解析的操作数（方法 / 字段成员或整数常量）。</summary>
internal readonly record struct ILInstruction(OpCode Op, object? Operand)
{
    public MethodBase? Method => Operand as MethodBase;

    /// <summary>是否是 ldftn / ldvirtftn，且目标正好是这个方法。</summary>
    public bool LoadsAddressOf(MethodBase method) =>
        (Op == OpCodes.Ldftn || Op == OpCodes.Ldvirtftn) && Method == method;

    /// <summary>是否是把指定 int 常量压栈的指令（ldc.i4 / ldc.i4.s …）。</summary>
    public bool LoadsConstant(int value) =>
        Op.Name?.StartsWith("ldc.i4", StringComparison.Ordinal) == true &&
        Operand is int constant &&
        constant == value;
}

/// <summary>
/// GUI 冒烟：真实创建 MainWindow（不连接设备、不保存配置），渲染曲线页，
/// 复现“拖动后整列变暗”的容器透明度残留并验证 ResetSlotRowOpacities 能把所有容器复位，
/// 同时确认 ListBoxItem 模板不再带默认选中样式、选中行用描边标出。
/// v3.3.8 追加：使用说明抽屉（问号按钮 / F1 / Esc 的真实行为、浅色与深色主题下的整窗截图）
/// 和监控页未连接整窗截图。
/// 该进程末尾直接 Environment.Exit，不触发 ExitApplicationAsync。
/// 曲线库的落盘在本进程里被拦住（见 BlockLibraryWrites）；config.json 只有窗口启动时应用自己的
/// 路径会碰（例如记住当前麦克风，与真实启动相同），自测代码本身不保存配置。
/// gui 路径的 PASS / FAIL 行同样计入汇总，全部通过才打印 ALL PASS。
/// </summary>
internal static class GuiSmoke
{
    private static readonly string OutDir =
        Path.Combine(AppContext.BaseDirectory, "shots");

    private static readonly string LightThemeUri = "pack://application:,,,/CoolerMonitor;component/Themes/LightTheme.xaml";

    private static int failures;

    private static void Check(string name, bool ok, string? detail = null)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail is null ? string.Empty : "  → " + detail)}");
        if (!ok)
        {
            failures++;
        }
    }

    /// <summary>gui 路径里原来就地拼接的 PASS / FAIL 行：文字不变，只是让失败也计入汇总。</summary>
    private static void Report(string line, bool ok)
    {
        Console.WriteLine(line);
        if (!ok)
        {
            failures++;
        }
    }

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
                BlockLibraryWrites();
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
                Report($"{(allOpaque ? "PASS" : "FAIL")}  初始所有已实现容器透明度 = 1（realized={realized}/{rows}）", allOpaque);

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
                Report($"{(dimRows == rows ? "PASS" : "FAIL")}  模拟容器复用残留：所有行都处于 0.35", dimRows == rows);

                // 2) 调用修复方法（EndSlotDrag 内部同样会调用它）
                MethodInfo reset = typeof(CoolerMonitor.MainWindow).GetMethod(
                    "ResetSlotRowOpacities",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("ResetSlotRowOpacities not found");
                reset.Invoke(window, null);
                window.UpdateLayout();
                DoEvents();

                int stillDim = Enumerable.Range(0, rows).Count(i => Container(i) is { } c && Math.Abs(c.Opacity - 1.0) > 0.001);
                Report($"{(stillDim == 0 ? "PASS" : "FAIL")}  ResetSlotRowOpacities 后所有容器透明度 = 1（残留 {stillDim} 行）", stillDim == 0);

                // 3) 模板：ListBoxItem 只含 ContentPresenter，但保留选中描边
                var style = list.ItemContainerStyle;
                bool hasTemplate = style?.Setters.OfType<Setter>().Any(s => s.Property == Control.TemplateProperty) == true;
                Report($"{(hasTemplate ? "PASS" : "FAIL")}  ListBoxItem 使用自定义模板（无默认选中高亮）", hasTemplate);

                list.SelectedItem = window.CurveSlots[1];
                window.UpdateLayout();
                DoEvents();
                SaveShot(window, Path.Combine(OutDir, "curve-after-fix.png"));

                // 6) 使用说明抽屉（v3.3.8）：问号按钮 / F1 / Esc 的真实行为、浅色与深色主题下的整窗截图，
                //    外加监控页未连接整窗截图。编号排在最后，但必须跑在第 4、5 步之前：那两步会在内存里改曲线库
                //    （活动条标记、新增挡位），会出现在监控页的模式行里，不能进文档截图。
                // 导航图标（v3.3.9）：七个图标从字符改成 16×16 矢量 Path，尺寸、左边缘、垂直中心必须完全一致；
                // 用字符当图时每个字形的宽度和基线都不同，怎么排都排不齐，这条断言防止再退回去
                string[] navItems = { "NavMonitorItem", "NavCurveItem", "NavSmartItem", "NavScheduleItem", "NavNoiseItem", "NavSettingsItem", "NavLogItem" };
                List<string> iconProblems = new();
                List<double> iconX = new();
                List<double> iconY = new();
                List<string?> iconFigures = new();
                foreach (string navName in navItems)
                {
                    if (window.FindName(navName) is not RadioButton navItem || navItem.Content is not Grid navContent)
                    {
                        iconProblems.Add($"{navName} 取不到 RadioButton 或内容不是 Grid");
                        continue;
                    }

                    System.Windows.Shapes.Path? iconPath = navContent.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault();
                    if (iconPath is null)
                    {
                        iconProblems.Add($"{navName} 没有矢量图标 Path");
                        continue;
                    }

                    if (navContent.Children.OfType<TextBlock>().Any(text => Grid.GetColumn(text) == 0))
                    {
                        iconProblems.Add($"{navName} 还留着当图标用的字符");
                    }

                    if (Math.Abs(iconPath.ActualWidth - 16) > 0.01 || Math.Abs(iconPath.ActualHeight - 16) > 0.01)
                    {
                        iconProblems.Add($"{navName} 图标尺寸 {iconPath.ActualWidth:0.#}×{iconPath.ActualHeight:0.#}");
                    }

                    // 位置按“相对导航项”量：各项是竖向堆叠的，相对窗口的 Y 本来就该不同，
                    // 要对齐的是图标在同一行里的横向位置与垂直居中
                    Point topLeft = iconPath.TranslatePoint(new Point(0, 0), navItem);
                    iconX.Add(Math.Round(topLeft.X, 1));
                    iconY.Add(Math.Round(topLeft.Y, 1));
                    iconFigures.Add((iconPath.Data as PathGeometry)?.Figures.ToString());
                }

                Check("七个导航图标都是 16×16 矢量 Path，没有残留字符图标",
                    iconProblems.Count == 0,
                    string.Join("；", iconProblems));
                Check("七个导航图标在各自行内的左边缘与垂直居中对齐",
                    iconX.Distinct().Count() == 1 && iconY.Distinct().Count() == 1,
                    $"行内 X={string.Join("/", iconX)}；行内 Y={string.Join("/", iconY)}");
                Check("七个导航图标各不相同（没有复制粘贴时漏改）",
                    iconFigures.Where(figure => figure is not null).Distinct(StringComparer.Ordinal).Count() == navItems.Length,
                    $"{iconFigures.Where(figure => figure is not null).Distinct(StringComparer.Ordinal).Count()} 种");

                var helpButton = window.FindName("HelpButton") as Button;
                var drawer = window.FindName("HelpDrawer") as HelpDrawer;
                Check("window.FindName(\"HelpButton\") 取到问号按钮", helpButton is not null);
                Check("window.FindName(\"HelpDrawer\") 取到使用说明抽屉", drawer is not null);
                if (helpButton is null || drawer is null)
                {
                    throw new InvalidOperationException("HelpButton / HelpDrawer not found");
                }

                NavigateTo(window, "Monitor");
                var headerStatus = (TextBlock)window.FindName("HeaderStatusText");
                var statusDetail = (TextBlock)window.FindName("TopStatusDetailText");
                bool startupSettled = WaitUntil(
                    () => statusDetail.Text != "正在扫描蓝牙串口设备...",
                    TimeSpan.FromSeconds(15));
                Check("监控页停在未连接状态（monitor-unconnected.png 的前提）",
                    startupSettled && headerStatus.Text == "未连接" && ClientState(window) == ConnectionState.Disconnected,
                    $"HeaderStatusText={headerStatus.Text}；{statusDetail.Text}");
                RenderTargetBitmap monitorShot = SaveShot(window, Path.Combine(OutDir, "monitor-unconnected.png"));

                // v3.3.11：没自动连的原因要留在日志里（日志列表是格式化好的字符串）。本窗口用 skipAutoConnect 创建，
                // 走的是“跳过自动连接”这条分支
                var startupLogs = (window.FindName("PageLogListBox") as ListBox)?.Items.OfType<string>().ToList() ?? [];
                Check("跳过自动连接时日志写明原因",
                    startupLogs.Any(line => line.Contains("跳过自动连接", StringComparison.Ordinal)),
                    startupLogs.Count == 0 ? "日志页没有条目" : startupLogs[^1]);

                // 问号按钮：可见、提示文字正确、图标真的画出来了
                Color titleBarBackground = Sample(
                    monitorShot,
                    helpButton.TranslatePoint(new Point(helpButton.ActualWidth / 2, -4), window));
                int iconPixels = CountDistinctPixels(
                    monitorShot,
                    new Rect(
                        helpButton.TranslatePoint(new Point(0, 0), window),
                        new Size(helpButton.ActualWidth, helpButton.ActualHeight)),
                    titleBarBackground);
                Check("问号按钮在标题栏里可见，ToolTip = 使用说明 (F1)，图标有笔画",
                    helpButton.IsVisible && iconPixels > 10 &&
                    string.Equals(helpButton.ToolTip as string, "使用说明 (F1)", StringComparison.Ordinal),
                    $"尺寸 {helpButton.ActualWidth:0.#}×{helpButton.ActualHeight:0.#}，图标像素 {iconPixels} 个，ToolTip={helpButton.ToolTip}");

                // 入口 1：点问号按钮
                helpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check("点问号按钮 → 抽屉打开（IsOpen = true、可见）",
                    drawer.IsOpen && drawer.Visibility == Visibility.Visible);
                Check("滑入动画结束后抽屉到位（Slide.X = 0、遮罩不透明）", WaitForSlideIn(drawer), SlideState(drawer));
                double? clickTop = SectionTop(drawer, "监控页");
                Check("点问号按钮打开后定位到当前页面（监控页）的章节",
                    clickTop is >= 0 and <= 60,
                    clickTop is null ? "正文里找不到“监控页”这个二级标题" : $"标题距视口顶 {clickTop:0.#}（约定 12）");

                var errorText = (TextBlock)drawer.FindName("ErrorText");
                var viewer = (FrameworkElement)drawer.FindName("Viewer");
                Check("内嵌指南渲染成功（抽屉里没有显示错误提示）",
                    errorText.Visibility == Visibility.Collapsed && viewer.Visibility == Visibility.Visible,
                    errorText.Visibility == Visibility.Collapsed ? null : errorText.Text);

                string guideText = GuideChecks.ReadText(HelpDrawer.GuideSourceUri, out _) ?? string.Empty;
                List<string> expectedHeadings = GuideChecks.SecondLevelHeadings(guideText);
                List<string> renderedHeadings = RenderedHeadings(drawer);
                Check("正文里的二级标题与指南一一对应（顺序、中文原文）",
                    renderedHeadings.SequenceEqual(expectedHeadings, StringComparer.Ordinal),
                    $"指南 {expectedHeadings.Count} 个 / 正文 {renderedHeadings.Count} 个：{string.Join("、", renderedHeadings)}");
                var tocPanel = (WrapPanel)drawer.FindName("TocPanel");
                List<string> tocHeadings = tocPanel.Children.OfType<Button>()
                    .Select(item => item.Content as string ?? string.Empty)
                    .ToList();
                Check("目录项 = 指南的全部二级标题（顺序一致）",
                    tocHeadings.SequenceEqual(expectedHeadings, StringComparer.Ordinal),
                    $"目录 {tocHeadings.Count} 项：{string.Join("、", tocHeadings)}");
                string[] unreachable = expectedHeadings.Where(heading => !drawer.ScrollToHeading(heading)).ToArray();
                Check("每个章节都能在抽屉里定位（ScrollToHeading 全部返回 true）",
                    unreachable.Length == 0,
                    unreachable.Length == 0 ? $"{expectedHeadings.Count} 个" : $"定位不到：{string.Join("、", unreachable)}");

                // 正文链接的分支：http(s) 交给外部打开器（自测里换成只记录，不启动浏览器），
                // 其它协议（例如 javascript:) 一律不打开，只在抽屉底部的状态行提示
                var statusText = (TextBlock)drawer.FindName("StatusText");
                Action<string> originalOpener = drawer.ExternalLinkOpener;
                string? openedUrl = null;
                drawer.ExternalLinkOpener = url => openedUrl = url;
                drawer.HandleLink("https://www.bilibili.com/video/BV1Lr421M7u2");
                Check("http(s) 链接交给外部打开器，不在程序内导航",
                    openedUrl == "https://www.bilibili.com/video/BV1Lr421M7u2" && statusText.Visibility == Visibility.Collapsed,
                    $"openedUrl={openedUrl}；StatusText={statusText.Visibility}");
                openedUrl = null;
                drawer.HandleLink("javascript:alert(1)");
                Check("非 http(s) 链接不交给外部打开器，只在状态行提示",
                    openedUrl is null && statusText.Visibility == Visibility.Visible,
                    $"openedUrl={openedUrl}；{statusText.Text}");
                drawer.HandleLink("#不存在的章节");
                Check("站内锚点找不到时只在状态行提示，不抛异常",
                    openedUrl is null && statusText.Text.Contains("没有找到", StringComparison.Ordinal),
                    statusText.Text);
                drawer.ExternalLinkOpener = originalOpener;
                statusText.Text = string.Empty;
                statusText.Visibility = Visibility.Collapsed;

                // 入口 2：F1 开关（PreviewKeyDown 路由到主窗口）
                KeyEventArgs f1 = Press(window, Key.F1);
                Check("F1：抽屉打开时按下 → 关闭，并标记 Handled", !drawer.IsOpen && f1.Handled, SlideState(drawer));
                Check("滑出动画结束后抽屉收起（Visibility = Collapsed）", WaitForSlideOut(drawer), SlideState(drawer));

                f1 = Press(window, Key.F1);
                Check("F1：抽屉关闭时按下 → 打开，并标记 Handled", drawer.IsOpen && f1.Handled, SlideState(drawer));
                WaitForSlideIn(drawer);
                double? f1Top = SectionTop(drawer, "监控页");
                Check("F1 打开后同样定位到监控页的章节", f1Top is >= 0 and <= 60, $"标题距视口顶 {f1Top:0.#}（约定 12）");

                // 焦点在输入框里时 F1 一样可用：监控页“高级调控”里的频率输入框默认收在折叠面板里（不在可视树上），
                // 先展开，再从它发起同一条预览按键路由：窗口拦下按键、输入框自己的 PreviewKeyDown 不该被触发
                Expander advanced = FindLogical<Expander>(window, expander => Equals(expander.Header, "高级调控"))
                    ?? throw new InvalidOperationException("Expander“高级调控” not found");
                advanced.IsExpanded = true;
                window.UpdateLayout();
                DoEvents();
                var frequencyBox = (TextBox)window.FindName("FrequencyTextBox");
                string boxTextBefore = frequencyBox.Text;
                KeyEventArgs fromBox = Press(frequencyBox, Key.F1);
                Check("输入框上按 F1：抽屉关闭、输入框内容不变",
                    !drawer.IsOpen && fromBox.Handled && frequencyBox.Text == boxTextBefore,
                    $"FrequencyTextBox={frequencyBox.Text}");
                // 焦点归还（v3.3.10）：在输入框里按 F1 打开、Esc 关闭后，焦点要回到那个输入框。
                // 留给标题栏按钮的话，"查一下说明再接着填"的键入会被静默丢弃，按空格还会重新打开抽屉
                frequencyBox.Focus();
                DoEvents();
                Check("测试前提：FrequencyTextBox 能获得键盘焦点",
                    ReferenceEquals(Keyboard.FocusedElement, frequencyBox),
                    Keyboard.FocusedElement is FrameworkElement focusedBefore ? focusedBefore.GetType().Name : "null");
                Press(window, Key.F1);
                WaitForSlideIn(drawer);
                Press(window, Key.Escape);
                WaitForSlideOut(drawer);
                DoEvents();
                Check("关闭抽屉后焦点回到打开前的输入框，而不是标题栏按钮",
                    ReferenceEquals(Keyboard.FocusedElement, frequencyBox),
                    Keyboard.FocusedElement is FrameworkElement focusedAfter ? focusedAfter.GetType().Name : "null");

                // 遮罩的关闭规则（v3.3.10）：只有"按在遮罩上、也在遮罩上松开"才算点外面。
                // 从面板拖到遮罩松开不该关；双击问号时第二次松开落在遮罩上也不该关（刚滑入的 220 毫秒内忽略）
                var shade = (Border)drawer.FindName("Shade");
                drawer.Open("监控页");
                shade.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseDownEvent
                });
                shade.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent
                });
                Check("刚滑入时落在遮罩上的松开不算点外面（双击问号不会把抽屉关掉）", drawer.IsOpen, SlideState(drawer));
                WaitForSlideIn(drawer);
                Thread.Sleep(260);
                shade.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent
                });
                Check("遮罩上只有松开、没有按下时不关闭抽屉", drawer.IsOpen, SlideState(drawer));
                shade.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseDownEvent
                });
                shade.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent
                });
                Check("在遮罩上按下又在遮罩上松开 → 关闭抽屉", !drawer.IsOpen, SlideState(drawer));
                WaitForSlideOut(drawer);

                advanced.IsExpanded = false;
                window.UpdateLayout();
                DoEvents();
                WaitForSlideOut(drawer);

                f1 = Press(window, Key.F1);
                WaitForSlideIn(drawer);
                KeyEventArgs esc = Press(window, Key.Escape);
                Check("Esc：关闭抽屉并标记 Handled", !drawer.IsOpen && esc.Handled, SlideState(drawer));
                WaitForSlideOut(drawer);

                // 截图：F1 打开（定位到监控页），深色、浅色主题各一张整窗截图。
                // “遮罩压暗”用主界面左侧抽屉盖不到的一块区域（见 MeanBrightness）的平均亮度，和同一主题下
                // 没有抽屉的画面比：遮罩是 40% 黑，应降到约 60%。面板取样点取面板左上角的空白处。
                Press(window, Key.F1);
                WaitForSlideIn(drawer);
                double? shotTop = SectionTop(drawer, "监控页");
                Check("截图用的抽屉已打开并定位到监控页的章节", drawer.IsOpen && shotTop is >= 0 and <= 60, $"标题距视口顶 {shotTop:0.#}");
                Uri originalTheme = app.Resources.MergedDictionaries[0].Source;
                var panel = (Border)drawer.FindName("Panel");
                Point panelPoint = panel.TranslatePoint(new Point(6, 24), window);
                object? documentBefore = ViewerDocument(drawer);
                double darkPlainMean = MeanBrightness(monitorShot);

                RenderTargetBitmap darkShot = SaveShot(window, Path.Combine(OutDir, "help-drawer-dark.png"));
                int darkPanel = Brightness(Sample(darkShot, panelPoint));
                double darkRatio = MeanBrightness(darkShot) / darkPlainMean;
                Check("help-drawer-dark.png：面板为深色，主界面被遮罩压暗到约 60%",
                    darkPanel < 100 && darkRatio is > 0.5 and < 0.72,
                    $"面板像素亮度 {darkPanel}，主界面平均亮度 {darkPlainMean:0.0} → {MeanBrightness(darkShot):0.0}（{darkRatio:0.00}）");

                // 浅色：先关掉抽屉、换主题，取一张没有遮罩的参照（不保存），再 F1 打开截图。
                // 不点主题切换按钮（它会 SettingsStore.Save 改写用户的 config.json），见 ApplyTheme。
                Press(window, Key.Escape);
                WaitForSlideOut(drawer);
                ApplyTheme(window, new Uri(LightThemeUri), dark: false);
                RenderTargetBitmap lightPlain = Capture(window);
                double lightPlainMean = MeanBrightness(lightPlain);
                Press(window, Key.F1);
                WaitForSlideIn(drawer);
                RenderTargetBitmap lightShot = SaveShot(window, Path.Combine(OutDir, "help-drawer-light.png"));
                int lightPanel = Brightness(Sample(lightShot, panelPoint));
                double lightRatio = MeanBrightness(lightShot) / lightPlainMean;
                bool sameDocument = ReferenceEquals(documentBefore, ViewerDocument(drawer));
                double? lightTop = SectionTop(drawer, "监控页");
                Check("换到浅色主题：主界面跟着变浅，抽屉没有重建文档、仍定位在监控页",
                    lightPlainMean > darkPlainMean * 2 && sameDocument && lightTop is >= 0 and <= 60,
                    $"主界面平均亮度 {darkPlainMean:0.0} → {lightPlainMean:0.0}，文档{(sameDocument ? "未重建" : "被重建")}，标题距视口顶 {lightTop:0.#}");
                Check("help-drawer-light.png：面板为浅色，主界面被遮罩压暗到约 60%",
                    lightPanel > 230 && lightRatio is > 0.5 and < 0.72,
                    $"面板像素亮度 {lightPanel}，主界面平均亮度 {lightPlainMean:0.0} → {MeanBrightness(lightShot):0.0}（{lightRatio:0.00}）");

                Press(window, Key.Escape);
                Check("Esc 收起截图用的抽屉", WaitForSlideOut(drawer), SlideState(drawer));
                ApplyTheme(window, originalTheme, dark: true);

                // v3.3.11：设置页「启动时自动连接散热器」开关跟着配置走。只读检查，不去切换它：
                // OptionToggle_Changed 会 SettingsStore.Save，改写用户的 config.json
                NavigateTo(window, "Settings");
                window.UpdateLayout();
                DoEvents();
                var autoConnectBox = window.FindName("AutoConnectCheckBox") as CheckBox;
                Check("设置页有「启动时自动连接散热器」开关", autoConnectBox is not null);
                Check("「启动时自动连接散热器」开关状态与配置 AutoConnectOnStart 一致",
                    autoConnectBox?.IsChecked == settings.AutoConnectOnStart,
                    $"IsChecked={autoConnectBox?.IsChecked?.ToString() ?? "null"}；AutoConnectOnStart={settings.AutoConnectOnStart}");

                NavigateTo(window, "Curve");
                window.UpdateLayout();
                DoEvents();

                // 4) 行首活动条：IsActiveBase / IsScheduleTarget → DataTrigger 显示 3px 竖条
                window.CurveSlots[0].IsActiveBase = true;
                window.CurveSlots[1].IsScheduleTarget = true;
                window.UpdateLayout();
                DoEvents();

                var activeBar = FindByName(Container(0), "SlotActiveBar");
                var scheduleBar = FindByName(Container(1), "SlotScheduleBar");
                bool activeVisible = activeBar?.Visibility == Visibility.Visible;
                bool scheduleVisible = scheduleBar?.Visibility == Visibility.Visible;
                Report($"{(activeVisible ? "PASS" : "FAIL")}  当前基础行显示绿色活动条（SlotActiveBar.Visibility={activeBar?.Visibility.ToString() ?? "null"}）", activeVisible);
                Report($"{(scheduleVisible ? "PASS" : "FAIL")}  时间表接管目标行显示浅绿活动条（SlotScheduleBar.Visibility={scheduleBar?.Visibility.ToString() ?? "null"}）", scheduleVisible);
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
                Report($"{(noDuplicate ? "PASS" : "FAIL")}  新建挡位默认名不与 GEAR 前缀重复（name={newGearName ?? "null"}）", noDuplicate);

                Console.WriteLine($"INFO  截图目录: {OutDir}");
                if (failures == 0)
                {
                    Console.WriteLine("GUI OK");
                }

                Console.WriteLine();
                Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
                rc = failures == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GUI FAIL: {ex}");
                Console.WriteLine();
                Console.WriteLine($"{failures + 1} FAILED");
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

    /// <summary>按逻辑树深搜第一个满足条件的元素（折叠面板里的内容不在可视树上，只能这样找）。</summary>
    private static T? FindLogical<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is T match && predicate(match))
            {
                return match;
            }

            if (child is DependencyObject childObject && FindLogical(childObject, predicate) is T found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>整窗离屏渲染（窗口的标题栏是自绘的，也在画面里）。</summary>
    private static RenderTargetBitmap Capture(Window window)
    {
        int width = (int)Math.Ceiling(window.ActualWidth > 1 ? window.ActualWidth : window.Width);
        int height = (int)Math.Ceiling(window.ActualHeight > 1 ? window.ActualHeight : window.Height);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        return bitmap;
    }

    /// <summary>整窗渲染并保存成 PNG，同时返回位图供像素取样。</summary>
    private static RenderTargetBitmap SaveShot(Window window, string path)
    {
        RenderTargetBitmap bitmap = Capture(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"INFO  saved {path} ({bitmap.PixelWidth}x{bitmap.PixelHeight})");
        return bitmap;
    }

    /// <summary>
    /// 主界面左侧一块区域的平均亮度（0–255）：x 240 到窗口右边往左 600、y 90 到底部往上 20，
    /// 是监控页正文，抽屉（588 宽）和投影都盖不到。抽屉的遮罩是 40% 黑，
    /// 打开后这里应降到同一主题下没有抽屉时的约 60%。
    /// </summary>
    private static double MeanBrightness(RenderTargetBitmap bitmap)
    {
        const int left = 240, top = 90, rightMargin = 600, bottomMargin = 20;
        int x = left;
        int y = top;
        int width = bitmap.PixelWidth - rightMargin - left;
        int height = bitmap.PixelHeight - bottomMargin - top;
        if (width <= 0 || height <= 0)
        {
            return double.NaN;
        }

        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(new Int32Rect(x, y, width, height), pixels, width * 4, 0);
        double sum = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            sum += (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3.0;
        }

        return sum / (width * height);
    }

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    /// <summary>
    /// 让本进程里的曲线库落盘变成空操作。CurveLibraryStore._writeBlocked 本来是“加载失败后拒写”的开关，
    /// 置上后 Save / SaveLight 一律返回 false、不碰 profiles.json（第 5 步新增的挡位只留在内存里）。
    /// 必须放在 new MainWindow 之后：构造函数里的 CurveLibraryStore.Load() 会把它复位。
    /// </summary>
    private static void BlockLibraryWrites()
    {
        FieldInfo blocked = typeof(CurveLibraryStore).GetField("_writeBlocked", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException(
                "CurveLibraryStore._writeBlocked not found（拦不住自测改写 profiles.json，停止 GUI 自测）");
        blocked.SetValue(null, true);
    }

    private static MethodInfo PrivateMethod(CoolerMonitor.MainWindow window, string name) =>
        window.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"{name} not found");

    private static void NavigateTo(CoolerMonitor.MainWindow window, string page) =>
        PrivateMethod(window, "NavigateTo").Invoke(window, [page]);

    private static ConnectionState? ClientState(CoolerMonitor.MainWindow window) =>
        (window.GetType()
             .GetField("_serialClient", BindingFlags.NonPublic | BindingFlags.Instance)
             ?.GetValue(window) as CoolerSerialClient)?.State;

    /// <summary>向某个元素投递一条预览按键（PreviewKeyDown），返回事件参数以便核对 Handled。</summary>
    private static KeyEventArgs Press(UIElement target, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(args);
        return args;
    }

    /// <summary>
    /// 换主题但不点切换按钮（ThemeToggleButton_Click 会 SettingsStore.Save 改写用户的 config.json）。
    /// 做与按钮处理器相同的几步：替换 MergedDictionaries[0]、按深浅刷新标题栏的太阳 / 月亮、重套模式行配色。
    /// 图标直接按参数设置，不去改 _settings.IsDarkTheme。
    /// </summary>
    private static void ApplyTheme(CoolerMonitor.MainWindow window, Uri themeSource, bool dark)
    {
        Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = themeSource };
        if (window.FindName("ThemeSunIcon") is FrameworkElement sun &&
            window.FindName("ThemeMoonIcon") is FrameworkElement moon)
        {
            sun.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
            moon.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        }

        PrivateMethod(window, "ApplyModeRowPalette").Invoke(window, null);
        window.UpdateLayout();
        DoEvents();
        WaitFor(TimeSpan.FromMilliseconds(150));
    }

    /// <summary>等滑入动画（约 200 毫秒）结束：面板平移归零、遮罩完全不透明。</summary>
    private static bool WaitForSlideIn(HelpDrawer drawer) =>
        WaitUntil(
            () => drawer.FindName("Slide") is TranslateTransform slide && Math.Abs(slide.X) < 0.5 &&
                  drawer.FindName("Shade") is Border shade && shade.Opacity > 0.999,
            TimeSpan.FromSeconds(3));

    /// <summary>等滑出动画结束：HelpDrawer 在淡出完成后把自己收成 Collapsed。</summary>
    private static bool WaitForSlideOut(HelpDrawer drawer) =>
        WaitUntil(() => !drawer.IsOpen && drawer.Visibility == Visibility.Collapsed, TimeSpan.FromSeconds(3));

    private static string SlideState(HelpDrawer drawer) =>
        $"IsOpen={drawer.IsOpen}，Visibility={drawer.Visibility}，" +
        $"Slide.X={(drawer.FindName("Slide") as TranslateTransform)?.X:0.#}，" +
        $"Shade.Opacity={(drawer.FindName("Shade") as Border)?.Opacity:0.##}";

    /// <summary>跑消息循环直到条件成立或超时；动画、异步续体、定时器在这段时间里照常执行。</summary>
    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            DoEvents();
            WaitFor(TimeSpan.FromMilliseconds(30));
        }

        DoEvents();
        return condition();
    }

    private static void WaitFor(TimeSpan delay)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static FlowDocument? ViewerDocument(HelpDrawer drawer)
    {
        if (drawer.FindName("Viewer") is not FrameworkElement viewer ||
            viewer.GetType().GetProperty("Document", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                is not PropertyInfo property)
        {
            return null;
        }

        return property.GetValue(viewer) as FlowDocument;
    }

    /// <summary>正文里 MdXaml 标成 Heading2 的段落（目录与章节定位认的就是它们）。</summary>
    private static IEnumerable<Paragraph> HeadingParagraphs(HelpDrawer drawer) =>
        ViewerDocument(drawer)?.Blocks.OfType<Paragraph>()
            .Where(paragraph => (paragraph.Tag as string) == "Heading2")
        ?? [];

    private static string ParagraphText(Paragraph paragraph) =>
        new TextRange(paragraph.ElementStart, paragraph.ElementEnd).Text.Trim();

    private static List<string> RenderedHeadings(HelpDrawer drawer) =>
        HeadingParagraphs(drawer).Select(ParagraphText).ToList();

    /// <summary>某个二级标题离正文视口顶部的距离（DIP），抽屉定位后约定是 12；找不到标题时返回 null。</summary>
    private static double? SectionTop(HelpDrawer drawer, string heading)
    {
        Paragraph? paragraph = HeadingParagraphs(drawer)
            .FirstOrDefault(item => string.Equals(ParagraphText(item), heading, StringComparison.Ordinal));
        if (paragraph is null)
        {
            return null;
        }

        Rect rect = paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        return rect.IsEmpty ? null : rect.Top;
    }

    private static Color Sample(RenderTargetBitmap bitmap, Point point)
    {
        int x = Math.Clamp((int)Math.Round(point.X), 0, bitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Round(point.Y), 0, bitmap.PixelHeight - 1);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]); // Pbgra32 的字节序是 B G R A
    }

    /// <summary>矩形范围内与背景色明显不同的像素数（图标有没有真的画出来）。</summary>
    private static int CountDistinctPixels(RenderTargetBitmap bitmap, Rect bounds, Color background)
    {
        int x = (int)Math.Ceiling(bounds.Left) + 2;
        int y = (int)Math.Ceiling(bounds.Top) + 2;
        int width = (int)Math.Floor(bounds.Right) - x - 2;
        int height = (int)Math.Floor(bounds.Bottom) - y - 2;
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(new Int32Rect(x, y, width, height), pixels, width * 4, 0);
        int count = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (Math.Abs(pixels[i + 2] - background.R) > 40 ||
                Math.Abs(pixels[i + 1] - background.G) > 40 ||
                Math.Abs(pixels[i] - background.B) > 40)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>R / G / B 里最大的那个通道（0–255）：够用来分面板的“浅 / 深”。</summary>
    private static int Brightness(Color color) => Math.Max(color.R, Math.Max(color.G, color.B));
}

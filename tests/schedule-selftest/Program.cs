using System.Globalization;
using CoolerMonitor.Models;
using CoolerMonitor.Services;

// schedule-selftest：
// 直接引用 CoolerMonitor 的 Release 构建，验证“当前生效时段”的候选集合语义。
// EvaluateScheduleAsync 用同一个 SchedulePlan.GetActive 判断当前时段：
//   - 生效条目改成不覆盖当前 → 候选消失 → 走 active == null 的退出分支（yieldPeriod:false，不记让出）
//   - 未生效条目改成覆盖当前 → 下一次评估立即命中 → 进入接管
//   - 停用的条目不参与候选
// 界面/真机行为（实际下发、让出键、总开关、暂停）仍需人工回归。

int failures = 0;

void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail is null ? "" : "  → " + detail)}");
    if (!ok)
    {
        failures++;
    }
}

static ScheduleEntry Entry(string start, string end)
{
    var entry = new ScheduleEntry { StartText = start, EndText = end, Target = "S1" };
    entry.Mon = entry.Tue = entry.Wed = entry.Thu = entry.Fri = entry.Sat = entry.Sun = true;
    return entry;
}

static string Hm(DateTime time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

var now = DateTime.Now;
Func<IReadOnlyList<ScheduleEntry>, bool, SchedulePlanResult> plan = SchedulePlan.Build;

// 基准：一条覆盖当前（00:00–23:59）的时段
var entry = Entry("00:00", "23:59");
Check("#4 覆盖当前的时段 → GetRawActive 命中", plan([entry], true).GetRawActive(now) is not null);

// #4：未生效（时间不覆盖当前）→ 为空
var futureStart = now.AddHours(2);
var futureEnd = now.AddHours(3);
entry = Entry(Hm(futureStart), Hm(futureEnd));
Check("#4 未生效的时段（时间不覆盖当前）→ GetRawActive 为空", plan([entry], true).GetRawActive(now) is null);

// #4：改成覆盖当前后，下一次评估立即命中（编辑入口 ScheduleField_Changed / ScheduleTimeBox_LostFocus 会立即 EvaluateScheduleAsync）
entry.StartText = "00:00";
entry.EndText = "23:59";
var reopened = plan([entry], true).GetRawActive(now);
Check("#4 未生效改成覆盖当前 → GetRawActive 立即命中", reopened is not null,
    reopened is null ? null : reopened.Entry.WindowText);

// #3：生效条目改成不覆盖当前 → 候选消失；EvaluateScheduleAsync 走 active == null 的退出分支，yieldPeriod:false
entry.StartText = Hm(futureStart);
entry.EndText = Hm(futureEnd);
Check("#3 生效条目改成不覆盖当前 → 候选消失（退出时 yieldPeriod:false）",
    plan([entry], true).GetRawActive(now) is null);

// 停用条目同样不会成为候选（被取消启用时 EvaluateScheduleAsync 退出并记让出，由调用方处理）
entry.StartText = "00:00";
entry.EndText = "23:59";
entry.Enabled = false;
Check("停用条目不参与候选", plan([entry], true).GetRawActive(now) is null);

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

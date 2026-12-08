# CoolerMonitor PC

Windows WPF / .NET 9 散热器控制端：AIDA64 温度采集、蓝牙 SPP、5 点曲线、动态槽位、挡位、SmartControl、时间表、噪音校准。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
..\README.md
```

当前版本：`v3.3.0`（协议 v4），Git 分支 `main`（`v3.3.0` 提交与标签在发布阶段创建）。

电脑端 v3.3.0 需要搭配固件 v3.3.0（协议 v4）才能使用 OLED 开关、设备按键请求和设备端时间表时钟；连接只回 `#HELLO 3` 的旧固件仍可工作，但会降级（OLED 开关置灰、无设备请求与设备端时钟），协议低于 v3 或高于 v4 的设备会被拒绝。

## v3.3.0 变更

- 版本升到 3.3.0，协议升到 v4：握手 `#HELLO 4`（同时接受 `#HELLO 3` 按旧固件降级）；二进制帧格式与 `FRAME_VER=1` 不变。
- `#STATE` 原有字段与顺序不变，末尾追加 `oled=0/1`、`smaster=0/1`、`sstate=off|idle|active|yielded`；设备按键请求窗口（2 秒，每 250 ms 重发）内再追加 `kact=<动作> kseq=<序号>`，电脑按 `kseq` 去重。
- 新增电脑→设备命令 `#OLED 0/1`（设置 OLED 开关；非法参数设备回 `#ERR oled`，校准中忽略 `#OLED 0`）和 `#SSTATE <off|idle|active|yielded> [0|1]`（下发时间表时钟状态与总开关）。`#STATE` 里的 `smaster/sstate` 只是设备对最近一次 `#SSTATE` 的回显，权威值在电脑侧，握手后需要重新下发。
- OLED 时钟四态：`off` 不画、`idle` 轮廓、`active` 实心、`yielded` 轮廓+暂停条；离线/校准不画，手动预览期间保留。
- 频率：默认 25 kHz（原 15 kHz），界面范围 21–28 kHz；电脑值保存在 `config.json`，连接对账时按电脑值写回（旧固件 NVS 里的 15 kHz 会被覆盖）；固件收到 `#FREQ` 立即写 NVS，保证断电记忆。
- 按键映射（固件 v3.3.0）：GPIO16 风速−、GPIO15 风速+、GPIO14 时间表键、GPIO13 智能键、GPIO12 模式键；频率键已删除，频率只由电脑 `#FREQ` 修改。
- 手动预览（固件）：风速短按第一下只进入 5 秒预览，不改基础、不改 PWM 输出；预览中 +/− 只改暂存值，5 秒无修改回退原模式，有修改则提交为手动基础；风速长按（除校准、SCHED 外）立即 0/100 并关闭智能（`kact=smart_off` 请求电脑持久化 `Smart.Enabled=false`）。
- 设备请求：`smart` / `smart_off` / `ssmart` / `ssmartsave` / `sched` / `schedmaster` / `mode` / `manual`；请求类按键只发请求、不先改电脑侧状态，由电脑处理后回下发 `#SMART` / `#SCHED` / `#SSTATE`（`mode` / `manual` 是设备已执行的改动通知，电脑按上报的 `mode` / `man` 对账）。
- OLED 开关与校准：电脑开关持久化到 `config.json`，未连接/校准强制点亮，校准结束后按电脑持久化状态重新下发；设备模式键长按关屏会同步回电脑并保存；协议 v3 旧固件的开关置灰并提示。
- `profiles.json` 升到 v4：迁移前备份原文件（v3→v4 为 `profiles.v3.bak.json`）；旧全局/时段学习偏移清零（`BaseOverrides` / `LearningStates` 从空开始）；旧时间表智能开关全部重置为“继承”（Inherit）；挡位补稳定 `Id`（`legacy-gear-N`）。
- 基础覆盖与学习状态按槽位、挡位稳定 `Id` 和手动（`manual`）分别记录，换基础不改智能总开关。

## v3.2.0 变更

- 版本升到 3.2.0（协议 v3 不变）；时间表总开关、优先级/覆盖/点/最终执行计划、三页拖动动效与两步删除。
- 时间表摘要“启用 N 条”= 有效 + 部分 + 完全被覆盖 + 未生效，四项之和等于 N；停用条目单独计数。
- 让出键持久化到 `config.json`，优先按当前接管窗口 `_scheduleOccurrence` 记录，跨时段边界不会记错窗口。
- 20 秒边界设备按键：固件在 SCHED 下第一下风速键会把 `man` 改写为当前输出，`HandleDeviceSideChanges` 用 `baseChanged` 识别为设备让出，不误判成离线清理。

## v3.1.0 变更

- 控制拆成“基础”（槽位、挡位、手动）与“附加”（智能调节、时间表接管、噪音校准）：换基础不改智能开关；模式行为 `槽位 │ 挡位 │ MANUAL ‖ AUTO SCHED`，常规蓝色，时间表接管时橘色并锁定目标，点基础段提示“当前被时间表接管”；点 AUTO 开关智能，点 SCHED 进入/退出时间表接管。
- 时间表到点自动接管；接管中点 AUTO 切换的是该时段自己的智能开关；点 SCHED 结束后本时段不再接管；断开重连后按电脑的开关和时间表重新下发（连接对账）。
- 协议 v3：握手 `#HELLO 3`，`#STATE` 增加 `man`/`gear`/`smart`/`sched`/`ssmart`/`cal`/`src` 字段；连接低于 v3 的旧固件提示“固件过旧”，不发任何命令。
- 监控页：预设风速条有流动渐变（其它滑块是静态填充）；智能风速行三条彩色缠绕线（相位不同）；预设和实际各显示百分比和换算转速（转速按占空比换算）；右上角 FAN 读数显示实际输出。
- 通知：操作有浮窗提示（内容区顶部居中，可堆叠）；右上角铃铛和通知列表。
- 窗口：最大化与还原（按钮、双击标题栏），最大化不盖任务栏；标题栏按钮顺序是 铃铛、主题、最小化、最大化/还原、关闭。
- 挡位可拖动排序（拖动中按 Esc 取消），提交后模式行和曲线行立即刷新。
- 电脑超过 20 秒没有联系设备、设备自己结束智能之后，电脑在连续两帧 `smart=0` 时补发一次 `#SMART 1`（不改智能开关），日志写“设备端已结束智能（电脑离线），已重新开启智能调节”。

## 快速构建

```bash
dotnet build CoolerMonitor.csproj -c Release
```

自包含单文件发布：

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish-standalone
```

## 先看这些文件

1. `Transport/CoolerSerialClient.cs`：连接、Phase 1 帧、CRC、ACK/NAK、握手。
2. `MainWindow.xaml.cs`：界面编排、Smart、时间表、槽位同步。
3. `Models/FanCurve.cs`、`Models/FanSpec.cs`：曲线/槽位/挡位、v4 基础覆盖与学习状态、RPM 换算。
4. `Services/CurveLibraryStore.cs`：`profiles.json` v1/v2/v3→v4 迁移。
5. `Services/ScheduleService.cs`、`Models/Schedule.cs`、`Models/ScheduleTarget.cs`：时间表条目与接管目标（槽位/挡位）。
6. `Services/SmartControlService.cs`、`Models/SmartControl.cs`：智能调节与开关；恢复联系后连续两帧 `smart=0` 补发 `#SMART 1` 的对账。
7. `Controls/ToastLayer.cs`、`Controls/NotificationBell.cs`、`Controls/NotificationFlyout.cs`、`Controls/NoticeCard.cs`、`Services/NotificationCenter.cs`：操作浮窗提示、右上角铃铛与通知列表。
8. `Controls/SmartSpeedBar.cs`、`Controls/FlowingGradientFill.cs`：智能风速缠绕线与预设风速条流动渐变。
9. `Services/WindowFlasher.cs`：任务栏图标闪动提醒。

运行配置在 `%AppData%\CoolerMonitor`；不要把该目录和构建产物提交进 Git。

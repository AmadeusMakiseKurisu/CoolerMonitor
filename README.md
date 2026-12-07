# CoolerMonitor PC

Windows WPF / .NET 9 散热器控制端：AIDA64 温度采集、蓝牙 SPP、5 点曲线、动态槽位、挡位、SmartControl、时间表、噪音校准。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
..\README.md
```

当前版本：`v3.2.0`，Git 分支 `main`（`v3.2.0` 提交与标签在发布阶段创建）。

## v3.2.0 变更

- 版本升到 3.2.0（协议 v3 不变）；时间表总开关、优先级/覆盖/点/最终执行计划、三页拖动动效与两步删除。
- 时间表摘要“启用 N 条”= 有效 + 部分 + 完全被覆盖 + 未生效，四项之和等于 N；停用条目单独计数。
- 让出键持久化到 `config.json`，优先按当前接管窗口 `_scheduleOccurrence` 记录，跨时段边界不会记错窗口。
- 20 秒边界设备按键：固件在 SCHED 下第一下风速键会把 `man` 改写为当前输出，`HandleDeviceSideChanges` 用 `baseChanged` 识别为设备让出，不误判成离线清理。
- 电脑端 v3.2.0 需要搭配固件 v3.2.0（协议 v3）。

## v3.1.0 变更

- 控制拆成“基础”（槽位、挡位、手动）与“附加”（智能调节、时间表接管、噪音校准）：换基础不改智能开关；模式行为 `槽位 │ 挡位 │ MANUAL ‖ AUTO SCHED`，常规蓝色，时间表接管时橘色并锁定目标，点基础段提示“当前被时间表接管”；点 AUTO 开关智能，点 SCHED 进入/退出时间表接管。
- 时间表到点自动接管；接管中点 AUTO 切换的是该时段自己的智能开关；点 SCHED 结束后本时段不再接管；断开重连后按电脑的开关和时间表重新下发（连接对账）。
- 协议 v3：握手 `#HELLO 3`，`#STATE` 增加 `man`/`gear`/`smart`/`sched`/`ssmart`/`cal`/`src` 字段；连接旧固件提示“固件过旧”，不发任何命令。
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
3. `Models/FanCurve.cs`、`Models/FanSpec.cs`：曲线/槽位/挡位和 RPM 换算。
4. `Services/CurveLibraryStore.cs`：`profiles.json` v1→v2→v3 迁移。
5. `Services/ScheduleService.cs`、`Models/Schedule.cs`、`Models/ScheduleTarget.cs`：时间表条目与接管目标（槽位/挡位）。
6. `Services/SmartControlService.cs`、`Models/SmartControl.cs`：智能调节与开关；恢复联系后连续两帧 `smart=0` 补发 `#SMART 1` 的对账。
7. `Controls/ToastLayer.cs`、`Controls/NotificationBell.cs`、`Controls/NotificationFlyout.cs`、`Controls/NoticeCard.cs`、`Services/NotificationCenter.cs`：操作浮窗提示、右上角铃铛与通知列表。
8. `Controls/SmartSpeedBar.cs`、`Controls/FlowingGradientFill.cs`：智能风速缠绕线与预设风速条流动渐变。
9. `Services/WindowFlasher.cs`：任务栏图标闪动提醒。

运行配置在 `%AppData%\CoolerMonitor`；不要把该目录和构建产物提交进 Git。

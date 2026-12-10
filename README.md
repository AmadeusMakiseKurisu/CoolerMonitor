# CoolerMonitor PC

Windows WPF / .NET 9 散热器控制端：AIDA64 温度采集、蓝牙 SPP、5 点曲线、动态槽位、挡位、SmartControl、时间表、噪音校准。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
..\README.md
```

当前版本：`v3.3.5`（程序集 `3.3.5.0`，协议 v4），Git 分支 `main`；`v3.3.0`–`v3.3.4` 的提交与注释标签已创建，`v3.3.5` 随本次发布提交并打标签。

电脑端 v3.3.5 需要搭配固件 v3.3.5（协议 v4）才能使用 `#PAUSE` 暂停推送、3 秒蓝牙链路离线防抖、OLED 开关、设备按键请求和设备端时间表时钟；只回 `#HELLO 3` 的旧固件仍可工作但会降级，协议低于 v3 或高于 v4 的设备会被拒绝。

## v3.3.5 变更

- **两条风速条改为“目标值”**：预设条 = 基础目标（在线用设备帧，SLOT 按当前温度曲线、GEAR 取挡位表、
  MANUAL 取手动基础；暂停/断开用电脑记忆 `_computerBase` 与内存里的最后一帧在线基础，离线拖动未对账时
  先看 config 的预设值）；智能条 = 智能目标（在线是本拍 `decision.Duty`，离线/暂停用独立
  `SmartControlEngine` 干跑，只取 Duty、不写学习偏移、不发 `#DUTY`）。温度采样是唯一驱动，离线也在采样。
  基础风速确实未知时（`#MODE M` 且既无保存预设也无设备当前手动值、槽位曲线缺失且无设备帧）不按 0% 算：
  预设条保持最后值，智能条沿用设备当前值或保持最后值。`#MODE M` 有保存预设时按该预设计算（重连对账也按它下发）。
- **“实际”读数口径不变**：`实际 xx%`、右上 FAN 与托盘仍显示设备实际输出；暂停/断开冻结在最后一帧，
  不再随暂停期间仍到达的 `#STATE`/`#RPM` 跳动；握手未出首帧时托盘回到默认图标 + 绿点。
- **离线/暂停纯色**：新增 `FlowingGradientAnimation.IsSuspended`，`!IsSpeedFlowLive` 时两条条画固定相位的
  纯色（`ColorAt(160, 0, HueSpan(duty), dim)`，与降饱和正交）、不画缠绕线、不订阅 `CompositionTarget.Rendering`；
  值变化（拖动/温度）仍即时重绘。设置页“风速条动效”关闭时在线仍是静止渐变，不变成纯色。
- **基础编辑规则与在线一致**：接管中（含断开/暂停保留的接管记忆）锁定基础；预设条只在自由手动时可拖，
  离线拖动只写 config（待重连对账下发）。`EndBaseDutyDragAsync` 只在实时状态下续算在线智能 ramp。
- 版本号 3.3.4 → 3.3.5。

## v3.3.4 变更

- **SCHED 与其它模式编辑走同一套「待应用」**：离线/暂停时点 SCHED 可正常开关——
  进入时本地置接管（模式行点亮）、记 `_pendingScheduleEntry`，不发 `#SCHED`；退出时本地退出并记让出，
  不再尝试发 `#SCHED 0`/`#SMART 1`。恢复推送/重连由 `ReconcileAfterReconnectAsync` 按当前窗口重算。
- **断开连接保留接管记忆**：未连接分支不再 `ClearScheduleTakeoverState()`，改用
  `SuspendScheduleTakeoverState()`（只复位退出回显与下发失败标记、清设备会话的临时 ssmart 覆盖）；
  模式行保留 SCHED 与目标、整体变暗。重连时窗口内自动重新接管、窗口已过自动退出、
  无生效窗口时清掉待接管记录。
- **10 秒评估**：允许在离线/暂停时本地结束已过期窗口（不发命令）；“进入接管”仍要求实时连接，
  避免与设备 20 秒自动清接管形成重入。
- **离线/暂停且只剩接管记忆时基础仍可编辑**：`BlockBaseChangeByTakeover` 只在“实时接管”
  （已连接 + 握手 + 非暂停）时拦截；`CanDragPresetDuty` 的接管锁定同样改看实时接管。校准期仍锁定。
- 版本号 3.3.3 → 3.3.4。

## v3.3.3 变更

- **风速条动效重做**（`Controls/SpeedFlow.cs` 新增绘制内核，`SmartSpeedBar` 与预设滑杆共用）：
  HSL 色相弧 + 镜像折返，起点 195°、S 0.82 / L 0.63，跨度 `25° + 175° × (duty/100)^1.3`；颜色波长 320 px、
  空间周期 640 px、整周期 6 s，渐变覆盖整条并左右各留一个周期（按 `(x − shift)` 采样，按整周期回绕，无跳变）。
  三条缠绕线固定波长 60 px、绕行 6 s/圈、相位差 120°、颜色相位差 1/3 周期，线宽 1.6 px / 透明 0.95 恒定；
  左端 5% 振幅展开、右端 12% 收拢到圆心；按深度拆前后段并**按 run 分别描边**（不再出现跨段直线）。
  滑块填充取当前位置的流动色；智能条 60% 不透明度，预设条 100%；预设滑杆模板改为全宽透明覆盖层，命中仍走 Track/Thumb。
- **离线 / 暂停时的两条风速条**：启动后从未连接 → 两条为 0、预设/RPM 为 `--`；中途断开或暂停 → 冻结最后一帧、
  降饱和（S×0.12、L×0.70）、停动效，直到重连。暂停期间设备仍发 `#STATE`/`#RPM`，界面数值只在实时状态更新，冻结不会被冲掉。
- **模式行**：离线/暂停只变暗（0.55）不锁死，SLOT/GEAR/MANUAL/全局智能都可改；改动记为「待应用」，
  重连或恢复推送后由现有对账下发，不新增协议。
- **托盘图标**：数字改为风扇风速百分比（与主页「实际 xx%」同源），≥80% 红、≥50% 琥珀、其余青；
  三态（未连接无绿点 / 已连接但暂停=默认图标+绿点 / 推送中=百分比+绿点）。设置项 `ShowTempInTray` 键名保留、语义改为「是否画百分比」。
- **时间表文案**：`GetNext` 的 `End` 改为覆盖后的生效段结束（`Start` 仍是真实接管时刻），「下一时段」显示如 `12:00 – 13:00`；
  列表行仍显示条目原始窗口；选取算法、接管/让出语义未改。`GetActive`/`GetCoveringOccurrences` 仍返回原始窗口（新增注释说明两者不可互换）。
- 版本号 3.3.2 → 3.3.3（`csproj` / 界面 / 启动日志）。

## v3.3.2 变更

- 版本升到 3.3.2（协议仍为 v4，`FRAME_VER=1` 与 `profiles.json` v4 结构不变）；v3.3.1 为同日修复版（智能页守卫、OLED 离线键、校准时钟、预览标记、槽位表条数）。
- 基础名词统一为英文：顶栏「模式 MANUAL 13%」、槽位「SLOT 3/4 NAME」、挡位「GEAR 3 NAME（60%）」；曲线页摘要、智能页基础下拉、时间表目标、页面标题、列头、按钮、ToolTip、状态栏与日志/通知正文都改为 `MANUAL` / `GEAR` / `SLOT`（`SLOT 表`/`GEAR 名称` 等复合词一并改；「该槽位正在使用…」这条删除提示按计划原文保留）。动词用法（手动选择/手动同步/手动双击）与叙述性长句保留中文语法。界面版本号显示完整补丁号（`v3.3.2`），不再是只有主次版本的 `v3.3`。
- 暂停推送改为显式协议状态：新增 `#PAUSE 1/0`（仅 v4 且设备状态帧带 `paused=` 时发送，走 ACK）；`#STATE` 追加 `paused=1/0`，v3/旧 v4 固件缺字段按“不支持暂停”处理（不发 `#PAUSE`）。
  - 暂停期间不处理设备端请求、不把设备修改同步到主机端（不更新电脑端基础、不持久化 `Smart.Enabled`、不弹通知），日志记「暂停中，设备修改已忽略」；v3.3.1 里「暂停中 `smart_off` 也落盘」的行为随之取消。
  - 恢复时先发 `#PAUSE 0`；确认成功才继续按电脑端基础/智能/时间表对账下发。若未确认，本地退回暂停态（顶栏保持「已暂停」）并只记警告，不发送会被固件以 `#ERR paused` 拒收的 `#MODE`/`#BASE`/`#DUTY`，等用户重试或重连。等待回执的窗口里设备仍上报 `paused=1`，这段时间到达的设备按键请求/状态变化同样按暂停忽略。暂停状态不持久化，重启程序自动恢复推送。未连接时暂停/恢复只改本地状态，日志写明「未连接」而不是「固件不支持」。
  - 顶栏状态点变次色（`#64748B`）、文字「已暂停 · 仅本地监测」，不弹通知；恢复后自动复原为绿色「已连接 · 端口」。
- 通知去重：浮窗卡片正文去掉与来源标签重复的「设备端：」「电脑端：」前缀（日志保留原文）；设备端按键切换基础/OLED 的浮窗正文也不再自带「设备端」字样（卡片顶部已有来源标签）。全量 `ShowNotice` 调用共用同一处去重逻辑。
- 删除槽位前校验「使用中」：当前基础是它、电脑端记录的基础是它，或任一时间表条目的目标（含停用条目）是它时拒绝删除，提示「该槽位正在使用，请先切换到其他模式或修改时间表目标后再删除」，不再进入删除/重映射。
- 槽位页与挡位页行首加活动条：绿色 = 当前基础，浅绿 = 时间表接管目标（只认电脑侧的 `_scheduleOccurrence`，不看设备残留的 `sched`），与时间表列表的活动标识同一套 3 px 竖条。
- 修复槽位列表拖动后整列变暗：`ListBoxItem` 换成只含 `ContentPresenter` 的模板，拖动中每次移动后把旧容器透明度复位并指向新容器，`EndSlotDrag` 统一复位所有已实现容器；去掉默认选中模板后，选中行改用卡片描边（`AccentBrush`）标出，曲线编辑器仍能看出当前编辑的槽位。
- 离线高级调控：预设风速、关闭占空比、周期、频率在断开连接时都可编辑并保存到 `config.json`（`ManualPresetDutyPercent` / `OffDutyPercent` / `SmartPeriodSeconds`，旧配置缺键保持 `null` = 跟随设备）；`UpdateControlAvailability` 拆成“可编辑”（`canEdit`）与“可下发”（`canSend`，还要求连接、握手、非暂停）两个条件。重连后 `ReconcileAdvancedControlsAsync` 按保存值对账下发并清 pending；预设风速只在电脑端基础是 `MANUAL` 时应用，避免把自动槽位改成手动。
- 时间表编辑语义核对（21.4 #3/#4）：生效条目改成不覆盖当前时以 `yieldPeriod:false` 退出、不记让出；未生效条目改成覆盖当前时立即评估接管；总开关关或暂停时不接管——现有 `EvaluateScheduleAsync` 已满足，本版未改逻辑。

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

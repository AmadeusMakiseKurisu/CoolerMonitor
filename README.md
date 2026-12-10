# CoolerMonitor PC

Windows WPF / .NET 9 散热器控制端：AIDA64 温度采集、蓝牙 SPP、5 点曲线、动态槽位、挡位、SmartControl、时间表、噪音校准。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
..\README.md
```

当前版本：`v3.3.7`（程序集 `3.3.7.0`，协议 v4），Git 分支 `main`；`v3.3.0`–`v3.3.7` 的提交与注释标签都已创建。
`v3.3.6` / `v3.3.7` 为 **PC 单独发布**：固件仍为 `v3.3.5`（未改动、无需刷写），协议不变。

电脑端 v3.3.6 需要搭配固件 v3.3.5（协议 v4）才能使用 `#PAUSE` 暂停推送、3 秒蓝牙链路离线防抖、OLED 开关、设备按键请求和设备端时间表时钟；只回 `#HELLO 3` 的旧固件仍可工作但会降级，协议低于 v3 或高于 v4 的设备会被拒绝。

## 当前版本要点

> 逐版本的改动与发布信息见父目录 `..\发布记录.md`，这里只留接手需要知道的行为基线。

- **两条风速条显示目标值**：预设条 = 基础目标（SLOT 按当前温度曲线、GEAR 取挡位表、MANUAL 取手动预设或设备当前手动值），
  智能条 = 智能目标（在线取本拍 `decision.Duty`，离线/暂停用独立 `SmartControlEngine` 干跑：只取 Duty，
  不写学习偏移、不发 `#DUTY`）。智能关闭时整行隐藏。`实际 xx%`、右上 FAN 与托盘仍是设备实际输出。
- **离线/暂停 = 在线状态原样保留**：模式行保留连接时的基础段/AUTO/SCHED 与目标、整体变暗；编辑规则与在线一致
  （接管中锁定基础与预设条、预设条只在自由手动可拖、离线拖动只写 config 待对账下发）；命令记为“待应用”，
  恢复推送/重连后由 `ReconcileAfterReconnectAsync` 下发。
- **离线/暂停纯色**：`FlowingGradientAnimation.IsSuspended` 为真时两条条画固定相位纯色（占空比决定色相）、
  不画缠绕线、不订阅渲染事件；`IsDimmed`（降饱和）只对“曾有在线快照”的断开/暂停生效。
- **协议 v4 与设备请求**：`#HELLO 4`；`#PAUSE 1/0`、`#OLED 0/1`、`#SSTATE …`；`#STATE` 追加
  `paused`/`oled`/`smaster`/`sstate`，按键请求窗口内追加 `kact`/`kseq`（按序号去重）。
- **基础/附加拆分**：换基础不改智能开关；时间表接管时基础段锁定并提示。学习偏移与覆盖按槽位/挡位稳定 Id/手动分别记录。
- **v3.3.6 / v3.3.7（PC-only）**：设备 OLED 开关在未连接/暂停时也可改——只写 config，重连或恢复推送后由对账下发；
  校准中、v3 旧固件、连接着但还没握手仍禁用。侧边栏/页面标题的“曲线与 GEAR”改为“曲线与挡位”。
  目标温度滑块的端点说明修正为“40 °C 更激进 / 95 °C 更安静”（目标越低越早加力）。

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
2. `MainWindow.xaml.cs`：界面编排、Smart、时间表、槽位同步、离线/暂停状态。
3. `Models/FanCurve.cs`、`Models/FanSpec.cs`：曲线/槽位/挡位、v4 基础覆盖与学习状态、RPM 换算。
4. `Services/CurveLibraryStore.cs`：`profiles.json` v1/v2/v3→v4 迁移。
5. `Services/ScheduleService.cs`、`Models/Schedule.cs`、`Models/ScheduleTarget.cs`：时间表条目与接管目标（槽位/挡位）。
6. `Services/SmartControlService.cs`、`Models/SmartControl.cs`：智能调节、学习偏移与离线干跑（`CreatePreview`）。
7. `Controls/SpeedFlow.cs`、`Controls/SmartSpeedBar.cs`、`Controls/FlowingGradientFill.cs`：风速条绘制内核与离线纯色。
8. `Controls/ToastLayer.cs`、`Controls/NotificationBell.cs`、`Controls/NotificationFlyout.cs`、`Controls/NoticeCard.cs`：操作浮窗与通知列表。

运行配置在 `%AppData%\CoolerMonitor`；不要把该目录和构建产物提交进 Git。

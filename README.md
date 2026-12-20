# 压风式散热器 · CoolerMonitor

> 当前版本：PC `v3.3.7` / 固件 `v3.3.5`（协议 v4，两端必须一起升级；v3.3.6/v3.3.7 为 PC 单独发布，固件未改动）
> 最后更新：2026-12-10
> **已发布的改动看 [`docs/发布记录.md`](docs/发布记录.md)，当前行为以 [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) 为准。**

## 1. 项目是什么

CoolerMonitor 是一个“PC + ESP32”双向散热控制器：

- PC 端（Windows WPF / .NET 9）读取 AIDA64 的 CPU/GPU 温度，通过蓝牙 SPP 推送给散热器。
- ESP32 根据 5 点温度→占空比曲线控制风扇 PWM，并在 OLED 上显示模式、占空比、估算 RPM。
- PC 端负责曲线库、动态槽位、挡位、SmartControl、时间表和噪音校准。
- 设备端保留实体按键；电脑断开后进入离线风速，手动模式保持手动值。

核心原则：

- **设备只认占空比**；RPM 只是按 `duty × 3900 / 100` 估算，并四舍五入到 10 RPM。
- 曲线/挡位以百分比编辑，RPM 辅助显示。
- 设备与 PC 都做 2%/s 降速限制；升速立即生效。
- 电脑端曲线库是完整数据源；设备只保存当前槽位表。

## 2. 仓库结构

PC 工程就在仓库根目录，固件、自测、文档各占一个子目录：

```text
.
├── CoolerMonitor.csproj                 PC 端工程（WPF / .NET 9）
├── App.xaml / MainWindow.xaml           入口与主窗口
├── Controls/ Models/ Services/ Transport/ Providers/ Themes/ Resources/
├── firmware/                            ESP32 Arduino 固件
│   ├── CoolerMonitorFirmware/CoolerMonitorFirmware.ino   唯一的核心源文件
│   └── README.md                        固件当前行为要点
├── tests/
│   ├── pc-selftest/                     PC 端自测（纯逻辑反射 + 可选 GUI 冒烟）
│   └── schedule-selftest/               时间表自测
├── docs/
│   ├── 固件说明_增强版.md                 当前行为、协议、编译/刷写、硬件事实
│   └── 发布记录.md                        每个版本改了什么
├── LICENSE
└── .gitignore / .gitattributes
```

2026-12-10 之前 PC 与固件分属两个仓库，现在两段历史都合并在本仓库里：

| 标签 | 含义 |
|---|---|
| `v3.0.0` – `v3.3.7` | PC 端历史版本（注释标签） |
| `fw-v3.0.0` – `fw-v3.3.5` | 固件历史版本（注释标签；合并时由 `vX.Y.Z` 改名加 `fw-` 前缀） |

此后的版本标签统一用 `vX.Y.Z`，表示仓库整体在该版本的状态；只有一端改动时另一端版本号不变，`docs/发布记录.md` 里会注明。

构建产物不进 Git：PC 的 `bin/`、`obj/`、`publish/`、`publish-standalone/`，固件的 `build/`、`*.bin`、`*.elf`、`*.map`。

### PC 端关键文件

| 路径 | 作用 |
|---|---|
| `MainWindow.xaml` / `MainWindow.xaml.cs` | 单窗口 UI、页面导航、设备控制编排、Smart、时间表、槽位同步、噪音校准 |
| `Transport/CoolerSerialClient.cs` | 串口/蓝牙连接、Phase 1 二进制帧、CRC、ACK/NAK、重连、握手 |
| `Transport/BluetoothPortResolver.cs` | 通过 WMI 找蓝牙虚拟串口并匹配 MAC |
| `Models/FanCurve.cs` | 曲线、槽位、挡位、库模型、v3 数据、协议序列化 |
| `Models/FanSpec.cs` | 风扇规格与唯一的 RPM↔占空比换算 |
| `Models/Schedule.cs` / `Services/ScheduleService.cs` | 时间表条目、活动窗口、下一次生效 |
| `Models/SmartControl.cs` / `Services/SmartControlService.cs` | PC 端温控算法、策略、学习偏移、升降速限制 |
| `Models/NoiseCalibration.cs` / `Services/NoiseCalibrationService.cs` | WASAPI 麦克风采样与噪音曲线 |
| `Services/CurveLibraryStore.cs` | `profiles.json` v1→v2→v3→v4 迁移、备份、读写 |
| `Services/InfrastructureServices.cs` | `config.json`、设置、单实例、开机启动 |
| `Services/ScheduledTaskHelper.cs` | 计划任务创建/检查/COM 释放 |
| `Controls/` | 曲线编辑器、风速条、噪音图、Sparkline、通知浮层、拖动浮层 |
| `Themes/` | 深/浅主题、Fluent 控件、细滚动条 |
| `Providers/Aida64Providers.cs` | AIDA64 共享内存/注册表温度源 |

### 固件

只有一个核心源文件 `firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`，包含：配置 NVS、PWM、按键、OLED、5 点曲线、动态槽位、Phase 1 帧、ACK/NAK、5 Hz `#RPM`。行为要点见 [`firmware/README.md`](firmware/README.md)。

## 3. 硬件

| 项目 | 值 |
|---|---|
| 芯片 | ESP32-D0WD-V3 rev 3.1，双核 240 MHz，40 MHz 晶振 |
| Flash | 4 MB，3.3 V |
| USB 刷写 | CP210x（USB 转串口）；端口号以设备管理器为准 |
| 蓝牙 | 经典 SPP，设备名 `压风式散热器`；运行口是配对后 Windows 分配的蓝牙虚拟串口，程序按 MAC 自动解析；Wi-Fi 未启用 |
| PWM | GPIO5，LEDC 通道 0，8 位，默认 25 kHz（v3.3 起；范围 400–40,000 Hz） |
| 按键 | GPIO12–16，内部下拉，高电平有效，50 ms 消抖，500 ms 长按 |
| OLED | SSD1306 128×64，I2C 0x3C；Wire 默认 SDA GPIO21 / SCL GPIO22 |
| 风扇 | BFB1012SHA01，75 mm 4-wire PWM；tach 未接，RPM 为估算 |

按键（v3.3 起，物理顺序：风速− | 风速+ | 时间表 | 智能 | 模式）：

- GPIO12：模式基础循环 / 长按开关 OLED
- GPIO13：智能键（无 SCHED 切全局智能；SCHED 中切当前时段 ssmart / 长按保存到条目）
- GPIO14：时间表键（短按切当前时段接管，长按切全局总开关）
- GPIO15：风速 +（短按进预览、预览中 +5；长按 100%）
- GPIO16：风速 −（短按进预览、预览中 −5；长按 0%）

Flash 分区：

| 分区 | 大小 |
|---|---|
| NVS | 20 KB |
| otadata | 8 KB |
| app0 | 1.25 MB |
| app1（OTA 预留） | 1.25 MB |
| SPIFFS | 1.375 MB |
| coredump | 64 KB |

当前固件（v3.3.5）：

- app0：`1,148,912 / 1,310,720 B`，87.6%，剩余 `161,808 B`（约 158 KiB）
- 静态 RAM：`42,156 / 327,680 B`，12.9%
- 运行期 free heap 未通过协议暴露；经典蓝牙栈和缓冲额外占动态堆
- app1/SPIFFS 空闲但不属于 app0 的连续代码空间

## 4. 构建与运行

### PC 端

要求 .NET 9 SDK。正常结果应为 **0 警告、0 错误**。

```bash
dotnet build CoolerMonitor.csproj -c Release
```

自包含单文件发布（推荐，约 75 MB，目标机不需要装 .NET）：

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish-standalone
```

产物：`publish-standalone/CoolerMonitor.exe`。

框架依赖发布（约 2 MB，目标机需要 .NET 9；不能用单文件压缩）：

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained false \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -o publish
```

运行条件：

- AIDA64 必须运行，并开启共享内存或注册表输出；否则 PC 没有有效温度，不会正常下发。
- 散热器先在 Windows 里配对，程序按蓝牙 MAC 找到对应的串口；换电脑需要重新配对，COM 号可能变化。
- 开机启动在程序内的“开机启动配置”页设置。

### 自测

自测直接引用主工程的 Release 产物，所以先构建主工程再运行；全部通过时输出 `ALL PASS`。

```bash
dotnet build CoolerMonitor.csproj -c Release
dotnet run --project tests/pc-selftest -c Release
dotnet run --project tests/schedule-selftest -c Release
```

`pc-selftest` 不连接设备、不写配置；加 `gui` 参数会真实创建主窗口渲染一次曲线页。

### 固件

- Arduino core：`esp32:esp32 2.0.17`；FQBN：`esp32:esp32:esp32`；库：Adafruit GFX / SSD1306 / BusIO
- 刷写用 esptool 5.x、115200，四区写入：bootloader `0x1000`、partitions `0x8000`、boot_app0 `0xe000`、app `0x10000`
- **不要日常 `erase_flash`**；会清 NVS 配置，可能影响蓝牙配对
- 刷写会复位 ESP32，PC 端会自动重连；重连前风扇可能短暂落到离线风速 30%

完整编译与刷写命令见 [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) 第 8 节。

## 5. 配置与数据

| 内容 | 位置 |
|---|---|
| 曲线库/槽位/时间表/Smart 设置 | `%AppData%\CoolerMonitor\profiles.json`（v4） |
| 程序设置/端口/主题/噪音参数 | `%AppData%\CoolerMonitor\config.json` |
| 噪音校准结果 | `%AppData%\CoolerMonitor\noise-calibration.json` |
| 曲线库迁移备份 | `profiles.v1.bak.json`、`profiles.v2.bak.json`、`profiles.v3.bak.json` |

`profiles.json` 当前为 **v4**：曲线点和挡位存 `DutyPercent`，RPM 为派生值，含按基础的学习状态与稳定 Id。不要手工改版本号；迁移逻辑只向前。

## 6. 协议与控制优先级

### 连接

- PC 先发 ASCII `#HELLO`。
- 设备回 `#HELLO 4` 后切换 Phase 1 二进制帧（协议 v4）；设备回旧版本时电脑端提示“固件过旧”，不发任何命令。
- 帧：`A5 5A | ver=1 | type | seq | len(u16 LE) | payload | CRC16-CCITT(LE)`。
- payload 目前仍是 ASCII 行；全二进制 payload 是可选项，未实现。
- 配置命令等待 ACK/NAK：500 ms 超时、3 次重试；温度、心跳、查询不等待。
- 设备的 ACK/NAK payload 回显**命令 seq**；帧头 seq 是设备发送序号。

### 控制权

优先级从高到低：

1. 时间表生效
2. SmartControl
3. 手动/槽位/挡位

时间表生效时 Smart 显示“已暂停（时间表生效）”，时间表结束后恢复 Smart 或基础曲线。删除槽位会在 `#SLOTS` 后补发 `#MODE`，保持当前运行槽位不越界。

## 7. 开发指南

### 推荐读取顺序

按这个顺序读，不要一上来翻 5,000 行的 `MainWindow.xaml.cs`：

1. **本 README**：范围、目录、禁忌。
2. **`docs/固件说明_增强版.md` 第 1、2、3、6、7、10 节**：当前行为、协议、断链/离线、NVS、电脑端状态。
3. **`Transport/CoolerSerialClient.cs`**：先理解连接、`#HELLO`、二进制帧、CRC、ACK/NAK、重连。
4. **`MainWindow.xaml.cs`**：重点看 `UpdateDeviceState`、`UpdateSyncBadge`、`UpdateSmartUi`、`UpdateScheduleUi`、`FlushAutoSyncSlotsAsync`、`SendSlotsAsync`、`ApplyPendingModeAfterSlotsAsync`。
5. **`Models/FanCurve.cs` + `Models/FanSpec.cs`**：曲线/槽位/挡位模型和唯一 RPM 换算。
6. **`Services/CurveLibraryStore.cs` + `Services/ScheduleService.cs` + `Services/SmartControlService.cs`**：持久化、时间表、Smart 算法。
7. **`firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`**：设备侧控制、帧解析、OLED、按键。
8. 最后再看 `Controls/` 和 `Themes/`，它们主要是表现层。

如果只想改 UI：先看 `MainWindow.xaml` 对应页面和 `Themes/Controls.xaml`。  
如果只想改协议：只看 `CoolerSerialClient.cs` 和固件的帧解析/发送段。  
如果只想改曲线：看 `Models/FanCurve.cs`、`Controls/FanCurveEditor.cs` 和 `CurveLibraryStore.cs`。

### 注意事项

1. **先看 Git 状态和标签**；不要直接改已部署的 exe——改源码、重新发布、核对哈希后再替换。
2. PC 和固件的改动分开提交，提交信息写明是哪一端；协议改动必须两端一起改，并在发布记录里写清楚。
3. **不要随意覆盖 `%AppData%\CoolerMonitor`**；曲线和时间表在这里。
4. 曲线库只做向前迁移；改动结构要新增版本和迁移，不要改旧版迁移语义。
5. 删除槽位是两次点击确认；删除后自动补 `#MODE`，不要绕过。
6. 时间表最多 **32 条**；重叠时选最近开始的窗口。
7. Smart 与时间表的优先级不要反转；改控制权逻辑时同时改 `UpdateSyncBadge` 和 Smart 状态文案。
8. RPM 没有 tach 实测，只是线性估算；不要把它当真实转速。
9. app0 只剩约 158 KiB；app1/SPIFFS 是独立分区，不能直接当代码空间。加大功能前先评估 Flash。
10. AIDA64 必须运行并开启共享内存或注册表写入；否则 PC 没有有效温度，不会正常下发。
11. 换电脑需要重新配蓝牙；串口 COM 号可能变化，程序按 MAC 重新解析。
12. 日常升级不要 `erase_flash`；刷写会复位设备，重连前短暂离线降速是正常现象。

## 8. 已知限制

- 没有 tach 实测 RPM。
- app1 不承载 OTA；当前没有 OTA 更新流程。
- SPIFFS 未使用。
- 全二进制 payload 未实现，当前是“二进制帧 + ASCII payload”。
- 没有安装器/自动更新；部署是覆盖单文件 exe。
- 尚未做 24–72 小时长跑和所有时间表边界压力测试。

## 9. 快速排障

| 现象 | 先检查 |
|---|---|
| 显示“仅温度” | 固件是否 Phase 1；`#HELLO` 是否切换二进制 |
| 连不上设备 | 蓝牙是否配对、设备是否上电、串口是否被旧进程占用 |
| 温度不更新 | AIDA64 是否运行、共享内存/注册表是否开启、传感器 ID |
| 风扇突然 30% | PC 断开/程序退出后的离线风速，20 秒后生效 |
| 刷写失败 | 关闭串口监视器，用 esptool 5.x，115200，四区命令 |
| 曲线不同步 | 看 `#SLOTS` 是否 ACK，再点“同步到设备”或重启连接 |
| 时间表没生效 | 是否启用、当前星期/时段、是否在 32 条上限内、设备是否在线 |
| 噪音校准失败 | Windows 麦克风隐私权限、设备是否被独占、是否选对麦克风 |

## 10. 致谢

- B 站 UP 主 [垃圾研究社](https://space.bilibili.com/376404862) 的 [DIY 压风式散热器教程](https://www.bilibili.com/video/BV1Lr421M7u2)：本项目的硬件方案、引脚定义和最早的固件骨架来自这套教程及其评论区流传的 ESP32 程序；`firmware/` 与 PC 端是在此基础上的重新实现。
- [Payton9000/Hardware-Monitor](https://github.com/Payton9000/Hardware-Monitor)（GPL-3.0）：早期使用的电脑端程序；本仓库的 PC 端是其后的 .NET 9 + WPF 重新实现。
- [TIANLI0/THRM](https://github.com/TIANLI0/THRM)：设计散热器联动功能时的参考。

## 11. 许可证

[MIT](LICENSE)。AIDA64 是 FinalWire 的商业软件，需自行安装并开启共享内存或注册表输出；本项目只读取它写出的温度数据，与 FinalWire 无关联。

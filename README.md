# 压风式散热器 · CoolerMonitor

> 当前版本：PC `v3.3.7` / 固件 `v3.3.5`（协议 v4，两端必须一起升级；v3.3.6/v3.3.7 为 PC 单独发布，固件未改动）
> 最后更新：2026-12-21
> **部署看第 4 节「部署指南」。** 已发布的改动看 [`docs/发布记录.md`](docs/发布记录.md)，当前行为以 [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) 为准。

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

### 来源

本项目来自 B 站 UP 主 [究物研社](https://space.bilibili.com/376404862) 的压风式散热器方案：

- 视频：[《笔记本目前最有效的散热器【压风式】》](https://www.bilibili.com/video/BV1Lr421M7u2)
- 专栏：[《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704)

材料采购、外壳制作（快递盒 / 亚克力 / 3D 打印）、调速模块的焊接和接线，都以视频和专栏为准。

专栏里的五款中，**带 ESP32 自动调速模块的两款（亚克力自动调速款、3D 打印自动调速款）才用得上本仓库**；另外三款是手动调压，没有 ESP32，不需要程序。

本仓库提供这两款配套的 ESP32 固件和 Windows 电脑端程序，是在 UP 主公开的原版程序基础上的重新实现。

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
│   ├── 使用指南.md                        电脑端使用说明，也是程序内置使用说明的内容
│   ├── images/                            使用指南里的图片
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
| `Transport/CoolerSerialClient.cs` | 串口/蓝牙连接、握手、二进制帧、CRC、ACK/NAK、重连 |
| `Transport/BluetoothPortResolver.cs` | 通过 WMI 找蓝牙虚拟串口、匹配 MAC、给端口排序 |
| `Providers/Aida64Providers.cs` | AIDA64 共享内存/注册表温度源、CPU/GPU 传感器识别与推荐 |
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

## 4. 部署指南

前提是散热器已经按专栏做好、能上电。顺序是：刷固件 → 蓝牙配对 → AIDA64 → 电脑端。

### 4.1 固件与电脑端配套

本仓库的电脑端只和本仓库 `firmware/` 里的固件配套。专栏里的原版 ESP32 程序和原版电脑端是另一套协议，不能和本仓库的任何一端混用：原版固件连上本电脑端后只会停在「等待握手」，不会推送温度。

### 4.2 用 Arduino 刷固件

1. 安装 Arduino IDE，在开发板管理器里安装 **esp32 by Espressif Systems**，版本选 **2.x**（实测 2.0.17）。
2. 在库管理器里安装 **Adafruit GFX Library** 和 **Adafruit SSD1306**（提示安装 Adafruit BusIO 时一并确认）。
3. 用 USB 线连接 ESP32，开发板选 **ESP32 Dev Module**，端口选它对应的 COM 口。
4. 打开 `firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`，点上传。
5. 刷完设备自动重启：OLED 点亮，出现 `Mode:` 和 `Fan:` 两行；没连电脑时 `Mode:` 显示 `OFFLINE`，风扇以 30% 运转。

注意事项：

- **「工具 → Erase All Flash Before Sketch Upload」保持 Disabled。** 擦除会清掉设备里保存的曲线、设置和蓝牙配对。日常升级直接上传即可，这些都会保留。
- 开发板参数保持默认（Flash Size 4MB、默认分区方案）。
- `.ino` 所在的文件夹必须叫 `CoolerMonitorFirmware`，不能改名。仓库路径里有中文、编译报错时，把这个文件夹整个复制到纯英文路径再打开。
- 上传前关掉 Arduino 的串口监视器，否则串口被占用。上传失败时把 Upload Speed 改成 115200 再试，并换一根能传数据的 USB 线。
- 新刷入的设备是出厂设置：3 个槽位 QUIET / BALANCED / TURBO，离线风速 30%，PWM 频率 25 kHz。

### 4.3 蓝牙配对

1. 散热器上电。打开 Windows「设置 → 蓝牙和其他设备 → 添加设备」，选择 **压风式散热器** 配对。
2. 配对后 Windows 会自动分配串口，「设备管理器 → 端口」里会多出一个「标准串行 over Bluetooth 链接 (COMx)」。
3. 如果只有「传入」端口，或者一个都没有：删除配对后重新配一次；还不行就在「更多蓝牙选项 → COM 端口」里手动添加一个传出端口，设备选压风式散热器。

电脑端会自动选口，优先级从高到低：上次连过的设备 → 名字带「散热器 / Cooler / ESP32」的蓝牙串口 → 其它蓝牙串口 → 普通 USB 串口。蓝牙「传入」端口排在最后，也不会被自动连接。

电脑上还配对了其它蓝牙串口设备、导致选错时：在主卡片的串口下拉框里选名字是「压风式散热器」的那个 COM 口，点「连接」，之后程序会记住。

### 4.4 AIDA64

温度数据只来自 AIDA64，不支持其它测温软件，所以它要装好、设好、并一直开着。

1. 安装并打开 AIDA64（商业软件，需自行购买或先用试用版）。
2. 打开「选项 → 外部程序」（有的版本在「硬件检测工具」下），勾选「启用共享内存」；旧版本没有这一项，就勾选「允许将监测数据写入注册表」。两个都开也可以：本程序优先读共享内存，读不到时自动改读注册表。
3. 让 AIDA64 开机自动运行：在「选项 → 常规」里勾选开机自动运行，并让它启动后缩到托盘（不同版本的文字略有差别）。
4. AIDA64 关掉后本程序就没有温度，散热器约 20 秒后进入离线状态。

回到本程序，「监控」页出现 CPU / GPU 温度即接通。没有温度时，窗口底部的状态栏会写出原因，例如「未开启 AIDA64 共享内存」。

### 4.5 电脑端

1. 从 Release 下载 `CoolerMonitor.exe`。它是自包含单文件，不用安装、不用装 .NET，放在任意目录双击运行。程序没有数字签名，第一次运行 Windows 可能弹「Windows 已保护你的电脑」，点「更多信息 → 仍要运行」。
2. 程序启动后会自动扫描串口并连接。连上后主卡片左上角的徽标显示 **已同步**，OLED 上出现电脑推来的 CPU / GPU 温度。
3. 没有自动连上：按 4.3 在主卡片的下拉框里手动选择，点「连接」。
4. 需要开机自启的，在程序内的「开机启动配置」页设置，有「插电计划任务」和「普通自启开关」两种方式。

首次使用：点窗口右上角的 **？** 或按 **F1** 可打开内置使用说明（会定位到当前页面对应的章节），也可以直接阅读 [`docs/使用指南.md`](docs/使用指南.md)。

### 4.6 检查传感器

「设置 → CPU 传感器 / GPU 传感器」决定推给散热器的是哪两个温度。程序会自动挑一个（CPU 优先 Package，其次 Die / CCD；GPU 优先 Diode，其次 Hot Spot），换电脑后建议确认一次：

- 双显卡笔记本：确认 GPU 一项选的是独显。
- GPU 下拉框里只剩「独显休眠中」一项：AIDA64 当前没有报出任何 GPU 温度。独显在运行却仍是这样，说明这块显卡不提供温度，此时散热器只按 CPU 温度调速。
- 想压温更狠，GPU 选 Hot Spot；想更安静，选 Diode。

### 4.7 兼容性

只在专栏「自动调速款」列出的配件上测试过：ESP32 开发板（CP2102）、0.96 寸 4 针 OLED、5 个按键、专栏推荐的风扇。其它型号的开发板、屏幕、风扇都没有测试，不保证可用。

## 5. 从源码构建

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

### 自测

自测直接引用主工程的 Release 产物，所以先构建主工程再运行；全部通过时输出 `ALL PASS`。

```bash
dotnet build CoolerMonitor.csproj -c Release
dotnet run --project tests/pc-selftest -c Release
dotnet run --project tests/schedule-selftest -c Release
```

`pc-selftest` 不连接设备、不写配置；加 `gui` 参数会真实创建主窗口渲染一次曲线页。

### 固件

- Arduino core：`esp32:esp32` 2.x（实测 2.0.17）；FQBN：`esp32:esp32:esp32`；库：Adafruit GFX / SSD1306 / BusIO
- 刷写用 esptool 5.x、115200，四区写入：bootloader `0x1000`、partitions `0x8000`、boot_app0 `0xe000`、app `0x10000`
- **不要日常 `erase_flash`**；会清 NVS 配置，可能影响蓝牙配对
- 刷写会复位 ESP32，PC 端会自动重连；重连前风扇可能短暂落到离线风速 30%

完整编译与刷写命令见 [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) 第 8 节。

## 6. 配置与数据

| 内容 | 位置 |
|---|---|
| 曲线库/槽位/时间表/Smart 设置 | `%AppData%\CoolerMonitor\profiles.json`（v4） |
| 程序设置/端口/主题/噪音参数 | `%AppData%\CoolerMonitor\config.json` |
| 噪音校准结果 | `%AppData%\CoolerMonitor\noise-calibration.json` |
| 曲线库迁移备份 | `profiles.v1.bak.json`、`profiles.v2.bak.json`、`profiles.v3.bak.json` |

`profiles.json` 当前为 **v4**：曲线点和挡位存 `DutyPercent`，RPM 为派生值，含按基础的学习状态与稳定 Id。不要手工改版本号；迁移逻辑只向前。

## 7. 协议与控制优先级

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

## 8. 开发指南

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

## 9. 已知限制

- 没有 tach 实测 RPM。
- app1 不承载 OTA；当前没有 OTA 更新流程。
- SPIFFS 未使用。
- 全二进制 payload 未实现，当前是“二进制帧 + ASCII payload”。
- 没有安装器/自动更新；部署是覆盖单文件 exe。
- 尚未做 24–72 小时长跑和所有时间表边界压力测试。

## 10. 快速排障

| 现象 | 先检查 |
|---|---|
| 徽标停在「检测中 / 等待握手」，日志出现「握手超时」 | 两种可能：散热器里不是本仓库固件（专栏原版程序不应答握手），按 4.2 刷固件；固件没问题，就是蓝牙建链后的首包丢了，断开后重连一次 |
| 徽标显示「固件过旧」 | 固件协议版本不在 v3–v4，按 4.2 重新刷写 |
| 提示「未找到目标散热器端口」 | 蓝牙是否配对、设备是否上电、「设备管理器 → 端口」里有没有它的 COM 口（见 4.3） |
| 自动连到了别的设备 | 在下拉框里手动选名字带「压风式散热器」的 COM 口，再点「连接」 |
| 没有温度，状态栏提示 AIDA64 | AIDA64 是否运行、共享内存或注册表输出是否开启（见 4.4） |
| GPU 一栏只有「独显休眠中」 | AIDA64 没有报出 GPU 温度，到「设置」里重选 GPU 传感器（见 4.6） |
| 风扇突然 30% | PC 断开/程序退出后的离线风速，20 秒后生效 |
| 刷写失败 | 关闭串口监视器，用 esptool 5.x，115200，四区命令 |
| 曲线不同步 | 看 `#SLOTS` 是否 ACK，再点“同步到设备”或重启连接 |
| 时间表没生效 | 是否启用、当前星期/时段、是否在 32 条上限内、设备是否在线 |
| 噪音校准失败 | Windows 麦克风隐私权限、设备是否被独占、是否选对麦克风 |

## 11. 致谢

- B 站 UP 主 [究物研社](https://space.bilibili.com/376404862)：[压风式散热器制作视频](https://www.bilibili.com/video/BV1Lr421M7u2) 和 [《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704)。硬件方案、调速模块的引脚定义和最早的固件骨架都来自这套教程；`firmware/` 与 PC 端是在此基础上的重新实现。
- [Payton9000/Hardware-Monitor](https://github.com/Payton9000/Hardware-Monitor)（GPL-3.0）：本项目之前使用的电脑端程序由它修改而来；本仓库的 PC 端是其后的 .NET 9 + WPF 重新实现。
- [TIANLI0/THRM](https://github.com/TIANLI0/THRM)：设计散热器联动功能时的参考。

## 12. 许可证

[MIT](LICENSE)。AIDA64 是 FinalWire 的商业软件，需自行安装并开启共享内存或注册表输出；本项目只读取它写出的温度数据，与 FinalWire 无关联。

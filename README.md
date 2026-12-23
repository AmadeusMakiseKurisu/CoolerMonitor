# 压风式散热器 · CoolerMonitor

**中文** · [English](README.en.md)

> 一个「电脑 + ESP32」的散热控制器。电脑端从 AIDA64 读取 CPU / GPU 温度，经蓝牙推给 ESP32；ESP32 按 5 点「温度 → 风速」曲线驱动风扇，并在 OLED 上显示当前状态。仓库里是完整的 Windows 桌面程序与配套固件。

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4.svg)](#3-硬件)
[![.NET](https://img.shields.io/badge/.NET-9-512BD4.svg)](#6-从源码构建)
[![Release](https://img.shields.io/badge/release-v3.3.11-brightgreen.svg)](https://github.com/AmadeusMakiseKurisu/CoolerMonitor/releases)

**这个项目是 B 站 DIY 方案的软件部分**：视频 [《笔记本目前最有效的散热器【压风式】》](https://www.bilibili.com/video/BV1Lr421M7u2)（UP 主 [究物研社](https://space.bilibili.com/376404862)）· 专栏 [《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704)。
**只有专栏里带 ESP32 调速模块的两款（亚克力自动调速款、3D 打印自动调速款）用得上本仓库**；另外三款是手动调压，没有 ESP32，不需要任何程序。外壳、材料、焊接和接线请看视频和专栏，本仓库只负责软件。

<p align="center">
  <img width="780" alt="监控页：温度卡片、蓝牙连接状态、模式与风速条" src="docs/images/monitor-connected.png">
</p>

当前版本：电脑端 `v3.3.11`、固件 `v3.3.5`，两端走协议 v4，**必须配套使用**。每个版本改了什么见 [发布记录](docs/发布记录.md)。

## 目录

- [1. 来源与适用范围](#1-来源与适用范围)
- [2. 它能做什么](#2-它能做什么)
- [3. 硬件](#3-硬件)
- [4. 部署指南](#4-部署指南)
- [5. 仓库结构](#5-仓库结构)
- [6. 从源码构建](#6-从源码构建)
- [7. 配置与数据](#7-配置与数据)
- [8. 协议与控制优先级](#8-协议与控制优先级)
- [9. 开发指南](#9-开发指南)
- [10. 快速排障](#10-快速排障)
- [11. 已知限制](#11-已知限制)
- [12. 让 AI 助手带你装](#12-让-ai-助手带你装)
- [13. 致谢](#13-致谢)
- [14. 许可证](#14-许可证)

---

## 1. 来源与适用范围

本项目不是原创方案。它把 UP 主 [究物研社](https://space.bilibili.com/376404862) 公开的「压风式散热器」DIY 教程，做成一套可以长期维护的软件：ESP32 固件 + Windows 电脑端，替代专栏里附带的原版程序。

- 🎬 视频：[《笔记本目前最有效的散热器【压风式】，仅需30元就能自制》](https://www.bilibili.com/video/BV1Lr421M7u2)
- 📄 专栏：[《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704)

专栏给了五种做法，只有带 ESP32 调速模块的两种会用到本仓库：

| 专栏里的做法 | 需要本仓库吗 | 用什么 |
|---|---|---|
| 亚克力 · 自动调速款 | ✅ | 电脑端 + 固件 |
| 3D 打印 · 自动调速款 | ✅ | 电脑端 + 固件 |
| 其余三款（手动调压） | ❌ | 不需要 ESP32，也不需要程序 |

开工前请先确认三件事，任一条不成立就先不要往下走：

1. 你用的是**带 ESP32 调速模块**的款式，不是手动旋钮或电位器款；
2. 散热器已经按专栏做好、能正常上电，风扇和屏幕都亮；
3. 电脑是 Windows 10 / 11 x64，并且能安装 AIDA64。

**固件与电脑端必须一起用。** 专栏里的原版 ESP32 程序是另一套协议，和本仓库任何一端混用都连不上——原版固件连上本电脑端后会一直停在「等待握手」，不推送温度。

## 2. 它能做什么

```mermaid
flowchart LR
  A["AIDA64<br/>共享内存 / 注册表"] --> B["电脑端 CoolerMonitor<br/>WPF · .NET 9"]
  B -- "蓝牙 SPP · 协议 v4" --> C["ESP32 固件"]
  C --> D["风扇 PWM<br/>GPIO5 · 25 kHz"]
  C --> E["OLED 128×64"]
  C --> F["5 个实体按键"]
```

**温度与连接**
电脑端读取 AIDA64 的 CPU / GPU 温度，按设定的间隔推送；自动识别蓝牙虚拟串口，断开后自动重连，也支持主动暂停推送（风扇停在当时的风速，电脑继续看温度）。

**调速**
风扇的音量取决于风速，而风速由「温度 → 风速」曲线决定。程序内置曲线编辑器（5 个节点，拖拽或填数值），可以在散热器上保存多套槽位（SLOT）随时切换，也可以预设备用挡位（GEAR）。手动模式让你直接拖出想要的风速。

**自动化**
智能调节（SmartControl）以当前基础为起点，朝目标温度修正风速，带迟滞、尖峰过滤、升降温速率限制和长期学习偏移；时间表按「星期 + 时段」自动切换槽位或挡位，可以叠加智能开关；噪音校准用麦克风测出风扇的噪音拐点，作为「静音优先」策略的风速上限。

**设备端**
ESP32 保留五个实体按键（风速 ±、时间表、智能、模式），不依赖电脑也能切模式、调风速；OLED 实时显示模式、风速与估算转速。电脑断开后设备进入离线风速，不会突然停转。

核心原则：

- 调速只认 **占空比**。转速是按 `duty × 3900 / 100` 估算出来的参考值，不是实测。
- 曲线和挡位都用百分比编辑，转速只作辅助显示。
- 升速立即生效；降速在两端都限到每秒 2%，避免风扇突变。
- 完整的曲线库、时间表、校准结果只存在电脑上；散热器自己只保存当前那套槽位表。

## 3. 硬件

| 项目 | 规格 |
|---|---|
| 芯片 | ESP32-D0WD-V3 rev 3.1，双核 240 MHz，40 MHz 晶振 |
| Flash | 4 MB，3.3 V |
| USB 刷写 | CP210x（USB 转串口）；端口号以设备管理器为准 |
| 蓝牙 | 经典 SPP，设备名 `压风式散热器`；运行口是配对后 Windows 分配的蓝牙虚拟串口，程序按 MAC 自动解析；Wi-Fi 未启用 |
| PWM | GPIO5，LEDC 通道 0，8 位，默认 25 kHz（范围 400–40,000 Hz） |
| 按键 | GPIO12–16，内部下拉，高电平有效，50 ms 消抖，500 ms 长按 |
| OLED | SSD1306 128×64，I2C 0x3C；Wire 默认 SDA GPIO21 / SCL GPIO22 |
| 风扇 | BFB1012SHA01，75 mm 4-wire PWM；tach 未接，转速为估算值 |

按键的物理顺序是「风速− | 风速+ | 时间表 | 智能 | 模式」：

- **GPIO12 · 模式**：在「槽位 1 → … → 手动」之间循环；长按开/关 OLED
- **GPIO13 · 智能**：切换智能调节；时间表接管中则切换当前时段的智能，长按存进该时段
- **GPIO14 · 时间表**：短按进入或退出当前时段的接管；长按开/关时间表总开关
- **GPIO15 · 风速+**：短按进入手动预览，预览中每次 +5；长按立即 100%
- **GPIO16 · 风速−**：短按进入手动预览，预览中每次 −5；长按立即 0%

Flash 分区（默认 4 MB 方案）：

| 分区 | 大小 |
|---|---|
| NVS | 20 KB |
| otadata | 8 KB |
| app0 | 1.25 MB |
| app1（OTA 预留） | 1.25 MB |
| SPIFFS | 1.375 MB |
| coredump | 64 KB |

当前固件（v3.3.5）占 app0 的 `1,148,912 / 1,310,720 B`（87.6%），剩余 `161,808 B`（约 158 KiB）；静态 RAM 占 `42,156 / 327,680 B`（12.9%）。app1 与 SPIFFS 空闲，但不是 app0 的连续代码空间，加大功能前要先评估 Flash。

## 4. 部署指南

前提是散热器已经按专栏做好、能上电。顺序是：刷固件 → 蓝牙配对 → 装好 AIDA64 → 装电脑端。

### 4.1 固件与电脑端配套

本仓库的电脑端只和 `firmware/` 里的固件配套。专栏附带的原版 ESP32 程序、以及为它写的电脑端，是另一套协议，不能和本仓库的任何一端混用。

**本仓库不提供预编译的固件 `.bin`。** 固件只有一个源文件，按 4.2 自己编译刷写即可——这样也避免拿到与当前电脑端版本不匹配的旧固件。

### 4.2 用 Arduino 刷固件

1. 安装 Arduino IDE，在开发板管理器里安装 **esp32 by Espressif Systems**，版本选 **2.x**（实测 2.0.17）。
2. 在库管理器里安装 **Adafruit GFX Library** 和 **Adafruit SSD1306**（提示安装 Adafruit BusIO 时一并确认）。
3. 用 USB 线连接 ESP32，开发板选 **ESP32 Dev Module**，端口选它对应的 COM 口。
4. 打开 `firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`，点上传。
5. 刷完设备自动重启：OLED 点亮，出现 `Mode:` 和 `Fan:` 两行；没连电脑时 `Mode:` 显示 `OFFLINE`，风扇以 30% 运转。

几个容易踩的坑：

- **「工具 → Erase All Flash Before Sketch Upload」保持 Disabled。** 擦除会清掉设备里保存的曲线、设置和蓝牙配对；日常升级直接上传，这些都会保留。
- 开发板参数保持默认（Flash Size 4 MB、默认分区方案）。
- `.ino` 所在的文件夹必须叫 `CoolerMonitorFirmware`，不能改名。仓库路径里有中文、编译报错时，把整个文件夹复制到纯英文路径再打开。
- 上传前先关掉 Arduino 的串口监视器，否则串口被占用。上传失败时把 Upload Speed 改成 115200 再试，并换一根能传数据的 USB 线。
- 新刷入的设备是出厂设置：3 个槽位 QUIET / BALANCED / TURBO，离线风速 30%，PWM 频率 25 kHz。

### 4.3 蓝牙配对

1. 散热器上电。打开 Windows「设置 → 蓝牙和其他设备 → 添加设备」，选择 **压风式散热器** 配对。
2. 配对后 Windows 会自动分配串口，「设备管理器 → 端口」里会多出一个「标准串行 over Bluetooth 链接 (COMx)」。
3. 如果只有「传入」端口，或者一个都没有：删掉配对重新配一次；还不行就在「更多蓝牙选项 → COM 端口」里手动添加一个传出端口，设备选压风式散热器。

电脑端会自动选口，优先级从高到低：上次连过的设备 → 名字带「散热器 / Cooler / ESP32」的蓝牙串口 → 其它蓝牙串口 → 普通 USB 串口。蓝牙「传入」端口排在最后，也不会被自动连接。

电脑上还配对了其它蓝牙串口设备、导致选错时，在主卡片的串口下拉框里选名字是「压风式散热器」的那个 COM 口，点「连接」，之后程序会记住。

### 4.4 AIDA64

温度数据只来自 AIDA64，不支持其它测温软件，所以它要装好、设好，并且一直开着。

1. 安装并打开 AIDA64（商业软件，需自行购买或先用试用版）。
2. 打开「选项 → 外部程序」（有的版本在「硬件检测工具」下），勾选「启用共享内存」；旧版本没有这一项，就勾选「允许将监测数据写入注册表」。两个都开也可以：程序优先读共享内存，读不到时自动改读注册表。
3. 让 AIDA64 开机自动运行：在「选项 → 常规」里勾选开机自动运行，并让它启动后缩到托盘（不同版本文字略有差别）。
4. AIDA64 关掉后程序就没有温度来源，散热器约 20 秒后进入离线。

回到程序，「监控」页出现 CPU / GPU 温度即接通。没有温度时，窗口底部的状态栏会写出原因，例如「未开启 AIDA64 共享内存」。

### 4.5 电脑端

1. 从 [Releases](https://github.com/AmadeusMakiseKurisu/CoolerMonitor/releases) 下载 `CoolerMonitor.exe`。**Release 只提供自包含单文件版本**（约 76 MB，已打包运行时），不用安装、不用装 .NET，放在任意目录双击运行。程序没有数字签名，第一次运行 Windows 可能弹「Windows 已保护你的电脑」，点「更多信息 → 仍要运行」。
2. 程序启动后会自动扫描串口并连接（由「设置」页运行偏好里的 **启动时自动连接散热器** 控制，默认开启）。连上后主卡片右上角的徽标显示 **已同步**，OLED 上出现电脑推来的 CPU / GPU 温度。
3. 没有自动连上：顶部连接说明写着「自动连接已关闭」的，到「设置」页打开 **启动时自动连接散热器**；其余情况按 4.3 在主卡片的下拉框里手动选择，点「连接」。
4. 需要开机自启的，在程序内的「开机启动配置」页设置，有「插电计划任务」和「普通自启开关」两种方式。

首次使用：点窗口右上角的 **？** 或按 **F1** 打开内置使用说明，它会自动定位到当前页面对应的章节；同一份内容也可以直接读 [`docs/使用指南.md`](docs/使用指南.md)。

### 4.6 检查传感器

「设置 → CPU 传感器 / GPU 传感器」决定推给散热器的是哪两个温度。程序会自动挑一个（CPU 优先 Package，其次 Die / CCD；GPU 优先 Diode，其次 Hot Spot），换电脑后建议确认一次：

- 双显卡笔记本：确认 GPU 一项选的是独显。
- GPU 下拉框里只剩「独显休眠中」一项：AIDA64 当前没有报出任何 GPU 温度。独显在运行却仍是这样，说明这块显卡不提供温度，此时散热器只按 CPU 温度调速。
- 想压温更狠，GPU 选 Hot Spot；想更安静，选 Diode。

### 4.7 兼容性

只在专栏「自动调速款」列出的配件上测试过：ESP32 开发板（CP2102）、0.96 寸 4 针 OLED、5 个按键、专栏推荐的风扇。其它型号的开发板、屏幕、风扇都没有测试，不保证可用。

## 5. 仓库结构

电脑端工程就在仓库根目录，固件、自测、文档各占一个子目录：

```text
.
├── AGENTS.md                            给 AI 助手的入口（这个仓库是什么、能不能改、红线）
├── README.md / README.en.md             本说明（中文默认）与英文版
├── CoolerMonitor.csproj                 电脑端工程（WPF / .NET 9）
├── App.xaml / MainWindow.xaml           入口与主窗口
├── Controls/ Models/ Services/ Transport/ Providers/ Themes/ Resources/
├── firmware/                            ESP32 Arduino 固件
│   ├── CoolerMonitorFirmware/CoolerMonitorFirmware.ino   唯一的核心源文件
│   └── README.md                        固件当前行为要点
├── tests/
│   ├── pc-selftest/                     电脑端自测（纯逻辑反射 + 可选 GUI 冒烟）
│   └── schedule-selftest/               时间表自测
├── docs/
│   ├── 固件说明_增强版.md                 当前行为、协议、编译/刷写、硬件事实
│   ├── 使用指南.md                        电脑端使用说明，也是程序内置使用说明的内容
│   ├── AI指南.md                          给 AI 的安装 / 使用 / 排障手册（含日志读法）
│   ├── images/                            使用指南里的图片
│   └── 发布记录.md                        每个版本改了什么
├── LICENSE
└── .gitignore / .gitattributes
```

2026-12-10 之前电脑端与固件分属两个仓库，现在两段历史都合并在本仓库里：

| 标签 | 含义 |
|---|---|
| `v3.0.0` – `v3.3.11` | 电脑端历史版本（附注标签） |
| `fw-v3.0.0` – `fw-v3.3.5` | 固件历史版本（附注标签；合并时由 `vX.Y.Z` 改名加 `fw-` 前缀） |

此后的版本标签统一用 `vX.Y.Z`，表示仓库整体在该版本的状态。只有一端改动时另一端版本号不变，发布记录里会注明。

构建产物不进 Git：电脑端的 `bin/`、`obj/`、`publish/`、`publish-standalone/`，固件的 `build/`、`*.bin`、`*.elf`、`*.map`。

### 电脑端关键文件

| 路径 | 作用 |
|---|---|
| `MainWindow.xaml` / `MainWindow.xaml.cs` | 单窗口 UI、页面导航、设备控制编排、智能调节、时间表、槽位同步、噪音校准 |
| `Transport/CoolerSerialClient.cs` | 串口 / 蓝牙连接、握手、二进制帧、CRC、ACK/NAK、重连 |
| `Transport/BluetoothPortResolver.cs` | 通过 WMI 找蓝牙虚拟串口、匹配 MAC、给端口排序 |
| `Providers/Aida64Providers.cs` | AIDA64 共享内存 / 注册表温度源、CPU / GPU 传感器识别与推荐 |
| `Models/FanCurve.cs` | 曲线、槽位、挡位、库模型、v3 数据、协议序列化 |
| `Models/FanSpec.cs` | 风扇规格与唯一的 RPM ↔ 占空比换算 |
| `Models/Schedule.cs` / `Services/ScheduleService.cs` | 时间表条目、活动窗口、下一次生效 |
| `Models/SmartControl.cs` / `Services/SmartControlService.cs` | 温控算法、策略、学习偏移、升降速限制 |
| `Models/NoiseCalibration.cs` / `Services/NoiseCalibrationService.cs` | WASAPI 麦克风采样与噪音曲线 |
| `Services/CurveLibraryStore.cs` | `profiles.json` v1→v2→v3→v4 迁移、备份、读写 |
| `Services/InfrastructureServices.cs` | `config.json`、设置、单实例、开机启动 |
| `Services/ScheduledTaskHelper.cs` | 计划任务创建 / 检查 / COM 释放 |
| `Controls/` | 曲线编辑器、风速条、噪音图、Sparkline、通知浮层、拖动浮层、使用说明抽屉 |
| `Themes/` | 深 / 浅主题、Fluent 控件、细滚动条 |

固件只有一个核心源文件 `firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`，包含 NVS 配置、PWM、按键、OLED、5 点曲线、动态槽位、Phase 1 帧、ACK/NAK 和 5 Hz `#RPM`。行为要点见 [`firmware/README.md`](firmware/README.md)。

## 6. 从源码构建

### 电脑端

要求 .NET 9 SDK。正常结果应为 **0 警告、0 错误**。

```bash
dotnet build CoolerMonitor.csproj -c Release
```

发布给其他人用的自包含单文件（约 76 MB，目标机不需要装 .NET）。**Release 附件只用这一版**：

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish-standalone
```

产物是 `publish-standalone/CoolerMonitor.exe`。

本机自用、或者目标机已经装了 .NET 时，可以发框架依赖版（约 3.6 MB，不能开单文件压缩）。这个版本**不随 Release 发布**：

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained false \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -o publish
```

### 自测

自测直接引用电脑端的 Release 产物，所以要先构建主工程再跑；全部通过时输出 `ALL PASS`。

```bash
dotnet build CoolerMonitor.csproj -c Release
dotnet run --project tests/pc-selftest -c Release
dotnet run --project tests/schedule-selftest -c Release
```

`pc-selftest` 不连接设备、不写配置；加 `gui` 参数会真实创建主窗口，渲染几个页面并保存截图。

### 固件

- Arduino core：`esp32:esp32` 2.x（实测 2.0.17）；FQBN `esp32:esp32:esp32`；库：Adafruit GFX / SSD1306 / BusIO
- 刷写用 esptool 5.x、波特率 115200，四区写入：bootloader `0x1000`、partitions `0x8000`、boot_app0 `0xe000`、app `0x10000`
- **不要日常 `erase_flash`**：会清 NVS 配置，可能影响蓝牙配对
- 刷写会复位 ESP32，电脑端会自动重连；重连前风扇可能短暂落到离线风速 30%

完整的编译与刷写命令见 [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) 第 8 节。

## 7. 配置与数据

| 内容 | 位置 |
|---|---|
| 曲线库 / 槽位 / 时间表 / 智能调节设置 | `%AppData%\CoolerMonitor\profiles.json`（v4） |
| 程序设置、端口、主题、噪音参数 | `%AppData%\CoolerMonitor\config.json` |
| 噪音校准结果 | `%AppData%\CoolerMonitor\noise-calibration.json` |
| 曲线库迁移备份 | `profiles.v1.bak.json`、`profiles.v2.bak.json`、`profiles.v3.bak.json` |

`profiles.json` 当前为 **v4**：曲线节点和挡位存 `DutyPercent`，转速是派生值，另含按基础的学习状态与稳定 Id。不要手工改版本号——迁移逻辑只向前。

## 8. 协议与控制优先级

### 连接

- 电脑端先发 ASCII `#HELLO`。
- 设备回 `#HELLO 4` 后切换到 Phase 1 二进制帧（协议 v4）。设备回旧版本时电脑端提示「固件过旧」，不发任何命令。
- 帧格式：`A5 5A | ver=1 | type | seq | len(u16 LE) | payload | CRC16-CCITT(LE)`。
- payload 目前仍是 ASCII 行；全二进制 payload 是可选项，尚未实现。
- 配置类命令等待 ACK/NAK：500 ms 超时、重试 3 次；温度、心跳、查询不等待。
- 设备的 ACK/NAK payload 回显**命令的 seq**；帧头里的 seq 是设备自己的发送序号。

### 控制权

优先级从高到低：

1. **时间表生效** —— 决定此刻用哪个基础、开不开智能
2. **智能调节** —— 在基础上修正风速
3. **手动 / 槽位 / 挡位** —— 只定起点

时间表生效期间，智能调节显示“已暂停（时间表生效）”；时段结束后自动恢复智能或基础曲线。删除槽位之后会补发 `#MODE`，保证当前运行槽位不越界。

## 9. 开发指南

### 推荐读取顺序

按这个顺序读，别一上来就翻几千行的 `MainWindow.xaml.cs`：

1. **本 README**：范围、目录、禁忌。
2. **[`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) 第 1、2、3、6、7、10 节**：当前行为、协议、断链 / 离线、NVS、电脑端状态。
3. **[`Transport/CoolerSerialClient.cs`](Transport/CoolerSerialClient.cs)**：先弄懂连接、`#HELLO`、二进制帧、CRC、ACK/NAK 和重连。
4. **[`MainWindow.xaml.cs`](MainWindow.xaml.cs)**：重点看 `UpdateDeviceState`、`UpdateSyncBadge`、`UpdateSmartUi`、`UpdateScheduleUi`、`FlushAutoSyncSlotsAsync`、`SendSlotsAsync`、`ApplyPendingModeAfterSlotsAsync`。
5. **[`Models/FanCurve.cs`](Models/FanCurve.cs) + [`Models/FanSpec.cs`](Models/FanSpec.cs)**：曲线 / 槽位 / 挡位模型，以及唯一的 RPM 换算。
6. **[`Services/CurveLibraryStore.cs`](Services/CurveLibraryStore.cs) + [`Services/ScheduleService.cs`](Services/ScheduleService.cs) + [`Services/SmartControlService.cs`](Services/SmartControlService.cs)**：持久化、时间表、智能算法。
7. **[`firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`](firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino)**：设备侧控制、帧解析、OLED、按键。
8. 最后再看 `Controls/` 和 `Themes/`，这两块主要是表现层。

只想改 UI：先看 `MainWindow.xaml` 里对应页面和 `Themes/Controls.xaml`。
只想改协议：只看 `CoolerSerialClient.cs` 和固件的帧解析 / 发送段。
只想改曲线：看 `Models/FanCurve.cs`、`Controls/FanCurveEditor.cs` 和 `CurveLibraryStore.cs`。

### 注意事项

1. **先看 Git 状态和标签**，别直接改已部署的 exe——改源码、重新发布、核对之后才替换。
2. 电脑端和固件分开提交，提交信息写明是哪一端；协议改动必须两端一起改，并在发布记录里写清楚。
3. 不要随意覆盖 `%AppData%\CoolerMonitor`，曲线和时间表都在那里。
4. 曲线库只做向前迁移：改结构要新增版本和迁移，不要改旧版本的迁移语义。
5. 删除槽位是两次点击确认；删除后会自动补 `#MODE`，不要绕过。
6. 时间表最多 **32 条**；时段重叠时选最近开始的那个。
7. 智能调节与时间表的优先级不要反转。改控制权逻辑时，同步改 `UpdateSyncBadge` 和智能状态文案。
8. 转速没有 tach 实测，只是线性估算，不要当成真实转速。
9. app0 只剩约 158 KiB；app1 / SPIFFS 是独立分区，不能直接当代码空间用。
10. AIDA64 必须运行并开启共享内存或注册表写入，否则没有有效温度，程序不会正常下发。
11. 换电脑要重新配蓝牙；COM 号可能变化，程序按 MAC 重新解析。
12. 日常升级不要 `erase_flash`；刷写会复位设备，重连前短暂降速是正常现象。

## 10. 快速排障

| 现象 | 先检查 |
|---|---|
| 徽标停在「检测中 / 等待握手」，日志出现「握手超时」 | 两种可能：散热器里不是本仓库固件（专栏原版程序不应答握手），按 4.2 刷固件；固件没问题，就是蓝牙建链后的首包丢了，断开再重连一次 |
| 徽标显示「固件过旧」 | 固件协议版本不在 v3–v4，按 4.2 重新刷写 |
| 启动后停在「未连接」，连接说明写着「自动连接已关闭」 | 「设置」页运行偏好里的 **启动时自动连接散热器** 被关了，打开即可。v3.3.11 之前的版本没有这个开关，只能手动把 `%AppData%\CoolerMonitor\config.json` 里的 `AutoConnectOnStart` 改成 `true` |
| 提示「未找到目标散热器端口」 | 蓝牙是否配对、设备是否上电、「设备管理器 → 端口」里有没有它的 COM 口（见 4.3） |
| 自动连到了别的设备 | 在下拉框里手动选名字带「压风式散热器」的 COM 口，再点「连接」 |
| 没有温度，状态栏提示 AIDA64 | AIDA64 是否运行、共享内存或注册表输出是否开启（见 4.4） |
| GPU 一栏只有「独显休眠中」 | AIDA64 没有报出 GPU 温度，到「设置」里重选 GPU 传感器（见 4.6） |
| 风扇突然 30% | 电脑断开或程序退出后的离线风速，约 3 秒后生效 |
| 刷写失败 | 关闭串口监视器，用 esptool 5.x、115200、四区命令 |
| 曲线不同步 | 看 `#SLOTS` 是否 ACK，再点「同步到设备」或重新连接 |
| 时间表没生效 | 是否启用、当前星期 / 时段是否匹配、是否超过 32 条、设备是否在线 |
| 噪音校准失败 | Windows 麦克风隐私权限、设备是否被别的程序独占、是否选对麦克风 |

更细的排障与日志读法，见 [`docs/AI指南.md`](docs/AI指南.md) 第 4、5 节（人和 AI 都能按它一步步查）。

## 11. 已知限制

- 没有 tach 实测转速，只有线性估算。
- app1 不承载 OTA，目前没有 OTA 更新流程。
- SPIFFS 未使用。
- 全二进制 payload 未实现，当前是「二进制帧 + ASCII payload」。
- 没有安装器与自动更新，升级方式是替换单文件 exe。
- 尚未做 24–72 小时长跑，时间表边界也只覆盖了常见组合。
- 只支持 Windows 10 / 11 x64；没有 Linux 或 macOS 版本。

## 12. 让 AI 助手带你装

如果你不想一步步对照文档，可以让 AI 助手（Claude Code、Codex、Cline 或本地模型）全程带你。仓库里为此准备了三份材料：

| 文件 | 给 AI 的用途 |
|---|---|
| [`AGENTS.md`](AGENTS.md) | 进仓库先读的入口：项目是什么、构建与自测命令、硬约束与红线 |
| [`docs/AI指南.md`](docs/AI指南.md) | 安装手册：逐步流程（每步写清“成功后应该看到什么、失败先查什么”）、**日志怎么读**、故障判断表、不许做的事 |
| [`docs/使用指南.md`](docs/使用指南.md) | 人机共用的使用说明，AI 也读这份来给你讲界面 |
| [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) | 设备行为的权威表，AI 判断状态时以它为准 |

把下面这段直接粘贴给 AI 即可：

```text
请先读 https://github.com/AmadeusMakiseKurisu/CoolerMonitor 的 AGENTS.md 和 docs/AI指南.md，
然后按里面的流程带我装好这个压风式散热器：
- 我的情况：<已刷/未刷固件>，Windows <版本>，<已装/未装 AIDA64>
- 每一步只让我做一件事，并告诉我做完应该看到什么
- 出问题时按 docs/AI指南.md 第 4、5 节判断，不要猜
```

AI 判断故障靠日志。日志在程序左侧的「日志」页：每行是 `[时间] [级别] 内容`，最多保留 120 条，程序退出后不保留。把出问题前后的一段内容复制给 AI，再附上顶部徽标、卡片徽标的文字，以及散热器屏幕上 `Mode:` / `Fan:` 两行的内容，它给出的判断会准得多。

## 13. 致谢

- B 站 UP 主 [究物研社](https://space.bilibili.com/376404862)：[压风式散热器制作视频](https://www.bilibili.com/video/BV1Lr421M7u2) 与 [《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704)。硬件方案、调速模块的引脚定义和最早的固件骨架都来自这套教程；`firmware/` 与电脑端是在此基础上的重新实现。
- [Payton9000/Hardware-Monitor](https://github.com/Payton9000/Hardware-Monitor)（GPL-3.0）：本项目之前使用的电脑端由它修改而来，本仓库的电脑端是其后的 .NET 9 + WPF 重新实现。
- [TIANLI0/THRM](https://github.com/TIANLI0/THRM)：设计散热器联动功能时的参考。

## 14. 许可证

[MIT](LICENSE)。AIDA64 是 FinalWire 的商业软件，需自行安装并开启共享内存或注册表输出；本项目只读取它写出的温度数据，与 FinalWire 无关联。

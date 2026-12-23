# Forced-Air Cooler · CoolerMonitor

English · [中文](README.md)

> A cooling controller made of a “PC + ESP32” pair. The PC app reads CPU / GPU temperatures from AIDA64 and pushes them to the ESP32 over Bluetooth; the ESP32 drives the fan from a 5-point “temperature → fan speed” curve and shows the current state on an OLED. This repository holds the complete Windows desktop app and the matching firmware.

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4.svg)](#3-hardware)
[![.NET](https://img.shields.io/badge/.NET-9-512BD4.svg)](#6-building-from-source)
[![Release](https://img.shields.io/badge/release-v3.3.11-brightgreen.svg)](https://github.com/AmadeusMakiseKurisu/CoolerMonitor/releases)

**This project is the software half of a Bilibili DIY build**: video [《笔记本目前最有效的散热器【压风式】》](https://www.bilibili.com/video/BV1Lr421M7u2) (in Chinese; creator [究物研社](https://space.bilibili.com/376404862)) · article [《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704) (in Chinese).
**Only the two builds in the article that include an ESP32 speed-control module (the acrylic auto-speed build and the 3D-printed auto-speed build) need this repository**; the other three use manual voltage control, have no ESP32, and need no software at all. For the case, materials, soldering, and wiring, see the video and the article — this repository only covers the software.

<p align="center">
  <img width="780" alt="Monitor page: temperature cards, Bluetooth connection status, mode and fan speed bar" src="docs/images/monitor-connected.png">
</p>

Current version: PC app `v3.3.11`, firmware `v3.3.5`; both speak protocol v4 and **must be used together**. For what changed in each release see the [release notes](docs/发布记录.md) (in Chinese).

## Table of Contents

- [1. Origin and Scope](#1-origin-and-scope)
- [2. What It Does](#2-what-it-does)
- [3. Hardware](#3-hardware)
- [4. Deployment Guide](#4-deployment-guide)
- [5. Repository Layout](#5-repository-layout)
- [6. Building from Source](#6-building-from-source)
- [7. Configuration and Data](#7-configuration-and-data)
- [8. Protocol and Control Priority](#8-protocol-and-control-priority)
- [9. Development Guide](#9-development-guide)
- [10. Quick Troubleshooting](#10-quick-troubleshooting)
- [11. Known Limitations](#11-known-limitations)
- [12. AI-Assisted Setup](#12-ai-assisted-setup)
- [13. Acknowledgements](#13-acknowledgements)
- [14. License](#14-license)

---

## 1. Origin and Scope

This project is not an original design. It turns the “forced-air cooler” DIY tutorial published by the Bilibili creator [究物研社](https://space.bilibili.com/376404862) into software that can be maintained long term — ESP32 firmware plus a Windows PC app — replacing the original programs bundled with the article.

- 🎬 Video: [《笔记本目前最有效的散热器【压风式】，仅需30元就能自制》](https://www.bilibili.com/video/BV1Lr421M7u2) (in Chinese)
- 📄 Article: [《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704) (in Chinese)

The article describes five builds; only the two with an ESP32 speed-control module use this repository:

| Build in the article | Needs this repository? | What is used |
|---|---|---|
| Acrylic · auto speed control | ✅ | PC app + firmware |
| 3D-printed · auto speed control | ✅ | PC app + firmware |
| The other three (manual voltage control) | ❌ | No ESP32, no software needed |

Before you start, confirm three things — if any one of them does not hold, do not go any further:

1. You have a model **with an ESP32 speed-control module**, not the manual knob or potentiometer version;
2. The cooler is already built per the article and powers up properly, with the fan and the screen both on;
3. Your PC runs Windows 10 / 11 x64 and can install AIDA64.

**The firmware and the PC app must be used together.** The original ESP32 sketch in the article speaks a different protocol and will not connect to either side of this repository — firmware built from the original sketch, connected to this PC app, stays at 「等待握手」 (Waiting for handshake) forever and never pushes temperatures.

## 2. What It Does

```mermaid
flowchart LR
  A["AIDA64<br/>shared memory / registry"] --> B["CoolerMonitor PC app<br/>WPF · .NET 9"]
  B -- "Bluetooth SPP · protocol v4" --> C["ESP32 firmware"]
  C --> D["Fan PWM<br/>GPIO5 · 25 kHz"]
  C --> E["OLED 128×64"]
  C --> F["5 physical buttons"]
```

**Temperatures and connection**
The PC app reads CPU / GPU temperatures from AIDA64 and pushes them at a configurable interval; it detects the Bluetooth virtual COM port automatically, reconnects by itself after a drop, and can also pause pushing on purpose (the fan holds its current speed while the PC keeps monitoring temperatures).

**Speed control**
Fan noise depends on fan speed, and fan speed is decided by the “temperature → speed” curve. The app includes a curve editor (5 points, drag or type values), can store several slots (SLOT) on the cooler for instant switching, and can also hold spare gears (GEAR). Manual mode lets you drag straight to the speed you want.

**Automation**
Smart control (SmartControl) starts from the current base and corrects fan speed toward a target temperature, with hysteresis, spike filtering, ramp-rate limits, and a long-term learned offset; schedules switch slots or gears automatically by weekday + time window and can be combined with a Smart on/off; noise calibration uses a microphone to find the fan's noise knee, which becomes the speed ceiling for the “quiet first” policy.

**Device side**
The ESP32 keeps five physical buttons (fan speed ±, schedule, smart, mode), so it can switch modes and adjust fan speed without a PC; the OLED shows mode, fan speed, and estimated RPM in real time. If the PC drops, the device falls back to the offline fan speed instead of suddenly stopping.

Core principles:

- Speed control works in **duty cycle** only. RPM is a reference value estimated as `duty × 3900 / 100`, not a measurement.
- Curves and gears are both edited in percent; RPM is only a secondary readout.
- Speed increases take effect immediately; speed decreases are limited to 2% per second on both sides so the fan never jumps.
- The full curve library, schedules, and calibration results live only on the PC; the cooler itself stores just its current slot table.

## 3. Hardware

| Item | Spec |
|---|---|
| Chip | ESP32-D0WD-V3 rev 3.1, dual-core 240 MHz, 40 MHz crystal |
| Flash | 4 MB, 3.3 V |
| USB flashing | CP210x (USB-to-serial); the port number is whatever Device Manager reports |
| Bluetooth | Classic SPP, device name `压风式散热器`; the port in use is the Bluetooth virtual COM port Windows assigns after pairing, resolved automatically by MAC; Wi-Fi is not enabled |
| PWM | GPIO5, LEDC channel 0, 8-bit, 25 kHz by default (range 400–40,000 Hz) |
| Buttons | GPIO12–16, internal pull-down, active high, 50 ms debounce, 500 ms long press |
| OLED | SSD1306 128×64, I2C 0x3C; Wire defaults to SDA GPIO21 / SCL GPIO22 |
| Fan | BFB1012SHA01, 75 mm 4-wire PWM; tach not connected, RPM is estimated |

The physical order of the buttons is 「风速− | 风速+ | 时间表 | 智能 | 模式」 (fan speed− | fan speed+ | schedule | smart | mode):

- **GPIO12 · Mode**: cycles through 「槽位 1 → … → 手动」 (slot 1 → … → manual); long press turns the OLED on/off
- **GPIO13 · Smart**: toggles smart control; while a schedule has taken over, toggles smart for the current time window, and a long press saves it into that window
- **GPIO14 · Schedule**: short press enters or leaves the current window's takeover; long press turns the schedule master switch on/off
- **GPIO15 · Fan speed+**: short press enters manual preview, +5 per press while previewing; long press goes straight to 100%
- **GPIO16 · Fan speed−**: short press enters manual preview, −5 per press while previewing; long press goes straight to 0%

Flash partitions (default 4 MB scheme):

| Partition | Size |
|---|---|
| NVS | 20 KB |
| otadata | 8 KB |
| app0 | 1.25 MB |
| app1 (OTA reserved) | 1.25 MB |
| SPIFFS | 1.375 MB |
| coredump | 64 KB |

The current firmware (v3.3.5) occupies `1,148,912 / 1,310,720 B` of app0 (87.6%), leaving `161,808 B` (about 158 KiB); static RAM occupies `42,156 / 327,680 B` (12.9%). app1 and SPIFFS are free but are not contiguous code space for app0, so evaluate Flash usage before adding features.

## 4. Deployment Guide

This assumes the cooler is already built per the article and powers up. The order is: flash the firmware → pair over Bluetooth → install AIDA64 → install the PC app.

### 4.1 Firmware and PC App Go Together

The PC app in this repository is only compatible with the firmware under `firmware/`. The original ESP32 sketch bundled with the article, and the PC app written for it, use a different protocol and cannot be mixed with either side of this repository.

**This repository does not ship a prebuilt firmware `.bin`.** The firmware is a single source file; build and flash it yourself per 4.2 — which also keeps you from ending up with an old firmware that does not match the current PC app.

### 4.2 Flashing the Firmware with Arduino

1. Install the Arduino IDE, then install **esp32 by Espressif Systems** from the Boards Manager, version **2.x** (2.0.17 tested).
2. From the Library Manager install **Adafruit GFX Library** and **Adafruit SSD1306** (accept the prompt to also install Adafruit BusIO).
3. Connect the ESP32 with a USB cable, select the board **ESP32 Dev Module**, and pick its COM port.
4. Open `firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino` and click Upload.
5. The device reboots automatically after flashing: the OLED lights up and shows the two lines `Mode:` and `Fan:`; with no PC connected, `Mode:` reads `OFFLINE` and the fan runs at 30%.

A few easy pitfalls:

- **Keep 「工具 → Erase All Flash Before Sketch Upload」 (Tools → Erase All Flash Before Sketch Upload) set to Disabled.** Erasing wipes the curves, settings, and Bluetooth pairing stored on the device; for routine upgrades just upload, and all of it is preserved.
- Leave the board options at their defaults (Flash Size 4 MB, default partition scheme).
- The folder containing the `.ino` must be named `CoolerMonitorFirmware`; do not rename it. If compilation fails because the repository path contains Chinese characters, copy the whole folder to a plain ASCII path and open it there.
- Close the Arduino serial monitor before uploading, or the port is busy. If the upload fails, set Upload Speed to 115200 and retry, and swap in a USB cable that can actually carry data.
- A freshly flashed device is at factory settings: 3 slots QUIET / BALANCED / TURBO, offline fan speed 30%, PWM frequency 25 kHz.

### 4.3 Bluetooth Pairing

1. Power on the cooler. In Windows, open 「设置 → 蓝牙和其他设备 → 添加设备」 (Settings → Bluetooth & other devices → Add a device) and pair with **压风式散热器**.
2. After pairing, Windows assigns a serial port automatically and 「设备管理器 → 端口」 (Device Manager → Ports) gains a 「标准串行 over Bluetooth 链接 (COMx)」 (Standard Serial over Bluetooth link) entry.
3. If only an incoming port appears, or none at all: remove the pairing and pair again; if that still fails, add an outgoing port manually under 「更多蓝牙选项 → COM 端口」 (More Bluetooth options → COM port), choosing the cooler as the device.

The PC app picks the port automatically, in descending priority: the last connected device → Bluetooth serial ports whose name contains 「散热器 / Cooler / ESP32」 → other Bluetooth serial ports → ordinary USB serial ports. Bluetooth incoming ports rank last and are never auto-connected.

When other paired Bluetooth serial devices make it pick the wrong port, select the COM port named 「压风式散热器」 in the port dropdown on the main card, click 「连接」 (Connect), and the app remembers it from then on.

### 4.4 AIDA64

Temperature data comes only from AIDA64 — no other monitoring software is supported — so it must be installed, configured, and left running.

1. Install and open AIDA64 (commercial software; buy a license or start with the trial).
2. Open 「选项 → 外部程序」 (Preferences → External applications; some versions place it under 「硬件检测工具」 / Hardware monitoring) and tick 「启用共享内存」 (Enable shared memory); on older versions without that option, tick 「允许将监测数据写入注册表」 (Allow writing of sensor data to the registry). Enabling both is fine: the app reads shared memory first and falls back to the registry when that is unavailable.
3. Make AIDA64 start with Windows: under 「选项 → 常规」 (Preferences → General) tick run at startup and minimize to tray after launch (the wording differs slightly between versions).
4. Once AIDA64 closes, the app has no temperature source, and the cooler goes offline about 20 seconds later.

Back in the app, the 「监控」 (Monitor) page shows CPU / GPU temperatures once the link is up. If there are none, the status bar at the bottom of the window states the reason, e.g. 「未开启 AIDA64 共享内存」 (AIDA64 shared memory is not enabled).

### 4.5 PC App

1. Download `CoolerMonitor.exe` from [Releases](https://github.com/AmadeusMakiseKurisu/CoolerMonitor/releases). **Releases only offer the self-contained single-file build** (about 76 MB, runtime bundled in) — no install and no .NET required; put it in any folder and double-click. The binary is not code-signed, so the first run may trigger 「Windows 已保护你的电脑」 (Windows protected your PC); click 「更多信息 → 仍要运行」 (More info → Run anyway).
2. On launch the app scans serial ports and connects automatically (controlled by 「启动时自动连接散热器」 (auto-connect to the cooler on launch) under Runtime preferences on the 「设置」 (Settings) page; on by default). Once connected, the badge at the top-right of the main card reads **已同步** (Synced), and the OLED shows the CPU / GPU temperatures pushed from the PC.
3. If it does not connect: when the connection line reads 「自动连接已关闭」 (Auto-connect is off), turn on 「启动时自动连接散热器」 on the 「设置」 (Settings) page; otherwise select the port manually as described in 4.3 and click 「连接」 (Connect).
4. To start with Windows, use the in-app 「开机启动配置」 (Startup configuration) page, which offers 「插电计划任务」 (scheduled task on AC power) and 「普通自启开关」 (plain auto-start toggle).

First use: click **？** in the top-right corner of the window or press **F1** to open the built-in help; it jumps straight to the chapter for the current page. The same content can also be read directly in [`docs/使用指南.md`](docs/使用指南.md) (in Chinese).

### 4.6 Checking the Sensors

「设置 → CPU 传感器 / GPU 传感器」 (Settings → CPU sensor / GPU sensor) decides which two temperatures are pushed to the cooler. The app picks them automatically (CPU: Package first, then Die / CCD; GPU: Diode first, then Hot Spot), but after changing computers it is worth confirming:

- Dual-GPU laptops: make sure the GPU entry is the discrete GPU.
- If the GPU dropdown only offers 「独显休眠中」 (Discrete GPU sleeping): AIDA64 currently reports no GPU temperature. If the discrete GPU is running and it still says this, that card does not expose a temperature, and the cooler then regulates on CPU temperature alone.
- To push temperatures harder, pick Hot Spot for GPU; for quieter operation, pick Diode.

### 4.7 Compatibility

Tested only on the parts listed for the article's “auto speed control” builds: an ESP32 dev board (CP2102), a 0.96-inch 4-pin OLED, 5 buttons, and the fan the article recommends. Other board, display, and fan models are untested and not guaranteed to work.

## 5. Repository Layout

The PC app project sits at the repository root; firmware, self-tests, and docs each live in their own subdirectory:

```text
.
├── AGENTS.md                            Entry point for AI assistants (what this repo is, what may be changed, red lines)
├── README.md / README.en.md             This document (Chinese by default) and the English version
├── CoolerMonitor.csproj                 PC app project (WPF / .NET 9)
├── App.xaml / MainWindow.xaml           Application entry and main window
├── Controls/ Models/ Services/ Transport/ Providers/ Themes/ Resources/
├── firmware/                            ESP32 Arduino firmware
│   ├── CoolerMonitorFirmware/CoolerMonitorFirmware.ino   The single core source file
│   └── README.md                        Key points of the firmware's current behavior
├── tests/
│   ├── pc-selftest/                     PC self-test (pure-logic reflection + optional GUI smoke)
│   └── schedule-selftest/               Schedule self-test
├── docs/
│   ├── 固件说明_增强版.md                 Current behavior, protocol, build/flash, hardware facts
│   ├── 使用指南.md                        PC usage guide, also the content of the in-app help
│   ├── AI指南.md                         Install / use / troubleshoot manual for AI (incl. how to read logs)
│   ├── images/                          Images used in the usage guide
│   └── 发布记录.md                        What changed in each version
├── LICENSE
└── .gitignore / .gitattributes
```

Before 2026-12-10 the PC app and the firmware lived in two separate repositories; both histories are now merged into this repository:

| Tag | Meaning |
|---|---|
| `v3.0.0` – `v3.3.11` | PC app history (annotated tags) |
| `fw-v3.0.0` – `fw-v3.3.5` | Firmware history (annotated tags; renamed from `vX.Y.Z` with an `fw-` prefix when the histories were merged) |

From then on, release tags use `vX.Y.Z` and denote the state of the whole repository at that version. When only one side changes, the other side keeps its version number, as noted in the release notes.

Build outputs are not committed to Git: the PC app's `bin/`, `obj/`, `publish/`, `publish-standalone/`, and the firmware's `build/`, `*.bin`, `*.elf`, `*.map`.

### Key PC-side files

| Path | Purpose |
|---|---|
| `MainWindow.xaml` / `MainWindow.xaml.cs` | Single-window UI, page navigation, device-control orchestration, smart control, schedules, slot sync, noise calibration |
| `Transport/CoolerSerialClient.cs` | Serial / Bluetooth connection, handshake, binary frames, CRC, ACK/NAK, reconnection |
| `Transport/BluetoothPortResolver.cs` | Finds Bluetooth virtual COM ports via WMI, matches MAC addresses, ranks ports |
| `Providers/Aida64Providers.cs` | AIDA64 shared-memory / registry temperature sources, CPU / GPU sensor detection and recommendation |
| `Models/FanCurve.cs` | Curves, slots, gears, library model, v3 data, protocol serialization |
| `Models/FanSpec.cs` | Fan specs and the single RPM ↔ duty cycle conversion |
| `Models/Schedule.cs` / `Services/ScheduleService.cs` | Schedule entries, active windows, next activation |
| `Models/SmartControl.cs` / `Services/SmartControlService.cs` | Thermal control algorithm, policies, learned offsets, ramp limits |
| `Models/NoiseCalibration.cs` / `Services/NoiseCalibrationService.cs` | WASAPI microphone sampling and the noise curve |
| `Services/CurveLibraryStore.cs` | `profiles.json` v1→v2→v3→v4 migration, backups, read/write |
| `Services/InfrastructureServices.cs` | `config.json`, settings, single instance, run at startup |
| `Services/ScheduledTaskHelper.cs` | Scheduled task creation / checking / COM release |
| `Controls/` | Curve editor, fan speed bar, noise chart, sparkline, notification overlay, drag overlay, help drawer |
| `Themes/` | Dark / light themes, Fluent controls, thin scrollbars |

The firmware has a single core source file, `firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`, covering NVS configuration, PWM, buttons, OLED, the 5-point curve, dynamic slots, Phase 1 frames, ACK/NAK, and 5 Hz `#RPM`. For the key behaviors see [`firmware/README.md`](firmware/README.md) (in Chinese).

## 6. Building from Source

### PC app

Requires the .NET 9 SDK. A normal build reports **0 warnings, 0 errors**.

```bash
dotnet build CoolerMonitor.csproj -c Release
```

The self-contained single file you hand to other people (about 76 MB; the target machine needs no .NET). **This is the only build attached to Releases**:

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish-standalone
```

The output is `publish-standalone/CoolerMonitor.exe`.

For your own machine, or when the target machine already has .NET, you can publish the framework-dependent build (about 3.6 MB; single-file compression cannot be enabled). This build **is not published with Releases**:

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained false \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -o publish
```

### Self-tests

The self-tests reference the PC app's Release output directly, so build the main project first and then run them; on full success they print `ALL PASS`.

```bash
dotnet build CoolerMonitor.csproj -c Release
dotnet run --project tests/pc-selftest -c Release
dotnet run --project tests/schedule-selftest -c Release
```

`pc-selftest` does not connect to a device and does not write configuration; adding the `gui` argument really creates the main window, renders several pages, and saves screenshots.

### Firmware

- Arduino core: `esp32:esp32` 2.x (2.0.17 tested); FQBN `esp32:esp32:esp32`; libraries: Adafruit GFX / SSD1306 / BusIO
- Flashing uses esptool 5.x at 115200 baud, writing four regions: bootloader `0x1000`, partitions `0x8000`, boot_app0 `0xe000`, app `0x10000`
- **Do not run `erase_flash` in routine use**: it wipes NVS configuration and may affect the Bluetooth pairing
- Flashing resets the ESP32 and the PC app reconnects automatically; before it does, the fan may briefly drop to the 30% offline speed

For the full build and flash commands, see section 8 of [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) (in Chinese).

## 7. Configuration and Data

| Content | Location |
|---|---|
| Curve library / slots / schedules / smart control settings | `%AppData%\CoolerMonitor\profiles.json` (v4) |
| App settings, port, theme, noise parameters | `%AppData%\CoolerMonitor\config.json` |
| Noise calibration results | `%AppData%\CoolerMonitor\noise-calibration.json` |
| Curve library migration backups | `profiles.v1.bak.json`, `profiles.v2.bak.json`, `profiles.v3.bak.json` |

`profiles.json` is currently **v4**: curve points and gears store `DutyPercent`, RPM is a derived value, and the file also carries per-base learned state and stable Ids. Do not hand-edit the version number — migration only moves forward.

## 8. Protocol and Control Priority

### Connection

- The PC app sends the ASCII string `#HELLO` first.
- The device replies `#HELLO 4` and then switches to Phase 1 binary frames (protocol v4). If the device replies with an older version, the PC app reports 「固件过旧」 (Firmware too old) and sends no commands.
- Frame format: `A5 5A | ver=1 | type | seq | len(u16 LE) | payload | CRC16-CCITT(LE)`.
- The payload is still an ASCII line; a fully binary payload is optional and not implemented yet.
- Configuration commands wait for ACK/NAK: 500 ms timeout, 3 retries; temperature, heartbeat, and query messages do not wait.
- The device's ACK/NAK payload echoes the **command seq**; the seq in the frame header is the device's own send sequence number.

### Control authority

Priority, highest first:

1. **Schedule active** — decides which base is in use right now and whether smart is on
2. **Smart control** — corrects fan speed on top of the base
3. **Manual / slot / gear** — only sets the starting point

While a schedule is active, smart control shows 「已暂停（时间表生效）」 (Paused — schedule active); when the window ends, smart or the base curve is restored automatically. After a slot is deleted the app sends an extra `#MODE`, so the currently running slot cannot go out of range.

## 9. Development Guide

### Recommended reading order

Read in this order, and do not start by scrolling through the thousands of lines in `MainWindow.xaml.cs`:

1. **This README**: scope, layout, things to avoid.
2. **Sections 1, 2, 3, 6, 7, 10 of [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md)** (in Chinese): current behavior, protocol, link loss / offline, NVS, PC-side state.
3. **[`Transport/CoolerSerialClient.cs`](Transport/CoolerSerialClient.cs)**: get the connection, `#HELLO`, binary frames, CRC, ACK/NAK, and reconnection straight first.
4. **[`MainWindow.xaml.cs`](MainWindow.xaml.cs)**: focus on `UpdateDeviceState`, `UpdateSyncBadge`, `UpdateSmartUi`, `UpdateScheduleUi`, `FlushAutoSyncSlotsAsync`, `SendSlotsAsync`, `ApplyPendingModeAfterSlotsAsync`.
5. **[`Models/FanCurve.cs`](Models/FanCurve.cs) + [`Models/FanSpec.cs`](Models/FanSpec.cs)**: curve / slot / gear models and the single RPM conversion.
6. **[`Services/CurveLibraryStore.cs`](Services/CurveLibraryStore.cs) + [`Services/ScheduleService.cs`](Services/ScheduleService.cs) + [`Services/SmartControlService.cs`](Services/SmartControlService.cs)**: persistence, schedules, the smart algorithm.
7. **[`firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino`](firmware/CoolerMonitorFirmware/CoolerMonitorFirmware.ino)**: device-side control, frame parsing, OLED, buttons.
8. Look at `Controls/` and `Themes/` last; both are mostly presentation.

Only want to change the UI: start with the relevant page in `MainWindow.xaml` and `Themes/Controls.xaml`.
Only want to change the protocol: only look at `CoolerSerialClient.cs` and the frame parsing / sending part of the firmware.
Only want to change curves: look at `Models/FanCurve.cs`, `Controls/FanCurveEditor.cs`, and `CurveLibraryStore.cs`.

### Things to watch out for

1. **Check Git status and tags first**; do not edit the deployed exe directly — change the source, republish, verify, and only then replace it.
2. Commit the PC app and the firmware separately, and state in the commit message which side is touched; protocol changes must land on both sides together and be spelled out in the release notes.
3. Do not overwrite `%AppData%\CoolerMonitor` casually; the curves and schedules live there.
4. The curve library only migrates forward: structural changes need a new version and a migration, and the semantics of old migrations must not be changed.
5. Deleting a slot takes two clicks to confirm; afterwards the extra `#MODE` is sent automatically — do not bypass it.
6. A schedule holds at most **32 entries**; when windows overlap, the most recently started one wins.
7. Do not invert the priority of smart control and schedules. When you change the control-authority logic, update `UpdateSyncBadge` and the smart status text at the same time.
8. RPM has no tach measurement, it is only a linear estimate — do not treat it as real speed.
9. app0 has only about 158 KiB left; app1 / SPIFFS are separate partitions and cannot be used as code space directly.
10. AIDA64 must be running with shared memory or registry output enabled, otherwise there are no valid temperatures and the app will not push normally.
11. A new PC needs the Bluetooth pairing redone; the COM number may change, and the app re-resolves it by MAC.
12. Do not `erase_flash` for routine upgrades; flashing resets the device, and a brief slowdown before reconnection is normal.

## 10. Quick Troubleshooting

| Symptom | Check first |
|---|---|
| The badge stays at 「检测中 / 等待握手」 (Detecting / Waiting for handshake) and the log shows 「握手超时」 (Handshake timed out) | Two possibilities: the cooler is not running this repository's firmware (the article's original sketch does not answer the handshake) — flash per 4.2; or the firmware is fine and the first packet after the Bluetooth link came up was lost — disconnect and reconnect once |
| The badge shows 「固件过旧」 (Firmware too old) | The firmware protocol version is outside v3–v4; reflash per 4.2 |
| After launch it stays at 「未连接」 (Not connected) and the connection line reads 「自动连接已关闭」 (Auto-connect is off) | 「启动时自动连接散热器」 (auto-connect on launch) under Runtime preferences on the 「设置」 (Settings) page is turned off — turn it on. Versions before v3.3.11 have no such switch; there the only way is to set `AutoConnectOnStart` to `true` by hand in `%AppData%\CoolerMonitor\config.json` |
| 「未找到目标散热器端口」 (Target cooler port not found) | Is Bluetooth paired, is the device powered, and does 「设备管理器 → 端口」 (Device Manager → Ports) list its COM port (see 4.3) |
| It auto-connected to another device | Select the COM port whose name contains 「压风式散热器」 in the dropdown, then click 「连接」 (Connect) |
| No temperatures, and the status bar mentions AIDA64 | Is AIDA64 running, and are shared memory or registry output enabled (see 4.4) |
| The GPU entry only offers 「独显休眠中」 (Discrete GPU sleeping) | AIDA64 reports no GPU temperature; reselect the GPU sensor under 「设置」 (Settings) (see 4.6) |
| The fan suddenly drops to 30% | That is the offline speed after the PC disconnects or the app exits; it applies about 3 seconds later |
| Flashing fails | Close the serial monitor, use esptool 5.x at 115200, and the four-region command |
| Curves are out of sync | Check whether `#SLOTS` is ACKed, then click 「同步到设备」 (Sync to device) or reconnect |
| The schedule does not take effect | Is it enabled, does the current weekday / window match, is it over the 32-entry limit, and is the device online |
| Noise calibration fails | Windows microphone privacy permission, whether the device is held exclusively by another program, and whether the right microphone is selected |

For deeper troubleshooting and how to read the logs, see sections 4 and 5 of [`docs/AI指南.md`](docs/AI指南.md) (in Chinese) — humans and AI can both follow it step by step.

## 11. Known Limitations

- No tach-measured RPM, only a linear estimate.
- app1 does not carry OTA; there is no OTA update flow today.
- SPIFFS is unused.
- Fully binary payloads are not implemented; today it is “binary frames + ASCII payload”.
- No installer and no auto-updater; upgrading means replacing the single-file exe.
- No 24–72 hour soak test yet, and schedule boundaries only cover the common combinations.
- Windows 10 / 11 x64 only; there is no Linux or macOS version.

## 12. AI-Assisted Setup

If you would rather not work through the docs step by step, let an AI assistant (Claude Code, Codex, Cline, or a local model) guide you the whole way. The repository ships three pieces of material for this:

| File | What it is for the AI |
|---|---|
| [`AGENTS.md`](AGENTS.md) (in Chinese) | The entry point to read first: what the project is, build and self-test commands, hard constraints and red lines |
| [`docs/AI指南.md`](docs/AI指南.md) (in Chinese) | The installation manual: step-by-step flow (each step says what you should see on success and what to check first on failure), **how to read the logs**, a fault-diagnosis table, and a list of things not to do |
| [`docs/使用指南.md`](docs/使用指南.md) (in Chinese) | The usage guide shared by humans and AI; the AI reads this one too when explaining the UI |
| [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) (in Chinese) | The authoritative table of device behavior; the AI treats it as the source of truth when judging state |

Just paste the following to the AI:

```text
Please read AGENTS.md and docs/AI指南.md (in Chinese) at https://github.com/AmadeusMakiseKurisu/CoolerMonitor first,
then walk me through setting up this forced-air cooler following the process described there:
- My situation: <firmware flashed / not flashed>, Windows <version>, <AIDA64 installed / not installed>
- Have me do one thing at a time, and tell me what I should see when it is done
- When something goes wrong, diagnose per sections 4 and 5 of docs/AI指南.md; do not guess
```

AI diagnoses faults from the logs. The log lives on the 「日志」 (Log) page on the left side of the app: each line is `[时间] [级别] 内容` (time, level, message, in that order), at most 120 entries are kept, and nothing survives an app exit. Copy the stretch of entries around the problem to the AI, add the text of the top badge and the card badge, plus the `Mode:` / `Fan:` lines from the cooler's screen, and its diagnosis will be far more accurate.

## 13. Acknowledgements

- Bilibili creator [究物研社](https://space.bilibili.com/376404862): the [forced-air cooler build video](https://www.bilibili.com/video/BV1Lr421M7u2) (in Chinese) and [《DIY压风式散热器组装说明》](https://www.bilibili.com/read/cv36613704) (in Chinese). The hardware design, the pin definitions of the speed-control module, and the earliest firmware skeleton all come from that tutorial; `firmware/` and the PC app are reimplementations built on top of it.
- [Payton9000/Hardware-Monitor](https://github.com/Payton9000/Hardware-Monitor) (GPL-3.0): the PC app this project used previously was modified from it, and this repository's PC app is the later .NET 9 + WPF reimplementation.
- [TIANLI0/THRM](https://github.com/TIANLI0/THRM): a reference when designing the cooler interlock features.

## 14. License

[MIT](LICENSE). AIDA64 is commercial software from FinalWire; you must install it yourself and enable shared memory or registry output. This project only reads the temperature data AIDA64 publishes and is not affiliated with FinalWire.

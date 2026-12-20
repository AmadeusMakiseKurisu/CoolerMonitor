# CoolerMonitor Firmware

ESP32 Arduino 固件（Phase 1）：5 点曲线、动态槽位、手动挡位、PWM、OLED、实体按键、NVS、二进制帧 + ACK/NAK、5 Hz `#RPM`。

完整项目说明、读取顺序、硬件与构建方式见仓库根目录的 [`../README.md`](../README.md)。

当前版本：`v3.3.5`（固件行为 v3.3.5 / 协议 v4，标签 `fw-v3.3.5`）；需要搭配电脑端 **v3.3.5 或更高**（v3.3.6/v3.3.7 为 PC 单独发布，固件与协议不变）。
`fw-v3.0.0`–`fw-v3.3.5` 为注释标签（合并进本仓库前原名 `vX.Y.Z`）。刷写会复位 ESP32。

## 当前行为要点

> 逐版本改动见 [`../docs/发布记录.md`](../docs/发布记录.md)，完整行为以 [`../docs/固件说明_增强版.md`](../docs/固件说明_增强版.md) 为准。

### 按键（GPIO）

物理顺序 `风速− / 风速+ / 时间表 / 智能 / 模式` → GPIO16 / 15 / 14 / 13 / 12；内部下拉，50 ms 消抖、500 ms 长按。

| 键 | 短按 | 长按 |
|---|---|---|
| 风速− 16 | 进手动预览；预览中再按 −5 | 立即 0%（关闭智能） |
| 风速+ 15 | 进手动预览；预览中再按 +5 | 立即 100%（关闭智能） |
| 时间表 14 | 请求切换当前时段接管（进入/退出+让出） | 请求切换全局 `ScheduleMasterEnabled` |
| 智能 13 | 无 SCHED：请求切全局智能；SCHED 中：请求切当前时段 ssmart | 仅 SCHED 中：请求保存当前 ssmart |
| 模式 12 | 基础循环（槽位 1→…→N→手动→1） | OLED 开关（并上报 `oled=`） |

- 预览中只接受风速 +/− 和风速长按；模式/智能/时间表/OLED 键忽略。
- SCHED 接管中风速短按/长按、模式短按屏蔽，先按时间表键短按退出。
- 校准中所有键忽略（OLED 强制点亮）。
- 离线（满 20 秒无电脑联系）时智能键、模式短按、时间表键失效；风速键仍可预览/长按。

### 手动预览（5 秒）

- 第一下风速短按只进预览：`Mode: MANUAL`、Fan 行星标 250 ms 闪烁；不改基础、不改 PWM 输出。
- 起点：自由手动（`isManualMode() && gearNo == 0 && direct == 0 && pcOnline()`）取 `cfg.manualDuty`；
  其余（槽位/挡位/智能接管/时间表接管/离线或暂停保持）取切换瞬间的实际输出（暂停/离线即冻结值）。
- 预览中 +/− 只改暂存值，按 5 的倍数对齐（74 第一下 + → 75，再按 → 80），每次按键重置 5 秒。
- 5 秒无修改：回原模式；有修改：提交为手动基础（`mode=M`、`man=暂存值`、`gear=0`、`src=k`），
  智能开着时保留智能；离线提交同时置 `offlineManual`。
- 风速长按（除校准、SCHED 外）：立即 0/100 并关闭智能（本地退出直控 + `kact=smart_off` 请求电脑持久化）。
- 校准开始时若预览已修改：先提交手动基础，再让校准接管。

### OLED 与 Mode 行

- 布局：`Mode:` / 空行 / `Fan: … *` / `CPU: … GPU: …` / 空行 / `hi~`；无 `Frequency:` 行。
- 左下角 9×9：蓝牙 x=0..8、时间表时钟 x=9..17，y=54..62。
- 时钟只按电脑下发的 `sstate` 画：`off` 不画、`idle` 轮廓、`active` 实心、`yielded` 轮廓+暂停条；
  离线/暂停不画（3 秒防抖窗口内冻结在断开那一刻），预览保留；校准按 `yielded` 画。
- Mode 行判定顺序（v3.3.5）：链路不在 → `offlineManual ? MANUAL : OFFLINE`；离线（含暂停）后被按键转过 →
  `MANUAL`；暂停推送 → `PAUSE`；20 秒无联系 → `OFFLINE`；校准 `CALIB`/`AMBIENT`；预览 `MANUAL`（带星标）；
  SCHED 目标；其余基础。
- 蓝牙图标条件 `pcOnlineForDisplay() || pcPaused`：在线（或防抖窗口内冻结快照）才画；20 秒超时与 3 秒断链都不画，
  明确暂停时保留。
- 校准进入强制点亮；结束后由电脑重新下发 `#OLED`；断开/未连接强制点亮（`displayOfflineForceOn`，不改 `displayOn`）。

### 协议 v4

- 握手 `#HELLO 4`；二进制帧 `FRAME_VER=1` 不变；payload 仍为 ASCII 行。
- `#STATE` 字段：`mode/duty` + `man/gear/smart/sched/ssmart/cal/src`（v3）+ `paused`/`oled`/`smaster`/`sstate`；
  请求窗口（2 秒，每 250 ms 重发）内追加 `kact=<动作> kseq=<序号>`。
- `kseq` 本次上电内单调递增，电脑必须按它去重；3 秒防抖窗口内重连也沿用同一序号。
- 电脑→设备新增 `#PAUSE 0/1`、`#OLED 0/1`、`#SSTATE <off|idle|active|yielded> [0|1]`；
  暂停中 `#DUTY`/`#MODE`/`#BASE`/`#SMART`/`#SCHED`/`#CAL` 回 `#ERR paused`。
- `kact`：`smart`、`smart_off`、`ssmart`、`ssmartsave`、`sched`、`schedmaster`、`mode`、`manual`。
- `#SSTATE smaster/sstate` 只是设备对最近一次下发的回显，权威值在电脑侧；连接建立时清零。
- NVS `cfg` 结构、`CFG_MAGIC=0x434C5231`、`CFG_VERSION=1`、键 `cfg`/`gear` 均不变；
  OLED/预览/smaster/sstate/pcPaused 只在 RAM。

### 断链、暂停与离线

- 3 秒防抖：`hasClient()` 变假后满 `LINK_DEBOUNCE_MS = 3000` 才判离线；窗口内重连视为同一会话，
  只复位传输层（`binaryMode=false`、`resetFrameParser()`、`rxLen=0`），校准/接管/预览/请求序号/保持值全保留。
- 满 3 秒真正离线走 `endPcSession()`：清 `pcPaused`/`offlineManual`、强制点亮、按离线迁移；再上线走 `beginPcSession()`。
- 20 秒心跳超时（蓝牙还连着但电脑不再推送）走 `migrateToOffline()`，与 3 秒断链表现一致：
  不画蓝牙图标、不画时钟、Mode 行 `OFFLINE`、强制点亮。
- 离线/暂停统一保持当时的实际输出（校准中取离线风速）；离线后只有风速键会转 `MANUAL`，
  一直保持到电脑重连；重连后保持值清掉，输出不会掉向离线风速。
- `#PAUSE 1` 与 20 秒超时的区别：Mode 行 `PAUSE` 而不是 `OFFLINE`，保留蓝牙图标、不强制点亮；
  控制层面同样不跑智能、不保留时间表接管、按键按离线规则。

### 频率与体积

- `FREQ_DEFAULT = 25000`（25 kHz），范围 400–40000 Hz；`#FREQ` 收到即写 NVS。
- app 区上限 1,310,720 B；v3.3.5 编译产物 `CoolerMonitorFirmware.ino.bin` 为 1,148,912 B（87.6%，
  同一源码换 build 目录会因对齐有十几字节浮动）；静态 RAM 42,156 B（12.9%）。
  Arduino 输出的 `Sketch uses` 是代码段统计值，不是镜像大小。

## 源码

```text
CoolerMonitorFirmware/CoolerMonitorFirmware.ino
```

## 编译/刷写

详细命令见 [`../docs/固件说明_增强版.md`](../docs/固件说明_增强版.md) 第 8 节。关键参数：

- Arduino core：`esp32:esp32 2.0.17`；FQBN `esp32:esp32:esp32`
- 编译目录名必须等于 ino 名，用 `--output-dir` 指定产物
- 刷写：USB 串口 / 115200 / esptool 5.x（掉线可重试或 `--no-stub`）
- 四区：bootloader `0x1000`、partitions `0x8000`、boot_app0 `0xe000`、app `0x10000`；刷后必做 `verify-flash`
- 日常升级不要 `erase_flash`；会清 NVS 配置并可能需要重新配对蓝牙

PC 与设备走蓝牙虚拟串口；刷写会复位 ESP32，PC 端会自动重连，重连前风扇可能短暂落到离线风速 30%。

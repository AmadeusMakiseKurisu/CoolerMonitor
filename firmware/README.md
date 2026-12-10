# CoolerMonitor Firmware

ESP32 Arduino 固件（Phase 1）：5 点曲线、动态槽位、手动挡位、PWM、OLED、实体按键、NVS、二进制帧 + ACK/NAK、5 Hz `#RPM`。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
../README.md
```

当前版本：`v3.3.5`（固件行为 v3.3.5 / 协议 v4），分支 `main`；需要搭配电脑端 v3.3.5。
`v3.1.0` / `v3.2.0` / `v3.3.0` / `v3.3.1` / `v3.3.2` / `v3.3.3` / `v3.3.4` 均已打标签；`v3.3.5` 随本次发布打标签。刷写会复位 ESP32。

## v3.3.5 变更

### 断链后按键转过手动显示 MANUAL

- `updateDisplay()` 的 Mode 行第一分支 `!pcLinked()` 不再无条件打 `OFFLINE`，改为 `offlineManual ? MANUAL : OFFLINE`。
- 原因：v3.3.2 把 `!pcLinked()` 提到第一分支后盖掉了 v3.3.1 的「离线后被按键转过 → `MANUAL`」，真断链时按键转入手动会一直显示 `OFFLINE`；PAUSE 与 20 秒心跳路径走 `!pcOnlineForDisplay() && offlineManual` 分支，本来就正常。
- 预览的 5 秒窗口内仍显示 `OFFLINE`（此时 `offlineManual` 尚未置位），5 秒提交或风速长按后转 `MANUAL`，并一直保持到电脑重连（与 v3.3.1 一致；已提交过手动后再进预览仍显示 `MANUAL`）。
- 3 秒防抖窗口内 `linkUp` 仍为真，不进入该分支，显示继续按 `pcOnlineForDisplay()` 的冻结快照走；暂停推送时仍显示 `PAUSE`。
- 体积：app 1,148,912 B（87.6%），静态 RAM 42,156 B（12.9%）。

## v3.3.4 变更

### 手动预览的起点按基础区分

- `enterPreview()` 的暂存值不再无条件取 `cfg.manualDuty`：
  `previewDuty = (isManualMode() && gearNo == 0 && direct == 0 && pcOnline()) ? cfg.manualDuty : manualStartDuty()`
- 只有当设备真的处于「自由手动」（无挡位、未开智能、电脑在线）时，才从存储的手动预设起步；
  从槽位 / 挡位 / 智能接管 / 时间表接管 / 离线或暂停保持进入预览时，起点取切换瞬间的实际输出
  （暂停/离线时即冻结值），提交后成为新的手动预设。
- 步进规则不变：仍按 5 的倍数吸附（预设 74 第一下 + 得到 75，再按得到 80）。
- 修掉了「暂停中从槽位状态按风速键跳到设备里旧预设（如 100）」的问题。
- 体积：app 1,148,896 B（87.6%），静态 RAM 42,156 B（12.9%）。

## v3.3.3 变更

### 3 秒防抖窗口内重连：只复位传输层

- `SerialBT.hasClient()` 出现上升沿（`rawClient && !lastRawClient`）且 `linkUp` 仍为真时，视为同一会话：`binaryMode=false`、`resetFrameParser()`、`rxLen=0`，其余会话状态（`cal`/`direct`/预览/`reqSeq`/离线保持）全部保留。
- 原因：PC 重连后首帧是 ASCII `#HELLO`，`binaryMode` 若仍为 true 会被 `feedBinary()` 吞掉，PC 永远等不到 `#HELLO 4`。
- 真正离线（满 3 秒）后的重新上线仍走 `beginPcSession()`，语义不变。

### 20 秒心跳离线按「完全离线」显示

- `migrateToOffline()` 在非暂停时置 `displayOfflineForceOn`，`updateDisplay()` 按 `displayOn || displayOfflineForceOn` 绘制，效果等同强制亮屏。
- 不改 `displayOn`：`#STATE` 的 `oled` 位仍如实上报，电脑不会把这次点亮误存成用户的关屏偏好。清除时机：收到电脑任意一行（`markPcContact`）、`#OLED`、按键切屏、新会话、真正断链。
- 蓝牙图标条件由 `pcLinked()` 改为 `pcOnlineForDisplay() || pcPaused`：20 秒心跳超时与 3 秒断链都不画，防抖窗口内按冻结快照不闪，明确暂停时保留。
- 时钟仍只按 `pcOnlineForDisplay()` 画；Mode 行判定顺序不变。
- 体积：app 1,148,896 B（87.6%），静态 RAM 42,156 B（12.9%）。

## v3.3.2 变更

### 3 秒蓝牙链路防抖（离线判定）

- 触发：`SerialBT.hasClient()` 由真变假后开始计时，满 `LINK_DEBOUNCE_MS = 3000` 才判离线。
- 3 秒内链路恢复 = **同一会话**：不清校准、不结束时间表接管、不丢预览、不清请求序号；不闪蓝牙图标/OFFLINE，也不重发状态。
- 满 3 秒一次性同时切换四项：强制点亮屏幕、隐藏蓝牙图标、隐藏时钟、Mode 行 `OFFLINE`；并按离线规则结束智能与时间表接管（`migrateToOffline()`）。
- 20 秒心跳超时保留，只用于「蓝牙还连着但电脑不再推送」；暂停由 `#PAUSE` 单独标识，不再依赖该超时。
- 新连接初始化（清 `cal`/`direct`/SCHED/预览/请求）从 `client && !lastClient` 挪到「防抖满 3 秒真正离线 → 再上线」的边界（`beginPcSession()`）；满 3 秒的收尾在 `endPcSession()`（清 `pcPaused`/`offlineManual`、`binaryMode=false`、强制点亮、按离线迁移）。
- 链路断开那一刻只复位半帧解析器与行缓冲（`resetFrameParser()`、`rxLen=0`），不清 `binaryMode`/`cal`/`direct`/预览，所以防抖窗口内重连是同一会话。
- 防抖窗口内 20 秒心跳迁移不跑：`linkDownPending` 时跳过 `migrateToOffline()`，避免“蓝牙刚断、心跳恰好到期”把校准/接管/预览提前清掉。窗口入口只额外记下「此刻实际输出」作离线保持值，窗口内不会先掉到离线风速。
- 显示判定在窗口内冻结：`pcOnlineForDisplay()` 用断开那一刻的在线快照，Mode 行/时钟/温度行不会因为窗口内 20 秒心跳到期而提前切 `OFFLINE`，四项显示只在满 3 秒时一起切换（控制仍按 `pcOnline()`）。
- `reqSeq` 永不重置：本次上电内单调递增，防抖窗口内重连也不重置。

### 暂停推送 `#PAUSE 1` / `#PAUSE 0`（协议 v4 新增命令）

- `#PAUSE 1`：设备置 `pcPaused`。控制层面等同 OFFLINE（不跑智能、不保留时间表接管、不画时钟、温度行 `--`）；显示层面 Mode 行 `PAUSE`、蓝牙图标保留（链路还在）；**不强制点亮屏幕**。
- 暂停中风速键按离线规则进 `MANUAL`（预览起点仍是 `cfg.manualDuty`，长按 0/100 同样走离线规则）；设备端修改只留在设备上，等电脑恢复时再按自己的状态覆盖。
- 暂停中下列命令一律拒收并回 `#ERR paused`：`#DUTY`、`#MODE`、`#BASE`、`#SMART`、`#SCHED`、`#CAL`；`#PAUSE`、`#OLED`、`#SSTATE`、`#GET`、`#PING`、`#FREQ` 仍可接收。
- `#PAUSE 0`：先丢弃暂停中未提交的预览（否则它会在恢复后到期提交、把暂停期的设备端修改当成新的设备请求上报），再清 `pcPaused`、离线保持值与 `offlineManual`；输出/基础由电脑按自己的状态重新下发（与重连对账同一条路径）。
- 蓝牙真正断开（满 3 秒）时清 `pcPaused`，Mode 行回到 `OFFLINE`。两条命令重复发送幂等。
- `endPcSession()` 无条件 `dropPreview()`：暂停中或已满 20 秒时离线迁移会提前返回，不能靠它清预览；否则断链满 3 秒后预览仍会到期提交（改基础、写 NVS，且离线界面 Fan 行还显示暂存值）。
- `pcPaused` 只在 RAM，不写 NVS；重启后从未暂停开始。

### 手动预览起点

- `enterPreview()` 的暂存值改取存储的手动基础 `cfg.manualDuty`（预设值），不再用当前实际输出；预览中的 +/− 与 5 秒的取消/提交规则不变。
- 从其它模式切手动（模式键、`#MODE` M、末位槽位切手动）仍用当前实际输出，避免输出跳变。

### 协议与体积

- `#STATE` 在 `pc=1` 后追加可选字段 `paused=0/1`，其余字段与顺序不变；旧 PC 按 `key=value` 解析，忽略未知字段。
- `#HELLO 4` / `PROTO_VERSION=4` 不变；NVS `cfg` 结构、`CFG_MAGIC=0x434C5231`、`CFG_VERSION=1` 不变。
- 二进制帧格式 `FRAME_VER=1` 不变；`#STATE` 最坏行长由 572 B 增至 581 B（+9 B），仍远小于设备收帧缓冲 768 B 与电脑端 1024 B。

## v3.3.0 变更

### 按键（v3.3 重映射）

物理顺序不变，功能重新分配；频率键全部删除（频率只由电脑 `#FREQ` 修改）。

| 位置 | GPIO | 短按 | 长按 |
|---|---|---|---|
| 风速− | 16 | 进手动预览；预览中再按 −5 | 立即 0%（关闭智能） |
| 风速+ | 15 | 进手动预览；预览中再按 +5 | 立即 100%（关闭智能） |
| 时间表 | 14 | 请求切换当前时段接管（进入/退出+让出） | 请求切换全局 `ScheduleMasterEnabled` |
| 智能 | 13 | 无 SCHED：请求切换全局智能；SCHED 中：请求切换当前时段 ssmart | SCHED 中：请求把当前 ssmart 保存到当前条目 |
| 模式 | 12 | 基础循环（槽位 1→…→N→手动→1） | OLED 开关（并上报 `oled=`） |

- 按键映射：`BTN_PINS = {12, 13, 14, 15, 16}` → 0=模式、1=智能、2=时间表、3=风速+、4=风速−。
- 预览中只接受风速 +/− 和风速长按；模式/智能/时间表/模式长按（OLED）全部忽略。
- SCHED 接管中风速短按/长按、模式短按屏蔽；先按时间表键短按退出接管。
- 校准中所有风速键、模式键短按/长按、智能键、时间表键忽略（OLED 强制点亮）。
- 离线（满 20 秒无电脑联系）时智能键、模式键短按、时间表键失效；风速键仍可预览/长按。

### 手动预览（5 秒状态机）

- 风速短按第一下只进入预览：`Mode: MANUAL`、Fan 行星标 250 ms 闪烁；**不改基础、不改 PWM 输出**。
- 预览中 +/− 只改暂存手动值（按 5 的倍数对齐，起点取存储的手动基础 `cfg.manualDuty`，v3.3.2 起），每次按键重置 5 秒；输出仍不变。
- 5 秒无修改：取消预览，回原模式（不结束 SCHED、不改基础）。
- 5 秒有修改：提交为手动基础（`mode=M`、`man=暂存值`、`gear=0`、`src=k`）；智能开着时保留智能，由智能在新基础上继续；离线提交同时置 `offlineManual`。
- 风速长按（除校准、SCHED 外）：立即 0/100 并关闭智能（本地退出直控 + 向电脑发 `kact=smart_off` 请求，由电脑持久化 `Smart.Enabled=false`）。
- 预览期间 Fan 行显示暂存值（供按键反馈），实际输出不变；星标是唯一的编辑提示，不显示 `EDIT`。
- 校准开始时若预览已修改：先提交手动基础，再让校准接管。

### 设备请求（协议 v4）

请求类按键只发请求、不先改电脑侧状态；电脑处理后用 `#SMART` / `#SCHED` / `#SSTATE` 回下发。

- `#STATE` 在请求窗口（2 秒，每 250 ms 重发）内附带 `kact=<动作> kseq=<序号>`（电脑端也兼容等价的 `req=<动作>:<序号>`）。
- `kseq` 在本次上电内单调递增（从 1 开始，不回绕到 0），**电脑必须按 `kseq` 去重**；`reqSeq` 永不重置，3 秒防抖窗口内重连也沿用同一序号。
- `kact` 取值：

| kact | 触发 | 含义 |
|---|---|---|
| `smart` | 智能键短按（无 SCHED） | 请求切换全局智能总开关 |
| `smart_off` | 风速长按 | 请求把全局 `Smart.Enabled` 持久化为 false |
| `ssmart` | 智能键短按（SCHED 中） | 请求切换当前时段临时 ssmart（不写盘） |
| `ssmartsave` | 智能键长按（SCHED 中） | 请求把当前 ssmart 保存到当前条目 |
| `sched` | 时间表键短按 | 请求切换当前时段接管（SCHED 中退出+让出；未接管且当前时段有效则进入+清让出；总开关关/无时段由电脑记日志） |
| `schedmaster` | 时间表键长按 | 请求切换全局 `ScheduleMasterEnabled` |
| `mode` | 模式键短按 | 通知：设备端基础已循环（已执行，电脑按新 `mode` 对账） |
| `manual` | 预览提交 / 风速长按（智能本来关） | 通知：设备端手动基础已改（已执行，电脑按 `man`/`mode` 对账） |

- `#DUTY` 在 `smart_off` 请求窗口内按直控处理（只改 `pcDuty`），避免电脑在途的智能帧改写刚设好的手动基础。

### OLED

- 删除 `Frequency:` 行，布局：`Mode:` / 空行 / `Fan: … *` / `CPU: … GPU: …` / 空行 / `hi~`，左下角图标。
- 左下角两个 9×9 槽位：蓝牙 x=0..8（实际 7×9 图居中，左右各 1px 空，y=54）和时间表时钟 x=9..17（y=54）。
- 时钟三显一隐（只按电脑下发的 `sstate` 画，设备不推断）：`off` 不画、`idle` 轮廓、`active` 实心、`yielded` 轮廓+暂停条；离线/暂停不画（v3.3.2 起按 `pcOnlineForDisplay()` 绘制：3 秒防抖窗口内冻结在断开那一刻、不提前消失），预览保留。校准期间按 `yielded`（轮廓+暂停条）画——这是当前实现，v3.3.3 已确认以此为准（不再按「校准隐藏时钟」）。
- Mode 行在 SCHED 接管中显示实际目标：槽位 `2/3 BALANCED`、固定风速/挡位目标 `GEAR`；`+` 表示该时段 ssmart。非接管时 `+` 表示全局智能。
- Mode 行判定顺序（v3.3.5）：链路不在 → `offlineManual ? MANUAL : OFFLINE`；离线（含暂停）后被按键转过 → `MANUAL`；暂停推送 → `PAUSE`；20 秒无联系 → `OFFLINE`；校准 `CALIB`/`AMBIENT`；预览 `MANUAL`（带星标）；SCHED 目标；其余基础。
- 蓝牙图标在 `pcLinked()` 时绘制：满 3 秒判离线时与 OFFLINE、时钟一起消失，防抖窗口内不闪。
- 校准进入时强制点亮；校准结束后不自行恢复，由电脑重新下发 `#OLED`。
- 断开满 3 秒由 `endPcSession()` 强制点亮一次；连接期间按电脑 `#OLED` 状态。

### 协议

- `#HELLO` 应答升为 **`#HELLO 4`**；二进制帧格式与 `FRAME_VER=1` 不变。
- `#STATE` 原有字段与顺序不变，末尾追加：`paused=0/1`（v3.3.2，`pc=1` 之后）、`oled=0/1`、`smaster=0/1`、`sstate=off|idle|active|yielded`；仅请求窗口内追加 `kact`/`kseq`。
- 新增电脑→设备命令：

| 指令 | 含义 |
|---|---|
| `#OLED 0/1` | 设置屏幕开关；非法参数回 `#ERR oled`；校准中忽略 `#OLED 0` |
| `#PAUSE 0/1` | 暂停/恢复推送（v3.3.2）；参数非 0/1 回 `#ERR pause`（完全不带参数时按未知命令回 `#ERR cmd`）；控制等同 OFFLINE、Mode 行 `PAUSE`、蓝牙图标保留；暂停中 `#DUTY`/`#MODE`/`#BASE`/`#SMART`/`#SCHED`/`#CAL` 回 `#ERR paused` |
| `#SSTATE <off\|idle\|active\|yielded> [0\|1]` | 下发时间表状态（第二参数是总开关）；也接受 `sstate=active smaster=1`、`#SCHEDSTATE`、`state=`/`master=` 写法 |

- `#STATE smaster/sstate` 只是对最近一次 `#SSTATE` 的**回显**，权威值在电脑侧；连接建立时设备把它们清为 `off/0`，电脑需在握手后重新下发。
- `#SMART 1/0`、`#SCHED sN|dN flag` 格式不变；`#STATE smart` 只在 `direct==1` 为 1。
- NVS `cfg` 结构、`CFG_MAGIC=0x434C5231`、`CFG_VERSION=1`、键 `cfg`/`gear` 全部不变；OLED/预览/smaster/sstate/pcPaused 只在 RAM。

### 频率

- `FREQ_DEFAULT = 25000`（25 kHz）；范围仍 400–40000 Hz 宽校验，旧 NVS 的 15 kHz 不会被判非法。
- 无频率按键、OLED 不显示频率、无频率-转速曲线；`#FREQ` 仍由电脑下发，收到即写 NVS（不再只靠 3 秒防抖），保证断电记忆。

## v3.2.0 变更

- 上电从未连接：输出直接是离线风速 `offduty`（默认 30%），OLED Mode 行从第一帧起显示 `OFFLINE`。
- 断联满 20 秒进入离线保持（校准中保持值取离线风速），Mode 显示 `OFFLINE`；离线后只有风速键会转 `MANUAL`（频率键只改频率，保持 `OFFLINE`），一直保持到电脑重连。
- 离线迁移不清 `hasLastT`：保留离线前的曲线温度，重连后基础/时间表槽位直接按原温度出风，不会先掉到 `offDuty`。
- 时间表接管（`direct == 2`）下第一下风速键只结束 SCHED 并进 `MANUAL`，从当前实际输出起步（自由手动基础也一样），第二下才正常 ±5 / 0 / 100；20 秒边界同样适用，输出不会落到 `offDuty`。（v3.3 起 SCHED 中风速键改为整体屏蔽，先按时间表键退出。）
- 校准期间模式键短按忽略：不结束时间表接管，也不上报 `src=k`/`sched=0`。
- 模式键短按在满 20 秒离线后忽略；长按开关屏幕不变。
- 温度行在未连接、离线或对应传感器没数据时显示 `CPU:   -- GPU:   --`；20 秒宽限期内保留最后的温度。
- 全局智能（`direct == 1`）期间按风速键，风扇行稳定显示预设值 3 秒、最右侧星标闪烁，3 秒后直接恢复实际值。（v3.3 起改为手动预览。）
- 协议 v3、`#HELLO 3`、`#STATE` 字段、NVS `cfg` 结构均不变。

## v3.1.0 变更

- 控制同样拆成“基础”与“附加”：设备按键只改基础，不结束智能。
- 协议 v3：`#HELLO 3` 握手；`#STATE` 增加 `man`/`gear`/`smart`/`sched`/`ssmart`/`cal`/`src` 七个字段。
- 新增时间表接管与噪音校准（校准期间由电脑控制输出）。
- 电脑离线满 20 秒时如果全局智能开着：智能结束，输出保持在当时的值；调速键和模式键直接在这个值上加减，基础不变。
- 校准期间离线则保持值取离线风速；电脑恢复在线后保持值清掉，重新连接时输出不会从保持值掉向离线风速。
- OLED：温度行恢复原来的间距。

## 源码

```text
CoolerMonitorFirmware/CoolerMonitorFirmware.ino
```

## 编译/刷写

详细命令见父目录 `固件说明_增强版.md` 第 6 节。关键参数：

- Arduino core：`esp32:esp32 2.0.17`
- FQBN：`esp32:esp32:esp32`
- 刷写：COM3 / 460800 / esptool 5.7.0
- 四区：bootloader `0x1000`、partitions `0x8000`、boot_app0 `0xe000`、app `0x10000`
- 日常升级不要 `erase_flash`；会清 NVS 配置并可能需要重新配对蓝牙

PC 运行走蓝牙 COM7；刷写会复位 ESP32，PC 端会自动重连，重连前风扇可能短暂落到离线风速 30%。

编译产物核对：app 区上限 1,310,720 B（1.25 MB），v3.3.5 本地编译得到的 `CoolerMonitorFirmware.ino.bin` 为 1,148,912 B（87.6%；同一源码换一个 build 目录会因对齐有十几字节浮动）。Arduino 编译输出里的 `Sketch uses` 行是代码段统计值，不是 app0 镜像大小；体积核对与刷写都以 build 目录的 .bin 为准。

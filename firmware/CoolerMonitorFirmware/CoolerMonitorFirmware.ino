// CoolerMonitor 固件 v3.3.5（协议 v4）：按键重映射（风速± / 时间表 / 智能 / 模式）、
// 手动预览（5 秒回退/提交，预览期间不改输出，起点取存储的手动基础）、设备请求（kact/kseq）、
// #OLED 屏幕开关、#PAUSE 暂停推送、3 秒蓝牙链路防抖、时间表时钟图标。
// NVS cfg 结构、魔数、版本与二进制帧格式（FRAME_VER=1）都不变。
#include <Arduino.h>
#include <BluetoothSerial.h>
#include <Adafruit_GFX.h>
#include <Adafruit_SSD1306.h>
#include <Preferences.h>
#include <math.h>
#include <string.h>
#include <stddef.h>
#include <ctype.h>
#include <stdio.h>

// ===== 硬件 =====
const int PIN_PWM = 5;
const int LEDC_CH = 0;
const int PWM_RES = 8;
const int BTN_PINS[5] = {12, 13, 14, 15, 16};
const char* BT_NAME = "压风式散热器";

#define SCREEN_WIDTH 128
#define SCREEN_HEIGHT 64
#define OLED_RESET -1
Adafruit_SSD1306 display(SCREEN_WIDTH, SCREEN_HEIGHT, &Wire, OLED_RESET);
BluetoothSerial SerialBT;
Preferences prefs;

// ===== 协议常量 =====
const int MAX_SLOTS = 8;
const int POINTS = 5;
const int PROTO_VERSION = 4;  // #HELLO 4；二进制帧 FRAME_VER 仍为 1
const unsigned long DEBOUNCE_MS = 50;
const unsigned long LONGPRESS_MS = 500;
const unsigned long OFFLINE_MS = 20000;
// 蓝牙链路断开防抖（v3.3.2）：hasClient() 由真变假后满 3 秒才判离线，四项（强制点亮、蓝牙图标、
// 时钟、Mode 行 OFFLINE）一次性同时切换；3 秒内恢复当作同一会话，整段状态不变。
const unsigned long LINK_DEBOUNCE_MS = 3000;
const unsigned long SAVE_DELAY_MS = 3000;
const unsigned long DISPLAY_INTERVAL_MS = 150;
const unsigned long PREVIEW_TIMEOUT_MS = 5000;  // 手动预览：5 秒无操作回退/提交
const uint8_t PREVIEW_STEP = 5;                 // 预览中 +/− 的步长
// 设备按键请求只在 2 秒窗口内出现在 #STATE（每 250 ms 重发一次），电脑按 kseq 去重。
const unsigned long REQ_WINDOW_MS = 2000;
const unsigned long REQ_RESEND_MS = 250;
// 风速长按关闭智能后，#DUTY 仍按直控处理的最长时间（电脑回 #SMART 后立即结束）。
const unsigned long SMART_OFF_GUARD_MS = 3000;
const int FREQ_MIN = 400;
const int FREQ_MAX = 40000;
const int FREQ_DEFAULT = 25000;
// BFB1012SHA01: 75 mm 4-wire PWM blower, ~3900 RPM at 100% (retail spec).
// No tach wire is connected, so RPM is a linear estimate (PC uses the same constant).
const int FAN_MAX_RPM = 3900;
const uint32_t CFG_MAGIC = 0x434C5231; // "CLR1"
const uint16_t CFG_VERSION = 1;

struct CurvePoint {
  uint8_t t;
  uint8_t d;
};

struct SlotConfig {
  char name[9];
  CurvePoint pts[POINTS];
};

struct Config {
  uint32_t magic;
  uint16_t version;
  uint8_t slotCount;
  SlotConfig slots[MAX_SLOTS];
  uint8_t modeIndex;   // 1..slotCount 自动槽位；slotCount+1 手动
  uint8_t manualDuty;
  uint16_t freqHz;
  uint8_t periodSec;
  uint8_t offDuty;
  uint16_t crc;
} __attribute__((packed));

Config cfg;
bool pwmAttached = false;

// ===== 运行状态 =====
uint8_t mode = 1;            // 1..slotCount 自动；slotCount+1 手动
float currentDuty = 0.0f;
float targetDuty = 0.0f;
int lastPwmInt = -1;

// 基础之上的附加状态只放内存：断电重启后回到基础，不带 +，不在 SCHED。
uint8_t gearNo = 0;          // 0 无；1..8 手动基准来自电脑的挡位 n（单独存 NVS）
uint8_t direct = 0;          // 0 无；1 智能（SMART）；2 时间表（SCHED）
bool schedSmart = false;     // 当前时段是否开智能
uint8_t schedSlot = 0;       // 0 固定风速目标；否则是目标槽位号
uint8_t schedDuty = 0;       // 时间表的固定风速目标
uint8_t cal = 0;             // 0 无；1 CALIB；2 AMBIENT
float pcDuty = 0.0f;         // 直控时电脑最近一次下发的输出
float calSavedPcDuty = 0.0f; // 校准期间另存的 pcDuty，#CAL 0 时还回去
// 智能离线结束后的保持输出：负值表示没有；只放内存，断电重启回到基础。
float offlineHoldDuty = -1.0f;
char lastSrc = 'p';          // 最近一次基础变化的来源：p 电脑；k 按键

float cpuValue = 0.0f;
float gpuValue = 0.0f;
float periodMaxCpu = -1000.0f;
float periodMaxGpu = -1000.0f;
float lastT = 0.0f;
bool hasLastT = false;
bool periodHasData = false;

// 本次上电后是否收到过电脑联系、是否已满 20 秒离线、离线后是否被按键转成手动；
// 以及 CPU/GPU 两路温度是否收到过。都只放内存，不写 NVS。
bool pcSeen = false;
bool offlineMode = true;
bool offlineManual = false;
bool cpuValid = false;
bool gpuValid = false;

// ===== 手动预览（v3.3）=====
// 第一次风速短按只进入预览：暂存手动值、Mode 显示 MANUAL、Fan 行星标闪烁，
// 但基础、cfg.manualDuty 和 PWM 输出都不变。预览中 +/− 只改 previewDuty；
// 5 秒内无修改就取消回原模式，有修改就提交为手动基础。校准中整段忽略。
bool previewActive = false;
bool previewDirty = false;
uint8_t previewDuty = 0;
unsigned long previewDeadline = 0;

// ===== 时间表总开关/接管状态 =====
// 由电脑通过 #SSTATE 下发：#STATE 原样回显 smaster/sstate，设备只按 sstate 画时钟，
// 不自己推断总开关或让出（设备无法知道电脑的 ScheduleMasterEnabled 和让出键）。
enum SchedStateCode : uint8_t {
  SSTATE_OFF = 0,
  SSTATE_IDLE = 1,
  SSTATE_ACTIVE = 2,
  SSTATE_YIELDED = 3
};
uint8_t schedMaster = 0;                    // 时间表总开关，电脑下发
uint8_t schedState = SSTATE_OFF;            // off/idle/active/yielded，电脑下发

// ===== 设备按键请求（协议 v4）=====
// 设备只发请求、不先改电脑侧状态：kact=动作名，kseq=本次上电内单调递增的序号；
// 请求在 REQ_WINDOW_MS 内出现在 #STATE，电脑按 kseq 去重。
uint16_t reqSeq = 0;
const char* reqAct = nullptr;
unsigned long reqUntilMs = 0;
unsigned long reqStateMs = 0;

// 风速长按关闭智能后的 #DUTY 保护：电脑可能还有一帧智能 #DUTY 在路上，那帧只能改 pcDuty，
// 不能把手动基础改回去。保护一直持续到电脑回 #SMART（它会落盘并下发），最长 3 秒。
bool smartOffGuard = false;
unsigned long smartOffGuardUntil = 0;

unsigned long lastContactMs = 0;
unsigned long lastPeriodMs = 0;
char rxLine[640];
size_t rxLen = 0;

// ===== 二进制帧传输（Phase 1）=====
static const uint8_t FRAME_SOF1 = 0xA5;
static const uint8_t FRAME_SOF2 = 0x5A;
static const uint8_t FRAME_VER = 1;
enum FrameType : uint8_t {
  FRAME_CMD = 1,
  FRAME_STATE = 2,
  FRAME_RPM = 3,
  FRAME_ACK = 4,
  FRAME_NAK = 5,
  FRAME_ERR = 6
};
bool binaryMode = false;
bool commandOk = true;
uint8_t txFrameSeq = 0;

enum FrameRxState : uint8_t {
  FR_SOF1, FR_SOF2, FR_VER, FR_TYPE, FR_SEQ, FR_LEN0, FR_LEN1,
  FR_PAYLOAD, FR_CRC0, FR_CRC1
};
FrameRxState frState = FR_SOF1;
uint8_t frType = 0;
uint8_t frSeq = 0;
uint8_t frVer = 0;
uint16_t frLen = 0;
uint16_t frPos = 0;
// 收帧缓冲：v4 的 #STATE 最坏约 581 B（8 槽 × 5 点 + v4 字段 + v3.3.2 paused=），收/发用同一上限，留足余量。
uint8_t frPayload[768];
uint8_t frCrcLo = 0;
uint16_t frCrc = 0;
unsigned long lastRampMs = 0;
unsigned long lastControlMs = 0;
unsigned long lastDisplayMs = 0;
bool displayOn = true;
bool displayCleared = false;
// 20 秒心跳离线时的“强制点亮”临时覆盖：只参与 updateDisplay 的实际绘制，不改 displayOn，
// 所以 #STATE 的 oled 位仍如实反映电脑/用户保存的设置，电脑不会把这次离线点亮误判成
// “设备模式键长按”而把用户原先的 #OLED 0 偏好改存成 1（评审 finding #1）。
// 电脑重新在线、收到 #OLED、按键切屏或新会话/真正断链时清除。
bool displayOfflineForceOn = false;
bool dirty = false;
unsigned long dirtyMs = 0;
// 蓝牙链路防抖状态（v3.3.2）：hasClient() 由真变假后先挂起 LINK_DEBOUNCE_MS，3 秒内恢复当作
// 同一会话（不清校准/接管/预览/请求序号、不闪 OFFLINE），满 3 秒才置 linkUp=false 并结束会话。
bool linkUp = false;
bool linkDownPending = false;
// hasClient() 上一拍的采样值：用来识别物理链路的“真→假→真”上升沿。
// linkUp 仍为真时出现这个上升沿 = 3 秒防抖窗口内的重连，只复位传输层，会话状态不动。
bool lastRawClient = false;
unsigned long linkDownAt = 0;
// 防抖窗口内给显示用的“在线”快照：在链路断开那一刻冻结。窗口里 20 秒心跳可能恰好到期，
// 不冻结的话 Mode 行/时钟/温度会先切 OFFLINE，链路又在 3 秒内恢复，就闪了一下。
// 只影响显示判定，不影响控制（控制仍按 pcOnline()）。
bool linkDownOnline = false;
// 电脑暂停推送（#PAUSE 1）：控制层面等同 OFFLINE（不跑智能、不保留时间表接管），
// 显示层面 Mode 行 PAUSE、蓝牙图标保留、不画时钟。只放内存，不写 NVS。
bool pcPaused = false;

// 按键消抖
bool buttonStates[5] = {false, false, false, false, false};
bool lastFlickerState[5] = {false, false, false, false, false};
unsigned long lastDebounceTime[5] = {0, 0, 0, 0, 0};
unsigned long buttonPressTimes[5] = {0, 0, 0, 0, 0};

// 出厂三条曲线
const char* DEFAULT_NAMES[3] = {"QUIET", "BALANCED", "TURBO"};
const uint8_t DEFAULT_T[3][POINTS] = {
    {0, 25, 50, 75, 100},
    {0, 30, 60, 90, 100},
    {0, 25, 50, 70, 100}};
const uint8_t DEFAULT_D[3][POINTS] = {
    {10, 30, 50, 70, 90},
    {15, 44, 72, 100, 100},
    {20, 49, 78, 100, 100}};

// ===== 工具 =====
bool equalsIgnoreCase(const char* a, const char* b) {
  while (*a && *b) {
    if (tolower((unsigned char)*a) != tolower((unsigned char)*b)) return false;
    a++;
    b++;
  }
  return *a == 0 && *b == 0;
}

bool validName(const char* name) {
  size_t len = strlen(name);
  if (len < 1 || len > 8) return false;
  for (size_t i = 0; i < len; i++) {
    char c = name[i];
    if (!(isalnum((unsigned char)c) || c == '_' || c == '-')) return false;
  }
  return !equalsIgnoreCase(name, "MANUAL");
}

bool validCurve(const CurvePoint* pts) {
  for (int i = 0; i < POINTS; i++) {
    if (pts[i].t > 100 || pts[i].d > 100) return false;
    if (i > 0) {
      if (pts[i].t <= pts[i - 1].t) return false;
      if (pts[i].d < pts[i - 1].d) return false;
    }
  }
  return true;
}

uint16_t crc16(const uint8_t* data, size_t len) {
  uint16_t crc = 0xFFFF;
  for (size_t i = 0; i < len; i++) {
    crc ^= (uint16_t)data[i] << 8;
    for (int j = 0; j < 8; j++) {
      crc = (crc & 0x8000) ? (uint16_t)((crc << 1) ^ 0x1021) : (uint16_t)(crc << 1);
    }
  }
  return crc;
}

uint16_t calcConfigCrc() {
  return crc16((const uint8_t*)&cfg, offsetof(Config, crc));
}

bool isManualMode() {
  return cfg.slotCount == 0 || mode > cfg.slotCount;
}

// 蓝牙链路在（含 3 秒防抖窗口内）：只给显示用，表示“蓝牙图标和会话还在”。
bool pcLinked() {
  return linkUp;
}

// 电脑在线：链路在、本次上电后联系过、没有暂停推送，并且最近一次联系在 20 秒内。
// 20 秒心跳只用于“蓝牙还连着但电脑不再推送”；链路断开由 3 秒防抖判离线。
bool pcOnline() {
  return linkUp && pcSeen && !pcPaused && (millis() - lastContactMs) <= OFFLINE_MS;
}

// 显示用的在线判定：防抖窗口内冻结在链路断开那一刻的值，这样窗口里 20 秒心跳到期也不会
// 提前把 Mode 行/时钟/温度切到 OFFLINE（21.5.1/21.6.3 要求四项只在满 3 秒时一起切换）。
bool pcOnlineForDisplay() {
  return linkDownPending ? linkDownOnline : pcOnline();
}

// 收到任何非空电脑行（#HELLO、命令、CPU/GPU）都算电脑联系；首次联系把 pcSeen 置真。
void markPcContact() {
  lastContactMs = millis();
  if (!pcSeen) pcSeen = true;
  // 电脑重新发来任何一行：20 秒离线时的强制点亮到此结束，屏幕回到 displayOn（电脑/用户设定）。
  // 置 displayCleared=false 让下一次 updateDisplay 真正清屏，否则关屏会停在强制点亮的旧画面。
  if (displayOfflineForceOn) {
    displayOfflineForceOn = false;
    displayCleared = false;
  }
}

// 智能离线结束后保持的输出是否生效：有保持值并且电脑还没重新联系上。
bool offlineHoldActive() {
  return offlineHoldDuty >= 0.0f && !pcOnline();
}

float evaluateCurve(const CurvePoint* pts, float t) {
  if (t <= pts[0].t) return pts[0].d;
  if (t >= pts[POINTS - 1].t) return pts[POINTS - 1].d;
  for (int i = 0; i < POINTS - 1; i++) {
    if (t <= pts[i + 1].t) {
      int span = (int)pts[i + 1].t - (int)pts[i].t;
      if (span <= 0) return pts[i + 1].d;
      float ratio = (t - pts[i].t) / (float)span;
      return pts[i].d + ratio * (pts[i + 1].d - pts[i].d);
    }
  }
  return pts[POINTS - 1].d;
}

void scheduleSave() {
  dirty = true;
  dirtyMs = millis();
}

// ===== 配置 =====
void loadDefaults() {
  memset(&cfg, 0, sizeof(cfg));
  cfg.magic = CFG_MAGIC;
  cfg.version = CFG_VERSION;
  cfg.slotCount = 3;
  for (int i = 0; i < 3; i++) {
    strncpy(cfg.slots[i].name, DEFAULT_NAMES[i], 8);
    cfg.slots[i].name[8] = 0;
    for (int j = 0; j < POINTS; j++) {
      cfg.slots[i].pts[j].t = DEFAULT_T[i][j];
      cfg.slots[i].pts[j].d = DEFAULT_D[i][j];
    }
  }
  cfg.modeIndex = 1;
  cfg.manualDuty = 50;
  cfg.freqHz = FREQ_DEFAULT;
  cfg.periodSec = 5;
  cfg.offDuty = 30;
  cfg.crc = calcConfigCrc();
}

bool validateConfig() {
  if (cfg.magic != CFG_MAGIC || cfg.version != CFG_VERSION) return false;
  if (cfg.slotCount > MAX_SLOTS) return false;
  if (cfg.slotCount == 0) {
    if (cfg.modeIndex != 1) return false;
  } else if (cfg.modeIndex < 1 || cfg.modeIndex > cfg.slotCount + 1) {
    return false;
  }
  if (cfg.manualDuty > 100) return false;
  if (cfg.freqHz < FREQ_MIN || cfg.freqHz > FREQ_MAX) return false;
  if (cfg.periodSec < 1 || cfg.periodSec > 60) return false;
  if (cfg.offDuty > 100) return false;
  for (int i = 0; i < cfg.slotCount; i++) {
    if (!validName(cfg.slots[i].name)) return false;
    if (!validCurve(cfg.slots[i].pts)) return false;
  }
  return cfg.crc == calcConfigCrc();
}

void loadConfig() {
  size_t n = prefs.getBytes("cfg", &cfg, sizeof(cfg));
  if (n != sizeof(cfg) || !validateConfig()) {
    loadDefaults();
    scheduleSave();
  }
}

void saveConfig() {
  cfg.modeIndex = mode;
  cfg.crc = calcConfigCrc();
  prefs.putBytes("cfg", &cfg, sizeof(cfg));
  // gearNo 单独存一个键：cfg 的结构、magic、版本都不能动，否则旧配置会被判无效而回到出厂默认
  prefs.putUChar("gear", gearNo);
}

// ===== PWM =====
void applyPwm() {
  int value = (int)lroundf(currentDuty * 255.0f / 100.0f);
  value = constrain(value, 0, 255);
  if (value == lastPwmInt) return;
  lastPwmInt = value;
#if ESP_ARDUINO_VERSION_MAJOR >= 3
  ledcWrite(PIN_PWM, value);
#else
  ledcWrite(LEDC_CH, value);
#endif
}

void applyFrequency(int hz) {
  hz = constrain(hz, FREQ_MIN, FREQ_MAX);
  cfg.freqHz = (uint16_t)hz;

#if ESP_ARDUINO_VERSION_MAJOR >= 3
  if (!pwmAttached) {
    pwmAttached = ledcAttach(PIN_PWM, hz, PWM_RES);
  } else {
    ledcChangeFrequency(PIN_PWM, hz, PWM_RES);
  }
#else
  uint32_t actual = ledcSetup(LEDC_CH, hz, PWM_RES);
  if (actual == 0) {
    cfg.freqHz = FREQ_DEFAULT;
    ledcSetup(LEDC_CH, FREQ_DEFAULT, PWM_RES);
  }
  if (!pwmAttached) {
    ledcAttachPin(PIN_PWM, LEDC_CH);
    pwmAttached = true;
  }
#endif

  lastPwmInt = -1;
  applyPwm();
}

// ===== 控制 =====
// 输出目标的优先级：校准 > 离线（手动/保持值/离线风速） > 时间表（没开智能） > 电脑直控 > 基础。
float computeTarget() {
  // 1. 校准接管：输出由电脑下发的 pcDuty 决定
  if (cal != 0) {
    return pcOnline() ? pcDuty : (float)cfg.offDuty;
  }

  // 2. 满 20 秒离线：离线后按过键就用手动风速，否则用保持值，再否则离线风速。
  //    时间表的固定风速也必须在这里被截住，不能再无条件返回 schedDuty。
  if (!pcOnline()) {
    if (offlineManual) return (float)cfg.manualDuty;
    if (offlineHoldDuty >= 0.0f) return offlineHoldDuty;
    return (float)cfg.offDuty;
  }

  // 3. 时间表接管且该时段没开智能：按目标槽位的曲线或固定风速出风
  if (direct == 2 && !schedSmart) {
    if (schedSlot != 0) {
      // 规则与槽位模式一致：目标越界或没有温度都按 offDuty
      if (!hasLastT || schedSlot > cfg.slotCount) {
        return cfg.offDuty;
      }
      return evaluateCurve(cfg.slots[schedSlot - 1].pts, lastT);
    }
    return (float)schedDuty;
  }

  // 4. 智能，或时间表接管且该时段开了智能：电脑直控
  if (direct != 0) {
    return pcDuty;
  }

  // 5. 按基础：手动用 manualDuty，槽位用曲线
  if (isManualMode()) {
    return cfg.manualDuty;
  }

  if (!hasLastT) {
    return cfg.offDuty;
  }

  if (mode < 1 || mode > cfg.slotCount) {
    return cfg.offDuty;
  }

  return evaluateCurve(cfg.slots[mode - 1].pts, lastT);
}

void updateControl(bool immediate) {
  float target = computeTarget();
  target = constrain(target, 0.0f, 100.0f);
  targetDuty = target;

  // 按真实经过时间限制降速，保证无论 1s tick / 周期 tick 调用多少次都是 2%/s。
  unsigned long nowMs = millis();
  float dt = (nowMs - lastControlMs) / 1000.0f;
  if (dt < 0.001f) dt = 0.001f;
  if (dt > 1.0f) dt = 1.0f;
  lastControlMs = nowMs;

  if (immediate) {
    currentDuty = target;
  } else if (target > currentDuty + 1.0f) {
    currentDuty = target;
  } else if (target < currentDuty - 1.0f) {
    currentDuty -= 2.0f * dt;
    if (currentDuty < target) currentDuty = target;
  }

  currentDuty = constrain(currentDuty, 0.0f, 100.0f);
  applyPwm();
}

uint16_t crc16Update(uint16_t crc, uint8_t data) {
  crc ^= (uint16_t)data << 8;
  for (int i = 0; i < 8; i++) {
    crc = (crc & 0x8000) ? (uint16_t)((crc << 1) ^ 0x1021) : (uint16_t)(crc << 1);
  }
  return crc;
}

void resetFrameParser() {
  frState = FR_SOF1;
  frType = 0;
  frSeq = 0;
  frVer = 0;
  frLen = 0;
  frPos = 0;
  frCrc = 0;
}

void sendFrame(uint8_t type, const uint8_t* payload, uint16_t len) {
  if (!SerialBT.hasClient()) return;
  uint8_t header[7];
  header[0] = FRAME_SOF1;
  header[1] = FRAME_SOF2;
  header[2] = FRAME_VER;
  header[3] = type;
  header[4] = ++txFrameSeq;
  header[5] = (uint8_t)(len & 0xFF);
  header[6] = (uint8_t)(len >> 8);

  uint16_t crc = 0xFFFF;
  for (int i = 2; i < 7; i++) crc = crc16Update(crc, header[i]);
  for (uint16_t i = 0; i < len; i++) crc = crc16Update(crc, payload[i]);

  uint8_t tail[2] = { (uint8_t)(crc & 0xFF), (uint8_t)(crc >> 8) };
  SerialBT.write(header, sizeof(header));
  if (len > 0) SerialBT.write(payload, len);
  SerialBT.write(tail, sizeof(tail));
}

void sendAck(uint8_t seq) {
  uint8_t payload = seq;
  sendFrame(FRAME_ACK, &payload, 1);
}

void sendNak(uint8_t seq, const char* reason) {
  char payload[32];
  payload[0] = (char)seq;
  strncpy(payload + 1, reason, sizeof(payload) - 2);
  payload[sizeof(payload) - 1] = 0;
  sendFrame(FRAME_NAK, (const uint8_t*)payload, (uint16_t)(1 + strlen(payload + 1)));
}

void feedBinary(uint8_t b) {
  switch (frState) {
    case FR_SOF1:
      if (b == FRAME_SOF1) frState = FR_SOF2;
      break;
    case FR_SOF2:
      frState = (b == FRAME_SOF2) ? FR_VER : (b == FRAME_SOF1 ? FR_SOF2 : FR_SOF1);
      break;
    case FR_VER:
      frVer = b;
      frState = (b == FRAME_VER) ? FR_TYPE : FR_SOF1;
      break;
    case FR_TYPE:
      frType = b;
      frState = FR_SEQ;
      break;
    case FR_SEQ:
      frSeq = b;
      frState = FR_LEN0;
      break;
    case FR_LEN0:
      frLen = b;
      frState = FR_LEN1;
      break;
    case FR_LEN1:
      frLen |= (uint16_t)b << 8;
      frPos = 0;
      if (frLen > sizeof(frPayload) - 1) {
        sendNak(frSeq, "len");
        resetFrameParser();
      } else {
        frState = (frLen == 0) ? FR_CRC0 : FR_PAYLOAD;
      }
      break;
    case FR_PAYLOAD:
      frPayload[frPos++] = b;
      if (frPos >= frLen) frState = FR_CRC0;
      break;
    case FR_CRC0:
      frCrcLo = b;
      frState = FR_CRC1;
      break;
    case FR_CRC1: {
      frCrc = (uint16_t)frCrcLo | ((uint16_t)b << 8);
      uint16_t crc = 0xFFFF;
      uint8_t meta[5] = { frVer, frType, frSeq, (uint8_t)(frLen & 0xFF), (uint8_t)(frLen >> 8) };
      for (int i = 0; i < 5; i++) crc = crc16Update(crc, meta[i]);
      for (uint16_t i = 0; i < frLen; i++) crc = crc16Update(crc, frPayload[i]);
      if (crc != frCrc) {
        sendNak(frSeq, "crc");
      } else if (frType == FRAME_CMD) {
        frPayload[frLen] = 0;
        String line((const char*)frPayload);
        line.trim();
        commandOk = true;
        if (line.length() > 0) handleLine(line);
        if (commandOk) {
          sendAck(frSeq);
        } else {
          sendNak(frSeq, "cmd");
        }
      } else {
        sendNak(frSeq, "type");
      }
      resetFrameParser();
      break;
    }
    default:
      resetFrameParser();
      break;
  }
}

// 时间表状态的线上写法：off/idle/active/yielded。
const char* schedStateName(uint8_t state) {
  switch (state) {
    case SSTATE_IDLE: return "idle";
    case SSTATE_ACTIVE: return "active";
    case SSTATE_YIELDED: return "yielded";
    default: return "off";
  }
}

bool parseSchedState(const String& text, uint8_t& out) {
  if (text.equalsIgnoreCase("off")) {
    out = SSTATE_OFF;
  } else if (text.equalsIgnoreCase("idle")) {
    out = SSTATE_IDLE;
  } else if (text.equalsIgnoreCase("active")) {
    out = SSTATE_ACTIVE;
  } else if (text.equalsIgnoreCase("yielded")) {
    out = SSTATE_YIELDED;
  } else {
    return false;
  }
  return true;
}

bool requestPending() {
  return reqAct != nullptr && (long)(reqUntilMs - millis()) > 0;
}

// 风速长按关智能后的 #DUTY 保护是否生效：电脑回 #SMART 后立即结束，最长 3 秒兜底。
bool smartOffGuardActive() {
  if (!smartOffGuard) return false;
  if ((long)(smartOffGuardUntil - millis()) <= 0) {
    smartOffGuard = false;
    return false;
  }
  return true;
}

// 开始一次设备请求：只置字段并上报，本地状态由调用者决定（请求类按键不改本地状态）。
// kseq 在本次上电内单调递增，0 保留给“没有请求”。
void beginRequest(const char* action) {
  reqSeq = (uint16_t)(reqSeq + 1);
  if (reqSeq == 0) reqSeq = 1;
  reqAct = action;
  reqUntilMs = millis() + REQ_WINDOW_MS;
  reqStateMs = millis();
}

void requestAction(const char* action) {
  beginRequest(action);
  forceDisplay();
  sendState();
}

void sendState() {
  if (!SerialBT.hasClient()) return;

  String state;
  state.reserve(704);
  state += "#STATE mode=";
  if (isManualMode()) {
    state += 'M';
  } else {
    state += String((int)mode);
  }
  state += " duty=";
  state += String((int)lroundf(currentDuty));
  // 基础和附加状态如实上报，电脑的模式行照这七个字段点亮
  state += " man=";
  state += String((int)cfg.manualDuty);
  state += " gear=";
  state += String((int)gearNo);
  state += " smart=";
  state += (direct == 1) ? '1' : '0';
  state += " sched=";
  state += (direct == 2) ? '1' : '0';
  state += " ssmart=";
  state += (direct == 2 && schedSmart) ? '1' : '0';
  state += " cal=";
  state += String((int)cal);
  state += " src=";
  state += lastSrc;
  state += " freq=";
  state += String((unsigned int)cfg.freqHz);
  state += " slots=";
  state += String((int)cfg.slotCount);

  for (int i = 0; i < cfg.slotCount; i++) {
    state += '|';
    state += cfg.slots[i].name;
    state += ';';
    for (int j = 0; j < POINTS; j++) {
      if (j > 0) state += ',';
      state += String((int)cfg.slots[i].pts[j].t);
      state += ':';
      state += String((int)cfg.slots[i].pts[j].d);
    }
  }

  state += " period=";
  state += String((int)cfg.periodSec);
  state += " offduty=";
  state += String((int)cfg.offDuty);
  // v3.3 追加字段：oled=屏幕开关；smaster/sstate=电脑下发的时间表状态（原样回显）；
  // v3.3.2 追加 paused=1/0（#PAUSE 暂停推送，旧 PC 忽略这个可选字段）；pc=1 表示电脑在线。
  // 设备按键请求只在 2 秒窗口内出现：kact=<动作> kseq=<序号>，电脑按 kseq 去重。
  state += " pc=1 paused=";
  state += pcPaused ? '1' : '0';
  state += " oled=";
  state += displayOn ? '1' : '0';
  state += " smaster=";
  state += (schedMaster != 0) ? '1' : '0';
  state += " sstate=";
  state += schedStateName(schedState);
  if (requestPending()) {
    state += " kact=";
    state += reqAct;
    state += " kseq=";
    state += String((int)reqSeq);
  }
  state += '\n';
  if (binaryMode) {
    sendFrame(FRAME_STATE, (const uint8_t*)state.c_str(), (uint16_t)state.length());
  } else {
    SerialBT.write((const uint8_t*)state.c_str(), state.length());
  }
}

void err(const char* reason) {
  commandOk = false;
  if (binaryMode) {
    sendFrame(FRAME_ERR, (const uint8_t*)reason, (uint16_t)strlen(reason));
    return;
  }

  char line[96];
  int n = snprintf(line, sizeof(line), "#ERR %s\n", reason);
  if (n > 0) {
    SerialBT.write((const uint8_t*)line, (size_t)n);
  }
}

// 200 ms（5 Hz）上报一次实际占空比与转速估算，供电脑端实时显示；
// 完整槽位/模式状态仍由 #STATE 每周期发送。
void sendRpm() {
  if (!SerialBT.hasClient()) return;
  int dutyInt = (int)lroundf(currentDuty);
  int rpmEstimate = (int)((dutyInt * FAN_MAX_RPM / 100.0f + 5.0f) / 10.0f) * 10;
  char line[32];
  int n = snprintf(line, sizeof(line), "#RPM %d %d\n", dutyInt, rpmEstimate);
  if (n <= 0) return;
  if (binaryMode) {
    sendFrame(FRAME_RPM, (const uint8_t*)line, (uint16_t)n);
  } else {
    SerialBT.write((const uint8_t*)line, (size_t)n);
  }
}

// ===== 协议解析 =====
bool parseCurve(const char* text, CurvePoint* pts) {
  char buf[96];
  if (strlen(text) >= sizeof(buf)) return false;
  strcpy(buf, text);

  char* save = nullptr;
  char* pair = strtok_r(buf, ",", &save);
  int n = 0;
  while (pair != nullptr && n < POINTS) {
    char* colon = strchr(pair, ':');
    if (colon == nullptr) return false;
    *colon = 0;
    int t = atoi(pair);
    int d = atoi(colon + 1);
    if (t < 0 || t > 100 || d < 0 || d > 100) return false;
    pts[n].t = (uint8_t)t;
    pts[n].d = (uint8_t)d;
    n++;
    pair = strtok_r(nullptr, ",", &save);
  }

  if (n != POINTS || pair != nullptr) return false;
  return validCurve(pts);
}

// 按名字找回槽位在新表里的序号，找不到返回 0。
uint8_t findSlotByName(const char* name) {
  for (int i = 0; i < cfg.slotCount; i++) {
    if (strncmp(cfg.slots[i].name, name, sizeof(cfg.slots[i].name)) == 0) {
      return (uint8_t)(i + 1);
    }
  }
  return 0;
}

// 槽位表换完之后对回基础和时间表目标：按名字找回新序号，被删的按决议处理，再生效并上报。
void resolveSlots(bool wasManual, const char* baseName, bool schedHadSlot, const char* schedName, uint8_t startDuty) {
  bool schedEnded = false;
  dropPreview();  // 换槽位表是电脑接管，未提交的预览作废
  endSmartHold();  // 换槽位表是电脑接管，智能离线结束后的保持值作废

  if (wasManual) {
    mode = manualModeIndex();
  } else {
    uint8_t found = findSlotByName(baseName);
    if (found != 0) {
      mode = found;
    } else {
      // 基础槽位被删：改成手动，起点和按键进手动一致，挡位身份清掉，来源记电脑
      mode = manualModeIndex();
      cfg.manualDuty = startDuty;
      gearNo = 0;
      lastSrc = 'p';
    }
  }

  if (schedHadSlot) {
    uint8_t found = findSlotByName(schedName);
    if (found != 0) {
      schedSlot = found;
    } else {
      // 时间表目标槽位被删：结束接管
      endSched();
      schedEnded = true;
    }
  }

  // 因目标被删而结束接管时和 #SCHED 0 一样走 2%/s，其余情况和原来一样立即生效
  updateControl(!schedEnded);
  forceDisplay();
  sendState();
  scheduleSave();
}

bool parseSlots(const String& arg) {
  // 复制槽位表之前记下基础槽位和时间表目标槽位的名字，之后按名字找回新序号；
  // 进手动的起点也要先用旧曲线算好。
  bool wasManual = isManualMode();
  char baseName[9] = {0};
  if (!wasManual && mode >= 1) {
    strncpy(baseName, cfg.slots[mode - 1].name, 8);
  }
  bool schedHadSlot = (direct == 2 && schedSlot >= 1 && schedSlot <= cfg.slotCount);
  char schedName[9] = {0};
  if (schedHadSlot) {
    strncpy(schedName, cfg.slots[schedSlot - 1].name, 8);
  }
  uint8_t startDuty = manualStartDuty();

  if (arg == "0") {
    cfg.slotCount = 0;
    resolveSlots(wasManual, baseName, schedHadSlot, schedName, startDuty);
    return true;
  }

  char buf[640];
  if (arg.length() >= sizeof(buf)) return false;
  arg.toCharArray(buf, sizeof(buf));

  char* save = nullptr;
  char* token = strtok_r(buf, "|", &save);
  if (token == nullptr) return false;
  int count = atoi(token);
  if (count < 1 || count > MAX_SLOTS) return false;

  SlotConfig temp[MAX_SLOTS];
  memset(temp, 0, sizeof(temp));

  for (int i = 0; i < count; i++) {
    token = strtok_r(nullptr, "|", &save);
    if (token == nullptr) return false;

    char* semi = strchr(token, ';');
    if (semi == nullptr || semi == token) return false;
    *semi = 0;
    char* name = token;
    char* curve = semi + 1;

    if (!validName(name)) return false;
    strncpy(temp[i].name, name, 8);
    temp[i].name[8] = 0;
    if (!parseCurve(curve, temp[i].pts)) return false;
  }

  if (strtok_r(nullptr, "|", &save) != nullptr) return false;

  memcpy(cfg.slots, temp, sizeof(temp));
  cfg.slotCount = (uint8_t)count;
  resolveSlots(wasManual, baseName, schedHadSlot, schedName, startDuty);
  return true;
}

// 把纯数字的 token 解析成整数并做范围检查；空串、带非数字或越界都返回 false。
// 新命令里 0 是有意义的取值，不能像 toInt 那样把非法输入当成 0。
bool parseDigits(const String& token, int minValue, int maxValue, int& out) {
  if (token.length() < 1 || token.length() > 3) return false;
  int value = 0;
  for (unsigned int i = 0; i < token.length(); i++) {
    char c = token[i];
    if (c < '0' || c > '9') return false;
    value = value * 10 + (c - '0');
  }
  if (value < minValue || value > maxValue) return false;
  out = value;
  return true;
}

// 手动基础对应的 mode 值
uint8_t manualModeIndex() {
  uint8_t m = cfg.slotCount + 1;
  return m < 1 ? 1 : m;
}

// 进手动的起点：一律取当前实际输出，避免按键/电脑进手动时输出跳变。
// 要在结束接管、换槽位表之前调用。（手动预览的起点按基础区分：只有真正的自由手动
// （无挡位、电脑在线、direct==0）取存储的 cfg.manualDuty，其余状态同样用这个当前输出
// 起点，见 enterPreview()。）
uint8_t manualStartDuty() {
  return (uint8_t)constrain((int)lroundf(currentDuty), 0, 100);
}

// 结束时间表接管：sched 相关字段一起清零，免得 #STATE 在 sched=0 时还带着上次的 ssmart。
void endSched() {
  if (direct == 2) direct = 0;
  schedSlot = 0;
  schedDuty = 0;
  schedSmart = false;
}

// 电脑重新接管基础、模式或接管状态：智能离线结束后的保持值作废
void endSmartHold() {
  offlineHoldDuty = -1.0f;
}

// #MODE M：自由手动（已是手动且没有挡位）沿用设计 manualDuty；
// 从槽位、从挡位进入时按进手动的起点规则改用当前输出。
void enterManual() {
  dropPreview();  // 电脑接管基础：未提交的预览作废
  bool wasManual = isManualMode();
  bool hadGear = gearNo > 0;
  uint8_t startDuty = manualStartDuty();
  endSched();  // 结束时间表接管；智能保持
  endSmartHold();  // 电脑明确改基础，智能离线结束后的保持值作废
  if (!wasManual || hadGear) {
    cfg.manualDuty = startDuty;
  }
  mode = manualModeIndex();
  gearNo = 0;
  lastSrc = 'p';
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

void setAutoMode(int n) {
  if (n < 1 || n > cfg.slotCount) {
    err("mode");
    return;
  }
  mode = (uint8_t)n;
  gearNo = 0;   // 离开手动
  dropPreview();  // 电脑接管基础：未提交的预览作废
  endSched();   // 结束时间表接管；智能保持
  endSmartHold();  // 电脑明确改基础，智能离线结束后的保持值作废
  lastSrc = 'p';
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

// 电脑把基础改成手动并设风速（#DUTY 作为基础时），和原来一样立即生效。
void pcManualSet(int value) {
  dropPreview();  // 电脑接管基础：未提交的预览作废
  endSmartHold();  // 电脑明确改基础，智能离线结束后的保持值作废
  if (!isManualMode()) {
    mode = manualModeIndex();
  }
  cfg.manualDuty = (uint8_t)constrain(value, 0, 100);
  gearNo = 0;
  lastSrc = 'p';
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

// 按键改完基础后的收尾：清掉智能离线结束后的保持值（改由基础接管）和 gearNo
// （进手动的是自定义值，离开手动不再算挡位），记来源为按键，立即生效、刷屏并上报。
// keepOfflineHold：模式键在保持值生效时传 true，保持值继续贯穿这次模式选择。
void keyBaseChanged(bool keepOfflineHold) {
  if (!keepOfflineHold) offlineHoldDuty = -1.0f;
  gearNo = 0;
  lastSrc = 'k';
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

// ===== 手动预览（v3.3）=====
// 预览只改暂存值，不改基础、不改输出。三种结束方式：
//   1) 5 秒无修改 → 取消，回原模式；
//   2) 5 秒有修改 → 提交为手动基础；
//   3) 风速长按 → 直接 0/100（keyManualSet）。
// 预览期间模式/智能/时间表/OLED 键全部忽略；SCHED 接管中风速键整体屏蔽，先按时间表键退出。
void dropPreview() {
  previewActive = false;
  previewDirty = false;
}

void cancelPreview() {
  bool wasActive = previewActive;
  dropPreview();
  if (wasActive) forceDisplay();
}

// 第一次短按：只进入预览。起点按当前基础区分：只有真正的自由手动（无挡位、电脑在线、
// 未开智能、非 SCHED 接管，此时 computeTarget 按基础取 cfg.manualDuty）取存储的
// 手动基础（预设值）；从槽位/挡位/智能/时间表/离线或暂停保持进入时取当前实际输出
// （manualStartDuty()，暂停/离线时即冻结值），提交后成为新的手动预设。
void enterPreview() {
  if (cal != 0) return;
  previewActive = true;
  previewDirty = false;
  // 只有真正的自由手动（无挡位、电脑在线、direct==0）从预设值起步；其余状态
  // （槽位/挡位/智能/时间表/离线或暂停保持）一律取切换瞬间的实际输出（暂停/离线时
  // 即冻结值），避免提交时输出从当前值跳到旧预设。提交后它成为新的手动预设。
  previewDuty = (isManualMode() && gearNo == 0 && direct == 0 && pcOnline()) ? cfg.manualDuty : manualStartDuty();
  previewDeadline = millis() + PREVIEW_TIMEOUT_MS;
  forceDisplay();
}

// 预览中 +/−：只改暂存值并按 5 的倍数对齐，输出不动；每次按键重置 5 秒。
void previewStep(int delta) {
  if (!previewActive || cal != 0) return;
  int start = (int)previewDuty;
  int next;
  if (start % PREVIEW_STEP == 0) {
    next = start + delta;
  } else if (delta > 0) {
    next = (start / PREVIEW_STEP + 1) * PREVIEW_STEP;  // 47/48 → 50
  } else {
    next = (start / PREVIEW_STEP) * PREVIEW_STEP;      // 47/48 → 45
  }
  next = constrain(next, 0, 100);
  // 按过 +/− 就算“已修改”（决策说明 2.1）：即使暂存值已经在 0/100 边界、这次按键不改变数值，
  // 5 秒后也提交手动基础，而不是回退原模式。
  previewDuty = (uint8_t)next;
  previewDirty = true;
  previewDeadline = millis() + PREVIEW_TIMEOUT_MS;
  forceDisplay();
}

// 把暂存值落到手动基础：设模式/手动值、清挡位、来源记按键，并自己完成刷屏与上报。
// 智能开着时保留智能（输出仍由智能按新基础控制）；时间表接管在预览中已被屏蔽，这里只兜底。
void applyPreviewBase() {
  previewActive = false;
  previewDirty = false;
  mode = manualModeIndex();
  cfg.manualDuty = previewDuty;
  gearNo = 0;
  lastSrc = 'k';
  endSmartHold();
  if (direct == 2) endSched();
  if (!pcOnline()) offlineManual = true;
  updateControl(true);
  scheduleSave();
  forceDisplay();
  sendState();
}

// 预览超时：有修改提交手动基础，无修改回退原模式（不结束 SCHED、不改基础/输出）。
void commitPreview() {
  if (!previewActive) return;
  if (!previewDirty) {
    cancelPreview();
    return;
  }
  beginRequest("manual");  // 先置请求，随后的 applyPreviewBase 上报的 #STATE 就带 kact/kseq
  applyPreviewBase();
}

void previewTick() {
  if (!previewActive) return;
  if ((long)(millis() - previewDeadline) < 0) return;
  if (previewDirty) {
    commitPreview();
  } else {
    cancelPreview();
  }
}

// 风速键长按：除校准和 SCHED 接管中外，立即 0/100 并关闭智能。
// “关闭智能”由电脑持久化 Smart.Enabled=false：设备发 smart_off 请求，同时本地先退出直控，
// 否则电脑的下一帧智能 #DUTY 会把输出顶回去。
void keyManualSet(int value) {
  if (cal != 0) return;
  if (direct == 2) return;  // SCHED 接管中屏蔽长按，必须先按时间表键退出
  bool smartOn = (direct == 1);
  dropPreview();  // 预览中长按：直接 0/100，不再走 5 秒提交
  uint8_t v = (uint8_t)constrain(value, 0, 100);
  endSched();
  endSmartHold();
  if (smartOn) {
    // 只在直控中退出时写 pcDuty：先让 computeTarget 立刻回 0/100，并挡住电脑在途的智能帧
    direct = 0;
    pcDuty = (float)v;
    smartOffGuard = true;
    smartOffGuardUntil = millis() + SMART_OFF_GUARD_MS;
  }
  mode = manualModeIndex();
  cfg.manualDuty = v;
  gearNo = 0;
  lastSrc = 'k';
  if (!pcOnline()) offlineManual = true;
  updateControl(true);
  scheduleSave();
  requestAction(smartOn ? "smart_off" : "manual");
}

void nextMode() {
  if (cal != 0) return;  // 校准期间输出归电脑管，按键忽略
  if (!pcOnline()) return;  // 满 20 秒离线后模式键短按忽略；长按开关屏照旧

  uint8_t startDuty = manualStartDuty();
  bool holdActive = offlineHoldActive();
  endSched();  // 时间表接管中先结束接管；智能保持

  // 智能离线结束后的保持值只由 offlineHoldDuty 维持，模式键不把它写成手动基础：
  // 槽位→槽位和手动→槽位都不改 manualDuty，只有最后一个槽位切到手动时才写。
  // 权衡：切到槽位时保持值继续生效，输出停在保持值、不落到离线风速；进入手动后也继续，
  // 直到调速键清掉它。这样按模式键既不会让风扇掉到离线风速，也不会为了保持风速改基础。
  if (cfg.slotCount == 0) {
    mode = 1;
  } else if (isManualMode()) {
    mode = 1;
  } else if (mode < cfg.slotCount) {
    mode = mode + 1;
  } else {
    cfg.manualDuty = startDuty;
    mode = manualModeIndex();
  }

  keyBaseChanged(holdActive);
  // v3.3：设备端基础变化用显式请求告知电脑（kact=mode），不再只靠 src=k。
  requestAction("mode");
}

// 频率只由电脑改：不碰模式/挡位/手动风速/来源，OFFLINE 继续保持 OFFLINE，输出不变。
// v3.3 起频率立即落 NVS，不再只靠 3 秒防抖，保证“记住”。
void setFrequency(int hz) {
  applyFrequency(hz);
  saveConfig();
  forceDisplay();
  sendState();
}

void handleCommand(const String& raw) {
  String line = raw;
  line.trim();

  if (line == "#GET") {
    lastContactMs = millis();
    sendState();
    return;
  }

  if (line == "#PING") {
    lastContactMs = millis();
    return;
  }

  int sp = line.indexOf(' ');
  if (sp <= 0) {
    err("cmd");
    return;
  }

  String cmd = line.substring(0, sp);
  String arg = line.substring(sp + 1);
  arg.trim();

  if (cmd == "#MODE") {
    // 暂停中控制层面等同 OFFLINE：电脑的 #MODE 一律拒收，避免暂停中被误发改写基础。
    if (pcPaused) {
      err("paused");
      return;
    }
    if (arg == "M" || arg == "m" || arg == "0") {
      lastContactMs = millis();
      enterManual();
      return;
    }
    long n = arg.toInt();
    if (n < 1 || n > cfg.slotCount) {
      err("mode");
      return;
    }
    lastContactMs = millis();
    setAutoMode((int)n);
    return;
  }

  if (cmd == "#DUTY") {
    // 暂停中不接收直控输出：暂停期间输出按离线规则保持，由 #PAUSE 0 后的对账重新下发。
    if (pcPaused) {
      err("paused");
      return;
    }
    long v = arg.toInt();
    if (v < 0 || v > 100) {
      err("duty");
      return;
    }
    lastContactMs = millis();
    // smart_off 保护窗口内也按直控处理：电脑可能还有一帧智能 #DUTY 在路上，
    // 那帧只能改 pcDuty，不能把手动基础从 0/100 改成别的值。
    if (direct != 0 || cal != 0 || smartOffGuardActive()) {
      // 电脑直控（校准、智能、开了智能的时段）：只改输出，基础不动，也不写 NVS。
      // 和原来一样立即生效：校准靠 #DUTY 0 停扇后只等几秒就测底噪，不能按 2%/s 慢慢降。
      pcDuty = (float)v;
      updateControl(true);
      forceDisplay();
      sendState();
    } else {
      pcManualSet((int)v);
    }
    return;
  }

  if (cmd == "#FREQ") {
    long v = arg.toInt();
    if (v < FREQ_MIN || v > FREQ_MAX) {
      err("freq");
      return;
    }
    lastContactMs = millis();
    setFrequency((int)v);
    return;
  }

  // 电脑端 OLED 开关（v3.3）。校准期间强制点亮：忽略关闭命令，只接受点亮。
  if (cmd == "#OLED") {
    int v = 0;
    if (!parseDigits(arg, 0, 1, v)) {
      err("oled");
      return;
    }
    lastContactMs = millis();
    if (v == 0 && cal != 0) return;
    displayOn = (v == 1);
    displayCleared = false;
    displayOfflineForceOn = false;  // 电脑明确下发屏幕状态，优先于离线强制点亮
    forceDisplay();
    sendState();
    return;
  }

  // 电脑暂停推送温度（协议 v4 v3.3.2 新增）：暂停不是断开，链路和蓝牙图标都保留。
  // 控制层面等同 OFFLINE：不跑智能、不保留时间表接管、不画时钟、风速键按离线规则进 MANUAL；
  // 显示层面把 Mode 行的 OFFLINE 换成 PAUSE。重复命令幂等，暂停期间其余电脑命令拒收。
  if (cmd == "#PAUSE") {
    int v = 0;
    if (!parseDigits(arg, 0, 1, v)) {
      err("pause");
      return;
    }
    lastContactMs = millis();
    if (v == 1) {
      if (!pcPaused) {
        pcPaused = true;
        dropPreview();
        offlineManual = false;
        migrateToOffline();  // 按离线规则结束智能/时间表/校准；不强制点亮屏幕
        updateControl(false);
        forceDisplay();
        sendState();
      }
    } else {
      // 恢复：清暂停与离线保持，输出和基础由电脑按自己的状态重新下发（与重连对账同一条路径）。
      // 暂停中开的预览一律丢弃：恢复后若让它在 5 秒到期时提交，就会把暂停期的设备端修改
      // 当成新的设备请求发给电脑（kact=manual），违反“暂停期修改不同步、恢复时按电脑状态覆盖”。
      dropPreview();
      pcPaused = false;
      offlineMode = false;
      offlineHoldDuty = -1.0f;
      offlineManual = false;
      updateControl(false);
      forceDisplay();
      sendState();
    }
    return;
  }

  // 时间表总开关与接管状态（v3.3）：电脑算好 sstate 下发，设备只负责画时钟并回显。
  // 格式：#SSTATE <off|idle|active|yielded> [0|1]，也接受 sstate=active smaster=1 的写法；
  // #SCHEDSTATE 是等价命令名，键名也接受 state=/master=。
  if (cmd == "#SSTATE" || cmd == "#SCHEDSTATE") {
    bool haveState = false;
    bool haveMaster = false;
    uint8_t newState = schedState;
    uint8_t newMaster = schedMaster;
    int pos = 0;
    while (pos < (int)arg.length()) {
      int next = arg.indexOf(' ', pos);
      if (next < 0) next = arg.length();
      String token = arg.substring(pos, next);
      token.trim();
      pos = next + 1;
      if (token.length() == 0) continue;
      int eq = token.indexOf('=');
      String value = (eq > 0) ? token.substring(eq + 1) : token;
      String key = (eq > 0) ? token.substring(0, eq) : String("");
      if (eq > 0 && (key.equalsIgnoreCase("smaster") || key.equalsIgnoreCase("master"))) {
        int m = 0;
        if (!parseDigits(value, 0, 1, m)) {
          err("sstate");
          return;
        }
        newMaster = (uint8_t)m;
        haveMaster = true;
      } else if (eq > 0 && (key.equalsIgnoreCase("sstate") || key.equalsIgnoreCase("state"))) {
        if (!parseSchedState(value, newState)) {
          err("sstate");
          return;
        }
        haveState = true;
      } else if (eq <= 0) {
        // 裸 token：既可能是状态词，也可能是电脑实际下发的第二个参数（总开关 0/1，如 "idle 1"）
        if (parseSchedState(value, newState)) {
          haveState = true;
        } else {
          int m = 0;
          if (!parseDigits(value, 0, 1, m)) {
            err("sstate");
            return;
          }
          newMaster = (uint8_t)m;
          haveMaster = true;
        }
      } else {
        err("sstate");
        return;
      }
    }
    if (!haveState) {
      err("sstate");
      return;
    }
    if (!haveMaster) newMaster = (newState == SSTATE_OFF) ? 0 : 1;
    lastContactMs = millis();
    schedState = newState;
    schedMaster = newMaster;
    forceDisplay();
    sendState();
    return;
  }

  if (cmd == "#PERIOD") {
    long v = arg.toInt();
    if (v < 1 || v > 60) {
      err("period");
      return;
    }
    lastContactMs = millis();
    cfg.periodSec = (uint8_t)v;
    lastPeriodMs = millis();
    periodHasData = false;
    sendState();
    scheduleSave();
    return;
  }

  if (cmd == "#OFFDUTY") {
    long v = arg.toInt();
    if (v < 0 || v > 100) {
      err("offduty");
      return;
    }
    lastContactMs = millis();
    cfg.offDuty = (uint8_t)v;
    // 在线时 offDuty 不参与输出；新的离线风速在下次断联迁移时作为保持值生效。
    // 保持值只在“在线→离线”边沿记一次，不在这里改。
    sendState();
    scheduleSave();
    return;
  }

  if (cmd == "#SLOTS") {
    lastContactMs = millis();
    if (!parseSlots(arg)) {
      err("slots");
    }
    return;
  }

  if (cmd == "#BASE") {
    // 暂停中不接收基础改写：恢复（#PAUSE 0）后由电脑重新下发。
    if (pcPaused) {
      err("paused");
      return;
    }
    int sp2 = arg.indexOf(' ');
    int gear = 0;
    int value = 0;
    // 序号 0..8（0 是自定义，1 以上是挡位序号），风速 0..100，两个 token 都必须是纯数字
    if (sp2 <= 0 ||
        !parseDigits(arg.substring(0, sp2), 0, 8, gear) ||
        !parseDigits(arg.substring(sp2 + 1), 0, 100, value)) {
      err("base");
      return;
    }
    lastContactMs = millis();
    dropPreview();  // 电脑接管基础：未提交的预览作废
    endSmartHold();  // 电脑明确改基础，智能离线结束后的保持值作废
    // 基础设为手动并带上挡位序号；direct 不变，智能或时间表继续叠在上面
    mode = manualModeIndex();
    cfg.manualDuty = (uint8_t)value;
    gearNo = (uint8_t)gear;
    lastSrc = 'p';
    updateControl(true);
    forceDisplay();
    sendState();
    scheduleSave();
    return;
  }

  if (cmd == "#SMART") {
    // 暂停中控制层面等同 OFFLINE：不跑智能，拒收 #SMART，恢复后由电脑重新下发。
    if (pcPaused) {
      err("paused");
      return;
    }
    int v = 0;
    if (!parseDigits(arg, 0, 1, v)) {
      err("smart");
      return;
    }
    lastContactMs = millis();
    dropPreview();  // 电脑接管智能：未提交的预览作废（和 #MODE/#BASE/#SCHED 一致）
    smartOffGuard = false;  // 电脑已回下发智能状态，风速长按的 #DUTY 保护到此结束
    endSmartHold();  // 电脑明确发智能命令，智能离线结束后的保持值作废
    if (v == 1) {
      // 进入直控前把 pcDuty 设为当前输出，保持到第一条 #DUTY，免得跳到上一次留下的旧值
      pcDuty = currentDuty;
      endSched();  // 若原来是时间表接管则一并结束
      direct = 1;
    } else if (direct == 1) {
      // 时间表接管（direct 为 2）不受影响
      direct = 0;
      updateControl(false);
    }
    forceDisplay();
    sendState();
    return;
  }

  if (cmd == "#SCHED") {
    // 暂停中不保留时间表接管：拒收 #SCHED（含结束接管），恢复后由电脑重新下发。
    if (pcPaused) {
      err("paused");
      return;
    }
    bool end = (arg == "0");
    int flag = 0;
    int slotNo = 0;
    int duty = 0;
    if (!end) {
      // 目标 s<槽位号> 或 d<风速>，空格后是该时段的智能开关
      int sp2 = arg.indexOf(' ');
      if (sp2 <= 0 || !parseDigits(arg.substring(sp2 + 1), 0, 1, flag)) {
        err("sched");
        return;
      }
      String target = arg.substring(0, sp2);
      char kind = (char)target[0];
      if (kind == 's' || kind == 'S') {
        if (!parseDigits(target.substring(1), 1, cfg.slotCount, slotNo)) {
          err("sched");
          return;
        }
      } else if (kind == 'd' || kind == 'D') {
        if (!parseDigits(target.substring(1), 0, 100, duty)) {
          err("sched");
          return;
        }
      } else {
        err("sched");
        return;
      }
    }

    lastContactMs = millis();
    dropPreview();  // 电脑接管/结束接管：未提交的预览作废
    endSmartHold();  // 时间表接管是电脑接管，智能离线结束后的保持值作废
    if (end) {
      endSched();
    } else {
      // 末位为 1 时输出取 pcDuty：先设为当前输出，保持到第一条 #DUTY
      if (flag == 1) pcDuty = currentDuty;
      direct = 2;
      schedSlot = (uint8_t)slotNo;
      schedDuty = (uint8_t)duty;
      schedSmart = (flag == 1);
    }
    updateControl(false);
    forceDisplay();
    sendState();
    return;
  }

  if (cmd == "#CAL") {
    // 暂停中不接收校准：校准由电脑接管输出，与暂停（控制=OFFLINE）冲突。
    if (pcPaused) {
      err("paused");
      return;
    }
    int v = 0;
    if (!parseDigits(arg, 0, 2, v)) {
      err("cal");
      return;
    }
    lastContactMs = millis();
    endSmartHold();  // 校准接管是电脑接管，智能离线结束后的保持值作废
    if (v == 0) {
      dropPreview();  // 校准结束：预览早已作废，这里只是兜底
      // 结束校准：把另存的 pcDuty 还回去，智能接着按校准前的输出跑
      if (cal != 0) {
        cal = 0;
        pcDuty = calSavedPcDuty;
        updateControl(false);
      }
    } else {
      // 校准开始时预览已修改：先提交手动基础，再让校准接管（无修改则直接丢弃预览）
      if (previewActive) {
        if (previewDirty) {
          applyPreviewBase();
        } else {
          dropPreview();
        }
      }
      // 校准开始时另存原来的 pcDuty（测底噪和校准之间切换时不覆盖）；
      // pcDuty 先设为当前输出，保持到第一条 #DUTY
      if (cal == 0) calSavedPcDuty = pcDuty;
      pcDuty = currentDuty;
      cal = (uint8_t)v;
      // 校准期间强制点亮：设备模式键长按也忽略，校准结束后由电脑重新下发 #OLED
      displayOn = true;
      displayCleared = false;
    }
    forceDisplay();
    sendState();
    return;
  }

  err("cmd");
}

void handleLine(const String& line) {
  markPcContact();  // 收到任何非空电脑行都算联系；首次联系置 pcSeen

  if (line == "#HELLO") {
    char hello[16];
    snprintf(hello, sizeof(hello), "#HELLO %d\n", PROTO_VERSION);
    SerialBT.print(hello);
    binaryMode = true;
    resetFrameParser();
    sendState();
    return;
  }

  if (line.startsWith("CPU")) {
    float value = line.substring(3).toFloat();
    if (!isnan(value)) {
      cpuValue = value;
      cpuValid = true;
      if (value > periodMaxCpu) periodMaxCpu = value;
      periodHasData = true;
      lastContactMs = millis();
    }
    return;
  }

  if (line.startsWith("GPU")) {
    float value = line.substring(3).toFloat();
    if (!isnan(value)) {
      gpuValue = value;
      gpuValid = true;
      if (value > periodMaxGpu) periodMaxGpu = value;
      periodHasData = true;
      lastContactMs = millis();
    }
    return;
  }

  if (line.startsWith("#")) {
    handleCommand(line);
  }
}

// ===== 按键（v3.3 映射）=====
// 物理顺序：风速− | 风速+ | 时间表 | 智能 | 模式
//   GPIO16 = 风速−    GPIO15 = 风速+    GPIO14 = 时间表
//   GPIO13 = 智能     GPIO12 = 模式
// 频率键已删除（频率只由电脑 #FREQ 修改）。
// 预览中只接受风速 +/− 和风速长按；SCHED 接管中风速键与模式短按屏蔽，先按时间表键退出。
void buttonShort(int index) {
  switch (index) {
    case 0:  // 模式：基础循环（SCHED 接管中屏蔽，退出接管用时间表键）
      if (previewActive || cal != 0 || !pcOnline() || direct == 2) return;
      nextMode();
      break;
    case 1:  // 智能：只发请求，本地不改 direct/schedSmart
      if (previewActive || cal != 0 || !pcOnline()) return;
      requestAction(direct == 2 ? "ssmart" : "smart");
      break;
    case 2:  // 时间表：短按切换当前时段接管（进入/退出+让出），只发请求
      if (previewActive || cal != 0 || !pcOnline()) return;
      requestAction("sched");
      break;
    case 3:  // 风速+：第一下只进预览，之后 +5 只改暂存值
      if (cal != 0) return;
      if (direct == 2) return;
      if (previewActive) {
        previewStep(PREVIEW_STEP);
      } else {
        enterPreview();
      }
      break;
    case 4:  // 风速−：同上，−5
      if (cal != 0) return;
      if (direct == 2) return;
      if (previewActive) {
        previewStep(-PREVIEW_STEP);
      } else {
        enterPreview();
      }
      break;
  }
}

void buttonLong(int index) {
  switch (index) {
    case 0:  // 模式长按：OLED 开关；预览/校准忽略，SCHED 中允许
      // 离线时也允许按键开关：断连/上电只强制点亮一次，之后用户仍可自己关屏。
      // 连接期间以电脑端状态为准，重连时由电脑重新下发 #OLED。
      if (previewActive || cal != 0) return;
      // 按键切屏是用户的明确选择，结束离线强制点亮；取反按“当前可见状态”算：
      // 离线强制点亮期间 displayOn 可能仍是 0，直接取反会把用户想关的屏幕反而设成开。
      displayOn = !(displayOn || displayOfflineForceOn);
      displayOfflineForceOn = false;
      displayCleared = false;
      forceDisplay();
      sendState();
      break;
    case 1:  // 智能长按：只在 SCHED 接管中请求“保存当前 ssmart 到条目”
      if (previewActive || cal != 0 || !pcOnline() || direct != 2) return;
      requestAction("ssmartsave");
      break;
    case 2:  // 时间表长按：切换全局 ScheduleMasterEnabled，只发请求
      if (previewActive || cal != 0 || !pcOnline()) return;
      requestAction("schedmaster");
      break;
    case 3:  // 风速+ 长按：除校准和 SCHED 外立即 100%
      if (cal != 0 || direct == 2) return;
      keyManualSet(100);
      break;
    case 4:  // 风速− 长按：除校准和 SCHED 外立即 0%
      if (cal != 0 || direct == 2) return;
      keyManualSet(0);
      break;
  }
}

void handleButtons(unsigned long now) {
  for (int i = 0; i < 5; i++) {
    bool reading = digitalRead(BTN_PINS[i]) == HIGH;

    if (reading != lastFlickerState[i]) {
      lastDebounceTime[i] = now;
    }

    if ((now - lastDebounceTime[i]) > DEBOUNCE_MS) {
      if (reading != buttonStates[i]) {
        buttonStates[i] = reading;
        if (buttonStates[i]) {
          buttonPressTimes[i] = now;
        } else {
          if (now - buttonPressTimes[i] >= LONGPRESS_MS) {
            buttonLong(i);
          } else {
            buttonShort(i);
          }
        }
      }
    }

    lastFlickerState[i] = reading;
  }
}

// ===== OLED =====
// 左下角两个 9×9 槽位：蓝牙 x=0..8（实际 7×9 图，左右各 1px 空，调用时传 x=1）、
// 时钟 x=9..17。都在 y=54..62，底部对齐。
void drawBluetoothIcon(int x, int y) {
  // 7×9 蓝牙线稿：竖脊居中，两条斜线交叉，上下各一小段接到脊线两端
  display.drawLine(x + 3, y + 0, x + 3, y + 8, SSD1306_WHITE);
  display.drawLine(x + 3, y + 0, x + 6, y + 2, SSD1306_WHITE);
  display.drawLine(x + 6, y + 2, x + 0, y + 6, SSD1306_WHITE);
  display.drawLine(x + 0, y + 2, x + 6, y + 6, SSD1306_WHITE);
  display.drawLine(x + 6, y + 6, x + 3, y + 8, SSD1306_WHITE);
}

// 9×9 时钟：SSTATE_OFF 不画；IDLE 轮廓；ACTIVE 实心（指针镂空）；YIELDED 轮廓+暂停条。
// (x,y) 是 9×9 槽位左上角，圆心在 (x+4, y+4)、半径 4。
void drawClockIcon(int x, int y, uint8_t state) {
  if (state == SSTATE_OFF) return;
  int cx = x + 4;
  int cy = y + 4;
  if (state == SSTATE_ACTIVE) {
    display.fillCircle(cx, cy, 4, SSD1306_WHITE);
    // 指针用黑色“刻”出来，实心圆里能看出 12 点和 3 点方向
    display.drawLine(cx, cy - 3, cx, cy, SSD1306_BLACK);
    display.drawLine(cx, cy, cx + 3, cy, SSD1306_BLACK);
  } else {
    display.drawCircle(cx, cy, 4, SSD1306_WHITE);
    if (state == SSTATE_YIELDED) {
      // 两条暂停竖条
      display.drawLine(cx - 1, cy - 1, cx - 1, cy + 1, SSD1306_WHITE);
      display.drawLine(cx + 1, cy - 1, cx + 1, cy + 1, SSD1306_WHITE);
    } else {
      // 12 点 + 3 点方向的指针
      display.drawLine(cx, cy, cx, cy - 2, SSD1306_WHITE);
      display.drawLine(cx, cy, cx + 2, cy, SSD1306_WHITE);
    }
  }
}

// 预览/编辑标记：居中的 6 辐条星号（类似字体 '*'，但按 9×8 行高居中，不像字形那样偏上）。
// 三条线都过中心 (x+4, y+3)：竖线 + 两条对角线，占 x+1..x+7、y+0..y+6。
void drawPresetStar(int x, int y) {
  display.drawLine(x + 4, y + 0, x + 4, y + 6, SSD1306_WHITE);
  display.drawLine(x + 1, y + 1, x + 7, y + 5, SSD1306_WHITE);
  display.drawLine(x + 7, y + 1, x + 1, y + 5, SSD1306_WHITE);
}

void updateDisplay() {
  if (!displayOn && !displayOfflineForceOn) {
    if (!displayCleared) {
      display.clearDisplay();
      display.display();
      displayCleared = true;
    }
    return;
  }

  display.clearDisplay();
  display.setCursor(0, 0);
  display.print(F("Mode: "));
  if (!pcLinked()) {
    // 链路没连上：上电从未连接，或链路断开已满 3 秒（防抖窗口内 linkUp 仍为真，不闪 OFFLINE）。
    // 离线后按过风速键、已经提交成手动的（offlineManual），要和暂停/20 秒离线路径一样显示 MANUAL。
    if (offlineManual) {
      display.print(F("MANUAL"));
    } else {
      display.print(F("OFFLINE"));
    }
  } else if (!pcOnlineForDisplay() && offlineManual) {
    // 离线（含暂停）后被按键转过：一直显示 MANUAL，直到电脑恢复在线
    display.print(F("MANUAL"));
  } else if (pcPaused) {
    // 电脑暂停推送：控制等同 OFFLINE，但链路还在，Mode 行 PAUSE 且保留蓝牙图标
    display.print(F("PAUSE"));
  } else if (!pcOnlineForDisplay()) {
    // 蓝牙还连着但满 20 秒没有电脑联系（防抖窗口内冻结在断开那一刻，不提前切）
    display.print(F("OFFLINE"));
  } else if (cal == 1) {
    display.print(F("CALIB"));
  } else if (cal == 2) {
    display.print(F("AMBIENT"));
  } else if (previewActive) {
    // 手动预览：星标是唯一的编辑提示，不显示 EDIT
    display.print(F("MANUAL"));
  } else if (direct == 2) {
    // 时间表接管：显示实际采纳的目标基础（槽位 2/3 NAME 或 GEAR），+ 取决于该时段 ssmart
    if (schedSlot >= 1 && schedSlot <= cfg.slotCount) {
      display.print((int)schedSlot);
      display.print('/');
      display.print((int)cfg.slotCount);
      display.print(' ');
      display.print(cfg.slots[schedSlot - 1].name);
    } else {
      display.print(F("GEAR"));
    }
    if (schedSmart) display.print('+');
  } else {
    // 其余如实显示基础，全局智能开着时在后面加 +
    if (isManualMode()) {
      if (gearNo > 0) {
        display.print(F("GEAR"));
      } else {
        display.print(F("MANUAL"));
      }
    } else {
      display.print((int)mode);
      display.print('/');
      display.print((int)cfg.slotCount);
      display.print(' ');
      display.print(cfg.slots[mode - 1].name);
    }
    if (direct == 1) display.print('+');
  }
  display.println();
  display.println();

  // 预览期间 Fan 行显示暂存值（实际输出不变），否则显示实时输出。
  int dutyInt = previewActive ? (int)previewDuty : (int)lroundf(currentDuty);
  int rpmEstimate = (int)((dutyInt * FAN_MAX_RPM / 100.0f + 5.0f) / 10.0f) * 10;
  // 固定列："Fan:" 占 4 字符，duty 右对齐 3 位 → '%' 固定在字符 7；
  // 空格后 rpm 右对齐 4 位 → "RPM" 固定在字符 13。整行 16 字符。
  // 0-99% 由补位形成冒号后的空格；100% 时冒号紧贴数字，保证单位不移动。
  char fanLine[24];
  snprintf(fanLine, sizeof(fanLine), "Fan:%3d%% %4dRPM", dutyInt, rpmEstimate);
  display.println(fanLine);

  // 预览期间在 Fan 行（y=16）最右侧画闪烁的小星形：约 250 ms 一个相位的亮/灭。
  // 文字只到第 16 字符（x≈96），星形占 x 118..126，和 Fan 行同一竖向中心。
  if (previewActive && ((millis() / 250UL) % 2UL) == 0UL) {
    drawPresetStar(118, 16);
  }

  // 温度右对齐 4 位，冒号后固定一格；100.0 会占 5 字符，GPU 列右移 1 格，但仍在 21 字符内。
  // 没连接、满 20 秒离线或该路还没收到数据时显示 "  --"（与 %4.1f 同宽）。
  char cpuPart[8];
  char gpuPart[8];
  if (pcOnlineForDisplay() && cpuValid) {
    snprintf(cpuPart, sizeof(cpuPart), "%4.1f", cpuValue);
  } else {
    snprintf(cpuPart, sizeof(cpuPart), "  --");
  }
  if (pcOnlineForDisplay() && gpuValid) {
    snprintf(gpuPart, sizeof(gpuPart), "%4.1f", gpuValue);
  } else {
    snprintf(gpuPart, sizeof(gpuPart), "  --");
  }
  char tempLine[32];
  snprintf(tempLine, sizeof(tempLine), "CPU: %s GPU: %s", cpuPart, gpuPart);
  display.println(tempLine);

  display.println();
  display.print(F("       hi~ o(*^v^*)O"));

  // 左下角：蓝牙（只在“电脑在线”或暂停时画：20 秒心跳超时/满 3 秒离线与 OFFLINE 一起消失；
  // 3 秒防抖窗口内用冻结快照，不提前消失；暂停不是断开，图标保留）+
  // 时间表时钟（只按 pcOnlineForDisplay() 画：暂停与 3 秒离线自然不画，防抖窗口内冻结不提前消失；
  // 校准期间按“已让出”画）
  if (pcOnlineForDisplay() || pcPaused) {
    drawBluetoothIcon(1, 54);
  }
  if (pcOnlineForDisplay()) {
    drawClockIcon(9, 54, cal != 0 ? (uint8_t)SSTATE_YIELDED : schedState);
  }

  display.display();
}

void forceDisplay() {
  updateDisplay();
  lastDisplayMs = millis();
}

// ===== 主流程 =====

// 离线迁移：20 秒心跳超时、3 秒链路离线、#PAUSE 1 三处共用，每个离线周期只跑一次
// （!pcOnline() && !offlineMode 才动作，不在每个 tick 重写保持值）。
// 顺序固定为：记保持值 → 结束智能/时间表/校准 → pcDuty 落到 offDuty → 上报。
void migrateToOffline() {
  if (pcOnline() || offlineMode) return;
  // 校准中的保持值取离线风速（它可能是 PC 测底噪时的 0%），其余取当时的实际输出。
  offlineHoldDuty = (cal != 0) ? (float)cfg.offDuty : currentDuty;
  offlineMode = true;
  // 20 秒心跳离线与 3 秒断链表现一致：强制点亮屏幕（哪怕电脑在线时下发过 #OLED 0）。
  // 但点亮只走 displayOfflineForceOn，不改 displayOn：链路还在，下面的 sendState() 会把 oled 如实
  // 报给仍活着的电脑会话；若直接改 displayOn，电脑会按“设备模式键长按”把用户保存的关屏偏好改成开。
  // #PAUSE 1 也走这条迁移，但暂停不是断开，屏幕状态必须保持用户/电脑最后设定的值。
  if (!pcPaused) {
    displayOfflineForceOn = true;
    displayCleared = false;
  }
  // 不清 offlineManual：若按键恰好落在“刚离线、迁移还没来得及跑”的窄窗口里，
  // 那次按键已经把状态转成 MANUAL，不能被这次迁移覆盖回 OFFLINE。
  direct = 0;
  schedSmart = false;
  schedSlot = 0;
  schedDuty = 0;
  cal = 0;
  cpuValid = false;
  gpuValid = false;
  // 不清 hasLastT：温度显示已由 cpuValid/gpuValid 控制，保留离线前的曲线温度，
  // 让重连后基础/时间表槽位直接按原温度出风，不会先掉到离线风速。
  dropPreview();  // 预览中掉线：不提交，避免离线迁移后突然跳到暂存值
  pcDuty = (float)cfg.offDuty;
  forceDisplay();
  // 让仍按 smart=1 跑的电脑尽快看到 smart=0，避免它继续下发的智能 #DUTY 被当成基础设置
  sendState();
}

// 新会话（真正离线后重新上线，或上电首次连接）：整套会话状态重置。
// 3 秒防抖窗口内的瞬断不会走到这里，所以不会误清校准/接管/预览/请求序号。
void beginPcSession() {
  binaryMode = false;
  resetFrameParser();
  rxLen = 0;
  // 上一个会话留下的校准、智能和时间表接管一律清掉，回到基础；
  // 电脑握手收到首帧 #STATE 后会按自己的开关和时间表重新下发。
  // direct 在这里直接清零：endSched 只结束时间表接管，会保留智能，#MODE、#BASE 和按键靠它。
  // 智能离线结束后的保持值不在这里清：lastContactMs 还没刷新，清了会让随后的
  // updateControl(false) 从保持值掉向离线风速；改由 200 ms 节拍里“离线变在线”的边沿清。
  cal = 0;
  direct = 0;
  endSched();
  dropPreview();  // 上一个会话留下的预览不跨连接
  reqAct = nullptr;  // 上个会话没发完的请求不跨连接重放（电脑按 kseq 去重；reqSeq 永不重置）
  smartOffGuard = false;  // 新会话：#DUTY 保护由电脑重新下发 #SMART 决定
  schedState = SSTATE_OFF;  // 时间表状态由电脑重新下发
  schedMaster = 0;
  pcPaused = false;  // 暂停只在电脑明确 #PAUSE 1 时成立，新会话从未暂停开始
  offlineManual = false;
  displayOfflineForceOn = false;  // 新会话按电脑随后下发的 #OLED 对账，不沿用离线强制点亮
  pcDuty = currentDuty;
  updateControl(false);
  forceDisplay();
  sendState();
}

// 真正离线（链路断开满 LINK_DEBOUNCE_MS）：清暂停与离线手动标记，强制点亮屏幕，
// 并按离线规则迁移一次。蓝牙图标/时钟/Mode 行 OFFLINE 都在这之后由 updateDisplay 一起切换。
void endPcSession() {
  pcPaused = false;
  offlineManual = false;
  binaryMode = false;
  // 预览无条件丢弃：migrateToOffline() 在 offlineMode 已为 true（暂停中或已满 20 秒）时会提前返回，
  // 不能指望它来清预览；否则断链满 3 秒后预览仍会到期提交，改基础、写 NVS，
  // 且离线界面的 Fan 行还在显示暂存值，与实际输出不一致。
  dropPreview();
  // 断开/未连接时设备必须点亮屏幕（电脑端状态只在连接期间有效）
  displayOn = true;
  displayCleared = false;
  displayOfflineForceOn = false;  // 真正的亮屏已由 displayOn 表达，不再叠加离线覆盖
  migrateToOffline();
  forceDisplay();
}

void setup() {
  Serial.begin(115200);
  SerialBT.begin(BT_NAME);
  SerialBT.setTimeout(100);

  prefs.begin("cooler", false);
  loadConfig();

  mode = cfg.modeIndex;
  if (cfg.slotCount == 0) {
    mode = 1;
  } else if (mode < 1) {
    mode = 1;
  } else if (mode > cfg.slotCount + 1) {
    mode = cfg.slotCount + 1;
  }

  // gearNo 在 loadConfig 之后读出；基础不是手动或值大于 8 时作废
  gearNo = prefs.getUChar("gear", 0);
  if (!isManualMode() || gearNo > 8) {
    gearNo = 0;
  }

  for (int i = 0; i < 5; i++) {
    pinMode(BTN_PINS[i], INPUT_PULLDOWN);
  }

  // 上电先按离线态运行：输出直接取离线风速，不用 NVS 里的模式/手动值决定；
  // mode 仍从 NVS 恢复，只作为首次连上电脑前的基础，Mode 行从第一帧起就是 OFFLINE。
  pcSeen = false;
  offlineMode = true;
  offlineManual = false;
  cpuValid = false;
  gpuValid = false;
  offlineHoldDuty = (float)cfg.offDuty;
  currentDuty = (float)cfg.offDuty;
  targetDuty = currentDuty;
  applyFrequency(cfg.freqHz);
  applyPwm();

  if (!display.begin(SSD1306_SWITCHCAPVCC, 0x3C)) {
    Serial.println(F("SSD1306 allocation failed"));
    for (;;) {
    }
  }
  display.clearDisplay();
  display.setTextSize(1);
  display.setTextColor(SSD1306_WHITE);
  display.setCursor(0, 0);
  display.print(F("CoolerMonitor"));
  display.display();

  lastContactMs = millis();
  lastPeriodMs = millis();
  lastRampMs = millis();
  lastControlMs = millis();
  lastDisplayMs = 0;
  forceDisplay();

  Serial.println("The device started, now you can pair it with Bluetooth!");
}

void loop() {
  unsigned long now = millis();

  // 必须先处理客户端连接/断开，再读数据；否则 PC 的 #HELLO 可能先于
  // 首次 hasClient 检测，导致随后又把 binaryMode 重置成 ASCII。
  // v3.3.2：链路断开走 3 秒防抖。hasClient() 由真变假只复位半帧解析器，cal/direct/preview/
  // binaryMode/请求序号全部保留；3 秒内恢复 = 同一会话（不闪 OFFLINE、不重发状态）；
  // 满 3 秒才真正离线：linkUp=false + endPcSession() 一次性切换。
  bool rawClient = SerialBT.hasClient();
  if (rawClient) {
    if (!linkUp) {
      // 上电首次连接，或真正离线后的重新上线：只在“离线→上线”这个边界开新会话
      linkUp = true;
      beginPcSession();
    } else if (!lastRawClient) {
      // 3 秒防抖窗口内的物理重连（hasClient() 假→真、linkUp 仍为真）：只复位传输层，
      // 会话状态（cal/direct/preview/reqSeq/schedState/offlineMode/offlineHoldDuty）全部保留。
      // 电脑重开串口后首帧是 ASCII #HELLO，必须先摘掉上一会话的 binaryMode，
      // 否则 #HELLO 会先被下面的 feedBinary() 吃掉，握手永远完不成。
      binaryMode = false;
      resetFrameParser();
      rxLen = 0;
    }
    linkDownPending = false;
  } else if (linkUp) {
    if (!linkDownPending) {
      linkDownPending = true;
      linkDownAt = now;
      // 冻结显示用的在线快照（此刻的显示状态）；控制仍走 pcOnline()。
      linkDownOnline = pcOnline();
      resetFrameParser();
      rxLen = 0;
      // 防抖窗口可能正好撞上 20 秒心跳到期：先把“此刻实际输出”记成离线保持值，但不清任何会话状态。
      // 3 秒内恢复就是同一会话（在线时保持值不参与输出，随后电脑对账的基础命令会清掉它）；
      // 满 3 秒则由 endPcSession 的 migrateToOffline 沿用，窗口内不会先掉到离线风速。
      if (!offlineMode && offlineHoldDuty < 0.0f) {
        offlineHoldDuty = (cal != 0) ? (float)cfg.offDuty : currentDuty;
      }
    } else if ((now - linkDownAt) >= LINK_DEBOUNCE_MS) {
      linkUp = false;
      linkDownPending = false;
      endPcSession();
    }
  }
  // 两拍都要记录，才能在 rawClient 由真变假时留下下降沿，供下一次上升沿判定使用
  lastRawClient = rawClient;

  // 非阻塞行缓冲：蓝牙可能把一行拆成多个包，绝不能在 loop 里等换行。
  while (SerialBT.available()) {
    int raw = SerialBT.read();
    if (raw < 0) break;
    uint8_t b = (uint8_t)raw;
    if (binaryMode) {
      feedBinary(b);
      continue;
    }

    char c = (char)b;
    if (c == '\n') {
      rxLine[rxLen] = '\0';
      if (rxLen > 0) {
        String line(rxLine);
        line.trim();
        if (line.length() > 0) {
          handleLine(line);
        }
      }
      rxLen = 0;
    } else if (c != '\r') {
      if (rxLen < sizeof(rxLine) - 1) {
        rxLine[rxLen++] = c;
      } else {
        rxLen = 0;
        err("line");
      }
    }
  }

  handleButtons(now);
  previewTick();  // 预览 5 秒到期：无修改回退、有修改提交

  if ((now - lastPeriodMs) >= ((unsigned long)cfg.periodSec * 1000UL)) {
    if (periodHasData) {
      lastT = max(periodMaxCpu, periodMaxGpu);
      hasLastT = true;
    }
    periodHasData = false;
    periodMaxCpu = -1000.0f;
    periodMaxGpu = -1000.0f;
    lastPeriodMs = now;
    updateControl(false);
    sendState();
  }

  // 200 ms 控制/遥测：降速仍按真实 dt 限制在 2%/s，#RPM 提升到 5 Hz。
  if ((now - lastRampMs) >= 200UL) {
    lastRampMs = now;

    // 20 秒宽限期结束、从在线变离线：每个离线周期只迁移一次（migrateToOffline 内部判断）。
    // 防抖窗口内（linkDownPending）先不迁移：蓝牙已经断了，这条 20 秒路径不该抢先清校准/接管/预览，
    // 3 秒内恢复要能当作同一会话；窗口到期由 endPcSession() 统一迁移。
    if (!pcOnline() && !linkDownPending) {
      migrateToOffline();
    } else if (pcOnline() && offlineMode) {
      // 离线后电脑重新联系上：清保持值和离线手动标记，温度重新等电脑推送；
      // Mode 回到电脑下发的模式，由电脑重新对账。
      offlineMode = false;
      offlineHoldDuty = -1.0f;
      offlineManual = false;
      // 电脑重新在线：20 秒离线时的强制点亮覆盖结束（正常情况下 markPcContact 已先清掉，这里兜底）
      if (displayOfflineForceOn) {
        displayOfflineForceOn = false;
        displayCleared = false;
      }
      cpuValid = false;
      gpuValid = false;
      // 不清 hasLastT：规格只要求温度显示回到“等电脑推送”，
      // 曲线沿用上一次温度是 v3.1.0 的既有行为，避免重连后先掉到离线风速。
      forceDisplay();
    }

    // 设备请求窗口内每 250 ms 重发一次 #STATE（电脑按 kseq 去重）；窗口到期后字段消失。
    if (reqAct != nullptr) {
      if ((long)(reqUntilMs - now) <= 0) {
        reqAct = nullptr;
      } else if ((now - reqStateMs) >= REQ_RESEND_MS) {
        reqStateMs = now;
        sendState();
      }
    }

    updateControl(false);
    sendRpm();
  }

  if (dirty && (now - dirtyMs) >= SAVE_DELAY_MS) {
    saveConfig();
    dirty = false;
  }

  if ((now - lastDisplayMs) >= DISPLAY_INTERVAL_MS) {
    // 强制点亮已移到 endPcSession()：3 秒防抖窗口内不闪屏，满 3 秒才和 OFFLINE 一起切。
    lastDisplayMs = now;
    updateDisplay();
  }
}

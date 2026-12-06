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
const unsigned long DEBOUNCE_MS = 50;
const unsigned long LONGPRESS_MS = 500;
const unsigned long OFFLINE_MS = 20000;
const unsigned long SAVE_DELAY_MS = 3000;
const unsigned long DISPLAY_INTERVAL_MS = 150;
const int FREQ_MIN = 400;
const int FREQ_MAX = 40000;
const int FREQ_DEFAULT = 15000;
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
uint8_t frPayload[520];
uint8_t frCrcLo = 0;
uint16_t frCrc = 0;
unsigned long lastRampMs = 0;
unsigned long lastControlMs = 0;
unsigned long lastDisplayMs = 0;
bool displayOn = true;
bool displayCleared = false;
bool dirty = false;
unsigned long dirtyMs = 0;
bool lastClient = false;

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

bool pcOnline() {
  return (millis() - lastContactMs) <= OFFLINE_MS;
}

// 智能是否正叠在基础上：智能开着，或时间表时段开了智能。决定进手动的起点。
bool smartActive() {
  return direct == 1 || (direct == 2 && schedSmart);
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
// 输出目标的优先级：校准 > 时间表（没开智能） > 电脑直控 > 智能离线结束后的保持值 > 基础。
float computeTarget() {
  // 1. 校准接管：输出由电脑下发的 pcDuty 决定
  if (cal != 0) {
    return pcOnline() ? pcDuty : (float)cfg.offDuty;
  }

  // 2. 时间表接管且该时段没开智能：按目标槽位的曲线或固定风速出风
  if (direct == 2 && !schedSmart) {
    if (schedSlot != 0) {
      // 规则与槽位模式一致：目标越界、没有温度或离线都按 offDuty
      if (!pcOnline() || !hasLastT || schedSlot > cfg.slotCount) {
        return cfg.offDuty;
      }
      return evaluateCurve(cfg.slots[schedSlot - 1].pts, lastT);
    }
    return (float)schedDuty;
  }

  // 3. 智能，或时间表接管且该时段开了智能：电脑直控
  if (direct != 0) {
    if (pcOnline()) return pcDuty;
    // 全局智能离线：等 200 ms 节拍做离线迁移前的短暂间隙也先保持当前输出，
    // 避免按键或周期 tick 先把输出推到 offDuty
    if (direct == 1) return currentDuty;
    return (float)cfg.offDuty;
  }

  // 4. 智能离线结束后保持的输出：智能结束时记下的就是当时的 currentDuty
  if (offlineHoldActive()) {
    return offlineHoldDuty;
  }

  // 5. 按基础：手动用 manualDuty，槽位用曲线
  if (isManualMode()) {
    return cfg.manualDuty;
  }

  if (!pcOnline() || !hasLastT) {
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

void sendState() {
  if (!SerialBT.hasClient()) return;

  String state;
  state.reserve(512);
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
  state += " pc=1\n";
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

// 进手动的起点：智能（含开了智能的时段）在跑且有温度时，取当前槽位曲线在当前温度下的值，
// 免得把智能的输出当成基准；否则取当前输出，保证输出不跳。要在结束接管、换槽位表之前调用。
uint8_t manualStartDuty() {
  if (smartActive() && hasLastT && mode >= 1 && mode <= cfg.slotCount) {
    return (uint8_t)constrain((int)lroundf(evaluateCurve(cfg.slots[mode - 1].pts, lastT)), 0, 100);
  }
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

// #MODE M：已是手动就沿用 manualDuty，从槽位进入按进手动的起点规则取值。
void enterManual() {
  bool wasManual = isManualMode();
  uint8_t startDuty = manualStartDuty();
  endSched();  // 结束时间表接管；智能保持
  endSmartHold();  // 电脑明确改基础，智能离线结束后的保持值作废
  if (!wasManual) {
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

// 调速键的公共部分：结束时间表接管，基础是槽位时先按起点规则变成手动；
// 智能离线结束后已有保持值时，手动基础也从保持的输出起步。返回加减前的手动风速。
int keyEnterManual() {
  uint8_t startDuty = manualStartDuty();
  endSched();  // 结束时间表接管；智能保持
  // 智能结束后保持值优先：基础已经是手动也从它起步，不在过时的 manualDuty 上加减
  if (!isManualMode() || offlineHoldActive()) {
    cfg.manualDuty = startDuty;
  }
  mode = manualModeIndex();
  return cfg.manualDuty;
}

// 调速键短按：加减 5。
void manualStep(int delta) {
  if (cal != 0) return;  // 校准期间输出归电脑管，按键忽略
  int start = keyEnterManual();
  cfg.manualDuty = (uint8_t)constrain(start + delta, 0, 100);
  keyBaseChanged(false);
}

// 调速键长按：直接设为 100 或 0。
void keyManualSet(int value) {
  if (cal != 0) return;  // 校准期间输出归电脑管，按键忽略
  keyEnterManual();
  cfg.manualDuty = (uint8_t)constrain(value, 0, 100);
  keyBaseChanged(false);
}

void nextMode() {
  if (cal != 0) return;  // 校准期间输出归电脑管，按键忽略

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
}

void setFrequency(int hz) {
  applyFrequency(hz);
  forceDisplay();
  sendState();
  scheduleSave();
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
    long v = arg.toInt();
    if (v < 0 || v > 100) {
      err("duty");
      return;
    }
    lastContactMs = millis();
    if (direct != 0 || cal != 0) {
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
    // 上面刚刷新过 lastContactMs，离线判断实际不会成立；新的离线风速由下一个 200 ms 节拍
    // 按现有优先级生效。智能离线结束后的保持值也在 200 ms 节拍的离线分支里处理，不在这里改。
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
    int v = 0;
    if (!parseDigits(arg, 0, 1, v)) {
      err("smart");
      return;
    }
    lastContactMs = millis();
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
    int v = 0;
    if (!parseDigits(arg, 0, 2, v)) {
      err("cal");
      return;
    }
    lastContactMs = millis();
    endSmartHold();  // 校准接管是电脑接管，智能离线结束后的保持值作废
    if (v == 0) {
      // 结束校准：把另存的 pcDuty 还回去，智能接着按校准前的输出跑
      if (cal != 0) {
        cal = 0;
        pcDuty = calSavedPcDuty;
        updateControl(false);
      }
    } else {
      // 校准开始时另存原来的 pcDuty（测底噪和校准之间切换时不覆盖）；
      // pcDuty 先设为当前输出，保持到第一条 #DUTY
      if (cal == 0) calSavedPcDuty = pcDuty;
      pcDuty = currentDuty;
      cal = (uint8_t)v;
    }
    forceDisplay();
    sendState();
    return;
  }

  err("cmd");
}

void handleLine(const String& line) {
  if (line == "#HELLO") {
    SerialBT.print(F("#HELLO 3\n"));
    binaryMode = true;
    resetFrameParser();
    sendState();
    return;
  }

  if (line.startsWith("CPU")) {
    float value = line.substring(3).toFloat();
    if (!isnan(value)) {
      cpuValue = value;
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

// ===== 按键 =====
void buttonShort(int index) {
  switch (index) {
    case 0:
      nextMode();
      break;
    case 1:
      setFrequency((int)cfg.freqHz + 200);
      break;
    case 2:
      setFrequency((int)cfg.freqHz - 200);
      break;
    case 3:
      manualStep(5);
      break;
    case 4:
      manualStep(-5);
      break;
  }
}

void buttonLong(int index) {
  switch (index) {
    case 0:
      displayOn = !displayOn;
      displayCleared = false;
      forceDisplay();
      break;
    case 1:
    case 2:
      setFrequency(FREQ_DEFAULT);
      break;
    case 3:
      keyManualSet(100);
      break;
    case 4:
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
void drawBluetoothIcon(int x, int y) {
  // 缩到与一行文字同高（8px）的蓝牙线稿，放在右上角
  display.drawLine(x + 4, y + 0, x + 4, y + 8, SSD1306_WHITE);
  display.drawLine(x + 2, y + 2, x + 6, y + 6, SSD1306_WHITE);
  display.drawLine(x + 6, y + 6, x + 4, y + 8, SSD1306_WHITE);
  display.drawLine(x + 4, y + 0, x + 6, y + 2, SSD1306_WHITE);
  display.drawLine(x + 6, y + 2, x + 2, y + 6, SSD1306_WHITE);
}

void updateDisplay() {
  if (!displayOn) {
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
  if (cal == 1) {
    display.print(F("CALIB"));
  } else if (cal == 2) {
    display.print(F("AMBIENT"));
  } else if (direct == 2) {
    // 时间表接管压过基础；该时段开了智能再带 +
    display.print(F("SCHED"));
    if (schedSmart) display.print('+');
  } else {
    // 其余如实显示基础，智能开着时在后面加 +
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

  int dutyInt = (int)lroundf(currentDuty);
  int rpmEstimate = (int)((dutyInt * FAN_MAX_RPM / 100.0f + 5.0f) / 10.0f) * 10;
  // 固定列："Fan:" 占 4 字符，duty 右对齐 3 位 → '%' 固定在字符 7；
  // 空格后 rpm 右对齐 4 位 → "RPM" 固定在字符 13。整行 16 字符。
  // 0-99% 由补位形成冒号后的空格；100% 时冒号紧贴数字，保证单位不移动。
  char fanLine[24];
  snprintf(fanLine, sizeof(fanLine), "Fan:%3d%% %4dRPM", dutyInt, rpmEstimate);
  display.println(fanLine);

  // "Frequency: " 占 11 字符，频率右对齐 5 位 → "Hz" 固定在字符 16。整行 18 字符。
  char freqLine[24];
  snprintf(freqLine, sizeof(freqLine), "Frequency: %5uHz", (unsigned int)cfg.freqHz);
  display.println(freqLine);

  // 温度右对齐 4 位，冒号后固定一格；100.0 会占 5 字符，GPU 列右移 1 格，但仍在 21 字符内。
  char tempLine[32];
  snprintf(tempLine, sizeof(tempLine), "CPU: %4.1f GPU: %4.1f", cpuValue, gpuValue);
  display.println(tempLine);

  display.println();
  display.println();
  display.print(F("        hi~ o(*^v^*)O"));

  if (SerialBT.hasClient()) {
    drawBluetoothIcon(120, 0);
  }

  display.display();
}

void forceDisplay() {
  updateDisplay();
  lastDisplayMs = millis();
}

// ===== 主流程 =====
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

  currentDuty = isManualMode() ? (float)cfg.manualDuty : (float)cfg.offDuty;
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
  bool client = SerialBT.hasClient();
  if (client && !lastClient) {
    binaryMode = false;
    resetFrameParser();
    rxLen = 0;
    // 新连接：上一个会话留下的校准、智能和时间表接管一律清掉，回到基础；
    // 电脑握手收到首帧 #STATE 后会按自己的开关和时间表重新下发。
    // direct 在这里直接清零：endSched 只结束时间表接管，会保留智能，#MODE、#BASE 和按键靠它。
    // 智能离线结束后的保持值不在这里清：lastContactMs 还没刷新，清了会让随后的
    // updateControl(false) 从保持值掉向离线风速；改由 200 ms 节拍的在线分支清。
    cal = 0;
    direct = 0;
    endSched();
    pcDuty = currentDuty;
    updateControl(false);
    forceDisplay();
    sendState();
  }
  if (!client) {
    binaryMode = false;
    resetFrameParser();
  }
  lastClient = client;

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
    if (!pcOnline()) {
      // 电脑离线：全局智能在这里结束并建立保持值，输出停在当时的值，之后按键直接在这个值上加减。
      // 校准期间离线不保持校准输出（它可能是 PC 测底噪时的 0%），保持值取离线风速。
      // 顺序固定为：记保持值 → 结束智能 → 结束校准 → pcDuty 落到 offDuty；
      // 最后的 updateControl(false) 从 currentDuty 起步，降速仍受 2%/s 限制。
      if (direct == 1) {
        offlineHoldDuty = (cal != 0) ? (float)cfg.offDuty : currentDuty;
        direct = 0;
        forceDisplay();
        // 让仍按 smart=1 跑的电脑尽快看到 smart=0，避免它继续下发的智能 #DUTY 被当成基础设置
        sendState();
      }
      // 校准在离线后结束，免得一直停在 CALIB/AMBIENT、按键也被忽略
      if (cal != 0) {
        cal = 0;
        forceDisplay();
      }
      pcDuty = (float)cfg.offDuty;
    } else {
      // 电脑在线时保持值不再生效，避免旧保持值在下一次离线时复活
      offlineHoldDuty = -1.0f;
    }
    updateControl(false);
    sendRpm();
  }

  if (dirty && (now - dirtyMs) >= SAVE_DELAY_MS) {
    saveConfig();
    dirty = false;
  }

  if ((now - lastDisplayMs) >= DISPLAY_INTERVAL_MS) {
    lastDisplayMs = now;
    updateDisplay();
  }
}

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
float computeTarget() {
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

bool parseSlots(const String& arg) {
  if (arg == "0") {
    cfg.slotCount = 0;
    mode = 1;
    updateControl(true);
    forceDisplay();
    sendState();
    scheduleSave();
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

  bool wasManual = isManualMode();
  memcpy(cfg.slots, temp, sizeof(temp));
  cfg.slotCount = (uint8_t)count;

  if (wasManual) {
    mode = cfg.slotCount + 1;
  } else if (mode > cfg.slotCount) {
    mode = cfg.slotCount + 1;
  }
  if (mode < 1) mode = 1;
  if (mode > cfg.slotCount + 1) mode = cfg.slotCount + 1;

  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
  return true;
}

void enterManual() {
  if (!isManualMode()) {
    cfg.manualDuty = (uint8_t)constrain((int)lroundf(currentDuty), 0, 100);
  }
  mode = cfg.slotCount + 1;
  if (mode < 1) mode = 1;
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
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

void manualSet(int value) {
  if (!isManualMode()) {
    mode = cfg.slotCount + 1;
    if (mode < 1) mode = 1;
  }
  cfg.manualDuty = (uint8_t)constrain(value, 0, 100);
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

void manualStep(int delta) {
  if (!isManualMode()) {
    int start = (int)lroundf(currentDuty);
    mode = cfg.slotCount + 1;
    if (mode < 1) mode = 1;
    cfg.manualDuty = (uint8_t)constrain(start + delta, 0, 100);
  } else {
    cfg.manualDuty = (uint8_t)constrain((int)cfg.manualDuty + delta, 0, 100);
  }
  updateControl(true);
  forceDisplay();
  sendState();
  scheduleSave();
}

void setFrequency(int hz) {
  applyFrequency(hz);
  forceDisplay();
  sendState();
  scheduleSave();
}

void nextMode() {
  if (cfg.slotCount == 0) {
    mode = 1;
  } else if (isManualMode()) {
    mode = 1;
  } else if (mode < cfg.slotCount) {
    mode = mode + 1;
  } else {
    cfg.manualDuty = (uint8_t)constrain((int)lroundf(currentDuty), 0, 100);
    mode = cfg.slotCount + 1;
  }

  updateControl(true);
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
    manualSet((int)v);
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
    if (!isManualMode() && !pcOnline()) {
      updateControl(true);
    }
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

  err("cmd");
}

void handleLine(const String& line) {
  if (line == "#HELLO") {
    SerialBT.print(F("#HELLO 2\n"));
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
      manualSet(100);
      break;
    case 4:
      manualSet(0);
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
  if (isManualMode()) {
    display.print(F("MANUAL"));
  } else {
    display.print((int)mode);
    display.print('/');
    display.print((int)cfg.slotCount);
    display.print(' ');
    display.print(cfg.slots[mode - 1].name);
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

  // 两列数值固定对齐，标签统一英文冒号+空格。常规两位数温度整行 19 字符。
  // 100.0 会占 5 字符，GPU 列右移 1 格，但仍在 21 字符内。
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

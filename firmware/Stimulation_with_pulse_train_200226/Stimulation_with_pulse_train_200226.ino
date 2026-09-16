#include <Arduino.h>
#include <stdlib.h>
#include <string.h>

static const int NUM_CH = 6;

// L298N mapping
static const uint8_t OUT1[NUM_CH] = {2, 4, 6, 8, 10, 12};  // + side
static const uint8_t OUT2[NUM_CH] = {3, 5, 7, 9, 11, 13};  // - side

// LEDs
static const uint8_t LEDPIN[NUM_CH] = {A0, A1, A2, A3, A4, A5};

static inline void forceOutputsLow(uint8_t ch) {
  digitalWrite(OUT1[ch], LOW);
  digitalWrite(OUT2[ch], LOW);
}

struct StimParams {
  float freqHz = 0.0f;
  uint16_t pulseMs = 0;        // per phase
  float cycleHr = 0.0f;
  float intervalHr = 0.0f;
  bool run = false;

  enum MainState : uint8_t { IDLE, CYCLE, INTERVAL } mainState = IDLE;
  uint32_t cycleStartMs = 0;
  uint32_t intervalStartMs = 0;
  uint32_t cycleLenMs = 0;
  uint32_t intervalLenMs = 0;

  bool trainEnabled = false;
  uint32_t trainOnMs = 1000;
  uint32_t trainOffMs = 9000;
  bool trainOnState = true;
  uint32_t trainStateStartMs = 0;

  // NEW: latch the current train gating decision (computed once per loop)
  bool trainAllowNow = true;

  uint32_t periodMs = 0;
  uint32_t nextPulseStartMs = 0;

  enum PulseState : uint8_t { P_IDLE, P_POS, P_GAP, P_NEG } pulseState = P_IDLE;
  uint32_t pulseStateStartMs = 0;
};

struct LedParams {
  bool enabled = false;
  bool ledOn = false;
  uint32_t periodMs = 0;
  uint32_t onMs = 0;
  uint32_t periodStartMs = 0;
};

StimParams chans[NUM_CH];
LedParams leds[NUM_CH];

static inline int idxFromLetter(char c) {
  c = toupper(c);
  if (c < 'A' || c > 'F') return -1;
  return (int)(c - 'A');
}

static void stopChannel(int chIdx) {
  if (chIdx < 0 || chIdx >= NUM_CH) return;

  StimParams &S = chans[chIdx];
  S.run = false;
  S.mainState = StimParams::IDLE;
  S.pulseState = StimParams::P_IDLE;
  S.trainOnState = true;
  S.trainAllowNow = true;

  forceOutputsLow((uint8_t)chIdx);

  leds[chIdx].enabled = false;
  leds[chIdx].ledOn = false;
  digitalWrite(LEDPIN[chIdx], LOW);

  Serial.print("Channel ");
  Serial.print((char)('A' + chIdx));
  Serial.println(" STOPPED");
}

static void stopAll() {
  for (int i = 0; i < NUM_CH; i++) stopChannel(i);
  Serial.println("All channels STOPPED.");
}

static void applyLedTimingFromStim(int chIdx) {
  if (chIdx < 0 || chIdx >= NUM_CH) return;

  if (chans[chIdx].freqHz <= 0.0f || chans[chIdx].pulseMs == 0) {
    leds[chIdx].enabled = false;
    leds[chIdx].ledOn = false;
    digitalWrite(LEDPIN[chIdx], LOW);
    return;
  }

  leds[chIdx].enabled = true;
  leds[chIdx].periodMs = (uint32_t)(1000.0f / chans[chIdx].freqHz);
  if (leds[chIdx].periodMs < 1) leds[chIdx].periodMs = 1;

  uint32_t onMs = (uint32_t)(50.0f * (float)chans[chIdx].pulseMs);
  if (onMs > leds[chIdx].periodMs) onMs = leds[chIdx].periodMs;
  leds[chIdx].onMs = onMs;

  leds[chIdx].periodStartMs = millis();
  leds[chIdx].ledOn = false;
  digitalWrite(LEDPIN[chIdx], LOW);
}

static bool armChannel(int chIdx,
                       float freqHz, uint16_t pulseMs,
                       float cycleHr, float intervalHr,
                       bool trainEnabled, float trainOnS, float trainOffS) {
  if (chIdx < 0 || chIdx >= NUM_CH) return false;

  StimParams &S = chans[chIdx];

  S.freqHz = freqHz;
  S.pulseMs = pulseMs;
  S.cycleHr = cycleHr;
  S.intervalHr = intervalHr;

  S.run = (freqHz > 0.0f && pulseMs > 0 && cycleHr > 0.0f);
  if (!S.run) { stopChannel(chIdx); return false; }

  S.periodMs = (uint32_t)(1000.0f / S.freqHz);
  if (S.periodMs < 1) S.periodMs = 1;

  S.cycleLenMs = (uint32_t)(S.cycleHr * 3600000.0f);
  S.intervalLenMs = (uint32_t)(S.intervalHr * 3600000.0f);

  S.trainEnabled = trainEnabled;
  if (S.trainEnabled) {
    uint32_t onMs  = (uint32_t)(trainOnS  * 1000.0f);
    uint32_t offMs = (uint32_t)(trainOffS * 1000.0f);
    if (onMs < 1) onMs = 1;
    S.trainOnMs = onMs;
    S.trainOffMs = offMs; // can be 0
  } else {
    S.trainOnMs = 1000;
    S.trainOffMs = 9000;
  }
  S.trainOnState = true;
  S.trainStateStartMs = millis();
  S.trainAllowNow = true;

  uint32_t now = millis();
  S.mainState = StimParams::CYCLE;
  S.cycleStartMs = now;
  S.intervalStartMs = 0;

  S.pulseState = StimParams::P_IDLE;
  S.nextPulseStartMs = now;
  S.pulseStateStartMs = 0;

  forceOutputsLow((uint8_t)chIdx);
  applyLedTimingFromStim(chIdx);

  Serial.print("ARM ");
  Serial.print((char)('A' + chIdx));
  Serial.print(" freq="); Serial.print(S.freqHz);
  Serial.print(" pulseMs="); Serial.print(S.pulseMs);
  Serial.print(" cycleHr="); Serial.print(S.cycleHr);
  Serial.print(" intHr="); Serial.print(S.intervalHr);
  if (S.trainEnabled) {
    Serial.print(" trainOnS="); Serial.print(trainOnS);
    Serial.print(" trainOffS="); Serial.print(trainOffS);
  }
  Serial.println();
  return true;
}

// --- serial line buffer ---
static const uint16_t LINE_BUF_SZ = 128;
static char lineBuf[LINE_BUF_SZ];
static uint16_t linePos = 0;

static void rtrim(char *s) {
  int n = (int)strlen(s);
  while (n > 0 && (s[n-1] == '\r' || s[n-1] == '\n' || s[n-1] == ' ' || s[n-1] == '\t')) {
    s[n-1] = '\0';
    n--;
  }
}

static void ltrim_ptr(char* &p) {
  while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') p++;
}

static bool equalsIgnoreCase(const char* a, const char* b) {
  while (*a && *b) {
    char ca = tolower(*a++);
    char cb = tolower(*b++);
    if (ca != cb) return false;
  }
  return (*a == '\0' && *b == '\0');
}

static void printChannelState(int chIdx) {
  Serial.print("STATE ");
  Serial.print((char)('A' + chIdx));
  Serial.println(chans[chIdx].run ? " ARMED" : " STOPPED");
}

static void printAllChannelStates() {
  Serial.print("STATE ALL");
  for (int i = 0; i < NUM_CH; i++) {
    Serial.print(' ');
    Serial.print((char)('A' + i));
    Serial.print('=');
    Serial.print(chans[i].run ? "ARMED" : "STOPPED");
  }
  Serial.println();
}

static void printAck(char channel, const char *state) {
  Serial.print("ACK ");
  Serial.print(channel);
  Serial.print(' ');
  Serial.println(state);
}

static void printAllStoppedAck() {
  Serial.println("ACK ALL STOPPED");
}

static void printError(char channel, const char *reason) {
  Serial.print("ERR ");
  Serial.print(channel);
  Serial.print(' ');
  Serial.println(reason);
}

static void processLine(char *s) {
  rtrim(s);
  char *p = s;
  ltrim_ptr(p);
  if (*p == '\0') return;

  if (equalsIgnoreCase(p, "STATUS ALL") || equalsIgnoreCase(p, "STATUS")) {
    printAllChannelStates();
    return;
  }
  if (strlen(p) == 8 &&
      tolower(p[0]) == 's' && tolower(p[1]) == 't' &&
      tolower(p[2]) == 'a' && tolower(p[3]) == 't' &&
      tolower(p[4]) == 'u' && tolower(p[5]) == 's' && p[6] == ' ') {
    int statusIdx = idxFromLetter(p[7]);
    if (statusIdx >= 0) printChannelState(statusIdx);
    else printError('?', "UNKNOWN_CHANNEL");
    return;
  }

  if (equalsIgnoreCase(p, "STOP"))  { stopAll(); printAllStoppedAck(); return; }
  if (equalsIgnoreCase(p, "STOPA")) { stopChannel(0); printAck('A', "STOPPED"); return; }
  if (equalsIgnoreCase(p, "STOPB")) { stopChannel(1); printAck('B', "STOPPED"); return; }
  if (equalsIgnoreCase(p, "STOPC")) { stopChannel(2); printAck('C', "STOPPED"); return; }
  if (equalsIgnoreCase(p, "STOPD")) { stopChannel(3); printAck('D', "STOPPED"); return; }
  if (equalsIgnoreCase(p, "STOPE")) { stopChannel(4); printAck('E', "STOPPED"); return; }
  if (equalsIgnoreCase(p, "STOPF")) { stopChannel(5); printAck('F', "STOPPED"); return; }

  // Tokenize: "<ch> <freq> <pulse> <cycleHr> <intervalHr> [trainOnS trainOffS]"
  char *save = nullptr;
  char *tok0 = strtok_r(p, " \t", &save);
  if (!tok0 || strlen(tok0) != 1) { printError('?', "UNKNOWN_COMMAND"); return; }

  char ch = toupper(tok0[0]);
  int idx = idxFromLetter(ch);
  if (idx < 0) { printError('?', "UNKNOWN_CHANNEL"); return; }

  const int MAXTOK = 7;
  const char* tok[MAXTOK] = {0};
  int n = 0;
  while (n < MAXTOK && (tok[n] = strtok_r(nullptr, " \t", &save)) != nullptr) n++;

  if (n < 4) {
    Serial.println("Parse error: need 4 params.");
    printError(ch, "NEED_4_PARAMETERS");
    return;
  }

  float freqHz = (float)atof(tok[0]);
  int pulseMsInt = atoi(tok[1]);
  float cycleHr = (float)atof(tok[2]);
  float intervalHr = (float)atof(tok[3]);

  bool trainEnabled = false;
  float trainOnS = 0.0f, trainOffS = 0.0f;
  if (n >= 6) {
    trainEnabled = true;
    trainOnS  = (float)atof(tok[4]);
    trainOffS = (float)atof(tok[5]);
  }

  bool armed = armChannel(idx,
                          freqHz,
                          (uint16_t)((pulseMsInt < 0) ? 0 : pulseMsInt),
                          cycleHr,
                          intervalHr,
                          trainEnabled,
                          trainOnS,
                          trainOffS);
  if (armed) printAck(ch, "ARMED");
  else printError(ch, "INVALID_PARAMETERS");
}

static void handleSerial() {
  while (Serial.available() > 0) {
    char c = (char)Serial.read();
    if (c == '\n') {
      lineBuf[linePos] = '\0';
      processLine(lineBuf);
      linePos = 0;
    } else if (c == '\r') {
      // ignore
    } else {
      if (linePos < LINE_BUF_SZ - 1) lineBuf[linePos++] = c;
      else linePos = 0; // overflow -> reset
    }
  }
}

static bool trainAllowsStim(StimParams &S, uint32_t now) {
  if (!S.trainEnabled) return true;

  uint32_t elapsed = now - S.trainStateStartMs;

  if (S.trainOnState) {
    if (elapsed >= S.trainOnMs) {
      S.trainOnState = false;
      S.trainStateStartMs = now;
      return false;
    }
    return true;
  } else {
    if (elapsed >= S.trainOffMs) {
      S.trainOnState = true;
      S.trainStateStartMs = now;
      return true;
    }
    return false;
  }
}

static void loopChannelStim(int ch, uint32_t now) {
  StimParams &S = chans[ch];

  if (!S.run) {
    forceOutputsLow((uint8_t)ch);
    S.mainState = StimParams::IDLE;
    S.pulseState = StimParams::P_IDLE;
    S.trainAllowNow = true;
    return;
  }

  if (S.mainState == StimParams::CYCLE) {
    if ((uint32_t)(now - S.cycleStartMs) >= S.cycleLenMs) {
      S.mainState = StimParams::INTERVAL;
      S.intervalStartMs = now;

      // SAFETY OFF immediately
      forceOutputsLow((uint8_t)ch);
      S.pulseState = StimParams::P_IDLE;
      S.nextPulseStartMs = now + 1;
      S.trainAllowNow = false;
      return;
    }
  } else if (S.mainState == StimParams::INTERVAL) {
    forceOutputsLow((uint8_t)ch);
    S.pulseState = StimParams::P_IDLE;
    S.trainAllowNow = false;

    if (S.intervalLenMs == 0 || (uint32_t)(now - S.intervalStartMs) >= S.intervalLenMs) {
      S.mainState = StimParams::CYCLE;
      S.cycleStartMs = now;

      S.trainOnState = true;
      S.trainStateStartMs = now;

      S.nextPulseStartMs = now;
      S.pulseState = StimParams::P_IDLE;
      S.trainAllowNow = true;
    }
    return;
  } else {
    forceOutputsLow((uint8_t)ch);
    S.trainAllowNow = false;
    return;
  }

  // In cycle: compute train gating ONCE per loop and LATCH it
  S.trainAllowNow = trainAllowsStim(S, now);

  // In cycle: apply train gating
  if (!S.trainAllowNow) {
    forceOutputsLow((uint8_t)ch);
    S.pulseState = StimParams::P_IDLE;
    S.nextPulseStartMs = now + 1;
    return;
  }

  // Biphasic non-blocking scheduler:
  if (S.periodMs == 0) S.periodMs = 1;

  switch (S.pulseState) {
    case StimParams::P_IDLE:
      forceOutputsLow((uint8_t)ch);
      if (now >= S.nextPulseStartMs) {
        digitalWrite(OUT1[ch], HIGH);
        digitalWrite(OUT2[ch], LOW);
        S.pulseState = StimParams::P_POS;
        S.pulseStateStartMs = now;
      }
      break;

    case StimParams::P_POS:
      if ((uint32_t)(now - S.pulseStateStartMs) >= (uint32_t)S.pulseMs) {
        forceOutputsLow((uint8_t)ch);
        S.pulseState = StimParams::P_GAP;
        S.pulseStateStartMs = now;
      }
      break;

    case StimParams::P_GAP:
      if ((uint32_t)(now - S.pulseStateStartMs) >= 1UL) {
        digitalWrite(OUT1[ch], LOW);
        digitalWrite(OUT2[ch], HIGH);
        S.pulseState = StimParams::P_NEG;
        S.pulseStateStartMs = now;
      }
      break;

    case StimParams::P_NEG:
      if ((uint32_t)(now - S.pulseStateStartMs) >= (uint32_t)S.pulseMs) {
        forceOutputsLow((uint8_t)ch);
        S.pulseState = StimParams::P_IDLE;

        uint32_t used = (uint32_t)(2UL * (uint32_t)S.pulseMs + 1UL);
        if (S.periodMs > used) S.nextPulseStartMs = now + (S.periodMs - used);
        else S.nextPulseStartMs = now + 1;
      }
      break;
  }
}

static void loopChannelLed(int ch, uint32_t now) {
  StimParams &S = chans[ch];
  LedParams &L = leds[ch];

  // Blink LED ONLY when:
  // - channel is running AND in active cycle AND
  // - (train disabled OR train currently ON)
  bool activeCycle = (S.run && S.mainState == StimParams::CYCLE);
  bool ledShouldBlink = activeCycle && L.enabled && ( !S.trainEnabled || S.trainAllowNow ) && (L.periodMs > 0);

  if (!ledShouldBlink) {
    // Force OFF whenever:
    // - not running, or in INTERVAL, or train OFF window
    if (L.ledOn) { L.ledOn = false; digitalWrite(LEDPIN[ch], LOW); }
    else digitalWrite(LEDPIN[ch], LOW);

    // Reset blink phase so it restarts cleanly when train turns ON again
    L.periodStartMs = now;
    return;
  }

  uint32_t t = now - L.periodStartMs;
  if (t < L.onMs) {
    if (!L.ledOn) { L.ledOn = true; digitalWrite(LEDPIN[ch], HIGH); }
  } else if (t < L.periodMs) {
    if (L.ledOn) { L.ledOn = false; digitalWrite(LEDPIN[ch], LOW); }
  } else {
    L.periodStartMs = now;
    if (L.onMs > 0) { L.ledOn = true; digitalWrite(LEDPIN[ch], HIGH); }
    else { L.ledOn = false; digitalWrite(LEDPIN[ch], LOW); }
  }
}

void setup() {
  Serial.begin(115200);
  Serial.setTimeout(20);

  for (int ch = 0; ch < NUM_CH; ch++) {
    pinMode(OUT1[ch], OUTPUT);
    pinMode(OUT2[ch], OUTPUT);
    forceOutputsLow((uint8_t)ch);

    pinMode(LEDPIN[ch], OUTPUT);
    digitalWrite(LEDPIN[ch], LOW);

    chans[ch] = StimParams();
    leds[ch] = LedParams();
  }

  Serial.println("READY. Format:");
  Serial.println("A <freqHz> <pulseMs> <cycleHr> <intervalHr> [trainOn_s trainOff_s]");
  Serial.println("STOP / STOPA..STOPF");
  Serial.println("STATUS / STATUS ALL / STATUS A..F");
}

void loop() {
  handleSerial();

  uint32_t now = millis();
  for (int ch = 0; ch < NUM_CH; ch++) {
    loopChannelStim(ch, now);
    loopChannelLed(ch, now);
  }
}

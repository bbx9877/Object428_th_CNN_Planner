#pragma once
#include <stdint.h>

#pragma pack(push, 4)

static const uint32_t SBX_MAGIC   = 0x54483037u; // "TH07"
static const uint32_t SBX_VERSION = 1u;

static const int SBX_MAX_BULLETS       = 1025;
static const int SBX_MAX_C2            = 1024;
static const int SBX_MAX_ENEMIES       = 64;
static const int SBX_MAX_TRAIL_ENEMIES = 32;
static const int SBX_MAX_TRAIL_HIST    = 96;
static const int SBX_MAX_LASERS        = 64;
static const int SBX_MAX_ITEMS         = 1100;

struct ShmBullet {
    int32_t  slot;
    uint16_t state;
    uint16_t exFlags;
    int32_t  sp;
    int32_t  c2Idx; // -1 if no C2 payload
    float    x, y, vx, vy;
    float    hw, hh, vmul;
    uint8_t  bulletH;
    uint8_t  grazed; // Bullet+0xC01: 0=ungrazed, 1=already grazed (backwards-compat with pad[0])
    uint8_t  pad[2];
}; // 48 bytes

struct ShmC2Cmd {
    float    spd;
    float    ang;
    int32_t  dur;
    int32_t  loop;
    uint32_t type;
    int32_t  flag;
}; // 24 bytes

struct ShmC2 {
    int32_t  bulletIdx; // index in ShmBullet[]
    float    angle;
    float    speed;
    uint16_t moreFlags;
    uint16_t pad0;
    int32_t  curCmdIdx;
    float    sprPx;
    int32_t  u0;
    int32_t  u1, d1;
    float    ax, ay;
    int32_t  u2, d2;
    float    dA, dS;
    int32_t  u3, d3;
    float    a3, s3;
    int32_t  maxT3, m3;
    float    s4;
    int32_t  bCnt4, bMax4;
    ShmC2Cmd cmds[5];
}; // 216 bytes

struct ShmEnemy {
    float   x, y, vx, vy, hw, hh;
    uint8_t moveMode, interpEasing, mirror, disableMove;
    uint8_t trailFlags, hasEx, enFlags, pad1; // enFlags: bit0=pending(non-contact visible), bit1=isBoss
    float   velX, velY;
    float   angle, angleVel;
    float   orbitAngle, orbitAngleVel;
    float   speed, accel;
    float   orbitRadius, orbitRadialVel;
    float   interpX, interpY;
    float   interpStartX, interpStartY;
    int32_t interpTimer, interpStartTime;
    float   rawHx, rawHy;
    int32_t trailCount, trailInterval;
    int32_t histSlot; // -1 or 0..31
}; // 116 bytes

struct ShmLaser {
    int32_t slot;
    int32_t state, flags, timer;
    int32_t startTime, hitboxStartTime, duration, endTime, hitboxEndTime;
    float   speed, posx, posy, angle, startOffset, endOffset, startLength, width;
}; // 68 bytes

struct ShmItem {
    float   x, y, vx, vy;
    uint8_t type, state, onscreen, pad;
}; // 20 bytes

struct ShmState {
    float   px, py, power, lives, bombs, bombsUsed, deaths;
    int32_t stage, framesThisStage, retries, score, graze, difficulty;
    int32_t playerState, respawnTimer;
    int32_t borderState, borderInvuln;
    int32_t invulnCur;
    int32_t isBombingNow;
    float   bombMulX, bombMulY;
    int32_t bossOk;
    float   bossX, bossY;
    int32_t bossLife, bossMaxLife;
    int32_t spellFrames, spellIdx, spellSec, spellActive;
    uint32_t gmFlags;
    uint32_t frameCount;
    float   effectiveMult;
    // ShtData
    float   pHalfLive, pocY, playerSpeed, focusSpeed, speedDiagonal, speedDiagonalFocus;
};

struct Th07SandboxShm {
    uint32_t         magic;
    uint32_t         version;
    volatile int32_t seq;           // incremented by DLL after packing snapshot
    volatile int32_t ack;           // set to seq by Bot after writing inputMask
    volatile int32_t headless;      // 1 = skip render (RunCalcChain only), 0 = normal render
    volatile int32_t presentEvery;  // 0 = never present in headless; >0 = OrigRender every N frames
    volatile int32_t botAttached;   // 1 = lockstep wait for ack, 0 = free run
    volatile int32_t shutdown;      // 1 = restore original hook & detach
    volatile uint32_t inputMask;    // 16-bit button mask from Bot
    volatile int32_t inputLag;      // 0 = immediate next frame; 1 = delayed by 1 frame (matches external pacer)
    volatile int32_t wantSeed;      // >=0: DLL writes g_Rng at stage==1 && fs>=seedAt, then sets -1
    volatile int32_t seedAt;
    volatile int32_t seedAppliedFs; // fs where seed was applied (-1 until applied)
    volatile int32_t pinMult;       // 0 = authentic engine (preserves Youmu slowmo), 1 = force 1.0f
    volatile int32_t skipSound;     // 1 = skip SoundPlayer::ProcessQueues in headless
    volatile int32_t itemsEvery;    // pack items every N frames (default 4; 1 = every frame)

    // Counters / telemetry
    int32_t  nBullets;
    int32_t  nC2;
    int32_t  nEnemies;
    int32_t  nTrailSlots;
    int32_t  nLasers;
    int32_t  nItems;
    int32_t  c2TailSkip;
    volatile int32_t syncFlags; // bit0=dllWaiting, bit1=botWaiting, bit8=botSupportsEvents (backwards-compat with reserved0)

    uint64_t framesHeadless;
    uint64_t calcQpcTicks;
    uint64_t packQpcTicks;
    uint64_t waitQpcTicks;
    uint64_t qpcFreq;

    ShmState  st;
    ShmBullet bullets[SBX_MAX_BULLETS];
    ShmC2     c2[SBX_MAX_C2];
    ShmEnemy  enemies[SBX_MAX_ENEMIES];
    float     trailHistX[SBX_MAX_TRAIL_ENEMIES * SBX_MAX_TRAIL_HIST];
    float     trailHistY[SBX_MAX_TRAIL_ENEMIES * SBX_MAX_TRAIL_HIST];
    ShmLaser  lasers[SBX_MAX_LASERS];
    ShmItem   items[SBX_MAX_ITEMS];
};

static_assert(sizeof(ShmBullet) == 48,  "ShmBullet size mismatch");
static_assert(sizeof(ShmC2Cmd)  == 24,  "ShmC2Cmd size mismatch");
static_assert(sizeof(ShmC2)     == 216, "ShmC2 size mismatch");
static_assert(sizeof(ShmEnemy)  == 116, "ShmEnemy size mismatch");
static_assert(sizeof(ShmLaser)  == 68,  "ShmLaser size mismatch");
static_assert(sizeof(ShmItem)   == 20,  "ShmItem size mismatch");
static_assert(sizeof(ShmState)  == 156, "ShmState size mismatch");

#pragma pack(pop)

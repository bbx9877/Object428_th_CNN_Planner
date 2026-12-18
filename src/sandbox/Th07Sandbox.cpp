#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <intrin.h>
#include <math.h>
#include <stdio.h>
#include <stdint.h>
#include "Th07Shm.h"

// ---- TH07 1.00b exact addresses (verified against decomp & pristine MD5 0126AFCE1E805370D36C3482445E98DA) ----
static const uint32_t CALL_RENDER_SITE   = 0x004341F7u; // E8 E4 04 00 00 (call 0x004346E0) + 89 45 DC
static const uint32_t FN_ORIG_RENDER     = 0x004346E0u;
static const uint32_t G_CHAIN            = 0x00626218u;
static const uint32_t FN_RUN_CALC_CHAIN  = 0x0042FD60u;
static const uint32_t G_SOUNDPLAYER      = 0x004BA0D8u;
static const uint32_t FN_PROCESS_QUEUES  = 0x0044C9C0u;
static const uint32_t G_MUTEX            = 0x0135E1F4u;
static const uint32_t G_FRAMECOUNT       = 0x0135E1F8u;

static const uint32_t G_SUPERVISOR       = 0x00575950u;
static const uint32_t OFF_FRAMERATE_MULT = 0x178u;
static const uint32_t OFF_FRAMESKIP_CFG  = 0x13Bu; // 0x00575A8B

static const uint32_t ADDR_ISAPPACTIVE   = 0x00575C28u;
static const uint32_t ADDR_CURFRAME      = 0x00575C30u;
static const uint32_t ADDR_USERELPATH    = 0x00575C3Cu;
static const uint32_t ADDR_MAILBOX       = 0x004B9E68u;
static const uint32_t G_RNG              = 0x0049FE20u;

static const uint32_t G_PLAYER           = 0x004BDAD8u;
static const uint32_t G_ITEMMANAGER      = 0x00575C70u;
static const uint32_t G_GAMEMANAGER      = 0x00626270u;
static const uint32_t G_GUI              = 0x0049FBF0u;
static const uint32_t ADDR_BULLETS       = 0x0063B218u;
static const uint32_t ADDR_LASERS        = 0x00995F80u;
static const uint32_t G_ENEMYMANAGER     = 0x009A9B00u;

static const uint32_t BULLET_STRIDE      = 0xD68u;
static const uint32_t LASER_STRIDE       = 0x4ECu;
static const uint32_t ITEM_STRIDE        = 0x288u;
static const uint32_t ENEMY_ARRAY_BASE   = G_ENEMYMANAGER + 0x4F50u;
static const uint32_t ENEMY_STRIDE       = 0x4F48u;
static const uint32_t ENEMY_COUNT        = 481u;

static const uint32_t C2MASK             = 0xDF1u;
static const float    ENEMY_BOX_DIV      = 3.0f;

typedef int(__thiscall* FnRender)(void*);
typedef int(__thiscall* FnCalcChain)(void*);
typedef int(__thiscall* FnSoundQueues)(void*);

static const int32_t  SBX_SYNC_DLL_WAIT  = 0x001;
static const int32_t  SBX_SYNC_BOT_WAIT  = 0x002;
static const int32_t  SBX_SYNC_EVENTS    = 0x100;

static HANDLE          g_hMap       = NULL;
static HANDLE          g_hReqEvent  = NULL;
static HANDLE          g_hAckEvent  = NULL;
static Th07SandboxShm* g_shm        = NULL;
static uint64_t        g_origBytes8 = 0;
static bool            g_hooked     = false;
static uint16_t        g_lagMask    = 0;
static uint32_t        g_localF     = 0;

// Clear Windows 11 EcoQoS / background power throttling on this th07 process
static void DisableEcoQoS() {
    typedef BOOL(WINAPI* FnSetProcInfo)(HANDLE, int, LPVOID, DWORD);
    HMODULE hK32 = GetModuleHandleA("kernel32.dll");
    if (!hK32) return;
    FnSetProcInfo fn = (FnSetProcInfo)GetProcAddress(hK32, "SetProcessInformation");
    if (!fn) return;
    struct { DWORD Version; DWORD ControlMask; DWORD StateMask; } pt;
    pt.Version = 1;
    pt.ControlMask = 0x1u | 0x4u; // EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION
    pt.StateMask = 0;
    fn(GetCurrentProcess(), 4 /*ProcessPowerThrottling*/, &pt, sizeof(pt));
}

// Release & close TH07's single-instance named mutex ("Touhou YouYouMu App") in RAM only
// so multiple pristine th07.exe sandbox workers can run concurrently with ZERO disk edits.
static void ReleaseSingleInstanceMutex() {
    HANDLE hMtx = *(HANDLE*)G_MUTEX;
    DWORD flags = 0;
    if (hMtx && hMtx != INVALID_HANDLE_VALUE && GetHandleInformation(hMtx, &flags)) {
        ReleaseMutex(hMtx);
        CloseHandle(hMtx);
        *(HANDLE*)G_MUTEX = NULL;
    }
}

static inline uint8_t  R8(uint32_t a)  { return *(const volatile uint8_t*)a; }
static inline int8_t   RI8(uint32_t a) { return *(const volatile int8_t*)a; }
static inline uint16_t R16(uint32_t a) { return *(const volatile uint16_t*)a; }
static inline int16_t  RI16(uint32_t a){ return *(const volatile int16_t*)a; }
static inline uint32_t R32(uint32_t a) { return *(const volatile uint32_t*)a; }
static inline int32_t  RI32(uint32_t a){ return *(const volatile int32_t*)a; }
static inline float    RF32(uint32_t a){ return *(const volatile float*)a; }

static inline bool IsFiniteF(float v) { return isfinite(v) != 0; }

static inline bool BossPtrPlausible(uint32_t p) {
    return p >= 0x00010000u && p < 0x7FFF0000u && (p & 3u) == 0u;
}

static inline bool BossCoordOk(float x, float y) {
    return IsFiniteF(x) && IsFiniteF(y) && x > -400.0f && x < 800.0f && y > -200.0f && y < 900.0f;
}

static void PackSnapshot(Th07SandboxShm* s, uint32_t fidx) {
    // ---- 1. GameState + ShtData ----
    ShmState& st = s->st;
    st.px = RF32(G_PLAYER + 0x930u);
    st.py = RF32(G_PLAYER + 0x934u);
    st.stage = RI32(G_GAMEMANAGER + 0x95ECu);
    st.framesThisStage = RI32(G_GAMEMANAGER + 0x95E8u);
    st.difficulty = RI32(G_GAMEMANAGER + 0x10u);
    st.gmFlags = R32(G_GAMEMANAGER + 0x93D8u);
    st.frameCount = R32(G_FRAMECOUNT);
    st.effectiveMult = RF32(G_SUPERVISOR + OFF_FRAMERATE_MULT);

    st.playerState = (int32_t)RI8(G_PLAYER + 0x2408u);
    st.respawnTimer = RI32(G_PLAYER + 0x23F8u);
    st.borderState = (int32_t)RI8(G_PLAYER + 0x240Du);
    st.borderInvuln = RI32(G_PLAYER + 0x23FCu);
    st.invulnCur = RI32(G_PLAYER + 0x16A08u);

    uint32_t bombing = R32(G_PLAYER + 0x23DCu);
    st.isBombingNow = bombing != 0 ? 1 : 0;
    if (bombing) {
        float bmx = RF32(G_PLAYER + 0x23F0u);
        float bmy = RF32(G_PLAYER + 0x23F4u);
        st.bombMulX = (bmx >= 0.05f && bmx <= 4.0f) ? bmx : 1.0f;
        st.bombMulY = (bmy >= 0.05f && bmy <= 4.0f) ? bmy : 1.0f;
    } else {
        st.bombMulX = 1.0f;
        st.bombMulY = 1.0f;
    }

    uint32_t globals = R32(G_GAMEMANAGER + 0x08u);
    if (globals >= 0x00010000u && globals < 0x7FFF0000u) {
        st.score = RI32(globals + 0x04u);
        st.graze = RI32(globals + 0x14u);
        st.retries = (int32_t)R8(globals + 0x20u);
        st.deaths = RF32(globals + 0x50u);
        st.lives = RF32(globals + 0x5Cu);
        st.bombs = RF32(globals + 0x68u);
        st.bombsUsed = RF32(globals + 0x6Cu);
        st.power = RF32(globals + 0x7Cu);
    } else {
        st.score = 0; st.graze = 0; st.retries = 0;
        st.deaths = 0; st.lives = 0; st.bombs = 0; st.bombsUsed = 0; st.power = 0;
    }

    st.spellIdx = RI32(G_ENEMYMANAGER + 0x9545D8u);
    st.spellSec = RI32(G_GUI + 0x1Cu);
    st.spellActive = R8(G_ENEMYMANAGER + 0x9545C8u) != 0 ? 1 : 0;
    st.bossOk = 0;
    uint32_t boss = R32(G_ENEMYMANAGER + 0x954598u);
    if (BossPtrPlausible(boss)) {
        float bx = RF32(boss + 0x2B0Cu);
        float by = RF32(boss + 0x2B10u);
        if (BossCoordOk(bx, by)) {
            st.bossOk = 1;
            st.bossX = bx;
            st.bossY = by;
            st.bossLife = RI32(boss + 0x2BB8u);
            st.bossMaxLife = RI32(boss + 0x2BBCu);
            st.spellFrames = RI32(boss + 0x2EDCu) - RI32(boss + 0x2BCCu);
        }
    }

    uint32_t sht = R32(G_PLAYER + 0xB7E70u);
    if (sht >= 0x00010000u && sht < 0x7FFF0000u) {
        float v = RF32(sht + 0x0Cu);
        if (IsFiniteF(v) && v > 0.1f && v < 16.0f) st.pHalfLive = v * 0.5f;
        v = RF32(sht + 0x20u);
        if (IsFiniteF(v) && v > 0.0f && v < 448.0f) st.pocY = v;
        v = RF32(sht + 0x24u);
        if (IsFiniteF(v) && v > 0.5f && v < 16.0f) st.playerSpeed = v;
        v = RF32(sht + 0x28u);
        if (IsFiniteF(v) && v > 0.2f && v < 16.0f) st.focusSpeed = v;
        v = RF32(sht + 0x2Cu);
        if (IsFiniteF(v) && v > 0.2f && v < 16.0f) st.speedDiagonal = v;
        v = RF32(sht + 0x30u);
        if (IsFiniteF(v) && v > 0.1f && v < 16.0f) st.speedDiagonalFocus = v;
    }

    // ---- 2. Bullets + C2 compact packing (ZERO 3.5MB cross-process copy!) ----
    int nb = 0;
    int nc2 = 0;
    int tailSkip = 0;
    const uint8_t* bBase = (const uint8_t*)ADDR_BULLETS;
    for (int i = 0; i < SBX_MAX_BULLETS; i++) {
        const uint8_t* p = bBase + (uint32_t)i * BULLET_STRIDE;
        uint16_t bSt = *(const uint16_t*)(p + 0xBFCu);
        if (bSt == 0 || bSt >= 5) continue;
        float x = *(const float*)(p + 0xB8Cu);
        float y = *(const float*)(p + 0xB90u);
        if (!IsFiniteF(x) || !IsFiniteF(y)) continue;

        ShmBullet& out = s->bullets[nb];
        out.slot = i;
        out.state = bSt;
        out.x = x;
        out.y = y;
        out.vx = *(const float*)(p + 0xB98u);
        out.vy = *(const float*)(p + 0xB9Cu);
        float gx = *(const float*)(p + 0xB7Cu);
        float gy = *(const float*)(p + 0xB80u);
        if (!IsFiniteF(gx) || gx <= 0.0f || gx > 128.0f) gx = 8.0f;
        if (!IsFiniteF(gy) || gy <= 0.0f || gy > 128.0f) gy = gx;
        out.hw = gx * 0.5f;
        out.hh = gy * 0.5f;

        uint8_t bh = *(const uint8_t*)(p + 0xB89u);
        out.bulletH = bh;
        out.grazed = *(const uint8_t*)(p + 0xC01u);
        out.pad[0] = 0; out.pad[1] = 0;
        float vmul = 1.0f;
        int32_t sp = 0;
        if (bSt == 2 || bSt == 3 || bSt == 4) {
            vmul = (bSt == 2) ? 0.5f : (bSt == 3) ? 0.4f : 0.3333f;
            uint32_t vmOff = (bSt == 2) ? 0x24Cu : (bSt == 3) ? 0x498u : 0x6E4u;
            int32_t elapsed = *(const int32_t*)(p + vmOff + 0x38u);
            int32_t totalDur = (bh >= 32) ? 16 : ((bSt == 2) ? 8 : (bSt == 3) ? 10 : 12);
            int32_t rem = totalDur - elapsed;
            if (rem < 1) rem = 1;
            if (rem > totalDur) rem = totalDur;
            sp = rem;
        }
        out.vmul = vmul;
        out.sp = sp;
        uint16_t ex = *(const uint16_t*)(p + 0xBF4u);
        out.exFlags = ex;
        out.c2Idx = -1;

        bool c2ok = ((ex & C2MASK) != 0) && ((ex & ~C2MASK) == 0);
        if (ex != 0 && !c2ok) {
            out.hw += 3.0f;
            out.hh += 3.0f;
        }

        // Pack C2 payload when state==1 and active/queued command matches C2Build()
        if (bSt == 1) {
            int32_t curCmd = *(const int32_t*)(p + 0xC10u);
            bool hasQueuedCmd = false;
            if (curCmd >= 0 && curCmd < 5) {
                uint32_t nextType = *(const uint32_t*)(p + 0xC14u + (uint32_t)curCmd * 0x18u + 16u);
                if (nextType != 0) hasQueuedCmd = true;
            }
            if ((ex & C2MASK) != 0 || hasQueuedCmd) {
                if ((ex & ~C2MASK) != 0) {
                    tailSkip++;
                } else if (nc2 < SBX_MAX_C2) {
                    ShmC2& c = s->c2[nc2];
                    c.bulletIdx = nb;
                    c.moreFlags = *(const uint16_t*)(p + 0xBF6u);
                    c.pad0 = 0;
                    c.curCmdIdx = curCmd;
                    c.sprPx = bh > 0 ? (float)bh : 16.0f;
                    c.angle = *(const float*)(p + 0xBBCu);
                    c.speed = *(const float*)(p + 0xBB0u);

                    c.u0 = *(const int32_t*)(p + 0xC8Cu + 0x08u);

                    c.u1 = *(const int32_t*)(p + 0xCB8u + 0x08u);
                    c.d1 = *(const int32_t*)(p + 0xCB8u + 0x20u);
                    c.ax = *(const float*)(p + 0xCB8u + 0x14u);
                    c.ay = *(const float*)(p + 0xCB8u + 0x18u);

                    c.u2 = *(const int32_t*)(p + 0xCE4u + 0x08u);
                    c.d2 = *(const int32_t*)(p + 0xCE4u + 0x20u);
                    c.dA = *(const float*)(p + 0xCE4u + 0x10u);
                    c.dS = *(const float*)(p + 0xCE4u + 0x0Cu);

                    c.u3 = *(const int32_t*)(p + 0xD10u + 0x08u);
                    c.d3 = *(const int32_t*)(p + 0xD10u + 0x20u);
                    c.a3 = *(const float*)(p + 0xD10u + 0x10u);
                    c.s3 = *(const float*)(p + 0xD10u + 0x0Cu);
                    c.maxT3 = *(const int32_t*)(p + 0xD10u + 0x24u);
                    c.m3 = *(const int32_t*)(p + 0xD10u + 0x28u);

                    c.s4 = *(const float*)(p + 0xD3Cu + 0x0Cu);
                    c.bCnt4 = *(const int32_t*)(p + 0xD3Cu + 0x20u);
                    c.bMax4 = *(const int32_t*)(p + 0xD3Cu + 0x24u);

                    for (int ci = 0; ci < 5; ci++) {
                        const uint8_t* cp = p + 0xC14u + (uint32_t)ci * 0x18u;
                        c.cmds[ci].spd  = *(const float*)(cp + 0u);
                        c.cmds[ci].ang  = *(const float*)(cp + 4u);
                        c.cmds[ci].dur  = *(const int32_t*)(cp + 8u);
                        c.cmds[ci].loop = *(const int32_t*)(cp + 12u);
                        c.cmds[ci].type = *(const uint32_t*)(cp + 16u);
                        c.cmds[ci].flag = *(const int32_t*)(cp + 20u);
                    }
                    out.c2Idx = nc2;
                    nc2++;
                }
            }
        }
        nb++;
    }
    s->nBullets = nb;
    s->nC2 = nc2;
    s->c2TailSkip = tailSkip;

    // ---- 3. Enemies + kinematics + trail history ----
    int ne = 0;
    int nextHist = 0;
    const uint32_t enemyMaxAddr = ENEMY_ARRAY_BASE + ENEMY_COUNT * ENEMY_STRIDE;
    for (int z = 0; z < 4; z++) {
        uint32_t ptr = R32(G_ENEMYMANAGER + 0x954700u + (uint32_t)z * 4u);
        int guard = 0;
        while (guard++ < SBX_MAX_ENEMIES &&
               ptr >= ENEMY_ARRAY_BASE && ptr < enemyMaxAddr &&
               ne < SBX_MAX_ENEMIES) {
            const uint8_t* ep = (const uint8_t*)ptr;
            uint8_t f1 = ep[0x2E28u];
            uint8_t f2 = ep[0x2E29u];
            uint8_t f4 = ep[0x2E2Bu];
            uint32_t next = *(const uint32_t*)(ep + 0x4F44u);

            bool isLethal = ((f2 & 0x08u) == 0 && (f4 & 0x04u) == 0 && (f2 & 0x01u) != 0 && (f2 & 0x02u) != 0);
            uint32_t sprPtr = *(const uint32_t*)(ep + 0x1E4u); // primaryVm.sprite
            bool isPending = (!isLethal && (f4 & 0x04u) == 0 && sprPtr != 0u);
            if (isLethal || isPending) {
                float hx = *(const float*)(ep + 0x2B3Cu);
                float hy = *(const float*)(ep + 0x2B40u);
                if (hx > 0.0f && hy > 0.0f && hx < 512.0f && hy < 512.0f) {
                    float ex = *(const float*)(ep + 0x2B0Cu);
                    float ey = *(const float*)(ep + 0x2B10u);
                    uint8_t tFlags = isLethal ? ep[0x4F30u] : 0u;
                    int16_t tCount = isLethal ? *(const int16_t*)(ep + 0x4F32u) : 0;
                    int16_t tInt   = isLethal ? *(const int16_t*)(ep + 0x4F34u) : 0;
                    if (tCount < 0) tCount = 0; else if (tCount > SBX_MAX_TRAIL_HIST) tCount = SBX_MAX_TRAIL_HIST;
                    if (tInt < 0) tInt = 0; else if (tInt > SBX_MAX_TRAIL_HIST) tInt = SBX_MAX_TRAIL_HIST;

                    bool headOn = IsFiniteF(ex) && IsFiniteF(ey) && ey > -120.0f && ey < 560.0f;
                    bool trailOn = false;
                    if (isLethal && !headOn && tFlags != 0 && tInt > 1) {
                        for (int tj = 1; tj < tInt; tj += 6) {
                            float tx = *(const float*)(ep + 0x2F78u + (uint32_t)tj * 0x1Cu);
                            float ty = *(const float*)(ep + 0x2F78u + (uint32_t)tj * 0x1Cu + 4u);
                            if (IsFiniteF(tx) && IsFiniteF(ty) && tx > -120.0f && tx < 520.0f && ty > -120.0f && ty < 560.0f) {
                                trailOn = true;
                                break;
                            }
                        }
                    }

                    if (IsFiniteF(ex) && IsFiniteF(ey) && (headOn || trailOn)) {
                        ShmEnemy& oe = s->enemies[ne];
                        oe.x = ex; oe.y = ey;
                        float rawVx = *(const float*)(ep + 0x2B18u);
                        float rawVy = *(const float*)(ep + 0x2B1Cu);
                        if (!IsFiniteF(rawVx) || fabsf(rawVx) > 120.0f) rawVx = 0.0f;
                        if (!IsFiniteF(rawVy) || fabsf(rawVy) > 120.0f) rawVy = 0.0f;
                        float dvx = *(const float*)(ep + 0x2B30u);
                        float dvy = *(const float*)(ep + 0x2B34u);
                        if (!IsFiniteF(dvx) || fabsf(dvx) > 120.0f || !IsFiniteF(dvy) || fabsf(dvy) > 120.0f) {
                            dvx = rawVx; dvy = rawVy;
                        }
                        oe.vx = dvx; oe.vy = dvy;
                        oe.hw = hx / ENEMY_BOX_DIV + 1.0f;
                        oe.hh = hy / ENEMY_BOX_DIV + 1.0f;

                        oe.moveMode = (uint8_t)(f1 & 3u);
                        oe.interpEasing = (uint8_t)((f1 >> 2) & 7u);
                        oe.mirror = (uint8_t)((f1 >> 6) & 1u);
                        oe.disableMove = (uint8_t)(f4 & 1u);
                        oe.trailFlags = tFlags;
                        oe.enFlags = (uint8_t)((isPending ? 1u : 0u) | ((f2 & 0x40u) != 0 ? 2u : 0u));
                        oe.pad1 = 0u;
                        oe.velX = rawVx; oe.velY = rawVy;
                        oe.angle = *(const float*)(ep + 0x2B54u);
                        oe.angleVel = *(const float*)(ep + 0x2B58u);
                        oe.orbitAngle = *(const float*)(ep + 0x2B5Cu);
                        oe.orbitAngleVel = *(const float*)(ep + 0x2B60u);
                        oe.speed = *(const float*)(ep + 0x2B64u);
                        oe.accel = *(const float*)(ep + 0x2B68u);
                        oe.orbitRadius = *(const float*)(ep + 0x2B6Cu);
                        oe.orbitRadialVel = *(const float*)(ep + 0x2B70u);
                        oe.interpX = *(const float*)(ep + 0x2B80u);
                        oe.interpY = *(const float*)(ep + 0x2B84u);
                        oe.interpStartX = *(const float*)(ep + 0x2B8Cu);
                        oe.interpStartY = *(const float*)(ep + 0x2B90u);
                        oe.interpTimer = *(const int32_t*)(ep + 0x2BA0u);
                        oe.interpStartTime = *(const int32_t*)(ep + 0x2BA4u);
                        oe.rawHx = hx; oe.rawHy = hy;
                        oe.trailCount = tCount;
                        oe.trailInterval = tInt;
                        oe.histSlot = -1;
                        if (tFlags != 0 && tInt > 1 && nextHist < SBX_MAX_TRAIL_ENEMIES) {
                            int slot = nextHist++;
                            int hDst = slot * SBX_MAX_TRAIL_HIST;
                            for (int hj = 0; hj < tInt; hj++) {
                                float tx = *(const float*)(ep + 0x2F78u + (uint32_t)hj * 0x1Cu);
                                float ty = *(const float*)(ep + 0x2F78u + (uint32_t)hj * 0x1Cu + 4u);
                                if (!IsFiniteF(tx) || !IsFiniteF(ty)) { tx = -999.0f; ty = -999.0f; }
                                s->trailHistX[hDst + hj] = tx;
                                s->trailHistY[hDst + hj] = ty;
                            }
                            oe.histSlot = slot;
                        }
                        bool okEx = IsFiniteF(oe.angle) && IsFiniteF(oe.angleVel) && IsFiniteF(oe.speed) && IsFiniteF(oe.accel)
                                 && IsFiniteF(oe.orbitAngle) && IsFiniteF(oe.orbitAngleVel) && IsFiniteF(oe.orbitRadius) && IsFiniteF(oe.orbitRadialVel)
                                 && IsFiniteF(oe.interpX) && IsFiniteF(oe.interpY) && IsFiniteF(oe.interpStartX) && IsFiniteF(oe.interpStartY);
                        oe.hasEx = okEx ? 1 : 0;
                        ne++;
                    }
                }
            }
            if (next == ptr) break;
            ptr = next;
        }
    }
    s->nEnemies = ne;
    s->nTrailSlots = nextHist;

    // ---- 4. Lasers ----
    int nl = 0;
    const uint8_t* lBase = (const uint8_t*)ADDR_LASERS;
    for (int i = 0; i < SBX_MAX_LASERS; i++) {
        const uint8_t* lp = lBase + (uint32_t)i * LASER_STRIDE;
        if (*(const int32_t*)(lp + 0x4D4u) == 0) continue;
        float px = *(const float*)(lp + 0x498u);
        float py = *(const float*)(lp + 0x49Cu);
        float ang = *(const float*)(lp + 0x4A4u);
        float s0 = *(const float*)(lp + 0x4A8u);
        float s1 = *(const float*)(lp + 0x4ACu);
        float w  = *(const float*)(lp + 0x4B4u);
        if (!IsFiniteF(px) || !IsFiniteF(py) || !IsFiniteF(ang) || !IsFiniteF(w)) continue;
        if (!IsFiniteF(s0) || !IsFiniteF(s1) || w <= 0.0f || w > 512.0f) continue;

        ShmLaser& ol = s->lasers[nl++];
        ol.slot = i;
        ol.state = (int32_t)lp[0x4E8u];
        ol.flags = (int32_t)(*(const uint16_t*)(lp + 0x4E4u));
        ol.timer = *(const int32_t*)(lp + 0x4E0u);
        ol.startTime = *(const int32_t*)(lp + 0x4C0u);
        ol.hitboxStartTime = *(const int32_t*)(lp + 0x4C4u);
        ol.duration = *(const int32_t*)(lp + 0x4C8u);
        ol.endTime = *(const int32_t*)(lp + 0x4CCu);
        ol.hitboxEndTime = *(const int32_t*)(lp + 0x4D0u);
        ol.speed = *(const float*)(lp + 0x4BCu);
        ol.posx = px; ol.posy = py; ol.angle = ang;
        ol.startOffset = s0; ol.endOffset = s1;
        ol.startLength = *(const float*)(lp + 0x4B0u);
        ol.width = w;
    }
    s->nLasers = nl;

    // ---- 5. Items (every itemsEvery frames, default 4) ----
    int ie = s->itemsEvery > 0 ? s->itemsEvery : 4;
    if ((fidx % (uint32_t)ie) == 0) {
        int ni = 0;
        const uint8_t* iBase = (const uint8_t*)G_ITEMMANAGER;
        for (int i = 0; i < SBX_MAX_ITEMS; i++) {
            const uint8_t* ip = iBase + (uint32_t)i * ITEM_STRIDE;
            if (ip[0x27Du] == 0) continue;
            float x = *(const float*)(ip + 0x24Cu);
            float y = *(const float*)(ip + 0x250u);
            if (!IsFiniteF(x) || !IsFiniteF(y)) continue;
            if (x < -80.0f || x > 464.0f || y < -200.0f || y > 600.0f) continue;
            ShmItem& oi = s->items[ni++];
            oi.x = x; oi.y = y;
            oi.vx = *(const float*)(ip + 0x258u);
            oi.vy = *(const float*)(ip + 0x25Cu);
            oi.type = ip[0x27Cu];
            oi.state = ip[0x27Fu];
            oi.onscreen = ip[0x27Eu];
            oi.pad = 0;
        }
        s->nItems = ni;
    }
}

static void RestoreHook() {
    if (!g_hooked) return;
    DWORD oldp = 0;
    if (VirtualProtect((void*)CALL_RENDER_SITE, 8, PAGE_EXECUTE_READWRITE, &oldp)) {
        InterlockedExchange64((volatile LONG64*)CALL_RENDER_SITE, (LONG64)g_origBytes8);
        FlushInstructionCache(GetCurrentProcess(), (void*)CALL_RENDER_SITE, 8);
        VirtualProtect((void*)CALL_RENDER_SITE, 8, oldp, &oldp);
        g_hooked = false;
    }
}

static int __fastcall SandboxRender(void* self, void* /*edx*/) {
    Th07SandboxShm* s = g_shm;
    if (!s || s->shutdown) {
        if (s && s->shutdown) RestoreHook();
        return ((FnRender)FN_ORIG_RENDER)(self);
    }
    if (!s->headless) {
        return ((FnRender)FN_ORIG_RENDER)(self);
    }

    // Keep game active & unthrottled in headless mode
    *(volatile int32_t*)ADDR_ISAPPACTIVE = 1;
    *(volatile uint8_t*)ADDR_USERELPATH  = 1;

    LARGE_INTEGER t0, t1, t2, t3;
    QueryPerformanceCounter(&t0);

    int retVal = 0;
    int pe = s->presentEvery;
    if (pe > 0 && (g_localF % (uint32_t)pe) == 0) {
        *(volatile int8_t*)ADDR_CURFRAME = 0;
        *(volatile uint8_t*)(G_SUPERVISOR + OFF_FRAMESKIP_CFG) = 0;
        retVal = ((FnRender)FN_ORIG_RENDER)(self);
    } else {
        int chainRes = ((FnCalcChain)FN_RUN_CALC_CHAIN)((void*)G_CHAIN);
        if (!s->skipSound) {
            ((FnSoundQueues)FN_PROCESS_QUEUES)((void*)G_SOUNDPLAYER);
        }
        *(volatile uint32_t*)G_FRAMECOUNT += 1u;
        *(volatile int8_t*)ADDR_CURFRAME = 0;
        if (chainRes == 0) retVal = 1;
        else if (chainRes == -1) retVal = 2;
    }
    QueryPerformanceCounter(&t1);
    s->calcQpcTicks += (uint64_t)(t1.QuadPart - t0.QuadPart);
    s->framesHeadless++;
    g_localF++;

    if (retVal != 0) {
        return retVal;
    }

    // Deterministic RNG seed injection right at the exact target stage/frame
    int32_t ws = s->wantSeed;
    if (ws >= 0) {
        int32_t curStg = RI32(G_GAMEMANAGER + 0x95ECu);
        int32_t curFs  = RI32(G_GAMEMANAGER + 0x95E8u);
        if (curStg >= 1 && curFs >= s->seedAt) {
            uint16_t sv = (uint16_t)(ws & 0xFFFF);
            *(volatile uint16_t*)(G_RNG + 0u) = sv;
            *(volatile uint16_t*)(G_RNG + 2u) = sv;
            *(volatile uint32_t*)(G_RNG + 4u) = 0u;
            s->seedAppliedFs = curFs;
            s->wantSeed = -1;
        }
    }

    if (s->pinMult != 0) {
        *(volatile float*)(G_SUPERVISOR + OFF_FRAMERATE_MULT) = 1.0f;
    }

    if (s->botAttached) {
        PackSnapshot(s, g_localF - 1u);
        QueryPerformanceCounter(&t2);
        s->packQpcTicks += (uint64_t)(t2.QuadPart - t1.QuadPart);

        LONG mySeq = InterlockedIncrement((volatile LONG*)&s->seq);

        // Wake bot immediately if it is parked in WaitForSingleObject
        LONG sfNow = InterlockedCompareExchange((volatile LONG*)&s->syncFlags, 0, 0);
        if ((sfNow & (SBX_SYNC_EVENTS | SBX_SYNC_BOT_WAIT)) == (SBX_SYNC_EVENTS | SBX_SYNC_BOT_WAIT) && g_hReqEvent) {
            InterlockedAnd((volatile LONG*)&s->syncFlags, ~SBX_SYNC_BOT_WAIT);
            SetEvent(g_hReqEvent);
        }

        // Lockstep wait: brief user-space spin (~20us) for ultra-fast frames, then event sleep
        // (zero SMT port contention & half TDP when paired on a shared P-core) or yield fallback.
        int spins = 0;
        while (InterlockedCompareExchange((volatile LONG*)&s->ack, mySeq, mySeq) != mySeq) {
            if (!s->botAttached || s->shutdown) break;
            LONG sf = s->syncFlags;
            if ((sf & SBX_SYNC_EVENTS) != 0 && g_hAckEvent != NULL) {
                if (spins < 256) {
                    _mm_pause();
                    spins++;
                } else {
                    InterlockedOr((volatile LONG*)&s->syncFlags, SBX_SYNC_DLL_WAIT);
                    if (InterlockedCompareExchange((volatile LONG*)&s->ack, mySeq, mySeq) == mySeq) {
                        InterlockedAnd((volatile LONG*)&s->syncFlags, ~SBX_SYNC_DLL_WAIT);
                        break;
                    }
                    WaitForSingleObject(g_hAckEvent, 100);
                    InterlockedAnd((volatile LONG*)&s->syncFlags, ~SBX_SYNC_DLL_WAIT);
                    QueryPerformanceCounter(&t3);
                    if ((uint64_t)(t3.QuadPart - t2.QuadPart) > s->qpcFreq * 3ull) {
                        s->botAttached = 0;
                        break;
                    }
                }
            } else {
                if (spins < 4000) {
                    _mm_pause();
                    spins++;
                } else {
                    SwitchToThread();
                    spins++;
                    if ((spins & 0x3FF) == 0) {
                        QueryPerformanceCounter(&t3);
                        // 3-second watchdog so the game never deadlocks if bot dies
                        if ((uint64_t)(t3.QuadPart - t2.QuadPart) > s->qpcFreq * 3ull) {
                            s->botAttached = 0;
                            break;
                        }
                    }
                }
            }
        }
        QueryPerformanceCounter(&t3);
        s->waitQpcTicks += (uint64_t)(t3.QuadPart - t2.QuadPart);

        uint16_t mask = (uint16_t)(s->inputMask & 0xFFFFu);
        if (s->inputLag != 0) {
            *(volatile uint16_t*)ADDR_MAILBOX = g_lagMask;
            g_lagMask = mask;
        } else {
            *(volatile uint16_t*)ADDR_MAILBOX = mask;
            g_lagMask = mask;
        }
    }

    return 0;
}

static bool InitSandbox() {
    DisableEcoQoS();
    ReleaseSingleInstanceMutex();

    DWORD pid = GetCurrentProcessId();
    char mapName[64], reqName[64], ackName[64];
    sprintf_s(mapName, "Local\\Th07Sandbox_%lu", pid);
    sprintf_s(reqName, "Local\\Th07SbxReq_%lu", pid);
    sprintf_s(ackName, "Local\\Th07SbxAck_%lu", pid);
    g_hMap = CreateFileMappingA(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0,
                                (DWORD)sizeof(Th07SandboxShm), mapName);
    if (!g_hMap) return false;
    g_shm = (Th07SandboxShm*)MapViewOfFile(g_hMap, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(Th07SandboxShm));
    if (!g_shm) { CloseHandle(g_hMap); g_hMap = NULL; return false; }
    g_hReqEvent = CreateEventA(NULL, FALSE, FALSE, reqName);
    g_hAckEvent = CreateEventA(NULL, FALSE, FALSE, ackName);

    ZeroMemory(g_shm, sizeof(Th07SandboxShm));
    LARGE_INTEGER fq;
    QueryPerformanceFrequency(&fq);
    g_shm->magic = SBX_MAGIC;
    g_shm->version = SBX_VERSION;
    g_shm->wantSeed = -1;
    g_shm->seedAppliedFs = -1;
    g_shm->skipSound = 1;
    g_shm->itemsEvery = 4;
    g_shm->qpcFreq = (uint64_t)fq.QuadPart;

    // Verify exact 5-byte call instruction at 0x004341F7 before patching
    const uint8_t* site = (const uint8_t*)CALL_RENDER_SITE;
    if (site[0] != 0xE8 || site[1] != 0xE4 || site[2] != 0x04 || site[3] != 0x00 || site[4] != 0x00) {
        return false;
    }

    DWORD oldp = 0;
    if (!VirtualProtect((void*)CALL_RENDER_SITE, 8, PAGE_EXECUTE_READWRITE, &oldp)) return false;
    g_origBytes8 = *(const uint64_t*)CALL_RENDER_SITE;

    uint64_t patched = g_origBytes8;
    uint8_t* pb = (uint8_t*)&patched;
    int32_t rel = (int32_t)((uint32_t)(uintptr_t)&SandboxRender - (CALL_RENDER_SITE + 5u));
    pb[0] = 0xE8;
    *(int32_t*)(pb + 1) = rel;

    // Single atomic 8-byte instruction swap: zero tearing window!
    InterlockedExchange64((volatile LONG64*)CALL_RENDER_SITE, (LONG64)patched);
    FlushInstructionCache(GetCurrentProcess(), (void*)CALL_RENDER_SITE, 8);
    VirtualProtect((void*)CALL_RENDER_SITE, 8, oldp, &oldp);
    g_hooked = true;
    return true;
}

BOOL APIENTRY DllMain(HMODULE hMod, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hMod);
        return InitSandbox() ? TRUE : FALSE;
    } else if (reason == DLL_PROCESS_DETACH) {
        RestoreHook();
        if (g_hReqEvent) { SetEvent(g_hReqEvent); CloseHandle(g_hReqEvent); g_hReqEvent = NULL; }
        if (g_hAckEvent) { SetEvent(g_hAckEvent); CloseHandle(g_hAckEvent); g_hAckEvent = NULL; }
        if (g_shm) { UnmapViewOfFile(g_shm); g_shm = NULL; }
        if (g_hMap) { CloseHandle(g_hMap); g_hMap = NULL; }
    }
    return TRUE;
}

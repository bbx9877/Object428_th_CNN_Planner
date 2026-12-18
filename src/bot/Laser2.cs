using System;
using System.IO;
using System.Text;
using System.Globalization;
using System.Collections.Generic;

// ---------------------------------------------------------------------------------------
// Stage2: exact reproduction of th07's laser state machine + rotated-box kill test.
//
// Source of truth: C:\\touhou\\ref\\dec\\th07-main\\src\\th07\\BulletManager.cpp:1123-1248
// (LaserManager::OnUpdate) and Player.cpp:1103-1170 (Player::CalcLaserHitbox). Every laser
// field is read out of the 0x4EC struct in BulletManager.hpp:158-189, so the model sees the
// real SPAWNING / ACTIVE / DESPAWNING phases instead of treating a whole warning beam as
// lethal. The old 512-cell axis-aligned approximation over-approximated the thickness by
// ~2.1x and, importantly, killed the player with a full-length wall while the engine only
// tests a (displayWidth/2) x (width/2) box at the middle of the beam (a ZUN bug that the
// decompiled code preserves verbatim).
//
// LexLaserPrep() simulates the next H frames once per frame (H = lexiH) and stores one box
// per frame per laser into lzBoxes[]; LexRoll/LexRollSeq then do a plain box test, exactly
// like they used to do over laserCells[]. Cost is O(H * lasers) per frame.
//
// Hit test (Player.cpp:1103-1170, Global.cpp:972-981 Rotate):
//   dx = px - pos.x ; dy = py - pos.y ; c = cos(angle) ; s = sin(angle)
//   u = c*dx + s*dy - (startOffset + len/2)     [long axis, centered on the beam center]
//   v = c*dy - s*dx                             [lateral axis]
//   hit <=> |u| <= sizeX/2 + 0.825 && |v| <= sizeY/2 + 0.825
// where (sizeX, sizeY) is the engine's laserHitbox.size vector (FULL size).
// ---------------------------------------------------------------------------------------
partial class Bot
{
    const int L2_OFF_POS = 0x498;
    const int L2_OFF_ANGLE = 0x4A4;
    const int L2_OFF_START = 0x4A8;
    const int L2_OFF_END = 0x4AC;
    const int L2_OFF_STARTLEN = 0x4B0;
    const int L2_OFF_WIDTH = 0x4B4;
    const int L2_OFF_SPEED = 0x4BC;
    const int L2_OFF_STARTTIME = 0x4C0;
    const int L2_OFF_HITSTARTTIME = 0x4C4;
    const int L2_OFF_DURATION = 0x4C8;
    const int L2_OFF_ENDTIME = 0x4CC;
    const int L2_OFF_HITENDTIME = 0x4D0;
    const int L2_OFF_INUSE = 0x4D4;
    const int L2_OFF_TIMER = 0x4E0;      // ZunTimer.current (previous 0x4D8, subFrame 0x4DC)
    const int L2_OFF_FLAGS = 0x4E4;      // u16
    const int L2_OFF_STATE = 0x4E8;      // u8: 0 SPAWNING, 1 ACTIVE, 2 DESPAWNING
    const int L2_MAXB = MAX_LASERS * 2 * 62;

    struct LexLzRaw
    {
        public bool inUse;
        public int state, flags, timer;
        public int startTime, hitboxStartTime, duration, endTime, hitboxEndTime;
        public float speed, posx, posy, angle, startOffset, endOffset, startLength, width;
        public float angVel, vx, vy, vOmega;
    }

    struct LexLzBox
    {
        public float posx, posy, cos, sin, clx, sizeX, sizeY, rotPad;
    }

    static bool lexLaser2 = true;                 // --laserlegacy turns the new model off
    static LexLzRaw[] lzRaw = new LexLzRaw[MAX_LASERS];
    static LexLzRaw[] lzWork = new LexLzRaw[MAX_LASERS];
    static int nLzRaw = 0;
    static LexLzBox[] lzBoxes = new LexLzBox[L2_MAXB];
    static int nLzBox = 0;
    static int[] lzKOff = new int[64];
    static int[] lzKN = new int[64];
    static int lzPrepK = 0;
    static int lzPrepCalls = 0;
    static long lzBoxTotal = 0;

    // ---- Per-slot dynamic laser velocity tracker (ECL_ADD_LASER_ANGLE / SET_LASER_POS_REL) ----
    static int lzTrackStage = -1;
    static int lzTrackFs = -1;
    static bool[] lzPrevValid = new bool[MAX_LASERS];
    static int[] lzPrevState = new int[MAX_LASERS];
    static int[] lzPrevTimer = new int[MAX_LASERS];
    static int[] lzPrevStartTime = new int[MAX_LASERS];
    static int[] lzPrevDur = new int[MAX_LASERS];
    static int[] lzPrevFlags = new int[MAX_LASERS];
    static float[] lzPrevWidth = new float[MAX_LASERS];
    static float[] lzPrevAng = new float[MAX_LASERS];
    static float[] lzPrevPx = new float[MAX_LASERS];
    static float[] lzPrevPy = new float[MAX_LASERS];
    static float[] lzSlotAngVel = new float[MAX_LASERS];
    static float[] lzSlotVx = new float[MAX_LASERS];
    static float[] lzSlotVy = new float[MAX_LASERS];
    static float[] lzSlotVOmega = new float[MAX_LASERS];
    static bool[] lzPrevHasVel = new bool[MAX_LASERS];
    static bool[] lzPrevHasOmega = new bool[MAX_LASERS];
    static long lzDynSlots = 0;
    static float lzDynMaxAngVel = 0f;

    static void ResetLaserTracker()
    {
        lzTrackStage = -1;
        lzTrackFs = -1;
        for (int i = 0; i < MAX_LASERS; i++)
        {
            lzPrevValid[i] = false;
            lzPrevHasVel[i] = false;
            lzPrevHasOmega[i] = false;
            lzSlotAngVel[i] = 0f;
            lzSlotVx[i] = 0f;
            lzSlotVy[i] = 0f;
            lzSlotVOmega[i] = 0f;
        }
    }

    static float LzWrapAngle(float a)
    {
        if (float.IsNaN(a) || float.IsInfinity(a)) return 0f;
        const float PI = 3.14159265f;
        const float TWO_PI = 6.28318531f;
        int guard = 0;
        while (a > PI && guard++ < 16) a -= TWO_PI;
        guard = 0;
        while (a < -PI && guard++ < 16) a += TWO_PI;
        if (a > PI || a < -PI) a = (float)Math.IEEERemainder(a, TWO_PI);
        return a;
    }

    static void ReadLaserRaw2() { ReadLaserRaw2(-1, -1); }

    // Read every field of every in-use laser out of the 50 KB buffer that ReadLasers already
    // fetched, track per-slot angular/origin velocity across game frames, then precompute H frames.
    static void ReadLaserRaw2(int gameStage, int gameFs)
    {
        nLzRaw = 0;
        lzPrepK = 0;
        if (!lexLaser2) return;

        bool canTrack = (gameStage >= 0 && gameFs >= 0);
        bool sameFrame = false;
        int df = 0;
        if (canTrack)
        {
            if (gameStage != lzTrackStage || gameFs < lzTrackFs || gameFs - lzTrackFs > 6)
            {
                for (int i = 0; i < MAX_LASERS; i++)
                {
                    lzPrevValid[i] = false;
                    lzPrevHasVel[i] = false;
                    lzPrevHasOmega[i] = false;
                    lzSlotAngVel[i] = 0f; lzSlotVx[i] = 0f; lzSlotVy[i] = 0f; lzSlotVOmega[i] = 0f;
                }
            }
            else if (gameFs == lzTrackFs)
            {
                sameFrame = true;
            }
            else
            {
                df = gameFs - lzTrackFs;
            }
        }

        for (int i = 0; i < MAX_LASERS; i++)
        {
            int o = i * LASER_STRIDE;
            if (BitConverter.ToInt32(laserBuf, o + L2_OFF_INUSE) == 0)
            {
                if (canTrack && !sameFrame)
                {
                    lzPrevValid[i] = false;
                    lzPrevHasVel[i] = false;
                    lzPrevHasOmega[i] = false;
                    lzSlotAngVel[i] = 0f; lzSlotVx[i] = 0f; lzSlotVy[i] = 0f; lzSlotVOmega[i] = 0f;
                }
                continue;
            }
            float px = BitConverter.ToSingle(laserBuf, o + L2_OFF_POS);
            float py = BitConverter.ToSingle(laserBuf, o + L2_OFF_POS + 4);
            float ang = BitConverter.ToSingle(laserBuf, o + L2_OFF_ANGLE);
            float s0 = BitConverter.ToSingle(laserBuf, o + L2_OFF_START);
            float s1 = BitConverter.ToSingle(laserBuf, o + L2_OFF_END);
            float sl = BitConverter.ToSingle(laserBuf, o + L2_OFF_STARTLEN);
            float w = BitConverter.ToSingle(laserBuf, o + L2_OFF_WIDTH);
            float sp = BitConverter.ToSingle(laserBuf, o + L2_OFF_SPEED);
            if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(ang) || float.IsInfinity(px) || float.IsInfinity(py) || float.IsInfinity(ang)) continue;
            if (float.IsNaN(s0) || float.IsNaN(s1) || float.IsNaN(sl) || float.IsInfinity(s0) || float.IsInfinity(s1) || float.IsInfinity(sl)) continue;
            if (float.IsNaN(w) || float.IsNaN(sp) || float.IsInfinity(w) || float.IsInfinity(sp)) continue;
            if (w <= 0f || w > 200f) continue;
            int st = (int)laserBuf[o + L2_OFF_STATE];
            if (st < 0 || st > 2) continue;

            int fl = (int)BitConverter.ToUInt16(laserBuf, o + L2_OFF_FLAGS);
            int tmr = BitConverter.ToInt32(laserBuf, o + L2_OFF_TIMER);
            int stTime = BitConverter.ToInt32(laserBuf, o + L2_OFF_STARTTIME);
            int dur = BitConverter.ToInt32(laserBuf, o + L2_OFF_DURATION);

            float av = 0f, lvx = 0f, lvy = 0f, vom = 0f;
            if (canTrack)
            {
                if (sameFrame)
                {
                    av = lzSlotAngVel[i];
                    lvx = lzSlotVx[i];
                    lvy = lzSlotVy[i];
                    vom = lzSlotVOmega[i];
                }
                else
                {
                    bool matchedPrev = false;
                    if (df > 0 && lzPrevValid[i]
                        && stTime == lzPrevStartTime[i] && dur == lzPrevDur[i]
                        && fl == lzPrevFlags[i] && Math.Abs(w - lzPrevWidth[i]) < 0.5f
                        && ((st == lzPrevState[i] && tmr >= lzPrevTimer[i] + df - 1 && tmr <= lzPrevTimer[i] + df + 1)
                            || (st == lzPrevState[i] + 1 && tmr <= df + 1)))
                    {
                        matchedPrev = true;
                        float invDf = 1f / (float)df;
                        float dA = LzWrapAngle(ang - lzPrevAng[i]) * invDf;
                        float dX = (px - lzPrevPx[i]) * invDf;
                        float dY = (py - lzPrevPy[i]) * invDf;
                        if (Math.Abs(dA) <= 0.35f) av = dA;
                        if (Math.Abs(dX) <= 35f && Math.Abs(dY) <= 35f) { lvx = dX; lvy = dY; }

                        // 2nd-order velocity-rotation (circular/curved orbit) fit:
                        // If a laser origin orbits on a curve, its velocity rotates by dTheta each frame.
                        // Rotating (vx, vy) by vOmega traces the true circle with O(1) error instead of
                        // O(k^2) tangent hallucination across the playfield.
                        if (lzPrevHasVel[i])
                        {
                            float pvx = lzSlotVx[i], pvy = lzSlotVy[i];
                            float sp0 = (float)Math.Sqrt(pvx * pvx + pvy * pvy);
                            float sp1 = (float)Math.Sqrt(lvx * lvx + lvy * lvy);
                            if (sp0 >= 0.25f && sp1 >= 0.25f && sp1 >= sp0 * 0.65f && sp1 <= sp0 * 1.55f)
                            {
                                float cross = pvx * lvy - pvy * lvx;
                                float dot = pvx * lvx + pvy * lvy;
                                float dTheta = (float)Math.Atan2(cross, dot) * invDf;
                                if (Math.Abs(dTheta) >= 0.002f && Math.Abs(dTheta) <= 0.16f)
                                {
                                    if (lzPrevHasOmega[i] && (dTheta * lzSlotVOmega[i] > 0f))
                                        vom = 0.6f * lzSlotVOmega[i] + 0.4f * dTheta;
                                    else
                                        vom = dTheta;
                                }
                            }
                        }
                    }
                    lzPrevValid[i] = true;
                    lzPrevHasVel[i] = matchedPrev && (lvx * lvx + lvy * lvy >= 0.0625f);
                    lzPrevHasOmega[i] = matchedPrev && (vom != 0f);
                    lzPrevState[i] = st; lzPrevTimer[i] = tmr;
                    lzPrevStartTime[i] = stTime; lzPrevDur[i] = dur;
                    lzPrevFlags[i] = fl; lzPrevWidth[i] = w;
                    lzPrevAng[i] = ang; lzPrevPx[i] = px; lzPrevPy[i] = py;
                    lzSlotAngVel[i] = av; lzSlotVx[i] = lvx; lzSlotVy[i] = lvy; lzSlotVOmega[i] = vom;
                    if (Math.Abs(av) > 1e-4f || Math.Abs(lvx) > 0.05f || Math.Abs(lvy) > 0.05f)
                    {
                        lzDynSlots++;
                        if (Math.Abs(av) > lzDynMaxAngVel) lzDynMaxAngVel = Math.Abs(av);
                    }
                }
            }

            LexLzRaw r;
            r.inUse = true;
            r.state = st;
            r.flags = fl;
            r.timer = tmr;
            r.startTime = stTime;
            r.hitboxStartTime = BitConverter.ToInt32(laserBuf, o + L2_OFF_HITSTARTTIME);
            r.duration = dur;
            r.endTime = BitConverter.ToInt32(laserBuf, o + L2_OFF_ENDTIME);
            r.hitboxEndTime = BitConverter.ToInt32(laserBuf, o + L2_OFF_HITENDTIME);
            r.speed = sp; r.posx = px; r.posy = py; r.angle = ang;
            r.startOffset = s0; r.endOffset = s1; r.startLength = sl; r.width = w;
            r.angVel = av; r.vx = lvx; r.vy = lvy; r.vOmega = vom;
            lzRaw[nLzRaw++] = r;
        }
        if (canTrack && !sameFrame)
        {
            lzTrackStage = gameStage;
            lzTrackFs = gameFs;
        }
        LexLaserPrep();
    }

    static void LexLaserPrep()
    {
        lzPrepK = 0;
        if (!lexLaser2) return;
        int H = lexiH < 1 ? 1 : (lexiH > 60 ? 60 : lexiH);
        for (int i = 0; i < nLzRaw; i++) lzWork[i] = lzRaw[i];
        nLzBox = 0;
        for (int k = 1; k <= H; k++)
        {
            lzKOff[k] = nLzBox;
            for (int i = 0; i < nLzRaw; i++) LexLaserStep(ref lzWork[i], k);
            lzKN[k] = nLzBox - lzKOff[k];
        }
        lzPrepK = H;
        lzPrepCalls++;
        lzBoxTotal += nLzBox;
    }

    static void LexLzAddBox(ref LexLzRaw L, float sizeX, float sizeY)
    {
        LexLzAddBox(ref L, sizeX, sizeY, 0f);
    }

    static void LexLzAddBox(ref LexLzRaw L, float sizeX, float sizeY, float rotPad)
    {
        if (nLzBox >= lzBoxes.Length) return;
        float len = L.endOffset - L.startOffset;
        LexLzBox b;
        b.posx = L.posx; b.posy = L.posy;
        b.cos = (float)Math.Cos(L.angle);
        b.sin = (float)Math.Sin(L.angle);
        b.clx = L.startOffset + len * 0.5f;
        b.sizeX = sizeX; b.sizeY = sizeY;
        b.rotPad = rotPad;
        lzBoxes[nLzBox++] = b;
    }

    static void LexLaserStep(ref LexLzRaw L) { LexLaserStep(ref L, 1); }

    // One engine frame for one laser. Port of EnemyManager(prio 10) ECL laser rotation/move
    // followed by BulletManager::OnUpdate(prio 12) laser loop, including the fall-through from
    // SPAWNING into ACTIVE and from ACTIVE into DESPAWNING, the ZUN width/2 "size.x" bug, and
    // the unconditional timer++ at the end of the frame.
    static void LexLaserStep(ref LexLzRaw L, int k)
    {
        if (!L.inUse) return;
        if (L.angVel != 0f) L.angle += L.angVel;
        if (L.vOmega != 0f && (L.vx != 0f || L.vy != 0f))
        {
            float cw = (float)Math.Cos(L.vOmega);
            float sw = (float)Math.Sin(L.vOmega);
            float nvx = L.vx * cw - L.vy * sw;
            float nvy = L.vx * sw + L.vy * cw;
            L.vx = nvx;
            L.vy = nvy;
        }
        if (L.vx != 0f) L.posx += L.vx;
        if (L.vy != 0f) L.posy += L.vy;
        float rPad = 0f;
        if (L.angVel != 0f || L.vx != 0f || L.vy != 0f)
        {
            rPad = k * (Math.Abs(L.angVel) * 28f + (Math.Abs(L.vx) + Math.Abs(L.vy)) * 0.12f);
            if (rPad > 3.5f) rPad = 3.5f;
        }
        L.endOffset += L.speed;                                  // effectiveFramerateMultiplier ~= 1.0
        if (L.startLength < L.endOffset - L.startOffset) L.startOffset = L.endOffset - L.startLength;
        if (L.startOffset < 0f) L.startOffset = 0f;
        float len = L.endOffset - L.startOffset;
        float hbY = L.width * 0.5f;
        float hbX = len;
        while (true)
        {
            if (L.state == 0)
            {
                if ((L.flags & 1) == 0)
                {
                    int waitTime = L.startTime > 30 ? 30 : L.startTime;
                    float dispW;
                    if (L.startTime - waitTime < L.timer) dispW = (float)L.timer * L.width / (float)L.startTime;
                    else dispW = 1.2f;
                    hbX = dispW * 0.5f;
                }
                if (L.timer >= L.hitboxStartTime) LexLzAddBox(ref L, hbX, hbY, rPad);
                if (L.timer < L.startTime) break;
                L.timer = 0;
                L.state = 1;
            }
            if (L.state == 1)
            {
                LexLzAddBox(ref L, hbX, hbY, rPad);
                if (L.timer < L.duration) break;
                L.timer = 0;
                L.state = 2;
                if (L.endTime == 0) { L.inUse = false; break; }
            }
            if (L.state == 2)
            {
                if ((L.flags & 1) == 0 && L.endTime > 0)
                {
                    float w = L.width - (float)L.timer * L.width / (float)L.endTime;
                    hbX = w * 0.5f;
                }
                if (L.timer < L.hitboxEndTime) LexLzAddBox(ref L, hbX, hbY, rPad);
                if (L.timer >= L.endTime) L.inUse = false;
                break;
            }
            break;
        }
        if (L.startOffset >= 640f) L.inUse = false;               // GAME_WINDOW_WIDTH == 640
        L.timer++;
    }

    // Non-destructive laser step for long-horizon predictors (e.g., ReachGrid k=27..86).
    // Identical kinematics/state machine to LexLaserStep, but emits active boxes into `dst`
    // (or skips box emission when dst == null for fast-forwarding k=1..H).
    static void LexLaserStepInto(ref LexLzRaw L, int k, LexLzBox[] dst, ref int dstCnt)
    {
        if (!L.inUse) return;
        if (L.angVel != 0f) L.angle += L.angVel;
        if (L.vOmega != 0f && (L.vx != 0f || L.vy != 0f))
        {
            float cw = (float)Math.Cos(L.vOmega);
            float sw = (float)Math.Sin(L.vOmega);
            float nvx = L.vx * cw - L.vy * sw;
            float nvy = L.vx * sw + L.vy * cw;
            L.vx = nvx;
            L.vy = nvy;
        }
        if (L.vx != 0f) L.posx += L.vx;
        if (L.vy != 0f) L.posy += L.vy;
        float rPad = 0f;
        if (L.angVel != 0f || L.vx != 0f || L.vy != 0f)
        {
            rPad = k * (Math.Abs(L.angVel) * 28f + (Math.Abs(L.vx) + Math.Abs(L.vy)) * 0.12f);
            if (rPad > 3.5f) rPad = 3.5f;
        }
        L.endOffset += L.speed;
        if (L.startLength < L.endOffset - L.startOffset) L.startOffset = L.endOffset - L.startLength;
        if (L.startOffset < 0f) L.startOffset = 0f;
        float len = L.endOffset - L.startOffset;
        float hbY = L.width * 0.5f;
        float hbX = len;
        bool emit = (dst != null);
        while (true)
        {
            if (L.state == 0)
            {
                if ((L.flags & 1) == 0)
                {
                    int waitTime = L.startTime > 30 ? 30 : L.startTime;
                    float dispW;
                    if (L.startTime - waitTime < L.timer) dispW = (float)L.timer * L.width / (float)L.startTime;
                    else dispW = 1.2f;
                    hbX = dispW * 0.5f;
                }
                if (emit && L.timer >= L.hitboxStartTime && dstCnt < dst.Length)
                {
                    LexLzBox b;
                    b.posx = L.posx; b.posy = L.posy;
                    b.cos = (float)Math.Cos(L.angle); b.sin = (float)Math.Sin(L.angle);
                    b.clx = L.startOffset + len * 0.5f;
                    b.sizeX = hbX; b.sizeY = hbY; b.rotPad = rPad;
                    dst[dstCnt++] = b;
                }
                if (L.timer < L.startTime) break;
                L.timer = 0;
                L.state = 1;
            }
            if (L.state == 1)
            {
                if (emit && dstCnt < dst.Length)
                {
                    LexLzBox b;
                    b.posx = L.posx; b.posy = L.posy;
                    b.cos = (float)Math.Cos(L.angle); b.sin = (float)Math.Sin(L.angle);
                    b.clx = L.startOffset + len * 0.5f;
                    b.sizeX = hbX; b.sizeY = hbY; b.rotPad = rPad;
                    dst[dstCnt++] = b;
                }
                if (L.timer < L.duration) break;
                L.timer = 0;
                L.state = 2;
                if (L.endTime == 0) { L.inUse = false; break; }
            }
            if (L.state == 2)
            {
                if ((L.flags & 1) == 0 && L.endTime > 0)
                {
                    float w = L.width - (float)L.timer * L.width / (float)L.endTime;
                    hbX = w * 0.5f;
                }
                if (emit && L.timer < L.hitboxEndTime && dstCnt < dst.Length)
                {
                    LexLzBox b;
                    b.posx = L.posx; b.posy = L.posy;
                    b.cos = (float)Math.Cos(L.angle); b.sin = (float)Math.Sin(L.angle);
                    b.clx = L.startOffset + len * 0.5f;
                    b.sizeX = hbX; b.sizeY = hbY; b.rotPad = rPad;
                    dst[dstCnt++] = b;
                }
                if (L.timer >= L.endTime) L.inUse = false;
                break;
            }
            break;
        }
        if (L.startOffset >= 640f) L.inUse = false;
        L.timer++;
    }

    static bool LexLzAnyHit(int k, float sx, float sy, float pad)
    {
        if (k < 1 || k > lzPrepK) return false;
        int off = lzKOff[k];
        int cnt = lzKN[k];
        float ph = pHalf + pad;
        for (int i = 0; i < cnt; i++)
        {
            LexLzBox b = lzBoxes[off + i];
            float dx = sx - b.posx, dy = sy - b.posy;
            float u = b.cos * dx + b.sin * dy - b.clx;
            float v = b.cos * dy - b.sin * dx;
            if (Math.Abs(u) <= b.sizeX * 0.5f + ph && Math.Abs(v) <= b.sizeY * 0.5f + ph) return true;
        }
        return false;
    }

    static float LexLzClear(int k, float sx, float sy)
    {
        if (k < 1 || k > lzPrepK) return 999f;
        int off = lzKOff[k];
        int cnt = lzKN[k];
        float best = 999f;
        for (int i = 0; i < cnt; i++)
        {
            LexLzBox b = lzBoxes[off + i];
            float dx = sx - b.posx, dy = sy - b.posy;
            float u = b.cos * dx + b.sin * dy - b.clx;
            float v = b.cos * dy - b.sin * dx;
            float gx = Math.Abs(u) - (b.sizeX * 0.5f + pHalf);
            float gy = Math.Abs(v) - (b.sizeY * 0.5f + pHalf + b.rotPad);
            float c = gx > gy ? gx : gy;
            if (b.rotPad > 0f && c <= 0f)
            {
                float gyRaw = Math.Abs(v) - (b.sizeY * 0.5f + pHalf);
                float cRaw = gx > gyRaw ? gx : gyRaw;
                if (cRaw > 0f) c = 0.1f;
            }
            if (c < best) best = c;
        }
        return best;
    }

    // doc144: hitboxes of the CURRENT recorded state, no stepping. Used by the offline judge
    // (LexDead0) so replay survival is measured against the engine's real per-phase geometry
    // instead of the old 512-cell approximation. Mirrors the three state blocks of
    // LexLaserStep without the endOffset advance / state transition / timer increment.
    static void LexLzNowBoxes(ref LexLzRaw L)
    {
        if (!L.inUse) return;
        float len = L.endOffset - L.startOffset;
        float hbY = L.width * 0.5f;
        float hbX = len;
        if (L.state == 0)
        {
            if ((L.flags & 1) == 0)
            {
                int waitTime = L.startTime > 30 ? 30 : L.startTime;
                float dispW;
                if (L.startTime - waitTime < L.timer) dispW = (float)L.timer * L.width / (float)L.startTime;
                else dispW = 1.2f;
                hbX = dispW * 0.5f;
            }
            if (L.timer >= L.hitboxStartTime) LexLzAddBox(ref L, hbX, hbY);
        }
        else if (L.state == 1) LexLzAddBox(ref L, len, hbY);
        else
        {
            if ((L.flags & 1) == 0 && L.endTime > 0)
            {
                float w = L.width - (float)L.timer * L.width / (float)L.endTime;
                hbX = w * 0.5f;
            }
            if (L.timer < L.hitboxEndTime) LexLzAddBox(ref L, hbX, hbY);
        }
    }

    // Non-destructive current-frame (k=0) active laser box builder for ValNetFeatures & RecBin.
    // Does NOT mutate global lzBoxes[] or nLzBox used by PlannerV3.
    static int LexLzGetNowBoxes(LexLzBox[] dst, int maxDst)
    {
        int n = 0;
        for (int i = 0; i < nLzRaw && n < maxDst; i++)
        {
            LexLzRaw L = lzRaw[i];
            if (!L.inUse) continue;
            float len = L.endOffset - L.startOffset;
            float hbY = L.width * 0.5f;
            float hbX = len;
            bool add = false;
            if (L.state == 0)
            {
                if ((L.flags & 1) == 0)
                {
                    int waitTime = L.startTime > 30 ? 30 : L.startTime;
                    float dispW = (L.startTime - waitTime < L.timer) ? ((float)L.timer * L.width / (float)L.startTime) : 1.2f;
                    hbX = dispW * 0.5f;
                }
                if (L.timer >= L.hitboxStartTime) add = true;
            }
            else if (L.state == 1)
            {
                add = true;
            }
            else
            {
                if ((L.flags & 1) == 0 && L.endTime > 0)
                {
                    float w = L.width - (float)L.timer * L.width / (float)L.endTime;
                    hbX = w * 0.5f;
                }
                if (L.timer < L.hitboxEndTime) add = true;
            }
            if (add)
            {
                LexLzBox b;
                b.posx = L.posx; b.posy = L.posy;
                b.cos = (float)Math.Cos(L.angle);
                b.sin = (float)Math.Sin(L.angle);
                b.clx = L.startOffset + len * 0.5f;
                b.sizeX = hbX; b.sizeY = hbY;
                b.rotPad = 0f;
                dst[n++] = b;
            }
        }
        return n;
    }

    static bool LexLzNowHitAt(SlFrame s, float px, float py)
    {
        if (s.rz == null || s.nrz <= 0) return false;
        nLzBox = 0;
        for (int i = 0; i < s.nrz && i < MAX_LASERS; i++) { LexLzRaw L = s.rz[i]; LexLzNowBoxes(ref L); }
        float ph = pHalf;
        for (int i = 0; i < nLzBox; i++)
        {
            LexLzBox b = lzBoxes[i];
            float dx = px - b.posx, dy = py - b.posy;
            float u = b.cos * dx + b.sin * dy - b.clx;
            float v = b.cos * dy - b.sin * dx;
            if (Math.Abs(u) <= b.sizeX * 0.5f + ph && Math.Abs(v) <= b.sizeY * 0.5f + ph) return true;
        }
        return false;
    }

    // --lasertest <cases.txt> <out.txt>: parity harness against an independent reference
    // implementation. Input grammar:
    //   C <id> <state> <flags> <timer> <startTime> <hitStartTime> <duration> <endTime>
    //     <hitEndTime> <speed> <posx> <posy> <angle> <startOffset> <endOffset>
    //     <startLength> <width> <K>
    //   Q <px> <py>            (one or more, apply to the same case)
    //   # comment / blank lines ignored
    // Output: R <id> <k> <qi> <hit> for k = 0 .. K-1 (k = one simulated engine frame).
    static void LaserSelfTest(string inPath, string outPath)
    {
        string[] lines = File.ReadAllLines(inPath);
        StringBuilder sb = new StringBuilder();
        int i = 0;
        int cases = 0, queries = 0;
        char[] sep = new char[] { ' ', '\t' };
        while (i < lines.Length)
        {
            string t = lines[i].Trim();
            if (t.Length == 0 || t[0] == '#') { i++; continue; }
            if (t[0] != 'C') { i++; continue; }
            string[] f = t.Split(sep, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 19) { i++; continue; }
            int id = int.Parse(f[1], CultureInfo.InvariantCulture);
            LexLzRaw L;
            L.inUse = true;
            L.state = int.Parse(f[2], CultureInfo.InvariantCulture);
            L.flags = int.Parse(f[3], CultureInfo.InvariantCulture);
            L.timer = int.Parse(f[4], CultureInfo.InvariantCulture);
            L.startTime = int.Parse(f[5], CultureInfo.InvariantCulture);
            L.hitboxStartTime = int.Parse(f[6], CultureInfo.InvariantCulture);
            L.duration = int.Parse(f[7], CultureInfo.InvariantCulture);
            L.endTime = int.Parse(f[8], CultureInfo.InvariantCulture);
            L.hitboxEndTime = int.Parse(f[9], CultureInfo.InvariantCulture);
            L.speed = float.Parse(f[10], CultureInfo.InvariantCulture);
            L.posx = float.Parse(f[11], CultureInfo.InvariantCulture);
            L.posy = float.Parse(f[12], CultureInfo.InvariantCulture);
            L.angle = float.Parse(f[13], CultureInfo.InvariantCulture);
            L.startOffset = float.Parse(f[14], CultureInfo.InvariantCulture);
            L.endOffset = float.Parse(f[15], CultureInfo.InvariantCulture);
            L.startLength = float.Parse(f[16], CultureInfo.InvariantCulture);
            L.width = float.Parse(f[17], CultureInfo.InvariantCulture);
            L.angVel = 0f; L.vx = 0f; L.vy = 0f; L.vOmega = 0f;
            int K = int.Parse(f[18], CultureInfo.InvariantCulture);
            i++;
            List<float> qx = new List<float>();
            List<float> qy = new List<float>();
            while (i < lines.Length)
            {
                string q = lines[i].Trim();
                if (q.Length == 0) { i++; continue; }
                if (q[0] != 'Q') break;
                string[] g = q.Split(sep, StringSplitOptions.RemoveEmptyEntries);
                if (g.Length >= 3)
                {
                    qx.Add(float.Parse(g[1], CultureInfo.InvariantCulture));
                    qy.Add(float.Parse(g[2], CultureInfo.InvariantCulture));
                }
                i++;
            }
            for (int k = 0; k < K; k++)
            {
                nLzBox = 0;
                LexLaserStep(ref L);
                for (int qi = 0; qi < qx.Count; qi++)
                {
                    bool hit = false;
                    for (int bi = 0; bi < nLzBox; bi++)
                    {
                        LexLzBox b = lzBoxes[bi];
                        float dx = qx[qi] - b.posx, dy = qy[qi] - b.posy;
                        float u = b.cos * dx + b.sin * dy - b.clx;
                        float v = b.cos * dy - b.sin * dx;
                        if (Math.Abs(u) <= b.sizeX * 0.5f + pHalf && Math.Abs(v) <= b.sizeY * 0.5f + pHalf) { hit = true; break; }
                    }
                    sb.Append("R ").Append(id).Append(' ').Append(k).Append(' ').Append(qi).Append(' ').Append(hit ? 1 : 0).Append('\n');
                    queries++;
                }
            }
            cases++;
        }
        File.WriteAllText(outPath, sb.ToString());
        Console.WriteLine("LASERTEST cases=" + cases + " queries=" + queries + " boxesLast=" + nLzBox);
    }
}

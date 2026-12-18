using System;

// ---------------------------------------------------------------------------------------
// Exact trajectory predictor for command-driven th07 bullets (full decomp reproduction).
// Source of truth: C:\touhou\ref\dec\th07-main\src\th07\BulletManager.cpp & GameManager.cpp
//   BulletManager::OnUpdate (0x00425a50) = RunCommands(); then the 7 update functions in
//   this exact fixed order; then pos += velocity; then timers++.
//     0x1    UpdateBulletBurstSpeed                 (0x004250d0)
//     0x10   UpdateBulletTargetVelocity             (0x004251a0)
//     0x20   UpdateBulletTargetAngle                (0x00425310)
//     0x40   UpdateBulletDirChangeAndResume         (0x00425400)
//     0x100  UpdateBulletDirChangeAbsoluteAndResume (0x00425580)
//     0x80   UpdateBulletDirChangeAimAtPlayer       (0x00425700) decel -> snap-aim at timer==dur
//     0xc00  UpdateBulletBounce                     (0x004258a0) IsInBounds + wall reflection
//   Plus sequential Bullet::RunCommands() over commands[0..4] (BulletManager.cpp:349-445).
//
// Struct offsets verified against BulletManager.hpp (C_ASSERT sizeof(Bullet) == 0xD68):
//   0xB89 bulletHeight (u8) | 0xBF4 exFlags (u16) | 0xBF6 moreFlags (u16)
//   0xC10 curCmdIdx (i32)   | 0xC14 commands[5] (stride 0x18)
//   0xC8C CS0 | 0xCB8 CS1 | 0xCE4 CS2 | 0xD10 CS3 | 0xD3C CS4 (stride 0x2C)
// ---------------------------------------------------------------------------------------
partial class Bot
{
    const int OFF_BULLET_H = 0xB89;
    const int OFF_MOREFLAGS = 0xBF6;
    const int OFF_CURCMDIDX = 0xC10;
    const int OFF_CMDS = 0xC14;
    const int CMD_STRIDE = 0x18;
    const int OFF_CS0 = 0xC8C, OFF_CS3 = 0xD10, OFF_CS4 = 0xD3C;
    const int C2MASK = 0xDF1;                     // 0x1|0x10|0x20|0x40|0x80|0x100|0x400|0x800
    const int C2K = 112;                          // path length in game frames (covers H<=48 + ReachGrid 60f)
    const int C2MAX = 1024;
    const float C2PI = 3.14159265f;
    static bool lexCurve2 = false;                // default off == old behaviour, bit for bit
    static bool curvestat = false;                // --curvestat: print the C2STAT line at exit
    static int c2cur = -1;                        // build id of the newest C2Build()
    static int[] c2stamp = C2Fill(C2MAX, -2);
    static int[] c2fs = new int[C2MAX];           // game frame of the build that filled the path
    static float[] c2px = new float[C2MAX * (C2K + 1)];
    static float[] c2py = new float[C2MAX * (C2K + 1)];
    static float[] c2tvx = new float[C2MAX], c2tvy = new float[C2MAX];
    static int[] c2len = new int[C2MAX];
    static byte[] c2fbuf = new byte[4];
    // previous build indexed by bullet slot, only for the C2STAT accuracy probe
    static int[] c2prevCid = C2Fill(MAX_BULLETS + 2, -1);
    static float[] c2prevX = new float[MAX_BULLETS + 2], c2prevY = new float[MAX_BULLETS + 2];
    static float[] c2prevVx = new float[MAX_BULLETS + 2], c2prevVy = new float[MAX_BULLETS + 2];
    static int c2nBuild, c2nBulMax, c2tail;
    static long c2chk, c2bad;
    static double c2sum, c2lsum, c2multSum;
    static float c2max, c2lmax;

    // Static zero-alloc scratch for commands[0..4] during C2Build()
    static float[] c2CmdSpd = new float[5];
    static float[] c2CmdAng = new float[5];
    static int[] c2CmdDur = new int[5];
    static int[] c2CmdLoop = new int[5];
    static uint[] c2CmdType = new uint[5];
    static int[] c2CmdFlag = new int[5];

    static int[] C2Fill(int n, int v) { int[] a = new int[n]; for (int i = 0; i < n; i++) a[i] = v; return a; }
    static float C2Norm(float a) { while (a > C2PI) a -= 2f * C2PI; while (a < -C2PI) a += 2f * C2PI; return a; }
    static bool C2Has(int cid) { return c2cur >= 0 && cid >= 0 && cid < C2MAX && c2stamp[cid] == c2cur; }

    // Exact reproduction of GameManager::IsInBounds (GameManager.cpp:40-63)
    static bool C2IsInBounds(float x, float y, float wPx, float hPx)
    {
        if (wPx * 0.5f + x < 0f) return false;
        if (x - wPx * 0.5f > 384f) return false;
        if (hPx * 0.5f + y < 0f) return false;
        if (y - hPx * 0.5f > 448f) return false;
        return true;
    }

    static void C2PosAt(int cid, int j, out float x, out float y)
    {
        int b = cid * (C2K + 1);
        int len = c2len[cid];
        if (j < 0) j = 0;
        if (j <= len) { x = c2px[b + j]; y = c2py[b + j]; }
        else { int e = j - len; x = c2px[b + len] + c2tvx[cid] * e; y = c2py[b + len] + c2tvy[cid] * e; }
    }

    // position k frames after the current decision frame (k >= 1)
    static void C2Pos(int cid, int k, out float x, out float y)
    {
        int dt = curFrame - c2fs[cid];
        if (dt < 0) dt = 0;
        C2PosAt(cid, k + dt, out x, out y);
    }

    // Pure-C# trajectory simulator matching BulletManager::OnUpdate (0x00425a50) line-for-line.
    // Used both by online C2Build() and by offline --physicstest unit tests.
    static int C2SimPath(
        float bx, float by, float vx, float vy, float a, float spdField,
        int ef, ushort moreFlags, int curCmdIdx, float sprPx, float mult,
        float aimPx, float aimPy,
        int u0,
        int u1, int d1, float ax, float ay,
        int u2, int d2, float dA, float dS,
        int u3, int d3, float a3, float s3, int maxT3, int m3,
        float s4, int bCnt4, int bMax4,
        float[] cmdSpd, float[] cmdAng, int[] cmdDur, int[] cmdLoop, uint[] cmdType, int[] cmdFlag,
        float[] outX, float[] outY, int baseI, int maxK,
        out float termVx, out float termVy)
    {
        outX[baseI] = bx;
        outY[baseI] = by;
        int len = 0;
        for (int k = 1; k <= maxK; k++)
        {
            // ---- Bullet::RunCommands() (BulletManager.cpp:349-445) ----
            if (cmdType != null)
            {
                while (curCmdIdx >= 0 && curCmdIdx < 5)
                {
                    uint ct = cmdType[curCmdIdx];
                    if (ct == 0) break;
                    if (cmdFlag[curCmdIdx] == 0 && ef != 0) break;
                    if (((uint)moreFlags & ct) == 0) { curCmdIdx++; continue; }
                    switch (ct)
                    {
                        case 1u:
                            ef |= 1;
                            u0 = 0;
                            break;
                        case 0x10u:
                            ef |= 0x10;
                            float c1Ang = cmdAng[curCmdIdx] > -990f ? cmdAng[curCmdIdx] : a;
                            float c1Spd = cmdSpd[curCmdIdx];
                            u1 = 0;
                            d1 = cmdDur[curCmdIdx];
                            ax = (float)Math.Cos(c1Ang) * (c1Spd * mult);
                            ay = (float)Math.Sin(c1Ang) * (c1Spd * mult);
                            break;
                        case 0x20u:
                            ef |= 0x20;
                            dS = cmdSpd[curCmdIdx];
                            dA = cmdAng[curCmdIdx];
                            u2 = 0;
                            d2 = cmdDur[curCmdIdx];
                            break;
                        case 0x40u:
                        case 0x80u:
                        case 0x100u:
                            ef |= (int)ct;
                            // ZUN quirk (BulletManager.cpp:414-417): cmd.speed -> cs3.angle, cmd.angle -> cs3.speed
                            a3 = cmdSpd[curCmdIdx];
                            s3 = cmdAng[curCmdIdx] > -999f ? cmdAng[curCmdIdx] : spdField;
                            u3 = 0;
                            d3 = cmdDur[curCmdIdx];
                            maxT3 = cmdLoop[curCmdIdx];
                            m3 = 0;
                            break;
                        case 0x400u:
                        case 0x800u:
                            ef |= (int)ct;
                            s4 = cmdSpd[curCmdIdx] >= 0f ? cmdSpd[curCmdIdx] : spdField;
                            bMax4 = cmdDur[curCmdIdx];
                            bCnt4 = 0;
                            break;
                        case 0x2000u:
                            curCmdIdx++;
                            continue;
                    }
                    curCmdIdx++;
                    break;
                }
            }

            // ---- 1) 0x1 UpdateBulletBurstSpeed ----
            if ((ef & 0x1) != 0)
            {
                if (u0 <= 16)
                {
                    float s1 = 5f - u0 * 5f / 16f;
                    float mag = (s1 + spdField) * mult;
                    vx = (float)Math.Cos(a) * mag;
                    vy = (float)Math.Sin(a) * mag;
                }
                else ef ^= 0x1;
                u0++;
            }

            // ---- 2) 0x10 UpdateBulletTargetVelocity ----
            if ((ef & 0x10) != 0)
            {
                if (u1 >= d1) ef &= ~0x10;
                else
                {
                    vx += ax * mult;
                    vy += ay * mult;
                    if (vx > 1e-4f || vx < -1e-4f || vy > 1e-4f || vy < -1e-4f)
                        a = (float)Math.Atan2(vy, vx);
                }
                u1++;
            }

            // ---- 3) 0x20 UpdateBulletTargetAngle ----
            if ((ef & 0x20) != 0)
            {
                if (u2 >= d2) ef &= ~0x20;
                else
                {
                    a = C2Norm(a + dA * mult);
                    spdField += dS * mult;
                    float mag = spdField * mult;
                    vx = (float)Math.Cos(a) * mag;
                    vy = (float)Math.Sin(a) * mag;
                }
                u2++;
            }

            // ---- 4) 0x40 UpdateBulletDirChangeAndResume ----
            if ((ef & 0x40) != 0)
            {
                if (u3 >= d3)
                {
                    m3++;
                    if (m3 >= maxT3) ef &= ~0x40;
                    a = C2Norm(a + a3);
                    spdField = s3;
                    vx = (float)Math.Cos(a) * s3 * mult;
                    vy = (float)Math.Sin(a) * s3 * mult;
                    u3 = 0;
                }
                else
                {
                    float spdLocal = d3 > 0 ? (spdField - u3 * spdField / (float)d3) : spdField;
                    vx = (float)Math.Cos(a) * spdLocal * mult;
                    vy = (float)Math.Sin(a) * spdLocal * mult;
                }
                u3++;
            }

            // ---- 5) 0x100 UpdateBulletDirChangeAbsoluteAndResume ----
            if ((ef & 0x100) != 0)
            {
                if (u3 >= d3)
                {
                    m3++;
                    if (m3 >= maxT3) ef &= ~0x100;
                    a = a3;
                    spdField = s3;
                    vx = (float)Math.Cos(a) * s3 * mult;
                    vy = (float)Math.Sin(a) * s3 * mult;
                    u3 = 0;
                }
                else
                {
                    float spdLocal = d3 > 0 ? (spdField - u3 * spdField / (float)d3) : spdField;
                    vx = (float)Math.Cos(a) * spdLocal * mult;
                    vy = (float)Math.Sin(a) * spdLocal * mult;
                }
                u3++;
            }

            // ---- 6) 0x80 UpdateBulletDirChangeAimAtPlayer (BulletManager.cpp:843-873) ----
            if ((ef & 0x80) != 0)
            {
                if (u3 >= d3)
                {
                    m3++;
                    if (m3 >= maxT3) ef &= ~0x80;
                    float dxp = aimPx - bx, dyp = aimPy - by;
                    float toPl = (dxp == 0f && dyp == 0f) ? (C2PI * 0.5f) : (float)Math.Atan2(dyp, dxp);
                    a = C2Norm(toPl + a3);
                    spdField = s3;
                    vx = (float)Math.Cos(a) * s3 * mult;
                    vy = (float)Math.Sin(a) * s3 * mult;
                    u3 = 0;
                }
                else
                {
                    float spdLocal = d3 > 0 ? (spdField - u3 * spdField / (float)d3) : spdField;
                    vx = (float)Math.Cos(a) * spdLocal * mult;
                    vy = (float)Math.Sin(a) * spdLocal * mult;
                }
                u3++;
            }

            // ---- 7) 0xC00 UpdateBulletBounce (BulletManager.cpp:876-909) ----
            if ((ef & 0xC00) != 0)
            {
                if (!C2IsInBounds(bx, by, sprPx, sprPx))
                {
                    if (bx < 0f || bx >= 384f)
                        a = C2Norm(-a - C2PI);
                    if (by < 0f || (by >= 448f && (ef & 0x400) != 0))
                        a = -a;
                    spdField = s4;
                    vx = (float)Math.Cos(a) * s4 * mult;
                    vy = (float)Math.Sin(a) * s4 * mult;
                    bCnt4++;
                    if (bCnt4 >= bMax4) ef &= ~0xC00;
                }
            }

            bx += vx;
            by += vy;
            outX[baseI + k] = bx;
            outY[baseI + k] = by;
            len = k;

            bool hasMoreCmd = (cmdType != null && curCmdIdx >= 0 && curCmdIdx < 5 && cmdType[curCmdIdx] != 0);
            if (ef == 0 && !hasMoreCmd) break;
        }
        termVx = vx;
        termVy = vy;
        return len;
    }

    static void C2Build()
    {
        // ---- 1) accuracy probe: last build's prediction for THIS frame vs the fresh read ----
        if (curvestat && c2cur >= 0)
        {
            for (int i = 0; i < nBullets; i++)
            {
                int sl = bullets[i].slot;
                if (sl < 0 || sl >= c2prevCid.Length) continue;
                int pc = c2prevCid[sl];
                if (pc < 0) continue;
                int dt = curFrame - c2fs[pc];
                if (dt <= 0) continue;
                float pxs, pys;
                C2PosAt(pc, dt, out pxs, out pys);
                float dx = bullets[i].x - pxs, dy = bullets[i].y - pys;
                float e = (float)Math.Sqrt(dx * dx + dy * dy);
                float lxs = c2prevX[sl] + c2prevVx[sl] * dt, lys = c2prevY[sl] + c2prevVy[sl] * dt;
                float ldx = bullets[i].x - lxs, ldy = bullets[i].y - lys;
                float el = (float)Math.Sqrt(ldx * ldx + ldy * ldy);
                c2chk++; c2sum += e; c2lsum += el;
                if (e > c2max) c2max = e;
                if (el > c2lmax) c2lmax = el;
                if (e > 2f) c2bad++;
            }
        }
        c2cur++;
        c2nBuild++;
        for (int q = 0; q < c2prevCid.Length; q++) c2prevCid[q] = -1;
        // ---- 2) frame-rate multiplier: every velocity in the engine is scaled by it ----
        float mult = 1f;
        IntPtr rd;
        if (ReadProcessMemory(hProc, (IntPtr)(int)(G_SUPERVISOR + OFF_FRAMERATE_MULT), c2fbuf, 4, out rd))
        {
            float m = BitConverter.ToSingle(c2fbuf, 0);
            if (m > 0.05f && m < 2.0f) mult = m;
        }
        curEffectiveMult = mult;
        c2multSum += mult;
        int simK = (lexiH > 0 ? lexiH + 4 : C2K);
        if (rgEnabled)
        {
            int rgH = pv3H < 6 ? 6 : (pv3H > PV3_MAXH ? PV3_MAXH : pv3H);
            int rgNeed = rgH + RG_STEPS * 2 + 2;
            if (rgNeed > simK) simK = rgNeed;
        }
        if (simK < 36) simK = 36;
        if (simK > C2K) simK = C2K;
        int cid = 0;
        int nbul = 0;
        for (int i = 0; i < nBullets; i++)
        {
            Blt bb = bullets[i];
            bullets[i].cid = -1;
            int sl = bb.slot;
            if (sl >= 0 && sl < c2prevCid.Length)
            {
                c2prevX[sl] = bb.x; c2prevY[sl] = bb.y;
                c2prevVx[sl] = bb.vx; c2prevVy[sl] = bb.vy;
            }
            if (bb.st != 1) continue;                        // spawn animations handled separately
            int o = sl * BULLET_STRIDE;
            int curCmd = BitConverter.ToInt32(bulletBuf, o + OFF_CURCMDIDX);
            bool hasQueuedCmd = false;
            if (curCmd >= 0 && curCmd < 5)
            {
                uint nextType = BitConverter.ToUInt32(bulletBuf, o + OFF_CMDS + curCmd * CMD_STRIDE + 16);
                if (nextType != 0) hasQueuedCmd = true;
            }
            int ex = bb.ex;
            if ((ex & C2MASK) == 0 && !hasQueuedCmd) continue;
            if ((ex & ~C2MASK) != 0) { c2tail++; continue; }
            if (cid >= C2MAX) break;

            ushort moreFlags = BitConverter.ToUInt16(bulletBuf, o + OFF_MOREFLAGS);
            byte bh = bulletBuf[o + OFF_BULLET_H];
            float sprPx = bh > 0 ? (float)bh : 16f;
            float a = BitConverter.ToSingle(bulletBuf, o + OFF_ANGLE);
            float spdField = BitConverter.ToSingle(bulletBuf, o + OFF_SPEED);
            int t0 = BitConverter.ToInt32(bulletBuf, o + OFF_CS0 + CS_TIMER_CUR);
            int t1 = BitConverter.ToInt32(bulletBuf, o + OFF_CS1 + CS_TIMER_CUR);
            int d1 = BitConverter.ToInt32(bulletBuf, o + OFF_CS1 + CS_DURATION);
            float ax = BitConverter.ToSingle(bulletBuf, o + OFF_CS1 + CS_VEC3);
            float ay = BitConverter.ToSingle(bulletBuf, o + OFF_CS1 + CS_VEC3 + 4);
            int t2 = BitConverter.ToInt32(bulletBuf, o + OFF_CS2 + CS_TIMER_CUR);
            int d2 = BitConverter.ToInt32(bulletBuf, o + OFF_CS2 + CS_DURATION);
            float dA = BitConverter.ToSingle(bulletBuf, o + OFF_CS2 + CS_ANGLE);
            float dS = BitConverter.ToSingle(bulletBuf, o + OFF_CS2 + CS_SPEED);
            int t3 = BitConverter.ToInt32(bulletBuf, o + OFF_CS3 + CS_TIMER_CUR);
            int d3 = BitConverter.ToInt32(bulletBuf, o + OFF_CS3 + CS_DURATION);
            float a3 = BitConverter.ToSingle(bulletBuf, o + OFF_CS3 + CS_ANGLE);
            float s3 = BitConverter.ToSingle(bulletBuf, o + OFF_CS3 + CS_SPEED);
            int maxT3 = BitConverter.ToInt32(bulletBuf, o + OFF_CS3 + CS_DURATION + 4);
            int m3 = BitConverter.ToInt32(bulletBuf, o + OFF_CS3 + CS_DURATION + 8);
            float s4 = BitConverter.ToSingle(bulletBuf, o + OFF_CS4 + CS_SPEED);
            int bCnt4 = BitConverter.ToInt32(bulletBuf, o + OFF_CS4 + CS_DURATION);
            int bMax4 = BitConverter.ToInt32(bulletBuf, o + OFF_CS4 + CS_DURATION + 4);

            for (int ci = 0; ci < 5; ci++)
            {
                int co = o + OFF_CMDS + ci * CMD_STRIDE;
                c2CmdSpd[ci] = BitConverter.ToSingle(bulletBuf, co + 0);
                c2CmdAng[ci] = BitConverter.ToSingle(bulletBuf, co + 4);
                c2CmdDur[ci] = BitConverter.ToInt32(bulletBuf, co + 8);
                c2CmdLoop[ci] = BitConverter.ToInt32(bulletBuf, co + 12);
                c2CmdType[ci] = BitConverter.ToUInt32(bulletBuf, co + 16);
                c2CmdFlag[ci] = BitConverter.ToInt32(bulletBuf, co + 20);
            }

            int baseI = cid * (C2K + 1);
            float tvx, tvy;
            int len = C2SimPath(
                bb.x, bb.y, bb.vx, bb.vy, a, spdField,
                ex, moreFlags, curCmd, sprPx, mult,
                lastPx, lastPy,
                t0,
                t1, d1, ax, ay,
                t2, d2, dA, dS,
                t3, d3, a3, s3, maxT3, m3,
                s4, bCnt4, bMax4,
                c2CmdSpd, c2CmdAng, c2CmdDur, c2CmdLoop, c2CmdType, c2CmdFlag,
                c2px, c2py, baseI, simK,
                out tvx, out tvy);

            c2fs[cid] = curFrame;
            c2stamp[cid] = c2cur;
            c2len[cid] = len;
            c2tvx[cid] = tvx; c2tvy[cid] = tvy;
            if (sl >= 0 && sl < c2prevCid.Length) c2prevCid[sl] = cid;
            bullets[i].cid = cid;
            cid++; nbul++;
        }
        if (nbul > c2nBulMax) c2nBulMax = nbul;
    }

    static void C2Stat()
    {
        double mean = c2chk > 0 ? c2sum / c2chk : 0.0;
        double lmean = c2chk > 0 ? c2lsum / c2chk : 0.0;
        string s = "C2STAT builds=" + c2nBuild + " bulMax=" + c2nBulMax + " checked=" + c2chk
            + " meanErr=" + mean.ToString("F3") + " maxErr=" + c2max.ToString("F3")
            + " linMeanErr=" + lmean.ToString("F3") + " linMaxErr=" + c2lmax.ToString("F3")
            + " over2px=" + c2bad + " tailSkip=" + c2tail
            + " mult=" + (c2nBuild > 0 ? (c2multSum / c2nBuild).ToString("F5") : "1");
        if (log != null) log.WriteLine(s);
        Console.WriteLine(s);
    }
}

using System;
using System.Diagnostics;

// ---------------------------------------------------------------------------------------
// ReachGrid.cs: Zero-parameter Online H=60 64-bit Forward Viability Basin Engine.
//
// Builds 30 two-frame swept free-space bitboards on a 48x56 (8 px/cell) fine grid covering
// k = H+1 .. H+60 (e.g., k = 27..86 directly beyond PlannerV3's H=26 exact horizon) using
// pure live physics predictions (linear/sp bullets, C2Pos curved bullets, EnmSimPath +
// lethal afterimage trails, and 2nd-order vOmega rotated laser boxes).
//
// For each surviving beam endpoint (ex, ey) at k = H, runs an exact 30-step 64-bit forward
// octagon dilation (conservative 2/3 9-pt + 1/3 5-pt, scaled to live player speed & slow-mo)
// to measure:
//   - basin30   : sqrt(PopCount(Reach(H -> H+30)) / 600)  in [0, 1]
//   - basin60   : sqrt(PopCount(Reach(H -> H+60)) / 1100) in [0, 1]
//   - dead60    : true iff reachable set vanishes before H+60 (with exact deathStep 1..30)
//
// Zero trained parameters, zero stage/spellcard IDs, zero heap allocations per frame.
// ---------------------------------------------------------------------------------------
partial class Bot
{
    const int RG_W = 48;
    const int RG_H = 56;
    const int RG_AREA = RG_W * RG_H;        // 2688
    const float RG_CELL = 8f;
    const float RG_INV = 0.125f;
    const int RG_STEPS = 30;                // 30 x 2-frame steps = 60 frames beyond H
    static readonly ulong RG_PLAY_COL_MASK = ((1UL << 46) - 1UL) << 1; // cols 1..46 (x in [8, 376))

    // CLI configuration
    static bool rgEnabled = false;          // --reachgrid
    static int rgStride = 2;                // --rgstride <N>
    static float rgW = 1.0f;                // --rgw <scale>
    static float rgPad = 3.2f;              // --rgpad <px>
    static float rgWallScale = -1f;         // --rgwall <scale> (<0 = inherit valNetWallScale or 0.50)
    static float rgAltScale = -1f;          // --rgalt <scale>  (<0 = inherit valNetAltScale or 0.60)

    // Runtime state & zero-alloc buffers
    static bool rgValid = false;
    static int rgLastStage = -1;
    static int rgLastFs = -999;
    static int rgBuiltH = 26;

    // Bitboards: ti = 1..RG_STEPS stored at rgFree[ti * RG_H + row]
    static ulong[] rgFree = new ulong[(RG_STEPS + 1) * RG_H];
    static ulong[] rgCur = new ulong[RG_H];
    static ulong[] rgNxt = new ulong[RG_H];

    // Enemy & laser scratch buffers
    static float[] rgEnX = new float[128];
    static float[] rgEnY = new float[128];
    static LexLzRaw[] rgLzWork = new LexLzRaw[MAX_LASERS];
    static LexLzBox[] rgLzBoxes = new LexLzBox[MAX_LASERS * 4];

    // Per-frame direct-mapped fine-cell query cache (avoids redoing identical endpoints)
    static int rgCacheStamp = 0;
    static float rgCacheSpd = -1f;
    static int[] rgQStamp = new int[RG_AREA];
    static float[] rgQB30 = new float[RG_AREA];
    static float[] rgQB60 = new float[RG_AREA];
    static byte[] rgQDeadStep = new byte[RG_AREA]; // 0 = alive at step 30; 1..30 = step of death

    // Telemetry
    static long rgBuilds = 0;
    static long rgBuildTicks = 0;
    static long rgQueries = 0;
    static long rgCacheHits = 0;
    static long rgDeadQueries = 0;
    static long rgQueryTicks = 0;

    static void ReachGridReset()
    {
        rgValid = false;
        rgLastStage = -1;
        rgLastFs = -999;
        rgCacheSpd = -1f;
        if (++rgCacheStamp >= 2000000000)
        {
            Array.Clear(rgQStamp, 0, rgQStamp.Length);
            rgCacheStamp = 1;
        }
    }

    static bool ReachGridActive()
    {
        return rgEnabled && rgValid && rgW > 0f;
    }

    static float LongWallScale()
    {
        bool vn = ValNetActive();
        bool rg = ReachGridActive();
        if (!vn && !rg) return 1.0f;
        if (rg && rgWallScale >= 0f) return rgWallScale;
        if (vn) return valNetWallScale;
        return 0.50f;
    }

    static float LongBossAltScale()
    {
        if (!noFire) return 1.0f;
        bool vn = ValNetActive();
        bool rg = ReachGridActive();
        if (!vn && !rg) return 1.0f;
        if (rg && rgAltScale >= 0f) return rgAltScale;
        if (vn) return valNetAltScale;
        return 0.60f;
    }

    static int RgPopCount64(ulong x)
    {
        x = x - ((x >> 1) & 0x5555555555555555UL);
        x = (x & 0x3333333333333333UL) + ((x >> 2) & 0x3333333333333333UL);
        return (int)((((x + (x >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
    }

    // Blocks all fine cells whose centers (cx*8+4, cy*8+4) lie within [bx-hx, bx+hx] x [by-hy, by+hy].
    static void RgBlockRect(int tOff, float bx, float by, float hx, float hy)
    {
        if (float.IsNaN(bx) || float.IsInfinity(bx) || float.IsNaN(by) || float.IsInfinity(by)
            || float.IsNaN(hx) || float.IsInfinity(hx) || float.IsNaN(hy) || float.IsInfinity(hy)
            || hx < 0f || hy < 0f)
            return;
        if (!(bx + hx >= 12f && bx - hx <= 372f && by + hy >= 20f && by - hy <= 428f)) return;

        float loX = (bx - hx - 4f) * RG_INV;
        int x0;
        if (loX <= 1f) x0 = 1;
        else if (loX > 46f) return;
        else { int ix = (int)loX; x0 = (loX > ix) ? (ix + 1) : ix; }
        int x1 = (int)((bx + hx - 4f) * RG_INV);
        if (x1 > 46) x1 = 46;
        if (x0 < 1) x0 = 1;
        if (x0 > x1) return;

        float loY = (by - hy - 4f) * RG_INV;
        int y0;
        if (loY <= 2f) y0 = 2;
        else if (loY > 53f) return;
        else { int iy = (int)loY; y0 = (loY > iy) ? (iy + 1) : iy; }
        int y1 = (int)((by + hy - 4f) * RG_INV);
        if (y1 > 53) y1 = 53;
        if (y0 < 2) y0 = 2;
        if (y0 > y1) return;

        int wBits = x1 - x0 + 1;
        ulong keepMask = ~(((1UL << wBits) - 1UL) << x0);
        for (int cy = y0; cy <= y1; cy++)
            rgFree[tOff + cy] &= keepMask;
    }

    static void RgBlockLaserBox(int tOff, ref LexLzBox b, float padExtra)
    {
        float hx = b.sizeX * 0.5f + pHalf + padExtra + b.rotPad;
        float hy = b.sizeY * 0.5f + pHalf + padExtra + b.rotPad;
        if (hx <= 0f || hy <= 0f) return;
        float bcx = b.posx + b.cos * b.clx;
        float bcy = b.posy + b.sin * b.clx;
        float ac = b.cos < 0f ? -b.cos : b.cos;
        float as_ = b.sin < 0f ? -b.sin : b.sin;
        float extX = ac * hx + as_ * hy;
        float extY = as_ * hx + ac * hy;
        if (bcx + extX < 12f || bcx - extX > 372f || bcy + extY < 20f || bcy - extY > 428f) return;

        int x0 = (int)Math.Floor((bcx - extX) * RG_INV);
        int x1 = (int)Math.Ceiling((bcx + extX) * RG_INV);
        int y0 = (int)Math.Floor((bcy - extY) * RG_INV);
        int y1 = (int)Math.Ceiling((bcy + extY) * RG_INV);
        if (x0 < 1) x0 = 1; if (x1 > 46) x1 = 46;
        if (y0 < 2) y0 = 2; if (y1 > 53) y1 = 53;
        if (x0 > x1 || y0 > y1) return;

        for (int cy = y0; cy <= y1; cy++)
        {
            ulong row = rgFree[tOff + cy];
            if (row == 0UL) continue;
            float py = cy * RG_CELL + 4f;
            float dy = py - b.posy;
            for (int cx = x0; cx <= x1; cx++)
            {
                ulong bit = 1UL << cx;
                if ((row & bit) == 0UL) continue;
                float px = cx * RG_CELL + 4f;
                float dx = px - b.posx;
                float u = b.cos * dx + b.sin * dy - b.clx;
                if (u < 0f) u = -u;
                float v = b.cos * dy - b.sin * dx;
                if (v < 0f) v = -v;
                if (u <= hx && v <= hy) row &= ~bit;
            }
            rgFree[tOff + cy] = row;
        }
    }

    // Recomputes the 30 two-frame swept free bitboards (k = H+1 .. H+60) every rgStride frames.
    static void ReachGridUpdateLive(int gameStage, int gameFs, int nb, int nEn)
    {
        if (!rgEnabled) { rgValid = false; return; }
        int H = pv3H < 6 ? 6 : (pv3H > PV3_MAXH ? PV3_MAXH : pv3H);
        int stride = rgStride < 1 ? 1 : rgStride;
        bool needRun = !rgValid
            || (gameStage != rgLastStage)
            || (gameFs < rgLastFs)
            || (gameFs - rgLastFs >= stride)
            || (H != rgBuiltH);
        if (!needRun) return;

        long t0 = Stopwatch.GetTimestamp();
        ReachGridBuild(H, nb, nEn);
        rgBuildTicks += Stopwatch.GetTimestamp() - t0;
        rgBuilds++;
        rgLastStage = gameStage;
        rgLastFs = gameFs;
        rgBuiltH = H;
        rgValid = true;
    }

    // Pure builder exposed for both online ReachGridUpdateLive and offline PhysicsTest unit tests.
    static void ReachGridBuild(int H, int nb, int nEn)
    {
        if (H < 6) H = 6;
        else if (H > PV3_MAXH) H = PV3_MAXH;
        rgBuiltH = H;
        int kStart = H + 1;
        int kEnd = H + RG_STEPS * 2;
        float pad = (float.IsNaN(rgPad) || float.IsInfinity(rgPad)) ? 3.2f : (rgPad < 0f ? 0f : (rgPad > 12f ? 12f : rgPad));

        // Invalidate per-frame endpoint query cache
        if (++rgCacheStamp >= 2000000000)
        {
            Array.Clear(rgQStamp, 0, rgQStamp.Length);
            rgCacheStamp = 1;
        }

        // 1. Initialize free bitboards to playable rectangle [1..46] x [2..53]
        for (int ti = 1; ti <= RG_STEPS; ti++)
        {
            int tOff = ti * RG_H;
            rgFree[tOff + 0] = 0UL;
            rgFree[tOff + 1] = 0UL;
            for (int r = 2; r <= 53; r++) rgFree[tOff + r] = RG_PLAY_COL_MASK;
            rgFree[tOff + 54] = 0UL;
            rgFree[tOff + 55] = 0UL;
        }

        // 2. Rasterize bullets (swept sub-frames k-1 and k per 2-frame step -> zero tunneling)
        int nBul = nb < MAX_BULLETS ? nb : MAX_BULLETS;
        for (int i = 0; i < nBul; i++)
        {
            Blt b = bullets[i];
            bool hasC2 = C2Has(b.cid);
            if (!lexCurve && (b.ex & 0x30) != 0 && !hasC2) continue;

            float hx = b.hw + pHalf + pad;
            float hy = b.hh + pHalf + pad;

            if (hasC2)
            {
                int sp = b.sp;
                for (int ti = 1; ti <= RG_STEPS; ti++)
                {
                    int kCur = H + ti * 2;
                    int kPrev = kCur - 1;
                    int tOff = ti * RG_H;
                    if (kPrev >= sp)
                    {
                        float x0, y0;
                        C2Pos(b.cid, kPrev, out x0, out y0);
                        RgBlockRect(tOff, x0, y0, hx, hy);
                    }
                    if (kCur >= sp)
                    {
                        float x1, y1;
                        C2Pos(b.cid, kCur, out x1, out y1);
                        RgBlockRect(tOff, x1, y1, hx, hy);
                    }
                }
            }
            else if (b.sp == 0)
            {
                // Fast linear bullet path: bounding-box pre-cull over [kStart..kEnd]
                float vx = b.vx, vy = b.vy;
                float sx = b.x + vx * kStart;
                float sy = b.y + vy * kStart;
                float ex = b.x + vx * kEnd;
                float ey = b.y + vy * kEnd;
                float minBx = sx < ex ? sx : ex;
                float maxBx = sx > ex ? sx : ex;
                float minBy = sy < ey ? sy : ey;
                float maxBy = sy > ey ? sy : ey;
                if (maxBx + hx < 12f || minBx - hx > 372f || maxBy + hy < 20f || minBy - hy > 428f)
                    continue;

                float bx = sx, by = sy;
                float vx2 = vx * 2f, vy2 = vy * 2f;
                for (int ti = 1; ti <= RG_STEPS; ti++)
                {
                    int tOff = ti * RG_H;
                    RgBlockRect(tOff, bx, by, hx, hy);
                    RgBlockRect(tOff, bx + vx, by + vy, hx, hy);
                    bx += vx2;
                    by += vy2;
                }
            }
            else
            {
                // Spawning bullet (sp > 0): linear with vmul phase then full speed
                int sp = b.sp;
                float sx, sy, ex, ey;
                ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, sp, kStart, out sx, out sy);
                ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, sp, kEnd, out ex, out ey);
                float minBx = sx < ex ? sx : ex;
                float maxBx = sx > ex ? sx : ex;
                float minBy = sy < ey ? sy : ey;
                float maxBy = sy > ey ? sy : ey;
                if (maxBx + hx < 12f || minBx - hx > 372f || maxBy + hy < 20f || minBy - hy > 428f)
                    continue;

                for (int ti = 1; ti <= RG_STEPS; ti++)
                {
                    int kCur = H + ti * 2;
                    int kPrev = kCur - 1;
                    int tOff = ti * RG_H;
                    if (kPrev >= sp)
                    {
                        float x0, y0;
                        ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, sp, kPrev, out x0, out y0);
                        RgBlockRect(tOff, x0, y0, hx, hy);
                    }
                    if (kCur >= sp)
                    {
                        float x1, y1;
                        ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, sp, kCur, out x1, out y1);
                        RgBlockRect(tOff, x1, y1, hx, hy);
                    }
                }
            }
        }

        // 3. Rasterize hard enemies & active lethal afterimage trails
        int eCap = nEn < enemies.Length ? nEn : enemies.Length;
        for (int i = 0; i < eCap; i++)
        {
            Enm e = enemies[i];
            bool hasEx = enHasEx[i];
            if (hasEx)
            {
                EnmSimPath(ref e, ref enKin[i], kEnd, rgEnX, rgEnY);
            }
            else
            {
                for (int k = 0; k <= kEnd; k++)
                {
                    rgEnX[k] = e.x + e.vx * k;
                    rgEnY[k] = e.y + e.vy * k;
                }
            }
            float hx = e.hw + pHalf + pad;
            float hy = e.hh + pHalf + pad;
            for (int ti = 1; ti <= RG_STEPS; ti++)
            {
                int kCur = H + ti * 2;
                int tOff = ti * RG_H;
                RgBlockRect(tOff, rgEnX[kCur - 1], rgEnY[kCur - 1], hx, hy);
                RgBlockRect(tOff, rgEnX[kCur], rgEnY[kCur], hx, hy);
            }

            // Lethal afterimage trails (EnemyManager.cpp:756-771: exact stride j += 6, swept kCur-1 & kCur)
            if (hasEx && enKin[i].trailFlags != 0 && enKin[i].trailInterval > 1 && enKin[i].histSlot >= 0)
            {
                EnmKin kin = enKin[i];
                int hBase = kin.histSlot * MAX_TRAIL_HIST;
                int tInt = kin.trailInterval;
                if (tInt > MAX_TRAIL_HIST) tInt = MAX_TRAIL_HIST;
                bool shrink = (kin.trailFlags & 2) != 0;
                for (int j = 1; j < tInt; j += 6)
                {
                    float sc = shrink ? (1f - (float)j / (float)kin.trailInterval) : 1f;
                    if (sc <= 0.01f) continue;
                    float thw = (kin.rawHx * sc) / ENEMY_BOX_DIV + 1f + pHalf + pad;
                    float thh = (kin.rawHy * sc) / ENEMY_BOX_DIV + 1f + pHalf + pad;
                    for (int ti = 1; ti <= RG_STEPS; ti++)
                    {
                        int kCur = H + ti * 2;
                        int tOff = ti * RG_H;
                        for (int sub = 0; sub < 2; sub++)
                        {
                            int kSub = kCur - 1 + sub;
                            float tx, ty;
                            if (kSub <= j)
                            {
                                int hIdx = j - kSub;
                                if (hIdx < 0 || hIdx >= MAX_TRAIL_HIST) continue;
                                tx = enHistX[hBase + hIdx];
                                ty = enHistY[hBase + hIdx];
                                if (tx < -900f) continue;
                            }
                            else
                            {
                                tx = rgEnX[kSub - j];
                                ty = rgEnY[kSub - j];
                            }
                            RgBlockRect(tOff, tx, ty, thw, thh);
                        }
                    }
                }
            }
        }

        // 4. Rasterize rotated active laser boxes over k = H+1 .. H+60 (non-destructive)
        if (lexLaser2 && nLzRaw > 0)
        {
            int nL = nLzRaw < rgLzWork.Length ? nLzRaw : rgLzWork.Length;
            for (int i = 0; i < nL; i++) rgLzWork[i] = lzRaw[i];
            int dummy = 0;
            // Fast-forward k = 1..H without emitting boxes
            for (int k = 1; k <= H; k++)
                for (int i = 0; i < nL; i++)
                    LexLaserStepInto(ref rgLzWork[i], k, null, ref dummy);

            for (int ti = 1; ti <= RG_STEPS; ti++)
            {
                int kCur = H + ti * 2;
                int tOff = ti * RG_H;
                for (int sub = 0; sub < 2; sub++)
                {
                    int kSub = kCur - 1 + sub;
                    int bCnt = 0;
                    for (int i = 0; i < nL; i++)
                        LexLaserStepInto(ref rgLzWork[i], kSub, rgLzBoxes, ref bCnt);
                    for (int bi = 0; bi < bCnt; bi++)
                        RgBlockLaserBox(tOff, ref rgLzBoxes[bi], pad);
                }
            }
        }
        else if (nLaserCells > 0)
        {
            // Fallback for --laserlegacy or lasers rejected by ReadLaserRaw2: block static cells across window
            int nLc = nLaserCells < laserCells.Length ? nLaserCells : laserCells.Length;
            for (int i = 0; i < nLc; i++)
            {
                float lx = laserCells[i].x, ly = laserCells[i].y;
                float lhx = laserCells[i].hw + pHalf + pad;
                float lhy = laserCells[i].hh + pHalf + pad;
                for (int ti = 1; ti <= RG_STEPS; ti++)
                    RgBlockRect(ti * RG_H, lx, ly, lhx, lhy);
            }
        }

        rgValid = true;
    }

    // Exact 30-step forward bitwise octagon dilation from (ex, ey) at k = H through k = H+60.
    static void ReachGridQuery(float ex, float ey, float dspd,
                               out float basin30, out float basin60,
                               out bool dead60, out int deathStep)
    {
        if (!rgValid || float.IsNaN(ex) || float.IsInfinity(ex) || float.IsNaN(ey) || float.IsInfinity(ey))
        {
            basin30 = 0.5f; basin60 = 0.5f; dead60 = false; deathStep = RG_STEPS;
            return;
        }
        if (float.IsNaN(dspd) || float.IsInfinity(dspd) || dspd <= 0.1f || dspd > 32f) dspd = 4.0f;

        int fx0 = (int)(ex * RG_INV);
        if (fx0 < 1) fx0 = 1; else if (fx0 > 46) fx0 = 46;
        int fy0 = (int)(ey * RG_INV);
        if (fy0 < 2) fy0 = 2; else if (fy0 > 53) fy0 = 53;

        float effSpd = dspd * pv3MoveMult;
        if (effSpd < 0.25f) effSpd = 0.25f;
        if (Math.Abs(effSpd - rgCacheSpd) > 1e-4f)
        {
            rgCacheSpd = effSpd;
            if (++rgCacheStamp >= 2000000000)
            {
                Array.Clear(rgQStamp, 0, rgQStamp.Length);
                rgCacheStamp = 1;
            }
        }

        int cellIdx = fy0 * RG_W + fx0;
        rgQueries++;
        if (rgQStamp[cellIdx] == rgCacheStamp)
        {
            rgCacheHits++;
            basin30 = rgQB30[cellIdx];
            basin60 = rgQB60[cellIdx];
            byte ds = rgQDeadStep[cellIdx];
            dead60 = (ds != 0);
            deathStep = dead60 ? (int)ds : RG_STEPS;
            if (dead60) rgDeadQueries++;
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        Array.Clear(rgCur, 0, RG_H);
        Array.Clear(rgNxt, 0, RG_H);
        rgCur[fy0] = 1UL << fx0;
        int rMin = fy0, rMax = fy0;

        float stepInc = effSpd * 2.0f * RG_INV; // 1.0 cell per 2-frame tick at normal speed 4.0 px/f
        float stepBudget = 0f;
        int dilCount = 0;

        basin30 = 0f;
        basin60 = 0f;
        dead60 = false;
        deathStep = RG_STEPS;

        for (int ti = 1; ti <= RG_STEPS; ti++)
        {
            int tOff = ti * RG_H;
            stepBudget += stepInc;
            bool didDilate = false;

            while (stepBudget >= 0.999f)
            {
                stepBudget -= 1.0f;
                didDilate = true;
                bool diagStep = (dilCount % 3) != 0; // 2x 9-pt + 1x 5-pt -> 0.667 <= 0.7071 conservative octagon
                dilCount++;

                int nMin = rMin > 2 ? (rMin - 1) : 2;
                int nMax = rMax < 53 ? (rMax + 1) : 53;
                for (int r = nMin; r <= nMax; r++)
                {
                    ulong mid = rgCur[r];
                    ulong up = rgCur[r - 1];
                    ulong dn = rgCur[r + 1];
                    ulong dil = diagStep
                        ? ((mid | (mid << 1) | (mid >> 1)) | (up | (up << 1) | (up >> 1)) | (dn | (dn << 1) | (dn >> 1)))
                        : (mid | (mid << 1) | (mid >> 1) | up | dn);
                    rgNxt[r] = dil & rgFree[tOff + r];
                }
                ulong[] tmp = rgCur; rgCur = rgNxt; rgNxt = tmp;
                rMin = nMin; rMax = nMax;
            }

            ulong anyBits = 0UL;
            if (!didDilate)
            {
                for (int r = rMin; r <= rMax; r++)
                {
                    ulong v = rgCur[r] & rgFree[tOff + r];
                    rgCur[r] = v;
                    anyBits |= v;
                }
            }
            else
            {
                for (int r = rMin; r <= rMax; r++) anyBits |= rgCur[r];
            }

            if (anyBits == 0UL)
            {
                dead60 = true;
                deathStep = ti;
                if (ti <= 15) basin30 = 0f;
                basin60 = 0f;
                break;
            }

            if (ti == 15)
            {
                int pop30 = 0;
                for (int r = rMin; r <= rMax; r++)
                {
                    ulong v = rgCur[r];
                    if (v != 0UL) pop30 += RgPopCount64(v);
                }
                float f30 = (float)Math.Sqrt(pop30 / 600.0);
                basin30 = f30 > 1f ? 1f : f30;
            }
            else if (ti == RG_STEPS)
            {
                int pop60 = 0;
                for (int r = rMin; r <= rMax; r++)
                {
                    ulong v = rgCur[r];
                    if (v != 0UL) pop60 += RgPopCount64(v);
                }
                float f60 = (float)Math.Sqrt(pop60 / 1100.0);
                basin60 = f60 > 1f ? 1f : f60;
            }
        }

        rgQStamp[cellIdx] = rgCacheStamp;
        rgQB30[cellIdx] = basin30;
        rgQB60[cellIdx] = basin60;
        rgQDeadStep[cellIdx] = dead60 ? (byte)deathStep : (byte)0;
        if (dead60) rgDeadQueries++;
        rgQueryTicks += Stopwatch.GetTimestamp() - t0;
    }

    // Smooth, strictly monotonic terminal score adjustment for candidate endpoint (ex, ey) at k = H.
    static float ReachGridQueryTerminal(float ex, float ey, float dspd)
    {
        if (!ReachGridActive()) return 0f;
        float b30, b60; bool dead60; int deathStep;
        ReachGridQuery(ex, ey, dspd, out b30, out b60, out dead60, out deathStep);
        if (dead60)
        {
            float survFrac = (float)deathStep / (float)RG_STEPS;
            return rgW * (-195f - (1f - survFrac) * 140f);
        }
        float bMin = b30 < b60 ? b30 : b60;
        float eff = 0.55f * bMin + 0.45f * b60;
        float risk = 1f - eff;
        return rgW * (eff * 70f - (risk * 65f + risk * risk * 130f));
    }

    static bool ReachGridFastCruiseOk(float ex, float ey, float dspd)
    {
        if (!ReachGridActive()) return true;
        float b30, b60; bool dead60; int deathStep;
        ReachGridQuery(ex, ey, dspd, out b30, out b60, out dead60, out deathStep);
        return !dead60 && b30 >= 0.65f && b60 >= 0.65f;
    }

    static void ReachGridStat()
    {
        if (!rgEnabled) return;
        double buildMs = rgBuilds > 0 ? (rgBuildTicks * 1000.0 / Stopwatch.Frequency / rgBuilds) : 0.0;
        long misses = rgQueries - rgCacheHits;
        double qMs = misses > 0 ? (rgQueryTicks * 1000.0 / Stopwatch.Frequency / misses) : 0.0;
        double qPerBuildMs = rgBuilds > 0 ? (rgQueryTicks * 1000.0 / Stopwatch.Frequency / rgBuilds) : 0.0;
        double hitPct = rgQueries > 0 ? (100.0 * rgCacheHits / rgQueries) : 0.0;
        string s = string.Format(
            "REACHGRID builds={0} queries={1} cacheHit={2:F1}% deadQ={3} stride={4} w={5:F2} pad={6:F2} wall={7:F2} alt={8:F2} buildMs={9:F3} qMissMs={10:F4} qPerBuildMs={11:F3}",
            rgBuilds, rgQueries, hitPct, rgDeadQueries, rgStride, rgW, rgPad,
            rgWallScale, rgAltScale, buildMs, qMs, qPerBuildMs);
        if (log != null) log.WriteLine(s);
        Console.WriteLine(s);
    }
}

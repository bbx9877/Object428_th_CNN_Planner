using System;
using System.Diagnostics;

// ---------------------------------------------------------------------------------------
// PlannerV3: Research-Grounded Receding-Horizon Multi-Stage Beam Planner with:
//   1. Spatial-Temporal Active Hazard Culling (zero-allocation compact hazard table +
//      aimed-bullet ex&0x80 modeling + C2 exact curve + exact rotated laser boxes)
//   2. True Multi-Stage Branching Beam Search with Joint (Direction x Speed) Switching
//      (unlike PlannerV2 which locked Focus to Phase-1 and used greedy 1-path recovery)
//   3. Spatial & Root Diversity Pruning (prevents beam collapse into one local pocket)
//   4. RHEA-style Shift Buffer Warm-Start Seed (Perez-Liebana et al.) for temporal
//      continuity and zero-oscillation execution
//   5. Two-Speed Inevitable Collision State (ICS) / Viability Kernel Terminal Evaluator
//      (Fraichard & Asama 2004; Aubin 1991) with quadrant escape diversity
//   6. Convex Control-Barrier-Function (CBF) Inspired Clearance Risk + Corner-Trap
//      Repulsion (Ames et al. 2019) + Local Bullet Density Penalty (Voronoi channeling)
//   7. Strictly Lexicographic Tactical Utility Layer (Boss/Enemy DPS X-alignment,
//      optimal altitude band, Item/POC collection when safe, and Focus synergy)
//
// Zero heap allocations on the hot path: all buffers are pre-allocated statically.
// ---------------------------------------------------------------------------------------
partial class Bot
{
    const int PV3_MAXH = 48;
    const int PV3_STRIDE = 64;          // H + probe <= 63
    const int PV3_MAXBEAM = 16;
    const int PV3_MAXSEG = 20;          // max segments inside horizon
    const int PV3_MAXCAND_EXP = 16 * 18 + 8;
    const int PV3_ROWS = 16;            // 16 horizontal Y-strips of 32px each (covers y in [0, 512))
    const int PV3_MAXPACK = 65536;      // contiguous packed bullet slots across k=1..Kmax

    static bool usePlannerV3 = false;   // --plannerv3
    static int pv3H = 26;               // --pv3h: planning horizon (frames)
    static int pv3BeamW = 10;           // --pv3w: beam width per stage
    static int pv3Commit = 3;           // Stage-0 root commit frames after locked prefix
    static int pv3Seg = 4;              // Stage-1..D segment length (frames)
    static int pv3Probe = 6;            // ICS terminal viability probe frames beyond H
    static int pv3Fast = 0;             // --pv3fast 1: RHEA Shift-Buffer safe-cruise fast path

    // ---- Precomputed time-discount lookup table ----------------------------------------
    static float[] pv3Decay = Pv3BuildDecay();
    static float[] Pv3BuildDecay()
    {
        float[] a = new float[PV3_STRIDE];
        for (int k = 0; k < PV3_STRIDE; k++) a[k] = 1f / (1f + 0.14f * k);
        return a;
    }

    // ---- Compact spatially-culled hazard tables (rebuilt once per decision) ------------
    static float[] pv3Bx = new float[(MAX_BULLETS + 1) * PV3_STRIDE];
    static float[] pv3By = new float[(MAX_BULLETS + 1) * PV3_STRIDE];
    static float[] pv3Bhw = new float[MAX_BULLETS + 1];
    static float[] pv3Bhh = new float[MAX_BULLETS + 1];
    static int[] pv3Bsp = new int[MAX_BULLETS + 1];
    static byte[] pv3Baim = new byte[MAX_BULLETS + 1];
    static byte[] pv3Bgrazed = new byte[MAX_BULLETS + 1];
    static int pv3Nb = 0;

    // ---- Contiguous 16-row Y-bucket spatial index per time slice k ---------------------
    // For each frame k, bullets are packed in Y-strip order (0..15) so querying rows [r0..r1]
    // is a single cache-contiguous loop with zero indirection and zero spawn-time branches.
    static int[] pv3RowOff = new int[PV3_STRIDE * PV3_ROWS];
    static int[] pv3RowEnd = new int[PV3_STRIDE * PV3_ROWS];
    static int[] pv3RowCnt = new int[PV3_ROWS];
    static float[] pv3PBx = new float[PV3_MAXPACK];
    static float[] pv3PBy = new float[PV3_MAXPACK];
    static float[] pv3PHw = new float[PV3_MAXPACK];
    static float[] pv3PHh = new float[PV3_MAXPACK];
    static byte[] pv3PAim = new byte[PV3_MAXPACK];
    static int[] pv3PBid = new int[PV3_MAXPACK];
    static byte[] pv3PGrazed = new byte[PV3_MAXPACK];
    static int pv3RowSpan = 2;          // +/- rows needed to cover 48px barrier + max bullet hh
    static bool pv3UsePack = false;

    // ---- Compact falling-item trajectories & O(1)-dedup harvest scratch ----------------
    const int PV3_MAXI = 32;
    static float[] pv3Ix = new float[PV3_MAXI];
    static float[] pv3Iy = new float[PV3_MAXI * PV3_STRIDE];
    static float[] pv3Iw = new float[PV3_MAXI];
    static int pv3Ni = 0;
    static int[] pv3GrStamp = new int[MAX_BULLETS + 1];
    static int[] pv3ItStamp = new int[PV3_MAXI];
    static int[] pv3TmpBid = new int[8];
    static int pv3StampCur = 0;
    static float pv3HarvestW = 1.0f;    // --p harvestW=... (trajectory item scoop scale)
    static float pv3GrazeW = 1.0f;      // --p grazeW=...   (safe-annulus graze scale)

    const int PV3_MAXE = 512;
    static float[] pv3Ex = new float[PV3_MAXE * PV3_STRIDE];
    static float[] pv3Ey = new float[PV3_MAXE * PV3_STRIDE];
    static float[] pv3Ehw = new float[PV3_MAXE];
    static float[] pv3Ehh = new float[PV3_MAXE];
    static byte[] pv3Eflags = new byte[PV3_MAXE]; // 0=lethal stage enemy, 1=visible pending enemy, 2=boss, 3=trail
    static bool pv3SlowMo = false;
    static float pv3MoveMult = 1.0f;
    static bool pv3IsBossFight = false;
    static float[] pv3HeadX = new float[PV3_STRIDE];
    static float[] pv3HeadY = new float[PV3_STRIDE];
    static int pv3Ne = 0;
    static int pv3Kmax = 0;
    static long pv3TrailNodeSum = 0;
    static int pv3TrailNodeMax = 0;

    // ---- Beam node pool (double-buffered, flat arrays for cache locality) --------------
    static float[] pv3CurX = new float[PV3_MAXBEAM];
    static float[] pv3CurY = new float[PV3_MAXBEAM];
    static int[] pv3CurSurv = new int[PV3_MAXBEAM];
    static float[] pv3CurRisk = new float[PV3_MAXBEAM];
    static float[] pv3CurNear = new float[PV3_MAXBEAM];
    static int[] pv3CurFirstD = new int[PV3_MAXBEAM];
    static int[] pv3CurFirstF = new int[PV3_MAXBEAM];
    static int[] pv3CurLastD = new int[PV3_MAXBEAM];
    static int[] pv3CurLastF = new int[PV3_MAXBEAM];
    static int[] pv3CurSw = new int[PV3_MAXBEAM];
    static int[] pv3CurPlanN = new int[PV3_MAXBEAM];
    static int[] pv3CurPlanD = new int[PV3_MAXBEAM * PV3_MAXSEG];
    static int[] pv3CurPlanF = new int[PV3_MAXBEAM * PV3_MAXSEG];
    static byte[] pv3CurDead = new byte[PV3_MAXBEAM];

    // Candidate expansion scratch (sorted & diversity-pruned into next beam)
    static float[] pv3CandX = new float[PV3_MAXCAND_EXP];
    static float[] pv3CandY = new float[PV3_MAXCAND_EXP];
    static int[] pv3CandSurv = new int[PV3_MAXCAND_EXP];
    static float[] pv3CandRisk = new float[PV3_MAXCAND_EXP];
    static float[] pv3CandNear = new float[PV3_MAXCAND_EXP];
    static float[] pv3CandScore = new float[PV3_MAXCAND_EXP];
    static int[] pv3CandFirstD = new int[PV3_MAXCAND_EXP];
    static int[] pv3CandFirstF = new int[PV3_MAXCAND_EXP];
    static int[] pv3CandLastD = new int[PV3_MAXCAND_EXP];
    static int[] pv3CandLastF = new int[PV3_MAXCAND_EXP];
    static int[] pv3CandSw = new int[PV3_MAXCAND_EXP];
    static int[] pv3CandParent = new int[PV3_MAXCAND_EXP];
    static byte[] pv3CandDead = new byte[PV3_MAXCAND_EXP];
    static int[] pv3Order = new int[PV3_MAXCAND_EXP];
    static int[] pv3RootCnt = new int[18];

    // Next-beam staging (copied back to Cur at end of each stage)
    static float[] pv3NxtX = new float[PV3_MAXBEAM];
    static float[] pv3NxtY = new float[PV3_MAXBEAM];
    static int[] pv3NxtSurv = new int[PV3_MAXBEAM];
    static float[] pv3NxtRisk = new float[PV3_MAXBEAM];
    static float[] pv3NxtNear = new float[PV3_MAXBEAM];
    static int[] pv3NxtFirstD = new int[PV3_MAXBEAM];
    static int[] pv3NxtFirstF = new int[PV3_MAXBEAM];
    static int[] pv3NxtLastD = new int[PV3_MAXBEAM];
    static int[] pv3NxtLastF = new int[PV3_MAXBEAM];
    static int[] pv3NxtSw = new int[PV3_MAXBEAM];
    static int[] pv3NxtPlanN = new int[PV3_MAXBEAM];
    static int[] pv3NxtPlanD = new int[PV3_MAXBEAM * PV3_MAXSEG];
    static int[] pv3NxtPlanF = new int[PV3_MAXBEAM * PV3_MAXSEG];
    static byte[] pv3NxtDead = new byte[PV3_MAXBEAM];

    // ---- RHEA Shift Buffer (exact per-frame action memory shifted left every frame) ----
    static int pv3PrevDir = -1;
    static int pv3PrevF = 0;
    static int[] pv3ShiftD = new int[PV3_MAXH + 2];
    static int[] pv3ShiftF = new int[PV3_MAXH + 2];
    static int pv3ShiftN = 0;

    // ---- Diagnostics & online handoff to bomb/SNAP layer -------------------------------
    static int pv3Calls = 0, pv3FocusChoices = 0, pv3IcsDemotions = 0, pv3ShiftWins = 0, pv3FastHits = 0, pv3RescueWins = 0;
    static long pv3Ticks = 0, pv3CulledSum = 0, pv3RawSum = 0, pv3GrazeOpps = 0, pv3ItemScoops = 0;
    static int pv3LastSurv = 999;       // best trajectory survival frames (used by bomb gate & SNAP)
    static int pv3LastViable = 9;       // viable escape directions at k=H for winner
    static float pv3LastNear = 48f;     // near-term min clearance of winner

    static void PlannerV3Reset()
    {
        pv3PrevDir = -1;
        pv3PrevF = 0;
        pv3ShiftN = 0;
        pv3LastSurv = 999;
        pv3LastViable = 9;
        pv3LastNear = 48f;
        pv3SlowMo = false;
        pv3MoveMult = 1.0f;
        ValNetReset();
        ReachGridReset();
    }

    static void PlannerV3EnsureHorizon()
    {
        if (!usePlannerV3) return;
        if (pv3H < 6) pv3H = 6;
        if (pv3H > PV3_MAXH) pv3H = PV3_MAXH;
        if (pv3BeamW < 4) pv3BeamW = 4;
        if (pv3BeamW > PV3_MAXBEAM) pv3BeamW = PV3_MAXBEAM;
        int needLaserH = pv3H + pv3Probe;
        if (needLaserH > 60) needLaserH = 60;
        if (lexiH < needLaserH) lexiH = needLaserH;
    }

    // Player.cpp:1384-1389: player velocity is multiplied by effectiveFramerateMultiplier
    // (1/3 or 1/4 during Stage 5 Youmu slow-motion). Using pv3MoveMult keeps rollout exact!
    static void Pv3Step(int d, bool foc, float px, float py, float dspd, float dsdg, out float nx, out float ny)
    {
        bool diag = DDIA[d];
        float spd = (foc ? focusSpeed : dspd) * pv3MoveMult;
        float sdg = (foc ? speedDiagonalFocus : dsdg) * pv3MoveMult;
        float pvx = diag ? DSIGNX[d] * sdg : DIRX[d] * spd;
        float pvy = diag ? DSIGNY[d] * sdg : DIRY[d] * spd;
        LexStep(pvx, pvy, spd, px, py, out nx, out ny);
    }

    // Spatial-temporal hazard preparation: culls bullets/enemies that can never enter the
    // player's reachable cone + 48px danger field within k = 1..Kmax.
    static void Pv3Prep(float px, float py, float dspd, int nb, int nEnemies, int H)
    {
        Pv3Prep(px, py, dspd, nb, nEnemies, H, 128f, 3f, false);
    }

    static void Pv3Prep(float px, float py, float dspd, int nb, int nEnemies, int H,
                        float power, float bombs, bool inBorder)
    {
        pv3Kmax = H + pv3Probe;
        if (pv3Kmax > PV3_STRIDE - 1) pv3Kmax = PV3_STRIDE - 1;
        float reach = dspd * pv3Kmax + 56f;
        float loX = px - reach, hiX = px + reach;
        float loY = py - reach, hiY = py + reach;

        int outB = 0;
        pv3RawSum += nb;
        for (int i = 0; i < nb; i++)
        {
            Blt b = bullets[i];
            if (!lexCurve && (b.ex & 0x30) != 0 && !C2Has(b.cid)) continue;

            int spn = b.sp;
            float hw = b.hw + pHalf + lexPad;
            float hh = b.hh + pHalf + lexPad;
            bool hasC2 = C2Has(b.cid);
            // BulletManager.cpp:843-873: ex&0x80 is decel-then-snap-aim (NOT continuous homing).
            // Online C2Build() models it exactly; when C2 is absent (offline .salog), keep the
            // actual velocity and apply a soft Tube-MPC uncertainty margin in Pv3Eval.
            bool isAim = !hasC2 && (b.ex & 0x80) != 0;

            float vx = b.vx, vy = b.vy, vm = b.vmul;

            // Fast linear bounding-box pre-check for non-C2 bullets before filling k=1..Kmax
            if (!hasC2)
            {
                float endX, endY;
                if (spn > 0)
                {
                    if (pv3Kmax < spn) { endX = b.x + vx * vm * pv3Kmax; endY = b.y + vy * vm * pv3Kmax; }
                    else { endX = b.x + vx * vm * spn + vx * (pv3Kmax - spn + 1); endY = b.y + vy * vm * spn + vy * (pv3Kmax - spn + 1); }
                }
                else { endX = b.x + vx * pv3Kmax; endY = b.y + vy * pv3Kmax; }
                float minBx = b.x < endX ? b.x : endX;
                float maxBx = b.x > endX ? b.x : endX;
                float minBy = b.y < endY ? b.y : endY;
                float maxBy = b.y > endY ? b.y : endY;
                if (maxBx + hw < loX || minBx - hw > hiX || maxBy + hh < loY || minBy - hh > hiY)
                    continue;
            }

            int baseO = outB * PV3_STRIDE;
            bool anyIn = !hasC2;
            for (int k = 1; k <= pv3Kmax; k++)
            {
                float bx2, by2;
                if (hasC2)
                {
                    C2Pos(b.cid, k, out bx2, out by2);
                    if (!anyIn && bx2 + hw >= loX && bx2 - hw <= hiX && by2 + hh >= loY && by2 - hh <= hiY)
                        anyIn = true;
                }
                else if (spn > 0)
                {
                    // BulletManager.cpp:1067-1074 -> 952-993: on transition frame k == spn,
                    // the bullet executes BOTH the final spawn step (v*vmul) AND the first
                    // BULLET_NORMAL step (v) on the same frame and becomes lethal.
                    if (k < spn) { bx2 = b.x + vx * vm * k; by2 = b.y + vy * vm * k; }
                    else { bx2 = b.x + vx * vm * spn + vx * (k - spn + 1); by2 = b.y + vy * vm * spn + vy * (k - spn + 1); }
                }
                else
                {
                    bx2 = b.x + vx * k;
                    by2 = b.y + vy * k;
                }
                pv3Bx[baseO + k] = bx2;
                pv3By[baseO + k] = by2;
            }
            if (!anyIn) continue;

            pv3Bsp[outB] = spn;
            pv3Bhw[outB] = hw;
            pv3Bhh[outB] = hh;
            pv3Baim[outB] = (byte)(isAim ? 1 : 0);
            // Only clean live ungrazed bullets are eligible for safe-annulus grazing credit
            pv3Bgrazed[outB] = (byte)((b.grazed != 0 || isAim || spn > 0) ? 1 : 0);
            outB++;
        }
        pv3Nb = outB;
        pv3CulledSum += outB;

        // ---- Build cache-contiguous 16-row Y-bucket spatial index per time slice k -----
        float maxHh = 0f;
        for (int i = 0; i < outB; i++) if (pv3Bhh[i] > maxHh) maxHh = pv3Bhh[i];
        pv3RowSpan = (int)((48f + maxHh) * 0.03125f) + 1;
        if (pv3RowSpan > PV3_ROWS - 1) pv3RowSpan = PV3_ROWS - 1;

        int packCursor = 0;
        pv3UsePack = true;
        for (int k = 1; k <= pv3Kmax; k++)
        {
            for (int r = 0; r < PV3_ROWS; r++) pv3RowCnt[r] = 0;
            int liveK = 0;
            for (int i = 0; i < outB; i++)
            {
                if (k < pv3Bsp[i]) continue;
                float by = pv3By[i * PV3_STRIDE + k];
                int r = (int)(by * 0.03125f);
                if (r < 0) r = 0; else if (r >= PV3_ROWS) r = PV3_ROWS - 1;
                pv3RowCnt[r]++;
                liveK++;
            }
            if (packCursor + liveK > PV3_MAXPACK) { pv3UsePack = false; break; }
            int rb = k * PV3_ROWS;
            for (int r = 0; r < PV3_ROWS; r++)
            {
                pv3RowOff[rb + r] = packCursor;
                packCursor += pv3RowCnt[r];
                pv3RowEnd[rb + r] = packCursor;
                pv3RowCnt[r] = pv3RowOff[rb + r]; // reuse as write cursor
            }
            for (int i = 0; i < outB; i++)
            {
                if (k < pv3Bsp[i]) continue;
                int o = i * PV3_STRIDE + k;
                float by = pv3By[o];
                int r = (int)(by * 0.03125f);
                if (r < 0) r = 0; else if (r >= PV3_ROWS) r = PV3_ROWS - 1;
                int dst = pv3RowCnt[r]++;
                pv3PBx[dst] = pv3Bx[o];
                pv3PBy[dst] = by;
                pv3PHw[dst] = pv3Bhw[i];
                pv3PHh[dst] = pv3Bhh[i];
                pv3PAim[dst] = pv3Baim[i];
                pv3PBid[dst] = i;
                pv3PGrazed[dst] = pv3Bgrazed[i];
            }
        }

        // ---- Build compact collectible falling-item table (for trajectory-level scooping) ----
        int outI = 0;
        if (!inBorder && pv3HarvestW > 0f && nItems > 0)
        {
            float iLoX = loX - 24f, iHiX = hiX + 24f;
            float iLoY = loY - 120f, iHiY = hiY + 24f;
            int minSlot = 0;
            float minW = 1e9f;
            for (int i = 0; i < nItems; i++)
            {
                if (!items[i].onscreen) continue;
                if (items[i].state == STATE_AUTOCOLLECT || items[i].state == STATE_AUTOCOLLECT2) continue;
                float ix = items[i].x, iy0 = items[i].y;
                if (ix < iLoX || ix > iHiX || iy0 < iLoY || iy0 > iHiY) continue;
                float w = ItemWeight(items[i].type, power, bombs);
                if (w <= 0f) continue;

                int dstSlot;
                if (outI < PV3_MAXI)
                {
                    dstSlot = outI++;
                }
                else
                {
                    if (w <= minW) continue;
                    dstSlot = minSlot;
                }
                pv3Ix[dstSlot] = ix;
                pv3Iw[dstSlot] = w;
                float cy = iy0, cvy = items[i].vy;
                if (cvy < -2.2f) cvy = -2.2f; else if (cvy > 3.0f) cvy = 3.0f;
                int baseI = dstSlot * PV3_STRIDE;
                for (int k = 1; k <= H; k++)
                {
                    cy += cvy * pv3MoveMult;
                    cvy += 0.03f * pv3MoveMult;
                    if (cvy > 3.0f) cvy = 3.0f;
                    pv3Iy[baseI + k] = cy;
                }
                if (outI == PV3_MAXI)
                {
                    minW = 1e9f; minSlot = 0;
                    for (int s = 0; s < PV3_MAXI; s++)
                        if (pv3Iw[s] < minW) { minW = pv3Iw[s]; minSlot = s; }
                }
            }
        }
        pv3Ni = outI;

        int outE = 0;
        int trailNodesThisFrame = 0;
        int eCap = nEnemies < enemies.Length ? nEnemies : enemies.Length;
        for (int i = 0; i < eCap && outE < PV3_MAXE; i++)
        {
            Enm e = enemies[i];
            float hw = e.hw + pHalf + lexPad;
            float hh = e.hh + pHalf + lexPad;
            bool hasEx = enHasEx[i];

            // Compute exact enemy head trajectory pv3HeadX/Y[0..pv3Kmax]
            if (hasEx)
            {
                EnmSimPath(ref e, ref enKin[i], pv3Kmax, pv3HeadX, pv3HeadY);
            }
            else
            {
                pv3HeadX[0] = e.x; pv3HeadY[0] = e.y;
                for (int k = 1; k <= pv3Kmax; k++)
                {
                    pv3HeadX[k] = e.x + e.vx * k;
                    pv3HeadY[k] = e.y + e.vy * k;
                }
            }

            // 1) Head hitbox (if trajectory enters reachable cone)
            bool headIn = false;
            for (int k = 1; k <= pv3Kmax; k++)
            {
                float exk = pv3HeadX[k], eyk = pv3HeadY[k];
                if (exk + hw >= loX && exk - hw <= hiX && eyk + hh >= loY && eyk - hh <= hiY)
                { headIn = true; break; }
            }
            if (headIn && outE < PV3_MAXE)
            {
                int baseO = outE * PV3_STRIDE;
                for (int k = 1; k <= pv3Kmax; k++)
                {
                    pv3Ex[baseO + k] = pv3HeadX[k];
                    pv3Ey[baseO + k] = pv3HeadY[k];
                }
                pv3Ehw[outE] = hw;
                pv3Ehh[outE] = hh;
                pv3Eflags[outE] = (i < enIsBoss.Length && enIsBoss[i]) ? (byte)2 : (byte)0;
                outE++;
            }

            // 2) EnemyManager.cpp:756-771 lethal afterimage trail nodes (j = 1, 7, 13, ... < trailInterval)
            if (hasEx && enKin[i].trailFlags != 0 && enKin[i].trailInterval > 1 && enKin[i].histSlot >= 0)
            {
                EnmKin kin = enKin[i];
                int hBase = kin.histSlot * MAX_TRAIL_HIST;
                int tInt = kin.trailInterval;
                if (tInt > MAX_TRAIL_HIST) tInt = MAX_TRAIL_HIST;
                bool shrink = (kin.trailFlags & 2) != 0;
                for (int j = 1; j < tInt && outE < PV3_MAXE; j += 6)
                {
                    float sc = shrink ? (1f - (float)j / (float)kin.trailInterval) : 1f;
                    if (sc <= 0.01f) continue;
                    float thw = (kin.rawHx * sc) / ENEMY_BOX_DIV + 1f + pHalf + lexPad;
                    float thh = (kin.rawHy * sc) / ENEMY_BOX_DIV + 1f + pHalf + lexPad;
                    int baseO = outE * PV3_STRIDE;
                    bool tIn = false;
                    for (int k = 1; k <= pv3Kmax; k++)
                    {
                        float tx, ty;
                        if (k <= j)
                        {
                            int hi = hBase + (j - k);
                            tx = enHistX[hi];
                            ty = enHistY[hi];
                            if (tx < -900f) { pv3Ex[baseO + k] = -9999f; pv3Ey[baseO + k] = -9999f; continue; }
                        }
                        else
                        {
                            tx = pv3HeadX[k - j];
                            ty = pv3HeadY[k - j];
                        }
                        pv3Ex[baseO + k] = tx;
                        pv3Ey[baseO + k] = ty;
                        if (!tIn && tx + thw >= loX && tx - thw <= hiX && ty + thh >= loY && ty - thh <= hiY)
                            tIn = true;
                    }
                    if (tIn)
                    {
                        pv3Ehw[outE] = thw;
                        pv3Ehh[outE] = thh;
                        pv3Eflags[outE] = 3;
                        outE++;
                        trailNodesThisFrame++;
                    }
                }
            }
        }
        // 3) Visible pending / non-contact enemies (e.g. Alice dolls materializing):
        //    never hard-lethal, packed for soft clearance repulsion only.
        int seCap = nSoftEnemies < softEnemies.Length ? nSoftEnemies : softEnemies.Length;
        for (int i = 0; i < seCap && outE < PV3_MAXE; i++)
        {
            Enm e = softEnemies[i];
            float hw = e.hw + pHalf + lexPad;
            float hh = e.hh + pHalf + lexPad;
            bool sIn = false;
            int baseO = outE * PV3_STRIDE;
            for (int k = 1; k <= pv3Kmax; k++)
            {
                float exk = e.x + e.vx * k;
                float eyk = e.y + e.vy * k;
                pv3Ex[baseO + k] = exk;
                pv3Ey[baseO + k] = eyk;
                if (!sIn && exk + hw + 16f >= loX && exk - hw - 16f <= hiX && eyk + hh + 16f >= loY && eyk - hh - 16f <= hiY)
                    sIn = true;
            }
            if (sIn)
            {
                pv3Ehw[outE] = hw;
                pv3Ehh[outE] = hh;
                pv3Eflags[outE] = 1;
                outE++;
            }
        }
        pv3Ne = outE;
        pv3TrailNodeSum += trailNodesThisFrame;
        if (trailNodesThisFrame > pv3TrailNodeMax) pv3TrailNodeMax = trailNodesThisFrame;
    }

    // Exact point-in-time hazard test + Chebyshev clearance (capped at 48px).
    // Uses the contiguous 16-row Y-bucket index for O(local bullets) single-loop scanning.
    static bool Pv3Eval(float sx, float sy, int k, int nLaserCells, bool lzUseBoxes, out float clr)
    {
        float mc = 48f;
        bool hit = false;
        if (pv3UsePack)
        {
            int row = (int)(sy * 0.03125f);
            int r0 = row - pv3RowSpan; if (r0 < 0) r0 = 0;
            int r1 = row + pv3RowSpan; if (r1 >= PV3_ROWS) r1 = PV3_ROWS - 1;
            int rb = k * PV3_ROWS;
            int s0 = pv3RowOff[rb + r0];
            int s1 = pv3RowEnd[rb + r1];
            for (int s = s0; s < s1; s++)
            {
                float dx = pv3PBx[s] - sx; if (dx < 0f) dx = -dx;
                float hw = pv3PHw[s];
                if (dx > hw + 48f) continue;
                float dy = pv3PBy[s] - sy; if (dy < 0f) dy = -dy;
                float hh = pv3PHh[s];
                if (dy > hh + 48f) continue;
                float gx = dx - hw;
                float gy = dy - hh;
                float c = gx > gy ? gx : gy;
                float cEff = c;
                if (pv3PAim[s] != 0 && cEff > 0f)
                {
                    float pad = k * 0.08f;
                    if (pad > 2.5f) pad = 2.5f;
                    cEff -= pad;
                    if (cEff < 0.1f) cEff = 0.1f;
                }
                if (cEff < mc) mc = cEff;
                if (c <= 0f) { hit = true; break; }
            }
        }
        else
        {
            int nb = pv3Nb;
            for (int i = 0; i < nb; i++)
            {
                if (k < pv3Bsp[i]) continue;
                int o = i * PV3_STRIDE + k;
                float dx = pv3Bx[o] - sx; if (dx < 0f) dx = -dx;
                float hw = pv3Bhw[i];
                if (dx > hw + 48f) continue;
                float dy = pv3By[o] - sy; if (dy < 0f) dy = -dy;
                float hh = pv3Bhh[i];
                if (dy > hh + 48f) continue;
                float gx = dx - hw;
                float gy = dy - hh;
                float c = gx > gy ? gx : gy;
                float cEff = c;
                if (pv3Baim[i] != 0 && cEff > 0f)
                {
                    float pad = k * 0.08f;
                    if (pad > 2.5f) pad = 2.5f;
                    cEff -= pad;
                    if (cEff < 0.1f) cEff = 0.1f;
                }
                if (cEff < mc) mc = cEff;
                if (c <= 0f) { hit = true; break; }
            }
        }
        if (!hit)
        {
            int ne = pv3Ne;
            for (int i = 0; i < ne; i++)
            {
                int o = i * PV3_STRIDE + k;
                float ex = pv3Ex[o];
                if (ex < -9000f) continue;
                float gx = Math.Abs(ex - sx) - pv3Ehw[i];
                float gy = Math.Abs(pv3Ey[o] - sy) - pv3Ehh[i];
                float c = gx > gy ? gx : gy;
                byte ef = pv3Eflags[i];
                if (ef == 1)
                {
                    // Visible pending/non-contact enemy (e.g. Alice doll forming):
                    // NEVER hard-lethal, only soft clearance repulsion with +10px buffer.
                    float cSoft = c - 10f;
                    if (cSoft < 0.25f) cSoft = 0.25f;
                    if (cSoft < mc) mc = cSoft;
                }
                else
                {
                    if (c <= 0f) { mc = 0f; hit = true; break; }
                    float cEff = c;
                    if (ef == 0 && !pv3IsBossFight && pv3Ey[o] < 320f)
                    {
                        // Stage non-boss enemy: avoid point-blank hugging fairies/kedamas
                        // that can burst instant sp=0 revenge rings on death.
                        float cBuf = c - 20f;
                        if (cBuf < 0.5f) cBuf = 0.5f;
                        cEff = cBuf;
                    }
                    if (cEff < mc) mc = cEff;
                }
            }
        }
        if (!hit && lzUseBoxes)
        {
            float lc = LexLzClear(k, sx, sy);
            if (lc < mc) mc = lc;
            if (LexLzAnyHit(k, sx, sy, lexPad)) hit = true;
        }
        else if (!hit && nLaserCells > 0)
        {
            for (int i = 0; i < nLaserCells; i++)
            {
                float gx = Math.Abs(laserCells[i].x - sx) - (laserCells[i].hw + pHalf + lexPad);
                float gy = Math.Abs(laserCells[i].y - sy) - (laserCells[i].hh + pHalf + lexPad);
                float c = gx > gy ? gx : gy;
                if (c < mc) mc = c;
                if (c <= 0f) { hit = true; break; }
            }
        }
        if (mc < 0f) mc = 0f;
        else if (mc > 48f) mc = 48f;
        clr = mc;
        return hit;
    }

    // Convex Control-Barrier-Function (CBF) inspired risk penalty per frame.
    // Gentle gradient outside 14px, steep quadratic barrier below 14px, emergency spike < 4.5px.
    // During Youmu slow-motion (effectiveMult < 0.85), widen the clearance buffer so we never
    // sit 2-4px underneath frozen bullets about to accelerate 3x-4x on RestoreGameSpeed.
    static float Pv3Barrier(float clr, int k)
    {
        float b = (48f - clr) * 0.22f;
        if (pv3SlowMo)
        {
            if (clr < 22f)
            {
                float u = 22f - clr;
                b += u * u * 0.34f;
                if (clr < 8f)
                {
                    float v = 8f - clr;
                    b += v * v * 1.80f;
                }
            }
        }
        else if (clr < 14f)
        {
            float u = 14f - clr;
            b += u * u * 0.28f;
            if (clr < 4.5f)
            {
                float v = 4.5f - clr;
                b += v * v * 2.20f;
            }
        }
        return b * pv3Decay[k < PV3_STRIDE ? k : PV3_STRIDE - 1];
    }

    // CBF-inspired smooth convex boundary & corner-trap repulsion.
    // Scaled against H-frame integrated Pv3Barrier (~50-150) so the planner actively holds
    // open-field center/mid-band rather than drifting into side/bottom walls (S6:sp99, S5:sp71, S3:sp35).
    static float Pv3WallCornerBarrier(float x, float y, float bombs)
    {
        float dl = x - minX;
        float dr = maxX - x;
        float dt = y - minY;
        float db = maxY - y;
        float dxW = dl < dr ? dl : dr;
        float dyW = dt < db ? dt : db;

        float p = 0f;
        float sideGate = pv3SlowMo ? 64f : 56f;
        if (dxW < sideGate) { float u = sideGate - dxW; p += u * 0.45f + u * u * 0.022f; }
        float botGate = pv3SlowMo ? 60f : ((bombs <= 0.5f) ? 58f : 52f);
        if (db < botGate) { float u = botGate - db; p += u * 0.55f + u * u * 0.028f; }
        float topGate = pv3SlowMo ? 64f : 56f;
        if (dt < topGate) { float u = topGate - dt; p += u * 0.42f + u * u * 0.022f; }

        // Multiplicative corner-trap barrier: getting pinned in a corner cuts escape DoF by >60%
        if (dxW < 58f && dyW < 58f)
            p += (58f - dxW) * (58f - dyW) * 0.030f;
        return p;
    }

    // Local bullet crowd density within 40px at horizon end (steers toward Voronoi corridors).
    static float Pv3LocalDensity(float x, float y, int k)
    {
        float dens = 0f;
        if (pv3UsePack)
        {
            int row = (int)(y * 0.03125f);
            int r0 = row - 2; if (r0 < 0) r0 = 0;
            int r1 = row + 2; if (r1 >= PV3_ROWS) r1 = PV3_ROWS - 1;
            int rb = k * PV3_ROWS;
            int s0 = pv3RowOff[rb + r0];
            int s1 = pv3RowEnd[rb + r1];
            for (int s = s0; s < s1; s++)
            {
                float dx = pv3PBx[s] - x; if (dx < 0f) dx = -dx;
                if (dx >= 40f) continue;
                float dy = pv3PBy[s] - y; if (dy < 0f) dy = -dy;
                if (dy >= 40f) continue;
                float d = dx > dy ? dx : dy;
                dens += 1f - d * 0.025f;
            }
            return dens;
        }
        int nb = pv3Nb;
        for (int i = 0; i < nb; i++)
        {
            if (k < pv3Bsp[i]) continue;
            int o = i * PV3_STRIDE + k;
            float dx = pv3Bx[o] - x; if (dx < 0f) dx = -dx;
            if (dx >= 40f) continue;
            float dy = pv3By[o] - y; if (dy < 0f) dy = -dy;
            if (dy >= 40f) continue;
            float d = dx > dy ? dx : dy;
            dens += 1f - d * 0.025f;
        }
        return dens;
    }

    // Two-speed Inevitable Collision State (ICS) / Viability Kernel terminal check.
    // Tests all 9 escape directions for pv3Probe frames beyond H using BOTH fast and focus
    // speeds. Returns viable direction count (0 == ICS!), quadrant spread, and margin bonus.
    static void Pv3Viability(float ex, float ey, int kBase, float dspd, float dsdg,
                             int nLaserCells, bool lzUseBoxes,
                             out int viableCnt, out float viabScore)
    {
        viableCnt = 0;
        float marginSum = 0f;
        bool hasL = false, hasR = false, hasU = false, hasD = false;

        float minCard = 3.0f * pv3MoveMult;
        float minDiag = 2.0f * pv3MoveMult;
        float minQuad = 2.0f * pv3MoveMult;
        for (int d = 0; d < 9; d++)
        {
            bool dirOk = false;
            float bestDirMin = -1f;
            float bestEndX = ex, bestEndY = ey;
            int maxSpdTry = (d == 0 || noFocus) ? 1 : 2;
            for (int si = 0; si < maxSpdTry; si++)
            {
                bool foc = (si == 1);
                float x = ex, y = ey;
                bool ok = true;
                float minc = 48f;
                for (int j = 1; j <= pv3Probe; j++)
                {
                    Pv3Step(d, foc, x, y, dspd, dsdg, out x, out y);
                    int kk = kBase + j;
                    float clr;
                    bool inv = !noInvModel && kk <= lexSafe;
                    if (Pv3Eval(x, y, kk, nLaserCells, lzUseBoxes, out clr) && !inv) { ok = false; break; }
                    if (clr < minc) minc = clr;
                }
                if (ok)
                {
                    // Reject wall-clamped degenerate directions that duplicate Stay or a cardinal tangent:
                    // at x=minX, pressing Left moves 0px and must NOT earn fake escape credit or hasL=true.
                    bool distinctMove = true;
                    if (d != 0)
                    {
                        float adx = Math.Abs(x - ex);
                        float ady = Math.Abs(y - ey);
                        if (DIRX[d] != 0f && DIRY[d] == 0f) distinctMove = (adx >= minCard);
                        else if (DIRY[d] != 0f && DIRX[d] == 0f) distinctMove = (ady >= minCard);
                        else distinctMove = (adx >= minDiag && ady >= minDiag);
                    }
                    if (distinctMove)
                    {
                        dirOk = true;
                        if (minc > bestDirMin) { bestDirMin = minc; bestEndX = x; bestEndY = y; }
                        if (minc >= 12f) break; // fast escape already wide open, skip focus re-check
                    }
                }
            }
            if (dirOk)
            {
                viableCnt++;
                marginSum += (bestDirMin < 24f ? bestDirMin : 24f);
                if (bestEndX < ex - minQuad) hasL = true;
                if (bestEndX > ex + minQuad) hasR = true;
                if (bestEndY < ey - minQuad) hasU = true;
                if (bestEndY > ey + minQuad) hasD = true;
            }
        }
        int quadSpread = (hasL ? 1 : 0) + (hasR ? 1 : 0) + (hasU ? 1 : 0) + (hasD ? 1 : 0);
        viabScore = viableCnt * 5.0f + quadSpread * 3.5f + marginSum * 0.20f;
    }

    // Roll one constant-(d, foc) sub-segment from kStart..kEnd (inclusive).
    static void Pv3RollSeg(int d, bool foc, float sx, float sy, int kStart, int kEnd,
                           float dspd, float dsdg, int nLaserCells, bool lzUseBoxes,
                           ref int surv, ref float risk, ref float nearMin,
                           out float nx, out float ny, out bool dead)
    {
        dead = false;
        float x = sx, y = sy;
        for (int k = kStart; k <= kEnd; k++)
        {
            Pv3Step(d, foc, x, y, dspd, dsdg, out x, out y);
            float clr;
            bool inv = !noInvModel && k <= lexSafe;
            bool hit = Pv3Eval(x, y, k, nLaserCells, lzUseBoxes, out clr);
            if (hit && !inv) { dead = true; break; }
            surv = k;
            if (k <= 6 && clr < nearMin) nearMin = clr;
            risk += Pv3Barrier(clr, k);
        }
        nx = x; ny = y;
    }

    // Strictly survival-subordinate trajectory harvest evaluator (general STG item scooping
    // + safe-annulus grazing). Runs ONLY on full-horizon, high-viability, high-clearance
    // terminal paths (<= W+1 calls/frame, zero inner-loop overhead).
    static void Pv3EvalPathHarvest(float preX, float preY, int pre, int H,
                                   float dspd, float dsdg,
                                   int beamIdx, int rescueFineSegs, bool isShift, int straightD, bool straightF,
                                   int surv, int viableCnt, float nearMin,
                                   bool isBoss, bool inBorder, float power, bool collect,
                                   out float harvestBonus, out int distinctGrazes, out int distinctItems)
    {
        harvestBonus = 0f;
        distinctGrazes = 0;
        distinctItems = 0;
        if (pv3SlowMo || surv < H || viableCnt < 4 || nearMin < 8.5f) return;
        if (pv3HarvestW <= 0f && pv3GrazeW <= 0f) return;
        bool doItems = (pv3HarvestW > 0f && !inBorder && pv3Ni > 0);
        // Never graze during Boss fights (Boss survival + concentrated Focus DPS are strictly
        // paramount for LNN and Spellcard Time Bonus) or during active lasers. Reserve safe-annulus
        // grazing strictly for open stage waves & Stage Supernatural Borders (+80 CherryMax/graze).
        bool noLasersNow = (nLzRaw == 0 && nLaserCells == 0);
        bool grazeSafetyOk = !isBoss && (inBorder
            ? (nearMin >= 9.5f && viableCnt >= 5)
            : (nearMin >= 11.5f && viableCnt >= 6));
        bool doGraze = (pv3GrazeW > 0f && pv3UsePack && pv3Nb > 0 && noLasersNow && grazeSafetyOk);
        if (!doItems && !doGraze) return;

        float safeFac = (nearMin - 8.5f) / 3.5f;
        if (safeFac > 1f) safeFac = 1f;

        pv3StampCur++;
        if (pv3StampCur >= 2000000000)
        {
            Array.Clear(pv3GrStamp, 0, pv3GrStamp.Length);
            Array.Clear(pv3ItStamp, 0, pv3ItStamp.Length);
            pv3StampCur = 1;
        }
        int stamp = pv3StampCur;

        float itemSafeY = (collect && goalIsPoc) ? (pocY - 12f) : (isBoss ? 275f : 195f);
        float itemPts = 0f;

        // Decode segment cursor once for beam replay
        int planBase = beamIdx >= 0 ? beamIdx * PV3_MAXSEG : 0;
        int planN = beamIdx >= 0 ? pv3CurPlanN[beamIdx] : 0;
        int segIdx = 0;
        int segRem = 0;
        int curD = straightD >= 0 ? straightD : 0;
        bool curF = straightD >= 0 && straightF;
        if (beamIdx >= 0 && planN > 0)
        {
            curD = pv3CurPlanD[planBase];
            curF = pv3CurPlanF[planBase] != 0;
            segRem = (rescueFineSegs > 0) ? 1 : pv3Commit;
        }
        int shiftAvail = pv3ShiftN - 1;

        // Sample every frame k = pre+1..H: guarantees 100% full-horizon clearance checking
        // (zero skipped frames where a bullet could slip <10.5px!) and tracks trajectory-wide
        // minimum bullet clearance so grazing can NEVER pull the player into a late tight squeeze.
        bool anyTightBullet = false;
        bool doItemsNow = doItems && (collect || (nearMin >= 11.5f && viableCnt >= 5 && nEnemies == 0));
        float itemScale = collect ? 1.0f : 0.6f;

        float rx = preX, ry = preY;
        for (int k = pre + 1; k <= H; k++)
        {
            int kd, kf;
            if (isShift)
            {
                if (pv3ShiftN <= 1) break;
                int off = k - (pre + 1);
                int si = off < shiftAvail ? (1 + off) : (pv3ShiftN - 1);
                kd = pv3ShiftD[si];
                kf = pv3ShiftF[si];
            }
            else if (beamIdx >= 0)
            {
                if (segRem <= 0 && segIdx + 1 < planN)
                {
                    segIdx++;
                    curD = pv3CurPlanD[planBase + segIdx];
                    curF = pv3CurPlanF[planBase + segIdx] != 0;
                    segRem = (rescueFineSegs > 0 && segIdx < rescueFineSegs) ? 1 : pv3Seg;
                }
                kd = curD;
                kf = curF ? 1 : 0;
                segRem--;
            }
            else
            {
                kd = curD;
                kf = curF ? 1 : 0;
            }

            Pv3Step(kd, kf != 0, rx, ry, dspd, dsdg, out rx, out ry);

            if (doItemsNow && ry >= itemSafeY)
            {
                for (int ii = 0; ii < pv3Ni; ii++)
                {
                    if (pv3ItStamp[ii] == stamp) continue;
                    float dx = pv3Ix[ii] - rx; if (dx < 0f) dx = -dx;
                    if (dx > 21f) continue;
                    float dy = pv3Iy[ii * PV3_STRIDE + k] - ry; if (dy < 0f) dy = -dy;
                    if (dy > 21f) continue;
                    pv3ItStamp[ii] = stamp;
                    distinctItems++;
                    float iw = pv3Iw[ii] * 0.45f;
                    if (iw > 14f) iw = 14f;
                    itemPts += iw;
                }
            }

            if (doGraze && !anyTightBullet)
            {
                int row = (int)(ry * 0.03125f);
                int r0 = row - pv3RowSpan; if (r0 < 0) r0 = 0;
                int r1 = row + pv3RowSpan; if (r1 >= PV3_ROWS) r1 = PV3_ROWS - 1;
                int rb = k * PV3_ROWS;
                int s0 = pv3RowOff[rb + r0];
                int s1 = pv3RowEnd[rb + r1];
                bool frameTooClose = false;
                int nTmp = 0;
                for (int s = s0; s < s1; s++)
                {
                    float dx = pv3PBx[s] - rx; if (dx < 0f) dx = -dx;
                    float hw = pv3PHw[s];
                    if (dx > hw + 27.5f) continue;
                    float dy = pv3PBy[s] - ry; if (dy < 0f) dy = -dy;
                    float hh = pv3PHh[s];
                    if (dy > hh + 27.5f) continue;
                    float gx = dx - hw;
                    float gy = dy - hh;
                    float c = gx > gy ? gx : gy;
                    if (c < 6.5f) { anyTightBullet = true; frameTooClose = true; break; }
                    if (c < 10.5f) { frameTooClose = true; break; }
                    if (c <= 27.0f && pv3PGrazed[s] == 0 && nTmp < 8)
                    {
                        pv3TmpBid[nTmp++] = pv3PBid[s];
                    }
                }
                if (!frameTooClose && nTmp > 0)
                {
                    for (int ti = 0; ti < nTmp; ti++)
                    {
                        int bid = pv3TmpBid[ti];
                        if (pv3GrStamp[bid] != stamp)
                        {
                            pv3GrStamp[bid] = stamp;
                            distinctGrazes++;
                        }
                    }
                }
            }
        }

        // Never reward grazing on a trajectory that drifts into side/bottom/top wall trap bands
        bool endInCenterBox = (rx >= minX + 76f && rx <= maxX - 76f && ry >= minY + 72f && ry <= maxY - 72f);
        if (anyTightBullet || !endInCenterBox) distinctGrazes = 0;

        if (doItemsNow && itemPts > 0f && !anyTightBullet)
        {
            float itemCap = (isBoss && power >= 64f) ? 10f : 24f;
            if (itemPts > itemCap) itemPts = itemCap;
            harvestBonus += itemPts * itemScale * pv3HarvestW * safeFac;
        }
        if (doGraze && distinctGrazes > 0)
        {
            float perGraze = inBorder ? 7.5f : (isBoss ? 1.2f : 3.2f);
            float grazeCap = inBorder ? (isBoss ? 30f : 44f) : (isBoss ? 5f : 18f);
            float grPts = distinctGrazes * perGraze;
            if (grPts > grazeCap) grPts = grazeCap;
            harvestBonus += grPts * pv3GrazeW * safeFac;
        }
    }

    // Evaluate one candidate trajectory's final score (used both for terminal beam nodes
    // and for the RHEA shift-buffer seed trajectory).
    static void Pv3FinalEval(float ex, float ey, int surv, float risk, float nearMin,
                             int firstD, bool firstF, int switches, int H,
                             float dspd, float dsdg, int nLaserCells, bool lzUseBoxes,
                             float aimTx, bool collect, float goalX, float goalY,
                             float power, float bombs, bool inBorder, bool isBoss,
                             bool isShiftSeed,
                             out int viableCnt, out float totalScore)
    {
        Pv3FinalEval(ex, ey, surv, risk, nearMin, firstD, firstF, switches, H,
                     dspd, dsdg, nLaserCells, lzUseBoxes, aimTx, collect, goalX, goalY,
                     power, bombs, inBorder, isBoss, isShiftSeed, 0f, 0,
                     out viableCnt, out totalScore);
    }

    static void Pv3FinalEval(float ex, float ey, int surv, float risk, float nearMin,
                             int firstD, bool firstF, int switches, int H,
                             float dspd, float dsdg, int nLaserCells, bool lzUseBoxes,
                             float aimTx, bool collect, float goalX, float goalY,
                             float power, float bombs, bool inBorder, bool isBoss,
                             bool isShiftSeed, float harvestBonus, int distinctGrazes,
                             out int viableCnt, out float totalScore)
    {
        float viabScore = 0f;
        viableCnt = 0;
        if (surv >= H)
            Pv3Viability(ex, ey, H, dspd, dsdg, nLaserCells, lzUseBoxes, out viableCnt, out viabScore);

        float score = -risk + viabScore - switches * 1.8f;

        if (surv >= H - 2)
        {
            score -= Pv3WallCornerBarrier(ex, ey, bombs) * LongWallScale();
            if (!collect && (ValNetActive() || ReachGridActive()))
            {
                // Structural anti-spawn-zone upper-field barrier when long-horizon planners are active
                // (active even when nearMin < 5.5f under nb=700..1000 dense waves so long-horizon
                // empty-space behind downward curtains never lures the player into y=16..180 spawn bands;
                // bypassed during POC item dips where collect == true, and keeps legacy standard Lunatic bit-exact).
                if (!isBoss && ey < 285f)
                {
                    score -= (285f - ey) * 0.26f;
                    if (ey < 190f) score -= (190f - ey) * 0.45f;
                }
                else if (isBoss && ey < 245f)
                {
                    score -= (245f - ey) * 0.55f;
                }
            }
            if (ValNetActive()) score += ValNetQueryTerminal(ex, ey);
            if (surv >= H && ReachGridActive()) score += ReachGridQueryTerminal(ex, ey, dspd);
            score -= Pv3LocalDensity(ex, ey, surv) * 3.8f;
        }

        // ---- Tactical Utility Layer (strictly gated on full-horizon non-ICS safety) ----
        if (surv >= H && nearMin >= 5.5f && viableCnt >= 2)
        {
            // 1. Boss / largest-enemy X alignment (primary DPS driver; paused only during
            //    0-bullet flank POC dip so the flank climb doesn't fight boss X-alignment)
            if (aimTx > -1e8f && !(collect && goalIsPoc))
            {
                float ad = Math.Abs(ex - aimTx);
                if (ad > 96f) ad = 96f;
                float aimWeight = isBoss ? 24f : 18f;
                score += aimWeight * (1f - ad / 96f);
            }

            // 2. Optimal vertical combat band + crisp post-POC upper-field recovery
            if (!collect)
            {
                float bossAltScale = LongBossAltScale();
                if (ey > 395f) score -= (ey - 395f) * 0.25f;
                else if (isBoss && ey < 335f)
                {
                    score -= (335f - ey) * 0.45f * bossAltScale;
                    if (ey < 305f) score -= (305f - ey) * 0.60f * bossAltScale;
                }
                else if (!isBoss && ey < 285f && !ValNetActive() && !ReachGridActive())
                {
                    score -= (285f - ey) * 0.26f;
                    if (ey < 190f) score -= (190f - ey) * 0.45f;
                }
                // Between waves (no active enemy/boss aim target), gently re-center horizontally
                // toward open mid-field so sudden dense waves never catch the player near a side wall.
                if (!isBoss && aimTx <= -1e8f && !ValNetActive() && !ReachGridActive())
                {
                    score -= Math.Abs(ex - homeX) * 0.08f;
                }
            }

            // 3. Item Collection & POC Line Farming (normalized over full playfield 380px so
            //    distant POC dips always have a smooth non-zero pull gradient)
            if (collect && !inBorder)
            {
                float gdx = ex - goalX, gdy = ey - goalY;
                float gdist = (float)Math.Sqrt(gdx * gdx + gdy * gdy);
                if (gdist > 380f) gdist = 380f;
                float colW;
                if (goalIsPoc)
                {
                    colW = 34f;
                }
                else
                {
                    colW = (power < 64f) ? 24f : (power < 128f ? 18f : 14f);
                    if (goalWeight >= 40f) colW *= 1.30f;
                    if (isBoss && power >= 64f) colW *= 0.45f;
                }
                score += colW * (1f - gdist / 380f);
            }

            // 3b. Trajectory-level safe item scoop + safe-annulus graze bonus
            if (harvestBonus > 0f) score += harvestBonus;

            // 4. Intelligent Focus Synergy & Border Unfocused Graze Scaling
            // Player.cpp:1211-1223: Grazing unfocused inside Border awards +80 Cherry & CherryMax
            // vs +30 when focused (2.67x scaling); EnemyManager.cpp:789: stage enemies award Cherry
            // only while unfocused. Keep narrow-gap Focus micro-control and Boss DPS Focus intact.
            if (inBorder && distinctGrazes >= 1 && nearMin >= 11f && viableCnt >= 5 && pv3GrazeW > 0f)
            {
                if (!firstF) score += 7.5f * pv3GrazeW;
            }
            else if (firstF)
            {
                if (nearMin >= 3f && nearMin <= 18f) score += 6.5f;
                if (isBoss && aimTx > -1e8f && Math.Abs(ex - aimTx) <= 30f && nearMin >= 5f) score += 8.5f;
            }
        }

        // ---- Temporal Hysteresis & RHEA Shift Continuity ----
        if (firstD == pv3PrevDir) score += 2.2f;
        if (firstF == (pv3PrevF != 0)) score += 1.2f;
        else score -= 2.6f;
        if (isShiftSeed) score += 2.0f;

        totalScore = score;
    }

    // Main entry point (full online signature with tactical context).
    static void PlannerV3Choose(float px, float py, float dspd, float dsdg,
                                int nb, int nEnemies, int nLaserCells,
                                float aimTx, bool collect, float goalX, float goalY,
                                float power, float bombs, bool inBorder, bool isBoss,
                                out int bestDir, out bool useFocus)
    {
        long t0 = Stopwatch.GetTimestamp();
        pv3MoveMult = (curEffectiveMult >= 0.05f && curEffectiveMult <= 2.0f) ? curEffectiveMult : 1.0f;
        pv3SlowMo = (pv3MoveMult < 0.85f);
        pv3IsBossFight = isBoss;
        int H = pv3H < 6 ? 6 : (pv3H > PV3_MAXH ? PV3_MAXH : pv3H);
        int W = pv3BeamW < 4 ? 4 : (pv3BeamW > PV3_MAXBEAM ? PV3_MAXBEAM : pv3BeamW);
        int pre = lexPre < 0 ? 0 : (lexPre > H ? H : lexPre);
        int commitEnd = pre + pv3Commit;
        if (commitEnd > H) commitEnd = H;
        bool lzUseBoxes = lexLaser2 && nLzRaw > 0 && lzPrepK >= H + pv3Probe;
        if (!lzUseBoxes && lexLaser2 && nLzRaw > 0 && lzPrepK >= H) lzUseBoxes = true;

        Pv3Prep(px, py, dspd, nb, nEnemies, H, power, bombs, inBorder);

        // ---- Step 0: Advance through locked actuation-lag prefix (k = 1 .. pre) --------
        float preX = px, preY = py;
        int preSurv = 0;
        float preRisk = 0f, preNear = 48f;
        bool preDead = false;
        for (int k = 1; k <= pre; k++)
        {
            int kd = lexPreD[k - 1];
            bool kf = lexPreF[k - 1] != 0;
            if (kd < 0) { kd = pv3PrevDir >= 0 ? pv3PrevDir : 0; kf = pv3PrevF != 0; }
            Pv3Step(kd, kf, preX, preY, dspd, dsdg, out preX, out preY);
            float clr;
            bool inv = !noInvModel && k <= lexSafe;
            bool hit = Pv3Eval(preX, preY, k, nLaserCells, lzUseBoxes, out clr);
            if (hit && !inv) { preDead = true; break; }
            preSurv = k;
            if (k <= 6 && clr < preNear) preNear = clr;
            preRisk += Pv3Barrier(clr, k);
        }

        if (preDead || pre >= H)
        {
            bestDir = pv3PrevDir >= 0 ? pv3PrevDir : 0;
            useFocus = !noFocus && (pv3PrevF != 0);
            pv3LastSurv = preSurv;
            pv3LastViable = 0;
            pv3LastNear = preNear;
            pv3ShiftN = 0;
            pv3Calls++;
            pv3Ticks += Stopwatch.GetTimestamp() - t0;
            return;
        }

        // ---- Step 0.5: RHEA Shift-Buffer Safe-Cruise Fast Path (--pv3fast 1) -----------
        // Only triggers on wide-open center-field safe frames (surv==H, nearMin>=14px, viable>=7,
        // away from walls, not during slow-mo, and when no falling items or Border graze window
        // need active optimization) and forces full search every 4th frame.
        if (pv3Fast != 0 && pv3ShiftN > 1 && (pv3Calls & 3) != 0 && !collect && !pv3SlowMo && !inBorder && pv3Ni == 0)
        {
            float fx = preX, fy = preY;
            int fSurv = preSurv;
            float fNear = preNear;
            int fFirstD = pv3ShiftD[1];
            bool fFirstF = !noFocus && (pv3ShiftF[1] != 0);
            bool fDead = false;
            int fAvail = pv3ShiftN - 1;
            for (int k = pre + 1; k <= H; k++)
            {
                int off = k - (pre + 1);
                int si = off < fAvail ? (1 + off) : (pv3ShiftN - 1);
                Pv3Step(pv3ShiftD[si], !noFocus && (pv3ShiftF[si] != 0), fx, fy, dspd, dsdg, out fx, out fy);
                float clr;
                bool inv = !noInvModel && k <= lexSafe;
                if (Pv3Eval(fx, fy, k, nLaserCells, lzUseBoxes, out clr) && !inv) { fDead = true; break; }
                fSurv = k;
                if (k <= 6 && clr < fNear) fNear = clr;
            }
            if (!fDead && fSurv >= H && fNear >= 14f
                && fx >= minX + 60f && fx <= maxX - 60f && fy <= maxY - 52f && fy >= minY + 40f
                && ValNetFastCruiseOk(fx, fy) && ReachGridFastCruiseOk(fx, fy, dspd))
            {
                int fvc; float fvs;
                Pv3Viability(fx, fy, H, dspd, dsdg, nLaserCells, lzUseBoxes, out fvc, out fvs);
                if (fvc >= 7)
                {
                    bestDir = fFirstD;
                    useFocus = fFirstF;
                    if (useFocus) pv3FocusChoices++;
                    pv3PrevDir = bestDir;
                    pv3PrevF = useFocus ? 1 : 0;
                    pv3LastSurv = fSurv;
                    pv3LastViable = fvc;
                    pv3LastNear = fNear;
                    int lastIdx = pv3ShiftN - 1;
                    int tailD = pv3ShiftD[lastIdx], tailF = pv3ShiftF[lastIdx];
                    for (int i = 0; i < lastIdx; i++) { pv3ShiftD[i] = pv3ShiftD[i + 1]; pv3ShiftF[i] = pv3ShiftF[i + 1]; }
                    pv3ShiftD[lastIdx] = tailD; pv3ShiftF[lastIdx] = tailF;
                    pv3ShiftWins++;
                    pv3FastHits++;
                    pv3Calls++;
                    pv3Ticks += Stopwatch.GetTimestamp() - t0;
                    return;
                }
            }
        }

        // ---- Step 1: Root Expansion (all 18 joint actions: 9 dirs x {normal, focus}; 9 if noFocus) ---
        int nCand = 0;
        int nActRoot = noFocus ? 9 : 18;
        for (int ci = 0; ci < nActRoot; ci++)
        {
            int d0 = ci < 9 ? ci : ci - 9;
            bool f0 = ci >= 9;
            int sv = preSurv;
            float rk = preRisk, nm = preNear;
            float nx, ny; bool dead;
            Pv3RollSeg(d0, f0, preX, preY, pre + 1, commitEnd, dspd, dsdg, nLaserCells, lzUseBoxes,
                       ref sv, ref rk, ref nm, out nx, out ny, out dead);

            float hSc = -rk - Pv3WallCornerBarrier(nx, ny, bombs) * (0.45f * LongWallScale());
            if (ValNetActive()) hSc += ValNetQueryMid(nx, ny, (float)commitEnd / (float)H);
            if (aimTx > -1e8f && !dead && nm >= 6f && !(collect && goalIsPoc))
            {
                float ad = Math.Abs(nx - aimTx);
                if (ad > 96f) ad = 96f;
                hSc += 4.0f * (1f - ad / 96f);
            }
            if (collect && !inBorder && !dead && nm >= 10f)
            {
                float gdx = nx - goalX, gdy = ny - goalY;
                float gd = (float)Math.Sqrt(gdx * gdx + gdy * gdy);
                if (gd > 380f) gd = 380f;
                hSc += (goalIsPoc ? 9.0f : 5.5f) * (1f - gd / 380f);
            }
            if (d0 == pv3PrevDir) hSc += 1.0f;
            if (f0 == (pv3PrevF != 0)) hSc += 0.6f;

            pv3CandX[nCand] = nx; pv3CandY[nCand] = ny;
            pv3CandSurv[nCand] = sv; pv3CandRisk[nCand] = rk; pv3CandNear[nCand] = nm;
            pv3CandScore[nCand] = hSc;
            pv3CandFirstD[nCand] = d0; pv3CandFirstF[nCand] = f0 ? 1 : 0;
            pv3CandLastD[nCand] = d0; pv3CandLastF[nCand] = f0 ? 1 : 0;
            pv3CandSw[nCand] = 0;
            pv3CandParent[nCand] = -1;
            pv3CandDead[nCand] = (byte)(dead ? 1 : 0);
            pv3Order[nCand] = nCand;
            nCand++;
        }

        // Sort root candidates: surv desc, then heuristic score desc
        Pv3SortOrder(nCand);

        // Seed initial beam with top W diverse root actions
        int beamN = nCand < W ? nCand : W;
        // Keep track of best dead trajectory in case ALL trajectories die before H
        int bestFailSurv = -1, bestFailD = 0; bool bestFailF = false; float bestFailScore = -1e18f;
        for (int i = 0; i < nCand; i++)
        {
            int idx = pv3Order[i];
            if (pv3CandDead[idx] != 0)
            {
                if (pv3CandSurv[idx] > bestFailSurv || (pv3CandSurv[idx] == bestFailSurv && pv3CandScore[idx] > bestFailScore))
                {
                    bestFailSurv = pv3CandSurv[idx]; bestFailScore = pv3CandScore[idx];
                    bestFailD = pv3CandFirstD[idx]; bestFailF = pv3CandFirstF[idx] != 0;
                }
            }
        }

        int aliveBeam = 0;
        for (int i = 0; i < nCand && aliveBeam < beamN; i++)
        {
            int idx = pv3Order[i];
            if (pv3CandDead[idx] != 0) continue;
            pv3CurX[aliveBeam] = pv3CandX[idx];
            pv3CurY[aliveBeam] = pv3CandY[idx];
            pv3CurSurv[aliveBeam] = pv3CandSurv[idx];
            pv3CurRisk[aliveBeam] = pv3CandRisk[idx];
            pv3CurNear[aliveBeam] = pv3CandNear[idx];
            pv3CurFirstD[aliveBeam] = pv3CandFirstD[idx];
            pv3CurFirstF[aliveBeam] = pv3CandFirstF[idx];
            pv3CurLastD[aliveBeam] = pv3CandLastD[idx];
            pv3CurLastF[aliveBeam] = pv3CandLastF[idx];
            pv3CurSw[aliveBeam] = 0;
            pv3CurPlanN[aliveBeam] = 1;
            pv3CurPlanD[aliveBeam * PV3_MAXSEG] = pv3CandFirstD[idx];
            pv3CurPlanF[aliveBeam * PV3_MAXSEG] = pv3CandFirstF[idx];
            pv3CurDead[aliveBeam] = 0;
            aliveBeam++;
        }
        beamN = aliveBeam;

        // ---- Step 2: Multi-Stage Beam Expansion with Joint (Dir x Speed) Switching -----
        int segStart = commitEnd + 1;
        int segIdx = 1;
        while (segStart <= H && beamN > 0 && segIdx < PV3_MAXSEG)
        {
            int segEnd = segStart + pv3Seg - 1;
            if (segEnd > H) segEnd = H;

            nCand = 0;
            for (int bi = 0; bi < beamN; bi++)
            {
                float bx = pv3CurX[bi], by = pv3CurY[bi];
                int bSurv = pv3CurSurv[bi];
                float bRisk = pv3CurRisk[bi], bNear = pv3CurNear[bi];
                int bFirstD = pv3CurFirstD[bi], bFirstF = pv3CurFirstF[bi];
                int bLastD = pv3CurLastD[bi], bLastF = pv3CurLastF[bi];
                int bSw = pv3CurSw[bi];

                // 17 distinct kinematic moves: d=0 (stay, keep current focus) + 8 dirs x 2 speeds (9 if noFocus)
                int nActExp = noFocus ? 9 : 18;
                for (int ci = 0; ci < nActExp; ci++)
                {
                    if (ci == 9) continue; // duplicate stay (d=0 has 0 velocity regardless of focus)
                    int d = ci < 9 ? ci : ci - 9;
                    bool foc = noFocus ? false : ((d == 0) ? (bLastF != 0) : (ci >= 9));

                    int sv = bSurv;
                    float rk = bRisk, nm = bNear;
                    float nx, ny; bool dead;
                    Pv3RollSeg(d, foc, bx, by, segStart, segEnd, dspd, dsdg, nLaserCells, lzUseBoxes,
                               ref sv, ref rk, ref nm, out nx, out ny, out dead);

                    int sw = bSw + ((foc ? 1 : 0) != bLastF ? 1 : 0);
                    float hSc = -rk - Pv3WallCornerBarrier(nx, ny, bombs) * (0.55f * LongWallScale()) - sw * 1.4f;
                    if (ValNetActive()) hSc += ValNetQueryMid(nx, ny, (float)segEnd / (float)H);
                    if (!dead && nm >= 6f && aimTx > -1e8f && !(collect && goalIsPoc))
                    {
                        float ad = Math.Abs(nx - aimTx);
                        if (ad > 96f) ad = 96f;
                        hSc += 5.0f * (1f - ad / 96f);
                    }
                    if (collect && !inBorder && !dead && nm >= 10f)
                    {
                        float gdx = nx - goalX, gdy = ny - goalY;
                        float gd = (float)Math.Sqrt(gdx * gdx + gdy * gdy);
                        if (gd > 380f) gd = 380f;
                        hSc += (goalIsPoc ? 10.0f : 6.0f) * (1f - gd / 380f);
                    }
                    if (d == bLastD && (foc ? 1 : 0) == bLastF) hSc += 0.8f;

                    if (dead)
                    {
                        if (sv > bestFailSurv || (sv == bestFailSurv && hSc > bestFailScore))
                        {
                            bestFailSurv = sv; bestFailScore = hSc;
                            bestFailD = bFirstD; bestFailF = bFirstF != 0;
                        }
                        continue;
                    }

                    pv3CandX[nCand] = nx; pv3CandY[nCand] = ny;
                    pv3CandSurv[nCand] = sv; pv3CandRisk[nCand] = rk; pv3CandNear[nCand] = nm;
                    pv3CandScore[nCand] = hSc;
                    pv3CandFirstD[nCand] = bFirstD; pv3CandFirstF[nCand] = bFirstF;
                    pv3CandLastD[nCand] = d; pv3CandLastF[nCand] = foc ? 1 : 0;
                    pv3CandSw[nCand] = sw;
                    pv3CandParent[nCand] = bi;
                    pv3CandDead[nCand] = 0;
                    pv3Order[nCand] = nCand;
                    nCand++;
                }
            }

            if (nCand == 0) { beamN = 0; break; }

            Pv3SortOrder(nCand);

            // Diversity-preserving beam selection:
            //   * max 2 nodes per root (firstD, firstF) -> guarantees >= W/2 distinct root branches
            //   * spatial deduplication within 5.5px Chebyshev -> prevents beam collapse
            for (int r = 0; r < 18; r++) pv3RootCnt[r] = 0;
            int nextN = 0;
            for (int i = 0; i < nCand && nextN < W; i++)
            {
                int idx = pv3Order[i];
                int rootId = pv3CandFirstD[idx] + pv3CandFirstF[idx] * 9;
                if (pv3RootCnt[rootId] >= 2) continue;

                float cx = pv3CandX[idx], cy = pv3CandY[idx];
                bool dup = false;
                for (int j = 0; j < nextN; j++)
                {
                    if (Math.Abs(pv3NxtX[j] - cx) < 5.5f && Math.Abs(pv3NxtY[j] - cy) < 5.5f
                        && pv3NxtFirstD[j] == pv3CandFirstD[idx] && pv3NxtFirstF[j] == pv3CandFirstF[idx])
                    { dup = true; break; }
                }
                if (dup) continue;

                int par = pv3CandParent[idx];
                int pn = pv3CurPlanN[par];
                pv3NxtX[nextN] = cx; pv3NxtY[nextN] = cy;
                pv3NxtSurv[nextN] = pv3CandSurv[idx];
                pv3NxtRisk[nextN] = pv3CandRisk[idx];
                pv3NxtNear[nextN] = pv3CandNear[idx];
                pv3NxtFirstD[nextN] = pv3CandFirstD[idx];
                pv3NxtFirstF[nextN] = pv3CandFirstF[idx];
                pv3NxtLastD[nextN] = pv3CandLastD[idx];
                pv3NxtLastF[nextN] = pv3CandLastF[idx];
                pv3NxtSw[nextN] = pv3CandSw[idx];
                int pDst = nextN * PV3_MAXSEG, pSrc = par * PV3_MAXSEG;
                for (int s = 0; s < pn; s++)
                {
                    pv3NxtPlanD[pDst + s] = pv3CurPlanD[pSrc + s];
                    pv3NxtPlanF[pDst + s] = pv3CurPlanF[pSrc + s];
                }
                pv3NxtPlanD[pDst + pn] = pv3CandLastD[idx];
                pv3NxtPlanF[pDst + pn] = pv3CandLastF[idx];
                pv3NxtPlanN[nextN] = pn + 1;
                pv3NxtDead[nextN] = 0;
                pv3RootCnt[rootId]++;
                nextN++;
            }

            // Copy next beam into current beam
            for (int j = 0; j < nextN; j++)
            {
                pv3CurX[j] = pv3NxtX[j]; pv3CurY[j] = pv3NxtY[j];
                pv3CurSurv[j] = pv3NxtSurv[j]; pv3CurRisk[j] = pv3NxtRisk[j]; pv3CurNear[j] = pv3NxtNear[j];
                pv3CurFirstD[j] = pv3NxtFirstD[j]; pv3CurFirstF[j] = pv3NxtFirstF[j];
                pv3CurLastD[j] = pv3NxtLastD[j]; pv3CurLastF[j] = pv3NxtLastF[j];
                pv3CurSw[j] = pv3NxtSw[j]; pv3CurPlanN[j] = pv3NxtPlanN[j];
                pv3CurDead[j] = pv3NxtDead[j];
                int o = j * PV3_MAXSEG;
                for (int s = 0; s < pv3NxtPlanN[j]; s++)
                {
                    pv3CurPlanD[o + s] = pv3NxtPlanD[o + s];
                    pv3CurPlanF[o + s] = pv3NxtPlanF[o + s];
                }
            }
            beamN = nextN;
            segStart = segEnd + 1;
            segIdx++;
        }

        // ---- Step 3: Evaluate Final Beam Nodes + RHEA Shifted Previous Plan ------------
        int winSurv = -1, winNonIcs = -1, winViab = 0, winBeamIdx = -1;
        int winGrazes = 0, winItems = 0;
        float winScore = -1e18f, winNear = 48f;
        int winD = bestFailSurv >= 0 ? bestFailD : 0;
        bool winF = bestFailSurv >= 0 ? bestFailF : false;
        bool winIsShift = false;

        if (beamN == 0)
        {
            // Every branch collided before H; pick longest-surviving failure trajectory
            winSurv = bestFailSurv >= 0 ? bestFailSurv : preSurv;
            winNonIcs = 0; winViab = 0; winNear = 0f;
        }
        else
        {
            for (int bi = 0; bi < beamN; bi++)
            {
                int vc; float sc;
                Pv3FinalEval(pv3CurX[bi], pv3CurY[bi], pv3CurSurv[bi], pv3CurRisk[bi], pv3CurNear[bi],
                             pv3CurFirstD[bi], pv3CurFirstF[bi] != 0, pv3CurSw[bi], H,
                             dspd, dsdg, nLaserCells, lzUseBoxes,
                             aimTx, collect, goalX, goalY, power, bombs, inBorder, isBoss, false, 0f, 0,
                             out vc, out sc);
                float hBon = 0f; int hGr = 0, hIt = 0;
                if (pv3CurSurv[bi] >= H && vc >= 4 && pv3CurNear[bi] >= 8.5f && !pv3SlowMo)
                {
                    Pv3EvalPathHarvest(preX, preY, pre, H, dspd, dsdg, bi, 0, false, -1, false,
                                       pv3CurSurv[bi], vc, pv3CurNear[bi], isBoss, inBorder, power, collect,
                                       out hBon, out hGr, out hIt);
                    if (hBon > 0f || (inBorder && hGr > 0))
                    {
                        sc += hBon;
                        if (!isBoss && inBorder && hGr >= 1 && pv3CurNear[bi] >= 11f && vc >= 5 && pv3GrazeW > 0f)
                        {
                            // Stage Border Unfocused Graze Cherry bonus (+80 vs +30 CherryMax/graze)
                            if (pv3CurFirstF[bi] == 0) sc += 7.5f * pv3GrazeW;
                            else if (pv3CurNear[bi] >= 3f && pv3CurNear[bi] <= 18f) sc -= 6.5f;
                        }
                    }
                }
                int nonIcs = vc > 0 ? 1 : 0;
                if (winNonIcs == 0 && nonIcs == 1) pv3IcsDemotions++;
                bool better = (pv3CurSurv[bi] > winSurv)
                    || (pv3CurSurv[bi] == winSurv && (nonIcs > winNonIcs
                        || (nonIcs == winNonIcs && sc > winScore)));
                if (better)
                {
                    winSurv = pv3CurSurv[bi]; winNonIcs = nonIcs; winViab = vc;
                    winScore = sc; winNear = pv3CurNear[bi];
                    winD = pv3CurFirstD[bi]; winF = pv3CurFirstF[bi] != 0;
                    winBeamIdx = bi; winIsShift = false;
                    winGrazes = hGr; winItems = hIt;
                }
            }
        }

        // ---- Step 3b: Straight-Line Dominance Safety Net (triggers ONLY when the beam
        // fails to find a full-horizon non-ICS path -> zero overhead on normal frames,
        // strict safety rescue on extreme narrow-slit bullet walls).
        bool winIsStraight = false;
        if (winSurv < H || winNonIcs == 0)
        {
            int nActStr = noFocus ? 9 : 18;
            for (int ci = 0; ci < nActStr; ci++)
            {
                int d0 = ci < 9 ? ci : ci - 9;
                bool f0 = ci >= 9;
                int sv = preSurv;
                float rk = preRisk, nm = preNear;
                float sx, sy; bool sDead;
                Pv3RollSeg(d0, f0, preX, preY, pre + 1, H, dspd, dsdg, nLaserCells, lzUseBoxes,
                           ref sv, ref rk, ref nm, out sx, out sy, out sDead);
                if (sv < winSurv) continue;
                int vc; float sc;
                Pv3FinalEval(sx, sy, sv, rk, nm, d0, f0, 0, H,
                             dspd, dsdg, nLaserCells, lzUseBoxes,
                             aimTx, collect, goalX, goalY, power, bombs, inBorder, isBoss, false,
                             out vc, out sc);
                int nonIcs = vc > 0 ? 1 : 0;
                bool strictlySafer = (sv > winSurv)
                    || (sv == winSurv && nonIcs > winNonIcs)
                    || (winIsStraight && sv == winSurv && nonIcs == winNonIcs && sc > winScore);
                if (strictlySafer)
                {
                    winSurv = sv; winNonIcs = nonIcs; winViab = vc;
                    winScore = sc; winNear = nm;
                    winD = d0; winF = f0;
                    winBeamIdx = -1; winIsShift = false; winIsStraight = true;
                }
            }
        }

        // ---- Step 3c: Emergency 1-Frame Micro-Dodge Rescue -----------------------------
        // Triggers ONLY when every pv3Commit=3 beam branch & straight line died before H
        // (winSurv < H -> winBeamIdx == -1). Uses 1-frame fine branching for up to 6 frames
        // to thread ultra-tight slits (S6:sp99 butterfly walls / S5:sp71 post-slowmo waves)
        // that a coarse 3-frame commit cannot bend through. Zero overhead on normal frames.
        bool winIsRescue = false;
        int rescueFineSegs = 0;
        if (winSurv < H && pre < H)
        {
            // Step 3c reuses pv3Cur* buffers; invalidate any stale beam index before overwriting.
            winBeamIdx = -1;
            int rFineEnd = pre + 6;
            if (rFineEnd > H) rFineEnd = H;
            int rSegStart = pre + 1;
            int rSegIdx = 0;
            int rBeamN = 1;
            pv3CurX[0] = preX; pv3CurY[0] = preY;
            pv3CurSurv[0] = preSurv; pv3CurRisk[0] = preRisk; pv3CurNear[0] = preNear;
            pv3CurFirstD[0] = 0; pv3CurFirstF[0] = 0;
            pv3CurLastD[0] = pv3PrevDir >= 0 ? pv3PrevDir : 0; pv3CurLastF[0] = pv3PrevF;
            pv3CurSw[0] = 0; pv3CurPlanN[0] = 0; pv3CurDead[0] = 0;

            int rFailSurv = -1, rFailD = 0; bool rFailF = false; float rFailScore = -1e18f;
            while (rSegStart <= H && rBeamN > 0 && rSegIdx < PV3_MAXSEG)
            {
                bool fine = (rSegStart <= rFineEnd);
                int rSegEnd = fine ? rSegStart : (rSegStart + pv3Seg - 1);
                if (rSegEnd > H) rSegEnd = H;
                if (fine) rescueFineSegs = rSegIdx + 1;

                int rCand = 0;
                for (int bi = 0; bi < rBeamN; bi++)
                {
                    float bx = pv3CurX[bi], by = pv3CurY[bi];
                    int bSurv = pv3CurSurv[bi];
                    float bRisk = pv3CurRisk[bi], bNear = pv3CurNear[bi];
                    int bFirstD = pv3CurFirstD[bi], bFirstF = pv3CurFirstF[bi];
                    int bLastD = pv3CurLastD[bi], bLastF = pv3CurLastF[bi];
                    int bSw = pv3CurSw[bi];

                    int nActRes = noFocus ? 9 : 18;
                    for (int ci = 0; ci < nActRes; ci++)
                    {
                        if (rSegIdx > 0 && ci == 9) continue;
                        int d = ci < 9 ? ci : ci - 9;
                        bool foc = noFocus ? false : ((rSegIdx > 0 && d == 0) ? (bLastF != 0) : (ci >= 9));
                        int fd = (rSegIdx == 0) ? d : bFirstD;
                        int ff = (rSegIdx == 0) ? (foc ? 1 : 0) : bFirstF;

                        int sv = bSurv;
                        float rk = bRisk, nm = bNear;
                        float nx, ny; bool dead;
                        Pv3RollSeg(d, foc, bx, by, rSegStart, rSegEnd, dspd, dsdg, nLaserCells, lzUseBoxes,
                                   ref sv, ref rk, ref nm, out nx, out ny, out dead);

                        int sw = bSw + (rSegIdx > 0 && (foc ? 1 : 0) != bLastF ? 1 : 0);
                        float hSc = -rk - Pv3WallCornerBarrier(nx, ny, bombs) * (0.50f * LongWallScale()) - sw * 1.0f;
                        if (ValNetActive()) hSc += ValNetQueryMid(nx, ny, (float)rSegEnd / (float)H);
                        if (dead)
                        {
                            if (sv > rFailSurv || (sv == rFailSurv && hSc > rFailScore))
                            {
                                rFailSurv = sv; rFailScore = hSc;
                                rFailD = fd; rFailF = ff != 0;
                            }
                            continue;
                        }
                        if (rCand >= PV3_MAXCAND_EXP) continue;
                        pv3CandX[rCand] = nx; pv3CandY[rCand] = ny;
                        pv3CandSurv[rCand] = sv; pv3CandRisk[rCand] = rk; pv3CandNear[rCand] = nm;
                        pv3CandScore[rCand] = hSc;
                        pv3CandFirstD[rCand] = fd; pv3CandFirstF[rCand] = ff;
                        pv3CandLastD[rCand] = d; pv3CandLastF[rCand] = foc ? 1 : 0;
                        pv3CandSw[rCand] = sw;
                        pv3CandParent[rCand] = bi;
                        pv3CandDead[rCand] = 0;
                        pv3Order[rCand] = rCand;
                        rCand++;
                    }
                }
                if (rCand == 0) { rBeamN = 0; break; }
                Pv3SortOrder(rCand);
                for (int r = 0; r < 18; r++) pv3RootCnt[r] = 0;
                int nextN = 0;
                for (int i = 0; i < rCand && nextN < W; i++)
                {
                    int idx = pv3Order[i];
                    int rootId = pv3CandFirstD[idx] + pv3CandFirstF[idx] * 9;
                    if (pv3RootCnt[rootId] >= 2) continue;
                    float cx = pv3CandX[idx], cy = pv3CandY[idx];
                    bool dup = false;
                    for (int j = 0; j < nextN; j++)
                    {
                        if (Math.Abs(pv3NxtX[j] - cx) < 2.5f && Math.Abs(pv3NxtY[j] - cy) < 2.5f)
                        { dup = true; break; }
                    }
                    if (dup) continue;
                    int par = pv3CandParent[idx];
                    int pn = pv3CurPlanN[par];
                    pv3NxtX[nextN] = cx; pv3NxtY[nextN] = cy;
                    pv3NxtSurv[nextN] = pv3CandSurv[idx];
                    pv3NxtRisk[nextN] = pv3CandRisk[idx];
                    pv3NxtNear[nextN] = pv3CandNear[idx];
                    pv3NxtFirstD[nextN] = pv3CandFirstD[idx];
                    pv3NxtFirstF[nextN] = pv3CandFirstF[idx];
                    pv3NxtLastD[nextN] = pv3CandLastD[idx];
                    pv3NxtLastF[nextN] = pv3CandLastF[idx];
                    pv3NxtSw[nextN] = pv3CandSw[idx];
                    int pDst = nextN * PV3_MAXSEG, pSrc = par * PV3_MAXSEG;
                    for (int s = 0; s < pn; s++)
                    {
                        pv3NxtPlanD[pDst + s] = pv3CurPlanD[pSrc + s];
                        pv3NxtPlanF[pDst + s] = pv3CurPlanF[pSrc + s];
                    }
                    pv3NxtPlanD[pDst + pn] = pv3CandLastD[idx];
                    pv3NxtPlanF[pDst + pn] = pv3CandLastF[idx];
                    pv3NxtPlanN[nextN] = pn + 1;
                    pv3NxtDead[nextN] = 0;
                    pv3RootCnt[rootId]++;
                    nextN++;
                }
                for (int j = 0; j < nextN; j++)
                {
                    pv3CurX[j] = pv3NxtX[j]; pv3CurY[j] = pv3NxtY[j];
                    pv3CurSurv[j] = pv3NxtSurv[j]; pv3CurRisk[j] = pv3NxtRisk[j]; pv3CurNear[j] = pv3NxtNear[j];
                    pv3CurFirstD[j] = pv3NxtFirstD[j]; pv3CurFirstF[j] = pv3NxtFirstF[j];
                    pv3CurLastD[j] = pv3NxtLastD[j]; pv3CurLastF[j] = pv3NxtLastF[j];
                    pv3CurSw[j] = pv3NxtSw[j]; pv3CurPlanN[j] = pv3NxtPlanN[j];
                    pv3CurDead[j] = pv3NxtDead[j];
                    int o = j * PV3_MAXSEG;
                    for (int s = 0; s < pv3NxtPlanN[j]; s++)
                    {
                        pv3CurPlanD[o + s] = pv3NxtPlanD[o + s];
                        pv3CurPlanF[o + s] = pv3NxtPlanF[o + s];
                    }
                }
                rBeamN = nextN;
                rSegStart = rSegEnd + 1;
                rSegIdx++;
            }

            if (rBeamN > 0)
            {
                bool gotRescue = false;
                for (int bi = 0; bi < rBeamN; bi++)
                {
                    int vc; float sc;
                    Pv3FinalEval(pv3CurX[bi], pv3CurY[bi], pv3CurSurv[bi], pv3CurRisk[bi], pv3CurNear[bi],
                                 pv3CurFirstD[bi], pv3CurFirstF[bi] != 0, pv3CurSw[bi], H,
                                 dspd, dsdg, nLaserCells, lzUseBoxes,
                                 aimTx, collect, goalX, goalY, power, bombs, inBorder, isBoss, false,
                                 out vc, out sc);
                    int nonIcs = vc > 0 ? 1 : 0;
                    bool better = (pv3CurSurv[bi] > winSurv)
                        || (pv3CurSurv[bi] == winSurv && nonIcs > winNonIcs)
                        || (winIsRescue && pv3CurSurv[bi] == winSurv && nonIcs == winNonIcs && sc > winScore);
                    if (better)
                    {
                        winSurv = pv3CurSurv[bi]; winNonIcs = nonIcs; winViab = vc;
                        winScore = sc; winNear = pv3CurNear[bi];
                        winD = pv3CurFirstD[bi]; winF = pv3CurFirstF[bi] != 0;
                        winBeamIdx = bi; winIsShift = false; winIsStraight = false; winIsRescue = true;
                        gotRescue = true;
                    }
                }
                if (gotRescue) pv3RescueWins++;
            }
            else if (rFailSurv > winSurv)
            {
                winSurv = rFailSurv; winNonIcs = 0; winViab = 0; winNear = 0f;
                winD = rFailD; winF = rFailF;
                winBeamIdx = -1; winIsShift = false; winIsStraight = false; winIsRescue = true;
                pv3RescueWins++;
            }
        }

        // ---- RHEA Shift-Buffer Candidate: replay previous frame's plan shifted left by 1
        if (pv3ShiftN > 1)
        {
            float sx = preX, sy = preY;
            int sSurv = preSurv, sSw = 0;
            float sRisk = preRisk, sNear = preNear;
            int shFirstD = pv3ShiftD[1];
            bool shFirstF = !noFocus && (pv3ShiftF[1] != 0);
            int prevFStep = shFirstF ? 1 : 0;
            bool sDead = false;
            int lenAvail = pv3ShiftN - 1;
            for (int k = pre + 1; k <= H; k++)
            {
                int off = k - (pre + 1);
                int si = off < lenAvail ? (1 + off) : (pv3ShiftN - 1);
                int kd = pv3ShiftD[si];
                bool kf = !noFocus && (pv3ShiftF[si] != 0);
                if ((kf ? 1 : 0) != prevFStep) { sSw++; prevFStep = kf ? 1 : 0; }
                Pv3Step(kd, kf, sx, sy, dspd, dsdg, out sx, out sy);
                float clr;
                bool inv = !noInvModel && k <= lexSafe;
                bool hit = Pv3Eval(sx, sy, k, nLaserCells, lzUseBoxes, out clr);
                if (hit && !inv) { sDead = true; break; }
                sSurv = k;
                if (k <= 6 && clr < sNear) sNear = clr;
                sRisk += Pv3Barrier(clr, k);
            }
            if (!sDead && sSurv >= H)
            {
                int vc; float sc;
                Pv3FinalEval(sx, sy, sSurv, sRisk, sNear, shFirstD, shFirstF, sSw, H,
                             dspd, dsdg, nLaserCells, lzUseBoxes,
                             aimTx, collect, goalX, goalY, power, bombs, inBorder, isBoss, true, 0f, 0,
                             out vc, out sc);
                float hBon = 0f; int hGr = 0, hIt = 0;
                if (vc >= 4 && sNear >= 8.5f && !pv3SlowMo)
                {
                    Pv3EvalPathHarvest(preX, preY, pre, H, dspd, dsdg, -1, 0, true, -1, false,
                                       sSurv, vc, sNear, isBoss, inBorder, power, collect,
                                       out hBon, out hGr, out hIt);
                    if (hBon > 0f || (inBorder && hGr > 0))
                    {
                        sc += hBon;
                        if (!isBoss && inBorder && hGr >= 1 && sNear >= 11f && vc >= 5 && pv3GrazeW > 0f)
                        {
                            if (!shFirstF) sc += 7.5f * pv3GrazeW;
                            else if (sNear >= 3f && sNear <= 18f) sc -= 6.5f;
                        }
                    }
                }
                int nonIcs = vc > 0 ? 1 : 0;
                bool better = (sSurv > winSurv)
                    || (sSurv == winSurv && (nonIcs > winNonIcs
                        || (nonIcs == winNonIcs && sc > winScore)));
                if (better)
                {
                    winSurv = sSurv; winNonIcs = nonIcs; winViab = vc;
                    winScore = sc; winNear = sNear;
                    winD = shFirstD; winF = shFirstF;
                    winBeamIdx = -1; winIsShift = true; winIsStraight = false; winIsRescue = false;
                    winGrazes = hGr; winItems = hIt;
                    pv3ShiftWins++;
                }
            }
        }

        // ---- Commit Shift Buffer & Output ----------------------------------------------
        bestDir = winD;
        useFocus = !noFocus && winF;
        if (useFocus) pv3FocusChoices++;

        pv3PrevDir = bestDir;
        pv3PrevF = useFocus ? 1 : 0;
        pv3LastSurv = winSurv;
        pv3LastViable = winViab;
        pv3LastNear = winNear;

        if (winIsShift && pv3ShiftN > 1)
        {
            // Shift left by 1 and repeat terminal action
            int lastIdx = pv3ShiftN - 1;
            int tailD = pv3ShiftD[lastIdx], tailF = pv3ShiftF[lastIdx];
            for (int i = 0; i < lastIdx; i++) { pv3ShiftD[i] = pv3ShiftD[i + 1]; pv3ShiftF[i] = pv3ShiftF[i + 1]; }
            pv3ShiftD[lastIdx] = tailD; pv3ShiftF[lastIdx] = tailF;
        }
        else if (winIsStraight)
        {
            int outN = H - pre;
            if (outN > PV3_MAXH) outN = PV3_MAXH;
            if (outN < 1) outN = 1;
            for (int i = 0; i < outN; i++) { pv3ShiftD[i] = winD; pv3ShiftF[i] = winF ? 1 : 0; }
            pv3ShiftN = outN;
        }
        else if (winBeamIdx >= 0)
        {
            // Expand winning segment plan into per-frame shift buffer for next frame
            int o = winBeamIdx * PV3_MAXSEG;
            int pn = pv3CurPlanN[winBeamIdx];
            int outN = 0;
            for (int s = 0; s < pn && outN < PV3_MAXH; s++)
            {
                int segLen = winIsRescue ? ((s < rescueFineSegs) ? 1 : pv3Seg) : ((s == 0) ? pv3Commit : pv3Seg);
                int sd = pv3CurPlanD[o + s], sf = pv3CurPlanF[o + s];
                for (int r = 0; r < segLen && outN < PV3_MAXH; r++)
                {
                    pv3ShiftD[outN] = sd;
                    pv3ShiftF[outN] = sf;
                    outN++;
                }
            }
            pv3ShiftN = outN;
        }
        else
        {
            pv3ShiftN = 0;
        }

        pv3Calls++;
        pv3GrazeOpps += winGrazes;
        pv3ItemScoops += winItems;
        pv3Ticks += Stopwatch.GetTimestamp() - t0;
    }

    // Insertion sort on pv3Order[0..n-1] (n <= ~180, nearly fast and zero-alloc)
    static void Pv3SortOrder(int n)
    {
        for (int i = 1; i < n; i++)
        {
            int key = pv3Order[i];
            int kSurv = pv3CandSurv[key];
            float kScore = pv3CandScore[key];
            int j = i - 1;
            while (j >= 0)
            {
                int o = pv3Order[j];
                if (pv3CandSurv[o] > kSurv || (pv3CandSurv[o] == kSurv && pv3CandScore[o] >= kScore))
                    break;
                pv3Order[j + 1] = o;
                j--;
            }
            pv3Order[j + 1] = key;
        }
    }

    static void PlannerV3Stat()
    {
        if (pv3Calls == 0) return;
        double avgRaw = pv3Calls > 0 ? (double)pv3RawSum / pv3Calls : 0.0;
        double avgCulled = pv3Calls > 0 ? (double)pv3CulledSum / pv3Calls : 0.0;
        string s = "PLANNERV3 calls=" + pv3Calls
            + " H=" + pv3H + " W=" + pv3BeamW + " commit=" + pv3Commit + " seg=" + pv3Seg + " probe=" + pv3Probe
            + " focusChoices=" + pv3FocusChoices + " icsDemotions=" + pv3IcsDemotions
            + " shiftWins=" + pv3ShiftWins + " fastHits=" + pv3FastHits + " rescueWins=" + pv3RescueWins
            + " grazeOpps=" + pv3GrazeOpps + " itemScoops=" + pv3ItemScoops
            + " bullets=" + avgCulled.ToString("F1") + "/" + avgRaw.ToString("F1")
            + " dynLz=" + lzDynSlots + " maxLzAv=" + lzDynMaxAngVel.ToString("F4")
            + " trailNodes=" + pv3TrailNodeSum + " maxTrail=" + pv3TrailNodeMax
            + " msPerCall=" + (pv3Ticks * 1000.0 / Stopwatch.Frequency / pv3Calls).ToString("F3");
        if (log != null) log.WriteLine(s);
        Console.WriteLine(s);
    }
}

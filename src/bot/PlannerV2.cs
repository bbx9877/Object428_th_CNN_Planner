using System;
using System.Diagnostics;

// ---------------------------------------------------------------------------------------
// PlannerV2: two-phase receding-horizon planner with a shift buffer, time-decayed danger
// field and escape freedom.
//
// Why this exists
// ---------------
// The shipped LexRoll is a single-direction rollout: every candidate is "pick one of 9
// directions (x normal/focus) and hold it for the whole horizon".  A straight line is a very
// poor model of how a human dodges: the useful action is often "commit left for a few frames,
// then cut back", and that is exactly the case the one-segment search cannot represent.  It
// also had a hard `-inf` for the whole focus half, so Focus could never win a tie.
//
// Structure (all of it is a pure function of the current world model - no replay/backboard
// specific state):
//
//   k = 1 .. lexPre                 locked prefix (commands already written, online lag model)
//   k = lexPre+1 .. lexPre+Commit   phase 1: enumerate all 18 candidates (9 dirs x normal/focus)
//   k = +1 .. H, in Seg-frame pieces phase 2: receding-horizon turn.  At every segment
//                                   boundary the 9 directions are scanned from the current
//                                   endpoint and the best "does not get cornered, lowest
//                                   time-decayed danger" continuation is followed.
//
// Scoring, in priority order:
//   1. surv        number of frames survived inside H (lexicographic first, same as LexRoll)
//   2. score       = -riskSum + mobility*6 + aimBonus + focusBonus + stickiness - wall - switch
//      riskSum     time-decayed danger: sum_k (48 - clr_k)/(1 + 0.18k), near frames weigh most
//      mobility    how many of the 9 directions still have an escape route after the horizon
//      aimBonus    Boss / biggest-enemy x alignment, only when the whole H is safe (>= 8px)
//      focusBonus  dynamic Focus incentive in narrow corridors and inside the aim band
//
// Zero allocations on the hot path: every buffer below is allocated once at class load.
// ---------------------------------------------------------------------------------------
partial class Bot
{
    const int PV2_MAXH = 60;             // same cap as lexiH
    const int PV2_STRIDE = 72;           // max H + mobility probe margin
    const int PV2_MAXCAND = 18;          // 9 directions x {normal, focus}
    const int PV2_MAXSEG = 8;            // recovery plan can hold at most H/1 boundaries

    static int pv2H = 20;                // --pv2h: planner horizon (default 20)
    static int pv2Commit = 4;            // phase-1 commit length after the locked prefix
    static int pv2Seg = 4;               // phase-2 recovery sub-segment length
    static int pv2Probe = 4;             // mobility probe length (frames)

    // ---- precomputed hazard trajectory, filled once per decision -------------------------
    // Position of bullet i at k frames from now, for k = 1..pv2Kmax.  The rollout then only
    // does abs() comparisons instead of recomputing the two-stage spawn velocity 18 times.
    static float[] pv2Bx = new float[(MAX_BULLETS + 1) * PV2_STRIDE];
    static float[] pv2By = new float[(MAX_BULLETS + 1) * PV2_STRIDE];
    static float[] pv2Bhw = new float[MAX_BULLETS + 1];
    static float[] pv2Bhh = new float[MAX_BULLETS + 1];
    static int[] pv2Bsp = new int[MAX_BULLETS + 1];
    static byte[] pv2Blethal = new byte[MAX_BULLETS + 1];
    static int pv2Nb = 0;
    static int pv2Kmax = 0;

    // ---- shift buffer -------------------------------------------------------------------
    // Previous frame's chosen continuation.  Used two ways:
    //   * stickiness on the phase-1 candidate (same direction/focus -> small bonus)
    //   * warm start / stickiness for the phase-2 scan at the same segment index
    static int pv2PrevDir = -1;
    static int pv2PrevF = 0;
    static int pv2PrevRecDir = -1;
    static int[] pv2PrevPlanDir = new int[PV2_MAXSEG];
    static int[] pv2PrevPlanF = new int[PV2_MAXSEG];
    static int pv2PrevPlanN = 0;

    // Per-candidate scratch.  The winning candidate's continuation is copied into the
    // (already existing) shift-buffer arrays at the end of the call.
    static int[] pv2CandDir = new int[PV2_MAXSEG];
    static int[] pv2CandF = new int[PV2_MAXSEG];
    static int[] pv2CandN = new int[PV2_MAXCAND];
    static int[] pv2PlanDir = new int[PV2_MAXCAND * PV2_MAXSEG];
    static int[] pv2PlanF = new int[PV2_MAXCAND * PV2_MAXSEG];

    static int pv2Calls = 0, pv2RescueTurns = 0, pv2FocusChoices = 0;
    static long pv2Ticks = 0;

    static void PlannerV2Reset()
    {
        pv2PrevDir = -1; pv2PrevF = 0; pv2PrevRecDir = -1;
        pv2PrevPlanN = 0;
        for (int i = 0; i < PV2_MAXSEG; i++) { pv2PrevPlanDir[i] = -1; pv2PrevPlanF[i] = 0; }
    }

    // LexLaserPrep() predicts exactly lexiH frames; the planner's default horizon is 20, so
    // make sure the laser model covers it.  Replay/online both call this before their loop.
    static void PlannerV2EnsureHorizon()
    {
        if (!usePlannerV2) return;
        if (pv2H < 1) pv2H = 1;
        if (pv2H > PV2_MAXH) pv2H = PV2_MAXH;
        if (lexiH < pv2H) lexiH = pv2H;
    }

    // One frame of movement with the same wall rule as LexStep (which also applies the online
    // bomb movement multipliers).
    static void Pv2Step(int d, bool foc, float px, float py, float dspd, float dsdg, out float nx, out float ny)
    {
        bool diag = DDIA[d];
        float spd = foc ? focusSpeed : dspd;
        float sdg = foc ? speedDiagonalFocus : dsdg;
        float pvx = diag ? DSIGNX[d] * sdg : DIRX[d] * spd;
        float pvy = diag ? DSIGNY[d] * sdg : DIRY[d] * spd;
        float full = spd;                 // same A1.vel convention as LexRoll
        LexStep(pvx, pvy, full, px, py, out nx, out ny);
    }

    // Build the per-frame bullet positions once.  Mirrors LexRoll exactly:
    //   * k < sp  -> spawn animation, not lethal and not counted for clearance
    //   * first sp frames move at v*vmul, afterwards at v (vmul forced to 1)
    //   * curve bullets without an exact C2 path are excluded unless lexCurve is on
    static void Pv2Prep(int nb, int H)
    {
        pv2Nb = nb;
        pv2Kmax = H + pv2Probe;
        if (pv2Kmax > PV2_STRIDE - 1) pv2Kmax = PV2_STRIDE - 1;
        for (int i = 0; i < nb; i++)
        {
            Blt b = bullets[i];
            int spn = b.sp;
            pv2Bsp[i] = spn;
            pv2Bhw[i] = b.hw + pHalf + lexPad;
            pv2Bhh[i] = b.hh + pHalf + lexPad;
            bool skip = !lexCurve && (b.ex & 0x30) != 0 && !C2Has(b.cid);
            pv2Blethal[i] = (byte)(skip ? 0 : 1);
            float vx = b.vx, vy = b.vy, vm = b.vmul;
            for (int k = 1; k <= pv2Kmax; k++)
            {
                int o = i * PV2_STRIDE + k;
                if (skip) { pv2Bx[o] = b.x; pv2By[o] = b.y; continue; }
                float bx2, by2;
                if (C2Has(b.cid)) { C2Pos(b.cid, k, out bx2, out by2); }
                else
                {
                    int tf = k < spn ? k : spn;
                    bx2 = b.x + vx * vm * tf + vx * (k - tf);
                    by2 = b.y + vy * vm * tf + vy * (k - tf);
                }
                pv2Bx[o] = bx2; pv2By[o] = by2;
            }
        }
    }

    // Exact death test + nearest clearance at one point/time.  Returns true when a hazard
    // overlaps the player box (c <= 0, same inequality as LexRoll's swept box).
    // clr is the Chebyshev clearance, capped at 48 (the danger field saturates there).
    static bool Pv2Eval(float sx, float sy, int k, int nb, int nEnemies, int nLaserCells,
                        bool lzUseBoxes, out float clr)
    {
        float mc = 48f;
        bool hit = false;
        for (int i = 0; i < nb; i++)
        {
            if (k < pv2Bsp[i]) continue;
            if (pv2Blethal[i] == 0) continue;
            int o = i * PV2_STRIDE + k;
            float dx = pv2Bx[o] - sx; if (dx < 0f) dx = -dx;
            float rx = pv2Bhw[i] + 48f;
            if (dx > rx) continue;
            float dy = pv2By[o] - sy; if (dy < 0f) dy = -dy;
            float ry = pv2Bhh[i] + 48f;
            if (dy > ry) continue;
            float gx = dx - pv2Bhw[i];
            float gy = dy - pv2Bhh[i];
            float c = gx > gy ? gx : gy;
            if (c < mc) mc = c;
            if (c <= 0f) { hit = true; break; }
        }
        if (!hit)
        {
            for (int i = 0; i < nEnemies; i++)
            {
                float ex2 = enemies[i].x + enemies[i].vx * k;
                float ey2 = enemies[i].y + enemies[i].vy * k;
                float gx = Math.Abs(ex2 - sx) - (enemies[i].hw + pHalf + lexPad);
                float gy = Math.Abs(ey2 - sy) - (enemies[i].hh + pHalf + lexPad);
                float c = gx > gy ? gx : gy;
                if (c < mc) mc = c;
                if (c <= 0f) { hit = true; break; }
            }
        }
        if (!hit && lzUseBoxes)
        {
            // Clearance and the kill test share the rotated-box geometry; LexLzAnyHit also
            // honours lexPad (the --lexpad delay-robustness margin), so keep both calls.
            float lc = LexLzClear(k, sx, sy);
            if (lc < mc) mc = lc;
            if (LexLzAnyHit(k, sx, sy, lexPad)) hit = true;
        }
        else if (!hit)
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
        if (mc > 48f) mc = 48f;
        clr = mc;
        return hit;
    }

    // Smooth "do not live in the corner" penalty.  Deliberately small: survival always wins,
    // so this can never talk the planner into a bullet.
    static float Pv2WallPenalty(float x, float y)
    {
        float p = 0f;
        if (x < 28f) p += (28f - x) * 0.20f;
        else if (x > 356f) p += (x - 356f) * 0.20f;
        if (y > 406f) p += (y - 406f) * 0.20f;
        else if (y < 28f) p += (28f - y) * 0.20f;
        return p;
    }

    // How many of the 9 directions still have an escape route after the horizon, plus a
    // continuous margin term (a route with 20px to spare is worth more than a 1px scrape).
    static float Pv2Mobility(float ex, float ey, int kBase, bool foc, float dspd, float dsdg,
                             int nb, int nEnemies, int nLaserCells, bool lzUseBoxes)
    {
        float m = 0f;
        for (int d = 0; d < 9; d++)
        {
            float x = ex, y = ey;
            bool ok = true;
            float minc = 48f;
            for (int j = 1; j <= pv2Probe; j++)
            {
                Pv2Step(d, foc, x, y, dspd, dsdg, out x, out y);
                float clr;
                if (Pv2Eval(x, y, kBase + j, nb, nEnemies, nLaserCells, lzUseBoxes, out clr)) { ok = false; break; }
                if (clr < minc) minc = clr;
            }
            if (ok) { m += 1f; if (minc < 24f) m += minc / 24f; }
        }
        return m;
    }

    // Phase-2 recovery scan: from the current endpoint, try all 9 directions for one segment
    // and keep the one that stays alive, keeps the lowest time-decayed danger and does not
    // bury its face in a wall.  `stick` is the shift-buffer warm start.
    static int Pv2PickRecovery(float sx, float sy, int k0, int remain, bool foc, float dspd, float dsdg,
                               int nb, int nEnemies, int nLaserCells, bool lzUseBoxes, int stick)
    {
        int seg = remain < pv2Seg ? remain : pv2Seg;
        int bestD = 0;
        float bestSc = -1e18f;
        for (int d = 0; d < 9; d++)
        {
            float x = sx, y = sy;
            int alive = 0;
            float risk = 0f, mc = 48f;
            for (int j = 1; j <= seg; j++)
            {
                Pv2Step(d, foc, x, y, dspd, dsdg, out x, out y);
                int k = k0 + j;
                float clr;
                bool inv = !noInvModel && k <= lexSafe;
                bool hit = Pv2Eval(x, y, k, nb, nEnemies, nLaserCells, lzUseBoxes, out clr);
                if (hit && !inv) break;
                risk += (48f - clr) / (1f + 0.18f * k);
                if (clr < mc) mc = clr;
                alive = j;
            }
            float sc = alive * 1000f - risk + mc * 2f - Pv2WallPenalty(x, y) * 0.5f;
            if (d == stick) sc += 4f;
            if (sc > bestSc) { bestSc = sc; bestD = d; }
        }
        return bestD;
    }

    // Full two-phase rollout for one phase-1 candidate.
    static void Pv2Rollout(int cand, int d0, bool f0, int commitEnd, int H,
                           float px, float py, float dspd, float dsdg,
                           int nb, int nEnemies, int nLaserCells, bool lzUseBoxes,
                           out int surv, out float risk, out float nearMin,
                           out float endX, out float endY, out float mobility)
    {
        float sx = px, sy = py;
        surv = 0; risk = 0f; nearMin = 48f; endX = px; endY = py; mobility = 0f;
        int recDir = d0;
        int boundary = commitEnd + 1;
        int planN = 0;
        int prevPlanIdx = 0;
        bool dead = false;
        for (int k = 1; k <= H; k++)
        {
            int kd;
            bool kf;
            if (k <= lexPre && lexPreD[k - 1] >= 0)
            {
                kd = lexPreD[k - 1];
                kf = lexPreF[k - 1] != 0;
            }
            else if (k <= commitEnd)
            {
                kd = d0;
                kf = f0;
            }
            else
            {
                if (k >= boundary)
                {
                    // shift-buffer warm start: the previous frame's choice for this segment
                    int stick = pv2PrevRecDir;
                    if (prevPlanIdx < pv2PrevPlanN) stick = pv2PrevPlanDir[prevPlanIdx];
                    int nd = Pv2PickRecovery(sx, sy, k - 1, H - k + 1, f0, dspd, dsdg,
                                             nb, nEnemies, nLaserCells, lzUseBoxes, stick);
                    recDir = nd;
                    if (planN < PV2_MAXSEG)
                    {
                        pv2CandDir[planN] = nd;
                        pv2CandF[planN] = f0 ? 1 : 0;
                        planN++;
                    }
                    prevPlanIdx++;
                    boundary += pv2Seg;
                    pv2RescueTurns++;
                }
                kd = recDir;
                kf = f0;
            }

            Pv2Step(kd, kf, sx, sy, dspd, dsdg, out sx, out sy);
            float clr;
            bool inv = !noInvModel && k <= lexSafe;
            bool hit = Pv2Eval(sx, sy, k, nb, nEnemies, nLaserCells, lzUseBoxes, out clr);
            if (hit && !inv) { dead = true; break; }
            surv = k;
            if (k <= 6 && clr < nearMin) nearMin = clr;
            risk += (48f - clr) / (1f + 0.18f * k);
        }
        endX = sx; endY = sy;
        if (!dead && surv >= H)
            mobility = Pv2Mobility(sx, sy, H, f0, dspd, dsdg, nb, nEnemies, nLaserCells, lzUseBoxes);
        pv2CandN[cand] = planN;
        int pbase = cand * PV2_MAXSEG;
        for (int i = 0; i < planN; i++)
        {
            pv2PlanDir[pbase + i] = pv2CandDir[i];
            pv2PlanF[pbase + i] = pv2CandF[i];
        }
    }

    // Main entry point.  Same contract as the 18-candidate LexRoll search: returns the
    // direction and focus for the command that should be written now.
    static void PlannerV2Choose(float px, float py, float dspd, float dsdg,
                                int nb, int nEnemies, int nLaserCells, float aimTx,
                                out int bestDir, out bool useFocus)
    {
        long t0 = Stopwatch.GetTimestamp();
        int H = pv2H < 1 ? 1 : (pv2H > PV2_MAXH ? PV2_MAXH : pv2H);
        int pre = lexPre;
        if (pre < 0) pre = 0;
        if (pre > H) pre = H;
        int commitEnd = pre + pv2Commit;
        if (commitEnd > H) commitEnd = H;
        bool lzUseBoxes = lexLaser2 && lzPrepK >= H;

        Pv2Prep(nb, H);

        int bestCi = -1, bestSurv = -1;
        float bestScore = -1e18f;
        pv2RescueTurns = 0;

        for (int ci = 0; ci < PV2_MAXCAND; ci++)
        {
            int d0 = ci < 9 ? ci : ci - 9;
            bool f0 = ci >= 9;
            int surv; float risk, near, ex, ey, mob;
            Pv2Rollout(ci, d0, f0, commitEnd, H, px, py, dspd, dsdg,
                       nb, nEnemies, nLaserCells, lzUseBoxes,
                       out surv, out risk, out near, out ex, out ey, out mob);

            // --- lexicographic leader: survival frames, exactly as the old kernel ---
            if (surv < bestSurv) continue;

            float score = -risk + mob * 6f;
            float wall = Pv2WallPenalty(ex, ey);
            if (surv >= H - 2) score -= wall;      // only when the path is long enough to matter

            // ---- Boss / aim alignment + dynamic Focus, only on a fully safe horizon ----
            if (surv >= H && near >= 8f)
            {
                if (aimTx > -1e8f)
                {
                    float ad = Math.Abs(ex - aimTx);
                    if (ad > 96f) ad = 96f;
                    score += 18f * (1f - ad / 96f);
                }
                if (f0)
                {
                    // narrow-gap micro control, or standing in the safe firing band
                    if (near >= 3f && near <= 16f) score += 6f;
                    if (aimTx > -1e8f && Math.Abs(ex - aimTx) <= 32f) score += 8f;
                }
            }

            // ---- hysteresis: do not flip direction/focus for noise ----
            if (d0 == pv2PrevDir) score += 2f;
            if (f0 == (pv2PrevF != 0)) score += 1f;
            if (f0 != (pv2PrevF != 0)) score -= 3f;
            if (d0 == pv2PrevRecDir) score += 1f;

            if (surv > bestSurv || (surv == bestSurv && score > bestScore))
            {
                bestCi = ci; bestSurv = surv; bestScore = score;
            }
        }

        if (bestCi < 0) { bestDir = 0; useFocus = false; return; }
        bestDir = bestCi < 9 ? bestCi : bestCi - 9;
        useFocus = bestCi >= 9;
        if (useFocus) pv2FocusChoices++;

        // ---- commit the shift buffer for the next frame ----
        pv2PrevDir = bestDir;
        pv2PrevF = useFocus ? 1 : 0;
        int n = pv2CandN[bestCi];
        pv2PrevPlanN = n;
        int b = bestCi * PV2_MAXSEG;
        int firstRec = -1;
        for (int i = 0; i < n; i++)
        {
            pv2PrevPlanDir[i] = pv2PlanDir[b + i];
            pv2PrevPlanF[i] = pv2PlanF[b + i];
            if (i == 0) firstRec = pv2PlanDir[b + i];
        }
        if (firstRec >= 0) pv2PrevRecDir = firstRec;

        pv2Calls++;
        pv2Ticks += Stopwatch.GetTimestamp() - t0;
    }

    static void PlannerV2Stat()
    {
        if (pv2Calls == 0) return;
        string s = "PLANNERV2 calls=" + pv2Calls
            + " H=" + pv2H + " commit=" + pv2Commit + " seg=" + pv2Seg
            + " rescueTurns=" + pv2RescueTurns + " focusChoices=" + pv2FocusChoices
            + " bombing=" + (isBombingNow ? 1 : 0)
            + " msPerCall=" + (pv2Ticks * 1000.0 / Stopwatch.Frequency / pv2Calls).ToString("F3");
        if (log != null) log.WriteLine(s);
        Console.WriteLine(s);
    }
}

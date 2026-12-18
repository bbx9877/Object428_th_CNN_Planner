using System;
using System.IO;

// ---------------------------------------------------------------------------------------
// RecBin.cs: Ultra-fast binary trajectory recorder (TREC v1) + live ValNetFeat bridge.
//
// Records compact gameplay snapshots at stride N (default 2 game frames) + forced capture
// on every BOMB / DB / DEATH frame. Stores exact C2 curve projections at k=16,32,56,
// exact EnmSimPath projections at k=26, active trail afterimages, and rotated laser boxes
// (k=0 for hindsight ground-truth collision, k=8,16,24 for ValNet channel 8 parity).
// ---------------------------------------------------------------------------------------
partial class Bot
{
    static string recBinPath = null;            // --recbin <path>
    static int recStride = 2;                   // --recstride <N> (default 2 game frames)
    static FileStream recFs = null;
    static BufferedStream recBuf = null;
    static BinaryWriter recBw = null;
    static int recFramesWritten = 0;
    static int recLastStage = -1;
    static int recLastFs = -1;

    static float[] recHeadX = new float[32];
    static float[] recHeadY = new float[32];
    static LexLzBox[] recLzNow = new LexLzBox[MAX_LASERS];
    static LexLzBox[] recLzFut = new LexLzBox[MAX_LASERS * 3];

    // Pre-allocated enemy staging for RecBin (head + trails + soft enemies)
    const int REC_MAXE = 512;
    static short[] recEX0 = new short[REC_MAXE];
    static short[] recEY0 = new short[REC_MAXE];
    static short[] recEX26 = new short[REC_MAXE];
    static short[] recEY26 = new short[REC_MAXE];
    static short[] recEVx = new short[REC_MAXE];
    static short[] recEVy = new short[REC_MAXE];
    static byte[] recEHw = new byte[REC_MAXE];
    static byte[] recEHh = new byte[REC_MAXE];
    static byte[] recEFlg = new byte[REC_MAXE];

    static short RecS16(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return 0;
        if (v > 32760f) return 32760;
        if (v < -32760f) return -32760;
        return (short)(v >= 0f ? (v + 0.5f) : (v - 0.5f));
    }

    static byte RecU8(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0f) return 0;
        if (v >= 255f) return 255;
        return (byte)(v + 0.5f);
    }

    static void RecBinOpen()
    {
        if (string.IsNullOrEmpty(recBinPath)) return;
        try
        {
            string dir = Path.GetDirectoryName(recBinPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            recFs = new FileStream(recBinPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            recBuf = new BufferedStream(recFs, 65536);
            recBw = new BinaryWriter(recBuf);
            // 16-byte TREC v1 header
            recBw.Write((byte)'T'); recBw.Write((byte)'R'); recBw.Write((byte)'E'); recBw.Write((byte)'C');
            recBw.Write(1);                 // version
            recBw.Write(recStride);         // frame stride
            recBw.Write(fixSeed);           // seed (or -1)
            recFramesWritten = 0;
            recLastStage = -1;
            recLastFs = -1;
            if (log != null) log.WriteLine("RECBIN_OPEN path=" + recBinPath + " stride=" + recStride);
        }
        catch (Exception ex)
        {
            if (log != null) log.WriteLine("RECBIN_OPEN_ERR " + ex.Message);
            RecBinClose();
        }
    }

    static void RecBinClose()
    {
        if (recBw != null)
        {
            try { recBw.Flush(); recBw.Close(); } catch { }
            recBw = null;
        }
        if (recBuf != null)
        {
            try { recBuf.Close(); } catch { }
            recBuf = null;
        }
        if (recFs != null)
        {
            try { recFs.Close(); } catch { }
            recFs = null;
        }
        if (log != null && !string.IsNullOrEmpty(recBinPath))
            log.WriteLine("RECBIN_CLOSE frames=" + recFramesWritten);
    }

    static void RecBinTick(GameState gs, float px, float py, int nb, int nEn,
                           int bestDir, bool useFocus,
                           bool bombed, bool dbState, bool diedThisFrame,
                           bool inBorder, bool predBomb)
    {
        if (recBw == null) return;
        if (gs.stage < 1 || gs.stage > 7) return;
        bool forced = bombed || dbState || diedThisFrame;
        int stride = recStride < 1 ? 1 : recStride;
        if (!forced)
        {
            if (gs.stage == recLastStage && gs.framesThisStage == recLastFs) return;
            if ((gs.framesThisStage % stride) != 0) return;
        }
        recLastStage = gs.stage;
        recLastFs = gs.framesThisStage;

        // 1. Collect enemies (heads + active trail afterimages + soft enemies)
        int outE = 0;
        int eCap = nEn < enemies.Length ? nEn : enemies.Length;
        for (int i = 0; i < eCap && outE < REC_MAXE; i++)
        {
            Enm e = enemies[i];
            bool hasEx = enHasEx[i];
            float ex26, ey26;
            if (hasEx)
            {
                EnmSimPath(ref e, ref enKin[i], 26, recHeadX, recHeadY);
                ex26 = recHeadX[26]; ey26 = recHeadY[26];
            }
            else
            {
                ex26 = e.x + e.vx * 26f;
                ey26 = e.y + e.vy * 26f;
            }
            recEX0[outE] = RecS16(e.x * 16f);
            recEY0[outE] = RecS16(e.y * 16f);
            recEX26[outE] = RecS16(ex26 * 16f);
            recEY26[outE] = RecS16(ey26 * 16f);
            recEVx[outE] = RecS16(e.vx * 256f);
            recEVy[outE] = RecS16(e.vy * 256f);
            recEHw[outE] = RecU8(e.hw * 4f);
            recEHh[outE] = RecU8(e.hh * 4f);
            recEFlg[outE] = (i < enIsBoss.Length && enIsBoss[i]) ? (byte)2 : (byte)0;
            outE++;

            // Active lethal afterimage trail nodes at current frame (for hindsight truth & ch 6)
            if (hasEx && enKin[i].trailFlags != 0 && enKin[i].trailInterval > 1 && enKin[i].histSlot >= 0)
            {
                EnmKin kin = enKin[i];
                int hBase = kin.histSlot * MAX_TRAIL_HIST;
                int tInt = kin.trailInterval;
                if (tInt > MAX_TRAIL_HIST) tInt = MAX_TRAIL_HIST;
                bool shrink = (kin.trailFlags & 2) != 0;
                for (int j = 1; j < tInt && outE < REC_MAXE; j += 6)
                {
                    float sc = shrink ? (1f - (float)j / (float)kin.trailInterval) : 1f;
                    if (sc <= 0.01f) continue;
                    float tx = enHistX[hBase + j - 1];
                    float ty = enHistY[hBase + j - 1];
                    if (tx < -900f) continue;
                    float thw = (kin.rawHx * sc) / ENEMY_BOX_DIV + 1f;
                    float thh = (kin.rawHy * sc) / ENEMY_BOX_DIV + 1f;
                    float tx26 = (26 > j && 26 - j <= 26) ? recHeadX[26 - j] : -2000f;
                    float ty26 = (26 > j && 26 - j <= 26) ? recHeadY[26 - j] : -2000f;
                    recEX0[outE] = RecS16(tx * 16f);
                    recEY0[outE] = RecS16(ty * 16f);
                    recEX26[outE] = tx26 < -900f ? (short)-32000 : RecS16(tx26 * 16f);
                    recEY26[outE] = ty26 < -900f ? (short)-32000 : RecS16(ty26 * 16f);
                    recEVx[outE] = 0; recEVy[outE] = 0;
                    recEHw[outE] = RecU8(thw * 4f);
                    recEHh[outE] = RecU8(thh * 4f);
                    recEFlg[outE] = 3;
                    outE++;
                }
            }
        }
        int seCap = nSoftEnemies < softEnemies.Length ? nSoftEnemies : softEnemies.Length;
        for (int i = 0; i < seCap && outE < REC_MAXE; i++)
        {
            Enm e = softEnemies[i];
            recEX0[outE] = RecS16(e.x * 16f);
            recEY0[outE] = RecS16(e.y * 16f);
            recEX26[outE] = RecS16((e.x + e.vx * 26f) * 16f);
            recEY26[outE] = RecS16((e.y + e.vy * 26f) * 16f);
            recEVx[outE] = RecS16(e.vx * 256f);
            recEVy[outE] = RecS16(e.vy * 256f);
            recEHw[outE] = RecU8(e.hw * 4f);
            recEHh[outE] = RecU8(e.hh * 4f);
            recEFlg[outE] = 1;
            outE++;
        }

        // 2. Collect laser boxes: k=0 active boxes + predicted k=8,16,24 boxes
        int nlzNow = (lexLaser2 && nLzRaw > 0) ? LexLzGetNowBoxes(recLzNow, MAX_LASERS) : 0;
        int nlzFut = 0;
        if (lexLaser2 && nLzRaw > 0 && lzPrepK >= 8)
        {
            int[] ks = new int[] { 8, 16, 24 };
            for (int ki = 0; ki < 3; ki++)
            {
                int k = ks[ki];
                if (k > lzPrepK) break;
                int off = lzKOff[k], cnt = lzKN[k];
                for (int j = 0; j < cnt && nlzFut < recLzFut.Length; j++)
                    recLzFut[nlzFut++] = lzBoxes[off + j];
            }
        }

        int nBul = nb < MAX_BULLETS ? nb : MAX_BULLETS;
        ushort flags = 0;
        if (bombed) flags |= 1;
        if (dbState) flags |= 2;
        if (diedThisFrame) flags |= 4;
        if (inBorder) flags |= 8;
        if (gs.bossOk) flags |= 16;
        if (pv3SlowMo) flags |= 32;
        if (noFocus) flags |= 64;
        if (noFire) flags |= 128;
        if (predBomb) flags |= 256;
        if (gs.spellActive) flags |= 512;

        // 36-byte frame header
        recBw.Write(gs.stage);
        recBw.Write(gs.framesThisStage);
        recBw.Write(px);
        recBw.Write(py);
        recBw.Write((ushort)nBul);
        recBw.Write((ushort)outE);
        recBw.Write((ushort)nlzNow);
        recBw.Write((ushort)nlzFut);
        recBw.Write(flags);
        recBw.Write((short)(gs.spellActive ? gs.spellIdx : -1));
        recBw.Write((byte)(bestDir & 0xFF));
        recBw.Write((byte)(useFocus ? 1 : 0));
        recBw.Write((byte)(pv3LastSurv > 255 ? 255 : (pv3LastSurv < 0 ? 0 : pv3LastSurv)));
        recBw.Write((byte)(pv3LastViable > 255 ? 255 : (pv3LastViable < 0 ? 0 : pv3LastViable)));
        recBw.Write(pv3MoveMult);

        // Bullets: 12B base (+ 12B C2 projections if hasC2)
        for (int i = 0; i < nBul; i++)
        {
            Blt b = bullets[i];
            bool hasC2 = C2Has(b.cid);
            bool isAim = !hasC2 && (b.ex & 0x80) != 0;
            int vmq = (int)(b.vmul * 20f + 0.5f);
            if (vmq < 0) vmq = 0; else if (vmq > 63) vmq = 63;
            byte bfl = (byte)((hasC2 ? 1 : 0) | (isAim ? 2 : 0) | (vmq << 2));

            recBw.Write(RecS16(b.x * 16f));
            recBw.Write(RecS16(b.y * 16f));
            recBw.Write(RecS16(b.vx * 256f));
            recBw.Write(RecS16(b.vy * 256f));
            recBw.Write(RecU8(b.hw * 8f));
            recBw.Write(RecU8(b.hh * 8f));
            recBw.Write(RecU8(b.sp));
            recBw.Write(bfl);

            if (hasC2)
            {
                float x16, y16, x32, y32, x56, y56;
                C2Pos(b.cid, 16, out x16, out y16);
                C2Pos(b.cid, 32, out x32, out y32);
                C2Pos(b.cid, 56, out x56, out y56);
                recBw.Write(RecS16(x16 * 16f)); recBw.Write(RecS16(y16 * 16f));
                recBw.Write(RecS16(x32 * 16f)); recBw.Write(RecS16(y32 * 16f));
                recBw.Write(RecS16(x56 * 16f)); recBw.Write(RecS16(y56 * 16f));
            }
        }

        // Enemies: 16B each
        for (int i = 0; i < outE; i++)
        {
            recBw.Write(recEX0[i]); recBw.Write(recEY0[i]);
            recBw.Write(recEX26[i]); recBw.Write(recEY26[i]);
            recBw.Write(recEVx[i]); recBw.Write(recEVy[i]);
            recBw.Write(recEHw[i]); recBw.Write(recEHh[i]);
            recBw.Write(recEFlg[i]); recBw.Write((byte)0);
        }

        // Laser boxes: 28B each (now, then fut)
        for (int i = 0; i < nlzNow; i++)
        {
            LexLzBox b = recLzNow[i];
            recBw.Write(b.posx); recBw.Write(b.posy);
            recBw.Write(b.cos); recBw.Write(b.sin);
            recBw.Write(b.clx); recBw.Write(b.sizeX); recBw.Write(b.sizeY);
        }
        for (int i = 0; i < nlzFut; i++)
        {
            LexLzBox b = recLzFut[i];
            recBw.Write(b.posx); recBw.Write(b.posy);
            recBw.Write(b.cos); recBw.Write(b.sin);
            recBw.Write(b.clx); recBw.Write(b.sizeX); recBw.Write(b.sizeY);
        }

        recFramesWritten++;
    }

    // Online ValNetFeat builder: uses the EXACT same entity projections written by RecBinTick
    // so online inference and offline HindsightLabeler see identical (12 x 28 x 24) tensors.
    static void BuildValNetInputLive(float[] dst, float[] wVel, int nb, int nEn)
    {
        ValNetFeat.BeginFrame(dst, wVel);

        int nBul = nb < MAX_BULLETS ? nb : MAX_BULLETS;
        for (int i = 0; i < nBul; i++)
        {
            Blt b = bullets[i];
            float x16, y16, x32, y32, x56, y56;
            if (C2Has(b.cid))
            {
                C2Pos(b.cid, 16, out x16, out y16);
                C2Pos(b.cid, 32, out x32, out y32);
                C2Pos(b.cid, 56, out x56, out y56);
            }
            else
            {
                ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, b.sp, 16, out x16, out y16);
                ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, b.sp, 32, out x32, out y32);
                ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, b.sp, 56, out x56, out y56);
            }
            ValNetFeat.AddBullet(dst, wVel, b.x, b.y, x16, y16, x32, y32, x56, y56, b.vx, b.vy, b.hw, b.hh, b.sp);
        }

        int eCap = nEn < enemies.Length ? nEn : enemies.Length;
        for (int i = 0; i < eCap; i++)
        {
            Enm e = enemies[i];
            bool hasEx = enHasEx[i];
            float ex26, ey26;
            if (hasEx)
            {
                EnmSimPath(ref e, ref enKin[i], 26, recHeadX, recHeadY);
                ex26 = recHeadX[26]; ey26 = recHeadY[26];
            }
            else
            {
                ex26 = e.x + e.vx * 26f;
                ey26 = e.y + e.vy * 26f;
            }
            byte flg = (i < enIsBoss.Length && enIsBoss[i]) ? (byte)2 : (byte)0;
            ValNetFeat.AddEnemy(dst, e.x, e.y, ex26, ey26, e.hw, e.hh, flg);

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
                    float tx = enHistX[hBase + j - 1];
                    float ty = enHistY[hBase + j - 1];
                    if (tx < -900f) continue;
                    float thw = (kin.rawHx * sc) / ENEMY_BOX_DIV + 1f;
                    float thh = (kin.rawHy * sc) / ENEMY_BOX_DIV + 1f;
                    float tx26 = (26 > j && 26 - j <= 26) ? recHeadX[26 - j] : -9999f;
                    float ty26 = (26 > j && 26 - j <= 26) ? recHeadY[26 - j] : -9999f;
                    ValNetFeat.AddEnemy(dst, tx, ty, tx26, ty26, thw, thh, 3);
                }
            }
        }
        int seCap = nSoftEnemies < softEnemies.Length ? nSoftEnemies : softEnemies.Length;
        for (int i = 0; i < seCap; i++)
        {
            Enm e = softEnemies[i];
            ValNetFeat.AddEnemy(dst, e.x, e.y, e.x + e.vx * 26f, e.y + e.vy * 26f, e.hw, e.hh, 1);
        }

        if (lexLaser2 && nLzRaw > 0)
        {
            int nlzNow = LexLzGetNowBoxes(recLzNow, MAX_LASERS);
            for (int i = 0; i < nlzNow; i++)
            {
                LexLzBox b = recLzNow[i];
                ValNetFeat.AddLaserBox(dst, b.posx, b.posy, b.cos, b.sin, b.clx, b.sizeX, b.sizeY, 0.35f);
            }
            if (lzPrepK >= 8)
            {
                int[] ks = new int[] { 8, 16, 24 };
                for (int ki = 0; ki < 3; ki++)
                {
                    int k = ks[ki];
                    if (k > lzPrepK) break;
                    int off = lzKOff[k], cnt = lzKN[k];
                    for (int j = 0; j < cnt; j++)
                    {
                        LexLzBox b = lzBoxes[off + j];
                        ValNetFeat.AddLaserBox(dst, b.posx, b.posy, b.cos, b.sin, b.clx, b.sizeX, b.sizeY, 0.35f);
                    }
                }
            }
        }

        ValNetFeat.Finalize(dst, wVel);
    }
}

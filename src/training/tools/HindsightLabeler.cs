using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// ---------------------------------------------------------------------------------------
// HindsightLabeler.cs: High-speed multi-threaded 64-bit Bitboard Hindsight Reachability
// Ground-Truth Labeler for TREC v1 binary trajectory files.
//
// Compiles directly with C:\touhou\ValNetFeatures.cs so offline X tensors are bit-identical
// to online BotItems inference.
//
// Outputs (in <outDir>/<split>_*.bin + meta.bin):
//   X: uint8 [N, 12, 28, 24]  (ch 0..3,6..8,11 in [0,1]*255; ch 4,5,9,10 in (v+1)*127.5)
//   Y: uint8 [N,  3, 28, 24]  ([0,1]*255):
//        ch 0 = S_now60: fine 48x56 bitboard 60f survivability from t+0  -> t+60
//        ch 1 = S_fut60: fine 48x56 bitboard 60f survivability from t+26 -> t+86
//        ch 2 = A_fut60: 24x28 risk-sensitive Soft-Bellman openness from t+26 -> t+86
//   M: 32-byte metadata per sample (seed, stage, fs, spellIdx, px, py, bestDir, flags, minFutS, crisisDist)
// ---------------------------------------------------------------------------------------
class HindsightLabeler
{
    const int FW = 48;          // fine bitboard width (8px cells -> [0..384), playable cols 1..46)
    const int FH = 56;          // fine bitboard height (8px cells -> [0..448), playable rows 2..53)
    const float FCELL = 8f;
    const float FINV = 0.125f;
    const float PHALF = 0.825f;
    const float FINE_PAD = 3.5f; // realistic No-Focus 4px-step clearance margin (prevents optimistic TAS-only squeezes)

    // Playable bitmask per fine row: cols 1..46 => x in [8, 376), rows 2..53 => y in [16, 432)
    static readonly ulong PLAY_ROW_MASK = ((1UL << 46) - 1UL) << 1;

    struct RecBullet
    {
        public float x, y, vx, vy, hw, hh, vmul;
        public byte sp, bfl;
        public float x16, y16, x32, y32, x56, y56;
    }

    struct RecEnemy
    {
        public float x, y, x26, y26, vx, vy, hw, hh;
        public byte efl;
    }

    struct RecLzBox
    {
        public float posx, posy, cos, sin, clx, sizeX, sizeY;
    }

    struct RecFrame
    {
        public int stage, fs;
        public float px, py, moveMult;
        public ushort flags;
        public short spellIdx;
        public byte bestDir, useFocus, pv3Surv, pv3Viab;
        public RecBullet[] bullets;
        public RecEnemy[] enemies;
        public RecLzBox[] lzNow;
        public RecLzBox[] lzFut;
    }

    static List<RecFrame> LoadTrec(string path, out int seed, out int stride)
    {
        var frames = new List<RecFrame>(105000);
        seed = -1; stride = 2;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var bs = new BufferedStream(fs, 1 << 20))
        using (var br = new BinaryReader(bs))
        {
            if (fs.Length < 16) return frames;
            byte[] mag = br.ReadBytes(4);
            if (mag[0] != 'T' || mag[1] != 'R' || mag[2] != 'E' || mag[3] != 'C')
                throw new InvalidDataException("Bad TREC magic: " + path);
            int ver = br.ReadInt32();
            stride = br.ReadInt32();
            seed = br.ReadInt32();
            if (ver != 1) throw new InvalidDataException("Unsupported TREC version " + ver);

            while (bs.Position + 36 <= fs.Length)
            {
                RecFrame f = new RecFrame();
                f.stage = br.ReadInt32();
                f.fs = br.ReadInt32();
                f.px = br.ReadSingle();
                f.py = br.ReadSingle();
                int nb = br.ReadUInt16();
                int ne = br.ReadUInt16();
                int nlzNow = br.ReadUInt16();
                int nlzFut = br.ReadUInt16();
                f.flags = br.ReadUInt16();
                f.spellIdx = br.ReadInt16();
                f.bestDir = br.ReadByte();
                f.useFocus = br.ReadByte();
                f.pv3Surv = br.ReadByte();
                f.pv3Viab = br.ReadByte();
                f.moveMult = br.ReadSingle();

                f.bullets = nb > 0 ? new RecBullet[nb] : null;
                for (int i = 0; i < nb; i++)
                {
                    RecBullet b;
                    b.x = br.ReadInt16() / 16f;
                    b.y = br.ReadInt16() / 16f;
                    b.vx = br.ReadInt16() / 256f;
                    b.vy = br.ReadInt16() / 256f;
                    b.hw = br.ReadByte() / 8f;
                    b.hh = br.ReadByte() / 8f;
                    b.sp = br.ReadByte();
                    b.bfl = br.ReadByte();
                    b.vmul = (b.bfl >> 2) / 20f;
                    if ((b.bfl & 1) != 0)
                    {
                        b.x16 = br.ReadInt16() / 16f; b.y16 = br.ReadInt16() / 16f;
                        b.x32 = br.ReadInt16() / 16f; b.y32 = br.ReadInt16() / 16f;
                        b.x56 = br.ReadInt16() / 16f; b.y56 = br.ReadInt16() / 16f;
                    }
                    else
                    {
                        b.x16 = b.y16 = b.x32 = b.y32 = b.x56 = b.y56 = 0f;
                    }
                    f.bullets[i] = b;
                }

                f.enemies = ne > 0 ? new RecEnemy[ne] : null;
                for (int i = 0; i < ne; i++)
                {
                    RecEnemy e;
                    e.x = br.ReadInt16() / 16f;
                    e.y = br.ReadInt16() / 16f;
                    short x26s = br.ReadInt16();
                    short y26s = br.ReadInt16();
                    e.x26 = x26s <= -31000 ? -9999f : x26s / 16f;
                    e.y26 = y26s <= -31000 ? -9999f : y26s / 16f;
                    e.vx = br.ReadInt16() / 256f;
                    e.vy = br.ReadInt16() / 256f;
                    e.hw = br.ReadByte() / 4f;
                    e.hh = br.ReadByte() / 4f;
                    e.efl = br.ReadByte();
                    br.ReadByte();
                    f.enemies[i] = e;
                }

                f.lzNow = nlzNow > 0 ? new RecLzBox[nlzNow] : null;
                for (int i = 0; i < nlzNow; i++)
                {
                    RecLzBox b;
                    b.posx = br.ReadSingle(); b.posy = br.ReadSingle();
                    b.cos = br.ReadSingle(); b.sin = br.ReadSingle();
                    b.clx = br.ReadSingle(); b.sizeX = br.ReadSingle(); b.sizeY = br.ReadSingle();
                    f.lzNow[i] = b;
                }

                f.lzFut = nlzFut > 0 ? new RecLzBox[nlzFut] : null;
                for (int i = 0; i < nlzFut; i++)
                {
                    RecLzBox b;
                    b.posx = br.ReadSingle(); b.posy = br.ReadSingle();
                    b.cos = br.ReadSingle(); b.sin = br.ReadSingle();
                    b.clx = br.ReadSingle(); b.sizeX = br.ReadSingle(); b.sizeY = br.ReadSingle();
                    f.lzFut[i] = b;
                }

                frames.Add(f);
            }
        }
        return frames;
    }

    // Build 48x56 free-space bitboard for a single realized frame.
    // Bit cx of row cy is 1 iff cell center (8*cx+4, 8*cy+4) is inside playfield and collision-free.
    static void BuildFreeBitboard(ref RecFrame f, ulong[] dst, int dstOff)
    {
        dst[dstOff + 0] = 0UL;
        dst[dstOff + 1] = 0UL;
        for (int cy = 2; cy <= 53; cy++) dst[dstOff + cy] = PLAY_ROW_MASK;
        dst[dstOff + 54] = 0UL;
        dst[dstOff + 55] = 0UL;

        // 1. Live lethal bullets (sp == 0), swept across both sub-frames k=0 and k=+1
        //    within the stride-2 window so fast bullets can never tunnel across an 8px cell!
        if (f.bullets != null)
        {
            for (int i = 0; i < f.bullets.Length; i++)
            {
                RecBullet b = f.bullets[i];
                if (b.sp > 1) continue;
                float hx = b.hw + PHALF + FINE_PAD;
                float hy = b.hh + PHALF + FINE_PAD;
                int subStart = (b.sp == 0) ? 0 : 1;
                for (int sub = subStart; sub <= 1; sub++)
                {
                    float bx = sub == 0 ? b.x : (b.x + b.vx);
                    float by = sub == 0 ? b.y : (b.y + b.vy);
                    int x0 = (int)Math.Ceiling((bx - hx - 4f) * FINV);
                    int x1 = (int)Math.Floor((bx + hx - 4f) * FINV);
                    int y0 = (int)Math.Ceiling((by - hy - 4f) * FINV);
                    int y1 = (int)Math.Floor((by + hy - 4f) * FINV);
                    if (x1 < 1 || x0 > 46 || y1 < 2 || y0 > 53) continue;
                    if (x0 < 1) x0 = 1; if (x1 > 46) x1 = 46;
                    if (y0 < 2) y0 = 2; if (y1 > 53) y1 = 53;
                    int wBits = x1 - x0 + 1;
                    ulong killMask = ((1UL << wBits) - 1UL) << x0;
                    ulong keepMask = ~killMask;
                    for (int cy = y0; cy <= y1; cy++) dst[dstOff + cy] &= keepMask;
                }
            }
        }

        // 2. Lethal enemies, bosses, and afterimage trail nodes (efl != 1)
        if (f.enemies != null)
        {
            for (int i = 0; i < f.enemies.Length; i++)
            {
                RecEnemy e = f.enemies[i];
                if (e.efl == 1) continue;
                float hx = e.hw + PHALF + FINE_PAD;
                float hy = e.hh + PHALF + FINE_PAD;
                int x0 = (int)Math.Ceiling((e.x - hx - 4f) * FINV);
                int x1 = (int)Math.Floor((e.x + hx - 4f) * FINV);
                int y0 = (int)Math.Ceiling((e.y - hy - 4f) * FINV);
                int y1 = (int)Math.Floor((e.y + hy - 4f) * FINV);
                if (x1 < 1 || x0 > 46 || y1 < 2 || y0 > 53) continue;
                if (x0 < 1) x0 = 1; if (x1 > 46) x1 = 46;
                if (y0 < 2) y0 = 2; if (y1 > 53) y1 = 53;
                int wBits = x1 - x0 + 1;
                ulong killMask = ((1UL << wBits) - 1UL) << x0;
                ulong keepMask = ~killMask;
                for (int cy = y0; cy <= y1; cy++) dst[dstOff + cy] &= keepMask;
            }
        }

        // 3. Active rotated laser boxes at current frame (k=0)
        if (f.lzNow != null)
        {
            for (int i = 0; i < f.lzNow.Length; i++)
            {
                RecLzBox b = f.lzNow[i];
                float hx = b.sizeX * 0.5f + PHALF + FINE_PAD;
                float hy = b.sizeY * 0.5f + PHALF + FINE_PAD;
                float bcx = b.posx + b.cos * b.clx;
                float bcy = b.posy + b.sin * b.clx;
                float ac = Math.Abs(b.cos), as_ = Math.Abs(b.sin);
                float extX = ac * hx + as_ * hy;
                float extY = as_ * hx + ac * hy;
                int x0 = (int)Math.Floor((bcx - extX) * FINV);
                int x1 = (int)Math.Ceiling((bcx + extX) * FINV);
                int y0 = (int)Math.Floor((bcy - extY) * FINV);
                int y1 = (int)Math.Ceiling((bcy + extY) * FINV);
                if (x1 < 1 || x0 > 46 || y1 < 2 || y0 > 53) continue;
                if (x0 < 1) x0 = 1; if (x1 > 46) x1 = 46;
                if (y0 < 2) y0 = 2; if (y1 > 53) y1 = 53;
                for (int cy = y0; cy <= y1; cy++)
                {
                    float py = cy * FCELL + 4f;
                    float dy = py - b.posy;
                    ulong row = dst[dstOff + cy];
                    if (row == 0UL) continue;
                    for (int cx = x0; cx <= x1; cx++)
                    {
                        if ((row & (1UL << cx)) == 0UL) continue;
                        float px = cx * FCELL + 4f;
                        float dx = px - b.posx;
                        float u = Math.Abs(b.cos * dx + b.sin * dy - b.clx);
                        float v = Math.Abs(b.cos * dy - b.sin * dx);
                        if (u <= hx && v <= hy) row &= ~(1UL << cx);
                    }
                    dst[dstOff + cy] = row;
                }
            }
        }
    }

    // Backward bitboard DP over steps [startIdx .. endIdx] (inclusive, stride=2 frames per step).
    // Alternates 5-point (Manhattan) and 9-point (Chebyshev) dilation to match TH07's octagon
    // (4.0 px/f cardinal, 2.828 px/f diagonal => over 4 frames: 16px cardinal, 11.3px diagonal).
    // Optionally saves intermediate alive bitboards at every step in histOut (length (steps+1)*FH).
    static void BackwardBitboardDP(ulong[] freeAll, int startIdx, int endIdx,
                                   ulong[] cur, ulong[] prev, ulong[] histOut)
    {
        int steps = endIdx - startIdx;
        int endOff = endIdx * FH;
        for (int r = 0; r < FH; r++) cur[r] = freeAll[endOff + r];
        if (histOut != null)
            Array.Copy(cur, 0, histOut, steps * FH, FH);

        for (int s = steps - 1; s >= 0; s--)
        {
            int fOff = (startIdx + s) * FH;
            bool diagStep = (s & 1) == 0;
            for (int r = 2; r <= 53; r++)
            {
                ulong mid = cur[r];
                ulong up = cur[r - 1];
                ulong dn = cur[r + 1];
                ulong dil;
                if (diagStep)
                {
                    ulong h = mid | (mid << 1) | (mid >> 1);
                    ulong hu = up | (up << 1) | (up >> 1);
                    ulong hd = dn | (dn << 1) | (dn >> 1);
                    dil = h | hu | hd;
                }
                else
                {
                    dil = mid | (mid << 1) | (mid >> 1) | up | dn;
                }
                prev[r] = freeAll[fOff + r] & dil;
            }
            prev[0] = 0UL; prev[1] = 0UL; prev[54] = 0UL; prev[55] = 0UL;
            // swap cur <-> prev via copy
            Array.Copy(prev, 0, cur, 0, FH);
            if (histOut != null)
                Array.Copy(cur, 0, histOut, s * FH, FH);
        }
    }

    static void DownsampleBitboard2x2(ulong[] bb, int bbOff, float[] dst24x28)
    {
        for (int gy = 0; gy < ValNetFeat.H; gy++)
        {
            ulong r0 = bb[bbOff + gy * 2];
            ulong r1 = bb[bbOff + gy * 2 + 1];
            int rowOff = gy * ValNetFeat.W;
            for (int gx = 0; gx < ValNetFeat.W; gx++)
            {
                int b0 = gx * 2;
                int cnt = (int)((r0 >> b0) & 1UL) + (int)((r0 >> (b0 + 1)) & 1UL)
                        + (int)((r1 >> b0) & 1UL) + (int)((r1 >> (b0 + 1)) & 1UL);
                dst24x28[rowOff + gx] = cnt * 0.25f;
            }
        }
    }

    // Risk-Sensitive Soft-Bellman Openness DP on 24x28 grid over exact 4-frame stride.
    // nSteps2f is the number of 2-frame slices (e.g. 60 for 120 game frames -> 30 four-frame steps).
    static void BackwardSoftOpenness(ulong[] freeAll, int startIdx, int nSteps2f, ulong[] histAlive,
                                     float[] vCur, float[] vNxt, float[] freeFrac)
    {
        // Initialize at end slice
        DownsampleBitboard2x2(histAlive, nSteps2f * FH, vCur);

        // Exact 4-frame steps: s = nSteps2f-2, nSteps2f-4, ..., 0 (16 px / 4 frames = 4.0 px/f exact!)
        for (int s = nSteps2f - 2; s >= 0; s -= 2)
        {
            int fOff0 = (startIdx + s) * FH;
            int fOff1 = (startIdx + s + 1) * FH;
            int aOff = s * FH;
            for (int gy = 0; gy < ValNetFeat.H; gy++)
            {
                ulong fr0a = freeAll[fOff0 + gy * 2] & freeAll[fOff1 + gy * 2];
                ulong fr0b = freeAll[fOff0 + gy * 2 + 1] & freeAll[fOff1 + gy * 2 + 1];
                ulong al0 = histAlive[aOff + gy * 2];
                ulong al1 = histAlive[aOff + gy * 2 + 1];
                int ro = gy * ValNetFeat.W;
                for (int gx = 0; gx < ValNetFeat.W; gx++)
                {
                    int b0 = gx * 2;
                    int alCnt = (int)((al0 >> b0) & 1UL) + (int)((al0 >> (b0 + 1)) & 1UL)
                              + (int)((al1 >> b0) & 1UL) + (int)((al1 >> (b0 + 1)) & 1UL);
                    if (alCnt == 0) { freeFrac[ro + gx] = 0f; continue; }
                    int frCnt = (int)((fr0a >> b0) & 1UL) + (int)((fr0a >> (b0 + 1)) & 1UL)
                              + (int)((fr0b >> b0) & 1UL) + (int)((fr0b >> (b0 + 1)) & 1UL);
                    float fBase = (frCnt > 0 ? frCnt : alCnt) * 0.25f;
                    freeFrac[ro + gx] = 0.5f * fBase + 0.5f * (alCnt * 0.25f);
                }
            }

            // 3x3 Risk-Sensitive Soft-Bellman backup: 0.78 * max + 0.22 * mean (out-of-bounds = 0)
            // Slightly higher max weight (0.78 vs 0.72) over 30 steps keeps open corridors bright
            // while crushing wall-traps and narrow bottlenecks across the full 120-frame horizon.
            for (int gy = 0; gy < ValNetFeat.H; gy++)
            {
                int ro = gy * ValNetFeat.W;
                for (int gx = 0; gx < ValNetFeat.W; gx++)
                {
                    float ff = freeFrac[ro + gx];
                    if (ff <= 0f) { vNxt[ro + gx] = 0f; continue; }
                    float vmax = 0f, vsum = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = gy + dy;
                        if (ny < 0 || ny >= ValNetFeat.H) continue;
                        int nro = ny * ValNetFeat.W;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = gx + dx;
                            if (nx < 0 || nx >= ValNetFeat.W) continue;
                            float vv = vCur[nro + nx];
                            if (vv > vmax) vmax = vv;
                            vsum += vv;
                        }
                    }
                    float vmean = vsum * (1f / 9f);
                    vNxt[ro + gx] = ff * (0.78f * vmax + 0.22f * vmean);
                }
            }
            Array.Copy(vNxt, 0, vCur, 0, ValNetFeat.AREA);
        }
    }

    static void BuildInputFromRec(ref RecFrame f, float[] dst, float[] wVel)
    {
        ValNetFeat.BeginFrame(dst, wVel);
        if (f.bullets != null)
        {
            for (int i = 0; i < f.bullets.Length; i++)
            {
                RecBullet b = f.bullets[i];
                float x16, y16, x32, y32, x56, y56;
                if ((b.bfl & 1) != 0)
                {
                    x16 = b.x16; y16 = b.y16; x32 = b.x32; y32 = b.y32; x56 = b.x56; y56 = b.y56;
                }
                else
                {
                    ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, b.sp, 16, out x16, out y16);
                    ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, b.sp, 32, out x32, out y32);
                    ValNetFeat.PredictLinearBullet(b.x, b.y, b.vx, b.vy, b.vmul, b.sp, 56, out x56, out y56);
                }
                ValNetFeat.AddBullet(dst, wVel, b.x, b.y, x16, y16, x32, y32, x56, y56, b.vx, b.vy, b.hw, b.hh, b.sp);
            }
        }
        if (f.enemies != null)
        {
            for (int i = 0; i < f.enemies.Length; i++)
            {
                RecEnemy e = f.enemies[i];
                ValNetFeat.AddEnemy(dst, e.x, e.y, e.x26, e.y26, e.hw, e.hh, e.efl);
            }
        }
        if (f.lzNow != null)
        {
            for (int i = 0; i < f.lzNow.Length; i++)
            {
                RecLzBox b = f.lzNow[i];
                ValNetFeat.AddLaserBox(dst, b.posx, b.posy, b.cos, b.sin, b.clx, b.sizeX, b.sizeY, 0.35f);
            }
        }
        if (f.lzFut != null)
        {
            for (int i = 0; i < f.lzFut.Length; i++)
            {
                RecLzBox b = f.lzFut[i];
                ValNetFeat.AddLaserBox(dst, b.posx, b.posy, b.cos, b.sin, b.clx, b.sizeX, b.sizeY, 0.35f);
            }
        }
        ValNetFeat.Finalize(dst, wVel);
    }

    static byte Q01(float v)
    {
        if (v <= 0f) return 0;
        if (v >= 1f) return 255;
        return (byte)(v * 255f + 0.5f);
    }

    static byte Q11(float v)
    {
        float u = (v + 1f) * 127.5f;
        if (u <= 0f) return 0;
        if (u >= 255f) return 255;
        return (byte)(u + 0.5f);
    }

    static void QuantizeX(float[] src, byte[] dst, int dstOff)
    {
        for (int c = 0; c < ValNetFeat.C; c++)
        {
            int so = c * ValNetFeat.AREA;
            int doff = dstOff + so;
            bool signed = (c == 4 || c == 5 || c == 9 || c == 10);
            if (signed)
            {
                for (int i = 0; i < ValNetFeat.AREA; i++) dst[doff + i] = Q11(src[so + i]);
            }
            else
            {
                for (int i = 0; i < ValNetFeat.AREA; i++) dst[doff + i] = Q01(src[so + i]);
            }
        }
    }

    static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("Usage: HindsightLabeler.exe <outPrefix> <maxPerFile> <trec1> [trec2 ...]");
            return 1;
        }
        string outPrefix = args[0];
        int maxPerFile = int.Parse(args[1]);
        string outDir = Path.GetDirectoryName(outPrefix);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        var swAll = Stopwatch.StartNew();
        long totalSamples = 0;
        long totalCrisis = 0;
        double sumSNow = 0, sumSFut = 0, sumAFut = 0;

        using (var fsX = new BufferedStream(new FileStream(outPrefix + "_X.u8", FileMode.Create, FileAccess.Write), 1 << 20))
        using (var fsY = new BufferedStream(new FileStream(outPrefix + "_Y.u8", FileMode.Create, FileAccess.Write), 1 << 20))
        using (var fsM = new BufferedStream(new FileStream(outPrefix + "_M.bin", FileMode.Create, FileAccess.Write), 1 << 18))
        using (var bwM = new BinaryWriter(fsM))
        {
            for (int ai = 2; ai < args.Length; ai++)
            {
                string path = args[ai];
                var swF = Stopwatch.StartNew();
                int seed, stride;
                var frames = LoadTrec(path, out seed, out stride);
                int n = frames.Count;
                if (n < 50 || stride != 2)
                {
                    Console.WriteLine("SKIP {0} n={1} stride={2}", Path.GetFileName(path), n, stride);
                    continue;
                }

                // 1. De-duplicate forced crisis frames that share identical (stage, fs) with a regular frame
                //    by keeping only regular stride-2 frames on a clean timeline, while recording crisis timestamps!
                var timeline = new List<RecFrame>(n);
                var crisisFs = new List<long>(); // key = (stage << 24) | fs
                for (int i = 0; i < n; i++)
                {
                    RecFrame f = frames[i];
                    if ((f.flags & (1 | 2 | 4 | 256)) != 0)
                        crisisFs.Add(((long)f.stage << 24) | (uint)f.fs);
                    if ((f.fs & 1) != 0) continue; // keep strictly even fs for exact stride-2 timeline
                    if (timeline.Count > 0 && timeline[timeline.Count - 1].stage == f.stage && timeline[timeline.Count - 1].fs == f.fs)
                        continue;
                    timeline.Add(f);
                }
                int T = timeline.Count;
                if (T < 50) continue;
                var tlArr = timeline.ToArray();

                // 2. Parallel build of realized 48x56 free bitboards for EVERY frame in timeline
                ulong[] freeAll = new ulong[(long)T * FH];
                Parallel.For(0, T, i => BuildFreeBitboard(ref tlArr[i], freeAll, i * FH));

                // 3. Identify valid query frames (contiguous 43 steps = 86 game frames ahead in same stage)
                //    and tag distance to nearest crisis event (within 140 game frames before bomb/death).
                var crisisSet = new Dictionary<int, List<int>>();
                foreach (long k in crisisFs)
                {
                    int stg = (int)(k >> 24);
                    int cfs = (int)(k & 0xFFFFFF);
                    List<int> lst;
                    if (!crisisSet.TryGetValue(stg, out lst)) { lst = new List<int>(); crisisSet[stg] = lst; }
                    lst.Add(cfs);
                }

                var candCrisis = new List<int>();
                var candHard = new List<int>();
                var candNorm = new List<int>();
                short[] crisisDist = new short[T];
                for (int i = 0; i < T; i++) crisisDist[i] = 9999;

                // Need 73 stride-2 steps = 146 game frames ahead (t+26 -> t+146 = 120f long horizon!)
                for (int i = 0; i + 73 < T; i++)
                {
                    RecFrame f0 = tlArr[i];
                    RecFrame fEnd = tlArr[i + 73];
                    if (f0.stage != fEnd.stage) continue;
                    int dfs = fEnd.fs - f0.fs;
                    if (dfs < 144 || dfs > 148) continue;
                    int nb = f0.bullets != null ? f0.bullets.Length : 0;
                    int nlz = f0.lzNow != null ? f0.lzNow.Length : 0;
                    int ne = f0.enemies != null ? f0.enemies.Length : 0;
                    if (nb == 0 && nlz == 0 && ne == 0) continue;
                    if (nb < 6 && nlz == 0) continue; // skip nearly empty transition frames

                    int cDist = 9999;
                    List<int> clst;
                    if (crisisSet.TryGetValue(f0.stage, out clst))
                    {
                        for (int ci = 0; ci < clst.Count; ci++)
                        {
                            int d = clst[ci] - f0.fs;
                            if (d >= 0 && d <= 160 && d < cDist) cDist = d;
                        }
                    }
                    crisisDist[i] = (short)cDist;

                    if (cDist <= 160)
                    {
                        candCrisis.Add(i);
                    }
                    else if (nlz > 0 || nb >= 110 || (f0.flags & 16) != 0) // lasers, dense bullets, or boss
                    {
                        candHard.Add(i);
                    }
                    else
                    {
                        candNorm.Add(i);
                    }
                }

                // Stratified selection: keep ALL crisis frames (up to 35% budget), ~65% hard/boss/laser, ~35% normal
                var selected = new List<int>(maxPerFile);
                int crisisCap = Math.Min(candCrisis.Count, (int)(maxPerFile * 0.35));
                if (crisisCap > 0)
                {
                    double step = (double)candCrisis.Count / crisisCap;
                    for (int k = 0; k < crisisCap; k++) selected.Add(candCrisis[(int)(k * step)]);
                }
                int rem = maxPerFile - selected.Count;
                int hardTarget = Math.Min(candHard.Count, (int)(rem * 0.72));
                int normTarget = Math.Min(candNorm.Count, rem - hardTarget);
                if (hardTarget + normTarget < rem)
                {
                    if (candHard.Count > hardTarget) hardTarget = Math.Min(candHard.Count, rem - normTarget);
                    else if (candNorm.Count > normTarget) normTarget = Math.Min(candNorm.Count, rem - hardTarget);
                }
                if (hardTarget > 0)
                {
                    double step = (double)candHard.Count / hardTarget;
                    for (int k = 0; k < hardTarget; k++) selected.Add(candHard[(int)(k * step)]);
                }
                if (normTarget > 0)
                {
                    double step = (double)candNorm.Count / normTarget;
                    for (int k = 0; k < normTarget; k++) selected.Add(candNorm[(int)(k * step)]);
                }
                selected.Sort();

                int M = selected.Count;
                if (M == 0) continue;

                byte[] outX = new byte[(long)M * ValNetFeat.IN_LEN];
                byte[] outY = new byte[(long)M * 3 * ValNetFeat.AREA];
                float[] outMinFutS = new float[M];
                double[] locSumNow = new double[M];
                double[] locSumFut = new double[M];
                double[] locSumAFut = new double[M];

                // 4. Parallel Hindsight DP + ValNetFeat tensor generation across all CPU cores!
                Parallel.For(0, M, () => new ThreadScratch(), (si, state, sc) =>
                {
                    int idx = selected[si];
                    BuildInputFromRec(ref tlArr[idx], sc.inF, sc.wVel);
                    QuantizeX(sc.inF, outX, si * ValNetFeat.IN_LEN);

                    // Y[0]: S_fut60  (t+26 -> t+86  = idx+13 .. idx+43, 60f medium-horizon survivability)
                    BackwardBitboardDP(freeAll, idx + 13, idx + 43, sc.bbCur, sc.bbPrev, null);
                    DownsampleBitboard2x2(sc.bbCur, 0, sc.yNow);

                    // Y[1]: S_fut120 (t+26 -> t+146 = idx+13 .. idx+73, 120f LONG-horizon survivability!)
                    BackwardBitboardDP(freeAll, idx + 13, idx + 73, sc.bbCur, sc.bbPrev, sc.bbHist);
                    DownsampleBitboard2x2(sc.bbCur, 0, sc.yFut);

                    // Y[2]: A_fut120 (24x28 Risk-Sensitive Soft-Bellman Openness over full 120f t+26 -> t+146)
                    BackwardSoftOpenness(freeAll, idx + 13, 60, sc.bbHist, sc.vCur, sc.vNxt, sc.vFree);

                    int yOff = si * 3 * ValNetFeat.AREA;
                    double s0 = 0, s1 = 0, s2 = 0;
                    float minFut = 1f;
                    for (int i = 0; i < ValNetFeat.AREA; i++)
                    {
                        float v0 = sc.yNow[i], v1 = sc.yFut[i], v2 = sc.vCur[i];
                        outY[yOff + i] = Q01(v0);
                        outY[yOff + ValNetFeat.AREA + i] = Q01(v1);
                        outY[yOff + 2 * ValNetFeat.AREA + i] = Q01(v2);
                        int gy = i / ValNetFeat.W, gx = i % ValNetFeat.W;
                        if (gx >= 1 && gx <= 22 && gy >= 1 && gy <= 26)
                        {
                            s0 += v0; s1 += v1; s2 += v2;
                            if (v1 < minFut) minFut = v1;
                        }
                    }
                    const double invPlay = 1.0 / (22.0 * 26.0);
                    locSumNow[si] = s0 * invPlay;
                    locSumFut[si] = s1 * invPlay;
                    locSumAFut[si] = s2 * invPlay;
                    outMinFutS[si] = minFut;
                    return sc;
                }, _ => { });

                // Write contiguous buffers to disk
                fsX.Write(outX, 0, outX.Length);
                fsY.Write(outY, 0, outY.Length);
                for (int si = 0; si < M; si++)
                {
                    int idx = selected[si];
                    RecFrame f = tlArr[idx];
                    bwM.Write(seed);
                    bwM.Write(f.stage);
                    bwM.Write(f.fs);
                    bwM.Write(f.px);
                    bwM.Write(f.py);
                    bwM.Write(f.spellIdx);
                    bwM.Write(f.flags);
                    bwM.Write(f.bestDir);
                    bwM.Write(f.pv3Surv);
                    bwM.Write(f.pv3Viab);
                    bwM.Write((byte)(crisisDist[idx] <= 160 ? 1 : 0));
                    bwM.Write((short)crisisDist[idx]);
                    bwM.Write((short)(outMinFutS[si] * 1000f));
                    sumSNow += locSumNow[si];
                    sumSFut += locSumFut[si];
                    sumAFut += locSumAFut[si];
                }
                totalSamples += M;
                totalCrisis += crisisCap;
                Console.WriteLine("  [{0}/{1}] {2} seed={3} tl={4} sel={5} (crisis={6} hard={7} norm={8}) meanS_now={9:F3} S_fut={10:F3} A_fut={11:F3} in {12:F1}s",
                    ai - 1, args.Length - 2, Path.GetFileName(path), seed, T, M, crisisCap, hardTarget, normTarget,
                    Avg(locSumNow), Avg(locSumFut), Avg(locSumAFut), swF.Elapsed.TotalSeconds);
            }
        }

        // Write summary JSON-like meta header
        string metaTxt = string.Format(
            "samples={0}\ncrisis={1}\nC_in={2}\nC_out=3\nH={3}\nW={4}\nmeanS_now={5:F4}\nmeanS_fut={6:F4}\nmeanA_fut={7:F4}\nwallSec={8:F1}\n",
            totalSamples, totalCrisis, ValNetFeat.C, ValNetFeat.H, ValNetFeat.W,
            totalSamples > 0 ? sumSNow / totalSamples : 0,
            totalSamples > 0 ? sumSFut / totalSamples : 0,
            totalSamples > 0 ? sumAFut / totalSamples : 0,
            swAll.Elapsed.TotalSeconds);
        File.WriteAllText(outPrefix + "_info.txt", metaTxt);
        Console.WriteLine("LABEL_DONE totalSamples={0} crisis={1} meanS_now={2:F3} meanS_fut={3:F3} meanA_fut={4:F3} wall={5:F1}s",
            totalSamples, totalCrisis,
            totalSamples > 0 ? sumSNow / totalSamples : 0,
            totalSamples > 0 ? sumSFut / totalSamples : 0,
            totalSamples > 0 ? sumAFut / totalSamples : 0,
            swAll.Elapsed.TotalSeconds);
        return 0;
    }

    static double Avg(double[] a)
    {
        if (a.Length == 0) return 0;
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i];
        return s / a.Length;
    }

    class ThreadScratch
    {
        public float[] inF = new float[ValNetFeat.IN_LEN];
        public float[] wVel = new float[ValNetFeat.AREA];
        public ulong[] bbCur = new ulong[FH];
        public ulong[] bbPrev = new ulong[FH];
        public ulong[] bbHist = new ulong[61 * FH];
        public float[] yNow = new float[ValNetFeat.AREA];
        public float[] yFut = new float[ValNetFeat.AREA];
        public float[] vCur = new float[ValNetFeat.AREA];
        public float[] vNxt = new float[ValNetFeat.AREA];
        public float[] vFree = new float[ValNetFeat.AREA];
    }
}

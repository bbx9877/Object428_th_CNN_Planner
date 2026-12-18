using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

// ---------------------------------------------------------------------------------------
// HindsightLabeler_Basin.cs: Exact Forward-Reachable Viability Basin Volume Labeler.
//
// Solves the fundamental flaw of binary backward reachability (which gives S=1.0 to a
// doomed 15-cell corner pocket as long as 1 pixel survives):
// For EVERY playable 16x16 cell (gx, gy) at t+26, we forward-propagate a 48x56 64-bit
// bitboard through the REALIZED future frames (t+26 -> t+86 -> t+116) using exact
// alternating 5-pt / 9-pt octagon dilation, and measure the EXACT connected safe basin
// volume (PopCount of reachable alive fine cells):
//   ch 0 = V_basin60 : sqrt(PopCount(Reach(t+26->t+86) & BackAlive(t+86->t+116)) / 1100)
//   ch 1 = V_basin90 : sqrt(PopCount(Reach(t+26->t+116)) / 1400)
//   ch 2 = S_basin90 : min(1, PopCount(Reach(t+26->t+116)) / 24.0) (anti-tiny-pocket survival)
// ---------------------------------------------------------------------------------------
class HindsightLabelerBasin
{
    const int FW = 48;
    const int FH = 56;
    const float FCELL = 8f;
    const float FINV = 0.125f;
    const float PHALF = 0.825f;
    const float FINE_PAD = 3.5f;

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

    static int PopCount64(ulong x)
    {
        x = x - ((x >> 1) & 0x5555555555555555UL);
        x = (x & 0x3333333333333333UL) + ((x >> 2) & 0x3333333333333333UL);
        return (int)((((x + (x >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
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

    static void BuildFreeBitboard(ref RecFrame f, ulong[] dst, int dstOff)
    {
        dst[dstOff + 0] = 0UL;
        dst[dstOff + 1] = 0UL;
        for (int cy = 2; cy <= 53; cy++) dst[dstOff + cy] = PLAY_ROW_MASK;
        dst[dstOff + 54] = 0UL;
        dst[dstOff + 55] = 0UL;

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
                    ulong keepMask = ~(((1UL << wBits) - 1UL) << x0);
                    for (int cy = y0; cy <= y1; cy++) dst[dstOff + cy] &= keepMask;
                }
            }
        }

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
                ulong keepMask = ~(((1UL << wBits) - 1UL) << x0);
                for (int cy = y0; cy <= y1; cy++) dst[dstOff + cy] &= keepMask;
            }
        }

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

    static void BackwardAliveMask(ulong[] freeAll, int startIdx, int endIdx, ulong[] cur, ulong[] prev)
    {
        int endOff = endIdx * FH;
        for (int r = 0; r < FH; r++) cur[r] = freeAll[endOff + r];
        for (int s = endIdx - 1; s >= startIdx; s--)
        {
            int fOff = s * FH;
            bool diagStep = ((s - startIdx) & 1) == 0;
            for (int r = 2; r <= 53; r++)
            {
                ulong mid = cur[r], up = cur[r - 1], dn = cur[r + 1];
                ulong dil = diagStep
                    ? ((mid | (mid << 1) | (mid >> 1)) | (up | (up << 1) | (up >> 1)) | (dn | (dn << 1) | (dn >> 1)))
                    : (mid | (mid << 1) | (mid >> 1) | up | dn);
                prev[r] = freeAll[fOff + r] & dil;
            }
            prev[0] = 0UL; prev[1] = 0UL; prev[54] = 0UL; prev[55] = 0UL;
            Array.Copy(prev, 0, cur, 0, FH);
        }
    }

    // Forward-propagate from one 16x16 coarse cell (gx, gy) at startIdx (t+26) across 45 steps
    // (90 frames: t+26 -> t+116), measuring connected safe basin size at step 30 (60f, intersected
    // with backAlive60->90 so dead-end cells don't count!) and step 45 (90f).
    static void ComputeForwardBasinForCell(ulong[] freeAll, int startIdx, ulong[] backAliveAt60,
                                           int gx, int gy, ulong[] cur, ulong[] nxt,
                                           out int bits36, out int bits60, out int bits90)
    {
        int r0 = gy * 2;
        int r1 = r0 + 1;
        ulong colMask = 3UL << (gx * 2);
        int fOff0 = startIdx * FH;
        ulong m0 = freeAll[fOff0 + r0] & colMask;
        ulong m1 = freeAll[fOff0 + r1] & colMask;
        if ((m0 | m1) == 0UL)
        {
            bits36 = 0; bits60 = 0; bits90 = 0;
            return;
        }
        Array.Clear(cur, 0, FH);
        cur[r0] = m0;
        cur[r1] = m1;
        int loR = r0 > 2 ? r0 : 2;
        int hiR = r1 < 53 ? r1 : 53;

        bits36 = 0;
        bits60 = 0;
        bits90 = 0;
        for (int s = 1; s <= 45; s++)
        {
            int fOff = (startIdx + s) * FH;
            bool diagStep = ((s - 1) & 1) == 0;
            int nLo = loR > 2 ? loR - 1 : 2;
            int nHi = hiR < 53 ? hiR + 1 : 53;
            int newLo = 54, newHi = 1;

            nxt[nLo - 1] = 0UL;
            nxt[nHi + 1] = 0UL;
            for (int r = nLo; r <= nHi; r++)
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
                ulong v = freeAll[fOff + r] & dil;
                nxt[r] = v;
                if (v != 0UL)
                {
                    if (r < newLo) newLo = r;
                    if (r > newHi) newHi = r;
                }
            }
            if (newLo > newHi) return;
            for (int r = nLo - 1; r <= nHi + 1; r++) cur[r] = nxt[r];
            loR = newLo; hiR = newHi;

            if (s == 18)
            {
                int cnt = 0;
                for (int r = loR; r <= hiR; r++) cnt += PopCount64(cur[r]);
                bits36 = cnt;
            }
            else if (s == 30)
            {
                int cnt = 0;
                for (int r = loR; r <= hiR; r++)
                    cnt += PopCount64(cur[r] & backAliveAt60[r]);
                bits60 = cnt;
            }
            else if (s == 45)
            {
                int cnt = 0;
                for (int r = loR; r <= hiR; r++)
                    cnt += PopCount64(cur[r]);
                bits90 = cnt;
            }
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
            if (signed) { for (int i = 0; i < ValNetFeat.AREA; i++) dst[doff + i] = Q11(src[so + i]); }
            else { for (int i = 0; i < ValNetFeat.AREA; i++) dst[doff + i] = Q01(src[so + i]); }
        }
    }

    static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.WriteLine("Usage: HindsightLabeler_Basin.exe <outPrefix> <maxPerFile> <trec1> [trec2 ...]");
            return 1;
        }
        string outPrefix = args[0];
        int maxPerFile = int.Parse(args[1]);
        string outDir = Path.GetDirectoryName(outPrefix);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        var swAll = Stopwatch.StartNew();
        long totalSamples = 0, totalCrisis = 0;
        double sumB60 = 0, sumB90 = 0, sumS90 = 0;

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
                if (n < 70 || stride != 2) continue;

                var timeline = new List<RecFrame>(n);
                var crisisFs = new List<long>();
                for (int i = 0; i < n; i++)
                {
                    RecFrame f = frames[i];
                    if ((f.flags & (1 | 2 | 4 | 256)) != 0)
                        crisisFs.Add(((long)f.stage << 24) | (uint)f.fs);
                    if ((f.fs & 1) != 0) continue;
                    if (timeline.Count > 0 && timeline[timeline.Count - 1].stage == f.stage && timeline[timeline.Count - 1].fs == f.fs)
                        continue;
                    timeline.Add(f);
                }
                int T = timeline.Count;
                if (T < 70) continue;
                var tlArr = timeline.ToArray();

                ulong[] freeAll = new ulong[(long)T * FH];
                Parallel.For(0, T, i => BuildFreeBitboard(ref tlArr[i], freeAll, i * FH));

                var crisisSet = new Dictionary<int, List<int>>();
                foreach (long k in crisisFs)
                {
                    int stg = (int)(k >> 24), cfs = (int)(k & 0xFFFFFF);
                    List<int> lst;
                    if (!crisisSet.TryGetValue(stg, out lst)) { lst = new List<int>(); crisisSet[stg] = lst; }
                    lst.Add(cfs);
                }

                var candCrisis = new List<int>();
                var candHard = new List<int>();
                var candNorm = new List<int>();
                short[] crisisDist = new short[T];
                for (int i = 0; i < T; i++) crisisDist[i] = 9999;

                // Need 58 stride-2 steps ahead = 116 game frames (t+26 -> t+116 = 90f forward basin!)
                for (int i = 0; i + 58 < T; i++)
                {
                    RecFrame f0 = tlArr[i];
                    RecFrame fEnd = tlArr[i + 58];
                    if (f0.stage != fEnd.stage) continue;
                    int dfs = fEnd.fs - f0.fs;
                    if (dfs < 114 || dfs > 118) continue;
                    int nb = f0.bullets != null ? f0.bullets.Length : 0;
                    int nlz = f0.lzNow != null ? f0.lzNow.Length : 0;
                    if (nb < 6 && nlz == 0) continue;

                    int cDist = 9999;
                    List<int> clst;
                    if (crisisSet.TryGetValue(f0.stage, out clst))
                    {
                        for (int ci = 0; ci < clst.Count; ci++)
                        {
                            int d = clst[ci] - f0.fs;
                            if (d >= 0 && d <= 180 && d < cDist) cDist = d;
                        }
                    }
                    crisisDist[i] = (short)cDist;
                    if (cDist <= 180) candCrisis.Add(i);
                    else if (nlz > 0 || nb >= 110 || (f0.flags & 16) != 0) candHard.Add(i);
                    else candNorm.Add(i);
                }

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
                float[] outMinB90 = new float[M];
                double[] locB60 = new double[M], locB90 = new double[M], locS90 = new double[M];

                Parallel.For(0, M, () => new ThreadScratch(), (si, state, sc) =>
                {
                    int idx = selected[si];
                    BuildInputFromRec(ref tlArr[idx], sc.inF, sc.wVel);
                    QuantizeX(sc.inF, outX, si * ValNetFeat.IN_LEN);

                    // Precompute backward alive mask from t+116 back to t+86 (15 steps)
                    BackwardAliveMask(freeAll, idx + 43, idx + 58, sc.backAt60, sc.bbTmp);

                    int yOff = si * 3 * ValNetFeat.AREA;
                    double s0 = 0, s1 = 0, s2 = 0;
                    float minB90 = 1f;
                    for (int gy = 0; gy < ValNetFeat.H; gy++)
                    {
                        for (int gx = 0; gx < ValNetFeat.W; gx++)
                        {
                            int ci = gy * ValNetFeat.W + gx;
                            if (gy == 0 || gy == 27)
                            {
                                outY[yOff + ci] = 0;
                                outY[yOff + ValNetFeat.AREA + ci] = 0;
                                outY[yOff + 2 * ValNetFeat.AREA + ci] = 0;
                                continue;
                            }
                            int b36, b60, b90;
                            ComputeForwardBasinForCell(freeAll, idx + 13, sc.backAt60, gx, gy, sc.bbCur, sc.bbNxt, out b36, out b60, out b90);
                            // Normalized linear basin radius at 36f, 60f (backAlive-filtered), and 90f bottleneck
                            float vb36 = b36 > 0 ? (float)Math.Sqrt(b36 / 700.0) : 0f;
                            if (vb36 > 1f) vb36 = 1f;
                            float vb60 = b60 > 0 ? (float)Math.Sqrt(b60 / 1350.0) : 0f;
                            if (vb60 > 1f) vb60 = 1f;
                            float vb90 = b90 > 0 ? (float)Math.Sqrt(b90 / 1600.0) : 0f;
                            if (vb90 > 1f) vb90 = 1f;
                            // Bottleneck basin across entire 90f horizon: catches BOTH immediate squeezes & late corner collapse!
                            float vbot = vb36 < vb60 ? vb36 : vb60;
                            if (vb90 < vbot) vbot = vb90;

                            outY[yOff + ci] = Q01(vb36);
                            outY[yOff + ValNetFeat.AREA + ci] = Q01(vb60);
                            outY[yOff + 2 * ValNetFeat.AREA + ci] = Q01(vbot);
                            if (gx >= 1 && gx <= 22 && gy >= 1 && gy <= 26)
                            {
                                s0 += vb36; s1 += vb60; s2 += vbot;
                                if (vbot < minB90) minB90 = vbot;
                            }
                        }
                    }
                    const double invPlay = 1.0 / (22.0 * 26.0);
                    locB60[si] = s0 * invPlay;
                    locB90[si] = s1 * invPlay;
                    locS90[si] = s2 * invPlay;
                    outMinB90[si] = minB90;
                    return sc;
                }, _ => { });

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
                    bwM.Write((byte)(crisisDist[idx] <= 180 ? 1 : 0));
                    bwM.Write((short)crisisDist[idx]);
                    bwM.Write((short)(outMinB90[si] * 1000f));
                    sumB60 += locB60[si];
                    sumB90 += locB90[si];
                    sumS90 += locS90[si];
                }
                totalSamples += M;
                totalCrisis += crisisCap;
                Console.WriteLine("  [{0}/{1}] {2} seed={3} sel={4} (crisis={5}) meanB60={6:F3} B90={7:F3} S90={8:F3} in {9:F1}s",
                    ai - 1, args.Length - 2, Path.GetFileName(path), seed, M, crisisCap,
                    Avg(locB60), Avg(locB90), Avg(locS90), swF.Elapsed.TotalSeconds);
            }
        }

        string metaTxt = string.Format(
            "samples={0}\ncrisis={1}\nC_in={2}\nC_out=3\nH={3}\nW={4}\nmeanB60={5:F4}\nmeanB90={6:F4}\nmeanS90={7:F4}\nwallSec={8:F1}\n",
            totalSamples, totalCrisis, ValNetFeat.C, ValNetFeat.H, ValNetFeat.W,
            totalSamples > 0 ? sumB60 / totalSamples : 0,
            totalSamples > 0 ? sumB90 / totalSamples : 0,
            totalSamples > 0 ? sumS90 / totalSamples : 0,
            swAll.Elapsed.TotalSeconds);
        File.WriteAllText(outPrefix + "_info.txt", metaTxt);
        Console.WriteLine("BASIN_LABEL_DONE totalSamples={0} crisis={1} meanB60={2:F3} B90={3:F3} S90={4:F3} wall={5:F1}s",
            totalSamples, totalCrisis,
            totalSamples > 0 ? sumB60 / totalSamples : 0,
            totalSamples > 0 ? sumB90 / totalSamples : 0,
            totalSamples > 0 ? sumS90 / totalSamples : 0,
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
        public ulong[] backAt60 = new ulong[FH];
        public ulong[] bbTmp = new ulong[FH];
        public ulong[] bbCur = new ulong[FH];
        public ulong[] bbNxt = new ulong[FH];
    }
}

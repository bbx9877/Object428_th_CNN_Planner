using System;
using System.Diagnostics;
using System.IO;

// ---------------------------------------------------------------------------------------
// BCNet.cs: Pure-NN Behavioral Cloning Policy (Negative Baseline for Neuro-Symbolic Ablation).
// Loads fused BCNT v1 binary exported by G:\py_ai\train_bc_policy.py, builds the identical
// 12-ch ValNetFeat tensor + 1-ch bilinear player marker, and outputs a 9-way No-Focus
// movement action directly WITHOUT PlannerV3 symbolic safety shield (--bconly <model.bin>).
// ---------------------------------------------------------------------------------------
partial class Bot
{
    static string bcNetPath = null;         // --bconly <path.bin>
    static bool bcNetLoaded = false;
    static long bcNetCalls = 0;
    static long bcNetTicks = 0;

    static int bcCIn, bcC0, bcC1, bcC2, bcHid;
    static float[] bcW_e0pw, bcB_e0pw, bcW_e0dw, bcB_e0dw;
    static float[] bcW_e1pw1, bcB_e1pw1, bcW_e1dw, bcB_e1dw, bcW_e1pw2, bcB_e1pw2;
    static float[] bcW_e2pw1, bcB_e2pw1, bcW_e2dw, bcB_e2dw, bcW_e2pw2, bcB_e2pw2;
    static float[] bcW_fc1, bcB_fc1, bcW_fc2, bcB_fc2;

    static float[] bcIn13 = new float[13 * ValNetFeat.AREA];
    static float[] bcWVel = new float[ValNetFeat.AREA];
    static float[] bcA0, bcS0, bcP1, bcA1, bcS1, bcP2, bcA2, bcS2;
    static float[] bcFeat, bcHidBuf;
    static float[] bcLogits = new float[9];

    static bool BCNetLoad(string path)
    {
        bcNetLoaded = false;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        using (var br = new BinaryReader(File.OpenRead(path)))
        {
            byte[] mag = br.ReadBytes(4);
            if (mag.Length != 4 || mag[0] != 'B' || mag[1] != 'C' || mag[2] != 'N' || mag[3] != 'T')
                throw new InvalidDataException("Bad BCNT magic: " + path);
            int ver = br.ReadInt32();
            if (ver != 1) throw new InvalidDataException("Unsupported BCNT version " + ver);
            bcCIn = br.ReadInt32();
            bcC0 = br.ReadInt32();
            bcC1 = br.ReadInt32();
            bcC2 = br.ReadInt32();
            bcHid = br.ReadInt32();
            if (bcCIn != 13 || bcC0 < 1 || bcC0 > 128 || bcC1 < 1 || bcC1 > 128 || bcC2 < 1 || bcC2 > 256 || bcHid < 1 || bcHid > 256)
                throw new InvalidDataException("BCNT dims out of bounds");

            bcW_e0pw = VnReadF32(br, bcC0 * bcCIn); bcB_e0pw = VnReadF32(br, bcC0);
            bcW_e0dw = VnReadF32(br, bcC0 * 9);     bcB_e0dw = VnReadF32(br, bcC0);

            bcW_e1pw1 = VnReadF32(br, bcC1 * bcC0); bcB_e1pw1 = VnReadF32(br, bcC1);
            bcW_e1dw  = VnReadF32(br, bcC1 * 9);    bcB_e1dw  = VnReadF32(br, bcC1);
            bcW_e1pw2 = VnReadF32(br, bcC1 * bcC1); bcB_e1pw2 = VnReadF32(br, bcC1);

            bcW_e2pw1 = VnReadF32(br, bcC2 * bcC1); bcB_e2pw1 = VnReadF32(br, bcC2);
            bcW_e2dw  = VnReadF32(br, bcC2 * 9);    bcB_e2dw  = VnReadF32(br, bcC2);
            bcW_e2pw2 = VnReadF32(br, bcC2 * bcC2); bcB_e2pw2 = VnReadF32(br, bcC2);

            int fDim = bcC0 + bcC1 + bcC2 + 2;
            bcW_fc1 = VnReadF32(br, bcHid * fDim); bcB_fc1 = VnReadF32(br, bcHid);
            bcW_fc2 = VnReadF32(br, 9 * bcHid);    bcB_fc2 = VnReadF32(br, 9);
        }

        const int A0 = 28 * 24, A1 = 14 * 12, A2 = 7 * 6;
        bcA0 = new float[bcC0 * A0];
        bcS0 = new float[bcC0 * A0];
        bcP1 = new float[bcC0 * A1];
        bcA1 = new float[bcC1 * A1];
        bcS1 = new float[bcC1 * A1];
        bcP2 = new float[bcC1 * A2];
        bcA2 = new float[bcC2 * A2];
        bcS2 = new float[bcC2 * A2];
        bcFeat = new float[bcC0 + bcC1 + bcC2 + 2];
        bcHidBuf = new float[bcHid];
        bcNetLoaded = true;
        return true;
    }

    static float BcSampleBilinear(float[] map, int chOff, int H, int W, float px, float py, float cell)
    {
        float fx = px / cell - 0.5f;
        float fy = py / cell - 0.5f;
        if (fx < 0f) fx = 0f; else if (fx > W - 1.001f) fx = W - 1.001f;
        if (fy < 0f) fy = 0f; else if (fy > H - 1.001f) fy = H - 1.001f;
        int ix = (int)fx, iy = (int)fy;
        float tx = fx - ix, ty = fy - iy;
        int r0 = chOff + iy * W + ix;
        int r1 = r0 + W;
        float v0 = map[r0] * (1f - tx) + map[r0 + 1] * tx;
        float v1 = map[r1] * (1f - tx) + map[r1 + 1] * tx;
        return v0 * (1f - ty) + v1 * ty;
    }

    // Assumes bcIn13[0 .. 12*AREA-1] holds the 12-ch ValNetFeat tensor; fills ch12 with player marker.
    static int BCNetForward(float px, float py)
    {
        const int A0 = 672, A1 = 168, A2 = 42;
        Array.Clear(bcIn13, 12 * A0, A0);
        ValNetFeat.SplatSoft(bcIn13, 12 * A0, px, py, 1.0f);

        VnConv1x1(bcIn13, bcA0, bcW_e0pw, bcB_e0pw, bcCIn, bcC0, A0, true, false);
        VnDepthwise3x3(bcA0, bcS0, bcW_e0dw, bcB_e0dw, bcC0, 28, 24);

        VnAvgPool2x2(bcS0, bcP1, bcC0, 28, 24);
        VnConv1x1(bcP1, bcA1, bcW_e1pw1, bcB_e1pw1, bcC0, bcC1, A1, true, false);
        VnDepthwise3x3(bcA1, bcS1, bcW_e1dw, bcB_e1dw, bcC1, 14, 12);
        VnConv1x1(bcS1, bcA1, bcW_e1pw2, bcB_e1pw2, bcC1, bcC1, A1, true, false);

        VnAvgPool2x2(bcA1, bcP2, bcC1, 14, 12);
        VnConv1x1(bcP2, bcA2, bcW_e2pw1, bcB_e2pw1, bcC1, bcC2, A2, true, false);
        VnDepthwise3x3(bcA2, bcS2, bcW_e2dw, bcB_e2dw, bcC2, 7, 6);
        VnConv1x1(bcS2, bcA2, bcW_e2pw2, bcB_e2pw2, bcC2, bcC2, A2, true, false);

        int fi = 0;
        for (int c = 0; c < bcC0; c++)
            bcFeat[fi++] = BcSampleBilinear(bcS0, c * A0, 28, 24, px, py, 16f);
        for (int c = 0; c < bcC1; c++)
            bcFeat[fi++] = BcSampleBilinear(bcA1, c * A1, 14, 12, px, py, 32f);
        const float invA2 = 1f / 42f;
        for (int c = 0; c < bcC2; c++)
        {
            int o = c * A2;
            float s = 0f;
            for (int i = 0; i < A2; i++) s += bcA2[o + i];
            bcFeat[fi++] = s * invA2;
        }
        bcFeat[fi++] = (px - 192f) / 192f;
        bcFeat[fi++] = (py - 224f) / 224f;

        int fDim = bcFeat.Length;
        for (int h = 0; h < bcHid; h++)
        {
            float v = bcB_fc1[h];
            int ro = h * fDim;
            for (int j = 0; j < fDim; j++) v += bcW_fc1[ro + j] * bcFeat[j];
            bcHidBuf[h] = v > 0f ? v : 0f;
        }
        int bestD = 0;
        float bestV = -1e30f;
        for (int d = 0; d < 9; d++)
        {
            float v = bcB_fc2[d];
            int ro = d * bcHid;
            for (int h = 0; h < bcHid; h++) v += bcW_fc2[ro + h] * bcHidBuf[h];
            bcLogits[d] = v;
            if (v > bestV) { bestV = v; bestD = d; }
        }
        return bestD;
    }

    static int BCNetChooseLive(float px, float py, int nb, int nEn)
    {
        long t0 = Stopwatch.GetTimestamp();
        BuildValNetInputLive(bcIn13, bcWVel, nb, nEn);
        int d = BCNetForward(px, py);
        bcNetTicks += Stopwatch.GetTimestamp() - t0;
        bcNetCalls++;
        return d;
    }

    static void BCNetStat()
    {
        if (!bcNetLoaded) return;
        double ms = bcNetCalls > 0 ? (bcNetTicks * 1000.0 / Stopwatch.Frequency / bcNetCalls) : 0.0;
        string s = string.Format("BCNET calls={0} msPerCall={1:F3} path={2}", bcNetCalls, ms, bcNetPath);
        if (log != null) log.WriteLine(s);
        Console.WriteLine(s);
    }

    static void BCNetSelfTest(string modelPath, string parityPath)
    {
        if (!BCNetLoad(modelPath))
        {
            Console.WriteLine("BCTEST FAIL: cannot load " + modelPath);
            Environment.Exit(1);
        }
        float maxDiff = 0f;
        int nVec = 0;
        float[] refLogits = new float[9];
        using (var br = new BinaryReader(File.OpenRead(parityPath)))
        {
            nVec = br.ReadInt32();
            for (int vi = 0; vi < nVec; vi++)
            {
                byte[] bx = br.ReadBytes(ValNetFeat.IN_LEN * 4);
                Buffer.BlockCopy(bx, 0, bcIn13, 0, bx.Length);
                float px = br.ReadSingle();
                float py = br.ReadSingle();
                byte[] bl = br.ReadBytes(9 * 4);
                Buffer.BlockCopy(bl, 0, refLogits, 0, bl.Length);
                BCNetForward(px, py);
                for (int i = 0; i < 9; i++)
                {
                    if (float.IsNaN(bcLogits[i]) || float.IsInfinity(bcLogits[i]))
                    {
                        Console.WriteLine("BCTEST FAIL: NaN logit");
                        Environment.Exit(1);
                    }
                    float d = Math.Abs(bcLogits[i] - refLogits[i]);
                    if (d > maxDiff) maxDiff = d;
                }
            }
        }
        bool ok = maxDiff < 1e-4f;
        Console.WriteLine(string.Format("BCTEST {0} n={1} maxAbsDiff={2:E3} dims=({3},{4},{5},{6})",
            ok ? "PASS" : "FAIL", nVec, maxDiff, bcC0, bcC1, bcC2, bcHid));
        if (!ok) Environment.Exit(1);
    }
}

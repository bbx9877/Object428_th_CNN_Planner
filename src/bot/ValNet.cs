using System;
using System.Diagnostics;
using System.IO;

// ---------------------------------------------------------------------------------------
// ValNet.cs: Zero-allocation unsafe C# inference engine for MobileUNetV1 (VNET v1).
//
// Computes a dense 3 x 28 x 24 spatial-temporal value map ONCE per frame (or every
// valNetStride frames) from universal STG fields (ValNetFeatures.cs):
//   ch 0 = S_now60(x, y) in [0, 1] : predicted 60f survivability from t+0  -> t+60
//   ch 1 = S_fut60(x, y) in [0, 1] : predicted 60f survivability from t+26 -> t+86
//   ch 2 = A_fut60(x, y) in [0, 1] : predicted 60f risk-sensitive Soft-Bellman openness
//
// Once computed, PlannerV3 queries ValNetEval(x, y) at ANY beam node / terminal endpoint
// via O(1) bilinear lookup (~5 ns). All weights/activations are pre-allocated statically.
// ---------------------------------------------------------------------------------------
partial class Bot
{
    static string valNetPath = null;            // --valnet <path.bin>
    static bool valNetLoaded = false;
    static int valNetStride = 2;                // --valnetstride <N>: recompute map every N frames
    static float valNetW = 1.0f;                // --valnetw <scale>: master neural value weight
    static float valNetWallScale = 1.0f;        // --valnetwall <0..1>: static wall/corner barrier scale when ValNet active
    static float valNetAltScale = 0.0f;         // --valnetalt <0..1>: static boss-altitude ceiling scale under --nofire when ValNet active
    static int valNetLastStage = -1;
    static int valNetLastFs = -999;
    static bool valNetMapValid = false;
    static long valNetCalls = 0;
    static long valNetTicks = 0;

    // Network architecture dims loaded from VNET v1 header
    static int vnCIn, vnCOut, vnC0, vnC1, vnC2, vnD1, vnD0, vnSeMid;

    // Fused Conv+BN weights & biases (exact match to train_valnet.py export_vnet_bin)
    static float[] vnW_e0pw, vnB_e0pw, vnW_e0dw, vnB_e0dw;
    static float[] vnW_e1pw1, vnB_e1pw1, vnW_e1dw, vnB_e1dw, vnW_e1pw2, vnB_e1pw2;
    static float[] vnW_e2pw1, vnB_e2pw1, vnW_e2dw1, vnB_e2dw1, vnW_e2pw2, vnB_e2pw2, vnW_e2dw2, vnB_e2dw2, vnW_e2pw3, vnB_e2pw3;
    static float[] vnW_d1pw, vnB_d1pw, vnW_d1dw, vnB_d1dw;
    static float[] vnW_d0pw, vnB_d0pw, vnW_d0dw, vnB_d0dw;
    static float[] vnW_se1, vnB_se1, vnW_se2, vnB_se2;
    static float[] vnW_head, vnB_head;

    // Static zero-alloc activation scratch buffers (CHW layout)
    static float[] vnInBuf = new float[ValNetFeat.IN_LEN];
    static float[] vnWVel = new float[ValNetFeat.AREA];
    static float[] vnOutMap = new float[3 * ValNetFeat.AREA];

    static float[] vnBufA0, vnBufS0;        // 28 x 24
    static float[] vnBufP1, vnBufA1, vnBufS1, vnBufCat1; // 14 x 12
    static float[] vnBufP2, vnBufA2, vnBufB2;            // 7 x 6
    static float[] vnBufU1, vnBufU1b, vnBufCat0, vnBufA0b, vnBufA0c; // decoder (dedicated buffers, safe for any d1/d0)
    static float[] vnGap, vnSeH, vnSeG;

    static float[] VnReadF32(BinaryReader br, int count)
    {
        byte[] raw = br.ReadBytes(count * 4);
        if (raw.Length != count * 4) throw new EndOfStreamException("Unexpected EOF reading VNET weights");
        float[] dst = new float[count];
        Buffer.BlockCopy(raw, 0, dst, 0, raw.Length);
        return dst;
    }

    static bool ValNetLoad(string path)
    {
        valNetLoaded = false;
        valNetMapValid = false;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        using (var br = new BinaryReader(File.OpenRead(path)))
        {
            byte[] mag = br.ReadBytes(4);
            if (mag.Length != 4 || mag[0] != 'V' || mag[1] != 'N' || mag[2] != 'E' || mag[3] != 'T')
                throw new InvalidDataException("Bad VNET magic: " + path);
            int ver = br.ReadInt32();
            if (ver != 1) throw new InvalidDataException("Unsupported VNET version " + ver);
            vnCIn = br.ReadInt32();
            vnCOut = br.ReadInt32();
            vnC0 = br.ReadInt32();
            vnC1 = br.ReadInt32();
            vnC2 = br.ReadInt32();
            vnD1 = br.ReadInt32();
            vnD0 = br.ReadInt32();
            vnSeMid = br.ReadInt32();
            if (vnCIn != ValNetFeat.C || vnCOut != 3)
                throw new InvalidDataException("VNET channel mismatch: in=" + vnCIn + " out=" + vnCOut);
            if (vnC0 < 1 || vnC0 > 128 || vnC1 < 1 || vnC1 > 128 || vnC2 < 1 || vnC2 > 256
                || vnD1 < 1 || vnD1 > 128 || vnD0 < 1 || vnD0 > 128 || vnSeMid < 1 || vnSeMid > 256)
                throw new InvalidDataException("VNET dims out of safe bounds");

            vnW_e0pw = VnReadF32(br, vnC0 * vnCIn); vnB_e0pw = VnReadF32(br, vnC0);
            vnW_e0dw = VnReadF32(br, vnC0 * 9);     vnB_e0dw = VnReadF32(br, vnC0);

            vnW_e1pw1 = VnReadF32(br, vnC1 * vnC0); vnB_e1pw1 = VnReadF32(br, vnC1);
            vnW_e1dw  = VnReadF32(br, vnC1 * 9);    vnB_e1dw  = VnReadF32(br, vnC1);
            vnW_e1pw2 = VnReadF32(br, vnC1 * vnC1); vnB_e1pw2 = VnReadF32(br, vnC1);

            vnW_e2pw1 = VnReadF32(br, vnC2 * vnC1); vnB_e2pw1 = VnReadF32(br, vnC2);
            vnW_e2dw1 = VnReadF32(br, vnC2 * 9);    vnB_e2dw1 = VnReadF32(br, vnC2);
            vnW_e2pw2 = VnReadF32(br, vnC2 * vnC2); vnB_e2pw2 = VnReadF32(br, vnC2);
            vnW_e2dw2 = VnReadF32(br, vnC2 * 9);    vnB_e2dw2 = VnReadF32(br, vnC2);
            vnW_e2pw3 = VnReadF32(br, vnC2 * vnC2); vnB_e2pw3 = VnReadF32(br, vnC2);

            vnW_d1pw = VnReadF32(br, vnD1 * (vnC2 + vnC1)); vnB_d1pw = VnReadF32(br, vnD1);
            vnW_d1dw = VnReadF32(br, vnD1 * 9);             vnB_d1dw = VnReadF32(br, vnD1);

            vnW_d0pw = VnReadF32(br, vnD0 * (vnD1 + vnC0)); vnB_d0pw = VnReadF32(br, vnD0);
            vnW_d0dw = VnReadF32(br, vnD0 * 9);             vnB_d0dw = VnReadF32(br, vnD0);

            vnW_se1 = VnReadF32(br, vnSeMid * vnC2); vnB_se1 = VnReadF32(br, vnSeMid);
            vnW_se2 = VnReadF32(br, vnC2 * vnSeMid); vnB_se2 = VnReadF32(br, vnC2);

            vnW_head = VnReadF32(br, vnCOut * vnD0); vnB_head = VnReadF32(br, vnCOut);
        }

        const int A0 = 28 * 24; // 672
        const int A1 = 14 * 12; // 168
        const int A2 = 7 * 6;   // 42
        vnBufA0 = new float[vnC0 * A0];
        vnBufS0 = new float[vnC0 * A0];
        vnBufP1 = new float[vnC0 * A1];
        vnBufA1 = new float[vnC1 * A1];
        vnBufS1 = new float[vnC1 * A1];
        vnBufP2 = new float[vnC1 * A2];
        vnBufA2 = new float[vnC2 * A2];
        vnBufB2 = new float[vnC2 * A2];
        vnBufCat1 = new float[(vnC2 + vnC1) * A1];
        vnBufU1 = new float[vnD1 * A1];
        vnBufU1b = new float[vnD1 * A1];
        vnBufCat0 = new float[(vnD1 + vnC0) * A0];
        vnBufA0b = new float[vnD0 * A0];
        vnBufA0c = new float[vnD0 * A0];
        vnGap = new float[vnC2];
        vnSeH = new float[vnSeMid];
        vnSeG = new float[vnC2];

        valNetLoaded = true;
        valNetLastStage = -1;
        valNetLastFs = -999;
        valNetMapValid = false;
        return true;
    }

    static unsafe void VnConv1x1(float[] src, float[] dst, float[] w, float[] b,
                                 int cIn, int cOut, int area, bool relu, bool sigmoid)
    {
        fixed (float* pSrc = src, pDst = dst, pW = w, pB = b)
        {
            for (int co = 0; co < cOut; co++)
            {
                float* dRow = pDst + co * area;
                float bias = pB[co];
                for (int i = 0; i < area; i++) dRow[i] = bias;

                float* wRow = pW + co * cIn;
                for (int ci = 0; ci < cIn; ci++)
                {
                    float wv = wRow[ci];
                    float* sRow = pSrc + ci * area;
                    int i = 0;
                    int lim = area - 3;
                    for (; i < lim; i += 4)
                    {
                        dRow[i]     += wv * sRow[i];
                        dRow[i + 1] += wv * sRow[i + 1];
                        dRow[i + 2] += wv * sRow[i + 2];
                        dRow[i + 3] += wv * sRow[i + 3];
                    }
                    for (; i < area; i++) dRow[i] += wv * sRow[i];
                }

                if (relu)
                {
                    for (int i = 0; i < area; i++) if (dRow[i] < 0f) dRow[i] = 0f;
                }
                else if (sigmoid)
                {
                    for (int i = 0; i < area; i++)
                    {
                        float v = dRow[i];
                        if (v > 20f) dRow[i] = 1f;
                        else if (v < -20f) dRow[i] = 0f;
                        else dRow[i] = 1f / (1f + (float)Math.Exp(-v));
                    }
                }
            }
        }
    }

    static unsafe void VnDepthwise3x3(float[] src, float[] dst, float[] w, float[] b,
                                      int C, int H, int W)
    {
        int area = H * W;
        fixed (float* pSrc = src, pDst = dst, pW = w, pB = b)
        {
            for (int c = 0; c < C; c++)
            {
                float* s = pSrc + c * area;
                float* d = pDst + c * area;
                float* kw = pW + c * 9;
                float k0 = kw[0], k1 = kw[1], k2 = kw[2];
                float k3 = kw[3], k4 = kw[4], k5 = kw[5];
                float k6 = kw[6], k7 = kw[7], k8 = kw[8];
                float bias = pB[c];

                // Interior rows [1..H-2], interior cols [1..W-2] (fast branchless path)
                for (int y = 0; y < H; y++)
                {
                    int rOff = y * W;
                    if (y > 0 && y < H - 1)
                    {
                        float* rUp = s + (y - 1) * W;
                        float* rMd = s + rOff;
                        float* rDn = s + (y + 1) * W;
                        float* dR = d + rOff;

                        // Left border x = 0
                        {
                            float v = bias
                                + k1 * rUp[0] + k2 * rUp[1]
                                + k4 * rMd[0] + k5 * rMd[1]
                                + k7 * rDn[0] + k8 * rDn[1];
                            dR[0] = v > 0f ? v : 0f;
                        }
                        // Interior x = 1..W-2
                        for (int x = 1; x < W - 1; x++)
                        {
                            float v = bias
                                + k0 * rUp[x - 1] + k1 * rUp[x] + k2 * rUp[x + 1]
                                + k3 * rMd[x - 1] + k4 * rMd[x] + k5 * rMd[x + 1]
                                + k6 * rDn[x - 1] + k7 * rDn[x] + k8 * rDn[x + 1];
                            dR[x] = v > 0f ? v : 0f;
                        }
                        // Right border x = W-1
                        {
                            int x = W - 1;
                            float v = bias
                                + k0 * rUp[x - 1] + k1 * rUp[x]
                                + k3 * rMd[x - 1] + k4 * rMd[x]
                                + k6 * rDn[x - 1] + k7 * rDn[x];
                            dR[x] = v > 0f ? v : 0f;
                        }
                    }
                    else
                    {
                        // Top (y==0) or Bottom (y==H-1) row
                        for (int x = 0; x < W; x++)
                        {
                            float v = bias;
                            for (int dy = -1; dy <= 1; dy++)
                            {
                                int ny = y + dy;
                                if (ny < 0 || ny >= H) continue;
                                float* sr = s + ny * W;
                                int kOff = (dy + 1) * 3;
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    int nx = x + dx;
                                    if (nx < 0 || nx >= W) continue;
                                    v += kw[kOff + dx + 1] * sr[nx];
                                }
                            }
                            d[rOff + x] = v > 0f ? v : 0f;
                        }
                    }
                }
            }
        }
    }

    static unsafe void VnAvgPool2x2(float[] src, float[] dst, int C, int H, int W)
    {
        int H2 = H >> 1, W2 = W >> 1;
        int areaIn = H * W, areaOut = H2 * W2;
        fixed (float* pSrc = src, pDst = dst)
        {
            for (int c = 0; c < C; c++)
            {
                float* s = pSrc + c * areaIn;
                float* d = pDst + c * areaOut;
                for (int y = 0; y < H2; y++)
                {
                    float* s0 = s + (y * 2) * W;
                    float* s1 = s0 + W;
                    float* dr = d + y * W2;
                    for (int x = 0; x < W2; x++)
                    {
                        int x2 = x * 2;
                        dr[x] = 0.25f * (s0[x2] + s0[x2 + 1] + s1[x2] + s1[x2 + 1]);
                    }
                }
            }
        }
    }

    static unsafe void VnUp2xConcat(float[] lo, int cLo, int Hlo, int Wlo,
                                    float[] skip, int cSkip, float[] dst)
    {
        int Hhi = Hlo * 2, Whi = Wlo * 2;
        int areaLo = Hlo * Wlo, areaHi = Hhi * Whi;
        fixed (float* pLo = lo, pSk = skip, pDst = dst)
        {
            for (int c = 0; c < cLo; c++)
            {
                float* s = pLo + c * areaLo;
                float* d = pDst + c * areaHi;
                for (int y = 0; y < Hlo; y++)
                {
                    float* sr = s + y * Wlo;
                    float* d0 = d + (y * 2) * Whi;
                    float* d1 = d0 + Whi;
                    for (int x = 0; x < Wlo; x++)
                    {
                        float v = sr[x];
                        int x2 = x * 2;
                        d0[x2] = v; d0[x2 + 1] = v;
                        d1[x2] = v; d1[x2 + 1] = v;
                    }
                }
            }
            // Copy skip channels directly right after upsampled channels
            int copyFloats = cSkip * areaHi;
            float* dSk = pDst + cLo * areaHi;
            for (int i = 0; i < copyFloats; i++) dSk[i] = pSk[i];
        }
    }

    // Forward pass on vnInBuf (12 x 28 x 24) -> vnOutMap (3 x 28 x 24)
    static void ValNetForward(float[] inputBuf)
    {
        const int A0 = 672, A1 = 168, A2 = 42;
        // Enc 0 (28x24)
        VnConv1x1(inputBuf, vnBufA0, vnW_e0pw, vnB_e0pw, vnCIn, vnC0, A0, true, false);
        VnDepthwise3x3(vnBufA0, vnBufS0, vnW_e0dw, vnB_e0dw, vnC0, 28, 24);

        // Enc 1 (14x12)
        VnAvgPool2x2(vnBufS0, vnBufP1, vnC0, 28, 24);
        VnConv1x1(vnBufP1, vnBufA1, vnW_e1pw1, vnB_e1pw1, vnC0, vnC1, A1, true, false);
        VnDepthwise3x3(vnBufA1, vnBufS1, vnW_e1dw, vnB_e1dw, vnC1, 14, 12);
        VnConv1x1(vnBufS1, vnBufA1, vnW_e1pw2, vnB_e1pw2, vnC1, vnC1, A1, true, false);
        // Copy s1 into vnBufS1 for skip connection
        Array.Copy(vnBufA1, 0, vnBufS1, 0, vnC1 * A1);

        // Enc 2 (7x6)
        VnAvgPool2x2(vnBufS1, vnBufP2, vnC1, 14, 12);
        VnConv1x1(vnBufP2, vnBufA2, vnW_e2pw1, vnB_e2pw1, vnC1, vnC2, A2, true, false);
        VnDepthwise3x3(vnBufA2, vnBufB2, vnW_e2dw1, vnB_e2dw1, vnC2, 7, 6);
        VnConv1x1(vnBufB2, vnBufA2, vnW_e2pw2, vnB_e2pw2, vnC2, vnC2, A2, true, false);
        VnDepthwise3x3(vnBufA2, vnBufB2, vnW_e2dw2, vnB_e2dw2, vnC2, 7, 6);
        VnConv1x1(vnBufB2, vnBufA2, vnW_e2pw3, vnB_e2pw3, vnC2, vnC2, A2, true, false);

        // Global SE Context (GAP -> FC1+ReLU -> FC2+Sigmoid -> channel multiply)
        const float invA2 = 1f / 42f;
        for (int c = 0; c < vnC2; c++)
        {
            int o = c * A2;
            float sum = 0f;
            for (int i = 0; i < A2; i++) sum += vnBufA2[o + i];
            vnGap[c] = sum * invA2;
        }
        for (int m = 0; m < vnSeMid; m++)
        {
            float v = vnB_se1[m];
            int ro = m * vnC2;
            for (int c = 0; c < vnC2; c++) v += vnW_se1[ro + c] * vnGap[c];
            vnSeH[m] = v > 0f ? v : 0f;
        }
        for (int c = 0; c < vnC2; c++)
        {
            float v = vnB_se2[c];
            int ro = c * vnSeMid;
            for (int m = 0; m < vnSeMid; m++) v += vnW_se2[ro + m] * vnSeH[m];
            float g = v > 20f ? 1f : (v < -20f ? 0f : 1f / (1f + (float)Math.Exp(-v)));
            int o = c * A2;
            for (int i = 0; i < A2; i++) vnBufA2[o + i] *= g;
        }

        // Dec 1 (14x12)
        VnUp2xConcat(vnBufA2, vnC2, 7, 6, vnBufS1, vnC1, vnBufCat1);
        VnConv1x1(vnBufCat1, vnBufU1, vnW_d1pw, vnB_d1pw, vnC2 + vnC1, vnD1, A1, true, false);
        VnDepthwise3x3(vnBufU1, vnBufU1b, vnW_d1dw, vnB_d1dw, vnD1, 14, 12);

        // Dec 0 (28x24) -> Head (3 channels + Sigmoid)
        VnUp2xConcat(vnBufU1b, vnD1, 14, 12, vnBufS0, vnC0, vnBufCat0);
        VnConv1x1(vnBufCat0, vnBufA0b, vnW_d0pw, vnB_d0pw, vnD1 + vnC0, vnD0, A0, true, false);
        VnDepthwise3x3(vnBufA0b, vnBufA0c, vnW_d0dw, vnB_d0dw, vnD0, 28, 24);
        VnConv1x1(vnBufA0c, vnOutMap, vnW_head, vnB_head, vnD0, vnCOut, A0, false, true);
    }

    static void ValNetReset()
    {
        valNetMapValid = false;
        valNetLastStage = -1;
        valNetLastFs = -999;
    }

    static bool ValNetActive()
    {
        return valNetMapValid && valNetW > 0f;
    }
    // Recomputes the 3x28x24 value map every valNetStride frames (or immediately on stage jump / invalid).
    static void ValNetUpdateLive(int gameStage, int gameFs, int nb, int nEn)
    {
        if (!valNetLoaded) { valNetMapValid = false; return; }
        int stride = valNetStride < 1 ? 1 : valNetStride;
        bool needRun = !valNetMapValid
            || (gameStage != valNetLastStage)
            || (gameFs < valNetLastFs)
            || (gameFs - valNetLastFs >= stride);
        if (!needRun) return;

        long t0 = Stopwatch.GetTimestamp();
        BuildValNetInputLive(vnInBuf, vnWVel, nb, nEn);
        ValNetForward(vnInBuf);
        valNetTicks += Stopwatch.GetTimestamp() - t0;
        valNetCalls++;
        valNetLastStage = gameStage;
        valNetLastFs = gameFs;
        valNetMapValid = true;
    }

    // O(1) terminal & intermediate spatial value query.
    // Returns neural score adjustment for candidate position (x, y) at horizon step k (1..H).
    static float ValNetQueryTerminal(float x, float y)
    {
        if (!valNetMapValid || valNetW <= 0f) return 0f;
        float sFut = ValNetFeat.SampleBilinear(vnOutMap, 1 * ValNetFeat.AREA, x, y);
        float aFut = ValNetFeat.SampleBilinear(vnOutMap, 2 * ValNetFeat.AREA, x, y);
        // Strong nonlinear penalty when predicted 60f survival drops (doomed trap avoidance)
        // plus smooth Risk-Sensitive Soft-Bellman openness guidance when safe.
        float trapRisk = 1f - sFut;
        float trapPen = trapRisk * 75f + trapRisk * trapRisk * 150f;
        float openBon = aFut * 65f;
        return valNetW * (openBon - trapPen);
    }

    static float ValNetQueryMid(float x, float y, float alpha01)
    {
        if (!valNetMapValid || valNetW <= 0f) return 0f;
        float sNow = ValNetFeat.SampleBilinear(vnOutMap, 0 * ValNetFeat.AREA, x, y);
        float sFut = ValNetFeat.SampleBilinear(vnOutMap, 1 * ValNetFeat.AREA, x, y);
        float aFut = ValNetFeat.SampleBilinear(vnOutMap, 2 * ValNetFeat.AREA, x, y);
        float sMix = (1f - alpha01) * sNow + alpha01 * sFut;
        float risk = 1f - sMix;
        return valNetW * (aFut * 30f - (risk * 35f + risk * risk * 70f));
    }

    static bool ValNetFastCruiseOk(float x, float y)
    {
        if (!valNetMapValid || valNetW <= 0f) return true;
        float sFut = ValNetFeat.SampleBilinear(vnOutMap, 1 * ValNetFeat.AREA, x, y);
        float aFut = ValNetFeat.SampleBilinear(vnOutMap, 2 * ValNetFeat.AREA, x, y);
        return sFut >= 0.85f && aFut >= 0.55f;
    }

    static void ValNetStat()
    {
        if (!valNetLoaded) return;
        double ms = valNetCalls > 0 ? (valNetTicks * 1000.0 / Stopwatch.Frequency / valNetCalls) : 0.0;
        string s = string.Format("VALNET calls={0} stride={1} w={2:F2} wall={3:F2} alt={4:F2} msPerCall={5:F3} path={6}",
            valNetCalls, valNetStride, valNetW, valNetWallScale, valNetAltScale, ms, valNetPath);
        if (log != null) log.WriteLine(s);
        Console.WriteLine(s);
    }

    // --valnettest <model.bin> <parity.bin>: verifies bit-exact numerical parity vs PyTorch & benchmarks latency!
    static void ValNetSelfTest(string modelPath, string parityPath)
    {
        if (!ValNetLoad(modelPath))
        {
            Console.WriteLine("VALNETTEST FAIL: cannot load " + modelPath);
            Environment.Exit(1);
        }
        float maxDiff = 0f;
        int nVec = 0;
        float[] refIn = new float[ValNetFeat.IN_LEN];
        float[] refOut = new float[3 * ValNetFeat.AREA];
        using (var br = new BinaryReader(File.OpenRead(parityPath)))
        {
            nVec = br.ReadInt32();
            for (int vi = 0; vi < nVec; vi++)
            {
                byte[] bx = br.ReadBytes(ValNetFeat.IN_LEN * 4);
                byte[] by = br.ReadBytes(3 * ValNetFeat.AREA * 4);
                if (bx.Length != ValNetFeat.IN_LEN * 4 || by.Length != 3 * ValNetFeat.AREA * 4)
                    throw new EndOfStreamException("Truncated parity vector file");
                Buffer.BlockCopy(bx, 0, refIn, 0, bx.Length);
                Buffer.BlockCopy(by, 0, refOut, 0, by.Length);
                ValNetForward(refIn);
                for (int i = 0; i < refOut.Length; i++)
                {
                    if (float.IsNaN(vnOutMap[i]) || float.IsInfinity(vnOutMap[i]))
                    {
                        Console.WriteLine("VALNETTEST FAIL: NaN/Inf output at idx=" + i);
                        Environment.Exit(1);
                    }
                    float d = Math.Abs(vnOutMap[i] - refOut[i]);
                    if (d > maxDiff) maxDiff = d;
                }
            }
        }
        // Latency benchmark (200 warm calls)
        for (int i = 0; i < 20; i++) ValNetForward(refIn);
        const int BENCH_N = 200;
        long t0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < BENCH_N; i++) ValNetForward(refIn);
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / BENCH_N;
        bool ok = maxDiff < 1e-4f;
        Console.WriteLine(string.Format("VALNETTEST {0} n={1} maxAbsDiff={2:E3} msPerCall={3:F3} dims=({4},{5},{6},{7},{8})",
            ok ? "PASS" : "FAIL", nVec, maxDiff, ms, vnC0, vnC1, vnC2, vnD1, vnD0));
        if (!ok) Environment.Exit(1);
    }
}

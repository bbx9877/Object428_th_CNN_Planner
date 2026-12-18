using System;

// ---------------------------------------------------------------------------------------
// ValNetFeatures.cs: Universal, zero-specialization STG Spatial-Temporal Tensor Builder
// Shared identically between online BotItems inference and offline HindsightLabeler
// dataset generation to guarantee zero train-serving skew.
//
// Grid: 24 x 28 cells (16 px / cell covering x in [0, 384), y in [0, 448)).
// Channels (C = 12, CHW layout, total 12 * 28 * 24 = 8064 floats):
//   0: Bullet occupancy density at k = 0   (squashed v/(v+2))
//   1: Bullet occupancy density at k = +16 (squashed v/(v+2))
//   2: Bullet occupancy density at k = +32 (squashed v/(v+2))
//   3: Bullet occupancy density at k = +56 (squashed v/(v+2))
//   4: Local mean bullet vx / 5.0 at k = 0 (clamped [-1, 1])
//   5: Local mean bullet vy / 5.0 at k = 0 (clamped [-1, 1])
//   6: Enemy / Boss / Trail occupancy at k = 0  (clamped [0, 1])
//   7: Enemy / Boss occupancy at k = +26        (clamped [0, 1])
//   8: Laser occupancy over k = 0, 8, 16, 24    (clamped [0, 1])
//   9: Static normalized X in [-1, 1]
//  10: Static normalized Y in [-1, 1]
//  11: Static normalized min wall distance in [0, 1]
//
// ZERO stage IDs, ZERO spellcard IDs, ZERO frame counters -> portable across STGs.
// ---------------------------------------------------------------------------------------
public static class ValNetFeat
{
    public const int W = 24;
    public const int H = 28;
    public const int AREA = W * H;      // 672
    public const int C = 12;
    public const int IN_LEN = C * AREA; // 8064
    public const float CELL = 16f;
    public const float INV_CELL = 0.0625f;

    public const float PLAY_MIN_X = 8f;
    public const float PLAY_MAX_X = 376f;
    public const float PLAY_MIN_Y = 16f;
    public const float PLAY_MAX_Y = 432f;

    static readonly float[] StaticCh9_11 = BuildStaticChannels();

    static float[] BuildStaticChannels()
    {
        float[] s = new float[3 * AREA];
        for (int gy = 0; gy < H; gy++)
        {
            float cy = (gy + 0.5f) * CELL;
            float ny = (cy - 224f) / 224f;
            float dyW = (cy - PLAY_MIN_Y) < (PLAY_MAX_Y - cy) ? (cy - PLAY_MIN_Y) : (PLAY_MAX_Y - cy);
            for (int gx = 0; gx < W; gx++)
            {
                float cx = (gx + 0.5f) * CELL;
                float nx = (cx - 192f) / 192f;
                float dxW = (cx - PLAY_MIN_X) < (PLAY_MAX_X - cx) ? (cx - PLAY_MIN_X) : (PLAY_MAX_X - cx);
                float dW = dxW < dyW ? dxW : dyW;
                float nw = dW / 184f;
                if (nw < 0f) nw = 0f;
                else if (nw > 1f) nw = 1f;
                int idx = gy * W + gx;
                s[idx] = nx;
                s[AREA + idx] = ny;
                s[2 * AREA + idx] = nw;
            }
        }
        return s;
    }

    public static void BeginFrame(float[] dst, float[] wVel)
    {
        Array.Clear(dst, 0, 9 * AREA);
        Array.Clear(wVel, 0, AREA);
        Array.Copy(StaticCh9_11, 0, dst, 9 * AREA, 3 * AREA);
    }

    public static void SplatSoft(float[] dst, int chOff, float x, float y, float w)
    {
        if (x < -24f || x > 408f || y < -24f || y > 472f) return;
        float fx = x * INV_CELL - 0.5f;
        float fy = y * INV_CELL - 0.5f;
        int ix = fx >= 0f ? (int)fx : ((int)fx - 1);
        int iy = fy >= 0f ? (int)fy : ((int)fy - 1);
        float tx = fx - ix;
        float ty = fy - iy;
        float w00 = (1f - tx) * (1f - ty) * w;
        float w10 = tx * (1f - ty) * w;
        float w01 = (1f - tx) * ty * w;
        float w11 = tx * ty * w;

        if (iy >= 0 && iy < H)
        {
            int row = chOff + iy * W;
            if (ix >= 0 && ix < W) dst[row + ix] += w00;
            if (ix + 1 >= 0 && ix + 1 < W) dst[row + ix + 1] += w10;
        }
        if (iy + 1 >= 0 && iy + 1 < H)
        {
            int row = chOff + (iy + 1) * W;
            if (ix >= 0 && ix < W) dst[row + ix] += w01;
            if (ix + 1 >= 0 && ix + 1 < W) dst[row + ix + 1] += w11;
        }
    }

    public static void PredictLinearBullet(float x, float y, float vx, float vy, float vmul, int sp, int k,
                                           out float px, out float py)
    {
        if (sp > 0)
        {
            if (k < sp) { px = x + vx * vmul * k; py = y + vy * vmul * k; }
            else { px = x + vx * vmul * sp + vx * (k - sp + 1); py = y + vy * vmul * sp + vy * (k - sp + 1); }
        }
        else
        {
            px = x + vx * k;
            py = y + vy * k;
        }
    }

    public static void AddBullet(float[] dst, float[] wVel,
                                 float x0, float y0,
                                 float x16, float y16,
                                 float x32, float y32,
                                 float x56, float y56,
                                 float vx, float vy,
                                 float hw, float hh, int sp)
    {
        float szW = 0.6f + 0.05f * (hw + hh);
        if (szW < 0.6f) szW = 0.6f;
        else if (szW > 2.2f) szW = 2.2f;

        SplatSoft(dst, 0 * AREA, x0, y0, sp > 0 ? szW * 0.5f : szW);
        SplatSoft(dst, 1 * AREA, x16, y16, szW);
        SplatSoft(dst, 2 * AREA, x32, y32, szW);
        SplatSoft(dst, 3 * AREA, x56, y56, szW);

        if (x0 >= -16f && x0 <= 400f && y0 >= -16f && y0 <= 464f)
        {
            float nvx = vx * 0.2f;
            float nvy = vy * 0.2f;
            if (nvx < -1.5f) nvx = -1.5f; else if (nvx > 1.5f) nvx = 1.5f;
            if (nvy < -1.5f) nvy = -1.5f; else if (nvy > 1.5f) nvy = 1.5f;

            float fx = x0 * INV_CELL - 0.5f;
            float fy = y0 * INV_CELL - 0.5f;
            int ix = fx >= 0f ? (int)fx : ((int)fx - 1);
            int iy = fy >= 0f ? (int)fy : ((int)fy - 1);
            float tx = fx - ix;
            float ty = fy - iy;
            float w00 = (1f - tx) * (1f - ty);
            float w10 = tx * (1f - ty);
            float w01 = (1f - tx) * ty;
            float w11 = tx * ty;

            int oVx = 4 * AREA, oVy = 5 * AREA;
            if (iy >= 0 && iy < H)
            {
                int r = iy * W;
                if (ix >= 0 && ix < W) { int i = r + ix; dst[oVx + i] += nvx * w00; dst[oVy + i] += nvy * w00; wVel[i] += w00; }
                if (ix + 1 >= 0 && ix + 1 < W) { int i = r + ix + 1; dst[oVx + i] += nvx * w10; dst[oVy + i] += nvy * w10; wVel[i] += w10; }
            }
            if (iy + 1 >= 0 && iy + 1 < H)
            {
                int r = (iy + 1) * W;
                if (ix >= 0 && ix < W) { int i = r + ix; dst[oVx + i] += nvx * w01; dst[oVy + i] += nvy * w01; wVel[i] += w01; }
                if (ix + 1 >= 0 && ix + 1 < W) { int i = r + ix + 1; dst[oVx + i] += nvx * w11; dst[oVy + i] += nvy * w11; wVel[i] += w11; }
            }
        }
    }

    static void RasterBox(float[] dst, int chOff, float cx, float cy, float hw, float hh, float val)
    {
        if (cx < -100f || cx > 484f || cy < -100f || cy > 548f) return;
        float padX = hw + 6f;
        float padY = hh + 6f;
        int gx0 = (int)((cx - padX) * INV_CELL);
        int gx1 = (int)((cx + padX) * INV_CELL);
        int gy0 = (int)((cy - padY) * INV_CELL);
        int gy1 = (int)((cy + padY) * INV_CELL);
        if (gx1 < 0 || gx0 >= W || gy1 < 0 || gy0 >= H) return;
        if (gx0 < 0) gx0 = 0; if (gx1 >= W) gx1 = W - 1;
        if (gy0 < 0) gy0 = 0; if (gy1 >= H) gy1 = H - 1;
        for (int gy = gy0; gy <= gy1; gy++)
        {
            int row = chOff + gy * W;
            for (int gx = gx0; gx <= gx1; gx++)
                dst[row + gx] += val;
        }
    }

    public static void AddEnemy(float[] dst, float x0, float y0, float x26, float y26,
                                float hw, float hh, byte eflags)
    {
        float w = (eflags == 1) ? 0.5f : 1.0f;
        RasterBox(dst, 6 * AREA, x0, y0, hw, hh, w);
        if (x26 > -9000f)
            RasterBox(dst, 7 * AREA, x26, y26, hw, hh, w);
    }

    public static void AddLaserBox(float[] dst, float posx, float posy, float cos, float sin,
                                   float clx, float sizeX, float sizeY, float weight)
    {
        float hx = sizeX * 0.5f + 8f;
        float hy = sizeY * 0.5f + 8f;
        if (hx <= 0f || hy <= 0f) return;
        // Center of box in world space
        float bcx = posx + cos * clx;
        float bcy = posy + sin * clx;
        float ac = cos < 0f ? -cos : cos;
        float as_ = sin < 0f ? -sin : sin;
        float extX = ac * hx + as_ * hy;
        float extY = as_ * hx + ac * hy;
        int gx0 = (int)((bcx - extX) * INV_CELL);
        int gx1 = (int)((bcx + extX) * INV_CELL);
        int gy0 = (int)((bcy - extY) * INV_CELL);
        int gy1 = (int)((bcy + extY) * INV_CELL);
        if (gx1 < 0 || gx0 >= W || gy1 < 0 || gy0 >= H) return;
        if (gx0 < 0) gx0 = 0; if (gx1 >= W) gx1 = W - 1;
        if (gy0 < 0) gy0 = 0; if (gy1 >= H) gy1 = H - 1;

        int chOff = 8 * AREA;
        for (int gy = gy0; gy <= gy1; gy++)
        {
            float py = (gy + 0.5f) * CELL;
            float dy = py - posy;
            int row = chOff + gy * W;
            for (int gx = gx0; gx <= gx1; gx++)
            {
                float px = (gx + 0.5f) * CELL;
                float dx = px - posx;
                float u = cos * dx + sin * dy - clx;
                float v = cos * dy - sin * dx;
                if (u < 0f) u = -u;
                if (v < 0f) v = -v;
                if (u <= hx && v <= hy)
                    dst[row + gx] += weight;
            }
        }
    }

    public static void Finalize(float[] dst, float[] wVel)
    {
        for (int c = 0; c < 4; c++)
        {
            int o = c * AREA;
            for (int i = 0; i < AREA; i++)
            {
                float v = dst[o + i];
                if (v > 0f) dst[o + i] = v / (v + 2.0f);
            }
        }
        int oVx = 4 * AREA, oVy = 5 * AREA;
        for (int i = 0; i < AREA; i++)
        {
            float d = wVel[i] + 0.5f;
            float vx = dst[oVx + i] / d;
            float vy = dst[oVy + i] / d;
            if (vx < -1f) vx = -1f; else if (vx > 1f) vx = 1f;
            if (vy < -1f) vy = -1f; else if (vy > 1f) vy = 1f;
            dst[oVx + i] = vx;
            dst[oVy + i] = vy;
        }
        for (int c = 6; c <= 8; c++)
        {
            int o = c * AREA;
            for (int i = 0; i < AREA; i++)
            {
                float v = dst[o + i];
                if (v > 1f) dst[o + i] = 1f;
                else if (v < 0f) dst[o + i] = 0f;
            }
        }
    }

    // O(1) bilinear lookup on a (W x H) output channel stored at map[chOff .. chOff + AREA - 1].
    public static float SampleBilinear(float[] map, int chOff, float x, float y)
    {
        if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)) return 0.5f;
        float fx = x * INV_CELL - 0.5f;
        float fy = y * INV_CELL - 0.5f;
        if (fx < 0f) fx = 0f; else if (fx > W - 1.001f) fx = W - 1.001f;
        if (fy < 0f) fy = 0f; else if (fy > H - 1.001f) fy = H - 1.001f;
        int ix = (int)fx;
        int iy = (int)fy;
        float tx = fx - ix;
        float ty = fy - iy;
        int r0 = chOff + iy * W + ix;
        int r1 = r0 + W;
        float v0 = map[r0] * (1f - tx) + map[r0 + 1] * tx;
        float v1 = map[r1] * (1f - tx) + map[r1 + 1] * tx;
        return v0 * (1f - ty) + v1 * ty;
    }
}

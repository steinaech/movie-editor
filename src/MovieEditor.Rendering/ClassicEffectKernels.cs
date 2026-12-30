using MovieEditor.Core;
using MovieEditor.Media;

namespace MovieEditor.Rendering;

/// <summary>
/// Clean, fast BGRA32 pixel kernels for classic Windows Movie Maker 6.0 video effects:
/// Film Age (Old/Older/Oldest), Pixelate, Posterize, Threshold, Edge Detection, Watercolor,
/// Sharpen, Hue Cycle, 3D Ripple, Dream, Fade In/Out (Black/White), Rotate / Spin 360,
/// Pan &amp; Zoom (Ease In/Out + Ken Burns), and Pop Art.
/// </summary>
internal static class ClassicEffectKernels
{
    public static bool TryApply(
        VideoFrame frame,
        EffectConfig config,
        double opacity,
        long framePtsFlicks,
        double clipProgress)
    {
        switch (config.Kind)
        {
            case VideoEffectKind.FilmAge:
                ApplyFilmAge(frame, config, opacity, framePtsFlicks);
                return true;
            case VideoEffectKind.Pixelate:
                ApplyPixelate(frame, config, opacity);
                return true;
            case VideoEffectKind.Posterize:
                ApplyPosterize(frame, config, opacity);
                return true;
            case VideoEffectKind.Threshold:
                ApplyThreshold(frame, config, opacity);
                return true;
            case VideoEffectKind.EdgeDetect:
                ApplyEdgeDetect(frame, config, opacity);
                return true;
            case VideoEffectKind.Watercolor:
                ApplyWatercolor(frame, config, opacity);
                return true;
            case VideoEffectKind.Sharpen:
                ApplySharpen(frame, config, opacity);
                return true;
            case VideoEffectKind.HueCycle:
                ApplyHueCycle(frame, config, opacity, clipProgress);
                return true;
            case VideoEffectKind.Ripple:
                ApplyRipple(frame, config, opacity, clipProgress);
                return true;
            case VideoEffectKind.Dream:
                ApplyDream(frame, config, opacity);
                return true;
            case VideoEffectKind.FadeColor:
                ApplyFadeColor(frame, config, opacity, clipProgress);
                return true;
            case VideoEffectKind.Rotate:
                ApplyRotate(frame, config, opacity, clipProgress);
                return true;
            case VideoEffectKind.PanZoom:
                ApplyPanZoom(frame, config, opacity, clipProgress);
                return true;
            case VideoEffectKind.PopArt:
                ApplyPopArt(frame, config, opacity);
                return true;
            default:
                return false;
        }
    }

    // ---- Film Age (Old / Older / Oldest): warm tint + flicker + vertical scratches + dust + frame jitter ----
    private static void ApplyFilmAge(VideoFrame frame, EffectConfig config, double opacity, long ptsFlicks)
    {
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;

        double age = config.GetParam("age", 2.0);
        double scratches = config.GetParam("scratches", 55.0) / 100.0 * opacity;
        double dust = config.GetParam("dust", 50.0) / 100.0 * opacity;
        double jitter = config.GetParam("jitter", 35.0) / 100.0 * opacity;
        double sepiaAmt = config.GetParam("sepia", 65.0) / 100.0 * opacity;

        uint frameSeed = (uint)((ptsFlicks / 23_520_000L) * 2654435761u) ^ 0x5A3C1B9Du;
        uint rng = frameSeed;

        // Continuous, proportional projector gate jitter (0% = still, 100% = heavy film reel shake)
        // Always advance rng consistently so changing jitter never shifts scratches/dust/flicker.
        double jRandX = NextFloat(ref rng) * 2.0 - 1.0;
        double jRandY = NextFloat(ref rng) * 2.0 - 1.0;
        double maxJitPx = jitter * (h * 0.045);
        double shiftX = jRandX * maxJitPx * 0.65;
        double shiftY = jRandY * maxJitPx;
        bool hasJitter = Math.Abs(shiftX) > 0.01 || Math.Abs(shiftY) > 0.01;

        byte[]? srcCopy = hasJitter ? (byte[])data.Clone() : null;
        byte[] sampled = new byte[4];

        // Slight projector brightness flicker
        double flicker = 1.0 + (NextFloat(ref rng) * 2.0 - 1.0) * (0.04 + age * 0.035) * opacity;
        int invSepia = (int)Math.Round((1.0 - sepiaAmt) * 256.0);
        int wSepia = 256 - invSepia;
        double grainAmp = (8.0 + age * 10.0) * opacity;

        for (int y = 0; y < h; y++)
        {
            double sy = Math.Clamp(y + shiftY, 0.0, h - 1);
            int dstRow = y * stride;

            // Darken top/bottom edges subtly for aged vignette feel
            double ny = (y / (double)Math.Max(1, h - 1)) * 2.0 - 1.0;
            double vEdge = ny * ny;

            for (int x = 0; x < w; x++)
            {
                int dIdx = dstRow + x * 4;

                double nx = (x / (double)Math.Max(1, w - 1)) * 2.0 - 1.0;
                double vig = 1.0 - Math.Min(0.45, (nx * nx + vEdge) * (0.14 + age * 0.05) * opacity);
                double scale = flicker * vig;

                int b, g, r;
                if (hasJitter)
                {
                    double sx = Math.Clamp(x + shiftX, 0.0, w - 1);
                    SampleBilinear(srcCopy!, w, h, stride, sx, sy, sampled, 0);
                    b = sampled[0];
                    g = sampled[1];
                    r = sampled[2];
                }
                else
                {
                    b = data[dIdx];
                    g = data[dIdx + 1];
                    r = data[dIdx + 2];
                }

                int sr = Math.Min(255, (int)(r * 0.393 + g * 0.769 + b * 0.189));
                int sg = Math.Min(255, (int)(r * 0.349 + g * 0.686 + b * 0.168));
                int sb = Math.Min(255, (int)(r * 0.272 + g * 0.534 + b * 0.131));

                int outB = (b * invSepia + sb * wSepia) >> 8;
                int outG = (g * invSepia + sg * wSepia) >> 8;
                int outR = (r * invSepia + sr * wSepia) >> 8;

                int n = (int)((NextFloat(ref rng) * 2.0 - 1.0) * grainAmp);
                data[dIdx] = ClampByte((int)(outB * scale) + n);
                data[dIdx + 1] = ClampByte((int)(outG * scale) + n);
                data[dIdx + 2] = ClampByte((int)(outR * scale) + n);
                data[dIdx + 3] = 255;
            }
        }

        // Vertical film scratches (characteristic Movie Maker look!)
        int scratchCount = (int)Math.Round(scratches * (2 + age * 3));
        for (int s = 0; s < scratchCount; s++)
        {
            int sx = (int)(NextFloat(ref rng) * w);
            if (sx < 0 || sx >= w) continue;
            bool bright = NextFloat(ref rng) > 0.35;
            int widthPx = NextFloat(ref rng) > 0.75 ? 2 : 1;
            int yStart = NextFloat(ref rng) > 0.5 ? 0 : (int)(NextFloat(ref rng) * h * 0.4);
            int yEnd = NextFloat(ref rng) > 0.5 ? h : Math.Min(h, yStart + (int)(h * (0.3 + NextFloat(ref rng) * 0.7)));
            double alpha = (0.25 + NextFloat(ref rng) * 0.5) * scratches;
            byte target = bright ? (byte)235 : (byte)24;

            for (int y = yStart; y < yEnd; y++)
            {
                int row = y * stride;
                for (int dx = 0; dx < widthPx && sx + dx < w; dx++)
                {
                    int idx = row + (sx + dx) * 4;
                    data[idx] = (byte)(data[idx] * (1.0 - alpha) + target * alpha);
                    data[idx + 1] = (byte)(data[idx + 1] * (1.0 - alpha) + target * alpha);
                    data[idx + 2] = (byte)(data[idx + 2] * (1.0 - alpha) + target * alpha);
                }
            }
        }

        // Dust specks / hair blotches
        int speckCount = (int)Math.Round(dust * (6 + age * 14));
        for (int k = 0; k < speckCount; k++)
        {
            int cx = (int)(NextFloat(ref rng) * w);
            int cy = (int)(NextFloat(ref rng) * h);
            int rad = Math.Max(1, (int)Math.Round((1 + NextFloat(ref rng) * (1.5 + age * 0.8)) * (h / 480.0)));
            byte val = NextFloat(ref rng) > 0.4 ? (byte)20 : (byte)230;
            double a = (0.35 + NextFloat(ref rng) * 0.45) * dust;
            int r2 = rad * rad;

            for (int dy = -rad; dy <= rad; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= h) continue;
                int row = y * stride;
                for (int dx = -rad; dx <= rad; dx++)
                {
                    if (dx * dx + dy * dy > r2) continue;
                    int x = cx + dx;
                    if (x < 0 || x >= w) continue;
                    int idx = row + x * 4;
                    data[idx] = (byte)(data[idx] * (1.0 - a) + val * a);
                    data[idx + 1] = (byte)(data[idx + 1] * (1.0 - a) + val * a);
                    data[idx + 2] = (byte)(data[idx + 2] * (1.0 - a) + val * a);
                }
            }
        }
    }

    // ---- Pixelate ----
    public static void ApplyPixelate(VideoFrame frame, EffectConfig config, double opacity)
    {
        double rawBlock = config.GetParam("blockSize", 12.0);
        int block = Math.Max(2, (int)Math.Round(rawBlock * Math.Max(0.25, frame.Height / 720.0)));
        ApplyPixelateBlockSize(frame, block, opacity);
    }

    internal static void ApplyPixelateBlockSize(VideoFrame frame, int block, double opacity)
    {
        if (block <= 1 || opacity <= 0.001) return;
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;
        int wEff = (int)Math.Round(opacity * 256.0);
        int wOrig = 256 - wEff;

        for (int by = 0; by < h; by += block)
        {
            int yEnd = Math.Min(h, by + block);
            for (int bx = 0; bx < w; bx += block)
            {
                int xEnd = Math.Min(w, bx + block);
                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;

                for (int y = by; y < yEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < xEnd; x++)
                    {
                        int idx = row + x * 4;
                        sumB += data[idx];
                        sumG += data[idx + 1];
                        sumR += data[idx + 2];
                        count++;
                    }
                }

                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);

                for (int y = by; y < yEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < xEnd; x++)
                    {
                        int idx = row + x * 4;
                        data[idx] = (byte)((data[idx] * wOrig + avgB * wEff) >> 8);
                        data[idx + 1] = (byte)((data[idx + 1] * wOrig + avgG * wEff) >> 8);
                        data[idx + 2] = (byte)((data[idx + 2] * wOrig + avgR * wEff) >> 8);
                        data[idx + 3] = 255;
                    }
                }
            }
        }
    }

    // ---- Posterize ----
    private static void ApplyPosterize(VideoFrame frame, EffectConfig config, double opacity)
    {
        int levels = Math.Clamp((int)Math.Round(config.GetParam("levels", 4.0)), 2, 16);
        int steps = levels - 1;
        byte[] lut = new byte[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (byte)Math.Round(Math.Round(i / 255.0 * steps) / steps * 255.0);

        byte[] data = frame.Data;
        int wEff = (int)Math.Round(opacity * 256.0);
        int wOrig = 256 - wEff;
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = (byte)((data[i] * wOrig + lut[data[i]] * wEff) >> 8);
            data[i + 1] = (byte)((data[i + 1] * wOrig + lut[data[i + 1]] * wEff) >> 8);
            data[i + 2] = (byte)((data[i + 2] * wOrig + lut[data[i + 2]] * wEff) >> 8);
            data[i + 3] = 255;
        }
    }

    // ---- Threshold ----
    private static void ApplyThreshold(VideoFrame frame, EffectConfig config, double opacity)
    {
        double cutoff = config.GetParam("cutoff", 128.0);
        double softness = config.GetParam("softness", 0.0);
        byte[] data = frame.Data;
        int wEff = (int)Math.Round(opacity * 256.0);
        int wOrig = 256 - wEff;

        for (int i = 0; i < data.Length; i += 4)
        {
            double luma = 0.114 * data[i] + 0.587 * data[i + 1] + 0.299 * data[i + 2];
            byte target;
            if (softness <= 0.5)
            {
                target = luma >= cutoff ? (byte)255 : (byte)0;
            }
            else
            {
                double t = Math.Clamp((luma - (cutoff - softness)) / (softness * 2.0), 0.0, 1.0);
                target = (byte)Math.Round(t * 255.0);
            }

            data[i] = (byte)((data[i] * wOrig + target * wEff) >> 8);
            data[i + 1] = (byte)((data[i + 1] * wOrig + target * wEff) >> 8);
            data[i + 2] = (byte)((data[i + 2] * wOrig + target * wEff) >> 8);
            data[i + 3] = 255;
        }
    }

    // ---- Edge Detection (Sobel) ----
    private static void ApplyEdgeDetect(VideoFrame frame, EffectConfig config, double opacity)
    {
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;
        if (w < 3 || h < 3) return;

        double strength = config.GetParam("strength", 140.0) / 100.0;
        double blend = config.GetParam("blend", 0.0) / 100.0;
        byte[] luma = new byte[w * h];

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            int lRow = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x * 4;
                luma[lRow + x] = (byte)((data[idx] * 29 + data[idx + 1] * 150 + data[idx + 2] * 77) >> 8);
            }
        }

        int wEff = (int)Math.Round(opacity * 256.0);
        int wOrig = 256 - wEff;

        for (int y = 1; y < h - 1; y++)
        {
            int dstRow = y * stride;
            int r0 = (y - 1) * w;
            int r1 = y * w;
            int r2 = (y + 1) * w;
            for (int x = 1; x < w - 1; x++)
            {
                int gx = -luma[r0 + x - 1] + luma[r0 + x + 1]
                       - 2 * luma[r1 + x - 1] + 2 * luma[r1 + x + 1]
                       - luma[r2 + x - 1] + luma[r2 + x + 1];
                int gy = -luma[r0 + x - 1] - 2 * luma[r0 + x] - luma[r0 + x + 1]
                       + luma[r2 + x - 1] + 2 * luma[r2 + x] + luma[r2 + x + 1];

                int mag = Math.Min(255, (int)((Math.Abs(gx) + Math.Abs(gy)) * 0.5 * strength));
                int idx = dstRow + x * 4;

                int eb = blend > 0.001 ? ClampByte((int)(data[idx] * blend + mag * (1.0 - blend))) : mag;
                int eg = blend > 0.001 ? ClampByte((int)(data[idx + 1] * blend + mag * (1.0 - blend))) : mag;
                int er = blend > 0.001 ? ClampByte((int)(data[idx + 2] * blend + mag * (1.0 - blend))) : mag;

                data[idx] = (byte)((data[idx] * wOrig + eb * wEff) >> 8);
                data[idx + 1] = (byte)((data[idx + 1] * wOrig + eg * wEff) >> 8);
                data[idx + 2] = (byte)((data[idx + 2] * wOrig + er * wEff) >> 8);
                data[idx + 3] = 255;
            }
        }
    }

    // ---- Watercolor (Fast Kuwahara 4-quadrant painterly filter) ----
    private static void ApplyWatercolor(VideoFrame frame, EffectConfig config, double opacity)
    {
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;

        int rad = Math.Clamp((int)Math.Round(config.GetParam("radius", 3.0) * Math.Max(0.75, h / 480.0)), 2, 6);
        double strength = config.GetParam("strength", 100.0) / 100.0 * opacity;
        if (strength <= 0.001) return;

        // Build integral images of B, G, R, Luma, Luma^2 for O(1) Kuwahara quadrant queries!
        int iw = w + 1;
        int ih = h + 1;
        long[] intB = new long[iw * ih];
        long[] intG = new long[iw * ih];
        long[] intR = new long[iw * ih];
        long[] intL = new long[iw * ih];
        long[] intL2 = new long[iw * ih];

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            long rB = 0, rG = 0, rR = 0, rL = 0, rL2 = 0;
            int curRow = (y + 1) * iw;
            int prevRow = y * iw;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x * 4;
                int b = data[idx], g = data[idx + 1], r = data[idx + 2];
                int l = (b * 29 + g * 150 + r * 77) >> 8;
                rB += b; rG += g; rR += r; rL += l; rL2 += (long)l * l;
                int ci = curRow + x + 1;
                int pi = prevRow + x + 1;
                intB[ci] = intB[pi] + rB;
                intG[ci] = intG[pi] + rG;
                intR[ci] = intR[pi] + rR;
                intL[ci] = intL[pi] + rL;
                intL2[ci] = intL2[pi] + rL2;
            }
        }

        int wEff = (int)Math.Round(strength * 256.0);
        int wOrig = 256 - wEff;

        for (int y = 0; y < h; y++)
        {
            int dstRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                double bestVar = double.MaxValue;
                int bestB = 0, bestG = 0, bestR = 0;

                // Evaluate 4 overlapping quadrants around (x, y)
                for (int q = 0; q < 4; q++)
                {
                    int x0 = q is 0 or 2 ? Math.Max(0, x - rad) : x;
                    int x1 = q is 0 or 2 ? x : Math.Min(w - 1, x + rad);
                    int y0 = q is 0 or 1 ? Math.Max(0, y - rad) : y;
                    int y1 = q is 0 or 1 ? y : Math.Min(h - 1, y + rad);

                    int count = (x1 - x0 + 1) * (y1 - y0 + 1);
                    int a = y0 * iw + x0;
                    int b = y0 * iw + (x1 + 1);
                    int c = (y1 + 1) * iw + x0;
                    int d = (y1 + 1) * iw + (x1 + 1);

                    long sumL = intL[d] - intL[b] - intL[c] + intL[a];
                    long sumL2 = intL2[d] - intL2[b] - intL2[c] + intL2[a];
                    double meanL = (double)sumL / count;
                    double varL = (double)sumL2 / count - meanL * meanL;

                    if (varL < bestVar)
                    {
                        bestVar = varL;
                        bestB = (int)((intB[d] - intB[b] - intB[c] + intB[a]) / count);
                        bestG = (int)((intG[d] - intG[b] - intG[c] + intG[a]) / count);
                        bestR = (int)((intR[d] - intR[b] - intR[c] + intR[a]) / count);
                    }
                }

                int idx = dstRow + x * 4;
                // Subtle watercolor pigment wash quantization + gentle warm-paper lift
                int qb = ((bestB + 8) / 18) * 18;
                int qg = ((bestG + 8) / 18) * 18;
                int qr = ((bestR + 8) / 18) * 18;
                int wb = Math.Min(255, (bestB * 2 + qb) / 3 + 4);
                int wg = Math.Min(255, (bestG * 2 + qg) / 3 + 4);
                int wr = Math.Min(255, (bestR * 2 + qr) / 3 + 5);

                data[idx] = (byte)((data[idx] * wOrig + wb * wEff) >> 8);
                data[idx + 1] = (byte)((data[idx + 1] * wOrig + wg * wEff) >> 8);
                data[idx + 2] = (byte)((data[idx + 2] * wOrig + wr * wEff) >> 8);
                data[idx + 3] = 255;
            }
        }
    }

    // ---- Sharpen (Unsharp Mask) ----
    private static void ApplySharpen(VideoFrame frame, EffectConfig config, double opacity)
    {
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;
        if (w < 3 || h < 3) return;

        double amt = (config.GetParam("amount", 110.0) / 100.0) * opacity;
        if (amt <= 0.001) return;

        byte[] copy = (byte[])data.Clone();

        for (int y = 1; y < h - 1; y++)
        {
            int rPrev = (y - 1) * stride;
            int rCur = y * stride;
            int rNext = (y + 1) * stride;
            for (int x = 1; x < w - 1; x++)
            {
                int off = x * 4;
                int cIdx = rCur + off;
                for (int ch = 0; ch < 3; ch++)
                {
                    int center = copy[cIdx + ch];
                    int blur = (copy[rPrev + off + ch] + copy[rNext + off + ch]
                              + copy[rCur + off - 4 + ch] + copy[rCur + off + 4 + ch]) >> 2;
                    int sharp = center + (int)((center - blur) * amt);
                    data[cIdx + ch] = ClampByte(sharp);
                }
                data[cIdx + 3] = 255;
            }
        }
    }

    // ---- Hue Cycle (Full-spectrum HSV rotation across clip duration) ----
    private static void ApplyHueCycle(VideoFrame frame, EffectConfig config, double opacity, double clipProgress)
    {
        double cycles = config.GetParam("cycles", 1.0);
        double startHue = config.GetParam("startHue", 0.0);
        double shiftDeg = (startHue + clipProgress * cycles * 360.0) % 360.0;
        if (shiftDeg < 0) shiftDeg += 360.0;

        // Fast orthonormal RGB hue-rotation matrix (preserves luminance & saturation cleanly!)
        double rad = shiftDeg * Math.PI / 180.0;
        double cosA = Math.Cos(rad);
        double sinA = Math.Sin(rad);
        double sqrt13 = Math.Sqrt(1.0 / 3.0);

        double m00 = cosA + (1.0 - cosA) / 3.0;
        double m01 = (1.0 - cosA) / 3.0 - sqrt13 * sinA;
        double m02 = (1.0 - cosA) / 3.0 + sqrt13 * sinA;
        double m10 = (1.0 - cosA) / 3.0 + sqrt13 * sinA;
        double m11 = cosA + (1.0 - cosA) / 3.0;
        double m12 = (1.0 - cosA) / 3.0 - sqrt13 * sinA;
        double m20 = (1.0 - cosA) / 3.0 - sqrt13 * sinA;
        double m21 = (1.0 - cosA) / 3.0 + sqrt13 * sinA;
        double m22 = cosA + (1.0 - cosA) / 3.0;

        byte[] data = frame.Data;
        int wEff = (int)Math.Round(opacity * 256.0);
        int wOrig = 256 - wEff;

        for (int i = 0; i < data.Length; i += 4)
        {
            double b = data[i];
            double g = data[i + 1];
            double r = data[i + 2];

            int nr = ClampByte((int)(r * m00 + g * m01 + b * m02));
            int ng = ClampByte((int)(r * m10 + g * m11 + b * m12));
            int nb = ClampByte((int)(r * m20 + g * m21 + b * m22));

            data[i] = (byte)((data[i] * wOrig + nb * wEff) >> 8);
            data[i + 1] = (byte)((data[i + 1] * wOrig + ng * wEff) >> 8);
            data[i + 2] = (byte)((data[i + 2] * wOrig + nr * wEff) >> 8);
            data[i + 3] = 255;
        }
    }

    // ---- 3D Ripple (animated concentric water wave refraction + specular highlight) ----
    private static void ApplyRipple(VideoFrame frame, EffectConfig config, double opacity, double clipProgress)
    {
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;
        byte[] src = (byte[])data.Clone();

        double amp = config.GetParam("amplitude", 10.0) * Math.Max(0.3, h / 480.0) * opacity;
        double freq = config.GetParam("frequency", 5.0);
        double speed = config.GetParam("speed", 2.0);
        double phase = clipProgress * speed * Math.PI * 6.0;

        double cx = w * 0.5;
        double cy = h * 0.5;
        double maxR = Math.Sqrt(cx * cx + cy * cy);

        for (int y = 0; y < h; y++)
        {
            int dstRow = y * stride;
            double dy = y - cy;
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double normR = dist / maxR;
                double waveArg = normR * freq * Math.PI * 2.0 - phase;
                double envelope = Math.Exp(-normR * 1.1);
                double disp = Math.Sin(waveArg) * amp * envelope;
                double slope = Math.Cos(waveArg) * envelope * opacity * 18.0;

                double ux = dist > 0.001 ? dx / dist : 0.0;
                double uy = dist > 0.001 ? dy / dist : 0.0;

                int sx = Math.Clamp((int)Math.Round(x + ux * disp), 0, w - 1);
                int sy = Math.Clamp((int)Math.Round(y + uy * disp), 0, h - 1);

                int sIdx = sy * stride + sx * 4;
                int dIdx = dstRow + x * 4;
                int spec = (int)slope;

                data[dIdx] = ClampByte(src[sIdx] + spec);
                data[dIdx + 1] = ClampByte(src[sIdx + 1] + spec);
                data[dIdx + 2] = ClampByte(src[sIdx + 2] + spec);
                data[dIdx + 3] = 255;
            }
        }
    }

    // ---- Dream (classic soft glow bloom: blurred bright screen blend) ----
    private static void ApplyDream(VideoFrame frame, EffectConfig config, double opacity)
    {
        double glow = config.GetParam("glow", 65.0) / 100.0 * opacity;
        if (glow <= 0.001) return;

        int radius = Math.Clamp((int)Math.Round(config.GetParam("radius", 10.0) * Math.Max(0.3, frame.Height / 480.0)), 2, 24);
        byte[] orig = (byte[])frame.Data.Clone();

        // Blur frame in-place, then screen-blend back with original!
        var blurCfg = EffectCatalog.CreateDefault(VideoEffectKind.Blur);
        blurCfg.SetParam("radius", radius);
        FrameCompositor.ApplyEffect(frame, blurCfg, 1.0, 0);

        byte[] data = frame.Data;
        int wGlow = (int)Math.Round(glow * 256.0);
        int wBase = 256 - wGlow;

        for (int i = 0; i < data.Length; i += 4)
        {
            // Screen blend: 255 - ((255 - orig) * (255 - blurred) / 255)
            int sb = 255 - (((255 - orig[i]) * (255 - data[i])) >> 8);
            int sg = 255 - (((255 - orig[i + 1]) * (255 - data[i + 1])) >> 8);
            int sr = 255 - (((255 - orig[i + 2]) * (255 - data[i + 2])) >> 8);

            data[i] = (byte)((orig[i] * wBase + sb * wGlow) >> 8);
            data[i + 1] = (byte)((orig[i + 1] * wBase + sg * wEffClamp(wGlow)) >> 8);
            data[i + 2] = (byte)((orig[i + 2] * wBase + sr * wGlow) >> 8);
            data[i + 3] = 255;
        }
    }

    private static int wEffClamp(int v) => Math.Clamp(v, 0, 256);

    // ---- Fade In / Out from Black or White ----
    private static void ApplyFadeColor(VideoFrame frame, EffectConfig config, double opacity, double clipProgress)
    {
        bool fadeOut = config.GetParam("fadeOut", 0.0) >= 0.5;
        bool toWhite = config.GetParam("toWhite", 0.0) >= 0.5;
        double easing = config.GetParam("easing", 25.0) / 100.0;

        double p = Math.Clamp(clipProgress, 0.0, 1.0);
        if (easing > 0.001)
        {
            double smooth = p * p * (3.0 - 2.0 * p);
            p = p + (smooth - p) * easing;
        }

        // Amount of target solid color [0..1]
        double colorMix = (fadeOut ? p : (1.0 - p)) * opacity;
        if (colorMix <= 0.001) return;

        int wCol = (int)Math.Round(colorMix * 256.0);
        int wSrc = 256 - wCol;
        int colVal = toWhite ? 255 : 0;

        byte[] data = frame.Data;
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = (byte)((data[i] * wSrc + colVal * wCol) >> 8);
            data[i + 1] = (byte)((data[i + 1] * wSrc + colVal * wCol) >> 8);
            data[i + 2] = (byte)((data[i + 2] * wSrc + colVal * wCol) >> 8);
            data[i + 3] = 255;
        }
    }

    // ---- Rotate 90 / 180 / 270 / Spin 360 ----
    private static void ApplyRotate(VideoFrame frame, EffectConfig config, double opacity, double clipProgress)
    {
        double baseAngle = config.GetParam("angle", 90.0);
        double spinTurns = config.GetParam("spinTurns", 0.0);
        double totalDeg = (baseAngle + spinTurns * 360.0 * clipProgress) % 360.0;
        if (totalDeg < 0) totalDeg += 360.0;
        if (Math.Abs(totalDeg) < 0.01 || Math.Abs(totalDeg - 360.0) < 0.01) return;

        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;
        byte[] src = (byte[])data.Clone();

        // Fast exact 180° path
        if (Math.Abs(totalDeg - 180.0) < 0.05)
        {
            for (int y = 0; y < h; y++)
            {
                int dstRow = y * stride;
                int srcRow = (h - 1 - y) * stride;
                for (int x = 0; x < w; x++)
                {
                    int sIdx = srcRow + (w - 1 - x) * 4;
                    int dIdx = dstRow + x * 4;
                    data[dIdx] = src[sIdx];
                    data[dIdx + 1] = src[sIdx + 1];
                    data[dIdx + 2] = src[sIdx + 2];
                    data[dIdx + 3] = 255;
                }
            }
            return;
        }

        // General smooth bilinear rotation around center (handles 90°, 270°, and Spin 360 cleanly!)
        double rad = -totalDeg * Math.PI / 180.0;
        double cosA = Math.Cos(rad);
        double sinA = Math.Sin(rad);

        // For 90° / 270° fit the rotated image cleanly inside the frame so nothing is cropped off!
        double fitScale = 1.0;
        if (spinTurns <= 0.01 && (Math.Abs(totalDeg - 90.0) < 1.0 || Math.Abs(totalDeg - 270.0) < 1.0))
        {
            fitScale = Math.Max((double)w / Math.Max(1, h), (double)h / Math.Max(1, w));
        }

        double cx = (w - 1) * 0.5;
        double cy = (h - 1) * 0.5;

        for (int y = 0; y < h; y++)
        {
            int dstRow = y * stride;
            double dy = (y - cy) * fitScale;
            for (int x = 0; x < w; x++)
            {
                double dx = (x - cx) * fitScale;
                double sx = cx + dx * cosA - dy * sinA;
                double sy = cy + dx * sinA + dy * cosA;
                int dIdx = dstRow + x * 4;

                if (sx >= 0 && sx <= w - 1 && sy >= 0 && sy <= h - 1)
                {
                    SampleBilinear(src, w, h, stride, sx, sy, data, dIdx);
                }
                else
                {
                    data[dIdx] = 0;
                    data[dIdx + 1] = 0;
                    data[dIdx + 2] = 0;
                    data[dIdx + 3] = 255;
                }
            }
        }
    }

    // ---- Pan & Zoom (Ease In/Out + all 19 Ken Burns presets) ----
    private static void ApplyPanZoom(VideoFrame frame, EffectConfig config, double opacity, double clipProgress)
    {
        double startZoom = config.GetParam("startZoom", 100.0) / 100.0;
        double endZoom = config.GetParam("endZoom", 135.0) / 100.0;
        double startX = config.GetParam("startX", 0.0) / 100.0;
        double startY = config.GetParam("startY", 0.0) / 100.0;
        double endX = config.GetParam("endX", 0.0) / 100.0;
        double endY = config.GetParam("endY", 0.0) / 100.0;

        double p = Math.Clamp(clipProgress, 0.0, 1.0);
        // Gentle S-curve easing for classic Movie Maker Ease In/Out feel
        double smooth = p * p * (3.0 - 2.0 * p);
        p = p * 0.5 + smooth * 0.5;

        double zoom = 1.0 + ((startZoom + (endZoom - startZoom) * p) - 1.0) * opacity;
        if (zoom <= 1.001 && Math.Abs(startX) < 0.001 && Math.Abs(endX) < 0.001 && Math.Abs(startY) < 0.001 && Math.Abs(endY) < 0.001)
            return;

        double fx = (startX + (endX - startX) * p) * opacity;
        double fy = (startY + (endY - startY) * p) * opacity;

        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;
        byte[] data = frame.Data;
        byte[] src = (byte[])data.Clone();

        double viewW = w / Math.Max(1.0, zoom);
        double viewH = h / Math.Max(1.0, zoom);
        double maxPanX = (w - viewW) * 0.5;
        double maxPanY = (h - viewH) * 0.5;
        double originX = (w - viewW) * 0.5 + fx * maxPanX;
        double originY = (h - viewH) * 0.5 + fy * maxPanY;

        double stepX = viewW / Math.Max(1, w - 1);
        double stepY = viewH / Math.Max(1, h - 1);

        for (int y = 0; y < h; y++)
        {
            double sy = Math.Clamp(originY + y * stepY, 0, h - 1);
            int dstRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                double sx = Math.Clamp(originX + x * stepX, 0, w - 1);
                SampleBilinear(src, w, h, stride, sx, sy, data, dstRow + x * 4);
            }
        }
    }

    // ---- Pop Art (Bold high-contrast Warhol-style color bands) ----
    private static void ApplyPopArt(VideoFrame frame, EffectConfig config, double opacity)
    {
        double intensity = config.GetParam("intensity", 100.0) / 100.0 * opacity;
        double satBoost = config.GetParam("saturation", 140.0) / 100.0;
        if (intensity <= 0.001) return;

        int wEff = (int)Math.Round(intensity * 256.0);
        int wOrig = 256 - wEff;
        byte[] data = frame.Data;

        for (int i = 0; i < data.Length; i += 4)
        {
            int b = data[i], g = data[i + 1], r = data[i + 2];
            int luma = (b * 29 + g * 150 + r * 77) >> 8;

            // Boost saturation and quantize into bold pop-art bands
            int br = ClampByte((int)(luma + (r - luma) * satBoost));
            int bg = ClampByte((int)(luma + (g - luma) * satBoost));
            int bb = ClampByte((int)(luma + (b - luma) * satBoost));

            int pr, pg, pb;
            if (luma < 64) { pr = 30; pg = 15; pb = 75; }
            else if (luma < 128) { pr = Math.Max(br, 200); pg = bg / 3; pb = Math.Max(bb, 150); }
            else if (luma < 192) { pr = Math.Min(255, br + 60); pg = Math.Max(bg, 195); pb = bb / 3; }
            else { pr = 255; pg = 248; pb = Math.Max(190, bb); }

            data[i] = (byte)((b * wOrig + pb * wEff) >> 8);
            data[i + 1] = (byte)((g * wOrig + pg * wEff) >> 8);
            data[i + 2] = (byte)((r * wOrig + pr * wEff) >> 8);
            data[i + 3] = 255;
        }
    }

    internal static void SampleBilinear(byte[] src, int w, int h, int stride, double sx, double sy, byte[] dst, int dIdx)
    {
        int x0 = (int)sx;
        int y0 = (int)sy;
        int x1 = Math.Min(w - 1, x0 + 1);
        int y1 = Math.Min(h - 1, y0 + 1);
        double fx = sx - x0;
        double fy = sy - y0;

        int i00 = y0 * stride + x0 * 4;
        int i10 = y0 * stride + x1 * 4;
        int i01 = y1 * stride + x0 * 4;
        int i11 = y1 * stride + x1 * 4;

        double w00 = (1.0 - fx) * (1.0 - fy);
        double w10 = fx * (1.0 - fy);
        double w01 = (1.0 - fx) * fy;
        double w11 = fx * fy;

        dst[dIdx] = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11);
        dst[dIdx + 1] = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11);
        dst[dIdx + 2] = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11);
        dst[dIdx + 3] = 255;
    }

    private static float NextFloat(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state & 0x00FFFFFF) / 16777216.0f;
    }

    private static byte ClampByte(int v) => v < 0 ? (byte)0 : (v > 255 ? (byte)255 : (byte)v);
}

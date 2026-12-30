using MovieEditor.Core;
using MovieEditor.Media;

namespace MovieEditor.Rendering;

/// <summary>
/// Clean, fast BGRA32 transition kernels covering all 63 classic Windows Movie Maker 6.0 transitions:
/// Dissolve (Standard/Rough/Vertical), Pixelate, Bars, Checkerboard, SMPTE Wipes (Split, Diagonal,
/// Box Out, Cross Out, Bow Tie, Filled V, Zig Zag, Inset, Rectangle, Diamond, Circle/Circles/Iris,
/// Eye, Star/Stars, Heart, Keyhole, Wheel, Sweep, Fan/Swinging Door), Vertical Slide, Shrink In,
/// Spin, 3D Flip, Roll, Page Curl, Shatter, and Whirlwind.
/// </summary>
internal static class ClassicTransitionKernels
{
    public static bool TryBlend(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        switch (config.Kind)
        {
            case TransitionType.SlideLeft when config.GetParam("vertical", 0.0) >= 0.5:
                ApplyVerticalSlide(a, b, p, config);
                return true;

            case TransitionType.Dissolve:
                ApplyDissolve(a, b, p, config);
                return true;

            case TransitionType.PixelateTransition:
                ApplyPixelateTransition(a, b, p, config);
                return true;

            case TransitionType.Bars:
            case TransitionType.Checkerboard:
            case TransitionType.SplitHorizontal:
            case TransitionType.SplitVertical:
            case TransitionType.DiagonalWipe:
            case TransitionType.DiagonalBoxOut:
            case TransitionType.DiagonalCrossOut:
            case TransitionType.BowTie:
            case TransitionType.FilledV:
            case TransitionType.ZigZag:
            case TransitionType.Inset:
            case TransitionType.Rectangle:
            case TransitionType.Diamond:
            case TransitionType.Circle:
            case TransitionType.Eye:
            case TransitionType.Star:
            case TransitionType.Heart:
            case TransitionType.Keyhole:
            case TransitionType.Wheel:
            case TransitionType.Sweep:
            case TransitionType.Fan:
                ApplyMaskTransition(a, b, p, config);
                return true;

            case TransitionType.ShrinkIn:
                ApplyShrinkIn(a, b, p, config);
                return true;

            case TransitionType.Spin:
                ApplySpin(a, b, p, config);
                return true;

            case TransitionType.Flip:
                ApplyFlip(a, b, p, config);
                return true;

            case TransitionType.Roll:
                ApplyRoll(a, b, p, config);
                return true;

            case TransitionType.PageCurl:
                ApplyPageCurl(a, b, p, config);
                return true;

            case TransitionType.Shatter:
                ApplyShatter(a, b, p, config);
                return true;

            case TransitionType.Whirlwind:
                ApplyWhirlwind(a, b, p, config);
                return true;

            default:
                return false;
        }
    }

    // ---- Vertical Slide (Slide, Up Center) ----
    private static void ApplyVerticalSlide(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int h = a.Height;
        int stride = a.Stride;
        int shiftRows = Math.Clamp((int)Math.Round(h * p), 1, h - 1);
        int keepRows = h - shiftRows;
        bool push = config.GetParam("push", 1.0) >= 0.5;
        bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
        byte[] da = a.Data;
        byte[] db = b.Data;

        if (!reverse)
        {
            // Incoming slides UP from bottom
            if (push)
                Buffer.BlockCopy(da, shiftRows * stride, da, 0, keepRows * stride);
            Buffer.BlockCopy(db, 0, da, keepRows * stride, shiftRows * stride);
        }
        else
        {
            // Incoming slides DOWN from top
            if (push)
            {
                for (int y = h - 1; y >= shiftRows; y--)
                    Buffer.BlockCopy(da, (y - shiftRows) * stride, da, y * stride, stride);
            }
            Buffer.BlockCopy(db, keepRows * stride, da, 0, shiftRows * stride);
        }
    }

    // ---- Dissolve (Fine / Rough / Vertical) ----
    private static void ApplyDissolve(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        byte[] da = a.Data;
        byte[] db = b.Data;

        double scale = Math.Max(0.25, h / 480.0);
        int cell = Math.Max(1, (int)Math.Round(config.GetParam("grainSize", 3.0) * scale));
        bool vertical = config.GetParam("vertical", 0.0) >= 0.5;
        int cellY = vertical ? Math.Max(cell * 8, h / 12) : cell;
        double edgeSoft = 0.06;

        for (int y = 0; y < h; y++)
        {
            int cy = y / cellY;
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int cx = x / cell;
                double thresh = Hash01(cx, cy);
                double t = Math.Clamp((p * (1.0 + edgeSoft) - thresh) / edgeSoft, 0.0, 1.0);
                if (t <= 0.0) continue;
                int idx = row + x * 4;
                if (t >= 1.0)
                {
                    da[idx] = db[idx];
                    da[idx + 1] = db[idx + 1];
                    da[idx + 2] = db[idx + 2];
                    da[idx + 3] = 255;
                }
                else
                {
                    BlendPixel(da, db, idx, t);
                }
            }
        }
    }

    // ---- Pixelate Transition (pixelate up -> crossfade -> depixelate) ----
    private static void ApplyPixelateTransition(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        double maxBlock = config.GetParam("maxBlock", 32.0) * Math.Max(0.3, a.Height / 720.0);
        double peak = Math.Sin(p * Math.PI); // 0 -> 1 at 0.5 -> 0
        int block = Math.Max(1, (int)Math.Round(1.0 + peak * maxBlock));

        byte[] dbCopy = (byte[])b.Data.Clone();
        var tmpB = new VideoFrame(b.Width, b.Height);
        Buffer.BlockCopy(dbCopy, 0, tmpB.Data, 0, dbCopy.Length);

        if (block > 1)
        {
            ClassicEffectKernels.ApplyPixelateBlockSize(a, block, 1.0);
            ClassicEffectKernels.ApplyPixelateBlockSize(tmpB, block, 1.0);
        }

        int wB = (int)Math.Round(p * 256.0);
        int wA = 256 - wB;
        byte[] da = a.Data;
        byte[] tb = tmpB.Data;
        for (int i = 0; i < da.Length; i += 4)
        {
            da[i] = (byte)((da[i] * wA + tb[i] * wB) >> 8);
            da[i + 1] = (byte)((da[i + 1] * wA + tb[i + 1] * wB) >> 8);
            da[i + 2] = (byte)((da[i + 2] * wA + tb[i + 2] * wB) >> 8);
            da[i + 3] = 255;
        }
    }

    // ---- Unified SMPTE / Shape / Radial / Pattern Mask Evaluator ----
    private static void ApplyMaskTransition(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        byte[] da = a.Data;
        byte[] db = b.Data;

        double aspect = (double)w / Math.Max(1, h);
        double featherNorm = Math.Max(0.002, (config.GetParam("feather", 8.0) / 720.0));
        bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
        TransitionType kind = config.Kind;

        // Pre-fetch per-kind parameters outside the pixel loop
        int barsCount = Math.Max(2, (int)Math.Round(config.GetParam("count", 12.0)));
        bool verticalFlag = config.GetParam("vertical", 0.0) >= 0.5;
        int checkCols = Math.Max(2, (int)Math.Round(config.GetParam("columns", 8.0)));
        int checkRows = Math.Max(2, (int)Math.Round(config.GetParam("rows", 6.0)));
        int dir = (int)Math.Round(config.GetParam("direction", 0.0));
        int teeth = Math.Max(2, (int)Math.Round(config.GetParam("teeth", 6.0)));
        int corner = (int)Math.Round(config.GetParam("corner", 0.0));
        int tiles = Math.Max(1, (int)Math.Round(config.GetParam("tiles", 1.0)));
        int starPoints = Math.Max(4, (int)Math.Round(config.GetParam("points", 5.0)));
        int spokes = Math.Max(1, (int)Math.Round(config.GetParam("spokes", 4.0)));
        bool outward = config.GetParam("outward", 0.0) >= 0.5;
        int fanMode = (int)Math.Round(config.GetParam("mode", 0.0));

        double invW = 1.0 / Math.Max(1, w - 1);
        double invH = 1.0 / Math.Max(1, h - 1);
        double thresh = p * (1.0 + featherNorm) - featherNorm * 0.5;

        for (int y = 0; y < h; y++)
        {
            double v = y * invH; // [0..1]
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                double u = x * invW; // [0..1]

                double m = EvaluateMask(
                    kind, u, v, aspect,
                    barsCount, verticalFlag, checkCols, checkRows,
                    dir, teeth, corner, tiles, starPoints, spokes, outward, fanMode);

                if (reverse) m = 1.0 - m;

                double t = Math.Clamp((thresh - m) / featherNorm + 0.5, 0.0, 1.0);
                if (t <= 0.0) continue;

                int idx = row + x * 4;
                if (t >= 1.0)
                {
                    da[idx] = db[idx];
                    da[idx + 1] = db[idx + 1];
                    da[idx + 2] = db[idx + 2];
                    da[idx + 3] = 255;
                }
                else
                {
                    BlendPixel(da, db, idx, t);
                }
            }
        }
    }

    /// <summary>
    /// Returns a normalized transition reveal threshold m in [0..1]:
    /// pixels with smaller m transition to incoming clip B first!
    /// </summary>
    private static double EvaluateMask(
        TransitionType kind,
        double u,
        double v,
        double aspect,
        int barsCount,
        bool verticalFlag,
        int checkCols,
        int checkRows,
        int dir,
        int teeth,
        int corner,
        int tiles,
        int starPoints,
        int spokes,
        bool outward,
        int fanMode)
    {
        double cx = u - 0.5;
        double cy = v - 0.5;
        double ax = cx * aspect;

        switch (kind)
        {
            case TransitionType.Bars:
            {
                double coord = verticalFlag ? u * barsCount : v * barsCount;
                int barIdx = (int)Math.Floor(coord);
                double local = coord - barIdx;
                // Stagger bars slightly so they sweep smoothly like classic Movie Maker Bars
                double stagger = Hash01(barIdx, 17) * 0.45;
                return Math.Clamp(stagger + local * 0.55, 0.0, 1.0);
            }

            case TransitionType.Checkerboard:
            {
                int col = Math.Min(checkCols - 1, (int)(u * checkCols));
                int row = Math.Min(checkRows - 1, (int)(v * checkRows));
                double localX = (u * checkCols) - col;
                bool odd = ((col + row) & 1) == 1;
                // Classic Checkerboard Across: even tiles sweep across in first half, odd tiles in second half
                return odd ? (0.45 + localX * 0.55) : (localX * 0.55);
            }

            case TransitionType.SplitHorizontal: // SMPTE 22: opens vertically from center horizontal line
                return Math.Abs(cy) * 2.0;

            case TransitionType.SplitVertical: // SMPTE 21: opens horizontally from center vertical line
                return Math.Abs(cx) * 2.0;

            case TransitionType.DiagonalWipe: // SMPTE 41: Down Right
                return (u + v) * 0.5;

            case TransitionType.DiagonalBoxOut: // SMPTE 48: opposing diagonal quadrants
            {
                double d1 = Math.Abs(u - v);
                double d2 = Math.Abs(u + v - 1.0);
                return Math.Min(d1, d2);
            }

            case TransitionType.DiagonalCrossOut: // SMPTE 47: diagonal X cross expanding outward
            {
                double d1 = Math.Abs(u - v);
                double d2 = Math.Abs(u + v - 1.0);
                return Math.Min(d1, d2) * 1.15;
            }

            case TransitionType.BowTie: // SMPTE 43/44
            {
                double absX = Math.Abs(cx);
                double absY = Math.Abs(cy);
                double angle = Math.Atan2(verticalFlag ? absX : absY, verticalFlag ? absY : absX);
                return angle / (Math.PI * 0.5);
            }

            case TransitionType.FilledV: // SMPTE 61-64
            {
                return dir switch
                {
                    1 => ((1.0 - v) + Math.Abs(cx)) / 1.5,         // Up
                    2 => ((1.0 - u) + Math.Abs(cy)) / 1.5,         // Left
                    3 => (u + Math.Abs(cy)) / 1.5,                 // Right
                    _ => (v + Math.Abs(cx)) / 1.5                  // Down
                };
            }

            case TransitionType.ZigZag: // SMPTE 73/74
            {
                if (!verticalFlag)
                {
                    double zig = Math.Abs(((v * teeth) % 1.0) * 2.0 - 1.0) * 0.12;
                    return Math.Clamp((u + zig) / 1.12, 0.0, 1.0);
                }
                else
                {
                    double zig = Math.Abs(((u * teeth) % 1.0) * 2.0 - 1.0) * 0.12;
                    return Math.Clamp((v + zig) / 1.12, 0.0, 1.0);
                }
            }

            case TransitionType.Inset: // SMPTE 3-6 (expanding rectangle from a corner)
            {
                return corner switch
                {
                    1 => Math.Max(1.0 - u, v),          // Down Left (from Top Right)
                    2 => Math.Max(1.0 - u, 1.0 - v),    // Up Left (from Bottom Right)
                    3 => Math.Max(u, 1.0 - v),          // Up Right (from Bottom Left)
                    _ => Math.Max(u, v)                 // Down Right (from Top Left)
                };
            }

            case TransitionType.Rectangle: // SMPTE 101
                return Math.Max(Math.Abs(cx), Math.Abs(cy)) * 2.0;

            case TransitionType.Diamond: // SMPTE 102
                return Math.Abs(cx) + Math.Abs(cy);

            case TransitionType.Circle: // SMPTE 119 (Circle, Iris, or tiled Circles!)
            {
                if (tiles <= 1)
                {
                    double maxR = Math.Sqrt((0.5 * aspect) * (0.5 * aspect) + 0.25);
                    return Math.Sqrt(ax * ax + cy * cy) / maxR;
                }
                double tu = (u * tiles) % 1.0 - 0.5;
                double tv = (v * tiles) % 1.0 - 0.5;
                return Math.Min(1.0, Math.Sqrt(tu * tu + tv * tv) / 0.7072);
            }

            case TransitionType.Eye: // SMPTE 122 almond / eye shape
            {
                double x2 = cx * cx * 2.2;
                double yTerm = Math.Abs(cy) * 2.0;
                return Math.Clamp(yTerm + x2, 0.0, 1.0);
            }

            case TransitionType.Star: // SMPTE 128 (5-point Star or tiled Stars)
            {
                double px, py;
                if (tiles <= 1)
                {
                    px = ax;
                    py = cy;
                }
                else
                {
                    px = ((u * tiles) % 1.0 - 0.5) * 1.4;
                    py = ((v * tiles) % 1.0 - 0.5) * 1.4;
                }
                double r = Math.Sqrt(px * px + py * py);
                double theta = Math.Atan2(py, px) + Math.PI * 0.5;
                double sector = (2.0 * Math.PI) / starPoints;
                double localA = Math.Abs(((theta % sector + sector) % sector) - sector * 0.5);
                // Star boundary radius oscillates cleanly between outer and inner vertex
                double innerRatio = 0.42;
                double starR = innerRatio / Math.Cos(localA - sector * 0.25) * 0.65;
                double maxNorm = tiles <= 1 ? (0.55 * aspect + 0.35) : 0.95;
                return Math.Clamp(r / Math.Max(0.05, starR * maxNorm), 0.0, 1.0);
            }

            case TransitionType.Heart: // SMPTE 130 iconic Heart shape!
            {
                // Implicit classic heart level set: ((x^2 + y^2 - s)^3 - x^2 * y^3 = 0) mapped smoothly to [0..1]
                double hx = ax * 1.85;
                double hy = -(cy - 0.06) * 1.85; // flip Y so heart points down
                double r = Math.Sqrt(hx * hx + hy * hy);
                double angle = Math.Atan2(hy, hx);
                // Polar cardioid-like heart radius curve
                double sinA = Math.Sin(angle);
                double cosA = Math.Cos(angle);
                double heartR = 0.68 - 0.42 * sinA + 0.28 * (sinA * Math.Sqrt(Math.Abs(cosA))) / (sinA + 1.45);
                return Math.Clamp(r / Math.Max(0.15, heartR * 1.65), 0.0, 1.0);
            }

            case TransitionType.Keyhole: // SMPTE 131 iconic Keyhole (circle top + trapezoid bottom)
            {
                // Upper circular head centered at (0, -0.14) + lower vertical slot
                double dCircle = Math.Sqrt(ax * ax + (cy + 0.14) * (cy + 0.14)) / 0.72;
                double dSlot = cy > -0.14
                    ? Math.Max(Math.Abs(ax) / (0.18 + (cy + 0.14) * 0.32), (cy + 0.14) / 0.78)
                    : 1.5;
                return Math.Clamp(Math.Min(dCircle, dSlot), 0.0, 1.0);
            }

            case TransitionType.Wheel: // Wheel, 4 Spokes (clock radial sweep)
            {
                double angle = Math.Atan2(cy, ax) + Math.PI * 0.5;
                if (angle < 0) angle += Math.PI * 2.0;
                double norm = (angle / (Math.PI * 2.0)) * spokes;
                return norm - Math.Floor(norm);
            }

            case TransitionType.Sweep: // SMPTE 226 Sweep In / 228 Sweep Out
            {
                double a = Math.Abs(Math.Atan2(cy, ax)); // [0..PI]
                double norm = a / Math.PI;
                return outward ? (1.0 - norm) : norm;
            }

            case TransitionType.Fan: // SMPTE 263 Fan In, 262 Fan Out, 231 Fan In Vertical, 253 Swinging Door Bottom
            {
                return fanMode switch
                {
                    // Fan Out: opens outward from center vertical
                    1 => Math.Abs(Math.Atan2(ax, -cy)) / Math.PI,
                    // Fan In Vertical: hinges from left & right edges toward center
                    2 => Math.Abs(Math.Atan2(cy, Math.Abs(ax) + 0.001)) / (Math.PI * 0.5),
                    // Swinging Door Bottom: double doors hinging from bottom corners
                    3 => Math.Abs(Math.Atan2(1.0 - v, Math.Min(u, 1.0 - u) + 0.001)) / (Math.PI * 0.5),
                    // Fan In: opens from bottom center upward like a folding fan
                    _ => Math.Abs(Math.Atan2(ax, 1.0 - v + 0.001)) / (Math.PI * 0.5)
                };
            }

            default:
                return u;
        }
    }

    // ---- Shrink, In (outgoing shrinks into center revealing incoming, or reverse) ----
    private static void ApplyShrinkIn(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        byte[] srcA = (byte[])a.Data.Clone();
        byte[] srcB = b.Data;
        byte[] dst = a.Data;

        if (!reverse)
        {
            // Background is incoming B; outgoing A shrinks toward center
            Buffer.BlockCopy(srcB, 0, dst, 0, dst.Length);
            double scale = 1.0 - p;
            if (scale <= 0.01) return;
            DrawScaledCentered(srcA, dst, w, h, stride, scale);
        }
        else
        {
            // Background is outgoing A; incoming B grows from center
            double scale = p;
            if (scale <= 0.01) return;
            DrawScaledCentered(srcB, dst, w, h, stride, scale);
        }
    }

    private static void DrawScaledCentered(byte[] src, byte[] dst, int w, int h, int stride, double scale)
    {
        int outW = Math.Max(1, (int)Math.Round(w * scale));
        int outH = Math.Max(1, (int)Math.Round(h * scale));
        int offX = (w - outW) / 2;
        int offY = (h - outH) / 2;
        double stepX = (double)(w - 1) / Math.Max(1, outW - 1);
        double stepY = (double)(h - 1) / Math.Max(1, outH - 1);

        for (int y = 0; y < outH; y++)
        {
            int dy = offY + y;
            if (dy < 0 || dy >= h) continue;
            double sy = y * stepY;
            int dstRow = dy * stride;
            for (int x = 0; x < outW; x++)
            {
                int dx = offX + x;
                if (dx < 0 || dx >= w) continue;
                ClassicEffectKernels.SampleBilinear(src, w, h, stride, x * stepX, sy, dst, dstRow + dx * 4);
            }
        }
    }

    // ---- Spin (outgoing spins & shrinks out in first half, incoming spins & grows in) ----
    private static void ApplySpin(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        double turns = config.GetParam("turns", 1.0);
        double dir = config.GetParam("reverse", 0.0) >= 0.5 ? -1.0 : 1.0;

        bool firstHalf = p < 0.5;
        double localP = firstHalf ? (1.0 - p * 2.0) : ((p - 0.5) * 2.0); // 1 -> 0 -> 1
        double angle = dir * p * turns * Math.PI * 2.0;
        double cosA = Math.Cos(-angle);
        double sinA = Math.Sin(-angle);
        double invScale = localP > 0.01 ? 1.0 / localP : 100.0;

        byte[] src = firstHalf ? (byte[])a.Data.Clone() : b.Data;
        byte[] dst = a.Data;
        double cx = (w - 1) * 0.5;
        double cy = (h - 1) * 0.5;

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            double dy = (y - cy) * invScale;
            for (int x = 0; x < w; x++)
            {
                double dx = (x - cx) * invScale;
                double sx = cx + dx * cosA - dy * sinA;
                double sy = cy + dx * sinA + dy * cosA;
                int dIdx = row + x * 4;
                if (sx >= 0 && sx <= w - 1 && sy >= 0 && sy <= h - 1)
                {
                    ClassicEffectKernels.SampleBilinear(src, w, h, stride, sx, sy, dst, dIdx);
                }
                else
                {
                    dst[dIdx] = 0;
                    dst[dIdx + 1] = 0;
                    dst[dIdx + 2] = 0;
                    dst[dIdx + 3] = 255;
                }
            }
        }
    }

    // ---- Flip, Right (3D horizontal perspective card flip!) ----
    private static void ApplyFlip(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
        bool showA = p < 0.5;

        double theta = p * Math.PI;
        double cosT = Math.Abs(Math.Cos(theta));
        double shade = 0.45 + 0.55 * cosT; // subtle 3D specular shading as card turns edge-on!
        double persp = Math.Sin(theta) * 0.22 * (reverse ? -1.0 : 1.0);

        byte[] src = showA ? (byte[])a.Data.Clone() : b.Data;
        byte[] dst = a.Data;

        double cx = (w - 1) * 0.5;
        double cy = (h - 1) * 0.5;

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int dIdx = row + x * 4;
                if (cosT < 0.015)
                {
                    dst[dIdx] = 0; dst[dIdx + 1] = 0; dst[dIdx + 2] = 0; dst[dIdx + 3] = 255;
                    continue;
                }

                double nx = (x - cx) / cx; // [-1..1]
                double srcNx = nx / cosT;
                if (Math.Abs(srcNx) > 1.0)
                {
                    dst[dIdx] = 0; dst[dIdx + 1] = 0; dst[dIdx + 2] = 0; dst[dIdx + 3] = 255;
                    continue;
                }

                double perspScale = 1.0 + srcNx * persp;
                double srcNy = ((y - cy) / cy) / Math.Max(0.4, perspScale);
                if (Math.Abs(srcNy) > 1.0)
                {
                    dst[dIdx] = 0; dst[dIdx + 1] = 0; dst[dIdx + 2] = 0; dst[dIdx + 3] = 255;
                    continue;
                }

                double sx = (srcNx * 0.5 + 0.5) * (w - 1);
                double sy = (srcNy * 0.5 + 0.5) * (h - 1);
                ClassicEffectKernels.SampleBilinear(src, w, h, stride, sx, sy, dst, dIdx);

                dst[dIdx] = (byte)(dst[dIdx] * shade);
                dst[dIdx + 1] = (byte)(dst[dIdx + 1] * shade);
                dst[dIdx + 2] = (byte)(dst[dIdx + 2] * shade);
                dst[dIdx + 3] = 255;
            }
        }
    }

    // ---- Roll (3D cylindrical roll transition) ----
    private static void ApplyRoll(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
        byte[] srcA = (byte[])a.Data.Clone();
        byte[] srcB = b.Data;
        byte[] dst = a.Data;

        double splitX = (reverse ? (1.0 - p) : p) * w;
        double rollBand = Math.Max(12.0, w * 0.14);

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int dIdx = row + x * 4;
                bool isB = reverse ? (x >= splitX) : (x < splitX);
                double distFromEdge = Math.Abs(x - splitX);

                if (isB)
                {
                    // Incoming clip revealed behind the rolling cylinder with soft cast shadow
                    double shadow = distFromEdge < rollBand * 0.6
                        ? 0.55 + 0.45 * (distFromEdge / (rollBand * 0.6))
                        : 1.0;
                    dst[dIdx] = (byte)(srcB[dIdx] * shadow);
                    dst[dIdx + 1] = (byte)(srcB[dIdx + 1] * shadow);
                    dst[dIdx + 2] = (byte)(srcB[dIdx + 2] * shadow);
                    dst[dIdx + 3] = 255;
                }
                else if (distFromEdge < rollBand)
                {
                    // Outgoing clip wrapping around the 3D cylinder roll
                    double norm = distFromEdge / rollBand; // 0 at curl edge -> 1 flat
                    double cylShade = 0.55 + 0.45 * Math.Sin(norm * Math.PI * 0.5);
                    double sx = Math.Clamp(splitX + (reverse ? -1 : 1) * Math.Asin(norm) / (Math.PI * 0.5) * rollBand, 0, w - 1);
                    ClassicEffectKernels.SampleBilinear(srcA, w, h, stride, sx, y, dst, dIdx);
                    dst[dIdx] = (byte)(dst[dIdx] * cylShade);
                    dst[dIdx + 1] = (byte)(dst[dIdx + 1] * cylShade);
                    dst[dIdx + 2] = (byte)(dst[dIdx + 2] * cylShade);
                    dst[dIdx + 3] = 255;
                }
                else
                {
                    dst[dIdx] = srcA[dIdx];
                    dst[dIdx + 1] = srcA[dIdx + 1];
                    dst[dIdx + 2] = srcA[dIdx + 2];
                    dst[dIdx + 3] = 255;
                }
            }
        }
    }

    // ---- Page Curl (Up Right / Up Left — iconic diagonal curling page with shaded underside!) ----
    private static void ApplyPageCurl(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        bool fromLeft = config.GetParam("fromLeft", 0.0) >= 0.5;
        double curlR = Math.Max(10.0, config.GetParam("curlRadius", 55.0) * Math.Max(0.3, h / 720.0));

        byte[] srcA = (byte[])a.Data.Clone();
        byte[] srcB = b.Data;
        byte[] dst = a.Data;

        // Diagonal fold normal pointing in curl travel direction
        double nx = fromLeft ? -0.7071 : 0.7071;
        double ny = -0.7071;

        // Diagonal coordinate span across the rectangle
        double dMin = Math.Min(0, nx * w) + Math.Min(0, ny * h);
        double dMax = Math.Max(0, nx * w) + Math.Max(0, ny * h);
        // Sweep fold line smoothly past both corners
        double foldPos = dMin - curlR + p * ((dMax - dMin) + curlR * 2.5);

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int dIdx = row + x * 4;
                double d = (x * nx + y * ny) - foldPos;

                if (d < 0)
                {
                    // Behind the curl: show incoming clip B with subtle cast shadow near fold
                    double shadow = d > -curlR * 0.7
                        ? 0.58 + 0.42 * (-d / (curlR * 0.7))
                        : 1.0;
                    dst[dIdx] = (byte)(srcB[dIdx] * shadow);
                    dst[dIdx + 1] = (byte)(srcB[dIdx + 1] * shadow);
                    dst[dIdx + 2] = (byte)(srcB[dIdx + 2] * shadow);
                    dst[dIdx + 3] = 255;
                }
                else if (d < curlR)
                {
                    // Curling paper back-side: reflect across the fold line with bright paper highlight!
                    double theta = (d / curlR) * Math.PI * 0.5;
                    double rx = x - nx * (d * 2.0);
                    double ry = y - ny * (d * 2.0);
                    double backLight = 0.72 + 0.28 * Math.Sin(theta * 2.0);

                    if (rx >= 0 && rx <= w - 1 && ry >= 0 && ry <= h - 1)
                    {
                        ClassicEffectKernels.SampleBilinear(srcA, w, h, stride, rx, ry, dst, dIdx);
                        // Lightly desaturate + brighten the curled underside like printed paper
                        dst[dIdx] = (byte)Math.Min(255, dst[dIdx] * backLight * 0.8 + 42);
                        dst[dIdx + 1] = (byte)Math.Min(255, dst[dIdx + 1] * backLight * 0.8 + 42);
                        dst[dIdx + 2] = (byte)Math.Min(255, dst[dIdx + 2] * backLight * 0.8 + 42);
                        dst[dIdx + 3] = 255;
                    }
                    else
                    {
                        // Curled corner extends past page edge -> show incoming B
                        dst[dIdx] = srcB[dIdx];
                        dst[dIdx + 1] = srcB[dIdx + 1];
                        dst[dIdx + 2] = srcB[dIdx + 2];
                        dst[dIdx + 3] = 255;
                    }
                }
                else
                {
                    // Flat outgoing clip A still untouched
                    dst[dIdx] = srcA[dIdx];
                    dst[dIdx + 1] = srcA[dIdx + 1];
                    dst[dIdx + 2] = srcA[dIdx + 2];
                    dst[dIdx + 3] = 255;
                }
            }
        }
    }

    // ---- Shatter (In / Right / Up Left / Up Right — iconic flying tiles revealing incoming!) ----
    private static void ApplyShatter(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        int dir = (int)Math.Round(config.GetParam("direction", 0.0));
        int cols = Math.Clamp((int)Math.Round(config.GetParam("pieces", 7.0)), 4, 14);
        int rows = Math.Max(3, (int)Math.Round(cols * (double)h / Math.Max(1, w)));

        byte[] srcA = (byte[])a.Data.Clone();
        byte[] dst = a.Data;
        // Incoming clip B sits behind the shattering shards of clip A
        Buffer.BlockCopy(b.Data, 0, dst, 0, dst.Length);

        double cellW = (double)w / cols;
        double cellH = (double)h / rows;
        double accel = p * p;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                double h1 = Hash01(c, r);
                double h2 = Hash01(c + 31, r + 17);
                // Slight staggered start per shard so it bursts organically
                double localP = Math.Clamp((p - h1 * 0.25) / 0.75, 0.0, 1.0);
                if (localP >= 0.98) continue;

                double lp2 = localP * localP;
                double cx = (c + 0.5) * cellW;
                double cy = (r + 0.5) * cellH;
                double nx = (cx / w) * 2.0 - 1.0;
                double ny = (cy / h) * 2.0 - 1.0;

                double vx, vy, shardScale;
                switch (dir)
                {
                    case 1: // Shatter, Right
                        vx = (0.7 + h2 * 0.9) * w * lp2;
                        vy = (ny * 0.35 + (h1 - 0.5) * 0.4) * h * lp2;
                        shardScale = 1.0 - localP * 0.55;
                        break;
                    case 2: // Shatter, Up Left
                        vx = -(0.6 + h2 * 0.8) * w * lp2;
                        vy = -(0.5 + h1 * 0.8) * h * lp2;
                        shardScale = 1.0 - localP * 0.55;
                        break;
                    case 3: // Shatter, Up Right
                        vx = (0.6 + h2 * 0.8) * w * lp2;
                        vy = -(0.5 + h1 * 0.8) * h * lp2;
                        shardScale = 1.0 - localP * 0.55;
                        break;
                    default: // Shatter, In (burst outward & shrink into center/depth)
                        vx = (nx * (0.45 + h2 * 0.6)) * w * accel;
                        vy = (ny * (0.45 + h1 * 0.6) + 0.3 * lp2) * h * accel;
                        shardScale = 1.0 - localP * 0.85;
                        break;
                }

                if (shardScale <= 0.08) continue;

                double drawW = cellW * shardScale;
                double drawH = cellH * shardScale;
                double dstX0 = cx + vx - drawW * 0.5;
                double dstY0 = cy + vy - drawH * 0.5;

                int xStart = Math.Max(0, (int)Math.Floor(dstX0));
                int xEnd = Math.Min(w, (int)Math.Ceiling(dstX0 + drawW));
                int yStart = Math.Max(0, (int)Math.Floor(dstY0));
                int yEnd = Math.Min(h, (int)Math.Ceiling(dstY0 + drawH));

                double srcX0 = c * cellW;
                double srcY0 = r * cellH;
                double alpha = 1.0 - localP * 0.85;
                int wA = (int)Math.Round(alpha * 256.0);
                int wB = 256 - wA;

                for (int y = yStart; y < yEnd; y++)
                {
                    int sy = Math.Clamp((int)(srcY0 + ((y - dstY0) / drawH) * cellH), 0, h - 1);
                    int sRow = sy * stride;
                    int dRow = y * stride;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        int sx = Math.Clamp((int)(srcX0 + ((x - dstX0) / drawW) * cellW), 0, w - 1);
                        int sIdx = sRow + sx * 4;
                        int dIdx = dRow + x * 4;
                        dst[dIdx] = (byte)((srcA[sIdx] * wA + dst[dIdx] * wB) >> 8);
                        dst[dIdx + 1] = (byte)((srcA[sIdx + 1] * wA + dst[dIdx + 1] * wB) >> 8);
                        dst[dIdx + 2] = (byte)((srcA[sIdx + 2] * wA + dst[dIdx + 2] * wB) >> 8);
                        dst[dIdx + 3] = 255;
                    }
                }
            }
        }
    }

    // ---- Whirlwind (Swirling vortex twist transition, center or from top) ----
    private static void ApplyWhirlwind(VideoFrame a, VideoFrame b, double p, TransitionConfig config)
    {
        int w = a.Width;
        int h = a.Height;
        int stride = a.Stride;
        bool fromTop = config.GetParam("fromTop", 0.0) >= 0.5;
        double maxTwist = config.GetParam("twist", 4.0) * Math.PI;

        byte[] srcA = (byte[])a.Data.Clone();
        byte[] srcB = b.Data;
        byte[] dst = a.Data;

        double cx = (w - 1) * 0.5;
        double cy = fromTop ? (h * 0.15) : ((h - 1) * 0.5);
        double maxR = Math.Sqrt(w * w + h * h) * 0.65;

        // Swirl peaks at midpoint p=0.5 while crossfading cleanly from A to B
        double swirlEnv = Math.Sin(p * Math.PI);
        double twistA = p * maxTwist;
        double twistB = -(1.0 - p) * maxTwist;
        int wB = (int)Math.Round(p * 256.0);
        int wA = 256 - wB;
        byte[] pixA = new byte[4];
        byte[] pixB = new byte[4];

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            double dy = y - cy;
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx;
                double r = Math.Sqrt(dx * dx + dy * dy);
                double falloff = Math.Max(0.0, 1.0 - r / maxR);
                double f2 = falloff * falloff * swirlEnv;

                double angA = twistA * f2;
                double cosA = Math.Cos(angA), sinA = Math.Sin(angA);
                double sxA = Math.Clamp(cx + dx * cosA - dy * sinA, 0, w - 1);
                double syA = Math.Clamp(cy + dx * sinA + dy * cosA, 0, h - 1);

                double angB = twistB * f2;
                double cosB = Math.Cos(angB), sinB = Math.Sin(angB);
                double sxB = Math.Clamp(cx + dx * cosB - dy * sinB, 0, w - 1);
                double syB = Math.Clamp(cy + dx * sinB + dy * cosB, 0, h - 1);

                ClassicEffectKernels.SampleBilinear(srcA, w, h, stride, sxA, syA, pixA, 0);
                ClassicEffectKernels.SampleBilinear(srcB, w, h, stride, sxB, syB, pixB, 0);

                int dIdx = row + x * 4;
                dst[dIdx] = (byte)((pixA[0] * wA + pixB[0] * wB) >> 8);
                dst[dIdx + 1] = (byte)((pixA[1] * wA + pixB[1] * wB) >> 8);
                dst[dIdx + 2] = (byte)((pixA[2] * wA + pixB[2] * wB) >> 8);
                dst[dIdx + 3] = 255;
            }
        }
    }

    private static void BlendPixel(byte[] da, byte[] db, int idx, double t)
    {
        int wB = (int)Math.Round(t * 256.0);
        int wA = 256 - wB;
        da[idx] = (byte)((da[idx] * wA + db[idx] * wB) >> 8);
        da[idx + 1] = (byte)((da[idx + 1] * wA + db[idx + 1] * wB) >> 8);
        da[idx + 2] = (byte)((da[idx + 2] * wA + db[idx + 2] * wB) >> 8);
        da[idx + 3] = 255;
    }

    private static double Hash01(int x, int y)
    {
        uint h = (uint)(x * 374761393 + y * 668265263);
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0x00FFFFFF) / 16777216.0;
    }
}

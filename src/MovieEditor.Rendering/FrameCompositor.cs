using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MovieEditor.Core;
using MovieEditor.Media;

namespace MovieEditor.Rendering;

/// <summary>
/// Pixel-identical BGRA32 compositor operations shared by both live preview and MP4 export:
/// crossfades, video fade-in/fade-out, TrueType title overlays, missing-media placeholders,
/// and side-by-side slip preview frames.
/// </summary>
public static class FrameCompositor
{
    /// <summary>
    /// Computes fade factor [0..1] for a clip at timelineFlicks based on FadeInDuration and FadeOutDuration.
    /// </summary>
    public static double ComputeFadeFactor(Clip clip, long timelineFlicks)
    {
        double factor = 1.0;
        long elapsed = timelineFlicks - clip.TimelineStart;
        long remaining = clip.TimelineEnd - timelineFlicks;

        if (clip.FadeInDuration > 0 && elapsed < clip.FadeInDuration)
        {
            factor = Math.Min(factor, Math.Clamp((double)elapsed / clip.FadeInDuration, 0.0, 1.0));
        }

        if (clip.FadeOutDuration > 0 && remaining < clip.FadeOutDuration)
        {
            factor = Math.Min(factor, Math.Clamp((double)remaining / clip.FadeOutDuration, 0.0, 1.0));
        }

        return factor;
    }

    /// <summary>
    /// Scales RGB channels toward black by brightness [0..1] in-place.
    /// </summary>
    public static void ApplyBrightness(VideoFrame frame, double brightness)
    {
        if (brightness >= 0.999) return;
        if (brightness <= 0.001)
        {
            frame.ClearBlack();
            return;
        }

        int scale = (int)Math.Round(brightness * 256.0);
        byte[] data = frame.Data;
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = (byte)((data[i] * scale) >> 8);
            data[i + 1] = (byte)((data[i + 1] * scale) >> 8);
            data[i + 2] = (byte)((data[i + 2] * scale) >> 8);
            data[i + 3] = 255;
        }
    }

    /// <summary>
    /// Linearly blends outgoing frame 'a' and incoming frame 'b' into 'a' (in-place) with alpha [0..1].
    /// </summary>
    public static void BlendCrossfadeInPlace(VideoFrame a, VideoFrame b, double alpha) =>
        BlendTransitionInPlace(a, b, alpha, TransitionType.Crossfade);

    /// <summary>
    /// Blends outgoing frame 'a' and incoming frame 'b' into 'a' (in-place) using default parameters for kind.
    /// </summary>
    public static void BlendTransitionInPlace(VideoFrame a, VideoFrame b, double progress, TransitionType kind) =>
        BlendTransitionInPlace(a, b, progress, TransitionCatalog.CreateDefault(kind));

    /// <summary>
    /// Blends outgoing frame 'a' and incoming frame 'b' into 'a' (in-place) using a data-driven TransitionConfig.
    /// Shared identically by live preview and MP4 export.
    /// </summary>
    public static void BlendTransitionInPlace(VideoFrame a, VideoFrame b, double rawProgress, TransitionConfig config)
    {
        double linearP = Math.Clamp(rawProgress, 0.0, 1.0);
        if (linearP <= 0.001) return;
        if (linearP >= 0.999)
        {
            Buffer.BlockCopy(b.Data, 0, a.Data, 0, Math.Min(a.Data.Length, b.Data.Length));
            return;
        }

        // Apply configurable smooth easing (0% = linear, 100% = full cubic S-curve ease-in-out)
        double easeAmount = config.GetParam("easing", 30.0) / 100.0;
        double smoothP = linearP * linearP * (3.0 - 2.0 * linearP);
        double p = Math.Clamp(linearP + (smoothP - linearP) * easeAmount, 0.0, 1.0);

        if (ClassicTransitionKernels.TryBlend(a, b, p, config))
            return;

        switch (config.Kind)
        {
            case TransitionType.FadeThroughBlack:
            {
                double hold = Math.Clamp(config.GetParam("holdBlack", 10.0) / 100.0, 0.0, 0.6);
                double fadeOutEnd = (1.0 - hold) * 0.5;
                double fadeInStart = (1.0 + hold) * 0.5;

                if (p < fadeOutEnd && fadeOutEnd > 0.0001)
                {
                    ApplyBrightness(a, 1.0 - p / fadeOutEnd);
                }
                else if (p <= fadeInStart)
                {
                    a.ClearBlack();
                }
                else
                {
                    Buffer.BlockCopy(b.Data, 0, a.Data, 0, Math.Min(a.Data.Length, b.Data.Length));
                    double denom = Math.Max(0.0001, 1.0 - fadeInStart);
                    ApplyBrightness(a, (p - fadeInStart) / denom);
                }
                return;
            }

            case TransitionType.WipeLeft:
            {
                int w = a.Width;
                int h = a.Height;
                int stride = a.Stride;
                byte[] da = a.Data;
                byte[] db = b.Data;
                bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
                double feather = Math.Max(0.5, config.GetParam("feather", 12.0) * Math.Max(0.25, h / 720.0));
                double edge = reverse ? (w * p) : (w * (1.0 - p));

                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        double t = reverse
                            ? ((edge + feather * 0.5 - x) / feather)
                            : ((x - (edge - feather * 0.5)) / feather);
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
                            int wB = (int)(t * 256.0);
                            int wA = 256 - wB;
                            da[idx] = (byte)((da[idx] * wA + db[idx] * wB) >> 8);
                            da[idx + 1] = (byte)((da[idx + 1] * wA + db[idx + 1] * wB) >> 8);
                            da[idx + 2] = (byte)((da[idx + 2] * wA + db[idx + 2] * wB) >> 8);
                            da[idx + 3] = 255;
                        }
                    }
                }
                return;
            }

            case TransitionType.WipeDown:
            {
                int w = a.Width;
                int h = a.Height;
                int stride = a.Stride;
                byte[] da = a.Data;
                byte[] db = b.Data;
                bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
                double feather = Math.Max(0.5, config.GetParam("feather", 12.0) * Math.Max(0.25, h / 720.0));
                double edge = reverse ? (h * (1.0 - p)) : (h * p);

                for (int y = 0; y < h; y++)
                {
                    double t = reverse
                        ? ((y - (edge - feather * 0.5)) / feather)
                        : ((edge + feather * 0.5 - y) / feather);
                    if (t <= 0.0) continue;
                    int row = y * stride;
                    if (t >= 1.0)
                    {
                        Buffer.BlockCopy(db, row, da, row, stride);
                    }
                    else
                    {
                        int wB = (int)(t * 256.0);
                        int wA = 256 - wB;
                        for (int x = 0; x < stride; x += 4)
                        {
                            int idx = row + x;
                            da[idx] = (byte)((da[idx] * wA + db[idx] * wB) >> 8);
                            da[idx + 1] = (byte)((da[idx + 1] * wA + db[idx + 1] * wB) >> 8);
                            da[idx + 2] = (byte)((da[idx + 2] * wA + db[idx + 2] * wB) >> 8);
                            da[idx + 3] = 255;
                        }
                    }
                }
                return;
            }

            case TransitionType.SlideLeft:
            {
                int w = a.Width;
                int h = a.Height;
                int stride = a.Stride;
                int shiftPx = Math.Clamp((int)Math.Round(w * p), 1, w - 1);
                int keepOutPx = w - shiftPx;
                int keepOutBytes = keepOutPx * 4;
                int shiftBytes = shiftPx * 4;
                bool push = config.GetParam("push", 1.0) >= 0.5;
                bool reverse = config.GetParam("reverse", 0.0) >= 0.5;
                byte[] da = a.Data;
                byte[] db = b.Data;

                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    if (!reverse)
                    {
                        // Incoming enters from right, sliding left
                        if (push)
                            Buffer.BlockCopy(da, row + shiftBytes, da, row, keepOutBytes);
                        Buffer.BlockCopy(db, row, da, row + keepOutBytes, shiftBytes);
                    }
                    else
                    {
                        // Incoming enters from left, sliding right
                        if (push)
                            Buffer.BlockCopy(da, row, da, row + shiftBytes, keepOutBytes);
                        Buffer.BlockCopy(db, row + keepOutBytes, da, row, shiftBytes);
                    }
                }
                return;
            }

            default: // Crossfade
            {
                int wB = (int)Math.Round(p * 256.0);
                int wA = 256 - wB;
                byte[] da = a.Data;
                byte[] db = b.Data;
                int len = Math.Min(da.Length, db.Length);

                for (int i = 0; i < len; i += 4)
                {
                    da[i] = (byte)((da[i] * wA + db[i] * wB) >> 8);
                    da[i + 1] = (byte)((da[i + 1] * wA + db[i + 1] * wB) >> 8);
                    da[i + 2] = (byte)((da[i + 2] * wA + db[i + 2] * wB) >> 8);
                    da[i + 3] = 255;
                }
                return;
            }
        }
    }

    /// <summary>
    /// Applies a clip's ordered list of legacy VideoEffectKind entries using default parameters.
    /// </summary>
    public static void ApplyEffects(VideoFrame frame, IReadOnlyList<VideoEffectKind> effects, long framePtsFlicks)
    {
        if (effects.Count == 0) return;

        for (int e = 0; e < effects.Count; e++)
        {
            ApplyEffect(frame, EffectCatalog.CreateDefault(effects[e]), 1.0, framePtsFlicks);
        }
    }

    public static void ApplySingleEffect(VideoFrame frame, VideoEffectKind effect, long framePtsFlicks) =>
        ApplyEffect(frame, EffectCatalog.CreateDefault(effect), 1.0, framePtsFlicks);

    /// <summary>
    /// Applies a data-driven EffectConfig with adjustable parameters, optional fade opacity [0..1],
    /// and normalized clip progress [0..1] for animated effects (Hue Cycle, 3D Ripple, Spin 360, Pan &amp; Zoom, Fades).
    /// Deterministic per framePtsFlicks so live preview and MP4 export match identically.
    /// </summary>
    public static void ApplyEffect(
        VideoFrame frame,
        EffectConfig config,
        double fadeOpacity,
        long framePtsFlicks,
        double clipProgress = 0.5)
    {
        double fade = Math.Clamp(fadeOpacity, 0.0, 1.0);
        if (fade <= 0.001) return;

        if (ClassicEffectKernels.TryApply(frame, config, fade, framePtsFlicks, Math.Clamp(clipProgress, 0.0, 1.0)))
            return;

        byte[] d = frame.Data;
        int w = frame.Width;
        int h = frame.Height;
        int stride = frame.Stride;

        switch (config.Kind)
        {
            case VideoEffectKind.Grayscale:
            {
                double strength = (config.GetParam("intensity") / 100.0) * fade;
                if (strength <= 0.001) return;
                int wEff = (int)Math.Round(strength * 256.0);
                int wOrig = 256 - wEff;
                for (int i = 0; i < d.Length; i += 4)
                {
                    int b = d[i], g = d[i + 1], r = d[i + 2];
                    int lum = (19 * b + 183 * g + 54 * r) >> 8;
                    d[i] = (byte)((b * wOrig + lum * wEff) >> 8);
                    d[i + 1] = (byte)((g * wOrig + lum * wEff) >> 8);
                    d[i + 2] = (byte)((r * wOrig + lum * wEff) >> 8);
                }
                break;
            }

            case VideoEffectKind.Sepia:
            {
                double strength = (config.GetParam("intensity") / 100.0) * fade;
                if (strength <= 0.001) return;
                int wEff = (int)Math.Round(strength * 256.0);
                int wOrig = 256 - wEff;
                for (int i = 0; i < d.Length; i += 4)
                {
                    int b = d[i], g = d[i + 1], r = d[i + 2];
                    int sr = Math.Min(255, (int)(r * 0.393 + g * 0.769 + b * 0.189));
                    int sg = Math.Min(255, (int)(r * 0.349 + g * 0.686 + b * 0.168));
                    int sb = Math.Min(255, (int)(r * 0.272 + g * 0.534 + b * 0.131));
                    d[i] = (byte)((b * wOrig + sb * wEff) >> 8);
                    d[i + 1] = (byte)((g * wOrig + sg * wEff) >> 8);
                    d[i + 2] = (byte)((r * wOrig + sr * wEff) >> 8);
                }
                break;
            }

            case VideoEffectKind.BrightnessUp:
            case VideoEffectKind.BrightnessDown:
            {
                double amount = config.GetParam("amount") * fade;
                int delta = (int)Math.Round(amount * 1.52);
                if (delta == 0) return;
                for (int i = 0; i < d.Length; i += 4)
                {
                    d[i] = (byte)Math.Clamp(d[i] + delta, 0, 255);
                    d[i + 1] = (byte)Math.Clamp(d[i + 1] + delta, 0, 255);
                    d[i + 2] = (byte)Math.Clamp(d[i + 2] + delta, 0, 255);
                }
                break;
            }

            case VideoEffectKind.ContrastUp:
            {
                double amount = config.GetParam("amount") * fade;
                double factor = Math.Max(0.05, 1.0 + amount / 100.0);
                int scale = (int)Math.Round(factor * 256.0);
                if (scale == 256) return;
                for (int i = 0; i < d.Length; i += 4)
                {
                    d[i] = (byte)Math.Clamp((((d[i] - 128) * scale) >> 8) + 128, 0, 255);
                    d[i + 1] = (byte)Math.Clamp((((d[i + 1] - 128) * scale) >> 8) + 128, 0, 255);
                    d[i + 2] = (byte)Math.Clamp((((d[i + 2] - 128) * scale) >> 8) + 128, 0, 255);
                }
                break;
            }

            case VideoEffectKind.SaturationUp:
            {
                double amount = config.GetParam("amount") * fade;
                double factor = Math.Max(0.0, 1.0 + amount / 100.0);
                int scale = (int)Math.Round(factor * 256.0);
                if (scale == 256) return;
                for (int i = 0; i < d.Length; i += 4)
                {
                    int b = d[i], g = d[i + 1], r = d[i + 2];
                    int lum = (19 * b + 183 * g + 54 * r) >> 8;
                    d[i] = (byte)Math.Clamp(lum + (((b - lum) * scale) >> 8), 0, 255);
                    d[i + 1] = (byte)Math.Clamp(lum + (((g - lum) * scale) >> 8), 0, 255);
                    d[i + 2] = (byte)Math.Clamp(lum + (((r - lum) * scale) >> 8), 0, 255);
                }
                break;
            }

            case VideoEffectKind.Blur:
            {
                double baseRadius = config.GetParam("radius") * fade;
                // Scale radius proportionally to frame height relative to 720p so preview and export match!
                int scaledRadius = (int)Math.Round(baseRadius * Math.Max(0.25, h / 720.0));
                if (scaledRadius >= 1)
                    ApplySeparableBoxBlur(d, w, h, Math.Clamp(scaledRadius, 1, 40));
                break;
            }

            case VideoEffectKind.FilmGrain:
            {
                double intensity = (config.GetParam("intensity") / 100.0) * fade;
                if (intensity <= 0.001) return;
                int amp = Math.Max(1, (int)Math.Round(intensity * 72.0));
                int grainSize = Math.Clamp((int)Math.Round(config.GetParam("size", 1)), 1, 4);
                bool mono = config.GetParam("monochrome", 1) >= 0.5;

                uint state = (uint)((framePtsFlicks / Math.Max(1, Flicks.PerMillisecond)) * 2654435761L) ^ 0x9E3779B9u;
                if (state == 0) state = 1;

                if (grainSize == 1)
                {
                    for (int i = 0; i < d.Length; i += 4)
                    {
                        if (mono)
                        {
                            state = NextNoise(state);
                            int n = ((int)(state & 255) - 128) * amp >> 7;
                            d[i] = (byte)Math.Clamp(d[i] + n, 0, 255);
                            d[i + 1] = (byte)Math.Clamp(d[i + 1] + n, 0, 255);
                            d[i + 2] = (byte)Math.Clamp(d[i + 2] + n, 0, 255);
                        }
                        else
                        {
                            state = NextNoise(state);
                            int nb = ((int)(state & 255) - 128) * amp >> 7;
                            state = NextNoise(state);
                            int ng = ((int)(state & 255) - 128) * amp >> 7;
                            state = NextNoise(state);
                            int nr = ((int)(state & 255) - 128) * amp >> 7;
                            d[i] = (byte)Math.Clamp(d[i] + nb, 0, 255);
                            d[i + 1] = (byte)Math.Clamp(d[i + 1] + ng, 0, 255);
                            d[i + 2] = (byte)Math.Clamp(d[i + 2] + nr, 0, 255);
                        }
                    }
                }
                else
                {
                    for (int by = 0; by < h; by += grainSize)
                    {
                        int yEnd = Math.Min(h, by + grainSize);
                        for (int bx = 0; bx < w; bx += grainSize)
                        {
                            int xEnd = Math.Min(w, bx + grainSize);
                            int nb, ng, nr;
                            if (mono)
                            {
                                state = NextNoise(state);
                                nb = ng = nr = ((int)(state & 255) - 128) * amp >> 7;
                            }
                            else
                            {
                                state = NextNoise(state); nb = ((int)(state & 255) - 128) * amp >> 7;
                                state = NextNoise(state); ng = ((int)(state & 255) - 128) * amp >> 7;
                                state = NextNoise(state); nr = ((int)(state & 255) - 128) * amp >> 7;
                            }

                            for (int y = by; y < yEnd; y++)
                            {
                                int row = y * stride;
                                for (int x = bx; x < xEnd; x++)
                                {
                                    int idx = row + x * 4;
                                    d[idx] = (byte)Math.Clamp(d[idx] + nb, 0, 255);
                                    d[idx + 1] = (byte)Math.Clamp(d[idx + 1] + ng, 0, 255);
                                    d[idx + 2] = (byte)Math.Clamp(d[idx + 2] + nr, 0, 255);
                                }
                            }
                        }
                    }
                }
                break;
            }

            case VideoEffectKind.Vignette:
            {
                float strength = (float)((config.GetParam("intensity") / 100.0) * fade);
                if (strength <= 0.001f) return;
                float innerRadius = (float)(config.GetParam("softness", 55) / 100.0) * 0.85f;
                float cx = w * 0.5f;
                float cy = h * 0.5f;
                float invRx = 1f / Math.Max(1f, cx);
                float invRy = 1f / Math.Max(1f, cy);

                for (int y = 0; y < h; y++)
                {
                    float dy = (y - cy) * invRy;
                    float dy2 = dy * dy;
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        float dx = (x - cx) * invRx;
                        float r2 = dx * dx + dy2;
                        float excess = Math.Max(0f, r2 - innerRadius);
                        float mult = Math.Clamp(1.0f - excess * (0.65f * strength), 1.0f - 0.92f * strength, 1.0f);
                        int scale = (int)(mult * 256f);
                        int idx = row + x * 4;
                        d[idx] = (byte)((d[idx] * scale) >> 8);
                        d[idx + 1] = (byte)((d[idx + 1] * scale) >> 8);
                        d[idx + 2] = (byte)((d[idx + 2] * scale) >> 8);
                    }
                }
                break;
            }

            case VideoEffectKind.MirrorHorizontal:
            {
                bool flipH = config.GetParam("flipHorizontal", 1) >= 0.5;
                bool flipV = config.GetParam("flipVertical", 0) >= 0.5;
                if (flipH)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int row = y * stride;
                        int half = w / 2;
                        for (int x = 0; x < half; x++)
                        {
                            int left = row + x * 4;
                            int right = row + (w - 1 - x) * 4;
                            (d[left], d[right]) = (d[right], d[left]);
                            (d[left + 1], d[right + 1]) = (d[right + 1], d[left + 1]);
                            (d[left + 2], d[right + 2]) = (d[right + 2], d[left + 2]);
                        }
                    }
                }
                if (flipV)
                {
                    byte[] rowBuf = new byte[stride];
                    int halfH = h / 2;
                    for (int y = 0; y < halfH; y++)
                    {
                        int top = y * stride;
                        int bot = (h - 1 - y) * stride;
                        Buffer.BlockCopy(d, top, rowBuf, 0, stride);
                        Buffer.BlockCopy(d, bot, d, top, stride);
                        Buffer.BlockCopy(rowBuf, 0, d, bot, stride);
                    }
                }
                break;
            }
        }
    }

    private static uint NextNoise(uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static void ApplySeparableBoxBlur(byte[] data, int w, int h, int radius)
    {
        if (radius < 1 || w < 4 || h < 4) return;
        int stride = w * 4;
        byte[] tmp = new byte[data.Length];
        int window = radius * 2 + 1;

        // Horizontal pass: data -> tmp
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            int sumB = 0, sumG = 0, sumR = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int cx = Math.Clamp(k, 0, w - 1);
                int idx = row + cx * 4;
                sumB += data[idx]; sumG += data[idx + 1]; sumR += data[idx + 2];
            }

            for (int x = 0; x < w; x++)
            {
                int dst = row + x * 4;
                tmp[dst] = (byte)(sumB / window);
                tmp[dst + 1] = (byte)(sumG / window);
                tmp[dst + 2] = (byte)(sumR / window);
                tmp[dst + 3] = 255;

                int remX = Math.Clamp(x - radius, 0, w - 1);
                int addX = Math.Clamp(x + radius + 1, 0, w - 1);
                int remIdx = row + remX * 4;
                int addIdx = row + addX * 4;
                sumB += data[addIdx] - data[remIdx];
                sumG += data[addIdx + 1] - data[remIdx + 1];
                sumR += data[addIdx + 2] - data[remIdx + 2];
            }
        }

        // Vertical pass: tmp -> data
        for (int x = 0; x < w; x++)
        {
            int colOff = x * 4;
            int sumB = 0, sumG = 0, sumR = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int cy = Math.Clamp(k, 0, h - 1);
                int idx = cy * stride + colOff;
                sumB += tmp[idx]; sumG += tmp[idx + 1]; sumR += tmp[idx + 2];
            }

            for (int y = 0; y < h; y++)
            {
                int dst = y * stride + colOff;
                data[dst] = (byte)(sumB / window);
                data[dst + 1] = (byte)(sumG / window);
                data[dst + 2] = (byte)(sumR / window);
                data[dst + 3] = 255;

                int remY = Math.Clamp(y - radius, 0, h - 1);
                int addY = Math.Clamp(y + radius + 1, 0, h - 1);
                int remIdx = remY * stride + colOff;
                int addIdx = addY * stride + colOff;
                sumB += tmp[addIdx] - tmp[remIdx];
                sumG += tmp[addIdx + 1] - tmp[remIdx + 1];
                sumR += tmp[addIdx + 2] - tmp[remIdx + 2];
            }
        }
    }

    /// <summary>
    /// Draws a TrueType title overlay onto a BGRA32 VideoFrame (used identically by preview and export).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void DrawTitleOverlay(VideoFrame frame, TitleStyle style, double opacity, int projectHeight)
    {
        bool hasSolidBg = !string.IsNullOrWhiteSpace(style.BackgroundColorHex);
        bool hasText = !string.IsNullOrWhiteSpace(style.Text);
        if ((!hasSolidBg && !hasText) || opacity <= 0.01) return;

        GCHandle handle = GCHandle.Alloc(frame.Data, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(frame.Width, frame.Height, frame.Stride, PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            int alpha = Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);

            if (hasSolidBg)
            {
                Color cardColor = ParseHexColor(style.BackgroundColorHex!, Color.Black);
                if (alpha >= 255)
                {
                    g.Clear(cardColor);
                }
                else
                {
                    var prevSmooth = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.None;
                    using var cardBrush = new SolidBrush(Color.FromArgb(alpha, cardColor.R, cardColor.G, cardColor.B));
                    g.FillRectangle(cardBrush, 0, 0, frame.Width, frame.Height);
                    g.SmoothingMode = prevSmooth;
                }
            }

            if (!hasText) return;

            float heightScale = projectHeight > 0 ? (float)frame.Height / projectHeight : 1f;
            float fontSize = Math.Clamp((float)style.FontSize * heightScale, 10f, 300f);
            FontStyle fs = style.Bold ? FontStyle.Bold : FontStyle.Regular;

            using var font = CreateSafeFont(style.FontFamily, fontSize, fs);
            Color baseColor = ParseHexColor(style.ColorHex, Color.White);
            Color textColor = Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
            Color shadowColor = Color.FromArgb((int)(alpha * 0.7), 0, 0, 0);

            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.None
            };

            float padX = frame.Width * 0.06f;
            float maxTextW = frame.Width - padX * 2;
            SizeF measured = g.MeasureString(style.Text, font, (int)maxTextW, sf);

            float boxW = Math.Min(frame.Width - padX, measured.Width + 28f * heightScale);
            float boxH = measured.Height + 16f * heightScale;
            float boxX = (frame.Width - boxW) / 2f;
            float marginY = frame.Height * 0.08f;

            float boxY = style.VerticalPosition switch
            {
                TitleVerticalAlignment.Top => marginY,
                TitleVerticalAlignment.Center => (frame.Height - boxH) / 2f,
                _ => frame.Height - marginY - boxH
            };

            var rect = new RectangleF(boxX, boxY, boxW, boxH);

            if (style.ShowBackdrop)
            {
                int bgAlpha = Math.Clamp((int)Math.Round(opacity * 150.0), 0, 255);
                using var bgBrush = new SolidBrush(Color.FromArgb(bgAlpha, 12, 16, 22));
                g.FillRectangle(bgBrush, rect);
            }

            // Crisp drop shadow + main text
            float shadowOff = Math.Max(1.5f, 2.5f * heightScale);
            using var shadowBrush = new SolidBrush(shadowColor);
            using var textBrush = new SolidBrush(textColor);
            var shadowRect = new RectangleF(rect.X + shadowOff, rect.Y + shadowOff, rect.Width, rect.Height);
            g.DrawString(style.Text, font, shadowBrush, shadowRect, sf);
            g.DrawString(style.Text, font, textBrush, rect, sf);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Draws a clear, high-contrast missing media placeholder (never relies on color alone).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void DrawMissingMediaPlaceholder(VideoFrame frame, string displayName, string filePath)
    {
        frame.ClearBlack();
        GCHandle handle = GCHandle.Alloc(frame.Data, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(frame.Width, frame.Height, frame.Stride, PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            g.Clear(Color.FromArgb(255, 36, 28, 32));
            using var borderPen = new Pen(Color.FromArgb(255, 220, 80, 80), 4f);
            g.DrawRectangle(borderPen, 16, 16, frame.Width - 32, frame.Height - 32);

            float scale = frame.Height / 720f;
            using var titleFont = new Font("Segoe UI", Math.Max(14f, 28f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
            using var subFont = new Font("Segoe UI", Math.Max(11f, 16f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            using var white = new SolidBrush(Color.White);
            using var muted = new SolidBrush(Color.FromArgb(255, 210, 216, 224));

            g.DrawString($"! Missing Media: {displayName}", titleFont, white,
                new RectangleF(24, frame.Height * 0.34f, frame.Width - 48, 48 * scale), sf);
            g.DrawString("Use Clip -> Relink Missing Media (or click Find File) to locate it.", subFont, muted,
                new RectangleF(24, frame.Height * 0.48f, frame.Width - 48, 32 * scale), sf);
            g.DrawString(filePath, subFont, muted,
                new RectangleF(24, frame.Height * 0.58f, frame.Width - 48, 60 * scale), sf);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Composes a side-by-side Slip Edit preview showing the clip's new first frame (left)
    /// and new last frame (right) with their exact source timecodes.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ComposeSlipSideBySide(
        VideoFrame output,
        VideoFrame firstFrame,
        VideoFrame lastFrame,
        long sourceInFlicks,
        long sourceOutFlicks)
    {
        output.ClearBlack();
        GCHandle outHandle = GCHandle.Alloc(output.Data, GCHandleType.Pinned);
        GCHandle firstHandle = GCHandle.Alloc(firstFrame.Data, GCHandleType.Pinned);
        GCHandle lastHandle = GCHandle.Alloc(lastFrame.Data, GCHandleType.Pinned);
        try
        {
            using var dstBmp = new Bitmap(output.Width, output.Height, output.Stride, PixelFormat.Format32bppArgb, outHandle.AddrOfPinnedObject());
            using var leftBmp = new Bitmap(firstFrame.Width, firstFrame.Height, firstFrame.Stride, PixelFormat.Format32bppArgb, firstHandle.AddrOfPinnedObject());
            using var rightBmp = new Bitmap(lastFrame.Width, lastFrame.Height, lastFrame.Stride, PixelFormat.Format32bppArgb, lastHandle.AddrOfPinnedObject());
            using var g = Graphics.FromImage(dstBmp);

            g.Clear(Color.FromArgb(255, 18, 22, 28));
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            int gap = 12;
            int footerH = Math.Max(38, output.Height / 12);
            int halfW = (output.Width - gap * 3) / 2;
            int availH = output.Height - footerH - gap * 2;

            double aspect = (double)firstFrame.Width / Math.Max(1, firstFrame.Height);
            int drawW = halfW;
            int drawH = (int)Math.Round(drawW / aspect);
            if (drawH > availH)
            {
                drawH = availH;
                drawW = (int)Math.Round(drawH * aspect);
            }

            int leftX = gap + (halfW - drawW) / 2;
            int rightX = gap * 2 + halfW + (halfW - drawW) / 2;
            int y = gap + (availH - drawH) / 2;

            g.DrawImage(leftBmp, new Rectangle(leftX, y, drawW, drawH));
            g.DrawImage(rightBmp, new Rectangle(rightX, y, drawW, drawH));

            using var borderPen = new Pen(Color.FromArgb(255, 96, 165, 250), 2f);
            g.DrawRectangle(borderPen, leftX, y, drawW, drawH);
            g.DrawRectangle(borderPen, rightX, y, drawW, drawH);

            float fontSize = Math.Max(13f, output.Height / 34f);
            using var font = new Font("Consolas", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Color.White);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            g.DrawString($"SLIP IN: {Flicks.FormatTimecode(sourceInFlicks)}", font, brush,
                new RectangleF(gap, output.Height - footerH, halfW, footerH), sf);
            g.DrawString($"SLIP OUT: {Flicks.FormatTimecode(sourceOutFlicks)}", font, brush,
                new RectangleF(gap * 2 + halfW, output.Height - footerH, halfW, footerH), sf);
        }
        finally
        {
            outHandle.Free();
            firstHandle.Free();
            lastHandle.Free();
        }
    }

    [SupportedOSPlatform("windows")]
    private static Font CreateSafeFont(string family, float size, FontStyle style)
    {
        try { return new Font(family, size, style, GraphicsUnit.Pixel); }
        catch { return new Font("Segoe UI", size, style, GraphicsUnit.Pixel); }
    }

    private static Color ParseHexColor(string hex, Color fallback)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            string s = hex.Trim().TrimStart('#');
            if (s.Length == 6)
            {
                int r = Convert.ToInt32(s[..2], 16);
                int g = Convert.ToInt32(s[2..4], 16);
                int b = Convert.ToInt32(s[4..6], 16);
                return Color.FromArgb(255, r, g, b);
            }
        }
        catch { }
        return fallback;
    }
}

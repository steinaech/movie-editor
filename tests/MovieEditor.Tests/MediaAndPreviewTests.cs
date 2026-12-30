using System.Diagnostics;
using MovieEditor.Core;
using MovieEditor.Media;
using MovieEditor.Rendering;
using Xunit;
using Xunit.Abstractions;

namespace MovieEditor.Tests;

[Collection("MediaTests")]
public class MediaAndPreviewTests(TestMediaFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public void FFmpegLoader_InitializesSharedLibraries()
    {
        FFmpegLoader.EnsureInitialized();
        Assert.False(string.IsNullOrWhiteSpace(FFmpegLoader.LoadedRootPath));
        Assert.False(string.IsNullOrWhiteSpace(FFmpegLoader.LoadedVersionSummary));
        output.WriteLine($"Loaded FFmpeg from {FFmpegLoader.LoadedRootPath}: {FFmpegLoader.LoadedVersionSummary}");
    }

    [Fact]
    public void MediaProber_ProbesModernAndLegacyFormats()
    {
        MediaItem h264 = MediaProber.Probe(fixture.H264Mp4);
        Assert.True(h264.HasVideo && h264.HasAudio);
        Assert.Equal(1280, h264.Width);
        Assert.Equal(720, h264.Height);
        Assert.Contains("h264", h264.VideoCodec, StringComparison.OrdinalIgnoreCase);

        MediaItem vp9 = MediaProber.Probe(fixture.Vp9Webm);
        Assert.True(vp9.HasVideo && vp9.HasAudio);
        Assert.Equal(1280, vp9.Width);
        Assert.Equal(720, vp9.Height);
        Assert.Contains("vp9", vp9.VideoCodec, StringComparison.OrdinalIgnoreCase);

        MediaItem wmv = MediaProber.Probe(fixture.WmvFile);
        Assert.True(wmv.HasVideo && wmv.HasAudio);
        Assert.Equal(640, wmv.Width);
        Assert.Equal(360, wmv.Height);

        MediaItem avi = MediaProber.Probe(fixture.AviFile);
        Assert.True(avi.HasVideo && avi.HasAudio);
        Assert.Equal(640, avi.Width);
        Assert.Equal(360, avi.Height);

        MediaItem silent = MediaProber.Probe(fixture.SilentMp4);
        Assert.True(silent.HasVideo);
        Assert.False(silent.HasAudio);
    }

    [Fact]
    public void RotatedVideo_ProbesPortraitDimensionsAndDecodesUpright()
    {
        MediaItem rotated = MediaProber.Probe(fixture.RotatedMp4);
        output.WriteLine($"Rotated clip probed: {rotated.Width}x{rotated.Height}, rotation={rotated.RotationDegrees}°");

        Assert.True(rotated.RotationDegrees is 90 or 270, $"Expected 90 or 270 rotation, got {rotated.RotationDegrees}");
        Assert.Equal(360, rotated.Width);
        Assert.Equal(640, rotated.Height);

        // Decode into a 1280x720 landscape canvas: portrait video should be pillarboxed with black bars on left/right
        // and green pixels in the center!
        using var decoder = new ClipDecoder(fixture.RotatedMp4, 1280, 720);
        var pool = new VideoFramePool(1280, 720);
        VideoFrame? frame = decoder.SeekToSourceTime(0, pool);
        Assert.NotNull(frame);

        // Left bar pixel (x=10, y=360) should be black (B=0, G=0, R=0)
        int leftIdx = 360 * frame!.Stride + 10 * 4;
        Assert.Equal(0, frame.Data[leftIdx]);
        Assert.Equal(0, frame.Data[leftIdx + 1]);
        Assert.Equal(0, frame.Data[leftIdx + 2]);

        // Center pixel (x=640, y=360) should be green (G > 100, R < 30, B < 30)
        int centerIdx = 360 * frame.Stride + 640 * 4;
        Assert.True(frame.Data[centerIdx + 1] > 100, $"Expected green center pixel, got BGRA=({frame.Data[centerIdx]},{frame.Data[centerIdx + 1]},{frame.Data[centerIdx + 2]},{frame.Data[centerIdx + 3]})");
    }

    [Fact]
    public void TwoDifferentFormats_CutPlaysWithoutHitchAndAudioStaysSynced()
    {
        // Clip 1: blue H.264/AAC MP4 (3s) -> Cut at 3.0s -> Clip 2: red VP9/Opus WebM (3s)
        var project = BuildTwoClipProject(fixture.H264Mp4, fixture.Vp9Webm);
        long cutPoint = project.GetVideoClipsOrdered()[0].TimelineEnd;

        using var renderer = new TimelineRenderer(project);
        using var engine = new PlaybackEngine(renderer, useHardwareAudio: false);

        bool sawBlueBeforeCut = false;
        bool sawRedAfterCut = false;
        int framesPresented = 0;

        engine.FramePresented += e =>
        {
            framesPresented++;
            int mid = (e.Frame.Height / 2) * e.Frame.Stride + (e.Frame.Width / 2) * 4;
            byte b = e.Frame.Data[mid];
            byte g = e.Frame.Data[mid + 1];
            byte r = e.Frame.Data[mid + 2];

            if (e.TimelineTimeFlicks < cutPoint - Flicks.FromMilliseconds(100) && b > 180 && r < 40)
                sawBlueBeforeCut = true;
            if (e.TimelineTimeFlicks > cutPoint + Flicks.FromMilliseconds(100) && r > 180 && b < 40)
                sawRedAfterCut = true;
        };

        // Start 0.9 seconds before the cut (gives pre-roll plenty of time to open & decode Clip 2's first frame)
        engine.SeekSync(cutPoint - Flicks.FromSeconds(0.9));
        engine.Play();
        Thread.Sleep(1800); // play across the cut into Clip 2
        engine.Pause();

        output.WriteLine(
            $"Frames={framesPresented}, CutSwitches={renderer.CutSwitchCount}, " +
            $"LastCutSwitchMs={renderer.LastCutSwitchMs:F2} ms, MaxAbsAvSyncMs={engine.MaxAbsAvSyncErrorMs:F2} ms, " +
            $"Drops={engine.TotalDroppedFrames}");

        Assert.True(sawBlueBeforeCut, "Did not observe blue frames from H.264 Clip 1 before cut.");
        Assert.True(sawRedAfterCut, "Did not observe red frames from VP9 Clip 2 after cut.");
        Assert.True(renderer.CutSwitchCount >= 1, "Expected at least one cut transition.");
        // Pre-rolled swap should take well under 1 frame (33.3 ms at 30 fps)
        Assert.True(renderer.LastCutSwitchMs < 33.3, $"Cut switch took {renderer.LastCutSwitchMs:F2} ms (target < 33.3 ms).");
        // Audio-video sync must stay well within the 40 ms target
        Assert.True(engine.MaxAbsAvSyncErrorMs < 40.0, $"Max A/V sync error was {engine.MaxAbsAvSyncErrorMs:F2} ms (target < 40 ms).");
    }

    [Fact]
    public void AudioPipeline_ContinuousNonZeroSamplesAcrossFormatCut()
    {
        var project = BuildTwoClipProject(fixture.H264Mp4, fixture.Vp9Webm);
        long cutPoint = project.GetVideoClipsOrdered()[0].TimelineEnd;

        using var renderer = new TimelineRenderer(project);
        VideoFrame? initial = renderer.PreparePlaybackAt(cutPoint - Flicks.FromSeconds(0.5));
        renderer.FramePool.Return(initial);

        // Give background audio pre-roll a brief moment
        Thread.Sleep(150);

        // Read 1.0 second of stereo 48 kHz audio spanning 0.5s before cut to 0.5s after cut
        int totalAudioFrames = 48_000;
        float[] pcm = new float[totalAudioFrames * 2];
        int read = renderer.ReadAudioFrames(pcm, 0, totalAudioFrames);

        Assert.Equal(totalAudioFrames, read);

        // Measure RMS energy in the first 0.4s (Clip 1 AAC 440Hz) and last 0.4s (Clip 2 Opus 660Hz)
        double rmsBefore = ComputeRms(pcm, 0, 19_200 * 2);
        double rmsAfter = ComputeRms(pcm, 28_800 * 2, 19_200 * 2);
        output.WriteLine($"Audio RMS before cut (AAC 440Hz): {rmsBefore:F4}, after cut (Opus 660Hz): {rmsAfter:F4}");

        Assert.True(rmsBefore > 0.05, $"Expected audible signal before cut, got RMS {rmsBefore:F4}");
        Assert.True(rmsAfter > 0.05, $"Expected audible signal after cut, got RMS {rmsAfter:F4}");
    }

    [Fact]
    public void PausedSeek_1080pH264_UsuallyCompletesWithin150ms()
    {
        MediaItem media = MediaProber.Probe(fixture.H2641080pMp4, "m-1080p");
        var project = new Project
        {
            Width = 1920,
            Height = 1080,
            FrameRate = FrameRate.Fps30
        };
        project.Media.Add(media);
        project.Clips.Add(new Clip
        {
            Id = "c-1080p",
            MediaId = media.Id,
            Track = TrackKind.Video,
            TimelineStart = 0,
            Duration = media.DurationFlicks,
            SourceStart = 0
        });

        using var renderer = new TimelineRenderer(project);
        using var engine = new PlaybackEngine(renderer, useHardwareAudio: false);

        // Warm up decoder open
        engine.SeekSync(0);

        // Seek to 10 spread-out timestamps including worst-case mid-GOP positions (GOP=60 frames = 2.0s)
        double[] targetSeconds = [1.8, 7.5, 3.9, 12.6, 5.7, 9.9, 1.5, 13.8, 6.3, 10.7];
        var latencies = new List<double>();

        foreach (double sec in targetSeconds)
        {
            double ms = engine.SeekSync(Flicks.FromSeconds(sec));
            latencies.Add(ms);
            output.WriteLine($"1080p H.264 seek to {sec:F1}s: {ms:F1} ms");
        }

        latencies.Sort();
        double median = latencies[latencies.Count / 2];
        double p90 = latencies[(int)Math.Floor((latencies.Count - 1) * 0.9)];
        output.WriteLine($"1080p H.264 Seek Latency -> median={median:F1} ms, p90={p90:F1} ms, max={latencies[^1]:F1} ms");

        Assert.True(median < 150.0, $"Median 1080p H.264 paused seek latency was {median:F1} ms (target < 150 ms).");
    }

    [Fact]
    public void LegacyFormats_WmvAndAvi_DecodeAndCutCleanly()
    {
        var project = BuildTwoClipProject(fixture.WmvFile, fixture.AviFile);
        long cutPoint = project.GetVideoClipsOrdered()[0].TimelineEnd;

        using var renderer = new TimelineRenderer(project);

        VideoFrame? f1 = renderer.RenderVideoFrameAt(Flicks.FromSeconds(0.5));
        VideoFrame? f2 = renderer.RenderVideoFrameAt(cutPoint + Flicks.FromSeconds(0.5));

        Assert.NotNull(f1);
        Assert.NotNull(f2);
        Assert.Equal(project.Width, f1!.Width);
        Assert.Equal(project.Height, f1.Height);
        Assert.Equal(project.Width, f2!.Width);
        Assert.Equal(project.Height, f2.Height);
        Assert.True(HasNonBlackPixels(f1), "WMV frame should have non-black pixels.");
        Assert.True(HasNonBlackPixels(f2), "AVI frame should have non-black pixels.");

        renderer.FramePool.Return(f1);
        renderer.FramePool.Return(f2);
    }

    [Fact]
    public void FastScrubAndFrameCache_RespondRapidlyWithoutBacklog()
    {
        MediaItem media = MediaProber.Probe(fixture.H2641080pMp4, "m-1080p");
        var project = new Project { Width = 1920, Height = 1080, FrameRate = FrameRate.Fps30 };
        project.Media.Add(media);
        project.Clips.Add(new Clip
        {
            Id = "c-1080p", MediaId = media.Id, Track = TrackKind.Video,
            TimelineStart = 0, Duration = media.DurationFlicks, SourceStart = 0
        });

        using var renderer = new TimelineRenderer(project, previewMaxHeight: 720);
        using var engine = new PlaybackEngine(renderer, useHardwareAudio: false);

        // Warm up open
        engine.SeekSync(0);

        // 1. Measure FastPreview scrub latency across 1080p H.264 (scaled to 720p preview)
        double[] dragTargets = [1.8, 3.7, 5.9, 8.2, 10.6, 12.9, 14.1, 6.4, 2.3, 9.5];
        var fastLatencies = new List<double>();
        foreach (double sec in dragTargets)
        {
            var sw = Stopwatch.StartNew();
            VideoFrame? f = renderer.RenderVideoFrameAt(Flicks.FromSeconds(sec), SeekMode.FastPreview);
            sw.Stop();
            Assert.NotNull(f);
            renderer.FramePool.Return(f);
            fastLatencies.Add(sw.Elapsed.TotalMilliseconds);
        }

        fastLatencies.Sort();
        double fastMedian = fastLatencies[fastLatencies.Count / 2];
        output.WriteLine($"1080p FastPreview scrub median={fastMedian:F1} ms, max={fastLatencies[^1]:F1} ms");
        Assert.True(fastMedian < 40.0, $"FastPreview scrub median was {fastMedian:F1} ms (expected < 40 ms).");

        // 2. Verify exact-frame cache makes revisit / backward step near-instant (< 5 ms)
        long tExact = Flicks.FromSeconds(7.5);
        double firstExactMs = engine.SeekSync(tExact);
        double cachedExactMs = engine.SeekSync(tExact);
        output.WriteLine($"Exact seek first={firstExactMs:F1} ms, cached revisit={cachedExactMs:F2} ms");
        Assert.True(cachedExactMs < 5.0, $"Cached exact frame revisit took {cachedExactMs:F2} ms (expected < 5 ms).");

        // 3. Verify 25 rapid Scrub() bursts coalesce cleanly without hanging
        var burstSw = Stopwatch.StartNew();
        for (int i = 0; i < 25; i++)
        {
            engine.Scrub(Flicks.FromSeconds(0.5 + i * 0.5));
            Thread.Sleep(5);
        }
        long finalTarget = Flicks.FromSeconds(11.2);
        engine.Seek(finalTarget);
        Thread.Sleep(200);
        burstSw.Stop();

        Assert.Equal(finalTarget, engine.CurrentTimeFlicks);
        output.WriteLine($"25-step scrub burst + exact settle completed in {burstSw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void SilentClip_RendersVideoAndOutputsCleanSilence()
    {
        MediaItem silent = MediaProber.Probe(fixture.SilentMp4, "m-silent");
        var project = new Project { Width = silent.Width, Height = silent.Height, FrameRate = silent.FrameRate };
        project.Media.Add(silent);
        project.Clips.Add(new Clip
        {
            Id = "c-silent", MediaId = silent.Id, Track = TrackKind.Video,
            TimelineStart = 0, Duration = silent.DurationFlicks, SourceStart = 0
        });

        using var renderer = new TimelineRenderer(project);
        VideoFrame? f = renderer.PreparePlaybackAt(0);
        Assert.NotNull(f);
        Assert.True(HasNonBlackPixels(f!));
        renderer.FramePool.Return(f);

        float[] pcm = new float[4800 * 2];
        Array.Fill(pcm, 1.0f);
        int read = renderer.ReadAudioFrames(pcm, 0, 4800);
        Assert.Equal(4800, read);
        Assert.All(pcm, sample => Assert.Equal(0.0f, sample));
    }

    [Fact]
    public void TenMinuteTimeline_CutNearMinuteTenStaysWithin40msAvSync()
    {
        MediaItem m1 = MediaProber.Probe(fixture.H264Mp4, "m1");
        MediaItem m2 = MediaProber.Probe(fixture.Vp9Webm, "m2");

        var project = new Project
        {
            Width = 1280,
            Height = 720,
            FrameRate = FrameRate.Fps30,
            AudioSampleRate = 48_000,
            AudioChannels = 2
        };
        project.Media.Add(m1);
        project.Media.Add(m2);

        long clipLen = Flicks.FromSeconds(3.0);
        // 200 alternating clips = exactly 10 minutes (600 seconds)
        for (int i = 0; i < 200; i++)
        {
            project.Clips.Add(new Clip
            {
                Id = $"clip-{i}",
                MediaId = (i % 2 == 0) ? m1.Id : m2.Id,
                Track = TrackKind.Video,
                TimelineStart = i * clipLen,
                Duration = clipLen,
                SourceStart = 0
            });
        }

        Assert.Equal(Flicks.FromSeconds(600.0), project.GetTotalDuration());

        using var renderer = new TimelineRenderer(project);
        using var engine = new PlaybackEngine(renderer, useHardwareAudio: false);

        // Play across the cut at 9:57.00 (clip 198 H.264 -> clip 199 VP9)
        long cutAt9m57s = Flicks.FromSeconds(597.0);
        engine.SeekSync(cutAt9m57s - Flicks.FromSeconds(0.8));
        engine.Play();
        Thread.Sleep(1600);
        engine.Pause();

        output.WriteLine(
            $"10-min timeline cut @ 9:57 -> CutSwitchMs={renderer.LastCutSwitchMs:F2} ms, " +
            $"MaxAbsAvSyncMs={engine.MaxAbsAvSyncErrorMs:F2} ms, Drops={engine.TotalDroppedFrames}");

        Assert.True(renderer.CutSwitchCount >= 1);
        Assert.True(renderer.LastCutSwitchMs < 33.3, $"Cut switch at 9:57 took {renderer.LastCutSwitchMs:F2} ms.");
        Assert.True(engine.MaxAbsAvSyncErrorMs < 40.0, $"Max A/V sync error at 9:57 was {engine.MaxAbsAvSyncErrorMs:F2} ms.");
    }

    private static Project BuildTwoClipProject(string path1, string path2)
    {
        MediaItem m1 = MediaProber.Probe(path1, "m1");
        MediaItem m2 = MediaProber.Probe(path2, "m2");

        var project = new Project
        {
            Width = m1.Width,
            Height = m1.Height,
            FrameRate = m1.FrameRate,
            AudioSampleRate = 48_000,
            AudioChannels = 2
        };
        project.Media.Add(m1);
        project.Media.Add(m2);

        long d1 = project.FrameRate.SnapToFrame(m1.DurationFlicks);
        long d2 = project.FrameRate.SnapToFrame(m2.DurationFlicks);

        project.Clips.Add(new Clip
        {
            Id = "clip-1", MediaId = m1.Id, Track = TrackKind.Video,
            TimelineStart = 0, Duration = d1, SourceStart = 0
        });
        project.Clips.Add(new Clip
        {
            Id = "clip-2", MediaId = m2.Id, Track = TrackKind.Video,
            TimelineStart = d1, Duration = d2, SourceStart = 0
        });

        return project;
    }

    [Fact]
    public void MonoAviAudio_UpmixesCleanlyToStereoWithoutClicks()
    {
        // Generate a real mono 44.1 kHz ADPCM-MS AVI with a pure 440 Hz sine wave (same format as classic camera AVIs)
        string aviPath = Path.Combine(Path.GetTempPath(), $"me-mono-adpcm-{Guid.NewGuid():N}.avi");
        try
        {
            var psi = new ProcessStartInfo("ffmpeg",
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=320x240:rate=30:duration=2.0 " +
                $"-f lavfi -i \"sine=frequency=440:sample_rate=44100:duration=2.0\" " +
                $"-c:v mpeg4 -c:a adpcm_ms -ac 1 -ar 44100 \"{aviPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi)!)
            {
                string err = proc.StandardError.ReadToEnd();
                proc.WaitForExit(15000);
                Assert.True(proc.ExitCode == 0, $"ffmpeg failed: {err}");
            }

            using var dec = new ClipDecoder(aviPath, 320, 240, false, outSampleRate: 48000, outChannels: 2);
            Assert.True(dec.HasAudio);

            var allFrames = new List<float>(48000 * 2 * 3);
            float[] buf = new float[2048 * 2];
            int totalFrames = 0;
            while (true)
            {
                int r = dec.ReadAudioFrames(buf, 0, 2048, out _);
                if (r <= 0) break;
                for (int i = 0; i < r * 2; i++) allFrames.Add(buf[i]);
                totalFrames += r;
            }

            // Expected ~2.0s @ 48 kHz = ~96,000 stereo frames (with the old mono-as-stereo bug it was halved & garbled)
            Assert.InRange(totalFrames, 90_000, 102_000);

            // Check middle 1 second: L and R must be identical (clean mono upmix), finite, and smooth (max step for 440 Hz @ 48 kHz is ~0.06, clicks jump > 0.4)
            float maxChannelDiff = 0f;
            float maxStep = 0f;
            int start = 24000;
            int end = Math.Min(totalFrames - 1, 72000);
            for (int f = start; f < end; f++)
            {
                float l = allFrames[f * 2];
                float r = allFrames[f * 2 + 1];
                Assert.True(float.IsFinite(l) && float.IsFinite(r));
                float diff = MathF.Abs(l - r);
                if (diff > maxChannelDiff) maxChannelDiff = diff;
                if (f > start)
                {
                    float step = MathF.Abs(l - allFrames[(f - 1) * 2]);
                    if (step > maxStep) maxStep = step;
                }
            }

            output.WriteLine($"Mono ADPCM AVI: totalFrames={totalFrames}, maxChannelDiff={maxChannelDiff:F6}, maxStep={maxStep:F4}");
            Assert.True(maxChannelDiff < 0.0001f, $"Expected identical L/R mono upmix, got diff={maxChannelDiff}");
            Assert.True(maxStep < 0.25f, $"Detected audio click/discontinuity in mono AVI: maxStep={maxStep}");

            // Also verify real user AVI if present (read-only)
            const string realAvi = @"E:\Videos\Concerts\Alesana Concert 2009\VID00001.AVI";
            if (File.Exists(realAvi))
            {
                using var realDec = new ClipDecoder(realAvi, 320, 240, false, outSampleRate: 48000, outChannels: 2);
                int realTotal = 0;
                float realMaxDiff = 0f;
                while (true)
                {
                    int r = realDec.ReadAudioFrames(buf, 0, 2048, out _);
                    if (r <= 0) break;
                    for (int f = 0; f < r; f++)
                    {
                        float d = MathF.Abs(buf[f * 2] - buf[f * 2 + 1]);
                        if (d > realMaxDiff) realMaxDiff = d;
                    }
                    realTotal += r;
                }
                output.WriteLine($"Real VID00001.AVI: totalFrames={realTotal}, maxChannelDiff={realMaxDiff:F6}");
                Assert.InRange(realTotal, 340_000, 400_000); // ~7.7s @ 48 kHz
                Assert.True(realMaxDiff < 0.0001f);
            }
        }
        finally
        {
            if (File.Exists(aviPath)) File.Delete(aviPath);
        }
    }

    private static double ComputeRms(float[] data, int offset, int count)
    {
        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            float s = data[offset + i];
            sum += s * s;
        }
        return Math.Sqrt(sum / Math.Max(1, count));
    }

    private static bool HasNonBlackPixels(VideoFrame frame)
    {
        for (int i = 0; i < frame.Data.Length; i += 16)
        {
            if (frame.Data[i] > 10 || frame.Data[i + 1] > 10 || frame.Data[i + 2] > 10)
                return true;
        }
        return false;
    }
}

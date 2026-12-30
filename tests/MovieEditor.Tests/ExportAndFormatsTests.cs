using System.Diagnostics;
using System.Text.Json;
using MovieEditor.Core;
using MovieEditor.Media;
using MovieEditor.Rendering;
using Xunit;
using Xunit.Abstractions;

namespace MovieEditor.Tests;

[Collection("MediaTests")]
public class ExportAndFormatsTests(TestMediaFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public void AllFormats_Hevc_Av1_Vfr_Hdr_StillImage_ProbeAndDecodeCleanly()
    {
        foreach (string path in new[] { fixture.HevcMp4, fixture.Av1Mkv, fixture.VfrMp4, fixture.HdrMp4, fixture.StillPng })
        {
            MediaItem m = MediaProber.Probe(path);
            output.WriteLine($"Probed {Path.GetFileName(path)}: {m.Width}x{m.Height}, codec={m.VideoCodec}, hdr={m.IsHdr}, still={m.IsStillImage}, dur={Flicks.ToSeconds(m.DurationFlicks):F2}s");
            Assert.True(m.HasVideo);
            Assert.True(m.Width > 0 && m.Height > 0);

            using var dec = new ClipDecoder(path, 640, 360);
            var pool = new VideoFramePool(640, 360);
            VideoFrame? f = dec.SeekToSourceTime(0, pool);
            Assert.NotNull(f);
            pool.Return(f);
        }

        Assert.True(MediaProber.Probe(fixture.HdrMp4).IsHdr);
        Assert.True(MediaProber.Probe(fixture.StillPng).IsStillImage);
        Assert.Equal(Project.DefaultStillImageDuration, MediaProber.Probe(fixture.StillPng).DurationFlicks);
    }

    [Fact]
    public void FillAndCrop_FillsEdgesWithoutBlackBars_OnPortraitMedia()
    {
        // RotatedMp4 is portrait 360x640 (green). In a 1280x720 landscape canvas:
        // Fit (FillAndCrop=false) has black pillarbox at x=10; FillAndCrop=true fills x=10 with green!
        using var fitDec = new ClipDecoder(fixture.RotatedMp4, 1280, 720, fillAndCrop: false);
        using var cropDec = new ClipDecoder(fixture.RotatedMp4, 1280, 720, fillAndCrop: true);
        var pool = new VideoFramePool(1280, 720);

        VideoFrame? fit = fitDec.SeekToSourceTime(0, pool);
        VideoFrame? crop = cropDec.SeekToSourceTime(0, pool);
        Assert.NotNull(fit);
        Assert.NotNull(crop);

        int edgeIdx = 360 * fit!.Stride + 10 * 4;
        Assert.Equal(0, fit.Data[edgeIdx + 1]); // Black bar in Fit mode
        Assert.True(crop!.Data[edgeIdx + 1] > 100, "Expected green edge pixel in FillAndCrop mode.");

        pool.Return(fit);
        pool.Return(crop);
    }

    [Fact]
    public void DiskCachedThumbnailsAndWaveforms_GenerateAndHitDiskCache()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), $"me-cache-{Guid.NewGuid():N}");
        try
        {
            var cache = new MediaAssetCache(cacheDir);
            ThumbnailBitmap? t1 = cache.GetOrCreateThumbnail(fixture.H264Mp4, Flicks.FromSeconds(0.5), 160, 90);
            Assert.NotNull(t1);
            Assert.Equal(160 * 90 * 4, t1!.BgraPixels.Length);

            // Second call hits disk cache
            var sw = Stopwatch.StartNew();
            ThumbnailBitmap? t2 = cache.GetOrCreateThumbnail(fixture.H264Mp4, Flicks.FromSeconds(0.5), 160, 90);
            sw.Stop();
            Assert.NotNull(t2);
            Assert.Equal(t1.BgraPixels, t2!.BgraPixels);
            output.WriteLine($"Thumbnail disk cache hit in {sw.Elapsed.TotalMilliseconds:F2} ms");

            WaveformData? wf = cache.GetOrCreateWaveform(fixture.H264Mp4);
            Assert.NotNull(wf);
            Assert.True(wf!.Peaks.Length > 50);
            Assert.True(wf.Peaks.Max() > 0.05f, "Expected audible waveform peaks.");
        }
        finally
        {
            try { Directory.Delete(cacheDir, true); } catch { }
        }
    }

    [Fact]
    public void SlipSideBySidePreview_ComposesBothFirstAndLastFrames()
    {
        MediaItem m1 = MediaProber.Probe(fixture.H264Mp4, "m1");
        var project = new Project { Width = 640, Height = 360, FrameRate = FrameRate.Fps30 };
        project.Media.Add(m1);
        var clip = new Clip { Id = "c1", MediaId = "m1", Track = TrackKind.Video, TimelineStart = 0, Duration = Flicks.PerSecond, SourceStart = 0 };
        project.Clips.Add(clip);

        using var renderer = new TimelineRenderer(project);
        VideoFrame? slip = renderer.RenderSlipPreview(clip, Flicks.FromSeconds(0.5));
        Assert.NotNull(slip);

        // Both left half (x=160, y=150) and right half (x=480, y=150) should show blue pixels from clip
        int leftIdx = 150 * slip!.Stride + 160 * 4;
        int rightIdx = 150 * slip.Stride + 480 * 4;
        Assert.True(slip.Data[leftIdx] > 150, "Expected blue frame on left half of Slip preview.");
        Assert.True(slip.Data[rightIdx] > 150, "Expected blue frame on right half of Slip preview.");
        renderer.FramePool.Return(slip);
    }

    [Fact]
    public void ExportMp4_MatchesPreviewAcrossCutCrossfadeTitleAndMusic_VerifiedWithFfprobe()
    {
        MediaItem mBlue = MediaProber.Probe(fixture.H264Mp4, "m-blue");
        MediaItem mRed = MediaProber.Probe(fixture.Vp9Webm, "m-red");
        MediaItem mStill = MediaProber.Probe(fixture.StillPng, "m-still");
        MediaItem mMusic = MediaProber.Probe(fixture.MusicWav, "m-music");

        var project = new Project
        {
            Width = 640,
            Height = 360,
            FrameRate = FrameRate.Fps30,
            AudioSampleRate = 48_000,
            AudioChannels = 2
        };
        project.Media.AddRange([mBlue, mRed, mStill, mMusic]);

        // Timeline (total 4.0s):
        // 0.0 - 2.0s: Blue H.264 (with linked Audio)
        // 1.5 - 3.0s: Red VP9 (0.5s Crossfade from 1.5s to 2.0s!)
        // 3.0 - 4.0s: Green Still PNG (hard cut at 3.0s!)
        // 0.0 - 4.0s: Music WAV at 0.35 volume with 0.3s fade in/out
        // 0.3 - 1.2s: Title Overlay "HELLO EXPORT"
        project.Clips.Add(new Clip { Id = "v1", MediaId = mBlue.Id, Track = TrackKind.Video, TimelineStart = 0, Duration = Flicks.FromSeconds(2.0), LinkedClipId = "a1" });
        project.Clips.Add(new Clip { Id = "a1", MediaId = mBlue.Id, Track = TrackKind.Audio, TimelineStart = 0, Duration = Flicks.FromSeconds(2.0), LinkedClipId = "v1" });
        project.Clips.Add(new Clip { Id = "v2", MediaId = mRed.Id, Track = TrackKind.Video, TimelineStart = Flicks.FromSeconds(1.5), Duration = Flicks.FromSeconds(1.5), LinkedClipId = "a2" });
        project.Clips.Add(new Clip { Id = "a2", MediaId = mRed.Id, Track = TrackKind.Audio, TimelineStart = Flicks.FromSeconds(1.5), Duration = Flicks.FromSeconds(1.5), LinkedClipId = "v2" });
        project.Clips.Add(new Clip { Id = "v3", MediaId = mStill.Id, Track = TrackKind.Video, TimelineStart = Flicks.FromSeconds(3.0), Duration = Flicks.FromSeconds(1.0) });
        project.Clips.Add(new Clip { Id = "mus", MediaId = mMusic.Id, Track = TrackKind.Music, TimelineStart = 0, Duration = Flicks.FromSeconds(4.0), Volume = 0.35, FadeInDuration = Flicks.FromSeconds(0.3), FadeOutDuration = Flicks.FromSeconds(0.3) });
        project.Clips.Add(new Clip { Id = "tit", MediaId = "", Track = TrackKind.Title, TimelineStart = Flicks.FromSeconds(0.3), Duration = Flicks.FromSeconds(0.9), Title = new TitleStyle { Text = "HELLO EXPORT", FontSize = 36 } });

        string outMp4 = Path.Combine(fixture.TempDir, "exported_movie.mp4");
        var exporter = new VideoExporter();

        // Guard: must refuse overwriting any source file!
        Assert.Throws<InvalidOperationException>(() => VideoExporter.ValidateNotOverwritingSource(project, fixture.H264Mp4));

        var progressReports = new List<ExportProgress>();
        var result = exporter.Export(
            project,
            new ExportOptions
            {
                OutputPath = outMp4,
                Codec = ExportCodec.H264,
                Width = 640,
                Height = 360,
                FrameRate = FrameRate.Fps30,
                Quality = ExportQuality.Standard,
                PreferHardwareEncoder = true // Tests NVENC on RTX 3060 Ti with automatic libx264 fallback!
            },
            new SyncProgress<ExportProgress>(p => progressReports.Add(p)));

        output.WriteLine($"Exported MP4 using {result.VideoEncoderUsed}: {result.FramesEncoded} frames in {result.Elapsed.TotalSeconds:F2}s");
        Assert.True(File.Exists(outMp4));
        Assert.Equal(120, result.FramesEncoded);
        Assert.True(progressReports.Count >= 2);
        Assert.Equal(1.0, progressReports[^1].Fraction);

        // Verify with ffprobe: stream count, codec, frame count, duration, and A/V sync!
        using var ffprobeDoc = RunFfprobeJson(outMp4);
        var streams = ffprobeDoc.RootElement.GetProperty("streams");
        JsonElement? vStream = null;
        JsonElement? aStream = null;
        foreach (var s in streams.EnumerateArray())
        {
            string type = s.GetProperty("codec_type").GetString()!;
            if (type == "video") vStream = s;
            if (type == "audio") aStream = s;
        }

        Assert.NotNull(vStream);
        Assert.NotNull(aStream);
        Assert.Equal("h264", vStream!.Value.GetProperty("codec_name").GetString());
        Assert.Equal(640, vStream.Value.GetProperty("width").GetInt32());
        Assert.Equal(360, vStream.Value.GetProperty("height").GetInt32());
        Assert.Equal("120", vStream.Value.GetProperty("nb_frames").GetString());
        Assert.Equal("aac", aStream!.Value.GetProperty("codec_name").GetString());

        double vDur = double.Parse(vStream.Value.GetProperty("duration").GetString()!);
        double aDur = double.Parse(aStream.Value.GetProperty("duration").GetString()!);
        output.WriteLine($"ffprobe durations: video={vDur:F3}s, audio={aDur:F3}s, diff={Math.Abs(vDur - aDur) * 1000:F1} ms");
        Assert.InRange(vDur, 3.95, 4.05);
        Assert.True(Math.Abs(vDur - aDur) < 0.08, $"Audio/video duration mismatch: {Math.Abs(vDur - aDur):F3}s");

        // Compare preview frames vs exported MP4 frames across:
        // - 0.8s (Blue + Title), 1.75s (Mid-Crossfade Purple!), 2.5s (Before cut: Red), 3.3s (After cut: Green)
        using var previewRenderer = new TimelineRenderer(project);
        using var exportedDecoder = new ClipDecoder(outMp4, 640, 360);
        var pool = new VideoFramePool(640, 360);

        foreach (double sec in new[] { 0.8, 1.75, 2.5, 3.3 })
        {
            long t = Flicks.FromSeconds(sec);
            VideoFrame? prev = previewRenderer.RenderVideoFrameAt(t, SeekMode.Exact);
            VideoFrame? exp = exportedDecoder.SeekToSourceTime(t, pool, SeekMode.Exact);
            Assert.NotNull(prev);
            Assert.NotNull(exp);

            double mad = MeanAbsoluteRgbDiff(prev!, exp!);
            output.WriteLine($"Preview vs Export @ {sec:F2}s -> MAD={mad:F2}/255");
            // H.264 YUV420p compression typically has MAD < 8 on flat/title frames
            Assert.True(mad < 15.0, $"Preview vs Export diverged at {sec:F2}s (MAD={mad:F2})");

            previewRenderer.FramePool.Return(prev);
            pool.Return(exp);
        }
    }

    [Fact]
    public void ExportMp4_CancellationDeletesTempFileAndLeavesNoCorruptOutput()
    {
        MediaItem mBlue = MediaProber.Probe(fixture.H264Mp4, "m-blue");
        var project = new Project { Width = 640, Height = 360, FrameRate = FrameRate.Fps30 };
        project.Media.Add(mBlue);
        project.Clips.Add(new Clip { Id = "v1", MediaId = mBlue.Id, Track = TrackKind.Video, TimelineStart = 0, Duration = Flicks.FromSeconds(3.0) });

        string outDir = Path.Combine(fixture.TempDir, "cancel-test");
        Directory.CreateDirectory(outDir);
        string outMp4 = Path.Combine(outDir, "cancelled.mp4");

        using var cts = new CancellationTokenSource();
        var exporter = new VideoExporter();

        Assert.Throws<OperationCanceledException>(() =>
            exporter.Export(
                project,
                new ExportOptions { OutputPath = outMp4, Width = 640, Height = 360, FrameRate = FrameRate.Fps30, PreferHardwareEncoder = false },
                new SyncProgress<ExportProgress>(_ => cts.Cancel()),
                cts.Token));

        Assert.False(File.Exists(outMp4));
        Assert.Empty(Directory.GetFiles(outDir, "*.tmp.mp4"));
    }

    [Fact]
    public void ExportMp4_HevcCodecOption_ProducesValidHevcMp4()
    {
        MediaItem mBlue = MediaProber.Probe(fixture.H264Mp4, "m-blue");
        var project = new Project { Width = 320, Height = 180, FrameRate = FrameRate.Fps30 };
        project.Media.Add(mBlue);
        project.Clips.Add(new Clip { Id = "v1", MediaId = mBlue.Id, Track = TrackKind.Video, TimelineStart = 0, Duration = Flicks.PerSecond });

        string outHevc = Path.Combine(fixture.TempDir, "exported_hevc.mp4");
        var exporter = new VideoExporter();
        var res = exporter.Export(project, new ExportOptions
        {
            OutputPath = outHevc,
            Codec = ExportCodec.Hevc,
            Width = 320,
            Height = 180,
            FrameRate = FrameRate.Fps30,
            Quality = ExportQuality.Standard,
            PreferHardwareEncoder = true
        });

        output.WriteLine($"HEVC export used {res.VideoEncoderUsed}: {res.FramesEncoded} frames in {res.Elapsed.TotalSeconds:F2}s");
        Assert.True(File.Exists(outHevc));
        using var doc = RunFfprobeJson(outHevc);
        bool sawHevc = false;
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (s.GetProperty("codec_type").GetString() == "video")
                sawHevc = s.GetProperty("codec_name").GetString() == "hevc";
        }
        Assert.True(sawHevc, "Expected HEVC video stream in exported MP4.");
    }

    [Fact]
    public void AllTransitionsAndEffects_RenderExpectedPixels_AndExportMatchesPreview()
    {
        // 1. Verify all 5 transitions at p = 0.5 between solid blue (A) and solid red (B)
        VideoFrame MakeSolid(byte b, byte g, byte r)
        {
            var f = new VideoFrame(120, 80);
            for (int i = 0; i < f.Data.Length; i += 4)
            {
                f.Data[i] = b; f.Data[i + 1] = g; f.Data[i + 2] = r; f.Data[i + 3] = 255;
            }
            return f;
        }

        // Crossfade: purple mid-frame
        var cf = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(cf, MakeSolid(0, 0, 240), 0.5, TransitionType.Crossfade);
        int mid = 40 * cf.Stride + 60 * 4;
        Assert.InRange(cf.Data[mid], 100, 140);
        Assert.InRange(cf.Data[mid + 2], 100, 140);

        // FadeThroughBlack: pure black at midpoint p = 0.5
        var ftb = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(ftb, MakeSolid(0, 0, 240), 0.5, TransitionType.FadeThroughBlack);
        Assert.True(ftb.Data[mid] < 5 && ftb.Data[mid + 2] < 5);

        // WipeLeft: left side stays blue (A), right side becomes red (B)
        var wl = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(wl, MakeSolid(0, 0, 240), 0.5, TransitionType.WipeLeft);
        int leftPx = 40 * wl.Stride + 15 * 4;
        int rightPx = 40 * wl.Stride + 105 * 4;
        Assert.True(wl.Data[leftPx] > 200 && wl.Data[leftPx + 2] < 20);
        Assert.True(wl.Data[rightPx + 2] > 200 && wl.Data[rightPx] < 20);

        // WipeDown: top becomes red (B), bottom stays blue (A)
        var wd = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(wd, MakeSolid(0, 0, 240), 0.5, TransitionType.WipeDown);
        int topPx = 10 * wd.Stride + 60 * 4;
        int botPx = 70 * wd.Stride + 60 * 4;
        Assert.True(wd.Data[topPx + 2] > 200 && wd.Data[botPx] > 200);

        // SlideLeft: left half shows outgoing blue, right half shows incoming red
        var sl = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(sl, MakeSolid(0, 0, 240), 0.5, TransitionType.SlideLeft);
        Assert.True(sl.Data[leftPx] > 200 && sl.Data[rightPx + 2] > 200);

        // 2. Verify all 10 effects run cleanly and produce expected transforms
        foreach (VideoEffectKind fx in Enum.GetValues<VideoEffectKind>())
        {
            var f = MakeSolid(40, 120, 200);
            FrameCompositor.ApplySingleEffect(f, fx, Flicks.PerSecond);
            Assert.Equal(255, f.Data[mid + 3]);
        }

        // Grayscale: B == G == R
        var gs = MakeSolid(40, 120, 200);
        FrameCompositor.ApplySingleEffect(gs, VideoEffectKind.Grayscale, 0);
        Assert.Equal(gs.Data[mid], gs.Data[mid + 1]);
        Assert.Equal(gs.Data[mid + 1], gs.Data[mid + 2]);

        // MirrorHorizontal: left pixel swaps to right
        var mir = MakeSolid(0, 0, 0);
        mir.Data[0] = 250; // blue at (0,0)
        FrameCompositor.ApplySingleEffect(mir, VideoEffectKind.MirrorHorizontal, 0);
        Assert.Equal(0, mir.Data[0]);
        Assert.Equal(250, mir.Data[(mir.Width - 1) * 4]);

        // FilmGrain: deterministic across identical timestamps (preview == export)
        var fg1 = MakeSolid(120, 120, 120);
        var fg2 = MakeSolid(120, 120, 120);
        FrameCompositor.ApplySingleEffect(fg1, VideoEffectKind.FilmGrain, Flicks.FromSeconds(1.5));
        FrameCompositor.ApplySingleEffect(fg2, VideoEffectKind.FilmGrain, Flicks.FromSeconds(1.5));
        Assert.Equal(fg1.Data, fg2.Data);

        // 3. End-to-end MP4 export with WipeLeft transition + Grayscale effect matches preview
        MediaItem mBlue = MediaProber.Probe(fixture.H264Mp4, "m-blue");
        MediaItem mRed = MediaProber.Probe(fixture.Vp9Webm, "m-red");
        var proj = new Project { Width = 320, Height = 180, FrameRate = FrameRate.Fps30 };
        proj.Media.AddRange([mBlue, mRed]);
        proj.Clips.Add(new Clip
        {
            Id = "v1", MediaId = mBlue.Id, Track = TrackKind.Video,
            TimelineStart = 0, Duration = Flicks.FromSeconds(1.5),
            Effects = [VideoEffectKind.Grayscale]
        });
        proj.Clips.Add(new Clip
        {
            Id = "v2", MediaId = mRed.Id, Track = TrackKind.Video,
            TimelineStart = Flicks.FromSeconds(0.5), Duration = Flicks.FromSeconds(1.5),
            TransitionIn = TransitionType.WipeLeft
        });

        string outPath = Path.Combine(fixture.TempDir, "fx_wipe_export.mp4");
        new VideoExporter().Export(proj, new ExportOptions
        {
            OutputPath = outPath, Width = 320, Height = 180, FrameRate = FrameRate.Fps30, PreferHardwareEncoder = false
        });

        using var prevRenderer = new TimelineRenderer(proj);
        using var expDec = new ClipDecoder(outPath, 320, 180);
        var pool = new VideoFramePool(320, 180);

        // Mid-wipe at 1.0s: left side is grayscaled blue, right side is red!
        VideoFrame? pMid = prevRenderer.RenderVideoFrameAt(Flicks.FromSeconds(1.0));
        VideoFrame? eMid = expDec.SeekToSourceTime(Flicks.FromSeconds(1.0), pool);
        Assert.NotNull(pMid);
        Assert.NotNull(eMid);
        double mad = MeanAbsoluteRgbDiff(pMid!, eMid!);
        output.WriteLine($"WipeLeft + Grayscale Preview vs Export @ 1.00s -> MAD={mad:F2}/255");
        Assert.True(mad < 12.0, $"Expected close preview/export match, got MAD={mad:F2}");
        prevRenderer.FramePool.Return(pMid);
        pool.Return(eMid);
    }

    [Fact]
    public void EffectTrack_DataDrivenParameters_ControlStrengthAndExportMatchesPreview()
    {
        VideoFrame MakeGray128(int w = 120, int h = 80)
        {
            var f = new VideoFrame(w, h);
            for (int i = 0; i < f.Data.Length; i += 4)
            {
                f.Data[i] = 128; f.Data[i + 1] = 128; f.Data[i + 2] = 128; f.Data[i + 3] = 255;
            }
            return f;
        }

        // 1. Film Grain intensity variable: 0% = no noise, 20% < 90% noise!
        var g0 = MakeGray128();
        var cfg0 = EffectCatalog.CreateDefault(VideoEffectKind.FilmGrain);
        cfg0.SetParam("intensity", 0);
        FrameCompositor.ApplyEffect(g0, cfg0, 1.0, Flicks.PerSecond);
        Assert.Equal(0.0, MeanAbsoluteRgbDiff(g0, MakeGray128()));

        var gLow = MakeGray128();
        var cfgLow = EffectCatalog.CreateDefault(VideoEffectKind.FilmGrain);
        cfgLow.SetParam("intensity", 20);
        FrameCompositor.ApplyEffect(gLow, cfgLow, 1.0, Flicks.PerSecond);

        var gHigh = MakeGray128();
        var cfgHigh = EffectCatalog.CreateDefault(VideoEffectKind.FilmGrain);
        cfgHigh.SetParam("intensity", 90);
        FrameCompositor.ApplyEffect(gHigh, cfgHigh, 1.0, Flicks.PerSecond);

        double diffLow = MeanAbsoluteRgbDiff(gLow, MakeGray128());
        double diffHigh = MeanAbsoluteRgbDiff(gHigh, MakeGray128());
        output.WriteLine($"FilmGrain MAD vs gray: intensity=20 -> {diffLow:F2}, intensity=90 -> {diffHigh:F2}");
        Assert.True(diffLow > 1.0 && diffHigh > diffLow * 2.5, $"Expected intensity 90 ({diffHigh:F2}) >> intensity 20 ({diffLow:F2})");

        // 2. Film Grain size variable: size=3 produces uniform 3x3 grain blocks
        var gBlock = MakeGray128();
        var cfgBlock = EffectCatalog.CreateDefault(VideoEffectKind.FilmGrain);
        cfgBlock.SetParam("intensity", 80);
        cfgBlock.SetParam("size", 3);
        FrameCompositor.ApplyEffect(gBlock, cfgBlock, 1.0, Flicks.PerSecond);
        Assert.Equal(gBlock.Data[0], gBlock.Data[4]); // (0,0) == (1,0)
        Assert.Equal(gBlock.Data[0], gBlock.Data[gBlock.Stride]); // (0,0) == (0,1)

        // 3. Dedicated Effects track renders in preview and exports identically to MP4
        MediaItem mBlue = MediaProber.Probe(fixture.H264Mp4, "m-blue");
        var proj = new Project { Width = 320, Height = 180, FrameRate = FrameRate.Fps30 };
        proj.Media.Add(mBlue);
        proj.Clips.Add(new Clip { Id = "v1", MediaId = mBlue.Id, Track = TrackKind.Video, TimelineStart = 0, Duration = Flicks.PerSecond });

        var sepiaCfg = EffectCatalog.CreateDefault(VideoEffectKind.Sepia);
        sepiaCfg.SetParam("intensity", 70);
        proj.Clips.Add(new Clip
        {
            Id = "fx1", MediaId = "", Track = TrackKind.Effect,
            TimelineStart = 0, Duration = Flicks.PerSecond,
            Effect = sepiaCfg
        });

        string outPath = Path.Combine(fixture.TempDir, "effect_track_export.mp4");
        new VideoExporter().Export(proj, new ExportOptions
        {
            OutputPath = outPath, Width = 320, Height = 180, FrameRate = FrameRate.Fps30, PreferHardwareEncoder = false
        });

        using var prevRenderer = new TimelineRenderer(proj);
        using var expDec = new ClipDecoder(outPath, 320, 180);
        var pool = new VideoFramePool(320, 180);
        VideoFrame? prev = prevRenderer.RenderVideoFrameAt(Flicks.FromSeconds(0.5));
        VideoFrame? exp = expDec.SeekToSourceTime(Flicks.FromSeconds(0.5), pool);
        Assert.NotNull(prev);
        Assert.NotNull(exp);
        double mad = MeanAbsoluteRgbDiff(prev!, exp!);
        output.WriteLine($"Effect Track Sepia(70%) Preview vs Export -> MAD={mad:F2}/255");
        Assert.True(mad < 10.0);
        prevRenderer.FramePool.Return(prev);
        pool.Return(exp);
    }

    [Fact]
    public void CrossfadeBetweenSepiaAndFilmGrain_FadesEffectsGraduallyWithoutPopping()
    {
        // Reproduces user's exact scenario:
        // Clip 1 (0..3s) has Sepia on Effects track; Clip 2 (2..5s, 1s crossfade) has Film Grain on Effects track.
        // At t=2.03s (start of crossfade): almost zero grain noise, strong Sepia.
        // At t=2.50s (mid crossfade): smooth blend (moderate grain).
        // At t=2.97s (end of crossfade): full grain noise, almost zero Sepia.
        MediaItem mBlue = MediaProber.Probe(fixture.H264Mp4, "m-blue");
        MediaItem mRed = MediaProber.Probe(fixture.Vp9Webm, "m-red");

        var proj = new Project { Width = 320, Height = 180, FrameRate = FrameRate.Fps30 };
        proj.Media.AddRange([mBlue, mRed]);
        proj.Clips.Add(new Clip { Id = "v1", MediaId = mBlue.Id, Track = TrackKind.Video, TimelineStart = 0, Duration = Flicks.FromSeconds(3.0) });
        proj.Clips.Add(new Clip { Id = "v2", MediaId = mRed.Id, Track = TrackKind.Video, TimelineStart = Flicks.FromSeconds(2.0), Duration = Flicks.FromSeconds(3.0), TransitionIn = TransitionType.Crossfade });

        var sepia = EffectCatalog.CreateDefault(VideoEffectKind.Sepia);
        sepia.SetParam("intensity", 100);
        proj.Clips.Add(new Clip { Id = "fx-sepia", MediaId = "", Track = TrackKind.Effect, TimelineStart = 0, Duration = Flicks.FromSeconds(3.0), Effect = sepia, TargetVideoClipId = "v1" });

        var grain = EffectCatalog.CreateDefault(VideoEffectKind.FilmGrain);
        grain.SetParam("intensity", 95);
        proj.Clips.Add(new Clip { Id = "fx-grain", MediaId = "", Track = TrackKind.Effect, TimelineStart = Flicks.FromSeconds(2.0), Duration = Flicks.FromSeconds(3.0), Effect = grain, TargetVideoClipId = "v2" });

        using var renderer = new TimelineRenderer(proj);

        VideoFrame? fStart = renderer.RenderVideoFrameAt(Flicks.FromSeconds(2.03));
        VideoFrame? fMid = renderer.RenderVideoFrameAt(Flicks.FromSeconds(2.50));
        VideoFrame? fEnd = renderer.RenderVideoFrameAt(Flicks.FromSeconds(2.97));
        Assert.NotNull(fStart);
        Assert.NotNull(fMid);
        Assert.NotNull(fEnd);

        // Measure local horizontal pixel noise (mean |px[x] - px[x-1]|): flat Sepia clip has ~0 noise; FilmGrain has high noise!
        double noiseStart = MeasureHorizontalGrainNoise(fStart!);
        double noiseMid = MeasureHorizontalGrainNoise(fMid!);
        double noiseEnd = MeasureHorizontalGrainNoise(fEnd!);

        output.WriteLine($"Crossfade FilmGrain ramp -> t=2.03s noise={noiseStart:F2}, t=2.50s noise={noiseMid:F2}, t=2.97s noise={noiseEnd:F2}");
        Assert.True(noiseStart < 3.0, $"Film grain popped on immediately at start of crossfade! noise={noiseStart:F2}");
        Assert.True(noiseMid > noiseStart * 3.0 && noiseMid < noiseEnd * 0.85, $"Expected gradual grain ramp at midpoint ({noiseMid:F2} between {noiseStart:F2} and {noiseEnd:F2})");
        Assert.True(noiseEnd > 15.0, $"Expected strong film grain near end of crossfade, got {noiseEnd:F2}");

        renderer.FramePool.Return(fStart);
        renderer.FramePool.Return(fMid);
        renderer.FramePool.Return(fEnd);
    }

    [Fact]
    public void TransitionDataParameters_ChangeWipeReverseHoldBlackAndPushBehavior()
    {
        VideoFrame MakeSolid(byte b, byte g, byte r)
        {
            var f = new VideoFrame(120, 80);
            for (int i = 0; i < f.Data.Length; i += 4) { f.Data[i] = b; f.Data[i + 1] = g; f.Data[i + 2] = r; f.Data[i + 3] = 255; }
            return f;
        }

        // WipeLeft with reverse=1 wipes from LEFT to RIGHT (left becomes red B, right stays blue A)
        var wipeRevCfg = TransitionCatalog.CreateDefault(TransitionType.WipeLeft);
        wipeRevCfg.SetParam("reverse", 1);
        wipeRevCfg.SetParam("feather", 2);
        var wRev = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(wRev, MakeSolid(0, 0, 240), 0.5, wipeRevCfg);
        int leftPx = 40 * wRev.Stride + 15 * 4;
        int rightPx = 40 * wRev.Stride + 105 * 4;
        Assert.True(wRev.Data[leftPx + 2] > 200 && wRev.Data[rightPx] > 200);

        // FadeThroughBlack with holdBlack=40% stays pure black at p=0.40 (within [0.30..0.70])
        var holdCfg = TransitionCatalog.CreateDefault(TransitionType.FadeThroughBlack);
        holdCfg.SetParam("holdBlack", 40);
        holdCfg.SetParam("easing", 0);
        var fHold = MakeSolid(240, 0, 0);
        FrameCompositor.BlendTransitionInPlace(fHold, MakeSolid(0, 0, 240), 0.40, holdCfg);
        int midPx = 40 * fHold.Stride + 60 * 4;
        Assert.Equal(0, fHold.Data[midPx]);
        Assert.Equal(0, fHold.Data[midPx + 2]);
    }

    private static double MeasureHorizontalGrainNoise(VideoFrame frame)
    {
        long sum = 0;
        long count = 0;
        for (int y = 20; y < frame.Height - 20; y += 2)
        {
            int row = y * frame.Stride;
            for (int x = 20; x < frame.Width - 20; x++)
            {
                int i = row + x * 4;
                int prev = row + (x - 1) * 4;
                sum += Math.Abs(frame.Data[i] - frame.Data[prev])
                     + Math.Abs(frame.Data[i + 1] - frame.Data[prev + 1])
                     + Math.Abs(frame.Data[i + 2] - frame.Data[prev + 2]);
                count += 3;
            }
        }
        return (double)sum / Math.Max(1, count);
    }

    [Fact]
    public void AllClassicMovieMakerTransitionsAndEffects_RenderCleanlyAndMatchWmmGuids()
    {
        // Build two distinct 96x64 gradient/checker test frames
        VideoFrame MakePattern(bool second)
        {
            var f = new VideoFrame(96, 64);
            for (int y = 0; y < f.Height; y++)
            {
                for (int x = 0; x < f.Width; x++)
                {
                    int idx = y * f.Stride + x * 4;
                    bool sq = ((x / 8 + y / 8) & 1) == 0;
                    if (!second)
                    {
                        f.Data[idx] = (byte)(sq ? 210 : 90);
                        f.Data[idx + 1] = (byte)(50 + y * 2);
                        f.Data[idx + 2] = 35;
                    }
                    else
                    {
                        f.Data[idx] = 30;
                        f.Data[idx + 1] = (byte)(sq ? 170 : 60);
                        f.Data[idx + 2] = (byte)(140 + x);
                    }
                    f.Data[idx + 3] = 255;
                }
            }
            return f;
        }

        // 1. Every single classic WMM transition preset must render cleanly and modify pixels at p=0.50
        Assert.True(TransitionCatalog.Presets.Count >= 63);
        foreach (TransitionPreset preset in TransitionCatalog.Presets)
        {
            VideoFrame a = MakePattern(false);
            VideoFrame origA = MakePattern(false);
            VideoFrame b = MakePattern(true);
            double p = preset.Config.Kind == TransitionType.FadeThroughBlack ? 0.35 : 0.50;
            FrameCompositor.BlendTransitionInPlace(a, b, p, preset.Config);
            double diffFromA = MeanAbsoluteRgbDiff(a, origA);
            Assert.True(diffFromA > 1.0, $"Transition preset '{preset.DisplayName}' left frame unchanged at p={p}.");
        }

        // 2. Every single classic WMM effect preset must render cleanly and modify pixels
        Assert.True(EffectCatalog.Presets.Count >= 47);
        foreach (EffectPreset preset in EffectCatalog.Presets)
        {
            VideoFrame f = MakePattern(true);
            VideoFrame orig = MakePattern(true);
            double progress = preset.Config.Kind == VideoEffectKind.Rotate && preset.Config.GetParam("spinTurns") > 0
                ? 0.25 : 0.50;
            FrameCompositor.ApplyEffect(f, preset.Config, 1.0, Flicks.PerSecond, progress);
            double diff = MeanAbsoluteRgbDiff(f, orig);
            Assert.True(diff > 0.5, $"Effect preset '{preset.DisplayName}' left frame unchanged.");
        }

        // 3. Verify direct WMM 6.0 GUID lookups from PipeTran.dll catalog
        Assert.Equal(TransitionType.Heart, TransitionCatalog.TryCreateFromWmmGuid("Heart")?.Kind);
        Assert.Equal(TransitionType.Shatter, TransitionCatalog.TryCreateFromWmmGuid("Shatter, Up Left")?.Kind);
        Assert.Equal(TransitionType.PageCurl, TransitionCatalog.TryCreateFromWmmGuid("Page Curl, Up Right")?.Kind);
        Assert.Equal(TransitionType.Whirlwind, TransitionCatalog.TryCreateFromWmmGuid("Whirlwind from top")?.Kind);
        Assert.Equal(VideoEffectKind.FilmAge, EffectCatalog.TryCreateFromWmmGuid("Film Age, Oldest")?.Kind);
        Assert.Equal(VideoEffectKind.Watercolor, EffectCatalog.TryCreateFromWmmGuid("Watercolor")?.Kind);
        Assert.Equal(VideoEffectKind.Ripple, EffectCatalog.TryCreateFromWmmGuid("3D Ripple")?.Kind);
        Assert.Equal(VideoEffectKind.PanZoom, EffectCatalog.TryCreateFromWmmGuid("Zoom In, to Upper Right")?.Kind);
    }

    private static double MeanAbsoluteRgbDiff(VideoFrame a, VideoFrame b)
    {
        long sum = 0;
        long samples = 0;
        int len = Math.Min(a.Data.Length, b.Data.Length);
        for (int i = 0; i < len; i += 4)
        {
            sum += Math.Abs(a.Data[i] - b.Data[i]);
            sum += Math.Abs(a.Data[i + 1] - b.Data[i + 1]);
            sum += Math.Abs(a.Data[i + 2] - b.Data[i + 2]);
            samples += 3;
        }
        return (double)sum / Math.Max(1, samples);
    }

    private static JsonDocument RunFfprobeJson(string filePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffprobe",
            Arguments = $"-v error -show_format -show_streams -of json \"{filePath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffprobe.");
        string json = proc.StandardOutput.ReadToEnd();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed: {err}");
        return JsonDocument.Parse(json);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}

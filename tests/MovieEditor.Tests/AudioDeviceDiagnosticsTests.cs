using System.Runtime.Versioning;
using MovieEditor.Core;
using MovieEditor.Media;
using MovieEditor.Rendering;
using NAudio.Wave;
using Xunit;
using Xunit.Abstractions;

namespace MovieEditor.Tests;

[Collection("MediaTests")]
public class AudioDeviceDiagnosticsTests(TestMediaFixture fixture, ITestOutputHelper output)
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void StaThread_RealWasapiPlayback_AdvancesClockAndFramesSmoothly()
    {
        Exception? staEx = null;
        bool usingHw = false;
        bool playingAt600 = false;
        double clockAt600Ms = 0;
        int frames = 0;
        double lastPtsMs = 0;
        double maxSyncMs = 0;
        string deviceInfo = "";
        var frameLogCapture = new List<string>();

        // Reproduces WPF's STA UI thread calling PlaybackEngine.Play() with real WASAPI hardware audio
        var staThread = new Thread(() =>
        {
            try
            {
                MediaItem m1 = MediaProber.Probe(fixture.H264Mp4, "m1");
                MediaItem m2 = MediaProber.Probe(fixture.Vp9Webm, "m2");
                var proj = new Project { Width = m1.Width, Height = m1.Height, FrameRate = m1.FrameRate };
                proj.Media.Add(m1);
                proj.Media.Add(m2);
                long d1 = proj.FrameRate.SnapToFrame(m1.DurationFlicks);
                long d2 = proj.FrameRate.SnapToFrame(m2.DurationFlicks);
                // Muted so automated tests stay silent while exercising the full WASAPI output pipeline
                proj.Clips.Add(new Clip { Id = "c1", MediaId = "m1", TimelineStart = 0, Duration = d1, Muted = true });
                proj.Clips.Add(new Clip { Id = "c2", MediaId = "m2", TimelineStart = d1, Duration = d2, Muted = true });

                using var renderer = new TimelineRenderer(proj, previewMaxHeight: 720);
                using var engine = new PlaybackEngine(renderer, useHardwareAudio: true);

                long lastPts = -1;
                engine.FramePresented += e =>
                {
                    int n = Interlocked.Increment(ref frames);
                    Interlocked.Exchange(ref lastPts, e.TimelineTimeFlicks);
                    lock (frameLogCapture)
                    {
                        frameLogCapture.Add($"#{n}: framePts={Flicks.ToMilliseconds(e.Frame.TimelinePtsFlicks):F1}ms, clock={Flicks.ToMilliseconds(e.TimelineTimeFlicks):F1}ms, sync={e.AvSyncErrorMs:+0.0;-0.0}ms, drops={e.DroppedFramesDelta}");
                    }
                };

                engine.SeekSync(0);
                engine.Play();
                Thread.Sleep(650);
                clockAt600Ms = Flicks.ToMilliseconds(engine.CurrentTimeFlicks);
                playingAt600 = engine.IsPlaying;
                usingHw = engine.UsingHardwareAudio;
                maxSyncMs = engine.MaxAbsAvSyncErrorMs;
                lastPtsMs = Flicks.ToMilliseconds(lastPts);
                engine.Pause();
                deviceInfo = engine.AudioDeviceInfo;
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (staEx is not null) throw staEx;

        output.WriteLine(
            $"Device={deviceInfo}, UsingHwAudio={usingHw}, IsPlaying@650ms={playingAt600}, " +
            $"Clock@650ms={clockAt600Ms:F1} ms, Frames={frames}, LastPts={lastPtsMs:F1} ms, MaxSync={maxSyncMs:F1} ms");
        foreach (var line in frameLogCapture) output.WriteLine("  " + line);

        Assert.True(playingAt600, "Playback should still be active at 650 ms.");
        Assert.True(clockAt600Ms >= 450.0, $"Audio clock stalled! Expected >= 450 ms, got {clockAt600Ms:F1} ms.");
        Assert.True(frames >= 12, $"Video frames stalled! Expected >= 12 frames in 650 ms, got {frames}.");
        Assert.True(maxSyncMs < 40.0, $"Max A/V sync error was {maxSyncMs:F1} ms (target < 40 ms).");
    }
}

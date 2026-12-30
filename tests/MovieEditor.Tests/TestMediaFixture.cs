using System.Diagnostics;
using Xunit;

namespace MovieEditor.Tests;

/// <summary>
/// Generates small synthetic test media clips via ffmpeg.exe once per test run
/// covering H.264, HEVC, AV1, VP9, WMV, AVI, VFR, HDR10 PQ, rotated phone video,
/// silent video, still image PNG, and standalone music WAV.
/// </summary>
public sealed class TestMediaFixture : IDisposable
{
    public string TempDir { get; }
    public string H264Mp4 { get; }
    public string Vp9Webm { get; }
    public string HevcMp4 { get; }
    public string Av1Mkv { get; }
    public string WmvFile { get; }
    public string AviFile { get; }
    public string SilentMp4 { get; }
    public string RotatedMp4 { get; }
    public string VfrMp4 { get; }
    public string HdrMp4 { get; }
    public string StillPng { get; }
    public string MusicWav { get; }
    public string H2641080pMp4 { get; }

    public TestMediaFixture()
    {
        TempDir = Path.Combine(Path.GetTempPath(), $"movie-editor-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(TempDir);

        H264Mp4 = Path.Combine(TempDir, "clip_h264.mp4");
        Vp9Webm = Path.Combine(TempDir, "clip_vp9.webm");
        HevcMp4 = Path.Combine(TempDir, "clip_hevc.mp4");
        Av1Mkv = Path.Combine(TempDir, "clip_av1.mkv");
        WmvFile = Path.Combine(TempDir, "clip_wmv.wmv");
        AviFile = Path.Combine(TempDir, "clip_avi.avi");
        SilentMp4 = Path.Combine(TempDir, "clip_silent.mp4");
        RotatedMp4 = Path.Combine(TempDir, "clip_rotated90.mp4");
        VfrMp4 = Path.Combine(TempDir, "clip_vfr.mp4");
        HdrMp4 = Path.Combine(TempDir, "clip_hdr_pq.mp4");
        StillPng = Path.Combine(TempDir, "still_green.png");
        MusicWav = Path.Combine(TempDir, "music_880hz.wav");
        H2641080pMp4 = Path.Combine(TempDir, "clip_1080p_15s.mp4");

        Parallel.Invoke(
            () => RunFfmpeg(
                $"-y -f lavfi -i \"color=c=blue:size=1280x720:rate=30:duration=3\" " +
                $"-f lavfi -i \"sine=frequency=440:sample_rate=48000:duration=3\" " +
                $"-pix_fmt yuv420p -c:v libx264 -preset ultrafast -g 30 -c:a aac -b:a 128k \"{H264Mp4}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"color=c=red:size=1280x720:rate=30:duration=3\" " +
                $"-f lavfi -i \"sine=frequency=660:sample_rate=48000:duration=3\" " +
                $"-pix_fmt yuv420p -c:v libvpx-vp9 -deadline realtime -cpu-used 8 -b:v 1000k -g 30 -c:a libopus -b:a 96k \"{Vp9Webm}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=640x360:rate=30:duration=2\" " +
                $"-f lavfi -i \"sine=frequency=500:sample_rate=48000:duration=2\" " +
                $"-pix_fmt yuv420p -c:v libx265 -preset ultrafast -c:a aac \"{HevcMp4}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=320x180:rate=24:duration=1.5\" " +
                $"-f lavfi -i \"sine=frequency=550:sample_rate=48000:duration=1.5\" " +
                $"-pix_fmt yuv420p -c:v libsvtav1 -preset 12 -c:a libopus \"{Av1Mkv}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=640x360:rate=30:duration=2\" " +
                $"-f lavfi -i \"sine=frequency=520:sample_rate=48000:duration=2\" " +
                $"-c:v wmv2 -b:v 1000k -c:a wmav2 -b:a 128k \"{WmvFile}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=640x360:rate=30:duration=2\" " +
                $"-f lavfi -i \"sine=frequency=330:sample_rate=44100:duration=2\" " +
                $"-c:v mpeg4 -q:v 5 -c:a libmp3lame -b:a 128k \"{AviFile}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=640x360:rate=30:duration=2\" " +
                $"-pix_fmt yuv420p -c:v libx264 -preset ultrafast -an \"{SilentMp4}\""),
            () =>
            {
                string rawRot = Path.Combine(TempDir, "clip_rotated_raw.mp4");
                RunFfmpeg(
                    $"-y -f lavfi -i \"color=c=green:size=640x360:rate=30:duration=2\" " +
                    $"-pix_fmt yuv420p -c:v libx264 -preset ultrafast \"{rawRot}\"");
                RunFfmpeg(
                    $"-y -display_rotation 90 -i \"{rawRot}\" -c copy \"{RotatedMp4}\"");
            },
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=640x360:rate=30:duration=2\" " +
                $"-vf \"setpts='PTS*(1+0.15*sin(N/5))'\" -fps_mode vfr -pix_fmt yuv420p -c:v libx264 -preset ultrafast \"{VfrMp4}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"color=c=0x808080:size=640x360:rate=30:duration=1\" " +
                $"-pix_fmt yuv420p10le -c:v libx265 -preset ultrafast -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc " +
                $"-x265-params \"colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc\" \"{HdrMp4}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"color=c=green:size=640x360:rate=1:duration=1\" -frames:v 1 \"{StillPng}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"sine=frequency=880:sample_rate=48000:duration=4\" -ac 2 \"{MusicWav}\""),
            () => RunFfmpeg(
                $"-y -f lavfi -i \"testsrc2=size=1920x1080:rate=30:duration=15\" " +
                $"-f lavfi -i \"sine=frequency=440:sample_rate=48000:duration=15\" " +
                $"-pix_fmt yuv420p -c:v libx264 -preset fast -g 60 -c:a aac -b:a 128k \"{H2641080pMp4}\"")
        );
    }

    private static void RunFfmpeg(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch ffmpeg.exe");
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg failed (code {proc.ExitCode}) for args [{args}]: {stderr}");
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(TempDir))
                Directory.Delete(TempDir, recursive: true);
        }
        catch { }
    }
}

[CollectionDefinition("MediaTests")]
public class MediaTestCollection : ICollectionFixture<TestMediaFixture> { }

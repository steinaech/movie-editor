using System.Diagnostics;
using System.IO;

namespace MovieEditor.App;

/// <summary>
/// Generates two small test clips of different formats (H.264/AAC MP4 and VP9/Opus WebM)
/// using ffmpeg.exe so Milestone 1 preview playback can be tried immediately without bundling media files.
/// </summary>
public static class DemoMediaGenerator
{
    public static async Task<(string Clip1Path, string Clip2Path)> EnsureDemoClipsAsync(CancellationToken ct = default)
    {
        string demoDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "movie-editor",
            "demo");
        Directory.CreateDirectory(demoDir);

        string clip1 = Path.Combine(demoDir, "demo_clip1_h264.mp4");
        string clip2 = Path.Combine(demoDir, "demo_clip2_vp9.webm");

        if (!File.Exists(clip1) || new FileInfo(clip1).Length == 0)
        {
            await RunFfmpegAsync(
                $"-y -f lavfi -i \"testsrc2=size=1280x720:rate=30:duration=4\" " +
                $"-f lavfi -i \"sine=frequency=440:sample_rate=48000:duration=4\" " +
                $"-pix_fmt yuv420p -c:v libx264 -preset fast -g 30 -c:a aac -b:a 128k \"{clip1}\"",
                ct);
        }

        if (!File.Exists(clip2) || new FileInfo(clip2).Length == 0)
        {
            await RunFfmpegAsync(
                $"-y -f lavfi -i \"smptehdbars=size=1280x720:rate=30:duration=4\" " +
                $"-f lavfi -i \"sine=frequency=660:sample_rate=48000:duration=4\" " +
                $"-pix_fmt yuv420p -c:v libvpx-vp9 -deadline realtime -cpu-used 6 -b:v 1500k -g 30 -c:a libopus -b:a 128k \"{clip2}\"",
                ct);
        }

        return (clip1, clip2);
    }

    private static async Task RunFfmpegAsync(string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg.exe to generate demo clips.");

        string stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg failed (exit {proc.ExitCode}): {stderr}");
        }
    }
}

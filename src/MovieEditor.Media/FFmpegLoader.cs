using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace MovieEditor.Media;

/// <summary>
/// Discovers and initializes the native FFmpeg shared libraries (DLLs) for FFmpeg.AutoGen.
/// </summary>
public static class FFmpegLoader
{
    private static readonly object SyncLock = new();
    private static bool _initialized;

    public static string? LoadedRootPath { get; private set; }
    public static string? LoadedVersionSummary { get; private set; }

    public static void EnsureInitialized()
    {
        if (_initialized) return;

        lock (SyncLock)
        {
            if (_initialized) return;

            string? root = FindFFmpegBinDirectory();
            if (root is null)
            {
                throw new DllNotFoundException(
                    "Could not find FFmpeg shared libraries (avcodec-*.dll). " +
                    "Install Gyan.FFmpeg.Shared or set the FFMPEG_ROOT environment variable to its bin directory.");
            }

            ffmpeg.RootPath = root;

            // Verify native libraries actually load and match FFmpeg.AutoGen's expected major versions.
            uint utilVer = ffmpeg.avutil_version();
            uint codecVer = ffmpeg.avcodec_version();
            uint formatVer = ffmpeg.avformat_version();
            uint swscaleVer = ffmpeg.swscale_version();
            uint swresampleVer = ffmpeg.swresample_version();

            LoadedRootPath = root;
            LoadedVersionSummary =
                $"avutil {FormatVer(utilVer)}, avcodec {FormatVer(codecVer)}, " +
                $"avformat {FormatVer(formatVer)}, swscale {FormatVer(swscaleVer)}, " +
                $"swresample {FormatVer(swresampleVer)}";

            // Silence noisy FFmpeg info logs; keep errors/warnings reachable if needed.
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);

            _initialized = true;
        }
    }

    private static string FormatVer(uint v) => $"{v >> 16}.{(v >> 8) & 0xFF}.{v & 0xFF}";

    private static string? FindFFmpegBinDirectory()
    {
        var candidates = new List<string>();

        string? envRoot = Environment.GetEnvironmentVariable("FFMPEG_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
        {
            candidates.Add(envRoot);
            candidates.Add(Path.Combine(envRoot, "bin"));
        }

        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "ffmpeg"));
        candidates.Add(baseDir);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string sharedRoot = Path.Combine(localAppData, "Programs", "ffmpeg-shared");
            if (Directory.Exists(sharedRoot))
            {
                candidates.Add(sharedRoot);
                candidates.Add(Path.Combine(sharedRoot, "bin"));
                foreach (var dir in Directory.GetDirectories(sharedRoot))
                {
                    candidates.Add(Path.Combine(dir, "bin"));
                    candidates.Add(dir);
                }
            }

            string wingetPkgs = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                foreach (var pkgDir in Directory.GetDirectories(wingetPkgs, "Gyan.FFmpeg.Shared*"))
                {
                    foreach (var sub in Directory.GetDirectories(pkgDir))
                    {
                        candidates.Add(Path.Combine(sub, "bin"));
                    }
                    candidates.Add(Path.Combine(pkgDir, "bin"));
                }
            }
        }

        // Also check PATH entries
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                candidates.Add(entry.Trim());
            }
        }

        // FFmpeg.AutoGen stores expected library version in ffmpeg.LibraryVersionMap
        int expectedAvCodec = ffmpeg.LibraryVersionMap.TryGetValue("avcodec", out int v) ? v : 63;
        string expectedDll = $"avcodec-{expectedAvCodec}.dll";

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, expectedDll)))
            {
                return dir;
            }
        }

        return null;
    }

    public static unsafe string GetErrorMessage(int errorCode)
    {
        const int bufferSize = 1024;
        byte* buffer = stackalloc byte[bufferSize];
        ffmpeg.av_strerror(errorCode, buffer, bufferSize);
        return Marshal.PtrToStringUTF8((IntPtr)buffer) ?? $"FFmpeg error {errorCode}";
    }

    public static void ThrowIfError(int errorCode, string operation)
    {
        if (errorCode < 0)
        {
            throw new InvalidOperationException($"{operation} failed: {GetErrorMessage(errorCode)} (code {errorCode})");
        }
    }
}

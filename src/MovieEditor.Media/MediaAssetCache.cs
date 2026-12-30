using System.Security.Cryptography;
using System.Text;
using FFmpeg.AutoGen;
using MovieEditor.Core;

namespace MovieEditor.Media;

/// <summary>
/// Disk-backed cache for media thumbnails, filmstrip frames, and audio peak waveforms.
/// All decoding happens off the UI thread and results are persisted to %LOCALAPPDATA%\movie-editor\cache.
/// </summary>
public sealed class MediaAssetCache
{
    public const int WaveformBucketsPerSecond = 50;

    private readonly string _thumbDir;
    private readonly string _waveformDir;

    public MediaAssetCache(string? cacheRoot = null)
    {
        string root = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "movie-editor",
            "cache");
        _thumbDir = Path.Combine(root, "thumbs");
        _waveformDir = Path.Combine(root, "waveforms");
        Directory.CreateDirectory(_thumbDir);
        Directory.CreateDirectory(_waveformDir);
    }

    /// <summary>
    /// Computes a stable cache key incorporating file path, size, and last-write timestamp.
    /// </summary>
    public static string ComputeFileKey(string filePath)
    {
        var fi = new FileInfo(filePath);
        string raw = $"{Path.GetFullPath(filePath).ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..24];
    }

    /// <summary>
    /// Decodes or loads from disk a BGRA32 thumbnail at the requested source time.
    /// </summary>
    public ThumbnailBitmap? GetOrCreateThumbnail(string filePath, long sourceTimeFlicks, int width = 160, int height = 90)
    {
        if (!File.Exists(filePath)) return null;

        long bucketMs = Math.Max(0, (long)Math.Round(Flicks.ToMilliseconds(sourceTimeFlicks) / 100.0) * 100);
        string key = $"{ComputeFileKey(filePath)}_{width}x{height}_{bucketMs}";
        string cacheFile = Path.Combine(_thumbDir, key + ".bgra");

        int expectedBytes = width * height * 4;
        if (File.Exists(cacheFile))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(cacheFile);
                if (bytes.Length == expectedBytes)
                    return new ThumbnailBitmap(width, height, bytes);
            }
            catch { }
        }

        try
        {
            using var decoder = new ClipDecoder(filePath, width, height, fillAndCrop: false);
            if (!decoder.HasVideo) return null;

            var pool = new VideoFramePool(width, height, maxRetained: 2);
            VideoFrame? frame = decoder.SeekToSourceTime(sourceTimeFlicks, pool, SeekMode.FastPreview);
            if (frame is null) return null;

            byte[] data = new byte[expectedBytes];
            Buffer.BlockCopy(frame.Data, 0, data, 0, expectedBytes);
            pool.Return(frame);

            try
            {
                string tmp = cacheFile + ".tmp";
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, cacheFile, overwrite: true);
            }
            catch { }

            return new ThumbnailBitmap(width, height, data);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Generates or loads from disk a sequence of evenly spaced filmstrip thumbnails across a media file
    /// (used for timeline clip strips and live sliding during slip edits).
    /// </summary>
    public IReadOnlyList<FilmstripSample> GetOrCreateFilmstrip(string filePath, long durationFlicks, bool isStillImage, int thumbWidth = 96, int thumbHeight = 54)
    {
        if (!File.Exists(filePath)) return [];

        if (isStillImage || durationFlicks <= 0)
        {
            var single = GetOrCreateThumbnail(filePath, 0, thumbWidth, thumbHeight);
            return single is null ? [] : [new FilmstripSample(0, single)];
        }

        double sec = Flicks.ToSeconds(durationFlicks);
        // Sample every ~2s (capped between 2 and 24 thumbs per file for instant memory & disk speed)
        int count = Math.Clamp((int)Math.Ceiling(sec / 2.0), 2, 24);
        long step = durationFlicks / count;
        var list = new List<FilmstripSample>(count);

        for (int i = 0; i < count; i++)
        {
            long ts = i * step + step / 4;
            if (ts >= durationFlicks) ts = Math.Max(0, durationFlicks - 1);
            ThumbnailBitmap? bmp = GetOrCreateThumbnail(filePath, ts, thumbWidth, thumbHeight);
            if (bmp is not null)
                list.Add(new FilmstripSample(ts, bmp));
        }

        return list;
    }

    /// <summary>
    /// Extracts or loads from disk normalized audio peak amplitudes [0..1] at WaveformBucketsPerSecond resolution.
    /// </summary>
    public WaveformData? GetOrCreateWaveform(string filePath)
    {
        if (!File.Exists(filePath)) return null;

        string key = $"{ComputeFileKey(filePath)}_{WaveformBucketsPerSecond}hz";
        string cacheFile = Path.Combine(_waveformDir, key + ".wf");

        if (File.Exists(cacheFile))
        {
            try
            {
                using var br = new BinaryReader(File.OpenRead(cacheFile));
                int rate = br.ReadInt32();
                int len = br.ReadInt32();
                if (rate == WaveformBucketsPerSecond && len >= 0 && len < 5_000_000)
                {
                    float[] peaks = new float[len];
                    for (int i = 0; i < len; i++) peaks[i] = br.ReadSingle();
                    return new WaveformData(rate, peaks);
                }
            }
            catch { }
        }

        try
        {
            using var decoder = new ClipDecoder(filePath, 64, 36, outSampleRate: 24_000, outChannels: 1);
            if (!decoder.HasAudio) return new WaveformData(WaveformBucketsPerSecond, []);

            const int sampleRate = 24_000;
            int samplesPerBucket = sampleRate / WaveformBucketsPerSecond; // 480 samples per 20 ms bucket
            float[] buf = new float[samplesPerBucket * 8];
            var peaks = new List<float>(256);

            float currentMax = 0f;
            int inBucket = 0;

            while (true)
            {
                int read = decoder.ReadAudioFrames(buf, 0, buf.Length, out _);
                if (read <= 0) break;

                for (int i = 0; i < read; i++)
                {
                    float a = MathF.Abs(buf[i]);
                    if (a > currentMax) currentMax = a;
                    inBucket++;
                    if (inBucket >= samplesPerBucket)
                    {
                        peaks.Add(Math.Clamp(currentMax, 0f, 1f));
                        currentMax = 0f;
                        inBucket = 0;
                    }
                }
            }

            if (inBucket > 0)
                peaks.Add(Math.Clamp(currentMax, 0f, 1f));

            float[] arr = peaks.ToArray();

            try
            {
                string tmp = cacheFile + ".tmp";
                using (var bw = new BinaryWriter(File.Create(tmp)))
                {
                    bw.Write(WaveformBucketsPerSecond);
                    bw.Write(arr.Length);
                    for (int i = 0; i < arr.Length; i++) bw.Write(arr[i]);
                }
                File.Move(tmp, cacheFile, overwrite: true);
            }
            catch { }

            return new WaveformData(WaveformBucketsPerSecond, arr);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record ThumbnailBitmap(int Width, int Height, byte[] BgraPixels);
public sealed record FilmstripSample(long SourceTimeFlicks, ThumbnailBitmap Bitmap);

public sealed class WaveformData(int bucketsPerSecond, float[] peaks)
{
    public int BucketsPerSecond { get; } = bucketsPerSecond;
    public float[] Peaks { get; } = peaks;

    public float SamplePeakAt(long sourceTimeFlicks)
    {
        if (Peaks.Length == 0 || sourceTimeFlicks < 0) return 0f;
        int idx = (int)(Flicks.ToSeconds(sourceTimeFlicks) * BucketsPerSecond);
        if ((uint)idx >= (uint)Peaks.Length) return 0f;
        return Peaks[idx];
    }
}

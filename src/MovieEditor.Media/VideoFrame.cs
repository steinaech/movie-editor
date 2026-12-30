using System.Collections.Concurrent;

namespace MovieEditor.Media;

/// <summary>
/// Managed BGRA32 video frame buffer ready for compositing, WPF presentation, or export.
/// </summary>
public sealed class VideoFrame
{
    public byte[] Data { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public long PtsFlicks { get; set; }
    public long DurationFlicks { get; set; }

    /// <summary>
    /// Timeline timestamp in flicks when produced by TimelineRenderer.
    /// </summary>
    public long TimelinePtsFlicks { get; set; }

    public VideoFrame(int width, int height)
    {
        Width = width;
        Height = height;
        Stride = width * 4;
        Data = new byte[Stride * height];
    }

    public void ClearBlack()
    {
        Array.Clear(Data, 0, Data.Length);
        // Set alpha byte to 255 for opaque black BGRA (0,0,0,255)
        for (int i = 3; i < Data.Length; i += 4)
        {
            Data[i] = 255;
        }
    }
}

/// <summary>
/// Simple bounded pool of VideoFrame buffers to eliminate per-frame LOH allocations during playback.
/// </summary>
public sealed class VideoFramePool
{
    private readonly ConcurrentBag<VideoFrame> _pool = new();
    private readonly int _width;
    private readonly int _height;
    private readonly int _maxRetained;
    private int _count;

    public VideoFramePool(int width, int height, int maxRetained = 12)
    {
        _width = width;
        _height = height;
        _maxRetained = maxRetained;
    }

    public VideoFrame Rent()
    {
        if (_pool.TryTake(out var frame))
        {
            Interlocked.Decrement(ref _count);
            return frame;
        }
        return new VideoFrame(_width, _height);
    }

    public void Return(VideoFrame? frame)
    {
        if (frame is null) return;
        if (frame.Width != _width || frame.Height != _height) return;

        if (Interlocked.Increment(ref _count) <= _maxRetained)
        {
            _pool.Add(frame);
        }
        else
        {
            Interlocked.Decrement(ref _count);
        }
    }
}

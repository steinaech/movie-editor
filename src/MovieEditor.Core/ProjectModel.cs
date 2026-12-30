namespace MovieEditor.Core;

public enum TrackKind
{
    Video,
    Effect,
    Audio,
    Music,
    Title
}

public enum TransitionType
{
    Crossfade,
    FadeThroughBlack,
    WipeLeft,
    WipeDown,
    SlideLeft,
    // Classic Windows Movie Maker 6.0 transitions
    Dissolve,
    PixelateTransition,
    Bars,
    Checkerboard,
    SplitHorizontal,
    SplitVertical,
    DiagonalWipe,
    DiagonalBoxOut,
    DiagonalCrossOut,
    BowTie,
    FilledV,
    ZigZag,
    Inset,
    Rectangle,
    Diamond,
    Circle,
    Eye,
    Star,
    Heart,
    Keyhole,
    Wheel,
    Sweep,
    Fan,
    ShrinkIn,
    Spin,
    Flip,
    Roll,
    PageCurl,
    Shatter,
    Whirlwind
}

public enum VideoEffectKind
{
    Grayscale,
    Sepia,
    BrightnessUp,
    BrightnessDown,
    ContrastUp,
    SaturationUp,
    Blur,
    FilmGrain,
    Vignette,
    MirrorHorizontal,
    // Classic Windows Movie Maker 6.0 effects
    FilmAge,
    Pixelate,
    Posterize,
    Threshold,
    EdgeDetect,
    Watercolor,
    Sharpen,
    HueCycle,
    Ripple,
    Dream,
    FadeColor,
    Rotate,
    PanZoom,
    PopArt
}

public enum TitleVerticalAlignment
{
    Top,
    Center,
    Bottom
}

public sealed class TitleStyle
{
    public string Text { get; set; } = "Title";
    public string FontFamily { get; set; } = "Segoe UI";
    public double FontSize { get; set; } = 48;
    public string ColorHex { get; set; } = "#FFFFFF";
    public string? BackgroundColorHex { get; set; }
    public TitleVerticalAlignment VerticalPosition { get; set; } = TitleVerticalAlignment.Bottom;
    public bool Bold { get; set; } = true;
    public bool ShowBackdrop { get; set; } = true;

    public TitleStyle Clone() => new()
    {
        Text = Text,
        FontFamily = FontFamily,
        FontSize = FontSize,
        ColorHex = ColorHex,
        BackgroundColorHex = BackgroundColorHex,
        VerticalPosition = VerticalPosition,
        Bold = Bold,
        ShowBackdrop = ShowBackdrop
    };
}

public sealed class MediaItem
{
    public required string Id { get; init; }
    public required string FilePath { get; set; }
    public string? RelativePath { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    public long DurationFlicks { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int RotationDegrees { get; set; }
    public FrameRate FrameRate { get; set; } = FrameRate.Fps30;

    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }
    public int AudioSampleRate { get; set; }
    public int AudioChannels { get; set; }

    public string VideoCodec { get; set; } = string.Empty;
    public string AudioCodec { get; set; } = string.Empty;
    public bool IsHdr { get; set; }
    public bool IsStillImage { get; set; }
    public bool IsMissing { get; set; }

    public MediaItem Clone() => new()
    {
        Id = Id,
        FilePath = FilePath,
        RelativePath = RelativePath,
        DisplayName = DisplayName,
        DurationFlicks = DurationFlicks,
        Width = Width,
        Height = Height,
        RotationDegrees = RotationDegrees,
        FrameRate = FrameRate,
        HasVideo = HasVideo,
        HasAudio = HasAudio,
        AudioSampleRate = AudioSampleRate,
        AudioChannels = AudioChannels,
        VideoCodec = VideoCodec,
        AudioCodec = AudioCodec,
        IsHdr = IsHdr,
        IsStillImage = IsStillImage,
        IsMissing = IsMissing
    };
}

public sealed class Clip
{
    public required string Id { get; init; }
    public required string MediaId { get; set; }
    public TrackKind Track { get; init; } = TrackKind.Video;

    public long TimelineStart { get; set; }
    public long Duration { get; set; }
    public long SourceStart { get; set; }

    public string? LinkedClipId { get; set; }
    public double Volume { get; set; } = 1.0;
    public bool Muted { get; set; }
    public long FadeInDuration { get; set; }
    public long FadeOutDuration { get; set; }
    public bool FillAndCrop { get; set; }
    public TransitionType TransitionIn { get; set; } = TransitionType.Crossfade;
    public TransitionConfig? TransitionInConfig { get; set; }
    public List<VideoEffectKind> Effects { get; set; } = [];
    public EffectConfig? Effect { get; set; }
    public string? TargetVideoClipId { get; set; }
    public TitleStyle? Title { get; set; }

    public TransitionConfig GetEffectiveTransitionIn()
    {
        if (TransitionInConfig is not null && TransitionInConfig.Kind == TransitionIn)
            return TransitionInConfig;
        return TransitionCatalog.CreateDefault(TransitionIn);
    }

    public long TimelineEnd => TimelineStart + Duration;
    public long SourceEnd => SourceStart + Duration;

    public bool ContainsTimelineTime(long timeFlicks) =>
        timeFlicks >= TimelineStart && timeFlicks < TimelineEnd;

    public long TimelineToSourceTime(long timelineFlicks) =>
        SourceStart + (timelineFlicks - TimelineStart);

    public Clip Clone() => new()
    {
        Id = Id,
        MediaId = MediaId,
        Track = Track,
        TimelineStart = TimelineStart,
        Duration = Duration,
        SourceStart = SourceStart,
        LinkedClipId = LinkedClipId,
        Volume = Volume,
        Muted = Muted,
        FadeInDuration = FadeInDuration,
        FadeOutDuration = FadeOutDuration,
        FillAndCrop = FillAndCrop,
        TransitionIn = TransitionIn,
        TransitionInConfig = TransitionInConfig?.Clone(),
        Effects = [.. Effects],
        Effect = Effect?.Clone(),
        TargetVideoClipId = TargetVideoClipId,
        Title = Title?.Clone()
    };
}

public readonly record struct CrossfadeRegion(
    Clip OutgoingClip,
    Clip IncomingClip,
    long TimelineStart,
    long Duration,
    TransitionType Kind = TransitionType.Crossfade,
    TransitionConfig? Config = null)
{
    public long TimelineEnd => TimelineStart + Duration;

    public TransitionConfig EffectiveConfig =>
        Config is not null && Config.Kind == Kind ? Config : TransitionCatalog.CreateDefault(Kind);

    public double GetProgress(long timeFlicks)
    {
        if (Duration <= 0) return 1.0;
        return Math.Clamp((double)(timeFlicks - TimelineStart) / Duration, 0.0, 1.0);
    }
}

public readonly record struct TimelineGap(long StartFlicks, long EndFlicks)
{
    public long DurationFlicks => EndFlicks - StartFlicks;
}

public sealed class Project
{
    public const int CurrentSchemaVersion = 1;
    public static readonly long DefaultStillImageDuration = Flicks.FromSeconds(5.0);
    public static readonly long DefaultTitleDuration = Flicks.FromSeconds(4.0);
    public static readonly long DefaultEffectDuration = Flicks.FromSeconds(4.0);

    public int Version { get; set; } = CurrentSchemaVersion;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public FrameRate FrameRate { get; set; } = FrameRate.Fps30;
    public int AudioSampleRate { get; set; } = 48_000;
    public int AudioChannels { get; set; } = 2;

    public List<MediaItem> Media { get; } = [];
    public List<Clip> Clips { get; } = [];

    public MediaItem? FindMedia(string mediaId) =>
        Media.FirstOrDefault(m => m.Id == mediaId);

    public Clip? FindClip(string? clipId) =>
        string.IsNullOrEmpty(clipId) ? null : Clips.FirstOrDefault(c => c.Id == clipId);

    public Clip? FindLinkedClip(Clip clip) =>
        string.IsNullOrEmpty(clip.LinkedClipId) ? null : FindClip(clip.LinkedClipId);

    public long GetTotalDuration() =>
        Clips.Count == 0 ? 0 : Clips.Max(c => c.TimelineEnd);

    public IReadOnlyList<Clip> GetClipsOnTrack(TrackKind track) =>
        Clips.Where(c => c.Track == track)
             .OrderBy(c => c.TimelineStart)
             .ThenBy(c => c.Id, StringComparer.Ordinal)
             .ToList();

    public IReadOnlyList<Clip> GetVideoClipsOrdered() => GetClipsOnTrack(TrackKind.Video);

    /// <summary>
    /// Returns all active video clips at timeFlicks (1 normally, 2 during a crossfade overlap).
    /// Ordered by TimelineStart ascending (outgoing first, incoming second).
    /// </summary>
    public IReadOnlyList<Clip> FindVideoClipsAt(long timeFlicks)
    {
        var result = new List<Clip>(2);
        foreach (var clip in Clips)
        {
            if (clip.Track == TrackKind.Video && clip.ContainsTimelineTime(timeFlicks))
                result.Add(clip);
        }
        if (result.Count > 1)
            result.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        return result;
    }

    public Clip? FindVideoClipAt(long timeFlicks)
    {
        var list = FindVideoClipsAt(timeFlicks);
        return list.Count > 0 ? list[^1] : null;
    }

    public Clip? FindNextVideoClipAfter(long timeFlicks)
    {
        Clip? best = null;
        foreach (var clip in Clips)
        {
            if (clip.Track != TrackKind.Video) continue;
            if (clip.TimelineStart >= timeFlicks)
            {
                if (best is null || clip.TimelineStart < best.TimelineStart)
                    best = clip;
            }
        }
        return best;
    }

    /// <summary>
    /// Returns all overlapping adjacent video clip pairs as CrossfadeRegions.
    /// </summary>
    public IReadOnlyList<CrossfadeRegion> GetCrossfades()
    {
        var videos = GetVideoClipsOrdered();
        var result = new List<CrossfadeRegion>();
        for (int i = 0; i < videos.Count - 1; i++)
        {
            Clip a = videos[i];
            Clip b = videos[i + 1];
            if (a.TimelineEnd > b.TimelineStart)
            {
                long overlapStart = b.TimelineStart;
                long overlapEnd = Math.Min(a.TimelineEnd, b.TimelineEnd);
                if (overlapEnd > overlapStart)
                {
                    result.Add(new CrossfadeRegion(a, b, overlapStart, overlapEnd - overlapStart, b.TransitionIn, b.GetEffectiveTransitionIn()));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Finds all empty gaps on the Video track (between adjacent clips, and before the first clip if > 0).
    /// </summary>
    public IReadOnlyList<TimelineGap> GetVideoGaps()
    {
        var videos = GetVideoClipsOrdered();
        var gaps = new List<TimelineGap>();
        if (videos.Count == 0) return gaps;

        long cursor = 0;
        foreach (var clip in videos)
        {
            if (clip.TimelineStart > cursor)
            {
                gaps.Add(new TimelineGap(cursor, clip.TimelineStart));
            }
            if (clip.TimelineEnd > cursor)
            {
                cursor = clip.TimelineEnd;
            }
        }
        return gaps;
    }

    public IReadOnlyList<Clip> FindTitleClipsAt(long timeFlicks)
    {
        var result = new List<Clip>();
        foreach (var clip in Clips)
        {
            if (clip.Track == TrackKind.Title && clip.ContainsTimelineTime(timeFlicks))
                result.Add(clip);
        }
        result.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        return result;
    }

    public IReadOnlyList<Clip> FindEffectClipsAt(long timeFlicks)
    {
        var result = new List<Clip>();
        foreach (var clip in Clips)
        {
            if (clip.Track == TrackKind.Effect && clip.ContainsTimelineTime(timeFlicks))
                result.Add(clip);
        }
        result.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        return result;
    }

    /// <summary>
    /// Returns all Effects-track clips attached to or overlapping a given video clip, ordered cleanly.
    /// </summary>
    public IReadOnlyList<Clip> GetEffectClipsForVideoClip(Clip videoClip)
    {
        var result = new List<Clip>();
        if (videoClip.Track != TrackKind.Video) return result;

        foreach (var clip in Clips)
        {
            if (clip.Track != TrackKind.Effect) continue;
            bool overlaps = clip.TimelineStart < videoClip.TimelineEnd && clip.TimelineEnd > videoClip.TimelineStart;
            if (clip.TargetVideoClipId == videoClip.Id || (string.IsNullOrEmpty(clip.TargetVideoClipId) && overlaps))
                result.Add(clip);
        }

        result.Sort((a, b) =>
        {
            int cmp = a.TimelineStart.CompareTo(b.TimelineStart);
            return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        });
        return result;
    }

    /// <summary>
    /// Returns all audio-producing clips active at timeFlicks:
    /// - Audio track clips (linked or unlinked video sound)
    /// - Music track clips
    /// - Video clips ONLY if they have NO separate Audio track clip linked to them (backward-compatible with simple projects).
    /// </summary>
    public IReadOnlyList<Clip> FindAudioClipsAt(long timeFlicks)
    {
        var result = new List<Clip>();
        foreach (var clip in Clips)
        {
            if (!clip.ContainsTimelineTime(timeFlicks)) continue;

            if (clip.Track is TrackKind.Audio or TrackKind.Music)
            {
                result.Add(clip);
            }
            else if (clip.Track == TrackKind.Video && string.IsNullOrEmpty(clip.LinkedClipId))
            {
                // Fallback for video clips that didn't spawn a separate Audio track clip (e.g. M1 projects)
                MediaItem? media = FindMedia(clip.MediaId);
                if (media is null || media.HasAudio)
                {
                    result.Add(clip);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Returns true if a clip has unused footage beyond its current duration (so slip edit can move).
    /// </summary>
    public bool CanSlipClip(Clip clip, out long maxSourceStart)
    {
        maxSourceStart = 0;
        if (clip.Track is TrackKind.Title or TrackKind.Effect) return false;
        MediaItem? media = FindMedia(clip.MediaId);
        if (media is null || media.IsStillImage) return false;

        maxSourceStart = Math.Max(0, media.DurationFlicks - clip.Duration);
        return maxSourceStart > 0;
    }
}

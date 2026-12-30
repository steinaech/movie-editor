using System.Diagnostics;
using MovieEditor.Core;
using MovieEditor.Media;

namespace MovieEditor.Rendering;

/// <summary>
/// Unified renderer ("give me the picture and sound at timeline time T") shared by both preview and export.
/// Supports:
/// - Multi-format cuts with next-clip pre-rolling (hitch-free transitions)
/// - Live & export crossfade compositing for overlapping video clips
/// - Per-clip video/audio Fade In & Fade Out, Volume, Mute, Fill & Crop
/// - Multi-track audio mixing (Video Audio + Music + crossfade overlap ramps)
/// - TrueType Title Overlays
/// - Missing-media placeholders (never crashes or drops clips)
/// - Side-by-side Slip Preview (new first frame + new last frame with source times)
/// </summary>
public sealed class TimelineRenderer : IDisposable
{
    private const int MaxCachedScrubDecoders = 6;
    private const int MaxCachedExactFrames = 24;

    private readonly object _videoLock = new();
    private readonly object _audioLock = new();
    private readonly int? _previewMaxHeight;
    private readonly int? _overrideWidth;
    private readonly int? _overrideHeight;

    private Project _project;
    private int _renderWidth;
    private int _renderHeight;
    private VideoFramePool _framePool;

    // Playback video pipeline (active + pre-rolled next clip)
    private VideoClipSlot? _activeVideo;
    private PreRollState? _nextVideoPreRoll;
    private bool _videoPlaybackInitialized;
    private long _lastPresentedTimelinePts = long.MinValue;

    // Scrubbing / compositing decoder cache (keyed by clip.Id + fillAndCrop)
    private readonly Dictionary<string, CachedDecoderEntry> _scrubDecoders = new();
    private readonly LinkedList<string> _scrubLru = new();

    // Exact-frame LRU cache (keyed by clipId + frameIndex + editEpoch)
    private readonly Dictionary<(string ClipId, long FrameIndex, int Epoch), CachedFrameEntry> _frameCache = new();
    private readonly LinkedList<(string ClipId, long FrameIndex, int Epoch)> _frameCacheLru = new();
    private int _editEpoch;

    // Multi-track audio pipeline (keyed by clipId so Audio + Music + Crossfade overlaps mix seamlessly!)
    private readonly Dictionary<string, AudioTrackDecoderState> _audioDecoders = new();
    private long _currentAudioTimelineSample;

    // Diagnostics
    public double LastCutSwitchMs { get; private set; }
    public int CutSwitchCount { get; private set; }

    private bool _disposed;

    public Project Project => _project;
    public int RenderWidth => _renderWidth;
    public int RenderHeight => _renderHeight;
    public VideoFramePool FramePool => _framePool;

    public TimelineRenderer(Project project, int? previewMaxHeight = null, int? overrideWidth = null, int? overrideHeight = null)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _previewMaxHeight = previewMaxHeight;
        _overrideWidth = overrideWidth;
        _overrideHeight = overrideHeight;
        ComputeRenderSize(_project.Width, _project.Height, _previewMaxHeight, _overrideWidth, _overrideHeight, out _renderWidth, out _renderHeight);
        _framePool = new VideoFramePool(_renderWidth, _renderHeight);
    }

    private static void ComputeRenderSize(int projW, int projH, int? maxHeight, int? overW, int? overH, out int w, out int h)
    {
        if (overW is int ow && overH is int oh && ow > 0 && oh > 0)
        {
            w = Math.Max(2, ow & ~1);
            h = Math.Max(2, oh & ~1);
            return;
        }

        w = Math.Max(2, projW & ~1);
        h = Math.Max(2, projH & ~1);
        if (maxHeight is int cap && cap > 0 && h > cap)
        {
            double scale = (double)cap / h;
            w = Math.Max(2, ((int)Math.Round(w * scale)) & ~1);
            h = Math.Max(2, cap & ~1);
        }
    }

    public void UpdateProject(Project project)
    {
        lock (_videoLock)
        lock (_audioLock)
        {
            DisposeVideoState();
            DisposeAudioState();
            _project = project ?? throw new ArgumentNullException(nameof(project));
            ComputeRenderSize(_project.Width, _project.Height, _previewMaxHeight, _overrideWidth, _overrideHeight, out _renderWidth, out _renderHeight);
            _framePool = new VideoFramePool(_renderWidth, _renderHeight);
            _editEpoch++;
        }
    }

    /// <summary>
    /// Invalidates cached frames and open decoders after a project edit (trim, slip, property change, relink).
    /// </summary>
    public void InvalidateCaches()
    {
        lock (_videoLock)
        lock (_audioLock)
        {
            _editEpoch++;
            _frameCache.Clear();
            _frameCacheLru.Clear();
            DisposeActiveAndNextVideo();

            // Dispose scrub decoders whose clip was removed or changed FillAndCrop / media path
            var toRemove = new List<string>();
            foreach (var kv in _scrubDecoders)
            {
                Clip? c = _project.FindClip(kv.Key);
                MediaItem? m = c is not null ? _project.FindMedia(c.MediaId) : null;
                if (c is null || m is null || m.IsMissing ||
                    kv.Value.FillAndCrop != c.FillAndCrop ||
                    !string.Equals(kv.Value.FilePath, m.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(kv.Key);
                }
            }
            foreach (var id in toRemove)
            {
                if (_scrubDecoders.Remove(id, out var entry))
                    entry.Decoder.Dispose();
                _scrubLru.Remove(id);
            }

            DisposeAudioState();
        }
    }

    /// <summary>
    /// Renders the composited video frame at timelineFlicks (video + crossfade + fade in/out + title overlays).
    /// Used by paused scrubbing, frame stepping, and MP4 export.
    /// </summary>
    public VideoFrame? RenderVideoFrameAt(
        long timelineFlicks,
        SeekMode mode = SeekMode.Exact,
        Func<bool>? shouldAbort = null)
    {
        lock (_videoLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (shouldAbort?.Invoke() == true)
                return null;

            long total = _project.GetTotalDuration();
            long clamped = Math.Clamp(timelineFlicks, 0, Math.Max(0, total));

            IReadOnlyList<Clip> activeVideos = _project.FindVideoClipsAt(clamped);

            // At exact timeline end, show the final frame of the last clip
            if (activeVideos.Count == 0 && clamped > 0 && clamped == total)
            {
                long nearEnd = clamped - Math.Max(1, _project.FrameRate.FlicksPerFrame / 2);
                activeVideos = _project.FindVideoClipsAt(nearEnd);
                if (activeVideos.Count > 0) clamped = nearEnd;
            }

            VideoFrame? composed;
            if (activeVideos.Count == 0)
            {
                composed = MakeBlackFrame(clamped);
                ApplyTrackEffects(composed, clamped, _project.FindEffectClipsAt(clamped));
            }
            else if (activeVideos.Count == 1)
            {
                Clip clip = activeVideos[0];
                composed = RenderSingleClipFrameLocked(clip, clamped, mode, shouldAbort);
                if (composed is null) return null;

                FrameCompositor.ApplyEffects(composed, clip.Effects, clamped);
                ApplyTrackEffects(composed, clamped, _project.FindEffectClipsAt(clamped));
                double fade = FrameCompositor.ComputeFadeFactor(clip, clamped);
                FrameCompositor.ApplyBrightness(composed, fade);
            }
            else
            {
                // Transition between outgoing activeVideos[0] and incoming activeVideos[^1]!
                // Route per-clip Effects-track clips onto frameA / frameB BEFORE blending so effects
                // smoothly crossfade, wipe, slide, or fade through black along with their clips!
                Clip outgoing = activeVideos[0];
                Clip incoming = activeVideos[^1];
                long overlapStart = incoming.TimelineStart;
                long overlapEnd = Math.Min(outgoing.TimelineEnd, incoming.TimelineEnd);
                double progress = overlapEnd > overlapStart
                    ? Math.Clamp((double)(clamped - overlapStart) / (overlapEnd - overlapStart), 0.0, 1.0)
                    : 1.0;

                VideoFrame? frameA = RenderSingleClipFrameLocked(outgoing, clamped, mode, shouldAbort);
                if (frameA is null) return null;
                VideoFrame? frameB = RenderSingleClipFrameLocked(incoming, clamped, mode, shouldAbort);
                if (frameB is null)
                {
                    _framePool.Return(frameA);
                    return null;
                }

                ClassifyTransitionEffects(
                    _project.FindEffectClipsAt(clamped),
                    outgoing, incoming, overlapStart, overlapEnd,
                    out var outEffects, out var inEffects, out var globalEffects);

                FrameCompositor.ApplyEffects(frameA, outgoing.Effects, clamped);
                ApplyTrackEffects(frameA, clamped, outEffects);
                FrameCompositor.ApplyBrightness(frameA, FrameCompositor.ComputeFadeFactor(outgoing, clamped));

                FrameCompositor.ApplyEffects(frameB, incoming.Effects, clamped);
                ApplyTrackEffects(frameB, clamped, inEffects);
                FrameCompositor.ApplyBrightness(frameB, FrameCompositor.ComputeFadeFactor(incoming, clamped));

                FrameCompositor.BlendTransitionInPlace(frameA, frameB, progress, incoming.GetEffectiveTransitionIn());
                _framePool.Return(frameB);

                // Effects spanning strictly across BOTH clips apply globally after the transition
                ApplyTrackEffects(frameA, clamped, globalEffects);
                composed = frameA;
            }

            ApplyTitleOverlaysOnly(composed, clamped);
            composed.TimelinePtsFlicks = clamped;
            return composed;
        }
    }

    /// <summary>
    /// Renders side-by-side preview of a clip's new first frame and last frame during a Slip edit.
    /// </summary>
    public VideoFrame? RenderSlipPreview(Clip clip, long proposedSourceStart, Func<bool>? shouldAbort = null)
    {
        lock (_videoLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (shouldAbort?.Invoke() == true) return null;

            MediaItem? media = _project.FindMedia(clip.MediaId);
            if (media is null || media.IsMissing || !File.Exists(media.FilePath))
            {
                VideoFrame missing = MakeBlackFrame(0);
                if (OperatingSystem.IsWindows())
                    FrameCompositor.DrawMissingMediaPlaceholder(missing, media?.DisplayName ?? clip.Id, media?.FilePath ?? "");
                return missing;
            }

            ClipDecoder? decoder = GetOrOpenScrubDecoder(clip);
            if (decoder is null) return MakeBlackFrame(0);

            long inTime = Math.Max(0, proposedSourceStart);
            long frameDur = Math.Max(1, _project.FrameRate.FlicksPerFrame);
            long outTime = Math.Max(inTime, proposedSourceStart + clip.Duration - frameDur);

            VideoFrame? first = decoder.SeekToSourceTime(inTime, _framePool, SeekMode.FastPreview, shouldAbort);
            if (first is null) return null;

            VideoFrame? last = decoder.SeekToSourceTime(outTime, _framePool, SeekMode.FastPreview, shouldAbort);
            if (last is null)
            {
                _framePool.Return(first);
                return null;
            }

            VideoFrame output = _framePool.Rent();
            if (OperatingSystem.IsWindows())
            {
                FrameCompositor.ComposeSlipSideBySide(output, first, last, inTime, proposedSourceStart + clip.Duration);
            }
            else
            {
                Buffer.BlockCopy(first.Data, 0, output.Data, 0, output.Data.Length);
            }

            _framePool.Return(first);
            _framePool.Return(last);
            output.TimelinePtsFlicks = clip.TimelineStart;
            return output;
        }
    }

    private VideoFrame? RenderSingleClipFrameLocked(Clip clip, long timelineFlicks, SeekMode mode, Func<bool>? shouldAbort)
    {
        MediaItem? media = _project.FindMedia(clip.MediaId);
        if (media is null || media.IsMissing || !File.Exists(media.FilePath))
        {
            VideoFrame placeholder = MakeBlackFrame(timelineFlicks);
            if (OperatingSystem.IsWindows())
                FrameCompositor.DrawMissingMediaPlaceholder(placeholder, media?.DisplayName ?? clip.Id, media?.FilePath ?? "");
            return placeholder;
        }

        long sourceTime = clip.TimelineToSourceTime(timelineFlicks);
        long frameIdx = _project.FrameRate.FlicksToFrameIndex(sourceTime);
        var cacheKey = (clip.Id, frameIdx, _editEpoch);

        if (_frameCache.TryGetValue(cacheKey, out CachedFrameEntry? cached))
        {
            _frameCacheLru.Remove(cacheKey);
            _frameCacheLru.AddFirst(cacheKey);

            VideoFrame copy = _framePool.Rent();
            Buffer.BlockCopy(cached.Pixels, 0, copy.Data, 0, cached.Pixels.Length);
            copy.PtsFlicks = cached.PtsFlicks;
            copy.TimelinePtsFlicks = timelineFlicks;
            copy.DurationFlicks = cached.DurationFlicks;
            return copy;
        }

        ClipDecoder? decoder = GetOrOpenScrubDecoder(clip);
        if (decoder is null) return MakeBlackFrame(timelineFlicks);

        VideoFrame? frame = decoder.SeekToSourceTime(sourceTime, _framePool, mode, shouldAbort);
        if (shouldAbort?.Invoke() == true)
        {
            _framePool.Return(frame);
            return null;
        }

        if (frame is null)
        {
            frame = MakeBlackFrame(timelineFlicks);
            frame.PtsFlicks = sourceTime;
        }
        else
        {
            frame.TimelinePtsFlicks = clip.TimelineStart + (frame.PtsFlicks - clip.SourceStart);
            if (mode == SeekMode.Exact)
            {
                CacheExactFrame(cacheKey, frame);
            }
        }

        return frame;
    }

    private void ClassifyTransitionEffects(
        IReadOnlyList<Clip> activeEffects,
        Clip outgoing,
        Clip incoming,
        long overlapStart,
        long overlapEnd,
        out List<Clip> outgoingEffects,
        out List<Clip> incomingEffects,
        out List<Clip> globalEffects)
    {
        outgoingEffects = [];
        incomingEffects = [];
        globalEffects = [];

        long tol = _project.FrameRate.FlicksPerFrame * 2;
        for (int i = 0; i < activeEffects.Count; i++)
        {
            Clip fx = activeEffects[i];
            if (fx.Effect is null || fx.Muted) continue;

            // Spans strictly past BOTH ends of the transition -> global adjustment over the blended result
            if (fx.TimelineStart < overlapStart - tol && fx.TimelineEnd > overlapEnd + tol)
            {
                globalEffects.Add(fx);
            }
            else if (fx.TargetVideoClipId == outgoing.Id)
            {
                outgoingEffects.Add(fx);
            }
            else if (fx.TargetVideoClipId == incoming.Id)
            {
                incomingEffects.Add(fx);
            }
            else if (fx.TimelineStart < overlapStart - tol && fx.TimelineEnd <= overlapEnd + tol)
            {
                outgoingEffects.Add(fx);
            }
            else if (fx.TimelineStart >= overlapStart - tol && fx.TimelineEnd > overlapEnd + tol)
            {
                incomingEffects.Add(fx);
            }
            else
            {
                globalEffects.Add(fx);
            }
        }
    }

    private static void ApplyTrackEffects(VideoFrame frame, long timelineFlicks, IReadOnlyList<Clip> effectClips)
    {
        for (int i = 0; i < effectClips.Count; i++)
        {
            Clip fxClip = effectClips[i];
            if (fxClip.Effect is null || fxClip.Muted) continue;
            double opacity = FrameCompositor.ComputeFadeFactor(fxClip, timelineFlicks);
            double progress = fxClip.Duration > 0
                ? Math.Clamp((double)(timelineFlicks - fxClip.TimelineStart) / fxClip.Duration, 0.0, 1.0)
                : 0.5;
            FrameCompositor.ApplyEffect(frame, fxClip.Effect, opacity, timelineFlicks, progress);
        }
    }

    private void ApplyTitleOverlays(VideoFrame frame, long timelineFlicks)
    {
        ApplyTrackEffects(frame, timelineFlicks, _project.FindEffectClipsAt(timelineFlicks));
        ApplyTitleOverlaysOnly(frame, timelineFlicks);
    }

    private void ApplyTitleOverlaysOnly(VideoFrame frame, long timelineFlicks)
    {
        if (!OperatingSystem.IsWindows()) return;

        IReadOnlyList<Clip> titles = _project.FindTitleClipsAt(timelineFlicks);
        for (int i = 0; i < titles.Count; i++)
        {
            Clip t = titles[i];
            if (t.Title is null || t.Muted) continue;
            double opacity = FrameCompositor.ComputeFadeFactor(t, timelineFlicks);
            FrameCompositor.DrawTitleOverlay(frame, t.Title, opacity, _project.Height);
        }
    }

    private void CacheExactFrame((string ClipId, long FrameIndex, int Epoch) key, VideoFrame frame)
    {
        if (_frameCache.ContainsKey(key)) return;

        byte[] copy = new byte[frame.Data.Length];
        Buffer.BlockCopy(frame.Data, 0, copy, 0, frame.Data.Length);
        _frameCache[key] = new CachedFrameEntry(copy, frame.PtsFlicks, frame.TimelinePtsFlicks, frame.DurationFlicks);
        _frameCacheLru.AddFirst(key);

        while (_frameCacheLru.Count > MaxCachedExactFrames)
        {
            var oldest = _frameCacheLru.Last!.Value;
            _frameCacheLru.RemoveLast();
            _frameCache.Remove(oldest);
        }
    }

    /// <summary>
    /// Prepares both video and multi-track audio playback pipelines at timelineFlicks.
    /// </summary>
    public VideoFrame? PreparePlaybackAt(long timelineFlicks)
    {
        long clamped = Math.Clamp(timelineFlicks, 0, Math.Max(0, _project.GetTotalDuration()));

        VideoFrame? initialFrame;
        lock (_videoLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DisposeActiveAndNextVideo();

            IReadOnlyList<Clip> active = _project.FindVideoClipsAt(clamped);
            if (active.Count == 1)
            {
                Clip clip = active[0];
                ClipDecoder? decoder = CreateClipDecoder(clip);
                if (decoder is not null)
                {
                    long sourceTime = clip.TimelineToSourceTime(clamped);
                    VideoFrame? first = decoder.SeekToSourceTime(sourceTime, _framePool, SeekMode.Exact);
                    if (first is not null)
                    {
                        first.TimelinePtsFlicks = clip.TimelineStart + (first.PtsFlicks - clip.SourceStart);
                        FrameCompositor.ApplyEffects(first, clip.Effects, clamped);
                        FrameCompositor.ApplyBrightness(first, FrameCompositor.ComputeFadeFactor(clip, clamped));
                        ApplyTitleOverlays(first, clamped);
                    }

                    _activeVideo = new VideoClipSlot(clip, decoder, preRolledFrame: null);
                    StartPreRollNextVideo(clip);
                    initialFrame = first;
                }
                else
                {
                    initialFrame = RenderVideoFrameAt(clamped, SeekMode.Exact);
                }
            }
            else
            {
                initialFrame = RenderVideoFrameAt(clamped, SeekMode.Exact);
                Clip? upcoming = _project.FindNextVideoClipAfter(clamped);
                if (upcoming is not null) StartPreRollVideoClip(upcoming);
            }

            _videoPlaybackInitialized = true;
            _lastPresentedTimelinePts = clamped;
        }

        lock (_audioLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DisposeAudioState();
            _currentAudioTimelineSample = Flicks.ToAudioSamples(clamped, _project.AudioSampleRate);
        }

        return initialFrame;
    }

    /// <summary>
    /// Pulls the next composited video frame for real-time playback at currentClockFlicks.
    /// Uses pre-rolled next clip at cuts, blends overlapping crossfade frames, applies fades & titles.
    /// </summary>
    public VideoFrame? GetNextPlaybackVideoFrame(long currentClockFlicks, out int droppedFrames, out bool crossedCut)
    {
        lock (_videoLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            droppedFrames = 0;
            crossedCut = false;

            long totalDuration = _project.GetTotalDuration();
            if (totalDuration <= 0 || currentClockFlicks >= totalDuration)
                return null;

            if (!_videoPlaybackInitialized)
            {
                PreparePlaybackAt(currentClockFlicks);
            }

            // If currently inside a Crossfade overlap (2 active video clips), composite both cleanly!
            IReadOnlyList<Clip> activeAtClock = _project.FindVideoClipsAt(currentClockFlicks);
            if (activeAtClock.Count >= 2)
            {
                long nextFramePts = Math.Max(currentClockFlicks, _lastPresentedTimelinePts + _project.FrameRate.FlicksPerFrame);
                if (nextFramePts >= totalDuration) return null;
                VideoFrame? blended = RenderVideoFrameAt(nextFramePts, SeekMode.Exact);
                if (blended is not null)
                {
                    _lastPresentedTimelinePts = nextFramePts;
                }
                return blended;
            }

            if (_activeVideo is not null && currentClockFlicks >= _activeVideo.Clip.TimelineEnd)
            {
                SwitchToNextVideoClip(currentClockFlicks, out crossedCut);
            }

            if (_activeVideo is null)
            {
                Clip? clipNow = _project.FindVideoClipAt(currentClockFlicks);
                if (clipNow is not null)
                {
                    ActivateVideoClip(clipNow, currentClockFlicks, out crossedCut);
                }
                else
                {
                    long nextBlackPts = Math.Max(currentClockFlicks, _lastPresentedTimelinePts + _project.FrameRate.FlicksPerFrame);
                    if (nextBlackPts >= totalDuration) return null;
                    _lastPresentedTimelinePts = nextBlackPts;
                    VideoFrame black = MakeBlackFrame(nextBlackPts);
                    ApplyTitleOverlays(black, nextBlackPts);
                    return black;
                }
            }

            if (_activeVideo is null)
            {
                // Missing media clip at currentClockFlicks: render placeholder at project frame rate
                Clip? clipNow = _project.FindVideoClipAt(currentClockFlicks);
                long nextPts = Math.Max(currentClockFlicks, _lastPresentedTimelinePts + _project.FrameRate.FlicksPerFrame);
                if (nextPts >= totalDuration) return null;
                _lastPresentedTimelinePts = nextPts;
                VideoFrame ph = MakeBlackFrame(nextPts);
                if (clipNow is not null && OperatingSystem.IsWindows())
                {
                    MediaItem? m = _project.FindMedia(clipNow.MediaId);
                    FrameCompositor.DrawMissingMediaPlaceholder(ph, m?.DisplayName ?? clipNow.Id, m?.FilePath ?? "");
                }
                ApplyTitleOverlays(ph, nextPts);
                return ph;
            }

            if (_activeVideo.PreRolledFrame is not null)
            {
                VideoFrame ready = _activeVideo.PreRolledFrame;
                _activeVideo.PreRolledFrame = null;
                long readyTimelinePts = _activeVideo.Clip.TimelineStart + (ready.PtsFlicks - _activeVideo.Clip.SourceStart);
                ready.TimelinePtsFlicks = readyTimelinePts;

                if (readyTimelinePts >= currentClockFlicks - _project.FrameRate.FlicksPerFrame * 2)
                {
                    FrameCompositor.ApplyEffects(ready, _activeVideo.Clip.Effects, readyTimelinePts);
                    FrameCompositor.ApplyBrightness(ready, FrameCompositor.ComputeFadeFactor(_activeVideo.Clip, readyTimelinePts));
                    ApplyTitleOverlays(ready, readyTimelinePts);
                    _lastPresentedTimelinePts = readyTimelinePts;
                    return ready;
                }
                _framePool.Return(ready);
                droppedFrames++;
            }

            long targetSourceTime = _activeVideo.Clip.TimelineToSourceTime(currentClockFlicks);
            VideoFrame? decoded = _activeVideo.Decoder.DecodeVideoFrameCatchingUp(targetSourceTime, _framePool, out int d);
            droppedFrames += d;

            if (decoded is null)
            {
                long clipEnd = _activeVideo.Clip.TimelineEnd;
                SwitchToNextVideoClip(clipEnd, out crossedCut);

                if (_activeVideo is not null && _activeVideo.PreRolledFrame is not null)
                {
                    VideoFrame nextFirst = _activeVideo.PreRolledFrame;
                    _activeVideo.PreRolledFrame = null;
                    nextFirst.TimelinePtsFlicks = _activeVideo.Clip.TimelineStart + (nextFirst.PtsFlicks - _activeVideo.Clip.SourceStart);
                    FrameCompositor.ApplyEffects(nextFirst, _activeVideo.Clip.Effects, nextFirst.TimelinePtsFlicks);
                    FrameCompositor.ApplyBrightness(nextFirst, FrameCompositor.ComputeFadeFactor(_activeVideo.Clip, nextFirst.TimelinePtsFlicks));
                    ApplyTitleOverlays(nextFirst, nextFirst.TimelinePtsFlicks);
                    _lastPresentedTimelinePts = nextFirst.TimelinePtsFlicks;
                    return nextFirst;
                }

                if (clipEnd >= totalDuration) return null;
                VideoFrame black = MakeBlackFrame(Math.Max(currentClockFlicks, clipEnd));
                ApplyTitleOverlays(black, black.TimelinePtsFlicks);
                return black;
            }

            long timelinePts = _activeVideo.Clip.TimelineStart + (decoded.PtsFlicks - _activeVideo.Clip.SourceStart);

            // If this decoded frame already crosses into a transition overlap, delegate to RenderVideoFrameAt
            // so even the very first frame of the transition blends both clips & per-clip effects smoothly!
            if (_project.FindVideoClipsAt(timelinePts).Count >= 2)
            {
                _framePool.Return(decoded);
                VideoFrame? transFrame = RenderVideoFrameAt(timelinePts, SeekMode.Exact);
                if (transFrame is not null) _lastPresentedTimelinePts = timelinePts;
                return transFrame;
            }

            if (timelinePts >= _activeVideo.Clip.TimelineEnd)
            {
                long clipEnd = _activeVideo.Clip.TimelineEnd;
                _framePool.Return(decoded);

                SwitchToNextVideoClip(clipEnd, out crossedCut);
                if (_activeVideo is not null && _activeVideo.PreRolledFrame is not null)
                {
                    VideoFrame nextFirst = _activeVideo.PreRolledFrame;
                    _activeVideo.PreRolledFrame = null;
                    nextFirst.TimelinePtsFlicks = _activeVideo.Clip.TimelineStart + (nextFirst.PtsFlicks - _activeVideo.Clip.SourceStart);
                    FrameCompositor.ApplyEffects(nextFirst, _activeVideo.Clip.Effects, nextFirst.TimelinePtsFlicks);
                    FrameCompositor.ApplyBrightness(nextFirst, FrameCompositor.ComputeFadeFactor(_activeVideo.Clip, nextFirst.TimelinePtsFlicks));
                    ApplyTitleOverlays(nextFirst, nextFirst.TimelinePtsFlicks);
                    _lastPresentedTimelinePts = nextFirst.TimelinePtsFlicks;
                    return nextFirst;
                }

                if (clipEnd >= totalDuration) return null;
                VideoFrame black = MakeBlackFrame(clipEnd);
                ApplyTitleOverlays(black, clipEnd);
                return black;
            }

            decoded.TimelinePtsFlicks = timelinePts;
            FrameCompositor.ApplyEffects(decoded, _activeVideo.Clip.Effects, timelinePts);
            FrameCompositor.ApplyBrightness(decoded, FrameCompositor.ComputeFadeFactor(_activeVideo.Clip, timelinePts));
            ApplyTitleOverlays(decoded, timelinePts);
            _lastPresentedTimelinePts = timelinePts;
            return decoded;
        }
    }

    private void SwitchToNextVideoClip(long timelinePosFlicks, out bool crossedCut)
    {
        var sw = Stopwatch.StartNew();
        crossedCut = false;

        Clip? nextClip = _project.FindVideoClipAt(timelinePosFlicks);
        if (_activeVideo is not null)
        {
            _activeVideo.Dispose(_framePool);
            _activeVideo = null;
        }

        if (nextClip is not null)
        {
            ActivateVideoClip(nextClip, timelinePosFlicks, out crossedCut);
        }
        else
        {
            Clip? upcoming = _project.FindNextVideoClipAfter(timelinePosFlicks);
            if (upcoming is not null && (_nextVideoPreRoll is null || _nextVideoPreRoll.Clip.Id != upcoming.Id))
            {
                DisposeNextVideoPreRoll();
                StartPreRollVideoClip(upcoming);
            }
        }

        sw.Stop();
        if (crossedCut)
        {
            LastCutSwitchMs = sw.Elapsed.TotalMilliseconds;
            CutSwitchCount++;
        }
    }

    private void ActivateVideoClip(Clip clip, long timelinePosFlicks, out bool crossedCut)
    {
        crossedCut = true;

        if (_nextVideoPreRoll is not null && _nextVideoPreRoll.Clip.Id == clip.Id)
        {
            PreRollState pre = _nextVideoPreRoll;
            _nextVideoPreRoll = null;

            VideoClipSlot? readySlot = pre.AwaitReady();
            if (readySlot is not null)
            {
                _activeVideo = readySlot;
                if (timelinePosFlicks > clip.TimelineStart + _project.FrameRate.FlicksPerFrame * 2)
                {
                    if (_activeVideo.PreRolledFrame is not null)
                    {
                        _framePool.Return(_activeVideo.PreRolledFrame);
                        _activeVideo.PreRolledFrame = null;
                    }
                    _activeVideo.PreRolledFrame = _activeVideo.Decoder.SeekToSourceTime(clip.TimelineToSourceTime(timelinePosFlicks), _framePool);
                }

                StartPreRollNextVideo(clip);
                return;
            }
        }

        DisposeNextVideoPreRoll();
        ClipDecoder? decoder = CreateClipDecoder(clip);
        if (decoder is not null)
        {
            VideoFrame? first = decoder.SeekToSourceTime(clip.TimelineToSourceTime(timelinePosFlicks), _framePool);
            _activeVideo = new VideoClipSlot(clip, decoder, first);
            StartPreRollNextVideo(clip);
        }
    }

    private void StartPreRollNextVideo(Clip currentClip)
    {
        var ordered = _project.GetVideoClipsOrdered();
        for (int i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Id == currentClip.Id && i + 1 < ordered.Count)
            {
                StartPreRollVideoClip(ordered[i + 1]);
                return;
            }
        }
    }

    private void StartPreRollVideoClip(Clip nextClip)
    {
        DisposeNextVideoPreRoll();

        MediaItem? media = _project.FindMedia(nextClip.MediaId);
        if (media is null || media.IsMissing || !File.Exists(media.FilePath)) return;

        int width = _renderWidth;
        int height = _renderHeight;
        int sampleRate = _project.AudioSampleRate;
        int channels = _project.AudioChannels;
        VideoFramePool pool = _framePool;

        var cts = new CancellationTokenSource();
        Task<VideoClipSlot?> task = Task.Run(() =>
        {
            if (cts.Token.IsCancellationRequested) return null;
            ClipDecoder? dec = null;
            VideoFrame? firstFrame = null;
            try
            {
                dec = new ClipDecoder(media.FilePath, width, height, nextClip.FillAndCrop, sampleRate, channels);
                if (cts.Token.IsCancellationRequested) { dec.Dispose(); return null; }
                firstFrame = dec.SeekToSourceTime(nextClip.SourceStart, pool);
                if (cts.Token.IsCancellationRequested) { pool.Return(firstFrame); dec.Dispose(); return null; }
                return new VideoClipSlot(nextClip, dec, firstFrame);
            }
            catch
            {
                pool.Return(firstFrame);
                dec?.Dispose();
                return null;
            }
        });

        _nextVideoPreRoll = new PreRollState(nextClip, task, cts);
    }

    // ---------------- MULTI-TRACK AUDIO MIXER (PREVIEW + EXPORT) ----------------

    /// <summary>
    /// Resets the sequential audio read cursor to timelineFlicks (used by export and PreparePlaybackAt).
    /// </summary>
    public void ResetAudioCursor(long timelineFlicks)
    {
        lock (_audioLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DisposeAudioState();
            _currentAudioTimelineSample = Flicks.ToAudioSamples(Math.Max(0, timelineFlicks), _project.AudioSampleRate);
        }
    }

    /// <summary>
    /// Reads and mixes continuous interleaved 48 kHz float audio across ALL active Audio & Music clips,
    /// applying per-clip volume, mute, Fade In / Fade Out, and Crossfade ramps!
    /// </summary>
    public int ReadAudioFrames(float[] destInterleaved, int destFloatOffset, int requestedAudioFrames)
    {
        lock (_audioLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int channels = _project.AudioChannels;
            int sampleRate = _project.AudioSampleRate;
            long totalDurationFlicks = _project.GetTotalDuration();
            long totalTimelineSamples = Flicks.ToAudioSamples(totalDurationFlicks, sampleRate);

            int totalFloats = requestedAudioFrames * channels;
            Array.Clear(destInterleaved, destFloatOffset, totalFloats);

            if (_currentAudioTimelineSample >= totalTimelineSamples || requestedAudioFrames <= 0)
                return 0;

            int framesToRender = (int)Math.Min(requestedAudioFrames, totalTimelineSamples - _currentAudioTimelineSample);
            long windowStartSample = _currentAudioTimelineSample;
            long windowEndSample = windowStartSample + framesToRender;
            long windowStartFlicks = Flicks.FromAudioSamples(windowStartSample, sampleRate);
            long windowEndFlicks = Flicks.FromAudioSamples(windowEndSample, sampleRate);

            // Identify crossfade regions for smooth audio crossfade gain ramps
            IReadOnlyList<CrossfadeRegion> crossfades = _project.GetCrossfades();
            float[] scratch = new float[framesToRender * channels];

            // Mix every audio-producing clip overlapping [windowStartFlicks, windowEndFlicks)
            foreach (Clip clip in _project.Clips)
            {
                if (clip.Muted || clip.Volume <= 0.0001) continue;
                if (!IsAudioProducingClip(clip)) continue;
                if (clip.TimelineEnd <= windowStartFlicks || clip.TimelineStart >= windowEndFlicks) continue;

                MediaItem? media = _project.FindMedia(clip.MediaId);
                if (media is null || media.IsMissing || !media.HasAudio || !File.Exists(media.FilePath)) continue;

                long clipStartSample = Flicks.ToAudioSamples(clip.TimelineStart, sampleRate);
                long clipEndSample = Flicks.ToAudioSamples(clip.TimelineEnd, sampleRate);

                long overlapStart = Math.Max(windowStartSample, clipStartSample);
                long overlapEnd = Math.Min(windowEndSample, clipEndSample);
                int count = (int)(overlapEnd - overlapStart);
                if (count <= 0) continue;

                AudioTrackDecoderState? state = GetOrPositionAudioDecoderLocked(clip, media, overlapStart, sampleRate);
                if (state is null || !state.Decoder.HasAudio) continue;

                int read = state.Decoder.ReadAudioFrames(scratch, 0, count, out _);
                state.NextTimelineSample = overlapStart + count;
                if (read <= 0) continue;

                int destStartFrame = (int)(overlapStart - windowStartSample);
                double baseVol = clip.Volume;
                bool hasFades = clip.FadeInDuration > 0 || clip.FadeOutDuration > 0;
                CrossfadeRegion? activeCrossfade = FindCrossfadeForAudioClip(clip, crossfades, windowStartFlicks, windowEndFlicks);

                for (int f = 0; f < read; f++)
                {
                    double gain = baseVol;
                    if (hasFades || activeCrossfade.HasValue)
                    {
                        long sampleFlicks = Flicks.FromAudioSamples(overlapStart + f, sampleRate);
                        if (hasFades)
                            gain *= FrameCompositor.ComputeFadeFactor(clip, sampleFlicks);
                        if (activeCrossfade is CrossfadeRegion cf &&
                            sampleFlicks >= cf.TimelineStart && sampleFlicks <= cf.TimelineEnd)
                        {
                            double p = cf.GetProgress(sampleFlicks);
                            bool isOutgoing = clip.Id == cf.OutgoingClip.Id || clip.LinkedClipId == cf.OutgoingClip.Id;
                            gain *= isOutgoing ? (1.0 - p) : p;
                        }
                    }

                    int srcIdx = f * channels;
                    int dstIdx = destFloatOffset + (destStartFrame + f) * channels;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        destInterleaved[dstIdx + ch] += scratch[srcIdx + ch] * (float)gain;
                    }
                }
            }

            // Soft-clamp mixed output to [-1, 1] so multi-track mixing never wraps
            int renderedFloats = framesToRender * channels;
            for (int i = 0; i < renderedFloats; i++)
            {
                float v = destInterleaved[destFloatOffset + i];
                if (v > 1.0f) destInterleaved[destFloatOffset + i] = 1.0f;
                else if (v < -1.0f) destInterleaved[destFloatOffset + i] = -1.0f;
            }

            // Dispose audio decoders for clips well behind the playhead to keep resource usage tiny
            CleanupFinishedAudioDecodersLocked(windowStartSample, sampleRate);

            _currentAudioTimelineSample += framesToRender;
            return framesToRender;
        }
    }

    private bool IsAudioProducingClip(Clip clip)
    {
        if (clip.Track is TrackKind.Audio or TrackKind.Music) return true;
        if (clip.Track == TrackKind.Video && string.IsNullOrEmpty(clip.LinkedClipId)) return true;
        return false;
    }

    private static CrossfadeRegion? FindCrossfadeForAudioClip(
        Clip clip, IReadOnlyList<CrossfadeRegion> crossfades, long winStart, long winEnd)
    {
        for (int i = 0; i < crossfades.Count; i++)
        {
            CrossfadeRegion cf = crossfades[i];
            if (cf.TimelineEnd <= winStart || cf.TimelineStart >= winEnd) continue;
            if (clip.Id == cf.OutgoingClip.Id || clip.LinkedClipId == cf.OutgoingClip.Id ||
                clip.Id == cf.IncomingClip.Id || clip.LinkedClipId == cf.IncomingClip.Id)
            {
                return cf;
            }
        }
        return null;
    }

    private AudioTrackDecoderState? GetOrPositionAudioDecoderLocked(Clip clip, MediaItem media, long targetTimelineSample, int sampleRate)
    {
        if (_audioDecoders.TryGetValue(clip.Id, out AudioTrackDecoderState? existing))
        {
            // If cursor jumped (not contiguous within 4 samples), seek cleanly!
            if (Math.Abs(existing.NextTimelineSample - targetTimelineSample) > 4)
            {
                long targetFlicks = Flicks.FromAudioSamples(targetTimelineSample, sampleRate);
                long sourceTime = Math.Max(0, clip.TimelineToSourceTime(targetFlicks));
                VideoFrame? f = existing.Decoder.SeekToSourceTime(sourceTime, _framePool);
                _framePool.Return(f);
                existing.NextTimelineSample = targetTimelineSample;
            }
            return existing;
        }

        try
        {
            var dec = new ClipDecoder(media.FilePath, 64, 36, false, _project.AudioSampleRate, _project.AudioChannels);
            long targetFlicks = Flicks.FromAudioSamples(targetTimelineSample, sampleRate);
            long sourceTime = Math.Max(0, clip.TimelineToSourceTime(targetFlicks));
            if (dec.HasAudio && sourceTime > 0)
            {
                VideoFrame? f = dec.SeekToSourceTime(sourceTime, _framePool);
                _framePool.Return(f);
            }
            var state = new AudioTrackDecoderState(clip.Id, dec, targetTimelineSample);
            _audioDecoders[clip.Id] = state;
            return state;
        }
        catch
        {
            return null;
        }
    }

    private void CleanupFinishedAudioDecodersLocked(long currentSample, int sampleRate)
    {
        if (_audioDecoders.Count <= 4) return;

        long cutoffFlicks = Flicks.FromAudioSamples(currentSample, sampleRate) - Flicks.PerSecond;
        var expired = new List<string>();
        foreach (var kv in _audioDecoders)
        {
            Clip? c = _project.FindClip(kv.Key);
            if (c is null || c.TimelineEnd < cutoffFlicks)
                expired.Add(kv.Key);
        }
        foreach (var id in expired)
        {
            if (_audioDecoders.Remove(id, out var st))
                st.Decoder.Dispose();
        }
    }

    // ---------------- HELPERS & CLEANUP ----------------

    private ClipDecoder? GetOrOpenScrubDecoder(Clip clip)
    {
        MediaItem? media = _project.FindMedia(clip.MediaId);
        if (media is null || media.IsMissing || !File.Exists(media.FilePath))
            return null;

        if (_scrubDecoders.TryGetValue(clip.Id, out CachedDecoderEntry? existing))
        {
            if (existing.FillAndCrop == clip.FillAndCrop &&
                string.Equals(existing.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                _scrubLru.Remove(clip.Id);
                _scrubLru.AddFirst(clip.Id);
                return existing.Decoder;
            }

            existing.Decoder.Dispose();
            _scrubDecoders.Remove(clip.Id);
            _scrubLru.Remove(clip.Id);
        }

        ClipDecoder? created = CreateClipDecoder(clip);
        if (created is null) return null;

        _scrubDecoders[clip.Id] = new CachedDecoderEntry(created, media.FilePath, clip.FillAndCrop);
        _scrubLru.AddFirst(clip.Id);

        while (_scrubLru.Count > MaxCachedScrubDecoders)
        {
            string oldestId = _scrubLru.Last!.Value;
            _scrubLru.RemoveLast();
            if (_scrubDecoders.Remove(oldestId, out CachedDecoderEntry? oldEntry))
                oldEntry.Decoder.Dispose();
        }

        return created;
    }

    private ClipDecoder? CreateClipDecoder(Clip clip)
    {
        MediaItem? media = _project.FindMedia(clip.MediaId);
        if (media is null || media.IsMissing || !File.Exists(media.FilePath))
            return null;

        return new ClipDecoder(
            media.FilePath,
            _renderWidth,
            _renderHeight,
            clip.FillAndCrop,
            _project.AudioSampleRate,
            _project.AudioChannels);
    }

    private VideoFrame MakeBlackFrame(long timelineFlicks)
    {
        VideoFrame f = _framePool.Rent();
        f.ClearBlack();
        f.PtsFlicks = timelineFlicks;
        f.TimelinePtsFlicks = timelineFlicks;
        f.DurationFlicks = _project.FrameRate.FlicksPerFrame;
        return f;
    }

    private void DisposeNextVideoPreRoll()
    {
        if (_nextVideoPreRoll is null) return;
        _nextVideoPreRoll.CancelAndDispose(_framePool);
        _nextVideoPreRoll = null;
    }

    private void DisposeActiveAndNextVideo()
    {
        DisposeNextVideoPreRoll();
        _activeVideo?.Dispose(_framePool);
        _activeVideo = null;
        _videoPlaybackInitialized = false;
    }

    private void DisposeVideoState()
    {
        DisposeActiveAndNextVideo();
        foreach (var entry in _scrubDecoders.Values)
            entry.Decoder.Dispose();
        _scrubDecoders.Clear();
        _scrubLru.Clear();
        _frameCache.Clear();
        _frameCacheLru.Clear();
    }

    private void DisposeAudioState()
    {
        foreach (var st in _audioDecoders.Values)
            st.Decoder.Dispose();
        _audioDecoders.Clear();
    }

    public void Dispose()
    {
        lock (_videoLock)
        lock (_audioLock)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeVideoState();
            DisposeAudioState();
        }
    }

    private sealed record CachedDecoderEntry(ClipDecoder Decoder, string FilePath, bool FillAndCrop);
    private sealed record CachedFrameEntry(byte[] Pixels, long PtsFlicks, long TimelinePtsFlicks, long DurationFlicks);

    private sealed class AudioTrackDecoderState(string clipId, ClipDecoder decoder, long nextTimelineSample)
    {
        public string ClipId { get; } = clipId;
        public ClipDecoder Decoder { get; } = decoder;
        public long NextTimelineSample { get; set; } = nextTimelineSample;
    }

    private sealed class VideoClipSlot(Clip clip, ClipDecoder decoder, VideoFrame? preRolledFrame)
    {
        public Clip Clip { get; } = clip;
        public ClipDecoder Decoder { get; } = decoder;
        public VideoFrame? PreRolledFrame { get; set; } = preRolledFrame;

        public void Dispose(VideoFramePool pool)
        {
            if (PreRolledFrame is not null)
            {
                pool.Return(PreRolledFrame);
                PreRolledFrame = null;
            }
            Decoder.Dispose();
        }
    }

    private sealed class PreRollState(Clip clip, Task<VideoClipSlot?> task, CancellationTokenSource cts)
    {
        public Clip Clip { get; } = clip;

        public VideoClipSlot? AwaitReady()
        {
            try { return task.GetAwaiter().GetResult(); }
            catch { return null; }
        }

        public void CancelAndDispose(VideoFramePool pool)
        {
            cts.Cancel();
            task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result is not null)
                    t.Result.Dispose(pool);
            }, TaskScheduler.Default);
            cts.Dispose();
        }
    }
}

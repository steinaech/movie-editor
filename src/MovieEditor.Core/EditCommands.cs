namespace MovieEditor.Core;

/// <summary>
/// Pure-C# editing operations and undoable commands implementing every rule in HANDOFF.md.
/// Every command snapshots only the affected clips/properties so Undo and Redo are exact and fast.
/// </summary>
public static class TimelineEditRules
{
    public const long MinClipDurationFrames = 1;

    /// <summary>
    /// Adds a media item onto the timeline (creating Video + linked Audio if it has both,
    /// or Music clip for audio-only files).
    /// </summary>
    public static AddClipCommand CreateAddMediaToTimelineCommand(
        Project project,
        MediaItem media,
        TrackKind? preferredTrack = null,
        long? timelineStart = null)
    {
        TrackKind targetTrack = preferredTrack ?? (media.HasVideo ? TrackKind.Video : TrackKind.Music);
        long rawDur = media.IsStillImage
            ? Project.DefaultStillImageDuration
            : Math.Max(project.FrameRate.FlicksPerFrame, media.DurationFlicks);
        long dur = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(rawDur));

        long start;
        if (timelineStart.HasValue)
        {
            start = Math.Max(0, project.FrameRate.SnapToFrame(timelineStart.Value));
        }
        else
        {
            var existing = project.GetClipsOnTrack(targetTrack);
            start = existing.Count == 0 ? 0 : existing.Max(c => c.TimelineEnd);
        }

        string mainId = $"clip-{Guid.NewGuid():N}";
        var clipsToAdd = new List<Clip>();

        if (targetTrack == TrackKind.Video)
        {
            string? audioId = media.HasAudio ? $"clip-{Guid.NewGuid():N}" : null;
            var videoClip = new Clip
            {
                Id = mainId,
                MediaId = media.Id,
                Track = TrackKind.Video,
                TimelineStart = start,
                Duration = dur,
                SourceStart = 0,
                LinkedClipId = audioId,
                Volume = 1.0
            };
            clipsToAdd.Add(videoClip);

            if (audioId is not null)
            {
                clipsToAdd.Add(new Clip
                {
                    Id = audioId,
                    MediaId = media.Id,
                    Track = TrackKind.Audio,
                    TimelineStart = start,
                    Duration = dur,
                    SourceStart = 0,
                    LinkedClipId = mainId,
                    Volume = 1.0
                });
            }
        }
        else
        {
            clipsToAdd.Add(new Clip
            {
                Id = mainId,
                MediaId = media.Id,
                Track = targetTrack,
                TimelineStart = start,
                Duration = dur,
                SourceStart = 0,
                Volume = 1.0
            });
        }

        return new AddClipCommand($"Add {media.DisplayName}", clipsToAdd);
    }

    /// <summary>
    /// Computes the clamped new (timelineStart, sourceStart, duration) for trimming the start edge of a clip.
    /// Respects: min 1 frame, sourceStart >= 0, timelineStart >= 0, and (for non-ripple) previous neighbor clip.
    /// </summary>
    public static (long TimelineStart, long SourceStart, long Duration) ComputeTrimStart(
        Project project,
        Clip clip,
        long requestedTimelineStart,
        bool ripple)
    {
        long minDur = project.FrameRate.FlicksPerFrame * MinClipDurationFrames;
        long snappedStart = Math.Max(0, project.FrameRate.SnapToFrame(requestedTimelineStart));
        long origEnd = clip.TimelineEnd;

        // Clamp against clip end (cannot shrink below 1 frame)
        if (snappedStart > origEnd - minDur)
            snappedStart = origEnd - minDur;

        long delta = snappedStart - clip.TimelineStart;

        // Clamp against sourceStart >= 0 (still images, titles & effects have unlimited leading source)
        MediaItem? media = project.FindMedia(clip.MediaId);
        bool unlimitedSource = clip.Track is TrackKind.Title or TrackKind.Effect || (media?.IsStillImage == true);
        if (!unlimitedSource && clip.SourceStart + delta < 0)
        {
            delta = -clip.SourceStart;
            snappedStart = clip.TimelineStart + delta;
        }

        // Clamp against previous neighbor on the same track (when lengthening left)
        if (!ripple && delta < 0)
        {
            long prevEnd = FindPreviousNeighborEnd(project, clip);
            if (snappedStart < prevEnd)
            {
                snappedStart = prevEnd;
                delta = snappedStart - clip.TimelineStart;
            }
        }

        long newSourceStart = unlimitedSource ? 0 : clip.SourceStart + delta;
        long newDuration = origEnd - snappedStart;
        return (snappedStart, newSourceStart, newDuration);
    }

    /// <summary>
    /// Computes the clamped new duration for trimming the end edge of a clip (or setting exact length).
    /// Respects: min 1 frame, sourceStart + duration <= media duration, and (for non-ripple) next neighbor clip.
    /// </summary>
    public static long ComputeTrimEnd(
        Project project,
        Clip clip,
        long requestedDuration,
        bool ripple)
    {
        long minDur = project.FrameRate.FlicksPerFrame * MinClipDurationFrames;
        long snappedDur = Math.Max(minDur, project.FrameRate.SnapToFrame(requestedDuration));

        MediaItem? media = project.FindMedia(clip.MediaId);
        bool unlimitedSource = clip.Track is TrackKind.Title or TrackKind.Effect || (media?.IsStillImage == true);
        if (!unlimitedSource && media is not null && media.DurationFlicks > 0)
        {
            long maxSourceDur = Math.Max(minDur, media.DurationFlicks - clip.SourceStart);
            if (snappedDur > maxSourceDur)
                snappedDur = project.FrameRate.SnapToFrame(maxSourceDur);
            if (snappedDur < minDur) snappedDur = minDur;
        }

        // Non-ripple trim stops at next neighbor clip on the same track
        if (!ripple)
        {
            long? nextStart = FindNextNeighborStart(project, clip);
            if (nextStart.HasValue && clip.TimelineStart + snappedDur > nextStart.Value)
            {
                snappedDur = Math.Max(minDur, nextStart.Value - clip.TimelineStart);
            }
        }

        return snappedDur;
    }

    /// <summary>
    /// Computes the clamped new sourceStart for a slip edit.
    /// Slip NEVER changes timelineStart or duration — ONLY sourceStart!
    /// </summary>
    public static long ComputeSlip(Project project, Clip clip, long requestedSourceStart)
    {
        if (!project.CanSlipClip(clip, out long maxSourceStart))
            return clip.SourceStart;

        return Math.Clamp(requestedSourceStart, 0, maxSourceStart);
    }

    /// <summary>
    /// Finds candidate snap edges (0, playhead, all other clip starts & ends) and snaps timelineStart if within threshold.
    /// </summary>
    public static (long SnappedStart, long? SnapGuideFlicks) SnapMovePosition(
        Project project,
        Clip movingClip,
        long rawStart,
        long playheadFlicks,
        long snapThresholdFlicks,
        bool snappingEnabled)
    {
        long start = Math.Max(0, rawStart);
        if (!snappingEnabled)
            return (project.FrameRate.SnapToFrame(start), null);

        var targets = new List<long> { 0, playheadFlicks };
        foreach (var other in project.Clips)
        {
            if (other.Id == movingClip.Id || other.Id == movingClip.LinkedClipId)
                continue;
            targets.Add(other.TimelineStart);
            targets.Add(other.TimelineEnd);
        }

        long bestDist = snapThresholdFlicks + 1;
        long bestStart = start;
        long? guide = null;

        long rawEnd = start + movingClip.Duration;
        foreach (long t in targets)
        {
            long distStart = Math.Abs(start - t);
            if (distStart < bestDist)
            {
                bestDist = distStart;
                bestStart = t;
                guide = t;
            }

            long distEnd = Math.Abs(rawEnd - t);
            if (distEnd < bestDist && t >= movingClip.Duration)
            {
                bestDist = distEnd;
                bestStart = t - movingClip.Duration;
                guide = t;
            }
        }

        return (Math.Max(0, project.FrameRate.SnapToFrame(bestStart)), guide);
    }

    /// <summary>
    /// Validates and clamps crossfade overlap when moving a video clip so it doesn't completely swallow a neighbor.
    /// </summary>
    public static long ClampMoveForValidOverlap(Project project, Clip movingClip, long proposedStart)
    {
        long start = Math.Max(0, project.FrameRate.SnapToFrame(proposedStart));
        if (movingClip.Track != TrackKind.Video) return start;

        long minRemaining = project.FrameRate.FlicksPerFrame * 2;
        foreach (var other in project.GetVideoClipsOrdered())
        {
            if (other.Id == movingClip.Id) continue;

            // Check if movingClip overlaps 'other'
            long proposedEnd = start + movingClip.Duration;
            if (start < other.TimelineEnd && proposedEnd > other.TimelineStart)
            {
                // Max crossfade overlap is min(movingClip, other) minus 2 frames so neither clip is swallowed
                long maxOverlap = Math.Max(0, Math.Min(movingClip.Duration, other.Duration) - minRemaining);

                if (start >= other.TimelineStart)
                {
                    // Moving clip is the incoming (right) clip overlapping the tail of 'other'
                    long minAllowedStart = other.TimelineEnd - maxOverlap;
                    if (start < minAllowedStart)
                        start = Math.Max(other.TimelineStart + minRemaining, minAllowedStart);
                }
                else
                {
                    // Moving clip is the outgoing (left) clip overlapping the head of 'other'
                    long maxAllowedEnd = other.TimelineStart + maxOverlap;
                    if (proposedEnd > maxAllowedEnd)
                        start = Math.Max(0, maxAllowedEnd - movingClip.Duration);
                }
            }
        }

        return Math.Max(0, project.FrameRate.SnapToFrame(start));
    }

    private static long FindPreviousNeighborEnd(Project project, Clip clip)
    {
        long best = 0;
        foreach (var other in project.Clips)
        {
            if (other.Track != clip.Track || other.Id == clip.Id) continue;
            if (other.TimelineEnd <= clip.TimelineStart && other.TimelineEnd > best)
                best = other.TimelineEnd;
        }
        return best;
    }

    private static long? FindNextNeighborStart(Project project, Clip clip)
    {
        long? best = null;
        foreach (var other in project.Clips)
        {
            if (other.Track != clip.Track || other.Id == clip.Id) continue;
            if (other.TimelineStart >= clip.TimelineEnd)
            {
                if (!best.HasValue || other.TimelineStart < best.Value)
                    best = other.TimelineStart;
            }
        }
        return best;
    }
}

/// <summary>
/// Snapshot-based project edit command: captures clip list state before & after so complex edits
/// (ripple trim, reorder, close all gaps, split, crossfade) are 100% atomic and undoable in 1 step.
/// </summary>
public abstract class SnapshotEditCommand : IEditCommand
{
    private List<Clip>? _before;
    private List<Clip>? _after;

    public abstract string Description { get; }

    public void Execute(Project project)
    {
        if (_after is not null)
        {
            RestoreClips(project, _after);
            return;
        }

        _before = CloneAll(project.Clips);
        Apply(project);
        _after = CloneAll(project.Clips);
    }

    public void Undo(Project project)
    {
        if (_before is not null)
            RestoreClips(project, _before);
    }

    protected abstract void Apply(Project project);

    private static List<Clip> CloneAll(List<Clip> clips) =>
        clips.Select(c => c.Clone()).ToList();

    private static void RestoreClips(Project project, List<Clip> snapshot)
    {
        project.Clips.Clear();
        foreach (var c in snapshot)
            project.Clips.Add(c.Clone());
    }

    /// <summary>
    /// Helper for "Closing up" rule from HANDOFF.md:
    /// Shifts video clips at/after pivot (and their linked audio) plus Title clips at/after pivot by deltaFlicks.
    /// Music clips NEVER move.
    /// </summary>
    protected static void ShiftLaterVideoAndTitles(Project project, long pivotFlicks, long deltaFlicks, HashSet<string>? excludeClipIds = null)
    {
        if (deltaFlicks == 0) return;

        var movedAudioIds = new HashSet<string>();
        foreach (var clip in project.Clips)
        {
            if (excludeClipIds is not null && excludeClipIds.Contains(clip.Id)) continue;

            if (clip.Track == TrackKind.Video && clip.TimelineStart >= pivotFlicks)
            {
                clip.TimelineStart = Math.Max(0, clip.TimelineStart + deltaFlicks);
                if (!string.IsNullOrEmpty(clip.LinkedClipId))
                    movedAudioIds.Add(clip.LinkedClipId);
            }
            else if (clip.Track is TrackKind.Title or TrackKind.Effect && clip.TimelineStart >= pivotFlicks)
            {
                clip.TimelineStart = Math.Max(0, clip.TimelineStart + deltaFlicks);
            }
        }

        foreach (var clip in project.Clips)
        {
            if (movedAudioIds.Contains(clip.Id) && (excludeClipIds is null || !excludeClipIds.Contains(clip.Id)))
            {
                clip.TimelineStart = Math.Max(0, clip.TimelineStart + deltaFlicks);
            }
        }
    }
}

public sealed class AddClipCommand(string description, IReadOnlyList<Clip> clipsToAdd) : SnapshotEditCommand
{
    public override string Description => description;
    public IReadOnlyList<string> AddedClipIds { get; } = clipsToAdd.Select(c => c.Id).ToList();

    protected override void Apply(Project project)
    {
        foreach (var c in clipsToAdd)
            project.Clips.Add(c.Clone());
    }
}

public sealed class TrimStartCommand(string clipId, long requestedTimelineStart, bool ripple) : SnapshotEditCommand
{
    public override string Description => ripple ? "Trim start and close up" : "Trim start";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        long origStart = clip.TimelineStart;
        var (newStart, newSourceStart, newDur) = TimelineEditRules.ComputeTrimStart(project, clip, requestedTimelineStart, ripple);
        long delta = newStart - origStart;
        if (delta == 0) return;

        Clip? linked = project.FindLinkedClip(clip);

        if (ripple && clip.Track == TrackKind.Video)
        {
            // Keep clip anchored at origStart, shift its sourceStart and shorten/lengthen duration,
            // and shift all later video clips + linked audio + titles by -delta so no gap opens!
            clip.SourceStart = newSourceStart;
            clip.Duration = newDur;
            if (linked is not null)
            {
                linked.SourceStart = newSourceStart;
                linked.Duration = newDur;
            }

            long pivot = origStart + (clip.Duration + delta); // original TimelineEnd
            var exclude = new HashSet<string> { clip.Id };
            if (linked is not null) exclude.Add(linked.Id);
            ShiftLaterVideoAndTitles(project, pivot, -delta, exclude);
        }
        else
        {
            clip.TimelineStart = newStart;
            clip.SourceStart = newSourceStart;
            clip.Duration = newDur;
            if (linked is not null)
            {
                linked.TimelineStart = newStart;
                linked.SourceStart = newSourceStart;
                linked.Duration = newDur;
            }
        }
    }
}

public sealed class TrimEndCommand(string clipId, long requestedDuration, bool ripple, string? customDescription = null) : SnapshotEditCommand
{
    public override string Description => customDescription ?? (ripple ? "Trim end and close up" : "Trim end");

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        long origEnd = clip.TimelineEnd;
        long origDur = clip.Duration;
        long newDur = TimelineEditRules.ComputeTrimEnd(project, clip, requestedDuration, ripple);
        long delta = newDur - origDur;
        if (delta == 0) return;

        clip.Duration = newDur;
        Clip? linked = project.FindLinkedClip(clip);
        if (linked is not null)
            linked.Duration = newDur;

        if (ripple && clip.Track == TrackKind.Video)
        {
            var exclude = new HashSet<string> { clip.Id };
            if (linked is not null) exclude.Add(linked.Id);
            ShiftLaterVideoAndTitles(project, origEnd, delta, exclude);
        }
    }
}

public sealed class SlipClipCommand(string clipId, long requestedSourceStart) : SnapshotEditCommand
{
    public override string Description => "Slip clip";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        long clamped = TimelineEditRules.ComputeSlip(project, clip, requestedSourceStart);
        clip.SourceStart = clamped;

        Clip? linked = project.FindLinkedClip(clip);
        if (linked is not null)
            linked.SourceStart = clamped;
    }
}

public sealed class SplitClipCommand(string clipId, long playheadFlicks) : SnapshotEditCommand
{
    public override string Description => "Split clip";
    public string? RightClipId { get; private set; }
    public bool DidSplit { get; private set; }

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        long cut = project.FrameRate.SnapToFrame(playheadFlicks);
        long minFrame = project.FrameRate.FlicksPerFrame;

        // Guard: splitting at very first frame or very last frame is a clean no-op
        if (cut <= clip.TimelineStart || cut >= clip.TimelineEnd)
            return;
        if (cut - clip.TimelineStart < minFrame || clip.TimelineEnd - cut < minFrame)
            return;

        long leftDur = cut - clip.TimelineStart;
        long rightDur = clip.Duration - leftDur;
        long rightSourceStart = clip.Track is TrackKind.Title or TrackKind.Effect ? 0 : clip.SourceStart + leftDur;

        string rightId = $"clip-{Guid.NewGuid():N}";
        RightClipId = rightId;

        Clip? linked = project.FindLinkedClip(clip);
        string? rightLinkedId = linked is not null ? $"clip-{Guid.NewGuid():N}" : null;

        clip.Duration = leftDur;

        var rightClip = clip.Clone();
        var newRight = new Clip
        {
            Id = rightId,
            MediaId = clip.MediaId,
            Track = clip.Track,
            TimelineStart = cut,
            Duration = rightDur,
            SourceStart = rightSourceStart,
            LinkedClipId = rightLinkedId,
            Volume = clip.Volume,
            Muted = clip.Muted,
            FadeInDuration = 0,
            FadeOutDuration = clip.FadeOutDuration,
            FillAndCrop = clip.FillAndCrop,
            TransitionIn = TransitionType.Crossfade,
            TransitionInConfig = null,
            Effects = [.. clip.Effects],
            Effect = clip.Effect?.Clone(),
            TargetVideoClipId = clip.TargetVideoClipId,
            Title = clip.Title?.Clone()
        };
        clip.FadeOutDuration = 0;
        project.Clips.Add(newRight);

        if (linked is not null && rightLinkedId is not null)
        {
            long linkedRightSourceStart = linked.SourceStart + leftDur;
            long linkedFadeOut = linked.FadeOutDuration;
            linked.Duration = leftDur;
            linked.FadeOutDuration = 0;

            project.Clips.Add(new Clip
            {
                Id = rightLinkedId,
                MediaId = linked.MediaId,
                Track = linked.Track,
                TimelineStart = cut,
                Duration = rightDur,
                SourceStart = linkedRightSourceStart,
                LinkedClipId = rightId,
                Volume = linked.Volume,
                Muted = linked.Muted,
                FadeInDuration = 0,
                FadeOutDuration = linkedFadeOut
            });
        }

        DidSplit = true;
    }
}

public sealed class DeleteClipCommand(string clipId, bool closeUp) : SnapshotEditCommand
{
    public override string Description => closeUp ? "Delete clip and close up" : "Delete clip";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        long removedEnd = clip.TimelineEnd;
        long removedDuration = clip.Duration;
        TrackKind track = clip.Track;

        Clip? linked = project.FindLinkedClip(clip);
        project.Clips.Remove(clip);
        if (linked is not null)
            project.Clips.Remove(linked);

        if (closeUp && track == TrackKind.Video)
        {
            ShiftLaterVideoAndTitles(project, removedEnd, -removedDuration);
        }
    }
}

public sealed class CloseGapCommand(long gapStartFlicks, long gapEndFlicks) : SnapshotEditCommand
{
    public override string Description => "Close gap";

    protected override void Apply(Project project)
    {
        long delta = gapEndFlicks - gapStartFlicks;
        if (delta <= 0) return;

        ShiftLaterVideoAndTitles(project, gapEndFlicks, -delta);
    }
}

public sealed class CloseAllGapsCommand : SnapshotEditCommand
{
    public override string Description => "Close all gaps";

    protected override void Apply(Project project)
    {
        // Close gaps from left to right; one command = one undo step!
        while (true)
        {
            var gaps = project.GetVideoGaps();
            if (gaps.Count == 0) break;

            TimelineGap first = gaps[0];
            ShiftLaterVideoAndTitles(project, first.EndFlicks, -first.DurationFlicks);
        }
    }
}

public sealed class MoveClipCommand(string clipId, long targetTimelineStart) : SnapshotEditCommand
{
    public override string Description => "Move clip";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        long origStart = clip.TimelineStart;
        long clamped = TimelineEditRules.ClampMoveForValidOverlap(project, clip, targetTimelineStart);
        long delta = clamped - origStart;
        if (delta == 0) return;

        clip.TimelineStart = clamped;
        Clip? linked = project.FindLinkedClip(clip);
        if (linked is not null)
            linked.TimelineStart = Math.Max(0, linked.TimelineStart + delta);

        // Keep any Effects-track clips still aligned with this Video clip moving with it
        // (e.g. when dragging Clip B onto Clip A to create a crossfade, Clip B's effect moves with Clip B!)
        if (clip.Track == TrackKind.Video)
        {
            long tol = project.FrameRate.FlicksPerFrame * 2;
            foreach (var fx in project.Clips)
            {
                if (fx.Track == TrackKind.Effect &&
                    fx.TargetVideoClipId == clip.Id &&
                    Math.Abs(fx.TimelineStart - origStart) <= tol)
                {
                    fx.TimelineStart = Math.Max(0, fx.TimelineStart + delta);
                }
            }
        }
        else if (clip.Track == TrackKind.Effect && !string.IsNullOrEmpty(clip.TargetVideoClipId))
        {
            // If user manually moved an effect clip away from its target video clip, re-bind or detach cleanly
            Clip? target = project.FindClip(clip.TargetVideoClipId);
            if (target is null || clip.TimelineEnd <= target.TimelineStart || clip.TimelineStart >= target.TimelineEnd)
                clip.TargetVideoClipId = null;
        }
    }
}

/// <summary>
/// Reorder rule from HANDOFF.md:
/// Drop a video clip on the join between two other video clips -> closes its old slot cleanly,
/// inserts it at the join, and moves later clips right (works in both directions with no gap left behind).
/// </summary>
public sealed class ReorderVideoClipCommand(string clipId, long joinTimelineFlicks) : SnapshotEditCommand
{
    public override string Description => "Reorder clip";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null || clip.Track != TrackKind.Video) return;

        Clip? linked = project.FindLinkedClip(clip);
        long origStart = clip.TimelineStart;
        long origEnd = clip.TimelineEnd;
        long dur = clip.Duration;
        long insertAt = Math.Max(0, project.FrameRate.SnapToFrame(joinTimelineFlicks));

        if (insertAt >= origStart && insertAt <= origEnd)
            return;

        var exclude = new HashSet<string> { clip.Id };
        if (linked is not null) exclude.Add(linked.Id);

        // 1. Close the space the clip is leaving behind
        ShiftLaterVideoAndTitles(project, origEnd, -dur, exclude);

        // If the target join was after the clip's old slot, adjust it by -dur
        if (insertAt > origEnd)
            insertAt = Math.Max(0, insertAt - dur);

        // 2. Open room at the target join for the moving clip
        ShiftLaterVideoAndTitles(project, insertAt, dur, exclude);

        // 3. Place moving clip (and linked audio) at insertAt
        clip.TimelineStart = insertAt;
        if (linked is not null)
            linked.TimelineStart = insertAt;
    }
}

public sealed class UnlinkAudioCommand(string clipId) : SnapshotEditCommand
{
    public override string Description => "Unlink audio";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        Clip? linked = project.FindLinkedClip(clip);
        clip.LinkedClipId = null;
        if (linked is not null)
            linked.LinkedClipId = null;
    }
}

public sealed class UpdateClipPropertiesCommand(
    string clipId,
    double? volume = null,
    bool? muted = null,
    long? fadeIn = null,
    long? fadeOut = null,
    bool? fillAndCrop = null,
    TitleStyle? title = null,
    EffectConfig? effect = null,
    string description = "Edit clip properties") : SnapshotEditCommand
{
    public override string Description => description;

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;

        Clip? linked = project.FindLinkedClip(clip);

        if (volume.HasValue)
        {
            double v = Math.Clamp(volume.Value, 0.0, 2.0);
            clip.Volume = v;
            if (linked is not null) linked.Volume = v;
        }
        if (muted.HasValue)
        {
            clip.Muted = muted.Value;
            if (linked is not null) linked.Muted = muted.Value;
        }
        if (fadeIn.HasValue)
        {
            long f = Math.Clamp(fadeIn.Value, 0, clip.Duration);
            clip.FadeInDuration = f;
            if (linked is not null) linked.FadeInDuration = f;
        }
        if (fadeOut.HasValue)
        {
            long f = Math.Clamp(fadeOut.Value, 0, clip.Duration);
            clip.FadeOutDuration = f;
            if (linked is not null) linked.FadeOutDuration = f;
        }
        if (fillAndCrop.HasValue)
        {
            clip.FillAndCrop = fillAndCrop.Value;
        }
        if (title is not null)
        {
            clip.Title = title.Clone();
        }
        if (effect is not null)
        {
            clip.Effect = effect.Clone();
        }
    }
}

public static class EffectTrackHelper
{
    public static AddClipCommand CreateAddEffectClip(
        Project project,
        VideoEffectKind kind,
        long timelineStart,
        long? duration = null,
        string? targetVideoClipId = null) =>
        CreateAddEffectClip(project, EffectCatalog.CreateDefault(kind), timelineStart, duration, targetVideoClipId);

    public static AddClipCommand CreateAddEffectClip(
        Project project,
        EffectConfig config,
        long timelineStart,
        long? duration = null,
        string? targetVideoClipId = null)
    {
        long snappedStart = Math.Max(0, project.FrameRate.SnapToFrame(timelineStart));
        long rawDur = duration ?? Project.DefaultEffectDuration;
        long snappedDur = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(rawDur));

        var clip = new Clip
        {
            Id = $"fx-{Guid.NewGuid():N}",
            MediaId = string.Empty,
            Track = TrackKind.Effect,
            TimelineStart = snappedStart,
            Duration = snappedDur,
            Effect = config.Clone(),
            TargetVideoClipId = targetVideoClipId
        };

        string label = !string.IsNullOrWhiteSpace(config.PresetName)
            ? config.PresetName!
            : AddClipEffectCommand.FormatEffectName(config.Kind);
        return new AddClipCommand($"Add effect: {label}", [clip]);
    }
}

/// <summary>
/// Sets the transition kind &amp; data-driven parameters on an incoming video clip (between it and its left neighbor).
/// If desiredOverlapFlicks is provided, cleanly adjusts the overlap by shifting the incoming clip and later clips.
/// </summary>
public sealed class SetTransitionCommand(
    string incomingClipId,
    TransitionType kind,
    long? desiredOverlapFlicks = null,
    TransitionConfig? config = null) : SnapshotEditCommand
{
    public override string Description => $"Set transition: {FormatTransitionName(kind)}";

    protected override void Apply(Project project)
    {
        Clip? incoming = project.FindClip(incomingClipId);
        if (incoming is null || incoming.Track != TrackKind.Video) return;

        incoming.TransitionIn = kind;
        incoming.TransitionInConfig = config is not null && config.Kind == kind
            ? config.Clone()
            : (incoming.TransitionInConfig is not null && incoming.TransitionInConfig.Kind == kind
                ? incoming.TransitionInConfig
                : TransitionCatalog.CreateDefault(kind));

        if (!desiredOverlapFlicks.HasValue) return;

        var videos = project.GetVideoClipsOrdered();
        int idx = videos.ToList().FindIndex(c => c.Id == incoming.Id);
        if (idx <= 0) return;

        Clip outgoing = videos[idx - 1];
        long minRemaining = project.FrameRate.FlicksPerFrame * 2;
        long maxOverlap = Math.Max(0, Math.Min(outgoing.Duration, incoming.Duration) - minRemaining);
        long targetOverlap = Math.Clamp(project.FrameRate.SnapToFrame(desiredOverlapFlicks.Value), 0, maxOverlap);

        long targetStart = Math.Max(0, outgoing.TimelineEnd - targetOverlap);
        long delta = targetStart - incoming.TimelineStart;
        if (delta == 0) return;

        // Shift incoming clip and all later video clips (plus linked audio, effects & titles) by delta; Music stays put!
        ShiftLaterVideoAndTitles(project, incoming.TimelineStart, delta);
    }

    public static string FormatTransitionName(TransitionType kind) => kind switch
    {
        TransitionType.Crossfade => "Crossfade",
        TransitionType.FadeThroughBlack => "Fade Through Black",
        TransitionType.WipeLeft => "Wipe Left",
        TransitionType.WipeDown => "Wipe Down",
        TransitionType.SlideLeft => "Slide",
        TransitionType.Dissolve => "Dissolve",
        TransitionType.PixelateTransition => "Pixelate Transition",
        TransitionType.Bars => "Bars",
        TransitionType.Checkerboard => "Checkerboard",
        TransitionType.SplitHorizontal => "Split, Horizontal",
        TransitionType.SplitVertical => "Split, Vertical",
        TransitionType.DiagonalWipe => "Diagonal, Down Right",
        TransitionType.DiagonalBoxOut => "Diagonal, Box Out",
        TransitionType.DiagonalCrossOut => "Diagonal, Cross Out",
        TransitionType.BowTie => "Bow Tie",
        TransitionType.FilledV => "Filled V",
        TransitionType.ZigZag => "Zig Zag",
        TransitionType.Inset => "Inset",
        TransitionType.Rectangle => "Rectangle",
        TransitionType.Diamond => "Diamond",
        TransitionType.Circle => "Circle",
        TransitionType.Eye => "Eye",
        TransitionType.Star => "Star",
        TransitionType.Heart => "Heart",
        TransitionType.Keyhole => "Keyhole",
        TransitionType.Wheel => "Wheel",
        TransitionType.Sweep => "Sweep",
        TransitionType.Fan => "Fan",
        TransitionType.ShrinkIn => "Shrink, In",
        TransitionType.Spin => "Spin",
        TransitionType.Flip => "Flip",
        TransitionType.Roll => "Roll",
        TransitionType.PageCurl => "Page Curl",
        TransitionType.Shatter => "Shatter",
        TransitionType.Whirlwind => "Whirlwind",
        _ => kind.ToString()
    };
}

public sealed class AddClipEffectCommand(string clipId, VideoEffectKind effect) : SnapshotEditCommand
{
    public override string Description => $"Add effect: {FormatEffectName(effect)}";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null || clip.Track != TrackKind.Video) return;
        if (!clip.Effects.Contains(effect))
            clip.Effects.Add(effect);
    }

    public static string FormatEffectName(VideoEffectKind effect) => effect switch
    {
        VideoEffectKind.Grayscale => "Grayscale",
        VideoEffectKind.Sepia => "Sepia Tone",
        VideoEffectKind.BrightnessUp => "Brightness, Increase",
        VideoEffectKind.BrightnessDown => "Brightness, Decrease",
        VideoEffectKind.ContrastUp => "Contrast, Increase",
        VideoEffectKind.SaturationUp => "Saturation, Increase",
        VideoEffectKind.Blur => "Blur",
        VideoEffectKind.FilmGrain => "Film Grain",
        VideoEffectKind.Vignette => "Vignette",
        VideoEffectKind.MirrorHorizontal => "Mirror",
        VideoEffectKind.FilmAge => "Film Age",
        VideoEffectKind.Pixelate => "Pixelate",
        VideoEffectKind.Posterize => "Posterize",
        VideoEffectKind.Threshold => "Threshold",
        VideoEffectKind.EdgeDetect => "Edge Detection",
        VideoEffectKind.Watercolor => "Watercolor",
        VideoEffectKind.Sharpen => "Sharpen",
        VideoEffectKind.HueCycle => "Hue Cycle",
        VideoEffectKind.Ripple => "3D Ripple",
        VideoEffectKind.Dream => "Dream",
        VideoEffectKind.FadeColor => "Fade In/Out",
        VideoEffectKind.Rotate => "Rotate / Spin",
        VideoEffectKind.PanZoom => "Pan & Zoom",
        VideoEffectKind.PopArt => "Pop Art",
        _ => effect.ToString()
    };
}

public sealed class RemoveClipEffectCommand(string clipId, VideoEffectKind effect) : SnapshotEditCommand
{
    public override string Description => $"Remove effect: {AddClipEffectCommand.FormatEffectName(effect)}";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;
        clip.Effects.Remove(effect);
    }
}

public sealed class ClearClipEffectsCommand(string clipId) : SnapshotEditCommand
{
    public override string Description => "Clear clip effects";

    protected override void Apply(Project project)
    {
        Clip? clip = project.FindClip(clipId);
        if (clip is null) return;
        clip.Effects.Clear();
        if (clip.Track == TrackKind.Video)
        {
            var trackEffects = project.GetEffectClipsForVideoClip(clip).Select(c => c.Id).ToHashSet();
            if (trackEffects.Count > 0)
                project.Clips.RemoveAll(c => trackEffects.Contains(c.Id));
        }
    }
}

/// <summary>
/// Removes an imported MediaItem from the project along with any timeline clips referencing it
/// (and any Effects-track clips targeting those video clips). Fully undoable in 1 step.
/// </summary>
public sealed class RemoveMediaItemCommand(string mediaId, string displayName) : IEditCommand
{
    private List<MediaItem>? _beforeMedia;
    private List<Clip>? _beforeClips;
    private List<MediaItem>? _afterMedia;
    private List<Clip>? _afterClips;

    public string Description => $"Remove media: {displayName}";

    public void Execute(Project project)
    {
        if (_afterMedia is not null && _afterClips is not null)
        {
            Restore(project, _afterMedia, _afterClips);
            return;
        }

        _beforeMedia = project.Media.Select(m => m.Clone()).ToList();
        _beforeClips = project.Clips.Select(c => c.Clone()).ToList();

        var removedVideoIds = project.Clips
            .Where(c => c.MediaId == mediaId && c.Track == TrackKind.Video)
            .Select(c => c.Id)
            .ToHashSet();

        project.Clips.RemoveAll(c =>
            c.MediaId == mediaId ||
            (c.Track == TrackKind.Effect && !string.IsNullOrEmpty(c.TargetVideoClipId) && removedVideoIds.Contains(c.TargetVideoClipId)));

        project.Media.RemoveAll(m => m.Id == mediaId);

        _afterMedia = project.Media.Select(m => m.Clone()).ToList();
        _afterClips = project.Clips.Select(c => c.Clone()).ToList();
    }

    public void Undo(Project project)
    {
        if (_beforeMedia is not null && _beforeClips is not null)
            Restore(project, _beforeMedia, _beforeClips);
    }

    private static void Restore(Project project, List<MediaItem> media, List<Clip> clips)
    {
        project.Media.Clear();
        foreach (var m in media) project.Media.Add(m.Clone());
        project.Clips.Clear();
        foreach (var c in clips) project.Clips.Add(c.Clone());
    }
}

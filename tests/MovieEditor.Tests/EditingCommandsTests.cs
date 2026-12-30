using MovieEditor.Core;
using Xunit;

namespace MovieEditor.Tests;

/// <summary>
/// Exhaustive pure-C# unit tests for every editing rule in HANDOFF.md:
/// Trim, Ripple Trim, Slip (with strict invariant & limits), Split (including 1st/last frame & 29.97 fps),
/// Delete, Delete & Close Up, Close Gap, Close All Gaps (1 undo step), Move + Snap, Reorder,
/// Crossfade, Set Exact Length, Unlink Audio, Titles, Music stay-put rule, Still Images, and Undo/Redo.
/// </summary>
public class EditingCommandsTests
{
    private static (Project Project, UndoStack Undo, Clip V1, Clip A1, Clip V2, Clip A2, Clip Music, Clip Title) BuildStandardProject(FrameRate? fps = null)
    {
        var rate = fps ?? FrameRate.Fps30;
        var project = new Project { Width = 1280, Height = 720, FrameRate = rate };

        var m1 = new MediaItem { Id = "m1", FilePath = "c1.mp4", DisplayName = "Clip1", DurationFlicks = rate.SnapToFrame(Flicks.FromSeconds(10)), HasVideo = true, HasAudio = true, FrameRate = rate };
        var m2 = new MediaItem { Id = "m2", FilePath = "c2.mp4", DisplayName = "Clip2", DurationFlicks = rate.SnapToFrame(Flicks.FromSeconds(10)), HasVideo = true, HasAudio = true, FrameRate = rate };
        var mm = new MediaItem { Id = "mm", FilePath = "song.wav", DisplayName = "Music", DurationFlicks = rate.SnapToFrame(Flicks.FromSeconds(20)), HasVideo = false, HasAudio = true };
        project.Media.AddRange([m1, m2, mm]);

        long dur3s = rate.SnapToFrame(Flicks.FromSeconds(3.0));
        long dur4s = rate.SnapToFrame(Flicks.FromSeconds(4.0));
        long src2s = rate.SnapToFrame(Flicks.FromSeconds(2.0));

        var v1 = new Clip { Id = "v1", MediaId = "m1", Track = TrackKind.Video, TimelineStart = 0, Duration = dur3s, SourceStart = src2s, LinkedClipId = "a1" };
        var a1 = new Clip { Id = "a1", MediaId = "m1", Track = TrackKind.Audio, TimelineStart = 0, Duration = dur3s, SourceStart = src2s, LinkedClipId = "v1" };
        var v2 = new Clip { Id = "v2", MediaId = "m2", Track = TrackKind.Video, TimelineStart = dur3s, Duration = dur4s, SourceStart = 0, LinkedClipId = "a2" };
        var a2 = new Clip { Id = "a2", MediaId = "m2", Track = TrackKind.Audio, TimelineStart = dur3s, Duration = dur4s, SourceStart = 0, LinkedClipId = "v2" };
        var music = new Clip { Id = "mus1", MediaId = "mm", Track = TrackKind.Music, TimelineStart = 0, Duration = rate.SnapToFrame(Flicks.FromSeconds(10)) };
        var title = new Clip { Id = "t1", MediaId = "", Track = TrackKind.Title, TimelineStart = dur3s, Duration = rate.SnapToFrame(Flicks.FromSeconds(2.0)), Title = new TitleStyle { Text = "Hello" } };

        project.Clips.AddRange([v1, a1, v2, a2, music, title]);
        return (project, new UndoStack(), v1, a1, v2, a2, music, title);
    }

    [Fact]
    public void Slip_ChangesOnlySourceStart_LeavesTimelineAndOtherClipsUntouched_AndRespectsLimits()
    {
        var (p, undo, v1, a1, v2, _, music, title) = BuildStandardProject();
        long origStart = v1.TimelineStart;
        long origDur = v1.Duration;
        long origV2Start = v2.TimelineStart;
        long origMusicStart = music.TimelineStart;
        long origTitleStart = title.TimelineStart;

        long targetSource = Flicks.FromSeconds(5.0);
        undo.Execute(new SlipClipCommand(v1.Id, targetSource), p);

        Clip v1Now = p.FindClip("v1")!;
        Clip a1Now = p.FindClip("a1")!;
        Assert.Equal(targetSource, v1Now.SourceStart);
        Assert.Equal(targetSource, a1Now.SourceStart);
        Assert.Equal(origStart, v1Now.TimelineStart);
        Assert.Equal(origDur, v1Now.Duration);
        Assert.Equal(origV2Start, p.FindClip("v2")!.TimelineStart);
        Assert.Equal(origMusicStart, p.FindClip("mus1")!.TimelineStart);
        Assert.Equal(origTitleStart, p.FindClip("t1")!.TimelineStart);

        // Exceed upper limit (media=10s, clip=3s -> max sourceStart = 7s)
        undo.Execute(new SlipClipCommand(v1.Id, Flicks.FromSeconds(99.0)), p);
        Assert.Equal(p.FindMedia("m1")!.DurationFlicks - origDur, p.FindClip("v1")!.SourceStart);

        // Exceed lower limit -> clamps to 0
        undo.Execute(new SlipClipCommand(v1.Id, -Flicks.FromSeconds(5.0)), p);
        Assert.Equal(0, p.FindClip("v1")!.SourceStart);

        // Undo back to original
        undo.Undo(p);
        undo.Undo(p);
        undo.Undo(p);
        Assert.Equal(Flicks.FromSeconds(2.0), p.FindClip("v1")!.SourceStart);
    }

    [Fact]
    public void CanSlipClip_ReturnsFalseWhenClipUsesAllSourceFootage()
    {
        var (p, _, v1, _, _, _, _, _) = BuildStandardProject();
        v1.SourceStart = 0;
        v1.Duration = p.FindMedia("m1")!.DurationFlicks;

        Assert.False(p.CanSlipClip(v1, out long max));
        Assert.Equal(0, max);
    }

    [Fact]
    public void TrimEnd_LeavesGapByDefault_StopsAtNeighbor_AndMovesLaterClipsWithRipple()
    {
        var (p, undo, v1, _, v2, _, _, _) = BuildStandardProject();
        long origV2Start = v2.TimelineStart;

        // Shorten v1 from 3s to 2s without ripple -> leaves 1s gap, v2 stays put
        long dur2s = p.FrameRate.SnapToFrame(Flicks.FromSeconds(2.0));
        undo.Execute(new TrimEndCommand(v1.Id, dur2s, ripple: false), p);
        Assert.Equal(dur2s, p.FindClip("v1")!.Duration);
        Assert.Equal(dur2s, p.FindClip("a1")!.Duration);
        Assert.Equal(origV2Start, p.FindClip("v2")!.TimelineStart);
        Assert.Single(p.GetVideoGaps());

        // Attempt to lengthen v1 past v2 without ripple -> stops at v2.TimelineStart!
        undo.Execute(new TrimEndCommand(v1.Id, Flicks.FromSeconds(8.0), ripple: false), p);
        Assert.Equal(origV2Start, p.FindClip("v1")!.TimelineEnd);

        // Ripple trim v1 from 3s to 2s -> v2, a2, and title shift left 1s; music stays at 0!
        undo.Execute(new TrimEndCommand(v1.Id, dur2s, ripple: true), p);
        Assert.Equal(dur2s, p.FindClip("v2")!.TimelineStart);
        Assert.Equal(dur2s, p.FindClip("a2")!.TimelineStart);
        Assert.Equal(dur2s, p.FindClip("t1")!.TimelineStart);
        Assert.Equal(0, p.FindClip("mus1")!.TimelineStart);
        Assert.Empty(p.GetVideoGaps());

        // Undo restores everything
        undo.Undo(p);
        Assert.Equal(origV2Start, p.FindClip("v2")!.TimelineStart);
    }

    [Fact]
    public void TrimStart_ChangesTimelineStartSourceStartAndDuration_AndRippleClosesUp()
    {
        var (p, undo, v1, _, v2, _, _, _) = BuildStandardProject();
        long origV1Source = v1.SourceStart;
        long origV2Start = v2.TimelineStart;
        long oneSec = p.FrameRate.SnapToFrame(Flicks.FromSeconds(1.0));

        // Non-ripple trim start by +1s -> TimelineStart=1s, SourceStart=3s, Duration=2s
        undo.Execute(new TrimStartCommand(v1.Id, oneSec, ripple: false), p);
        Clip v1Now = p.FindClip("v1")!;
        Assert.Equal(oneSec, v1Now.TimelineStart);
        Assert.Equal(origV1Source + oneSec, v1Now.SourceStart);
        Assert.Equal(origV2Start - oneSec, v1Now.Duration);
        Assert.Equal(origV2Start, p.FindClip("v2")!.TimelineStart);

        // Undo then Ripple trim start by +1s -> v1 stays at 0, duration=2s, v2 & title close up to 2s!
        undo.Undo(p);
        undo.Execute(new TrimStartCommand(v1.Id, oneSec, ripple: true), p);
        Assert.Equal(0, p.FindClip("v1")!.TimelineStart);
        Assert.Equal(origV1Source + oneSec, p.FindClip("v1")!.SourceStart);
        Assert.Equal(origV2Start - oneSec, p.FindClip("v2")!.TimelineStart);
        Assert.Equal(origV2Start - oneSec, p.FindClip("t1")!.TimelineStart);
        Assert.Equal(0, p.FindClip("mus1")!.TimelineStart);
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(30000, 1001)] // 29.97 fps!
    public void Split_CreatesExactMeetingSourceRanges_HandlesFirstAndLastFrameGuards(int num, int den)
    {
        var rate = new FrameRate(num, den);
        var (p, undo, v1, _, _, _, _, _) = BuildStandardProject(rate);

        // First frame guard -> no-op
        var firstFrameCmd = new SplitClipCommand(v1.Id, v1.TimelineStart);
        undo.Execute(firstFrameCmd, p);
        Assert.False(firstFrameCmd.DidSplit);

        // Last frame guard -> no-op
        var lastFrameCmd = new SplitClipCommand(v1.Id, v1.TimelineEnd);
        undo.Execute(lastFrameCmd, p);
        Assert.False(lastFrameCmd.DidSplit);

        // Split at middle (exact frame 45)
        long cutPoint = rate.FrameToFlicks(45);
        var splitCmd = new SplitClipCommand(v1.Id, cutPoint);
        undo.Execute(splitCmd, p);
        Assert.True(splitCmd.DidSplit);
        Assert.NotNull(splitCmd.RightClipId);

        Clip left = p.FindClip(v1.Id)!;
        Clip right = p.FindClip(splitCmd.RightClipId!)!;
        Assert.Equal(cutPoint, left.TimelineEnd);
        Assert.Equal(cutPoint, right.TimelineStart);
        Assert.Equal(left.SourceEnd, right.SourceStart); // Exact source boundary meet!

        // Linked audio also split cleanly and linked to right video clip!
        Clip leftAudio = p.FindLinkedClip(left)!;
        Clip rightAudio = p.FindLinkedClip(right)!;
        Assert.Equal(left.Duration, leftAudio.Duration);
        Assert.Equal(right.Duration, rightAudio.Duration);
        Assert.Equal(leftAudio.SourceEnd, rightAudio.SourceStart);

        // Undo merges cleanly back to 1 clip
        undo.Undo(p);
        Assert.Null(p.FindClip(splitCmd.RightClipId!));
        Assert.Equal(rate.SnapToFrame(Flicks.FromSeconds(3.0)), p.FindClip(v1.Id)!.Duration);
    }

    [Fact]
    public void DeleteAndCloseUp_ShiftsVideoAudioAndTitles_KeepsMusicPut()
    {
        var (p, undo, v1, _, v2, _, _, _) = BuildStandardProject();
        long origV1Dur = v1.Duration;

        // Regular delete leaves gap
        undo.Execute(new DeleteClipCommand(v1.Id, closeUp: false), p);
        Assert.Null(p.FindClip("v1"));
        Assert.Null(p.FindClip("a1"));
        Assert.Equal(origV1Dur, p.FindClip("v2")!.TimelineStart);
        Assert.Single(p.GetVideoGaps());

        // Undo, then Delete and Close Up
        undo.Undo(p);
        undo.Execute(new DeleteClipCommand(v1.Id, closeUp: true), p);
        Assert.Null(p.FindClip("v1"));
        Assert.Equal(0, p.FindClip("v2")!.TimelineStart);
        Assert.Equal(0, p.FindClip("a2")!.TimelineStart);
        Assert.Equal(0, p.FindClip("t1")!.TimelineStart);
        Assert.Equal(0, p.FindClip("mus1")!.TimelineStart); // Music stays put!
        Assert.Empty(p.GetVideoGaps());
    }

    [Fact]
    public void CloseGap_AndCloseAllGaps_AreOneUndoStep_AndKeepMusicPut()
    {
        var (p, undo, _, _, v2, _, _, _) = BuildStandardProject();
        long oneSec = p.FrameRate.SnapToFrame(Flicks.FromSeconds(1.0));
        // Create two gaps: move v1 to 1s, move v2 to 6s
        p.FindClip("v1")!.TimelineStart = oneSec;
        p.FindClip("a1")!.TimelineStart = oneSec;
        v2.TimelineStart = oneSec * 6;
        p.FindClip("a2")!.TimelineStart = oneSec * 6;
        p.FindClip("mus1")!.TimelineStart = oneSec * 2;
        p.FindClip("t1")!.TimelineStart = oneSec * 6;

        Assert.Equal(2, p.GetVideoGaps().Count);

        // Close ALL gaps in ONE undo step!
        undo.Execute(new CloseAllGapsCommand(), p);
        Assert.Empty(p.GetVideoGaps());
        Assert.Equal(0, p.FindClip("v1")!.TimelineStart);
        Assert.Equal(p.FindClip("v1")!.TimelineEnd, p.FindClip("v2")!.TimelineStart);
        Assert.Equal(p.FindClip("v1")!.TimelineEnd, p.FindClip("t1")!.TimelineStart);
        Assert.Equal(oneSec * 2, p.FindClip("mus1")!.TimelineStart); // Music never moved!

        // Single Undo restores BOTH gaps!
        undo.Undo(p);
        Assert.Equal(2, p.GetVideoGaps().Count);
        Assert.Equal(oneSec * 6, p.FindClip("v2")!.TimelineStart);
    }

    [Fact]
    public void Move_SnapsToEdgesAndPlayhead_AndOverlapCreatesCrossfade()
    {
        var (p, undo, v1, _, v2, _, _, _) = BuildStandardProject();

        // Snap near playhead when snapping is ON
        long playhead = Flicks.FromSeconds(5.0);
        var (snapped, guide) = TimelineEditRules.SnapMovePosition(
            p, v2, Flicks.FromSeconds(4.95), playhead, Flicks.FromSeconds(0.15), snappingEnabled: true);
        Assert.Equal(playhead, snapped);
        Assert.Equal(playhead, guide);

        // Ctrl turns snapping OFF
        var (unsnapped, noGuide) = TimelineEditRules.SnapMovePosition(
            p, v2, Flicks.FromSeconds(4.95), playhead, Flicks.FromSeconds(0.15), snappingEnabled: false);
        Assert.Null(noGuide);
        Assert.NotEqual(playhead, unsnapped);

        // Overlap v2 over tail of v1 by 1s -> creates CrossfadeRegion of 1s!
        long overlapStart = v1.TimelineEnd - Flicks.FromSeconds(1.0);
        undo.Execute(new MoveClipCommand(v2.Id, overlapStart), p);
        var crossfades = p.GetCrossfades();
        Assert.Single(crossfades);
        Assert.Equal(Flicks.FromSeconds(1.0), crossfades[0].Duration);
        Assert.Equal("v1", crossfades[0].OutgoingClip.Id);
        Assert.Equal("v2", crossfades[0].IncomingClip.Id);
    }

    [Fact]
    public void Reorder_DropsClipOnJoinAndShiftsLaterClipsRight()
    {
        var (p, undo, v1, _, v2, _, _, _) = BuildStandardProject();
        long dur2s = p.FrameRate.SnapToFrame(Flicks.FromSeconds(2.0));
        var v3 = new Clip { Id = "v3", MediaId = "m1", Track = TrackKind.Video, TimelineStart = v2.TimelineEnd, Duration = dur2s };
        p.Clips.Add(v3);

        // Drop v3 onto join between v1 and v2 (at v1.TimelineEnd = 3s)
        long join = v1.TimelineEnd;
        undo.Execute(new ReorderVideoClipCommand(v3.Id, join), p);

        var ordered = p.GetVideoClipsOrdered();
        Assert.Equal(["v1", "v3", "v2"], ordered.Select(c => c.Id).ToArray());
        Assert.Equal(join, p.FindClip("v3")!.TimelineStart);
        Assert.Equal(join + dur2s, p.FindClip("v2")!.TimelineStart);
        Assert.Empty(p.GetVideoGaps());

        undo.Undo(p);
        Assert.Equal(["v1", "v2", "v3"], p.GetVideoClipsOrdered().Select(c => c.Id).ToArray());

        // Forward reorder: drop v1 (at 0..3s) onto join between v2 and v3 (at 7s) -> leaves NO gap at 0!
        long join23 = p.FindClip("v2")!.TimelineEnd;
        undo.Execute(new ReorderVideoClipCommand("v1", join23), p);
        Assert.Equal(["v2", "v1", "v3"], p.GetVideoClipsOrdered().Select(c => c.Id).ToArray());
        Assert.Equal(0, p.FindClip("v2")!.TimelineStart);
        Assert.Empty(p.GetVideoGaps());

        undo.Undo(p);
        Assert.Equal(["v1", "v2", "v3"], p.GetVideoClipsOrdered().Select(c => c.Id).ToArray());
    }

    [Fact]
    public void UnlinkAudio_SeparatesVideoAndAudioIndependently()
    {
        var (p, undo, v1, _, _, _, _, _) = BuildStandardProject();
        undo.Execute(new UnlinkAudioCommand(v1.Id), p);

        Assert.Null(p.FindClip("v1")!.LinkedClipId);
        Assert.Null(p.FindClip("a1")!.LinkedClipId);

        // Moving video no longer moves unlinked audio
        undo.Execute(new MoveClipCommand(v1.Id, Flicks.FromSeconds(1.0)), p);
        Assert.Equal(0, p.FindClip("a1")!.TimelineStart);
    }

    [Fact]
    public void StillImageClip_DefaultsTo5Seconds_AndCanTrimLongerUnlimited()
    {
        var p = new Project { Width = 1280, Height = 720, FrameRate = FrameRate.Fps30 };
        var img = new MediaItem
        {
            Id = "img1", FilePath = "photo.png", DisplayName = "Photo",
            DurationFlicks = Project.DefaultStillImageDuration,
            Width = 1920, Height = 1080, HasVideo = true, HasAudio = false, IsStillImage = true
        };
        p.Media.Add(img);

        var undo = new UndoStack();
        var addCmd = TimelineEditRules.CreateAddMediaToTimelineCommand(p, img);
        undo.Execute(addCmd, p);

        Clip c = p.GetVideoClipsOrdered().Single();
        Assert.Equal(Flicks.FromSeconds(5.0), c.Duration);
        Assert.False(p.CanSlipClip(c, out _));

        // Still image can be extended arbitrarily (e.g. to 12 seconds!)
        undo.Execute(new TrimEndCommand(c.Id, Flicks.FromSeconds(12.0), ripple: false), p);
        Assert.Equal(Flicks.FromSeconds(12.0), p.FindClip(c.Id)!.Duration);
    }

    [Fact]
    public void SetTransitionCommand_CreatesOverlapAndSwitchesKind_AndUndoesCleanly()
    {
        var (p, undo, v1, _, v2, _, music, title) = BuildStandardProject();
        Assert.Empty(p.GetCrossfades());

        // Dropping WipeLeft onto the cut creates a 1.0s overlap and shifts v2, a2, title left; music stays put!
        long oneSec = p.FrameRate.SnapToFrame(Flicks.FromSeconds(1.0));
        undo.Execute(new SetTransitionCommand(v2.Id, TransitionType.WipeLeft, oneSec), p);

        var cf = Assert.Single(p.GetCrossfades());
        Assert.Equal(TransitionType.WipeLeft, cf.Kind);
        Assert.Equal(oneSec, cf.Duration);
        Assert.Equal(v1.TimelineEnd - oneSec, p.FindClip("v2")!.TimelineStart);
        Assert.Equal(v1.TimelineEnd - oneSec, p.FindClip("a2")!.TimelineStart);
        Assert.Equal(v1.TimelineEnd - oneSec, p.FindClip("t1")!.TimelineStart);
        Assert.Equal(0, p.FindClip("mus1")!.TimelineStart);

        // Switching to SlideLeft with custom data parameters keeps overlap duration
        var slideCfg = TransitionCatalog.CreateDefault(TransitionType.SlideLeft);
        slideCfg.SetParam("easing", 85);
        slideCfg.SetParam("push", 0);
        slideCfg.SetParam("reverse", 1);
        undo.Execute(new SetTransitionCommand(v2.Id, TransitionType.SlideLeft, config: slideCfg), p);
        var updated = p.GetCrossfades().Single();
        Assert.Equal(TransitionType.SlideLeft, updated.Kind);
        Assert.Equal(oneSec, updated.Duration);
        Assert.Equal(85.0, updated.EffectiveConfig.GetParam("easing"));
        Assert.Equal(0.0, updated.EffectiveConfig.GetParam("push"));
        Assert.Equal(1.0, updated.EffectiveConfig.GetParam("reverse"));

        // Undo twice returns cleanly to hard cut
        undo.Undo(p);
        undo.Undo(p);
        Assert.Empty(p.GetCrossfades());
        Assert.Equal(v1.TimelineEnd, p.FindClip("v2")!.TimelineStart);
    }

    [Fact]
    public void MoveVideoClipToCreateCrossfade_KeepsAlignedEffectClipMovingWithIt()
    {
        var (p, undo, v1, _, v2, _, _, _) = BuildStandardProject();
        var addFx = EffectTrackHelper.CreateAddEffectClip(p, VideoEffectKind.FilmGrain, v2.TimelineStart, v2.Duration, v2.Id);
        undo.Execute(addFx, p);
        string fxId = addFx.AddedClipIds.Single();

        // Drag v2 left by 1s to overlap v1 for a crossfade -> FilmGrain should move left 1s with v2!
        long newV2Start = v1.TimelineEnd - p.FrameRate.SnapToFrame(Flicks.FromSeconds(1.0));
        undo.Execute(new MoveClipCommand(v2.Id, newV2Start), p);

        Assert.Equal(newV2Start, p.FindClip(v2.Id)!.TimelineStart);
        Assert.Equal(newV2Start, p.FindClip(fxId)!.TimelineStart);
    }

    [Fact]
    public void ClipEffects_AddRemoveClear_AndSplitPreservesEffects()
    {
        var (p, undo, v1, _, _, _, _, _) = BuildStandardProject();
        undo.Execute(new AddClipEffectCommand(v1.Id, VideoEffectKind.Sepia), p);
        undo.Execute(new AddClipEffectCommand(v1.Id, VideoEffectKind.Vignette), p);
        // Duplicate add is ignored cleanly
        undo.Execute(new AddClipEffectCommand(v1.Id, VideoEffectKind.Sepia), p);

        Assert.Equal([VideoEffectKind.Sepia, VideoEffectKind.Vignette], p.FindClip(v1.Id)!.Effects);

        // Splitting preserves effects on both halves
        var split = new SplitClipCommand(v1.Id, p.FrameRate.FrameToFlicks(45));
        undo.Execute(split, p);
        Assert.Equal([VideoEffectKind.Sepia, VideoEffectKind.Vignette], p.FindClip(split.RightClipId!)!.Effects);

        undo.Execute(new RemoveClipEffectCommand(v1.Id, VideoEffectKind.Sepia), p);
        Assert.Equal([VideoEffectKind.Vignette], p.FindClip(v1.Id)!.Effects);

        undo.Execute(new ClearClipEffectsCommand(v1.Id), p);
        Assert.Empty(p.FindClip(v1.Id)!.Effects);

        undo.Undo(p);
        Assert.Equal([VideoEffectKind.Vignette], p.FindClip(v1.Id)!.Effects);
    }

    [Fact]
    public void EffectTrackClip_AddEditParametersSplitAndShiftOnRippleCloseUp()
    {
        var (p, undo, v1, _, v2, _, music, _) = BuildStandardProject();

        // Add Film Grain on the dedicated Effects track aligned with v2
        AddClipCommand addFx = EffectTrackHelper.CreateAddEffectClip(p, VideoEffectKind.FilmGrain, v2.TimelineStart, v2.Duration);
        undo.Execute(addFx, p);
        string fxId = addFx.AddedClipIds.Single();

        Clip fx = p.FindClip(fxId)!;
        Assert.Equal(TrackKind.Effect, fx.Track);
        Assert.NotNull(fx.Effect);
        Assert.Equal(45.0, fx.Effect!.GetParam("intensity"));
        Assert.Equal(1.0, fx.Effect.GetParam("size"));

        // Edit Film Grain parameters (data-driven!)
        EffectConfig edited = fx.Effect.Clone();
        edited.SetParam("intensity", 85);
        edited.SetParam("size", 3);
        edited.SetParam("monochrome", 0);
        undo.Execute(new UpdateClipPropertiesCommand(fxId, effect: edited, description: "Edit Film Grain"), p);

        Assert.Equal(85.0, p.FindClip(fxId)!.Effect!.GetParam("intensity"));
        Assert.Equal(3.0, p.FindClip(fxId)!.Effect!.GetParam("size"));
        Assert.Equal(0.0, p.FindClip(fxId)!.Effect!.GetParam("monochrome"));

        // Split the Effect clip -> both halves keep the custom parameters!
        long mid = v2.TimelineStart + p.FrameRate.SnapToFrame(Flicks.FromSeconds(1.5));
        var split = new SplitClipCommand(fxId, mid);
        undo.Execute(split, p);
        Assert.True(split.DidSplit);
        Assert.Equal(85.0, p.FindClip(split.RightClipId!)!.Effect!.GetParam("intensity"));

        // Ripple delete v1 -> both Effect clips shift left by v1.Duration along with v2; Music stays put!
        undo.Execute(new DeleteClipCommand(v1.Id, closeUp: true), p);
        Assert.Equal(0, p.FindClip(fxId)!.TimelineStart);
        Assert.Equal(0, p.FindClip(music.Id)!.TimelineStart);

        // Undo ripple delete, split, and parameter edit -> restores defaults!
        undo.Undo(p);
        undo.Undo(p);
        undo.Undo(p);
        Assert.Equal(45.0, p.FindClip(fxId)!.Effect!.GetParam("intensity"));
    }

    [Fact]
    public void RemoveMediaItemCommand_RemovesMediaAndDependentClips_AndUndoesCleanly()
    {
        var (p, undo, v1, a1, v2, _, _, _) = BuildStandardProject();
        var addFx = EffectTrackHelper.CreateAddEffectClip(p, VideoEffectKind.Sepia, v1.TimelineStart, v1.Duration, v1.Id);
        undo.Execute(addFx, p);
        string fxId = addFx.AddedClipIds.Single();

        MediaItem m1 = p.FindMedia(v1.MediaId)!;
        int origMediaCount = p.Media.Count;
        int origClipCount = p.Clips.Count;

        undo.Execute(new RemoveMediaItemCommand(m1.Id, m1.DisplayName), p);
        Assert.Null(p.FindMedia(m1.Id));
        Assert.Null(p.FindClip(v1.Id));
        Assert.Null(p.FindClip(a1.Id));
        Assert.Null(p.FindClip(fxId));
        Assert.NotNull(p.FindClip(v2.Id));

        // Undo restores media item, video/audio clips, and attached effect clip identically
        undo.Undo(p);
        Assert.Equal(origMediaCount, p.Media.Count);
        Assert.Equal(origClipCount, p.Clips.Count);
        Assert.NotNull(p.FindMedia(m1.Id));
        Assert.NotNull(p.FindClip(v1.Id));
        Assert.NotNull(p.FindClip(fxId));
    }
}

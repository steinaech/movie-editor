using MovieEditor.Core;
using Xunit;

namespace MovieEditor.Tests;

public class CoreModelTests
{
    [Theory]
    [InlineData(24, 1)]
    [InlineData(25, 1)]
    [InlineData(30, 1)]
    [InlineData(50, 1)]
    [InlineData(60, 1)]
    [InlineData(24000, 1001)]
    [InlineData(30000, 1001)]
    [InlineData(60000, 1001)]
    public void CommonFrameRates_AreExactInFlicks(int num, int den)
    {
        var rate = new FrameRate(num, den);
        Assert.True(rate.IsExactInFlicks, $"{num}/{den} should divide flicks exactly");

        // Verify zero drift over 10 minutes
        long framesIn10Min = (long)Math.Round(600.0 * num / den);
        long totalFlicks = rate.FrameToFlicks(framesIn10Min);
        Assert.Equal(framesIn10Min, rate.FlicksToFrameIndex(totalFlicks));
        Assert.Equal(framesIn10Min * rate.FlicksPerFrame, totalFlicks);
    }

    [Fact]
    public void AudioSamples48kHz_RoundTripExactOverTenMinutes()
    {
        const int sampleRate = 48_000;
        const long samplesIn10Min = 48_000L * 600L; // 28,800,000 samples

        long flicks = Flicks.FromAudioSamples(samplesIn10Min, sampleRate);
        Assert.Equal(600L * Flicks.PerSecond, flicks);
        Assert.Equal(samplesIn10Min, Flicks.ToAudioSamples(flicks, sampleRate));

        // Every single sample step has zero cumulative drift vs exact rational time
        long oneSampleFlicks = Flicks.FromAudioSamples(1, sampleRate);
        Assert.Equal(14_700L, oneSampleFlicks); // 705,600,000 / 48,000 = 14,700 exact!
        Assert.Equal(samplesIn10Min * oneSampleFlicks, flicks);
    }

    [Fact]
    public void FormatTimecode_FormatsHoursMinutesSecondsCentiseconds()
    {
        Assert.Equal("0:00:00.00", Flicks.FormatTimecode(0));
        Assert.Equal("0:00:09.00", Flicks.FormatTimecode(Flicks.FromSeconds(9.0)));
        Assert.Equal("0:06:18.53", Flicks.FormatTimecode(Flicks.FromSeconds(6 * 60 + 18.535)));
        Assert.Equal("1:02:03.45", Flicks.FormatTimecode(Flicks.FromSeconds(3600 + 120 + 3.455)));
    }

    [Fact]
    public void Project_ClipQueriesAndTimelineToSourceMapping()
    {
        var project = new Project { Width = 1280, Height = 720, FrameRate = FrameRate.Fps30 };
        var c1 = new Clip
        {
            Id = "c1", MediaId = "m1", Track = TrackKind.Video,
            TimelineStart = 0, Duration = Flicks.FromSeconds(3), SourceStart = Flicks.FromSeconds(10)
        };
        var c2 = new Clip
        {
            Id = "c2", MediaId = "m2", Track = TrackKind.Video,
            TimelineStart = Flicks.FromSeconds(3), Duration = Flicks.FromSeconds(4), SourceStart = 0
        };
        project.Clips.Add(c1);
        project.Clips.Add(c2);

        Assert.Equal(Flicks.FromSeconds(7), project.GetTotalDuration());
        Assert.Same(c1, project.FindVideoClipAt(0));
        Assert.Same(c1, project.FindVideoClipAt(Flicks.FromSeconds(2.99)));
        Assert.Same(c2, project.FindVideoClipAt(Flicks.FromSeconds(3.0)));
        Assert.Same(c2, project.FindNextVideoClipAfter(c1.TimelineEnd));
        Assert.Equal(Flicks.FromSeconds(11.5), c1.TimelineToSourceTime(Flicks.FromSeconds(1.5)));
    }

    [Fact]
    public void UndoStack_ExecutesUndoesAndRedoesCleanly()
    {
        var project = new Project();
        var stack = new UndoStack();
        var clip = new Clip { Id = "c1", MediaId = "m1", TimelineStart = 0, Duration = Flicks.PerSecond };

        stack.Execute(new AddClipTestCommand(clip), project);
        Assert.Single(project.Clips);
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);

        Assert.True(stack.Undo(project));
        Assert.Empty(project.Clips);
        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);

        Assert.True(stack.Redo(project));
        Assert.Single(project.Clips);
    }

    private sealed class AddClipTestCommand(Clip clip) : IEditCommand
    {
        public string Description => "Add clip";
        public void Execute(Project project) => project.Clips.Add(clip);
        public void Undo(Project project) => project.Clips.Remove(clip);
    }
}

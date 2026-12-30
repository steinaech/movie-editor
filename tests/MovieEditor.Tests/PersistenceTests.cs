using System.Text.Json.Nodes;
using MovieEditor.Core;
using Xunit;

namespace MovieEditor.Tests;

public class PersistenceTests
{
    [Fact]
    public void ProjectSerializer_SaveReopenCompare_PreservesAllFieldsAndRelativePaths()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"me-persist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string mediaFile = Path.Combine(dir, "sample.mp4");
            File.WriteAllText(mediaFile, "dummy");
            string projFile = Path.Combine(dir, "myproject.meproj");

            var proj = new Project
            {
                Width = 1920,
                Height = 1080,
                FrameRate = FrameRate.Fps2997,
                AudioSampleRate = 48_000,
                AudioChannels = 2
            };
            proj.Media.Add(new MediaItem
            {
                Id = "m1",
                FilePath = mediaFile,
                DisplayName = "sample",
                DurationFlicks = FrameRate.Fps2997.FrameToFlicks(300),
                Width = 1920,
                Height = 1080,
                FrameRate = FrameRate.Fps2997,
                HasVideo = true,
                HasAudio = true,
                VideoCodec = "h264",
                AudioCodec = "aac"
            });
            var slideCfg = TransitionCatalog.CreateDefault(TransitionType.SlideLeft);
            slideCfg.SetParam("easing", 80);
            slideCfg.SetParam("push", 0);
            slideCfg.SetParam("reverse", 1);

            proj.Clips.Add(new Clip
            {
                Id = "c1", MediaId = "m1", Track = TrackKind.Video,
                TimelineStart = 0, Duration = FrameRate.Fps2997.FrameToFlicks(90),
                SourceStart = FrameRate.Fps2997.FrameToFlicks(30),
                LinkedClipId = "a1", Volume = 0.75, Muted = false,
                FadeInDuration = Flicks.FromSeconds(0.5), FadeOutDuration = Flicks.FromSeconds(0.25),
                FillAndCrop = true,
                TransitionIn = TransitionType.SlideLeft,
                TransitionInConfig = slideCfg,
                Effects = [VideoEffectKind.Sepia, VideoEffectKind.Vignette]
            });
            proj.Clips.Add(new Clip
            {
                Id = "t1", MediaId = "", Track = TrackKind.Title,
                TimelineStart = Flicks.FromSeconds(1.0), Duration = Flicks.FromSeconds(3.0),
                Title = new TitleStyle { Text = "Title Text", FontFamily = "Georgia", FontSize = 64, ColorHex = "#FDE047", VerticalPosition = TitleVerticalAlignment.Top }
            });
            var grainCfg = EffectCatalog.CreateDefault(VideoEffectKind.FilmGrain);
            grainCfg.SetParam("intensity", 80);
            grainCfg.SetParam("size", 3);
            grainCfg.SetParam("monochrome", 0);
            proj.Clips.Add(new Clip
            {
                Id = "fx1", MediaId = "", Track = TrackKind.Effect,
                TimelineStart = 0, Duration = Flicks.FromSeconds(2.0),
                FadeInDuration = Flicks.FromSeconds(0.25),
                Effect = grainCfg
            });

            ProjectSerializer.SaveToFile(proj, projFile);
            Project reopened = ProjectSerializer.LoadFromFile(projFile);

            Assert.Equal(Project.CurrentSchemaVersion, reopened.Version);
            Assert.Equal(1920, reopened.Width);
            Assert.Equal(1080, reopened.Height);
            Assert.Equal(FrameRate.Fps2997, reopened.FrameRate);
            Assert.Single(reopened.Media);
            Assert.False(reopened.Media[0].IsMissing);
            Assert.Equal("sample.mp4", reopened.Media[0].RelativePath);
            Assert.Equal(3, reopened.Clips.Count);

            Clip c1 = reopened.FindClip("c1")!;
            Assert.Equal(FrameRate.Fps2997.FrameToFlicks(90), c1.Duration);
            Assert.Equal(FrameRate.Fps2997.FrameToFlicks(30), c1.SourceStart);
            Assert.Equal(0.75, c1.Volume, 4);
            Assert.True(c1.FillAndCrop);
            Assert.Equal(TransitionType.SlideLeft, c1.TransitionIn);
            Assert.NotNull(c1.TransitionInConfig);
            Assert.Equal(80.0, c1.TransitionInConfig!.GetParam("easing"));
            Assert.Equal(0.0, c1.TransitionInConfig.GetParam("push"));
            Assert.Equal(1.0, c1.TransitionInConfig.GetParam("reverse"));
            Assert.Equal([VideoEffectKind.Sepia, VideoEffectKind.Vignette], c1.Effects);
            Assert.Equal(Flicks.FromSeconds(0.5), c1.FadeInDuration);

            Clip t1 = reopened.FindClip("t1")!;
            Assert.NotNull(t1.Title);
            Assert.Equal("Title Text", t1.Title!.Text);
            Assert.Equal("Georgia", t1.Title.FontFamily);
            Assert.Equal(TitleVerticalAlignment.Top, t1.Title.VerticalPosition);

            Clip fx1 = reopened.FindClip("fx1")!;
            Assert.Equal(TrackKind.Effect, fx1.Track);
            Assert.NotNull(fx1.Effect);
            Assert.Equal(VideoEffectKind.FilmGrain, fx1.Effect!.Kind);
            Assert.Equal(80.0, fx1.Effect.GetParam("intensity"));
            Assert.Equal(3.0, fx1.Effect.GetParam("size"));
            Assert.Equal(0.0, fx1.Effect.GetParam("monochrome"));

            // Missing file test: delete source file, reopen -> clip MUST NOT be dropped, media marked IsMissing!
            File.Delete(mediaFile);
            Project withMissing = ProjectSerializer.LoadFromFile(projFile);
            Assert.True(withMissing.Media[0].IsMissing);
            Assert.Equal(3, withMissing.Clips.Count);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ProjectSerializer_MigratesV0SchemaToV1_AndRejectsFutureVersions()
    {
        string legacyV0Json = """
        {
          "width": 1280,
          "height": 720,
          "fps": 29.97,
          "media": [],
          "clips": [
            { "id": "c1", "mediaId": "m1", "timelineStart": 0, "duration": 705600000, "sourceStart": 0 }
          ]
        }
        """;

        Project migrated = ProjectSerializer.DeserializeFromJson(legacyV0Json);
        Assert.Equal(1, migrated.Version);
        Assert.Equal(FrameRate.Fps2997, migrated.FrameRate);
        Assert.Single(migrated.Clips);
        Assert.Equal(TrackKind.Video, migrated.Clips[0].Track);
        Assert.Equal(1.0, migrated.Clips[0].Volume);

        string futureJson = """{ "version": 99, "width": 1280, "height": 720 }""";
        Assert.Throws<NotSupportedException>(() => ProjectSerializer.DeserializeFromJson(futureJson));
    }

    [Fact]
    public void AutosaveManager_RecoversAfterForcedCloseAndClearsCleanly()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"me-auto-{Guid.NewGuid():N}");
        try
        {
            var mgr = new AutosaveManager(dir);
            Assert.False(mgr.HasRecoveryFile);

            var proj = new Project { Width = 1280, Height = 720, FrameRate = FrameRate.Fps30 };
            proj.Clips.Add(new Clip { Id = "c-rec", MediaId = "", Track = TrackKind.Title, TimelineStart = 0, Duration = Flicks.PerSecond, Title = new TitleStyle { Text = "Recovered!" } });

            mgr.WriteAutosave(proj, @"C:\fake\orig.meproj");
            Assert.True(mgr.HasRecoveryFile);

            // Simulate fresh startup after forced close
            var mgr2 = new AutosaveManager(dir);
            Assert.True(mgr2.HasRecoveryFile);
            var (recovered, origPath, _) = mgr2.LoadRecovery();
            Assert.Equal(@"C:\fake\orig.meproj", origPath);
            Assert.Single(recovered.Clips);
            Assert.Equal("Recovered!", recovered.Clips[0].Title!.Text);

            mgr2.ClearRecovery();
            Assert.False(mgr2.HasRecoveryFile);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ShortcutConfig_RemapSaveAndReload()
    {
        string file = Path.Combine(Path.GetTempPath(), $"me-keys-{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new ShortcutConfig();
            Assert.Equal(ShortcutAction.Split, cfg.MatchGesture("S"));
            cfg.Bindings[ShortcutAction.Split] = "Ctrl+K";
            cfg.Save(file);

            var reloaded = ShortcutConfig.Load(file);
            Assert.Equal(ShortcutAction.Split, reloaded.MatchGesture("Ctrl+K"));
            Assert.Equal("Space", reloaded.GetGesture(ShortcutAction.PlayPause));
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }
}

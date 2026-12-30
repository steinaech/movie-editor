using System.Text;
using MovieEditor.Core;
using MovieEditor.Media;
using MovieEditor.Rendering;
using Xunit;

namespace MovieEditor.Tests;

public class MovieMakerImportTests
{
    [Fact]
    public void ImportWlmp_ParsesMediaTrimsTransitionsEffectsTitlesAudioAndAutoRelocatesMovedFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"me-wlmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Place sibling dummy files to test automatic relocation from an old folder path
            string localClip1 = Path.Combine(tempDir, "CLIP01.AVI");
            string localClip2 = Path.Combine(tempDir, "CLIP02.AVI");
            string localSong = Path.Combine(tempDir, "TRACK.MP3");
            File.WriteAllBytes(localClip1, [1, 2, 3]);
            File.WriteAllBytes(localClip2, [1, 2, 3]);
            File.WriteAllBytes(localSong, [1, 2, 3]);

            string wlmpPath = Path.Combine(tempDir, "LegacyProject.wlmp");
            File.WriteAllText(wlmpPath, """
                <?xml version="1.0" encoding="utf-8"?>
                <Project name="Legacy" version="65540">
                  <MediaItems>
                    <MediaItem id="1" filePath="C:\OldPC\Videos\CLIP01.AVI" arWidth="640" arHeight="480" duration="10.0" mediaItemType="1" />
                    <MediaItem id="2" filePath="C:\OldPC\Videos\CLIP02.AVI" arWidth="640" arHeight="480" duration="8.0" mediaItemType="1" />
                    <MediaItem id="3" filePath="C:\OldPC\Music\TRACK.MP3" arWidth="0" arHeight="0" duration="15.0" mediaItemType="3" />
                  </MediaItems>
                  <Extents>
                    <VideoClip extentID="10" gapBefore="0" mediaItemID="1" inTime="1.0" outTime="6.0" speed="1">
                      <Effects>
                        <ShaderEffect effectTemplateID="SepiaEffectTemplate" />
                      </Effects>
                      <Transitions />
                      <BoundProperties>
                        <BoundPropertyBool Name="Mute" Value="false" />
                        <BoundPropertyFloat Name="Volume" Value="0.8" />
                      </BoundProperties>
                    </VideoClip>
                    <VideoClip extentID="11" gapBefore="0" mediaItemID="2" inTime="0" outTime="0" speed="1">
                      <Effects>
                        <ShaderEffect effectTemplateID="BlackAndWhiteEffectTemplate" />
                      </Effects>
                      <Transitions>
                        <ShapeEffect effectTemplateID="CrossfadeTransitionTemplate" duration="1.0" />
                      </Transitions>
                      <BoundProperties>
                        <BoundPropertyBool Name="Mute" Value="true" />
                        <BoundPropertyFloat Name="Volume" Value="1" />
                      </BoundProperties>
                    </VideoClip>
                    <TitleClip extentID="12" gapBefore="0" duration="4">
                      <Effects />
                      <Transitions />
                      <BoundProperties>
                        <BoundPropertyFloatSet Name="diffuseColor">
                          <BoundPropertyFloatElement Value="0" />
                          <BoundPropertyFloatElement Value="0.4392157" />
                          <BoundPropertyFloatElement Value="0.7529412" />
                        </BoundPropertyFloatSet>
                        <BoundPropertyFloat Name="transparency" Value="0" />
                      </BoundProperties>
                    </TitleClip>
                    <AudioClip extentID="20" gapBefore="2.0" mediaItemID="3" inTime="0" outTime="10.0">
                      <BoundProperties>
                        <BoundPropertyBool Name="Mute" Value="false" />
                        <BoundPropertyFloat Name="Volume" Value="0.5" />
                      </BoundProperties>
                    </AudioClip>
                    <TitleClip extentID="30" gapBefore="1.5" duration="5.0">
                      <Effects>
                        <TextEffect effectTemplateID="TextEffectFadeTemplate">
                          <BoundProperties>
                            <BoundPropertyStringSet Name="string">
                              <BoundPropertyStringElement Value="Line One" />
                              <BoundPropertyStringElement Value="Line Two" />
                            </BoundPropertyStringSet>
                            <BoundPropertyStringSet Name="family">
                              <BoundPropertyStringElement Value="Segoe UI" />
                            </BoundPropertyStringSet>
                            <BoundPropertyFloatSet Name="position">
                              <BoundPropertyFloatElement Value="0" />
                              <BoundPropertyFloatElement Value="2.5" />
                              <BoundPropertyFloatElement Value="0" />
                            </BoundPropertyFloatSet>
                            <BoundPropertyFloat Name="size" Value="0.4" />
                            <BoundPropertyString Name="style" Value="Bold" />
                          </BoundProperties>
                        </TextEffect>
                      </Effects>
                    </TitleClip>
                    <ExtentSelector extentID="1" primaryTrack="true">
                      <ExtentRefs>
                        <ExtentRef id="10" />
                        <ExtentRef id="11" />
                        <ExtentRef id="12" />
                      </ExtentRefs>
                    </ExtentSelector>
                    <ExtentSelector extentID="2"><ExtentRefs><ExtentRef id="20" /></ExtentRefs></ExtentSelector>
                    <ExtentSelector extentID="3"><ExtentRefs /></ExtentSelector>
                    <ExtentSelector extentID="4"><ExtentRefs><ExtentRef id="30" /></ExtentRefs></ExtentSelector>
                  </Extents>
                  <BoundPlaceholders>
                    <BoundPlaceholder placeholderID="Main" extentID="1" />
                    <BoundPlaceholder placeholderID="SoundTrack" extentID="2" />
                    <BoundPlaceholder placeholderID="Narration" extentID="3" />
                    <BoundPlaceholder placeholderID="Text" extentID="4" />
                  </BoundPlaceholders>
                </Project>
                """);

            MovieMakerImportResult res = MovieMakerImporter.ImportFromFile(wlmpPath);
            Assert.Equal(3, res.ResolvedMediaCount);
            Assert.Equal(3, res.RelocatedMediaCount);
            Assert.Equal(0, res.MissingMediaCount);
            Assert.Equal(640, res.Project.Width);
            Assert.Equal(480, res.Project.Height);

            var videos = res.Project.GetVideoClipsOrdered();
            Assert.Equal(2, videos.Count);
            Assert.Equal(Flicks.FromSeconds(1.0), videos[0].SourceStart);
            Assert.Equal(Flicks.FromSeconds(5.0), videos[0].Duration);
            Assert.Equal(0.8, videos[0].Volume, 2);

            // Second clip overlaps by 1.0s due to CrossfadeTransitionTemplate
            Assert.Equal(Flicks.FromSeconds(4.0), videos[1].TimelineStart);
            Assert.Equal(Flicks.FromSeconds(8.0), videos[1].Duration);
            Assert.True(videos[1].Muted);
            Assert.Single(res.Project.GetCrossfades());

            // Both effects mapped onto Effects track and linked to their video clips
            var fxClips = res.Project.Clips.Where(c => c.Track == TrackKind.Effect).ToList();
            Assert.Equal(2, fxClips.Count);
            Assert.Contains(fxClips, c => c.Effect?.Kind == VideoEffectKind.Sepia && c.TargetVideoClipId == videos[0].Id);
            Assert.Contains(fxClips, c => c.Effect?.Kind == VideoEffectKind.Grayscale && c.TargetVideoClipId == videos[1].Id);

            // Music clip on Music track
            var music = res.Project.Clips.Single(c => c.Track == TrackKind.Music);
            Assert.Equal(Flicks.FromSeconds(2.0), music.TimelineStart);
            Assert.Equal(Flicks.FromSeconds(10.0), music.Duration);
            Assert.Equal(0.5, music.Volume, 2);

            // Main-track blue end card + Top-aligned overlay title
            var titles = res.Project.Clips.Where(c => c.Track == TrackKind.Title).ToList();
            Assert.Equal(2, titles.Count);
            Assert.Contains(titles, t => t.Title?.BackgroundColorHex == "#0070C0" && t.TimelineStart == Flicks.FromSeconds(12.0));
            Assert.Contains(titles, t => t.Title?.Text == "Line One\nLine Two" && t.Title.VerticalPosition == TitleVerticalAlignment.Top && t.Title.Bold);

            // Verify solid-color title card actually paints blue onto a VideoFrame
            if (OperatingSystem.IsWindows())
            {
                var cardClip = titles.Single(t => t.Title?.BackgroundColorHex == "#0070C0");
                var frame = new VideoFrame(64, 48);
                FrameCompositor.DrawTitleOverlay(frame, cardClip.Title!, 1.0, 480);
                // BGRA: B=0xC0 (192), G=0x70 (112), R=0x00 (0)
                Assert.True(frame.Data[0] > 180 && frame.Data[1] > 100 && frame.Data[2] < 10);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ImportMswmm_ExtractsProducerXmlAndMapsClipsWithAutoRelocation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"me-mswmm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string localClip = Path.Combine(tempDir, "VID00001.AVI");
            File.WriteAllBytes(localClip, [1, 2, 3]);

            string xml = """
                <MovieMaker FileVer="3" MinFile="2" BuildNum="4037"><Project><DataStr HOID="50">
                  <AVSource UID="34" FileID="1" SrcDuration="7.5" SrcIsVideo="1" SrcIsAudio="1" SrcFrameRate="30.0" SrcHeight="480" SrcWidth="640"/>
                  <TmlnVideoItem UID="36" TmlnSrt="0" TmlnEnd="5.0" ClpSrt="1.0" ClpEnd="6.0" TmlnMute="0" TmlnFadeIn="1" TmlnFadeOut="0" ClipVolume="0.9">
                    <ClipWMItem UID="39"/>
                  </TmlnVideoItem>
                  <ClipVideo UID="39" ClpNam="VID00001"><Srce UID="34"/></ClipVideo>
                  <FileInfo SrceFn="E:\OldFolder\VID00001.AVI" FileID="1" FileOID="34"/>
                </DataStr></Project></MovieMaker>
                """;

            // Write raw UTF-16LE XML inside a .mswmm file (exercises fallback path alongside OLE2 reader)
            string mswmmPath = Path.Combine(tempDir, "classic.mswmm");
            File.WriteAllBytes(mswmmPath, Encoding.Unicode.GetBytes(xml));

            MovieMakerImportResult res = MovieMakerImporter.ImportFromFile(mswmmPath);
            Assert.Equal(1, res.ResolvedMediaCount);
            Assert.Equal(1, res.RelocatedMediaCount);
            Assert.Equal(0, res.MissingMediaCount);
            Assert.Equal(640, res.Project.Width);
            Assert.Equal(480, res.Project.Height);

            var v = Assert.Single(res.Project.GetVideoClipsOrdered());
            Assert.Equal(0, v.TimelineStart);
            Assert.Equal(Flicks.FromSeconds(5.0), v.Duration);
            Assert.Equal(Flicks.FromSeconds(1.0), v.SourceStart);
            Assert.Equal(0.9, v.Volume, 2);
            Assert.True(v.FadeInDuration > 0);
            Assert.NotNull(v.LinkedClipId);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RealSampleMovieMakerFiles_ImportResolveAndRenderFrameCleanly_WhenPresent()
    {
        const string wlmp = @"E:\Videos\Concerts\Alesana Concert 2009\My Movie.wlmp";
        const string mswmm = @"E:\Videos\Concerts\Alesana Concert 2009\show.MSWMM";
        if (!File.Exists(wlmp) || !File.Exists(mswmm)) return;

        FFmpegLoader.EnsureInitialized();

        // 1. Verify .wlmp
        MovieMakerImportResult wlmpRes = MovieMakerImporter.ImportFromFile(wlmp);
        Assert.Equal(21, wlmpRes.ResolvedMediaCount);
        Assert.Equal(0, wlmpRes.MissingMediaCount);
        Assert.Equal(21, wlmpRes.Project.GetVideoClipsOrdered().Count);
        Assert.Equal(10, wlmpRes.Project.Clips.Count(c => c.Track == TrackKind.Title)); // 1 blue end card + 9 text overlays

        using (var renderer = new TimelineRenderer(wlmpRes.Project, 640, 480))
        {
            // Render opening frame (video + top title) and end-card frame (blue card + text)
            VideoFrame? f0 = renderer.RenderVideoFrameAt(Flicks.FromSeconds(1.0), SeekMode.Exact);
            Assert.NotNull(f0);
            Assert.Contains(f0!.Data, b => b > 10);

            long endCardTime = wlmpRes.Project.GetTotalDuration() - Flicks.FromSeconds(2.0);
            VideoFrame? fEnd = renderer.RenderVideoFrameAt(endCardTime, SeekMode.Exact);
            Assert.NotNull(fEnd);
            var activeTitles = wlmpRes.Project.FindTitleClipsAt(endCardTime);
            // Blue Movie Maker end-card background (B > R)
            Assert.True(
                fEnd!.Data[0] > fEnd.Data[2] + 80,
                $"At t={Flicks.ToSeconds(endCardTime):0.00}s (total={Flicks.ToSeconds(wlmpRes.Project.GetTotalDuration()):0.00}s): " +
                $"BGRA=({fEnd.Data[0]},{fEnd.Data[1]},{fEnd.Data[2]},{fEnd.Data[3]}), " +
                $"activeTitles=[{string.Join(", ", activeTitles.Select(t => $"{t.Id}:{Flicks.ToSeconds(t.TimelineStart):0.0}..{Flicks.ToSeconds(t.TimelineEnd):0.0}:bg={t.Title?.BackgroundColorHex}:txt={t.Title?.Text}"))}], " +
                $"allTitles=[{string.Join(", ", wlmpRes.Project.Clips.Where(c => c.Track == TrackKind.Title).Select(t => $"{t.Id}:{Flicks.ToSeconds(t.TimelineStart):0.0}..{Flicks.ToSeconds(t.TimelineEnd):0.0}:bg={t.Title?.BackgroundColorHex}"))}]");
        }

        // 2. Verify .MSWMM (real OLE2 Compound File -> Producer.Dat stream)
        MovieMakerImportResult mswmmRes = MovieMakerImporter.ImportFromFile(mswmm);
        Assert.Equal(7, mswmmRes.ResolvedMediaCount);
        Assert.Equal(0, mswmmRes.MissingMediaCount);
        Assert.Equal(8, mswmmRes.Project.GetVideoClipsOrdered().Count); // VID00001..7 with VID00007 placed twice

        using (var renderer = new TimelineRenderer(mswmmRes.Project, 640, 480))
        {
            VideoFrame? f0 = renderer.RenderVideoFrameAt(Flicks.FromSeconds(1.0), SeekMode.Exact);
            Assert.NotNull(f0);
            Assert.Contains(f0!.Data, b => b > 10);
        }
    }
}

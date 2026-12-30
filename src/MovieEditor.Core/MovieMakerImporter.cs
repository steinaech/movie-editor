using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace MovieEditor.Core;

public sealed class MovieMakerImportResult
{
    public required Project Project { get; init; }
    public required string SourceFormat { get; init; }
    public int ResolvedMediaCount { get; set; }
    public int RelocatedMediaCount { get; set; }
    public int MissingMediaCount { get; set; }
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// Imports legacy Windows Movie Maker projects into a MovieEditor Project:
/// - Windows Live Movie Maker / Movie Maker 2012 (.wlmp — XML)
/// - Classic Windows Movie Maker 2.x / 6.0 (.mswmm — OLE2 Compound File containing Producer.Dat UTF-16LE XML)
/// Media paths that moved with the folder are automatically resolved next to the project file.
/// </summary>
public static class MovieMakerImporter
{
    public static bool IsMovieMakerProjectFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".wlmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mswmm", StringComparison.OrdinalIgnoreCase);
    }

    public static MovieMakerImportResult ImportFromFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Movie Maker project file not found.", filePath);

        string ext = Path.GetExtension(filePath);
        if (ext.Equals(".wlmp", StringComparison.OrdinalIgnoreCase))
            return ImportWlmp(filePath);

        if (ext.Equals(".mswmm", StringComparison.OrdinalIgnoreCase))
            return ImportMswmm(filePath);

        throw new NotSupportedException($"Unsupported Movie Maker project extension: {ext}");
    }

    // ==================== .WLMP (Windows Live Movie Maker / 2012) ====================

    public static MovieMakerImportResult ImportWlmp(string filePath)
    {
        string projectDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? "";
        XDocument doc = XDocument.Load(filePath);
        XElement root = doc.Root ?? throw new InvalidDataException("Empty .wlmp XML document.");

        var project = new Project
        {
            Width = 1280,
            Height = 720,
            FrameRate = FrameRate.Fps30
        };

        var result = new MovieMakerImportResult
        {
            Project = project,
            SourceFormat = "Windows Live Movie Maker (.wlmp)"
        };

        // 1. Parse MediaItems
        var wlmpMediaById = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        bool setDimensions = false;

        XElement? mediaItemsEl = root.Element("MediaItems");
        if (mediaItemsEl is not null)
        {
            foreach (XElement mi in mediaItemsEl.Elements("MediaItem"))
            {
                string wlmpId = (string?)mi.Attribute("id") ?? "";
                if (string.IsNullOrEmpty(wlmpId)) continue;

                string origPath = (string?)mi.Attribute("filePath") ?? "";
                int mediaType = ParseInt(mi.Attribute("mediaItemType")?.Value, 1); // 1=video, 2=image, 3=audio
                int arW = ParseInt(mi.Attribute("arWidth")?.Value, 0);
                int arH = ParseInt(mi.Attribute("arHeight")?.Value, 0);
                double durSec = ParseDouble(mi.Attribute("duration")?.Value, 0);

                var (resolvedPath, exists, relocated) = ResolveMediaPath(origPath, projectDir);
                if (exists)
                {
                    result.ResolvedMediaCount++;
                    if (relocated) result.RelocatedMediaCount++;
                }
                else
                {
                    result.MissingMediaCount++;
                }

                bool isImage = mediaType == 2;
                bool isAudioOnly = mediaType == 3;

                var media = new MediaItem
                {
                    Id = $"mm-{wlmpId}",
                    FilePath = resolvedPath,
                    DisplayName = Path.GetFileName(string.IsNullOrWhiteSpace(resolvedPath) ? origPath : resolvedPath),
                    DurationFlicks = durSec > 0
                        ? Flicks.FromSeconds(durSec)
                        : (isImage ? Project.DefaultStillImageDuration : 0),
                    Width = arW,
                    Height = arH,
                    FrameRate = FrameRate.Fps30,
                    HasVideo = !isAudioOnly,
                    HasAudio = !isImage,
                    IsStillImage = isImage,
                    IsMissing = !exists
                };

                if (!setDimensions && media.HasVideo && arW > 0 && arH > 0)
                {
                    project.Width = arW;
                    project.Height = arH;
                    setDimensions = true;
                }

                project.Media.Add(media);
                wlmpMediaById[wlmpId] = media;
            }
        }

        // Aspect ratio hint if no media dimensions were present
        if (!setDimensions)
        {
            double aspect = ReadFirstFloatSetValue(root.Element("BoundProperties"), "AspectRatio", 0);
            if (aspect > 1.2 && aspect < 1.5)
            {
                project.Width = 640;
                project.Height = 480;
            }
        }

        // 2. Index Extents by extentID
        var extentsById = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        XElement? extentsEl = root.Element("Extents");
        if (extentsEl is not null)
        {
            foreach (XElement ext in extentsEl.Elements())
            {
                string eid = (string?)ext.Attribute("extentID") ?? "";
                if (!string.IsNullOrEmpty(eid))
                    extentsById[eid] = ext;
            }
        }

        // 3. Find BoundPlaceholder -> ExtentSelector IDs
        string mainSelectorId = FindPlaceholderExtentId(root, "Main") ?? "1";
        string soundTrackSelectorId = FindPlaceholderExtentId(root, "SoundTrack") ?? "2";
        string narrationSelectorId = FindPlaceholderExtentId(root, "Narration") ?? "3";
        string textSelectorId = FindPlaceholderExtentId(root, "Text") ?? "4";

        // Track solid-background title cards on Main so overlay text above them renders cleanly without a gray pill
        var solidCardSpans = new List<(long Start, long End)>();

        // 4. Walk Main track (VideoClips, ImageClips, and Main-track TitleCards)
        if (extentsById.TryGetValue(mainSelectorId, out XElement? mainSelector))
        {
            long cursor = 0;
            Clip? previousVideoClip = null;

            foreach (string refId in GetExtentRefIds(mainSelector))
            {
                if (!extentsById.TryGetValue(refId, out XElement? clipEl)) continue;

                long gapFlicks = SecondsToSnappedFlicks(project, ParseDouble(clipEl.Attribute("gapBefore")?.Value, 0));
                cursor += Math.Max(0, gapFlicks);

                string tag = clipEl.Name.LocalName;
                if (tag is "VideoClip" or "ImageClip")
                {
                    string mediaId = (string?)clipEl.Attribute("mediaItemID") ?? "";
                    if (!wlmpMediaById.TryGetValue(mediaId, out MediaItem? media)) continue;

                    double inSec = ParseDouble(clipEl.Attribute("inTime")?.Value, 0);
                    double outSec = ParseDouble(clipEl.Attribute("outTime")?.Value, 0);
                    double speed = Math.Max(0.05, ParseDouble(clipEl.Attribute("speed")?.Value, 1.0));
                    double explicitDur = ParseDouble(clipEl.Attribute("duration")?.Value, 0);

                    long srcStart = Math.Max(0, project.FrameRate.SnapToFrame(Flicks.FromSeconds(inSec)));
                    long duration;

                    if (tag == "ImageClip" || media.IsStillImage)
                    {
                        double d = explicitDur > 0 ? explicitDur : 5.0;
                        duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(d)));
                        srcStart = 0;
                    }
                    else
                    {
                        double mediaDurSec = Flicks.ToSeconds(media.DurationFlicks);
                        double spanSec = outSec > inSec
                            ? (outSec - inSec)
                            : Math.Max(0, mediaDurSec - inSec);
                        if (spanSec <= 0) spanSec = explicitDur > 0 ? explicitDur : 1.0;
                        duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(spanSec / speed)));
                    }

                    // Check incoming transition on this clip
                    long overlapFlicks = 0;
                    TransitionType transitionType = TransitionType.Crossfade;
                    TransitionConfig? transitionConfig = null;
                    XElement? transEl = clipEl.Element("Transitions")?.Elements().FirstOrDefault();
                    if (transEl is not null && previousVideoClip is not null)
                    {
                        double transDur = ParseDouble(transEl.Attribute("duration")?.Value, 0);
                        if (transDur > 0)
                        {
                            string tmpl = (string?)transEl.Attribute("effectTemplateID") ?? "";
                            transitionType = MapWlmpTransition(tmpl, out transitionConfig);
                            long minRem = project.FrameRate.FlicksPerFrame * 2;
                            long maxOverlap = Math.Max(0, Math.Min(previousVideoClip.Duration, duration) - minRem);
                            overlapFlicks = Math.Clamp(project.FrameRate.SnapToFrame(Flicks.FromSeconds(transDur)), 0, maxOverlap);
                        }
                    }

                    long clipStart = Math.Max(0, cursor - overlapFlicks);
                    XElement? props = clipEl.Element("BoundProperties");
                    bool muted = ReadBoolProp(props, "Mute", false);
                    double volume = Math.Clamp(ReadFloatProp(props, "Volume", 1.0), 0.0, 2.0);

                    string videoClipId = $"v-wlmp-{refId}";
                    string? audioClipId = media.HasAudio && !media.IsStillImage ? $"a-wlmp-{refId}" : null;

                    var videoClip = new Clip
                    {
                        Id = videoClipId,
                        MediaId = media.Id,
                        Track = TrackKind.Video,
                        TimelineStart = clipStart,
                        Duration = duration,
                        SourceStart = srcStart,
                        LinkedClipId = audioClipId,
                        Volume = volume,
                        Muted = muted,
                        TransitionIn = transitionType,
                        TransitionInConfig = transitionConfig
                    };
                    project.Clips.Add(videoClip);

                    if (audioClipId is not null)
                    {
                        project.Clips.Add(new Clip
                        {
                            Id = audioClipId,
                            MediaId = media.Id,
                            Track = TrackKind.Audio,
                            TimelineStart = clipStart,
                            Duration = duration,
                            SourceStart = srcStart,
                            LinkedClipId = videoClipId,
                            Volume = volume,
                            Muted = muted
                        });
                    }

                    // Map any WLMM video effects onto the Effects track aligned with this clip
                    XElement? fxParent = clipEl.Element("Effects");
                    if (fxParent is not null)
                    {
                        foreach (XElement fxEl in fxParent.Elements())
                        {
                            string tmpl = (string?)fxEl.Attribute("effectTemplateID") ?? "";
                            if (TryMapWlmpEffect(tmpl, out VideoEffectKind kind))
                            {
                                project.Clips.Add(new Clip
                                {
                                    Id = $"fx-wlmp-{refId}-{project.Clips.Count}",
                                    MediaId = string.Empty,
                                    Track = TrackKind.Effect,
                                    TimelineStart = clipStart,
                                    Duration = duration,
                                    Effect = EffectCatalog.CreateDefault(kind),
                                    TargetVideoClipId = videoClipId
                                });
                            }
                            else if (!string.IsNullOrWhiteSpace(tmpl))
                            {
                                result.Warnings.Add($"Skipped unsupported WLMM effect '{tmpl}'.");
                            }
                        }
                    }

                    previousVideoClip = videoClip;
                    cursor = clipStart + duration;
                }
                else if (tag == "TitleClip")
                {
                    // Solid-color title card on Main track (classic Movie Maker blue/black card)
                    double durSec = ParseDouble(clipEl.Attribute("duration")?.Value, 5.0);
                    long duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(durSec)));

                    XElement? props = clipEl.Element("BoundProperties");
                    double transparency = ReadFloatProp(props, "transparency", 0.0);
                    string? bgHex = transparency < 0.95 ? ReadColorHexProp(props, "diffuseColor", "#000000") : null;

                    TitleStyle? parsedStyle = ParseWlmpTextEffect(clipEl);
                    if (parsedStyle is not null || bgHex is not null)
                    {
                        TitleStyle style = parsedStyle ?? new TitleStyle
                        {
                            Text = string.Empty,
                            ShowBackdrop = false
                        };
                        style.BackgroundColorHex = bgHex;
                        if (bgHex is not null) style.ShowBackdrop = false;

                        project.Clips.Add(new Clip
                        {
                            Id = $"t-wlmp-main-{refId}",
                            MediaId = string.Empty,
                            Track = TrackKind.Title,
                            TimelineStart = cursor,
                            Duration = duration,
                            Title = style
                        });

                        if (bgHex is not null)
                            solidCardSpans.Add((cursor, cursor + duration));
                    }

                    previousVideoClip = null;
                    cursor += duration;
                }
            }
        }

        // 5. Walk SoundTrack & Narration tracks -> Music track
        ImportWlmpAudioTrack(project, extentsById, wlmpMediaById, soundTrackSelectorId, "m-wlmp");
        ImportWlmpAudioTrack(project, extentsById, wlmpMediaById, narrationSelectorId, "n-wlmp");

        // 6. Walk Text overlay track -> Title track
        if (extentsById.TryGetValue(textSelectorId, out XElement? textSelector))
        {
            long cursor = 0;
            foreach (string refId in GetExtentRefIds(textSelector))
            {
                if (!extentsById.TryGetValue(refId, out XElement? titleEl)) continue;

                long gapFlicks = SecondsToSnappedFlicks(project, ParseDouble(titleEl.Attribute("gapBefore")?.Value, 0));
                cursor += Math.Max(0, gapFlicks);

                double durSec = ParseDouble(titleEl.Attribute("duration")?.Value, 5.0);
                long duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(durSec)));

                TitleStyle? style = ParseWlmpTextEffect(titleEl);
                if (style is not null)
                {
                    // If sitting on top of a solid title card, omit the translucent dark pill backdrop
                    bool overSolidCard = solidCardSpans.Any(s => cursor < s.End && (cursor + duration) > s.Start);
                    if (overSolidCard)
                        style.ShowBackdrop = false;

                    string tmpl = (string?)titleEl.Element("Effects")?.Elements("TextEffect").FirstOrDefault()?.Attribute("effectTemplateID") ?? "";
                    long fadeDur = (tmpl.Contains("Fade", StringComparison.OrdinalIgnoreCase) || tmpl.Contains("Scroll", StringComparison.OrdinalIgnoreCase))
                        ? Math.Min(Flicks.FromSeconds(0.5), duration / 4)
                        : 0;

                    project.Clips.Add(new Clip
                    {
                        Id = $"t-wlmp-{refId}",
                        MediaId = string.Empty,
                        Track = TrackKind.Title,
                        TimelineStart = cursor,
                        Duration = duration,
                        FadeInDuration = fadeDur,
                        FadeOutDuration = fadeDur,
                        Title = style
                    });
                }

                cursor += duration;
            }
        }

        return result;
    }

    private static void ImportWlmpAudioTrack(
        Project project,
        Dictionary<string, XElement> extentsById,
        Dictionary<string, MediaItem> wlmpMediaById,
        string selectorId,
        string idPrefix)
    {
        if (!extentsById.TryGetValue(selectorId, out XElement? selector)) return;

        long cursor = 0;
        foreach (string refId in GetExtentRefIds(selector))
        {
            if (!extentsById.TryGetValue(refId, out XElement? clipEl)) continue;

            long gapFlicks = SecondsToSnappedFlicks(project, ParseDouble(clipEl.Attribute("gapBefore")?.Value, 0));
            cursor += Math.Max(0, gapFlicks);

            string mediaId = (string?)clipEl.Attribute("mediaItemID") ?? "";
            if (!wlmpMediaById.TryGetValue(mediaId, out MediaItem? media)) continue;

            double inSec = ParseDouble(clipEl.Attribute("inTime")?.Value, 0);
            double outSec = ParseDouble(clipEl.Attribute("outTime")?.Value, 0);
            double mediaDurSec = Flicks.ToSeconds(media.DurationFlicks);
            double spanSec = outSec > inSec ? (outSec - inSec) : Math.Max(0, mediaDurSec - inSec);
            if (spanSec <= 0) spanSec = 1.0;

            long srcStart = Math.Max(0, project.FrameRate.SnapToFrame(Flicks.FromSeconds(inSec)));
            long duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(spanSec)));

            XElement? props = clipEl.Element("BoundProperties");
            bool muted = ReadBoolProp(props, "Mute", false);
            double volume = Math.Clamp(ReadFloatProp(props, "Volume", 1.0), 0.0, 2.0);
            long fadeIn = Math.Clamp(Flicks.FromSeconds(ReadFloatProp(props, "fadeInDuration", 0.0)), 0, duration);
            long fadeOut = Math.Clamp(Flicks.FromSeconds(ReadFloatProp(props, "fadeOutDuration", 0.0)), 0, duration);

            project.Clips.Add(new Clip
            {
                Id = $"{idPrefix}-{refId}",
                MediaId = media.Id,
                Track = TrackKind.Music,
                TimelineStart = cursor,
                Duration = duration,
                SourceStart = srcStart,
                Volume = volume,
                Muted = muted,
                FadeInDuration = fadeIn,
                FadeOutDuration = fadeOut
            });

            cursor += duration;
        }
    }

    private static TitleStyle? ParseWlmpTextEffect(XElement titleClipEl)
    {
        XElement? textFx = titleClipEl.Element("Effects")?.Elements("TextEffect").FirstOrDefault();
        if (textFx is null) return null;

        XElement? props = textFx.Element("BoundProperties");
        if (props is null) return null;

        List<string> lines = ReadStringSet(props, "string");
        string text = string.Join("\n", lines).Trim();
        if (string.IsNullOrEmpty(text)) return null;

        string family = ReadStringSet(props, "family").FirstOrDefault() ?? "Segoe UI";
        string colorHex = ReadColorHexProp(props, "color", "#FFFFFF");
        string styleStr = ReadStringProp(props, "style", "Plain");
        bool bold = styleStr.Contains("Bold", StringComparison.OrdinalIgnoreCase);

        double wlmpSize = ReadFloatProp(props, "size", 0.36);
        double fontSize = Math.Clamp(Math.Round(wlmpSize * 115.0), 22.0, 96.0);

        List<double> pos = ReadFloatSet(props, "position");
        TitleVerticalAlignment vPos = TitleVerticalAlignment.Bottom;
        if (pos.Count >= 2)
        {
            double y = pos[1];
            if (y > 1.0) vPos = TitleVerticalAlignment.Top;
            else if (y < -0.75) vPos = TitleVerticalAlignment.Bottom;
            else vPos = TitleVerticalAlignment.Center;
        }

        return new TitleStyle
        {
            Text = text,
            FontFamily = family,
            FontSize = fontSize,
            ColorHex = colorHex,
            VerticalPosition = vPos,
            Bold = bold,
            ShowBackdrop = true
        };
    }

    private static TransitionType MapWlmpTransition(string templateId, out TransitionConfig config)
    {
        // Direct match against classic Windows Movie Maker 6.0 transition GUIDs / preset names
        TransitionConfig? exact = TransitionCatalog.TryCreateFromWmmGuid(templateId);
        if (exact is not null)
        {
            config = exact;
            return exact.Kind;
        }

        if (templateId.Contains("Black", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.FadeThroughBlack);
            return TransitionType.FadeThroughBlack;
        }
        if (templateId.Contains("Dissolve", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Dissolve);
            return TransitionType.Dissolve;
        }
        if (templateId.Contains("Pixelate", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.PixelateTransition);
            return TransitionType.PixelateTransition;
        }
        if (templateId.Contains("Checker", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Checkerboard);
            return TransitionType.Checkerboard;
        }
        if (templateId.Contains("Bar", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Bars);
            return TransitionType.Bars;
        }
        if (templateId.Contains("Heart", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Heart);
            return TransitionType.Heart;
        }
        if (templateId.Contains("Star", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Star);
            return TransitionType.Star;
        }
        if (templateId.Contains("Circle", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Iris", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Circle);
            return TransitionType.Circle;
        }
        if (templateId.Contains("Diamond", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Diamond);
            return TransitionType.Diamond;
        }
        if (templateId.Contains("Keyhole", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Keyhole);
            return TransitionType.Keyhole;
        }
        if (templateId.Contains("BowTie", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Bow Tie", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.BowTie);
            return TransitionType.BowTie;
        }
        if (templateId.Contains("ZigZag", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Zig Zag", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.ZigZag);
            return TransitionType.ZigZag;
        }
        if (templateId.Contains("Wheel", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Wheel);
            return TransitionType.Wheel;
        }
        if (templateId.Contains("Sweep", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Sweep);
            return TransitionType.Sweep;
        }
        if (templateId.Contains("Fan", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Fan);
            return TransitionType.Fan;
        }
        if (templateId.Contains("Curl", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Page", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.PageCurl);
            return TransitionType.PageCurl;
        }
        if (templateId.Contains("Shatter", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Shatter);
            return TransitionType.Shatter;
        }
        if (templateId.Contains("Whirl", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Swirl", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Whirlwind);
            return TransitionType.Whirlwind;
        }
        if (templateId.Contains("Flip", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Flip);
            return TransitionType.Flip;
        }
        if (templateId.Contains("Roll", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Roll);
            return TransitionType.Roll;
        }
        if (templateId.Contains("Spin", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.Spin);
            return TransitionType.Spin;
        }
        if (templateId.Contains("Shrink", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.ShrinkIn);
            return TransitionType.ShrinkIn;
        }
        if (templateId.Contains("Split", StringComparison.OrdinalIgnoreCase))
        {
            var kind = templateId.Contains("Vert", StringComparison.OrdinalIgnoreCase)
                ? TransitionType.SplitVertical
                : TransitionType.SplitHorizontal;
            config = TransitionCatalog.CreateDefault(kind);
            return kind;
        }
        if (templateId.Contains("Diagonal", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.DiagonalWipe);
            return TransitionType.DiagonalWipe;
        }
        if (templateId.Contains("Wipe", StringComparison.OrdinalIgnoreCase))
        {
            bool vertical = templateId.Contains("Down", StringComparison.OrdinalIgnoreCase)
                         || templateId.Contains("Up", StringComparison.OrdinalIgnoreCase)
                         || templateId.Contains("Vertical", StringComparison.OrdinalIgnoreCase);
            var kind = vertical ? TransitionType.WipeDown : TransitionType.WipeLeft;
            config = TransitionCatalog.CreateDefault(kind);
            if (templateId.Contains("Right", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Up", StringComparison.OrdinalIgnoreCase))
                config.SetParam("reverse", 1.0);
            return kind;
        }
        if (templateId.Contains("Slide", StringComparison.OrdinalIgnoreCase)
            || templateId.Contains("Push", StringComparison.OrdinalIgnoreCase)
            || templateId.Contains("Reveal", StringComparison.OrdinalIgnoreCase))
        {
            config = TransitionCatalog.CreateDefault(TransitionType.SlideLeft);
            if (templateId.Contains("Reveal", StringComparison.OrdinalIgnoreCase))
                config.SetParam("push", 0.0);
            return TransitionType.SlideLeft;
        }

        config = TransitionCatalog.CreateDefault(TransitionType.Crossfade);
        return TransitionType.Crossfade;
    }

    private static bool TryMapWlmpEffect(string templateId, out VideoEffectKind kind)
    {
        EffectConfig? exact = EffectCatalog.TryCreateFromWmmGuid(templateId);
        if (exact is not null)
        {
            kind = exact.Kind;
            return true;
        }

        if (templateId.Contains("BlackAndWhite", StringComparison.OrdinalIgnoreCase)
            || templateId.Contains("Grayscale", StringComparison.OrdinalIgnoreCase)
            || templateId.Contains("Monochrome", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Grayscale;
            return true;
        }
        if (templateId.Contains("Sepia", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Sepia;
            return true;
        }
        if (templateId.Contains("Age", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.FilmAge;
            return true;
        }
        if (templateId.Contains("Pixelate", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Pixelate;
            return true;
        }
        if (templateId.Contains("Posterize", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Posterize;
            return true;
        }
        if (templateId.Contains("Threshold", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Threshold;
            return true;
        }
        if (templateId.Contains("Edge", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.EdgeDetect;
            return true;
        }
        if (templateId.Contains("Watercolor", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Kuwahara", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Watercolor;
            return true;
        }
        if (templateId.Contains("Sharpen", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Sharpen;
            return true;
        }
        if (templateId.Contains("Hue", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.HueCycle;
            return true;
        }
        if (templateId.Contains("Ripple", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Ripple;
            return true;
        }
        if (templateId.Contains("Dream", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Dream;
            return true;
        }
        if (templateId.Contains("PopArt", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Pop Art", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.PopArt;
            return true;
        }
        if (templateId.Contains("Rotate", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Spin", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Rotate;
            return true;
        }
        if (templateId.Contains("Pan", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Zoom", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.PanZoom;
            return true;
        }
        if (templateId.Contains("Blur", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Blur;
            return true;
        }
        if (templateId.Contains("Mirror", StringComparison.OrdinalIgnoreCase)
            || templateId.Contains("Flip", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.MirrorHorizontal;
            return true;
        }
        if (templateId.Contains("Film", StringComparison.OrdinalIgnoreCase)
            || templateId.Contains("Grain", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.FilmGrain;
            return true;
        }
        if (templateId.Contains("Vignette", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.Vignette;
            return true;
        }
        if (templateId.Contains("Bright", StringComparison.OrdinalIgnoreCase))
        {
            kind = templateId.Contains("Dark", StringComparison.OrdinalIgnoreCase) || templateId.Contains("Decrease", StringComparison.OrdinalIgnoreCase)
                ? VideoEffectKind.BrightnessDown
                : VideoEffectKind.BrightnessUp;
            return true;
        }
        if (templateId.Contains("Contrast", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.ContrastUp;
            return true;
        }
        if (templateId.Contains("Saturat", StringComparison.OrdinalIgnoreCase))
        {
            kind = VideoEffectKind.SaturationUp;
            return true;
        }

        kind = default;
        return false;
    }

    // ==================== .MSWMM (Classic Windows Movie Maker 2.x / 6.0) ====================

    public static MovieMakerImportResult ImportMswmm(string filePath)
    {
        string projectDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? "";
        byte[] raw = File.ReadAllBytes(filePath);

        string xmlText = ExtractMswmmProducerXml(raw)
            ?? throw new InvalidDataException("Could not find Windows Movie Maker XML data (Producer.Dat) inside this .mswmm file.");

        XDocument doc = XDocument.Parse(xmlText);
        XElement dataStr = doc.Descendants("DataStr").FirstOrDefault()
            ?? throw new InvalidDataException("Invalid .mswmm XML: missing <DataStr> element.");

        var project = new Project
        {
            Width = 640,
            Height = 480,
            FrameRate = FrameRate.Fps30
        };

        var result = new MovieMakerImportResult
        {
            Project = project,
            SourceFormat = "Windows Movie Maker (.mswmm)"
        };

        // 1. Index FileInfo (by FileOID and FileID; prefer non-empty SrceFn)
        var pathByFileOid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pathByFileId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement fi in dataStr.Elements("FileInfo"))
        {
            string fn = (string?)fi.Attribute("SrceFn") ?? "";
            if (string.IsNullOrWhiteSpace(fn)) continue;
            string oid = (string?)fi.Attribute("FileOID") ?? "";
            string fid = (string?)fi.Attribute("FileID") ?? "";
            if (!string.IsNullOrEmpty(oid) && !pathByFileOid.ContainsKey(oid))
                pathByFileOid[oid] = fn;
            if (!string.IsNullOrEmpty(fid) && !pathByFileId.ContainsKey(fid))
                pathByFileId[fid] = fn;
        }

        // 2. Index AVSource -> MediaItem
        var mediaBySourceUid = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        bool setDimensions = false;

        foreach (XElement src in dataStr.Elements("AVSource"))
        {
            string uid = (string?)src.Attribute("UID") ?? "";
            if (string.IsNullOrEmpty(uid)) continue;

            string fid = (string?)src.Attribute("FileID") ?? "";
            string origPath = pathByFileOid.TryGetValue(uid, out string? p1) ? p1
                : (pathByFileId.TryGetValue(fid, out string? p2) ? p2 : "");

            var (resolvedPath, exists, relocated) = ResolveMediaPath(origPath, projectDir);
            if (exists)
            {
                result.ResolvedMediaCount++;
                if (relocated) result.RelocatedMediaCount++;
            }
            else
            {
                result.MissingMediaCount++;
            }

            double durSec = ParseDouble(src.Attribute("SrcDuration")?.Value, 0);
            int width = ParseInt(src.Attribute("SrcWidth")?.Value, 0);
            int height = ParseInt(src.Attribute("SrcHeight")?.Value, 0);
            double fps = ParseDouble(src.Attribute("SrcFrameRate")?.Value, 30.0);
            bool hasVideo = ParseInt(src.Attribute("SrcIsVideo")?.Value, 1) != 0;
            bool hasAudio = ParseInt(src.Attribute("SrcIsAudio")?.Value, 0) != 0;
            string fileType = ((string?)src.Attribute("FileType") ?? "").Trim();
            bool isStill = !hasAudio && (fileType.Equals("JPG", StringComparison.OrdinalIgnoreCase)
                || fileType.Equals("JPEG", StringComparison.OrdinalIgnoreCase)
                || fileType.Equals("PNG", StringComparison.OrdinalIgnoreCase)
                || fileType.Equals("BMP", StringComparison.OrdinalIgnoreCase)
                || fileType.Equals("GIF", StringComparison.OrdinalIgnoreCase));

            var media = new MediaItem
            {
                Id = $"mswmm-src-{uid}",
                FilePath = resolvedPath,
                DisplayName = Path.GetFileName(string.IsNullOrWhiteSpace(resolvedPath) ? origPath : resolvedPath),
                DurationFlicks = durSec > 0
                    ? Flicks.FromSeconds(durSec)
                    : (isStill ? Project.DefaultStillImageDuration : 0),
                Width = width,
                Height = height,
                FrameRate = SnapStandardFrameRate(fps),
                HasVideo = hasVideo || isStill,
                HasAudio = hasAudio,
                IsStillImage = isStill,
                IsMissing = !exists
            };

            if (!setDimensions && media.HasVideo && width > 0 && height > 0)
            {
                project.Width = width;
                project.Height = height;
                project.FrameRate = media.FrameRate;
                setDimensions = true;
            }

            project.Media.Add(media);
            mediaBySourceUid[uid] = media;
        }

        // 3. Index ClipVideo / ClipAudio / ClipImage -> AVSource UID
        var sourceUidByClipWmUid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement cw in dataStr.Elements())
        {
            string name = cw.Name.LocalName;
            if (name is "ClipVideo" or "ClipAudio" or "ClipImage" or "ClipStill")
            {
                string uid = (string?)cw.Attribute("UID") ?? "";
                string srceUid = (string?)cw.Element("Srce")?.Attribute("UID") ?? "";
                if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(srceUid))
                    sourceUidByClipWmUid[uid] = srceUid;
            }
        }

        // 4. Parse timeline items (TmlnVideoItem, TmlnImageItem, TmlnAudioItem)
        var videoItems = dataStr.Elements("TmlnVideoItem")
            .Concat(dataStr.Elements("TmlnImageItem"))
            .OrderBy(e => ParseDouble(e.Attribute("TmlnSrt")?.Value, 0))
            .ToList();

        foreach (XElement item in videoItems)
        {
            string uid = (string?)item.Attribute("UID") ?? Guid.NewGuid().ToString("N");
            string wmUid = (string?)item.Element("ClipWMItem")?.Attribute("UID") ?? "";
            if (!sourceUidByClipWmUid.TryGetValue(wmUid, out string? srceUid)) continue;
            if (!mediaBySourceUid.TryGetValue(srceUid, out MediaItem? media)) continue;

            double tStartSec = ParseDouble(item.Attribute("TmlnSrt")?.Value, 0);
            double tEndSec = ParseDouble(item.Attribute("TmlnEnd")?.Value, 0);
            double cStartSec = ParseDouble(item.Attribute("ClpSrt")?.Value, 0);
            double cEndSec = ParseDouble(item.Attribute("ClpEnd")?.Value, 0);

            double durSec = tEndSec > tStartSec ? (tEndSec - tStartSec) : Math.Max(0, cEndSec - cStartSec);
            if (durSec <= 0) durSec = Math.Max(0.1, Flicks.ToSeconds(media.DurationFlicks));

            long tlStart = Math.Max(0, project.FrameRate.SnapToFrame(Flicks.FromSeconds(tStartSec)));
            long duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(durSec)));
            long srcStart = media.IsStillImage ? 0 : Math.Max(0, project.FrameRate.SnapToFrame(Flicks.FromSeconds(cStartSec)));

            bool muted = ParseInt(item.Attribute("TmlnMute")?.Value, 0) != 0;
            double volume = Math.Clamp(ParseDouble(item.Attribute("ClipVolume")?.Value, 1.0), 0.0, 2.0);
            long fadeIn = ParseInt(item.Attribute("TmlnFadeIn")?.Value, 0) != 0
                ? Math.Min(Flicks.FromSeconds(0.5), duration / 4) : 0;
            long fadeOut = ParseInt(item.Attribute("TmlnFadeOut")?.Value, 0) != 0
                ? Math.Min(Flicks.FromSeconds(0.5), duration / 4) : 0;

            string vId = $"v-mswmm-{uid}";
            string? aId = media.HasAudio && !media.IsStillImage ? $"a-mswmm-{uid}" : null;

            project.Clips.Add(new Clip
            {
                Id = vId,
                MediaId = media.Id,
                Track = TrackKind.Video,
                TimelineStart = tlStart,
                Duration = duration,
                SourceStart = srcStart,
                LinkedClipId = aId,
                Volume = volume,
                Muted = muted,
                FadeInDuration = fadeIn,
                FadeOutDuration = fadeOut
            });

            if (aId is not null)
            {
                project.Clips.Add(new Clip
                {
                    Id = aId,
                    MediaId = media.Id,
                    Track = TrackKind.Audio,
                    TimelineStart = tlStart,
                    Duration = duration,
                    SourceStart = srcStart,
                    LinkedClipId = vId,
                    Volume = volume,
                    Muted = muted,
                    FadeInDuration = fadeIn,
                    FadeOutDuration = fadeOut
                });
            }
        }

        // Audio / Music items (TmlnAudioItem)
        foreach (XElement item in dataStr.Elements("TmlnAudioItem").OrderBy(e => ParseDouble(e.Attribute("TmlnSrt")?.Value, 0)))
        {
            string uid = (string?)item.Attribute("UID") ?? Guid.NewGuid().ToString("N");
            string wmUid = (string?)item.Element("ClipWMItem")?.Attribute("UID") ?? "";
            if (!sourceUidByClipWmUid.TryGetValue(wmUid, out string? srceUid)) continue;
            if (!mediaBySourceUid.TryGetValue(srceUid, out MediaItem? media)) continue;

            double tStartSec = ParseDouble(item.Attribute("TmlnSrt")?.Value, 0);
            double tEndSec = ParseDouble(item.Attribute("TmlnEnd")?.Value, 0);
            double cStartSec = ParseDouble(item.Attribute("ClpSrt")?.Value, 0);
            double durSec = tEndSec > tStartSec ? (tEndSec - tStartSec) : Math.Max(0.1, Flicks.ToSeconds(media.DurationFlicks));

            long tlStart = Math.Max(0, project.FrameRate.SnapToFrame(Flicks.FromSeconds(tStartSec)));
            long duration = Math.Max(project.FrameRate.FlicksPerFrame, project.FrameRate.SnapToFrame(Flicks.FromSeconds(durSec)));
            long srcStart = Math.Max(0, project.FrameRate.SnapToFrame(Flicks.FromSeconds(cStartSec)));

            bool muted = ParseInt(item.Attribute("TmlnMute")?.Value, 0) != 0;
            double volume = Math.Clamp(ParseDouble(item.Attribute("ClipVolume")?.Value, 1.0), 0.0, 2.0);
            long fadeIn = ParseInt(item.Attribute("TmlnFadeIn")?.Value, 0) != 0 ? Math.Min(Flicks.FromSeconds(0.5), duration / 4) : 0;
            long fadeOut = ParseInt(item.Attribute("TmlnFadeOut")?.Value, 0) != 0 ? Math.Min(Flicks.FromSeconds(0.5), duration / 4) : 0;

            project.Clips.Add(new Clip
            {
                Id = $"m-mswmm-{uid}",
                MediaId = media.Id,
                Track = TrackKind.Music,
                TimelineStart = tlStart,
                Duration = duration,
                SourceStart = srcStart,
                Volume = volume,
                Muted = muted,
                FadeInDuration = fadeIn,
                FadeOutDuration = fadeOut
            });
        }

        return result;
    }

    // ==================== OLE2 Compound Binary File (CFB) Reader ====================

    /// <summary>
    /// Extracts the Producer.Dat UTF-16LE XML stream from a classic .mswmm OLE2 Compound File
    /// (reassembling sector chains cleanly even when fragmented), with a raw-scan fallback.
    /// </summary>
    internal static string? ExtractMswmmProducerXml(byte[] data)
    {
        byte[]? streamBytes = TryReadOle2Stream(data, "Producer.Dat");
        if (streamBytes is not null && streamBytes.Length >= 20)
        {
            string? decoded = DecodeXmlFromStreamBytes(streamBytes);
            if (decoded is not null) return decoded;
        }

        // Fallback: scan raw bytes for UTF-16LE "<MovieMaker" .. "</MovieMaker>"
        return ScanForMovieMakerXml(data);
    }

    private static string? DecodeXmlFromStreamBytes(byte[] streamBytes)
    {
        // Strip UTF-16LE BOM if present
        int offset = streamBytes.Length >= 2 && streamBytes[0] == 0xFF && streamBytes[1] == 0xFE ? 2 : 0;
        string utf16 = Encoding.Unicode.GetString(streamBytes, offset, streamBytes.Length - offset);
        int start = utf16.IndexOf("<MovieMaker", StringComparison.OrdinalIgnoreCase);
        int end = utf16.IndexOf("</MovieMaker>", StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
            return utf16[start..(end + "</MovieMaker>".Length)];

        // Also check UTF-8 just in case
        string utf8 = Encoding.UTF8.GetString(streamBytes);
        start = utf8.IndexOf("<MovieMaker", StringComparison.OrdinalIgnoreCase);
        end = utf8.IndexOf("</MovieMaker>", StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
            return utf8[start..(end + "</MovieMaker>".Length)];

        return null;
    }

    private static string? ScanForMovieMakerXml(byte[] data)
    {
        string utf16 = Encoding.Unicode.GetString(data);
        int start = utf16.IndexOf("<MovieMaker", StringComparison.OrdinalIgnoreCase);
        int end = utf16.IndexOf("</MovieMaker>", StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
            return utf16[start..(end + "</MovieMaker>".Length)];
        return null;
    }

    private static byte[]? TryReadOle2Stream(byte[] data, string targetStreamName)
    {
        // OLE2 Compound File magic: D0 CF 11 E0 A1 B1 1A E1
        if (data.Length < 512) return null;
        if (data[0] != 0xD0 || data[1] != 0xCF || data[2] != 0x11 || data[3] != 0xE0 ||
            data[4] != 0xA1 || data[5] != 0xB1 || data[6] != 0x1A || data[7] != 0xE1)
            return null;

        ushort sectorShift = BitConverter.ToUInt16(data, 30);
        ushort miniSectorShift = BitConverter.ToUInt16(data, 32);
        if (sectorShift is < 9 or > 16 || miniSectorShift is < 4 or > 12) return null;

        int sectorSize = 1 << sectorShift;
        int miniSectorSize = 1 << miniSectorShift;
        uint firstDirSector = BitConverter.ToUInt32(data, 48);
        uint miniStreamCutoff = BitConverter.ToUInt32(data, 56);
        uint firstMiniFatSector = BitConverter.ToUInt32(data, 60);
        uint firstDifatSector = BitConverter.ToUInt32(data, 68);
        uint numDifatSectors = BitConverter.ToUInt32(data, 72);

        const uint ENDOFCHAIN = 0xFFFFFFFE;
        const uint FREESECT = 0xFFFFFFFF;
        const uint MAXREGSECT = 0xFFFFFFFA;

        long SectorOffset(uint sector) => (long)(sector + 1) * sectorSize;

        // 1. Collect FAT sector indices from header DIFAT (109 entries at offset 76) + DIFAT chain
        var fatSectors = new List<uint>();
        for (int i = 0; i < 109; i++)
        {
            uint s = BitConverter.ToUInt32(data, 76 + i * 4);
            if (s <= MAXREGSECT) fatSectors.Add(s);
        }

        uint difatSec = firstDifatSector;
        int difatLimit = (int)Math.Min(numDifatSectors + 2, 1024);
        while (difatSec <= MAXREGSECT && difatLimit-- > 0)
        {
            long off = SectorOffset(difatSec);
            if (off < 0 || off + sectorSize > data.Length) break;
            int entries = (sectorSize / 4) - 1;
            for (int i = 0; i < entries; i++)
            {
                uint s = BitConverter.ToUInt32(data, (int)off + i * 4);
                if (s <= MAXREGSECT) fatSectors.Add(s);
            }
            difatSec = BitConverter.ToUInt32(data, (int)off + entries * 4);
        }

        // 2. Build FAT table
        int intsPerSector = sectorSize / 4;
        var fat = new List<uint>(fatSectors.Count * intsPerSector);
        foreach (uint fs in fatSectors)
        {
            long off = SectorOffset(fs);
            if (off < 0 || off + sectorSize > data.Length) break;
            for (int i = 0; i < intsPerSector; i++)
                fat.Add(BitConverter.ToUInt32(data, (int)off + i * 4));
        }

        byte[] ReadFatChain(uint startSector, long maxLength)
        {
            using var ms = new MemoryStream();
            uint cur = startSector;
            int guard = 0;
            while (cur <= MAXREGSECT && cur < fat.Count && guard++ < fat.Count + 1)
            {
                long off = SectorOffset(cur);
                if (off < 0 || off + sectorSize > data.Length) break;
                int toCopy = maxLength > 0
                    ? (int)Math.Min(sectorSize, maxLength - ms.Length)
                    : sectorSize;
                if (toCopy <= 0) break;
                ms.Write(data, (int)off, toCopy);
                if (maxLength > 0 && ms.Length >= maxLength) break;
                uint next = fat[(int)cur];
                if (next == ENDOFCHAIN || next == FREESECT) break;
                cur = next;
            }
            return ms.ToArray();
        }

        // 3. Read Directory stream and find Root Entry + target stream
        byte[] dirBytes = ReadFatChain(firstDirSector, -1);
        uint rootStartSector = ENDOFCHAIN;
        long rootSize = 0;
        uint targetStartSector = ENDOFCHAIN;
        long targetSize = -1;

        for (int off = 0; off + 128 <= dirBytes.Length; off += 128)
        {
            ushort nameLen = BitConverter.ToUInt16(dirBytes, off + 64);
            byte objType = dirBytes[off + 66]; // 1=Storage, 2=Stream, 5=Root
            if (objType == 0 || nameLen < 2 || nameLen > 64) continue;

            string entryName = Encoding.Unicode.GetString(dirBytes, off, nameLen - 2);
            uint startSec = BitConverter.ToUInt32(dirBytes, off + 116);
            long size = sectorShift == 9
                ? BitConverter.ToUInt32(dirBytes, off + 120)
                : BitConverter.ToInt64(dirBytes, off + 120);

            if (objType == 5)
            {
                rootStartSector = startSec;
                rootSize = size;
            }
            else if (objType == 2 && entryName.Equals(targetStreamName, StringComparison.OrdinalIgnoreCase))
            {
                targetStartSector = startSec;
                targetSize = size;
            }
        }

        if (targetSize < 0 || targetStartSector > MAXREGSECT) return null;

        // 4. Read stream from regular FAT or Mini-FAT
        if (targetSize >= miniStreamCutoff || rootStartSector > MAXREGSECT || firstMiniFatSector > MAXREGSECT)
        {
            return ReadFatChain(targetStartSector, targetSize);
        }

        // Mini-FAT stream
        byte[] miniStream = ReadFatChain(rootStartSector, rootSize);
        byte[] miniFatBytes = ReadFatChain(firstMiniFatSector, -1);
        int miniCount = miniFatBytes.Length / 4;
        uint[] miniFat = new uint[miniCount];
        for (int i = 0; i < miniCount; i++)
            miniFat[i] = BitConverter.ToUInt32(miniFatBytes, i * 4);

        using var outMs = new MemoryStream((int)targetSize);
        uint mCur = targetStartSector;
        int mGuard = 0;
        while (mCur <= MAXREGSECT && mCur < miniFat.Length && outMs.Length < targetSize && mGuard++ < miniFat.Length + 1)
        {
            long off = (long)mCur * miniSectorSize;
            if (off < 0 || off + miniSectorSize > miniStream.Length) break;
            int toCopy = (int)Math.Min(miniSectorSize, targetSize - outMs.Length);
            outMs.Write(miniStream, (int)off, toCopy);
            uint next = miniFat[mCur];
            if (next == ENDOFCHAIN || next == FREESECT) break;
            mCur = next;
        }
        return outMs.ToArray();
    }

    // ==================== Helpers ====================

    private static (string ResolvedPath, bool Exists, bool Relocated) ResolveMediaPath(string originalPath, string projectDir)
    {
        if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
            return (Path.GetFullPath(originalPath), true, false);

        string fileName = Path.GetFileName(originalPath);
        if (!string.IsNullOrWhiteSpace(fileName) && !string.IsNullOrWhiteSpace(projectDir))
        {
            string sibling = Path.Combine(projectDir, fileName);
            if (File.Exists(sibling))
                return (Path.GetFullPath(sibling), true, true);
        }

        return (originalPath, false, false);
    }

    private static string? FindPlaceholderExtentId(XElement root, string placeholderId)
    {
        XElement? bp = root.Element("BoundPlaceholders")?
            .Elements("BoundPlaceholder")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("placeholderID"), placeholderId, StringComparison.OrdinalIgnoreCase));
        return (string?)bp?.Attribute("extentID");
    }

    private static IEnumerable<string> GetExtentRefIds(XElement selector)
    {
        XElement? refs = selector.Element("ExtentRefs");
        if (refs is null) yield break;
        foreach (XElement r in refs.Elements("ExtentRef"))
        {
            string id = (string?)r.Attribute("id") ?? "";
            if (!string.IsNullOrEmpty(id))
                yield return id;
        }
    }

    private static long SecondsToSnappedFlicks(Project project, double seconds) =>
        project.FrameRate.SnapToFrame(Flicks.FromSeconds(seconds));

    private static double ReadFloatProp(XElement? boundProps, string name, double fallback)
    {
        XElement? el = boundProps?.Elements("BoundPropertyFloat")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
        return ParseDouble(el?.Attribute("Value")?.Value, fallback);
    }

    private static bool ReadBoolProp(XElement? boundProps, string name, bool fallback)
    {
        XElement? el = boundProps?.Elements("BoundPropertyBool")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
        if (el is null) return fallback;
        return bool.TryParse(el.Attribute("Value")?.Value, out bool v) ? v : fallback;
    }

    private static string ReadStringProp(XElement? boundProps, string name, string fallback)
    {
        XElement? el = boundProps?.Elements("BoundPropertyString")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
        return (string?)el?.Attribute("Value") ?? fallback;
    }

    private static List<string> ReadStringSet(XElement? boundProps, string name)
    {
        XElement? set = boundProps?.Elements("BoundPropertyStringSet")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
        if (set is null) return [];
        return set.Elements("BoundPropertyStringElement")
            .Select(e => (string?)e.Attribute("Value") ?? "")
            .ToList();
    }

    private static List<double> ReadFloatSet(XElement? boundProps, string name)
    {
        XElement? set = boundProps?.Elements("BoundPropertyFloatSet")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
        if (set is null) return [];
        return set.Elements("BoundPropertyFloatElement")
            .Select(e => ParseDouble(e.Attribute("Value")?.Value, 0))
            .ToList();
    }

    private static double ReadFirstFloatSetValue(XElement? boundProps, string name, double fallback)
    {
        var vals = ReadFloatSet(boundProps, name);
        return vals.Count > 0 ? vals[0] : fallback;
    }

    private static string ReadColorHexProp(XElement? boundProps, string name, string fallback)
    {
        var rgb = ReadFloatSet(boundProps, name);
        if (rgb.Count < 3) return fallback;
        int r = Math.Clamp((int)Math.Round(rgb[0] * 255.0), 0, 255);
        int g = Math.Clamp((int)Math.Round(rgb[1] * 255.0), 0, 255);
        int b = Math.Clamp((int)Math.Round(rgb[2] * 255.0), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static FrameRate SnapStandardFrameRate(double fps)
    {
        if (fps <= 0) return FrameRate.Fps30;

        FrameRate[] standards =
        [
            FrameRate.Fps23976, FrameRate.Fps24, FrameRate.Fps25,
            FrameRate.Fps2997, FrameRate.Fps30, FrameRate.Fps50,
            FrameRate.Fps5994, FrameRate.Fps60
        ];

        FrameRate best = FrameRate.Fps30;
        double bestDiff = double.MaxValue;
        foreach (FrameRate std in standards)
        {
            double diff = Math.Abs(fps - ((double)std.Numerator / std.Denominator));
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = std;
            }
        }

        if (bestDiff < 0.08) return best;

        int rounded = Math.Clamp((int)Math.Round(fps), 10, 120);
        return new FrameRate(rounded, 1);
    }

    private static double ParseDouble(string? text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

    private static int ParseInt(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
}

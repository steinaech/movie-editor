using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MovieEditor.Core;

/// <summary>
/// Saves and opens project JSON files with explicit schema versioning, migrations,
/// relative + absolute media path resolution, and atomic temp-file writes.
/// Media files are NEVER embedded. Missing files are preserved with IsMissing = true.
/// </summary>
public static class ProjectSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static void SaveToFile(Project project, string filePath)
    {
        string fullProjectPath = Path.GetFullPath(filePath);
        string? projectDir = Path.GetDirectoryName(fullProjectPath);
        if (!string.IsNullOrEmpty(projectDir))
            Directory.CreateDirectory(projectDir);

        string json = SerializeToJson(project, projectDir);

        // Atomic write via temp file + move so a crash mid-save never corrupts the project
        string tempPath = fullProjectPath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, fullProjectPath, overwrite: true);
    }

    public static string SerializeToJson(Project project, string? projectDirectory = null)
    {
        var dto = new ProjectDto
        {
            Version = Project.CurrentSchemaVersion,
            Width = project.Width,
            Height = project.Height,
            FrameRateNumerator = project.FrameRate.Numerator,
            FrameRateDenominator = project.FrameRate.Denominator,
            AudioSampleRate = project.AudioSampleRate,
            AudioChannels = project.AudioChannels,
            Media = project.Media.Select(m =>
            {
                string? rel = m.RelativePath;
                if (!string.IsNullOrEmpty(projectDirectory) && !string.IsNullOrEmpty(m.FilePath))
                {
                    try
                    {
                        rel = Path.GetRelativePath(projectDirectory, m.FilePath);
                    }
                    catch
                    {
                        rel = m.RelativePath;
                    }
                }

                return new MediaDto
                {
                    Id = m.Id,
                    FilePath = m.FilePath,
                    RelativePath = rel,
                    DisplayName = m.DisplayName,
                    DurationFlicks = m.DurationFlicks,
                    Width = m.Width,
                    Height = m.Height,
                    RotationDegrees = m.RotationDegrees,
                    FrameRateNumerator = m.FrameRate.Numerator,
                    FrameRateDenominator = m.FrameRate.Denominator,
                    HasVideo = m.HasVideo,
                    HasAudio = m.HasAudio,
                    AudioSampleRate = m.AudioSampleRate,
                    AudioChannels = m.AudioChannels,
                    VideoCodec = m.VideoCodec,
                    AudioCodec = m.AudioCodec,
                    IsHdr = m.IsHdr,
                    IsStillImage = m.IsStillImage
                };
            }).ToList(),
            Clips = project.Clips.Select(c => new ClipDto
            {
                Id = c.Id,
                MediaId = c.MediaId,
                Track = c.Track,
                TimelineStart = c.TimelineStart,
                Duration = c.Duration,
                SourceStart = c.SourceStart,
                LinkedClipId = c.LinkedClipId,
                Volume = c.Volume,
                Muted = c.Muted,
                FadeInDuration = c.FadeInDuration,
                FadeOutDuration = c.FadeOutDuration,
                FillAndCrop = c.FillAndCrop,
                TransitionIn = c.TransitionIn,
                TransitionInConfig = c.TransitionInConfig?.Clone(),
                Effects = [.. c.Effects],
                Effect = c.Effect?.Clone(),
                TargetVideoClipId = c.TargetVideoClipId,
                Title = c.Title?.Clone()
            }).ToList()
        };

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public static Project LoadFromFile(string filePath)
    {
        string fullProjectPath = Path.GetFullPath(filePath);
        string json = File.ReadAllText(fullProjectPath);
        string? projectDir = Path.GetDirectoryName(fullProjectPath);
        return DeserializeFromJson(json, projectDir);
    }

    public static Project DeserializeFromJson(string json, string? projectDirectory = null)
    {
        JsonNode? root = JsonNode.Parse(json)
            ?? throw new InvalidDataException("Project file is empty or invalid JSON.");

        JsonObject obj = root.AsObject();
        MigrateToLatest(obj);

        ProjectDto dto = obj.Deserialize<ProjectDto>(JsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize project JSON.");

        var project = new Project
        {
            Version = Project.CurrentSchemaVersion,
            Width = dto.Width > 0 ? dto.Width : 1280,
            Height = dto.Height > 0 ? dto.Height : 720,
            FrameRate = dto.FrameRateNumerator > 0 && dto.FrameRateDenominator > 0
                ? new FrameRate(dto.FrameRateNumerator, dto.FrameRateDenominator)
                : FrameRate.Fps30,
            AudioSampleRate = dto.AudioSampleRate > 0 ? dto.AudioSampleRate : 48_000,
            AudioChannels = dto.AudioChannels > 0 ? dto.AudioChannels : 2
        };

        foreach (var m in dto.Media)
        {
            string resolvedPath = m.FilePath;
            bool exists = false;

            // Prefer relative path if project folder is known and file exists there (portable projects!)
            if (!string.IsNullOrEmpty(projectDirectory) && !string.IsNullOrEmpty(m.RelativePath))
            {
                try
                {
                    string candidate = Path.GetFullPath(Path.Combine(projectDirectory, m.RelativePath));
                    if (File.Exists(candidate))
                    {
                        resolvedPath = candidate;
                        exists = true;
                    }
                }
                catch { }
            }

            if (!exists && !string.IsNullOrEmpty(m.FilePath) && File.Exists(m.FilePath))
            {
                resolvedPath = Path.GetFullPath(m.FilePath);
                exists = true;
            }

            project.Media.Add(new MediaItem
            {
                Id = m.Id,
                FilePath = resolvedPath,
                RelativePath = m.RelativePath,
                DisplayName = m.DisplayName,
                DurationFlicks = m.DurationFlicks,
                Width = m.Width,
                Height = m.Height,
                RotationDegrees = m.RotationDegrees,
                FrameRate = m.FrameRateNumerator > 0 && m.FrameRateDenominator > 0
                    ? new FrameRate(m.FrameRateNumerator, m.FrameRateDenominator)
                    : FrameRate.Fps30,
                HasVideo = m.HasVideo,
                HasAudio = m.HasAudio,
                AudioSampleRate = m.AudioSampleRate,
                AudioChannels = m.AudioChannels,
                VideoCodec = m.VideoCodec,
                AudioCodec = m.AudioCodec,
                IsHdr = m.IsHdr,
                IsStillImage = m.IsStillImage,
                IsMissing = !exists
            });
        }

        foreach (var c in dto.Clips)
        {
            project.Clips.Add(new Clip
            {
                Id = c.Id,
                MediaId = c.MediaId,
                Track = c.Track,
                TimelineStart = c.TimelineStart,
                Duration = c.Duration,
                SourceStart = c.SourceStart,
                LinkedClipId = c.LinkedClipId,
                Volume = c.Volume,
                Muted = c.Muted,
                FadeInDuration = c.FadeInDuration,
                FadeOutDuration = c.FadeOutDuration,
                FillAndCrop = c.FillAndCrop,
                TransitionIn = c.TransitionIn,
                TransitionInConfig = c.TransitionInConfig?.Clone(),
                Effects = c.Effects is not null ? [.. c.Effects] : [],
                Effect = c.Effect?.Clone(),
                TargetVideoClipId = c.TargetVideoClipId,
                Title = c.Title?.Clone()
            });
        }

        return project;
    }

    /// <summary>
    /// Migrates older project schema JSON objects forward to CurrentSchemaVersion.
    /// - v0 (legacy/unversioned prototype JSON): adds version=1, converts scalar fps to numerator/denominator,
    ///   defaults track to "video" and volume to 1.0.
    /// </summary>
    public static void MigrateToLatest(JsonObject root)
    {
        int version = root["version"]?.GetValue<int>() ?? 0;

        if (version > Project.CurrentSchemaVersion)
        {
            throw new NotSupportedException(
                $"Project file version {version} is newer than this app supports (v{Project.CurrentSchemaVersion}).");
        }

        if (version < 1)
        {
            // v0 -> v1 migration
            if (root["fps"] is JsonValue fpsVal && root["frameRateNumerator"] is null)
            {
                double fps = fpsVal.GetValue<double>();
                if (Math.Abs(fps - 29.97) < 0.01)
                {
                    root["frameRateNumerator"] = 30000;
                    root["frameRateDenominator"] = 1001;
                }
                else if (Math.Abs(fps - 23.976) < 0.01)
                {
                    root["frameRateNumerator"] = 24000;
                    root["frameRateDenominator"] = 1001;
                }
                else
                {
                    root["frameRateNumerator"] = Math.Max(1, (int)Math.Round(fps));
                    root["frameRateDenominator"] = 1;
                }
            }

            if (root["clips"] is JsonArray clips)
            {
                foreach (var node in clips)
                {
                    if (node is JsonObject clipObj)
                    {
                        clipObj["track"] ??= "video";
                        clipObj["volume"] ??= 1.0;
                    }
                }
            }

            root["version"] = 1;
        }
    }

    private sealed class ProjectDto
    {
        public int Version { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int FrameRateNumerator { get; set; }
        public int FrameRateDenominator { get; set; }
        public int AudioSampleRate { get; set; }
        public int AudioChannels { get; set; }
        public List<MediaDto> Media { get; set; } = [];
        public List<ClipDto> Clips { get; set; } = [];
    }

    private sealed class MediaDto
    {
        public string Id { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string? RelativePath { get; set; }
        public string DisplayName { get; set; } = "";
        public long DurationFlicks { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int RotationDegrees { get; set; }
        public int FrameRateNumerator { get; set; }
        public int FrameRateDenominator { get; set; }
        public bool HasVideo { get; set; }
        public bool HasAudio { get; set; }
        public int AudioSampleRate { get; set; }
        public int AudioChannels { get; set; }
        public string VideoCodec { get; set; } = "";
        public string AudioCodec { get; set; } = "";
        public bool IsHdr { get; set; }
        public bool IsStillImage { get; set; }
    }

    private sealed class ClipDto
    {
        public string Id { get; set; } = "";
        public string MediaId { get; set; } = "";
        public TrackKind Track { get; set; }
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
        public List<VideoEffectKind>? Effects { get; set; }
        public EffectConfig? Effect { get; set; }
        public string? TargetVideoClipId { get; set; }
        public TitleStyle? Title { get; set; }
    }
}

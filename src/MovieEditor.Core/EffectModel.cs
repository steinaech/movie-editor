namespace MovieEditor.Core;

/// <summary>
/// Describes a single configurable numeric parameter for a video effect
/// (used by the renderer, inspector sliders, EffectEditorDialog, and serialization).
/// </summary>
public sealed record EffectParameterSpec(
    string Key,
    string Label,
    double Min,
    double Max,
    double DefaultValue,
    double Step,
    string Unit,
    bool IsBoolean = false);

/// <summary>
/// A named gallery entry (e.g. "Film Age, Oldest" or "Zoom In, to Upper Right") backed by a data-driven EffectConfig.
/// </summary>
public sealed record EffectPreset(
    string DisplayName,
    string Category,
    EffectConfig Config,
    string? WmmGuid = null);

/// <summary>
/// Registry of data-driven parameter schemas and classic Windows Movie Maker 6.0 presets.
/// </summary>
public static class EffectCatalog
{
    private static readonly Dictionary<VideoEffectKind, IReadOnlyList<EffectParameterSpec>> Specs = new()
    {
        [VideoEffectKind.FilmGrain] =
        [
            new("intensity", "Intensity", 0, 100, 45, 1, "%"),
            new("size", "Grain Size", 1, 4, 1, 1, "px"),
            new("monochrome", "Monochrome", 0, 1, 1, 1, "", IsBoolean: true)
        ],
        [VideoEffectKind.Blur] =
        [
            new("radius", "Blur Radius", 1, 25, 6, 1, "px")
        ],
        [VideoEffectKind.Grayscale] =
        [
            new("intensity", "Amount", 0, 100, 100, 1, "%")
        ],
        [VideoEffectKind.Sepia] =
        [
            new("intensity", "Strength", 0, 100, 85, 1, "%")
        ],
        [VideoEffectKind.BrightnessUp] =
        [
            new("amount", "Brightness", -100, 100, 25, 1, "%")
        ],
        [VideoEffectKind.BrightnessDown] =
        [
            new("amount", "Brightness", -100, 100, -25, 1, "%")
        ],
        [VideoEffectKind.ContrastUp] =
        [
            new("amount", "Contrast", -100, 100, 35, 1, "%")
        ],
        [VideoEffectKind.SaturationUp] =
        [
            new("amount", "Saturation", -100, 150, 50, 1, "%")
        ],
        [VideoEffectKind.Vignette] =
        [
            new("intensity", "Darkness", 0, 100, 60, 1, "%"),
            new("softness", "Radius", 10, 100, 55, 1, "%")
        ],
        [VideoEffectKind.MirrorHorizontal] =
        [
            new("flipHorizontal", "Flip Horizontal", 0, 1, 1, 1, "", IsBoolean: true),
            new("flipVertical", "Flip Vertical", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [VideoEffectKind.FilmAge] =
        [
            new("age", "Age Level", 1, 3, 2, 1, ""),
            new("scratches", "Scratches", 0, 100, 55, 1, "%"),
            new("dust", "Dust & Specks", 0, 100, 50, 1, "%"),
            new("jitter", "Film Jitter", 0, 100, 35, 1, "%"),
            new("sepia", "Warm Tint", 0, 100, 65, 1, "%")
        ],
        [VideoEffectKind.Pixelate] =
        [
            new("blockSize", "Block Size", 2, 48, 12, 1, "px")
        ],
        [VideoEffectKind.Posterize] =
        [
            new("levels", "Color Levels", 2, 16, 4, 1, "")
        ],
        [VideoEffectKind.Threshold] =
        [
            new("cutoff", "Threshold", 0, 255, 128, 1, ""),
            new("softness", "Softness", 0, 40, 0, 1, "")
        ],
        [VideoEffectKind.EdgeDetect] =
        [
            new("strength", "Edge Strength", 25, 300, 140, 5, "%"),
            new("blend", "Overlay on Video", 0, 100, 0, 1, "%")
        ],
        [VideoEffectKind.Watercolor] =
        [
            new("radius", "Brush Size", 2, 5, 3, 1, "px"),
            new("strength", "Strength", 10, 100, 100, 1, "%")
        ],
        [VideoEffectKind.Sharpen] =
        [
            new("amount", "Sharpen Amount", 10, 250, 110, 5, "%")
        ],
        [VideoEffectKind.HueCycle] =
        [
            new("cycles", "Spectrum Cycles", 0.25, 4, 1, 0.25, "x"),
            new("startHue", "Start Hue", 0, 360, 0, 5, "°")
        ],
        [VideoEffectKind.Ripple] =
        [
            new("amplitude", "Wave Depth", 1, 30, 10, 1, "px"),
            new("frequency", "Ripples", 1, 12, 5, 1, ""),
            new("speed", "Speed", 0.5, 5, 2, 0.5, "x")
        ],
        [VideoEffectKind.Dream] =
        [
            new("glow", "Dream Glow", 10, 100, 65, 1, "%"),
            new("radius", "Softness", 3, 20, 10, 1, "px")
        ],
        [VideoEffectKind.FadeColor] =
        [
            new("fadeOut", "Fade Out (Off = Fade In)", 0, 1, 0, 1, "", IsBoolean: true),
            new("toWhite", "White (Off = Black)", 0, 1, 0, 1, "", IsBoolean: true),
            new("easing", "Smooth Easing", 0, 100, 25, 1, "%")
        ],
        [VideoEffectKind.Rotate] =
        [
            new("angle", "Angle", 0, 360, 90, 90, "°"),
            new("spinTurns", "Animated Spins", 0, 3, 0, 1, "x")
        ],
        [VideoEffectKind.PanZoom] =
        [
            new("startZoom", "Start Zoom", 100, 220, 100, 5, "%"),
            new("endZoom", "End Zoom", 100, 220, 135, 5, "%"),
            new("startX", "Start Focus X", -100, 100, 0, 5, "%"),
            new("startY", "Start Focus Y", -100, 100, 0, 5, "%"),
            new("endX", "End Focus X", -100, 100, 0, 5, "%"),
            new("endY", "End Focus Y", -100, 100, 0, 5, "%")
        ],
        [VideoEffectKind.PopArt] =
        [
            new("intensity", "Intensity", 0, 100, 100, 1, "%"),
            new("saturation", "Vibrance", 50, 200, 140, 5, "%")
        ]
    };

    private static readonly Lazy<IReadOnlyList<EffectPreset>> LazyPresets = new(BuildPresets);

    public static IReadOnlyList<EffectPreset> Presets => LazyPresets.Value;

    public static IReadOnlyList<EffectParameterSpec> GetParameters(VideoEffectKind kind) =>
        Specs.TryGetValue(kind, out var list) ? list : [];

    public static EffectParameterSpec? GetPrimaryParameter(VideoEffectKind kind)
    {
        var list = GetParameters(kind);
        return list.Count > 0 ? list[0] : null;
    }

    public static EffectConfig CreateDefault(VideoEffectKind kind)
    {
        var cfg = new EffectConfig { Kind = kind };
        foreach (var spec in GetParameters(kind))
            cfg.Parameters[spec.Key] = spec.DefaultValue;
        return cfg;
    }

    public static EffectConfig? TryCreateFromWmmGuid(string? guidOrName)
    {
        if (string.IsNullOrWhiteSpace(guidOrName)) return null;
        string trimmed = guidOrName.Trim();
        foreach (var p in Presets)
        {
            if (string.Equals(p.WmmGuid, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return p.Config.Clone();
            }
        }
        return null;
    }

    private static EffectPreset Make(string name, string category, VideoEffectKind kind, string? wmmGuid, params (string Key, double Val)[] overrides)
    {
        EffectConfig cfg = CreateDefault(kind);
        cfg.PresetName = name;
        foreach (var (k, v) in overrides)
            cfg.SetParam(k, v);
        return new EffectPreset(name, category, cfg, wmmGuid ?? name);
    }

    private static IReadOnlyList<EffectPreset> BuildPresets() =>
    [
        // Classic Color & Film
        Make("Grayscale", "Color & Film", VideoEffectKind.Grayscale, "Grayscale"),
        Make("Sepia Tone", "Color & Film", VideoEffectKind.Sepia, "Sepia Tone"),
        Make("Film Age, Old", "Color & Film", VideoEffectKind.FilmAge, "Film Age, Old", ("age", 1), ("scratches", 25), ("dust", 25), ("jitter", 15), ("sepia", 45)),
        Make("Film Age, Older", "Color & Film", VideoEffectKind.FilmAge, "Film Age, Older", ("age", 2), ("scratches", 55), ("dust", 55), ("jitter", 35), ("sepia", 70)),
        Make("Film Age, Oldest", "Color & Film", VideoEffectKind.FilmAge, "Film Age, Oldest", ("age", 3), ("scratches", 90), ("dust", 85), ("jitter", 65), ("sepia", 95)),
        Make("Film Grain", "Color & Film", VideoEffectKind.FilmGrain, "Film Grain"),
        Make("Brightness, Increase", "Color & Film", VideoEffectKind.BrightnessUp, "Brightness, Increase", ("amount", 25)),
        Make("Brightness, Decrease", "Color & Film", VideoEffectKind.BrightnessDown, "Brightness, Decrease", ("amount", -25)),
        Make("Contrast, Increase", "Color & Film", VideoEffectKind.ContrastUp, "Contrast, Increase", ("amount", 35)),
        Make("Saturation, Increase", "Color & Film", VideoEffectKind.SaturationUp, "Saturation, Increase", ("amount", 50)),
        Make("Hue, Cycles Entire Color Spectrum", "Color & Film", VideoEffectKind.HueCycle, "Hue"),
        Make("Vignette", "Color & Film", VideoEffectKind.Vignette, "Vignette"),

        // Classic Stylize & Artistic
        Make("Blur", "Stylize", VideoEffectKind.Blur, "Blur"),
        Make("Sharpen", "Stylize", VideoEffectKind.Sharpen, "Sharpen"),
        Make("Dream", "Stylize", VideoEffectKind.Dream, "Dream"),
        Make("Pixelate", "Stylize", VideoEffectKind.Pixelate, "Pixelate"),
        Make("Posterize", "Stylize", VideoEffectKind.Posterize, "Posterize"),
        Make("Threshold", "Stylize", VideoEffectKind.Threshold, "Threshold"),
        Make("Edge Detection", "Stylize", VideoEffectKind.EdgeDetect, "Edge Detection"),
        Make("Watercolor", "Stylize", VideoEffectKind.Watercolor, "Watercolor"),
        Make("Pop Art", "Stylize", VideoEffectKind.PopArt, "Pop Art"),
        Make("3D Ripple", "Stylize", VideoEffectKind.Ripple, "3D Ripple"),

        // Classic Fades
        Make("Fade In, From Black", "Fades", VideoEffectKind.FadeColor, "Fade In, From Black", ("fadeOut", 0), ("toWhite", 0)),
        Make("Fade In, From White", "Fades", VideoEffectKind.FadeColor, "Fade In, From White", ("fadeOut", 0), ("toWhite", 1)),
        Make("Fade Out, To Black", "Fades", VideoEffectKind.FadeColor, "Fade Out, To Black", ("fadeOut", 1), ("toWhite", 0)),
        Make("Fade Out, To White", "Fades", VideoEffectKind.FadeColor, "Fade Out, To White", ("fadeOut", 1), ("toWhite", 1)),

        // Classic Orientation & Spin
        Make("Mirror, Horizontal", "Transform", VideoEffectKind.MirrorHorizontal, "Mirror, Horizontal", ("flipHorizontal", 1), ("flipVertical", 0)),
        Make("Mirror, Vertical", "Transform", VideoEffectKind.MirrorHorizontal, "Mirror, Vertical", ("flipHorizontal", 0), ("flipVertical", 1)),
        Make("Rotate 90", "Transform", VideoEffectKind.Rotate, "Rotate 90", ("angle", 90), ("spinTurns", 0)),
        Make("Rotate 180", "Transform", VideoEffectKind.Rotate, "Rotate 180", ("angle", 180), ("spinTurns", 0)),
        Make("Rotate 270", "Transform", VideoEffectKind.Rotate, "Rotate 270", ("angle", 270), ("spinTurns", 0)),
        Make("Spin 360", "Transform", VideoEffectKind.Rotate, "Spin 360", ("angle", 0), ("spinTurns", 1)),

        // Classic Pan & Zoom (Ken Burns — all 19 WMM 6.0 presets)
        Make("Ease In", "Pan & Zoom", VideoEffectKind.PanZoom, "Ease In", ("startZoom", 100), ("endZoom", 130), ("startX", 0), ("startY", 0), ("endX", 0), ("endY", 0)),
        Make("Ease Out", "Pan & Zoom", VideoEffectKind.PanZoom, "Ease Out", ("startZoom", 130), ("endZoom", 100), ("startX", 0), ("startY", 0), ("endX", 0), ("endY", 0)),
        Make("Zoom In, to Upper Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom In, to Upper Right", ("startZoom", 100), ("endZoom", 150), ("startX", 0), ("startY", 0), ("endX", 75), ("endY", -75)),
        Make("Zoom In, to Upper Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom In, to Upper Left", ("startZoom", 100), ("endZoom", 150), ("startX", 0), ("startY", 0), ("endX", -75), ("endY", -75)),
        Make("Zoom In, to Lower Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom In, to Lower Left", ("startZoom", 100), ("endZoom", 150), ("startX", 0), ("startY", 0), ("endX", -75), ("endY", 75)),
        Make("Zoom In, to Lower Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom In, to Lower Right", ("startZoom", 100), ("endZoom", 150), ("startX", 0), ("startY", 0), ("endX", 75), ("endY", 75)),
        Make("Zoom Out, from Upper Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom Out, from Upper Right", ("startZoom", 150), ("endZoom", 100), ("startX", 75), ("startY", -75), ("endX", 0), ("endY", 0)),
        Make("Zoom Out, from Upper Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom Out, from Upper Left", ("startZoom", 150), ("endZoom", 100), ("startX", -75), ("startY", -75), ("endX", 0), ("endY", 0)),
        Make("Zoom Out, from Lower Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom Out, from Lower Left", ("startZoom", 150), ("endZoom", 100), ("startX", -75), ("startY", 75), ("endX", 0), ("endY", 0)),
        Make("Zoom Out, from Lower Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom Out, from Lower Right", ("startZoom", 150), ("endZoom", 100), ("startX", 75), ("startY", 75), ("endX", 0), ("endY", 0)),
        Make("Zoom, Focus Upper Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom, Focus Upper Right", ("startZoom", 115), ("endZoom", 160), ("startX", 60), ("startY", -60), ("endX", 85), ("endY", -85)),
        Make("Zoom, Focus Upper Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom, Focus Upper Left", ("startZoom", 115), ("endZoom", 160), ("startX", -60), ("startY", -60), ("endX", -85), ("endY", -85)),
        Make("Zoom, Focus Lower Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom, Focus Lower Left", ("startZoom", 115), ("endZoom", 160), ("startX", -60), ("startY", 60), ("endX", -85), ("endY", 85)),
        Make("Zoom, Focus Lower Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Zoom, Focus Lower Right", ("startZoom", 115), ("endZoom", 160), ("startX", 60), ("startY", 60), ("endX", 85), ("endY", 85)),
        Make("Pan, Down and Zoom Out", "Pan & Zoom", VideoEffectKind.PanZoom, "Pan, Down and Zoom Out", ("startZoom", 150), ("endZoom", 110), ("startX", 0), ("startY", -80), ("endX", 0), ("endY", 80)),
        Make("Pan, Left to Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Pan, Left to Right", ("startZoom", 135), ("endZoom", 135), ("startX", -90), ("startY", 0), ("endX", 90), ("endY", 0)),
        Make("Pan, Upper Left to Lower Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Pan, Upper Left to Lower Right", ("startZoom", 145), ("endZoom", 145), ("startX", -85), ("startY", -85), ("endX", 85), ("endY", 85)),
        Make("Pan, Upper Right to Upper Left", "Pan & Zoom", VideoEffectKind.PanZoom, "Pan, Upper Right to Upper Left", ("startZoom", 140), ("endZoom", 140), ("startX", 85), ("startY", -60), ("endX", -85), ("endY", -60)),
        Make("Pan, Upper Left to Upper Right", "Pan & Zoom", VideoEffectKind.PanZoom, "Pan, Upper Left to Upper Right", ("startZoom", 140), ("endZoom", 140), ("startX", -85), ("startY", -60), ("endX", 85), ("endY", -60))
    ];
}

/// <summary>
/// Data-driven configuration for a single video effect clip on the Effects track.
/// </summary>
public sealed class EffectConfig
{
    public VideoEffectKind Kind { get; set; }
    public string? PresetName { get; set; }
    public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public double GetParam(string key, double? fallback = null)
    {
        if (Parameters.TryGetValue(key, out double val))
            return ClampToSpec(key, val);

        foreach (var spec in EffectCatalog.GetParameters(Kind))
        {
            if (string.Equals(spec.Key, key, StringComparison.OrdinalIgnoreCase))
                return spec.DefaultValue;
        }
        return fallback ?? 0.0;
    }

    public void SetParam(string key, double value)
    {
        Parameters[key] = ClampToSpec(key, value);
    }

    private double ClampToSpec(string key, double value)
    {
        foreach (var spec in EffectCatalog.GetParameters(Kind))
        {
            if (string.Equals(spec.Key, key, StringComparison.OrdinalIgnoreCase))
                return Math.Clamp(value, spec.Min, spec.Max);
        }
        return value;
    }

    public string FormatSummary()
    {
        string name = !string.IsNullOrWhiteSpace(PresetName)
            ? PresetName!
            : AddClipEffectCommand.FormatEffectName(Kind);
        var primary = EffectCatalog.GetPrimaryParameter(Kind);
        if (primary is null || primary.IsBoolean) return name;
        double v = GetParam(primary.Key);
        return $"{name} ({v:0.#}{primary.Unit})";
    }

    public EffectConfig Clone()
    {
        var copy = new EffectConfig { Kind = Kind, PresetName = PresetName };
        foreach (var kv in Parameters)
            copy.Parameters[kv.Key] = kv.Value;
        return copy;
    }
}

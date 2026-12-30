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
/// Registry of data-driven parameter schemas for every VideoEffectKind.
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
        ]
    };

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
        {
            cfg.Parameters[spec.Key] = spec.DefaultValue;
        }
        return cfg;
    }
}

/// <summary>
/// Data-driven configuration for a single video effect clip on the Effects track.
/// </summary>
public sealed class EffectConfig
{
    public VideoEffectKind Kind { get; set; }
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
        string name = AddClipEffectCommand.FormatEffectName(Kind);
        var primary = EffectCatalog.GetPrimaryParameter(Kind);
        if (primary is null || primary.IsBoolean) return name;
        double v = GetParam(primary.Key);
        return $"{name} ({v:0}{primary.Unit})";
    }

    public EffectConfig Clone()
    {
        var copy = new EffectConfig { Kind = Kind };
        foreach (var kv in Parameters)
            copy.Parameters[kv.Key] = kv.Value;
        return copy;
    }
}

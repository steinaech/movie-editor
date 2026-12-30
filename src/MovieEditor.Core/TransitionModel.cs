namespace MovieEditor.Core;

/// <summary>
/// Describes a single configurable numeric or boolean parameter for a video transition
/// (used by the renderer, inspector controls, TransitionEditorDialog, and serialization).
/// </summary>
public sealed record TransitionParameterSpec(
    string Key,
    string Label,
    double Min,
    double Max,
    double DefaultValue,
    double Step,
    string Unit,
    bool IsBoolean = false);

/// <summary>
/// Registry of data-driven parameter schemas for every TransitionType.
/// </summary>
public static class TransitionCatalog
{
    private static readonly Dictionary<TransitionType, IReadOnlyList<TransitionParameterSpec>> Specs = new()
    {
        [TransitionType.Crossfade] =
        [
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.FadeThroughBlack] =
        [
            new("holdBlack", "Black Hold", 0, 50, 10, 1, "%"),
            new("easing", "Smooth Easing", 0, 100, 35, 1, "%")
        ],
        [TransitionType.WipeLeft] =
        [
            new("feather", "Edge Softness", 0, 100, 12, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Reverse (Wipe Right)", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.WipeDown] =
        [
            new("feather", "Edge Softness", 0, 100, 12, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Reverse (Wipe Up)", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.SlideLeft] =
        [
            new("easing", "Smooth Easing", 0, 100, 40, 1, "%"),
            new("push", "Push Outgoing Clip", 0, 1, 1, 1, "", IsBoolean: true),
            new("reverse", "Reverse (Slide Right)", 0, 1, 0, 1, "", IsBoolean: true)
        ]
    };

    public static IReadOnlyList<TransitionParameterSpec> GetParameters(TransitionType kind) =>
        Specs.TryGetValue(kind, out var list) ? list : [];

    public static TransitionParameterSpec? GetPrimaryParameter(TransitionType kind)
    {
        var list = GetParameters(kind);
        return list.Count > 0 ? list[0] : null;
    }

    public static TransitionConfig CreateDefault(TransitionType kind)
    {
        var cfg = new TransitionConfig { Kind = kind };
        foreach (var spec in GetParameters(kind))
        {
            cfg.Parameters[spec.Key] = spec.DefaultValue;
        }
        return cfg;
    }
}

/// <summary>
/// Data-driven configuration for a transition on an incoming video clip.
/// </summary>
public sealed class TransitionConfig
{
    public TransitionType Kind { get; set; } = TransitionType.Crossfade;
    public Dictionary<string, double> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public double GetParam(string key, double? fallback = null)
    {
        if (Parameters.TryGetValue(key, out double val))
            return ClampToSpec(key, val);

        foreach (var spec in TransitionCatalog.GetParameters(Kind))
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
        foreach (var spec in TransitionCatalog.GetParameters(Kind))
        {
            if (string.Equals(spec.Key, key, StringComparison.OrdinalIgnoreCase))
                return Math.Clamp(value, spec.Min, spec.Max);
        }
        return value;
    }

    public string FormatLabel(long durationFlicks)
    {
        string name = SetTransitionCommand.FormatTransitionName(Kind);
        if (Kind == TransitionType.WipeLeft && GetParam("reverse") >= 0.5) name = "Wipe Right";
        else if (Kind == TransitionType.WipeDown && GetParam("reverse") >= 0.5) name = "Wipe Up";
        else if (Kind == TransitionType.SlideLeft && GetParam("reverse") >= 0.5) name = "Slide Right";
        return $"{name} {Flicks.ToSeconds(durationFlicks):0.0}s";
    }

    public TransitionConfig Clone()
    {
        var copy = new TransitionConfig { Kind = Kind };
        foreach (var kv in Parameters)
            copy.Parameters[kv.Key] = kv.Value;
        return copy;
    }
}

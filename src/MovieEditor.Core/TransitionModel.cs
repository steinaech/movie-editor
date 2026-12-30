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
/// A named gallery entry (covering all 63 classic Windows Movie Maker 6.0 transitions)
/// backed by a data-driven TransitionConfig.
/// </summary>
public sealed record TransitionPreset(
    string DisplayName,
    string Category,
    TransitionConfig Config,
    string? WmmGuid = null);

/// <summary>
/// Registry of data-driven parameter schemas and classic Windows Movie Maker 6.0 transition presets.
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
            new("feather", "Edge Softness", 0, 150, 12, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Reverse (Wipe Right)", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.WipeDown] =
        [
            new("feather", "Edge Softness", 0, 150, 12, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Reverse (Wipe Up)", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.SlideLeft] =
        [
            new("easing", "Smooth Easing", 0, 100, 40, 1, "%"),
            new("push", "Push Outgoing Clip", 0, 1, 1, 1, "", IsBoolean: true),
            new("reverse", "Reverse Direction", 0, 1, 0, 1, "", IsBoolean: true),
            new("vertical", "Vertical (Up / Down)", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Dissolve] =
        [
            new("grainSize", "Grain Size", 1, 24, 3, 1, "px"),
            new("vertical", "Vertical Streaks", 0, 1, 0, 1, "", IsBoolean: true),
            new("easing", "Smooth Easing", 0, 100, 20, 1, "%")
        ],
        [TransitionType.PixelateTransition] =
        [
            new("maxBlock", "Max Pixel Size", 8, 64, 32, 2, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.Bars] =
        [
            new("count", "Bar Count", 4, 32, 12, 1, ""),
            new("vertical", "Vertical Bars", 0, 1, 1, 1, "", IsBoolean: true),
            new("easing", "Smooth Easing", 0, 100, 25, 1, "%")
        ],
        [TransitionType.Checkerboard] =
        [
            new("columns", "Columns", 3, 20, 8, 1, ""),
            new("rows", "Rows", 2, 16, 6, 1, ""),
            new("easing", "Smooth Easing", 0, 100, 20, 1, "%")
        ],
        [TransitionType.SplitHorizontal] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Close Inward", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.SplitVertical] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Close Inward", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.DiagonalWipe] =
        [
            new("feather", "Edge Softness", 0, 100, 10, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Reverse Corner", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.DiagonalBoxOut] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Box In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.DiagonalCrossOut] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Cross In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.BowTie] =
        [
            new("vertical", "Vertical Bow Tie", 0, 1, 0, 1, "", IsBoolean: true),
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Reverse", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.FilledV] =
        [
            new("direction", "Direction (0=Down,1=Up,2=Left,3=Right)", 0, 3, 0, 1, ""),
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.ZigZag] =
        [
            new("vertical", "Vertical Zig Zag", 0, 1, 0, 1, "", IsBoolean: true),
            new("teeth", "Zig Zag Teeth", 3, 16, 6, 1, ""),
            new("feather", "Edge Softness", 0, 60, 6, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 25, 1, "%")
        ],
        [TransitionType.Inset] =
        [
            new("corner", "Corner (0=DR,1=DL,2=UL,3=UR)", 0, 3, 0, 1, ""),
            new("feather", "Edge Softness", 0, 60, 6, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.Rectangle] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Shrink In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Diamond] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Shrink In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Circle] =
        [
            new("tiles", "Grid Tiles", 1, 8, 1, 1, ""),
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Iris Close", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Eye] =
        [
            new("feather", "Edge Softness", 0, 80, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Close Eye", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Star] =
        [
            new("points", "Star Points", 4, 8, 5, 1, ""),
            new("tiles", "Grid Tiles", 1, 6, 1, 1, ""),
            new("feather", "Edge Softness", 0, 60, 6, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Shrink In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Heart] =
        [
            new("feather", "Edge Softness", 0, 60, 8, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Shrink In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Keyhole] =
        [
            new("feather", "Edge Softness", 0, 60, 6, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%"),
            new("reverse", "Shrink In", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Wheel] =
        [
            new("spokes", "Spokes", 1, 12, 4, 1, ""),
            new("feather", "Edge Softness", 0, 40, 4, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 25, 1, "%"),
            new("reverse", "Counter-Clockwise", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Sweep] =
        [
            new("outward", "Sweep Out (Off = Sweep In)", 0, 1, 0, 1, "", IsBoolean: true),
            new("feather", "Edge Softness", 0, 40, 6, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.Fan] =
        [
            new("mode", "Style (0=In,1=Out,2=Vert,3=Door)", 0, 3, 0, 1, ""),
            new("feather", "Edge Softness", 0, 40, 6, 1, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.ShrinkIn] =
        [
            new("easing", "Smooth Easing", 0, 100, 40, 1, "%"),
            new("reverse", "Grow Incoming", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Spin] =
        [
            new("turns", "Spins", 0.5, 3, 1, 0.5, "x"),
            new("easing", "Smooth Easing", 0, 100, 35, 1, "%"),
            new("reverse", "Counter-Clockwise", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Flip] =
        [
            new("easing", "Smooth Easing", 0, 100, 40, 1, "%"),
            new("reverse", "Flip Left", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.Roll] =
        [
            new("easing", "Smooth Easing", 0, 100, 35, 1, "%"),
            new("reverse", "Reverse Roll", 0, 1, 0, 1, "", IsBoolean: true)
        ],
        [TransitionType.PageCurl] =
        [
            new("fromLeft", "Curl Up Left", 0, 1, 0, 1, "", IsBoolean: true),
            new("curlRadius", "Curl Size", 15, 120, 55, 5, "px"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ],
        [TransitionType.Shatter] =
        [
            new("direction", "Style (0=In,1=Right,2=UL,3=UR)", 0, 3, 0, 1, ""),
            new("pieces", "Shard Grid", 4, 14, 7, 1, ""),
            new("easing", "Smooth Easing", 0, 100, 20, 1, "%")
        ],
        [TransitionType.Whirlwind] =
        [
            new("fromTop", "From Top", 0, 1, 0, 1, "", IsBoolean: true),
            new("twist", "Swirl Twist", 1, 8, 4, 0.5, "x"),
            new("easing", "Smooth Easing", 0, 100, 30, 1, "%")
        ]
    };

    private static readonly Lazy<IReadOnlyList<TransitionPreset>> LazyPresets = new(BuildPresets);

    public static IReadOnlyList<TransitionPreset> Presets => LazyPresets.Value;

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
            cfg.Parameters[spec.Key] = spec.DefaultValue;
        return cfg;
    }

    public static TransitionConfig? TryCreateFromWmmGuid(string? guidOrName)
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

    private static TransitionPreset Make(string name, string category, TransitionType kind, string? wmmGuid, params (string Key, double Val)[] overrides)
    {
        TransitionConfig cfg = CreateDefault(kind);
        cfg.PresetName = name;
        foreach (var (k, v) in overrides)
            cfg.SetParam(k, v);
        return new TransitionPreset(name, category, cfg, wmmGuid ?? name);
    }

    /// <summary>
    /// Complete catalog of all 63 classic Windows Movie Maker 6.0 transitions (plus Fade Through Black &amp; Wipe Left).
    /// </summary>
    private static IReadOnlyList<TransitionPreset> BuildPresets() =>
    [
        // Fades & Dissolves
        Make("Crossfade (Fade)", "Fades & Dissolves", TransitionType.Crossfade, "Fade"),
        Make("Fade Through Black", "Fades & Dissolves", TransitionType.FadeThroughBlack, "Fade Through Black"),
        Make("Dissolve", "Fades & Dissolves", TransitionType.Dissolve, "Dissolve", ("grainSize", 2), ("vertical", 0)),
        Make("Dissolve, Rough", "Fades & Dissolves", TransitionType.Dissolve, "Dissolve, Rough", ("grainSize", 8), ("vertical", 0)),
        Make("Dissolve, Vertical", "Fades & Dissolves", TransitionType.Dissolve, "Dissolve, Vertical", ("grainSize", 4), ("vertical", 1)),
        Make("Pixelate Transition", "Fades & Dissolves", TransitionType.PixelateTransition, "Pixelate Transition"),

        // Wipes & Reveals
        Make("Wipe, Normal Right", "Wipes & Reveals", TransitionType.WipeLeft, "Wipe, Normal Right", ("feather", 36), ("reverse", 1)),
        Make("Wipe, Narrow Right", "Wipes & Reveals", TransitionType.WipeLeft, "Wipe, Narrow Right", ("feather", 8), ("reverse", 1)),
        Make("Wipe, Wide Right", "Wipes & Reveals", TransitionType.WipeLeft, "Wipe, Wide Right", ("feather", 110), ("reverse", 1)),
        Make("Wipe Left", "Wipes & Reveals", TransitionType.WipeLeft, "Wipe Left", ("feather", 12), ("reverse", 0)),
        Make("Wipe, Normal Down", "Wipes & Reveals", TransitionType.WipeDown, "Wipe, Normal Down", ("feather", 36), ("reverse", 0)),
        Make("Wipe, Narrow Down", "Wipes & Reveals", TransitionType.WipeDown, "Wipe, Narrow Down", ("feather", 8), ("reverse", 0)),
        Make("Wipe, Wide Down", "Wipes & Reveals", TransitionType.WipeDown, "Wipe, Wide Down", ("feather", 110), ("reverse", 0)),
        Make("Reveal, Right", "Wipes & Reveals", TransitionType.WipeLeft, "Reveal, Right", ("feather", 0), ("reverse", 1)),
        Make("Reveal, Down", "Wipes & Reveals", TransitionType.WipeDown, "Reveal, Down", ("feather", 0), ("reverse", 0)),
        Make("Bars", "Wipes & Reveals", TransitionType.Bars, "Bars", ("count", 12), ("vertical", 1)),
        Make("Checkerboard, Across", "Wipes & Reveals", TransitionType.Checkerboard, "Checkerboard, Across", ("columns", 8), ("rows", 6)),
        Make("Split, Horizontal", "Wipes & Reveals", TransitionType.SplitHorizontal, "Split, Horizontal"),
        Make("Split, Vertical", "Wipes & Reveals", TransitionType.SplitVertical, "Split, Vertical"),
        Make("Diagonal, Down Right", "Wipes & Reveals", TransitionType.DiagonalWipe, "Diagonal, Down Right"),
        Make("Diagonal, Box Out", "Wipes & Reveals", TransitionType.DiagonalBoxOut, "Diagonal, Box Out"),
        Make("Diagonal, Cross Out", "Wipes & Reveals", TransitionType.DiagonalCrossOut, "Diagonal, Cross Out"),
        Make("Bow Tie, Horizontal", "Wipes & Reveals", TransitionType.BowTie, "Bow Tie, Horizontal", ("vertical", 0)),
        Make("Bow Tie, Vertical", "Wipes & Reveals", TransitionType.BowTie, "Bow Tie, Vertical", ("vertical", 1)),
        Make("Filled V, Down", "Wipes & Reveals", TransitionType.FilledV, "Filled V, Down", ("direction", 0)),
        Make("Filled V, Up", "Wipes & Reveals", TransitionType.FilledV, "Filled V, Up", ("direction", 1)),
        Make("Filled V, Left", "Wipes & Reveals", TransitionType.FilledV, "Filled V, Left", ("direction", 2)),
        Make("Filled V, Right", "Wipes & Reveals", TransitionType.FilledV, "Filled V, Right", ("direction", 3)),
        Make("Zig Zag, Horizontal", "Wipes & Reveals", TransitionType.ZigZag, "Zig Zag, Horizontal", ("vertical", 0)),
        Make("Zig Zag, Vertical", "Wipes & Reveals", TransitionType.ZigZag, "Zig Zag, Vertical", ("vertical", 1)),

        // Classic Shapes & Insets
        Make("Inset, Down Right", "Shapes & Insets", TransitionType.Inset, "Inset, Down Right", ("corner", 0)),
        Make("Inset, Down Left", "Shapes & Insets", TransitionType.Inset, "Inset, Down Left", ("corner", 1)),
        Make("Inset, Up Left", "Shapes & Insets", TransitionType.Inset, "Inset, Up Left", ("corner", 2)),
        Make("Inset, Up Right", "Shapes & Insets", TransitionType.Inset, "Inset, Up Right", ("corner", 3)),
        Make("Rectangle", "Shapes & Insets", TransitionType.Rectangle, "Rectangle"),
        Make("Diamond", "Shapes & Insets", TransitionType.Diamond, "Diamond"),
        Make("Circle", "Shapes & Insets", TransitionType.Circle, "Circle", ("tiles", 1), ("reverse", 0)),
        Make("Circles", "Shapes & Insets", TransitionType.Circle, "Circles", ("tiles", 4), ("reverse", 0)),
        Make("Iris", "Shapes & Insets", TransitionType.Circle, "Iris", ("tiles", 1), ("reverse", 1)),
        Make("Eye", "Shapes & Insets", TransitionType.Eye, "Eye"),
        Make("Star, 5 Points", "Shapes & Insets", TransitionType.Star, "Star, 5 Points", ("points", 5), ("tiles", 1)),
        Make("Stars, 5 Points", "Shapes & Insets", TransitionType.Star, "Stars, 5 Points", ("points", 5), ("tiles", 4)),
        Make("Heart", "Shapes & Insets", TransitionType.Heart, "Heart"),
        Make("Keyhole", "Shapes & Insets", TransitionType.Keyhole, "Keyhole"),

        // Radial, Wheel & Fan
        Make("Wheel, 4 Spokes", "Radial & Fan", TransitionType.Wheel, "Wheel, 4 Spokes", ("spokes", 4)),
        Make("Sweep, In", "Radial & Fan", TransitionType.Sweep, "Sweep, In", ("outward", 0)),
        Make("Sweep, Out", "Radial & Fan", TransitionType.Sweep, "Sweep, Out", ("outward", 1)),
        Make("Fan, In", "Radial & Fan", TransitionType.Fan, "Fan, In", ("mode", 0)),
        Make("Fan, Out", "Radial & Fan", TransitionType.Fan, "Fan, Out", ("mode", 1)),
        Make("Fan, In, Vertical", "Radial & Fan", TransitionType.Fan, "Fan, In, Vertical", ("mode", 2)),
        Make("Swinging Door, Bottom", "Radial & Fan", TransitionType.Fan, "Swinging Door, Bottom", ("mode", 3)),

        // 2D / 3D Motion & Iconic Classics
        Make("Slide", "3D & Motion", TransitionType.SlideLeft, "Slide", ("push", 1), ("reverse", 0), ("vertical", 0)),
        Make("Slide, Up Center", "3D & Motion", TransitionType.SlideLeft, "Slide, Up Center", ("push", 1), ("reverse", 0), ("vertical", 1)),
        Make("Shrink, In", "3D & Motion", TransitionType.ShrinkIn, "Shrink, In"),
        Make("Spin", "3D & Motion", TransitionType.Spin, "Spin"),
        Make("Flip, Right", "3D & Motion", TransitionType.Flip, "Flip, Right", ("reverse", 0)),
        Make("Roll", "3D & Motion", TransitionType.Roll, "Roll"),
        Make("Page Curl, Up Right", "3D & Motion", TransitionType.PageCurl, "Page Curl, Up Right", ("fromLeft", 0)),
        Make("Page Curl, Up Left", "3D & Motion", TransitionType.PageCurl, "Page Curl, Up Left", ("fromLeft", 1)),
        Make("Shatter, In", "3D & Motion", TransitionType.Shatter, "Shatter, In", ("direction", 0)),
        Make("Shatter, Right", "3D & Motion", TransitionType.Shatter, "Shatter, Right", ("direction", 1)),
        Make("Shatter, Up Left", "3D & Motion", TransitionType.Shatter, "Shatter, Up Left", ("direction", 2)),
        Make("Shatter, Up Right", "3D & Motion", TransitionType.Shatter, "Shatter, Up Right", ("direction", 3)),
        Make("Whirlwind", "3D & Motion", TransitionType.Whirlwind, "Whirlwind", ("fromTop", 0)),
        Make("Whirlwind from top", "3D & Motion", TransitionType.Whirlwind, "Whirlwind from top", ("fromTop", 1))
    ];
}

/// <summary>
/// Data-driven configuration for a transition on an incoming video clip.
/// </summary>
public sealed class TransitionConfig
{
    public TransitionType Kind { get; set; } = TransitionType.Crossfade;
    public string? PresetName { get; set; }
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
        string name = !string.IsNullOrWhiteSpace(PresetName)
            ? PresetName!
            : SetTransitionCommand.FormatTransitionName(Kind);
        if (string.IsNullOrWhiteSpace(PresetName))
        {
            if (Kind == TransitionType.WipeLeft && GetParam("reverse") >= 0.5) name = "Wipe Right";
            else if (Kind == TransitionType.WipeDown && GetParam("reverse") >= 0.5) name = "Wipe Up";
            else if (Kind == TransitionType.SlideLeft && GetParam("reverse") >= 0.5) name = "Slide Right";
        }
        return $"{name} {Flicks.ToSeconds(durationFlicks):0.0}s";
    }

    public TransitionConfig Clone()
    {
        var copy = new TransitionConfig { Kind = Kind, PresetName = PresetName };
        foreach (var kv in Parameters)
            copy.Parameters[kv.Key] = kv.Value;
        return copy;
    }
}

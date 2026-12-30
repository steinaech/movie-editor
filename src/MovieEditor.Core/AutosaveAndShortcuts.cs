using System.Text.Json;

namespace MovieEditor.Core;

/// <summary>
/// Manages periodic autosave and crash recovery without touching the user's saved project file.
/// </summary>
public sealed class AutosaveManager
{
    public string AutosaveFilePath { get; }
    public string MetadataFilePath { get; }

    public AutosaveManager(string? directory = null)
    {
        string dir = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "movie-editor",
            "autosave");
        Directory.CreateDirectory(dir);
        AutosaveFilePath = Path.Combine(dir, "recovery.meproj");
        MetadataFilePath = Path.Combine(dir, "recovery.meta.json");
    }

    public bool HasRecoveryFile => File.Exists(AutosaveFilePath) && new FileInfo(AutosaveFilePath).Length > 0;

    public void WriteAutosave(Project project, string? originalProjectPath)
    {
        ProjectSerializer.SaveToFile(project, AutosaveFilePath);
        string meta = JsonSerializer.Serialize(new RecoveryMeta(originalProjectPath, DateTime.UtcNow));
        string tmp = MetadataFilePath + ".tmp";
        File.WriteAllText(tmp, meta);
        File.Move(tmp, MetadataFilePath, overwrite: true);
    }

    public (Project Project, string? OriginalProjectPath, DateTime SavedUtc) LoadRecovery()
    {
        Project project = ProjectSerializer.LoadFromFile(AutosaveFilePath);
        string? origPath = null;
        DateTime savedUtc = File.GetLastWriteTimeUtc(AutosaveFilePath);

        if (File.Exists(MetadataFilePath))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<RecoveryMeta>(File.ReadAllText(MetadataFilePath));
                if (meta is not null)
                {
                    origPath = meta.OriginalProjectPath;
                    savedUtc = meta.SavedUtc;
                }
            }
            catch { }
        }

        return (project, origPath, savedUtc);
    }

    public void ClearRecovery()
    {
        try { if (File.Exists(AutosaveFilePath)) File.Delete(AutosaveFilePath); } catch { }
        try { if (File.Exists(MetadataFilePath)) File.Delete(MetadataFilePath); } catch { }
    }

    private sealed record RecoveryMeta(string? OriginalProjectPath, DateTime SavedUtc);
}

public enum ShortcutAction
{
    PlayPause,
    StepPreviousFrame,
    StepNextFrame,
    JumpToStart,
    JumpToEnd,
    Split,
    Delete,
    DeleteAndCloseUp,
    Undo,
    Redo,
    Save,
    Open,
    ImportMedia,
    ExportMovie,
    ToggleSlipMode,
    CloseAllGaps,
    ZoomIn,
    ZoomOut,
    ZoomToFit
}

/// <summary>
/// Stores user-remappable keyboard shortcuts in plain text ("Ctrl+Z", "Shift+Delete", "Space", "S", etc.).
/// </summary>
public sealed class ShortcutConfig
{
    public Dictionary<ShortcutAction, string> Bindings { get; set; } = CreateDefaults();

    public static Dictionary<ShortcutAction, string> CreateDefaults() => new()
    {
        [ShortcutAction.PlayPause] = "Space",
        [ShortcutAction.StepPreviousFrame] = "Left",
        [ShortcutAction.StepNextFrame] = "Right",
        [ShortcutAction.JumpToStart] = "Home",
        [ShortcutAction.JumpToEnd] = "End",
        [ShortcutAction.Split] = "S",
        [ShortcutAction.Delete] = "Delete",
        [ShortcutAction.DeleteAndCloseUp] = "Shift+Delete",
        [ShortcutAction.Undo] = "Ctrl+Z",
        [ShortcutAction.Redo] = "Ctrl+Y",
        [ShortcutAction.Save] = "Ctrl+S",
        [ShortcutAction.Open] = "Ctrl+O",
        [ShortcutAction.ImportMedia] = "Ctrl+I",
        [ShortcutAction.ExportMovie] = "Ctrl+E",
        [ShortcutAction.ToggleSlipMode] = "Alt+S",
        [ShortcutAction.CloseAllGaps] = "Ctrl+Shift+G",
        [ShortcutAction.ZoomIn] = "Ctrl+OemPlus",
        [ShortcutAction.ZoomOut] = "Ctrl+OemMinus",
        [ShortcutAction.ZoomToFit] = "Ctrl+D0"
    };

    public static string GetDefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "movie-editor",
        "shortcuts.json");

    public static ShortcutConfig Load(string? path = null)
    {
        string file = path ?? GetDefaultPath();
        var cfg = new ShortcutConfig();
        if (!File.Exists(file)) return cfg;

        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<ShortcutAction, string>>(File.ReadAllText(file));
            if (loaded is not null)
            {
                foreach (var kv in loaded)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                        cfg.Bindings[kv.Key] = kv.Value;
                }
            }
        }
        catch { }

        return cfg;
    }

    public void Save(string? path = null)
    {
        string file = path ?? GetDefaultPath();
        string? dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(file, JsonSerializer.Serialize(Bindings, new JsonSerializerOptions { WriteIndented = true }));
    }

    public string GetGesture(ShortcutAction action) =>
        Bindings.TryGetValue(action, out var g) ? g : string.Empty;

    public ShortcutAction? MatchGesture(string normalizedGesture)
    {
        foreach (var kv in Bindings)
        {
            if (string.Equals(kv.Value, normalizedGesture, StringComparison.OrdinalIgnoreCase))
                return kv.Key;
        }
        return null;
    }
}

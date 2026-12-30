using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using MovieEditor.Core;

namespace MovieEditor.App;

public partial class ShortcutsDialog : Window
{
    private readonly ObservableCollection<ShortcutRow> _rows = [];
    private ShortcutRow? _capturingRow;

    public ShortcutConfig ResultConfig { get; }

    public ShortcutsDialog(ShortcutConfig current)
    {
        InitializeComponent();
        ResultConfig = new ShortcutConfig { Bindings = new Dictionary<ShortcutAction, string>(current.Bindings) };
        ShortcutsList.ItemsSource = _rows;
        RefreshRows();
    }

    private void RefreshRows()
    {
        _rows.Clear();
        foreach (ShortcutAction action in Enum.GetValues<ShortcutAction>())
        {
            _rows.Add(new ShortcutRow(action, FormatActionName(action), ResultConfig.GetGesture(action)));
        }
    }

    private void Rebind_Click(object sender, RoutedEventArgs e)
    {
        if (ShortcutsList.SelectedItem is not ShortcutRow row) return;
        _capturingRow = row;
        PromptText.Text = $"Press a new key combination for \"{row.ActionName}\" (Esc to cancel)...";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingRow is null) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        e.Handled = true;
        if (key == Key.Escape)
        {
            _capturingRow = null;
            PromptText.Text = "Rebind cancelled.";
            return;
        }

        string gesture = FormatKeyGesture(key, Keyboard.Modifiers);
        ResultConfig.Bindings[_capturingRow.Action] = gesture;
        _capturingRow = null;
        PromptText.Text = $"Bound to {gesture}. Click Save to keep changes.";
        RefreshRows();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ResultConfig.Bindings = ShortcutConfig.CreateDefaults();
        _capturingRow = null;
        PromptText.Text = "Defaults restored. Click Save to apply.";
        RefreshRows();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    public static string FormatKeyGesture(Key key, ModifierKeys mods)
    {
        var parts = new List<string>();
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    private static string FormatActionName(ShortcutAction action) => action switch
    {
        ShortcutAction.PlayPause => "Play / Pause",
        ShortcutAction.StepPreviousFrame => "Previous Frame",
        ShortcutAction.StepNextFrame => "Next Frame",
        ShortcutAction.JumpToStart => "Jump to Start",
        ShortcutAction.JumpToEnd => "Jump to End",
        ShortcutAction.Split => "Split Clip",
        ShortcutAction.Delete => "Delete Clip / Close Gap",
        ShortcutAction.DeleteAndCloseUp => "Delete and Close Up",
        ShortcutAction.Undo => "Undo",
        ShortcutAction.Redo => "Redo",
        ShortcutAction.Save => "Save Project",
        ShortcutAction.Open => "Open Project",
        ShortcutAction.ImportMedia => "Import Media",
        ShortcutAction.ExportMovie => "Save Movie (Export)",
        ShortcutAction.ToggleSlipMode => "Toggle Slip Mode",
        ShortcutAction.CloseAllGaps => "Close All Gaps",
        ShortcutAction.ZoomIn => "Zoom In Timeline",
        ShortcutAction.ZoomOut => "Zoom Out Timeline",
        ShortcutAction.ZoomToFit => "Zoom to Fit",
        _ => action.ToString()
    };

    private sealed record ShortcutRow(ShortcutAction Action, string ActionName, string Gesture);
}

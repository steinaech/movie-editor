namespace MovieEditor.Core;

public interface IEditCommand
{
    string Description { get; }
    void Execute(Project project);
    void Undo(Project project);
}

public sealed class UndoStack
{
    private readonly Stack<IEditCommand> _undo = new();
    private readonly Stack<IEditCommand> _redo = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? NextUndoDescription => _undo.Count > 0 ? _undo.Peek().Description : null;
    public string? NextRedoDescription => _redo.Count > 0 ? _redo.Peek().Description : null;

    public void Execute(IEditCommand command, Project project)
    {
        command.Execute(project);
        _undo.Push(command);
        _redo.Clear();
    }

    public bool Undo(Project project)
    {
        if (_undo.Count == 0) return false;
        var cmd = _undo.Pop();
        cmd.Undo(project);
        _redo.Push(cmd);
        return true;
    }

    public bool Redo(Project project)
    {
        if (_redo.Count == 0) return false;
        var cmd = _redo.Pop();
        cmd.Execute(project);
        _undo.Push(cmd);
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}

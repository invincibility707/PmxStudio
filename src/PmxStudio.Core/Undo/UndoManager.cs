using PmxStudio.Core.Models;

namespace PmxStudio.Core.Undo;

public interface IUndoCommand
{
    string Description { get; }
    DateTime Timestamp { get; }
    bool RequiresFullRebuild { get; }
    void Execute();
    void Undo();
}

public sealed class DelegateUndoCommand(
    string description,
    Action execute,
    Action undo,
    bool requiresFullRebuild = false) : IUndoCommand
{
    public string Description { get; } = description;
    public DateTime Timestamp { get; } = DateTime.Now;
    public bool RequiresFullRebuild { get; } = requiresFullRebuild;

    public void Execute() => execute();
    public void Undo() => undo();
}

public sealed class VertexDeltaCommand : IUndoCommand
{
    private readonly PmxDocument _doc;
    private readonly int[] _indices;
    private readonly PmxVertex[] _before;
    private readonly PmxVertex[] _after;

    public string Description { get; }
    public DateTime Timestamp { get; } = DateTime.Now;
    public bool RequiresFullRebuild => false;

    public VertexDeltaCommand(
        PmxDocument doc,
        string description,
        int[] indices,
        PmxVertex[] before,
        PmxVertex[] after)
    {
        _doc = doc;
        Description = description;
        _indices = indices;
        _before = before;
        _after = after;
    }

    public void Execute()
    {
        for (int i = 0; i < _indices.Length; i++)
        {
            int idx = _indices[i];
            if ((uint)idx < (uint)_doc.Vertices.Length)
                _doc.Vertices[idx] = _after[i];
        }
        _doc.IsDirty = true;
    }

    public void Undo()
    {
        for (int i = 0; i < _indices.Length; i++)
        {
            int idx = _indices[i];
            if ((uint)idx < (uint)_doc.Vertices.Length)
                _doc.Vertices[idx] = _before[i];
        }
        _doc.IsDirty = true;
    }
}

public sealed class DocumentSnapshotCommand : IUndoCommand
{
    private readonly PmxDocument _target;
    private readonly PmxDocument _before;
    private readonly PmxDocument _after;

    public string Description { get; }
    public DateTime Timestamp { get; } = DateTime.Now;
    public bool RequiresFullRebuild => true;

    public DocumentSnapshotCommand(PmxDocument target, string description, PmxDocument beforeSnapshot, PmxDocument afterSnapshot)
    {
        _target = target;
        Description = description;
        _before = beforeSnapshot;
        _after = afterSnapshot;
    }

    public void Execute()
    {
        _target.CopyFrom(_after);
        _target.IsDirty = true;
    }

    public void Undo()
    {
        _target.CopyFrom(_before);
        _target.IsDirty = true;
    }
}

public sealed record UndoHistoryEntry(int Index, string Description, DateTime Timestamp, bool IsCurrent, bool IsFuture);

public sealed class UndoManager
{
    private readonly List<IUndoCommand> _commands = [];
    private int _cursor = -1; // index of last executed command

    public int MaxDepth { get; set; } = 200;
    public bool CanUndo => _cursor >= 0;
    public bool CanRedo => _cursor + 1 < _commands.Count;
    public int UndoCount => _cursor + 1;
    public int RedoCount => _commands.Count - _cursor - 1;

    public string? PeekUndoDescription() => CanUndo ? _commands[_cursor].Description : null;
    public string? PeekRedoDescription() => CanRedo ? _commands[_cursor + 1].Description : null;

    public event Action<bool>? HistoryChanged; // bool = requiresFullRebuild

    public void Clear()
    {
        _commands.Clear();
        _cursor = -1;
        HistoryChanged?.Invoke(false);
    }

    public void ExecuteAndPush(IUndoCommand command)
    {
        command.Execute();
        PushAlreadyExecuted(command);
    }

    public void PushAlreadyExecuted(IUndoCommand command)
    {
        if (_cursor + 1 < _commands.Count)
            _commands.RemoveRange(_cursor + 1, _commands.Count - _cursor - 1);

        _commands.Add(command);
        _cursor = _commands.Count - 1;

        while (_commands.Count > MaxDepth)
        {
            _commands.RemoveAt(0);
            _cursor--;
        }

        HistoryChanged?.Invoke(command.RequiresFullRebuild);
    }

    public bool Undo()
    {
        if (!CanUndo) return false;
        var cmd = _commands[_cursor];
        cmd.Undo();
        _cursor--;
        HistoryChanged?.Invoke(cmd.RequiresFullRebuild);
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo) return false;
        _cursor++;
        var cmd = _commands[_cursor];
        cmd.Execute();
        HistoryChanged?.Invoke(cmd.RequiresFullRebuild);
        return true;
    }

    public void JumpTo(int targetCursor)
    {
        targetCursor = Math.Clamp(targetCursor, -1, _commands.Count - 1);
        bool rebuild = false;
        while (_cursor > targetCursor)
        {
            var cmd = _commands[_cursor];
            cmd.Undo();
            rebuild |= cmd.RequiresFullRebuild;
            _cursor--;
        }
        while (_cursor < targetCursor)
        {
            _cursor++;
            var cmd = _commands[_cursor];
            cmd.Execute();
            rebuild |= cmd.RequiresFullRebuild;
        }
        HistoryChanged?.Invoke(rebuild);
    }

    public IReadOnlyList<UndoHistoryEntry> GetHistorySnapshot()
    {
        var list = new List<UndoHistoryEntry>(_commands.Count + 1)
        {
            new(-1, "初始打开状态", DateTime.MinValue, _cursor == -1, false)
        };
        for (int i = 0; i < _commands.Count; i++)
        {
            var c = _commands[i];
            list.Add(new UndoHistoryEntry(i, c.Description, c.Timestamp, i == _cursor, i > _cursor));
        }
        return list;
    }
}

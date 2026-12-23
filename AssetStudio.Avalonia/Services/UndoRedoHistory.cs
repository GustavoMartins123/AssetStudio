#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

public interface IUndoableEdit
{
    string Description { get; }

    void Undo();

    void Redo();

    bool TryMerge(IUndoableEdit next);
}

public sealed class UndoRedoHistory
{
    public const int DefaultCapacity = 50;

    private readonly LinkedList<IUndoableEdit> _undo = new();
    private readonly List<IUndoableEdit> _redo = new();
    private bool _mergeAllowed;

    public UndoRedoHistory(int capacity = DefaultCapacity)
    {
        Capacity = Math.Max(1, capacity);
    }

    public event Action? Changed;

    public int Capacity { get; }

    public int UndoCount => _undo.Count;

    public int RedoCount => _redo.Count;

    public bool IsApplying { get; private set; }

    public bool CanUndo => !IsApplying && _undo.Count > 0;

    public bool CanRedo => !IsApplying && _redo.Count > 0;

    public string? NextUndoDescription => _undo.Last?.Value.Description;

    public string? NextRedoDescription => _redo.Count > 0 ? _redo[^1].Description : null;

    public void Record(IUndoableEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (IsApplying)
        {
            return;
        }

        bool prevCanUndo = CanUndo;
        bool prevCanRedo = CanRedo;
        string? prevUndoDescription = NextUndoDescription;
        string? prevRedoDescription = NextRedoDescription;

        _redo.Clear();
        if (_mergeAllowed && _undo.Last != null && _undo.Last.Value.TryMerge(edit))
        {
            if (prevCanUndo != CanUndo
                || prevCanRedo != CanRedo
                || !string.Equals(prevUndoDescription, NextUndoDescription, StringComparison.Ordinal)
                || !string.Equals(prevRedoDescription, NextRedoDescription, StringComparison.Ordinal))
            {
                Changed?.Invoke();
            }

            return;
        }

        _undo.AddLast(edit);
        while (_undo.Count > Capacity)
        {
            _undo.RemoveFirst();
        }

        _mergeAllowed = true;
        Changed?.Invoke();
    }

    public void BreakMerge() => _mergeAllowed = false;

    public bool Undo()
    {
        if (!CanUndo)
        {
            return false;
        }

        var edit = _undo.Last!.Value;
        _undo.RemoveLast();
        RunApplying(edit.Undo);
        _redo.Add(edit);
        _mergeAllowed = false;
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo)
        {
            return false;
        }

        var edit = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        RunApplying(edit.Redo);
        _undo.AddLast(edit);
        while (_undo.Count > Capacity)
        {
            _undo.RemoveFirst();
        }

        _mergeAllowed = false;
        Changed?.Invoke();
        return true;
    }

    public void ForEach(Action<IUndoableEdit> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        foreach (var edit in _undo)
        {
            visitor(edit);
        }

        foreach (var edit in _redo)
        {
            visitor(edit);
        }
    }

    public int RemoveWhere(Func<IUndoableEdit, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        int removed = 0;
        var node = _undo.First;
        while (node != null)
        {
            var next = node.Next;
            if (predicate(node.Value))
            {
                _undo.Remove(node);
                removed++;
            }
            node = next;
        }

        removed += _redo.RemoveAll(e => predicate(e));
        if (removed > 0)
        {
            _mergeAllowed = false;
            Changed?.Invoke();
        }

        return removed;
    }

    public void Clear()
    {
        if (_undo.Count == 0 && _redo.Count == 0)
        {
            _mergeAllowed = false;
            return;
        }

        _undo.Clear();
        _redo.Clear();
        _mergeAllowed = false;
        Changed?.Invoke();
    }

    private void RunApplying(Action action)
    {
        IsApplying = true;
        try
        {
            action();
        }
        finally
        {
            IsApplying = false;
        }
    }
}

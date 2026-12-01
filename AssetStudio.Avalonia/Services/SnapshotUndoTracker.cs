#nullable enable
using System;

namespace AssetStudio.Avalonia.Services;

public sealed class SnapshotUndoTracker<TState>
{
    private readonly UndoRedoHistory _history;
    private readonly Func<TState, TState, bool> _equals;
    private readonly Action<TState> _apply;
    private readonly Func<long> _clockMilliseconds;
    private readonly long _mergeWindowMilliseconds;
    private TState _last;
    private bool _applying;

    public SnapshotUndoTracker(
        UndoRedoHistory history,
        string description,
        TState initial,
        Func<TState, TState, bool> equals,
        Action<TState> apply,
        long mergeWindowMilliseconds = Scene3DSessionEditStore.MergeWindowMilliseconds,
        Func<long>? clockMilliseconds = null)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _equals = equals ?? throw new ArgumentNullException(nameof(equals));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        Description = description ?? string.Empty;
        _last = initial;
        _mergeWindowMilliseconds = Math.Max(0, mergeWindowMilliseconds);
        _clockMilliseconds = clockMilliseconds ?? (() => Environment.TickCount64);
    }

    public string Description { get; }

    public TState Current => _last;

    public bool Observe(TState current)
    {
        if (_applying || _history.IsApplying)
        {
            _last = current;
            return false;
        }

        if (_equals(_last, current))
        {
            _last = current;
            return false;
        }

        var before = _last;
        _last = current;
        _history.Record(new SnapshotEdit(this, before, current, _clockMilliseconds()));
        return true;
    }

    private void ApplyState(TState state)
    {
        _applying = true;
        try
        {
            _last = state;
            _apply(state);
        }
        finally
        {
            _applying = false;
        }
    }

    private sealed class SnapshotEdit : IUndoableEdit
    {
        private readonly SnapshotUndoTracker<TState> _owner;
        private readonly TState _before;
        private TState _after;
        private long _lastUpdateMs;

        public SnapshotEdit(SnapshotUndoTracker<TState> owner, TState before, TState after, long timestampMs)
        {
            _owner = owner;
            _before = before;
            _after = after;
            _lastUpdateMs = timestampMs;
        }

        public string Description => _owner.Description;

        public void Undo() => _owner.ApplyState(_before);

        public void Redo() => _owner.ApplyState(_after);

        public bool TryMerge(IUndoableEdit next)
        {
            if (next is not SnapshotEdit other
                || !ReferenceEquals(other._owner, _owner)
                || other._lastUpdateMs - _lastUpdateMs > _owner._mergeWindowMilliseconds)
            {
                return false;
            }

            _after = other._after;
            _lastUpdateMs = other._lastUpdateMs;
            return true;
        }
    }
}

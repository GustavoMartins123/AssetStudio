#nullable enable
using System;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class EditHistoryViewModel : ViewModelBase
    {
        private UndoRedoHistory? _history;

        public EditHistoryViewModel()
        {
            UndoCommand = new RelayCommand(() => Undo(), () => CanUndo);
            RedoCommand = new RelayCommand(() => Redo(), () => CanRedo);
        }

        public event Action<string>? Applied;

        public RelayCommand UndoCommand { get; }

        public RelayCommand RedoCommand { get; }

        public UndoRedoHistory? History => _history;

        public bool IsAvailable => _history != null;

        public bool CanUndo => _history?.CanUndo == true;

        public bool CanRedo => _history?.CanRedo == true;

        public string UndoToolTip => _history?.NextUndoDescription is { } d
            ? $"Undo {d} (Ctrl+Z)"
            : "Nothing to undo (Ctrl+Z)";

        public string RedoToolTip => _history?.NextRedoDescription is { } d
            ? $"Redo {d} (Ctrl+Shift+Z)"
            : "Nothing to redo (Ctrl+Shift+Z)";

        public void Attach(UndoRedoHistory? history)
        {
            if (ReferenceEquals(_history, history))
            {
                Refresh();
                return;
            }

            if (_history != null)
            {
                _history.Changed -= Refresh;
            }

            _history = history;
            if (_history != null)
            {
                _history.Changed += Refresh;
            }

            OnPropertyChanged(nameof(History));
            OnPropertyChanged(nameof(IsAvailable));
            Refresh();
        }

        public bool Undo()
        {
            var history = _history;
            if (history == null)
            {
                return false;
            }

            string? description = history.NextUndoDescription;
            bool applied = history.Undo();
            Applied?.Invoke(applied ? $"Undo: {description}" : "Nothing to undo.");
            return applied;
        }

        public bool Redo()
        {
            var history = _history;
            if (history == null)
            {
                return false;
            }

            string? description = history.NextRedoDescription;
            bool applied = history.Redo();
            Applied?.Invoke(applied ? $"Redo: {description}" : "Nothing to redo.");
            return applied;
        }

        private void Refresh()
        {
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            OnPropertyChanged(nameof(UndoToolTip));
            OnPropertyChanged(nameof(RedoToolTip));
            UndoCommand.NotifyCanExecuteChanged();
            RedoCommand.NotifyCanExecuteChanged();
        }
    }
}

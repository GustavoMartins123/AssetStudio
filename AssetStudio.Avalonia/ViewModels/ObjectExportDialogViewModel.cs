#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed record ObjectExportItem(string Name, ClassIDType Type, ExportObjectReference Reference)
    {
        public override string ToString() => $"{Name} ({Type}, {Reference.File?.fileName ?? string.Empty}, {Reference.PathID})";
    }

    public sealed record ExportDependencyItem(SerializedFile File)
    {
        public override string ToString() => $"{File.fileName} ({File.originalPath})";
    }

    public sealed record ObjectExportDialogResult(
        ObjectExportItem Primary,
        string Mode,
        bool ChooseAssemblies,
        IReadOnlyList<ObjectExportItem> Extras,
        IReadOnlyList<SerializedFile> Dependencies);

    public sealed class ObjectExportDialogViewModel : ViewModelBase
    {
        private readonly IReadOnlyList<ObjectExportItem> _items;
        private readonly RelayCommand _cancelCommand;
        private readonly RelayCommand _exportCommand;

        private ObjectExportItem? _selectedPrimary;
        private string? _selectedMode;
        private bool _isExtrasPanelVisible;
        private bool _isDependencyPanelVisible;
        private bool _isUseAssembliesVisible;
        private bool _useAssemblies;

        public ObjectExportDialogViewModel()
            : this(Array.Empty<ObjectExportItem>(), Array.Empty<SerializedFile>())
        {
        }

        public ObjectExportDialogViewModel(IReadOnlyList<ObjectExportItem> items, IEnumerable<SerializedFile> files)
        {
            _items = items ?? Array.Empty<ObjectExportItem>();
            AvailableDependencies = (files ?? Array.Empty<SerializedFile>())
                .OrderBy(static f => f.fileName)
                .Select(static f => new ExportDependencyItem(f))
                .ToList();

            AvailableModes = new ObservableCollection<string>();
            AvailableExtras = new ObservableCollection<ObjectExportItem>();
            SelectedExtras = new ObservableCollection<ObjectExportItem>();
            SelectedDependencies = new ObservableCollection<ExportDependencyItem>();

            _cancelCommand = new RelayCommand(Cancel);
            _exportCommand = new RelayCommand(Export, () => CanExport);

            if (_items.Count > 0)
            {
                SelectedPrimary = _items[0];
            }
        }

        public event Action<ObjectExportDialogResult?>? RequestClose;

        public IReadOnlyList<ObjectExportItem> PrimaryItems => _items;

        public IReadOnlyList<ExportDependencyItem> AvailableDependencies { get; }

        public ObservableCollection<string> AvailableModes { get; }

        public ObservableCollection<ObjectExportItem> AvailableExtras { get; }

        public ObservableCollection<ObjectExportItem> SelectedExtras { get; }

        public ObservableCollection<ExportDependencyItem> SelectedDependencies { get; }

        public ObjectExportDialogResult? Result { get; private set; }

        public ObjectExportItem? SelectedPrimary
        {
            get => _selectedPrimary;
            set
            {
                if (!SetProperty(ref _selectedPrimary, value))
                {
                    return;
                }

                AvailableModes.Clear();
                if (_selectedPrimary != null)
                {
                    foreach (var mode in ObjectExportService.ModesFor(_selectedPrimary.Type))
                    {
                        AvailableModes.Add(mode);
                    }
                }

                string? firstMode = AvailableModes.Count > 0 ? AvailableModes[0] : null;
                if (!string.Equals(_selectedMode, firstMode, StringComparison.Ordinal))
                {
                    SelectedMode = firstMode;
                }
                else
                {
                    UpdateOptions();
                    OnPropertyChanged(nameof(CanExport));
                    _exportCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string? SelectedMode
        {
            get => _selectedMode;
            set
            {
                if (!SetProperty(ref _selectedMode, value))
                {
                    return;
                }

                UpdateOptions();
                OnPropertyChanged(nameof(CanExport));
                _exportCommand.NotifyCanExecuteChanged();
            }
        }

        public bool IsExtrasPanelVisible
        {
            get => _isExtrasPanelVisible;
            private set => SetProperty(ref _isExtrasPanelVisible, value);
        }

        public bool IsDependencyPanelVisible
        {
            get => _isDependencyPanelVisible;
            private set => SetProperty(ref _isDependencyPanelVisible, value);
        }

        public bool IsUseAssembliesVisible
        {
            get => _isUseAssembliesVisible;
            private set => SetProperty(ref _isUseAssembliesVisible, value);
        }

        public bool UseAssemblies
        {
            get => _useAssemblies;
            set => SetProperty(ref _useAssemblies, value);
        }

        public bool CanExport => _selectedPrimary != null && !string.IsNullOrEmpty(_selectedMode);

        public RelayCommand CancelCommand => _cancelCommand;

        public RelayCommand ExportCommand => _exportCommand;

        private void UpdateOptions()
        {
            if (_selectedPrimary is not ObjectExportItem primary || string.IsNullOrEmpty(_selectedMode))
            {
                SelectedExtras.Clear();
                AvailableExtras.Clear();
                IsExtrasPanelVisible = false;
                IsDependencyPanelVisible = false;
                IsUseAssembliesVisible = false;
                return;
            }

            string mode = _selectedMode;
            bool hierarchy = ObjectExportService.IsHierarchy(mode);
            bool model = ObjectExportService.IsModel(mode);
            var extras = _items.Where(i => i != primary && ((hierarchy && i.Type is ClassIDType.Material or ClassIDType.Texture2D)
                || (model && i.Type is ClassIDType.GameObject or ClassIDType.AnimationClip))).ToArray();

            SelectedExtras.Clear();
            AvailableExtras.Clear();
            foreach (var extra in extras)
            {
                AvailableExtras.Add(extra);
            }

            IsExtrasPanelVisible = extras.Length > 0;
            IsDependencyPanelVisible = hierarchy;
            IsUseAssembliesVisible = mode == "dump";
        }

        private void Cancel()
        {
            Result = null;
            RequestClose?.Invoke(null);
        }

        private void Export()
        {
            if (_selectedPrimary is not ObjectExportItem primary || string.IsNullOrEmpty(_selectedMode))
            {
                return;
            }

            string mode = _selectedMode;
            Result = new ObjectExportDialogResult(
                primary,
                mode,
                mode == "dump" && _useAssemblies,
                SelectedExtras.ToArray(),
                IsDependencyPanelVisible
                    ? SelectedDependencies.Select(static i => i.File).ToArray()
                    : Array.Empty<SerializedFile>());
            RequestClose?.Invoke(Result);
        }
    }
}

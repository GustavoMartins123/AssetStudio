#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class MeshEditorViewModel : ViewModelBase
    {
        private string? _replacementFilePath;
        private int _replacementVertexCount;
        private int _replacementTriangleCount;
        private int _replacementSubMeshCount;
        private MeshReplacementSpec? _replacementSpec;
        private bool _livePreviewEnabled = true;
        private bool _isDockedMode = true;
        private string _statusText = "Ready. Original files are never modified.";
        private string _summaryText = "No replacement mesh selected — choose a .glb or .gltf file below.";
        private string? _validationError;

        public MeshEditorViewModel(Mesh mesh, bool isDockedMode = true)
            : this(
                RequireMesh(mesh).m_Name,
                mesh.m_PathID,
                ResolveVertexCount(mesh),
                ResolveTriangleCount(mesh),
                mesh.m_SubMeshes?.Length ?? 0,
                isDockedMode)
        {
        }

        public MeshEditorViewModel(
            string assetName,
            long pathId,
            int originalVertexCount,
            int originalTriangleCount,
            int originalSubMeshCount,
            bool isDockedMode = true)
        {
            AssetName = string.IsNullOrWhiteSpace(assetName)
                ? string.Create(CultureInfo.InvariantCulture, $"Mesh #{pathId}")
                : assetName.Trim();
            PathId = pathId;
            OriginalVertexCount = Math.Max(0, originalVertexCount);
            OriginalTriangleCount = Math.Max(0, originalTriangleCount);
            OriginalSubMeshCount = Math.Max(0, originalSubMeshCount);
            _isDockedMode = isDockedMode;

            ChooseReplacementMeshCommand = new AsyncRelayCommand(ChooseReplacementMeshInteractiveAsync);
            ResetAllCommand = new RelayCommand(ClearReplacementMesh, () => HasReplacementMesh || HasValidationError);
            QueueCommand = new RelayCommand(QueueAndClose, () => CanSave);
            SaveCommand = new RelayCommand(SaveAndClose, () => CanSave);
            CancelCommand = new RelayCommand(CancelAndClose);
        }

        public event Action? LivePreviewChanged;

        public event Action<bool>? RequestClose;

        public Func<string, Task<string?>>? PickReplacementMeshFileAsync { get; set; }

        public Func<string, Task<MeshReplacementSpec>>? LoadReplacementMeshAsync { get; set; }

        public string AssetName { get; }

        public long PathId { get; }

        public string HeaderTitle => AssetName;

        public string HeaderSubtitle => string.Create(
            CultureInfo.InvariantCulture,
            $"PathID {PathId}  ·  {OriginalVertexCount:N0} verts  ·  {OriginalTriangleCount:N0} tris");

        public int OriginalVertexCount { get; }

        public int OriginalTriangleCount { get; }

        public int OriginalSubMeshCount { get; }

        public string OriginalVertexCountText => OriginalVertexCount.ToString("N0", CultureInfo.InvariantCulture);

        public string OriginalTriangleCountText => OriginalTriangleCount.ToString("N0", CultureInfo.InvariantCulture);

        public string OriginalSubMeshCountText => OriginalSubMeshCount.ToString("N0", CultureInfo.InvariantCulture);

        public string OriginalStatsSummary => FormatStatsSummary(
            OriginalVertexCount,
            OriginalTriangleCount,
            OriginalSubMeshCount);

        public string? ReplacementFilePath
        {
            get => _replacementFilePath;
            private set => SetProperty(ref _replacementFilePath, value);
        }

        public string ReplacementFileName => string.IsNullOrWhiteSpace(_replacementFilePath)
            ? "No replacement selected"
            : Path.GetFileName(_replacementFilePath);

        public int ReplacementVertexCount
        {
            get => _replacementVertexCount;
            private set => SetProperty(ref _replacementVertexCount, value);
        }

        public int ReplacementTriangleCount
        {
            get => _replacementTriangleCount;
            private set => SetProperty(ref _replacementTriangleCount, value);
        }

        public int ReplacementSubMeshCount
        {
            get => _replacementSubMeshCount;
            private set => SetProperty(ref _replacementSubMeshCount, value);
        }

        public string ReplacementVertexCountText => HasReplacementMesh
            ? _replacementVertexCount.ToString("N0", CultureInfo.InvariantCulture)
            : "—";

        public string ReplacementTriangleCountText => HasReplacementMesh
            ? _replacementTriangleCount.ToString("N0", CultureInfo.InvariantCulture)
            : "—";

        public string ReplacementSubMeshCountText => HasReplacementMesh
            ? _replacementSubMeshCount.ToString("N0", CultureInfo.InvariantCulture)
            : "—";

        public string ReplacementStatsSummary => HasReplacementMesh
            ? FormatStatsSummary(_replacementVertexCount, _replacementTriangleCount, _replacementSubMeshCount)
            : "No replacement mesh loaded";

        public bool HasReplacementMesh => !string.IsNullOrWhiteSpace(_replacementFilePath) && _replacementSpec != null;

        public MeshReplacementSpec? ReplacementSpec
        {
            get => _replacementSpec;
            private set => SetProperty(ref _replacementSpec, value);
        }

        public bool LivePreviewEnabled
        {
            get => _livePreviewEnabled;
            set
            {
                if (SetProperty(ref _livePreviewEnabled, value))
                {
                    LivePreviewChanged?.Invoke();
                }
            }
        }

        public bool IsDockedMode
        {
            get => _isDockedMode;
            set
            {
                if (SetProperty(ref _isDockedMode, value))
                {
                    OnPropertyChanged(nameof(IsDialogMode));
                }
            }
        }

        public bool IsDialogMode => !_isDockedMode;

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value ?? string.Empty);
        }

        public string SummaryText
        {
            get => _summaryText;
            private set => SetProperty(ref _summaryText, value);
        }

        public string? ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrEmpty(_validationError);

        public bool CanSave => HasReplacementMesh && _replacementSpec != null && !HasValidationError;

        public MaterialEditorDialogOutcome Outcome { get; private set; } = MaterialEditorDialogOutcome.Cancelled;

        public MeshReplacementSpec? ConfirmedSpec { get; private set; }

        public string? ConfirmedReplacementFilePath { get; private set; }

        public AsyncRelayCommand ChooseReplacementMeshCommand { get; }

        public RelayCommand ResetAllCommand { get; }

        public RelayCommand QueueCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand CancelCommand { get; }

        public void SetReplacementMesh(string filePath, MeshReplacementSpec spec)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Replacement mesh file path is required.", nameof(filePath));
            }
            ArgumentNullException.ThrowIfNull(spec);

            _replacementFilePath = filePath.Trim();
            _replacementSpec = spec;
            _replacementVertexCount = Math.Max(0, spec.VertexCount);
            _replacementTriangleCount = spec.Indices != null ? spec.Indices.Length / 3 : 0;
            _replacementSubMeshCount = spec.SubMeshes is { Length: > 0 }
                ? spec.SubMeshes.Length
                : (_replacementTriangleCount > 0 ? 1 : 0);
            ValidationError = null;

            NotifyReplacementStateChanged();

            SummaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"Replacement staged: {ReplacementFileName} ({_replacementVertexCount:N0} verts, {_replacementTriangleCount:N0} tris) — original file will not be modified");
            StatusText = $"Loaded replacement mesh '{ReplacementFileName}' ({ReplacementStatsSummary}).";

            LivePreviewChanged?.Invoke();
        }

        public void SetValidationError(string message)
        {
            string normalized = string.IsNullOrWhiteSpace(message)
                ? "Failed to import replacement mesh."
                : message.Trim();

            ValidationError = normalized;
            SummaryText = normalized;
            StatusText = $"Mesh import error: {normalized}";

            OnPropertyChanged(nameof(CanSave));
            ResetAllCommand.NotifyCanExecuteChanged();
            QueueCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
        }

        public void ClearReplacementMesh()
        {
            bool hadState = HasReplacementMesh || HasValidationError;

            _replacementFilePath = null;
            _replacementSpec = null;
            _replacementVertexCount = 0;
            _replacementTriangleCount = 0;
            _replacementSubMeshCount = 0;
            ValidationError = null;

            NotifyReplacementStateChanged();

            SummaryText = "No replacement mesh selected — choose a .glb or .gltf file below.";
            StatusText = hadState
                ? "Cleared replacement mesh."
                : "Ready. Original files are never modified.";

            LivePreviewChanged?.Invoke();
        }

        private void NotifyReplacementStateChanged()
        {
            OnPropertyChanged(nameof(ReplacementFilePath));
            OnPropertyChanged(nameof(ReplacementFileName));
            OnPropertyChanged(nameof(ReplacementVertexCount));
            OnPropertyChanged(nameof(ReplacementTriangleCount));
            OnPropertyChanged(nameof(ReplacementSubMeshCount));
            OnPropertyChanged(nameof(ReplacementVertexCountText));
            OnPropertyChanged(nameof(ReplacementTriangleCountText));
            OnPropertyChanged(nameof(ReplacementSubMeshCountText));
            OnPropertyChanged(nameof(ReplacementStatsSummary));
            OnPropertyChanged(nameof(HasReplacementMesh));
            OnPropertyChanged(nameof(ReplacementSpec));
            OnPropertyChanged(nameof(CanSave));

            ResetAllCommand.NotifyCanExecuteChanged();
            QueueCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
        }

        private async Task ChooseReplacementMeshInteractiveAsync()
        {
            var picker = PickReplacementMeshFileAsync;
            if (picker == null)
            {
                return;
            }

            try
            {
                string? filePath = await picker($"Choose Replacement Mesh (.glb / .gltf) for '{AssetName}'");
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    return;
                }

                StatusText = $"Importing '{Path.GetFileName(filePath)}'...";
                var loader = LoadReplacementMeshAsync;
                var spec = loader != null
                    ? await loader(filePath)
                    : await Task.Run(() => GltfMeshImporter.LoadFromFile(filePath));
                SetReplacementMesh(filePath, spec);
            }
            catch (Exception ex)
            {
                SetValidationError(ex.Message);
            }
        }

        private void QueueAndClose()
        {
            if (!CanSave)
            {
                return;
            }

            ConfirmedSpec = _replacementSpec;
            ConfirmedReplacementFilePath = _replacementFilePath;
            Outcome = MaterialEditorDialogOutcome.AddToBatchQueue;
            RequestClose?.Invoke(true);
        }

        private void SaveAndClose()
        {
            if (!CanSave)
            {
                return;
            }

            ConfirmedSpec = _replacementSpec;
            ConfirmedReplacementFilePath = _replacementFilePath;
            Outcome = MaterialEditorDialogOutcome.SaveImmediate;
            RequestClose?.Invoke(true);
        }

        private void CancelAndClose()
        {
            ConfirmedSpec = null;
            ConfirmedReplacementFilePath = null;
            Outcome = MaterialEditorDialogOutcome.Cancelled;
            RequestClose?.Invoke(false);
        }

        private static string FormatStatsSummary(int vertices, int triangles, int subMeshes) =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{vertices:N0} vertices · {triangles:N0} triangles · {subMeshes} submesh(es)");

        private static Mesh RequireMesh(Mesh mesh)
        {
            ArgumentNullException.ThrowIfNull(mesh);
            return mesh;
        }

        private static int ResolveVertexCount(Mesh mesh)
        {
            if (mesh.m_VertexCount > 0)
            {
                return mesh.m_VertexCount;
            }
            if (mesh.m_VertexData != null && mesh.m_VertexData.m_VertexCount > 0)
            {
                return (int)mesh.m_VertexData.m_VertexCount;
            }
            return 0;
        }

        private static int ResolveTriangleCount(Mesh mesh)
        {
            if (mesh.m_Indices is { Count: > 0 })
            {
                return mesh.m_Indices.Count / 3;
            }

            if (mesh.m_SubMeshes is { Length: > 0 })
            {
                long total = 0;
                foreach (var sub in mesh.m_SubMeshes)
                {
                    if (sub == null)
                    {
                        continue;
                    }
                    total += sub.triangleCount > 0 ? sub.triangleCount : sub.indexCount / 3;
                }
                return (int)Math.Min(int.MaxValue, total);
            }

            return 0;
        }
    }
}

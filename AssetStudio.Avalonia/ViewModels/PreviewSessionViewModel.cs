using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum RightPanelTab
    {
        Preview = 0,
        Dump = 1,
        References = 2,
        Script = 3
    }

    public enum PreviewSurfaceKind
    {
        None = 0,
        Text = 1,
        Texture = 2,
        Sprite = 3,
        Font = 4,
        Mesh3D = 5,
        Animation3D = 6,
        Animation2D = 7,
        Avatar = 8,
        Material = 9,
        Audio = 10,
        Video = 11,
        Shader = 12,
        MonoBehaviour = 13,
        AnimatorGraph = 14,
        Prefab = 15,
        UiCanvas = 16,
        ParticleSystem = 17,
        ComputeShader = 18,
        SpriteAtlas = 19,
        Terrain = 20,
        UiToolkit = 21,
        Live2D = 22,
        Scene3D = 23,
        ExternalMiddleware = 24,
        ExtensionPlugin = 25,
    }

    public enum TextAssetDisplayMode
    {
        Cards = 0,
        Text = 1,
        Info = 2,
    }

    [Flags]
    public enum PreviewChannelMask
    {
        None = 0,
        Red = 1 << 0,
        Green = 1 << 1,
        Blue = 1 << 2,
        Alpha = 1 << 3,
        Rgb = Red | Green | Blue,
        All = Red | Green | Blue | Alpha,
    }

    public sealed class AssemblyExplorerFilterOption
    {
        public string? AssemblyShortName { get; }
        public string DisplayLabel { get; }
        public bool IsAllOption => AssemblyShortName == null;

        public AssemblyExplorerFilterOption(string? assemblyShortName, string displayLabel)
        {
            AssemblyShortName = assemblyShortName;
            DisplayLabel = displayLabel;
        }

        public override string ToString() => DisplayLabel;
    }

    public sealed class VisualLinkedTextureCardViewModel : ViewModelBase, IDisposable
    {
        private byte[]? _thumbnailPngBytes;
        private object? _decodedBitmap;
        private Action<object?>? _bitmapDisposer;
        private string _resolutionText;
        private bool _disposed;

        public VisualLinkedTextureCardViewModel(VisualLinkedTextureItem item, Action<object?>? bitmapDisposer = null)
        {
            ArgumentNullException.ThrowIfNull(item);
            TextureReference = item.TextureReference;
            TextureName = !string.IsNullOrWhiteSpace(item.TextureName) ? item.TextureName : item.TextureReference.Name;
            SlotLabel = !string.IsNullOrWhiteSpace(item.SlotLabel) ? item.SlotLabel : "Texture";
            OwnerMaterialName = item.OwnerMaterialName ?? string.Empty;
            OwnerMaterialReference = item.OwnerMaterialReference;
            _resolutionText = item.ResolutionText ?? string.Empty;
            _bitmapDisposer = bitmapDisposer;
        }

        public AssetReferenceItem TextureReference { get; }
        public string TextureName { get; }
        public string SlotLabel { get; }
        public string OwnerMaterialName { get; }
        public AssetReferenceItem? OwnerMaterialReference { get; }
        public bool IsNavigable => TextureReference.IsNavigable;

        public string ResolutionText => _resolutionText;

        public string MetaLine =>
            PreviewSessionFormattingService.FormatVisualTextureMetaLine(OwnerMaterialName, _resolutionText);

        public string TooltipText =>
            PreviewSessionFormattingService.FormatVisualTextureTooltip(TextureName, SlotLabel, OwnerMaterialName, _resolutionText);

        public byte[]? ThumbnailPngBytes => _thumbnailPngBytes;

        public object? DecodedBitmap => _decodedBitmap;

        public bool HasThumbnail => _decodedBitmap != null || _thumbnailPngBytes is { Length: > 0 };

        public void SetBitmapDisposer(Action<object?>? disposer)
        {
            _bitmapDisposer = disposer;
        }

        public void SetThumbnail(byte[]? pngBytes, string? resolutionText)
            => SetThumbnail(pngBytes, resolutionText, decodedBitmap: null);

        public void SetThumbnail(byte[]? pngBytes, string? resolutionText, object? decodedBitmap)
        {
            if (_disposed)
            {
                DisposeBitmapObject(decodedBitmap);
                return;
            }

            var prevHasThumbnail = HasThumbnail;
            var resChanged = false;
            var bytesChanged = false;
            var bitmapChanged = false;
            object? oldBitmapToDispose = null;

            if (!string.IsNullOrWhiteSpace(resolutionText)
                && !string.Equals(_resolutionText, resolutionText, StringComparison.Ordinal))
            {
                _resolutionText = resolutionText!;
                resChanged = true;
            }

            if (pngBytes is { Length: > 0 } && !ReferenceEquals(_thumbnailPngBytes, pngBytes))
            {
                _thumbnailPngBytes = pngBytes;
                bytesChanged = true;
            }

            if (decodedBitmap != null && !ReferenceEquals(_decodedBitmap, decodedBitmap))
            {
                oldBitmapToDispose = _decodedBitmap;
                _decodedBitmap = decodedBitmap;
                bitmapChanged = true;
            }

            if (resChanged)
            {
                OnPropertyChanged(nameof(ResolutionText));
                OnPropertyChanged(nameof(MetaLine));
                OnPropertyChanged(nameof(TooltipText));
            }

            if (bytesChanged)
            {
                OnPropertyChanged(nameof(ThumbnailPngBytes));
            }

            if (bitmapChanged)
            {
                OnPropertyChanged(nameof(DecodedBitmap));
            }

            if (HasThumbnail != prevHasThumbnail)
            {
                OnPropertyChanged(nameof(HasThumbnail));
            }

            if (oldBitmapToDispose != null)
            {
                DisposeBitmapObject(oldBitmapToDispose);
            }
        }

        public void ClearThumbnail()
        {
            var prevHasThumbnail = HasThumbnail;
            var bytesChanged = _thumbnailPngBytes != null;
            var oldBitmap = _decodedBitmap;
            _thumbnailPngBytes = null;
            _decodedBitmap = null;

            if (bytesChanged)
            {
                OnPropertyChanged(nameof(ThumbnailPngBytes));
            }

            if (oldBitmap != null)
            {
                OnPropertyChanged(nameof(DecodedBitmap));
            }

            if (HasThumbnail != prevHasThumbnail)
            {
                OnPropertyChanged(nameof(HasThumbnail));
            }

            DisposeBitmapObject(oldBitmap);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _thumbnailPngBytes = null;
            var oldBitmap = _decodedBitmap;
            _decodedBitmap = null;
            DisposeBitmapObject(oldBitmap);
        }

        private void DisposeBitmapObject(object? bitmap)
        {
            if (bitmap == null)
            {
                return;
            }

            if (_bitmapDisposer != null)
            {
                _bitmapDisposer(bitmap);
            }
            else if (bitmap is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    public sealed partial class PreviewSessionViewModel : ViewModelBase, IDisposable
    {
        public const int MaxPreviewTextChars = 100_000;
        public const string DefaultPlaceholderTitle = "[Preview Panel]";
        public const string DefaultCandidateLabel = "Candidate";

        private static readonly CancellationToken CancelledToken = new(canceled: true);

        private readonly Action<Action> _dispatchToUi;
        private readonly Func<IReadOnlyList<TextAssetDialogueCard>, bool, IReadOnlyList<TextAssetDialogueCardViewModel>>? _dialogueCardBuilder;
        private readonly object _stateLock = new();
        private readonly AsyncPreviewRequestCoordinator _previewCoordinator = new();
        private readonly AsyncPreviewRequestCoordinator _dumpCoordinator = new();
        private readonly AsyncPreviewRequestCoordinator _referencesCoordinator = new();
        private readonly AsyncPreviewRequestCoordinator _inspectorCoordinator = new();
        private readonly AsyncPreviewRequestCoordinator _scriptCoordinator = new();
        private readonly AsyncPreviewRequestCoordinator _assemblyExplorerCoordinator = new();
        private readonly AsyncPreviewRequestCoordinator _scriptUsageCoordinator = new();
        private readonly AnimationPreviewLoadCoordinator _animationCoordinator = new();
        private readonly AssetNavigationHistory _navigationHistory;
        private PreviewCandidateItem[] _candidatesSnapshot = Array.Empty<PreviewCandidateItem>();
        private int _disposed;

        private PreviewSessionState _sessionState = PreviewSessionState.Idle;
        private double _sessionProgressPercent;
        private string _sessionStage = string.Empty;
        private string _sessionProviderId = string.Empty;
        private long _sessionEstimatedMemoryBytes;
        private int _sessionDiagnosticCount;

        private long _previewVersion;
        private PreviewSurfaceKind _activeKind = PreviewSurfaceKind.None;
        private AssetItem? _activeAsset;
        private bool _isPreviewEnabled = true;
        private bool _isDisplayInfoEnabled = true;
        private bool _isLoading;
        private string _loadingStatusText = string.Empty;
        private string _previewTitle = DefaultPlaceholderTitle;
        private string _previewSubtitle = string.Empty;
        private string _previewMetadataSummary = string.Empty;
        private string _textContent = string.Empty;
        private string _dumpTextContent = string.Empty;
        private bool _isDumpLoading;
        private RightPanelTab _activeRightTab = RightPanelTab.Preview;
        private bool _isReferencesLoading;
        private string _referencesFilterText = string.Empty;
        private string _referencesTargetTitle = DefaultReferencesTargetTitle;
        private string _referencesHeaderSummary = DefaultReferencesSummary;
        private string _referencedBySectionHeader = DefaultReferencedByHeader;
        private string _referencesSectionHeader = DefaultReferencesHeader;
        private bool _hasReferencedByItems;
        private bool _hasReferencesItems;
        private bool _hasNoReferences;
        private AssetReferenceItem? _selectedReferenceItem;
        private AssetReferenceItem? _selectedIncomingReferenceItem;
        private AssetReferenceItem? _selectedOutgoingReferenceItem;
        private bool _syncingReferenceSelection;
        private IReadOnlyList<AssetReferenceItem> _allReferencedBy = Array.Empty<AssetReferenceItem>();
        private IReadOnlyList<AssetReferenceItem> _allReferences = Array.Empty<AssetReferenceItem>();
        private ReferencesTypeFilter _activeReferencesTypeFilter = ReferencesTypeFilter.All;
        private bool _isVisualReferencesExpanded = true;
        private string _visualTexturesSectionTitle = "Linked Textures";
        private string _visualOutfitsSectionTitle = "Used On Models / Outfits";
        private IReadOnlyList<string> _exportableLinkedUniqueIds = Array.Empty<string>();
        private string _refFilterAllLabel = "All (0)";
        private string _refFilterTexturesLabel = "Textures (0)";
        private string _refFilterMaterialsLabel = "Materials (0)";
        private string _refFilterMeshesLabel = "Meshes (0)";
        private string _refFilterAnimationsLabel = "Animations (0)";
        private string _refFilterObjectsLabel = "Objects (0)";
        private bool _isDialogueCardsVisible;
        private bool _hasDialoguePreview;
        private TextAssetDisplayMode _dialogueDisplayMode = TextAssetDisplayMode.Cards;
        private bool _isInfoExpanded = true;
        private string _dialoguePlainTextScript = string.Empty;
        private string _dialogueDetailsText = string.Empty;
        private PreviewChannelMask _channelMask = PreviewChannelMask.All;
        private bool _showRed = true;
        private bool _showGreen = true;
        private bool _showBlue = true;
        private bool _showAlpha = true;
        private PreviewCandidateItem? _selectedPreviewCandidate;
        private bool _hasCandidates;
        private string _candidateSelectorLabel = DefaultCandidateLabel;
        private string _cacheBadgeText = string.Empty;
        private bool _isCacheBadgeVisible;
        private bool _lastPreviewWasFromCache;
        private string? _lastPreviewSourceKind;
        private bool _lastPreviewMaterialsLoading;
        private ShaderPreviewDiagnosticInfo? _shaderPreviewDiagnostic;
        private string _shaderPreviewModeBadgeText = string.Empty;
        private string _shaderPreviewModeTooltip = string.Empty;
        private bool _isShaderPreviewModeBadgeVisible;

        // MonoBehaviour Searchable Tree / JSON Viewer
        private IReadOnlyList<AssetPropertyNode> _allMonoBehaviourTreeRoots = Array.Empty<AssetPropertyNode>();
        private string _monoBehaviourFilterText = string.Empty;
        private bool _hasMonoBehaviourTree;
        private bool _isMonoBehaviourJsonMode;
        private string _monoBehaviourScriptTitle = string.Empty;
        private string _monoBehaviourSummaryText = string.Empty;
        private int _monoBehaviourPPtrCount;
        private string _monoBehaviourJsonText = string.Empty;
        private string _monoBehaviourFullJsonText = string.Empty;

        // Scene Hierarchy GameObject Component Inspector
        private bool _isGameObjectInspectorVisible;
        private bool _isGameObjectInspectorLoading;
        private bool _isComputeShaderPreviewVisible;
        private GameObjectInspectorSnapshot? _inspectedGameObject;
        private IReadOnlyList<GameObjectComponentInfo> _allInspectorComponents = Array.Empty<GameObjectComponentInfo>();
        private string _inspectorFilterText = string.Empty;
        private string _inspectorComponentsHeader = DefaultInspectorComponentsHeader;
        private CancellationTokenSource? _inspectorFilterDebounceCts;

        // Back / Forward Navigation History
        private bool _canNavigateBack;
        private bool _canNavigateForward;
        private string _navigateBackTooltip = DefaultNavigateBackTooltip;
        private string _navigateForwardTooltip = DefaultNavigateForwardTooltip;

        // Integrated Script Decompiler & Ghidra Export
        private bool _isScriptLoading;
        private bool _hasScriptSource;
        private string _scriptTitle = DefaultScriptTitle;
        private string _scriptSummaryText = DefaultScriptSummary;
        private string _scriptBackendBadge = string.Empty;
        private string _scriptSourceCode = string.Empty;
        private string _scriptFullSourceCode = string.Empty;
        private string _scriptSearchText = string.Empty;
        private string _scriptSearchMatchSummary = string.Empty;
        private bool _isScriptSearchFilterOnly;
        private bool _isScriptWordWrapEnabled = true;
        private string _scriptDiagnosticText = string.Empty;
        private string _scriptAssemblyName = string.Empty;
        private string _scriptNamespace = string.Empty;
        private string _scriptClassName = string.Empty;
        private IReadOnlyList<ScriptMethodSymbol> _scriptMethodSymbols = Array.Empty<ScriptMethodSymbol>();

        // Lazy Assembly Explorer & Script Used By
        private AssemblyCatalogSnapshot _assemblyCatalog = AssemblyCatalogSnapshot.Empty;
        private bool _isAssemblyExplorerVisible;
        private bool _userToggledAssemblyExplorer;
        private bool _isAssemblyExplorerLoading;
        private bool _hasAssemblyExplorerCatalog;
        private string _assemblyExplorerStatusText = DefaultAssemblyExplorerStatus;
        private string _assemblyExplorerSearchText = string.Empty;
        private bool _showGameAssembliesOnly = true;
        private AssemblyExplorerFilterOption? _selectedAssemblyFilterOption;
        private AssemblyTypeEntry? _selectedAssemblyType;
        private string _assemblyExplorerFilterSummary = string.Empty;
        private bool _isScriptUsageLoading;
        private bool _hasScriptUsages;
        private string _scriptUsageHeaderText = DefaultScriptUsageHeader;
        private ScriptUsageItem? _selectedScriptUsageItem;

        // Track 2: Static IL2CPP Metadata & Obfuscation Audit state
        private Il2CppMetadataAuditReport? _lastIl2CppAuditReport;
        private string _il2CppAuditSummaryBanner = string.Empty;

        public const string DefaultReferencesTargetTitle = "No asset selected";
        public const string DefaultReferencesSummary = "Select an asset to inspect references.";
        public const string DefaultReferencedByHeader = "Referenced By / Used By (0)";
        public const string DefaultReferencesHeader = "References / Uses (0)";
        public const string DefaultInspectorComponentsHeader = "Components (0)";
        public const string DefaultNavigateBackTooltip = "Back (Alt+Left)";
        public const string DefaultNavigateForwardTooltip = "Forward (Alt+Right)";
        public const string DefaultScriptTitle = "No script selected";
        public const string DefaultScriptSummary = "Select a MonoScript or MonoBehaviour to view C# code.";
        public const string DefaultAssemblyExplorerStatus = "Open Script tab to scan assemblies lazily.";
        public const string DefaultScriptUsageHeader = "Used By (0)";

        public PreviewSessionViewModel(Action<Action>? dispatchToUi = null)
            : this(dispatchToUi, dialogueCardBuilder: null, textureMipmap: null, textureArraySlice: null, navigationHistory: null)
        {
        }

        internal PreviewSessionViewModel(
            Action<Action>? dispatchToUi,
            Func<IReadOnlyList<TextAssetDialogueCard>, bool, IReadOnlyList<TextAssetDialogueCardViewModel>>? dialogueCardBuilder,
            TextureMipmapViewModel? textureMipmap,
            TextureArraySliceViewModel? textureArraySlice,
            AssetNavigationHistory? navigationHistory = null)
        {
            _dispatchToUi = dispatchToUi ?? (static action => action());
            _dialogueCardBuilder = dialogueCardBuilder;
            _navigationHistory = navigationHistory ?? new AssetNavigationHistory();
            ShaderPreview = new ShaderPreviewViewModel(_dispatchToUi);
            ComputeShaderPreview = new ComputeShaderPreviewViewModel(_dispatchToUi);
            ShaderInspection = new ShaderInspectionViewModel(this, _dispatchToUi);
            TextureMipmap = textureMipmap ?? new TextureMipmapViewModel();
            TextureArraySlice = textureArraySlice ?? new TextureArraySliceViewModel();
            DialogueCards = new BulkObservableCollection<TextAssetDialogueCardViewModel>();
            PreviewCandidates = new BulkObservableCollection<PreviewCandidateItem>();
            FilteredReferencedByItems = new BulkObservableCollection<AssetReferenceItem>();
            FilteredReferencesItems = new BulkObservableCollection<AssetReferenceItem>();
            VisualLinkedTextures = new BulkObservableCollection<VisualLinkedTextureCardViewModel>();
            VisualOutfitTargets = new BulkObservableCollection<VisualOutfitTargetItem>();
            MonoBehaviourTreeRoots = new BulkObservableCollection<AssetPropertyNode>();
            InspectorComponents = new BulkObservableCollection<GameObjectComponentInfo>();
            AssemblyFilterOptions = new BulkObservableCollection<AssemblyExplorerFilterOption>();
            FilteredAssemblyTypes = new BulkObservableCollection<AssemblyTypeEntry>();
            ScriptUsageItems = new BulkObservableCollection<ScriptUsageItem>();
        }

        internal AsyncPreviewRequestCoordinator PreviewCoordinator => _previewCoordinator;

        internal AsyncPreviewRequestCoordinator DumpCoordinator => _dumpCoordinator;

        internal AsyncPreviewRequestCoordinator ReferencesCoordinator => _referencesCoordinator;

        internal AsyncPreviewRequestCoordinator InspectorCoordinator => _inspectorCoordinator;

        internal AsyncPreviewRequestCoordinator ScriptCoordinator => _scriptCoordinator;

        internal AsyncPreviewRequestCoordinator AssemblyExplorerCoordinator => _assemblyExplorerCoordinator;

        internal AsyncPreviewRequestCoordinator ScriptUsageCoordinator => _scriptUsageCoordinator;

        internal AnimationPreviewLoadCoordinator AnimationCoordinator => _animationCoordinator;

        public AssetNavigationHistory NavigationHistory => _navigationHistory;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public PreviewSessionState SessionState
        {
            get => _sessionState;
            private set => SetProperty(ref _sessionState, value);
        }

        public double SessionProgressPercent
        {
            get => _sessionProgressPercent;
            private set => SetProperty(ref _sessionProgressPercent, value);
        }

        public string SessionStage
        {
            get => _sessionStage;
            private set => SetProperty(ref _sessionStage, value ?? string.Empty);
        }

        public string SessionProviderId
        {
            get => _sessionProviderId;
            private set => SetProperty(ref _sessionProviderId, value ?? string.Empty);
        }

        public long SessionEstimatedMemoryBytes
        {
            get => _sessionEstimatedMemoryBytes;
            private set => SetProperty(ref _sessionEstimatedMemoryBytes, value);
        }

        public int SessionDiagnosticCount
        {
            get => _sessionDiagnosticCount;
            private set => SetProperty(ref _sessionDiagnosticCount, value);
        }

        public void UpdateFromPreviewSession(PreviewSession? session)
        {
            if (IsDisposed)
            {
                return;
            }

            PreviewSessionState state;
            double progressPercent;
            string stage;
            string providerId;
            long estimatedMemoryBytes;
            int diagnosticCount;

            if (session == null)
            {
                state = PreviewSessionState.Idle;
                progressPercent = 0.0;
                stage = string.Empty;
                providerId = string.Empty;
                estimatedMemoryBytes = 0L;
                diagnosticCount = 0;
            }
            else
            {
                state = session.State;
                var progress = session.Progress;
                progressPercent = progress.Percent;
                stage = progress.Stage;
                providerId = session.ActiveProviderId ?? string.Empty;
                estimatedMemoryBytes = session.MemoryMetrics.TotalEstimatedBytes;
                diagnosticCount = session.DiagnosticCount;
            }

            DispatchIfAlive(() =>
            {
                SessionState = state;
                SessionProgressPercent = progressPercent;
                SessionStage = stage;
                SessionProviderId = providerId;
                SessionEstimatedMemoryBytes = estimatedMemoryBytes;
                SessionDiagnosticCount = diagnosticCount;
            });
        }

        public long CurrentPreviewRequestId => _previewCoordinator.CurrentRequestId;

        public long CancelledPreviewRequestCount => _previewCoordinator.CancelledRequestCount;

        public long CurrentDumpRequestId => _dumpCoordinator.CurrentRequestId;

        public long CancelledDumpRequestCount => _dumpCoordinator.CancelledRequestCount;

        public long CurrentReferencesRequestId => _referencesCoordinator.CurrentRequestId;

        public long CancelledReferencesRequestCount => _referencesCoordinator.CancelledRequestCount;

        public long CurrentInspectorRequestId => _inspectorCoordinator.CurrentRequestId;

        public long CancelledInspectorRequestCount => _inspectorCoordinator.CancelledRequestCount;

        public long CurrentScriptRequestId => _scriptCoordinator.CurrentRequestId;

        public long CancelledScriptRequestCount => _scriptCoordinator.CancelledRequestCount;

        public long CurrentAnimationRequestId => _animationCoordinator.CurrentRequestId;

        public long CancelledAnimationRequestCount => _animationCoordinator.CancelledRequestCount;

        public long PreviewVersion => Interlocked.Read(ref _previewVersion);

        public BulkObservableCollection<TextAssetDialogueCardViewModel> DialogueCards { get; }

        public BulkObservableCollection<PreviewCandidateItem> PreviewCandidates { get; }

        public BulkObservableCollection<AssetReferenceItem> FilteredReferencedByItems { get; }

        public BulkObservableCollection<AssetReferenceItem> FilteredReferencesItems { get; }

        public BulkObservableCollection<AssetPropertyNode> MonoBehaviourTreeRoots { get; }

        public BulkObservableCollection<GameObjectComponentInfo> InspectorComponents { get; }

        public BulkObservableCollection<AssemblyExplorerFilterOption> AssemblyFilterOptions { get; }

        public BulkObservableCollection<AssemblyTypeEntry> FilteredAssemblyTypes { get; }

        public BulkObservableCollection<ScriptUsageItem> ScriptUsageItems { get; }

        public ShaderPreviewViewModel ShaderPreview { get; }

        public ComputeShaderPreviewViewModel ComputeShaderPreview { get; }
        public ShaderInspectionViewModel ShaderInspection { get; }

        public TextureMipmapViewModel TextureMipmap { get; }

        public TextureArraySliceViewModel TextureArraySlice { get; }

        public PreviewSessionStatistics GetStatistics() => PreviewSessionFormattingService.ComputeStatistics(
            activeKind: _activeKind,
            activeChannelCount: ActiveChannelCount,
            totalReferencedByCount: TotalReferencedByCount,
            totalReferencesCount: TotalReferencesCount,
            candidateCount: PreviewCandidates.Count,
            dialogueCardCount: DialogueCards.Count,
            inspectorComponentCount: InspectorComponents.Count,
            hasScriptSource: _hasScriptSource,
            hasMonoBehaviourTree: _hasMonoBehaviourTree);

        public bool IsComputeShaderPreviewVisible
        {
            get => _isComputeShaderPreviewVisible;
            private set
            {
                if (SetProperty(ref _isComputeShaderPreviewVisible, value))
                {
                    OnPropertyChanged(nameof(IsTextSurfaceVisible));
                }
            }
        }

        public PreviewSurfaceKind ActiveKind
        {
            get => _activeKind;
            set
            {
                if (SetProperty(ref _activeKind, value))
                {
                    ShaderInspection.Close();
                    OnPropertyChanged(nameof(IsShaderSurfaceVisible));
                    OnPropertyChanged(nameof(CanInspectShader));
                    OnPropertyChanged(nameof(HasActivePreview));
                    OnPropertyChanged(nameof(IsTextSurfaceVisible));
                    OnPropertyChanged(nameof(IsImageSurfaceVisible));
                    OnPropertyChanged(nameof(Is3DSurfaceVisible));
                    OnPropertyChanged(nameof(IsMediaSurfaceVisible));
                    OnPropertyChanged(nameof(IsMaterialSurfaceVisible));
                    OnPropertyChanged(nameof(IsTextureSurfaceVisible));
                    OnPropertyChanged(nameof(IsMesh3DSurfaceVisible));
                    OnPropertyChanged(nameof(IsMonoBehaviourSurfaceVisible));
                }
            }
        }

        public bool IsMaterialSurfaceVisible => _activeKind == PreviewSurfaceKind.Material;
        public bool IsShaderSurfaceVisible => _activeKind == PreviewSurfaceKind.Shader;
        public bool CanInspectShader => _activeKind is PreviewSurfaceKind.Shader or PreviewSurfaceKind.Material
            or PreviewSurfaceKind.Mesh3D or PreviewSurfaceKind.Animation3D or PreviewSurfaceKind.Scene3D;

        public bool IsTextureSurfaceVisible => _activeKind == PreviewSurfaceKind.Texture;

        public bool IsMesh3DSurfaceVisible => _activeKind == PreviewSurfaceKind.Mesh3D;

        public bool IsMonoBehaviourSurfaceVisible => _activeKind == PreviewSurfaceKind.MonoBehaviour;

        public bool HasActivePreview => _activeKind != PreviewSurfaceKind.None;

        public bool IsTextSurfaceVisible =>
            _activeKind is PreviewSurfaceKind.Text
                or PreviewSurfaceKind.MonoBehaviour
                or PreviewSurfaceKind.AnimatorGraph
                or PreviewSurfaceKind.Prefab
            && !_isDialogueCardsVisible
            && !_hasMonoBehaviourTree
            && !_isGameObjectInspectorVisible
            && !_isComputeShaderPreviewVisible;

        public bool IsImageSurfaceVisible =>
            _activeKind is PreviewSurfaceKind.Texture
                or PreviewSurfaceKind.Sprite
                or PreviewSurfaceKind.Font
                or PreviewSurfaceKind.Animation2D;

        public bool Is3DSurfaceVisible =>
            _activeKind is PreviewSurfaceKind.Mesh3D
                or PreviewSurfaceKind.Animation3D
                or PreviewSurfaceKind.Avatar
                or PreviewSurfaceKind.Material;

        public bool IsMediaSurfaceVisible =>
            _activeKind is PreviewSurfaceKind.Audio
                or PreviewSurfaceKind.Video;

        public AssetItem? ActiveAsset
        {
            get => _activeAsset;
            set
            {
                if (SetProperty(ref _activeAsset, value))
                    ShaderInspection.Close();
            }
        }

        public bool IsPreviewEnabled
        {
            get => _isPreviewEnabled;
            set
            {
                if (SetProperty(ref _isPreviewEnabled, value) && !value)
                {
                    ShaderInspection.Close();
                    ClearMonoBehaviourTreeCore();
                    ClearGameObjectInspectorCore();
                    ClearComputeShaderPreviewCore();
                }
            }
        }

        public bool IsDisplayInfoEnabled
        {
            get => _isDisplayInfoEnabled;
            set
            {
                if (SetProperty(ref _isDisplayInfoEnabled, value))
                {
                    OnPropertyChanged(nameof(IsInfoOverlayVisible));
                }
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            set => SetProperty(ref _isLoading, value);
        }

        public string LoadingStatusText
        {
            get => _loadingStatusText;
            set => SetProperty(ref _loadingStatusText, value ?? string.Empty);
        }

        public string PreviewTitle
        {
            get => _previewTitle;
            set => SetProperty(ref _previewTitle, value ?? string.Empty);
        }

        public string PreviewSubtitle
        {
            get => _previewSubtitle;
            set => SetProperty(ref _previewSubtitle, value ?? string.Empty);
        }

        public string PreviewMetadataSummary
        {
            get => _previewMetadataSummary;
            set
            {
                if (SetProperty(ref _previewMetadataSummary, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(IsInfoOverlayVisible));
                }
            }
        }

        public bool IsInfoOverlayVisible =>
            _isDisplayInfoEnabled && !string.IsNullOrWhiteSpace(_previewMetadataSummary);

        public bool IsInfoExpanded
        {
            get => _isInfoExpanded;
            set
            {
                if (SetProperty(ref _isInfoExpanded, value))
                {
                    OnPropertyChanged(nameof(InfoToggleGlyph));
                }
            }
        }

        public string InfoToggleGlyph => _isInfoExpanded ? "▼" : "▲";

        public bool ToggleInfoExpanded()
        {
            IsInfoExpanded = !_isInfoExpanded;
            return _isInfoExpanded;
        }

        public bool HasDialoguePreview
        {
            get => _hasDialoguePreview;
            private set
            {
                if (SetProperty(ref _hasDialoguePreview, value))
                {
                    OnPropertyChanged(nameof(IsDialogueDetailsVisible));
                }
            }
        }

        public bool IsDialogueDetailsVisible => _hasDialoguePreview && !_isDialogueCardsVisible;

        public string TextContent
        {
            get => _textContent;
            set => SetProperty(ref _textContent, value ?? string.Empty);
        }

        public string DumpTextContent
        {
            get => _dumpTextContent;
            set => SetProperty(ref _dumpTextContent, value ?? string.Empty);
        }

        public bool IsDumpLoading
        {
            get => _isDumpLoading;
            set => SetProperty(ref _isDumpLoading, value);
        }

        public RightPanelTab ActiveRightTab
        {
            get => _activeRightTab;
            set
            {
                var prevPreview = IsPreviewTabActive;
                var prevDump = IsDumpTabActive;
                var prevReferences = IsReferencesTabActive;
                var prevScript = IsScriptTabActive;
                if (SetProperty(ref _activeRightTab, value))
                {
                    if (IsPreviewTabActive != prevPreview)
                    {
                        OnPropertyChanged(nameof(IsPreviewTabActive));
                        ShaderPreview.SetSuspended(!IsPreviewTabActive);
                        if (!IsPreviewTabActive)
                            ShaderInspection.Close();
                    }

                    if (IsDumpTabActive != prevDump)
                    {
                        OnPropertyChanged(nameof(IsDumpTabActive));
                    }

                    if (IsReferencesTabActive != prevReferences)
                    {
                        if (!IsReferencesTabActive) SuspendReferencesForHiddenTab();
                        OnPropertyChanged(nameof(IsReferencesTabActive));
                    }

                    if (IsScriptTabActive != prevScript)
                    {
                        OnPropertyChanged(nameof(IsScriptTabActive));
                    }
                }
            }
        }

        public bool IsPreviewTabActive => _activeRightTab == RightPanelTab.Preview;

        public bool IsDumpTabActive
        {
            get => _activeRightTab == RightPanelTab.Dump;
            set
            {
                if (value)
                {
                    ActiveRightTab = RightPanelTab.Dump;
                }
                else if (_activeRightTab == RightPanelTab.Dump)
                {
                    ActiveRightTab = RightPanelTab.Preview;
                }
            }
        }

        public bool IsReferencesTabActive
        {
            get => _activeRightTab == RightPanelTab.References;
            set
            {
                if (value)
                {
                    ActiveRightTab = RightPanelTab.References;
                }
                else if (_activeRightTab == RightPanelTab.References)
                {
                    ActiveRightTab = RightPanelTab.Preview;
                }
            }
        }

        public bool IsScriptTabActive
        {
            get => _activeRightTab == RightPanelTab.Script;
            set
            {
                if (value)
                {
                    ActiveRightTab = RightPanelTab.Script;
                }
                else if (_activeRightTab == RightPanelTab.Script)
                {
                    ActiveRightTab = RightPanelTab.Preview;
                }
            }
        }

        public bool IsReferencesLoading
        {
            get => _isReferencesLoading;
            set => SetProperty(ref _isReferencesLoading, value);
        }

        public BulkObservableCollection<VisualLinkedTextureCardViewModel> VisualLinkedTextures { get; }

        public BulkObservableCollection<VisualOutfitTargetItem> VisualOutfitTargets { get; }

        public bool HasVisualLinkedTextures => VisualLinkedTextures.Count > 0;

        public bool HasVisualOutfitTargets => VisualOutfitTargets.Count > 0;

        public bool HasVisualReferences => HasVisualLinkedTextures || HasVisualOutfitTargets;

        public bool IsVisualReferencesExpanded
        {
            get => _isVisualReferencesExpanded;
            set
            {
                if (SetProperty(ref _isVisualReferencesExpanded, value))
                {
                    OnPropertyChanged(nameof(VisualReferencesToggleGlyph));
                }
            }
        }

        public string VisualReferencesToggleGlyph => _isVisualReferencesExpanded ? "▾" : "▸";

        public string VisualReferencesHeaderText =>
            PreviewSessionFormattingService.FormatVisualReferencesHeader(
                VisualLinkedTextures.Count,
                _visualTexturesSectionTitle,
                VisualOutfitTargets.Count,
                _visualOutfitsSectionTitle);

        public string VisualTexturesSectionHeader => $"{_visualTexturesSectionTitle} ({VisualLinkedTextures.Count})";

        public string VisualOutfitsSectionHeader => $"{_visualOutfitsSectionTitle} ({VisualOutfitTargets.Count})";

        public IReadOnlyList<string> ExportableLinkedUniqueIds => _exportableLinkedUniqueIds;

        public int ExportableLinkedCount => _exportableLinkedUniqueIds.Count;

        public bool HasExportableLinkedAssets => _exportableLinkedUniqueIds.Count > 1;

        public string ExportLinkedButtonText => $"Export Linked ({_exportableLinkedUniqueIds.Count})";

        public ReferencesTypeFilter ActiveReferencesTypeFilter
        {
            get => _activeReferencesTypeFilter;
            set
            {
                if (SetProperty(ref _activeReferencesTypeFilter, value))
                {
                    NotifyReferencesFilterChipStates();
                    if (_referenceBrowser != null) AsyncTaskObserver.Observe(LoadReferencePagesAsync(0, 0), "filter-reference-pages-by-type");
                    else if (!IsReferencesLoading || _allReferencedBy.Count > 0 || _allReferences.Count > 0) ScheduleFallbackReferencesFilter(debounce: false);
                }
            }
        }

        public bool IsRefFilterAll => _activeReferencesTypeFilter == ReferencesTypeFilter.All;
        public bool IsRefFilterTextures => _activeReferencesTypeFilter == ReferencesTypeFilter.Textures;
        public bool IsRefFilterMaterials => _activeReferencesTypeFilter == ReferencesTypeFilter.Materials;
        public bool IsRefFilterMeshes => _activeReferencesTypeFilter == ReferencesTypeFilter.Meshes;
        public bool IsRefFilterAnimations => _activeReferencesTypeFilter == ReferencesTypeFilter.Animations;
        public bool IsRefFilterObjects => _activeReferencesTypeFilter == ReferencesTypeFilter.Objects;

        public string RefFilterAllLabel
        {
            get => _refFilterAllLabel;
            private set => SetProperty(ref _refFilterAllLabel, value);
        }

        public string RefFilterTexturesLabel
        {
            get => _refFilterTexturesLabel;
            private set => SetProperty(ref _refFilterTexturesLabel, value);
        }

        public string RefFilterMaterialsLabel
        {
            get => _refFilterMaterialsLabel;
            private set => SetProperty(ref _refFilterMaterialsLabel, value);
        }

        public string RefFilterMeshesLabel
        {
            get => _refFilterMeshesLabel;
            private set => SetProperty(ref _refFilterMeshesLabel, value);
        }

        public string RefFilterAnimationsLabel
        {
            get => _refFilterAnimationsLabel;
            private set => SetProperty(ref _refFilterAnimationsLabel, value);
        }

        public string RefFilterObjectsLabel
        {
            get => _refFilterObjectsLabel;
            private set => SetProperty(ref _refFilterObjectsLabel, value);
        }

        public void ToggleVisualReferencesExpanded()
        {
            IsVisualReferencesExpanded = !IsVisualReferencesExpanded;
        }

        public void SetReferencesTypeFilter(ReferencesTypeFilter filter)
        {
            ActiveReferencesTypeFilter = filter;
        }

        private void NotifyReferencesFilterChipStates()
        {
            OnPropertyChanged(nameof(IsRefFilterAll));
            OnPropertyChanged(nameof(IsRefFilterTextures));
            OnPropertyChanged(nameof(IsRefFilterMaterials));
            OnPropertyChanged(nameof(IsRefFilterMeshes));
            OnPropertyChanged(nameof(IsRefFilterAnimations));
            OnPropertyChanged(nameof(IsRefFilterObjects));
        }

        public string ReferencesFilterText
        {
            get => _referencesFilterText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _referencesFilterText, normalized))
                {
                    if (_referenceBrowser != null) AsyncTaskObserver.Observe(LoadReferencePagesAsync(0, 0, debounce: true), "filter-reference-pages-by-text");
                    else if (!IsReferencesLoading || _allReferencedBy.Count > 0 || _allReferences.Count > 0) ScheduleFallbackReferencesFilter(debounce: true);
                }
            }
        }

        public string ReferencesTargetTitle
        {
            get => _referencesTargetTitle;
            private set => SetProperty(ref _referencesTargetTitle, value ?? DefaultReferencesTargetTitle);
        }

        public string ReferencesHeaderSummary
        {
            get => _referencesHeaderSummary;
            private set => SetProperty(ref _referencesHeaderSummary, value ?? DefaultReferencesSummary);
        }

        public string ReferencedBySectionHeader
        {
            get => _referencedBySectionHeader;
            private set => SetProperty(ref _referencedBySectionHeader, value ?? DefaultReferencedByHeader);
        }

        public string ReferencesSectionHeader
        {
            get => _referencesSectionHeader;
            private set => SetProperty(ref _referencesSectionHeader, value ?? DefaultReferencesHeader);
        }

        public bool HasReferencedByItems
        {
            get => _hasReferencedByItems;
            private set => SetProperty(ref _hasReferencedByItems, value);
        }

        public bool HasReferencesItems
        {
            get => _hasReferencesItems;
            private set => SetProperty(ref _hasReferencesItems, value);
        }

        public bool HasNoReferences
        {
            get => _hasNoReferences;
            private set => SetProperty(ref _hasNoReferences, value);
        }

        public AssetReferenceItem? SelectedReferenceItem
        {
            get => _selectedReferenceItem;
            set
            {
                if (_syncingReferenceSelection)
                {
                    SetProperty(ref _selectedReferenceItem, value);
                    return;
                }

                _syncingReferenceSelection = true;
                try
                {
                    var changed = SetProperty(ref _selectedReferenceItem, value);
                    if (value == null)
                    {
                        SetProperty(ref _selectedIncomingReferenceItem, null, nameof(SelectedIncomingReferenceItem));
                        SetProperty(ref _selectedOutgoingReferenceItem, null, nameof(SelectedOutgoingReferenceItem));
                    }
                    else if (changed)
                    {
                        if (value.Direction == AssetReferenceDirection.ReferencedBy)
                        {
                            SetProperty(ref _selectedIncomingReferenceItem, value, nameof(SelectedIncomingReferenceItem));
                            SetProperty(ref _selectedOutgoingReferenceItem, null, nameof(SelectedOutgoingReferenceItem));
                        }
                        else
                        {
                            SetProperty(ref _selectedOutgoingReferenceItem, value, nameof(SelectedOutgoingReferenceItem));
                            SetProperty(ref _selectedIncomingReferenceItem, null, nameof(SelectedIncomingReferenceItem));
                        }
                    }
                }
                finally
                {
                    _syncingReferenceSelection = false;
                }
            }
        }

        public AssetReferenceItem? SelectedIncomingReferenceItem
        {
            get => _selectedIncomingReferenceItem;
            set
            {
                if (_syncingReferenceSelection)
                {
                    SetProperty(ref _selectedIncomingReferenceItem, value);
                    return;
                }

                _syncingReferenceSelection = true;
                try
                {
                    if (!SetProperty(ref _selectedIncomingReferenceItem, value))
                    {
                        return;
                    }

                    if (value != null)
                    {
                        SetProperty(ref _selectedOutgoingReferenceItem, null, nameof(SelectedOutgoingReferenceItem));
                        SetProperty(ref _selectedReferenceItem, value, nameof(SelectedReferenceItem));
                    }
                    else if (_selectedOutgoingReferenceItem == null)
                    {
                        SetProperty(ref _selectedReferenceItem, null, nameof(SelectedReferenceItem));
                    }
                }
                finally
                {
                    _syncingReferenceSelection = false;
                }
            }
        }

        public AssetReferenceItem? SelectedOutgoingReferenceItem
        {
            get => _selectedOutgoingReferenceItem;
            set
            {
                if (_syncingReferenceSelection)
                {
                    SetProperty(ref _selectedOutgoingReferenceItem, value);
                    return;
                }

                _syncingReferenceSelection = true;
                try
                {
                    if (!SetProperty(ref _selectedOutgoingReferenceItem, value))
                    {
                        return;
                    }

                    if (value != null)
                    {
                        SetProperty(ref _selectedIncomingReferenceItem, null, nameof(SelectedIncomingReferenceItem));
                        SetProperty(ref _selectedReferenceItem, value, nameof(SelectedReferenceItem));
                    }
                    else if (_selectedIncomingReferenceItem == null)
                    {
                        SetProperty(ref _selectedReferenceItem, null, nameof(SelectedReferenceItem));
                    }
                }
                finally
                {
                    _syncingReferenceSelection = false;
                }
            }
        }

        private void ClearSelectedReferenceItemsCore()
        {
            _syncingReferenceSelection = true;
            try
            {
                SetProperty(ref _selectedIncomingReferenceItem, null, nameof(SelectedIncomingReferenceItem));
                SetProperty(ref _selectedOutgoingReferenceItem, null, nameof(SelectedOutgoingReferenceItem));
                SetProperty(ref _selectedReferenceItem, null, nameof(SelectedReferenceItem));
            }
            finally
            {
                _syncingReferenceSelection = false;
            }
        }

        public int TotalReferencedByCount => _referencePages?.Incoming.TotalCount ?? _allReferencedBy.Count;

        public int TotalReferencesCount => _referencePages?.Outgoing.TotalCount ?? _allReferences.Count;

        public bool IsDialogueCardsVisible
        {
            get => _isDialogueCardsVisible;
            set
            {
                if (SetProperty(ref _isDialogueCardsVisible, value))
                {
                    OnPropertyChanged(nameof(IsTextSurfaceVisible));
                    OnPropertyChanged(nameof(IsDialogueDetailsVisible));
                }
            }
        }

        public TextAssetDisplayMode DialogueDisplayMode
        {
            get => _dialogueDisplayMode;
            set
            {
                if (SetProperty(ref _dialogueDisplayMode, value))
                {
                    ApplyDialogueModeTextCore(value);
                }
            }
        }

        public PreviewChannelMask ChannelMask
        {
            get => _channelMask;
            set => ApplyChannelMaskCore(value & PreviewChannelMask.All);
        }

        public bool ShowRed
        {
            get => _showRed;
            set => SetSingleChannelCore(PreviewChannelMask.Red, value);
        }

        public bool ShowGreen
        {
            get => _showGreen;
            set => SetSingleChannelCore(PreviewChannelMask.Green, value);
        }

        public bool ShowBlue
        {
            get => _showBlue;
            set => SetSingleChannelCore(PreviewChannelMask.Blue, value);
        }

        public bool ShowAlpha
        {
            get => _showAlpha;
            set => SetSingleChannelCore(PreviewChannelMask.Alpha, value);
        }

        public int ActiveChannelCount =>
            (_showRed ? 1 : 0) + (_showGreen ? 1 : 0) + (_showBlue ? 1 : 0) + (_showAlpha ? 1 : 0);

        public string ChannelSummaryText => FormatChannelSummary(_showRed, _showGreen, _showBlue, _showAlpha);

        public PreviewCandidateItem? SelectedPreviewCandidate
        {
            get => _selectedPreviewCandidate;
            set => SetProperty(ref _selectedPreviewCandidate, value);
        }

        public bool HasCandidates
        {
            get => _hasCandidates;
            private set => SetProperty(ref _hasCandidates, value);
        }

        public string CandidateSelectorLabel
        {
            get => _candidateSelectorLabel;
            set => SetProperty(ref _candidateSelectorLabel, string.IsNullOrWhiteSpace(value) ? DefaultCandidateLabel : value);
        }

        public string CacheBadgeText
        {
            get => _cacheBadgeText;
            private set => SetProperty(ref _cacheBadgeText, value ?? string.Empty);
        }

        public bool IsCacheBadgeVisible
        {
            get => _isCacheBadgeVisible;
            private set => SetProperty(ref _isCacheBadgeVisible, value);
        }

        public bool LastPreviewWasFromCache
        {
            get => _lastPreviewWasFromCache;
            private set => SetProperty(ref _lastPreviewWasFromCache, value);
        }

        public string? LastPreviewSourceKind
        {
            get => _lastPreviewSourceKind;
            private set => SetProperty(ref _lastPreviewSourceKind, value);
        }

        public bool LastPreviewMaterialsLoading
        {
            get => _lastPreviewMaterialsLoading;
            private set => SetProperty(ref _lastPreviewMaterialsLoading, value);
        }

        public ShaderPreviewDiagnosticInfo? ShaderPreviewDiagnostic
        {
            get => _shaderPreviewDiagnostic;
            private set => SetProperty(ref _shaderPreviewDiagnostic, value);
        }

        public string ShaderPreviewModeBadgeText
        {
            get => _shaderPreviewModeBadgeText;
            private set => SetProperty(ref _shaderPreviewModeBadgeText, value ?? string.Empty);
        }

        public string ShaderPreviewModeTooltip
        {
            get => _shaderPreviewModeTooltip;
            private set => SetProperty(ref _shaderPreviewModeTooltip, value ?? string.Empty);
        }

        public bool IsShaderPreviewModeBadgeVisible
        {
            get => _isShaderPreviewModeBadgeVisible;
            private set => SetProperty(ref _isShaderPreviewModeBadgeVisible, value);
        }

        // MonoBehaviour Searchable Tree / JSON Viewer properties

        protected override void OnPropertyChanged(string? propertyName = null)
        {
            base.OnPropertyChanged(propertyName);
            if (string.Equals(propertyName, nameof(MonoBehaviourFilterText), StringComparison.Ordinal))
            {
                base.OnPropertyChanged(nameof(MonoBehaviourFilterTextInput));
            }
        }

        public string MonoBehaviourFilterTextInput
        {
            get => _monoBehaviourFilterText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _monoBehaviourFilterText, normalized, nameof(MonoBehaviourFilterTextInput)))
                {
                    base.OnPropertyChanged(nameof(MonoBehaviourFilterText));
                    ScheduleFilterFlatMonoBehaviourNodes(normalized);
                }
            }
        }

        public string MonoBehaviourFilterText
        {
            get => _monoBehaviourFilterText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _monoBehaviourFilterText, normalized))
                {
                    ApplyMonoBehaviourFilterCore();
                    if (_monoBehaviourFilterDebounceMs <= 0)
                    {
                        CancelMonoBehaviourVirtualizationWork();
                        SyncFlatMonoBehaviourNodesFromRoots(MonoBehaviourTreeRoots, preserveSelection: true);
                    }
                    else
                    {
                        ScheduleFilterFlatMonoBehaviourNodes(normalized);
                    }
                }
            }
        }

        public bool HasMonoBehaviourTree
        {
            get => _hasMonoBehaviourTree;
            private set
            {
                if (SetProperty(ref _hasMonoBehaviourTree, value))
                {
                    OnPropertyChanged(nameof(IsMonoBehaviourPanelVisible));
                    OnPropertyChanged(nameof(IsMonoBehaviourTreeViewVisible));
                    OnPropertyChanged(nameof(IsMonoBehaviourJsonViewVisible));
                    OnPropertyChanged(nameof(IsTextSurfaceVisible));
                }
            }
        }

        public bool IsMonoBehaviourJsonMode
        {
            get => _isMonoBehaviourJsonMode;
            set
            {
                if (SetProperty(ref _isMonoBehaviourJsonMode, value))
                {
                    OnPropertyChanged(nameof(IsMonoBehaviourTreeViewVisible));
                    OnPropertyChanged(nameof(IsMonoBehaviourJsonViewVisible));
                    OnPropertyChanged(nameof(MonoBehaviourModeToggleLabel));
                    OnMonoBehaviourViewModeChanged(value);
                }
            }
        }

        public bool IsMonoBehaviourPanelVisible => _hasMonoBehaviourTree && !_isGameObjectInspectorVisible;

        public bool IsMonoBehaviourTreeViewVisible => _hasMonoBehaviourTree && !_isMonoBehaviourJsonMode && !_isGameObjectInspectorVisible;

        public bool IsMonoBehaviourJsonViewVisible => _hasMonoBehaviourTree && _isMonoBehaviourJsonMode && !_isGameObjectInspectorVisible;

        public string MonoBehaviourModeToggleLabel => _isMonoBehaviourJsonMode ? "Tree" : "JSON";

        public string MonoBehaviourScriptTitle
        {
            get => _monoBehaviourScriptTitle;
            private set => SetProperty(ref _monoBehaviourScriptTitle, value ?? string.Empty);
        }

        public string MonoBehaviourSummaryText
        {
            get => _monoBehaviourSummaryText;
            private set => SetProperty(ref _monoBehaviourSummaryText, value ?? string.Empty);
        }

        public int MonoBehaviourPPtrCount
        {
            get => _monoBehaviourPPtrCount;
            private set => SetProperty(ref _monoBehaviourPPtrCount, value);
        }

        public string MonoBehaviourJsonText
        {
            get => _monoBehaviourJsonText;
            private set => SetProperty(ref _monoBehaviourJsonText, value ?? string.Empty);
        }

        public string MonoBehaviourFullJsonText
        {
            get => _monoBehaviourFullJsonText;
            private set => SetProperty(ref _monoBehaviourFullJsonText, value ?? string.Empty);
        }

        // Scene Hierarchy GameObject Component Inspector properties

        public bool IsGameObjectInspectorVisible
        {
            get => _isGameObjectInspectorVisible;
            private set
            {
                if (SetProperty(ref _isGameObjectInspectorVisible, value))
                {
                    OnPropertyChanged(nameof(IsMonoBehaviourPanelVisible));
                    OnPropertyChanged(nameof(IsMonoBehaviourTreeViewVisible));
                    OnPropertyChanged(nameof(IsMonoBehaviourJsonViewVisible));
                    OnPropertyChanged(nameof(IsTextSurfaceVisible));
                }
            }
        }

        public bool IsGameObjectInspectorLoading
        {
            get => _isGameObjectInspectorLoading;
            set => SetProperty(ref _isGameObjectInspectorLoading, value);
        }

        public GameObjectInspectorSnapshot? InspectedGameObject
        {
            get => _inspectedGameObject;
            private set => SetProperty(ref _inspectedGameObject, value);
        }

        public string InspectorFilterText
        {
            get => _inspectorFilterText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _inspectorFilterText, normalized))
                {
                    ApplyInspectorFilterCore();
                }
            }
        }

        public string InspectorComponentsHeader
        {
            get => _inspectorComponentsHeader;
            private set => SetProperty(ref _inspectorComponentsHeader, value ?? DefaultInspectorComponentsHeader);
        }

        // Back / Forward Navigation History properties

        public bool CanNavigateBack
        {
            get => _canNavigateBack;
            private set => SetProperty(ref _canNavigateBack, value);
        }

        public bool CanNavigateForward
        {
            get => _canNavigateForward;
            private set => SetProperty(ref _canNavigateForward, value);
        }

        public string NavigateBackTooltip
        {
            get => _navigateBackTooltip;
            private set => SetProperty(ref _navigateBackTooltip, value ?? DefaultNavigateBackTooltip);
        }

        public string NavigateForwardTooltip
        {
            get => _navigateForwardTooltip;
            private set => SetProperty(ref _navigateForwardTooltip, value ?? DefaultNavigateForwardTooltip);
        }

        // Integrated Script Decompiler properties

        public bool IsScriptLoading
        {
            get => _isScriptLoading;
            private set => SetProperty(ref _isScriptLoading, value);
        }

        public bool HasScriptSource
        {
            get => _hasScriptSource;
            private set => SetProperty(ref _hasScriptSource, value);
        }

        public string ScriptTitle
        {
            get => _scriptTitle;
            private set => SetProperty(ref _scriptTitle, value ?? DefaultScriptTitle);
        }

        public string ScriptSummaryText
        {
            get => _scriptSummaryText;
            private set => SetProperty(ref _scriptSummaryText, value ?? DefaultScriptSummary);
        }

        public string ScriptBackendBadge
        {
            get => _scriptBackendBadge;
            private set
            {
                var normalized = value ?? string.Empty;
                var prevHas = HasScriptBackendBadge;
                if (SetProperty(ref _scriptBackendBadge, normalized) && HasScriptBackendBadge != prevHas)
                {
                    OnPropertyChanged(nameof(HasScriptBackendBadge));
                }
            }
        }

        public bool HasScriptBackendBadge => !string.IsNullOrWhiteSpace(_scriptBackendBadge);

        public string ScriptSourceCode
        {
            get => _scriptSourceCode;
            private set => SetProperty(ref _scriptSourceCode, value ?? string.Empty);
        }

        public string ScriptFullSourceCode
        {
            get => _scriptFullSourceCode;
            private set
            {
                var normalized = value ?? string.Empty;
                var prevCanSave = CanSaveOrCopyScript;
                if (SetProperty(ref _scriptFullSourceCode, normalized) && CanSaveOrCopyScript != prevCanSave)
                {
                    OnPropertyChanged(nameof(CanSaveOrCopyScript));
                }
            }
        }

        public bool CanSaveOrCopyScript => !string.IsNullOrWhiteSpace(_scriptFullSourceCode);

        public string ScriptSearchText
        {
            get => _scriptSearchText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _scriptSearchText, normalized))
                {
                    ApplyScriptSearchCore();
                }
            }
        }

        public string ScriptSearchMatchSummary
        {
            get => _scriptSearchMatchSummary;
            private set
            {
                var normalized = value ?? string.Empty;
                var prevHas = HasScriptSearchMatchSummary;
                if (SetProperty(ref _scriptSearchMatchSummary, normalized) && HasScriptSearchMatchSummary != prevHas)
                {
                    OnPropertyChanged(nameof(HasScriptSearchMatchSummary));
                }
            }
        }

        public bool HasScriptSearchMatchSummary => !string.IsNullOrWhiteSpace(_scriptSearchMatchSummary);

        public bool IsScriptSearchFilterOnly
        {
            get => _isScriptSearchFilterOnly;
            set
            {
                if (SetProperty(ref _isScriptSearchFilterOnly, value))
                {
                    ApplyScriptSearchCore();
                }
            }
        }

        public bool IsScriptWordWrapEnabled
        {
            get => _isScriptWordWrapEnabled;
            set => SetProperty(ref _isScriptWordWrapEnabled, value);
        }

        public string ScriptDiagnosticText
        {
            get => _scriptDiagnosticText;
            private set
            {
                var normalized = value ?? string.Empty;
                var prevHas = HasScriptDiagnostic;
                if (SetProperty(ref _scriptDiagnosticText, normalized) && HasScriptDiagnostic != prevHas)
                {
                    OnPropertyChanged(nameof(HasScriptDiagnostic));
                }
            }
        }

        public bool HasScriptDiagnostic => !string.IsNullOrWhiteSpace(_scriptDiagnosticText);

        public string ScriptAssemblyName
        {
            get => _scriptAssemblyName;
            private set => SetProperty(ref _scriptAssemblyName, value ?? string.Empty);
        }

        public string ScriptNamespace
        {
            get => _scriptNamespace;
            private set => SetProperty(ref _scriptNamespace, value ?? string.Empty);
        }

        public string ScriptClassName
        {
            get => _scriptClassName;
            private set => SetProperty(ref _scriptClassName, value ?? string.Empty);
        }

        public IReadOnlyList<ScriptMethodSymbol> ScriptMethodSymbols => _scriptMethodSymbols;

        // Lazy Assembly Explorer & Script Used By properties

        public bool IsAssemblyExplorerVisible
        {
            get => _isAssemblyExplorerVisible;
            set => SetProperty(ref _isAssemblyExplorerVisible, value);
        }

        public bool IsAssemblyExplorerLoading
        {
            get => _isAssemblyExplorerLoading;
            private set => SetProperty(ref _isAssemblyExplorerLoading, value);
        }

        public bool HasAssemblyExplorerCatalog
        {
            get => _hasAssemblyExplorerCatalog;
            private set => SetProperty(ref _hasAssemblyExplorerCatalog, value);
        }

        public string AssemblyExplorerStatusText
        {
            get => _assemblyExplorerStatusText;
            private set => SetProperty(ref _assemblyExplorerStatusText, value ?? DefaultAssemblyExplorerStatus);
        }

        public string AssemblyExplorerSearchText
        {
            get => _assemblyExplorerSearchText;
            set
            {
                var normalized = value ?? string.Empty;
                if (SetProperty(ref _assemblyExplorerSearchText, normalized))
                {
                    ApplyAssemblyExplorerFilterCore();
                }
            }
        }

        public bool ShowGameAssembliesOnly
        {
            get => _showGameAssembliesOnly;
            set
            {
                if (SetProperty(ref _showGameAssembliesOnly, value))
                {
                    RebuildAssemblyFilterOptionsAndFilterCore();
                }
            }
        }

        public AssemblyExplorerFilterOption? SelectedAssemblyFilterOption
        {
            get => _selectedAssemblyFilterOption;
            set
            {
                if (SetProperty(ref _selectedAssemblyFilterOption, value))
                {
                    ApplyAssemblyExplorerFilterCore();
                }
            }
        }

        public AssemblyTypeEntry? SelectedAssemblyType
        {
            get => _selectedAssemblyType;
            set => SetProperty(ref _selectedAssemblyType, value);
        }

        public string AssemblyExplorerFilterSummary
        {
            get => _assemblyExplorerFilterSummary;
            private set
            {
                var normalized = value ?? string.Empty;
                var prevHas = HasAssemblyExplorerFilterSummary;
                if (SetProperty(ref _assemblyExplorerFilterSummary, normalized) && HasAssemblyExplorerFilterSummary != prevHas)
                {
                    OnPropertyChanged(nameof(HasAssemblyExplorerFilterSummary));
                }
            }
        }

        public bool HasAssemblyExplorerFilterSummary => !string.IsNullOrWhiteSpace(_assemblyExplorerFilterSummary);

        public bool IsScriptUsageLoading
        {
            get => _isScriptUsageLoading;
            private set
            {
                var prevVis = IsScriptUsagePanelVisible;
                if (SetProperty(ref _isScriptUsageLoading, value) && IsScriptUsagePanelVisible != prevVis)
                {
                    OnPropertyChanged(nameof(IsScriptUsagePanelVisible));
                }
            }
        }

        public bool HasScriptUsages
        {
            get => _hasScriptUsages;
            private set
            {
                var prevVis = IsScriptUsagePanelVisible;
                if (SetProperty(ref _hasScriptUsages, value) && IsScriptUsagePanelVisible != prevVis)
                {
                    OnPropertyChanged(nameof(IsScriptUsagePanelVisible));
                }
            }
        }

        public bool IsScriptUsagePanelVisible => _hasScriptUsages || _isScriptUsageLoading;

        public string ScriptUsageHeaderText
        {
            get => _scriptUsageHeaderText;
            private set => SetProperty(ref _scriptUsageHeaderText, value ?? DefaultScriptUsageHeader);
        }

        public ScriptUsageItem? SelectedScriptUsageItem
        {
            get => _selectedScriptUsageItem;
            set => SetProperty(ref _selectedScriptUsageItem, value);
        }

        public AssemblyCatalogSnapshot AssemblyCatalog => _assemblyCatalog;

        public Il2CppMetadataAuditReport? LastIl2CppAuditReport
        {
            get => _lastIl2CppAuditReport;
            private set
            {
                if (SetProperty(ref _lastIl2CppAuditReport, value))
                {
                    OnPropertyChanged(nameof(HasIl2CppAuditReport));
                }
            }
        }

        public bool HasIl2CppAuditReport => _lastIl2CppAuditReport != null;

        public string Il2CppAuditSummaryBanner
        {
            get => _il2CppAuditSummaryBanner;
            private set
            {
                var normalized = value ?? string.Empty;
                var prevHas = HasIl2CppAuditSummaryBanner;
                if (SetProperty(ref _il2CppAuditSummaryBanner, normalized) && HasIl2CppAuditSummaryBanner != prevHas)
                {
                    OnPropertyChanged(nameof(HasIl2CppAuditSummaryBanner));
                }
            }
        }

        public bool HasIl2CppAuditSummaryBanner => !string.IsNullOrWhiteSpace(_il2CppAuditSummaryBanner);

        public static string TruncatePreviewText(string? text, string fallbackText = "")
            => PreviewSessionFormattingService.TruncatePreviewText(text, fallbackText, MaxPreviewTextChars);

        public static string FormatHexPreview(ReadOnlySpan<byte> data, int maxBytes = 4096)
            => PreviewSessionFormattingService.FormatHexDump(data, maxBytes);

        public static string FormatChannelSummary(bool showRed, bool showGreen, bool showBlue, bool showAlpha)
            => PreviewSessionFormattingService.FormatChannelSummary(showRed, showGreen, showBlue, showAlpha);

        public long NextPreviewVersion()
        {
            return Interlocked.Increment(ref _previewVersion);
        }

        internal void SyncPreviewVersion(long externalVersion)
        {
            Interlocked.Exchange(ref _previewVersion, externalVersion);
        }

        private CancellationToken TryBeginRequest(AsyncPreviewRequestCoordinator coordinator, out long requestId)
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            try
            {
                return coordinator.BeginNewRequest(out requestId);
            }
            catch (ObjectDisposedException)
            {
                requestId = 0;
                return CancelledToken;
            }
        }

        private bool IsCoordinatorCurrent(
            AsyncPreviewRequestCoordinator coordinator,
            long requestId,
            CancellationToken cancellationToken = default)
        {
            if (IsDisposed || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            try
            {
                return coordinator.IsCurrent(requestId);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        private void CancelCoordinatorSafely(AsyncPreviewRequestCoordinator coordinator)
        {
            if (IsDisposed)
            {
                return;
            }

            try
            {
                coordinator.CancelCurrent();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void DispatchIfAlive(Action action)
        {
            if (IsDisposed)
            {
                return;
            }

            _dispatchToUi(() =>
            {
                if (IsDisposed)
                {
                    return;
                }

                action();
            });
        }

        public CancellationToken BeginPreviewRequest(out long requestId)
        {
            return BeginPreviewRequest(out requestId, out _, loadingStatus: null);
        }

        public CancellationToken BeginPreviewRequest(out long requestId, out long previewVersion, string? loadingStatus = null)
        {
            previewVersion = Interlocked.Read(ref _previewVersion);
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_previewCoordinator, out requestId);
            DispatchIfAlive(() =>
            {
                IsLoading = true;
                if (loadingStatus != null)
                {
                    LoadingStatusText = loadingStatus;
                }
            });
            return token;
        }

        public bool IsPreviewRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_previewCoordinator, requestId, cancellationToken);
        }

        public bool IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_previewCoordinator, requestId, cancellationToken)
                && Interlocked.Read(ref _previewVersion) == previewVersion;
        }

        public async Task<(bool Applied, long RequestId, T? Result)> RunLatestPreviewAsync<T>(
            Func<long, CancellationToken, Task<T>> backgroundWork,
            Action<long, T>? onCompleted = null)
        {
            ArgumentNullException.ThrowIfNull(backgroundWork);
            if (IsDisposed)
            {
                return (false, 0, default);
            }

            try
            {
                return await _previewCoordinator.RunLatestAsync(
                    backgroundWork,
                    (requestId, result) =>
                    {
                        DispatchIfAlive(() =>
                        {
                            if (IsCoordinatorCurrent(_previewCoordinator, requestId))
                            {
                                IsLoading = false;
                                onCompleted?.Invoke(requestId, result);
                            }
                        });
                    }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return (false, 0, default);
            }
        }

        public CancellationToken BeginDumpRequest(out long requestId, string? loadingText = "Loading dump...")
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_dumpCoordinator, out requestId);
            DispatchIfAlive(() =>
            {
                IsDumpLoading = true;
                if (loadingText != null)
                {
                    DumpTextContent = loadingText;
                }
            });
            return token;
        }

        public bool IsDumpRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_dumpCoordinator, requestId, cancellationToken);
        }

        public bool CompleteDumpRequest(long requestId, string? dumpText, string fallbackText = "No Dump Available", bool truncate = true)
        {
            if (!IsCoordinatorCurrent(_dumpCoordinator, requestId))
            {
                return false;
            }

            var finalText = truncate
                ? TruncatePreviewText(dumpText, fallbackText)
                : (dumpText ?? fallbackText);

            DispatchIfAlive(() =>
            {
                if (IsCoordinatorCurrent(_dumpCoordinator, requestId))
                {
                    DumpTextContent = finalText;
                    IsDumpLoading = false;
                }
            });
            return true;
        }

        public bool FailDumpRequest(long requestId, string errorMessage)
        {
            if (!IsCoordinatorCurrent(_dumpCoordinator, requestId))
            {
                return false;
            }

            var finalText = TruncatePreviewText(errorMessage, "Dump error");
            DispatchIfAlive(() =>
            {
                if (IsCoordinatorCurrent(_dumpCoordinator, requestId))
                {
                    DumpTextContent = finalText;
                    IsDumpLoading = false;
                }
            });
            return true;
        }

        public async Task<(bool Applied, long RequestId, T? Result)> RunLatestDumpAsync<T>(
            Func<long, CancellationToken, Task<T>> backgroundWork,
            Action<long, T>? onCompleted = null)
        {
            ArgumentNullException.ThrowIfNull(backgroundWork);
            if (IsDisposed)
            {
                return (false, 0, default);
            }

            try
            {
                return await _dumpCoordinator.RunLatestAsync(
                    backgroundWork,
                    (requestId, result) =>
                    {
                        DispatchIfAlive(() =>
                        {
                            if (IsCoordinatorCurrent(_dumpCoordinator, requestId))
                            {
                                IsDumpLoading = false;
                                onCompleted?.Invoke(requestId, result);
                            }
                        });
                    }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return (false, 0, default);
            }
        }

        public void CancelPendingPreview()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_previewCoordinator);
            try
            {
                _animationCoordinator.CancelCurrent();
            }
            catch (ObjectDisposedException)
            {
            }

            Interlocked.Increment(ref _previewVersion);
            DispatchIfAlive(() =>
            {
                IsLoading = false;
            });
        }

        public void CancelPendingDump()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_dumpCoordinator);
            DispatchIfAlive(() =>
            {
                IsDumpLoading = false;
            });
        }

        public CancellationToken BeginReferencesRequest(out long requestId, AssetItem? targetAsset = null)
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_referencesCoordinator, out requestId);
            var generation = requestId;
            var title = targetAsset != null
                ? $"{targetAsset.DisplayType}: {targetAsset.Name}"
                : DefaultReferencesTargetTitle;
            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencesCoordinator, generation)) return;
                CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
                CloseReferenceBrowser();
                _allReferencedBy = Array.Empty<AssetReferenceItem>();
                _allReferences = Array.Empty<AssetReferenceItem>();
                FilteredReferencedByItems.Clear();
                FilteredReferencesItems.Clear();
                ClearSelectedReferenceItemsCore();
                HasReferencedByItems = false;
                HasReferencesItems = false;
                IsReferencesLoading = true;
                ReferencesTargetTitle = title;
                ReferencesHeaderSummary = "Scanning references...";
                HasNoReferences = false;
            });
            return token;
        }

        public bool IsReferencesRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_referencesCoordinator, requestId, cancellationToken);
        }

        public bool CompleteReferencesRequest(long requestId, AssetReferencesSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
                {
                    return;
                }

                CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
                _allReferencedBy = snapshot.ReferencedBy ?? Array.Empty<AssetReferenceItem>();
                _allReferences = snapshot.References ?? Array.Empty<AssetReferenceItem>();
                ClearSelectedReferenceItemsCore();
                IsReferencesLoading = false;
                ReferencesTargetTitle = !string.IsNullOrWhiteSpace(snapshot.TargetName)
                    ? $"{AssetItem.GetCachedTypeString(snapshot.TargetType)}: {snapshot.TargetName}"
                    : DefaultReferencesTargetTitle;
                ApplyReferencesFilterCore();
            });
            return true;
        }

        public bool SetVisualReferencesSnapshot(long requestId, AssetVisualReferencesSnapshot visualSnapshot)
        {
            ArgumentNullException.ThrowIfNull(visualSnapshot);
            if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
                {
                    return;
                }

                CancelInspectorFilterDebounce();
                DisposeVisualTextureCardsCore();
                var cards = new List<VisualLinkedTextureCardViewModel>(visualSnapshot.LinkedTextures.Count);
                for (int i = 0; i < visualSnapshot.LinkedTextures.Count; i++)
                {
                    cards.Add(new VisualLinkedTextureCardViewModel(visualSnapshot.LinkedTextures[i]));
                }

                VisualLinkedTextures.ReplaceAll(cards);
                VisualOutfitTargets.ReplaceAll(visualSnapshot.LinkedOutfitTargets);
                _visualTexturesSectionTitle = string.IsNullOrWhiteSpace(visualSnapshot.LinkedTexturesSectionTitle)
                    ? "Linked Textures"
                    : visualSnapshot.LinkedTexturesSectionTitle;
                _visualOutfitsSectionTitle = string.IsNullOrWhiteSpace(visualSnapshot.LinkedOutfitsSectionTitle)
                    ? "Used On Models / Outfits"
                    : visualSnapshot.LinkedOutfitsSectionTitle;
                _exportableLinkedUniqueIds = visualSnapshot.ExportableLinkedUniqueIds ?? Array.Empty<string>();
                NotifyVisualReferencesChangedCore();
            });
            return true;
        }

        public void UpdateVisualTextureThumbnail(long requestId, int cardIndex, byte[]? pngBytes, string? resolutionText)
        {
            if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
            {
                return;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
                {
                    return;
                }

                if ((uint)cardIndex < (uint)VisualLinkedTextures.Count)
                {
                    VisualLinkedTextures[cardIndex].SetThumbnail(pngBytes, resolutionText);
                }
            });
        }

        public void UpdateVisualTextureThumbnailsBatch(
            long requestId,
            IReadOnlyList<(int CardIndex, byte[]? PngBytes, string? ResolutionText, object? DecodedBitmap)> updates,
            Action<object?>? bitmapDisposer = null)
        {
            if (updates == null || updates.Count == 0)
            {
                return;
            }

            if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
            {
                DisposeBatchBitmaps(updates, bitmapDisposer);
                return;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
                {
                    DisposeBatchBitmaps(updates, bitmapDisposer);
                    return;
                }

                for (int i = 0; i < updates.Count; i++)
                {
                    var update = updates[i];
                    if ((uint)update.CardIndex < (uint)VisualLinkedTextures.Count)
                    {
                        var card = VisualLinkedTextures[update.CardIndex];
                        if (bitmapDisposer != null)
                        {
                            card.SetBitmapDisposer(bitmapDisposer);
                        }
                        card.SetThumbnail(update.PngBytes, update.ResolutionText, update.DecodedBitmap);
                    }
                    else
                    {
                        DisposeSingleBitmap(update.DecodedBitmap, bitmapDisposer);
                    }
                }
            });
        }

        private static void DisposeBatchBitmaps(
            IReadOnlyList<(int CardIndex, byte[]? PngBytes, string? ResolutionText, object? DecodedBitmap)> updates,
            Action<object?>? bitmapDisposer)
        {
            for (int i = 0; i < updates.Count; i++)
            {
                DisposeSingleBitmap(updates[i].DecodedBitmap, bitmapDisposer);
            }
        }

        private static void DisposeSingleBitmap(object? bitmap, Action<object?>? bitmapDisposer)
        {
            if (bitmap == null)
            {
                return;
            }

            if (bitmapDisposer != null)
            {
                bitmapDisposer(bitmap);
            }
            else if (bitmap is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        private void DisposeVisualTextureCardsCore()
        {
            for (int i = 0; i < VisualLinkedTextures.Count; i++)
            {
                VisualLinkedTextures[i].Dispose();
            }

            if (VisualLinkedTextures.Count > 0)
            {
                VisualLinkedTextures.Clear();
            }
        }

        private void NotifyVisualReferencesChangedCore()
        {
            OnPropertyChanged(nameof(HasVisualLinkedTextures));
            OnPropertyChanged(nameof(HasVisualOutfitTargets));
            OnPropertyChanged(nameof(HasVisualReferences));
            OnPropertyChanged(nameof(VisualReferencesHeaderText));
            OnPropertyChanged(nameof(VisualTexturesSectionHeader));
            OnPropertyChanged(nameof(VisualOutfitsSectionHeader));
            OnPropertyChanged(nameof(ExportableLinkedUniqueIds));
            OnPropertyChanged(nameof(ExportableLinkedCount));
            OnPropertyChanged(nameof(HasExportableLinkedAssets));
            OnPropertyChanged(nameof(ExportLinkedButtonText));
        }

        public bool FailReferencesRequest(long requestId, string errorMessage)
        {
            if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_referencesCoordinator, requestId))
                {
                    return;
                }

                CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
                CloseReferenceBrowser();
                _allReferencedBy = Array.Empty<AssetReferenceItem>();
                _allReferences = Array.Empty<AssetReferenceItem>();
                ClearSelectedReferenceItemsCore();
                if (FilteredReferencedByItems.Count > 0) FilteredReferencedByItems.Clear();
                if (FilteredReferencesItems.Count > 0) FilteredReferencesItems.Clear();
                HasReferencedByItems = false;
                HasReferencesItems = false;
                HasNoReferences = false;
                IsReferencesLoading = false;
                ReferencedBySectionHeader = DefaultReferencedByHeader;
                ReferencesSectionHeader = DefaultReferencesHeader;
                ReferencesHeaderSummary = $"Error loading references: {errorMessage}";
            });
            return true;
        }

        public void CancelPendingReferences()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
            CancelCoordinatorSafely(_referencePageCoordinator);
            CancelCoordinatorSafely(_referencesCoordinator);
            _pendingIncomingOffset = null;
            _pendingOutgoingOffset = null;
            DispatchIfAlive(() =>
            {
                IsReferencesLoading = false;
            });
        }

        public void ClearReferences()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_referencesCoordinator);
            DispatchIfAlive(() =>
            {
                ClearReferencesCore();
            });
        }

        public void ReleaseReferencesForMemoryPressure() => ClearReferences();

        private void ClearReferencesCore()
        {
            CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
            CloseReferenceBrowser();
            _allReferencedBy = Array.Empty<AssetReferenceItem>();
            _allReferences = Array.Empty<AssetReferenceItem>();
            ClearSelectedReferenceItemsCore();
            if (FilteredReferencedByItems.Count > 0)
            {
                FilteredReferencedByItems.Clear();
            }

            if (FilteredReferencesItems.Count > 0)
            {
                FilteredReferencesItems.Clear();
            }

            bool hadVisualState = VisualLinkedTextures.Count > 0
                || VisualOutfitTargets.Count > 0
                || _exportableLinkedUniqueIds.Count > 0
                || !string.Equals(_visualTexturesSectionTitle, "Linked Textures", StringComparison.Ordinal)
                || !string.Equals(_visualOutfitsSectionTitle, "Used On Models / Outfits", StringComparison.Ordinal);

            CancelInspectorFilterDebounce();
            DisposeVisualTextureCardsCore();
            if (VisualOutfitTargets.Count > 0)
            {
                VisualOutfitTargets.Clear();
            }

            _exportableLinkedUniqueIds = Array.Empty<string>();
            _visualTexturesSectionTitle = "Linked Textures";
            _visualOutfitsSectionTitle = "Used On Models / Outfits";
            if (hadVisualState)
            {
                NotifyVisualReferencesChangedCore();
            }

            IsReferencesLoading = false;
            SetProperty(ref _referencesFilterText, string.Empty, nameof(ReferencesFilterText));
            if (SetProperty(ref _activeReferencesTypeFilter, ReferencesTypeFilter.All, nameof(ActiveReferencesTypeFilter)))
            {
                NotifyReferencesFilterChipStates();
            }

            UpdateReferencesFilterChipCountsCore();
            ReferencesTargetTitle = DefaultReferencesTargetTitle;
            ReferencesHeaderSummary = DefaultReferencesSummary;
            ReferencedBySectionHeader = DefaultReferencedByHeader;
            ReferencesSectionHeader = DefaultReferencesHeader;
            HasReferencedByItems = false;
            HasReferencesItems = false;
            HasNoReferences = false;
        }

        private void ApplyReferencesFilterCore()
        {
            var projection = PreviewSessionFormattingService.BuildReferencesProjection(
                _allReferencedBy,
                _allReferences,
                _referencesFilterText,
                _activeReferencesTypeFilter,
                _isReferencesLoading);

            ApplyReferencesProjectionCore(projection);
        }

        private void ApplyReferencesProjectionCore(ReferencesFilterProjection projection)
        {
            ApplyReferenceChipLabelsCore(projection.ChipLabels);
            FilteredReferencedByItems.ReplaceAll(projection.FilteredUsedBy);
            FilteredReferencesItems.ReplaceAll(projection.FilteredUses);
            HasReferencedByItems = projection.HasReferencedBy;
            HasReferencesItems = projection.HasReferences;
            HasNoReferences = projection.HasNoReferences;
            ReferencedBySectionHeader = projection.ReferencedByHeader;
            ReferencesSectionHeader = projection.ReferencesHeader;
            ReferencesHeaderSummary = projection.HeaderSummary;
        }

        private void UpdateReferencesFilterChipCountsCore()
        {
            ApplyReferenceChipLabelsCore(
                PreviewSessionFormattingService.ComputeReferencesFilterChips(_allReferencedBy, _allReferences));
        }

        private void ApplyReferenceChipLabelsCore(ReferencesFilterChipLabels chips)
        {
            RefFilterAllLabel = chips.AllLabel;
            RefFilterTexturesLabel = chips.TexturesLabel;
            RefFilterMaterialsLabel = chips.MaterialsLabel;
            RefFilterMeshesLabel = chips.MeshesLabel;
            RefFilterAnimationsLabel = chips.AnimationsLabel;
            RefFilterObjectsLabel = chips.ObjectsLabel;
        }

        public void CancelPending()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_previewCoordinator);
            CancelCoordinatorSafely(_dumpCoordinator);
            CancelCoordinatorSafely(_fallbackReferenceFilterCoordinator);
            CancelCoordinatorSafely(_referencePageCoordinator);
            CancelCoordinatorSafely(_referencesCoordinator);
            _pendingIncomingOffset = null;
            _pendingOutgoingOffset = null;
            CancelCoordinatorSafely(_inspectorCoordinator);
            CancelCoordinatorSafely(_scriptCoordinator);
            CancelCoordinatorSafely(_assemblyExplorerCoordinator);
            CancelCoordinatorSafely(_scriptUsageCoordinator);
            try
            {
                _animationCoordinator.CancelCurrent();
            }
            catch (ObjectDisposedException)
            {
            }

            Interlocked.Increment(ref _previewVersion);
            DispatchIfAlive(() =>
            {
                IsLoading = false;
                IsDumpLoading = false;
                IsReferencesLoading = false;
                IsGameObjectInspectorLoading = false;
                IsScriptLoading = false;
                IsAssemblyExplorerLoading = false;
                IsScriptUsageLoading = false;
            });
        }

        // Integrated Script Decompiler operations

        public CancellationToken BeginScriptRequest(out long requestId, string? title = null)
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_scriptCoordinator, out requestId);
            var effectiveTitle = !string.IsNullOrWhiteSpace(title) ? title! : "Loading script...";
            DispatchIfAlive(() =>
            {
                IsScriptLoading = true;
                ScriptTitle = effectiveTitle;
                ScriptSummaryText = "Decompiling / resolving C# source...";
                ScriptDiagnosticText = string.Empty;
            });
            return token;
        }

        public bool IsScriptRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_scriptCoordinator, requestId, cancellationToken);
        }

        public bool CompleteScriptRequest(long requestId, ScriptDecompilationResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (!IsCoordinatorCurrent(_scriptCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_scriptCoordinator, requestId))
                {
                    return;
                }

                ApplyScriptResultCore(result);
            });
            return true;
        }

        public bool FailScriptRequest(long requestId, string errorMessage)
        {
            if (!IsCoordinatorCurrent(_scriptCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_scriptCoordinator, requestId))
                {
                    return;
                }

                IsScriptLoading = false;
                HasScriptSource = false;
                ScriptBackendBadge = "Error";
                ScriptSummaryText = "Failed to load script source.";
                ScriptDiagnosticText = errorMessage ?? "Unknown script decompilation error.";
                ScriptFullSourceCode = string.Empty;
                ScriptSourceCode = string.Empty;
                ScriptSearchMatchSummary = string.Empty;
                _scriptMethodSymbols = Array.Empty<ScriptMethodSymbol>();
            });
            return true;
        }

        public void ShowScriptResult(ScriptDecompilationResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_scriptCoordinator);
            DispatchIfAlive(() =>
            {
                ApplyScriptResultCore(result);
            });
        }

        public void ShowScriptAuditReport(Il2CppMetadataAuditReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_scriptCoordinator);
            var presentation = PreviewSessionFormattingService.FormatIl2CppAuditPresentation(report);

            DispatchIfAlive(() =>
            {
                LastIl2CppAuditReport = report;
                Il2CppAuditSummaryBanner = report.ShortStatusBadge;
                IsScriptLoading = false;
                HasScriptSource = true;
                ScriptTitle = "IL2CPP Metadata Audit";
                ScriptSummaryText = presentation.SummaryLine;
                ScriptBackendBadge = report.ShortStatusBadge;
                ScriptDiagnosticText = presentation.DiagnosticText;
                ScriptAssemblyName = string.Empty;
                ScriptNamespace = string.Empty;
                ScriptClassName = "Il2CppMetadataAudit";
                _scriptMethodSymbols = Array.Empty<ScriptMethodSymbol>();
                ScriptFullSourceCode = presentation.FormattedSource;
                ApplyScriptSearchCore();
                ClearScriptUsagesCore();
                ActiveRightTab = RightPanelTab.Script;
            });
        }

        public void CancelPendingScript()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_scriptCoordinator);
            DispatchIfAlive(() =>
            {
                IsScriptLoading = false;
            });
        }

        public void ClearScript()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_scriptCoordinator);
            DispatchIfAlive(() =>
            {
                ClearScriptCore();
            });
        }

        private void ApplyScriptResultCore(ScriptDecompilationResult result)
        {
            IsScriptLoading = false;
            HasScriptSource = result.Success;
            ScriptTitle = !string.IsNullOrWhiteSpace(result.Title) ? result.Title : DefaultScriptTitle;
            ScriptSummaryText = !string.IsNullOrWhiteSpace(result.SummaryText) ? result.SummaryText : DefaultScriptSummary;
            ScriptBackendBadge = result.BackendBadge ?? string.Empty;
            ScriptDiagnosticText = result.DiagnosticMessage ?? string.Empty;
            ScriptAssemblyName = result.AssemblyName ?? string.Empty;
            ScriptNamespace = result.Namespace ?? string.Empty;
            ScriptClassName = result.ClassName ?? string.Empty;
            _scriptMethodSymbols = result.MethodSymbols ?? Array.Empty<ScriptMethodSymbol>();
            ScriptFullSourceCode = result.SourceCode ?? string.Empty;
            ApplyScriptSearchCore();
        }

        private void ClearScriptCore()
        {
            IsScriptLoading = false;
            HasScriptSource = false;
            ScriptTitle = DefaultScriptTitle;
            ScriptSummaryText = DefaultScriptSummary;
            ScriptBackendBadge = string.Empty;
            ScriptDiagnosticText = string.Empty;
            ScriptAssemblyName = string.Empty;
            ScriptNamespace = string.Empty;
            ScriptClassName = string.Empty;
            _scriptMethodSymbols = Array.Empty<ScriptMethodSymbol>();
            SetProperty(ref _scriptSearchText, string.Empty, nameof(ScriptSearchText));
            SetProperty(ref _isScriptSearchFilterOnly, false, nameof(IsScriptSearchFilterOnly));
            SetProperty(ref _isScriptWordWrapEnabled, true, nameof(IsScriptWordWrapEnabled));
            ScriptSearchMatchSummary = string.Empty;
            ScriptFullSourceCode = string.Empty;
            ScriptSourceCode = string.Empty;
            LastIl2CppAuditReport = null;
            Il2CppAuditSummaryBanner = string.Empty;
            ClearScriptUsagesCore();
        }

        // Lazy Assembly Explorer operations

        public bool ToggleAssemblyExplorer()
        {
            _userToggledAssemblyExplorer = true;
            IsAssemblyExplorerVisible = !_isAssemblyExplorerVisible;
            return _isAssemblyExplorerVisible;
        }

        public CancellationToken BeginAssemblyExplorerLoad(out long requestId)
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_assemblyExplorerCoordinator, out requestId);
            DispatchIfAlive(() =>
            {
                IsAssemblyExplorerLoading = true;
                AssemblyExplorerStatusText = "Scanning managed assemblies...";
            });
            return token;
        }

        public bool IsAssemblyExplorerRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_assemblyExplorerCoordinator, requestId, cancellationToken);
        }

        public bool CompleteAssemblyExplorerLoad(long requestId, AssemblyCatalogSnapshot catalog)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (!IsCoordinatorCurrent(_assemblyExplorerCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_assemblyExplorerCoordinator, requestId))
                {
                    return;
                }

                ApplyAssemblyCatalogCore(catalog);
            });
            return true;
        }

        public bool FailAssemblyExplorerLoad(long requestId, string errorMessage)
        {
            if (!IsCoordinatorCurrent(_assemblyExplorerCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_assemblyExplorerCoordinator, requestId))
                {
                    return;
                }

                IsAssemblyExplorerLoading = false;
                AssemblyExplorerStatusText = $"Assembly scan error: {errorMessage}";
            });
            return true;
        }

        public void SetAssemblyCatalog(AssemblyCatalogSnapshot catalog)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_assemblyExplorerCoordinator);
            DispatchIfAlive(() =>
            {
                ApplyAssemblyCatalogCore(catalog);
            });
        }

        public void ClearAssemblyExplorer()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_assemblyExplorerCoordinator);
            DispatchIfAlive(() =>
            {
                ClearAssemblyExplorerCore();
            });
        }

        private void ApplyAssemblyCatalogCore(AssemblyCatalogSnapshot catalog)
        {
            IsAssemblyExplorerLoading = false;
            _assemblyCatalog = catalog;
            HasAssemblyExplorerCatalog = catalog.HasAnyTypes;
            AssemblyExplorerStatusText = catalog.SourceDescription;

            // If Game-only filter would show 0 assemblies (e.g. only engine/custom filtered DLLs),
            // automatically uncheck ShowGameAssembliesOnly so the user sees the discovered assemblies.
            if (_showGameAssembliesOnly
                && catalog.HasAnyAssemblies
                && !PreviewSessionFormattingService.HasAnyGameAssembly(catalog))
            {
                SetProperty(ref _showGameAssembliesOnly, false, nameof(ShowGameAssembliesOnly));
            }

            RebuildAssemblyFilterOptionsAndFilterCore();

            if (!_userToggledAssemblyExplorer && catalog.HasAnyTypes)
            {
                IsAssemblyExplorerVisible = true;
            }
        }

        private void ClearAssemblyExplorerCore()
        {
            IsAssemblyExplorerLoading = false;
            _assemblyCatalog = AssemblyCatalogSnapshot.Empty;
            HasAssemblyExplorerCatalog = false;
            _userToggledAssemblyExplorer = false;
            IsAssemblyExplorerVisible = false;
            AssemblyExplorerStatusText = DefaultAssemblyExplorerStatus;
            SetProperty(ref _assemblyExplorerSearchText, string.Empty, nameof(AssemblyExplorerSearchText));
            SetProperty(ref _showGameAssembliesOnly, true, nameof(ShowGameAssembliesOnly));
            SetProperty(ref _selectedAssemblyFilterOption, null, nameof(SelectedAssemblyFilterOption));
            SetProperty(ref _selectedAssemblyType, null, nameof(SelectedAssemblyType));
            AssemblyExplorerFilterSummary = string.Empty;
            if (AssemblyFilterOptions.Count > 0) AssemblyFilterOptions.Clear();
            if (FilteredAssemblyTypes.Count > 0) FilteredAssemblyTypes.Clear();
        }

        private void RebuildAssemblyFilterOptionsAndFilterCore()
        {
            var result = PreviewSessionFormattingService.BuildAssemblyFilterOptions(
                _assemblyCatalog,
                _showGameAssembliesOnly,
                _selectedAssemblyFilterOption?.AssemblyShortName);

            AssemblyFilterOptions.ReplaceAll(result.Options);
            SetProperty(ref _selectedAssemblyFilterOption, result.SelectedOption, nameof(SelectedAssemblyFilterOption));
            ApplyAssemblyExplorerFilterCore();
        }

        private void ApplyAssemblyExplorerFilterCore()
        {
            var projection = PreviewSessionFormattingService.FilterAssemblyCatalog(
                _assemblyCatalog,
                _assemblyExplorerSearchText,
                _showGameAssembliesOnly,
                _selectedAssemblyFilterOption?.AssemblyShortName,
                maxResults: 5000);

            if (projection.Items.Count == 0)
            {
                if (FilteredAssemblyTypes.Count > 0)
                {
                    FilteredAssemblyTypes.Clear();
                }
            }
            else
            {
                FilteredAssemblyTypes.ReplaceAll(projection.Items);
            }

            AssemblyExplorerFilterSummary = projection.FilterSummary;
        }

        // Script Used By operations

        public CancellationToken BeginScriptUsageRequest(out long requestId)
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_scriptUsageCoordinator, out requestId);
            DispatchIfAlive(() =>
            {
                IsScriptUsageLoading = true;
                ScriptUsageHeaderText = "Used By (scanning...)";
            });
            return token;
        }

        public bool IsScriptUsageRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_scriptUsageCoordinator, requestId, cancellationToken);
        }

        public bool CompleteScriptUsageRequest(long requestId, ScriptUsageLookupResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (!IsCoordinatorCurrent(_scriptUsageCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_scriptUsageCoordinator, requestId))
                {
                    return;
                }

                ApplyScriptUsagesCore(result);
            });
            return true;
        }

        public void ShowScriptUsages(ScriptUsageLookupResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_scriptUsageCoordinator);
            DispatchIfAlive(() =>
            {
                ApplyScriptUsagesCore(result);
            });
        }

        public void ClearScriptUsages()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_scriptUsageCoordinator);
            DispatchIfAlive(() =>
            {
                ClearScriptUsagesCore();
            });
        }

        private void ApplyScriptUsagesCore(ScriptUsageLookupResult result)
        {
            IsScriptUsageLoading = false;
            SelectedScriptUsageItem = null;
            ScriptUsageItems.ReplaceAll(result.Items);
            HasScriptUsages = result.Items.Count > 0;
            ScriptUsageHeaderText = result.HeaderText;
        }

        private void ClearScriptUsagesCore()
        {
            IsScriptUsageLoading = false;
            SelectedScriptUsageItem = null;
            if (ScriptUsageItems.Count > 0)
            {
                ScriptUsageItems.Clear();
            }
            HasScriptUsages = false;
            ScriptUsageHeaderText = DefaultScriptUsageHeader;
        }

        private void ApplyScriptSearchCore()
        {
            var projection = PreviewSessionFormattingService.ResolveScriptSearchDisplay(
                _scriptFullSourceCode,
                _scriptSearchText,
                _isScriptSearchFilterOnly,
                MaxPreviewTextChars);
            ScriptSearchMatchSummary = projection.MatchSummary;
            ScriptSourceCode = projection.DisplayCode;
        }

        // MonoBehaviour Tree / JSON Viewer operations

        public void ShowMonoBehaviourTree(
            AssetItem? asset,
            MonoBehaviourTreeBuildResult treeResult,
            string? fullJsonText,
            string? displayJsonText = null)
        {
            ArgumentNullException.ThrowIfNull(treeResult);
            if (IsDisposed)
            {
                return;
            }

            var fullJson = fullJsonText ?? string.Empty;
            var displayJson = displayJsonText ?? TruncatePreviewText(fullJson);

            DispatchIfAlive(() =>
            {
                ClearMonoBehaviourVirtualizationCore();
                ClearGameObjectInspectorCore();
                ClearComputeShaderPreviewCore();
                ActiveKind = PreviewSurfaceKind.MonoBehaviour;
                if (asset != null)
                {
                    ActiveAsset = asset;
                }

                var title = !string.IsNullOrWhiteSpace(treeResult.ScriptTitle)
                    ? treeResult.ScriptTitle
                    : (asset?.Name ?? "MonoBehaviour");
                PreviewTitle = title;
                MonoBehaviourScriptTitle = title;
                MonoBehaviourSummaryText = treeResult.SummaryText ?? string.Empty;
                MonoBehaviourPPtrCount = treeResult.PPtrCount;
                Volatile.Write(ref _monoBehaviourJsonMaterialized, true);
                MonoBehaviourFullJsonText = fullJson;
                MonoBehaviourJsonText = displayJson;
                HasDialoguePreview = false;
                IsDialogueCardsVisible = false;
                TextContent = displayJson;

                _allMonoBehaviourTreeRoots = treeResult.Roots ?? Array.Empty<AssetPropertyNode>();
                SetProperty(ref _monoBehaviourFilterText, string.Empty, nameof(MonoBehaviourFilterText));
                IsMonoBehaviourJsonMode = false;
                HasMonoBehaviourTree = true;
                MonoBehaviourTreeRoots.ReplaceAll(_allMonoBehaviourTreeRoots);
                SyncFlatMonoBehaviourNodesFromRoots(_allMonoBehaviourTreeRoots, preserveSelection: false);
                IsLoading = false;
            });
        }

        public void SetMonoBehaviourViewMode(bool jsonMode)
        {
            DispatchIfAlive(() =>
            {
                IsMonoBehaviourJsonMode = jsonMode;
            });
        }

        public bool ToggleMonoBehaviourViewMode()
        {
            var next = !_isMonoBehaviourJsonMode;
            SetMonoBehaviourViewMode(next);
            return next;
        }

        public void ExpandAllMonoBehaviourNodes()
        {
            DispatchIfAlive(() =>
            {
                MonoBehaviourTreeBuilder.SetExpandedRecursive(MonoBehaviourTreeRoots, isExpanded: true);
                ExpandAllFlatMonoBehaviourNodes();
            });
        }

        public void CollapseAllMonoBehaviourNodes()
        {
            DispatchIfAlive(() =>
            {
                MonoBehaviourTreeBuilder.SetExpandedRecursive(MonoBehaviourTreeRoots, isExpanded: false);
                CollapseAllFlatMonoBehaviourNodes();
            });
        }

        public void ClearMonoBehaviourTree()
        {
            DispatchIfAlive(() =>
            {
                ClearMonoBehaviourTreeCore();
            });
        }

        private void ClearMonoBehaviourTreeCore()
        {
            ClearMonoBehaviourVirtualizationCore();
            _allMonoBehaviourTreeRoots = Array.Empty<AssetPropertyNode>();
            if (MonoBehaviourTreeRoots.Count > 0)
            {
                MonoBehaviourTreeRoots.Clear();
            }

            SetProperty(ref _monoBehaviourFilterText, string.Empty, nameof(MonoBehaviourFilterText));
            HasMonoBehaviourTree = false;
            IsMonoBehaviourJsonMode = false;
            MonoBehaviourScriptTitle = string.Empty;
            MonoBehaviourSummaryText = string.Empty;
            MonoBehaviourPPtrCount = 0;
            MonoBehaviourJsonText = string.Empty;
            MonoBehaviourFullJsonText = string.Empty;
        }

        private void ApplyMonoBehaviourFilterCore()
        {
            if (_allMonoBehaviourTreeRoots.Count == 0)
            {
                if (MonoBehaviourTreeRoots.Count > 0)
                {
                    MonoBehaviourTreeRoots.Clear();
                }
                return;
            }

            var filtered = MonoBehaviourTreeBuilder.FilterTree(_allMonoBehaviourTreeRoots, _monoBehaviourFilterText);
            MonoBehaviourTreeRoots.ReplaceAll(filtered);
        }

        // Scene Hierarchy GameObject Component Inspector operations

        public CancellationToken BeginGameObjectInspectorRequest(out long requestId)
        {
            if (IsDisposed)
            {
                requestId = 0;
                return CancelledToken;
            }

            var token = TryBeginRequest(_inspectorCoordinator, out requestId);
            DispatchIfAlive(() =>
            {
                IsGameObjectInspectorLoading = true;
            });
            return token;
        }

        public bool IsGameObjectInspectorRequestCurrent(long requestId, CancellationToken cancellationToken = default)
        {
            return IsCoordinatorCurrent(_inspectorCoordinator, requestId, cancellationToken);
        }

        public bool CompleteGameObjectInspectorRequest(long requestId, GameObjectInspectorSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (!IsCoordinatorCurrent(_inspectorCoordinator, requestId))
            {
                return false;
            }

            DispatchIfAlive(() =>
            {
                if (!IsCoordinatorCurrent(_inspectorCoordinator, requestId))
                {
                    return;
                }

                ApplyGameObjectInspectorCore(snapshot);
            });
            return true;
        }

        public void ShowGameObjectInspector(GameObjectInspectorSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_inspectorCoordinator);
            DispatchIfAlive(() =>
            {
                ApplyGameObjectInspectorCore(snapshot);
            });
        }

        public void ClearGameObjectInspector()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelCoordinatorSafely(_inspectorCoordinator);
            DispatchIfAlive(() =>
            {
                ClearGameObjectInspectorCore();
            });
        }

        private void ApplyGameObjectInspectorCore(GameObjectInspectorSnapshot snapshot)
        {
            ClearComputeShaderPreviewCore();
            IsGameObjectInspectorLoading = false;
            InspectedGameObject = snapshot;
            _allInspectorComponents = snapshot.Components ?? Array.Empty<GameObjectComponentInfo>();
            SetProperty(ref _inspectorFilterText, string.Empty, nameof(InspectorFilterText));
            ApplyInspectorFilterCore();
            IsGameObjectInspectorVisible = true;
        }

        private void ClearGameObjectInspectorCore()
        {
            IsGameObjectInspectorLoading = false;
            IsGameObjectInspectorVisible = false;
            InspectedGameObject = null;
            _allInspectorComponents = Array.Empty<GameObjectComponentInfo>();
            if (InspectorComponents.Count > 0)
            {
                InspectorComponents.Clear();
            }

            SetProperty(ref _inspectorFilterText, string.Empty, nameof(InspectorFilterText));
            InspectorComponentsHeader = DefaultInspectorComponentsHeader;
        }

        public void ScheduleInspectorFilter(string? filterText, int delayMs = 100)
        {
            var normalized = filterText ?? string.Empty;
            if (!SetProperty(ref _inspectorFilterText, normalized, nameof(InspectorFilterText)))
            {
                return;
            }

            if (delayMs <= 0)
            {
                RefreshInspectorComponents();
                return;
            }

            var cts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _inspectorFilterDebounceCts, cts);
            if (previous != null)
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
                try { previous.Dispose(); } catch (ObjectDisposedException) { }
            }

            var token = cts.Token;
            AsyncTaskObserver.Observe(RunDebouncedInspectorFilterAsync(cts, token, delayMs), "debounce-inspector-filter");
        }

        public void RefreshInspectorComponents()
        {
            CancelInspectorFilterDebounce();
            ApplyInspectorFilterCore();
        }

        private void CancelInspectorFilterDebounce()
        {
            var previous = Interlocked.Exchange(ref _inspectorFilterDebounceCts, null);
            if (previous != null)
            {
                try { previous.Cancel(); } catch (ObjectDisposedException) { }
                try { previous.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        private async Task RunDebouncedInspectorFilterAsync(CancellationTokenSource cts, CancellationToken token, int delayMs)
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || IsDisposed)
                {
                    return;
                }

                DispatchIfAlive(() =>
                {
                    if (!token.IsCancellationRequested && !IsDisposed)
                    {
                        ApplyInspectorFilterCore();
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref _inspectorFilterDebounceCts, null, cts);
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        private void ApplyInspectorFilterCore()
        {
            var projection = PreviewSessionFormattingService.BuildInspectorComponentsProjection(
                _allInspectorComponents,
                _inspectorFilterText);
            InspectorComponents.ReplaceAll(projection.FilteredComponents);
            InspectorComponentsHeader = projection.HeaderText;
        }

        // Back / Forward Navigation History operations

        public bool RecordNavigation(AssetNavigationEntry? entry)
        {
            bool pushed;
            lock (_stateLock)
            {
                pushed = _navigationHistory.Push(entry);
            }

            if (pushed)
            {
                SyncNavigationHistoryState();
            }

            return pushed;
        }

        public bool TryNavigateBack(out AssetNavigationEntry? entry)
        {
            bool moved;
            lock (_stateLock)
            {
                moved = _navigationHistory.TryGoBack(out entry);
            }

            if (moved)
            {
                SyncNavigationHistoryState();
            }

            return moved;
        }

        public bool TryNavigateForward(out AssetNavigationEntry? entry)
        {
            bool moved;
            lock (_stateLock)
            {
                moved = _navigationHistory.TryGoForward(out entry);
            }

            if (moved)
            {
                SyncNavigationHistoryState();
            }

            return moved;
        }

        public void ClearNavigationHistory()
        {
            DispatchIfAlive(() =>
            {
                ClearNavigationHistoryCore();
            });
        }

        private void ClearNavigationHistoryCore()
        {
            lock (_stateLock)
            {
                if (_navigationHistory.Count > 0)
                {
                    _navigationHistory.Clear();
                }
            }

            SyncNavigationHistoryStateCore();
        }

        private void SyncNavigationHistoryState()
        {
            DispatchIfAlive(() =>
            {
                SyncNavigationHistoryStateCore();
            });
        }

        private void SyncNavigationHistoryStateCore()
        {
            bool canGoBack;
            bool canGoForward;
            AssetNavigationEntry? prevEntry;
            AssetNavigationEntry? nextEntry;
            lock (_stateLock)
            {
                canGoBack = _navigationHistory.CanGoBack;
                canGoForward = _navigationHistory.CanGoForward;
                prevEntry = _navigationHistory.PreviousEntry;
                nextEntry = _navigationHistory.NextEntry;
            }

            CanNavigateBack = canGoBack;
            CanNavigateForward = canGoForward;

            var (backTooltip, forwardTooltip) = PreviewSessionFormattingService.FormatNavigationTooltips(
                prevEntry,
                nextEntry,
                DefaultNavigateBackTooltip,
                DefaultNavigateForwardTooltip);
            NavigateBackTooltip = backTooltip;
            NavigateForwardTooltip = forwardTooltip;
        }

        // ComputeShader Inspector & Disassembly Preview operations

        public void ShowComputeShaderPreview(
            AssetItem? asset,
            ComputeShaderInspectionReport report,
            Action<string>? copyTextAction = null,
            Func<string, string, Task>? exportFileAction = null)
        {
            ArgumentNullException.ThrowIfNull(report);
            DispatchIfAlive(() =>
            {
                ClearGameObjectInspectorCore();
                ClearMonoBehaviourTreeCore();
                HasDialoguePreview = false;
                IsDialogueCardsVisible = false;
                ActiveKind = PreviewSurfaceKind.ComputeShader;
                if (asset != null)
                {
                    ActiveAsset = asset;
                }

                PreviewTitle = asset != null
                    ? $"{asset.DisplayType}: {asset.Name}"
                    : $"ComputeShader: {report.Name}";
                ComputeShaderPreview.Load(report, copyTextAction, exportFileAction);
                IsComputeShaderPreviewVisible = true;
                IsLoading = false;
            });
        }

        public void ClearComputeShaderPreview()
        {
            DispatchIfAlive(() =>
            {
                ClearComputeShaderPreviewCore();
            });
        }

        private void ClearComputeShaderPreviewCore()
        {
            IsComputeShaderPreviewVisible = false;
            ComputeShaderPreview.Clear();
        }

        public void ActivateSurface(
            PreviewSurfaceKind kind,
            AssetItem? asset = null,
            string? title = null,
            string? metadataSummary = null,
            bool isLoading = false,
            string? loadingStatusText = null)
        {
            DispatchIfAlive(() =>
            {
                ClearGameObjectInspectorCore();
                if (kind != PreviewSurfaceKind.MonoBehaviour)
                {
                    ClearMonoBehaviourTreeCore();
                }
                if (kind != PreviewSurfaceKind.ComputeShader)
                {
                    ClearComputeShaderPreviewCore();
                }

                ActiveKind = kind;
                ActiveAsset = asset;
                if (title != null)
                {
                    PreviewTitle = title;
                }
                else if (asset != null)
                {
                    PreviewTitle = $"{asset.DisplayType}: {asset.Name}";
                }
                else if (kind == PreviewSurfaceKind.None)
                {
                    PreviewTitle = DefaultPlaceholderTitle;
                }

                if (metadataSummary != null)
                {
                    PreviewMetadataSummary = metadataSummary;
                }

                if (kind != PreviewSurfaceKind.Text)
                {
                    HasDialoguePreview = false;
                    IsDialogueCardsVisible = false;
                }

                IsLoading = isLoading;
                if (loadingStatusText != null)
                {
                    LoadingStatusText = loadingStatusText;
                }
            });
        }

        public void ShowTextPreview(
            string? text,
            PreviewSurfaceKind kind = PreviewSurfaceKind.Text,
            AssetItem? asset = null,
            string? title = null,
            string fallbackText = "",
            bool truncate = true)
        {
            var finalText = truncate
                ? TruncatePreviewText(text, fallbackText)
                : (text ?? fallbackText);

            DispatchIfAlive(() =>
            {
                ClearGameObjectInspectorCore();
                ClearMonoBehaviourTreeCore();
                ClearComputeShaderPreviewCore();

                ActiveKind = kind;
                if (asset != null)
                {
                    ActiveAsset = asset;
                }

                if (title != null)
                {
                    PreviewTitle = title;
                }
                else if (asset != null)
                {
                    PreviewTitle = $"{asset.DisplayType}: {asset.Name}";
                }

                HasDialoguePreview = false;
                IsDialogueCardsVisible = false;
                TextContent = finalText;
                IsLoading = false;
            });
        }

        public void ShowDialogueCards(
            AssetItem? asset,
            IReadOnlyList<TextAssetDialogueCardViewModel>? cards,
            string? formatName = null,
            int parsedStringCount = 0,
            string? plainTextScript = null,
            string? detailsText = null)
        {
            var cardList = cards ?? Array.Empty<TextAssetDialogueCardViewModel>();
            DispatchIfAlive(() =>
            {
                ClearGameObjectInspectorCore();
                ClearMonoBehaviourTreeCore();
                ClearComputeShaderPreviewCore();

                ActiveKind = PreviewSurfaceKind.Text;
                ActiveAsset = asset;
                PreviewTitle = asset?.Name ?? "TextAsset";
                PreviewSubtitle = PreviewSessionFormattingService.FormatDialogueSubtitle(
                    formatName,
                    cardList.Count,
                    parsedStringCount);
                _dialoguePlainTextScript = plainTextScript ?? string.Empty;
                _dialogueDetailsText = detailsText ?? string.Empty;

                DialogueCards.ReplaceAll(cardList);
                _dialogueDisplayMode = TextAssetDisplayMode.Cards;
                OnPropertyChanged(nameof(DialogueDisplayMode));
                HasDialoguePreview = true;
                IsDialogueCardsVisible = true;
                TextContent = string.Empty;
                IsLoading = false;
            });
        }

        internal Func<IReadOnlyList<TextAssetDialogueCard>, bool, IReadOnlyList<TextAssetDialogueCardViewModel>>? DialogueCardBuilder { get; set; }

        internal void ShowDialogueCards(
            AssetItem? asset,
            TextAssetPreviewResult preview,
            IReadOnlyList<TextAssetDialogueCardViewModel>? prebuiltCards = null,
            bool isDarkTheme = true)
        {
            ArgumentNullException.ThrowIfNull(preview);
            var cards = prebuiltCards
                ?? _dialogueCardBuilder?.Invoke(preview.DialogueCards, isDarkTheme)
                ?? DialogueCardBuilder?.Invoke(preview.DialogueCards, isDarkTheme)
                ?? Array.Empty<TextAssetDialogueCardViewModel>();
            ShowDialogueCards(
                asset,
                cards,
                preview.FormatName,
                preview.ParsedStringCount,
                preview.PlainTextScript,
                preview.DetailsText);
        }

        public void SetDialogueDisplayMode(TextAssetDisplayMode mode, string? plainTextScript = null, string? detailsText = null)
        {
            _dispatchToUi(() =>
            {
                if (plainTextScript != null)
                {
                    _dialoguePlainTextScript = plainTextScript;
                }

                if (detailsText != null)
                {
                    _dialogueDetailsText = detailsText;
                }

                DialogueDisplayMode = mode;
                ApplyDialogueModeTextCore(mode);
            });
        }

        private void ApplyDialogueModeTextCore(TextAssetDisplayMode mode)
        {
            var display = PreviewSessionFormattingService.ResolveDialogueModeDisplay(
                mode,
                DialogueCards.Count,
                _dialoguePlainTextScript,
                _dialogueDetailsText,
                MaxPreviewTextChars);
            if (mode == TextAssetDisplayMode.Cards)
            {
                if (display.ShowCards)
                {
                    IsDialogueCardsVisible = true;
                }
                return;
            }

            IsDialogueCardsVisible = display.ShowCards;
            if (display.UpdateTextContent)
            {
                TextContent = display.TextContent;
            }
        }

        public void ClearDialogueCards()
        {
            _dispatchToUi(() =>
            {
                _dialoguePlainTextScript = string.Empty;
                _dialogueDetailsText = string.Empty;
                HasDialoguePreview = false;
                IsDialogueCardsVisible = false;
                DialogueDisplayMode = TextAssetDisplayMode.Cards;
                if (DialogueCards.Count > 0)
                {
                    DialogueCards.Clear();
                }
            });
        }

        public void ToggleChannel(PreviewChannelMask channel)
        {
            var single = channel & PreviewChannelMask.All;
            if (single == PreviewChannelMask.None)
            {
                return;
            }

            ApplyChannelMaskCore(_channelMask ^ single);
        }

        public bool ToggleRed()
        {
            ShowRed = !ShowRed;
            return ShowRed;
        }

        public bool ToggleGreen()
        {
            ShowGreen = !ShowGreen;
            return ShowGreen;
        }

        public bool ToggleBlue()
        {
            ShowBlue = !ShowBlue;
            return ShowBlue;
        }

        public bool ToggleAlpha()
        {
            ShowAlpha = !ShowAlpha;
            return ShowAlpha;
        }

        public void SetChannels(bool red, bool green, bool blue, bool alpha)
        {
            ApplyChannelMaskCore(PreviewSessionFormattingService.BuildChannelMask(red, green, blue, alpha));
        }

        public void SetChannels(ReadOnlySpan<bool> channels)
        {
            var r = channels.Length <= 0 || channels[0];
            var g = channels.Length <= 1 || channels[1];
            var b = channels.Length <= 2 || channels[2];
            var a = channels.Length <= 3 || channels[3];
            SetChannels(r, g, b, a);
        }

        public bool[] GetChannelsArray()
        {
            return new[] { _showRed, _showGreen, _showBlue, _showAlpha };
        }

        public void CopyChannelsTo(Span<bool> destination)
        {
            if (destination.Length > 0) destination[0] = _showRed;
            if (destination.Length > 1) destination[1] = _showGreen;
            if (destination.Length > 2) destination[2] = _showBlue;
            if (destination.Length > 3) destination[3] = _showAlpha;
        }

        public void ResetChannels()
        {
            ApplyChannelMaskCore(PreviewChannelMask.All);
        }

        private void SetSingleChannelCore(PreviewChannelMask channelBit, bool enabled)
        {
            var targetMask = enabled
                ? (_channelMask | channelBit)
                : (_channelMask & ~channelBit);
            ApplyChannelMaskCore(targetMask);
        }

        private void ApplyChannelMaskCore(PreviewChannelMask mask)
        {
            var normalized = mask & PreviewChannelMask.All;
            var (newRed, newGreen, newBlue, newAlpha) = PreviewSessionFormattingService.UnpackChannelMask(normalized);

            var prevCount = ActiveChannelCount;
            var prevSummary = ChannelSummaryText;

            var maskChanged = SetProperty(ref _channelMask, normalized, nameof(ChannelMask));
            var rChanged = SetProperty(ref _showRed, newRed, nameof(ShowRed));
            var gChanged = SetProperty(ref _showGreen, newGreen, nameof(ShowGreen));
            var bChanged = SetProperty(ref _showBlue, newBlue, nameof(ShowBlue));
            var aChanged = SetProperty(ref _showAlpha, newAlpha, nameof(ShowAlpha));

            if (maskChanged || rChanged || gChanged || bChanged || aChanged)
            {
                if (ActiveChannelCount != prevCount)
                {
                    OnPropertyChanged(nameof(ActiveChannelCount));
                }

                if (!string.Equals(ChannelSummaryText, prevSummary, StringComparison.Ordinal))
                {
                    OnPropertyChanged(nameof(ChannelSummaryText));
                }
            }
        }

        public void SetCandidates(
            IReadOnlyList<PreviewCandidateItem>? candidates,
            PreviewCandidateItem? selectedCandidate = null,
            string label = DefaultCandidateLabel)
        {
            DispatchIfAlive(() =>
            {
                var items = candidates ?? Array.Empty<PreviewCandidateItem>();
                if (items.Count == 0)
                {
                    ClearCandidatesCore();
                    return;
                }

                CandidateSelectorLabel = string.IsNullOrWhiteSpace(label) ? DefaultCandidateLabel : label;
                PreviewCandidates.ReplaceAll(items);
                UpdateCandidatesSnapshotCore();
                HasCandidates = PreviewCandidates.Count > 0;

                SelectedPreviewCandidate = PreviewSessionFormattingService.ResolveSelectedCandidate(
                    PreviewCandidates,
                    selectedCandidate);
            });
        }

        public void AppendCandidates(IReadOnlyList<PreviewCandidateItem>? candidates)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return;
            }

            DispatchIfAlive(() =>
            {
                PreviewCandidates.AddRange(candidates);
                UpdateCandidatesSnapshotCore();
                HasCandidates = PreviewCandidates.Count > 0;
                if (_selectedPreviewCandidate == null && PreviewCandidates.Count > 0)
                {
                    SelectedPreviewCandidate = PreviewCandidates[0];
                }
            });
        }

        public bool SelectCandidateAt(int index)
        {
            if (IsDisposed)
            {
                return false;
            }

            PreviewCandidateItem candidate;
            lock (_stateLock)
            {
                var snapshot = _candidatesSnapshot;
                if ((uint)index >= (uint)snapshot.Length)
                {
                    return false;
                }

                candidate = snapshot[index];
            }

            SelectedPreviewCandidate = candidate;
            return true;
        }

        public void ClearCandidates()
        {
            DispatchIfAlive(() =>
            {
                ClearCandidatesCore();
            });
        }

        private void ClearCandidatesCore()
        {
            SelectedPreviewCandidate = null;
            if (PreviewCandidates.Count > 0)
            {
                PreviewCandidates.Clear();
            }

            lock (_stateLock)
            {
                _candidatesSnapshot = Array.Empty<PreviewCandidateItem>();
            }

            HasCandidates = false;
            CandidateSelectorLabel = DefaultCandidateLabel;
        }

        private void UpdateCandidatesSnapshotCore()
        {
            var count = PreviewCandidates.Count;
            var snapshot = count == 0 ? Array.Empty<PreviewCandidateItem>() : new PreviewCandidateItem[count];
            for (int i = 0; i < count; i++)
            {
                snapshot[i] = PreviewCandidates[i];
            }

            lock (_stateLock)
            {
                _candidatesSnapshot = snapshot;
            }
        }

        public void UpdateCacheBadge(bool fromCache, string? sourceKind = null, bool materialsLoading = false)
        {
            var badgeText = PreviewCacheBadgeFormatter.Format(fromCache, sourceKind, materialsLoading);
            var isVisible = PreviewCacheBadgeFormatter.ShouldShow(fromCache, materialsLoading);

            DispatchIfAlive(() =>
            {
                LastPreviewWasFromCache = fromCache;
                LastPreviewSourceKind = sourceKind;
                LastPreviewMaterialsLoading = materialsLoading;
                CacheBadgeText = badgeText;
                IsCacheBadgeVisible = isVisible;
            });
        }

        public void ClearCacheBadge()
        {
            UpdateCacheBadge(fromCache: false, sourceKind: null, materialsLoading: false);
        }

        public void UpdateShaderPreviewDiagnostic(ShaderPreviewDiagnosticInfo? diagnostic)
        {
            var badgeText = diagnostic?.BadgeLabel ?? string.Empty;
            var tooltipText = diagnostic?.BuildTooltip() ?? string.Empty;
            var isVisible = !string.IsNullOrWhiteSpace(badgeText);

            DispatchIfAlive(() =>
            {
                ShaderPreviewDiagnostic = diagnostic;
                ShaderPreviewModeBadgeText = badgeText;
                ShaderPreviewModeTooltip = tooltipText;
                IsShaderPreviewModeBadgeVisible = isVisible;
            });
        }

        public void ClearShaderPreviewDiagnostic()
        {
            UpdateShaderPreviewDiagnostic(null);
        }

        public void ClearPreview(string placeholderTitle = DefaultPlaceholderTitle)
        {
            if (IsDisposed)
            {
                return;
            }

            CancelPendingPreview();
            DispatchIfAlive(() =>
            {
                ResetPreviewPayloadCore(placeholderTitle ?? DefaultPlaceholderTitle);
            });
        }

        public void Reset()
        {
            if (IsDisposed)
            {
                return;
            }

            CancelPending();
            DispatchIfAlive(() =>
            {
                IsPreviewEnabled = true;
                IsDisplayInfoEnabled = true;
                DumpTextContent = string.Empty;
                IsDumpLoading = false;
                ActiveRightTab = RightPanelTab.Preview;
                ClearReferencesCore();
                ClearNavigationHistoryCore();
                ClearScriptCore();
                ClearAssemblyExplorerCore();
                ResetPreviewPayloadCore(DefaultPlaceholderTitle);
            });
        }

        private void ResetPreviewPayloadCore(string placeholderTitle)
        {
            ActiveKind = PreviewSurfaceKind.None;
            ActiveAsset = null;
            IsLoading = false;
            LoadingStatusText = string.Empty;
            PreviewTitle = placeholderTitle;
            PreviewSubtitle = string.Empty;
            PreviewMetadataSummary = string.Empty;
            TextContent = string.Empty;
            _dialoguePlainTextScript = string.Empty;
            _dialogueDetailsText = string.Empty;
            HasDialoguePreview = false;
            IsDialogueCardsVisible = false;
            DialogueDisplayMode = TextAssetDisplayMode.Cards;
            if (DialogueCards.Count > 0)
            {
                DialogueCards.Clear();
            }

            if (TextureMipmap.IsVisible)
            {
                TextureMipmap.Hide();
            }

            if (TextureArraySlice.IsVisible)
            {
                TextureArraySlice.Hide();
            }

            ApplyChannelMaskCore(PreviewChannelMask.All);
            ClearCandidatesCore();
            ClearMonoBehaviourTreeCore();
            ClearGameObjectInspectorCore();
            ClearComputeShaderPreviewCore();
            LastPreviewWasFromCache = false;
            LastPreviewSourceKind = null;
            LastPreviewMaterialsLoading = false;
            CacheBadgeText = string.Empty;
            IsCacheBadgeVisible = false;
            ShaderPreviewDiagnostic = null;
            ShaderPreviewModeBadgeText = string.Empty;
            ShaderPreviewModeTooltip = string.Empty;
            IsShaderPreviewModeBadgeVisible = false;
            SessionState = PreviewSessionState.Idle;
            SessionProgressPercent = 0.0;
            SessionStage = string.Empty;
            SessionProviderId = string.Empty;
            SessionEstimatedMemoryBytes = 0L;
            SessionDiagnosticCount = 0;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CancelInspectorFilterDebounce();
            DisposeMonoBehaviourVirtualization();
            DisposeVisualTextureCardsCore();
            TextureMipmap.ExportAllMipsHandler = null;
            TextureMipmap.ExportHdrExrHandler = null;
            TextureMipmap.ExportHdrTiffHandler = null;
            if (TextureMipmap.IsVisible)
            {
                TextureMipmap.Hide();
            }

            if (TextureArraySlice.IsVisible)
            {
                TextureArraySlice.Hide();
            }

            ShaderInspection.Dispose();
            ShaderPreview.Dispose();
            ComputeShaderPreview.Clear();
            _previewCoordinator.Dispose();
            _dumpCoordinator.Dispose();
            _fallbackReferenceFilterCoordinator.Dispose();
            _referencePageCoordinator.Dispose();
            _referenceBrowser?.Dispose();
            _referenceBrowser = null;
            _referencesCoordinator.Dispose();
            _inspectorCoordinator.Dispose();
            _scriptCoordinator.Dispose();
            _assemblyExplorerCoordinator.Dispose();
            _scriptUsageCoordinator.Dispose();
            _animationCoordinator.Dispose();
        }
    }
}

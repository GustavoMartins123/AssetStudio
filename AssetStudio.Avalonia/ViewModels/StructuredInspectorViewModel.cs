#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class StructuredInspectorNodeViewModel : ViewModelBase
{
    public const int DefaultArrayPageSize = 256;
    private const int MaxTreeValuePreviewLength = 140;

    private readonly IReadOnlyList<StructuredInspectorNodeViewModel>? _explicitChildren;
    private readonly Action<StructuredInspectorNodeViewModel, bool>? _onExpandedChanged;
    private readonly bool _autoExpandAll;
    private readonly int _pageSize;
    private List<StructuredInspectorNodeViewModel>? _materializedChildren;
    private StructuredInspectorNodeViewModel? _loadMoreRow;
    private int _loadedChildCount;
    private bool _isExpanded;

    public StructuredInspectorNodeViewModel(
        StructuredInspectorNode model,
        IReadOnlyList<StructuredInspectorNodeViewModel> children,
        bool isExpanded)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _explicitChildren = children ?? Array.Empty<StructuredInspectorNodeViewModel>();
        _loadedChildCount = _explicitChildren.Count;
        _pageSize = DefaultArrayPageSize;
        _isExpanded = isExpanded;
        TreeValuePreview = BuildTreeValuePreview(model);
    }

    internal StructuredInspectorNodeViewModel(
        StructuredInspectorNode model,
        int depth,
        bool isExpanded,
        bool autoExpandAll,
        Action<StructuredInspectorNodeViewModel, bool>? onExpandedChanged,
        int pageSize = DefaultArrayPageSize)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Depth = depth;
        _isExpanded = isExpanded;
        _autoExpandAll = autoExpandAll;
        _onExpandedChanged = onExpandedChanged;
        _pageSize = pageSize > 0 ? pageSize : DefaultArrayPageSize;
        TreeValuePreview = BuildTreeValuePreview(model);
    }

    private StructuredInspectorNodeViewModel(
        StructuredInspectorNodeViewModel pagingParent,
        int depth,
        int remainingCount,
        int nextBatchCount)
    {
        Model = new StructuredInspectorNode
        {
            DisplayName = string.Create(
                CultureInfo.InvariantCulture,
                $"Load more ({nextBatchCount:N0} next, {remainingCount:N0} remaining)..."),
            CanonicalFieldPath = pagingParent.CanonicalFieldPath,
            IsTruncationNotice = true
        };
        PagingParent = pagingParent;
        IsLoadMoreRow = true;
        Depth = depth;
        _pageSize = pagingParent._pageSize;
        TreeValuePreview = string.Empty;
        LoadMoreText = Model.DisplayName;
    }

    internal static StructuredInspectorNodeViewModel CreateLoadMoreRow(
        StructuredInspectorNodeViewModel pagingParent,
        int depth,
        int remainingCount,
        int nextBatchCount)
        => new(pagingParent, depth, remainingCount, nextBatchCount);

    public StructuredInspectorNode Model { get; }
    public int Depth { get; }
    public double IndentWidth => Depth * 16.0;
    public bool IsLoadMoreRow { get; }
    public bool IsRegularNode => !IsLoadMoreRow;
    public StructuredInspectorNodeViewModel? PagingParent { get; }
    public string LoadMoreText { get; } = string.Empty;
    public bool IsChildrenMaterialized => _explicitChildren != null || _materializedChildren != null;
    public int LoadedChildCount => _explicitChildren?.Count ?? _loadedChildCount;
    public bool HasMoreChildrenToLoad => !IsLoadMoreRow && _explicitChildren == null && _loadedChildCount < Model.Children.Count;
    internal StructuredInspectorNodeViewModel? LoadMoreRow => _loadMoreRow;

    public IReadOnlyList<StructuredInspectorNodeViewModel> Children
    {
        get
        {
            if (_explicitChildren != null)
            {
                return _explicitChildren;
            }

            if (IsLoadMoreRow)
            {
                return Array.Empty<StructuredInspectorNodeViewModel>();
            }

            EnsureChildrenMaterialized();
            return _materializedChildren ?? (IReadOnlyList<StructuredInspectorNodeViewModel>)Array.Empty<StructuredInspectorNodeViewModel>();
        }
    }

    public string DisplayName => Model.DisplayName;
    public string CanonicalFieldPath => Model.CanonicalFieldPath;
    public string TypeName => Model.TypeName;
    public string ValueText => Model.ValueText;
    public string TreeValuePreview { get; }
    public bool IsComponentHeader => Model.IsComponentHeader;
    public bool IsTruncationNotice => Model.IsTruncationNotice;
    public bool IsPPtr => Model.IsPPtr;
    public bool IsPPtrNull => Model.IsPPtrNull;
    public bool IsPPtrUnresolved => Model.IsPPtrUnresolved;
    public bool IsPPtrNavigable => Model.IsPPtrNavigable;
    public bool IsPPtrNonNavigable => Model.IsPPtr && !Model.IsPPtrNavigable;
    public int PPtrFileId => Model.PPtrFileId;
    public long PPtrPathId => Model.PPtrPathId;
    public string PPtrTargetLabel => Model.PPtrTargetLabel;
    public string PPtrTargetFileName => Model.PPtrTargetFileName;
    public string PPtrTargetUniqueId => Model.PPtrTargetUniqueId;
    public string PPtrIdentity => Model.PPtrIdentity;
    public long OwnerObjectPathId => Model.OwnerObjectPathId;
    public string OwnerSerializedFileName => Model.OwnerSerializedFileName;
    public ClassIDType OwnerClassId => Model.OwnerClassId;
    public string EditableFieldPath => Model.EditableFieldPath;
    public string TypeTreeTypeName => Model.TypeTreeTypeName;
    public bool IsEditableField => Model.IsEditableField;
    public StructuredContractKind? EditContractKind => Model.EditContractKind;
    public string EditValueText => Model.EditValueText;
    public string ReadOnlyReason => Model.ReadOnlyReason;
    public bool HasReadOnlyReason => !string.IsNullOrWhiteSpace(Model.ReadOnlyReason);
    public string EditContractBadgeText => Model.IsEditableField && Model.EditContractKind.HasValue
        ? $"Editable ({Model.EditContractKind.Value})"
        : (Model.EditContractKind.HasValue ? $"Read-Only ({Model.EditContractKind.Value})" : string.Empty);

    public bool HasTypeName => !string.IsNullOrWhiteSpace(TypeName);
    public bool HasValuePreview => !IsPPtr && !string.IsNullOrEmpty(TreeValuePreview);
    public bool HasChildren => !IsLoadMoreRow && (_explicitChildren != null ? _explicitChildren.Count > 0 : Model.Children.Count > 0);
    public bool IsLeafNode => !IsLoadMoreRow && !HasChildren;
    public string ExpandChevronText => _isExpanded ? "▾" : "▸";

    public string PPtrJumpButtonText => IsPPtrNavigable
        ? $"Jump → {PPtrTargetLabel}"
        : PPtrTargetLabel;

    public string PPtrJumpTooltip => IsPPtrNavigable
        ? $"Navigate to {PPtrTargetLabel} ({PPtrIdentity})"
        : PPtrTargetLabel;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (IsLoadMoreRow || !SetProperty(ref _isExpanded, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ExpandChevronText));
            _onExpandedChanged?.Invoke(this, value);
        }
    }

    internal void EnsureChildrenMaterialized()
    {
        if (IsLoadMoreRow || _explicitChildren != null || _materializedChildren != null)
        {
            return;
        }

        var rawChildren = Model.Children;
        if (rawChildren.Count == 0)
        {
            _materializedChildren = new List<StructuredInspectorNodeViewModel>(0);
            _loadedChildCount = 0;
            _loadMoreRow = null;
            return;
        }

        int initialCount = rawChildren.Count > _pageSize ? _pageSize : rawChildren.Count;
        _materializedChildren = new List<StructuredInspectorNodeViewModel>(initialCount);
        AppendChildSlice(rawChildren, 0, initialCount, _autoExpandAll);
        _loadedChildCount = initialCount;
        UpdateLoadMoreRow();
    }

    internal (IReadOnlyList<StructuredInspectorNodeViewModel> Added, StructuredInspectorNodeViewModel? NextLoadMore) LoadNextPage()
    {
        if (!HasMoreChildrenToLoad)
        {
            return (Array.Empty<StructuredInspectorNodeViewModel>(), _loadMoreRow);
        }

        EnsureChildrenMaterialized();
        var rawChildren = Model.Children;
        int start = _loadedChildCount;
        int count = Math.Min(_pageSize, rawChildren.Count - start);
        if (count <= 0)
        {
            _loadMoreRow = null;
            return (Array.Empty<StructuredInspectorNodeViewModel>(), null);
        }

        var added = new List<StructuredInspectorNodeViewModel>(count);
        for (var i = 0; i < count; i++)
        {
            var childModel = rawChildren[start + i];
            var childVm = new StructuredInspectorNodeViewModel(
                childModel,
                Depth + 1,
                isExpanded: false,
                _autoExpandAll,
                _onExpandedChanged,
                _pageSize);
            _materializedChildren!.Add(childVm);
            added.Add(childVm);
        }

        _loadedChildCount += count;
        UpdateLoadMoreRow();
        return (added, _loadMoreRow);
    }

    private void AppendChildSlice(
        IReadOnlyList<StructuredInspectorNode> rawChildren,
        int start,
        int count,
        bool autoExpandAll)
    {
        for (var i = 0; i < count; i++)
        {
            var childModel = rawChildren[start + i];
            bool childExpanded = childModel.Children.Count > 0
                && (autoExpandAll && childModel.Children.Count <= _pageSize
                    || childModel.IsComponentHeader);
            _materializedChildren!.Add(new StructuredInspectorNodeViewModel(
                childModel,
                Depth + 1,
                childExpanded,
                autoExpandAll,
                _onExpandedChanged,
                _pageSize));
        }
    }

    private void UpdateLoadMoreRow()
    {
        int remaining = Model.Children.Count - _loadedChildCount;
        if (remaining > 0)
        {
            int nextBatch = Math.Min(_pageSize, remaining);
            _loadMoreRow = CreateLoadMoreRow(this, Depth + 1, remaining, nextBatch);
        }
        else
        {
            _loadMoreRow = null;
        }
    }

    private static string BuildTreeValuePreview(StructuredInspectorNode model)
    {
        if (model.IsPPtr || string.IsNullOrEmpty(model.ValueText))
        {
            return string.Empty;
        }

        var text = model.ValueText;
        var hasNewline = text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0;
        if (!hasNewline && text.Length <= MaxTreeValuePreviewLength)
        {
            return text;
        }

        var sb = new StringBuilder(Math.Min(text.Length, MaxTreeValuePreviewLength + 4));
        var limit = Math.Min(text.Length, MaxTreeValuePreviewLength);
        for (var i = 0; i < limit; i++)
        {
            var c = text[i];
            if (c == '\r' || c == '\n' || c == '\t')
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != ' ')
                {
                    sb.Append(' ');
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        if (text.Length > MaxTreeValuePreviewLength)
        {
            sb.Append("...");
        }

        return sb.ToString();
    }
}

public sealed class StructuredInspectorViewModel : ViewModelBase, IDisposable
{
    private const int InitialAutoExpandDepth = 1;
    private const int InitialAutoExpandMaxChildren = 32;
    private const int FilterDebounceMilliseconds = 120;

    private readonly BulkObservableCollection<StructuredInspectorNodeViewModel> _visibleFlatNodes = new();
    private readonly SynchronizationContext? _uiContext;
    private CancellationTokenSource? _filterCts;
    private long _filterGeneration;
    private bool _suppressExpandNotifications;

    private StructuredInspectorDocument _document = StructuredInspectorDocument.Empty;
    private IReadOnlyList<StructuredInspectorNodeViewModel> _visibleRoots = Array.Empty<StructuredInspectorNodeViewModel>();
    private StructuredInspectorNodeViewModel? _selectedNode;
    private string _searchQuery = string.Empty;
    private string _searchQueryInput = string.Empty;
    private bool _onlyPPtrs;
    private bool _onlyEditableFields;
    private int _matchCount;
    private int _visibleNodeCount;
    private string _statusMessage = string.Empty;
    private string _lastCopiedText = string.Empty;
    private bool _disposed;

    // Unified in-inspector navigation history (GameObject <-> Transform <-> Renderer <-> Material <-> MonoBehaviour)
    private readonly Stack<StructuredInspectorDocument> _navigationBackStack = new();
    private readonly Stack<StructuredInspectorDocument> _navigationForwardStack = new();
    private bool _isNavigating;

    // Inline staged structured editing (fail-closed, non-blocking async I/O, live preview + undo/redo)
    private readonly AssetEditCommandHistory _inlineEditHistory = new();
    private string _editableValueInput = string.Empty;
    private string _inlineValidationMessage = string.Empty;
    private bool _isInlineEditBusy;

    public StructuredInspectorViewModel(
        StructuredInspectorDocument? document = null,
        Func<StructuredInspectorNode, Task>? navigateToPPtrAsync = null,
        Func<string, Task<bool>>? copyTextAsync = null,
        Func<string, string, string, string, Task<string?>>? pickSaveFileAsync = null,
        Func<Task>? openWorkbenchAsync = null,
        Func<AssetReferenceItem, Task<StructuredInspectorDocument?>>? inspectReferenceAsync = null,
        Func<AssetReferenceItem, Task>? revealReferenceInMainWindowAsync = null,
        Func<IReadOnlyList<AssetEditCommand>, Task>? livePreviewChangedAsync = null)
    {
        _uiContext = SynchronizationContext.Current;
        NavigateToPPtrAsync = navigateToPPtrAsync;
        CopyTextAsync = copyTextAsync;
        PickSaveFileAsync = pickSaveFileAsync;
        OpenWorkbenchAsync = openWorkbenchAsync;
        InspectReferenceAsync = inspectReferenceAsync;
        RevealReferenceInMainWindowAsync = revealReferenceInMainWindowAsync;
        LivePreviewChangedAsync = livePreviewChangedAsync;

        CopyIdentityCommand = new AsyncRelayCommand(CopyIdentityAsync, () => !string.IsNullOrEmpty(StructuredInspectorService.FormatCopyIdentity(_document)));
        ExportJsonCommand = new AsyncRelayCommand(ExportJsonAsync, () => _document != null);
        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync, () => _document != null);
        OpenWorkbenchCommand = new AsyncRelayCommand(
            OpenWorkbenchForDocumentAsync,
            () => OpenWorkbenchAsync != null && _document.HasSourceFilePath);
        ExpandAllCommand = new RelayCommand(() => SetAllExpanded(true), () => _visibleRoots.Count > 0);
        CollapseAllCommand = new RelayCommand(() => SetAllExpanded(false), () => _visibleRoots.Count > 0);
        ClearFilterCommand = new RelayCommand(ClearFilter, () => !string.IsNullOrEmpty(_searchQuery) || !string.IsNullOrEmpty(_searchQueryInput) || _onlyPPtrs || _onlyEditableFields);
        LoadMoreChildrenCommand = new RelayCommand<StructuredInspectorNodeViewModel>(LoadMoreChildren, node => node?.IsLoadMoreRow == true);

        CopyFieldPathCommand = new AsyncRelayCommand(() => CopyNodePathAsync(_selectedNode), () => _selectedNode is { IsLoadMoreRow: false });
        CopyFieldValueCommand = new AsyncRelayCommand(() => CopyNodeValueAsync(_selectedNode), () => _selectedNode is { IsLoadMoreRow: false });
        CopyPathAndValueCommand = new AsyncRelayCommand(() => CopyNodePathAndValueAsync(_selectedNode), () => _selectedNode is { IsLoadMoreRow: false });
        NavigateSelectedPPtrCommand = new AsyncRelayCommand(() => NavigateNodePPtrAsync(_selectedNode), () => _selectedNode is { IsLoadMoreRow: false, IsPPtrNavigable: true });
        InspectSelectedPPtrInPlaceCommand = new AsyncRelayCommand(
            () => InspectReferenceInPlaceAsync(_selectedNode?.Model.ToReferenceItem()),
            () => InspectReferenceAsync != null && _selectedNode is { IsLoadMoreRow: false, IsPPtrNavigable: true });

        NavigateNodePPtrCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(NavigateNodePPtrAsync, node => node?.IsPPtrNavigable == true);
        CopyNodePathCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(CopyNodePathAsync, node => node != null);
        CopyNodeValueCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(CopyNodeValueAsync, node => node != null);
        CopyNodePathAndValueCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(CopyNodePathAndValueAsync, node => node != null);

        NavigateInspectorBackCommand = new RelayCommand(NavigateInspectorBack, () => !_isNavigating && _navigationBackStack.Count > 0);
        NavigateInspectorForwardCommand = new RelayCommand(NavigateInspectorForward, () => !_isNavigating && _navigationForwardStack.Count > 0);
        InspectOwningGameObjectCommand = new AsyncRelayCommand(
            () => InspectReferenceInPlaceAsync(_document.OwningGameObject),
            () => !_isNavigating && InspectReferenceAsync != null && _document.HasOwningGameObject);
        InspectReferenceCommand = new AsyncRelayCommand<AssetReferenceItem>(
            InspectReferenceInPlaceAsync,
            item => !_isNavigating && InspectReferenceAsync != null && item != null && item.IsNavigable);
        RevealReferenceCommand = new AsyncRelayCommand<AssetReferenceItem>(
            RevealReferenceAsync,
            item => item != null && item.IsNavigable && (RevealReferenceInMainWindowAsync != null || NavigateToPPtrAsync != null));

        StageSelectedFieldEditCommand = new AsyncRelayCommand(
            StageSelectedFieldEditAsync,
            () => !_isInlineEditBusy && CanEditSelectedNode);
        UndoInlineEditCommand = new AsyncRelayCommand(
            UndoInlineEditAsync,
            () => !_isInlineEditBusy && _inlineEditHistory.CanUndo);
        RedoInlineEditCommand = new AsyncRelayCommand(
            RedoInlineEditAsync,
            () => !_isInlineEditBusy && _inlineEditHistory.CanRedo);
        ClearInlineEditsCommand = new AsyncRelayCommand(
            ClearInlineEditsAsync,
            () => !_isInlineEditBusy && (_inlineEditHistory.CanUndo || _inlineEditHistory.CanRedo));
        CommitInlineEditsCopyCommand = new AsyncRelayCommand(
            CommitInlineEditsCopyAsync,
            () => !_isInlineEditBusy && _document.HasSourceFilePath && _inlineEditHistory.CanUndo && PickSaveFileAsync != null);

        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

        LoadDocument(document ?? StructuredInspectorDocument.Empty);
    }

    public event Action? RequestClose;

    public Func<StructuredInspectorNode, Task>? NavigateToPPtrAsync { get; set; }
    public Func<string, Task<bool>>? CopyTextAsync { get; set; }
    public Func<string, string, string, string, Task<string?>>? PickSaveFileAsync { get; set; }
    public Func<string, string, Task>? ShowErrorAsync { get; set; }
    public Func<Task>? OpenWorkbenchAsync { get; set; }
    public Func<AssetReferenceItem, Task<StructuredInspectorDocument?>>? InspectReferenceAsync { get; set; }
    public Func<AssetReferenceItem, Task>? RevealReferenceInMainWindowAsync { get; set; }
    public Func<IReadOnlyList<AssetEditCommand>, Task>? LivePreviewChangedAsync { get; set; }

    public AsyncRelayCommand CopyIdentityCommand { get; }
    public AsyncRelayCommand ExportJsonCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public AsyncRelayCommand OpenWorkbenchCommand { get; }
    public RelayCommand ExpandAllCommand { get; }
    public RelayCommand CollapseAllCommand { get; }
    public RelayCommand ClearFilterCommand { get; }
    public RelayCommand<StructuredInspectorNodeViewModel> LoadMoreChildrenCommand { get; }
    public BulkObservableCollection<StructuredInspectorNodeViewModel> VisibleFlatNodes => _visibleFlatNodes;
    public AsyncRelayCommand CopyFieldPathCommand { get; }
    public AsyncRelayCommand CopyFieldValueCommand { get; }
    public AsyncRelayCommand CopyPathAndValueCommand { get; }
    public AsyncRelayCommand NavigateSelectedPPtrCommand { get; }
    public AsyncRelayCommand InspectSelectedPPtrInPlaceCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> NavigateNodePPtrCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> CopyNodePathCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> CopyNodeValueCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> CopyNodePathAndValueCommand { get; }
    public RelayCommand NavigateInspectorBackCommand { get; }
    public RelayCommand NavigateInspectorForwardCommand { get; }
    public AsyncRelayCommand InspectOwningGameObjectCommand { get; }
    public AsyncRelayCommand<AssetReferenceItem> InspectReferenceCommand { get; }
    public AsyncRelayCommand<AssetReferenceItem> RevealReferenceCommand { get; }
    public AsyncRelayCommand StageSelectedFieldEditCommand { get; }
    public AsyncRelayCommand UndoInlineEditCommand { get; }
    public AsyncRelayCommand RedoInlineEditCommand { get; }
    public AsyncRelayCommand ClearInlineEditsCommand { get; }
    public AsyncRelayCommand CommitInlineEditsCopyCommand { get; }
    public RelayCommand CloseCommand { get; }

    public StructuredInspectorDocument Document => _document;

    public string WindowTitle => !string.IsNullOrWhiteSpace(_document.ObjectName)
        ? $"Structured Inspector — {_document.ObjectName} [{_document.ClassName}]"
        : "Structured Inspector";

    public string ObjectName => !string.IsNullOrWhiteSpace(_document.ObjectName)
        ? _document.ObjectName
        : "(No Object)";

    public string ClassName => !string.IsNullOrWhiteSpace(_document.ClassName)
        ? _document.ClassName
        : "Object";

    public string AssetIdentity => _document.AssetIdentity;
    public bool HasAssetIdentity => !string.IsNullOrWhiteSpace(_document.AssetIdentity);
    public string SourceFilePath => _document.SourceFilePath;
    public bool HasSourceFilePath => _document.HasSourceFilePath;
    public string SourceFileName => HasSourceFilePath ? Path.GetFileName(SourceFilePath) : string.Empty;
    public string PayloadSha256 => _document.PayloadSha256;
    public bool HasPayloadSha256 => _document.HasPayloadSha256;
    public string ByteSizeText => FormatByteSize(_document.ByteSize);
    public string Container => _document.Container;
    public bool HasContainer => !string.IsNullOrWhiteSpace(_document.Container);
    public string UnityVersion => _document.UnityVersion;
    public bool HasUnityVersion => !string.IsNullOrWhiteSpace(_document.UnityVersion);
    public bool HasTruncationNotice => _document.WasTruncated && !string.IsNullOrWhiteSpace(_document.TruncationNotice);
    public string TruncationNotice => _document.TruncationNotice;
    public bool UsedMetadataFallback => _document.UsedMetadataFallback;
    public string MetadataFallbackNotice => "TypeTree unavailable — showing parsed core object metadata.";

    public int TotalComponentCount => _document.TotalComponentCount;
    public bool HasComponents => _document.TotalComponentCount > 0;
    public int TotalFieldCount => _document.TotalFieldCount;
    public int TotalPPtrCount => _document.TotalPPtrCount;

    public string ComponentsBadgeText => $"{_document.TotalComponentCount.ToString("N0", CultureInfo.InvariantCulture)} {(_document.TotalComponentCount == 1 ? "component" : "components")}";
    public string FieldsBadgeText => $"{_document.TotalFieldCount.ToString("N0", CultureInfo.InvariantCulture)} {(_document.TotalFieldCount == 1 ? "field" : "fields")}";
    public string PPtrsBadgeText => $"{_document.TotalPPtrCount.ToString("N0", CultureInfo.InvariantCulture)} {(_document.TotalPPtrCount == 1 ? "PPtr" : "PPtrs")}";

    public string SourceOriginText => _document.SourceOrigin switch
    {
        StructuredInspectorSourceOrigin.SceneHierarchy => "Origin: Hierarchy",
        StructuredInspectorSourceOrigin.ReferenceGraph => "Origin: Reference Graph",
        StructuredInspectorSourceOrigin.AssetList => "Origin: Asset List",
        _ => "Origin: Object"
    };
    public string HierarchyPath => _document.HierarchyPath;
    public bool HasHierarchyPath => _document.HasHierarchyPath;
    public AssetReferenceItem? OwningGameObject => _document.OwningGameObject;
    public bool HasOwningGameObject => _document.HasOwningGameObject;
    public string OwningGameObjectLabel => _document.OwningGameObject != null
        ? $"GameObject: {_document.OwningGameObject.Name}"
        : string.Empty;
    public IReadOnlyList<AssetReferenceItem> SiblingComponents => _document.SiblingComponents;
    public bool HasSiblingComponents => _document.HasSiblingComponents;
    public string SiblingComponentsHeader => $"Sibling Components ({_document.SiblingComponents.Count.ToString("N0", CultureInfo.InvariantCulture)})";
    public IReadOnlyList<AssetReferenceItem> LinkedMaterials => _document.LinkedMaterials;
    public bool HasLinkedMaterials => _document.HasLinkedMaterials;
    public IReadOnlyList<AssetReferenceItem> OutgoingDependencies => _document.OutgoingDependencies;
    public bool HasOutgoingDependencies => _document.HasOutgoingDependencies;
    public string OutgoingDependenciesHeader => $"Dependencies ({_document.OutgoingDependencies.Count.ToString("N0", CultureInfo.InvariantCulture)})";
    public IReadOnlyList<AssetReferenceItem> IncomingConsumers => _document.IncomingConsumers;
    public bool HasIncomingConsumers => _document.HasIncomingConsumers;
    public string IncomingConsumersHeader => $"Used By ({_document.IncomingConsumers.Count.ToString("N0", CultureInfo.InvariantCulture)})";
    public bool HasReferenceGraphLinks => _document.HasOutgoingDependencies || _document.HasIncomingConsumers || _document.HasLinkedMaterials || _document.HasSiblingComponents;
    public bool IsDocumentEditable => _document.IsEditable;
    public string EditSupportBadgeText => _document.EditableFieldCount > 0
        ? $"{_document.EditSupportLevel} • {_document.EditableFieldCount.ToString("N0", CultureInfo.InvariantCulture)} editable"
        : _document.EditSupportLevel.ToString();
    public string EditSupportReason => _document.EditSupportReason;
    public bool HasContractSummary => _document.ContractSummary != null;
    public string ContractSummaryText => _document.ContractSummary is { } cs
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"Contracts: {cs.EditablePrimitiveCount + cs.EditableStringCount + cs.EditablePPtrCount + cs.EditableFlatCompositeCount + cs.EditableCompositeStructCount + cs.EditableTypedArrayCount} verified ({cs.EditableCompositeStructCount} nested struct, {cs.EditableTypedArrayCount} array), {cs.RejectedNodeCount} fail-closed")
        : string.Empty;

    public bool CanNavigateInspectorBack => _navigationBackStack.Count > 0;
    public bool CanNavigateInspectorForward => _navigationForwardStack.Count > 0;

    public bool OnlyEditableFields
    {
        get => _onlyEditableFields;
        set
        {
            if (!SetProperty(ref _onlyEditableFields, value))
            {
                return;
            }

            FlushPendingFilter();
            ClearFilterCommand.NotifyCanExecuteChanged();
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            var normalized = value ?? string.Empty;
            CancelPendingFilter();
            var inputChanged = SetProperty(ref _searchQueryInput, normalized, nameof(SearchQueryInput));
            if (!SetProperty(ref _searchQuery, normalized) && !inputChanged)
            {
                return;
            }

            ApplyFilter();
            ClearFilterCommand.NotifyCanExecuteChanged();
        }
    }

    public string SearchQueryInput
    {
        get => _searchQueryInput;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _searchQueryInput, normalized))
            {
                return;
            }

            ClearFilterCommand.NotifyCanExecuteChanged();
            ScheduleDebouncedFilter(normalized);
        }
    }

    public void FlushPendingFilter()
    {
        CancelPendingFilter();
        if (!string.Equals(_searchQuery, _searchQueryInput, StringComparison.Ordinal))
        {
            _searchQuery = _searchQueryInput;
            OnPropertyChanged(nameof(SearchQuery));
        }

        ApplyFilter();
    }

    public bool OnlyPPtrs
    {
        get => _onlyPPtrs;
        set
        {
            if (!SetProperty(ref _onlyPPtrs, value))
            {
                return;
            }

            FlushPendingFilter();
            ClearFilterCommand.NotifyCanExecuteChanged();
        }
    }

    public IReadOnlyList<StructuredInspectorNodeViewModel> VisibleRoots
    {
        get => _visibleRoots;
        private set
        {
            _visibleRoots = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasVisibleNodes));
            OnPropertyChanged(nameof(HasNoVisibleNodes));
            ExpandAllCommand.NotifyCanExecuteChanged();
            CollapseAllCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasVisibleNodes => _visibleRoots.Count > 0;
    public bool HasNoVisibleNodes => _visibleRoots.Count == 0;

    public int MatchCount
    {
        get => _matchCount;
        private set
        {
            if (SetProperty(ref _matchCount, value))
            {
                OnPropertyChanged(nameof(MatchCounterText));
            }
        }
    }

    public int VisibleNodeCount
    {
        get => _visibleNodeCount;
        private set
        {
            if (SetProperty(ref _visibleNodeCount, value))
            {
                OnPropertyChanged(nameof(MatchCounterText));
            }
        }
    }

    public string MatchCounterText
    {
        get
        {
            var isFiltered = !string.IsNullOrWhiteSpace(_searchQuery) || _onlyPPtrs || _onlyEditableFields;
            if (!isFiltered)
            {
                return $"{_visibleNodeCount.ToString("N0", CultureInfo.InvariantCulture)} {(_visibleNodeCount == 1 ? "node" : "nodes")}";
            }

            return $"{_matchCount.ToString("N0", CultureInfo.InvariantCulture)} {(_matchCount == 1 ? "match" : "matches")} ({_visibleNodeCount.ToString("N0", CultureInfo.InvariantCulture)} shown)";
        }
    }

    public StructuredInspectorNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (!SetProperty(ref _selectedNode, value))
            {
                return;
            }

            NotifySelectedNodePropertiesChanged();
        }
    }

    public bool HasSelectedNode => _selectedNode is { IsLoadMoreRow: false };
    public bool HasNoSelectedNode => !HasSelectedNode;

    public string SelectedFieldPath => _selectedNode is { IsLoadMoreRow: false } node
        ? StructuredInspectorService.FormatCopyPropertyPath(node.Model)
        : string.Empty;

    public string SelectedTypeName => _selectedNode is { IsLoadMoreRow: false } node ? node.TypeName : string.Empty;

    public string SelectedValueText => _selectedNode is { IsLoadMoreRow: false } node
        ? StructuredInspectorService.FormatCopyPropertyValue(node.Model)
        : string.Empty;

    public string SelectedRawValueText => _selectedNode is { IsLoadMoreRow: false } node ? node.ValueText : string.Empty;
    public string SelectedPPtrTargetLabel => _selectedNode is { IsLoadMoreRow: false } node ? node.PPtrTargetLabel : string.Empty;
    public string SelectedPPtrIdentity => _selectedNode is { IsLoadMoreRow: false } node ? node.PPtrIdentity : string.Empty;
    public bool HasSelectedPPtrIdentity => !string.IsNullOrWhiteSpace(SelectedPPtrIdentity);
    public bool SelectedIsPPtr => _selectedNode is { IsLoadMoreRow: false, IsPPtr: true };
    public bool CanNavigateSelectedPPtr => _selectedNode is { IsLoadMoreRow: false, IsPPtrNavigable: true };
    public bool CanInspectSelectedPPtrInPlace => InspectReferenceAsync != null && _selectedNode is { IsLoadMoreRow: false, IsPPtrNavigable: true };
    public bool CanEditSelectedNode => _selectedNode is { IsLoadMoreRow: false, IsEditableField: true } && _document.HasSourceFilePath;
    public string SelectedEditContractBadge => _selectedNode?.EditContractBadgeText ?? string.Empty;
    public bool HasSelectedEditContractBadge => !string.IsNullOrWhiteSpace(SelectedEditContractBadge);
    public string SelectedReadOnlyReason => _selectedNode?.ReadOnlyReason ?? string.Empty;
    public bool HasSelectedReadOnlyReason => !CanEditSelectedNode && !string.IsNullOrWhiteSpace(SelectedReadOnlyReason);
    public string SelectedEditableFieldPath => _selectedNode?.EditableFieldPath ?? string.Empty;

    public string EditableValueInput
    {
        get => _editableValueInput;
        set => SetProperty(ref _editableValueInput, value ?? string.Empty);
    }

    public string InlineValidationMessage
    {
        get => _inlineValidationMessage;
        private set
        {
            if (SetProperty(ref _inlineValidationMessage, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasInlineValidationMessage));
            }
        }
    }

    public bool HasInlineValidationMessage => !string.IsNullOrWhiteSpace(_inlineValidationMessage);
    public int InlineStagedEditCount => _inlineEditHistory.ActiveCount;
    public bool HasInlineStagedEdits => _inlineEditHistory.ActiveCount > 0;
    public bool CanUndoInlineEdit => _inlineEditHistory.CanUndo;
    public bool CanRedoInlineEdit => _inlineEditHistory.CanRedo;
    public string InlineStagedSummaryText => InlineStagedEditCount == 0
        ? "No inline edits staged."
        : string.Create(CultureInfo.InvariantCulture, $"{InlineStagedEditCount} inline edit(s) staged (live preview active).");

    public IReadOnlyList<AssetEditCommand> GetInlineStagedCommands() => _inlineEditHistory.GetCoalescedCommands();

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string LastCopiedText
    {
        get => _lastCopiedText;
        private set => SetProperty(ref _lastCopiedText, value);
    }

    public void LoadDocument(StructuredInspectorDocument document)
    {
        _document = document ?? StructuredInspectorDocument.Empty;
        OnPropertyChanged(nameof(Document));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ObjectName));
        OnPropertyChanged(nameof(ClassName));
        OnPropertyChanged(nameof(AssetIdentity));
        OnPropertyChanged(nameof(HasAssetIdentity));
        OnPropertyChanged(nameof(SourceFilePath));
        OnPropertyChanged(nameof(HasSourceFilePath));
        OnPropertyChanged(nameof(SourceFileName));
        OnPropertyChanged(nameof(PayloadSha256));
        OnPropertyChanged(nameof(HasPayloadSha256));
        OnPropertyChanged(nameof(ByteSizeText));
        OnPropertyChanged(nameof(Container));
        OnPropertyChanged(nameof(HasContainer));
        OnPropertyChanged(nameof(UnityVersion));
        OnPropertyChanged(nameof(HasUnityVersion));
        OnPropertyChanged(nameof(HasTruncationNotice));
        OnPropertyChanged(nameof(TruncationNotice));
        OnPropertyChanged(nameof(UsedMetadataFallback));
        OnPropertyChanged(nameof(TotalComponentCount));
        OnPropertyChanged(nameof(HasComponents));
        OnPropertyChanged(nameof(TotalFieldCount));
        OnPropertyChanged(nameof(TotalPPtrCount));
        OnPropertyChanged(nameof(ComponentsBadgeText));
        OnPropertyChanged(nameof(FieldsBadgeText));
        OnPropertyChanged(nameof(PPtrsBadgeText));
        OnPropertyChanged(nameof(SourceOriginText));
        OnPropertyChanged(nameof(HierarchyPath));
        OnPropertyChanged(nameof(HasHierarchyPath));
        OnPropertyChanged(nameof(OwningGameObject));
        OnPropertyChanged(nameof(HasOwningGameObject));
        OnPropertyChanged(nameof(OwningGameObjectLabel));
        OnPropertyChanged(nameof(SiblingComponents));
        OnPropertyChanged(nameof(HasSiblingComponents));
        OnPropertyChanged(nameof(SiblingComponentsHeader));
        OnPropertyChanged(nameof(LinkedMaterials));
        OnPropertyChanged(nameof(HasLinkedMaterials));
        OnPropertyChanged(nameof(OutgoingDependencies));
        OnPropertyChanged(nameof(HasOutgoingDependencies));
        OnPropertyChanged(nameof(OutgoingDependenciesHeader));
        OnPropertyChanged(nameof(IncomingConsumers));
        OnPropertyChanged(nameof(HasIncomingConsumers));
        OnPropertyChanged(nameof(IncomingConsumersHeader));
        OnPropertyChanged(nameof(HasReferenceGraphLinks));
        OnPropertyChanged(nameof(IsDocumentEditable));
        OnPropertyChanged(nameof(EditSupportBadgeText));
        OnPropertyChanged(nameof(EditSupportReason));
        OnPropertyChanged(nameof(HasContractSummary));
        OnPropertyChanged(nameof(ContractSummaryText));
        OnPropertyChanged(nameof(CanNavigateInspectorBack));
        OnPropertyChanged(nameof(CanNavigateInspectorForward));

        CopyIdentityCommand.NotifyCanExecuteChanged();
        ExportJsonCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        OpenWorkbenchCommand.NotifyCanExecuteChanged();
        NavigateInspectorBackCommand.NotifyCanExecuteChanged();
        NavigateInspectorForwardCommand.NotifyCanExecuteChanged();
        InspectOwningGameObjectCommand.NotifyCanExecuteChanged();
        InspectReferenceCommand.NotifyCanExecuteChanged();
        RevealReferenceCommand.NotifyCanExecuteChanged();
        CommitInlineEditsCopyCommand.NotifyCanExecuteChanged();

        ApplyFilter();

        if (_document.IsMultiComponent)
        {
            StatusMessage = $"Inspecting {_document.ObjectName} ({ComponentsBadgeText}, {FieldsBadgeText}, {PPtrsBadgeText}).";
        }
        else
        {
            StatusMessage = $"Inspecting {_document.ObjectName} ({FieldsBadgeText}, {PPtrsBadgeText}).";
        }
    }

    public void SetAllExpanded(bool isExpanded)
    {
        if (_visibleRoots.Count == 0)
        {
            return;
        }

        _suppressExpandNotifications = true;
        try
        {
            var stack = new Stack<StructuredInspectorNodeViewModel>(_visibleRoots.Count);
            for (var i = _visibleRoots.Count - 1; i >= 0; i--)
            {
                stack.Push(_visibleRoots[i]);
            }

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!current.HasChildren)
                {
                    continue;
                }

                current.IsExpanded = isExpanded;
                if (isExpanded)
                {
                    current.EnsureChildrenMaterialized();
                    var children = current.Children;
                    for (var i = children.Count - 1; i >= 0; i--)
                    {
                        stack.Push(children[i]);
                    }
                }
                else if (current.IsChildrenMaterialized)
                {
                    var children = current.Children;
                    for (var i = children.Count - 1; i >= 0; i--)
                    {
                        stack.Push(children[i]);
                    }
                }
            }

            var flat = BuildFlattenedVisibleList(_visibleRoots);
            _visibleFlatNodes.ReplaceAll(flat);
        }
        finally
        {
            _suppressExpandNotifications = false;
        }
    }

    public void LoadMoreChildren(StructuredInspectorNodeViewModel? loadMoreRow)
    {
        if (loadMoreRow is not { IsLoadMoreRow: true, PagingParent: { } parent })
        {
            return;
        }

        int rowIndex = _visibleFlatNodes.IndexOf(loadMoreRow);
        if (rowIndex < 0)
        {
            return;
        }

        var (added, nextLoadMore) = parent.LoadNextPage();

        _visibleFlatNodes.RemoveRange(rowIndex, 1);
        int insertCount = added.Count + (nextLoadMore != null ? 1 : 0);
        if (insertCount > 0)
        {
            var batch = new List<StructuredInspectorNodeViewModel>(insertCount);
            for (var i = 0; i < added.Count; i++)
            {
                batch.Add(added[i]);
            }

            if (nextLoadMore != null)
            {
                batch.Add(nextLoadMore);
            }

            _visibleFlatNodes.InsertRange(rowIndex, batch);
        }

        StatusMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"Loaded {parent.LoadedChildCount:N0} of {parent.Model.Children.Count:N0} items under '{parent.DisplayName}'.");
    }

    public void ClearFilter()
    {
        CancelPendingFilter();
        var changed = false;
        if (!string.IsNullOrEmpty(_searchQuery))
        {
            _searchQuery = string.Empty;
            OnPropertyChanged(nameof(SearchQuery));
            changed = true;
        }

        if (!string.IsNullOrEmpty(_searchQueryInput))
        {
            _searchQueryInput = string.Empty;
            OnPropertyChanged(nameof(SearchQueryInput));
            changed = true;
        }

        if (_onlyPPtrs)
        {
            _onlyPPtrs = false;
            OnPropertyChanged(nameof(OnlyPPtrs));
            changed = true;
        }

        if (_onlyEditableFields)
        {
            _onlyEditableFields = false;
            OnPropertyChanged(nameof(OnlyEditableFields));
            changed = true;
        }

        if (changed)
        {
            ApplyFilter();
            ClearFilterCommand.NotifyCanExecuteChanged();
        }
    }

    public void NavigateInspectorBack()
    {
        if (_navigationBackStack.Count == 0)
        {
            return;
        }

        var previous = _navigationBackStack.Pop();
        if (!ReferenceEquals(_document, StructuredInspectorDocument.Empty))
        {
            _navigationForwardStack.Push(_document);
        }

        LoadDocument(previous);
        StatusMessage = $"Navigated back to {previous.ObjectName} [{previous.ClassName}].";
    }

    public void NavigateInspectorForward()
    {
        if (_navigationForwardStack.Count == 0)
        {
            return;
        }

        var next = _navigationForwardStack.Pop();
        if (!ReferenceEquals(_document, StructuredInspectorDocument.Empty))
        {
            _navigationBackStack.Push(_document);
        }

        LoadDocument(next);
        StatusMessage = $"Navigated forward to {next.ObjectName} [{next.ClassName}].";
    }

    public async Task<bool> InspectReferenceInPlaceAsync(AssetReferenceItem? item)
    {
        if (item == null || !item.IsNavigable || InspectReferenceAsync == null)
        {
            return false;
        }

        _isNavigating = true;
        NotifyNavigationCommandStates();
        try
        {
            var nextDoc = await InspectReferenceAsync(item);
            if (nextDoc == null || ReferenceEquals(nextDoc, StructuredInspectorDocument.Empty))
            {
                StatusMessage = $"Could not materialize '{item.Name}' for in-place inspection.";
                return false;
            }

            if (!ReferenceEquals(_document, StructuredInspectorDocument.Empty))
            {
                _navigationBackStack.Push(_document);
                _navigationForwardStack.Clear();
            }

            LoadDocument(nextDoc);
            StatusMessage = $"Inspected {nextDoc.ObjectName} [{nextDoc.ClassName}] from {item.Relation}.";
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Inspection failed for '{item.Name}': {ex.Message}";
            return false;
        }
        finally
        {
            _isNavigating = false;
            NotifyNavigationCommandStates();
        }
    }

    public async Task<bool> StageSelectedFieldEditAsync()
    {
        var node = _selectedNode;
        if (node == null || !node.IsEditableField)
        {
            InlineValidationMessage = node?.ReadOnlyReason ?? "Select an editable field before staging.";
            StatusMessage = InlineValidationMessage;
            return false;
        }

        if (!_document.HasSourceFilePath || !File.Exists(_document.SourceFilePath))
        {
            InlineValidationMessage = "Source container file is unavailable on disk.";
            StatusMessage = InlineValidationMessage;
            return false;
        }

        long targetPathId = node.OwnerObjectPathId != 0 ? node.OwnerObjectPathId : _document.PathId;
        string targetSfName = !string.IsNullOrWhiteSpace(node.OwnerSerializedFileName)
            ? node.OwnerSerializedFileName
            : _document.SerializedFileName;
        string fieldPath = !string.IsNullOrWhiteSpace(node.EditableFieldPath)
            ? node.EditableFieldPath
            : node.CanonicalFieldPath;
        string valueText = EditableValueInput ?? string.Empty;
        string sourcePath = _document.SourceFilePath;

        _isInlineEditBusy = true;
        NotifyInlineEditStates();
        try
        {
            var (command, validation) = await Task.Run(() => BuildAndValidateInlineFieldCommand(
                sourcePath,
                targetSfName,
                targetPathId,
                fieldPath,
                valueText,
                node.TypeTreeTypeName)).ConfigureAwait(true);

            if (command == null || !validation.IsValid)
            {
                InlineValidationMessage = validation.ToSummaryString();
                StatusMessage = $"Inline edit blocked: {InlineValidationMessage}";
                return false;
            }

            _inlineEditHistory.Stage(command);
            InlineValidationMessage = string.Empty;
            StatusMessage = $"Staged inline edit on '{fieldPath}' ({_inlineEditHistory.ActiveCount} staged).";
            NotifyInlineEditStates();
            await NotifyLivePreviewChangedSafeAsync().ConfigureAwait(true);
            return true;
        }
        catch (Exception ex)
        {
            InlineValidationMessage = ex.Message;
            StatusMessage = $"Inline edit failed: {ex.Message}";
            return false;
        }
        finally
        {
            _isInlineEditBusy = false;
            NotifyInlineEditStates();
        }
    }

    public async Task<bool> UndoInlineEditAsync()
    {
        if (_isInlineEditBusy || _inlineEditHistory.Undo() == null)
        {
            return false;
        }

        InlineValidationMessage = string.Empty;
        NotifyInlineEditStates();
        await NotifyLivePreviewChangedSafeAsync().ConfigureAwait(true);
        StatusMessage = $"Undid inline edit ({InlineStagedEditCount} staged).";
        return true;
    }

    public async Task<bool> RedoInlineEditAsync()
    {
        if (_isInlineEditBusy || _inlineEditHistory.Redo() == null)
        {
            return false;
        }

        InlineValidationMessage = string.Empty;
        NotifyInlineEditStates();
        await NotifyLivePreviewChangedSafeAsync().ConfigureAwait(true);
        StatusMessage = $"Redid inline edit ({InlineStagedEditCount} staged).";
        return true;
    }

    public async Task ClearInlineEditsAsync()
    {
        if (_isInlineEditBusy || (!_inlineEditHistory.CanUndo && !_inlineEditHistory.CanRedo))
        {
            return;
        }

        _inlineEditHistory.Clear();
        InlineValidationMessage = string.Empty;
        NotifyInlineEditStates();
        await NotifyLivePreviewChangedSafeAsync().ConfigureAwait(true);
        StatusMessage = "Cleared inline staged edits.";
    }

    public async Task<EditRoundTripVerificationReport?> CommitInlineEditsToCopyAsync(
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath) || !_document.HasSourceFilePath || !_inlineEditHistory.CanUndo)
        {
            return null;
        }

        string sourcePath = Path.GetFullPath(_document.SourceFilePath);
        string fullOutputPath = Path.GetFullPath(outputPath);
        var commands = _inlineEditHistory.GetCoalescedCommands();

        _isInlineEditBusy = true;
        NotifyInlineEditStates();
        try
        {
            var report = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                EditRoundTripVerifier.WritePatchedContainerCopy(
                    sourcePath,
                    fullOutputPath,
                    commands,
                    bundleCompression: null,
                    registry: AssetEditCapabilityRegistry.Default);

                var expectations = commands
                    .GroupBy(static c => (c.Target.SerializedFileName ?? string.Empty, c.Target.PathId))
                    .Select(static g =>
                    {
                        var last = g.Last();
                        return new EditedObjectExpectation
                        {
                            SerializedFileName = last.Target.SerializedFileName,
                            PathId = last.Target.PathId,
                            ExpectedClassId = last.Target.ClassId,
                            Description = last.Description
                        };
                    })
                    .ToArray();

                return EditRoundTripVerifier.VerifyRoundTrip(sourcePath, fullOutputPath, expectations);
            }, cancellationToken).ConfigureAwait(true);

            StatusMessage = report.Passed
                ? $"Verified Copy written to '{Path.GetFileName(fullOutputPath)}' ({report.TotalObjectsVerified} object(s) verified, {report.UntouchedObjectsVerified} untouched bit-identical)."
                : $"Verified Copy verification failed: {report.ToSummaryString()}";
            return report;
        }
        finally
        {
            _isInlineEditBusy = false;
            NotifyInlineEditStates();
        }
    }

    public string BuildSuggestedExportFileName(string extension)
    {
        var ext = string.IsNullOrWhiteSpace(extension)
            ? ".json"
            : (extension.StartsWith('.') ? extension : "." + extension);

        var rawName = !string.IsNullOrWhiteSpace(_document.ObjectName)
            ? _document.ObjectName
            : _document.ClassName;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = "inspector";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(rawName.Length + 24);
        for (var i = 0; i < rawName.Length; i++)
        {
            var c = rawName[i];
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
        }

        if (_document.PathId != 0)
        {
            sb.Append('_');
            sb.Append(_document.PathId.ToString(CultureInfo.InvariantCulture));
        }

        sb.Append(ext);
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingFilter();
        CopyIdentityCommand.Cancel();
        ExportJsonCommand.Cancel();
        ExportCsvCommand.Cancel();
        OpenWorkbenchCommand.Cancel();
        CopyFieldPathCommand.Cancel();
        CopyFieldValueCommand.Cancel();
        CopyPathAndValueCommand.Cancel();
        NavigateSelectedPPtrCommand.Cancel();
        NavigateNodePPtrCommand.Cancel();
        CopyNodePathCommand.Cancel();
        CopyNodeValueCommand.Cancel();
        CopyNodePathAndValueCommand.Cancel();
        InspectSelectedPPtrInPlaceCommand.Cancel();
        InspectOwningGameObjectCommand.Cancel();
        InspectReferenceCommand.Cancel();
        RevealReferenceCommand.Cancel();
        StageSelectedFieldEditCommand.Cancel();
        UndoInlineEditCommand.Cancel();
        RedoInlineEditCommand.Cancel();
        ClearInlineEditsCommand.Cancel();
        CommitInlineEditsCopyCommand.Cancel();
    }

    private void ApplyFilter()
    {
        CancelPendingFilter();
        var previousSelectedPath = _selectedNode is { IsLoadMoreRow: false } sel ? sel.CanonicalFieldPath : null;
        var isFiltered = !string.IsNullOrWhiteSpace(_searchQuery) || _onlyPPtrs || _onlyEditableFields;

        var filterResult = StructuredInspectorService.FilterTree(
            _document.Roots,
            _searchQuery,
            _onlyPPtrs,
            CancellationToken.None,
            onlyEditable: _onlyEditableFields);

        ApplyFilterResult(filterResult, isFiltered, previousSelectedPath);
    }

    private void ScheduleDebouncedFilter(string query)
    {
        CancelPendingFilter();
        if (_disposed)
        {
            return;
        }

        long generation = Interlocked.Increment(ref _filterGeneration);
        var cts = new CancellationTokenSource();
        _filterCts = cts;
        var rootsSnapshot = _document.Roots;
        bool onlyPPtrs = _onlyPPtrs;
        bool onlyEditable = _onlyEditableFields;
        var previousSelectedPath = _selectedNode is { IsLoadMoreRow: false } sel ? sel.CanonicalFieldPath : null;
        _ = RunDebouncedFilterAsync(rootsSnapshot, query, onlyPPtrs, onlyEditable, previousSelectedPath, generation, cts);
    }

    private async Task RunDebouncedFilterAsync(
        IReadOnlyList<StructuredInspectorNode> rootsSnapshot,
        string query,
        bool onlyPPtrs,
        bool onlyEditable,
        string? previousSelectedPath,
        long generation,
        CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            await Task.Delay(FilterDebounceMilliseconds, ct).ConfigureAwait(false);
            var isFiltered = !string.IsNullOrWhiteSpace(query) || onlyPPtrs || onlyEditable;
            var filterResult = await Task.Run(
                () => StructuredInspectorService.FilterTree(rootsSnapshot, query, onlyPPtrs, ct, onlyEditable: onlyEditable),
                ct).ConfigureAwait(false);

            if (_disposed || generation != Volatile.Read(ref _filterGeneration))
            {
                return;
            }

            await RunOnUiAsync(() =>
            {
                if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                {
                    return;
                }

                _searchQuery = query;
                OnPropertyChanged(nameof(SearchQuery));
                ApplyFilterResult(filterResult, isFiltered, previousSelectedPath);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _filterCts, null, cts), cts))
            {
                cts.Dispose();
            }
        }
    }

    private void ApplyFilterResult(
        StructuredInspectorFilterResult filterResult,
        bool isFiltered,
        string? previousSelectedPath)
    {
        _suppressExpandNotifications = true;
        try
        {
            var wrappedRoots = WrapRootsLazy(filterResult.Roots, autoExpandAll: isFiltered);
            var flat = BuildFlattenedVisibleList(wrappedRoots);

            MatchCount = filterResult.MatchCount;
            VisibleNodeCount = filterResult.VisibleNodeCount;
            VisibleRoots = wrappedRoots;
            _visibleFlatNodes.ReplaceAll(flat);

            StructuredInspectorNodeViewModel? restored = null;
            if (!string.IsNullOrEmpty(previousSelectedPath))
            {
                restored = FindNodeByPathInFlat(flat, previousSelectedPath);
            }

            SelectedNode = restored ?? (wrappedRoots.Count > 0 ? wrappedRoots[0] : null);
        }
        finally
        {
            _suppressExpandNotifications = false;
        }
    }

    private IReadOnlyList<StructuredInspectorNodeViewModel> WrapRootsLazy(
        IReadOnlyList<StructuredInspectorNode> nodes,
        bool autoExpandAll)
    {
        if (nodes.Count == 0)
        {
            return Array.Empty<StructuredInspectorNodeViewModel>();
        }

        var result = new StructuredInspectorNodeViewModel[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var isExpanded = node.Children.Count > 0
                && (autoExpandAll
                    || node.IsComponentHeader
                    || (0 < InitialAutoExpandDepth && node.Children.Count <= InitialAutoExpandMaxChildren));
            result[i] = new StructuredInspectorNodeViewModel(
                node,
                depth: 0,
                isExpanded,
                autoExpandAll,
                OnNodeExpandedChanged);
        }

        return result;
    }

    private void OnNodeExpandedChanged(StructuredInspectorNodeViewModel node, bool isExpanded)
    {
        if (_suppressExpandNotifications || node.IsLoadMoreRow)
        {
            return;
        }

        int index = _visibleFlatNodes.IndexOf(node);
        if (index < 0)
        {
            return;
        }

        if (isExpanded)
        {
            var descendants = new List<StructuredInspectorNodeViewModel>();
            CollectVisibleDescendants(node, descendants);
            if (descendants.Count > 0)
            {
                _visibleFlatNodes.InsertRange(index + 1, descendants);
            }
        }
        else
        {
            int removeCount = 0;
            int scan = index + 1;
            while (scan < _visibleFlatNodes.Count && _visibleFlatNodes[scan].Depth > node.Depth)
            {
                removeCount++;
                scan++;
            }

            if (removeCount > 0)
            {
                _visibleFlatNodes.RemoveRange(index + 1, removeCount);
            }
        }
    }

    private static List<StructuredInspectorNodeViewModel> BuildFlattenedVisibleList(
        IReadOnlyList<StructuredInspectorNodeViewModel> roots)
    {
        var flat = new List<StructuredInspectorNodeViewModel>(roots.Count);
        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            flat.Add(root);
            if (root.IsExpanded && root.HasChildren)
            {
                CollectVisibleDescendants(root, flat);
            }
        }

        return flat;
    }

    private static void CollectVisibleDescendants(
        StructuredInspectorNodeViewModel parent,
        List<StructuredInspectorNodeViewModel> output)
    {
        var stack = new Stack<StructuredInspectorNodeViewModel>();
        parent.EnsureChildrenMaterialized();
        if (parent.LoadMoreRow != null)
        {
            stack.Push(parent.LoadMoreRow);
        }

        var directChildren = parent.Children;
        for (var i = directChildren.Count - 1; i >= 0; i--)
        {
            stack.Push(directChildren[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            output.Add(current);
            if (!current.IsLoadMoreRow && current.IsExpanded && current.HasChildren)
            {
                current.EnsureChildrenMaterialized();
                if (current.LoadMoreRow != null)
                {
                    stack.Push(current.LoadMoreRow);
                }

                var children = current.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }
        }
    }

    private static StructuredInspectorNodeViewModel? FindNodeByPathInFlat(
        IReadOnlyList<StructuredInspectorNodeViewModel> flat,
        string path)
    {
        for (var i = 0; i < flat.Count; i++)
        {
            var current = flat[i];
            if (!current.IsLoadMoreRow && string.Equals(current.CanonicalFieldPath, path, StringComparison.Ordinal))
            {
                return current;
            }
        }

        return null;
    }

    private void CancelPendingFilter()
    {
        Interlocked.Increment(ref _filterGeneration);
        var prev = Interlocked.Exchange(ref _filterCts, null);
        if (prev != null)
        {
            try
            {
                prev.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                prev.Dispose();
            }
        }
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_uiContext == null || SynchronizationContext.Current == _uiContext)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiContext.Post(_ =>
        {
            try
            {
                action();
                tcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, null);
        return tcs.Task;
    }

    private void NotifySelectedNodePropertiesChanged()
    {
        OnPropertyChanged(nameof(HasSelectedNode));
        OnPropertyChanged(nameof(HasNoSelectedNode));
        OnPropertyChanged(nameof(SelectedFieldPath));
        OnPropertyChanged(nameof(SelectedTypeName));
        OnPropertyChanged(nameof(SelectedValueText));
        OnPropertyChanged(nameof(SelectedRawValueText));
        OnPropertyChanged(nameof(SelectedPPtrTargetLabel));
        OnPropertyChanged(nameof(SelectedPPtrIdentity));
        OnPropertyChanged(nameof(HasSelectedPPtrIdentity));
        OnPropertyChanged(nameof(SelectedIsPPtr));
        OnPropertyChanged(nameof(CanNavigateSelectedPPtr));
        OnPropertyChanged(nameof(CanInspectSelectedPPtrInPlace));
        OnPropertyChanged(nameof(CanEditSelectedNode));
        OnPropertyChanged(nameof(SelectedEditContractBadge));
        OnPropertyChanged(nameof(HasSelectedEditContractBadge));
        OnPropertyChanged(nameof(SelectedReadOnlyReason));
        OnPropertyChanged(nameof(HasSelectedReadOnlyReason));
        OnPropertyChanged(nameof(SelectedEditableFieldPath));

        EditableValueInput = _selectedNode?.IsEditableField == true
            ? _selectedNode.EditValueText
            : string.Empty;
        InlineValidationMessage = string.Empty;

        CopyFieldPathCommand.NotifyCanExecuteChanged();
        CopyFieldValueCommand.NotifyCanExecuteChanged();
        CopyPathAndValueCommand.NotifyCanExecuteChanged();
        NavigateSelectedPPtrCommand.NotifyCanExecuteChanged();
        InspectSelectedPPtrInPlaceCommand.NotifyCanExecuteChanged();
        StageSelectedFieldEditCommand.NotifyCanExecuteChanged();
    }

    private void NotifyNavigationCommandStates()
    {
        OnPropertyChanged(nameof(CanNavigateInspectorBack));
        OnPropertyChanged(nameof(CanNavigateInspectorForward));
        NavigateInspectorBackCommand.NotifyCanExecuteChanged();
        NavigateInspectorForwardCommand.NotifyCanExecuteChanged();
        InspectOwningGameObjectCommand.NotifyCanExecuteChanged();
        InspectReferenceCommand.NotifyCanExecuteChanged();
        RevealReferenceCommand.NotifyCanExecuteChanged();
        InspectSelectedPPtrInPlaceCommand.NotifyCanExecuteChanged();
    }

    private void NotifyInlineEditStates()
    {
        OnPropertyChanged(nameof(InlineStagedEditCount));
        OnPropertyChanged(nameof(HasInlineStagedEdits));
        OnPropertyChanged(nameof(CanUndoInlineEdit));
        OnPropertyChanged(nameof(CanRedoInlineEdit));
        OnPropertyChanged(nameof(InlineStagedSummaryText));
        StageSelectedFieldEditCommand.NotifyCanExecuteChanged();
        UndoInlineEditCommand.NotifyCanExecuteChanged();
        RedoInlineEditCommand.NotifyCanExecuteChanged();
        ClearInlineEditsCommand.NotifyCanExecuteChanged();
        CommitInlineEditsCopyCommand.NotifyCanExecuteChanged();
    }

    private async Task NotifyLivePreviewChangedSafeAsync()
    {
        if (LivePreviewChangedAsync == null)
        {
            return;
        }

        try
        {
            await LivePreviewChangedAsync(_inlineEditHistory.GetCoalescedCommands()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Live preview update error: {ex.Message}";
        }
    }

    private async Task RevealReferenceAsync(AssetReferenceItem? item)
    {
        if (item == null || !item.IsNavigable)
        {
            return;
        }

        if (RevealReferenceInMainWindowAsync != null)
        {
            await RevealReferenceInMainWindowAsync(item).ConfigureAwait(true);
            StatusMessage = $"Revealed '{item.Name}' in main window.";
            return;
        }

        if (NavigateToPPtrAsync != null)
        {
            var syntheticNode = new StructuredInspectorNode
            {
                DisplayName = item.Relation,
                CanonicalFieldPath = item.Relation,
                TypeName = "PPtr",
                IsPPtr = true,
                PPtrPathId = item.PathId,
                PPtrTargetName = item.Name,
                PPtrTargetLabel = item.Name,
                PPtrTargetFileName = item.SerializedFileName,
                PPtrTargetUniqueId = item.AssetUniqueId,
                PPtrTargetType = item.AssetType
            };
            await NavigateToPPtrAsync(syntheticNode).ConfigureAwait(true);
        }
    }

    private async Task CommitInlineEditsCopyAsync()
    {
        if (PickSaveFileAsync == null || !_document.HasSourceFilePath || !_inlineEditHistory.CanUndo)
        {
            return;
        }

        string ext = Path.GetExtension(_document.SourceFilePath);
        string suggested = Path.GetFileNameWithoutExtension(_document.SourceFilePath) + "_edited" + ext;
        string? outputPath = await PickSaveFileAsync(
            "Save Verified Edited Copy",
            suggested,
            "Unity Container Files",
            string.IsNullOrEmpty(ext) ? "*" : "*" + ext).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        try
        {
            await CommitInlineEditsToCopyAsync(outputPath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            InlineValidationMessage = ex.Message;
            StatusMessage = $"Commit failed: {ex.Message}";
            if (ShowErrorAsync != null)
            {
                await ShowErrorAsync("Verified Copy Commit Failed", ex.Message).ConfigureAwait(true);
            }
        }
    }

    private static (AssetEditCommand? Command, AssetEditValidationResult Validation) BuildAndValidateInlineFieldCommand(
        string containerPath,
        string serializedFileName,
        long pathId,
        string fieldPath,
        string valueText,
        string? expectedTypeName)
    {
        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(containerPath);
        using var isolated = new AssetsManager
        {
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false,
            ReportInputFailures = true,
            InstanceLogger = new DummyLogger(),
            LazyLoading = false
        };
        isolated.LoadFiles(containerPath);

        var sf = isolated.assetsFileList.FirstOrDefault(f =>
            string.Equals(f.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
            ?? (isolated.assetsFileList.Count == 1 ? isolated.assetsFileList[0] : null);
        if (sf == null)
        {
            return (null, new AssetEditValidationResult(
                isValid: false,
                supportLevel: EditSupportLevel.ReadOnly,
                issues: new[] { new AssetEditValidationIssue("SERIALIZED_FILE_NOT_FOUND", AssetEditValidationSeverity.Error, $"SerializedFile '{serializedFileName}' was not found in container.", fieldPath) },
                capabilityAssessment: null));
        }

        if (!sf.TryGetObject(pathId, out var obj) || obj == null)
        {
            return (null, new AssetEditValidationResult(
                isValid: false,
                supportLevel: EditSupportLevel.ReadOnly,
                issues: new[] { new AssetEditValidationIssue("OBJECT_NOT_FOUND", AssetEditValidationSeverity.Error, $"Object PathID {pathId} was not found in '{sf.fileName}'.", fieldPath) },
                capabilityAssessment: null));
        }

        var patch = new GenericSerializedFieldPatch(fieldPath, valueText, expectedTypeName);
        var command = AssetEditCommand.CreateGenericSerializedField(obj, new[] { patch }, containerFilePath: containerPath);
        var validation = command.Validate(
            obj,
            sf,
            AssetEditCapabilityRegistry.Default,
            probe.CompressionKind,
            probe.StorageKind);
        return (validation.IsValid ? command : null, validation);
    }

    private async Task CopyIdentityAsync()
    {
        var text = StructuredInspectorService.FormatCopyIdentity(_document);
        await CopyPayloadAsync(text, "asset identity");
    }

    private async Task OpenWorkbenchForDocumentAsync()
    {
        if (OpenWorkbenchAsync == null || !_document.HasSourceFilePath)
        {
            StatusMessage = "The source file for this inspector document is unavailable.";
            return;
        }

        await OpenWorkbenchAsync();
    }

    private async Task CopyNodePathAsync(StructuredInspectorNodeViewModel? node)
    {
        if (node == null)
        {
            return;
        }

        var text = StructuredInspectorService.FormatCopyPropertyPath(node.Model);
        await CopyPayloadAsync(text, "field path");
    }

    private async Task CopyNodeValueAsync(StructuredInspectorNodeViewModel? node)
    {
        if (node == null)
        {
            return;
        }

        var text = StructuredInspectorService.FormatCopyPropertyValue(node.Model);
        await CopyPayloadAsync(text, "field value");
    }

    private async Task CopyNodePathAndValueAsync(StructuredInspectorNodeViewModel? node)
    {
        if (node == null)
        {
            return;
        }

        var text = StructuredInspectorService.FormatCopyPathAndValue(node.Model);
        await CopyPayloadAsync(text, "field path and value");
    }

    private async Task CopyPayloadAsync(string payload, string label)
    {
        if (string.IsNullOrEmpty(payload))
        {
            StatusMessage = $"Nothing to copy for {label}.";
            return;
        }

        LastCopiedText = payload;
        if (CopyTextAsync != null)
        {
            var copied = await CopyTextAsync(payload);
            StatusMessage = copied
                ? $"Copied {label} to clipboard."
                : $"Clipboard unavailable; prepared {label}.";
        }
        else
        {
            StatusMessage = $"Prepared {label}.";
        }
    }

    private async Task NavigateNodePPtrAsync(StructuredInspectorNodeViewModel? node)
    {
        if (node == null || !node.IsPPtrNavigable)
        {
            return;
        }

        if (NavigateToPPtrAsync == null)
        {
            StatusMessage = $"Navigation callback not available for {node.PPtrTargetLabel}.";
            return;
        }

        try
        {
            await NavigateToPPtrAsync(node.Model);
            StatusMessage = $"Navigated to {node.PPtrTargetLabel} ({node.PPtrIdentity}).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Navigation failed: {ex.Message}";
            if (ShowErrorAsync != null)
            {
                await ShowErrorAsync("PPtr Navigation Error", ex.Message);
            }
        }
    }

    private async Task ExportJsonAsync()
    {
        if (PickSaveFileAsync == null)
        {
            StatusMessage = "Export JSON requires a file picker.";
            return;
        }

        var path = await PickSaveFileAsync(
            "Export Structured Inspector JSON",
            BuildSuggestedExportFileName(".json"),
            "JSON Files",
            "*.json");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var content = StructuredInspectorService.ExportJson(_document);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            StatusMessage = $"Exported JSON to {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"JSON export failed: {ex.Message}";
            if (ShowErrorAsync != null)
            {
                await ShowErrorAsync("JSON Export Failed", ex.Message);
            }
        }
    }

    private async Task ExportCsvAsync()
    {
        if (PickSaveFileAsync == null)
        {
            StatusMessage = "Export CSV requires a file picker.";
            return;
        }

        var path = await PickSaveFileAsync(
            "Export Structured Inspector CSV Table",
            BuildSuggestedExportFileName(".csv"),
            "CSV Files",
            "*.csv");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var content = StructuredInspectorService.ExportFlatCsv(_document);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            StatusMessage = $"Exported CSV table to {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"CSV export failed: {ex.Message}";
            if (ShowErrorAsync != null)
            {
                await ShowErrorAsync("CSV Export Failed", ex.Message);
            }
        }
    }

    private static string FormatByteSize(long byteSize)
    {
        if (byteSize < 0)
        {
            return "0 B";
        }

        if (byteSize < 1024)
        {
            return $"{byteSize.ToString("N0", CultureInfo.InvariantCulture)} B";
        }

        if (byteSize < 1024 * 1024)
        {
            return $"{(byteSize / 1024.0).ToString("0.##", CultureInfo.InvariantCulture)} KB ({byteSize.ToString("N0", CultureInfo.InvariantCulture)} B)";
        }

        return $"{(byteSize / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture)} MB ({byteSize.ToString("N0", CultureInfo.InvariantCulture)} B)";
    }
}

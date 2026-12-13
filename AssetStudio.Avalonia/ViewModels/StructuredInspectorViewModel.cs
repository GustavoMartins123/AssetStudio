#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class StructuredInspectorNodeViewModel : ViewModelBase
{
    private const int MaxTreeValuePreviewLength = 140;

    private bool _isExpanded;

    public StructuredInspectorNodeViewModel(
        StructuredInspectorNode model,
        IReadOnlyList<StructuredInspectorNodeViewModel> children,
        bool isExpanded)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Children = children ?? Array.Empty<StructuredInspectorNodeViewModel>();
        _isExpanded = isExpanded;
        TreeValuePreview = BuildTreeValuePreview(model);
    }

    public StructuredInspectorNode Model { get; }
    public IReadOnlyList<StructuredInspectorNodeViewModel> Children { get; }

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

    public bool HasTypeName => !string.IsNullOrWhiteSpace(TypeName);
    public bool HasValuePreview => !IsPPtr && !string.IsNullOrEmpty(TreeValuePreview);
    public bool HasChildren => Children.Count > 0;

    public string PPtrJumpButtonText => IsPPtrNavigable
        ? $"Jump → {PPtrTargetLabel}"
        : PPtrTargetLabel;

    public string PPtrJumpTooltip => IsPPtrNavigable
        ? $"Navigate to {PPtrTargetLabel} ({PPtrIdentity})"
        : PPtrTargetLabel;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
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

    private StructuredInspectorDocument _document = StructuredInspectorDocument.Empty;
    private IReadOnlyList<StructuredInspectorNodeViewModel> _visibleRoots = Array.Empty<StructuredInspectorNodeViewModel>();
    private StructuredInspectorNodeViewModel? _selectedNode;
    private string _searchQuery = string.Empty;
    private bool _onlyPPtrs;
    private int _matchCount;
    private int _visibleNodeCount;
    private string _statusMessage = string.Empty;
    private string _lastCopiedText = string.Empty;
    private bool _disposed;

    public StructuredInspectorViewModel(
        StructuredInspectorDocument? document = null,
        Func<StructuredInspectorNode, Task>? navigateToPPtrAsync = null,
        Func<string, Task<bool>>? copyTextAsync = null,
        Func<string, string, string, string, Task<string?>>? pickSaveFileAsync = null,
        Func<Task>? openWorkbenchAsync = null)
    {
        NavigateToPPtrAsync = navigateToPPtrAsync;
        CopyTextAsync = copyTextAsync;
        PickSaveFileAsync = pickSaveFileAsync;
        OpenWorkbenchAsync = openWorkbenchAsync;

        CopyIdentityCommand = new AsyncRelayCommand(CopyIdentityAsync, () => !string.IsNullOrEmpty(StructuredInspectorService.FormatCopyIdentity(_document)));
        ExportJsonCommand = new AsyncRelayCommand(ExportJsonAsync, () => _document != null);
        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync, () => _document != null);
        OpenWorkbenchCommand = new AsyncRelayCommand(
            OpenWorkbenchForDocumentAsync,
            () => OpenWorkbenchAsync != null && _document.HasSourceFilePath);
        ExpandAllCommand = new RelayCommand(() => SetAllExpanded(true), () => _visibleRoots.Count > 0);
        CollapseAllCommand = new RelayCommand(() => SetAllExpanded(false), () => _visibleRoots.Count > 0);
        ClearFilterCommand = new RelayCommand(ClearFilter, () => !string.IsNullOrEmpty(_searchQuery) || _onlyPPtrs);

        CopyFieldPathCommand = new AsyncRelayCommand(() => CopyNodePathAsync(_selectedNode), () => _selectedNode != null);
        CopyFieldValueCommand = new AsyncRelayCommand(() => CopyNodeValueAsync(_selectedNode), () => _selectedNode != null);
        CopyPathAndValueCommand = new AsyncRelayCommand(() => CopyNodePathAndValueAsync(_selectedNode), () => _selectedNode != null);
        NavigateSelectedPPtrCommand = new AsyncRelayCommand(() => NavigateNodePPtrAsync(_selectedNode), () => _selectedNode?.IsPPtrNavigable == true);

        NavigateNodePPtrCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(NavigateNodePPtrAsync, node => node?.IsPPtrNavigable == true);
        CopyNodePathCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(CopyNodePathAsync, node => node != null);
        CopyNodeValueCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(CopyNodeValueAsync, node => node != null);
        CopyNodePathAndValueCommand = new AsyncRelayCommand<StructuredInspectorNodeViewModel>(CopyNodePathAndValueAsync, node => node != null);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

        LoadDocument(document ?? StructuredInspectorDocument.Empty);
    }

    public event Action? RequestClose;

    public Func<StructuredInspectorNode, Task>? NavigateToPPtrAsync { get; set; }
    public Func<string, Task<bool>>? CopyTextAsync { get; set; }
    public Func<string, string, string, string, Task<string?>>? PickSaveFileAsync { get; set; }
    public Func<string, string, Task>? ShowErrorAsync { get; set; }
    public Func<Task>? OpenWorkbenchAsync { get; set; }

    public AsyncRelayCommand CopyIdentityCommand { get; }
    public AsyncRelayCommand ExportJsonCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public AsyncRelayCommand OpenWorkbenchCommand { get; }
    public RelayCommand ExpandAllCommand { get; }
    public RelayCommand CollapseAllCommand { get; }
    public RelayCommand ClearFilterCommand { get; }
    public AsyncRelayCommand CopyFieldPathCommand { get; }
    public AsyncRelayCommand CopyFieldValueCommand { get; }
    public AsyncRelayCommand CopyPathAndValueCommand { get; }
    public AsyncRelayCommand NavigateSelectedPPtrCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> NavigateNodePPtrCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> CopyNodePathCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> CopyNodeValueCommand { get; }
    public AsyncRelayCommand<StructuredInspectorNodeViewModel> CopyNodePathAndValueCommand { get; }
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

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _searchQuery, normalized))
            {
                return;
            }

            ApplyFilter();
            ClearFilterCommand.NotifyCanExecuteChanged();
        }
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

            ApplyFilter();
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
            var isFiltered = !string.IsNullOrWhiteSpace(_searchQuery) || _onlyPPtrs;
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

    public bool HasSelectedNode => _selectedNode != null;
    public bool HasNoSelectedNode => _selectedNode == null;

    public string SelectedFieldPath => _selectedNode != null
        ? StructuredInspectorService.FormatCopyPropertyPath(_selectedNode.Model)
        : string.Empty;

    public string SelectedTypeName => _selectedNode?.TypeName ?? string.Empty;

    public string SelectedValueText => _selectedNode != null
        ? StructuredInspectorService.FormatCopyPropertyValue(_selectedNode.Model)
        : string.Empty;

    public string SelectedRawValueText => _selectedNode?.ValueText ?? string.Empty;
    public string SelectedPPtrTargetLabel => _selectedNode?.PPtrTargetLabel ?? string.Empty;
    public string SelectedPPtrIdentity => _selectedNode?.PPtrIdentity ?? string.Empty;
    public bool HasSelectedPPtrIdentity => !string.IsNullOrWhiteSpace(SelectedPPtrIdentity);
    public bool SelectedIsPPtr => _selectedNode?.IsPPtr == true;
    public bool CanNavigateSelectedPPtr => _selectedNode?.IsPPtrNavigable == true;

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

        CopyIdentityCommand.NotifyCanExecuteChanged();
        ExportJsonCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        OpenWorkbenchCommand.NotifyCanExecuteChanged();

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
        var stack = new Stack<StructuredInspectorNodeViewModel>(_visibleRoots.Count);
        for (var i = _visibleRoots.Count - 1; i >= 0; i--)
        {
            stack.Push(_visibleRoots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.HasChildren)
            {
                current.IsExpanded = isExpanded;
                for (var i = current.Children.Count - 1; i >= 0; i--)
                {
                    stack.Push(current.Children[i]);
                }
            }
        }
    }

    public void ClearFilter()
    {
        var changed = false;
        if (!string.IsNullOrEmpty(_searchQuery))
        {
            _searchQuery = string.Empty;
            OnPropertyChanged(nameof(SearchQuery));
            changed = true;
        }

        if (_onlyPPtrs)
        {
            _onlyPPtrs = false;
            OnPropertyChanged(nameof(OnlyPPtrs));
            changed = true;
        }

        if (changed)
        {
            ApplyFilter();
            ClearFilterCommand.NotifyCanExecuteChanged();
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
    }

    private void ApplyFilter()
    {
        var previousSelectedPath = _selectedNode?.CanonicalFieldPath;
        var isFiltered = !string.IsNullOrWhiteSpace(_searchQuery) || _onlyPPtrs;

        var filterResult = StructuredInspectorService.FilterTree(
            _document.Roots,
            _searchQuery,
            _onlyPPtrs,
            CancellationToken.None);

        var wrappedRoots = WrapNodes(filterResult.Roots, depth: 0, autoExpandAll: isFiltered);
        MatchCount = filterResult.MatchCount;
        VisibleNodeCount = filterResult.VisibleNodeCount;
        VisibleRoots = wrappedRoots;

        StructuredInspectorNodeViewModel? restored = null;
        if (!string.IsNullOrEmpty(previousSelectedPath))
        {
            restored = FindNodeByPath(wrappedRoots, previousSelectedPath);
        }

        SelectedNode = restored ?? (wrappedRoots.Count > 0 ? wrappedRoots[0] : null);
    }

    private static IReadOnlyList<StructuredInspectorNodeViewModel> WrapNodes(
        IReadOnlyList<StructuredInspectorNode> nodes,
        int depth,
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
            var children = WrapNodes(node.Children, depth + 1, autoExpandAll);
            var isExpanded = children.Count > 0
                && (autoExpandAll
                    || node.IsComponentHeader
                    || (depth < InitialAutoExpandDepth && children.Count <= InitialAutoExpandMaxChildren));
            result[i] = new StructuredInspectorNodeViewModel(node, children, isExpanded);
        }

        return result;
    }

    private static StructuredInspectorNodeViewModel? FindNodeByPath(
        IReadOnlyList<StructuredInspectorNodeViewModel> roots,
        string path)
    {
        var stack = new Stack<StructuredInspectorNodeViewModel>(roots.Count);
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current.CanonicalFieldPath, path, StringComparison.Ordinal))
            {
                return current;
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return null;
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

        CopyFieldPathCommand.NotifyCanExecuteChanged();
        CopyFieldValueCommand.NotifyCanExecuteChanged();
        CopyPathAndValueCommand.NotifyCanExecuteChanged();
        NavigateSelectedPPtrCommand.NotifyCanExecuteChanged();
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

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.ViewModels;

public enum WorkspaceTabSwitchReason
{
    Activated = 0,
    Opened = 1,
    Closed = 2,
    Duplicated = 3,
    Reopened = 4,
    Loaded = 5,
    Restored = 6,
    Reset = 7
}

public sealed class WorkspaceTabSwitchEventArgs : EventArgs
{
    public WorkspaceTabSwitchEventArgs(
        WorkspaceTabItemViewModel? previousTab,
        WorkspaceTabItemViewModel? currentTab,
        WorkspaceTabSwitchReason reason)
    {
        PreviousTab = previousTab;
        CurrentTab = currentTab;
        Reason = reason;
    }

    public WorkspaceTabItemViewModel? PreviousTab { get; }
    public WorkspaceTabItemViewModel? CurrentTab { get; }
    public WorkspaceTabSwitchReason Reason { get; }
}

public sealed class WorkspaceTabItemViewModel : ViewModelBase
{
    private readonly WorkspaceTabsViewModel _owner;
    private WorkspaceTabContentKind _contentKind;
    private string _title;
    private string _subtitle;
    private string _assetUniqueId;
    private long _pathId;
    private string _assetType;
    private int _assetTypeId;
    private string _serializedFileName;
    private WorkspaceTabScene3DState? _scene3DState;
    private string _hierarchyNodeName;
    private long _hierarchyNodePathId;
    private string _hierarchySceneFileName;
    private string _hierarchyViewMode;
    private WorkspaceRightTab _activeRightTab;
    private WorkspaceLeftTab _activeLeftTab;
    private string _searchQuery;
    private bool _isPinned;
    private bool _isActive;
    private DateTime _lastActivatedUtc;

    private List<WorkspaceTabHistoryEntry>? _backHistory;
    private List<WorkspaceTabHistoryEntry>? _forwardHistory;

    private RelayCommand? _activateCommand;
    private RelayCommand? _closeCommand;
    private RelayCommand? _togglePinCommand;
    private RelayCommand? _duplicateCommand;
    private RelayCommand? _closeOthersCommand;
    private RelayCommand? _closeToRightCommand;

    internal WorkspaceTabItemViewModel(WorkspaceTabsViewModel owner, WorkspaceTabContext context)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        ArgumentNullException.ThrowIfNull(context);

        var normalized = context.Normalize();
        TabId = normalized.TabId;
        _contentKind = normalized.ContentKind;
        _title = normalized.Title;
        _subtitle = normalized.Subtitle;
        _assetUniqueId = normalized.AssetUniqueId;
        _pathId = normalized.PathId;
        _assetType = normalized.AssetType;
        _assetTypeId = normalized.AssetTypeId;
        _serializedFileName = normalized.SerializedFileName;
        _scene3DState = normalized.Scene3DState?.Clone();
        _hierarchyNodeName = normalized.HierarchyNodeName;
        _hierarchyNodePathId = normalized.HierarchyNodePathId;
        _hierarchySceneFileName = normalized.HierarchySceneFileName;
        _hierarchyViewMode = normalized.HierarchyViewMode;
        _activeRightTab = normalized.ActiveRightTab;
        _activeLeftTab = normalized.ActiveLeftTab;
        _searchQuery = normalized.SearchQuery;
        _isPinned = normalized.IsPinned;
        _isActive = normalized.IsActive;
        OpenedUtc = normalized.OpenedUtc;
        _lastActivatedUtc = normalized.LastActivatedUtc;

        if (normalized.BackHistory.Count > 0)
        {
            _backHistory = normalized.BackHistory;
        }

        if (normalized.ForwardHistory.Count > 0)
        {
            _forwardHistory = normalized.ForwardHistory;
        }
    }

    public string TabId { get; }

    public DateTime OpenedUtc { get; }

    public DateTime LastActivatedUtc
    {
        get => _lastActivatedUtc;
        internal set => SetProperty(ref _lastActivatedUtc, value);
    }

    public string Title
    {
        get => _title;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _title, clean))
            {
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(TooltipText));
                OnPropertyChanged(nameof(AutomationName));
                OnPropertyChanged(nameof(CloseButtonAutomationName));
            }
        }
    }

    public WorkspaceTabContentKind ContentKind
    {
        get => _contentKind;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : WorkspaceTabContentKind.Empty;
            var previousKey = GetLookupAssetKey();
            if (SetProperty(ref _contentKind, normalized))
            {
                OnPropertyChanged(nameof(HasAsset));
                OnPropertyChanged(nameof(HasScene3D));
                OnPropertyChanged(nameof(HasSceneHierarchyNode));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(TooltipText));
                OnPropertyChanged(nameof(AutomationName));
                OnPropertyChanged(nameof(CloseButtonAutomationName));
                _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
            }
        }
    }

    public WorkspaceTabScene3DState? Scene3DState
    {
        get => _scene3DState;
        set
        {
            var normalized = value?.Normalize();
            if (normalized != null && !normalized.HasIdentity)
            {
                normalized = null;
            }

            if (SetProperty(ref _scene3DState, normalized))
            {
                OnPropertyChanged(nameof(HasScene3D));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(TooltipText));
                OnPropertyChanged(nameof(AutomationName));
                OnPropertyChanged(nameof(CloseButtonAutomationName));
            }
        }
    }

    public string HierarchyNodeName
    {
        get => _hierarchyNodeName;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _hierarchyNodeName, clean))
            {
                OnPropertyChanged(nameof(HasSceneHierarchyNode));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public long HierarchyNodePathId
    {
        get => _hierarchyNodePathId;
        set
        {
            if (SetProperty(ref _hierarchyNodePathId, value))
            {
                OnPropertyChanged(nameof(HasSceneHierarchyNode));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public string HierarchySceneFileName
    {
        get => _hierarchySceneFileName;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _hierarchySceneFileName, clean))
            {
                OnPropertyChanged(nameof(HasSceneHierarchyNode));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public string HierarchyViewMode
    {
        get => _hierarchyViewMode;
        set => SetProperty(ref _hierarchyViewMode, (value ?? string.Empty).Trim());
    }

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_title))
            {
                return _title;
            }

            if (_contentKind == WorkspaceTabContentKind.Scene3D && _scene3DState != null)
            {
                if (!string.IsNullOrWhiteSpace(_scene3DState.SceneTitle))
                {
                    return _scene3DState.SceneTitle;
                }

                if (!string.IsNullOrWhiteSpace(_scene3DState.TargetNodeName))
                {
                    return _scene3DState.TargetNodeName;
                }
            }

            if (_contentKind == WorkspaceTabContentKind.SceneHierarchyNode
                && !string.IsNullOrWhiteSpace(_hierarchyNodeName))
            {
                return _hierarchyNodeName;
            }

            return _owner.GetLocalizedString("WorkspaceTabs.NewTab");
        }
    }

    public string Subtitle
    {
        get => _subtitle;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _subtitle, clean))
            {
                OnPropertyChanged(nameof(HasSubtitle));
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(_subtitle);

    public string AssetUniqueId
    {
        get => _assetUniqueId;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            var previousKey = GetLookupAssetKey();
            if (SetProperty(ref _assetUniqueId, clean))
            {
                OnPropertyChanged(nameof(HasAsset));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(TooltipText));
                _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
            }
        }
    }

    public long PathId
    {
        get => _pathId;
        set
        {
            var previousKey = GetLookupAssetKey();
            if (SetProperty(ref _pathId, value))
            {
                OnPropertyChanged(nameof(HasAsset));
                OnPropertyChanged(nameof(HasContent));
                OnPropertyChanged(nameof(TooltipText));
                _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
            }
        }
    }

    public string AssetType
    {
        get => _assetType;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _assetType, clean))
            {
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public int AssetTypeId
    {
        get => _assetTypeId;
        set => SetProperty(ref _assetTypeId, value);
    }

    public string SerializedFileName
    {
        get => _serializedFileName;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            var previousKey = GetLookupAssetKey();
            if (SetProperty(ref _serializedFileName, clean))
            {
                OnPropertyChanged(nameof(TooltipText));
                _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
            }
        }
    }

    public bool HasAsset =>
        (_contentKind == WorkspaceTabContentKind.Asset || _contentKind == WorkspaceTabContentKind.Empty)
        && (!string.IsNullOrWhiteSpace(_assetUniqueId) || _pathId != 0);

    public bool HasScene3D =>
        _contentKind == WorkspaceTabContentKind.Scene3D && _scene3DState is { HasIdentity: true };

    public bool HasSceneHierarchyNode =>
        _contentKind == WorkspaceTabContentKind.SceneHierarchyNode
        && (!string.IsNullOrWhiteSpace(_hierarchyNodeName)
            || _hierarchyNodePathId != 0
            || !string.IsNullOrWhiteSpace(_hierarchySceneFileName));

    public bool HasContent => HasAsset || HasScene3D || HasSceneHierarchyNode;

    public WorkspaceRightTab ActiveRightTab
    {
        get => _activeRightTab;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : WorkspaceRightTab.Preview;
            if (SetProperty(ref _activeRightTab, normalized))
            {
                OnPropertyChanged(nameof(TooltipText));
            }
        }
    }

    public WorkspaceLeftTab ActiveLeftTab
    {
        get => _activeLeftTab;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : WorkspaceLeftTab.AssetList;
            SetProperty(ref _activeLeftTab, normalized);
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set => SetProperty(ref _searchQuery, value ?? string.Empty);
    }

    public bool IsPinned
    {
        get => _isPinned;
        internal set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(CanClose));
                OnPropertyChanged(nameof(PinActionLabel));
                OnPropertyChanged(nameof(TooltipText));
                OnPropertyChanged(nameof(AutomationName));
                _closeCommand?.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        internal set => SetProperty(ref _isActive, value);
    }

    public bool CanClose => !_isPinned && _owner.TabCount > 1;

    public IReadOnlyList<WorkspaceTabHistoryEntry> BackHistory =>
        _backHistory ?? (IReadOnlyList<WorkspaceTabHistoryEntry>)Array.Empty<WorkspaceTabHistoryEntry>();

    public IReadOnlyList<WorkspaceTabHistoryEntry> ForwardHistory =>
        _forwardHistory ?? (IReadOnlyList<WorkspaceTabHistoryEntry>)Array.Empty<WorkspaceTabHistoryEntry>();

    public int BackHistoryCount => _backHistory?.Count ?? 0;

    public int ForwardHistoryCount => _forwardHistory?.Count ?? 0;

    public bool CanNavigateBack => BackHistoryCount > 0;

    public bool CanNavigateForward => ForwardHistoryCount > 0;

    public string PinActionLabel => _isPinned
        ? _owner.GetLocalizedString("WorkspaceTabs.UnpinTab")
        : _owner.GetLocalizedString("WorkspaceTabs.PinTab");

    public string PinStatusLabel => _owner.GetLocalizedString("WorkspaceTabs.PinnedBadge");

    public string DuplicateActionLabel => _owner.GetLocalizedString("WorkspaceTabs.DuplicateTab");

    public string CloseActionLabel => _owner.GetLocalizedString("WorkspaceTabs.CloseTab");

    public string CloseOthersActionLabel => _owner.GetLocalizedString("WorkspaceTabs.CloseOtherTabs");

    public string CloseToRightActionLabel => _owner.GetLocalizedString("WorkspaceTabs.CloseTabsToRight");

    public string AutomationName => _isPinned
        ? $"{DisplayTitle} ({PinStatusLabel})"
        : DisplayTitle;

    public string CloseButtonAutomationName =>
        $"{_owner.GetLocalizedString("A11y.CloseWorkspaceTabButton")}: {DisplayTitle}";

    public string TooltipText
    {
        get
        {
            var sb = new StringBuilder(64);
            sb.Append(DisplayTitle);
            if (_contentKind == WorkspaceTabContentKind.Scene3D && _scene3DState != null)
            {
                if (!string.IsNullOrWhiteSpace(_subtitle))
                {
                    sb.Append('\n').Append(_subtitle);
                }
                else
                {
                    sb.Append("\nScene 3D");
                }

                if (!string.IsNullOrWhiteSpace(_scene3DState.SceneSerializedFileName))
                {
                    sb.Append(" • ").Append(_scene3DState.SceneSerializedFileName);
                }

                if (!_scene3DState.EntireScene && _scene3DState.TargetNodePathId != 0)
                {
                    sb.Append("\nPathID: ").Append(_scene3DState.TargetNodePathId.ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (_contentKind == WorkspaceTabContentKind.SceneHierarchyNode)
            {
                if (!string.IsNullOrWhiteSpace(_subtitle))
                {
                    sb.Append('\n').Append(_subtitle);
                }
                else if (!string.IsNullOrWhiteSpace(_hierarchySceneFileName))
                {
                    sb.Append("\nScene Hierarchy • ").Append(_hierarchySceneFileName);
                }
                else
                {
                    sb.Append("\nScene Hierarchy");
                }

                if (_hierarchyNodePathId != 0)
                {
                    sb.Append("\nPathID: ").Append(_hierarchyNodePathId.ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (!string.IsNullOrWhiteSpace(_subtitle))
            {
                sb.Append('\n').Append(_subtitle);
            }
            else if (!string.IsNullOrWhiteSpace(_assetType) || !string.IsNullOrWhiteSpace(_serializedFileName))
            {
                sb.Append('\n');
                if (!string.IsNullOrWhiteSpace(_assetType))
                {
                    sb.Append(_assetType);
                    if (!string.IsNullOrWhiteSpace(_serializedFileName))
                    {
                        sb.Append(" • ");
                    }
                }

                if (!string.IsNullOrWhiteSpace(_serializedFileName))
                {
                    sb.Append(_serializedFileName);
                }
            }

            if (_contentKind != WorkspaceTabContentKind.Scene3D
                && _contentKind != WorkspaceTabContentKind.SceneHierarchyNode
                && _pathId != 0)
            {
                sb.Append("\nPathID: ").Append(_pathId.ToString(CultureInfo.InvariantCulture));
            }

            if (_isPinned)
            {
                sb.Append('\n').Append(PinStatusLabel);
            }

            return sb.ToString();
        }
    }

    public RelayCommand ActivateCommand => _activateCommand ??= new RelayCommand(() => _owner.ActivateTab(this));

    public RelayCommand CloseCommand => _closeCommand ??= new RelayCommand(
        () => _owner.CloseTab(this),
        () => CanClose);

    public RelayCommand TogglePinCommand => _togglePinCommand ??= new RelayCommand(() => _owner.TogglePinTab(this));

    public RelayCommand DuplicateCommand => _duplicateCommand ??= new RelayCommand(() => _owner.DuplicateTab(TabId));

    public RelayCommand CloseOthersCommand => _closeOthersCommand ??= new RelayCommand(
        () => _owner.CloseOtherTabs(TabId),
        () => _owner.HasOtherCloseableTabs(TabId));

    public RelayCommand CloseToRightCommand => _closeToRightCommand ??= new RelayCommand(
        () => _owner.CloseTabsToRight(TabId),
        () => _owner.HasCloseableTabsToRight(TabId));

    public WorkspaceTabHistoryEntry? PeekBack()
    {
        return _backHistory is { Count: > 0 }
            ? _backHistory[_backHistory.Count - 1]
            : null;
    }

    public WorkspaceTabHistoryEntry? PeekForward()
    {
        return _forwardHistory is { Count: > 0 }
            ? _forwardHistory[_forwardHistory.Count - 1]
            : null;
    }

    public WorkspaceTabHistoryEntry? CreateCurrentHistoryEntry()
    {
        if (!HasAsset)
        {
            return null;
        }

        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = _assetUniqueId,
            Name = _title,
            TypeName = _assetType,
            AssetTypeId = _assetTypeId,
            PathId = _pathId,
            SerializedFileName = _serializedFileName
        };
    }

    public bool RecordNavigation(WorkspaceTabHistoryEntry? entry)
    {
        if (entry == null)
        {
            return false;
        }

        var clean = entry.Normalize();
        if (!clean.HasIdentity)
        {
            return false;
        }

        var current = CreateCurrentHistoryEntry();
        if (current != null && HistoryEntriesEqual(current, clean))
        {
            if (string.IsNullOrWhiteSpace(_title) && !string.IsNullOrWhiteSpace(clean.Name))
            {
                Title = clean.Name;
            }

            if (string.IsNullOrWhiteSpace(_assetType) && !string.IsNullOrWhiteSpace(clean.TypeName))
            {
                AssetType = clean.TypeName;
            }

            if (_assetTypeId == 0 && clean.AssetTypeId != 0)
            {
                AssetTypeId = clean.AssetTypeId;
            }

            return false;
        }

        if (current != null)
        {
            _backHistory ??= new List<WorkspaceTabHistoryEntry>(4);
            _backHistory.Add(current);
        }

        if (_forwardHistory is { Count: > 0 })
        {
            _forwardHistory.Clear();
        }

        ApplyAssetIdentityInternal(
            clean.AssetUniqueId,
            clean.PathId,
            clean.Name,
            clean.TypeName,
            clean.AssetTypeId,
            clean.SerializedFileName,
            BuildSubtitle(clean.TypeName, clean.SerializedFileName));

        NotifyHistoryChanged();
        return true;
    }

    public bool TryNavigateBack(out WorkspaceTabHistoryEntry? target)
    {
        if (_backHistory == null || _backHistory.Count == 0)
        {
            target = null;
            return false;
        }

        var current = CreateCurrentHistoryEntry();
        if (current != null)
        {
            _forwardHistory ??= new List<WorkspaceTabHistoryEntry>(4);
            _forwardHistory.Add(current);
        }

        var lastIndex = _backHistory.Count - 1;
        var previous = _backHistory[lastIndex];
        _backHistory.RemoveAt(lastIndex);

        ApplyAssetIdentityInternal(
            previous.AssetUniqueId,
            previous.PathId,
            previous.Name,
            previous.TypeName,
            previous.AssetTypeId,
            previous.SerializedFileName,
            BuildSubtitle(previous.TypeName, previous.SerializedFileName));

        NotifyHistoryChanged();
        target = previous.Clone();
        return true;
    }

    public bool TryNavigateForward(out WorkspaceTabHistoryEntry? target)
    {
        if (_forwardHistory == null || _forwardHistory.Count == 0)
        {
            target = null;
            return false;
        }

        var current = CreateCurrentHistoryEntry();
        if (current != null)
        {
            _backHistory ??= new List<WorkspaceTabHistoryEntry>(4);
            _backHistory.Add(current);
        }

        var lastIndex = _forwardHistory.Count - 1;
        var next = _forwardHistory[lastIndex];
        _forwardHistory.RemoveAt(lastIndex);

        ApplyAssetIdentityInternal(
            next.AssetUniqueId,
            next.PathId,
            next.Name,
            next.TypeName,
            next.AssetTypeId,
            next.SerializedFileName,
            BuildSubtitle(next.TypeName, next.SerializedFileName));

        NotifyHistoryChanged();
        target = next.Clone();
        return true;
    }

    public void ApplyAssetIdentity(
        string assetUniqueId,
        long pathId,
        string title,
        string assetType,
        int assetTypeId,
        string serializedFileName,
        string? subtitle = null)
    {
        ApplyAssetIdentityInternal(
            assetUniqueId,
            pathId,
            title,
            assetType,
            assetTypeId,
            serializedFileName,
            subtitle ?? BuildSubtitle(assetType, serializedFileName));
    }

    public void ApplyScene3DContext(WorkspaceTabScene3DState sceneState, string title, string subtitle = "Scene 3D")
    {
        ArgumentNullException.ThrowIfNull(sceneState);

        var previousKey = GetLookupAssetKey();
        var normalized = sceneState.Normalize();
        var hasIdentity = normalized.HasIdentity;
        var cleanTitle = !string.IsNullOrWhiteSpace(title) ? title.Trim() : normalized.SceneTitle;
        var cleanSub = !string.IsNullOrWhiteSpace(subtitle)
            ? subtitle.Trim()
            : (normalized.EntireScene ? "Scene 3D" : "Subtree 3D");

        if (hasIdentity && string.IsNullOrWhiteSpace(normalized.SceneTitle) && !string.IsNullOrWhiteSpace(cleanTitle))
        {
            normalized.SceneTitle = cleanTitle;
        }

        var kindChanged = SetProperty(
            ref _contentKind,
            hasIdentity ? WorkspaceTabContentKind.Scene3D : WorkspaceTabContentKind.Empty,
            nameof(ContentKind));
        var sceneChanged = SetProperty(ref _scene3DState, hasIdentity ? normalized : null, nameof(Scene3DState));
        var titleChanged = SetProperty(ref _title, cleanTitle, nameof(Title));
        var subChanged = SetProperty(ref _subtitle, hasIdentity ? cleanSub : string.Empty, nameof(Subtitle));

        var uidChanged = SetProperty(ref _assetUniqueId, string.Empty, nameof(AssetUniqueId));
        var pathChanged = SetProperty(ref _pathId, 0L, nameof(PathId));
        var typeChanged = SetProperty(ref _assetType, string.Empty, nameof(AssetType));
        SetProperty(ref _assetTypeId, 0, nameof(AssetTypeId));
        var fileChanged = SetProperty(ref _serializedFileName, string.Empty, nameof(SerializedFileName));

        var hNameChanged = SetProperty(ref _hierarchyNodeName, string.Empty, nameof(HierarchyNodeName));
        var hPathChanged = SetProperty(ref _hierarchyNodePathId, 0L, nameof(HierarchyNodePathId));
        var hFileChanged = SetProperty(ref _hierarchySceneFileName, string.Empty, nameof(HierarchySceneFileName));
        SetProperty(ref _hierarchyViewMode, string.Empty, nameof(HierarchyViewMode));

        var rightChanged = SetProperty(ref _activeRightTab, WorkspaceRightTab.Preview, nameof(ActiveRightTab));

        if (titleChanged || kindChanged || sceneChanged)
        {
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(AutomationName));
            OnPropertyChanged(nameof(CloseButtonAutomationName));
        }

        if (subChanged)
        {
            OnPropertyChanged(nameof(HasSubtitle));
        }

        if (kindChanged || sceneChanged || uidChanged || pathChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(HasAsset));
            OnPropertyChanged(nameof(HasScene3D));
            OnPropertyChanged(nameof(HasSceneHierarchyNode));
            OnPropertyChanged(nameof(HasContent));
        }

        if (kindChanged || sceneChanged || titleChanged || subChanged || uidChanged || pathChanged || typeChanged || fileChanged || hNameChanged || hPathChanged || hFileChanged || rightChanged)
        {
            OnPropertyChanged(nameof(TooltipText));
            _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
        }
    }

    public void ApplySceneHierarchyNodeContext(
        string nodeName,
        long pathId,
        string serializedFileName,
        string sceneName,
        string? hierarchyViewMode = null)
    {
        var previousKey = GetLookupAssetKey();
        var cleanNodeName = (nodeName ?? string.Empty).Trim();
        var cleanFile = (serializedFileName ?? string.Empty).Trim();
        var cleanSceneName = (sceneName ?? string.Empty).Trim();
        var cleanViewMode = (hierarchyViewMode ?? string.Empty).Trim();
        var hasIdentity = !string.IsNullOrWhiteSpace(cleanNodeName)
            || pathId != 0
            || !string.IsNullOrWhiteSpace(cleanFile);

        var cleanTitle = !string.IsNullOrWhiteSpace(cleanNodeName) ? cleanNodeName : cleanSceneName;
        var cleanSub = !string.IsNullOrWhiteSpace(cleanSceneName)
            && !string.Equals(cleanSceneName, cleanTitle, StringComparison.OrdinalIgnoreCase)
            ? $"Scene Hierarchy • {cleanSceneName}"
            : (!string.IsNullOrWhiteSpace(cleanFile) ? $"Scene Hierarchy • {cleanFile}" : "Scene Hierarchy");

        var kindChanged = SetProperty(
            ref _contentKind,
            hasIdentity ? WorkspaceTabContentKind.SceneHierarchyNode : WorkspaceTabContentKind.Empty,
            nameof(ContentKind));
        var sceneChanged = SetProperty(ref _scene3DState, null, nameof(Scene3DState));
        var titleChanged = SetProperty(ref _title, cleanTitle, nameof(Title));
        var subChanged = SetProperty(ref _subtitle, hasIdentity ? cleanSub : string.Empty, nameof(Subtitle));

        var uidChanged = SetProperty(ref _assetUniqueId, string.Empty, nameof(AssetUniqueId));
        var pathChanged = SetProperty(ref _pathId, 0L, nameof(PathId));
        var typeChanged = SetProperty(ref _assetType, string.Empty, nameof(AssetType));
        SetProperty(ref _assetTypeId, 0, nameof(AssetTypeId));
        var fileChanged = SetProperty(ref _serializedFileName, string.Empty, nameof(SerializedFileName));

        var hNameChanged = SetProperty(ref _hierarchyNodeName, cleanNodeName, nameof(HierarchyNodeName));
        var hPathChanged = SetProperty(ref _hierarchyNodePathId, pathId, nameof(HierarchyNodePathId));
        var hFileChanged = SetProperty(ref _hierarchySceneFileName, cleanFile, nameof(HierarchySceneFileName));
        SetProperty(ref _hierarchyViewMode, cleanViewMode, nameof(HierarchyViewMode));

        SetProperty(ref _activeLeftTab, WorkspaceLeftTab.SceneHierarchy, nameof(ActiveLeftTab));

        if (titleChanged || kindChanged || hNameChanged)
        {
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(AutomationName));
            OnPropertyChanged(nameof(CloseButtonAutomationName));
        }

        if (subChanged)
        {
            OnPropertyChanged(nameof(HasSubtitle));
        }

        if (kindChanged || sceneChanged || uidChanged || pathChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(HasAsset));
            OnPropertyChanged(nameof(HasScene3D));
            OnPropertyChanged(nameof(HasSceneHierarchyNode));
            OnPropertyChanged(nameof(HasContent));
        }

        if (kindChanged || sceneChanged || titleChanged || subChanged || uidChanged || pathChanged || typeChanged || fileChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(TooltipText));
            _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
        }
    }

    public void ClearContent()
    {
        var previousKey = GetLookupAssetKey();

        var kindChanged = SetProperty(ref _contentKind, WorkspaceTabContentKind.Empty, nameof(ContentKind));
        var sceneChanged = SetProperty(ref _scene3DState, null, nameof(Scene3DState));
        var titleChanged = SetProperty(ref _title, string.Empty, nameof(Title));
        var subChanged = SetProperty(ref _subtitle, string.Empty, nameof(Subtitle));

        var uidChanged = SetProperty(ref _assetUniqueId, string.Empty, nameof(AssetUniqueId));
        var pathChanged = SetProperty(ref _pathId, 0L, nameof(PathId));
        var typeChanged = SetProperty(ref _assetType, string.Empty, nameof(AssetType));
        SetProperty(ref _assetTypeId, 0, nameof(AssetTypeId));
        var fileChanged = SetProperty(ref _serializedFileName, string.Empty, nameof(SerializedFileName));

        var hNameChanged = SetProperty(ref _hierarchyNodeName, string.Empty, nameof(HierarchyNodeName));
        var hPathChanged = SetProperty(ref _hierarchyNodePathId, 0L, nameof(HierarchyNodePathId));
        var hFileChanged = SetProperty(ref _hierarchySceneFileName, string.Empty, nameof(HierarchySceneFileName));
        SetProperty(ref _hierarchyViewMode, string.Empty, nameof(HierarchyViewMode));

        if (titleChanged || kindChanged || sceneChanged || hNameChanged)
        {
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(AutomationName));
            OnPropertyChanged(nameof(CloseButtonAutomationName));
        }

        if (subChanged)
        {
            OnPropertyChanged(nameof(HasSubtitle));
        }

        if (kindChanged || sceneChanged || uidChanged || pathChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(HasAsset));
            OnPropertyChanged(nameof(HasScene3D));
            OnPropertyChanged(nameof(HasSceneHierarchyNode));
            OnPropertyChanged(nameof(HasContent));
        }

        if (kindChanged || sceneChanged || titleChanged || subChanged || uidChanged || pathChanged || typeChanged || fileChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(TooltipText));
            _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
        }
    }

    public WorkspaceTabContext ToContext()
    {
        var back = new List<WorkspaceTabHistoryEntry>(_backHistory?.Count ?? 0);
        if (_backHistory != null)
        {
            for (var i = 0; i < _backHistory.Count; i++)
            {
                back.Add(_backHistory[i].Clone());
            }
        }

        var forward = new List<WorkspaceTabHistoryEntry>(_forwardHistory?.Count ?? 0);
        if (_forwardHistory != null)
        {
            for (var i = 0; i < _forwardHistory.Count; i++)
            {
                forward.Add(_forwardHistory[i].Clone());
            }
        }

        return new WorkspaceTabContext
        {
            TabId = TabId,
            ContentKind = _contentKind,
            Title = _title,
            Subtitle = _subtitle,
            AssetUniqueId = _assetUniqueId,
            PathId = _pathId,
            AssetType = _assetType,
            AssetTypeId = _assetTypeId,
            SerializedFileName = _serializedFileName,
            Scene3DState = _scene3DState?.Clone(),
            HierarchyNodeName = _hierarchyNodeName,
            HierarchyNodePathId = _hierarchyNodePathId,
            HierarchySceneFileName = _hierarchySceneFileName,
            HierarchyViewMode = _hierarchyViewMode,
            ActiveRightTab = _activeRightTab,
            ActiveLeftTab = _activeLeftTab,
            SearchQuery = _searchQuery,
            IsPinned = _isPinned,
            IsActive = _isActive,
            BackHistory = back,
            ForwardHistory = forward,
            OpenedUtc = OpenedUtc,
            LastActivatedUtc = _lastActivatedUtc
        };
    }

    internal string GetLookupAssetKey()
    {
        if (_contentKind == WorkspaceTabContentKind.Scene3D
            || _contentKind == WorkspaceTabContentKind.SceneHierarchyNode)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(_assetUniqueId))
        {
            return _assetUniqueId;
        }

        if (_pathId != 0)
        {
            return $"{_serializedFileName}#{_pathId.ToString(CultureInfo.InvariantCulture)}";
        }

        return string.Empty;
    }

    internal bool MatchesScene3DTarget(WorkspaceTabScene3DState? other)
    {
        if (!HasScene3D || _scene3DState == null || other == null || !other.HasIdentity)
        {
            return false;
        }

        if (_scene3DState.EntireScene != other.EntireScene
            || _scene3DState.TargetNodePathId != other.TargetNodePathId)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(_scene3DState.SceneCacheKey)
            && !string.IsNullOrWhiteSpace(other.SceneCacheKey))
        {
            return string.Equals(_scene3DState.SceneCacheKey, other.SceneCacheKey, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(_scene3DState.SceneSerializedFileName)
            && !string.IsNullOrWhiteSpace(other.SceneSerializedFileName))
        {
            return string.Equals(_scene3DState.SceneSerializedFileName, other.SceneSerializedFileName, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(_scene3DState.SceneTitle)
            && string.Equals(_scene3DState.SceneTitle, other.SceneTitle, StringComparison.OrdinalIgnoreCase);
    }

    internal void NotifyCanCloseChanged()
    {
        OnPropertyChanged(nameof(CanClose));
        _closeCommand?.NotifyCanExecuteChanged();
        _closeOthersCommand?.NotifyCanExecuteChanged();
        _closeToRightCommand?.NotifyCanExecuteChanged();
    }

    internal void RefreshLocalizedLabels()
    {
        if (string.IsNullOrWhiteSpace(_title))
        {
            OnPropertyChanged(nameof(DisplayTitle));
        }

        OnPropertyChanged(nameof(PinActionLabel));
        OnPropertyChanged(nameof(PinStatusLabel));
        OnPropertyChanged(nameof(DuplicateActionLabel));
        OnPropertyChanged(nameof(CloseActionLabel));
        OnPropertyChanged(nameof(CloseOthersActionLabel));
        OnPropertyChanged(nameof(CloseToRightActionLabel));
        OnPropertyChanged(nameof(AutomationName));
        OnPropertyChanged(nameof(CloseButtonAutomationName));
        OnPropertyChanged(nameof(TooltipText));
    }

    internal static string BuildSubtitle(string? assetType, string? serializedFileName)
    {
        var type = (assetType ?? string.Empty).Trim();
        var file = (serializedFileName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(file))
        {
            return $"{type} • {file}";
        }

        return !string.IsNullOrEmpty(type) ? type : file;
    }

    internal static string ComputeAssetLookupKey(WorkspaceTabContext context)
    {
        if (context.ContentKind == WorkspaceTabContentKind.Scene3D
            || context.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(context.AssetUniqueId))
        {
            return context.AssetUniqueId.Trim();
        }

        if (context.PathId != 0)
        {
            return $"{(context.SerializedFileName ?? string.Empty).Trim()}#{context.PathId.ToString(CultureInfo.InvariantCulture)}";
        }

        return string.Empty;
    }

    private void ApplyAssetIdentityInternal(
        string assetUniqueId,
        long pathId,
        string title,
        string assetType,
        int assetTypeId,
        string serializedFileName,
        string subtitle)
    {
        var previousKey = GetLookupAssetKey();

        var cleanUid = (assetUniqueId ?? string.Empty).Trim();
        var cleanTitle = (title ?? string.Empty).Trim();
        var cleanType = (assetType ?? string.Empty).Trim();
        var cleanFile = (serializedFileName ?? string.Empty).Trim();
        var cleanSub = (subtitle ?? string.Empty).Trim();
        var hasAsset = !string.IsNullOrWhiteSpace(cleanUid) || pathId != 0;

        var kindChanged = SetProperty(
            ref _contentKind,
            hasAsset ? WorkspaceTabContentKind.Asset : WorkspaceTabContentKind.Empty,
            nameof(ContentKind));
        var sceneChanged = SetProperty(ref _scene3DState, null, nameof(Scene3DState));
        var hNameChanged = SetProperty(ref _hierarchyNodeName, string.Empty, nameof(HierarchyNodeName));
        var hPathChanged = SetProperty(ref _hierarchyNodePathId, 0L, nameof(HierarchyNodePathId));
        var hFileChanged = SetProperty(ref _hierarchySceneFileName, string.Empty, nameof(HierarchySceneFileName));
        SetProperty(ref _hierarchyViewMode, string.Empty, nameof(HierarchyViewMode));

        var titleChanged = SetProperty(ref _title, cleanTitle, nameof(Title));
        var subChanged = SetProperty(ref _subtitle, cleanSub, nameof(Subtitle));
        var uidChanged = SetProperty(ref _assetUniqueId, cleanUid, nameof(AssetUniqueId));
        var pathChanged = SetProperty(ref _pathId, pathId, nameof(PathId));
        var typeChanged = SetProperty(ref _assetType, cleanType, nameof(AssetType));
        SetProperty(ref _assetTypeId, assetTypeId, nameof(AssetTypeId));
        var fileChanged = SetProperty(ref _serializedFileName, cleanFile, nameof(SerializedFileName));

        if (titleChanged || kindChanged || sceneChanged || hNameChanged)
        {
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(AutomationName));
            OnPropertyChanged(nameof(CloseButtonAutomationName));
        }

        if (subChanged)
        {
            OnPropertyChanged(nameof(HasSubtitle));
        }

        if (kindChanged || sceneChanged || uidChanged || pathChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(HasAsset));
            OnPropertyChanged(nameof(HasScene3D));
            OnPropertyChanged(nameof(HasSceneHierarchyNode));
            OnPropertyChanged(nameof(HasContent));
        }

        if (kindChanged || sceneChanged || titleChanged || subChanged || uidChanged || pathChanged || typeChanged || fileChanged || hNameChanged || hPathChanged || hFileChanged)
        {
            OnPropertyChanged(nameof(TooltipText));
            _owner.NotifyTabAssetKeyChanged(this, previousKey, GetLookupAssetKey());
        }
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(BackHistory));
        OnPropertyChanged(nameof(ForwardHistory));
        OnPropertyChanged(nameof(BackHistoryCount));
        OnPropertyChanged(nameof(ForwardHistoryCount));
        OnPropertyChanged(nameof(CanNavigateBack));
        OnPropertyChanged(nameof(CanNavigateForward));
    }

    private static bool HistoryEntriesEqual(WorkspaceTabHistoryEntry left, WorkspaceTabHistoryEntry right)
    {
        if (!string.IsNullOrWhiteSpace(left.AssetUniqueId) && !string.IsNullOrWhiteSpace(right.AssetUniqueId))
        {
            return string.Equals(left.AssetUniqueId, right.AssetUniqueId, StringComparison.OrdinalIgnoreCase);
        }

        return left.PathId != 0
            && left.PathId == right.PathId
            && string.Equals(left.SerializedFileName, right.SerializedFileName, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class WorkspaceTabsViewModel : ViewModelBase, IDisposable
{
    public const string DefaultProjectKey = "default-workspace";

    private readonly WorkspaceProductivityStore? _store;
    private readonly LocalizationService _localization;
    private readonly bool _autoPersist;

    private readonly ObservableCollection<WorkspaceTabItemViewModel> _tabs = new();
    private readonly Dictionary<string, WorkspaceTabItemViewModel> _tabsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WorkspaceTabItemViewModel> _tabsByAssetKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<WorkspaceTabContext> _closedTabs = new();

    private sealed record PendingTabSaveSnapshot(
        string ProjectKey,
        List<WorkspaceTabContext> Tabs,
        string ActiveTabId);

    private readonly object _saveSync = new();
    private PendingTabSaveSnapshot? _pendingSaveSnapshot;
    private CancellationTokenSource? _saveDelayCts;
    private Task? _backgroundSaveTask;
    private long _saveDueTickMs;
    private int _completedBackgroundSaveCount;
    private TimeSpan _saveDebounceDelay = TimeSpan.FromMilliseconds(120);

    private string _activeProjectKey = DefaultProjectKey;
    private WorkspaceTabItemViewModel? _activeTab;
    private int _activeTabIndex = -1;
    private int _pinnedCount;
    private int _persistenceSuspendDepth;
    private bool _hasPendingPersist;
    private bool _hadPersistedTabsForActiveProject;
    private bool _disposed;

    internal TimeSpan SaveDebounceDelay
    {
        get => _saveDebounceDelay;
        set => _saveDebounceDelay = value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    internal int CompletedBackgroundSaveCount => Volatile.Read(ref _completedBackgroundSaveCount);

    internal bool HasPendingBackgroundSave
    {
        get
        {
            lock (_saveSync)
            {
                return _pendingSaveSnapshot != null || (_backgroundSaveTask != null && !_backgroundSaveTask.IsCompleted);
            }
        }
    }

    public WorkspaceTabsViewModel(
        WorkspaceProductivityStore? store = null,
        LocalizationService? localization = null,
        string? initialProjectKey = null,
        bool autoPersist = true)
    {
        _store = store;
        _localization = localization ?? LocalizationService.Default;
        _autoPersist = autoPersist && store != null;

        OpenOrActivateTabCommand = new RelayCommand<WorkspaceTabContext>(
            ctx =>
            {
                if (ctx != null)
                {
                    OpenOrActivateTab(ctx);
                }
            },
            _ => !_disposed);
        OpenNewTabCommand = new RelayCommand(() => OpenNewTab(), () => !_disposed);
        DuplicateActiveTabCommand = new RelayCommand(() => DuplicateActiveTab(), () => !_disposed && _activeTab != null);
        CloseTabCommand = new RelayCommand<WorkspaceTabItemViewModel>(
            tab => CloseTab(tab),
            tab => !_disposed && tab != null && CanCloseTab(tab));
        CloseActiveTabCommand = new RelayCommand(() => CloseActiveTab(), () => CanCloseActiveTab);
        CloseOtherTabsCommand = new RelayCommand<WorkspaceTabItemViewModel>(
            tab =>
            {
                if (tab != null)
                {
                    CloseOtherTabs(tab.TabId);
                }
            },
            tab => !_disposed && tab != null && HasOtherCloseableTabs(tab.TabId));
        CloseOtherActiveTabsCommand = new RelayCommand(
            () => CloseOtherTabs(_activeTab?.TabId),
            () => CanCloseOtherTabs);
        CloseTabsToRightCommand = new RelayCommand<WorkspaceTabItemViewModel>(
            tab =>
            {
                if (tab != null)
                {
                    CloseTabsToRight(tab.TabId);
                }
            },
            tab => !_disposed && tab != null && HasCloseableTabsToRight(tab.TabId));
        CloseActiveTabsToRightCommand = new RelayCommand(
            () => CloseTabsToRight(_activeTab?.TabId),
            () => CanCloseTabsToRight);
        TogglePinTabCommand = new RelayCommand<WorkspaceTabItemViewModel>(
            tab => TogglePinTab(tab),
            tab => !_disposed && tab != null);
        TogglePinActiveTabCommand = new RelayCommand(
            () => TogglePinActiveTab(),
            () => !_disposed && _activeTab != null);
        ActivateTabCommand = new RelayCommand<WorkspaceTabItemViewModel>(
            tab => ActivateTab(tab),
            tab => !_disposed && tab != null);
        ActivateNextTabCommand = new RelayCommand(() => ActivateNextTab(), () => CanCycleTabs);
        ActivatePreviousTabCommand = new RelayCommand(() => ActivatePreviousTab(), () => CanCycleTabs);
        ReopenLastClosedTabCommand = new RelayCommand(() => ReopenLastClosedTab(), () => CanReopenClosedTab);

        _localization.CultureChanged += OnLocalizationCultureChanged;

        var projectKey = string.IsNullOrWhiteSpace(initialProjectKey) ? DefaultProjectKey : initialProjectKey;
        LoadForProject(projectKey, raiseActivatedEvent: false);
    }

    public event Action<WorkspaceTabItemViewModel>? BeforeActiveTabDeactivating;
    public event Action<WorkspaceTabSwitchEventArgs>? ActiveTabChanged;
    public event Action? TabsStateChanged;

    public ObservableCollection<WorkspaceTabItemViewModel> Tabs => _tabs;

    public IReadOnlyList<WorkspaceTabContext> ClosedTabsHistory => _closedTabs;

    public int TabCount => _tabs.Count;

    public int ClosedTabCount => _closedTabs.Count;

    public int PinnedTabCount => _pinnedCount;

    public string ActiveProjectKey
    {
        get => _activeProjectKey;
        private set => SetProperty(ref _activeProjectKey, value);
    }

    public WorkspaceTabItemViewModel? ActiveTab
    {
        get => _activeTab;
        set
        {
            if (value == null || ReferenceEquals(value, _activeTab))
            {
                return;
            }

            ActivateTab(value);
        }
    }

    public string ActiveTabId => _activeTab?.TabId ?? string.Empty;

    public bool IsTabStripVisible => _tabs.Count > 1 || (_tabs.Count == 1 && _tabs[0].IsPinned);

    public bool ShouldPersistState => _tabs.Count > 1 || _pinnedCount > 0 || (_activeTab?.HasContent == true);

    public bool CanCloseActiveTab => !_disposed && _activeTab != null && CanCloseTab(_activeTab);

    public bool CanCycleTabs => !_disposed && _tabs.Count > 1;

    public bool CanReopenClosedTab => !_disposed && _closedTabs.Count > 0;

    public bool CanCloseOtherTabs => !_disposed && _activeTab != null && HasOtherCloseableTabs(_activeTab.TabId);

    public bool CanCloseTabsToRight => !_disposed && _activeTab != null && HasCloseableTabsToRight(_activeTab.TabId);

    public RelayCommand<WorkspaceTabContext> OpenOrActivateTabCommand { get; }
    public RelayCommand OpenNewTabCommand { get; }
    public RelayCommand DuplicateActiveTabCommand { get; }
    public RelayCommand<WorkspaceTabItemViewModel> CloseTabCommand { get; }
    public RelayCommand CloseActiveTabCommand { get; }
    public RelayCommand<WorkspaceTabItemViewModel> CloseOtherTabsCommand { get; }
    public RelayCommand CloseOtherActiveTabsCommand { get; }
    public RelayCommand<WorkspaceTabItemViewModel> CloseTabsToRightCommand { get; }
    public RelayCommand CloseActiveTabsToRightCommand { get; }
    public RelayCommand<WorkspaceTabItemViewModel> TogglePinTabCommand { get; }
    public RelayCommand TogglePinActiveTabCommand { get; }
    public RelayCommand<WorkspaceTabItemViewModel> ActivateTabCommand { get; }
    public RelayCommand ActivateNextTabCommand { get; }
    public RelayCommand ActivatePreviousTabCommand { get; }
    public RelayCommand ReopenLastClosedTabCommand { get; }

    public WorkspaceTabItemViewModel OpenOrActivateTab(WorkspaceTabContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ThrowIfDisposed();

        var normalized = context.Normalize();
        if (normalized.ContentKind == WorkspaceTabContentKind.Scene3D && normalized.Scene3DState is { HasIdentity: true } sceneState)
        {
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i].MatchesScene3DTarget(sceneState))
                {
                    var existingSceneTab = _tabs[i];
                    ActivateTabCore(existingSceneTab, WorkspaceTabSwitchReason.Activated, persist: true, raiseEvent: true, knownTargetIndex: i);
                    return existingSceneTab;
                }
            }

            return OpenNewTab(normalized);
        }

        var assetKey = WorkspaceTabItemViewModel.ComputeAssetLookupKey(normalized);
        if (!string.IsNullOrEmpty(assetKey) && _tabsByAssetKey.TryGetValue(assetKey, out var existing))
        {
            if (!string.IsNullOrWhiteSpace(normalized.Title) && string.IsNullOrWhiteSpace(existing.Title))
            {
                existing.Title = normalized.Title;
            }

            if (Enum.IsDefined(normalized.ActiveRightTab) && normalized.ActiveRightTab != existing.ActiveRightTab)
            {
                existing.ActiveRightTab = normalized.ActiveRightTab;
            }

            ActivateTabCore(existing, WorkspaceTabSwitchReason.Activated, persist: true, raiseEvent: true);
            return existing;
        }

        return OpenNewTab(normalized);
    }

    public WorkspaceTabItemViewModel OpenNewTab(WorkspaceTabContext? initialContext = null)
    {
        ThrowIfDisposed();

        var context = initialContext != null
            ? initialContext.Normalize()
            : new WorkspaceTabContext
            {
                TabId = Guid.NewGuid().ToString("N"),
                ActiveLeftTab = _activeTab?.ActiveLeftTab ?? WorkspaceLeftTab.AssetList,
                ActiveRightTab = WorkspaceRightTab.Preview,
                OpenedUtc = DateTime.UtcNow,
                LastActivatedUtc = DateTime.UtcNow
            };

        if (_tabsById.ContainsKey(context.TabId))
        {
            context.TabId = Guid.NewGuid().ToString("N");
        }

        var prevCount = _tabs.Count;
        var item = new WorkspaceTabItemViewModel(this, context);
        var insertIndex = item.IsPinned ? _pinnedCount : _tabs.Count;
        InsertTabInternal(item, insertIndex);

        if (prevCount == 1)
        {
            _tabs[0].NotifyCanCloseChanged();
        }

        ActivateTabCore(item, WorkspaceTabSwitchReason.Opened, persist: true, raiseEvent: true);
        return item;
    }

    public WorkspaceTabItemViewModel? DuplicateActiveTab()
    {
        return _activeTab != null ? DuplicateTab(_activeTab.TabId) : null;
    }

    public WorkspaceTabItemViewModel? DuplicateTab(string? tabId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(tabId) || !_tabsById.TryGetValue(tabId.Trim(), out var source))
        {
            return null;
        }

        if (ReferenceEquals(source, _activeTab))
        {
            BeforeActiveTabDeactivating?.Invoke(source);
        }

        var clone = source.ToContext();
        clone.TabId = Guid.NewGuid().ToString("N");
        clone.IsPinned = false;
        clone.IsActive = false;
        clone.OpenedUtc = DateTime.UtcNow;
        clone.LastActivatedUtc = clone.OpenedUtc;

        var sourceIndex = ReferenceEquals(source, _activeTab) ? _activeTabIndex : _tabs.IndexOf(source);
        var insertIndex = Math.Max(_pinnedCount, sourceIndex >= 0 ? sourceIndex + 1 : _tabs.Count);
        if (insertIndex > _tabs.Count)
        {
            insertIndex = _tabs.Count;
        }

        var prevCount = _tabs.Count;
        var duplicated = new WorkspaceTabItemViewModel(this, clone);
        InsertTabInternal(duplicated, insertIndex);

        if (prevCount == 1)
        {
            _tabs[0].NotifyCanCloseChanged();
        }

        ActivateTabCore(duplicated, WorkspaceTabSwitchReason.Duplicated, persist: true, raiseEvent: true);
        return duplicated;
    }

    public bool CloseActiveTab()
    {
        return _activeTab != null && CloseTab(_activeTab);
    }

    public bool CloseTab(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || !_tabsById.TryGetValue(tabId.Trim(), out var tab))
        {
            return false;
        }

        return CloseTab(tab);
    }

    public bool CloseTab(WorkspaceTabItemViewModel? tab)
    {
        ThrowIfDisposed();
        if (tab == null || !CanCloseTab(tab))
        {
            return false;
        }

        var index = ReferenceEquals(tab, _activeTab) ? _activeTabIndex : _tabs.IndexOf(tab);
        if (index < 0)
        {
            return false;
        }

        var wasActive = ReferenceEquals(tab, _activeTab);
        if (wasActive)
        {
            BeforeActiveTabDeactivating?.Invoke(tab);
        }

        var closedSnapshot = tab.ToContext();
        closedSnapshot.IsActive = false;
        closedSnapshot.IsPinned = false;
        _closedTabs.Add(closedSnapshot);

        RemoveTabAtInternal(index, tab);

        WorkspaceTabItemViewModel? nextActive = _activeTab;
        if (wasActive)
        {
            tab.IsActive = false;
            var nextIndex = Math.Min(index, _tabs.Count - 1);
            nextActive = nextIndex >= 0 ? _tabs[nextIndex] : null;
            _activeTab = nextActive;
            _activeTabIndex = nextIndex;
            if (nextActive != null)
            {
                nextActive.IsActive = true;
                nextActive.LastActivatedUtc = DateTime.UtcNow;
            }
        }
        else if (_activeTab != null && index < _activeTabIndex)
        {
            _activeTabIndex--;
        }

        if (_tabs.Count == 1)
        {
            _tabs[0].NotifyCanCloseChanged();
        }

        NotifyCollectionAndCommandState();
        PersistIfAllowed();

        if (wasActive)
        {
            ActiveTabChanged?.Invoke(new WorkspaceTabSwitchEventArgs(tab, nextActive, WorkspaceTabSwitchReason.Closed));
        }

        TabsStateChanged?.Invoke();
        return true;
    }

    public int CloseOtherTabs(string? keepTabId = null)
    {
        ThrowIfDisposed();
        var effectiveId = string.IsNullOrWhiteSpace(keepTabId) ? _activeTab?.TabId : keepTabId.Trim();
        if (string.IsNullOrWhiteSpace(effectiveId) || !_tabsById.TryGetValue(effectiveId, out var keepTab))
        {
            return 0;
        }

        var toClose = new List<WorkspaceTabItemViewModel>();
        for (var i = _pinnedCount; i < _tabs.Count; i++)
        {
            var candidate = _tabs[i];
            if (!ReferenceEquals(candidate, keepTab) && !candidate.IsPinned)
            {
                toClose.Add(candidate);
            }
        }

        if (toClose.Count == 0)
        {
            return 0;
        }

        var previousActive = _activeTab;
        var activeWasClosed = previousActive != null && toClose.Contains(previousActive);
        if (activeWasClosed && previousActive != null)
        {
            BeforeActiveTabDeactivating?.Invoke(previousActive);
        }

        for (var i = 0; i < toClose.Count; i++)
        {
            var closing = toClose[i];
            var snapshot = closing.ToContext();
            snapshot.IsActive = false;
            snapshot.IsPinned = false;
            _closedTabs.Add(snapshot);

            var idx = _tabs.IndexOf(closing);
            if (idx >= 0)
            {
                RemoveTabAtInternal(idx, closing);
            }

            closing.IsActive = false;
        }

        if (activeWasClosed)
        {
            _activeTab = keepTab;
            _activeTabIndex = _tabs.IndexOf(keepTab);
            keepTab.IsActive = true;
            keepTab.LastActivatedUtc = DateTime.UtcNow;
        }
        else if (_activeTab != null)
        {
            _activeTabIndex = _tabs.IndexOf(_activeTab);
        }

        if (_tabs.Count == 1)
        {
            _tabs[0].NotifyCanCloseChanged();
        }

        NotifyCollectionAndCommandState();
        PersistIfAllowed();

        if (activeWasClosed)
        {
            ActiveTabChanged?.Invoke(new WorkspaceTabSwitchEventArgs(previousActive, keepTab, WorkspaceTabSwitchReason.Closed));
        }

        TabsStateChanged?.Invoke();
        return toClose.Count;
    }

    public int CloseTabsToRight(string? anchorTabId = null)
    {
        ThrowIfDisposed();
        var effectiveId = string.IsNullOrWhiteSpace(anchorTabId) ? _activeTab?.TabId : anchorTabId.Trim();
        if (string.IsNullOrWhiteSpace(effectiveId) || !_tabsById.TryGetValue(effectiveId, out var anchorTab))
        {
            return 0;
        }

        var anchorIndex = ReferenceEquals(anchorTab, _activeTab) ? _activeTabIndex : _tabs.IndexOf(anchorTab);
        if (anchorIndex < 0)
        {
            return 0;
        }

        var startIndex = Math.Max(anchorIndex + 1, _pinnedCount);
        if (startIndex >= _tabs.Count)
        {
            return 0;
        }

        var toCloseCount = _tabs.Count - startIndex;
        var toClose = new List<WorkspaceTabItemViewModel>(toCloseCount);
        for (var i = startIndex; i < _tabs.Count; i++)
        {
            var candidate = _tabs[i];
            if (!candidate.IsPinned)
            {
                toClose.Add(candidate);
            }
        }

        if (toClose.Count == 0)
        {
            return 0;
        }

        var previousActive = _activeTab;
        var activeWasClosed = previousActive != null && toClose.Contains(previousActive);
        if (activeWasClosed && previousActive != null)
        {
            BeforeActiveTabDeactivating?.Invoke(previousActive);
        }

        for (var i = 0; i < toClose.Count; i++)
        {
            var closing = toClose[i];
            var snapshot = closing.ToContext();
            snapshot.IsActive = false;
            snapshot.IsPinned = false;
            _closedTabs.Add(snapshot);

            var idx = _tabs.IndexOf(closing);
            if (idx >= 0)
            {
                RemoveTabAtInternal(idx, closing);
            }

            closing.IsActive = false;
        }

        if (activeWasClosed)
        {
            _activeTab = anchorTab;
            _activeTabIndex = _tabs.IndexOf(anchorTab);
            anchorTab.IsActive = true;
            anchorTab.LastActivatedUtc = DateTime.UtcNow;
        }
        else if (_activeTab != null)
        {
            _activeTabIndex = _tabs.IndexOf(_activeTab);
        }

        if (_tabs.Count == 1)
        {
            _tabs[0].NotifyCanCloseChanged();
        }

        NotifyCollectionAndCommandState();
        PersistIfAllowed();

        if (activeWasClosed)
        {
            ActiveTabChanged?.Invoke(new WorkspaceTabSwitchEventArgs(previousActive, anchorTab, WorkspaceTabSwitchReason.Closed));
        }

        TabsStateChanged?.Invoke();
        return toClose.Count;
    }

    public bool TogglePinActiveTab()
    {
        return _activeTab != null && TogglePinTab(_activeTab);
    }

    public bool TogglePinTab(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || !_tabsById.TryGetValue(tabId.Trim(), out var tab))
        {
            return false;
        }

        return TogglePinTab(tab);
    }

    public bool TogglePinTab(WorkspaceTabItemViewModel? tab)
    {
        ThrowIfDisposed();
        if (tab == null)
        {
            return false;
        }

        var currentIndex = ReferenceEquals(tab, _activeTab) ? _activeTabIndex : _tabs.IndexOf(tab);
        if (currentIndex < 0)
        {
            return false;
        }

        if (!tab.IsPinned)
        {
            var targetIndex = _pinnedCount;
            tab.IsPinned = true;
            _pinnedCount++;
            if (currentIndex != targetIndex)
            {
                _tabs.Move(currentIndex, targetIndex);
            }
        }
        else
        {
            _pinnedCount = Math.Max(0, _pinnedCount - 1);
            var targetIndex = _pinnedCount;
            tab.IsPinned = false;
            if (currentIndex != targetIndex)
            {
                _tabs.Move(currentIndex, targetIndex);
            }
        }

        if (_activeTab != null)
        {
            _activeTabIndex = _tabs.IndexOf(_activeTab);
        }

        NotifyCollectionAndCommandState();
        PersistIfAllowed();
        TabsStateChanged?.Invoke();
        return true;
    }

    public bool ActivateTab(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || !_tabsById.TryGetValue(tabId.Trim(), out var tab))
        {
            return false;
        }

        return ActivateTab(tab);
    }

    public bool ActivateTab(WorkspaceTabItemViewModel? tab)
    {
        ThrowIfDisposed();
        if (tab == null || !_tabsById.ContainsKey(tab.TabId))
        {
            return false;
        }

        if (ReferenceEquals(tab, _activeTab))
        {
            return false;
        }

        ActivateTabCore(tab, WorkspaceTabSwitchReason.Activated, persist: true, raiseEvent: true);
        return true;
    }

    public bool ActivateNextTab()
    {
        ThrowIfDisposed();
        if (_tabs.Count <= 1)
        {
            return false;
        }

        var currentIndex = ResolveActiveTabIndex();
        var nextIndex = (currentIndex + 1) % _tabs.Count;
        ActivateTabCore(_tabs[nextIndex], WorkspaceTabSwitchReason.Activated, persist: true, raiseEvent: true, knownTargetIndex: nextIndex);
        return true;
    }

    public bool ActivatePreviousTab()
    {
        ThrowIfDisposed();
        if (_tabs.Count <= 1)
        {
            return false;
        }

        var currentIndex = ResolveActiveTabIndex();
        var prevIndex = (currentIndex - 1 + _tabs.Count) % _tabs.Count;
        ActivateTabCore(_tabs[prevIndex], WorkspaceTabSwitchReason.Activated, persist: true, raiseEvent: true, knownTargetIndex: prevIndex);
        return true;
    }

    public WorkspaceTabItemViewModel? ReopenLastClosedTab()
    {
        ThrowIfDisposed();
        if (_closedTabs.Count == 0)
        {
            return null;
        }

        var lastIndex = _closedTabs.Count - 1;
        var context = _closedTabs[lastIndex];
        _closedTabs.RemoveAt(lastIndex);

        if (_tabsById.ContainsKey(context.TabId))
        {
            context.TabId = Guid.NewGuid().ToString("N");
        }

        context.IsPinned = false;
        context.IsActive = false;
        context.LastActivatedUtc = DateTime.UtcNow;

        var prevCount = _tabs.Count;
        var reopened = new WorkspaceTabItemViewModel(this, context);
        InsertTabInternal(reopened, _tabs.Count);

        if (prevCount == 1)
        {
            _tabs[0].NotifyCanCloseChanged();
        }

        ActivateTabCore(reopened, WorkspaceTabSwitchReason.Reopened, persist: true, raiseEvent: true);
        return reopened;
    }

    public bool ApplyScene3DContext(
        WorkspaceTabScene3DState sceneState,
        string title,
        string subtitle = "Scene 3D",
        bool persist = true)
    {
        ArgumentNullException.ThrowIfNull(sceneState);
        ThrowIfDisposed();
        if (_activeTab == null)
        {
            return false;
        }

        _activeTab.ApplyScene3DContext(sceneState, title, subtitle);
        if (persist)
        {
            PersistIfAllowed();
        }

        TabsStateChanged?.Invoke();
        return true;
    }

    public bool ApplySceneHierarchyNodeContext(
        string nodeName,
        long pathId,
        string serializedFileName,
        string sceneName,
        string? hierarchyViewMode = null,
        bool persist = true)
    {
        ThrowIfDisposed();
        if (_activeTab == null)
        {
            return false;
        }

        _activeTab.ApplySceneHierarchyNodeContext(nodeName, pathId, serializedFileName, sceneName, hierarchyViewMode);
        if (persist)
        {
            PersistIfAllowed();
        }

        TabsStateChanged?.Invoke();
        return true;
    }

    public bool ClearContent(bool persist = true)
    {
        ThrowIfDisposed();
        if (_activeTab == null)
        {
            return false;
        }

        _activeTab.ClearContent();
        if (persist)
        {
            PersistIfAllowed();
        }

        TabsStateChanged?.Invoke();
        return true;
    }

    public bool RecordNavigationOnActiveTab(WorkspaceTabHistoryEntry entry)
    {
        ThrowIfDisposed();
        if (_activeTab == null)
        {
            return false;
        }

        var recorded = _activeTab.RecordNavigation(entry);
        if (recorded)
        {
            PersistIfAllowed();
            TabsStateChanged?.Invoke();
        }

        return recorded;
    }

    public bool TryNavigateBackOnActiveTab(out WorkspaceTabHistoryEntry? entry)
    {
        ThrowIfDisposed();
        if (_activeTab == null)
        {
            entry = null;
            return false;
        }

        var moved = _activeTab.TryNavigateBack(out entry);
        if (moved)
        {
            PersistIfAllowed();
            TabsStateChanged?.Invoke();
        }

        return moved;
    }

    public bool TryNavigateForwardOnActiveTab(out WorkspaceTabHistoryEntry? entry)
    {
        ThrowIfDisposed();
        if (_activeTab == null)
        {
            entry = null;
            return false;
        }

        var moved = _activeTab.TryNavigateForward(out entry);
        if (moved)
        {
            PersistIfAllowed();
            TabsStateChanged?.Invoke();
        }

        return moved;
    }

    public void LoadForProject(string projectKey, bool raiseActivatedEvent = true)
    {
        ThrowIfDisposed();
        FlushPendingSave();
        var normalizedKey = string.IsNullOrWhiteSpace(projectKey)
            ? DefaultProjectKey
            : WorkspaceProductivityStore.NormalizeProjectKey(projectKey);

        ActiveProjectKey = normalizedKey;

        if (_store != null)
        {
            var persisted = _store.GetProjectWorkspaceTabsState(normalizedKey);
            if (persisted.Tabs.Count > 0)
            {
                _hadPersistedTabsForActiveProject = true;
                RestoreFromContextsInternal(
                    persisted.Tabs,
                    persisted.ActiveTabId,
                    WorkspaceTabSwitchReason.Loaded,
                    persist: false,
                    raiseActivatedEvent: raiseActivatedEvent);
                return;
            }
        }

        _hadPersistedTabsForActiveProject = false;
        ResetToSingleDefaultTabInternal(
            WorkspaceTabSwitchReason.Loaded,
            persist: false,
            clearClosedHistory: false,
            raiseActivatedEvent: raiseActivatedEvent);
    }

    public bool RestoreFromContexts(
        IEnumerable<WorkspaceTabContext> contexts,
        string? activeTabId,
        bool persist = true,
        bool raiseActivatedEvent = true)
    {
        ThrowIfDisposed();
        if (contexts == null)
        {
            return false;
        }

        var materialized = contexts.Where(static c => c != null).ToList();
        if (materialized.Count == 0)
        {
            return false;
        }

        RestoreFromContextsInternal(
            materialized,
            activeTabId,
            WorkspaceTabSwitchReason.Restored,
            persist: persist,
            raiseActivatedEvent: raiseActivatedEvent);
        return true;
    }

    public void ResetToSingleDefaultTab(bool persist = false, bool clearClosedHistory = true)
    {
        ThrowIfDisposed();
        ResetToSingleDefaultTabInternal(
            WorkspaceTabSwitchReason.Reset,
            persist: persist,
            clearClosedHistory: clearClosedHistory,
            raiseActivatedEvent: true);
    }

    public List<WorkspaceTabContext> ExportTabContexts()
    {
        var list = new List<WorkspaceTabContext>(_tabs.Count);
        for (var i = 0; i < _tabs.Count; i++)
        {
            list.Add(_tabs[i].ToContext());
        }

        return list;
    }

    public void SaveToStore()
    {
        if (_disposed || _store == null)
        {
            return;
        }

        if (!ShouldPersistState && !_hadPersistedTabsForActiveProject)
        {
            _hasPendingPersist = false;
            FlushPendingSave();
            return;
        }

        var projectKey = _activeProjectKey;
        var contexts = ExportTabContexts();
        var activeTabId = ActiveTabId;
        _hadPersistedTabsForActiveProject = ShouldPersistState;
        _hasPendingPersist = false;

        // Drop any superseded queued snapshot for this project and drain any in-flight write
        // so synchronous SaveToStore callers always observe the exact latest state on disk immediately.
        Task? activeTask;
        lock (_saveSync)
        {
            if (_pendingSaveSnapshot != null
                && string.Equals(_pendingSaveSnapshot.ProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
            {
                _pendingSaveSnapshot = null;
            }

            _saveDueTickMs = 0;
            try { _saveDelayCts?.Cancel(); } catch (ObjectDisposedException) { }
            activeTask = _backgroundSaveTask;
        }

        activeTask?.GetAwaiter().GetResult();
        _store.SaveProjectWorkspaceTabsState(projectKey, contexts, activeTabId);
    }

    public void ScheduleSaveToStore()
    {
        if (_disposed || _store == null)
        {
            return;
        }

        if (!ShouldPersistState && !_hadPersistedTabsForActiveProject)
        {
            _hasPendingPersist = false;
            return;
        }

        var snapshot = new PendingTabSaveSnapshot(_activeProjectKey, ExportTabContexts(), ActiveTabId);
        _hadPersistedTabsForActiveProject = ShouldPersistState;
        _hasPendingPersist = false;

        lock (_saveSync)
        {
            if (_disposed)
            {
                return;
            }

            _pendingSaveSnapshot = snapshot;
            var delayMs = (long)Math.Max(0, _saveDebounceDelay.TotalMilliseconds);
            _saveDueTickMs = Environment.TickCount64 + delayMs;
            if (_backgroundSaveTask == null || _backgroundSaveTask.IsCompleted)
            {
                _backgroundSaveTask = Task.Run(RunBackgroundSaveLoopAsync);
            }
        }
    }

    public void FlushPendingSave()
    {
        if (_store == null)
        {
            return;
        }

        Task? activeTask;
        lock (_saveSync)
        {
            _saveDueTickMs = 0;
            try { _saveDelayCts?.Cancel(); } catch (ObjectDisposedException) { }
            activeTask = _backgroundSaveTask;
        }

        activeTask?.GetAwaiter().GetResult();

        PendingTabSaveSnapshot? remaining;
        lock (_saveSync)
        {
            remaining = _pendingSaveSnapshot;
            _pendingSaveSnapshot = null;
        }

        if (remaining != null)
        {
            _store.SaveProjectWorkspaceTabsState(remaining.ProjectKey, remaining.Tabs, remaining.ActiveTabId);
        }
    }

    private async Task RunBackgroundSaveLoopAsync()
    {
        while (true)
        {
            CancellationToken delayToken;
            long remainingMs;
            lock (_saveSync)
            {
                if (_pendingSaveSnapshot == null)
                {
                    _backgroundSaveTask = null;
                    return;
                }

                remainingMs = _saveDueTickMs - Environment.TickCount64;
                if (remainingMs > 0)
                {
                    _saveDelayCts?.Dispose();
                    _saveDelayCts = new CancellationTokenSource();
                    delayToken = _saveDelayCts.Token;
                }
                else
                {
                    delayToken = CancellationToken.None;
                }
            }

            if (remainingMs > 0)
            {
                try
                {
                    await Task.Delay((int)Math.Min(remainingMs, int.MaxValue), delayToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                continue;
            }

            PendingTabSaveSnapshot? toWrite;
            lock (_saveSync)
            {
                if (_pendingSaveSnapshot == null)
                {
                    _backgroundSaveTask = null;
                    return;
                }

                if (_saveDueTickMs - Environment.TickCount64 > 0)
                {
                    continue;
                }

                toWrite = _pendingSaveSnapshot;
                _pendingSaveSnapshot = null;
            }

            try
            {
                _store!.SaveProjectWorkspaceTabsState(toWrite.ProjectKey, toWrite.Tabs, toWrite.ActiveTabId);
                Interlocked.Increment(ref _completedBackgroundSaveCount);
            }
            catch (Exception)
            {
                // Avoid unobserved background exceptions on transient I/O errors during debounced persistence.
            }
        }
    }

    public IDisposable SuspendPersistence(bool persistOnDispose = true)
    {
        _persistenceSuspendDepth++;
        return new PersistenceSuspensionScope(this, persistOnDispose);
    }

    public bool CanCloseTab(WorkspaceTabItemViewModel? tab)
    {
        return tab != null && !tab.IsPinned && _tabs.Count > 1;
    }

    public bool HasOtherCloseableTabs(string? keepTabId)
    {
        if (string.IsNullOrWhiteSpace(keepTabId) || !_tabsById.TryGetValue(keepTabId.Trim(), out var keepTab))
        {
            return false;
        }

        var unpinnedCount = _tabs.Count - _pinnedCount;
        var otherUnpinned = unpinnedCount - (keepTab.IsPinned ? 0 : 1);
        return otherUnpinned > 0;
    }

    public bool HasCloseableTabsToRight(string? anchorTabId)
    {
        if (string.IsNullOrWhiteSpace(anchorTabId) || !_tabsById.TryGetValue(anchorTabId.Trim(), out var anchorTab))
        {
            return false;
        }

        var anchorIndex = ReferenceEquals(anchorTab, _activeTab) ? _activeTabIndex : _tabs.IndexOf(anchorTab);
        if (anchorIndex < 0)
        {
            return false;
        }

        return Math.Max(anchorIndex + 1, _pinnedCount) < _tabs.Count;
    }

    public WorkspaceTabItemViewModel? FindTabById(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return null;
        }

        return _tabsById.TryGetValue(tabId.Trim(), out var tab) ? tab : null;
    }

    public WorkspaceTabItemViewModel? FindTabByAssetUniqueId(string? assetUniqueId)
    {
        if (string.IsNullOrWhiteSpace(assetUniqueId))
        {
            return null;
        }

        return _tabsByAssetKey.TryGetValue(assetUniqueId.Trim(), out var tab) ? tab : null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        FlushPendingSave();

        _disposed = true;
        lock (_saveSync)
        {
            _saveDelayCts?.Dispose();
            _saveDelayCts = null;
        }
        _localization.CultureChanged -= OnLocalizationCultureChanged;
        NotifyCommandStates();
    }

    internal string GetLocalizedString(string key) => _localization.GetString(key);

    internal void NotifyTabAssetKeyChanged(WorkspaceTabItemViewModel tab, string previousKey, string currentKey)
    {
        if (string.Equals(previousKey, currentKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.IsNullOrEmpty(previousKey)
            && _tabsByAssetKey.TryGetValue(previousKey, out var mapped)
            && ReferenceEquals(mapped, tab))
        {
            _tabsByAssetKey.Remove(previousKey);
            ReindexAssetKeyFallback(previousKey, tab);
        }

        if (!string.IsNullOrEmpty(currentKey) && !_tabsByAssetKey.ContainsKey(currentKey))
        {
            _tabsByAssetKey[currentKey] = tab;
        }
    }

    private void InsertTabInternal(WorkspaceTabItemViewModel item, int index)
    {
        _tabs.Insert(index, item);
        _tabsById[item.TabId] = item;
        if (item.IsPinned)
        {
            _pinnedCount++;
        }

        if (_activeTab != null && index <= _activeTabIndex)
        {
            _activeTabIndex++;
        }

        var assetKey = item.GetLookupAssetKey();
        if (!string.IsNullOrEmpty(assetKey) && !_tabsByAssetKey.ContainsKey(assetKey))
        {
            _tabsByAssetKey[assetKey] = item;
        }
    }

    private void RemoveTabAtInternal(int index, WorkspaceTabItemViewModel item)
    {
        _tabs.RemoveAt(index);
        _tabsById.Remove(item.TabId);
        if (item.IsPinned)
        {
            _pinnedCount = Math.Max(0, _pinnedCount - 1);
        }

        var assetKey = item.GetLookupAssetKey();
        if (!string.IsNullOrEmpty(assetKey)
            && _tabsByAssetKey.TryGetValue(assetKey, out var mapped)
            && ReferenceEquals(mapped, item))
        {
            _tabsByAssetKey.Remove(assetKey);
            ReindexAssetKeyFallback(assetKey, item);
        }
    }

    private void ReindexAssetKeyFallback(string assetKey, WorkspaceTabItemViewModel excluded)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var candidate = _tabs[i];
            if (!ReferenceEquals(candidate, excluded)
                && string.Equals(candidate.GetLookupAssetKey(), assetKey, StringComparison.OrdinalIgnoreCase))
            {
                _tabsByAssetKey[assetKey] = candidate;
                return;
            }
        }
    }

    private void ActivateTabCore(
        WorkspaceTabItemViewModel target,
        WorkspaceTabSwitchReason reason,
        bool persist,
        bool raiseEvent,
        int knownTargetIndex = -1)
    {
        var previous = _activeTab;
        if (previous != null && !ReferenceEquals(previous, target))
        {
            BeforeActiveTabDeactivating?.Invoke(previous);
            previous.IsActive = false;
        }

        _activeTab = target;
        _activeTabIndex = knownTargetIndex >= 0 ? knownTargetIndex : _tabs.IndexOf(target);
        target.IsActive = true;
        target.LastActivatedUtc = DateTime.UtcNow;

        NotifyCollectionAndCommandState();

        if (persist)
        {
            PersistIfAllowed();
        }

        if (raiseEvent)
        {
            ActiveTabChanged?.Invoke(new WorkspaceTabSwitchEventArgs(previous, target, reason));
        }

        TabsStateChanged?.Invoke();
    }

    private void RestoreFromContextsInternal(
        IList<WorkspaceTabContext> rawContexts,
        string? activeTabId,
        WorkspaceTabSwitchReason reason,
        bool persist,
        bool raiseActivatedEvent)
    {
        var previous = _activeTab;
        if (previous != null)
        {
            BeforeActiveTabDeactivating?.Invoke(previous);
            previous.IsActive = false;
        }

        _tabs.Clear();
        _tabsById.Clear();
        _tabsByAssetKey.Clear();
        _activeTab = null;
        _activeTabIndex = -1;
        _pinnedCount = 0;

        // Keep pinned tabs grouped at the start while preserving relative ordering.
        var pinned = new List<WorkspaceTabContext>();
        var unpinned = new List<WorkspaceTabContext>(rawContexts.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawContexts.Count; i++)
        {
            var clean = rawContexts[i].Normalize();
            if (!seenIds.Add(clean.TabId))
            {
                clean.TabId = Guid.NewGuid().ToString("N");
                seenIds.Add(clean.TabId);
            }

            if (clean.IsPinned)
            {
                pinned.Add(clean);
            }
            else
            {
                unpinned.Add(clean);
            }
        }

        var ordered = new List<WorkspaceTabContext>(pinned.Count + unpinned.Count);
        ordered.AddRange(pinned);
        ordered.AddRange(unpinned);

        WorkspaceTabItemViewModel? desiredActive = null;
        var trimmedActiveId = (activeTabId ?? string.Empty).Trim();

        for (var i = 0; i < ordered.Count; i++)
        {
            var ctx = ordered[i];
            var wasMarkedActive = ctx.IsActive;
            ctx.IsActive = false;
            var vm = new WorkspaceTabItemViewModel(this, ctx);
            InsertTabInternal(vm, _tabs.Count);

            if (!string.IsNullOrEmpty(trimmedActiveId)
                && string.Equals(vm.TabId, trimmedActiveId, StringComparison.OrdinalIgnoreCase))
            {
                desiredActive = vm;
            }
            else if (desiredActive == null && wasMarkedActive)
            {
                desiredActive = vm;
            }
        }

        desiredActive ??= _tabs.Count > 0 ? _tabs[0] : null;
        if (desiredActive != null)
        {
            _activeTab = desiredActive;
            _activeTabIndex = _tabs.IndexOf(desiredActive);
            desiredActive.IsActive = true;
            desiredActive.LastActivatedUtc = DateTime.UtcNow;
        }

        NotifyCollectionAndCommandState();

        if (persist)
        {
            PersistIfAllowed();
        }

        if (raiseActivatedEvent)
        {
            ActiveTabChanged?.Invoke(new WorkspaceTabSwitchEventArgs(previous, _activeTab, reason));
        }

        TabsStateChanged?.Invoke();
    }

    private void ResetToSingleDefaultTabInternal(
        WorkspaceTabSwitchReason reason,
        bool persist,
        bool clearClosedHistory,
        bool raiseActivatedEvent)
    {
        var previous = _activeTab;
        _tabs.Clear();
        _tabsById.Clear();
        _tabsByAssetKey.Clear();
        _activeTab = null;
        _activeTabIndex = -1;
        _pinnedCount = 0;

        if (clearClosedHistory)
        {
            _closedTabs.Clear();
        }

        var defaultTab = new WorkspaceTabItemViewModel(this, new WorkspaceTabContext
        {
            TabId = Guid.NewGuid().ToString("N"),
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = WorkspaceRightTab.Preview,
            IsActive = true,
            OpenedUtc = DateTime.UtcNow,
            LastActivatedUtc = DateTime.UtcNow
        });

        InsertTabInternal(defaultTab, 0);
        _activeTab = defaultTab;
        _activeTabIndex = 0;

        NotifyCollectionAndCommandState();

        if (persist)
        {
            PersistIfAllowed();
        }

        if (raiseActivatedEvent)
        {
            ActiveTabChanged?.Invoke(new WorkspaceTabSwitchEventArgs(previous, defaultTab, reason));
        }

        TabsStateChanged?.Invoke();
    }

    private int ResolveActiveTabIndex()
    {
        if (_activeTab == null)
        {
            return 0;
        }

        if (_activeTabIndex >= 0
            && _activeTabIndex < _tabs.Count
            && ReferenceEquals(_tabs[_activeTabIndex], _activeTab))
        {
            return _activeTabIndex;
        }

        _activeTabIndex = _tabs.IndexOf(_activeTab);
        return _activeTabIndex >= 0 ? _activeTabIndex : 0;
    }

    private void NotifyCollectionAndCommandState()
    {
        OnPropertyChanged(nameof(TabCount));
        OnPropertyChanged(nameof(ClosedTabCount));
        OnPropertyChanged(nameof(PinnedTabCount));
        OnPropertyChanged(nameof(ActiveTab));
        OnPropertyChanged(nameof(ActiveTabId));
        OnPropertyChanged(nameof(IsTabStripVisible));
        OnPropertyChanged(nameof(CanCloseActiveTab));
        OnPropertyChanged(nameof(CanCycleTabs));
        OnPropertyChanged(nameof(CanReopenClosedTab));
        OnPropertyChanged(nameof(CanCloseOtherTabs));
        OnPropertyChanged(nameof(CanCloseTabsToRight));
        NotifyCommandStates();
    }

    private void NotifyCommandStates()
    {
        OpenOrActivateTabCommand.NotifyCanExecuteChanged();
        OpenNewTabCommand.NotifyCanExecuteChanged();
        DuplicateActiveTabCommand.NotifyCanExecuteChanged();
        CloseTabCommand.NotifyCanExecuteChanged();
        CloseActiveTabCommand.NotifyCanExecuteChanged();
        CloseOtherTabsCommand.NotifyCanExecuteChanged();
        CloseOtherActiveTabsCommand.NotifyCanExecuteChanged();
        CloseTabsToRightCommand.NotifyCanExecuteChanged();
        CloseActiveTabsToRightCommand.NotifyCanExecuteChanged();
        TogglePinTabCommand.NotifyCanExecuteChanged();
        TogglePinActiveTabCommand.NotifyCanExecuteChanged();
        ActivateTabCommand.NotifyCanExecuteChanged();
        ActivateNextTabCommand.NotifyCanExecuteChanged();
        ActivatePreviousTabCommand.NotifyCanExecuteChanged();
        ReopenLastClosedTabCommand.NotifyCanExecuteChanged();
    }

    private void PersistIfAllowed()
    {
        if (!_autoPersist || _store == null || _disposed)
        {
            return;
        }

        if (_persistenceSuspendDepth > 0)
        {
            _hasPendingPersist = true;
            return;
        }

        ScheduleSaveToStore();
    }

    private void EndPersistenceSuspension(bool persistOnDispose)
    {
        if (_persistenceSuspendDepth > 0)
        {
            _persistenceSuspendDepth--;
        }

        if (_persistenceSuspendDepth == 0 && persistOnDispose && _hasPendingPersist)
        {
            PersistIfAllowed();
        }
    }

    private void OnLocalizationCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            _tabs[i].RefreshLocalizedLabels();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(WorkspaceTabsViewModel));
        }
    }

    private sealed class PersistenceSuspensionScope : IDisposable
    {
        private readonly WorkspaceTabsViewModel _owner;
        private readonly bool _persistOnDispose;
        private bool _disposed;

        public PersistenceSuspensionScope(WorkspaceTabsViewModel owner, bool persistOnDispose)
        {
            _owner = owner;
            _persistOnDispose = persistOnDispose;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.EndPersistenceSuspension(_persistOnDispose);
        }
    }
}

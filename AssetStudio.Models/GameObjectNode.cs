using System;
using System.Collections.Generic;
using System.ComponentModel;
using AssetStudio;

namespace AssetStudio.Models;

public class GameObjectNode : INotifyPropertyChanged
{
    private const byte FlagIsChecked = 1 << 0;
    private const byte FlagIsExpanded = 1 << 1;
    private const byte FlagUpdatingChildren = 1 << 2;
    private const byte FlagIsPlaceholder = 1 << 3;
    private const byte FlagIsLazySceneRoot = 1 << 4;
    private const byte FlagIsSceneLoaded = 1 << 5;
    private const byte FlagIsSceneLoading = 1 << 6;

    private static readonly IReadOnlyList<GameObjectNode> EmptyChildren = Array.Empty<GameObjectNode>();
    private static readonly PropertyChangedEventArgs SubtitleChangedArgs = new(nameof(Subtitle));
    private static readonly PropertyChangedEventArgs HasSubtitleChangedArgs = new(nameof(HasSubtitle));
    private static readonly PropertyChangedEventArgs IsPlaceholderChangedArgs = new(nameof(IsPlaceholder));
    private static readonly PropertyChangedEventArgs ShowCheckBoxChangedArgs = new(nameof(ShowCheckBox));
    private static readonly PropertyChangedEventArgs NodeTextOpacityChangedArgs = new(nameof(NodeTextOpacity));
    private static readonly PropertyChangedEventArgs IsLazySceneRootChangedArgs = new(nameof(IsLazySceneRoot));
    private static readonly PropertyChangedEventArgs IsSceneLoadedChangedArgs = new(nameof(IsSceneLoaded));
    private static readonly PropertyChangedEventArgs IsSceneLoadingChangedArgs = new(nameof(IsSceneLoading));
    private static readonly PropertyChangedEventArgs IsCheckedChangedArgs = new(nameof(IsChecked));
    private static readonly PropertyChangedEventArgs IsExpandedChangedArgs = new(nameof(IsExpanded));
    private static readonly PropertyChangedEventArgs ExpandGlyphChangedArgs = new(nameof(ExpandGlyph));
    private static readonly PropertyChangedEventArgs ChildrenChangedArgs = new(nameof(Children));
    private static readonly PropertyChangedEventArgs ChildCountChangedArgs = new(nameof(ChildCount));
    private static readonly PropertyChangedEventArgs HasExpandableChildrenChangedArgs = new(nameof(HasExpandableChildren));
    private static readonly PropertyChangedEventArgs ShowExpanderSpacerChangedArgs = new(nameof(ShowExpanderSpacer));
    private List<GameObjectNode>? children;
    private BulkObservableCollection<GameObjectNode>? observableChildren;
    private string? subtitle;
    private byte flags;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<GameObjectNode>? Expanded;
    public event Action<GameObjectNode>? ExpansionChanged;
    public event Action<GameObjectNode>? ChildrenChanged;

    public string Name { get; set; } = string.Empty;
    public GameObject? GameObject { get; set; }
    public GameObjectNode? Parent { get; private set; }
    public LazySceneDescriptor? LazyScene { get; set; }
    public long CachedGameObjectPathId { get; set; }
    public string? CachedSerializedFileName { get; set; }
    public bool IsCachedInactive { get; set; }
    public bool HasCachedRenderer { get; set; }
    public bool IsFromPersistentCache => GameObject == null && CachedGameObjectPathId != 0;

    public int Depth
    {
        get
        {
            int d = 0;
            var p = Parent;
            while (p != null && d < 128)
            {
                d++;
                p = p.Parent;
            }
            return d;
        }
    }

    public double IndentWidth => Depth * 16.0;
    public bool HasExpandableChildren => ChildCount > 0 || (IsLazySceneRoot && !IsSceneLoaded);
    public bool ShowExpanderSpacer => !HasExpandableChildren;
    public string ExpandGlyph => IsExpanded ? "▾" : "▸";

    public IReadOnlyList<GameObjectNode> Children => (IReadOnlyList<GameObjectNode>?)observableChildren ?? children ?? EmptyChildren;
    public int ChildCount => observableChildren?.Count ?? children?.Count ?? 0;

    public string Subtitle
    {
        get => subtitle ?? string.Empty;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(subtitle ?? string.Empty, normalized, StringComparison.Ordinal))
            {
                return;
            }

            subtitle = normalized.Length == 0 ? null : normalized;
            OnPropertyChanged(SubtitleChangedArgs);
            OnPropertyChanged(HasSubtitleChangedArgs);
        }
    }

    public bool HasSubtitle => !string.IsNullOrEmpty(subtitle);

    public bool IsPlaceholder
    {
        get => (flags & FlagIsPlaceholder) != 0;
        set
        {
            if (SetFlag(FlagIsPlaceholder, value))
            {
                OnPropertyChanged(IsPlaceholderChangedArgs);
                OnPropertyChanged(ShowCheckBoxChangedArgs);
                OnPropertyChanged(NodeTextOpacityChangedArgs);
            }
        }
    }

    public bool ShowCheckBox => !IsPlaceholder;

    public bool IsInactiveGameObject => (GameObject != null && !GameObject.m_IsActive) || (GameObject == null && IsCachedInactive);

    public double NodeTextOpacity => (IsPlaceholder || IsInactiveGameObject) ? 0.58 : 1.0;

    public bool IsLazySceneRoot
    {
        get => (flags & FlagIsLazySceneRoot) != 0;
        set
        {
            if (SetFlag(FlagIsLazySceneRoot, value))
            {
                OnPropertyChanged(IsLazySceneRootChangedArgs);
            }
        }
    }

    public bool IsSceneLoaded
    {
        get => (flags & FlagIsSceneLoaded) != 0;
        set
        {
            if (SetFlag(FlagIsSceneLoaded, value))
            {
                OnPropertyChanged(IsSceneLoadedChangedArgs);
            }
        }
    }

    public bool IsSceneLoading
    {
        get => (flags & FlagIsSceneLoading) != 0;
        set
        {
            if (SetFlag(FlagIsSceneLoading, value))
            {
                OnPropertyChanged(IsSceneLoadingChangedArgs);
            }
        }
    }

    public bool IsChecked
    {
        get => (flags & FlagIsChecked) != 0;
        set
        {
            if (!SetFlag(FlagIsChecked, value)) return;
            OnPropertyChanged(IsCheckedChangedArgs);

            if ((flags & FlagUpdatingChildren) != 0) return;
            var currentChildren = Children;
            for (var i = 0; i < currentChildren.Count; i++)
            {
                var child = currentChildren[i];
                if (!child.IsPlaceholder)
                {
                    child.SetCheckedFromParent(value);
                }
            }
        }
    }

    public bool IsExpanded
    {
        get => (flags & FlagIsExpanded) != 0;
        set
        {
            if (!SetFlag(FlagIsExpanded, value)) return;
            OnPropertyChanged(IsExpandedChangedArgs);
            OnPropertyChanged(ExpandGlyphChangedArgs);
            if (value)
            {
                Expanded?.Invoke(this);
            }
            ExpansionChanged?.Invoke(this);
        }
    }

    /// <summary>
    /// Opts this node into observable child collection notifications (used on lazy-expandable scene roots
    /// without adding allocation overhead to eager 50k+ GameObject trees).
    /// </summary>
    public void EnableDynamicChildren()
    {
        if (observableChildren != null)
        {
            return;
        }

        observableChildren = children != null
            ? new BulkObservableCollection<GameObjectNode>(children)
            : new BulkObservableCollection<GameObjectNode>();
        children = null;
        OnPropertyChanged(ChildrenChangedArgs);
    }

    public void AddChild(GameObjectNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        child.Parent = this;
        if (observableChildren != null)
        {
            observableChildren.Add(child);
            OnPropertyChanged(ChildCountChangedArgs);
            return;
        }

        children ??= new List<GameObjectNode>();
        children.Add(child);
    }

    public void ReplaceChildren(IReadOnlyList<GameObjectNode> newChildren)
    {
        ArgumentNullException.ThrowIfNull(newChildren);

        var previous = Children;
        for (var i = 0; i < previous.Count; i++)
        {
            if (ReferenceEquals(previous[i].Parent, this))
            {
                previous[i].Parent = null;
            }
        }

        for (var i = 0; i < newChildren.Count; i++)
        {
            newChildren[i].Parent = this;
        }

        if (observableChildren != null)
        {
            observableChildren.ReplaceAll(newChildren);
            OnPropertyChanged(ChildCountChangedArgs);
            OnPropertyChanged(HasExpandableChildrenChangedArgs);
            OnPropertyChanged(ShowExpanderSpacerChangedArgs);
            ChildrenChanged?.Invoke(this);
            return;
        }

        observableChildren = new BulkObservableCollection<GameObjectNode>(newChildren);
        children = null;
        OnPropertyChanged(ChildrenChangedArgs);
        OnPropertyChanged(ChildCountChangedArgs);
        OnPropertyChanged(HasExpandableChildrenChangedArgs);
        OnPropertyChanged(ShowExpanderSpacerChangedArgs);
        ChildrenChanged?.Invoke(this);
    }

    public void ExpandAncestors()
    {
        var node = Parent;
        while (node != null)
        {
            node.IsExpanded = true;
            node = node.Parent;
        }
    }

    private void SetCheckedFromParent(bool value)
    {
        flags |= FlagUpdatingChildren;
        IsChecked = value;
        flags = (byte)(flags & ~FlagUpdatingChildren);

        var currentChildren = Children;
        for (var i = 0; i < currentChildren.Count; i++)
        {
            var child = currentChildren[i];
            if (!child.IsPlaceholder)
            {
                child.SetCheckedFromParent(value);
            }
        }
    }

    private bool SetFlag(byte mask, bool value)
    {
        var had = (flags & mask) != 0;
        if (had == value)
        {
            return false;
        }

        flags = value ? (byte)(flags | mask) : (byte)(flags & ~mask);
        return true;
    }

    private void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        PropertyChanged?.Invoke(this, args);
    }
}

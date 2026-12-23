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
    private static readonly PropertyChangedEventArgs DepthChangedArgs = new(nameof(Depth));
    private static readonly PropertyChangedEventArgs IndentWidthChangedArgs = new(nameof(IndentWidth));
    private static readonly PropertyChangedEventArgs NameChangedArgs = new(nameof(Name));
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
    private int _cachedDepth;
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

    public int Depth => _cachedDepth;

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

    public void UpdatePlaceholderText(string text)
    {
        var normalized = text ?? string.Empty;
        if (string.Equals(Name, normalized, StringComparison.Ordinal))
        {
            return;
        }

        Name = normalized;
        OnPropertyChanged(NameChangedArgs);
    }

    public bool IsChecked
    {
        get => (flags & FlagIsChecked) != 0;
        set
        {
            if (!SetFlag(FlagIsChecked, value)) return;
            OnPropertyChanged(IsCheckedChangedArgs);

            if ((flags & FlagUpdatingChildren) != 0) return;
            PropagateCheckedIterative(value);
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
        if (!child.SetParentAndDepth(this))
        {
            return;
        }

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
            var prev = previous[i];
            if (ReferenceEquals(prev.Parent, this))
            {
                prev.SetParentAndDepth(null);
            }
        }

        var acceptedChildren = newChildren;
        List<GameObjectNode>? filteredChildren = null;
        for (var i = 0; i < newChildren.Count; i++)
        {
            var next = newChildren[i];
            if (next.SetParentAndDepth(this))
            {
                filteredChildren?.Add(next);
            }
            else if (filteredChildren == null)
            {
                filteredChildren = new List<GameObjectNode>(newChildren.Count - 1);
                for (var j = 0; j < i; j++)
                {
                    filteredChildren.Add(newChildren[j]);
                }
            }
        }

        if (filteredChildren != null)
        {
            acceptedChildren = filteredChildren;
        }

        if (observableChildren != null)
        {
            observableChildren.ReplaceAll(acceptedChildren);
            OnPropertyChanged(ChildCountChangedArgs);
            OnPropertyChanged(HasExpandableChildrenChangedArgs);
            OnPropertyChanged(ShowExpanderSpacerChangedArgs);
            ChildrenChanged?.Invoke(this);
            return;
        }

        observableChildren = new BulkObservableCollection<GameObjectNode>(acceptedChildren);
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

    private bool SetParentAndDepth(GameObjectNode? newParent)
    {
        if (ReferenceEquals(newParent, this))
        {
            return false;
        }

        if (newParent != null && ChildCount > 0 && WouldCreateCycle(newParent))
        {
            return false;
        }

        Parent = newParent;
        var targetDepth = newParent != null ? newParent._cachedDepth + 1 : 0;
        if (_cachedDepth != targetDepth)
        {
            UpdateDepthIterative(targetDepth);
        }

        return true;
    }

    private bool WouldCreateCycle(GameObjectNode candidateParent)
    {
        var slow = candidateParent.Parent;
        var fast = slow?.Parent;
        while (slow != null)
        {
            if (ReferenceEquals(slow, this) || ReferenceEquals(fast, this))
            {
                return true;
            }

            if (ReferenceEquals(slow, fast))
            {
                break;
            }

            slow = slow.Parent;
            fast = fast?.Parent?.Parent;
        }

        return false;
    }

    private void UpdateDepthIterative(int rootDepth)
    {
        _cachedDepth = rootDepth;
        if (PropertyChanged != null)
        {
            OnPropertyChanged(DepthChangedArgs);
            OnPropertyChanged(IndentWidthChangedArgs);
        }

        if (ChildCount == 0)
        {
            return;
        }

        var stack = new Stack<(GameObjectNode Node, int Depth)>();
        var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance) { this };
        var rootChildren = Children;
        for (var i = 0; i < rootChildren.Count; i++)
        {
            var child = rootChildren[i];
            if (visited.Add(child))
            {
                stack.Push((child, rootDepth + 1));
            }
        }

        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            if (node._cachedDepth == depth)
            {
                continue;
            }

            node._cachedDepth = depth;
            if (node.PropertyChanged != null)
            {
                node.OnPropertyChanged(DepthChangedArgs);
                node.OnPropertyChanged(IndentWidthChangedArgs);
            }

            var nodeChildren = node.Children;
            for (var i = 0; i < nodeChildren.Count; i++)
            {
                var child = nodeChildren[i];
                if (visited.Add(child))
                {
                    stack.Push((child, depth + 1));
                }
            }
        }
    }

    private void PropagateCheckedIterative(bool value)
    {
        var rootChildren = Children;
        if (rootChildren.Count == 0)
        {
            return;
        }

        var rootExpanded = IsExpanded;
        var stack = new Stack<(GameObjectNode Node, bool BranchExpanded)>(rootChildren.Count);
        var visited = new HashSet<GameObjectNode>(ReferenceEqualityComparer.Instance) { this };
        for (var i = rootChildren.Count - 1; i >= 0; i--)
        {
            var child = rootChildren[i];
            if (!child.IsPlaceholder && visited.Add(child))
            {
                stack.Push((child, rootExpanded));
            }
        }

        while (stack.Count > 0)
        {
            var (node, branchExpanded) = stack.Pop();
            node.flags |= FlagUpdatingChildren;
            try
            {
                var changed = node.SetFlag(FlagIsChecked, value);
                if (changed && branchExpanded)
                {
                    node.OnPropertyChanged(IsCheckedChangedArgs);
                }
            }
            finally
            {
                node.flags = (byte)(node.flags & ~FlagUpdatingChildren);
            }

            var nextChildren = node.Children;
            if (nextChildren.Count == 0)
            {
                continue;
            }

            var childBranchExpanded = branchExpanded && node.IsExpanded;
            for (var i = nextChildren.Count - 1; i >= 0; i--)
            {
                var nextChild = nextChildren[i];
                if (!nextChild.IsPlaceholder && visited.Add(nextChild))
                {
                    stack.Push((nextChild, childBranchExpanded));
                }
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

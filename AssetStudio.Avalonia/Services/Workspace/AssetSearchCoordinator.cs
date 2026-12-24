#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.Workspace
{
    internal interface IAssetSearchHost
    {
        SceneHierarchyViewModel SceneHierarchy { get; }
        IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes { get; }
        List<GameObjectNode> TreeSearchResults { get; }
        int NextGameObjectSearchIndex { get; set; }

        string? GetCurrentSearchQueryText();
        Task EnsureContainersIndexBuiltAsync(bool forceRebuild);
        void StatusStripUpdate(string text);
        void SelectAndScrollToSceneNode(GameObjectNode node);
    }

    internal sealed class AssetSearchCoordinator
    {
        private readonly IAssetSearchHost _host;

        public AssetSearchCoordinator(IAssetSearchHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        internal SceneTreeSearchSession SearchSession => _host.SceneHierarchy.SearchSession;

        internal GameObjectNode[]? AppliedMatches
        {
            get => _host.SceneHierarchy.AppliedMatchesArray;
            set
            {
                if (value == null)
                {
                    _host.SceneHierarchy.InvalidateSearchCache();
                }
            }
        }

        public void ResetSceneTreeSearchState()
        {
            _host.SceneHierarchy.SearchSession.Invalidate();
            _host.SceneHierarchy.InvalidateSearchCache();
            _host.TreeSearchResults.Clear();
            _host.NextGameObjectSearchIndex = 0;
        }

        public void HandleSearchTextChanged(string? rawQuery)
        {
            var query = rawQuery ?? string.Empty;
            _host.SceneHierarchy.SearchQuery = query;
            ResetSceneTreeSearchState();

            if (_host.SceneHierarchy.IsContainersMode && string.IsNullOrWhiteSpace(query))
            {
                _host.SceneHierarchy.ClearContainerFilter();
            }
        }

        public Task ExecuteSearchAsync(string? rawQuery) =>
            ExecuteSearchCoreAsync(rawQuery, forward: true);

        public Task ExecuteSearchPreviousAsync(string? rawQuery) =>
            ExecuteSearchCoreAsync(rawQuery, forward: false);

        private async Task ExecuteSearchCoreAsync(string? rawQuery, bool forward)
        {
            var searchText = rawQuery?.Trim();

            if (_host.SceneHierarchy.IsContainersMode)
            {
                await _host.EnsureContainersIndexBuiltAsync(forceRebuild: false);
                if (string.IsNullOrEmpty(searchText))
                {
                    _host.SceneHierarchy.ClearContainerFilter();
                    return;
                }

                var containerResult = await _host.SceneHierarchy.FilterContainersAsync(searchText);
                if (!string.IsNullOrEmpty(_host.SceneHierarchy.SearchStatusText))
                {
                    _host.StatusStripUpdate(_host.SceneHierarchy.SearchStatusText);
                }
                else if (containerResult.TotalMatchedAssets == 0)
                {
                    _host.StatusStripUpdate($"No container match for '{searchText}'.");
                }
                return;
            }

            if (string.IsNullOrEmpty(searchText))
            {
                return;
            }

            // Reset/reload paths clear treeSearchResults directly; treat that as a cache invalidation.
            var applied = AppliedMatches;
            if (applied != null && _host.TreeSearchResults.Count != applied.Length)
            {
                ResetSceneTreeSearchState();
            }

            var roots = _host.SceneHierarchy.Nodes.Count > 0
                ? (IReadOnlyList<GameObjectNode>)_host.SceneHierarchy.Nodes
                : _host.FallbackSceneTreeNodes;
            _host.SceneHierarchy.BindRootNodesReference(roots);
            if (!_host.SceneHierarchy.TryGetCachedMatches(searchText, out _) && !_host.SceneHierarchy.IsSearching)
            {
                _host.StatusStripUpdate($"Searching scene hierarchy for '{searchText}'...");
            }

            var selectedNode = forward
                ? await _host.SceneHierarchy.SearchNextAsync(searchText)
                : await _host.SceneHierarchy.SearchPreviousAsync(searchText);
            if (_host.SceneHierarchy.WasLastSearchSuperseded
                || !ReferenceEquals(roots, _host.SceneHierarchy.RootNodes)
                || !string.Equals(searchText, _host.GetCurrentSearchQueryText()?.Trim(), StringComparison.Ordinal))
            {
                return;
            }

            var currentMatches = _host.SceneHierarchy.AppliedMatchesArray;
            if (currentMatches != null)
            {
                ApplyTreeSearchMatches(currentMatches);
                _host.NextGameObjectSearchIndex = _host.SceneHierarchy.CurrentMatchIndex;
            }

            if (selectedNode == null)
            {
                if (!string.IsNullOrEmpty(_host.SceneHierarchy.SearchStatusText))
                {
                    _host.StatusStripUpdate(_host.SceneHierarchy.SearchStatusText);
                }
                return;
            }

            if (_host.SceneHierarchy.ContainsVisibleNode(selectedNode))
            {
                _host.SelectAndScrollToSceneNode(selectedNode);
            }
            _host.StatusStripUpdate(_host.SceneHierarchy.SearchStatusText);
        }

        public void ApplyTreeSearchMatches(GameObjectNode[] matches)
        {
            ArgumentNullException.ThrowIfNull(matches);

            var existing = _host.TreeSearchResults;
            if (existing.Count == matches.Length)
            {
                var identical = true;
                for (var i = 0; i < matches.Length; i++)
                {
                    if (!ReferenceEquals(existing[i], matches[i]))
                    {
                        identical = false;
                        break;
                    }
                }

                if (identical)
                {
                    return;
                }
            }

            existing.Clear();
            existing.AddRange(matches);
            _host.NextGameObjectSearchIndex = 0;
        }
    }
}

namespace AssetStudio.Avalonia
{
    internal sealed record NonResidentSceneSearchMatch(
        GameObjectNode SceneRoot,
        GameObjectNode MatchNode,
        string HierarchyPath,
        bool FromSqliteCache);

    /// <summary>
    /// Stack-safe scene hierarchy name search (iterative pre-order, same order as the legacy recursive DFS).
    /// </summary>
    internal static class SceneTreeSearch
    {
        private const int CancellationCheckMask = 1023;

        internal static bool IsNonResidentLazySceneRoot(GameObjectNode? node) =>
            node is { IsLazySceneRoot: true, IsSceneLoaded: false, LazyScene: not null };

        internal static GameObjectNode[] FindMatches(IReadOnlyList<GameObjectNode> roots, string query, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(roots);
            ArgumentNullException.ThrowIfNull(query);

            var results = new List<GameObjectNode>();
            var stack = new Stack<GameObjectNode>();
            for (int r = roots.Count - 1; r >= 0; r--)
            {
                stack.Push(roots[r]);
            }

            var visited = 0;
            while (stack.Count > 0)
            {
                if ((++visited & CancellationCheckMask) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var node = stack.Pop();
                if (node.IsPlaceholder)
                {
                    continue;
                }

                if (node.Name is { } name && name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(node);
                }

                var children = node.Children;
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return results.ToArray();
        }

        internal static GameObjectNode[] FindMatches(
            IReadOnlyList<GameObjectNode> roots,
            string query,
            CancellationToken cancellationToken,
            Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>>? nonResidentSceneResolver,
            out Dictionary<GameObjectNode, NonResidentSceneSearchMatch>? nonResidentMatchOwners)
        {
            if (nonResidentSceneResolver == null)
            {
                nonResidentMatchOwners = null;
                return FindMatches(roots, query, cancellationToken);
            }

            ArgumentNullException.ThrowIfNull(roots);
            ArgumentNullException.ThrowIfNull(query);

            var results = new List<GameObjectNode>();
            Dictionary<GameObjectNode, NonResidentSceneSearchMatch>? owners = null;
            var stack = new Stack<GameObjectNode>();
            for (int r = roots.Count - 1; r >= 0; r--)
            {
                stack.Push(roots[r]);
            }

            var visited = 0;
            while (stack.Count > 0)
            {
                if ((++visited & CancellationCheckMask) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var node = stack.Pop();
                if (node.IsPlaceholder)
                {
                    continue;
                }

                if (node.Name is { } name && name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(node);
                }

                if (IsNonResidentLazySceneRoot(node))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var nonResidentMatches = nonResidentSceneResolver(node, query, cancellationToken);
                    for (int m = 0; m < nonResidentMatches.Count; m++)
                    {
                        var match = nonResidentMatches[m];
                        if (match?.MatchNode == null || match.MatchNode.IsPlaceholder)
                        {
                            continue;
                        }

                        results.Add(match.MatchNode);
                        owners ??= new Dictionary<GameObjectNode, NonResidentSceneSearchMatch>(ReferenceEqualityComparer.Instance);
                        owners[match.MatchNode] = match;
                    }

                    continue;
                }

                var children = node.Children;
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            nonResidentMatchOwners = owners;
            return results.ToArray();
        }

        internal static List<NonResidentSceneSearchMatch> FindMatchesInCachedHierarchy(
            GameObjectNode sceneRoot,
            IReadOnlyList<GameObjectNode> cachedRoots,
            string query,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(sceneRoot);
            ArgumentNullException.ThrowIfNull(cachedRoots);
            ArgumentNullException.ThrowIfNull(query);

            var matches = new List<NonResidentSceneSearchMatch>();
            if (cachedRoots.Count == 0)
            {
                return matches;
            }

            var stack = new Stack<(GameObjectNode Node, string ParentPath)>(Math.Min(cachedRoots.Count, 256));
            var sceneName = sceneRoot.Name ?? string.Empty;
            for (int r = cachedRoots.Count - 1; r >= 0; r--)
            {
                var root = cachedRoots[r];
                if (root != null && !root.IsPlaceholder)
                {
                    stack.Push((root, sceneName));
                }
            }

            var visited = 0;
            while (stack.Count > 0)
            {
                if ((++visited & CancellationCheckMask) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var (node, parentPath) = stack.Pop();
                if (node.IsPlaceholder)
                {
                    continue;
                }

                var nodeName = node.Name ?? string.Empty;
                var currentPath = string.IsNullOrEmpty(parentPath)
                    ? nodeName
                    : (string.IsNullOrEmpty(nodeName) ? parentPath : $"{parentPath}/{nodeName}");

                if (nodeName.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    var detached = new GameObjectNode
                    {
                        Name = nodeName,
                        Subtitle = !string.IsNullOrEmpty(node.Subtitle)
                            ? node.Subtitle
                            : $"[{sceneName} • cached]",
                        LazyScene = sceneRoot.LazyScene,
                        CachedGameObjectPathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId,
                        CachedSerializedFileName = node.GameObject?.assetsFile?.fileName
                            ?? node.CachedSerializedFileName
                            ?? sceneRoot.LazyScene?.SerializedFileName,
                        IsCachedInactive = node.IsInactiveGameObject,
                        HasCachedRenderer = node.GameObject != null
                            ? (node.GameObject.m_MeshRenderer != null || node.GameObject.m_SkinnedMeshRenderer != null)
                            : node.HasCachedRenderer
                    };

                    matches.Add(new NonResidentSceneSearchMatch(
                        sceneRoot,
                        detached,
                        currentPath,
                        FromSqliteCache: true));
                }

                var children = node.Children;
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (child != null && !child.IsPlaceholder)
                    {
                        stack.Push((child, currentPath));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return matches;
        }
    }

    /// <summary>
    /// Latest-wins background scene search with a per-(query, tree generation) match cache, so
    /// cycling through matches with repeated Enter presses never re-traverses the hierarchy.
    /// Tree generation = identity of the root list plus its root count (reload swaps the list,
    /// reset clears it in place). Callers on the UI thread; internally synchronized for tests.
    /// </summary>
    internal sealed class SceneTreeSearchSession : IDisposable
    {
        private readonly object gate = new();
        private CancellationTokenSource? activeCts;
        private bool _disposed;
        private long currentStructureVersion;
        private Task<GameObjectNode[]?>? activeTask;
        private string? activeQuery;
        private IReadOnlyList<GameObjectNode>? activeRoots;
        private int activeRootCount;
        private long activeStructureVersion;

        private bool hasCache;
        private string? cachedQuery;
        private IReadOnlyList<GameObjectNode>? cachedRoots;
        private int cachedRootCount;
        private long cachedStructureVersion;
        private GameObjectNode[] cachedMatches = Array.Empty<GameObjectNode>();
        private Dictionary<GameObjectNode, NonResidentSceneSearchMatch>? cachedNonResidentOwners;
        private Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>>? nonResidentSceneResolver;

        private int traversalCount;

        /// <summary>Number of full hierarchy traversals started (diagnostics/tests).</summary>
        public int TraversalCount => Volatile.Read(ref traversalCount);

        internal Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>>? NonResidentSceneResolver
        {
            get
            {
                lock (gate)
                {
                    return nonResidentSceneResolver;
                }
            }
            set => SetNonResidentSceneResolver(value);
        }

        internal void SetNonResidentSceneResolver(
            Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>>? resolver)
        {
            lock (gate)
            {
                if (ReferenceEquals(nonResidentSceneResolver, resolver))
                {
                    return;
                }

                nonResidentSceneResolver = resolver;
                currentStructureVersion++;
                CancelActiveLocked();
                ClearCacheLocked();
            }
        }

        internal bool TryGetNonResidentMatchInfo(GameObjectNode? node, out NonResidentSceneSearchMatch? info)
        {
            if (node == null)
            {
                info = null;
                return false;
            }

            lock (gate)
            {
                if (cachedNonResidentOwners != null && cachedNonResidentOwners.TryGetValue(node, out info))
                {
                    return true;
                }
            }

            info = null;
            return false;
        }

        internal void RememberNonResidentMatchOwner(GameObjectNode node, NonResidentSceneSearchMatch info)
        {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(info);

            lock (gate)
            {
                cachedNonResidentOwners ??= new Dictionary<GameObjectNode, NonResidentSceneSearchMatch>(ReferenceEqualityComparer.Instance);
                cachedNonResidentOwners[node] = info;
            }
        }

        internal void UpdateCachedMatches(GameObjectNode[] previous, GameObjectNode[] updated)
        {
            ArgumentNullException.ThrowIfNull(previous);
            ArgumentNullException.ThrowIfNull(updated);

            lock (gate)
            {
                if (hasCache && ReferenceEquals(cachedMatches, previous))
                {
                    cachedMatches = updated;
                }
            }
        }

        public bool IsSearching
        {
            get
            {
                lock (gate)
                {
                    return activeCts != null;
                }
            }
        }

        internal long CurrentStructureVersion
        {
            get
            {
                lock (gate)
                {
                    return currentStructureVersion;
                }
            }
        }

        public bool TryGetCached(IReadOnlyList<GameObjectNode> roots, string query, out GameObjectNode[] matches)
        {
            lock (gate)
            {
                return TryGetCachedLocked(roots, query, currentStructureVersion, out matches);
            }
        }

        internal bool TryGetCached(
            IReadOnlyList<GameObjectNode> roots,
            string query,
            long treeStructureVersion,
            out GameObjectNode[] matches)
        {
            lock (gate)
            {
                return TryGetCachedLocked(roots, query, treeStructureVersion, out matches);
            }
        }

        private bool TryGetCachedLocked(
            IReadOnlyList<GameObjectNode> roots,
            string query,
            long treeStructureVersion,
            out GameObjectNode[] matches)
        {
            if (hasCache
                && treeStructureVersion == currentStructureVersion
                && ReferenceEquals(roots, cachedRoots)
                && roots.Count == cachedRootCount
                && treeStructureVersion == cachedStructureVersion
                && string.Equals(query, cachedQuery, StringComparison.Ordinal))
            {
                matches = cachedMatches;
                return true;
            }

            matches = Array.Empty<GameObjectNode>();
            return false;
        }

        /// <summary>Cancels any in-flight search and drops the cached matches.</summary>
        public void Invalidate()
        {
            lock (gate)
            {
                currentStructureVersion++;
                CancelActiveLocked();
                ClearCacheLocked();
            }
        }

        internal void NotifyStructureChanged()
        {
            lock (gate)
            {
                currentStructureVersion++;
                CancelActiveLocked();
                ClearCacheLocked();
            }
        }

        /// <summary>
        /// Returns the matches for <paramref name="query"/> (cached when possible), or <c>null</c> when
        /// the search was superseded by a newer query or invalidated. A concurrent request for the same
        /// (query, tree generation) joins the in-flight search instead of restarting it.
        /// </summary>
        public Task<GameObjectNode[]?> SearchAsync(IReadOnlyList<GameObjectNode> roots, string query)
        {
            ArgumentNullException.ThrowIfNull(roots);
            ArgumentNullException.ThrowIfNull(query);

            lock (gate)
            {
                return SearchAsyncLocked(roots, query, currentStructureVersion);
            }
        }

        internal Task<GameObjectNode[]?> SearchAsync(
            IReadOnlyList<GameObjectNode> roots,
            string query,
            long treeStructureVersion)
        {
            ArgumentNullException.ThrowIfNull(roots);
            ArgumentNullException.ThrowIfNull(query);

            lock (gate)
            {
                return SearchAsyncLocked(roots, query, treeStructureVersion);
            }
        }

        private Task<GameObjectNode[]?> SearchAsyncLocked(
            IReadOnlyList<GameObjectNode> roots,
            string query,
            long treeStructureVersion)
        {
            if (_disposed || treeStructureVersion != currentStructureVersion)
            {
                return Task.FromResult<GameObjectNode[]?>(null);
            }

            if (hasCache
                && ReferenceEquals(roots, cachedRoots)
                && roots.Count == cachedRootCount
                && treeStructureVersion == cachedStructureVersion
                && string.Equals(query, cachedQuery, StringComparison.Ordinal))
            {
                return Task.FromResult<GameObjectNode[]?>(cachedMatches);
            }

            if (activeTask != null
                && ReferenceEquals(roots, activeRoots)
                && roots.Count == activeRootCount
                && treeStructureVersion == activeStructureVersion
                && string.Equals(query, activeQuery, StringComparison.Ordinal))
            {
                return activeTask;
            }

            CancelActiveLocked();
            var cts = new CancellationTokenSource();
            var snapshot = new GameObjectNode[roots.Count];
            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i] = roots[i];
            }

            activeCts = cts;
            activeQuery = query;
            activeRoots = roots;
            activeRootCount = snapshot.Length;
            activeStructureVersion = treeStructureVersion;
            var resolver = nonResidentSceneResolver;
            var task = RunSearchAsync(cts, snapshot, roots, query, treeStructureVersion, resolver);
            if (ReferenceEquals(activeCts, cts))
            {
                activeTask = task;
            }

            return task;
        }

        private async Task<GameObjectNode[]?> RunSearchAsync(
            CancellationTokenSource cts,
            GameObjectNode[] snapshot,
            IReadOnlyList<GameObjectNode> roots,
            string query,
            long treeStructureVersion,
            Func<GameObjectNode, string, CancellationToken, IReadOnlyList<NonResidentSceneSearchMatch>>? resolver)
        {
            var token = cts.Token;
            try
            {
                Dictionary<GameObjectNode, NonResidentSceneSearchMatch>? matchOwners = null;
                var matches = await Task.Run(() =>
                {
                    Interlocked.Increment(ref traversalCount);
                    return resolver == null
                        ? SceneTreeSearch.FindMatches(snapshot, query, token)
                        : SceneTreeSearch.FindMatches(snapshot, query, token, resolver, out matchOwners);
                }, token).ConfigureAwait(true);

                lock (gate)
                {
                    if (token.IsCancellationRequested
                        || !ReferenceEquals(activeCts, cts)
                        || activeStructureVersion != treeStructureVersion
                        || currentStructureVersion != treeStructureVersion)
                    {
                        return null;
                    }

                    hasCache = true;
                    cachedQuery = query;
                    cachedRoots = roots;
                    cachedRootCount = snapshot.Length;
                    cachedStructureVersion = treeStructureVersion;
                    cachedMatches = matches;
                    cachedNonResidentOwners = matchOwners;
                    return matches;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(activeCts, cts))
                    {
                        activeCts = null;
                        activeTask = null;
                        activeQuery = null;
                        activeRoots = null;
                        activeRootCount = 0;
                        activeStructureVersion = 0;
                    }

                    // CancelActiveLocked cancels under gate and clears activeCts, so this
                    // finally block is the sole owner that disposes the source after Task.Run finishes.
                    cts.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CancelActiveLocked();
                ClearCacheLocked();
            }
        }

        private void ClearCacheLocked()
        {
            hasCache = false;
            cachedQuery = null;
            cachedRoots = null;
            cachedRootCount = 0;
            cachedStructureVersion = 0;
            cachedMatches = Array.Empty<GameObjectNode>();
            cachedNonResidentOwners = null;
        }

        private void CancelActiveLocked()
        {
            var cts = activeCts;
            activeCts = null;
            activeTask = null;
            activeQuery = null;
            activeRoots = null;
            activeRootCount = 0;
            activeStructureVersion = 0;
            cts?.Cancel();
        }
    }
}

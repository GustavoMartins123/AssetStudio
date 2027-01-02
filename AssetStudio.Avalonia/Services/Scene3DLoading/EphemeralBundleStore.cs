#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Caching;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class EphemeralBundleStore : IDisposable
{
    internal const int DefaultMaxOpenBundles = 10;
    internal const long DefaultMaxOpenBundleBytes = 128L * 1024 * 1024;
    internal const int StandaloneFileStreamAssetsLruFloor = 3;

    internal readonly record struct ResourceRegistration(BinaryReader Reader, string?[] Keys);
    private readonly record struct FailedDiskFingerprint(bool Exists, long Length, long LastWriteTimeUtcTicks);

    internal sealed class CachedBundleEntry : IDisposable
    {
        public required string FullDiskPath { get; init; }
        public List<SerializedFile> SerializedFiles { get; } = new(2);
        public List<Stream> Streams { get; } = new(1);
        public List<BinaryReader> ResourceReaders { get; } = new(2);
        public List<ResourceRegistration> ResourceRegistrations { get; } = new(2);
        public bool UsesWrapperManagerResources { get; set; }
        public AssetsManager? WrapperManager { get; set; }
        public bool IsStandaloneFileStreamAssets { get; set; }
        public long EstimatedMemoryBytes { get; set; }
        public long LastAccessTick;
        public int AccessCount;
        public bool InProtected;
        public LinkedListNode<CachedBundleEntry>? LruNode { get; set; }

        public void Dispose()
        {
            for (int i = 0; i < SerializedFiles.Count; i++)
            {
                var sf = SerializedFiles[i];
                try
                {
                    sf.ClearMaterializedObjects();
                    sf.reader?.Close();
                }
                catch
                {
                    // Best-effort cleanup of ephemeral serialized file reader.
                }
            }

            var closedReaders = new HashSet<BinaryReader>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < ResourceReaders.Count; i++)
            {
                var reader = ResourceReaders[i];
                if (reader != null && closedReaders.Add(reader))
                {
                    try { reader.Close(); } catch { }
                }
            }

            for (int i = 0; i < Streams.Count; i++)
            {
                try { Streams[i].Dispose(); } catch { }
            }

            var wrapperManager = WrapperManager;
            WrapperManager = null;
            if (wrapperManager != null)
            {
                try
                {
                    // Clean up wrapper-local readers, streams, and concurrency primitives
                    // without resetting process-global caches.
                    wrapperManager.Dispose(resetSharedState: false);
                }
                catch
                {
                    // Best-effort cleanup of wrapper-local ephemeral streams and resource readers.
                }
            }

            SerializedFiles.Clear();
            ResourceReaders.Clear();
            ResourceRegistrations.Clear();
            Streams.Clear();
            LruNode = null;
        }
    }

    private readonly AssetsManager _mainAssetsManager;
    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly Scene3DShaderOutcomeTracker _outcomes;
    private readonly Action<AssetsManager?> _onActiveManagerChanged;
    private readonly int _maxOpenBundles;
    private readonly long _maxOpenBundleBytes;

    // Strict lock acquisition order: _evictionLock -> _bundleTableLock -> activeManager.loadLock.
    private readonly ReaderWriterLockSlim _evictionLock = new(LockRecursionPolicy.NoRecursion);
    private int _evictionLockUsers = 1;
    private readonly object _bundleTableLock = new();
    private readonly Dictionary<string, CachedBundleEntry> _bundlesByDiskPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CachedBundleEntry>> _bundlesByFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedBundleEntry> _bundlesByDiskPathFast = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedBundleEntry[]> _bundlesByFileNameFast = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CachedBundleEntry> _probationList = new();
    private readonly LinkedList<CachedBundleEntry> _protectedList = new();
    private readonly Dictionary<string, TaskCompletionSource<object?>> _inFlightOpens = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedDiskPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FailedDiskFingerprint> _failedDiskFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _protectedBundlePaths = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _protectedBundleLeafNames = new(StringComparer.OrdinalIgnoreCase);

    private long _lruClock;
    private AssetsManager? _activeManager;
    private int _openBundleCount;
    private int _protectedOpenBundleCount;
    private long _openBundleEstimatedBytes;
    private long _openByteCapUsedBytes;
    private int _totalBundleOpenCount;
    private int _totalEvictedBundleCount;
    private volatile bool _disposed;

    public EphemeralBundleStore(
        AssetsManager mainAssetsManager,
        AssetDiskPathResolver diskPathResolver,
        Scene3DShaderOutcomeTracker outcomes,
        int maxOpenBundles,
        long maxOpenBundleBytes,
        Action<AssetsManager?> onActiveManagerChanged)
    {
        _mainAssetsManager = mainAssetsManager;
        _diskPathResolver = diskPathResolver;
        _outcomes = outcomes;
        _maxOpenBundles = maxOpenBundles;
        _maxOpenBundleBytes = maxOpenBundleBytes;
        _onActiveManagerChanged = onActiveManagerChanged;
    }

    public bool IsDisposed => _disposed;
    private bool UseSlru => _maxOpenBundles >= 4;
    public int OpenBundleCount => Volatile.Read(ref _openBundleCount);
    public long OpenBundleEstimatedBytes => Volatile.Read(ref _openBundleEstimatedBytes);
    public long OpenByteCapUsedBytes => Volatile.Read(ref _openByteCapUsedBytes);
    public long MaxOpenBundleBytes => _maxOpenBundleBytes;
    public int TotalBundleOpenCount => Volatile.Read(ref _totalBundleOpenCount);
    public int TotalEvictedBundleCount => Volatile.Read(ref _totalEvictedBundleCount);

    public void SetProtectedBundlePaths(IReadOnlyCollection<string>? bundlePaths)
    {
        if (_disposed)
        {
            return;
        }

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var leafNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (bundlePaths != null)
        {
            foreach (var rawPath in bundlePaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                bool hasDirectory = Path.IsPathRooted(rawPath)
                    || rawPath.IndexOf(Path.DirectorySeparatorChar) >= 0
                    || rawPath.IndexOf(Path.AltDirectorySeparatorChar) >= 0;
                if (hasDirectory)
                {
                    string fullPath = _diskPathResolver.GetFullPathCached(rawPath);
                    if (!string.IsNullOrWhiteSpace(fullPath))
                    {
                        normalized.Add(fullPath);
                    }
                }
                else
                {
                    string leaf = AssetDiskPathResolver.ExtractLeafFileName(rawPath);
                    if (!string.IsNullOrEmpty(leaf))
                    {
                        leafNames.Add(leaf);
                    }

                    string? resolvedDiskPath = _diskPathResolver.ResolveDiskPathForSerializedFileName(rawPath);
                    if (!string.IsNullOrWhiteSpace(resolvedDiskPath))
                    {
                        string fullPath = _diskPathResolver.GetFullPathCached(resolvedDiskPath);
                        if (!string.IsNullOrWhiteSpace(fullPath))
                        {
                            normalized.Add(fullPath);
                        }
                    }
                }
            }
        }

        lock (_bundleTableLock)
        {
            if (_disposed)
            {
                return;
            }

            _protectedBundlePaths = normalized;
            _protectedBundleLeafNames = leafNames;
            RecalculateProtectedOpenCountLocked();
            Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        }
    }

    private bool IsProtectedLocked(CachedBundleEntry entry)
    {
        if (_protectedBundlePaths.Count > 0 && _protectedBundlePaths.Contains(entry.FullDiskPath))
        {
            return true;
        }

        if (_protectedBundleLeafNames.Count == 0)
        {
            return false;
        }

        string entryLeaf = AssetDiskPathResolver.ExtractLeafFileName(entry.FullDiskPath);
        if (!string.IsNullOrEmpty(entryLeaf) && _protectedBundleLeafNames.Contains(entryLeaf))
        {
            return true;
        }

        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            string sfLeaf = AssetDiskPathResolver.ExtractLeafFileName(entry.SerializedFiles[i].fileName);
            if (!string.IsNullOrEmpty(sfLeaf) && _protectedBundleLeafNames.Contains(sfLeaf))
            {
                return true;
            }
        }

        return false;
    }

    private void RecalculateProtectedOpenCountLocked()
    {
        if ((_protectedBundlePaths.Count == 0 && _protectedBundleLeafNames.Count == 0) || _bundlesByDiskPath.Count == 0)
        {
            Volatile.Write(ref _protectedOpenBundleCount, 0);
            return;
        }

        int count = 0;
        foreach (var kvp in _bundlesByDiskPath)
        {
            if (IsProtectedLocked(kvp.Value))
            {
                count++;
            }
        }

        Volatile.Write(ref _protectedOpenBundleCount, count);
    }

    public int OpenStandaloneFileCount
    {
        get
        {
            lock (_bundleTableLock)
            {
                int count = 0;
                for (var node = _protectedList.First; node != null; node = node.Next)
                {
                    if (node.Value.IsStandaloneFileStreamAssets)
                    {
                        count++;
                    }
                }
                for (var node = _probationList.First; node != null; node = node.Next)
                {
                    if (node.Value.IsStandaloneFileStreamAssets)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    public bool IsDiskPathFailed(string fullPath)
    {
        lock (_bundleTableLock)
        {
            if (!_failedDiskPaths.Contains(fullPath))
            {
                return false;
            }

            if (_failedDiskFingerprints.TryGetValue(fullPath, out var recorded)
                && CaptureDiskFingerprint(fullPath) != recorded)
            {
                _failedDiskPaths.Remove(fullPath);
                _failedDiskFingerprints.Remove(fullPath);
                return false;
            }

            return true;
        }
    }

    private static FailedDiskFingerprint CaptureDiskFingerprint(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return new FailedDiskFingerprint(false, 0L, 0L);
            }
            return new FailedDiskFingerprint(true, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            return new FailedDiskFingerprint(false, -1L, -1L);
        }
    }

    private bool TryAddRefEvictionLock()
    {
        while (true)
        {
            int current = Volatile.Read(ref _evictionLockUsers);
            if (current <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _evictionLockUsers, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseEvictionLockRef()
    {
        if (Interlocked.Decrement(ref _evictionLockUsers) == 0)
        {
            _evictionLock.Dispose();
        }
    }

    public T ExecuteUnderReadLock<T>(Func<T> action, T disposedValue)
    {
        if (_disposed || !TryAddRefEvictionLock())
        {
            return disposedValue;
        }

        try
        {
            _evictionLock.EnterReadLock();
            try
            {
                if (_disposed)
                {
                    return disposedValue;
                }

                return action();
            }
            finally
            {
                _evictionLock.ExitReadLock();
            }
        }
        finally
        {
            ReleaseEvictionLockRef();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    public void ExecuteUnderReadLock(Action action)
    {
        if (_disposed || !TryAddRefEvictionLock())
        {
            return;
        }

        try
        {
            _evictionLock.EnterReadLock();
            try
            {
                if (_disposed)
                {
                    return;
                }

                action();
            }
            finally
            {
                _evictionLock.ExitReadLock();
            }
        }
        finally
        {
            ReleaseEvictionLockRef();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    public void TrimToCapacity()
    {
        if (_disposed)
        {
            return;
        }

        TryTrimLruToCapacity(blocking: true);
    }

    public void TryTrimToCapacityNonBlocking()
    {
        if (_disposed)
        {
            return;
        }

        TryTrimLruToCapacity(blocking: false);
    }

    public int ReleaseIdleStandaloneFileHeaders()
    {
        if (_disposed || !TryAddRefEvictionLock())
        {
            return 0;
        }

        List<CachedBundleEntry>? evictedEntries = null;
        List<Stream>? oldManagerStreams = null;
        int releasedStandaloneCount = 0;

        try
        {
            _evictionLock.EnterWriteLock();
            try
            {
                if (_disposed)
                {
                    return 0;
                }

                lock (_bundleTableLock)
                {
                    if (_disposed || (_probationList.Count == 0 && _protectedList.Count == 0))
                    {
                        return 0;
                    }

                    for (var node = _protectedList.First; node != null; node = node.Next)
                    {
                        if (node.Value.IsStandaloneFileStreamAssets && !IsProtectedLocked(node.Value))
                        {
                            evictedEntries ??= new List<CachedBundleEntry>(4);
                            evictedEntries.Add(node.Value);
                        }
                    }

                    for (var node = _probationList.First; node != null; node = node.Next)
                    {
                        if (node.Value.IsStandaloneFileStreamAssets && !IsProtectedLocked(node.Value))
                        {
                            evictedEntries ??= new List<CachedBundleEntry>(4);
                            evictedEntries.Add(node.Value);
                        }
                    }

                    if (evictedEntries == null || evictedEntries.Count == 0)
                    {
                        return 0;
                    }

                    releasedStandaloneCount = evictedEntries.Count;
                    for (int i = 0; i < releasedStandaloneCount; i++)
                    {
                        var victim = evictedEntries[i];
                        RemoveEntryFromSlruLocked(victim);
                        _bundlesByDiskPath.Remove(victim.FullDiskPath);
                        _bundlesByDiskPathFast.TryRemove(victim.FullDiskPath, out _);
                        UnregisterFileNameMappingsLocked(victim);
                        Interlocked.Add(ref _openBundleEstimatedBytes, -victim.EstimatedMemoryBytes);
                        Interlocked.Increment(ref _totalEvictedBundleCount);
                        CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Scene3D, reclaimedBytes: victim.EstimatedMemoryBytes);
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -victim.EstimatedMemoryBytes);
                    }

                    RebuildActiveManagerAfterEvictionLocked(evictedEntries, out oldManagerStreams);
                }
            }
            finally
            {
                _evictionLock.ExitWriteLock();
            }
        }
        finally
        {
            ReleaseEvictionLockRef();
            DisposeEvictedResources(evictedEntries, oldManagerStreams);
        }

        return releasedStandaloneCount;
    }

    public CachedBundleEntry? EnsureDiskFileLoaded(string diskPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = _diskPathResolver.GetFullPathCached(diskPath);

        // Lock-free hot hit fast path: skips _bundleTableLock entirely when bundle is already open.
        if (!_disposed && _bundlesByDiskPathFast.TryGetValue(fullPath, out var fastExisting))
        {
            TouchLruLockFree(fastExisting);
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Scene3D);
            return fastExisting;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<object?>? waitGate = null;
            TaskCompletionSource<object?>? ownedGate = null;
            AssetsManager activeManager;

            lock (_bundleTableLock)
            {
                if (_disposed)
                {
                    return null;
                }

                if (_failedDiskPaths.Contains(fullPath))
                {
                    if (!_failedDiskFingerprints.TryGetValue(fullPath, out var recordedFailure)
                        || CaptureDiskFingerprint(fullPath) == recordedFailure)
                    {
                        return null;
                    }
                    _failedDiskPaths.Remove(fullPath);
                    _failedDiskFingerprints.Remove(fullPath);
                }

                if (_bundlesByDiskPath.TryGetValue(fullPath, out var existing))
                {
                    TouchLruLocked(existing);
                    CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Scene3D);
                    return existing;
                }

                if (!_inFlightOpens.TryGetValue(fullPath, out waitGate))
                {
                    ownedGate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlightOpens[fullPath] = ownedGate;
                }

                activeManager = GetOrCreateActiveManagerLocked();
            }

            if (waitGate != null)
            {
                waitGate.Task.Wait(cancellationToken);
                continue;
            }

            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Scene3D);
            CachedBundleEntry? openedEntry = null;
            bool failed = false;
            try
            {
                openedEntry = OpenDiskFileIntoEntry(fullPath, activeManager);
            }
            catch (Exception ex)
            {
                failed = true;
                _outcomes.LogWarningOnce(
                    fullPath,
                    "ephemeral-open-failed",
                    $"Real shader ephemeral open failed for '{Path.GetFileName(fullPath)}': {ex.Message}");
            }
            finally
            {
                CachedBundleEntry? entryToDispose = null;
                try
                {
                    lock (_bundleTableLock)
                    {
                        try
                        {
                            if (_disposed)
                            {
                                entryToDispose = openedEntry;
                                openedEntry = null;
                            }
                            else if (openedEntry != null && openedEntry.SerializedFiles.Count > 0)
                            {
                                _failedDiskPaths.Remove(fullPath);
                                _failedDiskFingerprints.Remove(fullPath);
                                AttachOpenedEntryLocked(activeManager, openedEntry);
                            }
                            else
                            {
                                entryToDispose = openedEntry;
                                openedEntry = null;
                                if (failed)
                                {
                                    _failedDiskPaths.Add(fullPath);
                                    _failedDiskFingerprints[fullPath] = CaptureDiskFingerprint(fullPath);
                                }
                            }
                        }
                        catch
                        {
                            entryToDispose = openedEntry;
                            openedEntry = null;
                            _failedDiskPaths.Add(fullPath);
                            _failedDiskFingerprints[fullPath] = CaptureDiskFingerprint(fullPath);
                            throw;
                        }
                        finally
                        {
                            _inFlightOpens.Remove(fullPath);
                        }
                    }
                }
                finally
                {
                    ownedGate?.TrySetResult(null);
                    entryToDispose?.Dispose();
                }
            }

            return openedEntry;
        }
    }

    public CachedBundleEntry? EnsureSpecificExternalLoaded(
        SerializedFile sourceFile,
        int fileId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || sourceFile.m_Externals == null || fileId <= 0 || fileId > sourceFile.m_Externals.Count)
        {
            return null;
        }

        var external = sourceFile.m_Externals[fileId - 1];
        if (sourceFile.GetStandaloneExternalPath(external) is { } sibling)
        {
            return File.Exists(sibling) ? EnsureDiskFileLoaded(sibling, cancellationToken) : null;
        }

        return EnsureExternalIdentifierLoaded(external, sourceFile.originalPath, cancellationToken);
    }

    public CachedBundleEntry? EnsureExternalIdentifierLoaded(
        FileIdentifier? external,
        string? referrerOriginalPath,
        CancellationToken cancellationToken)
    {
        if (external == null || (string.IsNullOrWhiteSpace(external.fileName) && string.IsNullOrWhiteSpace(external.pathName)))
        {
            return null;
        }

        var existingEntry = TryFindExternalEntry(external, referrerOriginalPath);
        if (existingEntry != null)
        {
            return existingEntry;
        }

        string? diskPath = _diskPathResolver.ResolveExternalDiskPath(external, referrerOriginalPath);
        if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
        {
            return EnsureDiskFileLoaded(diskPath, cancellationToken);
        }

        return null;
    }

    public CachedBundleEntry? TryFindExternalEntry(FileIdentifier external, string? referrerOriginalPath = null)
    {
        if (_disposed)
        {
            return null;
        }

        var candidates = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AssetDiskPathResolver.AddCandidateNamesOrdered(candidates, seen, external.fileName);
        AssetDiskPathResolver.AddCandidateNamesOrdered(candidates, seen, external.pathName);

        // Lock-free read fast path: avoids acquiring _bundleTableLock on hot cache hits.
        for (int i = 0; i < candidates.Count; i++)
        {
            string leaf = AssetDiskPathResolver.ExtractLeafFileName(candidates[i]);
            if (string.IsNullOrEmpty(leaf))
            {
                continue;
            }

            if (_bundlesByFileNameFast.TryGetValue(leaf, out var entries) && entries.Length > 0)
            {
                CachedBundleEntry? match = null;
                bool hasExplicitRelativePath = referrerOriginalPath == null
                    && !string.IsNullOrEmpty(external.pathName)
                    && external.pathName.AsSpan().IndexOfAny('/', '\\') >= 0
                    && !external.pathName.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                    && !external.pathName.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                    && !external.pathName.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
                    && !external.pathName.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                    && !external.pathName.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase);
                bool hasRootedExternalPath = hasExplicitRelativePath && Path.IsPathFullyQualified(external.pathName);
                string? normalizedRootedExternal = hasRootedExternalPath
                    ? Path.GetFullPath(external.pathName.Replace('\\', Path.DirectorySeparatorChar))
                    : null;
                var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var entry in entries)
                {
                    if (referrerOriginalPath != null)
                    {
                        if (!UnityPlayerScope.MatchesReference(referrerOriginalPath, external.pathName, entry.FullDiskPath)) continue;
                    }
                    else if (hasRootedExternalPath)
                    {
                        if (!string.Equals(Path.GetFullPath(entry.FullDiskPath), normalizedRootedExternal, pathComparison)) continue;
                    }
                    else if (hasExplicitRelativePath)
                    {
                        continue;
                    }
                    if (match != null) return null;
                    match = entry;
                }
                if (match == null) continue;
                TouchLruLockFree(match);
                return match;
            }
        }

        return null;
    }

    public SerializedFile? TryFindSerializedFile(string? leafFileName, long pathId, ClassIDType expectedClassId) =>
        TryFindSerializedFile(leafFileName, pathId, expectedClassId, requiredDiskPath: null);

    public SerializedFile? TryFindSerializedFile(
        string? leafFileName,
        long pathId,
        ClassIDType expectedClassId,
        string? requiredDiskPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(leafFileName))
        {
            return null;
        }

        // Lock-free read fast path over immutable entry snapshots per file name.
        if (!_bundlesByFileNameFast.TryGetValue(leafFileName, out var entries) || entries.Length == 0)
        {
            return null;
        }

        bool hasRequiredPath = !string.IsNullOrEmpty(requiredDiskPath);
        string? fullRequired = null;
        StringComparison pathComparison = StringComparison.OrdinalIgnoreCase;
        if (hasRequiredPath)
        {
            if (string.IsNullOrWhiteSpace(requiredDiskPath))
            {
                return null;
            }

            fullRequired = _diskPathResolver.GetFullPathCached(requiredDiskPath);
            pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (hasRequiredPath && !string.Equals(entry.FullDiskPath, fullRequired, pathComparison))
            {
                continue;
            }

            var sf = TryFindSerializedFileInEntry(entry, leafFileName, pathId, expectedClassId, requireFileName: hasRequiredPath);
            if (sf != null)
            {
                TouchLruLockFree(entry);
                return sf;
            }
        }

        return null;
    }

    public static SerializedFile? TryFindSerializedFileInEntry(
        CachedBundleEntry entry,
        string? requestedLeafFileName,
        long pathId,
        ClassIDType expectedClassId,
        bool requireFileName = false)
    {
        var files = entry.SerializedFiles;
        if (files.Count == 0)
        {
            return null;
        }

        string leaf = AssetDiskPathResolver.ExtractLeafFileName(requestedLeafFileName);

        // Exact SerializedFile.fileName match that also owns the requested PathID/ClassID.
        if (!string.IsNullOrEmpty(leaf))
        {
            for (int i = 0; i < files.Count; i++)
            {
                var sf = files[i];
                if (string.Equals(sf.fileName, leaf, StringComparison.OrdinalIgnoreCase)
                    && (pathId == 0 || MatchesObjectInfo(sf, pathId, expectedClassId)))
                {
                    return sf;
                }
            }
        }

        if (requireFileName)
        {
            return null;
        }

        // Sibling SerializedFile inside the same physical bundle that contains the PathID/ClassID.
        if (pathId != 0)
        {
            for (int i = 0; i < files.Count; i++)
            {
                var sf = files[i];
                if (MatchesObjectInfo(sf, pathId, expectedClassId))
                {
                    return sf;
                }
            }
        }

        // When PathID == 0, return exact name match or sole file.
        if (pathId == 0)
        {
            if (!string.IsNullOrEmpty(leaf))
            {
                for (int i = 0; i < files.Count; i++)
                {
                    if (string.Equals(files[i].fileName, leaf, StringComparison.OrdinalIgnoreCase))
                    {
                        return files[i];
                    }
                }
            }

            if (files.Count == 1)
            {
                return files[0];
            }
        }

        return null;
    }

    public static SerializedFile? FindSerializedFileInEntry(
        CachedBundleEntry entry,
        long pathId,
        string? primaryFileName,
        string? secondaryFileName = null,
        string? tertiaryFileName = null)
    {
        var files = entry.SerializedFiles;
        if (files.Count == 0)
        {
            return null;
        }

        SerializedFile? MatchByName(string? targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
            {
                return null;
            }
            string targetLeaf = AssetDiskPathResolver.ExtractLeafFileName(targetName);
            for (int i = 0; i < files.Count; i++)
            {
                var sf = files[i];
                if (sf?.ObjectInfoDic == null || !sf.ObjectInfoDic.ContainsKey(pathId))
                {
                    continue;
                }
                if (string.Equals(sf.fileName, targetName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(AssetDiskPathResolver.ExtractLeafFileName(sf.fileName), targetLeaf, StringComparison.OrdinalIgnoreCase))
                {
                    return sf;
                }
            }
            return null;
        }

        var matched = MatchByName(primaryFileName)
            ?? MatchByName(secondaryFileName)
            ?? MatchByName(tertiaryFileName);
        if (matched != null)
        {
            return matched;
        }

        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (sf?.ObjectInfoDic != null && sf.ObjectInfoDic.ContainsKey(pathId))
            {
                return sf;
            }
        }
        return null;
    }

    public static bool MatchesObjectInfo(SerializedFile sf, long pathId, ClassIDType expectedClassId)
    {
        if (sf.TryGetObject(pathId, out var existing) && existing != null)
        {
            return expectedClassId == ClassIDType.UnknownType || existing.type == expectedClassId;
        }

        if (sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
        {
            return expectedClassId == ClassIDType.UnknownType || info.classID == (int)expectedClassId;
        }

        return false;
    }

    public void Dispose() => Dispose(onDisposingUnderWriteLock: null);

    public void Dispose(Action? onDisposingUnderWriteLock)
    {
        if (_disposed || !TryAddRefEvictionLock())
        {
            return;
        }

        List<CachedBundleEntry>? entriesToDispose = null;
        List<TaskCompletionSource<object?>>? gatesToComplete = null;
        bool becameDisposedOwner = false;
        try
        {
            _evictionLock.EnterWriteLock();
            try
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                becameDisposedOwner = true;
                lock (_bundleTableLock)
                {
                    if (_bundlesByDiskPath.Count > 0)
                    {
                        entriesToDispose = new List<CachedBundleEntry>(_bundlesByDiskPath.Values);
                    }

                    long releasedBytes = Volatile.Read(ref _openBundleEstimatedBytes);
                    _bundlesByDiskPath.Clear();
                    _bundlesByFileName.Clear();
                    _bundlesByDiskPathFast.Clear();
                    _bundlesByFileNameFast.Clear();
                    _probationList.Clear();
                    _protectedList.Clear();
                    _failedDiskPaths.Clear();
                    _failedDiskFingerprints.Clear();
                    _protectedBundlePaths.Clear();
                    _protectedBundleLeafNames.Clear();
                    if (_inFlightOpens.Count > 0)
                    {
                        gatesToComplete = new List<TaskCompletionSource<object?>>(_inFlightOpens.Values);
                    }
                    _inFlightOpens.Clear();
                    Volatile.Write(ref _openBundleCount, 0);
                    Volatile.Write(ref _protectedOpenBundleCount, 0);
                    Volatile.Write(ref _openBundleEstimatedBytes, 0);
                    Volatile.Write(ref _openByteCapUsedBytes, 0);
                    if (releasedBytes > 0L)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -releasedBytes);
                    }
                }

                onDisposingUnderWriteLock?.Invoke();

                var manager = _activeManager;
                SetActiveManager(null);
                if (manager != null)
                {
                    try
                    {
                        // Clean up local manager resources without calling manager.Dispose(), which resets
                        // process-global decryption and source-hash caches. ClearLoadedFilesKeepIndex closes
                        // any wrapper resource readers/streams safely without touching global session caches.
                        lock (manager.loadLock)
                        {
                            manager.assetsFileList.Clear();
                        }
                        manager.ClearLoadedFilesKeepIndex();
                        manager.ProjectIndex.Clear();
                    }
                    catch
                    {
                        // Best-effort cleanup of session-local ephemeral streams.
                    }
                }
            }
            finally
            {
                _evictionLock.ExitWriteLock();
            }
        }
        finally
        {
            ReleaseEvictionLockRef();
            if (becameDisposedOwner)
            {
                ReleaseEvictionLockRef();
            }
            if (gatesToComplete != null)
            {
                for (int i = 0; i < gatesToComplete.Count; i++)
                {
                    gatesToComplete[i].TrySetResult(null);
                }
            }

            DisposeEvictedResources(entriesToDispose, oldManagerStreams: null);
        }
    }

    private bool NeedsLruTrim()
    {
        int openCount = Volatile.Read(ref _openBundleCount);
        int evictableCount = openCount - Volatile.Read(ref _protectedOpenBundleCount);
        if (evictableCount <= 0)
        {
            return false;
        }
        if (evictableCount > _maxOpenBundles)
        {
            return true;
        }
        return _maxOpenBundleBytes > 0
            && evictableCount > 1
            && Volatile.Read(ref _openByteCapUsedBytes) > _maxOpenBundleBytes;
    }

    private void SetActiveManager(AssetsManager? manager)
    {
        _activeManager = manager;
        _onActiveManagerChanged(manager);
    }

    private AssetsManager GetOrCreateActiveManagerLocked()
    {
        if (_activeManager == null)
        {
            SetActiveManager(CreateEphemeralAssetsManager());
        }
        return _activeManager!;
    }

    private AssetsManager CreateEphemeralAssetsManager() => new()
    {
        LazyLoading = true,
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        InstanceLogger = new DummyLogger(),
        ProjectRoot = _mainAssetsManager.ProjectRoot,
        SpecifyUnityVersion = _mainAssetsManager.SpecifyUnityVersion
    };

    private CachedBundleEntry? OpenDiskFileIntoEntry(string fullPath, AssetsManager activeManager)
    {
        var entry = new CachedBundleEntry { FullDiskPath = fullPath };
        try
        {
            if (fullPath.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
            {
                LoadWrapperFileIntoEntry(fullPath, entry);
                return entry;
            }

            var reader = new FileReader(fullPath);
            switch (reader.FileType)
            {
                case FileType.BundleFile:
                    try
                    {
                        LoadBundleIntoEntry(reader, fullPath, activeManager, entry);
                    }
                    finally
                    {
                        reader.Dispose();
                    }
                    break;

                case FileType.AssetsFile:
                    try
                    {
                        bool isFileStreamBacked = reader.BaseStream is FileStream;
                        var sf = new SerializedFile(reader, activeManager);
                        sf.originalPath = fullPath;
                        ApplyVersionAndTypeTrees(sf, bundleUnityRevision: null);
                        entry.SerializedFiles.Add(sf);
                        entry.IsStandaloneFileStreamAssets = isFileStreamBacked && entry.Streams.Count == 0;
                    }
                    catch
                    {
                        reader.Dispose();
                        throw;
                    }
                    break;

                case FileType.WebFile:
                case FileType.GZipFile:
                case FileType.BrotliFile:
                case FileType.ZipFile:
                    reader.Dispose();
                    LoadWrapperFileIntoEntry(fullPath, entry);
                    break;

                default:
                    reader.Dispose();
                    entry.Dispose();
                    return null;
            }

            return entry;
        }
        catch
        {
            entry.Dispose();
            throw;
        }
    }

    private void LoadWrapperFileIntoEntry(string fullPath, CachedBundleEntry entry)
    {
        entry.UsesWrapperManagerResources = true;
        var wrapperManager = CreateEphemeralAssetsManager();
        entry.WrapperManager = wrapperManager;
        wrapperManager.LoadFilesForPreview(fullPath);

        SerializedFile[] loadedFiles;
        lock (wrapperManager.loadLock)
        {
            loadedFiles = wrapperManager.assetsFileList.ToArray();
        }

        for (int i = 0; i < loadedFiles.Length; i++)
        {
            var sf = loadedFiles[i];
            if (sf == null)
            {
                continue;
            }

            ApplyVersionAndTypeTrees(sf, bundleUnityRevision: null);
            entry.SerializedFiles.Add(sf);
        }
    }

    private void LoadBundleIntoEntry(
        FileReader reader,
        string originalPath,
        AssetsManager activeManager,
        CachedBundleEntry entry)
    {
        var bundleFile = new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: Scene3DEphemeralBundleReader.DefaultNonLazyLowMemoryThresholdBytes,
            serializedFilesOnly: false,
            lazyBlockDecompression: true);

        if (TypeTreeStore.IsTypeTreeArchive(bundleFile))
        {
            bundleFile.Dispose();
            return;
        }

        if (bundleFile.BlocksStream != null)
        {
            entry.Streams.Add(bundleFile.BlocksStream);
        }

        string baseDir = Path.GetDirectoryName(originalPath) ?? string.Empty;
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(entry.SerializedFiles[i].fileName))
            {
                seenFileNames.Add(entry.SerializedFiles[i].fileName);
            }
        }

        for (int i = 0; i < bundleFile.fileList.Length; i++)
        {
            var fileEntry = bundleFile.fileList[i];
            if (fileEntry == null)
            {
                continue;
            }

            string dummyPath = BuildSafeEntryPath(baseDir, fileEntry.path);
            FileReader subReader;
            try
            {
                subReader = new FileReader(dummyPath, fileEntry.stream);
            }
            catch
            {
                fileEntry.stream.Dispose();
                continue;
            }

            if (subReader.FileType == FileType.AssetsFile)
            {
                if (!seenFileNames.Add(subReader.FileName))
                {
                    subReader.Dispose();
                    continue;
                }

                try
                {
                    var sf = new SerializedFile(subReader, activeManager);
                    sf.originalPath = originalPath;
                    ApplyVersionAndTypeTrees(sf, bundleFile.m_Header.unityRevision);
                    entry.SerializedFiles.Add(sf);
                }
                catch (Exception ex)
                {
                    _outcomes.LogWarningOnce(
                        $"{originalPath}|{fileEntry.fileName}",
                        "bundle-entry-skipped",
                        $"Real shader ephemeral bundle skipped entry '{fileEntry.fileName}' in '{Path.GetFileName(originalPath)}': {ex.Message}");
                    subReader.Dispose();
                }
            }
            else
            {
                entry.ResourceReaders.Add(subReader);
                entry.ResourceRegistrations.Add(new ResourceRegistration(
                    subReader,
                    new[] { fileEntry.fileName, fileEntry.path, subReader.FullPath }));
            }
        }

        foreach (var segment in BundleFile.FindFollowingSegments(reader.BaseStream, bundleFile))
        {
            using var segReader = BundleFile.OpenSegmentReader(reader, segment);
            if (segReader.FileType == FileType.BundleFile)
            {
                LoadBundleIntoEntry(segReader, originalPath, activeManager, entry);
            }
        }
    }

    private void AttachOpenedEntryLocked(AssetsManager activeManager, CachedBundleEntry entry)
    {
        if (!entry.UsesWrapperManagerResources)
        {
            lock (activeManager.loadLock)
            {
                for (int i = 0; i < entry.SerializedFiles.Count; i++)
                {
                    activeManager.assetsFileList.Add(entry.SerializedFiles[i]);
                }
            }

            for (int i = 0; i < entry.ResourceRegistrations.Count; i++)
            {
                var reg = entry.ResourceRegistrations[i];
                activeManager.RegisterResourceFileReader(reg.Reader, reg.Keys);
            }
        }

        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            var sf = entry.SerializedFiles[i];
            IndexRelevantObjectsForShaderResolution(activeManager, sf);
            RegisterFileNameMappingLocked(sf.fileName, entry);
        }

        entry.EstimatedMemoryBytes = EstimateBundleEntryMemoryBytes(entry);
        Volatile.Write(ref entry.LastAccessTick, Interlocked.Increment(ref _lruClock));
        Volatile.Write(ref entry.AccessCount, 1);
        entry.InProtected = false;
        entry.LruNode = _probationList.AddFirst(entry);
        _bundlesByDiskPath[entry.FullDiskPath] = entry;
        _bundlesByDiskPathFast[entry.FullDiskPath] = entry;
        Volatile.Write(ref _openBundleCount, _bundlesByDiskPath.Count);
        RecalculateProtectedOpenCountLocked();
        Interlocked.Add(ref _openBundleEstimatedBytes, entry.EstimatedMemoryBytes);
        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: entry.EstimatedMemoryBytes);
        Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        Interlocked.Increment(ref _totalBundleOpenCount);
    }

    private void RemoveEntryFromSlruLocked(CachedBundleEntry entry)
    {
        if (entry.LruNode == null)
        {
            return;
        }

        if (entry.InProtected)
        {
            _protectedList.Remove(entry.LruNode);
        }
        else
        {
            _probationList.Remove(entry.LruNode);
        }

        entry.LruNode = null;
    }

    private long ComputeByteCapUsedLocked()
    {
        // Exempt up to StandaloneFileStreamAssetsLruFloor MRU FileStream-backed standalone .assets
        // headers (zero MemoryStream payload) from byte-cap eviction so large standalone resources.assets
        // files do not thrash-evict on consecutive opens.
        int exemptedStandalone = 0;
        long total = 0;
        AccumulateByteCapUsed(_protectedList, ref exemptedStandalone, ref total);
        AccumulateByteCapUsed(_probationList, ref exemptedStandalone, ref total);
        return total;
    }

    private void AccumulateByteCapUsed(LinkedList<CachedBundleEntry> segment, ref int exemptedStandalone, ref long total)
    {
        for (var node = segment.First; node != null; node = node.Next)
        {
            var entry = node.Value;
            if (IsProtectedLocked(entry))
            {
                continue;
            }
            if (entry.IsStandaloneFileStreamAssets && exemptedStandalone < StandaloneFileStreamAssetsLruFloor)
            {
                exemptedStandalone++;
                continue;
            }
            total += entry.EstimatedMemoryBytes;
        }
    }

    private LinkedListNode<CachedBundleEntry>? FindOldestCountEvictableNodeLocked()
    {
        return FindOldestEvictableInSegment(_probationList, exempt: null)
            ?? FindOldestEvictableInSegment(_protectedList, exempt: null);
    }

    private LinkedListNode<CachedBundleEntry>? FindOldestByteEvictableNodeLocked()
    {
        HashSet<CachedBundleEntry>? exempt = null;
        var standaloneCandidates = new List<CachedBundleEntry>();
        void CollectStandalone(LinkedList<CachedBundleEntry> segment)
        {
            for (var node = segment.First; node != null; node = node.Next)
            {
                if (!IsProtectedLocked(node.Value) && node.Value.IsStandaloneFileStreamAssets)
                {
                    standaloneCandidates.Add(node.Value);
                }
            }
        }

        CollectStandalone(_protectedList);
        CollectStandalone(_probationList);
        if (standaloneCandidates.Count > 0)
        {
            standaloneCandidates.Sort(static (a, b) =>
                Volatile.Read(ref b.LastAccessTick).CompareTo(Volatile.Read(ref a.LastAccessTick)));
            int exemptCount = Math.Min(StandaloneFileStreamAssetsLruFloor, standaloneCandidates.Count);
            exempt = new HashSet<CachedBundleEntry>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < exemptCount; i++)
            {
                exempt.Add(standaloneCandidates[i]);
            }
        }

        return FindOldestEvictableInSegment(_probationList, exempt)
            ?? FindOldestEvictableInSegment(_protectedList, exempt);
    }

    private LinkedListNode<CachedBundleEntry>? FindOldestEvictableInSegment(
        LinkedList<CachedBundleEntry> segment,
        HashSet<CachedBundleEntry>? exempt)
    {
        for (var node = segment.Last; node != null; node = node.Previous)
        {
            if (!IsProtectedLocked(node.Value) && (exempt == null || !exempt.Contains(node.Value)))
            {
                return node;
            }
        }

        return null;
    }

    private static long EstimateBundleEntryMemoryBytes(CachedBundleEntry entry)
    {
        const long BaseEntryOverheadBytes = 64L * 1024L;
        const long LazyBlockStreamBudgetBytes = 2L * 1024L * 1024L;
        long total = BaseEntryOverheadBytes;

        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            var sf = entry.SerializedFiles[i];
            if (sf == null)
            {
                continue;
            }
            total += (sf.m_Objects?.Count ?? 0) * 96L;
            total += (sf.m_Types?.Count ?? 0) * 128L;
            if (sf.reader?.BaseStream is MemoryStream memStream)
            {
                total += memStream.Length;
            }
        }

        for (int i = 0; i < entry.Streams.Count; i++)
        {
            var stream = entry.Streams[i];
            if (stream is MemoryStream ms)
            {
                total += ms.Length;
            }
            else if (stream is UnityFsBlockStream lazyStream)
            {
                total += Math.Min(Math.Max(0L, lazyStream.Length), LazyBlockStreamBudgetBytes);
            }
            else if (stream != null)
            {
                total += 256L * 1024L;
            }
        }

        return total;
    }

    private void RegisterFileNameMappingLocked(string? fileName, CachedBundleEntry entry)
    {
        string leaf = AssetDiskPathResolver.ExtractLeafFileName(fileName);
        if (string.IsNullOrEmpty(leaf))
        {
            return;
        }

        if (!_bundlesByFileName.TryGetValue(leaf, out var list))
        {
            list = new List<CachedBundleEntry>(1);
            _bundlesByFileName[leaf] = list;
        }

        if (!list.Contains(entry))
        {
            list.Add(entry);
            _bundlesByFileNameFast[leaf] = list.ToArray();
        }
    }

    private void UnregisterFileNameMappingsLocked(CachedBundleEntry entry)
    {
        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            string leaf = AssetDiskPathResolver.ExtractLeafFileName(entry.SerializedFiles[i].fileName);
            if (string.IsNullOrEmpty(leaf))
            {
                continue;
            }

            if (_bundlesByFileName.TryGetValue(leaf, out var list))
            {
                list.Remove(entry);
                if (list.Count == 0)
                {
                    _bundlesByFileName.Remove(leaf);
                    _bundlesByFileNameFast.TryRemove(leaf, out _);
                }
                else
                {
                    _bundlesByFileNameFast[leaf] = list.ToArray();
                }
            }
        }
    }

    private void TouchLruLockFree(CachedBundleEntry entry)
    {
        Interlocked.Increment(ref entry.AccessCount);
        Volatile.Write(ref entry.LastAccessTick, Interlocked.Increment(ref _lruClock));
    }

    private void TouchLruLocked(CachedBundleEntry entry)
    {
        TouchLruLockFree(entry);
        if (entry.LruNode == null)
        {
            return;
        }

        if (!entry.InProtected && Volatile.Read(ref entry.AccessCount) >= 2 && UseSlru)
        {
            _probationList.Remove(entry.LruNode);
            entry.InProtected = true;
            _protectedList.AddFirst(entry.LruNode);
            DemoteProtectedOverflowLocked();
            Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
            return;
        }

        var list = entry.InProtected ? _protectedList : _probationList;
        if (!ReferenceEquals(list.First, entry.LruNode))
        {
            list.Remove(entry.LruNode);
            list.AddFirst(entry.LruNode);
            Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        }
    }

    private void DemoteProtectedOverflowLocked()
    {
        int protectedTargetCount = _maxOpenBundles <= 1
            ? 0
            : Math.Clamp((int)Math.Round(_maxOpenBundles * 0.75), 1, _maxOpenBundles - 1);
        long protectedTargetBytes = _maxOpenBundleBytes <= 1
            ? long.MaxValue
            : Math.Max(1L, (long)Math.Round(_maxOpenBundleBytes * 0.75));
        long protectedBytes = 0L;
        int protectedCount = 0;

        for (var node = _protectedList.First; node != null; node = node.Next)
        {
            if (IsProtectedLocked(node.Value))
            {
                continue;
            }
            protectedCount++;
            protectedBytes += node.Value.EstimatedMemoryBytes;
        }

        for (var node = _protectedList.Last; node != null && (protectedCount > protectedTargetCount || (protectedCount > 1 && protectedBytes > protectedTargetBytes));)
        {
            var previous = node.Previous;
            var candidate = node.Value;
            if (!IsProtectedLocked(candidate))
            {
                _protectedList.Remove(node);
                candidate.InProtected = false;
                node = _probationList.AddFirst(candidate);
                candidate.LruNode = node;
                protectedCount--;
                protectedBytes = Math.Max(0L, protectedBytes - candidate.EstimatedMemoryBytes);
            }
            node = previous;
        }
    }

    private void SyncLruOrderFromAccessTicksLocked()
    {
        int totalCount = _probationList.Count + _protectedList.Count;
        if (totalCount <= 1)
        {
            return;
        }

        var probation = new List<CachedBundleEntry>(totalCount);
        var protectedEntries = new List<CachedBundleEntry>(totalCount);

        void Collect(LinkedList<CachedBundleEntry> segment)
        {
            for (var node = segment.First; node != null; node = node.Next)
            {
                var entry = node.Value;
                if (Volatile.Read(ref entry.AccessCount) >= 2 && UseSlru)
                {
                    protectedEntries.Add(entry);
                }
                else
                {
                    probation.Add(entry);
                }
            }
        }

        Collect(_protectedList);
        Collect(_probationList);

        static int CompareByAccessDesc(CachedBundleEntry a, CachedBundleEntry b) =>
            Volatile.Read(ref b.LastAccessTick).CompareTo(Volatile.Read(ref a.LastAccessTick));

        protectedEntries.Sort(CompareByAccessDesc);
        probation.Sort(CompareByAccessDesc);

        int protectedTargetCount = _maxOpenBundles <= 1
            ? 0
            : Math.Clamp((int)Math.Round(_maxOpenBundles * 0.75), 1, _maxOpenBundles - 1);
        long protectedTargetBytes = _maxOpenBundleBytes <= 1
            ? long.MaxValue
            : Math.Max(1L, (long)Math.Round(_maxOpenBundleBytes * 0.75));
        long protectedBytes = 0L;
        int keptProtected = 0;

        for (int i = 0; i < protectedEntries.Count; i++)
        {
            var entry = protectedEntries[i];
            if (IsProtectedLocked(entry))
            {
                keptProtected++;
                continue;
            }

            if (keptProtected < protectedTargetCount && (protectedBytes + entry.EstimatedMemoryBytes <= protectedTargetBytes || keptProtected == 0))
            {
                protectedBytes += entry.EstimatedMemoryBytes;
                keptProtected++;
            }
            else
            {
                probation.Add(entry);
                protectedEntries.RemoveAt(i);
                i--;
            }
        }

        if (probation.Count > 1)
        {
            probation.Sort(CompareByAccessDesc);
        }

        _protectedList.Clear();
        for (int i = 0; i < protectedEntries.Count; i++)
        {
            var entry = protectedEntries[i];
            entry.InProtected = true;
            entry.LruNode = _protectedList.AddLast(entry);
        }

        _probationList.Clear();
        for (int i = 0; i < probation.Count; i++)
        {
            var entry = probation[i];
            entry.InProtected = false;
            entry.LruNode = _probationList.AddLast(entry);
        }
    }

    private void TryTrimLruToCapacity(bool blocking)
    {
        if (_disposed || !NeedsLruTrim() || !TryAddRefEvictionLock())
        {
            return;
        }

        List<CachedBundleEntry>? evictedEntries = null;
        List<Stream>? oldManagerStreams = null;
        try
        {
            bool acquired = blocking
                ? AcquireWriteLock()
                : _evictionLock.TryEnterWriteLock(0);
            if (!acquired)
            {
                return;
            }

            try
            {
                lock (_bundleTableLock)
                {
                    SyncLruOrderFromAccessTicksLocked();
                    long byteCapUsed = ComputeByteCapUsedLocked();
                    Volatile.Write(ref _openByteCapUsedBytes, byteCapUsed);
                    int evictableBeforeTrim = _bundlesByDiskPath.Count - Volatile.Read(ref _protectedOpenBundleCount);
                    bool exceedsCount = evictableBeforeTrim > _maxOpenBundles;
                    bool exceedsBytes = _maxOpenBundleBytes > 0
                        && evictableBeforeTrim > 1
                        && byteCapUsed > _maxOpenBundleBytes;
                    if (_disposed || evictableBeforeTrim <= 0 || (!exceedsCount && !exceedsBytes))
                    {
                        return;
                    }

                    while (_bundlesByDiskPath.Count - Volatile.Read(ref _protectedOpenBundleCount) > _maxOpenBundles)
                    {
                        var victimNode = FindOldestCountEvictableNodeLocked();
                        if (victimNode == null)
                        {
                            break;
                        }
                        var victim = victimNode.Value;
                        RemoveEntryFromSlruLocked(victim);
                        _bundlesByDiskPath.Remove(victim.FullDiskPath);
                        _bundlesByDiskPathFast.TryRemove(victim.FullDiskPath, out _);
                        UnregisterFileNameMappingsLocked(victim);
                        Interlocked.Add(ref _openBundleEstimatedBytes, -victim.EstimatedMemoryBytes);
                        Interlocked.Increment(ref _totalEvictedBundleCount);
                        CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Scene3D, reclaimedBytes: victim.EstimatedMemoryBytes);
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -victim.EstimatedMemoryBytes);
                        evictedEntries ??= new List<CachedBundleEntry>(4);
                        evictedEntries.Add(victim);
                    }

                    while (_maxOpenBundleBytes > 0
                        && _bundlesByDiskPath.Count - Volatile.Read(ref _protectedOpenBundleCount) > 1
                        && ComputeByteCapUsedLocked() > _maxOpenBundleBytes)
                    {
                        var victimNode = FindOldestByteEvictableNodeLocked();
                        if (victimNode == null)
                        {
                            break;
                        }
                        var victim = victimNode.Value;
                        RemoveEntryFromSlruLocked(victim);
                        _bundlesByDiskPath.Remove(victim.FullDiskPath);
                        _bundlesByDiskPathFast.TryRemove(victim.FullDiskPath, out _);
                        UnregisterFileNameMappingsLocked(victim);
                        Interlocked.Add(ref _openBundleEstimatedBytes, -victim.EstimatedMemoryBytes);
                        Interlocked.Increment(ref _totalEvictedBundleCount);
                        CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Scene3D, reclaimedBytes: victim.EstimatedMemoryBytes);
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -victim.EstimatedMemoryBytes);
                        evictedEntries ??= new List<CachedBundleEntry>(4);
                        evictedEntries.Add(victim);
                    }

                    if (evictedEntries == null || evictedEntries.Count == 0)
                    {
                        Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
                        return;
                    }

                    RebuildActiveManagerAfterEvictionLocked(evictedEntries, out oldManagerStreams);
                }
            }
            finally
            {
                _evictionLock.ExitWriteLock();
            }
        }
        finally
        {
            ReleaseEvictionLockRef();
            DisposeEvictedResources(evictedEntries, oldManagerStreams);
        }
    }

    private bool TryIncrementalEvictLocked(List<CachedBundleEntry> evictedEntries)
    {
        var activeManager = _activeManager;
        if (activeManager == null || (_probationList.Count == 0 && _protectedList.Count == 0))
        {
            return false;
        }

        // Only unload incrementally when no evicted entry bound wrapper or external resource readers
        // into activeManager, so closing evicted readers never leaves dangling entries in resource maps.
        for (int i = 0; i < evictedEntries.Count; i++)
        {
            var entry = evictedEntries[i];
            if (entry.UsesWrapperManagerResources || entry.ResourceRegistrations.Count > 0)
            {
                return false;
            }
        }

        var evictedFiles = new List<SerializedFile>(evictedEntries.Count);
        for (int i = 0; i < evictedEntries.Count; i++)
        {
            var files = evictedEntries[i].SerializedFiles;
            for (int f = 0; f < files.Count; f++)
            {
                if (files[f] != null)
                {
                    evictedFiles.Add(files[f]);
                }
            }
        }

        if (evictedFiles.Count > 0)
        {
            activeManager.UnloadSerializedFiles(evictedFiles);
        }

        Volatile.Write(ref _openBundleCount, _bundlesByDiskPath.Count);
        RecalculateProtectedOpenCountLocked();
        Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        return true;
    }

    private void RebuildActiveManagerAfterEvictionLocked(
        List<CachedBundleEntry> evictedEntries,
        out List<Stream>? oldManagerStreams)
    {
        oldManagerStreams = null;

        if (TryIncrementalEvictLocked(evictedEntries))
        {
            return;
        }

        // Also evict any wrapper-manager entries whose internal resource streams live on the old manager
        // so the compacted manager has 100% consistent resource bindings and zero stale PPtr indices.
        List<CachedBundleEntry>? wrapperEntries = null;
        void CollectWrappers(LinkedList<CachedBundleEntry> segment)
        {
            for (var node = segment.First; node != null; node = node.Next)
            {
                if (node.Value.UsesWrapperManagerResources && !IsProtectedLocked(node.Value))
                {
                    wrapperEntries ??= new List<CachedBundleEntry>();
                    wrapperEntries.Add(node.Value);
                }
            }
        }
        CollectWrappers(_protectedList);
        CollectWrappers(_probationList);

        if (wrapperEntries != null)
        {
            for (int i = 0; i < wrapperEntries.Count; i++)
            {
                var wrapper = wrapperEntries[i];
                RemoveEntryFromSlruLocked(wrapper);
                _bundlesByDiskPath.Remove(wrapper.FullDiskPath);
                _bundlesByDiskPathFast.TryRemove(wrapper.FullDiskPath, out _);
                UnregisterFileNameMappingsLocked(wrapper);
                Interlocked.Add(ref _openBundleEstimatedBytes, -wrapper.EstimatedMemoryBytes);
                Interlocked.Increment(ref _totalEvictedBundleCount);
                CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Scene3D, reclaimedBytes: wrapper.EstimatedMemoryBytes);
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -wrapper.EstimatedMemoryBytes);
                evictedEntries.Add(wrapper);
            }
        }

        var oldManager = _activeManager;
        bool hasRetainedProtectedWrapper = false;
        bool HasWrapper(LinkedList<CachedBundleEntry> segment)
        {
            for (var node = segment.First; node != null; node = node.Next)
            {
                if (node.Value.UsesWrapperManagerResources)
                {
                    return true;
                }
            }
            return false;
        }
        hasRetainedProtectedWrapper = HasWrapper(_protectedList) || HasWrapper(_probationList);

        AssetsManager? freshManager = null;
        if (_probationList.Count == 0 && _protectedList.Count == 0)
        {
            SetActiveManager(null);
            Volatile.Write(ref _openBundleCount, 0);
            Volatile.Write(ref _protectedOpenBundleCount, 0);
            Volatile.Write(ref _openBundleEstimatedBytes, 0L);
            Volatile.Write(ref _openByteCapUsedBytes, 0L);
        }
        else
        {
            freshManager = CreateEphemeralAssetsManager();
            long recalculatedBytes = 0;
            lock (freshManager.loadLock)
            {
                void ReattachSegment(LinkedList<CachedBundleEntry> segment)
                {
                    for (var node = segment.First; node != null; node = node.Next)
                    {
                        var kept = node.Value;
                        recalculatedBytes += kept.EstimatedMemoryBytes;
                        for (int i = 0; i < kept.SerializedFiles.Count; i++)
                        {
                            var sf = kept.SerializedFiles[i];
                            sf.ClearMaterializedObjects();
                            sf.assetsManager = freshManager;
                            freshManager.assetsFileList.Add(sf);
                            IndexRelevantObjectsForShaderResolution(freshManager, sf);
                        }

                        for (int i = 0; i < kept.ResourceRegistrations.Count; i++)
                        {
                            var reg = kept.ResourceRegistrations[i];
                            freshManager.RegisterResourceFileReader(reg.Reader, reg.Keys);
                        }
                    }
                }

                ReattachSegment(_protectedList);
                ReattachSegment(_probationList);
            }

            SetActiveManager(freshManager);
            Volatile.Write(ref _openBundleCount, _bundlesByDiskPath.Count);
            RecalculateProtectedOpenCountLocked();
            Volatile.Write(ref _openBundleEstimatedBytes, recalculatedBytes);
            Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        }

        if (oldManager != null)
        {
            lock (oldManager.loadLock)
            {
                oldManager.assetsFileList.Clear();
            }
            oldManager.ProjectIndex.Clear();
            oldManager.LruCache.Clear();
            while (oldManager.bundleStreams.TryTake(out var wrapperStream))
            {
                if (hasRetainedProtectedWrapper && freshManager != null)
                {
                    freshManager.bundleStreams.Add(wrapperStream);
                }
                else
                {
                    oldManagerStreams ??= new List<Stream>();
                    oldManagerStreams.Add(wrapperStream);
                }
            }
        }
    }

    private static void DisposeEvictedResources(
        List<CachedBundleEntry>? evictedEntries,
        List<Stream>? oldManagerStreams)
    {
        if (evictedEntries != null)
        {
            for (int i = 0; i < evictedEntries.Count; i++)
            {
                try { evictedEntries[i].Dispose(); } catch { }
            }
        }

        if (oldManagerStreams != null)
        {
            for (int i = 0; i < oldManagerStreams.Count; i++)
            {
                try { oldManagerStreams[i].Dispose(); } catch { }
            }
        }
    }

    private bool AcquireWriteLock()
    {
        _evictionLock.EnterWriteLock();
        return true;
    }

    private void ApplyVersionAndTypeTrees(SerializedFile sf, string? bundleUnityRevision)
    {
        if (sf.header.m_Version < SerializedFileFormatVersion.Unknown_7 || sf.IsVersionStripped)
        {
            if (!string.IsNullOrWhiteSpace(bundleUnityRevision))
            {
                sf.SetVersion(bundleUnityRevision);
            }
            else if (!string.IsNullOrWhiteSpace(_mainAssetsManager.SpecifyUnityVersion))
            {
                sf.SetVersion(_mainAssetsManager.SpecifyUnityVersion);
            }
        }

        var store = _mainAssetsManager.TypeTreeStore;
        if (store != null && store.Count > 0 && sf.ExternalTypeTreeCount > 0)
        {
            sf.ResolveExternalTypeTrees(store);
        }
    }

    private static void IndexRelevantObjectsForShaderResolution(AssetsManager ephemeral, SerializedFile sf)
    {
        var objects = sf.m_Objects;
        if (objects == null || objects.Count == 0)
        {
            return;
        }

        // Match AssetHandleOrigin.Intern(SerializedFile) sourcePath selection so ProjectIndex.GetHandle(sf, pathId)
        // always computes the exact same SourceHash even when originalPath is empty.
        string effectiveOriginalPath = !string.IsNullOrWhiteSpace(sf.originalPath)
            ? sf.originalPath
            : (sf.fullName ?? string.Empty);

        ephemeral.ProjectIndex.Arena.ExecuteWriteLocked(
            (ProjectIndex: ephemeral.ProjectIndex, Objects: objects, SerializedFile: sf, EffectiveOriginalPath: effectiveOriginalPath),
            static (_, state) =>
            {
                for (int i = 0; i < state.Objects.Count; i++)
                {
                    var info = state.Objects[i];
                    if (info == null || !IsShaderResolutionAssetClass(info.classID))
                    {
                        continue;
                    }

                    state.ProjectIndex.AddRecord(
                        serializedFileName: state.SerializedFile.fileName,
                        originalPath: state.EffectiveOriginalPath,
                        pathId: info.m_PathID,
                        name: string.Empty,
                        type: (ClassIDType)info.classID,
                        byteStart: info.byteStart,
                        byteSize: info.byteSize,
                        unityVersion: state.SerializedFile.unityVersion,
                        sourceFile: state.SerializedFile);
                }
            });
    }

    private static bool IsShaderResolutionAssetClass(int classId) => (ClassIDType)classId is
        ClassIDType.Shader
        or ClassIDType.Material
        or ClassIDType.Texture2D
        or ClassIDType.Cubemap
        or ClassIDType.Texture2DArray
        or ClassIDType.Texture3D
        or ClassIDType.RenderTexture
        or ClassIDType.LightProbes
        or ClassIDType.Font
        or ClassIDType.MonoScript
        or ClassIDType.MonoBehaviour;

    private static string BuildSafeEntryPath(string baseDir, string? entryPath)
    {
        var parts = (entryPath ?? string.Empty).Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p != "." && p != ".." && !p.Contains(':'))
            {
                safe.Add(p);
            }
        }

        if (safe.Count == 0)
        {
            return Path.Combine(baseDir, "unnamed");
        }

        return Path.Combine(baseDir, Path.Combine(safe.ToArray()));
    }
}

using AssetStudio;
using AssetStudio.BatchExport;
using AssetStudio.Scheduling;
using AssetStudio.Security;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace AssetStudio.Modding
{
    public readonly record struct BulkExportSummary(
        int Exported,
        int Skipped,
        int Failed,
        int BatchCount,
        IReadOnlyList<string> Errors,
        bool WasCancelled = false,
        string? ErrorReportPath = null)
    {
        public ExportOutcomeStatus OutcomeStatus =>
            ExportReport.ComputeOutcomeStatus(
                Exported,
                Skipped,
                partialCount: 0,
                Failed,
                cancelledCount: WasCancelled ? 1 : 0,
                wasCancelled: WasCancelled);
    }

    public readonly record struct SplitObjectsExportSummary(
        int Exported,
        int Failed,
        IReadOnlyList<string> Errors,
        bool WasCancelled = false,
        string? ErrorReportPath = null);

    public readonly record struct AssetExportProgressReport(
        int Completed,
        int Total,
        int Percent,
        int Succeeded,
        int Skipped,
        int Failed,
        string CurrentItemName,
        string? CurrentItemType,
        long PathId,
        string? SourcePath);

    public sealed class LazyExportSourceBatch
    {
        public IReadOnlyList<string> SourcePaths { get; }
        public IReadOnlyList<AssetItem> Items { get; }
        public long EstimatedAssetBytes { get; }

        public LazyExportSourceBatch(
            IReadOnlyList<string> sourcePaths,
            IReadOnlyList<AssetItem> items,
            long estimatedAssetBytes)
        {
            SourcePaths = sourcePaths ?? Array.Empty<string>();
            Items = items ?? Array.Empty<AssetItem>();
            EstimatedAssetBytes = estimatedAssetBytes;
        }
    }

    public sealed class EagerModelGroupEntry
    {
        public required string GroupName { get; init; }
        public GameObject? RootGameObject { get; init; }
        public required List<Mesh> Meshes { get; init; }
        public required List<Renderer> Renderers { get; init; }
        public Avatar? Avatar { get; init; }
    }

    public sealed class AssetBatchExportOptions
    {
        public ExportOptionsState ExportOptions { get; init; } = new();
        internal AssetsManager? AssetsManager { get; init; }
        public List<SerializedFile>? AssetsFiles { get; init; }
        public object? FilesLock { get; init; }
        public AssemblyLoader? AssemblyLoader { get; init; }
        public bool IsLazyLoading { get; init; }
        public Func<AssetItem, string?>? LazySourceKeyResolver { get; init; }
        public Action<LazyExportSourceBatch, CancellationToken>? EnsureLazyBatchLoaded { get; init; }
        internal Action<IReadOnlyList<Material>>? PrepareExportBatch { get; init; }
        public Action<LazyExportSourceBatch, HashSet<string>?>? ReleaseLazyBatch { get; init; }
        public Func<HashSet<string>>? SnapshotInitiallyLoadedFileNames { get; init; }
        public Func<IDisposable?>? SuspendLruEviction { get; init; }
        public Func<AssetItem, string, ExportConversionContext, bool>? CustomItemExporter { get; init; }
        public Func<AssetItem, string, ExportConversionContext, bool>? ConvertAssetExporter { get; init; }
        internal Func<AssetItem, ModelExportGroupReference?>? FindIndexedModelGroup { get; init; }
        internal PipelineStageConcurrency? StageConcurrency { get; init; }
        public Func<AssetStudio.Object, string>? FormatPrefab { get; init; }
        public IExportProgressReporter? ProgressReporter { get; init; }
        public IProgress<AssetExportProgressReport>? Progress { get; init; }
        public Action<int>? UiProgressCallback { get; init; }
        public Action<string>? StatusUpdate { get; init; }
        public int MaxDegreeOfParallelism { get; init; }
        public int MaxSourceFilesPerBatch { get; init; } = AssetExportService.DefaultLazyExportBatchSourceFileLimit;
        public long MaxAssetBytesPerBatch { get; init; } = AssetExportService.DefaultLazyExportBatchByteLimit;
        public int CurrentExportWriteIntervalMs { get; init; } = AssetExportService.DefaultCurrentExportWriteIntervalMs;
        public int UiProgressIntervalMs { get; init; } = AssetExportService.DefaultExportUiProgressIntervalMs;
        public Action<LazyExportSourceBatch, int>? OnBatchLoaded { get; init; }
        public bool WriteErrorReportOnCompletion { get; init; }
        public IReadOnlyList<string>? LoggedErrors { get; init; }
        public bool ThrowOnCancellation { get; init; }
        public bool SourceFilesLocked { get; init; }
    }

    public class ExportProgressTracker
    {
        private readonly string _currentExportPath;
        private readonly int _totalCount;
        private readonly Action<int>? _uiProgressCallback;
        private readonly int _fileWriteIntervalMs;
        private readonly int _uiProgressIntervalMs;
        private readonly object _fileWriteLock = new();

        private long _lastFileWriteTicks;
        private long _lastUiPostTicks;
        private int _lastReportedPercent = -1;
        private int _fileWriteCount;
        private int _uiPostCount;

        public int FileWriteCount => Volatile.Read(ref _fileWriteCount);
        public int UiPostCount => Volatile.Read(ref _uiPostCount);
        public int LastReportedPercent => Volatile.Read(ref _lastReportedPercent);

        public ExportProgressTracker(
            string currentExportPath,
            int totalCount,
            Action<int>? uiProgressCallback = null,
            int fileWriteIntervalMs = AssetExportService.DefaultCurrentExportWriteIntervalMs,
            int uiProgressIntervalMs = AssetExportService.DefaultExportUiProgressIntervalMs)
        {
            _currentExportPath = currentExportPath ?? string.Empty;
            _totalCount = Math.Max(1, totalCount);
            _uiProgressCallback = uiProgressCallback;
            _fileWriteIntervalMs = Math.Max(0, fileWriteIntervalMs);
            _uiProgressIntervalMs = Math.Max(0, uiProgressIntervalMs);

            var initialTicks = Environment.TickCount64 - Math.Max(_fileWriteIntervalMs, _uiProgressIntervalMs) - 1;
            _lastFileWriteTicks = initialTicks;
            _lastUiPostTicks = initialTicks;

            if (!string.IsNullOrWhiteSpace(_currentExportPath))
            {
                try
                {
                    SafePathGuard.ValidateWritableOutputPath(_currentExportPath);
                    var dir = Path.GetDirectoryName(_currentExportPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                }
                catch
                {
                }
            }
        }

        public void ReportAssetProgress(AssetItem asset, int completedCount, bool forceFlush = false)
        {
            var source = asset.SourceFile?.originalPath
                ?? asset.SourceFile?.fullName
                ?? asset.SourceFile?.fileName
                ?? asset.Handle?.OriginalPath;
            ReportCustomProgress(
                asset.TypeString,
                asset.Name,
                asset.PathID,
                source,
                completedCount,
                forceFlush);
        }

        public void ReportCustomProgress(
            string? typeString,
            string? name,
            long pathId,
            string? source,
            int completedCount,
            bool forceFlush = false)
        {
            bool isFinal = completedCount >= _totalCount;
            bool shouldForceWrite = forceFlush || isFinal || completedCount <= 1;

            TryWriteCurrentExportThrottled(typeString, name, pathId, source, completedCount, shouldForceWrite);
            TryPostUiProgressThrottled(completedCount, isFinal);
        }

        private void TryWriteCurrentExportThrottled(
            string? typeString,
            string? name,
            long pathId,
            string? source,
            int completedCount,
            bool forceFlush)
        {
            if (string.IsNullOrWhiteSpace(_currentExportPath))
            {
                return;
            }

            long nowTicks = Environment.TickCount64;
            if (!forceFlush)
            {
                long prevTicks = Interlocked.Read(ref _lastFileWriteTicks);
                if (nowTicks - prevTicks < _fileWriteIntervalMs)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref _lastFileWriteTicks, nowTicks, prevTicks) != prevTicks)
                {
                    return;
                }
            }
            else
            {
                Interlocked.Exchange(ref _lastFileWriteTicks, nowTicks);
            }

            bool lockTaken = false;
            try
            {
                if (forceFlush)
                {
                    Monitor.Enter(_fileWriteLock, ref lockTaken);
                }
                else
                {
                    Monitor.TryEnter(_fileWriteLock, ref lockTaken);
                    if (!lockTaken)
                    {
                        return;
                    }
                }

                File.WriteAllText(
                    _currentExportPath,
                    AssetExportService.FormatCurrentExportContent(typeString, name, pathId, source, completedCount, _totalCount),
                    Encoding.UTF8);
                Interlocked.Increment(ref _fileWriteCount);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning($"Failed to write current export progress file '{_currentExportPath}': {ex.Message}");
            }
            finally
            {
                if (lockTaken)
                {
                    Monitor.Exit(_fileWriteLock);
                }
            }
        }

        private void TryPostUiProgressThrottled(int completedCount, bool isFinal)
        {
            if (_uiProgressCallback == null)
            {
                return;
            }

            int percent = Math.Clamp((int)((double)completedCount / _totalCount * 100), 0, 100);
            int prevPercent = Volatile.Read(ref _lastReportedPercent);
            long nowTicks = Environment.TickCount64;
            long prevTicks = Interlocked.Read(ref _lastUiPostTicks);

            bool percentChanged = percent > prevPercent;
            bool timeElapsed = nowTicks - prevTicks >= _uiProgressIntervalMs;

            if (!isFinal && !percentChanged && !timeElapsed)
            {
                return;
            }

            if (percentChanged)
            {
                int currentPrev = prevPercent;
                while (percent > currentPrev)
                {
                    int exchanged = Interlocked.CompareExchange(ref _lastReportedPercent, percent, currentPrev);
                    if (exchanged == currentPrev)
                    {
                        Interlocked.Exchange(ref _lastUiPostTicks, nowTicks);
                        Interlocked.Increment(ref _uiPostCount);
                        _uiProgressCallback(percent);
                        return;
                    }
                    currentPrev = exchanged;
                }
                return;
            }

            if (isFinal || (timeElapsed && Interlocked.CompareExchange(ref _lastUiPostTicks, nowTicks, prevTicks) == prevTicks))
            {
                if (isFinal && prevPercent == percent)
                {
                    return;
                }
                Interlocked.Exchange(ref _lastReportedPercent, percent);
                Interlocked.Increment(ref _uiPostCount);
                _uiProgressCallback(percent);
            }
        }
    }

    public class ExportConversionContext : IDisposable
    {
        internal static StringComparer OutputPathComparer { get; } = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly List<SerializedFile> _assetsFiles;
        private readonly AssetsManager? _assetsManager;
        private readonly object? _filesLock;
        private readonly Func<AssetItem, ModelExportGroupReference?>? _findIndexedModelGroup;
        private readonly object _cacheLock = new();
        private readonly ConcurrentDictionary<string, byte> _reservedOutputPaths = new(OutputPathComparer);
        private readonly ConcurrentDictionary<string, int> _collisionCountersByStem = new(OutputPathComparer);
        private readonly ConcurrentDictionary<string, byte> _exportedModelGroupIds = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string Directory, string GroupId), byte> _claimedModelGroups = new();
        private readonly ConcurrentDictionary<AssetItem, Lazy<ModelExportGroupReference?>> _indexedModelGroups = new();
        internal const int HeavyDecodeConcurrency = 2;
        internal const int ImageDecodeConcurrency = 4;

        private readonly SemaphoreSlim _heavyDecodeGate;
        private readonly SemaphoreSlim _imageDecodeGate;
        private int _heavyAssetsExportedCount;
        private int _disposed;
        private int _cacheGeneration;
        private bool _animationMapsBuilding;
        private Dictionary<uint, string>? _bonePathHash;
        private Dictionary<uint, string>? _morphChannelNames;
        private Dictionary<Mesh, EagerModelGroupEntry>? _eagerModelGroupsByMesh;
        private HashSet<(SerializedFile File, long PathId)>? _knownNormalMaps;

        public ExportConversionContext(List<SerializedFile> assetsFiles, object? filesLock = null)
        {
            _assetsFiles = assetsFiles ?? new List<SerializedFile>();
            _filesLock = filesLock;
            _heavyDecodeGate = new SemaphoreSlim(HeavyDecodeConcurrency, HeavyDecodeConcurrency);
            _imageDecodeGate = new SemaphoreSlim(ImageDecodeConcurrency, ImageDecodeConcurrency);
        }

        public ExportConversionContext(AssetsManager assetsManager)
            : this(assetsManager.assetsFileList, assetsManager.loadLock)
        {
            _assetsManager = assetsManager;
        }

        internal ExportConversionContext(AssetBatchExportOptions options, string outputRoot, CancellationToken cancellationToken)
            : this(options.AssetsManager?.assetsFileList ?? options.AssetsFiles ?? new List<SerializedFile>(),
                options.AssetsManager?.loadLock ?? options.FilesLock)
        {
            _assetsManager = options.AssetsManager;
            _findIndexedModelGroup = options.FindIndexedModelGroup;
            OutputRoot = outputRoot;
            CancellationToken = cancellationToken;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _heavyDecodeGate.Dispose();
            _imageDecodeGate.Dispose();
        }

        internal IDisposable? AcquireDecodeGate(ClassIDType type, ExportMode mode, ExportOptionsState exportOptions)
        {
            if (DryRun || mode != ExportMode.Convert)
            {
                return null;
            }

            WorkloadKind? workloadKind;
            SemaphoreSlim? gate;
            switch (type)
            {
                case ClassIDType.Mesh:
                case ClassIDType.Animator:
                case ClassIDType.Avatar:
                    gate = _heavyDecodeGate;
                    workloadKind = WorkloadKind.MemoryBound;
                    break;
                case ClassIDType.AudioClip when exportOptions.ConvertAudio:
                case ClassIDType.Texture2D when exportOptions.ConvertTexture:
                case ClassIDType.Sprite when exportOptions.ConvertTexture:
                case ClassIDType.Texture2DArray when exportOptions.ConvertTexture:
                case ClassIDType.Cubemap when exportOptions.ConvertTexture:
                    gate = _imageDecodeGate;
                    workloadKind = WorkloadKind.CpuBound;
                    break;
                default:
                    return null;
            }

            WorkloadLease? coordinatorLease = null;
            if (!GlobalWorkloadCoordinator.Default.IsInsideCoordinatedWork)
            {
                coordinatorLease = GlobalWorkloadCoordinator.Default.AcquireLease(
                    new WorkloadDescriptor(
                        workloadKind.Value,
                        WorkloadPriority.Background,
                        Source: "AssetExportService.Decode"),
                    CancellationToken);
            }

            try
            {
                gate.Wait(CancellationToken);
                return new DecodeGateLease(gate, coordinatorLease);
            }
            catch
            {
                coordinatorLease?.Dispose();
                throw;
            }
        }

        internal void NotifyHeavyAssetExported()
        {
            if ((Interlocked.Increment(ref _heavyAssetsExportedCount) & 7) == 0)
            {
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
        }

        private sealed class DecodeGateLease : IDisposable
        {
            private SemaphoreSlim? _gate;
            private WorkloadLease? _coordinatorLease;
            public DecodeGateLease(SemaphoreSlim gate, WorkloadLease? coordinatorLease)
            {
                _gate = gate;
                _coordinatorLease = coordinatorLease;
            }
            public void Dispose()
            {
                Interlocked.Exchange(ref _gate, null)?.Release();
                Interlocked.Exchange(ref _coordinatorLease, null)?.Dispose();
            }
        }

        public CancellationToken CancellationToken { get; init; }
        public bool DryRun { get; init; }
        public Action<AssetItem, string>? FileExported { get; init; }
        internal object ModelOutputLock { get; } = new();
        internal string? OutputRoot { get; init; }
        internal bool OverwriteExistingFiles { get; init; }
        public int ReservedPathCount => _reservedOutputPaths.Count;

        public void InvalidateDynamicCaches()
        {
            lock (_cacheLock)
            {
                _cacheGeneration++;
                _bonePathHash = null;
                _morphChannelNames = null;
                _eagerModelGroupsByMesh = null;
                _knownNormalMaps = null;
                _indexedModelGroups.Clear();
            }
        }

        private List<SerializedFile> SnapshotAssetsFiles()
        {
            if (_filesLock != null)
            {
                lock (_filesLock)
                {
                    return _assetsFiles.ToList();
                }
            }
            return _assetsFiles.ToList();
        }

        public bool IsModelGroupExported(string? groupId)
            => !string.IsNullOrWhiteSpace(groupId) && _exportedModelGroupIds.ContainsKey(groupId);

        public bool TryMarkModelGroupExported(string? groupId)
            => string.IsNullOrWhiteSpace(groupId) || _exportedModelGroupIds.TryAdd(groupId, 0);

        public void UnmarkModelGroupExported(string? groupId)
        {
            if (!string.IsNullOrWhiteSpace(groupId))
            {
                _exportedModelGroupIds.TryRemove(groupId, out _);
            }
        }

        internal bool TryClaimModelGroup(string directory, string groupId)
        {
            var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (OperatingSystem.IsWindows())
            {
                normalizedDirectory = normalizedDirectory.ToUpperInvariant();
            }
            return _claimedModelGroups.TryAdd((normalizedDirectory, groupId), 0);
        }

        internal ModelExportGroupReference? GetIndexedModelGroup(AssetItem item)
        {
            var findGroup = _findIndexedModelGroup;
            if (findGroup == null)
            {
                return null;
            }

            return _indexedModelGroups.GetOrAdd(item, static (sourceItem, lookup) =>
                new Lazy<ModelExportGroupReference?>(() => lookup(sourceItem)), findGroup).Value;
        }

        public Dictionary<uint, string> BonePathHash
        {
            get
            {
                var cached = Volatile.Read(ref _bonePathHash);
                if (cached != null)
                {
                    return cached;
                }

                return GetOrBuildAnimationMaps(returnBonePathHash: true);
            }
        }

        public Dictionary<uint, string> MorphChannelNames
        {
            get
            {
                var cached = Volatile.Read(ref _morphChannelNames);
                if (cached != null)
                {
                    return cached;
                }

                return GetOrBuildAnimationMaps(returnBonePathHash: false);
            }
        }

        private Dictionary<uint, string> GetOrBuildAnimationMaps(bool returnBonePathHash)
        {
            while (true)
            {
                int generation;
                bool isLazy;
                lock (_cacheLock)
                {
                    var existing = returnBonePathHash ? _bonePathHash : _morphChannelNames;
                    if (existing != null)
                    {
                        return existing;
                    }

                    if (_animationMapsBuilding)
                    {
                        Monitor.Wait(_cacheLock);
                        continue;
                    }

                    _animationMapsBuilding = true;
                    generation = _cacheGeneration;
                    isLazy = _assetsManager?.LazyLoading == true;
                }

                Dictionary<uint, string>? builtBonePathHash = null;
                Dictionary<uint, string>? builtMorphChannelNames = null;
                try
                {
                    if (isLazy)
                    {
                        (builtBonePathHash, builtMorphChannelNames) = BuildLazyAnimationMaps();
                    }
                    else
                    {
                        var filesSnapshot = SnapshotAssetsFiles();
                        if (returnBonePathHash)
                        {
                            builtBonePathHash = AssetExportHelper.BuildBonePathHash(filesSnapshot);
                        }
                        else
                        {
                            builtMorphChannelNames = AssetExportHelper.BuildMorphChannelNames(filesSnapshot);
                        }
                    }
                }
                finally
                {
                    lock (_cacheLock)
                    {
                        if (_cacheGeneration == generation)
                        {
                            if (builtBonePathHash != null)
                            {
                                _bonePathHash ??= builtBonePathHash;
                            }

                            if (builtMorphChannelNames != null)
                            {
                                _morphChannelNames ??= builtMorphChannelNames;
                            }
                        }

                        _animationMapsBuilding = false;
                        Monitor.PulseAll(_cacheLock);
                    }
                }

                var result = returnBonePathHash ? builtBonePathHash : builtMorphChannelNames;
                if (result != null)
                {
                    return result;
                }
            }
        }

        private (Dictionary<uint, string> BonePathHash, Dictionary<uint, string> MorphChannelNames) BuildLazyAnimationMaps()
        {
            var bonePathHash = new Dictionary<uint, string>();
            var morphChannelNames = new Dictionary<uint, string>();
            var temporaryHandles = new List<AssetHandle>();
            try
            {
                foreach (var (obj, handle, wasMaterialized) in ResolveLoadedAssetsWithTracking(_assetsManager!,
                    static type => type is ClassIDType.Transform or ClassIDType.RectTransform or ClassIDType.Avatar or ClassIDType.Mesh))
                {
                    AssetExportHelper.CollectBonePathHash(obj, bonePathHash);
                    AssetExportHelper.CollectMorphChannelNames(obj, morphChannelNames);
                    if (obj is Mesh mesh)
                    {
                        mesh.ReleaseProcessedData();
                        if (!wasMaterialized && handle != null)
                        {
                            LazyAssetResolutionService.UnloadAsset(handle);
                        }
                    }
                    else if (!wasMaterialized && handle != null)
                    {
                        temporaryHandles.Add(handle);
                    }
                }
            }
            finally
            {
                for (int i = 0; i < temporaryHandles.Count; i++)
                {
                    LazyAssetResolutionService.UnloadAsset(temporaryHandles[i]);
                }
            }

            return (bonePathHash, morphChannelNames);
        }

        public Dictionary<Mesh, EagerModelGroupEntry> EagerModelGroupsByMesh
        {
            get
            {
                var cached = Volatile.Read(ref _eagerModelGroupsByMesh);
                if (cached != null)
                {
                    return cached;
                }
                lock (_cacheLock)
                {
                    return _eagerModelGroupsByMesh ??= AssetExportService.BuildEagerModelGroupLookup(SnapshotAssetsFiles());
                }
            }
        }

        public bool IsKnownNormalMap(Texture2D? texture)
        {
            if (texture == null)
            {
                return false;
            }

            var cached = Volatile.Read(ref _knownNormalMaps);
            if (cached == null)
            {
                lock (_cacheLock)
                {
                    cached = _knownNormalMaps;
                    if (cached == null)
                    {
                        cached = _knownNormalMaps = _assetsManager?.LazyLoading == true
                            ? BuildLazyNormalMapKeys(_assetsManager)
                            : AssetExportHelper.BuildKnownNormalMapKeys(SnapshotAssetsFiles());
                    }
                }
            }

            return cached.Contains((texture.assetsFile, texture.m_PathID));
        }

        private HashSet<(SerializedFile File, long PathId)> BuildLazyNormalMapKeys(AssetsManager manager)
        {
            var keys = new HashSet<(SerializedFile File, long PathId)>();
            var singleMaterial = new Material[1];
            foreach (var (obj, handle, wasMaterialized) in ResolveLoadedAssetsWithTracking(manager, static type => type == ClassIDType.Material))
            {
                if (obj is Material mat)
                {
                    singleMaterial[0] = mat;
                    foreach (var key in AssetExportHelper.BuildKnownNormalMapKeysForMaterials(singleMaterial))
                    {
                        keys.Add(key);
                    }
                }
                if (!wasMaterialized && handle != null)
                {
                    LazyAssetResolutionService.UnloadAsset(handle);
                }
            }

            return keys;
        }

        private IEnumerable<(AssetStudio.Object Asset, AssetHandle? Handle, bool WasMaterialized)> ResolveLoadedAssetsWithTracking(
            AssetsManager manager,
            Func<ClassIDType, bool> include)
        {
            // A persisted index also contains detached handles. Resolve the metadata for sources resident in this batch.
            foreach (var file in SnapshotAssetsFiles().OrderBy(file => file.originalPath ?? file.fullName, StringComparer.Ordinal)
                .ThenBy(file => file.fullName, StringComparer.Ordinal).ThenBy(file => file.fileName, StringComparer.Ordinal))
            {
                var origin = AssetHandleOrigin.Intern(file);
                foreach (var info in file.m_Objects)
                {
                    CancellationToken.ThrowIfCancellationRequested();
                    if (!include(ClassIDTypeHelper.FromClassId(info.classID)))
                    {
                        continue;
                    }

                    var handle = manager.ProjectIndex.GetHandle(new AssetHandleKey(origin.KeyOriginId, info.m_PathID));
                    if (handle != null)
                    {
                        bool wasMaterialized = handle.RealObject != null;
                        if (handle.SourceFile?.reader == null)
                        {
                            handle.SourceFile = file;
                        }
                        if (manager.ResolveHandle(handle) is { } asset)
                        {
                            yield return (asset, handle, wasMaterialized);
                        }
                    }
                }
            }
        }

        public bool TryGetAssetFilePath(
            string directory,
            string fileName,
            string extension,
            AssetItem asset,
            out string filePath)
        {
            CancellationToken.ThrowIfCancellationRequested();
            fileName = AssetExportService.FixFileName(fileName);
            var fullDirectory = Path.GetFullPath(directory);
            var root = OutputRoot ?? fullDirectory;
            filePath = Resolve(fileName);
            if (_reservedOutputPaths.TryAdd(filePath, 0))
            {
                return OverwriteExistingFiles || !File.Exists(filePath);
            }

            var uniqueId = asset.Handle?.UniqueID;
            if (string.IsNullOrWhiteSpace(uniqueId) && asset.SourceFile != null)
            {
                uniqueId = AssetHandle.BuildUniqueID(asset.SourceFile, asset.PathID);
            }
            if (string.IsNullOrWhiteSpace(uniqueId))
            {
                uniqueId = asset.UniqueID;
            }
            if (string.IsNullOrWhiteSpace(uniqueId))
            {
                uniqueId = $"{asset.Type}:{asset.PathID.ToString(CultureInfo.InvariantCulture)}:{AssetExportService.GetAssetSourcePath(asset)}";
            }

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uniqueId)))
                .Substring(0, 8)
                .ToLowerInvariant();
            var suffix = $"_{asset.PathID.ToString(CultureInfo.InvariantCulture)}_{hash}";
            filePath = ResolveWithSuffix(suffix);
            if (_reservedOutputPaths.TryAdd(filePath, 0))
            {
                return OverwriteExistingFiles || !File.Exists(filePath);
            }

            var stemKey = Path.Combine(fullDirectory, fileName + suffix + extension);
            while (true)
            {
                var collisionIndex = _collisionCountersByStem.AddOrUpdate(stemKey, 1, static (_, prev) => prev + 1);
                var indexSuffix = $"{suffix}_{collisionIndex.ToString(CultureInfo.InvariantCulture)}";
                filePath = ResolveWithSuffix(indexSuffix);
                if (_reservedOutputPaths.TryAdd(filePath, 0))
                {
                    return OverwriteExistingFiles || !File.Exists(filePath);
                }
            }

            string ResolveWithSuffix(string collisionSuffix)
            {
                var baseLength = Math.Min(fileName.Length, Math.Max(1, 120 - collisionSuffix.Length));
                return Resolve(fileName[..baseLength] + collisionSuffix);
            }

            string Resolve(string stem)
            {
                var relativePath = Path.GetRelativePath(root, Path.Combine(fullDirectory, stem + extension));
                var path = SafePathGuard.ResolveSafePath(root, relativePath, allowMixedSeparators: false, validateNoReparsePointEscape: true);
                SafePathGuard.ValidateWritableOutputPath(path, root);
                return path;
            }
        }

        internal void EnsureExportDirectory(string directory)
        {
            if (DryRun)
            {
                return;
            }

            if (OutputRoot != null)
            {
                SafePathGuard.EnsureSafeDirectory(OutputRoot, directory, allowEqualToRoot: true);
                return;
            }
            Directory.CreateDirectory(directory);
        }
    }

    public sealed class AssetExportService
    {
        public const int DefaultCurrentExportWriteIntervalMs = 250;
        public const int DefaultExportUiProgressIntervalMs = 50;
        public const int DefaultExtractionProgressThrottleMs = 50;
        public const int DefaultLazyExportBatchSourceFileLimit = 16;
        public const long DefaultLazyExportBatchByteLimit = 256L * 1024L * 1024L; // 256 MiB

        public static int GetExportThreadCount(int requestedDegreeOfParallelism = 0)
        {
            if (requestedDegreeOfParallelism > 0)
            {
                return requestedDegreeOfParallelism;
            }

            return Math.Clamp(
                AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_EXPORT_THREADS", 1.0),
                1,
                16);
        }

        public static int GetExtractionThreadCount(int requestedDegreeOfParallelism = 0)
        {
            if (requestedDegreeOfParallelism > 0)
            {
                return requestedDegreeOfParallelism;
            }

            return Math.Clamp(
                AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_EXTRACT_THREADS", 1.0),
                1,
                16);
        }

        public static bool ShouldSkipConvertedAsset(AssetItem item)
        {
            ArgumentNullException.ThrowIfNull(item);

            if (!item.IsFbxSubAsset())
            {
                return false;
            }

            if (item.Type is ClassIDType.Material or ClassIDType.Shader)
            {
                return true;
            }

            return item.Handle == null && (item.Asset is Material || item.Asset is Shader);
        }

        public static List<AssetItem> OrderConvertedAssetsForExport(IEnumerable<AssetItem> assets)
        {
            ArgumentNullException.ThrowIfNull(assets);

            return assets
                .OrderBy(x => x.Type == ClassIDType.Texture2D ? 0 : x.Type == ClassIDType.Material ? 1 : 2)
                .ThenBy(GetAssetSourcePath, StringComparer.Ordinal)
                .ThenBy(x => x.SourceFile?.fileName ?? x.Handle?.SerializedFileName, StringComparer.Ordinal)
                .ThenBy(x => x.PathID)
                .ToList();
        }

        private static IEnumerable<IEnumerable<AssetItem>> GroupConvertedAssetsForParallelExport(
            IReadOnlyList<AssetItem> assets,
            string outputDirectory,
            AssetGroupOption grouping,
            ExportConversionContext context,
            bool useEagerModelGroups)
        {
            var directories = assets.GroupBy(asset => Path.GetFullPath(GetExportDirectory(outputDirectory, asset, grouping)),
                ExportConversionContext.OutputPathComparer);
            foreach (var directory in directories)
            {
                var items = directory.ToArray();
                if (items.Length == 1)
                {
                    yield return items;
                    continue;
                }

                bool restoresTextExtensions = items.Any(asset => asset.Type == ClassIDType.TextAsset);
                var groupParents = Enumerable.Range(0, items.Length).ToArray();
                var names = new Dictionary<string, int>(ExportConversionContext.OutputPathComparer);
                var groupIds = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < items.Length; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var item = items[i];
                    if (!ContextualModelExport.CanExport(item.Type))
                    {
                        AddName(item.Name, i);
                        continue;
                    }

                    var indexedGroup = context.GetIndexedModelGroup(item);

                    var name = GetExportFileName(item);
                    if (item.Type == ClassIDType.Avatar)
                    {
                        AddName(name, i);
                    }
                    if (item.Type == ClassIDType.Animator && item.Asset is Animator animator
                        && animator.m_Avatar != null && animator.m_Avatar.TryGet(out var linkedAvatar))
                    {
                        AddName(linkedAvatar.m_Name, i);
                    }

                    if (indexedGroup != null)
                    {
                        Link(groupIds, indexedGroup.Id, i);
                        AddName(string.IsNullOrWhiteSpace(indexedGroup.Name) ? name : indexedGroup.Name, i);
                    }
                    else if (useEagerModelGroups && item.Type == ClassIDType.Mesh && item.Asset is Mesh mesh
                        && context.EagerModelGroupsByMesh.TryGetValue(mesh, out var eagerGroup))
                    {
                        AddName(eagerGroup.GroupName, i);
                    }
                    else
                    {
                        AddName(name, i);
                    }
                }

                foreach (var group in items.Select((item, i) => (Item: item, Index: FindGroup(i)))
                    .GroupBy(pair => pair.Index, pair => pair.Item))
                {
                    yield return group;
                }

                void AddName(string rawName, int index)
                {
                    string name = FixFileName(rawName);
                    int extensionStart = name.IndexOf('.', 1);
                    string outputStem = restoresTextExtensions && extensionStart > 0
                        ? FixFileName(name[..extensionStart])
                        : name;
                    Link(names, $"{items[index].TypeString}\0{outputStem}", index);
                }

                void Link(Dictionary<string, int> owners, string key, int index)
                {
                    if (owners.TryGetValue(key, out int owner))
                    {
                        groupParents[FindGroup(index)] = FindGroup(owner);
                    }
                    else
                    {
                        owners.Add(key, index);
                    }
                }

                int FindGroup(int index)
                {
                    while (groupParents[index] != index)
                    {
                        groupParents[index] = groupParents[groupParents[index]];
                        index = groupParents[index];
                    }
                    return index;
                }
            }
        }

        public static List<AssetItem> FilterAndOrderAssetsForExport(IReadOnlyList<AssetItem> items, ExportMode mode)
        {
            ArgumentNullException.ThrowIfNull(items);

            if (mode != ExportMode.Convert)
            {
                return items.ToList();
            }

            var filtered = new List<AssetItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!ShouldSkipConvertedAsset(item))
                {
                    filtered.Add(item);
                }
            }

            return OrderConvertedAssetsForExport(filtered);
        }

        public static List<IReadOnlyList<AssetItem>> BuildBatchExecutionPhases(
            IReadOnlyList<AssetItem> batchItems,
            ExportMode mode)
        {
            ArgumentNullException.ThrowIfNull(batchItems);

            if (mode != ExportMode.Convert || batchItems.Count <= 1)
            {
                return new List<IReadOnlyList<AssetItem>>(1) { batchItems };
            }

            var textures = new List<AssetItem>();
            var materials = new List<AssetItem>();
            var others = new List<AssetItem>();

            for (int i = 0; i < batchItems.Count; i++)
            {
                var item = batchItems[i];
                if (item.Type == ClassIDType.Texture2D)
                {
                    textures.Add(item);
                }
                else if (item.Type == ClassIDType.Material)
                {
                    materials.Add(item);
                }
                else
                {
                    others.Add(item);
                }
            }

            var phases = new List<IReadOnlyList<AssetItem>>(3);
            if (textures.Count > 0) phases.Add(textures);
            if (materials.Count > 0) phases.Add(materials);
            if (others.Count > 0) phases.Add(others);
            return phases;
        }

        public static bool ArenaIndicesContainType(
            AssetIndexArena arena,
            IReadOnlyList<int> arenaIndices,
            ClassIDType targetType)
        {
            ArgumentNullException.ThrowIfNull(arena);
            ArgumentNullException.ThrowIfNull(arenaIndices);

            var arenaCount = arena.Count;
            for (var i = 0; i < arenaIndices.Count; i++)
            {
                var idx = arenaIndices[i];
                if ((uint)idx < (uint)arenaCount && arena.GetType(idx) == targetType)
                {
                    return true;
                }
            }

            return false;
        }

        public static List<AssetItem> MaterializeArenaItemsForExport(
            AssetIndexArena arena,
            IReadOnlyList<int> arenaIndices,
            ExportMode mode)
        {
            ArgumentNullException.ThrowIfNull(arena);
            ArgumentNullException.ThrowIfNull(arenaIndices);

            var arenaCount = arena.Count;
            var items = new List<AssetItem>(arenaIndices.Count);
            for (var i = 0; i < arenaIndices.Count; i++)
            {
                var idx = arenaIndices[i];
                if ((uint)idx >= (uint)arenaCount)
                {
                    continue;
                }

                if (mode == ExportMode.Convert)
                {
                    var type = arena.GetType(idx);
                    if (type is ClassIDType.Material or ClassIDType.Shader
                        && AssetItem.ContainsFbxSegment(arena.GetContainer(idx)))
                    {
                        continue;
                    }
                }

                items.Add(new AssetItem(arena.MaterializeHandle(idx), idx));
            }

            return mode == ExportMode.Convert
                ? OrderConvertedAssetsForExport(items)
                : items;
        }

        public static List<LazyExportSourceBatch> BuildLazyExportBatches(
            IReadOnlyList<AssetItem> items,
            Func<AssetItem, string?> sourcePathResolver,
            int maxSourceFilesPerBatch = DefaultLazyExportBatchSourceFileLimit,
            long maxAssetBytesPerBatch = DefaultLazyExportBatchByteLimit)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(sourcePathResolver);

            maxSourceFilesPerBatch = Math.Max(1, maxSourceFilesPerBatch);
            maxAssetBytesPerBatch = Math.Max(1L, maxAssetBytesPerBatch);

            var batches = new List<LazyExportSourceBatch>();
            if (items.Count == 0)
            {
                return batches;
            }

            var comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            var sourceGroupOrder = new List<string>();
            var itemsBySource = new Dictionary<string, List<AssetItem>>(comparer);
            var bytesBySource = new Dictionary<string, long>(comparer);

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null)
                {
                    continue;
                }

                var rawSource = sourcePathResolver(item) ?? string.Empty;
                var groupKey = rawSource.Trim();
                if (!itemsBySource.TryGetValue(groupKey, out var groupItems))
                {
                    groupItems = new List<AssetItem>();
                    itemsBySource[groupKey] = groupItems;
                    bytesBySource[groupKey] = 0L;
                    sourceGroupOrder.Add(groupKey);
                }

                groupItems.Add(item);
                var itemBytes = Math.Max(0L, item.FullSize > 0 ? item.FullSize : item.Size);
                bytesBySource[groupKey] += itemBytes;
            }

            var currentSourcePaths = new List<string>(maxSourceFilesPerBatch);
            var currentItems = new List<AssetItem>();
            long currentBytes = 0L;

            void FlushBatch()
            {
                if (currentItems.Count == 0)
                {
                    return;
                }

                batches.Add(new LazyExportSourceBatch(
                    currentSourcePaths.ToArray(),
                    currentItems.ToArray(),
                    currentBytes));
                currentSourcePaths.Clear();
                currentItems.Clear();
                currentBytes = 0L;
            }

            for (int g = 0; g < sourceGroupOrder.Count; g++)
            {
                var sourceKey = sourceGroupOrder[g];
                var groupItems = itemsBySource[sourceKey];
                var groupBytes = bytesBySource[sourceKey];
                var hasSourcePath = !string.IsNullOrEmpty(sourceKey);

                var exceedsFileLimit = hasSourcePath && currentSourcePaths.Count >= maxSourceFilesPerBatch;
                var exceedsByteLimit = currentItems.Count > 0 && currentBytes + groupBytes > maxAssetBytesPerBatch;
                if (exceedsFileLimit || exceedsByteLimit)
                {
                    FlushBatch();
                }

                if (hasSourcePath)
                {
                    currentSourcePaths.Add(sourceKey);
                }
                currentItems.AddRange(groupItems);
                currentBytes += groupBytes;
            }

            FlushBatch();
            return batches;
        }

        public static string GetUniqueDirectoryPath(string directoryPath)
        {
            var candidate = directoryPath;
            for (var i = 1; Directory.Exists(candidate); i++)
            {
                candidate = $"{directoryPath} ({i})";
            }
            return candidate;
        }

        public static string ReserveUniqueDirectoryPath(
            string directoryPath,
            ConcurrentDictionary<string, byte> reservedPaths)
        {
            ArgumentNullException.ThrowIfNull(reservedPaths);
            var fullBasePath = Path.GetFullPath(directoryPath);
            var candidate = fullBasePath;
            for (var i = 1; ; i++)
            {
                if (reservedPaths.TryAdd(candidate, 0) && !Directory.Exists(candidate))
                {
                    return candidate;
                }
                candidate = $"{fullBasePath} ({i})";
            }
        }

        public static string GetUniqueFilePath(string filePath)
        {
            if (!File.Exists(filePath)) return filePath;

            var directory = Path.GetDirectoryName(filePath) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(filePath);
            var extension = Path.GetExtension(filePath);
            for (var i = 1; ; i++)
            {
                var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
                if (!File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        public static string ReserveUniqueFilePath(
            string filePath,
            ConcurrentDictionary<string, byte> reservedPaths)
        {
            ArgumentNullException.ThrowIfNull(reservedPaths);
            var fullFilePath = Path.GetFullPath(filePath);
            var directory = Path.GetDirectoryName(fullFilePath) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(fullFilePath);
            var extension = Path.GetExtension(fullFilePath);

            var candidate = fullFilePath;
            for (var i = 1; ; i++)
            {
                if (reservedPaths.TryAdd(candidate, 0) && !File.Exists(candidate))
                {
                    return candidate;
                }
                candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            }
        }

        public static bool IsPathWithinRoot(string candidatePath, string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootDirectory))
            {
                return false;
            }

            var rootFull = Path.GetFullPath(rootDirectory);
            var rootWithSeparator = rootFull
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var candidateFull = Path.GetFullPath(candidatePath);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            return string.Equals(candidateFull, rootFull, comparison)
                || candidateFull.StartsWith(rootWithSeparator, comparison);
        }

        public static bool TryBuildSafeChildPath(
            string rootDirectory,
            string? relativeEntryPath,
            out string fullPath,
            out string? blockReason) =>
            BundleExtractor.TryBuildSafeChildPath(rootDirectory, relativeEntryPath, out fullPath, out blockReason);

        public static string GetExportDirectory(string savePath, AssetItem asset, AssetGroupOption grouping)
        {
            return grouping switch
            {
                AssetGroupOption.Container when !string.IsNullOrEmpty(asset.Container) => Path.Combine(savePath, GetSafeRelativeExportDirectory(asset.Container)),
                AssetGroupOption.SourceFile => GetSourceFileExportPath(savePath, asset),
                AssetGroupOption.TypeName => Path.Combine(savePath, FixFileName(asset.TypeString)),
                AssetGroupOption.None => savePath,
                _ => savePath,
            };
        }

        public static string GetSourceFileExportPath(string savePath, AssetItem asset)
        {
            var originalPath = !string.IsNullOrWhiteSpace(asset.SourceFile?.originalPath)
                ? asset.SourceFile.originalPath
                : asset.Handle?.OriginalPath;
            var serializedFileName = !string.IsNullOrWhiteSpace(asset.SourceFile?.fileName)
                ? asset.SourceFile.fileName
                : asset.Handle?.SerializedFileName;

            if (!string.IsNullOrWhiteSpace(originalPath))
            {
                var containerFileName = Path.GetFileName(originalPath);
                if (!string.IsNullOrWhiteSpace(containerFileName)
                    && !string.IsNullOrWhiteSpace(serializedFileName)
                    && !string.Equals(containerFileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(
                        savePath,
                        FixFileName(containerFileName) + "_export",
                        FixFileName(serializedFileName));
                }

                if (!string.IsNullOrWhiteSpace(containerFileName))
                {
                    return Path.Combine(savePath, FixFileName(containerFileName) + "_export");
                }
            }

            return Path.Combine(savePath, FixFileName(serializedFileName ?? "Unknown") + "_export");
        }

        public static string GetSafeRelativeExportDirectory(string? container)
        {
            if (string.IsNullOrWhiteSpace(container))
            {
                return string.Empty;
            }

            var directory = Path.GetDirectoryName(container.Replace('\\', '/')) ?? string.Empty;
            var safeParts = directory
                .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part.Trim() is not "." and not "..")
                .Select(FixFileName)
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();
            return safeParts.Length == 0 ? string.Empty : Path.Combine(safeParts);
        }

        public static string GetAssetSourcePath(AssetItem asset)
        {
            var sourceFile = asset.SourceFile;
            if (!string.IsNullOrWhiteSpace(sourceFile?.originalPath))
            {
                return sourceFile.originalPath;
            }
            if (!string.IsNullOrWhiteSpace(sourceFile?.fullName))
            {
                return sourceFile.fullName;
            }
            return asset.Handle?.OriginalPath ?? string.Empty;
        }

        public static string GetExportFileName(AssetItem item)
        {
            if (item.Type == ClassIDType.Shader && item.Asset is Shader shader)
                return AssetExportHelper.GetShaderName(shader);
            var fbxContainer = GetFbxContainerPath(item.Container);
            if (fbxContainer != null && item.Type is ClassIDType.Mesh or ClassIDType.Animator)
            {
                var name = Path.GetFileNameWithoutExtension(fbxContainer);
                if (!string.IsNullOrEmpty(name))
                {
                    return name;
                }
            }

            return item.Name;
        }

        public static string? GetFbxContainerPath(string? container)
        {
            if (string.IsNullOrEmpty(container))
            {
                return null;
            }

            var parts = container.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var path = string.Empty;
            foreach (var part in parts)
            {
                path = string.IsNullOrEmpty(path) ? part : Path.Combine(path, part);
                if (string.Equals(Path.GetExtension(part), ".fbx", StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }

            return null;
        }

        public static string GetRawExtension(AssetItem asset, ExportOptionsState options)
        {
            if (!options.RestoreExtensionName) return ".dat";
            return asset.Asset switch
            {
                Texture2D => ".tex",
                TextAsset => GetTextAssetExtension(asset, options),
                Shader => ".shader",
                ComputeShader => ".compute",
                Font font => AssetExportHelper.GetFontExtension(font),
                MovieTexture => ".ogv",
                VideoClip m_VideoClip when !string.IsNullOrEmpty(m_VideoClip.m_OriginalPath) => SanitizeExtension(Path.GetExtension(m_VideoClip.m_OriginalPath), ".mp4"),
                AudioClip m_AudioClip => new AudioClipConverter(m_AudioClip).GetExtensionName(),
                _ => ".dat",
            };
        }

        public static string GetTextAssetExtension(AssetItem asset, ExportOptionsState options) =>
            AssetExportHelper.GetTextAssetExtension(asset.Name, asset.Container, () => (asset.Asset as TextAsset)?.m_Script, options.RestoreExtensionName);

        public static string SanitizeExtension(string? extension, string fallback) =>
            AssetExportHelper.SanitizeExtension(extension, fallback);

        public static string FixFileName(string? name) => AssetExportHelper.SanitizeExportFileName(name);

        public static string FormatCurrentExportContent(
            string? typeString,
            string? name,
            long pathId,
            string? source,
            int index,
            int count)
        {
            return $"Exporting {index}/{count}{Environment.NewLine}" +
                   $"Type: {typeString}{Environment.NewLine}" +
                   $"Name: {name}{Environment.NewLine}" +
                   $"PathID: {pathId}{Environment.NewLine}" +
                   $"Source: {source}{Environment.NewLine}";
        }

        public static void WriteCurrentExport(string path, AssetItem asset, int index, int count)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                File.WriteAllText(path,
                    FormatCurrentExportContent(
                        asset.TypeString,
                        asset.Name,
                        asset.PathID,
                        asset.SourceFile?.originalPath ?? asset.SourceFile?.fullName ?? asset.SourceFile?.fileName,
                        index,
                        count),
                    Encoding.UTF8);
            }
            catch
            {
            }
        }

        public static void ClearCurrentExport(string savePath)
        {
            try
            {
                var path = Path.Combine(savePath, "export-current.txt");
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        public static void TryDeletePartialExport(string filePath) => AssetExportHelper.TryDeletePartialExport(filePath);

        public static void WriteBytesExport(string filePath, byte[] data) => AssetExportHelper.WriteBytesExport(filePath, data);

        public static void WriteTextExport(string filePath, string text) => AssetExportHelper.WriteTextExport(filePath, text);

        public static void WriteRawAssetData(AssetStudio.Object asset, string filePath)
        {
            asset.assetsFile.ObjectInfoDic.TryGetValue(asset.m_PathID, out var objectInfo);
            objectInfo ??= new ObjectInfo
            {
                byteStart = asset.reader.byteStart,
                byteSize = asset.byteSize,
                classID = (int)asset.type,
                m_PathID = asset.m_PathID,
                serializedType = asset.serializedType
            };

            var outputCreated = false;
            try
            {
                using var output = new FileStream(
                    filePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1024 * 1024,
                    FileOptions.SequentialScan);
                outputCreated = true;
                asset.assetsFile.WriteRawObject(objectInfo, output);
            }
            catch
            {
                if (outputCreated)
                {
                    TryDeletePartialExport(filePath);
                }
                throw;
            }
        }

        public static string? WriteErrorReport(
            string savePath,
            IReadOnlyList<string> exportErrors,
            IReadOnlyList<string>? loggedErrors = null)
        {
            var rawLoadErrors = loggedErrors ?? Array.Empty<string>();
            var rawExportErrors = exportErrors ?? Array.Empty<string>();
            if (rawLoadErrors.Count == 0 && rawExportErrors.Count == 0)
            {
                return null;
            }

            var seenErrors = new HashSet<string>(StringComparer.Ordinal);
            var loadErrors = new List<string>(rawLoadErrors.Count);
            for (int i = 0; i < rawLoadErrors.Count; i++)
            {
                var entry = rawLoadErrors[i];
                if (entry == null)
                {
                    continue;
                }

                if (seenErrors.Add(entry.Trim()))
                {
                    loadErrors.Add(entry);
                }
            }

            var dedupExportErrors = new List<string>(rawExportErrors.Count);
            for (int i = 0; i < rawExportErrors.Count; i++)
            {
                var entry = rawExportErrors[i];
                if (entry == null)
                {
                    continue;
                }

                if (seenErrors.Add(entry.Trim()))
                {
                    dedupExportErrors.Add(entry);
                }
            }

            if (loadErrors.Count == 0 && dedupExportErrors.Count == 0)
            {
                return null;
            }

            var errorReportPath = Path.Combine(savePath, "errors.txt");
            try
            {
                Directory.CreateDirectory(savePath);
                using (var writer = new StreamWriter(errorReportPath, false, Encoding.UTF8))
                {
                    var identity = ExportBuildIdentity.Resolve(typeof(AssetExportService).Assembly);
                    writer.WriteLine("AssetStudio error report");
                    writer.WriteLine($"Version: {identity.DisplayVersion}");
                    if (!string.IsNullOrEmpty(identity.CommitHash))
                    {
                        writer.WriteLine($"Commit: {identity.CommitHash}");
                    }
                    writer.WriteLine($"Created at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    writer.WriteLine();

                    if (loadErrors.Count > 0)
                    {
                        writer.WriteLine($"Logged errors ({loadErrors.Count})");
                        writer.WriteLine(new string('=', 80));
                        for (int i = 0; i < loadErrors.Count; i++)
                        {
                            writer.WriteLine($"[{i + 1}]");
                            writer.WriteLine(loadErrors[i]);
                            writer.WriteLine();
                        }
                    }

                    if (dedupExportErrors.Count > 0)
                    {
                        writer.WriteLine($"Export errors ({dedupExportErrors.Count})");
                        writer.WriteLine(new string('=', 80));
                        for (int i = 0; i < dedupExportErrors.Count; i++)
                        {
                            writer.WriteLine($"[{i + 1}]");
                            writer.WriteLine(dedupExportErrors[i]);
                            writer.WriteLine();
                        }
                    }
                }
                return errorReportPath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: errorReportPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to write export error report '{errorReportPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return null;
            }
        }

        public static ExportReport BuildBulkExportReport(
            BulkExportSummary summary,
            string outputDirectory,
            ExportOptionsState? exportOptions = null,
            long elapsedMs = 0)
        {
            var identity = ExportBuildIdentity.Resolve(typeof(AssetExportService).Assembly);
            var diagnostics = new List<ExportDiagnostic>();
            if (summary.Errors != null)
            {
                for (int i = 0; i < summary.Errors.Count; i++)
                {
                    var msg = summary.Errors[i];
                    if (string.IsNullOrWhiteSpace(msg)) continue;
                    diagnostics.Add(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "ExportError",
                        Message = msg
                    });
                }
            }

            var optionsDict = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (exportOptions != null)
            {
                optionsDict["convertTexture"] = exportOptions.ConvertTexture.ToString(CultureInfo.InvariantCulture);
                optionsDict["convertAudio"] = exportOptions.ConvertAudio.ToString(CultureInfo.InvariantCulture);
                optionsDict["imageFormat"] = exportOptions.ConvertTextureFormat.ToString();
                optionsDict["modelFormat"] = exportOptions.ModelFormat.ToString();
                optionsDict["exportAnimations"] = exportOptions.ExportAnimations.ToString(CultureInfo.InvariantCulture);
            }

            return new ExportReport
            {
                Operation = "BatchAssetExport",
                Status = summary.OutcomeStatus,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                ElapsedMs = elapsedMs,
                OutputDirectory = outputDirectory ?? string.Empty,
                Options = optionsDict,
                ExportedCount = summary.Exported,
                SkippedCount = summary.Skipped,
                PartialCount = 0,
                FailedCount = summary.Failed,
                CancelledCount = summary.WasCancelled ? 1 : 0,
                Diagnostics = diagnostics
            };
        }

        public static string FormatBulkExportStatusSummary(BulkExportSummary summary, string? errorReportPath = null)
        {
            var effectiveErrorPath = errorReportPath ?? summary.ErrorReportPath;
            var status = summary.WasCancelled
                ? $"Export cancelled after {summary.Exported} assets."
                : summary.Exported == 0
                    ? "Nothing exported."
                    : $"Finished exporting {summary.Exported} assets.";
            if (summary.Skipped > 0) status += $" {summary.Skipped} skipped (already exported or unsupported).";
            if (summary.Failed > 0) status += $" {summary.Failed} failed.";
            if (!string.IsNullOrWhiteSpace(effectiveErrorPath)) status += $" Error report: {ExtractFileNameCrossPlatform(effectiveErrorPath)}.";
            return status;
        }

        public static string FormatSplitObjectsStatusSummary(
            int exported,
            int failed,
            string? errorReportPath = null,
            bool wasCancelled = false)
        {
            var status = wasCancelled
                ? $"Export cancelled after {exported} objects."
                : exported == 0
                    ? "Nothing exported."
                    : $"Finished exporting {exported} objects.";
            if (failed > 0) status += $" {failed} failed.";
            if (!string.IsNullOrWhiteSpace(errorReportPath)) status += $" Error report: {ExtractFileNameCrossPlatform(errorReportPath)}.";
            return status;
        }

        private static string ExtractFileNameCrossPlatform(string path)
        {
            var span = path.AsSpan().Trim().TrimEnd("/\\");
            if (span.IsEmpty)
            {
                return string.Empty;
            }

            var sepIndex = span.LastIndexOfAny('/', '\\');
            return sepIndex >= 0 ? span[(sepIndex + 1)..].ToString() : span.ToString();
        }

        public static int WriteArenaAssetsXml(
            AssetIndexArena arena,
            IReadOnlyList<int> arenaIndices,
            string filename,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(arena);
            ArgumentNullException.ThrowIfNull(arenaIndices);

            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                Indent = true,
                CloseOutput = true
            };

            var writtenCount = 0;
            var arenaCount = arena.Count;
            try
            {
                using (var output = new FileStream(filename, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                using (var writer = XmlWriter.Create(output, settings))
                {
                    writer.WriteStartDocument();
                    writer.WriteStartElement("Assets");
                    writer.WriteAttributeString("filename", filename);
                    writer.WriteAttributeString("createdAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    for (var i = 0; i < arenaIndices.Count; i++)
                    {
                        if ((i & 0x3FF) == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        var idx = arenaIndices[i];
                        if ((uint)idx >= (uint)arenaCount)
                        {
                            continue;
                        }

                        var name = arena.GetName(idx);
                        var container = arena.GetContainer(idx);
                        var type = arena.GetType(idx);
                        var pathId = arena.GetPathId(idx);
                        var byteSize = arena.GetByteSize(idx);
                        var sourceFile = arena.GetSourceFile(idx);
                        var sourcePath = !string.IsNullOrWhiteSpace(sourceFile?.originalPath)
                            ? sourceFile.originalPath
                            : !string.IsNullOrWhiteSpace(sourceFile?.fullName)
                                ? sourceFile.fullName
                                : arena.GetOriginalPath(idx);
                        var displayType = AssetListQuery.GetCachedDisplayType(type, AssetItem.ContainsFbxSegment(container));

                        writer.WriteStartElement("Asset");
                        writer.WriteElementString("Name", name ?? string.Empty);
                        writer.WriteElementString("Container", container ?? string.Empty);
                        writer.WriteStartElement("Type");
                        writer.WriteAttributeString("id", ((int)type).ToString(CultureInfo.InvariantCulture));
                        writer.WriteString(displayType ?? string.Empty);
                        writer.WriteEndElement();
                        writer.WriteElementString("PathID", pathId.ToString(CultureInfo.InvariantCulture));
                        writer.WriteElementString("Source", sourcePath ?? string.Empty);
                        writer.WriteElementString("Size", byteSize.ToString(CultureInfo.InvariantCulture));
                        writer.WriteEndElement();
                        writtenCount++;
                    }
                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                    writer.Flush();
                }
            }
            catch
            {
                TryDeletePartialExport(filename);
                throw;
            }

            return writtenCount;
        }

        public static int WriteAssetsXml(
            IReadOnlyList<AssetItem> toExport,
            string filename,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(toExport);

            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                Indent = true,
                CloseOutput = true
            };

            var writtenCount = 0;
            try
            {
                using (var output = new FileStream(filename, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                using (var writer = XmlWriter.Create(output, settings))
                {
                    writer.WriteStartDocument();
                    writer.WriteStartElement("Assets");
                    writer.WriteAttributeString("filename", filename);
                    writer.WriteAttributeString("createdAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    for (var i = 0; i < toExport.Count; i++)
                    {
                        if ((i & 0x3FF) == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        var asset = toExport[i];
                        writer.WriteStartElement("Asset");
                        writer.WriteElementString("Name", asset.Name ?? string.Empty);
                        writer.WriteElementString("Container", asset.Container ?? string.Empty);
                        writer.WriteStartElement("Type");
                        writer.WriteAttributeString("id", ((int)asset.Type).ToString(CultureInfo.InvariantCulture));
                        writer.WriteString(asset.DisplayType ?? string.Empty);
                        writer.WriteEndElement();
                        writer.WriteElementString("PathID", asset.PathID.ToString(CultureInfo.InvariantCulture));
                        writer.WriteElementString("Source", GetAssetSourcePath(asset));
                        writer.WriteElementString("Size", asset.FullSize.ToString(CultureInfo.InvariantCulture));
                        writer.WriteEndElement();
                        writtenCount++;
                    }
                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                    writer.Flush();
                }
            }
            catch
            {
                TryDeletePartialExport(filename);
                throw;
            }

            return writtenCount;
        }

        private static bool IsPhysicalFilePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)
                || path.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                || !Path.IsPathRooted(path))
            {
                return false;
            }

            if (!path.Contains('!'))
            {
                return true;
            }

            try
            {
                return File.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        private static int ClassifyGroupDecodeGate(IEnumerable<AssetItem> group, ExportOptionsState exportOptions)
        {
            var result = 0;
            foreach (var item in group)
            {
                var type = item.Type;
                if (type is ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar)
                {
                    return 1;
                }

                if ((type == ClassIDType.AudioClip && exportOptions.ConvertAudio)
                    || (type is ClassIDType.Texture2D or ClassIDType.Sprite or ClassIDType.Texture2DArray or ClassIDType.Cubemap && exportOptions.ConvertTexture))
                {
                    result = 2;
                }
            }

            return result;
        }

        public BulkExportSummary ExportAssetsBatch(
            IReadOnlyList<AssetItem> toExport,
            ExportMode mode,
            string savePath,
            AssetBatchExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(toExport);
            options ??= new AssetBatchExportOptions();
            Directory.CreateDirectory(savePath);

            int total = toExport.Count;
            if (total == 0)
            {
                return new BulkExportSummary(0, 0, 0, 0, Array.Empty<string>(), WasCancelled: false, ErrorReportPath: null);
            }

            int exported = 0;
            int skipped = 0;
            int failed = 0;
            int completed = 0;
            bool wasCancelled = false;
            var exportErrors = new ConcurrentQueue<string>();

            var currentExportPath = Path.Combine(savePath, "export-current.txt");
            var progressTracker = new ExportProgressTracker(
                currentExportPath,
                total,
                options.UiProgressCallback,
                options.CurrentExportWriteIntervalMs,
                options.UiProgressIntervalMs);

            using var conversionContext = new ExportConversionContext(options, savePath, cancellationToken);

            List<LazyExportSourceBatch> batches;
            HashSet<string>? initiallyLoadedFileNames = null;
            if (options.IsLazyLoading)
            {
                initiallyLoadedFileNames = options.SnapshotInitiallyLoadedFileNames?.Invoke();
                var resolver = options.LazySourceKeyResolver ?? GetAssetSourcePath;
                IReadOnlyList<AssetItem> orderedLazyItems = mode == ExportMode.Convert
                    ? toExport
                        .OrderBy(resolver, StringComparer.Ordinal)
                        .ThenBy(static item => item.Handle?.ByteStart ?? 0L)
                        .ToArray()
                    : AdaptivePipelineConcurrency.OrderBySourceLocality(
                        toExport,
                        static item => item.Handle?.SourceFile ?? item.SourceFile,
                        static item => item.Handle?.ByteStart ?? 0L)
                        .Select(static entry => entry.Item)
                        .ToArray();
                batches = BuildLazyExportBatches(
                    orderedLazyItems,
                    resolver,
                    options.MaxSourceFilesPerBatch,
                    options.MaxAssetBytesPerBatch);
            }
            else
            {
                batches = new List<LazyExportSourceBatch>(1)
                {
                    new LazyExportSourceBatch(Array.Empty<string>(), toExport, 0L)
                };
            }

            int workerCount = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.Background,
                WorkloadPriority.Background,
                GetExportThreadCount(options.MaxDegreeOfParallelism));
            string? inputAnchor = toExport.Select(GetAssetSourcePath).FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));
            PipelineStageConcurrency baseStagePlan = options.StageConcurrency ?? AdaptivePipelineConcurrency.Calculate(
                inputAnchor,
                savePath,
                estimatedBytesPerItem: 4L * 1024 * 1024,
                maxDegreeOfParallelism: workerCount,
                memoryBudget: options.AssetsManager?.MemoryBudget);

            try
            {
                for (int batchIndex = 0; batchIndex < batches.Count; batchIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var batch = batches[batchIndex];
                    if (batch.Items.Count == 0)
                    {
                        continue;
                    }

                    if (options.IsLazyLoading)
                    {
                        options.EnsureLazyBatchLoaded?.Invoke(batch, cancellationToken);
                        conversionContext.InvalidateDynamicCaches();
                    }

                    if (mode == ExportMode.Convert && options.PrepareExportBatch != null)
                    {
                        var batchMaterials = batch.Items
                            .Where(static item => item.Type == ClassIDType.Material)
                            .Select(static item => item.Asset)
                            .OfType<Material>()
                            .Distinct()
                            .ToArray();
                        if (batchMaterials.Length > 0)
                        {
                            options.PrepareExportBatch(batchMaterials);
                        }
                    }

                    options.OnBatchLoaded?.Invoke(batch, batchIndex);

                    using var lruSuspension = options.IsLazyLoading
                        ? options.SuspendLruEviction?.Invoke()
                        : null;

                    var phases = BuildBatchExecutionPhases(batch.Items, mode);
                    for (int phaseIndex = 0; phaseIndex < phases.Count; phaseIndex++)
                    {
                        var phaseItems = phases[phaseIndex];
                        if (phaseItems.Count == 0)
                        {
                            continue;
                        }

                        void ExportItem(AssetItem asset)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            bool forceFlushCurrent = false;
                            bool wasAlreadyMaterialized = options.IsLazyLoading && asset.Handle?.RealObject != null;
                            try
                            {
                                var exportSourcePath = GetAssetSourcePath(asset);
                                using var sourceReadLease = !options.SourceFilesLocked && IsPhysicalFilePath(exportSourcePath)
                                    ? ResourceAccessCoordinator.Shared.AcquireReadIfNotOwnedInFlow(ResourceAccessCoordinator.FileKey(exportSourcePath), cancellationToken)
                                    : null;
                                using var decodeGate = conversionContext.AcquireDecodeGate(asset.Type, mode, options.ExportOptions);
                                var exportPath = GetExportDirectory(savePath, asset, options.ExportOptions.AssetGrouping);
                                if (options.CustomItemExporter != null || options.ConvertAssetExporter != null || mode != ExportMode.Convert)
                                {
                                    conversionContext.EnsureExportDirectory(exportPath);
                                }
                                var fileName = FixFileName(asset.Name);
                                bool itemExported = false;

                                if (options.CustomItemExporter != null)
                                {
                                    itemExported = options.CustomItemExporter(asset, exportPath, conversionContext);
                                }
                                else
                                {
                                    switch (mode)
                                    {
                                        case ExportMode.Raw:
                                            if (conversionContext.TryGetAssetFilePath(exportPath, fileName, GetRawExtension(asset, options.ExportOptions), asset, out var rawFilePath))
                                            {
                                                var assetObj = asset.Asset;
                                                if (assetObj != null)
                                                {
                                                    WriteRawAssetData(assetObj, rawFilePath);
                                                    itemExported = true;
                                                }
                                            }
                                            break;
                                        case ExportMode.Dump:
                                            if (conversionContext.TryGetAssetFilePath(exportPath, fileName, ".txt", asset, out var dumpFilePath))
                                            {
                                                var assetObj = asset.Asset ?? throw new InvalidDataException($"Missing asset {asset.Name}.");
                                                WriteTextExport(dumpFilePath, AssetExportHelper.DumpAsset(assetObj, options.AssemblyLoader));
                                                itemExported = true;
                                            }
                                            break;
                                        case ExportMode.Convert:
                                            itemExported = options.ConvertAssetExporter != null
                                                ? options.ConvertAssetExporter(asset, exportPath, conversionContext)
                                                : ExportStandardConvertedAsset(
                                                    asset,
                                                    exportPath,
                                                    conversionContext,
                                                    options.ExportOptions,
                                                    options.AssemblyLoader,
                                                    options.FormatPrefab);
                                            break;
                                    }
                                }

                                if (itemExported)
                                {
                                    Interlocked.Increment(ref exported);
                                }
                                else
                                {
                                    Interlocked.Increment(ref skipped);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                forceFlushCurrent = true;
                                Interlocked.Increment(ref failed);
                                var error = $"Failed to export {asset.TypeString}: {asset.Name} (PathID: {asset.PathID})";
                                exportErrors.Enqueue($"{error}{Environment.NewLine}{ex}");
                                options.StatusUpdate?.Invoke($"Error exporting {asset.Name}: {ex.Message}");
                            }
                            finally
                            {
                                ReleaseTransientExportItemBuffers(asset, mode, options.IsLazyLoading, wasAlreadyMaterialized, conversionContext);
                            }

                            var currentCompleted = Interlocked.Increment(ref completed);
                            var currentExported = Volatile.Read(ref exported);
                            var currentSkipped = Volatile.Read(ref skipped);
                            var currentFailed = Volatile.Read(ref failed);
                            var forceFlush = forceFlushCurrent || currentCompleted == 1 || currentCompleted == total;

                            progressTracker.ReportAssetProgress(
                                asset,
                                currentCompleted,
                                forceFlush: forceFlush);

                            options.ProgressReporter?.ReportProgress(
                                currentCompleted,
                                total,
                                asset.Name,
                                currentExported,
                                currentSkipped,
                                currentFailed,
                                force: forceFlushCurrent || currentCompleted == total);

                            if (options.Progress != null)
                            {
                                var percent = Math.Clamp((int)((double)currentCompleted / total * 100.0), 0, 100);
                                options.Progress.Report(new AssetExportProgressReport(
                                    Completed: currentCompleted,
                                    Total: total,
                                    Percent: percent,
                                    Succeeded: currentExported,
                                    Skipped: currentSkipped,
                                    Failed: currentFailed,
                                    CurrentItemName: asset.Name ?? string.Empty,
                                    CurrentItemType: asset.TypeString,
                                    PathId: asset.PathID,
                                    SourcePath: GetAssetSourcePath(asset)));
                            }
                        }

                        if (mode == ExportMode.Convert && options.CustomItemExporter == null)
                        {
                            var ordered = OrderConvertedAssetsForExport(phaseItems);
                            var groups = GroupConvertedAssetsForParallelExport(
                                ordered, savePath, options.ExportOptions.AssetGrouping, conversionContext, useEagerModelGroups: !options.IsLazyLoading);

                            var heavyGroups = new List<AssetItem[]>();
                            var imageGroups = new List<AssetItem[]>();
                            var lightGroups = new List<AssetItem[]>();
                            foreach (var group in groups)
                            {
                                var groupArray = group as AssetItem[] ?? group.ToArray();
                                if (groupArray.Length == 0)
                                {
                                    continue;
                                }

                                var gateKind = ClassifyGroupDecodeGate(groupArray, options.ExportOptions);
                                if (gateKind == 1)
                                {
                                    heavyGroups.Add(groupArray);
                                }
                                else if (gateKind == 2)
                                {
                                    imageGroups.Add(groupArray);
                                }
                                else
                                {
                                    lightGroups.Add(groupArray);
                                }
                            }

                            void RunBucket(List<AssetItem[]> bucket, int maxGateConcurrency)
                            {
                                if (bucket.Count == 0)
                                {
                                    return;
                                }

                                var localityOrdered = AdaptivePipelineConcurrency.OrderBySourceLocality(
                                    bucket,
                                    static g => g[0].Handle?.SourceFile ?? g[0].SourceFile,
                                    static g => g[0].Handle?.ByteStart ?? 0L);

                                int maxDecode = Math.Max(1, Math.Min(Math.Min(baseStagePlan.DecodeAndConvert, maxGateConcurrency), localityOrdered.Count));
                                int maxWrite = Math.Max(1, Math.Min(baseStagePlan.Write, maxDecode));
                                var bucketPlan = baseStagePlan with
                                {
                                    DecodeAndConvert = maxDecode,
                                    Write = maxWrite,
                                    BoundedQueueCapacity = Math.Max(2, maxWrite * 2)
                                };

                                BoundedStagedPipeline.RunAsync<LocalityOrderedItem<AssetItem[]>, AssetItem[], bool>(
                                    localityOrdered,
                                    bucketPlan,
                                    prepareStage: static (entry, _, ct) =>
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        return ValueTask.FromResult(entry.Item);
                                    },
                                    estimatePendingBytes: static g =>
                                    {
                                        long bytes = 0;
                                        for (int i = 0; i < g.Length; i++)
                                        {
                                            bytes += Math.Max(1024L, g[i].FullSize > 0 ? g[i].FullSize : g[i].Size);
                                        }
                                        return bytes;
                                    },
                                    writeStage: (group, ct) =>
                                    {
                                        for (int i = 0; i < group.Length; i++)
                                        {
                                            ct.ThrowIfCancellationRequested();
                                            ExportItem(group[i]);
                                        }
                                        return ValueTask.FromResult(true);
                                    },
                                    onError: (_, _, ex) =>
                                    {
                                        if (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                                        {
                                            ExceptionDispatchInfo.Capture(ex).Throw();
                                        }
                                    },
                                    cancellationToken: cancellationToken,
                                    preserveFinalizationOrder: false).GetAwaiter().GetResult();
                            }

                            RunBucket(lightGroups, workerCount);
                            RunBucket(imageGroups, ExportConversionContext.ImageDecodeConcurrency);
                            RunBucket(heavyGroups, ExportConversionContext.HeavyDecodeConcurrency);
                        }
                        else
                        {
                            var localityOrdered = AdaptivePipelineConcurrency.OrderBySourceLocality(
                                phaseItems,
                                static item => item.Handle?.SourceFile ?? item.SourceFile,
                                static item => item.Handle?.ByteStart ?? 0L);

                            int maxDecode = Math.Max(1, Math.Min(baseStagePlan.DecodeAndConvert, localityOrdered.Count));
                            int maxWrite = Math.Max(1, Math.Min(baseStagePlan.Write, maxDecode));
                            var phasePlan = baseStagePlan with
                            {
                                DecodeAndConvert = maxDecode,
                                Write = maxWrite,
                                BoundedQueueCapacity = Math.Max(2, maxWrite * 2)
                            };

                            BoundedStagedPipeline.RunAsync<LocalityOrderedItem<AssetItem>, AssetItem, bool>(
                                localityOrdered,
                                phasePlan,
                                prepareStage: static (entry, _, ct) =>
                                {
                                    ct.ThrowIfCancellationRequested();
                                    return ValueTask.FromResult(entry.Item);
                                },
                                estimatePendingBytes: static item => Math.Max(1024L, item.FullSize > 0 ? item.FullSize : item.Size),
                                writeStage: (asset, ct) =>
                                {
                                    ct.ThrowIfCancellationRequested();
                                    ExportItem(asset);
                                    return ValueTask.FromResult(true);
                                },
                                onError: (_, _, ex) =>
                                {
                                    if (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                                    {
                                        ExceptionDispatchInfo.Capture(ex).Throw();
                                    }
                                },
                                cancellationToken: cancellationToken,
                                preserveFinalizationOrder: false).GetAwaiter().GetResult();
                        }
                    }

                    if (options.IsLazyLoading)
                    {
                        if (options.ReleaseLazyBatch != null)
                        {
                            options.ReleaseLazyBatch(batch, initiallyLoadedFileNames);
                        }
                        else
                        {
                            for (int i = 0; i < batch.Items.Count; i++)
                            {
                                var item = batch.Items[i];
                                LazyAssetResolutionService.UnloadAsset(item.Handle);
                                item.ClearAsset();
                            }
                        }
                    }

                    SkiaSharp.SKGraphics.PurgeAllCaches();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                if (options.ThrowOnCancellation)
                {
                    throw;
                }
            }
            finally
            {
                SkiaSharp.SKGraphics.PurgeAllCaches();
                ClearCurrentExport(savePath);
            }

            var errorsArray = exportErrors.ToArray();
            string? errorReportPath = null;
            if (options.WriteErrorReportOnCompletion)
            {
                errorReportPath = WriteErrorReport(savePath, errorsArray, options.LoggedErrors);
            }

            return new BulkExportSummary(
                exported,
                skipped,
                failed,
                batches.Count,
                errorsArray,
                wasCancelled,
                errorReportPath);
        }

        private static void ReleaseTransientExportItemBuffers(
            AssetItem asset,
            ExportMode mode,
            bool isLazyLoading,
            bool wasAlreadyMaterialized,
            ExportConversionContext conversionContext)
        {
            if (asset == null)
            {
                return;
            }

            if (asset.Handle?.RealObject is Mesh lazyMesh)
            {
                lazyMesh.ReleaseProcessedData();
            }
            else if (!isLazyLoading && asset.Type == ClassIDType.Mesh && asset.Asset is Mesh eagerMesh)
            {
                eagerMesh.ReleaseProcessedData();
            }

            if (mode == ExportMode.Convert
                && asset.Type is ClassIDType.Texture2D or ClassIDType.Sprite or ClassIDType.Texture2DArray
                    or ClassIDType.Cubemap or ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar)
            {
                conversionContext.NotifyHeavyAssetExported();
            }

            if (isLazyLoading && !wasAlreadyMaterialized && CanUnloadLazyItemImmediately(asset.Type, mode))
            {
                LazyAssetResolutionService.UnloadAsset(asset.Handle);
                asset.ClearAsset();
            }
        }

        internal static bool CanUnloadLazyItemImmediately(ClassIDType type, ExportMode mode)
        {
            if (mode is ExportMode.Raw or ExportMode.Dump)
            {
                return true;
            }

            return type is ClassIDType.Texture2D
                or ClassIDType.Texture2DArray
                or ClassIDType.Cubemap
                or ClassIDType.Sprite
                or ClassIDType.AudioClip
                or ClassIDType.VideoClip
                or ClassIDType.VideoPlayer
                or ClassIDType.MovieTexture
                or ClassIDType.AnimationClip
                or ClassIDType.TextAsset
                or ClassIDType.Shader
                or ClassIDType.ComputeShader
                or ClassIDType.Font
                or ClassIDType.MonoScript
                or ClassIDType.MonoBehaviour
                or ClassIDType.AnimatorController
                or ClassIDType.AnimatorOverrideController;
        }

        public static bool ExportStandardConvertedAsset(
            AssetItem item,
            string exportPath,
            ExportConversionContext conversionContext,
            ExportOptionsState exportOptions,
            AssemblyLoader? assemblyLoader = null,
            Func<AssetStudio.Object, string>? formatPrefab = null)
        {
            if (ShouldSkipConvertedAsset(item))
            {
                return false;
            }

            var assetObj = item.Asset;
            if (assetObj == null)
            {
                return false;
            }

            var cancellationToken = conversionContext.CancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            var fileName = FixFileName(GetExportFileName(item));

            bool ExportFile(string name, string extension, Func<string, bool> write, Action<string>? writeMetadata = null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!conversionContext.TryGetAssetFilePath(exportPath, name, extension, item, out var path))
                {
                    return false;
                }

                if (!conversionContext.DryRun)
                {
                    conversionContext.EnsureExportDirectory(exportPath);
                    if (!write(path))
                    {
                        return false;
                    }
                }

                conversionContext.FileExported?.Invoke(item, path);
                if (!conversionContext.DryRun)
                {
                    writeMetadata?.Invoke(path);
                }
                return true;
            }

            bool ExportBytes(string name, string extension, byte[] bytes) => ExportFile(name, extension, path =>
            {
                WriteBytesExport(path, bytes);
                return true;
            });

            bool ExportText(string name, string extension, Func<string> getText) => ExportFile(name, extension, path =>
            {
                WriteTextExport(path, getText());
                return true;
            });

            bool ExportVideo(VideoClip clip)
            {
                if (clip.m_ExternalResources.m_Size <= 0)
                {
                    return false;
                }

                var extension = SanitizeExtension(Path.GetExtension(clip.m_OriginalPath), ".mp4");
                return ExportFile(fileName, extension, path =>
                {
                    var budget = clip.assetsFile?.assetsManager?.MemoryBudget;
                    AssetExportHelper.WriteResourceExport(path, clip.m_VideoData, budget, WorkPriority.Batch, cancellationToken);
                    return true;
                });
            }

            switch (assetObj)
            {
                case AnimatorController m_AnimatorController:
                    return ExportFile(fileName, ".controller", path => AssetExportHelper.ExportAnimatorController(m_AnimatorController, path));

                case AnimatorOverrideController m_AnimatorOverrideController:
                    return ExportFile(fileName, ".overrideController", path => AssetExportHelper.ExportAnimatorOverrideController(m_AnimatorOverrideController, path));

                case AnimationClip m_AnimationClip:
                {
                    var clipExportName = string.IsNullOrEmpty(m_AnimationClip.m_Name) ? fileName : m_AnimationClip.m_Name;
                    return ExportFile(clipExportName, ".anim", path => AssetExportHelper.ExportAnimationClipToFile(
                        m_AnimationClip, path, conversionContext.BonePathHash, conversionContext.MorphChannelNames));
                }

                case Mesh:
                case Animator:
                case Avatar:
                    return ContextualModelExport.Export(
                        item, exportPath, conversionContext, exportOptions, findIndexedGroup: conversionContext.GetIndexedModelGroup);

                case Texture2D m_Texture2D:
                {
                    bool isKnownNormalMap = !conversionContext.DryRun && conversionContext.IsKnownNormalMap(m_Texture2D);
                    var extension = exportOptions.ConvertTexture ? exportOptions.ConvertTextureFormat.GetFileExtension() : ".tex";
                    if (!exportOptions.ConvertTexture)
                    {
                        return ExportFile(fileName, extension, path =>
                        {
                            var budget = m_Texture2D.assetsFile?.assetsManager?.MemoryBudget;
                            AssetExportHelper.WriteResourceExport(path, m_Texture2D.image_data, budget, WorkPriority.Batch, cancellationToken);
                            return true;
                        }, path => AssetExportHelper.WriteTextureMetaIfMissing(path, m_Texture2D, isKnownNormalMap));
                    }

                    using var image = conversionContext.DryRun
                        ? null
                        : m_Texture2D.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: isKnownNormalMap);
                    if (!conversionContext.DryRun && image == null)
                    {
                        return false;
                    }

                    return ExportFile(fileName, extension, path =>
                    {
                        SafePathValidator.ValidateWritableOutputFilePath(path);
                        try
                        {
                            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                            image!.WriteToStream(file, exportOptions.ConvertTextureFormat, exportOptions.WebpQuality, exportOptions.WebpLossless);
                            return true;
                        }
                        catch
                        {
                            TryDeletePartialExport(path);
                            throw;
                        }
                    }, path => AssetExportHelper.WriteTextureMetaIfMissing(path, m_Texture2D, isKnownNormalMap));
                }

                case Cubemap:
                case Texture2DArray:
                {
                    var array = assetObj as Texture2DArray;
                    if (!exportOptions.ConvertTexture)
                    {
                        return ExportFile(fileName, ".tex", path =>
                        {
                            var resource = array != null ? array.image_data : ((Cubemap)assetObj).Image.image_data;
                            var budget = assetObj.assetsFile?.assetsManager?.MemoryBudget;
                            AssetExportHelper.WriteResourceExport(path, resource, budget, WorkPriority.Batch, cancellationToken);
                            return true;
                        });
                    }
                    var converter = array != null ? new Texture2DArrayConverter(array) : Texture2DArrayConverter.FromCubemap((Cubemap)assetObj);
                    if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
                    {
                        return false;
                    }

                    var format = exportOptions.ConvertTextureFormat;
                    var fileExported = conversionContext.FileExported;
                    return AssetExportHelper.ExportTextureSlices(converter, fileName, format,
                        name =>
                        {
                            if (!conversionContext.TryGetAssetFilePath(exportPath, name, format.GetFileExtension(), item, out var path))
                            {
                                return null;
                            }

                            conversionContext.EnsureExportDirectory(exportPath);
                            return path;
                        },
                        exportOptions.WebpQuality, exportOptions.WebpLossless, conversionContext.DryRun,
                        fileExported != null ? path => fileExported(item, path) : null, cancellationToken) > 0;
                }

                case AudioClip m_AudioClip:
                {
                    var mode = exportOptions.ConvertAudio ? Fsb5ExportMode.Wav : Fsb5ExportMode.PreserveEncoding;
                    var fileExported = conversionContext.FileExported;
                    return AssetExportHelper.ExportAudioClipToFile(
                        m_AudioClip,
                        extension =>
                        {
                            if (!conversionContext.TryGetAssetFilePath(exportPath, fileName, extension, item, out var path))
                            {
                                return null;
                            }

                            if (!conversionContext.DryRun)
                            {
                                conversionContext.EnsureExportDirectory(exportPath);
                            }
                            return path;
                        },
                        mode,
                        dryRun: conversionContext.DryRun,
                        fileExported: fileExported != null ? path => fileExported(item, path) : null,
                        cancellationToken: cancellationToken);
                }

                case Material m_Material:
                {
                    var matExportName = string.IsNullOrEmpty(m_Material.m_Name) ? item.Name : m_Material.m_Name;
                    return ExportFile(matExportName, ".mat", path =>
                        AssetExportHelper.ExportMaterialToFile(m_Material, item.Name, exportPath, path, exportOptions.ConvertTextureFormat));
                }

                case TextAsset m_TextAsset:
                {
                    var extension = GetTextAssetExtension(item, exportOptions);
                    var exportBaseName = AssetExportHelper.GetTextAssetBaseName(fileName, extension);
                    return ExportBytes(exportBaseName, extension, m_TextAsset.m_Script);
                }

                case MonoScript m_MonoScript:
                    return ExportText(fileName, ".txt", () =>
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine($"Assembly: {m_MonoScript.m_AssemblyName}");
                        sb.AppendLine($"Namespace: {m_MonoScript.m_Namespace}");
                        sb.AppendLine($"Class: {m_MonoScript.m_ClassName}");
                        return sb.ToString();
                    });

                case Shader m_Shader:
                    return ExportFile(fileName, ".shader", path =>
                    {
                        AssetExportHelper.ExportShaderToFile(m_Shader, path);
                        return true;
                    });

                case ComputeShader m_ComputeShader:
                    return ExportFile(fileName, ".compute", path =>
                        ExportComputeShaderToFile(m_ComputeShader, path, cancellationToken: cancellationToken));

                case Font m_Font:
                {
                    if (m_Font.m_FontData == null || m_Font.m_FontData.Length == 0) return false;
                    var ext = AssetExportHelper.GetFontExtension(m_Font);
                    return ExportBytes(fileName, ext, m_Font.m_FontData);
                }

                case Sprite m_Sprite:
                {
                    using var image = conversionContext.DryRun ? null : m_Sprite.GetImage();
                    if (!conversionContext.DryRun && image == null) return false;
                    var format = exportOptions.ConvertTextureFormat;
                    var extension = "." + format.ToString().ToLowerInvariant();
                    return ExportFile(fileName, extension, path =>
                    {
                        try
                        {
                            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                            image!.WriteToStream(file, format, exportOptions.WebpQuality, exportOptions.WebpLossless);
                        }
                        catch
                        {
                            TryDeletePartialExport(path);
                            throw;
                        }
                        return true;
                    }, path => WriteSpriteMetaIfMissing(path, m_Sprite));
                }

                case VideoClip m_VideoClip:
                    return ExportVideo(m_VideoClip);

                case VideoPlayer m_VideoPlayer:
                {
                    if (m_VideoPlayer.m_VideoClip.TryGet(out var resolvedClip) && resolvedClip != null)
                    {
                        return ExportVideo(resolvedClip);
                    }
                    if (m_VideoPlayer.m_Source == 1 && !string.IsNullOrEmpty(m_VideoPlayer.m_Url))
                    {
                        return ExportText(fileName + "_url", ".txt", () => m_VideoPlayer.m_Url);
                    }
                    return false;
                }

                case MovieTexture m_MovieTexture:
                    return ExportBytes(fileName, ".ogv", m_MovieTexture.m_MovieData);

                case MonoBehaviour m_MonoBehaviour:
                {
                    if (conversionContext.DryRun)
                    {
                        return ExportFile(fileName, ".json", static _ => true);
                    }

                    var tree = m_MonoBehaviour.serializedType?.m_Type;
                    if (tree == null && assemblyLoader is { Loaded: true })
                    {
                        lock (assemblyLoader)
                        {
                            tree = m_MonoBehaviour.ConvertToTypeTree(assemblyLoader);
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    var fields = m_MonoBehaviour.ToType(tree);
                    return fields != null && ExportFile(fileName, ".json", path =>
                    {
                        var policy = m_MonoBehaviour.assetsFile.assetsManager?.MemoryBudget?.Policy ?? MemoryBudgetPolicy.Default;
                        TypeTreeJsonWriter.WriteFile(path, fields, cancellationToken, policy.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export));
                        return true;
                    });
                }

                case AssetStudio.Object obj when obj.type == ClassIDType.PrefabInstance:
                    return ExportText(fileName + "_prefab_report", ".txt", () => formatPrefab != null ? formatPrefab(obj) : (obj.Dump() ?? string.Empty));

                default:
                    return ExportFile(fileName, ".dat", path =>
                    {
                        WriteRawAssetData(assetObj, path);
                        return true;
                    });
            }
        }

        public static bool ExportMeshToObj(Mesh mesh, string objPath) => AssetExportHelper.ExportMeshToObj(mesh, objPath);

        public static bool ExportComputeShaderToFile(
            AssetStudio.Object computeShader,
            string path,
            ComputeShaderExportOptions? exportOptions = null,
            bool writeDisassemblyCompanion = false,
            ComputeShaderRenderer? filterRenderer = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(computeShader);
            cancellationToken.ThrowIfCancellationRequested();
            SafePathValidator.ValidateWritableOutputFilePath(path);

            var parentDir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var report = ComputeShaderInspector.TryInspect(computeShader);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var effectiveOptions = exportOptions ?? (filterRenderer.HasValue
                ? ComputeShaderExportOptions.Default with { PreferredRenderer = filterRenderer }
                : ComputeShaderExportOptions.Default);

            try
            {
                using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var writer = new StreamWriter(file, utf8NoBom, 64 * 1024) { NewLine = "\n" })
                {
                    ComputeShaderExporter.WriteReconstructedComputeShader(writer, report, effectiveOptions, cancellationToken);
                }

                if (writeDisassemblyCompanion)
                {
                    string disasmPath = Path.ChangeExtension(path, ".disasm.txt");
                    SafePathValidator.ValidateWritableOutputFilePath(disasmPath);
                    try
                    {
                        using var disasmFile = new FileStream(disasmPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                        using var disasmWriter = new StreamWriter(disasmFile, utf8NoBom, 64 * 1024) { NewLine = "\n" };
                        ComputeShaderExporter.WriteDisassembly(disasmWriter, report, filterRenderer, cancellationToken);
                    }
                    catch
                    {
                        TryDeletePartialExport(disasmPath);
                        throw;
                    }
                }

                return true;
            }
            catch
            {
                TryDeletePartialExport(path);
                throw;
            }
        }

        public static string GetModelFileExtension(ExportOptionsState? exportOptions)
            => ModelExporter.GetModelFileExtension(exportOptions?.ModelFormat ?? ModelExportFormat.Glb);

        private static ModelExportFormat ResolveModelExportFormat(string exportFile, ExportOptionsState exportOptions)
        {
            var ext = Path.GetExtension(exportFile);
            if (string.Equals(ext, ".glb", StringComparison.OrdinalIgnoreCase))
            {
                return ModelExportFormat.Glb;
            }
            if (string.Equals(ext, ".gltf", StringComparison.OrdinalIgnoreCase))
            {
                return ModelExportFormat.Gltf;
            }
            if (string.Equals(ext, ".fbx", StringComparison.OrdinalIgnoreCase))
            {
                return ModelExportFormat.Fbx;
            }
            return exportOptions.ModelFormat;
        }

        public static void ExportModel(
            IImported convert,
            string exportFile,
            ExportOptionsState exportOptions,
            ConcurrentDictionary<string, byte>? reservedPaths = null,
            List<string>? exportedFilePaths = null,
            Action<GltfExportStatistics>? gltfStats = null,
            bool dryRun = false,
            Func<ModelExportFormat, string?, string>? modelGuid = null,
            Func<string, string>? stageOutputPath = null)
        {
            var format = ResolveModelExportFormat(exportFile, exportOptions);
            var ext = ModelExporter.GetModelFileExtension(format);
            var sourceAvatar = (convert as ModelConverter)?.SourceAvatar;

            if (exportOptions.ExportAnimations && exportOptions.ExportAnimationsSplit && convert.AnimationList?.Count > 0)
            {
                var effectiveConvert = exportOptions.CombineMeshes && convert.MeshList?.Count > 1
                    ? ModelConverter.CreateCombinedView(convert) ?? convert
                    : convert;

                var mainConvert = new ImportedWrapper(effectiveConvert)
                {
                    AnimationList = new List<ImportedKeyframedAnimation>()
                };
                WriteModel(exportFile, mainConvert, animations: false);
                if (!dryRun && exportOptions.ExportUnityMeta)
                {
                    AssetExportHelper.WriteModelMetaIfMissing(exportFile, obj: null, imported: mainConvert,
                        avatar: sourceAvatar, guid: modelGuid?.Invoke(format, null), stageOutputPath: stageOutputPath);
                }

                if (dryRun || stageOutputPath != null)
                {
                    reservedPaths ??= new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
                }

                string exportDir = Path.GetDirectoryName(exportFile)!;
                foreach (var anim in effectiveConvert.AnimationList)
                {
                    var candidateAnimFile = SafePathGuard.ResolveSafePath(
                        exportDir,
                        $"{Path.GetFileNameWithoutExtension(exportFile)}_{FixFileName(anim.Name)}{ext}");
                    var animFile = reservedPaths != null
                        ? ReserveUniqueFilePath(candidateAnimFile, reservedPaths)
                        : GetUniqueFilePath(candidateAnimFile);
                    SafePathGuard.ValidateWritableOutputPath(animFile, exportDir);
                    var animConvert = new ImportedWrapper(effectiveConvert)
                    {
                        AnimationList = new List<ImportedKeyframedAnimation> { anim }
                    };
                    WriteModel(animFile, animConvert, animations: true);

                    if (!dryRun && exportOptions.ExportUnityMeta)
                    {
                        AssetExportHelper.WriteAnimationMetaIfMissing(animFile, obj: null, imported: animConvert,
                            avatar: sourceAvatar, guid: modelGuid?.Invoke(format, anim.Name), stageOutputPath: stageOutputPath);
                    }

                    if (!dryRun && exportOptions.ExportUnityAnimClips)
                    {
                        var animClipPath = SafePathGuard.ResolveSafePath(
                            exportDir,
                            $"{Path.GetFileNameWithoutExtension(exportFile)}_{FixFileName(anim.Name)}.anim");
                        SafePathGuard.ValidateWritableOutputPath(animClipPath, exportDir);
                        AssetExportHelper.ExportUnityAnimationClip(anim, stageOutputPath?.Invoke(animClipPath) ?? animClipPath,
                            effectiveConvert.RootFrame?.Name);
                    }
                }
            }
            else
            {
                WriteModel(exportFile, convert, exportOptions.ExportAnimations);
                if (!dryRun && exportOptions.ExportUnityMeta)
                {
                    AssetExportHelper.WriteModelMetaIfMissing(exportFile, obj: null, imported: convert,
                        avatar: sourceAvatar, guid: modelGuid?.Invoke(format, null), stageOutputPath: stageOutputPath);
                }
            }

            void WriteModel(string path, IImported model, bool animations)
            {
                if (dryRun)
                {
                    exportedFilePaths?.Add(path);
                    return;
                }

                try
                {
                    ModelExporter.ExportModel(path, model,
                        format,
                        exportOptions.ExportSkins,
                        animations,
                        exportOptions.ExportBlendShape,
                        exportOptions.CastToBone,
                        (float)exportOptions.BoneSize,
                        (float)exportOptions.ScaleFactor,
                        exportOptions.FbxVersion,
                        exportOptions.FbxFormat == 1,
                        exportOptions.CombineMeshes,
                        gltfStats,
                        stageOutputPath);
                    exportedFilePaths?.Add(path);
                }
                catch
                {
                    if (stageOutputPath == null)
                    {
                        TryDeletePartialExport(path);
                    }
                    throw;
                }
            }
        }

        public static void ExportFbx(
            IImported convert,
            string exportFile,
            ExportOptionsState exportOptions,
            ConcurrentDictionary<string, byte>? reservedPaths = null)
            => ExportModel(convert, exportFile, exportOptions, reservedPaths);

        public SplitObjectsExportSummary ExportSplitObjects(
            string exportRoot,
            IReadOnlyList<GameObjectNode> exportNodes,
            AnimationClip[]? clips,
            bool createObjectFolders,
            ExportOptionsState exportOptions,
            IExportProgressReporter? viewModel = null,
            Action<int>? uiProgressCallback = null,
            Action<string>? statusUpdate = null,
            int maxDegreeOfParallelism = 0,
            CancellationToken cancellationToken = default,
            Func<GameObject, AnimationClip[]?, CancellationToken, IImported>? modelConverterFactory = null)
        {
            ArgumentNullException.ThrowIfNull(exportNodes);
            ArgumentNullException.ThrowIfNull(exportOptions);

            var totalNodes = exportNodes.Count;
            if (totalNodes == 0)
            {
                return new SplitObjectsExportSummary(0, 0, Array.Empty<string>());
            }

            Directory.CreateDirectory(exportRoot);

            int exported = 0;
            int failed = 0;
            int completedNodes = 0;
            bool wasCancelled = false;
            var errorQueue = new ConcurrentQueue<string>();
            var reservedPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var currentExportPath = Path.Combine(exportRoot, "export-current.txt");
            var progressTracker = new ExportProgressTracker(
                currentExportPath,
                totalNodes,
                uiProgressCallback,
                DefaultCurrentExportWriteIntervalMs,
                DefaultExportUiProgressIntervalMs);

            int requestedSplitConcurrency = maxDegreeOfParallelism > 0
                ? Math.Min(GetExportThreadCount(maxDegreeOfParallelism), totalNodes)
                : Math.Min(Math.Min(GetExportThreadCount(0), 4), totalNodes);
            int splitConcurrency = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.MemoryBound,
                WorkloadPriority.Background,
                requestedSplitConcurrency);

            var firstGo = exportNodes[0].GameObject;
            string? inputAnchor = firstGo?.assetsFile?.originalPath ?? firstGo?.assetsFile?.fullName;
            var stagePlan = AdaptivePipelineConcurrency.Calculate(
                inputAnchor,
                exportRoot,
                estimatedBytesPerItem: 16L * 1024 * 1024,
                maxDegreeOfParallelism: Math.Max(1, splitConcurrency),
                memoryBudget: firstGo?.assetsFile?.assetsManager?.MemoryBudget);

            var orderedNodes = AdaptivePipelineConcurrency.OrderBySourceLocality(
                exportNodes,
                static node => node.GameObject?.assetsFile,
                static node => node.GameObject?.reader?.byteStart ?? 0L);

            int maxDecode = Math.Max(1, Math.Min(stagePlan.DecodeAndConvert, orderedNodes.Count));
            int maxWrite = Math.Max(1, Math.Min(stagePlan.Write, maxDecode));
            var splitPlan = stagePlan with
            {
                DecodeAndConvert = maxDecode,
                Write = maxWrite,
                BoundedQueueCapacity = Math.Max(2, maxWrite * 2)
            };

            var splitMemoryBudget = firstGo?.assetsFile?.assetsManager?.MemoryBudget;
            long fallbackCacheBytes = Math.Max(1L, (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > 0
                ? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes
                : 256L * 1024 * 1024) / 8);
            using var sharedCache = splitMemoryBudget != null
                ? new SharedExportAssetCache(splitMemoryBudget, fractionOfExportBudget: 0.25)
                : new SharedExportAssetCache(fallbackCacheBytes);

            try
            {
                BoundedStagedPipeline.RunAsync<LocalityOrderedItem<GameObjectNode>, GameObjectNode, bool>(
                    orderedNodes,
                    splitPlan,
                    prepareStage: static (entry, _, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(entry.Item);
                    },
                    estimatePendingBytes: static _ => 16L * 1024 * 1024,
                    writeStage: (node, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        var gameObject = node.GameObject!;
                        var targetFolder = createObjectFolders
                            ? ReserveUniqueDirectoryPath(
                                SafePathGuard.ResolveSafePath(exportRoot, FixFileName(gameObject.m_Name)),
                                reservedPaths)
                            : exportRoot;
                        SafePathGuard.EnsureSafeDirectory(exportRoot, targetFolder, allowEqualToRoot: true);

                        var modelExt = GetModelFileExtension(exportOptions);
                        var exportFile = ReserveUniqueFilePath(
                            SafePathGuard.ResolveSafePath(targetFolder, FixFileName(gameObject.m_Name) + modelExt),
                            reservedPaths);
                        SafePathGuard.ValidateWritableOutputPath(exportFile, exportRoot);
                        statusUpdate?.Invoke($"Exporting {Path.GetFileName(exportFile)}");

                        bool forceFlushCurrent = false;
                        IImported? convert = null;
                        try
                        {
                            using var sharedCacheScope = ModelConverter.PushSharedCache(sharedCache);
                            convert = modelConverterFactory != null
                                ? modelConverterFactory(gameObject, clips, ct)
                                : (clips == null
                                    ? new ModelConverter(gameObject, exportOptions.ConvertTextureFormat)
                                    : new ModelConverter(gameObject, exportOptions.ConvertTextureFormat, clips));
                            ExportModel(convert, exportFile, exportOptions, reservedPaths);
                            Interlocked.Increment(ref exported);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            forceFlushCurrent = true;
                            Interlocked.Increment(ref failed);
                            var classified = DiagnosticExceptionClassifier.Classify(
                                ex,
                                AssetOperationStage.Export,
                                filePath: gameObject.assetsFile?.originalPath ?? gameObject.assetsFile?.fullName,
                                pathId: gameObject.m_PathID,
                                assetType: nameof(ClassIDType.GameObject));
                            var error = $"Export GameObject:{gameObject.m_Name} error [{classified.Code}]";
                            errorQueue.Enqueue($"{error}{Environment.NewLine}{ex}");
                            Logger.Error(error, ex);
                            statusUpdate?.Invoke($"Error exporting {gameObject.m_Name}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        }
                        finally
                        {
                            if (convert is IDisposable disposableConvert)
                            {
                                disposableConvert.Dispose();
                            }
                        }

                        var currentCompleted = Interlocked.Increment(ref completedNodes);
                        if ((currentCompleted & 3) == 0)
                        {
                            SkiaSharp.SKGraphics.PurgeAllCaches();
                        }
                        var source = gameObject.assetsFile?.originalPath ?? gameObject.assetsFile?.fullName ?? gameObject.assetsFile?.fileName;
                        progressTracker.ReportCustomProgress(
                            typeString: "GameObject",
                            name: gameObject.m_Name,
                            pathId: gameObject.m_PathID,
                            source: source,
                            completedCount: currentCompleted,
                            forceFlush: forceFlushCurrent || currentCompleted == 1 || currentCompleted == totalNodes);

                        viewModel?.ReportProgress(
                            currentCompleted,
                            totalNodes,
                            gameObject.m_Name,
                            Volatile.Read(ref exported),
                            0,
                            Volatile.Read(ref failed),
                            force: forceFlushCurrent || currentCompleted == totalNodes);
                        return ValueTask.FromResult(true);
                    },
                    onError: (_, _, ex) =>
                    {
                        if (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                        {
                            ExceptionDispatchInfo.Capture(ex).Throw();
                        }
                    },
                    cancellationToken: cancellationToken,
                    preserveFinalizationOrder: false).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
            }
            finally
            {
                SkiaSharp.SKGraphics.PurgeAllCaches();
                ClearCurrentExport(exportRoot);
            }

            return new SplitObjectsExportSummary(exported, failed, errorQueue.ToArray(), wasCancelled);
        }

        public static HashSet<Texture2D> BuildKnownNormalMapLookup(IReadOnlyList<SerializedFile> filesSnapshot) => AssetExportHelper.BuildKnownNormalMapLookup(filesSnapshot);

        public static byte[]? TryConvertAudioClipToWav(
            AudioClip audioClip,
            byte[]? audioData = null,
            AudioTranscodeToWav? transcoder = null,
            string? tempDirectory = null)
        {
            var data = audioData ?? audioClip.m_AudioData.GetData();
            if (data == null || !AudioExportTranscoding.IsFsb5Header(data))
                return null;

            try
            {
                return AssetExportHelper.PrepareAudioExport(audioClip, data, Fsb5ExportMode.Wav,
                    (clip, bytes) => AudioExportTranscoding.ConvertCompressedClip(clip, bytes, CancellationToken.None,
                        transcoder, tempDirectory)).Data;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(
                    ex,
                    AssetOperationStage.Decoding,
                    filePath: audioClip.assetsFile?.originalPath ?? audioClip.assetsFile?.fullName,
                    pathId: audioClip.m_PathID,
                    assetType: nameof(ClassIDType.AudioClip));
                Logger.Warning(
                    $"[{classified.Code}] Failed to convert AudioClip '{audioClip.m_Name}' (PathID {audioClip.m_PathID}) to WAV: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return null;
            }
        }

        public static void WriteSpriteMetaIfMissing(string spritePath, Sprite? sprite)
        {
            var metaPath = spritePath + ".meta";
            if (File.Exists(metaPath))
            {
                return;
            }

            SafePathValidator.ValidateWritableOutputFilePath(metaPath);
            File.WriteAllText(metaPath, BuildSpriteMeta(AssetExportHelper.GenerateStableGuid(sprite), sprite), Encoding.UTF8);
        }

        public static string BuildSpriteMeta(string guid, Sprite? sprite)
        {
            var inv = CultureInfo.InvariantCulture;
            float ppu = sprite != null && sprite.m_PixelsToUnits > 0f ? sprite.m_PixelsToUnits : 100f;
            float pivotX = sprite != null ? sprite.m_Pivot.X : 0.5f;
            float pivotY = sprite != null ? sprite.m_Pivot.Y : 0.5f;
            float borderX = sprite != null ? sprite.m_Border.X : 0f;
            float borderY = sprite != null ? sprite.m_Border.Y : 0f;
            float borderZ = sprite != null ? sprite.m_Border.Z : 0f;
            float borderW = sprite != null ? sprite.m_Border.W : 0f;

            return $@"fileFormatVersion: 2
guid: {guid}
TextureImporter:
  internalIDToNameTable: []
  externalObjects: {{}}
  serializedVersion: 13
  mipmaps:
    mipMapMode: 0
    enableMipMap: 0
    sRGBTexture: 1
    linearTexture: 0
    fadeOut: 0
    borderMipMap: 0
    mipMapsPreserveCoverage: 0
    alphaTestReferenceValue: 0.5
    mipMapFadeDistanceStart: 1
    mipMapFadeDistanceEnd: 3
  textureSettings:
    serializedVersion: 2
    filterMode: 1
    aniso: 1
    mipBias: 0
    wrapU: 1
    wrapV: 1
    wrapW: 1
  alphaIsTransparency: 1
  spriteMode: 1
  spriteExtrude: 1
  spriteMeshType: 1
  alignment: 0
  spritePivot: {{x: {pivotX.ToString("0.######", inv)}, y: {pivotY.ToString("0.######", inv)}}}
  spritePixelsToUnits: {ppu.ToString("0.######", inv)}
  spriteBorder: {{x: {borderX.ToString("0.######", inv)}, y: {borderY.ToString("0.######", inv)}, z: {borderZ.ToString("0.######", inv)}, w: {borderW.ToString("0.######", inv)}}}
  textureType: 8
  textureShape: 1
  platformSettings: []
  spriteSheet:
    serializedVersion: 2
    sprites: []
    outline: []
    physicsShape: []
    bones: []
    spriteID: 
    internalID: 0
    vertices: []
    indices: 
    edges: []
    weights: []
  userData: 
  assetBundleName: 
  assetBundleVariant: 
";
        }

        public static Dictionary<Mesh, EagerModelGroupEntry> BuildEagerModelGroupLookup(
            IReadOnlyList<SerializedFile> filesSnapshot)
        {
            var result = new Dictionary<Mesh, EagerModelGroupEntry>(ReferenceEqualityComparer.Instance);
            if (filesSnapshot == null || filesSnapshot.Count == 0)
            {
                return result;
            }

            var ownerByMesh = new Dictionary<Mesh, (Renderer OwnerRenderer, GameObject OwnerGo)>(ReferenceEqualityComparer.Instance);
            for (int f = 0; f < filesSnapshot.Count; f++)
            {
                var objects = filesSnapshot[f].Objects;
                for (int i = 0; i < objects.Count; i++)
                {
                    var obj = objects[i];
                    if (obj is SkinnedMeshRenderer smr
                        && smr.m_Mesh != null
                        && smr.m_Mesh.TryGet(out var smrMesh)
                        && smrMesh != null
                        && !ownerByMesh.ContainsKey(smrMesh))
                    {
                        GameObject? ownerGo = null;
                        smr.m_GameObject?.TryGet(out ownerGo);
                        if (ownerGo != null)
                        {
                            ownerByMesh[smrMesh] = (smr, ownerGo);
                        }
                    }
                    else if (obj is MeshFilter mf
                        && mf.m_Mesh != null
                        && mf.m_Mesh.TryGet(out var mfMesh)
                        && mfMesh != null
                        && !ownerByMesh.ContainsKey(mfMesh)
                        && mf.m_GameObject != null
                        && mf.m_GameObject.TryGet(out var mfGo)
                        && mfGo != null)
                    {
                        if (mfGo.m_MeshRenderer == null)
                        {
                            ModelConverter.HydrateGameObjectComponents(mfGo);
                        }
                        if (mfGo.m_MeshRenderer != null)
                        {
                            ownerByMesh[mfMesh] = (mfGo.m_MeshRenderer, mfGo);
                        }
                    }
                }
            }

            if (ownerByMesh.Count == 0)
            {
                return result;
            }

            var subtreeCacheByRoot = new Dictionary<GameObject, (List<Mesh> Meshes, List<Renderer> Renderers)>(ReferenceEqualityComparer.Instance);
            var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);

            foreach (var kvp in ownerByMesh)
            {
                visited.Clear();
                var root = FindHierarchyModelRoot(kvp.Key, kvp.Value.OwnerGo, visited, ModelConverter.HydrateGameObjectComponents);
                result[kvp.Key] = BuildHierarchyModelGroup(kvp.Key, kvp.Value.OwnerRenderer, root, subtreeCacheByRoot, ModelConverter.HydrateGameObjectComponents);
            }

            return result;
        }

        internal static (GameObject GameObject, Avatar? Avatar, string Name) FindHierarchyModelRoot(
            Mesh mesh,
            GameObject owner,
            HashSet<GameObject> visited,
            Action<GameObject>? hydrateComponents = null)
        {
            GameObject? animatorRoot = null;
            GameObject? multiRendererRoot = null;
            Avatar? avatar = null;
            var current = owner;

            while (visited.Add(current))
            {
                hydrateComponents?.Invoke(current);
                if (current.m_Animator != null)
                {
                    animatorRoot = current;
                    current.m_Animator.m_Avatar?.TryGet(out avatar);
                    break;
                }

                if (multiRendererRoot == null && CountRenderersInSubtree(current, maxCount: 2, hydrateComponents) >= 2)
                {
                    multiRendererRoot = current;
                }

                if (current.m_Transform?.m_Father == null
                    || !current.m_Transform.m_Father.TryGet(out var father)
                    || father.m_GameObject == null
                    || !father.m_GameObject.TryGet(out var parent))
                {
                    break;
                }
                current = parent;
            }

            var root = animatorRoot ?? multiRendererRoot ?? owner;
            var name = !string.IsNullOrWhiteSpace(root.m_Name) ? root.m_Name : mesh.m_Name ?? "Model";
            return (root, avatar, name);
        }

        internal static EagerModelGroupEntry BuildHierarchyModelGroup(
            Mesh mesh,
            Renderer ownerRenderer,
            (GameObject GameObject, Avatar? Avatar, string Name) hierarchy,
            Dictionary<GameObject, (List<Mesh> Meshes, List<Renderer> Renderers)>? subtreeCache = null,
            Action<GameObject>? hydrateComponents = null)
        {
            var root = hierarchy.GameObject;
            if (subtreeCache == null || !subtreeCache.TryGetValue(root, out var subtree))
            {
                subtree = (new List<Mesh>(), new List<Renderer>());
                CollectSubtreeMeshesAndRenderers(root, subtree.Meshes, subtree.Renderers, hydrateComponents);
                if (subtreeCache != null)
                {
                    subtreeCache[root] = subtree;
                }
            }

            // A renderer can own mesh data directly without a Transform hierarchy.
            var hasHierarchy = root.m_Transform != null;
            return new EagerModelGroupEntry
            {
                GroupName = hierarchy.Name,
                RootGameObject = root,
                Meshes = hasHierarchy ? subtree.Meshes : new List<Mesh> { mesh },
                Renderers = hasHierarchy ? subtree.Renderers : new List<Renderer> { ownerRenderer },
                Avatar = hierarchy.Avatar
            };
        }

        public static int ExtractFolder(
            string path,
            string savePath,
            Action<string>? statusUpdate = null,
            Action<int, int>? progressReport = null,
            IExportProgressReporter? viewModel = null,
            int maxDegreeOfParallelism = 0,
            CancellationToken cancellationToken = default)
        {
            var sourceRoot = Path.GetFullPath(path);
            var saveRoot = Path.GetFullPath(savePath);
            var pathComparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            var files = ImportHelper.GetFilesSafe(sourceRoot, "*.*", true);
            var total = files.Length;
            if (total == 0)
            {
                return 0;
            }

            var extractedCount = 0;
            var completedCount = 0;
            var lastReportedPercent = -1;
            var lastProgressTicks = 0L;
            var reservedOutputPaths = new ConcurrentDictionary<string, byte>(pathComparer);
            var stagePlan = AdaptivePipelineConcurrency.Calculate(
                sourceRoot,
                saveRoot,
                estimatedBytesPerItem: 8L * 1024 * 1024,
                maxDegreeOfParallelism: GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.CpuBound,
                    WorkloadPriority.Background,
                    Math.Max(1, Math.Min(GetExtractionThreadCount(maxDegreeOfParallelism), total))));
            int extractDecode = Math.Max(1, Math.Min(Math.Min(stagePlan.ReadAndLoad, stagePlan.DecodeAndConvert), total));
            int extractWrite = Math.Max(1, Math.Min(stagePlan.Write, extractDecode));
            var extractPlan = stagePlan with
            {
                DecodeAndConvert = extractDecode,
                Write = extractWrite,
                BoundedQueueCapacity = Math.Max(2, extractWrite * 2)
            };

            BoundedStagedPipeline.RunAsync<string, string, bool>(
                files,
                extractPlan,
                prepareStage: static (file, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return ValueTask.FromResult(file);
                },
                estimatePendingBytes: static file =>
                {
                    try
                    {
                        return Math.Max(1024L, new FileInfo(file).Length);
                    }
                    catch
                    {
                        return 8L * 1024 * 1024;
                    }
                },
                writeStage: (file, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var fileDirectory = Path.GetDirectoryName(file) ?? sourceRoot;
                    var relativeDirectory = Path.GetRelativePath(sourceRoot, fileDirectory);
                    var fileSavePath = string.IsNullOrEmpty(relativeDirectory) || relativeDirectory == "."
                        ? saveRoot
                        : Path.GetFullPath(Path.Combine(saveRoot, relativeDirectory));

                    if (!IsPathWithinRoot(fileSavePath, saveRoot))
                    {
                        Logger.Warning($"Blocked folder extraction target outside destination root: '{file}'");
                        var blockedCompleted = Interlocked.Increment(ref completedCount);
                        ReportThrottledExtractionProgress(
                            blockedCompleted,
                            total,
                            ref lastReportedPercent,
                            ref lastProgressTicks,
                            progressReport);
                        viewModel?.ReportProgress(
                            blockedCompleted,
                            total,
                            Path.GetFileName(file),
                            Volatile.Read(ref extractedCount),
                            0,
                            0,
                            force: blockedCompleted == total);
                        return ValueTask.FromResult(true);
                    }

                    var count = ExtractSingleFile(file, fileSavePath, statusUpdate, reservedOutputPaths);
                    if (count > 0)
                    {
                        Interlocked.Add(ref extractedCount, count);
                    }

                    var completed = Interlocked.Increment(ref completedCount);
                    ReportThrottledExtractionProgress(
                        completed,
                        total,
                        ref lastReportedPercent,
                        ref lastProgressTicks,
                        progressReport);
                    viewModel?.ReportProgress(
                        completed,
                        total,
                        Path.GetFileName(file),
                        Volatile.Read(ref extractedCount),
                        0,
                        0,
                        force: completed == total);
                    return ValueTask.FromResult(true);
                },
                onError: (_, _, ex) =>
                {
                    if (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                    {
                        ExceptionDispatchInfo.Capture(ex).Throw();
                    }
                },
                cancellationToken: cancellationToken,
                preserveFinalizationOrder: false).GetAwaiter().GetResult();

            return extractedCount;
        }

        public static int ExtractFiles(
            string[] fileNames,
            string savePath,
            Action<string>? statusUpdate = null,
            Action<int, int>? progressReport = null,
            IExportProgressReporter? viewModel = null,
            int maxDegreeOfParallelism = 0,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(fileNames);
            var total = fileNames.Length;
            if (total == 0)
            {
                return 0;
            }

            var pathComparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var reservedOutputPaths = new ConcurrentDictionary<string, byte>(pathComparer);
            var extractedCount = 0;
            var completedCount = 0;
            var lastReportedPercent = -1;
            var lastProgressTicks = 0L;
            string? inputAnchor = fileNames.Length > 0 ? Path.GetDirectoryName(fileNames[0]) : null;
            var stagePlan = AdaptivePipelineConcurrency.Calculate(
                inputAnchor,
                savePath,
                estimatedBytesPerItem: 8L * 1024 * 1024,
                maxDegreeOfParallelism: GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.CpuBound,
                    WorkloadPriority.Background,
                    Math.Max(1, Math.Min(GetExtractionThreadCount(maxDegreeOfParallelism), total))));
            int extractDecode = Math.Max(1, Math.Min(Math.Min(stagePlan.ReadAndLoad, stagePlan.DecodeAndConvert), total));
            int extractWrite = Math.Max(1, Math.Min(stagePlan.Write, extractDecode));
            var extractPlan = stagePlan with
            {
                DecodeAndConvert = extractDecode,
                Write = extractWrite,
                BoundedQueueCapacity = Math.Max(2, extractWrite * 2)
            };

            BoundedStagedPipeline.RunAsync<string, string, bool>(
                fileNames,
                extractPlan,
                prepareStage: static (inputFile, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return ValueTask.FromResult(inputFile);
                },
                estimatePendingBytes: static inputFile =>
                {
                    try
                    {
                        return Math.Max(1024L, new FileInfo(inputFile).Length);
                    }
                    catch
                    {
                        return 8L * 1024 * 1024;
                    }
                },
                writeStage: (inputFile, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var count = ExtractSingleFile(inputFile, savePath, statusUpdate, reservedOutputPaths);
                    if (count > 0)
                    {
                        Interlocked.Add(ref extractedCount, count);
                    }

                    var completed = Interlocked.Increment(ref completedCount);
                    ReportThrottledExtractionProgress(
                        completed,
                        total,
                        ref lastReportedPercent,
                        ref lastProgressTicks,
                        progressReport);
                    viewModel?.ReportProgress(
                        completed,
                        total,
                        Path.GetFileName(inputFile),
                        Volatile.Read(ref extractedCount),
                        0,
                        0,
                        force: completed == total);
                    return ValueTask.FromResult(true);
                },
                onError: (_, _, ex) =>
                {
                    if (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                    {
                        ExceptionDispatchInfo.Capture(ex).Throw();
                    }
                },
                cancellationToken: cancellationToken,
                preserveFinalizationOrder: false).GetAwaiter().GetResult();

            return extractedCount;
        }

        public static int ExtractSingleFile(
            string fileName,
            string savePath,
            Action<string>? statusUpdate = null,
            ConcurrentDictionary<string, byte>? reservedOutputPaths = null) =>
            BundleExtractor.ExtractSingleFile(fileName, savePath, statusUpdate, reservedOutputPaths);

        public static int ExtractStreamFiles(
            string extractPath,
            StreamFile[] fileList,
            ConcurrentDictionary<string, byte>? reservedOutputPaths = null) =>
            BundleExtractor.ExtractStreamFiles(extractPath, fileList, reservedOutputPaths);

        private static void ReportThrottledExtractionProgress(
            int completed,
            int total,
            ref int lastReportedPercent,
            ref long lastProgressTicks,
            Action<int, int>? progressReport)
        {
            if (progressReport == null || total <= 0)
            {
                return;
            }

            var percent = Math.Clamp((int)((double)completed / total * 100), 0, 100);
            var nowTicks = Environment.TickCount64;
            var prevPercent = Volatile.Read(ref lastReportedPercent);
            var prevTicks = Interlocked.Read(ref lastProgressTicks);

            var isFinal = completed >= total;
            var percentChanged = percent > prevPercent;
            var timeElapsed = nowTicks - prevTicks >= DefaultExtractionProgressThrottleMs;

            if (!isFinal && !percentChanged && !timeElapsed)
            {
                return;
            }

            if (percentChanged)
            {
                Interlocked.CompareExchange(ref lastReportedPercent, percent, prevPercent);
            }

            if (isFinal || timeElapsed || percentChanged)
            {
                if (isFinal || Interlocked.CompareExchange(ref lastProgressTicks, nowTicks, prevTicks) == prevTicks)
                {
                    progressReport(completed, total);
                }
            }
        }

        private static int CountRenderersInSubtree(GameObject root, int maxCount, Action<GameObject>? hydrateComponents)
        {
            hydrateComponents?.Invoke(root);
            int count = 0;
            var visited = new HashSet<Transform>();
            var stack = new Stack<Transform>();
            if (root.m_Transform != null)
            {
                stack.Push(root.m_Transform);
            }
            else if (root.m_MeshRenderer != null || root.m_SkinnedMeshRenderer != null)
            {
                return 1;
            }

            while (stack.Count > 0 && count < maxCount)
            {
                var tr = stack.Pop();
                if (tr == null || !visited.Add(tr)) continue;
                if (tr.m_GameObject != null && tr.m_GameObject.TryGet(out var go) && go != null)
                {
                    hydrateComponents?.Invoke(go);
                    if (go.m_SkinnedMeshRenderer != null || (go.m_MeshRenderer != null && go.m_MeshFilter != null))
                    {
                        count++;
                    }
                }

                if (tr.m_Children != null)
                {
                    for (int i = 0; i < tr.m_Children.Length; i++)
                    {
                        if (tr.m_Children[i] != null && tr.m_Children[i].TryGet(out var child) && child != null)
                        {
                            stack.Push(child);
                        }
                    }
                }
            }

            return count;
        }

        internal static void CollectSubtreeMeshesAndRenderers(
            GameObject root, List<Mesh> meshes, List<Renderer> renderers, Action<GameObject>? hydrateComponents = null)
        {
            hydrateComponents?.Invoke(root);
            var visited = new HashSet<Transform>();
            var stack = new Stack<Transform>();
            if (root.m_Transform != null)
            {
                stack.Push(root.m_Transform);
            }

            while (stack.Count > 0)
            {
                var tr = stack.Pop();
                if (tr == null || !visited.Add(tr)) continue;
                if (tr.m_GameObject != null && tr.m_GameObject.TryGet(out var go) && go != null)
                {
                    hydrateComponents?.Invoke(go);
                    if (go.m_SkinnedMeshRenderer != null
                        && go.m_SkinnedMeshRenderer.m_Mesh != null
                        && go.m_SkinnedMeshRenderer.m_Mesh.TryGet(out var smrMesh)
                        && smrMesh != null)
                    {
                        meshes.Add(smrMesh);
                        renderers.Add(go.m_SkinnedMeshRenderer);
                    }
                    if (go.m_MeshRenderer != null
                        && go.m_MeshFilter != null
                        && go.m_MeshFilter.m_Mesh != null
                        && go.m_MeshFilter.m_Mesh.TryGet(out var mfMesh)
                        && mfMesh != null)
                    {
                        meshes.Add(mfMesh);
                        renderers.Add(go.m_MeshRenderer);
                    }
                }

                if (tr.m_Children != null)
                {
                    for (int i = tr.m_Children.Length - 1; i >= 0; i--)
                    {
                        if (tr.m_Children[i] != null && tr.m_Children[i].TryGet(out var child) && child != null)
                        {
                            stack.Push(child);
                        }
                    }
                }
            }
        }






    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Containers;

namespace AssetStudio
{
    public enum MemoryPressureResult
    {
        Cancel,
        Continue,
        StopAndKeep
    }

    public class AssetsManager : IDisposable
    {
        private static readonly List<WeakReference<AssetsManager>> activeManagers = new List<WeakReference<AssetsManager>>();
        private static readonly object activeManagersLock = new object();

        public double MaxZipCompressionRatio { get; set; } = ContainerExtractionBudget.MaxExpansionRatio;

        private void RegisterManager()
        {
            lock (activeManagersLock)
            {
                activeManagers.Add(new WeakReference<AssetsManager>(this));
            }
        }

        private static int GetActiveManagerCount()
        {
            lock (activeManagersLock)
            {
                activeManagers.RemoveAll(static w => !w.TryGetTarget(out _));
                return activeManagers.Count;
            }
        }

        internal static void EvictLruCachesAcrossAllManagers(int count)
        {
            lock (activeManagersLock)
            {
                activeManagers.RemoveAll(w => !w.TryGetTarget(out _));
                foreach (var weakRef in activeManagers)
                {
                    if (weakRef.TryGetTarget(out var manager))
                    {
                        if (manager.LazyLoading)
                        {
                            manager.LruCache.EvictCount(count);
                        }
                    }
                }
            }
        }

        public readonly AssetLruCache LruCache = new AssetLruCache(AssetLruCache.DefaultMaxByteBudget);

        internal AssetLoadConcurrency Concurrency { get; } = new();
        internal AssetFileRegistry Files { get; }
        internal ResourceReaderRegistry Resources { get; }
        private readonly SerializedFileLoader serialized;
        private readonly AssetLoadPipeline loading;
        private readonly IsolatedAssetIndexWorker indexWorker;
        private readonly AssetHandleMaterializer materializer;
        private readonly UnityVersionResolver unityVersions;
        private readonly ExternalTypeTreeLoader externalTypeTrees;

        internal AssetHandleMaterializer Materializer => materializer;
        public long MaterializationDecodeCount => materializer.MaterializationDecodeCount;
        public long CoalescedMaterializationCount => materializer.CoalescedMaterializationCount;

        public long GetMaterializedObjectCount()
        {
            long total = 0;
            lock (loadLock)
            {
                for (int i = 0; i < assetsFileList.Count; i++)
                {
                    var objects = assetsFileList[i].Objects;
                    if (objects != null)
                    {
                        total += objects.Count;
                    }
                }
            }
            return total;
        }

        public AssetsManager()
        {
            SessionStrings = new SessionStringPool();
            TypeTreePool = new TypeTreeCanonicalPool(SessionStrings);
            Files = new AssetFileRegistry(this);
            Resources = new ResourceReaderRegistry(this);
            serialized = new SerializedFileLoader(this);
            loading = new AssetLoadPipeline(this);
            indexWorker = new IsolatedAssetIndexWorker(this);
            materializer = new AssetHandleMaterializer(this);
            LruCache.Materializer = materializer;
            unityVersions = new UnityVersionResolver(this, LogInfo, LogWarning);
            externalTypeTrees = new ExternalTypeTreeLoader(this, LogWarning);
            RegisterManager();
        }

        public const double DefaultLoadThreadRatio = 0.75;
        public const double DefaultReadThreadRatio = 0.75;
        public const double DefaultLazyLoadThreadRatio = 0.75;
        public const double DefaultLazyReadThreadRatio = 0.75;
        public const int MaxDefaultThreadCount = 16;

        public static bool DisableMemoryPressureCheck = false;
        public static Func<string, int, int, MemoryPressureResult>? MemoryPressureCallback;
        public static Func<bool>? ShouldYieldForUserInteraction;
        public Func<string, bool>? ShouldKeepFileCallback;
        public static volatile bool ShouldStopLoading = false;

        public bool? InstanceDisableMemoryPressureCheck { get; set; }
        public Func<string, int, int, MemoryPressureResult>? InstanceMemoryPressureCallback { get; set; }
        public Func<bool>? InstanceShouldYieldForUserInteraction { get; set; }

        private volatile bool instanceShouldStopLoading;
        private volatile bool instanceMemoryPressureBypassed;
        private readonly object instanceProgressLock = new object();
        private int instanceProgressPreValue;

        public bool InstanceShouldStopLoading
        {
            get => instanceShouldStopLoading;
            set => instanceShouldStopLoading = value;
        }

        public ILogger? InstanceLogger { get; set; }
        public IProgress<int>? InstanceProgress { get; set; }
        public string? InstanceCacheDirectory { get; set; }

        internal string EffectiveCacheDirectory =>
            !string.IsNullOrEmpty(InstanceCacheDirectory)
                ? InstanceCacheDirectory!
                : BundleFile.CacheDirectory;

        private bool EffectiveDisableMemoryPressureCheck =>
            instanceMemoryPressureBypassed
            || (InstanceDisableMemoryPressureCheck ?? DisableMemoryPressureCheck);

        private Func<string, int, int, MemoryPressureResult>? EffectiveMemoryPressureCallback =>
            InstanceMemoryPressureCallback ?? MemoryPressureCallback;

        private Func<bool>? EffectiveShouldYieldForUserInteraction =>
            InstanceShouldYieldForUserInteraction ?? ShouldYieldForUserInteraction;

        internal bool EffectiveShouldStopLoading => instanceShouldStopLoading || ShouldStopLoading;

        private bool HasInstanceIsolationHooks =>
            InstanceDisableMemoryPressureCheck.HasValue
            || InstanceMemoryPressureCallback != null
            || InstanceShouldYieldForUserInteraction != null
            || InstanceLogger != null
            || InstanceProgress != null
            || InstanceCacheDirectory != null;

        internal void ResetLoadRunState()
        {
            instanceShouldStopLoading = false;
            instanceMemoryPressureBypassed = false;
            if (!HasInstanceIsolationHooks && GetActiveManagerCount() <= 1)
            {
                DisableMemoryPressureCheck = false;
                ShouldStopLoading = false;
            }
        }

        internal void LogInfo(string message)
        {
            var instanceLogger = InstanceLogger;
            if (instanceLogger != null)
            {
                instanceLogger.Log(LoggerEvent.Info, message);
            }
            else
            {
                Logger.Info(message);
            }
        }

        internal void LogInfo(string message, LoadContext? context)
        {
            if (context?.SuppressInfoLogs == true)
            {
                return;
            }

            LogInfo(message);
        }

        private void LogWarning(string message)
        {
            var instanceLogger = InstanceLogger;
            if (instanceLogger != null)
            {
                instanceLogger.Log(LoggerEvent.Warning, message);
            }
            else
            {
                Logger.Warning(message);
            }
        }

        internal void LogError(string message)
        {
            var instanceLogger = InstanceLogger;
            if (instanceLogger != null)
            {
                instanceLogger.Log(LoggerEvent.Error, message);
            }
            else
            {
                Logger.Error(message);
            }
        }

        internal void LogError(string message, Exception e)
        {
            var instanceLogger = InstanceLogger;
            if (instanceLogger != null)
            {
                var sb = new StringBuilder();
                sb.AppendLine(message);
                sb.AppendLine(e.ToString());
                instanceLogger.Log(LoggerEvent.Error, sb.ToString());
            }
            else
            {
                Logger.Error(message, e);
            }
        }

        internal void ResetProgress()
        {
            var instanceProgress = InstanceProgress;
            if (instanceProgress != null)
            {
                lock (instanceProgressLock)
                {
                    instanceProgressPreValue = 0;
                    instanceProgress.Report(0);
                }
            }
            else
            {
                Progress.Reset();
            }
        }

        internal void ReportProgress(int current, int total)
        {
            if (total <= 0)
            {
                return;
            }

            var instanceProgress = InstanceProgress;
            if (instanceProgress != null)
            {
                var value = (int)(current * 100f / total);
                lock (instanceProgressLock)
                {
                    if (value > instanceProgressPreValue)
                    {
                        instanceProgressPreValue = value;
                        instanceProgress.Report(value);
                    }
                }
            }
            else
            {
                Progress.Report(current, total);
            }
        }

        public string SpecifyUnityVersion = string.Empty;
        public string? ProjectRoot;
        private string? inferredFileProjectRoot;
        public List<SerializedFile> assetsFileList = new List<SerializedFile>();
        public ConcurrentBag<Stream> bundleStreams = new ConcurrentBag<Stream>();
        public ProjectIndex ProjectIndex = new ProjectIndex();
        public bool LazyLoading = false;
        public bool AutoLoadCatalogDependencies { get; set; } = true;
        public int MaxAutoLoadCatalogDependencies { get; set; } = AddressablesCatalogDependencyResolver.DefaultMaxDependencyBundles;
        public bool AutoLoadExternalDependencies { get; set; } = true;
        public bool ReportInputFailures { get; set; }
        public int MaxAutoLoadExternalDependencies { get; set; } = 0;
        public int ExternalCascadePromptThreshold { get; set; } = 16;
        public Func<int, int, bool>? ConfirmExternalCascadeCallback { get; set; }
        public int LastSkippedExternalDependencyCount { get; private set; }
        public DecompressedBundleCache? DecompressionCache { get; set; }
        public bool OwnsDecompressionCache { get; set; }
        /// <summary>TypeTrees loaded from extracted TypeTree data archives (Unity 6000.5+ ExtractTypeTree builds).</summary>
        public TypeTreeStore TypeTreeStore { get; private set; } = new TypeTreeStore();
        /// <summary>Project/session-scoped string deduplication table released automatically on Clear/Dispose.</summary>
        public SessionStringPool SessionStrings { get; }
        /// <summary>Project-scoped canonical pool deduplicating parsed TypeTrees, nodes, and read/write plans without fixed caps.</summary>
        public TypeTreeCanonicalPool TypeTreePool { get; }

        private AssetReaderLimits readerLimits = AssetReaderLimits.Default;
        /// <summary>Configurable resource and recursion safety limits applied when reading containers, bundles, and TypeTrees.</summary>
        public AssetReaderLimits ReaderLimits
        {
            get => readerLimits;
            set => readerLimits = value ?? throw new ArgumentNullException(nameof(value));
        }

        private MemoryBudgetTracker? memoryBudget;

        /// <summary>
        /// Optional runtime memory budget and concurrency governor applied during bundle decompression,
        /// file I/O loading, and parallel asset reading.
        /// </summary>
        public MemoryBudgetTracker? MemoryBudget
        {
            get => Volatile.Read(ref memoryBudget);
            set
            {
                Volatile.Write(ref memoryBudget, value);
                if (value != null && !LruCache.HasExplicitByteBudget)
                {
                    long cap = value.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.MaterializedObjects);
                    if (cap > 0)
                    {
                        LruCache.ApplyAdaptiveByteBudget(cap);
                    }
                }
            }
        }

        private readonly object diagnosticsLock = new object();
        private readonly List<AssetDiagnostic> diagnostics = new List<AssetDiagnostic>();
        private long sessionGeneration;

        /// <summary>Thread-safe snapshot of structured diagnostics recorded for the active session.</summary>
        public IReadOnlyList<AssetDiagnostic> Diagnostics
        {
            get
            {
                lock (diagnosticsLock)
                {
                    return diagnostics.Count == 0
                        ? Array.Empty<AssetDiagnostic>()
                        : Array.AsReadOnly(diagnostics.ToArray());
                }
            }
        }

        /// <summary>Clears all accumulated session diagnostics.</summary>
        public void ClearDiagnostics()
        {
            lock (diagnosticsLock)
            {
                diagnostics.Clear();
                diagnostics.TrimExcess();
            }
        }

        /// <summary>Monotonically increasing session generation used to guard against stale concurrent loads.</summary>
        public long SessionGeneration => Interlocked.Read(ref sessionGeneration);

        /// <summary>Advances the active session generation so any superseded in-flight load cannot commit stale state.</summary>
        public long AdvanceSessionGeneration() => Interlocked.Increment(ref sessionGeneration);

        private AssetDiagnostic InternDiagnosticStrings(AssetDiagnostic diagnostic)
        {
            string code = SessionStrings.Intern(diagnostic.Code, SessionStringCategory.DiagnosticMessage);
            string message = SessionStrings.Intern(diagnostic.Message, SessionStringCategory.DiagnosticMessage);
            string? filePath = diagnostic.FilePath != null
                ? SessionStrings.Intern(diagnostic.FilePath, SessionStringCategory.Path)
                : null;
            string? engineVersion = diagnostic.EngineVersion != null
                ? SessionStrings.Intern(diagnostic.EngineVersion, SessionStringCategory.General)
                : null;

            if (ReferenceEquals(code, diagnostic.Code)
                && ReferenceEquals(message, diagnostic.Message)
                && ReferenceEquals(filePath, diagnostic.FilePath)
                && ReferenceEquals(engineVersion, diagnostic.EngineVersion))
            {
                return diagnostic;
            }

            return diagnostic with
            {
                Code = code,
                Message = message,
                FilePath = filePath,
                EngineVersion = engineVersion
            };
        }

        internal void RecordDiagnostic(AssetDiagnostic diagnostic)
        {
            if (diagnostic == null)
            {
                return;
            }

            diagnostic = InternDiagnosticStrings(diagnostic);
            lock (diagnosticsLock)
            {
                diagnostics.Add(diagnostic);
            }
        }

        internal void RecordDiagnosticIfCurrent(long generation, AssetDiagnostic diagnostic)
        {
            if (diagnostic == null)
            {
                return;
            }

            diagnostic = InternDiagnosticStrings(diagnostic);
            lock (diagnosticsLock)
            {
                if (SessionGeneration == generation)
                    diagnostics.Add(diagnostic);
            }
        }

        public event Action<AssetDiagnostic>? FileReadFailed;

        internal void ReportFileReadFailure(LoadContext context, AssetDiagnostic diagnostic)
        {
            if (diagnostic.Severity != AssetDiagnosticSeverity.Error || IsGenerationStale(context))
            {
                return;
            }

            FileReadFailed?.Invoke(diagnostic);
        }

        internal bool IsGenerationStale(LoadContext context) =>
            Interlocked.Read(ref sessionGeneration) != context.SessionGeneration;

        internal bool IsCanceledOrSuperseded(LoadContext context) =>
            context.CancellationToken.IsCancellationRequested || IsGenerationStale(context);

        internal void ThrowIfCanceledOrSuperseded(LoadContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (IsGenerationStale(context))
            {
                throw new OperationCanceledException("Load operation was superseded by a newer session generation.");
            }
        }

        internal ConcurrentDictionary<string, int> assetsFileIndexCache = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static int nextFileListRevision;
        internal int FileListRevision { get; private set; } = System.Threading.Interlocked.Increment(ref nextFileListRevision);
        internal ConcurrentDictionary<string, BinaryReader> resourceFileReaders = new ConcurrentDictionary<string, BinaryReader>(StringComparer.OrdinalIgnoreCase);
        internal ConcurrentDictionary<string, ConcurrentDictionary<string, BinaryReader>> bundleResourceFileReaders =
            new ConcurrentDictionary<string, ConcurrentDictionary<string, BinaryReader>>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly ConcurrentQueue<AssetContainerReference> pendingAssetContainers = new();

        public readonly object loadLock = new object();
        private int disposed;

        public SerializedFile[] SnapshotLoadedFiles()
        {
            lock (loadLock)
            {
                return assetsFileList.Count == 0 ? Array.Empty<SerializedFile>() : assetsFileList.ToArray();
            }
        }

        internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

        internal string? CatalogProjectRoot => ReferenceEquals(ProjectRoot, inferredFileProjectRoot) ? null : ProjectRoot;

        internal void InferProjectRoot(string? path, long generation, bool folder = false)
        {
            lock (loadLock)
            {
                if (SessionGeneration == generation && string.IsNullOrEmpty(ProjectRoot))
                {
                    ProjectRoot = path;
                    inferredFileProjectRoot = folder ? null : path;
                }
            }
        }

        internal void SetSkippedExternalCount(long generation, int count)
        {
            lock (loadLock)
            {
                if (SessionGeneration == generation)
                    LastSkippedExternalDependencyCount = count;
            }
        }

        internal bool TryGetBundleScopedResourceReader(
            string? bundleOriginalPath,
            string normalizedPath,
            string resourceFileName,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader) =>
            Resources.TryGetBundleScopedResourceReader(bundleOriginalPath, normalizedPath, resourceFileName, out reader);

        public void RegisterResourceFileReader(BinaryReader? reader, params string?[] keys) =>
            Resources.RegisterResourceFileReader(reader, context: null, bundleOwnerPath: null, keys);

        internal void RegisterResourceFileReader(BinaryReader? reader, LoadContext? context, string? bundleOwnerPath, params string?[] keys) =>
            Resources.RegisterResourceFileReader(reader, context, bundleOwnerPath, keys);

        public bool WaitForAssetsFileLoaded(string? fileName, int timeoutMilliseconds) =>
            Files.WaitForAssetsFileLoaded(fileName, timeoutMilliseconds);

        public SerializedFile[] SnapshotAssetsFiles() => Files.SnapshotAssetsFiles();

        public bool TryFindSerializedFile(string? serializedFileName, string? originalPath, out SerializedFile result) =>
            Files.TryFindSerializedFile(serializedFileName, originalPath, out result);

        internal static string NormalizeInputPathKey(string path) => AssetInputDiscovery.NormalizeInputPathKey(path);

        public void LoadFiles(params string?[] files)
        {
            LoadFilesAsync(files).GetAwaiter().GetResult();
        }

        public void LoadFiles(string?[] files, CancellationToken cancellationToken)
        {
            LoadFilesAsync(files, cancellationToken).GetAwaiter().GetResult();
        }

        public void LoadFiles(string?[] files, CancellationToken cancellationToken, bool includeCatalogDependenciesWhenLazy)
        {
            LoadFilesAsync(false, files, cancellationToken, includeCatalogDependenciesWhenLazy).GetAwaiter().GetResult();
        }

        public async System.Threading.Tasks.Task LoadFilesAsync(params string?[] files)
        {
            await LoadFilesAsync(false, files, CancellationToken.None).ConfigureAwait(false);
        }

        public async System.Threading.Tasks.Task LoadFilesAsync(string?[] files, CancellationToken cancellationToken)
        {
            await LoadFilesAsync(false, files, cancellationToken).ConfigureAwait(false);
        }

        public AssetOperationResult<int> LoadFilesWithResult(string[] files, CancellationToken cancellationToken = default)
        {
            return LoadFilesWithResultAsync(files, cancellationToken).GetAwaiter().GetResult();
        }

        public async System.Threading.Tasks.Task<AssetOperationResult<int>> LoadFilesWithResultAsync(string[] files, CancellationToken cancellationToken = default) =>
            await loading.FilesAsync(files, cancellationToken, structured: true).ConfigureAwait(false);

        public async System.Threading.Tasks.Task LoadFilesForConnectionsAsync(params string?[] files) =>
            await LoadFilesForConnectionsAsync(files, CancellationToken.None).ConfigureAwait(false);

        public async System.Threading.Tasks.Task LoadFilesForConnectionsAsync(string?[] files, CancellationToken cancellationToken) =>
            await loading.FilesAsync(files, cancellationToken, connections: true).ConfigureAwait(false);

        public void LoadFilesForPreview(params string?[] files)
        {
            LoadFilesAsync(true, files, CancellationToken.None, includeCatalogDependenciesWhenLazy: false, lazyBlockDecompression: false).GetAwaiter().GetResult();
        }

        public void LoadFilesForPreview(string? file, bool lazyBlockDecompression)
        {
            LoadFilesAsync(true, new[] { file }, CancellationToken.None, includeCatalogDependenciesWhenLazy: false, lazyBlockDecompression: lazyBlockDecompression).GetAwaiter().GetResult();
        }

        public void LoadFilesForPreview(string?[] files, bool lazyBlockDecompression)
        {
            LoadFilesAsync(true, files, CancellationToken.None, includeCatalogDependenciesWhenLazy: false, lazyBlockDecompression: lazyBlockDecompression).GetAwaiter().GetResult();
        }

        public void LoadFilesForPreview(string?[] files, CancellationToken cancellationToken, bool lazyBlockDecompression = false)
        {
            LoadFilesAsync(true, files, cancellationToken, includeCatalogDependenciesWhenLazy: false, lazyBlockDecompression: lazyBlockDecompression).GetAwaiter().GetResult();
        }

        internal async System.Threading.Tasks.Task LoadFilesAsync(
            bool highPriority,
            string?[] files,
            CancellationToken cancellationToken = default,
            bool includeCatalogDependenciesWhenLazy = false,
            bool? lazyBlockDecompression = null) =>
            await loading.FilesAsync(files, cancellationToken, highPriority: highPriority,
                includeCatalogDependenciesWhenLazy: includeCatalogDependenciesWhenLazy, lazyBlockDecompression: lazyBlockDecompression).ConfigureAwait(false);

        public void LoadFolder(string path)
        {
            LoadFolderAsync(path, CancellationToken.None).GetAwaiter().GetResult();
        }

        public void LoadFolder(string path, CancellationToken cancellationToken)
        {
            LoadFolderAsync(path, cancellationToken).GetAwaiter().GetResult();
        }

        public async System.Threading.Tasks.Task LoadFolderAsync(string path)
        {
            await LoadFolderAsync(path, CancellationToken.None).ConfigureAwait(false);
        }

        public async System.Threading.Tasks.Task LoadFolderAsync(string path, CancellationToken cancellationToken) =>
            await loading.FolderAsync(path, cancellationToken, structured: false).ConfigureAwait(false);

        public AssetOperationResult<int> LoadFolderWithResult(string path, CancellationToken cancellationToken = default)
        {
            return LoadFolderWithResultAsync(path, cancellationToken).GetAwaiter().GetResult();
        }

        public async System.Threading.Tasks.Task<AssetOperationResult<int>> LoadFolderWithResultAsync(string path, CancellationToken cancellationToken = default) =>
            await loading.FolderAsync(path, cancellationToken, structured: true).ConfigureAwait(false);

        internal async System.Threading.Tasks.Task YieldForUserInteractionIfNeededAsync(bool highPriority = false, CancellationToken cancellationToken = default)
        {
            if (!LazyLoading || highPriority)
            {
                return;
            }

            var shouldYield = EffectiveShouldYieldForUserInteraction;
            if (shouldYield == null)
            {
                return;
            }

            while (!EffectiveShouldStopLoading && !cancellationToken.IsCancellationRequested && shouldYield())
            {
                await System.Threading.Tasks.Task.Delay(40, cancellationToken).ConfigureAwait(false);
            }
        }

        internal void LoadScriptingInput(FileReader reader)
        {
            var context = new LoadContext(
                1,
                skipDecompressionCache: true,
                limits: ReaderLimits,
                sessionGeneration: SessionGeneration,
                loggerOverride: InstanceLogger,
                typeTreeStore: TypeTreeStore)
            {
                StrictInput = true
            };
            if (reader.FileType != FileType.AssetsFile && reader.FileType != FileType.BundleFile)
            {
                reader.Dispose();
                throw new NotSupportedException("Expected a serialized Unity file or bundle.");
            }
            try
            {
                AssetContainerLoader.LoadFile(this, reader, context);
                ResolveExternalTypeTrees(context.LoadedAssetsFiles, context);
                if (context.LoadedAssetsFiles.IsEmpty)
                    throw new InvalidDataException("The input contains no serialized asset files.");
                Resources.Commit(context);
            }
            catch
            {
                Files.Rollback(context);
                throw;
            }
        }

        internal static FileReader DecompressContainerStream(FileReader reader, bool isBrotli, long maxDecompressedBytes) =>
            ContainerStreamExtraction.DecompressContainerStream(reader, isBrotli, maxDecompressedBytes);

        internal void LoadAssetsFile(FileReader reader, LoadContext context) =>
            serialized.Load(reader, context, embedded: false);

        internal bool LoadAssetsFromMemory(FileReader reader, LoadContext context, string? originalPath, string? unityVersion = null) =>
            serialized.Load(reader, context, embedded: true, originalPath, unityVersion);

        internal static long? TryGetReaderPosition(FileReader? reader)
        {
            if (reader == null)
            {
                return null;
            }

            try
            {
                return reader.BaseStream.CanSeek ? reader.Position : null;
            }
            catch
            {
                return null;
            }
        }

        public static string TryReadUnityVersionFromFileVersionInfo(string binaryPath) =>
            UnityBinaryVersionReader.TryReadUnityVersionFromFileVersionInfo(binaryPath);

        public static string TryReadUnityVersionFromPeResource(string binaryPath) =>
            UnityBinaryVersionReader.TryReadUnityVersionFromPeResource(binaryPath);

        public static string TryNormalizeUnityVersionFromFileVersionInfo(
            string? productVersion,
            string? fileVersion,
            int fileMajorPart,
            int fileMinorPart,
            int fileBuildPart) =>
            UnityBinaryVersionReader.TryNormalizeUnityVersionFromFileVersionInfo(productVersion, fileVersion, fileMajorPart, fileMinorPart, fileBuildPart);

        public void CheckStrippedVersion(SerializedFile assetsFile) => unityVersions.CheckStrippedVersion(assetsFile);

        internal void CheckStrippedVersion(SerializedFile assetsFile, CancellationToken cancellationToken, TypeTreeStore? typeTreeStore = null) =>
            unityVersions.CheckStrippedVersion(assetsFile, cancellationToken, typeTreeStore);

        /// <summary>
        /// Clears process-wide session caches held by core asset readers without resetting
        /// persistent handle key origin IDs or user-configured decryption profiles.
        /// </summary>
        public static void TrimGlobalCaches()
        {
            try
            {
                UnityFsBlockStream.TrimGlobalCache(0);
            }
            catch
            {
            }

            try
            {
                BigArrayPool<byte>.TrimLargeBuffers();
            }
            catch
            {
            }

            try
            {
                BigArrayPool<uint>.TrimLargeBuffers();
            }
            catch
            {
            }

            try
            {
                ZstdBlockCompressionProvider.TrimDecoderPool();
            }
            catch
            {
            }

            try
            {
                SevenZipHelper.TrimDecoderPool();
            }
            catch
            {
            }

            try
            {
                FileReader.TrimPooledStreams();
            }
            catch
            {
            }

            try
            {
                CentralFileHandlePool.Default.TrimIdleHandles();
            }
            catch
            {
            }

            try
            {
                AddressablesCatalogDependencyResolver.ClearCache();
            }
            catch
            {
            }

            try
            {
                DecryptionHelper.ClearSessionCaches();
            }
            catch
            {
            }

            try
            {
                AssetHandle.ClearSourceHashCache();
            }
            catch
            {
            }

            lock (activeManagersLock)
            {
                activeManagers.RemoveAll(static w => !w.TryGetTarget(out _));
                activeManagers.TrimExcess();
            }
        }

        public void Clear()
        {
            Clear(resetSharedState: true);
        }

        internal List<TypeTreeNode> GetOrInternCanonicalTypeTreeNodes(
            List<TypeTreeNode> nodes,
            TypeTreeSchemaContext schemaContext = default)
        {
            return TypeTreePool.GetOrInternNodes(nodes, schemaContext);
        }

        /// <summary>
        /// Compacts temporary session metadata tables (parse-time blob indices, cached TypeTree write plans,
        /// session string pool buckets, and arena slack) without discarding live project data.
        /// </summary>
        public long TrimSessionMetadataCaches()
        {
            long freed = TypeTreePool.TrimTemporaryCaches();
            SessionStrings.Compact();
            ProjectIndex?.Arena?.TrimExcess();
            return freed;
        }

        internal void OnSerializedFileMaterializedObjectsCleared(SerializedFile file)
        {
            ProjectIndex?.Arena?.ClearRealObjectsForSourceFile(file);
            LruCache.RemoveForSourceFile(file);
        }

        public void Clear(bool resetSharedState)
        {
            AdvanceSessionGeneration();
            TypeTreePool.Clear();
            SessionStrings.Clear();
            instanceShouldStopLoading = false;
            instanceMemoryPressureBypassed = false;

            if (resetSharedState)
            {
                DisableMemoryPressureCheck = false;
                ShouldStopLoading = false;
            }

            List<SerializedFile> filesToDispose;
            List<ManualResetEventSlim> eventsToDispose;
            List<BinaryReader> resourceReadersToDispose;
            List<Stream> streamsToDispose;
            DecompressedBundleCache? ownedDecompressionCache;

            lock (loadLock)
            {
                ownedDecompressionCache = OwnsDecompressionCache ? DecompressionCache : null;
                LazyLoading = false;
                ProjectRoot = null;
                inferredFileProjectRoot = null;
                TypeTreeStore.ClearLearnedTypeTrees();
                TypeTreeStore = new TypeTreeStore();
                LruCache.Clear();
                ProjectIndex.Clear();
                while (pendingAssetContainers.TryDequeue(out _))
                {
                }

                filesToDispose = new List<SerializedFile>(assetsFileList);
                assetsFileList.Clear();
                assetsFileList.TrimExcess();
                eventsToDispose = Files.Reset();
                resourceReadersToDispose = Resources.DetachResourceReaders();

                streamsToDispose = new List<Stream>();
                while (bundleStreams.TryTake(out var stream))
                {
                    if (stream != null)
                    {
                        streamsToDispose.Add(stream);
                    }
                }
                bundleStreams.Clear();

                InvalidateFileIndices();
                unityVersions.Reset();
                LastSkippedExternalDependencyCount = 0;
            }

            ClearDiagnostics();
            ownedDecompressionCache?.ReleaseInMemoryState();

            foreach (var assetsFile in filesToDispose)
            {
                assetsFile.ClearMaterializedObjects();
                try
                {
                    assetsFile.reader?.Close();
                }
                catch
                {
                }
            }

            foreach (var resourceReader in resourceReadersToDispose)
            {
                try
                {
                    resourceReader.Close();
                }
                catch
                {
                }
            }

            foreach (var eventHandle in eventsToDispose)
            {
                try
                {
                    eventHandle.Dispose();
                }
                catch
                {
                }
            }

            foreach (var stream in streamsToDispose)
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                }
            }

            try
            {
                CentralFileHandlePool.Default.TrimIdleHandles();
            }
            catch
            {
            }

            if (resetSharedState)
            {
                ChunkedCatalogVfsRegistry.ClearCachedReaders();
                TrimGlobalCaches();
            }
        }

        public void Dispose()
        {
            Dispose(resetSharedState: true);
        }

        public void Dispose(bool resetSharedState)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            Clear(resetSharedState);
            if (OwnsDecompressionCache)
            {
                DecompressionCache = null;
            }
            TypeTreePool.Dispose();
            SessionStrings.Dispose();

            Concurrency.Dispose();
        }

        internal void InvalidateFileIndices()
        {
            assetsFileIndexCache.Clear();
            Files.InvalidateIndices();
            FileListRevision = System.Threading.Interlocked.Increment(ref nextFileListRevision);
        }

        public void ClearLoadedFilesKeepIndex() => Files.ClearLoadedFilesKeepIndex();

        /// <summary>
        /// Selectively unloads the specified <see cref="SerializedFile"/> instances (such as files
        /// opened solely for a scene export) while keeping <see cref="ProjectIndex"/> intact and
        /// preserving any files protected by <paramref name="shouldKeepFile"/> or
        /// <see cref="ShouldKeepFileCallback"/>.
        /// </summary>
        public List<SerializedFile> UnloadSerializedFiles(
            IEnumerable<SerializedFile> filesToUnload,
            Func<SerializedFile, bool>? shouldKeepFile = null) =>
            Files.UnloadSerializedFiles(filesToUnload, shouldKeepFile);

        public async System.Threading.Tasks.Task IndexSingleFileInWorkerAsync(string filePath, bool highPriority = false) =>
            await indexWorker.IndexSingleFileInWorkerAsync(filePath, highPriority).ConfigureAwait(false);

        /// <summary>
        /// Optional zero-I/O callback invoked inside <see cref="IndexSingleFileInWorkerAsync"/>
        /// using the <see cref="SerializedFile"/>, <see cref="AssetBundle"/>, and <see cref="BuildSettings"/>
        /// already parsed in memory during lazy indexing.
        /// </summary>
        public Action<SerializedFile, AssetBundle?, BuildSettings?, bool>? OnLazySerializedFileIndexed { get; set; }

        public static void CollectSafeAssetBundleContainersForLazyIndex(
            AssetBundle? assetBundle,
            List<(PPtr<Object> PPtr, string Container)> containers)
        {
            foreach (var reference in AssetContainerProjection.CollectReferences(assetBundle))
            {
                containers.Add((reference.Pointer, reference.Path));
            }
        }

        public void ApplyIndexedAssetContainers(IEnumerable<AssetContainerReference> references, CancellationToken cancellationToken = default)
        {
            var arena = ProjectIndex.Arena;
            var projection = new AssetContainerProjection(arena);
            var pending = new List<AssetContainerReference>();
            while (pendingAssetContainers.TryDequeue(out var queued))
            {
                pending.Add(queued);
            }
            pending.AddRange(references);

            const int batchSize = 4096;
            var unresolved = new List<AssetContainerReference>();
            try
            {
                int offset = 0;
                while (offset < pending.Count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int end = Math.Min(offset + batchSize, pending.Count);
                    arena.ExecuteWriteLocked(
                        (Projection: projection, Pending: pending, Unresolved: unresolved, Start: offset, End: end, Token: cancellationToken),
                        static (writer, ctx) =>
                        {
                            for (int i = ctx.Start; i < ctx.End; i++)
                            {
                                ctx.Token.ThrowIfCancellationRequested();
                                var reference = ctx.Pending[i];
                                if (ctx.Projection.TryResolve(reference, out var key, out var container))
                                {
                                    if (!writer.ApplyContainer(key, container))
                                    {
                                        ctx.Unresolved.Add(reference);
                                    }
                                }
                            }
                        });
                    offset = end;
                }
            }
            finally
            {
                for (int i = 0; i < unresolved.Count; i++)
                {
                    pendingAssetContainers.Enqueue(unresolved[i]);
                }
            }
        }

        public static Object CreateObjectFromReader(ObjectReader objectReader) => AssetObjectFactory.CreateObjectFromReader(objectReader);

        public static Type GetObjectRuntimeType(ClassIDType classId) => AssetObjectFactory.GetObjectRuntimeType(classId);

        public static bool IsClassIdCompatibleWith<TObject>(ClassIDType classId) where TObject : Object =>
            AssetObjectFactory.IsClassIdCompatibleWith<TObject>(classId);

        internal static bool IsKnownResourceFileName(string? name)
        {
            return !string.IsNullOrEmpty(name)
                && (name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase));
        }

        public bool TryFindIndexedAssetByFileNameAndPathId(
            string? fileName,
            long pathId,
            out int arenaIndex,
            out ClassIDType type,
            out string uniqueId,
            out SourceOriginRecord origin)
        {
            return TryFindIndexedAssetForReference(null, null, fileName, pathId, out arenaIndex, out type, out uniqueId, out origin);
        }

        public bool TryFindIndexedAssetForReference(
            string? sourcePath,
            string? externalPath,
            string? fileName,
            long pathId,
            out int arenaIndex,
            out ClassIDType type,
            out string uniqueId,
            out SourceOriginRecord origin)
        {
            var arena = ProjectIndex?.Arena;
            if (arena != null && arena.TryGetIndexForReference(sourcePath, externalPath, fileName, pathId, out arenaIndex))
            {
                type = arena.GetType(arenaIndex);
                uniqueId = arena.GetUniqueId(arenaIndex);
                origin = arena.GetOrigin(arenaIndex);
                return true;
            }

            arenaIndex = -1;
            type = ClassIDType.UnknownType;
            uniqueId = string.Empty;
            origin = SourceOriginRecord.Empty;
            return false;
        }

        public Object? ResolveHandle(AssetHandle? handle) => ResolveHandle(handle, sharedLocalReader: null);

        public Object? ResolveHandle(AssetHandle? handle, FileReader? sharedLocalReader) =>
            materializer.ResolveHandle(handle, sharedLocalReader);

        /// <summary>
        /// Loads external TypeTree schemas from a .tpk package file, a .json schema file, or a directory
        /// containing .tpk/.json schemas into <see cref="TypeTreeStore"/> and immediately resolves TypeTrees
        /// across all currently loaded serialized files.
        /// </summary>
        public int LoadExternalTypeTreeSchema(string path) => externalTypeTrees.LoadExternalTypeTreeSchema(path);

        public static bool IsStandaloneSerializedFilePath(string? path) => ExternalTypeTreeLoader.IsStandaloneSerializedFilePath(path);

        public int EnsureLearnedTypeTreesForStrippedFiles(
            IReadOnlyList<SerializedFile>? files,
            IReadOnlyCollection<ClassIDType>? targetClassIds = null,
            Func<AssetHandle, string?>? resolveSourcePath = null) =>
            externalTypeTrees.EnsureLearnedTypeTreesForStrippedFiles(files, targetClassIds, resolveSourcePath);

        internal void ResolveExternalTypeTrees(IEnumerable<SerializedFile> filesBeingRead, LoadContext? context = null) =>
            externalTypeTrees.ResolveExternalTypeTrees(filesBeingRead, context == null ? RecordDiagnostic : context.AddDiagnostic);

        public static int GetConfiguredThreadCount(string environmentVariable, double defaultRatio) =>
            AssetLoadConcurrency.GetConfiguredThreadCount(environmentVariable, defaultRatio);

        public static int ComputeConfiguredThreadCount(
            string environmentVariable,
            double defaultRatio,
            int? processorCountOverride = null,
            string? environmentValueOverride = null) =>
            AssetLoadConcurrency.ComputeConfiguredThreadCount(environmentVariable, defaultRatio, processorCountOverride, environmentValueOverride);

        internal void ThrowIfMemoryPressureTooHighForInstance(string operation)
        {
            var useInstanceScopedFlags = InstanceMemoryPressureCallback != null || InstanceDisableMemoryPressureCheck.HasValue;
            AssetMemoryPressure.Check(
                operation,
                disableCheck: EffectiveDisableMemoryPressureCheck,
                callback: EffectiveMemoryPressureCallback,
                onContinue: () =>
                {
                    instanceMemoryPressureBypassed = true;
                    if (!useInstanceScopedFlags)
                    {
                        DisableMemoryPressureCheck = true;
                    }
                },
                onStopAndKeep: () =>
                {
                    instanceShouldStopLoading = true;
                    instanceMemoryPressureBypassed = true;
                    if (!useInstanceScopedFlags)
                    {
                        ShouldStopLoading = true;
                        DisableMemoryPressureCheck = true;
                    }
                });
        }

        public static void ThrowIfMemoryPressureTooHigh(string operation)
        {
            AssetMemoryPressure.Check(
                operation,
                disableCheck: DisableMemoryPressureCheck,
                callback: MemoryPressureCallback,
                onContinue: static () => DisableMemoryPressureCheck = true,
                onStopAndKeep: static () =>
                {
                    ShouldStopLoading = true;
                    DisableMemoryPressureCheck = true;
                });
        }

        public class AssetLruCache
        {
            public const long DefaultMaxByteBudget = 256L * 1024 * 1024;

            private sealed class LruEntry
            {
                public readonly AssetHandle Handle;
                public long EstimatedBytes;
                public bool IsProtected;
                public WeakReference<Object>? CachedObjectRef;
                public LinkedListNode<LruEntry>? Node;

                public LruEntry(AssetHandle handle, long estimatedBytes, Object? liveObject)
                {
                    Handle = handle;
                    EstimatedBytes = estimatedBytes;
                    if (liveObject != null)
                    {
                        CachedObjectRef = new WeakReference<Object>(liveObject);
                    }
                }
            }

            private int maxCapacity;
            private long maxByteBudget;
            private int probationMaxCapacity;
            private int protectedMaxCapacity;
            private long probationMaxByteBudget;
            private long protectedMaxByteBudget;
            private bool hasExplicitByteBudget;
            private long currentEstimatedBytes;
            private long probationBytes;
            private long protectedBytes;
            private readonly LinkedList<LruEntry> probationList = new LinkedList<LruEntry>();
            private readonly LinkedList<LruEntry> protectedList = new LinkedList<LruEntry>();
            private readonly Dictionary<string, LruEntry> map = new Dictionary<string, LruEntry>(StringComparer.Ordinal);
            private readonly Dictionary<string, int> pinCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly object cacheLock = new object();
            private int evictionSuspendCount;

            internal AssetHandleMaterializer? Materializer { get; set; }
            internal bool HasExplicitByteBudget => Volatile.Read(ref hasExplicitByteBudget);

            public AssetLruCache()
                : this(capacity: 0, DefaultMaxByteBudget)
            {
            }

            public AssetLruCache(long maxByteBudget)
                : this(capacity: 0, maxByteBudget)
            {
            }

            public AssetLruCache(int capacity)
                : this(capacity, DefaultMaxByteBudget)
            {
            }

            public AssetLruCache(int capacity, long maxByteBudget)
            {
                maxCapacity = capacity <= 0 ? int.MaxValue : capacity;
                this.maxByteBudget = Math.Max(0, maxByteBudget);
                RecomputeSegmentBudgetsUnlocked();
            }

            private void RecomputeSegmentBudgetsUnlocked()
            {
                if (maxCapacity == int.MaxValue)
                {
                    probationMaxCapacity = int.MaxValue;
                    protectedMaxCapacity = int.MaxValue;
                }
                else if (maxCapacity <= 1)
                {
                    probationMaxCapacity = maxCapacity;
                    protectedMaxCapacity = 0;
                }
                else
                {
                    probationMaxCapacity = Math.Clamp((int)Math.Round(maxCapacity * 0.25), 1, maxCapacity - 1);
                    protectedMaxCapacity = maxCapacity - probationMaxCapacity;
                }

                if (maxByteBudget <= 1)
                {
                    probationMaxByteBudget = maxByteBudget;
                    protectedMaxByteBudget = 0;
                }
                else
                {
                    probationMaxByteBudget = Math.Clamp((long)Math.Round(maxByteBudget * 0.25), 1L, maxByteBudget - 1L);
                    protectedMaxByteBudget = maxByteBudget - probationMaxByteBudget;
                }
            }

            public int MaxCapacity
            {
                get
                {
                    lock (cacheLock)
                    {
                        return maxCapacity;
                    }
                }
                set
                {
                    int evictedCount = 0;
                    long reclaimedBytes = 0;
                    lock (cacheLock)
                    {
                        maxCapacity = value <= 0 ? int.MaxValue : value;
                        RecomputeSegmentBudgetsUnlocked();
                        if (evictionSuspendCount == 0)
                        {
                            EvictOverBudgetUnlocked(keepAtLeastOne: false, out evictedCount, out reclaimedBytes);
                        }
                    }

                    EmitBatchedEvictionsAndDelta(evictedCount, reclaimedBytes);
                }
            }

            public int Count
            {
                get
                {
                    lock (cacheLock)
                    {
                        return map.Count;
                    }
                }
            }

            public long MaxByteBudget
            {
                get
                {
                    lock (cacheLock)
                    {
                        return maxByteBudget;
                    }
                }
                set
                {
                    int evictedCount = 0;
                    long reclaimedBytes = 0;
                    lock (cacheLock)
                    {
                        Volatile.Write(ref hasExplicitByteBudget, true);
                        maxByteBudget = Math.Max(0, value);
                        RecomputeSegmentBudgetsUnlocked();
                        if (evictionSuspendCount == 0)
                        {
                            EvictOverBudgetUnlocked(keepAtLeastOne: false, out evictedCount, out reclaimedBytes);
                        }
                    }

                    EmitBatchedEvictionsAndDelta(evictedCount, reclaimedBytes);
                }
            }

            internal void ApplyAdaptiveByteBudget(long byteBudget)
            {
                int evictedCount = 0;
                long reclaimedBytes = 0;
                lock (cacheLock)
                {
                    if (Volatile.Read(ref hasExplicitByteBudget))
                    {
                        return;
                    }
                    maxByteBudget = Math.Max(0, byteBudget);
                    RecomputeSegmentBudgetsUnlocked();
                    if (evictionSuspendCount == 0)
                    {
                        EvictOverBudgetUnlocked(keepAtLeastOne: false, out evictedCount, out reclaimedBytes);
                    }
                }

                EmitBatchedEvictionsAndDelta(evictedCount, reclaimedBytes);
            }

            public long EstimatedBytes
            {
                get
                {
                    lock (cacheLock)
                    {
                        return currentEstimatedBytes;
                    }
                }
            }

            public static long EstimateHandleBytes(AssetHandle handle)
            {
                if (handle == null)
                {
                    return 0;
                }

                var obj = handle.RealObject;
                if (obj == null)
                {
                    return 0;
                }

                if (obj is Mesh mesh)
                {
                    return mesh.EstimateTotalRetainedByteSize();
                }

                if (obj is AnimationClip clip)
                {
                    long clipBytes = Math.Max(512L, handle.ByteSize);
                    var muscleClip = clip.m_MuscleClip?.m_Clip;
                    if (muscleClip != null)
                    {
                        long arrayBytes = 0;
                        if (muscleClip.m_StreamedClip?.data != null)
                        {
                            arrayBytes += muscleClip.m_StreamedClip.data.LongLength * 4L;
                        }
                        if (muscleClip.m_DenseClip?.m_SampleArray != null)
                        {
                            arrayBytes += muscleClip.m_DenseClip.m_SampleArray.LongLength * 4L;
                        }
                        if (muscleClip.m_ConstantClip?.data != null)
                        {
                            arrayBytes += muscleClip.m_ConstantClip.data.LongLength * 4L;
                        }
                        if (arrayBytes > clipBytes)
                        {
                            clipBytes = arrayBytes;
                        }
                    }
                    return clipBytes;
                }

                if (obj is Shader shader)
                {
                    long blobBytes = shader.compressedBlob != null ? shader.compressedBlob.LongLength : 0L;
                    return Math.Max(4096L, Math.Max(blobBytes, handle.ByteSize));
                }

                if (obj is Texture2D tex)
                {
                    long rawBytes = tex.image_data != null
                        ? Math.Max(0L, Math.Max(tex.image_data.InMemoryByteCount, tex.image_data.LongSize))
                        : 0L;
                    long streamBytes = tex.m_StreamData != null ? Math.Max(0L, tex.m_StreamData.size) : 0L;
                    long extraBytes = (tex.m_PlatformBlob?.LongLength ?? 0L) + (tex.m_OriginalAssetGuid?.LongLength ?? 0L);
                    long baseBytes = Math.Max(rawBytes, streamBytes);
                    long totalBytes = baseBytes > long.MaxValue - extraBytes ? long.MaxValue : baseBytes + extraBytes;
                    return Math.Max(4096L, Math.Max(handle.ByteSize, totalBytes));
                }

                if (obj is AudioClip audio)
                {
                    long audioBytes = audio.m_AudioData != null
                        ? Math.Max(0L, Math.Max(audio.m_AudioData.InMemoryByteCount, audio.m_AudioData.LongSize))
                        : 0L;
                    long declaredBytes = Math.Max(0L, audio.m_Size);
                    return Math.Max(1024L, Math.Max(handle.ByteSize, Math.Max(audioBytes, declaredBytes)));
                }

                if (obj is VideoClip video)
                {
                    long videoBytes = video.m_VideoData != null
                        ? Math.Max(0L, Math.Max(video.m_VideoData.InMemoryByteCount, video.m_VideoData.LongSize))
                        : 0L;
                    long extBytes = video.m_ExternalResources != null ? Math.Max(0L, video.m_ExternalResources.m_Size) : 0L;
                    return Math.Max(1024L, Math.Max(handle.ByteSize, Math.Max(videoBytes, extBytes)));
                }

                if (obj is TerrainData terrain)
                {
                    long terrainBytes = 0L;
                    if (terrain.m_Heightmap != null)
                    {
                        terrainBytes += (terrain.m_Heightmap.m_Heights?.LongLength ?? 0L) * 2L;
                        terrainBytes += terrain.m_Heightmap.m_Holes?.LongLength ?? 0L;
                    }
                    if (terrain.m_DetailDatabase != null)
                    {
                        if (terrain.m_DetailDatabase.m_Patches != null)
                        {
                            for (int i = 0; i < terrain.m_DetailDatabase.m_Patches.Count; i++)
                            {
                                var patch = terrain.m_DetailDatabase.m_Patches[i];
                                if (patch != null)
                                {
                                    terrainBytes += patch.layerIndices?.LongLength ?? 0L;
                                    terrainBytes += patch.numberOfObjects?.LongLength ?? 0L;
                                }
                            }
                        }
                        if (terrain.m_DetailDatabase.m_TreeInstances != null)
                        {
                            terrainBytes += (long)terrain.m_DetailDatabase.m_TreeInstances.Count * 32L;
                        }
                    }
                    return Math.Max(1024L, Math.Max(handle.ByteSize, terrainBytes));
                }

                if (obj is Font font)
                {
                    long fontBytes = (font.m_FontData?.LongLength ?? 0L) + (long)font.m_CharacterRectCount * 44L;
                    return Math.Max(1024L, Math.Max(handle.ByteSize, fontBytes));
                }

                if (obj is TextAsset textAsset)
                {
                    long textBytes = (textAsset.m_Script?.LongLength ?? 0L) + (long)(textAsset.m_PathName?.Length ?? 0) * 2L;
                    return Math.Max(512L, Math.Max(handle.ByteSize, textBytes));
                }

                if (obj is AssetBundle bundle)
                {
                    long bundleBytes = ((long)(bundle.m_PreloadTable?.Length ?? 0) * 32L)
                        + ((long)(bundle.m_Container?.Length ?? 0) * 96L)
                        + ((long)(bundle.m_Dependencies?.Length ?? 0) * 48L)
                        + ((long)(bundle.m_SceneHashes?.Length ?? 0) * 64L);
                    return Math.Max(512L, Math.Max(handle.ByteSize, bundleBytes));
                }

                return Math.Max(512L, handle.ByteSize);
            }

            public void RecordAccess(AssetHandle handle)
            {
                RecordAccessCore(handle, expectedObject: null, requireExpectedObject: false);
            }

            internal void RecordLoadedAccess(AssetHandle handle, Object expectedObject)
            {
                if (expectedObject == null) return;
                RecordAccessCore(handle, expectedObject, requireExpectedObject: true);
            }

            private void RecordAccessCore(AssetHandle handle, Object? expectedObject, bool requireExpectedObject)
            {
                if (handle == null || string.IsNullOrEmpty(handle.UniqueID)) return;

                if (requireExpectedObject && handle.ArenaIndex < 0 && handle.SourceFile is { } sourceFile)
                {
                    if (!sourceFile.TryGetObject(handle.PathID, out var live) || !ReferenceEquals(live, expectedObject))
                    {
                        return;
                    }
                }

                Object? liveObject = requireExpectedObject ? expectedObject : handle.RealObject;
                bool isHit = false;
                bool needsEstimate = false;
                long residentDelta = 0;
                int evictedCount = 0;
                long evictedBytes = 0;

                lock (cacheLock)
                {
                    if (requireExpectedObject && !ReferenceEquals(handle.RealObject, expectedObject))
                    {
                        return;
                    }

                    if (map.TryGetValue(handle.UniqueID, out var entry))
                    {
                        if (entry.CachedObjectRef != null
                            && entry.CachedObjectRef.TryGetTarget(out var prevObj)
                            && ReferenceEquals(prevObj, liveObject))
                        {
                            isHit = true;
                            PromoteOrTouchUnlocked(entry);
                            if (evictionSuspendCount == 0)
                            {
                                EvictOverBudgetUnlocked(keepAtLeastOne: true, out evictedCount, out evictedBytes);
                            }
                        }
                        else
                        {
                            needsEstimate = true;
                        }
                    }
                    else
                    {
                        needsEstimate = true;
                    }
                }

                if (needsEstimate)
                {
                    long estimatedBytes = EstimateHandleBytes(handle);
                    lock (cacheLock)
                    {
                        if (requireExpectedObject && !ReferenceEquals(handle.RealObject, expectedObject))
                        {
                            return;
                        }

                        if (map.TryGetValue(handle.UniqueID, out var entry))
                        {
                            isHit = true;
                            long oldBytes = entry.EstimatedBytes;
                            entry.EstimatedBytes = estimatedBytes;
                            if (liveObject != null)
                            {
                                entry.CachedObjectRef = new WeakReference<Object>(liveObject);
                            }
                            else
                            {
                                entry.CachedObjectRef = null;
                            }

                            if (entry.IsProtected)
                            {
                                protectedBytes = AddSaturating(Math.Max(0L, protectedBytes - oldBytes), estimatedBytes);
                            }
                            else
                            {
                                probationBytes = AddSaturating(Math.Max(0L, probationBytes - oldBytes), estimatedBytes);
                            }

                            currentEstimatedBytes = AddSaturating(Math.Max(0L, currentEstimatedBytes - oldBytes), estimatedBytes);
                            residentDelta = estimatedBytes - oldBytes;
                            PromoteOrTouchUnlocked(entry);
                        }
                        else
                        {
                            var newEntry = new LruEntry(handle, estimatedBytes, liveObject);
                            newEntry.Node = probationList.AddFirst(newEntry);
                            map[handle.UniqueID] = newEntry;
                            probationBytes = AddSaturating(probationBytes, estimatedBytes);
                            currentEstimatedBytes = AddSaturating(currentEstimatedBytes, estimatedBytes);
                            residentDelta = estimatedBytes;
                        }

                        if (evictionSuspendCount == 0)
                        {
                            EvictOverBudgetUnlocked(keepAtLeastOne: true, out evictedCount, out evictedBytes);
                        }
                    }
                }

                if (isHit)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.MaterializedObject);
                }
                else
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.MaterializedObject);
                }

                long netResidentDelta = residentDelta - evictedBytes;
                if (evictedCount > 0)
                {
                    EmitBatchedEvictions(evictedCount, evictedBytes);
                }

                if (netResidentDelta != 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.MaterializedObject, null, netResidentDelta);
                }
            }

            private void PromoteOrTouchUnlocked(LruEntry entry)
            {
                if (entry.Node == null)
                {
                    return;
                }

                if (entry.IsProtected)
                {
                    if (!ReferenceEquals(protectedList.First, entry.Node))
                    {
                        protectedList.Remove(entry.Node);
                        protectedList.AddFirst(entry.Node);
                    }

                    DemoteProtectedOverflowUnlocked(entry);
                    return;
                }

                bool canPromote = protectedMaxCapacity > 0
                    && (maxByteBudget <= 0 || (protectedMaxByteBudget > 0 && entry.EstimatedBytes <= protectedMaxByteBudget));
                if (canPromote)
                {
                    probationList.Remove(entry.Node);
                    probationBytes = Math.Max(0L, probationBytes - entry.EstimatedBytes);
                    entry.IsProtected = true;
                    entry.Node = protectedList.AddFirst(entry);
                    protectedBytes = AddSaturating(protectedBytes, entry.EstimatedBytes);
                    DemoteProtectedOverflowUnlocked(entry);
                }
                else if (!ReferenceEquals(probationList.First, entry.Node))
                {
                    probationList.Remove(entry.Node);
                    probationList.AddFirst(entry.Node);
                }
            }

            private void DemoteProtectedOverflowUnlocked(LruEntry? keepProtected)
            {
                while ((protectedList.Count > protectedMaxCapacity
                        || (maxByteBudget > 0 && protectedBytes > protectedMaxByteBudget))
                       && protectedList.Last != null)
                {
                    var demoted = protectedList.Last.Value;
                    if (ReferenceEquals(demoted, keepProtected))
                    {
                        if (maxByteBudget > 0 && protectedBytes > protectedMaxByteBudget && demoted.EstimatedBytes > protectedMaxByteBudget)
                        {
                            protectedList.RemoveLast();
                            protectedBytes = Math.Max(0L, protectedBytes - demoted.EstimatedBytes);
                            demoted.IsProtected = false;
                            demoted.Node = probationList.AddFirst(demoted);
                            probationBytes = AddSaturating(probationBytes, demoted.EstimatedBytes);
                        }
                        break;
                    }

                    protectedList.RemoveLast();
                    protectedBytes = Math.Max(0L, protectedBytes - demoted.EstimatedBytes);
                    demoted.IsProtected = false;
                    demoted.Node = probationList.AddFirst(demoted);
                    probationBytes = AddSaturating(probationBytes, demoted.EstimatedBytes);
                }
            }

            private void RemoveEntryUnlocked(LruEntry entry)
            {
                if (entry.Node != null)
                {
                    if (entry.IsProtected)
                    {
                        protectedList.Remove(entry.Node);
                        protectedBytes = Math.Max(0L, protectedBytes - entry.EstimatedBytes);
                    }
                    else
                    {
                        probationList.Remove(entry.Node);
                        probationBytes = Math.Max(0L, probationBytes - entry.EstimatedBytes);
                    }

                    entry.Node = null;
                }

                map.Remove(entry.Handle.UniqueID);
                currentEstimatedBytes = Math.Max(0L, currentEstimatedBytes - entry.EstimatedBytes);
            }

            public void EvictToBudget(bool keepAtLeastOne = false)
            {
                int evictedCount = 0;
                long reclaimedBytes = 0;
                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0)
                    {
                        return;
                    }

                    EvictOverBudgetUnlocked(keepAtLeastOne: keepAtLeastOne, out evictedCount, out reclaimedBytes);
                }

                EmitBatchedEvictionsAndDelta(evictedCount, reclaimedBytes);
            }

            public int EvictOversizedEntriesExcept(string? protectedUniqueId)
            {
                int evicted = 0;
                long reclaimedBytes = 0;
                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0 || maxByteBudget <= 0)
                    {
                        return 0;
                    }

                    if (currentEstimatedBytes <= maxByteBudget)
                    {
                        RecomputeEstimatedBytesUnlocked();
                        if (currentEstimatedBytes <= maxByteBudget)
                        {
                            return 0;
                        }
                    }

                    evicted += EvictOversizedFromSegmentUnlocked(probationList, protectedUniqueId, ref reclaimedBytes);
                    if (currentEstimatedBytes > maxByteBudget)
                    {
                        evicted += EvictOversizedFromSegmentUnlocked(protectedList, protectedUniqueId, ref reclaimedBytes);
                    }

                    if (evicted >= 4096 || (evicted > 0 && map.Count == 0))
                    {
                        map.TrimExcess();
                    }
                }

                EmitBatchedEvictionsAndDelta(evicted, reclaimedBytes);
                return evicted;
            }

            private int EvictOversizedFromSegmentUnlocked(LinkedList<LruEntry> segment, string? protectedUniqueId, ref long reclaimedBytes)
            {
                int evicted = 0;
                var node = segment.Last;
                while (node != null && currentEstimatedBytes > maxByteBudget)
                {
                    var prev = node.Previous;
                    var entry = node.Value;
                    if ((!string.IsNullOrEmpty(protectedUniqueId)
                            && string.Equals(entry.Handle.UniqueID, protectedUniqueId, StringComparison.Ordinal))
                        || IsEntryPinnedUnlocked(entry.Handle))
                    {
                        node = prev;
                        continue;
                    }

                    if (!EvictHandle(entry.Handle))
                    {
                        node = prev;
                        continue;
                    }

                    long entryBytes = entry.EstimatedBytes;
                    RemoveEntryUnlocked(entry);
                    reclaimedBytes += entryBytes;
                    evicted++;
                    node = prev;
                }

                return evicted;
            }

            public IDisposable SuspendEviction()
            {
                lock (cacheLock)
                {
                    evictionSuspendCount++;
                }

                return new EvictionSuspension(this);
            }

            private void ResumeEviction()
            {
                int evictedCount = 0;
                long reclaimedBytes = 0;
                lock (cacheLock)
                {
                    if (evictionSuspendCount > 0)
                    {
                        evictionSuspendCount--;
                    }

                    if (evictionSuspendCount == 0)
                    {
                        EvictOverBudgetUnlocked(keepAtLeastOne: false, out evictedCount, out reclaimedBytes);
                    }
                }

                EmitBatchedEvictionsAndDelta(evictedCount, reclaimedBytes);
            }

            private static long AddSaturating(long left, long right)
            {
                if (left <= 0)
                {
                    return Math.Max(0L, right);
                }
                if (right <= 0)
                {
                    return left;
                }
                return left > long.MaxValue - right ? long.MaxValue : left + right;
            }

            private void RecomputeEstimatedBytesUnlocked()
            {
                long probTotal = 0;
                var node = probationList.First;
                while (node != null)
                {
                    long est = EstimateHandleBytes(node.Value.Handle);
                    node.Value.EstimatedBytes = est;
                    probTotal = AddSaturating(probTotal, est);
                    node = node.Next;
                }

                long protTotal = 0;
                node = protectedList.First;
                while (node != null)
                {
                    long est = EstimateHandleBytes(node.Value.Handle);
                    node.Value.EstimatedBytes = est;
                    protTotal = AddSaturating(protTotal, est);
                    node = node.Next;
                }

                probationBytes = probTotal;
                protectedBytes = protTotal;
                currentEstimatedBytes = AddSaturating(probTotal, protTotal);
            }

            private void EvictOverBudgetUnlocked(bool keepAtLeastOne, out int evicted, out long reclaimedBytes)
            {
                int minRemaining = keepAtLeastOne ? 1 : 0;
                evicted = 0;
                reclaimedBytes = 0;
                while (map.Count > maxCapacity
                    || (maxByteBudget > 0 && currentEstimatedBytes > maxByteBudget && map.Count > minRemaining))
                {
                    if (!EvictLastUnlocked(out long entryBytes))
                    {
                        break;
                    }
                    reclaimedBytes += entryBytes;
                    evicted++;
                }

                if (evicted >= 4096 || (evicted > 0 && map.Count == 0))
                {
                    map.TrimExcess();
                }
            }

            public IDisposable PinHandle(AssetHandle handle)
            {
                if (handle == null)
                {
                    throw new ArgumentNullException(nameof(handle));
                }

                if (string.IsNullOrEmpty(handle.UniqueID))
                {
                    throw new ArgumentException("Handle UniqueID must not be empty.", nameof(handle));
                }

                string uniqueId = handle.UniqueID;
                lock (cacheLock)
                {
                    if (pinCounts.TryGetValue(uniqueId, out int count))
                    {
                        pinCounts[uniqueId] = count + 1;
                    }
                    else
                    {
                        pinCounts[uniqueId] = 1;
                    }
                }

                return new PinLease(this, uniqueId);
            }

            public bool IsHandlePinned(AssetHandle handle)
            {
                if (handle == null || string.IsNullOrEmpty(handle.UniqueID))
                {
                    return false;
                }

                lock (cacheLock)
                {
                    return pinCounts.TryGetValue(handle.UniqueID, out int count) && count > 0;
                }
            }

            public int PinnedCount
            {
                get
                {
                    lock (cacheLock)
                    {
                        return pinCounts.Count;
                    }
                }
            }

            public int TrimUnpinnedToFraction(double retentionFraction)
            {
                if (!double.IsFinite(retentionFraction))
                {
                    throw new ArgumentOutOfRangeException(nameof(retentionFraction), retentionFraction, "Retention fraction must be finite.");
                }

                double clamped = Math.Clamp(retentionFraction, 0.0, 1.0);
                int evicted = 0;
                long reclaimedBytes = 0;
                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0 || map.Count == 0)
                    {
                        return 0;
                    }

                    if (clamped > 0.0)
                    {
                        RecomputeEstimatedBytesUnlocked();
                    }
                    long targetBytes = (long)Math.Floor(currentEstimatedBytes * clamped);
                    int targetCount = (int)Math.Floor(map.Count * clamped);

                    evicted += TrimSegmentToBudgetUnlocked(probationList, clamped, targetBytes, targetCount, ref reclaimedBytes);
                    evicted += TrimSegmentToBudgetUnlocked(protectedList, clamped, targetBytes, targetCount, ref reclaimedBytes);

                    if (evicted >= 1024 || (evicted > 0 && map.Count == 0))
                    {
                        map.TrimExcess();
                    }
                }

                EmitBatchedEvictionsAndDelta(evicted, reclaimedBytes);
                return evicted;
            }

            private int TrimSegmentToBudgetUnlocked(
                LinkedList<LruEntry> segment,
                double clamped,
                long targetBytes,
                int targetCount,
                ref long reclaimedBytes)
            {
                int evicted = 0;
                var node = segment.Last;
                while (node != null)
                {
                    bool withinBudget = clamped <= 0.0
                        ? false
                        : (currentEstimatedBytes > 0 ? currentEstimatedBytes <= targetBytes : map.Count <= targetCount);
                    if (withinBudget)
                    {
                        break;
                    }

                    var prev = node.Previous;
                    var entry = node.Value;
                    if (IsEntryPinnedUnlocked(entry.Handle))
                    {
                        node = prev;
                        continue;
                    }

                    if (!EvictHandle(entry.Handle))
                    {
                        node = prev;
                        continue;
                    }

                    long entryBytes = entry.EstimatedBytes;
                    RemoveEntryUnlocked(entry);
                    reclaimedBytes += entryBytes;
                    evicted++;
                    node = prev;
                }

                return evicted;
            }

            private bool IsEntryPinnedUnlocked(AssetHandle handle)
            {
                return !string.IsNullOrEmpty(handle.UniqueID)
                    && pinCounts.TryGetValue(handle.UniqueID, out int count)
                    && count > 0;
            }

            private void DecrementPin(string uniqueId)
            {
                lock (cacheLock)
                {
                    if (pinCounts.TryGetValue(uniqueId, out int count))
                    {
                        if (count <= 1)
                        {
                            pinCounts.Remove(uniqueId);
                        }
                        else
                        {
                            pinCounts[uniqueId] = count - 1;
                        }
                    }
                }
            }

            private bool EvictLastUnlocked(out long reclaimedBytes)
            {
                return EvictLastFromSegmentUnlocked(probationList, out reclaimedBytes)
                    || EvictLastFromSegmentUnlocked(protectedList, out reclaimedBytes);
            }

            private bool EvictLastFromSegmentUnlocked(LinkedList<LruEntry> segment, out long reclaimedBytes)
            {
                var node = segment.Last;
                while (node != null)
                {
                    var prev = node.Previous;
                    var entry = node.Value;
                    if (IsEntryPinnedUnlocked(entry.Handle))
                    {
                        node = prev;
                        continue;
                    }

                    if (!EvictHandle(entry.Handle))
                    {
                        node = prev;
                        continue;
                    }

                    reclaimedBytes = entry.EstimatedBytes;
                    RemoveEntryUnlocked(entry);
                    return true;
                }

                reclaimedBytes = 0;
                return false;
            }

            public void EvictLeastRecentlyUsed()
            {
                bool evicted;
                long reclaimedBytes;
                lock (cacheLock)
                {
                    evicted = EvictLastUnlocked(out reclaimedBytes);
                }

                if (evicted)
                {
                    EmitBatchedEvictionsAndDelta(1, reclaimedBytes);
                }
            }

            public void EvictCount(int count)
            {
                if (count <= 0)
                {
                    return;
                }

                int evicted = 0;
                long reclaimedBytes = 0;
                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0)
                    {
                        return;
                    }

                    for (int i = 0; i < count && map.Count > 0; i++)
                    {
                        if (!EvictLastUnlocked(out long entryBytes))
                        {
                            break;
                        }
                        reclaimedBytes += entryBytes;
                        evicted++;
                    }

                    if (evicted >= 1024 || (evicted > 0 && map.Count == 0))
                    {
                        map.TrimExcess();
                    }
                }

                EmitBatchedEvictionsAndDelta(evicted, reclaimedBytes);
            }

            private static void EmitBatchedEvictions(int evictedCount, long reclaimedBytes)
            {
                var registry = AssetStudio.Caching.CacheCoordinatorRegistry.Default;
                for (int i = 0; i < evictedCount; i++)
                {
                    registry.RecordEviction(AssetStudio.Caching.CacheCategory.MaterializedObject, null, i == 0 ? reclaimedBytes : 0);
                }
            }

            private static void EmitBatchedEvictionsAndDelta(int evictedCount, long reclaimedBytes)
            {
                if (evictedCount > 0)
                {
                    EmitBatchedEvictions(evictedCount, reclaimedBytes);
                }

                if (reclaimedBytes > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.MaterializedObject, null, -reclaimedBytes);
                }
            }

            public void Clear()
            {
                long freed;
                lock (cacheLock)
                {
                    freed = currentEstimatedBytes;
                    probationList.Clear();
                    protectedList.Clear();
                    map.Clear();
                    map.TrimExcess();
                    probationBytes = 0;
                    protectedBytes = 0;
                    currentEstimatedBytes = 0;
                }

                if (freed > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.MaterializedObject, null, -freed);
                }
            }

            public void RemoveUnloaded()
            {
                long freed = 0;
                lock (cacheLock)
                {
                    freed += RemoveUnloadedFromSegmentUnlocked(probationList);
                    freed += RemoveUnloadedFromSegmentUnlocked(protectedList);
                }

                if (freed > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.MaterializedObject, null, -freed);
                }
            }

            private long RemoveUnloadedFromSegmentUnlocked(LinkedList<LruEntry> segment)
            {
                long freed = 0;
                var node = segment.First;
                while (node != null)
                {
                    var next = node.Next;
                    var entry = node.Value;
                    var handle = entry.Handle;
                    if (handle.RealObject == null || handle.SourceFile == null)
                    {
                        freed += entry.EstimatedBytes;
                        RemoveEntryUnlocked(entry);
                    }
                    node = next;
                }

                return freed;
            }

            internal void RemoveForSourceFile(SerializedFile file)
            {
                if (file == null)
                {
                    return;
                }

                long freed = 0;
                lock (cacheLock)
                {
                    if (map.Count == 0)
                    {
                        return;
                    }

                    int removed = 0;
                    removed += RemoveForSourceFileFromSegmentUnlocked(probationList, file, ref freed);
                    removed += RemoveForSourceFileFromSegmentUnlocked(protectedList, file, ref freed);

                    if (removed >= 1024 || (removed > 0 && map.Count == 0))
                    {
                        map.TrimExcess();
                    }
                }

                if (freed > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.MaterializedObject, null, -freed);
                }
            }

            private int RemoveForSourceFileFromSegmentUnlocked(LinkedList<LruEntry> segment, SerializedFile file, ref long freed)
            {
                int removed = 0;
                var node = segment.First;
                while (node != null)
                {
                    var next = node.Next;
                    var entry = node.Value;
                    var handle = entry.Handle;
                    if (ReferenceEquals(handle.SourceFile, file) || handle.RealObject == null)
                    {
                        freed += entry.EstimatedBytes;
                        RemoveEntryUnlocked(entry);
                        removed++;
                    }
                    node = next;
                }

                return removed;
            }

            private bool EvictHandle(AssetHandle handle)
            {
                AssetHandleMaterializer.EvictionLease lease = default;
                var activeMaterializer = Materializer;
                if (activeMaterializer != null
                    && !activeMaterializer.TryBeginEviction(handle.SourceFile, handle.PathID, out lease))
                {
                    return false;
                }

                try
                {
                    lock (handle.SyncRoot)
                    {
                        var obj = handle.RealObject;
                        handle.RealObject = null;

                        if (handle.Tag is IAssetHandleTag tag)
                        {
                            tag.ClearAsset();
                        }

                        if (obj is Mesh mesh)
                        {
                            mesh.ReleaseProcessedData();
                        }

                        if (obj != null)
                        {
                            var assetsFile = handle.SourceFile;
                            if (assetsFile != null)
                            {
                                assetsFile.RemoveObject(obj);
                            }
                        }
                    }

                    return true;
                }
                finally
                {
                    lease.Dispose();
                }
            }

            private sealed class EvictionSuspension : IDisposable
            {
                private AssetLruCache? cache;

                public EvictionSuspension(AssetLruCache cache)
                {
                    this.cache = cache;
                }

                public void Dispose()
                {
                    var target = System.Threading.Interlocked.Exchange(ref cache, null);
                    target?.ResumeEviction();
                }
            }

            private sealed class PinLease : IDisposable
            {
                private AssetLruCache? cache;
                private readonly string uniqueId;

                public PinLease(AssetLruCache cache, string uniqueId)
                {
                    this.cache = cache;
                    this.uniqueId = uniqueId;
                }

                public void Dispose()
                {
                    var target = System.Threading.Interlocked.Exchange(ref cache, null);
                    target?.DecrementPin(uniqueId);
                }
            }
        }
    }
}

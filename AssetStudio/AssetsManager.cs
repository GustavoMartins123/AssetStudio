using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio.Containers;
using AssetStudio.Security;
using static AssetStudio.ImportHelper;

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

        private static void EvictLruCachesAcrossAllManagers(int count)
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

        public readonly AssetLruCache LruCache = new AssetLruCache(500, AssetLruCache.DefaultMaxByteBudget);

        public AssetsManager()
        {
            RegisterManager();
        }
        public const double DefaultLoadThreadRatio = 0.75;
        public const double DefaultReadThreadRatio = 0.75;
        public const double DefaultLazyLoadThreadRatio = 0.75;
        public const double DefaultLazyReadThreadRatio = 0.75;
        public const int MaxDefaultThreadCount = 16;
        private const int DefaultMemoryLimitPercent = 90;
        private static readonly ConcurrentDictionary<string, int> ConfiguredThreadCountCache = new ConcurrentDictionary<string, int>();
        private static readonly ConcurrentDictionary<string, int> ConfiguredThreadCountOrDefaultCache = new ConcurrentDictionary<string, int>();
        private static readonly int DefaultLazyLoadThreadCount = GetConfiguredThreadCount("ASSETSTUDIO_LAZY_LOAD_THREADS", DefaultLazyLoadThreadRatio);
        private static readonly int DefaultLazyReadThreadCount = GetConfiguredThreadCount("ASSETSTUDIO_LAZY_READ_THREADS", DefaultLazyReadThreadRatio);
        private static long lastGCCollectTime = 0;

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

        private bool EffectiveShouldStopLoading => instanceShouldStopLoading || ShouldStopLoading;

        private bool HasInstanceIsolationHooks =>
            InstanceDisableMemoryPressureCheck.HasValue
            || InstanceMemoryPressureCallback != null
            || InstanceShouldYieldForUserInteraction != null
            || InstanceLogger != null
            || InstanceProgress != null
            || InstanceCacheDirectory != null;

        private void ResetLoadRunState()
        {
            instanceShouldStopLoading = false;
            instanceMemoryPressureBypassed = false;
            if (!HasInstanceIsolationHooks && GetActiveManagerCount() <= 1)
            {
                DisableMemoryPressureCheck = false;
                ShouldStopLoading = false;
            }
        }

        private void LogInfo(string message)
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

        private void LogError(string message)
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

        private void LogError(string message, Exception e)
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

        private void ResetProgress()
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

        private void ReportProgress(int current, int total)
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
        /// <summary>TypeTrees loaded from extracted TypeTree data archives (Unity 6000.5+ ExtractTypeTree builds).</summary>
        public TypeTreeStore TypeTreeStore { get; private set; } = new TypeTreeStore();
        /// <summary>Project-scoped canonical pool deduplicating parsed TypeTrees and field strings without fixed caps.</summary>
        public TypeTreeCanonicalPool TypeTreePool { get; } = new TypeTreeCanonicalPool();

        private AssetReaderLimits readerLimits = AssetReaderLimits.Default;
        /// <summary>Configurable resource and recursion safety limits applied when reading containers, bundles, and TypeTrees.</summary>
        public AssetReaderLimits ReaderLimits
        {
            get => readerLimits;
            set => readerLimits = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Optional runtime memory budget and concurrency governor applied during bundle decompression,
        /// file I/O loading, and parallel asset reading.
        /// </summary>
        public MemoryBudgetTracker? MemoryBudget { get; set; }

        private readonly object diagnosticsLock = new object();
        private readonly object strippedTypeTreeLearningLock = new object();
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

        internal void RecordDiagnostic(AssetDiagnostic diagnostic)
        {
            if (diagnostic == null)
            {
                return;
            }

            lock (diagnosticsLock)
            {
                diagnostics.Add(diagnostic);
            }
        }

        private void RecordDiagnosticIfCurrent(LoadContext context, AssetDiagnostic diagnostic)
        {
            if (IsGenerationStale(context))
            {
                return;
            }

            RecordDiagnostic(diagnostic);
        }

        public event Action<AssetDiagnostic>? FileReadFailed;

        private void ReportFileReadFailure(LoadContext context, AssetDiagnostic diagnostic)
        {
            if (diagnostic.Severity != AssetDiagnosticSeverity.Error || IsGenerationStale(context))
            {
                return;
            }

            FileReadFailed?.Invoke(diagnostic);
        }

        private bool IsGenerationStale(LoadContext context) =>
            Interlocked.Read(ref sessionGeneration) != context.SessionGeneration;

        private bool IsCanceledOrSuperseded(LoadContext context) =>
            context.CancellationToken.IsCancellationRequested || IsGenerationStale(context);

        private void ThrowIfCanceledOrSuperseded(LoadContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (IsGenerationStale(context))
            {
                throw new OperationCanceledException("Load operation was superseded by a newer session generation.");
            }
        }

        private readonly object unityVersionInferenceLock = new object();
        private string inferredUnityVersion = "";

        internal ConcurrentDictionary<string, int> assetsFileIndexCache = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static int nextFileListRevision;
        internal int FileListRevision { get; private set; } = System.Threading.Interlocked.Increment(ref nextFileListRevision);
        internal ConcurrentDictionary<string, BinaryReader> resourceFileReaders = new ConcurrentDictionary<string, BinaryReader>(StringComparer.OrdinalIgnoreCase);
        internal ConcurrentDictionary<string, ConcurrentDictionary<string, BinaryReader>> bundleResourceFileReaders =
            new ConcurrentDictionary<string, ConcurrentDictionary<string, BinaryReader>>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        // Tracks every registered resource BinaryReader so Clear() disposes overwritten duplicates too.
        private readonly ConcurrentBag<BinaryReader> ownedResourceReaders = new ConcurrentBag<BinaryReader>();
        private readonly ConcurrentQueue<AssetContainerReference> pendingAssetContainers = new();

        private ConcurrentDictionary<string, byte> assetsFileListHash = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private ConcurrentDictionary<string, System.Threading.ManualResetEventSlim> assetsFileLoadEvents = new ConcurrentDictionary<string, System.Threading.ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);

        public readonly object loadLock = new object();
        private readonly object concurrencyGateLock = new object();
        private System.Threading.SemaphoreSlim? lazyLoadGate = new System.Threading.SemaphoreSlim(DefaultLazyLoadThreadCount);
        private System.Threading.SemaphoreSlim? lazyReadGate = new System.Threading.SemaphoreSlim(DefaultLazyReadThreadCount);
        private readonly List<System.Threading.SemaphoreSlim> retiredLazyGates = new List<System.Threading.SemaphoreSlim>();
        private int lazyLoadGateLimit = DefaultLazyLoadThreadCount;
        private int lazyReadGateLimit = DefaultLazyReadThreadCount;
        private int disposed;

        private static readonly AsyncLocal<ContainerExtractionBudget?> currentExtractionBudget = new AsyncLocal<ContainerExtractionBudget?>();

        private sealed class ContainerExtractionBudget
        {
            public const long MaxExpansionRatio = 1032;

            private readonly string _rootPath;
            private readonly long _rootLength;
            private readonly long _limit;
            private long _extractedBytes;
            private int _exhausted;

            private ContainerExtractionBudget(string rootPath, long rootLength)
            {
                _rootPath = rootPath;
                _rootLength = rootLength;
                _limit = rootLength > long.MaxValue / MaxExpansionRatio ? long.MaxValue : rootLength * MaxExpansionRatio;
            }

            public bool IsExhausted => Volatile.Read(ref _exhausted) != 0;

            public static ContainerExtractionBudget? For(FileReader reader)
            {
                var stream = reader.BaseStream;
                return stream.CanSeek ? new ContainerExtractionBudget(reader.FullPath, stream.Length) : null;
            }

            public void EnsureRoomFor(long bytes, string sourcePath)
            {
                if (bytes > 0 && bytes > _limit - Interlocked.Read(ref _extractedBytes))
                {
                    throw Exceeded(sourcePath);
                }
            }

            public void Add(long bytes, string sourcePath)
            {
                if (bytes > 0 && Interlocked.Add(ref _extractedBytes, bytes) > _limit)
                {
                    throw Exceeded(sourcePath);
                }
            }

            private InvalidDataException Exceeded(string sourcePath)
            {
                Volatile.Write(ref _exhausted, 1);
                return AssetLimitViolation.Create(
                    AssetDiagnosticCode.NestedVolumeExceeded,
                    AssetOperationStage.Decompression,
                    $"'{Path.GetFileName(_rootPath)}' would unpack to more than {MaxExpansionRatio} times its own size of {_rootLength} bytes while reading '{sourcePath}'. ZIP and GZip compression cannot expand real data that much; only archives that reuse their own content, such as zip bombs, do, so it was not unpacked further.",
                    sourcePath);
            }
        }

        private sealed class LoadContext
        {
            public readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();
            public readonly ConcurrentBag<string> ImportFiles = new ConcurrentBag<string>();
            public readonly ConcurrentBag<SerializedFile> LoadedAssetsFiles = new ConcurrentBag<SerializedFile>();
            public readonly ConcurrentDictionary<string, byte> ImportFilesHash = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            public readonly ConcurrentDictionary<string, byte> NoExistFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            public readonly ConcurrentBag<Stream> BundleStreams = new ConcurrentBag<Stream>();
            public readonly ConcurrentBag<Stream> TrackedBundleStreams = new ConcurrentBag<Stream>();
            public readonly ConcurrentBag<BinaryReader> IsolatedResourceReaders = new ConcurrentBag<BinaryReader>();
            public readonly ConcurrentBag<BinaryReader> TrackedResourceReaders = new ConcurrentBag<BinaryReader>();
            public readonly ConcurrentDictionary<string, byte> SkippedExternalFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            public readonly ConcurrentQueue<AssetDiagnostic> Diagnostics = new ConcurrentQueue<AssetDiagnostic>();
            public Action<AssetDiagnostic>? OnLoadError;
            public readonly bool IsolateStreams;
            public readonly bool AllowExternalCascadeGuard;
            public readonly bool SerializedFilesOnly;
            public readonly bool SkipDecompressionCache;
            public readonly bool LazyBlockDecompression;
            public readonly AssetReaderLimits Limits;
            public readonly CancellationToken CancellationToken;
            public readonly long SessionGeneration;
            public readonly bool TrackExplicitUnsupportedFiles;
            public readonly bool AllowCompanionResourceFiles;
            public readonly HashSet<string>? ExplicitInputPaths;
            public readonly Action<AssetDiagnostic>? OnDiagnostic;
            public readonly ILogger? LoggerOverride;
            public bool StrictInput { get; init; }
            public bool ReportFailures { get; init; }
            public string? ExplicitInput { get; init; }
            public Exception? FirstLoadError;
            public int LoadedTypeTreeArchivesCount;
            private long _nestedExtractedBytes;
            private long _inMemoryExtractedBytes;
            private const int MaxDetailedLogsPerErrorSignature = 64;
            private const int MaxDiagnosticsPerErrorSignature = 256;
            private readonly ConcurrentDictionary<(string Code, AssetOperationStage Stage, string Message), int> _errorSignatureCounts = new();

            public long NestedExtractedBytes => Interlocked.Read(ref _nestedExtractedBytes);

            public long InMemoryExtractedBytes => Interlocked.Read(ref _inMemoryExtractedBytes);

            public void AddInMemoryExtractedBytes(long bytes)
            {
                if (bytes > 0)
                {
                    Interlocked.Add(ref _inMemoryExtractedBytes, bytes);
                }
            }

            public void AddDiagnostic(AssetDiagnostic diagnostic)
            {
                if (diagnostic == null)
                {
                    return;
                }

                Diagnostics.Enqueue(diagnostic);
                OnDiagnostic?.Invoke(diagnostic);
            }

            public long AddNestedExtractedBytesOrThrow(long bytes, string sourcePath, AssetOperationStage stage = AssetOperationStage.Decompression)
            {
                if (bytes <= 0)
                {
                    return NestedExtractedBytes;
                }

                long updated = Interlocked.Add(ref _nestedExtractedBytes, bytes);
                if (updated > Limits.MaxNestedContainerExtractedBytes)
                {
                    throw AssetLimitViolation.Create(
                        AssetDiagnosticCode.NestedVolumeExceeded,
                        stage,
                        $"Cumulative extracted volume from nested containers ({updated} bytes) exceeds configured limit ({Limits.MaxNestedContainerExtractedBytes} bytes) while reading '{sourcePath}'.",
                        sourcePath);
                }

                return updated;
            }

            public void ReportLoadError(
                string message,
                Exception error,
                string? filePath = null,
                AssetOperationStage defaultStage = AssetOperationStage.Read,
                string? engineVersion = null,
                long? byteOffset = null)
            {
                var diagnostic = CreateDiagnosticFromException(
                    error,
                    filePath,
                    defaultStage,
                    engineVersion: engineVersion,
                    byteOffset: byteOffset);
                var signature = (diagnostic.Code, diagnostic.Stage, diagnostic.Message);
                int occurrence = _errorSignatureCounts.AddOrUpdate(signature, 1, static (_, count) => count + 1);

                if (occurrence <= MaxDetailedLogsPerErrorSignature)
                {
                    if (LoggerOverride != null)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine(message);
                        sb.AppendLine(error.ToString());
                        LoggerOverride.Log(LoggerEvent.Error, sb.ToString());
                    }
                    else
                    {
                        Logger.Error(message, error);
                    }
                }
                else if (occurrence == MaxDetailedLogsPerErrorSignature + 1)
                {
                    var suppressionMessage = $"Suppressing detailed stack traces for repeated load error [{diagnostic.Code}] ({diagnostic.Message}).";
                    if (LoggerOverride != null)
                    {
                        LoggerOverride.Log(LoggerEvent.Warning, suppressionMessage);
                    }
                    else
                    {
                        Logger.Warning(suppressionMessage);
                    }
                }

                if (occurrence <= MaxDiagnosticsPerErrorSignature)
                {
                    AddDiagnostic(diagnostic);
                }
                else if (occurrence == MaxDiagnosticsPerErrorSignature + 1)
                {
                    AddDiagnostic(new AssetDiagnostic(
                        diagnostic.Code,
                        diagnostic.Stage,
                        AssetDiagnosticSeverity.Warning,
                        $"Additional repeated load errors suppressed for [{diagnostic.Code}]: {diagnostic.Message}",
                        FilePath: filePath,
                        EngineVersion: engineVersion));
                }

                OnLoadError?.Invoke(diagnostic);
                if (ReportFailures)
                    Interlocked.CompareExchange(ref FirstLoadError,
                        new InvalidDataException($"{message}: {error.Message}", error), null);
            }

            public readonly object CascadePromptLock = new object();
            public int TotalCount;
            public int EnqueuedExternalCount;
            public int CascadeDecision; // 0 = undecided, 1 = allow, -1 = stop
            private System.Threading.Tasks.TaskCompletionSource<bool> _queueChangedTcs =
                new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

            public System.Threading.Tasks.Task GetQueueChangedTask()
            {
                return Volatile.Read(ref _queueChangedTcs).Task;
            }

            public void SignalQueueChanged()
            {
                var next = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                var previous = Interlocked.Exchange(ref _queueChangedTcs, next);
                previous.TrySetResult(true);
            }

            public LoadContext(
                int totalCount,
                bool isolateStreams = false,
                bool allowExternalCascadeGuard = false,
                bool serializedFilesOnly = false,
                bool skipDecompressionCache = false,
                bool lazyBlockDecompression = false,
                AssetReaderLimits? limits = null,
                CancellationToken cancellationToken = default,
                long sessionGeneration = 0,
                bool trackExplicitUnsupportedFiles = false,
                bool allowCompanionResourceFiles = false,
                HashSet<string>? explicitInputPaths = null,
                Action<AssetDiagnostic>? onDiagnostic = null,
                ILogger? loggerOverride = null)
            {
                TotalCount = totalCount;
                IsolateStreams = isolateStreams;
                AllowExternalCascadeGuard = allowExternalCascadeGuard;
                SerializedFilesOnly = serializedFilesOnly;
                SkipDecompressionCache = skipDecompressionCache;
                LazyBlockDecompression = lazyBlockDecompression;
                Limits = limits ?? AssetReaderLimits.Default;
                CancellationToken = cancellationToken;
                SessionGeneration = sessionGeneration;
                TrackExplicitUnsupportedFiles = trackExplicitUnsupportedFiles;
                AllowCompanionResourceFiles = allowCompanionResourceFiles;
                ExplicitInputPaths = explicitInputPaths;
                OnDiagnostic = onDiagnostic;
                LoggerOverride = loggerOverride;
            }
        }

        private static AssetDiagnostic CreateDiagnosticFromException(
            Exception error,
            string? filePath,
            AssetOperationStage defaultStage,
            long? objectPathId = null,
            ClassIDType? assetType = null,
            string? engineVersion = null,
            long? byteOffset = null)
        {
            if (AssetLimitViolation.TryExtract(error, out var limitCode, out var limitStage, out var limitPath, out var limitOffset))
            {
                return new AssetDiagnostic(
                    limitCode,
                    limitStage,
                    AssetDiagnosticSeverity.Error,
                    error.Message,
                    FilePath: limitPath ?? filePath,
                    ObjectPathId: objectPathId,
                    AssetType: assetType,
                    EngineVersion: engineVersion,
                    ByteOffset: limitOffset ?? byteOffset);
            }

            if (error is OperationCanceledException)
            {
                return new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    defaultStage,
                    AssetDiagnosticSeverity.Info,
                    string.IsNullOrWhiteSpace(error.Message) ? "Operation was canceled." : error.Message,
                    FilePath: filePath,
                    ObjectPathId: objectPathId,
                    AssetType: assetType,
                    EngineVersion: engineVersion,
                    ByteOffset: byteOffset);
            }

            string code;
            AssetOperationStage stage = defaultStage;
            string message = string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message;

            if (error is NotSupportedException)
            {
                code = message.Contains("version", StringComparison.OrdinalIgnoreCase)
                    && !message.Contains("UnityArchive", StringComparison.OrdinalIgnoreCase)
                    ? AssetDiagnosticCode.VersionIncompatible
                    : AssetDiagnosticCode.FormatUnsupported;
            }
            else if (error is EndOfStreamException)
            {
                code = AssetDiagnosticCode.ReadTruncated;
            }
            else if (error is IOException)
            {
                if (message.Contains("Unsupported compression", StringComparison.OrdinalIgnoreCase))
                {
                    code = AssetDiagnosticCode.FormatUnsupported;
                    stage = AssetOperationStage.Decompression;
                }
                else if (defaultStage == AssetOperationStage.Decompression
                    || message.Contains("decompression", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("Lz4", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("Zstd", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("LZMA", StringComparison.OrdinalIgnoreCase))
                {
                    code = AssetDiagnosticCode.DecompressCorrupt;
                    stage = AssetOperationStage.Decompression;
                }
                else
                {
                    code = AssetDiagnosticCode.ReadFailed;
                }
            }
            else if (error is InvalidDataException)
            {
                if (message.Contains("TypeTree", StringComparison.OrdinalIgnoreCase)
                    && message.Contains("depth", StringComparison.OrdinalIgnoreCase))
                {
                    code = AssetDiagnosticCode.TypeTreeDepthExceeded;
                    stage = AssetOperationStage.Decoding;
                }
                else if (message.Contains("TypeTree", StringComparison.OrdinalIgnoreCase)
                    && (message.Contains("missing", StringComparison.OrdinalIgnoreCase) || message.Contains("empty", StringComparison.OrdinalIgnoreCase)))
                {
                    code = AssetDiagnosticCode.TypeTreeMissing;
                    stage = AssetOperationStage.Decoding;
                }
                else if ((message.Contains("limit", StringComparison.OrdinalIgnoreCase) || message.Contains("expansion", StringComparison.OrdinalIgnoreCase))
                    && (defaultStage == AssetOperationStage.Decompression
                        || message.Contains("LZ4", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("Zstd", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("LZMA", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("decompressed", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("uncompressed", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("blocks info", StringComparison.OrdinalIgnoreCase)))
                {
                    code = AssetDiagnosticCode.DecompressLimitExceeded;
                    stage = AssetOperationStage.Decompression;
                }
                else if (message.Contains("range", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("bounds", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("offset", StringComparison.OrdinalIgnoreCase))
                {
                    code = AssetDiagnosticCode.ObjectBoundsExceeded;
                }
                else
                {
                    code = defaultStage == AssetOperationStage.Decompression
                        ? AssetDiagnosticCode.DecompressCorrupt
                        : defaultStage == AssetOperationStage.Decoding
                            ? AssetDiagnosticCode.DecodeFailed
                            : AssetDiagnosticCode.ReadFailed;
                }
            }
            else
            {
                code = defaultStage == AssetOperationStage.Decoding
                    ? AssetDiagnosticCode.DecodeFailed
                    : AssetDiagnosticCode.ReadFailed;
            }

            return new AssetDiagnostic(
                code,
                stage,
                AssetDiagnosticSeverity.Error,
                message,
                FilePath: filePath,
                ObjectPathId: objectPathId,
                AssetType: assetType,
                EngineVersion: engineVersion,
                ByteOffset: byteOffset);
        }

        private static string NormalizeResourceKey(string value)
        {
            return value.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        }

        private static string BuildSafeContainerPath(string? baseDirectory, string? entryPath)
        {
            var baseDir = baseDirectory ?? string.Empty;
            var safeSegments = (entryPath ?? string.Empty)
                .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(seg => seg != "." && seg != ".." && !seg.Contains(':'))
                .ToArray();
            if (safeSegments.Length == 0)
            {
                return Path.Combine(baseDir, "unnamed");
            }

            return Path.Combine(baseDir, Path.Combine(safeSegments));
        }

        private static bool IsPathWithinDirectory(string? candidatePath, string? directoryPath)
        {
            if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(directoryPath))
            {
                return false;
            }

            try
            {
                var fullCandidate = Path.GetFullPath(candidatePath);
                var fullDirectory = Path.GetFullPath(directoryPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return fullCandidate.StartsWith(fullDirectory, comparison);
            }
            catch
            {
                return false;
            }
        }

        private static string? NormalizeBundleOwnerKey(string? bundleOriginalPath)
        {
            if (string.IsNullOrWhiteSpace(bundleOriginalPath))
            {
                return null;
            }

            try
            {
                return ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(bundleOriginalPath);
            }
            catch
            {
                return NormalizeResourceKey(bundleOriginalPath);
            }
        }

        internal bool TryGetBundleScopedResourceReader(
            string? bundleOriginalPath,
            string normalizedPath,
            string resourceFileName,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader)
        {
            reader = null;
            var ownerKey = NormalizeBundleOwnerKey(bundleOriginalPath);
            if (ownerKey == null)
            {
                return false;
            }

            if (TryLookupScopedReader(ownerKey, normalizedPath, resourceFileName, out reader))
            {
                return true;
            }

            // For archive virtual paths (e.g. game.apk!assets/bin/Data/data.unity3d),
            // also resolve sibling resources registered under the archive's directory scope or root scope.
            if (ArchiveContainerReader.TrySplitVirtualPath(ownerKey, out var archiveOwner, out var entryPath))
            {
                int lastSlash = entryPath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    var siblingDirOwner = NormalizeBundleOwnerKey(
                        ArchiveContainerReader.FormatVirtualPath(archiveOwner, entryPath.Substring(0, lastSlash)));
                    if (siblingDirOwner != null
                        && !string.Equals(siblingDirOwner, ownerKey, StringComparison.Ordinal)
                        && TryLookupScopedReader(siblingDirOwner, normalizedPath, resourceFileName, out reader))
                    {
                        return true;
                    }
                }

                var archiveOwnerKey = NormalizeBundleOwnerKey(archiveOwner);
                if (archiveOwnerKey != null && TryLookupScopedReader(archiveOwnerKey, normalizedPath, resourceFileName, out reader))
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryLookupScopedReader(
            string ownerKey,
            string normalizedPath,
            string resourceFileName,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader)
        {
            reader = null;
            if (!bundleResourceFileReaders.TryGetValue(ownerKey, out var scopedReaders))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(normalizedPath) && scopedReaders.TryGetValue(normalizedPath, out var directReader))
            {
                reader = directReader;
                return true;
            }

            if (!string.IsNullOrEmpty(resourceFileName) && scopedReaders.TryGetValue(resourceFileName, out var namedReader))
            {
                reader = namedReader;
                return true;
            }

            return false;
        }

        public void RegisterResourceFileReader(BinaryReader? reader, params string?[] keys)
        {
            RegisterResourceFileReader(reader, context: null, bundleOwnerPath: null, keys);
        }

        private void RegisterResourceFileReader(BinaryReader? reader, LoadContext? context, string? bundleOwnerPath, params string?[] keys)
        {
            if (reader == null)
            {
                return;
            }

            if (context != null && context.IsolateStreams)
            {
                context.IsolatedResourceReaders.Add(reader);
                return;
            }

            void StoreKeys()
            {
                var ownerKey = NormalizeBundleOwnerKey(bundleOwnerPath);
                ConcurrentDictionary<string, BinaryReader>? scopedReaders = ownerKey != null
                    ? bundleResourceFileReaders.GetOrAdd(ownerKey, static _ => new ConcurrentDictionary<string, BinaryReader>(StringComparer.OrdinalIgnoreCase))
                    : null;

                foreach (var key in keys)
                {
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    resourceFileReaders[key] = reader;
                    var normalizedKey = NormalizeResourceKey(key);
                    resourceFileReaders[normalizedKey] = reader;

                    if (scopedReaders != null)
                    {
                        scopedReaders[key] = reader;
                        scopedReaders[normalizedKey] = reader;
                        var leafName = Path.GetFileName(normalizedKey);
                        if (!string.IsNullOrEmpty(leafName))
                        {
                            scopedReaders[leafName] = reader;
                        }
                    }
                }
            }

            if (context != null)
            {
                lock (loadLock)
                {
                    if (IsCanceledOrSuperseded(context))
                    {
                        try { reader.Close(); } catch { }
                        return;
                    }

                    context.TrackedResourceReaders.Add(reader);
                    ownedResourceReaders.Add(reader);
                    StoreKeys();
                }
                return;
            }

            ownedResourceReaders.Add(reader);
            StoreKeys();
        }

        private void DisposeResourceReaders()
        {
            var disposed = new HashSet<BinaryReader>(ReferenceEqualityComparer.Instance);
            while (ownedResourceReaders.TryTake(out var ownedReader))
            {
                if (ownedReader != null && disposed.Add(ownedReader))
                {
                    ownedReader.Close();
                }
            }

            foreach (var resourceFileReader in resourceFileReaders)
            {
                if (resourceFileReader.Value != null && disposed.Add(resourceFileReader.Value))
                {
                    resourceFileReader.Value.Close();
                }
            }

            foreach (var scoped in bundleResourceFileReaders)
            {
                foreach (var entry in scoped.Value)
                {
                    if (entry.Value != null && disposed.Add(entry.Value))
                    {
                        entry.Value.Close();
                    }
                }
            }

            resourceFileReaders.Clear();
            bundleResourceFileReaders.Clear();
            ownedResourceReaders.Clear();
        }

        private System.Threading.ManualResetEventSlim GetAssetsFileLoadEvent(string? fileName)
        {
            return assetsFileLoadEvents.GetOrAdd(fileName ?? string.Empty, _ => new System.Threading.ManualResetEventSlim(false));
        }

        public bool WaitForAssetsFileLoaded(string? fileName, int timeoutMilliseconds)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }

            if (TryFindSerializedFile(fileName, Path.IsPathFullyQualified(fileName) ? fileName : null, out _))
            {
                return true;
            }

            if (assetsFileLoadEvents.TryGetValue(fileName, out var eventHandle))
            {
                return eventHandle.Wait(timeoutMilliseconds);
            }

            return false;
        }

        public SerializedFile[] SnapshotAssetsFiles()
        {
            lock (loadLock)
            {
                return assetsFileList.ToArray();
            }
        }

        public bool TryFindSerializedFile(string? serializedFileName, string? originalPath, out SerializedFile result)
        {
            lock (loadLock)
            {
                result = null!;
                if (!string.IsNullOrEmpty(originalPath))
                {
                    var leaf = Path.GetFileName(serializedFileName);
                    result = assetsFileList.FirstOrDefault(file =>
                        (string.IsNullOrEmpty(leaf) || string.Equals(file.fileName, leaf, StringComparison.OrdinalIgnoreCase))
                        && (IsSameAssetSource(file.originalPath, originalPath) || IsSameAssetSource(file.fullName, originalPath)))!;
                    if (result != null)
                    {
                        return true;
                    }
                }

                if (string.IsNullOrEmpty(originalPath) && !string.IsNullOrEmpty(serializedFileName))
                {
                    result = assetsFileList.FirstOrDefault(file =>
                        string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))!;
                }
            }

            return result != null;
        }

        private static string NormalizeInputPathKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static string? TryGetPhysicalDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                string physical = ArchiveContainerReader.TrySplitVirtualPath(path, out string containerPath, out _)
                    ? containerPath
                    : path;
                return Path.GetDirectoryName(Path.GetFullPath(physical));
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSameAssetSource(string? left, string? right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            {
                return false;
            }

            try
            {
                return string.Equals(
                    ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(left),
                    ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(right),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
        }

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
            await LoadFilesAsync(false, files, CancellationToken.None);
        }

        public async System.Threading.Tasks.Task LoadFilesAsync(string?[] files, CancellationToken cancellationToken)
        {
            await LoadFilesAsync(false, files, cancellationToken);
        }

        public AssetOperationResult<int> LoadFilesWithResult(string[] files, CancellationToken cancellationToken = default)
        {
            return LoadFilesWithResultAsync(files, cancellationToken).GetAwaiter().GetResult();
        }

        public async System.Threading.Tasks.Task<AssetOperationResult<int>> LoadFilesWithResultAsync(string[] files, CancellationToken cancellationToken = default)
        {
            long startGeneration = SessionGeneration;
            if (cancellationToken.IsCancellationRequested)
            {
                var cancelDiag = new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Info,
                    "File load was canceled before starting.");
                RecordDiagnostic(cancelDiag);
                return AssetOperationResult<int>.Canceled(new[] { cancelDiag }, value: 0);
            }

            ResetLoadRunState();
            if (files == null || files.Length == 0)
            {
                return AssetOperationResult<int>.Succeeded(0);
            }

            var nonEmptyFiles = files.Where(f => !string.IsNullOrWhiteSpace(f)).ToArray();
            if (nonEmptyFiles.Length == 0)
            {
                return AssetOperationResult<int>.Succeeded(0);
            }

            var path = TryGetPhysicalDirectory(nonEmptyFiles[0]);
            lock (loadLock)
            {
                if (Interlocked.Read(ref sessionGeneration) == startGeneration && string.IsNullOrEmpty(ProjectRoot))
                {
                    ProjectRoot = inferredFileProjectRoot = path;
                }
            }

            var dirComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var dir in nonEmptyFiles
                .Where(static f => !ArchiveContainerReader.TrySplitVirtualPath(f, out _, out _))
                .Select(static f => TryGetPhysicalDirectory(f))
                .Where(static d => !string.IsNullOrEmpty(d))
                .Select(static d => d!)
                .Distinct(dirComparer))
            {
                if (cancellationToken.IsCancellationRequested || Interlocked.Read(ref sessionGeneration) != startGeneration)
                {
                    var cancelDiag = new AssetDiagnostic(
                        AssetDiagnosticCode.OperationCanceled,
                        AssetOperationStage.Read,
                        AssetDiagnosticSeverity.Info,
                        "File load was canceled before opening files.");
                    if (Interlocked.Read(ref sessionGeneration) == startGeneration)
                    {
                        RecordDiagnostic(cancelDiag);
                    }
                    return AssetOperationResult<int>.Canceled(new[] { cancelDiag }, value: 0);
                }

                MergeSplitAssets(dir);
            }

            var toReadFile = ProcessingSplitFiles(nonEmptyFiles);
            var explicitPaths = new HashSet<string>(
                toReadFile.Select(NormalizeInputPathKey),
                dirComparer);

            return await LoadWithResultCoreAsync(
                toReadFile,
                highPriority: false,
                allowAutoDependencies: AutoLoadCatalogDependencies && !LazyLoading,
                allowExternalCascadeGuard: !LazyLoading,
                serializedFilesOnly: false,
                skipDecompressionCache: false,
                explicitInput: toReadFile.Length == 1 ? toReadFile[0] : null,
                trackExplicitUnsupportedFiles: true,
                allowCompanionResourceFiles: toReadFile.Length > 1,
                explicitInputPaths: explicitPaths,
                startGeneration: startGeneration,
                cancellationToken: cancellationToken,
                lazyBlockDecompression: LazyLoading);
        }

        public async System.Threading.Tasks.Task LoadFilesForConnectionsAsync(params string?[] files)
        {
            ResetLoadRunState();
            if (files == null || files.Length == 0)
            {
                return;
            }

            var nonEmptyFiles = files.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!).ToArray();
            if (nonEmptyFiles.Length == 0)
            {
                return;
            }

            var path = TryGetPhysicalDirectory(nonEmptyFiles[0]);
            if (string.IsNullOrEmpty(ProjectRoot))
            {
                ProjectRoot = inferredFileProjectRoot = path;
            }

            var dirComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var dir in nonEmptyFiles
                .Where(static f => f.EndsWith(".split0", StringComparison.OrdinalIgnoreCase) && !ArchiveContainerReader.TrySplitVirtualPath(f, out _, out _))
                .Select(static f => TryGetPhysicalDirectory(f))
                .Where(static d => !string.IsNullOrEmpty(d))
                .Select(static d => d!)
                .Distinct(dirComparer))
            {
                MergeSplitAssets(dir);
            }

            var toReadFile = ProcessingSplitFiles(nonEmptyFiles);
            await LoadAsync(
                toReadFile,
                highPriority: false,
                allowAutoDependencies: false,
                allowExternalCascadeGuard: false,
                serializedFilesOnly: true,
                skipDecompressionCache: true,
                lazyBlockDecompression: LazyLoading);
        }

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

        private async System.Threading.Tasks.Task LoadFilesAsync(
            bool highPriority,
            string?[] files,
            CancellationToken cancellationToken = default,
            bool includeCatalogDependenciesWhenLazy = false,
            bool? lazyBlockDecompression = null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                RecordDiagnostic(new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Info,
                    "File load was canceled before starting."));
                cancellationToken.ThrowIfCancellationRequested();
            }

            ResetLoadRunState();
            if (files == null || files.Length == 0)
            {
                return;
            }
            var nonEmptyFiles = files.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!).ToArray();
            if (nonEmptyFiles.Length == 0)
            {
                return;
            }
            long startGeneration = SessionGeneration;
            var path = TryGetPhysicalDirectory(nonEmptyFiles[0]);
            lock (loadLock)
            {
                if (Interlocked.Read(ref sessionGeneration) == startGeneration && string.IsNullOrEmpty(ProjectRoot))
                {
                    ProjectRoot = inferredFileProjectRoot = path;
                }
            }
            // In Lazy preview loads for non-split files, skip scanning the entire bundle directory for *.split0
            // on every single asset click (cold folder indexing already merges split assets upfront).
            var shouldScanSplitAssets = !LazyLoading
                || !highPriority
                || nonEmptyFiles.Any(static f => f.EndsWith(".split0", StringComparison.OrdinalIgnoreCase));
            if (shouldScanSplitAssets)
            {
                var dirComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                foreach (var dir in nonEmptyFiles
                    .Where(static f => !ArchiveContainerReader.TrySplitVirtualPath(f, out _, out _))
                    .Select(static f => TryGetPhysicalDirectory(f))
                    .Where(static d => !string.IsNullOrEmpty(d))
                    .Select(static d => d!)
                    .Distinct(dirComparer))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        RecordDiagnostic(new AssetDiagnostic(
                            AssetDiagnosticCode.OperationCanceled,
                            AssetOperationStage.Read,
                            AssetDiagnosticSeverity.Info,
                            "File load was canceled before opening files."));
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    MergeSplitAssets(dir);
                }
            }
            var toReadFile = ProcessingSplitFiles(nonEmptyFiles);
            await LoadAsync(
                toReadFile,
                highPriority,
                allowAutoDependencies: AutoLoadCatalogDependencies && (!LazyLoading || includeCatalogDependenciesWhenLazy),
                allowExternalCascadeGuard: !LazyLoading,
                explicitInput: toReadFile.Length == 1 ? toReadFile[0] : null,
                cancellationToken: cancellationToken,
                startGeneration: startGeneration,
                lazyBlockDecompression: lazyBlockDecompression ?? LazyLoading);
        }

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
            await LoadFolderAsync(path, CancellationToken.None);
        }

        public async System.Threading.Tasks.Task LoadFolderAsync(string path, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                RecordDiagnostic(new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Info,
                    "Folder load was canceled before starting.",
                    FilePath: path));
                cancellationToken.ThrowIfCancellationRequested();
            }

            ResetLoadRunState();
            long startGeneration = SessionGeneration;
            lock (loadLock)
            {
                if (Interlocked.Read(ref sessionGeneration) == startGeneration && string.IsNullOrEmpty(ProjectRoot))
                {
                    ProjectRoot = Path.GetFullPath(path);
                    inferredFileProjectRoot = null;
                }
            }
            MergeSplitAssets(path, true);
            if (cancellationToken.IsCancellationRequested)
            {
                RecordDiagnostic(new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Info,
                    "Folder load was canceled before enumerating files.",
                    FilePath: path));
                cancellationToken.ThrowIfCancellationRequested();
            }
            var files = ExpandChunkedVfsFolderFiles(Path.GetFullPath(path), ImportHelper.GetFilesSafe(path, "*.*", true), cancellationToken);
            var toReadFile = ProcessingSplitFiles(files);
            await LoadAsync(
                toReadFile,
                highPriority: false,
                allowAutoDependencies: false,
                allowExternalCascadeGuard: false,
                cancellationToken: cancellationToken,
                startGeneration: startGeneration,
                lazyBlockDecompression: LazyLoading);
        }

        public AssetOperationResult<int> LoadFolderWithResult(string path, CancellationToken cancellationToken = default)
        {
            return LoadFolderWithResultAsync(path, cancellationToken).GetAwaiter().GetResult();
        }

        public async System.Threading.Tasks.Task<AssetOperationResult<int>> LoadFolderWithResultAsync(string path, CancellationToken cancellationToken = default)
        {
            long startGeneration = SessionGeneration;
            if (cancellationToken.IsCancellationRequested)
            {
                var cancelDiag = new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Info,
                    "Folder load was canceled before starting.",
                    FilePath: path);
                RecordDiagnostic(cancelDiag);
                return AssetOperationResult<int>.Canceled(new[] { cancelDiag }, value: 0);
            }

            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                var missingDiag = new AssetDiagnostic(
                    AssetDiagnosticCode.ReadFailed,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Error,
                    $"Folder '{path}' does not exist.",
                    FilePath: path);
                RecordDiagnostic(missingDiag);
                return AssetOperationResult<int>.Failed(missingDiag, value: 0);
            }

            ResetLoadRunState();
            var fullFolderPath = Path.GetFullPath(path);
            lock (loadLock)
            {
                if (Interlocked.Read(ref sessionGeneration) == startGeneration && string.IsNullOrEmpty(ProjectRoot))
                {
                    ProjectRoot = fullFolderPath;
                    inferredFileProjectRoot = null;
                }
            }

            MergeSplitAssets(fullFolderPath, true);
            if (cancellationToken.IsCancellationRequested || Interlocked.Read(ref sessionGeneration) != startGeneration)
            {
                var cancelDiag = new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Info,
                    "Folder load was canceled before scanning directory.",
                    FilePath: fullFolderPath);
                if (Interlocked.Read(ref sessionGeneration) == startGeneration)
                {
                    RecordDiagnostic(cancelDiag);
                }
                return AssetOperationResult<int>.Canceled(new[] { cancelDiag }, value: 0);
            }

            var files = ExpandChunkedVfsFolderFiles(fullFolderPath, ImportHelper.GetFilesSafe(fullFolderPath, "*.*", true), cancellationToken);
            var toReadFile = ProcessingSplitFiles(files);
            return await LoadWithResultCoreAsync(
                toReadFile,
                highPriority: false,
                allowAutoDependencies: false,
                allowExternalCascadeGuard: false,
                serializedFilesOnly: false,
                skipDecompressionCache: false,
                explicitInput: null,
                trackExplicitUnsupportedFiles: false,
                allowCompanionResourceFiles: true,
                explicitInputPaths: null,
                startGeneration: startGeneration,
                cancellationToken: cancellationToken,
                lazyBlockDecompression: LazyLoading);
        }

        private async System.Threading.Tasks.Task YieldForUserInteractionIfNeededAsync(bool highPriority = false, CancellationToken cancellationToken = default)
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
                await System.Threading.Tasks.Task.Delay(40, cancellationToken);
            }
        }

        private async System.Threading.Tasks.Task LoadAsync(
            string[] files,
            bool highPriority,
            bool allowAutoDependencies = false,
            bool allowExternalCascadeGuard = false,
            bool serializedFilesOnly = false,
            bool skipDecompressionCache = false,
            string? explicitInput = null,
            CancellationToken cancellationToken = default,
            long? startGeneration = null,
            bool lazyBlockDecompression = false)
        {
            long generation = startGeneration ?? SessionGeneration;
            LastSkippedExternalDependencyCount = 0;
            LoadContext? contextRef = null;
            var context = new LoadContext(
                files.Length,
                isolateStreams: false,
                allowExternalCascadeGuard: allowExternalCascadeGuard,
                serializedFilesOnly: serializedFilesOnly,
                skipDecompressionCache: skipDecompressionCache,
                lazyBlockDecompression: lazyBlockDecompression,
                limits: ReaderLimits,
                cancellationToken: cancellationToken,
                sessionGeneration: generation,
                onDiagnostic: d =>
                {
                    if (contextRef != null)
                    {
                        RecordDiagnosticIfCurrent(contextRef, d);
                    }
                },
                loggerOverride: InstanceLogger)
            {
                ReportFailures = ReportInputFailures,
                ExplicitInput = explicitInput == null ? null : NormalizeInputPathKey(explicitInput)
            };
            contextRef = context;
            context.OnLoadError = d => ReportFileReadFailure(context, d);

            foreach (var file in files)
            {
                context.ImportFiles.Add(file);
                context.ImportFilesHash.TryAdd(ArchiveContainerReader.GetVirtualFileName(file), 0);
                context.ImportFilesHash.TryAdd(NormalizeInputPathKey(file), 0);
                context.Queue.Enqueue(file);
            }

            ResetProgress();

            int completedCount = 0;
            int configuredThreadCount = LazyLoading
                ? GetConfiguredThreadCountOrDefault("ASSETSTUDIO_LAZY_LOAD_THREADS", DefaultLazyLoadThreadCount)
                : GetConfiguredThreadCount("ASSETSTUDIO_LOAD_THREADS", DefaultLoadThreadRatio);

            try
            {
                await DrainLoadQueueAsync(context, highPriority, configuredThreadCount, () => Interlocked.Increment(ref completedCount));

                if (IsCanceledOrSuperseded(context))
                {
                    RollbackContext(context);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        var cancelDiag = new AssetDiagnostic(
                            AssetDiagnosticCode.OperationCanceled,
                            AssetOperationStage.Read,
                            AssetDiagnosticSeverity.Info,
                            "Load operation was canceled.");
                        context.AddDiagnostic(cancelDiag);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    return;
                }

                if (allowAutoDependencies && AutoLoadCatalogDependencies && !EffectiveShouldStopLoading)
                {
                    await ResolveAndLoadAutoDependenciesAsync(files, context, highPriority, configuredThreadCount, () => Interlocked.Increment(ref completedCount));
                }

                if (IsCanceledOrSuperseded(context))
                {
                    RollbackContext(context);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        var cancelDiag = new AssetDiagnostic(
                            AssetDiagnosticCode.OperationCanceled,
                            AssetOperationStage.Read,
                            AssetDiagnosticSeverity.Info,
                            "Load operation was canceled.");
                        context.AddDiagnostic(cancelDiag);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    return;
                }

                if (context.FirstLoadError is { } error) throw error;
                LastSkippedExternalDependencyCount = context.SkippedExternalFiles.Count;
                if (LastSkippedExternalDependencyCount > 0)
                {
                    LogInfo($"Skipped {LastSkippedExternalDependencyCount} external .assets dependency file(s) due to cascade settings.");
                }

                await ReadAssetsAsync(highPriority, context);

                if (IsCanceledOrSuperseded(context))
                {
                    RollbackContext(context);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        var cancelDiag = new AssetDiagnostic(
                            AssetDiagnosticCode.OperationCanceled,
                            AssetOperationStage.Decoding,
                            AssetDiagnosticSeverity.Info,
                            "Asset reading was canceled.");
                        context.AddDiagnostic(cancelDiag);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    return;
                }

                if (!LazyLoading)
                {
                    ProcessAssets(context);
                }

                if (IsCanceledOrSuperseded(context))
                {
                    RollbackContext(context);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        var cancelDiag = new AssetDiagnostic(
                            AssetDiagnosticCode.OperationCanceled,
                            AssetOperationStage.ReferenceResolution,
                            AssetDiagnosticSeverity.Info,
                            "Asset processing was canceled.");
                        context.AddDiagnostic(cancelDiag);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                RollbackContext(context);
                if (cancellationToken.IsCancellationRequested)
                {
                    if (!context.Diagnostics.Any(static d => d.Code == AssetDiagnosticCode.OperationCanceled))
                    {
                        context.AddDiagnostic(new AssetDiagnostic(
                            AssetDiagnosticCode.OperationCanceled,
                            AssetOperationStage.Read,
                            AssetDiagnosticSeverity.Info,
                            "Load operation was canceled."));
                    }
                    throw;
                }
            }
        }

        private async System.Threading.Tasks.Task<AssetOperationResult<int>> LoadWithResultCoreAsync(
            string[] files,
            bool highPriority,
            bool allowAutoDependencies,
            bool allowExternalCascadeGuard,
            bool serializedFilesOnly,
            bool skipDecompressionCache,
            string? explicitInput,
            bool trackExplicitUnsupportedFiles,
            bool allowCompanionResourceFiles,
            HashSet<string>? explicitInputPaths,
            long startGeneration,
            CancellationToken cancellationToken,
            bool lazyBlockDecompression = false)
        {
            LastSkippedExternalDependencyCount = 0;
            LoadContext? contextRef = null;
            var context = new LoadContext(
                files.Length,
                isolateStreams: false,
                allowExternalCascadeGuard: allowExternalCascadeGuard,
                serializedFilesOnly: serializedFilesOnly,
                skipDecompressionCache: skipDecompressionCache,
                lazyBlockDecompression: lazyBlockDecompression,
                limits: ReaderLimits,
                cancellationToken: cancellationToken,
                sessionGeneration: startGeneration,
                trackExplicitUnsupportedFiles: trackExplicitUnsupportedFiles,
                allowCompanionResourceFiles: allowCompanionResourceFiles,
                explicitInputPaths: explicitInputPaths,
                onDiagnostic: d =>
                {
                    if (contextRef != null)
                    {
                        RecordDiagnosticIfCurrent(contextRef, d);
                    }
                },
                loggerOverride: InstanceLogger)
            {
                ReportFailures = false,
                ExplicitInput = explicitInput == null ? null : NormalizeInputPathKey(explicitInput)
            };
            contextRef = context;
            context.OnLoadError = d => ReportFileReadFailure(context, d);

            foreach (var file in files)
            {
                context.ImportFiles.Add(file);
                context.ImportFilesHash.TryAdd(ArchiveContainerReader.GetVirtualFileName(file), 0);
                context.ImportFilesHash.TryAdd(NormalizeInputPathKey(file), 0);
                context.Queue.Enqueue(file);
            }

            ResetProgress();

            int completedCount = 0;
            int configuredThreadCount = LazyLoading
                ? GetConfiguredThreadCountOrDefault("ASSETSTUDIO_LAZY_LOAD_THREADS", DefaultLazyLoadThreadCount)
                : GetConfiguredThreadCount("ASSETSTUDIO_LOAD_THREADS", DefaultLoadThreadRatio);

            try
            {
                await DrainLoadQueueAsync(context, highPriority, configuredThreadCount, () => Interlocked.Increment(ref completedCount));
                if (IsCanceledOrSuperseded(context))
                {
                    return BuildCanceledResultAndRollback(context, AssetOperationStage.Read);
                }

                if (allowAutoDependencies && AutoLoadCatalogDependencies && !LazyLoading && !EffectiveShouldStopLoading)
                {
                    await ResolveAndLoadAutoDependenciesAsync(files, context, highPriority, configuredThreadCount, () => Interlocked.Increment(ref completedCount));
                }
                if (IsCanceledOrSuperseded(context))
                {
                    return BuildCanceledResultAndRollback(context, AssetOperationStage.Read);
                }

                LastSkippedExternalDependencyCount = context.SkippedExternalFiles.Count;
                if (LastSkippedExternalDependencyCount > 0)
                {
                    LogInfo($"Skipped {LastSkippedExternalDependencyCount} external .assets dependency file(s) due to cascade settings.");
                }

                await ReadAssetsAsync(highPriority, context);
                if (IsCanceledOrSuperseded(context))
                {
                    return BuildCanceledResultAndRollback(context, AssetOperationStage.Decoding);
                }

                if (!LazyLoading)
                {
                    ProcessAssets(context);
                }
                if (IsCanceledOrSuperseded(context))
                {
                    return BuildCanceledResultAndRollback(context, AssetOperationStage.ReferenceResolution);
                }
            }
            catch (OperationCanceledException)
            {
                return BuildCanceledResultAndRollback(context, AssetOperationStage.Read);
            }

            var diags = context.Diagnostics.ToArray();
            int loadedCount = context.LoadedAssetsFiles.Count + Volatile.Read(ref context.LoadedTypeTreeArchivesCount);
            var errorDiags = diags.Where(static d => d.Severity == AssetDiagnosticSeverity.Error).ToArray();

            if (errorDiags.Length == 0)
            {
                return AssetOperationResult<int>.Succeeded(loadedCount, diags);
            }

            if (loadedCount > 0)
            {
                return AssetOperationResult<int>.Partial(loadedCount, diags);
            }

            if (errorDiags.All(static d => d.Code == AssetDiagnosticCode.FormatUnsupported || d.Code == AssetDiagnosticCode.VersionIncompatible))
            {
                return AssetOperationResult<int>.UnsupportedFormat(diags, value: 0);
            }

            return AssetOperationResult<int>.Failed(diags, value: 0);
        }

        private AssetOperationResult<int> BuildCanceledResultAndRollback(LoadContext context, AssetOperationStage stage)
        {
            RollbackContext(context);
            if (!context.Diagnostics.Any(static d => d.Code == AssetDiagnosticCode.OperationCanceled))
            {
                var reason = IsGenerationStale(context)
                    ? "Load operation was superseded by a newer session."
                    : "Load operation was canceled.";
                context.AddDiagnostic(new AssetDiagnostic(
                    AssetDiagnosticCode.OperationCanceled,
                    stage,
                    AssetDiagnosticSeverity.Info,
                    reason));
            }
            return AssetOperationResult<int>.Canceled(context.Diagnostics.ToArray(), value: 0);
        }

        private async System.Threading.Tasks.Task DrainLoadQueueAsync(
            LoadContext context,
            bool highPriority,
            int configuredThreadCount,
            Func<int> incrementCompletedCount)
        {
            if (context.Queue.IsEmpty)
            {
                return;
            }

            var budget = MemoryBudget;
            var workPriority = highPriority ? WorkPriority.Interactive : WorkPriority.Batch;
            int effectiveThreads = budget != null
                ? Math.Min(configuredThreadCount, budget.Policy.MaxIoConcurrency)
                : configuredThreadCount;
            int threadCount = Math.Min(highPriority && LazyLoading ? 1 : effectiveThreads, Math.Max(1, context.Queue.Count));
            if (threadCount < 1) threadCount = 1;
            var lazyLoadGateForOperation = LazyLoading && !highPriority ? GetLazyLoadGate(configuredThreadCount) : null;

            int activeWorkers = threadCount;
            var tasks = new System.Threading.Tasks.Task[threadCount];
            for (int t = 0; t < threadCount; t++)
            {
                tasks[t] = System.Threading.Tasks.Task.Run(async () =>
                {
                    bool isWorkerActive = true;
                    try
                    {
                        while (true)
                        {
                            await YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken);

                            if (EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                            {
                                break;
                            }

                            if (context.Queue.TryDequeue(out var file))
                            {
                                ThrowIfMemoryPressureTooHighForInstance("loading files");

                                if (EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                                {
                                    break;
                                }

                                if (!isWorkerActive)
                                {
                                    Interlocked.Increment(ref activeWorkers);
                                    isWorkerActive = true;
                                }

                                try
                                {
                                    bool gateEntered = false;
                                    if (lazyLoadGateForOperation != null)
                                    {
                                        await lazyLoadGateForOperation.WaitAsync(context.CancellationToken);
                                        gateEntered = true;
                                    }

                                    try
                                    {
                                        ThrowIfCanceledOrSuperseded(context);
                                        using var ioSlot = budget != null
                                            ? await budget.AcquireIoSlotAsync(workPriority, context.CancellationToken)
                                            : null;
                                        LoadFile(file, context);
                                    }
                                    finally
                                    {
                                        if (gateEntered && lazyLoadGateForOperation != null)
                                        {
                                            try { lazyLoadGateForOperation.Release(); } catch (ObjectDisposedException) { }
                                        }
                                    }
                                }
                                catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0)
                                {
                                    break;
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    context.ReportLoadError($"Error loading file {file}", ex, filePath: file, defaultStage: AssetOperationStage.Read);
                                }
                                var completed = incrementCompletedCount();
                                ReportProgress(completed, Volatile.Read(ref context.TotalCount));
                            }
                            else
                            {
                                var waitTask = context.GetQueueChangedTask();
                                if (isWorkerActive)
                                {
                                    isWorkerActive = false;
                                    if (Interlocked.Decrement(ref activeWorkers) == 0 && context.Queue.IsEmpty)
                                    {
                                        context.SignalQueueChanged();
                                        break;
                                    }
                                }
                                else if (Volatile.Read(ref activeWorkers) == 0 && context.Queue.IsEmpty)
                                {
                                    context.SignalQueueChanged();
                                    break;
                                }

                                if (!context.Queue.IsEmpty || EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                                {
                                    continue;
                                }

                                try
                                {
                                    await waitTask.WaitAsync(context.CancellationToken);
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (isWorkerActive)
                        {
                            isWorkerActive = false;
                            if (System.Threading.Interlocked.Decrement(ref activeWorkers) == 0)
                            {
                                context.SignalQueueChanged();
                            }
                        }
                    }
                });
            }
            await System.Threading.Tasks.Task.WhenAll(tasks);
        }

        private async System.Threading.Tasks.Task ResolveAndLoadAutoDependenciesAsync(
            string[] initialFiles,
            LoadContext context,
            bool highPriority,
            int configuredThreadCount,
            Func<int> incrementCompletedCount)
        {
            int maxDeps = Math.Max(0, MaxAutoLoadCatalogDependencies);
            if (maxDeps == 0 || initialFiles == null || initialFiles.Length == 0)
            {
                return;
            }

            var existingImports = new HashSet<string>(
                context.ImportFiles.Select(NormalizeInputPathKey),
                StringComparer.OrdinalIgnoreCase);

            var currentSeedFiles = initialFiles;
            int totalAutoLoaded = 0;
            const int maxWaves = 4;
            Action checkCancellation = () => ThrowIfCanceledOrSuperseded(context);

            for (int wave = 0; wave < maxWaves && totalAutoLoaded < maxDeps && !EffectiveShouldStopLoading && !IsCanceledOrSuperseded(context); wave++)
            {
                int remainingBudget = maxDeps - totalAutoLoaded;
                HashSet<string> loadedFileNames;
                string? catalogProjectRoot;
                lock (loadLock)
                {
                    loadedFileNames = assetsFileList.Select(file => file.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    // File opens infer ProjectRoot for version detection. Catalog searches use the configured boundary.
                    var root = ProjectRoot;
                    catalogProjectRoot = ReferenceEquals(root, inferredFileProjectRoot) ? null : root;
                }
                foreach (var skippedExternal in context.SkippedExternalFiles.Keys)
                {
                    loadedFileNames.Add(skippedExternal);
                }
                var resolvedDeps = AddressablesCatalogDependencyResolver.ResolveDependenciesForLoadedFiles(
                    currentSeedFiles,
                    context.LoadedAssetsFiles.ToArray(),
                    loadedFileNames,
                    remainingBudget,
                    catalogProjectRoot,
                    checkCancellation);

                if (resolvedDeps.Count == 0 || EffectiveShouldStopLoading)
                {
                    break;
                }

                var enqueuedWave = new List<string>(resolvedDeps.Count);
                foreach (var depPath in resolvedDeps)
                {
                    checkCancellation();
                    if (totalAutoLoaded + enqueuedWave.Count >= maxDeps)
                    {
                        break;
                    }

                    string fullDepPath;
                    try
                    {
                        fullDepPath = Path.GetFullPath(depPath);
                    }
                    catch
                    {
                        continue;
                    }

                    var depFileName = Path.GetFileName(fullDepPath);
                    if (string.IsNullOrEmpty(depFileName)
                        || context.SkippedExternalFiles.ContainsKey(depFileName)
                        || existingImports.Contains(fullDepPath)
                        || !context.ImportFilesHash.TryAdd(depFileName, 0))
                    {
                        continue;
                    }

                    existingImports.Add(fullDepPath);
                    context.ImportFiles.Add(fullDepPath);
                    context.Queue.Enqueue(fullDepPath);
                    System.Threading.Interlocked.Increment(ref context.TotalCount);
                    enqueuedWave.Add(fullDepPath);
                }

                if (enqueuedWave.Count == 0)
                {
                    break;
                }

                totalAutoLoaded += enqueuedWave.Count;
                await DrainLoadQueueAsync(context, highPriority, configuredThreadCount, incrementCompletedCount);
                currentSeedFiles = enqueuedWave.ToArray();
            }

            if (totalAutoLoaded > 0)
            {
                LogInfo($"Auto-resolved {totalAutoLoaded} dependency bundle(s) via Addressables catalog/externals.");
            }
        }

        private static string[] ExpandChunkedVfsFolderFiles(
            string rootPath,
            string[] physicalFiles,
            CancellationToken cancellationToken)
        {
            if (!ChunkedCatalogVfsRegistry.TryOpenRoot(rootPath, out var vfsReader, cancellationToken) || vfsReader == null)
            {
                return physicalFiles;
            }

            using (vfsReader)
            {
                var consumed = vfsReader.ConsumedPhysicalFiles;
                var expanded = new List<string>(physicalFiles.Length + Math.Min(vfsReader.EntryCount, 65536));
                for (int i = 0; i < physicalFiles.Length; i++)
                {
                    if (!consumed.Contains(ChunkedCatalogVfsReader.NormalizePathKey(physicalFiles[i])))
                    {
                        expanded.Add(physicalFiles[i]);
                    }
                }

                var profile = vfsReader.Profile;
                int entryCount = vfsReader.EntryCount;
                for (int i = 0; i < entryCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!vfsReader.IsEntryBackedOnDisk(i))
                    {
                        continue;
                    }

                    string relPath = vfsReader.GetRelativePath(i);
                    string ext = Path.GetExtension(relPath);
                    if (!profile.IsUnityBundleExtension(ext)
                        && !ext.Equals(".assets", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".sharedAssets", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    expanded.Add(vfsReader.GetVirtualPath(i));
                }

                return expanded.ToArray();
            }
        }

        private void LoadFile(string fullName, LoadContext context)
        {
            ThrowIfCanceledOrSuperseded(context);
            FileReader reader;
            if (ArchiveContainerReader.TrySplitVirtualPath(fullName, out _, out _)
                && ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(fullName, out var vfsStream, out _))
            {
                try
                {
                    reader = new FileReader(fullName, vfsStream);
                }
                catch
                {
                    vfsStream.Dispose();
                    throw;
                }
            }
            else
            {
                reader = new FileReader(fullName);
            }
            LoadFile(reader, context, containerDepth: 0);
        }

        internal void LoadScriptingInput(FileReader reader)
        {
            var context = new LoadContext(
                1,
                skipDecompressionCache: true,
                limits: ReaderLimits,
                sessionGeneration: SessionGeneration,
                loggerOverride: InstanceLogger)
            {
                StrictInput = true
            };
            if (reader.FileType != FileType.AssetsFile && reader.FileType != FileType.BundleFile)
            {
                reader.Dispose();
                throw new NotSupportedException("Expected a serialized Unity file or bundle.");
            }
            LoadFile(reader, context, containerDepth: 0);
            ResolveExternalTypeTrees(context.LoadedAssetsFiles, context);
            int loadedCount;
            lock (loadLock)
            {
                loadedCount = assetsFileList.Count;
            }
            if (loadedCount == 0)
                throw new InvalidDataException("The input contains no serialized asset files.");
        }

        private long GetInMemoryExtractionLimit()
        {
            return MemoryBudget?.Policy.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression)
                ?? MemoryBudgetPolicy.DefaultMaxDecompressionMemoryBytes;
        }

        private static bool ShouldExtractToTemporaryFile(long size, LoadContext? context, long inMemoryLimit)
        {
            return BundleFile.ShouldUseTemporaryStream(size) || size > inMemoryLimit - (context?.InMemoryExtractedBytes ?? 0);
        }

        private static void EnsureContainerNestingDepth(int containerDepth, string sourcePath, LoadContext context)
        {
            if (containerDepth > context.Limits.MaxContainerNestingDepth)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.NestingDepthExceeded,
                    AssetOperationStage.Read,
                    $"Container nesting depth {containerDepth} exceeds configured limit ({context.Limits.MaxContainerNestingDepth}) while opening '{sourcePath}'.",
                    sourcePath);
            }
        }

        internal static FileReader DecompressContainerStream(FileReader reader, bool isBrotli, long maxDecompressedBytes)
        {
            using var input = reader;
            return DecompressContainerStream(reader, isBrotli,
                ContainerExtractionBudget.For(reader), MemoryBudgetPolicy.DefaultMaxDecompressionMemoryBytes,
                maxDecompressedBytes: maxDecompressedBytes);
        }

        private FileReader DecompressContainerStreamWithLimits(FileReader reader, bool isBrotli, LoadContext context, int nextContainerDepth)
        {
            using var input = reader;
            EnsureContainerNestingDepth(nextContainerDepth, reader.FullPath, context);
            ThrowIfCanceledOrSuperseded(context);
            return DecompressContainerStream(reader, isBrotli, currentExtractionBudget.Value, GetInMemoryExtractionLimit(),
                context, () => ThrowIfCanceledOrSuperseded(context));
        }

        private static FileReader DecompressContainerStream(
            FileReader reader,
            bool isBrotli,
            ContainerExtractionBudget? extractionBudget,
            long inMemoryLimit,
            LoadContext? context = null,
            Action? checkCancellation = null,
            long maxDecompressedBytes = long.MaxValue)
        {
            using Stream decompressor = isBrotli
                ? new BrotliStream(reader.BaseStream, CompressionMode.Decompress, leaveOpen: true)
                : new GZipStream(reader.BaseStream, CompressionMode.Decompress, leaveOpen: true);
            Stream stream;
            try
            {
                stream = CopyContainerEntryWithLimits(
                    decompressor,
                    reader.FullPath,
                    isBrotli ? "brotli" : "gzip",
                    reader.BaseStream.CanSeek ? reader.BaseStream.Length : 4096L,
                    extractionBudget,
                    inMemoryLimit,
                    context,
                    checkCancellation,
                    maxDecompressedBytes: maxDecompressedBytes);
            }
            catch (InvalidOperationException ex) when (isBrotli && ex is not MemoryPressureException)
            {
                // BrotliStream reports corrupt input as InvalidOperationException ("Decoder ran into invalid data"),
                // unlike GZipStream which uses InvalidDataException. Normalize so callers see a malformed-input error.
                throw new InvalidDataException($"Corrupt brotli stream '{Path.GetFileName(reader.FullPath)}': {ex.Message}", ex);
            }
            try
            {
                return new FileReader(reader.FullPath, stream);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static Stream CopyContainerEntryWithLimits(
            Stream source,
            string sourcePath,
            string kind,
            long sizeHintBytes,
            ContainerExtractionBudget? extractionBudget,
            long inMemoryLimit,
            LoadContext? context,
            Action? checkCancellation,
            long declaredLength = 0,
            long maxDecompressedBytes = long.MaxValue,
            long compressedLength = -1,
            bool enforceDeclaredLength = false,
            double maxCompressionRatio = 0.0)
        {
            extractionBudget?.EnsureRoomFor(declaredLength, sourcePath);
            if (enforceDeclaredLength && declaredLength >= 0 && maxCompressionRatio >= 1.0 && compressedLength >= 0)
            {
                SafePathGuard.ValidateDecompressionBudget(
                    compressedLength,
                    declaredLength,
                    maxDecompressedBytes,
                    maxCompressionRatio,
                    declaredUncompressedBytes: declaredLength,
                    minBytesForRatioCheck: 256 * 1024);
            }
            long remainingNestedBudget = context == null
                ? long.MaxValue
                : context.Limits.MaxNestedContainerExtractedBytes - context.NestedExtractedBytes;
            if (context != null && remainingNestedBudget <= 0)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.NestedVolumeExceeded,
                    AssetOperationStage.Decompression,
                    $"Cumulative extracted volume from nested containers ({context.NestedExtractedBytes} bytes) exceeds configured limit ({context.Limits.MaxNestedContainerExtractedBytes} bytes) while reading '{sourcePath}'.",
                    sourcePath);
            }

            long cappedHint = Math.Min(Math.Max(sizeHintBytes, 4096L), 16L * 1024 * 1024);
            cappedHint = Math.Min(cappedHint, Math.Max(4096L, Math.Min(remainingNestedBudget, maxDecompressedBytes)));

            Stream output = declaredLength > 0 && ShouldExtractToTemporaryFile(declaredLength, context, inMemoryLimit)
                ? BundleFile.CreateTemporaryStream(sourcePath, kind, declaredLength)
                : new MemoryStream((int)cappedHint);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long totalWritten = 0;
                int bytesRead;
                while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    checkCancellation?.Invoke();
                    extractionBudget?.Add(bytesRead, sourcePath);
                    context?.AddNestedExtractedBytesOrThrow(bytesRead, sourcePath, AssetOperationStage.Decompression);
                    if (bytesRead > maxDecompressedBytes - totalWritten)
                    {
                        throw AssetLimitViolation.Create(
                            AssetDiagnosticCode.NestedVolumeExceeded,
                            AssetOperationStage.Decompression,
                            $"Decompressed {kind} stream '{Path.GetFileName(sourcePath)}' exceeds its configured limit of {maxDecompressedBytes} bytes.",
                            sourcePath);
                    }
                    totalWritten += bytesRead;

                    if (enforceDeclaredLength || (maxCompressionRatio >= 1.0 && compressedLength >= 0))
                    {
                        SafePathGuard.ValidateDecompressionBudget(
                            compressedLength >= 0 ? compressedLength : 1L,
                            totalWritten,
                            maxDecompressedBytes,
                            maxCompressionRatio,
                            declaredUncompressedBytes: enforceDeclaredLength ? declaredLength : -1L,
                            minBytesForRatioCheck: 256 * 1024);
                    }

                    if (output is MemoryStream && ShouldExtractToTemporaryFile(totalWritten, context, inMemoryLimit))
                    {
                        var tempStream = BundleFile.CreateTemporaryStream(sourcePath, kind, Math.Max(declaredLength, totalWritten));
                        try
                        {
                            output.Position = 0;
                            output.CopyTo(tempStream);
                        }
                        catch
                        {
                            tempStream.Dispose();
                            throw;
                        }
                        output.Dispose();
                        output = tempStream;
                    }

                    output.Write(buffer, 0, bytesRead);
                }

                output.Position = 0;
                if (output is MemoryStream)
                {
                    context?.AddInMemoryExtractedBytes(totalWritten);
                }

                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private void LoadFile(FileReader reader, LoadContext context, int containerDepth = 0)
        {
            if (containerDepth != 0)
            {
                LoadFileWithinContainer(reader, context, containerDepth);
                return;
            }

            var previousBudget = currentExtractionBudget.Value;
            currentExtractionBudget.Value = ContainerExtractionBudget.For(reader);
            try
            {
                LoadFileWithinContainer(reader, context, containerDepth);
            }
            finally
            {
                currentExtractionBudget.Value = previousBudget;
            }
        }

        private void LoadFileWithinContainer(FileReader reader, LoadContext context, int containerDepth)
        {
            if (IsCanceledOrSuperseded(context))
            {
                reader.Dispose();
                ThrowIfCanceledOrSuperseded(context);
            }

            switch (reader.FileType)
            {
                case FileType.AssetsFile:
                    LoadAssetsFile(reader, context);
                    break;
                case FileType.BundleFile:
                    LoadBundleFile(reader, context, originalPath: null, containerDepth: containerDepth + 1);
                    break;
                case FileType.WebFile:
                    LoadWebFile(reader, context, containerDepth: containerDepth + 1);
                    break;
                case FileType.GZipFile:
                    {
                        FileReader decompressed;
                        try
                        {
                            decompressed = DecompressContainerStreamWithLimits(reader, isBrotli: false, context, containerDepth + 1);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            context.ReportLoadError($"Error while decompressing GZip stream {reader.FullPath}", ex, filePath: reader.FullPath, defaultStage: AssetOperationStage.Decompression);
                            return;
                        }
                        LoadFile(decompressed, context, containerDepth + 1);
                        break;
                    }
                case FileType.BrotliFile:
                    {
                        FileReader decompressed;
                        try
                        {
                            decompressed = DecompressContainerStreamWithLimits(reader, isBrotli: true, context, containerDepth + 1);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            context.ReportLoadError($"Error while decompressing Brotli stream {reader.FullPath}", ex, filePath: reader.FullPath, defaultStage: AssetOperationStage.Decompression);
                            return;
                        }
                        LoadFile(decompressed, context, containerDepth + 1);
                        break;
                    }
                case FileType.ZipFile:
                    LoadZipFile(reader, context, containerDepth: containerDepth + 1);
                    break;
                default:
                    {
                        var fullPath = reader.FullPath;
                        var fileName = reader.FileName;
                        reader.Dispose();
                        if (context.ReportFailures && fullPath == context.ExplicitInput)
                            throw new NotSupportedException($"Unrecognized Unity input '{fullPath}'.");
                        if (context.TrackExplicitUnsupportedFiles
                            && containerDepth == 0
                            && (context.ExplicitInputPaths == null || context.ExplicitInputPaths.Contains(fullPath))
                            && !(context.AllowCompanionResourceFiles && IsKnownResourceFileName(fileName)))
                        {
                            context.AddDiagnostic(new AssetDiagnostic(
                                AssetDiagnosticCode.FormatUnsupported,
                                AssetOperationStage.Read,
                                AssetDiagnosticSeverity.Error,
                                $"Unrecognized or unsupported Unity input format '{fileName}'.",
                                FilePath: fullPath,
                                ByteOffset: 0));
                        }
                        break;
                    }
            }
        }

        private void LoadAssetsFile(FileReader reader, LoadContext context)
        {
            var eventHandle = GetAssetsFileLoadEvent(reader.FullPath);
            bool alreadyLoaded = !assetsFileListHash.TryAdd(reader.FullPath, 0);

            if (!alreadyLoaded)
            {
                LogInfo($"Loading {reader.FullPath}");
                string? parsedVersion = null;
                try
                {
                    ThrowIfCanceledOrSuperseded(context);
                    var assetsFile = new SerializedFile(reader, this, context.StrictInput, limits: context.Limits);
                    parsedVersion = assetsFile.unityVersion;
                    if (!context.StrictInput)
                        CheckStrippedVersion(assetsFile);
                    parsedVersion = assetsFile.unityVersion;

                    lock (loadLock)
                    {
                        if (IsCanceledOrSuperseded(context))
                        {
                            assetsFile.ClearMaterializedObjects();
                            throw new OperationCanceledException(context.CancellationToken);
                        }
                        assetsFileList.Add(assetsFile);
                    }
                    context.LoadedAssetsFiles.Add(assetsFile);
                    GetAssetsFileLoadEvent(assetsFile.fileName).Set();

                    var isVirtualArchivePath = ArchiveContainerReader.TrySplitVirtualPath(reader.FullPath, out _, out _);
                    var readerDir = isVirtualArchivePath ? null : Path.GetDirectoryName(reader.FullPath);
                    foreach (var sharedFile in assetsFile.m_Externals)
                    {
                        if (IsCanceledOrSuperseded(context))
                        {
                            break;
                        }

                        var sharedFileName = sharedFile.fileName;
                        if (string.IsNullOrEmpty(sharedFileName)
                            || sharedFileName == "."
                            || sharedFileName == ".."
                            || sharedFileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
                            || string.IsNullOrEmpty(readerDir))
                        {
                            continue;
                        }

                        var sibling = assetsFile.GetStandaloneExternalPath(sharedFile);
                        var dependencyKey = sibling ?? sharedFileName;
                        bool containsShared = context.ImportFilesHash.ContainsKey(dependencyKey);

                        if (!containsShared)
                        {
                            var sharedFilePath = Path.Combine(readerDir, sharedFileName);
                            if (!IsPathWithinDirectory(sharedFilePath, readerDir))
                            {
                                continue;
                            }

                            if (!AutoLoadExternalDependencies)
                            {
                                if (File.Exists(sharedFilePath))
                                {
                                    context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                                }
                                continue;
                            }
                            
                            bool containsNoExist = context.NoExistFiles.ContainsKey(sharedFilePath);

                            if (!containsNoExist)
                            {
                                if (sibling == null && !File.Exists(sharedFilePath))
                                {
                                    var findFiles = ImportHelper.GetFilesSafe(readerDir, sharedFileName, true);
                                    if (findFiles.Length > 0 && IsPathWithinDirectory(findFiles[0], readerDir))
                                    {
                                        sharedFilePath = findFiles[0];
                                    }
                                }
                                if (File.Exists(sharedFilePath) && IsPathWithinDirectory(sharedFilePath, readerDir))
                                {
                                    if (TryReserveExternalDependencySlot(context, dependencyKey, sharedFileName, assetsFile.m_Externals.Count))
                                    {
                                        context.ImportFiles.Add(sharedFilePath);
                                        context.Queue.Enqueue(sharedFilePath);
                                        Interlocked.Increment(ref context.TotalCount);
                                        context.SignalQueueChanged();
                                    }
                                }
                                else
                                {
                                    context.NoExistFiles.TryAdd(sharedFilePath, 0);
                                }
                            }
                        }
                    }
                    eventHandle.Set();
                }
                catch (OperationCanceledException)
                {
                    assetsFileListHash.TryRemove(reader.FullPath, out _);
                    eventHandle.Set();
                    reader.Dispose();
                    throw;
                }
                catch (Exception e)
                {
                    long? byteOffset = TryGetReaderPosition(reader);
                    assetsFileListHash.TryRemove(reader.FullPath, out _);
                    eventHandle.Set();
                    context.ReportLoadError(
                        $"Error while reading assets file {reader.FullPath}",
                        e,
                        filePath: reader.FullPath,
                        defaultStage: AssetOperationStage.Read,
                        engineVersion: string.IsNullOrWhiteSpace(parsedVersion) ? null : parsedVersion,
                        byteOffset: byteOffset);
                    reader.Dispose();
                    if (context.StrictInput) throw;
                }
            }
            else
            {
                LogInfo($"Skipping {reader.FullPath}");
                reader.Dispose();
            }
        }

        private bool TryReserveExternalDependencySlot(LoadContext context, string dependencyKey, string sharedFileName, int currentFileExternalsCount)
        {
            if (!AutoLoadExternalDependencies)
            {
                context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                return false;
            }

            lock (context.CascadePromptLock)
            {
                if (context.ImportFilesHash.ContainsKey(dependencyKey))
                {
                    return false;
                }

                if (MaxAutoLoadExternalDependencies > 0 && context.EnqueuedExternalCount >= MaxAutoLoadExternalDependencies)
                {
                    context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                    return false;
                }

                var callback = ConfirmExternalCascadeCallback;
                if (context.AllowExternalCascadeGuard
                    && callback != null
                    && ExternalCascadePromptThreshold > 0
                    && context.EnqueuedExternalCount >= ExternalCascadePromptThreshold)
                {
                    if (context.CascadeDecision == 0)
                    {
                        bool allow;
                        try
                        {
                            allow = callback(context.EnqueuedExternalCount, currentFileExternalsCount);
                        }
                        catch
                        {
                            allow = false;
                        }

                        context.CascadeDecision = allow ? 1 : -1;
                    }

                    if (context.CascadeDecision < 0)
                    {
                        context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                        return false;
                    }
                }

                if (!context.ImportFilesHash.TryAdd(dependencyKey, 0))
                {
                    return false;
                }

                context.EnqueuedExternalCount++;
                return true;
            }
        }

        private static long? TryGetReaderPosition(FileReader? reader)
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

        private bool LoadAssetsFromMemory(FileReader reader, LoadContext context, string? originalPath, string? unityVersion = null)
        {
            var eventHandle = GetAssetsFileLoadEvent(reader.FileName);
            bool alreadyLoaded = !assetsFileListHash.TryAdd(reader.FileName, 0);

            if (!alreadyLoaded)
            {
                string? parsedVersion = unityVersion;
                try
                {
                    ThrowIfCanceledOrSuperseded(context);
                    var assetsFile = new SerializedFile(reader, this, context.StrictInput, limits: context.Limits);
                    if (!string.IsNullOrEmpty(originalPath))
                    {
                        assetsFile.originalPath = originalPath;
                    }
                    if (!string.IsNullOrEmpty(unityVersion)
                        && (assetsFile.header.m_Version < SerializedFileFormatVersion.Unknown_7 || assetsFile.IsVersionStripped))
                    {
                        assetsFile.SetVersion(unityVersion);
                    }
                    parsedVersion = string.IsNullOrWhiteSpace(assetsFile.unityVersion) ? unityVersion : assetsFile.unityVersion;
                    if (!context.StrictInput)
                        CheckStrippedVersion(assetsFile);
                    parsedVersion = assetsFile.unityVersion;

                    if (context.LazyBlockDecompression && assetsFile.reader?.BaseStream is SubStream { BaseStream: UnityFsBlockStream or RegisteredCodecBlockStream })
                    {
                        var coldReader = assetsFile.reader.Clone();
                        assetsFile.reader.Dispose();
                        assetsFile.reader = coldReader;
                    }

                    lock (loadLock)
                    {
                        if (IsCanceledOrSuperseded(context))
                        {
                            assetsFile.ClearMaterializedObjects();
                            throw new OperationCanceledException(context.CancellationToken);
                        }
                        assetsFileList.Add(assetsFile);
                    }
                    context.LoadedAssetsFiles.Add(assetsFile);
                    assetsFileListHash.TryAdd(assetsFile.fileName, 0);
                    GetAssetsFileLoadEvent(assetsFile.fileName).Set();
                    eventHandle.Set();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    assetsFileListHash.TryRemove(reader.FileName, out _);
                    eventHandle.Set();
                    reader.Dispose();
                    throw;
                }
                catch (Exception e)
                {
                    long? byteOffset = TryGetReaderPosition(reader);
                    assetsFileListHash.TryRemove(reader.FileName, out _);
                    eventHandle.Set();
                    context.ReportLoadError(
                        $"Error while reading assets file {reader.FullPath} from {Path.GetFileName(originalPath)}",
                        e,
                        filePath: originalPath ?? reader.FullPath,
                        defaultStage: AssetOperationStage.Read,
                        engineVersion: string.IsNullOrWhiteSpace(parsedVersion) ? null : parsedVersion,
                        byteOffset: byteOffset);
                    reader.Dispose();
                    if (context.StrictInput) throw;
                    return false;
                }
            }
            else
            {
                LogInfo($"Skipping {originalPath} ({reader.FileName})");
                reader.Dispose();
                if (context.StrictInput)
                    throw new InvalidDataException($"Duplicate serialized file name '{reader.FileName}' in the input.");
                return false;
            }
        }

        private void LoadBundleFile(FileReader reader, LoadContext context, string? originalPath = null, int containerDepth = 1)
        {
            LogInfo("Loading " + reader.FullPath);
            BundleFile? bundleFile = null;
            int handedOffCount = 0;
            bool blocksStreamHandedOff = false;
            string effectivePath = originalPath ?? reader.FullPath;
            try
            {
                EnsureContainerNestingDepth(containerDepth, effectivePath, context);
                ThrowIfCanceledOrSuperseded(context);

                bool skipDecompressionCache = context.SkipDecompressionCache || (LazyLoading && context.IsolateStreams);
                bool serializedFilesOnly = context.SerializedFilesOnly || (LazyLoading && context.IsolateStreams);

                AssetReaderLimits bundleLimits = context.Limits;
                bool tightenedForNestedVolume = false;
                if (containerDepth > 1)
                {
                    long remainingNested = context.Limits.MaxNestedContainerExtractedBytes - context.NestedExtractedBytes;
                    if (remainingNested <= 0)
                    {
                        throw AssetLimitViolation.Create(
                            AssetDiagnosticCode.NestedVolumeExceeded,
                            AssetOperationStage.Decompression,
                            $"Cumulative extracted volume from nested containers ({context.NestedExtractedBytes} bytes) exceeds configured limit ({context.Limits.MaxNestedContainerExtractedBytes} bytes) while reading '{effectivePath}'.",
                            effectivePath);
                    }
                    if (remainingNested < bundleLimits.MaxBundleTotalDecompressedBytes || remainingNested < bundleLimits.MaxBlockDecompressedBytes)
                    {
                        bundleLimits = bundleLimits.With(
                            maxBlockDecompressedBytes: Math.Min(bundleLimits.MaxBlockDecompressedBytes, remainingNested),
                            maxBundleTotalDecompressedBytes: Math.Min(bundleLimits.MaxBundleTotalDecompressedBytes, remainingNested));
                        tightenedForNestedVolume = true;
                    }
                }

                try
                {
                    bool useDecompressionCache = !skipDecompressionCache && DecompressionCache != null;
                    bool useLazyBlockDecompression = context.LazyBlockDecompression && !useDecompressionCache;
                    var effectiveCacheDir = EffectiveCacheDirectory;
                    using var cacheScope = BundleFile.PushCacheDirectoryScope(effectiveCacheDir);
                    bundleFile = new BundleFile(
                        reader,
                        decompressionCache: useDecompressionCache ? DecompressionCache : null,
                        allowParallelDecompression: true,
                        lowMemoryThresholdOverride: null,
                        serializedFilesOnly: serializedFilesOnly,
                        lazyBlockDecompression: useLazyBlockDecompression,
                        limits: bundleLimits,
                        memoryBudget: MemoryBudget,
                        readLargeBundlesInPlace: true,
                        cacheDirectoryOverride: effectiveCacheDir);
                }
                catch (InvalidDataException limitEx) when (tightenedForNestedVolume
                    && AssetLimitViolation.TryExtract(limitEx, out var code, out _, out _, out var offset)
                    && code == AssetDiagnosticCode.DecompressLimitExceeded)
                {
                    throw AssetLimitViolation.Create(
                        AssetDiagnosticCode.NestedVolumeExceeded,
                        AssetOperationStage.Decompression,
                        $"Nested bundle '{effectivePath}' decompressed volume exceeds configured nested container limit ({context.Limits.MaxNestedContainerExtractedBytes} bytes).",
                        effectivePath,
                        offset,
                        limitEx);
                }

                if (containerDepth > 1 && bundleFile.TotalUncompressedBytes > 0)
                {
                    context.AddNestedExtractedBytesOrThrow(bundleFile.TotalUncompressedBytes, effectivePath, AssetOperationStage.Decompression);
                }

                if (TypeTreeStore.IsTypeTreeArchive(bundleFile))
                {
                    int added = TypeTreeStore.AddArchive(bundleFile, reader.FileName);
                    handedOffCount = bundleFile.fileList.Length;
                    blocksStreamHandedOff = true;
                    bundleFile.Dispose();
                    Interlocked.Increment(ref context.LoadedTypeTreeArchivesCount);
                    LogInfo($"Loaded {added} TypeTree(s) from TypeTree data archive {reader.FileName}");
                    return;
                }
                if (bundleFile.BlocksStream != null)
                {
                    if (context.IsolateStreams)
                    {
                        context.BundleStreams.Add(bundleFile.BlocksStream);
                        blocksStreamHandedOff = true;
                    }
                    else
                    {
                        lock (loadLock)
                        {
                            if (IsCanceledOrSuperseded(context))
                            {
                                throw new OperationCanceledException(context.CancellationToken);
                            }
                            context.TrackedBundleStreams.Add(bundleFile.BlocksStream);
                            bundleStreams.Add(bundleFile.BlocksStream);
                            blocksStreamHandedOff = true;
                        }
                    }
                }
                var baseDir = ArchiveContainerReader.TrySplitVirtualPath(reader.FullPath, out var archiveParent, out var archiveEntry)
                    ? ArchiveContainerReader.FormatVirtualPath(
                        archiveParent,
                        archiveEntry.Contains('/') ? archiveEntry.Substring(0, archiveEntry.LastIndexOf('/')) : string.Empty).TrimEnd('!')
                    : Path.GetDirectoryName(reader.FullPath);
                bool retainedAnyEntry = false;
                for (int i = 0; i < bundleFile.fileList.Length; i++)
                {
                    ThrowIfCanceledOrSuperseded(context);
                    var file = bundleFile.fileList[i];
                    var nodeFlags = i < bundleFile.DirectoryNodes.Count ? bundleFile.DirectoryNodes[i].flags : 0u;
                    bool isKnownResource = IsKnownResourceFileName(file.fileName ?? file.path);
                    if (serializedFilesOnly && isKnownResource)
                    {
                        file.stream.Dispose();
                        handedOffCount = i + 1;
                        continue;
                    }

                    var dummyPath = BuildSafeContainerPath(baseDir, file.path);
                    if (context.LazyBlockDecompression
                        && !context.StrictInput
                        && !serializedFilesOnly
                        && (nodeFlags & 4) == 0
                        && isKnownResource
                        && file.stream is SubStream { BaseStream: UnityFsBlockStream or RegisteredCodecBlockStream })
                    {
                        // Avoid reading/decompressing the first block of .resS/.resource files during folder scan.
                        var lazyResourceReader = new BinaryReader(file.stream);
                        handedOffCount = i + 1;
                        RegisterResourceFileReader(lazyResourceReader, context, effectivePath, file.fileName, file.path, dummyPath);
                        retainedAnyEntry = true;
                        continue;
                    }

                    FileReader subReader;
                    try
                    {
                        subReader = context.StrictInput ? FileReader.OpenPlain(dummyPath, file.stream) : new FileReader(dummyPath, file.stream);
                    }
                    catch
                    {
                        file.stream.Dispose();
                        handedOffCount = i + 1;
                        throw;
                    }
                    handedOffCount = i + 1;
                    if (subReader.FileType == FileType.AssetsFile)
                    {
                        if (LoadAssetsFromMemory(subReader, context, effectivePath, bundleFile.m_Header.unityRevision))
                        {
                            retainedAnyEntry = true;
                        }
                    }
                    else if (!context.StrictInput && (nodeFlags & 4) == 0 && subReader.FileType == FileType.BundleFile)
                    {
                        retainedAnyEntry = true;
                        LoadBundleFile(subReader, context, effectivePath, containerDepth + 1);
                    }
                    else if (!context.StrictInput && (nodeFlags & 4) == 0 && subReader.FileType == FileType.ZipFile)
                    {
                        retainedAnyEntry = true;
                        LoadZipFile(subReader, context, containerDepth + 1);
                    }
                    else if (!context.StrictInput && (nodeFlags & 4) == 0 && subReader.FileType == FileType.WebFile)
                    {
                        retainedAnyEntry = true;
                        LoadWebFile(subReader, context, containerDepth + 1);
                    }
                    else if ((context.StrictInput || context.ReportFailures) && (nodeFlags & 4) != 0)
                    {
                        subReader.Dispose();
                        throw new InvalidDataException($"Unrecognized serialized bundle entry '{file.path}'.");
                    }
                    else if (serializedFilesOnly)
                    {
                        subReader.Dispose();
                    }
                    else
                    {
                        if (context.LazyBlockDecompression && subReader.BaseStream is SubStream { BaseStream: UnityFsBlockStream or RegisteredCodecBlockStream })
                        {
                            var coldResourceReader = subReader.Clone();
                            subReader.Dispose();
                            subReader = coldResourceReader;
                        }
                        RegisterResourceFileReader(subReader, context, effectivePath, file.fileName, file.path, subReader.FullPath);
                        retainedAnyEntry = true;
                    }
                }

                if (!retainedAnyEntry && bundleFile.BlocksStream != null)
                {
                    try { bundleFile.BlocksStream.Dispose(); } catch { }
                }

                LoadFollowingBundleSegments(reader, bundleFile, context, effectivePath, containerDepth);
            }
            catch (OperationCanceledException)
            {
                DisposeUnhandedBundleResources(bundleFile, handedOffCount, blocksStreamHandedOff);
                throw;
            }
            catch (Exception e)
            {
                long? byteOffset = TryGetReaderPosition(reader);
                DisposeUnhandedBundleResources(bundleFile, handedOffCount, blocksStreamHandedOff);
                var str = $"Error while reading bundle file {reader.FullPath}";
                if (originalPath != null)
                {
                    str += $" from {Path.GetFileName(originalPath)}";
                }
                var stage = e is NotSupportedException or EndOfStreamException
                    ? AssetOperationStage.Read
                    : (e is IOException || AssetLimitViolation.TryExtract(e, out _, out _, out _, out _) ? AssetOperationStage.Decompression : AssetOperationStage.Read);
                context.ReportLoadError(
                    str,
                    e,
                    filePath: effectivePath,
                    defaultStage: stage,
                    engineVersion: string.IsNullOrWhiteSpace(bundleFile?.m_Header?.unityRevision) ? null : bundleFile!.m_Header.unityRevision,
                    byteOffset: byteOffset);
                if (context.StrictInput) throw;
            }
            finally
            {
                reader.Dispose();
            }
        }

        private static void DisposeUnhandedBundleResources(BundleFile? bundleFile, int handedOffCount, bool blocksStreamHandedOff)
        {
            if (bundleFile == null)
            {
                return;
            }

            if (bundleFile.fileList != null)
            {
                for (int i = handedOffCount; i < bundleFile.fileList.Length; i++)
                {
                    try { bundleFile.fileList[i]?.stream?.Dispose(); } catch { }
                }
            }

            if (!blocksStreamHandedOff && bundleFile.BlocksStream != null)
            {
                try { bundleFile.BlocksStream.Dispose(); } catch { }
                bundleFile.BlocksStream = null;
            }
        }

        /// <summary>
        /// Loads Unity bundles (UnityFS, UnityRaw, UnityWeb, TuanjieWeb) stored back to back in one file.
        /// Each following bundle is read through a zero-copy SubStream/SharedFileHandle window with a
        /// virtual segment path (<c>file.bundle#bundle[N]</c>), while its assets keep the physical path.
        /// </summary>
        private void LoadFollowingBundleSegments(FileReader reader, BundleFile firstBundle, LoadContext context, string physicalPath, int containerDepth)
        {
            var followingSegments = MultiBundleReader.FindFollowingSegments(reader.BaseStream, firstBundle, context.CancellationToken);
            if (followingSegments.Count == 0)
            {
                return;
            }

            SharedFileHandle? sharedHandle = reader.BaseStream is FileStream { Name.Length: > 0 } fs
                ? SharedFileHandle.Acquire(fs.Name)
                : null;
            try
            {
                for (int i = 0; i < followingSegments.Count; i++)
                {
                    var segment = followingSegments[i];
                    ThrowIfCanceledOrSuperseded(context);
                    LogInfo($"Found additional {segment.Signature} bundle {segment.Index} at offset 0x{segment.Offset:X} ({segment.Size} bytes) in {reader.FileName}");
                    var segmentReader = MultiBundleReader.OpenSegmentReader(reader, segment, sharedHandle);
                    if (segmentReader.FileType != FileType.BundleFile)
                    {
                        segmentReader.Dispose();
                        return;
                    }

                    LoadBundleFile(segmentReader, context, physicalPath, containerDepth);
                }
            }
            finally
            {
                sharedHandle?.Release();
            }
        }

        private void LoadWebFile(FileReader reader, LoadContext context, int containerDepth = 1)
        {
            LogInfo("Loading " + reader.FullPath);
            WebFile? webFile = null;
            int handedOffCount = 0;
            try
            {
                EnsureContainerNestingDepth(containerDepth, reader.FullPath, context);
                ThrowIfCanceledOrSuperseded(context);
                webFile = new WebFile(reader);
                var baseDir = Path.GetDirectoryName(reader.FullPath);
                for (int i = 0; i < webFile.fileList.Length; i++)
                {
                    ThrowIfCanceledOrSuperseded(context);
                    var file = webFile.fileList[i];
                    if (containerDepth > 1 && file.stream.CanSeek)
                    {
                        context.AddNestedExtractedBytesOrThrow(file.stream.Length, BuildSafeContainerPath(baseDir, file.path), AssetOperationStage.Read);
                    }
                    var dummyPath = BuildSafeContainerPath(baseDir, file.path);
                    FileReader subReader;
                    try
                    {
                        subReader = new FileReader(dummyPath, file.stream);
                    }
                    catch
                    {
                        file.stream.Dispose();
                        handedOffCount = i + 1;
                        throw;
                    }
                    handedOffCount = i + 1;
                    switch (subReader.FileType)
                    {
                        case FileType.AssetsFile:
                            LoadAssetsFromMemory(subReader, context, reader.FullPath);
                            break;
                        case FileType.BundleFile:
                            LoadBundleFile(subReader, context, reader.FullPath, containerDepth + 1);
                            break;
                        case FileType.WebFile:
                            LoadWebFile(subReader, context, containerDepth + 1);
                            break;
                        case FileType.ZipFile:
                            LoadZipFile(subReader, context, containerDepth + 1);
                            break;
                        case FileType.ResourceFile:
                            RegisterResourceFileReader(subReader, context, reader.FullPath, file.fileName, file.path, subReader.FullPath);
                            break;
                        default:
                            subReader.Dispose();
                            break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (webFile?.fileList != null)
                {
                    for (int i = handedOffCount; i < webFile.fileList.Length; i++)
                    {
                        webFile.fileList[i]?.stream?.Dispose();
                    }
                }
                throw;
            }
            catch (Exception e)
            {
                long? byteOffset = TryGetReaderPosition(reader);
                if (webFile?.fileList != null)
                {
                    for (int i = handedOffCount; i < webFile.fileList.Length; i++)
                    {
                        webFile.fileList[i]?.stream?.Dispose();
                    }
                }
                context.ReportLoadError($"Error while reading web file {reader.FullPath}", e, filePath: reader.FullPath, defaultStage: AssetOperationStage.Read, byteOffset: byteOffset);
            }
            finally
            {
                reader.Dispose();
            }
        }

        private void LoadZipFile(FileReader reader, LoadContext context, int containerDepth = 1)
        {
            LogInfo("Loading " + reader.FileName);
            try
            {
                EnsureContainerNestingDepth(containerDepth, reader.FullPath, context);
                ThrowIfCanceledOrSuperseded(context);
                var archiveVirtualRoot = reader.FullPath;
                SharedFileHandle? archiveSharedHandle = reader.BaseStream is FileStream { Name.Length: > 0 } archiveFileStream
                    ? SharedFileHandle.Acquire(archiveFileStream.Name)
                    : reader.BaseStream is SubStream { SharedHandle: { } parentSharedHandle }
                        ? parentSharedHandle.AddRef()
                        : null;
                long archiveBaseOffset = reader.BaseStream is SubStream parentSubStream ? parentSubStream.Offset : 0L;

                try
                {
                using (ZipArchive archive = new ZipArchive(reader.BaseStream, ZipArchiveMode.Read))
                {
                    // Android packages (.apk/.aab/.obb) keep Unity files under "assets/" or "base/assets/".
                    bool androidUnityPackage = IsAndroidUnityPackage(archive);
                    bool ShouldLoadEntry(string normalizedEntryPath) =>
                        !string.IsNullOrEmpty(normalizedEntryPath)
                        && (!androidUnityPackage || IsInAndroidAssetsFolder(normalizedEntryPath));

                    Dictionary<string, List<(int Index, ZipArchiveEntry Entry)>> splitFiles = [with(StringComparer.Ordinal)];
                    var validatedEntries = new List<(ZipArchiveEntry Entry, string NormalizedPath, string EntryName)>();

                    // Validate all entry paths against Zip-Slip before registering or opening any payload.
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        ThrowIfCanceledOrSuperseded(context);
                        if (string.IsNullOrEmpty(entry.Name) || ArchiveContainerReader.IsDirectoryEntryName(entry.FullName))
                        {
                            continue;
                        }

                        if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                        {
                            context.ReportLoadError(
                                $"Rejected symbolic link archive entry '{entry.FullName}' in {reader.FileName}",
                                new InvalidDataException($"Blocked symbolic link archive entry '{entry.FullName}'."),
                                filePath: reader.FullPath,
                                defaultStage: AssetOperationStage.Read);
                            continue;
                        }

                        if (!ArchiveContainerReader.TrySanitizeEntryPath(entry.FullName, out string normalizedEntryPath, out string? pathError))
                        {
                            context.ReportLoadError(
                                $"Rejected unsafe archive entry '{entry.FullName}' in {reader.FileName}",
                                new InvalidDataException($"Blocked unsafe archive entry path '{entry.FullName}': {pathError}"),
                                filePath: reader.FullPath,
                                defaultStage: AssetOperationStage.Read);
                            continue;
                        }

                        if (!ShouldLoadEntry(normalizedEntryPath))
                        {
                            continue;
                        }

                        string entryFileName = ArchiveContainerReader.GetVirtualFileName(normalizedEntryPath);
                        if (TryParseZipSplitPart(entryFileName, out int suffixStart, out int partIndex))
                        {
                            string basePath = normalizedEntryPath[..^(entryFileName.Length - suffixStart)];
                            if (!splitFiles.TryGetValue(basePath, out var parts))
                            {
                                parts = new List<(int Index, ZipArchiveEntry Entry)>();
                                splitFiles.Add(basePath, parts);
                                context.ImportFilesHash.TryAdd(entryFileName[..suffixStart], 0);
                            }
                            parts.Add((partIndex, entry));
                        }
                        else
                        {
                            context.ImportFilesHash.TryAdd(entryFileName, 0);
                            validatedEntries.Add((entry, normalizedEntryPath, entryFileName));
                        }
                    }

                    foreach (var (basePath, parts) in splitFiles)
                    {
                        ThrowIfCanceledOrSuperseded(context);
                        if (currentExtractionBudget.Value?.IsExhausted == true)
                        {
                            break;
                        }
                        Stream? splitStream = null;
                        try
                        {
                            string virtualSplitPath = ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, basePath);
                            parts.Sort(static (left, right) => left.Index.CompareTo(right.Index));
                            long totalSize = 0;
                            for (int i = 0; i < parts.Count; i++)
                            {
                                var (index, part) = parts[i];
                                if (index != i)
                                {
                                    throw new InvalidDataException($"ZIP split file '{basePath}' has missing or duplicate parts.");
                                }
                                totalSize = checked(totalSize + part.Length);
                            }

                            long remainingBudget = context.Limits.MaxNestedContainerExtractedBytes - context.NestedExtractedBytes;
                            if (remainingBudget <= 0 || totalSize > remainingBudget)
                            {
                                throw AssetLimitViolation.Create(
                                    AssetDiagnosticCode.NestedVolumeExceeded,
                                    AssetOperationStage.Decompression,
                                    $"Extracting '{virtualSplitPath}' would exceed the configured nested container limit of {context.Limits.MaxNestedContainerExtractedBytes} bytes.",
                                    virtualSplitPath);
                            }

                            var extractionBudget = currentExtractionBudget.Value;
                            extractionBudget?.EnsureRoomFor(totalSize, virtualSplitPath);
                            long inMemoryLimit = GetInMemoryExtractionLimit();
                            if (ShouldExtractToTemporaryFile(totalSize, context, inMemoryLimit))
                            {
                                splitStream = BundleFile.CreateTemporaryStream(virtualSplitPath, "split", totalSize);
                            }
                            else
                            {
                                var initialCapacity = (int)Math.Min(Math.Min(Math.Max(totalSize, 0L), 16L * 1024 * 1024), Math.Max(4096L, remainingBudget));
                                splitStream = new MemoryStream(initialCapacity);
                            }

                            long totalWritten = 0;
                            var copyBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
                            try
                            {
                                foreach (var (_, part) in parts)
                                {
                                    ThrowIfCanceledOrSuperseded(context);
                                    using Stream entryStream = part.Open();
                                    long declaredPartLength = part.Length;
                                    long partBytesWritten = 0;
                                    int bytesRead;
                                    while ((bytesRead = entryStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                                    {
                                        ThrowIfCanceledOrSuperseded(context);
                                        partBytesWritten += bytesRead;
                                        totalWritten = checked(totalWritten + bytesRead);
                                        extractionBudget?.Add(bytesRead, virtualSplitPath);
                                        context.AddNestedExtractedBytesOrThrow(bytesRead, virtualSplitPath, AssetOperationStage.Decompression);
                                        if (partBytesWritten > declaredPartLength)
                                        {
                                            throw new InvalidDataException($"ZIP split part '{part.FullName}' exceeds its declared length.");
                                        }
                                        if (splitStream is MemoryStream && ShouldExtractToTemporaryFile(totalWritten, context, inMemoryLimit))
                                        {
                                            var tempStream = BundleFile.CreateTemporaryStream(virtualSplitPath, "split", Math.Max(totalSize, totalWritten));
                                            try
                                            {
                                                splitStream.Position = 0;
                                                splitStream.CopyTo(tempStream);
                                            }
                                            catch
                                            {
                                                tempStream.Dispose();
                                                throw;
                                            }
                                            splitStream.Dispose();
                                            splitStream = tempStream;
                                        }
                                        splitStream.Write(copyBuffer, 0, bytesRead);
                                    }
                                    if (partBytesWritten != declaredPartLength)
                                    {
                                        throw new EndOfStreamException($"ZIP split part '{part.FullName}' ended before its declared length.");
                                    }
                                }
                            }
                            finally
                            {
                                System.Buffers.ArrayPool<byte>.Shared.Return(copyBuffer);
                            }
                            if (splitStream is MemoryStream)
                            {
                                context.AddInMemoryExtractedBytes(totalWritten);
                            }

                            splitStream.Seek(0, SeekOrigin.Begin);
                            FileReader entryReader = new FileReader(virtualSplitPath, splitStream);
                            splitStream = null; // ownership transferred to entryReader
                            LoadZipEntry(entryReader, entryReader.FileName, basePath, archiveVirtualRoot, context, containerDepth);
                        }
                        catch (OperationCanceledException)
                        {
                            splitStream?.Dispose();
                            throw;
                        }
                        catch (InvalidDataException limitEx) when (AssetLimitViolation.TryExtract(limitEx, out var limitCode, out var limitStage, out var limitPath, out _))
                        {
                            splitStream?.Dispose();
                            context.ReportLoadError($"Error while reading zip split file {basePath}", limitEx, filePath: limitPath ?? reader.FullPath, defaultStage: limitStage);
                            if (limitCode == AssetDiagnosticCode.NestedVolumeExceeded)
                            {
                                return;
                            }
                        }
                        catch (Exception e)
                        {
                            splitStream?.Dispose();
                            context.ReportLoadError($"Error while reading zip split file {basePath}", e, filePath: reader.FullPath, defaultStage: AssetOperationStage.Decompression);
                        }
                    }

                    // Stored entries use a zero-copy SubStream/SharedFileHandle slice over the package when available.
                    var storedEntries = CanReadStoredEntriesInPlace(reader.BaseStream) ? ZipStoredEntryIndex.TryCreate(reader.BaseStream) : null;

                    // Pre-register sibling .resS/.resource files before loading .assets/.bundle entries so
                    // sibling resource lookup inside the archive succeeds regardless of entry order.
                    bool ProcessEntry(ZipArchiveEntry entry, string normalizedEntryPath, string entryName)
                    {
                        Stream? streamReader = null;
                        string virtualEntryPath = ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, normalizedEntryPath);
                        try
                        {
                            if (storedEntries != null
                                && storedEntries.TryGetStoredData(entry.FullName, out var dataOffset, out var dataSize))
                            {
                                context.AddNestedExtractedBytesOrThrow(dataSize, virtualEntryPath, AssetOperationStage.Read);
                                streamReader = archiveSharedHandle != null
                                    ? new SubStream(archiveSharedHandle, checked(archiveBaseOffset + dataOffset), dataSize)
                                    : OpenStoredEntryInPlace(reader.BaseStream, dataOffset, dataSize);
                            }
                            else
                            {
                                using (Stream entryStream = entry.Open())
                                {
                                    long entryLength = Math.Max(0L, entry.Length);
                                    streamReader = CopyContainerEntryWithLimits(entryStream, virtualEntryPath, "zipentry", entryLength,
                                        currentExtractionBudget.Value, GetInMemoryExtractionLimit(), context,
                                        () => ThrowIfCanceledOrSuperseded(context), declaredLength: entryLength,
                                        compressedLength: entry.CompressedLength,
                                        enforceDeclaredLength: true,
                                        maxCompressionRatio: MaxZipCompressionRatio);
                                }
                            }

                            FileReader entryReader = new FileReader(virtualEntryPath, streamReader);
                            streamReader = null; // ownership transferred to entryReader
                            LoadZipEntry(entryReader, entryName, normalizedEntryPath, archiveVirtualRoot, context, containerDepth);
                            return true;
                        }
                        catch (OperationCanceledException)
                        {
                            streamReader?.Dispose();
                            throw;
                        }
                        catch (InvalidDataException limitEx) when (AssetLimitViolation.TryExtract(limitEx, out var limitCode, out var limitStage, out var limitPath, out _))
                        {
                            streamReader?.Dispose();
                            context.ReportLoadError($"Error while reading zip entry {entry.FullName}", limitEx, filePath: limitPath ?? virtualEntryPath, defaultStage: limitStage);
                            if (limitCode == AssetDiagnosticCode.NestedVolumeExceeded)
                            {
                                return false;
                            }
                            return true;
                        }
                        catch (Exception e)
                        {
                            streamReader?.Dispose();
                            context.ReportLoadError($"Error while reading zip entry {entry.FullName}", e, filePath: virtualEntryPath, defaultStage: AssetOperationStage.Decompression);
                            return true;
                        }
                    }

                    for (int pass = 0; pass < 2; pass++)
                    {
                        bool resourcePass = pass == 0;
                        for (int i = 0; i < validatedEntries.Count; i++)
                        {
                            ThrowIfCanceledOrSuperseded(context);
                            if (currentExtractionBudget.Value?.IsExhausted == true)
                            {
                                break;
                            }

                            var (entry, normalizedEntryPath, entryName) = validatedEntries[i];
                            bool isResource = IsKnownResourceFileName(entryName);
                            if (isResource != resourcePass)
                            {
                                continue;
                            }

                            if (!ProcessEntry(entry, normalizedEntryPath, entryName))
                            {
                                return;
                            }
                        }
                    }
                }
                }
                finally
                {
                    archiveSharedHandle?.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                long? byteOffset = TryGetReaderPosition(reader);
                context.ReportLoadError($"Error while reading zip file {reader.FileName}", e, filePath: reader.FullPath, defaultStage: AssetOperationStage.Read, byteOffset: byteOffset);
            }
            finally
            {
                reader.Dispose();
            }
        }

        private static bool TryParseZipSplitPart(string entryName, out int suffixStart, out int partIndex)
        {
            const string splitSuffix = ".split";
            suffixStart = entryName.LastIndexOf(splitSuffix, StringComparison.Ordinal);
            partIndex = 0;
            if (suffixStart <= 0)
            {
                return false;
            }

            var suffix = entryName.AsSpan(suffixStart + splitSuffix.Length);
            return !suffix.IsEmpty && (suffix.Length == 1 || suffix[0] != '0')
                && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out partIndex);
        }

        private void LoadZipEntry(FileReader reader, string entryName, string entryPath, string archiveVirtualRoot, LoadContext context, int containerDepth)
        {
            if (reader.FileType == FileType.ResourceFile)
            {
                reader.Position = 0;
                int lastSlash = entryPath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    string siblingDirOwner = ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, entryPath.Substring(0, lastSlash));
                    RegisterResourceFileReader(reader, context, bundleOwnerPath: siblingDirOwner, entryName, entryPath, reader.FullPath);
                }
                RegisterResourceFileReader(reader, context, bundleOwnerPath: archiveVirtualRoot, entryName, entryPath, reader.FullPath);
            }
            else if (reader.FileType == FileType.AssetsFile)
            {
                int lastSlash = entryPath.LastIndexOf('/');
                string scopeOwner = lastSlash > 0
                    ? ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, entryPath.Substring(0, lastSlash))
                    : archiveVirtualRoot;
                LoadAssetsFromMemory(reader, context, originalPath: scopeOwner);
            }
            else
            {
                LoadFile(reader, context, containerDepth);
            }
        }

        private static bool CanReadStoredEntriesInPlace(Stream package)
        {
            return package is FileStream { Name.Length: > 0 } or SubStream { SharedHandle: not null };
        }

        private static SubStream OpenStoredEntryInPlace(Stream package, long dataOffset, long dataSize)
        {
            return package is SubStream { SharedHandle: { } sharedHandle } window
                ? new SubStream(sharedHandle, window.Offset + dataOffset, dataSize)
                : new SubStream(((FileStream)package).Name, dataOffset, dataSize);
        }

        private static bool IsAndroidUnityPackage(ZipArchive archive)
        {
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName;
                if (name.StartsWith("assets/bin/Data/", StringComparison.Ordinal)
                    || name.Contains("/assets/bin/Data/", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsInAndroidAssetsFolder(string entryFullName)
        {
            return entryFullName.StartsWith("assets/", StringComparison.Ordinal)
                || entryFullName.Contains("/assets/", StringComparison.Ordinal);
        }

        private string GetSpecifiedUnityVersion()
        {
            return string.IsNullOrWhiteSpace(SpecifyUnityVersion) ? "" : SpecifyUnityVersion.Trim();
        }

        private static readonly Regex UnityVersionWithSuffixRegex = new Regex(
            @"^(?<major>\d+)\.(?<minor>\d+)\.(?<build>\d+)(?<suffix>[abcfpt]\d+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex UnityVersionNumericRegex = new Regex(
            @"^(?<major>\d+)\.(?<minor>\d+)\.(?<build>\d+)(?:\.\d+)?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly string[] IgnoredFallbackExecutablePrefixes =
        {
            "UnityCrashHandler",
            "crashpad_handler",
            "unins",
            "KernelDumpAnalyzer",
            "ZFGameBrowser",
            "createdump"
        };

        private string GetUnityVersionFallback(string sourcePath)
        {
            lock (unityVersionInferenceLock)
            {
                if (!string.IsNullOrEmpty(inferredUnityVersion))
                {
                    return inferredUnityVersion;
                }

                foreach (var dataDirectory in EnumerateUnityDataDirectoryCandidates(sourcePath))
                {
                    var version = TryReadUnityVersionFromDataDirectory(dataDirectory);
                    if (string.IsNullOrEmpty(version))
                    {
                        continue;
                    }

                    inferredUnityVersion = version;
                    LogInfo($"Inferred Unity version {version} from {dataDirectory}");
                    return inferredUnityVersion;
                }

                // Fallback when no globalgamemanagers/data.unity3d is present: check ancestor
                // game directories directly for UnityPlayer.dll or paired *_Data executables.
                foreach (var directory in EnumerateUnityVersionSearchDirectories(sourcePath))
                {
                    var version = TryReadUnityVersionFromUnityPlayerDirectory(directory);
                    if (string.IsNullOrEmpty(version))
                    {
                        continue;
                    }

                    inferredUnityVersion = version;
                    LogInfo($"Inferred Unity version {version} from {directory}");
                    return inferredUnityVersion;
                }
            }

            return "";
        }

        private IEnumerable<string> EnumerateUnityVersionSearchDirectories(string sourcePath)
        {
            HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

            foreach (var root in EnumerateUnityVersionSearchRoots(sourcePath))
            {
                var directory = NormalizeUnityVersionSearchRoot(root);
                for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(directory); depth++)
                {
                    if (seen.Add(directory))
                    {
                        yield return directory;
                    }

                    try
                    {
                        directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }

        private IEnumerable<string> EnumerateUnityDataDirectoryCandidates(string sourcePath)
        {
            HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

            foreach (var root in EnumerateUnityVersionSearchRoots(sourcePath))
            {
                var directory = NormalizeUnityVersionSearchRoot(root);
                for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(directory); depth++)
                {
                    if (TryAddUnityDataDirectoryCandidate(directory, seen, out var candidate))
                    {
                        yield return candidate;
                    }

                    foreach (var child in EnumerateDirectoriesSafe(directory, "*_Data"))
                    {
                        if (TryAddUnityDataDirectoryCandidate(child, seen, out candidate))
                        {
                            yield return candidate;
                        }
                    }

                    var plainDataChild = Path.Combine(directory, "Data");
                    if (Directory.Exists(plainDataChild) && TryAddUnityDataDirectoryCandidate(plainDataChild, seen, out candidate))
                    {
                        yield return candidate;
                    }

                    // Bounded depth-2 fallback for nested build subfolders (<Root>/<Sub>/<Game>_Data or Data)
                    if (depth == 0)
                    {
                        int scannedSubdirs = 0;
                        foreach (var subDir in EnumerateDirectoriesSafe(directory, "*"))
                        {
                            if (++scannedSubdirs > 64)
                            {
                                break;
                            }

                            foreach (var nestedData in EnumerateDirectoriesSafe(subDir, "*_Data"))
                            {
                                if (TryAddUnityDataDirectoryCandidate(nestedData, seen, out candidate))
                                {
                                    yield return candidate;
                                }
                            }

                            var nestedPlainData = Path.Combine(subDir, "Data");
                            if (Directory.Exists(nestedPlainData) && TryAddUnityDataDirectoryCandidate(nestedPlainData, seen, out candidate))
                            {
                                yield return candidate;
                            }
                        }
                    }

                    try
                    {
                        directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }

        private IEnumerable<string> EnumerateUnityVersionSearchRoots(string sourcePath)
        {
            if (!string.IsNullOrWhiteSpace(ProjectRoot))
            {
                yield return ProjectRoot;
            }
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                yield return sourcePath;
            }
        }

        private static string NormalizeUnityVersionSearchRoot(string path)
        {
            if (ArchiveContainerReader.TrySplitVirtualPath(path, out string containerPath, out _))
            {
                path = containerPath;
            }

            try
            {
                path = Path.GetFullPath(path);
            }
            catch
            {
                return "";
            }

            if (Directory.Exists(path))
            {
                return path;
            }

            var parent = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(parent) ? "" : parent;
        }

        private static IEnumerable<string> EnumerateDirectoriesSafe(string directory, string searchPattern)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                yield break;
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(directory, searchPattern, SearchOption.TopDirectoryOnly);
            }
            catch
            {
                yield break;
            }

            foreach (var child in directories)
            {
                yield return child;
            }
        }

        private static bool TryAddUnityDataDirectoryCandidate(string directory, HashSet<string> seen, out string candidate)
        {
            candidate = "";
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            try
            {
                directory = Path.GetFullPath(directory);
            }
            catch
            {
                return false;
            }

            if (!File.Exists(Path.Combine(directory, "globalgamemanagers"))
                && !File.Exists(Path.Combine(directory, "data.unity3d")))
            {
                return false;
            }

            if (!seen.Add(directory))
            {
                return false;
            }

            candidate = directory;
            return true;
        }

        private string TryReadUnityVersionFromDataDirectory(string dataDirectory)
        {
            var version = TryReadUnityVersionFromSerializedFile(Path.Combine(dataDirectory, "globalgamemanagers"));
            if (!string.IsNullOrEmpty(version))
            {
                return version;
            }

            version = TryReadUnityVersionFromBundleFile(Path.Combine(dataDirectory, "data.unity3d"));
            if (!string.IsNullOrEmpty(version))
            {
                return version;
            }

            return TryReadUnityVersionFromUnityPlayerFallback(dataDirectory);
        }

        private static string TryReadUnityVersionFromUnityPlayerFallback(string dataDirectory)
        {
            if (string.IsNullOrEmpty(dataDirectory))
            {
                return "";
            }

            string? parentDir = null;
            try
            {
                parentDir = Directory.GetParent(dataDirectory)?.FullName;
            }
            catch
            {
            }

            if (!string.IsNullOrEmpty(parentDir))
            {
                var version = TryReadUnityVersionFromFileVersionInfo(Path.Combine(parentDir, "UnityPlayer.dll"));
                if (!string.IsNullOrEmpty(version))
                {
                    return version;
                }
            }

            var dataDirDllVersion = TryReadUnityVersionFromFileVersionInfo(Path.Combine(dataDirectory, "UnityPlayer.dll"));
            if (!string.IsNullOrEmpty(dataDirDllVersion))
            {
                return dataDirDllVersion;
            }

            if (!string.IsNullOrEmpty(parentDir))
            {
                var folderName = Path.GetFileName(dataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(folderName) && folderName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) && folderName.Length > 5)
                {
                    var matchingExe = Path.Combine(parentDir, folderName.Substring(0, folderName.Length - 5) + ".exe");
                    var exeVersion = TryReadUnityVersionFromFileVersionInfo(matchingExe);
                    if (!string.IsNullOrEmpty(exeVersion))
                    {
                        return exeVersion;
                    }
                }

                try
                {
                    foreach (var exePath in Directory.EnumerateFiles(parentDir, "*.exe", SearchOption.TopDirectoryOnly)
                        .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        if (IsIgnoredFallbackExecutable(Path.GetFileName(exePath)))
                        {
                            continue;
                        }

                        var exeVersion = TryReadUnityVersionFromFileVersionInfo(exePath);
                        if (!string.IsNullOrEmpty(exeVersion))
                        {
                            return exeVersion;
                        }
                    }
                }
                catch
                {
                }
            }

            return "";
        }

        private static string TryReadUnityVersionFromUnityPlayerDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                return "";
            }

            var directDllVersion = TryReadUnityVersionFromFileVersionInfo(Path.Combine(directory, "UnityPlayer.dll"));
            if (!string.IsNullOrEmpty(directDllVersion))
            {
                return directDllVersion;
            }

            var folderName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(folderName)
                && (folderName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(folderName, "Data", StringComparison.OrdinalIgnoreCase)))
            {
                var fallback = TryReadUnityVersionFromUnityPlayerFallback(directory);
                if (!string.IsNullOrEmpty(fallback))
                {
                    return fallback;
                }
            }

            foreach (var childDataDir in EnumerateDirectoriesSafe(directory, "*_Data"))
            {
                var fallback = TryReadUnityVersionFromUnityPlayerFallback(childDataDir);
                if (!string.IsNullOrEmpty(fallback))
                {
                    return fallback;
                }
            }

            var plainDataDir = Path.Combine(directory, "Data");
            if (Directory.Exists(plainDataDir))
            {
                var fallback = TryReadUnityVersionFromUnityPlayerFallback(plainDataDir);
                if (!string.IsNullOrEmpty(fallback))
                {
                    return fallback;
                }
            }

            // Bounded depth-2 fallback for nested game builds (<Root>/<Sub>/UnityPlayer.dll)
            int scanned = 0;
            foreach (var subDir in EnumerateDirectoriesSafe(directory, "*"))
            {
                if (++scanned > 64)
                {
                    break;
                }

                var nestedDllVersion = TryReadUnityVersionFromFileVersionInfo(Path.Combine(subDir, "UnityPlayer.dll"));
                if (!string.IsNullOrEmpty(nestedDllVersion))
                {
                    return nestedDllVersion;
                }
            }

            return "";
        }

        private static bool IsIgnoredFallbackExecutable(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return true;
            }

            foreach (var prefix in IgnoredFallbackExecutablePrefixes)
            {
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static string TryReadUnityVersionFromFileVersionInfo(string binaryPath)
        {
            if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath))
            {
                return "";
            }

            try
            {
                var info = FileVersionInfo.GetVersionInfo(binaryPath);
                var fromNative = TryNormalizeUnityVersionFromFileVersionInfo(
                    info.ProductVersion,
                    info.FileVersion,
                    info.FileMajorPart,
                    info.FileMinorPart,
                    info.FileBuildPart);
                if (!string.IsNullOrEmpty(fromNative))
                {
                    return fromNative;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Could not infer Unity version via FileVersionInfo from {binaryPath}: {ex.Message}");
            }

            // Cross-platform fallback: on Linux/macOS FileVersionInfo does not parse native Win32 PE
            // VS_VERSION_INFO resources from UnityPlayer.dll / game .exe binaries.
            return TryReadUnityVersionFromPeResource(binaryPath);
        }

        public static string TryReadUnityVersionFromPeResource(string binaryPath)
        {
            if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath))
            {
                return "";
            }

            try
            {
                using var fs = new FileStream(binaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < 0x80)
                {
                    return "";
                }

                Span<byte> dosHeader = stackalloc byte[0x40];
                if (!ReadExact(fs, dosHeader) || dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
                {
                    return "";
                }

                uint peOffset = BinaryPrimitives.ReadUInt32LittleEndian(dosHeader.Slice(0x3C, 4));
                if (peOffset < 0x40 || peOffset > fs.Length - 24)
                {
                    return "";
                }

                fs.Position = peOffset;
                Span<byte> coffHeader = stackalloc byte[24];
                if (!ReadExact(fs, coffHeader)
                    || coffHeader[0] != (byte)'P'
                    || coffHeader[1] != (byte)'E'
                    || coffHeader[2] != 0
                    || coffHeader[3] != 0)
                {
                    return "";
                }

                ushort numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(coffHeader.Slice(6, 2));
                ushort sizeOfOptionalHeader = BinaryPrimitives.ReadUInt16LittleEndian(coffHeader.Slice(20, 2));
                if (numberOfSections == 0 || numberOfSections > 128 || sizeOfOptionalHeader < 0x60 || sizeOfOptionalHeader > 4096)
                {
                    return "";
                }

                var optHeader = new byte[sizeOfOptionalHeader];
                if (!ReadExact(fs, optHeader))
                {
                    return "";
                }

                ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(optHeader.AsSpan(0, 2));
                int numRvaOffset;
                int dataDirsOffset;
                if (magic == 0x010B) // PE32
                {
                    numRvaOffset = 0x5C;
                    dataDirsOffset = 0x60;
                }
                else if (magic == 0x020B) // PE32+
                {
                    numRvaOffset = 0x6C;
                    dataDirsOffset = 0x70;
                }
                else
                {
                    return "";
                }

                int resourceDirOffset = dataDirsOffset + 2 * 8;
                if (sizeOfOptionalHeader < resourceDirOffset + 8)
                {
                    return "";
                }

                uint numRvaAndSizes = BinaryPrimitives.ReadUInt32LittleEndian(optHeader.AsSpan(numRvaOffset, 4));
                if (numRvaAndSizes < 3)
                {
                    return "";
                }

                uint rsrcRva = BinaryPrimitives.ReadUInt32LittleEndian(optHeader.AsSpan(resourceDirOffset, 4));
                uint rsrcSize = BinaryPrimitives.ReadUInt32LittleEndian(optHeader.AsSpan(resourceDirOffset + 4, 4));
                if (rsrcRva == 0 || rsrcSize < 16)
                {
                    return "";
                }

                int sectionTableBytes = numberOfSections * 40;
                if (fs.Position + sectionTableBytes > fs.Length)
                {
                    return "";
                }

                var sectionTable = new byte[sectionTableBytes];
                if (!ReadExact(fs, sectionTable))
                {
                    return "";
                }

                var sections = new (uint VirtualAddress, uint VirtualSize, uint RawSize, uint RawOffset)[numberOfSections];
                for (int i = 0; i < numberOfSections; i++)
                {
                    var s = sectionTable.AsSpan(i * 40, 40);
                    sections[i] = (
                        VirtualAddress: BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(12, 4)),
                        VirtualSize: BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4)),
                        RawSize: BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(16, 4)),
                        RawOffset: BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(20, 4)));
                }

                if (!TryMapPeRvaToFileOffset(sections, fs.Length, rsrcRva, out long rsrcFileBase, out _))
                {
                    return "";
                }

                // Walk 3-level Win32 resource directory: RT_VERSION (16) -> first ID -> first Language -> DATA_ENTRY
                if (!TryFindPeResourceEntry(fs, rsrcFileBase, 0, targetId: 16u, expectSubdirectory: true, out uint level2Offset))
                {
                    return "";
                }

                if (!TryFindPeResourceEntry(fs, rsrcFileBase, level2Offset, targetId: null, expectSubdirectory: true, out uint level3Offset))
                {
                    return "";
                }

                if (!TryFindPeResourceEntry(fs, rsrcFileBase, level3Offset, targetId: null, expectSubdirectory: false, out uint dataEntryOffset))
                {
                    return "";
                }

                long dataEntryFileOffset = rsrcFileBase + dataEntryOffset;
                if (dataEntryFileOffset < 0 || dataEntryFileOffset + 16 > fs.Length)
                {
                    return "";
                }

                fs.Position = dataEntryFileOffset;
                Span<byte> dataEntry = stackalloc byte[16];
                if (!ReadExact(fs, dataEntry))
                {
                    return "";
                }

                uint dataRva = BinaryPrimitives.ReadUInt32LittleEndian(dataEntry.Slice(0, 4));
                uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(dataEntry.Slice(4, 4));
                if (dataRva == 0 || dataSize < 32 || dataSize > 256 * 1024)
                {
                    return "";
                }

                if (!TryMapPeRvaToFileOffset(sections, fs.Length, dataRva, out long blobFileOffset, out long blobAvailable)
                    || dataSize > blobAvailable)
                {
                    return "";
                }

                fs.Position = blobFileOffset;
                var versionBlob = new byte[dataSize];
                if (!ReadExact(fs, versionBlob))
                {
                    return "";
                }

                int fileMajor = -1;
                int fileMinor = -1;
                int fileBuild = -1;
                int fixedSearchLimit = Math.Min(versionBlob.Length - 52, 256);
                for (int i = 0; i <= fixedSearchLimit; i += 4)
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(versionBlob.AsSpan(i, 4)) == 0xFEEF04BDu)
                    {
                        uint msVer = BinaryPrimitives.ReadUInt32LittleEndian(versionBlob.AsSpan(i + 8, 4));
                        uint lsVer = BinaryPrimitives.ReadUInt32LittleEndian(versionBlob.AsSpan(i + 12, 4));
                        fileMajor = (int)(msVer >> 16);
                        fileMinor = (int)(msVer & 0xFFFF);
                        fileBuild = (int)(lsVer >> 16);
                        break;
                    }
                }

                var productVersion = TryExtractVsVersionStringValue(versionBlob, "ProductVersion");
                var fileVersion = TryExtractVsVersionStringValue(versionBlob, "FileVersion");

                return TryNormalizeUnityVersionFromFileVersionInfo(productVersion, fileVersion, fileMajor, fileMinor, fileBuild);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Could not parse PE version resource from {binaryPath}: {ex.Message}");
                return "";
            }
        }

        private static bool ReadExact(Stream stream, Span<byte> buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(totalRead));
                if (read <= 0)
                {
                    return false;
                }
                totalRead += read;
            }
            return true;
        }

        private static bool TryMapPeRvaToFileOffset(
            (uint VirtualAddress, uint VirtualSize, uint RawSize, uint RawOffset)[] sections,
            long fileLength,
            uint rva,
            out long fileOffset,
            out long availableBytes)
        {
            for (int i = 0; i < sections.Length; i++)
            {
                var s = sections[i];
                uint span = Math.Max(s.VirtualSize, s.RawSize);
                if (rva >= s.VirtualAddress && (ulong)rva < (ulong)s.VirtualAddress + span)
                {
                    long delta = rva - s.VirtualAddress;
                    if (delta >= s.RawSize)
                    {
                        continue;
                    }

                    long offset = (long)s.RawOffset + delta;
                    long maxEnd = Math.Min(fileLength, (long)s.RawOffset + s.RawSize);
                    if (offset >= 0 && offset < maxEnd)
                    {
                        fileOffset = offset;
                        availableBytes = maxEnd - offset;
                        return true;
                    }
                }
            }

            fileOffset = 0;
            availableBytes = 0;
            return false;
        }

        private static bool TryFindPeResourceEntry(
            Stream fs,
            long rsrcFileBase,
            uint dirRelativeOffset,
            uint? targetId,
            bool expectSubdirectory,
            out uint childOffset)
        {
            childOffset = 0;
            long dirOffset = rsrcFileBase + dirRelativeOffset;
            if (dirOffset < 0 || dirOffset + 16 > fs.Length)
            {
                return false;
            }

            fs.Position = dirOffset;
            Span<byte> dirHeader = stackalloc byte[16];
            if (!ReadExact(fs, dirHeader))
            {
                return false;
            }

            ushort numNamed = BinaryPrimitives.ReadUInt16LittleEndian(dirHeader.Slice(12, 2));
            ushort numId = BinaryPrimitives.ReadUInt16LittleEndian(dirHeader.Slice(14, 2));
            int totalEntries = numNamed + numId;
            if (totalEntries == 0 || totalEntries > 4096)
            {
                return false;
            }

            int startIndex = targetId.HasValue ? numNamed : 0;
            long entriesStart = dirOffset + 16 + (long)startIndex * 8;
            int countToScan = totalEntries - startIndex;
            if (countToScan <= 0 || entriesStart + (long)countToScan * 8 > fs.Length)
            {
                return false;
            }

            fs.Position = entriesStart;
            Span<byte> entry = stackalloc byte[8];
            for (int i = 0; i < countToScan; i++)
            {
                if (!ReadExact(fs, entry))
                {
                    return false;
                }

                uint nameOrId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0, 4));
                uint offsetToData = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(4, 4));
                bool isSubdir = (offsetToData & 0x80000000u) != 0;
                if (isSubdir != expectSubdirectory)
                {
                    continue;
                }

                if (targetId.HasValue && nameOrId != targetId.Value)
                {
                    continue;
                }

                childOffset = offsetToData & 0x7FFFFFFFu;
                return true;
            }

            return false;
        }

        private static string? TryExtractVsVersionStringValue(ReadOnlySpan<byte> blob, string key)
        {
            var keyBytes = Encoding.Unicode.GetBytes(key + "\0");
            int searchStart = 6;
            while (searchStart <= blob.Length - keyBytes.Length)
            {
                int rel = blob.Slice(searchStart).IndexOf(keyBytes);
                if (rel < 0)
                {
                    return null;
                }

                int keyPos = searchStart + rel;
                int headerPos = keyPos - 6;
                if (headerPos >= 0 && (headerPos & 3) == 0)
                {
                    ushort wLength = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(headerPos, 2));
                    ushort wValueLength = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(headerPos + 2, 2));
                    ushort wType = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(headerPos + 4, 2));
                    int nodeEnd = Math.Min(blob.Length, headerPos + wLength);
                    if (wType == 1 && wLength >= 6 + keyBytes.Length && wValueLength > 0)
                    {
                        int valueStart = (keyPos + keyBytes.Length + 3) & ~3;
                        if (valueStart < nodeEnd)
                        {
                            int maxValueBytes = Math.Min(nodeEnd - valueStart, wValueLength * 2);
                            if (maxValueBytes >= 2)
                            {
                                var valSpan = blob.Slice(valueStart, maxValueBytes & ~1);
                                var decoded = Encoding.Unicode.GetString(valSpan);
                                int nulIdx = decoded.IndexOf('\0');
                                if (nulIdx >= 0)
                                {
                                    decoded = decoded.Substring(0, nulIdx);
                                }
                                decoded = decoded.Trim();
                                if (!string.IsNullOrEmpty(decoded))
                                {
                                    return decoded;
                                }
                            }
                        }
                    }
                }

                searchStart = keyPos + 2;
            }

            return null;
        }

        public static string TryNormalizeUnityVersionFromFileVersionInfo(
            string? productVersion,
            string? fileVersion,
            int fileMajorPart,
            int fileMinorPart,
            int fileBuildPart)
        {
            var normalized = TryNormalizeUnityVersionToken(productVersion);
            if (!string.IsNullOrEmpty(normalized))
            {
                return normalized;
            }

            normalized = TryNormalizeUnityVersionToken(fileVersion);
            if (!string.IsNullOrEmpty(normalized))
            {
                return normalized;
            }

            if (IsPlausibleUnityMajorVersion(fileMajorPart) && fileMinorPart >= 0 && fileBuildPart >= 0)
            {
                return $"{fileMajorPart}.{fileMinorPart}.{fileBuildPart}f1";
            }

            return "";
        }

        private static string TryNormalizeUnityVersionToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "";
            }

            var trimmed = raw.Trim();
            var splitIdx = trimmed.IndexOfAny(new[] { ' ', '\t', '(', '_' });
            var token = (splitIdx > 0 ? trimmed.Substring(0, splitIdx) : trimmed).Trim();
            if (string.IsNullOrEmpty(token))
            {
                return "";
            }

            var suffixMatch = UnityVersionWithSuffixRegex.Match(token);
            if (suffixMatch.Success
                && int.TryParse(suffixMatch.Groups["major"].Value, out var suffixedMajor)
                && IsPlausibleUnityMajorVersion(suffixedMajor))
            {
                return $"{suffixedMajor}.{suffixMatch.Groups["minor"].Value}.{suffixMatch.Groups["build"].Value}{suffixMatch.Groups["suffix"].Value.ToLowerInvariant()}";
            }

            var numericMatch = UnityVersionNumericRegex.Match(token);
            if (numericMatch.Success
                && int.TryParse(numericMatch.Groups["major"].Value, out var numericMajor)
                && IsPlausibleUnityMajorVersion(numericMajor))
            {
                return $"{numericMajor}.{numericMatch.Groups["minor"].Value}.{numericMatch.Groups["build"].Value}f1";
            }

            return "";
        }

        private static bool IsPlausibleUnityMajorVersion(int major)
        {
            return (major >= 4 && major <= 5)
                || (major >= 2017 && major <= 2030)
                || (major >= 6000 && major <= 9999);
        }

        private string TryReadUnityVersionFromSerializedFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return "";
            }

            try
            {
                using (var reader = new FileReader(path))
                {
                    if (reader.FileType != FileType.AssetsFile)
                    {
                        return "";
                    }

                    var assetsFile = new SerializedFile(reader, this);
                    if (!assetsFile.IsVersionStripped && IsConcreteUnityVersion(assetsFile.unityVersion))
                    {
                        return assetsFile.unityVersion.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                LogWarning($"Could not infer Unity version from {path}: {ex.Message}");
            }

            return "";
        }

        private string TryReadUnityVersionFromBundleFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return "";
            }

            try
            {
                using (var reader = new FileReader(path))
                {
                    if (reader.FileType != FileType.BundleFile)
                    {
                        return "";
                    }

                    reader.Position = 0;
                    _ = reader.ReadStringToNull(); // signature
                    _ = reader.ReadUInt32();       // version
                    var unityVersion = reader.ReadStringToNull();
                    var unityRevision = reader.ReadStringToNull();
                    if (IsConcreteUnityVersion(unityRevision))
                    {
                        return unityRevision.Trim();
                    }
                    if (IsConcreteUnityVersion(unityVersion))
                    {
                        return unityVersion.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                LogWarning($"Could not infer Unity version from {path}: {ex.Message}");
            }

            return "";
        }

        private static bool IsConcreteUnityVersion(string? version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return false;
            }

            var trimmed = version.Trim();
            if (trimmed.StartsWith("0.0.0", StringComparison.Ordinal)
                || trimmed.Contains('x', StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !string.IsNullOrEmpty(TryNormalizeUnityVersionToken(trimmed));
        }

        public void CheckStrippedVersion(SerializedFile assetsFile)
        {
            var specifiedUnityVersion = GetSpecifiedUnityVersion();
            if (!string.IsNullOrEmpty(specifiedUnityVersion))
            {
                assetsFile.SetVersion(specifiedUnityVersion);
                return;
            }

            if (assetsFile.IsVersionStripped)
            {
                var sourcePath = string.IsNullOrEmpty(assetsFile.originalPath) ? assetsFile.fullName : assetsFile.originalPath;
                var fallbackUnityVersion = GetUnityVersionFallback(sourcePath);
                if (string.IsNullOrEmpty(fallbackUnityVersion))
                {
                    throw new Exception("The Unity version has been stripped and could not be inferred from globalgamemanagers, data.unity3d, or UnityPlayer.dll; please set the version in the options");
                }
                assetsFile.SetVersion(fallbackUnityVersion);
            }
        }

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

        /// <param name="resetSharedState">Use false for a reader inside an active project.
        /// Other readers can still hold handles from the process-wide asset origin table.</param>
        public void Clear(bool resetSharedState)
        {
            AdvanceSessionGeneration();
            TypeTreePool.Clear();
            instanceShouldStopLoading = false;
            instanceMemoryPressureBypassed = false;

            if (resetSharedState)
            {
                DisableMemoryPressureCheck = false;
                ShouldStopLoading = false;
            }

            List<SerializedFile> filesToDispose;
            List<ManualResetEventSlim> eventsToDispose;
            List<Stream> streamsToDispose;

            lock (loadLock)
            {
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
                assetsFileListHash.Clear();

                eventsToDispose = new List<ManualResetEventSlim>(assetsFileLoadEvents.Values);
                assetsFileLoadEvents.Clear();

                DisposeResourceReaders();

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
                inferredUnityVersion = "";
                LastSkippedExternalDependencyCount = 0;
            }

            ClearDiagnostics();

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

            if (resetSharedState)
            {
                ChunkedCatalogVfsRegistry.ClearCachedReaders();
                TrimGlobalCaches();
            }
        }

        private void RollbackContext(LoadContext context)
        {
            var readersToClose = new List<FileReader>();
            var resourceReadersToClose = new HashSet<BinaryReader>(ReferenceEqualityComparer.Instance);
            var eventsToDispose = new List<ManualResetEventSlim>();

            lock (loadLock)
            {
                bool isCurrentSession = !IsGenerationStale(context);
                foreach (var assetsFile in context.LoadedAssetsFiles)
                {
                    if (assetsFile == null)
                    {
                        continue;
                    }

                    bool removed = assetsFileList.Remove(assetsFile);
                    if (removed || isCurrentSession)
                    {
                        ProjectIndex.Arena.DetachSourceFile(assetsFile);
                        assetsFile.ClearMaterializedObjects();
                        if (assetsFile.reader != null)
                        {
                            readersToClose.Add(assetsFile.reader);
                        }

                        if (isCurrentSession)
                        {
                            var loadKey = GetFileLoadKey(assetsFile);
                            assetsFileListHash.TryRemove(loadKey, out _);
                            assetsFileListHash.TryRemove(assetsFile.fullName, out _);
                            assetsFileListHash.TryRemove(assetsFile.fileName, out _);
                            if (assetsFileLoadEvents.TryRemove(loadKey, out var evt))
                            {
                                eventsToDispose.Add(evt);
                            }
                        }
                    }
                }

                if (readersToClose.Count > 0 && isCurrentSession)
                {
                    InvalidateFileIndices();
                }

                while (context.TrackedResourceReaders.TryTake(out var trackedReader))
                {
                    if (trackedReader != null)
                    {
                        resourceReadersToClose.Add(trackedReader);
                    }
                }

                if (resourceReadersToClose.Count > 0)
                {
                    foreach (var pair in resourceFileReaders.ToArray())
                    {
                        if (resourceReadersToClose.Contains(pair.Value))
                        {
                            ((ICollection<KeyValuePair<string, BinaryReader>>)resourceFileReaders).Remove(pair);
                        }
                    }

                    foreach (var ownerPair in bundleResourceFileReaders.ToArray())
                    {
                        var scoped = ownerPair.Value;
                        foreach (var entry in scoped.ToArray())
                        {
                            if (resourceReadersToClose.Contains(entry.Value))
                            {
                                ((ICollection<KeyValuePair<string, BinaryReader>>)scoped).Remove(entry);
                            }
                        }

                        if (scoped.IsEmpty)
                        {
                            bundleResourceFileReaders.TryRemove(ownerPair.Key, out _);
                        }
                    }
                }
            }

            foreach (var reader in readersToClose)
            {
                try { reader.Close(); } catch { }
            }

            foreach (var resourceReader in resourceReadersToClose)
            {
                try { resourceReader.Close(); } catch { }
            }

            foreach (var evt in eventsToDispose)
            {
                try { evt.Dispose(); } catch { }
            }

            while (context.IsolatedResourceReaders.TryTake(out var isoReader))
            {
                try { isoReader?.Close(); } catch { }
            }

            while (context.TrackedBundleStreams.TryTake(out var stream))
            {
                try { stream?.Dispose(); } catch { }
            }

            while (context.BundleStreams.TryTake(out var stream))
            {
                try { stream?.Dispose(); } catch { }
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

            List<System.Threading.SemaphoreSlim> gatesToDispose;
            lock (concurrencyGateLock)
            {
                gatesToDispose = new List<System.Threading.SemaphoreSlim>(retiredLazyGates.Count + 2);
                if (lazyLoadGate != null)
                {
                    gatesToDispose.Add(lazyLoadGate);
                    lazyLoadGate = null;
                }

                if (lazyReadGate != null)
                {
                    gatesToDispose.Add(lazyReadGate);
                    lazyReadGate = null;
                }

                if (retiredLazyGates.Count > 0)
                {
                    gatesToDispose.AddRange(retiredLazyGates);
                    retiredLazyGates.Clear();
                }
            }

            for (int i = 0; i < gatesToDispose.Count; i++)
            {
                try
                {
                    gatesToDispose[i].Dispose();
                }
                catch
                {
                }
            }
        }

        private void InvalidateFileIndices()
        {
            assetsFileIndexCache.Clear();
            FileListRevision = System.Threading.Interlocked.Increment(ref nextFileListRevision);
        }

        private static string GetFileLoadKey(SerializedFile file) =>
            file.fullName == file.originalPath ? file.fullName : file.fileName;

        public void ClearLoadedFilesKeepIndex()
        {
            var keptAnyFile = false;
            lock (loadLock)
            {
                var filesToRemove = new List<SerializedFile>();
                foreach (var assetsFile in assetsFileList)
                {
                    if (ShouldKeepFileCallback != null && ShouldKeepFileCallback(assetsFile.fileName))
                    {
                        keptAnyFile = true;
                        continue;
                    }

                    ProjectIndex.Arena.DetachSourceFile(assetsFile);

                    assetsFile.ClearMaterializedObjects();
                    if (assetsFile.reader != null)
                    {
                        assetsFile.reader.Close();
                    }
                    filesToRemove.Add(assetsFile);
                }

                foreach (var file in filesToRemove)
                {
                    assetsFileList.Remove(file);
                    assetsFileListHash.TryRemove(GetFileLoadKey(file), out _);
                }

                foreach (var eventHandle in assetsFileLoadEvents.Values)
                {
                    eventHandle.Dispose();
                }
                assetsFileLoadEvents.Clear();

                DisposeResourceReaders();

                while (bundleStreams.TryTake(out var stream))
                {
                    stream.Dispose();
                }

                InvalidateFileIndices();
            }

            if (!keptAnyFile)
            {
                LruCache.Clear();
            }
            else
            {
                LruCache.RemoveUnloaded();
            }
        }

        /// <summary>
        /// Selectively unloads the specified <see cref="SerializedFile"/> instances (such as files
        /// opened solely for a scene export) while keeping <see cref="ProjectIndex"/> intact and
        /// preserving any files protected by <paramref name="shouldKeepFile"/> or
        /// <see cref="ShouldKeepFileCallback"/>.
        /// </summary>
        public List<SerializedFile> UnloadSerializedFiles(
            IEnumerable<SerializedFile> filesToUnload,
            Func<SerializedFile, bool>? shouldKeepFile = null)
        {
            var unloaded = new List<SerializedFile>();
            if (filesToUnload == null)
            {
                return unloaded;
            }

            var candidates = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
            foreach (var sf in filesToUnload)
            {
                if (sf != null)
                {
                    candidates.Add(sf);
                }
            }

            if (candidates.Count == 0)
            {
                return unloaded;
            }

            var readersToClose = new List<FileReader>();
            var eventsToDispose = new List<ManualResetEventSlim>();

            lock (loadLock)
            {
                foreach (var sf in candidates)
                {
                    if (shouldKeepFile != null && shouldKeepFile(sf))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(sf.fileName)
                        && ShouldKeepFileCallback != null
                        && ShouldKeepFileCallback(sf.fileName))
                    {
                        continue;
                    }

                    var materialized = sf.SnapshotObjects();
                    for (int i = 0; i < materialized.Length; i++)
                    {
                        if (materialized[i] is Mesh mesh)
                        {
                            mesh.ReleaseProcessedData();
                        }
                    }

                    ProjectIndex.Arena.DetachSourceFile(sf);
                    sf.ClearMaterializedObjects();
                    sf.m_Objects?.Clear();
                    sf.m_Objects?.TrimExcess();
                    sf.ObjectInfoDic?.Clear();
                    sf.ObjectInfoDic?.TrimExcess();

                    bool removedFromList = assetsFileList.Remove(sf);
                    var loadKey = GetFileLoadKey(sf);
                    assetsFileListHash.TryRemove(loadKey, out _);
                    if (!string.IsNullOrEmpty(sf.fullName))
                    {
                        assetsFileListHash.TryRemove(sf.fullName, out _);
                    }

                    if (assetsFileLoadEvents.TryRemove(loadKey, out var evt))
                    {
                        eventsToDispose.Add(evt);
                    }

                    if (!string.IsNullOrEmpty(sf.fileName))
                    {
                        bool anotherUsesName = false;
                        for (int i = 0; i < assetsFileList.Count; i++)
                        {
                            if (string.Equals(assetsFileList[i]?.fileName, sf.fileName, StringComparison.OrdinalIgnoreCase))
                            {
                                anotherUsesName = true;
                                break;
                            }
                        }

                        if (!anotherUsesName)
                        {
                            assetsFileListHash.TryRemove(sf.fileName, out _);
                            if (assetsFileLoadEvents.TryRemove(sf.fileName, out var nameEvt) && !ReferenceEquals(nameEvt, evt))
                            {
                                eventsToDispose.Add(nameEvt);
                            }
                        }
                    }

                    if (sf.reader != null)
                    {
                        readersToClose.Add(sf.reader);
                    }

                    if (removedFromList || sf.reader != null)
                    {
                        unloaded.Add(sf);
                    }
                }

                if (unloaded.Count > 0)
                {
                    InvalidateFileIndices();
                }
            }

            foreach (var reader in readersToClose)
            {
                try
                {
                    reader.Close();
                }
                catch
                {
                }
            }

            foreach (var evt in eventsToDispose)
            {
                try
                {
                    evt.Dispose();
                }
                catch
                {
                }
            }

            if (unloaded.Count > 0)
            {
                LruCache.RemoveUnloaded();
            }

            return unloaded;
        }

        public async System.Threading.Tasks.Task IndexSingleFileInWorkerAsync(string filePath, bool highPriority = false)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            if (!LazyLoading)
            {
                await LoadFilesAsync(highPriority, new[] { filePath }, CancellationToken.None);
                return;
            }

            if (string.IsNullOrEmpty(ProjectRoot))
            {
                var dir = TryGetPhysicalDirectory(filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    lock (loadLock)
                    {
                        if (string.IsNullOrEmpty(ProjectRoot))
                        {
                            ProjectRoot = inferredFileProjectRoot = dir;
                        }
                    }
                }
            }

            var toReadFiles = ProcessingSplitFiles(new[] { filePath });
            if (toReadFiles.Length == 0)
            {
                return;
            }

            var context = new LoadContext(
                toReadFiles.Length,
                isolateStreams: true,
                limits: ReaderLimits,
                sessionGeneration: SessionGeneration,
                loggerOverride: InstanceLogger);
            context.OnLoadError = d => ReportFileReadFailure(context, d);
            foreach (var file in toReadFiles)
            {
                context.ImportFiles.Add(file);
                context.ImportFilesHash.TryAdd(ArchiveContainerReader.GetVirtualFileName(file), 0);
                context.ImportFilesHash.TryAdd(NormalizeInputPathKey(file), 0);
                context.Queue.Enqueue(file);
            }

            try
            {
                while (context.Queue.TryDequeue(out var nextFile))
                {
                    await YieldForUserInteractionIfNeededAsync(highPriority);
                    if (EffectiveShouldStopLoading)
                    {
                        break;
                    }

                    ThrowIfMemoryPressureTooHighForInstance("loading files");
                    if (EffectiveShouldStopLoading)
                    {
                        break;
                    }

                    try
                    {
                        LoadFile(nextFile, context);
                    }
                    catch (Exception ex)
                    {
                        LogError($"Error loading file {nextFile}: {ex.Message}", ex);
                        ReportFileReadFailure(context, CreateDiagnosticFromException(ex, nextFile, AssetOperationStage.Read));
                    }
                }

                ResolveExternalTypeTrees(context.LoadedAssetsFiles);
                var unprocessedFiles = ClaimUnprocessedFiles(context.LoadedAssetsFiles.ToArray());
                foreach (var assetsFile in unprocessedFiles)
                {
                    await IndexSingleSerializedFileLazyAsync(assetsFile, highPriority);
                }
            }
            finally
            {
                ReleaseIsolatedContextKeepIndex(context);
            }
        }

        /// <summary>
        /// Optional zero-I/O callback invoked inside <see cref="IndexSingleSerializedFileLazyAsync"/>
        /// using the <see cref="SerializedFile"/>, <see cref="AssetBundle"/>, and <see cref="BuildSettings"/>
        /// already parsed in memory during lazy indexing.
        /// </summary>
        public Action<SerializedFile, AssetBundle?, BuildSettings?, bool>? OnLazySerializedFileIndexed { get; set; }

        private async System.Threading.Tasks.Task IndexSingleSerializedFileLazyAsync(SerializedFile assetsFile, bool highPriority)
        {
            await YieldForUserInteractionIfNeededAsync(highPriority);

            bool keepFile = ShouldKeepFileCallback != null && ShouldKeepFileCallback(assetsFile.fileName);
            if (ProjectIndex.Arena.TryBindCachedSourceFile(assetsFile, attachSourceFile: keepFile, IsSameAssetSource))
            {
                return;
            }

            List<AssetContainerReference>? localContainers = null;
            AssetBundle? parsedAssetBundle = null;
            BuildSettings? parsedBuildSettings = null;
            bool hasGameObjects = false;
            var onLazyIndexed = OnLazySerializedFileIndexed;
            var fileOrigin = AssetHandleOrigin.Intern(assetsFile);
            using var localReader = assetsFile.reader.Clone();

            for (int objectIndex = 0; objectIndex < assetsFile.m_Objects.Count; objectIndex++)
            {
                var objectInfo = assetsFile.m_Objects[objectIndex];
                if ((objectIndex & 0x3f) == 0)
                {
                    await YieldForUserInteractionIfNeededAsync(highPriority);
                }

                if (EffectiveShouldStopLoading)
                {
                    break;
                }

                if ((objectIndex & 0xff) == 0)
                {
                    ThrowIfMemoryPressureTooHighForInstance("reading assets (lazy)");
                }

                if (EffectiveShouldStopLoading)
                {
                    break;
                }

                var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                var type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
                if (type == ClassIDType.GameObject || type == ClassIDType.SceneAsset)
                {
                    hasGameObjects = true;
                }

                string? name = null;
                if (type == ClassIDType.AssetBundle || type == ClassIDType.ResourceManager)
                {
                    try
                    {
                        var obj = CreateObjectFromReader(objectReader);
                        if (obj is AssetBundle bundle)
                        {
                            parsedAssetBundle = bundle;
                            name = bundle.m_Name;
                        }
                        else if (obj is ResourceManager)
                        {
                            name = "ResourceManager";
                        }
                        localContainers ??= new List<AssetContainerReference>();
                        localContainers.AddRange(AssetContainerProjection.CollectReferences(obj));
                    }
                    catch
                    {
                        // Fallback if container loading fails
                    }
                }
                else if (type == ClassIDType.BuildSettings && onLazyIndexed != null)
                {
                    try
                    {
                        parsedBuildSettings = new BuildSettings(objectReader);
                    }
                    catch
                    {
                        // Ignore malformed BuildSettings during lazy indexing
                    }
                }
                else
                {
                    name = AssetHandle.TryReadObjectName(objectReader);
                }

                AddLazyIndexedRecord(fileOrigin, objectInfo, type, name, sourceFile: keepFile ? assetsFile : null);
            }

            if (localContainers != null && localContainers.Count > 0)
            {
                ApplyIndexedAssetContainers(localContainers);
            }

            if (onLazyIndexed != null && !EffectiveShouldStopLoading)
            {
                try
                {
                    onLazyIndexed(assetsFile, parsedAssetBundle, parsedBuildSettings, hasGameObjects);
                }
                catch
                {
                    // Optional callback must never break lazy indexing.
                }
            }
        }

        private void AddLazyIndexedRecord(
            AssetHandleOrigin fileOrigin,
            ObjectInfo objectInfo,
            ClassIDType type,
            string? name,
            SerializedFile? sourceFile)
        {
            if (!string.IsNullOrEmpty(name))
            {
                ProjectIndex.Arena.AddCanonicalRecord(
                    fileOrigin,
                    objectInfo.m_PathID,
                    type,
                    objectInfo.byteStart,
                    objectInfo.byteSize,
                    name.AsSpan(),
                    sourceFile);
                return;
            }

            Span<char> unnamedBuf = stackalloc char[128];
            if (unnamedBuf.TryWrite($"Unnamed_{type}_{objectInfo.m_PathID}", out int charsWritten))
            {
                ProjectIndex.Arena.AddCanonicalRecord(
                    fileOrigin,
                    objectInfo.m_PathID,
                    type,
                    objectInfo.byteStart,
                    objectInfo.byteSize,
                    unnamedBuf.Slice(0, charsWritten),
                    sourceFile);
            }
            else
            {
                string fallback = $"Unnamed_{type}_{objectInfo.m_PathID}";
                ProjectIndex.Arena.AddCanonicalRecord(
                    fileOrigin,
                    objectInfo.m_PathID,
                    type,
                    objectInfo.byteStart,
                    objectInfo.byteSize,
                    fallback.AsSpan(),
                    sourceFile);
            }
        }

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

            foreach (var reference in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (projection.TryResolve(reference, out var key, out var container))
                {
                    if (!arena.ApplyContainer(key, container))
                    {
                        pendingAssetContainers.Enqueue(reference);
                    }
                }
            }
        }

        private void ReleaseIsolatedContextKeepIndex(LoadContext context)
        {
            var keptAnyFile = false;
            var readersToClose = new List<FileReader>();

            lock (loadLock)
            {
                foreach (var assetsFile in context.LoadedAssetsFiles)
                {
                    if (assetsFile == null)
                    {
                        continue;
                    }

                    if (ShouldKeepFileCallback != null && ShouldKeepFileCallback(assetsFile.fileName))
                    {
                        keptAnyFile = true;
                        continue;
                    }

                    ProjectIndex.Arena.DetachSourceFile(assetsFile);

                    assetsFile.ClearMaterializedObjects();
                    if (assetsFile.reader != null)
                    {
                        readersToClose.Add(assetsFile.reader);
                    }

                    assetsFileList.Remove(assetsFile);
                    var loadKey = GetFileLoadKey(assetsFile);
                    assetsFileListHash.TryRemove(loadKey, out _);
                    if (assetsFileLoadEvents.TryRemove(loadKey, out var eventHandle))
                    {
                        eventHandle.Dispose();
                    }
                }
                if (readersToClose.Count > 0)
                    InvalidateFileIndices();
            }

            foreach (var reader in readersToClose)
            {
                try
                {
                    reader.Close();
                }
                catch
                {
                    // Ignore reader close failure
                }
            }

            while (context.IsolatedResourceReaders.TryTake(out var resourceReader))
            {
                try
                {
                    resourceReader?.Close();
                }
                catch
                {
                    // Ignore reader close failure
                }
            }

            while (context.BundleStreams.TryTake(out var stream))
            {
                if (keptAnyFile)
                {
                    bundleStreams.Add(stream);
                }
                else
                {
                    try
                    {
                        stream?.Dispose();
                    }
                    catch
                    {
                        // Ignore stream dispose failure
                    }
                }
            }
        }

        public static Object CreateObjectFromReader(ObjectReader objectReader)
        {
            switch (objectReader.type)
            {
                case ClassIDType.Animation:
                    return new Animation(objectReader);
                case ClassIDType.AnimationClip:
                    return new AnimationClip(objectReader);
                case ClassIDType.Animator:
                    return new Animator(objectReader);
                case ClassIDType.AnimatorController:
                    return new AnimatorController(objectReader);
                case ClassIDType.AnimatorOverrideController:
                    return new AnimatorOverrideController(objectReader);
                case ClassIDType.AssetBundle:
                    return new AssetBundle(objectReader);
                case ClassIDType.AudioClip:
                    return new AudioClip(objectReader);
                case ClassIDType.Avatar:
                    return new Avatar(objectReader);
                case ClassIDType.BuildSettings:
                    return new BuildSettings(objectReader);
                case ClassIDType.Camera:
                    return new Camera(objectReader);
                case ClassIDType.ComputeShader:
                    return new ComputeShader(objectReader);
                case ClassIDType.Font:
                    return new Font(objectReader);
                case ClassIDType.GameObject:
                    return new GameObject(objectReader);
                case ClassIDType.Light:
                    return new Light(objectReader);
                case ClassIDType.LightmapSettings:
                    return new LightmapSettings(objectReader);
                case ClassIDType.LightProbes:
                    return new LightProbes(objectReader);
                case ClassIDType.LODGroup:
                    return new LODGroup(objectReader);
                case ClassIDType.Material:
                    return new Material(objectReader);
                case ClassIDType.Mesh:
                    return new Mesh(objectReader);
                case ClassIDType.MeshFilter:
                    return new MeshFilter(objectReader);
                case ClassIDType.MeshRenderer:
                    return new MeshRenderer(objectReader);
                case ClassIDType.MonoBehaviour:
                    return new MonoBehaviour(objectReader);
                case ClassIDType.MonoScript:
                    return new MonoScript(objectReader);
                case ClassIDType.MovieTexture:
                    return new MovieTexture(objectReader);
                case ClassIDType.PlayerSettings:
                    return new PlayerSettings(objectReader);
                case ClassIDType.RectTransform:
                    return new RectTransform(objectReader);
                case ClassIDType.ReflectionProbe:
                    return new ReflectionProbe(objectReader);
                case ClassIDType.RenderSettings:
                    return new RenderSettings(objectReader);
                case ClassIDType.Shader:
                    return new Shader(objectReader);
                case ClassIDType.SkinnedMeshRenderer:
                    return new SkinnedMeshRenderer(objectReader);
                case ClassIDType.SpriteRenderer:
                    return new SpriteRenderer(objectReader);
                case ClassIDType.Sprite:
                    return new Sprite(objectReader);
                case ClassIDType.SpriteAtlas:
                    return new SpriteAtlas(objectReader);
                case ClassIDType.Terrain:
                    return new Terrain(objectReader);
                case ClassIDType.TerrainData:
                    return new TerrainData(objectReader);
                case ClassIDType.TerrainLayer:
                    return new TerrainLayer(objectReader);
                case ClassIDType.TextAsset:
                    return new TextAsset(objectReader);
                case ClassIDType.Texture2D:
                    return new Texture2D(objectReader);
                case ClassIDType.Texture2DArray:
                    return new Texture2DArray(objectReader);
                case ClassIDType.Texture3D:
                    return new Texture3D(objectReader);
                case ClassIDType.Cubemap:
                    return new Cubemap(objectReader);
                case ClassIDType.Transform:
                    return new Transform(objectReader);
                case ClassIDType.VideoClip:
                    return new VideoClip(objectReader);
                case ClassIDType.VideoPlayer:
                    return new VideoPlayer(objectReader);
                case ClassIDType.ResourceManager:
                    return new ResourceManager(objectReader);
                default:
                    return new Object(objectReader);
            }
        }

        public static Type GetObjectRuntimeType(ClassIDType classId) => classId switch
        {
            ClassIDType.Animation => typeof(Animation),
            ClassIDType.AnimationClip => typeof(AnimationClip),
            ClassIDType.Animator => typeof(Animator),
            ClassIDType.AnimatorController => typeof(AnimatorController),
            ClassIDType.AnimatorOverrideController => typeof(AnimatorOverrideController),
            ClassIDType.AssetBundle => typeof(AssetBundle),
            ClassIDType.AudioClip => typeof(AudioClip),
            ClassIDType.Avatar => typeof(Avatar),
            ClassIDType.BuildSettings => typeof(BuildSettings),
            ClassIDType.Camera => typeof(Camera),
            ClassIDType.ComputeShader => typeof(ComputeShader),
            ClassIDType.Font => typeof(Font),
            ClassIDType.GameObject => typeof(GameObject),
            ClassIDType.Light => typeof(Light),
            ClassIDType.LightmapSettings => typeof(LightmapSettings),
            ClassIDType.LightProbes => typeof(LightProbes),
            ClassIDType.LODGroup => typeof(LODGroup),
            ClassIDType.Material => typeof(Material),
            ClassIDType.Mesh => typeof(Mesh),
            ClassIDType.MeshFilter => typeof(MeshFilter),
            ClassIDType.MeshRenderer => typeof(MeshRenderer),
            ClassIDType.MonoBehaviour => typeof(MonoBehaviour),
            ClassIDType.MonoScript => typeof(MonoScript),
            ClassIDType.MovieTexture => typeof(MovieTexture),
            ClassIDType.PlayerSettings => typeof(PlayerSettings),
            ClassIDType.RectTransform => typeof(RectTransform),
            ClassIDType.ReflectionProbe => typeof(ReflectionProbe),
            ClassIDType.RenderSettings => typeof(RenderSettings),
            ClassIDType.Shader => typeof(Shader),
            ClassIDType.SkinnedMeshRenderer => typeof(SkinnedMeshRenderer),
            ClassIDType.SpriteRenderer => typeof(SpriteRenderer),
            ClassIDType.Sprite => typeof(Sprite),
            ClassIDType.SpriteAtlas => typeof(SpriteAtlas),
            ClassIDType.Terrain => typeof(Terrain),
            ClassIDType.TerrainData => typeof(TerrainData),
            ClassIDType.TerrainLayer => typeof(TerrainLayer),
            ClassIDType.TextAsset => typeof(TextAsset),
            ClassIDType.Texture2D => typeof(Texture2D),
            ClassIDType.Texture2DArray => typeof(Texture2DArray),
            ClassIDType.Texture3D => typeof(Texture3D),
            ClassIDType.Cubemap => typeof(Cubemap),
            ClassIDType.Transform => typeof(Transform),
            ClassIDType.VideoClip => typeof(VideoClip),
            ClassIDType.VideoPlayer => typeof(VideoPlayer),
            ClassIDType.ResourceManager => typeof(ResourceManager),
            _ => typeof(Object)
        };

        public static bool IsClassIdCompatibleWith<TObject>(ClassIDType classId) where TObject : Object
        {
            if (typeof(TObject) == typeof(Object))
            {
                return true;
            }

            return typeof(TObject).IsAssignableFrom(GetObjectRuntimeType(classId));
        }

        private static bool IsKnownResourceFileName(string? name)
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
            var arena = ProjectIndex?.Arena;
            if (arena != null && arena.TryGetIndexByFileNameAndPathId(fileName, pathId, out arenaIndex))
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

        public Object? ResolveHandle(AssetHandle? handle, FileReader? sharedLocalReader)
        {
            if (handle == null) return null;
            if (handle.RealObject != null)
            {
                if (LazyLoading)
                {
                    LruCache.RecordAccess(handle);
                }
                return handle.RealObject;
            }

            lock (handle)
            {
                if (handle.RealObject != null)
                {
                    if (LazyLoading)
                    {
                        LruCache.RecordAccess(handle);
                    }
                    return handle.RealObject;
                }

                try
                {
                    var assetsFile = handle.SourceFile;
                    if (assetsFile == null)
                    {
                        return null;
                    }

                    // Check already-materialized objects BEFORE cloning FileReader / opening OS streams.
                    if (assetsFile.TryGetObject(handle.PathID, out var alreadyInFile) && alreadyInFile != null)
                    {
                        handle.RealObject = alreadyInFile;
                        if (LazyLoading)
                        {
                            LruCache.RecordAccess(handle);
                        }
                        return alreadyInFile;
                    }

                    if (assetsFile.reader == null)
                    {
                        return null;
                    }

                    // Guard against duplicate filenames across directories (e.g., base game vs DLC/mod folder)
                    // so a handle is never materialized against a different SerializedFile with mismatched offsets.
                    if (!string.IsNullOrEmpty(handle.OriginalPath)
                        && !string.IsNullOrEmpty(assetsFile.originalPath)
                        && !IsSameAssetSource(handle.OriginalPath, assetsFile.originalPath))
                    {
                        return null;
                    }

                    assetsFile.ObjectInfoDic.TryGetValue(handle.PathID, out var existingObjectInfo);
                    if (existingObjectInfo != null
                        && (existingObjectInfo.classID != (int)handle.Type
                            || (handle.ByteSize > 0 && (existingObjectInfo.byteStart != handle.ByteStart || existingObjectInfo.byteSize != (uint)handle.ByteSize))))
                    {
                        return null;
                    }

                    if (!assetsFile.IsTypeTreeEnabled
                        && existingObjectInfo?.serializedType is { m_Type: null, HasEmbeddedTypeTree: false, m_OldTypeHash.Length: 16 } missingType
                        && !TypeTreeStore.TryGetLearnedTypeTree(missingType.classID, missingType.m_OldTypeHash, out _)
                        && !TypeTreeStore.IsUnlearnedProbeAttempted(missingType.classID, missingType.m_OldTypeHash)
                        && ProjectIndex.Arena.Count > 0)
                    {
                        EnsureLearnedTypeTreesForStrippedFiles(new[] { assetsFile }, new[] { handle.Type });
                    }

                    FileReader? ownedLocalReader = null;
                    try
                    {
                        var activeReader = sharedLocalReader ?? (ownedLocalReader = assetsFile.reader.Clone());
                        var objectInfo = existingObjectInfo ?? new ObjectInfo
                        {
                            m_PathID = handle.PathID,
                            byteStart = handle.ByteStart,
                            byteSize = (uint)handle.ByteSize,
                            classID = (int)handle.Type,
                            serializedType = null
                        };

                        var objectReader = new ObjectReader(activeReader, assetsFile, objectInfo);
                        var obj = CreateObjectFromReader(objectReader);
                        obj.DetachTemporaryReader();

                        if (assetsFile.TryGetObject(obj.m_PathID, out var existing))
                        {
                            handle.RealObject = existing;
                            if (LazyLoading)
                            {
                                LruCache.RecordAccess(handle);
                            }
                            return existing;
                        }

                        handle.RealObject = obj;
                        assetsFile.AddObject(obj);

                        if (LazyLoading)
                        {
                            LruCache.RecordAccess(handle);
                        }
                        return obj;
                    }
                    finally
                    {
                        ownedLocalReader?.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    LogError($"Error materializing object {handle.TypeString} PathID={handle.PathID}", ex);
                    return null;
                }
            }
        }

        /// <summary>
        /// Loads external TypeTree schemas from a .tpk package file, a .json schema file, or a directory
        /// containing .tpk/.json schemas into <see cref="TypeTreeStore"/> and immediately resolves TypeTrees
        /// across all currently loaded serialized files.
        /// </summary>
        public int LoadExternalTypeTreeSchema(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Schema path must not be empty.", nameof(path));
            }

            int loadedCount;
            if (Directory.Exists(path))
            {
                loadedCount = TypeTreeStore.LoadExternalSchemaDirectory(path);
            }
            else if (File.Exists(path))
            {
                loadedCount = TypeTreeStore.LoadExternalSchemaFile(path);
            }
            else
            {
                throw new FileNotFoundException($"External TypeTree schema path not found: '{path}'.", path);
            }

            if (loadedCount > 0)
            {
                ResolveExternalTypeTrees(Array.Empty<SerializedFile>());
            }

            return loadedCount;
        }

        public static bool IsStandaloneSerializedFilePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string fileName = ArchiveContainerReader.TrySplitVirtualPath(path, out _, out _)
                ? ArchiveContainerReader.GetVirtualFileName(path)
                : Path.GetFileName(path);

            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }

            return fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("mainData", StringComparison.OrdinalIgnoreCase)
                || (fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase)
                    && fileName.Length > 5
                    && char.IsDigit(fileName[5]));
        }

        public int EnsureLearnedTypeTreesForStrippedFiles(
            IReadOnlyList<SerializedFile>? files,
            IReadOnlyCollection<ClassIDType>? targetClassIds = null,
            Func<AssetHandle, string?>? resolveSourcePath = null)
        {
            if (files == null || files.Count == 0 || ProjectIndex.Arena.Count == 0)
            {
                return 0;
            }

            HashSet<int>? allowedClassIds = null;
            if (targetClassIds != null && targetClassIds.Count > 0)
            {
                allowedClassIds = new HashSet<int>(targetClassIds.Count);
                foreach (var cid in targetClassIds)
                {
                    allowedClassIds.Add((int)cid);
                }
            }

            if (!HasUnresolvedUnprobedStrippedTypes(files, allowedClassIds))
            {
                return 0;
            }

            lock (strippedTypeTreeLearningLock)
            {
                var missingTypes = CollectUnresolvedUnprobedStrippedTypes(files, allowedClassIds);
                if (missingTypes.Count == 0)
                {
                    return 0;
                }

                var missingClassIds = new HashSet<int>(missingTypes.Count);
                for (int i = 0; i < missingTypes.Count; i++)
                {
                    missingClassIds.Add(missingTypes[i].classID);
                }

                var excludedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Count; i++)
                {
                    var sf = files[i];
                    if (sf == null) continue;
                    if (!string.IsNullOrWhiteSpace(sf.originalPath))
                        excludedPaths.Add(NormalizeInputPathKey(sf.originalPath));
                    if (!string.IsNullOrWhiteSpace(sf.fullName))
                        excludedPaths.Add(NormalizeInputPathKey(sf.fullName));
                }

                const int maxCandidatesPerClass = 2;
                const int maxTotalCandidates = 12;
                var candidatePaths = new List<string>(maxTotalCandidates);
                var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var candidatesFoundPerClass = new Dictionary<int, int>(missingClassIds.Count);
                var originIdsWithClass = new HashSet<(int OriginId, int ClassId)>();
                int satisfiedClasses = 0;

                var arena = ProjectIndex.Arena;
                int arenaCount = arena.Count;
                for (int i = 0; i < arenaCount && candidatePaths.Count < maxTotalCandidates && satisfiedClasses < missingClassIds.Count; i++)
                {
                    int classId = (int)arena.GetType(i);
                    if (!missingClassIds.Contains(classId))
                    {
                        continue;
                    }

                    candidatesFoundPerClass.TryGetValue(classId, out int foundForClass);
                    if (foundForClass >= maxCandidatesPerClass)
                    {
                        continue;
                    }

                    var origin = arena.GetOrigin(i);
                    if (!originIdsWithClass.Add((origin.OriginId, classId)))
                    {
                        continue;
                    }

                    string? candidatePath = origin.OriginalPath;
                    if (string.IsNullOrWhiteSpace(candidatePath) && resolveSourcePath != null)
                    {
                        candidatePath = resolveSourcePath(arena.MaterializeHandle(i));
                    }

                    if (string.IsNullOrWhiteSpace(candidatePath) || IsStandaloneSerializedFilePath(candidatePath))
                    {
                        continue;
                    }

                    string normalized = NormalizeInputPathKey(candidatePath);
                    if (string.IsNullOrEmpty(normalized) || excludedPaths.Contains(normalized))
                    {
                        continue;
                    }

                    if (!CanOpenCandidateBundlePath(normalized))
                    {
                        continue;
                    }

                    if (seenCandidates.Add(normalized))
                    {
                        candidatePaths.Add(normalized);
                    }

                    foundForClass++;
                    candidatesFoundPerClass[classId] = foundForClass;
                    if (foundForClass >= maxCandidatesPerClass)
                    {
                        satisfiedClasses++;
                    }
                }

                int beforeCount = TypeTreeStore.LearnedTypeTreeCount;
                for (int i = 0; i < candidatePaths.Count; i++)
                {
                    if (!HasRemainingMissingTypes(missingTypes))
                    {
                        break;
                    }

                    ProbeSourcePathForLearnedTypeTrees(candidatePaths[i]);
                }

                for (int i = 0; i < files.Count; i++)
                {
                    var sf = files[i];
                    if (sf != null)
                    {
                        sf.ResolveExternalTypeTrees(TypeTreeStore);
                    }
                }

                for (int i = 0; i < missingTypes.Count; i++)
                {
                    var t = missingTypes[i];
                    if (t.m_OldTypeHash is { Length: 16 } hash
                        && t.m_Type?.m_Nodes is not { Count: > 0 }
                        && !TypeTreeStore.TryGetLearnedTypeTree(t.classID, hash, out _))
                    {
                        TypeTreeStore.MarkUnlearnedProbeAttempted(t.classID, hash);
                    }
                }

                return Math.Max(0, TypeTreeStore.LearnedTypeTreeCount - beforeCount);
            }
        }

        private bool HasUnresolvedUnprobedStrippedTypes(
            IReadOnlyList<SerializedFile> files,
            HashSet<int>? allowedClassIds)
        {
            for (int f = 0; f < files.Count; f++)
            {
                var sf = files[f];
                if (sf == null || sf.IsTypeTreeEnabled || sf.m_Types == null || sf.m_Types.Count == 0 || sf.m_Objects == null || sf.m_Objects.Count == 0)
                {
                    continue;
                }

                for (int i = 0; i < sf.m_Types.Count; i++)
                {
                    var t = sf.m_Types[i];
                    if (t == null || t.HasEmbeddedTypeTree || t.m_Type?.m_Nodes is { Count: > 0 } || t.m_OldTypeHash is not { Length: 16 } hash)
                    {
                        continue;
                    }

                    if (allowedClassIds != null && !allowedClassIds.Contains(t.classID))
                    {
                        continue;
                    }

                    if (TypeTreeStore.TryGetLearnedTypeTree(t.classID, hash, out var learned))
                    {
                        Interlocked.CompareExchange(ref t.m_Type, learned, null);
                        continue;
                    }

                    if (!TypeTreeStore.IsUnlearnedProbeAttempted(t.classID, hash))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private List<SerializedType> CollectUnresolvedUnprobedStrippedTypes(
            IReadOnlyList<SerializedFile> files,
            HashSet<int>? allowedClassIds)
        {
            var result = new List<SerializedType>();
            for (int f = 0; f < files.Count; f++)
            {
                var sf = files[f];
                if (sf == null || sf.IsTypeTreeEnabled || sf.m_Types == null || sf.m_Types.Count == 0 || sf.m_Objects == null || sf.m_Objects.Count == 0)
                {
                    continue;
                }

                HashSet<int>? presentClassIds = null;
                for (int i = 0; i < sf.m_Types.Count; i++)
                {
                    var t = sf.m_Types[i];
                    if (t == null || t.HasEmbeddedTypeTree || t.m_Type?.m_Nodes is { Count: > 0 } || t.m_OldTypeHash is not { Length: 16 } hash)
                    {
                        continue;
                    }

                    if (allowedClassIds != null && !allowedClassIds.Contains(t.classID))
                    {
                        continue;
                    }

                    if (TypeTreeStore.TryGetLearnedTypeTree(t.classID, hash, out var learned))
                    {
                        Interlocked.CompareExchange(ref t.m_Type, learned, null);
                        continue;
                    }

                    if (TypeTreeStore.IsUnlearnedProbeAttempted(t.classID, hash))
                    {
                        continue;
                    }

                    if (presentClassIds == null)
                    {
                        presentClassIds = new HashSet<int>();
                        for (int o = 0; o < sf.m_Objects.Count; o++)
                        {
                            presentClassIds.Add(sf.m_Objects[o].classID);
                        }
                    }

                    if (presentClassIds.Contains(t.classID))
                    {
                        result.Add(t);
                    }
                }
            }

            return result;
        }

        private bool HasRemainingMissingTypes(List<SerializedType> missingTypes)
        {
            for (int i = 0; i < missingTypes.Count; i++)
            {
                var t = missingTypes[i];
                if (t.m_Type?.m_Nodes is { Count: > 0 })
                {
                    continue;
                }

                if (t.m_OldTypeHash is { Length: 16 } hash
                    && !TypeTreeStore.TryGetLearnedTypeTree(t.classID, hash, out _))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool CanOpenCandidateBundlePath(string path)
        {
            try
            {
                if (ArchiveContainerReader.TrySplitVirtualPath(path, out string containerPath, out _))
                {
                    return !string.IsNullOrWhiteSpace(containerPath) && File.Exists(Path.GetFullPath(containerPath));
                }

                return File.Exists(Path.GetFullPath(path));
            }
            catch
            {
                return false;
            }
        }

        private void ProbeSourcePathForLearnedTypeTrees(string candidatePath)
        {
            FileReader? fileReader = null;
            ArchiveContainerReader? archive = null;
            try
            {
                if (ArchiveContainerReader.TrySplitVirtualPath(candidatePath, out string containerPath, out string entryPath))
                {
                    if (ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(candidatePath, out var vfsStream, out _) && vfsStream != null)
                    {
                        try
                        {
                            fileReader = new FileReader(candidatePath, vfsStream);
                        }
                        catch
                        {
                            vfsStream.Dispose();
                            return;
                        }
                    }
                    else if (ArchiveContainerReader.IsSupportedArchiveExtension(containerPath) && File.Exists(containerPath))
                    {
                        archive = ArchiveContainerReader.Open(containerPath);
                        if (archive.TryGetEntry(entryPath, out var zipEntry) && zipEntry != null)
                        {
                            fileReader = archive.OpenEntryReader(zipEntry);
                        }
                        else
                        {
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }
                else if (File.Exists(candidatePath))
                {
                    fileReader = new FileReader(candidatePath);
                }
                else
                {
                    return;
                }

                if (fileReader.FileType == FileType.BundleFile)
                {
                    var effectiveCacheDir = EffectiveCacheDirectory;
                    using var cacheScope = BundleFile.PushCacheDirectoryScope(effectiveCacheDir);
                    using var bundleFile = new BundleFile(
                        fileReader,
                        decompressionCache: null,
                        allowParallelDecompression: false,
                        lowMemoryThresholdOverride: null,
                        serializedFilesOnly: true,
                        lazyBlockDecompression: true,
                        limits: ReaderLimits,
                        memoryBudget: null,
                        readLargeBundlesInPlace: false,
                        cacheDirectoryOverride: effectiveCacheDir);
                    for (int i = 0; i < bundleFile.fileList.Length; i++)
                    {
                        var entry = bundleFile.fileList[i];
                        if (IsKnownResourceFileName(entry.fileName ?? entry.path))
                        {
                            entry.stream.Dispose();
                            continue;
                        }

                        using var entryReader = new FileReader(entry.path, entry.stream);
                        if (entryReader.FileType == FileType.AssetsFile)
                        {
                            _ = new SerializedFile(entryReader, this, false, limits: ReaderLimits);
                        }
                    }
                }
                else if (fileReader.FileType == FileType.AssetsFile)
                {
                    _ = new SerializedFile(fileReader, this, false, limits: ReaderLimits);
                }
            }
            catch
            {
            }
            finally
            {
                fileReader?.Dispose();
                archive?.Dispose();
            }
        }

        // Attaches extracted TypeTrees and external schemas to every loaded file (they can be loaded before
        // or after the bundles) and warns about the files being read that still miss ExtractTypeTree hashes.
        private void ResolveExternalTypeTrees(IEnumerable<SerializedFile> filesBeingRead, LoadContext? context = null)
        {
            SerializedFile[] loaded;
            lock (loadLock)
            {
                loaded = assetsFileList.ToArray();
            }
            bool hasAnySchemas = TypeTreeStore.HasAnySchemas;
            foreach (var file in loaded)
            {
                if (file.ExternalTypeTreeCount > 0 || hasAnySchemas)
                {
                    file.ResolveExternalTypeTrees(TypeTreeStore);
                }
            }
            foreach (var file in filesBeingRead)
            {
                if (file.ExternalTypeTreeCount > 0)
                {
                    var message = $"{file.fileName}: {file.ExternalTypeTreeCount} type(s) keep their TypeTree in a separate TypeTree data archive (Unity ExtractTypeTree build). Open that archive together with the bundles to read script fields.";
                    LogWarning(message);
                    var warning = new AssetDiagnostic(
                        AssetDiagnosticCode.TypeTreeMissing,
                        AssetOperationStage.Read,
                        AssetDiagnosticSeverity.Warning,
                        message,
                        FilePath: file.originalPath ?? file.fullName,
                        EngineVersion: string.IsNullOrWhiteSpace(file.unityVersion) ? null : file.unityVersion);
                    if (context != null)
                    {
                        context.AddDiagnostic(warning);
                    }
                    else
                    {
                        RecordDiagnostic(warning);
                    }
                }
            }
        }

        private List<SerializedFile> ClaimUnprocessedFiles(IEnumerable<SerializedFile> files)
        {
            var result = new List<SerializedFile>();
            lock (loadLock)
            {
                foreach (var assetsFile in files)
                {
                    if (assetsFile == null || assetsFile.IsProcessed)
                    {
                        continue;
                    }

                    assetsFile.IsProcessed = true;
                    result.Add(assetsFile);
                }
            }

            return result;
        }

        private async System.Threading.Tasks.Task ReadAssetsAsync(bool highPriority, LoadContext context)
        {
            LogInfo("Read assets...");

            ResolveExternalTypeTrees(context.LoadedAssetsFiles, context);
            var filesForRead = context.LoadedAssetsFiles.ToArray();
            var progressCount = filesForRead.Sum(x => x.m_Objects.Count);
            int progressValue = 0;
            int errorCount = 0;
            ResetProgress();

            var budget = MemoryBudget;
            var workPriority = highPriority ? WorkPriority.Interactive : WorkPriority.Batch;

            if (LazyLoading)
            {
                List<SerializedFile> unprocessedFiles;
                unprocessedFiles = ClaimUnprocessedFiles(filesForRead);
                var configuredReadThreads = GetConfiguredThreadCountOrDefault("ASSETSTUDIO_LAZY_READ_THREADS", DefaultLazyReadThreadCount);
                var effectiveReadThreads = budget != null
                    ? Math.Min(configuredReadThreads, budget.Policy.MaxCpuConcurrency)
                    : configuredReadThreads;
                var maxDegreeOfParallelism = highPriority ? 1 : effectiveReadThreads;
                var lazyReadGateForOperation = highPriority ? null : GetLazyReadGate(configuredReadThreads);
                var deferredExternalContainers = new ConcurrentBag<List<AssetContainerReference>>();
                using (var semaphore = new SemaphoreSlim(maxDegreeOfParallelism))
                {
                    var tasks = unprocessedFiles.Select(async assetsFile =>
                    {
                        if (IsCanceledOrSuperseded(context))
                        {
                            return;
                        }
                        await semaphore.WaitAsync(context.CancellationToken);
                        try
                        {
                            bool gateEntered = false;
                            if (lazyReadGateForOperation != null)
                            {
                                try
                                {
                                    await lazyReadGateForOperation.WaitAsync(context.CancellationToken);
                                    gateEntered = true;
                                }
                                catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0)
                                {
                                    return;
                                }
                            }

                            try
                            {
                            using var cpuSlot = budget != null
                                ? await budget.AcquireCpuSlotAsync(workPriority, context.CancellationToken)
                                : null;
                            await YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken);
                            if (IsCanceledOrSuperseded(context))
                            {
                                return;
                            }

                            // Lookup cached handles using O(1) dictionary index
                            if (ProjectIndex.Arena.TryBindCachedSourceFile(assetsFile, attachSourceFile: true, IsSameAssetSource))
                            {
                                return;
                            }
                            else
                            {
                                List<AssetContainerReference>? localContainers = null;
                                var fileOrigin = AssetHandleOrigin.Intern(assetsFile);
                                using var localReader = assetsFile.reader.Clone();

                                for (int objectIndex = 0; objectIndex < assetsFile.m_Objects.Count; objectIndex++)
                                {
                                    var objectInfo = assetsFile.m_Objects[objectIndex];
                                    if ((Volatile.Read(ref progressValue) & 0x3f) == 0)
                                    {
                                        await YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken);
                                    }

                                    if (EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                                    {
                                        break;
                                    }

                                    if ((Volatile.Read(ref progressValue) & 0xff) == 0)
                                    {
                                        ThrowIfMemoryPressureTooHighForInstance("reading assets (lazy)");
                                    }

                                    if (EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                                    {
                                        break;
                                    }

                                    var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                                    
                                    var type = ClassIDTypeHelper.FromClassId(objectInfo.classID);

                                    string? name = null;
                                    if (type == ClassIDType.AssetBundle || type == ClassIDType.ResourceManager)
                                    {
                                        try
                                        {
                                            var obj = CreateObjectFromReader(objectReader);
                                            if (obj is AssetBundle bundle)
                                            {
                                                name = bundle.m_Name;
                                            }
                                            else if (obj is ResourceManager)
                                            {
                                                name = "ResourceManager";
                                            }
                                            localContainers ??= new List<AssetContainerReference>();
                                            localContainers.AddRange(AssetContainerProjection.CollectReferences(obj));
                                        }
                                        catch
                                        {
                                            // Fallback if container loading fails
                                        }
                                    }
                                    else
                                    {
                                        name = AssetHandle.TryReadObjectName(objectReader);
                                    }

                                    AddLazyIndexedRecord(fileOrigin, objectInfo, type, name, sourceFile: assetsFile);

                                    var currentProgress = Interlocked.Increment(ref progressValue);
                                    ReportProgress(currentProgress, progressCount);
                                }

                                if (!IsCanceledOrSuperseded(context) && localContainers != null && localContainers.Count > 0)
                                {
                                    ApplyIndexedAssetContainers(
                                        localContainers.Where(static reference => reference.Pointer.m_FileID == 0),
                                        context.CancellationToken);
                                    localContainers.RemoveAll(static reference => reference.Pointer.m_FileID == 0);
                                    if (localContainers.Count > 0)
                                    {
                                        deferredExternalContainers.Add(localContainers);
                                    }
                                }
                            }
                            }
                            finally
                            {
                                if (gateEntered && lazyReadGateForOperation != null)
                                {
                                    try { lazyReadGateForOperation.Release(); } catch (ObjectDisposedException) { }
                                }
                            }
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    });
                    await System.Threading.Tasks.Task.WhenAll(tasks);
                }

                while (!IsCanceledOrSuperseded(context) && deferredExternalContainers.TryTake(out var deferred))
                {
                    ApplyIndexedAssetContainers(deferred, context.CancellationToken);
                }
                return;
            }

            var configuredEagerReadThreads = GetConfiguredThreadCount("ASSETSTUDIO_READ_THREADS", DefaultReadThreadRatio);
            var parallelOptions = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = budget != null
                    ? Math.Max(1, Math.Min(configuredEagerReadThreads, budget.Policy.MaxCpuConcurrency))
                    : configuredEagerReadThreads,
                CancellationToken = context.CancellationToken
            };

            foreach (var assetsFile in ClaimUnprocessedFiles(filesForRead))
            {
                if (IsCanceledOrSuperseded(context))
                {
                    break;
                }

                var localObjects = new Object?[assetsFile.m_Objects.Count];

                System.Threading.Tasks.Parallel.For(
                    0,
                    assetsFile.m_Objects.Count,
                    parallelOptions,
                    () => assetsFile.reader.Clone(),
                    (objectIndex, state, localReader) =>
                    {
                        var objectInfo = assetsFile.m_Objects[objectIndex];
                        if (EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                        {
                            state.Stop();
                            return localReader;
                        }

                        if ((Volatile.Read(ref progressValue) & 0xff) == 0)
                        {
                            ThrowIfMemoryPressureTooHighForInstance("reading assets");
                        }

                        if (EffectiveShouldStopLoading || IsCanceledOrSuperseded(context))
                        {
                            state.Stop();
                            return localReader;
                        }

                        var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                        try
                        {
                            Object obj = CreateObjectFromReader(objectReader);
                            obj.DetachTemporaryReader();
                            localObjects[objectIndex] = obj;
                        }
                        catch (Exception e)
                        {
                            var errCount = Interlocked.Increment(ref errorCount);
                            if (errCount <= 100)
                            {
                                context.AddDiagnostic(CreateDiagnosticFromException(
                                    e,
                                    filePath: assetsFile.originalPath ?? assetsFile.fullName,
                                    defaultStage: AssetOperationStage.Decoding,
                                    objectPathId: objectInfo.m_PathID,
                                    assetType: objectReader.type,
                                    engineVersion: string.IsNullOrWhiteSpace(assetsFile.unityVersion) ? null : assetsFile.unityVersion,
                                    byteOffset: objectInfo.byteStart));

                                var sb = new StringBuilder();
                                sb.AppendLine("Unable to load object")
                                    .AppendLine($"Assets {assetsFile.fileName}")
                                    .AppendLine($"Path {assetsFile.originalPath}")
                                    .AppendLine($"Type {objectReader.type}")
                                    .AppendLine($"PathID {objectInfo.m_PathID}");

                                if (objectInfo.serializedType?.m_Type?.m_Nodes != null)
                                {
                                    sb.AppendLine("TypeTree Dump:");
                                    foreach (var node in objectInfo.serializedType.m_Type.m_Nodes)
                                    {
                                        sb.AppendLine($"[{node.m_Level}] {node.m_Type} {node.m_Name}");
                                    }
                                }

                                if (errCount <= 20)
                                {
                                    try
                                    {
                                        objectReader.Reset();
                                        int bytesToRead = Math.Min((int)objectInfo.byteSize, 1024);
                                        var rawBytes = objectReader.ReadBytes(bytesToRead);
                                        var hexDump = BitConverter.ToString(rawBytes).Replace("-", " ");
                                        sb.AppendLine($"Raw Object Bytes (first {bytesToRead} bytes):");
                                        sb.AppendLine(hexDump);
                                    }
                                    catch (Exception ex2)
                                    {
                                        sb.AppendLine($"Failed to dump bytes: {ex2.Message}");
                                    }
                                }

                                sb.Append(e);
                                LogError(sb.ToString());
                            }
                            else if (errCount == 101)
                            {
                                LogError("Too many errors encountered. Further error details are suppressed to maintain stability.");
                            }
                        }

                        var currentProgress = Interlocked.Increment(ref progressValue);
                        ReportProgress(currentProgress, progressCount);

                        return localReader;
                    },
                    localReader => localReader.Dispose()
                );

                if (IsCanceledOrSuperseded(context))
                {
                    break;
                }

                foreach (var obj in localObjects)
                {
                    if (obj != null)
                    {
                        assetsFile.AddObject(obj);
                    }
                }
            }
        }

        public static int GetConfiguredThreadCount(string environmentVariable, double defaultRatio)
        {
            var envValue = string.IsNullOrEmpty(environmentVariable)
                ? string.Empty
                : (Environment.GetEnvironmentVariable(environmentVariable) ?? string.Empty);
            var cacheKey = string.Concat(
                environmentVariable,
                "\u001f",
                defaultRatio.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                "\u001f",
                envValue);
            return ConfiguredThreadCountCache.GetOrAdd(
                cacheKey,
                _ => ComputeConfiguredThreadCount(environmentVariable, defaultRatio, Environment.ProcessorCount, envValue));
        }

        public static int ComputeConfiguredThreadCount(
            string environmentVariable,
            double defaultRatio,
            int? processorCountOverride = null,
            string? environmentValueOverride = null)
        {
            var value = environmentValueOverride ?? (string.IsNullOrEmpty(environmentVariable)
                ? null
                : Environment.GetEnvironmentVariable(environmentVariable));
            if (int.TryParse(value, out var configuredValue) && configuredValue > 0)
            {
                return configuredValue;
            }

            var processorCount = processorCountOverride ?? Environment.ProcessorCount;
            if (processorCount <= 1 || defaultRatio <= 0)
            {
                return 1;
            }

            var scaled = (int)Math.Floor(processorCount * defaultRatio);
            var minThreads = processorCount >= 2 ? 2 : 1;
            return Math.Min(MaxDefaultThreadCount, Math.Max(minThreads, scaled));
        }

        private System.Threading.SemaphoreSlim? GetLazyLoadGate(int limit)
        {
            return GetLazyGate(ref lazyLoadGate, ref lazyLoadGateLimit, limit);
        }

        private System.Threading.SemaphoreSlim? GetLazyReadGate(int limit)
        {
            return GetLazyGate(ref lazyReadGate, ref lazyReadGateLimit, limit);
        }

        private System.Threading.SemaphoreSlim? GetLazyGate(ref System.Threading.SemaphoreSlim? gate, ref int currentLimit, int requestedLimit)
        {
            requestedLimit = Math.Max(1, requestedLimit);
            lock (concurrencyGateLock)
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    return null;
                }

                if (gate == null || currentLimit != requestedLimit)
                {
                    if (gate != null)
                    {
                        retiredLazyGates.Add(gate);
                    }

                    gate = new System.Threading.SemaphoreSlim(requestedLimit);
                    currentLimit = requestedLimit;
                }

                return gate;
            }
        }

        private static int GetConfiguredThreadCountOrDefault(string environmentVariable, int defaultValue)
        {
            var envValue = string.IsNullOrEmpty(environmentVariable)
                ? string.Empty
                : (Environment.GetEnvironmentVariable(environmentVariable) ?? string.Empty);
            var cacheKey = string.Concat(
                environmentVariable,
                "\u001f",
                defaultValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "\u001f",
                envValue);
            return ConfiguredThreadCountOrDefaultCache.GetOrAdd(
                cacheKey,
                _ => ComputeConfiguredThreadCountOrDefault(environmentVariable, defaultValue, envValue));
        }

        private static int ComputeConfiguredThreadCountOrDefault(string environmentVariable, int defaultValue, string? environmentValueOverride = null)
        {
            var value = environmentValueOverride ?? (string.IsNullOrEmpty(environmentVariable)
                ? null
                : Environment.GetEnvironmentVariable(environmentVariable));
            if (int.TryParse(value, out var configuredValue) && configuredValue > 0)
            {
                return configuredValue;
            }

            return Math.Max(1, defaultValue);
        }

        private static int GetConfiguredMemoryLimitPercent()
        {
            var value = Environment.GetEnvironmentVariable("ASSETSTUDIO_MEMORY_LIMIT_PERCENT");
            if (int.TryParse(value, out var configuredValue) && configuredValue > 0)
            {
                return Math.Min(configuredValue, 100);
            }

            return DefaultMemoryLimitPercent;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX()
            {
                dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        private static bool TryGetLinuxAvailableMemory(out ulong availableBytes)
        {
            availableBytes = 0;
            try
            {
                if (File.Exists("/proc/meminfo"))
                {
                    ulong memAvailable = 0;
                    ulong swapFree = 0;
                    foreach (var line in File.ReadLines("/proc/meminfo"))
                    {
                        if (line.StartsWith("MemAvailable:"))
                        {
                            memAvailable = ParseMeminfoValue(line);
                        }
                        else if (line.StartsWith("SwapFree:"))
                        {
                            swapFree = ParseMeminfoValue(line);
                        }
                    }
                    availableBytes = memAvailable + swapFree;
                    return true;
                }
            }
            catch
            {
                // Ignore and fallback
            }
            return false;
        }

        private static ulong ParseMeminfoValue(string line)
        {
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && ulong.TryParse(parts[1], out var kb))
            {
                return kb * 1024;
            }
            return 0;
        }

        private void ThrowIfMemoryPressureTooHighForInstance(string operation)
        {
            var useInstanceScopedFlags = InstanceMemoryPressureCallback != null || InstanceDisableMemoryPressureCheck.HasValue;
            ThrowIfMemoryPressureTooHighCore(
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
            ThrowIfMemoryPressureTooHighCore(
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

        private static void ThrowIfMemoryPressureTooHighCore(
            string operation,
            bool disableCheck,
            Func<string, int, int, MemoryPressureResult>? callback,
            Action onContinue,
            Action onStopAndKeep)
        {
            if (disableCheck)
            {
                return;
            }

            var limitPercent = GetConfiguredMemoryLimitPercent();
            if (limitPercent >= 100)
            {
                return;
            }

            if (!TryGetMemoryLoadPercent(out var memoryLoadPercent))
            {
                return;
            }

            if (memoryLoadPercent < limitPercent)
            {
                return;
            }

            var currentTime = Environment.TickCount64;
            var prevTime = System.Threading.Interlocked.Read(ref lastGCCollectTime);
            if (currentTime - prevTime >= 5000 &&
                System.Threading.Interlocked.CompareExchange(ref lastGCCollectTime, currentTime, prevTime) == prevTime)
            {
                EvictLruCachesAcrossAllManagers(150);
                UnityFsBlockStream.TrimGlobalCache(0);
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            if (TryGetMemoryLoadPercent(out memoryLoadPercent) && memoryLoadPercent >= limitPercent)
            {
                bool isRealPressure = true;
                const ulong minAvailableCommitBytes = 1536UL * 1024UL * 1024UL; // 1.5 GB

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    var memStatus = new MEMORYSTATUSEX();
                    if (GlobalMemoryStatusEx(memStatus))
                    {
                        if (memStatus.ullAvailPageFile >= minAvailableCommitBytes)
                        {
                            isRealPressure = false;
                        }
                    }
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    if (TryGetLinuxAvailableMemory(out var availableBytes))
                    {
                        if (availableBytes >= minAvailableCommitBytes)
                        {
                            isRealPressure = false;
                        }
                    }
                }

                if (isRealPressure)
                {
                    if (callback != null)
                    {
                        var result = callback(operation, memoryLoadPercent, limitPercent);
                        if (result == MemoryPressureResult.Continue)
                        {
                            onContinue();
                            return;
                        }
                        else if (result == MemoryPressureResult.StopAndKeep)
                        {
                            onStopAndKeep();
                            return;
                        }
                    }
                    throw new MemoryPressureException(operation, memoryLoadPercent, limitPercent);
                }
            }
        }

        private static bool TryGetMemoryLoadPercent(out int memoryLoadPercent)
        {
            memoryLoadPercent = 0;
            var memoryInfo = GC.GetGCMemoryInfo();
            if (memoryInfo.HighMemoryLoadThresholdBytes <= 0 || memoryInfo.MemoryLoadBytes <= 0)
            {
                return false;
            }

            memoryLoadPercent = (int)Math.Ceiling(memoryInfo.MemoryLoadBytes * 100d / memoryInfo.HighMemoryLoadThresholdBytes);
            return true;
        }

        private void ProcessAssets(LoadContext? context = null)
        {
            LogInfo("Process Assets...");

            SerializedFile[] snapshot;
            lock (loadLock)
            {
                if (context != null && IsCanceledOrSuperseded(context))
                {
                    return;
                }
                snapshot = assetsFileList.ToArray();
            }

            var processOptions = new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = GetConfiguredThreadCount("ASSETSTUDIO_PROCESS_THREADS", DefaultReadThreadRatio),
                CancellationToken = context?.CancellationToken ?? CancellationToken.None
            };

            var spriteAtlasEntries = new List<KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>>?[snapshot.Length];

            System.Threading.Tasks.Parallel.For(0, snapshot.Length, processOptions, fileIndex =>
            {
                if (context != null && IsCanceledOrSuperseded(context))
                {
                    return;
                }

                var assetsFile = snapshot[fileIndex];
                List<KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>>? entries = null;
                foreach (var obj in assetsFile.Objects)
                {
                    if (obj is SpriteAtlas m_SpriteAtlas && m_SpriteAtlas.m_RenderDataMap != null)
                    {
                        entries ??= new List<KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>>(m_SpriteAtlas.m_RenderDataMap.Count);
                        foreach (var key in m_SpriteAtlas.m_RenderDataMap.Keys)
                        {
                            entries.Add(new KeyValuePair<KeyValuePair<Guid, long>, SpriteAtlas>(key, m_SpriteAtlas));
                        }
                    }
                }

                spriteAtlasEntries[fileIndex] = entries;
            });

            if (context != null && IsCanceledOrSuperseded(context))
            {
                return;
            }

            var spriteAtlasCache = new Dictionary<KeyValuePair<Guid, long>, SpriteAtlas>();
            foreach (var entries in spriteAtlasEntries)
            {
                if (entries == null)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    spriteAtlasCache[entry.Key] = entry.Value;
                }
            }

            var gameObjects = snapshot
                .SelectMany(assetsFile => assetsFile.Objects)
                .OfType<GameObject>()
                .ToArray();

            System.Threading.Tasks.Parallel.ForEach(gameObjects, processOptions, m_GameObject =>
            {
                if (context != null && IsCanceledOrSuperseded(context))
                {
                    return;
                }

                foreach (var pptr in m_GameObject.m_Components)
                {
                    if (pptr.TryGet(out var m_Component))
                    {
                        switch (m_Component)
                        {
                            case Transform m_Transform:
                                m_GameObject.m_Transform = m_Transform;
                                break;
                            case MeshRenderer m_MeshRenderer:
                                m_GameObject.m_MeshRenderer = m_MeshRenderer;
                                break;
                            case MeshFilter m_MeshFilter:
                                m_GameObject.m_MeshFilter = m_MeshFilter;
                                break;
                            case SkinnedMeshRenderer m_SkinnedMeshRenderer:
                                m_GameObject.m_SkinnedMeshRenderer = m_SkinnedMeshRenderer;
                                break;
                            case SpriteRenderer m_SpriteRenderer:
                                m_GameObject.m_SpriteRenderer = m_SpriteRenderer;
                                break;
                            case Animator m_Animator:
                                m_GameObject.m_Animator = m_Animator;
                                break;
                            case Animation m_Animation:
                                m_GameObject.m_Animation = m_Animation;
                                break;
                        }
                    }
                }
            });

            foreach (var assetsFile in snapshot)
            {
                if (context != null && IsCanceledOrSuperseded(context))
                {
                    return;
                }

                foreach (var obj in assetsFile.Objects)
                {
                    if (obj is SpriteAtlas m_SpriteAtlas)
                    {
                        foreach (var m_PackedSprite in m_SpriteAtlas.m_PackedSprites)
                        {
                            if (m_PackedSprite.TryGet(out var m_Sprite))
                            {
                                if (m_Sprite.m_SpriteAtlas == null)
                                {
                                    m_Sprite.m_SpriteAtlas = new PPtr<SpriteAtlas>(0, 0, m_Sprite.assetsFile);
                                    m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                }
                                else if (m_Sprite.m_SpriteAtlas.IsNull)
                                {
                                    m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                }
                                else
                                {
                                    m_Sprite.m_SpriteAtlas.TryGet(out var m_SpriteAtlaOld);
                                    if (m_SpriteAtlaOld != null && m_SpriteAtlaOld.m_IsVariant)
                                    {
                                        m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                    }
                                }
                            }
                        }
                    }
                    else if (obj is Sprite m_Sprite)
                    {
                        if ((m_Sprite.m_SpriteAtlas == null || m_Sprite.m_SpriteAtlas.IsNull) && m_Sprite.m_RenderDataKey.Key != Guid.Empty)
                        {
                            if (spriteAtlasCache.TryGetValue(m_Sprite.m_RenderDataKey, out var atlas))
                            {
                                m_Sprite.m_SpriteAtlas ??= new PPtr<SpriteAtlas>(0, 0, m_Sprite.assetsFile);
                                m_Sprite.m_SpriteAtlas.Set(atlas);
                            }
                        }
                    }
                }
            }
        }

        public class AssetLruCache
        {
            public const long DefaultMaxByteBudget = 256L * 1024 * 1024;

            private sealed class LruEntry
            {
                public readonly AssetHandle Handle;
                public long EstimatedBytes;

                public LruEntry(AssetHandle handle, long estimatedBytes)
                {
                    Handle = handle;
                    EstimatedBytes = estimatedBytes;
                }
            }

            private readonly int maxCapacity;
            private long maxByteBudget;
            private long currentEstimatedBytes;
            private readonly LinkedList<LruEntry> list = new LinkedList<LruEntry>();
            private readonly Dictionary<string, LinkedListNode<LruEntry>> map = new Dictionary<string, LinkedListNode<LruEntry>>(StringComparer.Ordinal);
            private readonly object cacheLock = new object();
            private int evictionSuspendCount;

            public AssetLruCache(int capacity)
                : this(capacity, DefaultMaxByteBudget)
            {
            }

            public AssetLruCache(int capacity, long maxByteBudget)
            {
                maxCapacity = Math.Max(1, capacity);
                this.maxByteBudget = Math.Max(0, maxByteBudget);
            }

            public int Count
            {
                get
                {
                    lock (cacheLock)
                    {
                        return list.Count;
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
                    lock (cacheLock)
                    {
                        maxByteBudget = Math.Max(0, value);
                        if (evictionSuspendCount == 0)
                        {
                            EvictOverBudgetUnlocked(keepAtLeastOne: false);
                        }
                    }
                }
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
                    long rawBytes = tex.image_data != null ? Math.Max(0L, tex.image_data.Size) : 0L;
                    return Math.Max(4096L, Math.Min(rawBytes, handle.ByteSize > 0 ? handle.ByteSize : rawBytes));
                }

                return Math.Max(512L, handle.ByteSize);
            }

            public void RecordAccess(AssetHandle handle)
            {
                if (handle == null || string.IsNullOrEmpty(handle.UniqueID)) return;

                long estimatedBytes = EstimateHandleBytes(handle);
                lock (cacheLock)
                {
                    if (map.TryGetValue(handle.UniqueID, out var node))
                    {
                        currentEstimatedBytes -= node.Value.EstimatedBytes;
                        node.Value.EstimatedBytes = estimatedBytes;
                        currentEstimatedBytes += estimatedBytes;
                        list.Remove(node);
                        list.AddFirst(node);
                    }
                    else
                    {
                        var newNode = new LinkedListNode<LruEntry>(new LruEntry(handle, estimatedBytes));
                        list.AddFirst(newNode);
                        map[handle.UniqueID] = newNode;
                        currentEstimatedBytes += estimatedBytes;
                    }

                    if (evictionSuspendCount == 0)
                    {
                        EvictOverBudgetUnlocked(keepAtLeastOne: true);
                    }
                }
            }

            public void EvictToBudget(bool keepAtLeastOne = false)
            {
                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0)
                    {
                        return;
                    }

                    RecomputeEstimatedBytesUnlocked();
                    EvictOverBudgetUnlocked(keepAtLeastOne: keepAtLeastOne);
                }
            }

            public int EvictOversizedEntriesExcept(string? protectedUniqueId)
            {
                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0 || maxByteBudget <= 0)
                    {
                        return 0;
                    }

                    RecomputeEstimatedBytesUnlocked();
                    if (currentEstimatedBytes <= maxByteBudget)
                    {
                        return 0;
                    }

                    int evicted = 0;
                    var node = list.Last;
                    while (node != null && currentEstimatedBytes > maxByteBudget)
                    {
                        var prev = node.Previous;
                        var entry = node.Value;
                        if (!string.IsNullOrEmpty(protectedUniqueId)
                            && string.Equals(entry.Handle.UniqueID, protectedUniqueId, StringComparison.Ordinal))
                        {
                            node = prev;
                            continue;
                        }

                        EvictHandle(entry.Handle);
                        list.Remove(node);
                        map.Remove(entry.Handle.UniqueID);
                        currentEstimatedBytes = Math.Max(0, currentEstimatedBytes - entry.EstimatedBytes);
                        evicted++;
                        node = prev;
                    }

                    if (evicted >= 4096 || (evicted > 0 && map.Count == 0))
                    {
                        map.TrimExcess();
                    }

                    return evicted;
                }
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
                lock (cacheLock)
                {
                    if (evictionSuspendCount > 0)
                    {
                        evictionSuspendCount--;
                    }

                    if (evictionSuspendCount == 0)
                    {
                        if (maxByteBudget > 0)
                        {
                            RecomputeEstimatedBytesUnlocked();
                        }
                        EvictOverBudgetUnlocked(keepAtLeastOne: false);
                    }
                }
            }

            private void RecomputeEstimatedBytesUnlocked()
            {
                long total = 0;
                var node = list.First;
                while (node != null)
                {
                    long est = EstimateHandleBytes(node.Value.Handle);
                    node.Value.EstimatedBytes = est;
                    total += est;
                    node = node.Next;
                }
                currentEstimatedBytes = total;
            }

            private void EvictOverBudgetUnlocked(bool keepAtLeastOne)
            {
                int minRemaining = keepAtLeastOne ? 1 : 0;
                int evicted = 0;
                while (list.Count > maxCapacity
                    || (maxByteBudget > 0 && currentEstimatedBytes > maxByteBudget && list.Count > minRemaining))
                {
                    if (!EvictLastUnlocked())
                    {
                        break;
                    }
                    evicted++;
                }

                if (evicted >= 4096 || (evicted > 0 && map.Count == 0))
                {
                    map.TrimExcess();
                }
            }

            private bool EvictLastUnlocked()
            {
                var lastNode = list.Last;
                if (lastNode == null)
                {
                    return false;
                }

                var entry = lastNode.Value;
                EvictHandle(entry.Handle);
                list.RemoveLast();
                map.Remove(entry.Handle.UniqueID);
                currentEstimatedBytes = Math.Max(0, currentEstimatedBytes - entry.EstimatedBytes);
                return true;
            }

            public void EvictLeastRecentlyUsed()
            {
                lock (cacheLock)
                {
                    EvictLastUnlocked();
                }
            }

            public void EvictCount(int count)
            {
                if (count <= 0)
                {
                    return;
                }

                lock (cacheLock)
                {
                    if (evictionSuspendCount != 0)
                    {
                        return;
                    }

                    int evicted = 0;
                    for (int i = 0; i < count && list.Count > 0; i++)
                    {
                        if (!EvictLastUnlocked())
                        {
                            break;
                        }
                        evicted++;
                    }

                    if (evicted >= 1024 || (evicted > 0 && map.Count == 0))
                    {
                        map.TrimExcess();
                    }
                }
            }

            public void Clear()
            {
                lock (cacheLock)
                {
                    list.Clear();
                    map.Clear();
                    map.TrimExcess();
                    currentEstimatedBytes = 0;
                }
            }

            public void RemoveUnloaded()
            {
                lock (cacheLock)
                {
                    var node = list.First;
                    while (node != null)
                    {
                        var next = node.Next;
                        var entry = node.Value;
                        var handle = entry.Handle;
                        if (handle.RealObject == null || handle.SourceFile == null)
                        {
                            list.Remove(node);
                            map.Remove(handle.UniqueID);
                            currentEstimatedBytes = Math.Max(0, currentEstimatedBytes - entry.EstimatedBytes);
                        }
                        node = next;
                    }
                }
            }

            private void EvictHandle(AssetHandle handle)
            {
                lock (handle)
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
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using AssetStudio.Containers;

namespace AssetStudio;

internal sealed class LoadContext
{
    public readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();
    public readonly ConcurrentBag<string> ImportFiles = new ConcurrentBag<string>();
    public readonly ConcurrentBag<SerializedFile> LoadedAssetsFiles = new ConcurrentBag<SerializedFile>();
    public readonly ConcurrentDictionary<string, byte> ImportFilesHash = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
    public readonly ConcurrentDictionary<string, byte> NoExistFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
    public readonly ConcurrentBag<Stream> BundleStreams = new ConcurrentBag<Stream>();
    public readonly ConcurrentBag<Stream> TrackedBundleStreams = new ConcurrentBag<Stream>();
    public readonly ConcurrentBag<BinaryReader> IsolatedResourceReaders = new ConcurrentBag<BinaryReader>();
    // Written only while holding the owning manager's load lock.
    internal Stack<ResourceReaderRegistry.Replacement>? ReplacedResources;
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
    internal readonly TypeTreeStore? TypeTreeStore;
    public readonly CancellationToken CancellationToken;
    public readonly long SessionGeneration;
    public readonly bool TrackExplicitUnsupportedFiles;
    public readonly bool AllowCompanionResourceFiles;
    public readonly HashSet<string>? ExplicitInputPaths;
    public readonly Action<AssetDiagnostic>? OnDiagnostic;
    public readonly ILogger? LoggerOverride;
    public bool StrictInput { get; init; }
    public bool ReportFailures { get; init; }
    public bool SuppressInfoLogs { get; init; }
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

    public void EnqueueInputs(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            ImportFiles.Add(file);
            ImportFilesHash.TryAdd(ArchiveContainerReader.GetVirtualFileName(file), 0);
            ImportFilesHash.TryAdd(AssetsManager.NormalizeInputPathKey(file), 0);
            Queue.Enqueue(file);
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
        var diagnostic = AssetLoadDiagnostics.FromException(
            error,
            filePath,
            defaultStage,
            engineVersion: engineVersion,
            byteOffset: byteOffset);
        bool alreadyRecorded = DiagnosticExceptionClassifier.IsRecorded(error);
        DiagnosticExceptionClassifier.MarkRecorded(error);
        if (alreadyRecorded)
        {
            if (ReportFailures)
            {
                Interlocked.CompareExchange(ref FirstLoadError,
                    new InvalidDataException($"{message}: {error.Message}", error), null);
            }
            return;
        }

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
        ILogger? loggerOverride = null,
        TypeTreeStore? typeTreeStore = null)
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
        TypeTreeStore = typeTreeStore;
    }
}

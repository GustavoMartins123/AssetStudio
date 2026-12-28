using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;
using AssetStudio.Scheduling;
using AssetStudio.Storage;

namespace AssetStudio.Analysis;

public sealed class ProjectAnalysisService
{
    public const string AnalysisFileName = "analysis.json";
    public const string Il2CppScriptIndexFileName = "il2cpp-script-index.json";
    public const string AddressablesIndexFileName = "addressables-index.json";
    public const string DecryptionHintsFileName = "decryption-hints.json";
    private const string ExternalDumperOutputFolderName = "il2cppdumper";

    private static readonly Lazy<JsonSerializerOptions> JsonOptionsLazy = new(static () => new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    });
    private static JsonSerializerOptions JsonOptions => JsonOptionsLazy.Value;

    private static readonly Lazy<ProjectAnalysisService> s_shared = new(static () => new ProjectAnalysisService());
    public static ProjectAnalysisService Shared => s_shared.Value;

    private readonly string _cacheBaseDirectory;
    private readonly Lazy<ProjectRuntimeDetector> _runtimeDetector;
    private readonly Lazy<Il2CppDumperArtifactImporter> _dumperImporter;
    private readonly Lazy<AddressablesCatalogAnalyzer> _addressablesAnalyzer;
    private sealed class ProjectLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private readonly object _projectLocksGate = new();
    private readonly Dictionary<string, ProjectLockEntry> _projectLocks = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, ProjectAnalysisReport>? AnalysisUpdated;

    public ProjectAnalysisService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AssetStudio",
            "ProjectAnalysis"))
    {
    }

    public ProjectAnalysisService(string cacheBaseDirectory)
        : this(cacheBaseDirectory, null, null, null)
    {
    }

    internal ProjectAnalysisService(
        string cacheBaseDirectory,
        ProjectRuntimeDetector? runtimeDetector = null,
        Il2CppDumperArtifactImporter? dumperImporter = null,
        AddressablesCatalogAnalyzer? addressablesAnalyzer = null)
    {
        if (string.IsNullOrWhiteSpace(cacheBaseDirectory))
        {
            throw new ArgumentException("Cache base directory must not be empty.", nameof(cacheBaseDirectory));
        }

        _cacheBaseDirectory = Path.GetFullPath(cacheBaseDirectory);
        _runtimeDetector = new Lazy<ProjectRuntimeDetector>(() => runtimeDetector ?? new ProjectRuntimeDetector());
        _dumperImporter = new Lazy<Il2CppDumperArtifactImporter>(() => dumperImporter ?? new Il2CppDumperArtifactImporter());
        _addressablesAnalyzer = new Lazy<AddressablesCatalogAnalyzer>(() => addressablesAnalyzer ?? new AddressablesCatalogAnalyzer());
    }

    public string CacheBaseDirectory => _cacheBaseDirectory;

    public string GetProjectCacheDirectory(string projectRoot)
    {
        var hash = ProjectRuntimeDetector.ComputeProjectHash(projectRoot);
        return Path.Combine(_cacheBaseDirectory, hash);
    }

    public ProjectAnalysisReport? TryLoadCachedReport(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return null;
        }

        var path = Path.Combine(GetProjectCacheDirectory(projectRoot), AnalysisFileName);
        var report = TryReadJson<ProjectAnalysisReport>(path);
        if (report != null)
        {
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Metadata, projectRoot);
        }
        else
        {
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Metadata, projectRoot);
        }

        return report;
    }

    public ProjectAnalysisResult? TryLoadCachedResult(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return null;
        }

        var dir = GetProjectCacheDirectory(projectRoot);
        var report = TryReadJson<ProjectAnalysisReport>(Path.Combine(dir, AnalysisFileName));
        if (report == null)
        {
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Metadata, projectRoot);
            return null;
        }

        var scriptIndex = TryReadJson<Il2CppScriptIndex>(Path.Combine(dir, Il2CppScriptIndexFileName));
        var addressables = TryReadJson<AddressablesIndex>(Path.Combine(dir, AddressablesIndexFileName));
        var hints = TryReadJson<DecryptionHintsReport>(Path.Combine(dir, DecryptionHintsFileName));

        if (scriptIndex == null || addressables == null || hints == null)
        {
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Metadata, projectRoot);
            return null;
        }

        CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Metadata, projectRoot);
        return new ProjectAnalysisResult
        {
            Report = report,
            ScriptIndex = scriptIndex,
            AddressablesIndex = addressables,
            DecryptionHints = hints,
            FromCache = true
        };
    }

    public void DeleteProjectAnalysisCache(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return;
        }

        try
        {
            var normalizedBase = StoragePathProtection.NormalizeFullPath(_cacheBaseDirectory);
            var normalizedTarget = StoragePathProtection.NormalizeFullPath(GetProjectCacheDirectory(projectRoot));
            var protectedRoots = TempStorageRouter.Default.GetProtectedRoots();

            if (!StoragePathProtection.IsStrictlyInsideRoot(normalizedBase, normalizedTarget)
                || StoragePathProtection.HasReparsePointInChain(normalizedBase, normalizedTarget)
                || StoragePathProtection.IsProtectedPath(normalizedTarget, protectedRoots)
                || StoragePathProtection.ContainsProtectedDescendant(normalizedTarget, protectedRoots))
            {
                Logger.Warning($"Refused to delete unsafe or protected project analysis cache '{normalizedTarget}'.");
                return;
            }

            if (Directory.Exists(normalizedTarget))
            {
                Directory.Delete(normalizedTarget, recursive: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: projectRoot);
            Logger.Warning(
                $"[{classified.Code}] Failed to delete project analysis cache for '{projectRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public async Task<ProjectAnalysisResult> AnalyzeProjectAsync(
        string projectRoot,
        ProjectAnalysisOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ProjectAnalysisOptions();

        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            var missingRoot = projectRoot ?? string.Empty;
            var failedReport = new ProjectAnalysisReport
            {
                ProjectRoot = missingRoot,
                ProjectHash = ProjectRuntimeDetector.ComputeProjectHash(missingRoot),
                Status = ProjectAnalysisStatus.Failed,
                AnalyzedAtUtc = DateTime.UtcNow,
                ErrorMessage = string.IsNullOrWhiteSpace(missingRoot)
                    ? "Project root path is empty."
                    : $"Project root directory does not exist: {missingRoot}"
            };

            PublishUpdate(missingRoot, failedReport);
            return new ProjectAnalysisResult
            {
                Report = failedReport,
                ScriptIndex = new Il2CppScriptIndex { ProjectRoot = missingRoot },
                AddressablesIndex = new AddressablesIndex { ProjectRoot = missingRoot },
                DecryptionHints = new DecryptionHintsReport { ProjectRoot = missingRoot },
                FromCache = false
            };
        }

        var fullRoot = Path.GetFullPath(projectRoot);
        var projectHash = ProjectRuntimeDetector.ComputeProjectHash(fullRoot);
        ProjectLockEntry lockEntry;
        lock (_projectLocksGate)
        {
            if (!_projectLocks.TryGetValue(projectHash, out lockEntry!))
            {
                lockEntry = new ProjectLockEntry();
                _projectLocks[projectHash] = lockEntry;
            }

            lockEntry.RefCount++;
        }

        bool gateAcquired = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;
            return await AnalyzeProjectCoreAsync(fullRoot, projectHash, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (gateAcquired)
            {
                lockEntry.Semaphore.Release();
            }

            bool disposeEntry = false;
            lock (_projectLocksGate)
            {
                lockEntry.RefCount--;
                if (lockEntry.RefCount == 0 && _projectLocks.TryGetValue(projectHash, out var current) && ReferenceEquals(current, lockEntry))
                {
                    _projectLocks.Remove(projectHash);
                    disposeEntry = true;
                }
            }

            if (disposeEntry)
            {
                lockEntry.Semaphore.Dispose();
            }
        }
    }

    private static Task<T> RunBackgroundWorkAsync<T>(
        Func<CancellationToken, T> work,
        string source,
        CancellationToken cancellationToken)
    {
        return GlobalWorkloadCoordinator.Default.RunAsync(
            new WorkloadDescriptor(WorkloadKind.Background, WorkloadPriority.Background, Source: source),
            ct => Task.Run(() => work(ct), ct),
            cancellationToken);
    }

    private async Task<ProjectAnalysisResult> AnalyzeProjectCoreAsync(
        string fullRoot,
        string projectHash,
        ProjectAnalysisOptions options,
        CancellationToken cancellationToken)
    {
        var cacheDir = Path.Combine(_cacheBaseDirectory, projectHash);
        var externalOutputDir = Path.Combine(cacheDir, ExternalDumperOutputFolderName);

        var pendingReport = new ProjectAnalysisReport
        {
            ProjectRoot = fullRoot,
            ProjectHash = projectHash,
            Status = ProjectAnalysisStatus.Pending
        };
        PublishUpdate(fullRoot, pendingReport);

        try
        {
            var extraArtifactDirs = new List<string> { externalOutputDir };
            if (!string.IsNullOrWhiteSpace(options.CustomIl2CppArtifactsDirectory))
            {
                extraArtifactDirs.Add(options.CustomIl2CppArtifactsDirectory);
            }

            // Lightweight signature & runtime detection
            var detection = await RunBackgroundWorkAsync(
                ct => _runtimeDetector.Value.Detect(fullRoot, extraArtifactDirs, ct),
                "ProjectAnalysisService.DetectRuntime",
                cancellationToken).ConfigureAwait(false);

            // Check cached analysis before doing deeper parsing or tool execution
            if (!options.ForceRefresh)
            {
                var cached = TryLoadCachedResult(fullRoot);
                if (cached != null
                    && cached.Report.Status == ProjectAnalysisStatus.Ready
                    && string.Equals(cached.Report.Signature, detection.Signature, StringComparison.Ordinal)
                    && !ShouldRunExternalDumperForCacheBypass(detection, options))
                {
                    PublishUpdate(fullRoot, cached.Report);
                    return cached;
                }
            }

            // Transition to Running
            var runningReport = BuildReportFromDetection(detection, ProjectAnalysisStatus.Running);
            PublishUpdate(fullRoot, runningReport);

            var warnings = new List<string>(detection.Warnings);
            var externalDumperExecuted = false;

            // Optional external Il2CppDumper execution ONLY when explicitly enabled and artifacts do not already exist
            if (options.AllowExternalIl2CppDumper
                && detection.HasGameAssembly
                && detection.HasGlobalMetadata
                && detection.Il2CppDumperArtifactPaths.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(options.Il2CppDumperExecutablePath) || !File.Exists(options.Il2CppDumperExecutablePath))
                {
                    warnings.Add("External Il2CppDumper execution is enabled, but no valid Il2CppDumper executable path is configured.");
                }
                else
                {
                    var dumpSucceeded = await TryRunExternalIl2CppDumperAsync(
                        options.Il2CppDumperExecutablePath,
                        detection.GameAssemblyPath,
                        detection.GlobalMetadataPath,
                        externalOutputDir,
                        options.ExternalToolTimeout,
                        warnings,
                        cancellationToken).ConfigureAwait(false);

                    if (dumpSucceeded)
                    {
                        externalDumperExecuted = true;
                        detection = await RunBackgroundWorkAsync(
                            ct => _runtimeDetector.Value.Detect(fullRoot, extraArtifactDirs, ct),
                            "ProjectAnalysisService.RedetectRuntime",
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Import Il2CppDumper artifacts (streaming, OOM-safe)
            Il2CppScriptIndex scriptIndex;
            try
            {
                scriptIndex = await RunBackgroundWorkAsync(
                    ct => _dumperImporter.Value.ImportArtifacts(fullRoot, detection.Il2CppDumperArtifactPaths, warnings, ct),
                    "ProjectAnalysisService.ImportIl2CppArtifacts",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullRoot);
                var msg = $"[{classified.Code}] Il2CppDumper artifact import failed; continuing with partial analysis: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                warnings.Add(msg);
                Logger.Warning(msg);
                scriptIndex = new Il2CppScriptIndex { ProjectRoot = fullRoot };
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Parse Addressables catalogs & emit decryption hints
            AddressablesIndex addressablesIndex;
            DecryptionHintsReport decryptionHints;
            try
            {
                (addressablesIndex, decryptionHints) = await RunBackgroundWorkAsync(
                    ct => _addressablesAnalyzer.Value.AnalyzeCatalogs(fullRoot, detection.AddressablesCatalogPaths, warnings, ct),
                    "ProjectAnalysisService.AnalyzeAddressables",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullRoot);
                var msg = $"[{classified.Code}] Addressables catalog analysis failed; continuing with partial analysis: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                warnings.Add(msg);
                Logger.Warning(msg);
                addressablesIndex = new AddressablesIndex { ProjectRoot = fullRoot };
                decryptionHints = new DecryptionHintsReport { ProjectRoot = fullRoot };
            }

            if (detection.HasGlobalMetadata && detection.Il2CppMetadataObfuscated)
            {
                decryptionHints.Hints.Insert(0, new DecryptionHintEntry
                {
                    Provider = "Il2CppGlobalMetadata",
                    CatalogPath = detection.GlobalMetadataPath,
                    Bundle = Path.GetFileName(detection.GlobalMetadataPath),
                    Reason = detection.Il2CppMetadataAnomalyReason
                        ?? "global-metadata.dat header is invalid or uses an anomalous version value outside 16..100.",
                    Confidence = 0.92,
                    MetadataSummary = "IL2CPP global-metadata.dat header anomaly"
                });
            }

            foreach (var barrier in detection.EncryptionBarriers)
            {
                decryptionHints.Hints.Add(new DecryptionHintEntry
                {
                    Provider = barrier.ProviderId,
                    CatalogPath = barrier.FilePath,
                    Bundle = Path.GetFileName(barrier.FilePath),
                    Reason = barrier.Reason,
                    Confidence = barrier.Confidence,
                    MetadataSummary = $"Header prefix: {barrier.HeaderPrefixHex}"
                });
            }

            cancellationToken.ThrowIfCancellationRequested();

            var finalReport = BuildReportFromDetection(detection, ProjectAnalysisStatus.Ready);
            finalReport.AnalyzedAtUtc = DateTime.UtcNow;
            finalReport.ExternalIl2CppDumperExecuted = externalDumperExecuted;
            finalReport.Il2CppScriptCount = scriptIndex.ComputeTotalScriptCount();
            finalReport.AddressablesBundleCount = addressablesIndex.TotalBundleCount;
            foreach (var catalog in addressablesIndex.Catalogs)
            {
                var player = finalReport.FindPlayerPipeline(catalog.CatalogPath);
                if (player == null) continue;
                int index = finalReport.PlayerPipelines.IndexOf(player);
                finalReport.PlayerPipelines[index] = player with
                {
                    HasAddressables = true,
                    AddressablesBundleCount = player.AddressablesBundleCount + catalog.BundleCount
                };
            }
            finalReport.DecryptionHintCount = decryptionHints.Hints.Count;
            finalReport.Warnings = warnings;

            // Persist all 4 JSON files atomically, isolating persistence failures from returning collected results
            try
            {
                Directory.CreateDirectory(cacheDir);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: cacheDir);
                var msg = $"[{classified.Code}] Failed to create project analysis cache directory '{cacheDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                warnings.Add(msg);
                Logger.Warning(msg);
            }

            if (Directory.Exists(cacheDir))
            {
                TryWriteAnalysisJson(Path.Combine(cacheDir, Il2CppScriptIndexFileName), scriptIndex, warnings);
                TryWriteAnalysisJson(Path.Combine(cacheDir, AddressablesIndexFileName), addressablesIndex, warnings);
                TryWriteAnalysisJson(Path.Combine(cacheDir, DecryptionHintsFileName), decryptionHints, warnings);
                TryWriteAnalysisJson(Path.Combine(cacheDir, AnalysisFileName), finalReport, warnings);
            }

            PublishUpdate(fullRoot, finalReport);

            return new ProjectAnalysisResult
            {
                Report = finalReport,
                ScriptIndex = scriptIndex,
                AddressablesIndex = addressablesIndex,
                DecryptionHints = decryptionHints,
                FromCache = false
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullRoot);
            var failedReport = new ProjectAnalysisReport
            {
                ProjectRoot = fullRoot,
                ProjectHash = projectHash,
                Status = ProjectAnalysisStatus.Failed,
                AnalyzedAtUtc = DateTime.UtcNow,
                ErrorMessage = $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}"
            };

            PublishUpdate(fullRoot, failedReport);
            return new ProjectAnalysisResult
            {
                Report = failedReport,
                ScriptIndex = new Il2CppScriptIndex { ProjectRoot = fullRoot },
                AddressablesIndex = new AddressablesIndex { ProjectRoot = fullRoot },
                DecryptionHints = new DecryptionHintsReport { ProjectRoot = fullRoot },
                FromCache = false
            };
        }
    }

    private static bool ShouldRunExternalDumperForCacheBypass(
        ProjectRuntimeDetectionResult detection,
        ProjectAnalysisOptions options)
    {
        return options.AllowExternalIl2CppDumper
            && detection.HasGameAssembly
            && detection.HasGlobalMetadata
            && detection.Il2CppDumperArtifactPaths.Count == 0
            && !string.IsNullOrWhiteSpace(options.Il2CppDumperExecutablePath)
            && File.Exists(options.Il2CppDumperExecutablePath);
    }

    private static ProjectAnalysisReport BuildReportFromDetection(
        ProjectRuntimeDetectionResult detection,
        ProjectAnalysisStatus status)
    {
        return new ProjectAnalysisReport
        {
            ProjectRoot = detection.ProjectRoot,
            ProjectHash = detection.ProjectHash,
            Signature = detection.Signature,
            Status = status,
            UnityVersion = detection.UnityVersion,
            RenderPipeline = detection.RenderPipeline,
            PlayerPipelines = new List<PlayerPipelineInfo>(detection.PlayerPipelines),
            ScriptingBackend = detection.ScriptingBackend,
            HasGameAssembly = detection.HasGameAssembly,
            GameAssemblyPath = detection.GameAssemblyPath,
            HasGlobalMetadata = detection.HasGlobalMetadata,
            GlobalMetadataPath = detection.GlobalMetadataPath,
            Il2CppMetadataVersion = detection.Il2CppMetadataVersion,
            Il2CppMetadataObfuscated = detection.Il2CppMetadataObfuscated,
            HasManagedAssemblies = detection.HasManagedAssemblies,
            ManagedAssemblyCount = detection.ManagedAssemblyCount,
            HasBackupManagedAssemblies = detection.HasBackupManagedAssemblies,
            BackupManagedDirectory = detection.BackupManagedDirectory,
            HasAddressables = detection.HasAddressables,
            AddressablesCatalogPaths = new List<string>(detection.AddressablesCatalogPaths),
            Il2CppDumperArtifactsDetected = detection.Il2CppDumperArtifactPaths.Count > 0,
            Il2CppDumperArtifactPaths = new List<string>(detection.Il2CppDumperArtifactPaths),
            Warnings = new List<string>(detection.Warnings)
        };
    }

    private static async Task<bool> TryRunExternalIl2CppDumperAsync(
        string executablePath,
        string gameAssemblyPath,
        string globalMetadataPath,
        string outputDirectory,
        TimeSpan timeout,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                WorkingDirectory = outputDirectory
            };
            startInfo.ArgumentList.Add(gameAssemblyPath);
            startInfo.ArgumentList.Add(globalMetadataPath);
            startInfo.ArgumentList.Add(outputDirectory);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                warnings.Add("Failed to start external Il2CppDumper process.");
                return false;
            }

            using var processLease = AssetStudio.Processes.ManagedChildProcessRegistry.Register(process);

            try
            {
                // Unblock interactive "Press any key to exit" prompts if Il2CppDumper pauses at end
                await process.StandardInput.WriteLineAsync().ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                warnings.Add($"Could not send newline to external Il2CppDumper stdin: {ex.Message}");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            var effectiveTimeout = timeout > TimeSpan.Zero ? timeout : TimeSpan.FromMinutes(3);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                AsyncTaskObserver.Observe(stdoutTask, "ProjectAnalysisService.Il2CppDumper.Stdout");
                AsyncTaskObserver.Observe(stderrTask, "ProjectAnalysisService.Il2CppDumper.Stderr");
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                warnings.Add($"External Il2CppDumper timed out after {effectiveTimeout.TotalSeconds:0}s.");
                return false;
            }

            var stderr = string.Empty;
            try
            {
                var drainTask = Task.WhenAll(stdoutTask, stderrTask);
                using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
                drainCts.CancelAfter(TimeSpan.FromSeconds(5));
                await drainTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                stderr = await stderrTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AsyncTaskObserver.Observe(stdoutTask, "ProjectAnalysisService.Il2CppDumper.StdoutDrain");
                AsyncTaskObserver.Observe(stderrTask, "ProjectAnalysisService.Il2CppDumper.StderrDrain");
                warnings.Add("External Il2CppDumper output drain timed out after process exit.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                AsyncTaskObserver.Observe(stdoutTask, "ProjectAnalysisService.Il2CppDumper.StdoutDrain");
                AsyncTaskObserver.Observe(stderrTask, "ProjectAnalysisService.Il2CppDumper.StderrDrain");
                warnings.Add($"Failed reading external Il2CppDumper output: {ex.Message}");
            }

            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit code {process.ExitCode}" : stderr.Trim();
                if (detail.Length > 240)
                {
                    detail = detail.Substring(0, 240) + "...";
                }

                warnings.Add($"External Il2CppDumper exited with error ({detail}).");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            warnings.Add($"External Il2CppDumper execution failed: {ex.Message}");
            return false;
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
            Logger.Warning(
                $"[{classified.Code}] Failed to terminate external Il2CppDumper process tree: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private void PublishUpdate(string projectRoot, ProjectAnalysisReport report)
    {
        var handlers = AnalysisUpdated;
        if (handlers == null)
        {
            return;
        }

        var snapshot = report.Clone();
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string, ProjectAnalysisReport>)handler).Invoke(projectRoot, snapshot);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Export, filePath: projectRoot);
                Logger.Warning(
                    $"[{classified.Code}] ProjectAnalysisService.AnalysisUpdated handler failed for '{projectRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    private static void TryWriteAnalysisJson<T>(string targetPath, T value, List<string> warnings)
    {
        try
        {
            WriteJsonAtomic(targetPath, value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: targetPath);
            var msg = $"[{classified.Code}] Failed to persist analysis cache file '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
            warnings.Add(msg);
            Logger.Warning(msg);
        }
    }

    private static T? TryReadJson<T>(string filePath) where T : class
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: filePath);
            Logger.Warning(
                $"[{classified.Code}] Failed to read cached analysis JSON '{filePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private static void WriteJsonAtomic<T>(string targetPath, T value)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            long previousBytes = 0;
            try
            {
                if (File.Exists(targetPath))
                {
                    previousBytes = new FileInfo(targetPath).Length;
                }
            }
            catch
            {
            }

            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(utf8, 0, utf8.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            long delta = utf8.LongLength - previousBytes;
            if (delta != 0)
            {
                CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(CacheCategory.Metadata, deltaBytes: delta);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }
}

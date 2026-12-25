#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.BatchExport;
using AssetStudio.Editing;
using AssetStudio.Extensions;
using AssetStudio.Modding;
using AssetStudio.Multimedia;
using AssetStudio.Processes;
using AssetStudio.Storage;
using Texture2DDecoder;
using Xunit;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Endurance;

[Collection("ProjectCloseMemoryRelease")]
public sealed class FaultRecoveryAndStabilityTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;
    private const string Fixture2022PlayerMonoDir = "2022.3/player-mono";
    private const string Fixture2022Bundle = "2022.3/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005Bundle = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005Wav = "6000.5/fixture/Truth/sine_mono.wav";
    private const string Fixture60005Webm = "6000.5/fixture/Truth/fixture_video.webm";

    [Fact]
    public async Task Recovery_AfterCancellation_ReleasesHandlesLocksAndSucceedsOnRetry()
    {
        using var temp = new TempRoot("cancel-recovery");
        string playerProjectDir = Path.Combine(temp.Path, "player-mono");
        string scanBatchDir = Path.Combine(temp.Path, "scan-batch");
        string bundleDir = Path.Combine(temp.Path, "bundle");
        string exportDir = Path.Combine(temp.Path, "export");
        string exportRetryDir = Path.Combine(temp.Path, "export-retry");
        string taskLockFile = Path.Combine(temp.Path, "task-lock.bin");
        Directory.CreateDirectory(playerProjectDir);
        Directory.CreateDirectory(scanBatchDir);
        Directory.CreateDirectory(bundleDir);
        Directory.CreateDirectory(exportDir);
        Directory.CreateDirectory(exportRetryDir);

        CopyDirectoryFiles(Path.Combine(UnityFixtureCorpus.Root, Fixture2022PlayerMonoDir.Replace('/', Path.DirectorySeparatorChar)), playerProjectDir);
        string localBundle = Path.Combine(bundleDir, "fixture");
        File.Copy(UnityFixtureCorpus.File(Fixture2022Bundle), localBundle);
        File.WriteAllBytes(taskLockFile, Encoding.UTF8.GetBytes("lock-check"));

        const int syntheticFileCount = 256;
        for (int i = 0; i < syntheticFileCount; i++)
        {
            byte[] serialized = SyntheticSerializedFile.BuildTextAssets(
                [(i + 1L, $"asset_{i}", $"payload_{i}")],
                out _);
            File.WriteAllBytes(Path.Combine(scanBatchDir, $"batch_{i:D4}.assets"), serialized);
        }

        using var scanCts = new CancellationTokenSource();
        var cancellingProgress = new CancellingScanProgress(scanCts);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ProjectScanner.ScanFolder(scanBatchDir, scanCts.Token, cancellingProgress));

        ProjectScanResult scanRetry = ProjectScanner.ScanFolder(scanBatchDir, CancellationToken.None);
        Assert.Equal(syntheticFileCount, scanRetry.TotalFiles);
        Assert.Equal(syntheticFileCount, scanRetry.SerializedFileCount);
        Assert.Equal(0, scanRetry.ErrorCount);

        using var loadManager = new AssetsManager();
        using var preCancelledLoadCts = new CancellationTokenSource();
        preCancelledLoadCts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            loadManager.LoadFolder(playerProjectDir, preCancelledLoadCts.Token));
        Assert.Empty(loadManager.assetsFileList);

        using var midLoadCts = new CancellationTokenSource();
        Task cancelSoonTask = Task.Run(() =>
        {
            SpinWait.SpinUntil(() => loadManager.assetsFileList.Count > 0, millisecondsTimeout: 50);
            midLoadCts.Cancel();
        });
        try
        {
            loadManager.LoadFolder(scanBatchDir, midLoadCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        await cancelSoonTask;
        loadManager.Clear();

        loadManager.LoadFolder(playerProjectDir, CancellationToken.None);
        Assert.Contains(
            loadManager.assetsFileList,
            static f => string.Equals(f.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase) && f.Objects.Count > 0);
        loadManager.Clear();

        loadManager.LoadFiles(localBundle);
        var exportPreset = new ExportPreset
        {
            Name = "cancel-recovery-preset",
            Filter = new ExportFilterSpec
            {
                IncludeTypes =
                [
                    ClassIDType.Mesh,
                    ClassIDType.Texture2D,
                    ClassIDType.AudioClip,
                    ClassIDType.TextAsset
                ]
            },
            Execution = new ExportExecutionPolicy
            {
                OverwritePolicy = ExportOverwritePolicy.OverwriteAll,
                ContinueOnError = true,
                ResumeEnabled = false
            }
        };
        var exportEngine = new BatchExportEngine(loadManager, exportPreset);
        using var exportCts = new CancellationTokenSource();
        int cancelledProgressCallbacks = 0;
        BatchExportResult cancelledExport = exportEngine.Execute(new BatchExportRequest
        {
            InputPath = localBundle,
            OutputDirectory = exportDir,
            CancellationToken = exportCts.Token,
            ProgressCallback = progress =>
            {
                Interlocked.Increment(ref cancelledProgressCallbacks);
                if (progress.ProcessedCount >= 1)
                {
                    exportCts.Cancel();
                }
            }
        });
        Assert.True(cancelledExport.WasCancelled);
        Assert.True(cancelledProgressCallbacks >= 1);
        Assert.Empty(Directory.EnumerateFiles(exportDir, "*.tmp", SearchOption.AllDirectories));

        BatchExportResult retryExport = exportEngine.Execute(new BatchExportRequest
        {
            InputPath = localBundle,
            OutputDirectory = exportRetryDir,
            CancellationToken = CancellationToken.None
        });
        Assert.False(retryExport.WasCancelled);
        Assert.Equal(0, retryExport.Manifest.Summary.FailedCount);
        Assert.True(retryExport.Manifest.Summary.ExportedCount > 0);

        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        var lockAcquired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> cancelledTask = taskCenter.RunOperationAsync(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Loading,
                Title = "cancellable-lock-op",
                CanCancel = true
            },
            async (handle, token) =>
            {
                using var exclusive = new FileStream(taskLockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                lockAcquired.TrySetResult(handle.TaskId);
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return 0;
            });

        string activeTaskId = await lockAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(taskCenter.CancelTask(activeTaskId));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(TaskCenterState.Cancelled, taskCenter.GetTask(activeTaskId)?.State);

        using (var probe = new FileStream(taskLockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(probe.Length > 0);
        }

        string? retryTaskId = null;
        int retryResult = await taskCenter.RunOperationAsync(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Loading,
                Title = "retry-lock-op",
                CanCancel = true
            },
            (handle, _) =>
            {
                retryTaskId = handle.TaskId;
                return Task.FromResult(42);
            });
        Assert.Equal(42, retryResult);
        Assert.NotNull(retryTaskId);
        Assert.Equal(TaskCenterState.Completed, taskCenter.GetTask(retryTaskId!)?.State);

        loadManager.Clear();
        loadManager.Dispose();

        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(playerProjectDir);
        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(scanBatchDir);
    }

    [Fact]
    public void Recovery_AfterIoFailure_IsolatesErrorAndRecoversOnceAccessible()
    {
        using var temp = new TempRoot("io-recovery");
        string ioDir = Path.Combine(temp.Path, "io-project");
        string walDir = Path.Combine(temp.Path, "wal");
        string backupDir = Path.Combine(temp.Path, "backup");
        string targetDir = Path.Combine(temp.Path, "target");
        Directory.CreateDirectory(ioDir);
        Directory.CreateDirectory(walDir);
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(targetDir);

        CopyDirectoryFiles(Path.Combine(UnityFixtureCorpus.Root, Fixture2022PlayerMonoDir.Replace('/', Path.DirectorySeparatorChar)), ioDir);
        string validExtraPath = Path.Combine(ioDir, "extra_valid.assets");
        string lockedPath = Path.Combine(ioDir, "locked.assets");
        File.WriteAllBytes(validExtraPath, SyntheticSerializedFile.BuildTextAssets([(1L, "extra_ok", "valid")], out _));
        File.WriteAllBytes(lockedPath, SyntheticSerializedFile.BuildTextAssets([(2L, "locked_asset", "recovered")], out _));

        var readFailures = new ConcurrentBag<AssetDiagnostic>();
        using (var manager = new AssetsManager())
        {
            manager.FileReadFailed += diagnostic => readFailures.Add(diagnostic);

            using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                manager.LoadFolder(ioDir);
                bool lockedReported = readFailures.Any(d =>
                        d.FilePath != null && d.FilePath.EndsWith("locked.assets", StringComparison.OrdinalIgnoreCase))
                    || manager.Diagnostics.Any(d =>
                        d.FilePath != null && d.FilePath.EndsWith("locked.assets", StringComparison.OrdinalIgnoreCase));
                Assert.True(lockedReported, "Expected exclusive file lock on locked.assets to emit an isolated read failure diagnostic.");
                Assert.Contains(manager.assetsFileList, static f => string.Equals(f.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(manager.assetsFileList, static f => string.Equals(f.fileName, "extra_valid.assets", StringComparison.OrdinalIgnoreCase));
            }

            manager.Clear();
            manager.ClearDiagnostics();
            while (readFailures.TryTake(out _))
            {
            }

            manager.LoadFolder(ioDir);
            Assert.Empty(readFailures);
            Assert.Contains(manager.assetsFileList, static f => string.Equals(f.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(manager.assetsFileList, static f => string.Equals(f.fileName, "extra_valid.assets", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(manager.assetsFileList, static f => string.Equals(f.fileName, "locked.assets", StringComparison.OrdinalIgnoreCase));
        }

        byte[] bundleBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005Bundle));
        using (var failingStream = new MidReadFailingStream(bundleBytes, failAfterBytes: 96))
        using (var reader = FileReader.OpenPlain("midread.bundle", failingStream))
        {
            Assert.Throws<IOException>(() => new BundleFile(reader));
        }

        string targetFile = Path.Combine(targetDir, "container.bin");
        string backupFile = Path.Combine(backupDir, "container.bin.bak");
        string stagedTemp = Path.Combine(targetDir, "container.bin.staged.tmp");
        byte[] originalContent = Encoding.UTF8.GetBytes("original-safe-content");
        File.WriteAllBytes(targetFile, originalContent);
        File.Copy(targetFile, backupFile);
        File.WriteAllBytes(stagedTemp, Encoding.UTF8.GetBytes("partial-staged-content"));
        string originalSha256 = Convert.ToHexStringLower(SHA256.HashData(originalContent));

        WriteJournalRecord record = TransactionalWriteJournal.BeginPreparing(
            walDir,
            backupDir,
            [
                new WriteJournalFileRecord
                {
                    Index = 0,
                    TargetPath = targetFile,
                    StagedTempPath = stagedTemp,
                    BackupPath = backupFile,
                    ExistedBefore = true,
                    SourcePreSha256 = originalSha256,
                    SourcePreLength = originalContent.LongLength,
                    Applied = true,
                    Label = "container.bin"
                }
            ],
            rootDirectory: targetDir);
        record = TransactionalWriteJournal.Transition(record, WriteJournalState.Staged);
        record = TransactionalWriteJournal.Transition(record, WriteJournalState.Applying);
        File.WriteAllBytes(targetFile, Encoding.UTF8.GetBytes("corrupt-partial-write"));

        WriteJournalRecoveryReport recoveryReport = TransactionalWriteJournal.RecoverPendingTransactions(walDir);
        Assert.Equal(1, recoveryReport.RecoveredCount);
        Assert.Equal(0, recoveryReport.RecoveryRequiredCount);
        Assert.False(File.Exists(stagedTemp));
        Assert.Equal(originalContent, File.ReadAllBytes(targetFile));
        Assert.Equal(WriteJournalState.RolledBack, TransactionalWriteJournal.Read(record.JournalFilePath).State);

        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(ioDir);
    }

    [Fact]
    public void Recovery_AfterInvalidOrCorruptFiles_LeavesNoPartialArtifactsAndRecovers()
    {
        using var temp = new TempRoot("corrupt-recovery");
        string corruptDir = Path.Combine(temp.Path, "corrupt");
        string shaderCacheDir = Path.Combine(temp.Path, "shader-cache");
        Directory.CreateDirectory(corruptDir);
        Directory.CreateDirectory(shaderCacheDir);

        byte[] realBundleBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005Bundle));

        string truncatedBundlePath = Path.Combine(corruptDir, "truncated.bundle");
        File.WriteAllBytes(truncatedBundlePath, realBundleBytes.AsSpan(0, Math.Min(40, realBundleBytes.Length)).ToArray());
        using (var truncatedReader = new FileReader(truncatedBundlePath))
        {
            Assert.ThrowsAny<Exception>(() => new BundleFile(truncatedReader));
        }

        string corruptLz4BundlePath = Path.Combine(corruptDir, "corrupt_lz4.bundle");
        byte[] corruptLz4Bytes = (byte[])realBundleBytes.Clone();
        int corruptStart = corruptLz4Bytes.Length / 2;
        for (int i = corruptStart; i < corruptLz4Bytes.Length; i++)
        {
            corruptLz4Bytes[i] ^= 0xA5;
        }
        File.WriteAllBytes(corruptLz4BundlePath, corruptLz4Bytes);

        string corruptSerializedPath = Path.Combine(corruptDir, "corrupt.assets");
        byte[] corruptSerialized = new byte[64];
        BinaryPrimitives.WriteUInt32BigEndian(corruptSerialized.AsSpan(0, 4), 0x0000FFFFu);
        BinaryPrimitives.WriteUInt32BigEndian(corruptSerialized.AsSpan(4, 4), 0x0000FFFFu);
        BinaryPrimitives.WriteUInt32BigEndian(corruptSerialized.AsSpan(8, 4), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(corruptSerialized.AsSpan(12, 4), 0xFFFFFFFFu);
        File.WriteAllBytes(corruptSerializedPath, corruptSerialized);

        using (var manager = new AssetsManager())
        {
            manager.LoadFiles(truncatedBundlePath, corruptLz4BundlePath, corruptSerializedPath);
            Assert.Empty(manager.assetsFileList);
            Assert.Empty(Directory.EnumerateFiles(corruptDir, "*.tmp", SearchOption.AllDirectories));
        }

        var cacheOptions = new ShaderDiskCacheOptions(
            CacheDirectory: shaderCacheDir,
            Enabled: true,
            EnableCleanup: true);
        ShaderContentDigest keyDigest = ShaderContentDigest.ComputeUtf8("endurance-shader-key");
        ShaderContentDigest stampDigest = ShaderContentDigest.ComputeUtf8("endurance-shader-stamp");
        byte[] validPayload = Encoding.UTF8.GetBytes("spirv-cache-payload-bytes-0123456789");

        using (var shaderCache = new PersistentShaderDiskCache(cacheOptions))
        {
            Assert.True(shaderCache.WriteSynchronous(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, stampDigest, validPayload));
            Assert.True(shaderCache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, stampDigest, out byte[] initialRead));
            Assert.Equal(validPayload, initialRead);

            string artifactPath = shaderCache.GetArtifactPath(ShaderDiskArtifactKind.SpirVTranslation, keyDigest);
            Assert.True(File.Exists(artifactPath));
            byte[] artifactBytes = File.ReadAllBytes(artifactPath);
            artifactBytes[^1] ^= 0xFF;
            File.WriteAllBytes(artifactPath, artifactBytes);

            Assert.False(shaderCache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, stampDigest, out _));
            Assert.True(shaderCache.DiskCorruptions >= 1);
            Assert.False(File.Exists(artifactPath));

            Assert.True(shaderCache.WriteSynchronous(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, stampDigest, validPayload));
            Assert.True(shaderCache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, stampDigest, out byte[] healedRead));
            Assert.Equal(validPayload, healedRead);
        }

        Assert.Empty(Directory.EnumerateFiles(shaderCacheDir, "*.tmp", SearchOption.AllDirectories));

        using (var recoveryManager = new AssetsManager())
        {
            string realPlayerAssets = UnityFixtureCorpus.File($"{Fixture2022PlayerMonoDir}/sharedassets0.assets");
            recoveryManager.LoadFiles(realPlayerAssets);
            Assert.Single(recoveryManager.assetsFileList);
            Assert.True(recoveryManager.assetsFileList[0].Objects.Count > 0);
            Assert.DoesNotContain(recoveryManager.Diagnostics, static d => d.Severity == AssetDiagnosticSeverity.Error);
        }

        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(corruptDir);
    }

    [Fact]
    public void Recovery_AfterInsufficientDiskSpace_SpillsOverOrFailsCleanlyAndRecovers()
    {
        using var temp = new TempRoot("disk-space-recovery");
        string primaryDir = Path.Combine(temp.Path, "primary");
        string secondaryDir = Path.Combine(temp.Path, "secondary");
        Directory.CreateDirectory(primaryDir);
        Directory.CreateDirectory(secondaryDir);

        string prevTempDirProp = BundleFile.TemporaryDirectory;
        string? prevEnvDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR");
        string? prevEnvDirs = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS");
        Func<string, long?>? prevDiskOverride = BundleFile.AvailableDiskSpaceOverride;
        StorageBudgetOptions prevOptions = TempStorageRouter.Default.GetCurrentOptions();

        string normPrimary = StoragePathProtection.NormalizeFullPath(primaryDir);
        string normSecondary = StoragePathProtection.NormalizeFullPath(secondaryDir);

        try
        {
            BundleFile.TemporaryDirectory = string.Empty;
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR", null);
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", null);
            TempStorageRouter.Default.Configure(prevOptions with
            {
                ConfiguredTempDirectories = [primaryDir, secondaryDir],
                MinFreeSpaceSafetyMarginBytes = 1024 * 1024,
                EnableAutoTempSpillover = false
            });

            Func<string, long?> spilloverProbe = path =>
            {
                string norm = StoragePathProtection.NormalizeFullPath(path);
                if (StoragePathProtection.IsSameOrChildPath(norm, normSecondary))
                {
                    return 10L * GiB;
                }

                return 0L;
            };

            BundleFile.AvailableDiskSpaceOverride = spilloverProbe;
            using (TempStorageRouter.Default.BeginScopedFreeSpaceProbe(spilloverProbe))
            {
                string selected = TempStorageRouter.Default.ResolveTempDirectory(requiredBytes: 64L * MiB);
                Assert.Equal(normSecondary, StoragePathProtection.NormalizeFullPath(selected));

                Assert.True(TempStorageRouter.Default.EnsureSpaceOrSpillover(primaryDir, 64L * MiB, "spill", out string spilledDir, out bool spilledOver));
                Assert.True(spilledOver);
                Assert.True(StoragePathProtection.IsSameOrChildPath(StoragePathProtection.NormalizeFullPath(spilledDir), normSecondary));

                using FileStream stream = BundleFile.CreateTemporaryStream("spillover.bundle", "decompress", 64L * MiB);
                Assert.True(StoragePathProtection.IsSameOrChildPath(StoragePathProtection.NormalizeFullPath(stream.Name), normSecondary));
            }

            Func<string, long?> fullDiskProbe = static _ => 0L;
            BundleFile.AvailableDiskSpaceOverride = fullDiskProbe;
            using (TempStorageRouter.Default.BeginScopedFreeSpaceProbe(fullDiskProbe))
            {
                Assert.Throws<IOException>(() => TempStorageRouter.Default.ResolveTempDirectory(requiredBytes: 64L * MiB));
                IOException bundleEx = Assert.Throws<IOException>(() =>
                    BundleFile.CreateTemporaryStream("full-disk.bundle", "decompress", 64L * MiB));
                Assert.True(DiagnosticExceptionClassifier.IsDiskFullException(bundleEx));
                Assert.Empty(Directory.EnumerateFiles(primaryDir, "*.tmp", SearchOption.AllDirectories));
                Assert.Empty(Directory.EnumerateFiles(secondaryDir, "*.tmp", SearchOption.AllDirectories));
            }

            Func<string, long?> restoredProbe = static _ => 10L * GiB;
            BundleFile.AvailableDiskSpaceOverride = restoredProbe;
            using (TempStorageRouter.Default.BeginScopedFreeSpaceProbe(restoredProbe))
            {
                string selected = TempStorageRouter.Default.ResolveTempDirectory(requiredBytes: 64L * MiB);
                Assert.Equal(normPrimary, StoragePathProtection.NormalizeFullPath(selected));

                using FileStream stream = BundleFile.CreateTemporaryStream("recovered.bundle", "decompress", 64L * MiB);
                Assert.True(StoragePathProtection.IsSameOrChildPath(StoragePathProtection.NormalizeFullPath(stream.Name), normPrimary));
            }
        }
        finally
        {
            BundleFile.AvailableDiskSpaceOverride = prevDiskOverride;
            BundleFile.TemporaryDirectory = prevTempDirProp;
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR", prevEnvDir);
            Environment.SetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS", prevEnvDirs);
            TempStorageRouter.Default.Configure(prevOptions);
        }
    }

    [Fact]
    public void Recovery_AfterMemoryPressure_TrimsCachesAndResumesNormalOperation()
    {
        var timeProvider = new ControllableTimeProvider();
        var sensor = new ControllableMemorySensor(timeProvider);
        var policy = new MemoryPressurePolicy
        {
            ModerateEnterRatio = 0.65,
            ModerateExitRatio = 0.55,
            ElevatedEnterRatio = 0.78,
            ElevatedExitRatio = 0.68,
            CriticalEnterRatio = 0.90,
            CriticalExitRatio = 0.80,
            DeescalationStabilizationPeriod = TimeSpan.FromSeconds(5),
            RecoveryCooldownPeriod = TimeSpan.FromSeconds(8)
        };

        using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            Mode = MemoryBudgetMode.Manual,
            MaxTotalMemoryBytes = 128L * MiB,
            MaxReadBufferPoolBytes = 32L * MiB,
            MaxDecompressionMemoryBytes = 64L * MiB,
            MaxPreviewMemoryBytes = 32L * MiB,
            MaxExportMemoryBytes = 32L * MiB
        });
        using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, policy, timeProvider);

        var transitions = new List<(MemoryPressureLevel From, MemoryPressureLevel To)>();
        coordinator.PressureLevelChanged += (_, args) => transitions.Add((args.PreviousLevel, args.CurrentLevel));

        var thumbCache = new AssetGalleryThumbnailCache(maxEntries: 128);
        for (int i = 0; i < 64; i++)
        {
            thumbCache.Put($"thumb-{i}", new AssetGalleryThumbnailResult(new byte[1024], $"sub-{i}", "#FFFFFF"));
        }

        var shaderCache = new ShaderPreviewSceneCache(maxReaderEntries: 8, maxTextureEntries: 16, maxTextureBytes: 4L * MiB);
        var texKey = new ShaderPreviewSceneCache.TextureCacheKey("pressure.assets", 10, LinearColorSpace: true);
        shaderCache.GetOrAddTexture(
            texKey,
            () => new ShaderPreviewTexture(
                64,
                64,
                1,
                PreviewTextureFormat.Rgba8Unorm,
                4,
                false,
                CreateCompressiblePixels(64, 64),
                Filter: 1,
                Wrap: 0,
                Anisotropy: 1,
                MipBias: 0f,
                Dimension: ShaderPreviewTextureDimension.Texture2D,
                Srgb: true));

        var customParticipant = new TrackingRecoveryParticipant();
        using var thumbReg = coordinator.RegisterRecoveryParticipant(thumbCache.CreateRecoveryParticipant("EnduranceThumbCache"));
        using var shaderReg = coordinator.RegisterRecoveryParticipant(
            AvaloniaAdaptiveMemoryBridge.CreateShaderSceneCacheParticipant("EnduranceShaderCache", shaderCache));
        using var customReg = coordinator.RegisterRecoveryParticipant(customParticipant);

        Assert.Equal(64, thumbCache.Count);
        Assert.Equal(1, shaderCache.TextureCount);

        sensor.SystemMemoryLoadPercent = 25.0;
        Assert.Equal(MemoryPressureLevel.Normal, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 70.0;
        Assert.Equal(MemoryPressureLevel.Moderate, coordinator.EvaluateAndApplyPressure().PressureLevel);
        Assert.True(thumbCache.Count < 64);

        sensor.SystemMemoryLoadPercent = 82.0;
        Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 95.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
        Assert.Equal(0, thumbCache.Count);
        Assert.Equal(0, shaderCache.TextureCount);
        Assert.True(thumbCache.Evictions > 0);
        Assert.True(customParticipant.Invocations.Count >= 3);

        sensor.SystemMemoryLoadPercent = 20.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
        timeProvider.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(MemoryPressureLevel.Recovery, coordinator.EvaluateAndApplyPressure().PressureLevel);

        timeProvider.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(MemoryPressureLevel.Normal, coordinator.EvaluateAndApplyPressure().PressureLevel);

        Assert.Equal(
            new[]
            {
                (MemoryPressureLevel.Normal, MemoryPressureLevel.Moderate),
                (MemoryPressureLevel.Moderate, MemoryPressureLevel.Elevated),
                (MemoryPressureLevel.Elevated, MemoryPressureLevel.Critical),
                (MemoryPressureLevel.Critical, MemoryPressureLevel.Recovery),
                (MemoryPressureLevel.Recovery, MemoryPressureLevel.Normal)
            },
            transitions);

        thumbCache.Put("thumb-after", new AssetGalleryThumbnailResult(new byte[512], "ok", "#00FF00"));
        Assert.True(thumbCache.TryGet("thumb-after", out _));
        using (var lease = tracker.Acquire(4096, MemoryBudgetCategory.ReadBufferPool))
        {
            Assert.NotNull(lease);
            Assert.Equal(4096L, tracker.GetSnapshot().CurrentReservedBytes);
        }
        Assert.Equal(0L, tracker.GetSnapshot().CurrentReservedBytes);
        shaderCache.Clear(clearSharedSegmentCache: false);
    }

    [Fact]
    public void Recovery_AfterDecodeFailure_IsolatesCorruptAssetsWithoutLeakingBuffers()
    {
        using var temp = new TempRoot("decode-recovery");
        string videoTempDir = Path.Combine(temp.Path, "video-temp");
        string shaderCacheDir = Path.Combine(temp.Path, "shader-cache");
        Directory.CreateDirectory(videoTempDir);
        Directory.CreateDirectory(shaderCacheDir);

        byte[] corruptFsb5 = new byte[48];
        Encoding.ASCII.GetBytes("FSB5").CopyTo(corruptFsb5, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(corruptFsb5.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(corruptFsb5.AsSpan(8, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(corruptFsb5.AsSpan(24, 4), (uint)UnityAudioCodec.Vorbis);
        Assert.False(UnityAudioDecoder.TryDecode(corruptFsb5, 0, out byte[] decodedCorrupt, out string corruptExt));
        Assert.Empty(decodedCorrupt);
        Assert.Empty(corruptExt);

        byte[] clipBytes = BuildInlineAudioClipBinary("corrupt_clip", 2, 44100, 16, 1.0f, corruptFsb5, AudioCompressionFormat.Vorbis);
        byte[] clipSerialized = SyntheticSerializedFile.BuildStrippedNativeObjects(
            (int)ClassIDType.AudioClip,
            new byte[16],
            [(1L, clipBytes)],
            out _);
        string corruptClipPath = Path.Combine(temp.Path, "corrupt_clip.assets");
        File.WriteAllBytes(corruptClipPath, clipSerialized);
        using (var audioManager = new AssetsManager())
        {
            audioManager.LoadFiles(corruptClipPath);
            AudioClip corruptClip = audioManager.assetsFileList.Single().Objects.OfType<AudioClip>().Single();
            Assert.False(UnityAudioDecoder.TryOpenPcmStream(corruptClip, out IAudioPcmStream? pcmStream, out string? error));
            Assert.Null(pcmStream);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        byte[] corruptWebm = [0x1A, 0x45, 0xDF, 0xA3, 0xFF, 0xFE, 0xFD, 0xFC, 0x00, 0x01];
        VideoCodecContainerInfo corruptVideoInfo = VideoPreviewService.InspectBytesAndExtension(corruptWebm, ".webm", corruptWebm.LongLength);
        Assert.NotNull(corruptVideoInfo);
        using (var cancelCts = new CancellationTokenSource())
        {
            cancelCts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                VideoPreviewService.PrepareVideoFile("corrupt-video", "corrupt", 10L, ".webm", null, corruptWebm, videoTempDir, cancelCts.Token));
        }
        Assert.Empty(Directory.EnumerateFiles(videoTempDir, "*", SearchOption.AllDirectories));

        VideoPreviewPreparedFile? corruptPrepared = VideoPreviewService.PrepareVideoFile(
            "corrupt-video",
            "corrupt",
            11L,
            ".webm",
            null,
            corruptWebm,
            videoTempDir,
            CancellationToken.None);
        if (corruptPrepared != null && corruptPrepared.IsOwnedTempFile)
        {
            MediaTempFiles.TryDeleteNow(corruptPrepared.FilePath);
        }
        Assert.Empty(Directory.EnumerateFiles(videoTempDir, "*", SearchOption.AllDirectories));

        byte[] shortDxt = [0x01, 0x02, 0x03, 0x04];
        byte[] decodedRgba = new byte[16 * 16 * 4];
        Assert.False(TextureDecoder.DecodeDXT1(shortDxt, 16, 16, decodedRgba));
        Assert.False(TextureDecoder.DecodeDXT5(shortDxt, 16, 16, decodedRgba));

        using (var shaderCache = new PersistentShaderDiskCache(new ShaderDiskCacheOptions(CacheDirectory: shaderCacheDir, Enabled: true)))
        {
            var key = ShaderContentDigest.ComputeUtf8("bad-shader-entry");
            var stamp = ShaderContentDigest.ComputeUtf8("bad-shader-stamp");
            string corruptArtifactPath = shaderCache.GetArtifactPath(ShaderDiskArtifactKind.SpirVTranslation, key);
            Directory.CreateDirectory(Path.GetDirectoryName(corruptArtifactPath)!);
            File.WriteAllBytes(corruptArtifactPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01 });
            Assert.False(shaderCache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, key, stamp, out _));
            Assert.True(shaderCache.DiskCorruptions >= 1);
            Assert.False(File.Exists(corruptArtifactPath));
        }

        using (var bufferPool = new VideoFrameBufferPool(maxCachedBytes: 4L * MiB))
        {
            try
            {
                using PooledVideoFrame frame = bufferPool.Rent(16, 16, 64, 0.0);
                Assert.Equal(1L, bufferPool.ActiveCount);
                throw new InvalidDataException("Simulated decode failure.");
            }
            catch (InvalidDataException)
            {
            }

            Assert.Equal(0L, bufferPool.ActiveCount);
        }

        byte[] realWavBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005Wav));
        Assert.True(UnityAudioDecoder.TryDecode(realWavBytes, 0, out byte[] realDecodedWav, out string realAudioExt));
        Assert.Equal(".wav", realAudioExt);
        Assert.True(realDecodedWav.Length > 0);

        byte[] realWebmBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005Webm));
        VideoCodecContainerInfo realWebmInfo = VideoPreviewService.InspectBytesAndExtension(realWebmBytes, ".webm", realWebmBytes.LongLength);
        Assert.Equal(".webm", realWebmInfo.RecommendedExtension);
        Assert.Contains("WebM", realWebmInfo.ContainerFormat, StringComparison.OrdinalIgnoreCase);
        Assert.True(realWebmInfo.IsNativelySupportedByFFmpeg);

        VideoPreviewPreparedFile? realPrepared = VideoPreviewService.PrepareVideoFile(
            "real-webm",
            "fixture_video",
            12L,
            ".webm",
            null,
            realWebmBytes,
            videoTempDir,
            CancellationToken.None);
        Assert.NotNull(realPrepared);
        try
        {
            Assert.True(File.Exists(realPrepared!.FilePath));
            Assert.Equal(realWebmBytes.LongLength, realPrepared.ByteSize);
        }
        finally
        {
            if (realPrepared != null && realPrepared.IsOwnedTempFile)
            {
                MediaTempFiles.TryDeleteNow(realPrepared.FilePath);
            }
        }
        Assert.Empty(Directory.EnumerateFiles(videoTempDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Recovery_AfterGraphicsDeviceFailure_DiscardsFaultedLeaseAndRecreatesCleanly()
    {
        int createAttempt = 0;
        var createdDevices = new List<ControllablePreviewDevice>();

        using var pool = new SharedPreviewDevicePool(() =>
        {
            int attempt = Interlocked.Increment(ref createAttempt);
            if (attempt == 1)
            {
                var faulted = new ControllablePreviewDevice { ThrowOnCreateBuffer = new InvalidOperationException("DXGI_ERROR_DEVICE_REMOVED: simulated GPU loss.") };
                createdDevices.Add(faulted);
                return faulted;
            }

            if (attempt == 2)
            {
                throw new InvalidOperationException("DXGI_ERROR_DEVICE_RESET: simulated device recreation failure.");
            }

            var healthy = new ControllablePreviewDevice();
            createdDevices.Add(healthy);
            return healthy;
        });

        using (SharedPreviewDeviceLease firstLease = pool.AcquireLease())
        {
            InvalidOperationException deviceLostEx = Assert.Throws<InvalidOperationException>(() =>
                firstLease.Device.CreateBuffer(new byte[16], PreviewBufferKind.Vertex));
            Assert.True(SharedPreviewDeviceLease.IsDeviceLostException(deviceLostEx));
            Assert.True(firstLease.IsFaulted);
        }

        Assert.True(pool.DeviceDiscardCount >= 1);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(0, pool.PooledDeviceCount);
        Assert.Equal(1, createdDevices[0].DisposeCount);

        Assert.Throws<InvalidOperationException>(() => pool.AcquireLease());
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(0, pool.PooledDeviceCount);

        using (SharedPreviewDeviceLease recoveredLease = pool.AcquireLease())
        {
            Assert.False(recoveredLease.IsFaulted);
            GpuBufferHandle handle = recoveredLease.Device.CreateBuffer(new byte[16], PreviewBufferKind.Vertex);
            Assert.True(handle.IsValid);
            recoveredLease.Device.DestroyBuffer(handle);
        }

        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(1, pool.PooledDeviceCount);
        Assert.Equal(2, pool.DeviceCreationCount);

        pool.Dispose();
        Assert.True(pool.IsDisposed);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(0, pool.PooledDeviceCount);
        Assert.Equal(1, createdDevices[1].DisposeCount);
    }

    [Fact]
    public async Task Recovery_AfterUnexpectedWorkerTermination_KillsProcessTreeAndRecovers()
    {
        const string extensionId = "ext.endurance.worker";
        var runnerOptions = new OutOfProcessRunnerOptions
        {
            CircuitBreakerFailureThreshold = 2,
            CircuitBreakerCooldown = TimeSpan.FromMinutes(1)
        };
        var runner = new ProcessJsonRpcExtensionRunner(CreateWorkerStartInfo, runnerOptions);
        using var registry = new ExtensionRegistry(outOfProcessRunner: runner);

        var manifest = new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = extensionId,
            Name = "Endurance Isolated Worker",
            Version = "1.0.0",
            MinApiVersion = "1.0.0",
            EntryAssembly = "worker.dll",
            EntryType = "Worker.Entry",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities =
            [
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = ["endurance-fmt"],
                    SupportedExtensions = [".end"],
                    Priority = 10,
                    ApiVersion = "1.0.0",
                    IsReadOnly = true
                }
            ],
            RequiredPermissions = [nameof(ExtensionPermissions.ReadFiles)],
            Publisher = "Test",
            LicenseSpdx = "MIT"
        };
        Assert.True(registry.RegisterManifest(manifest, requireIntegrityCheck: false).IsValid);

        OutOfProcessInvocationResponse hangResponse = await registry.ExecuteOutOfProcessAsync(
            extensionId,
            method: "hang",
            payloadJson: "{}",
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromMilliseconds(300) }));
        Assert.Equal(ExtensionOperationStatus.TimedOut, hangResponse.Status);
        Assert.True(hangResponse.WasTerminatedForTimeout);
        Assert.Equal(0, ManagedChildProcessRegistry.ActiveCount);

        OutOfProcessInvocationResponse crashResponse = await registry.ExecuteOutOfProcessAsync(
            extensionId,
            method: "crash",
            payloadJson: "{}",
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(5) }));
        Assert.Equal(ExtensionOperationStatus.Faulted, crashResponse.Status);
        Assert.Equal(42, crashResponse.ExitCode);
        Assert.Equal(0, ManagedChildProcessRegistry.ActiveCount);

        OutOfProcessWorkerTelemetry? openTelemetry = runner.GetTelemetry(extensionId);
        Assert.NotNull(openTelemetry);
        Assert.Equal(1, openTelemetry!.TimeoutCount);
        Assert.Equal(1, openTelemetry.FaultCount);
        Assert.Equal(2, openTelemetry.ConsecutiveFailures);
        Assert.Equal(OutOfProcessCircuitState.Open, openTelemetry.CircuitState);

        OutOfProcessInvocationResponse circuitOpenResponse = await registry.ExecuteOutOfProcessAsync(
            extensionId,
            method: "ok",
            payloadJson: "{}",
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(5) }));
        Assert.Equal(ExtensionOperationStatus.Faulted, circuitOpenResponse.Status);
        Assert.Contains(circuitOpenResponse.Diagnostics, static d => d.Code == "EXT_OOP_CIRCUIT_OPEN");

        runner.ResetCircuit(extensionId);
        Assert.Equal(OutOfProcessCircuitState.Closed, runner.GetTelemetry(extensionId)?.CircuitState);

        OutOfProcessInvocationResponse okResponse = await registry.ExecuteOutOfProcessAsync(
            extensionId,
            method: "ok",
            payloadJson: "{}",
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(5) }));
        Assert.Equal(ExtensionOperationStatus.Succeeded, okResponse.Status);
        Assert.Equal(0, okResponse.ExitCode);
        Assert.NotNull(okResponse.PayloadJson);
        Assert.Contains("\"recovered\":true", okResponse.PayloadJson!, StringComparison.Ordinal);
        Assert.True(runner.GetTelemetry(extensionId)?.RecoveryCount >= 1);
        Assert.Equal(0, runner.GetTelemetry(extensionId)?.ConsecutiveFailures);
        Assert.Equal(0, ManagedChildProcessRegistry.ActiveCount);

        using (var directChild = new Process { StartInfo = CreateSleepingChildStartInfo() })
        {
            Assert.True(directChild.Start());
            using var childLease = ManagedChildProcessRegistry.Register(directChild);
            Assert.True(ManagedChildProcessRegistry.ActiveCount >= 1);
            directChild.Kill(entireProcessTree: true);
            Assert.True(directChild.WaitForExit(5000));
            Assert.Equal(0, ManagedChildProcessRegistry.ActiveCount);
        }

        using (var faultingWorker = new Scene3DShaderViewWorker(
            static () => new D3D11ShaderPreviewRenderer.SceneRenderer(new ControllablePreviewDevice())))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await faultingWorker.EnqueueUploadAsync(static _ => throw new InvalidOperationException("Simulated upload fault."))
                    .WaitAsync(TimeSpan.FromSeconds(5)));

            int healthyUpload = await faultingWorker.EnqueueUploadAsync(static _ => 1337)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1337, healthyUpload);
            Assert.Equal(0, faultingWorker.PendingUploadCount);
            faultingWorker.Dispose();
            await faultingWorker.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        using (var failingFactoryWorker = new Scene3DShaderViewWorker(
            static () => throw new InvalidOperationException("Simulated renderer creation failure.")))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await failingFactoryWorker.EnqueueUploadAsync(static _ => 1)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, failingFactoryWorker.PendingUploadCount);
            failingFactoryWorker.Dispose();
            await failingFactoryWorker.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void LeakClassifier_AccuratelyDistinguishesCacheGrowthRuntimeRetentionAndTrueLeaks()
    {
        var stableSamples = new List<EnduranceResourceSample>();
        for (int i = 0; i < 6; i++)
        {
            stableSamples.Add(BuildSyntheticSample(i, managedHeap: 32L * MiB, gcCommitted: 64L * MiB, workingSet: 96L * MiB, privateMemory: 96L * MiB, trackedCache: 4L * MiB));
        }
        EnduranceResourceSample stablePost = BuildSyntheticSample(6, managedHeap: 33L * MiB, gcCommitted: 64L * MiB, workingSet: 96L * MiB, privateMemory: 96L * MiB, trackedCache: 4L * MiB);
        EnduranceStabilityVerdict stableVerdict = EnduranceLeakClassifier.Analyze(stableSamples, stablePost, Array.Empty<string>());
        Assert.True(stableVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.Stable, stableVerdict.OverallClassification);
        Assert.Empty(stableVerdict.FailureReasons);

        var cacheSamples = new List<EnduranceResourceSample>();
        for (int i = 0; i < 6; i++)
        {
            long growth = i * 8L * MiB;
            cacheSamples.Add(BuildSyntheticSample(i, managedHeap: 32L * MiB + growth, gcCommitted: 64L * MiB + growth, workingSet: 96L * MiB + growth, privateMemory: 96L * MiB + growth, trackedCache: growth));
        }
        EnduranceResourceSample cachePost = BuildSyntheticSample(6, managedHeap: 32L * MiB, gcCommitted: 64L * MiB, workingSet: 96L * MiB, privateMemory: 96L * MiB, trackedCache: 0L);
        EnduranceStabilityVerdict cacheVerdict = EnduranceLeakClassifier.Analyze(cacheSamples, cachePost, Array.Empty<string>());
        Assert.True(cacheVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.LegitimateCacheGrowth, cacheVerdict.OverallClassification);
        Assert.Empty(cacheVerdict.FailureReasons);

        long[] committedPlateau = [64L * MiB, 110L * MiB, 140L * MiB, 142L * MiB, 142L * MiB, 142L * MiB];
        long[] workingPlateau = [96L * MiB, 142L * MiB, 172L * MiB, 174L * MiB, 174L * MiB, 174L * MiB];
        var retainedSamples = new List<EnduranceResourceSample>();
        for (int i = 0; i < committedPlateau.Length; i++)
        {
            retainedSamples.Add(BuildSyntheticSample(i, managedHeap: 32L * MiB, gcCommitted: committedPlateau[i], workingSet: workingPlateau[i], privateMemory: committedPlateau[i] + 32L * MiB, trackedCache: 0L));
        }
        EnduranceResourceSample retainedPost = BuildSyntheticSample(6, managedHeap: 32L * MiB, gcCommitted: 142L * MiB, workingSet: 174L * MiB, privateMemory: 174L * MiB, trackedCache: 0L);
        EnduranceStabilityVerdict retainedVerdict = EnduranceLeakClassifier.Analyze(retainedSamples, retainedPost, Array.Empty<string>());
        Assert.True(retainedVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.RuntimeRetainedMemory, retainedVerdict.OverallClassification);
        Assert.Empty(retainedVerdict.FailureReasons);

        var cleanTracker = new EnduranceOwnershipTracker();
        TrackAndReleaseTemporary(cleanTracker, "ephemeral-object");
        Assert.Empty(cleanTracker.VerifyAllCollectedAfterGc());

        var leakyTracker = new EnduranceOwnershipTracker();
        object pinnedTarget = new byte[1024];
        leakyTracker.Track("pinned-object", pinnedTarget);
        IReadOnlyList<string> surviving = leakyTracker.VerifyAllCollectedAfterGc(maxGcPasses: 2);
        GC.KeepAlive(pinnedTarget);
        Assert.Contains("pinned-object", surviving);
        EnduranceStabilityVerdict weakRefLeakVerdict = EnduranceLeakClassifier.Analyze(stableSamples, stablePost, surviving);
        Assert.False(weakRefLeakVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, weakRefLeakVerdict.OverallClassification);
        Assert.Contains(weakRefLeakVerdict.FailureReasons, static r => r.Contains("pinned-object", StringComparison.Ordinal));

        var eventSource = new DiagnosticEventSource();
        eventSource.Changed += OnDiagnosticEvent;
        int leakedSubscriberCount = EnduranceResourceMonitor.CountEventSubscribers(eventSource, "Changed");
        Assert.Equal(1, leakedSubscriberCount);
        eventSource.Raise();
        EnduranceResourceSample subPost = stablePost with { EventSubscriptionCount = leakedSubscriberCount };
        EnduranceStabilityVerdict subLeakVerdict = EnduranceLeakClassifier.Analyze(stableSamples, subPost, Array.Empty<string>());
        Assert.False(subLeakVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, subLeakVerdict.OverallClassification);
        Assert.Contains(subLeakVerdict.FailureReasons, static r => r.Contains("EventSubscriptionCount", StringComparison.Ordinal));
        eventSource.Changed -= OnDiagnosticEvent;
        Assert.Equal(0, EnduranceResourceMonitor.CountEventSubscribers(eventSource, "Changed"));

        EnduranceResourceSample tempLeakPost = stablePost with { TempFileCount = 2, TempFileBytes = 8192L };
        EnduranceStabilityVerdict tempLeakVerdict = EnduranceLeakClassifier.Analyze(stableSamples, tempLeakPost, Array.Empty<string>());
        Assert.False(tempLeakVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, tempLeakVerdict.OverallClassification);
        Assert.Contains(tempLeakVerdict.FailureReasons, static r => r.Contains("TempFileCount", StringComparison.Ordinal));

        using (var walTemp = new TempRoot("wal-detect"))
        {
            string walFile = Path.Combine(walTemp.Path, "index.sqlite-wal");
            File.WriteAllBytes(walFile, new byte[] { 1, 2, 3, 4 });
            int residualWal = EnduranceResourceMonitor.CountSqliteWalShmFiles(walTemp.Path);
            Assert.Equal(1, residualWal);
            EnduranceResourceSample walLeakPost = stablePost with { SqliteResidualWalShmFiles = residualWal };
            EnduranceStabilityVerdict walLeakVerdict = EnduranceLeakClassifier.Analyze(stableSamples, walLeakPost, Array.Empty<string>());
            Assert.False(walLeakVerdict.Passed);
            Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, walLeakVerdict.OverallClassification);
            Assert.Contains(walLeakVerdict.FailureReasons, static r => r.Contains("SqliteResidualWalShmFiles", StringComparison.Ordinal));
        }

        var heapLeakSamples = new List<EnduranceResourceSample>();
        for (int i = 0; i < 6; i++)
        {
            long leak = i * 16L * MiB;
            heapLeakSamples.Add(BuildSyntheticSample(i, managedHeap: 32L * MiB + leak, gcCommitted: 64L * MiB + leak, workingSet: 96L * MiB + leak, privateMemory: 96L * MiB + leak, trackedCache: 0L));
        }
        EnduranceResourceSample heapLeakPost = heapLeakSamples[^1] with { StepIndex = 6 };
        EnduranceStabilityVerdict heapLeakVerdict = EnduranceLeakClassifier.Analyze(heapLeakSamples, heapLeakPost, Array.Empty<string>());
        Assert.False(heapLeakVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, heapLeakVerdict.OverallClassification);
        Assert.Contains(heapLeakVerdict.FailureReasons, static r => r.Contains("ManagedHeapBytes", StringComparison.Ordinal));

        int[] retainedHandles = [120, 126, 129, 129, 129, 129];
        int[] retainedThreadCounts = [12, 13, 14, 14, 14, 14];
        int[] retainedPoolCounts = [4, 5, 6, 6, 6, 6];
        var osHandleRetainedSamples = new List<EnduranceResourceSample>(retainedHandles.Length);
        for (int i = 0; i < retainedHandles.Length; i++)
        {
            osHandleRetainedSamples.Add(
                BuildSyntheticSample(i, managedHeap: 32L * MiB, gcCommitted: 64L * MiB, workingSet: 96L * MiB, privateMemory: 96L * MiB, trackedCache: 0L)
                with
                {
                    OsFileHandles = retainedHandles[i],
                    ProcessThreadCount = retainedThreadCounts[i],
                    ThreadPoolThreadCount = retainedPoolCounts[i]
                });
        }
        EnduranceResourceSample osHandleRetainedPost = osHandleRetainedSamples[^1] with { StepIndex = 6 };
        EnduranceStabilityVerdict osHandleRetainedVerdict = EnduranceLeakClassifier.Analyze(
            osHandleRetainedSamples,
            osHandleRetainedPost,
            Array.Empty<string>());
        Assert.True(osHandleRetainedVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.RuntimeRetainedMemory, osHandleRetainedVerdict.OverallClassification);
        Assert.Empty(osHandleRetainedVerdict.FailureReasons);
        EnduranceMetricTrend osHandleRetainedTrend = Assert.Single(
            osHandleRetainedVerdict.Trends,
            static t => t.MetricName == "OsFileHandles");
        Assert.Equal(EnduranceGrowthClassification.RuntimeRetainedMemory, osHandleRetainedTrend.Classification);

        var osHandleLeakSamples = new List<EnduranceResourceSample>(6);
        for (int i = 0; i < 6; i++)
        {
            osHandleLeakSamples.Add(
                BuildSyntheticSample(i, managedHeap: 32L * MiB, gcCommitted: 64L * MiB, workingSet: 96L * MiB, privateMemory: 96L * MiB, trackedCache: 0L)
                with
                {
                    OsFileHandles = 120 + (i * 4),
                    ProcessThreadCount = 12,
                    ThreadPoolThreadCount = 4
                });
        }
        EnduranceResourceSample osHandleLeakPost = osHandleLeakSamples[^1] with { StepIndex = 6 };
        EnduranceStabilityVerdict osHandleLeakVerdict = EnduranceLeakClassifier.Analyze(
            osHandleLeakSamples,
            osHandleLeakPost,
            Array.Empty<string>());
        Assert.False(osHandleLeakVerdict.Passed);
        Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, osHandleLeakVerdict.OverallClassification);
        Assert.Contains(osHandleLeakVerdict.FailureReasons, static r => r.Contains("OsFileHandles", StringComparison.Ordinal));
        EnduranceMetricTrend osHandleLeakTrend = Assert.Single(
            osHandleLeakVerdict.Trends,
            static t => t.MetricName == "OsFileHandles");
        Assert.Equal(EnduranceGrowthClassification.EffectiveLeak, osHandleLeakTrend.Classification);
    }

    [Fact]
    public void EnduranceCheckpoint_PersistsAndResumesAcrossMultiSegmentProfiles()
    {
        Assert.Equal(TimeSpan.Zero, EnduranceDurationProfiles.GetDuration(EnduranceDurationProfile.Custom));
        Assert.Equal(TimeSpan.FromMinutes(15), EnduranceDurationProfiles.GetDuration(EnduranceDurationProfile.Minutes15));
        Assert.Equal(TimeSpan.FromHours(1), EnduranceDurationProfiles.GetDuration(EnduranceDurationProfile.Hours1));
        Assert.Equal(TimeSpan.FromHours(4), EnduranceDurationProfiles.GetDuration(EnduranceDurationProfile.Hours4));
        Assert.Equal(TimeSpan.FromHours(8), EnduranceDurationProfiles.GetDuration(EnduranceDurationProfile.Hours8));
        Assert.Equal(TimeSpan.FromHours(12), EnduranceDurationProfiles.GetDuration(EnduranceDurationProfile.Hours12));

        Assert.True(EnduranceDurationProfiles.TryParse("15m", out EnduranceDurationProfile parsed15m));
        Assert.Equal(EnduranceDurationProfile.Minutes15, parsed15m);
        Assert.True(EnduranceDurationProfiles.TryParse("15min", out EnduranceDurationProfile parsed15min));
        Assert.Equal(EnduranceDurationProfile.Minutes15, parsed15min);
        Assert.True(EnduranceDurationProfiles.TryParse("1h", out EnduranceDurationProfile parsed1h));
        Assert.Equal(EnduranceDurationProfile.Hours1, parsed1h);
        Assert.True(EnduranceDurationProfiles.TryParse("4h", out EnduranceDurationProfile parsed4h));
        Assert.Equal(EnduranceDurationProfile.Hours4, parsed4h);
        Assert.True(EnduranceDurationProfiles.TryParse("8h", out EnduranceDurationProfile parsed8h));
        Assert.Equal(EnduranceDurationProfile.Hours8, parsed8h);
        Assert.True(EnduranceDurationProfiles.TryParse("12h", out EnduranceDurationProfile parsed12h));
        Assert.Equal(EnduranceDurationProfile.Hours12, parsed12h);
        Assert.False(EnduranceDurationProfiles.TryParse("99d", out _));

        TimeSpan segment = TimeSpan.FromHours(4);
        Assert.Equal(1, EnduranceDurationProfiles.GetRecommendedSegmentCount(EnduranceDurationProfile.Minutes15, segment));
        Assert.Equal(1, EnduranceDurationProfiles.GetRecommendedSegmentCount(EnduranceDurationProfile.Hours1, segment));
        Assert.Equal(1, EnduranceDurationProfiles.GetRecommendedSegmentCount(EnduranceDurationProfile.Hours4, segment));
        Assert.Equal(2, EnduranceDurationProfiles.GetRecommendedSegmentCount(EnduranceDurationProfile.Hours8, segment));
        Assert.Equal(3, EnduranceDurationProfiles.GetRecommendedSegmentCount(EnduranceDurationProfile.Hours12, segment));

        using var temp = new TempRoot("checkpoint-roundtrip");
        string checkpointPath = Path.Combine(temp.Path, "state.checkpoint.json");
        string reportPath = Path.Combine(temp.Path, "endurance-report.json");
        Assert.False(EnduranceCheckpointStore.TryLoad(checkpointPath, out EnduranceCheckpointState? missing));
        Assert.Null(missing);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = temp.Path,
            TrackedCacheBytesProvider = static () => 2L * MiB,
            VramProvider = static () => (true, 8L * MiB, 3L),
            GraphicsProvider = static () => (0, 1, 2L, 4, 512L),
            BufferBytesProvider = static () => 1024L,
            EventSubscriptionsProvider = static () => 0,
            PendingTasksProvider = static () => 0,
            SqliteProvider = static () => (5L, 0, 0)
        };
        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext),
            EnduranceResourceMonitor.CaptureSample(1, "post", monitorContext)
        };

        var state = new EnduranceCheckpointState(
            SchemaVersion: EnduranceCheckpointStore.CurrentSchemaVersion,
            Seed: 20260421,
            ProfileName: "8h",
            AccumulatedElapsedSeconds: 14400.5,
            TotalCompletedIterations: 22120,
            ScenarioIterations: new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["ProjectOpenClose"] = 100,
                ["TabSwitch"] = 1000,
                ["AssetSelection"] = 10000,
                ["FilterChange"] = 10000,
                ["Cancellation"] = 1020
            },
            Samples: samples,
            SavedUtc: DateTimeOffset.UtcNow);

        EnduranceCheckpointStore.Save(checkpointPath, state);
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "*.tmp", SearchOption.AllDirectories));
        Assert.True(EnduranceCheckpointStore.TryLoad(checkpointPath, out EnduranceCheckpointState? loaded));
        Assert.NotNull(loaded);
        Assert.Equal(state.SchemaVersion, loaded!.SchemaVersion);
        Assert.Equal(state.Seed, loaded.Seed);
        Assert.Equal(state.ProfileName, loaded.ProfileName);
        Assert.Equal(state.AccumulatedElapsedSeconds, loaded.AccumulatedElapsedSeconds);
        Assert.Equal(state.TotalCompletedIterations, loaded.TotalCompletedIterations);
        Assert.Equal(state.ScenarioIterations.Count, loaded.ScenarioIterations.Count);
        foreach (KeyValuePair<string, long> pair in state.ScenarioIterations)
        {
            Assert.Equal(pair.Value, loaded.ScenarioIterations[pair.Key]);
        }
        Assert.Equal(state.Samples.Count, loaded.Samples.Count);
        for (int i = 0; i < state.Samples.Count; i++)
        {
            Assert.Equal(state.Samples[i], loaded.Samples[i]);
        }

        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(loaded.Samples, loaded.Samples[^1], Array.Empty<string>());
        var report = new EnduranceRunReport(
            SchemaVersion: EnduranceReportWriter.CurrentSchemaVersion,
            StartedUtc: DateTimeOffset.UtcNow.AddMinutes(-15),
            FinishedUtc: DateTimeOffset.UtcNow,
            ProfileName: loaded.ProfileName,
            Seed: loaded.Seed,
            TotalIterations: loaded.TotalCompletedIterations,
            ScenarioIterations: loaded.ScenarioIterations,
            Verdict: verdict,
            Samples: loaded.Samples);
        EnduranceReportWriter.WriteJson(reportPath, report);
        Assert.True(File.Exists(reportPath));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "*.tmp", SearchOption.AllDirectories));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(reportPath)))
        {
            Assert.Equal("8h", doc.RootElement.GetProperty("profileName").GetString());
            Assert.Equal(20260421, doc.RootElement.GetProperty("seed").GetInt32());
        }

        string summary = EnduranceReportWriter.FormatSummary(report);
        Assert.Contains("8h", summary, StringComparison.Ordinal);
        Assert.Contains("20260421", summary, StringComparison.Ordinal);
        Assert.Contains(report.TotalIterations.ToString("N0"), summary, StringComparison.Ordinal);
        Assert.Contains(verdict.OverallClassification.ToString(), summary, StringComparison.Ordinal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TrackAndReleaseTemporary(EnduranceOwnershipTracker tracker, string label)
    {
        object ephemeral = new byte[1024];
        tracker.Track(label, ephemeral);
    }

    private static void OnDiagnosticEvent(object? sender, EventArgs e)
    {
    }

    private static EnduranceResourceSample BuildSyntheticSample(
        int stepIndex,
        long managedHeap,
        long gcCommitted,
        long workingSet,
        long privateMemory,
        long trackedCache)
    {
        long nativeEstimate = Math.Max(0L, privateMemory - gcCommitted);
        return new EnduranceResourceSample(
            CapturedUtc: DateTimeOffset.UtcNow.AddSeconds(stepIndex),
            StepIndex: stepIndex,
            Label: $"sample-{stepIndex}",
            ManagedHeapBytes: managedHeap,
            GcCommittedBytes: gcCommitted,
            GcFragmentedBytes: 0L,
            Gen0Collections: stepIndex,
            Gen1Collections: 0,
            Gen2Collections: 0,
            PrivateMemoryBytes: privateMemory,
            NativeHeapEstimateBytes: nativeEstimate,
            WorkingSetBytes: workingSet,
            VramAvailable: true,
            VramUsedBytes: 4L * MiB,
            VramResidentCount: 1L,
            PooledFileHandles: 0,
            OsFileHandles: 120,
            ProcessThreadCount: 12,
            ThreadPoolThreadCount: 4,
            ActiveTimerCount: 1L,
            PendingWorkItemCount: 0L,
            CoordinatorQueuedTasks: 0,
            ActiveOperationCount: 0,
            TrackedChildProcessCount: 0,
            EventSubscriptionCount: 0,
            GraphicsActiveLeases: 0,
            GraphicsPooledDevices: 0,
            GraphicsDeviceDiscards: 0L,
            ShaderCacheTextureCount: 0,
            ShaderCacheTextureBytes: 0L,
            BufferRetainedBytes: 0L,
            TempFileCount: 0,
            TempFileBytes: 0L,
            SqliteReadConnectionsOpened: 0L,
            SqliteResidualWalShmFiles: 0,
            SqlitePendingWrites: 0,
            TrackedCacheBytes: trackedCache);
    }

    private static void CopyDirectoryFiles(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string filePath in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(filePath, Path.Combine(destinationDir, Path.GetFileName(filePath)), overwrite: true);
        }
    }

    private static byte[] CreateCompressiblePixels(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int px = i >> 2;
            pixels[i] = (byte)((px >> 4) & 0xFF);
            pixels[i + 1] = (byte)((px >> 6) & 0xFF);
            pixels[i + 2] = (byte)(((px >> 2) & 0x3F) * 4);
            pixels[i + 3] = 255;
        }
        return pixels;
    }

    private static byte[] BuildInlineAudioClipBinary(
        string name,
        int channels,
        int frequency,
        int bitsPerSample,
        float lengthSeconds,
        byte[] inlinePayload,
        AudioCompressionFormat compressionFormat)
    {
        using var ms = new MemoryStream();
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        WriteInt32Le(ms, nameBytes.Length);
        ms.Write(nameBytes);
        while (ms.Position % 4 != 0)
        {
            ms.WriteByte(0);
        }

        WriteInt32Le(ms, 0);
        WriteInt32Le(ms, channels);
        WriteInt32Le(ms, frequency);
        WriteInt32Le(ms, bitsPerSample);
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(lenBytes, lengthSeconds);
        ms.Write(lenBytes);
        ms.Write(new byte[4]);
        WriteInt32Le(ms, 0);
        ms.Write(new byte[] { 1, 0, 0, 0 });
        WriteInt32Le(ms, 0);
        WriteUInt64Le(ms, 0UL);
        WriteUInt64Le(ms, (ulong)inlinePayload.Length);
        WriteInt32Le(ms, (int)compressionFormat);
        ms.Write(inlinePayload);
        return ms.ToArray();
    }

    private static void WriteInt32Le(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteUInt64Le(Stream stream, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static ProcessStartInfo CreateWorkerStartInfo(OutOfProcessInvocationRequest request)
    {
        if (OperatingSystem.IsWindows())
        {
            string cmdArgs = request.Method switch
            {
                "hang" => "/c ping -n 30 127.0.0.1 >nul",
                "crash" => "/c exit /b 42",
                _ => "/c echo {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"recovered\":true}}"
            };
            return new ProcessStartInfo("cmd.exe", cmdArgs);
        }

        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(request.Method switch
        {
            "hang" => "sleep 30",
            "crash" => "exit 42",
            _ => "printf '%s\\n' '{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"recovered\":true}}'"
        });
        return psi;
    }

    private static ProcessStartInfo CreateSleepingChildStartInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            return new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }

        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 30");
        return psi;
    }

    private sealed class CancellingScanProgress : IProgress<ScanProgress>
    {
        private readonly CancellationTokenSource _cts;

        public CancellingScanProgress(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public void Report(ScanProgress value)
        {
            _cts.Cancel();
        }
    }

    private sealed class MidReadFailingStream : Stream
    {
        private readonly byte[] _data;
        private readonly long _failAfterBytes;
        private long _position;

        public MidReadFailingStream(byte[] data, long failAfterBytes)
        {
            _data = data;
            _failAfterBytes = failAfterBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _data.LongLength;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _failAfterBytes)
            {
                throw new IOException("Simulated mid-read I/O failure.");
            }

            long allowed = Math.Min(count, _failAfterBytes - _position);
            long remaining = _data.LongLength - _position;
            int toCopy = (int)Math.Min(allowed, Math.Max(0L, remaining));
            if (toCopy <= 0)
            {
                return 0;
            }

            Array.Copy(_data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _data.LongLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _position = Math.Clamp(target, 0L, _data.LongLength);
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ControllableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
        }
    }

    private sealed class ControllableMemorySensor : ISystemMemorySensor
    {
        private readonly TimeProvider _timeProvider;

        public ControllableMemorySensor(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public double SystemMemoryLoadPercent { get; set; } = 25.0;

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null)
        {
            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: 32L * GiB,
                AvailablePhysicalMemoryBytes: 24L * GiB,
                EffectiveProcessMemoryLimitBytes: 32L * GiB,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: SystemMemoryLoadPercent,
                ProcessWorkingSetBytes: 256L * MiB,
                OtherApplicationsMemoryBytes: 4L * GiB,
                AvailableTempDiskBytes: 10L * GiB,
                GpuBudgetBytes: 8L * GiB,
                GpuUsageBytes: 256L * MiB,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: _timeProvider.GetUtcNow());
        }
    }

    private sealed class TrackingRecoveryParticipant : IMemoryRecoveryParticipant
    {
        public string Name => "EnduranceTrackingParticipant";
        public MemoryBudgetCategory Category => MemoryBudgetCategory.MaterializedObjects;
        public ResourcePriority Priority => ResourcePriority.BackgroundProcessing;
        public MemoryRecoveryAction SupportedActions => MemoryRecoveryAction.ShrinkUnusedCaches;
        public List<MemoryRecoveryContext> Invocations { get; } = new();

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            Invocations.Add(context);
            return new MemoryRecoveryResult(ReclaimedBytes: 0L, ItemsEvicted: 0, SkippedPinnedItems: 0, SpilledToDisk: false);
        }
    }

    private sealed class DiagnosticEventSource
    {
        public event EventHandler? Changed;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class ControllablePreviewDevice : IShaderPreviewDevice
    {
        private int _nextId;
        private int _disposeCount;

        public Exception? ThrowOnCreateBuffer { get; set; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public string BackendName => "ControllableMockD3D11";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities => new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: false);

        public IDisposable EnterContextScope() => NoOpScope.Instance;

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            if (ThrowOnCreateBuffer != null)
            {
                throw ThrowOnCreateBuffer;
            }

            return new GpuBufferHandle(Interlocked.Increment(ref _nextId));
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(Interlocked.Increment(ref _nextId));
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(Interlocked.Increment(ref _nextId));
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(Interlocked.Increment(ref _nextId));
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(Interlocked.Increment(ref _nextId));
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(Interlocked.Increment(ref _nextId));
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(Interlocked.Increment(ref _nextId));
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => new byte[width * height * 4];
        public void Dispose() => Interlocked.Increment(ref _disposeCount);

        private sealed class NoOpScope : IDisposable
        {
            public static readonly NoOpScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; }

        public TempRoot(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AssetStudio_Endurance_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}

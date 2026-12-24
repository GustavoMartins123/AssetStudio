using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio.Containers;
using AssetStudio.Performance;
using AssetStudio.Scheduling;

namespace AssetStudio
{
    public enum ProjectFileKind
    {
        Other,
        UnityBundle,
        SerializedFile,
        ResourceFile,
        Encrypted
    }

    public sealed class ScannedFileInfo
    {
        public ScannedFileInfo()
        {
        }

        public ScannedFileInfo(
            string path,
            long size,
            ProjectFileKind kind,
            long lastWriteTimeUtcTicks = 0,
            ulong contentSampleHash = 0,
            string? appliedDecryptionProvider = null)
        {
            Path = path ?? string.Empty;
            Size = size;
            Kind = kind;
            LastWriteTimeUtcTicks = lastWriteTimeUtcTicks;
            ContentSampleHash = contentSampleHash;
            AppliedDecryptionProvider = appliedDecryptionProvider;
        }

        public string Path { get; internal set; } = string.Empty;
        public long Size { get; internal set; }
        public long LastWriteTimeUtcTicks { get; internal set; }
        public ulong ContentSampleHash { get; internal set; }
        public ProjectFileKind Kind { get; internal set; }
        public string? BundleSignature { get; internal set; }
        public uint BundleVersion { get; internal set; }
        public string? BundleUnityVersion { get; internal set; }
        public string? AddressablesGroup { get; internal set; }
        public string? AppliedDecryptionProvider { get; internal set; }
        public StreamEncryptionBarrier? EncryptionBarrier { get; internal set; }
    }

    public sealed class ProjectRevalidationResult
    {
        public bool IsUnchanged { get; internal set; }
        public bool DecryptionContextChanged { get; internal set; }
        public List<string> AddedFiles { get; } = new List<string>();
        public List<string> ModifiedFiles { get; } = new List<string>();
        public List<string> DeletedFiles { get; } = new List<string>();
        public ProjectScanResult CurrentScanResult { get; internal set; } = new ProjectScanResult();
    }

    public struct ScanProgress
    {
        public int ScannedFiles { get; set; }
        /// <summary>-1 while enumeration is still running.</summary>
        public int TotalFiles { get; set; }
        public long ScannedBytes { get; set; }
        public int UnityBundleCount { get; set; }
        public int EncryptedFileCount { get; set; }
    }

    public sealed class ProjectScanResult
    {
        public ProjectScanResult()
        {
        }

        public ProjectScanResult(string rootPath, IEnumerable<ScannedFileInfo> files, string? decryptionContextDigest = null)
        {
            RootPath = rootPath ?? string.Empty;
            DecryptionContextDigest = decryptionContextDigest;
            if (files == null)
            {
                return;
            }

            foreach (var file in files)
            {
                if (file == null)
                {
                    continue;
                }

                Files.Add(file);
                TotalFiles++;
                TotalBytes += file.Size;
                switch (file.Kind)
                {
                    case ProjectFileKind.UnityBundle:
                        UnityBundleCount++;
                        break;
                    case ProjectFileKind.SerializedFile:
                        SerializedFileCount++;
                        break;
                    case ProjectFileKind.ResourceFile:
                        ResourceFileCount++;
                        break;
                    case ProjectFileKind.Encrypted:
                        EncryptedFileCount++;
                        break;
                    default:
                        OtherFileCount++;
                        break;
                }
            }
        }

        public string RootPath { get; internal set; } = string.Empty;
        public int TotalFiles { get; internal set; }
        public long TotalBytes { get; internal set; }
        public int UnityBundleCount { get; internal set; }
        public int SerializedFileCount { get; internal set; }
        public int ResourceFileCount { get; internal set; }
        public int EncryptedFileCount { get; internal set; }
        public int OtherFileCount { get; internal set; }
        public int ErrorCount { get; internal set; }
        public List<string> SampleUnityBundles { get; } = new List<string>();
        public List<StreamEncryptionBarrier> EncryptionBarriers { get; } = new List<StreamEncryptionBarrier>();
        public List<ScannedFileInfo> Files { get; } = new List<ScannedFileInfo>();
        public string? DecryptionContextDigest { get; internal set; }

        /// <summary>
        /// Number of Unity asset container files (bundles + serialized files) that can be read.
        /// </summary>
        public int ReadableAssetFileCount => UnityBundleCount + SerializedFileCount;

        /// <summary>
        /// Total Unity asset container files discovered, including unreadable encrypted files.
        /// </summary>
        public int TotalAssetFileCount => ReadableAssetFileCount + EncryptedFileCount;

        public bool HasEncryptedFiles => EncryptedFileCount > 0;

        /// <summary>
        /// Percentage of discovered asset files that are readable.
        /// Guaranteed to be strictly less than 100.0 whenever any encrypted files remain unreadable.
        /// </summary>
        public double CoveragePercent => ComputeCoveragePercent(ReadableAssetFileCount, EncryptedFileCount);

        public static double ComputeCoveragePercent(int readableAssetFiles, int encryptedFiles)
        {
            int safeReadable = Math.Max(0, readableAssetFiles);
            int safeEncrypted = Math.Max(0, encryptedFiles);
            if (safeEncrypted <= 0)
            {
                return 100.0;
            }

            int total = safeReadable + safeEncrypted;
            if (total <= 0 || safeReadable <= 0)
            {
                return 0.0;
            }

            double raw = safeReadable * 100.0 / total;
            // Never round up to 100% while encrypted files remain locked.
            double flooredToTenth = Math.Floor(raw * 10.0) / 10.0;
            return Math.Clamp(flooredToTenth, 0.0, 99.9);
        }

        public static double ScaleProgressToCoverage(double stagePercent, int readableAssetFiles, int encryptedFiles)
        {
            double clampedStage = Math.Clamp(stagePercent, 0.0, 100.0);
            if (encryptedFiles <= 0)
            {
                return clampedStage;
            }

            double cap = ComputeCoveragePercent(readableAssetFiles, encryptedFiles);
            if (cap <= 0.0)
            {
                return 0.0;
            }

            double scaled = (clampedStage / 100.0) * cap;
            double flooredToTenth = Math.Floor(scaled * 10.0) / 10.0;
            return Math.Clamp(flooredToTenth, 0.0, Math.Min(99.9, cap));
        }

        /// <summary>
        /// Estimated RAM needed to load all Unity bundles in this project.
        /// Uses a conservative multiplier over the sum of bundle file sizes on disk,
        /// because decompressed data + C# object graphs typically cost 5–10x the compressed size.
        /// </summary>
        public long EstimatedMemoryBytes { get; internal set; }

        public bool IsRisky => UnityBundleCount >= ProjectScanner.RiskyUnityBundleCount
                            || IsMemoryRisky;

        /// <summary>
        /// True when estimated memory exceeds available physical RAM.
        /// </summary>
        public bool IsMemoryRisky { get; internal set; }

        public long AvailableMemoryBytes { get; internal set; }
    }

    public static class ProjectScanner
    {
        public const int RiskyUnityBundleCount = 1000;
        private const int MaxSamples = 20;
        private const int MaxEncryptionBarrierSamples = 200;
        private const int ProgressReportInterval = 200;
        private const int ProgressThreadFlushBatch = 16;

        // Decompressed RAM usage is estimated at 6x size on disk.
        private const double MemoryMultiplier = 6.0;

        // Matches "group_name_<32hex>.bundle" or pure "<32hex>"
        private static readonly Regex AddressablesHashRegex = new Regex(
            @"^(?:(?<group>.+?)_)?[0-9a-f]{32}(?:\..+)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex AddressablesPlatformSegment = new Regex(
            @"(?:^|[\\/])(?:Standalone(?:Linux|Windows|OSX)\d*|Android|iOS|WebGL|Switch|PS[45]|XboxOne)(?:[\\/]|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static ProjectScanResult ScanFolder(
            string path,
            CancellationToken cancellationToken = default,
            IProgress<ScanProgress>? progress = null)
        {
            var hub = PerformanceMetricsHub.Default;
            bool trackPerf = hub.IsDetailedCollectionEnabled;
            using var opScope = trackPerf ? hub.BeginOperationScope(PerformanceOperationKind.Scan) : null;
            long scanStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            try
            {
                return ScanFolderCore(path, cancellationToken, progress);
            }
            finally
            {
                if (trackPerf)
                {
                    hub.RecordLoadDuration(PerformanceLoadStage.Scan, Stopwatch.GetElapsedTime(scanStart).TotalMilliseconds);
                }
            }
        }

        private static ProjectScanResult ScanFolderCore(
            string path,
            CancellationToken cancellationToken,
            IProgress<ScanProgress>? progress)
        {
            var result = new ProjectScanResult
            {
                RootPath = Path.GetFullPath(path)
            };

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            var discoveredEntries = new List<(string FullPath, long Length, long LastWriteUtcTicks)>();
            var discoveredPaths = new List<string>();
            try
            {
                var fileEntries = new FileSystemEnumerable<(string FullPath, long Length, long LastWriteUtcTicks)>(
                    result.RootPath,
                    (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.Ticks),
                    enumOptions)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
                };

                foreach (var entry in fileEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    discoveredEntries.Add(entry);
                    discoveredPaths.Add(entry.FullPath);
                }
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (ArgumentException)
            {
            }

            var sampleBundles = new List<string>(MaxSamples);
            var encryptionBarriers = new List<StreamEncryptionBarrier>();

            int totalFiles = 0;
            long totalBytes = 0;
            int unityBundleCount = 0;
            int serializedFileCount = 0;
            int resourceFileCount = 0;
            int encryptedFileCount = 0;
            int otherFileCount = 0;
            int errorCount = 0;
            long bundleBytesOnDisk = 0;

            List<(string FullPath, long Length, long LastWriteUtcTicks)> physicalEntriesToScan = discoveredEntries;
            IReadOnlyDictionary<string, StreamEncryptionBarrier>? unconfiguredVfsBarriers = null;
            IReadOnlySet<string>? unconfiguredVfsChunks = null;

            if (AssetInputDiscovery.TryOpenChunkedVfsRoot(result.RootPath, discoveredPaths, out var vfsReader, cancellationToken) && vfsReader != null)
            {
                using (vfsReader)
                {
                    var consumed = vfsReader.ConsumedPhysicalFiles;
                    if (consumed.Count > 0)
                    {
                        var remaining = new List<(string FullPath, long Length, long LastWriteUtcTicks)>(discoveredEntries.Count);
                        for (int i = 0; i < discoveredEntries.Count; i++)
                        {
                            if (!consumed.Contains(NormalizePathKey(discoveredEntries[i].FullPath)))
                            {
                                remaining.Add(discoveredEntries[i]);
                            }
                        }
                        physicalEntriesToScan = remaining;
                    }

                    var vfsProfile = vfsReader.Profile;
                    string appliedVfsProvider = string.IsNullOrWhiteSpace(vfsProfile.ProfileId)
                        ? "ChunkedCatalogVfs"
                        : $"ChunkedCatalogVfs:{vfsProfile.ProfileId}";

                    int entryCount = vfsReader.EntryCount;
                    for (int i = 0; i < entryCount; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!vfsReader.IsEntryBackedOnDisk(i))
                        {
                            continue;
                        }

                        var entry = vfsReader.GetEntry(i);
                        var chunkInfo = vfsReader.GetChunkInfo(entry.ChunkIndex);
                        string relPath = vfsReader.GetRelativePath(i);
                        string virtualPath = ArchiveContainerReader.FormatVirtualPath(chunkInfo.PhysicalPath, relPath);
                        ProjectFileKind entryKind = ClassifyChunkedVfsEntryKind(relPath, vfsProfile);
                        ulong virtualSampleHash = ComputeVirtualEntrySampleHash(chunkInfo.ChunkMd5Hex, entry.Offset, entry.Length);

                        var vfsInfo = new ScannedFileInfo
                        {
                            Path = virtualPath,
                            Size = entry.Length,
                            LastWriteTimeUtcTicks = chunkInfo.LastWriteTimeUtcTicks,
                            ContentSampleHash = virtualSampleHash,
                            Kind = entryKind,
                            AppliedDecryptionProvider = appliedVfsProvider
                        };

                        result.Files.Add(vfsInfo);
                        totalFiles++;
                        totalBytes += entry.Length;

                        switch (entryKind)
                        {
                            case ProjectFileKind.UnityBundle:
                                unityBundleCount++;
                                bundleBytesOnDisk += entry.Length;
                                if (sampleBundles.Count < MaxSamples)
                                {
                                    sampleBundles.Add(virtualPath);
                                }
                                break;
                            case ProjectFileKind.SerializedFile:
                                serializedFileCount++;
                                break;
                            case ProjectFileKind.ResourceFile:
                                resourceFileCount++;
                                break;
                            default:
                                otherFileCount++;
                                break;
                        }
                    }
                }
            }
            else if (ChunkedCatalogVfsRegistry.HasChunkedCatalogFilesWithoutProfile(result.RootPath, discoveredPaths, out var barrierInfo)
                     && barrierInfo != null)
            {
                unconfiguredVfsBarriers = barrierInfo.BarriersByCatalogPath;
                unconfiguredVfsChunks = barrierInfo.ChunkPaths;
            }

            int totalFilesCount = physicalEntriesToScan.Count + totalFiles;
            int progressScanned = totalFiles;
            long progressBytes = totalBytes;
            int progressBundles = unityBundleCount;
            int progressEncrypted = encryptedFileCount;
            int lastReportedCount = 0;
            int effectiveReportInterval = totalFilesCount > 0
                ? Math.Clamp(totalFilesCount / 25, ProgressThreadFlushBatch, ProgressReportInterval)
                : ProgressReportInterval;
            object progressReportLock = new object();
            object mergeLock = new object();

            void FlushProgress(ScanThreadAccumulator acc)
            {
                if (progress == null || acc.PendingProgressFiles <= 0)
                {
                    return;
                }

                var currentScanned = Interlocked.Add(ref progressScanned, acc.PendingProgressFiles);
                Interlocked.Add(ref progressBytes, acc.PendingProgressBytes);
                Interlocked.Add(ref progressBundles, acc.PendingProgressBundles);
                Interlocked.Add(ref progressEncrypted, acc.PendingProgressEncrypted);
                acc.PendingProgressFiles = 0;
                acc.PendingProgressBytes = 0;
                acc.PendingProgressBundles = 0;
                acc.PendingProgressEncrypted = 0;

                if (currentScanned - Volatile.Read(ref lastReportedCount) >= effectiveReportInterval)
                {
                    lock (progressReportLock)
                    {
                        var latestScanned = Volatile.Read(ref progressScanned);
                        if (latestScanned - lastReportedCount >= effectiveReportInterval)
                        {
                            lastReportedCount = latestScanned;
                            progress.Report(new ScanProgress
                            {
                                ScannedFiles = latestScanned,
                                TotalFiles = totalFilesCount,
                                ScannedBytes = Volatile.Read(ref progressBytes),
                                UnityBundleCount = Volatile.Read(ref progressBundles),
                                EncryptedFileCount = Volatile.Read(ref progressEncrypted)
                            });
                        }
                    }
                }
            }

            var configuredScanThreads = AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_SCAN_THREADS", 0.6);
            var scanIoProfile = StorageVolumeProfiler.GetProfileForPath(result.RootPath);
            var volumeScanCap = Math.Max(1, Math.Min(configuredScanThreads, scanIoProfile.MaxConcurrentReads));
            var scanDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.IoBound,
                WorkloadPriority.Normal,
                volumeScanCap,
                volumeKey: Path.GetPathRoot(result.RootPath));
            var parallelOptions = new System.Threading.Tasks.ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = scanDop
            };

            System.Threading.Tasks.Parallel.ForEach(
                physicalEntriesToScan,
                parallelOptions,
                static () => new ScanThreadAccumulator(),
                (entry, _, acc) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string file = entry.FullPath;
                    long length = entry.Length;
                    long lastWriteUtcTicks = entry.LastWriteUtcTicks;
                    var fileInfo = new ScannedFileInfo { Path = file };
                    bool isError = false;
                    ulong contentSampleHash = 0;
                    ProjectFileKind kind = ProjectFileKind.Other;
                    string? bundleSig = null;
                    uint bundleVer = 0;
                    string? bundleUnityVer = null;
                    string? appliedProvider = null;
                    StreamEncryptionBarrier? barrier = null;

                    try
                    {
                        string? normalizedFileKey = (unconfiguredVfsBarriers != null || unconfiguredVfsChunks != null)
                            ? NormalizePathKey(file)
                            : null;

                        if (unconfiguredVfsBarriers != null
                            && normalizedFileKey != null
                            && unconfiguredVfsBarriers.TryGetValue(normalizedFileKey, out var vfsBarrier))
                        {
                            kind = ProjectFileKind.Encrypted;
                            barrier = vfsBarrier;
                            contentSampleHash = XxHash64.ComputeHeadFileSampleHash(file, length);
                        }
                        else if (unconfiguredVfsChunks != null
                                 && normalizedFileKey != null
                                 && unconfiguredVfsChunks.Contains(normalizedFileKey))
                        {
                            // Chunk container blob belonging to an unconfigured encrypted VFS group:
                            // avoid opening/reading chunk payloads or emitting duplicate entropy barriers.
                            kind = ProjectFileKind.Other;
                        }
                        else
                        {
                            var detection = DetectFileKindExtended(file, length);
                            kind = detection.Kind;
                            contentSampleHash = detection.ContentSampleHash;
                            bundleSig = detection.BundleSignature;
                            bundleVer = detection.BundleVersion;
                            bundleUnityVer = detection.BundleUnityVersion;
                            appliedProvider = detection.AppliedDecryptionProvider;
                            barrier = detection.EncryptionBarrier;
                        }
                    }
                    catch (IOException)
                    {
                        isError = true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        isError = true;
                    }

                    fileInfo.Size = length;
                    fileInfo.LastWriteTimeUtcTicks = lastWriteUtcTicks;
                    fileInfo.ContentSampleHash = contentSampleHash;
                    fileInfo.Kind = kind;
                    fileInfo.BundleSignature = bundleSig;
                    fileInfo.BundleVersion = bundleVer;
                    fileInfo.BundleUnityVersion = bundleUnityVer;
                    fileInfo.AddressablesGroup = InferAddressablesGroup(file);
                    fileInfo.AppliedDecryptionProvider = appliedProvider;
                    fileInfo.EncryptionBarrier = barrier;

                    acc.Files.Add(fileInfo);
                    acc.TotalFiles++;
                    acc.PendingProgressFiles++;
                    if (isError)
                    {
                        acc.ErrorCount++;
                    }
                    else
                    {
                        acc.TotalBytes += length;
                        acc.PendingProgressBytes += length;
                        switch (kind)
                        {
                            case ProjectFileKind.UnityBundle:
                                acc.UnityBundleCount++;
                                acc.PendingProgressBundles++;
                                acc.BundleBytesOnDisk += length;
                                if (acc.SampleBundles.Count < MaxSamples)
                                {
                                    acc.SampleBundles.Add(file);
                                }
                                break;
                            case ProjectFileKind.SerializedFile:
                                acc.SerializedFileCount++;
                                break;
                            case ProjectFileKind.ResourceFile:
                                acc.ResourceFileCount++;
                                break;
                            case ProjectFileKind.Encrypted:
                                acc.EncryptedFileCount++;
                                acc.PendingProgressEncrypted++;
                                if (barrier.HasValue)
                                {
                                    acc.EncryptionBarriers.Add(barrier.Value);
                                }
                                break;
                            default:
                                acc.OtherFileCount++;
                                break;
                        }
                    }

                    if (progress != null && acc.PendingProgressFiles >= ProgressThreadFlushBatch)
                    {
                        FlushProgress(acc);
                    }

                    return acc;
                },
                acc =>
                {
                    if (progress != null && acc.PendingProgressFiles > 0)
                    {
                        FlushProgress(acc);
                    }

                    lock (mergeLock)
                    {
                        result.Files.AddRange(acc.Files);
                        totalFiles += acc.TotalFiles;
                        totalBytes += acc.TotalBytes;
                        unityBundleCount += acc.UnityBundleCount;
                        serializedFileCount += acc.SerializedFileCount;
                        resourceFileCount += acc.ResourceFileCount;
                        encryptedFileCount += acc.EncryptedFileCount;
                        otherFileCount += acc.OtherFileCount;
                        errorCount += acc.ErrorCount;
                        bundleBytesOnDisk += acc.BundleBytesOnDisk;
                        for (int i = 0; i < acc.SampleBundles.Count && sampleBundles.Count < MaxSamples; i++)
                        {
                            sampleBundles.Add(acc.SampleBundles[i]);
                        }
                        if (acc.EncryptionBarriers.Count > 0)
                        {
                            encryptionBarriers.AddRange(acc.EncryptionBarriers);
                        }
                    }
                });

            result.TotalFiles = totalFiles;
            result.TotalBytes = totalBytes;
            result.UnityBundleCount = unityBundleCount;
            result.SerializedFileCount = serializedFileCount;
            result.ResourceFileCount = resourceFileCount;
            result.EncryptedFileCount = encryptedFileCount;
            result.OtherFileCount = otherFileCount;
            result.ErrorCount = errorCount;

            result.SampleUnityBundles.AddRange(sampleBundles);
            result.EncryptionBarriers.AddRange(
                EncryptionBarrierSamples.Select(encryptionBarriers, MaxEncryptionBarrierSamples, EncryptionBarrierSamples.PlatformPathComparer));
            result.DecryptionContextDigest = ComputeDecryptionContextDigest();

            result.EstimatedMemoryBytes = (long)(bundleBytesOnDisk * MemoryMultiplier);
            result.AvailableMemoryBytes = GetAvailableMemoryBytes();
            result.IsMemoryRisky = result.AvailableMemoryBytes > 0
                                && result.EstimatedMemoryBytes > result.AvailableMemoryBytes;

            progress?.Report(new ScanProgress
            {
                ScannedFiles = totalFiles,
                TotalFiles = totalFiles,
                ScannedBytes = totalBytes,
                UnityBundleCount = unityBundleCount,
                EncryptedFileCount = encryptedFileCount
            });

            return result;
        }

        /// <summary>
        /// Fast O(N) folder revalidation against a prior <see cref="ProjectScanResult"/> snapshot.
        /// Checks file additions, deletions, (Length, LastWriteTimeUtc.Ticks) drift, known in-flight dirty paths,
        /// racy-clean recent writes (bounded &lt;= 12 KiB xxHash64 sample), and active decryption context changes.
        /// Re-probes only added or modified files when constructing <see cref="ProjectRevalidationResult.CurrentScanResult"/>.
        /// </summary>
        public static ProjectRevalidationResult RevalidateFolder(
            string path,
            ProjectScanResult baselineScan,
            IReadOnlyCollection<string>? knownDirtyPaths = null,
            bool verifyAllContentSamples = false,
            CancellationToken cancellationToken = default)
        {
            return RevalidateFolder(
                path,
                baselineScan,
                knownDirtyPaths,
                verifyAllContentSamples,
                caseSensitivePaths: OperatingSystem.IsLinux(),
                cancellationToken);
        }

        public static ProjectRevalidationResult RevalidateFolder(
            string path,
            ProjectScanResult baselineScan,
            IReadOnlyCollection<string>? knownDirtyPaths,
            bool verifyAllContentSamples,
            bool caseSensitivePaths,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(baselineScan);

            var revalidation = new ProjectRevalidationResult();
            var currentDecryptionDigest = ComputeDecryptionContextDigest();
            var decryptionChanged = !string.Equals(
                baselineScan.DecryptionContextDigest ?? string.Empty,
                currentDecryptionDigest ?? string.Empty,
                StringComparison.Ordinal);
            revalidation.DecryptionContextChanged = decryptionChanged;

            if (decryptionChanged)
            {
                var fresh = ScanFolder(path, cancellationToken);
                revalidation.IsUnchanged = false;
                revalidation.CurrentScanResult = fresh;
                foreach (var f in fresh.Files)
                {
                    revalidation.ModifiedFiles.Add(f.Path);
                }
                return revalidation;
            }

            var pathComparer = caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            bool baselineHasVirtualEntries = false;
            var baselineByKey = new Dictionary<string, ScannedFileInfo>(baselineScan.Files.Count, pathComparer);
            foreach (var item in baselineScan.Files)
            {
                if (!string.IsNullOrWhiteSpace(item.Path))
                {
                    if (item.Path.IndexOf('!') > 0)
                    {
                        baselineHasVirtualEntries = true;
                    }
                    baselineByKey[NormalizePathKey(item.Path)] = item;
                }
            }

            if (baselineHasVirtualEntries)
            {
                var fresh = ScanFolder(path, cancellationToken);
                var seenFreshKeys = new HashSet<string>(pathComparer);
                foreach (var item in fresh.Files)
                {
                    var key = NormalizePathKey(item.Path);
                    seenFreshKeys.Add(key);
                    if (!baselineByKey.TryGetValue(key, out var prev))
                    {
                        revalidation.AddedFiles.Add(item.Path);
                    }
                    else if (prev.Size != item.Size
                             || prev.LastWriteTimeUtcTicks != item.LastWriteTimeUtcTicks
                             || prev.ContentSampleHash != item.ContentSampleHash)
                    {
                        revalidation.ModifiedFiles.Add(item.Path);
                    }
                }

                foreach (var kvp in baselineByKey)
                {
                    if (!seenFreshKeys.Contains(kvp.Key))
                    {
                        revalidation.DeletedFiles.Add(kvp.Value.Path);
                    }
                }

                revalidation.IsUnchanged = revalidation.AddedFiles.Count == 0
                    && revalidation.ModifiedFiles.Count == 0
                    && revalidation.DeletedFiles.Count == 0;
                revalidation.CurrentScanResult = revalidation.IsUnchanged ? baselineScan : fresh;
                return revalidation;
            }

            HashSet<string>? dirtyKeySet = null;
            if (knownDirtyPaths != null && knownDirtyPaths.Count > 0)
            {
                dirtyKeySet = new HashSet<string>(pathComparer);
                foreach (var dirtyPath in knownDirtyPaths)
                {
                    if (!string.IsNullOrWhiteSpace(dirtyPath))
                    {
                        dirtyKeySet.Add(NormalizePathKey(dirtyPath));
                    }
                }
            }

            var seenBaselineKeys = new HashSet<string>(pathComparer);
            var unchangedFiles = new List<ScannedFileInfo>(baselineScan.Files.Count);
            var filesToReprobe = new List<string>();
            var nowUtcTicks = DateTime.UtcNow.Ticks;
            var racyCleanWindowTicks = TimeSpan.FromSeconds(2).Ticks;

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            var fileEntries = new FileSystemEnumerable<(string FullPath, long Length, long LastWriteUtcTicks)>(
                path,
                (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.Ticks),
                enumOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
            };

            foreach (var entry in fileEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = entry.FullPath;
                var key = NormalizePathKey(file);

                if (!baselineByKey.TryGetValue(key, out var baselineFile))
                {
                    revalidation.AddedFiles.Add(file);
                    filesToReprobe.Add(file);
                    continue;
                }

                seenBaselineKeys.Add(key);

                if (dirtyKeySet != null && dirtyKeySet.Contains(key))
                {
                    revalidation.ModifiedFiles.Add(file);
                    filesToReprobe.Add(file);
                    continue;
                }

                bool changed = false;
                try
                {
                    var currentLen = entry.Length;
                    var currentMtimeTicks = entry.LastWriteUtcTicks;
                    if (currentLen != baselineFile.Size || currentMtimeTicks != baselineFile.LastWriteTimeUtcTicks)
                    {
                        changed = true;
                    }
                    else if (verifyAllContentSamples || Math.Abs(nowUtcTicks - currentMtimeTicks) <= racyCleanWindowTicks)
                    {
                        var liveSampleHash = XxHash64.ComputeHeadFileSampleHash(file, currentLen);
                        if (liveSampleHash != baselineFile.ContentSampleHash)
                        {
                            changed = true;
                        }
                    }
                }
                catch (IOException)
                {
                    changed = true;
                }
                catch (UnauthorizedAccessException)
                {
                    changed = true;
                }

                if (changed)
                {
                    revalidation.ModifiedFiles.Add(file);
                    filesToReprobe.Add(file);
                }
                else
                {
                    unchangedFiles.Add(baselineFile);
                }
            }

            foreach (var kvp in baselineByKey)
            {
                if (!seenBaselineKeys.Contains(kvp.Key))
                {
                    revalidation.DeletedFiles.Add(kvp.Value.Path);
                }
            }

            if (revalidation.AddedFiles.Count == 0
                && revalidation.ModifiedFiles.Count == 0
                && revalidation.DeletedFiles.Count == 0)
            {
                revalidation.IsUnchanged = true;
                revalidation.CurrentScanResult = baselineScan;
                return revalidation;
            }

            revalidation.IsUnchanged = false;
            var updated = new ProjectScanResult
            {
                RootPath = Path.GetFullPath(path),
                DecryptionContextDigest = currentDecryptionDigest
            };

            var reprobedBag = new ConcurrentBag<(ScannedFileInfo Info, bool IsError)>();
            if (filesToReprobe.Count > 0)
            {
                var configuredScanThreads = AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_SCAN_THREADS", 0.6);
                var scanIoProfile = StorageVolumeProfiler.GetProfileForPath(updated.RootPath);
                var volumeScanCap = Math.Max(1, Math.Min(configuredScanThreads, scanIoProfile.MaxConcurrentReads));
                var scanDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.IoBound,
                    WorkloadPriority.Normal,
                    volumeScanCap,
                    volumeKey: Path.GetPathRoot(updated.RootPath));
                if (scanDop <= 1)
                {
                    for (int i = 0; i < filesToReprobe.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var scanned = ProbeSingleFile(filesToReprobe[i], out var isError);
                        reprobedBag.Add((scanned, isError));
                    }
                }
                else
                {
                    var parallelOptions = new System.Threading.Tasks.ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = scanDop
                    };

                    System.Threading.Tasks.Parallel.ForEach(filesToReprobe, parallelOptions, file =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var scanned = ProbeSingleFile(file, out var isError);
                        reprobedBag.Add((scanned, isError));
                    });
                }
            }

            long totalBytes = 0;
            long bundleBytesOnDisk = 0;
            int unityBundleCount = 0;
            int serializedFileCount = 0;
            int resourceFileCount = 0;
            int encryptedFileCount = 0;
            int otherFileCount = 0;
            int errorCount = 0;
            var barriers = new List<StreamEncryptionBarrier>();

            void AccumulateFile(ScannedFileInfo fi, bool isError)
            {
                updated.Files.Add(fi);
                if (isError)
                {
                    errorCount++;
                    return;
                }

                totalBytes += fi.Size;
                switch (fi.Kind)
                {
                    case ProjectFileKind.UnityBundle:
                        unityBundleCount++;
                        bundleBytesOnDisk += fi.Size;
                        if (updated.SampleUnityBundles.Count < MaxSamples)
                        {
                            updated.SampleUnityBundles.Add(fi.Path);
                        }
                        break;
                    case ProjectFileKind.SerializedFile:
                        serializedFileCount++;
                        break;
                    case ProjectFileKind.ResourceFile:
                        resourceFileCount++;
                        break;
                    case ProjectFileKind.Encrypted:
                        encryptedFileCount++;
                        if (fi.EncryptionBarrier.HasValue)
                        {
                            barriers.Add(fi.EncryptionBarrier.Value);
                        }
                        break;
                    default:
                        otherFileCount++;
                        break;
                }
            }

            foreach (var unchanged in unchangedFiles)
            {
                AccumulateFile(unchanged, isError: false);
            }

            foreach (var (reprobed, isError) in reprobedBag)
            {
                AccumulateFile(reprobed, isError);
            }

            updated.TotalFiles = updated.Files.Count;
            updated.TotalBytes = totalBytes;
            updated.UnityBundleCount = unityBundleCount;
            updated.SerializedFileCount = serializedFileCount;
            updated.ResourceFileCount = resourceFileCount;
            updated.EncryptedFileCount = encryptedFileCount;
            updated.OtherFileCount = otherFileCount;
            updated.ErrorCount = errorCount;
            updated.EncryptionBarriers.AddRange(EncryptionBarrierSamples.Select(barriers, MaxEncryptionBarrierSamples, pathComparer));
            updated.EstimatedMemoryBytes = (long)(bundleBytesOnDisk * MemoryMultiplier);
            updated.AvailableMemoryBytes = GetAvailableMemoryBytes();
            updated.IsMemoryRisky = updated.AvailableMemoryBytes > 0
                                 && updated.EstimatedMemoryBytes > updated.AvailableMemoryBytes;

            revalidation.CurrentScanResult = updated;
            return revalidation;
        }

        private static ScannedFileInfo ProbeSingleFile(string file, out bool isError)
        {
            var fileInfo = new ScannedFileInfo { Path = file };
            isError = false;
            long length = 0;
            long lastWriteUtcTicks = 0;
            ulong contentSampleHash = 0;
            ProjectFileKind kind = ProjectFileKind.Other;
            string? bundleSig = null;
            uint bundleVer = 0;
            string? bundleUnityVer = null;
            string? appliedProvider = null;
            StreamEncryptionBarrier? barrier = null;

            try
            {
                var info = new FileInfo(file);
                length = info.Length;
                lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;

                var detection = DetectFileKindExtended(file, length);
                kind = detection.Kind;
                contentSampleHash = detection.ContentSampleHash;
                bundleSig = detection.BundleSignature;
                bundleVer = detection.BundleVersion;
                bundleUnityVer = detection.BundleUnityVersion;
                appliedProvider = detection.AppliedDecryptionProvider;
                barrier = detection.EncryptionBarrier;
            }
            catch (IOException)
            {
                isError = true;
            }
            catch (UnauthorizedAccessException)
            {
                isError = true;
            }

            fileInfo.Size = length;
            fileInfo.LastWriteTimeUtcTicks = lastWriteUtcTicks;
            fileInfo.ContentSampleHash = contentSampleHash;
            fileInfo.Kind = kind;
            fileInfo.BundleSignature = bundleSig;
            fileInfo.BundleVersion = bundleVer;
            fileInfo.BundleUnityVersion = bundleUnityVer;
            fileInfo.AddressablesGroup = InferAddressablesGroup(file);
            fileInfo.AppliedDecryptionProvider = appliedProvider;
            fileInfo.EncryptionBarrier = barrier;
            return fileInfo;
        }

        private static string NormalizePathKey(string path)
        {
            if (path.IndexOf('!') > 0)
            {
                return ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(path);
            }

            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static ProjectFileKind ClassifyChunkedVfsEntryKind(string relativePath, ChunkedCatalogVfsProfile profile)
        {
            string ext = Path.GetExtension(relativePath);
            if (profile.IsUnityBundleExtension(ext))
            {
                return ProjectFileKind.UnityBundle;
            }

            if (ext.Equals(".resS", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".resource", StringComparison.OrdinalIgnoreCase))
            {
                return ProjectFileKind.ResourceFile;
            }

            if (ext.Equals(".assets", StringComparison.OrdinalIgnoreCase))
            {
                return ProjectFileKind.SerializedFile;
            }

            return ProjectFileKind.Other;
        }

        private static ulong ComputeVirtualEntrySampleHash(string chunkMd5Hex, long offset, long length)
        {
            const ulong fnvOffsetBasis = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;
            ulong hash = fnvOffsetBasis;
            if (!string.IsNullOrEmpty(chunkMd5Hex))
            {
                for (int i = 0; i < chunkMd5Hex.Length; i++)
                {
                    hash ^= (byte)chunkMd5Hex[i];
                    hash *= fnvPrime;
                }
            }
            hash ^= (ulong)offset;
            hash *= fnvPrime;
            hash ^= (ulong)length;
            hash *= fnvPrime;
            return hash;
        }

        public static string? ComputeDecryptionContextDigest()
        {
            var profiles = DecryptionHelper.GetRegisteredProfiles();
            var customProviders = DecryptionHelper.GetCustomProviders();
            bool hasVfsProfiles = ChunkedCatalogVfsRegistry.HasEnabledProfiles();
            bool hasObfuscatedBundleProfiles = ObfuscatedBundleRegistry.HasEnabledProfiles();

            List<DecryptionProfile>? enabledProfiles = null;
            for (var i = 0; i < profiles.Count; i++)
            {
                if (profiles[i].Enabled)
                {
                    enabledProfiles ??= new List<DecryptionProfile>();
                    enabledProfiles.Add(profiles[i]);
                }
            }

            if ((enabledProfiles == null || enabledProfiles.Count == 0)
                && customProviders.Count == 0
                && !hasVfsProfiles
                && !hasObfuscatedBundleProfiles)
            {
                return null;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendUtf8(hasher, "decryption-ctx-v1\0");

            if (enabledProfiles != null && enabledProfiles.Count > 0)
            {
                enabledProfiles.Sort(static (a, b) => string.CompareOrdinal(a.Id ?? string.Empty, b.Id ?? string.Empty));
                foreach (var p in enabledProfiles)
                {
                    AppendUtf8(hasher, "P|");
                    AppendUtf8(hasher, p.Id ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.Algorithm ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.FileNamePattern ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.PathPattern ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.MagicHex ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.MagicOffset.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.MinFileSize.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.SizeMultiple.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.SkipBytes.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.XorKeyHex ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.KeyHex ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.KeyUtf8 ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.IvHex ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.NonceHex ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.IvUtf8 ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.IvFromStreamPrefix ? "1" : "0");
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.IvFromFileNameHash ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.UseFileNameAsSalt ? "1" : "0");
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.UseFileNameWithoutExtension ? "1" : "0");
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.Padding ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.CounterStart.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.CounterLittleEndian ? "1" : "0");
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.KeyDerivation ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.SaltHex ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.SaltUtf8 ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.KdfIterations.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.DerivedKeyLength.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.RangeStart.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.RangeLength.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.CatalogPath ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.Block512Token ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, p.BlockSizeBits.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "\0");
                }
            }

            if (customProviders.Count > 0)
            {
                var orderedProviders = customProviders
                    .OrderBy(static p => p.Id ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(static p => p.Priority);
                foreach (var provider in orderedProviders)
                {
                    AppendUtf8(hasher, "C|");
                    AppendUtf8(hasher, provider.Id ?? string.Empty);
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, provider.Priority.ToString(CultureInfo.InvariantCulture));
                    AppendUtf8(hasher, "|");
                    AppendUtf8(hasher, provider.GetType().FullName ?? string.Empty);
                    AppendUtf8(hasher, "\0");
                }
            }

            if (hasVfsProfiles)
            {
                ChunkedCatalogVfsRegistry.AppendDigestContribution(hasher);
            }

            if (hasObfuscatedBundleProfiles)
            {
                ObfuscatedBundleRegistry.AppendDigestContribution(hasher);
            }

            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }

        private static void AppendUtf8(IncrementalHash hasher, string text)
        {
            if (text.Length == 0)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            hasher.AppendData(bytes);
        }

        private static long GetAvailableMemoryBytes()
        {
            try
            {
                var memInfo = GC.GetGCMemoryInfo();
                if (memInfo.TotalAvailableMemoryBytes > 0)
                    return memInfo.TotalAvailableMemoryBytes;
            }
            catch
            {
                // Silent fallback
            }

            // Linux fallback: read MemAvailable from /proc/meminfo
            try
            {
                if (File.Exists("/proc/meminfo"))
                {
                    foreach (var line in File.ReadLines("/proc/meminfo"))
                    {
                        if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        {
                            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
                                return kb * 1024;
                        }
                    }
                }
            }
            catch
            {
            }

            return 0;
        }

        #region File detection

        private sealed class ScanThreadAccumulator
        {
            public readonly List<ScannedFileInfo> Files = new();
            public readonly List<string> SampleBundles = new(MaxSamples);
            public readonly List<StreamEncryptionBarrier> EncryptionBarriers = new();
            public int TotalFiles;
            public long TotalBytes;
            public int UnityBundleCount;
            public int SerializedFileCount;
            public int ResourceFileCount;
            public int EncryptedFileCount;
            public int OtherFileCount;
            public int ErrorCount;
            public long BundleBytesOnDisk;
            public int PendingProgressFiles;
            public long PendingProgressBytes;
            public int PendingProgressBundles;
            public int PendingProgressEncrypted;
        }

        private struct FileDetectionResult
        {
            public ProjectFileKind Kind;
            public ulong ContentSampleHash;
            public string? BundleSignature;
            public uint BundleVersion;
            public string? BundleUnityVersion;
            public string? AppliedDecryptionProvider;
            public StreamEncryptionBarrier? EncryptionBarrier;
        }

        private static FileDetectionResult DetectFileKindExtended(string path, long fileSize)
        {
            var result = new FileDetectionResult { Kind = ProjectFileKind.Other };

            if (fileSize <= 0)
            {
                result.ContentSampleHash = XxHash64.ComputeFileSampleHash(path, 0, out _);
                ReadOnlySpan<char> zeroExt = Path.GetExtension(path.AsSpan());
                if (zeroExt.Equals(".resS", StringComparison.OrdinalIgnoreCase)
                    || zeroExt.Equals(".resource", StringComparison.OrdinalIgnoreCase))
                {
                    result.Kind = ProjectFileKind.ResourceFile;
                }
                return result;
            }

            var headerSize = (int)Math.Min(UnityHeaderProbe.DefaultProbeBufferSize, fileSize);
            var header = ArrayPool<byte>.Shared.Rent(headerSize);
            try
            {
                using var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    BufferSize = Math.Max(4096, headerSize),
                    Options = FileOptions.None
                });
                int read = XxHash64.ReadUpTo(stream, header, headerSize);
                var span = header.AsSpan(0, read);

                // Zero-seek content hash reusing the already-read 4 KiB header window
                // (zero extra seeks / zero extra reads per file during folder scanning).
                result.ContentSampleHash = XxHash64.ComputeHeadSampleHash(fileSize, span);

                if (fileSize < 4)
                {
                    ReadOnlySpan<char> tinyExt = Path.GetExtension(path.AsSpan());
                    if (tinyExt.Equals(".resS", StringComparison.OrdinalIgnoreCase)
                        || tinyExt.Equals(".resource", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Kind = ProjectFileKind.ResourceFile;
                    }
                    return result;
                }

                if (UnityHeaderProbe.TryParseUnityBundleHeader(span, 0, fileSize, out var sig, out var ver, out var unityVer, out _))
                {
                    result.Kind = ProjectFileKind.UnityBundle;
                    result.BundleSignature = sig;
                    result.BundleVersion = ver;
                    result.BundleUnityVersion = unityVer;
                    return result;
                }

                if (UnityHeaderProbe.IsSerializedFileHeader(span, fileSize))
                {
                    result.Kind = ProjectFileKind.SerializedFile;
                    return result;
                }

                // Check active decryption pipeline (Block512 catalog, declarative profiles, offset skip, repeating XOR, local plugins)
                // and barrier detection reusing the already-read header span without re-reading the file prefix.
                var transformed = DecryptionHelper.CheckAndDecryptStream(stream, path, span, 0, fileSize, out var providerId, out var barrier);
                if (transformed != null && !ReferenceEquals(transformed, stream))
                {
                    try
                    {
                        if (transformed.Position != 0)
                        {
                            transformed.Position = 0;
                        }
                        int decProbeLen = (int)Math.Min(headerSize, transformed.Length);
                        int decRead = 0;
                        while (decRead < decProbeLen)
                        {
                            int n = transformed.Read(header, decRead, decProbeLen - decRead);
                            if (n <= 0) break;
                            decRead += n;
                        }

                        var decSpan = header.AsSpan(0, decRead);
                        if (UnityHeaderProbe.TryParseUnityBundleHeader(decSpan, 0, transformed.Length, out sig, out ver, out unityVer, out _))
                        {
                            result.Kind = ProjectFileKind.UnityBundle;
                            result.BundleSignature = sig;
                            result.BundleVersion = ver;
                            result.BundleUnityVersion = unityVer;
                            result.AppliedDecryptionProvider = providerId;
                            return result;
                        }

                        if (UnityHeaderProbe.IsSerializedFileHeader(decSpan, transformed.Length))
                        {
                            result.Kind = ProjectFileKind.SerializedFile;
                            result.AppliedDecryptionProvider = providerId;
                            return result;
                        }
                    }
                    finally
                    {
                        transformed.Dispose();
                    }
                }
                else if (barrier.HasValue)
                {
                    result.Kind = ProjectFileKind.Encrypted;
                    result.EncryptionBarrier = barrier.Value;
                    return result;
                }
                else if (read >= 26 && UnityHeaderProbe.MatchesAt(span, 0, DecryptionHelper.EncryptionMagicBytes))
                {
                    // Unresolved Block512 container header when catalog could not resolve a token
                    var prefixHex = UnityHeaderProbe.FormatHexPrefix(span, 16);
                    var candidates = UnityHeaderProbe.AnalyzeEncryptionCandidates(span, fileSize, path, "Block512MissingCatalog");
                    result.Kind = ProjectFileKind.Encrypted;
                    result.EncryptionBarrier = new StreamEncryptionBarrier(
                        providerId: "Block512MissingCatalog",
                        filePath: path,
                        reason: $"Custom chained ChaCha12/8/4 512B-block stream XOR ('Encryption' 26B header) detected without a matching catalog (prefix: {prefixHex}), so the decryption token could not be derived.",
                        confidence: 0.98,
                        headerPrefixHex: prefixHex,
                        candidateAlgorithms: candidates);
                    return result;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(header);
            }

            ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
            if (extension.Equals(".resS", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".resource", StringComparison.OrdinalIgnoreCase))
            {
                result.Kind = ProjectFileKind.ResourceFile;
            }

            return result;
        }

        #endregion

        #region Addressables group inference

        private static string? InferAddressablesGroup(string filePath)
        {
            if (!AddressablesPlatformSegment.IsMatch(filePath))
                return null;

            var fileName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(fileName))
                return null;

            var match = AddressablesHashRegex.Match(fileName);
            if (!match.Success)
                return null;

            var group = match.Groups["group"];
            if (group.Success && group.Length > 0)
                return group.Value;

            // Pure hash - use parent directory name as a group hint
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var dirName = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(dirName)
                    && !AddressablesPlatformSegment.IsMatch(dirName))
                {
                    return dirName;
                }
            }

            return null;
        }

        #endregion
    }
}

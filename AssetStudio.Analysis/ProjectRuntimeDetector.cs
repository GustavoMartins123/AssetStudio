using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio.Analysis;

public sealed class ProjectRuntimeDetector
{
    public const uint Il2CppMetadataSanity = 0xFAB11BAF;
    public const int MinExpectedMetadataVersion = 16;
    public const int MaxExpectedMetadataVersion = 100;
    private const string SignatureSchemaVersion = "project-analysis-sig-v3";
    private const int MaxVfsBarrierExamples = 4;

    private static readonly string[] GameAssemblyNames =
    {
        "GameAssembly.dll",
        "libil2cpp.so",
        "GameAssembly.so",
        "GameAssembly.dylib"
    };

    private static readonly string[] Il2CppDumperFileNames =
    {
        "script.json",
        "dump.cs",
        "il2cpp.h"
    };

    public static string ComputeProjectHash(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return "empty";
        }

        var normalized = NormalizeFullPathForKey(projectRoot);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexStringLower(bytes, 0, 16);
    }

    public static bool TryReadIl2CppMetadataVersion(string metadataPath, out int version, out string? warning)
    {
        version = 0;
        warning = null;

        if (string.IsNullOrWhiteSpace(metadataPath) || !File.Exists(metadataPath))
        {
            warning = "global-metadata.dat file does not exist.";
            return false;
        }

        try
        {
            using var stream = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[8];
            var totalRead = 0;
            while (totalRead < header.Length)
            {
                var read = stream.Read(header.Slice(totalRead));
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead < 8)
            {
                warning = $"global-metadata.dat is truncated ({totalRead} bytes).";
                return false;
            }

            var sanity = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));
            if (sanity != Il2CppMetadataSanity)
            {
                warning = $"global-metadata.dat magic mismatch (expected 0x{Il2CppMetadataSanity:X8}, got 0x{sanity:X8}); metadata may be encrypted or obfuscated.";
                return false;
            }

            var rawVersion = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
            if (rawVersion < MinExpectedMetadataVersion || rawVersion > MaxExpectedMetadataVersion)
            {
                var lengthHint = rawVersion == stream.Length ? " (matches file length)" : string.Empty;
                warning = $"global-metadata.dat has magic 0x{Il2CppMetadataSanity:X8} but anomalous metadata version {rawVersion}{lengthHint} outside expected range {MinExpectedMetadataVersion}..{MaxExpectedMetadataVersion}; metadata appears obfuscated or encrypted.";
                return false;
            }

            version = rawVersion;
            return true;
        }
        catch (Exception ex)
        {
            warning = $"Failed to inspect global-metadata.dat header: {ex.Message}";
            return false;
        }
    }

    public ProjectRuntimeDetectionResult Detect(
        string projectRoot,
        IEnumerable<string>? additionalArtifactDirectories = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("Project root must not be empty.", nameof(projectRoot));
        }

        var fullRoot = Path.GetFullPath(projectRoot);
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Project root directory was not found: {fullRoot}");
        }

        var result = new ProjectRuntimeDetectionResult
        {
            ProjectRoot = fullRoot,
            ProjectHash = ComputeProjectHash(fullRoot)
        };

        var signatureFiles = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var (dataDirectories, catalogs) = DiscoverProjectFiles(fullRoot, cancellationToken);
        var playerDirectories = dataDirectories.Where(static dir =>
            File.Exists(Path.Combine(dir, "globalgamemanagers")) || File.Exists(Path.Combine(dir, "data.unity3d"))).ToList();
        if (playerDirectories.Count > 1)
        {
            DetectPlayers(result, playerDirectories, signatureFiles, cancellationToken);
        }
        else
        {
            DetectRuntime(fullRoot, playerDirectories.Count == 1 ? playerDirectories : dataDirectories,
                signatureFiles, result, cancellationToken);
            if (playerDirectories.Count == 1)
            {
                var player = ReadPlayerPipeline(playerDirectories[0], signatureFiles, result);
                result.PlayerPipelines.Add(player);
                result.RenderPipelineDescriptor = player.Descriptor;
                result.RenderPipeline = player.RenderPipeline;
            }
            else
            {
                result.RenderPipeline = "Unknown";
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        result.AddressablesCatalogPaths.AddRange(catalogs);
        result.HasAddressables = catalogs.Count > 0;
        foreach (var catalog in catalogs)
        {
            signatureFiles.Add(catalog);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var dumperArtifacts = DetectIl2CppDumperArtifacts(fullRoot, dataDirectories, additionalArtifactDirectories, cancellationToken);
        result.Il2CppDumperArtifactPaths.AddRange(dumperArtifacts);
        foreach (var artifact in dumperArtifacts)
        {
            signatureFiles.Add(artifact);
        }

        result.EncryptionBarriers.AddRange(DetectStreamEncryptionBarriers(fullRoot, dataDirectories, cancellationToken));

        // Compute deterministic SHA-256 signature over detected artifacts and resolved pipeline descriptor
        result.Signature = ComputeSignature(
            fullRoot,
            signatureFiles,
            caseSensitive: OperatingSystem.IsLinux(),
            pipelineResolutionSignature: string.Join("\n", result.PlayerPipelines.Select(static player =>
                player.Descriptor.ComputeResolutionSignature())));
        return result;
    }

    public static string ComputeSignature(string projectRoot, IEnumerable<string> artifactFilePaths)
    {
        return ComputeSignature(projectRoot, artifactFilePaths, caseSensitive: OperatingSystem.IsLinux());
    }

    internal static string ComputeSignature(string projectRoot, IEnumerable<string> artifactFilePaths, bool caseSensitive)
    {
        return ComputeSignature(projectRoot, artifactFilePaths, caseSensitive, pipelineResolutionSignature: null);
    }

    internal static string ComputeSignature(
        string projectRoot,
        IEnumerable<string> artifactFilePaths,
        bool caseSensitive,
        string? pipelineResolutionSignature)
    {
        var fullRoot = Path.GetFullPath(projectRoot);
        var entries = new List<(string Key, long Length, long LastWriteTicks)>();

        foreach (var rawPath in artifactFilePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            try
            {
                var fullPath = Path.GetFullPath(rawPath);
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                var info = new FileInfo(fullPath);
                var relative = Path.GetRelativePath(fullRoot, fullPath);
                var normalizedKey = relative.Replace('\\', '/');
                if (!caseSensitive)
                {
                    normalizedKey = normalizedKey.ToLowerInvariant();
                }
                entries.Add((normalizedKey, info.Length, info.LastWriteTimeUtc.Ticks));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: rawPath);
                Logger.Warning(
                    $"[{classified.Code}] Skipped unreadable artifact '{rawPath}' while computing project signature: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendUtf8(hasher, SignatureSchemaVersion);
        AppendUtf8(hasher, "\n");

        foreach (var entry in entries)
        {
            AppendUtf8(hasher, entry.Key);
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, entry.Length.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, entry.LastWriteTicks.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "\n");
        }

        if (!string.IsNullOrWhiteSpace(pipelineResolutionSignature))
        {
            AppendUtf8(hasher, "pipeline|");
            AppendUtf8(hasher, pipelineResolutionSignature);
            AppendUtf8(hasher, "\n");
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static void DetectRuntime(
        string fullRoot,
        IReadOnlyList<string> dataDirectories,
        HashSet<string> signatureFiles,
        ProjectRuntimeDetectionResult result,
        CancellationToken cancellationToken,
        bool sharedParent = false)
    {
        var metadataPath = DetectGlobalMetadata(fullRoot, dataDirectories);
        var gameAssembly = DetectGameAssembly(fullRoot, dataDirectories, includeParent: !sharedParent || metadataPath != null);
        if (!string.IsNullOrEmpty(gameAssembly))
        {
            result.HasGameAssembly = true;
            result.GameAssemblyPath = gameAssembly;
            signatureFiles.Add(gameAssembly);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrEmpty(metadataPath))
        {
            result.HasGlobalMetadata = true;
            result.GlobalMetadataPath = metadataPath;
            signatureFiles.Add(metadataPath);

            if (TryReadIl2CppMetadataVersion(metadataPath, out var metadataVersion, out var metadataWarning))
            {
                result.Il2CppMetadataVersion = metadataVersion;
            }
            else
            {
                result.Il2CppMetadataObfuscated = true;
                result.Il2CppMetadataAnomalyReason = metadataWarning;
            }

            if (!string.IsNullOrWhiteSpace(metadataWarning))
            {
                result.Warnings.Add(metadataWarning);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        var managedDlls = DetectManagedAssemblies(fullRoot, dataDirectories, out var backupManagedDir, result.Warnings);
        result.ManagedAssemblyCount = managedDlls.Count;
        result.HasManagedAssemblies = managedDlls.Count > 0;
        result.HasBackupManagedAssemblies = !string.IsNullOrEmpty(backupManagedDir) && managedDlls.Count > 0;
        result.BackupManagedDirectory = backupManagedDir ?? string.Empty;
        foreach (var dll in managedDlls)
        {
            signatureFiles.Add(dll);
        }

        if (result.HasGameAssembly || result.HasGlobalMetadata)
        {
            result.ScriptingBackend = UnityScriptingBackend.Il2Cpp;
        }
        else if (result.HasManagedAssemblies)
        {
            result.ScriptingBackend = UnityScriptingBackend.Mono;
        }
        else
        {
            result.ScriptingBackend = UnityScriptingBackend.Unknown;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var (unityVersion, versionSourceFile) = DetectUnityVersion(fullRoot, dataDirectories);
        result.UnityVersion = unityVersion;
        if (!string.IsNullOrEmpty(versionSourceFile))
        {
            signatureFiles.Add(versionSourceFile);
        }
    }

    private static PlayerPipelineInfo ReadPlayerPipeline(
        string directory, HashSet<string> signatureFiles, ProjectRuntimeDetectionResult runtime)
    {
        var descriptor = PlayerRenderPipelineProbe.ReadDescriptor(directory, signatureFiles, runtime.Warnings);
        return new PlayerPipelineInfo
        {
            DataDirectory = directory,
            Descriptor = descriptor,
            UnityVersion = runtime.UnityVersion,
            ScriptingBackend = runtime.ScriptingBackend,
            ManagedAssemblyCount = runtime.ManagedAssemblyCount,
            HasBackupManagedAssemblies = runtime.HasBackupManagedAssemblies,
            Il2CppMetadataVersion = runtime.Il2CppMetadataVersion,
            Il2CppMetadataObfuscated = runtime.Il2CppMetadataObfuscated
        };
    }

    private static void DetectPlayers(
        ProjectRuntimeDetectionResult result,
        IReadOnlyList<string> directories,
        HashSet<string> signatureFiles,
        CancellationToken cancellationToken)
    {
        var probes = new (PlayerPipelineInfo Player, ProjectRuntimeDetectionResult Runtime, HashSet<string> Files)[directories.Count];
        var volume = StorageVolumeProfiler.GetProfileForPath(result.ProjectRoot);
        var sharedParents = directories.GroupBy(static dir => Path.GetDirectoryName(dir) ?? string.Empty, signatureFiles.Comparer)
            .Where(static group => group.Count() > 1).Select(static group => group.Key).ToHashSet(signatureFiles.Comparer);
        GlobalWorkloadCoordinator.Default.RunParallelFor(
            0, directories.Count,
            new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Background,
                VolumeKey: Path.GetPathRoot(result.ProjectRoot), Source: "ProjectRuntimeDetector.Players"),
            index =>
            {
                var dir = directories[index];
                var files = new HashSet<string>(signatureFiles.Comparer);
                var runtime = new ProjectRuntimeDetectionResult { ProjectRoot = dir };
                try
                {
                    DetectRuntime(dir, [dir], files, runtime, cancellationToken, sharedParents.Contains(Path.GetDirectoryName(dir) ?? string.Empty));
                    var player = ReadPlayerPipeline(dir, files, runtime);
                    probes[index] = (player, runtime, files);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: dir);
                    string message = $"[{classified.Code}] Could not inspect this Unity project. {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                    runtime.Warnings.Add(message);
                    probes[index] = (new PlayerPipelineInfo
                    {
                        DataDirectory = dir,
                        Descriptor = new RenderPipelineDescriptor { Diagnostics = [message] }
                    }, runtime, files);
                }
            },
            maxDegreeOfParallelism: volume.MaxConcurrentReads,
            cancellationToken: cancellationToken);

        foreach (var (player, runtime, files) in probes)
        {
            result.PlayerPipelines.Add(player);
            result.ManagedAssemblyCount += player.ManagedAssemblyCount;
            result.HasManagedAssemblies |= runtime.HasManagedAssemblies;
            result.HasBackupManagedAssemblies |= runtime.HasBackupManagedAssemblies;
            signatureFiles.UnionWith(files);
            foreach (string warning in runtime.Warnings)
                result.Warnings.Add($"{Path.GetRelativePath(result.ProjectRoot, player.DataDirectory)}: {warning}");
        }

        // Only expose metadata that is common to the whole folder. Individual graphics,
        // assemblies and metadata must never be selected from different players.
        var first = probes[0].Player;
        if (probes.All(p => p.Player.UnityVersion == first.UnityVersion))
            result.UnityVersion = first.UnityVersion;
        if (probes.All(p => p.Player.ScriptingBackend == first.ScriptingBackend))
            result.ScriptingBackend = first.ScriptingBackend;
    }

    private static void AppendUtf8(IncrementalHash hasher, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        hasher.AppendData(bytes);
    }

    private static string? DetectGameAssembly(string fullRoot, IReadOnlyList<string> dataDirectories, bool includeParent)
    {
        var probeDirectories = new List<string>
        {
            fullRoot,
            Path.Combine(fullRoot, "lib", "arm64-v8a"),
            Path.Combine(fullRoot, "lib", "armeabi-v7a"),
            Path.Combine(fullRoot, "lib", "x86_64"),
            Path.Combine(fullRoot, "lib", "x86"),
            Path.Combine(fullRoot, "Contents", "Frameworks")
        };

        foreach (var dataDir in dataDirectories)
        {
            probeDirectories.Add(dataDir);
            probeDirectories.Add(Path.Combine(dataDir, "Native"));
            var parentDir = Path.GetDirectoryName(dataDir);
            if (includeParent && !string.IsNullOrEmpty(parentDir))
            {
                probeDirectories.Add(parentDir);
            }
        }

        foreach (var dir in probeDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var fileName in GameAssemblyNames)
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string? DetectGlobalMetadata(string fullRoot, IReadOnlyList<string> dataDirectories)
    {
        var candidates = new List<string>();
        foreach (var dataDir in dataDirectories)
        {
            candidates.Add(Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat"));
            candidates.Add(Path.Combine(dataDir, "Managed", "Metadata", "global-metadata.dat"));
            candidates.Add(Path.Combine(dataDir, "Metadata", "global-metadata.dat"));
        }

        candidates.Add(Path.Combine(fullRoot, "il2cpp_data", "Metadata", "global-metadata.dat"));
        candidates.Add(Path.Combine(fullRoot, "Managed", "Metadata", "global-metadata.dat"));
        candidates.Add(Path.Combine(fullRoot, "global-metadata.dat"));

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public const string UnityBackupFolderSuffix = "_BackUpThisFolder_ButDontShipItWithYourGame";

    public static List<string> DiscoverBackupManagedDirectories(string? projectRoot) =>
        DiscoverBackupManagedDirectoriesCore(projectRoot, warnings: null);

    private static List<string> DiscoverBackupManagedDirectoriesCore(string? projectRoot, List<string>? warnings)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
        {
            return results;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(projectRoot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: projectRoot);
            var msg = $"[{classified.Code}] Invalid project root '{projectRoot}' while probing backup Managed directories: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
            warnings?.Add(msg);
            Logger.Warning(msg);
            return results;
        }

        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        void ProbeContainerRoot(string rootDir)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            {
                return;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(rootDir, "*" + UnityBackupFolderSuffix, SearchOption.TopDirectoryOnly)
                    .OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var managedDir = Path.Combine(dir, "Managed");
                    if (Directory.Exists(managedDir) && seen.Add(managedDir))
                    {
                        results.Add(managedDir);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: rootDir);
                var msg = $"[{classified.Code}] Failed to enumerate backup Managed directories in '{rootDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                warnings?.Add(msg);
                Logger.Warning(msg);
            }
        }

        ProbeContainerRoot(fullRoot);

        var leafName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (leafName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullRoot));
            if (parent != null)
            {
                var managed = Path.Combine(parent, leafName[..^"_Data".Length] + UnityBackupFolderSuffix, "Managed");
                if (Directory.Exists(managed) && seen.Add(managed))
                    results.Add(managed);
            }
            return results;
        }
        if (string.Equals(leafName, "Data", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(fullRoot);
            if (!string.IsNullOrEmpty(parent))
            {
                ProbeContainerRoot(parent);
            }
        }

        if (results.Count == 0)
        {
            try
            {
                foreach (var childDir in Directory.EnumerateDirectories(fullRoot, "*", SearchOption.TopDirectoryOnly)
                    .OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
                {
                    ProbeContainerRoot(childDir);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullRoot);
                var msg = $"[{classified.Code}] Failed to enumerate nested backup Managed directories under '{fullRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                warnings?.Add(msg);
                Logger.Warning(msg);
            }
        }

        return results;
    }

    private static List<string> DetectManagedAssemblies(
        string fullRoot,
        IReadOnlyList<string> dataDirectories,
        out string? backupManagedDirectory,
        List<string>? warnings = null)
    {
        backupManagedDirectory = null;
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var managedDirs = new List<string>();
        foreach (var dataDir in dataDirectories)
        {
            managedDirs.Add(Path.Combine(dataDir, "Managed"));
        }

        if (managedDirs.Count == 0)
        {
            managedDirs.Add(Path.Combine(fullRoot, "Managed"));
        }

        void CollectDllsFromDirectories(IEnumerable<string> directories)
        {
            foreach (var managedDir in directories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(managedDir))
                {
                    continue;
                }

                try
                {
                    foreach (var dll in Directory.EnumerateFiles(managedDir, "*.dll", SearchOption.TopDirectoryOnly)
                        .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        if (seen.Add(dll))
                        {
                            results.Add(dll);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: managedDir);
                    var msg = $"[{classified.Code}] Failed to enumerate managed DLLs in '{managedDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                    warnings?.Add(msg);
                    Logger.Warning(msg);
                }
            }
        }

        CollectDllsFromDirectories(managedDirs);

        // Fallback for IL2CPP builds that shipped Unity's *_BackUpThisFolder_ButDontShipItWithYourGame/Managed folder
        // containing full-IL C# assemblies.
        if (results.Count == 0)
        {
            var backupDirs = DiscoverBackupManagedDirectoriesCore(fullRoot, warnings);
            if (backupDirs.Count > 0)
            {
                CollectDllsFromDirectories(backupDirs);
                if (results.Count > 0)
                {
                    backupManagedDirectory = backupDirs[0];
                }
            }
        }

        return results;
    }

    private static (string Version, string? SourcePath) DetectUnityVersion(string fullRoot, IReadOnlyList<string> dataDirectories)
    {
        var headerCandidates = new List<string>();
        foreach (var dataDir in dataDirectories)
        {
            headerCandidates.Add(Path.Combine(dataDir, "globalgamemanagers"));
            headerCandidates.Add(Path.Combine(dataDir, "globalgamemanagers.assets"));
            headerCandidates.Add(Path.Combine(dataDir, "data.unity3d"));
            headerCandidates.Add(Path.Combine(dataDir, "mainData"));
            headerCandidates.Add(Path.Combine(dataDir, "level0"));
            headerCandidates.Add(Path.Combine(dataDir, "sharedassets0.assets"));
        }

        headerCandidates.Add(Path.Combine(fullRoot, "globalgamemanagers"));
        headerCandidates.Add(Path.Combine(fullRoot, "data.unity3d"));
        headerCandidates.Add(Path.Combine(fullRoot, "mainData"));

        foreach (var candidate in headerCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            var version = TryReadUnityVersionFromAssetHeader(candidate);
            if (!string.IsNullOrEmpty(version))
            {
                return (version, candidate);
            }
        }

        var unityPlayerProbeDirs = new List<string> { fullRoot };
        foreach (var dataDir in dataDirectories)
        {
            var parentDir = Path.GetDirectoryName(dataDir);
            if (!string.IsNullOrEmpty(parentDir))
            {
                unityPlayerProbeDirs.Add(parentDir);
            }
        }

        foreach (var probeDir in unityPlayerProbeDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var unityPlayerDll = Path.Combine(probeDir, "UnityPlayer.dll");
            if (File.Exists(unityPlayerDll))
            {
                var version = TryReadUnityVersionFromFileVersionInfo(unityPlayerDll);
                if (!string.IsNullOrEmpty(version))
                {
                    return (version, unityPlayerDll);
                }
            }
        }

        return (string.Empty, null);
    }

    internal static string? TryReadUnityVersionFromAssetHeader(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> buffer = stackalloc byte[256];
            var read = stream.Read(buffer);
            if (read < 24)
            {
                return null;
            }

            var data = buffer.Slice(0, read);

            // Check UnityFS / UnityWeb / UnityRaw container header (e.g., data.unity3d)
            if (StartsWithAscii(data, "UnityFS\0")
                || StartsWithAscii(data, "UnityWeb\0")
                || StartsWithAscii(data, "UnityRaw\0"))
            {
                var offset = data.IndexOf((byte)0) + 1;
                if (offset + 4 >= data.Length)
                {
                    return null;
                }

                offset += 4; // uint32 format version
                var playerVersion = ReadNullTerminatedAscii(data, ref offset);
                var engineRevision = ReadNullTerminatedAscii(data, ref offset);

                if (LooksLikeConcreteUnityVersion(engineRevision))
                {
                    return engineRevision;
                }

                if (LooksLikeConcreteUnityVersion(playerVersion))
                {
                    return playerVersion;
                }

                return null;
            }

            // Check SerializedFile header (e.g., globalgamemanagers, mainData, level0)
            var formatVersion = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            if (formatVersion < 7 || formatVersion > 64)
            {
                return null;
            }

            var versionOffset = formatVersion >= 22 ? 48 : (formatVersion >= 9 ? 20 : 16);
            if (versionOffset >= data.Length)
            {
                return null;
            }

            var offsetCopy = versionOffset;
            var unityVersion = ReadNullTerminatedAscii(data, ref offsetCopy);
            return LooksLikeConcreteUnityVersion(unityVersion) ? unityVersion : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadUnityVersionFromFileVersionInfo(string dllPath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(dllPath);
            var product = info.ProductVersion;
            if (!string.IsNullOrWhiteSpace(product))
            {
                var underscoreIdx = product.IndexOf('_');
                var token = (underscoreIdx > 0 ? product.Substring(0, underscoreIdx) : product).Trim();
                if (LooksLikeConcreteUnityVersion(token))
                {
                    return token;
                }
            }

            if (info.FileMajorPart >= 4)
            {
                var numeric = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
                if (LooksLikeConcreteUnityVersion(numeric))
                {
                    return numeric;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static (List<string> DataDirectories, List<string> Catalogs) DiscoverProjectFiles(
        string fullRoot,
        CancellationToken cancellationToken)
    {
        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var catalogs = new ConcurrentDictionary<string, byte>(pathComparer);
        var dataDirectories = new ConcurrentBag<string>();
        string root = Path.TrimEndingDirectorySeparator(fullRoot);
        var visitedDirectories = new ConcurrentDictionary<string, byte>(pathComparer);
        var profile = StorageVolumeProfiler.GetProfileForPath(fullRoot);
        var volumeKey = Path.GetPathRoot(fullRoot);
        var enumerationOptions = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        void WalkTree(string startPath, string startRealPath, ConcurrentBag<string> links)
        {
            var level = new List<(string Path, string RealPath)> { (startPath, startRealPath) };
            while (level.Count > 0)
            {
                var nextLevel = new ConcurrentBag<(string Path, string RealPath)>();
                GlobalWorkloadCoordinator.Default.RunParallelFor(
                    0,
                    level.Count,
                    new WorkloadDescriptor(
                        WorkloadKind.IoBound,
                        WorkloadPriority.Background,
                        VolumeKey: volumeKey,
                        Source: "ProjectRuntimeDetector.CatalogScan"),
                    index =>
                    {
                        var directory = level[index];
                        if (!visitedDirectories.TryAdd(directory.RealPath, 0))
                        {
                            return;
                        }

                        string dir = Path.TrimEndingDirectorySeparator(directory.Path);
                        var name = Path.GetFileName(dir.AsSpan());
                        if (name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
                            || name.Equals("Data", StringComparison.OrdinalIgnoreCase)
                            || (pathComparer.Equals(root, dir)
                                && (File.Exists(Path.Combine(dir, "globalgamemanagers"))
                                    || File.Exists(Path.Combine(dir, "data.unity3d")))))
                            dataDirectories.Add(dir);

                        try
                        {
                            var entries = new FileSystemEnumerable<(string FullPath, string Name, bool IsDirectory, bool IsLink)>(
                                directory.Path,
                                static (ref FileSystemEntry entry) => (
                                    entry.ToFullPath(),
                                    entry.FileName.ToString(),
                                    entry.IsDirectory,
                                    (entry.Attributes & FileAttributes.ReparsePoint) != 0),
                                enumerationOptions)
                            {
                                ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                                    entry.IsDirectory || entry.FileName.StartsWith("catalog", StringComparison.OrdinalIgnoreCase)
                            };

                            foreach (var entry in entries)
                            {
                                if (!entry.IsDirectory)
                                {
                                    if (IsAddressablesCatalogFileName(entry.Name))
                                    {
                                        catalogs.TryAdd(entry.FullPath, 0);
                                    }
                                }
                                else if (entry.IsLink)
                                {
                                    links.Add(entry.FullPath);
                                }
                                else
                                {
                                    nextLevel.Add((entry.FullPath, Path.Combine(directory.RealPath, entry.Name)));
                                }
                            }
                        }
                        catch
                        {
                        }
                    },
                    maxDegreeOfParallelism: profile.MaxConcurrentReads,
                    cancellationToken: cancellationToken);

                level = nextLevel.ToList();
            }
        }

        var pending = new List<string> { fullRoot };
        while (pending.Count > 0)
        {
            pending.Sort(pathComparer);
            var links = new ConcurrentBag<string>();
            foreach (var start in pending)
            {
                WalkTree(start, ResolveRealDirectoryPath(start), links);
            }

            pending = links.ToList();
        }

        var players = dataDirectories.ToList();
        players.Sort(pathComparer);
        var result = catalogs.Keys.ToList();
        result.Sort(pathComparer);
        return (players, result);
    }

    private static string ResolveRealDirectoryPath(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return fullPath;
        }

        var realPath = root;
        var parts = fullPath.Substring(root.Length).Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            realPath = Path.Combine(realPath, part);
            try
            {
                var target = new DirectoryInfo(realPath).ResolveLinkTarget(returnFinalTarget: true);
                if (target != null)
                {
                    realPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
                }
            }
            catch
            {
            }
        }

        return Path.TrimEndingDirectorySeparator(realPath);
    }

    private static bool IsAddressablesCatalogFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var ext = Path.GetExtension(fileName);
        if (!string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        return string.Equals(stem, "catalog", StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith("catalog_", StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith("catalog-", StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith("catalog.", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> DetectIl2CppDumperArtifacts(
        string fullRoot,
        IReadOnlyList<string> dataDirectories,
        IEnumerable<string>? additionalDirectories,
        CancellationToken cancellationToken)
    {
        var probeDirectories = new List<string>
        {
            fullRoot,
            Path.Combine(fullRoot, "Il2CppDumper"),
            Path.Combine(fullRoot, "il2cpp_dump"),
            Path.Combine(fullRoot, "dump"),
            Path.Combine(fullRoot, "DummyDll")
        };

        foreach (var dataDir in dataDirectories)
        {
            probeDirectories.Add(dataDir);
            probeDirectories.Add(Path.Combine(dataDir, "il2cpp_data"));
            probeDirectories.Add(Path.Combine(dataDir, "DummyDll"));
        }

        if (additionalDirectories != null)
        {
            foreach (var dir in additionalDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    probeDirectories.Add(dir);
                }
            }
        }

        var artifacts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in probeDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var artifactName in Il2CppDumperFileNames)
            {
                var candidate = Path.Combine(dir, artifactName);
                if (File.Exists(candidate) && seen.Add(candidate))
                {
                    artifacts.Add(candidate);
                }
            }
        }

        artifacts.Sort(StringComparer.OrdinalIgnoreCase);
        return artifacts;
    }

    private static List<StreamEncryptionBarrier> DetectStreamEncryptionBarriers(
        string fullRoot,
        IReadOnlyList<string> dataDirectories,
        CancellationToken cancellationToken)
    {
        var barriers = new List<StreamEncryptionBarrier>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] coreFiles =
        {
            "globalgamemanagers",
            "globalgamemanagers.assets",
            "level0",
            "resources.assets",
            "sharedassets0.assets"
        };

        var searchDirs = dataDirectories.Count > 0 ? dataDirectories : new[] { fullRoot };
        foreach (var dir in searchDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var name in coreFiles)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)
                    && seenFiles.Add(candidate)
                    && DecryptionHelper.InspectFileBarrier(candidate, out var barrier))
                {
                    barriers.Add(barrier);
                }
            }

            string[] vfsRoots =
            {
                Path.Combine(dir, "StreamingAssets", "VFS"),
                Path.Combine(dir, "Persistent", "VFS")
            };
            foreach (var vfsRoot in vfsRoots)
            {
                if (!Directory.Exists(vfsRoot))
                {
                    continue;
                }

                var vfsFiles = new List<string>();
                foreach (var file in Directory.EnumerateFiles(vfsRoot, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if ((string.Equals(ext, ".blc", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ext, ".chk", StringComparison.OrdinalIgnoreCase))
                        && seenFiles.Add(file))
                    {
                        vfsFiles.Add(file);
                    }
                }

                var vfsBarriers = new ConcurrentBag<StreamEncryptionBarrier>();
                if (vfsFiles.Count > 0)
                {
                    var vfsProfile = StorageVolumeProfiler.GetProfileForPath(vfsRoot);
                    var vfsVolumeKey = Path.GetPathRoot(vfsRoot);
                    GlobalWorkloadCoordinator.Default.RunParallelFor(
                        0,
                        vfsFiles.Count,
                        new WorkloadDescriptor(
                            WorkloadKind.IoBound,
                            WorkloadPriority.Background,
                            VolumeKey: vfsVolumeKey,
                            Source: "ProjectRuntimeDetector.VfsBarrierScan"),
                        index =>
                        {
                            if (DecryptionHelper.InspectFileBarrier(vfsFiles[index], out var vfsBarrier))
                            {
                                vfsBarriers.Add(vfsBarrier);
                            }
                        },
                        maxDegreeOfParallelism: vfsProfile.MaxConcurrentReads,
                        cancellationToken: cancellationToken);
                }
                barriers.AddRange(EncryptionBarrierSamples.Select(vfsBarriers, MaxVfsBarrierExamples, EncryptionBarrierSamples.PlatformPathComparer));
            }
        }

        return barriers;
    }

    private static bool StartsWithAscii(ReadOnlySpan<byte> data, string ascii)
    {
        if (data.Length < ascii.Length)
        {
            return false;
        }

        for (var i = 0; i < ascii.Length; i++)
        {
            if (data[i] != (byte)ascii[i])
            {
                return false;
            }
        }

        return true;
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset < 0 || offset >= data.Length)
        {
            return string.Empty;
        }

        var start = offset;
        var maxEnd = Math.Min(data.Length, start + 64);
        while (offset < maxEnd && data[offset] != 0)
        {
            offset++;
        }

        var length = offset - start;
        if (offset < data.Length && data[offset] == 0)
        {
            offset++;
        }

        if (length <= 0)
        {
            return string.Empty;
        }

        return Encoding.ASCII.GetString(data.Slice(start, length));
    }

    private static bool LooksLikeConcreteUnityVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 3 || value.Length > 40)
        {
            return false;
        }

        if (!char.IsDigit(value[0]))
        {
            return false;
        }

        var dotCount = 0;
        var hasWildcard = false;
        foreach (var c in value)
        {
            if (c == '.')
            {
                dotCount++;
            }
            else if (c == 'x' || c == 'X')
            {
                hasWildcard = true;
            }
            else if (!char.IsLetterOrDigit(c) && c != '-' && c != '_')
            {
                return false;
            }
        }

        return dotCount >= 2 && !hasWildcard;
    }

    private static string NormalizeFullPathForKey(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 && full.Length > 0)
        {
            trimmed = full.Substring(0, 1);
        }

        return OperatingSystem.IsLinux() ? trimmed : trimmed.ToLowerInvariant();
    }
}

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Editing;

public enum ModPatchFileOperation
{
    Override,
    Add
}

public enum ModPatchOperationKind
{
    BinaryFileReplacement = 0,
    StructuredAssetEdit = 1
}

public sealed record ModPatchStructuredEditTarget(
    string? TargetSerializedFileName,
    long TargetPathId,
    int? TargetClassId = null,
    string? FieldPath = null,
    string? StructuredEditKind = null,
    string? ExpectedOriginalObjectSha256 = null,
    string? ExpectedNewObjectSha256 = null);

public sealed record ModPatchPackageDependency(
    string PackageId,
    string? MinVersion = null,
    string? MaxVersion = null,
    bool Optional = false);

public sealed record ModPatchTargetCompatibility(
    string? MinUnityVersion = null,
    string? MaxUnityVersion = null,
    IReadOnlyList<string>? ExactUnityVersions = null,
    IReadOnlyList<string>? RequiredTargetFiles = null,
    IReadOnlyList<ModPatchPackageDependency>? PackageDependencies = null,
    IReadOnlyList<string>? IncompatiblePackageIds = null);

public sealed record ModPatchMetadata(
    string Id,
    string Name,
    string Version,
    string? Author = null,
    string? Description = null,
    ModPatchTargetCompatibility? TargetCompatibility = null);

public sealed record ModPatchStagedFile(
    string RelativePath,
    string PatchedSourceFilePath,
    string? AssetSummary = null,
    bool IsCatalogUpdate = false,
    ModPatchOperationKind OperationKind = ModPatchOperationKind.BinaryFileReplacement,
    string? TargetSerializedFileName = null,
    long? TargetPathId = null,
    int? TargetClassId = null,
    string? FieldPath = null,
    string? StructuredEditKind = null,
    string? ExpectedOriginalObjectSha256 = null,
    string? ExpectedNewObjectSha256 = null,
    IReadOnlyList<ModPatchStructuredEditTarget>? StructuredEdits = null);

public sealed record ModPatchFileEntry(
    string RelativePath,
    ModPatchFileOperation Operation,
    string PatchedSha256,
    long PatchedSize,
    string? OriginalSha256 = null,
    long? OriginalSize = null,
    string? AssetSummary = null,
    bool IsCatalogUpdate = false,
    ModPatchOperationKind OperationKind = ModPatchOperationKind.BinaryFileReplacement,
    string? TargetSerializedFileName = null,
    long? TargetPathId = null,
    int? TargetClassId = null,
    string? FieldPath = null,
    string? StructuredEditKind = null,
    string? ExpectedOriginalObjectSha256 = null,
    string? ExpectedNewObjectSha256 = null,
    IReadOnlyList<ModPatchStructuredEditTarget>? StructuredEdits = null)
{
    [JsonIgnore]
    public string? ExpectedOriginalSha256 => OriginalSha256;

    /// <summary>
    /// Returns all structured edit targets described by this entry, or an empty list for binary replacements.
    /// </summary>
    public IReadOnlyList<ModPatchStructuredEditTarget> GetEffectiveStructuredEdits()
    {
        if (OperationKind != ModPatchOperationKind.StructuredAssetEdit)
        {
            return Array.Empty<ModPatchStructuredEditTarget>();
        }

        if (StructuredEdits != null && StructuredEdits.Count > 0)
        {
            return StructuredEdits;
        }

        if (TargetPathId.HasValue)
        {
            return new[]
            {
                new ModPatchStructuredEditTarget(
                    TargetSerializedFileName: TargetSerializedFileName,
                    TargetPathId: TargetPathId.Value,
                    TargetClassId: TargetClassId,
                    FieldPath: FieldPath,
                    StructuredEditKind: StructuredEditKind,
                    ExpectedOriginalObjectSha256: ExpectedOriginalObjectSha256,
                    ExpectedNewObjectSha256: ExpectedNewObjectSha256)
            };
        }

        return Array.Empty<ModPatchStructuredEditTarget>();
    }
}

public sealed record ModPatchManifest(
    int SchemaVersion,
    string Id,
    string Name,
    string Version,
    string? Author,
    string? Description,
    DateTimeOffset CreatedUtc,
    string? TargetRootName,
    IReadOnlyList<ModPatchFileEntry> Entries,
    ModPatchTargetCompatibility? TargetCompatibility = null);

public sealed record ModPatchSafetyLimits(
    int MaxEntryCount = 4096,
    long MaxSingleEntryUncompressedBytes = 512L * 1024 * 1024,
    long MaxTotalUncompressedBytes = 2L * 1024 * 1024 * 1024,
    double MaxCompressionRatio = 100.0,
    int MaxNestedArchiveDepth = 0,
    bool AllowExecutableArtifacts = false,
    long MinBytesForCompressionRatioCheck = 4096,
    long MaxManifestBytes = 16L * 1024 * 1024)
{
    public static ModPatchSafetyLimits Default { get; } = new();

    public void Validate()
    {
        if (MaxEntryCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEntryCount), "MaxEntryCount must be positive.");
        }
        if (MaxSingleEntryUncompressedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSingleEntryUncompressedBytes), "MaxSingleEntryUncompressedBytes must be positive.");
        }
        if (MaxTotalUncompressedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTotalUncompressedBytes), "MaxTotalUncompressedBytes must be positive.");
        }
        if (double.IsNaN(MaxCompressionRatio) || double.IsInfinity(MaxCompressionRatio) || MaxCompressionRatio < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxCompressionRatio), "MaxCompressionRatio must be a finite number >= 1.0.");
        }
        if (MaxNestedArchiveDepth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxNestedArchiveDepth), "MaxNestedArchiveDepth cannot be negative.");
        }
        if (MinBytesForCompressionRatioCheck < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinBytesForCompressionRatioCheck), "MinBytesForCompressionRatioCheck cannot be negative.");
        }
        if (MaxManifestBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxManifestBytes), "MaxManifestBytes must be positive.");
        }
    }
}

public enum ModPatchSafetySeverity
{
    Warning,
    Error
}

public enum ModPatchSafetyIssueKind
{
    UnsafePath,
    SymlinkDetected,
    EntryCountExceeded,
    SingleEntrySizeExceeded,
    TotalUncompressedSizeExceeded,
    CompressionRatioExceeded,
    NestedArchiveDepthExceeded,
    UninspectableNestedArchive,
    ExecutableOrScriptArtifactDetected,
    ManifestMissingOrInvalid,
    DuplicateArchiveEntry,
    CorruptArchiveOrHeaderMismatch
}

public sealed record ModPatchSafetyIssue(
    ModPatchSafetyIssueKind Kind,
    ModPatchSafetySeverity Severity,
    string? EntryPath,
    string Message);

public sealed record ModPatchSafetyReport(
    string PackagePath,
    bool IsArchive,
    bool IsSafe,
    int InspectedEntryCount,
    long TotalCompressedBytes,
    long TotalUncompressedBytes,
    double MaxObservedCompressionRatio,
    int MaxObservedNestedArchiveDepth,
    IReadOnlyList<ModPatchSafetyIssue> Issues)
{
    public bool HasExecutableArtifacts =>
        Issues.Any(static i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected);

    public bool HasErrors =>
        Issues.Any(static i => i.Severity == ModPatchSafetySeverity.Error);
}

/// <summary>
/// Creates, inspects, and validates schema-versioned non-destructive mod patch packages
/// (.asmod ZIP archives or unpacked patch directories) without modifying the target directory
/// or executing any code embedded in packages.
/// </summary>
public static class ModPatchPackage
{
    public const int MinimumSupportedSchemaVersion = 1;
    public const int CurrentSchemaVersion = 2;
    public const string ManifestFileName = "mod-manifest.json";
    public const string FilesDirectoryName = "files";
    public const string DefaultPackageExtension = ".asmod";

    private const int HeaderProbeLength = 1024;
    private const int MaxPeHeaderOffset = 65536;
    private const int StreamingBufferSize = 65536;
    private const int TarBlockSize = 512;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static readonly HashSet<string> ExecutableOrScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".com", ".scr", ".pif", ".msi", ".msp", ".cpl", ".sys", ".drv", ".ocx",
        ".so", ".dylib", ".elf",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1",
        ".sh", ".bash", ".zsh", ".csh", ".ksh", ".command", ".scpt", ".applescript",
        ".vbs", ".vbe", ".js", ".mjs", ".cjs", ".jse", ".wsf", ".wsh", ".hta",
        ".py", ".pyc", ".pyo", ".pyw",
        ".rb", ".pl", ".php", ".lnk", ".reg", ".jar", ".class"
    };

    private static readonly HashSet<string> ZipArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".asmod", ".jar", ".nupkg", ".apk", ".ipa"
    };

    private static readonly HashSet<string> GzipArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gz", ".tgz", ".unitypackage"
    };

    private static readonly HashSet<string> TarArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tar"
    };

    private static readonly HashSet<string> OpaqueArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bz2", ".xz", ".7z", ".rar", ".lz", ".lz4", ".zst"
    };

    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Creates a self-contained mod patch package (.asmod ZIP archive or unpacked directory) from staged
    /// patched files inspected against <paramref name="targetGameRoot"/>. Never modifies <paramref name="targetGameRoot"/>
    /// and fails if <paramref name="outputPath"/> already exists.
    /// </summary>
    public static ModPatchManifest CreatePackage(
        string targetGameRoot,
        IReadOnlyList<ModPatchStagedFile> stagedFiles,
        ModPatchMetadata metadata,
        string outputPath,
        bool asZipArchive = true)
    {
        if (string.IsNullOrWhiteSpace(targetGameRoot))
        {
            throw new ArgumentException("Target game root directory is required.", nameof(targetGameRoot));
        }
        ArgumentNullException.ThrowIfNull(stagedFiles);
        if (stagedFiles.Count == 0)
        {
            throw new ArgumentException("At least one staged file is required to create a mod patch package.", nameof(stagedFiles));
        }
        ValidateMetadata(metadata);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output package path is required.", nameof(outputPath));
        }

        string fullTargetRoot = Path.GetFullPath(targetGameRoot);
        if (!Directory.Exists(fullTargetRoot))
        {
            throw new DirectoryNotFoundException($"Target game root directory not found: '{fullTargetRoot}'.");
        }

        string fullOutputPath = Path.GetFullPath(outputPath);
        if (File.Exists(fullOutputPath) || Directory.Exists(fullOutputPath))
        {
            throw new IOException($"Output package path already exists: '{fullOutputPath}'.");
        }

        ModPatchTargetCompatibility? normalizedCompat = NormalizeAndValidateTargetCompatibility(
            metadata.TargetCompatibility,
            allowInvalidPaths: false);

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<(ModPatchFileEntry Entry, string FullSourcePath)>(stagedFiles.Count);

        foreach (var staged in stagedFiles)
        {
            if (staged == null)
            {
                throw new ArgumentException("Staged file entry cannot be null.", nameof(stagedFiles));
            }

            string normalizedRelative = NormalizeAndValidateRelativePath(staged.RelativePath);
            if (!seenPaths.Add(normalizedRelative))
            {
                throw new InvalidDataException($"Duplicate staged relative path '{normalizedRelative}'.");
            }

            if (string.IsNullOrWhiteSpace(staged.PatchedSourceFilePath))
            {
                throw new ArgumentException($"Patched source file path is required for '{normalizedRelative}'.", nameof(stagedFiles));
            }

            string fullSourcePath = Path.GetFullPath(staged.PatchedSourceFilePath);
            if (!File.Exists(fullSourcePath))
            {
                throw new FileNotFoundException($"Patched source file not found: '{fullSourcePath}'.", fullSourcePath);
            }

            var (patchedSha256, patchedSize) = ComputeFileSha256AndSize(fullSourcePath);
            string targetFilePath = ResolvePathUnderRoot(fullTargetRoot, normalizedRelative);

            ModPatchFileOperation operation;
            string? originalSha256 = null;
            long? originalSize = null;

            if (File.Exists(targetFilePath))
            {
                operation = ModPatchFileOperation.Override;
                var (origSha, origSize) = ComputeFileSha256AndSize(targetFilePath);
                originalSha256 = origSha;
                originalSize = origSize;
            }
            else
            {
                operation = ModPatchFileOperation.Add;
            }

            string? summary = string.IsNullOrWhiteSpace(staged.AssetSummary) ? null : staged.AssetSummary.Trim();
            IReadOnlyList<ModPatchStructuredEditTarget>? normalizedEdits = NormalizeStructuredEditList(staged.StructuredEdits);

            var entry = new ModPatchFileEntry(
                RelativePath: normalizedRelative,
                Operation: operation,
                PatchedSha256: patchedSha256,
                PatchedSize: patchedSize,
                OriginalSha256: originalSha256,
                OriginalSize: originalSize,
                AssetSummary: summary,
                IsCatalogUpdate: staged.IsCatalogUpdate,
                OperationKind: staged.OperationKind,
                TargetSerializedFileName: TrimOrNull(staged.TargetSerializedFileName),
                TargetPathId: staged.TargetPathId,
                TargetClassId: staged.TargetClassId,
                FieldPath: TrimOrNull(staged.FieldPath),
                StructuredEditKind: TrimOrNull(staged.StructuredEditKind),
                ExpectedOriginalObjectSha256: TrimOrNull(staged.ExpectedOriginalObjectSha256),
                ExpectedNewObjectSha256: TrimOrNull(staged.ExpectedNewObjectSha256),
                StructuredEdits: normalizedEdits);

            ValidateStructuredEntryMetadata(entry);
            prepared.Add((entry, fullSourcePath));
        }

        prepared.Sort((a, b) => StringComparer.Ordinal.Compare(a.Entry.RelativePath, b.Entry.RelativePath));

        string trimmedRoot = fullTargetRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? targetRootName = Path.GetFileName(trimmedRoot);
        if (string.IsNullOrWhiteSpace(targetRootName))
        {
            targetRootName = null;
        }

        var manifest = new ModPatchManifest(
            SchemaVersion: CurrentSchemaVersion,
            Id: metadata.Id.Trim(),
            Name: metadata.Name.Trim(),
            Version: metadata.Version.Trim(),
            Author: string.IsNullOrWhiteSpace(metadata.Author) ? null : metadata.Author.Trim(),
            Description: string.IsNullOrWhiteSpace(metadata.Description) ? null : metadata.Description.Trim(),
            CreatedUtc: DateTimeOffset.UtcNow,
            TargetRootName: targetRootName,
            Entries: prepared.Select(static p => p.Entry).ToArray(),
            TargetCompatibility: normalizedCompat);

        string? parentDir = Path.GetDirectoryName(fullOutputPath);
        if (string.IsNullOrEmpty(parentDir))
        {
            throw new ArgumentException($"Invalid output package path: '{fullOutputPath}'.", nameof(outputPath));
        }

        Directory.CreateDirectory(parentDir);

        if (asZipArchive)
        {
            WriteZipPackageAtomic(manifest, prepared, parentDir, fullOutputPath);
        }
        else
        {
            WriteDirectoryPackageAtomic(manifest, prepared, parentDir, fullOutputPath);
        }

        return manifest;
    }

    /// <summary>
    /// Compares <paramref name="originalRootDir"/> and <paramref name="modifiedRootDir"/> by file size and SHA-256,
    /// packaging only changed (Override) and newly added (Add) files. Throws if no changes are detected.
    /// </summary>
    public static ModPatchManifest CreatePackageFromDirectoryDiff(
        string originalRootDir,
        string modifiedRootDir,
        ModPatchMetadata metadata,
        string outputPath,
        bool asZipArchive = true)
    {
        if (string.IsNullOrWhiteSpace(originalRootDir))
        {
            throw new ArgumentException("Original root directory is required.", nameof(originalRootDir));
        }
        if (string.IsNullOrWhiteSpace(modifiedRootDir))
        {
            throw new ArgumentException("Modified root directory is required.", nameof(modifiedRootDir));
        }

        string fullOriginalRoot = Path.GetFullPath(originalRootDir);
        string fullModifiedRoot = Path.GetFullPath(modifiedRootDir);

        if (!Directory.Exists(fullOriginalRoot))
        {
            throw new DirectoryNotFoundException($"Original root directory not found: '{fullOriginalRoot}'.");
        }
        if (!Directory.Exists(fullModifiedRoot))
        {
            throw new DirectoryNotFoundException($"Modified root directory not found: '{fullModifiedRoot}'.");
        }

        var stagedFiles = new List<ModPatchStagedFile>();
        var modifiedFiles = Directory.EnumerateFiles(fullModifiedRoot, "*", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal);

        foreach (string modifiedFilePath in modifiedFiles)
        {
            SafePathValidator.ValidateNoSymlinkEscape(fullModifiedRoot, modifiedFilePath);
            string relativeRaw = Path.GetRelativePath(fullModifiedRoot, modifiedFilePath);
            string normalizedRelative = NormalizeAndValidateRelativePath(relativeRaw);
            string originalFilePath = ResolvePathUnderRoot(fullOriginalRoot, normalizedRelative);

            bool include;
            if (!File.Exists(originalFilePath))
            {
                include = true;
            }
            else
            {
                long originalLen = new FileInfo(originalFilePath).Length;
                long modifiedLen = new FileInfo(modifiedFilePath).Length;
                if (originalLen != modifiedLen)
                {
                    include = true;
                }
                else
                {
                    string origSha = ComputeFileSha256AndSize(originalFilePath).Sha256;
                    string modSha = ComputeFileSha256AndSize(modifiedFilePath).Sha256;
                    include = !string.Equals(origSha, modSha, StringComparison.Ordinal);
                }
            }

            if (include)
            {
                stagedFiles.Add(new ModPatchStagedFile(
                    RelativePath: normalizedRelative,
                    PatchedSourceFilePath: modifiedFilePath,
                    AssetSummary: null,
                    IsCatalogUpdate: IsAddressablesCatalogFile(normalizedRelative)));
            }
        }

        if (stagedFiles.Count == 0)
        {
            throw new InvalidOperationException("No changed or newly added files were found between the original and modified directories.");
        }

        return CreatePackage(fullOriginalRoot, stagedFiles, metadata, outputPath, asZipArchive);
    }

    /// <summary>
    /// Performs a read-only, non-executing security and structural inspection of a mod patch package
    /// (.asmod/.zip archive or unpacked patch directory) BEFORE extracting any payload to disk.
    /// Enforces path safety, symlink blocking, entry count caps, raw streamed decompressed size and
    /// compression ratio limits (bypassing ZIP header truncation and checking unconditional CRC-32),
    /// nested archive depth/format caps, and executable/script artifact policy checks.
    /// </summary>
    public static ModPatchSafetyReport InspectPackageSafety(
        string packagePath,
        ModPatchSafetyLimits? limits = null)
    {
        using var session = OpenInspectedPackageSession(packagePath, limits, verifyManifestPayloadHashes: false);
        return session.SafetyReport;
    }

    /// <summary>
    /// Reads and validates a mod patch manifest from either a .asmod/.zip archive or an unpacked patch directory.
    /// Validates schema version, path safety, hash format, and archive/directory payload entry completeness.
    /// </summary>
    public static ModPatchManifest ReadManifest(string packagePath)
    {
        return ReadManifestCore(packagePath, allowInvalidEntryPaths: false, ModPatchSafetyLimits.Default.MaxManifestBytes);
    }

    /// <summary>
    /// Reads and validates a mod patch manifest using the specified safety limits.
    /// </summary>
    public static ModPatchManifest ReadManifest(string packagePath, ModPatchSafetyLimits? safetyLimits)
    {
        ModPatchSafetyLimits effectiveLimits = safetyLimits ?? ModPatchSafetyLimits.Default;
        effectiveLimits.Validate();
        return ReadManifestCore(packagePath, allowInvalidEntryPaths: false, effectiveLimits.MaxManifestBytes);
    }

    /// <summary>
    /// Opens a single-pass inspected package session holding an already-verified archive handle (or directory path),
    /// eliminating redundant multi-pass decompression and TOCTOU file swaps between inspection, simulation, and apply.
    /// </summary>
    internal static InspectedPackageSession OpenInspectedPackageSession(
        string packagePath,
        ModPatchSafetyLimits? limits,
        bool verifyManifestPayloadHashes)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            throw new ArgumentException("Package path is required.", nameof(packagePath));
        }

        ModPatchSafetyLimits effectiveLimits = limits ?? ModPatchSafetyLimits.Default;
        effectiveLimits.Validate();

        string fullPackagePath = Path.GetFullPath(packagePath);
        if (Directory.Exists(fullPackagePath))
        {
            return InspectDirectoryPackageSession(fullPackagePath, effectiveLimits, verifyManifestPayloadHashes);
        }

        if (File.Exists(fullPackagePath))
        {
            return InspectZipPackageSession(fullPackagePath, effectiveLimits, verifyManifestPayloadHashes);
        }

        throw new FileNotFoundException($"Mod patch package not found: '{fullPackagePath}'.", fullPackagePath);
    }

    internal static ModPatchManifest ReadManifestCore(
        string packagePath,
        bool allowInvalidEntryPaths,
        long maxManifestBytes = 16L * 1024 * 1024)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            throw new ArgumentException("Package path is required.", nameof(packagePath));
        }

        string fullPackagePath = Path.GetFullPath(packagePath);
        if (Directory.Exists(fullPackagePath))
        {
            return ReadManifestFromDirectory(fullPackagePath, allowInvalidEntryPaths, maxManifestBytes);
        }

        if (File.Exists(fullPackagePath))
        {
            return ReadManifestFromZip(fullPackagePath, allowInvalidEntryPaths, maxManifestBytes);
        }

        throw new FileNotFoundException($"Mod patch package not found: '{fullPackagePath}'.", fullPackagePath);
    }

    internal static bool TryNormalizeRelativePath(string? rawPath, out string normalized, out string? error)
    {
        return SafePathValidator.TryNormalizeRelativePath(rawPath, out normalized, out error);
    }

    internal static string NormalizeAndValidateRelativePath(string? rawPath)
    {
        return SafePathValidator.NormalizeRelativePath(rawPath);
    }

    internal static string ResolvePathUnderRoot(string rootDirectory, string relativePath)
    {
        return SafePathValidator.ResolveSafeOutputPath(rootDirectory, relativePath, validateNoSymlinkEscape: true);
    }

    internal static bool IsValidLowercaseSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool isHexLower = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHexLower)
            {
                return false;
            }
        }

        return true;
    }

    internal static (string Sha256, long Size) ComputeFileSha256AndSize(string filePath)
    {
        using var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ComputeStreamSha256AndSize(stream);
    }

    internal static (string Sha256, long Size) ComputeStreamSha256AndSize(Stream stream, long maxBytes = long.MaxValue)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Stream exceeded maximum allowed size of {maxBytes} bytes.");
            }
            sha.AppendData(buffer, 0, read);
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }

    internal static byte[] ReadStreamBounded(Stream stream, long maxBytes, string contextName)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[Math.Min(StreamingBufferSize, (int)Math.Min(maxBytes, StreamingBufferSize))];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"'{contextName}' exceeded maximum allowed size of {maxBytes} bytes.");
            }
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    internal static void WriteNewFileAtomic(string outputPath, byte[] bytes)
    {
        string parent = Path.GetDirectoryName(outputPath)
            ?? throw new ArgumentException($"Invalid output path: '{outputPath}'.", nameof(outputPath));
        Directory.CreateDirectory(parent);

        string tempPath = Path.Combine(parent, $".asmod-tmp-{Path.GetRandomFileName()}");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, outputPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    internal static void CopyFileToNewPathFlushed(string sourcePath, string destinationPath)
    {
        string parent = Path.GetDirectoryName(destinationPath)
            ?? throw new ArgumentException($"Invalid destination path: '{destinationPath}'.", nameof(destinationPath));
        Directory.CreateDirectory(parent);

        using var src = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
        dst.Flush(flushToDisk: true);
    }

    internal static bool IsExecutableOrScriptPath(string? entryPath, out string? matchedExtension)
    {
        matchedExtension = null;
        if (string.IsNullOrWhiteSpace(entryPath))
        {
            return false;
        }

        string normalized = entryPath.Replace('\\', '/');
        int lastSlash = normalized.LastIndexOf('/');
        string fileName = lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
        string trimmed = fileName.TrimEnd(' ', '\t', '.');
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (IsVersionedSharedObjectName(trimmed, out string? soSuffix))
        {
            matchedExtension = soSuffix;
            return true;
        }

        int dotIndex = trimmed.LastIndexOf('.');
        if (dotIndex < 0 || dotIndex == trimmed.Length - 1)
        {
            return false;
        }

        string ext = trimmed.Substring(dotIndex);
        if (ExecutableOrScriptExtensions.Contains(ext))
        {
            matchedExtension = ext.ToLowerInvariant();
            return true;
        }

        return false;
    }

    private static bool IsVersionedSharedObjectName(string trimmedFileName, out string? matchedSuffix)
    {
        matchedSuffix = null;
        int searchStart = 0;
        while (searchStart < trimmedFileName.Length)
        {
            int idx = trimmedFileName.IndexOf(".so.", searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            ReadOnlySpan<char> tail = trimmedFileName.AsSpan(idx + 4);
            if (tail.Length > 0 && IsNumericVersionTail(tail))
            {
                matchedSuffix = trimmedFileName.Substring(idx).ToLowerInvariant();
                return true;
            }

            searchStart = idx + 1;
        }

        return false;
    }

    private static bool IsNumericVersionTail(ReadOnlySpan<char> tail)
    {
        bool seenDigit = false;
        bool lastWasDot = true;
        for (int i = 0; i < tail.Length; i++)
        {
            char c = tail[i];
            if (c >= '0' && c <= '9')
            {
                seenDigit = true;
                lastWasDot = false;
            }
            else if (c == '.' && !lastWasDot)
            {
                lastWasDot = true;
            }
            else
            {
                return false;
            }
        }

        return seenDigit && !lastWasDot;
    }

    private static bool HasExecutableStemBeforeGzip(string? entryPath, out string? matchedExtension)
    {
        matchedExtension = null;
        if (string.IsNullOrWhiteSpace(entryPath))
        {
            return false;
        }

        string trimmed = entryPath.TrimEnd(' ', '\t', '.');
        if (trimmed.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 3)
        {
            return IsExecutableOrScriptPath(trimmed.Substring(0, trimmed.Length - 3), out matchedExtension);
        }

        return false;
    }

    internal static bool HasExecutableOrScriptMagic(ReadOnlySpan<byte> header, out string? detectedKind)
    {
        detectedKind = null;
        if (header.Length >= 64 && header[0] == (byte)'M' && header[1] == (byte)'Z')
        {
            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(0x3C, 4));
            if (peOffset >= 64 && peOffset <= header.Length - 4
                && header[peOffset] == (byte)'P'
                && header[peOffset + 1] == (byte)'E'
                && header[peOffset + 2] == 0
                && header[peOffset + 3] == 0)
            {
                detectedKind = "Windows PE executable/library";
                return true;
            }
        }

        if (header.Length >= 4
            && header[0] == 0x7F
            && header[1] == (byte)'E'
            && header[2] == (byte)'L'
            && header[3] == (byte)'F')
        {
            detectedKind = "ELF native binary";
            return true;
        }

        if (header.Length >= 4)
        {
            uint magicBe = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
            if (magicBe is 0xFEEDFACEu or 0xCEFAEDFEu or 0xFEEDFACFu or 0xCFFAEDFEu or 0xCAFEBABEu)
            {
                detectedKind = magicBe == 0xCAFEBABEu ? "Mach-O universal binary or Java class" : "Mach-O native binary";
                return true;
            }
        }

        if (header.Length >= 3 && header[0] == (byte)'#' && header[1] == (byte)'!')
        {
            int idx = 2;
            while (idx < header.Length && (header[idx] == (byte)' ' || header[idx] == (byte)'\t'))
            {
                idx++;
            }

            if (idx < header.Length && header[idx] == (byte)'/')
            {
                detectedKind = "Unix shebang script";
                return true;
            }
        }

        return false;
    }

    private enum NestedArchiveFormat
    {
        None,
        Zip,
        Gzip,
        Tar,
        OpaqueUnsupported
    }

    private static NestedArchiveFormat ClassifyNestedArchive(string? entryPath, ReadOnlySpan<byte> header)
    {
        if (HasZipMagic(header))
        {
            return NestedArchiveFormat.Zip;
        }
        if (HasGzipMagic(header))
        {
            return NestedArchiveFormat.Gzip;
        }
        if (HasOpaqueArchiveMagic(header))
        {
            return NestedArchiveFormat.OpaqueUnsupported;
        }
        if (IsTarHeaderBlock(header))
        {
            return NestedArchiveFormat.Tar;
        }

        string? ext = ExtractNormalizedExtension(entryPath);
        if (ext == null)
        {
            return NestedArchiveFormat.None;
        }

        if (ZipArchiveExtensions.Contains(ext))
        {
            return NestedArchiveFormat.Zip;
        }
        if (GzipArchiveExtensions.Contains(ext))
        {
            return NestedArchiveFormat.Gzip;
        }
        if (TarArchiveExtensions.Contains(ext))
        {
            return NestedArchiveFormat.Tar;
        }
        if (OpaqueArchiveExtensions.Contains(ext))
        {
            return NestedArchiveFormat.OpaqueUnsupported;
        }

        return NestedArchiveFormat.None;
    }

    private static bool HasZipMagic(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
        {
            return false;
        }

        return header[0] == (byte)'P' && header[1] == (byte)'K'
            && ((header[2] == 0x03 && header[3] == 0x04)
                || (header[2] == 0x05 && header[3] == 0x06)
                || (header[2] == 0x07 && header[3] == 0x08));
    }

    private static bool HasGzipMagic(ReadOnlySpan<byte> header)
    {
        return header.Length >= 2 && header[0] == 0x1F && header[1] == 0x8B;
    }

    private static bool HasOpaqueArchiveMagic(ReadOnlySpan<byte> header)
    {
        // 7z: 37 7A BC AF 27 1C
        if (header.Length >= 6
            && header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC
            && header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C)
        {
            return true;
        }

        // RAR4/RAR5: 52 61 72 21 1A 07
        if (header.Length >= 6
            && header[0] == 0x52 && header[1] == 0x61 && header[2] == 0x72
            && header[3] == 0x21 && header[4] == 0x1A && header[5] == 0x07)
        {
            return true;
        }

        // BZip2: 'B','Z','h',['1'..'9']
        if (header.Length >= 4
            && header[0] == (byte)'B' && header[1] == (byte)'Z' && header[2] == (byte)'h'
            && header[3] >= (byte)'1' && header[3] <= (byte)'9')
        {
            return true;
        }

        // XZ: FD 37 7A 58 5A 00
        if (header.Length >= 6
            && header[0] == 0xFD && header[1] == 0x37 && header[2] == 0x7A
            && header[3] == 0x58 && header[4] == 0x5A && header[5] == 0x00)
        {
            return true;
        }

        return false;
    }

    private static bool IsTarHeaderBlock(ReadOnlySpan<byte> header)
    {
        if (header.Length < TarBlockSize)
        {
            return false;
        }

        ReadOnlySpan<byte> block = header.Slice(0, TarBlockSize);
        if (block[0] == 0)
        {
            return false;
        }

        if (!TryParseTarOctal(block.Slice(148, 8), out long declaredChecksum))
        {
            return false;
        }

        long unsignedSum = 0;
        long signedSum = 0;
        for (int i = 0; i < TarBlockSize; i++)
        {
            byte b = (i >= 148 && i < 156) ? (byte)' ' : block[i];
            unsignedSum += b;
            signedSum += (sbyte)b;
        }

        if (declaredChecksum != unsignedSum && declaredChecksum != signedSum)
        {
            return false;
        }

        bool hasUstarMagic = block[257] == (byte)'u' && block[258] == (byte)'s'
            && block[259] == (byte)'t' && block[260] == (byte)'a' && block[261] == (byte)'r';
        if (hasUstarMagic)
        {
            return true;
        }

        // Legacy v7 tar without ustar: require valid octal mode and size fields
        return TryParseTarOctal(block.Slice(100, 8), out _)
            && TryParseTarOctal(block.Slice(124, 12), out long size)
            && size >= 0;
    }

    private static bool TryParseTarOctal(ReadOnlySpan<byte> field, out long value)
    {
        value = 0;
        int i = 0;
        while (i < field.Length && (field[i] == (byte)' ' || field[i] == 0))
        {
            i++;
        }

        if (i == field.Length)
        {
            value = 0;
            return true;
        }

        // GNU base-256 extension (high bit set)
        if ((field[i] & 0x80) != 0)
        {
            long acc = field[i] & 0x7F;
            for (int j = i + 1; j < field.Length; j++)
            {
                if (acc > (long.MaxValue >> 8))
                {
                    return false;
                }
                acc = (acc << 8) | field[j];
            }
            value = acc;
            return true;
        }

        bool sawDigit = false;
        long result = 0;
        for (; i < field.Length; i++)
        {
            byte b = field[i];
            if (b == 0 || b == (byte)' ')
            {
                break;
            }
            if (b < (byte)'0' || b > (byte)'7')
            {
                return false;
            }
            if (result > (long.MaxValue >> 3))
            {
                return false;
            }
            result = (result << 3) | (uint)(b - (byte)'0');
            sawDigit = true;
        }

        value = result;
        return sawDigit;
    }

    private static string? ExtractNormalizedExtension(string? entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
        {
            return null;
        }

        string normalized = entryPath.Replace('\\', '/');
        int lastSlash = normalized.LastIndexOf('/');
        string fileName = lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
        string trimmed = fileName.TrimEnd(' ', '\t', '.');
        int dotIndex = trimmed.LastIndexOf('.');
        if (dotIndex < 0 || dotIndex == trimmed.Length - 1)
        {
            return null;
        }

        return trimmed.Substring(dotIndex);
    }

    private static bool IsZipEntryUnixSymlink(ZipArchiveEntry entry)
    {
        int unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
        return (unixMode & 0xF000) == 0xA000;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        uint[] table = Crc32Table;
        for (int i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    /// <summary>
    /// Tracks initial header bytes (up to 1024) AND dynamically verifies Windows PE <c>PE\0\0</c>
    /// signatures at any valid <c>e_lfanew</c> offset up to 64 KiB across arbitrary stream chunk boundaries.
    /// </summary>
    private sealed class StreamingMagicProbe
    {
        private readonly byte[] _header = new byte[HeaderProbeLength];
        private readonly byte[] _peSigBytes = new byte[4];
        private int _headerFilled;
        private long _totalBytes;
        private bool _peOffsetParsed;
        private int _peOffset = -1;
        private int _peSigMask;

        public ReadOnlySpan<byte> HeaderSpan => _header.AsSpan(0, _headerFilled);

        public void Feed(ReadOnlySpan<byte> chunk)
        {
            if (chunk.Length == 0)
            {
                return;
            }

            long chunkStart = _totalBytes;

            if (_headerFilled < _header.Length)
            {
                int toCopy = Math.Min(chunk.Length, _header.Length - _headerFilled);
                chunk.Slice(0, toCopy).CopyTo(_header.AsSpan(_headerFilled));
                _headerFilled += toCopy;
            }

            if (!_peOffsetParsed && _headerFilled >= 64)
            {
                _peOffsetParsed = true;
                if (_header[0] == (byte)'M' && _header[1] == (byte)'Z')
                {
                    int candidate = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(0x3C, 4));
                    if (candidate >= 64 && candidate <= MaxPeHeaderOffset)
                    {
                        _peOffset = candidate;
                        // Backfill any PE signature bytes already captured in _header
                        for (int b = 0; b < 4; b++)
                        {
                            int pos = _peOffset + b;
                            if (pos < _headerFilled)
                            {
                                _peSigBytes[b] = _header[pos];
                                _peSigMask |= (1 << b);
                            }
                        }
                    }
                }
            }

            if (_peOffset >= 0 && _peSigMask != 0x0F)
            {
                long chunkEnd = chunkStart + chunk.Length;
                for (int b = 0; b < 4; b++)
                {
                    if ((_peSigMask & (1 << b)) != 0)
                    {
                        continue;
                    }

                    long targetPos = (long)_peOffset + b;
                    if (targetPos >= chunkStart && targetPos < chunkEnd)
                    {
                        _peSigBytes[b] = chunk[(int)(targetPos - chunkStart)];
                        _peSigMask |= (1 << b);
                    }
                }
            }

            _totalBytes += chunk.Length;
        }

        public bool TryDetectExecutableOrScript(out string? detectedKind)
        {
            if (_peOffset >= 0 && _peSigMask == 0x0F
                && _peSigBytes[0] == (byte)'P'
                && _peSigBytes[1] == (byte)'E'
                && _peSigBytes[2] == 0
                && _peSigBytes[3] == 0)
            {
                detectedKind = "Windows PE executable/library";
                return true;
            }

            return HasExecutableOrScriptMagic(HeaderSpan, out detectedKind);
        }
    }

    internal readonly record struct RawZipEntryHeader(
        ushort Flags,
        ushort CompressionMethod,
        uint Crc32,
        long CompressedSize,
        long UncompressedSize,
        long LocalHeaderOffset,
        string EntryName);

    private sealed class BoundedSliceStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _startOffset;
        private readonly long _length;
        private long _position;

        public BoundedSliceStream(Stream inner, long startOffset, long length)
        {
            _inner = inner;
            _startOffset = startOffset;
            _length = length;
            _position = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long remaining = _length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toRead = (int)Math.Min(count, remaining);
            _inner.Position = _startOffset + _position;
            int read = _inner.Read(buffer, offset, toRead);
            _position += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PrependStream : Stream
    {
        private readonly byte[] _prefix;
        private int _prefixOffset;
        private readonly int _prefixLength;
        private readonly Stream _remainder;

        public PrependStream(byte[] prefix, int prefixLength, Stream remainder)
        {
            _prefix = prefix;
            _prefixLength = prefixLength;
            _remainder = remainder;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int prefixRemaining = _prefixLength - _prefixOffset;
            if (prefixRemaining > 0)
            {
                int toCopy = Math.Min(count, prefixRemaining);
                Buffer.BlockCopy(_prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return toCopy;
            }

            return _remainder.Read(buffer, offset, count);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BoundedGzipAccountingStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _compressedBytes;
        private readonly string _scopedPath;
        private readonly ModPatchSafetyLimits _limits;
        private readonly SafetyInspectionState _state;
        private long _entryUncompressed;
        public bool LimitExceeded { get; private set; }

        public BoundedGzipAccountingStream(
            Stream inner,
            long compressedBytes,
            long initialAccountedBytes,
            string scopedPath,
            ModPatchSafetyLimits limits,
            SafetyInspectionState state)
        {
            _inner = inner;
            _compressedBytes = Math.Max(1, compressedBytes);
            _entryUncompressed = initialAccountedBytes;
            _scopedPath = scopedPath;
            _limits = limits;
            _state = state;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _entryUncompressed; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (LimitExceeded)
            {
                return 0;
            }

            int read = _inner.Read(buffer, offset, count);
            if (read <= 0)
            {
                return 0;
            }

            _entryUncompressed += read;
            _state.TotalUncompressedBytes += read;

            if (_entryUncompressed > _limits.MaxSingleEntryUncompressedBytes)
            {
                LimitExceeded = true;
                _state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                    ModPatchSafetySeverity.Error,
                    _scopedPath,
                    $"Nested GZIP archive '{_scopedPath}' exceeded single-entry size limit {_limits.MaxSingleEntryUncompressedBytes} bytes."));
                return 0;
            }

            if (_state.TotalUncompressedBytes > _limits.MaxTotalUncompressedBytes)
            {
                LimitExceeded = true;
                _state.TotalSizeLimitHit = true;
                _state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                    ModPatchSafetySeverity.Error,
                    _scopedPath,
                    $"Nested GZIP archive '{_scopedPath}' exceeded total uncompressed size limit {_limits.MaxTotalUncompressedBytes} bytes."));
                return 0;
            }

            if (_entryUncompressed >= _limits.MinBytesForCompressionRatioCheck)
            {
                double ratio = (double)_entryUncompressed / _compressedBytes;
                if (ratio > _state.MaxObservedCompressionRatio)
                {
                    _state.MaxObservedCompressionRatio = ratio;
                }

                if (ratio > _limits.MaxCompressionRatio)
                {
                    LimitExceeded = true;
                    _state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CompressionRatioExceeded,
                        ModPatchSafetySeverity.Error,
                        _scopedPath,
                        $"Nested GZIP archive '{_scopedPath}' exceeded compression ratio limit {_limits.MaxCompressionRatio:F1}x (observed {ratio:F1}x)."));
                    return 0;
                }
            }

            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class InspectedPackageSession : IDisposable
    {
        private readonly FileStream? _rawZipStream;
        private readonly Dictionary<string, RawZipEntryHeader>? _rawPayloadHeaders;
        private readonly string? _filesRootDirectory;
        private readonly ModPatchSafetyLimits _limits;

        public ModPatchSafetyReport SafetyReport { get; }
        public ModPatchManifest? Manifest { get; }
        public IReadOnlyDictionary<string, (string Sha256, long Size)> VerifiedPayloadHashes { get; }

        public InspectedPackageSession(
            ModPatchSafetyReport safetyReport,
            ModPatchManifest? manifest,
            Dictionary<string, (string Sha256, long Size)> verifiedPayloadHashes,
            ModPatchSafetyLimits limits,
            FileStream? rawZipStream,
            Dictionary<string, RawZipEntryHeader>? rawPayloadHeaders,
            string? filesRootDirectory)
        {
            SafetyReport = safetyReport;
            Manifest = manifest;
            VerifiedPayloadHashes = verifiedPayloadHashes;
            _limits = limits;
            _rawZipStream = rawZipStream;
            _rawPayloadHeaders = rawPayloadHeaders;
            _filesRootDirectory = filesRootDirectory;
        }

        public void ExtractEntryToNewFile(string normalizedRelativePath, string destinationPath, long maxBytes)
        {
            if (_rawZipStream != null && _rawPayloadHeaders != null)
            {
                if (!_rawPayloadHeaders.TryGetValue(normalizedRelativePath, out var rawHeader))
                {
                    throw new InvalidDataException(
                        $"Package archive is missing payload entry '{FilesDirectoryName}/{normalizedRelativePath}'.");
                }

                if (!TryLocateZipEntryPayloadOffset(_rawZipStream, rawHeader, out long dataOffset, out string? offsetErr))
                {
                    throw new InvalidDataException(offsetErr ?? $"Failed to locate ZIP payload for '{normalizedRelativePath}'.");
                }

                using var slice = new BoundedSliceStream(_rawZipStream, dataOffset, rawHeader.CompressedSize);
                using Stream src = rawHeader.CompressionMethod switch
                {
                    0 => slice,
                    8 => new DeflateStream(slice, CompressionMode.Decompress, leaveOpen: true),
                    _ => throw new InvalidDataException($"Unsupported ZIP compression method {rawHeader.CompressionMethod} for '{normalizedRelativePath}'.")
                };

                using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                long total = 0;
                uint runningCrc = 0xFFFFFFFFu;
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes || total > rawHeader.UncompressedSize)
                    {
                        throw new InvalidDataException(
                            $"Payload extraction for '{normalizedRelativePath}' exceeded allowed size ({Math.Min(maxBytes, rawHeader.UncompressedSize)} bytes).");
                    }
                    if (total >= _limits.MinBytesForCompressionRatioCheck)
                    {
                        double ratio = rawHeader.CompressedSize <= 0
                            ? double.PositiveInfinity
                            : (double)total / rawHeader.CompressedSize;
                        if (ratio > _limits.MaxCompressionRatio)
                        {
                            throw new InvalidDataException(
                                $"Payload extraction for '{normalizedRelativePath}' exceeded maximum compression ratio {_limits.MaxCompressionRatio:F1}x.");
                        }
                    }

                    runningCrc = UpdateCrc32(runningCrc, buffer.AsSpan(0, read));
                    dst.Write(buffer, 0, read);
                }

                uint finalCrc = ~runningCrc;
                if (total != rawHeader.UncompressedSize || finalCrc != rawHeader.Crc32)
                {
                    throw new InvalidDataException(
                        $"Payload extraction header/CRC verification failed for '{normalizedRelativePath}'.");
                }

                dst.Flush(flushToDisk: true);
                return;
            }

            if (_filesRootDirectory == null)
            {
                throw new InvalidOperationException("Inspected package session has no readable payload source.");
            }

            string payloadPath = ResolvePathUnderRoot(_filesRootDirectory, normalizedRelativePath);
            long fileLen = new FileInfo(payloadPath).Length;
            if (fileLen > maxBytes)
            {
                throw new InvalidDataException($"Payload file '{normalizedRelativePath}' size {fileLen} exceeds allowed limit {maxBytes} bytes.");
            }
            CopyFileToNewPathFlushed(payloadPath, destinationPath);
        }

        public void Dispose()
        {
            _rawZipStream?.Dispose();
        }
    }

    private sealed class SafetyInspectionState
    {
        public readonly List<ModPatchSafetyIssue> Issues = new();
        public int InspectedEntryCount;
        public long TotalCompressedBytes;
        public long TotalUncompressedBytes;
        public double MaxObservedCompressionRatio;
        public int MaxObservedNestedArchiveDepth;
        public bool EntryCountLimitHit;
        public bool TotalSizeLimitHit;
    }

    private static bool TryParseRawZipCentralDirectory(
        Stream rawStream,
        out List<RawZipEntryHeader> headers,
        out string? error)
    {
        headers = new List<RawZipEntryHeader>();
        error = null;

        long fileLength = rawStream.Length;
        if (fileLength < 22)
        {
            error = "Archive is smaller than minimum ZIP EOCD size (22 bytes).";
            return false;
        }

        long searchStart = Math.Max(0, fileLength - 22 - 65535);
        int searchLen = (int)(fileLength - searchStart);
        byte[] tail = new byte[searchLen];
        rawStream.Position = searchStart;
        ReadExactlyOrThrow(rawStream, tail);

        long eocdPos = -1;
        for (int i = searchLen - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                if (i + 22 + commentLen == searchLen)
                {
                    eocdPos = searchStart + i;
                    break;
                }
            }
        }

        if (eocdPos < 0)
        {
            error = "Could not locate valid ZIP End of Central Directory record.";
            return false;
        }

        int eocdRel = (int)(eocdPos - searchStart);
        long totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdRel + 10, 2));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdRel + 12, 4));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdRel + 16, 4));

        // Handle ZIP64 EOCD Locator if present immediately before EOCD
        if (eocdPos >= 20)
        {
            byte[] locator = new byte[20];
            rawStream.Position = eocdPos - 20;
            ReadExactlyOrThrow(rawStream, locator);
            if (locator[0] == 0x50 && locator[1] == 0x4B && locator[2] == 0x06 && locator[3] == 0x07)
            {
                ulong zip64EocdOffsetU64 = BinaryPrimitives.ReadUInt64LittleEndian(locator.AsSpan(8, 8));
                if (fileLength < 56 || zip64EocdOffsetU64 > (ulong)(fileLength - 56))
                {
                    error = "ZIP64 End of Central Directory offset is out of archive bounds.";
                    return false;
                }

                byte[] z64 = new byte[56];
                rawStream.Position = (long)zip64EocdOffsetU64;
                ReadExactlyOrThrow(rawStream, z64);
                if (z64[0] != 0x50 || z64[1] != 0x4B || z64[2] != 0x06 || z64[3] != 0x06)
                {
                    error = "Invalid ZIP64 End of Central Directory signature.";
                    return false;
                }

                ulong z64Entries = BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(32, 8));
                ulong z64CdSize = BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(40, 8));
                ulong z64CdOffset = BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(48, 8));
                if (z64Entries > int.MaxValue || z64CdSize > (ulong)fileLength || z64CdOffset > (ulong)fileLength)
                {
                    error = "ZIP64 Central Directory metadata exceeds archive bounds.";
                    return false;
                }

                totalEntries = (long)z64Entries;
                cdSize = (long)z64CdSize;
                cdOffset = (long)z64CdOffset;
            }
        }

        if (cdOffset < 0 || cdSize < 0 || cdOffset > fileLength || cdSize > fileLength - cdOffset)
        {
            error = "ZIP Central Directory bounds exceed archive file size.";
            return false;
        }

        long pos = cdOffset;
        long cdEnd = cdOffset + cdSize;
        byte[] fixedHeader = new byte[46];

        for (long idx = 0; idx < totalEntries; idx++)
        {
            if (pos + 46 > cdEnd)
            {
                error = "ZIP Central Directory truncated before expected entry count.";
                return false;
            }

            rawStream.Position = pos;
            ReadExactlyOrThrow(rawStream, fixedHeader);
            if (fixedHeader[0] != 0x50 || fixedHeader[1] != 0x4B || fixedHeader[2] != 0x01 || fixedHeader[3] != 0x02)
            {
                error = $"Invalid ZIP Central Directory entry signature at offset {pos}.";
                return false;
            }

            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(8, 2));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(10, 2));
            uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(16, 4));
            uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(20, 4));
            uint uncomp32 = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(24, 4));
            ushort fnLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(28, 2));
            ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(30, 2));
            ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(32, 2));
            uint localOff32 = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(42, 4));

            long nextPos = pos + 46L + fnLen + extraLen + commentLen;
            if (nextPos > cdEnd)
            {
                error = "ZIP Central Directory variable-length fields exceed directory bounds.";
                return false;
            }

            byte[] nameBytes = fnLen > 0 ? new byte[fnLen] : Array.Empty<byte>();
            if (fnLen > 0)
            {
                ReadExactlyOrThrow(rawStream, nameBytes);
            }
            string entryName = Encoding.UTF8.GetString(nameBytes);

            long compressedSize = comp32;
            long uncompressedSize = uncomp32;
            long localHeaderOffset = localOff32;

            if (extraLen > 0)
            {
                byte[] extraBytes = new byte[extraLen];
                ReadExactlyOrThrow(rawStream, extraBytes);
                if (uncomp32 == 0xFFFFFFFFu || comp32 == 0xFFFFFFFFu || localOff32 == 0xFFFFFFFFu)
                {
                    ParseZip64ExtraField(
                        extraBytes,
                        needUncomp: uncomp32 == 0xFFFFFFFFu,
                        needComp: comp32 == 0xFFFFFFFFu,
                        needLocalOffset: localOff32 == 0xFFFFFFFFu,
                        ref uncompressedSize,
                        ref compressedSize,
                        ref localHeaderOffset);
                }
            }

            headers.Add(new RawZipEntryHeader(
                Flags: flags,
                CompressionMethod: method,
                Crc32: crc32,
                CompressedSize: compressedSize,
                UncompressedSize: uncompressedSize,
                LocalHeaderOffset: localHeaderOffset,
                EntryName: entryName));

            pos = nextPos;
        }

        return true;
    }

    private static void ParseZip64ExtraField(
        ReadOnlySpan<byte> extra,
        bool needUncomp,
        bool needComp,
        bool needLocalOffset,
        ref long uncompressedSize,
        ref long compressedSize,
        ref long localHeaderOffset)
    {
        int offset = 0;
        while (offset + 4 <= extra.Length)
        {
            ushort headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(offset, 2));
            ushort dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(offset + 2, 2));
            offset += 4;
            if (offset + dataSize > extra.Length)
            {
                break;
            }

            if (headerId == 0x0001)
            {
                int pos = offset;
                int end = offset + dataSize;
                if (needUncomp && pos + 8 <= end)
                {
                    uncompressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(pos, 8));
                    pos += 8;
                }
                if (needComp && pos + 8 <= end)
                {
                    compressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(pos, 8));
                    pos += 8;
                }
                if (needLocalOffset && pos + 8 <= end)
                {
                    localHeaderOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(pos, 8));
                }
                return;
            }

            offset += dataSize;
        }
    }

    private static bool TryLocateZipEntryPayloadOffset(
        Stream rawStream,
        RawZipEntryHeader header,
        out long dataStartOffset,
        out string? error)
    {
        dataStartOffset = 0;
        error = null;

        if (header.LocalHeaderOffset < 0 || header.LocalHeaderOffset > rawStream.Length - 30)
        {
            error = $"Local file header offset {header.LocalHeaderOffset} for '{header.EntryName}' is out of archive bounds.";
            return false;
        }

        byte[] lh = new byte[30];
        rawStream.Position = header.LocalHeaderOffset;
        ReadExactlyOrThrow(rawStream, lh);

        if (lh[0] != 0x50 || lh[1] != 0x4B || lh[2] != 0x03 || lh[3] != 0x04)
        {
            error = $"Invalid ZIP local file header signature for '{header.EntryName}'.";
            return false;
        }

        ushort localFlags = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(6, 2));
        ushort localMethod = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(8, 2));
        uint localCrc = BinaryPrimitives.ReadUInt32LittleEndian(lh.AsSpan(14, 4));
        uint localComp32 = BinaryPrimitives.ReadUInt32LittleEndian(lh.AsSpan(18, 4));
        uint localUncomp32 = BinaryPrimitives.ReadUInt32LittleEndian(lh.AsSpan(22, 4));
        ushort localFnLen = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(26, 2));
        ushort localExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(28, 2));

        if (localMethod != header.CompressionMethod)
        {
            error = $"ZIP local header compression method ({localMethod}) disagrees with central directory ({header.CompressionMethod}) for '{header.EntryName}'.";
            return false;
        }

        bool hasDataDescriptor = (localFlags & 0x0008) != 0 || (header.Flags & 0x0008) != 0;
        if (!hasDataDescriptor)
        {
            if (localCrc != header.Crc32)
            {
                error = $"ZIP local header CRC-32 (0x{localCrc:X8}) disagrees with central directory (0x{header.Crc32:X8}) for '{header.EntryName}'.";
                return false;
            }
            if (localComp32 != 0xFFFFFFFFu && localComp32 != header.CompressedSize)
            {
                error = $"ZIP local header compressed size ({localComp32}) disagrees with central directory ({header.CompressedSize}) for '{header.EntryName}'.";
                return false;
            }
            if (localUncomp32 != 0xFFFFFFFFu && localUncomp32 != header.UncompressedSize)
            {
                error = $"ZIP local header uncompressed size ({localUncomp32}) disagrees with central directory ({header.UncompressedSize}) for '{header.EntryName}'.";
                return false;
            }
        }

        long payloadStart = header.LocalHeaderOffset + 30L + localFnLen + localExtraLen;
        if (header.CompressedSize < 0
            || payloadStart < 0
            || payloadStart > rawStream.Length
            || header.CompressedSize > rawStream.Length - payloadStart)
        {
            error = $"ZIP compressed payload slice for '{header.EntryName}' exceeds archive bounds.";
            return false;
        }

        dataStartOffset = payloadStart;
        return true;
    }

    private static void ReadExactlyOrThrow(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
            {
                throw new InvalidDataException("Unexpected end of ZIP archive stream.");
            }
            offset += read;
        }
    }

    private static InspectedPackageSession InspectZipPackageSession(
        string zipPath,
        ModPatchSafetyLimits limits,
        bool verifyManifestPayloadHashes)
    {
        var state = new SafetyInspectionState();
        byte[]? manifestBytes = null;
        var rootPayloadHashes = new Dictionary<string, (string Sha256, long Size)>(StringComparer.OrdinalIgnoreCase);
        var rawPayloadHeaders = new Dictionary<string, RawZipEntryHeader>(StringComparer.OrdinalIgnoreCase);
        FileStream? heldRawStream = null;
        bool transferStreamOwnership = false;

        try
        {
            heldRawStream = File.Open(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archiveStream = File.Open(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);

            InspectZipArchiveEntries(
                archive,
                heldRawStream,
                limits,
                state,
                depth: 0,
                pathPrefix: string.Empty,
                isRootPackage: true,
                ref manifestBytes,
                rootPayloadHashes,
                rawPayloadHeaders);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            state.Issues.Add(new ModPatchSafetyIssue(
                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                ModPatchSafetySeverity.Error,
                null,
                $"Failed to read mod patch archive '{Path.GetFileName(zipPath)}': {ex.Message}"));
        }

        ModPatchManifest? parsedManifest = null;
        if (!state.EntryCountLimitHit && !state.TotalSizeLimitHit)
        {
            if (manifestBytes == null)
            {
                if (!state.Issues.Any(static i => i.Kind is ModPatchSafetyIssueKind.ManifestMissingOrInvalid or ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                        ModPatchSafetySeverity.Error,
                        ManifestFileName,
                        $"Mod patch archive is missing '{ManifestFileName}'."));
                }
            }
            else
            {
                parsedManifest = ValidateManifestDuringSafetyInspection(
                    manifestBytes,
                    rootPayloadHashes,
                    verifyManifestPayloadHashes,
                    state);
            }
        }

        bool isSafe = !state.Issues.Any(static i => i.Severity == ModPatchSafetySeverity.Error);
        var report = new ModPatchSafetyReport(
            PackagePath: zipPath,
            IsArchive: true,
            IsSafe: isSafe,
            InspectedEntryCount: state.InspectedEntryCount,
            TotalCompressedBytes: state.TotalCompressedBytes,
            TotalUncompressedBytes: state.TotalUncompressedBytes,
            MaxObservedCompressionRatio: state.MaxObservedCompressionRatio,
            MaxObservedNestedArchiveDepth: state.MaxObservedNestedArchiveDepth,
            Issues: state.Issues.AsReadOnly());

        if (isSafe && heldRawStream != null)
        {
            transferStreamOwnership = true;
            return new InspectedPackageSession(
                report,
                parsedManifest,
                rootPayloadHashes,
                limits,
                heldRawStream,
                rawPayloadHeaders,
                filesRootDirectory: null);
        }

        if (!transferStreamOwnership)
        {
            heldRawStream?.Dispose();
        }

        return new InspectedPackageSession(
            report,
            parsedManifest,
            rootPayloadHashes,
            limits,
            rawZipStream: null,
            rawPayloadHeaders: null,
            filesRootDirectory: null);
    }

    private static void InspectZipArchiveEntries(
        ZipArchive archive,
        Stream rawZipStream,
        ModPatchSafetyLimits limits,
        SafetyInspectionState state,
        int depth,
        string pathPrefix,
        bool isRootPackage,
        ref byte[]? manifestBytes,
        Dictionary<string, (string Sha256, long Size)>? rootPayloadHashes,
        Dictionary<string, RawZipEntryHeader>? rawPayloadHeaders)
    {
        if (!TryParseRawZipCentralDirectory(rawZipStream, out var rawHeaders, out string? cdError)
            || rawHeaders.Count != archive.Entries.Count)
        {
            state.Issues.Add(new ModPatchSafetyIssue(
                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                ModPatchSafetySeverity.Error,
                string.IsNullOrEmpty(pathPrefix) ? null : pathPrefix,
                cdError ?? $"ZIP central directory entry count ({rawHeaders.Count}) disagrees with archive entry count ({archive.Entries.Count})."));
            return;
        }

        var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool seenManifest = false;
        byte[] buffer = new byte[StreamingBufferSize];

        for (int entryIndex = 0; entryIndex < archive.Entries.Count; entryIndex++)
        {
            var zipEntry = archive.Entries[entryIndex];
            var rawHeader = rawHeaders[entryIndex];

            state.InspectedEntryCount++;
            if (state.InspectedEntryCount > limits.MaxEntryCount)
            {
                state.EntryCountLimitHit = true;
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.EntryCountExceeded,
                    ModPatchSafetySeverity.Error,
                    FormatScopedPath(pathPrefix, zipEntry.FullName),
                    $"Package entry count exceeded maximum allowed limit of {limits.MaxEntryCount}."));
                return;
            }

            string rawName = zipEntry.FullName;
            string scopedPath = FormatScopedPath(pathPrefix, rawName);

            if (IsZipEntryUnixSymlink(zipEntry))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.SymlinkDetected,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' is a symbolic link, which is blocked."));
                continue;
            }

            bool isBenignDir = rawName.EndsWith('/') && rawHeader.UncompressedSize == 0 && rawHeader.CompressedSize == 0;
            if (isBenignDir)
            {
                string dirCandidate = rawName.Substring(0, rawName.Length - 1);
                if (!TryNormalizeRelativePath(dirCandidate, out string normalizedDir, out string? dirErr)
                    || !string.Equals(dirCandidate, normalizedDir, StringComparison.Ordinal))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.UnsafePath,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Archive directory entry '{scopedPath}' has an unsafe path: {dirErr ?? "path is not normalized"}."));
                }
                continue;
            }

            if (!TryNormalizeRelativePath(rawName, out string normalizedEntryPath, out string? pathErr)
                || !string.Equals(rawName, normalizedEntryPath, StringComparison.Ordinal))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.UnsafePath,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' has an unsafe path: {pathErr ?? "path is not normalized"}."));
            }

            if (!seenEntries.Add(rawName))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.DuplicateArchiveEntry,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive contains duplicate entry '{scopedPath}'."));
            }

            if (IsExecutableOrScriptPath(rawName, out string? matchedExt)
                || HasExecutableStemBeforeGzip(rawName, out matchedExt))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                    limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Package contains executable or script artifact '{scopedPath}' (extension '{matchedExt}'). Automatic execution is prohibited."));
            }

            long declaredLength = rawHeader.UncompressedSize;
            long compressedLength = rawHeader.CompressedSize;
            if (compressedLength > 0)
            {
                state.TotalCompressedBytes = compressedLength > long.MaxValue - state.TotalCompressedBytes
                    ? long.MaxValue
                    : state.TotalCompressedBytes + compressedLength;
            }

            if (declaredLength < 0 || compressedLength < 0)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' declares negative size metadata."));
                continue;
            }

            if (rawHeader.CompressionMethod == 0 && compressedLength != declaredLength)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Stored ZIP entry '{scopedPath}' compressed size ({compressedLength}) differs from uncompressed size ({declaredLength})."));
                continue;
            }

            // Defend against compressed-stream size anomalies (avoid signed overflow for ZIP64 sizes near long.MaxValue)
            const long maxSafeDeclaredForPlausibleFormula = (long.MaxValue - 256) / 101 * 100;
            long maxPlausibleCompressedBytes = declaredLength > maxSafeDeclaredForPlausibleFormula
                ? long.MaxValue
                : declaredLength + (declaredLength / 100) + 256;
            if (compressedLength > maxPlausibleCompressedBytes)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' compressed size ({compressedLength} bytes) exceeds plausible bound for declared uncompressed size ({declaredLength} bytes), indicating a forged or corrupt ZIP header."));
                continue;
            }

            if (declaredLength > limits.MaxSingleEntryUncompressedBytes)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' declares {declaredLength} uncompressed bytes, exceeding limit {limits.MaxSingleEntryUncompressedBytes}."));
                continue;
            }

            if (declaredLength > limits.MaxTotalUncompressedBytes - state.TotalUncompressedBytes)
            {
                state.TotalSizeLimitHit = true;
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive total uncompressed size would exceed limit {limits.MaxTotalUncompressedBytes} bytes at '{scopedPath}'."));
                return;
            }

            if (declaredLength >= limits.MinBytesForCompressionRatioCheck)
            {
                double declaredRatio = compressedLength <= 0
                    ? double.PositiveInfinity
                    : (double)declaredLength / compressedLength;

                if (!double.IsInfinity(declaredRatio) && declaredRatio > state.MaxObservedCompressionRatio)
                {
                    state.MaxObservedCompressionRatio = declaredRatio;
                }

                if (declaredRatio > limits.MaxCompressionRatio)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CompressionRatioExceeded,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Archive entry '{scopedPath}' has declared compression ratio {(double.IsInfinity(declaredRatio) ? "infinite" : $"{declaredRatio:F1}x")}, exceeding limit {limits.MaxCompressionRatio:F1}x."));
                    continue;
                }
            }

            bool isRootManifest = isRootPackage && string.Equals(rawName, ManifestFileName, StringComparison.Ordinal);
            if (isRootManifest)
            {
                if (seenManifest)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.DuplicateArchiveEntry,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Archive contains duplicate '{ManifestFileName}' entries."));
                    continue;
                }
                seenManifest = true;

                if (declaredLength > limits.MaxManifestBytes)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Manifest '{ManifestFileName}' size {declaredLength} exceeds maximum allowed {limits.MaxManifestBytes} bytes."));
                    continue;
                }
            }

            if (!TryLocateZipEntryPayloadOffset(rawZipStream, rawHeader, out long dataStartOffset, out string? locateErr))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    locateErr ?? $"Failed to locate ZIP payload for '{scopedPath}'."));
                continue;
            }

            if (rawHeader.CompressionMethod is not (0 or 8))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' uses unsupported ZIP compression method {rawHeader.CompressionMethod}."));
                continue;
            }

            bool isRootPayload = isRootPackage
                && rawName.StartsWith(FilesDirectoryName + "/", StringComparison.Ordinal);
            string? normalizedRootPayloadRel = null;
            if (isRootPayload)
            {
                string payloadRel = rawName.Substring(FilesDirectoryName.Length + 1);
                if (TryNormalizeRelativePath(payloadRel, out string normPayload, out _)
                    && string.Equals(payloadRel, normPayload, StringComparison.Ordinal))
                {
                    normalizedRootPayloadRel = normPayload;
                }
            }

            // Stream through raw DeflateStream/slice (bypassing ZipArchiveEntry.Open length truncation!)
            // until true Deflate EOF, verifying exact declared size, limits, ratio, CRC-32, SHA-256, and magic bytes.
            long actualEntryBytes = 0;
            uint runningCrc = 0xFFFFFFFFu;
            var magicProbe = new StreamingMagicProbe();
            bool abortedEntry = false;
            bool exceededDeclaredSize = false;
            MemoryStream? captureStream = isRootManifest ? new MemoryStream() : null;
            MemoryStream? nestedBuffer = null;
            bool decidedNestedBuffering = false;
            using IncrementalHash? payloadSha = normalizedRootPayloadRel != null
                ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                : null;

            try
            {
                using var sliceStream = new BoundedSliceStream(rawZipStream, dataStartOffset, compressedLength);
                using Stream entryStream = rawHeader.CompressionMethod == 0
                    ? sliceStream
                    : new DeflateStream(sliceStream, CompressionMode.Decompress, leaveOpen: true);

                int read;
                while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    actualEntryBytes += read;
                    state.TotalUncompressedBytes += read;

                    if (isRootManifest && actualEntryBytes > limits.MaxManifestBytes)
                    {
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                            ModPatchSafetySeverity.Error,
                            scopedPath,
                            $"Manifest '{ManifestFileName}' actual decompressed size exceeded maximum allowed {limits.MaxManifestBytes} bytes."));
                        abortedEntry = true;
                        break;
                    }

                    if (actualEntryBytes > limits.MaxSingleEntryUncompressedBytes)
                    {
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                            ModPatchSafetySeverity.Error,
                            scopedPath,
                            $"Archive entry '{scopedPath}' actual decompressed size exceeded limit {limits.MaxSingleEntryUncompressedBytes} bytes."));
                        abortedEntry = true;
                        break;
                    }

                    if (state.TotalUncompressedBytes > limits.MaxTotalUncompressedBytes)
                    {
                        state.TotalSizeLimitHit = true;
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                            ModPatchSafetySeverity.Error,
                            scopedPath,
                            $"Archive actual total uncompressed size exceeded limit {limits.MaxTotalUncompressedBytes} bytes at '{scopedPath}'."));
                        abortedEntry = true;
                        break;
                    }

                    if (actualEntryBytes >= limits.MinBytesForCompressionRatioCheck)
                    {
                        double actualRatio = compressedLength <= 0
                            ? double.PositiveInfinity
                            : (double)actualEntryBytes / compressedLength;

                        if (!double.IsInfinity(actualRatio) && actualRatio > state.MaxObservedCompressionRatio)
                        {
                            state.MaxObservedCompressionRatio = actualRatio;
                        }

                        if (actualRatio > limits.MaxCompressionRatio)
                        {
                            state.Issues.Add(new ModPatchSafetyIssue(
                                ModPatchSafetyIssueKind.CompressionRatioExceeded,
                                ModPatchSafetySeverity.Error,
                                scopedPath,
                                $"Archive entry '{scopedPath}' actual compression ratio {(double.IsInfinity(actualRatio) ? "infinite" : $"{actualRatio:F1}x")} exceeded limit {limits.MaxCompressionRatio:F1}x."));
                            abortedEntry = true;
                            break;
                        }
                    }

                    if (actualEntryBytes > declaredLength)
                    {
                        exceededDeclaredSize = true;
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                            ModPatchSafetySeverity.Error,
                            scopedPath,
                            $"Archive entry '{scopedPath}' actual decompressed stream exceeded header-declared uncompressed size ({declaredLength} bytes), indicating a forged ZIP header or zip bomb."));
                        abortedEntry = true;
                        break;
                    }

                    ReadOnlySpan<byte> span = buffer.AsSpan(0, read);
                    runningCrc = UpdateCrc32(runningCrc, span);
                    magicProbe.Feed(span);
                    payloadSha?.AppendData(span);

                    if (!decidedNestedBuffering && depth < limits.MaxNestedArchiveDepth
                        && (magicProbe.HeaderSpan.Length >= TarBlockSize || actualEntryBytes == declaredLength))
                    {
                        decidedNestedBuffering = true;
                        var fmt = ClassifyNestedArchive(rawName, magicProbe.HeaderSpan);
                        if (fmt is NestedArchiveFormat.Zip or NestedArchiveFormat.Gzip or NestedArchiveFormat.Tar)
                        {
                            nestedBuffer = new MemoryStream();
                            byte[] already = magicProbe.HeaderSpan.ToArray();
                            nestedBuffer.Write(already, 0, already.Length);
                            int overlap = (int)Math.Min(read, Math.Max(0, actualEntryBytes - already.Length));
                            if (overlap > 0)
                            {
                                nestedBuffer.Write(buffer, read - overlap, overlap);
                            }
                        }
                    }
                    else if (nestedBuffer != null)
                    {
                        nestedBuffer.Write(buffer, 0, read);
                    }

                    if (captureStream != null)
                    {
                        captureStream.Write(buffer, 0, read);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Failed to decompress archive entry '{scopedPath}': {ex.Message}"));
                abortedEntry = true;
            }
            finally
            {
                if (isRootManifest && !abortedEntry && captureStream != null)
                {
                    manifestBytes = captureStream.ToArray();
                }
                captureStream?.Dispose();
            }

            if (state.TotalSizeLimitHit)
            {
                nestedBuffer?.Dispose();
                return;
            }

            if (!abortedEntry && !exceededDeclaredSize && actualEntryBytes != declaredLength)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' header declared {declaredLength} bytes, but actual decompressed stream yielded {actualEntryBytes} bytes."));
            }

            // Unconditional CRC-32 verification (for 0-byte entries both finalCrc and Crc32 are 0)
            uint finalCrc = ~runningCrc;
            if (!abortedEntry && finalCrc != rawHeader.Crc32)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Archive entry '{scopedPath}' CRC-32 mismatch (header 0x{rawHeader.Crc32:X8}, actual 0x{finalCrc:X8})."));
            }

            // Content-based executable/script detection (including streaming PE up to e_lfanew <= 64 KiB)
            if (matchedExt == null && magicProbe.TryDetectExecutableOrScript(out string? detectedKind))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                    limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Package entry '{scopedPath}' contains disguised {detectedKind} payload. Automatic execution is prohibited."));
            }

            // Nested archive classification, depth enforcement, and recursive / fail-closed inspection
            NestedArchiveFormat nestedFormat = ClassifyNestedArchive(rawName, magicProbe.HeaderSpan);
            if (nestedFormat != NestedArchiveFormat.None)
            {
                int nestedDepth = depth + 1;
                if (nestedDepth > state.MaxObservedNestedArchiveDepth)
                {
                    state.MaxObservedNestedArchiveDepth = nestedDepth;
                }

                if (nestedDepth > limits.MaxNestedArchiveDepth)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.NestedArchiveDepthExceeded,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Nested archive '{scopedPath}' at depth {nestedDepth} exceeds maximum allowed nested archive depth {limits.MaxNestedArchiveDepth}."));
                }
                else if (!abortedEntry)
                {
                    InspectNestedArchivePayload(
                        nestedFormat,
                        nestedBuffer,
                        magicProbe.HeaderSpan,
                        actualEntryBytes,
                        scopedPath,
                        limits,
                        state,
                        nestedDepth);
                }
            }

            nestedBuffer?.Dispose();

            if (state.EntryCountLimitHit || state.TotalSizeLimitHit)
            {
                return;
            }

            if (normalizedRootPayloadRel != null && payloadSha != null && !abortedEntry)
            {
                string computedSha = Convert.ToHexStringLower(payloadSha.GetHashAndReset());
                rootPayloadHashes?[normalizedRootPayloadRel] = (computedSha, actualEntryBytes);
                rawPayloadHeaders?[normalizedRootPayloadRel] = rawHeader;
            }
        }
    }

    private static void InspectNestedArchivePayload(
        NestedArchiveFormat format,
        MemoryStream? nestedBuffer,
        ReadOnlySpan<byte> fallbackSmallBytes,
        long compressedSize,
        string scopedPath,
        ModPatchSafetyLimits limits,
        SafetyInspectionState state,
        int nestedDepth)
    {
        if (format == NestedArchiveFormat.OpaqueUnsupported)
        {
            state.Issues.Add(new ModPatchSafetyIssue(
                ModPatchSafetyIssueKind.UninspectableNestedArchive,
                ModPatchSafetySeverity.Error,
                scopedPath,
                $"Nested archive '{scopedPath}' uses an opaque archive format that cannot be safely inspected recursively and is blocked."));
            return;
        }

        byte[] payloadBytes = nestedBuffer != null ? nestedBuffer.ToArray() : fallbackSmallBytes.ToArray();
        if (payloadBytes.Length == 0)
        {
            state.Issues.Add(new ModPatchSafetyIssue(
                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                ModPatchSafetySeverity.Error,
                scopedPath,
                $"Nested archive '{scopedPath}' is empty or could not be buffered for inspection."));
            return;
        }

        switch (format)
        {
            case NestedArchiveFormat.Zip:
                InspectNestedZipBytes(payloadBytes, scopedPath, limits, state, nestedDepth);
                break;

            case NestedArchiveFormat.Gzip:
                try
                {
                    using var rawMs = new MemoryStream(payloadBytes, writable: false);
                    using var gz = new GZipStream(rawMs, CompressionMode.Decompress);
                    InspectGzipStreamBounded(gz, Math.Max(1, compressedSize), scopedPath, limits, state, nestedDepth);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Nested GZIP archive '{scopedPath}' could not be inspected safely: {ex.Message}"));
                }
                break;

            case NestedArchiveFormat.Tar:
                using (var tarMs = new MemoryStream(payloadBytes, writable: false))
                {
                    InspectTarStreamBounded(tarMs, scopedPath, limits, state, nestedDepth, accountBytesToState: false);
                }
                break;
        }
    }

    private static void InspectNestedZipBytes(
        byte[] zipBytes,
        string scopedPath,
        ModPatchSafetyLimits limits,
        SafetyInspectionState state,
        int nestedDepth)
    {
        try
        {
            using var archiveMs = new MemoryStream(zipBytes, writable: false);
            using var rawMs = new MemoryStream(zipBytes, writable: false);
            using var nestedArchive = new ZipArchive(archiveMs, ZipArchiveMode.Read, leaveOpen: true);
            byte[]? ignoredManifest = null;
            InspectZipArchiveEntries(
                nestedArchive,
                rawMs,
                limits,
                state,
                depth: nestedDepth,
                pathPrefix: scopedPath,
                isRootPackage: false,
                ref ignoredManifest,
                rootPayloadHashes: null,
                rawPayloadHeaders: null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            state.Issues.Add(new ModPatchSafetyIssue(
                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                ModPatchSafetySeverity.Error,
                scopedPath,
                $"Nested archive '{scopedPath}' could not be inspected safely: {ex.Message}"));
        }
    }

    private static void InspectGzipStreamBounded(
        Stream gzipStream,
        long compressedBytes,
        string scopedPath,
        ModPatchSafetyLimits limits,
        SafetyInspectionState state,
        int currentDepth)
    {
        long denom = Math.Max(1, compressedBytes);
        byte[] firstChunk = new byte[HeaderProbeLength];
        int firstFilled = 0;

        // Read initial header chunk (up to 1024 bytes) while accounting against size & ratio limits
        while (firstFilled < firstChunk.Length)
        {
            int r = gzipStream.Read(firstChunk, firstFilled, firstChunk.Length - firstFilled);
            if (r <= 0)
            {
                break;
            }
            firstFilled += r;
            state.TotalUncompressedBytes += r;

            if (firstFilled > limits.MaxSingleEntryUncompressedBytes)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Nested GZIP archive '{scopedPath}' exceeded single-entry size limit {limits.MaxSingleEntryUncompressedBytes} bytes."));
                return;
            }
            if (state.TotalUncompressedBytes > limits.MaxTotalUncompressedBytes)
            {
                state.TotalSizeLimitHit = true;
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Nested GZIP archive '{scopedPath}' exceeded total uncompressed size limit {limits.MaxTotalUncompressedBytes} bytes."));
                return;
            }
        }

        ReadOnlySpan<byte> headSpan = firstChunk.AsSpan(0, firstFilled);

        // If decompressed GZIP wraps a TAR (e.g. .unitypackage / .tgz / .tar.gz), inspect every TAR entry!
        if (IsTarHeaderBlock(headSpan))
        {
            using var accountedRemainder = new BoundedGzipAccountingStream(gzipStream, denom, firstFilled, scopedPath, limits, state);
            using var combinedTar = new PrependStream(firstChunk, firstFilled, accountedRemainder);
            InspectTarStreamBounded(combinedTar, scopedPath, limits, state, currentDepth, accountBytesToState: false);
            return;
        }

        // Check for nested archive wrapped inside GZIP (ZIP, nested GZIP, 7z, RAR, BZip2, XZ)
        NestedArchiveFormat innerFormat = ClassifyNestedArchive(null, headSpan);
        bool captureInnerArchive = false;
        MemoryStream? innerBuffer = null;

        if (innerFormat != NestedArchiveFormat.None)
        {
            int nextDepth = currentDepth + 1;
            if (nextDepth > state.MaxObservedNestedArchiveDepth)
            {
                state.MaxObservedNestedArchiveDepth = nextDepth;
            }

            if (nextDepth > limits.MaxNestedArchiveDepth)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.NestedArchiveDepthExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Nested archive inside '{scopedPath}' at depth {nextDepth} exceeds maximum allowed nested archive depth {limits.MaxNestedArchiveDepth}."));
                return;
            }

            if (innerFormat == NestedArchiveFormat.OpaqueUnsupported)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.UninspectableNestedArchive,
                    ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Nested archive inside '{scopedPath}' uses an opaque archive format that cannot be safely inspected recursively and is blocked."));
                return;
            }

            captureInnerArchive = true;
            innerBuffer = new MemoryStream();
            innerBuffer.Write(firstChunk, 0, firstFilled);
        }

        var magicProbe = new StreamingMagicProbe();
        magicProbe.Feed(headSpan);

        byte[] buffer = new byte[StreamingBufferSize];
        long entryUncompressed = firstFilled;
        bool aborted = false;

        try
        {
            int read;
            while ((read = gzipStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryUncompressed += read;
                state.TotalUncompressedBytes += read;

                if (entryUncompressed > limits.MaxSingleEntryUncompressedBytes)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Nested GZIP archive '{scopedPath}' exceeded single-entry size limit {limits.MaxSingleEntryUncompressedBytes} bytes."));
                    aborted = true;
                    break;
                }

                if (state.TotalUncompressedBytes > limits.MaxTotalUncompressedBytes)
                {
                    state.TotalSizeLimitHit = true;
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                        ModPatchSafetySeverity.Error,
                        scopedPath,
                        $"Nested GZIP archive '{scopedPath}' exceeded total uncompressed size limit {limits.MaxTotalUncompressedBytes} bytes."));
                    aborted = true;
                    break;
                }

                if (entryUncompressed >= limits.MinBytesForCompressionRatioCheck)
                {
                    double ratio = (double)entryUncompressed / denom;
                    if (ratio > state.MaxObservedCompressionRatio)
                    {
                        state.MaxObservedCompressionRatio = ratio;
                    }

                    if (ratio > limits.MaxCompressionRatio)
                    {
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.CompressionRatioExceeded,
                            ModPatchSafetySeverity.Error,
                            scopedPath,
                            $"Nested GZIP archive '{scopedPath}' exceeded compression ratio limit {limits.MaxCompressionRatio:F1}x (observed {ratio:F1}x)."));
                        aborted = true;
                        break;
                    }
                }

                magicProbe.Feed(buffer.AsSpan(0, read));
                if (captureInnerArchive && innerBuffer != null)
                {
                    innerBuffer.Write(buffer, 0, read);
                }
            }

            if (magicProbe.TryDetectExecutableOrScript(out string? detectedKind))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                    limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                    scopedPath,
                    $"Nested GZIP archive '{scopedPath}' contains disguised {detectedKind} payload. Automatic execution is prohibited."));
            }

            if (!aborted && captureInnerArchive && innerBuffer != null)
            {
                InspectNestedArchivePayload(
                    innerFormat,
                    innerBuffer,
                    headSpan,
                    entryUncompressed,
                    scopedPath,
                    limits,
                    state,
                    currentDepth + 1);
            }
        }
        finally
        {
            innerBuffer?.Dispose();
        }
    }

    private static void InspectTarStreamBounded(
        Stream tarStream,
        string containerPath,
        ModPatchSafetyLimits limits,
        SafetyInspectionState state,
        int currentDepth,
        bool accountBytesToState)
    {
        byte[] headerBlock = new byte[TarBlockSize];
        byte[] buffer = new byte[StreamingBufferSize];
        string? pendingLongName = null;
        int consecutiveZeroBlocks = 0;

        while (!state.EntryCountLimitHit && !state.TotalSizeLimitHit)
        {
            int headerRead = ReadFullBlock(tarStream, headerBlock);
            if (headerRead == 0)
            {
                break;
            }

            if (headerRead < TarBlockSize)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    containerPath,
                    $"TAR archive '{containerPath}' ended with a truncated header block."));
                return;
            }

            if (IsAllZero(headerBlock))
            {
                consecutiveZeroBlocks++;
                if (consecutiveZeroBlocks >= 2)
                {
                    break;
                }
                continue;
            }
            consecutiveZeroBlocks = 0;

            if (!IsTarHeaderBlock(headerBlock))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    containerPath,
                    $"TAR archive '{containerPath}' contains an invalid TAR header checksum."));
                return;
            }

            if (!TryParseTarOctal(headerBlock.AsSpan(124, 12), out long memberSize) || memberSize < 0)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    containerPath,
                    $"TAR archive '{containerPath}' contains an invalid member size."));
                return;
            }

            byte typeFlag = headerBlock[156];
            long blockRemainder = memberSize % TarBlockSize;
            long padBytes = blockRemainder == 0 ? 0 : TarBlockSize - blockRemainder;

            // GNU LongLink filename metadata block
            if (typeFlag == (byte)'L')
            {
                if (memberSize > 4096)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.UnsafePath,
                        ModPatchSafetySeverity.Error,
                        containerPath,
                        $"TAR archive '{containerPath}' contains an excessively long filename header ({memberSize} bytes)."));
                    return;
                }
                byte[] nameBuf = new byte[memberSize];
                if (ReadFullBlock(tarStream, nameBuf) < memberSize)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                        ModPatchSafetySeverity.Error,
                        containerPath,
                        $"TAR archive '{containerPath}' ended with a truncated GNU LongLink filename block."));
                    return;
                }
                pendingLongName = Encoding.UTF8.GetString(nameBuf).TrimEnd('\0');
                SkipBytes(tarStream, padBytes, buffer);
                continue;
            }

            // PAX extended header metadata block
            if (typeFlag is (byte)'x' or (byte)'g')
            {
                if (memberSize > 65536)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                        ModPatchSafetySeverity.Error,
                        containerPath,
                        $"TAR archive '{containerPath}' contains an excessively large PAX metadata block."));
                    return;
                }
                SkipBytes(tarStream, memberSize, buffer);
                SkipBytes(tarStream, padBytes, buffer);
                continue;
            }

            string memberName = pendingLongName ?? ReadTarMemberPath(headerBlock);
            pendingLongName = null;

            state.InspectedEntryCount++;
            string scopedMemberPath = FormatScopedPath(containerPath, memberName);
            if (state.InspectedEntryCount > limits.MaxEntryCount)
            {
                state.EntryCountLimitHit = true;
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.EntryCountExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedMemberPath,
                    $"Package entry count exceeded maximum allowed limit of {limits.MaxEntryCount} inside '{containerPath}'."));
                return;
            }

            // Symlinks ('2') and hard links ('1') are strictly blocked
            if (typeFlag is (byte)'1' or (byte)'2')
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.SymlinkDetected,
                    ModPatchSafetySeverity.Error,
                    scopedMemberPath,
                    $"TAR archive member '{scopedMemberPath}' is a symbolic or hard link, which is blocked."));
                SkipBytes(tarStream, memberSize, buffer);
                SkipBytes(tarStream, padBytes, buffer);
                continue;
            }

            bool isDirectory = typeFlag == (byte)'5' || memberName.EndsWith('/');
            string pathToCheck = isDirectory ? memberName.TrimEnd('/') : memberName;
            // Unity .unitypackage tars often start paths with "./" -> strip leading "./" only if benign
            string candidateRel = pathToCheck.StartsWith("./", StringComparison.Ordinal)
                ? pathToCheck.Substring(2)
                : pathToCheck;

            if (!string.IsNullOrEmpty(candidateRel)
                && !TryNormalizeRelativePath(candidateRel, out _, out string? pathErr))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.UnsafePath,
                    ModPatchSafetySeverity.Error,
                    scopedMemberPath,
                    $"TAR archive member '{scopedMemberPath}' has an unsafe path: {pathErr}"));
            }

            string? matchedExt = null;
            if (!isDirectory
                && (IsExecutableOrScriptPath(memberName, out matchedExt)
                    || HasExecutableStemBeforeGzip(memberName, out matchedExt)))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                    limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                    scopedMemberPath,
                    $"TAR archive member '{scopedMemberPath}' is an executable or script artifact (extension '{matchedExt}'). Automatic execution is prohibited."));
            }

            if (memberSize > limits.MaxSingleEntryUncompressedBytes)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                    ModPatchSafetySeverity.Error,
                    scopedMemberPath,
                    $"TAR archive member '{scopedMemberPath}' size {memberSize} exceeds limit {limits.MaxSingleEntryUncompressedBytes} bytes."));
                return;
            }

            var magicProbe = new StreamingMagicProbe();
            MemoryStream? nestedBuffer = null;
            bool decidedNested = false;
            long remaining = memberSize;
            long memberBytesRead = 0;

            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = tarStream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                        ModPatchSafetySeverity.Error,
                        scopedMemberPath,
                        $"TAR archive member '{scopedMemberPath}' payload was truncated."));
                    nestedBuffer?.Dispose();
                    return;
                }

                remaining -= read;
                memberBytesRead += read;

                if (accountBytesToState)
                {
                    state.TotalUncompressedBytes += read;
                    if (state.TotalUncompressedBytes > limits.MaxTotalUncompressedBytes)
                    {
                        state.TotalSizeLimitHit = true;
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                            ModPatchSafetySeverity.Error,
                            scopedMemberPath,
                            $"TAR archive exceeded total uncompressed size limit {limits.MaxTotalUncompressedBytes} bytes at '{scopedMemberPath}'."));
                        nestedBuffer?.Dispose();
                        return;
                    }
                }

                magicProbe.Feed(buffer.AsSpan(0, read));

                if (!decidedNested && currentDepth < limits.MaxNestedArchiveDepth
                    && (magicProbe.HeaderSpan.Length >= TarBlockSize || remaining == 0))
                {
                    decidedNested = true;
                    var nestedFmt = ClassifyNestedArchive(memberName, magicProbe.HeaderSpan);
                    if (nestedFmt is NestedArchiveFormat.Zip or NestedArchiveFormat.Gzip or NestedArchiveFormat.Tar)
                    {
                        nestedBuffer = new MemoryStream();
                        byte[] already = magicProbe.HeaderSpan.ToArray();
                        nestedBuffer.Write(already, 0, already.Length);
                        int overlap = (int)Math.Min(read, Math.Max(0, memberBytesRead - already.Length));
                        if (overlap > 0)
                        {
                            nestedBuffer.Write(buffer, read - overlap, overlap);
                        }
                    }
                }
                else if (nestedBuffer != null)
                {
                    nestedBuffer.Write(buffer, 0, read);
                }
            }

            if (padBytes > 0)
            {
                SkipBytes(tarStream, padBytes, buffer);
            }

            if (matchedExt == null && magicProbe.TryDetectExecutableOrScript(out string? detectedKind))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                    limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                    scopedMemberPath,
                    $"TAR archive member '{scopedMemberPath}' contains disguised {detectedKind} payload. Automatic execution is prohibited."));
            }

            NestedArchiveFormat memberArchiveFmt = ClassifyNestedArchive(memberName, magicProbe.HeaderSpan);
            if (memberArchiveFmt != NestedArchiveFormat.None)
            {
                int nextDepth = currentDepth + 1;
                if (nextDepth > state.MaxObservedNestedArchiveDepth)
                {
                    state.MaxObservedNestedArchiveDepth = nextDepth;
                }

                if (nextDepth > limits.MaxNestedArchiveDepth)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.NestedArchiveDepthExceeded,
                        ModPatchSafetySeverity.Error,
                        scopedMemberPath,
                        $"Nested archive '{scopedMemberPath}' at depth {nextDepth} exceeds maximum allowed nested archive depth {limits.MaxNestedArchiveDepth}."));
                }
                else
                {
                    InspectNestedArchivePayload(
                        memberArchiveFmt,
                        nestedBuffer,
                        magicProbe.HeaderSpan,
                        memberSize,
                        scopedMemberPath,
                        limits,
                        state,
                        nextDepth);
                }
            }

            nestedBuffer?.Dispose();
        }
    }

    private static string ReadTarMemberPath(ReadOnlySpan<byte> headerBlock)
    {
        string name = ReadNullTerminatedAscii(headerBlock.Slice(0, 100));
        string prefix = ReadNullTerminatedAscii(headerBlock.Slice(345, 155));
        return string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> span)
    {
        int len = span.IndexOf((byte)0);
        if (len < 0)
        {
            len = span.Length;
        }
        return Encoding.UTF8.GetString(span.Slice(0, len));
    }

    private static int ReadFullBlock(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int r = stream.Read(buffer, total, buffer.Length - total);
            if (r <= 0)
            {
                break;
            }
            total += r;
        }
        return total;
    }

    private static void SkipBytes(Stream stream, long count, byte[] scratch)
    {
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(scratch.Length, remaining);
            int r = stream.Read(scratch, 0, toRead);
            if (r <= 0)
            {
                break;
            }
            remaining -= r;
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static InspectedPackageSession InspectDirectoryPackageSession(
        string packageDir,
        ModPatchSafetyLimits limits,
        bool verifyManifestPayloadHashes)
    {
        var state = new SafetyInspectionState();
        byte[]? manifestBytes = null;
        var rootPayloadHashes = new Dictionary<string, (string Sha256, long Size)>(StringComparer.OrdinalIgnoreCase);

        var dirStack = new Stack<string>();
        dirStack.Push(packageDir);

        while (dirStack.Count > 0 && !state.EntryCountLimitHit && !state.TotalSizeLimitHit)
        {
            string currentDir = dirStack.Pop();

            IEnumerable<string> childDirs;
            try
            {
                childDirs = Directory.EnumerateDirectories(currentDir).OrderBy(static p => p, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.UnsafePath,
                    ModPatchSafetySeverity.Error,
                    Path.GetRelativePath(packageDir, currentDir).Replace('\\', '/'),
                    $"Failed to inspect directory '{currentDir}': {ex.Message}"));
                continue;
            }

            foreach (string subDir in childDirs)
            {
                string relDir = Path.GetRelativePath(packageDir, subDir).Replace('\\', '/');
                var dirInfo = new DirectoryInfo(subDir);
                if (dirInfo.LinkTarget != null
                    || !SafePathValidator.TryValidateNoSymlinkEscape(packageDir, subDir, out _))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.SymlinkDetected,
                        ModPatchSafetySeverity.Error,
                        relDir,
                        $"Unpacked package contains symbolic link directory '{relDir}' (blocked)."));
                    continue;
                }

                if (!TryNormalizeRelativePath(relDir, out _, out string? dirPathErr))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.UnsafePath,
                        ModPatchSafetySeverity.Error,
                        relDir,
                        $"Unpacked package contains unsafe directory path '{relDir}': {dirPathErr}"));
                    continue;
                }

                dirStack.Push(subDir);
            }

            IEnumerable<string> childFiles;
            try
            {
                childFiles = Directory.EnumerateFiles(currentDir).OrderBy(static p => p, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.UnsafePath,
                    ModPatchSafetySeverity.Error,
                    Path.GetRelativePath(packageDir, currentDir).Replace('\\', '/'),
                    $"Failed to enumerate files in '{currentDir}': {ex.Message}"));
                continue;
            }

            foreach (string filePath in childFiles)
            {
                state.InspectedEntryCount++;
                string relFile = Path.GetRelativePath(packageDir, filePath).Replace('\\', '/');

                if (state.InspectedEntryCount > limits.MaxEntryCount)
                {
                    state.EntryCountLimitHit = true;
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.EntryCountExceeded,
                        ModPatchSafetySeverity.Error,
                        relFile,
                        $"Package entry count exceeded maximum allowed limit of {limits.MaxEntryCount}."));
                    break;
                }

                var fileInfo = new FileInfo(filePath);
                if (fileInfo.LinkTarget != null
                    || !SafePathValidator.TryValidateNoSymlinkEscape(packageDir, filePath, out _))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.SymlinkDetected,
                        ModPatchSafetySeverity.Error,
                        relFile,
                        $"Unpacked package contains symbolic link file '{relFile}' (blocked)."));
                    continue;
                }

                if (!TryNormalizeRelativePath(relFile, out string normalizedRel, out string? filePathErr))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.UnsafePath,
                        ModPatchSafetySeverity.Error,
                        relFile,
                        $"Unpacked package contains unsafe file path '{relFile}': {filePathErr}"));
                }

                if (IsExecutableOrScriptPath(relFile, out string? matchedExt)
                    || HasExecutableStemBeforeGzip(relFile, out matchedExt))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                        limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                        relFile,
                        $"Package contains executable or script artifact '{relFile}' (extension '{matchedExt}'). Automatic execution is prohibited."));
                }

                long length = fileInfo.Length;
                state.TotalCompressedBytes += length;
                state.TotalUncompressedBytes += length;

                if (length > limits.MaxSingleEntryUncompressedBytes)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.SingleEntrySizeExceeded,
                        ModPatchSafetySeverity.Error,
                        relFile,
                        $"Unpacked package file '{relFile}' size {length} bytes exceeds limit {limits.MaxSingleEntryUncompressedBytes}."));
                    continue;
                }

                if (state.TotalUncompressedBytes > limits.MaxTotalUncompressedBytes)
                {
                    state.TotalSizeLimitHit = true;
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded,
                        ModPatchSafetySeverity.Error,
                        relFile,
                        $"Unpacked package total size exceeded limit {limits.MaxTotalUncompressedBytes} bytes at '{relFile}'."));
                    break;
                }

                var magicProbe = new StreamingMagicProbe();
                string? computedSha = null;
                bool isRootPayload = relFile.StartsWith(FilesDirectoryName + "/", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(normalizedRel);

                try
                {
                    using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (verifyManifestPayloadHashes && isRootPayload)
                    {
                        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        byte[] buf = new byte[StreamingBufferSize];
                        int r;
                        while ((r = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            var span = buf.AsSpan(0, r);
                            magicProbe.Feed(span);
                            sha.AppendData(span);
                        }
                        computedSha = Convert.ToHexStringLower(sha.GetHashAndReset());
                    }
                    else
                    {
                        byte[] probeBuf = new byte[HeaderProbeLength];
                        int r = fs.Read(probeBuf, 0, probeBuf.Length);
                        magicProbe.Feed(probeBuf.AsSpan(0, r));

                        // Also check PE signature when e_lfanew > 1020 and <= MaxPeHeaderOffset
                        if (r >= 64 && probeBuf[0] == (byte)'M' && probeBuf[1] == (byte)'Z')
                        {
                            int peOff = BinaryPrimitives.ReadInt32LittleEndian(probeBuf.AsSpan(0x3C, 4));
                            if (peOff >= r - 3 && peOff <= MaxPeHeaderOffset && (long)peOff + 4 <= length)
                            {
                                fs.Position = peOff;
                                byte[] peSig = new byte[4];
                                if (fs.Read(peSig, 0, 4) == 4
                                    && peSig[0] == (byte)'P' && peSig[1] == (byte)'E' && peSig[2] == 0 && peSig[3] == 0)
                                {
                                    if (matchedExt == null)
                                    {
                                        state.Issues.Add(new ModPatchSafetyIssue(
                                            ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                                            limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                                            relFile,
                                            $"Package file '{relFile}' contains disguised Windows PE executable/library payload. Automatic execution is prohibited."));
                                        matchedExt = ".pe";
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                        ModPatchSafetySeverity.Error,
                        relFile,
                        $"Failed to inspect file '{relFile}': {ex.Message}"));
                    continue;
                }

                if (matchedExt == null && magicProbe.TryDetectExecutableOrScript(out string? detectedKind))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected,
                        limits.AllowExecutableArtifacts ? ModPatchSafetySeverity.Warning : ModPatchSafetySeverity.Error,
                        relFile,
                        $"Package file '{relFile}' contains disguised {detectedKind} payload. Automatic execution is prohibited."));
                }

                NestedArchiveFormat nestedFormat = ClassifyNestedArchive(relFile, magicProbe.HeaderSpan);
                if (nestedFormat != NestedArchiveFormat.None)
                {
                    int nestedDepth = 1;
                    if (nestedDepth > state.MaxObservedNestedArchiveDepth)
                    {
                        state.MaxObservedNestedArchiveDepth = nestedDepth;
                    }

                    if (nestedDepth > limits.MaxNestedArchiveDepth)
                    {
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.NestedArchiveDepthExceeded,
                            ModPatchSafetySeverity.Error,
                            relFile,
                            $"Nested archive '{relFile}' at depth {nestedDepth} exceeds maximum allowed nested archive depth {limits.MaxNestedArchiveDepth}."));
                    }
                    else if (nestedFormat == NestedArchiveFormat.OpaqueUnsupported)
                    {
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.UninspectableNestedArchive,
                            ModPatchSafetySeverity.Error,
                            relFile,
                            $"Nested archive '{relFile}' uses an opaque archive format that cannot be safely inspected recursively and is blocked."));
                    }
                    else if (nestedFormat == NestedArchiveFormat.Zip)
                    {
                        try
                        {
                            using var rawFs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using var arcFs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using var nestedArchive = new ZipArchive(arcFs, ZipArchiveMode.Read, leaveOpen: true);
                            byte[]? ignoredManifest = null;
                            InspectZipArchiveEntries(
                                nestedArchive,
                                rawFs,
                                limits,
                                state,
                                depth: nestedDepth,
                                pathPrefix: relFile,
                                isRootPackage: false,
                                ref ignoredManifest,
                                rootPayloadHashes: null,
                                rawPayloadHeaders: null);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException)
                        {
                            state.Issues.Add(new ModPatchSafetyIssue(
                                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                                ModPatchSafetySeverity.Error,
                                relFile,
                                $"Nested archive '{relFile}' could not be inspected safely: {ex.Message}"));
                        }
                    }
                    else if (nestedFormat == NestedArchiveFormat.Gzip)
                    {
                        try
                        {
                            using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using var gz = new GZipStream(fs, CompressionMode.Decompress);
                            InspectGzipStreamBounded(gz, Math.Max(1, length), relFile, limits, state, nestedDepth);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException)
                        {
                            state.Issues.Add(new ModPatchSafetyIssue(
                                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                                ModPatchSafetySeverity.Error,
                                relFile,
                                $"Nested GZIP archive '{relFile}' could not be inspected safely: {ex.Message}"));
                        }
                    }
                    else if (nestedFormat == NestedArchiveFormat.Tar)
                    {
                        try
                        {
                            using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            InspectTarStreamBounded(fs, relFile, limits, state, nestedDepth, accountBytesToState: false);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException)
                        {
                            state.Issues.Add(new ModPatchSafetyIssue(
                                ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                                ModPatchSafetySeverity.Error,
                                relFile,
                                $"Nested TAR archive '{relFile}' could not be inspected safely: {ex.Message}"));
                        }
                    }
                }

                if (string.Equals(relFile, ManifestFileName, StringComparison.Ordinal))
                {
                    if (length > limits.MaxManifestBytes)
                    {
                        state.Issues.Add(new ModPatchSafetyIssue(
                            ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                            ModPatchSafetySeverity.Error,
                            ManifestFileName,
                            $"Manifest '{ManifestFileName}' size {length} exceeds maximum allowed {limits.MaxManifestBytes} bytes."));
                    }
                    else
                    {
                        manifestBytes = File.ReadAllBytes(filePath);
                    }
                }
                else if (isRootPayload)
                {
                    string payloadRel = normalizedRel.Substring(FilesDirectoryName.Length + 1);
                    if (TryNormalizeRelativePath(payloadRel, out string normPayload, out _))
                    {
                        rootPayloadHashes[normPayload] = (computedSha ?? string.Empty, length);
                    }
                }
            }
        }

        ModPatchManifest? parsedManifest = null;
        if (!state.EntryCountLimitHit && !state.TotalSizeLimitHit)
        {
            if (manifestBytes == null)
            {
                if (!state.Issues.Any(static i => i.Kind == ModPatchSafetyIssueKind.ManifestMissingOrInvalid))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                        ModPatchSafetySeverity.Error,
                        ManifestFileName,
                        $"Unpacked mod patch directory is missing '{ManifestFileName}'."));
                }
            }
            else
            {
                parsedManifest = ValidateManifestDuringSafetyInspection(
                    manifestBytes,
                    rootPayloadHashes,
                    verifyManifestPayloadHashes,
                    state);
            }
        }

        bool isSafe = !state.Issues.Any(static i => i.Severity == ModPatchSafetySeverity.Error);
        var report = new ModPatchSafetyReport(
            PackagePath: packageDir,
            IsArchive: false,
            IsSafe: isSafe,
            InspectedEntryCount: state.InspectedEntryCount,
            TotalCompressedBytes: state.TotalCompressedBytes,
            TotalUncompressedBytes: state.TotalUncompressedBytes,
            MaxObservedCompressionRatio: state.MaxObservedCompressionRatio,
            MaxObservedNestedArchiveDepth: state.MaxObservedNestedArchiveDepth,
            Issues: state.Issues.AsReadOnly());

        return new InspectedPackageSession(
            report,
            parsedManifest,
            rootPayloadHashes,
            limits,
            rawZipStream: null,
            rawPayloadHeaders: null,
            filesRootDirectory: Path.Combine(packageDir, FilesDirectoryName));
    }

    private static ModPatchManifest? ValidateManifestDuringSafetyInspection(
        byte[] manifestBytes,
        Dictionary<string, (string Sha256, long Size)> payloadInfo,
        bool verifyPayloadHashes,
        SafetyInspectionState state)
    {
        ModPatchManifest manifest;
        try
        {
            manifest = DeserializeAndValidateManifest(manifestBytes, allowInvalidEntryPaths: false);
        }
        catch (InvalidDataException ex)
        {
            state.Issues.Add(new ModPatchSafetyIssue(
                ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                ModPatchSafetySeverity.Error,
                ManifestFileName,
                ex.Message));
            return null;
        }

        foreach (var entry in manifest.Entries)
        {
            string scopedPayload = $"{FilesDirectoryName}/{entry.RelativePath}";
            if (!payloadInfo.TryGetValue(entry.RelativePath, out var actual))
            {
                if (!state.Issues.Any(i => string.Equals(i.EntryPath, scopedPayload, StringComparison.OrdinalIgnoreCase)))
                {
                    state.Issues.Add(new ModPatchSafetyIssue(
                        ModPatchSafetyIssueKind.ManifestMissingOrInvalid,
                        ModPatchSafetySeverity.Error,
                        scopedPayload,
                        $"Package is missing payload entry '{scopedPayload}'."));
                }
                continue;
            }

            if (actual.Size != entry.PatchedSize)
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPayload,
                    $"Payload size mismatch for '{entry.RelativePath}': manifest declares {entry.PatchedSize} bytes, found {actual.Size} bytes."));
            }
            else if (verifyPayloadHashes
                && !string.IsNullOrEmpty(actual.Sha256)
                && !string.Equals(actual.Sha256, entry.PatchedSha256, StringComparison.Ordinal))
            {
                state.Issues.Add(new ModPatchSafetyIssue(
                    ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch,
                    ModPatchSafetySeverity.Error,
                    scopedPayload,
                    $"Package payload SHA-256 mismatch for '{entry.RelativePath}': expected {entry.PatchedSha256}, found {actual.Sha256}."));
            }
        }

        return manifest;
    }

    private static string FormatScopedPath(string prefix, string entryName)
    {
        return string.IsNullOrEmpty(prefix) ? entryName : $"{prefix}!/{entryName}";
    }

    private static void WriteZipPackageAtomic(
        ModPatchManifest manifest,
        List<(ModPatchFileEntry Entry, string FullSourcePath)> prepared,
        string parentDir,
        string fullOutputPath)
    {
        string tempZipPath = Path.Combine(parentDir, $".asmod-tmp-{Path.GetRandomFileName()}");
        try
        {
            using (var fs = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
                {
                    byte[] manifestBytes = SerializeManifestBytes(manifest);
                    var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                    using (var entryStream = manifestEntry.Open())
                    {
                        entryStream.Write(manifestBytes);
                    }

                    foreach (var (entry, fullSourcePath) in prepared)
                    {
                        string archiveEntryName = $"{FilesDirectoryName}/{entry.RelativePath}";
                        var payloadEntry = archive.CreateEntry(archiveEntryName, CompressionLevel.Optimal);
                        using var src = File.Open(fullSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var dst = payloadEntry.Open();
                        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                        byte[] buffer = new byte[81920];
                        long written = 0;
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            dst.Write(buffer, 0, read);
                            sha.AppendData(buffer, 0, read);
                            written += read;
                        }

                        string writtenSha = Convert.ToHexStringLower(sha.GetHashAndReset());
                        if (written != entry.PatchedSize || !string.Equals(writtenSha, entry.PatchedSha256, StringComparison.Ordinal))
                        {
                            throw new IOException($"Source file '{fullSourcePath}' changed while packaging '{entry.RelativePath}'.");
                        }
                    }
                }

                fs.Flush(flushToDisk: true);
            }

            // Read-back verification before committing into final output path
            _ = ReadManifestFromZip(tempZipPath, allowInvalidEntryPaths: false, ModPatchSafetyLimits.Default.MaxManifestBytes);
            File.Move(tempZipPath, fullOutputPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(tempZipPath))
            {
                try { File.Delete(tempZipPath); } catch { }
            }
        }
    }

    private static void WriteDirectoryPackageAtomic(
        ModPatchManifest manifest,
        List<(ModPatchFileEntry Entry, string FullSourcePath)> prepared,
        string parentDir,
        string fullOutputPath)
    {
        string tempDir = Path.Combine(parentDir, $".asmod-tmp-{Path.GetRandomFileName()}");
        bool moved = false;
        try
        {
            Directory.CreateDirectory(tempDir);
            byte[] manifestBytes = SerializeManifestBytes(manifest);
            WriteNewFileAtomic(Path.Combine(tempDir, ManifestFileName), manifestBytes);

            string filesRoot = Path.Combine(tempDir, FilesDirectoryName);
            Directory.CreateDirectory(filesRoot);

            foreach (var (entry, fullSourcePath) in prepared)
            {
                string destFilePath = ResolvePathUnderRoot(filesRoot, entry.RelativePath);
                CopyFileToNewPathFlushed(fullSourcePath, destFilePath);
                var (copiedSha, copiedSize) = ComputeFileSha256AndSize(destFilePath);
                if (copiedSize != entry.PatchedSize || !string.Equals(copiedSha, entry.PatchedSha256, StringComparison.Ordinal))
                {
                    throw new IOException($"Source file '{fullSourcePath}' changed while packaging '{entry.RelativePath}'.");
                }
            }

            // Read-back verification before committing into final directory path
            _ = ReadManifestFromDirectory(tempDir, allowInvalidEntryPaths: false, ModPatchSafetyLimits.Default.MaxManifestBytes);
            Directory.Move(tempDir, fullOutputPath);
            moved = true;
        }
        finally
        {
            if (!moved && Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static ModPatchManifest ReadManifestFromDirectory(string packageDir, bool allowInvalidEntryPaths, long maxManifestBytes)
    {
        string manifestPath = SafePathValidator.ResolveSafeOutputPath(packageDir, ManifestFileName, validateNoSymlinkEscape: true);
        if (!File.Exists(manifestPath))
        {
            throw new InvalidDataException($"Unpacked mod patch directory is missing '{ManifestFileName}': '{packageDir}'.");
        }

        long manifestLen = new FileInfo(manifestPath).Length;
        if (manifestLen > maxManifestBytes)
        {
            throw new InvalidDataException($"Manifest '{ManifestFileName}' size {manifestLen} exceeds maximum allowed {maxManifestBytes} bytes.");
        }

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);
        ModPatchManifest manifest = DeserializeAndValidateManifest(manifestBytes, allowInvalidEntryPaths);
        string filesRoot = SafePathValidator.ResolveSafeOutputPath(packageDir, FilesDirectoryName, validateNoSymlinkEscape: true);

        foreach (var entry in manifest.Entries)
        {
            if (!TryNormalizeRelativePath(entry.RelativePath, out string normalized, out _)
                || !string.Equals(entry.RelativePath, normalized, StringComparison.Ordinal))
            {
                if (allowInvalidEntryPaths)
                {
                    continue;
                }
                throw new InvalidDataException($"Invalid relative path in manifest: '{entry.RelativePath}'.");
            }

            string payloadPath = ResolvePathUnderRoot(filesRoot, normalized);
            if (!File.Exists(payloadPath))
            {
                throw new InvalidDataException($"Unpacked mod patch directory is missing payload file '{FilesDirectoryName}/{normalized}'.");
            }

            long actualSize = new FileInfo(payloadPath).Length;
            if (actualSize != entry.PatchedSize)
            {
                throw new InvalidDataException($"Payload file size mismatch for '{normalized}': expected {entry.PatchedSize} bytes, found {actualSize} bytes.");
            }
        }

        return manifest;
    }

    private static ModPatchManifest ReadManifestFromZip(string zipPath, bool allowInvalidEntryPaths, long maxManifestBytes)
    {
        using var archive = OpenZipArchiveReadOnly(zipPath);

        ZipArchiveEntry? manifestEntry = null;
        var payloadEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var zipEntry in archive.Entries)
        {
            string entryFullName = zipEntry.FullName;

            if (!allowInvalidEntryPaths && IsZipEntryUnixSymlink(zipEntry))
            {
                throw new InvalidDataException($"Archive contains symbolic link entry '{entryFullName}', which is blocked.");
            }

            // Ignore benign directory entries (trailing slash with zero length), while still validating path safety
            if (entryFullName.EndsWith('/') && zipEntry.Length == 0)
            {
                if (!allowInvalidEntryPaths)
                {
                    string dirCandidate = entryFullName.Substring(0, entryFullName.Length - 1);
                    if (!TryNormalizeRelativePath(dirCandidate, out string normalizedDir, out string? dirErr)
                        || !string.Equals(dirCandidate, normalizedDir, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Archive contains unsafe directory entry path '{entryFullName}': {dirErr ?? "path is not normalized"}");
                    }
                }
                continue;
            }

            if (string.Equals(entryFullName, ManifestFileName, StringComparison.Ordinal))
            {
                if (manifestEntry != null)
                {
                    throw new InvalidDataException($"Archive contains duplicate '{ManifestFileName}' entries.");
                }
                manifestEntry = zipEntry;
                continue;
            }

            if (!allowInvalidEntryPaths)
            {
                if (!TryNormalizeRelativePath(entryFullName, out string normalizedArchivePath, out string? pathErr)
                    || !string.Equals(entryFullName, normalizedArchivePath, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Archive contains unsafe entry path '{entryFullName}': {pathErr ?? "path is not normalized"}");
                }
            }

            string prefix = FilesDirectoryName + "/";
            if (entryFullName.StartsWith(prefix, StringComparison.Ordinal))
            {
                string payloadRel = entryFullName.Substring(prefix.Length);
                if (TryNormalizeRelativePath(payloadRel, out string normalizedRel, out _)
                    && string.Equals(payloadRel, normalizedRel, StringComparison.Ordinal))
                {
                    if (!payloadEntries.TryAdd(normalizedRel, zipEntry))
                    {
                        throw new InvalidDataException($"Archive contains duplicate payload entry for '{normalizedRel}'.");
                    }
                }
                else if (!allowInvalidEntryPaths)
                {
                    throw new InvalidDataException($"Archive payload entry '{entryFullName}' has an unsafe relative path.");
                }
            }
        }

        if (manifestEntry == null)
        {
            throw new InvalidDataException($"Mod patch archive is missing '{ManifestFileName}'.");
        }

        if (manifestEntry.Length > maxManifestBytes)
        {
            throw new InvalidDataException($"Manifest '{ManifestFileName}' size {manifestEntry.Length} exceeds maximum allowed {maxManifestBytes} bytes.");
        }

        byte[] manifestBytes;
        using (var es = manifestEntry.Open())
        {
            manifestBytes = ReadStreamBounded(es, maxManifestBytes, ManifestFileName);
        }

        ModPatchManifest manifest = DeserializeAndValidateManifest(manifestBytes, allowInvalidEntryPaths);

        foreach (var entry in manifest.Entries)
        {
            if (!TryNormalizeRelativePath(entry.RelativePath, out string normalized, out _)
                || !string.Equals(entry.RelativePath, normalized, StringComparison.Ordinal))
            {
                if (allowInvalidEntryPaths)
                {
                    continue;
                }
                throw new InvalidDataException($"Invalid relative path in manifest: '{entry.RelativePath}'.");
            }

            if (!payloadEntries.TryGetValue(normalized, out var payloadZipEntry))
            {
                throw new InvalidDataException($"Mod patch archive is missing payload entry '{FilesDirectoryName}/{normalized}'.");
            }

            if (payloadZipEntry.Length != entry.PatchedSize)
            {
                throw new InvalidDataException($"Archive payload size mismatch for '{normalized}': expected {entry.PatchedSize} bytes, found {payloadZipEntry.Length} bytes.");
            }
        }

        return manifest;
    }

    internal static ZipArchive OpenZipArchiveReadOnly(string zipPath)
    {
        try
        {
            return ZipFile.OpenRead(zipPath);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Failed to open mod patch archive '{zipPath}': {ex.Message}", ex);
        }
    }

    internal static ModPatchManifest DeserializeAndValidateManifest(byte[] bytes, bool allowInvalidEntryPaths)
    {
        ModPatchManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ModPatchManifest>(bytes, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Failed to parse '{ManifestFileName}': {ex.Message}", ex);
        }

        if (manifest == null)
        {
            throw new InvalidDataException($"Manifest '{ManifestFileName}' deserialized to null.");
        }

        if (manifest.SchemaVersion < MinimumSupportedSchemaVersion || manifest.SchemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported mod patch manifest schema version {manifest.SchemaVersion}; supported versions are {MinimumSupportedSchemaVersion}..{CurrentSchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            throw new InvalidDataException("Manifest 'id' is required.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            throw new InvalidDataException("Manifest 'name' is required.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            throw new InvalidDataException("Manifest 'version' is required.");
        }

        if (manifest.Entries == null || manifest.Entries.Count == 0)
        {
            throw new InvalidDataException("Manifest must contain at least one file entry.");
        }

        _ = NormalizeAndValidateTargetCompatibility(manifest.TargetCompatibility, allowInvalidEntryPaths);

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Entries)
        {
            if (entry == null)
            {
                throw new InvalidDataException("Manifest contains a null file entry.");
            }

            if (TryNormalizeRelativePath(entry.RelativePath, out string normalized, out string? pathErr)
                && string.Equals(entry.RelativePath, normalized, StringComparison.Ordinal))
            {
                if (!seenPaths.Add(normalized))
                {
                    throw new InvalidDataException($"Manifest contains duplicate entry for '{normalized}'.");
                }
            }
            else if (!allowInvalidEntryPaths)
            {
                throw new InvalidDataException(pathErr ?? $"Manifest entry path '{entry.RelativePath}' is not normalized.");
            }

            if (!Enum.IsDefined(entry.Operation))
            {
                throw new InvalidDataException($"Manifest entry '{entry.RelativePath}' has invalid operation '{entry.Operation}'.");
            }

            if (!Enum.IsDefined(entry.OperationKind))
            {
                throw new InvalidDataException($"Manifest entry '{entry.RelativePath}' has invalid operationKind '{entry.OperationKind}'.");
            }

            if (!IsValidLowercaseSha256(entry.PatchedSha256))
            {
                throw new InvalidDataException($"Manifest entry '{entry.RelativePath}' has invalid patched SHA-256 '{entry.PatchedSha256}'.");
            }

            if (entry.PatchedSize < 0)
            {
                throw new InvalidDataException($"Manifest entry '{entry.RelativePath}' has negative patched size {entry.PatchedSize}.");
            }

            if (entry.Operation == ModPatchFileOperation.Override)
            {
                if (!IsValidLowercaseSha256(entry.OriginalSha256))
                {
                    throw new InvalidDataException($"Override entry '{entry.RelativePath}' requires a valid lowercase 64-hex originalSha256.");
                }

                if (!entry.OriginalSize.HasValue || entry.OriginalSize.Value < 0)
                {
                    throw new InvalidDataException($"Override entry '{entry.RelativePath}' requires a non-negative originalSize.");
                }
            }
            else if (entry.Operation == ModPatchFileOperation.Add)
            {
                if (entry.OriginalSha256 != null || entry.OriginalSize.HasValue)
                {
                    throw new InvalidDataException($"Add entry '{entry.RelativePath}' must not specify originalSha256 or originalSize.");
                }
            }

            ValidateStructuredEntryMetadata(entry);
        }

        return manifest;
    }

    private static void ValidateStructuredEntryMetadata(ModPatchFileEntry entry)
    {
        bool hasAnyStructuredField =
            entry.TargetSerializedFileName != null
            || entry.TargetPathId.HasValue
            || entry.TargetClassId.HasValue
            || entry.FieldPath != null
            || entry.StructuredEditKind != null
            || entry.ExpectedOriginalObjectSha256 != null
            || entry.ExpectedNewObjectSha256 != null
            || (entry.StructuredEdits != null && entry.StructuredEdits.Count > 0);

        if (entry.OperationKind == ModPatchOperationKind.BinaryFileReplacement)
        {
            if (hasAnyStructuredField)
            {
                throw new InvalidDataException(
                    $"BinaryFileReplacement entry '{entry.RelativePath}' must not carry structured edit metadata.");
            }
            return;
        }

        bool hasList = entry.StructuredEdits != null && entry.StructuredEdits.Count > 0;
        if (hasList)
        {
            foreach (var edit in entry.StructuredEdits!)
            {
                if (edit == null)
                {
                    throw new InvalidDataException($"StructuredAssetEdit entry '{entry.RelativePath}' contains a null structured edit target.");
                }
                ValidateStructuredTarget(entry.RelativePath, edit);
            }
        }

        if (!hasList && !entry.TargetPathId.HasValue)
        {
            throw new InvalidDataException(
                $"StructuredAssetEdit entry '{entry.RelativePath}' requires targetPathId or non-empty structuredEdits.");
        }

        if (entry.TargetPathId.HasValue
            || entry.TargetSerializedFileName != null
            || entry.FieldPath != null
            || entry.StructuredEditKind != null
            || entry.ExpectedOriginalObjectSha256 != null
            || entry.ExpectedNewObjectSha256 != null)
        {
            ValidateStructuredTarget(
                entry.RelativePath,
                new ModPatchStructuredEditTarget(
                    entry.TargetSerializedFileName,
                    entry.TargetPathId ?? 0,
                    entry.TargetClassId,
                    entry.FieldPath,
                    entry.StructuredEditKind,
                    entry.ExpectedOriginalObjectSha256,
                    entry.ExpectedNewObjectSha256));
        }
    }

    private static void ValidateStructuredTarget(string relativePath, ModPatchStructuredEditTarget target)
    {
        if (target.TargetSerializedFileName != null)
        {
            if (string.IsNullOrWhiteSpace(target.TargetSerializedFileName)
                || ContainsControlChars(target.TargetSerializedFileName)
                || target.TargetSerializedFileName.Contains("..", StringComparison.Ordinal)
                || target.TargetSerializedFileName.Contains('/')
                || target.TargetSerializedFileName.Contains('\\'))
            {
                throw new InvalidDataException(
                    $"StructuredAssetEdit entry '{relativePath}' has invalid targetSerializedFileName '{target.TargetSerializedFileName}'.");
            }
        }

        if (target.FieldPath != null && (string.IsNullOrWhiteSpace(target.FieldPath) || ContainsControlChars(target.FieldPath)))
        {
            throw new InvalidDataException(
                $"StructuredAssetEdit entry '{relativePath}' has invalid fieldPath '{target.FieldPath}'.");
        }

        if (target.StructuredEditKind != null && (string.IsNullOrWhiteSpace(target.StructuredEditKind) || ContainsControlChars(target.StructuredEditKind)))
        {
            throw new InvalidDataException(
                $"StructuredAssetEdit entry '{relativePath}' has invalid structuredEditKind '{target.StructuredEditKind}'.");
        }

        if (target.ExpectedOriginalObjectSha256 != null && !IsValidLowercaseSha256(target.ExpectedOriginalObjectSha256))
        {
            throw new InvalidDataException(
                $"StructuredAssetEdit entry '{relativePath}' has invalid expectedOriginalObjectSha256 '{target.ExpectedOriginalObjectSha256}'.");
        }

        if (target.ExpectedNewObjectSha256 != null && !IsValidLowercaseSha256(target.ExpectedNewObjectSha256))
        {
            throw new InvalidDataException(
                $"StructuredAssetEdit entry '{relativePath}' has invalid expectedNewObjectSha256 '{target.ExpectedNewObjectSha256}'.");
        }
    }

    private static ModPatchTargetCompatibility? NormalizeAndValidateTargetCompatibility(
        ModPatchTargetCompatibility? compat,
        bool allowInvalidPaths)
    {
        if (compat == null)
        {
            return null;
        }

        string? minVer = TrimOrNull(compat.MinUnityVersion);
        string? maxVer = TrimOrNull(compat.MaxUnityVersion);
        UnityVersionKey parsedMin = default;
        UnityVersionKey parsedMax = default;

        if (minVer != null && !UnityVersionKey.TryParseBound(minVer, isUpperBound: false, out parsedMin))
        {
            throw new InvalidDataException($"TargetCompatibility has invalid minUnityVersion '{minVer}'.");
        }

        if (maxVer != null && !UnityVersionKey.TryParseBound(maxVer, isUpperBound: true, out parsedMax))
        {
            throw new InvalidDataException($"TargetCompatibility has invalid maxUnityVersion '{maxVer}'.");
        }

        if (minVer != null && maxVer != null && parsedMin > parsedMax)
        {
            throw new InvalidDataException($"TargetCompatibility has inverted Unity version range: minUnityVersion '{minVer}' > maxUnityVersion '{maxVer}'.");
        }

        string[]? exactVersions = null;
        if (compat.ExactUnityVersions != null)
        {
            var list = new List<string>(compat.ExactUnityVersions.Count);
            foreach (string raw in compat.ExactUnityVersions)
            {
                string? trimmed = TrimOrNull(raw);
                if (trimmed == null || !UnityVersionKey.TryParse(trimmed, out _))
                {
                    throw new InvalidDataException($"TargetCompatibility has invalid exactUnityVersion '{raw}'.");
                }
                list.Add(trimmed);
            }
            if (list.Count > 0)
            {
                exactVersions = list.ToArray();
            }
        }

        string[]? requiredFiles = null;
        if (compat.RequiredTargetFiles != null)
        {
            var list = new List<string>(compat.RequiredTargetFiles.Count);
            foreach (string raw in compat.RequiredTargetFiles)
            {
                if (TryNormalizeRelativePath(raw, out string norm, out string? pathErr))
                {
                    list.Add(norm);
                }
                else if (!allowInvalidPaths)
                {
                    throw new InvalidDataException($"TargetCompatibility requiredTargetFiles entry '{raw}' is unsafe: {pathErr}");
                }
                else
                {
                    list.Add(raw);
                }
            }
            if (list.Count > 0)
            {
                requiredFiles = list.ToArray();
            }
        }

        ModPatchPackageDependency[]? dependencies = null;
        if (compat.PackageDependencies != null)
        {
            var list = new List<ModPatchPackageDependency>(compat.PackageDependencies.Count);
            foreach (var dep in compat.PackageDependencies)
            {
                if (dep == null || string.IsNullOrWhiteSpace(dep.PackageId))
                {
                    throw new InvalidDataException("TargetCompatibility packageDependencies contains an entry with an empty packageId.");
                }
                list.Add(new ModPatchPackageDependency(
                    PackageId: dep.PackageId.Trim(),
                    MinVersion: TrimOrNull(dep.MinVersion),
                    MaxVersion: TrimOrNull(dep.MaxVersion),
                    Optional: dep.Optional));
            }
            if (list.Count > 0)
            {
                dependencies = list.ToArray();
            }
        }

        string[]? incompatibleIds = null;
        if (compat.IncompatiblePackageIds != null)
        {
            var list = new List<string>(compat.IncompatiblePackageIds.Count);
            foreach (string raw in compat.IncompatiblePackageIds)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    throw new InvalidDataException("TargetCompatibility incompatiblePackageIds contains an empty package ID.");
                }
                list.Add(raw.Trim());
            }
            if (list.Count > 0)
            {
                incompatibleIds = list.ToArray();
            }
        }

        return new ModPatchTargetCompatibility(
            MinUnityVersion: minVer,
            MaxUnityVersion: maxVer,
            ExactUnityVersions: exactVersions,
            RequiredTargetFiles: requiredFiles,
            PackageDependencies: dependencies,
            IncompatiblePackageIds: incompatibleIds);
    }

    private static IReadOnlyList<ModPatchStructuredEditTarget>? NormalizeStructuredEditList(
        IReadOnlyList<ModPatchStructuredEditTarget>? edits)
    {
        if (edits == null || edits.Count == 0)
        {
            return null;
        }

        var list = new List<ModPatchStructuredEditTarget>(edits.Count);
        foreach (var e in edits)
        {
            if (e == null)
            {
                throw new InvalidDataException("Structured edit list cannot contain a null item.");
            }
            list.Add(new ModPatchStructuredEditTarget(
                TargetSerializedFileName: TrimOrNull(e.TargetSerializedFileName),
                TargetPathId: e.TargetPathId,
                TargetClassId: e.TargetClassId,
                FieldPath: TrimOrNull(e.FieldPath),
                StructuredEditKind: TrimOrNull(e.StructuredEditKind),
                ExpectedOriginalObjectSha256: TrimOrNull(e.ExpectedOriginalObjectSha256),
                ExpectedNewObjectSha256: TrimOrNull(e.ExpectedNewObjectSha256)));
        }

        return list.ToArray();
    }

    private static string? TrimOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return value.Trim();
    }

    private static bool ContainsControlChars(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c == 0x7F)
            {
                return true;
            }
        }
        return false;
    }

    private static byte[] SerializeManifestBytes(ModPatchManifest manifest)
    {
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        return Utf8NoBom.GetBytes(json);
    }

    private static void ValidateMetadata(ModPatchMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (string.IsNullOrWhiteSpace(metadata.Id))
        {
            throw new ArgumentException("Mod metadata Id is required.", nameof(metadata));
        }
        if (string.IsNullOrWhiteSpace(metadata.Name))
        {
            throw new ArgumentException("Mod metadata Name is required.", nameof(metadata));
        }
        if (string.IsNullOrWhiteSpace(metadata.Version))
        {
            throw new ArgumentException("Mod metadata Version is required.", nameof(metadata));
        }
    }

    private static bool IsAddressablesCatalogFile(string normalizedRelativePath)
    {
        string fileName = Path.GetFileName(normalizedRelativePath);
        if (string.Equals(fileName, "catalog.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "catalog.bin", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return fileName.StartsWith("catalog_", StringComparison.OrdinalIgnoreCase)
            && (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
    }
}

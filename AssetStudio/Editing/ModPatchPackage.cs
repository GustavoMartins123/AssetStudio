#nullable enable
using System;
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

public sealed record ModPatchMetadata(
    string Id,
    string Name,
    string Version,
    string? Author = null,
    string? Description = null);

public sealed record ModPatchStagedFile(
    string RelativePath,
    string PatchedSourceFilePath,
    string? AssetSummary = null,
    bool IsCatalogUpdate = false);

public sealed record ModPatchFileEntry(
    string RelativePath,
    ModPatchFileOperation Operation,
    string PatchedSha256,
    long PatchedSize,
    string? OriginalSha256 = null,
    long? OriginalSize = null,
    string? AssetSummary = null,
    bool IsCatalogUpdate = false);

public sealed record ModPatchManifest(
    int SchemaVersion,
    string Id,
    string Name,
    string Version,
    string? Author,
    string? Description,
    DateTimeOffset CreatedUtc,
    string? TargetRootName,
    IReadOnlyList<ModPatchFileEntry> Entries);

/// <summary>
/// Creates and inspects schema-versioned non-destructive mod patch packages (.asmod ZIP archives
/// or unpacked patch directories) without modifying the target game directory.
/// </summary>
public static class ModPatchPackage
{
    public const int CurrentSchemaVersion = 1;
    public const string ManifestFileName = "mod-manifest.json";
    public const string FilesDirectoryName = "files";
    public const string DefaultPackageExtension = ".asmod";

    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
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
            var entry = new ModPatchFileEntry(
                RelativePath: normalizedRelative,
                Operation: operation,
                PatchedSha256: patchedSha256,
                PatchedSize: patchedSize,
                OriginalSha256: originalSha256,
                OriginalSize: originalSize,
                AssetSummary: summary,
                IsCatalogUpdate: staged.IsCatalogUpdate);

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
            Entries: prepared.Select(static p => p.Entry).ToArray());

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
    /// Reads and validates a mod patch manifest from either a .asmod/.zip archive or an unpacked patch directory.
    /// Validates schema version, path safety, hash format, and archive/directory payload entry completeness.
    /// </summary>
    public static ModPatchManifest ReadManifest(string packagePath)
    {
        return ReadManifestCore(packagePath, allowInvalidEntryPaths: false);
    }

    internal static ModPatchManifest ReadManifestCore(string packagePath, bool allowInvalidEntryPaths)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            throw new ArgumentException("Package path is required.", nameof(packagePath));
        }

        string fullPackagePath = Path.GetFullPath(packagePath);
        if (Directory.Exists(fullPackagePath))
        {
            return ReadManifestFromDirectory(fullPackagePath, allowInvalidEntryPaths);
        }

        if (File.Exists(fullPackagePath))
        {
            return ReadManifestFromZip(fullPackagePath, allowInvalidEntryPaths);
        }

        throw new FileNotFoundException($"Mod patch package not found: '{fullPackagePath}'.", fullPackagePath);
    }

    internal static bool TryNormalizeRelativePath(string? rawPath, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Relative path cannot be empty.";
            return false;
        }

        if (rawPath != rawPath.Trim())
        {
            error = $"Relative path '{rawPath}' cannot have leading or trailing whitespace.";
            return false;
        }

        if (rawPath.IndexOf(':') >= 0)
        {
            error = $"Relative path '{rawPath}' cannot contain drive letters or colons.";
            return false;
        }

        if (rawPath.StartsWith('/') || rawPath.StartsWith('\\') || Path.IsPathRooted(rawPath) || Path.IsPathFullyQualified(rawPath))
        {
            error = $"Relative path '{rawPath}' must not be rooted.";
            return false;
        }

        string candidate = rawPath.Replace('\\', '/');
        if (candidate.EndsWith('/'))
        {
            error = $"Relative path '{rawPath}' must point to a file, not a directory.";
            return false;
        }

        string[] segments = candidate.Split('/');
        if (segments.Length == 0)
        {
            error = "Relative path cannot be empty.";
            return false;
        }

        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0)
            {
                error = $"Relative path '{rawPath}' contains an empty path segment.";
                return false;
            }

            if (seg is "." or "..")
            {
                error = $"Relative path '{rawPath}' contains disallowed traversal segment '{seg}'.";
                return false;
            }

            if (seg != seg.Trim())
            {
                error = $"Relative path '{rawPath}' contains a segment with leading or trailing whitespace.";
                return false;
            }

            foreach (char ch in seg)
            {
                if (ch < 0x20 || ch is '<' or '>' or '"' or '|' or '?' or '*')
                {
                    error = $"Relative path '{rawPath}' contains invalid character '{ch}'.";
                    return false;
                }
            }
        }

        normalized = string.Join('/', segments);
        return true;
    }

    internal static string NormalizeAndValidateRelativePath(string? rawPath)
    {
        if (!TryNormalizeRelativePath(rawPath, out string normalized, out string? error))
        {
            throw new InvalidDataException(error ?? $"Invalid relative path '{rawPath}'.");
        }
        return normalized;
    }

    internal static string ResolvePathUnderRoot(string rootDirectory, string relativePath)
    {
        string normalized = NormalizeAndValidateRelativePath(relativePath);
        string fullRoot = Path.GetFullPath(rootDirectory);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        string combined = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, comparison) || string.Equals(combined, fullRoot, comparison))
        {
            throw new InvalidDataException($"Relative path '{relativePath}' escapes root directory '{fullRoot}'.");
        }

        return combined;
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

    internal static (string Sha256, long Size) ComputeStreamSha256AndSize(Stream stream)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            total += read;
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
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
            _ = ReadManifestFromZip(tempZipPath, allowInvalidEntryPaths: false);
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
            _ = ReadManifestFromDirectory(tempDir, allowInvalidEntryPaths: false);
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

    private static ModPatchManifest ReadManifestFromDirectory(string packageDir, bool allowInvalidEntryPaths)
    {
        string manifestPath = Path.Combine(packageDir, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new InvalidDataException($"Unpacked mod patch directory is missing '{ManifestFileName}': '{packageDir}'.");
        }

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);
        ModPatchManifest manifest = DeserializeAndValidateManifest(manifestBytes, allowInvalidEntryPaths);
        string filesRoot = Path.Combine(packageDir, FilesDirectoryName);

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

    private static ModPatchManifest ReadManifestFromZip(string zipPath, bool allowInvalidEntryPaths)
    {
        using var archive = OpenZipArchiveReadOnly(zipPath);

        ZipArchiveEntry? manifestEntry = null;
        var payloadEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var zipEntry in archive.Entries)
        {
            string entryFullName = zipEntry.FullName;

            // Ignore pure directory entries (trailing slash with zero length)
            if (entryFullName.EndsWith('/') && zipEntry.Length == 0)
            {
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

        byte[] manifestBytes;
        using (var ms = new MemoryStream())
        using (var es = manifestEntry.Open())
        {
            es.CopyTo(ms);
            manifestBytes = ms.ToArray();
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

    private static ModPatchManifest DeserializeAndValidateManifest(byte[] bytes, bool allowInvalidEntryPaths)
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

        if (manifest.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported mod patch manifest schema version {manifest.SchemaVersion}; expected {CurrentSchemaVersion}.");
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
        }

        return manifest;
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

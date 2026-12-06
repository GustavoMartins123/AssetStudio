using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio;
using K4os.Compression.LZ4;

namespace AssetStudio.Analysis
{
    public sealed class PortableSnapshotOptions
    {
        public bool IncludeContentHashes { get; set; } = true;
        public string? ReadProfile { get; set; }
        public bool CaseSensitivePaths { get; set; } = OperatingSystem.IsLinux();
        public bool IncludeResourceFiles { get; set; } = true;
        public DateTimeOffset? CreatedUtcOverride { get; set; }
    }

    public sealed class PortableSnapshotFileEntry
    {
        public string RelativePath { get; init; } = string.Empty;
        public long FileSize { get; init; }
        public string FileSha256 { get; init; } = string.Empty;
        public string UnityVersion { get; init; } = string.Empty;
        public uint FormatVersion { get; init; }
        public string ContainerKind { get; init; } = string.Empty;
        public int ObjectCount { get; init; }
        public bool? HasTypeTrees { get; init; }
        public string? CompressionKind { get; init; }
    }

    public sealed class PortableSnapshotAssetEntry
    {
        public string RelativeFilePath { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public long PathId { get; init; }
        public ClassIDType Type { get; init; }
        public string Name { get; init; } = string.Empty;
        public string ContainerPath { get; init; } = string.Empty;
        public long ByteSize { get; init; }
        public string StructuralFingerprint { get; init; } = string.Empty;
        public string? ContentHash { get; init; }
    }

    public sealed class PortableBuildSnapshot
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
        public string EngineVersion { get; init; } = string.Empty;
        public string ReadProfile { get; init; } = string.Empty;
        public bool IncludesContentHashes { get; init; }
        public string SnapshotId { get; init; } = string.Empty;
        public IReadOnlyList<PortableSnapshotFileEntry> Files { get; init; } = Array.Empty<PortableSnapshotFileEntry>();
        public IReadOnlyList<PortableSnapshotAssetEntry> Assets { get; init; } = Array.Empty<PortableSnapshotAssetEntry>();
    }

    public sealed class SnapshotIncrementalStats
    {
        public int ReusedFilesCount { get; init; }
        public int RecomputedFilesCount { get; init; }
        public int RemovedFilesCount { get; init; }
        public int ReusedAssetsCount { get; init; }
        public int RecomputedAssetsCount { get; init; }
    }

    public sealed class PortableSnapshotValidationResult
    {
        public PortableSnapshotValidationResult(IReadOnlyList<string> errors)
        {
            Errors = errors ?? Array.Empty<string>();
        }

        public bool IsValid => Errors.Count == 0;
        public IReadOnlyList<string> Errors { get; }

        public void ThrowIfInvalid()
        {
            if (!IsValid)
            {
                throw new InvalidDataException("Portable build snapshot validation failed: " + string.Join("; ", Errors));
            }
        }
    }

    public static class PortableBuildSnapshotBuilder
    {
        private const int Sha256BufferSize = 128 * 1024;
        private const int MaxProbeBlocksInfoBytes = 32 * 1024 * 1024;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Converters = { new JsonStringEnumConverter() }
        };

        public static PortableBuildSnapshot Create(
            IEnumerable<PortableSnapshotFileEntry> files,
            IEnumerable<PortableSnapshotAssetEntry> assets,
            bool includesContentHashes,
            string? engineVersion = null,
            string? readProfile = null,
            DateTimeOffset? createdUtc = null)
        {
            ArgumentNullException.ThrowIfNull(files);
            ArgumentNullException.ThrowIfNull(assets);

            var sortedFiles = SortFiles(files);
            var sortedAssets = SortAssets(assets);
            var resolvedEngineVersion = string.IsNullOrWhiteSpace(engineVersion)
                ? InferEngineVersion(sortedFiles)
                : engineVersion.Trim();
            var resolvedProfile = ResolveReadProfile(readProfile, includesContentHashes);
            var snapshotId = ComputeSnapshotId(
                PortableBuildSnapshot.CurrentSchemaVersion,
                resolvedEngineVersion,
                resolvedProfile,
                includesContentHashes,
                sortedFiles,
                sortedAssets);

            var snapshot = new PortableBuildSnapshot
            {
                SchemaVersion = PortableBuildSnapshot.CurrentSchemaVersion,
                CreatedUtc = createdUtc ?? DateTimeOffset.UtcNow,
                EngineVersion = resolvedEngineVersion,
                ReadProfile = resolvedProfile,
                IncludesContentHashes = includesContentHashes,
                SnapshotId = snapshotId,
                Files = sortedFiles,
                Assets = sortedAssets
            };

            EnsureValid(snapshot);
            return snapshot;
        }

        public static PortableBuildSnapshot CreateFromDirectory(
            string rootDirectory,
            PortableSnapshotOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ValidateRootDirectory(rootDirectory);
            options ??= new PortableSnapshotOptions();

            var rootFullPath = TrimTrailingDirectorySeparators(Path.GetFullPath(rootDirectory));
            var scannedFiles = ScanRelevantFiles(rootFullPath, options, cancellationToken);

            var files = new List<PortableSnapshotFileEntry>(scannedFiles.Count);
            var assets = new List<PortableSnapshotAssetEntry>();

            foreach (var candidate in scannedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileSha256 = ComputeFileSha256(candidate.FullPath, cancellationToken);
                var (fileEntry, fileAssets) = InspectPhysicalFile(
                    candidate.FullPath,
                    candidate.RelativePath,
                    candidate.Info,
                    fileSha256,
                    options.IncludeContentHashes,
                    cancellationToken);

                files.Add(fileEntry);
                assets.AddRange(fileAssets);
            }

            return Create(
                files,
                assets,
                options.IncludeContentHashes,
                engineVersion: null,
                readProfile: options.ReadProfile,
                createdUtc: options.CreatedUtcOverride);
        }

        public static PortableBuildSnapshot CreateFromLoadedManager(
            AssetsManager manager,
            string rootDirectory,
            PortableSnapshotOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(manager);
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
            }

            options ??= new PortableSnapshotOptions();
            var rootFullPath = TrimTrailingDirectorySeparators(Path.GetFullPath(rootDirectory));

            var filesByRelativePath = new Dictionary<string, List<SerializedFile>>(StringComparer.Ordinal);
            var physicalPathByRelative = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var sf in manager.assetsFileList)
            {
                if (sf == null)
                {
                    continue;
                }

                var sourcePath = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : sf.fullName;
                var relativePath = NormalizeRelativePath(rootFullPath, sourcePath);
                if (!filesByRelativePath.TryGetValue(relativePath, out var list))
                {
                    list = new List<SerializedFile>(1);
                    filesByRelativePath[relativePath] = list;
                    physicalPathByRelative[relativePath] = sourcePath;
                }

                list.Add(sf);
            }

            var fileEntries = new List<PortableSnapshotFileEntry>(filesByRelativePath.Count);
            var assetEntries = new List<PortableSnapshotAssetEntry>();

            foreach (var (relativePath, serializedFiles) in filesByRelativePath.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
            {
                var sourcePath = physicalPathByRelative[relativePath];
                var fileExists = !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath);

                long fileSize = 0;
                string fileSha256 = string.Empty;
                string containerKind = "SerializedFile";
                string? compressionKind = null;

                if (fileExists)
                {
                    var fi = new FileInfo(sourcePath);
                    fileSize = fi.Length;
                    fileSha256 = ComputeFileSha256(sourcePath, CancellationToken.None);
                    ProbeContainerMetadata(sourcePath, fileSize, out containerKind, out compressionKind, out _, out _);
                }
                else
                {
                    fileSize = serializedFiles.Sum(static sf => sf.header?.m_FileSize ?? 0L);
                }

                var fileAssets = ExtractAssetsFromSerializedFiles(
                    serializedFiles,
                    relativePath,
                    options.IncludeContentHashes,
                    CancellationToken.None);

                var unityVersion = serializedFiles
                    .Select(static sf => sf.unityVersion)
                    .FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
                var formatVersion = serializedFiles
                    .Select(static sf => (uint)(sf.header?.m_Version ?? 0))
                    .FirstOrDefault(static v => v > 0);
                var hasTypeTrees = DetermineHasTypeTrees(serializedFiles);

                fileEntries.Add(new PortableSnapshotFileEntry
                {
                    RelativePath = relativePath,
                    FileSize = fileSize,
                    FileSha256 = fileSha256,
                    UnityVersion = unityVersion,
                    FormatVersion = formatVersion,
                    ContainerKind = containerKind,
                    ObjectCount = fileAssets.Count,
                    HasTypeTrees = hasTypeTrees,
                    CompressionKind = compressionKind
                });

                assetEntries.AddRange(fileAssets);
            }

            return Create(
                fileEntries,
                assetEntries,
                options.IncludeContentHashes,
                engineVersion: null,
                readProfile: options.ReadProfile,
                createdUtc: options.CreatedUtcOverride);
        }

        public static (PortableBuildSnapshot Snapshot, SnapshotIncrementalStats Stats) UpdateIncremental(
            PortableBuildSnapshot previous,
            string rootDirectory,
            PortableSnapshotOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(previous);
            EnsureValid(previous);
            ValidateRootDirectory(rootDirectory);

            options ??= new PortableSnapshotOptions();
            var rootFullPath = TrimTrailingDirectorySeparators(Path.GetFullPath(rootDirectory));
            var scannedFiles = ScanRelevantFiles(rootFullPath, options, cancellationToken);

            var pathComparer = options.CaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var previousFileByPath = new Dictionary<string, PortableSnapshotFileEntry>(previous.Files.Count, pathComparer);
            foreach (var file in previous.Files)
            {
                previousFileByPath[file.RelativePath] = file;
            }

            var previousAssetsByFile = new Dictionary<string, List<PortableSnapshotAssetEntry>>(previous.Files.Count, StringComparer.Ordinal);
            foreach (var asset in previous.Assets)
            {
                if (!previousAssetsByFile.TryGetValue(asset.RelativeFilePath, out var list))
                {
                    list = new List<PortableSnapshotAssetEntry>();
                    previousAssetsByFile[asset.RelativeFilePath] = list;
                }

                list.Add(asset);
            }

            var currentHashes = new List<(ScannedCandidate Candidate, string Sha256)>(scannedFiles.Count);
            var currentPathSet = new HashSet<string>(pathComparer);
            foreach (var candidate in scannedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentPathSet.Add(candidate.RelativePath);
                var sha256 = ComputeFileSha256(candidate.FullPath, cancellationToken);
                currentHashes.Add((candidate, sha256));
            }

            var removedResourcePaths = new List<string>();
            int removedFilesCount = 0;
            foreach (var prevFile in previous.Files)
            {
                if (!currentPathSet.Contains(prevFile.RelativePath))
                {
                    removedFilesCount++;
                    if (IsStreamedResourcePath(prevFile.RelativePath, prevFile.ContainerKind))
                    {
                        removedResourcePaths.Add(prevFile.RelativePath);
                    }
                }
            }

            var canReuseFromPrevious = previous.IncludesContentHashes == options.IncludeContentHashes;
            var initialReuseFlags = new bool[currentHashes.Count];
            var changedResourcePaths = new List<string>(removedResourcePaths);

            for (int i = 0; i < currentHashes.Count; i++)
            {
                var (candidate, sha256) = currentHashes[i];
                bool matchesPrevious = canReuseFromPrevious
                    && previousFileByPath.TryGetValue(candidate.RelativePath, out var prevFile)
                    && string.Equals(prevFile.RelativePath, candidate.RelativePath, StringComparison.Ordinal)
                    && prevFile.FileSize == candidate.Info.Size
                    && !string.IsNullOrEmpty(prevFile.FileSha256)
                    && string.Equals(prevFile.FileSha256, sha256, StringComparison.Ordinal);

                initialReuseFlags[i] = matchesPrevious;
                if (!matchesPrevious && IsStreamedResourcePath(candidate.RelativePath, candidate.Info.Kind == ProjectFileKind.ResourceFile ? "ResourceFile" : string.Empty))
                {
                    changedResourcePaths.Add(candidate.RelativePath);
                }
            }

            // If content hashing is enabled and a sibling .resS/.resource file changed, invalidate any loose
            // SerializedFile in the same directory whose companion resource changed so streamed hashes refresh.
            if (options.IncludeContentHashes && changedResourcePaths.Count > 0)
            {
                for (int i = 0; i < currentHashes.Count; i++)
                {
                    if (!initialReuseFlags[i])
                    {
                        continue;
                    }

                    var candidate = currentHashes[i].Candidate;
                    if (candidate.Info.Kind == ProjectFileKind.SerializedFile
                        && HasMatchingChangedCompanionResource(candidate.RelativePath, changedResourcePaths, pathComparer))
                    {
                        initialReuseFlags[i] = false;
                    }
                }
            }

            var files = new List<PortableSnapshotFileEntry>(currentHashes.Count);
            var assets = new List<PortableSnapshotAssetEntry>();
            int reusedFilesCount = 0;
            int recomputedFilesCount = 0;
            int reusedAssetsCount = 0;
            int recomputedAssetsCount = 0;

            for (int i = 0; i < currentHashes.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (candidate, sha256) = currentHashes[i];

                if (initialReuseFlags[i])
                {
                    var prevFile = previousFileByPath[candidate.RelativePath];
                    files.Add(prevFile);
                    reusedFilesCount++;

                    if (previousAssetsByFile.TryGetValue(prevFile.RelativePath, out var prevAssets))
                    {
                        assets.AddRange(prevAssets);
                        reusedAssetsCount += prevAssets.Count;
                    }
                }
                else
                {
                    var (fileEntry, fileAssets) = InspectPhysicalFile(
                        candidate.FullPath,
                        candidate.RelativePath,
                        candidate.Info,
                        sha256,
                        options.IncludeContentHashes,
                        cancellationToken);

                    files.Add(fileEntry);
                    assets.AddRange(fileAssets);
                    recomputedFilesCount++;
                    recomputedAssetsCount += fileAssets.Count;
                }
            }

            var snapshot = Create(
                files,
                assets,
                options.IncludeContentHashes,
                engineVersion: null,
                readProfile: options.ReadProfile,
                createdUtc: options.CreatedUtcOverride);

            var stats = new SnapshotIncrementalStats
            {
                ReusedFilesCount = reusedFilesCount,
                RecomputedFilesCount = recomputedFilesCount,
                RemovedFilesCount = removedFilesCount,
                ReusedAssetsCount = reusedAssetsCount,
                RecomputedAssetsCount = recomputedAssetsCount
            };

            return (snapshot, stats);
        }

        public static PortableSnapshotValidationResult ValidateIntegrity(PortableBuildSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            var errors = new List<string>();

            if (snapshot.SchemaVersion != PortableBuildSnapshot.CurrentSchemaVersion)
            {
                errors.Add($"Unsupported schema version {snapshot.SchemaVersion}; expected {PortableBuildSnapshot.CurrentSchemaVersion}.");
            }

            if (snapshot.Files == null)
            {
                errors.Add("Snapshot Files collection is null.");
            }

            if (snapshot.Assets == null)
            {
                errors.Add("Snapshot Assets collection is null.");
            }

            if (errors.Count > 0)
            {
                return new PortableSnapshotValidationResult(errors);
            }

            var seenFiles = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Files!.Count; i++)
            {
                var file = snapshot.Files[i];
                if (file == null)
                {
                    errors.Add($"File entry at index {i} is null.");
                    continue;
                }

                if (!TryValidatePortableRelativePath(file.RelativePath, out var pathError))
                {
                    errors.Add($"File entry '{file.RelativePath}' has invalid relative path: {pathError}");
                }
                else if (!seenFiles.Add(file.RelativePath))
                {
                    errors.Add($"Duplicate file RelativePath '{file.RelativePath}'.");
                }

                if (file.FileSize < 0)
                {
                    errors.Add($"File entry '{file.RelativePath}' has negative FileSize ({file.FileSize}).");
                }

                if (file.ObjectCount < 0)
                {
                    errors.Add($"File entry '{file.RelativePath}' has negative ObjectCount ({file.ObjectCount}).");
                }

                if (!string.IsNullOrEmpty(file.FileSha256) && !IsValidSha256Hex(file.FileSha256))
                {
                    errors.Add($"File entry '{file.RelativePath}' has invalid FileSha256 '{file.FileSha256}'.");
                }
            }

            var seenAssets = new HashSet<(string RelativeFilePath, string SerializedFileName, long PathId)>();
            for (int i = 0; i < snapshot.Assets!.Count; i++)
            {
                var asset = snapshot.Assets[i];
                if (asset == null)
                {
                    errors.Add($"Asset entry at index {i} is null.");
                    continue;
                }

                if (!TryValidatePortableRelativePath(asset.RelativeFilePath, out var pathError))
                {
                    errors.Add($"Asset entry (PathId={asset.PathId}) has invalid RelativeFilePath '{asset.RelativeFilePath}': {pathError}");
                }

                if (!string.IsNullOrEmpty(asset.ContainerPath) && ContainsForbiddenAbsoluteOrTraversalMarkers(asset.ContainerPath))
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has non-portable ContainerPath '{asset.ContainerPath}'.");
                }

                if (!string.IsNullOrEmpty(asset.SerializedFileName) && ContainsForbiddenFileNameCharacters(asset.SerializedFileName))
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has non-portable SerializedFileName '{asset.SerializedFileName}'.");
                }

                var key = (
                    RelativeFilePath: asset.RelativeFilePath ?? string.Empty,
                    SerializedFileName: asset.SerializedFileName ?? string.Empty,
                    PathId: asset.PathId);
                if (!seenAssets.Add(key))
                {
                    errors.Add($"Duplicate asset key ({key.RelativeFilePath}, {key.SerializedFileName}, {key.PathId}).");
                }

                if (asset.ByteSize < 0)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has negative ByteSize ({asset.ByteSize}).");
                }

                if (string.IsNullOrWhiteSpace(asset.StructuralFingerprint))
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) is missing StructuralFingerprint.");
                }

                if (!snapshot.IncludesContentHashes && asset.ContentHash != null)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) contains ContentHash when IncludesContentHashes is false.");
                }

                if (asset.ContentHash != null && !IsValidSha256Hex(asset.ContentHash))
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has invalid ContentHash '{asset.ContentHash}'.");
                }
            }

            if (string.IsNullOrWhiteSpace(snapshot.SnapshotId))
            {
                errors.Add("SnapshotId is missing.");
            }
            else if (errors.Count == 0)
            {
                var expectedId = ComputeSnapshotId(
                    snapshot.SchemaVersion,
                    snapshot.EngineVersion ?? string.Empty,
                    snapshot.ReadProfile ?? string.Empty,
                    snapshot.IncludesContentHashes,
                    SortFiles(snapshot.Files),
                    SortAssets(snapshot.Assets));

                if (!string.Equals(snapshot.SnapshotId, expectedId, StringComparison.Ordinal))
                {
                    errors.Add($"SnapshotId digest mismatch: recorded '{snapshot.SnapshotId}', computed '{expectedId}'.");
                }
            }

            return new PortableSnapshotValidationResult(errors);
        }

        public static void EnsureValid(PortableBuildSnapshot snapshot)
        {
            ValidateIntegrity(snapshot).ThrowIfInvalid();
        }

        public static string ToJson(PortableBuildSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            EnsureValid(snapshot);
            return JsonSerializer.Serialize(snapshot, JsonOptions);
        }

        public static PortableBuildSnapshot FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("Portable build snapshot JSON must not be empty.");
            }

            PortableBuildSnapshot? snapshot;
            try
            {
                snapshot = JsonSerializer.Deserialize<PortableBuildSnapshot>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Portable build snapshot JSON is malformed: {ex.Message}", ex);
            }

            if (snapshot == null)
            {
                throw new InvalidDataException("Portable build snapshot JSON deserialized to null.");
            }

            EnsureValid(snapshot);
            return snapshot;
        }

        public static bool TryValidatePortableRelativePath(string? relativePath, out string error)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                error = "path is empty or whitespace";
                return false;
            }

            for (int i = 0; i < relativePath.Length; i++)
            {
                char ch = relativePath[i];
                if (ch < 0x20 || ch == '\0')
                {
                    error = "path contains control or NUL characters";
                    return false;
                }
            }

            if (relativePath.IndexOf('\\') >= 0)
            {
                error = "path must use POSIX forward slashes ('/') without backslashes";
                return false;
            }

            if (relativePath.StartsWith('/'))
            {
                error = "absolute POSIX or UNC paths are forbidden";
                return false;
            }

            if (relativePath.EndsWith('/'))
            {
                error = "path must not end with a trailing slash";
                return false;
            }

            if (relativePath.Equals("~", StringComparison.Ordinal) || relativePath.StartsWith("~/", StringComparison.Ordinal))
            {
                error = "user home directory paths are forbidden";
                return false;
            }

            if (relativePath.Length >= 2 && char.IsLetter(relativePath[0]) && relativePath[1] == ':')
            {
                error = "Windows drive-letter paths are forbidden";
                return false;
            }

            if (relativePath.Contains("://", StringComparison.Ordinal))
            {
                error = "URI scheme paths are forbidden";
                return false;
            }

            var segments = relativePath.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Length == 0)
                {
                    error = "path contains an empty segment ('//')";
                    return false;
                }

                if (segment == "." || segment == "..")
                {
                    error = $"path contains traversal segment '{segment}'";
                    return false;
                }

                if (i == 0 && segment.Contains(':'))
                {
                    error = "first path segment contains a drive or device separator (':')";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        public static string NormalizeRelativePath(string rootDirectory, string filePath)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
            }

            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            var fullRoot = TrimTrailingDirectorySeparators(Path.GetFullPath(rootDirectory));
            var fullFile = Path.GetFullPath(filePath);
            var relative = Path.GetRelativePath(fullRoot, fullFile);
            var posix = relative.Replace('\\', '/');

            if (!TryValidatePortableRelativePath(posix, out var error))
            {
                throw new InvalidDataException($"Path '{filePath}' cannot be represented as a portable relative path under '{rootDirectory}': {error}");
            }

            return posix;
        }

        public static string ComputeSnapshotId(
            int schemaVersion,
            string engineVersion,
            string readProfile,
            bool includesContentHashes,
            IReadOnlyList<PortableSnapshotFileEntry> sortedFiles,
            IReadOnlyList<PortableSnapshotAssetEntry> sortedAssets)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendField(hash, "AssetStudio.PortableBuildSnapshot.v1");
            AppendField(hash, schemaVersion.ToString(CultureInfo.InvariantCulture));
            AppendField(hash, engineVersion ?? string.Empty);
            AppendField(hash, readProfile ?? string.Empty);
            AppendField(hash, includesContentHashes ? "1" : "0");

            AppendField(hash, sortedFiles.Count.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < sortedFiles.Count; i++)
            {
                var f = sortedFiles[i];
                AppendField(hash, "F");
                AppendField(hash, f.RelativePath);
                AppendField(hash, f.FileSize.ToString(CultureInfo.InvariantCulture));
                AppendField(hash, f.FileSha256);
                AppendField(hash, f.UnityVersion);
                AppendField(hash, f.FormatVersion.ToString(CultureInfo.InvariantCulture));
                AppendField(hash, f.ContainerKind);
                AppendField(hash, f.ObjectCount.ToString(CultureInfo.InvariantCulture));
                AppendField(hash, f.HasTypeTrees.HasValue ? (f.HasTypeTrees.Value ? "1" : "0") : "");
                AppendField(hash, f.CompressionKind ?? string.Empty);
            }

            AppendField(hash, sortedAssets.Count.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < sortedAssets.Count; i++)
            {
                var a = sortedAssets[i];
                AppendField(hash, "A");
                AppendField(hash, a.RelativeFilePath);
                AppendField(hash, a.SerializedFileName);
                AppendField(hash, a.PathId.ToString(CultureInfo.InvariantCulture));
                AppendField(hash, ((int)a.Type).ToString(CultureInfo.InvariantCulture));
                AppendField(hash, a.Name);
                AppendField(hash, a.ContainerPath);
                AppendField(hash, a.ByteSize.ToString(CultureInfo.InvariantCulture));
                AppendField(hash, a.StructuralFingerprint);
                AppendField(hash, a.ContentHash ?? string.Empty);
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private readonly record struct ScannedCandidate(string FullPath, string RelativePath, ScannedFileInfo Info);

        private static List<ScannedCandidate> ScanRelevantFiles(
            string rootFullPath,
            PortableSnapshotOptions options,
            CancellationToken cancellationToken)
        {
            var scan = ProjectScanner.ScanFolder(rootFullPath, cancellationToken);
            var candidates = new List<ScannedCandidate>(scan.Files.Count);

            for (int i = 0; i < scan.Files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = scan.Files[i];
                if (info == null || !SQLiteProjectIndexCache.IsIndexRelevantScanFile(info))
                {
                    continue;
                }

                if (!options.IncludeResourceFiles && info.Kind == ProjectFileKind.ResourceFile)
                {
                    continue;
                }

                var relativePath = NormalizeRelativePath(rootFullPath, info.Path);
                candidates.Add(new ScannedCandidate(info.Path, relativePath, info));
            }

            candidates.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
            return candidates;
        }

        private static (PortableSnapshotFileEntry FileEntry, List<PortableSnapshotAssetEntry> Assets) InspectPhysicalFile(
            string fullPath,
            string relativePath,
            ScannedFileInfo scanInfo,
            string fileSha256,
            bool includeContentHashes,
            CancellationToken cancellationToken)
        {
            ProbeContainerMetadata(fullPath, scanInfo.Size, out var containerKind, out var compressionKind, out var bundleVersion, out var bundleUnityVersion);

            if (string.IsNullOrEmpty(containerKind))
            {
                containerKind = MapContainerKind(scanInfo);
            }

            if (scanInfo.Kind == ProjectFileKind.ResourceFile || scanInfo.Kind == ProjectFileKind.Encrypted)
            {
                var nonContainerEntry = new PortableSnapshotFileEntry
                {
                    RelativePath = relativePath,
                    FileSize = scanInfo.Size,
                    FileSha256 = fileSha256,
                    UnityVersion = bundleUnityVersion ?? scanInfo.BundleUnityVersion ?? string.Empty,
                    FormatVersion = bundleVersion != 0 ? bundleVersion : scanInfo.BundleVersion,
                    ContainerKind = containerKind,
                    ObjectCount = 0,
                    HasTypeTrees = null,
                    CompressionKind = compressionKind
                };
                return (nonContainerEntry, new List<PortableSnapshotAssetEntry>(0));
            }

            var fileAssets = new List<PortableSnapshotAssetEntry>();
            string unityVersion = bundleUnityVersion ?? scanInfo.BundleUnityVersion ?? string.Empty;
            uint formatVersion = bundleVersion != 0 ? bundleVersion : scanInfo.BundleVersion;
            bool? hasTypeTrees = null;

            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false
            };

            try
            {
                manager.LoadFiles(new[] { fullPath }, cancellationToken);
                if (manager.assetsFileList.Count > 0)
                {
                    var loadedFiles = manager.assetsFileList;
                    fileAssets = ExtractAssetsFromSerializedFiles(loadedFiles, relativePath, includeContentHashes, cancellationToken);

                    var sfUnityVersion = loadedFiles
                        .Select(static sf => sf.unityVersion)
                        .FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
                    if (!string.IsNullOrWhiteSpace(sfUnityVersion))
                    {
                        unityVersion = sfUnityVersion;
                    }

                    var sfFormatVersion = loadedFiles
                        .Select(static sf => (uint)(sf.header?.m_Version ?? 0))
                        .FirstOrDefault(static v => v > 0);
                    if (sfFormatVersion > 0)
                    {
                        formatVersion = sfFormatVersion;
                    }

                    hasTypeTrees = DetermineHasTypeTrees(loadedFiles);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or EndOfStreamException)
            {
                // Preserve the file manifest entry even if an individual container cannot be decoded cleanly.
            }

            var entry = new PortableSnapshotFileEntry
            {
                RelativePath = relativePath,
                FileSize = scanInfo.Size,
                FileSha256 = fileSha256,
                UnityVersion = unityVersion,
                FormatVersion = formatVersion,
                ContainerKind = containerKind,
                ObjectCount = fileAssets.Count,
                HasTypeTrees = hasTypeTrees,
                CompressionKind = compressionKind
            };

            return (entry, fileAssets);
        }

        private static List<PortableSnapshotAssetEntry> ExtractAssetsFromSerializedFiles(
            IReadOnlyList<SerializedFile> serializedFiles,
            string relativeFilePath,
            bool includeContentHashes,
            CancellationToken cancellationToken)
        {
            var results = new List<PortableSnapshotAssetEntry>();
            var orderedFiles = serializedFiles
                .OrderBy(static sf => sf.fileName ?? string.Empty, StringComparer.Ordinal)
                .ToList();

            foreach (var sf in orderedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var serializedFileName = sf.fileName ?? string.Empty;

                using var localReader = sf.reader.Clone();
                var containerMap = ExtractLocalContainerMap(sf, localReader);

                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var info = sf.m_Objects[i];
                    var type = ClassIDTypeHelper.FromClassId(info.classID);
                    var objectReader = new ObjectReader(localReader, sf, info);

                    Object? parsedObj = null;
                    if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(info.m_PathID, out var existingObj))
                    {
                        parsedObj = existingObj;
                    }
                    else
                    {
                        try
                        {
                            objectReader.Reset();
                            parsedObj = AssetsManager.CreateObjectFromReader(objectReader);
                        }
                        catch
                        {
                            parsedObj = null;
                        }
                    }

                    var name = ResolveObjectName(parsedObj, objectReader);
                    containerMap.TryGetValue(info.m_PathID, out var containerPath);
                    containerPath ??= string.Empty;

                    var structuralFingerprint = ComputeStructuralFingerprint(type, info, parsedObj);
                    string? contentHash = null;
                    if (includeContentHashes)
                    {
                        contentHash = ComputeAssetContentHash(localReader, sf, info, parsedObj);
                    }

                    results.Add(new PortableSnapshotAssetEntry
                    {
                        RelativeFilePath = relativeFilePath,
                        SerializedFileName = serializedFileName,
                        PathId = info.m_PathID,
                        Type = type,
                        Name = name,
                        ContainerPath = containerPath,
                        ByteSize = info.byteSize,
                        StructuralFingerprint = structuralFingerprint,
                        ContentHash = contentHash
                    });
                }
            }

            return results;
        }

        private static Dictionary<long, string> ExtractLocalContainerMap(SerializedFile sf, FileReader localReader)
        {
            var map = new Dictionary<long, string>();

            static void Record(Dictionary<long, string> target, long pathId, string rawContainer)
            {
                var normalized = NormalizeContainerPath(rawContainer);
                if (string.IsNullOrEmpty(normalized))
                {
                    return;
                }

                if (!target.TryGetValue(pathId, out var existing)
                    || string.CompareOrdinal(normalized, existing) < 0)
                {
                    target[pathId] = normalized;
                }
            }

            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                var type = ClassIDTypeHelper.FromClassId(info.classID);
                if (type != ClassIDType.AssetBundle && type != ClassIDType.ResourceManager)
                {
                    continue;
                }

                try
                {
                    Object? obj = null;
                    if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(info.m_PathID, out var existing))
                    {
                        obj = existing;
                    }
                    else
                    {
                        var reader = new ObjectReader(localReader, sf, info);
                        reader.Reset();
                        obj = AssetsManager.CreateObjectFromReader(reader);
                    }

                    if (obj is AssetBundle bundle && bundle.m_Container != null)
                    {
                        foreach (var entry in bundle.m_Container)
                        {
                            var assetPtr = entry.Value?.asset;
                            if (assetPtr != null && !assetPtr.IsNull && assetPtr.m_FileID == 0)
                            {
                                Record(map, assetPtr.m_PathID, entry.Key);
                            }
                        }
                    }
                    else if (obj is ResourceManager rm && rm.m_Container != null)
                    {
                        foreach (var entry in rm.m_Container)
                        {
                            if (entry.Value != null && !entry.Value.IsNull && entry.Value.m_FileID == 0)
                            {
                                Record(map, entry.Value.m_PathID, entry.Key);
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore malformed container objects while collecting optional container paths.
                }
            }

            return map;
        }

        private static string NormalizeContainerPath(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var normalized = value.Trim().Replace('\\', '/').TrimStart('/');
            return ContainsForbiddenAbsoluteOrTraversalMarkers(normalized) ? string.Empty : normalized;
        }

        private static string ResolveObjectName(Object? obj, ObjectReader reader)
        {
            if (obj is Shader shader)
            {
                if (!string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name))
                {
                    return shader.m_ParsedForm.m_Name;
                }

                return shader.m_Name ?? string.Empty;
            }

            if (obj is NamedObject named)
            {
                return named.m_Name ?? string.Empty;
            }

            if (obj is GameObject go)
            {
                return go.m_Name ?? string.Empty;
            }

            if (obj is MonoBehaviour mb)
            {
                return mb.m_Name ?? string.Empty;
            }

            if (obj is ResourceManager)
            {
                return "ResourceManager";
            }

            try
            {
                return AssetHandle.TryReadObjectName(reader) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ComputeStructuralFingerprint(ClassIDType type, ObjectInfo info, Object? obj)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendField(hash, "struct-v1");
            AppendField(hash, ((int)type).ToString(CultureInfo.InvariantCulture));
            AppendField(hash, type.ToString());

            switch (obj)
            {
                case Texture2D tex:
                    AppendField(hash, "Texture2D");
                    AppendField(hash, tex.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)tex.m_TextureFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_MipCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_MipMap ? "1" : "0");
                    AppendField(hash, tex.m_ImageCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_TextureDimension.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_ColorSpace.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_IsReadable ? "1" : "0");
                    AppendField(hash, tex.m_StreamingMipmaps ? "1" : "0");
                    AppendField(hash, (tex.image_data?.Size ?? 0).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (tex.m_StreamData?.size ?? 0u).ToString(CultureInfo.InvariantCulture));
                    if (tex.m_TextureSettings != null)
                    {
                        AppendField(hash, tex.m_TextureSettings.m_FilterMode.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, tex.m_TextureSettings.m_Aniso.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, tex.m_TextureSettings.m_WrapMode.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, tex.m_TextureSettings.m_WrapV.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, tex.m_TextureSettings.m_WrapW.ToString(CultureInfo.InvariantCulture));
                    }
                    break;

                case Texture2DArray texArray:
                    AppendField(hash, "Texture2DArray");
                    AppendField(hash, texArray.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_Depth.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)texArray.m_TextureFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_MipCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_ColorSpace.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_DataSize.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_IsReadable ? "1" : "0");
                    AppendField(hash, (texArray.image_data?.Size ?? 0).ToString(CultureInfo.InvariantCulture));
                    break;

                case Cubemap cubemap:
                    AppendField(hash, "Cubemap");
                    AppendField(hash, cubemap.Image.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, cubemap.Image.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)cubemap.Image.m_TextureFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, cubemap.Image.m_MipCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, cubemap.Image.m_ImageCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, cubemap.Image.m_ColorSpace.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (cubemap.Image.image_data?.Size ?? 0).ToString(CultureInfo.InvariantCulture));
                    break;

                case Mesh mesh:
                    AppendField(hash, "Mesh");
                    var vertexCount = mesh.m_VertexCount > 0
                        ? mesh.m_VertexCount
                        : (int)(mesh.m_VertexData?.m_VertexCount ?? 0);
                    AppendField(hash, vertexCount.ToString(CultureInfo.InvariantCulture));
                    var subMeshes = mesh.m_SubMeshes ?? Array.Empty<SubMesh>();
                    AppendField(hash, subMeshes.Length.ToString(CultureInfo.InvariantCulture));
                    for (int i = 0; i < subMeshes.Length; i++)
                    {
                        var sm = subMeshes[i];
                        AppendField(hash, sm.firstByte.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, sm.indexCount.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ((int)sm.topology).ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, sm.firstVertex.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, sm.vertexCount.ToString(CultureInfo.InvariantCulture));
                    }

                    var channels = mesh.m_VertexData?.m_Channels ?? Array.Empty<ChannelInfo>();
                    AppendField(hash, channels.Length.ToString(CultureInfo.InvariantCulture));
                    for (int i = 0; i < channels.Length; i++)
                    {
                        var ch = channels[i];
                        AppendField(hash, ch.stream.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ch.offset.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ch.format.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ch.dimension.ToString(CultureInfo.InvariantCulture));
                    }

                    AppendField(hash, (mesh.m_BindPose?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (mesh.m_Shapes?.shapes?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (mesh.m_VertexData?.m_DataSize?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (mesh.m_StreamData?.size ?? 0u).ToString(CultureInfo.InvariantCulture));
                    break;

                case AudioClip clip:
                    AppendField(hash, "AudioClip");
                    AppendField(hash, clip.m_Channels.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, clip.m_Frequency.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, clip.m_BitsPerSample.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, BitConverter.SingleToInt32Bits(clip.m_Length).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, clip.m_LoadType.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)clip.m_CompressionFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)clip.m_Type).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, clip.m_Size.ToString(CultureInfo.InvariantCulture));
                    break;

                case VideoClip video:
                    AppendField(hash, "VideoClip");
                    AppendField(hash, video.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, video.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, video.m_FrameCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, BitConverter.DoubleToInt64Bits(video.m_FrameRate).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, video.m_Format.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (video.m_ExternalResources?.m_Size ?? 0L).ToString(CultureInfo.InvariantCulture));
                    if (video.m_AudioChannelCount != null)
                    {
                        for (int i = 0; i < video.m_AudioChannelCount.Length; i++)
                        {
                            AppendField(hash, video.m_AudioChannelCount[i].ToString(CultureInfo.InvariantCulture));
                        }
                    }
                    if (video.m_AudioSampleRate != null)
                    {
                        for (int i = 0; i < video.m_AudioSampleRate.Length; i++)
                        {
                            AppendField(hash, video.m_AudioSampleRate[i].ToString(CultureInfo.InvariantCulture));
                        }
                    }
                    break;

                case MonoBehaviour:
                    AppendField(hash, "MonoBehaviour");
                    AppendSerializedTypeSchema(hash, info.serializedType, includeByteSizeFallback: true, info.byteSize);
                    break;

                case TextAsset textAsset:
                    AppendField(hash, "TextAsset");
                    AppendField(hash, (textAsset.m_Script?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    break;

                case Material mat:
                    AppendField(hash, "Material");
                    AppendField(hash, mat.m_CustomRenderQueue.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, mat.m_EnableInstancingVariants ? "1" : "0");
                    AppendField(hash, mat.m_DoubleSidedGI ? "1" : "0");
                    AppendSortedStrings(hash, mat.m_ValidKeywords);
                    if (mat.m_SavedProperties != null)
                    {
                        AppendSortedStrings(hash, mat.m_SavedProperties.m_TexEnvs.Select(static kv => kv.Key));
                        AppendSortedStrings(hash, mat.m_SavedProperties.m_Ints.Select(static kv => kv.Key));
                        AppendSortedStrings(hash, mat.m_SavedProperties.m_Floats.Select(static kv => kv.Key));
                        AppendSortedStrings(hash, mat.m_SavedProperties.m_Colors.Select(static kv => kv.Key));
                    }
                    break;

                case Sprite sprite:
                    AppendField(hash, "Sprite");
                    if (sprite.m_Rect != null)
                    {
                        AppendField(hash, BitConverter.SingleToInt32Bits(sprite.m_Rect.width).ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, BitConverter.SingleToInt32Bits(sprite.m_Rect.height).ToString(CultureInfo.InvariantCulture));
                    }
                    AppendField(hash, BitConverter.SingleToInt32Bits(sprite.m_PixelsToUnits).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, sprite.m_Extrude.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, sprite.m_IsPolygon ? "1" : "0");
                    AppendField(hash, (sprite.m_RD?.settingsRaw?.settingsRaw ?? 0u).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (sprite.m_RD?.m_SubMeshes?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    break;

                case AnimationClip anim:
                    AppendField(hash, "AnimationClip");
                    AppendField(hash, BitConverter.SingleToInt32Bits(anim.m_SampleRate).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, anim.m_Legacy ? "1" : "0");
                    AppendField(hash, anim.m_Compressed ? "1" : "0");
                    AppendField(hash, anim.m_UseHighQualityCurve ? "1" : "0");
                    AppendField(hash, BitConverter.SingleToInt32Bits(anim.m_MuscleClip?.m_StopTime ?? 0f).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (anim.m_Events?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    break;

                case GameObject go:
                    AppendField(hash, "GameObject");
                    AppendField(hash, go.m_Layer.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, go.m_Tag.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, go.m_IsActive ? "1" : "0");
                    AppendField(hash, (go.m_Components?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    break;

                default:
                    AppendField(hash, "Fallback");
                    AppendSerializedTypeSchema(hash, info.serializedType, includeByteSizeFallback: false, info.byteSize);
                    AppendField(hash, info.byteSize.ToString(CultureInfo.InvariantCulture));
                    break;
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private static void AppendSerializedTypeSchema(
            IncrementalHash hash,
            SerializedType? serializedType,
            bool includeByteSizeFallback,
            uint byteSize)
        {
            if (serializedType == null)
            {
                AppendField(hash, "no-type");
                if (includeByteSizeFallback)
                {
                    AppendField(hash, byteSize.ToString(CultureInfo.InvariantCulture));
                }
                return;
            }

            AppendField(hash, serializedType.m_KlassName ?? string.Empty);
            AppendField(hash, serializedType.m_NameSpace ?? string.Empty);
            AppendField(hash, serializedType.m_AsmName ?? string.Empty);
            AppendField(hash, serializedType.m_ScriptID != null ? Convert.ToHexStringLower(serializedType.m_ScriptID) : string.Empty);
            AppendField(hash, serializedType.m_OldTypeHash != null ? Convert.ToHexStringLower(serializedType.m_OldTypeHash) : string.Empty);
            AppendField(hash, serializedType.m_TypeTreeHash != null ? Convert.ToHexStringLower(serializedType.m_TypeTreeHash) : string.Empty);

            var nodes = serializedType.m_Type?.m_Nodes;
            if (nodes is { Count: > 0 })
            {
                AppendField(hash, "tt");
                AppendField(hash, nodes.Count.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < nodes.Count; i++)
                {
                    var node = nodes[i];
                    AppendField(hash, node.m_Level.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, node.m_Type ?? string.Empty);
                    AppendField(hash, node.m_Name ?? string.Empty);
                    AppendField(hash, node.m_ByteSize.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, node.m_TypeFlags.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, node.m_Version.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, node.m_MetaFlag.ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (includeByteSizeFallback)
            {
                AppendField(hash, "stripped");
                AppendField(hash, byteSize.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static void AppendSortedStrings(IncrementalHash hash, IEnumerable<string>? values)
        {
            if (values == null)
            {
                AppendField(hash, "0");
                return;
            }

            var list = values
                .Where(static v => v != null)
                .OrderBy(static v => v, StringComparer.Ordinal)
                .ToList();
            AppendField(hash, list.Count.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < list.Count; i++)
            {
                AppendField(hash, list[i]);
            }
        }

        private static string? ComputeAssetContentHash(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            Object? parsedObj)
        {
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                AppendField(hash, "content-v1");

                // Hash exact raw serialized object bytes.
                int size = checked((int)info.byteSize);
                if (info.byteStart < 0 || info.byteStart + size > localReader.BaseStream.Length)
                {
                    return null;
                }

                localReader.Position = info.byteStart;
                var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(Math.Max(size, 1), Sha256BufferSize));
                try
                {
                    int remaining = size;
                    while (remaining > 0)
                    {
                        int chunk = Math.Min(remaining, buffer.Length);
                        localReader.BaseStream.ReadExactly(buffer.AsSpan(0, chunk));
                        hash.AppendData(buffer, 0, chunk);
                        remaining -= chunk;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                // Append external .resS/.resource payload bytes when referenced by streamed assets.
                if (TryGetExternalStreamedResource(sf, parsedObj, out var resourceReader))
                {
                    var streamedBytes = resourceReader!.GetData();
                    AppendField(hash, "stream-v1");
                    AppendField(hash, streamedBytes.Length.ToString(CultureInfo.InvariantCulture));
                    if (streamedBytes.Length > 0)
                    {
                        hash.AppendData(streamedBytes);
                    }
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetExternalStreamedResource(
            SerializedFile sf,
            Object? parsedObj,
            out ResourceReader? resourceReader)
        {
            resourceReader = parsedObj switch
            {
                Texture2D texture when texture.m_StreamData is { size: > 0 } stream && !string.IsNullOrEmpty(stream.path)
                    => texture.image_data,
                Texture2DArray array when array.m_StreamData is { size: > 0 } stream && !string.IsNullOrEmpty(stream.path)
                    => array.image_data,
                Cubemap cubemap when cubemap.Image?.m_StreamData is { size: > 0 } stream && !string.IsNullOrEmpty(stream.path)
                    => cubemap.Image.image_data,
                AudioClip clip when clip.m_Size > 0 && !string.IsNullOrEmpty(clip.m_Source)
                    => clip.m_AudioData,
                VideoClip video when video.m_ExternalResources is { m_Size: > 0 } ext && !string.IsNullOrEmpty(ext.m_Source)
                    => video.m_VideoData,
                Mesh mesh when mesh.m_StreamData is { size: > 0 } stream && !string.IsNullOrEmpty(stream.path)
                    => new ResourceReader(stream.path, sf, stream.offset, stream.size),
                _ => null
            };

            return resourceReader != null;
        }

        private static void ProbeContainerMetadata(
            string fullPath,
            long fileSize,
            out string containerKind,
            out string? compressionKind,
            out uint bundleVersion,
            out string? bundleUnityVersion)
        {
            containerKind = string.Empty;
            compressionKind = null;
            bundleVersion = 0;
            bundleUnityVersion = null;

            if (fileSize <= 0)
            {
                var ext = Path.GetExtension(fullPath);
                if (ext.Equals(".resS", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".resource", StringComparison.OrdinalIgnoreCase))
                {
                    containerKind = "ResourceFile";
                }
                return;
            }

            try
            {
                using var reader = new FileReader(fullPath);
                if (reader.FileType == FileType.BundleFile)
                {
                    reader.Position = 0;
                    var signature = reader.ReadStringToNull(20);
                    containerKind = string.IsNullOrWhiteSpace(signature) ? "UnityBundle" : signature;

                    if (signature == "UnityFS")
                    {
                        bundleVersion = reader.ReadUInt32();
                        _ = reader.ReadStringToNull(); // unityVersion (usually 5.x.x)
                        bundleUnityVersion = reader.ReadStringToNull(); // unityRevision
                        compressionKind = TryProbeUnityFsStorageCompression(reader, bundleVersion);
                    }
                    else if (signature == "UnityWeb")
                    {
                        bundleVersion = reader.ReadUInt32();
                        _ = reader.ReadStringToNull();
                        bundleUnityVersion = reader.ReadStringToNull();
                        compressionKind = "LZMA";
                    }
                    else if (signature == "UnityRaw")
                    {
                        bundleVersion = reader.ReadUInt32();
                        _ = reader.ReadStringToNull();
                        bundleUnityVersion = reader.ReadStringToNull();
                        compressionKind = "None";
                    }
                }
                else if (reader.FileType == FileType.AssetsFile)
                {
                    containerKind = "SerializedFile";
                }
                else if (reader.FileType == FileType.WebFile)
                {
                    containerKind = "UnityWebData";
                }
                else if (reader.FileType == FileType.ZipFile)
                {
                    containerKind = "ZipArchive";
                }
                else if (reader.FileType == FileType.GZipFile)
                {
                    containerKind = "GZip";
                }
                else if (reader.FileType == FileType.BrotliFile)
                {
                    containerKind = "Brotli";
                }
                else
                {
                    var ext = Path.GetExtension(fullPath);
                    containerKind = (ext.Equals(".resS", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".resource", StringComparison.OrdinalIgnoreCase))
                        ? "ResourceFile"
                        : "Other";
                }
            }
            catch
            {
                // Fallback handled by caller via ScannedFileInfo.
            }
        }

        private static string? TryProbeUnityFsStorageCompression(FileReader reader, uint bundleVersion)
        {
            try
            {
                _ = reader.ReadInt64(); // size
                uint compressedBlocksInfoSize = reader.ReadUInt32();
                uint uncompressedBlocksInfoSize = reader.ReadUInt32();
                var flags = (ArchiveFlags)reader.ReadUInt32();

                if (bundleVersion >= 7)
                {
                    reader.AlignStream(16);
                }

                if (compressedBlocksInfoSize == 0
                    || uncompressedBlocksInfoSize == 0
                    || compressedBlocksInfoSize > MaxProbeBlocksInfoBytes
                    || uncompressedBlocksInfoSize > MaxProbeBlocksInfoBytes
                    || compressedBlocksInfoSize > reader.BaseStream.Length)
                {
                    return FormatCompressionType((CompressionType)(flags & ArchiveFlags.CompressionTypeMask));
                }

                byte[] blocksInfoBytes;
                if ((flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0)
                {
                    reader.Position = reader.BaseStream.Length - compressedBlocksInfoSize;
                    blocksInfoBytes = reader.ReadBytes((int)compressedBlocksInfoSize);
                }
                else
                {
                    if (compressedBlocksInfoSize > reader.BaseStream.Length - reader.Position)
                    {
                        return FormatCompressionType((CompressionType)(flags & ArchiveFlags.CompressionTypeMask));
                    }

                    blocksInfoBytes = reader.ReadBytes((int)compressedBlocksInfoSize);
                }

                var headerCompression = (CompressionType)(flags & ArchiveFlags.CompressionTypeMask);
                byte[] uncompressedBlocksInfo;
                switch (headerCompression)
                {
                    case CompressionType.None:
                        uncompressedBlocksInfo = blocksInfoBytes;
                        break;
                    case CompressionType.Lz4:
                    case CompressionType.Lz4HC:
                        uncompressedBlocksInfo = new byte[uncompressedBlocksInfoSize];
                        int decoded = LZ4Codec.Decode(blocksInfoBytes, uncompressedBlocksInfo);
                        if (decoded != uncompressedBlocksInfoSize)
                        {
                            return FormatCompressionType(headerCompression);
                        }
                        break;
                    case CompressionType.Lzma:
                        using (var inMs = new MemoryStream(blocksInfoBytes))
                        using (var outMs = new MemoryStream((int)uncompressedBlocksInfoSize))
                        {
                            SevenZipHelper.StreamDecompress(inMs, outMs, compressedBlocksInfoSize, uncompressedBlocksInfoSize);
                            uncompressedBlocksInfo = outMs.ToArray();
                        }
                        break;
                    default:
                        return FormatCompressionType(headerCompression);
                }

                int entrySize = bundleVersion == 9 ? 18 : 10;
                using var ms = new MemoryStream(uncompressedBlocksInfo, writable: false);
                using var br = new EndianBinaryReader(ms);
                if (ms.Length < 20)
                {
                    return FormatCompressionType(headerCompression);
                }

                _ = br.ReadBytes(16); // UncompressedDataHash
                int blockCount = br.ReadInt32();
                if (blockCount <= 0 || (long)blockCount * entrySize > ms.Length - ms.Position)
                {
                    return FormatCompressionType(headerCompression);
                }

                var observed = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < blockCount; i++)
                {
                    _ = br.ReadUInt32(); // uncompressedSize
                    _ = br.ReadUInt32(); // compressedSize
                    var blockFlags = (StorageBlockFlags)br.ReadUInt16();
                    if (bundleVersion == 9)
                    {
                        _ = br.ReadInt64(); // compressedOffset
                    }

                    var blockCompression = (CompressionType)(blockFlags & StorageBlockFlags.CompressionTypeMask);
                    observed.Add(FormatCompressionType(blockCompression));
                }

                if (observed.Count == 1)
                {
                    return observed.First();
                }

                // If blocks mix None + one compressed codec (common for tail blocks), report the active codec.
                if (observed.Count == 2 && observed.Contains("None"))
                {
                    return observed.First(static c => !string.Equals(c, "None", StringComparison.Ordinal));
                }

                return "Mixed";
            }
            catch
            {
                return null;
            }
        }

        private static string FormatCompressionType(CompressionType compression) => compression switch
        {
            CompressionType.None => "None",
            CompressionType.Lzma => "LZMA",
            CompressionType.Lz4 => "LZ4",
            CompressionType.Lz4HC => "LZ4HC",
            CompressionType.Lzham => "LZHAM",
            _ => $"Custom({(int)compression})"
        };

        private static string MapContainerKind(ScannedFileInfo scanInfo)
        {
            if (!string.IsNullOrWhiteSpace(scanInfo.BundleSignature))
            {
                return scanInfo.BundleSignature;
            }

            return scanInfo.Kind switch
            {
                ProjectFileKind.UnityBundle => "UnityBundle",
                ProjectFileKind.SerializedFile => "SerializedFile",
                ProjectFileKind.ResourceFile => "ResourceFile",
                ProjectFileKind.Encrypted => "Encrypted",
                _ => "Other"
            };
        }

        private static bool? DetermineHasTypeTrees(IReadOnlyList<SerializedFile> serializedFiles)
        {
            bool sawAnyTypeList = false;
            bool hasAnyNodes = false;

            for (int i = 0; i < serializedFiles.Count; i++)
            {
                var types = serializedFiles[i].m_Types;
                if (types == null || types.Count == 0)
                {
                    continue;
                }

                sawAnyTypeList = true;
                for (int j = 0; j < types.Count; j++)
                {
                    if (types[j].m_Type?.m_Nodes is { Count: > 0 })
                    {
                        hasAnyNodes = true;
                        break;
                    }
                }
            }

            return sawAnyTypeList ? hasAnyNodes : null;
        }

        private static bool IsStreamedResourcePath(string relativePath, string containerKind)
        {
            if (string.Equals(containerKind, "ResourceFile", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return relativePath.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                || relativePath.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasMatchingChangedCompanionResource(
            string serializedRelativePath,
            IReadOnlyList<string> changedResourcePaths,
            StringComparer pathComparer)
        {
            var comparison = pathComparer == StringComparer.Ordinal
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;

            var dir = GetPosixDirectory(serializedRelativePath);
            var fileName = GetPosixFileName(serializedRelativePath);
            var baseName = Path.GetFileNameWithoutExtension(fileName);
            var prefixWithExt = fileName + ".";
            var prefixWithoutExt = baseName + ".";

            for (int i = 0; i < changedResourcePaths.Count; i++)
            {
                var resPath = changedResourcePaths[i];
                if (!string.Equals(GetPosixDirectory(resPath), dir, comparison))
                {
                    continue;
                }

                var resFileName = GetPosixFileName(resPath);
                if (resFileName.StartsWith(prefixWithExt, comparison)
                    || resFileName.StartsWith(prefixWithoutExt, comparison))
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetPosixDirectory(string posixPath)
        {
            int idx = posixPath.LastIndexOf('/');
            return idx < 0 ? string.Empty : posixPath.Substring(0, idx);
        }

        private static string GetPosixFileName(string posixPath)
        {
            int idx = posixPath.LastIndexOf('/');
            return idx < 0 ? posixPath : posixPath.Substring(idx + 1);
        }

        private static string ComputeFileSha256(string filePath, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                Sha256BufferSize,
                FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = ArrayPool<byte>.Shared.Rent(Sha256BufferSize);
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private static string InferEngineVersion(IReadOnlyList<PortableSnapshotFileEntry> files)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < files.Count; i++)
            {
                var version = files[i].UnityVersion?.Trim();
                if (string.IsNullOrEmpty(version) || string.Equals(version, "0.0.0", StringComparison.Ordinal))
                {
                    continue;
                }

                counts[version] = counts.TryGetValue(version, out var current) ? current + 1 : 1;
            }

            if (counts.Count == 0)
            {
                return string.Empty;
            }

            return counts
                .OrderByDescending(static kvp => kvp.Value)
                .ThenBy(static kvp => kvp.Key, StringComparer.Ordinal)
                .First()
                .Key;
        }

        private static string ResolveReadProfile(string? readProfile, bool includesContentHashes)
        {
            if (!string.IsNullOrWhiteSpace(readProfile))
            {
                return readProfile.Trim();
            }

            return includesContentHashes ? "full-content" : "metadata-only";
        }

        private static IReadOnlyList<PortableSnapshotFileEntry> SortFiles(IEnumerable<PortableSnapshotFileEntry> files)
        {
            return files
                .OrderBy(static f => f.RelativePath ?? string.Empty, StringComparer.Ordinal)
                .ToArray();
        }

        private static IReadOnlyList<PortableSnapshotAssetEntry> SortAssets(IEnumerable<PortableSnapshotAssetEntry> assets)
        {
            return assets
                .OrderBy(static a => a.RelativeFilePath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(static a => a.SerializedFileName ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(static a => a.PathId)
                .ThenBy(static a => (int)a.Type)
                .ToArray();
        }

        private static void ValidateRootDirectory(string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
            }

            if (!Directory.Exists(rootDirectory))
            {
                throw new DirectoryNotFoundException($"Directory not found: {rootDirectory}");
            }
        }

        private static string TrimTrailingDirectorySeparators(string path)
        {
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.Ordinal))
            {
                return path;
            }

            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool ContainsForbiddenAbsoluteOrTraversalMarkers(string value)
        {
            if (value.IndexOf('\\') >= 0
                || value.StartsWith('/')
                || value.StartsWith("~/", StringComparison.Ordinal)
                || value.Equals("~", StringComparison.Ordinal)
                || value.Contains("://", StringComparison.Ordinal)
                || (value.Length >= 2 && char.IsLetter(value[0]) && value[1] == ':'))
            {
                return true;
            }

            foreach (var segment in value.Split('/'))
            {
                if (segment == "..")
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsForbiddenFileNameCharacters(string fileName)
        {
            if (fileName == "." || fileName == ".." || fileName.Contains("..", StringComparison.Ordinal))
            {
                return true;
            }

            for (int i = 0; i < fileName.Length; i++)
            {
                char ch = fileName[i];
                if (ch < 0x20 || ch == '\0' || ch == '/' || ch == '\\' || ch == ':')
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsValidSha256Hex(string value)
        {
            if (value.Length != 64)
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool isHex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        private static void AppendField(IncrementalHash hash, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Span<byte> lenPrefix = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, bytes.Length);
            hash.AppendData(lenPrefix);
            if (bytes.Length > 0)
            {
                hash.AppendData(bytes);
            }
        }
    }
}

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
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
        public uint? BundleFormatVersion { get; init; }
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
        public long? ByteStart { get; init; }
        public long? ExternalStreamOffset { get; init; }
        public string? ExternalStreamPath { get; init; }
        public string StructuralFingerprint { get; init; } = string.Empty;
        public string? ContentHash { get; init; }
        public string? SemanticPayloadHash { get; init; }
        public IReadOnlyList<PortableSnapshotExternalResource> ExternalResources
        {
            get => _externalResources;
            init => _externalResources = value;
        }
        private IReadOnlyList<PortableSnapshotExternalResource> _externalResources =
            Array.Empty<PortableSnapshotExternalResource>();

        internal void FreezeCollections(bool cloneMutable)
        {
            _externalResources = PortableBuildSnapshotBuilder.FreezeList(_externalResources, cloneMutable);
            for (int i = 0; i < _externalResources.Count; i++)
            {
                _externalResources[i]?.FreezeCollections(cloneMutable);
            }
        }
    }

    public sealed class PortableSnapshotExternalResource
    {
        public string RelativePath { get; init; } = string.Empty;
        public long Offset { get; init; }
        public long Size { get; init; }
        public IReadOnlyList<PortableSnapshotExternalResourceInterval> IntervalHashes
        {
            get => _intervalHashes;
            init => _intervalHashes = value;
        }
        private IReadOnlyList<PortableSnapshotExternalResourceInterval> _intervalHashes =
            Array.Empty<PortableSnapshotExternalResourceInterval>();

        internal void FreezeCollections(bool cloneMutable)
        {
            _intervalHashes = PortableBuildSnapshotBuilder.FreezeList(_intervalHashes, cloneMutable);
        }
    }

    public sealed class PortableSnapshotExternalResourceInterval
    {
        public long Offset { get; init; }
        public long Size { get; init; }
        public string Sha256 { get; init; } = string.Empty;
    }

    public sealed class PortableBuildSnapshot
    {
        public const int CurrentSchemaVersion = 3;

        private bool _isCanonicalValidated;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
        public string EngineVersion { get; init; } = string.Empty;
        public string ReadProfile { get; init; } = string.Empty;
        public bool IncludesContentHashes { get; init; }
        public bool IncludesResourceFiles { get; init; } = true;
        public string SnapshotId { get; init; } = string.Empty;
        public IReadOnlyList<PortableSnapshotFileEntry> Files
        {
            get => _files;
            init => _files = value;
        }
        private IReadOnlyList<PortableSnapshotFileEntry> _files = Array.Empty<PortableSnapshotFileEntry>();

        public IReadOnlyList<PortableSnapshotAssetEntry> Assets
        {
            get => _assets;
            init => _assets = value;
        }
        private IReadOnlyList<PortableSnapshotAssetEntry> _assets = Array.Empty<PortableSnapshotAssetEntry>();

        internal bool IsCanonicalValidated => _isCanonicalValidated;

        internal void FreezeAndMarkCanonicalValidated(bool cloneNestedLists)
        {
            _files = PortableBuildSnapshotBuilder.FreezeList(_files, cloneMutable: false);
            _assets = PortableBuildSnapshotBuilder.FreezeList(_assets, cloneMutable: false);
            for (int i = 0; i < _assets.Count; i++)
            {
                _assets[i]?.FreezeCollections(cloneNestedLists);
            }

            _isCanonicalValidated = true;
        }

        public void WriteJson(Stream stream, bool indented = true, CancellationToken cancellationToken = default)
        {
            PortableBuildSnapshotBuilder.WriteJson(this, stream, indented, cancellationToken);
        }

        public void WriteJsonFile(string path, bool indented = true, CancellationToken cancellationToken = default)
        {
            PortableBuildSnapshotBuilder.WriteJsonFile(this, path, indented, cancellationToken);
        }

        public static PortableBuildSnapshot ReadJson(Stream stream, CancellationToken cancellationToken = default)
        {
            return PortableBuildSnapshotBuilder.ReadJson(stream, cancellationToken);
        }

        public static PortableBuildSnapshot ReadJsonFile(string path, CancellationToken cancellationToken = default)
        {
            return PortableBuildSnapshotBuilder.ReadJsonFile(path, cancellationToken);
        }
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
        private readonly record struct ExternalResourceIntervalSignature(
            long Offset,
            long Size,
            string Sha256);

        /// <summary>
        /// Returns whether an asset type may include bytes stored in a sibling
        /// .resS/.resource file. Callers that only have snapshot metadata cannot
        /// prove that such bytes are unchanged, so they must re-read the asset.
        /// </summary>
        public static bool MayHaveExternalStreamedResource(ClassIDType type) => type is
            ClassIDType.Texture2D or ClassIDType.Texture2DArray or ClassIDType.Texture3D
            or ClassIDType.Cubemap or ClassIDType.AudioClip or ClassIDType.VideoClip
            or ClassIDType.Mesh or ClassIDType.AnimationClip;

        internal static bool MayHaveExternalStreamedResource(ClassIDType type, SerializedFile? sf) => type switch
        {
            ClassIDType.Texture2D or ClassIDType.Texture2DArray or ClassIDType.Texture3D
                or ClassIDType.Cubemap or ClassIDType.AudioClip or ClassIDType.VideoClip
                or ClassIDType.Mesh => true,
            ClassIDType.AnimationClip => sf == null || sf.IsTuanjie,
            _ => false
        };

        private const int Sha256BufferSize = 128 * 1024;
        private const int JsonFlushThresholdBytes = 64 * 1024;
        private const int MaxProbeBlocksInfoBytes = 32 * 1024 * 1024;
        private const int MaxSemanticObjectBufferBytes = 16 * 1024 * 1024;

        private static class JsonMetadata
        {
            internal static readonly JsonSerializerOptions JsonOptions = new()
            {
                WriteIndented = true,
                PropertyNameCaseInsensitive = false,
                DefaultIgnoreCondition = JsonIgnoreCondition.Never,
                Converters = { new JsonStringEnumConverter() }
            };

            internal static readonly JsonEncodedText PropSchemaVersion = JsonEncodedText.Encode("SchemaVersion");
            internal static readonly JsonEncodedText PropCreatedUtc = JsonEncodedText.Encode("CreatedUtc");
            internal static readonly JsonEncodedText PropEngineVersion = JsonEncodedText.Encode("EngineVersion");
            internal static readonly JsonEncodedText PropReadProfile = JsonEncodedText.Encode("ReadProfile");
            internal static readonly JsonEncodedText PropIncludesContentHashes = JsonEncodedText.Encode("IncludesContentHashes");
            internal static readonly JsonEncodedText PropIncludesResourceFiles = JsonEncodedText.Encode("IncludesResourceFiles");
            internal static readonly JsonEncodedText PropSnapshotId = JsonEncodedText.Encode("SnapshotId");
            internal static readonly JsonEncodedText PropFiles = JsonEncodedText.Encode("Files");
            internal static readonly JsonEncodedText PropAssets = JsonEncodedText.Encode("Assets");

            internal static readonly JsonEncodedText PropRelativePath = JsonEncodedText.Encode("RelativePath");
            internal static readonly JsonEncodedText PropFileSize = JsonEncodedText.Encode("FileSize");
            internal static readonly JsonEncodedText PropFileSha256 = JsonEncodedText.Encode("FileSha256");
            internal static readonly JsonEncodedText PropUnityVersion = JsonEncodedText.Encode("UnityVersion");
            internal static readonly JsonEncodedText PropFormatVersion = JsonEncodedText.Encode("FormatVersion");
            internal static readonly JsonEncodedText PropBundleFormatVersion = JsonEncodedText.Encode("BundleFormatVersion");
            internal static readonly JsonEncodedText PropContainerKind = JsonEncodedText.Encode("ContainerKind");
            internal static readonly JsonEncodedText PropObjectCount = JsonEncodedText.Encode("ObjectCount");
            internal static readonly JsonEncodedText PropHasTypeTrees = JsonEncodedText.Encode("HasTypeTrees");
            internal static readonly JsonEncodedText PropCompressionKind = JsonEncodedText.Encode("CompressionKind");

            internal static readonly JsonEncodedText PropRelativeFilePath = JsonEncodedText.Encode("RelativeFilePath");
            internal static readonly JsonEncodedText PropSerializedFileName = JsonEncodedText.Encode("SerializedFileName");
            internal static readonly JsonEncodedText PropPathId = JsonEncodedText.Encode("PathId");
            internal static readonly JsonEncodedText PropType = JsonEncodedText.Encode("Type");
            internal static readonly JsonEncodedText PropName = JsonEncodedText.Encode("Name");
            internal static readonly JsonEncodedText PropContainerPath = JsonEncodedText.Encode("ContainerPath");
            internal static readonly JsonEncodedText PropByteSize = JsonEncodedText.Encode("ByteSize");
            internal static readonly JsonEncodedText PropByteStart = JsonEncodedText.Encode("ByteStart");
            internal static readonly JsonEncodedText PropExternalStreamOffset = JsonEncodedText.Encode("ExternalStreamOffset");
            internal static readonly JsonEncodedText PropExternalStreamPath = JsonEncodedText.Encode("ExternalStreamPath");
            internal static readonly JsonEncodedText PropStructuralFingerprint = JsonEncodedText.Encode("StructuralFingerprint");
            internal static readonly JsonEncodedText PropContentHash = JsonEncodedText.Encode("ContentHash");
            internal static readonly JsonEncodedText PropSemanticPayloadHash = JsonEncodedText.Encode("SemanticPayloadHash");
            internal static readonly JsonEncodedText PropExternalResources = JsonEncodedText.Encode("ExternalResources");

            internal static readonly JsonEncodedText PropOffset = JsonEncodedText.Encode("Offset");
            internal static readonly JsonEncodedText PropSize = JsonEncodedText.Encode("Size");
            internal static readonly JsonEncodedText PropIntervalHashes = JsonEncodedText.Encode("IntervalHashes");
            internal static readonly JsonEncodedText PropSha256 = JsonEncodedText.Encode("Sha256");

            internal static readonly FrozenDictionary<ClassIDType, JsonEncodedText> ClassIdJsonNames = BuildClassIdJsonNames();
        }

        private static FrozenDictionary<ClassIDType, JsonEncodedText> BuildClassIdJsonNames()
        {
            var values = Enum.GetValues<ClassIDType>();
            var map = new Dictionary<ClassIDType, JsonEncodedText>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                var value = values[i];
                map.TryAdd(value, JsonEncodedText.Encode(value.ToString()));
            }

            return map.ToFrozenDictionary();
        }

        public static PortableBuildSnapshot Create(
            IEnumerable<PortableSnapshotFileEntry> files,
            IEnumerable<PortableSnapshotAssetEntry> assets,
            bool includesContentHashes,
            string? engineVersion = null,
            string? readProfile = null,
            DateTimeOffset? createdUtc = null,
            CancellationToken cancellationToken = default,
            bool includesResourceFiles = true)
        {
            ArgumentNullException.ThrowIfNull(files);
            ArgumentNullException.ThrowIfNull(assets);
            cancellationToken.ThrowIfCancellationRequested();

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
                sortedAssets,
                cancellationToken,
                includesResourceFiles);

            var snapshot = new PortableBuildSnapshot
            {
                SchemaVersion = PortableBuildSnapshot.CurrentSchemaVersion,
                CreatedUtc = createdUtc ?? DateTimeOffset.UtcNow,
                EngineVersion = resolvedEngineVersion,
                ReadProfile = resolvedProfile,
                IncludesContentHashes = includesContentHashes,
                IncludesResourceFiles = includesResourceFiles,
                SnapshotId = snapshotId,
                Files = sortedFiles,
                Assets = sortedAssets
            };

            var fieldErrors = ValidateFieldsCore(snapshot, cancellationToken);
            if (fieldErrors.Count > 0)
            {
                new PortableSnapshotValidationResult(fieldErrors).ThrowIfInvalid();
            }

            snapshot.FreezeAndMarkCanonicalValidated(cloneNestedLists: true);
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
                var fileSha256 = options.IncludeContentHashes
                    ? ComputeFileSha256(candidate.FullPath, cancellationToken)
                    : string.Empty;
                var (fileEntry, fileAssets) = InspectPhysicalFile(
                    candidate.FullPath,
                    candidate.RelativePath,
                    candidate.Info,
                    fileSha256,
                    options.IncludeContentHashes,
                    rootFullPath,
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
                createdUtc: options.CreatedUtcOverride,
                cancellationToken,
                includesResourceFiles: options.IncludeResourceFiles);
        }

        internal static PortableBuildSnapshot CreateFromFile(
            string filePath,
            PortableSnapshotOptions options,
            Func<string, AssetsManager>? createManager,
            CancellationToken cancellationToken)
        {
            var fullPath = Path.GetFullPath(filePath);
            using var manager = createManager == null ? CreateSnapshotManager(lazyLoading: false) : createManager(fullPath);
            LoadSnapshotFile(manager, fullPath, cancellationToken);
            if (manager.assetsFileList.Count == 0)
            {
                throw new InvalidDataException($"No readable Unity serialized assets were found in '{filePath}'.");
            }

            return CreateFromLoadedManager(manager, Path.GetDirectoryName(fullPath)!, options, cancellationToken);
        }

        private static AssetsManager CreateSnapshotManager(bool lazyLoading) => new()
        {
            LazyLoading = lazyLoading,
            ReportInputFailures = true,
            AutoLoadCatalogDependencies = false,
            AutoLoadExternalDependencies = false,
            InstanceLogger = new DummyLogger()
        };

        private static void LoadSnapshotFile(AssetsManager manager, string filePath, CancellationToken cancellationToken)
        {
            manager.LoadFiles(new[] { filePath }, cancellationToken);
            var error = manager.Diagnostics.FirstOrDefault(static d => d.Severity == AssetDiagnosticSeverity.Error);
            if (error != null)
            {
                throw new InvalidDataException($"Could not read build file '{filePath}': {error.Message}");
            }
        }

        public static PortableBuildSnapshot CreateFromLoadedManager(
            AssetsManager manager,
            string rootDirectory,
            PortableSnapshotOptions? options = null,
            CancellationToken cancellationToken = default)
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
                cancellationToken.ThrowIfCancellationRequested();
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
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = physicalPathByRelative[relativePath];
                var fileExists = !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath);

                long fileSize = 0;
                string fileSha256 = string.Empty;
                string containerKind = "SerializedFile";
                string? compressionKind = null;
                uint? bundleFormatVersion = null;

                if (fileExists)
                {
                    var fi = new FileInfo(sourcePath);
                    fileSize = fi.Length;
                    fileSha256 = options.IncludeContentHashes
                        ? ComputeFileSha256(sourcePath, cancellationToken)
                        : string.Empty;
                    ProbeContainerMetadata(sourcePath, fileSize, out containerKind, out compressionKind, out var probedBundleVersion, out _);
                    if (probedBundleVersion != 0)
                    {
                        bundleFormatVersion = probedBundleVersion;
                    }
                }
                else
                {
                    fileSize = serializedFiles.Sum(static sf => sf.header?.m_FileSize ?? 0L);
                }

                var fileAssets = ExtractAssetsFromSerializedFiles(
                    serializedFiles,
                    relativePath,
                    options.IncludeContentHashes,
                    rootFullPath,
                    cancellationToken);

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
                    BundleFormatVersion = bundleFormatVersion,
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
                createdUtc: options.CreatedUtcOverride,
                cancellationToken,
                includesResourceFiles: options.IncludeResourceFiles);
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

            var previousAssetsByFile = new Dictionary<string, List<PortableSnapshotAssetEntry>>(previous.Files.Count, pathComparer);
            foreach (var asset in previous.Assets)
            {
                if (!previousAssetsByFile.TryGetValue(asset.RelativeFilePath, out var list))
                {
                    list = new List<PortableSnapshotAssetEntry>();
                    previousAssetsByFile[asset.RelativeFilePath] = list;
                }

                list.Add(asset);
            }

            var canReuseFromPrevious = previous.IncludesContentHashes == options.IncludeContentHashes
                && previous.IncludesResourceFiles == options.IncludeResourceFiles;
            var currentHashes = new List<(ScannedCandidate Candidate, string Sha256)>(scannedFiles.Count);
            var currentPathSet = new HashSet<string>(pathComparer);
            foreach (var candidate in scannedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentPathSet.Add(candidate.RelativePath);
                // The file digest remains the digest of the complete physical file. External
                // resource interval signatures are used below only to decide whether dependent
                // assets need to be re-read. Reusing a previous full-file digest after checking
                // selected ranges would make unrelated resource changes invisible in the snapshot.
                var sha256 = options.IncludeContentHashes
                    ? ComputeFileSha256(candidate.FullPath, cancellationToken)
                    : string.Empty;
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

            // A changed companion resource only requires re-reading serialized files whose referenced
            // intervals changed. If resource files are excluded, an asset that may use external bytes
            // cannot be certified from the snapshot and is re-read conservatively.
            if (options.IncludeContentHashes
                && (changedResourcePaths.Count > 0 || !options.IncludeResourceFiles))
            {
                var changedResourcePathSet = changedResourcePaths.Count > 0
                    ? new HashSet<string>(changedResourcePaths, pathComparer)
                    : null;
                for (int i = 0; i < currentHashes.Count; i++)
                {
                    if (!initialReuseFlags[i])
                    {
                        continue;
                    }

                    var candidate = currentHashes[i].Candidate;
                    if (candidate.Info.Kind == ProjectFileKind.SerializedFile)
                    {
                        previousAssetsByFile.TryGetValue(
                            candidate.RelativePath,
                            out var previousAssets);
                        if (!ExternalResourcesUnchangedForFile(
                            previousAssets,
                            changedResourcePathSet,
                            currentPathSet,
                            options.IncludeResourceFiles,
                            rootFullPath,
                            cancellationToken))
                        {
                            initialReuseFlags[i] = false;
                        }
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
                        rootFullPath,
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
                createdUtc: options.CreatedUtcOverride,
                cancellationToken,
                includesResourceFiles: options.IncludeResourceFiles);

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

        public static PortableSnapshotValidationResult ValidateIntegrity(
            PortableBuildSnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            cancellationToken.ThrowIfCancellationRequested();

            var errors = ValidateFieldsCore(snapshot, cancellationToken);

            if (string.IsNullOrWhiteSpace(snapshot.SnapshotId))
            {
                errors.Add("SnapshotId is missing.");
            }
            else if (errors.Count == 0)
            {
                var filesForHash = IsFilesSorted(snapshot.Files!) ? snapshot.Files! : SortFiles(snapshot.Files!);
                var assetsForHash = IsAssetsSorted(snapshot.Assets!) ? snapshot.Assets! : SortAssets(snapshot.Assets!);
                var expectedId = ComputeSnapshotId(
                    snapshot.SchemaVersion,
                    snapshot.EngineVersion ?? string.Empty,
                    snapshot.ReadProfile ?? string.Empty,
                    snapshot.IncludesContentHashes,
                    filesForHash,
                    assetsForHash,
                    cancellationToken,
                    snapshot.IncludesResourceFiles);

                if (!string.Equals(snapshot.SnapshotId, expectedId, StringComparison.Ordinal))
                {
                    errors.Add($"SnapshotId digest mismatch: recorded '{snapshot.SnapshotId}', computed '{expectedId}'.");
                }
            }

            return new PortableSnapshotValidationResult(errors);
        }

        private static List<string> ValidateFieldsCore(
            PortableBuildSnapshot snapshot,
            CancellationToken cancellationToken)
        {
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
                return errors;
            }

            var seenFiles = new HashSet<string>(snapshot.Files!.Count, StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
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

                if (!snapshot.IncludesResourceFiles
                    && IsStreamedResourcePath(file.RelativePath, file.ContainerKind))
                {
                    errors.Add($"File entry '{file.RelativePath}' is a streamed resource although IncludesResourceFiles is false.");
                }

                if (!string.IsNullOrEmpty(file.FileSha256) && !IsValidSha256Hex(file.FileSha256))
                {
                    errors.Add($"File entry '{file.RelativePath}' has invalid FileSha256 '{file.FileSha256}'.");
                }
            }

            var seenAssets = new HashSet<(string RelativeFilePath, string SerializedFileName, long PathId)>(snapshot.Assets!.Count);
            for (int i = 0; i < snapshot.Assets.Count; i++)
            {
                if ((i & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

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

                if (asset.ByteStart.HasValue && asset.ByteStart.Value < 0)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has negative ByteStart ({asset.ByteStart.Value}).");
                }

                if (asset.ExternalStreamOffset.HasValue && asset.ExternalStreamOffset.Value < 0)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has negative ExternalStreamOffset ({asset.ExternalStreamOffset.Value}).");
                }

                if (!string.IsNullOrEmpty(asset.ExternalStreamPath) && ContainsForbiddenAbsoluteOrTraversalMarkers(asset.ExternalStreamPath))
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has non-portable ExternalStreamPath '{asset.ExternalStreamPath}'.");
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

                if (!snapshot.IncludesContentHashes && asset.SemanticPayloadHash != null)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) contains SemanticPayloadHash when IncludesContentHashes is false.");
                }

                if (asset.SemanticPayloadHash != null && !IsValidSha256Hex(asset.SemanticPayloadHash))
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has invalid SemanticPayloadHash '{asset.SemanticPayloadHash}'.");
                }

                if (asset.ExternalResources == null)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has null ExternalResources.");
                }
                else if (!snapshot.IncludesContentHashes && asset.ExternalResources.Count > 0)
                {
                    errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) contains ExternalResources when IncludesContentHashes is false.");
                }
                else if (asset.ExternalResources.Count > 0)
                {
                    var seenResources = asset.ExternalResources.Count > 1
                        ? new HashSet<(string RelativePath, long Offset, long Size)>(asset.ExternalResources.Count)
                        : null;
                    for (int resourceIndex = 0; resourceIndex < asset.ExternalResources.Count; resourceIndex++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var resource = asset.ExternalResources[resourceIndex];
                        if (resource == null)
                        {
                            errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has null ExternalResources entry at index {resourceIndex}.");
                            continue;
                        }

                        if (!TryValidatePortableRelativePath(resource.RelativePath, out var resourcePathError))
                        {
                            errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has invalid external resource path '{resource.RelativePath}': {resourcePathError}");
                        }
                        if (resource.Offset < 0
                            || resource.Size <= 0
                            || resource.Offset > long.MaxValue - resource.Size)
                        {
                            errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has invalid external resource range ({resource.Offset}, {resource.Size}).");
                        }
                        if (seenResources != null && !seenResources.Add((resource.RelativePath ?? string.Empty, resource.Offset, resource.Size)))
                        {
                            errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has duplicate external resource range '{resource.RelativePath}' at offset {resource.Offset}.");
                        }

                        if (resource.IntervalHashes == null)
                        {
                            errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has null interval hashes for external resource '{resource.RelativePath}'.");
                            continue;
                        }

                        long expectedOffset = 0;
                        for (int intervalIndex = 0; intervalIndex < resource.IntervalHashes.Count; intervalIndex++)
                        {
                            var interval = resource.IntervalHashes[intervalIndex];
                            if (interval == null)
                            {
                                errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has null external resource interval at index {intervalIndex}.");
                                continue;
                            }
                            var intervalIsValid = interval.Offset >= 0
                                && interval.Size > 0
                                && interval.Offset <= resource.Size
                                && interval.Size <= resource.Size - interval.Offset;
                            if (interval.Offset != expectedOffset)
                            {
                                errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has a gap or overlap in external resource intervals at offset {interval.Offset}, expected {expectedOffset}.");
                            }
                            if (!intervalIsValid)
                            {
                                errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has invalid external resource interval ({interval.Offset}, {interval.Size}).");
                            }
                            if (!IsValidSha256Hex(interval.Sha256))
                            {
                                errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) has invalid external resource interval hash '{interval.Sha256}'.");
                            }
                            if (intervalIsValid && interval.Offset == expectedOffset)
                            {
                                expectedOffset += interval.Size;
                            }
                        }
                        if (resource.Size > 0 && expectedOffset != resource.Size)
                        {
                            errors.Add($"Asset entry '{asset.RelativeFilePath}' (PathId={asset.PathId}) does not fully cover external resource range ({resource.Offset}, {resource.Size}) with interval hashes.");
                        }
                    }
                }
            }

            return errors;
        }

        public static void EnsureValid(PortableBuildSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.IsCanonicalValidated)
            {
                return;
            }

            ValidateIntegrity(snapshot, cancellationToken).ThrowIfInvalid();
        }

        public static string ToJson(PortableBuildSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            EnsureValid(snapshot);
            using var ms = new MemoryStream();
            WriteJsonCore(snapshot, ms, indented: true, CancellationToken.None);
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        public static void WriteJson(
            PortableBuildSnapshot snapshot,
            Stream stream,
            bool indented = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(stream);
            EnsureValid(snapshot, cancellationToken);
            WriteJsonCore(snapshot, stream, indented, cancellationToken);
        }

        public static void WriteJsonFile(
            PortableBuildSnapshot snapshot,
            string path,
            bool indented = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(path));
            }

            EnsureValid(snapshot, cancellationToken);
            var fullPath = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            WriteJsonCore(snapshot, stream, indented, cancellationToken);
        }

        private static void WriteJsonCore(
            PortableBuildSnapshot snapshot,
            Stream stream,
            bool indented,
            CancellationToken cancellationToken)
        {
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented });
            writer.WriteStartObject();
            writer.WriteNumber(JsonMetadata.PropSchemaVersion, snapshot.SchemaVersion);
            writer.WriteString(JsonMetadata.PropCreatedUtc, snapshot.CreatedUtc);
            writer.WriteString(JsonMetadata.PropEngineVersion, snapshot.EngineVersion);
            writer.WriteString(JsonMetadata.PropReadProfile, snapshot.ReadProfile);
            writer.WriteBoolean(JsonMetadata.PropIncludesContentHashes, snapshot.IncludesContentHashes);
            writer.WriteBoolean(JsonMetadata.PropIncludesResourceFiles, snapshot.IncludesResourceFiles);
            writer.WriteString(JsonMetadata.PropSnapshotId, snapshot.SnapshotId);

            writer.WritePropertyName(JsonMetadata.PropFiles);
            writer.WriteStartArray();
            for (int i = 0; i < snapshot.Files.Count; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (writer.BytesPending >= JsonFlushThresholdBytes)
                    {
                        writer.Flush();
                    }
                }

                WriteFileEntryJson(writer, snapshot.Files[i]);
            }
            writer.WriteEndArray();

            writer.WritePropertyName(JsonMetadata.PropAssets);
            writer.WriteStartArray();
            for (int i = 0; i < snapshot.Assets.Count; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (writer.BytesPending >= JsonFlushThresholdBytes)
                    {
                        writer.Flush();
                    }
                }

                WriteAssetEntryJson(writer, snapshot.Assets[i]);
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
            writer.Flush();
        }

        internal static void WriteFileEntryJson(Utf8JsonWriter writer, PortableSnapshotFileEntry file)
        {
            writer.WriteStartObject();
            writer.WriteString(JsonMetadata.PropRelativePath, file.RelativePath);
            writer.WriteNumber(JsonMetadata.PropFileSize, file.FileSize);
            writer.WriteString(JsonMetadata.PropFileSha256, file.FileSha256);
            writer.WriteString(JsonMetadata.PropUnityVersion, file.UnityVersion);
            writer.WriteNumber(JsonMetadata.PropFormatVersion, file.FormatVersion);
            if (file.BundleFormatVersion.HasValue)
            {
                writer.WriteNumber(JsonMetadata.PropBundleFormatVersion, file.BundleFormatVersion.Value);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropBundleFormatVersion);
            }

            writer.WriteString(JsonMetadata.PropContainerKind, file.ContainerKind);
            writer.WriteNumber(JsonMetadata.PropObjectCount, file.ObjectCount);
            if (file.HasTypeTrees.HasValue)
            {
                writer.WriteBoolean(JsonMetadata.PropHasTypeTrees, file.HasTypeTrees.Value);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropHasTypeTrees);
            }

            if (file.CompressionKind != null)
            {
                writer.WriteString(JsonMetadata.PropCompressionKind, file.CompressionKind);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropCompressionKind);
            }

            writer.WriteEndObject();
        }

        internal static void WriteAssetEntryJson(Utf8JsonWriter writer, PortableSnapshotAssetEntry asset)
        {
            writer.WriteStartObject();
            writer.WriteString(JsonMetadata.PropRelativeFilePath, asset.RelativeFilePath);
            writer.WriteString(JsonMetadata.PropSerializedFileName, asset.SerializedFileName);
            writer.WriteNumber(JsonMetadata.PropPathId, asset.PathId);
            if (JsonMetadata.ClassIdJsonNames.TryGetValue(asset.Type, out var typeName))
            {
                writer.WriteString(JsonMetadata.PropType, typeName);
            }
            else
            {
                writer.WriteNumber(JsonMetadata.PropType, (int)asset.Type);
            }

            writer.WriteString(JsonMetadata.PropName, asset.Name);
            writer.WriteString(JsonMetadata.PropContainerPath, asset.ContainerPath);
            writer.WriteNumber(JsonMetadata.PropByteSize, asset.ByteSize);
            if (asset.ByteStart.HasValue)
            {
                writer.WriteNumber(JsonMetadata.PropByteStart, asset.ByteStart.Value);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropByteStart);
            }

            if (asset.ExternalStreamOffset.HasValue)
            {
                writer.WriteNumber(JsonMetadata.PropExternalStreamOffset, asset.ExternalStreamOffset.Value);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropExternalStreamOffset);
            }

            if (asset.ExternalStreamPath != null)
            {
                writer.WriteString(JsonMetadata.PropExternalStreamPath, asset.ExternalStreamPath);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropExternalStreamPath);
            }

            writer.WriteString(JsonMetadata.PropStructuralFingerprint, asset.StructuralFingerprint);
            if (asset.ContentHash != null)
            {
                writer.WriteString(JsonMetadata.PropContentHash, asset.ContentHash);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropContentHash);
            }

            if (asset.SemanticPayloadHash != null)
            {
                writer.WriteString(JsonMetadata.PropSemanticPayloadHash, asset.SemanticPayloadHash);
            }
            else
            {
                writer.WriteNull(JsonMetadata.PropSemanticPayloadHash);
            }

            writer.WritePropertyName(JsonMetadata.PropExternalResources);
            writer.WriteStartArray();
            var resources = asset.ExternalResources;
            if (resources != null)
            {
                for (int r = 0; r < resources.Count; r++)
                {
                    var resource = resources[r];
                    writer.WriteStartObject();
                    writer.WriteString(JsonMetadata.PropRelativePath, resource.RelativePath);
                    writer.WriteNumber(JsonMetadata.PropOffset, resource.Offset);
                    writer.WriteNumber(JsonMetadata.PropSize, resource.Size);
                    writer.WritePropertyName(JsonMetadata.PropIntervalHashes);
                    writer.WriteStartArray();
                    var intervals = resource.IntervalHashes;
                    if (intervals != null)
                    {
                        for (int k = 0; k < intervals.Count; k++)
                        {
                            var interval = intervals[k];
                            writer.WriteStartObject();
                            writer.WriteNumber(JsonMetadata.PropOffset, interval.Offset);
                            writer.WriteNumber(JsonMetadata.PropSize, interval.Size);
                            writer.WriteString(JsonMetadata.PropSha256, interval.Sha256);
                            writer.WriteEndObject();
                        }
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        public static PortableBuildSnapshot FromJson(string json, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("Portable build snapshot JSON must not be empty.");
            }

            PortableBuildSnapshot? snapshot;
            try
            {
                snapshot = JsonSerializer.Deserialize<PortableBuildSnapshot>(json, JsonMetadata.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Portable build snapshot JSON is malformed: {ex.Message}", ex);
            }

            if (snapshot == null)
            {
                throw new InvalidDataException("Portable build snapshot JSON deserialized to null.");
            }

            EnsureValid(snapshot, cancellationToken);
            snapshot.FreezeAndMarkCanonicalValidated(cloneNestedLists: false);
            return snapshot;
        }

        public static PortableBuildSnapshot ReadJson(Stream stream, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.CanSeek && stream.Length == 0)
            {
                throw new InvalidDataException("Portable build snapshot JSON must not be empty.");
            }

            PortableBuildSnapshot? snapshot;
            try
            {
                snapshot = JsonSerializer.Deserialize<PortableBuildSnapshot>(stream, JsonMetadata.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Portable build snapshot JSON is malformed: {ex.Message}", ex);
            }

            if (snapshot == null)
            {
                throw new InvalidDataException("Portable build snapshot JSON deserialized to null.");
            }

            EnsureValid(snapshot, cancellationToken);
            snapshot.FreezeAndMarkCanonicalValidated(cloneNestedLists: false);
            return snapshot;
        }

        public static PortableBuildSnapshot ReadJsonFile(string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Snapshot path must not be empty.", nameof(path));
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 65536,
                FileOptions.SequentialScan);
            return ReadJson(stream, cancellationToken);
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
            IReadOnlyList<PortableSnapshotAssetEntry> sortedAssets,
            CancellationToken cancellationToken = default,
            bool includesResourceFiles = true)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendField(hash, "AssetStudio.PortableBuildSnapshot.v3");
            AppendField(hash, schemaVersion);
            AppendField(hash, engineVersion ?? string.Empty);
            AppendField(hash, readProfile ?? string.Empty);
            AppendField(hash, includesContentHashes ? "1" : "0");
            AppendField(hash, includesResourceFiles ? "1" : "0");

            AppendField(hash, sortedFiles.Count);
            for (int i = 0; i < sortedFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var f = sortedFiles[i];
                AppendField(hash, "F");
                AppendField(hash, f.RelativePath);
                AppendField(hash, f.FileSize);
                AppendField(hash, f.FileSha256);
                AppendField(hash, f.UnityVersion);
                AppendField(hash, f.FormatVersion);
                AppendField(hash, f.ContainerKind);
                AppendField(hash, f.ObjectCount);
                AppendField(hash, f.HasTypeTrees.HasValue ? (f.HasTypeTrees.Value ? "1" : "0") : string.Empty);
                AppendField(hash, f.CompressionKind ?? string.Empty);
                if (f.BundleFormatVersion.HasValue)
                {
                    AppendField(hash, "BFV");
                    AppendField(hash, f.BundleFormatVersion.Value);
                }
            }

            AppendField(hash, sortedAssets.Count);
            for (int i = 0; i < sortedAssets.Count; i++)
            {
                if ((i & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var a = sortedAssets[i];
                AppendField(hash, "A");
                AppendField(hash, a.RelativeFilePath);
                AppendField(hash, a.SerializedFileName);
                AppendField(hash, a.PathId);
                AppendField(hash, (int)a.Type);
                AppendField(hash, a.Name);
                AppendField(hash, a.ContainerPath);
                AppendField(hash, a.ByteSize);
                AppendField(hash, a.StructuralFingerprint);
                AppendField(hash, a.ContentHash ?? string.Empty);
                var rawExternalResources = a.ExternalResources;
                if (rawExternalResources == null || rawExternalResources.Count == 0)
                {
                    AppendField(hash, 0);
                }
                else
                {
                    IReadOnlyList<PortableSnapshotExternalResource> externalResources =
                        IsExternalResourcesSorted(rawExternalResources)
                            ? rawExternalResources
                            : rawExternalResources
                                .OrderBy(static resource => resource?.RelativePath ?? string.Empty, StringComparer.Ordinal)
                                .ThenBy(static resource => resource?.Offset ?? 0L)
                                .ThenBy(static resource => resource?.Size ?? 0L)
                                .ToArray();
                    AppendField(hash, externalResources.Count);
                    for (int j = 0; j < externalResources.Count; j++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var resource = externalResources[j];
                        if (resource == null)
                        {
                            AppendField(hash, string.Empty);
                            AppendField(hash, string.Empty);
                            AppendField(hash, string.Empty);
                            AppendField(hash, string.Empty);
                            continue;
                        }
                        AppendField(hash, resource.RelativePath);
                        AppendField(hash, resource.Offset);
                        AppendField(hash, resource.Size);
                        var rawIntervals = resource.IntervalHashes;
                        if (rawIntervals == null || rawIntervals.Count == 0)
                        {
                            AppendField(hash, 0);
                        }
                        else
                        {
                            IReadOnlyList<PortableSnapshotExternalResourceInterval> intervals =
                                IsIntervalHashesSorted(rawIntervals)
                                    ? rawIntervals
                                    : rawIntervals
                                        .OrderBy(static interval => interval?.Offset ?? 0L)
                                        .ThenBy(static interval => interval?.Size ?? 0L)
                                        .ThenBy(static interval => interval?.Sha256 ?? string.Empty, StringComparer.Ordinal)
                                        .ToArray();
                            AppendField(hash, intervals.Count);
                            for (int k = 0; k < intervals.Count; k++)
                            {
                                var interval = intervals[k];
                                if (interval == null)
                                {
                                    AppendField(hash, string.Empty);
                                    AppendField(hash, string.Empty);
                                    AppendField(hash, string.Empty);
                                    continue;
                                }
                                AppendField(hash, interval.Offset);
                                AppendField(hash, interval.Size);
                                AppendField(hash, interval.Sha256);
                            }
                        }
                    }
                }
                if (a.ByteStart.HasValue)
                {
                    AppendField(hash, "BS");
                    AppendField(hash, a.ByteStart.Value);
                }
                if (a.ExternalStreamOffset.HasValue)
                {
                    AppendField(hash, "ESO");
                    AppendField(hash, a.ExternalStreamOffset.Value);
                }
                if (!string.IsNullOrEmpty(a.ExternalStreamPath))
                {
                    AppendField(hash, "ESP");
                    AppendField(hash, a.ExternalStreamPath);
                }
                if (!string.IsNullOrEmpty(a.SemanticPayloadHash))
                {
                    AppendField(hash, "SPH");
                    AppendField(hash, a.SemanticPayloadHash);
                }
            }

            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            return Convert.ToHexStringLower(digest);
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

                if (!options.IncludeResourceFiles
                    && (info.Kind == ProjectFileKind.ResourceFile
                        || info.Path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                        || info.Path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)))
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
            string rootDirectory,
            CancellationToken cancellationToken)
        {
            ProbeContainerMetadata(fullPath, scanInfo.Size, out var containerKind, out var compressionKind, out var bundleVersion, out var bundleUnityVersion);

            if (string.IsNullOrEmpty(containerKind))
            {
                containerKind = MapContainerKind(scanInfo);
            }

            uint? bundleFormatVersion = bundleVersion != 0
                ? bundleVersion
                : (scanInfo.BundleVersion != 0 ? scanInfo.BundleVersion : null);

            if (scanInfo.Kind == ProjectFileKind.ResourceFile || scanInfo.Kind == ProjectFileKind.Encrypted)
            {
                var nonContainerEntry = new PortableSnapshotFileEntry
                {
                    RelativePath = relativePath,
                    FileSize = scanInfo.Size,
                    FileSha256 = fileSha256,
                    UnityVersion = bundleUnityVersion ?? scanInfo.BundleUnityVersion ?? string.Empty,
                    FormatVersion = bundleFormatVersion ?? 0u,
                    BundleFormatVersion = bundleFormatVersion,
                    ContainerKind = containerKind,
                    ObjectCount = 0,
                    HasTypeTrees = null,
                    CompressionKind = compressionKind
                };
                return (nonContainerEntry, new List<PortableSnapshotAssetEntry>(0));
            }

            var fileAssets = new List<PortableSnapshotAssetEntry>();
            string unityVersion = bundleUnityVersion ?? scanInfo.BundleUnityVersion ?? string.Empty;
            uint formatVersion = bundleFormatVersion ?? 0u;
            bool? hasTypeTrees = null;

            using var manager = CreateSnapshotManager(lazyLoading: true);
            LoadSnapshotFile(manager, fullPath, cancellationToken);
            if (manager.assetsFileList.Count > 0)
            {
                var loadedFiles = manager.assetsFileList;
                fileAssets = ExtractAssetsFromSerializedFiles(
                    loadedFiles,
                    relativePath,
                    includeContentHashes,
                    rootDirectory,
                    cancellationToken);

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

            var entry = new PortableSnapshotFileEntry
            {
                RelativePath = relativePath,
                FileSize = scanInfo.Size,
                FileSha256 = fileSha256,
                UnityVersion = unityVersion,
                FormatVersion = formatVersion,
                BundleFormatVersion = bundleFormatVersion,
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
            string rootDirectory,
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
                    else if (RequiresFullObjectForSnapshot(type, sf))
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

                    var name = ResolveObjectName(parsedObj, type, objectReader);
                    containerMap.TryGetValue(info.m_PathID, out var containerPath);
                    containerPath ??= string.Empty;

                    var structuralFingerprint = ComputeStructuralFingerprint(type, info, parsedObj);
                    var hasExternalResource = TryGetExternalStreamedResourceInfo(
                        sf,
                        parsedObj,
                        out var resourceReader,
                        out var externalSourcePath,
                        out var externalOffset,
                        out var externalSize);
                    long? externalStreamOffset = hasExternalResource ? externalOffset : null;
                    string? externalStreamPath = hasExternalResource
                        ? ResolvePortableExternalStreamPath(rootDirectory, relativeFilePath, externalSourcePath)
                        : null;
                    string? contentHash = null;
                    string? semanticPayloadHash = null;
                    IReadOnlyList<PortableSnapshotExternalResource> externalResources =
                        Array.Empty<PortableSnapshotExternalResource>();
                    if (includeContentHashes)
                    {
                        string? resolvedResourceRelativePath = null;
                        string? resolvedResourceFullPath = null;
                        if (hasExternalResource
                            && TryResolveExternalResourceRelativePath(
                                rootDirectory,
                                relativeFilePath,
                                externalSourcePath,
                                out var candidateRelativePath))
                        {
                            try
                            {
                                var candidateFullPath = Path.Combine(
                                    rootDirectory,
                                    candidateRelativePath.Replace('/', Path.DirectorySeparatorChar));
                                var fileInfo = new FileInfo(candidateFullPath);
                                if (fileInfo.Exists
                                    && externalOffset <= fileInfo.Length
                                    && externalSize <= fileInfo.Length - externalOffset)
                                {
                                    resolvedResourceRelativePath = candidateRelativePath;
                                    resolvedResourceFullPath = candidateFullPath;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                or InvalidDataException or OverflowException)
                            {
                                resolvedResourceRelativePath = null;
                                resolvedResourceFullPath = null;
                            }
                        }

                        if (!hasExternalResource || resourceReader != null)
                        {
                            ComputeAssetContentAndSemanticHashes(
                                localReader,
                                sf,
                                info,
                                type,
                                parsedObj,
                                hasExternalResource,
                                resourceReader,
                                externalSourcePath,
                                externalOffset,
                                externalSize,
                                resolvedResourceRelativePath,
                                cancellationToken,
                                out contentHash,
                                out semanticPayloadHash,
                                out var externalResource);
                            if (externalResource == null
                                && resolvedResourceRelativePath != null
                                && resolvedResourceFullPath != null
                                && contentHash != null)
                            {
                                externalResource = CreateExternalResourceSignatureFromFile(
                                    resolvedResourceFullPath,
                                    resolvedResourceRelativePath,
                                    externalOffset,
                                    externalSize,
                                    cancellationToken);
                            }

                            if (externalResource != null)
                            {
                                externalResources = new[] { externalResource };
                                externalStreamPath = externalResource.RelativePath;
                            }
                        }
                        else if (resolvedResourceRelativePath != null && resolvedResourceFullPath != null)
                        {
                            var externalResource = CreateExternalResourceSignatureFromFile(
                                resolvedResourceFullPath,
                                resolvedResourceRelativePath,
                                externalOffset,
                                externalSize,
                                cancellationToken);
                            if (externalResource != null)
                            {
                                externalResources = new[] { externalResource };
                                externalStreamPath = externalResource.RelativePath;
                            }
                        }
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
                        ByteStart = info.byteStart,
                        ExternalStreamOffset = externalStreamOffset,
                        ExternalStreamPath = externalStreamPath,
                        StructuralFingerprint = structuralFingerprint,
                        ContentHash = contentHash,
                        SemanticPayloadHash = semanticPayloadHash,
                        ExternalResources = externalResources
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

        private static bool RequiresFullObjectForSnapshot(ClassIDType type, SerializedFile sf) =>
            MayHaveExternalStreamedResource(type, sf)
            || type is ClassIDType.TextAsset
                or ClassIDType.Material
                or ClassIDType.Sprite
                or ClassIDType.AnimationClip
                or ClassIDType.GameObject;

        private static string ResolveObjectName(Object? obj, ClassIDType type, ObjectReader reader)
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

            if (obj is ResourceManager || type == ClassIDType.ResourceManager)
            {
                return "ResourceManager";
            }

            try
            {
                if (type == ClassIDType.Shader)
                {
                    reader.Reset();
                    return Shader.ReadDisplayName(reader) ?? string.Empty;
                }

                reader.Reset();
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

            if (type == ClassIDType.MonoBehaviour)
            {
                AppendField(hash, "MonoBehaviour");
                AppendSerializedTypeSchema(hash, info.serializedType, includeByteSizeFallback: true, info.byteSize);
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }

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

        private static void ComputeAssetContentAndSemanticHashes(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            ClassIDType type,
            Object? parsedObj,
            bool hasExternalResource,
            ResourceReader? resourceReader,
            string externalSourcePath,
            long externalOffset,
            long externalSize,
            string? resolvedResourceRelativePath,
            CancellationToken cancellationToken,
            out string? contentHash,
            out string? semanticPayloadHash,
            out PortableSnapshotExternalResource? externalResource)
        {
            contentHash = null;
            semanticPayloadHash = null;
            externalResource = null;

            // Without a decoded streaming asset, its serialized bytes alone cannot prove content identity.
            if (info.byteSize > 0 && parsedObj == null && MayHaveExternalStreamedResource(type, sf))
            {
                return;
            }

            if (hasExternalResource && resourceReader == null)
            {
                return;
            }

            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                IncrementalHash? semanticHash = null;
                try
                {
                    AppendField(hash, "content-v1");

                    long size = info.byteSize;
                    if (info.byteStart < 0 || size < 0 || info.byteStart > localReader.BaseStream.Length - size)
                    {
                        throw new InvalidDataException("Serialized data lies outside the source file.");
                    }

                    localReader.Position = info.byteStart;
                    if (hasExternalResource && size > 0 && size <= MaxSemanticObjectBufferBytes)
                    {
                        int intSize = (int)size;
                        var objectBuffer = ArrayPool<byte>.Shared.Rent(intSize);
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            localReader.BaseStream.ReadExactly(objectBuffer.AsSpan(0, intSize));
                            hash.AppendData(objectBuffer, 0, intSize);

                            if (TryLocateExternalStreamMetadataSpan(
                                    objectBuffer.AsSpan(0, intSize),
                                    sf,
                                    parsedObj,
                                    externalSourcePath,
                                    externalOffset,
                                    externalSize,
                                    out int spanStart,
                                    out int spanEnd))
                            {
                                semanticHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                                AppendField(semanticHash, "semantic-v1");
                                AppendField(semanticHash, (int)type);
                                AppendRawSpan(semanticHash, objectBuffer.AsSpan(0, spanStart));
                                AppendField(semanticHash, externalSize);
                                AppendRawSpan(semanticHash, objectBuffer.AsSpan(spanEnd, intSize - spanEnd));
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(objectBuffer);
                        }
                    }
                    else if (size > 0)
                    {
                        var buffer = ArrayPool<byte>.Shared.Rent(Sha256BufferSize);
                        try
                        {
                            long remaining = size;
                            while (remaining > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int chunk = (int)Math.Min(remaining, Sha256BufferSize);
                                localReader.BaseStream.ReadExactly(buffer.AsSpan(0, chunk));
                                hash.AppendData(buffer, 0, chunk);
                                remaining -= chunk;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }

                    if (hasExternalResource)
                    {
                        var streamBuffer = ArrayPool<byte>.Shared.Rent(Sha256BufferSize);
                        IncrementalHash? intervalHash = null;
                        try
                        {
                            using var resource = resourceReader!.OpenReadSession();
                            AppendField(hash, "stream-v1");
                            AppendField(hash, resource.Size);
                            if (semanticHash != null)
                            {
                                AppendField(semanticHash, "stream-v1");
                                AppendField(semanticHash, resource.Size);
                            }

                            bool recordIntervals = !string.IsNullOrEmpty(resolvedResourceRelativePath)
                                && resource.Size == externalSize;
                            List<PortableSnapshotExternalResourceInterval>? intervals = null;
                            if (recordIntervals)
                            {
                                intervalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                                intervals = new List<PortableSnapshotExternalResourceInterval>(
                                    EstimateIntervalCount(resource.Size));
                            }

                            Span<byte> intervalDigest = stackalloc byte[32];
                            for (long offset = 0; offset < resource.Size;)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int chunk = (int)Math.Min(resource.Size - offset, Sha256BufferSize);
                                resource.ReadSegment(offset, streamBuffer, 0, chunk);
                                hash.AppendData(streamBuffer, 0, chunk);
                                semanticHash?.AppendData(streamBuffer, 0, chunk);
                                if (intervalHash != null)
                                {
                                    intervalHash.AppendData(streamBuffer, 0, chunk);
                                    intervalHash.TryGetHashAndReset(intervalDigest, out _);
                                    intervals!.Add(new PortableSnapshotExternalResourceInterval
                                    {
                                        Offset = offset,
                                        Size = chunk,
                                        Sha256 = Convert.ToHexStringLower(intervalDigest)
                                    });
                                }

                                offset += chunk;
                            }

                            if (intervals != null)
                            {
                                externalResource = new PortableSnapshotExternalResource
                                {
                                    RelativePath = resolvedResourceRelativePath!,
                                    Offset = externalOffset,
                                    Size = externalSize,
                                    IntervalHashes = intervals
                                };
                            }
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or InvalidDataException or UnauthorizedAccessException)
                        {
                            // External streamed resource (.resS / .resource) is missing, truncated, or unreadable:
                            // omit ContentHash and SemanticPayloadHash so comparison marks this asset unverified.
                            externalResource = null;
                            return;
                        }
                        finally
                        {
                            intervalHash?.Dispose();
                            ArrayPool<byte>.Shared.Return(streamBuffer);
                        }
                    }

                    Span<byte> digest = stackalloc byte[32];
                    hash.TryGetHashAndReset(digest, out _);
                    contentHash = Convert.ToHexStringLower(digest);
                    if (semanticHash != null)
                    {
                        semanticHash.TryGetHashAndReset(digest, out _);
                        semanticPayloadHash = Convert.ToHexStringLower(digest);
                    }
                }
                finally
                {
                    semanticHash?.Dispose();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
            {
                throw new InvalidDataException($"Could not hash asset {info.m_PathID} in '{sf.fileName}': {ex.Message}", ex);
            }
        }

        private static bool TryLocateExternalStreamMetadataSpan(
            ReadOnlySpan<byte> rawBytes,
            SerializedFile sf,
            Object? parsedObj,
            string externalSourcePath,
            long externalOffset,
            long externalSize,
            out int spanStart,
            out int spanEnd)
        {
            spanStart = 0;
            spanEnd = 0;
            if (rawBytes.IsEmpty || externalOffset < 0 || externalSize <= 0)
            {
                return false;
            }

            bool isBigEndian = sf.reader.Endian == EndianType.BigEndian;

            if (parsedObj is AudioClip && sf.version != null && sf.version.Length > 0 && sf.version[0] < 5)
            {
                if (rawBytes.Length >= 8
                    && externalOffset <= uint.MaxValue
                    && externalSize <= int.MaxValue
                    && ReadInt32Endian(rawBytes.Slice(rawBytes.Length - 8, 4), isBigEndian) == (int)externalSize
                    && ReadUInt32Endian(rawBytes.Slice(rawBytes.Length - 4, 4), isBigEndian) == (uint)externalOffset)
                {
                    spanStart = rawBytes.Length - 4;
                    spanEnd = rawBytes.Length;
                    return true;
                }

                return false;
            }

            if (string.IsNullOrEmpty(externalSourcePath))
            {
                return false;
            }

            int maxPathUtf8Bytes = Encoding.UTF8.GetMaxByteCount(externalSourcePath.Length);
            byte[]? rentedPathUtf8 = maxPathUtf8Bytes > 256 ? ArrayPool<byte>.Shared.Rent(maxPathUtf8Bytes) : null;
            try
            {
                Span<byte> pathUtf8Buffer = rentedPathUtf8 != null
                    ? rentedPathUtf8.AsSpan(0, maxPathUtf8Bytes)
                    : stackalloc byte[256];
                int pathUtf8Len = Encoding.UTF8.GetBytes(externalSourcePath, pathUtf8Buffer);
                ReadOnlySpan<byte> pathUtf8 = pathUtf8Buffer.Slice(0, pathUtf8Len);
                int alignPad = (4 - (pathUtf8Len & 3)) & 3;

                if (parsedObj is AudioClip or VideoClip)
                {
                    int alignedPathLen = pathUtf8Len + alignPad;
                    int structLen = 4 + alignedPathLen + 8 + 8;
                    if (structLen > rawBytes.Length)
                    {
                        return false;
                    }

                    for (int idx = rawBytes.Length - structLen; idx >= 0; idx--)
                    {
                        if (ReadInt32Endian(rawBytes.Slice(idx, 4), isBigEndian) == pathUtf8Len
                            && rawBytes.Slice(idx + 4, pathUtf8Len).SequenceEqual(pathUtf8)
                            && ReadInt64Endian(rawBytes.Slice(idx + 4 + alignedPathLen, 8), isBigEndian) == externalOffset
                            && ReadInt64Endian(rawBytes.Slice(idx + 4 + alignedPathLen + 8, 8), isBigEndian) == externalSize)
                        {
                            spanStart = idx;
                            spanEnd = idx + structLen;
                            return true;
                        }
                    }

                    return false;
                }

                bool primary64Bit = sf.version != null && sf.version.Length > 0 && sf.version[0] >= 2020;
                if (TryFindStreamingInfoSpan(rawBytes, pathUtf8, alignPad, externalOffset, externalSize, isBigEndian, primary64Bit, out spanStart, out spanEnd))
                {
                    return true;
                }

                return TryFindStreamingInfoSpan(rawBytes, pathUtf8, alignPad, externalOffset, externalSize, isBigEndian, !primary64Bit, out spanStart, out spanEnd);
            }
            finally
            {
                if (rentedPathUtf8 != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedPathUtf8);
                }
            }
        }

        private static bool TryFindStreamingInfoSpan(
            ReadOnlySpan<byte> rawBytes,
            ReadOnlySpan<byte> pathUtf8,
            int alignPad,
            long externalOffset,
            long externalSize,
            bool isBigEndian,
            bool offsetIs64Bit,
            out int spanStart,
            out int spanEnd)
        {
            spanStart = 0;
            spanEnd = 0;

            if (externalSize > uint.MaxValue || (!offsetIs64Bit && externalOffset > uint.MaxValue))
            {
                return false;
            }

            int offsetLen = offsetIs64Bit ? 8 : 4;
            int minLen = offsetLen + 4 + 4 + pathUtf8.Length;
            if (minLen > rawBytes.Length)
            {
                return false;
            }

            for (int idx = rawBytes.Length - minLen; idx >= 0; idx--)
            {
                bool offsetMatches = offsetIs64Bit
                    ? ReadInt64Endian(rawBytes.Slice(idx, 8), isBigEndian) == externalOffset
                    : ReadUInt32Endian(rawBytes.Slice(idx, 4), isBigEndian) == (uint)externalOffset;
                if (!offsetMatches)
                {
                    continue;
                }

                if (ReadUInt32Endian(rawBytes.Slice(idx + offsetLen, 4), isBigEndian) != (uint)externalSize)
                {
                    continue;
                }

                if (ReadInt32Endian(rawBytes.Slice(idx + offsetLen + 4, 4), isBigEndian) != pathUtf8.Length)
                {
                    continue;
                }

                if (!rawBytes.Slice(idx + offsetLen + 8, pathUtf8.Length).SequenceEqual(pathUtf8))
                {
                    continue;
                }

                spanStart = idx;
                int pathEnd = idx + offsetLen + 8 + pathUtf8.Length;
                spanEnd = Math.Min(rawBytes.Length, pathEnd + alignPad);
                return true;
            }

            return false;
        }

        private static string? ResolvePortableExternalStreamPath(
            string rootDirectory,
            string serializedRelativePath,
            string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return null;
            }

            if (TryResolveExternalResourceRelativePath(
                    rootDirectory,
                    serializedRelativePath,
                    sourcePath,
                    out var resolvedRelative))
            {
                return resolvedRelative;
            }

            var normalized = sourcePath.Trim().Replace('\\', '/');
            const string archivePrefix = "archive:/";
            if (normalized.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring(archivePrefix.Length);
            }

            if (Path.IsPathRooted(sourcePath))
            {
                try
                {
                    return NormalizeRelativePath(rootDirectory, sourcePath);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
                {
                    normalized = Path.GetFileName(normalized);
                }
            }

            normalized = normalized.TrimStart('/');
            if (string.IsNullOrEmpty(normalized))
            {
                return null;
            }

            if (ContainsForbiddenAbsoluteOrTraversalMarkers(normalized))
            {
                normalized = Path.GetFileName(normalized);
            }

            return string.IsNullOrEmpty(normalized) || ContainsForbiddenAbsoluteOrTraversalMarkers(normalized)
                ? null
                : normalized;
        }

        private static int ReadInt32Endian(ReadOnlySpan<byte> span, bool isBigEndian) =>
            isBigEndian ? BinaryPrimitives.ReadInt32BigEndian(span) : BinaryPrimitives.ReadInt32LittleEndian(span);

        private static uint ReadUInt32Endian(ReadOnlySpan<byte> span, bool isBigEndian) =>
            isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span);

        private static long ReadInt64Endian(ReadOnlySpan<byte> span, bool isBigEndian) =>
            isBigEndian ? BinaryPrimitives.ReadInt64BigEndian(span) : BinaryPrimitives.ReadInt64LittleEndian(span);

        private static void AppendRawSpan(IncrementalHash hash, ReadOnlySpan<byte> data)
        {
            Span<byte> lenPrefix = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, data.Length);
            hash.AppendData(lenPrefix);
            if (!data.IsEmpty)
            {
                hash.AppendData(data);
            }
        }

        internal static bool TryGetExternalStreamedResource(
            SerializedFile sf,
            Object? parsedObj,
            out ResourceReader? resourceReader)
        {
            var hasMetadata = TryGetExternalStreamedResourceInfo(
                sf,
                parsedObj,
                out resourceReader,
                out _,
                out _,
                out _);
            return hasMetadata && resourceReader != null;
        }

        internal static bool TryGetExternalStreamedResourceInfo(
            SerializedFile sf,
            Object? parsedObj,
            out ResourceReader? resourceReader,
            out string sourcePath,
            out long offset,
            out long size)
        {
            resourceReader = null;
            sourcePath = string.Empty;
            offset = 0;
            size = 0;

            switch (parsedObj)
            {
                case Texture2D texture when texture.m_StreamData is { size: > 0 } stream
                    && !string.IsNullOrEmpty(stream.path):
                    resourceReader = texture.image_data;
                    sourcePath = stream.path;
                    offset = stream.offset;
                    size = stream.size;
                    break;
                case Texture2DArray array when array.m_StreamData is { size: > 0 } arrayStream
                    && !string.IsNullOrEmpty(arrayStream.path):
                    resourceReader = array.image_data;
                    sourcePath = arrayStream.path;
                    offset = arrayStream.offset;
                    size = arrayStream.size;
                    break;
                case Texture3D texture3D when texture3D.m_StreamData is { size: > 0 } texture3DStream
                    && !string.IsNullOrEmpty(texture3DStream.path):
                    resourceReader = texture3D.image_data;
                    sourcePath = texture3DStream.path;
                    offset = texture3DStream.offset;
                    size = texture3DStream.size;
                    break;
                case Cubemap cubemap when cubemap.Image?.m_StreamData is { size: > 0 } cubeStream
                    && !string.IsNullOrEmpty(cubeStream.path):
                    resourceReader = cubemap.Image.image_data;
                    sourcePath = cubeStream.path;
                    offset = cubeStream.offset;
                    size = cubeStream.size;
                    break;
                case AudioClip clip when clip.m_Size > 0 && !string.IsNullOrEmpty(clip.m_Source):
                    resourceReader = clip.m_AudioData;
                    sourcePath = clip.m_Source;
                    offset = clip.m_Offset;
                    size = clip.m_Size;
                    break;
                case VideoClip video when video.m_ExternalResources is { m_Size: > 0 } external
                    && !string.IsNullOrEmpty(external.m_Source):
                    resourceReader = video.m_VideoData;
                    sourcePath = external.m_Source;
                    offset = external.m_Offset;
                    size = external.m_Size;
                    break;
                case Mesh mesh when mesh.m_StreamData is { size: > 0 } meshStream
                    && !string.IsNullOrEmpty(meshStream.path):
                    resourceReader = new ResourceReader(
                        meshStream.path,
                        sf,
                        meshStream.offset,
                        meshStream.size);
                    sourcePath = meshStream.path;
                    offset = meshStream.offset;
                    size = meshStream.size;
                    break;
                case AnimationClip animationClip
                    when animationClip.m_MuscleClip?.m_Clip?.m_ACLClip?.StreamingInfo is { size: > 0 } aclStream
                    && !string.IsNullOrEmpty(aclStream.path):
                    resourceReader = new ResourceReader(
                        aclStream.path,
                        sf,
                        aclStream.offset,
                        aclStream.size);
                    sourcePath = aclStream.path;
                    offset = aclStream.offset;
                    size = aclStream.size;
                    break;
            }

            return !string.IsNullOrEmpty(sourcePath) && offset >= 0 && size > 0;
        }

        private static int EstimateIntervalCount(long size) =>
            size <= 0 ? 0 : (int)Math.Min(int.MaxValue, ((size - 1) / Sha256BufferSize) + 1);

        internal static IReadOnlyList<T> FreezeList<T>(IReadOnlyList<T>? list, bool cloneMutable)
        {
            if (list == null || list.Count == 0)
            {
                return Array.Empty<T>();
            }

            if (!cloneMutable && list is System.Collections.ObjectModel.ReadOnlyCollection<T>)
            {
                return list;
            }

            if (cloneMutable)
            {
                var copy = new T[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    copy[i] = list[i];
                }

                return Array.AsReadOnly(copy);
            }

            if (list is T[] array)
            {
                return Array.AsReadOnly(array);
            }

            if (list is List<T> concreteList)
            {
                return concreteList.AsReadOnly();
            }

            var fallbackCopy = new T[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                fallbackCopy[i] = list[i];
            }

            return Array.AsReadOnly(fallbackCopy);
        }

        private static PortableSnapshotExternalResource? CreateExternalResourceSignatureFromFile(
            string fullPath,
            string relativePath,
            long offset,
            long size,
            CancellationToken cancellationToken)
        {
            if (offset < 0 || size <= 0)
            {
                return null;
            }

            try
            {
                using var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    Sha256BufferSize,
                    FileOptions.RandomAccess);
                if (offset > stream.Length || size > stream.Length - offset)
                {
                    return null;
                }

                var intervals = new List<PortableSnapshotExternalResourceInterval>(EstimateIntervalCount(size));

                using var intervalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(Sha256BufferSize);
                try
                {
                    Span<byte> digest = stackalloc byte[32];
                    for (long relativeOffset = 0; relativeOffset < size;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int intervalSize = (int)Math.Min(size - relativeOffset, Sha256BufferSize);
                        stream.Position = checked(offset + relativeOffset);
                        stream.ReadExactly(buffer.AsSpan(0, intervalSize));
                        intervalHash.AppendData(buffer, 0, intervalSize);
                        intervalHash.TryGetHashAndReset(digest, out _);
                        intervals.Add(new PortableSnapshotExternalResourceInterval
                        {
                            Offset = relativeOffset,
                            Size = intervalSize,
                            Sha256 = Convert.ToHexStringLower(digest)
                        });
                        relativeOffset += intervalSize;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                return new PortableSnapshotExternalResource
                {
                    RelativePath = relativePath,
                    Offset = offset,
                    Size = size,
                    IntervalHashes = intervals
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or OverflowException)
            {
                return null;
            }
        }

        private static bool TryResolveExternalResourceRelativePath(
            string rootDirectory,
            string serializedRelativePath,
            string sourcePath,
            out string relativePath)
        {
            relativePath = string.Empty;
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return false;
            }

            var normalizedSource = sourcePath.Trim().Replace('\\', '/');
            const string archivePrefix = "archive:/";
            if (normalizedSource.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                normalizedSource = normalizedSource.Substring(archivePrefix.Length);
                var archiveSeparator = normalizedSource.IndexOf('/');
                if (archiveSeparator >= 0)
                {
                    normalizedSource = normalizedSource.Substring(archiveSeparator + 1);
                }
            }

            var candidates = new List<string>(2);
            if (Path.IsPathRooted(normalizedSource))
            {
                try
                {
                    candidates.Add(NormalizeRelativePath(rootDirectory, normalizedSource));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
                {
                    return false;
                }
            }
            else
            {
                var directory = GetPosixDirectory(serializedRelativePath);
                var sibling = string.IsNullOrEmpty(directory)
                    ? normalizedSource
                    : directory + "/" + normalizedSource;
                if (TryValidatePortableRelativePath(sibling, out _))
                {
                    candidates.Add(sibling);
                }

                if (!string.Equals(sibling, normalizedSource, StringComparison.Ordinal)
                    && TryValidatePortableRelativePath(normalizedSource, out _))
                {
                    // The sibling candidate above follows ResourceReader's standalone-file lookup.
                    // Keep the root-relative candidate only when it names a distinct portable path.
                    candidates.Add(normalizedSource);
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                var fullPath = Path.Combine(
                    rootDirectory,
                    candidate.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                {
                    relativePath = candidate;
                    return true;
                }
            }

            return false;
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
                        compressionKind = TryProbeUnityFsStorageCompression(reader, signature, bundleVersion);
                    }
                    else if (signature == "UnityWeb")
                    {
                        bundleVersion = reader.ReadUInt32();
                        _ = reader.ReadStringToNull();
                        bundleUnityVersion = reader.ReadStringToNull();
                        compressionKind = bundleVersion == 6
                            ? TryProbeUnityFsStorageCompression(reader, signature, bundleVersion) ?? "LZMA"
                            : "LZMA";
                    }
                    else if (signature == "UnityRaw")
                    {
                        bundleVersion = reader.ReadUInt32();
                        _ = reader.ReadStringToNull();
                        bundleUnityVersion = reader.ReadStringToNull();
                        compressionKind = bundleVersion == 6
                            ? TryProbeUnityFsStorageCompression(reader, signature, bundleVersion) ?? "None"
                            : "None";
                    }
                    else if (signature == "TuanjieWeb")
                    {
                        bundleVersion = reader.ReadUInt32();
                        _ = reader.ReadStringToNull();
                        bundleUnityVersion = reader.ReadStringToNull();
                        if (bundleVersion == 6)
                        {
                            compressionKind = TryProbeUnityFsStorageCompression(reader, signature, bundleVersion);
                        }
                    }
                    else if (signature == "UnityArchive")
                    {
                        long archiveStart = reader.Position - 13;
                        long availableLength = reader.BaseStream.CanSeek ? reader.BaseStream.Length - archiveStart : -1;
                        uint firstU32 = reader.ReadUInt32();
                        if (IsUnityArchiveV6PlusLayout(reader.BaseStream, archiveStart, availableLength, firstU32))
                        {
                            bundleVersion = firstU32;
                            _ = reader.ReadStringToNull();
                            bundleUnityVersion = reader.ReadStringToNull();
                            compressionKind = TryProbeUnityFsStorageCompression(reader, signature, bundleVersion);
                        }
                        else if (TryReadUnityArchiveV5Metadata(reader, archiveStart, availableLength, firstU32, out uint v5Version, out string? v5Revision, out string? v5Compression))
                        {
                            bundleVersion = v5Version;
                            bundleUnityVersion = v5Revision;
                            compressionKind = v5Compression;
                        }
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

        private static bool IsUnityArchiveV6PlusLayout(Stream stream, long archiveStart, long availableLength, uint firstU32)
        {
            if (firstU32 is < 6 or > 9)
            {
                return false;
            }

            if (!stream.CanSeek || availableLength < 0)
            {
                return true;
            }

            long candidateHigh = (long)firstU32 << 32;
            if (availableLength <= candidateHigh)
            {
                return true;
            }

            long savedPos = stream.Position;
            try
            {
                long v6VersionOffset = checked(archiveStart + 17);
                if (v6VersionOffset < 0 || v6VersionOffset > stream.Length - 4)
                {
                    return true;
                }

                stream.Position = v6VersionOffset;
                Span<byte> lowBytes = stackalloc byte[4];
                if (stream.ReadAtLeast(lowBytes, 4, throwOnEndOfStream: false) != 4)
                {
                    return true;
                }

                long candidateHeaderOffset = candidateHigh | BinaryPrimitives.ReadUInt32BigEndian(lowBytes);
                bool looksLikeV6Strings = HasPrintableNullTerminatedAscii(stream, v6VersionOffset, 64, out long afterFirst)
                    && HasPrintableNullTerminatedAscii(stream, afterFirst, 64, out _);
                bool pointsToV5Header = candidateHeaderOffset >= 21
                    && candidateHeaderOffset <= availableLength - 4
                    && PeekUInt32BE(stream, checked(archiveStart + candidateHeaderOffset)) == 5u
                    && HasPrintableNullTerminatedAscii(stream, checked(archiveStart + candidateHeaderOffset + 4), 64, out long afterTarget)
                    && HasPrintableNullTerminatedAscii(stream, afterTarget, 64, out _);
                return !(pointsToV5Header && !looksLikeV6Strings);
            }
            finally
            {
                stream.Position = savedPos;
            }
        }

        private static uint PeekUInt32BE(Stream stream, long offset)
        {
            stream.Position = offset;
            Span<byte> bytes = stackalloc byte[4];
            return stream.ReadAtLeast(bytes, 4, throwOnEndOfStream: false) == 4
                ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
                : 0u;
        }

        private static bool HasPrintableNullTerminatedAscii(Stream stream, long offset, int maxLength, out long nextOffset)
        {
            nextOffset = offset;
            if (offset < 0 || offset >= stream.Length || maxLength <= 0)
            {
                return false;
            }

            stream.Position = offset;
            Span<byte> buffer = stackalloc byte[Math.Min(maxLength, 64)];
            int toRead = (int)Math.Min(buffer.Length, stream.Length - offset);
            int read = stream.ReadAtLeast(buffer[..toRead], toRead, throwOnEndOfStream: false);
            for (int i = 0; i < read; i++)
            {
                byte b = buffer[i];
                if (b == 0)
                {
                    nextOffset = offset + i + 1;
                    return i > 0;
                }
                if (b is < 0x20 or > 0x7E)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool TryReadUnityArchiveV5Metadata(
            FileReader reader,
            long archiveStart,
            long availableLength,
            uint firstU32,
            out uint version,
            out string? unityRevision,
            out string? compressionKind)
        {
            version = 0;
            unityRevision = null;
            compressionKind = null;

            long headerOffset;
            if (firstU32 == 0)
            {
                headerOffset = reader.ReadUInt32();
            }
            else if (reader.BaseStream.CanSeek && firstU32 <= int.MaxValue && availableLength > ((long)firstU32 << 32))
            {
                headerOffset = ((long)firstU32 << 32) | reader.ReadUInt32();
            }
            else
            {
                return false;
            }

            if (headerOffset < 21 || headerOffset > availableLength - 4)
            {
                return false;
            }

            reader.Position = checked(archiveStart + headerOffset);
            uint formatVersion = reader.ReadUInt32();
            if (formatVersion != 5)
            {
                version = formatVersion;
                return false;
            }

            _ = reader.ReadStringToNull();
            unityRevision = reader.ReadStringToNull();
            byte[] guid = reader.ReadBytes(16);
            if (guid.Length != 16)
            {
                return false;
            }
            _ = reader.ReadUInt32();
            _ = reader.ReadUInt32();
            uint storageInfoOffset = reader.ReadUInt32();
            if (headerOffset > long.MaxValue - storageInfoOffset)
            {
                return false;
            }

            long storageInfoPos = headerOffset + storageInfoOffset;
            if (storageInfoPos < reader.Position - archiveStart || storageInfoPos >= availableLength)
            {
                return false;
            }

            reader.Position = checked(archiveStart + storageInfoPos);
            uint dataOffset = reader.ReadUInt32();
            uint numNodes = reader.ReadUInt32();
            if (dataOffset > availableLength || (long)numNodes * 21L > reader.BaseStream.Length - reader.Position)
            {
                return false;
            }

            for (uint i = 0; i < numNodes; i++)
            {
                if (reader.BaseStream.Length - reader.Position < 21)
                {
                    return false;
                }
                reader.Position += 20;
                _ = reader.ReadStringToNull();
            }

            uint numBlocks = reader.ReadUInt32();
            long remaining = reader.BaseStream.Length - reader.Position;
            if (remaining < 24L || (ulong)numBlocks > (ulong)(remaining - 24L) / 24UL)
            {
                return false;
            }

            ulong prevUncompressedOffset = reader.ReadUInt64();
            if (prevUncompressedOffset > (ulong)long.MaxValue)
            {
                return false;
            }

            for (uint i = 0; i < numBlocks; i++)
            {
                ulong nextUncompressedOffset = reader.ReadUInt64();
                if (nextUncompressedOffset < prevUncompressedOffset
                    || nextUncompressedOffset - prevUncompressedOffset > uint.MaxValue)
                {
                    return false;
                }
                prevUncompressedOffset = nextUncompressedOffset;
            }

            var observed = new HashSet<string>(StringComparer.Ordinal);
            var blockInfos = new (ulong FileOffset, uint Codec, ulong NextFileOffset)[numBlocks];
            ulong prevFileOffset = 0;
            ulong lastFileOffset = 0;
            for (ulong j = 0; j <= numBlocks; j++)
            {
                ulong fileOffset = reader.ReadUInt64();
                uint codec = reader.ReadUInt32();
                _ = reader.ReadUInt32();
                if (fileOffset > (ulong)long.MaxValue)
                {
                    return false;
                }
                if (j > 0)
                {
                    if (fileOffset < prevFileOffset || fileOffset - prevFileOffset > uint.MaxValue)
                    {
                        return false;
                    }
                    blockInfos[j - 1].NextFileOffset = fileOffset;
                }
                if (j < numBlocks)
                {
                    if (codec > 0x3Fu)
                    {
                        return false;
                    }
                    blockInfos[j] = (fileOffset, codec, 0UL);
                }
                prevFileOffset = fileOffset;
                lastFileOffset = fileOffset;
            }

            if (numBlocks > 0 && (long)lastFileOffset > availableLength - dataOffset)
            {
                return false;
            }

            Span<byte> magic = stackalloc byte[4];
            long absDataOffset = checked(archiveStart + dataOffset);
            for (int i = 0; i < blockInfos.Length; i++)
            {
                var (fileOffset, codec, nextFileOffset) = blockInfos[i];
                int? zstdCodecId = null;
                if (codec > 4
                    && nextFileOffset > fileOffset
                    && absDataOffset <= reader.BaseStream.Length - 4
                    && fileOffset <= (ulong)(reader.BaseStream.Length - 4 - absDataOffset))
                {
                    long blockPos = absDataOffset + (long)fileOffset;
                    reader.Position = blockPos;
                    if (reader.BaseStream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4
                        && (codec == 5 || ZstdBlockCompressionProvider.IsZstdFrame(magic)))
                    {
                        zstdCodecId = (int)codec;
                    }
                }
                observed.Add(FormatCompressionType((CompressionType)codec, zstdCodecId));
            }

            version = 5u;
            if (observed.Count == 1)
            {
                compressionKind = observed.First();
            }
            else if (observed.Count == 2 && observed.Contains("None"))
            {
                compressionKind = observed.First(static c => !string.Equals(c, "None", StringComparison.Ordinal));
            }
            else if (observed.Count > 1)
            {
                compressionKind = "Mixed";
            }
            return true;
        }

        private static string? TryProbeUnityFsStorageCompression(FileReader reader, string signature, uint bundleVersion)
        {
            try
            {
                long bundleSize = reader.ReadInt64();
                uint compressedBlocksInfoSize = reader.ReadUInt32();
                uint uncompressedBlocksInfoSize = reader.ReadUInt32();
                var flags = (ArchiveFlags)reader.ReadUInt32();
                if (signature is not ("UnityFS" or "UnityArchive"))
                {
                    _ = reader.ReadByte();
                }

                if (bundleVersion >= 7)
                {
                    reader.AlignStream(16);
                }

                var headerCompression = (CompressionType)(flags & ArchiveFlags.CompressionTypeMask);
                if (compressedBlocksInfoSize == 0
                    || uncompressedBlocksInfoSize == 0
                    || compressedBlocksInfoSize > MaxProbeBlocksInfoBytes
                    || uncompressedBlocksInfoSize > MaxProbeBlocksInfoBytes
                    || compressedBlocksInfoSize > reader.BaseStream.Length)
                {
                    return FormatCompressionType(headerCompression, zstdCodecId: null);
                }

                byte[] blocksInfoBytes;
                if ((flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0)
                {
                    long endPos = bundleSize > 0 && bundleSize <= reader.BaseStream.Length
                        ? bundleSize
                        : reader.BaseStream.Length;
                    if (compressedBlocksInfoSize > endPos)
                    {
                        return FormatCompressionType(headerCompression, zstdCodecId: null);
                    }

                    reader.Position = endPos - compressedBlocksInfoSize;
                    blocksInfoBytes = reader.ReadBytes((int)compressedBlocksInfoSize);
                }
                else
                {
                    if (compressedBlocksInfoSize > reader.BaseStream.Length - reader.Position)
                    {
                        return FormatCompressionType(headerCompression, zstdCodecId: null);
                    }

                    blocksInfoBytes = reader.ReadBytes((int)compressedBlocksInfoSize);
                }

                int? detectedZstdCodecId = headerCompression is not (CompressionType.None or CompressionType.Lz4 or CompressionType.Lz4HC or CompressionType.Lzma)
                    && ((int)headerCompression == 5 || ZstdBlockCompressionProvider.IsZstdFrame(blocksInfoBytes))
                        ? (int)headerCompression
                        : null;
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
                            return FormatCompressionType(headerCompression, detectedZstdCodecId);
                        }
                        break;
                    case CompressionType.Lzma:
                        uncompressedBlocksInfo = new byte[uncompressedBlocksInfoSize];
                        using (var inMs = new ReadOnlyMemoryStream(blocksInfoBytes))
                        using (var outMs = new WritableMemoryStream(uncompressedBlocksInfo))
                        {
                            SevenZipHelper.StreamDecompress(inMs, outMs, compressedBlocksInfoSize, uncompressedBlocksInfoSize);
                        }
                        break;
                    default:
                        if (detectedZstdCodecId.HasValue)
                        {
                            uncompressedBlocksInfo = new byte[uncompressedBlocksInfoSize];
                            if (!TryDecompressZstdBlocksInfo(blocksInfoBytes, uncompressedBlocksInfo))
                            {
                                return FormatCompressionType(headerCompression, detectedZstdCodecId);
                            }
                            break;
                        }
                        return FormatCompressionType(headerCompression, detectedZstdCodecId);
                }

                int entrySize = bundleVersion == 9 ? 18 : 10;
                using var ms = new ReadOnlyMemoryStream(uncompressedBlocksInfo);
                using var br = new EndianBinaryReader(ms);
                if (ms.Length < 20)
                {
                    return FormatCompressionType(headerCompression, detectedZstdCodecId);
                }

                _ = br.ReadBytes(16); // UncompressedDataHash
                int blockCount = br.ReadInt32();
                if (blockCount <= 0 || (long)blockCount * entrySize > ms.Length - ms.Position)
                {
                    return FormatCompressionType(headerCompression, detectedZstdCodecId);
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
                    observed.Add(FormatCompressionType(blockCompression, detectedZstdCodecId));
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

        private static bool TryDecompressZstdBlocksInfo(ReadOnlySpan<byte> compressed, Span<byte> destination)
        {
            if (!ZstdBlockCompressionProvider.IsZstdFrame(compressed))
            {
                return false;
            }

            try
            {
                using var decoder = new ZstandardDecoder();
                int srcOffset = 0;
                int dstOffset = 0;
                while (true)
                {
                    var status = decoder.Decompress(
                        compressed.Slice(srcOffset),
                        destination.Slice(dstOffset),
                        out int consumed,
                        out int written);
                    srcOffset += consumed;
                    dstOffset += written;

                    if (status == OperationStatus.Done)
                    {
                        if (srcOffset < compressed.Length)
                        {
                            if (consumed == 0)
                            {
                                return false;
                            }
                            decoder.Reset();
                            continue;
                        }

                        return dstOffset == destination.Length;
                    }

                    if (status == OperationStatus.DestinationTooSmall)
                    {
                        if (dstOffset >= destination.Length || (consumed == 0 && written == 0))
                        {
                            return false;
                        }

                        continue;
                    }

                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string FormatCompressionType(CompressionType compression, int? zstdCodecId = null)
        {
            int raw = (int)compression;
            if (raw == 5 || (zstdCodecId.HasValue && raw == zstdCodecId.Value))
            {
                return "Zstd";
            }

            return compression switch
            {
                CompressionType.None => "None",
                CompressionType.Lzma => "LZMA",
                CompressionType.Lz4 => "LZ4",
                CompressionType.Lz4HC => "LZ4HC",
                CompressionType.Lzham => "LZHAM",
                _ => $"Custom({raw})"
            };
        }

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

        private static bool ExternalResourceIntervalsMatch(
            string fullPath,
            IReadOnlyList<ExternalResourceIntervalSignature> signatures,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(fullPath)
                || signatures == null
                || signatures.Count == 0
                || !File.Exists(fullPath))
            {
                return false;
            }

            try
            {
                using var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    Sha256BufferSize,
                    FileOptions.RandomAccess);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(Sha256BufferSize);
                try
                {
                    var observed = new Dictionary<(long Offset, long Size), string>();
                    for (int i = 0; i < signatures.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var signature = signatures[i];
                        if (signature.Offset < 0
                            || signature.Size <= 0
                            || signature.Offset > stream.Length
                            || signature.Size > stream.Length - signature.Offset
                            || !IsValidSha256Hex(signature.Sha256))
                        {
                            return false;
                        }

                        var key = (signature.Offset, signature.Size);
                        if (!observed.TryGetValue(key, out var actualHash))
                        {
                            actualHash = ComputeFileRangeSha256(stream, hash, buffer, signature.Offset, signature.Size, cancellationToken);
                            observed[key] = actualHash;
                        }

                        if (!string.Equals(actualHash, signature.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }

                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
            {
                return false;
            }
        }

        private static string ComputeFileRangeSha256(
            FileStream stream,
            IncrementalHash hash,
            byte[] buffer,
            long offset,
            long size,
            CancellationToken cancellationToken)
        {
            stream.Position = offset;
            long remaining = size;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = (int)Math.Min(remaining, Sha256BufferSize);
                stream.ReadExactly(buffer.AsSpan(0, chunk));
                hash.AppendData(buffer, 0, chunk);
                remaining -= chunk;
            }

            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            return Convert.ToHexStringLower(digest);
        }

        private static bool ExternalResourcesUnchangedForFile(
            IReadOnlyList<PortableSnapshotAssetEntry>? assets,
            IReadOnlySet<string>? changedResourcePaths,
            IReadOnlySet<string> currentPathSet,
            bool includeResourceFiles,
            string rootFullPath,
            CancellationToken cancellationToken)
        {
            if (assets == null || assets.Count == 0)
            {
                return false;
            }

            for (int assetIndex = 0; assetIndex < assets.Count; assetIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var asset = assets[assetIndex];
                if (asset == null)
                {
                    return false;
                }

                var mayHaveExternalResource = MayHaveExternalStreamedResource(asset.Type)
                    || asset.Type == ClassIDType.UnknownType;
                if (!mayHaveExternalResource)
                {
                    continue;
                }

                var resources = asset.ExternalResources;
                if (resources == null)
                {
                    return false;
                }

                if (resources.Count == 0)
                {
                    // A streamed type without a recorded range cannot certify a loose companion.
                    // Embedded archive data remains covered by the serialized container hash, but
                    // an excluded resource set has no evidence with which to prove that case.
                    // Any changed resource file also invalidates this unsupported coverage because
                    // its actual source path is unknown.
                    if (!includeResourceFiles
                        || asset.Type == ClassIDType.UnknownType
                        || asset.ContentHash == null)
                    {
                        return false;
                    }

                    continue;
                }

                for (int resourceIndex = 0; resourceIndex < resources.Count; resourceIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var resource = resources[resourceIndex];
                    if (resource == null
                        || !currentPathSet.Contains(resource.RelativePath))
                    {
                        return false;
                    }

                    if (changedResourcePaths == null || !changedResourcePaths.Contains(resource.RelativePath))
                    {
                        continue;
                    }

                    var signatures = CreateResourceIntervalSignatures(resource);
                    if (signatures.Count == 0)
                    {
                        return false;
                    }

                    var fullPath = Path.Combine(
                        rootFullPath,
                        resource.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    if (!ExternalResourceIntervalsMatch(fullPath, signatures, cancellationToken))
                    {
                        return false;
                    }
                }
            }

            // No recorded resource range was changed. Reusing the serialized file is safe because
            // its own full SHA256 was already recomputed above.
            return true;
        }

        private static List<ExternalResourceIntervalSignature> CreateResourceIntervalSignatures(
            PortableSnapshotExternalResource resource)
        {
            var signatures = new List<ExternalResourceIntervalSignature>();
            if (resource == null || resource.IntervalHashes == null)
            {
                return signatures;
            }

            for (int i = 0; i < resource.IntervalHashes.Count; i++)
            {
                var interval = resource.IntervalHashes[i];
                if (interval == null)
                {
                    return new List<ExternalResourceIntervalSignature>();
                }

                try
                {
                    signatures.Add(new ExternalResourceIntervalSignature(
                        checked(resource.Offset + interval.Offset),
                        interval.Size,
                        interval.Sha256));
                }
                catch (OverflowException)
                {
                    return new List<ExternalResourceIntervalSignature>();
                }
            }

            return signatures;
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

        private static bool IsFilesSorted(IReadOnlyList<PortableSnapshotFileEntry> files)
        {
            for (int i = 1; i < files.Count; i++)
            {
                if (string.CompareOrdinal(files[i - 1].RelativePath ?? string.Empty, files[i].RelativePath ?? string.Empty) > 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsAssetsSorted(IReadOnlyList<PortableSnapshotAssetEntry> assets)
        {
            for (int i = 1; i < assets.Count; i++)
            {
                var prev = assets[i - 1];
                var curr = assets[i];
                int cmp = string.CompareOrdinal(prev.RelativeFilePath ?? string.Empty, curr.RelativeFilePath ?? string.Empty);
                if (cmp == 0)
                {
                    cmp = string.CompareOrdinal(prev.SerializedFileName ?? string.Empty, curr.SerializedFileName ?? string.Empty);
                }
                if (cmp == 0)
                {
                    cmp = prev.PathId.CompareTo(curr.PathId);
                }
                if (cmp == 0)
                {
                    cmp = ((int)prev.Type).CompareTo((int)curr.Type);
                }
                if (cmp > 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsExternalResourcesSorted(IReadOnlyList<PortableSnapshotExternalResource> resources)
        {
            for (int i = 1; i < resources.Count; i++)
            {
                var prev = resources[i - 1];
                var curr = resources[i];
                int cmp = string.CompareOrdinal(prev?.RelativePath ?? string.Empty, curr?.RelativePath ?? string.Empty);
                if (cmp == 0)
                {
                    cmp = (prev?.Offset ?? 0L).CompareTo(curr?.Offset ?? 0L);
                }
                if (cmp == 0)
                {
                    cmp = (prev?.Size ?? 0L).CompareTo(curr?.Size ?? 0L);
                }
                if (cmp > 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsIntervalHashesSorted(IReadOnlyList<PortableSnapshotExternalResourceInterval> intervals)
        {
            for (int i = 1; i < intervals.Count; i++)
            {
                var prev = intervals[i - 1];
                var curr = intervals[i];
                int cmp = (prev?.Offset ?? 0L).CompareTo(curr?.Offset ?? 0L);
                if (cmp == 0)
                {
                    cmp = (prev?.Size ?? 0L).CompareTo(curr?.Size ?? 0L);
                }
                if (cmp == 0)
                {
                    cmp = string.CompareOrdinal(prev?.Sha256 ?? string.Empty, curr?.Sha256 ?? string.Empty);
                }
                if (cmp > 0)
                {
                    return false;
                }
            }

            return true;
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

        private static void AppendField(IncrementalHash hash, int value)
        {
            Span<byte> buf = stackalloc byte[36];
            Utf8Formatter.TryFormat(value, buf.Slice(4), out int written);
            BinaryPrimitives.WriteInt32LittleEndian(buf, written);
            hash.AppendData(buf.Slice(0, 4 + written));
        }

        private static void AppendField(IncrementalHash hash, uint value)
        {
            Span<byte> buf = stackalloc byte[36];
            Utf8Formatter.TryFormat(value, buf.Slice(4), out int written);
            BinaryPrimitives.WriteInt32LittleEndian(buf, written);
            hash.AppendData(buf.Slice(0, 4 + written));
        }

        private static void AppendField(IncrementalHash hash, long value)
        {
            Span<byte> buf = stackalloc byte[36];
            Utf8Formatter.TryFormat(value, buf.Slice(4), out int written);
            BinaryPrimitives.WriteInt32LittleEndian(buf, written);
            hash.AppendData(buf.Slice(0, 4 + written));
        }

        private static void AppendField(IncrementalHash hash, string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                Span<byte> zeroLen = stackalloc byte[4];
                zeroLen.Clear();
                hash.AppendData(zeroLen);
                return;
            }

            if (value.Length <= 128)
            {
                Span<byte> buf = stackalloc byte[4 + (128 * 3)];
                int byteCount = Encoding.UTF8.GetBytes(value, buf.Slice(4));
                BinaryPrimitives.WriteInt32LittleEndian(buf, byteCount);
                hash.AppendData(buf.Slice(0, 4 + byteCount));
                return;
            }

            int totalUtf8Bytes = Encoding.UTF8.GetByteCount(value);
            Span<byte> lenPrefix = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, totalUtf8Bytes);
            hash.AppendData(lenPrefix);

            const int chunkByteSize = 16 * 1024;
            int rentSize = Math.Min(totalUtf8Bytes, chunkByteSize);
            byte[] rented = ArrayPool<byte>.Shared.Rent(rentSize);
            try
            {
                var encoder = Encoding.UTF8.GetEncoder();
                ReadOnlySpan<char> remaining = value.AsSpan();
                while (!remaining.IsEmpty)
                {
                    encoder.Convert(remaining, rented.AsSpan(0, rentSize), flush: true, out int charsUsed, out int bytesUsed, out bool completed);
                    if (bytesUsed > 0)
                    {
                        hash.AppendData(rented, 0, bytesUsed);
                    }

                    remaining = remaining.Slice(charsUsed);
                    if (completed)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

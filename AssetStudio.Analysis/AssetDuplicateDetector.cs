#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Analysis
{
    public enum DuplicateDetectionKind
    {
        ExactContentHash = 0,
        StructuralSignature = 1
    }

    public sealed class DuplicateAssetMember
    {
        public string RelativeFilePath { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public long PathId { get; init; }
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string ContainerPath { get; init; } = string.Empty;
        public long SerializedByteSize { get; init; }
        public long ExternalStreamedByteSize { get; init; }
        public long TotalByteSize => SerializedByteSize + ExternalStreamedByteSize;
        public string? ContentHash { get; init; }
        public string StructuralSignature { get; init; } = string.Empty;
        public bool IsCanonicalRepresentative { get; init; }
    }

    public sealed class DuplicateAssetGroup
    {
        public DuplicateDetectionKind Kind { get; init; }
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string Fingerprint { get; init; } = string.Empty;
        public string StructuralSummary { get; init; } = string.Empty;
        public DuplicateAssetMember CanonicalRepresentative { get; init; } = new();
        public IReadOnlyList<DuplicateAssetMember> Members { get; init; } = Array.Empty<DuplicateAssetMember>();
        public int MemberCount => Members.Count;
        public int DuplicateCount => Math.Max(0, Members.Count - 1);
        public long RepresentativeByteSize { get; init; }
        public long WastedBytes { get; init; }
        public int DistinctContainerCount { get; init; }
        public IReadOnlyList<string> Containers { get; init; } = Array.Empty<string>();
        public bool HasDifferentContentHashes { get; init; }
    }

    public sealed class DuplicateDetectionOptions
    {
        public bool DetectExactDuplicates { get; set; } = true;
        public bool DetectStructuralDuplicates { get; set; } = true;
        public bool ExcludeExactMatchesFromStructuralGroups { get; set; }
        public bool VerifyExactByteEquivalence { get; set; }
        public IReadOnlySet<ClassIDType>? TypeFilter { get; set; }
        public long MinByteSize { get; set; }
        public DateTimeOffset? GeneratedUtcOverride { get; set; }
    }

    public sealed class DuplicateDetectionReport
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string SourceLabel { get; init; } = string.Empty;
        public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;
        public int TotalAssetsInspected { get; init; }
        public int AssetsWithContentHash { get; init; }
        public int ExactDuplicateGroupCount { get; init; }
        public int ExactDuplicateAssetCount { get; init; }
        public long TotalExactWastedBytes { get; init; }
        public int StructuralDuplicateGroupCount { get; init; }
        public int StructuralDuplicateAssetCount { get; init; }
        public long TotalStructuralRedundantBytes { get; init; }
        public int CandidatesEvaluated { get; init; }
        public int EliminatedBySizeCount { get; init; }
        public int EliminatedByPartialHashCount { get; init; }
        public int FullPayloadHashCount { get; init; }
        public long PayloadBytesRead { get; init; }
        public int ExactByteConfirmations { get; init; }
        public IReadOnlyList<DuplicateAssetGroup> ExactGroups { get; init; } = Array.Empty<DuplicateAssetGroup>();
        public IReadOnlyList<DuplicateAssetGroup> StructuralGroups { get; init; } = Array.Empty<DuplicateAssetGroup>();
    }

    public static class AssetDuplicateDetector
    {
        private const int StreamBufferSize = 128 * 1024;
        private const int PartialSampleChunkBytes = 1024;
        private const long PartialHashThresholdBytes = 4096;
        private const int TextAssetHeaderProbeBytes = 64;

        private const byte FlagExcludedByMinSize = 1 << 0;
        private const byte FlagMayHaveStreamed = 1 << 1;
        private const byte FlagHeaderRead = 1 << 2;
        private const byte FlagHeaderFailed = 1 << 3;
        private const byte FlagHasExternalStream = 1 << 4;
        private const byte FlagHasPartialDigest = 1 << 5;
        private const byte FlagHasContentDigest = 1 << 6;
        private const byte FlagHasStructuralDigest = 1 << 7;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");

        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter() }
        };

        internal readonly struct HashDigest256 : IEquatable<HashDigest256>
        {
            public readonly ulong A;
            public readonly ulong B;
            public readonly ulong C;
            public readonly ulong D;

            public HashDigest256(ulong a, ulong b, ulong c, ulong d)
            {
                A = a;
                B = b;
                C = c;
                D = d;
            }

            public static HashDigest256 FromBytes(ReadOnlySpan<byte> bytes) =>
                new(
                    BinaryPrimitives.ReadUInt64LittleEndian(bytes),
                    BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8)),
                    BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16)),
                    BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(24)));

            public static bool TryParseHex(ReadOnlySpan<char> hex, out HashDigest256 digest)
            {
                if (hex.Length != 64)
                {
                    digest = default;
                    return false;
                }

                Span<byte> bytes = stackalloc byte[32];
                if (Convert.FromHexString(hex, bytes, out _, out int written) != OperationStatus.Done || written != 32)
                {
                    digest = default;
                    return false;
                }

                digest = FromBytes(bytes);
                return true;
            }

            public string ToHexStringLower()
            {
                Span<byte> bytes = stackalloc byte[32];
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, A);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.Slice(8), B);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.Slice(16), C);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.Slice(24), D);
                return Convert.ToHexStringLower(bytes);
            }

            public bool Equals(HashDigest256 other) =>
                A == other.A && B == other.B && C == other.C && D == other.D;

            public override bool Equals(object? obj) => obj is HashDigest256 other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(A, B, C, D);
        }

        private readonly struct CandidateSlot
        {
            public readonly int FileIndex;
            public readonly int ObjectIndex;
            public readonly long PathId;
            public readonly long ByteStart;
            public readonly uint ByteSize;
            public readonly ClassIDType Type;

            public CandidateSlot(int fileIndex, int objectIndex, long pathId, long byteStart, uint byteSize, ClassIDType type)
            {
                FileIndex = fileIndex;
                ObjectIndex = objectIndex;
                PathId = pathId;
                ByteStart = byteStart;
                ByteSize = byteSize;
                Type = type;
            }
        }

        private struct BucketHead
        {
            public int FirstSlot;
            public int Count;
        }

        private readonly struct StreamDescriptor
        {
            public readonly string Path;
            public readonly long Offset;
            public readonly long Size;

            public StreamDescriptor(string path, long offset, long size)
            {
                Path = path;
                Offset = offset;
                Size = size;
            }
        }

        private sealed class DetectionMetrics
        {
            public int CandidatesEvaluated;
            public int EliminatedBySizeCount;
            public int EliminatedByPartialHashCount;
            public int FullPayloadHashCount;
            public long PayloadBytesRead;
            public int ExactByteConfirmations;
        }

        private sealed class CandidateGroupWorkItem
        {
            public readonly ClassIDType AssetType;
            public readonly HashDigest256 Digest;
            public readonly List<int> SlotIndices;

            public CandidateGroupWorkItem(ClassIDType assetType, HashDigest256 digest, List<int> slotIndices)
            {
                AssetType = assetType;
                Digest = digest;
                SlotIndices = slotIndices;
            }
        }

        private sealed record CandidateRecord(
            string RelativeFilePath,
            string SerializedFileName,
            long PathId,
            ClassIDType AssetType,
            string Name,
            string ContainerPath,
            long SerializedByteSize,
            long ExternalStreamedByteSize,
            HashDigest256 ContentDigest,
            bool HasContentHash,
            string? ContentHashOverride,
            HashDigest256 StructuralDigest,
            bool HasStructuralSignature,
            string? StructuralSignatureOverride,
            string StructuralSummary)
        {
            public string? ResolveContentHashHex() =>
                HasContentHash ? (ContentHashOverride ?? ContentDigest.ToHexStringLower()) : null;

            public string ResolveStructuralSignatureHex() =>
                HasStructuralSignature ? (StructuralSignatureOverride ?? StructuralDigest.ToHexStringLower()) : string.Empty;
        }

        public static DuplicateDetectionReport DetectFromSnapshot(
            PortableBuildSnapshot snapshot,
            DuplicateDetectionOptions? options = null,
            string? sourceLabel = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ct.ThrowIfCancellationRequested();
            options ??= new DuplicateDetectionOptions();

            var records = new List<CandidateRecord>(snapshot.Assets.Count);
            for (int i = 0; i < snapshot.Assets.Count; i++)
            {
                if ((i & 0xFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var asset = snapshot.Assets[i];
                if (options.TypeFilter != null && !options.TypeFilter.Contains(asset.Type))
                {
                    continue;
                }

                long extSize = 0;
                if (asset.ExternalResources != null)
                {
                    for (int r = 0; r < asset.ExternalResources.Count; r++)
                    {
                        extSize += asset.ExternalResources[r].Size;
                    }
                }

                long totalSize = asset.ByteSize + extSize;
                if (totalSize < options.MinByteSize)
                {
                    continue;
                }

                bool hasContent = false;
                HashDigest256 contentDigest = default;
                string? contentOverride = null;
                if (!string.IsNullOrEmpty(asset.ContentHash))
                {
                    hasContent = true;
                    if (HashDigest256.TryParseHex(asset.ContentHash.AsSpan(), out var parsedContent))
                    {
                        contentDigest = parsedContent;
                    }
                    else
                    {
                        contentOverride = asset.ContentHash;
                    }
                }

                bool hasStruct = false;
                HashDigest256 structDigest = default;
                string? structOverride = null;
                if (!string.IsNullOrEmpty(asset.StructuralFingerprint))
                {
                    hasStruct = true;
                    if (HashDigest256.TryParseHex(asset.StructuralFingerprint.AsSpan(), out var parsedStruct))
                    {
                        structDigest = parsedStruct;
                    }
                    else
                    {
                        structOverride = asset.StructuralFingerprint;
                    }
                }

                records.Add(new CandidateRecord(
                    RelativeFilePath: asset.RelativeFilePath,
                    SerializedFileName: asset.SerializedFileName,
                    PathId: asset.PathId,
                    AssetType: asset.Type,
                    Name: asset.Name,
                    ContainerPath: asset.ContainerPath,
                    SerializedByteSize: asset.ByteSize,
                    ExternalStreamedByteSize: extSize,
                    ContentDigest: contentDigest,
                    HasContentHash: hasContent,
                    ContentHashOverride: contentOverride,
                    StructuralDigest: structDigest,
                    HasStructuralSignature: hasStruct,
                    StructuralSignatureOverride: structOverride,
                    StructuralSummary: $"{asset.Type} ({totalSize.ToString("N0", CultureInfo.InvariantCulture)} B)"));
            }

            string label = string.IsNullOrWhiteSpace(sourceLabel) ? snapshot.SnapshotId : sourceLabel;
            return BuildSnapshotReport(records, label, options, ct);
        }

        public static DuplicateDetectionReport DetectFromDirectory(
            string rootDirectory,
            DuplicateDetectionOptions? options = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            {
                throw new DirectoryNotFoundException("Source directory was not found.");
            }

            options ??= new DuplicateDetectionOptions();
            var rootFull = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var scan = ProjectScanner.ScanFolder(rootFull, ct);

            var relevantFiles = new List<(string FullPath, string RelativePath)>(scan.Files.Count);
            for (int i = 0; i < scan.Files.Count; i++)
            {
                var info = scan.Files[i];
                if (info == null || info.Kind == ProjectFileKind.ResourceFile || !SQLiteProjectIndexCache.IsIndexRelevantScanFile(info))
                {
                    continue;
                }

                string rel = PortableBuildSnapshotBuilder.NormalizeRelativePath(rootFull, info.Path);
                relevantFiles.Add((info.Path, rel));
            }

            relevantFiles.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));

            using var manager = new AssetsManager
            {
                LazyLoading = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false,
                InstanceLogger = new DummyLogger()
            };

            var loadedFiles = new List<SerializedFile>(relevantFiles.Count);
            var relPaths = new List<string>(relevantFiles.Count);

            for (int f = 0; f < relevantFiles.Count; f++)
            {
                ct.ThrowIfCancellationRequested();
                var (fullPath, relPath) = relevantFiles[f];

                bool loadedDirectly = false;
                if (!IsSplitAssetPath(fullPath))
                {
                    FileReader? fileReader = null;
                    try
                    {
                        fileReader = new FileReader(fullPath);
                        if (fileReader.FileType == FileType.ResourceFile)
                        {
                            loadedDirectly = true;
                        }
                        else if (fileReader.FileType == FileType.AssetsFile)
                        {
                            var sf = new SerializedFile(fileReader, manager);
                            fileReader = null;
                            if (!sf.IsVersionStripped && sf.header.m_Version >= SerializedFileFormatVersion.Unknown_7)
                            {
                                sf.IsProcessed = true;
                                manager.assetsFileList.Add(sf);
                                loadedFiles.Add(sf);
                                relPaths.Add(relPath);
                                loadedDirectly = true;
                            }
                            else
                            {
                                CloseSerializedFileReader(sf);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogUnreadableFile(fullPath, ex);
                        continue;
                    }
                    finally
                    {
                        fileReader?.Dispose();
                    }
                }

                if (loadedDirectly)
                {
                    continue;
                }

                int previousCount = manager.assetsFileList.Count;
                try
                {
                    manager.LoadFiles(new[] { fullPath }, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogUnreadableFile(fullPath, ex);
                    continue;
                }

                for (int s = previousCount; s < manager.assetsFileList.Count; s++)
                {
                    loadedFiles.Add(manager.assetsFileList[s]);
                    relPaths.Add(relPath);
                }
            }

            string label = Path.GetFileName(rootFull);
            return RunProgressiveDetection(
                loadedFiles,
                relPaths,
                rootFull,
                options,
                string.IsNullOrEmpty(label) ? "root" : label,
                ct);
        }

        public static DuplicateDetectionReport DetectFromSerializedFiles(
            IReadOnlyList<SerializedFile> files,
            string? baseDirectory = null,
            DuplicateDetectionOptions? options = null,
            string? sourceLabel = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(files);
            ct.ThrowIfCancellationRequested();
            options ??= new DuplicateDetectionOptions();

            return RunProgressiveDetection(
                files,
                relPathOverrides: null,
                baseDirectory,
                options,
                string.IsNullOrWhiteSpace(sourceLabel) ? "serialized-files" : sourceLabel,
                ct);
        }

        public static string? ComputeStreamingAssetSha256(
            SerializedFile file,
            ObjectInfo info,
            Object? parsedObj,
            out long externalStreamedBytes,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(file);
            ArgumentNullException.ThrowIfNull(info);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                using var localReader = file.reader.Clone();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                return TryComputeStreamingAssetSha256Digest(
                    localReader,
                    file,
                    info,
                    parsedObj,
                    externalDescriptor: null,
                    headerVerifiedNoExternal: false,
                    hash,
                    buffer,
                    out var digest,
                    out externalStreamedBytes,
                    out _,
                    ct)
                    ? digest.ToHexStringLower()
                    : null;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static DuplicateDetectionReport RunProgressiveDetection(
            IReadOnlyList<SerializedFile> files,
            IReadOnlyList<string>? relPathOverrides,
            string? baseDirectory,
            DuplicateDetectionOptions options,
            string sourceLabel,
            CancellationToken ct)
        {
            var metrics = new DetectionMetrics();
            int estimatedObjects = 0;
            for (int f = 0; f < files.Count; f++)
            {
                var sf = files[f];
                if (sf?.m_Objects != null)
                {
                    estimatedObjects += sf.m_Objects.Count;
                }
            }

            var slots = new List<CandidateSlot>(estimatedObjects);
            var flagList = new List<byte>(estimatedObjects);
            bool anyMayHaveStreamed = false;
            int totalInspected = 0;

            for (int f = 0; f < files.Count; f++)
            {
                ct.ThrowIfCancellationRequested();
                var sf = files[f];
                if (sf?.m_Objects == null || sf.reader == null)
                {
                    continue;
                }

                int objectCount = sf.m_Objects.Count;
                for (int i = 0; i < objectCount; i++)
                {
                    if ((i & 0xFFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var info = sf.m_Objects[i];
                    var classType = ClassIDTypeHelper.FromClassId(info.classID);
                    if (options.TypeFilter != null && !options.TypeFilter.Contains(classType))
                    {
                        continue;
                    }

                    bool mayHaveStreamed = PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(classType, sf);
                    if (options.MinByteSize > 0 && info.byteSize < options.MinByteSize && !mayHaveStreamed)
                    {
                        if (options.DetectStructuralDuplicates)
                        {
                            totalInspected++;
                        }
                        continue;
                    }

                    totalInspected++;
                    slots.Add(new CandidateSlot(f, i, info.m_PathID, info.byteStart, info.byteSize, classType));
                    flagList.Add(mayHaveStreamed ? FlagMayHaveStreamed : (byte)0);
                    if (mayHaveStreamed)
                    {
                        anyMayHaveStreamed = true;
                    }
                }
            }

            int slotCount = slots.Count;
            metrics.CandidatesEvaluated = slotCount;

            if (slotCount == 0 || (!options.DetectExactDuplicates && !options.DetectStructuralDuplicates))
            {
                return CreateEmptyReport(sourceLabel, options, totalInspected, metrics);
            }

            var flags = CollectionsMarshal.AsSpan(flagList);
            long[]? externalSizes = anyMayHaveStreamed ? new long[slotCount] : null;
            Dictionary<int, StreamDescriptor>? streamDescriptors = null;
            Dictionary<int, HashDigest256>? partialDigests = null;
            Dictionary<int, HashDigest256>? contentDigests = null;
            HashDigest256[]? structuralDigests = options.DetectStructuralDuplicates ? new HashDigest256[slotCount] : null;

            byte[] streamBuffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            byte[] sampleBuffer = ArrayPool<byte>.Shared.Rent(PartialSampleChunkBytes);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                if (options.DetectStructuralDuplicates)
                {
                    ComputeStructuralSignaturesForAllSlots(
                        files,
                        slots,
                        flags,
                        options,
                        hash,
                        ref externalSizes,
                        ref streamDescriptors,
                        structuralDigests!,
                        ct);
                }

                var exactGroupWork = new List<CandidateGroupWorkItem>();
                if (options.DetectExactDuplicates)
                {
                    CollectExactDuplicateGroups(
                        files,
                        slots,
                        flags,
                        options,
                        hash,
                        sampleBuffer,
                        streamBuffer,
                        ref externalSizes,
                        ref streamDescriptors,
                        ref partialDigests,
                        ref contentDigests,
                        metrics,
                        exactGroupWork,
                        ct);
                }

                if (options.VerifyExactByteEquivalence && exactGroupWork.Count > 0)
                {
                    VerifyExactGroupsByteForByte(
                        files,
                        slots,
                        flags,
                        externalSizes,
                        streamDescriptors,
                        exactGroupWork,
                        streamBuffer,
                        metrics,
                        ct);
                }

                var structuralGroupWork = new List<CandidateGroupWorkItem>();
                if (options.DetectStructuralDuplicates)
                {
                    CollectStructuralDuplicateGroups(
                        files,
                        slots,
                        flags,
                        options,
                        hash,
                        sampleBuffer,
                        streamBuffer,
                        structuralDigests!,
                        ref externalSizes,
                        ref streamDescriptors,
                        ref partialDigests,
                        ref contentDigests,
                        metrics,
                        structuralGroupWork,
                        ct);
                }

                return MaterializeReportFromWorkItems(
                    files,
                    relPathOverrides,
                    baseDirectory,
                    slots,
                    flags,
                    externalSizes,
                    streamDescriptors,
                    partialDigests,
                    contentDigests,
                    structuralDigests,
                    exactGroupWork,
                    structuralGroupWork,
                    sourceLabel,
                    options,
                    totalInspected,
                    metrics,
                    ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(sampleBuffer);
                ArrayPool<byte>.Shared.Return(streamBuffer);
            }
        }

        private static void ComputeStructuralSignaturesForAllSlots(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            Span<byte> flags,
            DuplicateDetectionOptions options,
            IncrementalHash hash,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors,
            HashDigest256[] structuralDigests,
            CancellationToken ct)
        {
            int currentFileIndex = -1;
            FileReader? localReader = null;
            FileStream? fileStream = null;
            try
            {
                for (int slotIdx = 0; slotIdx < slots.Count; slotIdx++)
                {
                    if ((slotIdx & 0x3FF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var slot = slots[slotIdx];
                    var sf = files[slot.FileIndex];
                    if (slot.FileIndex != currentFileIndex)
                    {
                        localReader?.Dispose();
                        localReader = sf.reader.Clone();
                        fileStream = GetDirectFileStream(localReader);
                        currentFileIndex = slot.FileIndex;
                    }

                    var info = sf.m_Objects[slot.ObjectIndex];
                    bool mayHaveStreamed = (flags[slotIdx] & FlagMayHaveStreamed) != 0;

                    Object? existing = null;
                    if (sf.TryGetObject(slot.PathId, out var loaded) && loaded != null)
                    {
                        existing = loaded;
                    }

                    bool computed = false;
                    if (existing != null)
                    {
                        if (mayHaveStreamed)
                        {
                            RecordStreamMetadataFromObject(sf, existing, slotIdx, flags, ref externalSizes, ref streamDescriptors);
                        }
                        structuralDigests[slotIdx] = ComputeStructuralDigestFromObject(slot.Type, info, existing, hash);
                        computed = true;
                    }
                    else if (!RequiresStructuralPayloadRead(slot.Type))
                    {
                        if (mayHaveStreamed)
                        {
                            TryReadStreamHeaderOnly(
                                localReader!,
                                sf,
                                info,
                                slotIdx,
                                slot.Type,
                                flags,
                                hash,
                                computeStructuralDigest: false,
                                out _,
                                ref externalSizes,
                                ref streamDescriptors);
                        }

                        structuralDigests[slotIdx] = ComputeGenericStructuralDigest(slot.Type, info, hash);
                        computed = true;
                    }
                    else if (TryComputeStructuralDigestHeaderOnly(
                        localReader!,
                        fileStream,
                        sf,
                        info,
                        slotIdx,
                        slot.Type,
                        flags,
                        hash,
                        out var headerDigest,
                        ref externalSizes,
                        ref streamDescriptors))
                    {
                        structuralDigests[slotIdx] = headerDigest;
                        computed = true;
                    }
                    else
                    {
                        Object? parsedObj = null;
                        try
                        {
                            var objReader = new ObjectReader(localReader!, sf, info);
                            parsedObj = AssetsManager.CreateObjectFromReader(objReader);
                            parsedObj?.DetachTemporaryReader();
                        }
                        catch
                        {
                            parsedObj = null;
                        }

                        if (mayHaveStreamed)
                        {
                            if (parsedObj != null)
                            {
                                RecordStreamMetadataFromObject(sf, parsedObj, slotIdx, flags, ref externalSizes, ref streamDescriptors);
                            }
                            else
                            {
                                flags[slotIdx] |= FlagHeaderRead | FlagHeaderFailed;
                            }
                        }

                        structuralDigests[slotIdx] = ComputeStructuralDigestFromObject(slot.Type, info, parsedObj, hash);
                        computed = true;
                    }

                    if (computed)
                    {
                        flags[slotIdx] |= FlagHasStructuralDigest;
                    }

                    if (options.MinByteSize > 0 && (!mayHaveStreamed || (flags[slotIdx] & FlagHeaderRead) != 0))
                    {
                        long extBytes = externalSizes != null ? externalSizes[slotIdx] : 0L;
                        if (slot.ByteSize + extBytes < options.MinByteSize)
                        {
                            flags[slotIdx] |= FlagExcludedByMinSize;
                        }
                    }
                }
            }
            finally
            {
                localReader?.Dispose();
            }
        }

        private static void CollectExactDuplicateGroups(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            Span<byte> flags,
            DuplicateDetectionOptions options,
            IncrementalHash hash,
            byte[] sampleBuffer,
            byte[] streamBuffer,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors,
            ref Dictionary<int, HashDigest256>? partialDigests,
            ref Dictionary<int, HashDigest256>? contentDigests,
            DetectionMetrics metrics,
            List<CandidateGroupWorkItem> exactGroupWork,
            CancellationToken ct)
        {
            int slotCount = slots.Count;
            var sizeBuckets = new Dictionary<(ClassIDType Type, uint ByteSize), BucketHead>(slotCount);
            var nextSlot = new int[slotCount];

            for (int i = 0; i < slotCount; i++)
            {
                if ((i & 0xFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if ((flags[i] & FlagExcludedByMinSize) != 0)
                {
                    continue;
                }

                var slot = slots[i];
                var key = (slot.Type, slot.ByteSize);
                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(sizeBuckets, key, out bool exists);
                if (!exists)
                {
                    bucket.FirstSlot = i;
                    bucket.Count = 1;
                    nextSlot[i] = -1;
                }
                else
                {
                    nextSlot[i] = bucket.FirstSlot;
                    bucket.FirstSlot = i;
                    bucket.Count++;
                }
            }

            var survivingBuckets = new List<List<int>>();
            var streamedSlotsNeedingHeaders = new List<int>();

            foreach (var (_, bucket) in sizeBuckets)
            {
                ct.ThrowIfCancellationRequested();
                if (bucket.Count < 2)
                {
                    metrics.EliminatedBySizeCount++;
                    continue;
                }

                var group = new List<int>(bucket.Count);
                for (int s = bucket.FirstSlot, rem = bucket.Count; rem > 0; s = nextSlot[s], rem--)
                {
                    group.Add(s);
                    if ((flags[s] & FlagMayHaveStreamed) != 0 && (flags[s] & FlagHeaderRead) == 0)
                    {
                        streamedSlotsNeedingHeaders.Add(s);
                    }
                }

                survivingBuckets.Add(group);
            }

            if (streamedSlotsNeedingHeaders.Count > 0)
            {
                ReadMissingStreamHeaders(
                    files,
                    slots,
                    streamedSlotsNeedingHeaders,
                    flags,
                    hash,
                    ref externalSizes,
                    ref streamDescriptors,
                    ct);
            }

            var refinedBuckets = new List<List<int>>(survivingBuckets.Count);
            for (int b = 0; b < survivingBuckets.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                var group = survivingBuckets[b];
                bool checkExternal = false;
                for (int i = 0; i < group.Count; i++)
                {
                    if ((flags[group[i]] & FlagMayHaveStreamed) != 0)
                    {
                        checkExternal = true;
                        break;
                    }
                }

                if (!checkExternal)
                {
                    refinedBuckets.Add(group);
                    continue;
                }

                var subBuckets = new Dictionary<long, List<int>>(2);
                for (int i = 0; i < group.Count; i++)
                {
                    int slotIdx = group[i];
                    byte f = flags[slotIdx];
                    if ((f & FlagExcludedByMinSize) != 0)
                    {
                        continue;
                    }

                    if ((f & FlagMayHaveStreamed) != 0 && (f & FlagHeaderFailed) != 0)
                    {
                        continue;
                    }

                    long extSize = (f & FlagHasExternalStream) != 0 && externalSizes != null
                        ? externalSizes[slotIdx]
                        : -1L;

                    if (options.MinByteSize > 0)
                    {
                        long totalBytes = slots[slotIdx].ByteSize + (extSize > 0 ? extSize : 0L);
                        if (totalBytes < options.MinByteSize)
                        {
                            flags[slotIdx] |= FlagExcludedByMinSize;
                            continue;
                        }
                    }

                    if (!subBuckets.TryGetValue(extSize, out var subList))
                    {
                        subList = new List<int>(2);
                        subBuckets[extSize] = subList;
                    }
                    subList.Add(slotIdx);
                }

                foreach (var (_, subList) in subBuckets)
                {
                    if (subList.Count < 2)
                    {
                        metrics.EliminatedBySizeCount++;
                        continue;
                    }

                    refinedBuckets.Add(subList);
                }
            }

            if (refinedBuckets.Count == 0)
            {
                return;
            }

            var partialTargets = new List<int>();
            var directFullHashBuckets = new List<List<int>>();
            var partialCandidateBuckets = new List<List<int>>();

            for (int b = 0; b < refinedBuckets.Count; b++)
            {
                var group = refinedBuckets[b];
                int sampleSlotIdx = group[0];
                long extSize = (flags[sampleSlotIdx] & FlagHasExternalStream) != 0 && externalSizes != null
                    ? externalSizes[sampleSlotIdx]
                    : 0L;
                long totalSize = slots[sampleSlotIdx].ByteSize + extSize;

                if (totalSize > PartialHashThresholdBytes)
                {
                    partialCandidateBuckets.Add(group);
                    for (int i = 0; i < group.Count; i++)
                    {
                        if ((flags[group[i]] & FlagHasPartialDigest) == 0)
                        {
                            partialTargets.Add(group[i]);
                        }
                    }
                }
                else
                {
                    directFullHashBuckets.Add(group);
                }
            }

            if (partialTargets.Count > 0)
            {
                partialDigests ??= new Dictionary<int, HashDigest256>(partialTargets.Count);
                ComputePartialDigestsBatch(
                    files,
                    slots,
                    partialTargets,
                    flags,
                    externalSizes,
                    streamDescriptors,
                    hash,
                    sampleBuffer,
                    partialDigests,
                    metrics,
                    ct);
            }

            var fullHashBuckets = new List<List<int>>(directFullHashBuckets.Count + partialCandidateBuckets.Count);
            fullHashBuckets.AddRange(directFullHashBuckets);

            for (int b = 0; b < partialCandidateBuckets.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                var group = partialCandidateBuckets[b];
                var byPartial = new Dictionary<HashDigest256, List<int>>(2);
                bool hasPartialFailure = false;

                for (int i = 0; i < group.Count; i++)
                {
                    int slotIdx = group[i];
                    if ((flags[slotIdx] & FlagHasPartialDigest) == 0 || partialDigests == null || !partialDigests.TryGetValue(slotIdx, out var pDigest))
                    {
                        hasPartialFailure = true;
                        break;
                    }

                    if (!byPartial.TryGetValue(pDigest, out var subList))
                    {
                        subList = new List<int>(2);
                        byPartial[pDigest] = subList;
                    }
                    subList.Add(slotIdx);
                }

                if (hasPartialFailure)
                {
                    fullHashBuckets.Add(group);
                    continue;
                }

                foreach (var (_, subList) in byPartial)
                {
                    if (subList.Count < 2)
                    {
                        metrics.EliminatedByPartialHashCount++;
                        continue;
                    }

                    fullHashBuckets.Add(subList);
                }
            }

            var fullTargets = new List<int>();
            for (int b = 0; b < fullHashBuckets.Count; b++)
            {
                var group = fullHashBuckets[b];
                for (int i = 0; i < group.Count; i++)
                {
                    int slotIdx = group[i];
                    if ((flags[slotIdx] & FlagHasContentDigest) == 0)
                    {
                        fullTargets.Add(slotIdx);
                    }
                }
            }

            if (fullTargets.Count > 0)
            {
                contentDigests ??= new Dictionary<int, HashDigest256>(fullTargets.Count);
                ComputeFullContentDigestsBatch(
                    files,
                    slots,
                    fullTargets,
                    flags,
                    streamDescriptors,
                    hash,
                    streamBuffer,
                    contentDigests,
                    metrics,
                    ct);
            }

            if (contentDigests == null)
            {
                return;
            }

            for (int b = 0; b < fullHashBuckets.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                var group = fullHashBuckets[b];
                var byDigest = new Dictionary<HashDigest256, List<int>>(2);
                var assetType = slots[group[0]].Type;

                for (int i = 0; i < group.Count; i++)
                {
                    int slotIdx = group[i];
                    if ((flags[slotIdx] & FlagHasContentDigest) == 0 || !contentDigests.TryGetValue(slotIdx, out var digest))
                    {
                        continue;
                    }

                    if (!byDigest.TryGetValue(digest, out var members))
                    {
                        members = new List<int>(2);
                        byDigest[digest] = members;
                    }
                    members.Add(slotIdx);
                }

                foreach (var (digest, members) in byDigest)
                {
                    if (members.Count >= 2)
                    {
                        exactGroupWork.Add(new CandidateGroupWorkItem(assetType, digest, members));
                    }
                }
            }
        }

        private static void CollectStructuralDuplicateGroups(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            Span<byte> flags,
            DuplicateDetectionOptions options,
            IncrementalHash hash,
            byte[] sampleBuffer,
            byte[] streamBuffer,
            HashDigest256[] structuralDigests,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors,
            ref Dictionary<int, HashDigest256>? partialDigests,
            ref Dictionary<int, HashDigest256>? contentDigests,
            DetectionMetrics metrics,
            List<CandidateGroupWorkItem> structuralGroupWork,
            CancellationToken ct)
        {
            int slotCount = slots.Count;
            var structBuckets = new Dictionary<(ClassIDType Type, HashDigest256 Digest), BucketHead>(slotCount);
            var nextSlot = new int[slotCount];

            for (int i = 0; i < slotCount; i++)
            {
                if ((i & 0xFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                byte f = flags[i];
                if ((f & FlagExcludedByMinSize) != 0 || (f & FlagHasStructuralDigest) == 0)
                {
                    continue;
                }

                var key = (slots[i].Type, structuralDigests[i]);
                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(structBuckets, key, out bool exists);
                if (!exists)
                {
                    bucket.FirstSlot = i;
                    bucket.Count = 1;
                    nextSlot[i] = -1;
                }
                else
                {
                    nextSlot[i] = bucket.FirstSlot;
                    bucket.FirstSlot = i;
                    bucket.Count++;
                }
            }

            var candidateGroups = new List<CandidateGroupWorkItem>();
            var pendingHeaderReads = new List<int>();
            var groupsNeedingContentCheck = new List<List<int>>();

            foreach (var (key, bucket) in structBuckets)
            {
                ct.ThrowIfCancellationRequested();
                if (bucket.Count < 2)
                {
                    continue;
                }

                var members = new List<int>(bucket.Count);
                for (int s = bucket.FirstSlot, rem = bucket.Count; rem > 0; s = nextSlot[s], rem--)
                {
                    members.Add(s);
                }

                candidateGroups.Add(new CandidateGroupWorkItem(key.Type, key.Digest, members));

                if (options.ExcludeExactMatchesFromStructuralGroups
                    && !GroupAlreadyKnownToDiffer(members, slots, flags, externalSizes, partialDigests, contentDigests))
                {
                    groupsNeedingContentCheck.Add(members);
                    for (int i = 0; i < members.Count; i++)
                    {
                        int slotIdx = members[i];
                        if ((flags[slotIdx] & FlagMayHaveStreamed) != 0 && (flags[slotIdx] & FlagHeaderRead) == 0)
                        {
                            pendingHeaderReads.Add(slotIdx);
                        }
                    }
                }
            }

            if (groupsNeedingContentCheck.Count > 0)
            {
                if (pendingHeaderReads.Count > 0)
                {
                    ReadMissingStreamHeaders(
                        files,
                        slots,
                        pendingHeaderReads,
                        flags,
                        hash,
                        ref externalSizes,
                        ref streamDescriptors,
                        ct);
                }

                var partialTargets = new List<int>();
                var partialCheckGroups = new List<List<int>>();
                var directFullTargets = new List<int>();

                for (int g = 0; g < groupsNeedingContentCheck.Count; g++)
                {
                    var members = groupsNeedingContentCheck[g];
                    if (GroupAlreadyKnownToDiffer(members, slots, flags, externalSizes, partialDigests, contentDigests))
                    {
                        continue;
                    }

                    long firstTotalSize = GetSlotTotalByteSize(members[0], slots[members[0]], flags[members[0]], externalSizes);
                    if (firstTotalSize > PartialHashThresholdBytes)
                    {
                        partialCheckGroups.Add(members);
                        for (int i = 0; i < members.Count; i++)
                        {
                            int slotIdx = members[i];
                            if ((flags[slotIdx] & (FlagHasPartialDigest | FlagHasContentDigest)) == 0
                                && ((flags[slotIdx] & FlagMayHaveStreamed) == 0 || (flags[slotIdx] & FlagHeaderFailed) == 0))
                            {
                                partialTargets.Add(slotIdx);
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < members.Count; i++)
                        {
                            int slotIdx = members[i];
                            if ((flags[slotIdx] & FlagHasContentDigest) == 0
                                && ((flags[slotIdx] & FlagMayHaveStreamed) == 0 || (flags[slotIdx] & FlagHeaderFailed) == 0))
                            {
                                directFullTargets.Add(slotIdx);
                            }
                        }
                    }
                }

                if (partialTargets.Count > 0)
                {
                    partialDigests ??= new Dictionary<int, HashDigest256>(partialTargets.Count);
                    ComputePartialDigestsBatch(
                        files,
                        slots,
                        partialTargets,
                        flags,
                        externalSizes,
                        streamDescriptors,
                        hash,
                        sampleBuffer,
                        partialDigests,
                        metrics,
                        ct);
                }

                for (int g = 0; g < partialCheckGroups.Count; g++)
                {
                    var members = partialCheckGroups[g];
                    if (GroupAlreadyKnownToDiffer(members, slots, flags, externalSizes, partialDigests, contentDigests))
                    {
                        continue;
                    }

                    for (int i = 0; i < members.Count; i++)
                    {
                        int slotIdx = members[i];
                        if ((flags[slotIdx] & FlagHasContentDigest) == 0
                            && ((flags[slotIdx] & FlagMayHaveStreamed) == 0 || (flags[slotIdx] & FlagHeaderFailed) == 0))
                        {
                            directFullTargets.Add(slotIdx);
                        }
                    }
                }

                if (directFullTargets.Count > 0)
                {
                    contentDigests ??= new Dictionary<int, HashDigest256>(directFullTargets.Count);
                    ComputeFullContentDigestsBatch(
                        files,
                        slots,
                        directFullTargets,
                        flags,
                        streamDescriptors,
                        hash,
                        streamBuffer,
                        contentDigests,
                        metrics,
                        ct);
                }
            }

            for (int i = 0; i < candidateGroups.Count; i++)
            {
                var item = candidateGroups[i];
                if (options.ExcludeExactMatchesFromStructuralGroups
                    && !GroupAlreadyKnownToDiffer(item.SlotIndices, slots, flags, externalSizes, partialDigests, contentDigests))
                {
                    continue;
                }

                structuralGroupWork.Add(item);
            }
        }

        private static bool GroupAlreadyKnownToDiffer(
            List<int> members,
            List<CandidateSlot> slots,
            Span<byte> flags,
            long[]? externalSizes,
            Dictionary<int, HashDigest256>? partialDigests,
            Dictionary<int, HashDigest256>? contentDigests)
        {
            if (members.Count < 2)
            {
                return false;
            }

            int first = members[0];
            long firstTotalSize = GetSlotTotalByteSize(first, slots[first], flags[first], externalSizes);
            bool firstHasExt = (flags[first] & FlagHasExternalStream) != 0;

            HashDigest256 firstContentVal = default;
            bool hasFirstContent = (flags[first] & FlagHasContentDigest) != 0 && contentDigests != null && contentDigests.TryGetValue(first, out firstContentVal);

            HashDigest256 firstPartialVal = default;
            bool hasFirstPartial = (flags[first] & FlagHasPartialDigest) != 0 && partialDigests != null && partialDigests.TryGetValue(first, out firstPartialVal);

            for (int i = 1; i < members.Count; i++)
            {
                int slotIdx = members[i];
                if (GetSlotTotalByteSize(slotIdx, slots[slotIdx], flags[slotIdx], externalSizes) != firstTotalSize)
                {
                    return true;
                }

                if (((flags[slotIdx] & FlagHasExternalStream) != 0) != firstHasExt)
                {
                    return true;
                }

                if ((flags[slotIdx] & FlagHasContentDigest) != 0 && contentDigests != null && contentDigests.TryGetValue(slotIdx, out var contentVal))
                {
                    if (!hasFirstContent)
                    {
                        hasFirstContent = true;
                        firstContentVal = contentVal;
                    }
                    else if (!contentVal.Equals(firstContentVal))
                    {
                        return true;
                    }
                }

                if ((flags[slotIdx] & FlagHasPartialDigest) != 0 && partialDigests != null && partialDigests.TryGetValue(slotIdx, out var partialVal))
                {
                    if (!hasFirstPartial)
                    {
                        hasFirstPartial = true;
                        firstPartialVal = partialVal;
                    }
                    else if (!partialVal.Equals(firstPartialVal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void ReadMissingStreamHeaders(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            List<int> targetSlots,
            Span<byte> flags,
            IncrementalHash hash,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors,
            CancellationToken ct)
        {
            targetSlots.Sort((a, b) =>
            {
                int cmp = slots[a].FileIndex.CompareTo(slots[b].FileIndex);
                return cmp != 0 ? cmp : slots[a].ObjectIndex.CompareTo(slots[b].ObjectIndex);
            });

            int currentFileIndex = -1;
            FileReader? localReader = null;
            try
            {
                for (int i = 0; i < targetSlots.Count; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    int slotIdx = targetSlots[i];
                    if ((flags[slotIdx] & FlagHeaderRead) != 0)
                    {
                        continue;
                    }

                    var slot = slots[slotIdx];
                    var sf = files[slot.FileIndex];
                    if (slot.FileIndex != currentFileIndex)
                    {
                        localReader?.Dispose();
                        localReader = sf.reader.Clone();
                        currentFileIndex = slot.FileIndex;
                    }

                    if (sf.TryGetObject(slot.PathId, out var existing) && existing != null)
                    {
                        RecordStreamMetadataFromObject(sf, existing, slotIdx, flags, ref externalSizes, ref streamDescriptors);
                        continue;
                    }

                    var info = sf.m_Objects[slot.ObjectIndex];
                    if (!TryReadStreamHeaderOnly(
                        localReader!,
                        sf,
                        info,
                        slotIdx,
                        slot.Type,
                        flags,
                        hash,
                        computeStructuralDigest: false,
                        out _,
                        ref externalSizes,
                        ref streamDescriptors))
                    {
                        Object? parsedObj = null;
                        try
                        {
                            var objReader = new ObjectReader(localReader!, sf, info);
                            parsedObj = AssetsManager.CreateObjectFromReader(objReader);
                            parsedObj?.DetachTemporaryReader();
                        }
                        catch
                        {
                            parsedObj = null;
                        }

                        if (parsedObj != null)
                        {
                            RecordStreamMetadataFromObject(sf, parsedObj, slotIdx, flags, ref externalSizes, ref streamDescriptors);
                        }
                        else
                        {
                            flags[slotIdx] |= FlagHeaderRead | FlagHeaderFailed;
                        }
                    }
                }
            }
            finally
            {
                localReader?.Dispose();
            }
        }

        private static void ComputePartialDigestsBatch(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            List<int> targetSlots,
            Span<byte> flags,
            long[]? externalSizes,
            Dictionary<int, StreamDescriptor>? streamDescriptors,
            IncrementalHash hash,
            byte[] sampleBuffer,
            Dictionary<int, HashDigest256> partialDigests,
            DetectionMetrics metrics,
            CancellationToken ct)
        {
            targetSlots.Sort((a, b) =>
            {
                int cmp = slots[a].FileIndex.CompareTo(slots[b].FileIndex);
                return cmp != 0 ? cmp : slots[a].ObjectIndex.CompareTo(slots[b].ObjectIndex);
            });

            int currentFileIndex = -1;
            FileReader? localReader = null;
            FileStream? fileStream = null;
            try
            {
                for (int i = 0; i < targetSlots.Count; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    int slotIdx = targetSlots[i];
                    if ((flags[slotIdx] & FlagHasPartialDigest) != 0)
                    {
                        continue;
                    }

                    var slot = slots[slotIdx];
                    var sf = files[slot.FileIndex];
                    if (slot.FileIndex != currentFileIndex)
                    {
                        localReader?.Dispose();
                        localReader = sf.reader.Clone();
                        fileStream = GetDirectFileStream(localReader);
                        currentFileIndex = slot.FileIndex;
                    }

                    bool hasExternal = (flags[slotIdx] & FlagHasExternalStream) != 0;
                    long extSize = hasExternal && externalSizes != null ? externalSizes[slotIdx] : 0L;
                    StreamDescriptor? extDesc = null;
                    if (hasExternal && streamDescriptors != null && streamDescriptors.TryGetValue(slotIdx, out var d))
                    {
                        extDesc = d;
                    }

                    if (TryComputePartialSampleDigest(
                        localReader!,
                        fileStream,
                        sf,
                        slot,
                        hasExternal,
                        extSize,
                        extDesc,
                        hash,
                        sampleBuffer,
                        out var digest,
                        out long bytesRead,
                        ct))
                    {
                        partialDigests[slotIdx] = digest;
                        flags[slotIdx] |= FlagHasPartialDigest;
                        metrics.PayloadBytesRead += bytesRead;
                    }
                }
            }
            finally
            {
                localReader?.Dispose();
            }
        }

        private static bool TryComputePartialSampleDigest(
            FileReader localReader,
            FileStream? fileStream,
            SerializedFile sf,
            CandidateSlot slot,
            bool hasExternal,
            long extSize,
            StreamDescriptor? extDesc,
            IncrementalHash hash,
            byte[] sampleBuffer,
            out HashDigest256 digest,
            out long bytesRead,
            CancellationToken ct)
        {
            digest = default;
            bytesRead = 0;
            bool hashDirty = false;
            try
            {
                long size = slot.ByteSize;
                if (slot.ByteStart < 0 || slot.ByteStart + size > localReader.BaseStream.Length)
                {
                    return false;
                }

                hashDirty = true;
                AppendField(hash, "partial-v1"u8);
                AppendInt64(hash, size);
                AppendField(hash, hasExternal ? "1"u8 : "0"u8);
                AppendInt64(hash, hasExternal ? extSize : -1L);

                if (size > 0)
                {
                    if (size <= PartialSampleChunkBytes * 3L)
                    {
                        long remaining = size;
                        long offset = slot.ByteStart;
                        while (remaining > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            int chunk = (int)Math.Min(remaining, sampleBuffer.Length);
                            if (!ReadAtExact(localReader, fileStream, offset, sampleBuffer.AsSpan(0, chunk)))
                            {
                                return false;
                            }
                            hash.AppendData(sampleBuffer, 0, chunk);
                            bytesRead += chunk;
                            offset += chunk;
                            remaining -= chunk;
                        }
                    }
                    else
                    {
                        long headOffset = slot.ByteStart;
                        long midOffset = slot.ByteStart + ((size - PartialSampleChunkBytes) / 2L);
                        long tailOffset = slot.ByteStart + size - PartialSampleChunkBytes;

                        if (!ReadSampleChunk(localReader, fileStream, headOffset, PartialSampleChunkBytes, sampleBuffer, hash, ref bytesRead, ct)
                            || !ReadSampleChunk(localReader, fileStream, midOffset, PartialSampleChunkBytes, sampleBuffer, hash, ref bytesRead, ct)
                            || !ReadSampleChunk(localReader, fileStream, tailOffset, PartialSampleChunkBytes, sampleBuffer, hash, ref bytesRead, ct))
                        {
                            return false;
                        }
                    }
                }

                if (hasExternal && extSize > 0)
                {
                    var resourceReader = ResolveResourceReader(sf, slot, extDesc);
                    if (resourceReader == null)
                    {
                        return false;
                    }

                    using var session = resourceReader.OpenReadSession();
                    if (session.Size != extSize)
                    {
                        return false;
                    }

                    if (extSize <= PartialSampleChunkBytes * 3L)
                    {
                        for (long offset = 0; offset < extSize;)
                        {
                            ct.ThrowIfCancellationRequested();
                            int chunk = (int)Math.Min(extSize - offset, sampleBuffer.Length);
                            session.ReadSegment(offset, sampleBuffer, 0, chunk);
                            hash.AppendData(sampleBuffer, 0, chunk);
                            bytesRead += chunk;
                            offset += chunk;
                        }
                    }
                    else
                    {
                        long midOffset = (extSize - PartialSampleChunkBytes) / 2L;
                        long tailOffset = extSize - PartialSampleChunkBytes;

                        ct.ThrowIfCancellationRequested();
                        session.ReadSegment(0, sampleBuffer, 0, PartialSampleChunkBytes);
                        hash.AppendData(sampleBuffer, 0, PartialSampleChunkBytes);
                        bytesRead += PartialSampleChunkBytes;

                        ct.ThrowIfCancellationRequested();
                        session.ReadSegment(midOffset, sampleBuffer, 0, PartialSampleChunkBytes);
                        hash.AppendData(sampleBuffer, 0, PartialSampleChunkBytes);
                        bytesRead += PartialSampleChunkBytes;

                        ct.ThrowIfCancellationRequested();
                        session.ReadSegment(tailOffset, sampleBuffer, 0, PartialSampleChunkBytes);
                        hash.AppendData(sampleBuffer, 0, PartialSampleChunkBytes);
                        bytesRead += PartialSampleChunkBytes;
                    }
                }

                Span<byte> digestBytes = stackalloc byte[32];
                hash.GetHashAndReset(digestBytes);
                hashDirty = false;
                digest = HashDigest256.FromBytes(digestBytes);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hashDirty)
                {
                    ResetIncrementalHash(hash);
                }
            }
        }

        private static bool ReadSampleChunk(
            FileReader localReader,
            FileStream? fileStream,
            long offset,
            int length,
            byte[] sampleBuffer,
            IncrementalHash hash,
            ref long bytesRead,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReadAtExact(localReader, fileStream, offset, sampleBuffer.AsSpan(0, length)))
            {
                return false;
            }
            hash.AppendData(sampleBuffer, 0, length);
            bytesRead += length;
            return true;
        }

        private static void ComputeFullContentDigestsBatch(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            List<int> targetSlots,
            Span<byte> flags,
            Dictionary<int, StreamDescriptor>? streamDescriptors,
            IncrementalHash hash,
            byte[] streamBuffer,
            Dictionary<int, HashDigest256> contentDigests,
            DetectionMetrics metrics,
            CancellationToken ct)
        {
            targetSlots.Sort((a, b) =>
            {
                int cmp = slots[a].FileIndex.CompareTo(slots[b].FileIndex);
                return cmp != 0 ? cmp : slots[a].ObjectIndex.CompareTo(slots[b].ObjectIndex);
            });

            int currentFileIndex = -1;
            FileReader? localReader = null;
            try
            {
                for (int i = 0; i < targetSlots.Count; i++)
                {
                    if ((i & 0x3F) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    int slotIdx = targetSlots[i];
                    if ((flags[slotIdx] & FlagHasContentDigest) != 0)
                    {
                        continue;
                    }

                    var slot = slots[slotIdx];
                    var sf = files[slot.FileIndex];
                    if (slot.FileIndex != currentFileIndex)
                    {
                        localReader?.Dispose();
                        localReader = sf.reader.Clone();
                        currentFileIndex = slot.FileIndex;
                    }

                    Object? existing = null;
                    if (sf.TryGetObject(slot.PathId, out var loaded) && loaded != null)
                    {
                        existing = loaded;
                    }

                    StreamDescriptor? extDesc = null;
                    if ((flags[slotIdx] & FlagHasExternalStream) != 0 && streamDescriptors != null && streamDescriptors.TryGetValue(slotIdx, out var d))
                    {
                        extDesc = d;
                    }

                    var info = sf.m_Objects[slot.ObjectIndex];
                    bool headerVerifiedNoExternal = (flags[slotIdx] & FlagHeaderRead) != 0
                        && (flags[slotIdx] & FlagHeaderFailed) == 0
                        && (flags[slotIdx] & FlagHasExternalStream) == 0;
                    if (TryComputeStreamingAssetSha256Digest(
                        localReader!,
                        sf,
                        info,
                        existing,
                        extDesc,
                        headerVerifiedNoExternal,
                        hash,
                        streamBuffer,
                        out var digest,
                        out _,
                        out long bytesRead,
                        ct))
                    {
                        contentDigests[slotIdx] = digest;
                        flags[slotIdx] |= FlagHasContentDigest;
                        metrics.FullPayloadHashCount++;
                        metrics.PayloadBytesRead += bytesRead;
                    }
                }
            }
            finally
            {
                localReader?.Dispose();
            }
        }

        private static bool TryComputeStreamingAssetSha256Digest(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            Object? parsedObj,
            StreamDescriptor? externalDescriptor,
            bool headerVerifiedNoExternal,
            IncrementalHash hash,
            byte[] buffer,
            out HashDigest256 digest,
            out long externalStreamedBytes,
            out long bytesRead,
            CancellationToken ct)
        {
            digest = default;
            externalStreamedBytes = 0;
            bytesRead = 0;

            var classType = ClassIDTypeHelper.FromClassId(info.classID);
            if (info.byteSize > 0
                && parsedObj == null
                && !externalDescriptor.HasValue
                && !headerVerifiedNoExternal
                && PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(classType, sf))
            {
                return false;
            }

            bool hashDirty = false;
            try
            {
                long size = info.byteSize;
                if (info.byteStart < 0 || size < 0 || info.byteStart + size > localReader.BaseStream.Length)
                {
                    return false;
                }

                hashDirty = true;
                AppendField(hash, "content-v1"u8);

                localReader.Position = info.byteStart;
                long remaining = size;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int chunk = (int)Math.Min(remaining, buffer.Length);
                    localReader.BaseStream.ReadExactly(buffer.AsSpan(0, chunk));
                    hash.AppendData(buffer, 0, chunk);
                    bytesRead += chunk;
                    remaining -= chunk;
                }

                ResourceReader? resourceReader = null;
                long extSize = 0;
                bool hasExternal = false;

                if (parsedObj != null)
                {
                    hasExternal = PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(
                        sf,
                        parsedObj,
                        out resourceReader,
                        out _,
                        out _,
                        out extSize);
                }
                else if (externalDescriptor.HasValue && externalDescriptor.Value.Size > 0 && !string.IsNullOrEmpty(externalDescriptor.Value.Path))
                {
                    var desc = externalDescriptor.Value;
                    hasExternal = true;
                    extSize = desc.Size;
                    resourceReader = new ResourceReader(desc.Path, sf, desc.Offset, desc.Size);
                }

                if (hasExternal)
                {
                    if (resourceReader == null)
                    {
                        return false;
                    }

                    externalStreamedBytes = extSize;
                    using var session = resourceReader.OpenReadSession();
                    AppendField(hash, "stream-v1"u8);
                    AppendInt64(hash, session.Size);
                    for (long offset = 0; offset < session.Size;)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = (int)Math.Min(session.Size - offset, buffer.Length);
                        session.ReadSegment(offset, buffer, 0, chunk);
                        hash.AppendData(buffer, 0, chunk);
                        bytesRead += chunk;
                        offset += chunk;
                    }
                }

                Span<byte> digestBytes = stackalloc byte[32];
                hash.GetHashAndReset(digestBytes);
                hashDirty = false;
                digest = HashDigest256.FromBytes(digestBytes);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hashDirty)
                {
                    ResetIncrementalHash(hash);
                }
            }
        }

        private static void VerifyExactGroupsByteForByte(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            Span<byte> flags,
            long[]? externalSizes,
            Dictionary<int, StreamDescriptor>? streamDescriptors,
            List<CandidateGroupWorkItem> exactGroupWork,
            byte[] bufferA,
            DetectionMetrics metrics,
            CancellationToken ct)
        {
            byte[] bufferB = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                var verifiedGroups = new List<CandidateGroupWorkItem>(exactGroupWork.Count);
                for (int g = 0; g < exactGroupWork.Count; g++)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = exactGroupWork[g];
                    var pending = item.SlotIndices;

                    while (pending.Count >= 2)
                    {
                        int canonicalSlotIdx = pending[0];
                        var matched = new List<int>(pending.Count) { canonicalSlotIdx };
                        List<int>? mismatched = null;

                        for (int i = 1; i < pending.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            int memberSlotIdx = pending[i];
                            if (AreSlotsByteEquivalent(
                                files,
                                slots,
                                flags,
                                externalSizes,
                                streamDescriptors,
                                canonicalSlotIdx,
                                memberSlotIdx,
                                bufferA,
                                bufferB,
                                out long bytesCompared,
                                ct))
                            {
                                matched.Add(memberSlotIdx);
                                metrics.ExactByteConfirmations++;
                            }
                            else
                            {
                                (mismatched ??= new List<int>(2)).Add(memberSlotIdx);
                            }

                            metrics.PayloadBytesRead += bytesCompared;
                        }

                        if (matched.Count >= 2)
                        {
                            verifiedGroups.Add(new CandidateGroupWorkItem(item.AssetType, item.Digest, matched));
                        }

                        if (mismatched == null)
                        {
                            break;
                        }

                        pending = mismatched;
                    }
                }

                exactGroupWork.Clear();
                exactGroupWork.AddRange(verifiedGroups);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bufferB);
            }
        }

        private static bool AreSlotsByteEquivalent(
            IReadOnlyList<SerializedFile> files,
            List<CandidateSlot> slots,
            Span<byte> flags,
            long[]? externalSizes,
            Dictionary<int, StreamDescriptor>? streamDescriptors,
            int slotIndexA,
            int slotIndexB,
            byte[] bufferA,
            byte[] bufferB,
            out long bytesCompared,
            CancellationToken ct)
        {
            bytesCompared = 0;
            var slotA = slots[slotIndexA];
            var slotB = slots[slotIndexB];
            if (slotA.ByteSize != slotB.ByteSize)
            {
                return false;
            }

            bool hasExtA = (flags[slotIndexA] & FlagHasExternalStream) != 0;
            bool hasExtB = (flags[slotIndexB] & FlagHasExternalStream) != 0;
            if (hasExtA != hasExtB)
            {
                return false;
            }

            long extSizeA = hasExtA && externalSizes != null ? externalSizes[slotIndexA] : 0L;
            long extSizeB = hasExtB && externalSizes != null ? externalSizes[slotIndexB] : 0L;
            if (extSizeA != extSizeB)
            {
                return false;
            }

            var sfA = files[slotA.FileIndex];
            var sfB = files[slotB.FileIndex];

            try
            {
                if (slotA.ByteSize > 0)
                {
                    using var readerA = sfA.reader.Clone();
                    using var readerB = sfB.reader.Clone();
                    if (slotA.ByteStart < 0 || slotA.ByteStart + slotA.ByteSize > readerA.BaseStream.Length
                        || slotB.ByteStart < 0 || slotB.ByteStart + slotB.ByteSize > readerB.BaseStream.Length)
                    {
                        return false;
                    }

                    readerA.Position = slotA.ByteStart;
                    readerB.Position = slotB.ByteStart;

                    long remaining = slotA.ByteSize;
                    while (remaining > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = (int)Math.Min(remaining, Math.Min(bufferA.Length, bufferB.Length));
                        readerA.BaseStream.ReadExactly(bufferA.AsSpan(0, chunk));
                        readerB.BaseStream.ReadExactly(bufferB.AsSpan(0, chunk));
                        bytesCompared += chunk * 2L;
                        if (!bufferA.AsSpan(0, chunk).SequenceEqual(bufferB.AsSpan(0, chunk)))
                        {
                            return false;
                        }
                        remaining -= chunk;
                    }
                }

                if (hasExtA && extSizeA > 0)
                {
                    StreamDescriptor? descA = streamDescriptors != null && streamDescriptors.TryGetValue(slotIndexA, out var da) ? da : null;
                    StreamDescriptor? descB = streamDescriptors != null && streamDescriptors.TryGetValue(slotIndexB, out var db) ? db : null;
                    var resA = ResolveResourceReader(sfA, slotA, descA);
                    var resB = ResolveResourceReader(sfB, slotB, descB);
                    if (resA == null || resB == null)
                    {
                        return false;
                    }

                    using var sessionA = resA.OpenReadSession();
                    using var sessionB = resB.OpenReadSession();
                    if (sessionA.Size != sessionB.Size || sessionA.Size != extSizeA)
                    {
                        return false;
                    }

                    for (long offset = 0; offset < sessionA.Size;)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = (int)Math.Min(sessionA.Size - offset, Math.Min(bufferA.Length, bufferB.Length));
                        sessionA.ReadSegment(offset, bufferA, 0, chunk);
                        sessionB.ReadSegment(offset, bufferB, 0, chunk);
                        bytesCompared += chunk * 2L;
                        if (!bufferA.AsSpan(0, chunk).SequenceEqual(bufferB.AsSpan(0, chunk)))
                        {
                            return false;
                        }
                        offset += chunk;
                    }
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private static DuplicateDetectionReport MaterializeReportFromWorkItems(
            IReadOnlyList<SerializedFile> files,
            IReadOnlyList<string>? relPathOverrides,
            string? baseDirectory,
            List<CandidateSlot> slots,
            Span<byte> flags,
            long[]? externalSizes,
            Dictionary<int, StreamDescriptor>? streamDescriptors,
            Dictionary<int, HashDigest256>? partialDigests,
            Dictionary<int, HashDigest256>? contentDigests,
            HashDigest256[]? structuralDigests,
            List<CandidateGroupWorkItem> exactGroupWork,
            List<CandidateGroupWorkItem> structuralGroupWork,
            string sourceLabel,
            DuplicateDetectionOptions options,
            int totalAssetsInspected,
            DetectionMetrics metrics,
            CancellationToken ct)
        {
            int hashedCount = contentDigests?.Count ?? 0;

            if (exactGroupWork.Count == 0 && structuralGroupWork.Count == 0)
            {
                return new DuplicateDetectionReport
                {
                    SchemaVersion = DuplicateDetectionReport.CurrentSchemaVersion,
                    SourceLabel = AssetSemanticDiffService.SanitizeReportLabel(sourceLabel),
                    GeneratedUtc = options.GeneratedUtcOverride ?? DateTimeOffset.UtcNow,
                    TotalAssetsInspected = totalAssetsInspected,
                    AssetsWithContentHash = hashedCount,
                    CandidatesEvaluated = metrics.CandidatesEvaluated,
                    EliminatedBySizeCount = metrics.EliminatedBySizeCount,
                    EliminatedByPartialHashCount = metrics.EliminatedByPartialHashCount,
                    FullPayloadHashCount = metrics.FullPayloadHashCount,
                    PayloadBytesRead = metrics.PayloadBytesRead,
                    ExactByteConfirmations = metrics.ExactByteConfirmations
                };
            }

            var survivingSlots = new HashSet<int>();
            var survivingFiles = new HashSet<int>();

            void CollectSurvivors(List<CandidateGroupWorkItem> workItems)
            {
                for (int g = 0; g < workItems.Count; g++)
                {
                    var list = workItems[g].SlotIndices;
                    for (int i = 0; i < list.Count; i++)
                    {
                        int slotIdx = list[i];
                        if (survivingSlots.Add(slotIdx))
                        {
                            survivingFiles.Add(slots[slotIdx].FileIndex);
                        }
                    }
                }
            }

            CollectSurvivors(exactGroupWork);
            CollectSurvivors(structuralGroupWork);

            var containerMaps = new Dictionary<int, Dictionary<long, string>>(survivingFiles.Count);
            var relativePaths = new Dictionary<int, string>(survivingFiles.Count);
            var fileNames = new Dictionary<int, string>(survivingFiles.Count);
            var resolvedNames = new Dictionary<int, string>(survivingSlots.Count);

            var orderedSurvivorSlots = new List<int>(survivingSlots);
            orderedSurvivorSlots.Sort((a, b) =>
            {
                int cmp = slots[a].FileIndex.CompareTo(slots[b].FileIndex);
                return cmp != 0 ? cmp : slots[a].ObjectIndex.CompareTo(slots[b].ObjectIndex);
            });

            int currentFileIndex = -1;
            FileReader? localReader = null;
            try
            {
                for (int i = 0; i < orderedSurvivorSlots.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int slotIdx = orderedSurvivorSlots[i];
                    var slot = slots[slotIdx];
                    var sf = files[slot.FileIndex];

                    if (slot.FileIndex != currentFileIndex)
                    {
                        localReader?.Dispose();
                        localReader = sf.reader.Clone();
                        currentFileIndex = slot.FileIndex;

                        containerMaps[currentFileIndex] = BuildContainerPathMap(sf, ct);
                        relativePaths[currentFileIndex] = relPathOverrides != null
                            ? relPathOverrides[currentFileIndex]
                            : ResolveRelativeFilePath(sf, baseDirectory);
                        fileNames[currentFileIndex] = SanitizeFileName(sf.fileName);
                    }

                    Object? existing = null;
                    if (sf.TryGetObject(slot.PathId, out var loaded) && loaded != null)
                    {
                        existing = loaded;
                    }

                    var info = sf.m_Objects[slot.ObjectIndex];
                    resolvedNames[slotIdx] = ResolveObjectName(existing, localReader!, sf, info, slot.Type);
                }
            }
            finally
            {
                localReader?.Dispose();
            }

            Dictionary<int, string>? summaryCache = options.DetectStructuralDuplicates ? new Dictionary<int, string>() : null;
            string ResolveCanonicalStructuralSummary(int canonicalSlotIdx)
            {
                if (!options.DetectStructuralDuplicates)
                {
                    return string.Empty;
                }

                if (summaryCache!.TryGetValue(canonicalSlotIdx, out string? cached))
                {
                    return cached;
                }

                var slot = slots[canonicalSlotIdx];
                var sf = files[slot.FileIndex];
                var info = sf.m_Objects[slot.ObjectIndex];
                string resolved;
                if (sf.TryGetObject(slot.PathId, out var existing) && existing != null)
                {
                    resolved = FormatStructuralSummaryFromObject(slot.Type, info, existing);
                }
                else if (!RequiresStructuralPayloadRead(slot.Type))
                {
                    resolved = $"{slot.Type} ({info.byteSize.ToString("N0", CultureInfo.InvariantCulture)} B)";
                }
                else
                {
                    using var summaryReader = sf.reader.Clone();
                    var fileStream = GetDirectFileStream(summaryReader);
                    if (TryFormatStructuralSummaryHeaderOnly(summaryReader, fileStream, sf, info, slot.Type, out string headerSummary))
                    {
                        resolved = headerSummary;
                    }
                    else
                    {
                        try
                        {
                            var objReader = new ObjectReader(summaryReader, sf, info);
                            var parsedObj = AssetsManager.CreateObjectFromReader(objReader);
                            parsedObj?.DetachTemporaryReader();
                            resolved = FormatStructuralSummaryFromObject(slot.Type, info, parsedObj);
                        }
                        catch
                        {
                            resolved = $"{slot.Type} ({info.byteSize.ToString("N0", CultureInfo.InvariantCulture)} B)";
                        }
                    }
                }

                summaryCache[canonicalSlotIdx] = resolved;
                return resolved;
            }

            var exactGroups = new List<DuplicateAssetGroup>(exactGroupWork.Count);
            long exactWastedBytes = 0;
            int exactDupAssetCount = 0;

            for (int g = 0; g < exactGroupWork.Count; g++)
            {
                ct.ThrowIfCancellationRequested();
                var item = exactGroupWork[g];
                var group = BuildDuplicateGroupFromSlots(
                    DuplicateDetectionKind.ExactContentHash,
                    item.AssetType,
                    item.Digest.ToHexStringLower(),
                    item.SlotIndices,
                    slots,
                    flags,
                    externalSizes,
                    contentDigests,
                    structuralDigests,
                    containerMaps,
                    relativePaths,
                    fileNames,
                    resolvedNames,
                    ResolveCanonicalStructuralSummary);
                exactGroups.Add(group);
                exactWastedBytes += group.WastedBytes;
                exactDupAssetCount += group.DuplicateCount;
            }
            exactGroups.Sort(CompareDuplicateGroups);

            var structuralGroups = new List<DuplicateAssetGroup>(structuralGroupWork.Count);
            long structuralRedundantBytes = 0;
            int structuralDupAssetCount = 0;

            for (int g = 0; g < structuralGroupWork.Count; g++)
            {
                ct.ThrowIfCancellationRequested();
                var item = structuralGroupWork[g];
                bool hasDiff = GroupAlreadyKnownToDiffer(item.SlotIndices, slots, flags, externalSizes, partialDigests, contentDigests);
                var group = BuildDuplicateGroupFromSlots(
                    DuplicateDetectionKind.StructuralSignature,
                    item.AssetType,
                    item.Digest.ToHexStringLower(),
                    item.SlotIndices,
                    slots,
                    flags,
                    externalSizes,
                    contentDigests,
                    structuralDigests,
                    containerMaps,
                    relativePaths,
                    fileNames,
                    resolvedNames,
                    ResolveCanonicalStructuralSummary,
                    hasDifferentContentHashesOverride: hasDiff);
                structuralGroups.Add(group);
                structuralRedundantBytes += group.WastedBytes;
                structuralDupAssetCount += group.DuplicateCount;
            }
            structuralGroups.Sort(CompareDuplicateGroups);

            return new DuplicateDetectionReport
            {
                SchemaVersion = DuplicateDetectionReport.CurrentSchemaVersion,
                SourceLabel = AssetSemanticDiffService.SanitizeReportLabel(sourceLabel),
                GeneratedUtc = options.GeneratedUtcOverride ?? DateTimeOffset.UtcNow,
                TotalAssetsInspected = totalAssetsInspected,
                AssetsWithContentHash = hashedCount,
                ExactDuplicateGroupCount = exactGroups.Count,
                ExactDuplicateAssetCount = exactDupAssetCount,
                TotalExactWastedBytes = exactWastedBytes,
                StructuralDuplicateGroupCount = structuralGroups.Count,
                StructuralDuplicateAssetCount = structuralDupAssetCount,
                TotalStructuralRedundantBytes = structuralRedundantBytes,
                CandidatesEvaluated = metrics.CandidatesEvaluated,
                EliminatedBySizeCount = metrics.EliminatedBySizeCount,
                EliminatedByPartialHashCount = metrics.EliminatedByPartialHashCount,
                FullPayloadHashCount = metrics.FullPayloadHashCount,
                PayloadBytesRead = metrics.PayloadBytesRead,
                ExactByteConfirmations = metrics.ExactByteConfirmations,
                ExactGroups = exactGroups,
                StructuralGroups = structuralGroups
            };
        }

        private static DuplicateAssetGroup BuildDuplicateGroupFromSlots(
            DuplicateDetectionKind kind,
            ClassIDType assetType,
            string fingerprint,
            List<int> rawSlots,
            List<CandidateSlot> slots,
            Span<byte> flags,
            long[]? externalSizes,
            Dictionary<int, HashDigest256>? contentDigests,
            HashDigest256[]? structuralDigests,
            Dictionary<int, Dictionary<long, string>> containerMaps,
            Dictionary<int, string> relativePaths,
            Dictionary<int, string> fileNames,
            Dictionary<int, string> resolvedNames,
            Func<int, string> summaryResolver,
            bool hasDifferentContentHashesOverride = false)
        {

            rawSlots.Sort((idxA, idxB) =>
            {
                var a = slots[idxA];
                var b = slots[idxB];
                containerMaps[a.FileIndex].TryGetValue(a.PathId, out string? ca);
                containerMaps[b.FileIndex].TryGetValue(b.PathId, out string? cb);
                int cmp = string.IsNullOrWhiteSpace(ca).CompareTo(string.IsNullOrWhiteSpace(cb));
                if (cmp != 0) return cmp;
                string na = resolvedNames[idxA];
                string nb = resolvedNames[idxB];
                cmp = string.IsNullOrWhiteSpace(na).CompareTo(string.IsNullOrWhiteSpace(nb));
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(relativePaths[a.FileIndex], relativePaths[b.FileIndex]);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(fileNames[a.FileIndex], fileNames[b.FileIndex]);
                if (cmp != 0) return cmp;
                return a.PathId.CompareTo(b.PathId);
            });

            string typeName = AssetItem.GetCachedTypeString(assetType);
            var members = new List<DuplicateAssetMember>(rawSlots.Count);
            var containers = new HashSet<string>(StringComparer.Ordinal);
            long totalBytes = 0;

            for (int i = 0; i < rawSlots.Count; i++)
            {
                int slotIdx = rawSlots[i];
                var slot = slots[slotIdx];
                string relPath = relativePaths[slot.FileIndex];
                string sfName = fileNames[slot.FileIndex];
                containerMaps[slot.FileIndex].TryGetValue(slot.PathId, out string? containerPath);
                string rawName = resolvedNames[slotIdx];
                long extBytes = (flags[slotIdx] & FlagHasExternalStream) != 0 && externalSizes != null
                    ? externalSizes[slotIdx]
                    : 0L;
                string? contentHash = (flags[slotIdx] & FlagHasContentDigest) != 0 && contentDigests != null && contentDigests.TryGetValue(slotIdx, out var cDigest)
                    ? cDigest.ToHexStringLower()
                    : null;
                string structuralSig = (flags[slotIdx] & FlagHasStructuralDigest) != 0 && structuralDigests != null
                    ? structuralDigests[slotIdx].ToHexStringLower()
                    : string.Empty;

                var member = new DuplicateAssetMember
                {
                    RelativeFilePath = relPath,
                    SerializedFileName = sfName,
                    PathId = slot.PathId,
                    AssetType = slot.Type,
                    TypeName = typeName,
                    Name = string.IsNullOrWhiteSpace(rawName) ? $"{typeName} ({slot.PathId})" : rawName,
                    ContainerPath = containerPath ?? string.Empty,
                    SerializedByteSize = slot.ByteSize,
                    ExternalStreamedByteSize = extBytes,
                    ContentHash = contentHash,
                    StructuralSignature = structuralSig,
                    IsCanonicalRepresentative = i == 0
                };
                members.Add(member);
                totalBytes += member.TotalByteSize;

                string containerKey = !string.IsNullOrWhiteSpace(relPath) ? relPath : sfName;
                if (!string.IsNullOrWhiteSpace(containerKey))
                {
                    containers.Add(containerKey);
                }
            }

            var canonical = members[0];
            long wastedBytes = Math.Max(0L, totalBytes - canonical.TotalByteSize);
            var sortedContainers = containers.OrderBy(static c => c, StringComparer.Ordinal).ToList();
            bool hasDifferentContentHashes = hasDifferentContentHashesOverride;

            return new DuplicateAssetGroup
            {
                Kind = kind,
                AssetType = assetType,
                TypeName = typeName,
                Fingerprint = fingerprint,
                StructuralSummary = summaryResolver(rawSlots[0]),
                CanonicalRepresentative = canonical,
                Members = members,
                RepresentativeByteSize = canonical.TotalByteSize,
                WastedBytes = wastedBytes,
                DistinctContainerCount = sortedContainers.Count,
                Containers = sortedContainers,
                HasDifferentContentHashes = hasDifferentContentHashes
            };
        }

        private static bool RequiresStructuralPayloadRead(ClassIDType classType) => classType is
            ClassIDType.TextAsset
            or ClassIDType.Texture2D
            or ClassIDType.AudioClip
            or ClassIDType.Mesh
            or ClassIDType.Texture2DArray
            or ClassIDType.Cubemap
            or ClassIDType.VideoClip
            or ClassIDType.AnimationClip
            or ClassIDType.Material;

        private static bool TryComputeStructuralDigestHeaderOnly(
            FileReader localReader,
            FileStream? fileStream,
            SerializedFile sf,
            ObjectInfo info,
            int slotIdx,
            ClassIDType classType,
            Span<byte> flags,
            IncrementalHash hash,
            out HashDigest256 digest,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors)
        {
            switch (classType)
            {
                case ClassIDType.TextAsset:
                    if (TryReadTextAssetScriptLength(localReader, fileStream, sf, info, out int scriptLen))
                    {
                        digest = ComputeTextAssetStructuralDigest(scriptLen, hash);
                        return true;
                    }
                    digest = default;
                    return false;

                case ClassIDType.Texture2D:
                case ClassIDType.AudioClip:
                case ClassIDType.Mesh:
                    return TryReadStreamHeaderOnly(
                        localReader,
                        sf,
                        info,
                        slotIdx,
                        classType,
                        flags,
                        hash,
                        computeStructuralDigest: true,
                        out digest,
                        ref externalSizes,
                        ref streamDescriptors);

                default:
                    digest = default;
                    return false;
            }
        }

        private static bool TryFormatStructuralSummaryHeaderOnly(
            FileReader localReader,
            FileStream? fileStream,
            SerializedFile sf,
            ObjectInfo info,
            ClassIDType classType,
            out string summary)
        {
            summary = string.Empty;
            switch (classType)
            {
                case ClassIDType.TextAsset:
                    if (TryReadTextAssetScriptLength(localReader, fileStream, sf, info, out int scriptLen))
                    {
                        summary = $"TextAsset {scriptLen.ToString("N0", CultureInfo.InvariantCulture)} B";
                        return true;
                    }
                    return false;

                case ClassIDType.Texture2D:
                    if (TryReadTexture2DHeader(localReader, sf, info, out var texHeader))
                    {
                        summary = $"Texture2D {texHeader.Width}x{texHeader.Height} {(TextureFormat)texHeader.Format} mips={texHeader.MipCount}";
                        return true;
                    }
                    return false;

                case ClassIDType.AudioClip:
                    if (TryReadAudioClipHeader(localReader, sf, info, out var audioHeader))
                    {
                        summary = string.Create(CultureInfo.InvariantCulture, $"AudioClip {audioHeader.Channels}ch {audioHeader.Frequency}Hz {audioHeader.Length:F2}s {(AudioCompressionFormat)audioHeader.CompressionFormat}");
                        return true;
                    }
                    return false;

                case ClassIDType.Mesh:
                    if (TryReadMeshHeader(localReader, sf, info, hash: null, out var meshHeader))
                    {
                        summary = $"Mesh verts={meshHeader.VertexCount} indices={meshHeader.TotalIndices} submeshes={meshHeader.SubMeshCount} channels={meshHeader.ActiveChannels}";
                        return true;
                    }
                    return false;

                default:
                    return false;
            }
        }

        private static bool TryReadStreamHeaderOnly(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            int slotIdx,
            ClassIDType classType,
            Span<byte> flags,
            IncrementalHash hash,
            bool computeStructuralDigest,
            out HashDigest256 structuralDigest,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors)
        {
            structuralDigest = default;

            switch (classType)
            {
                case ClassIDType.Texture2D:
                    if (!TryReadTexture2DHeader(localReader, sf, info, out var tex))
                    {
                        return false;
                    }

                    RecordStreamMetadata(
                        slotIdx,
                        tex.StreamPath,
                        tex.StreamOffset,
                        tex.StreamSize,
                        flags,
                        ref externalSizes,
                        ref streamDescriptors);

                    if (computeStructuralDigest)
                    {
                        AppendField(hash, "dup-struct-v1"u8);
                        AppendInt32(hash, (int)classType);
                        AppendField(hash, "Texture2D"u8);
                        AppendInt32(hash, tex.Width);
                        AppendInt32(hash, tex.Height);
                        AppendInt32(hash, tex.Format);
                        AppendInt32(hash, tex.MipCount);
                        AppendInt32(hash, tex.ColorSpace);
                        AppendInt32(hash, tex.ImageDataSize);
                        Span<byte> digestBytes = stackalloc byte[32];
                        hash.GetHashAndReset(digestBytes);
                        structuralDigest = HashDigest256.FromBytes(digestBytes);
                    }
                    return true;

                case ClassIDType.AudioClip:
                    if (!TryReadAudioClipHeader(localReader, sf, info, out var audio))
                    {
                        return false;
                    }

                    RecordStreamMetadata(
                        slotIdx,
                        audio.StreamPath,
                        audio.StreamOffset,
                        audio.StreamSize,
                        flags,
                        ref externalSizes,
                        ref streamDescriptors);

                    if (computeStructuralDigest)
                    {
                        AppendField(hash, "dup-struct-v1"u8);
                        AppendInt32(hash, (int)classType);
                        AppendField(hash, "AudioClip"u8);
                        AppendInt32(hash, audio.Channels);
                        AppendInt32(hash, audio.Frequency);
                        AppendInt32(hash, audio.BitsPerSample);
                        AppendInt32(hash, BitConverter.SingleToInt32Bits(audio.Length));
                        AppendInt32(hash, audio.CompressionFormat);
                        Span<byte> digestBytes = stackalloc byte[32];
                        hash.GetHashAndReset(digestBytes);
                        structuralDigest = HashDigest256.FromBytes(digestBytes);
                    }
                    return true;

                case ClassIDType.Mesh:
                    if (!TryReadMeshHeader(localReader, sf, info, computeStructuralDigest ? hash : null, out var mesh))
                    {
                        return false;
                    }

                    RecordStreamMetadata(
                        slotIdx,
                        mesh.StreamPath,
                        mesh.StreamOffset,
                        mesh.StreamSize,
                        flags,
                        ref externalSizes,
                        ref streamDescriptors);

                    if (computeStructuralDigest)
                    {
                        structuralDigest = mesh.StructuralDigest;
                    }
                    return true;

                default:
                    return false;
            }
        }

        private readonly struct Texture2DHeaderInfo
        {
            public readonly int Width;
            public readonly int Height;
            public readonly int Format;
            public readonly int MipCount;
            public readonly int ColorSpace;
            public readonly int ImageDataSize;
            public readonly string StreamPath;
            public readonly long StreamOffset;
            public readonly long StreamSize;

            public Texture2DHeaderInfo(int width, int height, int format, int mipCount, int colorSpace, int imageDataSize, string streamPath, long streamOffset, long streamSize)
            {
                Width = width;
                Height = height;
                Format = format;
                MipCount = mipCount;
                ColorSpace = colorSpace;
                ImageDataSize = imageDataSize;
                StreamPath = streamPath;
                StreamOffset = streamOffset;
                StreamSize = streamSize;
            }
        }

        private readonly struct AudioClipHeaderInfo
        {
            public readonly int Channels;
            public readonly int Frequency;
            public readonly int BitsPerSample;
            public readonly float Length;
            public readonly int CompressionFormat;
            public readonly string StreamPath;
            public readonly long StreamOffset;
            public readonly long StreamSize;

            public AudioClipHeaderInfo(int channels, int frequency, int bitsPerSample, float length, int compressionFormat, string streamPath, long streamOffset, long streamSize)
            {
                Channels = channels;
                Frequency = frequency;
                BitsPerSample = bitsPerSample;
                Length = length;
                CompressionFormat = compressionFormat;
                StreamPath = streamPath;
                StreamOffset = streamOffset;
                StreamSize = streamSize;
            }
        }

        private readonly struct MeshHeaderInfo
        {
            public readonly int VertexCount;
            public readonly long TotalIndices;
            public readonly int SubMeshCount;
            public readonly int ActiveChannels;
            public readonly string StreamPath;
            public readonly long StreamOffset;
            public readonly long StreamSize;
            public readonly HashDigest256 StructuralDigest;

            public MeshHeaderInfo(int vertexCount, long totalIndices, int subMeshCount, int activeChannels, string streamPath, long streamOffset, long streamSize, HashDigest256 structuralDigest)
            {
                VertexCount = vertexCount;
                TotalIndices = totalIndices;
                SubMeshCount = subMeshCount;
                ActiveChannels = activeChannels;
                StreamPath = streamPath;
                StreamOffset = streamOffset;
                StreamSize = streamSize;
                StructuralDigest = structuralDigest;
            }
        }

        private static bool TryReadTextAssetScriptLength(
            FileReader localReader,
            FileStream? fileStream,
            SerializedFile sf,
            ObjectInfo info,
            out int scriptLength)
        {
            scriptLength = 0;
            try
            {
                long start = info.byteStart;
                uint size = info.byteSize;
                if (start < 0 || start + size > localReader.BaseStream.Length)
                {
                    return false;
                }

                if (sf.version.Length == 0)
                {
                    return false;
                }

                if (info.serializedType != null
                    && (info.serializedType.m_Type != null
                        || sf.assetsManager?.TypeTreeStore is { LearnedTypeTreeCount: > 0 })
                    && TypeTreeLayoutHelper.ResolveTypeTree(new ObjectReader(localReader, sf, info))?.m_Nodes is { Count: > 0 } nodes
                    && !HasStandardTextAssetLayout(nodes, allowPathName: sf.IsTuanjie || sf.version[0] < 2017))
                {
                    return false;
                }

                long relPos = 0;
                if (sf.m_TargetPlatform == BuildTarget.NoTarget)
                {
                    int pptrSize = sf.header.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                    relPos = 4L + (2L * pptrSize);
                }

                if (relPos + 8L > size)
                {
                    return false;
                }

                bool bigEndian = localReader.Endian == EndianType.BigEndian;
                int probeLen = (int)Math.Min(TextAssetHeaderProbeBytes, size - relPos);
                Span<byte> probeStorage = stackalloc byte[TextAssetHeaderProbeBytes];
                Span<byte> probe = probeStorage.Slice(0, probeLen);
                if (!ReadAtExact(localReader, fileStream, start + relPos, probe))
                {
                    return false;
                }

                int nameLen = bigEndian
                    ? BinaryPrimitives.ReadInt32BigEndian(probe)
                    : BinaryPrimitives.ReadInt32LittleEndian(probe);
                if (nameLen < 0)
                {
                    return false;
                }

                long alignedNameLen = ((long)nameLen + 3L) & ~3L;
                long scriptLenRel = 4L + alignedNameLen;
                if (relPos + scriptLenRel + 4L > size)
                {
                    return false;
                }

                int rawScriptLen;
                if (scriptLenRel + 4L <= probeLen)
                {
                    var lenSlice = probe.Slice((int)scriptLenRel, 4);
                    rawScriptLen = bigEndian
                        ? BinaryPrimitives.ReadInt32BigEndian(lenSlice)
                        : BinaryPrimitives.ReadInt32LittleEndian(lenSlice);
                }
                else
                {
                    Span<byte> lenBuf = stackalloc byte[4];
                    if (!ReadAtExact(localReader, fileStream, start + relPos + scriptLenRel, lenBuf))
                    {
                        return false;
                    }
                    rawScriptLen = bigEndian
                        ? BinaryPrimitives.ReadInt32BigEndian(lenBuf)
                        : BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                }

                if (rawScriptLen < 0)
                {
                    return false;
                }

                long scriptDataEnd = relPos + scriptLenRel + 4L + rawScriptLen;
                if (scriptDataEnd > size)
                {
                    return false;
                }

                if (!sf.IsTuanjie && sf.version[0] >= 2017 && (size - scriptDataEnd) > 3L)
                {
                    return false;
                }

                scriptLength = rawScriptLen;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadTexture2DHeader(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            out Texture2DHeaderInfo header)
        {
            header = default;
            try
            {
                var r = new ObjectReader(localReader, sf, info);
                var v = r.version;
                if (v.Length < 2)
                {
                    return false;
                }

                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(r);
                if (resolvedTypeTree?.m_Nodes is { Count: > 0 } nodes
                    && !HasStandardTexture2DHeaderLayout(nodes, v, r.IsTuanjie))
                {
                    return false;
                }

                r.Reset();
                if (r.platform == BuildTarget.NoTarget)
                {
                    r.ReadUInt32();
                    SkipPPtr(r);
                    SkipPPtr(r);
                }

                SkipAlignedString(r);

                if (v[0] > 2017 || (v[0] == 2017 && v[1] >= 3))
                {
                    if (v[0] < 2023 || (v[0] == 2023 && v[1] < 2))
                    {
                        SkipBytesChecked(r, 5);
                    }
                    if (v[0] > 2020 || (v[0] == 2020 && v[1] >= 2))
                    {
                        SkipBytesChecked(r, 1);
                    }
                    r.AlignStream();
                }

                int width = r.ReadInt32();
                int height = r.ReadInt32();
                SkipBytesChecked(r, 4);
                if (v[0] >= 2020)
                {
                    SkipBytesChecked(r, 4);
                }
                if (r.IsTuanjie)
                {
                    SkipBytesChecked(r, 32);
                    SkipCountedArray(r, 4);
                }

                int format = r.ReadInt32();
                int mipCount;
                if (v[0] < 5 || (v[0] == 5 && v[1] < 2))
                {
                    _ = r.ReadBoolean();
                    mipCount = 0;
                }
                else
                {
                    mipCount = r.ReadInt32();
                }

                if (v[0] > 2 || (v[0] == 2 && v[1] >= 6)) SkipBytesChecked(r, 1);
                if (v[0] >= 2020) SkipBytesChecked(r, 1);
                if (v[0] > 2022 || (v[0] == 2022 && v[1] >= 2))
                {
                    SkipBytesChecked(r, 1);
                    r.AlignStream();
                    SkipAlignedString(r);
                }
                else if (v[0] > 2019 || (v[0] == 2019 && v[1] >= 3))
                {
                    SkipBytesChecked(r, 1);
                }
                if (v[0] >= 3 && (v[0] < 5 || (v[0] == 5 && v[1] <= 4)))
                {
                    SkipBytesChecked(r, 1);
                }
                if (v[0] > 2018 || (v[0] == 2018 && v[1] >= 2))
                {
                    SkipBytesChecked(r, 1);
                }
                r.AlignStream();
                if (v[0] > 2018 || (v[0] == 2018 && v[1] >= 2))
                {
                    SkipBytesChecked(r, 4);
                }

                SkipBytesChecked(r, 8);
                SkipBytesChecked(r, v[0] >= 2017 ? 24 : 16);
                if (v[0] >= 3) SkipBytesChecked(r, 4);
                int colorSpace = (v[0] > 3 || (v[0] == 3 && v[1] >= 5)) ? r.ReadInt32() : 0;
                if (v[0] > 2020 || (v[0] == 2020 && v[1] >= 2))
                {
                    SkipByteArray(r);
                    r.AlignStream();
                }

                int inlineDataSize = r.ReadInt32();
                if (inlineDataSize < 0)
                {
                    return false;
                }

                bool hasStreamDataField = v[0] > 5 || (v[0] == 5 && v[1] >= 3);
                long streamOffset = 0;
                long streamSize = 0;
                string streamPath = string.Empty;
                int imageDataSizeForSig = 0;

                if (inlineDataSize == 0)
                {
                    if (hasStreamDataField && r.RemainingBytes >= 12)
                    {
                        if (!TryReadStreamingInfo(r, out streamOffset, out streamSize, out streamPath))
                        {
                            return false;
                        }
                        if (!string.IsNullOrEmpty(streamPath) && streamSize > 0)
                        {
                            imageDataSizeForSig = (int)streamSize;
                        }
                    }
                }
                else
                {
                    long remainingInObj = r.RemainingBytes;
                    long availableInline = r.BaseStream.CanSeek
                        ? Math.Min(remainingInObj, Math.Max(0L, r.BaseStream.Length - r.Position))
                        : remainingInObj;
                    long effectiveInline = Math.Min((long)inlineDataSize, availableInline);
                    imageDataSizeForSig = (int)effectiveInline;

                    if (inlineDataSize <= availableInline && hasStreamDataField)
                    {
                        SkipBytesChecked(r, inlineDataSize);
                        r.AlignStream();
                        if (r.RemainingBytes >= 12)
                        {
                            if (!TryReadStreamingInfo(r, out long tailOffset, out long tailSize, out string tailPath))
                            {
                                return false;
                            }
                            streamOffset = tailOffset;
                            streamSize = tailSize;
                            streamPath = tailPath;
                            if (!string.IsNullOrEmpty(streamPath) && streamSize > 0)
                            {
                                imageDataSizeForSig = (int)streamSize;
                            }
                        }
                    }
                }

                header = new Texture2DHeaderInfo(width, height, format, mipCount, colorSpace, imageDataSizeForSig, streamPath, streamOffset, streamSize);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadAudioClipHeader(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            out AudioClipHeaderInfo header)
        {
            header = default;
            try
            {
                var r = new ObjectReader(localReader, sf, info);
                var v = r.version;
                if (v.Length < 2)
                {
                    return false;
                }

                r.Reset();
                if (r.platform == BuildTarget.NoTarget)
                {
                    r.ReadUInt32();
                    SkipPPtr(r);
                    SkipPPtr(r);
                }

                SkipAlignedString(r);

                int channels = 0;
                int frequency = 0;
                int bitsPerSample = 0;
                float length = 0f;
                int compressionFormat = 0;
                string streamPath = string.Empty;
                long streamOffset = 0;
                long streamSize = 0;

                if (v[0] < 5)
                {
                    SkipBytesChecked(r, 10);
                    r.AlignStream();
                    if (v[0] >= 4 || (v[0] == 3 && v[1] >= 2))
                    {
                        SkipBytesChecked(r, 4);
                        streamSize = r.ReadInt32();
                        if (streamSize < 0)
                        {
                            return false;
                        }
                        long tsize = streamSize % 4 != 0 ? streamSize + 4 - (streamSize % 4) : streamSize;
                        if (r.byteSize + r.byteStart - r.Position != tsize)
                        {
                            streamOffset = r.ReadUInt32();
                            streamPath = sf.fullName + ".resS";
                        }
                    }
                    else
                    {
                        streamSize = r.ReadInt32();
                        if (streamSize < 0)
                        {
                            return false;
                        }
                    }
                }
                else
                {
                    SkipBytesChecked(r, 4);
                    channels = r.ReadInt32();
                    frequency = r.ReadInt32();
                    bitsPerSample = r.ReadInt32();
                    length = r.ReadSingle();
                    SkipBytesChecked(r, 1);
                    r.AlignStream();
                    SkipBytesChecked(r, 4);
                    SkipBytesChecked(r, 3);
                    r.AlignStream();

                    streamPath = r.ReadAlignedString();
                    if (!IsPlausibleStreamPath(streamPath))
                    {
                        return false;
                    }
                    streamOffset = r.ReadInt64();
                    streamSize = r.ReadInt64();
                    compressionFormat = r.ReadInt32();
                    if (streamOffset < 0 || streamSize < 0 || r.RemainingBytes > 3)
                    {
                        return false;
                    }
                }

                header = new AudioClipHeaderInfo(channels, frequency, bitsPerSample, length, compressionFormat, streamPath, streamOffset, streamSize);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadMeshHeader(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            IncrementalHash? hash,
            out MeshHeaderInfo header)
        {
            header = default;
            try
            {
                var r = new ObjectReader(localReader, sf, info);
                var v = r.version;
                var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(r);
                if (r.IsTuanjie || v.Length < 2 || v[0] < 2019 || resolvedTypeTree?.m_Nodes is { Count: > 0 })
                {
                    return false;
                }

                r.Reset();
                if (r.platform == BuildTarget.NoTarget)
                {
                    r.ReadUInt32();
                    SkipPPtr(r);
                    SkipPPtr(r);
                }

                SkipAlignedString(r);

                int subMeshCount = r.ReadInt32();
                r.CheckArrayLength(subMeshCount, 48);
                long subMeshesStart = r.Position;
                SkipBytesChecked(r, (long)subMeshCount * 48L);

                SkipCountedArray(r, 40);
                int shapesCount = r.ReadInt32();
                r.CheckArrayLength(shapesCount, 12);
                SkipBytesChecked(r, (long)shapesCount * 12L);
                int shapeChannelCount = r.ReadInt32();
                r.CheckArrayLength(shapeChannelCount, 16);
                for (int i = 0; i < shapeChannelCount; i++)
                {
                    SkipAlignedString(r);
                    SkipBytesChecked(r, 12);
                }
                SkipCountedArray(r, 4);

                int bindPoseCount = r.ReadInt32();
                r.CheckArrayLength(bindPoseCount, 64);
                SkipBytesChecked(r, (long)bindPoseCount * 64L);
                SkipCountedArray(r, 4);
                SkipBytesChecked(r, 4);

                SkipCountedArray(r, 24);
                SkipCountedArray(r, 4);
                SkipBytesChecked(r, 4);
                r.AlignStream();
                SkipBytesChecked(r, 4);

                SkipByteArray(r);
                r.AlignStream();

                uint rawVertexCount = r.ReadUInt32();
                if (rawVertexCount == 0 || rawVertexCount > int.MaxValue)
                {
                    return false;
                }

                int channelCount = r.ReadInt32();
                r.CheckArrayLength(channelCount, 4);
                long channelsStart = r.Position;
                SkipBytesChecked(r, (long)channelCount * 4L);
                SkipByteArray(r);
                r.AlignStream();

                SkipPackedFloatVector(r);
                SkipPackedFloatVector(r);
                SkipPackedFloatVector(r);
                SkipPackedFloatVector(r);
                SkipPackedIntVector(r);
                SkipPackedIntVector(r);
                SkipPackedIntVector(r);
                SkipPackedFloatVector(r);
                SkipPackedIntVector(r);
                SkipPackedIntVector(r);
                SkipBytesChecked(r, 4);

                SkipBytesChecked(r, 24);
                if (r.m_Version < SerializedFileFormatVersion.SharedTypeTrees)
                {
                    SkipBytesChecked(r, 4);
                }
                if (v[0] > 2022 || (v[0] == 2022 && v[1] >= 1))
                {
                    SkipBytesChecked(r, 4);
                    if (r.m_Version >= SerializedFileFormatVersion.SharedTypeTrees)
                    {
                        SkipBytesChecked(r, 2);
                        r.AlignStream();
                    }
                }

                SkipByteArray(r);
                r.AlignStream();
                SkipByteArray(r);
                r.AlignStream();
                SkipBytesChecked(r, 8);
                r.AlignStream();

                if (!TryReadStreamingInfo(r, out long streamOffset, out long streamSize, out string streamPath))
                {
                    return false;
                }

                int vertCount = (int)rawVertexCount;
                long totalIndices = 0;
                int activeChannels = 0;
                HashDigest256 structuralDigest = default;

                if (hash != null)
                {
                    bool hashDirty = true;
                    try
                    {
                        AppendField(hash, "dup-struct-v1"u8);
                        AppendInt32(hash, (int)ClassIDType.Mesh);
                        AppendField(hash, "Mesh"u8);
                        AppendInt32(hash, vertCount);
                        AppendInt32(hash, subMeshCount);

                        r.Position = subMeshesStart;
                        for (int i = 0; i < subMeshCount; i++)
                        {
                            _ = r.ReadUInt32();
                            uint indexCount = r.ReadUInt32();
                            int topology = r.ReadInt32();
                            _ = r.ReadUInt32();
                            _ = r.ReadUInt32();
                            uint subVertCount = r.ReadUInt32();
                            SkipBytesChecked(r, 24);
                            totalIndices += indexCount;
                            AppendUInt32(hash, indexCount);
                            AppendInt32(hash, topology);
                            AppendUInt32(hash, subVertCount);
                        }

                        r.Position = channelsStart;
                        for (int i = 0; i < channelCount; i++)
                        {
                            byte stream = r.ReadByte();
                            byte offset = r.ReadByte();
                            byte format = r.ReadByte();
                            byte dimension = (byte)(r.ReadByte() & 0x0F);
                            if (dimension > 0)
                            {
                                activeChannels++;
                            }
                            AppendInt32(hash, stream);
                            AppendInt32(hash, offset);
                            AppendInt32(hash, format);
                            AppendInt32(hash, dimension);
                        }

                        AppendInt32(hash, bindPoseCount);
                        AppendInt32(hash, shapesCount);

                        Span<byte> digestBytes = stackalloc byte[32];
                        hash.GetHashAndReset(digestBytes);
                        hashDirty = false;
                        structuralDigest = HashDigest256.FromBytes(digestBytes);
                    }
                    finally
                    {
                        if (hashDirty)
                        {
                            ResetIncrementalHash(hash);
                        }
                    }
                }
                else
                {
                    r.Position = subMeshesStart;
                    for (int i = 0; i < subMeshCount; i++)
                    {
                        _ = r.ReadUInt32();
                        totalIndices += r.ReadUInt32();
                        SkipBytesChecked(r, 40);
                    }

                    r.Position = channelsStart;
                    for (int i = 0; i < channelCount; i++)
                    {
                        SkipBytesChecked(r, 3);
                        if ((r.ReadByte() & 0x0F) > 0)
                        {
                            activeChannels++;
                        }
                    }
                }

                header = new MeshHeaderInfo(vertCount, totalIndices, subMeshCount, activeChannels, streamPath, streamOffset, streamSize, structuralDigest);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadStreamingInfo(
            ObjectReader r,
            out long offset,
            out long size,
            out string path)
        {
            offset = r.version[0] >= 2020 ? r.ReadInt64() : r.ReadUInt32();
            uint rawSize = r.ReadUInt32();
            if (r.version[0] < 2020 && rawSize == 0 && offset > 0 && r.RemainingBytes >= 4)
            {
                rawSize = r.ReadUInt32();
            }
            size = rawSize;
            path = r.ReadAlignedString();
            if (offset < 0 || !IsPlausibleStreamPath(path))
            {
                offset = 0;
                size = 0;
                path = string.Empty;
                return false;
            }
            return true;
        }

        private static void RecordStreamMetadataFromObject(
            SerializedFile sf,
            Object obj,
            int slotIdx,
            Span<byte> flags,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors)
        {
            if (PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(
                sf,
                obj,
                out _,
                out string sourcePath,
                out long offset,
                out long size))
            {
                RecordStreamMetadata(slotIdx, sourcePath, offset, size, flags, ref externalSizes, ref streamDescriptors);
            }
            else
            {
                flags[slotIdx] |= FlagHeaderRead;
            }
        }

        private static void RecordStreamMetadata(
            int slotIdx,
            string? streamPath,
            long offset,
            long size,
            Span<byte> flags,
            ref long[]? externalSizes,
            ref Dictionary<int, StreamDescriptor>? streamDescriptors)
        {
            flags[slotIdx] |= FlagHeaderRead;
            if (!string.IsNullOrEmpty(streamPath) && offset >= 0 && size > 0)
            {
                flags[slotIdx] |= FlagHasExternalStream;
                if (externalSizes != null)
                {
                    externalSizes[slotIdx] = size;
                }
                (streamDescriptors ??= new Dictionary<int, StreamDescriptor>())[slotIdx] = new StreamDescriptor(streamPath, offset, size);
            }
        }

        private static ResourceReader? ResolveResourceReader(SerializedFile sf, CandidateSlot slot, StreamDescriptor? extDesc)
        {
            if (sf.TryGetObject(slot.PathId, out var existing) && existing != null)
            {
                if (PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(sf, existing, out var existingReader, out _, out _, out _))
                {
                    return existingReader;
                }
            }

            if (extDesc.HasValue && extDesc.Value.Size > 0 && !string.IsNullOrEmpty(extDesc.Value.Path))
            {
                var desc = extDesc.Value;
                return new ResourceReader(desc.Path, sf, desc.Offset, desc.Size);
            }

            return null;
        }

        private static HashDigest256 ComputeTextAssetStructuralDigest(int scriptLength, IncrementalHash hash)
        {
            AppendField(hash, "dup-struct-v1"u8);
            AppendInt32(hash, (int)ClassIDType.TextAsset);
            AppendField(hash, "TextAsset"u8);
            AppendInt32(hash, scriptLength);
            Span<byte> digestBytes = stackalloc byte[32];
            hash.GetHashAndReset(digestBytes);
            return HashDigest256.FromBytes(digestBytes);
        }

        private static HashDigest256 ComputeGenericStructuralDigest(ClassIDType classType, ObjectInfo info, IncrementalHash hash)
        {
            AppendField(hash, "dup-struct-v1"u8);
            AppendInt32(hash, (int)classType);
            AppendField(hash, "Generic"u8);
            AppendUInt32(hash, info.byteSize);
            if (info.serializedType != null)
            {
                AppendField(hash, info.serializedType.m_KlassName ?? string.Empty);
                AppendField(hash, info.serializedType.m_NameSpace ?? string.Empty);
                if (info.serializedType.m_TypeTreeHash != null)
                {
                    AppendField(hash, Convert.ToHexStringLower(info.serializedType.m_TypeTreeHash));
                }
            }
            Span<byte> digestBytes = stackalloc byte[32];
            hash.GetHashAndReset(digestBytes);
            return HashDigest256.FromBytes(digestBytes);
        }

        private static HashDigest256 ComputeStructuralDigestFromObject(
            ClassIDType classType,
            ObjectInfo info,
            Object? parsedObj,
            IncrementalHash hash)
        {
            AppendField(hash, "dup-struct-v1"u8);
            AppendInt32(hash, (int)classType);

            switch (parsedObj)
            {
                case Texture2D tex:
                    AppendField(hash, "Texture2D"u8);
                    AppendInt32(hash, tex.m_Width);
                    AppendInt32(hash, tex.m_Height);
                    AppendInt32(hash, (int)tex.m_TextureFormat);
                    AppendInt32(hash, tex.m_MipCount);
                    AppendInt32(hash, tex.m_ColorSpace);
                    AppendInt32(hash, tex.image_data?.Size ?? 0);
                    break;

                case Texture2DArray texArray:
                    AppendField(hash, "Texture2DArray"u8);
                    AppendInt32(hash, texArray.m_Width);
                    AppendInt32(hash, texArray.m_Height);
                    AppendInt32(hash, texArray.m_Depth);
                    AppendInt32(hash, (int)texArray.m_TextureFormat);
                    AppendInt32(hash, texArray.m_MipCount);
                    break;

                case Cubemap cube:
                    AppendField(hash, "Cubemap"u8);
                    AppendInt32(hash, cube.Image.m_Width);
                    AppendInt32(hash, cube.Image.m_Height);
                    AppendInt32(hash, (int)cube.Image.m_TextureFormat);
                    AppendInt32(hash, cube.Image.m_MipCount);
                    break;

                case Mesh mesh:
                    AppendField(hash, "Mesh"u8);
                    int vertCount = mesh.m_VertexCount > 0 ? mesh.m_VertexCount : (int)(mesh.m_VertexData?.m_VertexCount ?? 0);
                    AppendInt32(hash, vertCount);
                    var subMeshes = mesh.m_SubMeshes ?? Array.Empty<SubMesh>();
                    AppendInt32(hash, subMeshes.Length);
                    for (int i = 0; i < subMeshes.Length; i++)
                    {
                        var sm = subMeshes[i];
                        AppendUInt32(hash, sm.indexCount);
                        AppendInt32(hash, (int)sm.topology);
                        AppendUInt32(hash, sm.vertexCount);
                    }
                    var channels = mesh.m_VertexData?.m_Channels ?? Array.Empty<ChannelInfo>();
                    for (int i = 0; i < channels.Length; i++)
                    {
                        var ch = channels[i];
                        AppendInt32(hash, ch.stream);
                        AppendInt32(hash, ch.offset);
                        AppendInt32(hash, ch.format);
                        AppendInt32(hash, ch.dimension);
                    }
                    AppendInt32(hash, mesh.m_BindPose?.Length ?? 0);
                    AppendInt32(hash, mesh.m_Shapes?.shapes?.Length ?? 0);
                    break;

                case AnimationClip anim:
                    AppendField(hash, "AnimationClip"u8);
                    float duration = anim.m_MuscleClip != null
                        ? Math.Max(0f, anim.m_MuscleClip.m_StopTime - anim.m_MuscleClip.m_StartTime)
                        : 0f;
                    AppendInt32(hash, BitConverter.SingleToInt32Bits(duration));
                    AppendInt32(hash, BitConverter.SingleToInt32Bits(anim.m_SampleRate));
                    AppendField(hash, anim.m_Legacy ? "1"u8 : "0"u8);
                    int bindingCount = anim.m_ClipBindingConstant?.genericBindings?.Length ?? 0;
                    int legacyCurveCount = (anim.m_PositionCurves?.Length ?? 0)
                        + (anim.m_RotationCurves?.Length ?? 0)
                        + (anim.m_ScaleCurves?.Length ?? 0)
                        + (anim.m_FloatCurves?.Length ?? 0)
                        + (anim.m_EulerCurves?.Length ?? 0);
                    AppendInt32(hash, bindingCount);
                    AppendInt32(hash, legacyCurveCount);
                    break;

                case AudioClip clip:
                    AppendField(hash, "AudioClip"u8);
                    AppendInt32(hash, clip.m_Channels);
                    AppendInt32(hash, clip.m_Frequency);
                    AppendInt32(hash, clip.m_BitsPerSample);
                    AppendInt32(hash, BitConverter.SingleToInt32Bits(clip.m_Length));
                    AppendInt32(hash, (int)clip.m_CompressionFormat);
                    break;

                case VideoClip video:
                    AppendField(hash, "VideoClip"u8);
                    AppendUInt32(hash, video.m_Width);
                    AppendUInt32(hash, video.m_Height);
                    AppendUInt64(hash, video.m_FrameCount);
                    AppendInt64(hash, BitConverter.DoubleToInt64Bits(video.m_FrameRate));
                    break;

                case Material mat:
                    AppendField(hash, "Material"u8);
                    AppendInt32(hash, mat.m_CustomRenderQueue);
                    var kw = (mat.m_ValidKeywords ?? Array.Empty<string>()).OrderBy(static k => k, StringComparer.Ordinal).ToArray();
                    AppendField(hash, string.Join(";", kw));
                    var props = mat.m_SavedProperties;
                    if (props != null)
                    {
                        AppendField(hash, string.Join(";", props.m_TexEnvs.Select(static x => x.Key).OrderBy(static k => k, StringComparer.Ordinal)));
                        AppendField(hash, string.Join(";", props.m_Floats.Select(static x => x.Key).OrderBy(static k => k, StringComparer.Ordinal)));
                        AppendField(hash, string.Join(";", props.m_Colors.Select(static x => x.Key).OrderBy(static k => k, StringComparer.Ordinal)));
                    }
                    break;

                case TextAsset text:
                    AppendField(hash, "TextAsset"u8);
                    AppendInt32(hash, text.m_Script?.Length ?? 0);
                    break;

                default:
                    AppendField(hash, "Generic"u8);
                    AppendUInt32(hash, info.byteSize);
                    if (info.serializedType != null)
                    {
                        AppendField(hash, info.serializedType.m_KlassName ?? string.Empty);
                        AppendField(hash, info.serializedType.m_NameSpace ?? string.Empty);
                        if (info.serializedType.m_TypeTreeHash != null)
                        {
                            AppendField(hash, Convert.ToHexStringLower(info.serializedType.m_TypeTreeHash));
                        }
                    }
                    break;
            }

            Span<byte> digestBytes = stackalloc byte[32];
            hash.GetHashAndReset(digestBytes);
            return HashDigest256.FromBytes(digestBytes);
        }

        private static string FormatStructuralSummaryFromObject(ClassIDType classType, ObjectInfo info, Object? parsedObj)
        {
            switch (parsedObj)
            {
                case Texture2D tex:
                    return $"Texture2D {tex.m_Width}x{tex.m_Height} {tex.m_TextureFormat} mips={tex.m_MipCount}";

                case Texture2DArray texArray:
                    return $"Texture2DArray {texArray.m_Width}x{texArray.m_Height}x{texArray.m_Depth} {texArray.m_TextureFormat}";

                case Cubemap cube:
                    return $"Cubemap {cube.Image.m_Width}x{cube.Image.m_Height} {cube.Image.m_TextureFormat}";

                case Mesh mesh:
                    int vertCount = mesh.m_VertexCount > 0 ? mesh.m_VertexCount : (int)(mesh.m_VertexData?.m_VertexCount ?? 0);
                    var subMeshes = mesh.m_SubMeshes ?? Array.Empty<SubMesh>();
                    long totalIndices = 0;
                    for (int i = 0; i < subMeshes.Length; i++)
                    {
                        totalIndices += subMeshes[i].indexCount;
                    }
                    var channels = mesh.m_VertexData?.m_Channels ?? Array.Empty<ChannelInfo>();
                    int activeChannels = 0;
                    for (int i = 0; i < channels.Length; i++)
                    {
                        if (channels[i].dimension > 0) activeChannels++;
                    }
                    return $"Mesh verts={vertCount} indices={totalIndices} submeshes={subMeshes.Length} channels={activeChannels}";

                case AnimationClip anim:
                    float duration = anim.m_MuscleClip != null
                        ? Math.Max(0f, anim.m_MuscleClip.m_StopTime - anim.m_MuscleClip.m_StartTime)
                        : 0f;
                    int bindingCount = anim.m_ClipBindingConstant?.genericBindings?.Length ?? 0;
                    int legacyCurveCount = (anim.m_PositionCurves?.Length ?? 0)
                        + (anim.m_RotationCurves?.Length ?? 0)
                        + (anim.m_ScaleCurves?.Length ?? 0)
                        + (anim.m_FloatCurves?.Length ?? 0)
                        + (anim.m_EulerCurves?.Length ?? 0);
                    return string.Create(CultureInfo.InvariantCulture, $"AnimationClip dur={duration:F3}s sr={anim.m_SampleRate:F1} curves={bindingCount + legacyCurveCount}");

                case AudioClip clip:
                    return string.Create(CultureInfo.InvariantCulture, $"AudioClip {clip.m_Channels}ch {clip.m_Frequency}Hz {clip.m_Length:F2}s {clip.m_CompressionFormat}");

                case VideoClip video:
                    return string.Create(CultureInfo.InvariantCulture, $"VideoClip {video.m_Width}x{video.m_Height} frames={video.m_FrameCount} fps={video.m_FrameRate:F2}");

                case Material mat:
                    int kwCount = mat.m_ValidKeywords?.Length ?? 0;
                    int texSlots = mat.m_SavedProperties?.m_TexEnvs.Length ?? 0;
                    return $"Material queue={mat.m_CustomRenderQueue} keywords={kwCount} texSlots={texSlots}";

                case TextAsset text:
                    int textLen = text.m_Script?.Length ?? 0;
                    return $"TextAsset {textLen.ToString("N0", CultureInfo.InvariantCulture)} B";

                default:
                    return $"{classType} ({info.byteSize.ToString("N0", CultureInfo.InvariantCulture)} B)";
            }
        }

        private static DuplicateDetectionReport BuildSnapshotReport(
            List<CandidateRecord> records,
            string sourceLabel,
            DuplicateDetectionOptions options,
            CancellationToken ct)
        {
            int hashedCount = 0;
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].HasContentHash)
                {
                    hashedCount++;
                }
            }

            var exactGroups = new List<DuplicateAssetGroup>();
            long exactWastedBytes = 0;
            int exactDupAssetCount = 0;

            if (options.DetectExactDuplicates)
            {
                var byExact = new Dictionary<(ClassIDType Type, HashDigest256 Digest), List<CandidateRecord>>();
                Dictionary<(ClassIDType Type, string Hash), List<CandidateRecord>>? byExactOverride = null;
                for (int i = 0; i < records.Count; i++)
                {
                    if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                    var rec = records[i];
                    if (!rec.HasContentHash)
                    {
                        continue;
                    }

                    if (rec.ContentHashOverride != null)
                    {
                        byExactOverride ??= new Dictionary<(ClassIDType, string), List<CandidateRecord>>();
                        var ovKey = (rec.AssetType, rec.ContentHashOverride);
                        if (!byExactOverride.TryGetValue(ovKey, out var ovList))
                        {
                            ovList = new List<CandidateRecord>(2);
                            byExactOverride[ovKey] = ovList;
                        }

                        ovList.Add(rec);
                        continue;
                    }

                    var key = (rec.AssetType, rec.ContentDigest);
                    if (!byExact.TryGetValue(key, out var list))
                    {
                        list = new List<CandidateRecord>(2);
                        byExact[key] = list;
                    }

                    list.Add(rec);
                }

                foreach (var (key, list) in byExact)
                {
                    ct.ThrowIfCancellationRequested();
                    if (list.Count < 2)
                    {
                        continue;
                    }

                    var group = BuildSnapshotDuplicateGroup(DuplicateDetectionKind.ExactContentHash, key.Type, key.Digest.ToHexStringLower(), list);
                    exactGroups.Add(group);
                    exactWastedBytes += group.WastedBytes;
                    exactDupAssetCount += group.DuplicateCount;
                }

                if (byExactOverride != null)
                {
                    foreach (var (key, list) in byExactOverride)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (list.Count < 2)
                        {
                            continue;
                        }

                        var group = BuildSnapshotDuplicateGroup(DuplicateDetectionKind.ExactContentHash, key.Type, key.Hash, list);
                        exactGroups.Add(group);
                        exactWastedBytes += group.WastedBytes;
                        exactDupAssetCount += group.DuplicateCount;
                    }
                }

                exactGroups.Sort(CompareDuplicateGroups);
            }

            var structuralGroups = new List<DuplicateAssetGroup>();
            long structuralRedundantBytes = 0;
            int structuralDupAssetCount = 0;

            if (options.DetectStructuralDuplicates)
            {
                var byStruct = new Dictionary<(ClassIDType Type, HashDigest256 Digest), List<CandidateRecord>>();
                Dictionary<(ClassIDType Type, string Signature), List<CandidateRecord>>? byStructOverride = null;
                for (int i = 0; i < records.Count; i++)
                {
                    if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                    var rec = records[i];
                    if (!rec.HasStructuralSignature)
                    {
                        continue;
                    }

                    if (rec.StructuralSignatureOverride != null)
                    {
                        byStructOverride ??= new Dictionary<(ClassIDType, string), List<CandidateRecord>>();
                        var ovKey = (rec.AssetType, rec.StructuralSignatureOverride);
                        if (!byStructOverride.TryGetValue(ovKey, out var ovList))
                        {
                            ovList = new List<CandidateRecord>(2);
                            byStructOverride[ovKey] = ovList;
                        }

                        ovList.Add(rec);
                        continue;
                    }

                    var key = (rec.AssetType, rec.StructuralDigest);
                    if (!byStruct.TryGetValue(key, out var list))
                    {
                        list = new List<CandidateRecord>(2);
                        byStruct[key] = list;
                    }

                    list.Add(rec);
                }

                foreach (var (key, list) in byStruct)
                {
                    ct.ThrowIfCancellationRequested();
                    if (list.Count < 2)
                    {
                        continue;
                    }

                    var group = BuildSnapshotDuplicateGroup(DuplicateDetectionKind.StructuralSignature, key.Type, key.Digest.ToHexStringLower(), list);
                    if (options.ExcludeExactMatchesFromStructuralGroups && !group.HasDifferentContentHashes)
                    {
                        continue;
                    }

                    structuralGroups.Add(group);
                    structuralRedundantBytes += group.WastedBytes;
                    structuralDupAssetCount += group.DuplicateCount;
                }

                if (byStructOverride != null)
                {
                    foreach (var (key, list) in byStructOverride)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (list.Count < 2)
                        {
                            continue;
                        }

                        var group = BuildSnapshotDuplicateGroup(DuplicateDetectionKind.StructuralSignature, key.Type, key.Signature, list);
                        if (options.ExcludeExactMatchesFromStructuralGroups && !group.HasDifferentContentHashes)
                        {
                            continue;
                        }

                        structuralGroups.Add(group);
                        structuralRedundantBytes += group.WastedBytes;
                        structuralDupAssetCount += group.DuplicateCount;
                    }
                }

                structuralGroups.Sort(CompareDuplicateGroups);
            }

            return new DuplicateDetectionReport
            {
                SchemaVersion = DuplicateDetectionReport.CurrentSchemaVersion,
                SourceLabel = AssetSemanticDiffService.SanitizeReportLabel(sourceLabel),
                GeneratedUtc = options.GeneratedUtcOverride ?? DateTimeOffset.UtcNow,
                TotalAssetsInspected = records.Count,
                AssetsWithContentHash = hashedCount,
                ExactDuplicateGroupCount = exactGroups.Count,
                ExactDuplicateAssetCount = exactDupAssetCount,
                TotalExactWastedBytes = exactWastedBytes,
                StructuralDuplicateGroupCount = structuralGroups.Count,
                StructuralDuplicateAssetCount = structuralDupAssetCount,
                TotalStructuralRedundantBytes = structuralRedundantBytes,
                CandidatesEvaluated = records.Count,
                ExactGroups = exactGroups,
                StructuralGroups = structuralGroups
            };
        }

        private static DuplicateAssetGroup BuildSnapshotDuplicateGroup(
            DuplicateDetectionKind kind,
            ClassIDType assetType,
            string fingerprint,
            List<CandidateRecord> rawMembers)
        {
            rawMembers.Sort(static (a, b) =>
            {
                int cmp = string.IsNullOrWhiteSpace(a.ContainerPath).CompareTo(string.IsNullOrWhiteSpace(b.ContainerPath));
                if (cmp != 0) return cmp;
                cmp = string.IsNullOrWhiteSpace(a.Name).CompareTo(string.IsNullOrWhiteSpace(b.Name));
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.RelativeFilePath, b.RelativeFilePath);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.SerializedFileName, b.SerializedFileName);
                if (cmp != 0) return cmp;
                return a.PathId.CompareTo(b.PathId);
            });

            string typeName = AssetItem.GetCachedTypeString(assetType);
            var members = new List<DuplicateAssetMember>(rawMembers.Count);
            var containers = new HashSet<string>(StringComparer.Ordinal);
            var distinctContentDigests = new HashSet<HashDigest256>();
            HashSet<string>? distinctContentOverrides = null;
            long totalBytes = 0;

            for (int i = 0; i < rawMembers.Count; i++)
            {
                var r = rawMembers[i];
                var member = new DuplicateAssetMember
                {
                    RelativeFilePath = r.RelativeFilePath,
                    SerializedFileName = r.SerializedFileName,
                    PathId = r.PathId,
                    AssetType = r.AssetType,
                    TypeName = typeName,
                    Name = string.IsNullOrWhiteSpace(r.Name) ? $"{typeName} ({r.PathId})" : r.Name,
                    ContainerPath = r.ContainerPath,
                    SerializedByteSize = r.SerializedByteSize,
                    ExternalStreamedByteSize = r.ExternalStreamedByteSize,
                    ContentHash = r.ResolveContentHashHex(),
                    StructuralSignature = r.ResolveStructuralSignatureHex(),
                    IsCanonicalRepresentative = i == 0
                };
                members.Add(member);
                totalBytes += member.TotalByteSize;

                string containerKey = !string.IsNullOrWhiteSpace(r.RelativeFilePath)
                    ? r.RelativeFilePath
                    : r.SerializedFileName;
                if (!string.IsNullOrWhiteSpace(containerKey))
                {
                    containers.Add(containerKey);
                }

                if (r.HasContentHash)
                {
                    if (r.ContentHashOverride != null)
                    {
                        (distinctContentOverrides ??= new HashSet<string>(StringComparer.Ordinal)).Add(r.ContentHashOverride);
                    }
                    else
                    {
                        distinctContentDigests.Add(r.ContentDigest);
                    }
                }
            }

            var canonical = members[0];
            long wastedBytes = Math.Max(0L, totalBytes - canonical.TotalByteSize);
            var sortedContainers = containers.OrderBy(static c => c, StringComparer.Ordinal).ToList();
            int distinctHashCount = distinctContentDigests.Count + (distinctContentOverrides?.Count ?? 0);
            bool hasDifferentContentHashes = distinctHashCount > 1;
            if (!hasDifferentContentHashes && kind == DuplicateDetectionKind.StructuralSignature && rawMembers.Count > 1)
            {
                long firstTotal = rawMembers[0].SerializedByteSize + rawMembers[0].ExternalStreamedByteSize;
                for (int i = 1; i < rawMembers.Count; i++)
                {
                    if (rawMembers[i].SerializedByteSize + rawMembers[i].ExternalStreamedByteSize != firstTotal)
                    {
                        hasDifferentContentHashes = true;
                        break;
                    }
                }
            }

            return new DuplicateAssetGroup
            {
                Kind = kind,
                AssetType = assetType,
                TypeName = typeName,
                Fingerprint = fingerprint,
                StructuralSummary = rawMembers[0].StructuralSummary,
                CanonicalRepresentative = canonical,
                Members = members,
                RepresentativeByteSize = canonical.TotalByteSize,
                WastedBytes = wastedBytes,
                DistinctContainerCount = sortedContainers.Count,
                Containers = sortedContainers,
                HasDifferentContentHashes = hasDifferentContentHashes
            };
        }

        private static DuplicateDetectionReport CreateEmptyReport(
            string sourceLabel,
            DuplicateDetectionOptions options,
            int totalAssetsInspected,
            DetectionMetrics metrics) =>
            new()
            {
                SchemaVersion = DuplicateDetectionReport.CurrentSchemaVersion,
                SourceLabel = AssetSemanticDiffService.SanitizeReportLabel(sourceLabel),
                GeneratedUtc = options.GeneratedUtcOverride ?? DateTimeOffset.UtcNow,
                TotalAssetsInspected = totalAssetsInspected,
                CandidatesEvaluated = metrics.CandidatesEvaluated,
                EliminatedBySizeCount = metrics.EliminatedBySizeCount,
                EliminatedByPartialHashCount = metrics.EliminatedByPartialHashCount,
                FullPayloadHashCount = metrics.FullPayloadHashCount,
                PayloadBytesRead = metrics.PayloadBytesRead,
                ExactByteConfirmations = metrics.ExactByteConfirmations
            };

        private static int CompareDuplicateGroups(DuplicateAssetGroup a, DuplicateAssetGroup b)
        {
            int cmp = b.WastedBytes.CompareTo(a.WastedBytes);
            if (cmp != 0) return cmp;
            cmp = b.MemberCount.CompareTo(a.MemberCount);
            if (cmp != 0) return cmp;
            cmp = ((int)a.AssetType).CompareTo((int)b.AssetType);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(a.Fingerprint, b.Fingerprint);
        }

        public static string ToJson(DuplicateDetectionReport report, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            return JsonSerializer.Serialize(report, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        public static void ExportJson(DuplicateDetectionReport report, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
            using var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = indented });
            JsonSerializer.Serialize(writer, report, indented ? IndentedJsonOptions : CompactJsonOptions);
            writer.Flush();
        }

        public static string ToCsv(DuplicateDetectionReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteCsv(report, writer);
            return writer.ToString();
        }

        public static void ExportCsv(DuplicateDetectionReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
            using var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 16 * 1024);
            WriteCsv(report, writer);
        }

        private static void WriteCsv(DuplicateDetectionReport report, TextWriter writer)
        {
            writer.WriteLine("Kind,Type,Fingerprint,Members,DistinctContainers,RepresentativeBytes,WastedBytes,CanonicalName,CanonicalFile,CanonicalPathID,Containers");
            WriteCsvGroups(report.ExactGroups, writer);
            WriteCsvGroups(report.StructuralGroups, writer);
        }

        private static void WriteCsvGroups(IReadOnlyList<DuplicateAssetGroup> groups, TextWriter writer)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                WriteCsvField(writer, g.Kind.ToString());
                writer.Write(',');
                WriteCsvField(writer, g.TypeName);
                writer.Write(',');
                WriteCsvField(writer, g.Fingerprint);
                writer.Write(',');
                writer.Write(g.MemberCount.ToString(CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(g.DistinctContainerCount.ToString(CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(g.RepresentativeByteSize.ToString(CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write(g.WastedBytes.ToString(CultureInfo.InvariantCulture));
                writer.Write(',');
                WriteCsvField(writer, g.CanonicalRepresentative.Name);
                writer.Write(',');
                WriteCsvField(writer, g.CanonicalRepresentative.RelativeFilePath);
                writer.Write(',');
                writer.Write(g.CanonicalRepresentative.PathId.ToString(CultureInfo.InvariantCulture));
                writer.Write(',');
                WriteCsvJoinedField(writer, g.Containers, ';');
                writer.WriteLine();
            }
        }

        private static void WriteCsvField(TextWriter writer, string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            var span = value.AsSpan();
            if (span.IndexOfAny(CsvSpecialChars) < 0)
            {
                writer.Write(span);
                return;
            }

            writer.Write('"');
            while (true)
            {
                int quoteIndex = span.IndexOf('"');
                if (quoteIndex < 0)
                {
                    writer.Write(span);
                    break;
                }

                writer.Write(span.Slice(0, quoteIndex));
                writer.Write("\"\"");
                span = span.Slice(quoteIndex + 1);
            }
            writer.Write('"');
        }

        private static void WriteCsvJoinedField(TextWriter writer, IReadOnlyList<string> values, char separator)
        {
            if (values.Count == 0)
            {
                return;
            }

            bool needsQuotes = false;
            for (int i = 0; i < values.Count; i++)
            {
                var item = values[i];
                if (!string.IsNullOrEmpty(item) && item.AsSpan().IndexOfAny(CsvSpecialChars) >= 0)
                {
                    needsQuotes = true;
                    break;
                }
            }

            if (!needsQuotes)
            {
                for (int i = 0; i < values.Count; i++)
                {
                    if (i > 0) writer.Write(separator);
                    writer.Write(values[i]);
                }
                return;
            }

            writer.Write('"');
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) writer.Write(separator);
                var span = (values[i] ?? string.Empty).AsSpan();
                while (true)
                {
                    int quoteIndex = span.IndexOf('"');
                    if (quoteIndex < 0)
                    {
                        writer.Write(span);
                        break;
                    }

                    writer.Write(span.Slice(0, quoteIndex));
                    writer.Write("\"\"");
                    span = span.Slice(quoteIndex + 1);
                }
            }
            writer.Write('"');
        }

        public static string ToMarkdown(DuplicateDetectionReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteMarkdown(report, writer);
            return writer.ToString();
        }

        public static void ExportMarkdown(DuplicateDetectionReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
            using var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 16 * 1024);
            WriteMarkdown(report, writer);
        }

        private static void WriteMarkdown(DuplicateDetectionReport report, TextWriter writer)
        {
            writer.WriteLine("# Asset Duplicate Detection Report");
            writer.WriteLine();
            writer.Write("- **Source**: `");
            writer.Write(report.SourceLabel);
            writer.WriteLine('`');
            writer.Write("- **Generated (UTC)**: `");
            writer.Write(report.GeneratedUtc.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteLine('`');
            writer.Write("- **Total Assets Inspected**: ");
            writer.Write(report.TotalAssetsInspected.ToString("N0", CultureInfo.InvariantCulture));
            writer.Write(" (");
            writer.Write(report.AssetsWithContentHash.ToString("N0", CultureInfo.InvariantCulture));
            writer.WriteLine(" hashed)");
            writer.WriteLine();
            writer.WriteLine("| Category | Groups | Duplicate Copies | Wasted / Redundant Bytes |");
            writer.WriteLine("| --- | ---: | ---: | ---: |");
            writer.Write("| Exact Content (SHA-256) | ");
            writer.Write(report.ExactDuplicateGroupCount.ToString("N0", CultureInfo.InvariantCulture));
            writer.Write(" | ");
            writer.Write(report.ExactDuplicateAssetCount.ToString("N0", CultureInfo.InvariantCulture));
            writer.Write(" | ");
            writer.Write(report.TotalExactWastedBytes.ToString("N0", CultureInfo.InvariantCulture));
            writer.WriteLine(" |");
            writer.Write("| Structural Signature | ");
            writer.Write(report.StructuralDuplicateGroupCount.ToString("N0", CultureInfo.InvariantCulture));
            writer.Write(" | ");
            writer.Write(report.StructuralDuplicateAssetCount.ToString("N0", CultureInfo.InvariantCulture));
            writer.Write(" | ");
            writer.Write(report.TotalStructuralRedundantBytes.ToString("N0", CultureInfo.InvariantCulture));
            writer.WriteLine(" |");

            if (report.ExactGroups.Count > 0)
            {
                writer.WriteLine();
                writer.WriteLine("## Exact Duplicate Groups");
                writer.WriteLine();
                writer.WriteLine("| Type | Canonical Asset | Copies | Containers | Wasted Bytes | Hash Prefix |");
                writer.WriteLine("| --- | --- | ---: | ---: | ---: | --- |");
                for (int i = 0; i < report.ExactGroups.Count; i++)
                {
                    var g = report.ExactGroups[i];
                    var prefix = g.Fingerprint.Length > 16 ? g.Fingerprint.AsSpan(0, 16) : g.Fingerprint.AsSpan();
                    writer.Write("| ");
                    writer.Write(g.TypeName);
                    writer.Write(" | ");
                    WriteEscapedMd(writer, g.CanonicalRepresentative.Name);
                    writer.Write(" | ");
                    writer.Write(g.MemberCount.ToString(CultureInfo.InvariantCulture));
                    writer.Write(" | ");
                    writer.Write(g.DistinctContainerCount.ToString(CultureInfo.InvariantCulture));
                    writer.Write(" | ");
                    writer.Write(g.WastedBytes.ToString("N0", CultureInfo.InvariantCulture));
                    writer.Write(" | `");
                    writer.Write(prefix);
                    writer.WriteLine("` |");
                }
            }
        }

        private static Dictionary<long, string> BuildContainerPathMap(SerializedFile sf, CancellationToken ct)
        {
            var map = new Dictionary<long, string>();
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                var classType = ClassIDTypeHelper.FromClassId(info.classID);
                if (classType != ClassIDType.AssetBundle && classType != ClassIDType.ResourceManager)
                {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                Object? containerObj = null;
                if (sf.TryGetObject(info.m_PathID, out var loaded))
                {
                    containerObj = loaded;
                }
                else
                {
                    try
                    {
                        using var local = sf.reader.Clone();
                        containerObj = AssetsManager.CreateObjectFromReader(new ObjectReader(local, sf, info));
                        containerObj?.DetachTemporaryReader();
                    }
                    catch
                    {
                    }
                }

                if (containerObj is AssetBundle ab && ab.m_Container != null)
                {
                    foreach (var kvp in ab.m_Container)
                    {
                        var pptr = kvp.Value?.asset;
                        if (pptr != null && pptr.m_FileID == 0 && pptr.m_PathID != 0 && !string.IsNullOrWhiteSpace(kvp.Key))
                        {
                            map.TryAdd(pptr.m_PathID, kvp.Key.Trim().Replace('\\', '/'));
                        }
                    }
                }
                else if (containerObj is ResourceManager rm && rm.m_Container != null)
                {
                    foreach (var kvp in rm.m_Container)
                    {
                        var pptr = kvp.Value;
                        if (pptr != null && pptr.m_FileID == 0 && pptr.m_PathID != 0 && !string.IsNullOrWhiteSpace(kvp.Key))
                        {
                            map.TryAdd(pptr.m_PathID, kvp.Key.Trim().Replace('\\', '/'));
                        }
                    }
                }
            }

            return map;
        }

        private static string ResolveRelativeFilePath(SerializedFile sf, string? baseDirectory)
        {
            string source = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : (sf.fullName ?? sf.fileName ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(baseDirectory) && !string.IsNullOrWhiteSpace(source))
            {
                try
                {
                    return PortableBuildSnapshotBuilder.NormalizeRelativePath(Path.GetFullPath(baseDirectory), source);
                }
                catch
                {
                }
            }

            return SanitizeFileName(!string.IsNullOrWhiteSpace(sf.fileName) ? sf.fileName : source);
        }

        private static string ResolveObjectName(Object? parsedObj, FileReader localReader, SerializedFile sf, ObjectInfo info, ClassIDType classType)
        {
            if (parsedObj is Shader shader)
            {
                return shader.DisplayName ?? string.Empty;
            }
            if (parsedObj is NamedObject named)
            {
                return named.m_Name ?? string.Empty;
            }
            if (parsedObj is GameObject go)
            {
                return go.m_Name ?? string.Empty;
            }
            if (parsedObj is MonoBehaviour mb)
            {
                return mb.GetDisplayName();
            }

            try
            {
                if (classType == ClassIDType.Shader)
                {
                    var objReader = new ObjectReader(localReader, sf, info);
                    return Shader.ReadDisplayName(objReader) ?? string.Empty;
                }

                if (sf.TryReadObjectNameSelective(info.m_PathID, localReader, out string selectiveName))
                {
                    return selectiveName;
                }

                var fallbackReader = new ObjectReader(localReader, sf, info);
                return AssetHandle.TryReadObjectName(fallbackReader) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static long GetSlotTotalByteSize(int slotIdx, CandidateSlot slot, byte flag, long[]? externalSizes) =>
            slot.ByteSize + ((flag & FlagHasExternalStream) != 0 && externalSizes != null ? externalSizes[slotIdx] : 0L);

        private static bool IsSplitAssetPath(string path)
        {
            int dot = path.LastIndexOf('.');
            if (dot < 0 || dot + 6 >= path.Length)
            {
                return false;
            }

            var ext = path.AsSpan(dot);
            if (!ext.StartsWith(".split", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var digits = ext.Slice(6);
            if (digits.IsEmpty)
            {
                return false;
            }

            for (int i = 0; i < digits.Length; i++)
            {
                if (!char.IsAsciiDigit(digits[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static void CloseSerializedFileReader(SerializedFile sf)
        {
            sf.ClearMaterializedObjects();
            try
            {
                sf.reader?.Close();
            }
            catch
            {
            }
        }

        private static void LogUnreadableFile(string fullPath, Exception ex)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullPath);
            Logger.Warning(
                $"[{classified.Code}] Skipped unreadable file '{fullPath}' during duplicate detection: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        private static FileStream? GetDirectFileStream(FileReader reader) =>
            reader.BaseStream is FileStream fs && fs.CanSeek && reader.EncryptionBarrier == null ? fs : null;

        private static bool ReadAtExact(FileReader localReader, FileStream? fileStream, long offset, Span<byte> destination)
        {
            if (offset < 0 || destination.IsEmpty)
            {
                return destination.IsEmpty;
            }

            if (fileStream != null)
            {
                int total = 0;
                while (total < destination.Length)
                {
                    int read = RandomAccess.Read(fileStream.SafeFileHandle, destination.Slice(total), offset + total);
                    if (read <= 0)
                    {
                        return false;
                    }
                    total += read;
                }
                return true;
            }

            if (offset + destination.Length > localReader.BaseStream.Length)
            {
                return false;
            }

            localReader.Position = offset;
            localReader.BaseStream.ReadExactly(destination);
            return true;
        }

        private static bool HasStandardTextAssetLayout(List<TypeTreeNode> nodes, bool allowPathName)
        {
            int nextNode = 1;
            bool Expect(string expectedName, bool isScript)
            {
                while (nextNode < nodes.Count && nodes[nextNode].m_Level != 1)
                {
                    nextNode++;
                }
                if (nextNode >= nodes.Count)
                {
                    return false;
                }
                var node = nodes[nextNode];
                if (!string.Equals(node.m_Name, expectedName, StringComparison.Ordinal))
                {
                    return false;
                }
                bool typeOk = isScript
                    ? node.m_Type is "string" or "Array" or "vector" or "TypelessData"
                    : string.Equals(node.m_Type, "string", StringComparison.Ordinal);
                if (!typeOk)
                {
                    return false;
                }
                nextNode++;
                return true;
            }

            if (!Expect("m_Name", isScript: false) || !Expect("m_Script", isScript: true))
            {
                return false;
            }

            while (nextNode < nodes.Count && nodes[nextNode].m_Level != 1)
            {
                nextNode++;
            }
            if (nextNode >= nodes.Count)
            {
                return true;
            }
            if (!allowPathName)
            {
                return false;
            }

            var pathNode = nodes[nextNode];
            if (!string.Equals(pathNode.m_Name, "m_PathName", StringComparison.Ordinal)
                || !string.Equals(pathNode.m_Type, "string", StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = nextNode + 1; i < nodes.Count; i++)
            {
                if (nodes[i].m_Level == 1)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool HasStandardTexture2DHeaderLayout(List<TypeTreeNode> nodes, int[] v, bool isTuanjie)
        {
            int nextNode = 1;
            bool Expect(string expectedName)
            {
                while (nextNode < nodes.Count && nodes[nextNode].m_Level != 1)
                {
                    nextNode++;
                }
                if (nextNode >= nodes.Count || !string.Equals(nodes[nextNode].m_Name, expectedName, StringComparison.Ordinal))
                {
                    return false;
                }
                nextNode++;
                return true;
            }

            bool ExpectEither(string firstName, string secondName)
            {
                while (nextNode < nodes.Count && nodes[nextNode].m_Level != 1)
                {
                    nextNode++;
                }
                if (nextNode >= nodes.Count)
                {
                    return false;
                }
                string actual = nodes[nextNode].m_Name;
                if (!string.Equals(actual, firstName, StringComparison.Ordinal)
                    && !string.Equals(actual, secondName, StringComparison.Ordinal))
                {
                    return false;
                }
                nextNode++;
                return true;
            }

            if (!Expect("m_Name")) return false;
            if (v[0] > 2017 || (v[0] == 2017 && v[1] >= 3))
            {
                if (v[0] < 2023 || (v[0] == 2023 && v[1] < 2))
                {
                    if (!Expect("m_ForcedFallbackFormat") || !Expect("m_DownscaleFallback")) return false;
                }
                if (v[0] > 2020 || (v[0] == 2020 && v[1] >= 2))
                {
                    if (!Expect("m_IsAlphaChannelOptional")) return false;
                }
            }

            if (!Expect("m_Width") || !Expect("m_Height") || !Expect("m_CompleteImageSize")) return false;
            if (v[0] >= 2020 && !Expect("m_MipsStripped")) return false;
            if (isTuanjie && !Expect("m_StreamingEntry")) return false;
            if (!Expect("m_TextureFormat")) return false;

            if (v[0] < 5 || (v[0] == 5 && v[1] < 2))
            {
                if (!Expect("m_MipMap")) return false;
            }
            else if (!Expect("m_MipCount"))
            {
                return false;
            }

            if ((v[0] > 2 || (v[0] == 2 && v[1] >= 6)) && !Expect("m_IsReadable")) return false;
            if (v[0] >= 2020 && !Expect("m_IsPreProcessed")) return false;
            if (v[0] > 2022 || (v[0] == 2022 && v[1] >= 2))
            {
                if (!Expect("m_IgnoreMipmapLimit") || !Expect("m_MipmapLimitGroupName")) return false;
            }
            else if ((v[0] > 2019 || (v[0] == 2019 && v[1] >= 3)) && !Expect("m_IgnoreMasterTextureLimit"))
            {
                return false;
            }
            if (v[0] >= 3 && (v[0] < 5 || (v[0] == 5 && v[1] <= 4)) && !Expect("m_ReadAllowed")) return false;
            if ((v[0] > 2018 || (v[0] == 2018 && v[1] >= 2)) && !Expect("m_StreamingMipmaps")) return false;
            if ((v[0] > 2018 || (v[0] == 2018 && v[1] >= 2)) && !Expect("m_StreamingMipmapsPriority")) return false;
            if (!Expect("m_ImageCount") || !Expect("m_TextureDimension") || !Expect("m_TextureSettings")) return false;
            if (v[0] >= 3 && !Expect("m_LightmapFormat")) return false;
            if ((v[0] > 3 || (v[0] == 3 && v[1] >= 5)) && !Expect("m_ColorSpace")) return false;
            if ((v[0] > 2020 || (v[0] == 2020 && v[1] >= 2)) && !Expect("m_PlatformBlob")) return false;
            if (!ExpectEither("image data", "image_data")) return false;
            if ((v[0] > 5 || (v[0] == 5 && v[1] >= 3)) && !Expect("m_StreamData")) return false;

            return true;
        }

        private static bool IsPlausibleStreamPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return true;
            }
            if (path.Length > 260)
            {
                return false;
            }
            for (int i = 0; i < path.Length; i++)
            {
                if (char.IsControl(path[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static int GetPPtrByteSize(ObjectReader r) =>
            r.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;

        private static void SkipPPtr(ObjectReader r) =>
            SkipBytesChecked(r, GetPPtrByteSize(r));

        private static void SkipAlignedString(ObjectReader r)
        {
            int length = r.ReadInt32();
            SkipBytesChecked(r, length);
            r.AlignStream();
        }

        private static void SkipByteArray(ObjectReader r)
        {
            int length = r.ReadInt32();
            r.CheckArrayLength(length);
            SkipBytesChecked(r, length);
        }

        private static void SkipCountedArray(ObjectReader r, int elementBytes)
        {
            int count = r.ReadInt32();
            r.CheckArrayLength(count, elementBytes);
            SkipBytesChecked(r, (long)count * elementBytes);
        }

        private static void SkipPackedFloatVector(ObjectReader r)
        {
            SkipBytesChecked(r, 12);
            SkipByteArray(r);
            r.AlignStream();
            SkipBytesChecked(r, 1);
            r.AlignStream();
        }

        private static void SkipPackedIntVector(ObjectReader r)
        {
            SkipBytesChecked(r, 4);
            SkipByteArray(r);
            r.AlignStream();
            SkipBytesChecked(r, 1);
            r.AlignStream();
        }

        private static void SkipBytesChecked(ObjectReader r, long byteCount)
        {
            if (byteCount < 0 || byteCount > r.RemainingBytes)
            {
                throw new EndOfStreamException($"Cannot skip {byteCount} bytes; only {r.RemainingBytes} bytes remain in object {r.m_PathID}.");
            }
            if (r.BaseStream.CanSeek && byteCount > r.BaseStream.Length - r.Position)
            {
                throw new EndOfStreamException($"Cannot skip {byteCount} bytes past end of stream in object {r.m_PathID}.");
            }
            r.Position += byteCount;
        }

        private static string SanitizeFileName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string normalized = value.Trim().Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static void ResetIncrementalHash(IncrementalHash hash)
        {
            Span<byte> discard = stackalloc byte[32];
            hash.GetHashAndReset(discard);
        }

        private static void AppendField(IncrementalHash hash, ReadOnlySpan<byte> utf8Bytes)
        {
            Span<byte> lenBytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBytes, utf8Bytes.Length);
            hash.AppendData(lenBytes);
            hash.AppendData(utf8Bytes);
        }

        private static void AppendField(IncrementalHash hash, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                Span<byte> zeroLen = stackalloc byte[4];
                zeroLen.Clear();
                hash.AppendData(zeroLen);
                return;
            }

            int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (maxBytes <= 256)
            {
                Span<byte> buf = stackalloc byte[256];
                int written = Encoding.UTF8.GetBytes(value.AsSpan(), buf);
                AppendField(hash, buf.Slice(0, written));
                return;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int written = Encoding.UTF8.GetBytes(value.AsSpan(), rented);
                AppendField(hash, rented.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static void AppendInt32(IncrementalHash hash, int value)
        {
            Span<byte> buf = stackalloc byte[16];
            Utf8Formatter.TryFormat(value, buf, out int written);
            AppendField(hash, buf.Slice(0, written));
        }

        private static void AppendUInt32(IncrementalHash hash, uint value)
        {
            Span<byte> buf = stackalloc byte[16];
            Utf8Formatter.TryFormat(value, buf, out int written);
            AppendField(hash, buf.Slice(0, written));
        }

        private static void AppendInt64(IncrementalHash hash, long value)
        {
            Span<byte> buf = stackalloc byte[24];
            Utf8Formatter.TryFormat(value, buf, out int written);
            AppendField(hash, buf.Slice(0, written));
        }

        private static void AppendUInt64(IncrementalHash hash, ulong value)
        {
            Span<byte> buf = stackalloc byte[24];
            Utf8Formatter.TryFormat(value, buf, out int written);
            AppendField(hash, buf.Slice(0, written));
        }

        private static void EnsureParentDirectory(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(filePath));
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private static void WriteEscapedMd(TextWriter writer, string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '|':
                        writer.Write("\\|");
                        break;
                    case '\r':
                    case '\n':
                        writer.Write(' ');
                        break;
                    default:
                        writer.Write(ch);
                        break;
                }
            }
        }
    }
}

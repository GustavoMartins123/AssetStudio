#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public sealed record ResourceProbeLocation(
        string RelativeFilePath,
        string AbsoluteFilePath,
        long Offset,
        int Length,
        ulong Seed,
        string ExpectedSha256Hex,
        long AssetPathId,
        SyntheticAssetKind AssetKind);

    public sealed record SparseBundleProbeLocation(
        string BundleRelativePath,
        string BundleAbsolutePath,
        string EntryName,
        long EntryOffsetInBundle,
        long SubStreamOffset,
        int Length,
        ulong Seed,
        string ExpectedSha256Hex);

    public sealed class GeneratedDatasetManifest
    {
        public string RootDirectory { get; init; } = string.Empty;
        public LargeScaleDatasetOptions Options { get; init; } = new();
        public long AssetCount { get; set; }
        public long FileCount { get; set; }
        public long LogicalSizeBytes { get; set; }
        public long PhysicalDiskBytes { get; set; }
        public List<string> GeneratedFiles { get; } = new();
        public List<string> BundlePaths { get; } = new();
        public List<string> SplitPartPaths { get; } = new();
        public List<ResourceProbeLocation> ResourceProbes { get; } = new();
        public List<SparseBundleProbeLocation> SparseBundleProbes { get; } = new();
        public string? PrimaryAssetsPath { get; set; }
        public string? DuplicateCabName { get; set; }
        public string? RepeatedContainerPath { get; set; }
        public string? RepeatedFileName { get; set; }
        public string? ExternalBaseFileName { get; set; }
        public int NestedArchiveDepth { get; set; }
        public string ContentDigestSha256 { get; set; } = string.Empty;
    }

    public static class LargeScaleSyntheticDatasetGenerator
    {
        public const int DefaultProbeBlockBytes = 4096;
        public const int DefaultStreamingIndexDrainBatch = 16_384;
        public const string DefaultDuplicateCabName = "CAB-duplicate0001";
        public const string DefaultRepeatedContainerPath = "assets/shared/common_bundle_asset.dat";
        public const string DefaultRepeatedFileName = "sharedassets0.assets";
        public const string DefaultExternalBaseFileName = "shared_base.assets";

        private const long GiB = 1024L * 1024L * 1024L;
        private const int GiantUncompressedBlockBytes = 1024 * 1024 * 1024;
        private const int MaterializedChunkBytes = 256 * 1024;
        private const int MaxSmallPathSegmentCount = 64;
        private const long FiveGiBProbeOffset = 5L * GiB;
        private const long FiveHundredGiBProbeOffset = 500L * GiB;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static GeneratedDatasetManifest Generate(
            ScopedBenchmarkWorkspace workspace,
            LargeScaleDatasetOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(workspace);
            ArgumentNullException.ThrowIfNull(options);
            if (options.AssetCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "AssetCount must be non-negative.");
            }

            if (options.LogicalSizeBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "LogicalSizeBytes must be non-negative.");
            }

            workspace.ThrowIfCancellationRequested(cancellationToken);

            string datasetRoot = workspace.CreateSubdirectory("dataset");
            var manifest = new GeneratedDatasetManifest
            {
                RootDirectory = datasetRoot,
                Options = options
            };

            switch (options.Layout)
            {
                case PhysicalLayoutScenario.FewFilesManyObjects:
                    GenerateFewFilesManyObjects(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.ManyFilesFewObjects:
                    GenerateManyFilesFewObjects(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.ThousandsOfSmallBundles:
                    GenerateThousandsOfSmallBundles(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.GiantIndividualBundles:
                    GenerateGiantIndividualBundles(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.DeeplyNestedDirectories:
                    GenerateDeeplyNestedDirectories(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.RepeatedFileNames:
                    GenerateRepeatedFileNames(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.RepeatedContainers:
                    GenerateRepeatedContainers(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.DuplicateCabs:
                    GenerateDuplicateCabs(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.MultiFolderDistributed:
                    GenerateMultiFolderDistributed(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.SharedExternalFiles:
                    GenerateSharedExternalFiles(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.ResSAndResourceFiles:
                    GenerateResSAndResourceFiles(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.SplitNFiles:
                    GenerateSplitNFiles(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                case PhysicalLayoutScenario.NestedArchives:
                    GenerateNestedArchives(workspace, datasetRoot, options, manifest, cancellationToken);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options), options.Layout, "Unsupported physical layout scenario.");
            }

            workspace.ThrowIfCancellationRequested(cancellationToken);
            FinalizeManifestStatistics(datasetRoot, manifest, options.UseSparseFiles, cancellationToken);
            return manifest;
        }

        public static long PopulateProceduralIndexStreaming(
            ProjectIndex index,
            long assetCount,
            ulong seed,
            AssetTypeDistributionProfile distribution,
            CancellationToken cancellationToken = default,
            int drainBatchSize = DefaultStreamingIndexDrainBatch,
            int originGroupCount = 32)
        {
            ArgumentNullException.ThrowIfNull(index);
            ArgumentNullException.ThrowIfNull(distribution);
            if (assetCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(assetCount), "Asset count must be non-negative.");
            }

            if (drainBatchSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(drainBatchSize), "Drain batch size must be positive.");
            }

            int effectiveOrigins = Math.Max(1, originGroupCount);
            var origins = new AssetHandleOrigin[effectiveOrigins];
            for (int i = 0; i < effectiveOrigins; i++)
            {
                string fileName = string.Create(CultureInfo.InvariantCulture, $"procedural_{i:D3}.assets");
                string origPath = string.Create(CultureInfo.InvariantCulture, $"virtual/procedural/{fileName}");
                origins[i] = AssetHandleOrigin.Intern(
                    serializedFileName: fileName,
                    originalPath: origPath,
                    sourceHash: null,
                    unityVersion: "2022.3.20f1",
                    uniqueIdFileName: fileName);
            }

            var rng = new DeterministicPrng(seed);
            var arena = index.Arena;
            byte[] utf8NameBuffer = ArrayPool<byte>.Shared.Rent(128);
            long inserted = 0L;
            long pendingSinceDrain = 0L;

            try
            {
                for (long i = 0; i < assetCount; i++)
                {
                    if ((i & 0x3FFFL) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var kind = distribution.Sample(ref rng);
                    ClassIDType classId = kind.ToClassIdType();
                    int originIdx = (int)(i % effectiveOrigins);
                    long pathId = i + 1L;
                    long byteStart = (i & 0xFFFFL) * 256L;
                    long byteSize = 64L + (long)(rng.NextUInt64() & 0x3FFUL);
                    ReadOnlySpan<byte> nameBytes = FormatProceduralAssetNameUtf8(utf8NameBuffer, kind, pathId);

                    arena.AddCanonicalRecord(
                        origins[originIdx],
                        pathId,
                        classId,
                        byteStart,
                        byteSize,
                        nameBytes,
                        sourceFile: null);

                    inserted++;
                    pendingSinceDrain++;
                    if (pendingSinceDrain >= drainBatchSize)
                    {
                        index.DrainPendingIndices(drainBatchSize);
                        pendingSinceDrain = 0L;
                    }
                }

                while (index.DrainPendingIndices(drainBatchSize).Length > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return inserted;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(utf8NameBuffer);
            }
        }

        public static long WriteAllTwentyThreeAssetTypesFile(
            string filePath,
            int setsCount,
            ulong seed,
            string unityVersion = "2022.3.20f1",
            bool includeAssetBundleManifest = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            if (setsCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(setsCount), "setsCount must be positive.");
            }

            var distribution = AssetTypeDistributionProfile.CreateUniformAll23();
            int kindsPerSet = SyntheticAssetKinds.All.Count;
            long totalObjects = checked((long)setsCount * kindsPerSet);
            var descriptors = new List<SyntheticObjectDescriptor>(checked((int)totalObjects));

            long nextPathId = 1L;
            for (int s = 0; s < setsCount; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int goIndex = FindKindIndex(SyntheticAssetKind.GameObject);
                long ownerGoPathId = nextPathId + goIndex;

                for (int k = 0; k < kindsPerSet; k++)
                {
                    var kind = distribution.SampleCyclic(k);
                    long pathId = nextPathId++;
                    long owner = kind is SyntheticAssetKind.Transform
                        or SyntheticAssetKind.SkinnedMesh
                        or SyntheticAssetKind.Animator
                        or SyntheticAssetKind.ParticleSystem
                        or SyntheticAssetKind.MonoBehaviour
                        ? ownerGoPathId
                        : 0L;

                    string name = kind == SyntheticAssetKind.Live2D
                        ? $"SyntheticLive2D_{s:D3}"
                        : $"{kind}_{s:D3}_{pathId}";
                    string? container = kind == SyntheticAssetKind.Live2D
                        ? $"assets/live2d/synthetic_{s:D3}/model.moc3"
                        : $"assets/all23/{kind.ToString().ToLowerInvariant()}/{name.ToLowerInvariant()}";

                    descriptors.Add(new SyntheticObjectDescriptor(
                        PathId: pathId,
                        Kind: kind,
                        Name: name,
                        ContainerPath: container,
                        ExtraPayloadBytes: kind == SyntheticAssetKind.TextAsset ? 32 : (kind == SyntheticAssetKind.Live2D ? 32 : 0),
                        OwnerGameObjectPathId: owner,
                        ScriptPathId: kind is SyntheticAssetKind.MonoBehaviour or SyntheticAssetKind.ScriptableObject ? 50000L + s : 0L));
                }
            }

            return WriteCompleteAllTypesSerializedFileV22(
                filePath,
                descriptors,
                includeAssetBundleManifest,
                unityVersion,
                seed,
                cancellationToken);
        }

        private static long WriteCompleteAllTypesSerializedFileV22(
            string path,
            IReadOnlyList<SyntheticObjectDescriptor> objects,
            bool includeAssetBundleManifest,
            string unityVersion,
            ulong seed,
            CancellationToken cancellationToken)
        {
            const int headerSize = 48;
            const uint formatVersion = 22u;
            const int objectEntrySize = 24;

            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var types = new List<(int ClassId, byte ScriptTag)>();
            var typeIndexByKey = new Dictionary<(int ClassId, byte ScriptTag), int>();

            for (int i = 0; i < objects.Count; i++)
            {
                var key = (
                    (int)objects[i].Kind.ToClassIdType(),
                    objects[i].Kind == SyntheticAssetKind.MonoBehaviour ? (byte)1 : (objects[i].Kind == SyntheticAssetKind.ScriptableObject ? (byte)2 : (byte)0));
                if (!typeIndexByKey.ContainsKey(key))
                {
                    typeIndexByKey[key] = types.Count;
                    types.Add(key);
                }
            }

            int bundleTypeIdx = -1;
            if (includeAssetBundleManifest)
            {
                var bundleKey = ((int)ClassIDType.AssetBundle, (byte)0);
                if (!typeIndexByKey.TryGetValue(bundleKey, out bundleTypeIdx))
                {
                    bundleTypeIdx = types.Count;
                    typeIndexByKey[bundleKey] = bundleTypeIdx;
                    types.Add(bundleKey);
                }
            }

            int totalObjectCount = objects.Count + (includeAssetBundleManifest ? 1 : 0);
            byte[] versionBytes = Encoding.ASCII.GetBytes(unityVersion + "\0");
            using var metaPrefixMs = new MemoryStream();
            metaPrefixMs.Write(versionBytes);
            WriteInt32LE(metaPrefixMs, (int)BuildTarget.StandaloneWindows64);
            metaPrefixMs.WriteByte(0);
            WriteInt32LE(metaPrefixMs, types.Count);

            var hashRng = new DeterministicPrng(seed ^ 0xA11_23_2026UL);
            byte[] hash16 = new byte[16];
            for (int i = 0; i < types.Count; i++)
            {
                WriteInt32LE(metaPrefixMs, types[i].ClassId);
                metaPrefixMs.WriteByte(0);
                WriteInt16LE(metaPrefixMs, -1);
                if (types[i].ClassId == (int)ClassIDType.MonoBehaviour)
                {
                    hashRng.FillBytes(hash16);
                    metaPrefixMs.Write(hash16);
                }

                hashRng.FillBytes(hash16);
                metaPrefixMs.Write(hash16);
            }

            WriteInt32LE(metaPrefixMs, totalObjectCount);
            byte[] metaPrefix = metaPrefixMs.ToArray();
            long rawTableStart = headerSize + metaPrefix.Length;
            long tableStart = AlignUp(rawTableStart, 4);
            long tableBytesLen = (long)totalObjectCount * objectEntrySize;
            byte[] metaSuffix = new byte[9];
            long metadataEnd = tableStart + tableBytesLen + metaSuffix.Length;
            uint metadataSize = checked((uint)(metadataEnd - headerSize));
            long dataOffset = AlignUp(metadataEnd, 16);

            using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            fs.Write(new byte[headerSize]);
            fs.Write(metaPrefix);
            WriteZeros(fs, (int)(tableStart - fs.Position));
            fs.Position = tableStart + tableBytesLen;
            fs.Write(metaSuffix);
            WriteZeros(fs, (int)(dataOffset - fs.Position));

            var tableEntries = new (long PathId, long RelStart, uint Size, int TypeIdx)[totalObjectCount];
            var containerItems = new List<(long PathId, string Container)>();
            var rng = new DeterministicPrng(seed);
            fs.Position = dataOffset;

            for (int i = 0; i < objects.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var desc = objects[i];
                long relStart = fs.Position - dataOffset;
                WriteCompleteSyntheticObjectPayload(fs, desc, ref rng);
                uint byteSize = checked((uint)((fs.Position - dataOffset) - relStart));
                int pad = (int)((8L - ((fs.Position - dataOffset) & 7L)) & 7L);
                if (pad > 0)
                {
                    WriteZeros(fs, pad);
                }

                var key = (
                    (int)desc.Kind.ToClassIdType(),
                    desc.Kind == SyntheticAssetKind.MonoBehaviour ? (byte)1 : (desc.Kind == SyntheticAssetKind.ScriptableObject ? (byte)2 : (byte)0));
                tableEntries[i] = (desc.PathId, relStart, byteSize, typeIndexByKey[key]);
                if (includeAssetBundleManifest && !string.IsNullOrEmpty(desc.ContainerPath))
                {
                    containerItems.Add((desc.PathId, desc.ContainerPath));
                }
            }

            if (includeAssetBundleManifest)
            {
                long relStart = fs.Position - dataOffset;
                string bundleName = Path.GetFileNameWithoutExtension(fullPath);
                WriteAlignedUtf8StringLocal(fs, bundleName);
                WriteInt32LE(fs, containerItems.Count);
                for (int i = 0; i < containerItems.Count; i++)
                {
                    WritePPtrLocal(fs, 0, containerItems[i].PathId);
                }

                WriteInt32LE(fs, containerItems.Count);
                for (int i = 0; i < containerItems.Count; i++)
                {
                    WriteAlignedUtf8StringLocal(fs, containerItems[i].Container);
                    WriteInt32LE(fs, i);
                    WriteInt32LE(fs, 1);
                    WritePPtrLocal(fs, 0, containerItems[i].PathId);
                }

                WriteZeros(fs, 20);
                WriteUInt32LE(fs, 1u);
                WriteAlignedUtf8StringLocal(fs, bundleName);
                WriteZeros(fs, 20);
                uint byteSize = checked((uint)((fs.Position - dataOffset) - relStart));
                tableEntries[objects.Count] = (900_000_000_000_000_000L, relStart, byteSize, bundleTypeIdx);
            }

            long finalSize = fs.Position;
            fs.Position = tableStart;
            Span<byte> entryBuf = stackalloc byte[objectEntrySize];
            for (int i = 0; i < tableEntries.Length; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(entryBuf[0..8], tableEntries[i].PathId);
                BinaryPrimitives.WriteInt64LittleEndian(entryBuf[8..16], tableEntries[i].RelStart);
                BinaryPrimitives.WriteUInt32LittleEndian(entryBuf[16..20], tableEntries[i].Size);
                BinaryPrimitives.WriteInt32LittleEndian(entryBuf[20..24], tableEntries[i].TypeIdx);
                fs.Write(entryBuf);
            }

            Span<byte> header = stackalloc byte[headerSize];
            header.Clear();
            BinaryPrimitives.WriteUInt32BigEndian(header[8..12], formatVersion);
            BinaryPrimitives.WriteUInt32BigEndian(header[20..24], metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(header[24..32], finalSize);
            BinaryPrimitives.WriteInt64BigEndian(header[32..40], dataOffset);
            RandomAccess.Write(fs.SafeFileHandle, header, 0L);
            fs.Flush(flushToDisk: false);
            return finalSize;
        }

        private static void WriteCompleteSyntheticObjectPayload(Stream stream, SyntheticObjectDescriptor desc, ref DeterministicPrng rng)
        {
            switch (desc.Kind)
            {
                case SyntheticAssetKind.GameObject:
                    WriteInt32LE(stream, 0);
                    WriteInt32LE(stream, 0);
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteZeros(stream, 2);
                    stream.WriteByte(1);
                    AlignStream4Local(stream);
                    break;
                case SyntheticAssetKind.Transform:
                    WritePPtrLocal(stream, 0, desc.OwnerGameObjectPathId);
                    WriteSingleLE(stream, 0f);
                    WriteSingleLE(stream, 0f);
                    WriteSingleLE(stream, 0f);
                    WriteSingleLE(stream, 1f);
                    WriteSingleLE(stream, 0f);
                    WriteSingleLE(stream, 0f);
                    WriteSingleLE(stream, 0f);
                    WriteSingleLE(stream, 1f);
                    WriteSingleLE(stream, 1f);
                    WriteSingleLE(stream, 1f);
                    WriteInt32LE(stream, 0);
                    WritePPtrLocal(stream, 0, 0);
                    break;
                case SyntheticAssetKind.MonoBehaviour:
                    WritePPtrLocal(stream, 0, desc.OwnerGameObjectPathId != 0 ? desc.OwnerGameObjectPathId : 1L);
                    stream.WriteByte(1);
                    WriteZeros(stream, 3);
                    WritePPtrLocal(stream, 0, desc.ScriptPathId);
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    break;
                case SyntheticAssetKind.ScriptableObject:
                    WritePPtrLocal(stream, 0, 0L);
                    stream.WriteByte(1);
                    WriteZeros(stream, 3);
                    WritePPtrLocal(stream, 0, desc.ScriptPathId);
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    break;
                case SyntheticAssetKind.SkinnedMesh:
                case SyntheticAssetKind.ParticleSystem:
                    WritePPtrLocal(stream, 0, desc.OwnerGameObjectPathId);
                    break;
                case SyntheticAssetKind.Animator:
                    WritePPtrLocal(stream, 0, desc.OwnerGameObjectPathId);
                    stream.WriteByte(1);
                    WriteZeros(stream, 3);
                    WritePPtrLocal(stream, 0, 0);
                    WritePPtrLocal(stream, 0, 0);
                    WriteZeros(stream, 12);
                    stream.WriteByte(1);
                    WriteZeros(stream, 3);
                    break;
                case SyntheticAssetKind.Live2D:
                    WriteAlignedUtf8StringLocal(stream, desc.Name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase) ? desc.Name : desc.Name + ".moc3");
                    WriteInt32LE(stream, 96);
                    Span<byte> moc = stackalloc byte[96];
                    moc.Clear();
                    moc[0] = (byte)'M';
                    moc[1] = (byte)'O';
                    moc[2] = (byte)'C';
                    moc[3] = (byte)'3';
                    moc[4] = 4;
                    moc[5] = 0;
                    rng.FillBytes(moc[8..]);
                    stream.Write(moc);
                    break;
                case SyntheticAssetKind.TextAsset:
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteInt32LE(stream, 32);
                    Span<byte> txt = stackalloc byte[32];
                    rng.FillBytes(txt);
                    stream.Write(txt);
                    break;
                case SyntheticAssetKind.Texture2D:
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteInt32LE(stream, 4);
                    WriteZeros(stream, 4);
                    WriteInt32LE(stream, 4);
                    WriteInt32LE(stream, 4);
                    WriteInt32LE(stream, 64);
                    WriteInt32LE(stream, 0);
                    WriteInt32LE(stream, 4);
                    WriteInt32LE(stream, 1);
                    WriteZeros(stream, 16);
                    WriteInt32LE(stream, 1);
                    WriteInt32LE(stream, 2);
                    WriteInt32LE(stream, 1);
                    WriteInt32LE(stream, 1);
                    WriteZeros(stream, 20);
                    WriteInt32LE(stream, 1);
                    WriteInt32LE(stream, 0);
                    WriteInt32LE(stream, 64);
                    Span<byte> pixels = stackalloc byte[64];
                    rng.FillBytes(pixels);
                    stream.Write(pixels);
                    break;
                case SyntheticAssetKind.AudioClip:
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteInt32LE(stream, 0);
                    WriteInt32LE(stream, 2);
                    WriteInt32LE(stream, 44100);
                    WriteInt32LE(stream, 16);
                    WriteSingleLE(stream, 1.0f);
                    WriteZeros(stream, 8);
                    stream.WriteByte(1);
                    WriteZeros(stream, 3);
                    WriteAlignedUtf8StringLocal(stream, string.Empty);
                    WriteZeros(stream, 20);
                    break;
                case SyntheticAssetKind.VideoClip:
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteAlignedUtf8StringLocal(stream, string.Empty);
                    WriteUInt32LE(stream, 16u);
                    WriteUInt32LE(stream, 16u);
                    WriteUInt32LE(stream, 16u);
                    WriteUInt32LE(stream, 16u);
                    WriteUInt32LE(stream, 1u);
                    WriteUInt32LE(stream, 1u);
                    WriteDoubleLELocal(stream, 30.0);
                    WriteUInt64LELocal(stream, 1UL);
                    WriteZeros(stream, 20);
                    WriteAlignedUtf8StringLocal(stream, string.Empty);
                    WriteZeros(stream, 16);
                    stream.WriteByte(0);
                    stream.WriteByte(1);
                    WriteZeros(stream, 2);
                    break;
                case SyntheticAssetKind.Shader:
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteZeros(stream, 16);
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteZeros(stream, 56);
                    break;
                default:
                    WriteAlignedUtf8StringLocal(stream, desc.Name);
                    WriteZeros(stream, 2048);
                    break;
            }
        }

        private static void WriteAlignedUtf8StringLocal(Stream stream, string value)
        {
            byte[] bytes = Utf8NoBom.GetBytes(value ?? string.Empty);
            WriteInt32LE(stream, bytes.Length);
            if (bytes.Length > 0)
            {
                stream.Write(bytes);
            }

            int pad = (4 - (bytes.Length & 3)) & 3;
            if (pad > 0)
            {
                WriteZeros(stream, pad);
            }
        }

        private static void WritePPtrLocal(Stream stream, int fileId, long pathId)
        {
            WriteInt32LE(stream, fileId);
            WriteInt64LELocal(stream, pathId);
        }

        private static void WriteInt16LE(Stream stream, short value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteInt32LE(Stream stream, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt32LE(Stream stream, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteInt64LELocal(Stream stream, long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt64LELocal(Stream stream, ulong value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteSingleLE(Stream stream, float value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteDoubleLELocal(Stream stream, double value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteZeros(Stream stream, int count)
        {
            if (count <= 0)
            {
                return;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                Array.Clear(buffer, 0, count);
                stream.Write(buffer, 0, count);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void AlignStream4Local(Stream stream)
        {
            int pad = (int)((4L - (stream.Position & 3L)) & 3L);
            if (pad > 0)
            {
                WriteZeros(stream, pad);
            }
        }

        public static byte[] BuildDeterministicProbeBlock(ulong seed, int length)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "Probe length must be non-negative.");
            }

            byte[] buffer = GC.AllocateUninitializedArray<byte>(length);
            var rng = new DeterministicPrng(seed);
            rng.FillBytes(buffer);
            return buffer;
        }

        public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(data, digest);
            return Convert.ToHexString(digest);
        }

        public static long[] SelectProbeOffsets(long logicalSizeBytes, int probeBlockBytes)
        {
            if (logicalSizeBytes <= probeBlockBytes)
            {
                return new[] { 0L };
            }

            var offsets = new SortedSet<long>
            {
                0L,
                logicalSizeBytes - probeBlockBytes
            };

            if (logicalSizeBytes >= FiveGiBProbeOffset + probeBlockBytes)
            {
                offsets.Add(FiveGiBProbeOffset);
            }
            else if (logicalSizeBytes >= 3L * probeBlockBytes)
            {
                offsets.Add(AlignDownTo4K(logicalSizeBytes / 2L));
            }

            if (logicalSizeBytes >= FiveHundredGiBProbeOffset + probeBlockBytes)
            {
                offsets.Add(FiveHundredGiBProbeOffset);
            }

            var result = new long[offsets.Count];
            offsets.CopyTo(result);
            return result;
        }

        private static void GenerateFewFilesManyObjects(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int fileCount = Math.Clamp(options.FileCountHint > 0 ? options.FileCountHint : 2, 1, 8);
            if (options.AssetCount == 0)
            {
                fileCount = 1;
            }

            long basePerFile = options.AssetCount / fileCount;
            long remainder = options.AssetCount % fileCount;
            long nextPathId = 1L;
            var kindLookup = BuildKindOrderArray(options.Distribution);

            for (int f = 0; f < fileCount; f++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                long count = basePerFile + (f < remainder ? 1L : 0L);
                string fileName = string.Create(CultureInfo.InvariantCulture, $"pack_{f:D2}.assets");
                string path = Path.Combine(datasetRoot, fileName);
                long startPathId = nextPathId;
                ulong fileSeed = options.Seed ^ ((ulong)(f + 1) * 0x9E3779B97F4A7C15UL);
                int fileIndex = f;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    path,
                    count,
                    i => DescribeFastStreamingObject(startPathId + i, fileIndex, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: fileSeed,
                    cancellationToken: ct);

                nextPathId += count;
                manifest.GeneratedFiles.Add(path);
                manifest.PrimaryAssetsPath ??= path;
            }

            manifest.AssetCount = options.AssetCount;
        }

        private static void GenerateManyFilesFewObjects(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            long targetAssets = Math.Max(1L, options.AssetCount);
            int objectsPerFile = Math.Clamp(options.FileCountHint > 0 ? (int)Math.Max(2L, targetAssets / Math.Max(1, options.FileCountHint)) : 4, 2, 10);
            int fileCount = options.FileCountHint > 0
                ? (int)Math.Min(targetAssets, Math.Max(1, options.FileCountHint))
                : (int)Math.Max(1L, (targetAssets + objectsPerFile - 1L) / objectsPerFile);

            long baseCount = targetAssets / fileCount;
            long remainder = targetAssets % fileCount;
            long nextPathId = 1L;
            var kindLookup = BuildKindOrderArray(options.Distribution);

            for (int f = 0; f < fileCount; f++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                long count = baseCount + (f < remainder ? 1L : 0L);
                string fileName = string.Create(CultureInfo.InvariantCulture, $"shard_{f:D5}.assets");
                string path = Path.Combine(datasetRoot, fileName);
                long startPathId = nextPathId;
                int fileIndex = f;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    path,
                    count,
                    i => DescribeFastStreamingObject(startPathId + i, fileIndex, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed ^ (ulong)(f + 1),
                    cancellationToken: ct);

                nextPathId += count;
                manifest.GeneratedFiles.Add(path);
                manifest.PrimaryAssetsPath ??= path;
            }

            manifest.AssetCount = targetAssets;
        }

        private static void GenerateThousandsOfSmallBundles(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int bundleCount = options.FileCountHint > 0 ? options.FileCountHint : 1_000;
            long totalAssets = Math.Max(bundleCount, options.AssetCount);
            long baseObjects = totalAssets / bundleCount;
            long remainder = totalAssets % bundleCount;
            var compression = options.BundleCompression == UnityFsCompressionMode.None
                ? UnityFsCompressionMode.Lz4
                : options.BundleCompression;

            string scratchDir = workspace.CreateSubdirectory("scratch-bundles");
            long createdAssets = 0L;

            try
            {
                for (int b = 0; b < bundleCount; b++)
                {
                    workspace.ThrowIfCancellationRequested(ct);
                    long objCount = baseObjects + (b < remainder ? 1L : 0L);
                    string cabName = string.Create(CultureInfo.InvariantCulture, $"CAB-small{b:D6}");
                    string srcAssetsPath = Path.Combine(scratchDir, cabName);
                    int bundleIndex = b;

                    StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                        srcAssetsPath,
                        objCount,
                        i => new SyntheticObjectDescriptor(
                            PathId: i + 1L,
                            Kind: SyntheticAssetKind.TextAsset,
                            Name: string.Create(CultureInfo.InvariantCulture, $"B{bundleIndex:D5}_T{i:D3}"),
                            ExtraPayloadBytes: 16),
                        includeAssetBundleManifest: false,
                        unityVersion: options.UnityVersion,
                        seed: options.Seed ^ (ulong)(b + 1),
                        cancellationToken: ct);

                    string bundlePath = Path.Combine(datasetRoot, string.Create(CultureInfo.InvariantCulture, $"bundle_{b:D5}.bundle"));
                    StreamingSyntheticUnityWriter.WriteUnityFsBundleStreaming(
                        bundlePath,
                        new[] { (cabName, srcAssetsPath, 4u) },
                        compression: compression,
                        blockSizeBytes: 64 * 1024,
                        unityVersion: options.UnityVersion,
                        cancellationToken: ct);

                    TryDeleteFile(srcAssetsPath);
                    manifest.GeneratedFiles.Add(bundlePath);
                    manifest.BundlePaths.Add(bundlePath);
                    manifest.PrimaryAssetsPath ??= bundlePath;
                    createdAssets += objCount;
                }
            }
            finally
            {
                TryDeleteDirectory(scratchDir);
            }

            manifest.AssetCount = createdAssets;
        }

        private static void GenerateGiantIndividualBundles(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int bundleCount = Math.Clamp(options.FileCountHint > 0 ? options.FileCountHint : 1, 1, 2);
            long perBundleLogicalTarget = Math.Max(1024L * 1024L, options.LogicalSizeBytes / bundleCount);
            long totalAssets = Math.Max(bundleCount, options.AssetCount);
            long assetsPerBundle = totalAssets / bundleCount;
            long remainder = totalAssets % bundleCount;
            bool isSparse = options.UseSparseFiles || options.ExecutionKind == BenchmarkExecutionKind.SparseFiles;

            string scratchDir = workspace.CreateSubdirectory("scratch-giant");
            var kindLookup = BuildKindOrderArray(options.Distribution);

            try
            {
                for (int b = 0; b < bundleCount; b++)
                {
                    workspace.ThrowIfCancellationRequested(ct);
                    long objCount = assetsPerBundle + (b < remainder ? 1L : 0L);
                    string cabName = string.Create(CultureInfo.InvariantCulture, $"CAB-giant{b:D4}");
                    string srcAssetsPath = Path.Combine(scratchDir, cabName);
                    int bundleIndex = b;

                    StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                        srcAssetsPath,
                        objCount,
                        i => DescribeFastStreamingObject(i + 1L, bundleIndex, i, kindLookup),
                        includeAssetBundleManifest: false,
                        unityVersion: options.UnityVersion,
                        seed: options.Seed ^ ((ulong)(b + 1) * 0xBF58476D1CE4E5B9UL),
                        cancellationToken: ct);

                    long serializedLen = new FileInfo(srcAssetsPath).Length;
                    string bundlePath = Path.Combine(datasetRoot, string.Create(CultureInfo.InvariantCulture, $"giant_{b:D2}.bundle"));

                    if (isSparse)
                    {
                        const long headerReserve = 64L * 1024L;
                        long tailEntrySize = Math.Max(DefaultProbeBlockBytes, perBundleLogicalTarget - serializedLen - headerReserve);
                        string tailEntryName = string.Create(CultureInfo.InvariantCulture, $"giant_payload_{b:D2}.bin");

                        var descriptors = new[]
                        {
                            new BundleEntryDescriptor(cabName, srcAssetsPath, serializedLen, Flags: 4u),
                            new BundleEntryDescriptor(tailEntryName, SourceFilePath: null, tailEntrySize, Flags: 0u)
                        };

                        long actualBundleLength = StreamingSyntheticUnityWriter.WriteUnityFsBundleStreaming(
                            bundlePath,
                            descriptors,
                            compression: UnityFsCompressionMode.None,
                            blockSizeBytes: GiantUncompressedBlockBytes,
                            useSparseFile: true,
                            targetLogicalTotalSizeBytes: perBundleLogicalTarget,
                            unityVersion: options.UnityVersion,
                            cancellationToken: ct);

                        StampAndRecordSparseBundleProbes(
                            bundlePath,
                            datasetRoot,
                            tailEntryName,
                            serializedLen,
                            tailEntrySize,
                            options.Seed ^ ((ulong)(b + 1) * 0x94D049BB133111EBUL),
                            manifest,
                            ct);

                        manifest.LogicalSizeBytes = Math.Max(manifest.LogicalSizeBytes, actualBundleLength);
                    }
                    else
                    {
                        long payloadLen = Math.Max(0L, perBundleLogicalTarget - serializedLen);
                        string payloadPath = Path.Combine(scratchDir, string.Create(CultureInfo.InvariantCulture, $"payload_{b:D2}.bin"));
                        WriteDeterministicMaterializedFile(payloadPath, payloadLen, options.Seed ^ (ulong)(b + 7), ct);

                        var descriptors = new[]
                        {
                            new BundleEntryDescriptor(cabName, srcAssetsPath, serializedLen, Flags: 4u),
                            new BundleEntryDescriptor(string.Create(CultureInfo.InvariantCulture, $"payload_{b:D2}.bin"), payloadPath, payloadLen, Flags: 0u)
                        };

                        StreamingSyntheticUnityWriter.WriteUnityFsBundleStreaming(
                            bundlePath,
                            descriptors,
                            compression: options.BundleCompression,
                            blockSizeBytes: MaterializedChunkBytes,
                            useSparseFile: false,
                            targetLogicalTotalSizeBytes: 0L,
                            unityVersion: options.UnityVersion,
                            cancellationToken: ct);

                        TryDeleteFile(payloadPath);
                    }

                    TryDeleteFile(srcAssetsPath);
                    manifest.GeneratedFiles.Add(bundlePath);
                    manifest.BundlePaths.Add(bundlePath);
                    manifest.PrimaryAssetsPath ??= bundlePath;
                }
            }
            finally
            {
                TryDeleteDirectory(scratchDir);
            }

            manifest.AssetCount = totalAssets;
        }

        private static void GenerateDeeplyNestedDirectories(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int depth = Math.Clamp(options.NestingDepth > 0 ? options.NestingDepth : 16, 2, MaxSmallPathSegmentCount);
            string current = datasetRoot;
            int fileCount = Math.Max(1, Math.Min(4, options.FileCountHint > 0 ? options.FileCountHint : 2));
            long assetsPerFile = Math.Max(1L, options.AssetCount / fileCount);
            long remainder = Math.Max(0L, options.AssetCount - (assetsPerFile * fileCount));
            var kindLookup = BuildKindOrderArray(options.Distribution);

            int actualDepth = 0;
            for (int d = 0; d < depth; d++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                string next = Path.Combine(current, string.Create(CultureInfo.InvariantCulture, $"d{d}"));
                if (OperatingSystem.IsWindows() && next.Length > 210)
                {
                    break;
                }

                current = next;
                Directory.CreateDirectory(current);
                actualDepth++;
            }

            string deepestDir = current;
            for (int f = 0; f < fileCount; f++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                long count = assetsPerFile + (f < remainder ? 1L : 0L);
                string path = Path.Combine(deepestDir, string.Create(CultureInfo.InvariantCulture, $"n{f}.assets"));
                int fileIndex = f;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    path,
                    count,
                    i => DescribeFastStreamingObject(i + 1L + (fileIndex * 100_000L), fileIndex, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed ^ (ulong)(f + 1),
                    cancellationToken: ct);

                manifest.GeneratedFiles.Add(path);
                manifest.PrimaryAssetsPath ??= path;
            }

            manifest.AssetCount = Math.Max(fileCount, options.AssetCount);
            manifest.NestedArchiveDepth = actualDepth;
        }

        private static void GenerateRepeatedFileNames(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int folderCount = Math.Max(2, options.FileCountHint > 0 ? options.FileCountHint : 6);
            long totalAssets = Math.Max(folderCount, options.AssetCount);
            long baseCount = totalAssets / folderCount;
            long remainder = totalAssets % folderCount;
            var kindLookup = BuildKindOrderArray(options.Distribution);

            for (int g = 0; g < folderCount; g++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                string groupDir = Path.Combine(datasetRoot, string.Create(CultureInfo.InvariantCulture, $"group_{g:D3}"));
                Directory.CreateDirectory(groupDir);
                string path = Path.Combine(groupDir, DefaultRepeatedFileName);
                long count = baseCount + (g < remainder ? 1L : 0L);
                int groupIndex = g;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    path,
                    count,
                    i => DescribeFastStreamingObject(i + 1L + (groupIndex * 100_000L), groupIndex, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed ^ ((ulong)(g + 1) * 0x1337UL),
                    cancellationToken: ct);

                manifest.GeneratedFiles.Add(path);
                manifest.PrimaryAssetsPath ??= path;
            }

            manifest.AssetCount = totalAssets;
            manifest.RepeatedFileName = DefaultRepeatedFileName;
        }

        private static void GenerateRepeatedContainers(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int fileCount = Math.Max(1, Math.Min(4, options.FileCountHint > 0 ? options.FileCountHint : 2));
            long totalAssets = Math.Max(fileCount * 2L, options.AssetCount);
            long baseCount = totalAssets / fileCount;
            long remainder = totalAssets % fileCount;

            for (int f = 0; f < fileCount; f++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                long count = baseCount + (f < remainder ? 1L : 0L);
                string path = Path.Combine(datasetRoot, string.Create(CultureInfo.InvariantCulture, $"container_pack_{f:D2}.assets"));
                int fileIndex = f;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    path,
                    count,
                    i => new SyntheticObjectDescriptor(
                        PathId: i + 1L,
                        Kind: SyntheticAssetKind.TextAsset,
                        Name: string.Create(CultureInfo.InvariantCulture, $"SharedItem_{fileIndex:D2}_{i:D5}"),
                        ContainerPath: DefaultRepeatedContainerPath,
                        ExtraPayloadBytes: 16),
                    includeAssetBundleManifest: true,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed ^ (ulong)(f + 1),
                    cancellationToken: ct);

                manifest.GeneratedFiles.Add(path);
                manifest.PrimaryAssetsPath ??= path;
            }

            manifest.AssetCount = totalAssets;
            manifest.RepeatedContainerPath = DefaultRepeatedContainerPath;
        }

        private static void GenerateDuplicateCabs(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int bundleCount = Math.Max(2, options.FileCountHint > 0 ? options.FileCountHint : 4);
            long totalAssets = Math.Max(bundleCount, options.AssetCount);
            long baseCount = totalAssets / bundleCount;
            long remainder = totalAssets % bundleCount;
            string scratchDir = workspace.CreateSubdirectory("scratch-dupcab");

            try
            {
                for (int b = 0; b < bundleCount; b++)
                {
                    workspace.ThrowIfCancellationRequested(ct);
                    long count = baseCount + (b < remainder ? 1L : 0L);
                    string srcPath = Path.Combine(scratchDir, string.Create(CultureInfo.InvariantCulture, $"src_{b:D3}.assets"));
                    int bundleIndex = b;

                    StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                        srcPath,
                        count,
                        i => new SyntheticObjectDescriptor(
                            PathId: i + 1L,
                            Kind: SyntheticAssetKind.TextAsset,
                            Name: string.Create(CultureInfo.InvariantCulture, $"DupCabObj_{bundleIndex:D2}_{i:D4}"),
                            ExtraPayloadBytes: 16),
                        includeAssetBundleManifest: false,
                        unityVersion: options.UnityVersion,
                        seed: options.Seed ^ (ulong)(b + 1),
                        cancellationToken: ct);

                    string bundlePath = Path.Combine(datasetRoot, string.Create(CultureInfo.InvariantCulture, $"dupcab_{b:D2}.bundle"));
                    StreamingSyntheticUnityWriter.WriteUnityFsBundleStreaming(
                        bundlePath,
                        new[] { (DefaultDuplicateCabName, srcPath, 4u) },
                        compression: options.BundleCompression,
                        blockSizeBytes: 64 * 1024,
                        unityVersion: options.UnityVersion,
                        cancellationToken: ct);

                    TryDeleteFile(srcPath);
                    manifest.GeneratedFiles.Add(bundlePath);
                    manifest.BundlePaths.Add(bundlePath);
                    manifest.PrimaryAssetsPath ??= bundlePath;
                }
            }
            finally
            {
                TryDeleteDirectory(scratchDir);
            }

            manifest.AssetCount = totalAssets;
            manifest.DuplicateCabName = DefaultDuplicateCabName;
        }

        private static void GenerateMultiFolderDistributed(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int fileCount = Math.Max(4, options.FileCountHint > 0 ? options.FileCountHint : 12);
            int regions = Math.Max(2, (int)Math.Ceiling(Math.Sqrt(fileCount)));
            long totalAssets = Math.Max(fileCount, options.AssetCount);
            long baseCount = totalAssets / fileCount;
            long remainder = totalAssets % fileCount;
            var kindLookup = BuildKindOrderArray(options.Distribution);

            for (int f = 0; f < fileCount; f++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                int region = f % regions;
                int pack = f / regions;
                string subDir = Path.Combine(
                    datasetRoot,
                    string.Create(CultureInfo.InvariantCulture, $"region_{region:D2}"),
                    string.Create(CultureInfo.InvariantCulture, $"pack_{pack:D2}"));
                Directory.CreateDirectory(subDir);

                long count = baseCount + (f < remainder ? 1L : 0L);
                string path = Path.Combine(subDir, string.Create(CultureInfo.InvariantCulture, $"data_{f:D3}.assets"));
                int fileIndex = f;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    path,
                    count,
                    i => DescribeFastStreamingObject(i + 1L, fileIndex, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed ^ (ulong)(f + 1),
                    cancellationToken: ct);

                manifest.GeneratedFiles.Add(path);
                manifest.PrimaryAssetsPath ??= path;
            }

            manifest.AssetCount = totalAssets;
        }

        private static void GenerateSharedExternalFiles(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int consumerCount = Math.Max(2, options.FileCountHint > 0 ? options.FileCountHint - 1 : 3);
            long sharedObjectCount = Math.Max(4L, options.AssetCount / (consumerCount + 1L));
            long remainingAssets = Math.Max(consumerCount, options.AssetCount - sharedObjectCount);
            long basePerConsumer = remainingAssets / consumerCount;
            long remainder = remainingAssets % consumerCount;

            string basePath = Path.Combine(datasetRoot, DefaultExternalBaseFileName);
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                basePath,
                sharedObjectCount,
                i => new SyntheticObjectDescriptor(
                    PathId: i + 1L,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"SharedShader_{i:D5}")),
                includeAssetBundleManifest: false,
                unityVersion: options.UnityVersion,
                seed: options.Seed,
                cancellationToken: ct);

            manifest.GeneratedFiles.Add(basePath);
            manifest.PrimaryAssetsPath = basePath;
            manifest.ExternalBaseFileName = DefaultExternalBaseFileName;

            var externals = new[] { DefaultExternalBaseFileName };
            for (int c = 0; c < consumerCount; c++)
            {
                workspace.ThrowIfCancellationRequested(ct);
                long count = basePerConsumer + (c < remainder ? 1L : 0L);
                string consumerPath = Path.Combine(datasetRoot, string.Create(CultureInfo.InvariantCulture, $"consumer_{c:D2}.assets"));
                int consumerIndex = c;
                long sharedMod = sharedObjectCount;

                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    consumerPath,
                    count,
                    i =>
                    {
                        long targetId = (i % sharedMod) + 1L;
                        return new SyntheticObjectDescriptor(
                            PathId: 100_000L + (consumerIndex * 10_000L) + i + 1L,
                            Kind: SyntheticAssetKind.Shader,
                            Name: string.Create(CultureInfo.InvariantCulture, $"ConsumerShader_{consumerIndex:D2}_{i:D5}"),
                            ExternalRefs: new[] { (1, targetId) });
                    },
                    externalPaths: externals,
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed ^ (ulong)(c + 11),
                    cancellationToken: ct);

                manifest.GeneratedFiles.Add(consumerPath);
            }

            manifest.AssetCount = sharedObjectCount + remainingAssets;
        }

        private static void GenerateResSAndResourceFiles(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            const string resSFileName = "synthetic_stream.resS";
            const string resourceFileName = "synthetic_media.resource";

            bool isSparse = options.UseSparseFiles || options.ExecutionKind == BenchmarkExecutionKind.SparseFiles;
            long logicalLength = Math.Max(DefaultProbeBlockBytes * 4L, options.LogicalSizeBytes);
            string resSPath = Path.Combine(datasetRoot, resSFileName);
            string resourcePath = Path.Combine(datasetRoot, resourceFileName);

            long[] probeOffsets = isSparse
                ? SelectProbeOffsets(logicalLength, DefaultProbeBlockBytes)
                : BuildMaterializedProbeOffsets(logicalLength, DefaultProbeBlockBytes);

            WriteStreamResourceFile(
                resSPath,
                logicalLength,
                isSparse,
                probeOffsets,
                options.Seed ^ 0x5245_5353_0000_0001UL,
                ct);

            WriteStreamResourceFile(
                resourcePath,
                logicalLength,
                isSparse,
                probeOffsets,
                options.Seed ^ 0x5245_534F_5552_4345UL,
                ct);

            var descriptors = new List<SyntheticObjectDescriptor>(probeOffsets.Length * 3);
            long pathId = 1L;
            for (int i = 0; i < probeOffsets.Length; i++)
            {
                long offset = probeOffsets[i];
                ulong texSeed = (options.Seed ^ 0x5245_5353_0000_0001UL) ^ (ulong)(i + 1) * 0x9E3779B97F4A7C15UL;
                byte[] texBlock = BuildDeterministicProbeBlock(texSeed, DefaultProbeBlockBytes);
                long texPathId = pathId++;
                descriptors.Add(new SyntheticObjectDescriptor(
                    PathId: texPathId,
                    Kind: SyntheticAssetKind.Texture2D,
                    Name: string.Create(CultureInfo.InvariantCulture, $"StreamTex_{i}_{offset}"),
                    ResourceSource: resSFileName,
                    ResourceOffset: offset,
                    ResourceSize: DefaultProbeBlockBytes));
                manifest.ResourceProbes.Add(new ResourceProbeLocation(
                    resSFileName,
                    resSPath,
                    offset,
                    DefaultProbeBlockBytes,
                    texSeed,
                    ComputeSha256Hex(texBlock),
                    texPathId,
                    SyntheticAssetKind.Texture2D));

                ulong resSeed = (options.Seed ^ 0x5245_534F_5552_4345UL) ^ (ulong)(i + 1) * 0x9E3779B97F4A7C15UL;
                byte[] resBlock = BuildDeterministicProbeBlock(resSeed, DefaultProbeBlockBytes);
                long audioPathId = pathId++;
                descriptors.Add(new SyntheticObjectDescriptor(
                    PathId: audioPathId,
                    Kind: SyntheticAssetKind.AudioClip,
                    Name: string.Create(CultureInfo.InvariantCulture, $"StreamAudio_{i}_{offset}"),
                    ResourceSource: resourceFileName,
                    ResourceOffset: offset,
                    ResourceSize: DefaultProbeBlockBytes));
                manifest.ResourceProbes.Add(new ResourceProbeLocation(
                    resourceFileName,
                    resourcePath,
                    offset,
                    DefaultProbeBlockBytes,
                    resSeed,
                    ComputeSha256Hex(resBlock),
                    audioPathId,
                    SyntheticAssetKind.AudioClip));

                long videoPathId = pathId++;
                descriptors.Add(new SyntheticObjectDescriptor(
                    PathId: videoPathId,
                    Kind: SyntheticAssetKind.VideoClip,
                    Name: string.Create(CultureInfo.InvariantCulture, $"StreamVideo_{i}_{offset}"),
                    ResourceSource: resourceFileName,
                    ResourceOffset: offset,
                    ResourceSize: DefaultProbeBlockBytes));
                manifest.ResourceProbes.Add(new ResourceProbeLocation(
                    resourceFileName,
                    resourcePath,
                    offset,
                    DefaultProbeBlockBytes,
                    resSeed,
                    ComputeSha256Hex(resBlock),
                    videoPathId,
                    SyntheticAssetKind.VideoClip));
            }

            long extraTextCount = Math.Max(0L, options.AssetCount - descriptors.Count);
            long baseTotal = descriptors.Count;
            string assetsPath = Path.Combine(datasetRoot, "streaming_assets.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                assetsPath,
                baseTotal + extraTextCount,
                idx =>
                {
                    if (idx < baseTotal)
                    {
                        return descriptors[(int)idx];
                    }

                    long extraId = baseTotal + idx + 1L;
                    return new SyntheticObjectDescriptor(
                        PathId: extraId,
                        Kind: SyntheticAssetKind.TextAsset,
                        Name: string.Create(CultureInfo.InvariantCulture, $"Meta_{idx}"),
                        ExtraPayloadBytes: 16);
                },
                includeAssetBundleManifest: false,
                unityVersion: options.UnityVersion,
                seed: options.Seed,
                cancellationToken: ct);

            manifest.GeneratedFiles.Add(assetsPath);
            manifest.GeneratedFiles.Add(resSPath);
            manifest.GeneratedFiles.Add(resourcePath);
            manifest.PrimaryAssetsPath = assetsPath;
            manifest.AssetCount = baseTotal + extraTextCount;
        }

        private static void GenerateSplitNFiles(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            int partCount = Math.Max(2, options.SplitPartCount);
            long objCount = Math.Max(4L, options.AssetCount);
            string scratchDir = workspace.CreateSubdirectory("scratch-split");
            string sourcePath = Path.Combine(scratchDir, "split_source.assets");
            var kindLookup = BuildKindOrderArray(options.Distribution);

            try
            {
                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    sourcePath,
                    objCount,
                    i => DescribeFastStreamingObject(i + 1L, 0, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed,
                    cancellationToken: ct);

                string splitBase = Path.Combine(datasetRoot, "level0.assets");
                var parts = StreamingSyntheticUnityWriter.WriteSplitNFiles(sourcePath, splitBase, partCount, ct);
                foreach (string part in parts)
                {
                    manifest.GeneratedFiles.Add(part);
                    manifest.SplitPartPaths.Add(part);
                }

                manifest.PrimaryAssetsPath = parts[0];
            }
            finally
            {
                TryDeleteDirectory(scratchDir);
            }

            manifest.AssetCount = objCount;
        }

        private static void GenerateNestedArchives(
            ScopedBenchmarkWorkspace workspace,
            string datasetRoot,
            LargeScaleDatasetOptions options,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            string scratchDir = workspace.CreateSubdirectory("scratch-nested");
            long objCount = Math.Max(4L, options.AssetCount);
            var kindLookup = BuildKindOrderArray(options.Distribution);

            try
            {
                string innerAssetsPath = Path.Combine(scratchDir, "CAB-nestedinner001");
                StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                    innerAssetsPath,
                    objCount,
                    i => DescribeFastStreamingObject(i + 1L, 0, i, kindLookup),
                    includeAssetBundleManifest: false,
                    unityVersion: options.UnityVersion,
                    seed: options.Seed,
                    cancellationToken: ct);

                string bundlePath = Path.Combine(scratchDir, "inner_layer.bundle");
                StreamingSyntheticUnityWriter.WriteUnityFsBundleStreaming(
                    bundlePath,
                    new[] { ("CAB-nestedinner001", innerAssetsPath, 4u) },
                    compression: options.BundleCompression == UnityFsCompressionMode.None
                        ? UnityFsCompressionMode.Lz4
                        : options.BundleCompression,
                    blockSizeBytes: 64 * 1024,
                    unityVersion: options.UnityVersion,
                    cancellationToken: ct);

                string webPath = Path.Combine(scratchDir, "middle_layer.unity3d");
                StreamingSyntheticUnityWriter.WriteWebFile(
                    webPath,
                    new[] { ("inner_layer.bundle", bundlePath) },
                    ct);

                string zipPath = Path.Combine(datasetRoot, "outer_nested.zip");
                StreamingSyntheticUnityWriter.WriteStoredZipFile(
                    zipPath,
                    new[] { ("middle_layer.unity3d", webPath) },
                    ct);

                manifest.GeneratedFiles.Add(zipPath);
                manifest.PrimaryAssetsPath = zipPath;
                manifest.NestedArchiveDepth = 3;
                manifest.AssetCount = objCount;
            }
            finally
            {
                TryDeleteDirectory(scratchDir);
            }
        }

        private static void WriteStreamResourceFile(
            string path,
            long logicalLength,
            bool isSparse,
            long[] probeOffsets,
            ulong baseSeed,
            CancellationToken ct)
        {
            if (isSparse)
            {
                byte[] headerBlock = BuildDeterministicProbeBlock(baseSeed ^ 0x9E3779B97F4A7C15UL, DefaultProbeBlockBytes);
                long tailOffset = probeOffsets[^1];
                byte[] tailBlock = BuildDeterministicProbeBlock(
                    baseSeed ^ ((ulong)probeOffsets.Length * 0x9E3779B97F4A7C15UL),
                    DefaultProbeBlockBytes);

                SparseFileSupport.CreateSparseFile(path, logicalLength, headerBlock, tailOffset, tailBlock);

                if (probeOffsets.Length > 2)
                {
                    using var fs = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 4096,
                        FileOptions.RandomAccess);

                    for (int i = 1; i < probeOffsets.Length - 1; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        byte[] midBlock = BuildDeterministicProbeBlock(
                            baseSeed ^ ((ulong)(i + 1) * 0x9E3779B97F4A7C15UL),
                            DefaultProbeBlockBytes);
                        RandomAccess.Write(fs.SafeFileHandle, midBlock, probeOffsets[i]);
                    }

                    fs.Flush(flushToDisk: false);
                }

                return;
            }

            WriteDeterministicMaterializedFile(path, logicalLength, baseSeed, ct);
            using (var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.RandomAccess))
            {
                for (int i = 0; i < probeOffsets.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] block = BuildDeterministicProbeBlock(
                        baseSeed ^ ((ulong)(i + 1) * 0x9E3779B97F4A7C15UL),
                        DefaultProbeBlockBytes);
                    RandomAccess.Write(fs.SafeFileHandle, block, probeOffsets[i]);
                }

                fs.Flush(flushToDisk: false);
            }
        }

        private static void WriteDeterministicMaterializedFile(string path, long length, ulong seed, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(MaterializedChunkBytes);
            var rng = new DeterministicPrng(seed);
            try
            {
                using var fs = new FileStream(
                    path,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: MaterializedChunkBytes,
                    FileOptions.SequentialScan);

                long remaining = length;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int chunk = (int)Math.Min(remaining, MaterializedChunkBytes);
                    var span = buffer.AsSpan(0, chunk);
                    rng.FillBytes(span);
                    fs.Write(span);
                    remaining -= chunk;
                }

                fs.Flush(flushToDisk: false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void StampAndRecordSparseBundleProbes(
            string bundlePath,
            string datasetRoot,
            string tailEntryName,
            long tailEntryOffsetInBundle,
            long tailEntrySize,
            ulong baseSeed,
            GeneratedDatasetManifest manifest,
            CancellationToken ct)
        {
            long dataStart = ReadUnityFsDataStart(bundlePath);
            long[] offsets = SelectProbeOffsets(tailEntrySize, DefaultProbeBlockBytes);

            using var fs = new FileStream(
                bundlePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.RandomAccess);

            string relPath = Path.GetRelativePath(datasetRoot, bundlePath);
            for (int i = 0; i < offsets.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                long subOffset = offsets[i];
                ulong probeSeed = baseSeed ^ ((ulong)(i + 1) * 0xBF58476D1CE4E5B9UL);
                byte[] block = BuildDeterministicProbeBlock(probeSeed, DefaultProbeBlockBytes);
                long fileOffset = checked(dataStart + tailEntryOffsetInBundle + subOffset);
                RandomAccess.Write(fs.SafeFileHandle, block, fileOffset);

                manifest.SparseBundleProbes.Add(new SparseBundleProbeLocation(
                    relPath,
                    bundlePath,
                    tailEntryName,
                    tailEntryOffsetInBundle,
                    subOffset,
                    DefaultProbeBlockBytes,
                    probeSeed,
                    ComputeSha256Hex(block)));
            }

            fs.Flush(flushToDisk: false);
        }

        private static long ReadUnityFsDataStart(string bundlePath)
        {
            using var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);

            _ = ReadNullTerminatedAscii(br);
            _ = ReadUInt32BE(br);
            _ = ReadNullTerminatedAscii(br);
            _ = ReadNullTerminatedAscii(br);
            _ = ReadInt64BE(br);
            uint compressedBlocksInfoSize = ReadUInt32BE(br);
            _ = ReadUInt32BE(br);
            _ = ReadUInt32BE(br);

            long headerAligned = AlignUp(fs.Position, 16);
            return AlignUp(headerAligned + compressedBlocksInfoSize, 16);
        }

        private static void FinalizeManifestStatistics(
            string datasetRoot,
            GeneratedDatasetManifest manifest,
            bool isSparseMode,
            CancellationToken ct)
        {
            manifest.FileCount = manifest.GeneratedFiles.Count;
            long totalLogical = 0L;
            long totalPhysical = 0L;

            var sortedFiles = new List<string>(manifest.GeneratedFiles);
            sortedFiles.Sort(StringComparer.Ordinal);

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

            Span<byte> lenBytes = stackalloc byte[8];

            try
            {
                foreach (string filePath in sortedFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(filePath))
                    {
                        continue;
                    }

                    long logical = new FileInfo(filePath).Length;
                    totalLogical = checked(totalLogical + logical);

                    if (SparseFileSupport.TryGetPhysicalAllocatedBytes(filePath, out long physical))
                    {
                        totalPhysical = checked(totalPhysical + physical);
                    }
                    else
                    {
                        totalPhysical = checked(totalPhysical + logical);
                    }

                    string rel = Path.GetRelativePath(datasetRoot, filePath).Replace('\\', '/');
                    digest.AppendData(Utf8NoBom.GetBytes(rel));
                    BinaryPrimitives.WriteInt64LittleEndian(lenBytes, logical);
                    digest.AppendData(lenBytes);

                    bool hashEdgesOnly = isSparseMode || logical > 64L * 1024L * 1024L;
                    if (hashEdgesOnly)
                    {
                        HashFileEdges(filePath, logical, ioBuffer, digest);
                    }
                    else
                    {
                        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ioBuffer.Length);
                        int read;
                        while ((read = fs.Read(ioBuffer, 0, ioBuffer.Length)) > 0)
                        {
                            digest.AppendData(ioBuffer, 0, read);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(ioBuffer);
            }

            manifest.LogicalSizeBytes = Math.Max(manifest.LogicalSizeBytes, totalLogical);
            manifest.PhysicalDiskBytes = totalPhysical;
            manifest.ContentDigestSha256 = Convert.ToHexString(digest.GetHashAndReset());
        }

        private static void HashFileEdges(string filePath, long logicalLength, byte[] ioBuffer, IncrementalHash digest)
        {
            if (logicalLength <= 0)
            {
                return;
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int edgeLen = (int)Math.Min(DefaultProbeBlockBytes, logicalLength);
            int read = RandomAccess.Read(fs.SafeFileHandle, ioBuffer.AsSpan(0, edgeLen), 0L);
            if (read > 0)
            {
                digest.AppendData(ioBuffer, 0, read);
            }

            if (logicalLength > edgeLen)
            {
                long tailOffset = logicalLength - edgeLen;
                read = RandomAccess.Read(fs.SafeFileHandle, ioBuffer.AsSpan(0, edgeLen), tailOffset);
                if (read > 0)
                {
                    digest.AppendData(ioBuffer, 0, read);
                }
            }
        }

        private static SyntheticObjectDescriptor DescribeFastStreamingObject(
            long pathId,
            int fileIndex,
            long localIndex,
            SyntheticAssetKind[] kindLookup)
        {
            var kind = kindLookup[(int)((fileIndex + localIndex) % kindLookup.Length)];
            long owner = kind is SyntheticAssetKind.Transform
                or SyntheticAssetKind.SkinnedMesh
                or SyntheticAssetKind.Animator
                or SyntheticAssetKind.ParticleSystem
                or SyntheticAssetKind.MonoBehaviour
                ? 1L
                : 0L;

            return new SyntheticObjectDescriptor(
                PathId: pathId,
                Kind: kind,
                Name: string.Create(CultureInfo.InvariantCulture, $"{kind}_{fileIndex}_{localIndex}"),
                OwnerGameObjectPathId: owner,
                ExtraPayloadBytes: kind == SyntheticAssetKind.TextAsset ? 8 : 0);
        }

        private static SyntheticAssetKind[] BuildKindOrderArray(AssetTypeDistributionProfile distribution)
        {
            var kinds = distribution.ActiveKinds;
            var array = new SyntheticAssetKind[kinds.Count];
            for (int i = 0; i < kinds.Count; i++)
            {
                array[i] = kinds[i];
            }

            return array;
        }

        private static int FindKindIndex(SyntheticAssetKind target)
        {
            for (int i = 0; i < SyntheticAssetKinds.All.Count; i++)
            {
                if (SyntheticAssetKinds.All[i] == target)
                {
                    return i;
                }
            }

            return 0;
        }

        private static long[] BuildMaterializedProbeOffsets(long logicalLength, int probeBlockBytes)
        {
            if (logicalLength <= probeBlockBytes)
            {
                return new[] { 0L };
            }

            long mid = AlignDownTo4K(logicalLength / 2L);
            long tail = logicalLength - probeBlockBytes;
            if (mid <= 0 || mid >= tail)
            {
                return new[] { 0L, tail };
            }

            return new[] { 0L, mid, tail };
        }

        private static ReadOnlySpan<byte> FormatProceduralAssetNameUtf8(byte[] buffer, SyntheticAssetKind kind, long pathId)
        {
            string kindName = kind.ToString();
            int pos = Utf8NoBom.GetBytes(kindName, buffer);
            buffer[pos++] = (byte)'_';
            if (System.Buffers.Text.Utf8Formatter.TryFormat(pathId, buffer.AsSpan(pos), out int written))
            {
                pos += written;
            }

            return buffer.AsSpan(0, pos);
        }

        private static long AlignDownTo4K(long value) => value & ~4095L;

        private static long AlignUp(long value, long alignment)
        {
            long rem = value % alignment;
            return rem == 0 ? value : checked(value + (alignment - rem));
        }

        private static string ReadNullTerminatedAscii(BinaryReader br)
        {
            var sb = new StringBuilder();
            byte b;
            while ((b = br.ReadByte()) != 0)
            {
                sb.Append((char)b);
            }

            return sb.ToString();
        }

        private static uint ReadUInt32BE(BinaryReader br)
        {
            Span<byte> buf = stackalloc byte[4];
            if (br.Read(buf) != 4)
            {
                throw new EndOfStreamException("Unexpected end of UnityFS header.");
            }

            return BinaryPrimitives.ReadUInt32BigEndian(buf);
        }

        private static long ReadInt64BE(BinaryReader br)
        {
            Span<byte> buf = stackalloc byte[8];
            if (br.Read(buf) != 8)
            {
                throw new EndOfStreamException("Unexpected end of UnityFS header.");
            }

            return BinaryPrimitives.ReadInt64BigEndian(buf);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

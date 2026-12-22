using System;
using System.Buffers;
using System.Buffers.Binary;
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
        public IReadOnlyList<DuplicateAssetGroup> ExactGroups { get; init; } = Array.Empty<DuplicateAssetGroup>();
        public IReadOnlyList<DuplicateAssetGroup> StructuralGroups { get; init; } = Array.Empty<DuplicateAssetGroup>();
    }

    public static class AssetDuplicateDetector
    {
        private const int StreamBufferSize = 128 * 1024;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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

        private sealed record CandidateRecord(
            string RelativeFilePath,
            string SerializedFileName,
            long PathId,
            ClassIDType AssetType,
            string Name,
            string ContainerPath,
            long SerializedByteSize,
            long ExternalStreamedByteSize,
            string? ContentHash,
            string StructuralSignature,
            string StructuralSummary);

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

                records.Add(new CandidateRecord(
                    RelativeFilePath: asset.RelativeFilePath,
                    SerializedFileName: asset.SerializedFileName,
                    PathId: asset.PathId,
                    AssetType: asset.Type,
                    Name: asset.Name,
                    ContainerPath: asset.ContainerPath,
                    SerializedByteSize: asset.ByteSize,
                    ExternalStreamedByteSize: extSize,
                    ContentHash: asset.ContentHash,
                    StructuralSignature: asset.StructuralFingerprint ?? string.Empty,
                    StructuralSummary: $"{asset.Type} ({totalSize.ToString("N0", CultureInfo.InvariantCulture)} B)"));
            }

            string label = string.IsNullOrWhiteSpace(sourceLabel) ? snapshot.SnapshotId : sourceLabel;
            return BuildReport(records, label, options, ct);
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

            var records = new List<CandidateRecord>();
            byte[] pooledBuffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                for (int f = 0; f < relevantFiles.Count; f++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (fullPath, relPath) = relevantFiles[f];
                    using var manager = new AssetsManager
                    {
                        LazyLoading = true,
                        AutoLoadCatalogDependencies = false,
                        AutoLoadExternalDependencies = false
                    };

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
                        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: fullPath);
                        Logger.Warning(
                            $"[{classified.Code}] Skipped unreadable file '{fullPath}' during duplicate detection: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        continue;
                    }

                    CollectRecordsFromSerializedFiles(
                        manager.assetsFileList,
                        relPathOverride: relPath,
                        baseDirectory: rootFull,
                        options,
                        pooledBuffer,
                        records,
                        ct);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooledBuffer);
            }

            string label = Path.GetFileName(rootFull);
            return BuildReport(records, string.IsNullOrEmpty(label) ? "root" : label, options, ct);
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

            var records = new List<CandidateRecord>();
            byte[] pooledBuffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                CollectRecordsFromSerializedFiles(
                    files,
                    relPathOverride: null,
                    baseDirectory: baseDirectory,
                    options,
                    pooledBuffer,
                    records,
                    ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooledBuffer);
            }

            return BuildReport(records, string.IsNullOrWhiteSpace(sourceLabel) ? "serialized-files" : sourceLabel, options, ct);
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
                return ComputeStreamingAssetSha256Core(localReader, file, info, parsedObj, buffer, out externalStreamedBytes, ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void CollectRecordsFromSerializedFiles(
            IReadOnlyList<SerializedFile> files,
            string? relPathOverride,
            string? baseDirectory,
            DuplicateDetectionOptions options,
            byte[] pooledBuffer,
            List<CandidateRecord> records,
            CancellationToken ct)
        {
            for (int f = 0; f < files.Count; f++)
            {
                ct.ThrowIfCancellationRequested();
                var sf = files[f];
                if (sf?.m_Objects == null || sf.reader == null)
                {
                    continue;
                }

                var containerMap = BuildContainerPathMap(sf, ct);
                string relPath = relPathOverride ?? ResolveRelativeFilePath(sf, baseDirectory);
                string sfName = SanitizeFileName(sf.fileName);

                using var localReader = sf.reader.Clone();
                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var info = sf.m_Objects[i];
                    var classType = ClassIDTypeHelper.FromClassId(info.classID);
                    if (options.TypeFilter != null && !options.TypeFilter.Contains(classType))
                    {
                        continue;
                    }

                    Object? parsedObj = null;
                    bool shouldParse = options.DetectStructuralDuplicates
                        || PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(classType, sf)
                        || classType is ClassIDType.NamedObject or ClassIDType.Texture2D or ClassIDType.Mesh
                            or ClassIDType.AnimationClip or ClassIDType.Material or ClassIDType.Shader
                            or ClassIDType.TextAsset or ClassIDType.AudioClip or ClassIDType.VideoClip
                            or ClassIDType.Sprite or ClassIDType.GameObject or ClassIDType.MonoBehaviour;

                    if (sf.TryGetObject(info.m_PathID, out var existing) && existing != null)
                    {
                        parsedObj = existing;
                    }
                    else if (shouldParse)
                    {
                        try
                        {
                            var objReader = new ObjectReader(localReader, sf, info);
                            parsedObj = AssetsManager.CreateObjectFromReader(objReader);
                            parsedObj?.DetachTemporaryReader();
                        }
                        catch
                        {
                            parsedObj = null;
                        }
                    }

                    string? contentHash = null;
                    long extBytes = 0;
                    if (options.DetectExactDuplicates)
                    {
                        contentHash = ComputeStreamingAssetSha256Core(
                            localReader,
                            sf,
                            info,
                            parsedObj,
                            pooledBuffer,
                            out extBytes,
                            ct);
                    }
                    else if (PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(
                        sf, parsedObj, out _, out _, out _, out long streamSize))
                    {
                        extBytes = streamSize;
                    }

                    long totalBytes = info.byteSize + extBytes;
                    if (totalBytes < options.MinByteSize)
                    {
                        continue;
                    }

                    string name = ResolveObjectName(parsedObj, localReader, sf, info);
                    containerMap.TryGetValue(info.m_PathID, out string? containerPath);

                    string structuralSig = string.Empty;
                    string structuralSummary = string.Empty;
                    if (options.DetectStructuralDuplicates)
                    {
                        ComputeStructuralSignature(classType, info, parsedObj, out structuralSig, out structuralSummary);
                    }

                    records.Add(new CandidateRecord(
                        RelativeFilePath: relPath,
                        SerializedFileName: sfName,
                        PathId: info.m_PathID,
                        AssetType: classType,
                        Name: name,
                        ContainerPath: containerPath ?? string.Empty,
                        SerializedByteSize: info.byteSize,
                        ExternalStreamedByteSize: extBytes,
                        ContentHash: contentHash,
                        StructuralSignature: structuralSig,
                        StructuralSummary: structuralSummary));
                }
            }
        }

        private static string? ComputeStreamingAssetSha256Core(
            FileReader localReader,
            SerializedFile sf,
            ObjectInfo info,
            Object? parsedObj,
            byte[] buffer,
            out long externalStreamedBytes,
            CancellationToken ct)
        {
            externalStreamedBytes = 0;
            var classType = ClassIDTypeHelper.FromClassId(info.classID);
            if (info.byteSize > 0 && parsedObj == null && PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(classType, sf))
            {
                return null;
            }

            try
            {
                long size = info.byteSize;
                if (info.byteStart < 0 || size < 0 || info.byteStart + size > localReader.BaseStream.Length)
                {
                    return null;
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                AppendField(hash, "content-v1");

                localReader.Position = info.byteStart;
                long remaining = size;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int chunk = (int)Math.Min(remaining, buffer.Length);
                    localReader.BaseStream.ReadExactly(buffer.AsSpan(0, chunk));
                    hash.AppendData(buffer, 0, chunk);
                    remaining -= chunk;
                }

                bool hasExternal = PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(
                    sf,
                    parsedObj,
                    out var resourceReader,
                    out _,
                    out _,
                    out long extSize);
                if (hasExternal)
                {
                    if (resourceReader == null)
                    {
                        return null;
                    }

                    externalStreamedBytes = extSize;
                    using var session = resourceReader.OpenReadSession();
                    AppendField(hash, "stream-v1");
                    AppendField(hash, session.Size.ToString(CultureInfo.InvariantCulture));
                    for (long offset = 0; offset < session.Size;)
                    {
                        ct.ThrowIfCancellationRequested();
                        int chunk = (int)Math.Min(session.Size - offset, buffer.Length);
                        session.ReadSegment(offset, buffer, 0, chunk);
                        hash.AppendData(buffer, 0, chunk);
                        offset += chunk;
                    }
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static void ComputeStructuralSignature(
            ClassIDType classType,
            ObjectInfo info,
            Object? parsedObj,
            out string signatureHash,
            out string summary)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendField(hash, "dup-struct-v1");
            AppendField(hash, ((int)classType).ToString(CultureInfo.InvariantCulture));

            switch (parsedObj)
            {
                case Texture2D tex:
                    AppendField(hash, "Texture2D");
                    AppendField(hash, tex.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)tex.m_TextureFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_MipCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, tex.m_ColorSpace.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (tex.image_data?.Size ?? 0).ToString(CultureInfo.InvariantCulture));
                    summary = $"Texture2D {tex.m_Width}x{tex.m_Height} {tex.m_TextureFormat} mips={tex.m_MipCount}";
                    break;

                case Texture2DArray texArray:
                    AppendField(hash, "Texture2DArray");
                    AppendField(hash, texArray.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_Depth.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)texArray.m_TextureFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, texArray.m_MipCount.ToString(CultureInfo.InvariantCulture));
                    summary = $"Texture2DArray {texArray.m_Width}x{texArray.m_Height}x{texArray.m_Depth} {texArray.m_TextureFormat}";
                    break;

                case Cubemap cube:
                    AppendField(hash, "Cubemap");
                    AppendField(hash, cube.Image.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, cube.Image.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)cube.Image.m_TextureFormat).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, cube.Image.m_MipCount.ToString(CultureInfo.InvariantCulture));
                    summary = $"Cubemap {cube.Image.m_Width}x{cube.Image.m_Height} {cube.Image.m_TextureFormat}";
                    break;

                case Mesh mesh:
                    AppendField(hash, "Mesh");
                    int vertCount = mesh.m_VertexCount > 0 ? mesh.m_VertexCount : (int)(mesh.m_VertexData?.m_VertexCount ?? 0);
                    AppendField(hash, vertCount.ToString(CultureInfo.InvariantCulture));
                    var subMeshes = mesh.m_SubMeshes ?? Array.Empty<SubMesh>();
                    AppendField(hash, subMeshes.Length.ToString(CultureInfo.InvariantCulture));
                    long totalIndices = 0;
                    for (int i = 0; i < subMeshes.Length; i++)
                    {
                        var sm = subMeshes[i];
                        totalIndices += sm.indexCount;
                        AppendField(hash, sm.indexCount.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ((int)sm.topology).ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, sm.vertexCount.ToString(CultureInfo.InvariantCulture));
                    }
                    var channels = mesh.m_VertexData?.m_Channels ?? Array.Empty<ChannelInfo>();
                    int activeChannels = 0;
                    for (int i = 0; i < channels.Length; i++)
                    {
                        var ch = channels[i];
                        if (ch.dimension > 0) activeChannels++;
                        AppendField(hash, ch.stream.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ch.offset.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ch.format.ToString(CultureInfo.InvariantCulture));
                        AppendField(hash, ch.dimension.ToString(CultureInfo.InvariantCulture));
                    }
                    AppendField(hash, (mesh.m_BindPose?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, (mesh.m_Shapes?.shapes?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
                    summary = $"Mesh verts={vertCount} indices={totalIndices} submeshes={subMeshes.Length} channels={activeChannels}";
                    break;

                case AnimationClip anim:
                    AppendField(hash, "AnimationClip");
                    float duration = anim.m_MuscleClip != null
                        ? Math.Max(0f, anim.m_MuscleClip.m_StopTime - anim.m_MuscleClip.m_StartTime)
                        : 0f;
                    AppendField(hash, BitConverter.SingleToInt32Bits(duration).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, BitConverter.SingleToInt32Bits(anim.m_SampleRate).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, anim.m_Legacy ? "1" : "0");
                    int bindingCount = anim.m_ClipBindingConstant?.genericBindings?.Length ?? 0;
                    int legacyCurveCount = (anim.m_PositionCurves?.Length ?? 0)
                        + (anim.m_RotationCurves?.Length ?? 0)
                        + (anim.m_ScaleCurves?.Length ?? 0)
                        + (anim.m_FloatCurves?.Length ?? 0)
                        + (anim.m_EulerCurves?.Length ?? 0);
                    AppendField(hash, bindingCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, legacyCurveCount.ToString(CultureInfo.InvariantCulture));
                    summary = string.Create(CultureInfo.InvariantCulture, $"AnimationClip dur={duration:F3}s sr={anim.m_SampleRate:F1} curves={bindingCount + legacyCurveCount}");
                    break;

                case AudioClip clip:
                    AppendField(hash, "AudioClip");
                    AppendField(hash, clip.m_Channels.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, clip.m_Frequency.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, clip.m_BitsPerSample.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, BitConverter.SingleToInt32Bits(clip.m_Length).ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, ((int)clip.m_CompressionFormat).ToString(CultureInfo.InvariantCulture));
                    summary = string.Create(CultureInfo.InvariantCulture, $"AudioClip {clip.m_Channels}ch {clip.m_Frequency}Hz {clip.m_Length:F2}s {clip.m_CompressionFormat}");
                    break;

                case VideoClip video:
                    AppendField(hash, "VideoClip");
                    AppendField(hash, video.m_Width.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, video.m_Height.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, video.m_FrameCount.ToString(CultureInfo.InvariantCulture));
                    AppendField(hash, BitConverter.DoubleToInt64Bits(video.m_FrameRate).ToString(CultureInfo.InvariantCulture));
                    summary = string.Create(CultureInfo.InvariantCulture, $"VideoClip {video.m_Width}x{video.m_Height} frames={video.m_FrameCount} fps={video.m_FrameRate:F2}");
                    break;

                case Material mat:
                    AppendField(hash, "Material");
                    AppendField(hash, mat.m_CustomRenderQueue.ToString(CultureInfo.InvariantCulture));
                    var kw = (mat.m_ValidKeywords ?? Array.Empty<string>()).OrderBy(static k => k, StringComparer.Ordinal).ToArray();
                    AppendField(hash, string.Join(";", kw));
                    var props = mat.m_SavedProperties;
                    if (props != null)
                    {
                        AppendField(hash, string.Join(";", props.m_TexEnvs.Select(static x => x.Key).OrderBy(static k => k, StringComparer.Ordinal)));
                        AppendField(hash, string.Join(";", props.m_Floats.Select(static x => x.Key).OrderBy(static k => k, StringComparer.Ordinal)));
                        AppendField(hash, string.Join(";", props.m_Colors.Select(static x => x.Key).OrderBy(static k => k, StringComparer.Ordinal)));
                    }
                    summary = $"Material queue={mat.m_CustomRenderQueue} keywords={kw.Length} texSlots={props?.m_TexEnvs.Length ?? 0}";
                    break;

                case TextAsset text:
                    int textLen = text.m_Script?.Length ?? 0;
                    AppendField(hash, "TextAsset");
                    AppendField(hash, textLen.ToString(CultureInfo.InvariantCulture));
                    summary = $"TextAsset {textLen.ToString("N0", CultureInfo.InvariantCulture)} B";
                    break;

                default:
                    AppendField(hash, "Generic");
                    AppendField(hash, info.byteSize.ToString(CultureInfo.InvariantCulture));
                    if (info.serializedType != null)
                    {
                        AppendField(hash, info.serializedType.m_KlassName ?? string.Empty);
                        AppendField(hash, info.serializedType.m_NameSpace ?? string.Empty);
                        if (info.serializedType.m_TypeTreeHash != null)
                        {
                            AppendField(hash, Convert.ToHexStringLower(info.serializedType.m_TypeTreeHash));
                        }
                    }
                    summary = $"{classType} ({info.byteSize.ToString("N0", CultureInfo.InvariantCulture)} B)";
                    break;
            }

            signatureHash = Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private static DuplicateDetectionReport BuildReport(
            List<CandidateRecord> records,
            string sourceLabel,
            DuplicateDetectionOptions options,
            CancellationToken ct)
        {
            int hashedCount = 0;
            for (int i = 0; i < records.Count; i++)
            {
                if (!string.IsNullOrEmpty(records[i].ContentHash))
                {
                    hashedCount++;
                }
            }

            var exactGroups = new List<DuplicateAssetGroup>();
            long exactWastedBytes = 0;
            int exactDupAssetCount = 0;

            if (options.DetectExactDuplicates)
            {
                var byExact = new Dictionary<(ClassIDType Type, string ContentHash), List<CandidateRecord>>();
                for (int i = 0; i < records.Count; i++)
                {
                    if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                    var rec = records[i];
                    if (string.IsNullOrEmpty(rec.ContentHash))
                    {
                        continue;
                    }

                    var key = (rec.AssetType, rec.ContentHash);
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

                    var group = BuildDuplicateGroup(DuplicateDetectionKind.ExactContentHash, key.Type, key.ContentHash, list);
                    exactGroups.Add(group);
                    exactWastedBytes += group.WastedBytes;
                    exactDupAssetCount += group.DuplicateCount;
                }

                exactGroups.Sort(CompareDuplicateGroups);
            }

            var structuralGroups = new List<DuplicateAssetGroup>();
            long structuralRedundantBytes = 0;
            int structuralDupAssetCount = 0;

            if (options.DetectStructuralDuplicates)
            {
                var byStruct = new Dictionary<(ClassIDType Type, string Signature), List<CandidateRecord>>();
                for (int i = 0; i < records.Count; i++)
                {
                    if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                    var rec = records[i];
                    if (string.IsNullOrEmpty(rec.StructuralSignature))
                    {
                        continue;
                    }

                    var key = (rec.AssetType, rec.StructuralSignature);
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

                    var group = BuildDuplicateGroup(DuplicateDetectionKind.StructuralSignature, key.Type, key.Signature, list);
                    if (options.ExcludeExactMatchesFromStructuralGroups && !group.HasDifferentContentHashes)
                    {
                        continue;
                    }

                    structuralGroups.Add(group);
                    structuralRedundantBytes += group.WastedBytes;
                    structuralDupAssetCount += group.DuplicateCount;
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
                ExactGroups = exactGroups,
                StructuralGroups = structuralGroups
            };
        }

        private static DuplicateAssetGroup BuildDuplicateGroup(
            DuplicateDetectionKind kind,
            ClassIDType assetType,
            string fingerprint,
            List<CandidateRecord> rawMembers)
        {
            // Canonical selection: prefer named assets with container paths, then deterministic POSIX path + PathID.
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
            var distinctContentHashes = new HashSet<string>(StringComparer.Ordinal);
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
                    ContentHash = r.ContentHash,
                    StructuralSignature = r.StructuralSignature,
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

                if (!string.IsNullOrEmpty(r.ContentHash))
                {
                    distinctContentHashes.Add(r.ContentHash);
                }
            }

            var canonical = members[0];
            long wastedBytes = Math.Max(0L, totalBytes - canonical.TotalByteSize);
            var sortedContainers = containers.OrderBy(static c => c, StringComparer.Ordinal).ToList();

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
                HasDifferentContentHashes = distinctContentHashes.Count > 1
            };
        }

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

        // =====================================================================
        // Deterministic Exports (JSON, CSV, Markdown)
        // =====================================================================

        public static string ToJson(DuplicateDetectionReport report, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            return JsonSerializer.Serialize(report, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        public static void ExportJson(DuplicateDetectionReport report, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            File.WriteAllText(outputPath, ToJson(report, indented), Utf8NoBom);
        }

        public static string ToCsv(DuplicateDetectionReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder(2048);
            sb.AppendLine("Kind,Type,Fingerprint,Members,DistinctContainers,RepresentativeBytes,WastedBytes,CanonicalName,CanonicalFile,CanonicalPathID,Containers");

            void WriteGroups(IReadOnlyList<DuplicateAssetGroup> groups)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    var g = groups[i];
                    AppendCsvRow(
                        sb,
                        g.Kind.ToString(),
                        g.TypeName,
                        g.Fingerprint,
                        g.MemberCount.ToString(CultureInfo.InvariantCulture),
                        g.DistinctContainerCount.ToString(CultureInfo.InvariantCulture),
                        g.RepresentativeByteSize.ToString(CultureInfo.InvariantCulture),
                        g.WastedBytes.ToString(CultureInfo.InvariantCulture),
                        g.CanonicalRepresentative.Name,
                        g.CanonicalRepresentative.RelativeFilePath,
                        g.CanonicalRepresentative.PathId.ToString(CultureInfo.InvariantCulture),
                        string.Join(";", g.Containers));
                }
            }

            WriteGroups(report.ExactGroups);
            WriteGroups(report.StructuralGroups);
            return sb.ToString();
        }

        public static void ExportCsv(DuplicateDetectionReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            File.WriteAllText(outputPath, ToCsv(report), Utf8NoBom);
        }

        public static string ToMarkdown(DuplicateDetectionReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder(1024);
            sb.AppendLine("# Asset Duplicate Detection Report");
            sb.AppendLine();
            sb.AppendLine($"- **Source**: `{report.SourceLabel}`");
            sb.AppendLine($"- **Generated (UTC)**: `{report.GeneratedUtc:O}`");
            sb.AppendLine($"- **Total Assets Inspected**: {report.TotalAssetsInspected.ToString("N0", CultureInfo.InvariantCulture)} ({report.AssetsWithContentHash.ToString("N0", CultureInfo.InvariantCulture)} hashed)");
            sb.AppendLine();
            sb.AppendLine("| Category | Groups | Duplicate Copies | Wasted / Redundant Bytes |");
            sb.AppendLine("| --- | ---: | ---: | ---: |");
            sb.AppendLine($"| Exact Content (SHA-256) | {report.ExactDuplicateGroupCount.ToString("N0", CultureInfo.InvariantCulture)} | {report.ExactDuplicateAssetCount.ToString("N0", CultureInfo.InvariantCulture)} | {report.TotalExactWastedBytes.ToString("N0", CultureInfo.InvariantCulture)} |");
            sb.AppendLine($"| Structural Signature | {report.StructuralDuplicateGroupCount.ToString("N0", CultureInfo.InvariantCulture)} | {report.StructuralDuplicateAssetCount.ToString("N0", CultureInfo.InvariantCulture)} | {report.TotalStructuralRedundantBytes.ToString("N0", CultureInfo.InvariantCulture)} |");

            if (report.ExactGroups.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Exact Duplicate Groups");
                sb.AppendLine();
                sb.AppendLine("| Type | Canonical Asset | Copies | Containers | Wasted Bytes | Hash Prefix |");
                sb.AppendLine("| --- | --- | ---: | ---: | ---: | --- |");
                for (int i = 0; i < report.ExactGroups.Count; i++)
                {
                    var g = report.ExactGroups[i];
                    string hashPrefix = g.Fingerprint.Length > 16 ? g.Fingerprint[..16] : g.Fingerprint;
                    sb.AppendLine($"| {g.TypeName} | {EscapeMd(g.CanonicalRepresentative.Name)} | {g.MemberCount.ToString(CultureInfo.InvariantCulture)} | {g.DistinctContainerCount.ToString(CultureInfo.InvariantCulture)} | {g.WastedBytes.ToString("N0", CultureInfo.InvariantCulture)} | `{hashPrefix}` |");
                }
            }

            return sb.ToString();
        }

        public static void ExportMarkdown(DuplicateDetectionReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            File.WriteAllText(outputPath, ToMarkdown(report), Utf8NoBom);
        }

        // =====================================================================
        // Helpers
        // =====================================================================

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

        private static string ResolveObjectName(Object? parsedObj, FileReader localReader, SerializedFile sf, ObjectInfo info)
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
                var objReader = new ObjectReader(localReader, sf, info);
                return AssetHandle.TryReadObjectName(objReader) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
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

        private static void AppendField(IncrementalHash hash, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Span<byte> lenBytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBytes, bytes.Length);
            hash.AppendData(lenBytes);
            hash.AppendData(bytes);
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

        private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");

        private static void AppendCsvRow(StringBuilder sb, params string[] fields)
        {
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append(',');
                string text = fields[i] ?? string.Empty;
                if (text.AsSpan().IndexOfAny(CsvSpecialChars) < 0)
                {
                    sb.Append(text);
                }
                else
                {
                    sb.Append('"').Append(text.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
                }
            }

            sb.AppendLine();
        }

        private static string EscapeMd(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal);
        }
    }
}

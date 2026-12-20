#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.Editing;

public sealed record MeshEditResult(
    string OutputFilePath,
    string? SidecarResSPath,
    long PathId,
    int VertexCount,
    int TriangleCount,
    int SubMeshCount,
    bool IsStreamed,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// Verified Unity <see cref="Mesh"/> editor replacing geometry from a <see cref="MeshReplacementSpec"/>
/// (e.g. reimported edited <c>.glb</c>/<c>.gltf</c> via <see cref="GltfMeshImporter"/>) across standalone
/// SerializedFiles (formats 22/23/26/28) and UnityFS bundles (None/LZ4/LZ4HC), supporting both inline vertex data
/// and streamed <c>.resS</c> buffers with full read-back verification.
/// </summary>
public static partial class MeshEditor
{
    public static MeshEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        MeshReplacementSpec replacement,
        string outputPath)
    {
        ValidateReplacement(replacement);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);

        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;

        var staging = Directory.CreateTempSubdirectory("AssetStudioMesh-");
        try
        {
            string stagedCabPath = Path.Combine(staging.FullName, "edited.assets");
            PatchSerializedFile(
                sourcePath,
                stagedCabPath,
                pathId,
                replacement,
                bundleEntryName: null,
                resolveExistingResSFile: resName =>
                {
                    string candidate = Path.Combine(sourceDir, resName);
                    return File.Exists(candidate) ? candidate : null;
                },
                stagingDirectory: staging.FullName,
                defaultResSFileName: Path.GetFileName(outputPath) + ".resS",
                out var proof,
                out bool isStreamed,
                out var resources);

            WriteVerifiedStandaloneFiles(
                outputPath,
                stagedCabPath,
                resources.Sidecars.Where(static s => !s.RemovesUnusedResource),
                () => VerifyMeshOnDisk(outputPath, null, pathId, replacement, proof));

            return new MeshEditResult(
                OutputFilePath: outputPath,
                SidecarResSPath: resources.EntryName == null ? null : Path.Combine(outputDir, resources.EntryName),
                PathId: pathId,
                VertexCount: replacement.VertexCount,
                TriangleCount: replacement.Indices.Length / 3,
                SubMeshCount: replacement.SubMeshes.Length,
                IsStreamed: isStreamed);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    private static void WriteVerifiedStandaloneFiles(
        string outputPath,
        string stagedSerializedPath,
        IEnumerable<StagedMeshSidecar> sidecars,
        Action verify)
    {
        string directory = Path.GetDirectoryName(outputPath)!;
        HashSet<string> destinations = [with(StringComparer.OrdinalIgnoreCase), outputPath];
        var pending = new List<(string DestinationPath, string StagedSourcePath)>();
        foreach (var sidecar in sidecars)
        {
            string name = sidecar.EntryPath;
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or "..")
                throw new InvalidDataException($"Invalid standalone sidecar name '{name}'.");
            string destPath = Path.Combine(directory, name);
            if (!destinations.Add(destPath) || File.Exists(destPath) || Directory.Exists(destPath))
                throw new IOException($"Sidecar output already exists or collides: '{destPath}'.");
            pending.Add((destPath, sidecar.StagedFilePath!));
        }

        List<string> written = [with(capacity: pending.Count + 1)];
        try
        {
            foreach (var (destPath, stagedSource) in pending)
            {
                Texture2DEditor.PublishStagedFileAtomic(stagedSource, destPath);
                written.Add(destPath);
            }
            Texture2DEditor.PublishStagedFileAtomic(stagedSerializedPath, outputPath);
            written.Add(outputPath);
            verify();
        }
        catch (Exception failure)
        {
            List<Exception>? failures = null;
            for (int i = written.Count - 1; i >= 0; i--)
            {
                try { File.Delete(written[i]); }
                catch (Exception cleanup) { (failures ??= [failure]).Add(cleanup); }
            }
            if (failures != null) throw new AggregateException("Standalone edit rollback failed.", failures);
            throw;
        }
    }

    public static MeshEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        MeshReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC)
    {
        ValidateReplacement(replacement);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        VertexWriteProof? proof = null;
        bool isStreamed = false;
        string? resSEntryName = null;

        var staging = Directory.CreateTempSubdirectory("AssetStudioMesh-");
        try
        {
            var repack = UnityFsBundleRepacker.RepackBundleStreaming(
                sourceBundlePath,
                outputBundlePath,
                bundle =>
                {
                    string runDir = Path.Combine(staging.FullName, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(runDir);

                    var target = UnityFsEditEntries.SerializedNode(bundle, serializedEntryName);
                    string stagedOriginalCab = Path.Combine(runDir, "original.assets");
                    string stagedEditedCab = Path.Combine(runDir, "edited.assets");
                    using (var entryStream = new SubStream(bundle.BlocksStream!, target.offset, target.size, leaveOpen: true))
                    using (var cabFs = new FileStream(stagedOriginalCab, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
                    {
                        StreamCopyHelper.CopyPooled(entryStream, cabFs);
                    }

                    var resources = MeshResourceRepacker.BundleStreamResolver(bundle, serializedEntryName);

                    PatchSerializedFile(
                        stagedOriginalCab,
                        stagedEditedCab,
                        pathId,
                        replacement,
                        bundleEntryName: serializedEntryName,
                        resolveExistingResSFile: _ => null,
                        stagingDirectory: runDir,
                        defaultResSFileName: serializedEntryName + ".resS",
                        out proof,
                        out bool wroteStreamed,
                        out var plan,
                        archive: resources);

                    isStreamed = wroteStreamed;
                    resSEntryName = plan.EntryName;

                    var mutations = new List<UnityFsStreamEntryMutation>(2 + resources.Relocations.Count + plan.Sidecars.Count)
                    {
                        UnityFsStreamEntryMutation.FromFile(serializedEntryName, stagedEditedCab)
                    };

                    foreach (var relocation in resources.Relocations)
                    {
                        mutations.Add(relocation.ToMutation());
                    }
                    foreach (var sidecar in plan.Sidecars)
                    {
                        mutations.Add(sidecar.ToMutation(flagsIfAdded: 0u));
                    }

                    return mutations;
                },
                compression);

            try
            {
                VerifyMeshOnDisk(outputBundlePath, serializedEntryName, pathId, replacement, proof);
            }
            catch
            {
                try { if (File.Exists(outputBundlePath)) File.Delete(outputBundlePath); } catch { }
                throw;
            }

            return new MeshEditResult(
                OutputFilePath: outputBundlePath,
                SidecarResSPath: isStreamed ? resSEntryName : null,
                PathId: pathId,
                VertexCount: replacement.VertexCount,
                TriangleCount: replacement.Indices.Length / 3,
                SubMeshCount: replacement.SubMeshes.Length,
                IsStreamed: isStreamed,
                BundleRepackResult: repack);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    internal static void PatchSerializedFile(
        string sourcePath,
        string outputPath,
        long pathId,
        MeshReplacementSpec replacement,
        string? bundleEntryName,
        Func<string, string?> resolveExistingResSFile,
        string stagingDirectory,
        string defaultResSFileName,
        out VertexWriteProof proof,
        out bool wroteStreamed,
        out MeshStreamingResourcePlan resources,
        MeshStreamingResourceArchive? archive = null,
        CancellationToken cancellationToken = default)
    {
        ValidateReplacement(replacement);
        VertexWriteProof? planned = null;
        bool localStreamed = false;
        MeshStreamingResourcePlan? resourcePlan = null;

        SerializedFileObjectPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.Mesh,
            ctx =>
            {
                if (ctx.SerializedFile.version[0] < 2019)
                {
                    throw new NotSupportedException("Mesh editing requires Unity 2019.1 or newer.");
                }

                bool isBigEndian = ValidateEndianness(ctx.SerializedFile);
                byte[] objBytes = ctx.ReadTargetObjectBytes();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                Mesh currentMesh = InspectMesh(ctx.SerializedFile, localInfo, objBytes, isBigEndian);

                bool existingStreamed = !string.IsNullOrEmpty(currentMesh.m_StreamData?.path) && currentMesh.m_StreamData.size > 0;
                if (replacement.WriteToStreamedResS == false && replacement.ResSFileName != null)
                    throw new InvalidDataException("An inline mesh cannot specify a .resS destination.");
                bool useStreamed = replacement.WriteToStreamedResS ?? (existingStreamed || replacement.ResSFileName != null);
                localStreamed = useStreamed;

                PackedVertexPayload packed = BuildPackedVertexPayload(
                    replacement, currentMesh, ctx.FileStream, ctx.SerializedFile, ctx.Objects, ctx.TargetInfo, isBigEndian);
                byte[] indexBytes = BuildIndexBufferBytes(replacement, isBigEndian);

                resourcePlan = MeshResourceRepacker.PlanStreaming(
                    ctx,
                    currentMesh,
                    bundleEntryName,
                    replacement.ResSFileName,
                    defaultResSFileName,
                    resolveExistingResSFile,
                    useStreamed ? packed.VertexBufferBytes : null,
                    stagingDirectory,
                    archive,
                    replacement.ResourceOwnerSchemas);
                ulong streamOffset = resourcePlan.Offset;
                uint streamSize = resourcePlan.Size;
                string streamPath = resourcePlan.Path;

                planned = new VertexWriteProof(packed.Layout, streamPath, System.Security.Cryptography.SHA256.HashData(packed.VertexBufferBytes));
                byte[] inlineVertexBytes = useStreamed ? Array.Empty<byte>() : packed.VertexBufferBytes;

                return hasTypeTree
                    ? RewriteMeshByTypeTree(ctx.SerializedFile, localInfo, typeTree!, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian)
                    : RewriteMeshBinary(ctx.SerializedFile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian);
            },
            overwriteOutput: true,
            cancellationToken: cancellationToken,
            allowBigEndian: AllowBigEndianForFile(sourcePath));

        resources = resourcePlan ?? throw new InvalidDataException("Missing mesh resource plan.");
        resources.ApplyRelocationsToFile(outputPath);

        proof = planned ?? throw new InvalidDataException("Missing vertex write plan.");
        wroteStreamed = localStreamed;
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        MeshReplacementSpec replacement,
        string? bundleEntryName,
        Func<string, byte[]?> resolveExistingResSBytes,
        string defaultResSFileName,
        out VertexWriteProof proof,
        out bool wroteStreamed,
        out MeshResourcePlan resources,
        MeshResourceArchive? archive = null)
    {
        ValidateReplacement(replacement);
        VertexWriteProof? planned = null;
        bool localStreamed = false;
        MeshResourcePlan? resourcePlan = null;

        byte[] edited = SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.Mesh,
            ctx =>
            {
                if (ctx.SerializedFile.version[0] < 2019)
                {
                    throw new NotSupportedException("Mesh editing requires Unity 2019.1 or newer.");
                }

                bool isBigEndian = ValidateEndianness(ctx.SerializedFile);
                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                Mesh currentMesh = InspectMesh(ctx.SerializedFile, localInfo, objBytes, isBigEndian);

                bool existingStreamed = !string.IsNullOrEmpty(currentMesh.m_StreamData?.path) && currentMesh.m_StreamData.size > 0;
                if (replacement.WriteToStreamedResS == false && replacement.ResSFileName != null)
                    throw new InvalidDataException("An inline mesh cannot specify a .resS destination.");
                bool useStreamed = replacement.WriteToStreamedResS ?? (existingStreamed || replacement.ResSFileName != null);
                localStreamed = useStreamed;

                PackedVertexPayload packed;
                using (var cabMs = new ReadOnlyMemoryStream(ctx.FileBytes))
                {
                    packed = BuildPackedVertexPayload(replacement, currentMesh, cabMs, ctx.SerializedFile, ctx.Objects, ctx.TargetInfo, isBigEndian);
                }
                byte[] indexBytes = BuildIndexBufferBytes(replacement, isBigEndian);

                resourcePlan = MeshResourceRepacker.Plan(ctx, currentMesh, bundleEntryName, replacement.ResSFileName,
                    defaultResSFileName, resolveExistingResSBytes, useStreamed ? packed.VertexBufferBytes : null,
                    archive, replacement.ResourceOwnerSchemas);
                ulong streamOffset = resourcePlan.Offset;
                uint streamSize = resourcePlan.Size;
                string streamPath = resourcePlan.Path;

                planned = new VertexWriteProof(packed.Layout, streamPath, System.Security.Cryptography.SHA256.HashData(packed.VertexBufferBytes));
                byte[] inlineVertexBytes = useStreamed ? Array.Empty<byte>() : packed.VertexBufferBytes;

                return hasTypeTree
                    ? RewriteMeshByTypeTree(ctx.SerializedFile, localInfo, typeTree!, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian)
                    : RewriteMeshBinary(ctx.SerializedFile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian);
            },
            allowBigEndian: AllowBigEndianForHeader(originalSerializedBytes));

        resources = resourcePlan ?? throw new InvalidDataException("Missing mesh resource plan.");
        resources.ApplyRelocations(edited);

        proof = planned ?? throw new InvalidDataException("Missing vertex write plan.");
        wroteStreamed = localStreamed;
        return edited;
    }

    private static bool ValidateEndianness(SerializedFile file)
    {
        bool isBigEndian = file.header.m_Endianess != 0;
        if (isBigEndian && !EditFormatCapabilities.SupportsBigEndianSerializedFile(file.header.m_Version))
        {
            throw new NotSupportedException($"Unsupported big-endian serialized file format {(uint)file.header.m_Version} for Mesh editing.");
        }
        return isBigEndian;
    }

    private static Mesh InspectMesh(SerializedFile file, ObjectInfo localInfo, byte[] objBytes, bool isBigEndian)
    {
        using var objMs = new ReadOnlyMemoryStream(objBytes);
        using var objFr = FileReader.OpenPlain("inspect.assets", objMs);
        objFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var objReader = new ObjectReader(objFr, file, localInfo);
        return new Mesh(objReader);
    }

    private static ObjectInfo CreateLocalObjectInfo(ObjectInfo target) => new()
    {
        byteStart = 0,
        byteSize = target.byteSize,
        typeID = target.typeID,
        classID = target.classID,
        isDestroyed = target.isDestroyed,
        stripped = target.stripped,
        m_PathID = target.m_PathID,
        serializedType = target.serializedType
    };

    private static byte[] BuildIndexBufferBytes(MeshReplacementSpec spec, bool isBigEndian)
    {
        if (spec.Use32BitIndices)
        {
            byte[] bytes = new byte[checked(spec.Indices.Length * 4)];
            for (int i = 0; i < spec.Indices.Length; i++)
            {
                EndianWriteHelper.WriteUInt32(bytes.AsSpan(i * 4, 4), spec.Indices[i], isBigEndian);
            }
            return bytes;
        }
        else
        {
            byte[] bytes = new byte[checked(spec.Indices.Length * 2)];
            for (int i = 0; i < spec.Indices.Length; i++)
            {
                EndianWriteHelper.WriteUInt16(bytes.AsSpan(i * 2, 2), checked((ushort)spec.Indices[i]), isBigEndian);
            }
            return bytes;
        }
    }

    private static byte[] RewriteMeshByTypeTree(
        SerializedFile file,
        ObjectInfo localInfo,
        TypeTree typeTree,
        byte[] originalObjectBytes,
        MeshReplacementSpec replacement,
        PackedVertexPayload packed,
        byte[] inlineVertexBytes,
        byte[] indexBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath,
        bool isBigEndian)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new ReadOnlyMemoryStream(originalObjectBytes);
        using var inFr = FileReader.OpenPlain("mesh.assets", inMs);
        inFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, file, localInfo);
        reader.Reset();

        using var outMs = new MemoryStream(originalObjectBytes.Length + inlineVertexBytes.Length + indexBytes.Length + 256);
        uint bytesPerIndex = replacement.Use32BitIndices ? 4u : 2u;

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_SubMeshes":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteSubMeshes(outMs, replacement, bytesPerIndex, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_Shapes":
                case "m_BindPose":
                case "m_BoneNameHashes":
                case "m_RootBoneNameHash":
                case "m_BonesAABB":
                case "m_VariableBoneCountWeights":
                case "m_BakedConvexCollisionMesh":
                case "m_BakedTriangleCollisionMesh":
                case "m_MeshMetrics[0]":
                case "m_MeshMetrics[1]":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteGeometryField(outMs, node.m_Name, replacement, packed.Skin, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_MeshCompression":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(0); // Off
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_IndexFormat":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, replacement.Use32BitIndices ? 1 : 0, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_IndexBuffer":
                    {
                        bool arrAlign = (node.m_MetaFlag & 0x4000) != 0
                            || (i + 1 < nodes.Count && nodes[i + 1].m_Type == "Array" && (nodes[i + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        EndianWriteHelper.WriteInt32(outMs, indexBytes.Length, isBigEndian);
                        outMs.Write(indexBytes);
                        if (arrAlign) EndianWriteHelper.WriteAlign4(outMs);
                        break;
                    }

                case "m_VertexData":
                    WriteVertexDataFromTypeTree(nodes, nextSibling, reader, ref i, outMs, replacement.VertexCount, packed.Channels, inlineVertexBytes, isBigEndian);
                    break;

                case "m_CompressedMesh":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteEmptyCompressedMesh(outMs, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_LocalAABB":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteAabb(outMs, replacement.LocalAabbCenter, replacement.LocalAabbExtent, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_StreamData":
                    WriteStreamingInfoFromTypeTree(nodes, nextSibling, reader, ref i, outMs, streamOffset, streamSize, streamPath, isBigEndian);
                    break;

                case "m_MeshLodInfo":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteDefaultMeshLodInfo(outMs, replacement.SubMeshes.Length, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    outMs.Write(originalObjectBytes, checked((int)fieldStart), checked((int)(fieldEnd - fieldStart)));
                    break;
            }
        }

        if (reader.Position != localInfo.byteSize)
        {
            throw new InvalidDataException($"Mesh TypeTree consumed {reader.Position} of {localInfo.byteSize} bytes.");
        }

        return outMs.ToArray();
    }

    private static void WriteVertexDataFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        int vertexCount,
        ChannelInfo[] channels,
        byte[] inlineVertexBytes,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "m_VertexCount":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteUInt32(outMs, checked((uint)vertexCount), isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "m_Channels":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteInt32(outMs, channels.Length, isBigEndian);
                    foreach (var ch in channels)
                    {
                        outMs.WriteByte(ch.stream);
                        outMs.WriteByte(ch.offset);
                        outMs.WriteByte(ch.format);
                        outMs.WriteByte(ch.SerializedDimension);
                    }
                    EndianWriteHelper.WriteAlign4(outMs);
                    break;
                case "m_DataSize":
                    {
                        bool blobAlign = (child.m_MetaFlag & 0x4000) != 0
                            || (c + 1 < nodes.Count && nodes[c + 1].m_Type == "Array" && (nodes[c + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        EndianWriteHelper.WriteInt32(outMs, inlineVertexBytes.Length, isBigEndian);
                        if (inlineVertexBytes.Length > 0)
                        {
                            outMs.Write(inlineVertexBytes);
                        }
                        if (blobAlign) EndianWriteHelper.WriteAlign4(outMs);
                        break;
                    }
                default:
                    {
                        long startPos = reader.Position;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        int len = checked((int)(reader.Position - startPos));
                        reader.Position = startPos;
                        outMs.Write(reader.ReadBytes(len));
                        break;
                    }
            }
        }
        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }
        nodeIndex = end - 1;
    }

    private static void WriteStreamingInfoFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        ulong offset,
        uint size,
        string path,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "offset":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    if (child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long")
                        EndianWriteHelper.WriteUInt64(outMs, offset, isBigEndian);
                    else
                        EndianWriteHelper.WriteUInt32(outMs, checked((uint)offset), isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "size":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteUInt32(outMs, size, isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "path":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteAlignedString(outMs, path, isBigEndian);
                    break;
                default:
                    {
                        long startPos = reader.Position;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        int len = checked((int)(reader.Position - startPos));
                        reader.Position = startPos;
                        outMs.Write(reader.ReadBytes(len));
                        break;
                    }
            }
        }
        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }
        nodeIndex = end - 1;
    }

    private static byte[] RewriteMeshBinary(
        SerializedFile file,
        byte[] objBytes,
        MeshReplacementSpec replacement,
        PackedVertexPayload packed,
        byte[] inlineVertexBytes,
        byte[] indexBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath,
        bool isBigEndian)
    {
        var version = file.version;
        using var inMs = new ReadOnlyMemoryStream(objBytes);
        using var br = new EndianBinaryReader(inMs, isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        using var outMs = new MemoryStream(objBytes.Length + inlineVertexBytes.Length + indexBytes.Length + 256);

        // 1) m_Name (aligned string)
        int nameLen = br.ReadInt32();
        byte[] nameBytes = br.ReadBytes(nameLen);
        AlignReader4(inMs);
        EndianWriteHelper.WriteInt32(outMs, nameLen, isBigEndian);
        outMs.Write(nameBytes);
        EndianWriteHelper.WriteAlign4(outMs);

        // 2) m_SubMeshes (replace)
        int oldSubCount = br.ReadInt32();
        inMs.Position += (long)oldSubCount * 48; // 6 uints (24B) + AABB (24B) for Unity 2017.3+
        uint bytesPerIndex = replacement.Use32BitIndices ? 4u : 2u;
        WriteSubMeshes(outMs, replacement, bytesPerIndex, isBigEndian);

        // 3) Consume the old layout. Rebuild every array addressed by a bone or vertex index.
        // Skip BlendShapeData
        int bsVerts = br.ReadInt32();
        inMs.Position += (long)bsVerts * 40;
        int bsShapes = br.ReadInt32();
        inMs.Position += (long)bsShapes * 12;
        int bsChannels = br.ReadInt32();
        for (int i = 0; i < bsChannels; i++)
        {
            int cLen = br.ReadInt32();
            inMs.Position += cLen;
            AlignReader4(inMs);
            inMs.Position += 12; // nameHash + frameIndex + frameCount
        }
        int bsWeights = br.ReadInt32();
        inMs.Position += (long)bsWeights * 4;
        // Skip BindPose, BoneNameHashes, RootBoneNameHash, BonesAABB, VariableBoneCountWeights
        int bindPoseCount = br.ReadInt32();
        inMs.Position += (long)bindPoseCount * 64;
        int boneHashCount = br.ReadInt32();
        inMs.Position += (long)boneHashCount * 4;
        _ = br.ReadUInt32(); // rootBoneNameHash
        int bonesAabbCount = br.ReadInt32();
        inMs.Position += (long)bonesAabbCount * 24;
        int varWeightsCount = br.ReadInt32();
        inMs.Position += (long)varWeightsCount * 4;
        foreach (string field in new[] { "m_Shapes", "m_BindPose", "m_BoneNameHashes", "m_RootBoneNameHash", "m_BonesAABB", "m_VariableBoneCountWeights" })
            WriteGeometryField(outMs, field, replacement, packed.Skin, isBigEndian);

        // 4) m_MeshCompression (set 0) + m_IsReadable, m_KeepVertices, m_KeepIndices
        _ = br.ReadByte();
        outMs.WriteByte(0);
        outMs.WriteByte(br.ReadByte());
        outMs.WriteByte(br.ReadByte());
        outMs.WriteByte(br.ReadByte());
        AlignReader4(inMs);
        EndianWriteHelper.WriteAlign4(outMs);

        // 5) m_IndexFormat + m_IndexBuffer
        _ = br.ReadInt32();
        EndianWriteHelper.WriteInt32(outMs, replacement.Use32BitIndices ? 1 : 0, isBigEndian);
        int oldIdxSize = br.ReadInt32();
        inMs.Position += oldIdxSize;
        AlignReader4(inMs);
        EndianWriteHelper.WriteInt32(outMs, indexBytes.Length, isBigEndian);
        outMs.Write(indexBytes);
        EndianWriteHelper.WriteAlign4(outMs);

        // 6) m_VertexData
        _ = br.ReadUInt32(); // old vertex count
        int oldChanCount = br.ReadInt32();
        inMs.Position += (long)oldChanCount * 4;
        int oldDataLen = br.ReadInt32();
        inMs.Position += oldDataLen;
        AlignReader4(inMs);

        EndianWriteHelper.WriteUInt32(outMs, checked((uint)replacement.VertexCount), isBigEndian);
        EndianWriteHelper.WriteInt32(outMs, packed.Channels.Length, isBigEndian);
        foreach (var ch in packed.Channels)
        {
            outMs.WriteByte(ch.stream);
            outMs.WriteByte(ch.offset);
            outMs.WriteByte(ch.format);
            outMs.WriteByte(ch.SerializedDimension);
        }
        EndianWriteHelper.WriteInt32(outMs, inlineVertexBytes.Length, isBigEndian);
        if (inlineVertexBytes.Length > 0)
        {
            outMs.Write(inlineVertexBytes);
        }
        EndianWriteHelper.WriteAlign4(outMs);

        // 7) Skip old m_CompressedMesh and write empty m_CompressedMesh
        SkipCompressedMeshBinary(br, inMs);
        WriteEmptyCompressedMesh(outMs, isBigEndian);

        // 8) m_LocalAABB
        inMs.Position += 24;
        WriteAabb(outMs, replacement.LocalAabbCenter, replacement.LocalAabbExtent, isBigEndian);

        // 9) Preserve cooking settings, invalidate topology-dependent physics caches and recompute UV metrics.
        int flagsSize = version[0] > 2022 || (version[0] == 2022 && version[1] >= 1) ? 8 : 4;
        outMs.Write(br.ReadBytes(flagsSize));
        foreach (string field in new[] { "m_BakedConvexCollisionMesh", "m_BakedTriangleCollisionMesh" })
        {
            int length = br.ReadInt32();
            inMs.Position += length;
            AlignReader4(inMs);
            WriteGeometryField(outMs, field, replacement, packed.Skin, isBigEndian);
        }
        inMs.Position += 8;
        AlignReader4(inMs);
        WriteGeometryField(outMs, "m_MeshMetrics[0]", replacement, packed.Skin, isBigEndian);
        WriteGeometryField(outMs, "m_MeshMetrics[1]", replacement, packed.Skin, isBigEndian);

        // 10) m_StreamData
        bool offsetIs64 = version[0] >= 2020;
        if (offsetIs64) _ = br.ReadUInt64(); else _ = br.ReadUInt32();
        _ = br.ReadUInt32(); // size
        int oldPathLen = br.ReadInt32();
        inMs.Position += oldPathLen;
        AlignReader4(inMs);

        if (offsetIs64) EndianWriteHelper.WriteUInt64(outMs, streamOffset, isBigEndian);
        else EndianWriteHelper.WriteUInt32(outMs, checked((uint)streamOffset), isBigEndian);
        EndianWriteHelper.WriteUInt32(outMs, streamSize, isBigEndian);
        EndianWriteHelper.WriteAlignedString(outMs, streamPath, isBigEndian);

        // 11) Unity 6000.2+ m_MeshLodInfo
        if (version[0] > 6000 || (version[0] == 6000 && version[1] >= 2))
        {
            inMs.Position += 8; // slope + bias
            AlignReader4(inMs);
            _ = br.ReadInt32(); // numLevels
            AlignReader4(inMs);
            int lodSubs = br.ReadInt32();
            for (int s = 0; s < lodSubs; s++)
            {
                int levels = br.ReadInt32();
                inMs.Position += (long)levels * 8;
                AlignReader4(inMs);
            }
            AlignReader4(inMs);
            WriteDefaultMeshLodInfo(outMs, replacement.SubMeshes.Length, isBigEndian);
        }

        if (inMs.Position != objBytes.Length)
        {
            throw new InvalidDataException($"Unsupported Mesh binary tail ({objBytes.Length - inMs.Position} unconsumed bytes).");
        }

        return outMs.ToArray();
    }

    private static void SkipCompressedMeshBinary(EndianBinaryReader br, Stream ms)
    {
        SkipPackedFloatVector(br, ms); // m_Vertices
        SkipPackedFloatVector(br, ms); // m_UV
        SkipPackedFloatVector(br, ms); // m_Normals
        SkipPackedFloatVector(br, ms); // m_Tangents
        SkipPackedIntVector(br, ms);   // m_Weights
        SkipPackedIntVector(br, ms);   // m_NormalSigns
        SkipPackedIntVector(br, ms);   // m_TangentSigns
        SkipPackedFloatVector(br, ms); // m_FloatColors
        SkipPackedIntVector(br, ms);   // m_BoneIndices
        SkipPackedIntVector(br, ms);   // m_Triangles
        _ = br.ReadUInt32();           // m_UVInfo
    }

    private static void SkipPackedFloatVector(EndianBinaryReader br, Stream ms)
    {
        _ = br.ReadUInt32(); // m_NumItems
        _ = br.ReadSingle(); // m_Range
        _ = br.ReadSingle(); // m_Start
        int len = br.ReadInt32();
        ms.Position += len;
        AlignReader4(ms);
        _ = br.ReadByte(); // m_BitSize
        AlignReader4(ms);
    }

    private static void SkipPackedIntVector(EndianBinaryReader br, Stream ms)
    {
        _ = br.ReadUInt32(); // m_NumItems
        int len = br.ReadInt32();
        ms.Position += len;
        AlignReader4(ms);
        _ = br.ReadByte(); // m_BitSize
        AlignReader4(ms);
    }

    private static void WriteEmptyCompressedMesh(Stream outMs, bool isBigEndian)
    {
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_Vertices
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_UV
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_Normals
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_Tangents
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_Weights
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_NormalSigns
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_TangentSigns
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_FloatColors
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_BoneIndices
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_Triangles
        EndianWriteHelper.WriteUInt32(outMs, 0, isBigEndian); // m_UVInfo
    }

    private static void WriteEmptyPackedFloatVector(Stream outMs, bool isBigEndian)
    {
        EndianWriteHelper.WriteUInt32(outMs, 0, isBigEndian); // m_NumItems
        EndianWriteHelper.WriteSingle(outMs, 0f, isBigEndian); // m_Range
        EndianWriteHelper.WriteSingle(outMs, 0f, isBigEndian); // m_Start
        EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);  // m_Data size
        outMs.WriteByte(0);                                    // m_BitSize
        EndianWriteHelper.WriteAlign4(outMs);
    }

    private static void WriteEmptyPackedIntVector(Stream outMs, bool isBigEndian)
    {
        EndianWriteHelper.WriteUInt32(outMs, 0, isBigEndian); // m_NumItems
        EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);  // m_Data size
        outMs.WriteByte(0);                                    // m_BitSize
        EndianWriteHelper.WriteAlign4(outMs);
    }

    private static void WriteSubMeshes(Stream outMs, MeshReplacementSpec spec, uint bytesPerIndex, bool isBigEndian)
    {
        EndianWriteHelper.WriteInt32(outMs, spec.SubMeshes.Length, isBigEndian);
        foreach (var sub in spec.SubMeshes)
        {
            EndianWriteHelper.WriteUInt32(outMs, checked(sub.FirstIndex * bytesPerIndex), isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, sub.IndexCount, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, (int)GfxPrimitiveType.Triangles, isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian); // baseVertex
            EndianWriteHelper.WriteUInt32(outMs, sub.FirstVertex, isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, sub.VertexCount, isBigEndian);
            WriteAabb(outMs, sub.LocalAabbCenter, sub.LocalAabbExtent, isBigEndian);
        }
    }

    private static void WriteDefaultMeshLodInfo(Stream outMs, int subMeshCount, bool isBigEndian)
    {
        EndianWriteHelper.WriteSingle(outMs, 0f, isBigEndian); // m_LodSlope
        EndianWriteHelper.WriteSingle(outMs, 0f, isBigEndian); // m_LodBias
        EndianWriteHelper.WriteInt32(outMs, 1, isBigEndian);   // m_NumLevels
        EndianWriteHelper.WriteInt32(outMs, subMeshCount, isBigEndian);
        for (int s = 0; s < subMeshCount; s++)
        {
            EndianWriteHelper.WriteInt32(outMs, 1, isBigEndian); // 1 level
            EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian);
        }
    }

    private static void WriteAabb(Stream outMs, Vector3 center, Vector3 extent, bool isBigEndian)
    {
        EndianWriteHelper.WriteSingle(outMs, center.X, isBigEndian);
        EndianWriteHelper.WriteSingle(outMs, center.Y, isBigEndian);
        EndianWriteHelper.WriteSingle(outMs, center.Z, isBigEndian);
        EndianWriteHelper.WriteSingle(outMs, extent.X, isBigEndian);
        EndianWriteHelper.WriteSingle(outMs, extent.Y, isBigEndian);
        EndianWriteHelper.WriteSingle(outMs, extent.Z, isBigEndian);
    }

    private static void ValidateReplacement(MeshReplacementSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.VertexCount <= 0 || spec.Positions.Length != spec.VertexCount * 3)
        {
            throw new ArgumentException("Mesh replacement must have valid positive vertex count and matching positions.", nameof(spec));
        }
        if (spec.Indices.Length < 3 || spec.Indices.Length % 3 != 0)
        {
            throw new ArgumentException("Mesh replacement indices must be a non-empty multiple of 3.", nameof(spec));
        }
        if (spec.SubMeshes.Length == 0)
        {
            throw new ArgumentException("Mesh replacement must define at least one SubMesh.", nameof(spec));
        }
        MeshPayloadBuilder.Validate(spec);
    }

    private static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
            return false;
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static bool AllowBigEndianForFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        string fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
            return false;
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < 12)
            return false;
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        return AllowBigEndianForHeader(header);
    }

    private static void AlignReader4(Stream s)
    {
        long mod = s.Position & 3;
        if (mod != 0) s.Position += 4 - mod;
    }

    private static void AlignOutputIfNeeded(Stream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0) EndianWriteHelper.WriteAlign4(outMs);
    }
}

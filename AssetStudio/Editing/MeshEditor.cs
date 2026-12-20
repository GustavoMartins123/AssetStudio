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
/// (e.g. reimported edited <c>.glb</c>/<c>.gltf</c> via <see cref="GltfMeshImporter"/>) across legacy and modern
/// standalone SerializedFiles (Unity 3.5-7000.0, LE/BE) and UnityFS/UnityWeb/UnityRaw bundles, supporting both
/// inline vertex data and streamed <c>.resS</c> buffers with full read-back verification.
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
        UnityFsCompressionMode compression) =>
        WriteBundleEditedCopy(
            sourceBundlePath,
            serializedEntryName,
            pathId,
            replacement,
            outputBundlePath,
            (UnityFsCompressionMode?)compression);

    public static MeshEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        MeshReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode? compression = null)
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
            var repack = UnityFsEditEntries.RepackStreaming(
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
                var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
                if (!profile.HasMeshVertexData)
                {
                    throw new NotSupportedException(
                        $"Mesh editing requires Unity 3.5 or newer with explicit m_VertexData (got Unity {ctx.SerializedFile.unityVersion}).");
                }
                ValidateSpecForProfile(replacement, profile);

                bool isBigEndian = ValidateEndianness(ctx.SerializedFile);
                byte[] objBytes = ctx.ReadTargetObjectBytes();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                if (replacement.Use32BitIndices && !profile.HasMeshIndexFormat)
                {
                    throw new NotSupportedException(
                        $"32-bit mesh index buffers (> {ushort.MaxValue} vertices) require Unity 2017.3 or newer (got Unity {ctx.SerializedFile.unityVersion}).");
                }
                if (hasTypeTree && replacement.Use32BitIndices && !TypeTreeHasTopLevelField(typeTree!, "m_IndexFormat"))
                {
                    throw new NotSupportedException(
                        $"Target Mesh TypeTree omits m_IndexFormat and cannot represent 32-bit index buffers (> {ushort.MaxValue} vertices).");
                }

                Mesh currentMesh = InspectMesh(ctx.SerializedFile, localInfo, objBytes, isBigEndian);

                if (replacement.WriteToStreamedResS == false && replacement.ResSFileName != null)
                    throw new InvalidDataException("An inline mesh cannot specify a .resS destination.");
                if (!profile.HasMeshStreamData && (replacement.WriteToStreamedResS == true || replacement.ResSFileName != null))
                {
                    throw new NotSupportedException(
                        $"Streamed mesh .resS buffers require Unity 2018.3 or newer (got Unity {ctx.SerializedFile.unityVersion}).");
                }

                bool existingStreamed = profile.HasMeshStreamData
                    && !string.IsNullOrEmpty(currentMesh.m_StreamData?.path)
                    && currentMesh.m_StreamData.size > 0;
                bool useStreamed = profile.HasMeshStreamData
                    && (replacement.WriteToStreamedResS ?? (existingStreamed || replacement.ResSFileName != null));
                localStreamed = useStreamed;

                PackedVertexPayload packed = BuildPackedVertexPayload(
                    replacement, currentMesh, profile, ctx.FileStream, ctx.SerializedFile, ctx.Objects, ctx.TargetInfo, isBigEndian);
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
                    ? RewriteMeshByTypeTree(ctx.SerializedFile, localInfo, typeTree!, profile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian)
                    : RewriteMeshBinary(ctx.SerializedFile, profile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian);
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
                var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
                if (!profile.HasMeshVertexData)
                {
                    throw new NotSupportedException(
                        $"Mesh editing requires Unity 3.5 or newer with explicit m_VertexData (got Unity {ctx.SerializedFile.unityVersion}).");
                }
                ValidateSpecForProfile(replacement, profile);

                bool isBigEndian = ValidateEndianness(ctx.SerializedFile);
                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                if (replacement.Use32BitIndices && !profile.HasMeshIndexFormat)
                {
                    throw new NotSupportedException(
                        $"32-bit mesh index buffers (> {ushort.MaxValue} vertices) require Unity 2017.3 or newer (got Unity {ctx.SerializedFile.unityVersion}).");
                }
                if (hasTypeTree && replacement.Use32BitIndices && !TypeTreeHasTopLevelField(typeTree!, "m_IndexFormat"))
                {
                    throw new NotSupportedException(
                        $"Target Mesh TypeTree omits m_IndexFormat and cannot represent 32-bit index buffers (> {ushort.MaxValue} vertices).");
                }

                Mesh currentMesh = InspectMesh(ctx.SerializedFile, localInfo, objBytes, isBigEndian);

                if (replacement.WriteToStreamedResS == false && replacement.ResSFileName != null)
                    throw new InvalidDataException("An inline mesh cannot specify a .resS destination.");
                if (!profile.HasMeshStreamData && (replacement.WriteToStreamedResS == true || replacement.ResSFileName != null))
                {
                    throw new NotSupportedException(
                        $"Streamed mesh .resS buffers require Unity 2018.3 or newer (got Unity {ctx.SerializedFile.unityVersion}).");
                }

                bool existingStreamed = profile.HasMeshStreamData
                    && !string.IsNullOrEmpty(currentMesh.m_StreamData?.path)
                    && currentMesh.m_StreamData.size > 0;
                bool useStreamed = profile.HasMeshStreamData
                    && (replacement.WriteToStreamedResS ?? (existingStreamed || replacement.ResSFileName != null));
                localStreamed = useStreamed;

                PackedVertexPayload packed;
                using (var cabMs = new ReadOnlyMemoryStream(ctx.FileBytes))
                {
                    packed = BuildPackedVertexPayload(replacement, currentMesh, profile, cabMs, ctx.SerializedFile, ctx.Objects, ctx.TargetInfo, isBigEndian);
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
                    ? RewriteMeshByTypeTree(ctx.SerializedFile, localInfo, typeTree!, profile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian)
                    : RewriteMeshBinary(ctx.SerializedFile, profile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath, isBigEndian);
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
        UnityFormatProfile profile,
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
            int nodeIdx = i;
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_SubMeshes":
                    {
                        bool hasTriangleCount = profile.HasMeshSubMeshTriangleCount;
                        bool hasBaseVertex = profile.HasMeshSubMeshBaseVertex;
                        if (TryGetArrayElementNodeIndex(nodes, nextSibling, nodeIdx, out int subElemIdx))
                        {
                            hasTriangleCount = FindDirectChild(nodes, nextSibling, subElemIdx, "triangleCount") >= 0;
                            hasBaseVertex = FindDirectChild(nodes, nextSibling, subElemIdx, "baseVertex") >= 0;
                        }
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteSubMeshes(outMs, replacement, bytesPerIndex, hasTriangleCount, hasBaseVertex, isBigEndian);
                        AlignOutputIfNeeded(outMs, node);
                        break;
                    }

                case "m_Shapes":
                    {
                        if (nodeIdx + 1 < nodes.Count && nodes[nodeIdx + 1].m_Type == "Array")
                        {
                            bool perElemAlign = MeshBlendShapeHasElementAlign(nodes, nextSibling, nodeIdx);
                            bool arrayAlign = (node.m_MetaFlag & 0x4000) != 0
                                || (nodes[nodeIdx + 1].m_MetaFlag & 0x4000) != 0;
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                            WriteShapesV41Headers(outMs, replacement, perElemAlign, isBigEndian, arrayAlign);
                        }
                        else if (FindDirectChild(nodes, nextSibling, nodeIdx, "channels") >= 0)
                        {
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                            WriteShapesV43(outMs, replacement, isBigEndian);
                            AlignOutputIfNeeded(outMs, node);
                        }
                        else
                        {
                            int shapesChildIdx = FindDirectChild(nodes, nextSibling, nodeIdx, "shapes");
                            if (shapesChildIdx < 0) shapesChildIdx = FindDirectChild(nodes, nextSibling, nodeIdx, "m_Shapes");
                            int vertsChildIdx = FindDirectChild(nodes, nextSibling, nodeIdx, "vertices");
                            if (vertsChildIdx < 0) vertsChildIdx = FindDirectChild(nodes, nextSibling, nodeIdx, "m_ShapeVertices");
                            bool perElemAlign = shapesChildIdx >= 0 && MeshBlendShapeHasElementAlign(nodes, nextSibling, shapesChildIdx);
                            bool shapesArrayAlign = shapesChildIdx < 0
                                || (nodes[shapesChildIdx].m_MetaFlag & 0x4000) != 0
                                || (shapesChildIdx + 1 < nodes.Count && nodes[shapesChildIdx + 1].m_Type == "Array"
                                    && (nodes[shapesChildIdx + 1].m_MetaFlag & 0x4000) != 0);
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                            if (vertsChildIdx >= 0 && shapesChildIdx >= 0 && vertsChildIdx < shapesChildIdx)
                            {
                                WriteShapesV41Vertices(outMs, replacement, isBigEndian);
                                WriteShapesV41Headers(outMs, replacement, perElemAlign, isBigEndian, shapesArrayAlign);
                            }
                            else
                            {
                                WriteShapesV41Combined(outMs, replacement, perElemAlign, isBigEndian, shapesArrayAlign);
                            }
                            AlignOutputIfNeeded(outMs, node);
                        }
                        break;
                    }

                case "m_ShapeVertices":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteShapesV41Vertices(outMs, replacement, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_BindPose":
                case "m_BoneNameHashes":
                case "m_RootBoneNameHash":
                case "m_BonesAABB":
                case "m_VariableBoneCountWeights":
                case "m_Skin":
                case "m_BakedConvexCollisionMesh":
                case "m_BakedTriangleCollisionMesh":
                case "m_MeshMetrics[0]":
                case "m_MeshMetrics[1]":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteGeometryField(outMs, node.m_Name, replacement, packed.Skin, profile, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_MeshCompression":
                case "m_StreamCompression":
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
                            || (nodeIdx + 1 < nodes.Count && nodes[nodeIdx + 1].m_Type == "Array" && (nodes[nodeIdx + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        EndianWriteHelper.WriteInt32(outMs, indexBytes.Length, isBigEndian);
                        outMs.Write(indexBytes);
                        if (arrAlign) EndianWriteHelper.WriteAlign4(outMs);
                        break;
                    }

                case "m_VertexData":
                    WriteVertexDataFromTypeTree(
                        nodes,
                        nextSibling,
                        reader,
                        ref i,
                        outMs,
                        profile,
                        replacement.VertexCount,
                        packed.Channels,
                        packed.Layout.Streams,
                        inlineVertexBytes,
                        isBigEndian);
                    break;

                case "m_CompressedMesh":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteEmptyCompressedMeshFromTypeTree(nodes, nextSibling, nodeIdx, outMs, profile, isBigEndian);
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
        UnityFormatProfile profile,
        int vertexCount,
        ChannelInfo[] channels,
        IReadOnlyList<MeshVertexStreamLayout> streams,
        byte[] inlineVertexBytes,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        uint currentChannels = ComputeCurrentChannelsMask(streams);
        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            int childIdx = c;
            switch (child.m_Name)
            {
                case "m_CurrentChannels":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteUInt32(outMs, currentChannels, isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;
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
                case "m_Streams":
                    {
                        bool isV3Stream = profile.Major < 4;
                        if (TryGetArrayElementNodeIndex(nodes, nextSibling, childIdx, out int streamElemIdx))
                        {
                            isV3Stream = FindDirectChild(nodes, nextSibling, streamElemIdx, "align") >= 0;
                        }
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        EndianWriteHelper.WriteInt32(outMs, streams.Count, isBigEndian);
                        for (int s = 0; s < streams.Count; s++)
                        {
                            if (isV3Stream) WriteStreamInfoV3(outMs, streams[s], isBigEndian);
                            else WriteStreamInfoV4(outMs, streams[s], isBigEndian);
                        }
                        AlignOutputIfNeeded(outMs, child);
                        break;
                    }
                case "m_Streams[0]":
                case "m_Streams[1]":
                case "m_Streams[2]":
                case "m_Streams[3]":
                    {
                        int streamIdx = child.m_Name[10] - '0';
                        bool isV3Stream = FindDirectChild(nodes, nextSibling, childIdx, "align") >= 0
                            || (FindDirectChild(nodes, nextSibling, childIdx, "dividerOp") < 0 && profile.Major < 4);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        var stream = streamIdx < streams.Count
                            ? streams[streamIdx]
                            : new MeshVertexStreamLayout(streamIdx, 0u, 0u, 0u, 0UL);
                        if (isV3Stream) WriteStreamInfoV3(outMs, stream, isBigEndian);
                        else WriteStreamInfoV4(outMs, stream, isBigEndian);
                        AlignOutputIfNeeded(outMs, child);
                        break;
                    }
                case "m_DataSize":
                    {
                        bool blobAlign = (child.m_MetaFlag & 0x4000) != 0
                            || (childIdx + 1 < nodes.Count && nodes[childIdx + 1].m_Type == "Array" && (nodes[childIdx + 1].m_MetaFlag & 0x4000) != 0);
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
                    {
                        EndianWriteHelper.WriteUInt64(outMs, offset, isBigEndian);
                    }
                    else
                    {
                        if (offset > uint.MaxValue)
                        {
                            throw new OverflowException(
                                $"StreamingInfo.offset ({offset}) exceeds 32-bit UInt32 limit ({uint.MaxValue}) required for Unity < 2020.");
                        }
                        EndianWriteHelper.WriteUInt32(outMs, (uint)offset, isBigEndian);
                    }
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
        UnityFormatProfile profile,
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
        using var inMs = new ReadOnlyMemoryStream(objBytes);
        using var br = new EndianBinaryReader(inMs, isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        using var outMs = new MemoryStream(objBytes.Length + inlineVertexBytes.Length + indexBytes.Length + 256);

        // 0) NoTarget EditorExtension prefix (m_ObjectHideFlags + 2 PPtrs matching Object/EditorExtension binary layout)
        int editorPrefix = GetBinaryEditorExtensionPrefixByteSize(profile);
        if (editorPrefix > 0)
        {
            outMs.Write(br.ReadBytes(editorPrefix));
        }

        // 1) m_Name (aligned string)
        int nameLen = br.ReadInt32();
        byte[] nameBytes = br.ReadBytes(nameLen);
        AlignReader4(inMs);
        EndianWriteHelper.WriteInt32(outMs, nameLen, isBigEndian);
        outMs.Write(nameBytes);
        EndianWriteHelper.WriteAlign4(outMs);

        // 2) m_SubMeshes (replace)
        int oldSubCount = br.ReadInt32();
        int subMeshByteSize = (profile.HasMeshSubMeshTriangleCount || profile.HasMeshSubMeshBaseVertex) ? 48 : 44;
        SkipChecked(inMs, checked((long)oldSubCount * subMeshByteSize));
        uint bytesPerIndex = replacement.Use32BitIndices ? 4u : 2u;
        WriteSubMeshes(
            outMs,
            replacement,
            bytesPerIndex,
            profile.HasMeshSubMeshTriangleCount,
            profile.HasMeshSubMeshBaseVertex,
            isBigEndian);

        // 3) m_Shapes (Unity 4.1+: 2-array layout on 4.1-4.2, 4-array layout on 4.3+)
        if (profile.HasMeshBlendShapes)
        {
            if (profile.HasMeshBlendShapesV43)
            {
                int bsVerts = br.ReadInt32();
                SkipChecked(inMs, checked((long)bsVerts * 40));
                int bsShapes = br.ReadInt32();
                SkipChecked(inMs, checked((long)bsShapes * 12));
                int bsChannels = br.ReadInt32();
                for (int i = 0; i < bsChannels; i++)
                {
                    int cLen = br.ReadInt32();
                    SkipChecked(inMs, cLen);
                    AlignReader4(inMs);
                    SkipChecked(inMs, 12); // nameHash + frameIndex + frameCount
                }
                int bsWeights = br.ReadInt32();
                SkipChecked(inMs, checked((long)bsWeights * 4));
                WriteShapesV43(outMs, replacement, isBigEndian);
            }
            else
            {
                int oldShapeCount = br.ReadInt32();
                for (int i = 0; i < oldShapeCount; i++)
                {
                    int sLen = br.ReadInt32();
                    SkipChecked(inMs, sLen);
                    if (sLen > 0) AlignReader4(inMs);
                    SkipChecked(inMs, 34); // firstVertex(4) + vertexCount(4) + aabbMinDelta(12) + aabbMaxDelta(12) + hasNormals(1) + hasTangents(1)
                }
                AlignReader4(inMs);
                int oldShapeVerts = br.ReadInt32();
                SkipChecked(inMs, checked((long)oldShapeVerts * 40));
                WriteShapesV41Combined(outMs, replacement, perElementAlign: false, isBigEndian);
            }
        }

        // 4) m_BindPose, m_BoneNameHashes, m_RootBoneNameHash (Unity 4.3+)
        if (profile.HasMeshBindPoseHashes)
        {
            int bindPoseCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)bindPoseCount * 64));
            int boneHashCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)boneHashCount * 4));
            _ = br.ReadUInt32(); // rootBoneNameHash
            WriteGeometryField(outMs, "m_BindPose", replacement, packed.Skin, profile, isBigEndian);
            WriteGeometryField(outMs, "m_BoneNameHashes", replacement, packed.Skin, profile, isBigEndian);
            WriteGeometryField(outMs, "m_RootBoneNameHash", replacement, packed.Skin, profile, isBigEndian);
        }

        // 5) m_BonesAABB + m_VariableBoneCountWeights (Unity 2019.1+)
        if (profile.HasMeshBonesAabb)
        {
            int bonesAabbCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)bonesAabbCount * 24));
            int varWeightsCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)varWeightsCount * 4));
            WriteGeometryField(outMs, "m_BonesAABB", replacement, packed.Skin, profile, isBigEndian);
            WriteGeometryField(outMs, "m_VariableBoneCountWeights", replacement, packed.Skin, profile, isBigEndian);
        }

        // 6) Compression & flags
        byte originalMeshCompression = br.ReadByte();
        outMs.WriteByte(0); // m_MeshCompression = Off
        if (profile.Major >= 4)
        {
            if (profile.HasMeshStreamCompression)
            {
                _ = br.ReadByte();
                outMs.WriteByte(0); // m_StreamCompression = Off
            }
            outMs.WriteByte(br.ReadByte()); // m_IsReadable
            outMs.WriteByte(br.ReadByte()); // m_KeepVertices
            outMs.WriteByte(br.ReadByte()); // m_KeepIndices
        }
        AlignReader4(inMs);
        EndianWriteHelper.WriteAlign4(outMs);

        // 7) Tuanjie extra mesh data between m_KeepIndices and m_IndexFormat
        if (profile.IsTuanjie)
        {
            long tjStart = inMs.Position;
            SkipTuanjieMeshExtraData(br, inMs);
            long tjEnd = inMs.Position;
            outMs.Write(objBytes, checked((int)tjStart), checked((int)(tjEnd - tjStart)));
        }

        // 8) m_IndexFormat & m_IndexBuffer
        if (HasBinaryIndexFormat(profile, file.buildType, originalMeshCompression))
        {
            _ = br.ReadInt32();
        }
        if (profile.HasMeshIndexFormat)
        {
            EndianWriteHelper.WriteInt32(outMs, replacement.Use32BitIndices ? 1 : 0, isBigEndian);
        }
        int oldIdxSize = br.ReadInt32();
        SkipChecked(inMs, oldIdxSize);
        AlignReader4(inMs);
        EndianWriteHelper.WriteInt32(outMs, indexBytes.Length, isBigEndian);
        outMs.Write(indexBytes);
        EndianWriteHelper.WriteAlign4(outMs);

        // 9) Top-level m_Skin (< 2018.2) and legacy m_BindPose (3.5-4.2)
        if (profile.HasMeshTopLevelSkin)
        {
            int oldSkinCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)oldSkinCount * 32));
            WriteTopLevelSkin(outMs, replacement, packed.Skin, isBigEndian);
        }
        if (!profile.HasMeshBindPoseHashes)
        {
            int oldBindPoseCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)oldBindPoseCount * 64));
            WriteGeometryField(outMs, "m_BindPose", replacement, packed.Skin, profile, isBigEndian);
        }

        // 10) m_VertexData
        if (profile.HasMeshCurrentChannels)
        {
            _ = br.ReadUInt32(); // old m_CurrentChannels
        }
        _ = br.ReadUInt32(); // old m_VertexCount
        if (profile.Major >= 4)
        {
            int oldChanCount = br.ReadInt32();
            SkipChecked(inMs, checked((long)oldChanCount * 4));
        }
        if (profile.HasMeshStreams)
        {
            if (profile.Major < 4)
            {
                SkipChecked(inMs, 4L * 16L);
            }
            else
            {
                int oldStreamCount = br.ReadInt32();
                SkipChecked(inMs, checked((long)oldStreamCount * 12));
            }
        }
        int oldDataLen = br.ReadInt32();
        SkipChecked(inMs, oldDataLen);
        AlignReader4(inMs);

        if (profile.HasMeshCurrentChannels)
        {
            EndianWriteHelper.WriteUInt32(outMs, ComputeCurrentChannelsMask(packed.Layout.Streams), isBigEndian);
        }
        EndianWriteHelper.WriteUInt32(outMs, checked((uint)replacement.VertexCount), isBigEndian);
        if (profile.Major >= 4)
        {
            EndianWriteHelper.WriteInt32(outMs, packed.Channels.Length, isBigEndian);
            foreach (var ch in packed.Channels)
            {
                outMs.WriteByte(ch.stream);
                outMs.WriteByte(ch.offset);
                outMs.WriteByte(ch.format);
                outMs.WriteByte(ch.SerializedDimension);
            }
        }
        if (profile.HasMeshStreams)
        {
            if (profile.Major < 4)
            {
                for (int s = 0; s < 4; s++)
                {
                    var st = s < packed.Layout.Streams.Count
                        ? packed.Layout.Streams[s]
                        : new MeshVertexStreamLayout(s, 0u, 0u, 0u, 0UL);
                    WriteStreamInfoV3(outMs, st, isBigEndian);
                }
            }
            else
            {
                EndianWriteHelper.WriteInt32(outMs, packed.Layout.Streams.Count, isBigEndian);
                foreach (var st in packed.Layout.Streams)
                {
                    WriteStreamInfoV4(outMs, st, isBigEndian);
                }
            }
        }
        EndianWriteHelper.WriteInt32(outMs, inlineVertexBytes.Length, isBigEndian);
        if (inlineVertexBytes.Length > 0)
        {
            outMs.Write(inlineVertexBytes);
        }
        EndianWriteHelper.WriteAlign4(outMs);

        // 11) Skip old m_CompressedMesh and write empty m_CompressedMesh
        SkipCompressedMeshBinary(br, inMs, profile);
        WriteEmptyCompressedMesh(outMs, profile, isBigEndian);

        // 12) m_LocalAABB
        SkipChecked(inMs, 24);
        WriteAabb(outMs, replacement.LocalAabbCenter, replacement.LocalAabbExtent, isBigEndian);

        // 13) Preserve usage/cooking settings, invalidate topology-dependent physics caches and recompute UV metrics.
        if (profile.Format < SerializedFileFormatVersion.SharedTypeTrees)
        {
            outMs.Write(br.ReadBytes(4)); // m_MeshUsageFlags
        }
        if (profile.VersionAtLeast(2022, 1))
        {
            outMs.Write(br.ReadBytes(4)); // m_CookingOptions
            if (profile.Format >= SerializedFileFormatVersion.SharedTypeTrees)
            {
                outMs.Write(br.ReadBytes(2)); // m_PreBakeConvexCollisionMesh + m_PreBakeTriangleCollisionMesh
                AlignReader4(inMs);
                EndianWriteHelper.WriteAlign4(outMs);
            }
        }
        if (profile.HasMeshBakedCollision)
        {
            foreach (string field in new[] { "m_BakedConvexCollisionMesh", "m_BakedTriangleCollisionMesh" })
            {
                int length = br.ReadInt32();
                SkipChecked(inMs, length);
                AlignReader4(inMs);
                WriteGeometryField(outMs, field, replacement, packed.Skin, profile, isBigEndian);
            }
        }
        if (profile.HasMeshMetrics)
        {
            SkipChecked(inMs, 8);
            WriteGeometryField(outMs, "m_MeshMetrics[0]", replacement, packed.Skin, profile, isBigEndian);
            WriteGeometryField(outMs, "m_MeshMetrics[1]", replacement, packed.Skin, profile, isBigEndian);
        }

        // 14) m_StreamData (Unity 2018.3+)
        if (profile.HasMeshStreamData)
        {
            AlignReader4(inMs);
            EndianWriteHelper.WriteAlign4(outMs);
            bool offsetIs64 = profile.HasStreamingInfo64BitOffset;
            if (offsetIs64) _ = br.ReadUInt64(); else _ = br.ReadUInt32();
            _ = br.ReadUInt32(); // size
            int oldPathLen = br.ReadInt32();
            SkipChecked(inMs, oldPathLen);
            AlignReader4(inMs);

            if (offsetIs64)
            {
                EndianWriteHelper.WriteUInt64(outMs, streamOffset, isBigEndian);
            }
            else
            {
                if (streamOffset > uint.MaxValue)
                {
                    throw new OverflowException(
                        $"StreamingInfo.offset ({streamOffset}) exceeds 32-bit UInt32 limit ({uint.MaxValue}) required for Unity < 2020.");
                }
                EndianWriteHelper.WriteUInt32(outMs, (uint)streamOffset, isBigEndian);
            }
            EndianWriteHelper.WriteUInt32(outMs, streamSize, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, streamPath, isBigEndian);
        }

        // 15) Tuanjie tail booleans
        if (profile.IsTuanjie && inMs.Length - inMs.Position >= 2)
        {
            outMs.Write(br.ReadBytes(2));
            AlignReader4(inMs);
            EndianWriteHelper.WriteAlign4(outMs);
        }

        // 16) Unity 6000.2+ m_MeshLodInfo
        if (profile.VersionAtLeast(6000, 2))
        {
            SkipChecked(inMs, 8); // slope + bias
            AlignReader4(inMs);
            _ = br.ReadInt32(); // numLevels
            AlignReader4(inMs);
            int lodSubs = br.ReadInt32();
            for (int s = 0; s < lodSubs; s++)
            {
                int levels = br.ReadInt32();
                SkipChecked(inMs, checked((long)levels * 8));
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

    private static int GetBinaryEditorExtensionPrefixByteSize(UnityFormatProfile profile) =>
        profile.Platform == BuildTarget.NoTarget
            ? 4 + (2 * profile.PPtrByteSize)
            : 0;

    private static bool HasBinaryIndexFormat(UnityFormatProfile profile, BuildType? buildType, byte meshCompression) =>
        profile.VersionAtLeast(2017, 4)
        || (profile.Major == 2017 && profile.Minor == 3 && profile.Patch == 1 && buildType?.IsPatch == true)
        || (profile.Major == 2017 && profile.Minor == 3 && meshCompression == 0);

    private static uint ComputeCurrentChannelsMask(IReadOnlyList<MeshVertexStreamLayout> streams)
    {
        uint mask = 0;
        for (int i = 0; i < streams.Count; i++)
        {
            mask |= streams[i].ChannelMask;
        }
        return mask;
    }

    private static void WriteStreamInfoV3(Stream outMs, MeshVertexStreamLayout stream, bool isBigEndian)
    {
        EndianWriteHelper.WriteUInt32(outMs, stream.ChannelMask, isBigEndian);
        EndianWriteHelper.WriteUInt32(outMs, stream.Offset, isBigEndian);
        EndianWriteHelper.WriteUInt32(outMs, stream.Stride, isBigEndian);
        EndianWriteHelper.WriteUInt32(outMs, stream.Stride > 0 ? 4u : 0u, isBigEndian);
    }

    private static void WriteStreamInfoV4(Stream outMs, MeshVertexStreamLayout stream, bool isBigEndian)
    {
        EndianWriteHelper.WriteUInt32(outMs, stream.ChannelMask, isBigEndian);
        EndianWriteHelper.WriteUInt32(outMs, stream.Offset, isBigEndian);
        outMs.WriteByte(checked((byte)stream.Stride));
        outMs.WriteByte(0); // dividerOp
        EndianWriteHelper.WriteUInt16(outMs, 0, isBigEndian); // frequency
    }

    private static void SkipTuanjieMeshExtraData(EndianBinaryReader br, Stream ms)
    {
        SkipChecked(ms, 24);
        _ = br.ReadByte();
        AlignReader4(ms);
        int facetCount = br.ReadInt32();
        for (int i = 0; i < facetCount; i++)
        {
            SkipChecked(ms, 48);
            _ = br.ReadByte();
            AlignReader4(ms);
        }

        SkipChecked(ms, 28);
        _ = br.ReadByte();
        AlignReader4(ms);
        int lodCount = br.ReadInt32();
        for (int i = 0; i < lodCount; i++)
        {
            SkipChecked(ms, 44);
            int brickIdsCount = br.ReadInt32();
            SkipChecked(ms, checked((long)brickIdsCount * 4));
            int brickDataCount = br.ReadInt32();
            SkipChecked(ms, brickDataCount);
            AlignReader4(ms);
        }
        AlignReader4(ms);

        _ = br.ReadInt32();
        int rootPageSize = br.ReadInt32();
        SkipChecked(ms, rootPageSize);
        AlignReader4(ms);

        int hierarchyNodeCount = br.ReadInt32();
        SkipChecked(ms, checked((long)hierarchyNodeCount * TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize));
        int pageStreamingInfoCount = br.ReadInt32();
        SkipChecked(ms, checked((long)pageStreamingInfoCount * TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize));
        int depIndicesCount = br.ReadInt32();
        SkipChecked(ms, checked((long)depIndicesCount * 4));
        int streamableClusterSize = br.ReadInt32();
        SkipChecked(ms, streamableClusterSize);
        AlignReader4(ms);
    }

    private static void SkipCompressedMeshBinary(EndianBinaryReader br, Stream ms, UnityFormatProfile profile)
    {
        SkipPackedFloatVector(br, ms); // m_Vertices
        SkipPackedFloatVector(br, ms); // m_UV
        if (profile.Major < 5)
        {
            SkipPackedFloatVector(br, ms); // m_BindPoses
        }
        SkipPackedFloatVector(br, ms); // m_Normals
        SkipPackedFloatVector(br, ms); // m_Tangents
        SkipPackedIntVector(br, ms);   // m_Weights
        SkipPackedIntVector(br, ms);   // m_NormalSigns
        SkipPackedIntVector(br, ms);   // m_TangentSigns
        if (profile.Major >= 5)
        {
            SkipPackedFloatVector(br, ms); // m_FloatColors
        }
        SkipPackedIntVector(br, ms);   // m_BoneIndices
        SkipPackedIntVector(br, ms);   // m_Triangles
        if (profile.VersionAtLeast(3, 5))
        {
            if (profile.Major < 5)
            {
                SkipPackedIntVector(br, ms); // m_Colors
            }
            else
            {
                _ = br.ReadUInt32(); // m_UVInfo
            }
        }
    }

    private static void SkipPackedFloatVector(EndianBinaryReader br, Stream ms)
    {
        _ = br.ReadUInt32(); // m_NumItems
        _ = br.ReadSingle(); // m_Range
        _ = br.ReadSingle(); // m_Start
        int len = br.ReadInt32();
        SkipChecked(ms, len);
        AlignReader4(ms);
        _ = br.ReadByte(); // m_BitSize
        AlignReader4(ms);
    }

    private static void SkipPackedIntVector(EndianBinaryReader br, Stream ms)
    {
        _ = br.ReadUInt32(); // m_NumItems
        int len = br.ReadInt32();
        SkipChecked(ms, len);
        AlignReader4(ms);
        _ = br.ReadByte(); // m_BitSize
        AlignReader4(ms);
    }

    private static void WriteEmptyCompressedMesh(Stream outMs, UnityFormatProfile profile, bool isBigEndian)
    {
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_Vertices
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_UV
        if (profile.Major < 5)
        {
            WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_BindPoses
        }
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_Normals
        WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_Tangents
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_Weights
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_NormalSigns
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_TangentSigns
        if (profile.Major >= 5)
        {
            WriteEmptyPackedFloatVector(outMs, isBigEndian); // m_FloatColors
        }
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_BoneIndices
        WriteEmptyPackedIntVector(outMs, isBigEndian);   // m_Triangles
        if (profile.VersionAtLeast(3, 5))
        {
            if (profile.Major < 5)
            {
                WriteEmptyPackedIntVector(outMs, isBigEndian); // m_Colors
            }
            else
            {
                EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian); // m_UVInfo
            }
        }
    }

    private static void WriteEmptyCompressedMeshFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int nodeIndex,
        Stream outMs,
        UnityFormatProfile profile,
        bool isBigEndian)
    {
        int end = nextSibling[nodeIndex];
        if (nodeIndex + 1 >= end)
        {
            WriteEmptyCompressedMesh(outMs, profile, isBigEndian);
            return;
        }

        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Type)
            {
                case "PackedFloatVector":
                    WriteEmptyPackedFloatVector(outMs, isBigEndian);
                    break;
                case "PackedIntVector":
                    WriteEmptyPackedIntVector(outMs, isBigEndian);
                    break;
                case "PackedBitVector":
                    if (FindDirectChild(nodes, nextSibling, c, "m_Range") >= 0)
                    {
                        WriteEmptyPackedFloatVector(outMs, isBigEndian);
                    }
                    else
                    {
                        WriteEmptyPackedIntVector(outMs, isBigEndian);
                    }
                    break;
                case "unsigned int":
                case "UInt32":
                    EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian);
                    break;
                default:
                    throw new NotSupportedException(
                        $"Unsupported CompressedMesh TypeTree field '{child.m_Name}' of type '{child.m_Type}'.");
            }
            AlignOutputIfNeeded(outMs, child);
            c = nextSibling[c] - 1;
        }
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

    private static void WriteSubMeshes(
        Stream outMs,
        MeshReplacementSpec spec,
        uint bytesPerIndex,
        bool hasTriangleCount,
        bool hasBaseVertex,
        bool isBigEndian)
    {
        EndianWriteHelper.WriteInt32(outMs, spec.SubMeshes.Length, isBigEndian);
        foreach (var sub in spec.SubMeshes)
        {
            EndianWriteHelper.WriteUInt32(outMs, checked(sub.FirstIndex * bytesPerIndex), isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, sub.IndexCount, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, (int)GfxPrimitiveType.Triangles, isBigEndian);
            if (hasTriangleCount)
            {
                EndianWriteHelper.WriteUInt32(outMs, sub.IndexCount / 3u, isBigEndian);
            }
            if (hasBaseVertex)
            {
                EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian); // baseVertex
            }
            EndianWriteHelper.WriteUInt32(outMs, sub.FirstVertex, isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, sub.VertexCount, isBigEndian);
            WriteAabb(outMs, sub.LocalAabbCenter, sub.LocalAabbExtent, isBigEndian);
        }
    }

    private static bool TypeTreeHasTopLevelField(TypeTree typeTree, string fieldName)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        for (int i = 1; i < nodes.Count; i++)
        {
            if (nodes[i].m_Name == fieldName) return true;
            i = nextSibling[i] - 1;
        }
        return false;
    }

    private static bool TryGetArrayElementNodeIndex(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int vectorIndex,
        out int elementIndex)
    {
        int end = nextSibling[vectorIndex];
        int arrayIdx = vectorIndex + 1;
        if (arrayIdx < end && nodes[arrayIdx].m_Type == "Array")
        {
            int elemIdx = arrayIdx + 2;
            if (elemIdx < nextSibling[arrayIdx])
            {
                elementIndex = elemIdx;
                return true;
            }
        }
        elementIndex = -1;
        return false;
    }

    private static int FindDirectChild(List<TypeTreeNode> nodes, int[] nextSibling, int parentIndex, string childName)
    {
        int end = nextSibling[parentIndex];
        for (int c = parentIndex + 1; c < end; c++)
        {
            if (nodes[c].m_Name == childName) return c;
            c = nextSibling[c] - 1;
        }
        return -1;
    }

    private static bool MeshBlendShapeHasElementAlign(List<TypeTreeNode> nodes, int[] nextSibling, int vectorIndex)
    {
        if (!TryGetArrayElementNodeIndex(nodes, nextSibling, vectorIndex, out int elemIdx))
        {
            return false;
        }
        if ((nodes[elemIdx].m_MetaFlag & 0x4000) != 0)
        {
            return true;
        }
        int hasTangentsIdx = FindDirectChild(nodes, nextSibling, elemIdx, "hasTangents");
        return hasTangentsIdx >= 0 && (nodes[hasTangentsIdx].m_MetaFlag & 0x4000) != 0;
    }

    private static void SkipChecked(Stream s, long byteCount)
    {
        if (byteCount < 0 || byteCount > s.Length - s.Position)
        {
            throw new EndOfStreamException($"Cannot skip {byteCount} bytes; only {s.Length - s.Position} bytes remain.");
        }
        s.Position += byteCount;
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

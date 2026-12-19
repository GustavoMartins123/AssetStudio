#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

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
/// SerializedFiles (formats 22/23) and UnityFS bundles (None/LZ4/LZ4HC), supporting both inline vertex data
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

        byte[] original = ReadBoundedFile(sourcePath);
        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;

        byte[] edited = PatchSerializedFileBytes(
            original,
            pathId,
            replacement,
            bundleEntryName: null,
            resolveExistingResSBytes: resName =>
            {
                string candidate = Path.Combine(sourceDir, Path.GetFileName(resName));
                return File.Exists(candidate) ? ReadBoundedFile(candidate) : null;
            },
            defaultResSFileName: Path.GetFileName(outputPath) + ".resS",
            out bool isStreamed,
            out string? resSFileName,
            out byte[]? updatedResSBytes);

        string? outputResSPath = null;
        if (isStreamed && !string.IsNullOrEmpty(resSFileName) && updatedResSBytes != null)
        {
            outputResSPath = Path.Combine(outputDir, Path.GetFileName(resSFileName));
            if (File.Exists(outputResSPath))
            {
                throw new IOException($"Output .resS sidecar already exists: '{outputResSPath}'.");
            }
            TextAssetEditor.WriteNewFile(outputResSPath, updatedResSBytes);
        }

        try
        {
            TextAssetEditor.WriteNewFile(outputPath, edited);
            VerifyMeshOnDisk(outputPath, pathId, replacement);
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            if (outputResSPath != null)
            {
                try { if (File.Exists(outputResSPath)) File.Delete(outputResSPath); } catch { }
            }
            throw;
        }

        return new MeshEditResult(
            OutputFilePath: outputPath,
            SidecarResSPath: outputResSPath,
            PathId: pathId,
            VertexCount: replacement.VertexCount,
            TriangleCount: replacement.Indices.Length / 3,
            SubMeshCount: replacement.SubMeshes.Length,
            IsStreamed: isStreamed);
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

        bool isStreamed = false;
        string? resSEntryName = null;

        var repack = UnityFsBundleRepacker.RepackBundle(
            sourceBundlePath,
            outputBundlePath,
            (bundle, payload) =>
            {
                var target = bundle.DirectoryNodes.SingleOrDefault(n => n.path == serializedEntryName)
                    ?? throw new InvalidDataException($"No UnityFS entry named '{serializedEntryName}'.");
                if ((target.flags & 4) == 0)
                {
                    throw new InvalidDataException("The selected entry is not marked as serialized.");
                }

                byte[] serializedBytes = payload.Slice(checked((int)target.offset), checked((int)target.size)).ToArray();
                var resSEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in bundle.DirectoryNodes)
                {
                    if (node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] resBytes = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                        resSEntries[node.path] = resBytes;
                        resSEntries[Path.GetFileName(node.path)] = resBytes;
                    }
                }

                byte[] editedSerialized = PatchSerializedFileBytes(
                    serializedBytes,
                    pathId,
                    replacement,
                    bundleEntryName: serializedEntryName,
                    resolveExistingResSBytes: resName =>
                        resSEntries.TryGetValue(resName, out var exact)
                            ? exact
                            : (resSEntries.TryGetValue(Path.GetFileName(resName), out var byFile) ? byFile : null),
                    defaultResSFileName: serializedEntryName + ".resS",
                    out bool wroteStreamed,
                    out string? resolvedResSName,
                    out byte[]? updatedResSBytes);

                isStreamed = wroteStreamed;
                resSEntryName = resolvedResSName;

                var mutations = new List<UnityFsEntryMutation>(2)
                {
                    new(serializedEntryName, editedSerialized)
                };

                if (wroteStreamed && !string.IsNullOrEmpty(resolvedResSName) && updatedResSBytes != null)
                {
                    string fileOnly = Path.GetFileName(resolvedResSName);
                    var existingRes = bundle.DirectoryNodes.FirstOrDefault(n =>
                        string.Equals(n.path, resolvedResSName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Path.GetFileName(n.path), fileOnly, StringComparison.OrdinalIgnoreCase));
                    string entryPath = existingRes?.path ?? fileOnly;
                    mutations.Add(new UnityFsEntryMutation(entryPath, updatedResSBytes, FlagsIfAdded: 0u));
                }

                return mutations;
            },
            compression);

        try
        {
            VerifyMeshOnDisk(outputBundlePath, pathId, replacement);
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

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        MeshReplacementSpec replacement,
        string? bundleEntryName,
        Func<string, byte[]?> resolveExistingResSBytes,
        string defaultResSFileName,
        out bool wroteStreamed,
        out string? resSEntryFileName,
        out byte[]? updatedResSBytes)
    {
        ValidateReplacement(replacement);
        bool localStreamed = false;
        string? localResSName = null;
        byte[]? localResSBytes = null;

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

                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                Mesh currentMesh;
                using (var objMs = new MemoryStream(ctx.FileBytes, writable: false))
                using (var objFr = FileReader.OpenPlain("inspect.assets", objMs))
                {
                    objFr.Endian = EndianType.LittleEndian;
                    var objReader = new ObjectReader(objFr, ctx.SerializedFile, ctx.TargetInfo);
                    currentMesh = new Mesh(objReader);
                }

                bool existingStreamed = !string.IsNullOrEmpty(currentMesh.m_StreamData?.path) && currentMesh.m_StreamData.size > 0;
                bool useStreamed = replacement.WriteToStreamedResS ?? existingStreamed;
                localStreamed = useStreamed;

                PackedVertexPayload packed = BuildPackedVertexPayload(replacement, currentMesh, ctx);
                byte[] indexBytes = BuildIndexBufferBytes(replacement);

                ulong streamOffset = 0;
                uint streamSize = 0;
                string streamPath = string.Empty;

                if (useStreamed)
                {
                    string existingStreamPath = currentMesh.m_StreamData?.path ?? string.Empty;
                    string targetResFileName = !string.IsNullOrWhiteSpace(replacement.ResSFileName)
                        ? Path.GetFileName(replacement.ResSFileName!)
                        : (!string.IsNullOrWhiteSpace(existingStreamPath)
                            ? Path.GetFileName(existingStreamPath)
                            : Path.GetFileName(defaultResSFileName));
                    localResSName = targetResFileName;

                    byte[]? existingResBytes = resolveExistingResSBytes(targetResFileName);
                    long appendOffset = existingResBytes != null
                        ? SerializedFileObjectPatcher.Align64(existingResBytes.LongLength, 16)
                        : 0;
                    long newResLength = checked(appendOffset + packed.VertexBufferBytes.LongLength);
                    if (newResLength > SerializedFileObjectPatcher.DefaultSizeLimit)
                    {
                        throw new NotSupportedException("Updated .resS sidecar exceeds 128 MiB limit.");
                    }

                    var newResBytes = new byte[checked((int)newResLength)];
                    if (existingResBytes != null)
                    {
                        existingResBytes.CopyTo(newResBytes, 0);
                    }
                    packed.VertexBufferBytes.CopyTo(newResBytes, checked((int)appendOffset));

                    localResSBytes = newResBytes;
                    streamOffset = checked((ulong)appendOffset);
                    streamSize = checked((uint)packed.VertexBufferBytes.Length);

                    if (!string.IsNullOrWhiteSpace(bundleEntryName))
                    {
                        streamPath = !string.IsNullOrWhiteSpace(existingStreamPath)
                            && existingStreamPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(Path.GetFileName(existingStreamPath), targetResFileName, StringComparison.OrdinalIgnoreCase)
                                ? existingStreamPath
                                : $"archive:/{bundleEntryName}/{targetResFileName}";
                    }
                    else
                    {
                        streamPath = targetResFileName;
                    }
                }

                byte[] inlineVertexBytes = useStreamed ? Array.Empty<byte>() : packed.VertexBufferBytes;

                return hasTypeTree
                    ? RewriteMeshByTypeTree(ctx, typeTree!, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath)
                    : RewriteMeshBinary(ctx.SerializedFile, objBytes, replacement, packed, inlineVertexBytes, indexBytes, streamOffset, streamSize, streamPath);
            });

        wroteStreamed = localStreamed;
        resSEntryFileName = localResSName;
        updatedResSBytes = localResSBytes;
        return edited;
    }

    private sealed record PackedVertexPayload(
        ChannelInfo[] Channels,
        byte[] VertexBufferBytes,
        SkinPayload Skin);

    private static PackedVertexPayload BuildPackedVertexPayload(MeshReplacementSpec spec, Mesh current, SerializedObjectContext context)
    {
        var skin = BuildSkin(spec, current, context);
        // Unity 2018.2+ VertexData has 14 standard shader channels:
        //  0=Position (3xFloat), 1=Normal (3xFloat), 2=Tangent (4xFloat), 3=Color (4xFloat),
        //  4=UV0 (2xFloat), 5=UV1 (2xFloat), 6..11=UV2..7, 12=BlendWeight (4xFloat), 13=BlendIndices (4xUInt32).
        var channels = new ChannelInfo[14];
        for (int i = 0; i < 14; i++) channels[i] = new ChannelInfo();

        byte offset = 0;

        // Channel 0: Position (always present, Float32 x 3)
        channels[0] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.Float, dimension = 3 };
        offset += 12;

        if (spec.Normals != null)
        {
            channels[1] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.Float, dimension = 3 };
            offset += 12;
        }
        if (spec.Tangents != null)
        {
            channels[2] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.Float, dimension = 4 };
            offset += 16;
        }
        if (spec.Colors != null)
        {
            channels[3] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.Float, dimension = 4 };
            offset += 16;
        }
        for (int uv = 0; uv < 8; uv++)
        {
            if (spec.GetUV(uv) == null) continue;
            channels[4 + uv] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.Float, dimension = 2 };
            offset += 8;
        }
        if (skin.VariableWeights.Length != 0)
        {
            channels[13] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.UInt32, dimension = 2 };
            offset += 8;
        }
        else if (spec.BoneWeights != null)
        {
            channels[12] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.Float, dimension = 4 };
            offset += 16;
            channels[13] = new ChannelInfo { stream = 0, offset = offset, format = (byte)MeshHelper.VertexFormat.UInt32, dimension = 4 };
            offset += 16;
        }

        int stride = offset;
        byte[] buffer = new byte[checked(spec.VertexCount * stride)];
        Span<byte> dst = buffer;

        for (int v = 0; v < spec.VertexCount; v++)
        {
            int row = v * stride;
            WriteFloats(dst, row + channels[0].offset, spec.Positions, v * 3, 3);
            if (spec.Normals != null)
                WriteFloats(dst, row + channels[1].offset, spec.Normals, v * 3, 3);
            if (spec.Tangents != null)
                WriteFloats(dst, row + channels[2].offset, spec.Tangents, v * 4, 4);
            if (spec.Colors != null)
                WriteFloats(dst, row + channels[3].offset, spec.Colors, v * 4, 4);
            for (int uv = 0; uv < 8; uv++)
                if (spec.GetUV(uv) is { } values)
                    WriteFloats(dst, row + channels[4 + uv].offset, values, v * 2, 2);
            if (skin.VariableWeights.Length != 0)
                WriteUInts(dst, row + channels[13].offset, skin.IndexData, v * 2, 2);
            else if (spec.BoneWeights != null)
            {
                WriteFloats(dst, row + channels[12].offset, spec.BoneWeights, v * 4, 4);
                WriteUInts(dst, row + channels[13].offset, skin.IndexData, v * 4, 4);
            }
        }

        return new PackedVertexPayload(channels, buffer, skin);
    }

    private static byte[] BuildIndexBufferBytes(MeshReplacementSpec spec)
    {
        if (spec.Use32BitIndices)
        {
            byte[] bytes = new byte[checked(spec.Indices.Length * 4)];
            for (int i = 0; i < spec.Indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), spec.Indices[i]);
            }
            return bytes;
        }
        else
        {
            byte[] bytes = new byte[checked(spec.Indices.Length * 2)];
            for (int i = 0; i < spec.Indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), checked((ushort)spec.Indices[i]));
            }
            return bytes;
        }
    }

    private static byte[] RewriteMeshByTypeTree(
        SerializedObjectContext ctx,
        TypeTree typeTree,
        byte[] originalObjectBytes,
        MeshReplacementSpec replacement,
        PackedVertexPayload packed,
        byte[] inlineVertexBytes,
        byte[] indexBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new MemoryStream(ctx.FileBytes, writable: false);
        using var inFr = FileReader.OpenPlain("mesh.assets", inMs);
        inFr.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        using var outMs = new MemoryStream(originalObjectBytes.Length + inlineVertexBytes.Length + indexBytes.Length + 256);
        long objStart = ctx.TargetInfo.byteStart;
        uint bytesPerIndex = replacement.Use32BitIndices ? 4u : 2u;

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_SubMeshes":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteSubMeshesLE(outMs, replacement, bytesPerIndex);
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
                    WriteGeometryField(outMs, node.m_Name, replacement, packed.Skin);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_MeshCompression":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(0); // Off
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_IndexFormat":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.Use32BitIndices ? 1 : 0);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_IndexBuffer":
                    {
                        bool arrAlign = (node.m_MetaFlag & 0x4000) != 0
                            || (i + 1 < nodes.Count && nodes[i + 1].m_Type == "Array" && (nodes[i + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteInt32LE(outMs, indexBytes.Length);
                        outMs.Write(indexBytes);
                        if (arrAlign) AlignStream4(outMs);
                        break;
                    }

                case "m_VertexData":
                    WriteVertexDataFromTypeTree(nodes, nextSibling, reader, ref i, outMs, replacement.VertexCount, packed.Channels, inlineVertexBytes);
                    break;

                case "m_CompressedMesh":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteEmptyCompressedMeshLE(outMs);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_LocalAABB":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteAabbLE(outMs, replacement.LocalAabbCenter, replacement.LocalAabbExtent);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_StreamData":
                    WriteStreamingInfoFromTypeTree(nodes, nextSibling, reader, ref i, outMs, streamOffset, streamSize, streamPath);
                    break;

                case "m_MeshLodInfo":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteDefaultMeshLodInfoLE(outMs, replacement.SubMeshes.Length);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    outMs.Write(ctx.FileBytes, checked((int)fieldStart), checked((int)(fieldEnd - fieldStart)));
                    break;
            }
        }

        if (reader.Position != objStart + ctx.TargetInfo.byteSize)
        {
            throw new InvalidDataException($"Mesh TypeTree consumed {reader.Position - objStart} of {ctx.TargetInfo.byteSize} bytes.");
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
        byte[] inlineVertexBytes)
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
                    WriteUInt32LE(outMs, checked((uint)vertexCount));
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "m_Channels":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteInt32LE(outMs, channels.Length);
                    foreach (var ch in channels)
                    {
                        outMs.WriteByte(ch.stream);
                        outMs.WriteByte(ch.offset);
                        outMs.WriteByte(ch.format);
                        outMs.WriteByte(ch.dimension);
                    }
                    AlignStream4(outMs);
                    break;
                case "m_DataSize":
                    {
                        bool blobAlign = (child.m_MetaFlag & 0x4000) != 0
                            || (c + 1 < nodes.Count && nodes[c + 1].m_Type == "Array" && (nodes[c + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        WriteInt32LE(outMs, inlineVertexBytes.Length);
                        if (inlineVertexBytes.Length > 0)
                        {
                            outMs.Write(inlineVertexBytes);
                        }
                        if (blobAlign) AlignStream4(outMs);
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
            AlignStream4(outMs);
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
        string path)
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
                        WriteUInt64LE(outMs, offset);
                    else
                        WriteUInt32LE(outMs, checked((uint)offset));
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "size":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteUInt32LE(outMs, size);
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "path":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteAlignedStringLE(outMs, path);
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
            AlignStream4(outMs);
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
        string streamPath)
    {
        var version = file.version;
        using var inMs = new MemoryStream(objBytes, writable: false);
        using var br = new BinaryReader(inMs, Encoding.UTF8, leaveOpen: true);
        using var outMs = new MemoryStream(objBytes.Length + inlineVertexBytes.Length + indexBytes.Length + 256);

        // 1) m_Name (aligned string)
        int nameLen = br.ReadInt32();
        byte[] nameBytes = br.ReadBytes(nameLen);
        AlignReader4(inMs);
        WriteInt32LE(outMs, nameLen);
        outMs.Write(nameBytes);
        AlignStream4(outMs);

        // 2) m_SubMeshes (replace)
        int oldSubCount = br.ReadInt32();
        inMs.Position += (long)oldSubCount * 48; // 6 uints (24B) + AABB (24B) for Unity 2017.3+
        uint bytesPerIndex = replacement.Use32BitIndices ? 4u : 2u;
        WriteSubMeshesLE(outMs, replacement, bytesPerIndex);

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
            WriteGeometryField(outMs, field, replacement, packed.Skin);

        // 4) m_MeshCompression (set 0) + m_IsReadable, m_KeepVertices, m_KeepIndices
        _ = br.ReadByte();
        outMs.WriteByte(0);
        outMs.WriteByte(br.ReadByte());
        outMs.WriteByte(br.ReadByte());
        outMs.WriteByte(br.ReadByte());
        AlignReader4(inMs);
        AlignStream4(outMs);

        // 5) m_IndexFormat + m_IndexBuffer
        _ = br.ReadInt32();
        WriteInt32LE(outMs, replacement.Use32BitIndices ? 1 : 0);
        int oldIdxSize = br.ReadInt32();
        inMs.Position += oldIdxSize;
        AlignReader4(inMs);
        WriteInt32LE(outMs, indexBytes.Length);
        outMs.Write(indexBytes);
        AlignStream4(outMs);

        // 6) m_VertexData
        _ = br.ReadUInt32(); // old vertex count
        int oldChanCount = br.ReadInt32();
        inMs.Position += (long)oldChanCount * 4;
        int oldDataLen = br.ReadInt32();
        inMs.Position += oldDataLen;
        AlignReader4(inMs);

        WriteUInt32LE(outMs, checked((uint)replacement.VertexCount));
        WriteInt32LE(outMs, packed.Channels.Length);
        foreach (var ch in packed.Channels)
        {
            outMs.WriteByte(ch.stream);
            outMs.WriteByte(ch.offset);
            outMs.WriteByte(ch.format);
            outMs.WriteByte(ch.dimension);
        }
        WriteInt32LE(outMs, inlineVertexBytes.Length);
        if (inlineVertexBytes.Length > 0)
        {
            outMs.Write(inlineVertexBytes);
        }
        AlignStream4(outMs);

        // 7) Skip old m_CompressedMesh and write empty m_CompressedMesh
        SkipCompressedMeshBinary(br, inMs);
        WriteEmptyCompressedMeshLE(outMs);

        // 8) m_LocalAABB
        inMs.Position += 24;
        WriteAabbLE(outMs, replacement.LocalAabbCenter, replacement.LocalAabbExtent);

        // 9) Preserve cooking settings, invalidate topology-dependent physics caches and recompute UV metrics.
        int flagsSize = version[0] > 2022 || (version[0] == 2022 && version[1] >= 1) ? 8 : 4;
        outMs.Write(br.ReadBytes(flagsSize));
        foreach (string field in new[] { "m_BakedConvexCollisionMesh", "m_BakedTriangleCollisionMesh" })
        {
            int length = br.ReadInt32();
            inMs.Position += length;
            AlignReader4(inMs);
            WriteGeometryField(outMs, field, replacement, packed.Skin);
        }
        inMs.Position += 8;
        AlignReader4(inMs);
        WriteGeometryField(outMs, "m_MeshMetrics[0]", replacement, packed.Skin);
        WriteGeometryField(outMs, "m_MeshMetrics[1]", replacement, packed.Skin);

        // 10) m_StreamData
        bool offsetIs64 = version[0] >= 2020;
        if (offsetIs64) _ = br.ReadUInt64(); else _ = br.ReadUInt32();
        _ = br.ReadUInt32(); // size
        int oldPathLen = br.ReadInt32();
        inMs.Position += oldPathLen;
        AlignReader4(inMs);

        if (offsetIs64) WriteUInt64LE(outMs, streamOffset); else WriteUInt32LE(outMs, checked((uint)streamOffset));
        WriteUInt32LE(outMs, streamSize);
        WriteAlignedStringLE(outMs, streamPath);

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
            WriteDefaultMeshLodInfoLE(outMs, replacement.SubMeshes.Length);
        }

        if (inMs.Position != objBytes.Length)
        {
            throw new InvalidDataException($"Unsupported Mesh binary tail ({objBytes.Length - inMs.Position} unconsumed bytes).");
        }

        return outMs.ToArray();
    }

    private static void SkipCompressedMeshBinary(BinaryReader br, MemoryStream ms)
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

    private static void SkipPackedFloatVector(BinaryReader br, MemoryStream ms)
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

    private static void SkipPackedIntVector(BinaryReader br, MemoryStream ms)
    {
        _ = br.ReadUInt32(); // m_NumItems
        int len = br.ReadInt32();
        ms.Position += len;
        AlignReader4(ms);
        _ = br.ReadByte(); // m_BitSize
        AlignReader4(ms);
    }

    private static void WriteEmptyCompressedMeshLE(MemoryStream outMs)
    {
        WriteEmptyPackedFloatVector(outMs); // m_Vertices
        WriteEmptyPackedFloatVector(outMs); // m_UV
        WriteEmptyPackedFloatVector(outMs); // m_Normals
        WriteEmptyPackedFloatVector(outMs); // m_Tangents
        WriteEmptyPackedIntVector(outMs);   // m_Weights
        WriteEmptyPackedIntVector(outMs);   // m_NormalSigns
        WriteEmptyPackedIntVector(outMs);   // m_TangentSigns
        WriteEmptyPackedFloatVector(outMs); // m_FloatColors
        WriteEmptyPackedIntVector(outMs);   // m_BoneIndices
        WriteEmptyPackedIntVector(outMs);   // m_Triangles
        WriteUInt32LE(outMs, 0);            // m_UVInfo
    }

    private static void WriteEmptyPackedFloatVector(MemoryStream outMs)
    {
        WriteUInt32LE(outMs, 0); // m_NumItems
        WriteFloatLE(outMs, 0f); // m_Range
        WriteFloatLE(outMs, 0f); // m_Start
        WriteInt32LE(outMs, 0);  // m_Data size
        outMs.WriteByte(0);      // m_BitSize
        AlignStream4(outMs);
    }

    private static void WriteEmptyPackedIntVector(MemoryStream outMs)
    {
        WriteUInt32LE(outMs, 0); // m_NumItems
        WriteInt32LE(outMs, 0);  // m_Data size
        outMs.WriteByte(0);      // m_BitSize
        AlignStream4(outMs);
    }

    private static void WriteSubMeshesLE(MemoryStream outMs, MeshReplacementSpec spec, uint bytesPerIndex)
    {
        WriteInt32LE(outMs, spec.SubMeshes.Length);
        foreach (var sub in spec.SubMeshes)
        {
            WriteUInt32LE(outMs, checked(sub.FirstIndex * bytesPerIndex));
            WriteUInt32LE(outMs, sub.IndexCount);
            WriteInt32LE(outMs, (int)GfxPrimitiveType.Triangles);
            WriteUInt32LE(outMs, 0u); // baseVertex
            WriteUInt32LE(outMs, sub.FirstVertex);
            WriteUInt32LE(outMs, sub.VertexCount);
            WriteAabbLE(outMs, sub.LocalAabbCenter, sub.LocalAabbExtent);
        }
    }

    private static void WriteDefaultMeshLodInfoLE(MemoryStream outMs, int subMeshCount)
    {
        WriteFloatLE(outMs, 0f); // m_LodSlope
        WriteFloatLE(outMs, 0f); // m_LodBias
        WriteInt32LE(outMs, 1);  // m_NumLevels
        WriteInt32LE(outMs, subMeshCount);
        for (int s = 0; s < subMeshCount; s++)
        {
            WriteInt32LE(outMs, 1); // 1 level
            WriteUInt32LE(outMs, 0u);
            WriteUInt32LE(outMs, 0u);
        }
    }

    private static void WriteAabbLE(MemoryStream outMs, Vector3 center, Vector3 extent)
    {
        WriteFloatLE(outMs, center.X);
        WriteFloatLE(outMs, center.Y);
        WriteFloatLE(outMs, center.Z);
        WriteFloatLE(outMs, extent.X);
        WriteFloatLE(outMs, extent.Y);
        WriteFloatLE(outMs, extent.Z);
    }

    private static void VerifyMeshOnDisk(string path, long pathId, MeshReplacementSpec expected)
    {
        using var am = new AssetsManager();
        am.LoadFiles(path);
        var mesh = am.assetsFileList
            .SelectMany(static f => f.Objects.OfType<Mesh>())
            .SingleOrDefault(m => m.m_PathID == pathId)
            ?? throw new InvalidDataException($"Edited Mesh PathID {pathId} not found during read-back verification.");

        mesh.EnsureProcessed();
        if (mesh.m_VertexCount != expected.VertexCount
            || mesh.m_SubMeshes.Length != expected.SubMeshes.Length
            || mesh.m_Indices.Count != expected.Indices.Length
            || mesh.m_Vertices == null
            || mesh.m_Vertices.Length < expected.Positions.Length)
        {
            throw new InvalidDataException(
                $"Edited Mesh read-back mismatch (got verts={mesh.m_VertexCount}, submeshes={mesh.m_SubMeshes.Length}, indices={mesh.m_Indices.Count}; expected verts={expected.VertexCount}, submeshes={expected.SubMeshes.Length}, indices={expected.Indices.Length}).");
        }

        if (!mesh.m_Vertices.AsSpan().SequenceEqual(expected.Positions) || !mesh.m_Indices.SequenceEqual(expected.Indices))
            throw new InvalidDataException("Edited mesh geometry failed read-back verification.");
        VerifyDeformation(mesh, expected);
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
        ValidateGeometry(spec);
    }

    private static void WriteFloats(Span<byte> dst, int byteOffset, float[] src, int srcStart, int count)
    {
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(byteOffset + i * 4, 4), src[srcStart + i]);
        }
    }

    private static void WriteUInts(Span<byte> dst, int byteOffset, uint[] src, int srcStart, int count)
    {
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(byteOffset + i * 4, 4), src[srcStart + i]);
        }
    }

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void AlignReader4(MemoryStream ms)
    {
        long mod = ms.Position & 3;
        if (mod != 0) ms.Position += 4 - mod;
    }

    private static void AlignStream4(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0) ms.WriteByte(0);
    }

    private static void AlignOutputIfNeeded(MemoryStream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0) AlignStream4(outMs);
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt32LE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt64LE(Stream s, ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteFloatLE(Stream s, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteAlignedStringLE(MemoryStream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteInt32LE(s, bytes.Length);
        if (bytes.Length > 0) s.Write(bytes);
        AlignStream4(s);
    }
}

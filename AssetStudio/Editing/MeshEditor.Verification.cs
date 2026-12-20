#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace AssetStudio.Editing;

public static partial class MeshEditor
{
    internal static SerializedFile ResolveVerificationFile(AssetsManager manager, string path, string? entry)
    {
        string source = Path.GetFullPath(path);
        string expected = source;
        if (entry != null)
        {
            if (entry.Split('/', '\\').Any(part => part.Length == 0 || part is "." or ".." || part.Contains(':')))
                throw new InvalidDataException($"Invalid serialized entry '{entry}'.");
            expected = Path.Combine(Path.GetDirectoryName(source)!, entry.Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar));
        }
        var matches = manager.assetsFileList.Where(file =>
            string.Equals(file.originalPath, source, StringComparison.Ordinal) &&
            string.Equals(file.fullName, expected, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException($"Expected one serialized entry '{entry ?? source}', found {matches.Length}.");
        return matches[0];
    }

    private static void VerifyMeshOnDisk(string path, string? entry, long pathId, MeshReplacementSpec expected,
        VertexWriteProof? proof)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(path);
        var file = ResolveVerificationFile(manager, path, entry);
        var mesh = file.Objects.OfType<Mesh>().SingleOrDefault(m => m.m_PathID == pathId)
            ?? throw new InvalidDataException($"Edited Mesh PathID {pathId} not found in '{entry ?? path}'.");
        VerifyReadBack(mesh, expected, proof);
    }

    internal static void VerifyReadBack(Mesh mesh, MeshReplacementSpec expected, VertexWriteProof? proof)
    {
        if (proof == null) throw new InvalidDataException("No planned vertex layout to verify.");
        var layout = MeshVertexLayout.From(mesh);
        if (layout.VertexCount != expected.VertexCount || layout.StreamPath != proof.StreamPath
            || (layout.StreamSize == 0 ? layout.InlineDataSize : layout.StreamSize) != proof.Layout.InlineDataSize
            || !layout.Channels.SequenceEqual(proof.Layout.Channels)
            || !layout.Streams.SequenceEqual(proof.Layout.Streams))
            throw new InvalidDataException("Vertex channels, streams, resource path or payload length changed on read-back.");

        mesh.EnsureProcessed();
        if (mesh.m_VertexCount != expected.VertexCount || mesh.m_SubMeshes.Length != expected.SubMeshes.Length
            || !mesh.m_Indices.SequenceEqual(expected.Indices))
            throw new InvalidDataException($"Edited mesh {mesh.m_PathID} changed vertex count, indices or submesh count.");

        for (int i = 0; i < expected.SubMeshes.Length; i++)
        {
            var sub = mesh.m_SubMeshes[i];
            var planned = expected.SubMeshes[i];
            if (sub.firstByte != checked(planned.FirstIndex * (expected.Use32BitIndices ? 4u : 2u))
                || sub.indexCount != planned.IndexCount || sub.baseVertex != 0
                || sub.firstVertex != planned.FirstVertex || sub.vertexCount != planned.VertexCount
                || sub.topology != GfxPrimitiveType.Triangles || sub.localAABB == null
                || !sub.localAABB.m_Center.Equals(planned.LocalAabbCenter)
                || !sub.localAABB.m_Extent.Equals(planned.LocalAabbExtent))
                throw new InvalidDataException($"Submesh {i} has incorrect ranges, topology or bounds.");
        }

        for (int i = 0; i < 12; i++)
        {
            var actual = i switch
            {
                0 => mesh.m_Vertices, 1 => mesh.m_Normals, 2 => mesh.m_Tangents, 3 => mesh.m_Colors,
                _ => mesh.GetUV(i - 4)
            };
            var values = Attribute(expected, i);
            var channel = layout.Channels[i];
            if ((values == null) != (channel.Dimension == 0)
                || (actual?.Length ?? 0) != checked(expected.VertexCount * channel.Dimension))
                throw new InvalidDataException($"Unexpected attribute length for channel {i}.");
            if (values == null) continue;
            int width = Width(i);
            for (int vertex = 0; vertex < expected.VertexCount; vertex++)
            for (int k = 0; k < channel.Dimension; k++)
            {
                float target = k < width ? StoredValue(values[vertex * width + k], (MeshHelper.VertexFormat)channel.Format) : 0;
                if (actual![vertex * channel.Dimension + k] != target)
                    throw new InvalidDataException($"Channel {i} changed at vertex {vertex}, component {k}.");
            }
        }
        if (!SHA256.HashData(mesh.m_VertexData!.m_DataSize).AsSpan().SequenceEqual(proof.Digest))
            throw new InvalidDataException("Packed vertex bytes differ from the write plan.");
        VerifyDeformation(mesh, expected);
    }
}

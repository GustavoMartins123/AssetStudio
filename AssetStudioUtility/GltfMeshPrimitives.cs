using System;
using System.Collections.Generic;

namespace AssetStudio;

internal readonly record struct GltfPrimitivePayload(
    List<int>? Indices, ReadOnlyMemory<int> FlatIndices, int MaxIndex, int? MaterialIndex)
{
    internal int Count => Indices?.Count ?? FlatIndices.Length;

    internal GltfPrimitivePayload ReverseWinding()
    {
        // Flat buffers can be shared by other meshes. Only copy when the transform mirrors the mesh.
        var writable = Indices;
        if (writable == null)
        {
            writable = new List<int>(FlatIndices.Length);
            writable.AddRange(FlatIndices.Span);
        }
        for (int i = 0; i + 2 < writable.Count; i += 3)
            (writable[i + 1], writable[i + 2]) = (writable[i + 2], writable[i + 1]);

        return new(writable, default, MaxIndex, MaterialIndex);
    }
}

internal static class GltfMeshPrimitives
{
    internal static List<GltfPrimitivePayload> Collect(
        ImportedMesh mesh, ImportedFlatMeshData? flatData, int vertexCount, Dictionary<string, int> materials)
    {
        var primitives = new List<GltfPrimitivePayload>();
        if (flatData != null)
        {
            if (flatData.Submeshes == null || flatData.Indices == null)
                return primitives;

            foreach (var sub in flatData.Submeshes)
            {
                if (sub == null || sub.IndexCount < 3 || sub.IndexOffset < 0)
                    continue;

                var triangles = new ImportedMeshTriangles(sub, flatData.Indices, vertexCount);
                Append(primitives, triangles, MaterialIndex(sub.Material, materials));
            }
        }
        else
        {
            foreach (var sub in mesh.SubmeshList)
            {
                if (sub?.FaceList == null || sub.FaceList.Count == 0)
                    continue;

                var triangles = new ImportedMeshTriangles(sub, vertexCount);
                Append(primitives, triangles, MaterialIndex(sub.Material, materials));
            }
        }
        return primitives;
    }

    internal static int? MaterialIndex(string? name, Dictionary<string, int> materials)
        => !string.IsNullOrEmpty(name) && materials.TryGetValue(name, out int index) ? index : null;

    private static void Append(List<GltfPrimitivePayload> primitives, in ImportedMeshTriangles triangles, int? material)
    {
        if (triangles.RawFaceCount == 0)
            return;

        if (triangles.TryBorrowIndices(out var memory, out int maximum))
        {
            primitives.Add(new(null, memory, maximum, material));
            return;
        }

        var indices = new List<int>(triangles.RawFaceCount * 3);
        maximum = 0;
        foreach (var (a, b, c) in triangles)
        {
            // ModelConverter has already converted Unity winding to right-handed CCW.
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
            if (a > maximum) maximum = a;
            if (b > maximum) maximum = b;
            if (c > maximum) maximum = c;
        }

        if (indices.Count > 0)
            primitives.Add(new(indices, default, maximum, material));
    }
}

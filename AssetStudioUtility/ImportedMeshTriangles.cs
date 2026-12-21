using System;
using System.Collections.Generic;

namespace AssetStudio;

/// <summary>
/// A repeatable, allocation-free view of the complete triangles in one imported submesh.
/// All consumers use the same vertex numbering, including FBX's separate attribute streams.
/// </summary>
internal readonly struct ImportedMeshTriangles
{
    private readonly int[]? indices;
    private readonly List<ImportedFace>? faces;
    private readonly int offset;
    private readonly int vertexCount;

    internal int RawFaceCount { get; }
    internal int BaseVertex { get; }

    internal ImportedMeshTriangles(ImportedFlatSubmesh submesh, int[] indices, int vertexCount)
    {
        this.indices = indices;
        this.vertexCount = vertexCount;
        BaseVertex = submesh.BaseVertex;
        offset = submesh.IndexOffset;
        int available = indices is null || offset < 0 || offset >= indices.Length ? 0 : indices.Length - offset;
        RawFaceCount = submesh.IndexCount <= 0 ? 0 : Math.Min(submesh.IndexCount, available) / 3;
    }

    internal ImportedMeshTriangles(ImportedSubmesh submesh, int vertexCount)
    {
        faces = submesh.FaceList;
        this.vertexCount = vertexCount;
        BaseVertex = submesh.BaseVertex;
        RawFaceCount = faces?.Count ?? 0;
    }

    internal bool TryBorrowIndices(out ReadOnlyMemory<int> memory, out int maxIndex)
    {
        memory = default;
        maxIndex = 0;
        if (indices == null || BaseVertex != 0 || RawFaceCount == 0)
            return false;

        int length = RawFaceCount * 3;
        foreach (int index in indices.AsSpan(offset, length))
        {
            if ((uint)index >= (uint)vertexCount)
                return false;
            if (index > maxIndex)
                maxIndex = index;
        }

        memory = indices.AsMemory(offset, length);
        return true;
    }

    internal static bool TryResolve(ImportedFace? face, int baseVertex, int vertexCount, out int i0, out int i1, out int i2)
    {
        if (face?.VertexIndices is not { Length: >= 3 } vertices)
        {
            i0 = i1 = i2 = 0;
            return false;
        }
        return TryResolve(vertices[0], vertices[1], vertices[2], baseVertex, vertexCount, out i0, out i1, out i2);
    }

    internal static bool TryResolve(int raw0, int raw1, int raw2, int baseVertex, int vertexCount,
        out int i0, out int i1, out int i2)
    {
        // Imported meshes can carry either base-relative or already absolute triangles.
        // The convention applies to the entire triangle, never to individual vertices.
        i0 = raw0 + baseVertex;
        i1 = raw1 + baseVertex;
        i2 = raw2 + baseVertex;
        if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
            return true;

        i0 = raw0;
        i1 = raw1;
        i2 = raw2;
        return (uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount;
    }

    public Enumerator GetEnumerator() => new(this);

    internal struct Enumerator(ImportedMeshTriangles triangles)
    {
        private int next;

        public (int A, int B, int C) Current { get; private set; }

        public bool MoveNext()
        {
            while (next < triangles.RawFaceCount)
            {
                int faceIndex = next++;
                int a, b, c;
                if (triangles.indices is { } flat)
                {
                    int start = triangles.offset + faceIndex * 3;
                    if (!TryResolve(flat[start], flat[start + 1], flat[start + 2], triangles.BaseVertex,
                            triangles.vertexCount, out a, out b, out c))
                        continue;
                }
                else if (!TryResolve(triangles.faces![faceIndex], triangles.BaseVertex, triangles.vertexCount,
                             out a, out b, out c))
                {
                    continue;
                }

                Current = (a, b, c);
                return true;
            }
            return false;
        }
    }
}

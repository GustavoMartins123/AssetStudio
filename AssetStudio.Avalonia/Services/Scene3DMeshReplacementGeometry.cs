#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services;

public static class Scene3DMeshReplacementGeometry
{
    public static Scene3DMeshGeometryPayload BuildForSubMeshRange(MeshReplacementSpec spec, int firstSubMesh, int subMeshCount)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var converted = UnifiedSingleAssetSceneBuilder.BuildFromReplacementSpec(spec, spec.Name);
        if (converted.UniqueMeshes.Count == 0 || converted.UniqueMeshes[0].PreparedGeometry is not { } prepared)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        var verts = prepared.InterleavedPosNormUv;
        int vertexCount = verts.Length / Scene3DMeshGeometryBuilder.VertexFloatStride;
        uint[] rawIndices = spec.Indices ?? Array.Empty<uint>();
        var subMeshes = spec.SubMeshes is { Length: > 0 }
            ? spec.SubMeshes
            : new[] { new SubMeshReplacementSpec(0, (uint)rawIndices.Length, 0, (uint)vertexCount, spec.LocalAabbCenter, spec.LocalAabbExtent) };

        int first = Math.Max(0, firstSubMesh);
        if (first >= subMeshes.Length)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        int end = subMeshCount <= 0 ? subMeshes.Length : Math.Min(subMeshes.Length, first + subMeshCount);
        var indices = new List<int>();
        for (int s = first; s < end; s++)
        {
            var sm = subMeshes[s];
            int start = (int)Math.Min(sm.FirstIndex, (uint)rawIndices.Length);
            int count = (int)Math.Min(sm.IndexCount, (uint)(rawIndices.Length - start));
            int triCount = count / 3;
            for (int t = 0; t < triCount; t++)
            {
                int baseOff = start + t * 3;
                int a = (int)rawIndices[baseOff];
                int b = (int)rawIndices[baseOff + 2];
                int c = (int)rawIndices[baseOff + 1];
                if ((uint)a < (uint)vertexCount && (uint)b < (uint)vertexCount && (uint)c < (uint)vertexCount)
                {
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(c);
                }
            }
        }

        if (indices.Count < 3)
        {
            return Scene3DMeshGeometryPayload.Empty;
        }

        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = verts,
            Indices = indices.ToArray()
        };
    }
}

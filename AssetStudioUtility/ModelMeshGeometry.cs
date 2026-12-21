using System;
using System.Collections.Generic;

namespace AssetStudio;

// Unity stores left-handed vertices. Both model groups and skinned scenes must mirror
// the same axis, triangle winding, tangent sign and channel layout.
internal static class ModelMeshGeometry
{
    internal static void DescribeChannels(Mesh mesh, ImportedMesh target)
    {
        target.hasNormal = mesh.m_Normals?.Length > 0;
        target.hasUV = new bool[8];
        for (int uv = 0; uv < 8; uv++)
        {
            target.hasUV[uv] = mesh.GetUV(uv)?.Length > 0;
        }
        target.hasTangent = mesh.m_Tangents != null && mesh.m_Tangents.Length == mesh.m_VertexCount * 4;
        target.hasColor = mesh.m_Colors?.Length > 0;
    }

    internal static List<ImportedFace> BuildFaces(Mesh mesh, int firstFace, int faceCount, uint firstVertex)
    {
        var faces = new List<ImportedFace>(faceCount);
        int end = firstFace + faceCount;
        for (int f = firstFace; f < end && f * 3 + 2 < mesh.m_Indices.Count; f++)
        {
            faces.Add(new ImportedFace
            {
                VertexIndices = new[]
                {
                    (int)(mesh.m_Indices[f * 3 + 2] - firstVertex),
                    (int)(mesh.m_Indices[f * 3 + 1] - firstVertex),
                    (int)(mesh.m_Indices[f * 3] - firstVertex)
                }
            });
        }
        return faces;
    }

    internal static void ConvertVertices(Mesh mesh, ImportedMesh target, bool allowPartialChannels)
    {
        int vertexCount = mesh.m_VertexCount;
        target.VertexList = new List<ImportedVertex>(vertexCount);
        if (mesh.m_Vertices == null)
            return;

        int posStride = mesh.m_Vertices.Length == vertexCount * 4 ? 4 : 3;
        int normalStride = target.hasNormal && mesh.m_Normals != null && mesh.m_Normals.Length == vertexCount * 4 ? 4 : 3;
        int colorStride = target.hasColor && mesh.m_Colors != null && mesh.m_Colors.Length == vertexCount * 3 ? 3 : 4;
        var uvArrays = new float[8][];
        var uvStrides = new int[8];
        for (int uv = 0; uv < 8; uv++)
        {
            if (target.hasUV[uv])
            {
                var uvData = mesh.GetUV(uv);
                if (uvData != null && vertexCount > 0 && uvData.Length >= vertexCount)
                {
                    uvArrays[uv] = uvData;
                    uvStrides[uv] = uvData.Length / vertexCount;
                }
            }
        }

        for (int j = 0; j < vertexCount; j++)
        {
            var vertex = new ImportedVertex
            {
                Vertex = new Vector3(-mesh.m_Vertices[j * posStride], mesh.m_Vertices[j * posStride + 1], mesh.m_Vertices[j * posStride + 2]),
                UV = new float[8][]
            };

            if (target.hasNormal && mesh.m_Normals != null && (!allowPartialChannels || j * normalStride + 2 < mesh.m_Normals.Length))
            {
                vertex.Normal = new Vector3(-mesh.m_Normals[j * normalStride], mesh.m_Normals[j * normalStride + 1], mesh.m_Normals[j * normalStride + 2]);
            }

            for (int uv = 0; uv < 8; uv++)
            {
                int uvStride = uvStrides[uv];
                if (uvStride > 0)
                {
                    var m_UV = uvArrays[uv];
                    int uvOffset = j * uvStride;
                    if (uvStride == 1)
                    {
                        vertex.UV[uv] = new[] { m_UV[uvOffset], 0f };
                    }
                    else if (uvOffset + 1 < m_UV.Length)
                    {
                        vertex.UV[uv] = new[] { m_UV[uvOffset], m_UV[uvOffset + 1] };
                    }
                }
            }

            if (target.hasTangent && mesh.m_Tangents != null)
            {
                vertex.Tangent = new Vector4(-mesh.m_Tangents[j * 4], mesh.m_Tangents[j * 4 + 1], mesh.m_Tangents[j * 4 + 2], -mesh.m_Tangents[j * 4 + 3]);
            }

            if (target.hasColor && mesh.m_Colors != null && (!allowPartialChannels || j * colorStride + 2 < mesh.m_Colors.Length))
            {
                vertex.Color = colorStride == 3
                    ? new Color(mesh.m_Colors[j * 3], mesh.m_Colors[j * 3 + 1], mesh.m_Colors[j * 3 + 2], 1.0f)
                    : new Color(mesh.m_Colors[j * 4], mesh.m_Colors[j * 4 + 1], mesh.m_Colors[j * 4 + 2], mesh.m_Colors[j * 4 + 3]);
            }

            if (mesh.m_Skin != null && j < mesh.m_Skin.Length && mesh.m_Skin[j]?.boneIndex != null && mesh.m_Skin[j]?.weight != null)
            {
                var inf = mesh.m_Skin[j];
                int rawSlots = Math.Min(inf.boneIndex.Length, inf.weight.Length);
                int slotCount = Math.Max(4, rawSlots);
                vertex.BoneIndices = new int[slotCount];
                vertex.Weights = new float[slotCount];
                for (int k = 0; k < rawSlots; k++)
                {
                    vertex.BoneIndices[k] = inf.boneIndex[k];
                    vertex.Weights[k] = inf.weight[k];
                }
            }

            target.VertexList.Add(vertex);
        }
    }
}

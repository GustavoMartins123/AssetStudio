using System;
using System.Collections.Generic;
using static AssetStudio.FbxStreamWriter;

namespace AssetStudio;

/// <summary>
/// Streams a mesh from its original representation. Diagnostics and every FBX layer enumerate
/// the same valid triangles, without retaining a second index buffer for large meshes.
/// </summary>
internal readonly struct FbxGeometryWriter(ImportedMesh mesh, ImportedFlatMeshData? flatData,
    List<ImportedVertex>? legacyVerts, int vertexCount)
{
    internal int SubmeshCount => flatData != null ? flatData.Submeshes?.Length ?? 0 : mesh.SubmeshList.Count;

    internal string Material(int index)
        => flatData != null ? flatData.Submeshes?[index]?.Material ?? string.Empty : mesh.SubmeshList[index].Material;

    internal ImportedMeshTriangles Triangles(int index)
    {
        if (flatData != null)
        {
            var sub = flatData.Submeshes?[index];
            return sub != null
                ? new ImportedMeshTriangles(sub, flatData.Indices ?? Array.Empty<int>(), vertexCount)
                : default;
        }
        return new ImportedMeshTriangles(mesh.SubmeshList[index], vertexCount);
    }

    internal void StreamVertices(FbxStreamWriter w)
    {
        using var arr = w.BeginArrayNode("Vertices", 'd', 8, vertexCount * 3);
        if (flatData != null)
        {
            var positions = flatData.Positions;
            for (int i = 0; i < vertexCount; i++)
            {
                int off = i * 3;
                arr.WriteDouble(SanitizeFinite(positions[off]));
                arr.WriteDouble(SanitizeFinite(positions[off + 1]));
                arr.WriteDouble(SanitizeFinite(positions[off + 2]));
            }
        }
        else
        {
            var verts = legacyVerts!;
            for (int i = 0; i < vertexCount; i++)
            {
                var v = verts[i].Vertex;
                arr.WriteDouble(SanitizeFinite(v.X));
                arr.WriteDouble(SanitizeFinite(v.Y));
                arr.WriteDouble(SanitizeFinite(v.Z));
            }
        }
    }

    internal List<string>? WriteLayers(FbxStreamWriter w, int[] validFacesPerSubmesh, int validFaceCount)
    {
        StreamIndices(w, validFaceCount, polygonTerminators: true);
        if (mesh.hasNormal)
            StreamLayerElementNormal(w, validFaceCount);
        if (mesh.hasUV != null)
        {
            for (int uvIndex = 0; uvIndex < mesh.hasUV.Length; uvIndex++)
            {
                if (mesh.hasUV[uvIndex])
                    StreamLayerElementUV(w, uvIndex, validFaceCount);
            }
        }
        if (mesh.hasTangent)
        {
            StreamLayerElementTangent(w, validFaceCount);
            StreamLayerElementBinormal(w, validFaceCount);
        }
        if (mesh.hasColor)
            StreamLayerElementColor(w, validFaceCount);

        var materials = SubmeshCount > 0 ? StreamMaterials(w, validFacesPerSubmesh, validFaceCount) : null;
        StreamLayer(w, mesh, SubmeshCount > 0);
        return materials;
    }

    private void StreamIndices(FbxStreamWriter w, int validFaceCount, bool polygonTerminators)
    {
        string name = polygonTerminators ? "PolygonVertexIndex" : "UVIndex";
        using var arr = w.BeginArrayNode(name, 'i', 4, validFaceCount * 3);
        if (validFaceCount == 0)
            return;
        for (int s = 0; s < SubmeshCount; s++)
        {
            foreach (var (i0, i1, i2) in Triangles(s))
            {
                arr.WriteInt(i0);
                arr.WriteInt(i1);
                arr.WriteInt(polygonTerminators ? ~i2 : i2);
            }
        }
    }

    private void StreamLayerElementNormal(FbxStreamWriter w, int validFaceCount)
    {
        w.BeginNode("LayerElementNormal", 0);
        w.WriteLeafNode("Version", 101);
        w.WriteLeafNode("Name", "");
        w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
        w.WriteLeafNode("ReferenceInformationType", "Direct");

        using (var arr = w.BeginArrayNode("Normals", 'd', 8, validFaceCount * 9))
        {
            if (validFaceCount > 0)
            {
                if (flatData != null)
                {
                    var normals = flatData.Normals;
                    int normalLen = normals?.Length ?? 0;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteFlatVec3(normals, normalLen, i0);
                            arr.WriteFlatVec3(normals, normalLen, i1);
                            arr.WriteFlatVec3(normals, normalLen, i2);
                        }
                    }
                }
                else
                {
                    var verts = legacyVerts!;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteLegacyVec3(verts[i0].Normal);
                            arr.WriteLegacyVec3(verts[i1].Normal);
                            arr.WriteLegacyVec3(verts[i2].Normal);
                        }
                    }
                }
            }
        }
        w.EndNode();
    }

    private void StreamLayerElementUV(FbxStreamWriter w, int uvIndex, int validFaceCount)
    {
        w.BeginNode("LayerElementUV", uvIndex);
        w.WriteLeafNode("Version", 101);
        w.WriteLeafNode("Name", uvIndex == 0 ? "UVMap" : $"UVMap_{uvIndex}");
        w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
        w.WriteLeafNode("ReferenceInformationType", "IndexToDirect");

        using (var uvArr = w.BeginArrayNode("UV", 'd', 8, vertexCount * 2))
        {
            if (flatData != null)
            {
                float[]? ch = (flatData.Uvs != null && uvIndex < flatData.Uvs.Length) ? flatData.Uvs[uvIndex] : null;
                int chLen = ch?.Length ?? 0;
                for (int i = 0; i < vertexCount; i++)
                {
                    int off = i * 2;
                    if (ch != null && off + 1 < chLen)
                    {
                        uvArr.WriteDouble(SanitizeFinite(ch[off]));
                        uvArr.WriteDouble(SanitizeFinite(ch[off + 1]));
                    }
                    else
                    {
                        uvArr.WriteDouble(0.0);
                        uvArr.WriteDouble(0.0);
                    }
                }
            }
            else
            {
                var verts = legacyVerts!;
                for (int i = 0; i < vertexCount; i++)
                {
                    var uvChannels = verts[i].UV;
                    if (uvChannels != null && uvIndex < uvChannels.Length && uvChannels[uvIndex] != null && uvChannels[uvIndex].Length >= 2)
                    {
                        uvArr.WriteDouble(SanitizeFinite(uvChannels[uvIndex][0]));
                        uvArr.WriteDouble(SanitizeFinite(uvChannels[uvIndex][1]));
                    }
                    else
                    {
                        uvArr.WriteDouble(0.0);
                        uvArr.WriteDouble(0.0);
                    }
                }
            }
        }
        StreamIndices(w, validFaceCount, polygonTerminators: false);
        w.EndNode();
    }

    private void StreamLayerElementTangent(FbxStreamWriter w, int validFaceCount)
    {
        w.BeginNode("LayerElementTangent", 0);
        w.WriteLeafNode("Version", 101);
        w.WriteLeafNode("Name", "");
        w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
        w.WriteLeafNode("ReferenceInformationType", "Direct");

        using (var arr = w.BeginArrayNode("Tangents", 'd', 8, validFaceCount * 9))
        {
            if (validFaceCount > 0)
            {
                if (flatData != null)
                {
                    var tangents = flatData.Tangents;
                    int tanLen = tangents?.Length ?? 0;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteFlatTangentXyz(tangents, tanLen, i0);
                            arr.WriteFlatTangentXyz(tangents, tanLen, i1);
                            arr.WriteFlatTangentXyz(tangents, tanLen, i2);
                        }
                    }
                }
                else
                {
                    var verts = legacyVerts!;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteLegacyTangentXyz(verts[i0].Tangent);
                            arr.WriteLegacyTangentXyz(verts[i1].Tangent);
                            arr.WriteLegacyTangentXyz(verts[i2].Tangent);
                        }
                    }
                }
            }
        }
        w.EndNode();
    }

    private void StreamLayerElementBinormal(FbxStreamWriter w, int validFaceCount)
    {
        w.BeginNode("LayerElementBinormal", 0);
        w.WriteLeafNode("Version", 101);
        w.WriteLeafNode("Name", "");
        w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
        w.WriteLeafNode("ReferenceInformationType", "Direct");

        using (var arr = w.BeginArrayNode("Binormals", 'd', 8, validFaceCount * 9))
        {
            if (validFaceCount > 0)
            {
                if (flatData != null)
                {
                    var normals = flatData.Normals;
                    int normLen = normals?.Length ?? 0;
                    var tangents = flatData.Tangents;
                    int tanLen = tangents?.Length ?? 0;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteFlatBinormal(normals, normLen, tangents, tanLen, i0);
                            arr.WriteFlatBinormal(normals, normLen, tangents, tanLen, i1);
                            arr.WriteFlatBinormal(normals, normLen, tangents, tanLen, i2);
                        }
                    }
                }
                else
                {
                    var verts = legacyVerts!;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteLegacyBinormal(verts[i0]);
                            arr.WriteLegacyBinormal(verts[i1]);
                            arr.WriteLegacyBinormal(verts[i2]);
                        }
                    }
                }
            }
        }
        w.EndNode();
    }

    private void StreamLayerElementColor(FbxStreamWriter w, int validFaceCount)
    {
        w.BeginNode("LayerElementColor", 0);
        w.WriteLeafNode("Version", 101);
        w.WriteLeafNode("Name", "");
        w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
        w.WriteLeafNode("ReferenceInformationType", "Direct");

        using (var arr = w.BeginArrayNode("Colors", 'd', 8, validFaceCount * 12))
        {
            if (validFaceCount > 0)
            {
                if (flatData != null)
                {
                    var colors = flatData.Colors;
                    int colLen = colors?.Length ?? 0;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteFlatColor(colors, colLen, i0);
                            arr.WriteFlatColor(colors, colLen, i1);
                            arr.WriteFlatColor(colors, colLen, i2);
                        }
                    }
                }
                else
                {
                    var verts = legacyVerts!;
                    for (int s = 0; s < SubmeshCount; s++)
                    {
                        foreach (var (i0, i1, i2) in Triangles(s))
                        {
                            arr.WriteLegacyColor(verts[i0].Color);
                            arr.WriteLegacyColor(verts[i1].Color);
                            arr.WriteLegacyColor(verts[i2].Color);
                        }
                    }
                }
            }
        }
        w.EndNode();
    }

    private List<string> StreamMaterials(FbxStreamWriter w, int[] validFacesPerSubmesh, int validFaceCount)
    {
        var materials = new List<string>(SubmeshCount);
        var slots = new Dictionary<string, int>();
        for (int s = 0; s < SubmeshCount; s++)
        {
            var name = Material(s);
            if (!string.IsNullOrEmpty(name) && slots.TryAdd(name, materials.Count))
                materials.Add(name);
        }

        w.BeginNode("LayerElementMaterial", 0);
        w.WriteLeafNode("Version", 101);
        w.WriteLeafNode("Name", "");
        w.WriteLeafNode("MappingInformationType", "ByPolygon");
        w.WriteLeafNode("ReferenceInformationType", "IndexToDirect");
        using (var arr = w.BeginArrayNode("Materials", 'i', 4, validFaceCount))
        {
            for (int s = 0; s < SubmeshCount; s++)
            {
                var name = Material(s);
                int slot = !string.IsNullOrEmpty(name) && slots.TryGetValue(name, out int index) ? index : 0;
                for (int i = 0; i < validFacesPerSubmesh[s]; i++)
                    arr.WriteInt(slot);
            }
        }
        w.EndNode();
        return materials;
    }

    private static void StreamLayer(FbxStreamWriter w, ImportedMesh mesh, bool hasSubmeshes)
    {
        w.BeginNode("Layer", 0);
        w.WriteLeafNode("Version", 100);

        if (mesh.hasNormal)
            WriteLayerRef(w, "LayerElementNormal");
        if (mesh.hasUV != null && mesh.hasUV.Length > 0 && mesh.hasUV[0])
            WriteLayerRef(w, "LayerElementUV", 0);
        if (mesh.hasTangent)
        {
            WriteLayerRef(w, "LayerElementTangent");
            WriteLayerRef(w, "LayerElementBinormal");
        }
        if (mesh.hasColor)
            WriteLayerRef(w, "LayerElementColor");
        if (hasSubmeshes)
            WriteLayerRef(w, "LayerElementMaterial");

        w.EndNode(); // Layer 0

        if (mesh.hasUV != null)
        {
            for (int uvIndex = 1; uvIndex < mesh.hasUV.Length; uvIndex++)
            {
                if (mesh.hasUV[uvIndex])
                {
                    w.BeginNode("Layer", uvIndex);
                    w.WriteLeafNode("Version", 100);
                    WriteLayerRef(w, "LayerElementUV", uvIndex);
                    w.EndNode();
                }
            }
        }
    }

    private static void WriteLayerRef(FbxStreamWriter w, string typeName, int index = 0)
    {
        w.BeginNode("LayerElement");
        w.WriteLeafNode("Type", typeName);
        w.WriteLeafNode("TypedIndex", index);
        w.EndNode();
    }
}

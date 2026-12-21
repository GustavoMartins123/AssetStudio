using System;
using System.Collections.Generic;

namespace AssetStudio
{
    public sealed partial class GltfExporter
    {
        private readonly record struct MeshMorphAccessors(
            List<Dictionary<string, int>>? Targets, List<string>? Names, List<float>? FullWeights);

        private readonly record struct VertexColors(int? Opaque, int? Blend);

        private Dictionary<string, int> WriteVertexAttributes(ImportedMesh mesh, ImportedFlatMeshData? flatData,
            int vertexCount, List<GltfPrimitivePayload> primitives, in MeshSkinPlan skin, out VertexColors colors)
        {
            var sharedAttributes = new Dictionary<string, int>(StringComparer.Ordinal);
            if (flatData != null)
                WriteFlatAttributes(mesh, flatData, vertexCount, sharedAttributes, skin);
            else
                WriteObjectAttributes(mesh, vertexCount, sharedAttributes, skin);

            colors = default;
            if ((_exportVertexColors || ExportVertexColors) && mesh.hasColor
                && (flatData == null || (flatData.Colors != null && flatData.Colors.Length >= vertexCount * 4)))
            {
                colors = WriteVertexColors(mesh, flatData, vertexCount, primitives, default);
            }
            return sharedAttributes;
        }

        private void WriteFlatAttributes(ImportedMesh mesh, ImportedFlatMeshData flatData, int vertexCount,
            Dictionary<string, int> sharedAttributes, in MeshSkinPlan skin)
        {
            sharedAttributes["POSITION"] = _buffer.AddPositionsAccessorFromFlat(
                flatData.Positions,
                vertexCount,
                _scaleFactor,
                skin.ApplyMeshToArmature,
                skin.MeshToArmature,
                TargetArrayBuffer);

            if (mesh.hasNormal && flatData.Normals != null && flatData.Normals.Length >= vertexCount * 3)
            {
                sharedAttributes["NORMAL"] = _buffer.AddNormalsAccessorFromFlat(
                    flatData.Normals,
                    vertexCount,
                    skin.ApplyMeshToArmature,
                    skin.NormalMatrix,
                    TargetArrayBuffer);
            }

            if (mesh.hasTangent && flatData.Tangents != null && flatData.Tangents.Length >= vertexCount * 4)
            {
                sharedAttributes["TANGENT"] = _buffer.AddTangentsAccessorFromFlat(
                    flatData.Tangents,
                    vertexCount,
                    skin.ApplyMeshToArmature,
                    skin.MeshToArmature,
                    skin.FlipWinding,
                    TargetArrayBuffer);
            }

            if (mesh.hasUV != null && flatData.Uvs != null)
            {
                int gltfTexCoordSlot = 0;
                for (int uv = 0; uv < mesh.hasUV.Length && uv < flatData.Uvs.Length; uv++)
                {
                    if (!mesh.hasUV[uv]) continue;
                    var uvArr = flatData.Uvs[uv];
                    if (uvArr != null && uvArr.Length >= vertexCount * 2)
                    {
                        sharedAttributes[$"TEXCOORD_{gltfTexCoordSlot}"] = _buffer.AddUvsAccessorFromFlat(uvArr, vertexCount, TargetArrayBuffer);
                        gltfTexCoordSlot++;
                    }
                }
            }
        }

        private void WriteObjectAttributes(ImportedMesh mesh, int vertexCount,
            Dictionary<string, int> sharedAttributes, in MeshSkinPlan skin)
        {
            var positions = new System.Numerics.Vector3[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                var v = mesh.VertexList[i].Vertex;
                var pos = new System.Numerics.Vector3(
                    SanitizeFloat(v.X * _scaleFactor),
                    SanitizeFloat(v.Y * _scaleFactor),
                    SanitizeFloat(v.Z * _scaleFactor));
                if (skin.ApplyMeshToArmature)
                {
                    pos = System.Numerics.Vector3.Transform(pos, skin.MeshToArmature);
                }
                positions[i] = new System.Numerics.Vector3(
                    SanitizeFloat(pos.X),
                    SanitizeFloat(pos.Y),
                    SanitizeFloat(pos.Z));
            }
            sharedAttributes["POSITION"] = _buffer.AddVec3Accessor(positions, includeMinMax: true, target: TargetArrayBuffer);

            if (mesh.hasNormal)
            {
                var normals = new System.Numerics.Vector3[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    var n = mesh.VertexList[i].Normal;
                    var nv = new System.Numerics.Vector3(SanitizeFloat(n.X), SanitizeFloat(n.Y), SanitizeFloat(n.Z));
                    if (skin.ApplyMeshToArmature)
                    {
                        nv = System.Numerics.Vector3.TransformNormal(nv, skin.NormalMatrix);
                    }
                    normals[i] = NormalizeVector3Safe(nv, System.Numerics.Vector3.UnitY);
                }
                sharedAttributes["NORMAL"] = _buffer.AddVec3Accessor(normals, includeMinMax: false, target: TargetArrayBuffer);
            }

            if (mesh.hasTangent)
            {
                var tangents = new System.Numerics.Vector4[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    var t = mesh.VertexList[i].Tangent;
                    var tv = new System.Numerics.Vector3(SanitizeFloat(t.X), SanitizeFloat(t.Y), SanitizeFloat(t.Z));
                    if (skin.ApplyMeshToArmature)
                    {
                        tv = System.Numerics.Vector3.TransformNormal(tv, skin.MeshToArmature);
                    }
                    var xyz = NormalizeVector3Safe(tv, System.Numerics.Vector3.UnitX);
                    float w = SanitizeFloat(t.W, 1f) < 0f ? -1f : 1f;
                    if (skin.FlipWinding) w = -w;
                    tangents[i] = new System.Numerics.Vector4(xyz.X, xyz.Y, xyz.Z, w);
                }
                sharedAttributes["TANGENT"] = _buffer.AddVec4Accessor(tangents, target: TargetArrayBuffer);
            }

            if (mesh.hasUV != null)
            {
                int gltfTexCoordSlot = 0;
                for (int uv = 0; uv < mesh.hasUV.Length; uv++)
                {
                    if (!mesh.hasUV[uv])
                    {
                        continue;
                    }

                    bool hasAnyUvData = false;
                    var uvs = new System.Numerics.Vector2[vertexCount];
                    for (int i = 0; i < vertexCount; i++)
                    {
                        var uvChannels = mesh.VertexList[i].UV;
                        if (uvChannels != null && uv < uvChannels.Length && uvChannels[uv] != null && uvChannels[uv].Length >= 2)
                        {
                            hasAnyUvData = true;
                            float u = SanitizeFloat(uvChannels[uv][0]);
                            // Unity textures are exported flipped top-down (flip=true), and glTF (0,0) is TOP-LEFT:
                            // v_gltf = 1 - v_unity.
                            float v = SanitizeFloat(1f - uvChannels[uv][1]);
                            uvs[i] = new System.Numerics.Vector2(u, v);
                        }
                        else if (uvChannels != null && uv < uvChannels.Length && uvChannels[uv] != null && uvChannels[uv].Length == 1)
                        {
                            hasAnyUvData = true;
                            uvs[i] = new System.Numerics.Vector2(SanitizeFloat(uvChannels[uv][0]), 1f);
                        }
                    }

                    if (hasAnyUvData)
                    {
                        sharedAttributes[$"TEXCOORD_{gltfTexCoordSlot}"] = _buffer.AddVec2Accessor(uvs, target: TargetArrayBuffer);
                        gltfTexCoordSlot++;
                    }
                }
            }
        }

        private bool UsesBlendColors(int? material)
            => material.HasValue && material.Value >= 0 && material.Value < _materials.Count
                && string.Equals(_materials[material.Value].AlphaMode, "BLEND", StringComparison.Ordinal);

        private VertexColors WriteVertexColors(ImportedMesh mesh, ImportedFlatMeshData? flatData, int vertexCount,
            List<GltfPrimitivePayload> primitives, VertexColors existing)
        {
            bool needsOpaque = false;
            bool needsBlend = false;
            foreach (var primitive in primitives)
            {
                if (UsesBlendColors(primitive.MaterialIndex)) needsBlend = true;
                else needsOpaque = true;
            }

            var (opaque, blend) = existing;
            if (needsOpaque && !opaque.HasValue)
                opaque = WriteVertexColorAccessor(mesh, flatData, vertexCount, forceOpaque: true);
            if (needsBlend && !blend.HasValue)
                blend = WriteVertexColorAccessor(mesh, flatData, vertexCount, forceOpaque: false);
            return new(opaque, blend);
        }

        private int WriteVertexColorAccessor(ImportedMesh mesh, ImportedFlatMeshData? flatData, int vertexCount, bool forceOpaque)
        {
            if (flatData?.Colors is { } flatColors)
                return _buffer.AddColorsAccessorFromFlat(flatColors, vertexCount, forceOpaque, TargetArrayBuffer);

            var colors = new System.Numerics.Vector4[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                var c = mesh.VertexList[i].Color;
                colors[i] = new System.Numerics.Vector4(
                    Clamp01(SanitizeFloat(c.R, 1f)),
                    Clamp01(SanitizeFloat(c.G, 1f)),
                    Clamp01(SanitizeFloat(c.B, 1f)),
                    forceOpaque ? 1f : Clamp01(SanitizeFloat(c.A, 1f)));
            }
            return _buffer.AddVec4Accessor(colors, target: TargetArrayBuffer);
        }

        private Dictionary<string, int> PrimitiveAttributes(Dictionary<string, int> shared, VertexColors colors, int? material)
        {
            var attributes = new Dictionary<string, int>(shared, StringComparer.Ordinal);
            if (colors.Opaque.HasValue || colors.Blend.HasValue)
            {
                int? accessor = UsesBlendColors(material)
                    ? colors.Blend ?? colors.Opaque
                    : colors.Opaque ?? colors.Blend;
                if (accessor.HasValue)
                    attributes["COLOR_0"] = accessor.Value;
            }
            return attributes;
        }

        private MeshMorphAccessors WriteMorphTargets(ImportedMesh mesh, ImportedMorph? morph, int vertexCount, in MeshSkinPlan skin)
        {
            if (morph?.Channels == null || morph.Channels.Count == 0)
                return default;

            var morphTargets = new List<Dictionary<string, int>>(morph.Channels.Count);
            var targetNames = new List<string>(morph.Channels.Count);
            var targetFullWeights = new List<float>(morph.Channels.Count);

            for (int c = 0; c < morph.Channels.Count; c++)
            {
                var channel = morph.Channels[c];
                if (channel == null || channel.KeyframeList == null || channel.KeyframeList.Count == 0)
                {
                    continue;
                }

                // Select the primary full-weight keyframe (usually the last/highest-weight keyframe).
                var keyframe = channel.KeyframeList[channel.KeyframeList.Count - 1];
                for (int k = 0; k < channel.KeyframeList.Count; k++)
                {
                    if (channel.KeyframeList[k].Weight >= keyframe.Weight)
                    {
                        keyframe = channel.KeyframeList[k];
                    }
                }

                var posDeltas = new System.Numerics.Vector3[vertexCount];
                var normDeltas = (keyframe.hasNormals && mesh.hasNormal) ? new System.Numerics.Vector3[vertexCount] : null;
                var tanDeltas = (keyframe.hasTangents && mesh.hasTangent) ? new System.Numerics.Vector3[vertexCount] : null;

                if (keyframe.VertexList != null)
                {
                    for (int mvIdx = 0; mvIdx < keyframe.VertexList.Count; mvIdx++)
                    {
                        var mv = keyframe.VertexList[mvIdx];
                        if (mv == null || mv.Index >= (uint)vertexCount)
                        {
                            continue;
                        }

                        int vIdx = (int)mv.Index;
                        var basePos = mesh.VertexList[vIdx].Vertex;
                        // ImportedMorphVertex.Vertex.Vertex is absolute (base + delta), already in RH space.
                        var dp = new System.Numerics.Vector3(
                            SanitizeFloat((mv.Vertex.Vertex.X - basePos.X) * _scaleFactor),
                            SanitizeFloat((mv.Vertex.Vertex.Y - basePos.Y) * _scaleFactor),
                            SanitizeFloat((mv.Vertex.Vertex.Z - basePos.Z) * _scaleFactor));
                        if (skin.ApplyMeshToArmature)
                        {
                            dp = System.Numerics.Vector3.TransformNormal(dp, skin.MeshToArmature);
                        }
                        posDeltas[vIdx] = new System.Numerics.Vector3(
                            SanitizeFloat(dp.X),
                            SanitizeFloat(dp.Y),
                            SanitizeFloat(dp.Z));

                        if (normDeltas != null)
                        {
                            // ImportedMorphVertex.Vertex.Normal is already a delta in RH space.
                            var dn = new System.Numerics.Vector3(
                                SanitizeFloat(mv.Vertex.Normal.X),
                                SanitizeFloat(mv.Vertex.Normal.Y),
                                SanitizeFloat(mv.Vertex.Normal.Z));
                            if (skin.ApplyMeshToArmature)
                            {
                                dn = System.Numerics.Vector3.TransformNormal(dn, skin.NormalMatrix);
                            }
                            normDeltas[vIdx] = new System.Numerics.Vector3(
                                SanitizeFloat(dn.X),
                                SanitizeFloat(dn.Y),
                                SanitizeFloat(dn.Z));
                        }

                        if (tanDeltas != null)
                        {
                            // glTF morph target TANGENT is VEC3 (no W component).
                            var dt = new System.Numerics.Vector3(
                                SanitizeFloat(mv.Vertex.Tangent.X),
                                SanitizeFloat(mv.Vertex.Tangent.Y),
                                SanitizeFloat(mv.Vertex.Tangent.Z));
                            if (skin.ApplyMeshToArmature)
                            {
                                dt = System.Numerics.Vector3.TransformNormal(dt, skin.MeshToArmature);
                            }
                            tanDeltas[vIdx] = new System.Numerics.Vector3(
                                SanitizeFloat(dt.X),
                                SanitizeFloat(dt.Y),
                                SanitizeFloat(dt.Z));
                        }
                    }
                }

                var targetDict = new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    ["POSITION"] = _buffer.AddVec3Accessor(posDeltas, includeMinMax: true, target: TargetArrayBuffer)
                };
                if (normDeltas != null)
                {
                    targetDict["NORMAL"] = _buffer.AddVec3Accessor(normDeltas, includeMinMax: false, target: TargetArrayBuffer);
                }
                if (tanDeltas != null)
                {
                    targetDict["TANGENT"] = _buffer.AddVec3Accessor(tanDeltas, includeMinMax: false, target: TargetArrayBuffer);
                }

                morphTargets.Add(targetDict);
                targetNames.Add(string.IsNullOrEmpty(channel.Name) ? $"Target_{morphTargets.Count - 1}" : channel.Name);
                float fullWeight = SanitizeFloat(keyframe.Weight, 100f);
                targetFullWeights.Add(fullWeight > 1e-4f ? fullWeight : 100f);
            }

            return morphTargets.Count == 0 ? default : new(morphTargets, targetNames, targetFullWeights);
        }
    }
}

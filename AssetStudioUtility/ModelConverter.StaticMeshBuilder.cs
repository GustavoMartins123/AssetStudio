using System;
using System.Collections.Generic;

namespace AssetStudio;

public partial class ModelConverter
{
    private ImportedMesh BindStaticMeshInstance(Renderer meshR, Mesh mesh, ImportedMesh iMesh,
        GameObject? m_GameObject2, ImportedFrame? resolvedTargetFrame, int firstSubMesh,
        List<string>? preResolvedSubmeshMaterials, CachedConvertedStaticMesh cachedStatic)
    {
        iMesh.GeometryKey = cachedStatic.GeometryKey;
        iMesh.hasNormal = cachedStatic.HasNormal;
        iMesh.hasUV = cachedStatic.HasUV;
        iMesh.hasTangent = cachedStatic.HasTangent;
        iMesh.hasColor = cachedStatic.HasColor;

        int cachedSubCount = cachedStatic.SubmeshRanges.Length;
        var cachedResolvedUnityMats = preResolvedSubmeshMaterials == null && _hideAuxiliaryAndShadowOnlyRenderers
            ? new List<Material?>(cachedSubCount)
            : null;
        var cachedConvertedMats = preResolvedSubmeshMaterials == null && _hideAuxiliaryAndShadowOnlyRenderers
            ? new List<ImportedMaterial>(cachedSubCount)
            : null;

        var instanceSubmeshes = new ImportedFlatSubmesh[cachedSubCount];
        for (int i = 0; i < cachedSubCount; i++)
        {
            string matName;
            if (preResolvedSubmeshMaterials != null && i < preResolvedSubmeshMaterials.Count)
            {
                matName = preResolvedSubmeshMaterials[i];
            }
            else
            {
                Material? mat = ResolveRendererSubmeshMaterial(meshR, mesh, i, firstSubMesh);
                ImportedMaterial iMat = ConvertMaterial(mat);
                cachedResolvedUnityMats?.Add(mat);
                cachedConvertedMats?.Add(iMat);
                matName = iMat.Name;
            }

            var range = cachedStatic.SubmeshRanges[i];
            instanceSubmeshes[i] = new ImportedFlatSubmesh
            {
                Material = matName,
                BaseVertex = range.BaseVertex,
                IndexOffset = range.IndexOffset,
                IndexCount = range.IndexCount
            };
        }

        if (preResolvedSubmeshMaterials == null && _hideAuxiliaryAndShadowOnlyRenderers && resolvedTargetFrame != null)
        {
            EvaluateAndApplySceneRendererVisibility(meshR, m_GameObject2, resolvedTargetFrame, cachedResolvedUnityMats!, cachedConvertedMats!);
        }

        if (cachedStatic.TemplateFlatData != null)
        {
            var template = cachedStatic.TemplateFlatData;
            iMesh.SetFlatData(new ImportedFlatMeshData
            {
                VertexCount = template.VertexCount,
                Positions = template.Positions,
                Normals = template.Normals,
                Tangents = template.Tangents,
                Colors = template.Colors,
                Uvs = template.Uvs,
                Indices = template.Indices,
                Submeshes = instanceSubmeshes
            });
        }
        else if (cachedStatic.TemplateSpilledData != null)
        {
            iMesh.SetSpilledFlatData(cachedStatic.TemplateSpilledData.WithSubmeshes(instanceSubmeshes));
        }

        return iMesh;
    }

    private readonly record struct StaticSubmesh(
        int FirstFace, int ActualFaces, uint FirstVertex, int BaseVertex, string MaterialName);

    private List<StaticSubmesh> PrepareStaticSubmeshes(Renderer meshR, Mesh mesh, GameObject? m_GameObject2,
        ImportedFrame? resolvedTargetFrame, int firstSubMesh, HashSet<int>? subHashSet,
        List<string>? preResolvedSubmeshMaterials, out int totalIndexCount)
    {
        int subMeshTotal = mesh.m_SubMeshes?.Length ?? 0;
        var resolvedUnityMaterials = preResolvedSubmeshMaterials == null && _hideAuxiliaryAndShadowOnlyRenderers
            ? new List<Material?>(subMeshTotal)
            : null;
        var convertedMaterials = preResolvedSubmeshMaterials == null && _hideAuxiliaryAndShadowOnlyRenderers
            ? new List<ImportedMaterial>(subMeshTotal)
            : null;

        var includedSubmeshes = new List<StaticSubmesh>(
            subHashSet != null && subHashSet.Count > 0 ? subHashSet.Count : subMeshTotal);

        int firstFace = 0;
        totalIndexCount = 0;
        int preMatIdx = 0;
        int rawIndicesCount = mesh.m_Indices?.Count ?? 0;
        for (int i = 0; i < subMeshTotal; i++)
        {
            var submesh = mesh.m_SubMeshes![i];
            int numFaces = (int)submesh.indexCount / 3;
            if (subHashSet != null && subHashSet.Count > 0 && !subHashSet.Contains(i))
            {
                firstFace += numFaces;
                continue;
            }

            string matName;
            if (preResolvedSubmeshMaterials != null && preMatIdx < preResolvedSubmeshMaterials.Count)
            {
                matName = preResolvedSubmeshMaterials[preMatIdx++];
            }
            else
            {
                Material? mat = ResolveRendererSubmeshMaterial(meshR, mesh, i, firstSubMesh);
                ImportedMaterial iMat = ConvertMaterial(mat);
                resolvedUnityMaterials?.Add(mat);
                convertedMaterials?.Add(iMat);
                matName = iMat.Name;
            }

            int baseVertex = checked((int)(submesh.firstVertex + submesh.baseVertex));
            int actualFaces = 0;
            if (numFaces > 0 && firstFace * 3 + 2 < rawIndicesCount)
            {
                int availableFaces = (rawIndicesCount - firstFace * 3) / 3;
                actualFaces = Math.Min(numFaces, availableFaces);
            }

            includedSubmeshes.Add(new StaticSubmesh(firstFace, actualFaces, submesh.firstVertex, baseVertex, matName));
            totalIndexCount += actualFaces * 3;
            firstFace += numFaces;
        }

        if (preResolvedSubmeshMaterials == null && _hideAuxiliaryAndShadowOnlyRenderers && resolvedTargetFrame != null)
        {
            EvaluateAndApplySceneRendererVisibility(meshR, m_GameObject2, resolvedTargetFrame, resolvedUnityMaterials!, convertedMaterials!);
        }
        return includedSubmeshes;
    }

    private void StoreStaticGeometry(Mesh mesh, ImportedMesh iMesh, ImportedFlatMeshData flatData, bool combine)
    {
        var flatSubmeshes = flatData.Submeshes;
        long flatBytes = flatData.EstimateByteSize();
        bool shouldSpill = _tempBlobStore != null
            && flatData.VertexCount > 0
            && (_unspilledFlatMeshBytes + flatBytes > _flatMeshSpillBudgetBytes);

        if (!combine)
        {
            var geomKey = BuildStaticMeshGeometryKey(mesh);
            iMesh.GeometryKey = geomKey;
            var cachedRanges = new (int BaseVertex, int IndexOffset, int IndexCount)[flatSubmeshes.Length];
            for (int s = 0; s < flatSubmeshes.Length; s++)
            {
                cachedRanges[s] = (flatSubmeshes[s].BaseVertex, flatSubmeshes[s].IndexOffset, flatSubmeshes[s].IndexCount);
            }

            ImportedSpilledFlatMesh? spilled = null;
            if (shouldSpill)
            {
                spilled = ImportedSpilledFlatMesh.Spill(_tempBlobStore!, flatData);
                iMesh.SetSpilledFlatData(spilled);
            }
            else
            {
                iMesh.SetFlatData(flatData);
                _unspilledFlatMeshBytes += flatBytes;
            }
            _staticMeshGeometryCache[mesh] = new CachedConvertedStaticMesh
            {
                GeometryKey = geomKey,
                HasNormal = iMesh.hasNormal,
                HasUV = iMesh.hasUV,
                HasTangent = iMesh.hasTangent,
                HasColor = iMesh.hasColor,
                TemplateFlatData = shouldSpill ? null : flatData,
                TemplateSpilledData = spilled,
                SubmeshRanges = cachedRanges
            };
        }
        else if (shouldSpill)
        {
            iMesh.SetSpilledFlatData(ImportedSpilledFlatMesh.Spill(_tempBlobStore!, flatData));
        }
        else
        {
            iMesh.SetFlatData(flatData);
            _unspilledFlatMeshBytes += flatBytes;
        }
    }

    private sealed class StaticMeshBuilder
    {
        private int[]? _compactRemapBuffer;
        private readonly List<int> _compactUsedVertices = new();

        internal void Clear()
        {
            _compactRemapBuffer = null;
            _compactUsedVertices.Clear();
        }

        internal ImportedFlatMeshData Build(Mesh mesh, ImportedMesh target, List<StaticSubmesh> parts,
            int indexCount, bool combine, ImportedFrame root)
        {
            int rawCount = mesh.m_Vertices != null ? mesh.m_VertexCount : 0;
            int[] indices = indexCount > 0 ? new int[indexCount] : Array.Empty<int>();
            var submeshes = parts.Count > 0 ? new ImportedFlatSubmesh[parts.Count] : Array.Empty<ImportedFlatSubmesh>();
            int vertexCount = BuildIndices(mesh, parts, rawCount, combine, indices, submeshes, out bool compact);
            var transform = PrepareTransform(target, root, combine, vertexCount, indices, submeshes);
            return BuildChannels(mesh, target, rawCount, vertexCount, compact, indices, submeshes, transform);
        }

        private static int MapVertex(int index, int[] remap, List<int> used)
        {
            int mapped = remap[index];
            if (mapped >= 0)
                return mapped;
            mapped = used.Count;
            remap[index] = mapped;
            used.Add(index);
            return mapped;
        }

        private int BuildIndices(Mesh mesh, List<StaticSubmesh> includedSubmeshes, int rawVertexCount,
            bool tryCompact, int[] flatIndices, ImportedFlatSubmesh[] flatSubmeshes, out bool compacted)
        {
            var rawIndices = mesh.m_Indices;
            if (tryCompact && rawVertexCount > 0 && includedSubmeshes.Count > 0)
            {
                if (_compactRemapBuffer == null || _compactRemapBuffer.Length < rawVertexCount)
                {
                    int newLen = Math.Max(rawVertexCount, _compactRemapBuffer != null ? _compactRemapBuffer.Length * 2 : 4096);
                    _compactRemapBuffer = new int[newLen];
                    Array.Fill(_compactRemapBuffer, -1);
                }

                var remap = _compactRemapBuffer;
                var usedVerts = _compactUsedVertices;
                usedVerts.Clear();
                int outIdx = 0;
                bool outOfRange = false;

                for (int s = 0; s < includedSubmeshes.Count; s++)
                {
                    var sub = includedSubmeshes[s];
                    int indexOffset = outIdx;
                    int endFace = sub.FirstFace + sub.ActualFaces;
                    if (rawIndices != null)
                    {
                        for (int f = sub.FirstFace; f < endFace; f++)
                        {
                            int f3 = f * 3;
                            int i0 = (int)(rawIndices[f3 + 2] - sub.FirstVertex) + sub.BaseVertex;
                            int i1 = (int)(rawIndices[f3 + 1] - sub.FirstVertex) + sub.BaseVertex;
                            int i2 = (int)(rawIndices[f3] - sub.FirstVertex) + sub.BaseVertex;
                            if ((uint)i0 >= (uint)rawVertexCount || (uint)i1 >= (uint)rawVertexCount || (uint)i2 >= (uint)rawVertexCount)
                            {
                                outOfRange = true;
                                break;
                            }
                            flatIndices[outIdx++] = MapVertex(i0, remap, usedVerts);
                            flatIndices[outIdx++] = MapVertex(i1, remap, usedVerts);
                            flatIndices[outIdx++] = MapVertex(i2, remap, usedVerts);
                        }
                    }

                    if (outOfRange)
                    {
                        break;
                    }

                    flatSubmeshes[s] = new ImportedFlatSubmesh
                    {
                        Material = sub.MaterialName,
                        BaseVertex = 0,
                        IndexOffset = indexOffset,
                        IndexCount = sub.ActualFaces * 3
                    };
                }

                for (int k = 0; k < usedVerts.Count; k++)
                {
                    remap[usedVerts[k]] = -1;
                }

                if (!outOfRange)
                {
                    compacted = true;
                    return usedVerts.Count;
                }

                usedVerts.Clear();
            }

            {
                int outIdx = 0;
                for (int s = 0; s < includedSubmeshes.Count; s++)
                {
                    var sub = includedSubmeshes[s];
                    int indexOffset = outIdx;
                    int endFace = sub.FirstFace + sub.ActualFaces;
                    if (rawIndices != null)
                    {
                        for (int f = sub.FirstFace; f < endFace; f++)
                        {
                            int f3 = f * 3;
                            flatIndices[outIdx++] = (int)(rawIndices[f3 + 2] - sub.FirstVertex);
                            flatIndices[outIdx++] = (int)(rawIndices[f3 + 1] - sub.FirstVertex);
                            flatIndices[outIdx++] = (int)(rawIndices[f3] - sub.FirstVertex);
                        }
                    }

                    flatSubmeshes[s] = new ImportedFlatSubmesh
                    {
                        Material = sub.MaterialName,
                        BaseVertex = sub.BaseVertex,
                        IndexOffset = indexOffset,
                        IndexCount = sub.ActualFaces * 3
                    };
                }

                compacted = false;
                return rawVertexCount;
            }
        }

        private readonly record struct BatchTransform(bool Apply, System.Numerics.Matrix4x4 Inverse,
            System.Numerics.Matrix4x4 NormalMatrix, bool FlipWinding);

        private static BatchTransform PrepareTransform(ImportedMesh iMesh, ImportedFrame root, bool combine,
            int outVertexCount, int[] flatIndices, ImportedFlatSubmesh[] flatSubmeshes)
        {
            // Compute unbake transform once for static-batched meshes before converting only the compacted vertices.
            bool applyUnbake = false;
            var invGlobal = System.Numerics.Matrix4x4.Identity;
            var normalMatrix = System.Numerics.Matrix4x4.Identity;
            bool flipWinding = false;
            if (combine && root != null && outVertexCount > 0)
            {
                var meshFrame = iMesh.TargetFrame ?? FindFrameForMesh(root, iMesh.Path);
                if (meshFrame != null)
                {
                    var globalMatrix = ComputeFrameGlobalMatrix(meshFrame);
                    if (!globalMatrix.IsIdentity && System.Numerics.Matrix4x4.Invert(globalMatrix, out invGlobal))
                    {
                        applyUnbake = true;
                        normalMatrix = BuildNormalMatrix(invGlobal, out flipWinding);
                    }
                }
            }

            if (applyUnbake && flipWinding && flatIndices.Length >= 3)
            {
                for (int s = 0; s < flatSubmeshes.Length; s++)
                {
                    var fs = flatSubmeshes[s];
                    int end = fs.IndexOffset + fs.IndexCount;
                    for (int t = fs.IndexOffset; t + 2 < end; t += 3)
                    {
                        (flatIndices[t + 1], flatIndices[t + 2]) = (flatIndices[t + 2], flatIndices[t + 1]);
                    }
                }
            }
            return new BatchTransform(applyUnbake, invGlobal, normalMatrix, flipWinding);
        }

        private static void TransformDirNormalized(
            float dx,
            float dy,
            float dz,
            in System.Numerics.Matrix4x4 matrix,
            out float ox,
            out float oy,
            out float oz)
        {
            float sx = float.IsFinite(dx) ? dx : 0f;
            float sy = float.IsFinite(dy) ? dy : 0f;
            float sz = float.IsFinite(dz) ? dz : 0f;
            var transformed = System.Numerics.Vector3.TransformNormal(new System.Numerics.Vector3(sx, sy, sz), matrix);
            float lenSq = transformed.LengthSquared();
            if (lenSq > 1e-12f && float.IsFinite(lenSq))
            {
                float invLen = 1f / MathF.Sqrt(lenSq);
                ox = transformed.X * invLen;
                oy = transformed.Y * invLen;
                oz = transformed.Z * invLen;
                return;
            }

            float origLenSq = dx * dx + dy * dy + dz * dz;
            if (origLenSq > 1e-12f && float.IsFinite(origLenSq))
            {
                float invLen = 1f / MathF.Sqrt(origLenSq);
                ox = dx * invLen;
                oy = dy * invLen;
                oz = dz * invLen;
                return;
            }

            ox = 0f;
            oy = 0f;
            oz = 0f;
        }

        private ImportedFlatMeshData BuildChannels(Mesh mesh, ImportedMesh iMesh, int rawVertexCount,
            int outVertexCount, bool canCompactBeforeAlloc, int[] flatIndices, ImportedFlatSubmesh[] flatSubmeshes,
            in BatchTransform transform)
        {
            var (applyUnbake, invGlobal, normalMatrix, flipWinding) = transform;
            var positions = outVertexCount > 0 ? new float[checked(outVertexCount * 3)] : Array.Empty<float>();
            bool writeNormals = iMesh.hasNormal && mesh.m_Normals != null && outVertexCount > 0;
            bool writeTangents = iMesh.hasTangent && mesh.m_Tangents != null && outVertexCount > 0;
            bool writeColors = iMesh.hasColor && mesh.m_Colors != null && outVertexCount > 0;
            float[]? normals = writeNormals ? new float[checked(outVertexCount * 3)] : null;
            float[]? tangents = writeTangents ? new float[checked(outVertexCount * 4)] : null;
            float[]? colors = writeColors ? new float[checked(outVertexCount * 4)] : null;

            float[]?[]? srcUvArrays = null;
            int[]? srcUvStrides = null;
            float[]?[]? dstUvArrays = null;
            int activeUvCount = 0;
            if (outVertexCount > 0 && rawVertexCount > 0)
            {
                for (int uv = 0; uv < 8; uv++)
                {
                    if (!iMesh.hasUV[uv]) continue;
                    var uvData = mesh.GetUV(uv);
                    if (uvData != null && uvData.Length >= rawVertexCount)
                    {
                        srcUvArrays ??= new float[8][];
                        srcUvStrides ??= new int[8];
                        dstUvArrays ??= new float[8][];
                        srcUvArrays[uv] = uvData;
                        srcUvStrides[uv] = uvData.Length / rawVertexCount;
                        dstUvArrays[uv] = new float[checked(outVertexCount * 2)];
                        activeUvCount++;
                    }
                }
            }

            if (outVertexCount > 0 && mesh.m_Vertices != null)
            {
                var rawVerts = mesh.m_Vertices;
                int posStride = rawVerts.Length == rawVertexCount * 4 ? 4 : 3;
                var rawNormals = mesh.m_Normals;
                int normStride = writeNormals && rawNormals!.Length == rawVertexCount * 4 ? 4 : 3;
                var rawTangents = mesh.m_Tangents;
                var rawColors = mesh.m_Colors;
                bool colorIsRgb3 = writeColors && rawColors!.Length == rawVertexCount * 3;
                var usedVerts = _compactUsedVertices;

                if (applyUnbake)
                {
                    for (int d = 0; d < outVertexCount; d++)
                    {
                        int srcIdx = canCompactBeforeAlloc ? usedVerts[d] : d;
                        int d3 = d * 3;
                        int pOff = srcIdx * posStride;
                        var localPos = System.Numerics.Vector3.Transform(
                            new System.Numerics.Vector3(-rawVerts[pOff], rawVerts[pOff + 1], rawVerts[pOff + 2]),
                            invGlobal);
                        positions[d3] = float.IsFinite(localPos.X) ? localPos.X : 0f;
                        positions[d3 + 1] = float.IsFinite(localPos.Y) ? localPos.Y : 0f;
                        positions[d3 + 2] = float.IsFinite(localPos.Z) ? localPos.Z : 0f;

                        if (normals != null && rawNormals != null)
                        {
                            int nOff = srcIdx * normStride;
                            TransformDirNormalized(
                                -rawNormals[nOff], rawNormals[nOff + 1], rawNormals[nOff + 2],
                                in normalMatrix,
                                out normals[d3], out normals[d3 + 1], out normals[d3 + 2]);
                        }

                        if (tangents != null && rawTangents != null)
                        {
                            int d4 = d * 4;
                            int tOff = srcIdx * 4;
                            float tw = -rawTangents[tOff + 3];
                            float w = float.IsFinite(tw) ? tw : 1f;
                            TransformDirNormalized(
                                -rawTangents[tOff], rawTangents[tOff + 1], rawTangents[tOff + 2],
                                in invGlobal,
                                out tangents[d4], out tangents[d4 + 1], out tangents[d4 + 2]);
                            tangents[d4 + 3] = flipWinding ? -w : w;
                        }
                    }
                }
                else
                {
                    for (int d = 0; d < outVertexCount; d++)
                    {
                        int srcIdx = canCompactBeforeAlloc ? usedVerts[d] : d;
                        int d3 = d * 3;
                        int pOff = srcIdx * posStride;
                        positions[d3] = -rawVerts[pOff];
                        positions[d3 + 1] = rawVerts[pOff + 1];
                        positions[d3 + 2] = rawVerts[pOff + 2];

                        if (normals != null && rawNormals != null)
                        {
                            int nOff = srcIdx * normStride;
                            normals[d3] = -rawNormals[nOff];
                            normals[d3 + 1] = rawNormals[nOff + 1];
                            normals[d3 + 2] = rawNormals[nOff + 2];
                        }

                        if (tangents != null && rawTangents != null)
                        {
                            int d4 = d * 4;
                            int tOff = srcIdx * 4;
                            tangents[d4] = -rawTangents[tOff];
                            tangents[d4 + 1] = rawTangents[tOff + 1];
                            tangents[d4 + 2] = rawTangents[tOff + 2];
                            tangents[d4 + 3] = -rawTangents[tOff + 3];
                        }
                    }
                }

                if (colors != null && rawColors != null)
                {
                    if (!canCompactBeforeAlloc && !colorIsRgb3 && colors.Length <= rawColors.Length)
                    {
                        rawColors.AsSpan(0, colors.Length).CopyTo(colors);
                    }
                    else if (colorIsRgb3)
                    {
                        for (int d = 0; d < outVertexCount; d++)
                        {
                            int srcIdx = canCompactBeforeAlloc ? usedVerts[d] : d;
                            int d4 = d * 4;
                            int cOff = srcIdx * 3;
                            colors[d4] = rawColors[cOff];
                            colors[d4 + 1] = rawColors[cOff + 1];
                            colors[d4 + 2] = rawColors[cOff + 2];
                            colors[d4 + 3] = 1.0f;
                        }
                    }
                    else
                    {
                        for (int d = 0; d < outVertexCount; d++)
                        {
                            int srcIdx = canCompactBeforeAlloc ? usedVerts[d] : d;
                            int d4 = d * 4;
                            int cOff = srcIdx * 4;
                            colors[d4] = rawColors[cOff];
                            colors[d4 + 1] = rawColors[cOff + 1];
                            colors[d4 + 2] = rawColors[cOff + 2];
                            colors[d4 + 3] = rawColors[cOff + 3];
                        }
                    }
                }

                if (activeUvCount > 0 && srcUvArrays != null && srcUvStrides != null && dstUvArrays != null)
                {
                    for (int uv = 0; uv < 8; uv++)
                    {
                        int uvStride = srcUvStrides[uv];
                        if (uvStride <= 0) continue;
                        var m_UV = srcUvArrays[uv]!;
                        var dstUv = dstUvArrays[uv]!;
                        int uvLen = m_UV.Length;

                        if (!canCompactBeforeAlloc)
                        {
                            if (uvStride == 2 && dstUv.Length <= uvLen)
                            {
                                m_UV.AsSpan(0, dstUv.Length).CopyTo(dstUv);
                            }
                            else if (uvStride == 1)
                            {
                                for (int d = 0; d < outVertexCount; d++)
                                {
                                    int d2 = d * 2;
                                    dstUv[d2] = m_UV[d];
                                    dstUv[d2 + 1] = 0f;
                                }
                            }
                            else
                            {
                                for (int d = 0; d < outVertexCount; d++)
                                {
                                    int uvOffset = d * uvStride;
                                    if (uvOffset + 1 < uvLen)
                                    {
                                        int d2 = d * 2;
                                        dstUv[d2] = m_UV[uvOffset];
                                        dstUv[d2 + 1] = m_UV[uvOffset + 1];
                                    }
                                }
                            }
                        }
                        else if (uvStride == 1)
                        {
                            for (int d = 0; d < outVertexCount; d++)
                            {
                                int d2 = d * 2;
                                dstUv[d2] = m_UV[usedVerts[d]];
                                dstUv[d2 + 1] = 0f;
                            }
                        }
                        else
                        {
                            for (int d = 0; d < outVertexCount; d++)
                            {
                                int uvOffset = usedVerts[d] * uvStride;
                                if (uvOffset + 1 < uvLen)
                                {
                                    int d2 = d * 2;
                                    dstUv[d2] = m_UV[uvOffset];
                                    dstUv[d2 + 1] = m_UV[uvOffset + 1];
                                }
                            }
                        }
                    }
                }
            }

            return new ImportedFlatMeshData
            {
                VertexCount = outVertexCount,
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                Colors = colors,
                Uvs = dstUvArrays,
                Indices = flatIndices,
                Submeshes = flatSubmeshes
            };
        }
    }
}

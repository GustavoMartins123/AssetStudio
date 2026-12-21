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
            bool compact = combine && CanCompact(mesh, parts, rawCount);
            int[] indices = indexCount > 0 ? new int[indexCount] : Array.Empty<int>();
            var submeshes = parts.Count > 0 ? new ImportedFlatSubmesh[parts.Count] : Array.Empty<ImportedFlatSubmesh>();
            int vertexCount = BuildIndices(mesh, parts, rawCount, compact, indices, submeshes);
            var transform = PrepareTransform(target, root, combine, vertexCount, indices, submeshes);
            return BuildChannels(mesh, target, rawCount, vertexCount, compact, indices, submeshes, transform);
        }

        private static bool CanCompact(Mesh mesh, List<StaticSubmesh> parts, int vertexCount)
        {
            if (vertexCount <= 0 || parts.Count == 0)
                return false;
            var indices = mesh.m_Indices;
            foreach (var part in parts)
            {
                int end = part.FirstFace + part.ActualFaces;
                for (int f = part.FirstFace; f < end; f++)
                {
                    int i0 = (int)(indices[f * 3 + 2] - part.FirstVertex) + part.BaseVertex;
                    int i1 = (int)(indices[f * 3 + 1] - part.FirstVertex) + part.BaseVertex;
                    int i2 = (int)(indices[f * 3] - part.FirstVertex) + part.BaseVertex;
                    if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                        return false;
                }
            }
            return true;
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
            bool canCompactBeforeAlloc, int[] flatIndices, ImportedFlatSubmesh[] flatSubmeshes)
        {
            int outVertexCount;
            if (canCompactBeforeAlloc)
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
                var rawIndices = mesh.m_Indices!;
                int outIdx = 0;

                for (int s = 0; s < includedSubmeshes.Count; s++)
                {
                    var sub = includedSubmeshes[s];
                    int indexOffset = outIdx;
                    int endFace = sub.FirstFace + sub.ActualFaces;
                    for (int f = sub.FirstFace; f < endFace; f++)
                    {
                        flatIndices[outIdx++] = MapVertex((int)(rawIndices[f * 3 + 2] - sub.FirstVertex) + sub.BaseVertex, remap, usedVerts);
                        flatIndices[outIdx++] = MapVertex((int)(rawIndices[f * 3 + 1] - sub.FirstVertex) + sub.BaseVertex, remap, usedVerts);
                        flatIndices[outIdx++] = MapVertex((int)(rawIndices[f * 3] - sub.FirstVertex) + sub.BaseVertex, remap, usedVerts);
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

                outVertexCount = usedVerts.Count;
            }
            else
            {
                var rawIndices = mesh.m_Indices;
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
                            flatIndices[outIdx++] = (int)(rawIndices[f * 3 + 2] - sub.FirstVertex);
                            flatIndices[outIdx++] = (int)(rawIndices[f * 3 + 1] - sub.FirstVertex);
                            flatIndices[outIdx++] = (int)(rawIndices[f * 3] - sub.FirstVertex);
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

                outVertexCount = rawVertexCount;
            }
            return outVertexCount;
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

                for (int d = 0; d < outVertexCount; d++)
                {
                    int srcIdx = canCompactBeforeAlloc ? usedVerts[d] : d;
                    int d3 = d * 3;
                    int pOff = srcIdx * posStride;
                    float px = -rawVerts[pOff];
                    float py = rawVerts[pOff + 1];
                    float pz = rawVerts[pOff + 2];

                    if (applyUnbake)
                    {
                        var localPos = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(px, py, pz), invGlobal);
                        positions[d3] = SanitizeFloat(localPos.X, 0f);
                        positions[d3 + 1] = SanitizeFloat(localPos.Y, 0f);
                        positions[d3 + 2] = SanitizeFloat(localPos.Z, 0f);
                    }
                    else
                    {
                        positions[d3] = px;
                        positions[d3 + 1] = py;
                        positions[d3 + 2] = pz;
                    }

                    if (normals != null && rawNormals != null)
                    {
                        int nOff = srcIdx * normStride;
                        float nx = -rawNormals[nOff];
                        float ny = rawNormals[nOff + 1];
                        float nz = rawNormals[nOff + 2];
                        if (applyUnbake)
                        {
                            var localNorm = TransformDirectionNormalized(new Vector3(nx, ny, nz), normalMatrix);
                            normals[d3] = localNorm.X;
                            normals[d3 + 1] = localNorm.Y;
                            normals[d3 + 2] = localNorm.Z;
                        }
                        else
                        {
                            normals[d3] = nx;
                            normals[d3 + 1] = ny;
                            normals[d3 + 2] = nz;
                        }
                    }

                    if (tangents != null && rawTangents != null)
                    {
                        int d4 = d * 4;
                        int tOff = srcIdx * 4;
                        float tx = -rawTangents[tOff];
                        float ty = rawTangents[tOff + 1];
                        float tz = rawTangents[tOff + 2];
                        float tw = -rawTangents[tOff + 3];
                        if (applyUnbake)
                        {
                            var localTan = TransformDirectionNormalized(new Vector3(tx, ty, tz), invGlobal);
                            float w = SanitizeFloat(tw, 1f);
                            tangents[d4] = localTan.X;
                            tangents[d4 + 1] = localTan.Y;
                            tangents[d4 + 2] = localTan.Z;
                            tangents[d4 + 3] = flipWinding ? -w : w;
                        }
                        else
                        {
                            tangents[d4] = tx;
                            tangents[d4 + 1] = ty;
                            tangents[d4 + 2] = tz;
                            tangents[d4 + 3] = tw;
                        }
                    }

                    if (colors != null && rawColors != null)
                    {
                        int d4 = d * 4;
                        if (colorIsRgb3)
                        {
                            int cOff = srcIdx * 3;
                            colors[d4] = rawColors[cOff];
                            colors[d4 + 1] = rawColors[cOff + 1];
                            colors[d4 + 2] = rawColors[cOff + 2];
                            colors[d4 + 3] = 1.0f;
                        }
                        else
                        {
                            int cOff = srcIdx * 4;
                            colors[d4] = rawColors[cOff];
                            colors[d4 + 1] = rawColors[cOff + 1];
                            colors[d4 + 2] = rawColors[cOff + 2];
                            colors[d4 + 3] = rawColors[cOff + 3];
                        }
                    }

                    if (activeUvCount > 0 && srcUvArrays != null && srcUvStrides != null && dstUvArrays != null)
                    {
                        int d2 = d * 2;
                        for (int uv = 0; uv < 8; uv++)
                        {
                            int uvStride = srcUvStrides[uv];
                            if (uvStride <= 0) continue;
                            var m_UV = srcUvArrays[uv]!;
                            var dstUv = dstUvArrays[uv]!;
                            int uvOffset = srcIdx * uvStride;
                            if (uvStride == 1)
                            {
                                dstUv[d2] = m_UV[uvOffset];
                                dstUv[d2 + 1] = 0f;
                            }
                            else if (uvOffset + 1 < m_UV.Length)
                            {
                                dstUv[d2] = m_UV[uvOffset];
                                dstUv[d2 + 1] = m_UV[uvOffset + 1];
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

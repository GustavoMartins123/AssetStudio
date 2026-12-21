using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia
{
    using Vector2 = OpenTK.Mathematics.Vector2;
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;
    using Matrix3 = OpenTK.Mathematics.Matrix3;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        internal const long MaxPrecomputedVertexFrames = 2_000_000;
        private const long MaxPrecomputedNormalVertexFrames = 8_000_000;
        internal const int MaxCompositeAvatarParts = 256;
        internal const int MaxCompositeAvatarVertices = 500_000;
        internal const int MaxCompositeAvatarIndices = 2_000_000;
        private const int BoundsSampleFrameLimit = 16;
        private const int ParallelCompositeMinParts = 4;
        private const int ParallelCompositeMinVertices = 16_384;

        internal sealed class AvatarPreviewPartSpec
        {
            public required Mesh Mesh { get; init; }
            public string? MeshAssetId { get; init; }
            public string? RendererAssetId { get; init; }
            public string? RendererType { get; init; }
            public string? GameObjectName { get; init; }
            public bool IsSkinned { get; init; }
            public int[]? BoneToSkeletonNodeMap { get; init; }
            public int RigidAttachNodeIndex { get; init; } = -1;
            public Matrix4 RigidLocalOffset { get; init; } = Matrix4.Identity;
            internal Services.Scene3DBlendShapes? BlendShapes { get; init; }
        }

        internal sealed class PreparedAvatarPartRuntime
        {
            public required Mesh Mesh { get; init; }
            public string? MeshAssetId { get; init; }
            public string? RendererAssetId { get; init; }
            public required bool IsSkinned { get; init; }
            public required Vector3[] SourceVertices { get; init; }
            public Vector3[]? SourceNormals { get; init; }
            public required List<uint> SourceIndices { get; init; }
            public required Vector3 SourceMin { get; init; }
            public required Vector3 SourceMax { get; init; }
            public required PreviewMeshGeometry ReferenceMesh { get; init; }
            public int[]? BoneToSkeletonNodeMap { get; init; }
            public int RigidAttachNodeIndex { get; init; } = -1;
            public Matrix4 RigidLocalOffset { get; init; } = Matrix4.Identity;
            internal Services.Scene3DBlendShapes? BlendShapes { get; init; }
            public int VertexOffset { get; init; }
            public int VertexCount { get; init; }
            public int IndexOffset { get; init; }
            public int IndexCount { get; init; }
            public int SubMeshOffset { get; init; }
            public int SubMeshCount { get; init; }
        }

        internal sealed class PreparedAvatarPreviewGLData
        {
            public Mesh? Mesh { get; init; }
            public required Vector3[] SourceVertexData { get; init; }
            public required List<uint> SourceIndices { get; init; }
            public required Vector3 SourceMeshMin { get; init; }
            public required Vector3 SourceMeshMax { get; init; }
            public required PreviewMeshGeometry ReferenceMesh { get; init; }
            public Vector3[]? SourceNormals { get; init; }
            public Vector3[]? Normals { get; init; }
            public Vector3[] CalculatedNormals { get; init; } = Array.Empty<Vector3>();
            public Vector4[] Colors { get; init; } = Array.Empty<Vector4>();
            public Vector2[]? Uvs { get; init; }
            public int[]? SubMeshIndexCounts { get; init; }
            public required Vector3[] SkeletonVertices { get; init; }
            public required int BoneLinesCount { get; init; }
            public required int JointPointsCount { get; init; }
            public required Matrix4 ModelMatrixData { get; init; }
            public required Matrix4 AutoViewMatrix { get; init; }
            public required int[] ParentIndices { get; init; }
            public Vector3[]? StaticBonePositions { get; init; }
            public Matrix4[]? StaticSkeletonWorldMatrices { get; init; }
            public Vector3[][]? AnimationFrames { get; init; }
            public Matrix4[][]? BoneMatrices { get; init; }
            public Vector3[][]? AnimatedMeshVertices { get; init; }
            public Vector3[][]? AnimatedMeshNormals { get; init; }
            public IReadOnlyList<PreparedAvatarPartRuntime>? CompositeParts { get; init; }
            internal Services.Scene3DBlendShapes? BlendShapes { get; init; }
            public float Fps { get; init; } = 30f;
            public bool IsAnimated => AnimationFrames != null && AnimationFrames.Length > 0;
            public bool IsComposite => CompositeParts != null && CompositeParts.Count > 0;
            public bool IsSkeletonOnly => ReferenceMesh.Indices.Length == 0 && SkeletonVertices.Length > 0;
            public int PartCount => CompositeParts?.Count ?? (Mesh != null ? 1 : 0);
        }

        private static void BuildReferenceSurfaceAttributes(
            Mesh m_Mesh,
            PreviewMeshGeometry referenceMesh,
            Vector3[]? initialVertices,
            out Vector3[]? sourceNormals,
            out Vector3[]? normals,
            out Vector3[] calculatedNormals,
            out Vector4[] colors,
            out Vector2[]? uvs)
        {
            sourceNormals = ExtractMeshNormals(m_Mesh.m_Normals, m_Mesh.m_VertexCount);
            normals = RemapVector3Data(sourceNormals, referenceMesh.SourceVertexIndices);
            var sourceColors = ExtractMeshColors(m_Mesh.m_Colors, m_Mesh.m_VertexCount);
            colors = RemapVector4Data(sourceColors, referenceMesh.SourceVertexIndices) ?? sourceColors;
            var sourceUvs = BuildPreviewUvData(m_Mesh.m_UV0, m_Mesh.m_VertexCount);
            uvs = RemapVector2Data(sourceUvs, referenceMesh.SourceVertexIndices);
            calculatedNormals = BuildCalculatedNormals(initialVertices ?? referenceMesh.Vertices, referenceMesh.Indices);
        }

        internal static PreparedAvatarPreviewGLData? PrepareStaticAvatarGLData(
            Mesh m_Mesh,
            Vector3[] bonePositions,
            int[] parentIndices,
            string[]? boneNames,
            float densityPercent,
            float boneScale,
            Vector3[]? precomputedSourceVertices = null,
            Vector3? precomputedMin = null,
            Vector3? precomputedMax = null,
            PreviewMeshGeometry? precomputedReferenceMesh = null)
        {
            m_Mesh.EnsureProcessed();
            if (m_Mesh.m_VertexCount <= 0 || m_Mesh.m_Vertices == null || m_Mesh.m_Vertices.Length == 0)
            {
                return null;
            }

            Vector3 min;
            Vector3 max;
            Vector3[] localVertexData;
            if (precomputedSourceVertices != null && precomputedMin.HasValue && precomputedMax.HasValue)
            {
                localVertexData = precomputedSourceVertices;
                min = precomputedMin.Value;
                max = precomputedMax.Value;
            }
            else
            {
                localVertexData = ExtractMeshVertices(m_Mesh.m_Vertices, m_Mesh.m_VertexCount, out min, out max);
            }

            var sourceMeshMin = min;
            var sourceMeshMax = max;
            var m_Indices = m_Mesh.m_Indices ?? new List<uint>();
            var subMeshIndexCounts = BuildSubMeshIndexCounts(m_Mesh, m_Indices.Count);
            var referenceMesh = precomputedReferenceMesh
                ?? PreviewMeshSimplifier.Build(localVertexData, m_Indices, sourceMeshMin, sourceMeshMax, densityPercent, subMeshIndexCounts);
            BuildReferenceSurfaceAttributes(
                m_Mesh,
                referenceMesh,
                referenceMesh.Vertices,
                out var sourceNormals,
                out var normals,
                out var calculatedNormals,
                out var colors,
                out var uvs);

            int boneLinesCount = 0;
            int jointPointsCount = 0;
            Vector3[] skeletonVerts = Array.Empty<Vector3>();
            if (bonePositions != null && parentIndices != null)
            {
                for (int i = 0; i < bonePositions.Length; i++)
                {
                    ExpandBounds(bonePositions[i], ref min, ref max);
                }

                skeletonVerts = BuildSkeletonVerticesStatic(bonePositions, parentIndices, boneScale, out boneLinesCount, out jointPointsCount);
            }

            var localModelMatrixData = CreatePreviewModelMatrix(min, max);
            var autoViewMatrix = bonePositions != null
                ? CreateAvatarInitialViewMatrix(bonePositions, boneNames)
                : Matrix4.Identity;

            return new PreparedAvatarPreviewGLData
            {
                Mesh = m_Mesh,
                SourceVertexData = localVertexData,
                SourceIndices = m_Indices,
                SourceMeshMin = sourceMeshMin,
                SourceMeshMax = sourceMeshMax,
                ReferenceMesh = referenceMesh,
                SourceNormals = sourceNormals,
                Normals = normals,
                CalculatedNormals = calculatedNormals,
                Colors = colors,
                Uvs = uvs,
                SubMeshIndexCounts = referenceMesh.SubMeshIndexCounts ?? subMeshIndexCounts,
                SkeletonVertices = skeletonVerts,
                BoneLinesCount = boneLinesCount,
                JointPointsCount = jointPointsCount,
                ModelMatrixData = localModelMatrixData,
                AutoViewMatrix = autoViewMatrix,
                ParentIndices = parentIndices ?? Array.Empty<int>(),
                StaticBonePositions = bonePositions
            };
        }

        internal static PreparedAvatarPreviewGLData? PrepareAnimatedAvatarGLData(
            Mesh m_Mesh,
            Vector3[][] frames,
            Matrix4[][] boneMatrices,
            int[] parentIndices,
            float fps,
            string[]? boneNames,
            float densityPercent,
            float boneScale,
            Vector3[]? precomputedSourceVertices = null,
            Vector3? precomputedMin = null,
            Vector3? precomputedMax = null,
            PreviewMeshGeometry? precomputedReferenceMesh = null,
            Services.Scene3DBlendShapes? blendShapes = null)
        {
            m_Mesh.EnsureProcessed();
            if (m_Mesh.m_VertexCount <= 0
                || frames.Length == 0
                || m_Mesh.m_Vertices == null
                || m_Mesh.m_Vertices.Length == 0)
            {
                return null;
            }

            Vector3 min;
            Vector3 max;
            Vector3[] sourceVertexData;
            if (precomputedSourceVertices != null && precomputedMin.HasValue && precomputedMax.HasValue)
            {
                sourceVertexData = precomputedSourceVertices;
                min = precomputedMin.Value;
                max = precomputedMax.Value;
            }
            else
            {
                sourceVertexData = ExtractMeshVertices(m_Mesh.m_Vertices, m_Mesh.m_VertexCount, out min, out max);
            }

            var sourceMeshMin = min;
            var sourceMeshMax = max;
            var m_Indices = m_Mesh.m_Indices ?? new List<uint>();
            var subMeshIndexCounts = BuildSubMeshIndexCounts(m_Mesh, m_Indices.Count);
            var referenceMesh = precomputedReferenceMesh
                ?? PreviewMeshSimplifier.Build(sourceVertexData, m_Indices, sourceMeshMin, sourceMeshMax, densityPercent, subMeshIndexCounts);
            var sourceNormals = ExtractMeshNormals(m_Mesh.m_Normals, m_Mesh.m_VertexCount);
            if (sourceNormals == null && sourceVertexData.Length > 0 && m_Indices.Count >= 3)
            {
                sourceNormals = BuildCalculatedNormals(sourceVertexData, ExtractMeshIndices(m_Indices));
            }

            var safeFps = fps > 0f && float.IsFinite(fps) ? fps : 30f;
            var animMin = new Vector3(float.MaxValue);
            var animMax = new Vector3(float.MinValue);
            Vector3[][]? localAnimatedMeshVerts = BuildAnimatedAvatarReferenceVerticesAndNormals(
                m_Mesh,
                sourceVertexData,
                sourceNormals,
                referenceMesh,
                boneMatrices,
                parentIndices,
                ref animMin,
                ref animMax,
                expandBounds: true,
                out var localAnimatedMeshNormals,
                out var initialFrameVerts,
                out var initialFrameNormals,
                out var hasAnimatedMeshBounds,
                blendShapes: blendShapes,
                fps: safeFps);

            var firstFrameBones = frames[0];
            foreach (var frame in frames)
            {
                foreach (var bonePosition in frame)
                {
                    ExpandBounds(bonePosition, ref animMin, ref animMax);
                }
            }

            if (!hasAnimatedMeshBounds || !IsFinitePoint(animMin) || !IsFinitePoint(animMax) || animMin.X > animMax.X)
            {
                ExpandBounds(sourceMeshMin, ref animMin, ref animMax);
                ExpandBounds(sourceMeshMax, ref animMin, ref animMax);
            }

            if (!IsFinitePoint(animMin) || !IsFinitePoint(animMax) || animMin.X > animMax.X)
            {
                animMin = sourceMeshMin;
                animMax = sourceMeshMax;
            }

            var frame0Vertices = initialFrameVerts
                ?? (localAnimatedMeshVerts != null && localAnimatedMeshVerts.Length > 0
                    ? localAnimatedMeshVerts[0]
                    : referenceMesh.Vertices);
            var effectiveReferenceMesh = ReferenceEquals(frame0Vertices, referenceMesh.Vertices)
                ? referenceMesh
                : new PreviewMeshGeometry(
                    frame0Vertices,
                    referenceMesh.Indices,
                    referenceMesh.SourceVertexIndices,
                    referenceMesh.SubMeshIndexCounts);
            BuildReferenceSurfaceAttributes(
                m_Mesh,
                referenceMesh,
                frame0Vertices,
                out _,
                out var remappedNormals,
                out var calculatedNormals,
                out var colors,
                out var uvs);

            Vector3[]? initialSkinnedNormals = initialFrameNormals;
            if (initialSkinnedNormals == null && localAnimatedMeshNormals != null && localAnimatedMeshNormals.Length > 0)
            {
                initialSkinnedNormals = localAnimatedMeshNormals[0];
            }
            else if (initialSkinnedNormals == null && sourceNormals != null && boneMatrices.Length > 0 && localAnimatedMeshVerts != null)
            {
                initialSkinnedNormals = SkinFrameNormals(
                    m_Mesh,
                    sourceNormals,
                    referenceMesh.SourceVertexIndices,
                    boneMatrices[0],
                    blendShapes: blendShapes,
                    frameTime: 0f);
            }

            var skeletonVerts = BuildSkeletonVerticesStatic(firstFrameBones, parentIndices, boneScale, out int boneLines, out int jointPoints);
            var localModelMatrixData = CreatePreviewModelMatrix(animMin, animMax);
            var autoViewMatrix = CreateAvatarInitialViewMatrix(firstFrameBones, boneNames);

            return new PreparedAvatarPreviewGLData
            {
                Mesh = m_Mesh,
                SourceVertexData = sourceVertexData,
                SourceIndices = m_Indices,
                SourceMeshMin = sourceMeshMin,
                SourceMeshMax = sourceMeshMax,
                ReferenceMesh = effectiveReferenceMesh,
                SourceNormals = sourceNormals,
                Normals = initialSkinnedNormals ?? remappedNormals,
                CalculatedNormals = calculatedNormals,
                Colors = colors,
                Uvs = uvs,
                SubMeshIndexCounts = effectiveReferenceMesh.SubMeshIndexCounts ?? subMeshIndexCounts,
                SkeletonVertices = skeletonVerts,
                BoneLinesCount = boneLines,
                JointPointsCount = jointPoints,
                ModelMatrixData = localModelMatrixData,
                AutoViewMatrix = autoViewMatrix,
                ParentIndices = parentIndices,
                AnimationFrames = frames,
                BoneMatrices = boneMatrices,
                AnimatedMeshVertices = localAnimatedMeshVerts,
                AnimatedMeshNormals = localAnimatedMeshNormals,
                BlendShapes = blendShapes,
                Fps = safeFps
            };
        }

        internal static PreparedAvatarPreviewGLData? PrepareSkeletonOnlyAvatarGLData(
            Vector3[] bonePositions,
            int[] parentIndices,
            string[]? boneNames,
            float boneScale)
        {
            if (bonePositions == null || parentIndices == null || bonePositions.Length < 2)
            {
                return null;
            }

            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            var finiteCount = 0;
            for (var i = 0; i < bonePositions.Length; i++)
            {
                if (IsFinitePoint(bonePositions[i]))
                {
                    ExpandBounds(bonePositions[i], ref min, ref max);
                    finiteCount++;
                }
            }

            if (finiteCount < 2 || !IsFinitePoint(min) || !IsFinitePoint(max))
            {
                return null;
            }

            var skeletonVerts = BuildSkeletonVerticesStatic(bonePositions, parentIndices, boneScale, out int boneLinesCount, out int jointPointsCount);
            if (skeletonVerts.Length == 0)
            {
                return null;
            }

            var modelMatrix = CreatePreviewModelMatrix(min, max);
            var autoViewMatrix = CreateAvatarInitialViewMatrix(bonePositions, boneNames);
            var emptyRef = new PreviewMeshGeometry(Array.Empty<Vector3>(), Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());

            return new PreparedAvatarPreviewGLData
            {
                Mesh = null,
                SourceVertexData = Array.Empty<Vector3>(),
                SourceIndices = new List<uint>(),
                SourceMeshMin = min,
                SourceMeshMax = max,
                ReferenceMesh = emptyRef,
                SourceNormals = null,
                Normals = null,
                CalculatedNormals = Array.Empty<Vector3>(),
                Colors = Array.Empty<Vector4>(),
                Uvs = null,
                SubMeshIndexCounts = Array.Empty<int>(),
                SkeletonVertices = skeletonVerts,
                BoneLinesCount = boneLinesCount,
                JointPointsCount = jointPointsCount,
                ModelMatrixData = modelMatrix,
                AutoViewMatrix = autoViewMatrix,
                ParentIndices = parentIndices,
                StaticBonePositions = bonePositions
            };
        }

        private static bool BuildCompositePartRuntimes(
            IReadOnlyList<AvatarPreviewPartSpec> partSpecs,
            float densityPercent,
            out List<PreparedAvatarPartRuntime> parts,
            out int totalVertexCount,
            out int[] combinedIndices,
            out Vector4[] combinedColors,
            out Vector2[]? combinedUvs,
            out int[] combinedSubMeshCounts,
            out Vector3 rawMin,
            out Vector3 rawMax)
        {
            parts = new List<PreparedAvatarPartRuntime>();
            totalVertexCount = 0;
            combinedIndices = Array.Empty<int>();
            combinedColors = Array.Empty<Vector4>();
            combinedUvs = null;
            combinedSubMeshCounts = Array.Empty<int>();
            rawMin = new Vector3(float.MaxValue);
            rawMax = new Vector3(float.MinValue);

            if (partSpecs == null || partSpecs.Count == 0)
            {
                return false;
            }

            var seenPartKeys = new HashSet<string>(StringComparer.Ordinal);
            var partIndicesList = new List<int[]>();
            var partUvsList = new List<Vector2[]?>();
            var partColorsList = new List<Vector4[]>();
            var subMeshCounts = new List<int>();
            var totalIndexCount = 0;
            var anyHasUvs = false;

            for (var specIdx = 0; specIdx < partSpecs.Count && parts.Count < MaxCompositeAvatarParts; specIdx++)
            {
                var spec = partSpecs[specIdx];
                var mesh = spec?.Mesh;
                if (mesh == null)
                {
                    continue;
                }

                // Deduplicate identical (MeshAssetId, RendererAssetId) pairs while preserving distinct instanced renderers.
                if (!string.IsNullOrWhiteSpace(spec!.RendererAssetId))
                {
                    var meshIdKey = !string.IsNullOrWhiteSpace(spec.MeshAssetId)
                        ? spec.MeshAssetId
                        : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mesh).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var dedupKey = $"{meshIdKey}\u001f{spec.RendererAssetId}";
                    if (!seenPartKeys.Add(dedupKey))
                    {
                        continue;
                    }
                }

                mesh.EnsureProcessed();
                if (mesh.m_VertexCount <= 0
                    || mesh.m_Vertices == null
                    || mesh.m_Vertices.Length == 0
                    || mesh.m_Indices == null
                    || mesh.m_Indices.Count < 3)
                {
                    continue;
                }

                if (parts.Count > 0
                    && (totalVertexCount + mesh.m_VertexCount > MaxCompositeAvatarVertices
                        || totalIndexCount + mesh.m_Indices.Count > MaxCompositeAvatarIndices))
                {
                    continue;
                }

                var sourceVerts = ExtractMeshVertices(mesh.m_Vertices, mesh.m_VertexCount, out var partMin, out var partMax);
                var mIndices = mesh.m_Indices;
                var partSubMeshCounts = BuildSubMeshIndexCounts(mesh, mIndices.Count) ?? new[] { mIndices.Count };
                var referenceMesh = PreviewMeshSimplifier.Build(sourceVerts, mIndices, partMin, partMax, densityPercent, partSubMeshCounts);
                if (referenceMesh.Vertices.Length == 0 || referenceMesh.Indices.Length == 0)
                {
                    continue;
                }

                var sourceNormals = ExtractMeshNormals(mesh.m_Normals, mesh.m_VertexCount);
                if (sourceNormals == null && sourceVerts.Length > 0 && mIndices.Count >= 3)
                {
                    sourceNormals = BuildCalculatedNormals(sourceVerts, ExtractMeshIndices(mIndices));
                }

                var sourceColors = ExtractMeshColors(mesh.m_Colors, mesh.m_VertexCount);
                var remappedColors = RemapVector4Data(sourceColors, referenceMesh.SourceVertexIndices) ?? ExtractMeshColors(null, referenceMesh.Vertices.Length);
                var sourceUvs = BuildPreviewUvData(mesh.m_UV0, mesh.m_VertexCount);
                var remappedUvs = RemapVector2Data(sourceUvs, referenceMesh.SourceVertexIndices);
                if (remappedUvs != null)
                {
                    anyHasUvs = true;
                }

                var effectiveSubMeshCounts = referenceMesh.SubMeshIndexCounts is { Length: > 0 }
                    ? referenceMesh.SubMeshIndexCounts
                    : new[] { referenceMesh.Indices.Length };

                var isSkinned = spec.IsSkinned
                    && mesh.m_BindPose is { Length: > 0 }
                    && mesh.m_Skin is { Length: > 0 }
                    && mesh.m_Skin.Length >= sourceVerts.Length;

                var compactedPartReference = new PreviewMeshGeometry(
                    Array.Empty<Vector3>(),
                    Array.Empty<int>(),
                    referenceMesh.SourceVertexIndices,
                    effectiveSubMeshCounts);

                var runtime = new PreparedAvatarPartRuntime
                {
                    Mesh = mesh,
                    MeshAssetId = spec.MeshAssetId,
                    RendererAssetId = spec.RendererAssetId,
                    IsSkinned = isSkinned,
                    SourceVertices = sourceVerts,
                    SourceNormals = sourceNormals,
                    SourceIndices = mIndices,
                    SourceMin = partMin,
                    SourceMax = partMax,
                    ReferenceMesh = compactedPartReference,
                    BoneToSkeletonNodeMap = isSkinned ? spec.BoneToSkeletonNodeMap : null,
                    RigidAttachNodeIndex = isSkinned ? -1 : spec.RigidAttachNodeIndex,
                    RigidLocalOffset = spec.RigidLocalOffset,
                    BlendShapes = spec.BlendShapes,
                    VertexOffset = totalVertexCount,
                    VertexCount = referenceMesh.Vertices.Length,
                    IndexOffset = totalIndexCount,
                    IndexCount = referenceMesh.Indices.Length,
                    SubMeshOffset = subMeshCounts.Count,
                    SubMeshCount = effectiveSubMeshCounts.Length
                };

                parts.Add(runtime);
                partIndicesList.Add(referenceMesh.Indices);
                partColorsList.Add(remappedColors);
                partUvsList.Add(remappedUvs);
                subMeshCounts.AddRange(effectiveSubMeshCounts);
                totalVertexCount += runtime.VertexCount;
                totalIndexCount += runtime.IndexCount;
                ExpandBounds(partMin, ref rawMin, ref rawMax);
                ExpandBounds(partMax, ref rawMin, ref rawMax);
            }

            if (parts.Count == 0 || totalVertexCount <= 0 || totalIndexCount <= 0)
            {
                return false;
            }

            combinedIndices = new int[totalIndexCount];
            combinedColors = new Vector4[totalVertexCount];
            combinedUvs = anyHasUvs ? new Vector2[totalVertexCount] : null;
            for (var p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                Array.Copy(partColorsList[p], 0, combinedColors, part.VertexOffset, part.VertexCount);
                if (combinedUvs != null && partUvsList[p] != null)
                {
                    Array.Copy(partUvsList[p]!, 0, combinedUvs, part.VertexOffset, part.VertexCount);
                }

                var srcIndices = partIndicesList[p];
                var vOff = part.VertexOffset;
                var iOff = part.IndexOffset;
                for (var i = 0; i < srcIndices.Length; i++)
                {
                    combinedIndices[iOff + i] = srcIndices[i] + vOff;
                }
            }

            combinedSubMeshCounts = subMeshCounts.ToArray();
            if (!IsFinitePoint(rawMin) || !IsFinitePoint(rawMax))
            {
                rawMin = Vector3.Zero;
                rawMax = Vector3.Zero;
            }

            return true;
        }

        private static void TransformCompositePartPose(
            PreparedAvatarPartRuntime part,
            Matrix4[]? skeletonWorldMatrices,
            Vector3[] destVertices,
            Vector3[]? destNormals,
            ref Vector3 min,
            ref Vector3 max,
            bool expandBounds,
            float frameTime = 0f,
            Vector3[]? morphPosScratch = null,
            Vector3[]? morphNormScratch = null)
        {
            var refSourceIndices = part.ReferenceMesh.SourceVertexIndices;
            var sourceVerts = part.SourceVertices;
            var sourceNorms = part.SourceNormals;
            if (part.BlendShapes != null && (part.BlendShapes.HasAnimatedWeights || part.BlendShapes.HasBaseWeights))
            {
                var morphedPos = morphPosScratch != null && morphPosScratch.Length == sourceVerts.Length
                    ? morphPosScratch
                    : new Vector3[sourceVerts.Length];
                Array.Copy(sourceVerts, morphedPos, sourceVerts.Length);

                Vector3[]? morphedNorm = null;
                if (sourceNorms != null && destNormals != null)
                {
                    morphedNorm = morphNormScratch != null && morphNormScratch.Length == sourceNorms.Length
                        ? morphNormScratch
                        : new Vector3[sourceNorms.Length];
                    Array.Copy(sourceNorms, morphedNorm, sourceNorms.Length);
                }

                part.BlendShapes.ApplyAtTimeToVector3(frameTime, morphedPos, morphedNorm);
                sourceVerts = morphedPos;
                if (morphedNorm != null)
                {
                    sourceNorms = morphedNorm;
                }
            }

            var vOff = part.VertexOffset;

            if (part.IsSkinned
                && part.Mesh.m_BindPose is { Length: > 0 } bindPoses
                && part.Mesh.m_Skin is { Length: > 0 } skinWeights
                && skinWeights.Length >= sourceVerts.Length)
            {
                var boneCount = bindPoses.Length;
                var skinningMatrices = new Matrix4[boneCount];
                var normalMatrices = destNormals != null ? new Matrix3[boneCount] : null;
                var boneMap = part.BoneToSkeletonNodeMap;

                for (var b = 0; b < boneCount; b++)
                {
                    var skelIdx = boneMap != null
                        ? (b < boneMap.Length ? boneMap[b] : -1)
                        : b;
                    if (skeletonWorldMatrices != null && skelIdx >= 0 && skelIdx < skeletonWorldMatrices.Length)
                    {
                        var otkMat = Services.MeshPreviewSkeletonBuilder.BindPoseToOpenTkMatrix(bindPoses[b]);
                        var skinMat = otkMat * skeletonWorldMatrices[skelIdx];
                        skinningMatrices[b] = skinMat;
                        if (normalMatrices != null)
                        {
                            normalMatrices[b] = ComputeNormalMatrix(skinMat);
                        }
                    }
                    else
                    {
                        skinningMatrices[b] = Matrix4.Identity;
                        if (normalMatrices != null)
                        {
                            normalMatrices[b] = Matrix3.Identity;
                        }
                    }
                }

                for (var v = 0; v < refSourceIndices.Length; v++)
                {
                    var srcIdx = refSourceIndices[v];
                    var srcPos = sourceVerts[srcIdx];
                    var srcNorm = sourceNorms != null && srcIdx < sourceNorms.Length ? sourceNorms[srcIdx] : Vector3.UnitY;
                    var skin = skinWeights[srcIdx];
                    var skinnedPos = Vector3.Zero;
                    var skinnedNorm = Vector3.Zero;
                    var totalWeight = 0f;

                    var weights = skin?.weight;
                    var boneIndices = skin?.boneIndex;
                    var influenceCount = weights != null && boneIndices != null
                        ? Math.Min(weights.Length, boneIndices.Length)
                        : 0;
                    for (var j = 0; j < influenceCount; j++)
                    {
                        var w = weights![j];
                        if (w <= 0f)
                        {
                            continue;
                        }

                        var bIdx = boneIndices![j];
                        if (bIdx >= 0 && bIdx < skinningMatrices.Length)
                        {
                            skinnedPos += Vector3.TransformPosition(srcPos, skinningMatrices[bIdx]) * w;
                            if (normalMatrices != null)
                            {
                                skinnedNorm += Vector3.TransformRow(srcNorm, normalMatrices[bIdx]) * w;
                            }
                            totalWeight += w;
                        }
                    }

                    var outPos = totalWeight > 0f ? skinnedPos / totalWeight : srcPos;
                    destVertices[vOff + v] = outPos;
                    if (destNormals != null)
                    {
                        if (IsFinitePoint(skinnedNorm) && skinnedNorm.LengthSquared > 1e-10f)
                        {
                            destNormals[vOff + v] = Vector3.Normalize(skinnedNorm);
                        }
                        else if (IsFinitePoint(srcNorm) && srcNorm.LengthSquared > 1e-10f)
                        {
                            destNormals[vOff + v] = Vector3.Normalize(srcNorm);
                        }
                        else
                        {
                            destNormals[vOff + v] = Vector3.UnitY;
                        }
                    }

                    if (expandBounds)
                    {
                        ExpandBounds(outPos, ref min, ref max);
                    }
                }

                return;
            }

            // Rigid part (MeshRenderer / non-skinned attachment): transform by localOffset * attachedNodeWorld (or static localOffset).
            Matrix4 rigidMat;
            if (skeletonWorldMatrices != null
                && part.RigidAttachNodeIndex >= 0
                && part.RigidAttachNodeIndex < skeletonWorldMatrices.Length)
            {
                rigidMat = part.RigidLocalOffset * skeletonWorldMatrices[part.RigidAttachNodeIndex];
            }
            else
            {
                rigidMat = part.RigidLocalOffset;
            }

            var rigidNormalMat = destNormals != null ? ComputeNormalMatrix(rigidMat) : Matrix3.Identity;
            for (var v = 0; v < refSourceIndices.Length; v++)
            {
                var srcIdx = refSourceIndices[v];
                var outPos = Vector3.TransformPosition(sourceVerts[srcIdx], rigidMat);
                destVertices[vOff + v] = outPos;

                if (destNormals != null)
                {
                    var srcNorm = sourceNorms != null && srcIdx < sourceNorms.Length ? sourceNorms[srcIdx] : Vector3.UnitY;
                    var outNorm = Vector3.TransformRow(srcNorm, rigidNormalMat);
                    if (IsFinitePoint(outNorm) && outNorm.LengthSquared > 1e-10f)
                    {
                        destNormals[vOff + v] = Vector3.Normalize(outNorm);
                    }
                    else if (IsFinitePoint(srcNorm) && srcNorm.LengthSquared > 1e-10f)
                    {
                        destNormals[vOff + v] = Vector3.Normalize(srcNorm);
                    }
                    else
                    {
                        destNormals[vOff + v] = Vector3.UnitY;
                    }
                }

                if (expandBounds)
                {
                    ExpandBounds(outPos, ref min, ref max);
                }
            }
        }

        internal static int[] SelectBoundsSampleFrames(int frameCount, int maxSamples = BoundsSampleFrameLimit)
        {
            if (frameCount <= 0)
            {
                return Array.Empty<int>();
            }

            int limit = Math.Max(2, maxSamples);
            if (frameCount <= limit)
            {
                var all = new int[frameCount];
                for (int i = 0; i < frameCount; i++)
                {
                    all[i] = i;
                }

                return all;
            }

            var sampled = new int[limit];
            for (int i = 0; i < limit; i++)
            {
                sampled[i] = (int)((long)i * (frameCount - 1) / (limit - 1));
            }

            return sampled;
        }

        private static void AllocateCompositeMorphScratch(
            IReadOnlyList<PreparedAvatarPartRuntime> parts,
            bool needNormals,
            out Vector3[]?[]? morphPosScratch,
            out Vector3[]?[]? morphNormScratch)
        {
            morphPosScratch = null;
            morphNormScratch = null;
            for (var p = 0; p < parts.Count; p++)
            {
                var bs = parts[p].BlendShapes;
                if (bs == null || (!bs.HasAnimatedWeights && !bs.HasBaseWeights))
                {
                    continue;
                }

                morphPosScratch ??= new Vector3[]?[parts.Count];
                morphPosScratch[p] = new Vector3[parts[p].SourceVertices.Length];
                if (needNormals && parts[p].SourceNormals != null)
                {
                    morphNormScratch ??= new Vector3[]?[parts.Count];
                    morphNormScratch[p] = new Vector3[parts[p].SourceNormals!.Length];
                }
            }
        }

        internal static void SkinCompositeFrame(
            IReadOnlyList<PreparedAvatarPartRuntime> parts,
            Matrix4[]? frameSkeletonWorldMatrices,
            float frameTime,
            Vector3[] destVertices,
            Vector3[]? destNormals,
            Vector3[]?[]? partMorphPosScratch,
            Vector3[]?[]? partMorphNormScratch,
            ref Vector3 min,
            ref Vector3 max,
            bool expandBounds)
        {
            if (parts == null || parts.Count == 0 || destVertices.Length == 0)
            {
                return;
            }

            bool useParallel = parts.Count >= ParallelCompositeMinParts
                && destVertices.Length >= ParallelCompositeMinVertices;

            if (!useParallel)
            {
                for (var p = 0; p < parts.Count; p++)
                {
                    TransformCompositePartPose(
                        parts[p],
                        frameSkeletonWorldMatrices,
                        destVertices,
                        destNormals,
                        ref min,
                        ref max,
                        expandBounds: expandBounds,
                        frameTime: frameTime,
                        morphPosScratch: partMorphPosScratch != null && p < partMorphPosScratch.Length ? partMorphPosScratch[p] : null,
                        morphNormScratch: partMorphNormScratch != null && p < partMorphNormScratch.Length ? partMorphNormScratch[p] : null);
                }

                return;
            }

            if (!expandBounds)
            {
                Parallel.For(0, parts.Count, p =>
                {
                    var unusedMin = Vector3.Zero;
                    var unusedMax = Vector3.Zero;
                    TransformCompositePartPose(
                        parts[p],
                        frameSkeletonWorldMatrices,
                        destVertices,
                        destNormals,
                        ref unusedMin,
                        ref unusedMax,
                        expandBounds: false,
                        frameTime: frameTime,
                        morphPosScratch: partMorphPosScratch != null && p < partMorphPosScratch.Length ? partMorphPosScratch[p] : null,
                        morphNormScratch: partMorphNormScratch != null && p < partMorphNormScratch.Length ? partMorphNormScratch[p] : null);
                });

                return;
            }

            var partMins = new Vector3[parts.Count];
            var partMaxs = new Vector3[parts.Count];
            Parallel.For(0, parts.Count, p =>
            {
                var pMin = new Vector3(float.MaxValue);
                var pMax = new Vector3(float.MinValue);
                TransformCompositePartPose(
                    parts[p],
                    frameSkeletonWorldMatrices,
                    destVertices,
                    destNormals,
                    ref pMin,
                    ref pMax,
                    expandBounds: true,
                    frameTime: frameTime,
                    morphPosScratch: partMorphPosScratch != null && p < partMorphPosScratch.Length ? partMorphPosScratch[p] : null,
                    morphNormScratch: partMorphNormScratch != null && p < partMorphNormScratch.Length ? partMorphNormScratch[p] : null);
                partMins[p] = pMin;
                partMaxs[p] = pMax;
            });

            for (var p = 0; p < parts.Count; p++)
            {
                if (partMins[p].X <= partMaxs[p].X)
                {
                    ExpandBounds(partMins[p], ref min, ref max);
                    ExpandBounds(partMaxs[p], ref min, ref max);
                }
            }
        }

        internal static Vector3[]? SkinCompositeFrameNormals(
            IReadOnlyList<PreparedAvatarPartRuntime> parts,
            int totalVertexCount,
            Matrix4[]? frameSkeletonWorldMatrices,
            Vector3[]? destination = null,
            float frameTime = 0f,
            Vector3[]?[]? partMorphPosScratch = null,
            Vector3[]?[]? partMorphNormScratch = null)
        {
            if (parts == null || parts.Count == 0 || totalVertexCount <= 0)
            {
                return null;
            }

            var result = destination != null && destination.Length == totalVertexCount
                ? destination
                : new Vector3[totalVertexCount];

            for (var p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                var refSourceIndices = part.ReferenceMesh.SourceVertexIndices;
                var sourceNorms = part.SourceNormals;
                if (sourceNorms != null
                    && part.BlendShapes != null
                    && (part.BlendShapes.HasAnimatedWeights || part.BlendShapes.HasBaseWeights))
                {
                    var posScratch = partMorphPosScratch != null && p < partMorphPosScratch.Length ? partMorphPosScratch[p] : null;
                    var morphedPos = posScratch != null && posScratch.Length == part.SourceVertices.Length
                        ? posScratch
                        : new Vector3[part.SourceVertices.Length];
                    var normScratch = partMorphNormScratch != null && p < partMorphNormScratch.Length ? partMorphNormScratch[p] : null;
                    var morphedNorm = normScratch != null && normScratch.Length == sourceNorms.Length
                        ? normScratch
                        : new Vector3[sourceNorms.Length];
                    Array.Copy(sourceNorms, morphedNorm, sourceNorms.Length);
                    part.BlendShapes.ApplyAtTimeToVector3(frameTime, morphedPos, morphedNorm);
                    sourceNorms = morphedNorm;
                }

                var vOff = part.VertexOffset;

                if (part.IsSkinned
                    && part.Mesh.m_BindPose is { Length: > 0 } bindPoses
                    && part.Mesh.m_Skin is { Length: > 0 } skinWeights
                    && skinWeights.Length >= part.SourceVertices.Length)
                {
                    var boneCount = bindPoses.Length;
                    var normalMatrices = new Matrix3[boneCount];
                    var boneMap = part.BoneToSkeletonNodeMap;
                    for (var b = 0; b < boneCount; b++)
                    {
                        var skelIdx = boneMap != null
                            ? (b < boneMap.Length ? boneMap[b] : -1)
                            : b;
                        if (frameSkeletonWorldMatrices != null && skelIdx >= 0 && skelIdx < frameSkeletonWorldMatrices.Length)
                        {
                            var otkMat = Services.MeshPreviewSkeletonBuilder.BindPoseToOpenTkMatrix(bindPoses[b]);
                            normalMatrices[b] = ComputeNormalMatrix(otkMat * frameSkeletonWorldMatrices[skelIdx]);
                        }
                        else
                        {
                            normalMatrices[b] = Matrix3.Identity;
                        }
                    }

                    for (var v = 0; v < refSourceIndices.Length; v++)
                    {
                        var srcIdx = refSourceIndices[v];
                        var srcNorm = sourceNorms != null && srcIdx < sourceNorms.Length ? sourceNorms[srcIdx] : Vector3.UnitY;
                        var skin = skinWeights[srcIdx];
                        var skinnedNorm = Vector3.Zero;
                        var weights = skin?.weight;
                        var boneIndices = skin?.boneIndex;
                        var influenceCount = weights != null && boneIndices != null
                            ? Math.Min(weights.Length, boneIndices.Length)
                            : 0;
                        for (var j = 0; j < influenceCount; j++)
                        {
                            var w = weights![j];
                            if (w <= 0f)
                            {
                                continue;
                            }

                            var bIdx = boneIndices![j];
                            if (bIdx >= 0 && bIdx < normalMatrices.Length)
                            {
                                skinnedNorm += Vector3.TransformRow(srcNorm, normalMatrices[bIdx]) * w;
                            }
                        }

                        if (IsFinitePoint(skinnedNorm) && skinnedNorm.LengthSquared > 1e-10f)
                        {
                            result[vOff + v] = Vector3.Normalize(skinnedNorm);
                        }
                        else if (IsFinitePoint(srcNorm) && srcNorm.LengthSquared > 1e-10f)
                        {
                            result[vOff + v] = Vector3.Normalize(srcNorm);
                        }
                        else
                        {
                            result[vOff + v] = Vector3.UnitY;
                        }
                    }
                }
                else
                {
                    Matrix4 rigidMat;
                    if (frameSkeletonWorldMatrices != null
                        && part.RigidAttachNodeIndex >= 0
                        && part.RigidAttachNodeIndex < frameSkeletonWorldMatrices.Length)
                    {
                        rigidMat = part.RigidLocalOffset * frameSkeletonWorldMatrices[part.RigidAttachNodeIndex];
                    }
                    else
                    {
                        rigidMat = part.RigidLocalOffset;
                    }

                    var rigidNormalMat = ComputeNormalMatrix(rigidMat);
                    for (var v = 0; v < refSourceIndices.Length; v++)
                    {
                        var srcIdx = refSourceIndices[v];
                        var srcNorm = sourceNorms != null && srcIdx < sourceNorms.Length ? sourceNorms[srcIdx] : Vector3.UnitY;
                        var outNorm = Vector3.TransformRow(srcNorm, rigidNormalMat);
                        if (IsFinitePoint(outNorm) && outNorm.LengthSquared > 1e-10f)
                        {
                            result[vOff + v] = Vector3.Normalize(outNorm);
                        }
                        else if (IsFinitePoint(srcNorm) && srcNorm.LengthSquared > 1e-10f)
                        {
                            result[vOff + v] = Vector3.Normalize(srcNorm);
                        }
                        else
                        {
                            result[vOff + v] = Vector3.UnitY;
                        }
                    }
                }
            }

            return result;
        }

        internal static PreparedAvatarPreviewGLData? PrepareCompositeStaticAvatarGLData(
            IReadOnlyList<AvatarPreviewPartSpec> partSpecs,
            Vector3[] bonePositions,
            Matrix4[]? restSkeletonWorldMatrices,
            int[] parentIndices,
            string[]? boneNames,
            float densityPercent,
            float boneScale)
        {
            if (!BuildCompositePartRuntimes(
                    partSpecs,
                    densityPercent,
                    out var parts,
                    out var totalVertexCount,
                    out var combinedIndices,
                    out var combinedColors,
                    out var combinedUvs,
                    out var combinedSubMeshCounts,
                    out var rawMin,
                    out var rawMax))
            {
                return PrepareSkeletonOnlyAvatarGLData(bonePositions, parentIndices, boneNames, boneScale);
            }

            var combinedVerts = new Vector3[totalVertexCount];
            var combinedNormals = new Vector3[totalVertexCount];
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);

            for (var p = 0; p < parts.Count; p++)
            {
                TransformCompositePartPose(
                    parts[p],
                    restSkeletonWorldMatrices,
                    combinedVerts,
                    combinedNormals,
                    ref min,
                    ref max,
                    expandBounds: true);
            }

            int boneLinesCount = 0;
            int jointPointsCount = 0;
            Vector3[] skeletonVerts = Array.Empty<Vector3>();
            if (bonePositions != null && parentIndices != null && bonePositions.Length > 0)
            {
                for (var i = 0; i < bonePositions.Length; i++)
                {
                    ExpandBounds(bonePositions[i], ref min, ref max);
                }

                skeletonVerts = BuildSkeletonVerticesStatic(bonePositions, parentIndices, boneScale, out boneLinesCount, out jointPointsCount);
            }

            if (!IsFinitePoint(min) || !IsFinitePoint(max) || min.X > max.X)
            {
                min = rawMin;
                max = rawMax;
            }

            var calculatedNormals = BuildCalculatedNormals(combinedVerts, combinedIndices);
            var modelMatrix = CreatePreviewModelMatrix(min, max);
            var autoViewMatrix = bonePositions != null && bonePositions.Length > 0
                ? CreateAvatarInitialViewMatrix(bonePositions, boneNames)
                : CreateUnityAutoViewMatrix();
            var combinedReference = new PreviewMeshGeometry(
                combinedVerts,
                combinedIndices,
                Enumerable.Range(0, totalVertexCount).ToArray(),
                combinedSubMeshCounts);

            return new PreparedAvatarPreviewGLData
            {
                Mesh = parts[0].Mesh,
                SourceVertexData = combinedVerts,
                SourceIndices = new List<uint>(),
                SourceMeshMin = min,
                SourceMeshMax = max,
                ReferenceMesh = combinedReference,
                SourceNormals = combinedNormals,
                Normals = combinedNormals,
                CalculatedNormals = calculatedNormals,
                Colors = combinedColors,
                Uvs = combinedUvs,
                SubMeshIndexCounts = combinedSubMeshCounts,
                SkeletonVertices = skeletonVerts,
                BoneLinesCount = boneLinesCount,
                JointPointsCount = jointPointsCount,
                ModelMatrixData = modelMatrix,
                AutoViewMatrix = autoViewMatrix,
                ParentIndices = parentIndices ?? Array.Empty<int>(),
                StaticBonePositions = bonePositions,
                StaticSkeletonWorldMatrices = restSkeletonWorldMatrices,
                CompositeParts = parts
            };
        }

        internal static PreparedAvatarPreviewGLData? PrepareCompositeAnimatedAvatarGLData(
            IReadOnlyList<AvatarPreviewPartSpec> partSpecs,
            Vector3[][] frames,
            Matrix4[][] skeletonWorldMatrices,
            int[] parentIndices,
            float fps,
            string[]? boneNames,
            float densityPercent,
            float boneScale)
        {
            if (frames == null || frames.Length == 0 || skeletonWorldMatrices == null || skeletonWorldMatrices.Length == 0)
            {
                return null;
            }

            var hasParts = BuildCompositePartRuntimes(
                partSpecs,
                densityPercent,
                out var parts,
                out var totalVertexCount,
                out var combinedIndices,
                out var combinedColors,
                out var combinedUvs,
                out var combinedSubMeshCounts,
                out var rawMin,
                out var rawMax);

            var frameCount = Math.Min(frames.Length, skeletonWorldMatrices.Length);
            var animMin = new Vector3(float.MaxValue);
            var animMax = new Vector3(float.MinValue);

            Vector3[][]? localAnimatedVerts = null;
            Vector3[][]? localAnimatedNormals = null;
            Vector3[] initialVerts = Array.Empty<Vector3>();
            Vector3[]? initialNormals = null;

            if (hasParts)
            {
                var safeFps = fps > 0f && float.IsFinite(fps) ? fps : 30f;
                var precomputeVertices = (long)frameCount * totalVertexCount <= MaxPrecomputedVertexFrames;
                var precomputeNormals = precomputeVertices && (long)frameCount * totalVertexCount <= MaxPrecomputedNormalVertexFrames;

                if (precomputeVertices)
                {
                    localAnimatedVerts = new Vector3[frameCount][];
                    localAnimatedNormals = precomputeNormals ? new Vector3[frameCount][] : null;
                    AllocateCompositeMorphScratch(parts, needNormals: precomputeNormals, out var partMorphPosScratch, out var partMorphNormScratch);

                    for (var f = 0; f < frameCount; f++)
                    {
                        var frameVerts = new Vector3[totalVertexCount];
                        var frameNormals = precomputeNormals ? new Vector3[totalVertexCount] : null;
                        SkinCompositeFrame(
                            parts,
                            skeletonWorldMatrices[f],
                            f / safeFps,
                            frameVerts,
                            frameNormals,
                            partMorphPosScratch,
                            partMorphNormScratch,
                            ref animMin,
                            ref animMax,
                            expandBounds: true);

                        localAnimatedVerts[f] = frameVerts;
                        if (localAnimatedNormals != null && frameNormals != null)
                        {
                            localAnimatedNormals[f] = frameNormals;
                        }
                    }

                    initialVerts = localAnimatedVerts[0];
                    initialNormals = localAnimatedNormals != null
                        ? localAnimatedNormals[0]
                        : SkinCompositeFrameNormals(
                            parts,
                            totalVertexCount,
                            skeletonWorldMatrices[0],
                            frameTime: 0f,
                            partMorphPosScratch: partMorphPosScratch,
                            partMorphNormScratch: partMorphNormScratch);
                }
                else
                {
                    // On-demand skinning mode: do NOT pre-bake Vector3[frameCount][].
                    // Compute frame 0 (positions + normals including BlendShapes) and sample up to 16 evenly spaced
                    // frames into a single reusable scratch buffer for accurate camera bounds.
                    initialVerts = new Vector3[totalVertexCount];
                    initialNormals = new Vector3[totalVertexCount];
                    AllocateCompositeMorphScratch(parts, needNormals: true, out var partMorphPosScratch, out var partMorphNormScratch);

                    SkinCompositeFrame(
                        parts,
                        skeletonWorldMatrices[0],
                        0f,
                        initialVerts,
                        initialNormals,
                        partMorphPosScratch,
                        partMorphNormScratch,
                        ref animMin,
                        ref animMax,
                        expandBounds: true);

                    if (frameCount > 1)
                    {
                        var boundsVertsScratch = new Vector3[totalVertexCount];
                        var sampleFrames = SelectBoundsSampleFrames(frameCount, BoundsSampleFrameLimit);
                        for (var s = 0; s < sampleFrames.Length; s++)
                        {
                            var sampleFrame = sampleFrames[s];
                            if (sampleFrame == 0)
                            {
                                continue;
                            }

                            SkinCompositeFrame(
                                parts,
                                skeletonWorldMatrices[sampleFrame],
                                sampleFrame / safeFps,
                                boundsVertsScratch,
                                destNormals: null,
                                partMorphPosScratch,
                                partMorphNormScratch: null,
                                ref animMin,
                                ref animMax,
                                expandBounds: true);
                        }
                    }
                }
            }

            var firstFrameBones = frames[0];
            for (var f = 0; f < frameCount; f++)
            {
                foreach (var bonePos in frames[f])
                {
                    ExpandBounds(bonePos, ref animMin, ref animMax);
                }
            }

            if (!IsFinitePoint(animMin) || !IsFinitePoint(animMax) || animMin.X > animMax.X)
            {
                animMin = rawMin;
                animMax = rawMax;
            }

            if (!IsFinitePoint(animMin) || !IsFinitePoint(animMax) || animMin.X > animMax.X)
            {
                animMin = Vector3.Zero;
                animMax = Vector3.Zero;
            }

            var skeletonVerts = BuildSkeletonVerticesStatic(firstFrameBones, parentIndices, boneScale, out int boneLines, out int jointPoints);
            if (!hasParts && skeletonVerts.Length == 0)
            {
                return null;
            }

            var calculatedNormals = hasParts
                ? BuildCalculatedNormals(initialVerts, combinedIndices)
                : Array.Empty<Vector3>();
            var modelMatrix = CreatePreviewModelMatrix(animMin, animMax);
            var autoViewMatrix = CreateAvatarInitialViewMatrix(firstFrameBones, boneNames);
            var combinedReference = hasParts
                ? new PreviewMeshGeometry(initialVerts, combinedIndices, Enumerable.Range(0, totalVertexCount).ToArray(), combinedSubMeshCounts)
                : new PreviewMeshGeometry(Array.Empty<Vector3>(), Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());

            return new PreparedAvatarPreviewGLData
            {
                Mesh = hasParts ? parts[0].Mesh : null,
                SourceVertexData = initialVerts,
                SourceIndices = new List<uint>(),
                SourceMeshMin = animMin,
                SourceMeshMax = animMax,
                ReferenceMesh = combinedReference,
                SourceNormals = initialNormals,
                Normals = initialNormals,
                CalculatedNormals = calculatedNormals,
                Colors = hasParts ? combinedColors : Array.Empty<Vector4>(),
                Uvs = hasParts ? combinedUvs : null,
                SubMeshIndexCounts = hasParts ? combinedSubMeshCounts : Array.Empty<int>(),
                SkeletonVertices = skeletonVerts,
                BoneLinesCount = boneLines,
                JointPointsCount = jointPoints,
                ModelMatrixData = modelMatrix,
                AutoViewMatrix = autoViewMatrix,
                ParentIndices = parentIndices,
                AnimationFrames = frames,
                BoneMatrices = skeletonWorldMatrices,
                AnimatedMeshVertices = localAnimatedVerts,
                AnimatedMeshNormals = localAnimatedNormals,
                CompositeParts = hasParts ? parts : null,
                Fps = fps > 0f && float.IsFinite(fps) ? fps : 30f
            };
        }

        internal void ApplyPreparedAvatarPreview(PreparedAvatarPreviewGLData prepared)
        {
            ClearScene3DMode();
            isAvatarMode = true;
            ClearMeshPreviewSource();
            StopAnimation();
            ApplyMaterialResetState(resetMaterialOverrides: true);
            ++meshLoadCounter;

            meshPreviewSource = prepared.Mesh ?? prepared.CompositeParts?.FirstOrDefault()?.Mesh;
            meshPreviewSourceUvs = prepared.Uvs;
            avatarReferenceMeshSource = prepared.Mesh;
            avatarReferenceSourceVertices = prepared.SourceVertexData;
            avatarReferenceSourceNormals = prepared.SourceNormals;
            avatarReferenceSourceVertexIndices = prepared.ReferenceMesh.SourceVertexIndices;
            avatarReferenceSourceIndices = prepared.SourceIndices;
            avatarReferenceMin = prepared.SourceMeshMin;
            avatarReferenceMax = prepared.SourceMeshMax;
            avatarReferenceBlendShapes = prepared.BlendShapes;
            avatarCompositeParts = prepared.CompositeParts;
            avatarStaticSkeletonWorldMatrices = prepared.StaticSkeletonWorldMatrices;
            vertexData = prepared.IsAnimated && prepared.AnimatedMeshVertices != null && prepared.AnimatedMeshVertices.Length > 0
                ? prepared.AnimatedMeshVertices[0]
                : prepared.ReferenceMesh.Vertices;
            SetInitialPreviewFrame(prepared.AutoViewMatrix, prepared.ModelMatrixData);
            indiceData = prepared.ReferenceMesh.Indices;
            normalData = prepared.Normals;
            normal2Data = prepared.CalculatedNormals.Length == vertexData.Length
                ? prepared.CalculatedNormals
                : BuildCalculatedNormals(vertexData, indiceData);
            colorData = prepared.Colors.Length == vertexData.Length
                ? prepared.Colors
                : ExtractMeshColors(null, vertexData.Length);
            uvData = prepared.Uvs;
            previewSubMeshIndexCounts = prepared.SubMeshIndexCounts;

            boneLinesVertexCount = prepared.BoneLinesCount;
            jointPointsVertexCount = prepared.JointPointsCount;

            if (prepared.IsAnimated && prepared.AnimationFrames != null)
            {
                animationFrames = prepared.AnimationFrames;
                animParentIndices = prepared.ParentIndices;
                animCurrentFrame = 0;
                animFps = prepared.Fps > 0 ? prepared.Fps : 30f;
                avatarReferenceBoneMatrices = prepared.BoneMatrices;
                avatarReferenceParentIndices = prepared.ParentIndices;
                animBoneLinesPerFrame = prepared.BoneLinesCount;
                animJointPointsPerFrame = prepared.JointPointsCount;
                animatedMeshVertices = prepared.AnimatedMeshVertices;
                animatedMeshNormals = prepared.AnimatedMeshNormals;
                ClearDynamicSkinScratchBuffers();

                lock (skeletonLock)
                {
                    pendingSkeletonVertices = prepared.SkeletonVertices;
                }

                vao = 0;
                RequestNextFrameRendering();

                StartAnimationTimer();
            }
            else
            {
                staticBonePositions = prepared.StaticBonePositions;
                staticParentIndices = prepared.ParentIndices;
                avatarReferenceBoneMatrices = null;
                avatarReferenceParentIndices = null;
                animatedMeshVertices = null;
                animatedMeshNormals = null;
                ClearDynamicSkinScratchBuffers();

                lock (skeletonLock)
                {
                    pendingSkeletonVertices = prepared.SkeletonVertices;
                }

                vao = 0;
                RequestNextFrameRendering();
            }
        }
        public void SetAvatar(Mesh m_Mesh, Vector3[] bonePositions, int[] parentIndices, string[]? boneNames = null)
        {
            ClearScene3DMode();
            isAvatarMode = true;
            ClearMeshPreviewSource();
            StopAnimation();
            ApplyMaterialResetState(resetMaterialOverrides: true);
            m_Mesh.EnsureProcessed();
            if (m_Mesh.m_VertexCount <= 0)
            {
                return;
            }

            int currentLoadId = ++meshLoadCounter;
            var density = previewMeshDensityPercent;
            var scale = boneScale;

            System.Threading.Tasks.Task.Run(() =>
            {
                var prepared = PrepareStaticAvatarGLData(
                    m_Mesh,
                    bonePositions,
                    parentIndices,
                    boneNames,
                    density,
                    scale);
                if (prepared == null)
                {
                    return;
                }

                global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (currentLoadId != meshLoadCounter)
                    {
                        return;
                    }

                    ApplyPreparedAvatarPreview(prepared);
                });
            });
        }

        public void SetAnimatedAvatar(Mesh m_Mesh, Vector3[][] frames, Matrix4[][] boneMatrices, int[] parentIndices, float fps, string[]? boneNames = null)
        {
            ClearScene3DMode();
            isAvatarMode = true;
            ClearMeshPreviewSource();
            StopAnimation();
            ApplyMaterialResetState(resetMaterialOverrides: true);
            m_Mesh.EnsureProcessed();
            if (m_Mesh.m_VertexCount <= 0 || frames.Length == 0)
            {
                return;
            }

            int currentLoadId = ++meshLoadCounter;
            var density = previewMeshDensityPercent;
            var scale = boneScale;

            System.Threading.Tasks.Task.Run(() =>
            {
                var prepared = PrepareAnimatedAvatarGLData(
                    m_Mesh,
                    frames,
                    boneMatrices,
                    parentIndices,
                    fps,
                    boneNames,
                    density,
                    scale);
                if (prepared == null)
                {
                    return;
                }

                global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (currentLoadId != meshLoadCounter)
                    {
                        return;
                    }

                    ApplyPreparedAvatarPreview(prepared);
                });
            });
        }

        public bool IsAnimationLooping
        {
            get => animLooping;
            set
            {
                if (animLooping == value)
                {
                    return;
                }

                animLooping = value;
                animClock.SetLooping(value);
            }
        }

        public double AnimationPlaybackSpeed
        {
            get => animPlaybackSpeed;
            set
            {
                var clamped = double.IsFinite(value) && value > 0.0
                    ? Math.Clamp(value, 0.1, 4.0)
                    : 1.0;
                if (Math.Abs(animPlaybackSpeed - clamped) <= 1e-6)
                {
                    return;
                }

                animPlaybackSpeed = clamped;
                animClock.SetPlaybackSpeed(clamped);
            }
        }

        private void StartAnimationTimer()
        {
            if (animTimer != null)
            {
                animTimer.Stop();
                animTimer.Tick -= OnAnimationTick;
                animTimer = null;
            }

            var totalFrames = AnimTotalFrames;
            var safeFps = animFps > 0f && float.IsFinite(animFps) ? animFps : 30f;
            animFps = safeFps;
            animClock.Configure(
                totalFrames: totalFrames,
                fps: safeFps,
                durationSeconds: 0.0,
                isLooping: animLooping,
                playbackSpeed: animPlaybackSpeed);
            animCurrentFrame = 0;

            animTimer = new global::Avalonia.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            animTimer.Tick += OnAnimationTick;
            if (_suspendedForHiddenTab)
            {
                isAnimPlaying = false;
                animPausedByHiddenTab = true;
            }
            else
            {
                PlayAnimation();
            }
        }

        internal void StartMaterialShaderAnimation(int frames, float fps)
        {
            StopAnimation();
            materialShaderFrameCount = Math.Max(0, frames);
            animFps = fps > 0f && float.IsFinite(fps) ? fps : 30f;
            if (materialShaderFrameCount > 0)
            {
                StartAnimationTimer();
            }
        }

        public void PlayAnimation()
        {
            if (AnimTotalFrames == 0 || animTimer == null)
            {
                return;
            }

            if (!isAnimPlaying)
            {
                animPausedByHiddenTab = false;
                if (!animLooping && animCurrentFrame >= AnimTotalFrames - 1 && AnimTotalFrames > 1)
                {
                    var restarted = animClock.Restart();
                    ApplyAnimationFrame(restarted.CurrentFrame, forceUpdate: true);
                }
                else
                {
                    animClock.Resume();
                }

                animTimer.Start();
                isAnimPlaying = true;
                AnimationPlaybackStateChanged?.Invoke(true);
            }
        }

        public void PauseAnimation()
        {
            animPausedByHiddenTab = false;
            if (animTimer != null && isAnimPlaying)
            {
                animClock.Pause();
                animTimer.Stop();
                isAnimPlaying = false;
                AnimationPlaybackStateChanged?.Invoke(false);
            }
        }

        public void StepAnimationFrame(int delta)
        {
            var total = AnimTotalFrames;
            if (total <= 0)
            {
                return;
            }

            PauseAnimation();
            int nextFrame;
            if (animLooping)
            {
                nextFrame = ((animCurrentFrame + delta) % total + total) % total;
            }
            else
            {
                nextFrame = Math.Clamp(animCurrentFrame + delta, 0, total - 1);
            }

            SeekAnimationFrame(nextFrame);
        }

        public readonly record struct MeshPreviewQuiescenceMetrics(
            bool IsAnimTimerRunning,
            bool IsSceneFlyActive,
            bool IsColliderBuildRunning,
            bool IsNativeMeshRenderPending,
            bool IsSuspendedForHiddenTab)
        {
            public bool IsQuiescent =>
                !IsAnimTimerRunning
                && !IsSceneFlyActive
                && !IsColliderBuildRunning
                && !IsNativeMeshRenderPending;
        }

        public MeshPreviewQuiescenceMetrics CaptureQuiescenceMetrics()
        {
            return new MeshPreviewQuiescenceMetrics(
                IsAnimTimerRunning: isAnimPlaying || (animTimer?.IsEnabled == true),
                IsSceneFlyActive: sceneFlyLoopActive || (sceneFlyTimer?.IsEnabled == true),
                IsColliderBuildRunning: IsColliderIndexBuildActive,
                IsNativeMeshRenderPending: System.Threading.Volatile.Read(ref nativeMeshRenderPending) != 0,
                IsSuspendedForHiddenTab: _suspendedForHiddenTab);
        }

        private double? suspendedAnimTimeSeconds;
        private long suspendedAnimSeekGeneration;

        public void SuspendForHiddenTab()
        {
            _suspendedForHiddenTab = true;
            if (isAnimPlaying)
            {
                if (animClock != null)
                {
                    var paused = animClock.Pause();
                    suspendedAnimTimeSeconds = paused.CurrentTimeSeconds;
                    suspendedAnimSeekGeneration = paused.SeekGeneration;
                }
                animTimer?.Stop();
                isAnimPlaying = false;
                animPausedByHiddenTab = true;
            }
            else
            {
                if (animClock != null)
                {
                    var snapshot = animClock.GetSnapshot();
                    suspendedAnimTimeSeconds = snapshot.CurrentTimeSeconds;
                    suspendedAnimSeekGeneration = snapshot.SeekGeneration;
                }
                if (animTimer != null && animTimer.IsEnabled)
                {
                    animTimer.Stop();
                }
            }

            SuspendNativeMeshForHiddenTab();
            SuspendScene3DForHiddenTab();
        }

        internal void ClearHiddenTabSuspensionForIncomingLoad()
        {
            _suspendedForHiddenTab = false;
            scene3DSuspendedByHiddenTab = false;
            colliderBuildCancelledByHiddenTab = false;
        }

        public void ResumeAfterHiddenTab()
        {
            ResumeAfterHiddenTab(resumeAnimationOverride: null);
        }

        internal void ResumeAfterHiddenTab(bool? resumeAnimationOverride)
        {
            _suspendedForHiddenTab = false;
            bool shouldResumeAnim = resumeAnimationOverride ?? animPausedByHiddenTab;
            animPausedByHiddenTab = false;
            var savedTime = suspendedAnimTimeSeconds;
            var savedSeekGen = suspendedAnimSeekGeneration;
            suspendedAnimTimeSeconds = null;

            if (animClock != null
                && savedTime is double preservedTime
                && preservedTime > 0.0
                && animClock.SeekGeneration == savedSeekGen
                && Math.Abs(animClock.CurrentTimeSeconds - preservedTime) > 1e-6)
            {
                var restored = animClock.SeekTime(preservedTime);
                ApplyAnimationFrame(restored.CurrentFrame, forceUpdate: false);
            }

            if (shouldResumeAnim)
            {
                if (AnimTotalFrames > 0 && !isAnimPlaying)
                {
                    animClock?.Resume();
                    animTimer?.Start();
                    isAnimPlaying = true;
                }
            }

            ResumeNativeMeshAfterHiddenTab();

            if (isScene3DMode)
            {
                ResumeScene3DAfterHiddenTab();
            }
            else
            {
                scene3DSuspendedByHiddenTab = false;
                colliderBuildCancelledByHiddenTab = false;
                if (IsVisible)
                {
                    RequestNextFrameRendering();
                }
            }
        }

        public void RestartAnimation()
        {
            if (AnimTotalFrames == 0)
            {
                return;
            }

            animPausedByHiddenTab = false;
            var snapshot = animClock.Restart();
            if (animTimer != null && !isAnimPlaying)
            {
                animTimer.Start();
                isAnimPlaying = true;
            }

            ApplyAnimationFrame(snapshot.CurrentFrame, forceUpdate: true);
        }

        public void SeekAnimationFrame(int frame)
        {
            if (AnimTotalFrames == 0)
            {
                return;
            }

            var snapshot = animClock.SeekFrame(frame);
            ApplyAnimationFrame(snapshot.CurrentFrame, forceUpdate: true);
        }

        private void ClearDynamicSkinScratchBuffers()
        {
            dynamicSkinVerticesBuffers[0] = null;
            dynamicSkinVerticesBuffers[1] = null;
            dynamicSkinNormalsBuffers[0] = null;
            dynamicSkinNormalsBuffers[1] = null;
            dynamicSkinBufferIndex = 0;
            dynamicCompositeMorphPosScratch = null;
            dynamicCompositeMorphNormScratch = null;
            dynamicSingleMorphPosScratch = null;
            dynamicSingleMorphNormScratch = null;
        }

        private Vector3[] AcquireDynamicSkinVerticesBuffer(int bufferIndex, int vertexCount)
        {
            var existing = dynamicSkinVerticesBuffers[bufferIndex];
            if (existing != null && existing.Length == vertexCount)
            {
                return existing;
            }

            var created = new Vector3[vertexCount];
            dynamicSkinVerticesBuffers[bufferIndex] = created;
            return created;
        }

        private Vector3[] AcquireDynamicSkinNormalsBuffer(int bufferIndex, int vertexCount)
        {
            var existing = dynamicSkinNormalsBuffers[bufferIndex];
            if (existing != null && existing.Length == vertexCount)
            {
                return existing;
            }

            var created = new Vector3[vertexCount];
            dynamicSkinNormalsBuffers[bufferIndex] = created;
            return created;
        }

        private void EnsureDynamicCompositeMorphScratch(IReadOnlyList<PreparedAvatarPartRuntime> parts, bool needNormals)
        {
            for (var p = 0; p < parts.Count; p++)
            {
                var bs = parts[p].BlendShapes;
                if (bs == null || (!bs.HasAnimatedWeights && !bs.HasBaseWeights))
                {
                    continue;
                }

                if (dynamicCompositeMorphPosScratch == null || dynamicCompositeMorphPosScratch.Length != parts.Count)
                {
                    dynamicCompositeMorphPosScratch = new Vector3[]?[parts.Count];
                }

                if (dynamicCompositeMorphPosScratch[p] == null || dynamicCompositeMorphPosScratch[p]!.Length != parts[p].SourceVertices.Length)
                {
                    dynamicCompositeMorphPosScratch[p] = new Vector3[parts[p].SourceVertices.Length];
                }

                if (needNormals && parts[p].SourceNormals != null)
                {
                    if (dynamicCompositeMorphNormScratch == null || dynamicCompositeMorphNormScratch.Length != parts.Count)
                    {
                        dynamicCompositeMorphNormScratch = new Vector3[]?[parts.Count];
                    }

                    if (dynamicCompositeMorphNormScratch[p] == null || dynamicCompositeMorphNormScratch[p]!.Length != parts[p].SourceNormals!.Length)
                    {
                        dynamicCompositeMorphNormScratch[p] = new Vector3[parts[p].SourceNormals!.Length];
                    }
                }
            }
        }

        private void EnsureDynamicSingleMorphScratch(int sourceVertexCount, int sourceNormalCount, bool hasBlendShapes, bool needNormals)
        {
            if (!hasBlendShapes)
            {
                return;
            }

            if (dynamicSingleMorphPosScratch == null || dynamicSingleMorphPosScratch.Length != sourceVertexCount)
            {
                dynamicSingleMorphPosScratch = new Vector3[sourceVertexCount];
            }

            if (needNormals && sourceNormalCount > 0)
            {
                if (dynamicSingleMorphNormScratch == null || dynamicSingleMorphNormScratch.Length != sourceNormalCount)
                {
                    dynamicSingleMorphNormScratch = new Vector3[sourceNormalCount];
                }
            }
        }

        private void PublishAnimatedFrameGeometry(Vector3[] frameVerts, Vector3[]? skinnedNormals)
        {
            vertexData = frameVerts;
            if (skinnedNormals != null)
            {
                normalData = skinnedNormals;
            }

            Vector3[]? frameNormals;
            if (normalMode == 1 && indiceData != null)
            {
                normal2Data = BuildCalculatedNormals(frameVerts, indiceData);
                frameNormals = normal2Data;
            }
            else if (skinnedNormals != null)
            {
                frameNormals = skinnedNormals;
            }
            else if (indiceData != null)
            {
                normal2Data = BuildCalculatedNormals(frameVerts, indiceData);
                frameNormals = normal2Data;
            }
            else
            {
                frameNormals = null;
            }

            lock (meshLock)
            {
                pendingMeshVertices = frameVerts;
                if (frameNormals != null)
                {
                    pendingMeshNormals = frameNormals;
                }
            }
        }

        public void StopAnimation()
        {
            if (animTimer != null)
            {
                animTimer.Stop();
                animTimer.Tick -= OnAnimationTick;
                animTimer = null;
            }
            animClock.Reset();
            animationFrames = null;
            materialShaderFrameCount = 0;
            animParentIndices = null;
            animCurrentFrame = 0;
            isAnimPlaying = false;
            animPausedByHiddenTab = false;
            suspendedAnimTimeSeconds = null;
            suspendedAnimSeekGeneration = 0;
            animatedMeshVertices = null;
            animatedMeshNormals = null;
            ClearDynamicSkinScratchBuffers();
            staticBonePositions = null;
            staticParentIndices = null;
            avatarReferenceBoneMatrices = null;
            avatarReferenceParentIndices = null;
            avatarReferenceBlendShapes = null;

            lock (meshLock)
            {
                pendingMeshVertices = null;
                pendingMeshNormals = null;
            }

            lock (skeletonLock)
            {
                pendingSkeletonVertices = null;
            }
        }

        private void ClearAvatarPreviewState()
        {
            isAvatarMode = false;
            StopAnimation();
            animatedMeshVertices = null;
            animatedMeshNormals = null;
            ClearDynamicSkinScratchBuffers();
            avatarReferenceMeshSource = null;
            avatarReferenceSourceVertices = null;
            avatarReferenceSourceNormals = null;
            avatarReferenceSourceVertexIndices = null;
            avatarReferenceSourceIndices = null;
            avatarReferenceBoneMatrices = null;
            avatarReferenceParentIndices = null;
            avatarReferenceBlendShapes = null;
            avatarCompositeParts = null;
            avatarStaticSkeletonWorldMatrices = null;
            boneLinesVertexCount = 0;
            jointPointsVertexCount = 0;
            animBoneLinesPerFrame = 0;
            animJointPointsPerFrame = 0;

            lock (skeletonLock)
            {
                pendingSkeletonVertices = null;
            }

            lock (meshLock)
            {
                pendingMeshVertices = null;
                pendingMeshNormals = null;
            }
        }

        public void ClearAvatarCompositeAndMediaBuffers()
        {
            ++meshLoadCounter;
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            vertexData = null;
            normalData = null;
            normal2Data = null;
            colorData = null;
            uvData = null;
            indiceData = null;
            materialTintOverrides = null;
            previewMaterialMode = false;
            vao = 0;
        }

        private static Vector3[][]? BuildAnimatedAvatarReferenceVertices(Mesh mesh, Vector3[] sourceVertexData, PreviewMeshGeometry referenceMesh, Matrix4[][] boneMatrices, int[] parentIndices, ref Vector3 min, ref Vector3 max, bool expandBounds)
        {
            return BuildAnimatedAvatarReferenceVerticesAndNormals(
                mesh,
                sourceVertexData,
                null,
                referenceMesh,
                boneMatrices,
                parentIndices,
                ref min,
                ref max,
                expandBounds,
                out _,
                out _,
                out _,
                out _);
        }

        private static Matrix3 ComputeNormalMatrix(in Matrix4 skinningMatrix)
        {
            var upper = new Matrix3(
                skinningMatrix.M11, skinningMatrix.M12, skinningMatrix.M13,
                skinningMatrix.M21, skinningMatrix.M22, skinningMatrix.M23,
                skinningMatrix.M31, skinningMatrix.M32, skinningMatrix.M33);
            try
            {
                var det = upper.Determinant;
                if (float.IsFinite(det) && Math.Abs(det) > 1e-8f)
                {
                    return Matrix3.Transpose(upper.Inverted());
                }
            }
            catch
            {
            }

            return upper;
        }

        internal static Vector3[]? SkinFrameNormals(
            Mesh mesh,
            Vector3[] sourceNormalData,
            int[] sourceVertexIndices,
            Matrix4[] frameMatrices,
            Vector3[]? destination = null,
            Services.Scene3DBlendShapes? blendShapes = null,
            float frameTime = 0f,
            Vector3[]? morphPosScratch = null,
            Vector3[]? morphNormScratch = null)
        {
            if (sourceVertexIndices.Length == 0
                || mesh.m_Skin == null
                || mesh.m_Skin.Length < sourceNormalData.Length
                || mesh.m_BindPose == null
                || frameMatrices.Length == 0)
            {
                return null;
            }

            var activeSourceNormals = sourceNormalData;
            if (blendShapes != null && (blendShapes.HasAnimatedWeights || blendShapes.HasBaseWeights))
            {
                int morphVertexCount = Math.Max(sourceNormalData.Length, mesh.m_VertexCount);
                var morphedPos = morphPosScratch != null && morphPosScratch.Length == morphVertexCount
                    ? morphPosScratch
                    : new Vector3[morphVertexCount];
                var morphedNorm = morphNormScratch != null && morphNormScratch.Length == sourceNormalData.Length
                    ? morphNormScratch
                    : new Vector3[sourceNormalData.Length];
                Array.Copy(sourceNormalData, morphedNorm, sourceNormalData.Length);
                blendShapes.ApplyAtTimeToVector3(frameTime, morphedPos, morphedNorm);
                activeSourceNormals = morphedNorm;
            }

            var normalMatrices = new Matrix3[frameMatrices.Length];
            for (int b = 0; b < frameMatrices.Length; b++)
            {
                if (b < mesh.m_BindPose.Length)
                {
                    var otkMat = Services.MeshPreviewSkeletonBuilder.BindPoseToOpenTkMatrix(mesh.m_BindPose[b]);
                    normalMatrices[b] = ComputeNormalMatrix(otkMat * frameMatrices[b]);
                }
                else
                {
                    normalMatrices[b] = Matrix3.Identity;
                }
            }

            var result = destination != null && destination.Length == sourceVertexIndices.Length
                ? destination
                : new Vector3[sourceVertexIndices.Length];

            for (int v = 0; v < sourceVertexIndices.Length; v++)
            {
                int sourceVertexIndex = sourceVertexIndices[v];
                var sourceNormal = sourceVertexIndex >= 0 && sourceVertexIndex < activeSourceNormals.Length
                    ? activeSourceNormals[sourceVertexIndex]
                    : Vector3.UnitY;
                var skin = mesh.m_Skin[sourceVertexIndex];
                var skinnedNormal = Vector3.Zero;
                var weights = skin?.weight;
                var boneIndices = skin?.boneIndex;
                int influenceCount = weights != null && boneIndices != null
                    ? Math.Min(weights.Length, boneIndices.Length)
                    : 0;
                for (int j = 0; j < influenceCount; j++)
                {
                    float w = weights![j];
                    if (w <= 0f)
                    {
                        continue;
                    }

                    int bIdx = boneIndices![j];
                    if (bIdx >= 0 && bIdx < normalMatrices.Length)
                    {
                        skinnedNormal += Vector3.TransformRow(sourceNormal, normalMatrices[bIdx]) * w;
                    }
                }

                if (IsFinitePoint(skinnedNormal) && skinnedNormal.LengthSquared > 1e-10f)
                {
                    result[v] = Vector3.Normalize(skinnedNormal);
                }
                else if (IsFinitePoint(sourceNormal) && sourceNormal.LengthSquared > 1e-10f)
                {
                    result[v] = Vector3.Normalize(sourceNormal);
                }
                else
                {
                    result[v] = Vector3.UnitY;
                }
            }

            return result;
        }

        private static bool CanAnimateSingleAvatarMesh(
            Mesh mesh,
            Vector3[] sourceVertexData,
            int[] parentIndices,
            Services.Scene3DBlendShapes? blendShapes)
        {
            bool hasBlendShapes = blendShapes != null && (blendShapes.HasAnimatedWeights || blendShapes.HasBaseWeights);
            bool canSkin = mesh.m_Skin != null
                && mesh.m_Skin.Length >= sourceVertexData.Length
                && mesh.m_BindPose != null
                && mesh.m_BindPose.Length >= parentIndices.Length;
            return canSkin || hasBlendShapes;
        }

        internal static bool SkinSingleFrameVerticesAndNormals(
            Mesh mesh,
            Vector3[] sourceVertexData,
            Vector3[]? sourceNormalData,
            int[] sourceVertexIndices,
            Matrix4[] frameMatrices,
            int[] parentIndices,
            Services.Scene3DBlendShapes? blendShapes,
            float frameTime,
            Vector3[] destVerts,
            Vector3[]? destNormals,
            Vector3[]? morphPosScratch,
            Vector3[]? morphNormScratch,
            ref Vector3 min,
            ref Vector3 max,
            bool expandBounds)
        {
            bool hasBlendShapes = blendShapes != null && (blendShapes.HasAnimatedWeights || blendShapes.HasBaseWeights);
            bool canSkin = mesh.m_Skin != null
                && mesh.m_Skin.Length >= sourceVertexData.Length
                && mesh.m_BindPose != null
                && mesh.m_BindPose.Length >= parentIndices.Length;
            if (sourceVertexIndices.Length == 0
                || destVerts.Length < sourceVertexIndices.Length
                || (!canSkin && !hasBlendShapes))
            {
                return false;
            }

            bool computeNormals = destNormals != null
                && destNormals.Length >= sourceVertexIndices.Length
                && sourceNormalData != null
                && sourceNormalData.Length >= sourceVertexData.Length;

            var activeSourceVerts = sourceVertexData;
            var activeSourceNormals = sourceNormalData;
            if (hasBlendShapes)
            {
                var morphedPos = morphPosScratch != null && morphPosScratch.Length == sourceVertexData.Length
                    ? morphPosScratch
                    : new Vector3[sourceVertexData.Length];
                Array.Copy(sourceVertexData, morphedPos, sourceVertexData.Length);

                Vector3[]? morphedNorm = null;
                if (computeNormals && sourceNormalData != null)
                {
                    morphedNorm = morphNormScratch != null && morphNormScratch.Length == sourceNormalData.Length
                        ? morphNormScratch
                        : new Vector3[sourceNormalData.Length];
                    Array.Copy(sourceNormalData, morphedNorm, sourceNormalData.Length);
                }

                blendShapes!.ApplyAtTimeToVector3(frameTime, morphedPos, morphedNorm);
                activeSourceVerts = morphedPos;
                if (morphedNorm != null)
                {
                    activeSourceNormals = morphedNorm;
                }
            }

            if (!canSkin)
            {
                for (int v = 0; v < sourceVertexIndices.Length; v++)
                {
                    int sourceVertexIndex = sourceVertexIndices[v];
                    var pos = activeSourceVerts[sourceVertexIndex];
                    destVerts[v] = pos;
                    if (computeNormals && activeSourceNormals != null)
                    {
                        var n = activeSourceNormals[sourceVertexIndex];
                        destNormals![v] = IsFinitePoint(n) && n.LengthSquared > 1e-10f ? Vector3.Normalize(n) : Vector3.UnitY;
                    }

                    if (expandBounds)
                    {
                        ExpandBounds(pos, ref min, ref max);
                    }
                }

                return true;
            }

            var skinningMatrices = new Matrix4[frameMatrices.Length];
            var normalMatrices = computeNormals ? new Matrix3[frameMatrices.Length] : null;

            for (int b = 0; b < frameMatrices.Length; b++)
            {
                if (b < mesh.m_BindPose!.Length)
                {
                    var otkMat = Services.MeshPreviewSkeletonBuilder.BindPoseToOpenTkMatrix(mesh.m_BindPose[b]);
                    var skinMat = otkMat * frameMatrices[b];
                    skinningMatrices[b] = skinMat;
                    if (normalMatrices != null)
                    {
                        normalMatrices[b] = ComputeNormalMatrix(skinMat);
                    }
                }
                else
                {
                    skinningMatrices[b] = Matrix4.Identity;
                    if (normalMatrices != null)
                    {
                        normalMatrices[b] = Matrix3.Identity;
                    }
                }
            }

            for (int v = 0; v < sourceVertexIndices.Length; v++)
            {
                int sourceVertexIndex = sourceVertexIndices[v];
                var sourceVertex = activeSourceVerts[sourceVertexIndex];
                var sourceNormal = computeNormals ? activeSourceNormals![sourceVertexIndex] : Vector3.UnitY;
                var skin = mesh.m_Skin![sourceVertexIndex];
                Vector3 skinnedPos = Vector3.Zero;
                Vector3 skinnedNormal = Vector3.Zero;
                float totalWeight = 0f;

                var weights = skin?.weight;
                var boneIndices = skin?.boneIndex;
                int influenceCount = weights != null && boneIndices != null
                    ? Math.Min(weights.Length, boneIndices.Length)
                    : 0;
                for (int j = 0; j < influenceCount; j++)
                {
                    float w = weights![j];
                    if (w <= 0f)
                    {
                        continue;
                    }

                    int bIdx = boneIndices![j];
                    if (bIdx >= 0 && bIdx < skinningMatrices.Length)
                    {
                        var posB = Vector3.TransformPosition(sourceVertex, skinningMatrices[bIdx]);
                        skinnedPos += posB * w;
                        if (normalMatrices != null)
                        {
                            skinnedNormal += Vector3.TransformRow(sourceNormal, normalMatrices[bIdx]) * w;
                        }
                        totalWeight += w;
                    }
                }

                var outPos = totalWeight > 0f ? skinnedPos / totalWeight : sourceVertex;
                destVerts[v] = outPos;
                if (computeNormals)
                {
                    if (IsFinitePoint(skinnedNormal) && skinnedNormal.LengthSquared > 1e-10f)
                    {
                        destNormals![v] = Vector3.Normalize(skinnedNormal);
                    }
                    else if (IsFinitePoint(sourceNormal) && sourceNormal.LengthSquared > 1e-10f)
                    {
                        destNormals![v] = Vector3.Normalize(sourceNormal);
                    }
                    else
                    {
                        destNormals![v] = Vector3.UnitY;
                    }
                }

                if (expandBounds)
                {
                    ExpandBounds(outPos, ref min, ref max);
                }
            }

            return true;
        }

        private static Vector3[][]? BuildAnimatedAvatarReferenceVerticesAndNormals(
            Mesh mesh,
            Vector3[] sourceVertexData,
            Vector3[]? sourceNormalData,
            PreviewMeshGeometry referenceMesh,
            Matrix4[][] boneMatrices,
            int[] parentIndices,
            ref Vector3 min,
            ref Vector3 max,
            bool expandBounds,
            out Vector3[][]? animatedNormals,
            out Vector3[]? initialFrameVertices,
            out Vector3[]? initialFrameNormals,
            out bool computedAnimatedBounds,
            Services.Scene3DBlendShapes? blendShapes = null,
            float fps = 30f,
            int initialFrameIndex = 0)
        {
            animatedNormals = null;
            initialFrameVertices = null;
            initialFrameNormals = null;
            computedAnimatedBounds = false;

            bool hasBlendShapes = blendShapes != null && (blendShapes.HasAnimatedWeights || blendShapes.HasBaseWeights);
            int vertexCount = referenceMesh.SourceVertexIndices.Length;
            if (vertexCount == 0
                || boneMatrices.Length == 0
                || !CanAnimateSingleAvatarMesh(mesh, sourceVertexData, parentIndices, blendShapes))
            {
                return null;
            }

            int frameCount = boneMatrices.Length;
            var safeFps = fps > 0f && float.IsFinite(fps) ? fps : 30f;
            bool canComputeNormals = sourceNormalData != null && sourceNormalData.Length >= sourceVertexData.Length;
            bool precomputeVertices = (long)frameCount * vertexCount <= MaxPrecomputedVertexFrames;
            bool precomputeNormals = precomputeVertices
                && canComputeNormals
                && (long)frameCount * vertexCount <= MaxPrecomputedNormalVertexFrames;

            Vector3[]? morphPosScratch = hasBlendShapes ? new Vector3[sourceVertexData.Length] : null;
            Vector3[]? morphNormScratch = hasBlendShapes && canComputeNormals ? new Vector3[sourceNormalData!.Length] : null;

            if (precomputeVertices)
            {
                var localAnimatedMeshVerts = new Vector3[frameCount][];
                var localAnimatedMeshNormals = precomputeNormals ? new Vector3[frameCount][] : null;

                for (int f = 0; f < frameCount; f++)
                {
                    var frameVerts = new Vector3[vertexCount];
                    var frameNormals = precomputeNormals ? new Vector3[vertexCount] : null;
                    SkinSingleFrameVerticesAndNormals(
                        mesh,
                        sourceVertexData,
                        precomputeNormals ? sourceNormalData : null,
                        referenceMesh.SourceVertexIndices,
                        boneMatrices[f],
                        parentIndices,
                        blendShapes,
                        f / safeFps,
                        frameVerts,
                        frameNormals,
                        morphPosScratch,
                        precomputeNormals ? morphNormScratch : null,
                        ref min,
                        ref max,
                        expandBounds);

                    localAnimatedMeshVerts[f] = frameVerts;
                    if (localAnimatedMeshNormals != null && frameNormals != null)
                    {
                        localAnimatedMeshNormals[f] = frameNormals;
                    }
                }

                int clampedInitial = Math.Clamp(initialFrameIndex, 0, frameCount - 1);
                initialFrameVertices = localAnimatedMeshVerts[clampedInitial];
                initialFrameNormals = localAnimatedMeshNormals != null ? localAnimatedMeshNormals[clampedInitial] : null;
                computedAnimatedBounds = expandBounds;
                animatedNormals = localAnimatedMeshNormals;
                return localAnimatedMeshVerts;
            }

            // On-demand skinning mode: do NOT pre-bake Vector3[frameCount][].
            // Compute the initial frame (positions + normals with BlendShapes) and, when bounds are requested,
            // sample up to 16 evenly spaced frames into a single reusable scratch buffer.
            int targetInitialFrame = Math.Clamp(initialFrameIndex, 0, frameCount - 1);
            var initVerts = new Vector3[vertexCount];
            var initNormals = canComputeNormals ? new Vector3[vertexCount] : null;
            bool skinnedInitial = SkinSingleFrameVerticesAndNormals(
                mesh,
                sourceVertexData,
                canComputeNormals ? sourceNormalData : null,
                referenceMesh.SourceVertexIndices,
                boneMatrices[targetInitialFrame],
                parentIndices,
                blendShapes,
                targetInitialFrame / safeFps,
                initVerts,
                initNormals,
                morphPosScratch,
                canComputeNormals ? morphNormScratch : null,
                ref min,
                ref max,
                expandBounds);

            if (!skinnedInitial)
            {
                return null;
            }

            initialFrameVertices = initVerts;
            initialFrameNormals = initNormals;
            computedAnimatedBounds = expandBounds;

            if (expandBounds && frameCount > 1)
            {
                var boundsVertsScratch = new Vector3[vertexCount];
                var sampleFrames = SelectBoundsSampleFrames(frameCount, BoundsSampleFrameLimit);
                for (int s = 0; s < sampleFrames.Length; s++)
                {
                    int sampleFrame = sampleFrames[s];
                    if (sampleFrame == targetInitialFrame)
                    {
                        continue;
                    }

                    SkinSingleFrameVerticesAndNormals(
                        mesh,
                        sourceVertexData,
                        sourceNormalData: null,
                        referenceMesh.SourceVertexIndices,
                        boneMatrices[sampleFrame],
                        parentIndices,
                        blendShapes,
                        sampleFrame / safeFps,
                        boundsVertsScratch,
                        destNormals: null,
                        morphPosScratch,
                        morphNormScratch: null,
                        ref min,
                        ref max,
                        expandBounds: true);
                }
            }

            return null;
        }

        private void RebuildAvatarReferenceMeshPreview()
        {
            if (!isAvatarMode)
            {
                return;
            }

            if (avatarCompositeParts != null && avatarCompositeParts.Count > 0)
            {
                RebuildCompositeAvatarReferenceMeshPreview();
                return;
            }

            if (avatarReferenceSourceVertices == null
                || avatarReferenceSourceIndices == null
                || avatarReferenceSourceIndices.Count == 0)
            {
                return;
            }

            int currentLoadId = ++meshLoadCounter;
            var sourceVertices = avatarReferenceSourceVertices;
            var sourceNormals = avatarReferenceSourceNormals;
            var sourceIndices = avatarReferenceSourceIndices;
            var sourceMesh = avatarReferenceMeshSource;
            var boneMatrices = avatarReferenceBoneMatrices;
            var parentIndices = avatarReferenceParentIndices;
            var blendShapes = avatarReferenceBlendShapes;
            var safeFps = animFps > 0f && float.IsFinite(animFps) ? animFps : 30f;
            var snapshotActiveFrame = animCurrentFrame;
            var min = avatarReferenceMin;
            var max = avatarReferenceMax;
            var densityPercent = previewMeshDensityPercent;

            System.Threading.Tasks.Task.Run(() =>
            {
                var subMeshIndexCounts = sourceMesh != null
                    ? BuildSubMeshIndexCounts(sourceMesh, sourceIndices.Count)
                    : null;
                var referenceMesh = PreviewMeshSimplifier.Build(sourceVertices, sourceIndices, min, max, densityPercent, subMeshIndexCounts);
                Vector3[][]? rebuiltAnimatedVertices = null;
                Vector3[][]? rebuiltAnimatedNormals = null;
                Vector3[]? rebuiltInitialVertices = null;
                Vector3[]? rebuiltInitialNormals = null;

                if (sourceMesh != null && boneMatrices != null && parentIndices != null)
                {
                    var ignoredMin = min;
                    var ignoredMax = max;
                    rebuiltAnimatedVertices = BuildAnimatedAvatarReferenceVerticesAndNormals(
                        sourceMesh,
                        sourceVertices,
                        sourceNormals,
                        referenceMesh,
                        boneMatrices,
                        parentIndices,
                        ref ignoredMin,
                        ref ignoredMax,
                        expandBounds: false,
                        out rebuiltAnimatedNormals,
                        out rebuiltInitialVertices,
                        out rebuiltInitialNormals,
                        out _,
                        blendShapes: blendShapes,
                        fps: safeFps,
                        initialFrameIndex: snapshotActiveFrame);
                }

                Vector3[]? rebuiltNormals = null;
                Vector3[]? rebuiltCalcNormals = null;
                Vector4[]? rebuiltColors = null;
                Vector2[]? rebuiltUvs = null;
                if (sourceMesh != null)
                {
                    var initialVerts = rebuiltInitialVertices
                        ?? (rebuiltAnimatedVertices != null && rebuiltAnimatedVertices.Length > 0
                            ? rebuiltAnimatedVertices[0]
                            : referenceMesh.Vertices);
                    BuildReferenceSurfaceAttributes(
                        sourceMesh,
                        referenceMesh,
                        initialVerts,
                        out _,
                        out rebuiltNormals,
                        out rebuiltCalcNormals,
                        out rebuiltColors,
                        out rebuiltUvs);
                }

                global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (currentLoadId != meshLoadCounter || !isAvatarMode)
                    {
                        return;
                    }

                    int activeFrame = animCurrentFrame;
                    Vector3[] activeVertices;
                    Vector3[]? activeNormals;
                    bool hasAnimatedPose = false;

                    if (rebuiltAnimatedVertices != null && activeFrame < rebuiltAnimatedVertices.Length)
                    {
                        activeVertices = rebuiltAnimatedVertices[activeFrame];
                        activeNormals = rebuiltAnimatedNormals != null && activeFrame < rebuiltAnimatedNormals.Length
                            ? rebuiltAnimatedNormals[activeFrame]
                            : (sourceMesh != null && sourceNormals != null && boneMatrices != null && activeFrame < boneMatrices.Length
                                ? SkinFrameNormals(
                                    sourceMesh,
                                    sourceNormals,
                                    referenceMesh.SourceVertexIndices,
                                    boneMatrices[activeFrame],
                                    blendShapes: blendShapes,
                                    frameTime: activeFrame / safeFps)
                                : rebuiltNormals);
                        hasAnimatedPose = true;
                    }
                    else if (sourceMesh != null
                        && boneMatrices != null
                        && boneMatrices.Length > 0
                        && parentIndices != null
                        && CanAnimateSingleAvatarMesh(sourceMesh, sourceVertices, parentIndices, blendShapes))
                    {
                        int clampedActive = Math.Clamp(activeFrame, 0, boneMatrices.Length - 1);
                        int clampedSnapshot = Math.Clamp(snapshotActiveFrame, 0, boneMatrices.Length - 1);
                        if (clampedActive == clampedSnapshot && rebuiltInitialVertices != null)
                        {
                            activeVertices = rebuiltInitialVertices;
                            activeNormals = rebuiltInitialNormals ?? rebuiltNormals;
                            hasAnimatedPose = true;
                        }
                        else
                        {
                            var evaluatedVerts = new Vector3[referenceMesh.SourceVertexIndices.Length];
                            bool canComputeNormals = sourceNormals != null && sourceNormals.Length >= sourceVertices.Length;
                            var evaluatedNormals = canComputeNormals ? new Vector3[referenceMesh.SourceVertexIndices.Length] : null;
                            var unusedMin = Vector3.Zero;
                            var unusedMax = Vector3.Zero;
                            if (SkinSingleFrameVerticesAndNormals(
                                sourceMesh,
                                sourceVertices,
                                canComputeNormals ? sourceNormals : null,
                                referenceMesh.SourceVertexIndices,
                                boneMatrices[clampedActive],
                                parentIndices,
                                blendShapes,
                                clampedActive / safeFps,
                                evaluatedVerts,
                                evaluatedNormals,
                                morphPosScratch: null,
                                morphNormScratch: null,
                                ref unusedMin,
                                ref unusedMax,
                                expandBounds: false))
                            {
                                activeVertices = evaluatedVerts;
                                activeNormals = evaluatedNormals ?? rebuiltNormals;
                                hasAnimatedPose = true;
                            }
                            else
                            {
                                activeVertices = referenceMesh.Vertices;
                                activeNormals = rebuiltNormals;
                            }
                        }
                    }
                    else
                    {
                        activeVertices = referenceMesh.Vertices;
                        activeNormals = rebuiltNormals;
                    }

                    keepExistingTextures = true;
                    avatarReferenceSourceVertexIndices = referenceMesh.SourceVertexIndices;
                    vertexData = activeVertices;
                    indiceData = referenceMesh.Indices;
                    var activeCalcNormals = BuildCalculatedNormals(activeVertices, referenceMesh.Indices);
                    normalData = activeNormals ?? rebuiltNormals;
                    normal2Data = activeCalcNormals;
                    colorData = rebuiltColors ?? ExtractMeshColors(null, activeVertices.Length);
                    uvData = rebuiltUvs;
                    previewSubMeshIndexCounts = referenceMesh.SubMeshIndexCounts ?? subMeshIndexCounts;
                    animatedMeshVertices = rebuiltAnimatedVertices;
                    animatedMeshNormals = rebuiltAnimatedNormals;
                    ClearDynamicSkinScratchBuffers();

                    lock (meshLock)
                    {
                        pendingMeshVertices = hasAnimatedPose ? activeVertices : null;
                        pendingMeshNormals = normalMode == 0
                            ? (normalData ?? normal2Data)
                            : (normal2Data ?? normalData);
                    }

                    vao = 0;
                    RequestNextFrameRendering();
                });
            });
        }

        private void RebuildCompositeAvatarReferenceMeshPreview()
        {
            var existingParts = avatarCompositeParts;
            if (existingParts == null || existingParts.Count == 0)
            {
                return;
            }

            int currentLoadId = ++meshLoadCounter;
            var boneMatrices = avatarReferenceBoneMatrices;
            var staticWorldMatrices = avatarStaticSkeletonWorldMatrices;
            var densityPercent = previewMeshDensityPercent;
            var safeFps = animFps > 0f && float.IsFinite(animFps) ? animFps : 30f;
            var snapshotActiveFrame = animCurrentFrame;

            var specs = new List<AvatarPreviewPartSpec>(existingParts.Count);
            for (var i = 0; i < existingParts.Count; i++)
            {
                var p = existingParts[i];
                specs.Add(new AvatarPreviewPartSpec
                {
                    Mesh = p.Mesh,
                    MeshAssetId = p.MeshAssetId,
                    RendererAssetId = p.RendererAssetId,
                    IsSkinned = p.IsSkinned,
                    BoneToSkeletonNodeMap = p.BoneToSkeletonNodeMap,
                    RigidAttachNodeIndex = p.RigidAttachNodeIndex,
                    RigidLocalOffset = p.RigidLocalOffset,
                    BlendShapes = p.BlendShapes
                });
            }

            System.Threading.Tasks.Task.Run(() =>
            {
                if (!BuildCompositePartRuntimes(
                        specs,
                        densityPercent,
                        out var rebuiltParts,
                        out var totalVertexCount,
                        out var combinedIndices,
                        out var combinedColors,
                        out var combinedUvs,
                        out var combinedSubMeshCounts,
                        out var ignoredMin,
                        out var ignoredMax))
                {
                    return;
                }

                Vector3[][]? rebuiltAnimatedVertices = null;
                Vector3[][]? rebuiltAnimatedNormals = null;
                Vector3[]? staticVerts = null;
                Vector3[]? staticNormals = null;

                if (boneMatrices != null && boneMatrices.Length > 0)
                {
                    var precomputeVertices = (long)boneMatrices.Length * totalVertexCount <= MaxPrecomputedVertexFrames;
                    var precomputeNormals = precomputeVertices
                        && (long)boneMatrices.Length * totalVertexCount <= MaxPrecomputedNormalVertexFrames;

                    if (precomputeVertices)
                    {
                        rebuiltAnimatedVertices = new Vector3[boneMatrices.Length][];
                        rebuiltAnimatedNormals = precomputeNormals ? new Vector3[boneMatrices.Length][] : null;
                        AllocateCompositeMorphScratch(rebuiltParts, needNormals: precomputeNormals, out var partMorphPosScratch, out var partMorphNormScratch);

                        for (var f = 0; f < boneMatrices.Length; f++)
                        {
                            var frameVerts = new Vector3[totalVertexCount];
                            var frameNormals = precomputeNormals ? new Vector3[totalVertexCount] : null;
                            SkinCompositeFrame(
                                rebuiltParts,
                                boneMatrices[f],
                                f / safeFps,
                                frameVerts,
                                frameNormals,
                                partMorphPosScratch,
                                partMorphNormScratch,
                                ref ignoredMin,
                                ref ignoredMax,
                                expandBounds: false);

                            rebuiltAnimatedVertices[f] = frameVerts;
                            if (rebuiltAnimatedNormals != null && frameNormals != null)
                            {
                                rebuiltAnimatedNormals[f] = frameNormals;
                            }
                        }
                    }
                    else
                    {
                        var clampedSnapshot = Math.Clamp(snapshotActiveFrame, 0, boneMatrices.Length - 1);
                        staticVerts = new Vector3[totalVertexCount];
                        staticNormals = new Vector3[totalVertexCount];
                        AllocateCompositeMorphScratch(rebuiltParts, needNormals: true, out var partMorphPosScratch, out var partMorphNormScratch);
                        SkinCompositeFrame(
                            rebuiltParts,
                            boneMatrices[clampedSnapshot],
                            clampedSnapshot / safeFps,
                            staticVerts,
                            staticNormals,
                            partMorphPosScratch,
                            partMorphNormScratch,
                            ref ignoredMin,
                            ref ignoredMax,
                            expandBounds: false);
                    }
                }
                else
                {
                    staticVerts = new Vector3[totalVertexCount];
                    staticNormals = new Vector3[totalVertexCount];
                    SkinCompositeFrame(
                        rebuiltParts,
                        staticWorldMatrices,
                        0f,
                        staticVerts,
                        staticNormals,
                        partMorphPosScratch: null,
                        partMorphNormScratch: null,
                        ref ignoredMin,
                        ref ignoredMax,
                        expandBounds: false);
                }

                global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (currentLoadId != meshLoadCounter || !isAvatarMode)
                    {
                        return;
                    }

                    int activeFrame = animCurrentFrame;
                    Vector3[] activeVertices;
                    Vector3[]? activeNormals;
                    bool hasAnimatedPose = boneMatrices != null && boneMatrices.Length > 0;

                    if (rebuiltAnimatedVertices != null && activeFrame < rebuiltAnimatedVertices.Length)
                    {
                        activeVertices = rebuiltAnimatedVertices[activeFrame];
                        activeNormals = rebuiltAnimatedNormals != null && activeFrame < rebuiltAnimatedNormals.Length
                            ? rebuiltAnimatedNormals[activeFrame]
                            : (boneMatrices != null && activeFrame < boneMatrices.Length
                                ? SkinCompositeFrameNormals(rebuiltParts, totalVertexCount, boneMatrices[activeFrame], frameTime: activeFrame / safeFps)
                                : staticNormals);
                    }
                    else if (hasAnimatedPose && boneMatrices != null)
                    {
                        int clampedActive = Math.Clamp(activeFrame, 0, boneMatrices.Length - 1);
                        int clampedSnapshot = Math.Clamp(snapshotActiveFrame, 0, boneMatrices.Length - 1);
                        if (clampedActive != clampedSnapshot || staticVerts == null || staticNormals == null)
                        {
                            staticVerts = new Vector3[totalVertexCount];
                            staticNormals = new Vector3[totalVertexCount];
                            AllocateCompositeMorphScratch(rebuiltParts, needNormals: true, out var partMorphPosScratch, out var partMorphNormScratch);
                            var unusedMin = Vector3.Zero;
                            var unusedMax = Vector3.Zero;
                            SkinCompositeFrame(
                                rebuiltParts,
                                boneMatrices[clampedActive],
                                clampedActive / safeFps,
                                staticVerts,
                                staticNormals,
                                partMorphPosScratch,
                                partMorphNormScratch,
                                ref unusedMin,
                                ref unusedMax,
                                expandBounds: false);
                        }

                        activeVertices = staticVerts;
                        activeNormals = staticNormals;
                    }
                    else
                    {
                        activeVertices = staticVerts ?? Array.Empty<Vector3>();
                        activeNormals = staticNormals;
                    }

                    keepExistingTextures = true;
                    avatarCompositeParts = rebuiltParts;
                    vertexData = activeVertices;
                    indiceData = combinedIndices;
                    var activeCalcNormals = BuildCalculatedNormals(activeVertices, combinedIndices);
                    normalData = activeNormals ?? activeCalcNormals;
                    normal2Data = activeCalcNormals;
                    colorData = combinedColors;
                    uvData = combinedUvs;
                    previewSubMeshIndexCounts = combinedSubMeshCounts;
                    animatedMeshVertices = rebuiltAnimatedVertices;
                    animatedMeshNormals = rebuiltAnimatedNormals;
                    ClearDynamicSkinScratchBuffers();

                    lock (meshLock)
                    {
                        pendingMeshVertices = hasAnimatedPose ? activeVertices : null;
                        pendingMeshNormals = normalMode == 0
                            ? (normalData ?? normal2Data)
                            : (normal2Data ?? normalData);
                    }

                    vao = 0;
                    RequestNextFrameRendering();
                });
            });
        }

        private void OnAnimationTick(object? sender, EventArgs e)
        {
            if (!isAnimPlaying || AnimTotalFrames <= 0)
            {
                return;
            }

            var snapshot = animClock.Advance();
            ApplyAnimationFrame(snapshot.CurrentFrame, forceUpdate: false);

            if (snapshot.IsCompleted && !snapshot.IsPlaying)
            {
                animTimer?.Stop();
                isAnimPlaying = false;
                AnimationPlaybackStateChanged?.Invoke(false);
            }
        }

        internal void ApplyAnimationFrame(int targetFrame, bool forceUpdate)
        {
            if (materialShaderFrameCount > 0)
            {
                var clampedShaderFrame = Math.Clamp(targetFrame, 0, materialShaderFrameCount - 1);
                if (!forceUpdate && clampedShaderFrame == animCurrentFrame)
                {
                    return;
                }

                animCurrentFrame = clampedShaderFrame;
                AnimationFrameChanged?.Invoke(animCurrentFrame, materialShaderFrameCount);
                return;
            }

            if (animationFrames == null || animParentIndices == null || animationFrames.Length == 0)
            {
                return;
            }

            var clampedFrame = Math.Clamp(targetFrame, 0, animationFrames.Length - 1);
            if (!forceUpdate && clampedFrame == animCurrentFrame)
            {
                return;
            }

            animCurrentFrame = clampedFrame;
            var bonePositions = animationFrames[animCurrentFrame];
            var skeletonVerts = BuildSkeletonVertices(bonePositions, animParentIndices, out int boneLines, out int jointPoints);

            boneLinesVertexCount = boneLines;
            jointPointsVertexCount = jointPoints;

            lock (skeletonLock)
            {
                pendingSkeletonVertices = skeletonVerts;
            }

            var safeFps = animFps > 0f && float.IsFinite(animFps) ? animFps : 30f;
            var frameTime = animCurrentFrame / safeFps;

            if (animatedMeshVertices != null && animCurrentFrame < animatedMeshVertices.Length)
            {
                var frameVerts = animatedMeshVertices[animCurrentFrame];
                Vector3[]? skinnedNormals = null;

                if (animatedMeshNormals != null && animCurrentFrame < animatedMeshNormals.Length)
                {
                    skinnedNormals = animatedMeshNormals[animCurrentFrame];
                }
                else if (normalMode != 1)
                {
                    if (avatarCompositeParts != null
                        && avatarCompositeParts.Count > 0
                        && avatarReferenceBoneMatrices != null
                        && animCurrentFrame < avatarReferenceBoneMatrices.Length)
                    {
                        var bufIdx = dynamicSkinBufferIndex;
                        dynamicSkinBufferIndex ^= 1;
                        var normalsBuf = AcquireDynamicSkinNormalsBuffer(bufIdx, frameVerts.Length);
                        EnsureDynamicCompositeMorphScratch(avatarCompositeParts, needNormals: true);
                        skinnedNormals = SkinCompositeFrameNormals(
                            avatarCompositeParts,
                            frameVerts.Length,
                            avatarReferenceBoneMatrices[animCurrentFrame],
                            normalsBuf,
                            frameTime: frameTime,
                            partMorphPosScratch: dynamicCompositeMorphPosScratch,
                            partMorphNormScratch: dynamicCompositeMorphNormScratch);
                    }
                    else if (avatarReferenceMeshSource != null
                        && avatarReferenceSourceNormals != null
                        && avatarReferenceSourceVertexIndices != null
                        && avatarReferenceBoneMatrices != null
                        && animCurrentFrame < avatarReferenceBoneMatrices.Length)
                    {
                        var bufIdx = dynamicSkinBufferIndex;
                        dynamicSkinBufferIndex ^= 1;
                        var normalsBuf = AcquireDynamicSkinNormalsBuffer(bufIdx, avatarReferenceSourceVertexIndices.Length);
                        bool hasBlendShapes = avatarReferenceBlendShapes != null
                            && (avatarReferenceBlendShapes.HasAnimatedWeights || avatarReferenceBlendShapes.HasBaseWeights);
                        EnsureDynamicSingleMorphScratch(
                            avatarReferenceSourceVertices?.Length ?? avatarReferenceSourceNormals.Length,
                            avatarReferenceSourceNormals.Length,
                            hasBlendShapes,
                            needNormals: true);
                        skinnedNormals = SkinFrameNormals(
                            avatarReferenceMeshSource,
                            avatarReferenceSourceNormals,
                            avatarReferenceSourceVertexIndices,
                            avatarReferenceBoneMatrices[animCurrentFrame],
                            normalsBuf,
                            blendShapes: avatarReferenceBlendShapes,
                            frameTime: frameTime,
                            morphPosScratch: dynamicSingleMorphPosScratch,
                            morphNormScratch: dynamicSingleMorphNormScratch);
                    }
                }

                PublishAnimatedFrameGeometry(frameVerts, skinnedNormals);
            }
            else if (avatarCompositeParts != null
                && avatarCompositeParts.Count > 0
                && avatarReferenceBoneMatrices != null
                && animCurrentFrame < avatarReferenceBoneMatrices.Length)
            {
                int totalVertexCount = 0;
                for (int p = 0; p < avatarCompositeParts.Count; p++)
                {
                    totalVertexCount += avatarCompositeParts[p].VertexCount;
                }

                if (totalVertexCount > 0)
                {
                    var bufIdx = dynamicSkinBufferIndex;
                    dynamicSkinBufferIndex ^= 1;
                    var frameVerts = AcquireDynamicSkinVerticesBuffer(bufIdx, totalVertexCount);
                    bool needSkinnedNormals = normalMode != 1;
                    var skinnedNormals = needSkinnedNormals ? AcquireDynamicSkinNormalsBuffer(bufIdx, totalVertexCount) : null;
                    EnsureDynamicCompositeMorphScratch(avatarCompositeParts, needNormals: needSkinnedNormals);

                    var unusedMin = Vector3.Zero;
                    var unusedMax = Vector3.Zero;
                    SkinCompositeFrame(
                        avatarCompositeParts,
                        avatarReferenceBoneMatrices[animCurrentFrame],
                        frameTime,
                        frameVerts,
                        skinnedNormals,
                        dynamicCompositeMorphPosScratch,
                        needSkinnedNormals ? dynamicCompositeMorphNormScratch : null,
                        ref unusedMin,
                        ref unusedMax,
                        expandBounds: false);

                    PublishAnimatedFrameGeometry(frameVerts, skinnedNormals);
                }
            }
            else if (avatarReferenceMeshSource != null
                && avatarReferenceSourceVertices != null
                && avatarReferenceSourceVertexIndices != null
                && avatarReferenceSourceVertexIndices.Length > 0
                && avatarReferenceBoneMatrices != null
                && avatarReferenceParentIndices != null
                && animCurrentFrame < avatarReferenceBoneMatrices.Length
                && CanAnimateSingleAvatarMesh(
                    avatarReferenceMeshSource,
                    avatarReferenceSourceVertices,
                    avatarReferenceParentIndices,
                    avatarReferenceBlendShapes))
            {
                int vertexCount = avatarReferenceSourceVertexIndices.Length;
                var bufIdx = dynamicSkinBufferIndex;
                var frameVerts = AcquireDynamicSkinVerticesBuffer(bufIdx, vertexCount);
                bool canComputeNormals = normalMode != 1
                    && avatarReferenceSourceNormals != null
                    && avatarReferenceSourceNormals.Length >= avatarReferenceSourceVertices.Length;
                var skinnedNormals = canComputeNormals ? AcquireDynamicSkinNormalsBuffer(bufIdx, vertexCount) : null;
                bool hasBlendShapes = avatarReferenceBlendShapes != null
                    && (avatarReferenceBlendShapes.HasAnimatedWeights || avatarReferenceBlendShapes.HasBaseWeights);
                EnsureDynamicSingleMorphScratch(
                    avatarReferenceSourceVertices.Length,
                    avatarReferenceSourceNormals?.Length ?? 0,
                    hasBlendShapes,
                    needNormals: canComputeNormals);

                var unusedMin = Vector3.Zero;
                var unusedMax = Vector3.Zero;
                if (SkinSingleFrameVerticesAndNormals(
                    avatarReferenceMeshSource,
                    avatarReferenceSourceVertices,
                    canComputeNormals ? avatarReferenceSourceNormals : null,
                    avatarReferenceSourceVertexIndices,
                    avatarReferenceBoneMatrices[animCurrentFrame],
                    avatarReferenceParentIndices,
                    avatarReferenceBlendShapes,
                    frameTime,
                    frameVerts,
                    skinnedNormals,
                    dynamicSingleMorphPosScratch,
                    canComputeNormals ? dynamicSingleMorphNormScratch : null,
                    ref unusedMin,
                    ref unusedMax,
                    expandBounds: false))
                {
                    dynamicSkinBufferIndex ^= 1;
                    PublishAnimatedFrameGeometry(frameVerts, skinnedNormals);
                }
            }

            RequestNextFrameRendering();
            AnimationFrameChanged?.Invoke(animCurrentFrame, animationFrames.Length);
        }

        private void UpdateSkeletonVertices()
        {
            Vector3[]? bones = null;
            int[]? parents = null;

            if (animationFrames != null && animParentIndices != null && animCurrentFrame < animationFrames.Length)
            {
                bones = animationFrames[animCurrentFrame];
                parents = animParentIndices;
            }
            else if (staticBonePositions != null && staticParentIndices != null)
            {
                bones = staticBonePositions;
                parents = staticParentIndices;
            }

            if (bones != null && parents != null)
            {
                var skeletonVerts = BuildSkeletonVertices(bones, parents, out int boneLines, out int jointPoints);
                boneLinesVertexCount = boneLines;
                jointPointsVertexCount = jointPoints;
                lock (skeletonLock)
                {
                    pendingSkeletonVertices = skeletonVerts;
                }
            }
        }

        private static void AddOctahedronBone(List<Vector3> verts, Vector3 b, Vector3 a, float scale)
        {
            Vector3 v = a - b;
            float len = v.Length;
            if (len < 1e-5f)
            {
                return;
            }

            Vector3 temp = Math.Abs(v.X) < Math.Abs(v.Y) ? Vector3.UnitX : Vector3.UnitY;
            Vector3 u1 = Vector3.Normalize(Vector3.Cross(v, temp));
            Vector3 u2 = Vector3.Normalize(Vector3.Cross(v, u1));

            float thickness = Math.Min(len * 0.15f, 0.02f * scale);
            if (thickness < 1e-5f)
            {
                thickness = 1e-5f;
            }

            Vector3 c = b + v * 0.2f;

            Vector3 p1 = c + u1 * thickness;
            Vector3 p2 = c + u2 * thickness;
            Vector3 p3 = c - u1 * thickness;
            Vector3 p4 = c - u2 * thickness;

            verts.Add(b); verts.Add(p1);
            verts.Add(b); verts.Add(p2);
            verts.Add(b); verts.Add(p3);
            verts.Add(b); verts.Add(p4);

            verts.Add(p1); verts.Add(p2);
            verts.Add(p2); verts.Add(p3);
            verts.Add(p3); verts.Add(p4);
            verts.Add(p4); verts.Add(p1);

            verts.Add(p1); verts.Add(a);
            verts.Add(p2); verts.Add(a);
            verts.Add(p3); verts.Add(a);
            verts.Add(p4); verts.Add(a);
        }

        private static void AddOctahedronJoint(List<Vector3> verts, Vector3 p, float scale)
        {
            float r = 0.005f * scale;
            if (r < 1e-5f)
            {
                r = 1e-5f;
            }

            Vector3 px1 = p + Vector3.UnitX * r;
            Vector3 px2 = p - Vector3.UnitX * r;
            Vector3 py1 = p + Vector3.UnitY * r;
            Vector3 py2 = p - Vector3.UnitY * r;
            Vector3 pz1 = p + Vector3.UnitZ * r;
            Vector3 pz2 = p - Vector3.UnitZ * r;

            verts.Add(px1); verts.Add(py1);
            verts.Add(py1); verts.Add(px2);
            verts.Add(px2); verts.Add(py2);
            verts.Add(py2); verts.Add(px1);

            verts.Add(px1); verts.Add(pz1);
            verts.Add(py1); verts.Add(pz1);
            verts.Add(px2); verts.Add(pz1);
            verts.Add(py2); verts.Add(pz1);

            verts.Add(px1); verts.Add(pz2);
            verts.Add(py1); verts.Add(pz2);
            verts.Add(px2); verts.Add(pz2);
            verts.Add(py2); verts.Add(pz2);
        }

        private Vector3[] BuildSkeletonVertices(Vector3[] bonePositions, int[] parentIndices, out int boneLinesCount, out int jointPointsCount)
        {
            return BuildSkeletonVerticesStatic(bonePositions, parentIndices, boneScale, out boneLinesCount, out jointPointsCount);
        }

        private static Vector3[] BuildSkeletonVerticesStatic(Vector3[] bonePositions, int[] parentIndices, float scale, out int boneLinesCount, out int jointPointsCount)
        {
            var skeletonVerts = new List<Vector3>(bonePositions.Length * 48);
            boneLinesCount = 0;
            jointPointsCount = 0;

            for (int i = 0; i < bonePositions.Length; i++)
            {
                int pIdx = parentIndices[i];
                if (pIdx >= 0 && pIdx < bonePositions.Length)
                {
                    var a = bonePositions[i];
                    var b = bonePositions[pIdx];
                    AddOctahedronBone(skeletonVerts, b, a, scale);
                    boneLinesCount += 24;
                }
            }

            for (int i = 0; i < bonePositions.Length; i++)
            {
                AddOctahedronJoint(skeletonVerts, bonePositions[i], scale);
                jointPointsCount += 24;
            }

            return skeletonVerts.ToArray();
        }

        private static string NormalizeBoneName(string name)
        {
            return name.Replace("\\", "/", StringComparison.Ordinal)
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault()
                ?.Replace("_", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .ToLowerInvariant() ?? string.Empty;
        }

        private static int FindBoneIndex(string[]? boneNames, params string[] candidates)
        {
            if (boneNames == null)
            {
                return -1;
            }

            for (int c = 0; c < candidates.Length; c++)
            {
                string candidate = candidates[c].ToLowerInvariant();
                for (int i = 0; i < boneNames.Length; i++)
                {
                    if (NormalizeBoneName(boneNames[i]).Contains(candidate, StringComparison.Ordinal))
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        private static bool TryGetBonePosition(Vector3[] bonePositions, string[]? boneNames, out Vector3 position, params string[] candidates)
        {
            int index = FindBoneIndex(boneNames, candidates);
            if (index >= 0 && index < bonePositions.Length)
            {
                position = bonePositions[index];
                return true;
            }

            position = Vector3.Zero;
            return false;
        }

        private static bool TryNormalize(Vector3 value, out Vector3 normalized)
        {
            if (value.LengthSquared > 1e-8f)
            {
                normalized = Vector3.Normalize(value);
                return true;
            }

            normalized = Vector3.Zero;
            return false;
        }

        private static Matrix4 CreateAvatarInitialViewMatrix(Vector3[] bonePositions, string[]? boneNames)
        {
            if (TryGetBonePosition(bonePositions, boneNames, out var hips, "hips", "pelvis", "bip001pelvis")
                && TryGetBonePosition(bonePositions, boneNames, out var head, "head", "neck")
                && TryNormalize(head - hips, out var up))
            {
                bool hasLeft = TryGetBonePosition(bonePositions, boneNames, out var left, "leftshoulder", "leftupperarm", "leftarm", "lefthand", "lshoulder", "lupperarm");
                bool hasRight = TryGetBonePosition(bonePositions, boneNames, out var right, "rightshoulder", "rightupperarm", "rightarm", "righthand", "rshoulder", "rupperarm");

                if (hasLeft && hasRight && TryNormalize(right - left, out var side))
                {
                    var front = Vector3.Cross(side, up);
                    if (TryNormalize(front, out front))
                    {
                        var view = Matrix4.LookAt(front, Vector3.Zero, up);
                        view.Row3 = new Vector4(0, 0, 0, 1);
                        return view;
                    }
                }

                var fallbackFront = Math.Abs(Vector3.Dot(up, Vector3.UnitZ)) > 0.9f ? Vector3.UnitY : Vector3.UnitZ;
                var fallbackView = Matrix4.LookAt(fallbackFront, Vector3.Zero, up);
                fallbackView.Row3 = new Vector4(0, 0, 0, 1);
                return fallbackView;
            }

            return Matrix4.Identity;
        }
    }
}

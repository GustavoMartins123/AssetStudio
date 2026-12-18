#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

public sealed class UnifiedMeshPartInput
{
    public required Mesh Mesh { get; init; }
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public string Name { get; init; } = string.Empty;
    public string SourceFileName { get; init; } = string.Empty;
    public long GameObjectPathId { get; init; }
    public IReadOnlyList<Scene3DResolvedSurface> SubMeshSurfaces { get; init; } = Array.Empty<Scene3DResolvedSurface>();
    public float[]? InitialBlendShapeWeights { get; init; }
}

public static class UnifiedSingleAssetSceneBuilder
{
    private const float MaterialSphereRadius = 0.85f;
    private const int MaterialSphereStacks = 48;
    private const int MaterialSphereSlices = 48;

    private const string MaterialSphereBaseTextureId = "unified:material:base";
    private const string MaterialSphereNormalTextureId = "unified:material:normal";
    private const string MaterialSphereMaskTextureId = "unified:material:mask";
    private const string MaterialSphereEmissionTextureId = "unified:material:emission";

    public static Scene3DResolvedSurface BuildResolvedSurfaceFromPbr(
        MaterialPbrSurface pbr,
        string materialName,
        string materialSourceFileName = "",
        long materialPathId = 0,
        string materialAssetId = "",
        string baseTexAssetId = "",
        string normalTexAssetId = "",
        string maskTexAssetId = "",
        int maskPackingKind = 0,
        string emissionTexAssetId = "",
        bool preserveAlpha = false)
    {
        ArgumentNullException.ThrowIfNull(pbr);

        string resolvedMaterialName = !string.IsNullOrWhiteSpace(materialName)
            ? materialName
            : (pbr.MaterialName ?? string.Empty);
        string effectiveShaderName = pbr.ShaderName?.Trim() ?? string.Empty;

        bool hasBaseTex = !string.IsNullOrWhiteSpace(baseTexAssetId);
        bool hasNormalTex = !string.IsNullOrWhiteSpace(normalTexAssetId);
        bool hasMaskTex = !string.IsNullOrWhiteSpace(maskTexAssetId);
        bool hasEmissionTex = !string.IsNullOrWhiteSpace(emissionTexAssetId);

        int resolvedMaskPackingKind = 0;
        if (hasMaskTex)
        {
            resolvedMaskPackingKind = maskPackingKind > 0
                ? maskPackingKind
                : Scene3DSceneBuilder.MapMaskPackingKind(
                    pbr.MaskPacking,
                    pbr.MetallicRoughnessOrMaskSlot?.PropertyName ?? pbr.OcclusionSlot?.PropertyName);
            if (resolvedMaskPackingKind == 0)
            {
                resolvedMaskPackingKind = pbr.OcclusionSlot != null && pbr.MetallicRoughnessOrMaskSlot == null
                    ? 4
                    : (pbr.Workflow == MaterialPbrWorkflow.HdrpMaskMap || MaterialPbrApproximationResolver.IsHdrpSubFamily(pbr.SubFamily) ? 2 : 1);
            }
        }

        var baseColor = new System.Numerics.Vector4(
            Clamp01OrFallback(pbr.BaseColor.X, 1f),
            Clamp01OrFallback(pbr.BaseColor.Y, 1f),
            Clamp01OrFallback(pbr.BaseColor.Z, 1f),
            Clamp01OrFallback(pbr.BaseColor.W, 1f));
        if (hasBaseTex && baseColor.X < 0.01f && baseColor.Y < 0.01f && baseColor.Z < 0.01f)
        {
            baseColor = new System.Numerics.Vector4(1f, 1f, 1f, Math.Clamp(baseColor.W, 0.2f, 1f));
        }

        var uvScaleOffset = SanitizeUvScaleOffset(
            pbr.BaseColorScale.X,
            pbr.BaseColorScale.Y,
            pbr.BaseColorOffset.X,
            pbr.BaseColorOffset.Y);

        float metallic;
        float roughness;
        if (!hasMaskTex && pbr.MetallicRoughnessOrMaskSlot != null)
        {
            Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(pbr, out metallic, out roughness);
        }
        else
        {
            metallic = Clamp01OrFallback(pbr.Metallic, 0f);
            float minRoughness = ShaderConversionClassifier.IsHdrpShader(effectiveShaderName) ? 0f : 0.04f;
            roughness = float.IsFinite(pbr.Roughness) ? Math.Clamp(pbr.Roughness, minRoughness, 1f) : 0.65f;
        }

        var alphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(pbr, resolvedMaterialName, effectiveShaderName);
        bool isUnlit = pbr.IsUnlit || pbr.Workflow == MaterialPbrWorkflow.Unlit;
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(pbr, resolvedMaterialName, effectiveShaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(pbr, alphaMode, resolvedMaterialName, effectiveShaderName);

        bool hasSecondaryMaps = hasNormalTex || hasMaskTex || hasEmissionTex;
        bool hasMaterialOrShaderIdentity = !string.IsNullOrWhiteSpace(effectiveShaderName)
            || (!string.IsNullOrWhiteSpace(resolvedMaterialName) && pbr.CanRenderVisualPreview);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit: isUnlit,
            isToon: isToon,
            hasDiffuseTexture: hasBaseTex,
            hasSecondaryPbrMaps: hasSecondaryMaps,
            hasMaterialOrShaderIdentity: hasMaterialOrShaderIdentity);

        var emissionColor = new System.Numerics.Vector3(
            SanitizeNonNegative(pbr.EmissionColor.X),
            SanitizeNonNegative(pbr.EmissionColor.Y),
            SanitizeNonNegative(pbr.EmissionColor.Z));
        if (hasEmissionTex && emissionColor.LengthSquared() <= 1e-6f)
        {
            emissionColor = System.Numerics.Vector3.One;
        }

        float normalScale = float.IsFinite(pbr.NormalScale) ? Math.Clamp(pbr.NormalScale, 0f, 4f) : 1f;
        float alphaCutoff = Clamp01OrFallback(pbr.AlphaCutoff, 0.5f);
        bool effectivePreserveAlpha = preserveAlpha || alphaMode != MaterialPbrAlphaMode.Opaque;

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: hasBaseTex ? baseTexAssetId : string.Empty,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: effectivePreserveAlpha,
            MaterialName: resolvedMaterialName,
            DirectTexture: null,
            Metallic: metallic,
            Roughness: roughness,
            AlphaCutoff: alphaCutoff,
            AlphaMode: (int)alphaMode,
            IsUnlit: isUnlit,
            EmissionColor: emissionColor,
            NormalTextureAssetId: hasNormalTex ? normalTexAssetId : string.Empty,
            NormalScale: normalScale,
            MaskTextureAssetId: hasMaskTex ? maskTexAssetId : string.Empty,
            MaskPackingKind: resolvedMaskPackingKind,
            EmissionTextureAssetId: hasEmissionTex ? emissionTexAssetId : string.Empty,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: effectiveShaderName,
            MaterialAssetId: materialAssetId ?? string.Empty,
            MaterialSourceFileName: materialSourceFileName ?? string.Empty,
            MaterialPathId: materialPathId,
            HdrpLit: pbr.HdrpLit);
    }

    public static Scene3DPreviewSnapshot BuildMaterialSphereSnapshot(
        MaterialPbrSurface surface,
        string materialSourceFileName = "",
        long materialPathId = 0,
        bool hasBaseColorTexture = false,
        bool hasNormalTexture = false,
        bool hasMaskTexture = false,
        bool hasEmissionTexture = false,
        bool baseColorHasAlpha = false,
        string materialAssetId = "",
        Scene3DHdrpDiffusionProfile? diffusionProfile = null)
    {
        ArgumentNullException.ThrowIfNull(surface);

        string materialName = !string.IsNullOrWhiteSpace(surface.MaterialName)
            ? surface.MaterialName
            : "Material";

        var resolved = BuildResolvedSurfaceFromPbr(
            pbr: surface,
            materialName: materialName,
            materialSourceFileName: materialSourceFileName,
            materialPathId: materialPathId,
            materialAssetId: materialAssetId,
            baseTexAssetId: hasBaseColorTexture ? MaterialSphereBaseTextureId : string.Empty,
            normalTexAssetId: hasNormalTexture ? MaterialSphereNormalTextureId : string.Empty,
            maskTexAssetId: hasMaskTexture ? MaterialSphereMaskTextureId : string.Empty,
            emissionTexAssetId: hasEmissionTexture ? MaterialSphereEmissionTextureId : string.Empty,
            preserveAlpha: baseColorHasAlpha);

        var uniqueTextures = new List<Scene3DTextureRef>(4);
        int baseTexIdx = -1;
        int normalTexIdx = -1;
        int maskTexIdx = -1;
        int emissionTexIdx = -1;

        if (hasBaseColorTexture)
        {
            baseTexIdx = uniqueTextures.Count;
            uniqueTextures.Add(new Scene3DTextureRef(baseTexIdx, MaterialSphereBaseTextureId, resolved.PreserveAlpha));
        }
        if (hasNormalTexture)
        {
            normalTexIdx = uniqueTextures.Count;
            uniqueTextures.Add(new Scene3DTextureRef(normalTexIdx, MaterialSphereNormalTextureId, PreserveAlpha: true));
        }
        if (hasMaskTexture)
        {
            maskTexIdx = uniqueTextures.Count;
            uniqueTextures.Add(new Scene3DTextureRef(maskTexIdx, MaterialSphereMaskTextureId, PreserveAlpha: true));
        }
        if (hasEmissionTexture)
        {
            emissionTexIdx = uniqueTextures.Count;
            uniqueTextures.Add(new Scene3DTextureRef(emissionTexIdx, MaterialSphereEmissionTextureId, PreserveAlpha: false));
        }

        var hdrpLit = resolved.HdrpLit?.ResolveMaps(map =>
        {
            int index = uniqueTextures.Count;
            uniqueTextures.Add(new Scene3DTextureRef(index, "unified:material:" + map.Property, PreserveAlpha: true));
            return map with { TextureIndex = index };
        });
        var spherePayload = BuildRightHandedUvSpherePayload(MaterialSphereRadius, MaterialSphereStacks, MaterialSphereSlices);
        var boundsMin = new System.Numerics.Vector3(-MaterialSphereRadius, -MaterialSphereRadius, -MaterialSphereRadius);
        var boundsMax = new System.Numerics.Vector3(MaterialSphereRadius, MaterialSphereRadius, MaterialSphereRadius);

        var uniqueMesh = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = materialName,
            PreparedGeometry = spherePayload,
            LocalMin = boundsMin,
            LocalMax = boundsMax
        };

        var renderItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            TextureIndex = baseTexIdx,
            NormalTextureIndex = normalTexIdx,
            NormalScale = resolved.NormalScale,
            MaskTextureIndex = maskTexIdx,
            MaskPackingKind = maskTexIdx >= 0 ? resolved.MaskPackingKind : 0,
            HdrpLit = hdrpLit,
            EmissionTextureIndex = emissionTexIdx,
            Name = materialName,
            HierarchyPath = materialName,
            Layer = 0,
            LayerName = "Default",
            IsActive = true,
            IsCollider = false,
            PreserveAlpha = resolved.PreserveAlpha,
            Metallic = resolved.Metallic,
            Roughness = resolved.Roughness,
            AlphaCutoff = resolved.AlphaCutoff,
            AlphaMode = resolved.AlphaMode,
            IsUnlit = resolved.IsUnlit,
            IsDoubleSided = resolved.IsDoubleSided,
            IsToon = resolved.IsToon,
            ShadingMode = resolved.ShadingMode,
            EmissionColor = resolved.EmissionColor,
            MaterialName = resolved.MaterialName,
            ShaderName = resolved.ShaderName,
            MaterialSourceFileName = resolved.MaterialSourceFileName,
            MaterialAssetId = resolved.MaterialAssetId,
            MaterialPathId = resolved.MaterialPathId,
            WorldMatrix = Matrix4x4.Identity,
            WorldMin = boundsMin,
            WorldMax = boundsMax,
            Tint = resolved.BaseColor,
            UvScaleOffset = resolved.UvScaleOffset,
            SourceFileName = materialSourceFileName ?? string.Empty
        };

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = materialName,
            Environment = diffusionProfile is { } profile ? new Scene3DEnvironmentInfo
            {
                // The isolated material camera uses Unity's default low SSS quality.
                HdrpSettings = new(false, false, 0, HdrpGeneration: 17, SubsurfaceSampleBudget: 20),
                HdrpVolumes = new Scene3DHdrpVolumeStack(null, [], DiffusionProfiles: [profile])
            } : null,
            UniqueMeshes = [uniqueMesh],
            UniqueTextures = uniqueTextures,
            Items = [renderItem],
            Layers = [new SceneLayerSummary(0, "Default", 1)],
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
            FocusBoundsMin = boundsMin,
            FocusBoundsMax = boundsMax,
            RendererItemCount = 1
        };
    }

    public static Scene3DPreviewSnapshot BuildMeshOrGroupSnapshot(
        IReadOnlyList<UnifiedMeshPartInput> parts,
        string title)
    {
        ArgumentNullException.ThrowIfNull(parts);

        var uniqueMeshes = new List<Scene3DUniqueMesh>(Math.Max(4, parts.Count));
        var uniqueMeshKeyToIndex = new Dictionary<(Mesh Mesh, int FirstSub, int SubCount), int>();
        var uniqueTextures = new List<Scene3DTextureRef>(16);
        var textureKeyToIndex = new Dictionary<(string AssetId, bool PreserveAlpha), int>();
        Dictionary<int, Texture2D>? directTextures = null;
        var items = new List<Scene3DRenderItem>(Math.Max(4, parts.Count));

        var sceneMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var sceneMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool hasBounds = false;
        int secondaryTextureCount = 0;

        int InternTexture(string? assetUniqueId, bool preserveAlpha, Texture2D? directTex, bool isSecondary = false)
        {
            if (string.IsNullOrWhiteSpace(assetUniqueId))
            {
                return -1;
            }

            var key = (assetUniqueId!, preserveAlpha);
            if (!textureKeyToIndex.TryGetValue(key, out int texIdx))
            {
                if (isSecondary && secondaryTextureCount >= Scene3DSceneBuilder.MaxSecondarySceneTextures)
                {
                    return -1;
                }

                texIdx = uniqueTextures.Count;
                uniqueTextures.Add(new Scene3DTextureRef(texIdx, assetUniqueId!, preserveAlpha));
                textureKeyToIndex[key] = texIdx;
                if (isSecondary)
                {
                    secondaryTextureCount++;
                }
            }

            if (directTex != null)
            {
                directTextures ??= new Dictionary<int, Texture2D>();
                directTextures.TryAdd(texIdx, directTex);
            }

            return texIdx;
        }

        var defaultSurface = new Scene3DResolvedSurface(
            BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
            TextureAssetId: string.Empty,
            UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
            PreserveAlpha: false,
            MaterialName: string.Empty,
            ShadingMode: Scene3DShadingMode.BasicFallback);

        for (int p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            if (part?.Mesh == null)
            {
                continue;
            }

            var mesh = part.Mesh;
            mesh.EnsureProcessed();
            int subCount = Math.Max(1, mesh.m_SubMeshes?.Length ?? 0);
            string meshSourceFile = mesh.assetsFile?.fileName ?? part.SourceFileName ?? string.Empty;
            string partName = !string.IsNullOrWhiteSpace(part.Name)
                ? part.Name
                : (!string.IsNullOrWhiteSpace(mesh.m_Name) ? mesh.m_Name : $"Mesh_{p}");

            for (int s = 0; s < subCount; s++)
            {
                int firstSub = subCount > 1 ? s : 0;
                int sliceCount = subCount > 1 ? 1 : 0;
                var meshKey = (mesh, firstSub, sliceCount);

                if (!uniqueMeshKeyToIndex.TryGetValue(meshKey, out int uniqueMeshIdx))
                {
                    var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, firstSub, sliceCount);
                    if (!payload.IsValid)
                    {
                        continue;
                    }

                    ComputeBoundsFromInterleavedVertices(payload.InterleavedPosNormUv, out var localMin, out var localMax);
                    uniqueMeshIdx = uniqueMeshes.Count;
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = uniqueMeshIdx,
                        Name = subCount > 1 ? $"{partName} [SubMesh {s}]" : partName,
                        PreparedGeometry = payload,
                        MeshSourceFileName = meshSourceFile,
                        MeshOriginalPath = mesh.assetsFile?.originalPath,
                        MeshPathId = mesh.m_PathID,
                        FirstSubMesh = firstSub,
                        SubMeshCount = sliceCount,
                        LocalMin = localMin,
                        LocalMax = localMax
                    });
                    uniqueMeshKeyToIndex[meshKey] = uniqueMeshIdx;
                }

                var uMesh = uniqueMeshes[uniqueMeshIdx];
                Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, part.WorldMatrix, out var wMin, out var wMax);

                Scene3DResolvedSurface surface = defaultSurface;
                if (part.SubMeshSurfaces is { Count: > 0 } surfaces)
                {
                    int surfIdx = Math.Clamp(s, 0, surfaces.Count - 1);
                    if (surfaces[surfIdx] != null)
                    {
                        surface = surfaces[surfIdx];
                    }
                }

                int texIdx = InternTexture(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture, isSecondary: false);
                int normalTexIdx = InternTexture(surface.NormalTextureAssetId, preserveAlpha: true, surface.DirectNormalTexture, isSecondary: true);
                int maskTexIdx = InternTexture(surface.MaskTextureAssetId, preserveAlpha: true, surface.DirectMaskTexture, isSecondary: true);
                int emissionTexIdx = InternTexture(surface.EmissionTextureAssetId, preserveAlpha: false, surface.DirectEmissionTexture, isSecondary: true);

                var tint = surface.BaseColor;
                if (texIdx >= 0 && tint.X < 0.08f && tint.Y < 0.08f && tint.Z < 0.08f)
                {
                    tint = new System.Numerics.Vector4(1f, 1f, 1f, tint.W);
                }

                var shadingMode = surface.IsUnlit
                    ? Scene3DShadingMode.Unlit
                    : (surface.IsToon ? Scene3DShadingMode.ToonApproximation : surface.ShadingMode);

                string itemName = subCount > 1 ? $"{partName} [{s}]" : partName;
                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    MeshIndex = uniqueMeshIdx,
                    TextureIndex = texIdx,
                    NormalTextureIndex = normalTexIdx,
                    NormalScale = float.IsFinite(surface.NormalScale) ? Math.Clamp(surface.NormalScale, 0f, 4f) : 1f,
                    MaskTextureIndex = maskTexIdx,
                    MaskPackingKind = maskTexIdx >= 0 ? surface.MaskPackingKind : 0,
                    HdrpLit = surface.HdrpLit?.ResolveMaps(map => map with
                    {
                        TextureIndex = InternTexture(map.AssetId, true, map.Texture, isSecondary: true),
                        Texture = null
                    }),
                    EmissionTextureIndex = emissionTexIdx,
                    Name = itemName,
                    HierarchyPath = itemName,
                    Layer = 0,
                    LayerName = "Default",
                    IsActive = true,
                    IsCollider = false,
                    PreserveAlpha = surface.PreserveAlpha,
                    Metallic = surface.Metallic,
                    Roughness = surface.Roughness,
                    AlphaCutoff = surface.AlphaCutoff,
                    AlphaMode = surface.AlphaMode,
                    IsUnlit = surface.IsUnlit,
                    IsDoubleSided = surface.IsDoubleSided,
                    IsToon = surface.IsToon,
                    ShadingMode = shadingMode,
                    EmissionColor = surface.EmissionColor,
                    MaterialName = surface.MaterialName ?? string.Empty,
                    ShaderName = surface.ShaderName ?? string.Empty,
                    MaterialSourceFileName = surface.MaterialSourceFileName ?? string.Empty,
                    MaterialAssetId = surface.MaterialAssetId,
                    MaterialPathId = surface.MaterialPathId,
                    MeshSourceFileName = uMesh.MeshSourceFileName,
                    MeshPathId = uMesh.MeshPathId,
                    WorldMatrix = part.WorldMatrix,
                    WorldMin = wMin,
                    WorldMax = wMax,
                    Tint = tint,
                    UvScaleOffset = surface.UvScaleOffset,
                    GameObjectPathId = part.GameObjectPathId,
                    SourceFileName = part.SourceFileName ?? string.Empty
                });

                Scene3DSceneBuilder.ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
            }
        }

        if (!hasBounds)
        {
            sceneMin = new System.Numerics.Vector3(-1f, -1f, -1f);
            sceneMax = new System.Numerics.Vector3(1f, 1f, 1f);
        }

        var layers = items.Count > 0
            ? new SceneLayerSummary[] { new(0, "Default", items.Count) }
            : Array.Empty<SceneLayerSummary>();

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(title) ? "3D Preview" : title,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = directTextures,
            Items = items,
            Layers = layers,
            BoundsMin = sceneMin,
            BoundsMax = sceneMax,
            FocusBoundsMin = sceneMin,
            FocusBoundsMax = sceneMax,
            RendererItemCount = items.Count
        };
    }

    public static Scene3DPreviewSnapshot BuildFromReplacementSpec(
        MeshReplacementSpec spec,
        string title,
        IReadOnlyList<Scene3DResolvedSurface>? subMeshSurfaces = null)
    {
        ArgumentNullException.ThrowIfNull(spec);

        int vertexCount = Math.Max(0, spec.VertexCount);
        int posCount = spec.Positions != null ? spec.Positions.Length / 3 : 0;
        vertexCount = Math.Min(vertexCount, posCount);

        var verts = new float[vertexCount * Scene3DMeshGeometryBuilder.VertexFloatStride];
        bool hasNormals = spec.Normals != null && spec.Normals.Length >= vertexCount * 3;
        bool hasUv0 = spec.UV0 != null && spec.UV0.Length >= vertexCount * 2;

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryBuilder.VertexFloatStride;
            int p = v * 3;
            // Convert Unity left-handed geometry back to right-handed OpenGL preview space (-X, Y, Z)
            verts[o + 0] = -spec.Positions![p + 0];
            verts[o + 1] = spec.Positions[p + 1];
            verts[o + 2] = spec.Positions[p + 2];

            if (hasNormals)
            {
                float nx = -spec.Normals![p + 0];
                float ny = spec.Normals[p + 1];
                float nz = spec.Normals[p + 2];
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 1e-6f)
                {
                    verts[o + 3] = nx / len;
                    verts[o + 4] = ny / len;
                    verts[o + 5] = nz / len;
                }
                else
                {
                    verts[o + 3] = 0f;
                    verts[o + 4] = 1f;
                    verts[o + 5] = 0f;
                }
            }
            else
            {
                verts[o + 3] = 0f;
                verts[o + 4] = 1f;
                verts[o + 5] = 0f;
            }

            if (hasUv0)
            {
                int u = v * 2;
                verts[o + 6] = spec.UV0![u + 0];
                verts[o + 7] = 1f - spec.UV0[u + 1];
            }
        }

        // Compute flat/smooth fallback normals if the replacement glTF omitted NORMAL
        if (!hasNormals && spec.Indices != null && spec.Indices.Length >= 3)
        {
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * Scene3DMeshGeometryBuilder.VertexFloatStride;
                verts[o + 3] = 0f;
                verts[o + 4] = 0f;
                verts[o + 5] = 0f;
            }

            for (int i = 0; i + 2 < spec.Indices.Length; i += 3)
            {
                int i0 = (int)spec.Indices[i];
                int i1 = (int)spec.Indices[i + 2]; // flipped winding for RH
                int i2 = (int)spec.Indices[i + 1];
                if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                {
                    continue;
                }

                int o0 = i0 * Scene3DMeshGeometryBuilder.VertexFloatStride;
                int o1 = i1 * Scene3DMeshGeometryBuilder.VertexFloatStride;
                int o2 = i2 * Scene3DMeshGeometryBuilder.VertexFloatStride;

                var p0 = new System.Numerics.Vector3(verts[o0], verts[o0 + 1], verts[o0 + 2]);
                var p1 = new System.Numerics.Vector3(verts[o1], verts[o1 + 1], verts[o1 + 2]);
                var p2 = new System.Numerics.Vector3(verts[o2], verts[o2 + 1], verts[o2 + 2]);
                var n = System.Numerics.Vector3.Cross(p1 - p0, p2 - p0);
                if (n.LengthSquared() > 1e-12f)
                {
                    n = System.Numerics.Vector3.Normalize(n);
                    verts[o0 + 3] += n.X; verts[o0 + 4] += n.Y; verts[o0 + 5] += n.Z;
                    verts[o1 + 3] += n.X; verts[o1 + 4] += n.Y; verts[o1 + 5] += n.Z;
                    verts[o2 + 3] += n.X; verts[o2 + 4] += n.Y; verts[o2 + 5] += n.Z;
                }
            }

            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * Scene3DMeshGeometryBuilder.VertexFloatStride;
                var n = new System.Numerics.Vector3(verts[o + 3], verts[o + 4], verts[o + 5]);
                if (n.LengthSquared() > 1e-12f)
                {
                    n = System.Numerics.Vector3.Normalize(n);
                    verts[o + 3] = n.X; verts[o + 4] = n.Y; verts[o + 5] = n.Z;
                }
                else
                {
                    verts[o + 3] = 0f; verts[o + 4] = 1f; verts[o + 5] = 0f;
                }
            }
        }

        ComputeBoundsFromInterleavedVertices(verts, out var localMin, out var localMax);

        var subMeshes = spec.SubMeshes is { Length: > 0 }
            ? spec.SubMeshes
            : new[]
            {
                new SubMeshReplacementSpec(0, (uint)(spec.Indices?.Length ?? 0), 0, (uint)vertexCount, spec.LocalAabbCenter, spec.LocalAabbExtent)
            };

        var uniqueMeshes = new List<Scene3DUniqueMesh>(subMeshes.Length);
        var uniqueTextures = new List<Scene3DTextureRef>(8);
        var textureKeyToIndex = new Dictionary<(string AssetId, bool PreserveAlpha), int>();
        Dictionary<int, Texture2D>? directTextures = null;
        var items = new List<Scene3DRenderItem>(subMeshes.Length);

        int InternTex(string? assetId, bool preserveAlpha, Texture2D? directTex)
        {
            if (string.IsNullOrWhiteSpace(assetId))
            {
                return -1;
            }
            var key = (assetId!, preserveAlpha);
            if (!textureKeyToIndex.TryGetValue(key, out int idx))
            {
                idx = uniqueTextures.Count;
                uniqueTextures.Add(new Scene3DTextureRef(idx, assetId!, preserveAlpha));
                textureKeyToIndex[key] = idx;
            }
            if (directTex != null)
            {
                directTextures ??= new Dictionary<int, Texture2D>();
                directTextures.TryAdd(idx, directTex);
            }
            return idx;
        }

        var defaultSurface = new Scene3DResolvedSurface(
            BaseColor: new System.Numerics.Vector4(0.76f, 0.86f, 0.96f, 1.0f),
            TextureAssetId: string.Empty,
            UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
            PreserveAlpha: false,
            MaterialName: "Replacement Mesh",
            ShadingMode: Scene3DShadingMode.PbrApproximation);

        string safeTitle = string.IsNullOrWhiteSpace(title) ? "Replacement Mesh" : title;
        uint[] rawIndices = spec.Indices ?? Array.Empty<uint>();

        for (int s = 0; s < subMeshes.Length; s++)
        {
            var sm = subMeshes[s];
            int first = (int)Math.Min(sm.FirstIndex, (uint)rawIndices.Length);
            int count = (int)Math.Min(sm.IndexCount, (uint)(rawIndices.Length - first));
            int triCount = count / 3;
            if (triCount <= 0)
            {
                continue;
            }

            var subIndices = new int[triCount * 3];
            int outIdx = 0;
            for (int t = 0; t < triCount; t++)
            {
                int baseOff = first + t * 3;
                int a = (int)rawIndices[baseOff];
                int b = (int)rawIndices[baseOff + 2]; // reverse winding for RH X-flip
                int c = (int)rawIndices[baseOff + 1];
                if ((uint)a < (uint)vertexCount && (uint)b < (uint)vertexCount && (uint)c < (uint)vertexCount)
                {
                    subIndices[outIdx++] = a;
                    subIndices[outIdx++] = b;
                    subIndices[outIdx++] = c;
                }
            }

            if (outIdx == 0)
            {
                continue;
            }
            if (outIdx < subIndices.Length)
            {
                Array.Resize(ref subIndices, outIdx);
            }

            int meshIdx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = meshIdx,
                Name = subMeshes.Length > 1 ? $"{safeTitle} [SubMesh {s}]" : safeTitle,
                PreparedGeometry = new Scene3DMeshGeometryPayload
                {
                    InterleavedPosNormUv = verts,
                    Indices = subIndices
                },
                LocalMin = localMin,
                LocalMax = localMax
            });

            var surface = defaultSurface;
            if (subMeshSurfaces is { Count: > 0 })
            {
                var candidate = subMeshSurfaces[Math.Clamp(s, 0, subMeshSurfaces.Count - 1)];
                if (candidate != null)
                {
                    surface = candidate;
                }
            }

            int texIdx = InternTex(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture);
            int normalTexIdx = InternTex(surface.NormalTextureAssetId, true, surface.DirectNormalTexture);
            int maskTexIdx = InternTex(surface.MaskTextureAssetId, true, surface.DirectMaskTexture);
            int emissionTexIdx = InternTex(surface.EmissionTextureAssetId, false, surface.DirectEmissionTexture);

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = meshIdx,
                TextureIndex = texIdx,
                NormalTextureIndex = normalTexIdx,
                NormalScale = surface.NormalScale,
                MaskTextureIndex = maskTexIdx,
                MaskPackingKind = maskTexIdx >= 0 ? surface.MaskPackingKind : 0,
                HdrpLit = surface.HdrpLit?.ResolveMaps(map => map with
                {
                    TextureIndex = InternTex(map.AssetId, true, map.Texture),
                    Texture = null
                }),
                EmissionTextureIndex = emissionTexIdx,
                Name = subMeshes.Length > 1 ? $"{safeTitle} [{s}]" : safeTitle,
                HierarchyPath = safeTitle,
                Layer = 0,
                LayerName = "Default",
                IsActive = true,
                IsCollider = false,
                PreserveAlpha = surface.PreserveAlpha,
                Metallic = surface.Metallic,
                Roughness = surface.Roughness,
                AlphaCutoff = surface.AlphaCutoff,
                AlphaMode = surface.AlphaMode,
                IsUnlit = surface.IsUnlit,
                IsDoubleSided = surface.IsDoubleSided,
                IsToon = surface.IsToon,
                ShadingMode = surface.ShadingMode,
                EmissionColor = surface.EmissionColor,
                MaterialName = surface.MaterialName,
                ShaderName = surface.ShaderName,
                MaterialSourceFileName = surface.MaterialSourceFileName,
                MaterialAssetId = surface.MaterialAssetId,
                MaterialPathId = surface.MaterialPathId,
                WorldMatrix = Matrix4x4.Identity,
                WorldMin = localMin,
                WorldMax = localMax,
                Tint = surface.BaseColor,
                UvScaleOffset = surface.UvScaleOffset
            });
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = safeTitle,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = directTextures,
            Items = items,
            Layers = items.Count > 0 ? new SceneLayerSummary[] { new(0, "Default", items.Count) } : Array.Empty<SceneLayerSummary>(),
            BoundsMin = localMin,
            BoundsMax = localMax,
            FocusBoundsMin = localMin,
            FocusBoundsMax = localMax,
            RendererItemCount = items.Count
        };
    }

    public static Matrix4x4 ConvertUnityTransformArrayToRightHanded(float[]? m16)
    {
        if (m16 == null || m16.Length != 16)
        {
            return Matrix4x4.Identity;
        }

        for (int i = 0; i < 16; i++)
        {
            if (!float.IsFinite(m16[i]))
            {
                return Matrix4x4.Identity;
            }
        }

        // ModelGroupTransforms stores Unity column-vector row-major entries (translation at [3, 7, 11]),
        // matching MeshPreviewControl.MeshProcessing.TransformPoint. Transpose into row-vector Matrix4x4
        // and conjugate by X-reflection diag(-1, 1, 1, 1) to match Scene3DSceneBuilder right-handed space.
        var leftHanded = new Matrix4x4(
            m16[0], m16[4], m16[8], m16[12],
            m16[1], m16[5], m16[9], m16[13],
            m16[2], m16[6], m16[10], m16[14],
            m16[3], m16[7], m16[11], m16[15]);

        return Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(leftHanded);
    }

    private static Scene3DMeshGeometryPayload BuildRightHandedUvSpherePayload(float radius, int stacks, int slices)
    {
        int stride = slices + 1;
        int vertexCount = (stacks + 1) * stride;
        var verts = new float[vertexCount * Scene3DMeshGeometryBuilder.VertexFloatStride];
        var indices = new int[stacks * slices * 6];

        for (int stack = 0; stack <= stacks; stack++)
        {
            float vFrac = (float)stack / stacks;
            float theta = vFrac * MathF.PI;
            float sinTheta = MathF.Sin(theta);
            float cosTheta = MathF.Cos(theta);
            float uvV = 1f - vFrac;

            for (int slice = 0; slice <= slices; slice++)
            {
                float uFrac = (float)slice / slices;
                float phi = uFrac * MathF.Tau;
                float nx = sinTheta * MathF.Sin(phi);
                float ny = cosTheta;
                float nz = sinTheta * MathF.Cos(phi);

                int offset = (stack * stride + slice) * Scene3DMeshGeometryBuilder.VertexFloatStride;
                verts[offset + 0] = nx * radius;
                verts[offset + 1] = ny * radius;
                verts[offset + 2] = nz * radius;
                verts[offset + 3] = nx;
                verts[offset + 4] = ny;
                verts[offset + 5] = nz;
                verts[offset + 6] = uFrac;
                verts[offset + 7] = uvV;
            }
        }

        int written = 0;
        for (int stack = 0; stack < stacks; stack++)
        {
            for (int slice = 0; slice < slices; slice++)
            {
                int top = stack * stride + slice;
                int bottom = top + stride;

                // Outward-facing counter-clockwise winding in right-handed OpenGL space
                indices[written++] = top;
                indices[written++] = bottom;
                indices[written++] = bottom + 1;

                indices[written++] = top;
                indices[written++] = bottom + 1;
                indices[written++] = top + 1;
            }
        }

        var occluder = Scene3DOccluderMesh.FromInterleavedPosNormUv(
            verts,
            indices,
            Scene3DMeshGeometryBuilder.VertexFloatStride);

        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = verts,
            Indices = indices,
            OccluderMesh = occluder.IsValid ? occluder : null
        };
    }

    private static void ComputeBoundsFromInterleavedVertices(
        float[] interleaved,
        out System.Numerics.Vector3 min,
        out System.Numerics.Vector3 max)
    {
        min = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        max = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

        int count = interleaved.Length / Scene3DMeshGeometryBuilder.VertexFloatStride;
        for (int i = 0; i < count; i++)
        {
            int o = i * Scene3DMeshGeometryBuilder.VertexFloatStride;
            float x = interleaved[o + 0];
            float y = interleaved[o + 1];
            float z = interleaved[o + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            {
                continue;
            }

            if (x < min.X) min.X = x;
            if (y < min.Y) min.Y = y;
            if (z < min.Z) min.Z = z;
            if (x > max.X) max.X = x;
            if (y > max.Y) max.Y = y;
            if (z > max.Z) max.Z = z;
        }

        if (float.IsInfinity(min.X))
        {
            min = System.Numerics.Vector3.Zero;
            max = System.Numerics.Vector3.Zero;
        }
    }

    private static System.Numerics.Vector4 SanitizeUvScaleOffset(float sx, float sy, float ox, float oy)
    {
        float safeSx = float.IsFinite(sx) && MathF.Abs(sx) > 1e-5f ? sx : 1f;
        float safeSy = float.IsFinite(sy) && MathF.Abs(sy) > 1e-5f ? sy : 1f;
        float safeOx = float.IsFinite(ox) ? ox : 0f;
        float safeOy = float.IsFinite(oy) ? oy : 0f;
        return new System.Numerics.Vector4(safeSx, safeSy, safeOx, safeOy);
    }

    private static float Clamp01OrFallback(float value, float fallback)
        => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : fallback;

    private static float SanitizeNonNegative(float value)
        => float.IsFinite(value) ? Math.Max(0f, value) : 0f;
}

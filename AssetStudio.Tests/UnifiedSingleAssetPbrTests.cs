#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnifiedSingleAssetPbrTests
{
    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.version = new[] { 2022, 3, 56, 1 };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Mesh CreateTwoSubMeshCube(SerializedFile sf, long pathId, string name)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = name;
        typeof(Mesh)
            .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(mesh, true);
        mesh.m_VertexCount = 8;
        mesh.m_Vertices =
        [
            -1f, -1f, -1f,  1f, -1f, -1f,  1f,  1f, -1f, -1f,  1f, -1f,
            -1f, -1f,  1f,  1f, -1f,  1f,  1f,  1f,  1f, -1f,  1f,  1f
        ];
        mesh.m_Normals =
        [
            0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f,
            0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f
        ];
        mesh.m_UV0 =
        [
            0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f,
            0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f
        ];
        mesh.m_Indices =
        [
            // SubMesh 0: front & back faces (12 indices)
            0, 1, 2, 0, 2, 3,
            4, 6, 5, 4, 7, 6,
            // SubMesh 1: bottom & top faces (12 indices)
            0, 4, 5, 0, 5, 1,
            2, 6, 7, 2, 7, 3
        ];
        mesh.m_SubMeshes =
        [
            new SubMesh
            {
                firstByte = 0,
                indexCount = 12,
                topology = GfxPrimitiveType.Triangles
            },
            new SubMesh
            {
                firstByte = 12 * sizeof(uint),
                indexCount = 12,
                topology = GfxPrimitiveType.Triangles
            }
        ];
        sf.AddObject(mesh);
        return mesh;
    }

    [Fact]
    public void BuildMaterialSphereSnapshot_GeneratesValidRightHandedSphereMapsAllChannelsAndMatchesLiveOverride()
    {
        var surface = new MaterialPbrSurface
        {
            MaterialName = "HeroArmorMat",
            ShaderName = "HDRP/Lit",
            Workflow = MaterialPbrWorkflow.HdrpMaskMap,
            MaskPacking = MaskMapPackingKind.HdrpMaskMapRgba,
            AlphaMode = MaterialPbrAlphaMode.Mask,
            AlphaCutoff = 0.42f,
            IsDoubleSided = true,
            BaseColor = new System.Numerics.Vector4(0.85f, 0.72f, 0.55f, 1f),
            BaseColorScale = new System.Numerics.Vector2(2f, 3f),
            BaseColorOffset = new System.Numerics.Vector2(0.1f, -0.2f),
            Metallic = 0.8f,
            Roughness = 0.25f,
            NormalScale = 1.6f,
            EmissionColor = new System.Numerics.Vector3(1.5f, 0.4f, 0.1f),
            CanRenderVisualPreview = true,
            MetallicRoughnessOrMaskSlot = new MaterialPbrTextureSlot
            {
                PropertyName = "_MaskMap",
                HasAssignedTexture = true
            }
        };

        var snap = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(
            surface: surface,
            materialSourceFileName: "CAB-materials",
            materialPathId: 9001L,
            hasBaseColorTexture: true,
            hasNormalTexture: true,
            hasMaskTexture: true,
            hasEmissionTexture: true,
            baseColorHasAlpha: true,
            materialAssetId: "CAB-materials#source#9001");

        Assert.Equal("HeroArmorMat", snap.SceneTitle);
        Assert.Equal(1, snap.RendererItemCount);
        Assert.Single(snap.UniqueMeshes);
        Assert.Single(snap.Items);
        Assert.Equal("CAB-materials#source#9001", snap.Items[0].MaterialAssetId);
        Assert.Equal(4, snap.UniqueTextures.Count);

        // Bounds match 0.85 radius sphere
        Assert.Equal(new System.Numerics.Vector3(-0.85f, -0.85f, -0.85f), snap.BoundsMin);
        Assert.Equal(new System.Numerics.Vector3(0.85f, 0.85f, 0.85f), snap.BoundsMax);
        Assert.Equal(snap.BoundsMin, snap.FocusBoundsMin);
        Assert.Equal(snap.BoundsMax, snap.FocusBoundsMax);

        // Verify sphere mesh payload integrity, stride, normals, UVs, outward CCW winding, and occluder
        var geom = snap.UniqueMeshes[0].PreparedGeometry;
        Assert.NotNull(geom);
        Assert.True(geom!.IsValid);
        Assert.NotNull(geom.OccluderMesh);
        Assert.True(geom.OccluderMesh!.IsValid);

        int stride = Scene3DMeshGeometryBuilder.VertexFloatStride;
        Assert.Equal(8, stride);
        Assert.Equal(49 * 49 * stride, geom.InterleavedPosNormUv.Length);
        Assert.Equal(48 * 48 * 6, geom.Indices.Length);

        int vCount = geom.InterleavedPosNormUv.Length / stride;
        for (int v = 0; v < vCount; v++)
        {
            int o = v * stride;
            var pos = new System.Numerics.Vector3(geom.InterleavedPosNormUv[o], geom.InterleavedPosNormUv[o + 1], geom.InterleavedPosNormUv[o + 2]);
            var norm = new System.Numerics.Vector3(geom.InterleavedPosNormUv[o + 3], geom.InterleavedPosNormUv[o + 4], geom.InterleavedPosNormUv[o + 5]);
            float u = geom.InterleavedPosNormUv[o + 6];
            float vv = geom.InterleavedPosNormUv[o + 7];

            Assert.InRange(pos.Length(), 0.849f, 0.851f);
            Assert.InRange(norm.Length(), 0.999f, 1.001f);
            Assert.InRange(u, 0f, 1f);
            Assert.InRange(vv, 0f, 1f);
        }

        // Verify outward counter-clockwise winding for non-degenerate triangles
        int checkedTris = 0;
        for (int i = 0; i + 2 < geom.Indices.Length; i += 3)
        {
            int a = geom.Indices[i] * stride;
            int b = geom.Indices[i + 1] * stride;
            int c = geom.Indices[i + 2] * stride;
            var pa = new System.Numerics.Vector3(geom.InterleavedPosNormUv[a], geom.InterleavedPosNormUv[a + 1], geom.InterleavedPosNormUv[a + 2]);
            var pb = new System.Numerics.Vector3(geom.InterleavedPosNormUv[b], geom.InterleavedPosNormUv[b + 1], geom.InterleavedPosNormUv[b + 2]);
            var pc = new System.Numerics.Vector3(geom.InterleavedPosNormUv[c], geom.InterleavedPosNormUv[c + 1], geom.InterleavedPosNormUv[c + 2]);
            var cross = System.Numerics.Vector3.Cross(pb - pa, pc - pa);
            if (cross.LengthSquared() < 1e-9f) continue;

            var centerDir = pa + pb + pc;
            Assert.True(System.Numerics.Vector3.Dot(cross, centerDir) > 0f);
            checkedTris++;
        }
        Assert.True(checkedTris > 4000);

        // Verify deterministic texture slots & PBR item metadata
        var item = snap.Items[0];
        Assert.Equal(0, item.TextureIndex);
        Assert.Equal(1, item.NormalTextureIndex);
        Assert.Equal(2, item.MaskTextureIndex);
        Assert.Equal(3, item.EmissionTextureIndex);
        Assert.Equal(2, item.MaskPackingKind);
        Assert.True(snap.UniqueTextures[0].PreserveAlpha);
        Assert.True(snap.UniqueTextures[1].PreserveAlpha);
        Assert.True(snap.UniqueTextures[2].PreserveAlpha);
        Assert.False(snap.UniqueTextures[3].PreserveAlpha);

        Assert.Equal("HeroArmorMat", item.MaterialName);
        Assert.Equal("HDRP/Lit", item.ShaderName);
        Assert.Equal("CAB-materials", item.MaterialSourceFileName);
        Assert.Equal(9001L, item.MaterialPathId);
        Assert.Equal(1, item.AlphaMode);
        Assert.Equal(0.42f, item.AlphaCutoff, 3);
        Assert.True(item.IsDoubleSided);
        Assert.False(item.IsUnlit);
        Assert.False(item.IsToon);
        Assert.Equal(Scene3DShadingMode.PbrApproximation, item.ShadingMode);
        Assert.Equal(1.6f, item.NormalScale, 3);
        Assert.Equal(new System.Numerics.Vector4(2f, 3f, 0.1f, -0.2f), item.UvScaleOffset);
        Assert.Equal(new System.Numerics.Vector3(1.5f, 0.4f, 0.1f), item.EmissionColor);

        // Matches MaterialLivePreviewService.MatchesSceneItem identically to Scene 3D!
        var liveOverride = new MaterialLivePreviewOverride
        {
            MaterialSourceFileName = "Data/CAB-materials",
            MaterialPathId = 9001L,
            MaterialName = "HeroArmorMat"
        };
        Assert.True(MaterialLivePreviewService.MatchesSceneItem(item, liveOverride));
    }

    [Theory]
    [InlineData(383)]
    [InlineData(384)]
    [InlineData(385)]
    [InlineData(1025)]
    public void SceneSecondaryMaps_AllRetainTheirIndicesAcrossParts(int count)
    {
        using var manager = new AssetsManager();
        var mesh = CreateTwoSubMeshCube(CreateSyntheticSerializedFile(manager, "CAB-maps"), 12, "Box");
        var parts = new List<UnifiedMeshPartInput>();
        for (int i = 0; i < count; i++)
        {
            var surface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
                new MaterialPbrSurface { CanRenderVisualPreview = true }, "Mat", "CAB-maps", i + 1,
                baseTexAssetId: "shared", normalTexAssetId: $"normal-{i}");
            parts.Add(new UnifiedMeshPartInput { Mesh = mesh, SubMeshSurfaces = [surface, surface] });
        }

        var scene = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(parts, "many maps");
        Assert.Equal(count + 1, scene.UniqueTextures.Count);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(i + 1, scene.Items[2 * i].NormalTextureIndex);
            Assert.Equal(i + 1, scene.Items[2 * i + 1].NormalTextureIndex);
            Assert.Equal($"normal-{i}", scene.UniqueTextures[i + 1].AssetUniqueId);
        }
    }

    [Fact]
    public void BuildMeshOrGroupSnapshot_MultiSubMeshAndMultiPartGroup_DeduplicatesTexturesTransformsBoundsAndMatchesLiveOverride()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-prop");
        var mesh = CreateTwoSubMeshCube(sf, 500L, "CrateMesh");

        var matSurface0 = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: new MaterialPbrSurface
            {
                MaterialName = "WoodMat",
                ShaderName = "Universal Render Pipeline/Lit",
                BaseColor = new System.Numerics.Vector4(0.9f, 0.8f, 0.7f, 1f),
                Metallic = 0.1f,
                Roughness = 0.6f,
                NormalScale = 1.2f,
                MaskPacking = MaskMapPackingKind.UnityMetallicAlphaSmoothness,
                CanRenderVisualPreview = true
            },
            materialName: "WoodMat",
            materialSourceFileName: "CAB-prop",
            materialPathId: 1001L,
            baseTexAssetId: "CAB-tex#1",
            normalTexAssetId: "CAB-tex#2",
            maskTexAssetId: "CAB-tex#3",
            emissionTexAssetId: "CAB-tex#4");

        var matSurface1 = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: new MaterialPbrSurface
            {
                MaterialName = "TrimMat",
                ShaderName = "Universal Render Pipeline/Lit",
                BaseColor = new System.Numerics.Vector4(0.5f, 0.5f, 0.55f, 1f),
                Metallic = 0.9f,
                Roughness = 0.25f,
                MaskPacking = MaskMapPackingKind.UnityMetallicAlphaSmoothness,
                CanRenderVisualPreview = true
            },
            materialName: "TrimMat",
            materialSourceFileName: "CAB-prop",
            materialPathId: 1002L,
            baseTexAssetId: "CAB-tex#1",   // Shared base texture -> must deduplicate!
            normalTexAssetId: "CAB-tex#2", // Shared normal texture -> must deduplicate!
            maskTexAssetId: "CAB-tex#5");

        // Unity column-vector row-major transform translating (+10, +2, +3) in LH space -> (-10, +2, +3) in RH space
        var unityM16 = new float[]
        {
            1f, 0f, 0f, 10f,
            0f, 1f, 0f,  2f,
            0f, 0f, 1f,  3f,
            0f, 0f, 0f,  1f
        };
        var part1World = UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded(unityM16);
        Assert.Equal(-10f, part1World.M41, 4);
        Assert.Equal(2f, part1World.M42, 4);
        Assert.Equal(3f, part1World.M43, 4);

        var parts = new[]
        {
            new UnifiedMeshPartInput
            {
                Mesh = mesh,
                WorldMatrix = System.Numerics.Matrix4x4.Identity,
                Name = "CrateRoot",
                SourceFileName = "CAB-prop",
                GameObjectPathId = 7001L,
                SubMeshSurfaces = [matSurface0, matSurface1]
            },
            new UnifiedMeshPartInput
            {
                Mesh = mesh,
                WorldMatrix = part1World,
                Name = "CrateOffset",
                SourceFileName = "CAB-prop",
                GameObjectPathId = 7002L,
                SubMeshSurfaces = [matSurface0, matSurface1]
            }
        };

        var snap = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(parts, "CrateGroup");

        Assert.Equal("CrateGroup", snap.SceneTitle);
        Assert.Equal(2, snap.UniqueMeshes.Count); // 2 submeshes deduplicated across 2 parts!
        Assert.Equal(4, snap.Items.Count);
        Assert.Equal(4, snap.RendererItemCount);

        // 5 unique textures total: #1 (base), #2 (normal), #3 (mask0), #4 (emission), #5 (mask1)
        Assert.Equal(5, snap.UniqueTextures.Count);
        Assert.Equal(snap.Items[0].TextureIndex, snap.Items[1].TextureIndex);
        Assert.Equal(snap.Items[0].NormalTextureIndex, snap.Items[1].NormalTextureIndex);
        Assert.NotEqual(snap.Items[0].MaskTextureIndex, snap.Items[1].MaskTextureIndex);
        Assert.True(snap.Items[0].EmissionTextureIndex >= 0);
        Assert.Equal(-1, snap.Items[1].EmissionTextureIndex);

        // Verify right-handed geometry & world bounds include translated second part (-10 +/- 1, 2 +/- 1, 3 +/- 1)
        Assert.True(snap.UniqueMeshes[0].PreparedGeometry!.IsValid);
        Assert.True(snap.UniqueMeshes[1].PreparedGeometry!.IsValid);
        Assert.Equal(-11f, snap.BoundsMin.X, 3);
        Assert.Equal(-1f, snap.BoundsMin.Y, 3);
        Assert.Equal(-1f, snap.BoundsMin.Z, 3);
        Assert.Equal(1f, snap.BoundsMax.X, 3);
        Assert.Equal(3f, snap.BoundsMax.Y, 3);
        Assert.Equal(4f, snap.BoundsMax.Z, 3);

        // Verify identity & MaterialLivePreviewService match
        Assert.Equal("CAB-prop", snap.Items[0].MeshSourceFileName);
        Assert.Equal(500L, snap.Items[0].MeshPathId);
        Assert.Equal(7001L, snap.Items[0].GameObjectPathId);
        Assert.Equal(7002L, snap.Items[2].GameObjectPathId);
        Assert.Equal("WoodMat", snap.Items[0].MaterialName);
        Assert.Equal(1001L, snap.Items[0].MaterialPathId);
        Assert.Equal("TrimMat", snap.Items[1].MaterialName);
        Assert.Equal(1002L, snap.Items[1].MaterialPathId);

        var liveTrim = new MaterialLivePreviewOverride
        {
            MaterialSourceFileName = "CAB-prop",
            MaterialPathId = 1002L,
            MaterialName = "TrimMat"
        };
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(snap.Items[0], liveTrim));
        Assert.True(MaterialLivePreviewService.MatchesSceneItem(snap.Items[1], liveTrim));
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(snap.Items[2], liveTrim));
        Assert.True(MaterialLivePreviewService.MatchesSceneItem(snap.Items[3], liveTrim));
    }

    [Fact]
    public void BuildResolvedSurfaceFromPbr_MatchesScene3DClassificationForMetallicRoughnessEmissionDoubleSidedToonAndUnlit()
    {
        // 1) PBR metallic + emissive + double-sided
        var pbrSurface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: new MaterialPbrSurface
            {
                MaterialName = "SteelPlate",
                ShaderName = "Universal Render Pipeline/Lit",
                BaseColor = new System.Numerics.Vector4(0.6f, 0.7f, 0.8f, 1f),
                Metallic = 0.92f,
                Roughness = 0.18f,
                NormalScale = 1.5f,
                EmissionColor = new System.Numerics.Vector3(2.0f, 0.5f, 0.0f),
                IsDoubleSided = true,
                CanRenderVisualPreview = true
            },
            materialName: "SteelPlate",
            materialSourceFileName: "sharedassets0.assets",
            materialPathId: 111L,
            baseTexAssetId: "tex#base",
            normalTexAssetId: "tex#norm");

        Assert.Equal(0.92f, pbrSurface.Metallic, 3);
        Assert.Equal(0.18f, pbrSurface.Roughness, 3);
        Assert.Equal(new System.Numerics.Vector3(2.0f, 0.5f, 0.0f), pbrSurface.EmissionColor);
        Assert.True(pbrSurface.IsDoubleSided);
        Assert.False(pbrSurface.IsToon);
        Assert.False(pbrSurface.IsUnlit);
        Assert.Equal(Scene3DShadingMode.PbrApproximation, pbrSurface.ShadingMode);

        // 2) Toon stylized shader parity
        var toonSurface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: new MaterialPbrSurface
            {
                MaterialName = "AnimeHair",
                ShaderName = "VRM/MToon",
                Workflow = MaterialPbrWorkflow.ToonApproximation,
                SubFamily = ShaderPreviewSubFamily.CustomToon,
                CanRenderVisualPreview = true
            },
            materialName: "AnimeHair");

        Assert.True(toonSurface.IsToon);
        Assert.False(toonSurface.IsUnlit);
        Assert.Equal(Scene3DShadingMode.ToonApproximation, toonSurface.ShadingMode);

        // 3) Unlit shader parity
        var unlitSurface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: new MaterialPbrSurface
            {
                MaterialName = "HudOverlay",
                ShaderName = "Universal Render Pipeline/Unlit",
                Workflow = MaterialPbrWorkflow.Unlit,
                IsUnlit = true,
                CanRenderVisualPreview = true
            },
            materialName: "HudOverlay");

        Assert.True(unlitSurface.IsUnlit);
        Assert.False(unlitSurface.IsToon);
        Assert.Equal(Scene3DShadingMode.Unlit, unlitSurface.ShadingMode);

        // 4) Foliage cutout hint parity -> AlphaMode = Mask + DoubleSided + PreserveAlpha
        var foliageSurface = UnifiedSingleAssetSceneBuilder.BuildResolvedSurfaceFromPbr(
            pbr: new MaterialPbrSurface
            {
                MaterialName = "OakLeaf_Mat",
                ShaderName = "Standard",
                CanRenderVisualPreview = true
            },
            materialName: "OakLeaf_Mat");

        Assert.Equal((int)MaterialPbrAlphaMode.Mask, foliageSurface.AlphaMode);
        Assert.True(foliageSurface.IsDoubleSided);
        Assert.True(foliageSurface.PreserveAlpha);

        // 5) Transform conversion safety on null / invalid arrays
        Assert.Equal(System.Numerics.Matrix4x4.Identity, UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded(null));
        Assert.Equal(System.Numerics.Matrix4x4.Identity, UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded([1f, 2f]));
        Assert.Equal(System.Numerics.Matrix4x4.Identity, UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded(
            [float.NaN, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]));
    }
}

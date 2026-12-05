#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DWaterResolutionTests
{
    [Fact]
    public void AssetIndexArena_CaseInsensitiveAndNormalizedFileNameLookups_MatchUppercaseCabBundles()
    {
        var arena = new AssetIndexArena();
        int matIdx = arena.AddRecord(
            serializedFileName: "CAB-deadbeef01234567",
            originalPath: @"C:\Game\data\water.bundle",
            pathId: 2201L,
            name: "se_water_mat",
            type: ClassIDType.Material);

        Assert.True(matIdx >= 0);

        Assert.Equal("CAB-deadbeef01234567", AssetIndexArena.NormalizeSerializedFileName("CAB-deadbeef01234567"));
        Assert.Equal("CAB-deadbeef01234567", AssetIndexArena.NormalizeSerializedFileName("cab-deadbeef01234567"));
        Assert.Equal("CAB-deadbeef01234567", AssetIndexArena.NormalizeSerializedFileName("archive:/cab-deadbeef01234567/cab-deadbeef01234567"));
        Assert.Equal("CAB-deadbeef01234567", AssetIndexArena.NormalizeSerializedFileName("Archive:/CAB-deadbeef01234567/cab-deadbeef01234567"));
        Assert.Equal("CAB-deadbeef01234567", AssetIndexArena.NormalizeSerializedFileName(@"nested\folder\cab-deadbeef01234567"));
        Assert.Equal("unity_builtin_extra", AssetIndexArena.NormalizeSerializedFileName("resources/unity_builtin_extra"));
        Assert.Equal(string.Empty, AssetIndexArena.NormalizeSerializedFileName("   "));

        string[] variants =
        [
            "CAB-deadbeef01234567",
            "cab-deadbeef01234567",
            "archive:/cab-deadbeef01234567/cab-deadbeef01234567",
            "Archive:/CAB-deadbeef01234567/CAB-deadbeef01234567",
            @"bundle\cab-deadbeef01234567"
        ];

        foreach (string variant in variants)
        {
            Assert.True(arena.TryGetIndexByFileNameAndPathId(variant, 2201L, out int foundIdx), $"Expected lookup hit for '{variant}'.");
            Assert.Equal(matIdx, foundIdx);

            int[] indices = arena.GetIndicesForFile(variant);
            Assert.Single(indices);
            Assert.Equal(matIdx, indices[0]);
        }
    }

    [Fact]
    public void StreamingAssembler_ResolvePPtrRefAndTextureUniqueId_NormalizeLowercaseArchiveExternals()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-scene01");
        sf.m_Externals.Add(new FileIdentifier
        {
            pathName = "archive:/cab-a1b2c3d4/cab-a1b2c3d4",
            fileName = "archive:/cab-a1b2c3d4/cab-a1b2c3d4"
        });
        sf.m_Externals.Add(new FileIdentifier
        {
            pathName = "archive:/cab-unindexed99/cab-unindexed99",
            fileName = "cab-unindexed99"
        });

        int matIdx = am.ProjectIndex.Arena.AddRecord(
            serializedFileName: "CAB-a1b2c3d4",
            originalPath: @"C:\Game\data\water_mats.bundle",
            pathId: 77701L,
            name: "se_water_mat",
            type: ClassIDType.Material);
        int texIdx = am.ProjectIndex.Arena.AddRecord(
            serializedFileName: "CAB-a1b2c3d4",
            originalPath: @"C:\Game\data\water_mats.bundle",
            pathId: 77702L,
            name: "T_WaterNormal",
            type: ClassIDType.Texture2D);
        string expectedTexUid = am.ProjectIndex.Arena.GetUniqueId(texIdx);

        Assert.True(matIdx >= 0);

        // Indexed external matches canonical uppercase CAB- entry
        var resolvedIndexed = Scene3DStreamingSceneAssembler.ResolvePPtrRef(sf, 1, 77701L, am, ClassIDType.Material);
        Assert.Equal("CAB-a1b2c3d4", resolvedIndexed.FileName);
        Assert.Equal(77701L, resolvedIndexed.PathId);

        // Unindexed fallback strips archive:/ and canonicalizes cab- -> CAB-
        var resolvedFallback = Scene3DStreamingSceneAssembler.ResolvePPtrRef(sf, 2, 88801L, am, ClassIDType.Material);
        Assert.Equal("CAB-unindexed99", resolvedFallback.FileName);
        Assert.Equal(88801L, resolvedFallback.PathId);

        // Texture UniqueID resolves full canonical UniqueID (including SourceHash)
        string resolvedTexUid = Scene3DStreamingSceneAssembler.ResolveTextureUniqueId(sf, 1, 77702L, am);
        Assert.Equal(expectedTexUid, resolvedTexUid);
    }

    [Fact]
    public void StreamingAssembler_UnresolvedMaterialFallback_PreservesMaterialRefAndIndexedName()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-level2");
        sf.m_Externals.Add(new FileIdentifier
        {
            pathName = "archive:/cab-encrypted123/cab-encrypted123",
            fileName = "archive:/cab-encrypted123/cab-encrypted123"
        });
        sf.m_Externals.Add(new FileIdentifier
        {
            pathName = "archive:/cab-missing456/cab-missing456",
            fileName = "cab-missing456"
        });

        am.ProjectIndex.Arena.AddRecord(
            serializedFileName: "CAB-encrypted123",
            originalPath: @"C:\Game\encrypted.bundle",
            pathId: 987654321L,
            name: "Mat_OceanWater",
            type: ClassIDType.Material);

        var mesh = CreateUnitCubeMesh(sf, 100L, "WaterPlane");
        long nextId = 200L;
        var waterIndexedGo = AddRenderedGameObjectWithExternalMaterial(
            sf, ref nextId, "se_water (22)", mesh, fileId: 1, matPathId: 987654321L);
        var waterUnindexedGo = AddRenderedGameObjectWithExternalMaterial(
            sf, ref nextId, "se_water (23)", mesh, fileId: 2, matPathId: 123456789L);

        var snapshot = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
            mainAssetsManager: am,
            descriptor: null,
            alreadyLoadedRoots: [waterIndexedGo, waterUnindexedGo],
            sceneTitle: "WaterFallbackTest",
            entireScene: true,
            targetSubtreeGameObjectPathId: 0,
            resolveDiskPathByFileName: _ => null,
            shouldPreserveMaterialTextureAlpha: (_, _) => false);

        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot!.Items.Count);

        var indexedItem = snapshot.Items[0];
        Assert.Equal(987654321L, indexedItem.MaterialPathId);
        Assert.Equal("CAB-encrypted123", indexedItem.MaterialSourceFileName);
        Assert.Equal("Mat_OceanWater", indexedItem.MaterialName);

        var unindexedItem = snapshot.Items[1];
        Assert.Equal(123456789L, unindexedItem.MaterialPathId);
        Assert.Equal("CAB-missing456", unindexedItem.MaterialSourceFileName);

        // UI inspection/edit buttons remain enabled because MaterialPathId / MaterialName are preserved
        var vm = new Scene3DPreviewViewModel();
        vm.LoadSnapshot(snapshot);

        vm.SelectItem(indexedItem);
        Assert.True(vm.CanInspectSelectedMaterial);
        Assert.Equal("Mat_OceanWater", vm.SelectedItemMaterialSummary);

        vm.SelectItem(unindexedItem);
        Assert.True(vm.CanInspectSelectedMaterial);
    }

    [Fact]
    public void SqliteMaterialCacheFallback_AcceptsTexturelessAndNormalOnlyWaterMaterials()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_water_matcache_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempRoot, "cache");
        var projectDir = Path.Combine(tempRoot, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level2"), new byte[64]);

        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "6000.3.18f1", new List<AssetHandle>(), preserveSemanticRelations: false));

            using var am = new AssetsManager();
            int waterMatIdx = am.ProjectIndex.Arena.AddRecord(
                serializedFileName: "CAB-waterbundle",
                originalPath: Path.Combine(projectDir, "water.bundle"),
                pathId: 4401L,
                name: "se_water_mat",
                type: ClassIDType.Material);
            string waterMatUid = am.ProjectIndex.Arena.GetUniqueId(waterMatIdx);

            int opaqueWhiteWaterIdx = am.ProjectIndex.Arena.AddRecord(
                serializedFileName: "CAB-waterbundle",
                originalPath: Path.Combine(projectDir, "water.bundle"),
                pathId: 4402L,
                name: "Ocean_DefaultWhite",
                type: ClassIDType.Material);
            string opaqueWhiteWaterUid = am.ProjectIndex.Arena.GetUniqueId(opaqueWhiteWaterIdx);

            string normalTexUid = "CAB-waterbundle#hash#5501";

            // Seed MaterialCache rows directly:
            // 1) Normal-map-only water material (MainTextureSlotName = _BumpMap -> non-diffuse!)
            // 2) Textureless water material with default white BaseColor (1,1,1,1)
            using (var conn = cache.CreateReadConnection(projectDir))
            {
                long projectId;
                using (var idCmd = conn.CreateCommand())
                {
                    idCmd.CommandText = "SELECT Id FROM Projects LIMIT 1;";
                    projectId = (long)idCmd.ExecuteScalar()!;
                }

                var rwCsb = new SqliteConnectionStringBuilder(conn.ConnectionString) { Mode = SqliteOpenMode.ReadWrite };
                using var writeConn = new SqliteConnection(rwCsb.ToString());
                writeConn.Open();

                using (var cmd = writeConn.CreateCommand())
                {
                    cmd.CommandText = @"
                        INSERT INTO MaterialCache (
                            ProjectId, MaterialAssetUniqueID, MaterialName, ParentMaterialAssetUniqueID,
                            MainTextureAssetUniqueID, MainTextureSlotName,
                            BaseColorR, BaseColorG, BaseColorB, BaseColorA,
                            ShaderName, TextureSlotCount, ResolutionSource)
                        VALUES
                            (@pid, @uid1, 'se_water_mat', '', @normUid, '_BumpMap', 0.10, 0.52, 0.66, 1.0, 'Shader Graphs/URP_Water', 1, 'preparation'),
                            (@pid, @uid2, 'Ocean_DefaultWhite', '', '', '', 1.0, 1.0, 1.0, 1.0, 'Universal Render Pipeline/Water', 0, 'preparation');";
                    cmd.Parameters.AddWithValue("@pid", projectId);
                    cmd.Parameters.AddWithValue("@uid1", waterMatUid);
                    cmd.Parameters.AddWithValue("@uid2", opaqueWhiteWaterUid);
                    cmd.Parameters.AddWithValue("@normUid", normalTexUid);
                    cmd.ExecuteNonQuery();
                }

                using (var slotCmd = writeConn.CreateCommand())
                {
                    slotCmd.CommandText = @"
                        INSERT INTO MaterialTextures (
                            ProjectId, MaterialAssetUniqueID, SlotName, SlotIndex,
                            TextureFileId, TexturePathID, TextureAssetUniqueID, PreviewMaterialAssetUniqueID,
                            IsResolved, IsMainTexture, ScaleX, ScaleY, OffsetX, OffsetY, ResolutionSource)
                        VALUES
                            (@pid, @uid1, '_BumpMap', 0, 0, 5501, @normUid, @uid1, 1, 0, 1.0, 1.0, 0.0, 0.0, 'preparation');";
                    slotCmd.Parameters.AddWithValue("@pid", projectId);
                    slotCmd.Parameters.AddWithValue("@uid1", waterMatUid);
                    slotCmd.Parameters.AddWithValue("@normUid", normalTexUid);
                    slotCmd.ExecuteNonQuery();
                }
            }

            // Query using lowercase archive:/ external name (verifies normalization + non-diffuse acceptance!)
            var surface1 = Scene3DStreamingSceneAssembler.TryResolveSurfaceFromSqliteMaterialCache(
                new Scene3DStreamingSceneAssembler.AssetRefKey("archive:/cab-waterbundle/cab-waterbundle", 4401L),
                am,
                (_, _) => false,
                cache,
                projectDir,
                signature);

            Assert.NotNull(surface1);
            Assert.Equal("se_water_mat", surface1!.MaterialName);
            Assert.Equal("Shader Graphs/URP_Water", surface1.ShaderName);
            Assert.Equal("CAB-waterbundle", surface1.MaterialSourceFileName);
            Assert.Equal(4401L, surface1.MaterialPathId);
            Assert.Equal(string.Empty, surface1.TextureAssetId);
            Assert.Equal(normalTexUid, surface1.NormalTextureAssetId);
            Assert.Equal(Scene3DShadingMode.PbrApproximation, surface1.ShadingMode);
            Assert.Equal((int)MaterialPbrAlphaMode.Blend, surface1.AlphaMode);
            Assert.True(surface1.PreserveAlpha);
            Assert.InRange(surface1.BaseColor.W, 0.50f, 0.78f);
            Assert.True(surface1.Roughness <= 0.25f);

            // Textureless water material with default opaque white (1,1,1,1) resolves via shared helper as translucent tinted water
            var surface2 = Scene3DStreamingSceneAssembler.ResolveSurfaceFromSqliteMaterialCacheById(
                opaqueWhiteWaterUid,
                "CAB-waterbundle",
                4402L,
                (_, _) => false,
                cache,
                projectDir,
                signature);

            Assert.NotNull(surface2);
            Assert.Equal("Ocean_DefaultWhite", surface2!.MaterialName);
            Assert.Equal(Scene3DShadingMode.PbrApproximation, surface2.ShadingMode);
            Assert.Equal((int)MaterialPbrAlphaMode.Blend, surface2.AlphaMode);
            Assert.InRange(surface2.BaseColor.W, 0.50f, 0.78f);
            Assert.True(surface2.BaseColor.Z > surface2.BaseColor.X + 0.2f, $"Expected tinted water color instead of white: {surface2.BaseColor}");
            Assert.True(surface2.Roughness <= 0.25f);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EphemeralBundleScope_MaterializeObjectGeneric_SkipsWrongClassSamePathIdInEarlierSibling()
    {
        using var localManager = new AssetsManager();
        var sf0 = CreateSyntheticSerializedFile(localManager, "CAB-sibling0");
        var sf1 = CreateSyntheticSerializedFile(localManager, "CAB-sibling1");

        // Same PathID = 500 in BOTH files: Entry 0 is a Texture2D, Entry 1 is the Material!
        var wrongClassTex = CreateSyntheticTexture(sf0, 500L, "WrongClassTex");
        var rightClassMat = CreateSyntheticMaterial(sf1, 500L, "se_water_mat");

        Assert.NotNull(wrongClassTex);
        Assert.NotNull(rightClassMat);

        using var scope = new Scene3DEphemeralBundleScope(
            diskPath: "synthetic.bundle",
            localManager: localManager,
            serializedFiles: [sf0, sf1],
            lazyBlockStreams: new List<UnityFsBlockStream>());

        // Asking for Material while pointing at sibling 0 (or omitting filename) MUST skip Texture2D and return sibling 1's Material
        var fromSibling0 = scope.MaterializeObject<Material>("CAB-sibling0", 500L);
        Assert.Same(rightClassMat, fromSibling0);

        var fromOmitted = scope.MaterializeObject<Material>(null, 500L);
        Assert.Same(rightClassMat, fromOmitted);

        var fromArchiveLower = scope.MaterializeObject<Material>("archive:/cab-sibling1/cab-sibling1", 500L);
        Assert.Same(rightClassMat, fromArchiveLower);

        // Asking for Texture2D still finds sibling 0's Texture2D cleanly
        var texResult = scope.MaterializeObject<Texture2D>("CAB-sibling1", 500L);
        Assert.Same(wrongClassTex, texResult);

        // Verify classID pre-check helper for unmaterialized ObjectInfo entries
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.Material, typeof(Material)));
        Assert.False(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.Texture2D, typeof(Material)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.Texture2D, typeof(Texture)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.RectTransform, typeof(Transform)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.SkinnedMeshRenderer, typeof(Renderer)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.TextAsset, typeof(AssetStudio.Object)));
    }

    [Fact]
    public void SqliteScene3DLayoutCache_PreservesAssetOriginsAndRejectsLayoutsWithoutThem()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_layout_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempRoot, "cache");
        var projectDir = Path.Combine(tempRoot, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level2"), new byte[64]);

        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "6000.3.18f1", new List<AssetHandle>(), preserveSemanticRelations: false));

            string meshPath = Path.Combine(projectDir, "meshes.bundle");
            string materialId = AssetHandle.BuildUniqueID("CAB-water", Path.Combine(projectDir, "water.bundle"), 2201L);
            var snap = new Scene3DPreviewSnapshot
            {
                SceneTitle = "WaterScene",
                UniqueMeshes =
                [
                    new Scene3DUniqueMesh
                    {
                        MeshIndex = 0,
                        Name = "WaterPlane",
                        MeshSourceFileName = "CAB-meshes",
                        MeshOriginalPath = meshPath,
                        MeshPathId = 100L,
                        LocalMin = new System.Numerics.Vector3(-1f, 0f, -1f),
                        LocalMax = new System.Numerics.Vector3(1f, 0f, 1f)
                    }
                ],
                Items =
                [
                    new Scene3DRenderItem
                    {
                        Index = 0,
                        MeshIndex = 0,
                        Name = "se_water (22)",
                        IsActive = true,
                        MaterialName = "se_water_mat",
                        ShaderName = "Shader Graphs/URP_Water",
                        MaterialSourceFileName = "CAB-water",
                        MaterialAssetId = materialId,
                        MaterialPathId = 2201L,
                        ShadingMode = Scene3DShadingMode.PbrApproximation,
                        WorldMatrix = System.Numerics.Matrix4x4.Identity,
                        WorldMin = new System.Numerics.Vector3(-1f, 0f, -1f),
                        WorldMax = new System.Numerics.Vector3(1f, 0f, 1f),
                        GameObjectPathId = 3001L,
                        SourceFileName = "CAB-level2"
                    }
                ],
                BoundsMin = new System.Numerics.Vector3(-1f, 0f, -1f),
                BoundsMax = new System.Numerics.Vector3(1f, 0f, 1f),
                FocusBoundsMin = new System.Numerics.Vector3(-1f, 0f, -1f),
                FocusBoundsMax = new System.Numerics.Vector3(1f, 0f, 1f),
                RendererItemCount = 1
            };

            const string sceneKey = "file:CAB-level2";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, sceneKey, snap));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var loaded));
            Assert.NotNull(loaded);
            Assert.Equal(meshPath, Assert.Single(loaded.UniqueMeshes).MeshOriginalPath);
            Assert.Equal(materialId, Assert.Single(loaded.Items).MaterialAssetId);
            var restored = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(loaded, default);
            Assert.Equal(meshPath, Assert.Single(restored.UniqueMeshes).MeshOriginalPath);
            Assert.Equal(materialId, Assert.Single(restored.Items).MaterialAssetId);

            using (var conn = cache.CreateReadConnection(projectDir))
            {
                var rwCsb = new SqliteConnectionStringBuilder(conn.ConnectionString) { Mode = SqliteOpenMode.ReadWrite };
                using var writeConn = new SqliteConnection(rwCsb.ToString());
                writeConn.Open();
                using var cmd = writeConn.CreateCommand();
                cmd.CommandText = "UPDATE Scene3DLayoutCache SET FormatVersion = 9 WHERE SceneKey = @sceneKey;";
                cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
                Assert.Equal(1, cmd.ExecuteNonQuery());
            }

            Assert.False(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var staleLoaded));
            Assert.Null(staleLoaded);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PickingExternalFileNameNormalizer_StripsArchivePrefixAndCanonicalizesCab()
    {
        Assert.Equal("CAB-0123456789abcdef", MainWindow.NormalizeScene3DExternalFileName(new FileIdentifier
        {
            fileName = "archive:/cab-0123456789abcdef/cab-0123456789abcdef",
            pathName = "archive:/cab-0123456789abcdef/cab-0123456789abcdef"
        }));

        Assert.Equal("CAB-fedcba9876543210", MainWindow.NormalizeScene3DExternalFileName(new FileIdentifier
        {
            fileName = string.Empty,
            pathName = "archive:/cab-fedcba9876543210/cab-fedcba9876543210"
        }));

        Assert.Equal("CAB-aabbcc", MainWindow.NormalizeScene3DExternalFileName(new FileIdentifier
        {
            fileName = "cab-aabbcc",
            pathName = string.Empty
        }));
    }

    [Theory]
    [InlineData("Universal Render Pipeline/Water", "Mat_Surface")]
    [InlineData("Shader Graphs/URP_Water", "Mat_Surface")]
    [InlineData("Shader Graphs/StylizedOcean", "Mat_Surface")]
    [InlineData("Shader Graphs/RiverFlow", "Mat_Surface")]
    [InlineData("Shader Graphs/LakeSurface", "Mat_Surface")]
    [InlineData("Shader Graphs/DeepSea", "Mat_Surface")]
    [InlineData("Shader Graphs/RainPuddle", "Mat_Surface")]
    [InlineData("Universal Render Pipeline/Lit", "se_water (22)")]
    [InlineData("", "se_water")]
    public void MaterialPbrApproximation_UrpAndShaderGraphWater_ClassifyAsCustomWaterOrGlass(
        string shaderName,
        string materialName)
    {
        var (subFamily, _) = MaterialPbrApproximationResolver.ClassifySubFamily(shaderName, materialName);
        Assert.Equal(ShaderPreviewSubFamily.CustomWaterOrGlass, subFamily);
    }

    [Theory]
    [InlineData("Shader Graphs/SeamlessTile", "Mat_Seamless", ShaderPreviewSubFamily.ShaderGraph)]
    [InlineData("Universal Render Pipeline/Lit", "Seat_Leather", ShaderPreviewSubFamily.UrpLit)]
    [InlineData("Universal Render Pipeline/Lit", "Season_Coat", ShaderPreviewSubFamily.UrpLit)]
    [InlineData("Universal Render Pipeline/Lit", "Driver_Jacket", ShaderPreviewSubFamily.UrpLit)]
    [InlineData("Universal Render Pipeline/Lit", "Snowflake_Decal", ShaderPreviewSubFamily.UrpLit)]
    [InlineData("HDRP/Lit", "HdrpGlassPane", ShaderPreviewSubFamily.HdrpLit)]
    [InlineData("Hidden/WaterDepthCopy", "se_water", ShaderPreviewSubFamily.UtilityHiddenOrPostProcess)]
    public void MaterialPbrApproximation_NonWaterWordsContainingSeaRiverLake_DoNotFalsePositive(
        string shaderName,
        string materialName,
        ShaderPreviewSubFamily expectedSubFamily)
    {
        var (subFamily, _) = MaterialPbrApproximationResolver.ClassifySubFamily(shaderName, materialName);
        Assert.Equal(expectedSubFamily, subFamily);
    }

    [Fact]
    public void MaterialPbrApproximationAndSceneBuilder_UrpWaterFallback_RendersTranslucentTintedWaterInsteadOfOpaqueWhiteBlock()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-water");
        var waterShader = CreateSyntheticShader(sf, 10L, "Shader Graphs/URP_Water");
        var normalTex = CreateSyntheticTexture(sf, 20L, "T_WaterNormal");
        var foamTex = CreateSyntheticTexture(sf, 21L, "T_WaterFoam");

        // Case A: Water material has default opaque white _BaseColor=(1,1,1,1) AND water color _ShallowColor=(0.12, 0.56, 0.68, 1.0)
        var shallowWaterMat = CreateSyntheticMaterial(
            sf,
            30L,
            "se_water",
            waterShader,
            colors:
            [
                new KeyValuePair<string, Color>("_BaseColor", new Color(1f, 1f, 1f, 1f)),
                new KeyValuePair<string, Color>("_ShallowColor", new Color(0.12f, 0.56f, 0.68f, 1f)),
                new KeyValuePair<string, Color>("_DeepColor", new Color(0.03f, 0.18f, 0.34f, 1f))
            ],
            floats:
            [
                new KeyValuePair<string, float>("_Smoothness", 0.5f)
            ],
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_BumpMap", CreateTexEnv(sf, normalTex)),
                new KeyValuePair<string, UnityTexEnv>("_FoamTex", CreateTexEnv(sf, foamTex))
            ]);

        var pbrShallow = MaterialPbrApproximationResolver.Resolve(shallowWaterMat, "Shader Graphs/URP_Water");
        Assert.Equal(ShaderPreviewSubFamily.CustomWaterOrGlass, pbrShallow.SubFamily);
        Assert.True(pbrShallow.CanRenderVisualPreview);
        Assert.Null(pbrShallow.BaseColorSlot); // _FoamTex must NOT be mistaken for diffuse albedo
        Assert.Equal(0.12f, pbrShallow.BaseColor.X, 3);
        Assert.Equal(0.56f, pbrShallow.BaseColor.Y, 3);
        Assert.Equal(0.68f, pbrShallow.BaseColor.Z, 3);
        Assert.InRange(pbrShallow.BaseColor.W, 0.55f, 0.75f);
        Assert.Equal(MaterialPbrAlphaMode.Blend, pbrShallow.AlphaMode);
        Assert.True(pbrShallow.Roughness <= 0.22f);
        Assert.Equal(1.333f, pbrShallow.Ior, 3);

        var sceneSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(shallowWaterMat, "Shader Graphs/URP_Water");
        Assert.Equal(Scene3DShadingMode.PbrApproximation, sceneSurface.ShadingMode);
        Assert.Equal((int)MaterialPbrAlphaMode.Blend, sceneSurface.AlphaMode);
        Assert.True(sceneSurface.PreserveAlpha);
        Assert.InRange(sceneSurface.BaseColor.W, 0.55f, 0.75f);
        Assert.True(sceneSurface.Roughness <= 0.25f);
        Assert.Equal(0.12f, sceneSurface.BaseColor.X, 3);
        Assert.Equal(0.68f, sceneSurface.BaseColor.Z, 3);

        // Case B: Water material ONLY has default opaque white _BaseColor=(1,1,1,1) and no diffuse texture -> tinted translucent water (not white block!)
        var defaultWhiteWaterMat = CreateSyntheticMaterial(
            sf,
            31L,
            "se_water (22)",
            waterShader,
            colors:
            [
                new KeyValuePair<string, Color>("_BaseColor", new Color(1f, 1f, 1f, 1f))
            ]);

        var pbrDefaultWhite = MaterialPbrApproximationResolver.Resolve(defaultWhiteWaterMat, "Shader Graphs/URP_Water");
        Assert.Equal(ShaderPreviewSubFamily.CustomWaterOrGlass, pbrDefaultWhite.SubFamily);
        Assert.Equal(MaterialPbrAlphaMode.Blend, pbrDefaultWhite.AlphaMode);
        Assert.InRange(pbrDefaultWhite.BaseColor.W, 0.55f, 0.75f);
        Assert.True(pbrDefaultWhite.BaseColor.Z > pbrDefaultWhite.BaseColor.X + 0.2f,
            $"Expected translucent tinted water color instead of white block: {pbrDefaultWhite.BaseColor}");
        Assert.True(pbrDefaultWhite.Roughness <= 0.22f);

        // Case C: Scene3DSceneBuilder.InferSceneAlphaMode recognizes water/ocean/river/lake/sea hints without false positives
        foreach (string waterHint in new[] { "Mat_Water", "OceanSurface", "BlueRiver", "Lake_01", "DeepSea" })
        {
            var mode = Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), waterHint, null);
            Assert.Equal(MaterialPbrAlphaMode.Blend, mode);
        }

        foreach (string nonWater in new[] { "Driver_Jacket", "Seat_Leather", "SeamlessTile", "Snowflake" })
        {
            var mode = Scene3DSceneBuilder.InferSceneAlphaMode(new MaterialPbrSurface(), nonWater, null);
            Assert.Equal(MaterialPbrAlphaMode.Opaque, mode);
        }
    }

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
        sf.version = [6000, 3, 18, 1];
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Texture2D CreateSyntheticTexture(SerializedFile sf, long pathId, string name)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.assetsFile = sf;
        tex.version = sf.version;
        tex.m_PathID = pathId;
        tex.type = ClassIDType.Texture2D;
        tex.m_Name = name;
        tex.m_Width = 16;
        tex.m_Height = 16;
        sf.AddObject(tex);
        return tex;
    }

    private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string shaderName)
    {
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = sf;
        shader.version = sf.version;
        shader.m_PathID = pathId;
        shader.type = ClassIDType.Shader;
        shader.m_Name = shaderName;
        shader.m_ParsedForm = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        shader.m_ParsedForm.m_Name = shaderName;
        sf.AddObject(shader);
        return shader;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        Shader? shader = null,
        KeyValuePair<string, Color>[]? colors = null,
        KeyValuePair<string, float>[]? floats = null,
        KeyValuePair<string, UnityTexEnv>[]? texEnvs = null,
        string[]? keywords = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.version = sf.version;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.m_Name = name;
        mat.m_Shader = shader != null
            ? new PPtr<Shader>(0, shader.m_PathID, sf)
            : new PPtr<Shader>(0, 0, sf);
        mat.m_ValidKeywords = keywords ?? Array.Empty<string>();
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_Colors = colors ?? Array.Empty<KeyValuePair<string, Color>>();
        mat.m_SavedProperties.m_Floats = floats ?? Array.Empty<KeyValuePair<string, float>>();
        mat.m_SavedProperties.m_TexEnvs = texEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>();
        sf.AddObject(mat);
        return mat;
    }

    private static UnityTexEnv CreateTexEnv(SerializedFile sf, Texture2D tex)
        => new(new PPtr<Texture>(0, tex.m_PathID, sf), new AssetStudio.Vector2(1f, 1f), new AssetStudio.Vector2(0f, 0f));

    private static Mesh CreateUnitCubeMesh(SerializedFile sf, long pathId, string name)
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
            -0.5f, -0.5f, -0.5f,  0.5f, -0.5f, -0.5f,  0.5f,  0.5f, -0.5f, -0.5f,  0.5f, -0.5f,
            -0.5f, -0.5f,  0.5f,  0.5f, -0.5f,  0.5f,  0.5f,  0.5f,  0.5f, -0.5f,  0.5f,  0.5f
        ];
        mesh.m_Normals =
        [
            0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f,
            0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f
        ];
        mesh.m_Indices =
        [
            0, 1, 2, 0, 2, 3,
            4, 6, 5, 4, 7, 6,
            0, 4, 5, 0, 5, 1,
            2, 6, 7, 2, 7, 3,
            0, 3, 7, 0, 7, 4,
            1, 5, 6, 1, 6, 2
        ];
        mesh.m_SubMeshes =
        [
            new SubMesh
            {
                firstByte = 0,
                indexCount = (uint)mesh.m_Indices.Count,
                topology = GfxPrimitiveType.Triangles,
                localAABB = new AABB
                {
                    m_Center = new AssetStudio.Vector3(0f, 0f, 0f),
                    m_Extent = new AssetStudio.Vector3(0.5f, 0.5f, 0.5f)
                }
            }
        ];
        sf.AddObject(mesh);
        return mesh;
    }

    private static GameObject AddRenderedGameObjectWithExternalMaterial(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        Mesh mesh,
        int fileId,
        long matPathId)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextPathId++;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 4;

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = nextPathId++;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = new AssetStudio.Vector3(0f, 0f, 0f);
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new AssetStudio.Vector3(10f, 1f, 10f);
        tr.m_Children = Array.Empty<PPtr<Transform>>();

        var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
        mf.assetsFile = sf;
        mf.m_PathID = nextPathId++;
        mf.type = ClassIDType.MeshFilter;
        mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);

        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.assetsFile = sf;
        mr.m_PathID = nextPathId++;
        mr.type = ClassIDType.MeshRenderer;
        mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mr.m_Enabled = true;
        mr.m_Materials = [new PPtr<Material>(fileId, matPathId, sf)];

        go.m_Transform = tr;
        go.m_MeshFilter = mf;
        go.m_MeshRenderer = mr;
        go.m_Components =
        [
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, mf.m_PathID, sf),
            new PPtr<Component>(0, mr.m_PathID, sf)
        ];

        sf.AddObject(go);
        sf.AddObject(tr);
        sf.AddObject(mf);
        sf.AddObject(mr);
        return go;
    }
}

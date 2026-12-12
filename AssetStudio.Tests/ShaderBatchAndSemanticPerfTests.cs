#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class ShaderBatchAndSemanticPerfTests
{
    private readonly ITestOutputHelper _output;

    public ShaderBatchAndSemanticPerfTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // =========================================================================
    // Foco 5: Lightweight Material binary reader parity + allocation reduction
    // =========================================================================

    [Fact]
    public void SemanticLightweightMaterial_BinaryLayout_MatchesFullMaterialAndAllocatesFarLess()
    {
        byte[] raw = BuildSyntheticMaterial2022Binary(
            name: "Mat_Character_Body",
            shaderFileId: 1,
            shaderPathId: 777777,
            validKeywordCount: 24,
            invalidKeywordCount: 16,
            stringTagCount: 12,
            disabledPassCount: 8,
            intCount: 25,
            floatCount: 140);

        var sf = CreateSyntheticSerializedFile("CAB-mat_lightweight", [2022, 3, 56, 1]);
        using var memReader = new FileReader(sf.fileName, new MemoryStream(raw, writable: false)) { Endian = EndianType.LittleEndian };
        var objInfo = new ObjectInfo
        {
            m_PathID = 5001,
            byteStart = 0,
            byteSize = (uint)raw.Length,
            classID = (int)ClassIDType.Material
        };

        // Warmup
        _ = SemanticLightweightObjectFactory.CreateForSemanticGraph(new ObjectReader(memReader, sf, objInfo));
        _ = new Material(new ObjectReader(memReader, sf, objInfo));

        long lightBefore = GC.GetAllocatedBytesForCurrentThread();
        var lightObj = SemanticLightweightObjectFactory.CreateForSemanticGraph(new ObjectReader(memReader, sf, objInfo));
        long lightAlloc = GC.GetAllocatedBytesForCurrentThread() - lightBefore;

        long fullBefore = GC.GetAllocatedBytesForCurrentThread();
        var fullMat = new Material(new ObjectReader(memReader, sf, objInfo));
        long fullAlloc = GC.GetAllocatedBytesForCurrentThread() - fullBefore;

        var lightMat = Assert.IsType<Material>(lightObj);
        Assert.Equal(fullMat.m_Name, lightMat.m_Name);
        Assert.Equal(fullMat.m_Shader.m_FileID, lightMat.m_Shader.m_FileID);
        Assert.Equal(fullMat.m_Shader.m_PathID, lightMat.m_Shader.m_PathID);
        Assert.Equal(fullMat.m_SavedProperties.m_TexEnvs.Length, lightMat.m_SavedProperties.m_TexEnvs.Length);
        for (int i = 0; i < fullMat.m_SavedProperties.m_TexEnvs.Length; i++)
        {
            Assert.Equal(fullMat.m_SavedProperties.m_TexEnvs[i].Key, lightMat.m_SavedProperties.m_TexEnvs[i].Key);
            Assert.Equal(fullMat.m_SavedProperties.m_TexEnvs[i].Value.m_Texture.m_FileID, lightMat.m_SavedProperties.m_TexEnvs[i].Value.m_Texture.m_FileID);
            Assert.Equal(fullMat.m_SavedProperties.m_TexEnvs[i].Value.m_Texture.m_PathID, lightMat.m_SavedProperties.m_TexEnvs[i].Value.m_Texture.m_PathID);
            Assert.Equal(fullMat.m_SavedProperties.m_TexEnvs[i].Value.m_Scale, lightMat.m_SavedProperties.m_TexEnvs[i].Value.m_Scale);
            Assert.Equal(fullMat.m_SavedProperties.m_TexEnvs[i].Value.m_Offset, lightMat.m_SavedProperties.m_TexEnvs[i].Value.m_Offset);
        }

        Assert.Equal(
            SemanticGraphService.ExtractMaterialBaseColor(fullMat),
            SemanticGraphService.ExtractMaterialBaseColor(lightMat));

        // Slot name interning check (zero duplicate string instances across materials)
        var lightMat2 = Assert.IsType<Material>(SemanticLightweightObjectFactory.CreateForSemanticGraph(new ObjectReader(memReader, sf, objInfo)));
        Assert.Same(lightMat.m_SavedProperties.m_TexEnvs[0].Key, lightMat2.m_SavedProperties.m_TexEnvs[0].Key);

        _output.WriteLine($"Material semantic read alloc: lightweight={lightAlloc:N0} B vs full={fullAlloc:N0} B (ratio={(double)fullAlloc / Math.Max(1, lightAlloc):F2}x)");
        Assert.True(lightAlloc * 3 < fullAlloc, $"Expected lightweight Material ({lightAlloc:N0} B) < 33% of full ({fullAlloc:N0} B).");
    }

    // =========================================================================
    // Foco 5: Lightweight AnimationClip keyframe-skipping parity + allocation
    // =========================================================================

    [Fact]
    public void SemanticLightweightAnimationClip_SkipsKeyframeBlobs_MatchesBindingsAndAllocatesFarLess()
    {
        byte[] raw = BuildSyntheticAnimationClip2022Binary(
            name: "Anim_RunCycle",
            streamedUints: 40_000,
            denseFloats: 60_000,
            constantFloats: 1_024,
            bindingPaths: [111111u, 222222u, 333333u, 444444u, 555555u, 666666u]);

        var sf = CreateSyntheticSerializedFile("CAB-anim_lightweight", [2022, 3, 56, 1]);
        using var memReader = new FileReader(sf.fileName, new MemoryStream(raw, writable: false)) { Endian = EndianType.LittleEndian };
        var objInfo = new ObjectInfo
        {
            m_PathID = 6001,
            byteStart = 0,
            byteSize = (uint)raw.Length,
            classID = (int)ClassIDType.AnimationClip
        };

        // Warmup
        _ = SemanticLightweightObjectFactory.CreateForSemanticGraph(new ObjectReader(memReader, sf, objInfo));
        _ = new AnimationClip(new ObjectReader(memReader, sf, objInfo));

        long lightBefore = GC.GetAllocatedBytesForCurrentThread();
        var lightClip = Assert.IsType<AnimationClip>(SemanticLightweightObjectFactory.CreateForSemanticGraph(new ObjectReader(memReader, sf, objInfo)));
        long lightAlloc = GC.GetAllocatedBytesForCurrentThread() - lightBefore;

        long fullBefore = GC.GetAllocatedBytesForCurrentThread();
        var fullClip = new AnimationClip(new ObjectReader(memReader, sf, objInfo));
        long fullAlloc = GC.GetAllocatedBytesForCurrentThread() - fullBefore;

        Assert.Equal(fullClip.m_Name, lightClip.m_Name);
        Assert.NotNull(lightClip.m_ClipBindingConstant);
        Assert.Equal(fullClip.m_ClipBindingConstant!.genericBindings.Length, lightClip.m_ClipBindingConstant!.genericBindings.Length);
        for (int i = 0; i < fullClip.m_ClipBindingConstant.genericBindings.Length; i++)
        {
            Assert.Equal(fullClip.m_ClipBindingConstant.genericBindings[i].path, lightClip.m_ClipBindingConstant.genericBindings[i].path);
            Assert.Equal(fullClip.m_ClipBindingConstant.genericBindings[i].attribute, lightClip.m_ClipBindingConstant.genericBindings[i].attribute);
            Assert.Equal(fullClip.m_ClipBindingConstant.genericBindings[i].typeID, lightClip.m_ClipBindingConstant.genericBindings[i].typeID);
        }

        _output.WriteLine($"AnimationClip semantic read alloc: lightweight={lightAlloc:N0} B vs full={fullAlloc:N0} B (ratio={(double)fullAlloc / Math.Max(1, lightAlloc):F1}x)");
        Assert.True(lightAlloc * 50 < fullAlloc, $"Expected lightweight AnimationClip ({lightAlloc:N0} B) << full ({fullAlloc:N0} B).");
    }

    // =========================================================================
    // Foco 5: SQLite Persistent Staging + Multi-Row Batched INSERT parity
    // =========================================================================

    [Fact]
    public void SqliteSemanticStaging_MultiRowBatchAndPersistentConnection_PreservesAllRowsExactly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "as_sem_sql_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(tempDir, "proj");
        string cacheDir = Path.Combine(tempDir, "cache");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);
        try
        {
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            const string signature = "sig-semantic-batch-parity-v1";
            var scanResult = new ProjectScanResult();
            cache.SaveIndexCache(projectDir, signature, scanResult, "2022.3.56f1", Array.Empty<AssetHandle>());

            // Non-multiple of 32 (e.g. 2,507) so BOTH full 32-row batches AND trailing remainder path execute!
            const int edgeCount = 2507;
            const int meshMatCount = 1005;
            const int matTexCount = 701;
            const int rendererCount = 413;

            var batch1 = new SemanticAssetRelations();
            var batch2 = new SemanticAssetRelations();
            batch1.SourceFiles.Add(new SemanticSourceFileEntry("CAB-sem_test", Path.Combine(projectDir, "test.bundle"), "2022.3.56f1", 5000));

            for (int i = 0; i < edgeCount; i++)
            {
                var target = (i < edgeCount / 2) ? batch1 : batch2;
                target.AssetEdges.Add(new SemanticAssetEdgeRelation(
                    $"CAB-sem_test#{100 + (i % 50)}",
                    "material",
                    "_BaseColorMap",
                    i % 4,
                    $"CAB-sem_test#{10_000 + i}",
                    0, 100 + (i % 50), 0, 10_000 + i, true));
            }
            for (int i = 0; i < meshMatCount; i++)
            {
                var target = (i < meshMatCount / 2) ? batch1 : batch2;
                target.MeshMaterials.Add(new SemanticMeshMaterialRelation(
                    $"CAB-sem_test#{20_000 + (i % 20)}",
                    $"CAB-sem_test#{30_000 + i}",
                    $"CAB-sem_test#{40_000 + i}",
                    "MeshRenderer",
                    i % 3,
                    i % 3,
                    1));
            }
            for (int i = 0; i < matTexCount; i++)
            {
                var target = (i < matTexCount / 2) ? batch1 : batch2;
                target.MaterialTextures.Add(new SemanticMaterialTextureRelation(
                    $"CAB-sem_test#{30_000 + i}",
                    $"CAB-sem_test#{30_000 + i}",
                    "_BaseColorMap",
                    0,
                    $"CAB-sem_test#{50_000 + (i % 30)}",
                    0, 50_000 + (i % 30), true, true,
                    1f, 1f, 0f, 0f, "direct"));
            }
            for (int i = 0; i < rendererCount; i++)
            {
                var target = (i < rendererCount / 2) ? batch1 : batch2;
                target.MeshRenderers.Add(new SemanticMeshRendererRelation(
                    $"CAB-sem_test#{20_000 + (i % 20)}",
                    $"CAB-sem_test#{40_000 + i}",
                    "MeshRenderer",
                    $"CAB-sem_test#{60_000 + i}",
                    $"Obj_{i}",
                    "desc"));
            }

            float[] testMatrix = new float[16]
            {
                1f, 0f, 0f, 1.5f,
                0f, 2f, 0f, 2.5f,
                0f, 0f, 3f, 3.5f,
                0f, 0f, 0f, 1f
            };
            batch1.ModelGroups.Add(new SemanticModelGroupRelation(
                "grp#1", "prefab", "HeroRig", "CAB-sem_test#70001", "HeroRoot",
                "CAB-sem_test#70002", "CAB-sem_test#70003", "", "CAB-sem_test", 90, "avatar"));
            batch1.ModelGroupMeshes.Add(new SemanticModelGroupMeshRelation(
                "grp#1", "CAB-sem_test#20000", "CAB-sem_test#40000", "SkinnedMeshRenderer",
                "CAB-sem_test#60000", "Body", 0, testMatrix, 90, "direct"));
            batch2.ModelGroupMeshes.Add(new SemanticModelGroupMeshRelation(
                "grp#1", "CAB-sem_test#20001", "CAB-sem_test#40001", "MeshRenderer",
                "CAB-sem_test#60001", "Prop", 1, null, 80, "direct"));
            batch1.MaterialCaches.Add(new SemanticMaterialCacheEntry(
                "CAB-sem_test#30000", "Mat_Hero", "", "CAB-sem_test#50000", "_BaseColorMap",
                0.75f, 0.5f, 0.25f, 1f, "HDRP/Lit", 2, "direct"));
            batch1.CompositeAssets.Add(new SemanticCompositeAssetRelation(
                "comp#1", "character", "HeroComposite", "CAB-sem_test#70001",
                "CAB-sem_test#70002", "CAB-sem_test#70003", "", "CAB-sem_test", 2, 2, 1, 95, "direct"));
            batch1.CompositeAssetParts.Add(new SemanticCompositeAssetPartRelation(
                "comp#1", 0, "CAB-sem_test#20000", "CAB-sem_test#40000", "SkinnedMeshRenderer",
                "CAB-sem_test#60000", "Body", testMatrix, "CAB-sem_test#30000", 95));
            batch2.CompositeAssetParts.Add(new SemanticCompositeAssetPartRelation(
                "comp#1", 1, "CAB-sem_test#20001", "CAB-sem_test#40001", "MeshRenderer",
                "CAB-sem_test#60001", "Prop", null, "CAB-sem_test#30001", 85));
            batch1.RigBoneHashes.Add(new SemanticRigBoneHashEntry("CAB-sem_test#70003", "CAB-sem_test#70002", "CAB-sem_test#20000", "grp#1", 123456u));
            batch2.ClipBoneHashes.Add(new SemanticClipBoneHashEntry("CAB-sem_test#80001", 123456u, 1));

            using (var session = cache.BeginSemanticStagingSession(projectDir, signature))
            {
                session.FlushBatch(batch1, clearBatch: true);
                session.FlushBatch(batch2, clearBatch: true);
                Assert.Equal(2, session.FlushCount);
                Assert.Equal(edgeCount, session.StagedAssetEdgesCount);
                Assert.Equal(meshMatCount, session.StagedMeshMaterialsCount);
                Assert.Equal(matTexCount, session.StagedMaterialTexturesCount);
                Assert.Equal(rendererCount, session.StagedMeshRenderersCount);
                Assert.Equal(1, session.StagedModelGroupsCount);
                Assert.Equal(2, session.StagedModelGroupMeshesCount);
                Assert.Equal(1, session.StagedMaterialCachesCount);
                Assert.Equal(1, session.StagedCompositeAssetsCount);
                Assert.Equal(2, session.StagedCompositeAssetPartsCount);
                Assert.Equal(1, session.StagedRigBoneHashesCount);
                Assert.Equal(1, session.StagedClipBoneHashesCount);
                Assert.True(session.Commit(progress: null, replaceExisting: true));
            }

            Assert.True(cache.HasSemanticRelations(projectDir, signature));
            var loadedMeshMats = cache.LoadMeshMaterialAssetIds(projectDir, signature, "CAB-sem_test#20000");
            Assert.NotEmpty(loadedMeshMats);
            var loadedTexSlots = cache.LoadMaterialTextureSlots(projectDir, signature, "CAB-sem_test#30000");
            Assert.Single(loadedTexSlots);
            Assert.Equal("_BaseColorMap", loadedTexSlots[0].SlotName);
            var loadedRenderers = cache.LoadMeshRendererAssetIds(projectDir, signature, "CAB-sem_test#20000");
            Assert.Equal(21, loadedRenderers.Count); // indices 0, 20, ..., 400 => 21 rows

            var loadedGroupMeshes = cache.LoadModelGroupMeshes(projectDir, signature, "grp#1");
            Assert.Equal(2, loadedGroupMeshes.Count);
            Assert.NotNull(loadedGroupMeshes[0].TransformMatrix);
            Assert.Equal(testMatrix, loadedGroupMeshes[0].TransformMatrix);
            Assert.Null(loadedGroupMeshes[1].TransformMatrix);

            var loadedMatCache = cache.LoadMaterialCacheEntry(projectDir, signature, "CAB-sem_test#30000");
            Assert.NotNull(loadedMatCache);
            Assert.Equal("Mat_Hero", loadedMatCache!.MaterialName);
            Assert.Equal("HDRP/Lit", loadedMatCache.ShaderName);
            Assert.Equal(0.75f, loadedMatCache.BaseColorR, 4);

            var loadedComposite = cache.LoadCompositeAssetWithParts(projectDir, signature, "comp#1");
            Assert.NotNull(loadedComposite);
            Assert.Equal(2, loadedComposite!.Parts.Count);
            Assert.Equal(testMatrix, loadedComposite.Parts[0].TransformMatrix);
            Assert.Null(loadedComposite.Parts[1].TransformMatrix);

            var loadedAnimTargets = cache.LoadAnimationClipTargets(projectDir, signature, "CAB-sem_test#80001");
            Assert.NotEmpty(loadedAnimTargets);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Foco 4: Scene3DShaderAssetSession.TryPrepareMaterialBatch deduplication
    // =========================================================================

    [Fact]
    public void TryPrepareMaterialBatch_DeduplicatesRequestsAndReportsEveryRequestIndex()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        using var session = new Scene3DShaderAssetSession(manager, _ => null);
        var cache = new ShaderPreviewSceneCache();

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "SyntheticBatch",
            Items = new List<Scene3DRenderItem>
            {
                new() { Name = "A", SourceFileName = "CAB-missing", MaterialSourceFileName = "CAB-missing", MaterialPathId = 1001, MeshIndex = 0 },
                new() { Name = "B_dup_of_A", SourceFileName = "CAB-missing", MaterialSourceFileName = "CAB-missing", MaterialPathId = 1001, MeshIndex = 0 },
                new() { Name = "C_dup_of_A", SourceFileName = "CAB-missing", MaterialSourceFileName = "CAB-missing", MaterialPathId = 1001, MeshIndex = 0 },
                new() { Name = "D_distinct", SourceFileName = "CAB-missing", MaterialSourceFileName = "CAB-missing", MaterialPathId = 1002, MeshIndex = 0 }
            },
            UniqueMeshes = new List<Scene3DUniqueMesh> { new() { MeshIndex = 0 } }
        };

        var requests = new Scene3DShaderMaterialBatchRequest[snapshot.Items.Count];
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            requests[i] = new Scene3DShaderMaterialBatchRequest(i, snapshot.Items[i], Scene3DShaderPrepareOptions.Default);
        }

        var completedIndices = new bool[requests.Length];
        session.TryPrepareMaterialBatch(
            snapshot,
            requests,
            cache,
            (reqIdx, _, ex) =>
            {
                Assert.Null(ex);
                completedIndices[reqIdx] = true;
            },
            CancellationToken.None,
            maxDegreeOfParallelism: 4);

        // Every request index (including duplicates) receives its completion callback,
        // while MissingMaterialCount only increments ONCE per unique deduplicated material (2, not 4!).
        Assert.All(completedIndices, Assert.True);
        Assert.Equal(2, session.MissingMaterialCount);
    }

    // =========================================================================
    // Synthetic Binary Builders
    // =========================================================================

    private static SerializedFile CreateSyntheticSerializedFile(string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = new AssetsManager();
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.version = version;
        return sf;
    }

    private static byte[] BuildSyntheticMaterial2022Binary(
        string name,
        int shaderFileId,
        long shaderPathId,
        int validKeywordCount,
        int invalidKeywordCount,
        int stringTagCount,
        int disabledPassCount,
        int intCount,
        int floatCount)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteAlignedString(bw, name);
        bw.Write(shaderFileId);
        bw.Write(shaderPathId);

        // 2021.3+ m_ValidKeywords + m_InvalidKeywords
        bw.Write(validKeywordCount);
        for (int i = 0; i < validKeywordCount; i++) WriteAlignedString(bw, $"_KEYWORD_VALID_{i}");
        bw.Write(invalidKeywordCount);
        for (int i = 0; i < invalidKeywordCount; i++) WriteAlignedString(bw, $"_KEYWORD_INVALID_{i}");

        bw.Write(4u); // m_LightmapFlags
        bw.Write(true); // m_EnableInstancingVariants
        bw.Write(false); // m_DoubleSidedGI
        Align4(bw);
        bw.Write(2000); // m_CustomRenderQueue

        bw.Write(stringTagCount);
        for (int i = 0; i < stringTagCount; i++)
        {
            WriteAlignedString(bw, $"RenderType_{i}");
            WriteAlignedString(bw, $"Opaque_{i}");
        }

        bw.Write(disabledPassCount);
        for (int i = 0; i < disabledPassCount; i++) WriteAlignedString(bw, $"Pass_{i}");

        // UnityPropertySheet: m_TexEnvs
        bw.Write(2);
        WriteAlignedString(bw, "_BaseColorMap");
        bw.Write(2); bw.Write(900001L); // PPtr<Texture>
        bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
        WriteAlignedString(bw, "_NormalMap");
        bw.Write(2); bw.Write(900002L);
        bw.Write(2f); bw.Write(2f); bw.Write(0.5f); bw.Write(0.25f);

        // m_Ints (2021+)
        bw.Write(intCount);
        for (int i = 0; i < intCount; i++)
        {
            WriteAlignedString(bw, $"_IntParam_{i}");
            bw.Write(i);
        }

        // m_Floats
        bw.Write(floatCount);
        for (int i = 0; i < floatCount; i++)
        {
            WriteAlignedString(bw, $"_FloatParam_{i}");
            bw.Write(i * 0.1f);
        }

        // m_Colors
        bw.Write(2);
        WriteAlignedString(bw, "_BaseColor");
        bw.Write(0.8f); bw.Write(0.4f); bw.Write(0.2f); bw.Write(1.0f);
        WriteAlignedString(bw, "_EmissionColor");
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f);

        // 2020+ m_BuildTextureStacks
        bw.Write(0);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticAnimationClip2022Binary(
        string name,
        int streamedUints,
        int denseFloats,
        int constantFloats,
        uint[] bindingPaths)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteAlignedString(bw, name);
        bw.Write(false); // m_Legacy
        bw.Write(false); // m_Compressed
        bw.Write(true);  // m_UseHighQualityCurve
        Align4(bw);

        // 7 empty legacy/PPtr curve counts (R, CR, Euler, Pos, Scale, Float, PPtr)
        for (int c = 0; c < 7; c++) bw.Write(0);

        bw.Write(30f); // m_SampleRate
        bw.Write(2);   // m_WrapMode
        for (int b = 0; b < 6; b++) bw.Write(0f); // m_Bounds (AABB = 24B)

        bw.Write(0u); // m_MuscleClipSize

        // ClipMuscleConstant (Unity 5.5+):
        // HumanPose: m_RootX(40B) + LookAtPos(12B) + LookAtWeight(16B) = 68B
        bw.Write(new byte[68]);
        bw.Write(1); // 1 HumanGoal (64B)
        bw.Write(new byte[64]);
        // Left & Right HandPose (each: 40B + float[4] + 16B)
        for (int h = 0; h < 2; h++)
        {
            bw.Write(new byte[40]);
            bw.Write(4);
            for (int d = 0; d < 4; d++) bw.Write(0f);
            bw.Write(new byte[16]);
        }
        // m_DoFArray (float[12]) + m_TDoFArray (Vec3[2])
        bw.Write(12);
        for (int d = 0; d < 12; d++) bw.Write(0f);
        bw.Write(2);
        bw.Write(new byte[2 * 12]);

        // StartX, StopX, LeftFootStartX, RightFootStartX (160B) + AverageSpeed (12B)
        bw.Write(new byte[172]);

        // Clip: StreamedClip (uint[streamedUints] + curveCount)
        bw.Write(streamedUints);
        bw.Write(new byte[streamedUints * 4]);
        bw.Write(64u);
        // DenseClip (16B + float[denseFloats])
        bw.Write(new byte[16]);
        bw.Write(denseFloats);
        bw.Write(new byte[denseFloats * 4]);
        // ConstantClip (float[constantFloats])
        bw.Write(constantFloats);
        bw.Write(new byte[constantFloats * 4]);

        // 6 floats (24B) + m_IndexArray (int[32]) + ValueDelta[8] (64B) + RefPose (float[8]) + 11 bools + align
        bw.Write(new byte[24]);
        bw.Write(32);
        bw.Write(new byte[32 * 4]);
        bw.Write(8);
        bw.Write(new byte[8 * 8]);
        bw.Write(8);
        bw.Write(new byte[8 * 4]);
        bw.Write(new byte[11]);
        Align4(bw);

        // m_ClipBindingConstant: genericBindings[] + pptrCurveMapping[]
        bw.Write(bindingPaths.Length);
        for (int i = 0; i < bindingPaths.Length; i++)
        {
            bw.Write(bindingPaths[i]); // path
            bw.Write(1u);              // attribute (Position)
            bw.Write(0); bw.Write(0L); // script PPtr
            bw.Write((int)ClassIDType.Transform); // typeID (5.6+ = int32)
            bw.Write((byte)0);         // customType
            bw.Write((byte)0);         // isPPtrCurve
            bw.Write((byte)0);         // isIntCurve (2022.1+)
            bw.Write((byte)0);         // isSerializeReferenceCurve (2022.2+)
        }
        bw.Write(0); // pptrCurveMapping

        // m_HasGenericRootTransform + m_HasMotionFloatCurves + align + m_Events(0)
        bw.Write(false);
        bw.Write(false);
        Align4(bw);
        bw.Write(0);
        return ms.ToArray();
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        long rem = bw.BaseStream.Position & 3;
        if (rem != 0)
        {
            bw.Write(new byte[4 - rem]);
        }
    }
}

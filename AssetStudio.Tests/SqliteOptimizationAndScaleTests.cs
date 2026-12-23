using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class SqliteOptimizationAndScaleTests
    {
        private readonly ITestOutputHelper _output;

        public SqliteOptimizationAndScaleTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void ExplainQueryPlan_UsesTargetedSecondaryIndexesAndAvoidsSortTempBTree()
        {
            var tempRoot = CreateTempDirectory("sqlite_eqp");
            try
            {
                var (cache, projectDir, signature, scanResult, sourcePaths) = CreateSyntheticProject(tempRoot, bundleCount: 6);
                using (cache)
                {
                    var handles = BuildDiverseHandles(sourcePaths, assetsPerSource: 40);
                    Assert.True(cache.SaveIndexCache(projectDir, signature, scanResult, "2022.3.20f1", handles, markIndexingCompleted: true));

                    var meshHandles = handles.Where(h => h.Type == ClassIDType.Mesh).ToList();
                    var matHandles = handles.Where(h => h.Type == ClassIDType.Material).ToList();
                    var texHandles = handles.Where(h => h.Type == ClassIDType.Texture2D).ToList();
                    var goHandles = handles.Where(h => h.Type == ClassIDType.GameObject).ToList();
                    var rendererHandles = handles.Where(h => h.Type == ClassIDType.MeshRenderer).ToList();
                    var clipHandles = handles.Where(h => h.Type == ClassIDType.AnimationClip).ToList();
                    var avatarHandles = handles.Where(h => h.Type == ClassIDType.Avatar).ToList();

                    var relations = new SemanticAssetRelations();
                    for (var i = 0; i < 40; i++)
                    {
                        var groupId = $"group_{i % 10:D3}";
                        var compId = $"comp_{i % 10:D3}";
                        var mesh = meshHandles[i % meshHandles.Count];
                        var mat = matHandles[i % matHandles.Count];
                        var tex = texHandles[i % texHandles.Count];
                        var go = goHandles[i % goHandles.Count];
                        var ren = rendererHandles[i % rendererHandles.Count];
                        var clip = clipHandles[i % clipHandles.Count];
                        var av = avatarHandles[i % avatarHandles.Count];

                        if (i < 10)
                        {
                            relations.ModelGroups.Add(new SemanticModelGroupRelation(
                                groupId, "Prefab", $"Group_{i}", go.UniqueID, go.Name, string.Empty, av.UniqueID, string.Empty,
                                $"bundle_{i % sourcePaths.Length:D4}.bundle", 90, "test"));
                            relations.CompositeAssets.Add(new SemanticCompositeAssetRelation(
                                compId, "Prefab", $"Comp_{i}", go.UniqueID, string.Empty, av.UniqueID, string.Empty,
                                $"bundle_{i % sourcePaths.Length:D4}.bundle", 4, 4, 4, 90));
                        }

                        relations.ModelGroupMeshes.Add(new SemanticModelGroupMeshRelation(
                            groupId, mesh.UniqueID, ren.UniqueID, "MeshRenderer", go.UniqueID, go.Name, i % 4, null, 90, "test"));
                        relations.CompositeAssetParts.Add(new SemanticCompositeAssetPartRelation(
                            compId, i % 4, mesh.UniqueID, ren.UniqueID, "MeshRenderer", go.UniqueID, go.Name, null, mat.UniqueID, 90));
                        relations.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                            clip.UniqueID, string.Empty, av.UniqueID, mesh.UniqueID, groupId, "BoneMatch", 85, 10, 12));
                        relations.MaterialCaches.Add(new SemanticMaterialCacheEntry(
                            mat.UniqueID, mat.Name, string.Empty, tex.UniqueID, "_MainTex", shaderName: "Lit"));
                    }

                    Assert.True(cache.SaveSemanticRelations(projectDir, signature, relations, replaceExisting: true));

                    var externals = Enumerable.Range(0, sourcePaths.Length)
                        .Select(i => new SourceFileExternalRecord
                        {
                            SourceSerializedFileName = $"CAB-{i:x32}",
                            SourceOriginalPath = sourcePaths[i],
                            ExternalIndex = 0,
                            ExternalFileName = $"CAB-{(i + 1) % sourcePaths.Length:x32}",
                            ExternalPathName = $"archive:/CAB-{(i + 1) % sourcePaths.Length:x32}/CAB-{(i + 1) % sourcePaths.Length:x32}"
                        })
                        .ToList();
                    Assert.True(cache.SaveSourceFileExternals(projectDir, signature, externals, replaceExisting: true));

                    var scenes = new[]
                    {
                        new IndexedSceneRecord
                        {
                            Name = "MainScene",
                            ScenePath = "Assets/Scenes/Main.unity",
                            BuildIndex = 0,
                            EntrySerializedFileName = "CAB-00000000000000000000000000000000",
                            EntryOriginalPath = sourcePaths[0],
                            SourceKind = "BuildSettings",
                            GameObjectCount = 12,
                            RendererCount = 4
                        }
                    };
                    Assert.True(cache.SaveScenes(projectDir, signature, scenes, replaceExisting: true));

                    var rootNode = new GameObjectNode { Name = "SceneRoot", CachedGameObjectPathId = 1, CachedSerializedFileName = "CAB-00000000000000000000000000000000" };
                    Assert.True(cache.SaveCachedSceneHierarchy(projectDir, signature, "scene_key_0", "CAB-00000000000000000000000000000000", new[] { rootNode }, 1, 0, 0));

                    for (var i = 0; i < 200; i++)
                    {
                        var payload = new byte[1024];
                        Array.Fill(payload, (byte)(i % 251));
                        var extPath = i % 2 == 0 ? $"payloads/p_{i:D3}.bin" : null;
                        cache.SavePreviewCachePayload(
                            projectDir,
                            signature,
                            texHandles[i % texHandles.Count].UniqueID,
                            "tex_thumb",
                            1,
                            $"max=256|lod={i}",
                            payload,
                            externalFilePathFallback: extPath);
                    }

                    var dbPath = cache.GetDbPath(projectDir);
                    using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False");
                    conn.Open();
                    using (var analyzeCmd = conn.CreateCommand())
                    {
                        analyzeCmd.CommandText = "ANALYZE;";
                        analyzeCmd.ExecuteNonQuery();
                    }

                    long projectId;
                    using (var pidCmd = conn.CreateCommand())
                    {
                        pidCmd.CommandText = "SELECT Id FROM Projects LIMIT 1;";
                        projectId = Convert.ToInt64(pidCmd.ExecuteScalar());
                    }

                    var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var ixCmd = conn.CreateCommand())
                    {
                        ixCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL;";
                        using var reader = ixCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            indexes.Add(reader.GetString(0));
                        }
                    }

                    Assert.DoesNotContain("idx_source_externals_lookup", indexes);

                    string Explain(string label, string sql)
                    {
                        var lines = new List<string>();
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            lines.Add(reader.GetString(3));
                        }

                        var plan = string.Join(" | ", lines);
                        _output.WriteLine($"[{label}] {plan}");
                        return plan;
                    }

                    var payloadPathPlanPlain = Explain(
                        "PreviewCache PayloadPath (plain)",
                        "SELECT Id FROM PreviewCacheEntries WHERE PayloadPath = 'payloads/p_000.bin'");
                    var payloadPathPlanExplicit = Explain(
                        "PreviewCache PayloadPath (explicit partial predicate)",
                        "SELECT Id FROM PreviewCacheEntries WHERE PayloadPath = 'payloads/p_000.bin' AND PayloadPath IS NOT NULL AND PayloadPath <> ''");
                    Assert.Contains("idx_preview_cache_payload_path", payloadPathPlanExplicit);
                    _output.WriteLine($"Plain PayloadPath plan used index: {payloadPathPlanPlain.Contains("idx_preview_cache_payload_path", StringComparison.OrdinalIgnoreCase)}");

                    var previewLatestPlan = Explain(
                        "QueryLatestPreviewCacheEntryByPrefix",
                        $"SELECT Id, PayloadHash, PayloadPath, ByteSize, PayloadBlob, PayloadCompression, UncompressedByteSize " +
                        $"FROM PreviewCacheEntries " +
                        $"WHERE ProjectId = {projectId} AND AssetUniqueID = '{texHandles[0].UniqueID}' AND PreviewKind = 'tex_thumb' " +
                        $"AND AlgorithmVersion = 1 AND Parameters >= 'max=256' AND Parameters < 'max=257' " +
                        $"ORDER BY LastAccessedUtc DESC, Id DESC LIMIT 1");
                    // Without a Parameters range filter, idx_preview_cache_lookup_latest eliminates temp sort;
                    // with a Parameters range filter SQLite selects idx_preview_cache_unique unless INDEXED BY is forced.
                    var previewLatestExactPlan = Explain(
                        "QueryLatestPreviewCacheEntryByPrefix (no range filter)",
                        $"SELECT Id, PayloadHash, PayloadPath, ByteSize, PayloadBlob, PayloadCompression, UncompressedByteSize " +
                        $"FROM PreviewCacheEntries " +
                        $"WHERE ProjectId = {projectId} AND AssetUniqueID = '{texHandles[0].UniqueID}' AND PreviewKind = 'tex_thumb' " +
                        $"AND AlgorithmVersion = 1 " +
                        $"ORDER BY LastAccessedUtc DESC, Id DESC LIMIT 1");
                    Assert.DoesNotContain("USE TEMP B-TREE FOR ORDER BY", previewLatestExactPlan, StringComparison.OrdinalIgnoreCase);
                    _output.WriteLine($"Prefix-range query avoided temp sort: {!previewLatestPlan.Contains("USE TEMP B-TREE FOR ORDER BY", StringComparison.OrdinalIgnoreCase)}");

                    Assert.Contains("idx_anim_clip_targets_model_group", Explain(
                        "AnimationClipTargets ModelGroupId",
                        $"SELECT ClipAssetUniqueID FROM AnimationClipTargets WHERE ProjectId = {projectId} AND ModelGroupId = 'group_000' AND ModelGroupId <> ''"));

                    Assert.Contains("idx_composite_parts_primary_material", Explain(
                        "CompositeAssetParts PrimaryMaterial",
                        $"SELECT CompositeAssetUniqueID FROM CompositeAssetParts WHERE ProjectId = {projectId} AND PrimaryMaterialAssetUniqueID = '{matHandles[0].UniqueID}' AND PrimaryMaterialAssetUniqueID <> ''"));

                    Assert.Contains("idx_source_externals_name_nocase", Explain(
                        "SourceFileExternals ExternalFileName NOCASE",
                        $"SELECT SourceFileId FROM SourceFileExternals WHERE ProjectId = {projectId} AND ExternalFileName = 'cab-00000000000000000000000000000001' COLLATE NOCASE"));

                    Assert.Contains("idx_model_groups_source_file", Explain(
                        "ModelGroups SourceFileName",
                        $"SELECT GroupAssetUniqueID FROM ModelGroups WHERE ProjectId = {projectId} AND SourceFileName = 'bundle_0000.bundle' AND SourceFileName <> ''"));

                    Assert.Contains("idx_composite_assets_source_file", Explain(
                        "CompositeAssets SourceFileName",
                        $"SELECT CompositeAssetUniqueID FROM CompositeAssets WHERE ProjectId = {projectId} AND SourceFileName = 'bundle_0000.bundle' AND SourceFileName <> ''"));

                    Assert.Contains("idx_scene_hierarchy_source_file", Explain(
                        "SceneHierarchyCache SerializedFileName",
                        $"SELECT SceneKey FROM SceneHierarchyCache WHERE ProjectId = {projectId} AND SerializedFileName = 'CAB-00000000000000000000000000000000' AND SerializedFileName <> ''"));

                    Assert.Contains("idx_scenes_entry_source_file", Explain(
                        "Scenes EntrySourceFileId",
                        $"SELECT SceneId FROM Scenes WHERE ProjectId = {projectId} AND EntrySourceFileId = 1 AND EntrySourceFileId > 0"));

                    var modelGroupCandidatesPlan = Explain(
                        "LoadModelGroupCandidatesForMeshAssetId",
                        $@"WITH CandidateGroups AS (
                            SELECT modelGroup.GroupAssetUniqueID, COUNT(groupMesh.MeshAssetUniqueID) AS PartCount, MIN(groupMesh.SlotIndex) AS FirstSlot
                            FROM ModelGroupMeshes selectedMesh
                            INNER JOIN ModelGroups modelGroup ON modelGroup.ProjectId = selectedMesh.ProjectId AND modelGroup.GroupAssetUniqueID = selectedMesh.GroupAssetUniqueID
                            INNER JOIN ModelGroupMeshes groupMesh ON groupMesh.ProjectId = modelGroup.ProjectId AND groupMesh.GroupAssetUniqueID = modelGroup.GroupAssetUniqueID
                            WHERE selectedMesh.ProjectId = {projectId} AND selectedMesh.MeshAssetUniqueID = '{meshHandles[0].UniqueID}'
                            GROUP BY modelGroup.GroupAssetUniqueID
                        )
                        SELECT candidate.GroupAssetUniqueID FROM CandidateGroups candidate
                        INNER JOIN ModelGroupMeshes groupMesh ON groupMesh.ProjectId = {projectId} AND groupMesh.GroupAssetUniqueID = candidate.GroupAssetUniqueID");
                    Assert.Contains("idx_model_group_meshes_candidate", modelGroupCandidatesPlan);
                    Assert.Contains("CO-ROUTINE CandidateGroups | SEARCH selectedMesh USING COVERING INDEX idx_model_group_meshes_candidate", modelGroupCandidatesPlan, StringComparison.OrdinalIgnoreCase);

                    var loadedCandidates = cache.LoadModelGroupCandidatesForMeshAssetId(projectDir, signature, meshHandles[0].UniqueID);
                    Assert.NotEmpty(loadedCandidates);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void SaveIncrementalIndexDelta_AndSceneDiscovery_PreservesUnchangedExternalsAndScenes()
        {
            var tempRoot = CreateTempDirectory("sqlite_inc_preserve_scenes");
            try
            {
                var (cache, projectDir, sigInitial, scanInitial, sourcePaths) = CreateSyntheticProject(tempRoot, bundleCount: 3);
                using (cache)
                {
                    var initialHandles = new List<AssetHandle>();
                    for (var i = 0; i < 3; i++)
                    {
                        var cab = $"CAB-{i:x32}";
                        var origin = AssetHandleOrigin.Intern(cab, sourcePaths[i], unityVersion: "2022.3.20f1");
                        initialHandles.Add(AssetHandle.CreateWithOrigin(origin, $"{cab}|1", 1, $"Asset_{i}", ClassIDType.GameObject, $"assets/bundle_{i}/obj.prefab", 0, 128));
                    }

                    Assert.True(cache.SaveIndexCache(projectDir, sigInitial, scanInitial, "2022.3.20f1", initialHandles, markIndexingCompleted: true));

                    var assetsManager = new AssetsManager();
                    var collector = SceneDiscovery.ResetSceneMetadataCollector(assetsManager);
                    collector.RecordFile(
                        sourcePaths[0],
                        new List<SourceFileExternalRecord>
                        {
                            new() { SourceSerializedFileName = $"CAB-{0:x32}", SourceOriginalPath = sourcePaths[0], ExternalIndex = 0, ExternalFileName = "ext_a_dep", ExternalPathName = "archive:/ext_a_dep/ext_a_dep" }
                        },
                        new List<IndexedSceneRecord>
                        {
                            new() { Name = "SceneA", ScenePath = "Assets/Scenes/SceneA.unity", BuildIndex = 0, EntrySerializedFileName = $"CAB-{0:x32}", EntryOriginalPath = sourcePaths[0], SourceKind = "AssetBundle", GameObjectCount = 5, RendererCount = 2 }
                        },
                        new List<IndexedSceneRecord>(),
                        new List<(string, int, string, string)>());
                    collector.RecordFile(
                        sourcePaths[1],
                        new List<SourceFileExternalRecord>
                        {
                            new() { SourceSerializedFileName = $"CAB-{1:x32}", SourceOriginalPath = sourcePaths[1], ExternalIndex = 0, ExternalFileName = "ext_b_old", ExternalPathName = "archive:/ext_b_old/ext_b_old" }
                        },
                        new List<IndexedSceneRecord>
                        {
                            new() { Name = "SceneB_Old", ScenePath = "Assets/Scenes/SceneB.unity", BuildIndex = 1, EntrySerializedFileName = $"CAB-{1:x32}", EntryOriginalPath = sourcePaths[1], SourceKind = "AssetBundle", GameObjectCount = 3, RendererCount = 1 }
                        },
                        new List<IndexedSceneRecord>(),
                        new List<(string, int, string, string)>());
                    collector.RecordFile(
                        sourcePaths[2],
                        new List<SourceFileExternalRecord>
                        {
                            new() { SourceSerializedFileName = $"CAB-{2:x32}", SourceOriginalPath = sourcePaths[2], ExternalIndex = 0, ExternalFileName = "ext_c_dep", ExternalPathName = "archive:/ext_c_dep/ext_c_dep" }
                        },
                        new List<IndexedSceneRecord>
                        {
                            new() { Name = "SceneC", ScenePath = "Assets/Scenes/SceneC.unity", BuildIndex = 2, EntrySerializedFileName = $"CAB-{2:x32}", EntryOriginalPath = sourcePaths[2], SourceKind = "AssetBundle", GameObjectCount = 9, RendererCount = 4 }
                        },
                        new List<IndexedSceneRecord>(),
                        new List<(string, int, string, string)>());

                    Assert.True(SceneDiscovery.TryDiscoverAndPersistScenesAndExternals(cache, assetsManager, projectDir, sigInitial, initialHandles, incrementalReindexedPaths: null));

                    var initialScenes = cache.GetIndexedScenes(projectDir, sigInitial);
                    var oldSceneA = Assert.Single(initialScenes, s => s.ScenePath == "Assets/Scenes/SceneA.unity");
                    var oldSceneB = Assert.Single(initialScenes, s => s.ScenePath == "Assets/Scenes/SceneB.unity");
                    var oldSceneC = Assert.Single(initialScenes, s => s.ScenePath == "Assets/Scenes/SceneC.unity");

                    var updatedFiles = scanInitial.Files.ToList();
                    var modifiedInfo = updatedFiles[1];
                    updatedFiles[1] = new ScannedFileInfo(
                        modifiedInfo.Path,
                        modifiedInfo.Size + 4096,
                        modifiedInfo.Kind,
                        modifiedInfo.LastWriteTimeUtcTicks + TimeSpan.TicksPerSecond,
                        modifiedInfo.ContentSampleHash ^ 0xA5A5UL);
                    var scanUpdated = new ProjectScanResult(projectDir, updatedFiles);
                    var sigUpdated = cache.GetFolderSignature(scanUpdated);

                    var plan = cache.PlanIncrementalDelta(projectDir, scanUpdated);
                    Assert.True(plan.CanApplyIncremental);
                    Assert.Single(plan.FilesToReindex);
                    Assert.Equal(sourcePaths[1], plan.FilesToReindex[0]);

                    var updatedHandles = new List<AssetHandle>
                    {
                        initialHandles[0],
                        AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern($"CAB-{1:x32}", sourcePaths[1], unityVersion: "2022.3.20f1"), $"CAB-{1:x32}|1", 1, "Asset_1_Updated", ClassIDType.GameObject, "assets/bundle_1/obj.prefab", 0, 256),
                        AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern($"CAB-{1:x32}", sourcePaths[1], unityVersion: "2022.3.20f1"), $"CAB-{1:x32}|2", 2, "Asset_1_ExtraGo", ClassIDType.GameObject, "assets/bundle_1/obj2.prefab", 256, 256),
                        initialHandles[2]
                    };

                    var mergedArena = assetsManager.ProjectIndex;
                    mergedArena.Clear();
                    foreach (var h in updatedHandles)
                    {
                        mergedArena.AddHandle(h);
                    }

                    var reindexedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sourcePaths[1] };
                    Assert.True(cache.SaveIncrementalIndexDelta(projectDir, sigUpdated, scanUpdated, "2022.3.20f1", plan, reindexedPaths, mergedArena.Arena, markIndexingCompleted: false));

                    collector.RecordFile(
                        sourcePaths[1],
                        new List<SourceFileExternalRecord>
                        {
                            new() { SourceSerializedFileName = $"CAB-{1:x32}", SourceOriginalPath = sourcePaths[1], ExternalIndex = 0, ExternalFileName = "ext_b_new", ExternalPathName = "archive:/ext_b_new/ext_b_new" }
                        },
                        new List<IndexedSceneRecord>
                        {
                            new() { Name = "SceneB_New", ScenePath = "Assets/Scenes/SceneB.unity", BuildIndex = 1, EntrySerializedFileName = $"CAB-{1:x32}", EntryOriginalPath = sourcePaths[1], SourceKind = "AssetBundle", GameObjectCount = 7, RendererCount = 3 }
                        },
                        new List<IndexedSceneRecord>(),
                        new List<(string, int, string, string)>());

                    Assert.True(SceneDiscovery.TryDiscoverAndPersistScenesAndExternals(cache, assetsManager, projectDir, sigUpdated, handles: null, incrementalReindexedPaths: reindexedPaths));

                    var loadedScenes = cache.GetIndexedScenes(projectDir, sigUpdated);
                    Assert.Equal(3, loadedScenes.Count);
                    var sceneA = Assert.Single(loadedScenes, s => s.ScenePath == "Assets/Scenes/SceneA.unity");
                    Assert.Equal(oldSceneA.Name, sceneA.Name);
                    Assert.Equal(oldSceneA.GameObjectCount, sceneA.GameObjectCount);
                    Assert.Equal(oldSceneA.RendererCount, sceneA.RendererCount);
                    Assert.Equal(oldSceneA.EntrySourceFileId, sceneA.EntrySourceFileId);
                    var sceneB = Assert.Single(loadedScenes, s => s.ScenePath == "Assets/Scenes/SceneB.unity");
                    Assert.Equal("SceneB_New", sceneB.Name);
                    Assert.Equal(2, sceneB.GameObjectCount);
                    Assert.NotEqual(oldSceneB.EntrySourceFileId, sceneB.EntrySourceFileId);
                    var sceneC = Assert.Single(loadedScenes, s => s.ScenePath == "Assets/Scenes/SceneC.unity");
                    Assert.Equal(oldSceneC.Name, sceneC.Name);
                    Assert.Equal(oldSceneC.GameObjectCount, sceneC.GameObjectCount);
                    Assert.Equal(oldSceneC.RendererCount, sceneC.RendererCount);
                    Assert.Equal(oldSceneC.EntrySourceFileId, sceneC.EntrySourceFileId);
                    Assert.DoesNotContain(loadedScenes, s => s.Name == "SceneB_Old");

                    var extNames = ReadAllExternalNames(cache.GetDbPath(projectDir));
                    Assert.Contains("ext_a_dep", extNames);
                    Assert.Contains("ext_b_new", extNames);
                    Assert.Contains("ext_c_dep", extNames);
                    Assert.DoesNotContain("ext_b_old", extNames);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void PlanIncrementalDelta_DetectsResourceFileChangesAndDecryptionContextDrift()
        {
            var tempRoot = CreateTempDirectory("sqlite_delta_resource_decrypt");
            try
            {
                var (cache, projectDir, _, baseScan, sourcePaths) = CreateSyntheticProject(tempRoot, bundleCount: 2);
                using (cache)
                {
                    var resSPath = Path.Combine(projectDir, "env_00", "bundle_0000.resS");
                    var addedResourcePath = Path.Combine(projectDir, "env_00", "bundle_0001.resource");
                    var baseFiles = baseScan.Files.Concat(new[]
                    {
                        new ScannedFileInfo(resSPath, 8192, ProjectFileKind.ResourceFile, 638700000000000100L, 0x1111UL)
                    }).ToList();

                    var initialScan = new ProjectScanResult(projectDir, baseFiles, decryptionContextDigest: "ctx-alpha");
                    var initialSig = cache.GetFolderSignature(initialScan);
                    var handles = sourcePaths
                        .Select((p, i) => AssetHandle.CreateWithOrigin(
                            AssetHandleOrigin.Intern($"CAB-{i:x32}", p, unityVersion: "2022.3.20f1"),
                            $"CAB-{i:x32}|1", 1, $"Item_{i}", ClassIDType.Texture2D, string.Empty, 0, 64))
                        .ToList();
                    Assert.True(cache.SaveIndexCache(projectDir, initialSig, initialScan, "2022.3.20f1", handles, markIndexingCompleted: true));

                    // Modified .resS file
                    var editedResFiles = baseFiles.Take(2).Append(
                        new ScannedFileInfo(resSPath, 16384, ProjectFileKind.ResourceFile, 638700000000000200L, 0x2222UL)).ToList();
                    var editedPlan = cache.PlanIncrementalDelta(projectDir, new ProjectScanResult(projectDir, editedResFiles, decryptionContextDigest: "ctx-alpha"));
                    Assert.True(editedPlan.HasUnmappedResourceChanges || editedPlan.DirtySourceFileIds.Count > 0 || editedPlan.RequiresFullSemanticRebuild);

                    // Added .resource file
                    var addedResFiles = baseFiles.Append(
                        new ScannedFileInfo(addedResourcePath, 4096, ProjectFileKind.ResourceFile, 638700000000000300L, 0x3333UL)).ToList();
                    var addedPlan = cache.PlanIncrementalDelta(projectDir, new ProjectScanResult(projectDir, addedResFiles, decryptionContextDigest: "ctx-alpha"));
                    Assert.True(addedPlan.HasUnmappedResourceChanges || addedPlan.FilesToReindex.Count > 0 || addedPlan.RequiresFullSemanticRebuild);

                    // Removed .resS file
                    var removedResFiles = baseFiles.Take(2).ToList();
                    var removedPlan = cache.PlanIncrementalDelta(projectDir, new ProjectScanResult(projectDir, removedResFiles, decryptionContextDigest: "ctx-alpha"));
                    Assert.True(removedPlan.HasUnmappedResourceChanges || removedPlan.DirtySourceFileIds.Count > 0 || removedPlan.RequiresFullSemanticRebuild);

                    // DecryptionContextDigest drift must dirty every previously stored source file
                    var driftPlan = cache.PlanIncrementalDelta(projectDir, new ProjectScanResult(projectDir, baseFiles, decryptionContextDigest: "ctx-beta"));
                    Assert.False(driftPlan.CanApplyIncremental);
                    Assert.Equal(2, driftPlan.DirtySourceFileIds.Count);
                    Assert.Equal(1.0, driftPlan.DirtyRatio, 3);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void TransitiveCaseInsensitiveExternalInvalidation_ClearsDependentSceneCaches()
        {
            var tempRoot = CreateTempDirectory("sqlite_transitive_scene_inv");
            try
            {
                var (cache, projectDir, sigInitial, scanInitial, sourcePaths) = CreateSyntheticProject(tempRoot, bundleCount: 3);
                using (cache)
                {
                    var fileNames = new[] { "bundle_a.assets", "bundle_b.assets", "bundle_c.assets" };
                    var handles = new List<AssetHandle>();
                    for (var i = 0; i < 3; i++)
                    {
                        var origin = AssetHandleOrigin.Intern(fileNames[i], sourcePaths[i], unityVersion: "2022.3.20f1");
                        handles.Add(AssetHandle.CreateWithOrigin(origin, $"{fileNames[i]}|1", 1, $"Root_{i}", ClassIDType.GameObject, string.Empty, 0, 64));
                    }

                    Assert.True(cache.SaveIndexCache(projectDir, sigInitial, scanInitial, "2022.3.20f1", handles, markIndexingCompleted: true));

                    // C depends on B (different casing), B depends on A (different casing).
                    var externals = new[]
                    {
                        new SourceFileExternalRecord
                        {
                            SourceSerializedFileName = fileNames[1],
                            SourceOriginalPath = sourcePaths[1],
                            ExternalIndex = 0,
                            ExternalFileName = "Bundle_A.Assets",
                            ExternalPathName = "archive:/Bundle_A.Assets/Bundle_A.Assets"
                        },
                        new SourceFileExternalRecord
                        {
                            SourceSerializedFileName = fileNames[2],
                            SourceOriginalPath = sourcePaths[2],
                            ExternalIndex = 0,
                            ExternalFileName = "BUNDLE_B.ASSETS",
                            ExternalPathName = "archive:/BUNDLE_B.ASSETS/BUNDLE_B.ASSETS"
                        }
                    };
                    Assert.True(cache.SaveSourceFileExternals(projectDir, sigInitial, externals, replaceExisting: true));

                    var sceneRecords = Enumerable.Range(0, 3)
                        .Select(i => new IndexedSceneRecord
                        {
                            Name = $"Scene_{i}",
                            ScenePath = $"scene_key_{i}",
                            BuildIndex = i,
                            EntrySerializedFileName = fileNames[i],
                            EntryOriginalPath = sourcePaths[i],
                            ContainerKey = $"scene_key_{i}",
                            SourceKind = "AssetBundle"
                        })
                        .ToList();
                    Assert.True(cache.SaveScenes(projectDir, sigInitial, sceneRecords, replaceExisting: true));

                    var rootNode = new GameObjectNode { Name = "Root", CachedGameObjectPathId = 1 };
                    for (var i = 0; i < 3; i++)
                    {
                        var key = $"scene_key_{i}";
                        Assert.True(cache.SaveCachedSceneHierarchy(projectDir, sigInitial, key, fileNames[i], new[] { rootNode }, 1, 0, 0));
                        var snapshot = new Scene3DPreviewSnapshot
                        {
                            SceneTitle = $"Scene_{i}",
                            Items = new List<Scene3DRenderItem>()
                        };
                        Assert.True(cache.SaveCachedScene3DLayout(projectDir, sigInitial, key, snapshot));
                    }

                    var modifiedFiles = scanInitial.Files.ToList();
                    var f0 = modifiedFiles[0];
                    modifiedFiles[0] = new ScannedFileInfo(f0.Path, f0.Size + 512, f0.Kind, f0.LastWriteTimeUtcTicks + TimeSpan.TicksPerSecond, f0.ContentSampleHash ^ 0xFFUL);
                    var scanModified = new ProjectScanResult(projectDir, modifiedFiles);
                    var sigModified = cache.GetFolderSignature(scanModified);

                    var plan = cache.PlanIncrementalDelta(projectDir, scanModified);
                    Assert.True(plan.CanApplyIncremental);
                    Assert.Contains(sourcePaths[0], plan.FilesToReindex);

                    var updatedHandles = new[]
                    {
                        AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern(fileNames[0], sourcePaths[0], unityVersion: "2022.3.20f1"), $"{fileNames[0]}|1", 1, "Root_0_New", ClassIDType.GameObject, string.Empty, 0, 96),
                        handles[1],
                        handles[2]
                    };
                    var reindexedA = new[] { updatedHandles[0] };
                    Assert.True(cache.SaveIncrementalIndexDelta(projectDir, sigModified, scanModified, "2022.3.20f1", plan, reindexedA, updatedHandles, markIndexingCompleted: true));

                    using var conn = new SqliteConnection($"Data Source={cache.GetDbPath(projectDir)};Mode=ReadOnly;Pooling=False");
                    conn.Open();
                    Assert.Equal(0L, QueryScalarLong(conn, "SELECT COUNT(*) FROM SceneHierarchyCache;"));
                    Assert.Equal(0L, QueryScalarLong(conn, "SELECT COUNT(*) FROM Scene3DLayoutCache;"));
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void CacheObservability_ResetsAllInterruptedTables_AndDeletesUnreadableJsonOnCorruption()
        {
            var tempRoot = CreateTempDirectory("sqlite_obs_recovery");
            try
            {
                var indexCacheDir = Path.Combine(tempRoot, "IndexCache");
                var previewDir = Path.Combine(tempRoot, "PreviewCache");
                var decompDir = Path.Combine(tempRoot, "DecompressedCache");
                var projInterrupted = Path.Combine(tempRoot, "ProjectInterrupted");
                var projCorrupt = Path.Combine(tempRoot, "ProjectCorrupt");
                Directory.CreateDirectory(indexCacheDir);
                Directory.CreateDirectory(previewDir);
                Directory.CreateDirectory(decompDir);
                Directory.CreateDirectory(projInterrupted);
                Directory.CreateDirectory(projCorrupt);

                var srcA = Path.Combine(projInterrupted, "a.bundle");
                var scanA = new ProjectScanResult(projInterrupted, new[] { new ScannedFileInfo(srcA, 1024, ProjectFileKind.UnityBundle, 100L, 1UL) });
                var srcB = Path.Combine(projCorrupt, "b.bundle");
                var scanB = new ProjectScanResult(projCorrupt, new[] { new ScannedFileInfo(srcB, 1024, ProjectFileKind.UnityBundle, 200L, 2UL) });

                string dbInterrupted;
                string dbCorrupt;
                using (var cache = new SQLiteProjectIndexCache(indexCacheDir))
                {
                    var sigA = cache.GetFolderSignature(scanA);
                    var hA = AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern("CAB-a", srcA), "CAB-a|1", 1, "ObjA", ClassIDType.GameObject, string.Empty, 0, 64);
                    Assert.True(cache.SaveIndexCache(projInterrupted, sigA, scanA, "2022.3.20f1", new[] { hA }, markIndexingCompleted: false));
                    Assert.True(cache.SaveSourceFileExternals(projInterrupted, sigA, new[]
                    {
                        new SourceFileExternalRecord { SourceSerializedFileName = "CAB-a", SourceOriginalPath = srcA, ExternalIndex = 0, ExternalFileName = "ext_x" }
                    }, replaceExisting: true));
                    Assert.True(cache.SaveScenes(projInterrupted, sigA, new[]
                    {
                        new IndexedSceneRecord { Name = "SceneX", ScenePath = "Assets/X.unity", BuildIndex = 0, EntrySerializedFileName = "CAB-a", EntryOriginalPath = srcA, SourceKind = "AssetBundle" }
                    }, replaceExisting: true));
                    Assert.True(cache.SaveCachedSceneHierarchy(projInterrupted, sigA, "key_x", "CAB-a", new[] { new GameObjectNode { Name = "R", CachedGameObjectPathId = 1 } }, 1, 0, 0));
                    Assert.True(cache.SaveCachedScene3DLayout(projInterrupted, sigA, "key_x", new Scene3DPreviewSnapshot { SceneTitle = "X", Items = new List<Scene3DRenderItem>() }));
                    cache.SavePreviewCachePayload(projInterrupted, sigA, hA.UniqueID, "thumb", 1, "p", Encoding.UTF8.GetBytes("abc"));
                    var rel = new SemanticAssetRelations();
                    rel.MaterialCaches.Add(new SemanticMaterialCacheEntry(hA.UniqueID, "Mat", string.Empty, string.Empty, string.Empty));
                    rel.AssetEdges.Add(new SemanticAssetEdgeRelation(hA.UniqueID, "PPtr", "_S", 0, hA.UniqueID, 0, 1, 0, 1, true));
                    Assert.True(cache.SaveSemanticRelations(projInterrupted, sigA, rel, replaceExisting: true));

                    Assert.True(CacheLifecycleManager.UpsertArtifactEntry(
                        cache,
                        projInterrupted,
                        sigA,
                        CacheLifecycleManager.ComputeCompositeKey("a.bundle", "k", new CacheKeyVersion(SQLiteProjectIndexCache.SemanticSchemaVersion, "1"), CacheArtifactKind.Preview, "p"),
                        new byte[] { 1, 2, 3 }));

                    Assert.True(cache.SaveIndexingCheckpoint(
                        projInterrupted,
                        scanA,
                        stage: "assets_indexed",
                        newlyCommittedFiles: new[] { new IndexingCheckpointFile("a.bundle", srcA, 1024, 100L, "fp_a", "assets_indexed", DateTime.UtcNow) },
                        newlyCommittedHandles: new[] { hA },
                        unityVersion: "2022.3.20f1",
                        clearPreviousFiles: true));

                    dbInterrupted = cache.GetDbPath(projInterrupted);

                    var sigB = cache.GetFolderSignature(scanB);
                    var hB = AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern("CAB-b", srcB), "CAB-b|1", 1, "ObjB", ClassIDType.GameObject, string.Empty, 0, 64);
                    Assert.True(cache.SaveIndexCache(projCorrupt, sigB, scanB, "2022.3.20f1", new[] { hB }, markIndexingCompleted: true));
                    dbCorrupt = cache.GetDbPath(projCorrupt);
                    UnreadableFilesSidecar.Save(dbCorrupt, new[]
                    {
                        new UnreadableFileRecord(srcB, "ERR", "bad", srcB, 1024, 200L)
                    });
                    Assert.True(File.Exists(UnreadableFilesSidecar.GetPath(dbCorrupt)));
                }

                SqliteConnection.ClearAllPools();

                using (var rawA = new SqliteConnection($"Data Source={dbInterrupted};Mode=ReadWrite;Pooling=False"))
                {
                    rawA.Open();
                    using var cmd = rawA.CreateCommand();
                    cmd.CommandText = "UPDATE ProjectIndexingState SET Status = 'running';";
                    cmd.ExecuteNonQuery();
                }

                // Corrupt the second database header so quick_check fails and triggers DeleteDatabaseAndSidecarFilesConfined.
                var corruptBytes = File.ReadAllBytes(dbCorrupt);
                for (var i = 0; i < Math.Min(128, corruptBytes.Length); i++)
                {
                    corruptBytes[i] = 0xAA;
                }
                File.WriteAllBytes(dbCorrupt, corruptBytes);

                var observability = new CacheObservabilityService(indexCacheDir, previewDir, decompDir);
                var report = observability.InspectAndRecoverCache();

                Assert.True(report.Success);
                Assert.True(report.ResetInterruptedIndexStates >= 1);
                Assert.True(report.RecoveredCorruptDatabases >= 1);
                Assert.False(File.Exists(dbCorrupt));
                Assert.False(File.Exists(MmapProjectIndexSidecar.GetSidecarPath(dbCorrupt)));
                Assert.False(File.Exists(UnreadableFilesSidecar.GetPath(dbCorrupt)));

                using (var checkA = new SqliteConnection($"Data Source={dbInterrupted};Mode=ReadOnly;Pooling=False"))
                {
                    checkA.Open();
                    foreach (var table in new[]
                    {
                        "Assets", "SourceFiles", "PreviewCacheEntries", "IndexingCheckpoints", "IndexingCheckpointFiles",
                        "SourceFileExternals", "Scenes", "SceneHierarchyCache", "Scene3DLayoutCache", "CacheArtifactEntries",
                        "AssetEdges", "MaterialCache"
                    })
                    {
                        Assert.Equal(0L, QueryScalarLong(checkA, $"SELECT COUNT(*) FROM {table};"));
                    }
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void SceneCache_RoundTripsOver32767UniqueFileNames_AndDecodesLegacyV2Hierarchy()
        {
            Assert.Equal(3, SQLiteProjectIndexCache.SceneHierarchyCacheFormatVersion);
            Assert.Equal(35, SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion);

            const int nodeCount = 33_000;
            var roots = new List<GameObjectNode>(nodeCount);
            for (var i = 0; i < nodeCount; i++)
            {
                roots.Add(new GameObjectNode
                {
                    Name = $"N{i}",
                    CachedGameObjectPathId = i + 1,
                    CachedSerializedFileName = $"file_{i:D5}.assets"
                });
            }

            var blob = SQLiteProjectIndexCache.SerializeSceneHierarchyBlob(roots, nodeCount, 0, 0, out var uncompressedBytes);
            Assert.True(uncompressedBytes > 0);

            var decoded = SQLiteProjectIndexCache.DeserializeSceneHierarchyBlob(blob, "scene_large", "file_00000.assets");
            Assert.NotNull(decoded);
            Assert.Equal(nodeCount, decoded!.RootChildren.Count);
            Assert.Equal("file_00000.assets", decoded.RootChildren[0].CachedSerializedFileName);
            Assert.Equal("file_32767.assets", decoded.RootChildren[32_767].CachedSerializedFileName);
            Assert.Equal("file_32768.assets", decoded.RootChildren[32_768].CachedSerializedFileName);
            Assert.Equal($"file_{nodeCount - 1:D5}.assets", decoded.RootChildren[^1].CachedSerializedFileName);

            // Synthetic legacy v2 hierarchy blob using Int16 file name indices.
            byte[] legacyRaw;
            using (var ms = new MemoryStream())
            {
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(0x31434853);
                    bw.Write(2);
                    bw.Write(1);
                    bw.Write(1);
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(1);
                    bw.Write("legacy.assets");
                    bw.Write(-1);
                    bw.Write(42L);
                    bw.Write((short)0);
                    bw.Write((byte)0);
                    bw.Write("LegacyRoot");
                }
                legacyRaw = ms.ToArray();
            }

            var legacyCompressed = K4os.Compression.LZ4.LZ4Pickler.Pickle(legacyRaw, K4os.Compression.LZ4.LZ4Level.L00_FAST);
            var legacyDecoded = SQLiteProjectIndexCache.DeserializeSceneHierarchyBlob(legacyCompressed, "legacy_key", "legacy.assets");
            Assert.NotNull(legacyDecoded);
            var legacyRoot = Assert.Single(legacyDecoded!.RootChildren);
            Assert.Equal("LegacyRoot", legacyRoot.Name);
            Assert.Equal(42L, legacyRoot.CachedGameObjectPathId);
            Assert.Equal("legacy.assets", legacyRoot.CachedSerializedFileName);
        }

        [Fact]
        public void MmapSidecarV2_CompressesCanonicalIds_PreservesCustomIds_AndReadsLegacyV1()
        {
            var tempRoot = CreateTempDirectory("sqlite_mmap_v2");
            try
            {
                var sig = "sig_mmap_v2_test_0001";
                var schemaVer = SQLiteProjectIndexCache.SemanticSchemaVersion;
                var handles = new List<AssetHandle>();
                for (var b = 0; b < 4; b++)
                {
                    var cab = $"CAB-{b:x32}";
                    var orig = Path.Combine(tempRoot, $"bundle_{b}.bundle");
                    var origin = AssetHandleOrigin.Intern(cab, orig, "2022.3.20f1");
                    for (var i = 0; i < 60; i++)
                    {
                        var pathId = (long)(i + 1);
                        var isCustom = (b == 3 && i == 59);
                        var uid = isCustom ? $"custom_noncanonical_uid_{b}_{i}" : $"{cab}|{pathId}";
                        var container = i % 5 == 0
                            ? string.Empty
                            : $"assets/env_{b}/sub_{i % 4}/deep/item_{i:D3}_アセット.prefab";
                        handles.Add(AssetHandle.CreateWithOrigin(origin, uid, pathId, $"Asset_{b}_{i:D3}", ClassIDType.Mesh, container, i * 128L, 64L));
                    }
                }

                var v2Path = Path.Combine(tempRoot, "index_v2.idx");
                var v1Path = Path.Combine(tempRoot, "index_v1.idx");
                Assert.True(MmapProjectIndexSidecar.TryWriteSidecar(v2Path, sig, schemaVer, handles));
                WriteSyntheticV1Sidecar(v1Path, sig, schemaVer, handles);

                var v2Len = new FileInfo(v2Path).Length;
                var v1Len = new FileInfo(v1Path).Length;
                _output.WriteLine($"Sidecar size (240 assets): v1={v1Len:N0} B, v2={v2Len:N0} B ({(1.0 - (double)v2Len / v1Len) * 100.0:F1}% smaller)");
                Assert.True(v2Len < v1Len, $"Expected v2 sidecar ({v2Len} B) to be smaller than v1 ({v1Len} B).");

                Assert.True(MmapProjectIndexSidecar.TryLoadHandles(v2Path, sig, schemaVer, out var v2Loaded));
                Assert.NotNull(v2Loaded);
                Assert.Equal(handles.Count, v2Loaded!.Count);

                Assert.True(MmapProjectIndexSidecar.TryLoadHandles(v1Path, sig, schemaVer, out var v1Loaded));
                Assert.NotNull(v1Loaded);
                Assert.Equal(handles.Count, v1Loaded!.Count);

                var expectedByUid = handles.ToDictionary(h => h.UniqueID, StringComparer.Ordinal);
                foreach (var loaded in v2Loaded)
                {
                    Assert.True(expectedByUid.TryGetValue(loaded.UniqueID, out var expected), $"Missing UniqueID {loaded.UniqueID}");
                    Assert.Equal(expected!.Name, loaded.Name);
                    Assert.Equal(expected.Container, loaded.Container);
                    Assert.Equal(expected.PathID, loaded.PathID);
                    Assert.Equal(expected.SerializedFileName, loaded.SerializedFileName);
                    Assert.Equal(expected.OriginalPath, loaded.OriginalPath);
                }

                Assert.Contains(v2Loaded, h => h.UniqueID == "custom_noncanonical_uid_3_59");

                // Streaming writer + EnumerateAssets + TryReadAssetSlice round-trip.
                var streamPath = Path.Combine(tempRoot, "index_stream.idx");
                using (var writer = MmapSidecarStreamingWriter.Begin(streamPath, tempRoot, sig, schemaVer, DateTime.UtcNow.Ticks, commitGeneration: 7))
                {
                    var sourceIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var h in handles)
                    {
                        var key = $"{h.SerializedFileName}\0{h.OriginalPath}";
                        if (!sourceIndexByKey.TryGetValue(key, out var srcIdx))
                        {
                            srcIdx = writer.RegisterSourceFile(h.SerializedFileName, h.OriginalPath, h.Origin.UniqueIdPrefix);
                            sourceIndexByKey[key] = srcIdx;
                        }

                        writer.AddAsset(srcIdx, h.PathID, (int)h.Type, h.ByteStart, h.ByteSize, h.Name, h.Container, h.UniqueID);
                    }

                    Assert.True(writer.TryComplete(out var err), err);
                }

                Assert.True(MmapProjectIndexSidecar.TryOpenSnapshot(streamPath, sig, schemaVer, out var snap, expectedCommitGeneration: 7));
                Assert.NotNull(snap);
                using (var activeSnap = snap!)
                {
                    var enumerated = activeSnap.EnumerateAssets().ToList();
                    Assert.Equal(handles.Count, enumerated.Count);
                    Assert.Equal(handles.Count, enumerated.Select(r => r.UniqueId).Intersect(expectedByUid.Keys, StringComparer.Ordinal).Count());

                    var slice = new List<MmapAssetRecordData>();
                    Assert.True(activeSnap.TryReadAssetSlice(50, 25, slice));
                    Assert.Equal(25, slice.Count);
                    for (var i = 0; i < 25; i++)
                    {
                        Assert.Equal(enumerated[50 + i], slice[i]);
                    }

                    Assert.False(activeSnap.TryReadAssetSlice(handles.Count + 1, 5, slice));
                }

                // CommitGeneration mismatch flagged by CacheObservabilityService.
                var indexCacheDir = Path.Combine(tempRoot, "ObsCache");
                var projDir = Path.Combine(tempRoot, "ObsProj");
                Directory.CreateDirectory(indexCacheDir);
                Directory.CreateDirectory(projDir);
                var srcFile = Path.Combine(projDir, "only.bundle");
                var scan = new ProjectScanResult(projDir, new[] { new ScannedFileInfo(srcFile, 128, ProjectFileKind.UnityBundle, 1L, 1UL) });
                using (var cache = new SQLiteProjectIndexCache(indexCacheDir))
                {
                    var projSig = cache.GetFolderSignature(scan);
                    var projHandle = AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern("CAB-01", srcFile), "CAB-01|1", 1, "Only", ClassIDType.Mesh, string.Empty, 0, 16);
                    Assert.True(cache.SaveIndexCache(projDir, projSig, scan, "2022.3.20f1", new[] { projHandle }, markIndexingCompleted: true));

                    var idxPath = cache.GetIdxPath(projDir);
                    using (var badGenWriter = MmapSidecarStreamingWriter.Begin(idxPath + ".tmp_gen", projDir, projSig, schemaVer, DateTime.UtcNow.Ticks, commitGeneration: 99999))
                    {
                        var si = badGenWriter.RegisterSourceFile("CAB-01", srcFile, projHandle.Origin.UniqueIdPrefix);
                        badGenWriter.AddAsset(si, 1, (int)ClassIDType.Mesh, 0, 16, "Only", string.Empty, "CAB-01|1");
                        Assert.True(badGenWriter.TryComplete(out var err), err);
                    }
                    File.Move(idxPath + ".tmp_gen", idxPath, overwrite: true);

                    var obs = new CacheObservabilityService(indexCacheDir, Path.Combine(tempRoot, "ObsPrev"), Path.Combine(tempRoot, "ObsDecomp"));
                    var health = obs.InspectDiskUsageAndHealth(cache);
                    var entry = Assert.Single(health.Databases);
                    Assert.True(entry.IsSidecarCorrupt);
                    Assert.Contains("commit generation", entry.DiagnosticMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void AssetReferenceBrowser_KeysetPagination_MatchesExactExpectedSlicesInAllNavigationModes()
        {
            const int perDirection = 360;
            var expectedIncoming = new List<AssetReferenceItem>(perDirection);
            var expectedOutgoing = new List<AssetReferenceItem>(perDirection);
            for (var i = 0; i < perDirection; i++)
            {
                var type = (i % 3) switch
                {
                    0 => ClassIDType.Mesh,
                    1 => ClassIDType.Material,
                    _ => ClassIDType.Texture2D
                };
                var tag = i % 2 == 0 ? "Alpha" : "Beta";
                expectedIncoming.Add(new AssetReferenceItem
                {
                    AssetUniqueId = $"in_{i:D4}",
                    Name = $"{tag}_In_{i:D4}",
                    AssetType = type,
                    TypeName = AssetItem.GetCachedTypeString(type),
                    Relation = "PPtr",
                    PathId = i + 1,
                    SerializedFileName = "level0",
                    Direction = AssetReferenceDirection.ReferencedBy
                });
                expectedOutgoing.Add(new AssetReferenceItem
                {
                    AssetUniqueId = $"out_{i:D4}",
                    Name = $"{tag}_Out_{i:D4}",
                    AssetType = type,
                    TypeName = AssetItem.GetCachedTypeString(type),
                    Relation = "PPtr",
                    PathId = i + 1,
                    SerializedFileName = "level0",
                    Direction = AssetReferenceDirection.References
                });
            }

            using var browser = AssetReferenceBrowser.FromLoadedAssets(emit =>
            {
                foreach (var item in expectedIncoming)
                {
                    emit(item);
                }
                foreach (var item in expectedOutgoing)
                {
                    emit(item);
                }
            });

            void VerifyOffsets(string? filter, Func<ClassIDType, bool>? typePredicate, int[] offsets)
            {
                var expIn = expectedIncoming
                    .Where(x => (string.IsNullOrEmpty(filter) || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                                && (typePredicate == null || typePredicate(x.AssetType)))
                    .OrderBy(x => x.AssetUniqueId, StringComparer.Ordinal)
                    .ToList();
                var expOut = expectedOutgoing
                    .Where(x => (string.IsNullOrEmpty(filter) || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                                && (typePredicate == null || typePredicate(x.AssetType)))
                    .OrderBy(x => x.AssetUniqueId, StringComparer.Ordinal)
                    .ToList();

                foreach (var offset in offsets)
                {
                    var pages = browser.ReadPages(incomingOffset: offset, outgoingOffset: offset, filter: filter, matchesType: typePredicate);
                    var sliceIn = expIn.Skip(offset).Take(AssetReferenceBrowser.PageSize).ToList();
                    var sliceOut = expOut.Skip(offset).Take(AssetReferenceBrowser.PageSize).ToList();

                    Assert.Equal(expIn.Count, pages.Incoming.MatchCount);
                    Assert.Equal(perDirection, pages.Incoming.TotalCount);
                    Assert.Equal(offset, pages.Incoming.Offset);
                    Assert.Equal(offset > 0, pages.Incoming.HasPrevious);
                    Assert.Equal(offset + sliceIn.Count < expIn.Count, pages.Incoming.HasNext);
                    Assert.Equal(sliceIn.Select(x => x.AssetUniqueId), pages.Incoming.Items.Select(x => x.AssetUniqueId));

                    Assert.Equal(expOut.Count, pages.Outgoing.MatchCount);
                    Assert.Equal(perDirection, pages.Outgoing.TotalCount);
                    Assert.Equal(sliceOut.Select(x => x.AssetUniqueId), pages.Outgoing.Items.Select(x => x.AssetUniqueId));
                }
            }

            // Forward, backward, same-page re-read, and random jump (unfiltered + filtered).
            VerifyOffsets(null, null, new[] { 0, 100, 200, 100, 100, 0, 200, 50, 0 });
            VerifyOffsets("Alpha", t => t == ClassIDType.Mesh || t == ClassIDType.Texture2D, new[] { 0, 100, 0, 50, 0 });
        }

        [Fact]
        public void SemanticQueries_BatchCompositeParts_ShaderExactRanking_AndMultiChunkTextureOrdering()
        {
            var tempRoot = CreateTempDirectory("sqlite_semantic_queries");
            try
            {
                var (cache, projectDir, sig, scan, sourcePaths) = CreateSyntheticProject(tempRoot, bundleCount: 2);
                using (cache)
                {
                    var handles = new List<AssetHandle>();
                    var origin0 = AssetHandleOrigin.Intern("CAB-0", sourcePaths[0]);
                    handles.Add(AssetHandle.CreateWithOrigin(origin0, "mesh_shared", 1, "SharedMesh", ClassIDType.Mesh, string.Empty, 0, 64));
                    handles.Add(AssetHandle.CreateWithOrigin(origin0, "tex_target", 2, "HeroAlbedo", ClassIDType.Texture2D, string.Empty, 0, 64));
                    handles.Add(AssetHandle.CreateWithOrigin(origin0, "shader_exact", 3, "HeroShader", ClassIDType.Shader, string.Empty, 0, 64));
                    handles.Add(AssetHandle.CreateWithOrigin(origin0, "shader_sub", 4, "HeroShaderExtended", ClassIDType.Shader, string.Empty, 0, 64));

                    var matIds = new List<string>(250);
                    for (var i = 0; i < 250; i++)
                    {
                        var mid = $"mat_{i:D4}";
                        matIds.Add(mid);
                        handles.Add(AssetHandle.CreateWithOrigin(origin0, mid, 100 + i, $"Mat_{i:D4}", ClassIDType.Material, string.Empty, 0, 64));
                    }

                    for (var i = 0; i < 4; i++)
                    {
                        handles.Add(AssetHandle.CreateWithOrigin(origin0, $"go_{i}", 1000 + i, $"GO_{i}", ClassIDType.GameObject, string.Empty, 0, 64));
                        handles.Add(AssetHandle.CreateWithOrigin(origin0, $"ren_{i}", 2000 + i, $"Ren_{i}", ClassIDType.MeshRenderer, string.Empty, 0, 64));
                    }

                    Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "2022.3.20f1", handles, markIndexingCompleted: true));

                    var rel = new SemanticAssetRelations();
                    for (var c = 0; c < 3; c++)
                    {
                        var cid = $"comp_{c}";
                        rel.CompositeAssets.Add(new SemanticCompositeAssetRelation(
                            cid, c == 0 ? "Animator" : "Prefab", $"Comp_{c}", $"go_{c}", string.Empty, string.Empty, string.Empty, "bundle_0000.bundle", 3, 2, 1, 90 - c));
                        for (var p = 0; p < 3; p++)
                        {
                            rel.CompositeAssetParts.Add(new SemanticCompositeAssetPartRelation(
                                cid, p, "mesh_shared", $"ren_{p}", "MeshRenderer", $"go_{p}", $"GO_{p}", null, matIds[p], 90));
                        }
                    }

                    for (var i = 0; i < matIds.Count; i++)
                    {
                        var shaderName = i == 240 ? "HeroShader" : (i == 10 ? "HeroShaderExtended" : "OtherShader");
                        rel.MaterialCaches.Add(new SemanticMaterialCacheEntry(matIds[i], $"Mat_{i:D4}", string.Empty, "tex_target", "_MainTex", shaderName: shaderName));
                        rel.MaterialTextures.Add(new SemanticMaterialTextureRelation(matIds[i], matIds[i], "_MainTex", 0, "tex_target", 0, 2, true, true));
                        rel.CompositeAssetParts.Add(new SemanticCompositeAssetPartRelation(
                            "comp_0", 10 + i, "mesh_shared", "ren_0", "MeshRenderer", "go_0", "GO_0", null, matIds[i], 80));
                    }

                    Assert.True(cache.SaveSemanticRelations(projectDir, sig, rel, replaceExisting: true));

                    var composites = cache.LoadCompositeAssetsForMesh(projectDir, sig, "mesh_shared");
                    Assert.Equal(3, composites.Count);
                    Assert.Equal("comp_0", composites[0].CompositeAssetId);
                    Assert.True(composites[0].Parts.Count >= 3);
                    Assert.Equal(3, composites[1].Parts.Count);
                    Assert.Equal(3, composites[2].Parts.Count);

                    var shaderUsages = cache.FindMaterialsUsingShader(projectDir, sig, "HeroShader");
                    Assert.Equal(2, shaderUsages.Items.Count);
                    Assert.Equal("mat_0240", shaderUsages.Items[0].AssetUniqueId);
                    Assert.Equal("mat_0010", shaderUsages.Items[1].AssetUniqueId);

                    var texUsages = cache.FindUsagesOfTexture(projectDir, sig, "tex_target");
                    Assert.Equal(250, texUsages.Items.Count(i => i.Relation.StartsWith("Material (", StringComparison.Ordinal)));
                    var matNames = texUsages.Items
                        .Where(i => i.Relation.StartsWith("Material (", StringComparison.Ordinal))
                        .Select(i => i.Name)
                        .ToList();
                    Assert.Equal(matNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(), matNames);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void AdaptiveWriteBatchSizer_GrowsOnFastCleanBatches_AndShrinksOnContentionOrSlowBatches()
        {
            var gcInfo = GC.GetGCMemoryInfo();
            var loadRatio = gcInfo.HighMemoryLoadThresholdBytes > 0
                ? (double)gcInfo.MemoryLoadBytes / gcInfo.HighMemoryLoadThresholdBytes
                : 0.0;
            _output.WriteLine($"GC MemoryLoad={gcInfo.MemoryLoadBytes:N0}, HighThreshold={gcInfo.HighMemoryLoadThresholdBytes:N0}, ratio={loadRatio:F3}");

            var sizer = new AdaptiveWriteBatchSizer(initialBatchSize: 1024, minBatchSize: 256);
            var start = sizer.CurrentBatchSize;

            sizer.RecordBatch(rowCount: 1024, elapsed: TimeSpan.FromMilliseconds(10), hadContention: false);
            var afterFast = sizer.CurrentBatchSize;
            if (loadRatio < 0.80)
            {
                Assert.True(afterFast > start, $"Expected growth on fast clean batch ({start} -> {afterFast}, loadRatio={loadRatio:F3}).");
            }
            else if (loadRatio < 0.90)
            {
                Assert.Equal(start, afterFast);
            }
            else
            {
                Assert.True(afterFast < start, $"Expected shrink under high memory pressure ({start} -> {afterFast}, loadRatio={loadRatio:F3}).");
            }

            sizer.RecordBatch(rowCount: afterFast, elapsed: TimeSpan.FromMilliseconds(800), hadContention: false);
            var afterSlow = sizer.CurrentBatchSize;
            Assert.True(afterSlow < afterFast, $"Expected shrink on slow batch ({afterFast} -> {afterSlow}).");

            sizer.RecordBatch(rowCount: afterSlow, elapsed: TimeSpan.FromMilliseconds(5), hadContention: true);
            var afterContention = sizer.CurrentBatchSize;
            Assert.True(afterContention < afterSlow, $"Expected shrink on contention ({afterSlow} -> {afterContention}).");
            Assert.True(afterContention >= 256);
        }

        [Fact]
        public void PreviewCache_CoalescedLastAccessedTouchFlushesOnEvictionAndDispose()
        {
            var tempRoot = CreateTempDirectory("sqlite_preview_touch_flush");
            try
            {
                var indexCacheDir = Path.Combine(tempRoot, "IndexCache");
                var projDir = Path.Combine(tempRoot, "Proj");
                Directory.CreateDirectory(indexCacheDir);
                Directory.CreateDirectory(projDir);
                var src = Path.Combine(projDir, "bundle.unity3d");
                var scan = new ProjectScanResult(projDir, new[] { new ScannedFileInfo(src, 128, ProjectFileKind.UnityBundle, 1L, 1UL) });

                string dbPath;
                string sig;
                var oldTimestamp = "2020-01-01T00:00:00.0000000Z";
                using (var cache = new SQLiteProjectIndexCache(indexCacheDir))
                {
                    sig = cache.GetFolderSignature(scan);
                    var h = AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern("CAB-1", src), "CAB-1|1", 1, "Tex1", ClassIDType.Texture2D, string.Empty, 0, 16);
                    Assert.True(cache.SaveIndexCache(projDir, sig, scan, "2022.3.20f1", new[] { h }, markIndexingCompleted: true));
                    dbPath = cache.GetDbPath(projDir);

                    cache.SavePreviewCachePayload(projDir, sig, h.UniqueID, "tex_thumb", 1, "p=1", Encoding.UTF8.GetBytes("hello-1"));
                    cache.SavePreviewCachePayload(projDir, sig, h.UniqueID, "tex_thumb", 1, "p=2", Encoding.UTF8.GetBytes("hello-2"));

                    using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False"))
                    {
                        conn.Open();
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "UPDATE PreviewCacheEntries SET LastAccessedUtc = @old;";
                        cmd.Parameters.AddWithValue("@old", oldTimestamp);
                        cmd.ExecuteNonQuery();
                    }

                    Assert.True(cache.TryLoadPreviewCacheBytes(projDir, sig, h.UniqueID, "tex_thumb", 1, "p=1", out _));
                    _ = cache.EvictPreviewCache(projDir, maxTotalBytes: long.MaxValue, maxEntryCount: int.MaxValue);

                    using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
                    {
                        conn.Open();
                        Assert.NotEqual(oldTimestamp, ReadLastAccessed(conn, "p=1"));
                        Assert.Equal(oldTimestamp, ReadLastAccessed(conn, "p=2"));
                    }

                    // Queue touch for second entry and verify Dispose flushes it.
                    Assert.True(cache.TryLoadPreviewCacheBytes(projDir, sig, h.UniqueID, "tex_thumb", 1, "p=2", out _));
                }

                SqliteConnection.ClearAllPools();
                using (var check = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
                {
                    check.Open();
                    Assert.NotEqual(oldTimestamp, ReadLastAccessed(check, "p=2"));
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void GlobalProjectQueryService_StreamsMetadataQueriesFromV2SidecarWithExactParity()
        {
            var tempRoot = CreateTempDirectory("sqlite_global_query_stream");
            try
            {
                var (cache, projectDir, sig, scan, sourcePaths) = CreateSyntheticProject(tempRoot, bundleCount: 4);
                using (cache)
                {
                    var handles = BuildDiverseHandles(sourcePaths, assetsPerSource: 60);
                    Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "2022.3.20f1", handles, markIndexingCompleted: true));

                    var hydrated = new ProjectIndex();
                    Assert.True(cache.LoadIndexCacheIntoProjectIndex(projectDir, sig, hydrated, out _));

                    foreach (var query in new[]
                    {
                        new GlobalSearchQuery { QueryText = "Item004", UnlimitedResults = true },
                        new GlobalSearchQuery { QueryText = "type:Mesh container:env_00", UnlimitedResults = true },
                        new GlobalSearchQuery { QueryText = "file:CAB-00000000000000000000000000000001", TypeFilter = ClassIDType.Material, UnlimitedResults = true }
                    })
                    {
                        var streamed = GlobalProjectQueryService.SearchAssets(query, projectIndex: null, assetsManager: null, sqliteCache: cache, folderPath: projectDir, signature: sig);
                        var inMemory = GlobalProjectQueryService.SearchAssets(query, projectIndex: hydrated);

                        Assert.Equal(inMemory.Hits.Count, streamed.Hits.Count);
                        Assert.Equal(
                            inMemory.Hits.Select(h => h.AssetUniqueId).OrderBy(x => x, StringComparer.Ordinal),
                            streamed.Hits.Select(h => h.AssetUniqueId).OrderBy(x => x, StringComparer.Ordinal));
                        Assert.Equal(handles.Count, streamed.Coverage.IndexedAssetsCount);
                        Assert.Equal(GlobalSearchIndexSource.SqliteCacheHydrated, streamed.Coverage.IndexSource);
                    }
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        private static string ReadLastAccessed(SqliteConnection conn, string parameters)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT LastAccessedUtc FROM PreviewCacheEntries WHERE Parameters = @p LIMIT 1;";
            cmd.Parameters.AddWithValue("@p", parameters);
            return cmd.ExecuteScalar()?.ToString() ?? string.Empty;
        }

        private static long QueryScalarLong(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        private static HashSet<string> ReadAllExternalNames(string dbPath)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ExternalFileName FROM SourceFileExternals;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(reader.GetString(0));
            }
            return result;
        }

        private static void WriteSyntheticV1Sidecar(string path, string signature, int schemaVersion, IReadOnlyList<AssetHandle> handles)
        {
            var pool = new MemoryStream();
            var sigBytes = Encoding.UTF8.GetBytes(signature);
            var sigOffset = (int)pool.Position;
            pool.Write(sigBytes);

            (int Offset, int Length) Intern(string? value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return (0, 0);
                }
                var bytes = Encoding.UTF8.GetBytes(value);
                var off = (int)pool.Position;
                pool.Write(bytes);
                return (off, bytes.Length);
            }

            var sourceIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            var sources = new List<CompactSourceFileRecord>();
            var records = new List<CompactAssetRecord>(handles.Count);

            foreach (var h in handles)
            {
                var key = $"{h.SerializedFileName}\0{h.OriginalPath}";
                if (!sourceIndexByKey.TryGetValue(key, out var srcIdx))
                {
                    var sfn = Intern(h.SerializedFileName);
                    var orig = Intern(h.OriginalPath);
                    srcIdx = sources.Count;
                    sources.Add(new CompactSourceFileRecord(sfn.Offset, sfn.Length, orig.Offset, orig.Length));
                    sourceIndexByKey[key] = srcIdx;
                }

                var uid = Intern(h.UniqueID);
                var name = Intern(h.Name);
                var container = Intern(h.Container);
                records.Add(new CompactAssetRecord(
                    h.PathID, h.ByteStart, h.ByteSize, srcIdx, (int)h.Type,
                    uid.Offset, uid.Length, name.Offset, name.Length, container.Offset, container.Length));
            }

            var poolBytes = pool.ToArray();
            var headerSize = Unsafe.SizeOf<MmapIndexHeader>();
            var srcBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(sources)).ToArray();
            var recBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(records)).ToArray();
            long srcOffset = headerSize;
            long recOffset = srcOffset + srcBytes.Length;
            long poolOffset = recOffset + recBytes.Length;
            long totalLen = poolOffset + poolBytes.Length;

            var provisional = new MmapIndexHeader(
                MmapProjectIndexSidecar.MagicValue,
                MmapProjectIndexSidecar.LegacyFormatVersion,
                schemaVersion,
                0UL,
                records.Count,
                sources.Count,
                srcOffset,
                srcBytes.Length,
                recOffset,
                recBytes.Length,
                poolOffset,
                poolBytes.Length,
                sigOffset,
                sigBytes.Length,
                MmapProjectIndexSidecar.ComputeXxHash64(sigBytes),
                totalLen);

            var image = new byte[totalLen];
            MemoryMarshal.Write(image.AsSpan(0, headerSize), in provisional);
            Buffer.BlockCopy(srcBytes, 0, image, (int)srcOffset, srcBytes.Length);
            Buffer.BlockCopy(recBytes, 0, image, (int)recOffset, recBytes.Length);
            Buffer.BlockCopy(poolBytes, 0, image, (int)poolOffset, poolBytes.Length);

            var seed = MmapProjectIndexSidecar.ComputeXxHash64(image.AsSpan(0, 16), 0x9E3779B97F4A7C15UL);
            var hasher = new MmapProjectIndexSidecar.IncrementalXxHash64(seed);
            hasher.Append(image.AsSpan(24));
            var checksum = hasher.FinalizeHash();

            var finalHeader = new MmapIndexHeader(
                MmapProjectIndexSidecar.MagicValue,
                MmapProjectIndexSidecar.LegacyFormatVersion,
                schemaVersion,
                checksum,
                records.Count,
                sources.Count,
                srcOffset,
                srcBytes.Length,
                recOffset,
                recBytes.Length,
                poolOffset,
                poolBytes.Length,
                sigOffset,
                sigBytes.Length,
                MmapProjectIndexSidecar.ComputeXxHash64(sigBytes),
                totalLen);
            MemoryMarshal.Write(image.AsSpan(0, headerSize), in finalHeader);
            File.WriteAllBytes(path, image);
        }

        private static (SQLiteProjectIndexCache Cache, string ProjectDir, string Signature, ProjectScanResult Scan, string[] SourcePaths)
            CreateSyntheticProject(string tempRoot, int bundleCount)
        {
            var cacheDir = Path.Combine(tempRoot, "IndexCache");
            var projectDir = Path.Combine(tempRoot, "Project");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(projectDir);

            var sourcePaths = new string[bundleCount];
            var files = new List<ScannedFileInfo>(bundleCount);
            for (var i = 0; i < bundleCount; i++)
            {
                var path = Path.Combine(projectDir, $"env_{i:D2}", $"bundle_{i:D4}.bundle");
                sourcePaths[i] = path;
                files.Add(new ScannedFileInfo(path, 1024 * 1024 + i, ProjectFileKind.UnityBundle, 638700000000000000L + i, (ulong)(0x1000 + i)));
            }

            var scan = new ProjectScanResult(projectDir, files);
            var cache = new SQLiteProjectIndexCache(cacheDir);
            var sig = cache.GetFolderSignature(scan);
            return (cache, projectDir, sig, scan, sourcePaths);
        }

        private static List<AssetHandle> BuildDiverseHandles(string[] sourcePaths, int assetsPerSource)
        {
            var types = new[]
            {
                ClassIDType.Texture2D,
                ClassIDType.Material,
                ClassIDType.Mesh,
                ClassIDType.GameObject,
                ClassIDType.MeshRenderer,
                ClassIDType.AnimationClip,
                ClassIDType.Avatar,
                ClassIDType.Shader
            };

            var handles = new List<AssetHandle>(sourcePaths.Length * assetsPerSource);
            for (var b = 0; b < sourcePaths.Length; b++)
            {
                var cab = $"CAB-{b:x32}";
                var origin = AssetHandleOrigin.Intern(cab, sourcePaths[b], unityVersion: "2022.3.20f1");
                for (var i = 0; i < assetsPerSource; i++)
                {
                    var type = types[i % types.Length];
                    var pathId = (long)(i + 1);
                    var uid = $"{cab}|{pathId}";
                    var name = $"{type}_Env{b:D2}_Item{i:D3}";
                    var container = $"assets/bundles/env_{b:D2}/{name.ToLowerInvariant()}.asset";
                    handles.Add(AssetHandle.CreateWithOrigin(origin, uid, pathId, name, type, container, i * 256L, 128L));
                }
            }

            return handles;
        }

        private static string CreateTempDirectory(string prefix)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string path)
        {
            if (Directory.Exists(path))
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch
                {
                }
            }
        }
    }
}

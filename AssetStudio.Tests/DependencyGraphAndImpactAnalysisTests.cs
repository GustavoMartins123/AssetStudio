using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Analysis;
using Xunit;

namespace AssetStudio.Tests;

public sealed class DependencyGraphAndImpactAnalysisTests
{
    [Fact]
    public void PlayerDependencies_IsolateNamesAndPathIdsAndHonorExplicitExternalPaths()
    {
        using var temp = new TempDir();
        string main = Directory.CreateDirectory(Path.Combine(temp.Root, "Primary_Data")).FullName;
        string sibling = Directory.CreateDirectory(Path.Combine(temp.Root, "Other_Data")).FullName;
        string scene = Path.Combine(main, "level0");
        string local = Path.Combine(main, "shared.assets");
        string other = Path.Combine(sibling, "shared.assets");
        string extra = Path.Combine(sibling, "extra.assets");
        File.WriteAllBytes(local, BuildSyntheticSerializedFile(
            [new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("local"))]));
        File.WriteAllBytes(other, BuildSyntheticSerializedFile(
            [new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("other"))]));
        File.WriteAllBytes(extra, BuildSyntheticSerializedFile(
            [new SyntheticObj(20, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("wall_roughness"))]));
        File.WriteAllBytes(scene, BuildSyntheticSerializedFile(
            [new SyntheticObj(1, (int)ClassIDType.Material, EncodeMinimalMaterial(
                "wall", 0, 0, [("_MainTex", 1, 10L), ("_Missing", 2, 20L), ("_Explicit", 3, 10L)]))],
            ["shared.assets", "extra.assets", "../Other_Data/shared.assets"]));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(other, extra, local, scene);
        Assert.Equal(4, manager.assetsFileList.Count);
        var options = new DependencyGraphBuildOptions
        {
            BaseDirectory = temp.Root,
            IncludeHeuristicMatches = true,
            AddressablesLinks =
            [
                new AddressablesCatalogDependencyLink { SourceBundleFileName = "level0", TargetBundleFileName = "shared.assets" },
                new AddressablesCatalogDependencyLink { SourceBundleFileName = "level0", TargetBundleFileName = "extra.assets" },
                new AddressablesCatalogDependencyLink { SourceBundleFileName = scene, TargetBundleFileName = other },
                new AddressablesCatalogDependencyLink { SourceBundleFileName = "shared.assets", TargetBundleFileName = "extra.assets" }
            ]
        };

        var graph = AssetDependencyGraph.Build(manager.assetsFileList, options);
        var mat = Assert.Single(graph.FindNodesByName("wall", ClassIDType.Material));
        var localTexture = Assert.Single(graph.FindNodesByName("local", ClassIDType.Texture2D));
        var otherTexture = Assert.Single(graph.FindNodesByName("other", ClassIDType.Texture2D));
        var edges = graph.GetDirectDependencies(mat.Key, includeHeuristic: true);
        Assert.Equal(localTexture.Key, Assert.Single(edges, e => e.RelationLabel == "_MainTex").Target);
        Assert.Equal(otherTexture.Key, Assert.Single(edges, e => e.RelationLabel == "_Explicit").Target);
        Assert.Equal(DependencyResolutionStatus.Missing, Assert.Single(edges, e => e.RelationLabel == "_Missing").ResolutionStatus);
        Assert.DoesNotContain(edges, e => e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch);
        var catalog = edges.Where(e => e.EvidenceKind == DependencyEvidenceKind.AddressablesCatalog).ToList();
        Assert.Single(catalog, e => e.IsProven && e.Target == localTexture.Key);
        Assert.Single(catalog, e => e.IsProven && e.Target == otherTexture.Key);
        Assert.Single(catalog, e => e.ResolutionStatus == DependencyResolutionStatus.Missing);
        foreach (var texture in new[] { localTexture, otherTexture })
        {
            var ambiguous = Assert.Single(graph.GetDirectDependencies(texture.Key));
            Assert.Equal(DependencyResolutionStatus.Ambiguous, ambiguous.ResolutionStatus);
            Assert.Contains("multiple Unity projects", ambiguous.Reason, StringComparison.Ordinal);
            Assert.False(ambiguous.IsProven);
        }

        graph.ApplyDelta(addedOrUpdatedFiles: null, removedFileScopeKeys: [localTexture.Key.FileScopeKey]);
        var remaining = graph.GetDirectDependencies(mat.Key, includeHeuristic: true);
        Assert.Equal(DependencyResolutionStatus.Missing, Assert.Single(remaining, e => e.RelationLabel == "_MainTex").ResolutionStatus);
        Assert.Equal(otherTexture.Key, Assert.Single(remaining, e => e.RelationLabel == "_Explicit").Target);
        Assert.DoesNotContain(remaining, e => e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch);
    }

    [Fact]
    public void PlainDataPlayers_IsolateNamesAndPathIdsAndHonorExplicitExternalPaths()
    {
        using var temp = new TempDir();
        string main = Directory.CreateDirectory(Path.Combine(temp.Root, "Primary", "Data")).FullName;
        string sibling = Directory.CreateDirectory(Path.Combine(temp.Root, "Other", "Data")).FullName;
        string scene = Path.Combine(main, "level0");
        string local = Path.Combine(main, "shared.assets");
        string other = Path.Combine(sibling, "shared.assets");
        File.WriteAllBytes(local, BuildSyntheticSerializedFile(
            [new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("local"))]));
        File.WriteAllBytes(other, BuildSyntheticSerializedFile(
            [new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("other"))]));
        File.WriteAllBytes(scene, BuildSyntheticSerializedFile(
            [new SyntheticObj(1, (int)ClassIDType.Material, EncodeMinimalMaterial(
                "wall", 0, 0, [("_MainTex", 1, 10L), ("_Explicit", 2, 10L)]))],
            ["shared.assets", "../../Other/Data/shared.assets"]));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(other, local, scene);
        var graph = AssetDependencyGraph.Build(manager.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = temp.Root });
        var mat = Assert.Single(graph.FindNodesByName("wall", ClassIDType.Material));
        var localTexture = Assert.Single(graph.FindNodesByName("local", ClassIDType.Texture2D));
        var otherTexture = Assert.Single(graph.FindNodesByName("other", ClassIDType.Texture2D));
        var edges = graph.GetDirectDependencies(mat.Key, includeHeuristic: false);
        Assert.Equal(localTexture.Key, Assert.Single(edges, e => e.RelationLabel == "_MainTex").Target);
        Assert.Equal(otherTexture.Key, Assert.Single(edges, e => e.RelationLabel == "_Explicit").Target);
    }

    // =========================================================================
    // 1. Scoped Identity & Cross-File PathID Collision Isolation
    // =========================================================================

    [Fact]
    public void ScopedAssetKey_CrossFilePathIdCollision_RemainsStrictlyIsolated()
    {
        using var temp = new TempDir();
        string dirA = Path.Combine(temp.Root, "pack_a");
        string dirB = Path.Combine(temp.Root, "pack_b");
        string dirConsumer = Path.Combine(temp.Root, "scene_a");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(dirConsumer);

        // Two distinct files with identical filename AND identical PathID = 100
        string sharedAPath = Path.Combine(dirA, "shared.assets");
        string sharedBPath = Path.Combine(dirB, "shared.assets");
        File.WriteAllBytes(sharedAPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(100, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_pack_a"))
            }));
        File.WriteAllBytes(sharedBPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(100, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_pack_b"))
            }));

        // Consumer in pack_a references its standalone sibling "shared.assets" PathID 100
        string consumerPath = Path.Combine(dirA, "consumer_a.assets");
        File.WriteAllBytes(consumerPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(200, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat_a",
                    shaderFileId: 0, shaderPathId: 0,
                    texEnvs: new[] { ("_MainTex", 1, 100L) }))
            },
            externals: new[] { "shared.assets" }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(sharedAPath, sharedBPath, consumerPath);

        Assert.Equal(3, manager.assetsFileList.Count);

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions { BaseDirectory = temp.Root });

        var texANode = Assert.Single(graph.FindNodesByName("tex_pack_a", ClassIDType.Texture2D));
        var texBNode = Assert.Single(graph.FindNodesByName("tex_pack_b", ClassIDType.Texture2D));
        var matANode = Assert.Single(graph.FindNodesByName("mat_a", ClassIDType.Material));

        // Same PathID, distinct canonical FileScopeKeys
        Assert.Equal(100L, texANode.Key.PathId);
        Assert.Equal(100L, texBNode.Key.PathId);
        Assert.NotEqual(texANode.Key.FileScopeKey, texBNode.Key.FileScopeKey);
        Assert.NotEqual(texANode.Key, texBNode.Key);
        Assert.Equal("pack_a/shared.assets#100", texANode.Key.FormattedKey);
        Assert.Equal("pack_b/shared.assets#100", texBNode.Key.FormattedKey);

        Assert.True(ScopedAssetKey.TryParse(texANode.Key.FormattedKey, out var parsedKey));
        Assert.Equal(texANode.Key, parsedKey);

        // mat_a resolves strictly to pack_a/shared.assets#100 (standalone sibling), NOT pack_b/shared.assets#100
        var matDeps = graph.GetDirectDependencies(matANode.Key);
        var texEdge = Assert.Single(matDeps);
        Assert.True(texEdge.IsProven);
        Assert.Equal(DependencyEvidenceKind.ExternalFileReference, texEdge.EvidenceKind);
        Assert.Equal(DependencyResolutionStatus.Resolved, texEdge.ResolutionStatus);
        Assert.Equal("_MainTex", texEdge.RelationLabel);
        Assert.Equal(texANode.Key, texEdge.Target);

        // Impact on tex_pack_a affects mat_a; impact on tex_pack_b has zero consumers
        var impactA = AssetImpactAnalyzer.Analyze(graph, texANode.Key, ImpactOperationKind.Modify);
        var impactB = AssetImpactAnalyzer.Analyze(graph, texBNode.Key, ImpactOperationKind.Modify);

        Assert.Single(impactA.ProvenDirectConsumers, n => n.Key == matANode.Key);
        Assert.Empty(impactB.ProvenDirectConsumers);
        Assert.Empty(impactB.ProvenTransitiveConsumers);
    }

    // =========================================================================
    // 2. Proven vs Heuristic, Missing, Ambiguous, Incompatible, and Circular
    // =========================================================================

    [Fact]
    public void Graph_DistinguishesMissingAmbiguousIncompatibleCircularAndHeuristicEdges()
    {
        using var temp = new TempDir();
        string dupDir1 = Path.Combine(temp.Root, "dup1");
        string dupDir2 = Path.Combine(temp.Root, "dup2");
        string mainDir = Path.Combine(temp.Root, "main");
        Directory.CreateDirectory(dupDir1);
        Directory.CreateDirectory(dupDir2);
        Directory.CreateDirectory(mainDir);

        // Duplicate external filename "common_tex.assets" in two directories (neither is sibling of main/)
        string dup1Path = Path.Combine(dupDir1, "common_tex.assets");
        string dup2Path = Path.Combine(dupDir2, "common_tex.assets");
        File.WriteAllBytes(dup1Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(50, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("dup_tex_1")),
                new SyntheticObj(777, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("heuristic_pathid_tex"))
            }));
        File.WriteAllBytes(dup2Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(50, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("dup_tex_2"))
            }));

        // Main file containing:
        // - PathID 10: Material "hero_mat":
        //     * m_Shader -> PathID 20 (TextAsset -> INCOMPATIBLE!)
        //     * _MainTex -> External #1 ("common_tex.assets") PathID 50 -> AMBIGUOUS (dup1 & dup2)!
        //     * _BumpMap -> External #2 ("unloaded_pack.assets") PathID 777 -> MISSING (+ Heuristic H1 match when enabled!)
        // - PathID 20: TextAsset "not_a_shader"
        // - PathID 25: Texture2D "hero_mat_albedo" (unreferenced -> Heuristic H3 naming match when enabled!)
        // - PathID 30: Transform (m_Father -> 30 self-loop -> CIRCULAR!)
        // - PathID 40, 41, 42: MonoBehaviour 3-node TypeTree cycle (40 -> 41 -> 42 -> 40 -> CIRCULAR!)
        // - PathID 60: AudioSource (TypeTree PPtr<AudioClip> m_audioClip -> PathID 61 AudioClip -> RESOLVED TypeTreeReference!)
        // - PathID 61: AudioClip "sfx_click"
        var monoCycleTypeTree = BuildMonoBehaviourWithPPtrTypeTree("m_Next", "PPtr<$MonoBehaviour>");
        var audioSourceTypeTree = BuildAudioSourceTypeTree();

        string mainPath = Path.Combine(mainDir, "main.assets");
        File.WriteAllBytes(mainPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "hero_mat",
                    shaderFileId: 0, shaderPathId: 20,
                    texEnvs: new[]
                    {
                        ("_MainTex", 1, 50L),
                        ("_BumpMap", 2, 777L)
                    })),
                new SyntheticObj(20, (int)ClassIDType.TextAsset, EncodeTextAsset("not_a_shader", "text")),
                new SyntheticObj(25, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("hero_mat_albedo")),
                new SyntheticObj(30, (int)ClassIDType.Transform, EncodeTransform(
                    gameObjectPathId: 0,
                    childrenPathIds: Array.Empty<long>(),
                    fatherPathId: 30)),
                new SyntheticObj(40, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_a", 0, 41), monoCycleTypeTree),
                new SyntheticObj(41, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_b", 0, 42), monoCycleTypeTree),
                new SyntheticObj(42, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_c", 0, 40), monoCycleTypeTree),
                new SyntheticObj(60, (int)ClassIDType.AudioSource, EncodeAudioSource(gameObjectPathId: 0, clipFileId: 0, clipPathId: 61), audioSourceTypeTree),
                new SyntheticObj(61, (int)ClassIDType.AudioClip, EncodeMinimalAudioClip("sfx_click"))
            },
            externals: new[] { "common_tex.assets", "unloaded_pack.assets" }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(dup1Path, dup2Path, mainPath);

        // 1) Default build (IncludeHeuristicMatches = false)
        var strictGraph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHeuristicMatches = false
            });

        Assert.DoesNotContain(strictGraph.Edges, e => e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch);

        var heroMat = Assert.Single(strictGraph.FindNodesByName("hero_mat", ClassIDType.Material));
        var notShader = Assert.Single(strictGraph.FindNodesByName("not_a_shader", ClassIDType.TextAsset));
        var dupTex1 = Assert.Single(strictGraph.FindNodesByName("dup_tex_1", ClassIDType.Texture2D));
        var dupTex2 = Assert.Single(strictGraph.FindNodesByName("dup_tex_2", ClassIDType.Texture2D));
        var selfTransform = strictGraph.FindNodesInFile("main/main.assets").Single(n => n.Key.PathId == 30);
        var cycleA = Assert.Single(strictGraph.FindNodesByName("cycle_a", ClassIDType.MonoBehaviour));
        var cycleB = Assert.Single(strictGraph.FindNodesByName("cycle_b", ClassIDType.MonoBehaviour));
        var cycleC = Assert.Single(strictGraph.FindNodesByName("cycle_c", ClassIDType.MonoBehaviour));
        var audioSrc = strictGraph.FindNodesInFile("main/main.assets").Single(n => n.Key.PathId == 60);
        var audioClip = Assert.Single(strictGraph.FindNodesByName("sfx_click", ClassIDType.AudioClip));

        var matDeps = strictGraph.GetDirectDependencies(heroMat.Key);

        // Incompatible ClassID (Material.m_Shader -> TextAsset)
        var shaderEdge = Assert.Single(matDeps, e => e.RelationLabel == "m_Shader");
        Assert.Equal(DependencyResolutionStatus.Incompatible, shaderEdge.ResolutionStatus);
        Assert.Equal(notShader.Key, shaderEdge.Target);
        Assert.False(shaderEdge.IsProven);
        Assert.Contains("incompatible", shaderEdge.Reason, StringComparison.OrdinalIgnoreCase);

        // Ambiguous external (dup1 & dup2 both named common_tex.assets with PathID 50)
        var mainTexEdge = Assert.Single(matDeps, e => e.RelationLabel == "_MainTex");
        Assert.Equal(DependencyResolutionStatus.Ambiguous, mainTexEdge.ResolutionStatus);
        Assert.Equal(DependencyEvidenceKind.ExternalFileReference, mainTexEdge.EvidenceKind);
        Assert.Null(mainTexEdge.Target);
        Assert.False(mainTexEdge.IsProven);
        Assert.Equal(2, mainTexEdge.CandidateTargets.Count);
        Assert.Contains(dupTex1.Key, mainTexEdge.CandidateTargets);
        Assert.Contains(dupTex2.Key, mainTexEdge.CandidateTargets);

        // Missing external (unloaded_pack.assets)
        var bumpEdge = Assert.Single(matDeps, e => e.RelationLabel == "_BumpMap");
        Assert.Equal(DependencyResolutionStatus.Missing, bumpEdge.ResolutionStatus);
        Assert.Equal(DependencyEvidenceKind.ExternalFileReference, bumpEdge.EvidenceKind);
        Assert.Null(bumpEdge.Target);
        Assert.False(bumpEdge.IsProven);
        Assert.Equal("unloaded_pack.assets", bumpEdge.ExternalFileName);

        // Self-referential Circular Transform.m_Father
        var fatherEdge = Assert.Single(strictGraph.GetDirectDependencies(selfTransform.Key), e => e.RelationLabel == "m_Father");
        Assert.Equal(DependencyResolutionStatus.Circular, fatherEdge.ResolutionStatus);
        Assert.Equal(selfTransform.Key, fatherEdge.Target);
        Assert.False(fatherEdge.IsProven);

        // 3-node TypeTree cycle (cycle_a -> cycle_b -> cycle_c -> cycle_a)
        var cycleClosingEdge = Assert.Single(strictGraph.GetDirectDependencies(cycleC.Key), e => e.RelationLabel == "m_Next");
        Assert.Equal(DependencyResolutionStatus.Circular, cycleClosingEdge.ResolutionStatus);
        Assert.Equal(cycleA.Key, cycleClosingEdge.Target);
        Assert.False(cycleClosingEdge.IsProven);

        // Cycle-safe traversals & path explanations
        var transitiveFromA = strictGraph.GetTransitiveDependencies(cycleA.Key);
        Assert.Equal(2, transitiveFromA.Count);
        Assert.Contains(transitiveFromA, n => n.Key == cycleB.Key);
        Assert.Contains(transitiveFromA, n => n.Key == cycleC.Key);

        var consumersOfA = strictGraph.GetTransitiveConsumers(cycleA.Key);
        Assert.Equal(2, consumersOfA.Count);
        Assert.Contains(consumersOfA, n => n.Key == cycleB.Key);
        Assert.Contains(consumersOfA, n => n.Key == cycleC.Key);

        var pathsAToC = strictGraph.ExplainReferencePaths(cycleA.Key, cycleC.Key);
        var pathAC = Assert.Single(pathsAToC);
        Assert.Equal(2, pathAC.HopCount);
        Assert.True(pathAC.IsFullyProven);
        Assert.Contains("m_Next", pathAC.Explanation, StringComparison.Ordinal);

        var selfPaths = strictGraph.ExplainReferencePaths(selfTransform.Key, selfTransform.Key);
        var selfPath = Assert.Single(selfPaths);
        Assert.Single(selfPath.Edges);
        Assert.Equal(DependencyResolutionStatus.Circular, selfPath.Edges[0].ResolutionStatus);
        Assert.False(selfPath.IsFullyProven);

        // TypeTree AudioSource -> AudioClip proven edge
        var audioEdge = Assert.Single(strictGraph.GetDirectDependencies(audioSrc.Key), e => e.RelationLabel == "m_audioClip");
        Assert.Equal(DependencyEvidenceKind.TypeTreeReference, audioEdge.EvidenceKind);
        Assert.Equal(DependencyResolutionStatus.Resolved, audioEdge.ResolutionStatus);
        Assert.Equal(audioClip.Key, audioEdge.Target);
        Assert.True(audioEdge.IsProven);

        // Broken edges summary covers Missing, Ambiguous, Incompatible, and Circular
        var broken = strictGraph.GetBrokenEdges();
        Assert.Contains(broken, e => e.ResolutionStatus == DependencyResolutionStatus.Missing);
        Assert.Contains(broken, e => e.ResolutionStatus == DependencyResolutionStatus.Ambiguous);
        Assert.Contains(broken, e => e.ResolutionStatus == DependencyResolutionStatus.Incompatible);
        Assert.Contains(broken, e => e.ResolutionStatus == DependencyResolutionStatus.Circular);

        // 2) Opt-in heuristic mode (IncludeHeuristicMatches = true)
        var heuristicGraph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHeuristicMatches = true
            });

        var heroAlbedo = Assert.Single(heuristicGraph.FindNodesByName("hero_mat_albedo", ClassIDType.Texture2D));
        var heuristicPathTex = Assert.Single(heuristicGraph.FindNodesByName("heuristic_pathid_tex", ClassIDType.Texture2D));

        // Heuristic edges excluded by default, returned when includeHeuristic = true, NEVER IsProven!
        Assert.DoesNotContain(
            heuristicGraph.GetDirectDependencies(heroMat.Key, includeHeuristic: false),
            e => e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch);

        var matDepsWithHeuristic = heuristicGraph.GetDirectDependencies(heroMat.Key, includeHeuristic: true);
        var namingHeuristic = Assert.Single(matDepsWithHeuristic, e => e.Target == heroAlbedo.Key);
        Assert.Equal(DependencyEvidenceKind.HeuristicMatch, namingHeuristic.EvidenceKind);
        Assert.False(namingHeuristic.IsProven);

        var pathIdHeuristic = Assert.Single(matDepsWithHeuristic, e => e.Target == heuristicPathTex.Key);
        Assert.Equal(DependencyEvidenceKind.HeuristicMatch, pathIdHeuristic.EvidenceKind);
        Assert.False(pathIdHeuristic.IsProven);

        // Orphans still report heuristic-only assets when includeHeuristic = false
        Assert.Contains(heuristicGraph.GetOrphanNodes(includeHeuristic: false), n => n.Key == heroAlbedo.Key);
        Assert.DoesNotContain(heuristicGraph.GetOrphanNodes(includeHeuristic: true), n => n.Key == heroAlbedo.Key);
    }

    // =========================================================================
    // 3. Incremental Delta Updates Without Rebuilding Untouched Files
    // =========================================================================

    [Fact]
    public void ApplyDelta_AddModifyRemoveFiles_UpdatesAffectedCrossFileEdgesWithoutReparsingUntouchedFiles()
    {
        using var temp = new TempDir();
        string consumerDir = Path.Combine(temp.Root, "consumer");
        string untouchedDir = Path.Combine(temp.Root, "untouched");
        string extDir1 = Path.Combine(temp.Root, "ext1");
        string extDir2 = Path.Combine(temp.Root, "ext2");
        Directory.CreateDirectory(consumerDir);
        Directory.CreateDirectory(untouchedDir);
        Directory.CreateDirectory(extDir1);
        Directory.CreateDirectory(extDir2);

        string consumerPath = Path.Combine(consumerDir, "scene_mat.assets");
        File.WriteAllBytes(consumerPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "ext_consumer_mat",
                    shaderFileId: 0, shaderPathId: 0,
                    texEnvs: new[] { ("_MainTex", 1, 500L) }))
            },
            externals: new[] { "textures_pack.assets" }));

        string untouchedPath = Path.Combine(untouchedDir, "independent.assets");
        File.WriteAllBytes(untouchedPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.TextAsset, EncodeTextAsset("untouched_note", "hello"))
            }));

        using var initialMgr = new AssetsManager { AutoLoadExternalDependencies = false };
        initialMgr.LoadFiles(consumerPath, untouchedPath);

        var graph = AssetDependencyGraph.Build(
            initialMgr.assetsFileList,
            new DependencyGraphBuildOptions { BaseDirectory = temp.Root });

        string consumerScope = graph.GetFileScopeKey(initialMgr.assetsFileList.Single(f => f.fileName == "scene_mat.assets"));
        string untouchedScope = graph.GetFileScopeKey(initialMgr.assetsFileList.Single(f => f.fileName == "independent.assets"));
        var matKey = new ScopedAssetKey(consumerScope, 10);

        Assert.Equal(1, graph.RebuildCount);
        Assert.Equal(0, graph.IncrementalUpdateCount);
        Assert.Equal(2, graph.LastUpdatedFilesCount);
        Assert.Equal(1, graph.GetFileParseCount(consumerScope));
        Assert.Equal(1, graph.GetFileParseCount(untouchedScope));

        // Initially Missing because textures_pack.assets is not loaded
        var initialEdge = Assert.Single(graph.GetDirectDependencies(matKey));
        Assert.Equal(DependencyResolutionStatus.Missing, initialEdge.ResolutionStatus);

        // Delta 1: ADD ext1/textures_pack.assets -> previously Missing edge becomes Resolved!
        string ext1Path = Path.Combine(extDir1, "textures_pack.assets");
        File.WriteAllBytes(ext1Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(500, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_v1"))
            }));

        using var add1Mgr = new AssetsManager { AutoLoadExternalDependencies = false };
        add1Mgr.LoadFiles(ext1Path);
        var ext1File = Assert.Single(add1Mgr.assetsFileList);
        string ext1Scope = graph.GetFileScopeKey(ext1File);

        graph.ApplyDelta(new[] { ext1File }, removedFileScopeKeys: null);

        Assert.Equal(1, graph.RebuildCount); // Still 1 — incremental only!
        Assert.Equal(1, graph.IncrementalUpdateCount);
        Assert.Equal(1, graph.LastUpdatedFilesCount);
        Assert.Equal(1, graph.GetFileParseCount(consumerScope));  // NOT re-parsed!
        Assert.Equal(1, graph.GetFileParseCount(untouchedScope)); // NOT re-parsed!
        Assert.Equal(1, graph.GetFileParseCount(ext1Scope));

        var resolvedEdge = Assert.Single(graph.GetDirectDependencies(matKey));
        Assert.Equal(DependencyResolutionStatus.Resolved, resolvedEdge.ResolutionStatus);
        Assert.True(resolvedEdge.IsProven);
        Assert.Equal(new ScopedAssetKey(ext1Scope, 500), resolvedEdge.Target);

        // Delta 2: ADD duplicate ext2/textures_pack.assets -> edge transitions to Ambiguous!
        string ext2Path = Path.Combine(extDir2, "textures_pack.assets");
        File.WriteAllBytes(ext2Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(500, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_v2_dup"))
            }));

        using var add2Mgr = new AssetsManager { AutoLoadExternalDependencies = false };
        add2Mgr.LoadFiles(ext2Path);
        var ext2File = Assert.Single(add2Mgr.assetsFileList);
        string ext2Scope = graph.GetFileScopeKey(ext2File);

        graph.ApplyDelta(new[] { ext2File }, removedFileScopeKeys: null);

        Assert.Equal(1, graph.RebuildCount);
        Assert.Equal(2, graph.IncrementalUpdateCount);
        Assert.Equal(1, graph.LastUpdatedFilesCount);
        Assert.Equal(1, graph.GetFileParseCount(untouchedScope)); // STILL never re-parsed!

        var ambEdge = Assert.Single(graph.GetDirectDependencies(matKey));
        Assert.Equal(DependencyResolutionStatus.Ambiguous, ambEdge.ResolutionStatus);
        Assert.Null(ambEdge.Target);
        Assert.False(ambEdge.IsProven);
        Assert.Equal(2, ambEdge.CandidateTargets.Count);

        // Delta 3: REMOVE ext2/textures_pack.assets -> edge resolves cleanly back to ext1!
        graph.ApplyDelta(addedOrUpdatedFiles: null, removedFileScopeKeys: new[] { ext2Scope });

        Assert.Equal(3, graph.IncrementalUpdateCount);
        Assert.Equal(1, graph.LastUpdatedFilesCount);
        Assert.False(graph.TryGetNode(new ScopedAssetKey(ext2Scope, 500), out _));

        var restoredEdge = Assert.Single(graph.GetDirectDependencies(matKey));
        Assert.Equal(DependencyResolutionStatus.Resolved, restoredEdge.ResolutionStatus);
        Assert.Equal(new ScopedAssetKey(ext1Scope, 500), restoredEdge.Target);

        // Delta 4: MODIFY ext1/textures_pack.assets replacing PathID 500 with incompatible TextAsset -> Incompatible!
        File.WriteAllBytes(ext1Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(500, (int)ClassIDType.TextAsset, EncodeTextAsset("wrong_type_asset", "oops"))
            }));

        using var mod1Mgr = new AssetsManager { AutoLoadExternalDependencies = false };
        mod1Mgr.LoadFiles(ext1Path);
        graph.ApplyDelta(mod1Mgr.assetsFileList, removedFileScopeKeys: null);

        Assert.Equal(1, graph.RebuildCount);
        Assert.Equal(4, graph.IncrementalUpdateCount);
        Assert.Equal(2, graph.GetFileParseCount(ext1Scope));      // Updated file re-parsed once
        Assert.Equal(1, graph.GetFileParseCount(consumerScope));  // Consumer never re-parsed!
        Assert.Equal(1, graph.GetFileParseCount(untouchedScope)); // Untouched never re-parsed!

        var incompatEdge = Assert.Single(graph.GetDirectDependencies(matKey));
        Assert.Equal(DependencyResolutionStatus.Incompatible, incompatEdge.ResolutionStatus);
        Assert.False(incompatEdge.IsProven);
    }

    // =========================================================================
    // 4. Impact Analysis Across All Operations + Multi-File + Selective Closure
    // =========================================================================

    [Fact]
    public void ImpactAnalyzer_AllOperations_SeparatesProvenHeuristicAmbiguousAndComputesSelectiveClosure()
    {
        using var temp = new TempDir();
        string baseDir = Path.Combine(temp.Root, "core");
        string consumerDir = Path.Combine(temp.Root, "characters");
        string sceneDir = Path.Combine(temp.Root, "scenes");
        string dupDir = Path.Combine(temp.Root, "override_dup");
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(consumerDir);
        Directory.CreateDirectory(sceneDir);
        Directory.CreateDirectory(dupDir);

        // core/shared_tex.assets: Texture2D (PathID 10) "base_albedo" + unreferenced Texture2D (PathID 11) "char_mat_roughness"
        string corePath = Path.Combine(baseDir, "shared_tex.assets");
        File.WriteAllBytes(corePath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("base_albedo")),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("char_mat_roughness"))
            }));

        // characters/char_pack.assets: Material "char_mat" (PathID 20) -> core/shared_tex.assets#10
        // + MeshRenderer (PathID 21) -> char_mat (PathID 20)
        // + GameObject "HeroModel" (PathID 22) -> MeshRenderer (PathID 21)
        string charPath = Path.Combine(consumerDir, "char_pack.assets");
        File.WriteAllBytes(charPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "char_mat",
                    shaderFileId: 0, shaderPathId: 0,
                    texEnvs: new[] { ("_MainTex", 1, 10L) })),
                new SyntheticObj(21, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(
                    gameObjectPathId: 22,
                    materialPathIds: new[] { 20L })),
                new SyntheticObj(22, (int)ClassIDType.GameObject, EncodeGameObject("HeroModel", new[] { 21L }))
            },
            externals: new[] { "core/shared_tex.assets" }));

        // scenes/level1.assets: MonoBehaviour "LevelDirector" (PathID 30) -> characters/char_pack.assets#22 (HeroModel)
        var directorTree = BuildMonoBehaviourWithPPtrTypeTree("m_Hero", "PPtr<$GameObject>");
        string scenePath = Path.Combine(sceneDir, "level1.assets");
        File.WriteAllBytes(scenePath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(30, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("LevelDirector", 1, 22), directorTree)
            },
            externals: new[] { "characters/char_pack.assets" }));

        // Also add a duplicate-named file "dup_target.assets" referenced ambiguously to verify ambiguous impact warnings
        string dupA = Path.Combine(dupDir, "a", "dup_target.assets");
        string dupB = Path.Combine(dupDir, "b", "dup_target.assets");
        Directory.CreateDirectory(Path.GetDirectoryName(dupA)!);
        Directory.CreateDirectory(Path.GetDirectoryName(dupB)!);
        File.WriteAllBytes(dupA, BuildSyntheticSerializedFile(new[] { new SyntheticObj(99, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("dup_a")) }));
        File.WriteAllBytes(dupB, BuildSyntheticSerializedFile(new[] { new SyntheticObj(99, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("dup_b")) }));
        string ambConsumerPath = Path.Combine(sceneDir, "amb_consumer.assets");
        File.WriteAllBytes(ambConsumerPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(40, (int)ClassIDType.Material, EncodeMinimalMaterial("amb_mat", 0, 0, new[] { ("_MainTex", 1, 99L) }))
            },
            externals: new[] { "dup_target.assets" }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(corePath, charPath, scenePath, dupA, dupB, ambConsumerPath);

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHeuristicMatches = true,
                AddressablesLinks = new[]
                {
                    new AddressablesCatalogDependencyLink
                    {
                        SourceBundleFileName = "level1.assets",
                        TargetBundleFileName = "char_pack.assets"
                    }
                }
            });

        // Addressables link recorded as proven AddressablesCatalog edge
        Assert.Contains(graph.Edges, e => e.EvidenceKind == DependencyEvidenceKind.AddressablesCatalog && e.IsProven);

        var baseAlbedo = Assert.Single(graph.FindNodesByName("base_albedo", ClassIDType.Texture2D));
        var charMat = Assert.Single(graph.FindNodesByName("char_mat", ClassIDType.Material));
        var heroModel = Assert.Single(graph.FindNodesByName("HeroModel", ClassIDType.GameObject));
        var levelDirector = Assert.Single(graph.FindNodesByName("LevelDirector", ClassIDType.MonoBehaviour));
        var roughnessHeuristicTex = Assert.Single(graph.FindNodesByName("char_mat_roughness", ClassIDType.Texture2D));
        var dupANode = Assert.Single(graph.FindNodesByName("dup_a", ClassIDType.Texture2D));

        // 1) Modify base_albedo: proven direct = char_mat; proven transitive includes MeshRenderer, HeroModel, LevelDirector
        var modifyReport = AssetImpactAnalyzer.Analyze(graph, baseAlbedo.Key, ImpactOperationKind.Modify);
        Assert.Equal(ImpactOperationKind.Modify, modifyReport.Operation);
        Assert.Single(modifyReport.ProvenDirectConsumers, n => n.Key == charMat.Key);
        Assert.Contains(modifyReport.ProvenTransitiveConsumers, n => n.Key == heroModel.Key);
        Assert.Contains(modifyReport.ProvenTransitiveConsumers, n => n.Key == levelDirector.Key);
        Assert.Contains("characters/char_pack.assets", modifyReport.AffectedExternalFiles);
        Assert.Contains("scenes/level1.assets", modifyReport.AffectedExternalFiles);
        Assert.DoesNotContain("core/shared_tex.assets", modifyReport.AffectedExternalFiles);

        // 2) Modify char_mat_roughness (heuristic-only association): ZERO proven consumers, 1 heuristic association!
        var heuristicImpact = AssetImpactAnalyzer.Analyze(graph, roughnessHeuristicTex.Key, ImpactOperationKind.Modify);
        Assert.Empty(heuristicImpact.ProvenDirectConsumers);
        Assert.Empty(heuristicImpact.ProvenTransitiveConsumers);
        var heurAssoc = Assert.Single(heuristicImpact.HeuristicAssociations);
        Assert.Equal(DependencyEvidenceKind.HeuristicMatch, heurAssoc.EvidenceKind);
        Assert.False(heurAssoc.IsProven);
        Assert.Equal(charMat.Key, heurAssoc.Source);
        Assert.Equal(roughnessHeuristicTex.Key, heurAssoc.Target);

        // 3) Replace HeroModel: SelectiveExportClosure includes HeroModel, MeshRenderer, char_mat, base_albedo (and NOT heuristic roughness!)
        var replaceHeroReport = AssetImpactAnalyzer.Analyze(graph, heroModel.Key, ImpactOperationKind.Replace);
        Assert.Contains(replaceHeroReport.SelectiveExportClosure, n => n.Key == heroModel.Key);
        Assert.Contains(replaceHeroReport.SelectiveExportClosure, n => n.Key == charMat.Key);
        Assert.Contains(replaceHeroReport.SelectiveExportClosure, n => n.Key == baseAlbedo.Key);
        Assert.DoesNotContain(replaceHeroReport.SelectiveExportClosure, n => n.Key == roughnessHeuristicTex.Key);
        Assert.Single(replaceHeroReport.ProvenDirectConsumers, n => n.Key == levelDirector.Key);

        // 4) Remove base_albedo: emits DanglingReferenceRisk warning
        var removeReport = AssetImpactAnalyzer.Analyze(graph, baseAlbedo.Key, ImpactOperationKind.Remove);
        Assert.Contains(removeReport.AmbiguousOrBrokenWarnings, w => w.Kind == ImpactWarningKind.DanglingReferenceRisk);
        Assert.Contains("dangling", removeReport.ToSummaryString(), StringComparison.OrdinalIgnoreCase);

        // 5) ChangeIdentity on base_albedo: emits IdentityRemapRequired warning & identifies exact file needing PPtr rewrite
        var identityReport = AssetImpactAnalyzer.Analyze(graph, baseAlbedo.Key, ImpactOperationKind.ChangeIdentity);
        Assert.Contains(identityReport.AmbiguousOrBrokenWarnings, w => w.Kind == ImpactWarningKind.IdentityRemapRequired);
        Assert.Single(identityReport.DirectReferenceFilesRequiringRewrite, f => f == "characters/char_pack.assets");

        // 6) Ambiguous candidate impact: ZERO proven consumers, explicit AmbiguousReference warning!
        var ambReport = AssetImpactAnalyzer.Analyze(graph, dupANode.Key, ImpactOperationKind.Modify);
        Assert.Empty(ambReport.ProvenDirectConsumers);
        var ambWarn = Assert.Single(ambReport.AmbiguousOrBrokenWarnings, w => w.Kind == ImpactWarningKind.AmbiguousReference);
        Assert.Equal(2, ambWarn.CandidateTargets.Count);

        // 7) Versioned JSON serialization for both graph & impact report
        using var reportJson = JsonDocument.Parse(identityReport.ToJson());
        Assert.Equal(AssetImpactReport.CurrentSchemaVersion, reportJson.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal("ChangeIdentity", reportJson.RootElement.GetProperty("Operation").GetString());
        Assert.True(reportJson.RootElement.GetProperty("ProvenTransitiveConsumers").GetArrayLength() >= 3);
        Assert.True(reportJson.RootElement.GetProperty("AffectedExternalFiles").GetArrayLength() >= 2);
        Assert.False(string.IsNullOrWhiteSpace(identityReport.ToSummaryString()));
    }

    // =========================================================================
    // 5. Real Committed Unity Editor Fixtures (2019.4, 2022.3, 6000.0, 6000.5)
    // =========================================================================

    [Theory]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
    public void RealUnityFixtures_FixtureBundle_VerifiesProvenChainsImpactGroupingAndJsonExport(string relativeBundlePath)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(relativeBundlePath));
        Assert.NotEmpty(manager.assetsFileList);

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions { BaseDirectory = UnityFixtureCorpus.Root });

        // Healthy Unity prefab bundle must have zero false-positive Circular broken edges
        Assert.DoesNotContain(graph.GetBrokenEdges(), e => e.ResolutionStatus == DependencyResolutionStatus.Circular);

        var fixtureRoot = Assert.Single(graph.FindNodesByName("FixtureRoot", ClassIDType.GameObject));
        var meshRenderer = Assert.Single(graph.Nodes, n => n.Type == ClassIDType.MeshRenderer);
        var skinnedRenderer = Assert.Single(graph.Nodes, n => n.Type == ClassIDType.SkinnedMeshRenderer);
        var fixtureMat = Assert.Single(graph.FindNodesByName("fixture_mat", ClassIDType.Material));
        var fixtureGrid = Assert.Single(graph.FindNodesByName("fixture_grid", ClassIDType.Mesh));
        var fixtureSkinned = Assert.Single(graph.FindNodesByName("fixture_skinned", ClassIDType.Mesh));
        var fixtureUnlit = Assert.Single(graph.FindNodesByName("Fixture/Unlit", ClassIDType.Shader));
        var texRgba32 = Assert.Single(graph.FindNodesByName("tex_rgba32", ClassIDType.Texture2D));
        var texDxt5 = Assert.Single(graph.FindNodesByName("tex_dxt5", ClassIDType.Texture2D));
        var fixtureCtrl = Assert.Single(graph.FindNodesByName("fixture_ctrl", ClassIDType.AnimatorController));
        var fixtureMove = Assert.Single(graph.FindNodesByName("fixture_move", ClassIDType.AnimationClip));

        // Proven reference path chains from FixtureRoot
        var rootToTexPaths = graph.ExplainReferencePaths(fixtureRoot.Key, texRgba32.Key);
        Assert.NotEmpty(rootToTexPaths);
        Assert.Contains(rootToTexPaths, p => p.IsFullyProven
            && p.Edges.Any(e => e.Target == meshRenderer.Key)
            && p.Edges.Any(e => e.Target == fixtureMat.Key)
            && p.Edges.Any(e => e.Target == texRgba32.Key));

        var rootToShaderPaths = graph.ExplainReferencePaths(fixtureRoot.Key, fixtureUnlit.Key);
        Assert.NotEmpty(rootToShaderPaths);
        Assert.Contains(rootToShaderPaths, p => p.IsFullyProven
            && p.Edges.Any(e => e.Target == fixtureMat.Key && e.RelationLabel.StartsWith("m_Materials", StringComparison.Ordinal))
            && p.Edges.Any(e => e.Target == fixtureUnlit.Key && e.RelationLabel == "m_Shader"));

        var rootToGridPaths = graph.ExplainReferencePaths(fixtureRoot.Key, fixtureGrid.Key);
        Assert.Contains(rootToGridPaths, p => p.IsFullyProven && p.Edges.Any(e => e.RelationLabel == "m_Mesh"));

        var rootToSkinnedPaths = graph.ExplainReferencePaths(fixtureRoot.Key, fixtureSkinned.Key);
        Assert.NotEmpty(rootToSkinnedPaths);
        Assert.Contains(rootToSkinnedPaths, p => p.IsFullyProven
            && p.Edges.Any(e => e.Target == skinnedRenderer.Key)
            && p.Edges.Any(e => e.Target == fixtureSkinned.Key && e.RelationLabel == "m_Mesh"));

        // MonoBehaviour TypeTree PPtr extraction: FixtureRoot -> FixtureBehaviour -> tex_dxt5
        var rootToDxt5Paths = graph.ExplainReferencePaths(fixtureRoot.Key, texDxt5.Key);
        Assert.Contains(rootToDxt5Paths, p => p.IsFullyProven
            && p.Edges.Any(e => e.EvidenceKind == DependencyEvidenceKind.TypeTreeReference && e.Target == texDxt5.Key));

        // Animator -> AnimatorController -> AnimationClip chain
        var rootToClipPaths = graph.ExplainReferencePaths(fixtureRoot.Key, fixtureMove.Key);
        Assert.Contains(rootToClipPaths, p => p.IsFullyProven
            && p.Edges.Any(e => e.Target == fixtureCtrl.Key && e.RelationLabel == "m_Controller")
            && p.Edges.Any(e => e.Target == fixtureMove.Key));

        // Shared resources: fixture_mat is shared across MeshRenderer, SkinnedMeshRenderer, and FixtureBehaviour
        var shared = graph.GetSharedResources(minConsumerCount: 2);
        Assert.Contains(shared, s => s.Node.Key == fixtureMat.Key && s.ConsumerCount >= 3);

        // Orphan detection: unused TextAsset "notes" is orphan, while referenced tex_rgba32 is NOT
        var orphans = graph.GetOrphanNodes();
        Assert.Contains(orphans, n => n.Name == "notes" && n.Type == ClassIDType.TextAsset);
        Assert.DoesNotContain(orphans, n => n.Key == texRgba32.Key);

        // Node grouping checks
        Assert.NotEmpty(graph.GroupNodes(AssetGroupingKind.Hierarchy));
        Assert.Contains(graph.GroupNodes(AssetGroupingKind.Material), g => g.GroupKey == "fixture_mat");
        Assert.NotEmpty(graph.GroupNodes(AssetGroupingKind.Skeleton));
        Assert.Contains(graph.GroupNodes(AssetGroupingKind.Prefab), g => g.GroupKey.EndsWith("fixtureroot.prefab", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(graph.GroupNodes(AssetGroupingKind.Container));

        // Impact analysis: modifying tex_rgba32 or fixture_mat identifies FixtureRoot as proven transitive consumer
        var texImpact = AssetImpactAnalyzer.Analyze(graph, texRgba32.Key, ImpactOperationKind.Modify);
        Assert.Contains(texImpact.ProvenDirectConsumers, n => n.Key == fixtureMat.Key);
        Assert.Contains(texImpact.ProvenTransitiveConsumers, n => n.Key == fixtureRoot.Key);
        Assert.Contains(texImpact.ProvenTransitiveConsumers, n => n.Key == meshRenderer.Key);
        Assert.Contains(texImpact.ProvenTransitiveConsumers, n => n.Key == skinnedRenderer.Key);
        Assert.Empty(texImpact.HeuristicAssociations);

        var matImpact = AssetImpactAnalyzer.Analyze(graph, fixtureMat.Key, ImpactOperationKind.Modify);
        Assert.Contains(matImpact.ProvenDirectConsumers, n => n.Key == meshRenderer.Key);
        Assert.Contains(matImpact.ProvenDirectConsumers, n => n.Key == skinnedRenderer.Key);
        Assert.Contains(matImpact.ProvenTransitiveConsumers, n => n.Key == fixtureRoot.Key);

        // Selective export closure of FixtureRoot covers full proven dependency tree
        var exportReport = AssetImpactAnalyzer.Analyze(graph, fixtureRoot.Key, ImpactOperationKind.Replace);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == fixtureRoot.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == fixtureGrid.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == fixtureSkinned.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == fixtureMat.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == fixtureUnlit.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == texRgba32.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == texDxt5.Key);
        Assert.Contains(exportReport.SelectiveExportClosure, n => n.Key == fixtureMove.Key);

        // JSON schema export check
        string graphJsonText = graph.ExportToJson();
        using var doc = JsonDocument.Parse(graphJsonText);
        Assert.Equal(AssetDependencyGraph.CurrentSchemaVersion, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(graph.NodeCount, doc.RootElement.GetProperty("NodeCount").GetInt32());
        Assert.Equal(graph.EdgeCount, doc.RootElement.GetProperty("EdgeCount").GetInt32());
        Assert.True(doc.RootElement.GetProperty("ProvenEdgeCount").GetInt32() > 0);
    }

    [Theory]
    [InlineData("2019.4/StandaloneWindows64/hdr-terrain")]
    [InlineData("2022.3/StandaloneWindows64/hdr-terrain")]
    [InlineData("6000.0/StandaloneWindows64/hdr-terrain")]
    public void RealUnityFixtures_HdrTerrainBundle_VerifiesTerrainChainAndOrphanHdrTextures(string relativeBundlePath)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(relativeBundlePath));

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions { BaseDirectory = UnityFixtureCorpus.Root });

        Assert.DoesNotContain(graph.GetBrokenEdges(), e => e.ResolutionStatus == DependencyResolutionStatus.Circular);

        var terrainGo = Assert.Single(graph.FindNodesByName("FixtureTerrain", ClassIDType.GameObject));
        var terrainComp = Assert.Single(graph.Nodes, n => n.Type == ClassIDType.Terrain);
        var terrainData = Assert.Single(graph.FindNodesByName("fixture_terrain_data", ClassIDType.TerrainData));
        var grassLayer = Assert.Single(graph.FindNodesByName("layer_grass", ClassIDType.TerrainLayer));
        var grassTex = Assert.Single(graph.FindNodesByName("tex_terrain_grass", ClassIDType.Texture2D));
        var hdrHalf = Assert.Single(graph.FindNodesByName("tex_hdr_half", ClassIDType.Texture2D));
        var hdrFloat = Assert.Single(graph.FindNodesByName("tex_hdr_float", ClassIDType.Texture2D));

        // FixtureTerrain -> Terrain -> fixture_terrain_data -> layer_grass -> tex_terrain_grass
        var paths = graph.ExplainReferencePaths(terrainGo.Key, grassTex.Key);
        Assert.Contains(paths, p => p.IsFullyProven
            && p.Edges.Any(e => e.Target == terrainComp.Key)
            && p.Edges.Any(e => e.Target == terrainData.Key && e.RelationLabel == "m_TerrainData")
            && p.Edges.Any(e => e.Target == grassLayer.Key)
            && p.Edges.Any(e => e.Target == grassTex.Key && e.RelationLabel == "m_DiffuseTexture"));

        // Modifying grass diffuse texture impacts layer_grass (direct) and FixtureTerrain (transitive)
        var impact = AssetImpactAnalyzer.Analyze(graph, grassTex.Key, ImpactOperationKind.Modify);
        Assert.Contains(impact.ProvenDirectConsumers, n => n.Key == grassLayer.Key);
        Assert.Contains(impact.ProvenTransitiveConsumers, n => n.Key == terrainData.Key);
        Assert.Contains(impact.ProvenTransitiveConsumers, n => n.Key == terrainGo.Key);

        // Standalone HDR textures are orphans
        var orphans = graph.GetOrphanNodes();
        Assert.Contains(orphans, n => n.Key == hdrHalf.Key);
        Assert.Contains(orphans, n => n.Key == hdrFloat.Key);
    }

    [Theory]
    [InlineData("2019.4/StandaloneWindows64/sprites")]
    [InlineData("2022.3/StandaloneWindows64/sprites")]
    [InlineData("6000.0/StandaloneWindows64/sprites")]
    [InlineData("6000.5/StandaloneWindows64/sprites")]
    public void RealUnityFixtures_SpritesBundle_VerifiesSpriteAtlasAndTextureDependencies(string relativeBundlePath)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(relativeBundlePath));

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions { BaseDirectory = UnityFixtureCorpus.Root });

        // Reciprocal SpriteAtlas <-> Sprite links must NEVER produce false Circular errors
        Assert.DoesNotContain(graph.GetBrokenEdges(), e => e.ResolutionStatus == DependencyResolutionStatus.Circular);

        var atlas = Assert.Single(graph.Nodes, n => n.Type == ClassIDType.SpriteAtlas);
        var sprites = graph.Nodes.Where(n => n.Type == ClassIDType.Sprite).ToList();
        Assert.Equal(12, sprites.Count);

        var atlasDeps = graph.GetDirectDependencies(atlas.Key);
        Assert.Contains(atlasDeps, e => e.IsProven && e.RelationLabel.StartsWith("m_PackedSprites[", StringComparison.Ordinal));
        var atlasTexEdge = Assert.Single(atlasDeps, e => e.IsProven && e.RelationLabel.EndsWith(".texture", StringComparison.Ordinal));
        Assert.True(atlasTexEdge.Target.HasValue);

        // Modifying the atlas texture impacts SpriteAtlas and packed Sprites
        var impact = AssetImpactAnalyzer.Analyze(graph, atlasTexEdge.Target!.Value, ImpactOperationKind.Modify);
        Assert.Contains(impact.ProvenDirectConsumers, n => n.Key == atlas.Key);
        Assert.Contains(impact.ProvenTransitiveConsumers, n => n.Type == ClassIDType.Sprite);
    }

    // =========================================================================
    // Synthetic SerializedFile Builders (Format 22 / Unity 2022.3)
    // =========================================================================

    private sealed record SyntheticObj(
        long PathId,
        int ClassId,
        byte[] Payload,
        IReadOnlyList<SyntheticTypeTreeNode>? TypeTree = null);

    private readonly record struct SyntheticTypeTreeNode(
        int Level,
        string Type,
        string Name,
        int ByteSize,
        byte TypeFlags,
        int MetaFlag);

    private static byte[] BuildSyntheticSerializedFile(
        IReadOnlyList<SyntheticObj> objects,
        IReadOnlyList<string>? externals = null)
    {
        const int headerSize = 48;
        bool hasAnyTypeTree = objects.Any(static o => o.TypeTree is { Count: > 0 });

        // Group distinct types by (ClassId, hasTypeTree)
        var typeSpecs = new List<(int ClassId, IReadOnlyList<SyntheticTypeTreeNode>? Tree)>();
        var objTypeIndices = new int[objects.Count];

        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            int existingIdx = -1;
            for (int t = 0; t < typeSpecs.Count; t++)
            {
                if (typeSpecs[t].ClassId == obj.ClassId && ReferenceEquals(typeSpecs[t].Tree, obj.TypeTree))
                {
                    existingIdx = t;
                    break;
                }
            }

            if (existingIdx < 0)
            {
                existingIdx = typeSpecs.Count;
                typeSpecs.Add((obj.ClassId, obj.TypeTree));
            }

            objTypeIndices[i] = existingIdx;
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8);

        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes("2022.3.42f1\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(hasAnyTypeTree);

        // Types
        bw.Write(typeSpecs.Count);
        for (int t = 0; t < typeSpecs.Count; t++)
        {
            var (classId, tree) = typeSpecs[t];
            bw.Write(classId);
            bw.Write(false); // m_IsStrippedType
            bw.Write((short)-1); // m_ScriptTypeIndex
            if (classId == (int)ClassIDType.MonoBehaviour)
            {
                bw.Write(new byte[16]); // m_ScriptID
            }
            bw.Write(new byte[16]); // m_OldTypeHash

            if (hasAnyTypeTree)
            {
                WriteTypeTreeBlob(bw, tree ?? Array.Empty<SyntheticTypeTreeNode>());
                bw.Write(0); // m_TypeDependencies count
            }
        }

        // Objects
        bw.Write(objects.Count);
        long dataStart = 0;
        for (int i = 0; i < objects.Count; i++)
        {
            Align4(bw, ms);
            bw.Write(objects[i].PathId);
            bw.Write(dataStart);
            bw.Write((uint)objects[i].Payload.Length);
            bw.Write(objTypeIndices[i]);
            dataStart += (objects[i].Payload.Length + 7) & ~7;
        }

        bw.Write(0); // m_ScriptTypes

        // Externals
        int extCount = externals?.Count ?? 0;
        bw.Write(extCount);
        for (int e = 0; e < extCount; e++)
        {
            bw.Write((byte)0); // tempEmpty
            bw.Write(new byte[16]); // guid
            bw.Write(0); // type
            bw.Write(Encoding.UTF8.GetBytes(externals![e]));
            bw.Write((byte)0);
        }

        bw.Write(0); // m_RefTypes
        bw.Write((byte)0); // userInformation

        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0)
        {
            bw.Write((byte)0);
        }

        long dataOffset = ms.Position;
        for (int i = 0; i < objects.Count; i++)
        {
            bw.Write(objects[i].Payload);
            while ((ms.Position - dataOffset) % 8 != 0)
            {
                bw.Write((byte)0);
            }
        }

        bw.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), (uint)SerializedFileFormatVersion.LargeFilesSupport);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static void WriteTypeTreeBlob(BinaryWriter bw, IReadOnlyList<SyntheticTypeTreeNode> nodes)
    {
        var strBuf = new MemoryStream();
        var strOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);

        uint InternString(string value)
        {
            if (strOffsets.TryGetValue(value, out uint existing))
            {
                return existing;
            }

            uint offset = (uint)strBuf.Position;
            var raw = Encoding.UTF8.GetBytes(value);
            strBuf.Write(raw, 0, raw.Length);
            strBuf.WriteByte(0);
            strOffsets[value] = offset;
            return offset;
        }

        var encodedNodes = new (SyntheticTypeTreeNode Node, uint TypeOff, uint NameOff)[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            encodedNodes[i] = (nodes[i], InternString(nodes[i].Type), InternString(nodes[i].Name));
        }

        var strBytes = strBuf.ToArray();
        bw.Write(nodes.Count);
        bw.Write(strBytes.Length);

        for (int i = 0; i < encodedNodes.Length; i++)
        {
            var (node, typeOff, nameOff) = encodedNodes[i];
            bw.Write((ushort)1); // m_Version
            bw.Write((byte)node.Level);
            bw.Write(node.TypeFlags);
            bw.Write(typeOff);
            bw.Write(nameOff);
            bw.Write(node.ByteSize);
            bw.Write(i); // m_Index
            bw.Write(node.MetaFlag);
            bw.Write(0UL); // m_RefTypeHash
        }

        bw.Write(strBytes);
    }

    private static byte[] EncodeTextAsset(string name, string content)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        WriteAlignedString(bw, ms, content);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalTexture2D(string name)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        bw.Write(0); // m_ForcedFallbackFormat
        bw.Write(false); // m_DownscaleFallback
        bw.Write(false); // m_IsAlphaChannelOptional (2020.2+)
        Align4(bw, ms);
        bw.Write(2); // m_Width
        bw.Write(2); // m_Height
        bw.Write(16); // m_CompleteImageSize
        bw.Write(0); // m_MipsStripped (2020.1+)
        bw.Write((int)TextureFormat.RGBA32);
        bw.Write(1); // m_MipCount
        bw.Write(false); // m_IsReadable
        bw.Write(false); // m_IsPreProcessed (2020.1+)
        bw.Write(false); // m_IgnoreMasterTextureLimit (2019.3..2022.1) -> 2022.2+ m_IgnoreMipmapLimit
        Align4(bw, ms);
        WriteAlignedString(bw, ms, string.Empty); // m_MipmapLimitGroupName (2022.2+)
        bw.Write(false); // m_StreamingMipmaps (2018.2+)
        Align4(bw, ms);
        bw.Write(0); // m_StreamingMipmapsPriority
        bw.Write(1); // m_ImageCount
        bw.Write(2); // m_TextureDimension
        // GLTextureSettings (2017+)
        bw.Write(0); // m_FilterMode
        bw.Write(1); // m_Aniso
        bw.Write(0f); // m_MipBias
        bw.Write(0); // m_WrapU
        bw.Write(0); // m_WrapV
        bw.Write(0); // m_WrapW
        bw.Write(0); // m_LightmapFormat
        bw.Write(1); // m_ColorSpace
        bw.Write(0); // m_PlatformBlob length (2020.2+)
        bw.Write(16); // image data length
        bw.Write(new byte[16]); // 2x2 RGBA32 pixels
        // StreamingInfo (2020.1+: offset ulong, size uint, path string)
        bw.Write(0UL);
        bw.Write(0U);
        WriteAlignedString(bw, ms, string.Empty);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalMaterial(
        string name,
        int shaderFileId,
        long shaderPathId,
        IReadOnlyList<(string Key, int FileId, long PathId)> texEnvs)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        WritePPtr(bw, shaderFileId, shaderPathId); // m_Shader
        bw.Write(0); // m_ValidKeywords (2021.3+)
        bw.Write(0); // m_InvalidKeywords (2021.3+)
        bw.Write(0U); // m_LightmapFlags
        bw.Write(false); // m_EnableInstancingVariants
        bw.Write(false); // m_DoubleSidedGI
        Align4(bw, ms);
        bw.Write(2000); // m_CustomRenderQueue
        bw.Write(0); // stringTagMap
        bw.Write(0); // disabledShaderPasses
        // UnityPropertySheet
        bw.Write(texEnvs.Count);
        for (int i = 0; i < texEnvs.Count; i++)
        {
            WriteAlignedString(bw, ms, texEnvs[i].Key);
            WritePPtr(bw, texEnvs[i].FileId, texEnvs[i].PathId);
            bw.Write(1f); bw.Write(1f); // scale
            bw.Write(0f); bw.Write(0f); // offset
        }
        bw.Write(0); // m_Ints (2021+)
        bw.Write(0); // m_Floats
        bw.Write(0); // m_Colors
        bw.Write(0); // m_BuildTextureStacks (2020+)
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeGameObject(string name, IReadOnlyList<long> componentPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(componentPathIds.Count);
        for (int i = 0; i < componentPathIds.Count; i++)
        {
            WritePPtr(bw, 0, componentPathIds[i]);
        }
        bw.Write(0); // m_Layer
        WriteAlignedString(bw, ms, name);
        bw.Write((ushort)0); // m_Tag
        bw.Write(true); // m_IsActive
        Align4(bw, ms);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTransform(long gameObjectPathId, IReadOnlyList<long> childrenPathIds, long fatherPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, gameObjectPathId);
        // Quaternion (4 floats)
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f);
        // LocalPosition (3 floats)
        bw.Write(0f); bw.Write(0f); bw.Write(0f);
        // LocalScale (3 floats)
        bw.Write(1f); bw.Write(1f); bw.Write(1f);
        bw.Write(childrenPathIds.Count);
        for (int i = 0; i < childrenPathIds.Count; i++)
        {
            WritePPtr(bw, 0, childrenPathIds[i]);
        }
        WritePPtr(bw, 0, fatherPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalMeshRenderer(long gameObjectPathId, IReadOnlyList<long> materialPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, gameObjectPathId); // Component.m_GameObject
        bw.Write(true);  // m_Enabled
        bw.Write((byte)1); // m_CastShadows
        bw.Write((byte)1); // m_ReceiveShadows
        bw.Write((byte)1); // m_DynamicOccludee
        bw.Write((byte)0); // m_StaticShadowCaster (2021+)
        bw.Write((byte)1); // m_MotionVectors
        bw.Write((byte)1); // m_LightProbeUsage
        bw.Write((byte)1); // m_ReflectionProbeUsage
        bw.Write((byte)0); // m_RayTracingMode (2019.3+)
        bw.Write((byte)0); // m_RayTraceProcedural (2020+)
        Align4(bw, ms);
        bw.Write(1U); // m_RenderingLayerMask (2018+)
        bw.Write(0); // m_RendererPriority (2018.3+)
        bw.Write((ushort)0xFFFF); // m_LightmapIndex
        bw.Write((ushort)0xFFFF); // m_LightmapIndexDynamic
        // m_LightmapTilingOffset + m_LightmapTilingOffsetDynamic
        bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
        bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
        // m_Materials
        bw.Write(materialPathIds.Count);
        for (int i = 0; i < materialPathIds.Count; i++)
        {
            WritePPtr(bw, 0, materialPathIds[i]);
        }
        // StaticBatchInfo (2 ushorts) + m_StaticBatchRoot + m_ProbeAnchor + m_LightProbeVolumeOverride
        bw.Write((ushort)0); bw.Write((ushort)0);
        WritePPtr(bw, 0, 0);
        WritePPtr(bw, 0, 0);
        WritePPtr(bw, 0, 0);
        // SortingLayerID + SortingLayer + SortingOrder + align
        bw.Write(0U);
        bw.Write((short)0);
        bw.Write((short)0);
        // MeshRenderer extras (2020+: m_AdditionalVertexStreams + m_EnlightenVertexStream)
        WritePPtr(bw, 0, 0);
        WritePPtr(bw, 0, 0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMonoBehaviourWithSinglePPtr(string name, int targetFileId, long targetPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, 0); // m_GameObject
        bw.Write((byte)1);   // m_Enabled
        Align4(bw, ms);
        WritePPtr(bw, 0, 0); // m_Script
        WriteAlignedString(bw, ms, name); // m_Name
        WritePPtr(bw, targetFileId, targetPathId); // custom PPtr field
        bw.Flush();
        return ms.ToArray();
    }

    private static IReadOnlyList<SyntheticTypeTreeNode> BuildMonoBehaviourWithPPtrTypeTree(string fieldName, string pptrType)
    {
        return new[]
        {
            new SyntheticTypeTreeNode(0, "MonoBehaviour", "Base", -1, 0, 0),
            new SyntheticTypeTreeNode(1, "PPtr<GameObject>", "m_GameObject", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "UInt8", "m_Enabled", 1, 0, 0x4000),
            new SyntheticTypeTreeNode(1, "PPtr<MonoScript>", "m_Script", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "string", "m_Name", -1, 0, 0x4000),
            new SyntheticTypeTreeNode(2, "Array", "Array", -1, 1, 0x4000),
            new SyntheticTypeTreeNode(3, "int", "size", 4, 0, 0),
            new SyntheticTypeTreeNode(3, "char", "data", 1, 0, 0),
            new SyntheticTypeTreeNode(1, pptrType, fieldName, 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0)
        };
    }

    private static byte[] EncodeAudioSource(long gameObjectPathId, int clipFileId, long clipPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, gameObjectPathId); // m_GameObject
        bw.Write((byte)1); // m_Enabled
        Align4(bw, ms);
        WritePPtr(bw, clipFileId, clipPathId); // m_audioClip
        bw.Flush();
        return ms.ToArray();
    }

    private static IReadOnlyList<SyntheticTypeTreeNode> BuildAudioSourceTypeTree()
    {
        return new[]
        {
            new SyntheticTypeTreeNode(0, "AudioSource", "Base", -1, 0, 0),
            new SyntheticTypeTreeNode(1, "PPtr<GameObject>", "m_GameObject", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "UInt8", "m_Enabled", 1, 0, 0x4000),
            new SyntheticTypeTreeNode(1, "PPtr<AudioClip>", "m_audioClip", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0)
        };
    }

    private static byte[] EncodeMinimalAudioClip(string name)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        bw.Write(0); // m_LoadType
        bw.Write(1); // m_Channels
        bw.Write(44100); // m_Frequency
        bw.Write(16); // m_BitsPerSample
        bw.Write(0.1f); // m_Length
        bw.Write(false); // m_IsTrackerFormat
        bw.Write(false); // m_Ambisonic (2017+)
        Align4(bw, ms);
        bw.Write(0); // m_SubsoundIndex
        bw.Write(true); // m_PreloadAudioData
        bw.Write(false); // m_LoadInBackground
        bw.Write(false); // m_Legacy3D
        Align4(bw, ms);
        // StreamedResource (m_Source string, m_Offset ulong, m_Size ulong)
        WriteAlignedString(bw, ms, string.Empty);
        bw.Write(0UL);
        bw.Write(0UL);
        bw.Write((int)AudioCompressionFormat.PCM);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
    {
        var raw = Encoding.UTF8.GetBytes(value);
        bw.Write(raw.Length);
        bw.Write(raw);
        Align4(bw, ms);
    }

    private static void Align4(BinaryWriter bw, MemoryStream ms)
    {
        while (ms.Position % 4 != 0)
        {
            bw.Write((byte)0);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; }

        public TempDir()
        {
            Root = Path.Combine(Path.GetTempPath(), "AssetStudio_DepGraphTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}

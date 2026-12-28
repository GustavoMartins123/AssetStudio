using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class PlayerScopedDependencyIndexTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private readonly SQLiteProjectIndexCache _cache;
    private readonly string _root;
    private readonly string _signature;
    private readonly string _first;
    private readonly string _second;
    private readonly ProjectScanResult _scan;
    private readonly List<AssetHandle> _handles = new();

    public PlayerScopedDependencyIndexTests()
    {
        _root = Path.Combine(_temp.FullName, "Workspace");
        _first = Path.Combine(_root, "First", "Client_Data");
        _second = Path.Combine(_root, "Second", "Client_Data");
        _cache = new SQLiteProjectIndexCache(Path.Combine(_temp.FullName, "Cache"));
        foreach (string dir in new[] { _first, _second })
        {
            Directory.CreateDirectory(dir);
            foreach (string name in new[] { "level0", "sharedassets0.assets", "resources.assets" })
            {
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, [1, 2, 3, 4]);
                _handles.Add(new AssetHandle
                {
                    OriginalPath = path,
                    SerializedFileName = name,
                    Type = name == "level0" ? ClassIDType.AnimationClip : ClassIDType.Avatar,
                    Name = name,
                    PathID = 1,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID(name, path, 1)
                });
            }
        }
        _scan = ProjectScanner.ScanFolder(_root);
        _signature = _cache.GetFolderSignature(_scan);
        Assert.True(_cache.SaveIndexCache(_root, _signature, _scan, "2022.3.10f1", _handles, markIndexingCompleted: true));
    }

    private static SourceFileExternalRecord External(string dir, string source, string external, int externalIndex = 0) =>
        new()
        {
            SourceSerializedFileName = source,
            SourceOriginalPath = Path.Combine(dir, source),
            ExternalIndex = externalIndex,
            ExternalFileName = Path.GetFileName(external),
            ExternalPathName = external
        };

    [Fact]
    public void RepeatedSceneAndAssetNamesRemainInTheirOwnPlayer()
    {
        Assert.True(_cache.SaveSourceFileExternals(_root, _signature,
        [
            External(_first, "level0", "resources.assets"),
            External(_second, "level0", "sharedassets0.assets"),
            External(_second, "sharedassets0.assets", "resources.assets"),
            External(_first, "sharedassets0.assets", "unrelated.assets")
        ]));
        Assert.True(_cache.SaveScenes(_root, _signature, new[] { _first, _second }.Select(dir => new IndexedSceneRecord
        {
            EntryOriginalPath = Path.Combine(dir, "level0"),
            EntrySerializedFileName = "level0",
            ScenePath = "Assets/Main.unity",
            Name = "Main",
            BuildIndex = 0
        }).ToList()));
        var scenes = _cache.GetIndexedScenes(_root, _signature);
        Assert.Equal(2, scenes.Select(s => s.EntrySourceFileId).Distinct().Count());
        Assert.Empty(_cache.GetSourceFilePathsByNames(_root, _signature, ["resources.assets"]));
        Assert.Empty(_cache.GetTransitiveExternalFileNames(_root, _signature, ["level0"], 3));
        var second = _cache.ForSource(Path.Combine(_second, "level0"));
        var names = second.GetTransitiveExternalFileNames(_root, _signature, ["level0"], 3);
        Assert.Equal(new[] { "sharedassets0.assets", "resources.assets" }, names);
        var paths = second.GetSourceFilePathsByNames(_root, _signature, names);
        Assert.Equal(Path.Combine(_second, "resources.assets"), paths["resources.assets"]);
        Assert.Equal(Path.Combine(_second, "sharedassets0.assets"), paths["sharedassets0.assets"]);
    }

    [Fact]
    public void ExplicitDependencyChangesTheOwnerForFurtherReferences()
    {
        var cross = Path.GetRelativePath(_first, Path.Combine(_second, "sharedassets0.assets"));
        Assert.True(_cache.SaveSourceFileExternals(_root, _signature,
        [
            External(_first, "level0", cross),
            External(_first, "sharedassets0.assets", "unrelated.assets"),
            External(_second, "sharedassets0.assets", "resources.assets")
        ]));
        var index = _cache.ForSource(Path.Combine(_first, "level0"));
        var names = index.GetTransitiveExternalFileNames(_root, _signature, ["level0"], 3);
        Assert.Equal(new[] { "sharedassets0.assets", "resources.assets" }, names);
        var paths = index.GetSourceFilePathsByNames(_root, _signature, names);
        Assert.Equal(Path.Combine(_second, "sharedassets0.assets"), paths["sharedassets0.assets"]);
        Assert.Equal(Path.Combine(_second, "resources.assets"), paths["resources.assets"]);
    }

    [Fact]
    public void IdenticalBonesDoNotLinkUnrelatedPlayersAndMissingAssetsDoNotBecomeFileIds()
    {
        var clip = _handles[0].UniqueID;
        var avatar = _handles[1].UniqueID;
        var other = _handles[4].UniqueID;
        using (var session = _cache.BeginSemanticStagingSession(_root, _signature))
        {
            var batch = new SemanticAssetRelations();
            batch.RigBoneHashes.Add(new SemanticRigBoneHashEntry(avatar, "", "", "", 123));
            batch.RigBoneHashes.Add(new SemanticRigBoneHashEntry(other, "", "", "", 123));
            batch.ClipBoneHashes.Add(new SemanticClipBoneHashEntry(clip, 123, 1));
            batch.AssetEdges.Add(new SemanticAssetEdgeRelation(clip, "Material", "m_Materials", 0, "missing", 0, 1, 3, 17, true));
            session.FlushBatch(batch, clearBatch: true);
            Assert.True(session.Commit());
        }
        Assert.Equal(avatar, Assert.Single(_cache.LoadAnimationClipTargets(_root, _signature, clip)).AvatarAssetId);
        using var connection = _cache.CreateReadConnection(_root);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT TargetFileId, IsResolved FROM AssetEdges WHERE EdgeKind = 'Material'";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.False(reader.GetBoolean(1));
    }

    [Fact]
    public void LegacyMultiPlayerCacheRequiresRebuildingEvenIfFileMetadataDidNotChange()
    {
        Assert.Contains("_players1", _signature);
        var oldSignature = _signature.Replace("_players1", "", StringComparison.Ordinal);
        Assert.True(_cache.SaveIndexCache(_root, oldSignature, _scan, "2022.3.10f1", _handles, markIndexingCompleted: true));
        Assert.False(_cache.PlanIncrementalDelta(_root, _scan).CanApplyIncremental);
        Assert.Null(_cache.TryGetProjectId(_root, _signature));
    }

    [Fact]
    public void UnityPlayerScopeSupportsPlainDataNormalizationAndRelativeReferences()
    {
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/level0"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/StreamingAssets/aa/a.bundle"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/Managed/Assembly-CSharp.dll"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/Resources/unity default resources"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/il2cpp_data/Metadata/global-metadata.dat"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/Plugins/x86_64/plugin.dll"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/UnitySubsystems/xr/manifest.json"));
        Assert.Equal("C:/Games/PlayerA/Data", UnityPlayerScope.GetDataDirectory("C:/Games/PlayerA/Data/aa/catalog.json"));
        Assert.Equal("C:/Data/MyGame/Game_Data", UnityPlayerScope.GetDataDirectory("C:/Data/MyGame/Game_Data/level0"));
        Assert.Equal("C:/Data/MyGame/Data", UnityPlayerScope.GetDataDirectory("C:/Data/MyGame/Data/level0"));
        Assert.Equal("C:/App/assets/bin/Data", UnityPlayerScope.GetDataDirectory("C:/App/assets/bin/Data/Sub/Deep/file.assets"));
        Assert.Equal("C:/App/Contents/Resources/Data", UnityPlayerScope.GetDataDirectory("C:/App/Contents/Resources/Data/Sub/Deep/file.assets"));
        Assert.False(UnityPlayerScope.HasPlayer("D:/Data/NonUnity/Sub/file.assets"));
        Assert.Null(UnityPlayerScope.GetDataDirectory("D:/Data/NonUnity/Sub/file.assets"));
        Assert.False(UnityPlayerScope.IsSamePlayer("C:/Games/PlayerA/Data/level0", "C:/Games/PlayerB/Data/level0"));

        Assert.True(UnityPlayerScope.IsSamePlayer("A/Sub/../Game_Data//level0", "A/Game_Data/sharedassets0.assets"));
        Assert.Equal("A/Other_Data", UnityPlayerScope.GetDataDirectory("A/./Game_Data/../Other_Data//level0"));

        Assert.True(UnityPlayerScope.MatchesReference("A/level0", "../B/sharedassets0.assets", "B/sharedassets0.assets"));
        Assert.False(UnityPlayerScope.MatchesReference("A/level0", "../B/sharedassets0.assets", "C/sharedassets0.assets"));
        Assert.True(UnityPlayerScope.MatchesReference("C:/P1/Game_Data/level0", "../../P2/Game_Data/sharedassets0.assets", "C:/P2/Game_Data/sharedassets0.assets"));
        Assert.False(UnityPlayerScope.MatchesReference("C:/P1/Game_Data/level0", "../../P2/Game_Data/sharedassets0.assets", "C:/P1/Game_Data/sharedassets0.assets"));

        Assert.True(UnityPlayerScope.MatchesReference("C:/P1/Data/level0", "archive:/CAB-1/CAB-1", "C:/P1/Data/bundle.ab"));
        Assert.False(UnityPlayerScope.MatchesReference("C:/P1/Data/level0", "archive:/CAB-1/CAB-1", "C:/P2/Data/bundle.ab"));
        Assert.True(UnityPlayerScope.MatchesReference("C:/P1/Data/level0", "Library/unity default resources", "C:/P1/Data/Resources/unity default resources"));
        Assert.False(UnityPlayerScope.MatchesReference("C:/P1/Data/level0", "Library/unity default resources", "C:/P2/Data/Resources/unity default resources"));
        Assert.True(UnityPlayerScope.MatchesReference("C:/P1/Data/level0", "Resources/unity_builtin_extra", "C:/P1/Data/Resources/unity_builtin_extra"));
        Assert.False(UnityPlayerScope.MatchesReference("C:/P1/Data/level0", "Resources/unity_builtin_extra", "C:/P2/Data/Resources/unity_builtin_extra"));
    }

    [Theory]
    [InlineData("Client_Data", "resources.assets")]
    [InlineData("Client_Data", "sharedassets0.assets")]
    [InlineData("Client_Data", "level1")]
    [InlineData("Client_Data", "pack.bundle")]
    [InlineData("Data", "resources.assets")]
    [InlineData("Data", "sharedassets0.assets")]
    public void MultiPlayerFolderWithoutEntryFilesGetsPlayerScopedSignature(string dataFolderName, string fileName)
    {
        var multiRoot = Path.Combine(_temp.FullName, $"Multi_{dataFolderName}_{Path.GetFileNameWithoutExtension(fileName)}");
        var p1 = Path.Combine(multiRoot, "Alpha", dataFolderName);
        var p2 = Path.Combine(multiRoot, "Beta", dataFolderName);
        Directory.CreateDirectory(p1);
        Directory.CreateDirectory(p2);
        File.WriteAllBytes(Path.Combine(p1, fileName), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(p2, fileName), [5, 6, 7, 8]);

        var scan = ProjectScanner.ScanFolder(multiRoot);
        var sig = _cache.GetFolderSignature(scan);
        Assert.Contains("_players1", sig, StringComparison.Ordinal);

        var singleScan = ProjectScanner.ScanFolder(Path.Combine(multiRoot, "Alpha"));
        var singleSig = _cache.GetFolderSignature(singleScan);
        Assert.DoesNotContain("_players1", singleSig, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiPlayerRootWithoutDataSubdirGetsPlayerScopedSignature()
    {
        var multiRoot = Path.Combine(_temp.FullName, "MultiPlainRoot");
        var p1 = Path.Combine(multiRoot, "Alpha");
        var p2 = Path.Combine(multiRoot, "Beta");
        Directory.CreateDirectory(p1);
        Directory.CreateDirectory(p2);
        File.WriteAllBytes(Path.Combine(p1, "globalgamemanagers"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(p2, "data.unity3d"), [5, 6, 7, 8]);

        var scan = ProjectScanner.ScanFolder(multiRoot);
        Assert.Contains("_players1", _cache.GetFolderSignature(scan), StringComparison.Ordinal);
    }

    [Fact]
    public void TransitiveCrossPlayerCollisionPreservesAndResolvesBothResourcesFiles()
    {
        var firstResources = Path.Combine(_first, "resources.assets");
        var secondShared = Path.Combine(_second, "sharedassets0.assets");
        var secondResources = Path.Combine(_second, "resources.assets");
        var secondExtra = Path.Combine(_second, "extra.assets");
        File.WriteAllBytes(secondExtra, [9, 8, 7, 6]);
        var handles = new List<AssetHandle>(_handles)
        {
            new()
            {
                OriginalPath = secondExtra,
                SerializedFileName = "extra.assets",
                Type = ClassIDType.Texture2D,
                Name = "extra",
                PathID = 2,
                ByteSize = 4,
                UniqueID = AssetHandle.BuildUniqueID("extra.assets", secondExtra, 2)
            }
        };
        var scan = ProjectScanner.ScanFolder(_root);
        var sig = _cache.GetFolderSignature(scan);
        Assert.True(_cache.SaveIndexCache(_root, sig, scan, "2022.3.10f1", handles, markIndexingCompleted: true));

        var cross = Path.GetRelativePath(_first, secondShared);
        Assert.True(_cache.SaveSourceFileExternals(_root, sig,
        [
            External(_first, "level0", "resources.assets", 0),
            External(_first, "level0", cross, 1),
            External(_first, "sharedassets0.assets", "unrelated.assets", 0),
            External(_second, "sharedassets0.assets", "resources.assets", 0),
            External(_second, "resources.assets", "extra.assets", 0)
        ]));

        var scoped = _cache.ForSource(Path.Combine(_first, "level0"));
        var names = scoped.GetTransitiveExternalFileNames(_root, sig, ["level0"], 4);
        Assert.Contains(firstResources, names);
        Assert.Contains(secondResources, names);
        Assert.Contains("sharedassets0.assets", names);
        Assert.Contains("extra.assets", names);
        Assert.DoesNotContain("unrelated.assets", names);

        var paths = scoped.GetSourceFilePathsByNames(_root, sig, names);
        Assert.Equal(firstResources, paths[firstResources]);
        Assert.Equal(secondResources, paths[secondResources]);
        Assert.Equal(secondShared, paths["sharedassets0.assets"]);
        Assert.Equal(secondExtra, paths["extra.assets"]);

        Parallel.For(0, 8, _ =>
        {
            var concurrentNames = scoped.GetTransitiveExternalFileNames(_root, sig, ["level0"], 4);
            var concurrentPaths = scoped.GetSourceFilePathsByNames(_root, sig, concurrentNames);
            Assert.Equal(firstResources, concurrentPaths[firstResources]);
            Assert.Equal(secondResources, concurrentPaths[secondResources]);
        });
    }

    [Fact]
    public void UnscopedFullPathSeedsPreserveBothPlayersCollidingDependencies()
    {
        var firstResources = Path.Combine(_first, "resources.assets");
        var secondResources = Path.Combine(_second, "resources.assets");
        Assert.True(_cache.SaveSourceFileExternals(_root, _signature,
        [
            External(_first, "level0", "resources.assets"),
            External(_second, "level0", "resources.assets")
        ]));

        var names = _cache.GetTransitiveExternalFileNames(
            _root,
            _signature,
            [Path.Combine(_first, "level0"), Path.Combine(_second, "level0")],
            2);
        Assert.Contains(firstResources, names);
        Assert.Contains(secondResources, names);
    }

    [Fact]
    public void DiskPathCacheUsesSourcePlayerScopeWhenResolvingCollidingFiles()
    {
        using var manager = new AssetsManager();
        var cache = new SceneDependencyDiskPathCache(new SceneDependencyDiskPathResolverOptions
        {
            GetAssetsManager = () => manager,
            GetDependencyIndex = () => _cache,
            GetCacheFolderPath = () => _root,
            GetCacheSignature = () => _signature
        });

        Assert.Null(cache.Resolve("resources.assets"));
        Assert.Equal(
            Path.Combine(_first, "resources.assets"),
            cache.Resolve("resources.assets", Path.Combine(_first, "level0")));
        Assert.Equal(
            Path.Combine(_second, "resources.assets"),
            cache.Resolve("resources.assets", Path.Combine(_second, "level0")));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _temp.Delete(recursive: true);
    }
}

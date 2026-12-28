#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using Xunit;

namespace AssetStudio.Tests;

public sealed class PlayerScopedPathLookupPerformanceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();

    public void Dispose()
    {
        try
        {
            _temp.Delete(recursive: true);
        }
        catch
        {
        }
    }

    private (string Root, string PlayerA, string PlayerB) CreateTwoPlayers()
    {
        string root = Path.Combine(_temp.FullName, "Workspace_" + Guid.NewGuid().ToString("N"));
        string playerA = Path.Combine(root, "Alpha", "Client_Data");
        string playerB = Path.Combine(root, "Beta", "Client_Data");
        Directory.CreateDirectory(playerA);
        Directory.CreateDirectory(playerB);
        return (root, playerA, playerB);
    }

    [Fact]
    public void Arena_GetUniqueOriginPathsForFileName_DeduplicatesAndNormalizesArchiveAndCabNames()
    {
        var (_, playerA, playerB) = CreateTwoPlayers();
        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        string cabA = Path.Combine(playerA, "CAB-abcdef1234567890");
        var arena = new AssetIndexArena();

        for (long pathId = 1; pathId <= 64; pathId++)
        {
            arena.AddRecord("sharedassets0.assets", sharedA, pathId, $"ObjA_{pathId}", ClassIDType.Material);
            arena.AddRecord("sharedassets0.assets", sharedB, pathId, $"ObjB_{pathId}", ClassIDType.Material);
        }

        arena.AddRecord("CAB-abcdef1234567890", cabA, 1, "Bundled", ClassIDType.Texture2D);
        arena.AddRecord("CAB-abcdef1234567890", string.Empty, 2, "EmptyOrigin", ClassIDType.Texture2D);

        if (OperatingSystem.IsWindows())
        {
            arena.AddRecord("sharedassets0.assets", sharedA.ToUpperInvariant(), 999, "UpperCaseDup", ClassIDType.Material);
        }

        string[] sharedOrigins = arena.GetUniqueOriginPathsForFileName("sharedassets0.assets");
        Assert.Equal(2, sharedOrigins.Length);
        Assert.Contains(sharedA, sharedOrigins);
        Assert.Contains(sharedB, sharedOrigins);

        string[] archiveOrigins = arena.GetUniqueOriginPathsForFileName("archive:/cab-abcdef1234567890/cab-abcdef1234567890");
        Assert.Equal([cabA], archiveOrigins);

        Assert.Empty(arena.GetUniqueOriginPathsForFileName("nonexistent.assets"));
        Assert.Empty(arena.GetUniqueOriginPathsForFileName("   "));
    }

    [Fact]
    public void AssetDiskPathResolver_CachesExternalPathsPerPlayerAndDirectory_InvalidatesNegativesOnIndexGrowth_AndClears()
    {
        var (root, playerA, playerB) = CreateTwoPlayers();
        string levelA = Path.Combine(playerA, "level0");
        string levelB = Path.Combine(playerB, "level0");
        string subDirA = Path.Combine(playerA, "Sub");
        Directory.CreateDirectory(subDirA);
        string subLevelA = Path.Combine(subDirA, "level1");
        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        File.WriteAllBytes(sharedA, [1, 2, 3, 4]);
        File.WriteAllBytes(sharedB, [5, 6, 7, 8]);

        using var manager = new AssetsManager { ProjectRoot = root };
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedA, 10, "MatA", ClassIDType.Material);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedB, 10, "MatB", ClassIDType.Material);

        bool scanComplete = false;
        var resolver = new AssetDiskPathResolver(manager, static _ => null, () => scanComplete);
        var sharedExt = new FileIdentifier { fileName = "sharedassets0.assets", pathName = "sharedassets0.assets" };

        Assert.Equal(sharedA, resolver.ResolveExternalDiskPath(sharedExt, levelA));
        Assert.Equal(sharedB, resolver.ResolveExternalDiskPath(sharedExt, levelB));

        string relativeToB = Path.GetRelativePath(playerA, sharedB);
        var relExt = new FileIdentifier { fileName = string.Empty, pathName = relativeToB };
        Assert.Equal(Path.GetFullPath(sharedB), Path.GetFullPath(resolver.ResolveExternalDiskPath(relExt, levelA)!));
        Assert.Null(resolver.ResolveExternalDiskPath(relExt, subLevelA));

        string lateA = Path.Combine(playerA, "late.assets");
        var lateExt = new FileIdentifier { fileName = "late.assets", pathName = "late.assets" };
        Assert.Null(resolver.ResolveExternalDiskPath(lateExt, levelA));

        File.WriteAllBytes(lateA, [9, 9]);
        manager.ProjectIndex.AddRecord("late.assets", lateA, 1, "Late", ClassIDType.Texture2D);
        Assert.Equal(lateA, resolver.ResolveExternalDiskPath(lateExt, levelA));

        scanComplete = true;
        string afterScanA = Path.Combine(playerA, "after_scan.assets");
        var afterScanExt = new FileIdentifier { fileName = "after_scan.assets", pathName = "after_scan.assets" };
        Assert.Null(resolver.ResolveExternalDiskPath(afterScanExt, levelA));

        File.WriteAllBytes(afterScanA, [7, 7]);
        Assert.Null(resolver.ResolveExternalDiskPath(afterScanExt, levelA));

        manager.ProjectIndex.AddRecord("after_scan.assets", afterScanA, 2, "AfterScan", ClassIDType.Texture2D);
        Assert.Equal(afterScanA, resolver.ResolveExternalDiskPath(afterScanExt, levelA));

        File.Delete(sharedA);
        Assert.Equal(sharedA, resolver.ResolveExternalDiskPath(sharedExt, levelA));
        resolver.Clear();
        Assert.Null(resolver.ResolveExternalDiskPath(sharedExt, levelA));
    }

    [Fact]
    public void AssetDiskPathResolver_TryResolveProjectIndex_HandlesMissingAmbiguousAndRelativeOriginsWithoutMaterializingHandles()
    {
        var (root, playerA, playerB) = CreateTwoPlayers();
        string levelA = Path.Combine(playerA, "level0");
        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        string dupA = Path.Combine(playerA, "Sub", "sharedassets0.assets");
        Directory.CreateDirectory(Path.GetDirectoryName(dupA)!);
        File.WriteAllBytes(sharedA, [1]);
        File.WriteAllBytes(sharedB, [2]);
        File.WriteAllBytes(dupA, [3]);

        using var manager = new AssetsManager { ProjectRoot = root };
        string relativeA = Path.GetRelativePath(root, sharedA);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", relativeA, 1, "RelA", ClassIDType.Material);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", Path.Combine(playerA, "missing.assets"), 2, "Missing", ClassIDType.Material);

        var resolver = new AssetDiskPathResolver(manager, static _ => null);
        Assert.Equal(
            Path.GetFullPath(sharedA),
            Path.GetFullPath(resolver.ResolveDiskPathForSerializedFileName("sharedassets0.assets", levelA)!));

        resolver.Clear();
        manager.ProjectIndex.AddRecord("sharedassets0.assets", dupA, 3, "DupA", ClassIDType.Material);
        Assert.Null(resolver.ResolveDiskPathForSerializedFileName("sharedassets0.assets", levelA));

        resolver.Clear();
        manager.ProjectIndex.AddRecord("unique_b.assets", sharedB, 4, "UniqueB", ClassIDType.Material);
        Assert.Equal(sharedB, resolver.ResolveDiskPathForSerializedFileName("unique_b.assets", referrerOriginalPath: null));
    }

    [Fact]
    public void SceneDependencyDiskPathCache_UsesUniqueOriginsPreservesAmbiguityAndSupportsCustomResolverOnEmptyOrigins()
    {
        var (root, playerA, playerB) = CreateTwoPlayers();
        string levelA = Path.Combine(playerA, "level0");
        string sharedA = Path.Combine(playerA, "sharedassets0.assets");
        string sharedB = Path.Combine(playerB, "sharedassets0.assets");
        string fallbackFile = Path.Combine(playerA, "custom.assets");
        File.WriteAllBytes(sharedA, [1]);
        File.WriteAllBytes(sharedB, [2]);
        File.WriteAllBytes(fallbackFile, [3]);

        using var manager = new AssetsManager { ProjectRoot = root };
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedA, 1, "A", ClassIDType.Material);
        manager.ProjectIndex.AddRecord("sharedassets0.assets", sharedB, 1, "B", ClassIDType.Material);

        int existingChecks = 0;
        var cache = new SceneDependencyDiskPathCache(new SceneDependencyDiskPathResolverOptions
        {
            GetAssetsManager = () => manager,
            TryResolveExistingPath = p =>
            {
                existingChecks++;
                return !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : null;
            }
        });

        Assert.Null(cache.Resolve("sharedassets0.assets"));
        Assert.Equal(sharedA, cache.Resolve("sharedassets0.assets", levelA));
        Assert.True(existingChecks > 0 && existingChecks <= 10);

        for (long pathId = 1; pathId <= 20; pathId++)
        {
            manager.ProjectIndex.AddRecord("empty_origin.assets", string.Empty, pathId, $"Item_{pathId}", ClassIDType.Material);
        }

        int customCalls = 0;
        var customCache = new SceneDependencyDiskPathCache(new SceneDependencyDiskPathResolverOptions
        {
            GetAssetsManager = () => manager,
            ResolveLazyHandleSourcePath = _ =>
            {
                customCalls++;
                return fallbackFile;
            },
            TryResolveExistingPath = p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : null
        });

        Assert.Equal(fallbackFile, customCache.Resolve("empty_origin.assets", levelA));
        Assert.Equal(1, customCalls);

        string staleOrigin = Path.Combine(playerA, "relocated_old.assets");
        for (long pathId = 1; pathId <= 20; pathId++)
        {
            manager.ProjectIndex.AddRecord("relocated.assets", staleOrigin, pathId, $"Reloc_{pathId}", ClassIDType.Material);
        }

        int relocatedCalls = 0;
        var relocatedCache = new SceneDependencyDiskPathCache(new SceneDependencyDiskPathResolverOptions
        {
            GetAssetsManager = () => manager,
            ResolveLazyHandleSourcePath = _ =>
            {
                relocatedCalls++;
                return fallbackFile;
            },
            TryResolveExistingPath = p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : null
        });

        Assert.Equal(fallbackFile, relocatedCache.Resolve("relocated.assets", levelA));
        Assert.Equal(1, relocatedCalls);
    }

    [Fact]
    public void AssetFileRegistry_TryFindSerializedFile_UsesIndicesForExactBundleAmbiguousAndLeafLookups()
    {
        var (_, playerA, playerB) = CreateTwoPlayers();
        using var manager = new AssetsManager();

        string levelAPath = Path.Combine(playerA, "level0");
        string levelBPath = Path.Combine(playerB, "level0");
        string bundleAPath = Path.Combine(playerA, "pack.bundle");

        var levelA = CreateSyntheticSerializedFile(manager, "level0", levelAPath, levelAPath);
        var levelB = CreateSyntheticSerializedFile(manager, "level0", levelBPath, levelBPath);
        var bundleCab1 = CreateSyntheticSerializedFile(manager, "CAB-111", bundleAPath, bundleAPath + "/CAB-111");
        var bundleCab2 = CreateSyntheticSerializedFile(manager, "CAB-222", bundleAPath, bundleAPath + "/CAB-222");
        var uniqueC = CreateSyntheticSerializedFile(manager, "unique.assets", Path.Combine(playerA, "unique.assets"), Path.Combine(playerA, "unique.assets"));
        var byFullName = CreateSyntheticSerializedFile(manager, "alt.assets", Path.Combine(playerA, "alt_orig.assets"), Path.Combine(playerA, "alt_full.assets"));

        Assert.True(manager.TryFindSerializedFile("level0", levelAPath, out var foundA));
        Assert.Same(levelA, foundA);

        Assert.True(manager.TryFindSerializedFile("level0", levelBPath, out var foundB));
        Assert.Same(levelB, foundB);

        Assert.True(manager.TryFindSerializedFile("CAB-111", bundleAPath, out var foundCab1));
        Assert.Same(bundleCab1, foundCab1);
        Assert.True(manager.TryFindSerializedFile("CAB-222", bundleAPath, out var foundCab2));
        Assert.Same(bundleCab2, foundCab2);

        Assert.True(manager.TryFindSerializedFile("level0", levelAPath.Replace(Path.DirectorySeparatorChar, '/'), out var foundSlash));
        Assert.Same(levelA, foundSlash);

        Assert.True(manager.TryFindSerializedFile("alt.assets", byFullName.fullName, out var foundByFull));
        Assert.Same(byFullName, foundByFull);

        Assert.False(manager.TryFindSerializedFile("level0", null, out _));
        Assert.True(manager.TryFindSerializedFile("unique.assets", null, out var foundUnique));
        Assert.Same(uniqueC, foundUnique);

        Assert.False(manager.TryFindSerializedFile("CAB-999", bundleAPath, out _));
        Assert.True(manager.TryFindSerializedFile(null, uniqueC.originalPath, out var foundEmptyLeaf));
        Assert.Same(uniqueC, foundEmptyLeaf);
    }

    [Fact]
    public void EphemeralBundleStore_TryFindSerializedFile_RespectsRequiredDiskPathAndEnforcesFileNameMatch()
    {
        var (root, playerA, playerB) = CreateTwoPlayers();
        string bundleAPath = Path.Combine(playerA, "pack.bundle");
        string bundleBPath = Path.Combine(playerB, "pack.bundle");

        using var manager = new AssetsManager { ProjectRoot = root };
        var resolver = new AssetDiskPathResolver(manager, static _ => null);
        var outcomes = new Scene3DShaderOutcomeTracker();
        using var store = new EphemeralBundleStore(
            manager,
            resolver,
            outcomes,
            maxOpenBundles: 4,
            maxOpenBundleBytes: 64L * 1024 * 1024,
            static _ => { });

        var sfA = CreateSyntheticSerializedFile(manager, "sharedassets0.assets", bundleAPath, bundleAPath);
        AddObjectInfo(sfA, pathId: 42, ClassIDType.Material);
        var matA = CreateSyntheticMaterial(sfA, 42);
        var sfSiblingA = CreateSyntheticSerializedFile(manager, "other.assets", bundleAPath, bundleAPath);
        AddObjectInfo(sfSiblingA, pathId: 99, ClassIDType.Material);
        var sfB = CreateSyntheticSerializedFile(manager, "sharedassets0.assets", bundleBPath, bundleBPath);
        AddObjectInfo(sfB, pathId: 42, ClassIDType.Material);
        var matB = CreateSyntheticMaterial(sfB, 42);

        var entryA = new EphemeralBundleStore.CachedBundleEntry { FullDiskPath = resolver.GetFullPathCached(bundleAPath) };
        entryA.SerializedFiles.Add(sfA);
        entryA.SerializedFiles.Add(sfSiblingA);
        var entryB = new EphemeralBundleStore.CachedBundleEntry { FullDiskPath = resolver.GetFullPathCached(bundleBPath) };
        entryB.SerializedFiles.Add(sfB);

        var fastMapField = typeof(EphemeralBundleStore).GetField("_bundlesByFileNameFast", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(fastMapField);
        var fastMap = (System.Collections.Concurrent.ConcurrentDictionary<string, EphemeralBundleStore.CachedBundleEntry[]>)fastMapField!.GetValue(store)!;
        fastMap["sharedassets0.assets"] = [entryA, entryB];
        fastMap["other.assets"] = [entryA];

        Assert.Same(sfA, store.TryFindSerializedFile("sharedassets0.assets", 42, ClassIDType.Material, bundleAPath));
        Assert.Same(sfB, store.TryFindSerializedFile("sharedassets0.assets", 42, ClassIDType.Material, bundleBPath));

        Assert.Null(store.TryFindSerializedFile("sharedassets0.assets", 99, ClassIDType.Material, bundleAPath));
        Assert.Same(sfSiblingA, store.TryFindSerializedFile("sharedassets0.assets", 99, ClassIDType.Material));
        Assert.Null(store.TryFindSerializedFile("sharedassets0.assets", 42, ClassIDType.Material, "   "));

        var materializer = new EphemeralObjectMaterializer(manager, resolver, store, outcomes);
        Assert.Same(matA, materializer.TryLoadObjectEphemerally<Material>("sharedassets0.assets", 42, ClassIDType.Material, CancellationToken.None, bundleAPath));
        Assert.Same(matB, materializer.TryLoadObjectEphemerally<Material>("sharedassets0.assets", 42, ClassIDType.Material, CancellationToken.None, bundleBPath));
        Assert.Null(materializer.TryLoadObjectEphemerally<Material>("sharedassets0.assets", 99, ClassIDType.Material, CancellationToken.None, bundleAPath));
    }

    private static SerializedFile CreateSyntheticSerializedFile(
        AssetsManager manager,
        string fileName,
        string originalPath,
        string fullName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.originalPath = originalPath;
        sf.fullName = fullName;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.version = [2022, 3, 10, 1];
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.assetsFile = sf;
        material.m_PathID = pathId;
        material.type = ClassIDType.Material;
        sf.Objects.Add(material);
        sf.ObjectsDic[pathId] = material;
        return material;
    }

    private static void AddObjectInfo(SerializedFile sf, long pathId, ClassIDType classId)
    {
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            classID = (int)classId,
            typeID = (int)classId
        };
        sf.m_Objects.Add(info);
        sf.ObjectInfoDic[pathId] = info;
    }
}

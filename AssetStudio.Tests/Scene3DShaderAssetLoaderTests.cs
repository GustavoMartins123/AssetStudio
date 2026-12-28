#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DShaderAssetLoaderTests
{
    private const string Fixture60003RelativePath = "6000.3/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture70000RelativePath = "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture";

    [Fact]
    public void ClosingAStreamingBundlePreservesTextureReferencesInOtherOpenReaders()
    {
        string path = UnityFixtureCorpus.File(Fixture60003RelativePath);
        using var materialReader = Scene3DEphemeralBundleReader.Open(path);
        Assert.NotNull(materialReader);
        var file = materialReader.SerializedFiles.First(f => f.m_Objects.Any(o => o.classID == (int)ClassIDType.Texture2D));
        var texture = file.m_Objects.First(o => o.classID == (int)ClassIDType.Texture2D);
        var index = file.assetsManager.ProjectIndex;
        index.AddRecord(file.fileName, file.originalPath, texture.m_PathID, "Albedo", ClassIDType.Texture2D, sourceFile: file);
        Assert.NotNull(index.GetHandle(file, texture.m_PathID));

        using (var streamingReader = Scene3DEphemeralBundleReader.Open(path, serializedFilesOnly: true))
        {
            Assert.NotNull(streamingReader);
        }

        Assert.Equal(texture.m_PathID, index.GetHandle(file, texture.m_PathID)?.PathID);
    }

    [Fact]
    public void EphemeralReaders_WrapperInputs_IsolateInstanceLoggerAndDoNotLeakInfo()
    {
        string tempDir = CreateTempDirectory("ephemeral_logger");
        string gzPath = Path.Combine(tempDir, "wrapped_preview.gz");
        byte[] sfBytes = SyntheticSerializedFile.BuildTextAssets(
            [(PathId: 42L, Name: "WrappedAsset", Script: "hello")],
            out _);

        using (var fs = File.Create(gzPath))
        using (var gzip = new GZipStream(fs, CompressionLevel.Optimal))
        {
            gzip.Write(sfBytes, 0, sfBytes.Length);
        }

        var capturedInfo = new List<string>();
        var previousLogger = Logger.Default;
        Logger.Default = new CapturingInfoLogger(capturedInfo);
        try
        {
            using (var scope = Scene3DEphemeralBundleReader.Open(gzPath))
            {
                Assert.NotNull(scope);
                Assert.NotEmpty(scope.SerializedFiles);
                Assert.All(scope.SerializedFiles, sf => Assert.IsType<DummyLogger>(sf.assetsManager.InstanceLogger));
            }

            using var mainManager = new AssetsManager
            {
                LazyLoading = true,
                InstanceLogger = new DummyLogger()
            };
            var diskResolver = new AssetDiskPathResolver(mainManager, static _ => null);
            var outcomes = new Scene3DShaderOutcomeTracker();
            AssetsManager? activeManager = null;
            using var store = new EphemeralBundleStore(
                mainManager,
                diskResolver,
                outcomes,
                maxOpenBundles: 4,
                maxOpenBundleBytes: 4 * 1024 * 1024,
                onActiveManagerChanged: m => activeManager = m);

            var entry = store.EnsureDiskFileLoaded(gzPath, CancellationToken.None);
            Assert.NotNull(entry);
            Assert.NotNull(entry.WrapperManager);
            Assert.IsType<DummyLogger>(entry.WrapperManager.InstanceLogger);
            Assert.NotNull(activeManager);
            Assert.IsType<DummyLogger>(activeManager.InstanceLogger);
            Assert.All(entry.SerializedFiles, sf => Assert.IsType<DummyLogger>(sf.assetsManager.InstanceLogger));

            lock (capturedInfo)
            {
                Assert.DoesNotContain(capturedInfo, m =>
                    m.Contains(gzPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m, "Read assets...", StringComparison.Ordinal));
            }
        }
        finally
        {
            Logger.Default = previousLogger;
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void MultiSerializedFileBundle_LoadsMaterialFromSecondSerializedFileAndSiblingFallback()
    {
        string tempDir = CreateTempDirectory("multi_sf");
        try
        {
            string sourceBundlePath = UnityFixtureCorpus.File(Fixture70000RelativePath);
            var fixtureInfo = InspectFixtureBundle(sourceBundlePath, "fixture_mat");

            // Build a single UnityFS bundle where entry 0 is an unrelated dummy SerializedFile
            // and entry 1 is the real fixture SerializedFile (mirroring Unity scene bundles with
            // CAB-<hash> + BuildPlayer-<scene> or CAB-<hash>.sharedAssets).
            byte[] dummySfBytes = SyntheticSerializedFile.BuildTextAssets(
                [(PathId: 1001L, Name: "DummyManifest", Script: "manifest")],
                out _);

            var nodes = new List<(string Path, byte[] Payload, uint Flags)>
            {
                ("CAB-00000000000000000000000000000001", dummySfBytes, 4u)
            };
            nodes.AddRange(fixtureInfo.BundleEntries);

            string multiSfBundlePath = Path.Combine(tempDir, "multi_sf_scene.bundle");
            File.WriteAllBytes(multiSfBundlePath, BuildUnityFsBundle(nodes.ToArray()));

            using var mainManager = new AssetsManager { LazyLoading = true };
            var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "MultiSfScene" };
            var cache = new ShaderPreviewSceneCache();

            using var session = new Scene3DShaderAssetSession(
                mainManager,
                fileName =>
                    string.Equals(fileName, fixtureInfo.MaterialFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, "CAB-00000000000000000000000000000001", StringComparison.OrdinalIgnoreCase)
                        ? multiSfBundlePath
                        : null);

            // 1. Exact SerializedFileName points to the SECOND SerializedFile inside the bundle.
            var exactItem = new Scene3DRenderItem
            {
                Index = 0,
                Name = "water_surface",
                MaterialName = fixtureInfo.MaterialName,
                MaterialSourceFileName = fixtureInfo.MaterialFileName,
                MaterialPathId = fixtureInfo.MaterialPathId
            };

            var preparedExact = session.TryPrepareMaterial(snapshot, exactItem, cache, CancellationToken.None);
            Assert.Equal(0, session.MissingMaterialCount);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(preparedExact);
                Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(preparedExact!.Scene, out var reason), reason);
            }

            // 2. Sibling fallback: MaterialSourceFileName points to Entry 0 while MaterialPathId lives in Entry 1.
            var siblingItem = new Scene3DRenderItem
            {
                Index = 1,
                Name = "water_surface_sibling",
                MaterialName = fixtureInfo.MaterialName,
                MaterialSourceFileName = "CAB-00000000000000000000000000000001",
                MaterialPathId = fixtureInfo.MaterialPathId
            };

            var preparedSibling = session.TryPrepareMaterial(snapshot, siblingItem, cache, CancellationToken.None);
            Assert.Equal(0, session.MissingMaterialCount);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(preparedSibling);
                Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(preparedSibling!.Scene, out var reason), reason);
            }

            // Reused the already-open multi-file bundle without reopening it.
            Assert.Equal(1, session.TotalBundleOpenCount);
            Assert.Equal(1, session.OpenBundleCount);
            Assert.Empty(mainManager.assetsFileList);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void CrossBundleMaterial_ResolvesExternalShaderAndTextureViaTargetedFileIdWithoutOpeningUnrelatedBundles()
    {
        string tempDir = CreateTempDirectory("cross_bundle");
        try
        {
            string sourceBundlePath = UnityFixtureCorpus.File(Fixture60003RelativePath);
            var fixtureInfo = InspectFixtureBundle(sourceBundlePath, "fixture_mat");

            // Bundle B: contains the real Unity 6000.3 Shader + Texture2D + .resS under canonical uppercase CAB name.
            string canonicalShaderCab = "CAB-11223344556677889900aabbccddeeff";
            var shaderBundleEntries = new List<(string Path, byte[] Payload, uint Flags)>();
            for (int i = 0; i < fixtureInfo.BundleEntries.Count; i++)
            {
                var entry = fixtureInfo.BundleEntries[i];
                string rewrittenPath = string.Equals(
                    Scene3DShaderAssetSession.ExtractLeafFileName(entry.Path),
                    fixtureInfo.MaterialFileName,
                    StringComparison.OrdinalIgnoreCase)
                    ? canonicalShaderCab
                    : entry.Path;
                shaderBundleEntries.Add((rewrittenPath, entry.Payload, entry.Flags));
            }
            string shaderBundlePath = Path.Combine(tempDir, "shader_and_textures.bundle");
            File.WriteAllBytes(shaderBundlePath, BuildUnityFsBundle(shaderBundleEntries.ToArray()));

            // Bundle D (unrelated): must NEVER be requested or opened!
            string unrelatedBundlePath = Path.Combine(tempDir, "unrelated_dependency.bundle");
            File.WriteAllBytes(unrelatedBundlePath, BuildUnityFsBundle(
            [
                ("CAB-unrelated00000000000000000000001",
                    SyntheticSerializedFile.BuildTextAssets([(1L, "Unused", "unused")], out _),
                    4u)
            ]));

            // Bundle A: contains ONLY a Material whose m_Shader and texture PPtrs reference Bundle B
            // using lowercase "archive:/cab-.../cab-..." (matching Unity Addressables m_Externals),
            // plus an unrelated m_Externals[1] pointing to Bundle D.
            const long crossMatPathId = 5001L;
            string matCab = "CAB-matbundle00000000000000000000001";
            string lowercaseShaderExternal = $"archive:/{canonicalShaderCab.ToLowerInvariant()}/{canonicalShaderCab.ToLowerInvariant()}";
            string unrelatedExternal = "archive:/cab-unrelated00000000000000000000001/cab-unrelated00000000000000000000001";

            byte[] matSfBytes = BuildMaterialSerializedFile(
                unityVersion: "2022.3.20f1",
                materialPathId: crossMatPathId,
                materialName: "cross_bundle_water_mat",
                shaderFileId: 1,
                shaderPathId: fixtureInfo.ShaderPathId,
                parentFileId: 0,
                parentPathId: 0,
                textureSlots: fixtureInfo.TexturePathId != 0
                    ? [(fixtureInfo.TextureSlotName, 1, fixtureInfo.TexturePathId)]
                    : Array.Empty<(string, int, long)>(),
                externals: [lowercaseShaderExternal, unrelatedExternal]);

            string matBundlePath = Path.Combine(tempDir, "material_only.bundle");
            File.WriteAllBytes(matBundlePath, BuildUnityFsBundle([(matCab, matSfBytes, 4u)]));

            // Bundle S: scene bundle containing GameObject ('water_surface') + MeshRenderer referencing Bundle A
            // (m_FileID = 1) plus another unrelated external (m_FileID = 2).
            const long goPathId = 7001L;
            const long rendererPathId = 7002L;
            string sceneCab = "CAB-scenebundle000000000000000000001";
            byte[] sceneSfBytes = BuildGameObjectWithMeshRendererSerializedFile(
                unityVersion: "2022.3.20f1",
                gameObjectPathId: goPathId,
                gameObjectName: "water_surface",
                rendererPathId: rendererPathId,
                materials: [(FileId: 1, PathId: crossMatPathId)],
                externals: [$"archive:/{matCab}/{matCab}", unrelatedExternal]);

            string sceneBundlePath = Path.Combine(tempDir, "scene_water.bundle");
            File.WriteAllBytes(sceneBundlePath, BuildUnityFsBundle([(sceneCab, sceneSfBytes, 4u)]));

            // Register canonical uppercase CAB-1122... in mainManager.ProjectIndex only (not in resolver lambda)
            // to verify ProjectIndex fallback + lowercase cab- -> uppercase CAB- canonicalization!
            using var mainManager = new AssetsManager { LazyLoading = true };
            mainManager.ProjectIndex.AddRecord(
                serializedFileName: canonicalShaderCab,
                originalPath: shaderBundlePath,
                pathId: fixtureInfo.ShaderPathId,
                name: "FixtureShader",
                type: ClassIDType.Shader);

            var requestedLookupNames = new ConcurrentBag<string>();
            string? ResolveDiskPath(string name)
            {
                requestedLookupNames.Add(name);
                if (string.Equals(name, sceneCab, StringComparison.OrdinalIgnoreCase)) return sceneBundlePath;
                if (string.Equals(name, matCab, StringComparison.OrdinalIgnoreCase)) return matBundlePath;
                if (string.Equals(name, "CAB-unrelated00000000000000000000001", StringComparison.OrdinalIgnoreCase)) return unrelatedBundlePath;
                return null;
            }

            var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "CrossBundleScene" };
            var item = new Scene3DRenderItem
            {
                Index = 0,
                Name = "water_surface",
                SourceFileName = sceneCab,
                GameObjectPathId = goPathId,
                MaterialPathId = 0
            };

            var cache = new ShaderPreviewSceneCache();
            using var session = new Scene3DShaderAssetSession(mainManager, ResolveDiskPath);
            var prepared = session.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);

            Assert.Equal(0, session.MissingMaterialCount);
            Assert.Equal(0, session.MissingShaderCount);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(prepared);
                Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared!.Scene, out var reason), reason);
            }

            // Targeted single-m_FileID loading must NEVER query or open the unrelated external bundle!
            Assert.DoesNotContain(requestedLookupNames, static n => n.Contains("unrelated", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(3, session.OpenBundleCount); // scene + material + shader/textures only
            Assert.Equal(3, session.TotalBundleOpenCount);
            Assert.Empty(mainManager.assetsFileList);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void MaterialVariant_InheritsShaderAndPropertiesFromCrossBundleParent()
    {
        string tempDir = CreateTempDirectory("variant_parent");
        try
        {
            string parentBundlePath = UnityFixtureCorpus.File(Fixture70000RelativePath);
            var fixtureInfo = InspectFixtureBundle(parentBundlePath, "fixture_mat");

            const long variantMatPathId = 8001L;
            string variantCab = "CAB-variant0000000000000000000000001";
            byte[] variantSfBytes = BuildMaterialSerializedFile(
                unityVersion: "2022.3.20f1",
                materialPathId: variantMatPathId,
                materialName: "water_variant",
                shaderFileId: 0,
                shaderPathId: 0, // null shader -> must inherit from m_Parent!
                parentFileId: 1,
                parentPathId: fixtureInfo.MaterialPathId,
                textureSlots: Array.Empty<(string, int, long)>(),
                externals: [$"archive:/{fixtureInfo.MaterialFileName}/{fixtureInfo.MaterialFileName}"]);

            string variantBundlePath = Path.Combine(tempDir, "variant.bundle");
            File.WriteAllBytes(variantBundlePath, BuildUnityFsBundle([(variantCab, variantSfBytes, 4u)]));

            using var mainManager = new AssetsManager { LazyLoading = true };
            var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "VariantScene" };
            var item = new Scene3DRenderItem
            {
                Index = 0,
                Name = "water_variant_obj",
                MaterialName = "water_variant",
                MaterialSourceFileName = variantCab,
                MaterialPathId = variantMatPathId
            };

            var cache = new ShaderPreviewSceneCache();
            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name =>
                {
                    if (string.Equals(name, variantCab, StringComparison.OrdinalIgnoreCase)) return variantBundlePath;
                    if (string.Equals(name, fixtureInfo.MaterialFileName, StringComparison.OrdinalIgnoreCase)) return parentBundlePath;
                    return null;
                });

            var prepared = session.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
            Assert.Equal(0, session.MissingMaterialCount);
            Assert.Equal(0, session.MissingShaderCount);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(prepared);
                Assert.True(D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared!.Scene, out var reason), reason);
            }
            Assert.Empty(mainManager.assetsFileList);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void PersistentSessionLru_ReusesOpenBundleAcrossWavesAndEvictsOldestAtCapacity()
    {
        string tempDir = CreateTempDirectory("lru_evict");
        try
        {
            string sourceBundlePath = UnityFixtureCorpus.File(Fixture70000RelativePath);
            var mat1 = InspectFixtureBundle(sourceBundlePath, "fixture_mat");
            var mat2 = InspectFixtureBundle(sourceBundlePath, "fixture_standard");

            // Create 3 distinct physical bundle files with unique CAB names.
            string b1Path = Path.Combine(tempDir, "bundle_a.bundle");
            string b2Path = Path.Combine(tempDir, "bundle_b.bundle");
            string b3Path = Path.Combine(tempDir, "bundle_c.bundle");
            string cab1 = "CAB-lru00000000000000000000000000001";
            string cab2 = "CAB-lru00000000000000000000000000002";
            string cab3 = "CAB-lru00000000000000000000000000003";

            WriteRewrittenCabBundle(mat1, cab1, b1Path);
            WriteRewrittenCabBundle(mat1, cab2, b2Path);
            WriteRewrittenCabBundle(mat1, cab3, b3Path);

            using var mainManager = new AssetsManager { LazyLoading = true };
            var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "LruScene" };
            var cache = new ShaderPreviewSceneCache();

            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name =>
                {
                    if (string.Equals(name, cab1, StringComparison.OrdinalIgnoreCase)) return b1Path;
                    if (string.Equals(name, cab2, StringComparison.OrdinalIgnoreCase)) return b2Path;
                    if (string.Equals(name, cab3, StringComparison.OrdinalIgnoreCase)) return b3Path;
                    return null;
                },
                maxOpenBundles: 2);

            // Wave 1 & Wave 2 hitting TWO different materials in bundle_a -> bundle_a opened ONCE!
            var p1a = session.TryPrepareMaterial(snapshot, MakeMaterialItem(0, cab1, mat1.MaterialPathId, "mat1"), cache, CancellationToken.None);
            var p1b = session.TryPrepareMaterial(snapshot, MakeMaterialItem(1, cab1, mat2.MaterialPathId, "mat2"), cache, CancellationToken.None);
            Assert.Equal(1, session.TotalBundleOpenCount);
            Assert.Equal(1, session.OpenBundleCount);
            Assert.Equal(0, session.TotalEvictedBundleCount);

            // Open bundle_b -> now at capacity (2).
            var p2 = session.TryPrepareMaterial(snapshot, MakeMaterialItem(2, cab2, mat1.MaterialPathId, "mat_b"), cache, CancellationToken.None);
            Assert.Equal(2, session.TotalBundleOpenCount);
            Assert.Equal(2, session.OpenBundleCount);
            Assert.Equal(0, session.TotalEvictedBundleCount);

            // Open bundle_c -> exceeds capacity 2, evicts LRU bundle_a cleanly.
            var p3 = session.TryPrepareMaterial(snapshot, MakeMaterialItem(3, cab3, mat1.MaterialPathId, "mat_c"), cache, CancellationToken.None);
            session.TrimToCapacity();
            Assert.Equal(3, session.TotalBundleOpenCount);
            Assert.Equal(2, session.OpenBundleCount);
            Assert.Equal(1, session.TotalEvictedBundleCount);

            // Re-access previously evicted bundle_a -> reloads cleanly with zero stale PPtr indices.
            var p1Reloaded = session.TryPrepareMaterial(snapshot, MakeMaterialItem(4, cab1, mat1.MaterialPathId, "mat1_reloaded"), cache, CancellationToken.None);
            Assert.Equal(4, session.TotalBundleOpenCount);
            Assert.Equal(2, session.OpenBundleCount);
            Assert.Equal(2, session.TotalEvictedBundleCount);

            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(p1a);
                Assert.NotNull(p1b);
                Assert.NotNull(p2);
                Assert.NotNull(p3);
                Assert.NotNull(p1Reloaded);
            }

            session.Dispose();
            session.Dispose(); // Idempotent dispose
            Assert.Equal(0, session.OpenBundleCount);
            Assert.Empty(mainManager.assetsFileList);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void DiskPathResolution_CachesPositiveAndNegativeLookupsAndCanonicalizesCabCasing()
    {
        string tempDir = CreateTempDirectory("disk_cache");
        try
        {
            string validBundlePath = Path.Combine(tempDir, "valid.bundle");
            File.WriteAllBytes(validBundlePath, [1, 2, 3, 4]);
            string indexedBundlePath = Path.Combine(tempDir, "indexed.bundle");
            File.WriteAllBytes(indexedBundlePath, [5, 6, 7, 8]);

            using var mainManager = new AssetsManager { LazyLoading = true };
            mainManager.ProjectIndex.AddRecord(
                serializedFileName: "CAB-abcdef0123456789abcdef0123456789",
                originalPath: indexedBundlePath,
                pathId: 42L,
                name: "IndexedMat",
                type: ClassIDType.Material);

            var callCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name =>
                {
                    callCounts.AddOrUpdate(name, 1, static (_, c) => c + 1);
                    return string.Equals(name, "valid_file.assets", StringComparison.OrdinalIgnoreCase)
                        ? validBundlePath
                        : null;
                });

            // 1. Negative caching: repeated lookups of missing file only invoke resolver once.
            for (int i = 0; i < 8; i++)
            {
                Assert.Null(session.ResolveDiskPathCached("missing_external.assets"));
            }
            Assert.Equal(1, callCounts["missing_external.assets"]);

            // 2. Positive caching: repeated lookups of existing file only invoke resolver once.
            for (int i = 0; i < 8; i++)
            {
                Assert.Equal(validBundlePath, session.ResolveDiskPathCached("valid_file.assets"));
            }
            Assert.Equal(1, callCounts["valid_file.assets"]);

            // 3. Lowercase archive:/cab-... resolves against uppercase CAB-... in main ProjectIndex!
            string? resolvedViaIndex = session.ResolveDiskPathCached(
                "archive:/cab-abcdef0123456789abcdef0123456789/cab-abcdef0123456789abcdef0123456789");
            Assert.Equal(indexedBundlePath, resolvedViaIndex);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void LoosePlayerAssets_ReadTheMaterialDependencyAndResourceFromTheirOwnDirectory()
    {
        string dir = CreateTempDirectory("player_origins");
        try
        {
            string game = Directory.CreateDirectory(Path.Combine(dir, "Game")).FullName;
            string dlc = Directory.CreateDirectory(Path.Combine(dir, "DLC")).FullName;
            const string file = "sharedassets1.assets";
            const string resource = file + ".resS";
            const long id = 504;
            string ownerPath = Path.Combine(game, "level1");
            string gamePath = Path.Combine(game, file);
            string dlcPath = Path.Combine(dlc, file);
            File.WriteAllBytes(ownerPath, SyntheticSerializedFile.BuildTextAssets([(1L, "Owner", "")], out _));
            File.WriteAllBytes(gamePath, SyntheticSerializedFile.BuildTextAssets([(id, "Body", "")], out _));
            File.WriteAllBytes(dlcPath, SyntheticSerializedFile.BuildTextAssets([(id, "ChessPiece", "")], out _));
            File.WriteAllBytes(Path.Combine(dlc, resource), [11, 12]);

            using var manager = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false };
            manager.LoadFilesForPreview(dlcPath, ownerPath);
            Assert.True(manager.TryFindSerializedFile(file, dlcPath, out var dlcFile));
            Assert.True(manager.TryFindSerializedFile("level1", ownerPath, out var owner));
            owner.m_Externals.Add(new FileIdentifier { fileName = file, pathName = file });
            var reference = new PPtr<TextAsset>(1, id, owner);
            Assert.False(reference.TryGet(out _));
            Assert.Equal(AssetHandle.BuildUniqueID(file, gamePath, id),
                Scene3DStreamingSceneAssembler.ResolveTextureUniqueId(owner, 1, id, manager));

            var asset = ShaderPreviewService.ResolveReference(reference, owner,
                (source, _) => manager.LoadFilesForPreview(source.GetStandaloneExternalPath(source.m_Externals[0])),
                manager.ResolveHandle, CancellationToken.None);
            Assert.Equal("Body", asset.m_Name);
            Assert.Equal(gamePath, asset.assetsFile.originalPath);
            Assert.True(reference.TryGet(out var resolved));
            Assert.Same(asset, resolved);
            Assert.Equal(new byte[] { 11, 12 }, new ResourceReader(resource, dlcFile, 0, 2).GetData());
            Assert.Throws<FileNotFoundException>(() => new ResourceReader(resource, asset.assetsFile, 0, 2).GetData());
            File.WriteAllBytes(Path.Combine(game, resource), [21, 22]);
            Assert.Equal(new byte[] { 21, 22 }, new ResourceReader(resource, asset.assetsFile, 0, 2).GetData());
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    [Fact]
    public void RendererProvidesTheMaterialOnlyWhenTheSnapshotHasNoMaterialReference()
    {
        string tempDir = CreateTempDirectory("go_fallback");
        try
        {
            string fixtureBundlePath = UnityFixtureCorpus.File(Fixture70000RelativePath);
            var fixtureInfo = InspectFixtureBundle(fixtureBundlePath, "fixture_mat");

            const long goPathId = 9001L;
            const long rendererPathId = 9002L;
            string sceneCab = "CAB-fallbackscene0000000000000000001";
            byte[] sceneSfBytes = BuildGameObjectWithMeshRendererSerializedFile(
                unityVersion: "2022.3.20f1",
                gameObjectPathId: goPathId,
                gameObjectName: "water_surface",
                rendererPathId: rendererPathId,
                materials: [(FileId: 1, PathId: fixtureInfo.MaterialPathId)],
                externals: [$"archive:/{fixtureInfo.MaterialFileName}/{fixtureInfo.MaterialFileName}"]);

            string sceneBundlePath = Path.Combine(tempDir, "fallback_scene.bundle");
            File.WriteAllBytes(sceneBundlePath, BuildUnityFsBundle([(sceneCab, sceneSfBytes, 4u)]));

            using var mainManager = new AssetsManager { LazyLoading = true };
            var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "FallbackScene" };

            // A stale explicit material must not render a different material from the GameObject.
            var item = new Scene3DRenderItem
            {
                Index = 0,
                Name = "water_surface",
                MaterialName = "water_surface",
                MaterialSourceFileName = "CAB-nonexistent000000000000000000000",
                MaterialPathId = 999_999_999L,
                SourceFileName = sceneCab,
                GameObjectPathId = goPathId
            };

            var cache = new ShaderPreviewSceneCache();
            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name =>
                {
                    if (string.Equals(name, sceneCab, StringComparison.OrdinalIgnoreCase)) return sceneBundlePath;
                    if (string.Equals(name, fixtureInfo.MaterialFileName, StringComparison.OrdinalIgnoreCase)) return fixtureBundlePath;
                    return null;
                });

            Assert.Null(session.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None));
            Assert.Equal(1, session.MissingMaterialCount);
            var rendererItem = new Scene3DRenderItem { SourceFileName = sceneCab, GameObjectPathId = goPathId };
            var prepared = session.TryPrepareMaterial(snapshot, rendererItem, cache, CancellationToken.None);
            Assert.Equal(1, session.MissingMaterialCount);
            if (ShaderPreviewRendererFactory.Default.IsAvailable)
            {
                Assert.NotNull(prepared);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void StaticBatchedRenderer_SelectsMaterialSlotRelativeToFirstSubMesh()
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = "CAB-staticbatch";

        var mat0 = new PPtr<Material>(0, 101L, sf);
        var mat1 = new PPtr<Material>(0, 202L, sf);

        var renderer = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        renderer.assetsFile = sf;
        renderer.m_Materials = [mat0, mat1];
        renderer.m_StaticBatchInfo = (StaticBatchInfo)RuntimeHelpers.GetUninitializedObject(typeof(StaticBatchInfo));
        renderer.m_StaticBatchInfo.firstSubMesh = 10;
        renderer.m_StaticBatchInfo.subMeshCount = 2;

        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 10, out var rf0, out var selected0));
        Assert.Same(sf, rf0);
        Assert.Equal(101L, selected0.m_PathID);

        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 11, out var rf1, out var selected1));
        Assert.Same(sf, rf1);
        Assert.Equal(202L, selected1.m_PathID);

        // Non-batched renderer indexes directly.
        renderer.m_StaticBatchInfo = null;
        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 1, out _, out var direct1));
        Assert.Equal(202L, direct1.m_PathID);
    }

    [Fact]
    public void WarningDeduplication_LogsAtMostOncePerUniqueKeyAndReason()
    {
        using var mainManager = new AssetsManager { LazyLoading = true };
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "WarnTest" };
        var item = new Scene3DRenderItem
        {
            Index = 0,
            Name = "water_surface",
            MaterialSourceFileName = "CAB-missing-water",
            MaterialPathId = 12345L
        };

        var capturedWarnings = new List<string>();
        var previousLogger = Logger.Default;
        Logger.Default = new CapturingLogger(capturedWarnings);
        try
        {
            var cache = new ShaderPreviewSceneCache();
            using var session = new Scene3DShaderAssetSession(mainManager, static _ => null);

            for (int i = 0; i < 6; i++)
            {
                Assert.Null(session.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None));
            }

            Assert.Equal(6, session.MissingMaterialCount);
            Assert.Equal(1, session.UniqueWarningCount);
            Assert.Single(capturedWarnings, static w => w.Contains("water_surface", StringComparison.Ordinal));
        }
        finally
        {
            Logger.Default = previousLogger;
        }
    }

    [Fact]
    public void GroupWorkByBundle_ClustersItemsSharingSameBundlePreservingOrder()
    {
        var items = new[]
        {
            ("bundleA.bundle", 1),
            ("bundleB.bundle", 2),
            ("BUNDLEA.BUNDLE", 3),
            ("bundleC.bundle", 4),
            ("bundleb.bundle", 5),
            ("bundleA.bundle", 6)
        };

        var groups = Scene3DShaderAssetSession.GroupWorkByBundle(items, static x => x.Item1);
        Assert.Equal(3, groups.Count);
        Assert.Equal(new[] { 1, 3, 6 }, groups[0].Select(static x => x.Item2).ToArray());
        Assert.Equal(new[] { 2, 5 }, groups[1].Select(static x => x.Item2).ToArray());
        Assert.Equal(new[] { 4 }, groups[2].Select(static x => x.Item2).ToArray());
    }

    [Fact]
    public void DiskPathCache_DoesNotPinNegativeHitsWhileScanIncompleteOrWhenProjectIndexGrows()
    {
        string tempDir = CreateTempDirectory("neg_cache");
        try
        {
            string bundlePath = Path.Combine(tempDir, "late_water.bundle");
            File.WriteAllBytes(bundlePath, [1, 2, 3, 4]);

            using var mainManager = new AssetsManager { LazyLoading = true };
            bool scanComplete = false;
            bool diskResolverReady = false;
            int resolverCalls = 0;

            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name =>
                {
                    resolverCalls++;
                    return diskResolverReady && string.Equals(name, "CAB-latewater00000000000000000001", StringComparison.OrdinalIgnoreCase)
                        ? bundlePath
                        : null;
                },
                maxOpenBundles: Scene3DShaderAssetSession.DefaultMaxOpenBundles,
                isProjectScanComplete: () => scanComplete);

            // 1. While project scan is incomplete, negative hits are NOT permanently cached.
            Assert.Null(session.ResolveDiskPathCached("CAB-latewater00000000000000000001"));
            diskResolverReady = true;
            Assert.Equal(bundlePath, session.ResolveDiskPathCached("CAB-latewater00000000000000000001"));
            Assert.Equal(2, resolverCalls);

            // 2. Once scan completes, negative hits ARE cached until ProjectIndex grows.
            scanComplete = true;
            string secondCab = "CAB-latewater00000000000000000002";
            Assert.Null(session.ResolveDiskPathCached(secondCab));
            Assert.Null(session.ResolveDiskPathCached(secondCab));
            int callsBeforeIndexGrowth = resolverCalls;
            Assert.Equal(3, callsBeforeIndexGrowth);

            // Adding a new record to ProjectIndex invalidates the negative cache entry cleanly.
            mainManager.ProjectIndex.AddRecord(
                serializedFileName: secondCab,
                originalPath: bundlePath,
                pathId: 777L,
                name: "water_surface",
                type: ClassIDType.Material);
            Assert.Equal(bundlePath, session.ResolveDiskPathCached(secondCab));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void RendererMaterialSlotSelection_UsesSubsetIndicesAndSafeFallbackWhenSlotOutOfRange()
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = "CAB-slotfallback";

        var nullMat = new PPtr<Material>(0, 0L, sf);
        var mat0 = new PPtr<Material>(0, 1001L, sf);
        var mat1 = new PPtr<Material>(0, 2002L, sf);

        var renderer = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        renderer.assetsFile = sf;
        renderer.m_Materials = [mat0, mat1];
        renderer.m_SubsetIndices = [5u, 8u];

        // Subset index 8 maps to material slot 1 via Renderer.GetMaterialSlotForSubMesh.
        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 8, out _, out var mapped));
        Assert.Equal(2002L, mapped.m_PathID);

        // Out-of-range submesh index safely falls back to slot 0 instead of failing.
        renderer.m_SubsetIndices = null;
        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 99, out _, out var fallback0));
        Assert.Equal(1001L, fallback0.m_PathID);

        // When slot 0 is null, falls back to first non-null material slot.
        renderer.m_Materials = [nullMat, mat1];
        Assert.True(Scene3DShaderAssetSession.TrySelectRendererMaterialSlot(renderer, materialSlot: 99, out _, out var fallback1));
        Assert.Equal(2002L, fallback1.m_PathID);
    }

    [Fact]
    public void MissingMaterialDiagnostic_LogsFilePathIdSlotAndBuiltinVirtualResourceHint()
    {
        using var mainManager = new AssetsManager { LazyLoading = true };
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "DiagTest" };

        var missingWater = new Scene3DRenderItem
        {
            Index = 0,
            Name = "water_surface (17)",
            MaterialName = "WaterMat",
            MaterialSourceFileName = "CAB-missingwater00000000000000001",
            MaterialPathId = 555666L,
            SourceFileName = "level0"
        };

        var missingBuiltin = new Scene3DRenderItem
        {
            Index = 1,
            Name = "BuiltinMesh",
            MaterialName = "Default-Material",
            MaterialSourceFileName = "Resources/unity_builtin_extra",
            MaterialPathId = 10303L,
            SourceFileName = "level0"
        };

        var capturedWarnings = new List<string>();
        var previousLogger = Logger.Default;
        Logger.Default = new CapturingLogger(capturedWarnings);
        try
        {
            var cache = new ShaderPreviewSceneCache();
            using var session = new Scene3DShaderAssetSession(mainManager, static _ => null);

            Assert.Null(session.TryPrepareMaterial(snapshot, missingWater, cache, CancellationToken.None));
            Assert.Null(session.TryPrepareMaterial(snapshot, missingBuiltin, cache, CancellationToken.None));

            Assert.Contains(capturedWarnings, static w =>
                w.Contains("water_surface (17)", StringComparison.Ordinal)
                && w.Contains("CAB-missingwater00000000000000001", StringComparison.Ordinal)
                && w.Contains("555666", StringComparison.Ordinal)
                && w.Contains("slot=", StringComparison.Ordinal));
            Assert.Contains(capturedWarnings, static w =>
                w.Contains("BuiltinMesh", StringComparison.Ordinal)
                && w.Contains("unity_builtin_extra", StringComparison.Ordinal)
                && w.Contains("built-in", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Logger.Default = previousLogger;
        }
    }

    private sealed record FixtureBundleInfo(
        string MaterialFileName,
        string MaterialName,
        long MaterialPathId,
        long ShaderPathId,
        string TextureSlotName,
        long TexturePathId,
        List<(string Path, byte[] Payload, uint Flags)> BundleEntries);

    private static FixtureBundleInfo InspectFixtureBundle(string bundlePath, string materialName)
    {
        string matFileName;
        long matPathId;
        long shaderPathId;
        string texSlotName = "_MainTex";
        long texPathId = 0;

        using (var probe = new AssetsManager { LazyLoading = true })
        {
            probe.LoadFiles(bundlePath);
            var matHandle = probe.ProjectIndex.GetHandles()
                .First(h => h.Type == ClassIDType.Material && string.Equals(h.Name, materialName, StringComparison.Ordinal));
            var mat = Assert.IsType<Material>(probe.ResolveHandle(matHandle));
            matFileName = matHandle.SerializedFileName;
            matPathId = matHandle.PathID;
            Assert.True(mat.m_Shader.TryGet(out var shader));
            shaderPathId = shader.m_PathID;

            if (mat.m_SavedProperties?.m_TexEnvs is { Length: > 0 } texEnvs)
            {
                foreach (var kv in texEnvs)
                {
                    if (kv.Value?.m_Texture != null && !kv.Value.m_Texture.IsNull)
                    {
                        texSlotName = kv.Key;
                        texPathId = kv.Value.m_Texture.m_PathID;
                        break;
                    }
                }
            }
        }

        var entries = new List<(string Path, byte[] Payload, uint Flags)>();
        using (var fr = new FileReader(bundlePath))
        {
            var bf = new BundleFile(fr);
            try
            {
                for (int i = 0; i < bf.fileList.Length; i++)
                {
                    var file = bf.fileList[i];
                    file.stream.Position = 0;
                    using var copy = new MemoryStream();
                    file.stream.CopyTo(copy);
                    bool isSerialized = !file.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                        && !file.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
                    entries.Add((file.path, copy.ToArray(), isSerialized ? 4u : 0u));
                }
            }
            finally
            {
                bf.Dispose();
            }
        }

        return new FixtureBundleInfo(matFileName, materialName, matPathId, shaderPathId, texSlotName, texPathId, entries);
    }

    private static void WriteRewrittenCabBundle(FixtureBundleInfo fixtureInfo, string newCabName, string outputPath)
    {
        var entries = new List<(string Path, byte[] Payload, uint Flags)>(fixtureInfo.BundleEntries.Count);
        for (int i = 0; i < fixtureInfo.BundleEntries.Count; i++)
        {
            var entry = fixtureInfo.BundleEntries[i];
            string leaf = Scene3DShaderAssetSession.ExtractLeafFileName(entry.Path);
            string rewrittenPath = string.Equals(leaf, fixtureInfo.MaterialFileName, StringComparison.OrdinalIgnoreCase)
                ? newCabName
                : entry.Path;
            entries.Add((rewrittenPath, entry.Payload, entry.Flags));
        }
        File.WriteAllBytes(outputPath, BuildUnityFsBundle(entries.ToArray()));
    }

    private static Scene3DRenderItem MakeMaterialItem(int index, string sfName, long matPathId, string name) => new()
    {
        Index = index,
        Name = name,
        MaterialName = name,
        MaterialSourceFileName = sfName,
        MaterialPathId = matPathId
    };

    private static byte[] BuildMaterialSerializedFile(
        string unityVersion,
        long materialPathId,
        string materialName,
        int shaderFileId,
        long shaderPathId,
        int parentFileId,
        long parentPathId,
        (string SlotName, int FileId, long PathId)[] textureSlots,
        string[] externals)
    {
        // Note: Unity binary Material without TypeTree reads m_Parent only via TypeTree; for Material Variant
        // tests where parentPathId != 0, we emit a minimal TypeTree with m_Name, m_Shader, m_Parent, m_SavedProperties.
        bool includeParentTypeTree = parentPathId != 0;

        byte[] payload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, ms, materialName);
            // m_Shader PPtr
            bw.Write(shaderFileId);
            bw.Write(shaderPathId);

            if (includeParentTypeTree)
            {
                // m_Parent PPtr
                bw.Write(parentFileId);
                bw.Write(parentPathId);
                // m_SavedProperties.m_Floats (1 override entry so TryReadFromTypeTree succeeds and tests merge)
                bw.Write(1);
                WriteAlignedString(bw, ms, "_VariantOverride");
                bw.Write(0.75f);
            }
            else
            {
                // Format 22 (2022.3) direct binary Material layout (Material.cs:114-188)
                bw.Write(0); // m_ValidKeywords count
                bw.Write(0); // m_InvalidKeywords count
                bw.Write(0u); // m_LightmapFlags
                bw.Write(false); // m_EnableInstancingVariants
                bw.Write(false); // m_DoubleSidedGI
                AlignStream(bw, ms, 4);
                bw.Write(-1); // m_CustomRenderQueue
                bw.Write(0); // stringTagMap count
                bw.Write(0); // disabledShaderPasses count

                // m_SavedProperties
                bw.Write(textureSlots.Length);
                for (int i = 0; i < textureSlots.Length; i++)
                {
                    WriteAlignedString(bw, ms, textureSlots[i].SlotName);
                    bw.Write(textureSlots[i].FileId);
                    bw.Write(textureSlots[i].PathId);
                    bw.Write(1f); bw.Write(1f); // m_Scale
                    bw.Write(0f); bw.Write(0f); // m_Offset
                }
                bw.Write(0); // m_Ints count
                bw.Write(0); // m_Floats count
                bw.Write(0); // m_Colors count
                bw.Write(0); // m_BuildTextureStacks count
            }

            bw.Flush();
            payload = ms.ToArray();
        }

        if (includeParentTypeTree)
        {
            var nodes = new (int Level, string Type, string Name, int ByteSize, int MetaFlag)[]
            {
                (0, "Material", "Base", -1, 0),
                (1, "string", "m_Name", -1, 0),
                (2, "Array", "Array", -1, 0x4000),
                (3, "int", "size", 4, 0),
                (3, "char", "data", 1, 0),
                (1, "PPtr<Shader>", "m_Shader", 12, 0),
                (2, "int", "m_FileID", 4, 0),
                (2, "SInt64", "m_PathID", 8, 0),
                (1, "PPtr<Material>", "m_Parent", 12, 0),
                (2, "int", "m_FileID", 4, 0),
                (2, "SInt64", "m_PathID", 8, 0),
                (1, "UnityPropertySheet", "m_SavedProperties", -1, 0),
                (2, "map", "m_Floats", -1, 0),
                (3, "Array", "Array", -1, 0),
                (4, "int", "size", 4, 0),
                (4, "pair", "data", -1, 0),
                (5, "string", "first", -1, 0),
                (6, "Array", "Array", -1, 0x4000),
                (7, "int", "size", 4, 0),
                (7, "char", "data", 1, 0),
                (5, "float", "second", 4, 0)
            };
            return BuildSerializedFile(
                unityVersion,
                [(ClassId: (int)ClassIDType.Material, TypeTreeNodes: nodes)],
                [(PathId: materialPathId, TypeIndex: 0, Payload: payload)],
                externals);
        }

        return BuildSerializedFile(
            unityVersion,
            [(ClassId: (int)ClassIDType.Material, TypeTreeNodes: null)],
            [(PathId: materialPathId, TypeIndex: 0, Payload: payload)],
            externals);
    }

    private static byte[] BuildGameObjectWithMeshRendererSerializedFile(
        string unityVersion,
        long gameObjectPathId,
        string gameObjectName,
        long rendererPathId,
        (int FileId, long PathId)[] materials,
        string[] externals)
    {
        byte[] goPayload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(1); // m_Component_size
            bw.Write(0); // component m_FileID
            bw.Write(rendererPathId); // component m_PathID
            bw.Write(0); // m_Layer
            WriteAlignedString(bw, ms, gameObjectName);
            bw.Write((ushort)0); // m_Tag
            bw.Write(true); // m_IsActive
            bw.Flush();
            goPayload = ms.ToArray();
        }

        byte[] rendererPayload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            // Component.m_GameObject
            bw.Write(0);
            bw.Write(gameObjectPathId);

            // Renderer (Unity 2022.3 direct binary layout: Renderer.cs:56-211)
            bw.Write(true); // m_Enabled
            bw.Write((byte)1); // m_CastShadows
            bw.Write((byte)1); // m_ReceiveShadows
            bw.Write((byte)1); // m_DynamicOccludee
            bw.Write((byte)0); // m_StaticShadowCaster
            bw.Write((byte)1); // m_MotionVectors
            bw.Write((byte)1); // m_LightProbeUsage
            bw.Write((byte)1); // m_ReflectionProbeUsage
            bw.Write((byte)0); // m_RayTracingMode
            bw.Write((byte)0); // m_RayTraceProcedural
            AlignStream(bw, ms, 4);
            bw.Write(1u); // m_RenderingLayerMask
            bw.Write(0); // m_RendererPriority
            bw.Write((ushort)0xFFFF); // m_LightmapIndex
            bw.Write((ushort)0xFFFF); // m_LightmapIndexDynamic
            bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f); // m_LightmapTilingOffset
            bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f); // m_LightmapTilingOffsetDynamic

            bw.Write(materials.Length);
            for (int i = 0; i < materials.Length; i++)
            {
                bw.Write(materials[i].FileId);
                bw.Write(materials[i].PathId);
            }

            bw.Write((ushort)0); // m_StaticBatchInfo.firstSubMesh
            bw.Write((ushort)0); // m_StaticBatchInfo.subMeshCount
            bw.Write(0); bw.Write(0L); // m_StaticBatchRoot
            bw.Write(0); bw.Write(0L); // m_ProbeAnchor
            bw.Write(0); bw.Write(0L); // m_LightProbeVolumeOverride
            bw.Write(0u); // m_SortingLayerID
            bw.Write((short)0); // m_SortingLayer
            bw.Write((short)0); // m_SortingOrder
            AlignStream(bw, ms, 4);

            // MeshRenderer fields (2022.3)
            bw.Write(0); bw.Write(0L); // m_AdditionalVertexStreams
            bw.Write(0); bw.Write(0L); // m_EnlightenVertexStream

            bw.Flush();
            rendererPayload = ms.ToArray();
        }

        return BuildSerializedFile(
            unityVersion,
            [
                (ClassId: (int)ClassIDType.GameObject, TypeTreeNodes: null),
                (ClassId: (int)ClassIDType.MeshRenderer, TypeTreeNodes: null)
            ],
            [
                (PathId: gameObjectPathId, TypeIndex: 0, Payload: goPayload),
                (PathId: rendererPathId, TypeIndex: 1, Payload: rendererPayload)
            ],
            externals);
    }

    private static byte[] BuildSerializedFile(
        string unityVersion,
        (int ClassId, (int Level, string Type, string Name, int ByteSize, int MetaFlag)[]? TypeTreeNodes)[] types,
        (long PathId, int TypeIndex, byte[] Payload)[] objects,
        string[] externals)
    {
        const int headerSize = 48;
        bool enableTypeTree = types.Any(static t => t.TypeTreeNodes != null);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(enableTypeTree);

        bw.Write(types.Length);
        for (int t = 0; t < types.Length; t++)
        {
            bw.Write(types[t].ClassId);
            bw.Write(false); // m_IsStrippedType
            bw.Write((short)-1); // m_ScriptTypeIndex
            bw.Write(new byte[16]); // m_OldTypeHash
            if (enableTypeTree)
            {
                var nodes = types[t].TypeTreeNodes ?? Array.Empty<(int, string, string, int, int)>();
                var stringBuf = new List<byte>();
                uint AddString(string s)
                {
                    uint offset = (uint)stringBuf.Count;
                    stringBuf.AddRange(Encoding.UTF8.GetBytes(s));
                    stringBuf.Add(0);
                    return offset;
                }

                var encodedNodes = new (int Level, uint TypeOffset, uint NameOffset, int ByteSize, int MetaFlag)[nodes.Length];
                for (int n = 0; n < nodes.Length; n++)
                {
                    encodedNodes[n] = (nodes[n].Level, AddString(nodes[n].Type), AddString(nodes[n].Name), nodes[n].ByteSize, nodes[n].MetaFlag);
                }

                bw.Write(encodedNodes.Length);
                bw.Write(stringBuf.Count);
                for (int n = 0; n < encodedNodes.Length; n++)
                {
                    var node = encodedNodes[n];
                    bw.Write((ushort)1); // m_Version
                    bw.Write((byte)node.Level); // m_Level
                    bw.Write((byte)(node.TypeOffset == 0 ? 0 : (nodes[n].Type == "Array" ? 1 : 0))); // m_TypeFlags
                    bw.Write(node.TypeOffset); // m_TypeStrOffset
                    bw.Write(node.NameOffset); // m_NameStrOffset
                    bw.Write(node.ByteSize); // m_ByteSize
                    bw.Write(n); // m_Index
                    bw.Write(node.MetaFlag); // m_MetaFlag
                    bw.Write(0UL); // m_RefTypeHash (format 22 / >= 19)
                }
                bw.Write(stringBuf.ToArray());
                bw.Write(0); // m_TypeDependencies count (format >= 21)
            }
        }

        bw.Write(objects.Length);
        long start = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            AlignStream(bw, ms, 4);
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Payload.Length);
            bw.Write(objects[i].TypeIndex);
            start += (objects[i].Payload.Length + 7) & ~7;
        }

        bw.Write(0); // script types
        bw.Write(externals.Length);
        for (int i = 0; i < externals.Length; i++)
        {
            bw.Write((byte)0); // tempEmpty
            bw.Write(new byte[16]); // guid
            bw.Write(0); // type
            bw.Write(Encoding.UTF8.GetBytes(externals[i] + "\0"));
        }

        bw.Write(0); // ref types
        bw.Write((byte)0); // userInformation
        uint metadataSize = (uint)(ms.Position - headerSize);
        AlignStream(bw, ms, 16);
        long dataOffset = ms.Position;

        for (int i = 0; i < objects.Length; i++)
        {
            bw.Write(objects[i].Payload);
            while ((ms.Position - dataOffset) % 8 != 0)
            {
                bw.Write((byte)0);
            }
        }

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static byte[] BuildUnityFsBundle((string Path, byte[] Payload, uint Flags)[] nodes)
    {
        using var combined = new MemoryStream();
        var dirEntries = new List<(long Offset, long Size, uint Flags, string Path)>(nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
        {
            long off = combined.Position;
            combined.Write(nodes[i].Payload, 0, nodes[i].Payload.Length);
            dirEntries.Add((off, nodes[i].Payload.Length, nodes[i].Flags, nodes[i].Path));
        }

        byte[] raw = combined.ToArray();
        byte[] blockInfo;
        using (var biMs = new MemoryStream())
        {
            biMs.Write(new byte[16]); // uncompressedDataHash
            WriteInt32BE(biMs, 1); // 1 block
            WriteUInt32BE(biMs, (uint)raw.Length);
            WriteUInt32BE(biMs, (uint)raw.Length);
            WriteUInt16BE(biMs, (ushort)CompressionType.None);
            WriteInt32BE(biMs, dirEntries.Count);
            for (int i = 0; i < dirEntries.Count; i++)
            {
                WriteInt64BE(biMs, dirEntries[i].Offset);
                WriteInt64BE(biMs, dirEntries[i].Size);
                WriteUInt32BE(biMs, dirEntries[i].Flags);
                biMs.Write(Encoding.UTF8.GetBytes(dirEntries[i].Path));
                biMs.WriteByte(0);
            }
            blockInfo = biMs.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
        WriteUInt32BE(ms, 6u);
        ms.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
        ms.Write(Encoding.ASCII.GetBytes("2022.3.40f1\0"));
        long sizePos = ms.Position;
        WriteInt64BE(ms, 0L);
        WriteUInt32BE(ms, (uint)blockInfo.Length);
        WriteUInt32BE(ms, (uint)blockInfo.Length);
        WriteUInt32BE(ms, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined);
        ms.Write(blockInfo);
        ms.Write(raw);
        byte[] result = ms.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan((int)sizePos, 8), result.Length);
        return result;
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        AlignStream(bw, ms, 4);
    }

    private static void AlignStream(BinaryWriter bw, MemoryStream ms, int alignment)
    {
        while (ms.Position % alignment != 0)
        {
            bw.Write((byte)0);
        }
    }

    private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
    private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
    private static void WriteInt64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"AssetStudio_ShaderLoader_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed class CapturingLogger(List<string> warnings) : ILogger
    {
        public void Log(LoggerEvent loggerEvent, string message)
        {
            if (loggerEvent == LoggerEvent.Warning)
            {
                lock (warnings)
                {
                    warnings.Add(message);
                }
            }
        }
    }

    private sealed class CapturingInfoLogger(List<string> messages) : ILogger
    {
        public void Log(LoggerEvent loggerEvent, string message)
        {
            if (loggerEvent == LoggerEvent.Info)
            {
                lock (messages)
                {
                    messages.Add(message);
                }
            }
        }
    }
}

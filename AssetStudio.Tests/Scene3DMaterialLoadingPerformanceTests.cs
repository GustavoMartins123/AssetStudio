#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using Xunit;

namespace AssetStudio.Tests;

using NumericsVector3 = System.Numerics.Vector3;

[Collection("ResourceReaderXorHeuristic")]
public sealed class Scene3DMaterialLoadingPerformanceTests
{
    private const string Fixture60003RelativePath = "6000.3/fixture/StandaloneWindows64/lz4/fixture";

    [Fact]
    public void BuildShaderCoherentPreparationOrder_GroupsByShaderWithinPartitions_AndLeavesBuildPreparationOrderUntouched()
    {
        var items = new[]
        {
            new Scene3DRenderItem { Index = 0, Name = "A0", IsActive = true, ShaderName = "Standard", MaterialSourceFileName = "m0.assets" },
            new Scene3DRenderItem { Index = 1, Name = "I0", IsActive = false, ShaderName = "Lit", MaterialSourceFileName = "m1.assets" },
            new Scene3DRenderItem { Index = 2, Name = "A1", IsActive = true, ShaderName = "Lit", MaterialSourceFileName = "m2.assets" },
            new Scene3DRenderItem { Index = 3, Name = "C0", IsActive = true, IsCollider = true, ShaderName = "Standard", MaterialSourceFileName = "m3.assets" },
            new Scene3DRenderItem { Index = 4, Name = "A2", IsActive = true, ShaderName = "standard", MaterialSourceFileName = "m4.assets" },
            new Scene3DRenderItem { Index = 5, Name = "A3", IsActive = true, ShaderName = "", MaterialSourceFileName = "fallback.assets" },
            new Scene3DRenderItem { Index = 6, Name = "A4", IsActive = true, ShaderName = "  ", MaterialSourceFileName = "FALLBACK.ASSETS" },
            new Scene3DRenderItem { Index = 7, Name = "I1", IsActive = false, ShaderName = "Standard", MaterialSourceFileName = "m7.assets" },
            new Scene3DRenderItem { Index = 8, Name = "I2", IsActive = false, ShaderName = "lit", MaterialSourceFileName = "m8.assets" }
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "ShaderCoherentOrder",
            Items = items,
            UniqueMeshes = Array.Empty<Scene3DUniqueMesh>(),
            BoundsMin = new NumericsVector3(-1f),
            BoundsMax = new NumericsVector3(1f),
            FocusBoundsMin = new NumericsVector3(-1f),
            FocusBoundsMax = new NumericsVector3(1f)
        };

        var baseOrder = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, includeInactive: true);
        Assert.Equal([0, 2, 4, 5, 6, 1, 7, 8], GetIndices(baseOrder));

        var coherentAll = Scene3DShaderWavePlanner.BuildShaderCoherentPreparationOrder(snapshot, includeInactive: true);
        Assert.Equal([0, 4, 2, 5, 6, 1, 8, 7], GetIndices(coherentAll));

        var coherentActiveOnly = Scene3DShaderWavePlanner.BuildShaderCoherentPreparationOrder(snapshot, includeInactive: false);
        Assert.Equal([0, 4, 2, 5, 6], GetIndices(coherentActiveOnly));
    }

    [Fact]
    public void ResolveStageConcurrencies_PreservesMaterialParallelismAndReclaimsUnusedSlots()
    {
        Assert.Equal((0, 0), SceneShaderWaveExecution.ResolveStageConcurrencies(8, materialCount: 0, meshCount: 0));
        Assert.Equal((0, 6), SceneShaderWaveExecution.ResolveStageConcurrencies(6, materialCount: 0, meshCount: 12));
        Assert.Equal((6, 0), SceneShaderWaveExecution.ResolveStageConcurrencies(6, materialCount: 12, meshCount: 0));

        Assert.Equal((1, 1), SceneShaderWaveExecution.ResolveStageConcurrencies(1, materialCount: 8, meshCount: 8));
        Assert.Equal((2, 1), SceneShaderWaveExecution.ResolveStageConcurrencies(2, materialCount: 8, meshCount: 8));
        Assert.Equal((2, 1), SceneShaderWaveExecution.ResolveStageConcurrencies(3, materialCount: 8, meshCount: 8));
        Assert.Equal((4, 2), SceneShaderWaveExecution.ResolveStageConcurrencies(6, materialCount: 12, meshCount: 12));
        Assert.Equal((5, 3), SceneShaderWaveExecution.ResolveStageConcurrencies(8, materialCount: 20, meshCount: 20));
        Assert.Equal((11, 5), SceneShaderWaveExecution.ResolveStageConcurrencies(16, materialCount: 30, meshCount: 30));

        Assert.Equal((1, 7), SceneShaderWaveExecution.ResolveStageConcurrencies(8, materialCount: 1, meshCount: 20));
    }

    [Fact]
    public void AreMaterialTexturesResolvableInMain_ChecksTexturesWithoutRequiringShaderDependencies()
    {
        using var mainManager = new AssetsManager();
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile)
            .GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        sf.fileName = "main.assets";
        sf.assetsManager = mainManager;
        sf.m_Externals = new List<FileIdentifier>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>
        {
            [20L] = new ObjectInfo { m_PathID = 20L, classID = (int)ClassIDType.RenderTexture }
        };

        var residentTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        residentTex.assetsFile = sf;
        residentTex.m_PathID = 10L;
        sf.ObjectsDic[10L] = residentTex;

        var shaderWithMissingDep = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shaderWithMissingDep.assetsFile = sf;
        shaderWithMissingDep.m_Dependencies = [new PPtr<Shader>(fileID: 0, pathID: 999L, sf)];

        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.assetsFile = sf;
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs =
            [
                new KeyValuePair<string, UnityTexEnv>("_Empty", new UnityTexEnv(new PPtr<Texture>(0, 0, sf), new Vector2(1f, 1f), new Vector2(0f, 0f))),
                new KeyValuePair<string, UnityTexEnv>("_MainTex", new UnityTexEnv(new PPtr<Texture>(0, 10L, sf), new Vector2(1f, 1f), new Vector2(0f, 0f))),
                new KeyValuePair<string, UnityTexEnv>("_RuntimeRt", new UnityTexEnv(new PPtr<Texture>(0, 20L, sf), new Vector2(1f, 1f), new Vector2(0f, 0f)))
            ]
        };

        Assert.True(Scene3DDependencyPreloader.AreMaterialTexturesResolvableInMain(mainManager, material));
        Assert.False(Scene3DDependencyPreloader.AreAllExternalAssetsResolvableInMain(mainManager, material, shaderWithMissingDep));

        material.m_SavedProperties.m_TexEnvs =
        [
            new KeyValuePair<string, UnityTexEnv>("_Missing", new UnityTexEnv(new PPtr<Texture>(0, 30L, sf), new Vector2(1f, 1f), new Vector2(0f, 0f)))
        ];

        Assert.False(Scene3DDependencyPreloader.AreMaterialTexturesResolvableInMain(mainManager, material));
        Assert.False(Scene3DDependencyPreloader.AreAllExternalAssetsResolvableInMain(mainManager, material, shaderWithMissingDep));
    }

    [Fact]
    public void ShaderPreviewSceneCache_OversizedReaderStaysActiveAndEvictsOlderEntries()
    {
        var cache = new ShaderPreviewSceneCache(
            maxReaderEntries: 4,
            maxTextureEntries: 4,
            maxTextureBytes: 1024,
            maxReaderBytes: 512);
        var rk1 = new ShaderPreviewSceneCache.ReaderCacheKey("bundle.assets", 1);
        var rk2 = new ShaderPreviewSceneCache.ReaderCacheKey("bundle.assets", 2);
        var r1 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        var r2 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));

        Assert.Same(r1, cache.GetOrAddReader(rk1, () => r1));
        Assert.Equal(1, cache.ReaderCount);
        Assert.True(cache.TryGetReader(rk1, out var hit1));
        Assert.Same(r1, hit1);

        Assert.Same(r2, cache.GetOrAddReader(rk2, () => r2));
        Assert.Equal(1, cache.ReaderCount);
        Assert.False(cache.TryGetReader(rk1, out _));
        Assert.True(cache.TryGetReader(rk2, out var hit2));
        Assert.Same(r2, hit2);
    }

    [Fact]
    public void ShaderPreviewSceneCache_SessionCacheIsUnboundedForReadersAndClearReadersPreservesTextures()
    {
        var sessionCache = ShaderPreviewSceneCache.CreateSessionCache();
        Assert.Equal(long.MaxValue, sessionCache.MaxReaderBytes);
        Assert.Equal(ShaderPreviewSceneCache.SharedMaxTextureBytes, sessionCache.MaxTextureBytes);

        var rk = new ShaderPreviewSceneCache.ReaderCacheKey("scene.assets", 10);
        var reader = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        sessionCache.GetOrAddReader(rk, () => reader);

        var tk = new ShaderPreviewSceneCache.TextureCacheKey("scene.assets", 20, LinearColorSpace: false);
        var tex = new ShaderPreviewTexture(
            16, 16, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[16 * 16 * 4],
            Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
        sessionCache.GetOrAddTexture(tk, () => tex);

        Assert.Equal(1, sessionCache.ReaderCount);
        Assert.Equal(1, sessionCache.TextureCount);

        long reclaimed = sessionCache.ClearReaders();
        Assert.True(reclaimed > 0);
        Assert.Equal(0, sessionCache.ReaderCount);
        Assert.Equal(0L, sessionCache.ReaderBytes);
        Assert.Equal(1, sessionCache.TextureCount);
    }

    [Fact]
    public void ShaderPreviewSceneCache_GpuStubScopedViewSkipsLz4InsertionAndSharesLiveWeakReference()
    {
        var parentCache = ShaderPreviewSceneCache.CreateSessionCache();
        var scoped = parentCache.CreateScopedView(static (_, _, _) => null);
        var key = new ShaderPreviewSceneCache.TextureCacheKey("gpu.assets", 55, LinearColorSpace: true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference<ShaderPreviewTexture> PopulateAndVerifyLiveHit(
            ShaderPreviewSceneCache scopedCache,
            ShaderPreviewSceneCache baseCache,
            ShaderPreviewSceneCache.TextureCacheKey texKey)
        {
            var pixels = new byte[64 * 64 * 4];
            Array.Fill(pixels, (byte)0x7F);
            var tex = new ShaderPreviewTexture(
                64, 64, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
                Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);

            int factoryCalls = 0;
            var stored = scopedCache.GetOrAddTexture(texKey, () => { factoryCalls++; return tex; });
            Assert.Same(tex, stored);
            Assert.Equal(1, factoryCalls);
            Assert.Equal(0, baseCache.TextureCount);
            Assert.Equal(0L, baseCache.TextureBytes);

            var live = scopedCache.GetOrAddTexture(texKey, () =>
            {
                factoryCalls++;
                throw new InvalidOperationException("Live weak reference hit must skip factory.");
            });
            Assert.Same(tex, live);
            Assert.Equal(1, factoryCalls);

            return new WeakReference<ShaderPreviewTexture>(tex);
        }

        var weakTex = PopulateAndVerifyLiveHit(scoped, parentCache, key);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        Assert.False(weakTex.TryGetTarget(out _));
        Assert.False(scoped.TryGetTexture(key, out _));
        Assert.Equal(0, parentCache.TextureCount);
        Assert.Equal(0L, parentCache.TextureBytes);
    }

    [Fact]
    public void TryPrepareMaterialBatch_WithConstrainedExplicitReaderBudget_ReusesBatchReaderWithoutRedecoding()
    {
        var (bundlePath, item, snapshot) = FindFixtureMaterialItem();
        var cache = new ShaderPreviewSceneCache(
            maxReaderEntries: 1,
            maxTextureEntries: 16,
            maxTextureBytes: 16L * 1024 * 1024,
            maxReaderBytes: 1);

        using var mainManager = new AssetsManager { LazyLoading = true };
        Func<string, string?> resolveDisk = file =>
            string.Equals(file, item.MaterialSourceFileName, StringComparison.OrdinalIgnoreCase) ? bundlePath : null;

        var requests = new[]
        {
            new Scene3DShaderMaterialBatchRequest(
                0,
                item,
                new Scene3DShaderPrepareOptions(
                    EnableShadows: false,
                    EnableAdditionalLights: false,
                    EnableLightmap: false,
                    EnableDirLightmap: false,
                    EnableShadowmask: false,
                    FogMode: 0)),
            new Scene3DShaderMaterialBatchRequest(
                1,
                item,
                new Scene3DShaderPrepareOptions(
                    EnableShadows: true,
                    EnableAdditionalLights: false,
                    EnableLightmap: false,
                    EnableDirLightmap: false,
                    EnableShadowmask: false,
                    FogMode: 0))
        };

        var results = new PreparedScene3DShaderMaterial?[requests.Length];
        var errors = new Exception?[requests.Length];

        using var session = new Scene3DShaderAssetSession(
            mainManager,
            resolveDisk,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            () => true);
        session.TryPrepareMaterialBatch(
            snapshot,
            requests,
            cache,
            (idx, prepared, error) =>
            {
                results[idx] = prepared;
                errors[idx] = error;
            },
            CancellationToken.None,
            maxDegreeOfParallelism: 2);

        Assert.Null(errors[0]);
        Assert.Null(errors[1]);
        Assert.NotNull(results[0]);
        Assert.NotNull(results[1]);
        Assert.Equal(results[0]!.Scene.ShaderName, results[1]!.Scene.ShaderName);
        Assert.Equal(1, session.TotalShaderDiskDecodeCount);
        Assert.Equal(1, cache.ReaderCount);
    }

    [Fact]
    public void TryPrepareMaterial_InMainManagerLazyMode_ReusesCachedReaderWithoutRedecodingShader()
    {
        var (bundlePath, item, snapshot) = FindFixtureMaterialItem();
        var cache = ShaderPreviewSceneCache.CreateSessionCache();

        using var mainManager = new AssetsManager { LazyLoading = true };
        mainManager.LoadFiles(bundlePath);
        Func<string, string?> resolveDisk = file =>
            string.Equals(file, item.MaterialSourceFileName, StringComparison.OrdinalIgnoreCase) ? bundlePath : null;

        PreparedScene3DShaderMaterial? first;
        using (var session1 = new Scene3DShaderAssetSession(
            mainManager,
            resolveDisk,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            () => true))
        {
            first = session1.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
            Assert.NotNull(first);
            Assert.Equal(1, cache.ReaderCount);
            Assert.Equal(1, session1.TotalShaderDiskDecodeCount);

            for (int i = 0; i < 3; i++)
            {
                var repeat = session1.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
                Assert.NotNull(repeat);
                Assert.Equal(first!.Scene.ShaderName, repeat!.Scene.ShaderName);
                Assert.Equal(first.Scene.Operations.Count, repeat.Scene.Operations.Count);
            }

            Assert.Equal(1, session1.TotalShaderDiskDecodeCount);
        }

        using (var session2 = new Scene3DShaderAssetSession(
            mainManager,
            resolveDisk,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            () => true))
        {
            var warm = session2.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
            Assert.NotNull(warm);
            Assert.Equal(first!.Scene.ShaderName, warm!.Scene.ShaderName);
            Assert.Equal(0, session2.TotalShaderDiskDecodeCount);
        }
    }

    private static int[] GetIndices(IReadOnlyList<Scene3DRenderItem> ordered)
    {
        var indices = new int[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            indices[i] = ordered[i].Index;
        }
        return indices;
    }

    private static (string BundlePath, Scene3DRenderItem Item, Scene3DPreviewSnapshot Snapshot) FindFixtureMaterialItem()
    {
        string bundlePath = UnityFixtureCorpus.File(Fixture60003RelativePath);
        string? materialSfName = null;
        long materialPathId = 0;
        string materialName = string.Empty;

        using (var probeScope = Scene3DEphemeralBundleReader.Open(bundlePath, serializedFilesOnly: false, lazyBlockDecompression: true))
        {
            Assert.NotNull(probeScope);
            foreach (var sf in probeScope!.SerializedFiles)
            {
                foreach (var info in sf.m_Objects)
                {
                    if (info.classID != (int)ClassIDType.Material)
                    {
                        continue;
                    }

                    var mat = probeScope.MaterializeObject<Material>(sf.fileName, info.m_PathID, cacheInSerializedFile: false);
                    if (mat != null && mat.m_Shader != null && !mat.m_Shader.IsNull)
                    {
                        materialSfName = sf.fileName;
                        materialPathId = info.m_PathID;
                        materialName = mat.m_Name ?? "FixtureMat";
                        break;
                    }
                }
                if (materialPathId != 0)
                {
                    break;
                }
            }
        }

        Assert.False(string.IsNullOrEmpty(materialSfName), "Expected at least one Material referencing a Shader in the fixture bundle.");

        var item = new Scene3DRenderItem
        {
            Index = 0,
            Name = materialName,
            MaterialName = materialName,
            MaterialSourceFileName = materialSfName!,
            MaterialPathId = materialPathId,
            SourceFileName = materialSfName!,
            IsActive = true
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MaterialPerfFixture",
            Items = [item],
            UniqueMeshes = Array.Empty<Scene3DUniqueMesh>(),
            BoundsMin = new NumericsVector3(-1f),
            BoundsMax = new NumericsVector3(1f),
            FocusBoundsMin = new NumericsVector3(-1f),
            FocusBoundsMax = new NumericsVector3(1f)
        };
        return (bundlePath, item, snapshot);
    }
}

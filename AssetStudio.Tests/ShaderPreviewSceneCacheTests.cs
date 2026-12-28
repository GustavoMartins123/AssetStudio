using System;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests;

[Collection(nameof(MemoryBudgetAndLz4CacheTests))]
public sealed class ShaderPreviewSceneCacheTests
{
    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static byte[] CreateCompressiblePixels(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int px = i >> 2;
            pixels[i + 0] = (byte)((px >> 4) & 0xFF);
            pixels[i + 1] = (byte)((px >> 6) & 0xFF);
            pixels[i + 2] = (byte)(((px >> 2) & 0x3F) * 4);
            pixels[i + 3] = 255;
        }
        return pixels;
    }

    [Fact]
    public void LiveTextureSharing_ReusesExactInstanceWhileAlive_AndRematerializesAfterGc()
    {
        var cache = new ShaderPreviewSceneCache(maxReaderEntries: 8, maxTextureEntries: 16, maxTextureBytes: 4L * 1024 * 1024);
        var key = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets#1111", 42, LinearColorSpace: true);
        string assetKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(key, ShaderPreviewTextureDimension.Texture2D);
        byte[] expectedPixels = CreateCompressiblePixels(256, 256);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference<ShaderPreviewTexture> PopulateAndCheckLiveHits(
            ShaderPreviewSceneCache targetCache,
            ShaderPreviewSceneCache.TextureCacheKey texKey,
            string cacheKey,
            byte[] sourcePixels)
        {
            int factoryCalls = 0;
            var original = new ShaderPreviewTexture(
                256, 256, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])sourcePixels.Clone(),
                Filter: 1, Wrap: 0, Anisotropy: 2, MipBias: 0f,
                Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true)
            {
                UnityTextureUsage = 5,
                AssetCacheKey = cacheKey
            };

            var first = targetCache.GetOrAddTexture(texKey, () => { factoryCalls++; return original; });
            Assert.Same(original, first);
            Assert.Equal(1, factoryCalls);
            Assert.Equal(1, targetCache.CompressedTextureCount);

            // Repeated GetOrAddTexture and TryGetTexture hits MUST return the exact live reference
            // with zero duplicate byte[] allocations and zero factory invocations.
            var second = targetCache.GetOrAddTexture(texKey, () => { factoryCalls++; throw new InvalidOperationException("Factory must not run on live hit."); });
            Assert.Same(original, second);
            Assert.Same(original.Pixels, second.Pixels);
            Assert.Equal(1, factoryCalls);

            Assert.True(targetCache.TryGetTexture(texKey, out var third));
            Assert.Same(original, third);
            Assert.Same(original.Pixels, third!.Pixels);

            return new WeakReference<ShaderPreviewTexture>(original);
        }

        var weakRef = PopulateAndCheckLiveHits(cache, key, assetKey, expectedPixels);

        // Zero strong retention: once callers drop their references, GC collects the live instance.
        ForceFullGc();
        Assert.False(weakRef.TryGetTarget(out _), "Cache must not strongly retain the live ShaderPreviewTexture for LZ4 entries.");

        // After GC, cache cleanly re-materializes from LZ4 and begins live-sharing the newly materialized instance.
        Assert.True(cache.TryGetTexture(key, out var rematerialized1));
        Assert.NotNull(rematerialized1);
        Assert.True(rematerialized1!.Pixels.AsSpan().SequenceEqual(expectedPixels));
        Assert.Equal(assetKey, rematerialized1.AssetCacheKey);
        Assert.True(rematerialized1.Srgb);
        Assert.True(rematerialized1.IsRgbmEncoded);
        Assert.Equal(5, rematerialized1.UnityTextureUsage);

        Assert.True(cache.TryGetTexture(key, out var rematerialized2));
        Assert.Same(rematerialized1, rematerialized2);
    }

    [Fact]
    public void LiveTextureSharing_OversizedTextureExceedingMaxBytes_SharesWhileAlive_AndDropsOnGc()
    {
        // Cap is 8 KB; texture is 64 KB incompressible random bytes -> LZ4 cache refuses to retain it.
        var cache = new ShaderPreviewSceneCache(maxReaderEntries: 4, maxTextureEntries: 8, maxTextureBytes: 8 * 1024);
        var key = new ShaderPreviewSceneCache.TextureCacheKey("large.assets#2222", 99, LinearColorSpace: false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference<ShaderPreviewTexture> PopulateOversizedAndCheckSharing(
            ShaderPreviewSceneCache targetCache,
            ShaderPreviewSceneCache.TextureCacheKey texKey)
        {
            var randomPixels = new byte[64 * 1024];
            new Random(777).NextBytes(randomPixels);
            var oversized = new ShaderPreviewTexture(
                128, 128, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, randomPixels,
                Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f)
            {
                AssetCacheKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(texKey, ShaderPreviewTextureDimension.Texture2D)
            };

            int factoryCalls = 0;
            var first = targetCache.GetOrAddTexture(texKey, () => { factoryCalls++; return oversized; });
            Assert.Same(oversized, first);
            Assert.Equal(1, factoryCalls);

            // LZ4 cache did NOT retain it (exceeds maxTextureBytes), yet live WeakReference sharing hits!
            Assert.Equal(0, targetCache.TextureCount);
            Assert.Equal(0L, targetCache.TextureBytes);

            var second = targetCache.GetOrAddTexture(texKey, () => { factoryCalls++; throw new InvalidOperationException("Factory must not run while oversized texture is live."); });
            Assert.Same(oversized, second);
            Assert.True(targetCache.TryGetTexture(texKey, out var third));
            Assert.Same(oversized, third);

            return new WeakReference<ShaderPreviewTexture>(oversized);
        }

        var weakOversized = PopulateOversizedAndCheckSharing(cache, key);

        ForceFullGc();
        Assert.False(weakOversized.TryGetTarget(out _), "Oversized texture must not be strongly retained.");
        Assert.False(cache.TryGetTexture(key, out _), "Once collected, oversized texture must not remain cached.");
    }

    [Fact]
    public void GpuResidentStubLookup_SkipsDecodeAndLz4_AndDoesNotMutateParentCache()
    {
        var parentCache = new ShaderPreviewSceneCache();
        var key = new ShaderPreviewSceneCache.TextureCacheKey("scene.assets#abcd", 500, LinearColorSpace: true);
        string assetKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(key, ShaderPreviewTextureDimension.Texture2D);

        byte[] pixels = CreateCompressiblePixels(128, 128);
        var fullTexture = new ShaderPreviewTexture(
            128, 128, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 2, Wrap: 0, Anisotropy: 4, MipBias: 0f,
            Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true)
        {
            AssetCacheKey = assetKey
        };

        var residentStub = fullTexture.ToGpuResidentStub();
        Assert.True(residentStub.IsGpuResidentStub);
        Assert.Empty(residentStub.Pixels);
        Assert.Equal(pixels.Length, residentStub.EffectivePixelByteLength);
        Assert.Equal(assetKey, residentStub.AssetCacheKey);

        int lookupCalls = 0;
        var scopedCache = parentCache.CreateScopedView((requestedKey, srgb, dim) =>
        {
            lookupCalls++;
            if (requestedKey == assetKey && srgb && (!dim.HasValue || dim.Value == ShaderPreviewTextureDimension.Texture2D))
            {
                return residentStub;
            }
            return null;
        });

        int factoryCalls = 0;
        var hit = scopedCache.GetOrAddTexture(key, () =>
        {
            factoryCalls++;
            return fullTexture;
        });

        Assert.Equal(0, factoryCalls);
        Assert.True(lookupCalls >= 1);
        Assert.Same(residentStub, hit);
        Assert.True(hit.IsGpuResidentStub);
        Assert.Empty(hit.Pixels);
        Assert.Equal(pixels.Length, hit.EffectivePixelByteLength);
        Assert.Equal(assetKey, hit.AssetCacheKey);

        // Parent cache must remain untouched and never return a scoped renderer's stub.
        Assert.False(parentCache.TryGetTexture(key, out _));
        Assert.Equal(0, parentCache.TextureCount);
    }

    [Fact]
    public void SharedTextureKey_MatchesIdenticallyBetweenFullTextureAndGpuResidentStub()
    {
        var pixels = CreateCompressiblePixels(64, 64);
        var full = new ShaderPreviewTexture(
            64, 64, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels,
            Filter: 2, Wrap: 1, Anisotropy: 8, MipBias: -0.25f,
            ArraySize: 1, Comparison: false, VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true, WrapV: 2, WrapW: 0)
        {
            AssetCacheKey = "shared.assets#f00d:1234:2"
        };

        var stub = full.ToGpuResidentStub();
        Assert.True(stub.IsGpuResidentStub);
        Assert.Empty(stub.Pixels);
        Assert.Equal(pixels.Length, stub.EffectivePixelByteLength);
        Assert.Same(stub, stub.ToGpuResidentStub());

        var fullKey = D3D11ShaderPreviewRenderer.SceneRenderer.SharedTextureKey.Create(full, generateMips: false);
        var stubKey = D3D11ShaderPreviewRenderer.SceneRenderer.SharedTextureKey.Create(stub, generateMips: false);
        Assert.Equal(fullKey, stubKey);
        Assert.Equal(pixels.Length, stubKey.PixelByteLength);

        var fullGenMipsKey = D3D11ShaderPreviewRenderer.SceneRenderer.SharedTextureKey.Create(full, generateMips: true);
        var stubGenMipsKey = D3D11ShaderPreviewRenderer.SceneRenderer.SharedTextureKey.Create(stub, generateMips: true);
        Assert.Equal(fullGenMipsKey, stubGenMipsKey);
        Assert.NotEqual(fullKey, fullGenMipsKey);
    }

    [Fact]
    public void ComputeExpectedTextureSrgb_MatchesDirectAndLinearOnlyTextureFormats()
    {
        static Texture2D MakeTex2D(TextureFormat format, int colorSpace)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = $"Tex_{format}_{colorSpace}";
            tex.m_TextureFormat = format;
            tex.m_ColorSpace = colorSpace;
            tex.platform = BuildTarget.StandaloneWindows64;
            return tex;
        }

        // sRGB-authored color formats in linear pipeline -> Srgb = true.
        Assert.True(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.RGBA32, colorSpace: 1), effectiveLinear: true));
        Assert.True(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.DXT5, colorSpace: 1), effectiveLinear: true));
        Assert.True(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.BC7, colorSpace: 1), effectiveLinear: true));

        // Gamma pipeline (effectiveLinear = false) or linear-authored texture (m_ColorSpace = 0) -> Srgb = false.
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.RGBA32, colorSpace: 1), effectiveLinear: false));
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.DXT5, colorSpace: 0), effectiveLinear: true));

        // Non-sRGB GPU formats (BC5 normal, BC6H HDR, RGBAHalf, R8, Alpha8) -> Srgb = false even if m_ColorSpace == 1.
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.BC5, colorSpace: 1), effectiveLinear: true));
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.BC6H, colorSpace: 1), effectiveLinear: true));
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.RGBAHalf, colorSpace: 1), effectiveLinear: true));
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.R8, colorSpace: 1), effectiveLinear: true));
        Assert.False(ShaderPreviewService.ComputeExpectedTextureSrgb(MakeTex2D(TextureFormat.Alpha8, colorSpace: 1), effectiveLinear: true));
    }

    [Fact]
    public void GetOrAddTexture_TextureAssetOverload_HitsGpuResidentStubWithExactSrgbWithoutReadingPixels()
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = "sharedassets1.assets";
        sf.originalPath = string.Empty;
        sf.fullName = string.Empty;

        // 1) sRGB-authored DXT5 texture with unreadable/empty image_data: hitting the stub must bypass ReadTextureUncached completely.
        var colorAsset = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        colorAsset.assetsFile = sf;
        colorAsset.m_PathID = 370;
        colorAsset.m_Name = "AlbedoMap";
        colorAsset.m_TextureFormat = TextureFormat.DXT5;
        colorAsset.m_ColorSpace = 1;
        colorAsset.platform = BuildTarget.StandaloneWindows64;

        Assert.True(ShaderPreviewSceneCache.TryCreateTextureKey(colorAsset, linearColorSpace: true, out var colorKey));
        string colorAssetCacheKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(colorKey, ShaderPreviewTextureDimension.Texture2D);
        var colorStub = new ShaderPreviewTexture(
            2048, 2048, 12, PreviewTextureFormat.Bc3Unorm, 16, true, Array.Empty<byte>(),
            Filter: 2, Wrap: 0, Anisotropy: 4, MipBias: 0f,
            Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true)
        {
            AssetCacheKey = colorAssetCacheKey,
            LogicalPixelByteLength = 5_592_416
        };

        // 2) Linear-only BC5 normal map marked m_ColorSpace = 1 in a linear pipeline: expected Srgb MUST be false.
        var normalAsset = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        normalAsset.assetsFile = sf;
        normalAsset.m_PathID = 371;
        normalAsset.m_Name = "NormalMap";
        normalAsset.m_TextureFormat = TextureFormat.BC5;
        normalAsset.m_ColorSpace = 1;
        normalAsset.platform = BuildTarget.StandaloneWindows64;

        Assert.True(ShaderPreviewSceneCache.TryCreateTextureKey(normalAsset, linearColorSpace: true, out var normalKey));
        string normalAssetCacheKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(normalKey, ShaderPreviewTextureDimension.Texture2D);
        var normalStub = new ShaderPreviewTexture(
            1024, 1024, 11, PreviewTextureFormat.Bc5Unorm, 16, true, Array.Empty<byte>(),
            Filter: 2, Wrap: 0, Anisotropy: 4, MipBias: 0f,
            Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: false)
        {
            AssetCacheKey = normalAssetCacheKey,
            LogicalPixelByteLength = 1_398_112
        };

        var baseCache = new ShaderPreviewSceneCache();
        var scoped = baseCache.CreateScopedView((requestedKey, srgb, dim) =>
        {
            if (dim != ShaderPreviewTextureDimension.Texture2D)
            {
                return null;
            }
            if (requestedKey == colorAssetCacheKey && srgb)
            {
                return colorStub;
            }
            if (requestedKey == normalAssetCacheKey && !srgb)
            {
                return normalStub;
            }
            return null;
        });

        var hitColor = scoped.GetOrAddTexture(colorAsset, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true);
        Assert.Same(colorStub, hitColor);
        Assert.True(hitColor.IsGpuResidentStub);

        var hitNormal = scoped.GetOrAddTexture(normalAsset, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: true);
        Assert.Same(normalStub, hitNormal);
        Assert.True(hitNormal.IsGpuResidentStub);
        Assert.False(hitNormal.Srgb);
    }
}

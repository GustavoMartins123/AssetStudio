using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Indexing;
using AssetStudio.Models;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;
using Xunit;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[CollectionDefinition(nameof(MemoryBudgetAndLz4CacheTests), DisableParallelization = true)]
public sealed class MemoryBudgetAndLz4CacheTestCollection { }

[Collection(nameof(MemoryBudgetAndLz4CacheTests))]
public sealed class MemoryBudgetAndLz4CacheTests
{
    // -------------------------------------------------------------------------
    // 1. SerializedShaderPreview: Detach Shader/SerializedFile + On-Demand Decode + Stage Memoization
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedShaderPreview_DetachesShaderAndSerializedFile_AndSlicesOnlyD3D11Segments()
    {
        var (reader, weakShader, weakFile, originalBlobBytes) = CreateDetachedReaderAndWeakRefs();

        ForceFullCompactingGc();

        Assert.False(weakShader.TryGetTarget(out _), "SerializedShaderPreview must not retain the source Shader instance.");
        Assert.False(weakFile.TryGetTarget(out _), "SerializedShaderPreview must not retain the source SerializedFile instance.");

        Assert.True(reader.EstimatedMemoryBytes > 0);
        // Non-D3D11 platform padding (256 KB) was sliced away when constructing the detached reader.
        Assert.True(reader.EstimatedMemoryBytes < originalBlobBytes,
            $"Expected detached reader ({reader.EstimatedMemoryBytes} B) to drop non-D3D11 platform bytes from original blob ({originalBlobBytes} B).");

        // Reader still prepares passes accurately after source Shader and SerializedFile are collected.
        var sub = reader.SubShaders[0];
        var pass = sub.Passes[0];
        var prepared = reader.PreparePass(sub, pass, new HashSet<string>(StringComparer.Ordinal), reader.Values);
        Assert.True(prepared.Vertex.Bytecode.Length >= 40);
        Assert.True(prepared.Fragment.Bytecode.Length >= 40);
    }

    [Fact]
    public void SerializedShaderPreview_OnDemandMultiSegmentDecodeAndStageMemoization_MatchesParityAndDeduplicatesWork()
    {
        byte[] vsA = BuildSyntheticDxbc(tag: 0x11111111u, payloadBytes: 256);
        byte[] vsB = BuildSyntheticDxbc(tag: 0x22222222u, payloadBytes: 256);
        byte[] psA = BuildSyntheticDxbc(tag: 0x33333333u, payloadBytes: 320);
        byte[] psB = BuildSyntheticDxbc(tag: 0x44444444u, payloadBytes: 320);
        byte[] psC = BuildSyntheticDxbc(tag: 0x55555555u, payloadBytes: 320);

        var shader = BuildSyntheticMultiSegmentPlayerShader(
            vsVariants:
            [
                ([], vsA, 0),
                (["SKINNED"], vsB, 0)
            ],
            psVariants:
            [
                ([], psA, 1),
                (["NORMALMAP"], psB, 1),
                (["EMISSION", "NORMALMAP"], psC, 2)
            ],
            nonD3d11PaddingBytes: 0);

        var reader = Assert.IsType<SerializedShaderPreview>(ShaderPreviewReader.Read(shader));
        var sub = reader.SubShaders[0];
        var pass = sub.Passes[0];

        SerializedShaderPreview.ClearSharedSegmentCache();
        Assert.Equal(0L, SerializedShaderPreview.SharedSegmentCacheBytes);

        // Simulate 30 materials sharing 2 VS and 3 PS variants with distinct per-material render state values
        // and irrelevant extra keywords.
        var materialConfigs = new (string[] Keywords, float ZWrite, float Cull, byte[] ExpectedVs, byte[] ExpectedPs)[]
        {
            (["IRRELEVANT_A"], 1f, 2f, vsA, psA),
            (["IRRELEVANT_B"], 0f, 0f, vsA, psA),
            (["NORMALMAP", "UNUSED_1"], 1f, 2f, vsA, psB),
            (["NORMALMAP", "UNUSED_2"], 0f, 1f, vsA, psB),
            (["SKINNED", "NORMALMAP", "EMISSION"], 1f, 2f, vsB, psC),
            (["SKINNED", "NORMALMAP", "EMISSION", "UNUSED_3"], 0f, 0f, vsB, psC)
        };

        for (int round = 0; round < 5; round++)
        {
            foreach (var cfg in materialConfigs)
            {
                var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
                {
                    ["_ZWrite"] = new NumericsVector4(cfg.ZWrite, 0, 0, 0),
                    ["_Cull"] = new NumericsVector4(cfg.Cull, 0, 0, 0)
                };
                var prepared = reader.PreparePass(sub, pass, new HashSet<string>(cfg.Keywords, StringComparer.Ordinal), values);

                Assert.True(prepared.Vertex.Bytecode.AsSpan().SequenceEqual(cfg.ExpectedVs));
                Assert.True(prepared.Fragment.Bytecode.AsSpan().SequenceEqual(cfg.ExpectedPs));
                Assert.Equal(cfg.ZWrite >= 0.5f, prepared.State.ZWrite);
                Assert.Equal(cfg.Cull < 0.5f ? ShaderPreviewCull.Off : (cfg.Cull < 1.5f ? ShaderPreviewCull.Front : ShaderPreviewCull.Back), prepared.State.Cull);
                Assert.Single(prepared.Fragment.Buffers);
                Assert.Equal("UnityPerMaterial", prepared.Fragment.Buffers[0].Name);
            }
        }

        // 30 PreparePass calls across only 3 distinct declared keyword combinations (2 VS + 3 PS = 5 unique stages):
        Assert.Equal(3L, reader.SelectionCacheMisses);
        Assert.Equal(27L, reader.SelectionCacheHits);
        Assert.Equal(5L, reader.StageCacheMisses);
        Assert.Equal(55L, reader.StageCacheHits);
        Assert.Equal(5, reader.StageCacheCount);
        Assert.True(SerializedShaderPreview.SharedSegmentCacheBytes <= SerializedShaderPreview.SharedSegmentCacheMaxBytes);

        // Clearing the shared decompressed segment LRU leaves the reader completely functional via on-demand LZ4 decode.
        SerializedShaderPreview.ClearSharedSegmentCache();
        Assert.Equal(0L, SerializedShaderPreview.SharedSegmentCacheBytes);

        // Construct a fresh reader from the same compressed blob and decode segment 2 on-demand after segment cache clear.
        var freshReader = Assert.IsType<SerializedShaderPreview>(ShaderPreviewReader.Read(shader));
        var freshPrepared = freshReader.PreparePass(
            freshReader.SubShaders[0],
            freshReader.SubShaders[0].Passes[0],
            new HashSet<string>(["SKINNED", "NORMALMAP", "EMISSION"], StringComparer.Ordinal),
            freshReader.Values);
        Assert.True(freshPrepared.Vertex.Bytecode.AsSpan().SequenceEqual(vsB));
        Assert.True(freshPrepared.Fragment.Bytecode.AsSpan().SequenceEqual(psC));
    }

    // -------------------------------------------------------------------------
    // 2. ShaderPreviewSceneCache: LZ4 Round-Trip Parity + Bounded 128 MB Tex / 64 MB Reader LRU
    // -------------------------------------------------------------------------

    [Fact]
    public void ShaderPreviewSceneCache_Lz4TextureRoundTrip_BitExactForCompressibleAndIncompressibleFallback()
    {
        Assert.Equal(128L * 1024 * 1024, ShaderPreviewSceneCache.DefaultMaxTextureBytes);
        Assert.Equal(64L * 1024 * 1024, ShaderPreviewSceneCache.DefaultMaxReaderBytes);
        Assert.Equal(128, ShaderPreviewSceneCache.DefaultMaxReaderEntries);

        var cache = new ShaderPreviewSceneCache();

        // 1) Compressible RGBA8 texture (512x512 = 1 MB raw, structured pattern)
        var rgbaPixels = new byte[512 * 512 * 4];
        for (int i = 0; i < rgbaPixels.Length; i += 4)
        {
            int px = i >> 2;
            rgbaPixels[i + 0] = (byte)((px >> 5) & 0xFF);
            rgbaPixels[i + 1] = (byte)((px >> 7) & 0xFF);
            rgbaPixels[i + 2] = (byte)(((px >> 3) & 0x3F) * 4);
            rgbaPixels[i + 3] = 255;
        }

        // 2) Compressible HDRP RGBA16F texture (256x256x8 = 512 KB raw)
        var hdrpPixels = new byte[256 * 256 * 8];
        for (int i = 0; i < hdrpPixels.Length; i += 8)
        {
            hdrpPixels[i + 0] = 0x00;
            hdrpPixels[i + 1] = 0x3C; // 1.0h
            hdrpPixels[i + 2] = 0x00;
            hdrpPixels[i + 3] = 0x38; // 0.5h
            hdrpPixels[i + 4] = 0x00;
            hdrpPixels[i + 5] = 0x34; // 0.25h
            hdrpPixels[i + 6] = 0x00;
            hdrpPixels[i + 7] = 0x3C;
        }

        // 3) Incompressible random noise texture (64 KB -> >= 92% compressed ratio -> stored raw)
        var randomPixels = new byte[64 * 1024];
        new Random(12345).NextBytes(randomPixels);

        var kRgba = new ShaderPreviewSceneCache.TextureCacheKey("bundle_a", 100, false);
        var kHdrp = new ShaderPreviewSceneCache.TextureCacheKey("bundle_a", 101, true);
        var kRand = new ShaderPreviewSceneCache.TextureCacheKey("bundle_a", 102, false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference<ShaderPreviewTexture> PopulateAndVerifyLiveSharing(
            ShaderPreviewSceneCache targetCache,
            ShaderPreviewSceneCache.TextureCacheKey keyRgba,
            byte[] srcRgba,
            ShaderPreviewSceneCache.TextureCacheKey keyHdrp,
            byte[] srcHdrp,
            ShaderPreviewSceneCache.TextureCacheKey keyRand,
            byte[] srcRand)
        {
            var localRgbaTex = new ShaderPreviewTexture(
                512, 512, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])srcRgba.Clone(),
                Filter: 2, Wrap: 0, Anisotropy: 8, MipBias: -0.5f, ArraySize: 1, Comparison: false, VolumeDepth: 0,
                Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true, WrapV: 1, WrapW: 2)
            {
                AssetCacheKey = "bundle_a:100:2:0"
            };
            var localHdrpTex = new ShaderPreviewTexture(
                256, 256, 1, PreviewTextureFormat.Rgba16Float, 8, false, (byte[])srcHdrp.Clone(),
                Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f, ArraySize: 1, Comparison: false, VolumeDepth: 0,
                Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: false)
            {
                AssetCacheKey = "bundle_a:101:2:1"
            };
            var localRandTex = new ShaderPreviewTexture(
                128, 128, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])srcRand.Clone(),
                Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f)
            {
                AssetCacheKey = "bundle_a:102:2:0"
            };

            targetCache.GetOrAddTexture(keyRgba, () => localRgbaTex);
            targetCache.GetOrAddTexture(keyHdrp, () => localHdrpTex);
            targetCache.GetOrAddTexture(keyRand, () => localRandTex);

            // While strongly alive, zero-retention WeakReference sharing returns the exact same instance.
            Assert.True(targetCache.TryGetTexture(keyRgba, out var liveHit));
            Assert.Same(localRgbaTex, liveHit);

            return new WeakReference<ShaderPreviewTexture>(localRgbaTex);
        }

        var weakRgba = PopulateAndVerifyLiveSharing(cache, kRgba, rgbaPixels, kHdrp, hdrpPixels, kRand, randomPixels);

        Assert.Equal(3, cache.TextureCount);
        Assert.Equal(2, cache.CompressedTextureCount);
        Assert.Equal(1, cache.RawTextureCount);
        long expectedRawTotal = rgbaPixels.LongLength + hdrpPixels.LongLength + randomPixels.LongLength;
        Assert.Equal(expectedRawTotal, cache.TextureUncompressedBytes);
        Assert.True(cache.TextureBytes < expectedRawTotal / 4,
            $"Expected LZ4 texture cache ({cache.TextureBytes} B) to compress far below raw total ({expectedRawTotal} B).");

        // Once the live reference is GC-collected, cache re-materializes a fresh bit-exact copy from LZ4.
        ForceFullCompactingGc();
        Assert.False(weakRgba.TryGetTarget(out _), "LZ4-compressed cache entry must not strongly retain the original ShaderPreviewTexture.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void VerifyMaterializedAndMutateDetached(
            ShaderPreviewSceneCache targetCache,
            ShaderPreviewSceneCache.TextureCacheKey key,
            byte[] expectedPixels)
        {
            Assert.True(targetCache.TryGetTexture(key, out var hitRgba));
            Assert.NotNull(hitRgba);
            Assert.True(hitRgba!.Pixels.AsSpan().SequenceEqual(expectedPixels));
            Assert.Equal(512, hitRgba.Width);
            Assert.Equal(512, hitRgba.Height);
            Assert.Equal(PreviewTextureFormat.Rgba8Unorm, hitRgba.Format);
            Assert.Equal(2, hitRgba.Filter);
            Assert.Equal(0, hitRgba.Wrap);
            Assert.Equal(1, hitRgba.WrapV);
            Assert.Equal(2, hitRgba.WrapW);
            Assert.Equal(8, hitRgba.Anisotropy);
            Assert.Equal(-0.5f, hitRgba.MipBias);
            Assert.True(hitRgba.Srgb);
            Assert.Equal("bundle_a:100:2:0", hitRgba.AssetCacheKey);

            // Mutating a transient copy before it is collected must NEVER corrupt the cached LZ4 payload.
            hitRgba.Pixels[0] ^= 0xFF;
        }

        VerifyMaterializedAndMutateDetached(cache, kRgba, rgbaPixels);
        ForceFullCompactingGc();

        Assert.True(cache.TryGetTexture(kRgba, out var hitRgbaAgain));
        Assert.True(hitRgbaAgain!.Pixels.AsSpan().SequenceEqual(rgbaPixels));

        Assert.True(cache.TryGetTexture(kHdrp, out var hitHdrp));
        Assert.True(hitHdrp!.Pixels.AsSpan().SequenceEqual(hdrpPixels));
        Assert.Equal(PreviewTextureFormat.Rgba16Float, hitHdrp.Format);

        Assert.True(cache.TryGetTexture(kRand, out var hitRand));
        Assert.True(hitRand!.Pixels.AsSpan().SequenceEqual(randomPixels));

        cache.Clear();
        Assert.Equal(0, cache.TextureCount);
        Assert.Equal(0L, cache.TextureBytes);
        Assert.Equal(0L, cache.TextureUncompressedBytes);
        Assert.Equal(0, cache.CompressedTextureCount);
        Assert.Equal(0, cache.RawTextureCount);
    }

    [Fact]
    public void ShaderPreviewSceneCache_EnforcesStrictTextureAndShaderReaderByteBudgetsWithLruEviction()
    {
        // A) Texture cache: compressed byte budget holds > 8 MB raw inside 128 KB compressed budget,
        // and strictly evicts LRU incompressible textures when byte cap is exceeded.
        const long texBudget = 128L * 1024;
        var texCache = new ShaderPreviewSceneCache(maxReaderEntries: 16, maxTextureEntries: 64, maxTextureBytes: texBudget);

        var compressibleTemplate = new byte[1024 * 1024]; // 1 MB compressible -> ~6 KB LZ4
        for (int i = 0; i < compressibleTemplate.Length; i++)
        {
            compressibleTemplate[i] = (byte)((i / 64) & 0xFF);
        }

        for (int i = 0; i < 10; i++)
        {
            var key = new ShaderPreviewSceneCache.TextureCacheKey("comp.assets", 1000 + i, false);
            var tex = new ShaderPreviewTexture(512, 512, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, compressibleTemplate, 1, 0, 1, 0f);
            texCache.GetOrAddTexture(key, () => tex);
        }

        Assert.Equal(10, texCache.TextureCount);
        Assert.Equal(10L * 1024 * 1024, texCache.TextureUncompressedBytes);
        Assert.True(texCache.TextureBytes <= texBudget);

        // Now insert incompressible 48 KB textures -> at most 2 fit in 128 KB alongside small compressed entries.
        var randKeys = new ShaderPreviewSceneCache.TextureCacheKey[5];

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void InsertRandomTextures(
            ShaderPreviewSceneCache targetCache,
            ShaderPreviewSceneCache.TextureCacheKey[] keys,
            long budget)
        {
            var rng = new Random(99);
            for (int i = 0; i < keys.Length; i++)
            {
                var buf = new byte[48 * 1024];
                rng.NextBytes(buf);
                keys[i] = new ShaderPreviewSceneCache.TextureCacheKey("rand.assets", 2000 + i, false);
                var tex = new ShaderPreviewTexture(128, 96, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, buf, 1, 0, 1, 0f);
                targetCache.GetOrAddTexture(keys[i], () => tex);
                Assert.True(targetCache.TextureBytes <= budget,
                    $"TextureBytes ({targetCache.TextureBytes}) exceeded budget ({budget}).");
                if (i == 1)
                {
                    // Promote randKeys[0] so randKeys[1] becomes older than randKeys[0].
                    Assert.True(targetCache.TryGetTexture(keys[0], out _));
                }
            }
        }

        InsertRandomTextures(texCache, randKeys, texBudget);
        ForceFullCompactingGc();

        Assert.False(texCache.TryGetTexture(randKeys[1], out _));
        Assert.True(texCache.TryGetTexture(randKeys[4], out _));

        // B) Shader reader cache: enforce strict maxReaderBytes budget with LRU eviction.
        var reader1 = CreateSizedSerializedReader(approxCompressedBlobBytes: 120 * 1024, seed: 1);
        var reader2 = CreateSizedSerializedReader(approxCompressedBlobBytes: 120 * 1024, seed: 2);
        var reader3 = CreateSizedSerializedReader(approxCompressedBlobBytes: 120 * 1024, seed: 3);

        long singleSize = ShaderPreviewSceneCache.EstimateReaderMemoryBytes(reader1);
        Assert.True(singleSize >= 100 * 1024, $"Expected reader EstimatedMemoryBytes >= 100 KB, got {singleSize}.");

        long readerBudget = (long)(singleSize * 2.4); // Fits 2 readers, must evict 1 when 3rd arrives.
        var readerCache = new ShaderPreviewSceneCache(
            maxReaderEntries: 16,
            maxTextureEntries: 16,
            maxTextureBytes: 1024 * 1024,
            maxReaderBytes: readerBudget);

        var rk1 = new ShaderPreviewSceneCache.ReaderCacheKey("shaders.assets", 1);
        var rk2 = new ShaderPreviewSceneCache.ReaderCacheKey("shaders.assets", 2);
        var rk3 = new ShaderPreviewSceneCache.ReaderCacheKey("shaders.assets", 3);

        readerCache.GetOrAddReader(rk1, () => reader1);
        readerCache.GetOrAddReader(rk2, () => reader2);
        Assert.Equal(2, readerCache.ReaderCount);
        Assert.True(readerCache.ReaderBytes <= readerBudget);

        // Touch rk1 so rk2 is LRU.
        Assert.True(readerCache.TryGetReader(rk1, out _));

        readerCache.GetOrAddReader(rk3, () => reader3);
        Assert.Equal(2, readerCache.ReaderCount);
        Assert.True(readerCache.ReaderBytes <= readerBudget,
            $"ReaderBytes ({readerCache.ReaderBytes}) exceeded budget ({readerBudget}).");
        Assert.True(readerCache.TryGetReader(rk1, out _));
        Assert.False(readerCache.TryGetReader(rk2, out _));
        Assert.True(readerCache.TryGetReader(rk3, out _));

        readerCache.Clear();
        Assert.Equal(0, readerCache.ReaderCount);
        Assert.Equal(0L, readerCache.ReaderBytes);
        Assert.Equal(0L, SerializedShaderPreview.SharedSegmentCacheBytes);
    }

    // -------------------------------------------------------------------------
    // 3. AssetIndexArena.Clear() & Utf8StringPool.Clear() Release LOH Cleanly
    // -------------------------------------------------------------------------

    [Fact]
    public void AssetIndexArena_Clear_ReleasesLargeObjectHeapArraysAndRemainsUsable()
    {
        var arena = new AssetIndexArena();
        const int recordCount = 300_000;

        for (int i = 0; i < recordCount; i++)
        {
            arena.AddRecord(
                serializedFileName: $"cab-bundle-{i & 31:D2}",
                originalPath: $@"C:\synthetic\bundles\bundle_{i & 31:D2}.bundle",
                pathId: i + 1L,
                name: $"SyntheticAssetName_{i:D7}_Variant_{i % 97}",
                type: ClassIDType.Texture2D,
                container: $"assets/environment/zone_{i & 63}/prop_{i:D7}.png",
                byteStart: i * 128L,
                byteSize: 4096L);
        }

        Assert.Equal(recordCount, arena.Count);
        long estimateBefore = arena.EstimateMemoryBytes();
        Assert.True(estimateBefore > 40L * 1024 * 1024,
            $"Expected populated arena estimate > 40 MB, got {estimateBefore / (1024.0 * 1024.0):F1} MB.");

        ForceFullCompactingGc();
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        arena.Clear();

        Assert.Equal(0, arena.Count);
        Assert.Equal(1, arena.InternedStringCount);
        long estimateAfter = arena.EstimateMemoryBytes();
        Assert.True(estimateAfter < 64L * 1024,
            $"Expected cleared arena estimate < 64 KB, got {estimateAfter} bytes.");

        ForceFullCompactingGc();
        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        long reclaimedBytes = heapBefore - heapAfter;
        Assert.True(reclaimedBytes > 25L * 1024 * 1024,
            $"Expected AssetIndexArena.Clear() to reclaim > 25 MB of managed LOH, reclaimed {reclaimedBytes / (1024.0 * 1024.0):F1} MB (before={heapBefore / (1024.0 * 1024.0):F1} MB, after={heapAfter / (1024.0 * 1024.0):F1} MB).");

        // Verify arena remains 100% functional after Clear().
        int newIdx = arena.AddRecord(
            serializedFileName: "cab-fresh",
            originalPath: @"C:\synthetic\fresh.bundle",
            pathId: 777L,
            name: "FreshMesh",
            type: ClassIDType.Mesh,
            container: "assets/meshes/fresh.mesh",
            byteStart: 512,
            byteSize: 2048);
        Assert.Equal(0, newIdx);
        Assert.Equal("FreshMesh", arena.GetName(newIdx));
        Assert.Equal("assets/meshes/fresh.mesh", arena.GetContainer(newIdx));
        Assert.Equal(777L, arena.GetPathId(newIdx));
        Assert.Equal(ClassIDType.Mesh, arena.GetType(newIdx));
    }

    // -------------------------------------------------------------------------
    // 4. BigArrayPool<byte>: <= 1 MB via ArrayPool.Shared, > 1 MB Bounded & Gen2-Trimmed
    // -------------------------------------------------------------------------

    [Fact]
    public void BigArrayPool_LargeBuffersStayBoundedAndTrimOnGen2Gc_NoPermanent120MbLohPin()
    {
        BigArrayPool<byte>.TrimLargeBuffers();
        ForceFullCompactingGc();

        // 1) Buffers <= 1 MB route to ArrayPool<byte>.Shared without occupying the large buffer pool.
        byte[] smallBuf = BigArrayPool<byte>.Shared.Rent(512 * 1024);
        Assert.True(smallBuf.Length >= 512 * 1024);
        BigArrayPool<byte>.Shared.Return(smallBuf);
        Assert.Equal(0, BigArrayPool<byte>.RetainedLargeBufferCount);
        Assert.Equal(0L, BigArrayPool<byte>.RetainedLargeBufferBytes);

        // 2) Buffers > 1 MB are reused immediately between Gen2 GCs.
        byte[] reusedA = BigArrayPool<byte>.Shared.Rent(4 * 1024 * 1024);
        BigArrayPool<byte>.Shared.Return(reusedA);
        Assert.Equal(1, BigArrayPool<byte>.RetainedLargeBufferCount);
        byte[] reusedB = BigArrayPool<byte>.Shared.Rent(4 * 1024 * 1024);
        Assert.Same(reusedA, reusedB);
        BigArrayPool<byte>.Shared.Return(reusedB);

        // 3) Renting & returning 64 + 32 + 16 + 8 = 120 MB MUST remain capped <= 32 MB immediately
        // and release completely upon Gen2 GC (never permanently pinning 120 MB LOH!).
        BigArrayPool<byte>.TrimLargeBuffers();
        ForceFullCompactingGc();
        long baselineHeap = GC.GetTotalMemory(forceFullCollection: true);

        RentAndReturnLargeBuffersSequence();

        Assert.True(BigArrayPool<byte>.RetainedLargeBufferBytes <= BigArrayPool<byte>.LargeBufferMaxRetainedBytes,
            $"Expected retained large buffers <= {BigArrayPool<byte>.LargeBufferMaxRetainedBytes} B, got {BigArrayPool<byte>.RetainedLargeBufferBytes} B.");
        Assert.True(BigArrayPool<byte>.RetainedLargeBufferCount <= BigArrayPool<byte>.LargeBufferMaxRetainedCount);

        ForceFullCompactingGc();
        long afterGcHeap = GC.GetTotalMemory(forceFullCollection: true);

        Assert.Equal(0L, BigArrayPool<byte>.RetainedLargeBufferBytes);
        Assert.Equal(0, BigArrayPool<byte>.RetainedLargeBufferCount);
        long residualDelta = afterGcHeap - baselineHeap;
        Assert.True(residualDelta < 16L * 1024 * 1024,
            $"Expected BigArrayPool to release all 120 MB after Gen2 GC; residual heap growth was {residualDelta / (1024.0 * 1024.0):F1} MB.");
    }

    // -------------------------------------------------------------------------
    // 5. SerializedFile Lazy Init Capacity & ClearMaterializedObjects
    // -------------------------------------------------------------------------

    [Fact]
    public void SerializedFile_LazyAndEphemeralLoading_InitializesMinimalObjectsCapacityWhileEagerPreallocates()
    {
        const int declaredObjectCount = 8_000;
        byte[] rawSerializedFile = BuildMinimalSerializedFileFormat22(declaredObjectCount);

        // 1) LazyLoading = true -> zero initial capacity on Objects & ObjectsDic.
        using (var lazyManager = new AssetsManager { LazyLoading = true })
        using (var ms = new MemoryStream(rawSerializedFile, writable: false))
        using (var reader = new FileReader("lazy_scene.assets", ms))
        {
            var sf = new SerializedFile(reader, lazyManager);
            Assert.Equal(declaredObjectCount, sf.m_Objects.Count);
            Assert.Equal(declaredObjectCount, sf.ObjectInfoDic.Count);
            Assert.Empty(sf.Objects);
            Assert.Equal(0, sf.Objects.Capacity);
            Assert.Empty(sf.ObjectsDic);

            // Adding an object on demand works cleanly and ClearMaterializedObjects trims capacity back to 0.
            var dummyObj = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            dummyObj.m_PathID = 1L;
            dummyObj.assetsFile = sf;
            sf.AddObject(dummyObj);
            Assert.Single(sf.Objects);
            Assert.True(sf.TryGetObject(1L, out var fetched));
            Assert.Same(dummyObj, fetched);

            int cleared = sf.ClearMaterializedObjects();
            Assert.Equal(1, cleared);
            Assert.Empty(sf.Objects);
            Assert.Equal(0, sf.Objects.Capacity);
            Assert.Empty(sf.ObjectsDic);
        }

        // 2) Ephemeral loading (AutoLoadExternalDependencies = false) -> zero initial capacity.
        using (var ephemeralManager = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false })
        using (var ms = new MemoryStream(rawSerializedFile, writable: false))
        using (var reader = new FileReader("ephemeral_scene.assets", ms))
        {
            var sf = new SerializedFile(reader, ephemeralManager);
            Assert.Equal(declaredObjectCount, sf.m_Objects.Count);
            Assert.Equal(0, sf.Objects.Capacity);
        }

        // 3) Null AssetsManager -> zero initial capacity.
        using (var ms = new MemoryStream(rawSerializedFile, writable: false))
        using (var reader = new FileReader("detached_scene.assets", ms))
        {
            var sf = new SerializedFile(reader, null!);
            Assert.Equal(declaredObjectCount, sf.m_Objects.Count);
            Assert.Equal(0, sf.Objects.Capacity);
        }

        // 4) Non-lazy eager AssetsManager -> unchanged pre-allocated capacity.
        using (var eagerManager = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = true })
        using (var ms = new MemoryStream(rawSerializedFile, writable: false))
        using (var reader = new FileReader("eager_scene.assets", ms))
        {
            var sf = new SerializedFile(reader, eagerManager);
            Assert.Equal(declaredObjectCount, sf.m_Objects.Count);
            Assert.True(sf.Objects.Capacity >= declaredObjectCount);
        }
    }

    // -------------------------------------------------------------------------
    // 6. SceneHierarchy Hydrated Lazy Scene LRU Cap (Max 3 + Protected + Re-Expand)
    // -------------------------------------------------------------------------

    [Fact]
    public void HydratedLazySceneLru_CapsAtThreeDehydratesOldestUnprotectedAndPreservesSharedOrProtectedFiles()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var lru = new HydratedLazySceneLru(maxHydratedScenes: 3);

        SerializedFile MakeHydratedSf(string fileName, long pathIdBase)
        {
            var raw = BuildMinimalSerializedFileFormat22(2);
            var realSf = new SerializedFile(new FileReader(fileName, new MemoryStream(raw)), manager);
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.m_PathID = pathIdBase;
            go.assetsFile = realSf;
            realSf.AddObject(go);
            manager.ProjectIndex.Arena.AddRecord(fileName, fileName, pathIdBase, $"Root_{fileName}", ClassIDType.GameObject, realObject: go);
            return realSf;
        }

        GameObjectNode MakeExpandedSceneRoot(string name, string sfName)
        {
            var root = new GameObjectNode
            {
                Name = name,
                IsLazySceneRoot = true,
                IsSceneLoaded = true,
                IsExpanded = true,
                LazyScene = new LazySceneDescriptor
                {
                    Name = name,
                    SerializedFileName = sfName,
                    GameObjectCount = 10,
                    RendererCount = 4
                }
            };
            root.EnableDynamicChildren();
            root.ReplaceChildren([new GameObjectNode { Name = $"ChildOf_{name}" }]);
            return root;
        }

        var sf1 = MakeHydratedSf("level0", 101);
        var sf2 = MakeHydratedSf("level1", 201);
        var sf3 = MakeHydratedSf("level2", 301);
        var sf4 = MakeHydratedSf("level3", 401);
        var sfShared = MakeHydratedSf("sharedassets0.assets", 901);

        var s1 = MakeExpandedSceneRoot("Scene1", "level0");
        var s2 = MakeExpandedSceneRoot("Scene2", "level1");
        var s3 = MakeExpandedSceneRoot("Scene3", "level2");
        var s4 = MakeExpandedSceneRoot("Scene4", "level3");

        lru.RecordHydrated(s1, [sf1]);
        lru.RecordHydrated(s2, [sf2, sfShared]);
        lru.RecordHydrated(s3, [sf3, sfShared]);
        Assert.Equal(3, lru.Count);

        // Protect s1 (simulating active 3D preview), touch s2 so s3 is oldest non-protected.
        lru.Touch(s2);
        lru.RecordHydrated(s4, [sf4]);
        Assert.Equal(4, lru.Count);

        var evicted = lru.EvictExcess(
            isSceneProtected: node => ReferenceEquals(node, s1) || ReferenceEquals(node, s4),
            out var filesHeldByKept);

        Assert.Single(evicted);
        Assert.Same(s3, evicted[0].SceneRoot);
        Assert.Equal(3, lru.Count);
        Assert.Contains(sfShared, filesHeldByKept);

        int trimmedCount = HydratedLazySceneLru.DehydrateEvictedScenes(
            evicted,
            manager,
            filesHeldByKept);

        // sf3 was trimmed, while sfShared (still referenced by kept s2) was NOT trimmed!
        Assert.Equal(1, trimmedCount);
        Assert.Empty(sf3.Objects);
        Assert.Equal(0, sf3.Objects.Capacity);
        Assert.Single(sfShared.Objects);
        Assert.Single(sf1.Objects);
        Assert.Single(sf2.Objects);
        Assert.Single(sf4.Objects);

        // s3 was cleanly dehydrated back to its lazy placeholder node so clicking it re-expands cleanly.
        Assert.False(s3.IsSceneLoaded);
        Assert.False(s3.IsExpanded);
        Assert.Single(s3.Children);
        Assert.True(s3.Children[0].IsPlaceholder);
        Assert.Equal(SceneHierarchyBuilderService.LazyExpandPlaceholderText, s3.Children[0].Name);

        // Arena real-object reference for sf3 was cleared while keeping the index entry intact.
        Assert.True(manager.ProjectIndex.Arena.TryGetIndexByFileNameAndPathId("level2", 301, out int idx3));
        Assert.Null(manager.ProjectIndex.Arena.GetRealObject(idx3));

        // Re-expanding s3 works cleanly and evicts the next oldest unprotected scene (s2).
        var rehydratedGo = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        rehydratedGo.m_PathID = 301;
        rehydratedGo.assetsFile = sf3;
        sf3.AddObject(rehydratedGo);
        s3.ReplaceChildren([new GameObjectNode { Name = "RehydratedChild", GameObject = rehydratedGo }]);
        s3.IsSceneLoaded = true;
        s3.IsExpanded = true;
        lru.RecordHydrated(s3, [sf3, sfShared]);

        var evictedRound2 = lru.EvictExcess(
            isSceneProtected: node => ReferenceEquals(node, s1) || ReferenceEquals(node, s3),
            out var keptRound2);
        Assert.Single(evictedRound2);
        Assert.Same(s2, evictedRound2[0].SceneRoot);
        HydratedLazySceneLru.DehydrateEvictedScenes(evictedRound2, manager, keptRound2);
        Assert.Empty(sf2.Objects);
        Assert.Single(sf3.Objects);
        Assert.Single(sfShared.Objects); // Still held by s3!
    }

    // -------------------------------------------------------------------------
    // 7. SQLiteProjectIndexCache Tuned Ceiling (-8192 KiB, Max 4 Idle) + < 5 ms Warm Reads
    // -------------------------------------------------------------------------

    [Fact]
    public void SQLiteProjectIndexCache_TunedMemoryCeiling_Applies8MbCacheSizeMax4IdleAndStaysUnder5MsWarmRead()
    {
        Assert.Equal(4, SQLiteProjectIndexCache.MaxIdleReadConnectionsPerDatabase);

        string tempRoot = Path.Combine(Path.GetTempPath(), $"as_mem_sqlite_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string projectDir = Path.Combine(tempRoot, "Project");
        string cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);

        try
        {
            string sourcePath = Path.Combine(projectDir, "scene.assets");
            File.WriteAllBytes(sourcePath, new byte[256]);
            var scan = ProjectScanner.ScanFolder(projectDir);

            using var cache = new SQLiteProjectIndexCache(cacheDir);
            string sig = cache.GetFolderSignature(scan);
            cache.EnsureInitialized(projectDir);

            // Verify tuned PRAGMA cache_size (-8192 KiB = 8 MB) on both write and pooled read connections.
            using (var writeConn = cache.CreateConnection(projectDir))
            {
                Assert.Equal(-8192L, ReadPragmaInt64(writeConn, "cache_size"));
            }

            string dbPath = cache.GetDbPath(projectDir);
            using (var readLease = cache.RentReadConnection(dbPath))
            {
                Assert.Equal(-8192L, ReadPragmaInt64(readLease.Connection, "cache_size"));
            }

            // Verify idle connection cap is strictly enforced at 4.
            var leases = new List<SQLiteProjectIndexCache.PooledReadConnectionLease>();
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    leases.Add(cache.RentReadConnection(dbPath));
                }
            }
            finally
            {
                foreach (var lease in leases)
                {
                    lease.Dispose();
                }
            }
            Assert.Equal(4, cache.GetIdleReadConnectionCount(dbPath));

            // Populate semantic relations and measure warm read speed (< 5 ms).
            var handles = new List<AssetHandle>();
            var relations = new SemanticAssetRelations();
            relations.SourceFiles.Add(new SemanticSourceFileEntry("scene.assets", sourcePath, "2022.3.10f1", 64 * 4));
            for (int i = 0; i < 64; i++)
            {
                long meshPath = 1000 + i;
                long matPath = 2000 + i;
                long texPath = 3000 + i;
                long rendPath = 4000 + i;
                var hMesh = CreateHandle("scene.assets", sourcePath, meshPath, $"Mesh_{i}", ClassIDType.Mesh);
                var hMat = CreateHandle("scene.assets", sourcePath, matPath, $"Mat_{i}", ClassIDType.Material);
                var hTex = CreateHandle("scene.assets", sourcePath, texPath, $"Tex_{i}", ClassIDType.Texture2D);
                var hRend = CreateHandle("scene.assets", sourcePath, rendPath, $"Rend_{i}", ClassIDType.MeshRenderer);
                handles.Add(hMesh);
                handles.Add(hMat);
                handles.Add(hTex);
                handles.Add(hRend);
                relations.MeshMaterials.Add(new SemanticMeshMaterialRelation(
                    hMesh.UniqueID,
                    hMat.UniqueID,
                    hRend.UniqueID,
                    "MeshRenderer",
                    subMeshIndex: 0,
                    materialSlotIndex: 0,
                    materialScore: 100));
                relations.MaterialTextures.Add(new SemanticMaterialTextureRelation(
                    hMat.UniqueID,
                    string.Empty,
                    "_BaseMap",
                    0,
                    hTex.UniqueID,
                    0,
                    texPath,
                    isResolved: true,
                    isMainTexture: true));
            }

            Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "2022.3.10f1", handles, preserveSemanticRelations: false));
            Assert.True(cache.SaveSemanticRelations(projectDir, sig, relations, replaceExisting: true));

            string probeMeshId = handles[0].UniqueID;
            string probeMatId = handles[1].UniqueID;
            string probeTexId = handles[2].UniqueID;

            // Warm up read pool once, then measure 20 consecutive warm queries.
            Assert.Equal([probeMatId], cache.LoadMeshMaterialAssetIds(projectDir, sig, probeMeshId));
            Assert.Equal([probeTexId], cache.LoadMaterialTextureAssetIds(projectDir, sig, probeMatId));

            var sw = Stopwatch.StartNew();
            const int iterations = 20;
            for (int i = 0; i < iterations; i++)
            {
                Assert.Equal([probeMatId], cache.LoadMeshMaterialAssetIds(projectDir, sig, probeMeshId));
                Assert.Equal([probeTexId], cache.LoadMaterialTextureAssetIds(projectDir, sig, probeMatId));
            }
            sw.Stop();

            double avgPairMs = sw.Elapsed.TotalMilliseconds / iterations;
            Assert.True(avgPairMs < 5.0, $"Expected warm SQLite semantic query pair < 5 ms, measured {avgPairMs:F3} ms.");
            Assert.True(cache.ReadPoolHits >= iterations * 2);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // 8. Serialized Scene-Switch Teardown Gate: Zero 2x Scene Overlap + Obsolete Cancel + LOH Compaction
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Scene3DShaderTransitionGate_SerializesTeardownBeforeNextAllocation_PreventsOverlapAndCancelsObsolete()
    {
        int lohCompactionRequests = 0;
        var gate = new Scene3DShaderTransitionGate(() => Interlocked.Increment(ref lohCompactionRequests));

        int activeScenes = 0;
        int maxObservedActiveScenes = 0;
        int sceneACreated = 0;
        int sceneADisposed = 0;
        int sceneBCreated = 0;
        int sceneCCreated = 0;
        int sceneCDisposed = 0;
        var events = new List<string>();
        var eventsLock = new object();

        void Record(string ev)
        {
            lock (eventsLock)
            {
                events.Add(ev);
            }
        }

        void TrackAlloc()
        {
            int cur = Interlocked.Increment(ref activeScenes);
            int prevMax;
            while (cur > (prevMax = Volatile.Read(ref maxObservedActiveScenes)))
            {
                if (Interlocked.CompareExchange(ref maxObservedActiveScenes, cur, prevMax) == prevMax)
                {
                    break;
                }
            }
        }

        void TrackDispose()
        {
            Interlocked.Decrement(ref activeScenes);
        }

        // Scene A starts immediately (no prior teardown).
        using var ctsA = new CancellationTokenSource();
        await gate.ScheduleAfterTeardownAsync(
            gate.CurrentTeardownTask,
            ctsA.Token,
            () =>
            {
                TrackAlloc();
                Interlocked.Increment(ref sceneACreated);
                Record("alloc:A");
            });
        Assert.Equal(1, Volatile.Read(ref sceneACreated));
        Assert.Equal(1, Volatile.Read(ref activeScenes));

        // Begin tearing down Scene A with a controlled async completion gate.
        var releaseTeardownA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var teardownA = gate.EnqueueTeardown(
            clearPending: () => Record("clear:A"),
            disposeResources: () => Record("dispose:A"),
            awaitCompletion: async () =>
            {
                await releaseTeardownA.Task.ConfigureAwait(false);
                TrackDispose();
                Interlocked.Increment(ref sceneADisposed);
                Record("done:A");
            },
            requestLohCompaction: true);

        // Switch to Scene B while Scene A is still disposing, then immediately supersede with Scene C!
        using var ctsB = new CancellationTokenSource();
        var waitB = gate.ScheduleAfterTeardownAsync(
            teardownA,
            ctsB.Token,
            () =>
            {
                TrackAlloc();
                Interlocked.Increment(ref sceneBCreated);
                Record("alloc:B");
            });

        ctsB.Cancel();

        using var ctsC = new CancellationTokenSource();
        var waitC = gate.ScheduleAfterTeardownAsync(
            teardownA,
            ctsC.Token,
            () =>
            {
                TrackAlloc();
                Interlocked.Increment(ref sceneCCreated);
                Record("alloc:C");
            });

        // Before Scene A finishes disposing, NEITHER B nor C may allocate.
        Assert.Equal(0, Volatile.Read(ref sceneBCreated));
        Assert.Equal(0, Volatile.Read(ref sceneCCreated));

        releaseTeardownA.TrySetResult();
        await Task.WhenAll(teardownA, waitB, waitC).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref sceneADisposed));
        Assert.Equal(0, Volatile.Read(ref sceneBCreated)); // Canceled obsolete transition never allocated!
        Assert.Equal(1, Volatile.Read(ref sceneCCreated));
        Assert.Equal(1, Volatile.Read(ref maxObservedActiveScenes)); // Strictly zero 2x overlap!
        Assert.Equal(1, Volatile.Read(ref lohCompactionRequests));

        // Verify strict ordering: done:A precedes alloc:C.
        lock (eventsLock)
        {
            int doneAIdx = events.IndexOf("done:A");
            int allocCIdx = events.IndexOf("alloc:C");
            Assert.True(doneAIdx >= 0 && allocCIdx > doneAIdx, $"Expected done:A before alloc:C; sequence was [{string.Join(", ", events)}].");
        }

        // Tear down Scene C and run 8 more rapid sequential switches verifying zero overlap across all switches.
        var teardownC = gate.EnqueueTeardown(
            clearPending: null,
            disposeResources: () =>
            {
                TrackDispose();
                Interlocked.Increment(ref sceneCDisposed);
            },
            awaitCompletion: null,
            requestLohCompaction: true);
        await teardownC.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref sceneCDisposed));
        Assert.Equal(0, Volatile.Read(ref activeScenes));

        for (int s = 0; s < 8; s++)
        {
            using var cts = new CancellationTokenSource();
            await gate.ScheduleAfterTeardownAsync(gate.CurrentTeardownTask, cts.Token, TrackAlloc).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref activeScenes));
            var td = gate.EnqueueTeardown(null, TrackDispose, null, requestLohCompaction: true);
            await td.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, Volatile.Read(ref activeScenes));
        }

        Assert.Equal(1, Volatile.Read(ref maxObservedActiveScenes));
        Assert.Equal(10, Volatile.Read(ref lohCompactionRequests));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ShaderPreviewReader Reader, WeakReference<Shader> WeakShader, WeakReference<SerializedFile> WeakFile, long OriginalBlobBytes)
        CreateDetachedReaderAndWeakRefs()
    {
        byte[] vsCode = BuildSyntheticDxbc(tag: 0xAABBCC01u, payloadBytes: 256);
        byte[] psCode = BuildSyntheticDxbc(tag: 0xAABBCC02u, payloadBytes: 256);

        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = "detached_shader_test.assets";
        sf.originalPath = @"C:\synthetic\detached_shader_test.assets";
        sf.fullName = sf.originalPath;

        var shader = BuildSyntheticMultiSegmentPlayerShader(
            vsVariants: [([], vsCode, 0)],
            psVariants: [([], psCode, 1)],
            nonD3d11PaddingBytes: 256 * 1024);
        shader.assetsFile = sf;
        shader.m_PathID = 5001L;

        long originalBlobBytes = shader.compressedBlob!.LongLength;
        var reader = ShaderPreviewReader.Read(shader);
        return (reader, new WeakReference<Shader>(shader), new WeakReference<SerializedFile>(sf), originalBlobBytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RentAndReturnLargeBuffersSequence()
    {
        var b64 = BigArrayPool<byte>.Shared.Rent(64 * 1024 * 1024);
        var b32 = BigArrayPool<byte>.Shared.Rent(32 * 1024 * 1024);
        var b16 = BigArrayPool<byte>.Shared.Rent(16 * 1024 * 1024);
        var b8 = BigArrayPool<byte>.Shared.Rent(8 * 1024 * 1024);
        b64[0] = 1;
        b32[0] = 2;
        b16[0] = 3;
        b8[0] = 4;
        BigArrayPool<byte>.Shared.Return(b64);
        BigArrayPool<byte>.Shared.Return(b32);
        BigArrayPool<byte>.Shared.Return(b16);
        BigArrayPool<byte>.Shared.Return(b8);
    }

    private static void ForceFullCompactingGc()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static SerializedShaderPreview CreateSizedSerializedReader(int approxCompressedBlobBytes, int seed)
    {
        // Build incompressible DXBC chunk payload so compressed D3D11 blob reaches target size.
        var dxbcVs = BuildSyntheticDxbc(tag: (uint)(0x1000 + seed), payloadBytes: approxCompressedBlobBytes / 2, randomPayloadSeed: seed * 31 + 7);
        var dxbcPs = BuildSyntheticDxbc(tag: (uint)(0x2000 + seed), payloadBytes: approxCompressedBlobBytes / 2, randomPayloadSeed: seed * 37 + 13);
        var shader = BuildSyntheticMultiSegmentPlayerShader(
            vsVariants: [([], dxbcVs, 0)],
            psVariants: [([], dxbcPs, 1)],
            nonD3d11PaddingBytes: 0);
        return Assert.IsType<SerializedShaderPreview>(ShaderPreviewReader.Read(shader));
    }

    private static byte[] BuildSyntheticDxbc(uint tag, int payloadBytes, int? randomPayloadSeed = null)
    {
        int alignedPayload = (Math.Max(16, payloadBytes) + 3) & ~3;
        int headerAndTableSize = 32 + 4; // 32B DXBC header + 1 chunk offset
        int chunkTotalSize = 8 + alignedPayload; // 4B FourCC + 4B size + payload
        int totalSize = headerAndTableSize + chunkTotalSize;

        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("DXBC"u8);
        bw.Write(tag);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u); // 16-byte hash slot
        bw.Write(1u); // version
        bw.Write((uint)totalSize);
        bw.Write(1u); // chunk count
        bw.Write((uint)headerAndTableSize); // chunk 0 offset
        bw.Write("SHDR"u8);
        bw.Write((uint)alignedPayload);

        var body = new byte[alignedPayload];
        if (randomPayloadSeed.HasValue)
        {
            new Random(randomPayloadSeed.Value).NextBytes(body);
        }
        else
        {
            for (int i = 0; i < body.Length; i++)
            {
                body[i] = (byte)((tag + (uint)i) & 0xFF);
            }
        }
        bw.Write(body);
        return ms.ToArray();
    }

    private static Shader BuildSyntheticMultiSegmentPlayerShader(
        (string[] Keywords, byte[] Bytecode, int SegmentIndex)[] vsVariants,
        (string[] Keywords, byte[] Bytecode, int SegmentIndex)[] psVariants,
        int nonD3d11PaddingBytes)
    {
        var keywordToIndex = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var keywordList = new List<string>();
        ushort IndexOfKeyword(string kw)
        {
            if (!keywordToIndex.TryGetValue(kw, out ushort idx))
            {
                idx = (ushort)keywordList.Count;
                keywordToIndex.Add(kw, idx);
                keywordList.Add(kw);
            }
            return idx;
        }

        var entries = new List<(int Segment, byte[] Payload)>();

        static byte[] BuildPlayerProgramEntry(ShaderGpuProgramType gpuType, byte[] dxbc)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write((int)gpuType);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0); // m_KeywordsSize
            var programCode = new byte[6 + dxbc.Length];
            programCode[0] = 1;
            dxbc.CopyTo(programCode.AsSpan(6));
            bw.Write(programCode.Length);
            bw.Write(programCode);
            while ((ms.Position & 3) != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        static byte[] BuildPlayerParameterEntry(string cbName, int cbSize, int slot)
        {
            static void WriteAlignedString(BinaryWriter writer, string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                writer.Write(bytes.Length);
                writer.Write(bytes);
                int pad = (4 - (bytes.Length % 4)) % 4;
                for (int p = 0; p < pad; p++) writer.Write((byte)0);
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(SerializedShaderPreview.PlayerParamFormat2020);
            bw.Write(1); // 1 constant buffer layout
            WriteAlignedString(bw, cbName);
            bw.Write(cbSize);
            bw.Write(1); // 1 vector parameter
            WriteAlignedString(bw, "_BaseColor");
            bw.Write(0); // float
            bw.Write(1); // rows
            bw.Write(4); // cols
            bw.Write(0); // isMatrix
            bw.Write(0); // arraySize
            bw.Write(0); // offset
            bw.Write(0); // structCount
            bw.Write(1); // resourceCount
            WriteAlignedString(bw, cbName);
            bw.Write(1); // kind = constant buffer binding
            bw.Write(slot);
            bw.Write(0); // extra
            return ms.ToArray();
        }

        int maxSegment = 0;
        var vsPlayerSubs = new List<SerializedPlayerSubProgram>(vsVariants.Length);
        var vsParamIndices = new List<uint>(vsVariants.Length);
        foreach (var (keywords, bytecode, segment) in vsVariants)
        {
            maxSegment = Math.Max(maxSegment, segment);
            uint blobIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerProgramEntry(ShaderGpuProgramType.DX11VertexSM50, bytecode)));
            uint paramIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerParameterEntry("UnityPerDraw", 64, 0)));

            var sub = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
            sub.m_BlobIndex = blobIdx;
            sub.m_KeywordIndices = keywords.Select(IndexOfKeyword).ToArray();
            sub.m_GpuProgramType = ShaderGpuProgramType.DX11VertexSM50;
            vsPlayerSubs.Add(sub);
            vsParamIndices.Add(paramIdx);
        }

        var psPlayerSubs = new List<SerializedPlayerSubProgram>(psVariants.Length);
        var psParamIndices = new List<uint>(psVariants.Length);
        foreach (var (keywords, bytecode, segment) in psVariants)
        {
            maxSegment = Math.Max(maxSegment, segment);
            uint blobIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerProgramEntry(ShaderGpuProgramType.DX11PixelSM50, bytecode)));
            uint paramIdx = (uint)entries.Count;
            entries.Add((segment, BuildPlayerParameterEntry("UnityPerMaterial", 64, 1)));

            var sub = (SerializedPlayerSubProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPlayerSubProgram));
            sub.m_BlobIndex = blobIdx;
            sub.m_KeywordIndices = keywords.Select(IndexOfKeyword).ToArray();
            sub.m_GpuProgramType = ShaderGpuProgramType.DX11PixelSM50;
            psPlayerSubs.Add(sub);
            psParamIndices.Add(paramIdx);
        }

        int segmentCount = maxSegment + 1;
        var segmentStreams = new MemoryStream[segmentCount];
        for (int s = 0; s < segmentCount; s++)
        {
            segmentStreams[s] = new MemoryStream();
        }

        int tableHeaderBytes = 4 + entries.Count * 12;
        segmentStreams[0].Write(new byte[tableHeaderBytes]); // reserve header space in segment 0

        var entryOffsets = new int[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var (seg, payload) = entries[i];
            var segStream = segmentStreams[seg];
            while ((segStream.Position & 3) != 0) segStream.WriteByte(0);
            entryOffsets[i] = (int)segStream.Position;
            segStream.Write(payload);
        }

        // Write entry table at start of segment 0.
        segmentStreams[0].Position = 0;
        using (var tableWriter = new BinaryWriter(segmentStreams[0], Encoding.UTF8, leaveOpen: true))
        {
            tableWriter.Write(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                tableWriter.Write(entryOffsets[i]);
                tableWriter.Write(entries[i].Payload.Length);
                tableWriter.Write(entries[i].Segment);
            }
        }

        var d3d11Offsets = new uint[segmentCount];
        var d3d11CompressedLengths = new uint[segmentCount];
        var d3d11DecompressedLengths = new uint[segmentCount];

        using var blobStream = new MemoryStream();
        if (nonD3d11PaddingBytes > 0)
        {
            var padding = new byte[nonD3d11PaddingBytes];
            new Random(777).NextBytes(padding);
            blobStream.Write(padding);
        }

        for (int s = 0; s < segmentCount; s++)
        {
            byte[] rawSeg = segmentStreams[s].ToArray();
            segmentStreams[s].Dispose();
            if (rawSeg.Length == 0)
            {
                rawSeg = new byte[4];
            }
            var compBuf = new byte[LZ4Codec.MaximumOutputSize(rawSeg.Length)];
            int compLen = LZ4Codec.Encode(rawSeg, 0, rawSeg.Length, compBuf, 0, compBuf.Length);
            d3d11Offsets[s] = (uint)blobStream.Position;
            d3d11CompressedLengths[s] = (uint)compLen;
            d3d11DecompressedLengths[s] = (uint)rawSeg.Length;
            blobStream.Write(compBuf, 0, compLen);
        }

        var commonParams = (SerializedProgramParameters)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgramParameters));
        commonParams.m_ConstantBuffers = [];
        commonParams.m_ConstantBufferBindings = [];
        commonParams.m_VectorParams = [];
        commonParams.m_MatrixParams = [];
        commonParams.m_TextureParams = [];
        commonParams.m_BufferParams = [];
        commonParams.m_UAVParams = [];
        commonParams.m_Samplers = [];
        commonParams.m_SpecializationConstantParams = [];

        SerializedProgram MakePlayerProgram(SerializedPlayerSubProgram[] subs, uint[] paramIndices)
        {
            var prog = (SerializedProgram)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProgram));
            prog.m_SubPrograms = [];
            prog.m_PlayerSubPrograms = subs.Length == 0 ? [] : [subs];
            prog.m_ParameterBlobIndices = paramIndices.Length == 0 ? [] : [paramIndices];
            prog.m_CommonParameters = subs.Length == 0 ? null : commonParams;
            return prog;
        }

        static SerializedShaderFloatValue FloatVal(float val, string name = "")
        {
            var fv = (SerializedShaderFloatValue)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderFloatValue));
            fv.val = val;
            fv.name = name;
            return fv;
        }

        static SerializedStencilOp StencilOp()
        {
            var op = (SerializedStencilOp)RuntimeHelpers.GetUninitializedObject(typeof(SerializedStencilOp));
            op.pass = FloatVal(0f);
            op.fail = FloatVal(0f);
            op.zFail = FloatVal(0f);
            op.comp = FloatVal(8f);
            return op;
        }

        var rtBlend0 = (SerializedShaderRTBlendState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderRTBlendState));
        rtBlend0.srcBlend = FloatVal(1f);
        rtBlend0.destBlend = FloatVal(0f);
        rtBlend0.srcBlendAlpha = FloatVal(1f);
        rtBlend0.destBlendAlpha = FloatVal(0f);
        rtBlend0.blendOp = FloatVal(0f);
        rtBlend0.blendOpAlpha = FloatVal(0f);
        rtBlend0.colMask = FloatVal(15f);

        var passState = (SerializedShaderState)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShaderState));
        passState.m_Name = "ForwardLit";
        passState.rtBlend = [rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0, rtBlend0];
        passState.rtSeparateBlend = false;
        passState.zClip = FloatVal(1f);
        passState.zTest = FloatVal(4f);
        passState.zWrite = FloatVal(1f, "_ZWrite");
        passState.culling = FloatVal(2f, "_Cull");
        passState.offsetFactor = FloatVal(0f);
        passState.offsetUnits = FloatVal(0f);
        passState.alphaToMask = FloatVal(0f);
        passState.stencilOp = StencilOp();
        passState.stencilOpFront = StencilOp();
        passState.stencilOpBack = StencilOp();
        passState.stencilReadMask = FloatVal(255f);
        passState.stencilWriteMask = FloatVal(255f);
        passState.stencilRef = FloatVal(0f);
        passState.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        passState.m_Tags.tags = [new KeyValuePair<string, string>("LightMode", "UniversalForward")];

        var emptyProg = MakePlayerProgram([], []);
        var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
        pass.m_Type = PassType.Normal;
        pass.m_State = passState;
        pass.m_Tags = passState.m_Tags;
        pass.m_NameIndices = [];
        pass.progVertex = MakePlayerProgram(vsPlayerSubs.ToArray(), vsParamIndices.ToArray());
        pass.progFragment = MakePlayerProgram(psPlayerSubs.ToArray(), psParamIndices.ToArray());
        pass.progGeometry = emptyProg;
        pass.progHull = emptyProg;
        pass.progDomain = emptyProg;

        var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
        subShader.m_Tags = (SerializedTagMap)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTagMap));
        subShader.m_Tags.tags = [];
        subShader.m_Passes = [pass];

        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = [];

        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Synthetic/MultiSegmentPlayerShader";
        form.m_FallbackName = "";
        form.m_PropInfo = propInfo;
        form.m_Dependencies = [];
        form.m_KeywordNames = keywordList.ToArray();
        form.m_SubShaders = [subShader];

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.version = [2022, 3, 20, 1];
        shader.m_Name = form.m_Name;
        shader.m_ParsedForm = form;
        if (nonD3d11PaddingBytes > 0)
        {
            shader.platforms = [ShaderCompilerPlatform.Vulkan, ShaderCompilerPlatform.D3D11];
            shader.offsets = [[0u], d3d11Offsets];
            shader.compressedLengths = [[(uint)nonD3d11PaddingBytes], d3d11CompressedLengths];
            shader.decompressedLengths = [[(uint)nonD3d11PaddingBytes], d3d11DecompressedLengths];
        }
        else
        {
            shader.platforms = [ShaderCompilerPlatform.D3D11];
            shader.offsets = [d3d11Offsets];
            shader.compressedLengths = [d3d11CompressedLengths];
            shader.decompressedLengths = [d3d11DecompressedLengths];
        }
        shader.compressedBlob = blobStream.ToArray();
        return shader;
    }

    private static byte[] BuildMinimalSerializedFileFormat22(int objectCount)
    {
        // Construct a valid Unity format 22 (LargeFilesSupport) little-endian SerializedFile with 1 type and N objects.
        using var metadataMs = new MemoryStream();
        using (var mw = new BinaryWriter(metadataMs, Encoding.UTF8, leaveOpen: true))
        {
            mw.Write(Encoding.ASCII.GetBytes("2022.3.10f1\0"));
            mw.Write((int)BuildTarget.StandaloneWindows64);
            mw.Write(false); // m_EnableTypeTree

            // 1 SerializedType (GameObject = classID 1)
            mw.Write(1); // typeCount
            mw.Write(1); // classID = GameObject
            mw.Write(false); // m_IsStrippedType
            mw.Write((short)-1); // m_ScriptTypeIndex
            mw.Write(new byte[16]); // m_OldTypeHash

            // Objects table
            mw.Write(objectCount);
            for (int i = 0; i < objectCount; i++)
            {
                while ((metadataMs.Position & 3) != 0) mw.Write((byte)0);
                mw.Write((long)(i + 1)); // m_PathID
                mw.Write((long)(i * 4)); // byteStart relative to m_DataOffset
                mw.Write((uint)4); // byteSize
                mw.Write(0); // typeID index
            }

            mw.Write(0); // scriptCount
            mw.Write(0); // externalsCount
            mw.Write(0); // refTypesCount
            mw.Write((byte)0); // userInformation ""
        }

        byte[] metadata = metadataMs.ToArray();
        long headerSize = 48; // 20B legacy header + 28B large-file header
        long dataOffset = headerSize + metadata.Length;
        long dataLength = (long)objectCount * 4;
        long fileSize = dataOffset + dataLength;

        using var fileMs = new MemoryStream((int)fileSize);
        using (var bw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            // Format 22 header fields are big-endian for the first 16 bytes + endianess byte + 3 reserved + large fields (also big-endian!).
            static void WriteBE32(BinaryWriter w, uint v)
            {
                Span<byte> buf = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf, v);
                w.Write(buf);
            }
            static void WriteBE64(BinaryWriter w, long v)
            {
                Span<byte> buf = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(buf, v);
                w.Write(buf);
            }

            WriteBE32(bw, 0); // legacy m_MetadataSize
            WriteBE32(bw, 0); // legacy m_FileSize
            WriteBE32(bw, 22); // format version 22 (LargeFilesSupport)
            WriteBE32(bw, 0); // legacy m_DataOffset
            bw.Write((byte)0); // m_Endianess = LittleEndian
            bw.Write(new byte[3]); // reserved
            WriteBE32(bw, (uint)metadata.Length);
            WriteBE64(bw, fileSize);
            WriteBE64(bw, dataOffset);
            WriteBE64(bw, 0L); // unknown
            bw.Write(metadata);
            bw.Write(new byte[dataLength]);
        }

        return fileMs.ToArray();
    }

    private static AssetHandle CreateHandle(string sfName, string origPath, long pathId, string name, ClassIDType type) =>
        new()
        {
            SerializedFileName = sfName,
            OriginalPath = origPath,
            PathID = pathId,
            Name = name,
            Type = type,
            UniqueID = AssetHandle.BuildUniqueID(sfName, origPath, pathId),
            ByteStart = 0,
            ByteSize = 64
        };

    private static long ReadPragmaInt64(SqliteConnection conn, string pragmaName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA {pragmaName};";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class GalleryAndThumbnailOptimizationTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    private static readonly FieldInfo SpriteCacheLockField =
        typeof(SpriteHelper).GetField("_cacheLock", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("SpriteHelper._cacheLock not found.");

    private static readonly FieldInfo SpriteThumbCacheByKeyField =
        typeof(SpriteHelper).GetField("_thumbCacheByKey", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("SpriteHelper._thumbCacheByKey not found.");

    private static readonly FieldInfo SpriteThumbLruListField =
        typeof(SpriteHelper).GetField("_thumbLruList", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("SpriteHelper._thumbLruList not found.");

    private static readonly FieldInfo SpriteThumbInFlightField =
        typeof(SpriteHelper).GetField("_thumbInFlight", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("SpriteHelper._thumbInFlight not found.");

    private static readonly FieldInfo ConverterLinearByteOffsetField =
        typeof(Texture2DConverter).GetField("m_LinearByteOffset", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Texture2DConverter.m_LinearByteOffset not found.");

    private static readonly MethodInfo PersistentDeleteCorruptOrMissingRowMethod =
        typeof(PersistentThumbnailCache).GetMethod("DeleteCorruptOrMissingRow", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PersistentThumbnailCache.DeleteCorruptOrMissingRow not found.");

    private static readonly Type PersistentFenceType =
        typeof(PersistentThumbnailCache).GetNestedType("InvalidationFence", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PersistentThumbnailCache.InvalidationFence not found.");

    private static readonly Type PersistentFenceKindType =
        typeof(PersistentThumbnailCache).GetNestedType("InvalidationFenceKind", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PersistentThumbnailCache.InvalidationFenceKind not found.");

    private static readonly Type PersistentPendingWriteType =
        typeof(PersistentThumbnailCache).GetNestedType("PendingWrite", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PersistentThumbnailCache.PendingWrite not found.");

    private static readonly MethodInfo PersistentFenceBlocksMethod =
        PersistentFenceType.GetMethod("Blocks", BindingFlags.Instance | BindingFlags.Public)
        ?? throw new InvalidOperationException("InvalidationFence.Blocks not found.");

    private static readonly FieldInfo PreviewEncodeQueueLockField =
        typeof(ProjectPreviewCache).GetField("EncodeQueueLock", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ProjectPreviewCache.EncodeQueueLock not found.");

    private static readonly FieldInfo PreviewEncodeByKeyField =
        typeof(ProjectPreviewCache).GetField("EncodeByKey", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ProjectPreviewCache.EncodeByKey not found.");

    private static readonly MethodInfo PreviewEnqueueTextureEncodeMethod =
        typeof(ProjectPreviewCache).GetMethod("EnqueueTextureEncode", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ProjectPreviewCache.EnqueueTextureEncode not found.");

    [Fact]
    public void ConvertToThumbnailImage_MultiMipTexture_SelectsReducedMipAndFallsBackForSingleMip()
    {
        const int baseSize = 1024;
        const int mipCount = 11;
        var mipData = BuildDistinctSolidMipChainRgba32(baseSize, baseSize, mipCount, out var colorsByMip);
        var multiMipTex = CreateSyntheticTexture(
            baseSize,
            baseSize,
            TextureFormat.RGBA32,
            new ResourceReader(mipData),
            pathId: 101,
            mipCount: mipCount,
            mipMap: true);

        using (var thumb = multiMipTex.ConvertToThumbnailImage(
            maxSide: 128,
            flip: true,
            TextureThumbnailColorOptions.Default,
            out var decodeInfo))
        {
            Assert.NotNull(thumb);
            Assert.True(decodeInfo.UsedMipFastPath);
            Assert.Equal(3, decodeInfo.SelectedMipLevel);
            Assert.Equal(mipCount, decodeInfo.TotalMipCount);
            Assert.Equal(baseSize, decodeInfo.SourceWidth);
            Assert.Equal(baseSize, decodeInfo.SourceHeight);
            Assert.Equal(128, decodeInfo.DecodedWidth);
            Assert.Equal(128, decodeInfo.DecodedHeight);

            var expected = colorsByMip[3];
            var mipZero = colorsByMip[0];
            Assert.NotEqual(mipZero, expected);
            AssertPixelRgba(thumb!, 64, 64, expected.R, expected.G, expected.B, expected.A);
        }

        var singleMipRgba = CreateSolidRgba(256, 256, r: 40, g: 180, b: 90, a: 255);
        var singleMipTex = CreateSyntheticTexture(
            256,
            256,
            TextureFormat.RGBA32,
            new ResourceReader(singleMipRgba),
            pathId: 102,
            mipCount: 1,
            mipMap: false);

        using (var thumb = singleMipTex.ConvertToThumbnailImage(
            maxSide: 128,
            flip: true,
            TextureThumbnailColorOptions.Default,
            out var decodeInfo))
        {
            Assert.NotNull(thumb);
            Assert.False(decodeInfo.UsedMipFastPath);
            Assert.Equal(0, decodeInfo.SelectedMipLevel);
            Assert.Equal(1, decodeInfo.TotalMipCount);
            Assert.Equal(128, decodeInfo.DecodedWidth);
            Assert.Equal(128, decodeInfo.DecodedHeight);
            AssertPixelRgba(thumb!, 64, 64, 40, 180, 90, 255);
        }
    }

    [Theory]
    [InlineData(TextureFormat.PVRTC_RGBA2, new long[] { 0, 64, 96, 128, 160 }, 192)]
    [InlineData(TextureFormat.PVRTC_RGBA4, new long[] { 0, 128, 160, 192, 224 }, 256)]
    public void Texture2DConverter_PvrtcSmallMips_ClampToMinimum32ByteOffsetsAndDecodeCleanly(
        TextureFormat format,
        long[] expectedOffsets,
        int totalBytes)
    {
        const int baseSize = 16;
        int mipCount = expectedOffsets.Length;
        var data = new byte[totalBytes];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 37 + 13) & 0xFF);
        }

        var texture = CreateSyntheticTexture(
            baseSize,
            baseSize,
            format,
            new ResourceReader(data),
            pathId: 200 + (int)format,
            mipCount: mipCount,
            mipMap: true);

        for (int level = 0; level < mipCount; level++)
        {
            int mipW = Math.Max(1, baseSize >> level);
            int mipH = Math.Max(1, baseSize >> level);
            long minSize = Texture2DConverter.GetMinimumDataSize(format, mipW, mipH);
            Assert.True(minSize >= 8L, $"PVRTC mip {level} ({mipW}x{mipH}) must be >= 8 bytes.");
            if (level > 0)
            {
                Assert.True(
                    expectedOffsets[level] - expectedOffsets[level - 1] >= 32L,
                    $"PVRTC mip {level} ({mipW}x{mipH}) storage step must clamp to >= 32 bytes.");
            }

            var converter = Texture2DConverter.CreateForMipLevel(texture, level);
            long actualOffset = (long)ConverterLinearByteOffsetField.GetValue(converter)!;
            Assert.Equal(expectedOffsets[level], actualOffset);
            Assert.True(converter.CanDecode());

            var output = new byte[mipW * mipH * 4];
            Assert.True(converter.DecodeTexture2D(output));
        }
    }

    [Fact]
    public void Texture2DConverter_Yuy2OddWidthsAndOnePixelMip_DecodeWithoutBoundsErrors()
    {
        (int Width, int Height)[] cases =
        {
            (5, 4),
            (3, 1),
            (1, 4),
            (1, 1)
        };

        foreach (var (w, h) in cases)
        {
            var yuy2 = BuildSyntheticYuy2Buffer(w, h);
            var tex = CreateSyntheticTexture(w, h, TextureFormat.YUY2, new ResourceReader(yuy2), pathId: 300 + w * 10 + h);
            var converter = new Texture2DConverter(tex);
            Assert.True(converter.CanDecode());
            var output = new byte[w * h * 4];
            Assert.True(converter.DecodeTexture2D(output));

            for (int i = 3; i < output.Length; i += 4)
            {
                Assert.Equal(255, output[i]);
            }
        }

        const int baseW = 10;
        const int baseH = 8;
        const int mipCount = 4;
        var mipChain = new List<byte>();
        for (int level = 0; level < mipCount; level++)
        {
            int mw = Math.Max(1, baseW >> level);
            int mh = Math.Max(1, baseH >> level);
            mipChain.AddRange(BuildSyntheticYuy2Buffer(mw, mh));
        }

        var mipTex = CreateSyntheticTexture(
            baseW,
            baseH,
            TextureFormat.YUY2,
            new ResourceReader(mipChain.ToArray()),
            pathId: 399,
            mipCount: mipCount,
            mipMap: true);

        for (int level = 0; level < mipCount; level++)
        {
            int mw = Math.Max(1, baseW >> level);
            int mh = Math.Max(1, baseH >> level);
            var converter = Texture2DConverter.CreateForMipLevel(mipTex, level);
            Assert.True(converter.CanDecode());
            var output = new byte[mw * mh * 4];
            Assert.True(converter.DecodeTexture2D(output));
            for (int i = 3; i < output.Length; i += 4)
            {
                Assert.Equal(255, output[i]);
            }
        }

        using var thumb = mipTex.ConvertToThumbnailImage(maxSide: 4, flip: true, TextureThumbnailColorOptions.Default, out var decodeInfo);
        Assert.NotNull(thumb);
        Assert.True(decodeInfo.UsedMipFastPath);
        Assert.True(decodeInfo.SelectedMipLevel > 0);
        Assert.Equal(4, Math.Max(thumb!.Width, thumb.Height));
    }

    [Fact]
    public void ConvertToThumbnailImage_HdrFloatAndHalf_PreserveHighlightSeparationAndHonorExplicitColorOptions()
    {
        float[] hdrReds = { 0.5f, 1.0f, 2.0f, 4.0f };
        var floatData = new byte[4 * 16];
        var halfData = new byte[4 * 8];
        for (int x = 0; x < 4; x++)
        {
            int fo = x * 16;
            BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(fo, 4), hdrReds[x]);
            BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(fo + 4, 4), 0.25f);
            BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(fo + 8, 4), 0.1f);
            BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(fo + 12, 4), 1.0f);

            int ho = x * 8;
            BinaryPrimitives.WriteHalfLittleEndian(halfData.AsSpan(ho, 2), (Half)hdrReds[x]);
            BinaryPrimitives.WriteHalfLittleEndian(halfData.AsSpan(ho + 2, 2), (Half)0.25f);
            BinaryPrimitives.WriteHalfLittleEndian(halfData.AsSpan(ho + 4, 2), (Half)0.1f);
            BinaryPrimitives.WriteHalfLittleEndian(halfData.AsSpan(ho + 6, 2), (Half)1.0f);
        }

        var floatTex = CreateSyntheticTexture(4, 1, TextureFormat.RGBAFloat, new ResourceReader(floatData), pathId: 401);
        var halfTex = CreateSyntheticTexture(4, 1, TextureFormat.RGBAHalf, new ResourceReader(halfData), pathId: 402);

        using (var floatMapped = floatTex.ConvertToThumbnailImage(maxSide: 16, flip: false, default))
        {
            Assert.NotNull(floatMapped);
            var px = ReadBgraPixels(floatMapped!);
            byte r0 = px[2];
            byte r1 = px[6];
            byte r2 = px[10];
            byte r3 = px[14];
            Assert.True(r0 < r1 && r1 < r2 && r2 < r3, $"Expected monotonic HDR separation, got [{r0}, {r1}, {r2}, {r3}].");
            Assert.True(r3 < 255, $"Expected Reinhard tone-map below flat white, got {r3}.");
        }

        using (var halfMapped = halfTex.ConvertToThumbnailImage(maxSide: 16, flip: false, default))
        {
            Assert.NotNull(halfMapped);
            var px = ReadBgraPixels(halfMapped!);
            Assert.True(px[2] < px[6] && px[6] < px[10] && px[10] < px[14]);
            Assert.True(px[14] < 255);
        }

        var noToneMapOptions = new TextureThumbnailColorOptions(ApplyHdrToneMapping: false, ChannelMask: 0x0F);
        using (var unmapped = floatTex.ConvertToThumbnailImage(maxSide: 16, flip: false, noToneMapOptions))
        {
            Assert.NotNull(unmapped);
            var px = ReadBgraPixels(unmapped!);
            Assert.Equal(128, px[2]);
            Assert.Equal(255, px[6]);
            Assert.Equal(255, px[10]);
            Assert.Equal(255, px[14]);
        }

        var explicitZeroMaskOptions = new TextureThumbnailColorOptions(ApplyHdrToneMapping: false, ChannelMask: 0x00);
        using (var masked = floatTex.ConvertToThumbnailImage(maxSide: 16, flip: false, explicitZeroMaskOptions))
        {
            Assert.NotNull(masked);
            var px = ReadBgraPixels(masked!);
            for (int i = 0; i < px.Length; i += 4)
            {
                Assert.Equal(0, px[i]);
                Assert.Equal(0, px[i + 1]);
                Assert.Equal(0, px[i + 2]);
                Assert.Equal(255, px[i + 3]);
            }
        }
    }

    [Fact]
    public void ConvertToThumbnailImage_Alpha8GrayscaleWithAlphaMask_PreservesAlphaValues()
    {
        byte[] alphaValues = { 0, 64, 128, 255 };
        var tex = CreateSyntheticTexture(4, 1, TextureFormat.Alpha8, new ResourceReader(alphaValues), pathId: 403);

        var options = new TextureThumbnailColorOptions(ExpandSingleChannelGrayscale: true, ChannelMask: 0x08);
        using (var thumb = tex.ConvertToThumbnailImage(maxSide: 16, flip: false, options))
        {
            Assert.NotNull(thumb);
            var px = ReadBgraPixels(thumb!);
            for (int x = 0; x < 4; x++)
            {
                byte expected = alphaValues[x];
                int o = x * 4;
                Assert.Equal(expected, px[o]);
                Assert.Equal(expected, px[o + 1]);
                Assert.Equal(expected, px[o + 2]);
                Assert.Equal(255, px[o + 3]);
            }
        }

        var fullMaskOptions = new TextureThumbnailColorOptions(ExpandSingleChannelGrayscale: true, ChannelMask: 0x0F);
        using (var thumbFull = tex.ConvertToThumbnailImage(maxSide: 16, flip: false, fullMaskOptions))
        {
            Assert.NotNull(thumbFull);
            var px = ReadBgraPixels(thumbFull!);
            for (int x = 0; x < 4; x++)
            {
                byte expected = alphaValues[x];
                int o = x * 4;
                Assert.Equal(expected, px[o]);
                Assert.Equal(expected, px[o + 1]);
                Assert.Equal(expected, px[o + 2]);
                Assert.Equal(255, px[o + 3]);
            }
        }
    }

    [Fact]
    public void ConvertToThumbnailImage_Transparency_PremulSafeResizeAvoidsFringesAndFastPngPreservesAlpha()
    {
        const int size = 64;
        const int opaqueWidth = (size / 2) - 2;
        var redWithBlackAlpha = new byte[size * size * 4];
        var greenWithWhiteAlpha = new byte[size * size * 4];
        FillRgbaRect(redWithBlackAlpha, size, 0, 0, opaqueWidth, size, 255, 0, 0, 255);
        FillRgbaRect(redWithBlackAlpha, size, opaqueWidth, 0, size - opaqueWidth, size, 0, 0, 0, 0);
        FillRgbaRect(greenWithWhiteAlpha, size, 0, 0, opaqueWidth, size, 0, 255, 0, 255);
        FillRgbaRect(greenWithWhiteAlpha, size, opaqueWidth, 0, size - opaqueWidth, size, 255, 255, 255, 0);

        var redTex = CreateSyntheticTexture(size, size, TextureFormat.RGBA32, new ResourceReader(redWithBlackAlpha), pathId: 501);
        var greenTex = CreateSyntheticTexture(size, size, TextureFormat.RGBA32, new ResourceReader(greenWithWhiteAlpha), pathId: 502);

        using (var redThumb = redTex.ConvertToThumbnailImage(maxSide: 16, flip: false, TextureThumbnailColorOptions.Default, out var redInfo))
        {
            Assert.NotNull(redThumb);
            Assert.True(redInfo.HasAlpha);
            Assert.True(Texture2DExtensions.HasNonOpaqueAlpha(redThumb!));

            var px = ReadBgraPixels(redThumb!);
            int semiTransparentCount = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] > 0 && px[i + 3] < 255)
                {
                    semiTransparentCount++;
                    Assert.True(px[i + 2] >= 250, $"Expected pure red edge without dark fringe, got R={px[i + 2]}.");
                    Assert.Equal(0, px[i + 1]);
                    Assert.Equal(0, px[i]);
                }
            }
            Assert.True(semiTransparentCount > 0);

            var pngBytes = ImageExtensions.EncodeFastPng(redThumb!);
            Assert.NotNull(pngBytes);
            using var decodedPng = ImageExtensions.DecodeBgraUnpremul(pngBytes);
            Assert.NotNull(decodedPng);
            Assert.Equal(redThumb!.Width, decodedPng!.Width);
            Assert.Equal(redThumb.Height, decodedPng.Height);
            AssertPixelRgba(decodedPng, 2, 8, 255, 0, 0, 255);
            AssertPixelRgba(decodedPng, 13, 8, 0, 0, 0, 0);

            var pngPx = ReadBgraPixels(decodedPng);
            int pngSemiTransparentCount = 0;
            for (int i = 0; i < pngPx.Length; i += 4)
            {
                if (pngPx[i + 3] > 0 && pngPx[i + 3] < 255)
                {
                    pngSemiTransparentCount++;
                    Assert.True(pngPx[i + 2] >= 250, $"Expected pure red edge after PNG round-trip, got R={pngPx[i + 2]}.");
                    Assert.Equal(0, pngPx[i + 1]);
                    Assert.Equal(0, pngPx[i]);
                }
            }
            Assert.Equal(semiTransparentCount, pngSemiTransparentCount);
        }

        using (var greenThumb = greenTex.ConvertToThumbnailImage(maxSide: 16, flip: false, TextureThumbnailColorOptions.Default, out var greenInfo))
        {
            Assert.NotNull(greenThumb);
            Assert.True(greenInfo.HasAlpha);
            var px = ReadBgraPixels(greenThumb!);
            int semiTransparentCount = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] > 0 && px[i + 3] < 255)
                {
                    semiTransparentCount++;
                    Assert.True(px[i + 1] >= 250, $"Expected pure green edge without white fringe, got G={px[i + 1]}.");
                    Assert.Equal(0, px[i + 2]);
                    Assert.Equal(0, px[i]);
                }
            }
            Assert.True(semiTransparentCount > 0);
        }
    }

    [Fact]
    public void ConvertToThumbnailImage_NonSquareTextures_PreserveAspectRatioAndOrientation()
    {
        var wide = new byte[128 * 32 * 4];
        FillRgbaRect(wide, 128, 0, 0, 128, 16, 230, 20, 20, 255);
        FillRgbaRect(wide, 128, 0, 16, 128, 16, 20, 220, 40, 255);
        var wideTex = CreateSyntheticTexture(128, 32, TextureFormat.RGBA32, new ResourceReader(wide), pathId: 601);

        using (var wideThumb = wideTex.ConvertToThumbnailImage(maxSide: 64, flip: true, TextureThumbnailColorOptions.Default, out var wideInfo))
        {
            Assert.NotNull(wideThumb);
            Assert.Equal(64, wideInfo.DecodedWidth);
            Assert.Equal(16, wideInfo.DecodedHeight);
            AssertPixelRgba(wideThumb!, 32, 2, 20, 220, 40, 255);
            AssertPixelRgba(wideThumb!, 32, 13, 230, 20, 20, 255);
        }

        var tall = new byte[32 * 128 * 4];
        FillRgbaRect(tall, 32, 0, 0, 16, 128, 25, 60, 235, 255);
        FillRgbaRect(tall, 32, 16, 0, 16, 128, 240, 220, 15, 255);
        var tallTex = CreateSyntheticTexture(32, 128, TextureFormat.RGBA32, new ResourceReader(tall), pathId: 602);

        using (var tallThumb = tallTex.ConvertToThumbnailImage(maxSide: 64, flip: true, TextureThumbnailColorOptions.Default, out var tallInfo))
        {
            Assert.NotNull(tallThumb);
            Assert.Equal(16, tallInfo.DecodedWidth);
            Assert.Equal(64, tallInfo.DecodedHeight);
            AssertPixelRgba(tallThumb!, 2, 32, 25, 60, 235, 255);
            AssertPixelRgba(tallThumb!, 13, 32, 240, 220, 15, 255);
        }
    }

    [Fact]
    public void SpriteHelper_GetThumbnailImage_ThirtyTwoSpritesReuseSingleReducedAtlasAndInvalidateCleanly()
    {
        SpriteHelper.ClearAtlasCache();
        try
        {
            const int atlasSize = 1024;
            const int mipCount = 11;
            const int cols = 8;
            const int rows = 4;
            const int spriteCount = cols * rows;
            const int cellBaseW = atlasSize / cols;
            const int cellBaseH = atlasSize / rows;
            const int targetMip = 2;

            var atlasBytes = new byte[ComputeRgba32MipChainBytes(atlasSize, atlasSize, mipCount)];
            int offset = 0;
            var spriteColors = new (byte R, byte G, byte B, byte A)[spriteCount];
            for (int i = 0; i < spriteCount; i++)
            {
                spriteColors[i] = ((byte)(20 + (i * 7) % 210), (byte)(30 + (i * 19) % 200), (byte)(40 + (i * 29) % 190), 255);
            }

            for (int level = 0; level < mipCount; level++)
            {
                int mw = Math.Max(1, atlasSize >> level);
                int mh = Math.Max(1, atlasSize >> level);
                int levelBytes = mw * mh * 4;
                var levelSpan = atlasBytes.AsSpan(offset, levelBytes);
                if (level == 0)
                {
                    FillRgbaRect(levelSpan, mw, 0, 0, mw, mh, 255, 0, 255, 255);
                }
                else if (level == targetMip)
                {
                    int cw = mw / cols;
                    int ch = mh / rows;
                    for (int r = 0; r < rows; r++)
                    {
                        for (int c = 0; c < cols; c++)
                        {
                            var color = spriteColors[r * cols + c];
                            FillRgbaRect(levelSpan, mw, c * cw, r * ch, cw, ch, color.R, color.G, color.B, color.A);
                        }
                    }
                }
                else
                {
                    FillRgbaRect(levelSpan, mw, 0, 0, mw, mh, 10, 10, 10, 255);
                }

                offset += levelBytes;
            }

            var fileA = CreateMinimalSerializedFile("shared_thumb_atlas.assets");
            var texA = CreateSyntheticTexture(
                atlasSize,
                atlasSize,
                TextureFormat.RGBA32,
                new ResourceReader(atlasBytes),
                pathId: 7001,
                assetsFile: fileA,
                mipCount: mipCount,
                mipMap: true);
            fileA.AddObject(texA);

            for (int i = 0; i < spriteCount; i++)
            {
                int r = i / cols;
                int c = i % cols;
                var sprite = CreateLinkedSprite(fileA, texA.m_PathID, c * cellBaseW, r * cellBaseH, cellBaseW, cellBaseH);
                using var thumb = sprite.GetThumbnailImage(maxSide: 64, TextureThumbnailColorOptions.Default, out var decodeInfo);
                Assert.NotNull(thumb);
                Assert.Equal(targetMip, decodeInfo.SelectedMipLevel);
                Assert.True(decodeInfo.UsedMipFastPath);
                Assert.Equal(32, thumb!.Width);
                Assert.Equal(64, thumb.Height);

                var expected = spriteColors[i];
                AssertPixelRgba(thumb, 16, 32, expected.R, expected.G, expected.B, expected.A);
            }

            Assert.Equal(1, GetSpriteThumbCacheCount());

            SpriteHelper.InvalidateTexture(texA);
            Assert.Equal(0, GetSpriteThumbCacheCount());

            var fileB = CreateMinimalSerializedFile("shared_thumb_atlas.assets");
            Assert.Equal(fileA.fullName, fileB.fullName);

            var redA = CreateSolidRgba(16, 16, 220, 20, 30, 255);
            var greenB = CreateSolidRgba(16, 16, 20, 210, 40, 255);
            var distinctTexA = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(redA), pathId: 8000, assetsFile: fileA);
            var distinctTexB = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(greenB), pathId: 8000, assetsFile: fileB);
            fileA.AddObject(distinctTexA);
            fileB.AddObject(distinctTexB);

            var spriteA = CreateLinkedSprite(fileA, 8000, 0, 0, 8, 8);
            var spriteB = CreateLinkedSprite(fileB, 8000, 0, 0, 8, 8);

            using (var imgA = spriteA.GetThumbnailImage(maxSide: 8))
            using (var imgB = spriteB.GetThumbnailImage(maxSide: 8))
            {
                Assert.NotNull(imgA);
                Assert.NotNull(imgB);
                AssertPixelRgba(imgA!, 4, 4, 220, 20, 30, 255);
                AssertPixelRgba(imgB!, 4, 4, 20, 210, 40, 255);
            }

            Assert.Equal(2, GetSpriteThumbCacheCount());

            FillRgbaRect(greenB, 16, 0, 0, 16, 16, 5, 5, 5, 255);
            SpriteHelper.InvalidateSerializedFile(fileA);
            Assert.Equal(1, GetSpriteThumbCacheCount());

            using (var imgBAfter = spriteB.GetThumbnailImage(maxSide: 8))
            {
                Assert.NotNull(imgBAfter);
                AssertPixelRgba(imgBAfter!, 4, 4, 20, 210, 40, 255);
            }

            GC.KeepAlive(texA);
            GC.KeepAlive(distinctTexA);
            GC.KeepAlive(distinctTexB);
        }
        finally
        {
            SpriteHelper.ClearAtlasCache();
        }
    }

    [Fact]
    public async Task SpriteHelper_GetThumbnailImage_LeaderCancellationLetsUncancelledWaiterSucceed()
    {
        SpriteHelper.ClearAtlasCache();
        try
        {
            var pixels = CreateSolidRgba(8, 8, r: 45, g: 165, b: 235, a: 255);
            using var leaderEntered = new ManualResetEventSlim(false);
            using var releaseLeader = new ManualResetEventSlim(false);
            using var blockingStream = new FirstReadBlockingStream(pixels, leaderEntered, releaseLeader);
            using var binaryReader = new BinaryReader(blockingStream, Encoding.UTF8, leaveOpen: true);

            var assetsFile = CreateMinimalSerializedFile("leader_cancel_atlas.assets");
            var texture = CreateSyntheticTexture(
                8,
                8,
                TextureFormat.RGBA32,
                new ResourceReader(binaryReader, 0, pixels.Length),
                pathId: 9001,
                assetsFile: assetsFile,
                mipCount: 1,
                mipMap: false);
            assetsFile.AddObject(texture);

            var spriteA = CreateLinkedSprite(assetsFile, texture.m_PathID, 0, 0, 4, 4);
            var spriteB = CreateLinkedSprite(assetsFile, texture.m_PathID, 4, 4, 4, 4);

            using var ctsA = new CancellationTokenSource();
            var taskA = Task.Run(() => spriteA.GetThumbnailImage(maxSide: 4, TextureThumbnailColorOptions.Default, ctsA.Token));
            Assert.True(leaderEntered.Wait(TimeSpan.FromSeconds(5)));

            var taskB = Task.Run(() => spriteB.GetThumbnailImage(maxSide: 4, TextureThumbnailColorOptions.Default, CancellationToken.None));
            bool waiterJoined = await WaitUntilAsync(() => GetMaxThumbInFlightWaiters() >= 2, TimeSpan.FromSeconds(5));
            Assert.True(waiterJoined, "Waiter B did not attach to in-flight atlas decode.");

            ctsA.Cancel();
            releaseLeader.Set();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await taskA);
            using var bitmapB = await taskB;
            Assert.NotNull(bitmapB);
            AssertPixelRgba(bitmapB!, 2, 2, 45, 165, 235, 255);
            Assert.Equal(2, blockingStream.ReadCount);
            Assert.Equal(0, GetSpriteThumbInFlightCount());

            GC.KeepAlive(texture);
        }
        finally
        {
            SpriteHelper.ClearAtlasCache();
        }
    }

    [Fact]
    public void ThumbnailCacheKey_ComputeKeyHashHex_DistinctAcrossAllSixInvalidationDimensions()
    {
        var baseline = new ThumbnailCacheKey(
            projectKey: "proj-a",
            sourceFileKey: "shared.assets",
            sourceFingerprint: "fp-1",
            assetUniqueId: "shared.assets:10",
            assetRevision: 1,
            targetSideBucket: 128,
            fitMode: ThumbnailFitMode.Contain,
            decoderVersion: ThumbnailDecoderVersions.Texture2D,
            transformFlags: ThumbnailTransformFlags.DefaultTexture,
            colorFlags: ThumbnailColorFlags.Default);

        var variants = new[]
        {
            baseline,
            baseline with { ProjectKey = "proj-b" },
            baseline with { SourceFileKey = "other.assets" },
            baseline with { SourceFingerprint = "fp-2" },
            baseline with { AssetUniqueId = "shared.assets:11" },
            baseline with { AssetRevision = 2 },
            baseline with { TargetSideBucket = 256 },
            baseline with { FitMode = ThumbnailFitMode.Cover },
            baseline with { DecoderVersion = ThumbnailDecoderVersions.Texture2D + 1 },
            baseline with { TransformFlags = ThumbnailTransformFlags.None },
            baseline with { ColorFlags = ThumbnailColorFlags.Srgb | ThumbnailColorFlags.ChannelR }
        };

        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in variants)
        {
            string hash = variant.ComputeKeyHashHex();
            Assert.Equal(64, hash.Length);
            Assert.Equal(hash, hash.ToLowerInvariant());
            Assert.True(hashes.Add(hash), $"Hash collision detected for key variant {variant}.");
        }

        Assert.Equal(variants.Length, hashes.Count);
    }

    [Fact]
    public async Task PersistentThumbnailCache_ReadOnlyMissSkipsDbCreation_FlushPersistsAndMetadataSkipsBlob()
    {
        using var tempDir = new ScopedTempDir("as_thumb_persist_");
        var key = CreateCacheKey("asset-1", "src-1.assets", sideBucket: 128);
        var meta = new ThumbnailMetadataEntry(
            SourceWidth: 512,
            SourceHeight: 512,
            DecodedWidth: 128,
            DecodedHeight: 128,
            TextureFormat: (int)TextureFormat.RGBA32,
            Subtitle: "512x512 RGBA32",
            SwatchHex: "#112233",
            AssetRevision: 1,
            SourceFingerprint: "fp-1",
            DecoderVersion: ThumbnailDecoderVersions.Texture2D);
        var payload = CreateDeterministicBytes(160, seed: 11);

        using (var emptyCache = new PersistentThumbnailCache(tempDir.Root))
        {
            Assert.False(emptyCache.TryRead(key, out _));
            Assert.False(emptyCache.TryReadMetadata(key, out _));
            Assert.False(File.Exists(emptyCache.DatabasePath));
        }

        Assert.False(File.Exists(Path.Combine(tempDir.Root, "thumbnails.db")));

        using (var writerCache = new PersistentThumbnailCache(tempDir.Root))
        {
            writerCache.EnqueueWrite(key, meta, payload);
            await writerCache.FlushAsync();
            Assert.True(File.Exists(writerCache.DatabasePath));
        }

        using (var reopened = new PersistentThumbnailCache(tempDir.Root))
        {
            Assert.True(reopened.TryRead(key, out var record));
            Assert.NotNull(record);
            Assert.Equal(payload, record!.CompressedBytes);
            Assert.Equal("512x512 RGBA32", record.Metadata.Subtitle);
            Assert.Equal("#112233", record.Metadata.SwatchHex);

            string blobPath = GetBlobFilePath(tempDir.Root, record.PayloadHashHex);
            Assert.True(File.Exists(blobPath));
            File.Delete(blobPath);

            Assert.True(reopened.TryReadMetadata(key, out var readOnlyMeta));
            Assert.NotNull(readOnlyMeta);
            Assert.Equal("512x512 RGBA32", readOnlyMeta!.Subtitle);
            Assert.True(reopened.TryReadMetadata(key, out var readOnlyMetaAgain));
            Assert.NotNull(readOnlyMetaAgain);
            Assert.Equal("512x512 RGBA32", readOnlyMetaAgain!.Subtitle);
            Assert.True(reopened.GetStats().HitCount >= 3);
        }
    }

    [Fact]
    public async Task PersistentThumbnailCache_Sha256SelfHealIsPredicateSafe_AndRecoversCorruptDb()
    {
        using var tempDir = new ScopedTempDir("as_thumb_corrupt_");
        var key = CreateCacheKey("asset-pred", "src.assets");
        var payloadV1 = CreateDeterministicBytes(120, seed: 1);
        var payloadV2 = CreateDeterministicBytes(120, seed: 2);
        string hashV1 = ComputeSha256Hex(payloadV1);

        using (var cache = new PersistentThumbnailCache(tempDir.Root))
        {
            cache.EnqueueWrite(key, new ThumbnailMetadataEntry(Subtitle: "v1"), payloadV1);
            await cache.FlushAsync();
            cache.EnqueueWrite(key, new ThumbnailMetadataEntry(Subtitle: "v2"), payloadV2);
            await cache.FlushAsync();

            PersistentDeleteCorruptOrMissingRowMethod.Invoke(cache, new object[] { key.ComputeKeyHashHex(), hashV1 });

            Assert.True(cache.TryRead(key, out var surviving));
            Assert.NotNull(surviving);
            Assert.Equal(payloadV2, surviving!.CompressedBytes);
            Assert.Equal("v2", surviving.Metadata.Subtitle);

            var tamperKey = CreateCacheKey("asset-tamper", "src.assets");
            var tamperPayload = CreateDeterministicBytes(128, seed: 9);
            cache.EnqueueWrite(tamperKey, new ThumbnailMetadataEntry(Subtitle: "clean"), tamperPayload);
            await cache.FlushAsync();

            string tamperBlobPath = GetBlobFilePath(tempDir.Root, ComputeSha256Hex(tamperPayload));
            Assert.True(File.Exists(tamperBlobPath));
            var corruptedBytes = File.ReadAllBytes(tamperBlobPath);
            corruptedBytes[0] ^= 0xFF;
            File.WriteAllBytes(tamperBlobPath, corruptedBytes);

            Assert.False(cache.TryRead(tamperKey, out _));
            Assert.False(cache.TryRead(tamperKey, out _));
            Assert.Equal(1, cache.GetStats().EntryCount);
        }

        using var corruptDir = new ScopedTempDir("as_thumb_bad_db_");
        string corruptDbPath = Path.Combine(corruptDir.Root, "thumbnails.db");
        File.WriteAllBytes(corruptDbPath, Encoding.UTF8.GetBytes("not a valid sqlite database header!"));

        using (var recovered = new PersistentThumbnailCache(corruptDir.Root))
        {
            var freshKey = CreateCacheKey("asset-recovered", "src.assets");
            var freshPayload = CreateDeterministicBytes(96, seed: 42);
            Assert.False(recovered.TryRead(freshKey, out _));

            recovered.EnqueueWrite(freshKey, new ThumbnailMetadataEntry(Subtitle: "recovered"), freshPayload);
            await recovered.FlushAsync();

            Assert.True(recovered.TryRead(freshKey, out var record));
            Assert.NotNull(record);
            Assert.Equal(freshPayload, record!.CompressedBytes);
            Assert.Equal("recovered", record.Metadata.Subtitle);
        }
    }

    [Fact]
    public async Task PersistentThumbnailCache_ByteBudgetLruEviction_RefCountsSharedBlobs()
    {
        using var tempDir = new ScopedTempDir("as_thumb_lru_");
        var sharedPayload = CreateDeterministicBytes(100, seed: 7);
        var uniqueC = CreateDeterministicBytes(100, seed: 19);
        var uniqueD = CreateDeterministicBytes(100, seed: 29);

        var keyA = CreateCacheKey("asset-a", "src.assets");
        var keyB = CreateCacheKey("asset-b", "src.assets");
        var keyC = CreateCacheKey("asset-c", "src.assets");
        var keyD = CreateCacheKey("asset-d", "src.assets");

        using var cache = new PersistentThumbnailCache(tempDir.Root, maxDiskBytes: 350);
        cache.EnqueueWrite(keyA, new ThumbnailMetadataEntry(Subtitle: "A"), sharedPayload);
        await cache.FlushAsync();
        cache.EnqueueWrite(keyB, new ThumbnailMetadataEntry(Subtitle: "B"), sharedPayload);
        await cache.FlushAsync();
        cache.EnqueueWrite(keyC, new ThumbnailMetadataEntry(Subtitle: "C"), uniqueC);
        await cache.FlushAsync();

        Assert.Equal(3, cache.GetStats().EntryCount);

        Assert.True(cache.TryRead(keyB, out _));
        await cache.FlushAsync();

        cache.EnqueueWrite(keyD, new ThumbnailMetadataEntry(Subtitle: "D"), uniqueD);
        await cache.FlushAsync();

        Assert.False(cache.TryRead(keyA, out _));
        Assert.False(cache.TryRead(keyC, out _));
        Assert.True(cache.TryRead(keyB, out _));
        Assert.True(cache.TryRead(keyD, out _));

        string sharedBlobPath = GetBlobFilePath(tempDir.Root, ComputeSha256Hex(sharedPayload));
        string uniqueCBlobPath = GetBlobFilePath(tempDir.Root, ComputeSha256Hex(uniqueC));
        Assert.True(File.Exists(sharedBlobPath), "Blob shared with surviving key B must remain on disk.");
        Assert.False(File.Exists(uniqueCBlobPath), "Unreferenced blob for evicted key C must be deleted.");
    }

    [Fact]
    public async Task PersistentThumbnailCache_GranularInvalidationAndFence_BlockStaleWrites()
    {
        using var tempDir = new ScopedTempDir("as_thumb_inv_");
        var kAsset = CreateCacheKey("target-asset", "file-1.assets", decoderVersion: 3);
        var kSource = CreateCacheKey("other-asset", "file-2.assets", decoderVersion: 3);
        var kDecoder = CreateCacheKey("old-decoder-asset", "file-3.assets", decoderVersion: 1);
        var kSurvivor = CreateCacheKey("survivor", "file-4.assets", decoderVersion: 3);
        var payload = CreateDeterministicBytes(64, seed: 5);

        using var cache = new PersistentThumbnailCache(tempDir.Root);
        cache.EnqueueWrite(kAsset, new ThumbnailMetadataEntry(Subtitle: "asset"), payload);
        cache.EnqueueWrite(kSource, new ThumbnailMetadataEntry(Subtitle: "source"), payload);
        cache.EnqueueWrite(kDecoder, new ThumbnailMetadataEntry(Subtitle: "decoder"), payload);
        cache.EnqueueWrite(kSurvivor, new ThumbnailMetadataEntry(Subtitle: "survivor"), payload);
        await cache.FlushAsync();

        Assert.Equal(1, cache.InvalidateByAsset("target-asset"));
        Assert.False(cache.TryRead(kAsset, out _));
        Assert.True(cache.TryRead(kSurvivor, out _));

        Assert.Equal(1, cache.InvalidateBySourceFile("file-2.assets"));
        Assert.False(cache.TryRead(kSource, out _));
        Assert.True(cache.TryRead(kSurvivor, out _));

        Assert.Equal(1, cache.InvalidateByDecoderVersion(1));
        Assert.False(cache.TryRead(kDecoder, out _));
        Assert.True(cache.TryRead(kSurvivor, out _));

        var racedKey = CreateCacheKey("raced-asset", "file-5.assets");
        cache.EnqueueWrite(racedKey, new ThumbnailMetadataEntry(Subtitle: "stale"), payload);
        cache.InvalidateByAsset("raced-asset");
        await cache.FlushAsync();
        Assert.False(cache.TryRead(racedKey, out _));

        var fenceAssetKind = Enum.Parse(PersistentFenceKindType, "Asset");
        var assetFence = Activator.CreateInstance(
            PersistentFenceType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { fenceAssetKind, 10L, "fenced-asset", null, 0 },
            culture: CultureInfo.InvariantCulture)!;
        var staleWrite = Activator.CreateInstance(
            PersistentPendingWriteType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { 5L, CreateCacheKey("fenced-asset", "a.assets"), "h1", new ThumbnailMetadataEntry(), payload },
            culture: CultureInfo.InvariantCulture)!;
        var newerWrite = Activator.CreateInstance(
            PersistentPendingWriteType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { 10L, CreateCacheKey("fenced-asset", "a.assets"), "h2", new ThumbnailMetadataEntry(), payload },
            culture: CultureInfo.InvariantCulture)!;

        Assert.True((bool)PersistentFenceBlocksMethod.Invoke(assetFence, new[] { staleWrite })!);
        Assert.False((bool)PersistentFenceBlocksMethod.Invoke(assetFence, new[] { newerWrite })!);

        cache.InvalidateAll();
        Assert.False(cache.TryRead(kSurvivor, out _));
        Assert.Equal(0, cache.GetStats().EntryCount);
    }

    [Fact]
    public void ProjectPreviewCache_DedupeKey_DistinguishesDifferentSignatures()
    {
        using var tempDir = new ScopedTempDir("as_preview_dedupe_");
        using var indexCache = new SQLiteProjectIndexCache(Path.Combine(tempDir.Root, "idx"));
        var queueLock = PreviewEncodeQueueLockField.GetValue(null)!;
        var encodeMap = (IDictionary)PreviewEncodeByKeyField.GetValue(null)!;

        using var bmpA = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var bmpB = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var snapA = bmpA.Copy();
        var snapB = bmpB.Copy();
        bool snapAOwnedByQueue = false;
        bool snapBOwnedByQueue = false;

        try
        {
            lock (queueLock)
            {
                try
                {
                    int beforeCount = encodeMap.Count;
                    PreviewEnqueueTextureEncodeMethod.Invoke(null, new object[]
                    {
                        indexCache,
                        tempDir.Root,
                        "sig-alpha",
                        "asset:42",
                        "texture-thumbnail-png",
                        ThumbnailDecoderVersions.TexturePreviewThumbnailAlgorithmVersion,
                        "max=128|width=4|height=4",
                        snapA
                    });
                    snapAOwnedByQueue = true;
                    PreviewEnqueueTextureEncodeMethod.Invoke(null, new object[]
                    {
                        indexCache,
                        tempDir.Root,
                        "sig-beta",
                        "asset:42",
                        "texture-thumbnail-png",
                        ThumbnailDecoderVersions.TexturePreviewThumbnailAlgorithmVersion,
                        "max=128|width=4|height=4",
                        snapB
                    });
                    snapBOwnedByQueue = true;

                    Assert.Equal(beforeCount + 2, encodeMap.Count);
                    var keys = encodeMap.Keys.Cast<string>().Where(k => k.Contains("asset:42", StringComparison.Ordinal)).ToList();
                    Assert.Equal(2, keys.Count);
                    Assert.Contains(keys, k => k.Contains("sig-alpha", StringComparison.Ordinal));
                    Assert.Contains(keys, k => k.Contains("sig-beta", StringComparison.Ordinal));
                }
                finally
                {
                    ProjectPreviewCache.CancelAndDrainForProject(tempDir.Root);
                }
            }
        }
        finally
        {
            if (!snapAOwnedByQueue)
            {
                snapA.Dispose();
            }

            if (!snapBOwnedByQueue)
            {
                snapB.Dispose();
            }
        }
    }

    [Fact]
    public void MemoryBudgetPolicy_DefaultThumbnailsBudget_UsesFifteenPercentAdaptiveFraction()
    {
        var policy = new MemoryBudgetPolicy();
        long total = policy.EffectiveMaxTotalMemoryBytes;
        long expected = (long)Math.Floor(total * 0.15);
        long actual = policy.GetCategoryBudgetBytes(MemoryBudgetCategory.Thumbnails);
        Assert.Equal(expected, actual);
        Assert.True(actual < total);
    }

    [Fact]
    public void ThumbnailResidencyPool_OldLeaseDisposeDoesNotReleaseReplacedEntry_AndDisposesAfterPoolDispose()
    {
        var key = CreateCacheKey("lease-asset", "src.assets");
        var bmpOld = new TrackingDisposableBitmap();
        var bmpNew = new TrackingDisposableBitmap();
        var bmpAfterDispose = new TrackingDisposableBitmap();
        using var pool = new ThumbnailResidencyPool(maxResidentBytes: 1 * MiB);

        using var leaseOld = pool.StoreAndAcquireLease(key, bmpOld, 4096);
        Assert.NotNull(leaseOld);
        Assert.Equal(1, pool.ResidentCount);
        Assert.Equal(1, pool.TotalActiveLeases);

        Assert.Equal(1, pool.InvalidateByKey(key));
        Assert.Equal(0, pool.ResidentCount);
        Assert.Equal(1, pool.DetachedCount);
        Assert.Equal(0, bmpOld.DisposeCount);

        using var leaseNew = pool.StoreAndAcquireLease(key, bmpNew, 4096);
        Assert.NotNull(leaseNew);
        Assert.Equal(1, pool.ResidentCount);
        Assert.Equal(2, pool.TotalActiveLeases);

        leaseOld!.Dispose();
        pool.FlushPendingDisposals();
        Assert.Equal(1, bmpOld.DisposeCount);
        Assert.Equal(0, bmpNew.DisposeCount);
        Assert.Equal(0, pool.DetachedCount);
        Assert.Equal(1, pool.ResidentCount);
        Assert.Equal(1, pool.PinnedCount);
        Assert.Equal(1, pool.TotalActiveLeases);
        Assert.True(pool.TryPeek(key, out var active));
        Assert.Same(bmpNew, active);

        var bmpThird = new TrackingDisposableBitmap();
        using var leaseThird = pool.StoreAndAcquireLease(key, bmpThird, 4096);
        Assert.NotNull(leaseThird);
        leaseNew!.Dispose();
        pool.FlushPendingDisposals();
        Assert.Equal(1, bmpNew.DisposeCount);
        Assert.Equal(0, bmpThird.DisposeCount);
        Assert.Equal(1, pool.ResidentCount);
        Assert.Equal(1, pool.TotalActiveLeases);

        leaseThird!.Dispose();
        pool.Dispose();
        Assert.Equal(1, bmpThird.DisposeCount);
        Assert.Equal(0, pool.TotalActiveLeases);
        Assert.Equal(0, pool.ResidentCount);

        var rejectedLease = pool.StoreAndAcquireLease(key, bmpAfterDispose, 4096);
        Assert.Null(rejectedLease);
        Assert.Equal(1, bmpAfterDispose.DisposeCount);
    }

    [Fact]
    public void ThumbnailResidencyPool_ResidentBytesMatchesConsolidatedMemoryLedgerAcrossLifecycle()
    {
        var ledger = new ConsolidatedMemoryLedger();
        using var pool = new ThumbnailResidencyPool(maxResidentBytes: 10 * MiB, ledger: ledger);

        var k1 = CreateCacheKey("ledger-1", "src.assets");
        var k2 = CreateCacheKey("ledger-2", "src.assets");

        var l1 = pool.StoreAndAcquireLease(k1, new TrackingDisposableBitmap(), 4096);
        Assert.Equal(4096, pool.ResidentBytes);
        Assert.Equal(pool.ResidentBytes, ledger.CurrentTrackedBytes);

        var l2 = pool.StoreAndAcquireLease(k2, new TrackingDisposableBitmap(), 8192);
        Assert.Equal(12288, pool.ResidentBytes);
        Assert.Equal(pool.ResidentBytes, ledger.CurrentTrackedBytes);

        pool.InvalidateByKey(k1);
        Assert.Equal(1, pool.DetachedCount);
        Assert.Equal(12288, pool.ResidentBytes);
        Assert.Equal(pool.ResidentBytes, ledger.CurrentTrackedBytes);

        var l2New = pool.StoreAndAcquireLease(k2, new TrackingDisposableBitmap(), 16384);
        Assert.Equal(28672, pool.ResidentBytes);
        Assert.Equal(pool.ResidentBytes, ledger.CurrentTrackedBytes);

        l1!.Dispose();
        pool.FlushPendingDisposals();
        Assert.Equal(24576, pool.ResidentBytes);
        Assert.Equal(pool.ResidentBytes, ledger.CurrentTrackedBytes);

        l2!.Dispose();
        pool.FlushPendingDisposals();
        Assert.Equal(16384, pool.ResidentBytes);
        Assert.Equal(pool.ResidentBytes, ledger.CurrentTrackedBytes);

        l2New!.Dispose();
        pool.ClearAll();
        Assert.Equal(0, pool.ResidentBytes);
        Assert.Equal(0, ledger.CurrentTrackedBytes);
    }

    [Fact]
    public void ThumbnailResidencyPool_PressureRecoveryAndTrimToBudget_NeverEvictLeasedBitmaps()
    {
        var timeProvider = new FakeTimeProvider();
        var sensor = new FakeSystemMemorySensor(timeProvider);
        var policy = new MemoryBudgetPolicy { MaxTotalMemoryBytes = 100 * MiB };
        using var tracker = new MemoryBudgetTracker(policy);
        using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, timeProvider: timeProvider);
        using var store = new MultiLevelThumbnailStore(maxResidentBytes: 10 * MiB, ledger: coordinator.Ledger);
        using var registration = coordinator.RegisterRecoveryParticipant(store.CreateRecoveryParticipant());

        var pool = store.ResidencyPool;
        var pinnedBitmaps = new List<TrackingDisposableBitmap>();
        var pinnedLeases = new List<ThumbnailBitmapLease>();
        var unpinnedBitmaps = new List<TrackingDisposableBitmap>();

        try
        {
            for (int i = 0; i < 4; i++)
            {
                var bmp = new TrackingDisposableBitmap();
                var lease = pool.StoreAndAcquireLease(CreateCacheKey($"pinned-{i}", "src.assets"), bmp, 1024);
                Assert.NotNull(lease);
                pinnedBitmaps.Add(bmp);
                pinnedLeases.Add(lease!);
            }

            for (int i = 0; i < 8; i++)
            {
                var bmp = new TrackingDisposableBitmap();
                using var lease = pool.StoreAndAcquireLease(CreateCacheKey($"offscreen-{i}", "src.assets"), bmp, 1024);
                Assert.NotNull(lease);
                unpinnedBitmaps.Add(bmp);
            }

            var trimResult = pool.TrimToBudgetDetailed(targetBytes: 5 * 1024);
            Assert.True(trimResult.EvictedCount >= 7);
            Assert.Equal(4, trimResult.SkippedPinnedCount);
            Assert.All(pinnedBitmaps, b => Assert.Equal(0, b.DisposeCount));

            for (int i = 0; i < 4; i++)
            {
                var bmp = new TrackingDisposableBitmap();
                using var lease = pool.StoreAndAcquireLease(CreateCacheKey($"extra-offscreen-{i}", "src.assets"), bmp, 1024);
                Assert.NotNull(lease);
                unpinnedBitmaps.Add(bmp);
            }

            sensor.SystemMemoryLoadPercent = 95.0;
            var directives = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Critical, directives.PressureLevel);

            pool.FlushPendingDisposals();
            Assert.Equal(4, pool.ResidentCount);
            Assert.Equal(4, pool.PinnedCount);
            Assert.All(pinnedBitmaps, b => Assert.Equal(0, b.DisposeCount));
            Assert.All(unpinnedBitmaps, b => Assert.Equal(1, b.DisposeCount));
        }
        finally
        {
            foreach (var lease in pinnedLeases)
            {
                lease.Dispose();
            }
        }
    }

    [Fact]
    public async Task MultiLevelThumbnailStore_MaterialSharedTextureDecodeAndReverseDependencyInvalidation()
    {
        using var tempDir = new ScopedTempDir("as_mat_shared_");
        using var diskCache = new PersistentThumbnailCache(tempDir.Root);
        using var store = new MultiLevelThumbnailStore(maxResidentBytes: 4 * MiB);
        store.AttachDiskCache(diskCache, ownsDiskCache: false);

        var sf = CreateMinimalSerializedFile("materials.assets");
        var texPixels = CreateSolidRgba(16, 16, r: 220, g: 30, b: 30, a: 255);
        var tex = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(texPixels), pathId: 100, assetsFile: sf);
        sf.AddObject(tex);

        var mat1 = CreateSyntheticMaterial("MatOne", pathId: 201, sf, tex.m_PathID);
        var mat2 = CreateSyntheticMaterial("MatTwo", pathId: 202, sf, tex.m_PathID);
        sf.AddObject(mat1);
        sf.AddObject(mat2);

        string texUid = AssetHandle.BuildUniqueID(sf, tex.m_PathID);
        string mat1Uid = AssetHandle.BuildUniqueID(sf, mat1.m_PathID);
        string mat2Uid = AssetHandle.BuildUniqueID(sf, mat2.m_PathID);

        var mat1Key = CreateCacheKey(mat1Uid, sf.fullName, sideBucket: 96, decoderVersion: ThumbnailDecoderVersions.Material);
        var mat2Key = CreateCacheKey(mat2Uid, sf.fullName, sideBucket: 96, decoderVersion: ThumbnailDecoderVersions.Material);

        var payload1 = AssetGalleryThumbnailCache.DecodeThumbnailPayload(mat1, mat1Key, store);
        Assert.NotNull(payload1.SharedSourceKey);
        Assert.NotNull(payload1.BgraPixels);

        var sharedTexKey = payload1.SharedSourceKey!.Value;
        var png1 = AssetGalleryThumbnailCache.EncodeBgraToFastPng(payload1.BgraPixels, payload1.Width, payload1.Height);
        Assert.NotNull(png1);

        store.PutDecodedPayload(mat1Key, payload1, png1, writeToDisk: true);
        using (var leaseMat1 = store.StoreAndAcquireResidentLease(mat1Key, new TrackingDisposableBitmap(), 1024))
        using (var leaseTex = store.StoreAndAcquireResidentLease(sharedTexKey, new TrackingDisposableBitmap(), 1024))
        {
            Assert.NotNull(leaseMat1);
            Assert.NotNull(leaseTex);
        }

        await store.FlushDiskAsync();

        FillRgbaRect(texPixels, 16, 0, 0, 16, 16, 10, 20, 240, 255);
        var payload2 = AssetGalleryThumbnailCache.DecodeThumbnailPayload(mat2, mat2Key, store);
        Assert.Equal(png1, payload2.CompressedPngBytes);
        store.PutDecodedPayload(mat2Key, payload2, payload2.CompressedPngBytes, writeToDisk: true);
        await store.FlushDiskAsync();

        var dependents = store.GetDependentAssets(texUid);
        Assert.Contains(mat1Uid, dependents);
        Assert.Contains(mat2Uid, dependents);

        Assert.True(store.TryGetMetadata(mat1Key, out _));
        Assert.True(store.TryGetCompressed(sharedTexKey, out _, out _));
        Assert.True(diskCache.TryRead(mat1Key, out _));
        Assert.True(diskCache.TryRead(sharedTexKey, out _));

        store.InvalidateByAsset(texUid);

        Assert.False(store.TryGetMetadata(sharedTexKey, out _));
        Assert.False(store.TryGetMetadata(mat1Key, out _));
        Assert.False(store.TryGetMetadata(mat2Key, out _));
        Assert.False(store.TryGetCompressed(sharedTexKey, out _, out _));
        Assert.False(store.TryGetCompressed(mat1Key, out _, out _));
        Assert.False(store.TryGetCompressed(mat2Key, out _, out _));
        Assert.False(diskCache.TryRead(sharedTexKey, out _));
        Assert.False(diskCache.TryRead(mat1Key, out _));
        Assert.False(diskCache.TryRead(mat2Key, out _));
        Assert.Null(store.TryAcquireResidentLease(sharedTexKey));
        Assert.Null(store.TryAcquireResidentLease(mat1Key));

        long bumpedTexRev = store.BumpAssetRevision(texUid);
        Assert.Equal(1L, bumpedTexRev);
        Assert.Equal(1L, store.GetAssetRevision(mat1Uid));
        Assert.Equal(1L, store.GetAssetRevision(mat2Uid));
    }

    [Fact]
    public async Task GalleryThumbnailScheduler_VisibleRunsBeforePrefetchAndPromotionAvoidsDuplicateDecode()
    {
        using var scheduler = new GalleryThumbnailScheduler(maxConcurrency: 1);
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new List<string>();
        var orderLock = new object();
        int promotedFactoryCalls = 0;

        var blockerTask = scheduler.EnqueueAsync<string>(
            CreateCacheKey("blocker", "s.assets"),
            rowIndex: 0,
            ThumbnailWorkPriority.Visible,
            async ct =>
            {
                blockerStarted.TrySetResult();
                await releaseBlocker.Task.WaitAsync(ct);
                return "blocker";
            });

        await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var prefetch1 = scheduler.EnqueueAsync<string>(
            CreateCacheKey("prefetch-1", "s.assets"),
            rowIndex: 10,
            ThumbnailWorkPriority.Prefetch,
            _ =>
            {
                lock (orderLock) { executionOrder.Add("prefetch-1"); }
                return Task.FromResult<string?>("p1");
            });

        var prefetch2 = scheduler.EnqueueAsync<string>(
            CreateCacheKey("prefetch-2", "s.assets"),
            rowIndex: 11,
            ThumbnailWorkPriority.Prefetch,
            _ =>
            {
                lock (orderLock) { executionOrder.Add("prefetch-2"); }
                return Task.FromResult<string?>("p2");
            });

        var visible1 = scheduler.EnqueueAsync<string>(
            CreateCacheKey("visible-1", "s.assets"),
            rowIndex: 1,
            ThumbnailWorkPriority.Visible,
            _ =>
            {
                lock (orderLock) { executionOrder.Add("visible-1"); }
                return Task.FromResult<string?>("v1");
            });

        var promoteKey = CreateCacheKey("promote-me", "s.assets");
        var promotedDone = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subPrefetch = scheduler.Enqueue(
            promoteKey,
            rowIndex: 12,
            ThumbnailWorkPriority.Prefetch,
            _ =>
            {
                Interlocked.Increment(ref promotedFactoryCalls);
                lock (orderLock) { executionOrder.Add("promoted"); }
                return Task.FromResult<object?>("promoted-result");
            });
        using var subVisible = scheduler.Enqueue(
            promoteKey,
            rowIndex: 2,
            ThumbnailWorkPriority.Visible,
            _ =>
            {
                Interlocked.Increment(ref promotedFactoryCalls);
                return Task.FromResult<object?>("should-not-run");
            },
            onCompleted: result => promotedDone.TrySetResult(result));

        Assert.True(subVisible.Coalesced);
        Assert.Equal(2, scheduler.QueuedPrefetchCount);
        Assert.Equal(2, scheduler.QueuedVisibleCount);

        releaseBlocker.TrySetResult();
        await Task.WhenAll(blockerTask, visible1, prefetch1, prefetch2, promotedDone.Task);

        Assert.Equal(1, Volatile.Read(ref promotedFactoryCalls));
        Assert.Equal("promoted-result", await promotedDone.Task);
        lock (orderLock)
        {
            Assert.Equal(4, executionOrder.Count);
            int idxV1 = executionOrder.IndexOf("visible-1");
            int idxPromoted = executionOrder.IndexOf("promoted");
            int idxP1 = executionOrder.IndexOf("prefetch-1");
            int idxP2 = executionOrder.IndexOf("prefetch-2");
            Assert.True(idxV1 < idxP1 && idxV1 < idxP2);
            Assert.True(idxPromoted < idxP1 && idxPromoted < idxP2);
        }
    }

    [Fact]
    public async Task GalleryThumbnailScheduler_SingleFlightCoalescingAndSubscriberCancellation()
    {
        using var scheduler = new GalleryThumbnailScheduler(maxConcurrency: 2);

        int key1Calls = 0;
        var key1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key1 = CreateCacheKey("single-flight-1", "s.assets");
        var t1a = scheduler.EnqueueAsync<int>(key1, 0, ThumbnailWorkPriority.Visible, async ct =>
        {
            Interlocked.Increment(ref key1Calls);
            key1Started.TrySetResult();
            await key1Release.Task.WaitAsync(ct);
            return 77;
        });
        await key1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var t1b = scheduler.EnqueueAsync<int>(key1, 0, ThumbnailWorkPriority.Visible, _ =>
        {
            Interlocked.Increment(ref key1Calls);
            return Task.FromResult(99);
        });
        key1Release.TrySetResult();
        Assert.Equal(77, await t1a);
        Assert.Equal(77, await t1b);
        Assert.Equal(1, Volatile.Read(ref key1Calls));
        Assert.True(scheduler.CoalescedCount >= 1);

        var key2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key2 = CreateCacheKey("partial-cancel", "s.assets");
        var sub2aCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub2bCompleted = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub2a = scheduler.Enqueue(
            key2,
            1,
            ThumbnailWorkPriority.Visible,
            async ct =>
            {
                key2Started.TrySetResult();
                await key2Release.Task.WaitAsync(ct);
                return "alive";
            },
            onCancelled: () => sub2aCancelled.TrySetResult());
        using var sub2b = scheduler.Enqueue(
            key2,
            1,
            ThumbnailWorkPriority.Visible,
            _ => Task.FromResult<object?>("unused"),
            onCompleted: r => sub2bCompleted.TrySetResult(r));
        await key2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        sub2a.Dispose();
        await sub2aCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        key2Release.TrySetResult();
        Assert.Equal("alive", await sub2bCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var key3Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key3Cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key3 = CreateCacheKey("full-cancel", "s.assets");
        var sub3 = scheduler.Enqueue(
            key3,
            2,
            ThumbnailWorkPriority.Visible,
            async ct =>
            {
                key3Started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    key3Cancelled.TrySetResult();
                    throw;
                }

                return "never";
            });
        await key3Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        sub3.Dispose();
        await key3Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool drained = await WaitUntilAsync(() => scheduler.InFlightCount == 0, TimeSpan.FromSeconds(5));
        Assert.True(drained);

        var reEnqueued = await scheduler.EnqueueAsync<string>(key3, 2, ThumbnailWorkPriority.Visible, _ => Task.FromResult<string?>("retry-ok"));
        Assert.Equal("retry-ok", reEnqueued);
    }

    [Fact]
    public async Task GalleryThumbnailScheduler_ScrollDirectionVelocityFastFlingSettleAndAdaptiveDirectives()
    {
        var settledTcs = new TaskCompletionSource<GalleryScrollTelemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = new GalleryThumbnailScheduler(
            maxConcurrency: 4,
            fastFlingVelocityThresholdPxPerSec: 3500.0,
            settleDelayMs: 30,
            timestampFrequency: 1000L);
        scheduler.ScrollSettled += t => settledTcs.TrySetResult(t);

        _ = scheduler.ReportScroll(0, 5, verticalOffset: 0, viewportHeight: 500, rowHeight: 100, timestampTicks: 0, totalRows: 1000);
        var down = scheduler.ReportScroll(1, 6, verticalOffset: 100, viewportHeight: 500, rowHeight: 100, timestampTicks: 100, totalRows: 1000);
        Assert.Equal(1, down.ScrollDirection);
        Assert.False(down.IsFastFlinging);
        Assert.Equal(7, down.PrefetchStartRow);
        Assert.Equal(10, down.PrefetchEndRow);

        var up = scheduler.ReportScroll(10, 15, verticalOffset: 1000, viewportHeight: 500, rowHeight: 100, timestampTicks: 1000, totalRows: 1000);
        _ = up;
        var upNext = scheduler.ReportScroll(9, 14, verticalOffset: 900, viewportHeight: 500, rowHeight: 100, timestampTicks: 1100, totalRows: 1000);
        Assert.Equal(-1, upNext.ScrollDirection);
        Assert.False(upNext.IsFastFlinging);
        Assert.Equal(5, upNext.PrefetchStartRow);
        Assert.Equal(8, upNext.PrefetchEndRow);

        var fling = scheduler.ReportScroll(19, 24, verticalOffset: 1900, viewportHeight: 500, rowHeight: 100, timestampTicks: 1200, totalRows: 1000);
        Assert.True(fling.IsFastFlinging);
        Assert.Equal(-1, fling.PrefetchStartRow);
        Assert.Equal(-1, fling.PrefetchEndRow);

        var settled = await settledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(settled.IsFastFlinging);
        Assert.False(scheduler.IsFastFlinging);

        var restrictiveDirectives = new MemoryAdaptiveDirectives(
            PressureLevel: MemoryPressureLevel.Critical,
            ActiveActions: MemoryRecoveryAction.ReduceParallelism | MemoryRecoveryAction.ReducePrefetch,
            ParallelismScale: 0.25,
            PrefetchScale: 0.0,
            AllowSpeculativeOperations: false,
            ShouldSpillTemporaryBuffersToDisk: false,
            SuspendSecondaryTasks: true,
            DeferUnnecessaryMaterializations: true,
            EffectiveAdaptiveBudgetBytes: 64 * MiB,
            EffectiveUtilizationRatio: 0.95,
            EvaluatedUtc: DateTimeOffset.UtcNow);
        scheduler.ApplyAdaptiveDirectives(restrictiveDirectives);
        Assert.Equal(1, scheduler.EffectiveConcurrency);
        Assert.Equal(0.0, scheduler.PrefetchScale);

        var suppressedPrefetch = scheduler.ReportScroll(10, 15, verticalOffset: 1000, viewportHeight: 500, rowHeight: 100, timestampTicks: 2000, totalRows: 1000);
        Assert.Equal(-1, suppressedPrefetch.PrefetchStartRow);
        Assert.Equal(-1, suppressedPrefetch.PrefetchEndRow);
    }

    [Fact]
    public async Task GalleryThumbnailScheduler_OutOfWindowVisibleJobInvokesOnCancelled()
    {
        using var scheduler = new GalleryThumbnailScheduler(maxConcurrency: 1);
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outOfWindowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blocker = scheduler.EnqueueAsync<string>(
            CreateCacheKey("window-blocker", "s.assets"),
            rowIndex: 0,
            ThumbnailWorkPriority.Visible,
            async ct =>
            {
                blockerStarted.TrySetResult();
                await releaseBlocker.Task.WaitAsync(ct);
                return "done";
            });
        await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var outOfRangeSub = scheduler.Enqueue(
            CreateCacheKey("out-of-window", "s.assets"),
            rowIndex: 50,
            ThumbnailWorkPriority.Visible,
            _ => Task.FromResult<object?>("should-cancel"),
            onCancelled: () => outOfWindowCancelled.TrySetResult());

        int cancelled = scheduler.UpdateActiveWindows(0, 5, 6, 9);
        Assert.Equal(1, cancelled);
        await outOfWindowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(scheduler.CancelledCount >= 1);

        releaseBlocker.TrySetResult();
        await blocker;
    }

    [Fact]
    public async Task Gallery_250kItems_ContinuousScrollFastFlingTileResizeAndRehydrate_StayBoundedWithZeroLeaks()
    {
        const int totalItems = 250_000;
        var sf = CreateMinimalSerializedFile("gallery_stress.assets");
        var sharedTextures = new Texture2D[32];
        for (int i = 0; i < sharedTextures.Length; i++)
        {
            var pixels = CreateSolidRgba(4, 4, (byte)(20 + i * 7), (byte)(40 + i * 5), (byte)(80 + i * 4), 255);
            sharedTextures[i] = CreateSyntheticTexture(4, 4, TextureFormat.RGBA32, new ResourceReader(pixels), pathId: 1000 + i, assetsFile: sf);
            sf.AddObject(sharedTextures[i]);
        }

        int liveBitmaps = 0;
        void DisposeMockBitmap(object? obj)
        {
            if (obj is TrackingDisposableBitmap bmp && bmp.TryMarkDisposed())
            {
                Interlocked.Decrement(ref liveBitmaps);
            }
        }

        var policy = new MemoryBudgetPolicy
        {
            MaxTotalMemoryBytes = 64 * MiB,
            MaxCpuConcurrency = 4,
            ExtendedCategoryBudgets = new Dictionary<MemoryBudgetCategory, long>
            {
                [MemoryBudgetCategory.Thumbnails] = 8 * MiB
            }
        };
        using var tracker = new MemoryBudgetTracker(policy);
        using var assetsManager = new AssetsManager();
        using var assetList = new AssetListViewModel();
        assetList.SetViewMode(AssetListViewMode.Gallery);
        assetList.VisibleItems.ReplaceWithProvider(
            totalItems,
            index => CreateStressAssetItem(index, sf, sharedTextures[index % sharedTextures.Length]),
            lruCapacity: 256);

        var host = new AssetSelectionHostContext
        {
            GetAssetsManager = () => assetsManager,
            GetAssetListViewModel = () => assetList,
            IsClosingOrClosed = () => false,
            GetPrimarySelectedAsset = () => null,
            GetGalleryAvailableWidth = () => 900.0,
            GetGalleryVisibleRowCount = () => 6,
            PrioritizeUserInteraction = () => { },
            UpdateStatus = _ => { },
            LogError = (_, _) => { },
            EnsureAssetListItemsSource = () => { },
            SyncFilterInputsToViewModel = () => { },
            CaptureSelectionToViewModel = () => { },
            RestoreSelectionFromViewModel = () => { },
            UpdateSortHeaderIndicators = () => { },
            CopyTextToClipboardAsync = _ => Task.FromResult(true),
            ShowOriginalFile = _ => { },
            GetMemoryBudgetTracker = () => tracker,
            CreateBitmapFromBgra = (_, _, _) =>
            {
                Interlocked.Increment(ref liveBitmaps);
                return new TrackingDisposableBitmap();
            },
            DecodeThumbnailBitmap = _ =>
            {
                Interlocked.Increment(ref liveBitmaps);
                return new TrackingDisposableBitmap();
            },
            DisposeThumbnailBitmap = DisposeMockBitmap,
            DisposeBitmapsBatch = batch =>
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    DisposeMockBitmap(batch[i]);
                }
            }
        };

        using var coordinator = new AssetSelectionCoordinator(host, ImmediateUiDispatcher.Instance);
        var galleryRows = coordinator.InitializeGallery(isAssetListTabActive: true);
        var pool = coordinator.ThumbnailStore.ResidencyPool;
        Assert.Equal(totalItems, assetList.VisibleItems.Count);
        Assert.True(galleryRows.Count > 30_000);

        int maxObservedResident = 0;
        var activeWindow = new List<AssetGalleryRowViewModel>();
        for (int startRow = 0; startRow < 1800; startRow += 30)
        {
            for (int i = 0; i < activeWindow.Count; i++)
            {
                coordinator.HandleGalleryRowCleared(activeWindow[i]);
            }
            activeWindow.Clear();

            int endRow = Math.Min(galleryRows.Count - 1, startRow + 5);
            for (int r = startRow; r <= endRow; r++)
            {
                var row = galleryRows[r];
                activeWindow.Add(row);
                coordinator.HandleGalleryRowPrepared(row);
            }

            coordinator.HandleGalleryScrollChanged(startRow, endRow, verticalOffset: startRow * 120.0, viewportHeight: 720.0, rowHeight: 120.0);
            if (startRow % 180 == 0)
            {
                bool windowHydrated = await WaitUntilAsync(
                    () => AllCardsHydrated(activeWindow),
                    TimeSpan.FromSeconds(5));
                Assert.True(windowHydrated, $"Sampled gallery window starting at row {startRow} did not hydrate.");
            }

            int residentCount = pool.ResidentCount;
            if (residentCount > maxObservedResident)
            {
                maxObservedResident = residentCount;
            }
            Assert.True(pool.ResidentBytes <= pool.MaxResidentBytes);
        }

        Assert.InRange(maxObservedResident, 1, 2000);

        var settledTcs = new TaskCompletionSource<GalleryScrollTelemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSettled(GalleryScrollTelemetry telemetry) => settledTcs.TrySetResult(telemetry);
        coordinator.ThumbnailScheduler.ScrollSettled += OnSettled;
        try
        {
            for (int i = 0; i < activeWindow.Count; i++)
            {
                coordinator.HandleGalleryRowCleared(activeWindow[i]);
            }
            activeWindow.Clear();

            int flingStart = 30_000;
            int flingEnd = Math.Min(galleryRows.Count - 1, flingStart + 5);
            coordinator.HandleGalleryScrollChanged(flingStart, flingEnd, verticalOffset: 3_000_000.0, viewportHeight: 720.0, rowHeight: 120.0);
            long afterFirstTick = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() <= afterFirstTick)
            {
                Thread.SpinWait(8);
            }

            coordinator.HandleGalleryScrollChanged(flingStart + 100, Math.Min(galleryRows.Count - 1, flingEnd + 100), verticalOffset: 4_000_000.0, viewportHeight: 720.0, rowHeight: 120.0);
            Assert.True(coordinator.ThumbnailScheduler.IsFastFlinging);
            await settledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(coordinator.ThumbnailScheduler.IsFastFlinging);
        }
        finally
        {
            coordinator.ThumbnailScheduler.ScrollSettled -= OnSettled;
        }

        assetList.SetGalleryTileSize(AssetGalleryTileSize.Large);
        assetList.SetGalleryTileSize(AssetGalleryTileSize.Small);

        const int targetStart = 10;
        const int targetEnd = 14;
        var reenterRows = new List<AssetGalleryRowViewModel>();
        for (int r = targetStart; r <= targetEnd; r++)
        {
            var row = galleryRows[r];
            reenterRows.Add(row);
            coordinator.HandleGalleryRowPrepared(row);
        }
        coordinator.HandleGalleryScrollChanged(targetStart, targetEnd, verticalOffset: targetStart * 100.0, viewportHeight: 500.0, rowHeight: 100.0);

        bool firstHydrated = await WaitUntilAsync(
            () => AllCardsHydrated(reenterRows),
            TimeSpan.FromSeconds(10));
        Assert.True(firstHydrated, "Initial visible rows did not hydrate.");

        for (int i = 0; i < reenterRows.Count; i++)
        {
            coordinator.HandleGalleryRowCleared(reenterRows[i]);
        }
        coordinator.HandleGalleryScrollChanged(500, 504, verticalOffset: 50_000.0, viewportHeight: 500.0, rowHeight: 100.0);
        reenterRows.Clear();

        for (int r = targetStart; r <= targetEnd; r++)
        {
            var row = galleryRows[r];
            reenterRows.Add(row);
            coordinator.HandleGalleryRowPrepared(row);
        }

        coordinator.HandleGalleryScrollChanged(targetStart, targetEnd, verticalOffset: targetStart * 100.0, viewportHeight: 500.0, rowHeight: 100.0);

        bool rehydrated = await WaitUntilAsync(
            () => AllCardsHydrated(reenterRows),
            TimeSpan.FromSeconds(10));
        Assert.True(rehydrated, "Visible rows scrolled out and back must re-hydrate without staying blank.");

        for (int i = 0; i < reenterRows.Count; i++)
        {
            coordinator.HandleGalleryRowCleared(reenterRows[i]);
        }
        reenterRows.Clear();

        coordinator.CancelPendingGalleryDecodes();
        bool workersIdle = await WaitUntilAsync(
            () => coordinator.ActiveBackgroundDecodeCount == 0 && coordinator.ThumbnailScheduler.RunningCount == 0,
            TimeSpan.FromSeconds(5));
        Assert.True(workersIdle, "Gallery decode workers did not drain cleanly.");

        coordinator.Dispose();
        Assert.Equal(0, pool.TotalActiveLeases);
        Assert.Equal(0, pool.ResidentCount);
        Assert.Equal(0, pool.ResidentBytes);
        Assert.Equal(0, Volatile.Read(ref liveBitmaps));

        GC.KeepAlive(sharedTextures);
    }

    private static bool AllCardsHydrated(List<AssetGalleryRowViewModel> rows)
    {
        for (int r = 0; r < rows.Count; r++)
        {
            var cards = rows[r].Cards;
            for (int c = 0; c < cards.Count; c++)
            {
                var card = cards[c];
                if (card.DecodedBitmap == null || card.ResidencyLease is not { IsValid: true })
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static ThumbnailCacheKey CreateCacheKey(
        string assetUniqueId,
        string sourceFileKey,
        int sideBucket = 128,
        int decoderVersion = ThumbnailDecoderVersions.Texture2D,
        long revision = 0)
    {
        return new ThumbnailCacheKey(
            projectKey: "proj-test",
            sourceFileKey: sourceFileKey,
            sourceFingerprint: "fp-test",
            assetUniqueId: assetUniqueId,
            assetRevision: revision,
            targetSideBucket: sideBucket,
            fitMode: ThumbnailFitMode.Contain,
            decoderVersion: decoderVersion,
            transformFlags: ThumbnailTransformFlags.DefaultTexture,
            colorFlags: ThumbnailColorFlags.Default);
    }

    private static string GetBlobFilePath(string cacheRoot, string payloadHashHex)
    {
        string shard = payloadHashHex.Substring(0, 2);
        return Path.Combine(cacheRoot, "blobs", shard, payloadHashHex + ".bin");
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static int GetSpriteThumbCacheCount()
    {
        var cacheLock = SpriteCacheLockField.GetValue(null)!;
        lock (cacheLock)
        {
            var lru = (ICollection)SpriteThumbLruListField.GetValue(null)!;
            var map = (ICollection)SpriteThumbCacheByKeyField.GetValue(null)!;
            Assert.Equal(lru.Count, map.Count);
            return lru.Count;
        }
    }

    private static int GetSpriteThumbInFlightCount()
    {
        var cacheLock = SpriteCacheLockField.GetValue(null)!;
        lock (cacheLock)
        {
            var inFlight = (ICollection)SpriteThumbInFlightField.GetValue(null)!;
            return inFlight.Count;
        }
    }

    private static int GetMaxThumbInFlightWaiters()
    {
        var cacheLock = SpriteCacheLockField.GetValue(null)!;
        lock (cacheLock)
        {
            var inFlight = (IDictionary)SpriteThumbInFlightField.GetValue(null)!;
            int max = 0;
            foreach (var value in inFlight.Values)
            {
                if (value == null)
                {
                    continue;
                }

                var field = value.GetType().GetField("PendingWaiters", BindingFlags.Instance | BindingFlags.Public);
                if (field != null && field.GetValue(value) is int waiters && waiters > max)
                {
                    max = waiters;
                }
            }

            return max;
        }
    }

    private static int ComputeRgba32MipChainBytes(int width, int height, int mipCount)
    {
        int total = 0;
        for (int level = 0; level < mipCount; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            total += mw * mh * 4;
        }

        return total;
    }

    private static byte[] BuildDistinctSolidMipChainRgba32(
        int width,
        int height,
        int mipCount,
        out (byte R, byte G, byte B, byte A)[] colorsByMip)
    {
        colorsByMip = new (byte R, byte G, byte B, byte A)[mipCount];
        var buffer = new byte[ComputeRgba32MipChainBytes(width, height, mipCount)];
        int offset = 0;
        for (int level = 0; level < mipCount; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            int levelBytes = mw * mh * 4;
            byte r = (byte)(15 + level * 21);
            byte g = (byte)(240 - level * 18);
            byte b = (byte)(40 + level * 17);
            colorsByMip[level] = (r, g, b, 255);
            FillRgbaRect(buffer.AsSpan(offset, levelBytes), mw, 0, 0, mw, mh, r, g, b, 255);
            offset += levelBytes;
        }

        return buffer;
    }

    private static byte[] BuildSyntheticYuy2Buffer(int width, int height)
    {
        var data = new byte[width * height * 2];
        for (int i = 0; i < data.Length; i += 2)
        {
            data[i] = (byte)(64 + ((i * 3) & 0x7F));
            data[i + 1] = 128;
        }

        return data;
    }

    private static byte[] ReadBgraPixels(SKBitmap bitmap)
    {
        var pixels = new byte[bitmap.Width * bitmap.Height * 4];
        bitmap.CopyBgraPixelsTo(pixels);
        return pixels;
    }

    private static void AssertPixelRgba(SKBitmap bitmap, int x, int y, byte r, byte g, byte b, byte a)
    {
        var pixels = ReadBgraPixels(bitmap);
        int i = (y * bitmap.Width + x) * 4;
        Assert.Equal(b, pixels[i]);
        Assert.Equal(g, pixels[i + 1]);
        Assert.Equal(r, pixels[i + 2]);
        Assert.Equal(a, pixels[i + 3]);
    }

    private static byte[] CreateSolidRgba(int width, int height, byte r, byte g, byte b, byte a)
    {
        var rgba = new byte[width * height * 4];
        FillRgbaRect(rgba, width, 0, 0, width, height, r, g, b, a);
        return rgba;
    }

    private static void FillRgbaRect(Span<byte> rgba, int width, int x, int y, int w, int h, byte r, byte g, byte b, byte a)
    {
        for (int py = y; py < y + h; py++)
        {
            for (int px = x; px < x + w; px++)
            {
                int i = (py * width + px) * 4;
                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = a;
            }
        }
    }

    private static byte[] CreateDeterministicBytes(int length, int seed)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 29 + seed * 17 + 3) & 0xFF);
        }

        return data;
    }

    private static Texture2D CreateSyntheticTexture(
        int width,
        int height,
        TextureFormat format,
        ResourceReader imageData,
        long pathId,
        SerializedFile? assetsFile = null,
        int mipCount = 1,
        bool mipMap = false)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = $"Tex_{format}_{pathId}";
        tex.m_PathID = pathId;
        tex.assetsFile = assetsFile;
        tex.version = new[] { 2022, 3, 0, 1 };
        tex.platform = BuildTarget.StandaloneWindows64;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = format;
        tex.m_MipCount = mipCount;
        tex.m_MipMap = mipMap;
        tex.m_ImageCount = 1;
        tex.m_ColorSpace = 1;
        tex.image_data = imageData;
        return tex;
    }

    private static Material CreateSyntheticMaterial(string name, long pathId, SerializedFile assetsFile, long mainTexPathId)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = name;
        mat.m_PathID = pathId;
        mat.assetsFile = assetsFile;
        mat.version = new[] { 2022, 3, 0, 1 };
        mat.platform = BuildTarget.StandaloneWindows64;
        mat.m_Shader = new PPtr<Shader>(0, 0, assetsFile);
        mat.m_Parent = new PPtr<Material>(0, 0, assetsFile);
        mat.m_ValidKeywords = Array.Empty<string>();
        mat.m_InvalidKeywords = Array.Empty<string>();
        mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        mat.disabledShaderPasses = Array.Empty<string>();
        mat.m_BuildTextureStacks = Array.Empty<BuildTextureStackReference>();
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = new[]
            {
                new KeyValuePair<string, UnityTexEnv>(
                    "_MainTex",
                    new UnityTexEnv(new PPtr<Texture>(0, mainTexPathId, assetsFile), new Vector2(1f, 1f), Vector2.Zero))
            }
        };
        return mat;
    }

    private static Sprite CreateLinkedSprite(SerializedFile assetsFile, long texturePathId, float x, float y, float w, float h)
    {
        var sprite = (Sprite)RuntimeHelpers.GetUninitializedObject(typeof(Sprite));
        sprite.m_Name = $"Sprite_{texturePathId}_{x}_{y}";
        sprite.assetsFile = assetsFile;
        sprite.m_Rect = CreateRectf(0, 0, w, h);
        sprite.m_PixelsToUnits = 1f;
        sprite.m_Pivot = new Vector2(0f, 0f);
        sprite.m_SpriteAtlas = null;

        var rd = (SpriteRenderData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderData));
        rd.texture = new PPtr<Texture2D>(0, texturePathId, assetsFile);
        rd.textureRect = CreateRectf(x, y, w, h);
        rd.textureRectOffset = Vector2.Zero;
        rd.downscaleMultiplier = 1f;
        rd.settingsRaw = CreateSpriteSettings(0, SpritePackingMode.Rectangle, SpritePackingRotation.None);
        sprite.m_RD = rd;
        return sprite;
    }

    private static Rectf CreateRectf(float x, float y, float w, float h)
    {
        var rect = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
        rect.x = x;
        rect.y = y;
        rect.width = w;
        rect.height = h;
        return rect;
    }

    private static SpriteSettings CreateSpriteSettings(uint packed, SpritePackingMode mode, SpritePackingRotation rotation)
    {
        var settings = (SpriteSettings)RuntimeHelpers.GetUninitializedObject(typeof(SpriteSettings));
        settings.packed = packed;
        settings.packingMode = mode;
        settings.packingRotation = rotation;
        return settings;
    }

    private static SerializedFile CreateMinimalSerializedFile(string fileName)
    {
        byte[] metadata;
        using (var metaMs = new MemoryStream())
        using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            metaBw.Write(Encoding.UTF8.GetBytes("2021.3.16f1"));
            metaBw.Write((byte)0);
            metaBw.Write((int)BuildTarget.StandaloneWindows64);
            metaBw.Write(false);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write((byte)0);
            metaBw.Flush();
            metadata = metaMs.ToArray();
        }

        const int headerSize = 20;
        uint totalSize = (uint)(headerSize + metadata.Length);
        var fullBytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), totalSize);
        fullBytes[16] = 0;
        Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);

        var ms = new MemoryStream(fullBytes);
        var fileReader = new FileReader(fileName, ms);
        return new SerializedFile(fileReader, new AssetsManager());
    }

    private static AssetItem CreateStressAssetItem(int index, SerializedFile sourceFile, Texture2D texture)
    {
        var handle = new AssetHandle
        {
            UniqueID = $"tex#{index:D6}",
            SerializedFileName = sourceFile.fileName,
            OriginalPath = sourceFile.originalPath,
            PathID = index + 1L,
            Type = ClassIDType.Texture2D,
            Name = $"Tex_{index:D6}",
            ByteSize = 64,
            RealObject = texture
        };
        return new AssetItem(handle, index);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(5).ConfigureAwait(false);
        }

        return predicate();
    }

    private sealed class FirstReadBlockingStream : Stream
    {
        private readonly byte[] _data;
        private readonly ManualResetEventSlim _firstReadEntered;
        private readonly ManualResetEventSlim _releaseFirstRead;
        private int _position;
        private int _readCount;

        public FirstReadBlockingStream(byte[] data, ManualResetEventSlim firstReadEntered, ManualResetEventSlim releaseFirstRead)
        {
            _data = data;
            _firstReadEntered = firstReadEntered;
            _releaseFirstRead = releaseFirstRead;
        }

        public int ReadCount => Volatile.Read(ref _readCount);
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => _position = (int)Math.Clamp(value, 0, _data.Length);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Interlocked.Increment(ref _readCount) == 1)
            {
                _firstReadEntered.Set();
                _releaseFirstRead.Wait(TimeSpan.FromSeconds(5));
            }

            int available = Math.Min(count, _data.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            Buffer.BlockCopy(_data, _position, buffer, offset, available);
            _position += available;
            return available;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _data.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = next;
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrackingDisposableBitmap : IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public bool TryMarkDisposed() => Interlocked.Increment(ref _disposeCount) == 1;

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class FakeSystemMemorySensor : ISystemMemorySensor
    {
        private readonly TimeProvider _timeProvider;

        public FakeSystemMemorySensor(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public double SystemMemoryLoadPercent { get; set; } = 25.0;

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null)
        {
            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: 32L * GiB,
                AvailablePhysicalMemoryBytes: 24L * GiB,
                EffectiveProcessMemoryLimitBytes: 32L * GiB,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: SystemMemoryLoadPercent,
                ProcessWorkingSetBytes: 256L * MiB,
                OtherApplicationsMemoryBytes: 4L * GiB,
                AvailableTempDiskBytes: 10L * GiB,
                GpuBudgetBytes: 8L * GiB,
                GpuUsageBytes: 512L * MiB,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: _timeProvider.GetUtcNow());
        }
    }

    private sealed class ScopedTempDir : IDisposable
    {
        public string Root { get; }

        public ScopedTempDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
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

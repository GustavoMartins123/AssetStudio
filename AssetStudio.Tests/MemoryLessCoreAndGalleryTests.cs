#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Media;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MemoryLessCoreAndGalleryTests
{
    [Fact]
    public void TypeTreeCanonicalPool_ScopedToAssetsManager_DeduplicatesZeroAllocAndClearsOnClose()
    {
        // Build a synthetic 2-node TypeTree blob (hasRefTypeHash = true -> 32 bytes/node + UTF-8 string buffer).
        byte[] stringBuf = Encoding.UTF8.GetBytes("GameObject\0m_Root\0CustomField\0");
        byte[] blob = new byte[2 * 32 + stringBuf.Length];

        WriteNode(blob.AsSpan(0, 32), version: 1, level: 0, typeFlags: 0, typeStrOffset: 0, nameStrOffset: 11, byteSize: -1, index: 0, metaFlag: 0, refHash: 111UL);
        WriteNode(blob.AsSpan(32, 32), version: 1, level: 1, typeFlags: 0, typeStrOffset: 0, nameStrOffset: 18, byteSize: 4, index: 1, metaFlag: 0x4000, refHash: 222UL);
        Buffer.BlockCopy(stringBuf, 0, blob, 64, stringBuf.Length);

        using var am = new AssetsManager();
        var pool = am.TypeTreePool;

        var first = pool.GetOrParseBlob(blob, numberOfNodes: 2, stringBufferSize: stringBuf.Length, hasRefTypeHash: true, EndianType.LittleEndian);
        var second = pool.GetOrParseBlob(blob, numberOfNodes: 2, stringBufferSize: stringBuf.Length, hasRefTypeHash: true, EndianType.LittleEndian);

        Assert.Same(first, second);
        Assert.Equal(2, first.Count);
        Assert.Equal("GameObject", first[0].m_Type);
        Assert.Equal("m_Root", first[0].m_Name);
        Assert.Equal("CustomField", first[1].m_Name);
        Assert.Same(first[0].m_Type, first[1].m_Type);
        Assert.Equal(1, pool.CacheHits);
        Assert.Equal(2, pool.SavedNodeAllocations);
        Assert.Equal(stringBuf.Length, pool.SavedStringBufferBytes);

        // Verify .NET 10 AlternateLookup<ReadOnlySpan<char>> InternUtf8 allocates 0 bytes on warm cache hits!
        byte[] utf8Sample = Encoding.UTF8.GetBytes("m_Root");
        _ = pool.InternUtf8(utf8Sample); // warm up
        long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            var interned = pool.InternUtf8(utf8Sample);
            Assert.Same(first[0].m_Name, interned);
        }
        long afterAlloc = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, afterAlloc - beforeAlloc);

        // Closing/clearing the AssetsManager releases 100% of pooled trees and strings immediately.
        am.Clear();
        Assert.Equal(0, pool.PooledTreeCount);
        Assert.Equal(0, pool.InternedStringCount);

        static void WriteNode(
            Span<byte> dst,
            ushort version,
            byte level,
            byte typeFlags,
            uint typeStrOffset,
            uint nameStrOffset,
            int byteSize,
            int index,
            int metaFlag,
            ulong refHash)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(0, 2), version);
            dst[2] = level;
            dst[3] = typeFlags;
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), typeStrOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), nameStrOffset);
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(12, 4), byteSize);
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(16, 4), index);
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(20, 4), metaFlag);
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(24, 8), refHash);
        }
    }

    [Theory]
    [InlineData("2022.3.62f2", 2022, 3, 62, 2, false, false)]
    [InlineData("6000.0.23f1", 6000, 0, 23, 1, false, false)]
    [InlineData("2021.3.16", 2021, 3, 16, 0, false, false)]
    [InlineData("5.6.7p4", 5, 6, 7, 4, true, false)]
    [InlineData("7000.0.0a1", 7000, 0, 0, 1, false, true)]
    [InlineData("2022.3.2t13", 2022, 3, 2, 13, false, false)]
    public void SerializedFile_SetVersion_NoRegexParserMatchesExactExpectedComponents(
        string versionText,
        int v0,
        int v1,
        int v2,
        int v3,
        bool expectedPatch,
        bool expectedAlpha)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.SetVersion(versionText);

        Assert.Equal(versionText, sf.unityVersion);
        Assert.True(sf.version.Length >= 4);
        Assert.Equal(v0, sf.version[0]);
        Assert.Equal(v1, sf.version[1]);
        Assert.Equal(v2, sf.version[2]);
        Assert.Equal(v3, sf.version[3]);
        Assert.NotNull(sf.buildType);
        Assert.Equal(expectedPatch, sf.buildType!.IsPatch);
        Assert.Equal(expectedAlpha, sf.buildType!.IsAlpha);
    }

    [Fact]
    public void UnityFsBlockStream_UsesDirectZeroCopyPathForLargeUncompressedReads()
    {
        const int blockBytes = 256 * 1024;
        var payload = new byte[blockBytes];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        using var backing = new MemoryStream(payload, writable: false);
        var blocks = new[]
        {
            new BundleFile.StorageBlock
            {
                compressedSize = blockBytes,
                uncompressedSize = blockBytes,
                flags = (StorageBlockFlags)CompressionType.None
            }
        };

        using var stream = new UnityFsBlockStream(
            backing,
            ownedDisposable: null,
            sourceBaseOffset: 0,
            blocks,
            compressedOffsets: new[] { 0L },
            uncompressedOffsets: new[] { 0L },
            totalUncompressedSize: blockBytes);

        // Large read (>= 32 KiB) bypasses LRU cache slots cleanly (zero double copy).
        var largeRead = new byte[64 * 1024];
        stream.Position = 4096;
        int nLarge = stream.Read(largeRead.AsSpan());
        Assert.Equal(largeRead.Length, nLarge);
        Assert.Equal(payload.AsSpan(4096, largeRead.Length).ToArray(), largeRead);
        Assert.Equal(largeRead.Length, stream.DirectZeroCopyReadBytes);
        Assert.Equal(0, stream.DecompressedBlockReadCount);

        // Small read (< 32 KiB) uses the pooled LRU segment cache.
        var smallRead = new byte[32];
        stream.Position = 100;
        int nSmall = stream.Read(smallRead.AsSpan());
        Assert.Equal(32, nSmall);
        Assert.Equal(payload.AsSpan(100, 32).ToArray(), smallRead);
        Assert.Equal(1, stream.DecompressedBlockReadCount);
    }

    [Fact]
    public void AssetGalleryThumbnailCache_EnforcesStrictLruCapacityAndEviction()
    {
        var cache = new AssetGalleryThumbnailCache(maxEntries: 8);
        for (int i = 0; i < 8; i++)
        {
            cache.Put($"k{i}", new AssetGalleryThumbnailResult(new byte[] { (byte)i }, $"Sub {i}", null));
        }
        Assert.Equal(8, cache.Count);
        Assert.Equal(0, cache.Evictions);

        // Touch k0 so it becomes MRU; k1 is now the oldest (LRU).
        Assert.True(cache.TryGet("k0", out var hit0));
        Assert.Equal("Sub 0", hit0.Subtitle);

        // Adding k8 must evict k1 (not k0!).
        cache.Put("k8", new AssetGalleryThumbnailResult(new byte[] { 8 }, "Sub 8", null));
        Assert.Equal(8, cache.Count);
        Assert.Equal(1, cache.Evictions);
        Assert.True(cache.TryGet("k0", out _));
        Assert.False(cache.TryGet("k1", out _));
        Assert.True(cache.TryGet("k8", out _));

        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void VirtualAssetGalleryRowList_VirtualizesRowsAndSyncsSelectionAndLayout()
    {
        var items = new List<AssetItem>(25);
        for (int i = 0; i < 25; i++)
        {
            var handle = new AssetHandle
            {
                UniqueID = $"file.assets:{i + 1}",
                PathID = i + 1,
                Name = $"Texture_{i:D2}",
                Type = ClassIDType.Texture2D,
                ByteSize = 1024 * (i + 1)
            };
            items.Add(new AssetItem(handle));
        }

        var virtualList = new VirtualAssetList();
        virtualList.ReplaceBacking(items);

        AssetItem? selected = items[5];
        var rowList = new VirtualAssetGalleryRowList(
            virtualList,
            item => item.Handle?.UniqueID ?? item.PathID.ToString(),
            item => ReferenceEquals(item, selected));

        int resets = 0;
        rowList.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };

        rowList.UpdateLayout(columnsPerRow: 4, cardWidth: 132, thumbHeight: 84);
        Assert.Equal(7, rowList.Count); // ceil(25 / 4)
        Assert.Equal(4, rowList[0].Cards.Count);
        Assert.Single(rowList[6].Cards);
        Assert.Equal("Texture_24", rowList[6].Cards[0].DisplayName);
        Assert.Equal("TEX", rowList[0].Cards[0].TypeBadge);
        Assert.True(rowList[1].Cards[1].IsSelected); // index 5 = row 1, col 1

        // Switching selection updates materialized cards immediately.
        selected = items[0];
        rowList.SyncSelectionStates();
        Assert.True(rowList[0].Cards[0].IsSelected);
        Assert.False(rowList[1].Cards[1].IsSelected);

        // Changing columns recomputes virtual row count cleanly.
        rowList.UpdateLayout(columnsPerRow: 3, cardWidth: 104, thumbHeight: 64);
        Assert.Equal(9, rowList.Count); // ceil(25 / 3)
        Assert.True(resets >= 2);

        // Verify pure-MVVM hydration updates PNG bytes, swatch hex, and subtitle with zero Avalonia types in ViewModels.
        var card = rowList[0].Cards[0];
        Assert.False(card.HasThumbnail);
        Assert.False(card.HasSwatch);
        Assert.True(card.ShowPlaceholderBadge);
        Assert.Equal("#2E7D9E", card.TypeAccentHex);

        card.ApplyHydratedThumbnail(null, "Material • Lit", "#4DA3FF");
        Assert.False(card.HasThumbnail);
        Assert.True(card.HasSwatch);
        Assert.True(card.ShowPlaceholderBadge);
        Assert.Equal("#4DA3FF", card.SwatchHex);
        Assert.Equal("Material • Lit", card.Subtitle);

        var pngStub = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        card.ApplyHydratedThumbnail(pngStub, "512×512 • BC7", null);
        Assert.Same(pngStub, card.ThumbnailPngBytes);
        Assert.True(card.HasThumbnail);
        Assert.False(card.HasSwatch);
        Assert.False(card.ShowPlaceholderBadge);
        Assert.Equal("512×512 • BC7", card.Subtitle);

        int visitedCards = 0;
        rowList.ForEachMaterializedCard(_ => visitedCards++);
        Assert.True(visitedCards >= 3);

        rowList.Detach();
    }

    [Fact]
    public void VisualLinkedTextureCardAndGalleryConverters_RemainPureMvvmAndConvertUiValuesCleanly()
    {
        var texRef = new AssetReferenceItem
        {
            Name = "Hero_Albedo",
            AssetUniqueId = "shared.assets:42",
            AssetType = ClassIDType.Texture2D,
            PathId = 42
        };
        var item = new VisualLinkedTextureItem
        {
            TextureReference = texRef,
            TextureName = "Hero_Albedo",
            SlotLabel = "_MainTex",
            OwnerMaterialName = "HeroMat",
            ResolutionText = "1024×1024"
        };
        using var card = new VisualLinkedTextureCardViewModel(item);

        Assert.True(card.IsNavigable);
        Assert.False(card.HasThumbnail);
        Assert.Null(card.ThumbnailPngBytes);
        Assert.Equal("HeroMat • 1024×1024", card.MetaLine);

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        card.SetThumbnail(pngBytes, "2048×2048");
        Assert.True(card.HasThumbnail);
        Assert.Same(pngBytes, card.ThumbnailPngBytes);
        Assert.Equal("2048×2048", card.ResolutionText);
        Assert.Equal("HeroMat • 2048×2048", card.MetaLine);

        card.ClearThumbnail();
        Assert.False(card.HasThumbnail);
        Assert.Null(card.ThumbnailPngBytes);

        // Verify View-layer converters handle hex brushes, selection state, and empty byte arrays cleanly.
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Null(PngBytesToBitmapConverter.Instance.Convert(null, typeof(object), null, culture));
        Assert.Null(PngBytesToBitmapConverter.Instance.Convert(Array.Empty<byte>(), typeof(object), null, culture));

        var accentBrush1 = Assert.IsAssignableFrom<ISolidColorBrush>(
            HexColorToBrushConverter.Instance.Convert("#2E7D9E", typeof(IBrush), null, culture));
        var accentBrush2 = Assert.IsAssignableFrom<ISolidColorBrush>(
            HexColorToBrushConverter.Instance.Convert("#2e7d9e", typeof(IBrush), null, culture));
        Assert.Same(accentBrush1, accentBrush2);
        Assert.Equal(global::Avalonia.Media.Color.Parse("#2E7D9E"), accentBrush1.Color);
        Assert.Null(HexColorToBrushConverter.Instance.Convert(null, typeof(IBrush), null, culture));

        var selectedThickness = Assert.IsType<Thickness>(
            BoolToSelectionBorderThicknessConverter.Instance.Convert(true, typeof(Thickness), null, culture));
        var defaultThickness = Assert.IsType<Thickness>(
            BoolToSelectionBorderThicknessConverter.Instance.Convert(false, typeof(Thickness), null, culture));
        Assert.Equal(new Thickness(2), selectedThickness);
        Assert.Equal(new Thickness(1), defaultThickness);

        var selectedBrush = Assert.IsAssignableFrom<ISolidColorBrush>(
            BoolToSelectionBorderBrushConverter.Instance.Convert(true, typeof(IBrush), null, culture));
        var defaultBrush = Assert.IsAssignableFrom<ISolidColorBrush>(
            BoolToSelectionBorderBrushConverter.Instance.Convert(false, typeof(IBrush), null, culture));
        Assert.Equal(global::Avalonia.Media.Color.Parse("#4DA3FF"), selectedBrush.Color);
        Assert.Equal(global::Avalonia.Media.Color.Parse("#3A404B"), defaultBrush.Color);
    }

    [Fact]
    public void AssetListViewModel_TogglesGalleryViewAndTileSizesCleanly()
    {
        var vm = new AssetListViewModel();
        Assert.True(vm.IsTableViewMode);
        Assert.False(vm.IsGalleryViewMode);
        Assert.Equal(AssetGalleryTileSize.Medium, vm.GalleryTileSize);

        vm.SetViewMode(AssetListViewMode.Gallery);
        Assert.False(vm.IsTableViewMode);
        Assert.True(vm.IsGalleryViewMode);

        vm.SetGalleryTileSize(AssetGalleryTileSize.Large);
        Assert.True(vm.IsGalleryTileLarge);
        Assert.Equal(164.0, vm.GalleryCardWidth);
        Assert.Equal(112.0, vm.GalleryThumbHeight);

        vm.SetGalleryTileSize(AssetGalleryTileSize.Small);
        Assert.True(vm.IsGalleryTileSmall);
        Assert.Equal(104.0, vm.GalleryCardWidth);
        Assert.Equal(64.0, vm.GalleryThumbHeight);
    }
}

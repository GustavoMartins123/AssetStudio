#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Editing;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class AssetEditingAndRepackingTests
{
    private const string Fixture60003Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const string Fixture60005Entry = "CAB-5976fa93cd5840156543c9067460ab4e";

    private static string Fixture60003Bundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.3", "fixture", "StandaloneWindows64", "lz4", "fixture");

    private static string Fixture60005Bundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "fixture", "StandaloneWindows64", "lz4", "fixture");

    private static string Fixture60005RawBundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "fixture", "StandaloneWindows64", "raw-notypetree", "fixture");

    private static string Fixture60005PlayerAssets => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "player-mono", "sharedassets0.assets");

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void BundleTextAssetEditor_RepacksUnity60003And60005WithCompressionAndPreservesOtherAssets(UnityFsCompressionMode compression)
    {
        var temp = Directory.CreateTempSubdirectory("as-repack-text-");
        try
        {
            foreach (var (bundlePath, entryName, textPathId) in new[]
            {
                (Fixture60003Bundle, Fixture60003Entry, 2639920777864570373L),
                (Fixture60005Bundle, Fixture60005Entry, 6536223139857824099L)
            })
            {
                Assert.True(File.Exists(bundlePath), $"Missing fixture: {bundlePath}");
                string outUncompressed = Path.Combine(temp.FullName, $"uncomp_{textPathId}.bundle");
                string outCompressed = Path.Combine(temp.FullName, $"comp_{compression}_{textPathId}.bundle");
                byte[] replacement = Encoding.UTF8.GetBytes("Repacked verified payload " + new string('A', 2048));

                var rawRes = BundleTextAssetEditor.WriteRepackedCopy(
                    bundlePath, entryName, textPathId, replacement, outUncompressed, UnityFsCompressionMode.None);
                var modeRes = compression == UnityFsCompressionMode.None
                    ? rawRes
                    : BundleTextAssetEditor.WriteRepackedCopy(
                        bundlePath, entryName, textPathId, replacement, outCompressed, compression);

                string verifyPath = compression == UnityFsCompressionMode.None ? outUncompressed : outCompressed;
                if (compression != UnityFsCompressionMode.None)
                {
                    Assert.True(modeRes.CompressedFileSize < rawRes.CompressedFileSize,
                        $"Expected {compression} size ({modeRes.CompressedFileSize}) < uncompressed size ({rawRes.CompressedFileSize}).");
                }

                // Verify BundleFile header compression flags and full read-back
                using (var fs = File.OpenRead(verifyPath))
                using (var fr = new FileReader(verifyPath, fs))
                {
                    var bf = new BundleFile(fr);
                    var flagMask = bf.m_Header.flags & ArchiveFlags.CompressionTypeMask;
                    Assert.Equal(compression switch
                    {
                        UnityFsCompressionMode.None => ArchiveFlags.CompressionTypeMask & (ArchiveFlags)CompressionType.None,
                        UnityFsCompressionMode.Lz4 => (ArchiveFlags)CompressionType.Lz4,
                        UnityFsCompressionMode.Lz4HC => (ArchiveFlags)CompressionType.Lz4HC,
                        _ => throw new ArgumentOutOfRangeException()
                    }, flagMask);
                }

                using var am = new AssetsManager();
                am.LoadFiles(verifyPath);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(43, sf.Objects.Count);
                var textAsset = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId);
                Assert.Equal(replacement, textAsset.m_Script);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Texture2DEditor_ReplacesInlineTextureWithMipmapsAndExactPixelRoundTripInUnity60003And60005Bundles()
    {
        var temp = Directory.CreateTempSubdirectory("as-tex-inline-");
        try
        {
            // Create a 16x16 PNG with distinct top/bottom colors and partial alpha to prove vertical orientation + alpha preservation
            string pngPath = Path.Combine(temp.FullName, "replacement_16x16.png");
            byte[] expectedTopLeftRgba = [240, 20, 40, 255];
            byte[] expectedBottomRightRgba = [15, 180, 230, 128];
            WriteTestPng(pngPath, 16, 16, (x, y) =>
                (x < 8 && y < 8) ? expectedTopLeftRgba :
                (x >= 8 && y >= 8) ? expectedBottomRightRgba :
                [60, 200, 90, 200]);

            var spec = Texture2DImageLoader.LoadFromImageFile(pngPath, generateMipmaps: true, writeToStreamedResS: false);
            Assert.Equal(16, spec.Width);
            Assert.Equal(16, spec.Height);
            Assert.Equal(TextureFormat.RGBA32, spec.Format);
            Assert.Equal(5, spec.MipCount); // 16 -> 8 -> 4 -> 2 -> 1
            Assert.Equal((16 * 16 + 8 * 8 + 4 * 4 + 2 * 2 + 1) * 4, spec.ImageData.Length);

            foreach (var (bundlePath, entryName, texPathId, compression) in new[]
            {
                (Fixture60003Bundle, Fixture60003Entry, -4160750700218120587L, UnityFsCompressionMode.Lz4HC), // tex_bc7 -> RGBA32
                (Fixture60005Bundle, Fixture60005Entry, 5246637078146430652L, UnityFsCompressionMode.Lz4)     // tex_mips -> RGBA32
            })
            {
                byte[] sourceBefore = File.ReadAllBytes(bundlePath);
                string outBundle = Path.Combine(temp.FullName, $"edited_{texPathId}.bundle");

                var res = Texture2DEditor.WriteBundleEditedCopy(bundlePath, entryName, texPathId, spec, outBundle, compression);
                Assert.Equal(16, res.Width);
                Assert.Equal(16, res.Height);
                Assert.Equal(TextureFormat.RGBA32, res.Format);
                Assert.Equal(5, res.MipCount);
                Assert.False(res.IsStreamed);
                Assert.Equal(sourceBefore, File.ReadAllBytes(bundlePath));

                using var am = new AssetsManager();
                am.LoadFiles(outBundle);
                var sf = Assert.Single(am.assetsFileList);
                var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId);
                Assert.Equal(16, tex.m_Width);
                Assert.Equal(16, tex.m_Height);
                Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);
                Assert.Equal(5, tex.m_MipCount);
                Assert.Equal(spec.ImageData, tex.image_data.GetData());

                // Decode back via ConvertToImage(flip: true) and verify exact pixel colors & alpha
                using var decoded = tex.ConvertToImage(flip: true);
                Assert.NotNull(decoded);
                var topLeft = decoded!.GetPixel(0, 0);
                Assert.Equal(expectedTopLeftRgba[0], topLeft.Red);
                Assert.Equal(expectedTopLeftRgba[1], topLeft.Green);
                Assert.Equal(expectedTopLeftRgba[2], topLeft.Blue);
                Assert.Equal(expectedTopLeftRgba[3], topLeft.Alpha);

                var bottomRight = decoded.GetPixel(15, 15);
                Assert.Equal(expectedBottomRightRgba[0], bottomRight.Red);
                Assert.Equal(expectedBottomRightRgba[1], bottomRight.Green);
                Assert.Equal(expectedBottomRightRgba[2], bottomRight.Blue);
                Assert.Equal(expectedBottomRightRgba[3], bottomRight.Alpha);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Texture2DEditor_ReplacesStreamedResSInBundleAndStandaloneAssetsWhilePreservingSiblingTextures()
    {
        var temp = Directory.CreateTempSubdirectory("as-tex-ress-");
        try
        {
            byte[] rgba8x8 = new byte[8 * 8 * 4];
            for (int i = 0; i < rgba8x8.Length; i += 4)
            {
                rgba8x8[i + 0] = 33;
                rgba8x8[i + 1] = 144;
                rgba8x8[i + 2] = 222;
                rgba8x8[i + 3] = 255;
            }
            var streamedSpec = Texture2DReplacementSpec.FromRgba32(8, 8, rgba8x8, generateMipmaps: true, writeToStreamedResS: true);

            // 1. UnityFS bundle with bundle-internal .resS entry + LZ4HC repacking
            const long targetTexId = -3945229536420818757L; // tex_rgba32
            const long siblingTexId = 5388044490706496L;    // tex_dxt5
            byte[] originalSiblingBytes;
            using (var origAm = new AssetsManager())
            {
                origAm.LoadFiles(Fixture60003Bundle);
                originalSiblingBytes = origAm.assetsFileList[0].Objects.OfType<Texture2D>()
                    .Single(t => t.m_PathID == siblingTexId).image_data.GetData();
            }

            string bundleOut = Path.Combine(temp.FullName, "streamed_bundle.bundle");
            var bundleRes = Texture2DEditor.WriteBundleEditedCopy(
                Fixture60003Bundle, Fixture60003Entry, targetTexId, streamedSpec, bundleOut, UnityFsCompressionMode.Lz4HC);
            Assert.True(bundleRes.IsStreamed);
            Assert.NotNull(bundleRes.SidecarResSPath);

            using (var checkAm = new AssetsManager())
            {
                checkAm.LoadFiles(bundleOut);
                var sf = Assert.Single(checkAm.assetsFileList);
                var edited = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == targetTexId);
                var sibling = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == siblingTexId);
                Assert.NotNull(edited.m_StreamData);
                Assert.StartsWith("archive:/", edited.m_StreamData!.path, StringComparison.OrdinalIgnoreCase);
                Assert.Equal((uint)streamedSpec.ImageData.Length, edited.m_StreamData.size);
                Assert.Equal(streamedSpec.ImageData, edited.image_data.GetData());
                Assert.Equal(originalSiblingBytes, sibling.image_data.GetData());
            }

            // 2. Standalone format-23 sharedassets0.assets + sharedassets0.assets.resS (Unity 6000.5 player-mono)
            Assert.True(File.Exists(Fixture60005PlayerAssets), $"Missing fixture: {Fixture60005PlayerAssets}");
            byte[] originalPlayerSiblingBytes;
            using (var origPlayer = new AssetsManager())
            {
                origPlayer.LoadFiles(Fixture60005PlayerAssets);
                originalPlayerSiblingBytes = origPlayer.assetsFileList[0].Objects.OfType<Texture2D>()
                    .Single(t => t.m_PathID == 5L).image_data.GetData();
            }

            string standaloneOutDir = Path.Combine(temp.FullName, "standalone_streamed");
            Directory.CreateDirectory(standaloneOutDir);
            string standaloneOut = Path.Combine(standaloneOutDir, "sharedassets0.assets");
            var standaloneRes = Texture2DEditor.WriteStandaloneEditedCopy(
                Fixture60005PlayerAssets, 6L, streamedSpec, standaloneOut);
            Assert.True(standaloneRes.IsStreamed);
            Assert.NotNull(standaloneRes.SidecarResSPath);
            Assert.True(File.Exists(standaloneRes.SidecarResSPath!));

            using (var checkPlayer = new AssetsManager())
            {
                checkPlayer.LoadFiles(standaloneOut);
                var sf = Assert.Single(checkPlayer.assetsFileList);
                var edited = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 6L);
                var sibling = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 5L);
                Assert.Equal(streamedSpec.ImageData, edited.image_data.GetData());
                Assert.Equal(originalPlayerSiblingBytes, sibling.image_data.GetData());
            }

            // 3. Standalone inline replacement (writeToStreamedResS: false)
            var inlineSpec = Texture2DReplacementSpec.FromRgba32(8, 8, rgba8x8, generateMipmaps: false, writeToStreamedResS: false);
            string standaloneInlineOut = Path.Combine(temp.FullName, "sharedassets0_inline.assets");
            var inlineRes = Texture2DEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 6L, inlineSpec, standaloneInlineOut);
            Assert.False(inlineRes.IsStreamed);
            Assert.Null(inlineRes.SidecarResSPath);
            using (var checkInline = new AssetsManager())
            {
                checkInline.LoadFiles(standaloneInlineOut);
                var edited = checkInline.assetsFileList[0].Objects.OfType<Texture2D>().Single(t => t.m_PathID == 6L);
                Assert.Equal(inlineSpec.ImageData, edited.image_data.GetData());
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Texture2DEditor_ReplacesTextureInStrippedNoTypeTreeUnity60005Bundle()
    {
        Assert.True(File.Exists(Fixture60005RawBundle), $"Missing fixture: {Fixture60005RawBundle}");

        string entryName;
        long texPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005RawBundle);
            var sf = Assert.Single(am.assetsFileList);
            Assert.DoesNotContain(sf.m_Types, t => t.m_Type?.m_Nodes.Count > 0);
            entryName = sf.fileName;
            texPathId = sf.Objects.OfType<Texture2D>().First(t => t.m_Name == "tex_rgba32").m_PathID;
        }

        var temp = Directory.CreateTempSubdirectory("as-tex-notypetree-");
        try
        {
            byte[] pixels = Enumerable.Repeat((byte)0xAB, 4 * 4 * 4).ToArray();
            var spec = Texture2DReplacementSpec.FromRgba32(4, 4, pixels, generateMipmaps: false, writeToStreamedResS: false);
            string outBundle = Path.Combine(temp.FullName, "edited_raw.bundle");

            var res = Texture2DEditor.WriteBundleEditedCopy(Fixture60005RawBundle, entryName, texPathId, spec, outBundle, UnityFsCompressionMode.Lz4HC);
            Assert.Equal(4, res.Width);
            Assert.Equal(4, res.Height);
            Assert.Equal(TextureFormat.RGBA32, res.Format);

            using var verifyAm = new AssetsManager();
            verifyAm.LoadFiles(outBundle);
            var tex = verifyAm.assetsFileList[0].Objects.OfType<Texture2D>().Single(t => t.m_PathID == texPathId);
            Assert.Equal(4, tex.m_Width);
            Assert.Equal(4, tex.m_Height);
            Assert.Equal(spec.ImageData, tex.image_data.GetData());

            // Safety checks: non-Texture2D rejected, overwriting rejected
            long textId = verifyAm.assetsFileList[0].Objects.OfType<TextAsset>().First().m_PathID;
            Assert.Throws<InvalidDataException>(() =>
                Texture2DEditor.WriteBundleEditedCopy(Fixture60005RawBundle, entryName, textId, spec, Path.Combine(temp.FullName, "bad.bundle")));
            Assert.Throws<IOException>(() =>
                Texture2DEditor.WriteBundleEditedCopy(Fixture60005RawBundle, entryName, texPathId, spec, outBundle));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void MonoBehaviourFieldEditor_PatchesScalarsStringsNestedStructsAndArraysInUnity60003And60005Bundles()
    {
        var temp = Directory.CreateTempSubdirectory("as-mb-edit-");
        try
        {
            var complexPatches = new MonoBehaviourFieldPatch[]
            {
                new("intValue", "999"),
                new("floatValue", "12.5"),
                new("doubleValue", "2.75"),
                new("longValue", "9876543210123"),
                new("flag", "0"),
                new("smallByte", "42"),
                new("text", "verified longer UTF-8 replacement string: alpha-beta-gamma"),
                new("vec.y", "42.25"),
                new("names[0]", "expanded_first_name"),
                new("names[1]", "z"),
                new("nested.id", "777"),
                new("nested.pos.x", "99.5"),
                new("nested.tag", "patched_nested_tag"),
                new("nestedArray[1].id", "202"),
                new("nestedArray[1].tag", "patched_second_item")
            };

            foreach (var (bundlePath, entryName, mbPathId, compression) in new[]
            {
                (Fixture60003Bundle, Fixture60003Entry, -4778779971266212079L, UnityFsCompressionMode.Lz4HC),
                (Fixture60005Bundle, Fixture60005Entry, 2257676177298787208L, UnityFsCompressionMode.Lz4)
            })
            {
                string outBundle = Path.Combine(temp.FullName, $"mb_{mbPathId}.bundle");
                var res = MonoBehaviourFieldEditor.WriteBundleEditedCopy(
                    bundlePath, entryName, mbPathId, complexPatches, outBundle, compression);
                Assert.Equal(complexPatches.Length, res.PatchedFieldCount);
                Assert.NotNull(res.BundleRepackResult);

                using var am = new AssetsManager();
                am.LoadFiles(outBundle);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(43, sf.Objects.Count);

                var mb = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == mbPathId);
                var tree = mb.ToType();
                Assert.NotNull(tree);

                Assert.Equal(999, Convert.ToInt32(tree!["intValue"], CultureInfo.InvariantCulture));
                Assert.Equal(12.5f, Convert.ToSingle(tree["floatValue"], CultureInfo.InvariantCulture));
                Assert.Equal(2.75d, Convert.ToDouble(tree["doubleValue"], CultureInfo.InvariantCulture));
                Assert.Equal(9876543210123L, Convert.ToInt64(tree["longValue"], CultureInfo.InvariantCulture));
                Assert.Equal((byte)0, Convert.ToByte(tree["flag"], CultureInfo.InvariantCulture));
                Assert.Equal((byte)42, Convert.ToByte(tree["smallByte"], CultureInfo.InvariantCulture));
                Assert.Equal("verified longer UTF-8 replacement string: alpha-beta-gamma", tree["text"]);

                var vec = Assert.IsType<OrderedDictionary>(tree["vec"]);
                Assert.Equal(1.0f, Convert.ToSingle(vec["x"], CultureInfo.InvariantCulture)); // untouched
                Assert.Equal(42.25f, Convert.ToSingle(vec["y"], CultureInfo.InvariantCulture));
                Assert.Equal(3.0f, Convert.ToSingle(vec["z"], CultureInfo.InvariantCulture)); // untouched

                var names = Assert.IsAssignableFrom<IList>(tree["names"]);
                Assert.Equal("expanded_first_name", names[0]);
                Assert.Equal("z", names[1]);

                var nested = Assert.IsType<OrderedDictionary>(tree["nested"]);
                Assert.Equal(777, Convert.ToInt32(nested["id"], CultureInfo.InvariantCulture));
                Assert.Equal("patched_nested_tag", nested["tag"]);
                var nestedPos = Assert.IsType<OrderedDictionary>(nested["pos"]);
                Assert.Equal(99.5f, Convert.ToSingle(nestedPos["x"], CultureInfo.InvariantCulture));
                Assert.Equal(5.0f, Convert.ToSingle(nestedPos["y"], CultureInfo.InvariantCulture)); // untouched

                var nestedArray = Assert.IsAssignableFrom<IList>(tree["nestedArray"]);
                var item0 = Assert.IsType<OrderedDictionary>(nestedArray[0]);
                var item1 = Assert.IsType<OrderedDictionary>(nestedArray[1]);
                Assert.Equal("one", item0["tag"]); // untouched
                Assert.Equal(202, Convert.ToInt32(item1["id"], CultureInfo.InvariantCulture));
                Assert.Equal("patched_second_item", item1["tag"]);

                // Verify trailing ManagedReferencesRegistry survived verbatim
                var refs = Assert.IsType<OrderedDictionary>(tree["references"]);
                var refIds = Assert.IsAssignableFrom<IList>(refs["RefIds"]);
                Assert.Equal(4, refIds.Count);
            }

            // Also patch primitive int array element on fixture_data (Unity 6000.3)
            string dataOut = Path.Combine(temp.FullName, "mb_fixture_data.bundle");
            MonoBehaviourFieldEditor.WriteBundleEditedCopy(
                Fixture60003Bundle,
                Fixture60003Entry,
                3872089921780399709L,
                new MonoBehaviourFieldPatch[]
                {
                    new("numbers[1]", "600"),
                    new("title", "patched_fixture_title")
                },
                dataOut,
                UnityFsCompressionMode.Lz4HC);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(dataOut);
                var mb = am.assetsFileList[0].Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == 3872089921780399709L);
                var tree = mb.ToType()!;
                var nums = Assert.IsAssignableFrom<IList>(tree["numbers"]);
                Assert.Equal(5, Convert.ToInt32(nums[0], CultureInfo.InvariantCulture));
                Assert.Equal(600, Convert.ToInt32(nums[1], CultureInfo.InvariantCulture));
                Assert.Equal(7, Convert.ToInt32(nums[2], CultureInfo.InvariantCulture));
                Assert.Equal("patched_fixture_title", tree["title"]);
            }

            // Missing field path fails cleanly without leaving partial output
            string failedOut = Path.Combine(temp.FullName, "mb_failed.bundle");
            Assert.Throws<InvalidDataException>(() => MonoBehaviourFieldEditor.WriteBundleEditedCopy(
                Fixture60003Bundle,
                Fixture60003Entry,
                3872089921780399709L,
                new[] { new MonoBehaviourFieldPatch("doesNotExist", "123") },
                failedOut));
            Assert.False(File.Exists(failedOut));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AddressablesCatalogUpdater_UpdatesCrcAndBundleSizeInCatalogJsonAndCatalogBin()
    {
        var temp = Directory.CreateTempSubdirectory("as-catalog-update-");
        try
        {
            string repackedBundle = Path.Combine(temp.FullName, "fixture");
            BundleTextAssetEditor.WriteRepackedCopy(
                Fixture60003Bundle,
                Fixture60003Entry,
                2639920777864570373L,
                "catalog test payload"u8.ToArray(),
                repackedBundle,
                UnityFsCompressionMode.Lz4HC);

            uint expectedCrc = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(repackedBundle);
            long expectedSize = new FileInfo(repackedBundle).Length;
            Assert.NotEqual(0u, expectedCrc);
            Assert.True(expectedSize > 0);

            // 1. catalog.json (Addressables v1)
            string srcJsonPath = Path.Combine(temp.FullName, "catalog.json");
            string outJsonPath = Path.Combine(temp.FullName, "updated_catalog.json");
            string originalJson = BuildCatalogJsonForTest(
                ("fixture", "cab_fixture", 11111u, 2222L),
                ("other.bundle", "cab_other", 99999u, 8888L));
            File.WriteAllText(srcJsonPath, originalJson, Encoding.UTF8);

            var jsonResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(srcJsonPath, repackedBundle, outJsonPath);
            Assert.Equal("json", jsonResult.CatalogFormat);
            Assert.Equal(1, jsonResult.UpdatedEntryCount);
            Assert.Equal(expectedCrc, jsonResult.NewCrc32);
            Assert.Equal(expectedSize, jsonResult.NewBundleSize);
            Assert.True(File.Exists(jsonResult.BackupCatalogPath));
            Assert.Equal(File.ReadAllBytes(srcJsonPath), File.ReadAllBytes(jsonResult.BackupCatalogPath));

            Assert.True(AddressablesCatalogDependencyResolver.TryParseJsonCatalog(outJsonPath, out var parsedJson));
            Assert.NotNull(parsedJson);
            var updatedJsonNode = parsedJson!.Bundles.Single(b => b.BundleFileName == "fixture");
            var untouchedJsonNode = parsedJson.Bundles.Single(b => b.BundleFileName == "other.bundle");
            Assert.Equal(expectedCrc.ToString(CultureInfo.InvariantCulture), updatedJsonNode.Crc);
            Assert.Equal("99999", untouchedJsonNode.Crc);

            // Verify m_BundleSize inside updated m_ExtraDataString JSON payload
            using (var doc = JsonDocument.Parse(File.ReadAllText(outJsonPath)))
            {
                byte[] extra = Convert.FromBase64String(doc.RootElement.GetProperty("m_ExtraDataString").GetString()!);
                string extraUtf16 = Encoding.Unicode.GetString(extra);
                Assert.Contains($"\"m_BundleSize\":{expectedSize}", extraUtf16);
                Assert.Contains($"\"m_Crc\":{expectedCrc}", extraUtf16);
                Assert.Contains("\"m_BundleSize\":8888", extraUtf16);
            }

            // 2. catalog.bin (Addressables v2 binary)
            string srcBinPath = Path.Combine(temp.FullName, "catalog.bin");
            string outBinPath = Path.Combine(temp.FullName, "updated_catalog.bin");
            byte[] originalBin = BuildCatalogBinForTest(
                out int fixtureDataOffset,
                out int otherDataOffset,
                ("fixture", "cab_fixture", 11111u, 2222u),
                ("other.bundle", "cab_other", 99999u, 8888u));
            File.WriteAllBytes(srcBinPath, originalBin);

            var binResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(srcBinPath, repackedBundle, outBinPath);
            Assert.Equal("bin", binResult.CatalogFormat);
            Assert.Equal(1, binResult.UpdatedEntryCount);
            Assert.Equal(expectedCrc, binResult.NewCrc32);
            Assert.Equal(expectedSize, binResult.NewBundleSize);
            Assert.Equal(originalBin, File.ReadAllBytes(binResult.BackupCatalogPath));

            Assert.True(AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(outBinPath, out var parsedBin));
            Assert.NotNull(parsedBin);
            Assert.Equal(expectedCrc.ToString(CultureInfo.InvariantCulture),
                parsedBin!.Bundles.Single(b => b.BundleFileName == "fixture").Crc);
            Assert.Equal("99999",
                parsedBin.Bundles.Single(b => b.BundleFileName == "other.bundle").Crc);

            // Verify exact uint32 CRC + bundleSize fields in binary catalog
            byte[] updatedBinBytes = File.ReadAllBytes(outBinPath);
            Assert.Equal(expectedCrc, BinaryPrimitives.ReadUInt32LittleEndian(updatedBinBytes.AsSpan(fixtureDataOffset + 8, 4)));
            Assert.Equal((uint)expectedSize, BinaryPrimitives.ReadUInt32LittleEndian(updatedBinBytes.AsSpan(fixtureDataOffset + 12, 4)));
            Assert.Equal(99999u, BinaryPrimitives.ReadUInt32LittleEndian(updatedBinBytes.AsSpan(otherDataOffset + 8, 4)));
            Assert.Equal(8888u, BinaryPrimitives.ReadUInt32LittleEndian(updatedBinBytes.AsSpan(otherDataOffset + 12, 4)));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void CliEditingCommands_ExecuteEndToEndForTextTextureMonoBehaviourAndCatalogUpdates()
    {
        var temp = Directory.CreateTempSubdirectory("as-cli-edit-");
        try
        {
            string catalogJson = Path.Combine(temp.FullName, "catalog.json");
            File.WriteAllText(catalogJson, BuildCatalogJsonForTest(("fixture", "cab_fixture", 1u, 2L)), Encoding.UTF8);

            string catalogBin = Path.Combine(temp.FullName, "catalog.bin");
            File.WriteAllBytes(catalogBin, BuildCatalogBinForTest(out _, out _, ("fixture", "cab_fixture", 1u, 2u), ("other.bundle", "cab_other", 5u, 6u)));

            // 1. CLI edit-text --compression lz4hc --catalog
            string textPayload = Path.Combine(temp.FullName, "new_notes.txt");
            File.WriteAllText(textPayload, "CLI LZ4HC edited text", Encoding.UTF8);
            string textOutDir = Path.Combine(temp.FullName, "cli_text_out");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exitCode = CliRunner.Run(
                    new[]
                    {
                        "edit-text", Fixture60003Bundle, "2639920777864570373", textPayload, textOutDir,
                        "--entry", Fixture60003Entry, "--compression", "lz4hc", "--catalog", catalogJson
                    },
                    stdout, stderr);
                Assert.Equal(0, exitCode);
                Assert.Contains("Updated Addressables catalog (json)", stdout.ToString());
                Assert.True(File.Exists(Path.Combine(textOutDir, "fixture")));
                Assert.True(File.Exists(Path.Combine(textOutDir, "catalog.json")));
                Assert.True(File.Exists(Path.Combine(textOutDir, "catalog.json.bak")));
            }

            // 2. CLI edit-texture --mipmaps --streamed --compression lz4hc --catalog catalog.bin
            string pngPath = Path.Combine(temp.FullName, "cli_tex.png");
            WriteTestPng(pngPath, 8, 8, (_, _) => [10, 200, 150, 255]);
            string texOutDir = Path.Combine(temp.FullName, "cli_tex_out");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exitCode = CliRunner.Run(
                    new[]
                    {
                        "edit-texture", Fixture60003Bundle, "-4160750700218120587", pngPath, texOutDir,
                        "--entry", Fixture60003Entry, "--mipmaps", "--streamed", "--compression", "lz4hc", "--catalog", catalogBin
                    },
                    stdout, stderr);
                Assert.Equal(0, exitCode);
                Assert.Contains("8x8", stdout.ToString());
                Assert.Contains("streamed=True", stdout.ToString());
                Assert.True(File.Exists(Path.Combine(texOutDir, "fixture")));
                Assert.True(File.Exists(Path.Combine(texOutDir, "catalog.bin")));
            }

            // 3. CLI edit-monobehaviour --set ... --compression lz4 --catalog catalog.json
            string mbOutDir = Path.Combine(temp.FullName, "cli_mb_out");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exitCode = CliRunner.Run(
                    new[]
                    {
                        "edit-monobehaviour", Fixture60003Bundle, "-4778779971266212079", mbOutDir,
                        "--set", "intValue=1337", "--set", "text=cli_mb_edited",
                        "--entry", Fixture60003Entry, "--compression", "lz4", "--catalog", catalogJson
                    },
                    stdout, stderr);
                Assert.Equal(0, exitCode);
                Assert.Contains("(2 field(s))", stdout.ToString());
                Assert.True(File.Exists(Path.Combine(mbOutDir, "fixture")));
                Assert.True(File.Exists(Path.Combine(mbOutDir, "catalog.json")));
            }

            // 4. CLI update-catalog standalone
            string catOutDir = Path.Combine(temp.FullName, "cli_cat_out");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exitCode = CliRunner.Run(
                    new[]
                    {
                        "update-catalog", catalogBin, Path.Combine(mbOutDir, "fixture"), catOutDir
                    },
                    stdout, stderr);
                Assert.Equal(0, exitCode);
                Assert.Contains("1 entry(ies)", stdout.ToString());
                Assert.True(File.Exists(Path.Combine(catOutDir, "catalog.bin")));
                Assert.True(File.Exists(Path.Combine(catOutDir, "catalog.bin.bak")));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GuiFeatureBridgeAndViewModel_SupportTexture2DAndMonoBehaviourCopyEditingWithCatalogUpdate()
    {
        var temp = Directory.CreateTempSubdirectory("as-gui-ext-edit-");
        try
        {
            string catalogJson = Path.Combine(temp.FullName, "catalog.json");
            File.WriteAllText(catalogJson, BuildCatalogJsonForTest(("fixture", "cab_fixture", 1u, 2L)), Encoding.UTF8);

            // Texture2D GUI bridge
            string pngPath = Path.Combine(temp.FullName, "gui_tex.png");
            WriteTestPng(pngPath, 8, 8, (_, _) => [255, 128, 64, 255]);
            var texResult = AssetEditUseCases.CreateVerifiedTexture2DEditedCopy(
                Fixture60003Bundle,
                Fixture60003Entry,
                -4160750700218120587L,
                pngPath,
                Path.Combine(temp.FullName, "gui_out"),
                generateMipmaps: true,
                writeToStreamedResS: false,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogJson);

            Assert.True(texResult.IsUnityFsBundle);
            Assert.Equal(8, texResult.Width);
            Assert.Equal(8, texResult.Height);
            Assert.Equal(4, texResult.MipCount);
            Assert.Equal(UnityFsCompressionMode.Lz4HC, texResult.CompressionMode);
            Assert.NotNull(texResult.CatalogUpdate);
            Assert.True(File.Exists(texResult.CatalogUpdate!.OutputCatalogPath));

            // MonoBehaviour patch file parser (JSON + key=value) + GUI bridge
            string jsonPatchFile = Path.Combine(temp.FullName, "patch.json");
            File.WriteAllText(jsonPatchFile, "{\"intValue\": 4242, \"text\": \"gui_json_patch\", \"flag\": false}", Encoding.UTF8);
            var jsonPatches = EditPatchFiles.ParseMonoBehaviourPatchesFromFile(jsonPatchFile);
            Assert.Equal(3, jsonPatches.Count);

            string kvPatchFile = Path.Combine(temp.FullName, "patch.txt");
            File.WriteAllText(kvPatchFile, "# comment\nintValue=5150\ntext=gui_kv_patch\n", Encoding.UTF8);
            var kvPatches = EditPatchFiles.ParseMonoBehaviourPatchesFromFile(kvPatchFile);
            Assert.Equal(2, kvPatches.Count);

            var mbResult = AssetEditUseCases.CreateVerifiedMonoBehaviourEditedCopy(
                Fixture60003Bundle,
                Fixture60003Entry,
                -4778779971266212079L,
                jsonPatches,
                Path.Combine(temp.FullName, "gui_out"),
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogJson);

            Assert.True(mbResult.IsUnityFsBundle);
            Assert.Equal(3, mbResult.PatchedFieldCount);
            Assert.NotNull(mbResult.CatalogUpdate);
            Assert.True(File.Exists(mbResult.EditedFilePath));
            Assert.True(File.Exists(mbResult.BackupFilePath));

            // Headless MainWindowViewModel commands
            using var vm = new MainWindowViewModel();
            int texCmdCalls = 0;
            int mbCmdCalls = 0;
            vm.CommandHandlers.EditSelectedTexture2DCopyAsync = () => { texCmdCalls++; return Task.CompletedTask; };
            vm.CommandHandlers.EditSelectedMonoBehaviourCopyAsync = () => { mbCmdCalls++; return Task.CompletedTask; };

            await vm.EditSelectedTexture2DCopyCommand.ExecuteAsync();
            await vm.EditSelectedMonoBehaviourCopyCommand.ExecuteAsync();

            Assert.Equal(1, texCmdCalls);
            Assert.Equal(1, mbCmdCalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void WriteTestPng(string path, int width, int height, Func<int, int, byte[]> pixelRgba)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var c = pixelRgba(x, y);
                bitmap.SetPixel(x, y, new SKColor(c[0], c[1], c[2], c[3]));
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private static string BuildCatalogJsonForTest(params (string fileName, string bundleName, uint crc, long size)[] bundles)
    {
        using var entryMs = new MemoryStream();
        using var extraMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(bundles.Length);
            for (int i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                int dataIdx = (int)extraMs.Position;
                string optionsJson = JsonSerializer.Serialize(new
                {
                    m_Hash = "0123456789abcdef0123456789abcdef",
                    m_Crc = b.crc,
                    m_Timeout = 0,
                    m_ChunkedTransfer = false,
                    m_RedirectLimit = -1,
                    m_RetryCount = 0,
                    m_BundleName = b.bundleName,
                    m_AssetLoadMode = 0,
                    m_BundleSize = b.size,
                    m_UseCrcForCachedBundles = true,
                    m_UseUWRForLocalBundles = false,
                    m_ClearOtherCachedVersionsWhenLoaded = false
                });
                xbw.Write((byte)7); // JsonObject
                byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                byte[] jsonBytes = Encoding.Unicode.GetBytes(optionsJson);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);
                xbw.Flush();

                ebw.Write(i);  // internalIdIdx
                ebw.Write(0);  // providerIdx
                ebw.Write(-1); // depBucketIdx
                ebw.Write(0);  // depHash
                ebw.Write(dataIdx);
                ebw.Write(0);  // primaryKey
                ebw.Write(0);  // resourceType
            }
        }

        var root = new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[] { "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider" },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = bundles.Select(b => $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}").ToArray(),
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(new byte[] { 0, 0, 0, 0 }),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
        };
        return JsonSerializer.Serialize(root);
    }

    private static byte[] BuildCatalogBinForTest(
        out int firstSerializedDataOffset,
        out int secondSerializedDataOffset,
        params (string fileName, string bundleName, uint crc, uint size)[] bundles)
    {
        firstSerializedDataOffset = -1;
        secondSerializedDataOffset = -1;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        const uint keysOffset = 36u;
        int keysByteSize = bundles.Length * 8;
        bw.Write(new byte[32]);
        bw.Write(keysByteSize);
        bw.Write(new byte[keysByteSize]);

        uint WriteAsciiString(string s)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(s);
            bw.Write(bytes.Length);
            uint offset = (uint)ms.Position;
            bw.Write(bytes);
            return offset;
        }

        uint WriteDynamicPathString(string path, char sep)
        {
            var segments = path.Split(new[] { sep }, StringSplitOptions.RemoveEmptyEntries);
            uint nextId = uint.MaxValue;
            for (int i = 0; i < segments.Length; i++)
            {
                uint partStrId = WriteAsciiString(segments[i]);
                uint nodeOffset = (uint)ms.Position;
                bw.Write(partStrId);
                bw.Write(nextId);
                nextId = nodeOffset | 0x40000000u;
            }
            return nextId;
        }

        uint WriteUInt32Array(uint[] values)
        {
            bw.Write(values.Length * 4);
            uint offset = (uint)ms.Position;
            foreach (var v in values) bw.Write(v);
            return offset;
        }

        uint idOffset = WriteAsciiString("AddressablesMainContentCatalog");
        uint providerOffset = WriteDynamicPathString("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider", '.');

        var locationOffsets = new uint[bundles.Length];
        for (int i = 0; i < bundles.Length; i++)
        {
            locationOffsets[i] = (uint)ms.Position;
            bw.Write(new byte[28]);
        }

        for (int i = 0; i < bundles.Length; i++)
        {
            var b = bundles[i];
            uint primaryKeyOff = WriteAsciiString(b.bundleName);
            uint internalIdOff = WriteDynamicPathString(
                $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{b.fileName}", '/');

            uint hashOff = (uint)ms.Position;
            bw.Write(new byte[16]);
            uint bundleNameOff = WriteAsciiString(b.bundleName);
            uint serializedDataOff = (uint)ms.Position;
            if (i == 0) firstSerializedDataOffset = (int)serializedDataOff;
            if (i == 1) secondSerializedDataOffset = (int)serializedDataOff;

            bw.Write(hashOff);
            bw.Write(bundleNameOff);
            bw.Write(b.crc);
            bw.Write(b.size);
            bw.Write(uint.MaxValue);

            uint extraDataOff = (uint)ms.Position;
            bw.Write(uint.MaxValue);
            bw.Write(serializedDataOff);

            long savedPos = ms.Position;
            ms.Position = locationOffsets[i];
            bw.Write(primaryKeyOff);
            bw.Write(internalIdOff);
            bw.Write(providerOffset);
            bw.Write(uint.MaxValue);
            bw.Write(0);
            bw.Write(extraDataOff);
            bw.Write(uint.MaxValue);
            ms.Position = savedPos;

            uint locSetOff = WriteUInt32Array(new[] { locationOffsets[i] });
            savedPos = ms.Position;
            ms.Position = keysOffset + i * 8;
            bw.Write(primaryKeyOff);
            bw.Write(locSetOff);
            ms.Position = savedPos;
        }

        ms.Position = 0;
        bw.Write(AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        bw.Write(2);
        bw.Write(keysOffset);
        bw.Write(idOffset);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);

        bw.Flush();
        return ms.ToArray();
    }
}

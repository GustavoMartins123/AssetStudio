using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.BatchExport;
using K4os.Compression.LZ4;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class MultiGenerationUnityCorpusTests
    {
        private const int CustomZstdCompressionId = 5;
        private const int EmptyStructCollectionCount = 1025;

        private sealed record SyntheticObjectSpec(
            long PathId,
            int ClassId,
            byte[] Payload,
            IReadOnlyList<TypeTreeNodeSpec>? TypeTreeNodes = null);

        private readonly record struct TypeTreeNodeSpec(
            int Level,
            string Type,
            string Name,
            int ByteSize,
            byte TypeFlags,
            int MetaFlag);

        // =========================================================================
        // 1. Multi-Generation Unity SerializedFile Matrix (2019.4, 2021.3, 2022.3, 6000.0)
        // =========================================================================

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies, true)]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies, false)]
        [InlineData("2021.3.35f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
        [InlineData("2021.3.35f1", SerializedFileFormatVersion.LargeFilesSupport, false)]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport, false)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport, false)]
        public void MultiGeneration_SerializedFile_ReadVerification(
            string unityVersion,
            SerializedFileFormatVersion expectedFormat,
            bool enableTypeTree)
        {

            var version = ParseVersion(unityVersion);
            var rgbaPixels = BuildDistinctRgba4x4Pixels();
            var expectedText = $"Unity {unityVersion} payload (TypeTree={enableTypeTree})";
            var objects = BuildGenerationSampleObjects(version, expectedText, rgbaPixels, enableTypeTree);

            var sfBytes = BuildSerializedFile(
                unityVersion,
                expectedFormat,
                BuildTarget.StandaloneWindows64,
                enableTypeTree,
                objects);

            using var temp = new TempDirectory();
            var filePath = Path.Combine(temp.Path, "gen_sample.assets");
            File.WriteAllBytes(filePath, sfBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(filePath);

            var sf = Assert.Single(manager.assetsFileList);
            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.Equal(unityVersion, sf.unityVersion);
            Assert.Equal(version[0], sf.version[0]);
            Assert.Equal(version[1], sf.version[1]);
            Assert.Equal(version[2], sf.version[2]);
            Assert.Equal(BuildTarget.StandaloneWindows64, sf.m_TargetPlatform);

            AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: enableTypeTree);

            var textAsset = Assert.Single(sf.Objects.OfType<TextAsset>());
            Assert.Equal("gen_notes", textAsset.m_Name);
            Assert.Equal(expectedText, Encoding.UTF8.GetString(textAsset.m_Script));

            var texture = Assert.Single(sf.Objects.OfType<Texture2D>());
            Assert.Equal("gen_rgba32", texture.m_Name);
            Assert.Equal(4, texture.m_Width);
            Assert.Equal(4, texture.m_Height);
            Assert.Equal(TextureFormat.RGBA32, texture.m_TextureFormat);
            Assert.Equal(1, texture.m_MipCount);
            Assert.Equal(1, texture.m_ColorSpace);
            Assert.Equal(rgbaPixels, texture.image_data.GetData());

            if (enableTypeTree)
            {
                Assert.All(sf.m_Types, t => Assert.NotNull(t.m_Type));
                var mono = Assert.Single(sf.Objects.OfType<MonoBehaviour>());
                var dict = mono.ToType();
                Assert.NotNull(dict);
                Assert.Equal($"Config_{unityVersion}", dict!["m_Title"]);
                Assert.Equal(42, dict["m_Level"]);
                Assert.Equal(2.5f, (float)dict["m_Weight"]!, 4);
                var scores = Assert.IsType<List<object>>(dict["m_Scores"]);
                Assert.Equal(new object[] { 10, 20, 30 }, scores);
            }
            else
            {
                Assert.All(sf.m_Types, t => Assert.Null(t.m_Type));
            }
        }

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies, true)]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies, false)]
        [InlineData("2021.3.35f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
        [InlineData("2021.3.35f1", SerializedFileFormatVersion.LargeFilesSupport, false)]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport, false)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport, true)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport, false)]
        public void MultiGeneration_SerializedFile_ExportContentVerification(
            string unityVersion,
            SerializedFileFormatVersion expectedFormat,
            bool enableTypeTree)
        {

            var version = ParseVersion(unityVersion);
            var rgbaPixels = BuildDistinctRgba4x4Pixels();
            var expectedText = $"Unity {unityVersion} export payload (TypeTree={enableTypeTree})";
            var objects = BuildGenerationSampleObjects(version, expectedText, rgbaPixels, enableTypeTree);

            var sfBytes = BuildSerializedFile(
                unityVersion,
                expectedFormat,
                BuildTarget.StandaloneWindows64,
                enableTypeTree,
                objects);

            using var temp = new TempDirectory();
            var filePath = Path.Combine(temp.Path, "gen_export.assets");
            var outDir = Path.Combine(temp.Path, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(filePath, sfBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(filePath);
            var sf = Assert.Single(manager.assetsFileList);

            var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
            var exportOptions = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png };

            // 1) TextAsset export content check
            var textAsset = Assert.Single(sf.Objects.OfType<TextAsset>());
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(textAsset, textAsset.m_Name), outDir, ctx, exportOptions));
            var exportedTxt = Path.Combine(outDir, "gen_notes.txt");
            Assert.True(File.Exists(exportedTxt));
            Assert.Equal(expectedText, File.ReadAllText(exportedTxt, Encoding.UTF8));

            // 2) Texture2D PNG pixel-exact export check
            var texture = Assert.Single(sf.Objects.OfType<Texture2D>());
            using var pngStream = texture.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            AssertPngMatchesRgbaPixels(pngStream!.ToArray(), 4, 4, rgbaPixels);

            // 3) MonoBehaviour JSON export content check (when TypeTrees are embedded)
            if (enableTypeTree)
            {
                var mono = Assert.Single(sf.Objects.OfType<MonoBehaviour>());
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(mono, mono.m_Name), outDir, ctx, exportOptions));
                var jsonPath = Directory.GetFiles(outDir, "*.json").Single();
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
                Assert.Equal($"Config_{unityVersion}", doc.RootElement.GetProperty("m_Title").GetString());
                Assert.Equal(42, doc.RootElement.GetProperty("m_Level").GetInt32());
                Assert.Equal(2.5f, doc.RootElement.GetProperty("m_Weight").GetSingle(), 4);
                var scores = doc.RootElement.GetProperty("m_Scores").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                Assert.Equal(new[] { 10, 20, 30 }, scores);
            }
        }

        // =========================================================================
        // 2. Cross-Check Real Committed Unity Editor Fixtures
        // =========================================================================

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("5.6/fixture/StandaloneWindows64/lzma/fixture", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("5.6/player-mono/sharedassets0.assets", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("5.6/StandaloneWindows64/sprites", null, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", null, "2017.4.40f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", null, "2018.4.36f1", SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64)]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", null, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64)]
        [InlineData("2019.4/player-mono/sharedassets0.assets", null, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64)]
        [InlineData("2019.4/StandaloneWindows64/sprites", null, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64)]
        [InlineData("2019.4/StandaloneWindows64/hdr-terrain", null, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64)]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", null, "2020.3.48f1", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", null, "2021.3.45f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2021.3/StandaloneWindows64/sprites", null, "2021.3.45f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2021.3/StandaloneWindows64/hdr-terrain", null, "2021.3.45f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3/fixture/Android/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.Android)]
        [InlineData("2022.3/fixture/iOS/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.iOS)]
        [InlineData("2022.3/fixture/StandaloneLinux64/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneLinux64)]
        [InlineData("2022.3/fixture/StandaloneOSX/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneOSX)]
        [InlineData("2022.3/fixture/WebGL/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.WebGL)]
        [InlineData("2022.3/player-mono/sharedassets0.assets", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3/StandaloneWindows64/sprites", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3/Android/sprites", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.Android)]
        [InlineData("2022.3/StandaloneWindows64/hdr-terrain", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3/StandaloneWindows64/video", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", null, "6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.0/StandaloneWindows64/sprites", null, "6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.0/StandaloneWindows64/hdr-terrain", null, "6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.0/StandaloneWindows64/video", null, "6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null, "6000.3.18f1", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/Android/lz4/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.Android)]
        [InlineData("6000.5/fixture/WebGL/lz4/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.WebGL)]
        [InlineData("6000.5/player-mono/sharedassets0.assets", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/StandaloneWindows64/sprites", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/Android/sprites", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.Android)]
        [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture", null, "6000.7.1f1", SerializedFileFormatVersion.SharedTypeTreesFormat26, BuildTarget.StandaloneWindows64)]
        public void RealUnity6000_3And6000_5Fixtures_ReadVerification(
            string fixtureRelativePath,
            string? typeTreeArchiveRelativePath,
            string expectedUnityVersion,
            SerializedFileFormatVersion expectedFormat,
            BuildTarget expectedPlatform)
        {

            var inputs = typeTreeArchiveRelativePath == null
                ? new[] { UnityFixtureCorpus.File(fixtureRelativePath) }
                : new[] { UnityFixtureCorpus.File(fixtureRelativePath), UnityFixtureCorpus.File(typeTreeArchiveRelativePath) };

            using var manager = new AssetsManager();
            manager.LoadFiles(inputs);

            var sf = Assert.Single(manager.assetsFileList);
            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            var expectedParts = ParseVersion(expectedUnityVersion);
            Assert.Equal(expectedParts[0], sf.version[0]);
            Assert.Equal(expectedParts[1], sf.version[1]);
            Assert.Equal(expectedParts[2], sf.version[2]);
            Assert.Equal(expectedPlatform, sf.m_TargetPlatform);
            Assert.Equal(0, sf.ExternalTypeTreeCount);
            Assert.NotEmpty(sf.Objects);

            var exactByteClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.AudioClip,
                ClassIDType.VideoClip,
                ClassIDType.TextAsset,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.AnimatorController,
                ClassIDType.Sprite,
                ClassIDType.Terrain,
                ClassIDType.TerrainData,
                ClassIDType.TerrainLayer
            };

            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fixtureRelativePath}: {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (exactByteClasses.Contains(reader.type))
                {
                    Assert.Equal(info.byteSize, consumed);
                }
            }

            foreach (var mr in sf.Objects.OfType<MeshRenderer>())
            {
                Assert.False(mr.IsTruncated, $"{fixtureRelativePath}: MeshRenderer {mr.m_PathID} truncated");
                Assert.False(mr.UsedTypeTreeFallback, $"{fixtureRelativePath}: MeshRenderer {mr.m_PathID} used TypeTree fallback");
            }
            foreach (var smr in sf.Objects.OfType<SkinnedMeshRenderer>())
            {
                Assert.False(smr.IsTruncated, $"{fixtureRelativePath}: SkinnedMeshRenderer {smr.m_PathID} truncated");
                Assert.False(smr.UsedTypeTreeFallback, $"{fixtureRelativePath}: SkinnedMeshRenderer {smr.m_PathID} used TypeTree fallback");
            }
            foreach (var terrain in sf.Objects.OfType<Terrain>())
            {
                Assert.False(terrain.IsTruncated, $"{fixtureRelativePath}: Terrain {terrain.m_PathID} truncated");
            }
            foreach (var terrainData in sf.Objects.OfType<TerrainData>())
            {
                Assert.False(terrainData.IsTruncated, $"{fixtureRelativePath}: TerrainData {terrainData.m_PathID} truncated");
            }
            foreach (var terrainLayer in sf.Objects.OfType<TerrainLayer>())
            {
                Assert.False(terrainLayer.IsTruncated, $"{fixtureRelativePath}: TerrainLayer {terrainLayer.m_PathID} truncated");
            }
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture")]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/Android/lz4/fixture")]
        [InlineData("2022.3/fixture/iOS/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneLinux64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneOSX/lz4/fixture")]
        [InlineData("2022.3/fixture/WebGL/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture")]
        public void RealUnityWindowsFixtures_StrippedTypeTreeBinaryReaders_ConsumeExactBytesWithoutFallback(string fixtureRelativePath)
        {
            using var manager = new AssetsManager();
            manager.LoadFiles(UnityFixtureCorpus.File(fixtureRelativePath));
            var sf = Assert.Single(manager.assetsFileList);

            // Force binary class readers (no TypeTree assistance) across all objects, matching DisableWriteTypeTree player/bundle layouts.
            foreach (var serializedType in sf.m_Types)
            {
                serializedType.m_Type = null;
            }

            var exactByteClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.AudioClip,
                ClassIDType.VideoClip,
                ClassIDType.TextAsset,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.AnimatorController,
                ClassIDType.Sprite
            };

            Texture2DArray? parsedArray = null;
            int meshRendererCount = 0;
            int skinnedMeshRendererCount = 0;

            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fixtureRelativePath} (stripped): {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (exactByteClasses.Contains(reader.type))
                {
                    Assert.True(consumed == info.byteSize, $"{fixtureRelativePath} (stripped): {reader.type} {info.m_PathID} read {consumed}/{info.byteSize}");
                }

                switch (obj)
                {
                    case Texture2DArray texArray:
                        parsedArray = texArray;
                        Assert.False(texArray.IsTruncated, $"{fixtureRelativePath} (stripped): Texture2DArray truncated");
                        Assert.True(texArray.IsFormatSupported, $"{fixtureRelativePath} (stripped): Texture2DArray format unsupported");
                        Assert.Equal(32, texArray.m_Width);
                        Assert.Equal(32, texArray.m_Height);
                        Assert.Equal(3, texArray.m_Depth);
                        Assert.Equal(TextureFormat.RGBA32, texArray.m_TextureFormat);
                        Assert.Equal(32 * 32 * 4 * 3, texArray.image_data.Size);
                        break;
                    case MeshRenderer mr:
                        meshRendererCount++;
                        Assert.False(mr.IsTruncated, $"{fixtureRelativePath} (stripped): MeshRenderer truncated");
                        Assert.False(mr.UsedTypeTreeFallback, $"{fixtureRelativePath} (stripped): MeshRenderer used TypeTree fallback");
                        break;
                    case SkinnedMeshRenderer smr:
                        skinnedMeshRendererCount++;
                        Assert.False(smr.IsTruncated, $"{fixtureRelativePath} (stripped): SkinnedMeshRenderer truncated");
                        Assert.False(smr.UsedTypeTreeFallback, $"{fixtureRelativePath} (stripped): SkinnedMeshRenderer used TypeTree fallback");
                        break;
                }
            }

            Assert.NotNull(parsedArray);
            var slices = new Texture2DArrayConverter(parsedArray!).ConvertAllSlicesToImages();
            try
            {
                Assert.Equal(3, slices.Count);
                Assert.All(slices, bmp =>
                {
                    Assert.Equal(32, bmp.Width);
                    Assert.Equal(32, bmp.Height);
                });
            }
            finally
            {
                foreach (var bmp in slices) bmp.Dispose();
            }

            Assert.Equal(1, meshRendererCount);
            Assert.Equal(1, skinnedMeshRendererCount);
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", null, false, true, false)]
        [InlineData("5.6/fixture/StandaloneWindows64/lzma/fixture", null, false, true, false)]
        [InlineData("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", null, false, false, false)]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", null, false, true, false)]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", null, false, true, false)]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("2022.3/fixture/Android/lz4/fixture", null, true, true, true)]
        [InlineData("2022.3/fixture/StandaloneLinux64/lz4/fixture", null, false, true, true)]
        [InlineData("2022.3/fixture/StandaloneOSX/lz4/fixture", null, false, true, true)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", null, false, true, true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, false, false, false)]
        [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", false, true, true)]
        [InlineData("6000.5/fixture/Android/lz4/fixture", null, true, true, true)]
        [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture", null, false, true, true)]
        public void RealUnity6000_3And6000_5Fixtures_ExportContentVerification(
            string fixtureRelativePath,
            string? typeTreeArchiveRelativePath,
            bool isAndroidBundle,
            bool expectMonoBehaviourJson,
            bool expectSerializeReference)
        {

            var inputs = typeTreeArchiveRelativePath == null
                ? new[] { UnityFixtureCorpus.File(fixtureRelativePath) }
                : new[] { UnityFixtureCorpus.File(fixtureRelativePath), UnityFixtureCorpus.File(typeTreeArchiveRelativePath) };

            using var manager = new AssetsManager();
            manager.LoadFiles(inputs);
            var sf = Assert.Single(manager.assetsFileList);

            // 1) Byte-exact TextAsset verification against Truth files
            var texts = sf.Objects.OfType<TextAsset>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")), texts["notes"].m_Script);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/blob.bytes")), texts["blob"].m_Script);

            // 2) Byte-exact Font verification against FiraCode
            var font = Assert.Single(sf.Objects.OfType<Font>());
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont), font.m_FontData);

            // 3) Byte-exact PCM WAV audio verification against Truth WAV files
            var audioClips = sf.Objects.OfType<AudioClip>().ToDictionary(a => a.m_Name, a => a, StringComparer.Ordinal);
            var monoWav = new AudioClipConverter(audioClips["sine_pcm"]).ConvertToWav();
            var stereoWav = new AudioClipConverter(audioClips["stereo_pcm"]).ConvertToWav();
            Assert.NotNull(monoWav);
            Assert.NotNull(stereoWav);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")), monoWav);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav")), stereoWav);

            // 4) Texture2D export verification: uncompressed pixel-exact vs Truth PNGs + mipmapped + compressed native decode to valid PNG
            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            AssertTextureMatchesTruthPng(textures["tex_rgba32"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
            AssertTextureMatchesTruthPng(textures["tex_npot"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern50x30.png"));
            Assert.True(textures["tex_mips"].m_MipCount > 1, $"{fixtureRelativePath}: expected mipmaps on tex_mips.");
            AssertTextureMatchesTruthPng(textures["tex_mips"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));

            if (isAndroidBundle)
            {
                Assert.Equal(TextureFormat.ETC2_RGB, textures["tex_dxt1"].m_TextureFormat);
                Assert.Equal(TextureFormat.ETC2_RGBA8, textures["tex_dxt5"].m_TextureFormat);
                Assert.Equal(TextureFormat.ASTC_RGB_6x6, textures["tex_bc7"].m_TextureFormat);
            }
            else
            {
                Assert.Equal(TextureFormat.DXT1, textures["tex_dxt1"].m_TextureFormat);
                Assert.Equal(TextureFormat.DXT5, textures["tex_dxt5"].m_TextureFormat);
                Assert.Equal(TextureFormat.BC7, textures["tex_bc7"].m_TextureFormat);
            }

            foreach (var compressedName in new[] { "tex_dxt1", "tex_dxt5", "tex_bc7" })
            {
                var tex = textures[compressedName];
                using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
                Assert.NotNull(pngStream);
                using var decoded = SKBitmap.Decode(pngStream!.ToArray());
                Assert.NotNull(decoded);
                Assert.Equal(64, decoded!.Width);
                Assert.Equal(64, decoded.Height);
                // Top-left corner of pattern64.png is pure white (x < 6, y > h - 7 before vertical flip -> y < 6 after flip)
                var corner = decoded.GetPixel(1, 1);
                Assert.True(corner.Red >= 240 && corner.Green >= 240 && corner.Blue >= 240,
                    $"{fixtureRelativePath}/{compressedName}: expected near-white top-left corner, got RGBA({corner.Red},{corner.Green},{corner.Blue},{corner.Alpha})");
            }

            // 5) Mesh export verification: OBJ vertices & triangles exact vs Truth/fixture_grid.txt + skinned mesh + GLB structural validation
            using var meshTemp = new TempDirectory();
            var meshes = sf.Objects.OfType<Mesh>().ToDictionary(m => m.m_Name, m => m, StringComparer.Ordinal);
            var gridMesh = meshes["fixture_grid"];
            AssertGridMeshObjMatchesTruth(gridMesh, UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_grid.txt"), meshTemp.Path, fixtureRelativePath);

            var skinnedMesh = meshes["fixture_skinned"];
            skinnedMesh.EnsureProcessed();
            Assert.Equal(9, skinnedMesh.m_VertexCount);
            Assert.Equal(2, skinnedMesh.m_SubMeshes.Length);
            Assert.Equal(2, skinnedMesh.m_BindPose?.Length);
            var skinnedObjPath = Path.Combine(meshTemp.Path, "fixture_skinned.obj");
            Assert.True(AssetExportService.ExportMeshToObj(skinnedMesh, skinnedObjPath));
            var skinnedObjLines = File.ReadAllLines(skinnedObjPath, Encoding.UTF8);
            Assert.Equal(9, skinnedObjLines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
            Assert.Equal(8, skinnedObjLines.Count(l => l.StartsWith("f ", StringComparison.Ordinal)));

            var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
            var glbPath = Path.Combine(meshTemp.Path, "FixtureRoot.glb");
            var modelConverter = new ModelConverter(rootGo, ImageFormat.Png);
            ModelExporter.ExportGltf(glbPath, modelConverter, binary: true);
            var glbValidation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbValidation.IsValid, $"{fixtureRelativePath} GLB invalid: {string.Join(Environment.NewLine, glbValidation.Errors)}");
            Assert.Equal(2, glbValidation.MeshCount);
            Assert.Equal(1, glbValidation.SkinCount);
            Assert.True(glbValidation.NodeCount >= 4);

            // 6) Texture2DArray, Cubemap, AnimationClip, Shader, and MonoBehaviour export checks
            var texArray = Assert.Single(sf.Objects.OfType<Texture2DArray>());
            Assert.Equal("tex_array", texArray.m_Name);
            Assert.Equal(32, texArray.m_Width);
            Assert.Equal(32, texArray.m_Height);
            Assert.Equal(3, texArray.m_Depth);
            Assert.Equal(TextureFormat.RGBA32, texArray.m_TextureFormat);
            Assert.False(texArray.IsTruncated);

            var cubemap = Assert.Single(sf.Objects.OfType<Cubemap>());
            Assert.Equal("tex_cube", cubemap.m_Name);
            Assert.Equal(32, cubemap.Image.m_Width);
            Assert.Equal(32, cubemap.Image.m_Height);
            Assert.Equal(6, cubemap.Image.m_ImageCount);

            var animClip = Assert.Single(sf.Objects.OfType<AnimationClip>());
            Assert.Equal("fixture_move", animClip.m_Name);
            Assert.Equal(60f, animClip.m_SampleRate);
            Assert.NotNull(animClip.m_MuscleClip);
            Assert.Equal(1f, animClip.m_MuscleClip!.m_StopTime);

            var shaders = sf.Objects.OfType<Shader>().ToList();
            Assert.True(shaders.Count >= 2, $"{fixtureRelativePath}: expected at least 2 shaders, got {shaders.Count}.");
            Assert.Contains(shaders, s => s.m_ParsedForm?.m_Name == "Fixture/Unlit");
            Assert.Contains(shaders, s => s.m_ParsedForm?.m_Name == "Standard");

            using (var assetTemp = new TempDirectory())
            {
                var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
                var options = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png };

                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(texArray, texArray.m_Name), assetTemp.Path, ctx, options));
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(cubemap, cubemap.m_Name), assetTemp.Path, ctx, options));
                var arrayAndCubePngs = Directory.GetFiles(assetTemp.Path, "*.png");
                Assert.Equal(9, arrayAndCubePngs.Length); // 3 Texture2DArray slices + 6 Cubemap faces
                foreach (var pngPath in arrayAndCubePngs)
                {
                    using var decoded = SKBitmap.Decode(File.ReadAllBytes(pngPath));
                    Assert.NotNull(decoded);
                    Assert.Equal(32, decoded!.Width);
                    Assert.Equal(32, decoded.Height);
                }

                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(animClip, animClip.m_Name), assetTemp.Path, ctx, options));
                var animText = File.ReadAllText(Path.Combine(assetTemp.Path, "fixture_move.anim"), Encoding.UTF8);
                Assert.Contains("m_SampleRate: 60", animText, StringComparison.Ordinal);
                Assert.Contains("m_StopTime: 1", animText, StringComparison.Ordinal);
                Assert.Contains("path: child", animText, StringComparison.Ordinal);

                foreach (var shader in shaders)
                {
                    var shaderItemName = shader.m_ParsedForm?.m_Name ?? shader.m_Name;
                    Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(shader, shaderItemName), assetTemp.Path, ctx, options));
                }
                var unlitShaderPath = Path.Combine(assetTemp.Path, "Fixture_Unlit.shader");
                Assert.True(File.Exists(unlitShaderPath), $"{fixtureRelativePath}: missing exported Fixture_Unlit.shader");
                var unlitShaderText = File.ReadAllText(unlitShaderPath, Encoding.UTF8);
                Assert.Contains("Shader \"Fixture/Unlit\"", unlitShaderText, StringComparison.Ordinal);
                Assert.Contains("_Tint", unlitShaderText, StringComparison.Ordinal);
                Assert.Contains("_Strength", unlitShaderText, StringComparison.Ordinal);

                var standardShaderPath = Path.Combine(assetTemp.Path, "Standard.shader");
                Assert.True(File.Exists(standardShaderPath), $"{fixtureRelativePath}: missing exported Standard.shader");
                Assert.Contains("Shader \"Standard\"", File.ReadAllText(standardShaderPath, Encoding.UTF8), StringComparison.Ordinal);

                // 7) MonoBehaviour JSON export (including resolved tthm extracted TypeTrees and v1/v2 ManagedReferencesRegistry)
                if (expectMonoBehaviourJson)
                {
                    var fixtureData = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name == "fixture_data");
                    Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(fixtureData, fixtureData.m_Name), assetTemp.Path, ctx, options));
                    var jsonPath = Path.Combine(assetTemp.Path, "fixture_data.json");
                    Assert.True(File.Exists(jsonPath));
                    using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
                    Assert.Equal("fixture data", doc.RootElement.GetProperty("title").GetString());
                    var fixtureDataDump = fixtureData.Dump();
                    Assert.NotNull(fixtureDataDump);
                    var fixtureBehaviour = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name != "fixture_data");
                    var behaviourDump = fixtureBehaviour.Dump();
                    Assert.NotNull(behaviourDump);
                    Assert.Contains("int intValue = 42", behaviourDump!, StringComparison.Ordinal);
                    Assert.Contains("string text = \"hello fixture\"", behaviourDump!, StringComparison.Ordinal);
                    if (expectSerializeReference)
                    {
                        Assert.Contains("int side = 11", fixtureDataDump!, StringComparison.Ordinal);
                        Assert.Contains("string label = \"main\"", behaviourDump!, StringComparison.Ordinal);
                        Assert.Contains("int side = 3", behaviourDump!, StringComparison.Ordinal);
                        Assert.Contains("string label = \"small\"", behaviourDump!, StringComparison.Ordinal);
                    }
                }
            }
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture")]
        public void RealUnityWindowsFixtures_CliExportAll_MatchesTruthAndStructuralValidators(string fixtureRelativePath)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);
            using var temp = new TempDirectory();
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int exit = CLI.CliRunner.Run(
                ["export", bundlePath, "--type", "all", "--output", temp.Path, "--no-local-profiles", "--no-decompression-cache"],
                stdout,
                stderr);

            Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI export failed ({exit}): {stderr}");
            Assert.DoesNotContain("failed", stdout.ToString(), StringComparison.OrdinalIgnoreCase);

            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")),
                File.ReadAllBytes(Path.Combine(temp.Path, "TextAsset", "notes.txt")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/blob.bytes")),
                File.ReadAllBytes(Path.Combine(temp.Path, "TextAsset", "blob.bytes")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont),
                File.ReadAllBytes(Path.Combine(temp.Path, "Font", "fixture_font.ttf")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")),
                File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "sine_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav")),
                File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "stereo_pcm.wav")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "AudioClip", "sine_vorbis.wav")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_rgba32.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_dxt1.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_dxt5.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_bc7.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_mips.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_npot.png")));
            Assert.Equal(3, Directory.GetFiles(Path.Combine(temp.Path, "Texture2DArray"), "*.png").Length);
            Assert.Equal(6, Directory.GetFiles(Path.Combine(temp.Path, "Cubemap"), "*.png").Length);
            var meshDirectory = Path.Combine(temp.Path, "Mesh");
            var meshGlb = Assert.Single(Directory.GetFiles(meshDirectory, "*.glb"));
            Assert.Equal("FixtureRoot.glb", Path.GetFileName(meshGlb));
            Assert.True(File.Exists(meshGlb + ".meta"));
            Assert.Empty(Directory.GetFiles(meshDirectory, "*.obj"));
            var meshValidation = Gltf2StructuralValidator.ValidateGlbFile(meshGlb);
            Assert.True(meshValidation.IsValid, $"{fixtureRelativePath} CLI Mesh GLB invalid: {string.Join(Environment.NewLine, meshValidation.Errors)}");
            Assert.Equal(2, meshValidation.MeshCount);
            Assert.Equal(1, meshValidation.SkinCount);
            Assert.Contains("Shader \"Fixture/Unlit\"", File.ReadAllText(Path.Combine(temp.Path, "Shader", "Fixture_Unlit.shader"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("Material:", File.ReadAllText(Path.Combine(temp.Path, "Material", "fixture_mat.mat"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("path: child", File.ReadAllText(Path.Combine(temp.Path, "AnimationClip", "fixture_move.anim"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("AnimatorController:", File.ReadAllText(Path.Combine(temp.Path, "AnimatorController", "fixture_ctrl.controller"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("\"title\": \"fixture data\"", File.ReadAllText(Path.Combine(temp.Path, "MonoBehaviour", "fixture_data.json"), Encoding.UTF8), StringComparison.Ordinal);

            var glbPath = Path.Combine(temp.Path, "Animator", "FixtureRoot.glb");
            Assert.True(File.Exists(glbPath), $"{fixtureRelativePath}: missing exported Animator/FixtureRoot.glb");
            var glbValidation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbValidation.IsValid, $"{fixtureRelativePath} CLI GLB invalid: {string.Join(Environment.NewLine, glbValidation.Errors)}");
            Assert.Equal(2, glbValidation.MeshCount);
            Assert.Equal(1, glbValidation.SkinCount);
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
        public void RealUnityWindowsFixtures_AllTextureExportFormats_MatchTruthAndFormatHeaders(string fixtureRelativePath)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);
            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            var rgbaTex = textures["tex_rgba32"];
            var dxt5Tex = textures["tex_dxt5"];
            var mipsTex = textures["tex_mips"];

            using var expectedTruth = ImageExtensions.DecodeBgraUnpremul(
                File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png")));
            Assert.NotNull(expectedTruth);
            Assert.Equal(64, expectedTruth!.Width);
            Assert.Equal(64, expectedTruth.Height);

            using var temp = new TempDirectory();

            foreach (var (tex, isExactLosslessSource) in new[] { (rgbaTex, true), (dxt5Tex, false) })
            {
                string label = $"{fixtureRelativePath}/{tex.m_Name}";

                // 1) PNG
                using (var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false))
                {
                    Assert.NotNull(pngStream);
                    var pngBytes = pngStream!.ToArray();
                    Assert.True(pngBytes.Length > 8 && pngBytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
                        $"{label}: invalid PNG signature.");
                    using var decoded = ImageExtensions.DecodeBgraUnpremul(pngBytes);
                    AssertDecodedPatternBitmap(decoded, expectedTruth, isExactLosslessSource, allowLossyTolerance: false, label + " PNG");
                }

                // 2) TGA (32-bit uncompressed BGRA, top-left origin)
                using (var tgaStream = tex.ConvertToStream(ImageFormat.Tga, flip: true, unpackNormalMap: false))
                {
                    Assert.NotNull(tgaStream);
                    var tgaBytes = tgaStream!.ToArray();
                    Assert.Equal(18 + 64 * 64 * 4, tgaBytes.Length);
                    Assert.Equal(0, tgaBytes[0]); // ID length
                    Assert.Equal(0, tgaBytes[1]); // Color map type
                    Assert.Equal(2, tgaBytes[2]); // Uncompressed true-color
                    Assert.Equal((ushort)64, BinaryPrimitives.ReadUInt16LittleEndian(tgaBytes.AsSpan(12, 2)));
                    Assert.Equal((ushort)64, BinaryPrimitives.ReadUInt16LittleEndian(tgaBytes.AsSpan(14, 2)));
                    Assert.Equal(32, tgaBytes[16]); // 32bpp
                    Assert.Equal(0x28, tgaBytes[17]); // Top-left origin + 8 alpha bits
                    using var decoded = ImageExtensions.CreateBgraUnpremulBitmap(tgaBytes.AsSpan(18), 64, 64, flipVertical: false);
                    AssertDecodedPatternBitmap(decoded, expectedTruth, isExactLosslessSource, allowLossyTolerance: false, label + " TGA");
                }

                // 3) BMP (32-bit uncompressed BI_RGB BGRA, bottom-up)
                using (var bmpStream = tex.ConvertToStream(ImageFormat.Bmp, flip: true, unpackNormalMap: false))
                {
                    Assert.NotNull(bmpStream);
                    var bmpBytes = bmpStream!.ToArray();
                    Assert.Equal(54 + 64 * 64 * 4, bmpBytes.Length);
                    Assert.Equal((byte)'B', bmpBytes[0]);
                    Assert.Equal((byte)'M', bmpBytes[1]);
                    Assert.Equal((uint)bmpBytes.Length, BinaryPrimitives.ReadUInt32LittleEndian(bmpBytes.AsSpan(2, 4)));
                    Assert.Equal(54u, BinaryPrimitives.ReadUInt32LittleEndian(bmpBytes.AsSpan(10, 4)));
                    Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(bmpBytes.AsSpan(14, 4)));
                    Assert.Equal(64, BinaryPrimitives.ReadInt32LittleEndian(bmpBytes.AsSpan(18, 4)));
                    Assert.Equal(64, BinaryPrimitives.ReadInt32LittleEndian(bmpBytes.AsSpan(22, 4)));
                    Assert.Equal((ushort)32, BinaryPrimitives.ReadUInt16LittleEndian(bmpBytes.AsSpan(28, 2)));
                    Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bmpBytes.AsSpan(30, 4)));
                    using var decoded = ImageExtensions.CreateBgraUnpremulBitmap(bmpBytes.AsSpan(54), 64, 64, flipVertical: true);
                    AssertDecodedPatternBitmap(decoded, expectedTruth, isExactLosslessSource, allowLossyTolerance: false, label + " BMP");
                    using var skBmp = SKBitmap.Decode(bmpBytes);
                    Assert.NotNull(skBmp);
                    Assert.Equal(64, skBmp!.Width);
                    Assert.Equal(64, skBmp.Height);
                }

                // 4) JPEG (lossy)
                using (var jpgStream = tex.ConvertToStream(ImageFormat.Jpeg, flip: true, unpackNormalMap: false))
                {
                    Assert.NotNull(jpgStream);
                    var jpgBytes = jpgStream!.ToArray();
                    Assert.True(jpgBytes.Length > 4);
                    Assert.Equal((byte)0xFF, jpgBytes[0]);
                    Assert.Equal((byte)0xD8, jpgBytes[1]);
                    Assert.Equal((byte)0xFF, jpgBytes[2]);
                    Assert.Equal((byte)0xFF, jpgBytes[^2]);
                    Assert.Equal((byte)0xD9, jpgBytes[^1]);
                    using var decoded = ImageExtensions.DecodeBgraUnpremul(jpgBytes);
                    AssertDecodedPatternBitmap(decoded, expectedTruth, isExactLosslessSource, allowLossyTolerance: true, label + " JPEG");
                }

                // 5) WebP (default lossy + lossless file export)
                using (var webpStream = tex.ConvertToStream(ImageFormat.Webp, flip: true, unpackNormalMap: false))
                {
                    Assert.NotNull(webpStream);
                    var webpBytes = webpStream!.ToArray();
                    Assert.True(webpBytes.Length > 12);
                    Assert.Equal("RIFF", Encoding.ASCII.GetString(webpBytes, 0, 4));
                    Assert.Equal("WEBP", Encoding.ASCII.GetString(webpBytes, 8, 4));
                    using var decoded = ImageExtensions.DecodeBgraUnpremul(webpBytes);
                    AssertDecodedPatternBitmap(decoded, expectedTruth, isExactLosslessSource, allowLossyTolerance: true, label + " WebP-lossy");
                }

                var losslessWebpPath = Path.Combine(temp.Path, $"{tex.m_Name}_lossless.webp");
                Assert.True(AssetExportHelper.ExportTextureToFile(tex, losslessWebpPath, ImageFormat.Webp, isKnownNormalMap: false, webpQuality: 100, webpLossless: true));
                var losslessWebpBytes = File.ReadAllBytes(losslessWebpPath);
                Assert.Equal("RIFF", Encoding.ASCII.GetString(losslessWebpBytes, 0, 4));
                Assert.Equal("WEBP", Encoding.ASCII.GetString(losslessWebpBytes, 8, 4));
                using (var decodedLosslessWebp = ImageExtensions.DecodeBgraUnpremul(losslessWebpBytes))
                {
                    AssertDecodedPatternBitmap(decodedLosslessWebp, expectedTruth, isExactLosslessSource, allowLossyTolerance: false, label + " WebP-lossless");
                }

                // 6) OpenEXR (HalfFloat + Float32 via HdrTextureExporter)
                foreach (var exrFmt in new[] { ExrPixelFormat.HalfFloat, ExrPixelFormat.Float32 })
                {
                    var exrPath = Path.Combine(temp.Path, $"{tex.m_Name}_{exrFmt}.exr");
                    var exrRes = HdrTextureExporter.ExportTextureToExr(tex, exrPath, exrFmt, flipVertical: true);
                    Assert.True(exrRes.Success, $"{label} EXR ({exrFmt}) failed: {exrRes.ErrorMessage}");
                    var exrBytes = File.ReadAllBytes(exrPath);
                    Assert.Equal(HdrTextureExporter.ExrMagicNumber, BinaryPrimitives.ReadUInt32LittleEndian(exrBytes.AsSpan(0, 4)));
                    Assert.Equal(HdrTextureExporter.ExrVersion2SinglePartScanline, BinaryPrimitives.ReadUInt32LittleEndian(exrBytes.AsSpan(4, 4)));
                    using var exrMs = new MemoryStream(exrBytes);
                    Assert.True(HdrTextureExporter.TryReadExrForValidation(exrMs, out int exrW, out int exrH, out var exrFloats),
                        $"{label} EXR ({exrFmt}) failed OpenEXR header/scanline validation.");
                    Assert.Equal(64, exrW);
                    Assert.Equal(64, exrH);
                    AssertFloatRgbaMatchesTruth(exrFloats, expectedTruth, isSrgb: tex.m_ColorSpace == 1, isExactLosslessSource,
                        tolerance: exrFmt == ExrPixelFormat.Float32 ? 1e-4f : 2e-3f, label + $" EXR-{exrFmt}");
                }

                // 7) IEEE-754 Float32 TIFF via HdrTextureExporter
                var tiffPath = Path.Combine(temp.Path, $"{tex.m_Name}.tif");
                var tiffRes = HdrTextureExporter.ExportTextureToFloat32Tiff(tex, tiffPath, flipVertical: true);
                Assert.True(tiffRes.Success, $"{label} TIFF failed: {tiffRes.ErrorMessage}");
                var tiffFloats = ValidateAndReadFloat32Tiff(File.ReadAllBytes(tiffPath), expectedWidth: 64, expectedHeight: 64, label + " TIFF");
                AssertFloatRgbaMatchesTruth(tiffFloats, expectedTruth, isSrgb: tex.m_ColorSpace == 1, isExactLosslessSource, tolerance: 1e-4f, label + " TIFF");
            }

            // 8) CLI --image-format coverage for tga, jpeg, bmp, webp on real bundle
            foreach (var (cliFormat, expectedExt, expectedMagic) in new[]
            {
                ("tga", ".tga", (byte[]?)null),
                ("jpeg", ".jpeg", new byte[] { 0xFF, 0xD8, 0xFF }),
                ("bmp", ".bmp", new byte[] { (byte)'B', (byte)'M' }),
                ("webp", ".webp", new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' })
            })
            {
                var cliOut = Path.Combine(temp.Path, $"cli_{cliFormat}");
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                int exit = CLI.CliRunner.Run(
                    ["export", bundlePath, "--type", "Texture2D", "--filter", "tex_rgba32", "--image-format", cliFormat, "--output", cliOut, "--no-local-profiles", "--no-decompression-cache"],
                    stdout,
                    stderr);
                Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI --image-format {cliFormat} failed ({exit}): {stderr}");
                var exportedPath = Path.Combine(cliOut, "Texture2D", "tex_rgba32" + expectedExt);
                Assert.True(File.Exists(exportedPath), $"{fixtureRelativePath}: missing CLI output {exportedPath}");
                var bytes = File.ReadAllBytes(exportedPath);
                Assert.True(bytes.Length > 64);
                if (expectedMagic != null)
                {
                    Assert.True(bytes.AsSpan(0, expectedMagic.Length).SequenceEqual(expectedMagic),
                        $"{fixtureRelativePath} CLI {cliFormat}: header mismatch.");
                }
                else
                {
                    Assert.Equal(18 + 64 * 64 * 4, bytes.Length);
                    Assert.Equal((ushort)64, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12, 2)));
                }
            }

            // 9) Mipmap chain export on real mipmapped Texture2D (tex_mips)
            var mipOut = Path.Combine(temp.Path, "mips");
            var mipExport = TextureMipmapService.ExportMipChain(mipsTex, mipOut, ImageFormat.Png);
            Assert.True(mipExport.TotalMipLevels > 1);
            Assert.Equal(mipExport.TotalMipLevels, mipExport.ExportedMipLevels);
            Assert.Equal(0, mipExport.SkippedMipLevels);
            Assert.NotNull(mipExport.ManifestPath);
            Assert.True(File.Exists(mipExport.ManifestPath));
            using (var manifestDoc = JsonDocument.Parse(File.ReadAllText(mipExport.ManifestPath!, Encoding.UTF8)))
            {
                Assert.Equal(mipExport.TotalMipLevels, manifestDoc.RootElement.GetProperty("exportedMipCount").GetInt32());
            }
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
        public void RealUnityWindowsFixtures_All3DModelExportFormats_GltfFbxAndStandaloneSkinnedMesh(string fixtureRelativePath)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);
            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
            var skinnedMesh = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_skinned");
            var animClip = Assert.Single(sf.Objects.OfType<AnimationClip>(), a => a.m_Name == "fixture_move");

            using var temp = new TempDirectory();

            // 1) Non-binary glTF (.gltf + .bin + external textures) via ModelExporter
            var gltfDir = Path.Combine(temp.Path, "gltf_direct");
            Directory.CreateDirectory(gltfDir);
            var gltfPath = Path.Combine(gltfDir, "FixtureRoot.gltf");
            var modelConverter = new ModelConverter(rootGo, ImageFormat.Png, new[] { animClip });
            ModelExporter.ExportGltf(gltfPath, modelConverter, binary: false, skins: true, animation: true, blendShape: true);

            var gltfValidation = Gltf2StructuralValidator.ValidateGltfFile(gltfPath);
            Assert.True(gltfValidation.IsValid, $"{fixtureRelativePath} glTF invalid: {string.Join(Environment.NewLine, gltfValidation.Errors)}");
            Assert.Equal(2, gltfValidation.MeshCount);
            Assert.Equal(1, gltfValidation.SkinCount);
            Assert.True(gltfValidation.NodeCount >= 4);
            Assert.True(gltfValidation.MaterialCount >= 2);
            Assert.True(gltfValidation.TextureCount >= 1);
            Assert.True(gltfValidation.AccessorCount > 0);
            Assert.True(gltfValidation.AnimationCount >= 1);

            using (var gltfJson = JsonDocument.Parse(File.ReadAllText(gltfPath, Encoding.UTF8)))
            {
                var buffers = gltfJson.RootElement.GetProperty("buffers");
                Assert.True(buffers.GetArrayLength() >= 1);
                var binUri = buffers[0].GetProperty("uri").GetString();
                Assert.False(string.IsNullOrWhiteSpace(binUri));
                Assert.True(File.Exists(Path.Combine(gltfDir, Uri.UnescapeDataString(binUri!))), $"{fixtureRelativePath}: missing glTF external buffer '{binUri}'.");

                var images = gltfJson.RootElement.GetProperty("images");
                Assert.True(images.GetArrayLength() >= 1);
                foreach (var img in images.EnumerateArray())
                {
                    var imgUri = img.GetProperty("uri").GetString();
                    Assert.False(string.IsNullOrWhiteSpace(imgUri));
                    var imgPath = Path.Combine(gltfDir, Uri.UnescapeDataString(imgUri!));
                    Assert.True(File.Exists(imgPath), $"{fixtureRelativePath}: missing glTF external texture '{imgUri}'.");
                    using var bmp = SKBitmap.Decode(File.ReadAllBytes(imgPath));
                    Assert.NotNull(bmp);
                    Assert.Equal(64, bmp!.Width);
                    Assert.Equal(64, bmp.Height);
                }
            }

            // 2) CLI non-binary glTF: export --type Animator --model-format gltf
            var cliGltfOut = Path.Combine(temp.Path, "cli_gltf");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exit = CLI.CliRunner.Run(
                    ["export", bundlePath, "--type", "Animator", "--model-format", "gltf", "--output", cliGltfOut, "--no-local-profiles", "--no-decompression-cache"],
                    stdout,
                    stderr);
                Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI glTF export failed ({exit}): {stderr}");
            }
            var cliGltfPath = Path.Combine(cliGltfOut, "Animator", "FixtureRoot.gltf");
            Assert.True(File.Exists(cliGltfPath), $"{fixtureRelativePath}: missing CLI Animator/FixtureRoot.gltf");
            var cliGltfValidation = Gltf2StructuralValidator.ValidateGltfFile(cliGltfPath);
            Assert.True(cliGltfValidation.IsValid, $"{fixtureRelativePath} CLI glTF invalid: {string.Join(Environment.NewLine, cliGltfValidation.Errors)}");
            Assert.Equal(2, cliGltfValidation.MeshCount);
            Assert.Equal(1, cliGltfValidation.SkinCount);

            // 3) Binary FBX via ModelExporter (rigged prefab + meshes + skin + blendshape + materials + animation)
            var fbxDir = Path.Combine(temp.Path, "fbx_direct");
            Directory.CreateDirectory(fbxDir);
            var fbxPath = Path.Combine(fbxDir, "FixtureRoot.fbx");
            ModelExporter.ExportFbx(
                fbxPath,
                modelConverter,
                skins: true,
                animation: true,
                blendShape: true,
                castToBone: false,
                boneSize: 10f,
                scaleFactor: 1f,
                versionIndex: 4,
                isAscii: false,
                combineMeshes: false,
                writeExportReport: true);

            var directFbx = ParseBinaryFbxStrict(fbxPath, fixtureRelativePath + " direct FBX");
            Assert.Equal(7400, directFbx.Version);
            Assert.Equal(0, directFbx.ObjectsWithDoubleColonCount);
            Assert.True(directFbx.HasTakesNode);
            Assert.True(directFbx.DefinitionCounts.GetValueOrDefault("Geometry") >= 3); // 2 meshes + 1 blendshape target
            Assert.True(directFbx.DefinitionCounts.GetValueOrDefault("Material") >= 2);
            Assert.True(directFbx.DefinitionCounts.GetValueOrDefault("Deformer") >= 4); // Skin + 2 Clusters + BlendShape + Channel
            Assert.True(directFbx.DefinitionCounts.GetValueOrDefault("AnimationStack") >= 1);
            Assert.Contains("FixtureRoot\0\u0001Model", directFbx.ObjectNames);
            Assert.Contains("child\0\u0001Model", directFbx.ObjectNames);
            Assert.Contains("bone0\0\u0001Model", directFbx.ObjectNames);
            Assert.Contains("bone1\0\u0001Model", directFbx.ObjectNames);
            Assert.Contains("fixture_mat\0\u0001Material", directFbx.ObjectNames);
            Assert.Contains("fixture_standard\0\u0001Material", directFbx.ObjectNames);
            Assert.Contains("fixture_move\0\u0001AnimStack", directFbx.ObjectNames);
            Assert.Contains("Total1", directFbx.ClusterModes);
            Assert.True(directFbx.ClusterIndices.Count >= 2);
            Assert.All(directFbx.ClusterIndices, idx => Assert.NotEmpty(idx));
            Assert.NotEmpty(directFbx.ShapeVertices);

            var fbxReportPath = Path.Combine(fbxDir, "FixtureRoot.fbx-export-report.txt");
            Assert.True(File.Exists(fbxReportPath));
            var fbxReport = File.ReadAllText(fbxReportPath, Encoding.UTF8);
            Assert.Contains("Exported skins: 1", fbxReport, StringComparison.Ordinal);
            Assert.Contains("Active FBX skin clusters: 2", fbxReport, StringComparison.Ordinal);

            // 4) CLI binary FBX: export --type Animator --model-format fbx
            var cliFbxOut = Path.Combine(temp.Path, "cli_fbx");
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exit = CLI.CliRunner.Run(
                    ["export", bundlePath, "--type", "Animator", "--model-format", "fbx", "--output", cliFbxOut, "--no-local-profiles", "--no-decompression-cache"],
                    stdout,
                    stderr);
                Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI FBX export failed ({exit}): {stderr}");
            }
            var cliFbxPath = Path.Combine(cliFbxOut, "Animator", "FixtureRoot.fbx");
            Assert.True(File.Exists(cliFbxPath), $"{fixtureRelativePath}: missing CLI Animator/FixtureRoot.fbx");
            var cliFbx = ParseBinaryFbxStrict(cliFbxPath, fixtureRelativePath + " CLI FBX");
            Assert.Equal(0, cliFbx.ObjectsWithDoubleColonCount);
            Assert.True(cliFbx.DefinitionCounts.GetValueOrDefault("Geometry") >= 3);
            Assert.True(cliFbx.DefinitionCounts.GetValueOrDefault("Material") >= 2);
            Assert.True(cliFbx.DefinitionCounts.GetValueOrDefault("Deformer") >= 4);
            Assert.Contains("FixtureRoot\0\u0001Model", cliFbx.ObjectNames);
            Assert.Contains("fixture_mat\0\u0001Material", cliFbx.ObjectNames);
            Assert.Contains("Total1", cliFbx.ClusterModes);
            Assert.NotEmpty(cliFbx.ShapeVertices);

            // 5) Standalone skinned Mesh FBX + GLB export (automatic bind-pose skeleton synthesis)
            var standaloneConverter = ModelConverter.CreateFromModelGroup(
                "fixture_skinned",
                rootGameObject: null,
                new[] { skinnedMesh },
                renderers: null,
                avatar: null,
                animationClips: null,
                imageFormat: ImageFormat.Png);
            Assert.Single(standaloneConverter.MeshList);
            Assert.NotNull(standaloneConverter.MeshList[0].BoneList);
            Assert.Equal(2, standaloneConverter.MeshList[0].BoneList!.Count);
            Assert.NotNull(standaloneConverter.RootFrame.FindChild("BindPoseSkeleton", recursive: false));

            var standaloneFbxPath = Path.Combine(temp.Path, "fixture_skinned_standalone.fbx");
            ModelExporter.ExportFbx(
                standaloneFbxPath,
                standaloneConverter,
                skins: true,
                animation: false,
                blendShape: true,
                castToBone: false,
                boneSize: 10f,
                scaleFactor: 1f,
                versionIndex: 4,
                isAscii: false,
                writeExportReport: true);
            var standaloneFbx = ParseBinaryFbxStrict(standaloneFbxPath, fixtureRelativePath + " standalone skinned FBX");
            Assert.Contains("BindPoseSkeleton\0\u0001Model", standaloneFbx.ObjectNames);
            Assert.True(standaloneFbx.DefinitionCounts.GetValueOrDefault("Geometry") >= 2); // mesh + raise blendshape
            Assert.True(standaloneFbx.DefinitionCounts.GetValueOrDefault("Deformer") >= 4);
            Assert.Contains("Total1", standaloneFbx.ClusterModes);
            Assert.NotEmpty(standaloneFbx.ShapeVertices);

            var standaloneGlbPath = Path.Combine(temp.Path, "fixture_skinned_standalone.glb");
            ModelExporter.ExportGltf(standaloneGlbPath, standaloneConverter, binary: true, skins: true, animation: false, blendShape: true);
            var standaloneGlbValidation = Gltf2StructuralValidator.ValidateGlbFile(standaloneGlbPath);
            Assert.True(standaloneGlbValidation.IsValid, $"{fixtureRelativePath} standalone skinned GLB invalid: {string.Join(Environment.NewLine, standaloneGlbValidation.Errors)}");
            Assert.Equal(1, standaloneGlbValidation.MeshCount);
            Assert.Equal(1, standaloneGlbValidation.SkinCount);
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", false)]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", false)]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", false)]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", true)]
        public void RealUnityWindowsFixtures_UnityPrefabAndUnityPackageExport_ValidUstarAndYaml(string fixtureRelativePath, bool expectSerializeReference)
        {
            using var manager = new AssetsManager();
            manager.LoadFiles(UnityFixtureCorpus.File(fixtureRelativePath));
            var sf = Assert.Single(manager.assetsFileList);

            var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
            using var temp = new TempDirectory();

            var prefabStageDir = Path.Combine(temp.Path, "prefab_project");
            var pkgPath = Path.Combine(temp.Path, "FixtureRoot.unitypackage");
            var exporter = new UnityProjectExporterService();
            var prefabResult = exporter.ExportPrefabToUnityProject(
                rootGo,
                new UnityProjectExportOptions
                {
                    OutputDirectory = prefabStageDir,
                    SceneName = "FixtureRoot",
                    UnityVersion = sf.unityVersion,
                    IncludeInactive = true,
                    AlsoBuildUnityPackage = true,
                    UnityPackageOutputPath = pkgPath,
                    WriteManifest = true
                });

            Assert.True(prefabResult.Success, $"{fixtureRelativePath} prefab export failed: {prefabResult.ErrorMessage}");
            Assert.False(prefabResult.IsPartial, $"{fixtureRelativePath}: prefab export unexpectedly partial.");
            Assert.Equal(ExportOutcomeStatus.Completed, prefabResult.Status);
            Assert.Empty(prefabResult.TruncationDiagnostics);
            Assert.NotNull(prefabResult.PrefabFilePath);
            Assert.True(File.Exists(prefabResult.PrefabFilePath));
            Assert.True(File.Exists(pkgPath));
            Assert.NotNull(prefabResult.Manifest);
            Assert.Empty(prefabResult.Manifest!.MissingAssets);
            Assert.Equal(4, prefabResult.Manifest.Statistics.GameObjects); // FixtureRoot, child, bone0, bone1
            Assert.Equal(2, prefabResult.Manifest.Statistics.UniqueMeshes);
            Assert.Equal(2, prefabResult.Manifest.Statistics.UniqueMaterials);
            Assert.True(prefabResult.Manifest.Statistics.UniqueTextures >= 1);
            Assert.Equal(1, prefabResult.Manifest.Statistics.MonoBehaviours);

            var prefabYaml = File.ReadAllText(prefabResult.PrefabFilePath!, Encoding.UTF8);
            Assert.StartsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n", prefabYaml.Replace("\r\n", "\n"), StringComparison.Ordinal);
            Assert.Contains("GameObject:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: FixtureRoot", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: child", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: bone0", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: bone1", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("MeshFilter:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("MeshRenderer:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("SkinnedMeshRenderer:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("m_Bones:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("m_RootBone:", prefabYaml, StringComparison.Ordinal);

            // MonoBehaviour Unity YAML content inside the exported prefab
            Assert.Contains("MonoBehaviour:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("intValue: 42", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("floatValue: 3.25", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("longValue: -1234567890123", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("flag: 1", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("smallByte: 200", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("text: hello fixture", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("mode: 5", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("nestedArray:", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("tag: one", prefabYaml, StringComparison.Ordinal);
            Assert.Contains("tag: two", prefabYaml, StringComparison.Ordinal);
            if (expectSerializeReference)
            {
                Assert.Contains("label: main", prefabYaml, StringComparison.Ordinal);
                Assert.Contains("side: 3", prefabYaml, StringComparison.Ordinal);
                Assert.Contains("label: small", prefabYaml, StringComparison.Ordinal);
            }

            // Inspect .unitypackage via built-in inspector AND raw gzipped POSIX USTAR TarReader
            var inspection = UnityPackageExporterService.InspectUnityPackage(pkgPath);
            Assert.True(inspection.IsValid, $"{fixtureRelativePath} .unitypackage invalid: {inspection.ErrorMessage}");
            Assert.True(inspection.AssetCount >= 6); // prefab + 2 mats + 2 meshes + >=1 texture

            var tarEntries = ReadUnityPackageTarEntries(pkgPath);
            Assert.Contains(tarEntries.Keys, k => k.EndsWith("/FixtureRoot.prefab", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(tarEntries.Keys, k => k.EndsWith("/fixture_mat.mat", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(tarEntries.Keys, k => k.EndsWith("/fixture_standard.mat", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(tarEntries.Keys, k => k.EndsWith("/fixture_grid.fbx", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(tarEntries.Keys, k => k.EndsWith("/fixture_skinned.fbx", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(tarEntries.Keys, k => k.EndsWith("/tex_rgba32.png", StringComparison.OrdinalIgnoreCase));

            foreach (var (assetPath, entry) in tarEntries)
            {
                Assert.Equal(32, entry.Guid.Length);
                Assert.Contains("fileFormatVersion: 2", Encoding.UTF8.GetString(entry.MetaBytes), StringComparison.Ordinal);
                Assert.Contains($"guid: {entry.Guid}", Encoding.UTF8.GetString(entry.MetaBytes), StringComparison.Ordinal);
                if (assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    var packedPrefab = Encoding.UTF8.GetString(entry.AssetBytes);
                    Assert.Contains("%YAML 1.1", packedPrefab, StringComparison.Ordinal);
                    Assert.Contains("m_Name: FixtureRoot", packedPrefab, StringComparison.Ordinal);
                    Assert.Contains("intValue: 42", packedPrefab, StringComparison.Ordinal);
                }
                else if (assetPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                {
                    var packedMat = Encoding.UTF8.GetString(entry.AssetBytes);
                    Assert.Contains("%YAML 1.1", packedMat, StringComparison.Ordinal);
                    Assert.Contains("Material:", packedMat, StringComparison.Ordinal);
                }
                else if (assetPath.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True(entry.AssetBytes.Length > 27);
                    Assert.Equal("Kaydara FBX Binary  \0\u001a\0", Encoding.ASCII.GetString(entry.AssetBytes, 0, 23));
                }
                else if (assetPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    using var bmp = SKBitmap.Decode(entry.AssetBytes);
                    Assert.NotNull(bmp);
                    Assert.Equal(64, bmp!.Width);
                    Assert.Equal(64, bmp.Height);
                }
            }

            // Also validate Unity Scene (.unity) export on the same real hierarchy
            var sceneStageDir = Path.Combine(temp.Path, "scene_project");
            var sceneResult = exporter.ExportSceneToUnityProject(
                new[] { rootGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = sceneStageDir,
                    SceneName = "FixtureScene",
                    UnityVersion = sf.unityVersion,
                    IncludeInactive = true,
                    WriteManifest = true
                });
            Assert.True(sceneResult.Success, $"{fixtureRelativePath} scene export failed: {sceneResult.ErrorMessage}");
            Assert.True(File.Exists(sceneResult.SceneFilePath));
            var sceneYaml = File.ReadAllText(sceneResult.SceneFilePath, Encoding.UTF8);
            Assert.Contains("%YAML 1.1", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("OcclusionCullingSettings:", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_Name: FixtureRoot", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("intValue: 42", sceneYaml, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", false)]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", false)]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", false)]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", true)]
        public void RealUnityWindowsFixtures_AudioMonoBehaviourAnimationControllerMaterialAndShader_FullContentValidation(string fixtureRelativePath, bool expectSerializeReference)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);
            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            using var temp = new TempDirectory();
            var directOut = Path.Combine(temp.Path, "direct");
            var preserveAudioOut = Path.Combine(temp.Path, "preserve_audio");
            var cliOut = Path.Combine(temp.Path, "cli");
            Directory.CreateDirectory(directOut);
            Directory.CreateDirectory(preserveAudioOut);

            var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
            var convertOptions = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png, ConvertAudio = true };
            var preserveAudioOptions = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png, ConvertAudio = false };

            // Run CLI export for AudioClip, MonoBehaviour, AnimationClip, AnimatorController, Material, Shader
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exit = CLI.CliRunner.Run(
                    ["export", bundlePath, "--type", "AudioClip,MonoBehaviour,AnimationClip,AnimatorController,Material,Shader", "--output", cliOut, "--no-local-profiles", "--no-decompression-cache"],
                    stdout,
                    stderr);
                Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI export failed ({exit}): {stderr}");
                Assert.DoesNotContain("failed", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            // 1) AudioClip content validation for ALL 4 clips (sine_pcm, stereo_pcm, sine_vorbis, sine_adpcm)
            var audioClips = sf.Objects.OfType<AudioClip>().ToDictionary(a => a.m_Name, a => a, StringComparer.Ordinal);
            Assert.Equal(4, audioClips.Count);

            // 1a) sine_pcm & stereo_pcm byte-exact vs Truth
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")),
                File.ReadAllBytes(Path.Combine(cliOut, "AudioClip", "sine_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav")),
                File.ReadAllBytes(Path.Combine(cliOut, "AudioClip", "stereo_pcm.wav")));

            // 1b) Original Vorbis encoding and the shared default WAV conversion
            var vorbisClip = audioClips["sine_vorbis"];
            Assert.Equal(AudioCompressionFormat.Vorbis, vorbisClip.m_CompressionFormat);
            var directOgg = new AudioClipConverter(vorbisClip).ConvertToOgg();
            Assert.NotNull(directOgg);
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(vorbisClip, vorbisClip.m_Name), preserveAudioOut, ctx, preserveAudioOptions));
            var serviceOggPath = Path.Combine(preserveAudioOut, "sine_vorbis.ogg");
            Assert.True(File.Exists(serviceOggPath));
            var serviceOgg = File.ReadAllBytes(serviceOggPath);
            Assert.Equal(directOgg, serviceOgg);
            ValidateOggVorbisStream(directOgg!, expectedChannels: 1, expectedSampleRate: 44100, minGranuleSamples: 20000, fixtureRelativePath + "/sine_vorbis");
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(vorbisClip, vorbisClip.m_Name), directOut, ctx, convertOptions));
            Assert.Equal(File.ReadAllBytes(Path.Combine(directOut, "sine_vorbis.wav")),
                File.ReadAllBytes(Path.Combine(cliOut, "AudioClip", "sine_vorbis.wav")));

            // 1c) sine_adpcm -> .wav via AudioClipConverter, AssetExportService (ConvertAudio=true), and CLI
            var adpcmClip = audioClips["sine_adpcm"];
            Assert.Equal(AudioCompressionFormat.ADPCM, adpcmClip.m_CompressionFormat);
            var directAdpcmWav = new AudioClipConverter(adpcmClip).ConvertToWav();
            Assert.NotNull(directAdpcmWav);
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(adpcmClip, adpcmClip.m_Name), directOut, ctx, convertOptions));
            var serviceAdpcmPath = Path.Combine(directOut, "sine_adpcm.wav");
            var cliAdpcmPath = Path.Combine(cliOut, "AudioClip", "sine_adpcm.wav");
            Assert.True(File.Exists(serviceAdpcmPath));
            Assert.True(File.Exists(cliAdpcmPath));
            var serviceAdpcmWav = File.ReadAllBytes(serviceAdpcmPath);
            var cliAdpcmWav = File.ReadAllBytes(cliAdpcmPath);
            Assert.Equal(directAdpcmWav, serviceAdpcmWav);
            Assert.Equal(directAdpcmWav, cliAdpcmWav);
            ValidateDecodedSineWav(directAdpcmWav!, expectedChannels: 1, expectedSampleRate: 44100, expectedFreqHz: 440.0, fixtureRelativePath + "/sine_adpcm");

            // 2) MonoBehaviour JSON (fixture_data AND FixtureBehaviour) via AssetExportService AND CLI
            var fixtureData = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name == "fixture_data");
            var fixtureBehaviour = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name != "fixture_data");

            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(fixtureData, "fixture_data"), directOut, ctx, convertOptions));
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(fixtureBehaviour, "FixtureBehaviour"), directOut, ctx, convertOptions));

            foreach (var fixtureDataJsonPath in new[]
            {
                Path.Combine(directOut, "fixture_data.json"),
                Path.Combine(cliOut, "MonoBehaviour", "fixture_data.json")
            })
            {
                Assert.True(File.Exists(fixtureDataJsonPath), $"{fixtureRelativePath}: missing {fixtureDataJsonPath}");
                var jsonText = File.ReadAllText(fixtureDataJsonPath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(jsonText);
                Assert.Equal("fixture data", doc.RootElement.GetProperty("title").GetString());
                var nums = doc.RootElement.GetProperty("numbers").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                Assert.Equal(new[] { 5, 6, 7 }, nums);
                if (expectSerializeReference)
                {
                    Assert.Contains("FixtureSquare", jsonText, StringComparison.Ordinal);
                    Assert.Contains("\"side\": 11", jsonText, StringComparison.Ordinal);
                }
            }

            var cliMonoFiles = Directory.GetFiles(Path.Combine(cliOut, "MonoBehaviour"), "*.json");
            Assert.Equal(2, cliMonoFiles.Length);
            var cliFixtureBehaviourJsonPath = Assert.Single(cliMonoFiles, p => !Path.GetFileName(p).Equals("fixture_data.json", StringComparison.OrdinalIgnoreCase));

            foreach (var behaviourJsonPath in new[]
            {
                Path.Combine(directOut, "FixtureBehaviour.json"),
                cliFixtureBehaviourJsonPath
            })
            {
                Assert.True(File.Exists(behaviourJsonPath), $"{fixtureRelativePath}: missing {behaviourJsonPath}");
                var jsonText = File.ReadAllText(behaviourJsonPath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(jsonText);
                var root = doc.RootElement;
                Assert.Equal(42, root.GetProperty("intValue").GetInt32());
                Assert.Equal(3.25f, root.GetProperty("floatValue").GetSingle(), 4);
                Assert.Equal(-1234567890123L, root.GetProperty("longValue").GetInt64());
                var flagEl = root.GetProperty("flag");
                Assert.True(flagEl.ValueKind == JsonValueKind.True || (flagEl.ValueKind == JsonValueKind.Number && flagEl.GetInt32() == 1));
                Assert.Equal(200, root.GetProperty("smallByte").GetInt32());
                Assert.Equal("hello fixture", root.GetProperty("text").GetString());
                Assert.Equal(5, root.GetProperty("mode").GetInt32());
                Assert.Equal(new[] { "a", "b" }, root.GetProperty("names").EnumerateArray().Select(e => e.GetString()).ToArray());
                Assert.Equal(9, root.GetProperty("nested").GetProperty("id").GetInt32());
                Assert.Equal("nested", root.GetProperty("nested").GetProperty("tag").GetString());
                var nestedArr = root.GetProperty("nestedArray").EnumerateArray().ToArray();
                Assert.Equal(2, nestedArr.Length);
                Assert.Equal("one", nestedArr[0].GetProperty("tag").GetString());
                Assert.Equal("two", nestedArr[1].GetProperty("tag").GetString());
                // [SerializeReference] polymorphic instances serialized in ManagedReferencesRegistry (v1 on 2019.4, v2 on 2020.3+)
                if (expectSerializeReference)
                {
                    Assert.Contains("FixtureCircle", jsonText, StringComparison.Ordinal);
                    Assert.Contains("\"label\": \"main\"", jsonText, StringComparison.Ordinal);
                    Assert.Contains("FixtureSquare", jsonText, StringComparison.Ordinal);
                    Assert.Contains("\"side\": 3", jsonText, StringComparison.Ordinal);
                    Assert.Contains("\"label\": \"small\"", jsonText, StringComparison.Ordinal);
                }
            }

            // 3) AnimationClip .anim YAML + AnimationClipMetadataService JSON metadata
            var animClip = Assert.Single(sf.Objects.OfType<AnimationClip>());
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(animClip, animClip.m_Name), directOut, ctx, convertOptions));
            foreach (var animPath in new[]
            {
                Path.Combine(directOut, "fixture_move.anim"),
                Path.Combine(cliOut, "AnimationClip", "fixture_move.anim")
            })
            {
                var animText = File.ReadAllText(animPath, Encoding.UTF8);
                Assert.Contains("%YAML 1.1", animText, StringComparison.Ordinal);
                Assert.Contains("AnimationClip:", animText, StringComparison.Ordinal);
                Assert.Contains("m_Name: fixture_move", animText, StringComparison.Ordinal);
                Assert.Contains("m_SampleRate: 60", animText, StringComparison.Ordinal);
                Assert.Contains("m_StopTime: 1", animText, StringComparison.Ordinal);
                Assert.Contains("path: child", animText, StringComparison.Ordinal);
            }

            var clipMeta = AnimationClipMetadataService.ExtractMetadata(animClip, ctx.BonePathHash);
            Assert.Equal("fixture_move", clipMeta.Name);
            Assert.Equal(60f, clipMeta.SampleRate);
            Assert.Equal(1f, clipMeta.StopTime);
            Assert.Equal(1f, clipMeta.DurationSeconds, precision: 4);
            Assert.Equal(2, clipMeta.Curves.TotalGenericBindings);
            Assert.Equal(1, clipMeta.Curves.TransformPositionBindings);
            Assert.Equal(1, clipMeta.Curves.TransformEulerBindings);
            Assert.Contains("child", clipMeta.AnimatedPaths);

            var clipMetaJson = AnimationClipMetadataService.SerializeToJson(clipMeta);
            using (var metaDoc = JsonDocument.Parse(clipMetaJson))
            {
                Assert.Equal("fixture_move", metaDoc.RootElement.GetProperty("name").GetString());
                Assert.Equal(60f, metaDoc.RootElement.GetProperty("sampleRate").GetSingle(), 4);
                Assert.Equal(1f, metaDoc.RootElement.GetProperty("durationSeconds").GetSingle(), 4);
                Assert.Equal(2, metaDoc.RootElement.GetProperty("curves").GetProperty("totalGenericBindings").GetInt32());
            }

            var clipMetaDir = Path.Combine(temp.Path, "clip_meta");
            var batchMeta = AnimationClipMetadataService.ExportBatchMetadataJson(new[] { animClip }, clipMetaDir, ctx.BonePathHash);
            Assert.Equal(1, batchMeta.ExportedCount);
            Assert.Empty(batchMeta.Errors);
            var exportedMetaPath = Assert.Single(batchMeta.ExportedFiles);
            Assert.EndsWith("fixture_move.anim.json", exportedMetaPath, StringComparison.OrdinalIgnoreCase);
            using (var fileMetaDoc = JsonDocument.Parse(File.ReadAllText(exportedMetaPath, Encoding.UTF8)))
            {
                Assert.Equal("fixture_move", fileMetaDoc.RootElement.GetProperty("name").GetString());
            }

            // 4) AnimatorController .controller YAML + AnimatorGraphService .dot & .json
            var controller = Assert.Single(sf.Objects.OfType<AnimatorController>());
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(controller, controller.m_Name), directOut, ctx, convertOptions));
            foreach (var ctrlPath in new[]
            {
                Path.Combine(directOut, "fixture_ctrl.controller"),
                Path.Combine(cliOut, "AnimatorController", "fixture_ctrl.controller")
            })
            {
                var ctrlText = File.ReadAllText(ctrlPath, Encoding.UTF8);
                Assert.Contains("%YAML 1.1", ctrlText, StringComparison.Ordinal);
                Assert.Contains("AnimatorController:", ctrlText, StringComparison.Ordinal);
                Assert.Contains("m_Name: \"fixture_ctrl\"", ctrlText, StringComparison.Ordinal);
                Assert.Contains("AnimatorStateMachine:", ctrlText, StringComparison.Ordinal);
                Assert.Contains("AnimatorState:", ctrlText, StringComparison.Ordinal);
                Assert.Contains("m_Name: \"fixture_move\"", ctrlText, StringComparison.Ordinal);
                Assert.True(File.Exists(ctrlPath + ".meta"), $"Missing controller meta: {ctrlPath}.meta");
                var companionDir = Path.Combine(Path.GetDirectoryName(ctrlPath)!, "Animations");
                Assert.Contains(
                    Directory.GetFiles(companionDir, "fixture_move_*.anim"),
                    animPath => File.Exists(animPath + ".meta"));
            }

            var graphDoc = AnimatorGraphService.BuildDocument(controller);
            Assert.Equal("fixture_ctrl", graphDoc.ControllerName);
            Assert.NotEmpty(graphDoc.Layers);
            Assert.Contains(graphDoc.Layers[0].States, s => s.PrimaryClipName == "fixture_move");

            var dotPath = Path.Combine(temp.Path, "fixture_ctrl.dot");
            var graphJsonPath = Path.Combine(temp.Path, "fixture_ctrl.graph.json");
            AnimatorGraphService.WriteGraphvizDotFile(graphDoc, dotPath);
            AnimatorGraphService.ExportToJson(graphDoc, graphJsonPath);

            var dotText = File.ReadAllText(dotPath, Encoding.UTF8);
            Assert.StartsWith("digraph \"fixture_ctrl\" {", dotText, StringComparison.Ordinal);
            Assert.Contains("L0_ENTRY [label=\"Entry\"", dotText, StringComparison.Ordinal);
            Assert.Contains("L0_S0 [label=", dotText, StringComparison.Ordinal);
            Assert.Contains("L0_ENTRY -> L0_S0", dotText, StringComparison.Ordinal);
            Assert.Contains("fixture_move", dotText, StringComparison.Ordinal);

            using (var graphJson = JsonDocument.Parse(File.ReadAllText(graphJsonPath, Encoding.UTF8)))
            {
                Assert.Equal("fixture_ctrl", graphJson.RootElement.GetProperty("controllerName").GetString());
                var layers = graphJson.RootElement.GetProperty("layers");
                Assert.Equal(1, layers.GetArrayLength());
                Assert.Contains("fixture_move", layers[0].GetRawText(), StringComparison.Ordinal);
            }

            // 5) Material .mat YAML (fixture_mat & fixture_standard) via AssetExportService AND CLI
            var materials = sf.Objects.OfType<Material>().ToDictionary(m => m.m_Name, m => m, StringComparer.Ordinal);
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(materials["fixture_mat"], "fixture_mat"), directOut, ctx, convertOptions));
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(materials["fixture_standard"], "fixture_standard"), directOut, ctx, convertOptions));

            foreach (var matPath in new[]
            {
                Path.Combine(directOut, "fixture_mat.mat"),
                Path.Combine(cliOut, "Material", "fixture_mat.mat")
            })
            {
                var matText = File.ReadAllText(matPath, Encoding.UTF8);
                Assert.Contains("%YAML 1.1", matText, StringComparison.Ordinal);
                Assert.Contains("Material:", matText, StringComparison.Ordinal);
                Assert.Contains("m_Name: fixture_mat", matText, StringComparison.Ordinal);
                Assert.Contains("- _Tint: {r: 0.1, g: 0.2, b: 0.3, a: 0.4}", matText, StringComparison.Ordinal);
                Assert.Contains("- _Strength: 1.75", matText, StringComparison.Ordinal);
                Assert.Contains("- _MainTex:", matText, StringComparison.Ordinal);
            }

            foreach (var stdMatPath in new[]
            {
                Path.Combine(directOut, "fixture_standard.mat"),
                Path.Combine(cliOut, "Material", "fixture_standard.mat")
            })
            {
                var stdMatText = File.ReadAllText(stdMatPath, Encoding.UTF8);
                Assert.Contains("%YAML 1.1", stdMatText, StringComparison.Ordinal);
                Assert.Contains("Material:", stdMatText, StringComparison.Ordinal);
                Assert.Contains("m_Name: fixture_standard", stdMatText, StringComparison.Ordinal);
                Assert.Contains("m_Shader: {fileID: 46, guid: 0000000000000000f0000000000000000, type: 0}", stdMatText, StringComparison.Ordinal);
                Assert.Contains("- _Color: {r: 0, g: 1, b: 1, a: 1}", stdMatText, StringComparison.Ordinal);
            }

            // 6) Shader .shader export (Fixture/Unlit & Standard) incl. Windows DXBC disassembly
            foreach (var shader in sf.Objects.OfType<Shader>())
            {
                var name = shader.m_ParsedForm?.m_Name ?? shader.m_Name;
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(shader, name), directOut, ctx, convertOptions));
            }

            foreach (var (shaderFile, expectedHeader, extraTokens) in new[]
            {
                ("Fixture_Unlit.shader", "Shader \"Fixture/Unlit\"", new[] { "_Tint", "_Strength" }),
                ("Standard.shader", "Shader \"Standard\"", Array.Empty<string>())
            })
            {
                foreach (var shaderPath in new[]
                {
                    Path.Combine(directOut, shaderFile),
                    Path.Combine(cliOut, "Shader", shaderFile)
                })
                {
                    Assert.True(File.Exists(shaderPath), $"{fixtureRelativePath}: missing exported shader {shaderPath}");
                    var shaderText = File.ReadAllText(shaderPath, Encoding.UTF8);
                    Assert.Contains(expectedHeader, shaderText, StringComparison.Ordinal);
                    foreach (var token in extraTokens)
                    {
                        Assert.Contains(token, shaderText, StringComparison.Ordinal);
                    }

                    if (OperatingSystem.IsWindows())
                    {
                        Assert.Contains("vs_4_0", shaderText, StringComparison.Ordinal);
                        Assert.Contains("ps_4_0", shaderText, StringComparison.Ordinal);
                        Assert.DoesNotContain("disassembly not supported", shaderText, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
        }

        [Fact]
        public void RealUnity6000_5PlayerAndSpritesFixtures_ExportContentVerification()
        {

            // 1) Real Unity 6000.5 Mono player with external .resS and .resource
            using (var playerManager = new AssetsManager())
            {
                playerManager.LoadFiles(UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets"));
                var playerSf = Assert.Single(playerManager.assetsFileList);

                var streamedTextures = playerSf.Objects.OfType<Texture2D>()
                    .Where(t => t.m_StreamData is { size: > 0 } && !string.IsNullOrEmpty(t.m_StreamData.path))
                    .ToList();
                Assert.NotEmpty(streamedTextures);
                foreach (var tex in streamedTextures)
                {
                    using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
                    Assert.NotNull(pngStream);
                    using var bmp = SKBitmap.Decode(pngStream!.ToArray());
                    Assert.NotNull(bmp);
                    Assert.Equal(tex.m_Width, bmp!.Width);
                    Assert.Equal(tex.m_Height, bmp.Height);
                }

                var streamedPcmClips = playerSf.Objects.OfType<AudioClip>()
                    .Where(a => !string.IsNullOrEmpty(a.m_Source) && a.m_CompressionFormat == AudioCompressionFormat.PCM)
                    .ToList();
                Assert.NotEmpty(streamedPcmClips);
                foreach (var clip in streamedPcmClips)
                {
                    var wav = new AudioClipConverter(clip).ConvertToWav();
                    Assert.NotNull(wav);
                    Assert.Equal("RIFF", Encoding.ASCII.GetString(wav!, 0, 4));
                    Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
                    Assert.True(wav.Length > 44);
                }
            }

            // 2) Real Unity 6000.5 Windows & Android SpriteAtlas bundles (including Android ETC_RGB4 + split alpha)
            foreach (var spriteBundle in new[] { "6000.5/StandaloneWindows64/sprites", "6000.5/Android/sprites" })
            {
                SpriteHelper.ClearAtlasCache();
                try
                {
                    using var spriteManager = new AssetsManager();
                    spriteManager.LoadFiles(UnityFixtureCorpus.File(spriteBundle));
                    var spriteSf = Assert.Single(spriteManager.assetsFileList);
                    var sprites = spriteSf.Objects.OfType<Sprite>().ToList();
                    Assert.Equal(12, sprites.Count);

                    foreach (var sprite in sprites)
                    {
                        using var img = sprite.GetImage();
                        Assert.NotNull(img);
                        Assert.True(img!.Width > 0 && img.Height > 0, $"{spriteBundle}/{sprite.m_Name} had empty dimensions");
                        using var pngStream = img.ConvertToStream(ImageFormat.Png);
                        Assert.NotNull(pngStream);
                        using var decoded = SKBitmap.Decode(pngStream!.ToArray());
                        Assert.NotNull(decoded);
                        Assert.Equal(img.Width, decoded!.Width);
                        Assert.Equal(img.Height, decoded.Height);
                    }
                }
                finally
                {
                    SpriteHelper.ClearAtlasCache();
                }
            }
        }

        [Theory]
        [InlineData("2019.4/StandaloneWindows64/sprites", false)]
        [InlineData("2021.3/StandaloneWindows64/sprites", false)]
        [InlineData("2022.3/StandaloneWindows64/sprites", false)]
        [InlineData("2022.3/Android/sprites", true)]
        [InlineData("6000.0/StandaloneWindows64/sprites", false)]
        [InlineData("6000.5/StandaloneWindows64/sprites", false)]
        [InlineData("6000.5/Android/sprites", true)]
        public void RealUnitySpritesAndAtlasFixtures_ExtractAllSpritesWithValidPngDimensionsAndPixels(
            string spriteBundleRelativePath,
            bool isLossyAndroidAtlas)
        {
            var expectedShapes = new Dictionary<string, (int Width, int Height)>(StringComparer.Ordinal)
            {
                ["wide_a"] = (96, 20),
                ["tall_b"] = (20, 96),
                ["wide_c"] = (72, 18),
                ["tall_d"] = (18, 72),
                ["box_e"] = (40, 28),
                ["box_f"] = (28, 40),
                ["wide_g"] = (120, 14),
                ["tall_h"] = (14, 120),
                ["ring_i"] = (48, 48),
                ["ell_j"] = (50, 34),
                ["ell_k"] = (34, 50),
                ["bar_l"] = (88, 24)
            };

            SpriteHelper.ClearAtlasCache();
            try
            {
                using var manager = new AssetsManager();
                manager.LoadFiles(UnityFixtureCorpus.File(spriteBundleRelativePath));
                var sf = Assert.Single(manager.assetsFileList);

                // Verify exact-byte object read and exact TypeTree match on every object in the bundle.
                foreach (var info in sf.m_Objects)
                {
                    var reader = new ObjectReader(sf.reader, sf, info);
                    reader.Reset();
                    AssetsManager.CreateObjectFromReader(reader);
                    long consumed = reader.Position - info.byteStart;
                    Assert.True(consumed <= info.byteSize, $"{spriteBundleRelativePath}: {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                    if (reader.type is ClassIDType.Sprite or ClassIDType.Texture2D)
                    {
                        Assert.Equal(info.byteSize, consumed);
                    }
                    if (info.serializedType?.m_Type != null)
                    {
                        reader.Reset();
                        TypeTreeHelper.ReadType(info.serializedType.m_Type, reader);
                        Assert.Equal(info.byteSize, reader.Position - info.byteStart);
                    }
                }

                var atlas = Assert.Single(sf.Objects.OfType<SpriteAtlas>());
                Assert.Equal("FixtureAtlas", atlas.m_Name);
                Assert.Equal(12, atlas.m_PackedSprites.Length);

                if (isLossyAndroidAtlas)
                {
                    var atlasTextures = sf.Objects.OfType<Texture2D>().ToList();
                    Assert.Equal(2, atlasTextures.Count);
                    Assert.All(atlasTextures, t => Assert.Equal(TextureFormat.ETC_RGB4, t.m_TextureFormat));
                    Assert.Contains(atlasTextures, t => t.m_Name.EndsWith("_alpha", StringComparison.Ordinal));
                }

                var sprites = sf.Objects.OfType<Sprite>().ToDictionary(s => s.m_Name, s => s, StringComparer.Ordinal);
                Assert.Equal(12, sprites.Count);

                foreach (var (name, (expectedW, expectedH)) in expectedShapes)
                {
                    Assert.True(sprites.TryGetValue(name, out var sprite), $"{spriteBundleRelativePath}: missing sprite '{name}'.");

                    // 1) Default extraction via SpriteHelper
                    using (var img = sprite!.GetImage())
                    {
                        Assert.NotNull(img);
                        Assert.InRange(img!.Width, 1, expectedW);
                        Assert.InRange(img.Height, 1, expectedH);
                        using var pngStream = img.ConvertToStream(ImageFormat.Png);
                        Assert.NotNull(pngStream);
                        var pngBytes = pngStream!.ToArray();
                        Assert.True(pngBytes.Length > 8 && pngBytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
                        using var decoded = SKBitmap.Decode(pngBytes);
                        Assert.NotNull(decoded);
                        Assert.Equal(img.Width, decoded!.Width);
                        Assert.Equal(img.Height, decoded.Height);

                        bool hasOpaque = false;
                        bool hasTransparent = false;
                        for (int y = 0; y < decoded.Height && (!hasOpaque || !hasTransparent); y++)
                        {
                            for (int x = 0; x < decoded.Width; x++)
                            {
                                byte a = decoded.GetPixel(x, y).Alpha;
                                if (a >= 200) hasOpaque = true;
                                if (a <= (isLossyAndroidAtlas ? 20 : 0)) hasTransparent = true;
                            }
                        }
                        Assert.True(hasOpaque, $"{spriteBundleRelativePath}/{name}: expected opaque sprite pixels.");
                        Assert.True(hasTransparent, $"{spriteBundleRelativePath}/{name}: expected transparent notch pixels.");
                    }

                    // 2) Full original rect extraction verifies exact source dimensions and known marker/notch pixels
                    using (var padded = sprite.GetImage(new SpriteExtractionOptions { PreserveOriginalRect = true }))
                    {
                        Assert.NotNull(padded);
                        Assert.Equal(expectedW, padded!.Width);
                        Assert.Equal(expectedH, padded.Height);
                        using var pngStream = padded.ConvertToStream(ImageFormat.Png);
                        Assert.NotNull(pngStream);
                        using var decoded = SKBitmap.Decode(pngStream!.ToArray());
                        Assert.NotNull(decoded);
                        Assert.Equal(expectedW, decoded!.Width);
                        Assert.Equal(expectedH, decoded.Height);

                        // White opaque 4x4 marker at Unity (x < 4, y > h - 5) -> top-left (1, 1) after vertical flip
                        var marker = decoded.GetPixel(1, 1);
                        int minChannel = isLossyAndroidAtlas ? 215 : 245;
                        Assert.True(marker.Red >= minChannel && marker.Green >= minChannel && marker.Blue >= minChannel && marker.Alpha >= minChannel,
                            $"{spriteBundleRelativePath}/{name}: expected white marker at (1,1), got RGBA({marker.Red},{marker.Green},{marker.Blue},{marker.Alpha})");

                        // Transparent notch at Unity (x > 2w/3, y < h/3) -> bottom-right (w - 2, h - 2) after flip
                        var notch = decoded.GetPixel(expectedW - 2, expectedH - 2);
                        Assert.True(notch.Alpha <= (isLossyAndroidAtlas ? 20 : 0),
                            $"{spriteBundleRelativePath}/{name}: expected transparent notch at ({expectedW - 2},{expectedH - 2}), got alpha={notch.Alpha}");
                    }
                }

                // 3) SpriteAtlas batch export produces 12 PNGs and valid metadata manifest
                using var temp = new TempDirectory();
                var batchResult = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(
                    atlas,
                    temp.Path,
                    new SpriteAtlasExportOptions
                    {
                        ImageFormat = ImageFormat.Png,
                        PreserveOriginalRect = true
                    });
                Assert.Equal(12, batchResult.TotalSprites);
                Assert.Equal(12, batchResult.ExportedImages);
                Assert.Equal(0, batchResult.FailedImages);
                Assert.NotNull(batchResult.ManifestPath);
                Assert.True(File.Exists(batchResult.ManifestPath));
                using var manifestDoc = JsonDocument.Parse(File.ReadAllText(batchResult.ManifestPath!, Encoding.UTF8));
                Assert.Equal("FixtureAtlas", manifestDoc.RootElement.GetProperty("atlasName").GetString());
                Assert.Equal(12, manifestDoc.RootElement.GetProperty("sprites").GetArrayLength());
            }
            finally
            {
                SpriteHelper.ClearAtlasCache();
            }
        }

        [Fact]
        public void RealUnity56LegacySpritesFixture_ExtractAllSpritesAndSpriteRendererWithExactBinaryReads()
        {
            const string spriteBundleRelativePath = "5.6/StandaloneWindows64/sprites";
            var expectedShapes = new Dictionary<string, (int Width, int Height)>(StringComparer.Ordinal)
            {
                ["wide_a"] = (96, 20),
                ["tall_b"] = (20, 96),
                ["wide_c"] = (72, 18),
                ["tall_d"] = (18, 72),
                ["box_e"] = (40, 28),
                ["box_f"] = (28, 40),
                ["wide_g"] = (120, 14),
                ["tall_h"] = (14, 120),
                ["ring_i"] = (48, 48),
                ["ell_j"] = (50, 34),
                ["ell_k"] = (34, 50),
                ["bar_l"] = (88, 24)
            };

            SpriteHelper.ClearAtlasCache();
            try
            {
                using var manager = new AssetsManager();
                manager.LoadFiles(UnityFixtureCorpus.File(spriteBundleRelativePath));
                var sf = Assert.Single(manager.assetsFileList);

                Assert.StartsWith("5.6.7f1", sf.unityVersion, StringComparison.Ordinal);
                Assert.Equal(SerializedFileFormatVersion.RefactorTypeData, sf.header.m_Version);

                var spriteRendererObj = Assert.Single(sf.Objects, o => o.type == ClassIDType.SpriteRenderer);
                var spriteRendererDict = spriteRendererObj.ToType();
                Assert.NotNull(spriteRendererDict);
                var spriteRef = Assert.IsAssignableFrom<System.Collections.IDictionary>(spriteRendererDict!["m_Sprite"]);
                long boundSpritePathId = Convert.ToInt64(spriteRef["m_PathID"], CultureInfo.InvariantCulture);
                Assert.True(sf.TryGetObject(boundSpritePathId, out var boundSpriteObj));
                var boundSprite = Assert.IsType<Sprite>(boundSpriteObj);
                Assert.Equal("wide_a", boundSprite.m_Name);

                // Verify exact-byte reads both with embedded TypeTrees and with TypeTrees stripped.
                foreach (bool stripTypeTree in new[] { false, true })
                {
                    if (stripTypeTree)
                    {
                        foreach (var st in sf.m_Types) st.m_Type = null;
                    }

                    foreach (var info in sf.m_Objects)
                    {
                        var reader = new ObjectReader(sf.reader, sf, info);
                        reader.Reset();
                        AssetsManager.CreateObjectFromReader(reader);
                        long consumed = reader.Position - info.byteStart;
                        Assert.True(consumed <= info.byteSize, $"{spriteBundleRelativePath} (strip={stripTypeTree}): {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                        if (reader.type is ClassIDType.Sprite or ClassIDType.Texture2D)
                        {
                            Assert.Equal(info.byteSize, consumed);
                        }
                        if (!stripTypeTree && info.serializedType?.m_Type != null)
                        {
                            reader.Reset();
                            TypeTreeHelper.ReadType(info.serializedType.m_Type, reader);
                            Assert.Equal(info.byteSize, reader.Position - info.byteStart);
                        }
                    }
                }

                var sprites = sf.Objects.OfType<Sprite>().ToDictionary(s => s.m_Name, s => s, StringComparer.Ordinal);
                Assert.Equal(12, sprites.Count);

                foreach (var (name, (expectedW, expectedH)) in expectedShapes)
                {
                    Assert.True(sprites.TryGetValue(name, out var sprite), $"{spriteBundleRelativePath}: missing sprite '{name}'.");

                    using (var img = sprite!.GetImage())
                    {
                        Assert.NotNull(img);
                        Assert.InRange(img!.Width, 1, expectedW);
                        Assert.InRange(img.Height, 1, expectedH);
                        using var pngStream = img.ConvertToStream(ImageFormat.Png);
                        Assert.NotNull(pngStream);
                        using var decoded = SKBitmap.Decode(pngStream!.ToArray());
                        Assert.NotNull(decoded);
                        Assert.Equal(img.Width, decoded!.Width);
                        Assert.Equal(img.Height, decoded.Height);
                    }

                    using (var padded = sprite.GetImage(new SpriteExtractionOptions { PreserveOriginalRect = true }))
                    {
                        Assert.NotNull(padded);
                        Assert.Equal(expectedW, padded!.Width);
                        Assert.Equal(expectedH, padded.Height);
                        using var pngStream = padded.ConvertToStream(ImageFormat.Png);
                        Assert.NotNull(pngStream);
                        using var decoded = SKBitmap.Decode(pngStream!.ToArray());
                        Assert.NotNull(decoded);
                        Assert.Equal(expectedW, decoded!.Width);
                        Assert.Equal(expectedH, decoded.Height);

                        var marker = decoded.GetPixel(1, 1);
                        Assert.True(marker.Red >= 245 && marker.Green >= 245 && marker.Blue >= 245 && marker.Alpha >= 245,
                            $"{spriteBundleRelativePath}/{name}: expected white marker at (1,1), got RGBA({marker.Red},{marker.Green},{marker.Blue},{marker.Alpha})");

                        var notch = decoded.GetPixel(expectedW - 2, expectedH - 2);
                        Assert.Equal(0, notch.Alpha);
                    }
                }
            }
            finally
            {
                SpriteHelper.ClearAtlasCache();
            }
        }

        [Fact]
        public void Unity56_TextAssetPathName_AndD3D9ShaderDisassembly_VerifiedOnRealAndSyntheticData()
        {
            // 1) Real Unity 5.6 stripped-TypeTree bundle: TextAsset consumes exact bytes including m_PathName
            using (var manager = new AssetsManager())
            {
                manager.LoadFiles(UnityFixtureCorpus.File("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture"));
                var sf = Assert.Single(manager.assetsFileList);
                foreach (var info in sf.m_Objects.Where(o => o.classID == (int)ClassIDType.TextAsset))
                {
                    var reader = new ObjectReader(sf.reader, sf, info);
                    reader.Reset();
                    var ta = new TextAsset(reader);
                    Assert.Equal(info.byteSize, reader.Position - info.byteStart);
                    Assert.NotNull(ta.m_PathName);
                }

                // 2) Real Unity 5.6 Shader contains D3D9 + D3D11 subprograms and disassembles both on Windows
                var unlit = Assert.Single(sf.Objects.OfType<Shader>(), s => s.m_ParsedForm?.m_Name == "Fixture/Unlit");
                var shaderText = unlit.Convert();
                Assert.Contains("SubProgram \"d3d9 \"", shaderText, StringComparison.Ordinal);
                Assert.Contains("SubProgram \"d3d11 \"", shaderText, StringComparison.Ordinal);
                if (OperatingSystem.IsWindows())
                {
                    Assert.Contains("vs_3_0", shaderText, StringComparison.Ordinal);
                    Assert.Contains("ps_3_0", shaderText, StringComparison.Ordinal);
                    Assert.Contains("vs_4_0", shaderText, StringComparison.Ordinal);
                    Assert.Contains("ps_4_0", shaderText, StringComparison.Ordinal);
                    Assert.DoesNotContain("disassembly not supported", shaderText, StringComparison.OrdinalIgnoreCase);
                }
            }

            // 3) Synthetic Unity 5.6 TextAsset with non-empty m_PathName parses both m_Script and m_PathName cleanly
            byte[] payload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, "legacy_note");
                WriteAlignedString(bw, "legacy body");
                WriteAlignedString(bw, "Assets/Text/legacy_note.txt");
                payload = ms.ToArray();
            }

            var sfBytes = BuildSerializedFile(
                "5.6.7f1",
                SerializedFileFormatVersion.RefactorTypeData,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: false,
                new[] { new SyntheticObjectSpec(101L, (int)ClassIDType.TextAsset, payload) });

            using var temp = new TempDirectory();
            var path = Path.Combine(temp.Path, "legacy_text.assets");
            File.WriteAllBytes(path, sfBytes);
            using var synthManager = new AssetsManager();
            synthManager.LoadFiles(path);
            var synthSf = Assert.Single(synthManager.assetsFileList);
            var synthInfo = Assert.Single(synthSf.m_Objects);
            var synthReader = new ObjectReader(synthSf.reader, synthSf, synthInfo);
            synthReader.Reset();
            var synthText = new TextAsset(synthReader);
            Assert.Equal(synthInfo.byteSize, synthReader.Position - synthInfo.byteStart);
            Assert.Equal("legacy_note", synthText.m_Name);
            Assert.Equal("legacy body", Encoding.UTF8.GetString(synthText.m_Script));
            Assert.Equal("Assets/Text/legacy_note.txt", synthText.m_PathName);
        }

        [Theory]
        [InlineData("5.6/player-mono/sharedassets0.assets", "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData)]
        [InlineData("2019.4/player-mono/sharedassets0.assets", "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies)]
        [InlineData("2022.3/player-mono/sharedassets0.assets", "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport)]
        [InlineData("6000.5/player-mono/sharedassets0.assets", "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree)]
        public void RealUnityMonoPlayerFixtures_StreamedResSAndResourceExportVerification(
            string playerAssetsRelativePath,
            string expectedUnityVersion,
            SerializedFileFormatVersion expectedFormat)
        {
            using var manager = new AssetsManager();
            manager.LoadFiles(UnityFixtureCorpus.File(playerAssetsRelativePath));
            var sf = Assert.Single(manager.assetsFileList);

            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(BuildTarget.StandaloneWindows64, sf.m_TargetPlatform);

            var exactClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.AudioClip,
                ClassIDType.VideoClip,
                ClassIDType.TextAsset,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.AnimatorController
            };
            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{playerAssetsRelativePath}: {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (exactClasses.Contains(reader.type))
                {
                    Assert.Equal(info.byteSize, consumed);
                }
            }

            // 1) Streamed Texture2D assets backed by sibling .resS file decode to valid PNGs
            var streamedTextures = sf.Objects.OfType<Texture2D>()
                .Where(t => t.m_StreamData is { size: > 0 } && !string.IsNullOrEmpty(t.m_StreamData.path))
                .ToList();
            Assert.NotEmpty(streamedTextures);
            Assert.All(streamedTextures, t => Assert.EndsWith(".resS", t.m_StreamData!.path, StringComparison.OrdinalIgnoreCase));

            foreach (var tex in streamedTextures)
            {
                using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
                Assert.NotNull(pngStream);
                var pngBytes = pngStream!.ToArray();
                Assert.True(pngBytes.Length > 8 && pngBytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
                using var bmp = SKBitmap.Decode(pngBytes);
                Assert.NotNull(bmp);
                Assert.Equal(tex.m_Width, bmp!.Width);
                Assert.Equal(tex.m_Height, bmp.Height);
            }

            var rgbaTex = Assert.Single(streamedTextures, t => t.m_Name == "tex_rgba32");
            AssertTextureMatchesTruthPng(rgbaTex, UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));

            // 2) Streamed PCM AudioClip backed by sibling .resource file converts to valid RIFF/WAVE WAV matching Truth
            var streamedPcmClips = sf.Objects.OfType<AudioClip>()
                .Where(a => !string.IsNullOrEmpty(a.m_Source) && a.m_CompressionFormat == AudioCompressionFormat.PCM)
                .ToList();
            Assert.NotEmpty(streamedPcmClips);
            Assert.All(streamedPcmClips, a => Assert.EndsWith(".resource", a.m_Source, StringComparison.OrdinalIgnoreCase));

            foreach (var clip in streamedPcmClips)
            {
                var wav = new AudioClipConverter(clip).ConvertToWav();
                Assert.NotNull(wav);
                Assert.Equal("RIFF", Encoding.ASCII.GetString(wav!, 0, 4));
                Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
                Assert.True(wav.Length > 44);
            }

            var sinePcm = Assert.Single(streamedPcmClips, a => a.m_Name == "sine_pcm");
            var sineWav = new AudioClipConverter(sinePcm).ConvertToWav();
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")), sineWav);
        }

        [Theory]
        [InlineData("2019.4/StandaloneWindows64/hdr-terrain", "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies)]
        [InlineData("2021.3/StandaloneWindows64/hdr-terrain", "2021.3.45f2", SerializedFileFormatVersion.LargeFilesSupport)]
        [InlineData("2022.3/StandaloneWindows64/hdr-terrain", "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport)]
        [InlineData("6000.0/StandaloneWindows64/hdr-terrain", "6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport)]
        public void RealUnityHdrAndTerrainFixtures_ReadExportAndGeometryVerification(
            string fixtureRelativePath,
            string expectedUnityVersion,
            SerializedFileFormatVersion expectedFormat)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);
            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(BuildTarget.StandaloneWindows64, sf.m_TargetPlatform);

            // 1) Exact-byte read and TypeTree match for Texture2D, Terrain, TerrainData, TerrainLayer
            var checkedClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.Terrain,
                ClassIDType.TerrainData,
                ClassIDType.TerrainLayer
            };
            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fixtureRelativePath}: {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (checkedClasses.Contains(reader.type))
                {
                    Assert.Equal(info.byteSize, consumed);
                }

                if (info.serializedType?.m_Type != null)
                {
                    reader.Reset();
                    TypeTreeHelper.ReadType(info.serializedType.m_Type, reader);
                    Assert.Equal(info.byteSize, reader.Position - info.byteStart);
                }
            }

            // 2) Real HDR Texture2D verification: RGBAHalf (tex_hdr_half) and RGBAFloat (tex_hdr_float)
            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            var hdrHalf = textures["tex_hdr_half"];
            var hdrFloat = textures["tex_hdr_float"];

            Assert.Equal(TextureFormat.RGBAHalf, hdrHalf.m_TextureFormat);
            Assert.Equal(16, hdrHalf.m_Width);
            Assert.Equal(16, hdrHalf.m_Height);
            Assert.True(HdrTextureExporter.IsHdrFormat(hdrHalf.m_TextureFormat));

            Assert.Equal(TextureFormat.RGBAFloat, hdrFloat.m_TextureFormat);
            Assert.Equal(16, hdrFloat.m_Width);
            Assert.Equal(16, hdrFloat.m_Height);
            Assert.True(HdrTextureExporter.IsHdrFormat(hdrFloat.m_TextureFormat));

            static void AssertHdrHalfPixels(float[] rgba, string context)
            {
                Assert.Equal(16 * 16 * 4, rgba.Length);
                for (int outY = 0; outY < 16; outY++)
                {
                    int unityY = 15 - outY;
                    for (int x = 0; x < 16; x++)
                    {
                        int idx = (outY * 16 + x) * 4;
                        float expectedR = x * 0.25f;
                        float expectedG = unityY * 0.125f;
                        float expectedB = (x < 4 && unityY > 11) ? 2.5f : 0.5f;
                        Assert.True(MathF.Abs(rgba[idx + 0] - expectedR) <= 1e-3f, $"{context} ({x},{outY}) R={rgba[idx + 0]} != {expectedR}");
                        Assert.True(MathF.Abs(rgba[idx + 1] - expectedG) <= 1e-3f, $"{context} ({x},{outY}) G={rgba[idx + 1]} != {expectedG}");
                        Assert.True(MathF.Abs(rgba[idx + 2] - expectedB) <= 1e-3f, $"{context} ({x},{outY}) B={rgba[idx + 2]} != {expectedB}");
                        Assert.True(MathF.Abs(rgba[idx + 3] - 1.0f) <= 1e-3f, $"{context} ({x},{outY}) A={rgba[idx + 3]} != 1.0");
                    }
                }
            }

            static void AssertHdrFloatPixels(float[] rgba, string context)
            {
                Assert.Equal(16 * 16 * 4, rgba.Length);
                for (int outY = 0; outY < 16; outY++)
                {
                    int unityY = 15 - outY;
                    for (int x = 0; x < 16; x++)
                    {
                        int idx = (outY * 16 + x) * 4;
                        bool hotCorner = x < 4 && unityY > 11;
                        float expectedR = hotCorner ? 4.0f : x * 0.125f;
                        float expectedG = hotCorner ? 2.25f : unityY * 0.0625f;
                        float expectedB = hotCorner ? 1.5f : 0.25f + (x + unityY) * 0.0625f;
                        Assert.True(MathF.Abs(rgba[idx + 0] - expectedR) <= 1e-3f, $"{context} ({x},{outY}) R={rgba[idx + 0]} != {expectedR}");
                        Assert.True(MathF.Abs(rgba[idx + 1] - expectedG) <= 1e-3f, $"{context} ({x},{outY}) G={rgba[idx + 1]} != {expectedG}");
                        Assert.True(MathF.Abs(rgba[idx + 2] - expectedB) <= 1e-3f, $"{context} ({x},{outY}) B={rgba[idx + 2]} != {expectedB}");
                        Assert.True(MathF.Abs(rgba[idx + 3] - 1.0f) <= 1e-3f, $"{context} ({x},{outY}) A={rgba[idx + 3]} != 1.0");
                    }
                }
            }

            Assert.True(HdrTextureExporter.TryDecodeLinearRgbaFloat(hdrHalf, out var decodedHalf, out int hw, out int hh, out var halfMeta, flipVertical: true));
            Assert.Equal((16, 16), (hw, hh));
            Assert.NotNull(halfMeta);
            Assert.True(halfMeta!.PreservedTrueFloatRange);
            Assert.Equal(3.75f, halfMeta.MaxValue, precision: 3);
            AssertHdrHalfPixels(decodedHalf, $"{fixtureRelativePath}/tex_hdr_half decode");

            Assert.True(HdrTextureExporter.TryDecodeLinearRgbaFloat(hdrFloat, out var decodedFloat, out int fw, out int fh, out var floatMeta, flipVertical: true));
            Assert.Equal((16, 16), (fw, fh));
            Assert.NotNull(floatMeta);
            Assert.True(floatMeta!.PreservedTrueFloatRange);
            Assert.Equal(4.0f, floatMeta.MaxValue, precision: 3);
            AssertHdrFloatPixels(decodedFloat, $"{fixtureRelativePath}/tex_hdr_float decode");

            using var temp = new TempDirectory();

            foreach (var (tex, assertPixels) in new (Texture2D Tex, Action<float[], string> AssertPixels)[]
            {
                (hdrHalf, AssertHdrHalfPixels),
                (hdrFloat, AssertHdrFloatPixels)
            })
            {
                foreach (var exrFmt in new[] { ExrPixelFormat.HalfFloat, ExrPixelFormat.Float32 })
                {
                    var exrPath = Path.Combine(temp.Path, $"{tex.m_Name}_{exrFmt}.exr");
                    var exrRes = HdrTextureExporter.ExportTextureToExr(tex, exrPath, exrFmt, flipVertical: true);
                    Assert.True(exrRes.Success, $"{fixtureRelativePath}/{tex.m_Name} EXR ({exrFmt}) failed: {exrRes.ErrorMessage}");
                    Assert.NotNull(exrRes.Metadata);
                    Assert.True(exrRes.Metadata!.PreservedTrueFloatRange);
                    Assert.True(exrRes.Metadata.MaxValue > 1.0f);

                    var exrBytes = File.ReadAllBytes(exrPath);
                    Assert.Equal(HdrTextureExporter.ExrMagicNumber, BinaryPrimitives.ReadUInt32LittleEndian(exrBytes.AsSpan(0, 4)));
                    Assert.Equal(HdrTextureExporter.ExrVersion2SinglePartScanline, BinaryPrimitives.ReadUInt32LittleEndian(exrBytes.AsSpan(4, 4)));
                    using var exrMs = new MemoryStream(exrBytes);
                    Assert.True(HdrTextureExporter.TryReadExrForValidation(exrMs, out int exrW, out int exrH, out var exrFloats));
                    Assert.Equal((16, 16), (exrW, exrH));
                    assertPixels(exrFloats, $"{fixtureRelativePath}/{tex.m_Name} EXR-{exrFmt}");
                }

                var tiffPath = Path.Combine(temp.Path, $"{tex.m_Name}.tif");
                var tiffRes = HdrTextureExporter.ExportTextureToFloat32Tiff(tex, tiffPath, flipVertical: true);
                Assert.True(tiffRes.Success, $"{fixtureRelativePath}/{tex.m_Name} TIFF failed: {tiffRes.ErrorMessage}");
                Assert.NotNull(tiffRes.Metadata);
                Assert.True(tiffRes.Metadata!.PreservedTrueFloatRange);
                Assert.True(tiffRes.Metadata.MaxValue > 1.0f);

                var tiffFloats = ValidateAndReadFloat32Tiff(File.ReadAllBytes(tiffPath), 16, 16, $"{fixtureRelativePath}/{tex.m_Name} TIFF");
                assertPixels(tiffFloats, $"{fixtureRelativePath}/{tex.m_Name} TIFF");
            }

            // 3) Real Terrain, TerrainData, TerrainLayer parsing + heightmap + splatmap baking + GLB/FBX export
            var terrainGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureTerrain");
            var terrain = Assert.Single(sf.Objects.OfType<Terrain>());
            Assert.False(terrain.IsTruncated);
            Assert.True(terrain.Enabled);
            Assert.True(terrain.m_TerrainData.TryGet(out var terrainData));
            Assert.NotNull(terrainData);
            Assert.False(terrainData!.IsTruncated);
            Assert.Equal("fixture_terrain_data", terrainData.m_Name);
            Assert.True(terrainData.HasValidHeightmap);
            Assert.Equal(33, terrainData.m_Heightmap.m_Resolution);
            Assert.Equal(33, terrainData.m_Heightmap.EffectiveWidth);
            Assert.Equal(33, terrainData.m_Heightmap.EffectiveHeight);
            Assert.Equal(33 * 33, terrainData.m_Heightmap.m_Heights.Length);
            Assert.Equal(new Vector3(32f, 10f, 32f), terrainData.m_Heightmap.TerrainSize);

            // Verify all 33x33 heightmap samples match the generator hill formula (non-flat: edge ~0.1, center ~0.7)
            for (int y = 0; y < 33; y++)
            {
                for (int x = 0; x < 33; x++)
                {
                    float expectedNorm = 0.1f + 0.6f * MathF.Sin(MathF.PI * x / 32f) * MathF.Cos(MathF.PI * (y - 16) / 32f);
                    float actualNorm = terrainData.m_Heightmap.m_Heights[y * 33 + x] / 32766f;
                    Assert.True(MathF.Abs(actualNorm - expectedNorm) <= 0.002f,
                        $"{fixtureRelativePath}: height({x},{y})={actualNorm:F5}, expected {expectedNorm:F5}");
                }
            }

            // Verify 2 TerrainLayer references and their diffuse textures
            Assert.Equal(2, terrainData.m_SplatDatabase.m_TerrainLayers.Count);
            Assert.True(terrainData.m_SplatDatabase.m_TerrainLayers[0].TryGet(out var grassLayer));
            Assert.True(terrainData.m_SplatDatabase.m_TerrainLayers[1].TryGet(out var rockLayer));
            Assert.False(grassLayer!.IsTruncated);
            Assert.False(rockLayer!.IsTruncated);
            Assert.Equal("layer_grass", grassLayer.m_Name);
            Assert.Equal("layer_rock", rockLayer.m_Name);
            Assert.Equal(new Vector2(4f, 4f), grassLayer.m_TileSize);
            Assert.Equal(new Vector2(0f, 0f), grassLayer.m_TileOffset);
            Assert.Equal(0.2f, grassLayer.m_Smoothness, precision: 3);
            Assert.Equal(new Vector2(8f, 8f), rockLayer.m_TileSize);
            Assert.Equal(new Vector2(1f, 0.5f), rockLayer.m_TileOffset);
            Assert.Equal(0.4f, rockLayer.m_Smoothness, precision: 3);
            Assert.True(grassLayer.m_DiffuseTexture.TryGet(out var grassTex));
            Assert.True(rockLayer.m_DiffuseTexture.TryGet(out var rockTex));
            Assert.Equal("tex_terrain_grass", grassTex!.m_Name);
            Assert.Equal((16, 16), (grassTex.m_Width, grassTex.m_Height));
            Assert.Equal("tex_terrain_rock", rockTex!.m_Name);
            Assert.Equal((16, 16), (rockTex.m_Width, rockTex.m_Height));

            Assert.Equal(16, terrainData.m_SplatDatabase.m_AlphamapResolution);
            var alphaPtr = Assert.Single(terrainData.m_SplatDatabase.m_AlphaTextures);
            Assert.True(alphaPtr.TryGet(out var alphaTex));
            Assert.Equal((16, 16), (alphaTex!.m_Width, alphaTex.m_Height));

            // Verify splatmap/alphamap baking and terrain mesh generation
            var meshData = TerrainMeshConverter.BuildTerrainMeshData(
                terrainData,
                new TerrainConversionOptions { MaxGridResolution = 33, MaxBakedTextureSize = 64, CompositeSplatmap = true });
            Assert.NotNull(meshData);
            Assert.Equal(33, meshData!.GridWidth);
            Assert.Equal(33, meshData.GridHeight);
            Assert.Equal(33 * 33, meshData.Positions.Length);
            Assert.Equal(32 * 32 * 6, meshData.Indices.Length);
            Assert.Equal(1.0f, meshData.Positions[0].Y, precision: 2);
            Assert.Equal(7.0f, meshData.Positions[16 * 33 + 16].Y, precision: 2);
            Assert.Equal(2, meshData.CompositedLayerCount);
            Assert.NotNull(meshData.BakedAlbedoBytes);
            Assert.Equal(16, meshData.BakedAlbedoWidth);
            Assert.Equal(16, meshData.BakedAlbedoHeight);

            using (var bakedPng = SKBitmap.Decode(meshData.BakedAlbedoBytes!))
            {
                Assert.NotNull(bakedPng);
                Assert.Equal((16, 16), (bakedPng!.Width, bakedPng.Height));
                // Bottom-left in PNG (0, 15) corresponds to Unity (0, 0) -> 100% grass (strongly green)
                var grassCorner = bakedPng.GetPixel(0, 15);
                Assert.True(grassCorner.Green > grassCorner.Red + 60 && grassCorner.Green > grassCorner.Blue + 60,
                    $"{fixtureRelativePath}: expected green grass corner at (0,15), got RGBA({grassCorner.Red},{grassCorner.Green},{grassCorner.Blue},{grassCorner.Alpha})");
                // Top-right in PNG (15, 0) corresponds to Unity (15, 15) -> 100% rock (warm gray, R > G)
                var rockCorner = bakedPng.GetPixel(15, 0);
                Assert.True(rockCorner.Red > rockCorner.Green && rockCorner.Red >= 100,
                    $"{fixtureRelativePath}: expected rocky corner at (15,0), got RGBA({rockCorner.Red},{rockCorner.Green},{rockCorner.Blue},{rockCorner.Alpha})");
            }

            // Export Terrain scene to both .glb (validated by Gltf2StructuralValidator) and binary .fbx
            var terrainConverter = ModelConverter.CreateForScene(
                "FixtureTerrainScene",
                new[] { terrainGo },
                imageFormat: ImageFormat.Png,
                sceneOptions: new SceneConversionOptions { MaxTerrainGridResolution = 33 });
            Assert.Equal(1, terrainConverter.ExportedTerrainCount);
            Assert.Single(terrainConverter.MeshList);
            Assert.Single(terrainConverter.TextureList);

            var glbPath = Path.Combine(temp.Path, "FixtureTerrain.glb");
            ModelExporter.ExportGltf(glbPath, terrainConverter, binary: true);
            var glbValidation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbValidation.IsValid, $"{fixtureRelativePath} Terrain GLB invalid: {string.Join(Environment.NewLine, glbValidation.Errors)}");
            Assert.Equal(1, glbValidation.MeshCount);
            Assert.Equal(1, glbValidation.TextureCount);
            Assert.True(glbValidation.MaterialCount >= 1);

            var fbxPath = Path.Combine(temp.Path, "FixtureTerrain.fbx");
            ModelExporter.ExportFbx(
                fbxPath,
                terrainConverter,
                skins: false,
                animation: false,
                blendShape: false,
                castToBone: false,
                boneSize: 10f,
                scaleFactor: 1f,
                versionIndex: 4,
                isAscii: false);
            var fbxInfo = ParseBinaryFbxStrict(fbxPath, fixtureRelativePath + " Terrain FBX");
            Assert.Equal(7400, fbxInfo.Version);
            Assert.Equal(0, fbxInfo.ObjectsWithDoubleColonCount);
            Assert.True(fbxInfo.DefinitionCounts.GetValueOrDefault("Geometry") >= 1);
            Assert.True(fbxInfo.DefinitionCounts.GetValueOrDefault("Material") >= 1);

            // 4) Also verify stripped-TypeTree binary readers for Terrain, TerrainData, and TerrainLayer
            using var strippedManager = new AssetsManager();
            strippedManager.LoadFiles(bundlePath);
            var strippedSf = Assert.Single(strippedManager.assetsFileList);
            foreach (var st in strippedSf.m_Types)
            {
                st.m_Type = null;
            }

            Terrain? strippedTerrain = null;
            TerrainData? strippedTerrainData = null;
            var strippedLayers = new List<TerrainLayer>();
            foreach (var info in strippedSf.m_Objects)
            {
                var reader = new ObjectReader(strippedSf.reader, strippedSf, info);
                reader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fixtureRelativePath} (stripped): {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (obj is Terrain stTerrain) strippedTerrain = stTerrain;
                else if (obj is TerrainData stTd) strippedTerrainData = stTd;
                else if (obj is TerrainLayer stLayer) strippedLayers.Add(stLayer);
            }

            Assert.NotNull(strippedTerrain);
            Assert.False(strippedTerrain!.IsTruncated, $"{fixtureRelativePath}: stripped Terrain truncated.");
            Assert.True(strippedTerrain.Enabled);
            Assert.NotNull(strippedTerrainData);
            Assert.False(strippedTerrainData!.IsTruncated, $"{fixtureRelativePath}: stripped TerrainData truncated.");
            Assert.True(strippedTerrainData.HasValidHeightmap, $"{fixtureRelativePath}: stripped TerrainData missing valid heightmap.");
            Assert.Equal(33, strippedTerrainData.m_Heightmap.m_Resolution);
            Assert.Equal(new Vector3(32f, 10f, 32f), strippedTerrainData.m_Heightmap.TerrainSize);
            Assert.Equal(0.7f, strippedTerrainData.m_Heightmap.m_Heights[16 * 33 + 16] / 32766f, precision: 2);
            Assert.Equal(2, strippedTerrainData.m_SplatDatabase.m_TerrainLayers.Count);
            Assert.Single(strippedTerrainData.m_SplatDatabase.m_AlphaTextures);
            Assert.Equal(2, strippedLayers.Count);
            Assert.All(strippedLayers, l => Assert.False(l.IsTruncated, $"{fixtureRelativePath}: stripped TerrainLayer '{l.m_Name}' truncated."));
        }

        [Theory]
        [InlineData("2022.3/StandaloneWindows64/video", "2022.3.62f3")]
        [InlineData("6000.0/StandaloneWindows64/video", "6000.0.85f2")]
        public void RealUnityVideoClipFixtures_ReadExportCliAndPreviewInspectionVerification(
            string fixtureRelativePath,
            string expectedUnityVersion)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);
            var truthBytes = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_video.webm"));
            Assert.True(truthBytes.Length > 64 && truthBytes.Length < 15_000);
            Assert.Equal(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, truthBytes.Take(4).ToArray());

            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(SerializedFileFormatVersion.LargeFilesSupport, sf.header.m_Version);
            Assert.Equal(BuildTarget.StandaloneWindows64, sf.m_TargetPlatform);

            var videoClip = Assert.Single(sf.Objects.OfType<VideoClip>());
            Assert.Equal("fixture_video", videoClip.m_Name);
            Assert.Equal(32u, videoClip.m_Width);
            Assert.Equal(32u, videoClip.m_Height);
            Assert.Equal(6UL, videoClip.m_FrameCount);
            Assert.InRange(videoClip.m_FrameRate, 29.9, 30.1);
            Assert.EndsWith("fixture_video.webm", videoClip.m_OriginalPath, StringComparison.OrdinalIgnoreCase);
            Assert.False(videoClip.HasAudio);
            Assert.NotNull(videoClip.m_ExternalResources);
            Assert.False(string.IsNullOrEmpty(videoClip.m_ExternalResources.m_Source));
            Assert.Equal(truthBytes.Length, videoClip.m_ExternalResources.m_Size);

            // 1) Byte-exact embedded resource bytes & WebM/VP8 header signature
            var embeddedBytes = videoClip.m_VideoData.GetData();
            Assert.Equal(truthBytes, embeddedBytes);
            Assert.Contains("webm", Encoding.ASCII.GetString(embeddedBytes, 0, Math.Min(embeddedBytes.Length, 128)), StringComparison.Ordinal);
            Assert.Contains("V_VP8", Encoding.ASCII.GetString(embeddedBytes, 0, Math.Min(embeddedBytes.Length, 512)), StringComparison.Ordinal);

            // 2) Preview inspection metadata (no transcode required)
            var headerSlice = embeddedBytes.AsSpan(0, Math.Min(embeddedBytes.Length, 512));
            var previewInfo = VideoPreviewService.InspectVideoClip(videoClip, headerSlice);
            Assert.Equal(".webm", previewInfo.RecommendedExtension);
            Assert.Contains("WebM", previewInfo.ContainerFormat, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("VP8", previewInfo.VideoCodec, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(32, previewInfo.Width);
            Assert.Equal(32, previewInfo.Height);
            Assert.Equal(6UL, previewInfo.FrameCount);
            Assert.InRange(previewInfo.EstimatedDurationSeconds, 0.19, 0.21);
            Assert.False(previewInfo.HasAudio);
            Assert.True(previewInfo.IsNativelySupportedByFFmpeg);
            Assert.False(previewInfo.RequiresProxyTranscode);

            // 3) Standard export service writes byte-exact .webm
            using var temp = new TempDirectory();
            var guiOutDir = Path.Combine(temp.Path, "gui");
            Directory.CreateDirectory(guiOutDir);
            var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
            var options = new ExportOptionsState();
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(videoClip, videoClip.m_Name), guiOutDir, ctx, options));
            var guiExportedPath = Path.Combine(guiOutDir, "fixture_video.webm");
            Assert.True(File.Exists(guiExportedPath), $"{fixtureRelativePath}: missing GUI exported fixture_video.webm");
            Assert.Equal(truthBytes, File.ReadAllBytes(guiExportedPath));

            // 4) CLI export writes byte-exact VideoClip/fixture_video.webm
            var cliOutDir = Path.Combine(temp.Path, "cli");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CLI.CliRunner.Run(
                ["export", bundlePath, "--type", "VideoClip", "--output", cliOutDir, "--no-local-profiles", "--no-decompression-cache"],
                stdout,
                stderr);
            Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI export failed ({exit}): {stderr}");
            Assert.DoesNotContain("failed", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
            var cliExportedPath = Path.Combine(cliOutDir, "VideoClip", "fixture_video.webm");
            Assert.True(File.Exists(cliExportedPath), $"{fixtureRelativePath}: missing CLI exported VideoClip/fixture_video.webm");
            Assert.Equal(truthBytes, File.ReadAllBytes(cliExportedPath));

            // 5) Stripped-TypeTree binary reader consumes exact bytes and preserves all VideoClip metadata
            using var strippedManager = new AssetsManager();
            strippedManager.LoadFiles(bundlePath);
            var strippedSf = Assert.Single(strippedManager.assetsFileList);
            foreach (var st in strippedSf.m_Types)
            {
                st.m_Type = null;
            }

            VideoClip? strippedVideo = null;
            foreach (var info in strippedSf.m_Objects)
            {
                var reader = new ObjectReader(strippedSf.reader, strippedSf, info);
                reader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fixtureRelativePath} (stripped): {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (obj is VideoClip vc)
                {
                    Assert.Equal(info.byteSize, consumed);
                    strippedVideo = vc;
                }
            }

            Assert.NotNull(strippedVideo);
            Assert.Equal("fixture_video", strippedVideo!.m_Name);
            Assert.Equal(32u, strippedVideo.m_Width);
            Assert.Equal(32u, strippedVideo.m_Height);
            Assert.Equal(6UL, strippedVideo.m_FrameCount);
            Assert.InRange(strippedVideo.m_FrameRate, 29.9, 30.1);
            Assert.Equal(truthBytes, strippedVideo.m_VideoData.GetData());
        }

        [Theory]
        [InlineData("2022.3/fixture/WebGL/lz4/fixture", "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport)]
        [InlineData("6000.5/fixture/WebGL/lz4/fixture", "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree)]
        public void RealUnityWebGLFixtures_ReadExportAndCliVerification(
            string fixtureRelativePath,
            string expectedUnityVersion,
            SerializedFileFormatVersion expectedFormat)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);

            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.StartsWith(expectedUnityVersion, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(BuildTarget.WebGL, sf.m_TargetPlatform);
            Assert.Equal(0, sf.ExternalTypeTreeCount);
            Assert.Equal(42, sf.Objects.Count);

            // 1) Byte-exact TextAsset & Font verification
            var texts = sf.Objects.OfType<TextAsset>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")), texts["notes"].m_Script);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/blob.bytes")), texts["blob"].m_Script);
            var font = Assert.Single(sf.Objects.OfType<Font>());
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont), font.m_FontData);

            // 2) WebGL Texture2D (RGBA32 / NPOT / mipmaps), Texture2DArray, and Cubemap verification
            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            foreach (var texName in new[] { "tex_rgba32", "tex_dxt1", "tex_dxt5", "tex_bc7", "tex_mips" })
            {
                Assert.Equal(TextureFormat.RGBA32, textures[texName].m_TextureFormat);
                AssertTextureMatchesTruthPng(textures[texName], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
            }
            Assert.True(textures["tex_mips"].m_MipCount > 1, $"{fixtureRelativePath}: expected mipmaps on tex_mips.");
            Assert.Equal(TextureFormat.RGBA32, textures["tex_npot"].m_TextureFormat);
            AssertTextureMatchesTruthPng(textures["tex_npot"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern50x30.png"));

            var texArray = Assert.Single(sf.Objects.OfType<Texture2DArray>());
            Assert.Equal((32, 32, 3), (texArray.m_Width, texArray.m_Height, texArray.m_Depth));
            Assert.False(texArray.IsTruncated);

            var cubemap = Assert.Single(sf.Objects.OfType<Cubemap>());
            Assert.Equal((32, 32, 6), (cubemap.Image.m_Width, cubemap.Image.m_Height, cubemap.Image.m_ImageCount));

            // 3) Real Unity WebGL AudioClip assets (AAC .m4a ISO BMFF payload)
            var audioClips = sf.Objects.OfType<AudioClip>().ToDictionary(a => a.m_Name, a => a, StringComparer.Ordinal);
            Assert.Equal(4, audioClips.Count);
            foreach (var clipName in new[] { "sine_pcm", "sine_vorbis", "sine_adpcm", "stereo_pcm" })
            {
                var clip = audioClips[clipName];
                Assert.Equal(AudioCompressionFormat.AAC, clip.m_CompressionFormat);
                var converter = new AudioClipConverter(clip);
                Assert.Equal(".m4a", converter.GetExtensionName());
                var audioBytes = clip.m_AudioData.GetData();
                Assert.True(audioBytes.Length > 1024, $"{fixtureRelativePath}/{clipName}: expected non-empty AAC .m4a data.");
                Assert.Equal("ftyp"u8.ToArray(), audioBytes.AsSpan(4, 4).ToArray());
            }

            // 4) Mesh OBJ truth verification + skinned mesh + FixtureRoot GLB structural validation
            using var temp = new TempDirectory();
            var meshes = sf.Objects.OfType<Mesh>().ToDictionary(m => m.m_Name, m => m, StringComparer.Ordinal);
            AssertGridMeshObjMatchesTruth(meshes["fixture_grid"], UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_grid.txt"), temp.Path, fixtureRelativePath);

            var skinnedMesh = meshes["fixture_skinned"];
            skinnedMesh.EnsureProcessed();
            Assert.Equal(9, skinnedMesh.m_VertexCount);
            Assert.Equal(2, skinnedMesh.m_SubMeshes.Length);
            Assert.Equal(2, skinnedMesh.m_BindPose?.Length);

            var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
            var glbPath = Path.Combine(temp.Path, "FixtureRoot.glb");
            ModelExporter.ExportGltf(glbPath, new ModelConverter(rootGo, ImageFormat.Png), binary: true);
            var glbValidation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbValidation.IsValid, $"{fixtureRelativePath} GLB invalid: {string.Join(Environment.NewLine, glbValidation.Errors)}");
            Assert.Equal(2, glbValidation.MeshCount);
            Assert.Equal(1, glbValidation.SkinCount);

            // 5) Full CLI export (--type all) on real WebGL bundle
            var cliOut = Path.Combine(temp.Path, "cli");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CLI.CliRunner.Run(
                ["export", bundlePath, "--type", "all", "--output", cliOut, "--no-local-profiles", "--no-decompression-cache"],
                stdout,
                stderr);
            Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI export failed ({exit}): {stderr}");
            Assert.DoesNotContain("failed", stdout.ToString(), StringComparison.OrdinalIgnoreCase);

            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")),
                File.ReadAllBytes(Path.Combine(cliOut, "TextAsset", "notes.txt")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/blob.bytes")),
                File.ReadAllBytes(Path.Combine(cliOut, "TextAsset", "blob.bytes")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont),
                File.ReadAllBytes(Path.Combine(cliOut, "Font", "fixture_font.ttf")));
            foreach (var audioFile in new[] { "sine_pcm.m4a", "sine_vorbis.m4a", "sine_adpcm.m4a", "stereo_pcm.m4a" })
            {
                var m4aPath = Path.Combine(cliOut, "AudioClip", audioFile);
                Assert.True(File.Exists(m4aPath), $"{fixtureRelativePath}: missing CLI AudioClip/{audioFile}");
                Assert.Equal("ftyp"u8.ToArray(), File.ReadAllBytes(m4aPath).AsSpan(4, 4).ToArray());
            }
            Assert.Equal(6, Directory.GetFiles(Path.Combine(cliOut, "Texture2D"), "*.png").Length);
            Assert.Equal(3, Directory.GetFiles(Path.Combine(cliOut, "Texture2DArray"), "*.png").Length);
            Assert.Equal(6, Directory.GetFiles(Path.Combine(cliOut, "Cubemap"), "*.png").Length);
            var meshDirectory = Path.Combine(cliOut, "Mesh");
            var meshGlb = Assert.Single(Directory.GetFiles(meshDirectory, "*.glb"));
            Assert.Equal("FixtureRoot.glb", Path.GetFileName(meshGlb));
            Assert.True(File.Exists(meshGlb + ".meta"));
            Assert.Empty(Directory.GetFiles(meshDirectory, "*.obj"));
            var meshValidation = Gltf2StructuralValidator.ValidateGlbFile(meshGlb);
            Assert.True(meshValidation.IsValid, $"{fixtureRelativePath} CLI Mesh GLB invalid: {string.Join(Environment.NewLine, meshValidation.Errors)}");
            Assert.Equal(2, meshValidation.MeshCount);
            Assert.Equal(1, meshValidation.SkinCount);
            Assert.Contains("Shader \"Fixture/Unlit\"", File.ReadAllText(Path.Combine(cliOut, "Shader", "Fixture_Unlit.shader"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("Material:", File.ReadAllText(Path.Combine(cliOut, "Material", "fixture_mat.mat"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("path: child", File.ReadAllText(Path.Combine(cliOut, "AnimationClip", "fixture_move.anim"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("AnimatorController:", File.ReadAllText(Path.Combine(cliOut, "AnimatorController", "fixture_ctrl.controller"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("\"title\": \"fixture data\"", File.ReadAllText(Path.Combine(cliOut, "MonoBehaviour", "fixture_data.json"), Encoding.UTF8), StringComparison.Ordinal);
            var cliGlb = Path.Combine(cliOut, "Animator", "FixtureRoot.glb");
            Assert.True(Gltf2StructuralValidator.ValidateGlbFile(cliGlb).IsValid);

            // 6) Stripped-TypeTree binary reader check on WebGL bundle
            using var strippedManager = new AssetsManager();
            strippedManager.LoadFiles(bundlePath);
            var strippedSf = Assert.Single(strippedManager.assetsFileList);
            foreach (var st in strippedSf.m_Types)
            {
                st.m_Type = null;
            }

            var exactByteClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.AudioClip,
                ClassIDType.TextAsset,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.AnimatorController
            };

            foreach (var info in strippedSf.m_Objects)
            {
                var reader = new ObjectReader(strippedSf.reader, strippedSf, info);
                reader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fixtureRelativePath} (stripped): {reader.type} {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (exactByteClasses.Contains(reader.type))
                {
                    Assert.True(consumed == info.byteSize, $"{fixtureRelativePath} (stripped): {reader.type} {info.m_PathID} read {consumed}/{info.byteSize}");
                }
                if (obj is MeshRenderer mr)
                {
                    Assert.False(mr.IsTruncated);
                    Assert.False(mr.UsedTypeTreeFallback);
                }
                else if (obj is SkinnedMeshRenderer smr)
                {
                    Assert.False(smr.IsTruncated);
                    Assert.False(smr.UsedTypeTreeFallback);
                }
            }
        }

        [Theory]
        [InlineData("2022.3/fixture/Android/lz4/fixture", BuildTarget.Android, TextureFormat.ETC2_RGB, TextureFormat.ETC2_RGBA8, TextureFormat.ASTC_RGB_6x6)]
        [InlineData("2022.3/fixture/iOS/lz4/fixture", BuildTarget.iOS, TextureFormat.PVRTC_RGBA4, TextureFormat.ASTC_RGB_4x4, TextureFormat.ASTC_RGB_6x6)]
        [InlineData("2022.3/fixture/StandaloneLinux64/lz4/fixture", BuildTarget.StandaloneLinux64, TextureFormat.DXT1, TextureFormat.DXT5, TextureFormat.BC7)]
        [InlineData("2022.3/fixture/StandaloneOSX/lz4/fixture", BuildTarget.StandaloneOSX, TextureFormat.DXT1, TextureFormat.DXT5, TextureFormat.BC7)]
        public void RealUnity2022_3MultiPlatformFixtures_ReadDecodeExportAndCliVerification(
            string fixtureRelativePath,
            BuildTarget expectedPlatform,
            TextureFormat expectedDxt1Format,
            TextureFormat expectedDxt5Format,
            TextureFormat expectedBc7Format)
        {
            var bundlePath = UnityFixtureCorpus.File(fixtureRelativePath);

            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            Assert.Equal(SerializedFileFormatVersion.LargeFilesSupport, sf.header.m_Version);
            Assert.StartsWith("2022.3.62f3", sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(expectedPlatform, sf.m_TargetPlatform);
            Assert.Equal(0, sf.ExternalTypeTreeCount);
            Assert.Equal(42, sf.Objects.Count);

            // 1) Byte-exact TextAsset & Font verification
            var texts = sf.Objects.OfType<TextAsset>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")), texts["notes"].m_Script);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/blob.bytes")), texts["blob"].m_Script);
            var font = Assert.Single(sf.Objects.OfType<Font>());
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont), font.m_FontData);

            // 2) Platform Texture2D formats: uncompressed pixel-exact + native compressed decode (ETC2/ASTC/PVRTC/DXT/BC7)
            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            Assert.Equal(TextureFormat.RGBA32, textures["tex_rgba32"].m_TextureFormat);
            AssertTextureMatchesTruthPng(textures["tex_rgba32"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
            Assert.Equal(TextureFormat.RGBA32, textures["tex_npot"].m_TextureFormat);
            AssertTextureMatchesTruthPng(textures["tex_npot"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern50x30.png"));
            Assert.True(textures["tex_mips"].m_MipCount > 1, $"{fixtureRelativePath}: expected mipmaps on tex_mips.");
            AssertTextureMatchesTruthPng(textures["tex_mips"], UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));

            Assert.Equal(expectedDxt1Format, textures["tex_dxt1"].m_TextureFormat);
            Assert.Equal(expectedDxt5Format, textures["tex_dxt5"].m_TextureFormat);
            Assert.Equal(expectedBc7Format, textures["tex_bc7"].m_TextureFormat);

            foreach (var compressedName in new[] { "tex_dxt1", "tex_dxt5", "tex_bc7" })
            {
                var tex = textures[compressedName];
                using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
                Assert.NotNull(pngStream);
                using var decoded = SKBitmap.Decode(pngStream!.ToArray());
                Assert.NotNull(decoded);
                Assert.Equal(64, decoded!.Width);
                Assert.Equal(64, decoded.Height);
                var corner = decoded.GetPixel(1, 1);
                int minChannel = tex.m_TextureFormat == TextureFormat.PVRTC_RGBA4 ? 200 : 240;
                Assert.True(corner.Red >= minChannel && corner.Green >= minChannel && corner.Blue >= minChannel,
                    $"{fixtureRelativePath}/{compressedName} ({tex.m_TextureFormat}): expected near-white top-left corner, got RGBA({corner.Red},{corner.Green},{corner.Blue},{corner.Alpha})");
            }

            var texArray = Assert.Single(sf.Objects.OfType<Texture2DArray>());
            Assert.Equal((32, 32, 3), (texArray.m_Width, texArray.m_Height, texArray.m_Depth));
            Assert.False(texArray.IsTruncated);

            var cubemap = Assert.Single(sf.Objects.OfType<Cubemap>());
            Assert.Equal((32, 32, 6), (cubemap.Image.m_Width, cubemap.Image.m_Height, cubemap.Image.m_ImageCount));

            // 3) AudioClip verification (PCM byte-exact WAV, Vorbis OGG, ADPCM WAV)
            var audioClips = sf.Objects.OfType<AudioClip>().ToDictionary(a => a.m_Name, a => a, StringComparer.Ordinal);
            Assert.Equal(4, audioClips.Count);
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")),
                new AudioClipConverter(audioClips["sine_pcm"]).ConvertToWav());
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav")),
                new AudioClipConverter(audioClips["stereo_pcm"]).ConvertToWav());
            var vorbisOgg = new AudioClipConverter(audioClips["sine_vorbis"]).ConvertToOgg();
            Assert.NotNull(vorbisOgg);
            ValidateOggVorbisStream(vorbisOgg!, expectedChannels: 1, expectedSampleRate: 44100, minGranuleSamples: 20000, fixtureRelativePath + "/sine_vorbis");
            var adpcmWav = new AudioClipConverter(audioClips["sine_adpcm"]).ConvertToWav();
            Assert.NotNull(adpcmWav);
            ValidateDecodedSineWav(adpcmWav!, expectedChannels: 1, expectedSampleRate: 44100, expectedFreqHz: 440.0, fixtureRelativePath + "/sine_adpcm");

            // 4) Mesh OBJ truth verification + skinned mesh + GLB & binary FBX + Shader export
            using var temp = new TempDirectory();
            var meshes = sf.Objects.OfType<Mesh>().ToDictionary(m => m.m_Name, m => m, StringComparer.Ordinal);
            AssertGridMeshObjMatchesTruth(meshes["fixture_grid"], UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_grid.txt"), temp.Path, fixtureRelativePath);

            var skinnedMesh = meshes["fixture_skinned"];
            skinnedMesh.EnsureProcessed();
            Assert.Equal(9, skinnedMesh.m_VertexCount);
            Assert.Equal(2, skinnedMesh.m_SubMeshes.Length);
            Assert.Equal(2, skinnedMesh.m_BindPose?.Length);

            var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
            var glbPath = Path.Combine(temp.Path, "FixtureRoot.glb");
            var modelConverter = new ModelConverter(rootGo, ImageFormat.Png);
            ModelExporter.ExportGltf(glbPath, modelConverter, binary: true);
            var glbValidation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(glbValidation.IsValid, $"{fixtureRelativePath} GLB invalid: {string.Join(Environment.NewLine, glbValidation.Errors)}");
            Assert.Equal(2, glbValidation.MeshCount);
            Assert.Equal(1, glbValidation.SkinCount);

            var fbxPath = Path.Combine(temp.Path, "FixtureRoot.fbx");
            ModelExporter.ExportFbx(
                fbxPath,
                modelConverter,
                skins: true,
                animation: false,
                blendShape: true,
                castToBone: false,
                boneSize: 10f,
                scaleFactor: 1f,
                versionIndex: 4,
                isAscii: false);
            var fbxInfo = ParseBinaryFbxStrict(fbxPath, fixtureRelativePath + " FBX");
            Assert.Equal(7400, fbxInfo.Version);
            Assert.Equal(0, fbxInfo.ObjectsWithDoubleColonCount);
            Assert.True(fbxInfo.DefinitionCounts.GetValueOrDefault("Geometry") >= 3);

            // 5) Full CLI export (--type all) on real platform bundle
            var cliOut = Path.Combine(temp.Path, "cli");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CLI.CliRunner.Run(
                ["export", bundlePath, "--type", "all", "--output", cliOut, "--no-local-profiles", "--no-decompression-cache"],
                stdout,
                stderr);
            Assert.True(exit == CLI.CliRunner.ExitSuccess, $"{fixtureRelativePath} CLI export failed ({exit}): {stderr}");
            Assert.DoesNotContain("failed", stdout.ToString(), StringComparison.OrdinalIgnoreCase);

            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")),
                File.ReadAllBytes(Path.Combine(cliOut, "TextAsset", "notes.txt")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/blob.bytes")),
                File.ReadAllBytes(Path.Combine(cliOut, "TextAsset", "blob.bytes")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont),
                File.ReadAllBytes(Path.Combine(cliOut, "Font", "fixture_font.ttf")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav")),
                File.ReadAllBytes(Path.Combine(cliOut, "AudioClip", "sine_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav")),
                File.ReadAllBytes(Path.Combine(cliOut, "AudioClip", "stereo_pcm.wav")));
            Assert.True(File.Exists(Path.Combine(cliOut, "AudioClip", "sine_vorbis.wav")));
            Assert.True(File.Exists(Path.Combine(cliOut, "AudioClip", "sine_adpcm.wav")));
            Assert.Equal(6, Directory.GetFiles(Path.Combine(cliOut, "Texture2D"), "*.png").Length);
            Assert.Equal(3, Directory.GetFiles(Path.Combine(cliOut, "Texture2DArray"), "*.png").Length);
            Assert.Equal(6, Directory.GetFiles(Path.Combine(cliOut, "Cubemap"), "*.png").Length);
            var meshDirectory = Path.Combine(cliOut, "Mesh");
            var meshGlb = Assert.Single(Directory.GetFiles(meshDirectory, "*.glb"));
            Assert.Equal("FixtureRoot.glb", Path.GetFileName(meshGlb));
            Assert.True(File.Exists(meshGlb + ".meta"));
            Assert.Empty(Directory.GetFiles(meshDirectory, "*.obj"));
            var meshValidation = Gltf2StructuralValidator.ValidateGlbFile(meshGlb);
            Assert.True(meshValidation.IsValid, $"{fixtureRelativePath} CLI Mesh GLB invalid: {string.Join(Environment.NewLine, meshValidation.Errors)}");
            Assert.Equal(2, meshValidation.MeshCount);
            Assert.Equal(1, meshValidation.SkinCount);
            Assert.Contains("Shader \"Fixture/Unlit\"", File.ReadAllText(Path.Combine(cliOut, "Shader", "Fixture_Unlit.shader"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("Shader \"Standard\"", File.ReadAllText(Path.Combine(cliOut, "Shader", "Standard.shader"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("Material:", File.ReadAllText(Path.Combine(cliOut, "Material", "fixture_mat.mat"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("path: child", File.ReadAllText(Path.Combine(cliOut, "AnimationClip", "fixture_move.anim"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("AnimatorController:", File.ReadAllText(Path.Combine(cliOut, "AnimatorController", "fixture_ctrl.controller"), Encoding.UTF8), StringComparison.Ordinal);
            Assert.Contains("\"title\": \"fixture data\"", File.ReadAllText(Path.Combine(cliOut, "MonoBehaviour", "fixture_data.json"), Encoding.UTF8), StringComparison.Ordinal);
            var cliGlb = Path.Combine(cliOut, "Animator", "FixtureRoot.glb");
            Assert.True(Gltf2StructuralValidator.ValidateGlbFile(cliGlb).IsValid);
        }

        // =========================================================================
        // 3. Source Platforms & Compressed Texture Formats (Windows, Android, iOS, WebGL)
        // =========================================================================

        [Theory]
        [InlineData("2022.3.42f1", BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3.42f1", BuildTarget.Android)]
        [InlineData("2021.3.35f1", BuildTarget.iOS)]
        [InlineData("6000.0.28f1", BuildTarget.WebGL)]
        public void PlatformTextures_ReadVerification(string unityVersion, BuildTarget target)
        {

            var expectedFormats = GetPlatformTextureSpecs(target);
            var sfBytes = BuildPlatformTextureSerializedFile(unityVersion, target, expectedFormats);

            using var temp = new TempDirectory();
            var path = Path.Combine(temp.Path, $"platform_{target}.assets");
            File.WriteAllBytes(path, sfBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(path);

            var sf = Assert.Single(manager.assetsFileList);
            Assert.Equal(target, sf.m_TargetPlatform);
            Assert.Equal(unityVersion, sf.unityVersion);
            AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: false);

            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);
            Assert.Equal(expectedFormats.Length, textures.Count);

            foreach (var spec in expectedFormats)
            {
                var tex = textures[spec.Name];
                Assert.Equal(target, tex.platform);
                Assert.Equal(spec.Width, tex.m_Width);
                Assert.Equal(spec.Height, tex.m_Height);
                Assert.Equal(spec.Format, tex.m_TextureFormat);
                Assert.Equal(spec.EncodedBytes.Length, tex.image_data.Size);
                Assert.Equal(spec.EncodedBytes, tex.image_data.GetData());
            }
        }

        [Theory]
        [InlineData("2022.3.42f1", BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3.42f1", BuildTarget.Android)]
        [InlineData("2021.3.35f1", BuildTarget.iOS)]
        [InlineData("6000.0.28f1", BuildTarget.WebGL)]
        public void PlatformTextures_NativeDecodeAndPngExportVerification(string unityVersion, BuildTarget target)
        {

            var specs = GetPlatformTextureSpecs(target);
            var sfBytes = BuildPlatformTextureSerializedFile(unityVersion, target, specs);

            using var temp = new TempDirectory();
            var path = Path.Combine(temp.Path, $"platform_export_{target}.assets");
            File.WriteAllBytes(path, sfBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(path);

            var sf = Assert.Single(manager.assetsFileList);
            var textures = sf.Objects.OfType<Texture2D>().ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);

            foreach (var spec in specs)
            {
                var tex = textures[spec.Name];

                // 1) Direct Texture2DConverter decode verification
                var bgra = new byte[spec.Width * spec.Height * 4];
                var converter = new Texture2DConverter(tex);
                Assert.True(converter.DecodeTexture2D(bgra),
                    $"Native/managed decode failed for {target} {spec.Format} ({spec.Name}). Ensure Texture2DDecoderNative is present in x64/.");
                AssertBgraBufferMatchesRgbaPixels(bgra, spec.Width, spec.Height, spec.ExpectedRgbaPixels);

                // 2) Full PNG export round-trip verification via ConvertToStream
                using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
                Assert.NotNull(pngStream);
                AssertPngMatchesRgbaPixels(pngStream!.ToArray(), spec.Width, spec.Height, spec.ExpectedRgbaPixels);
            }
        }

        // =========================================================================
        // 4. Containers & Compression (UnityFS None/LZ4/LZMA/Zstd, Concatenated, ZIP/APK/OBB)
        // =========================================================================

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies, "None")]
        [InlineData("2021.3.35f1", SerializedFileFormatVersion.LargeFilesSupport, "LZ4")]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport, "LZMA")]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport, "Zstd")]
        public void UnityFsContainers_NoneLz4LzmaZstd_ReadVerification(
            string unityVersion,
            SerializedFileFormatVersion formatVersion,
            string compressionKind)
        {

            var rgbaPixels = BuildDistinctRgba4x4Pixels();
            var expectedText = $"Bundle payload compressed with {compressionKind} ({unityVersion})";
            var sfBytes = BuildSerializedFile(
                unityVersion,
                formatVersion,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: true,
                new[]
                {
                    new SyntheticObjectSpec(10, (int)ClassIDType.TextAsset, BuildTextAssetData("bundle_note", expectedText), BuildTextAssetTypeTree()),
                    new SyntheticObjectSpec(20, (int)ClassIDType.Texture2D, BuildTexture2DData(ParseVersion(unityVersion), "bundle_tex", 4, 4, TextureFormat.RGBA32, rgbaPixels))
                });

            var bundleBytes = BuildUnityFsBundle(
                $"CAB-{compressionKind.ToLowerInvariant()}01",
                sfBytes,
                unityVersion,
                compressionKind);

            using var temp = new TempDirectory();
            var bundlePath = Path.Combine(temp.Path, $"sample_{compressionKind.ToLowerInvariant()}.bundle");
            File.WriteAllBytes(bundlePath, bundleBytes);

            // Direct container decode check (surfaces any decompression error immediately)
            using (var rawReader = new FileReader(bundlePath, new MemoryStream(bundleBytes)))
            using (var directBundle = new BundleFile(rawReader))
            {
                var node = Assert.Single(directBundle.fileList);
                Assert.Equal(sfBytes.Length, node.stream.Length);
                node.stream.Position = 0;
                var unpacked = new byte[sfBytes.Length];
                node.stream.ReadExactly(unpacked);
                Assert.Equal(sfBytes, unpacked);
            }

            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);

            var sf = Assert.Single(manager.assetsFileList);
            Assert.Equal(formatVersion, sf.header.m_Version);
            Assert.Equal(unityVersion, sf.unityVersion);
            AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: false);

            var text = Assert.Single(sf.Objects.OfType<TextAsset>());
            Assert.Equal(expectedText, Encoding.UTF8.GetString(text.m_Script));
            var tex = Assert.Single(sf.Objects.OfType<Texture2D>());
            Assert.Equal(rgbaPixels, tex.image_data.GetData());
        }

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies, "None")]
        [InlineData("2021.3.35f1", SerializedFileFormatVersion.LargeFilesSupport, "LZ4")]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport, "LZMA")]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport, "Zstd")]
        public void UnityFsContainers_NoneLz4LzmaZstd_ExportContentVerification(
            string unityVersion,
            SerializedFileFormatVersion formatVersion,
            string compressionKind)
        {

            var rgbaPixels = BuildDistinctRgba4x4Pixels();
            var expectedText = $"Exported bundle payload ({compressionKind} / {unityVersion})";
            var sfBytes = BuildSerializedFile(
                unityVersion,
                formatVersion,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: true,
                new[]
                {
                    new SyntheticObjectSpec(10, (int)ClassIDType.TextAsset, BuildTextAssetData("bundle_note", expectedText), BuildTextAssetTypeTree()),
                    new SyntheticObjectSpec(20, (int)ClassIDType.Texture2D, BuildTexture2DData(ParseVersion(unityVersion), "bundle_tex", 4, 4, TextureFormat.RGBA32, rgbaPixels))
                });

            var bundleBytes = BuildUnityFsBundle(
                $"CAB-exp-{compressionKind.ToLowerInvariant()}",
                sfBytes,
                unityVersion,
                compressionKind);

            using var temp = new TempDirectory();
            var bundlePath = Path.Combine(temp.Path, $"export_{compressionKind.ToLowerInvariant()}.bundle");
            var outDir = Path.Combine(temp.Path, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(bundlePath, bundleBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(bundlePath);
            var sf = Assert.Single(manager.assetsFileList);

            var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
            var opts = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png };

            var text = Assert.Single(sf.Objects.OfType<TextAsset>());
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(text, text.m_Name), outDir, ctx, opts));
            Assert.Equal(expectedText, File.ReadAllText(Path.Combine(outDir, "bundle_note.txt"), Encoding.UTF8));

            var tex = Assert.Single(sf.Objects.OfType<Texture2D>());
            using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            AssertPngMatchesRgbaPixels(pngStream!.ToArray(), 4, 4, rgbaPixels);
        }

        [Fact]
        public void ConcatenatedMultiBundle_ReadAndExportContentVerification()
        {

            var pixelsA = BuildDistinctRgba4x4Pixels();
            var pixelsB = BuildSolidRgba4x4Pixels(45, 190, 230, 210);

            var sfA = BuildSerializedFile(
                "2021.3.35f1",
                SerializedFileFormatVersion.LargeFilesSupport,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: true,
                new[]
                {
                    new SyntheticObjectSpec(1, (int)ClassIDType.TextAsset, BuildTextAssetData("seg_a_text", "Segment A (LZ4 / 2021.3)"), BuildTextAssetTypeTree()),
                    new SyntheticObjectSpec(2, (int)ClassIDType.Texture2D, BuildTexture2DData(ParseVersion("2021.3.35f1"), "seg_a_tex", 4, 4, TextureFormat.RGBA32, pixelsA))
                });
            var sfB = BuildSerializedFile(
                "2022.3.42f1",
                SerializedFileFormatVersion.LargeFilesSupport,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: true,
                new[]
                {
                    new SyntheticObjectSpec(1, (int)ClassIDType.TextAsset, BuildTextAssetData("seg_b_text", "Segment B (Zstd / 2022.3)"), BuildTextAssetTypeTree()),
                    new SyntheticObjectSpec(2, (int)ClassIDType.Texture2D, BuildTexture2DData(ParseVersion("2022.3.42f1"), "seg_b_tex", 4, 4, TextureFormat.RGBA32, pixelsB))
                });

            var bundleA = BuildUnityFsBundle("CAB-concat-a", sfA, "2021.3.35f1", "LZ4");
            var bundleB = BuildUnityFsBundle("CAB-concat-b", sfB, "2022.3.42f1", "Zstd");

            using var combined = new MemoryStream();
            combined.Write(bundleA);
            combined.Write(new byte[32]); // alignment padding between bundles
            combined.Write(bundleB);

            using var temp = new TempDirectory();
            var multiPath = Path.Combine(temp.Path, "two_segments.bundle");
            File.WriteAllBytes(multiPath, combined.ToArray());

            using var manager = new AssetsManager();
            manager.LoadFiles(multiPath);

            // Read verification
            Assert.Equal(2, manager.assetsFileList.Count);
            Assert.All(manager.assetsFileList, sf => AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: false));

            var texts = manager.assetsFileList.SelectMany(f => f.Objects).OfType<TextAsset>()
                .ToDictionary(t => t.m_Name, t => Encoding.UTF8.GetString(t.m_Script), StringComparer.Ordinal);
            Assert.Equal("Segment A (LZ4 / 2021.3)", texts["seg_a_text"]);
            Assert.Equal("Segment B (Zstd / 2022.3)", texts["seg_b_text"]);

            // Export content verification
            var textures = manager.assetsFileList.SelectMany(f => f.Objects).OfType<Texture2D>()
                .ToDictionary(t => t.m_Name, t => t, StringComparer.Ordinal);

            using var pngA = textures["seg_a_tex"].ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            using var pngB = textures["seg_b_tex"].ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(pngA);
            Assert.NotNull(pngB);
            AssertPngMatchesRgbaPixels(pngA!.ToArray(), 4, 4, pixelsA);
            AssertPngMatchesRgbaPixels(pngB!.ToArray(), 4, 4, pixelsB);
        }

        [Theory]
        [InlineData(".zip", "bundles/CAB-archive01")]
        [InlineData(".apk", "assets/bin/Data/CAB-archive01")]
        [InlineData(".obb", "assets/bin/Data/CAB-archive01")]
        public void StoredZipApkObb_ReadAndExportContentVerification(string extension, string entryPath)
        {

            var etc2RgbaSpec = BuildEtc2Rgba8Spec();
            var expectedText = $"Stored {extension} archive bundle text";

            var sfBytes = BuildSerializedFile(
                "2022.3.42f1",
                SerializedFileFormatVersion.LargeFilesSupport,
                BuildTarget.Android,
                enableTypeTree: true,
                new[]
                {
                    new SyntheticObjectSpec(10, (int)ClassIDType.TextAsset, BuildTextAssetData("archive_note", expectedText), BuildTextAssetTypeTree()),
                    new SyntheticObjectSpec(20, (int)ClassIDType.Texture2D, BuildTexture2DData(ParseVersion("2022.3.42f1"), etc2RgbaSpec.Name, etc2RgbaSpec.Width, etc2RgbaSpec.Height, etc2RgbaSpec.Format, etc2RgbaSpec.EncodedBytes))
                });
            var bundleBytes = BuildUnityFsBundle("CAB-archive01", sfBytes, "2022.3.42f1", "LZ4");

            using var temp = new TempDirectory();
            var archivePath = Path.Combine(temp.Path, "package" + extension);
            using (var zip = new ZipArchive(File.Create(archivePath), ZipArchiveMode.Create))
            {
                using var stream = zip.CreateEntry(entryPath, CompressionLevel.NoCompression).Open();
                stream.Write(bundleBytes);
            }

            using var manager = new AssetsManager();
            manager.LoadFiles(archivePath);

            // Read verification
            var sf = Assert.Single(manager.assetsFileList);
            Assert.Equal(BuildTarget.Android, sf.m_TargetPlatform);
            AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: false);

            var text = Assert.Single(sf.Objects.OfType<TextAsset>());
            Assert.Equal(expectedText, Encoding.UTF8.GetString(text.m_Script));

            // Export content verification (native ETC2_RGBA8 decode -> pixel-exact PNG)
            var tex = Assert.Single(sf.Objects.OfType<Texture2D>());
            using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            AssertPngMatchesRgbaPixels(pngStream!.ToArray(), etc2RgbaSpec.Width, etc2RgbaSpec.Height, etc2RgbaSpec.ExpectedRgbaPixels);
        }

        // =========================================================================
        // 5. External Resources (.resS + .resource), MonoBehaviour JSON, Mesh OBJ/GLB
        // =========================================================================

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport)]
        public void ExternalResources_ResSAndResource_ReadVerification(
            string unityVersion,
            SerializedFileFormatVersion formatVersion)
        {

            var version = ParseVersion(unityVersion);
            var rgbaPixels = BuildDistinctRgba4x4Pixels();
            short[] pcmSamples = { 1200, -2400, 4800, -9600, 15000, -15000, 321, -654 };
            var fsb5Bytes = BuildSingleSampleFsb5Pcm16(sampleRateId: 8u, channels: 1, pcmSamples);

            const int resSOffset = 64;
            const int resourceOffset = 128;

            var sfBytes = BuildSerializedFile(
                unityVersion,
                formatVersion,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: false,
                new[]
                {
                    new SyntheticObjectSpec(
                        100,
                        (int)ClassIDType.Texture2D,
                        BuildTexture2DData(version, "streamed_tex", 4, 4, TextureFormat.RGBA32, Array.Empty<byte>(), streamPath: "sharedassets0.assets.resS", streamOffset: resSOffset, streamSize: (uint)rgbaPixels.Length)),
                    new SyntheticObjectSpec(
                        200,
                        (int)ClassIDType.AudioClip,
                        BuildAudioClipData("streamed_pcm", channels: 1, frequency: 44100, lengthSeconds: pcmSamples.Length / 44100f, sourcePath: "sharedassets0.resource", offset: resourceOffset, size: fsb5Bytes.Length, AudioCompressionFormat.PCM))
                });

            using var temp = new TempDirectory();
            var assetsPath = Path.Combine(temp.Path, "sharedassets0.assets");
            var resSPath = Path.Combine(temp.Path, "sharedassets0.assets.resS");
            var resourcePath = Path.Combine(temp.Path, "sharedassets0.resource");

            File.WriteAllBytes(assetsPath, sfBytes);
            File.WriteAllBytes(resSPath, BuildPaddedResourceBlob(resSOffset, rgbaPixels));
            File.WriteAllBytes(resourcePath, BuildPaddedResourceBlob(resourceOffset, fsb5Bytes));

            using var manager = new AssetsManager();
            manager.LoadFiles(assetsPath);

            var sf = Assert.Single(manager.assetsFileList);
            AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: false);

            var tex = Assert.Single(sf.Objects.OfType<Texture2D>());
            Assert.Equal("streamed_tex", tex.m_Name);
            Assert.NotNull(tex.m_StreamData);
            Assert.Equal(resSOffset, tex.m_StreamData!.offset);
            Assert.Equal((uint)rgbaPixels.Length, tex.m_StreamData.size);
            Assert.Equal("sharedassets0.assets.resS", tex.m_StreamData.path);
            Assert.Equal(rgbaPixels, tex.image_data.GetData());

            var clip = Assert.Single(sf.Objects.OfType<AudioClip>());
            Assert.Equal("streamed_pcm", clip.m_Name);
            Assert.Equal(1, clip.m_Channels);
            Assert.Equal(44100, clip.m_Frequency);
            Assert.Equal(AudioCompressionFormat.PCM, clip.m_CompressionFormat);
            Assert.Equal("sharedassets0.resource", clip.m_Source);
            Assert.Equal(resourceOffset, clip.m_Offset);
            Assert.Equal(fsb5Bytes.Length, clip.m_Size);
            Assert.Equal(fsb5Bytes, clip.m_AudioData.GetData());
        }

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport)]
        public void ExternalResources_ResSAndResource_ExportContentVerification(
            string unityVersion,
            SerializedFileFormatVersion formatVersion)
        {

            var version = ParseVersion(unityVersion);
            var rgbaPixels = BuildDistinctRgba4x4Pixels();
            short[] pcmSamples = { 1200, -2400, 4800, -9600, 15000, -15000, 321, -654 };
            var fsb5Bytes = BuildSingleSampleFsb5Pcm16(sampleRateId: 8u, channels: 1, pcmSamples);
            var expectedWav = BuildExpectedPcm16Wav(sampleRate: 44100, channels: 1, pcmSamples);

            const int resSOffset = 64;
            const int resourceOffset = 128;

            var sfBytes = BuildSerializedFile(
                unityVersion,
                formatVersion,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: false,
                new[]
                {
                    new SyntheticObjectSpec(
                        100,
                        (int)ClassIDType.Texture2D,
                        BuildTexture2DData(version, "streamed_tex", 4, 4, TextureFormat.RGBA32, Array.Empty<byte>(), streamPath: "sharedassets0.assets.resS", streamOffset: resSOffset, streamSize: (uint)rgbaPixels.Length)),
                    new SyntheticObjectSpec(
                        200,
                        (int)ClassIDType.AudioClip,
                        BuildAudioClipData("streamed_pcm", channels: 1, frequency: 44100, lengthSeconds: pcmSamples.Length / 44100f, sourcePath: "sharedassets0.resource", offset: resourceOffset, size: fsb5Bytes.Length, AudioCompressionFormat.PCM))
                });

            using var temp = new TempDirectory();
            var assetsPath = Path.Combine(temp.Path, "sharedassets0.assets");
            var resSPath = Path.Combine(temp.Path, "sharedassets0.assets.resS");
            var resourcePath = Path.Combine(temp.Path, "sharedassets0.resource");
            var outDir = Path.Combine(temp.Path, "out");
            Directory.CreateDirectory(outDir);

            File.WriteAllBytes(assetsPath, sfBytes);
            File.WriteAllBytes(resSPath, BuildPaddedResourceBlob(resSOffset, rgbaPixels));
            File.WriteAllBytes(resourcePath, BuildPaddedResourceBlob(resourceOffset, fsb5Bytes));

            using var manager = new AssetsManager();
            manager.LoadFiles(assetsPath);
            var sf = Assert.Single(manager.assetsFileList);

            // 1) Export streamed .resS Texture2D -> pixel-exact PNG
            var tex = Assert.Single(sf.Objects.OfType<Texture2D>());
            using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
            Assert.NotNull(pngStream);
            AssertPngMatchesRgbaPixels(pngStream!.ToArray(), 4, 4, rgbaPixels);

            // 2) Export streamed .resource AudioClip -> byte-exact WAV via both AudioClipConverter and AssetExportService
            var clip = Assert.Single(sf.Objects.OfType<AudioClip>());
            var wavBytes = new AudioClipConverter(clip).ConvertToWav();
            Assert.NotNull(wavBytes);
            Assert.Equal(expectedWav, wavBytes);

            var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(clip, clip.m_Name), outDir, ctx, new ExportOptionsState()));
            var exportedWavPath = Path.Combine(outDir, "streamed_pcm.wav");
            Assert.True(File.Exists(exportedWavPath));
            Assert.Equal(expectedWav, File.ReadAllBytes(exportedWavPath));
        }

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies)]
        [InlineData("2022.3.42f1", SerializedFileFormatVersion.LargeFilesSupport)]
        public void MonoBehaviour_InlineTypeTree_ReadAndJsonExportVerification(
            string unityVersion,
            SerializedFileFormatVersion formatVersion)
        {

            var mbData = BuildMonoBehaviourData(
                name: "ItemCatalogConfig",
                title: "CorpusEntry_" + unityVersion,
                level: 7,
                weight: 1.75f,
                scores: new[] { 100, 250, 500 });

            var sfBytes = BuildSerializedFile(
                unityVersion,
                formatVersion,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: true,
                new[]
                {
                    new SyntheticObjectSpec(50, (int)ClassIDType.MonoBehaviour, mbData, BuildMonoBehaviourTypeTree())
                });

            using var temp = new TempDirectory();
            var filePath = Path.Combine(temp.Path, "mono_typetree.assets");
            var outDir = Path.Combine(temp.Path, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(filePath, sfBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(filePath);
            var sf = Assert.Single(manager.assetsFileList);

            // Read verification: TypeTree consumes exact object byteSize
            var info = Assert.Single(sf.m_Objects);
            var reader = new ObjectReader(sf.reader, sf, info);
            reader.Reset();
            var dict = TypeTreeHelper.ReadType(info.serializedType!.m_Type!, reader);
            Assert.Equal(info.byteSize, reader.Position - info.byteStart);
            Assert.Equal("ItemCatalogConfig", dict["m_Name"]);
            Assert.Equal("CorpusEntry_" + unityVersion, dict["m_Title"]);
            Assert.Equal(7, dict["m_Level"]);
            Assert.Equal(1.75f, (float)dict["m_Weight"]!, 4);

            // Export content verification: JSON file contains exact serialized values
            var mono = Assert.Single(sf.Objects.OfType<MonoBehaviour>());
            var ctx = new ExportConversionContext(new List<SerializedFile> { sf });
            Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(mono, mono.m_Name), outDir, ctx, new ExportOptionsState()));

            var jsonPath = Path.Combine(outDir, "ItemCatalogConfig.json");
            Assert.True(File.Exists(jsonPath));
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            Assert.Equal("CorpusEntry_" + unityVersion, doc.RootElement.GetProperty("m_Title").GetString());
            Assert.Equal(7, doc.RootElement.GetProperty("m_Level").GetInt32());
            Assert.Equal(1.75f, doc.RootElement.GetProperty("m_Weight").GetSingle(), 4);
            Assert.Equal(new[] { 100, 250, 500 }, doc.RootElement.GetProperty("m_Scores").EnumerateArray().Select(e => e.GetInt32()).ToArray());
        }

        [Fact]
        public void MonoBehaviour_EmptyStructVector_CliExportsCompleteJson()
        {
            using var temp = new TempDirectory();
            string inputPath = WriteEmptyStructVectorMonoBehaviour(temp.Path);
            string outDir = Path.Combine(temp.Path, "out");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int exit = CLI.CliRunner.Run(
                ["export", inputPath, "--output", outDir, "--type", "MonoBehaviour", "--no-local-profiles", "--no-decompression-cache"],
                stdout,
                stderr);

            Assert.True(exit == CLI.CliRunner.ExitSuccess, stderr.ToString());
            string jsonPath = Assert.Single(Directory.EnumerateFiles(outDir, "*.json", SearchOption.AllDirectories));
            AssertEmptyStructVectorJson(jsonPath);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(3_000L)]
        public void MonoBehaviour_EmptyStructVector_BatchHonorsJsonExpansionBudget(long? maxExpansionBytes)
        {
            using var temp = new TempDirectory();
            string inputPath = WriteEmptyStructVectorMonoBehaviour(temp.Path);
            string outDir = Path.Combine(temp.Path, "out");
            using var budget = maxExpansionBytes is long bytes
                ? new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxExportMemoryBytes = bytes })
                : null;
            using var manager = new AssetsManager { MemoryBudget = budget };
            manager.LoadFiles(inputPath);

            var result = new BatchExportEngine(manager, ExportPreset.CreateDefault()).Execute(new BatchExportRequest
            {
                InputPath = inputPath,
                OutputDirectory = outDir,
            });

            var entry = Assert.Single(result.Manifest.Entries);
            if (maxExpansionBytes.HasValue)
            {
                Assert.Equal(BatchEntryStatus.Failed, entry.Status);
                Assert.NotNull(entry.FailureMessage);
                Assert.Contains("JSON output budget", entry.FailureMessage, StringComparison.Ordinal);
                Assert.Equal(result.ManifestFilePath, Assert.Single(Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories)));
            }
            else
            {
                Assert.Equal(BatchEntryStatus.Exported, entry.Status);
                AssertEmptyStructVectorJson(Path.Combine(outDir, entry.OutputRelativePath));
            }
        }

        [Theory]
        [InlineData("2019.4.40f1", SerializedFileFormatVersion.StoresTypeDependencies)]
        [InlineData("6000.0.28f1", SerializedFileFormatVersion.LargeFilesSupport)]
        public void MeshHierarchy_ReadAndObjGlbExportVerification(
            string unityVersion,
            SerializedFileFormatVersion formatVersion)
        {

            var version = ParseVersion(unityVersion);
            const long goPathId = 1;
            const long trPathId = 2;
            const long mfPathId = 3;
            const long mrPathId = 4;
            const long meshPathId = 5;

            var sfBytes = BuildSerializedFile(
                unityVersion,
                formatVersion,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: false,
                new[]
                {
                    new SyntheticObjectSpec(goPathId, (int)ClassIDType.GameObject, BuildGameObjectData("TriangleNode", new[] { trPathId, mfPathId, mrPathId })),
                    new SyntheticObjectSpec(trPathId, (int)ClassIDType.Transform, BuildTransformData(goPathId)),
                    new SyntheticObjectSpec(mfPathId, (int)ClassIDType.MeshFilter, BuildMeshFilterData(goPathId, meshPathId)),
                    new SyntheticObjectSpec(mrPathId, (int)ClassIDType.MeshRenderer, BuildMeshRendererData(version, goPathId)),
                    new SyntheticObjectSpec(meshPathId, (int)ClassIDType.Mesh, BuildTriangleMeshData(version, "CorpusTriangle"))
                });

            using var temp = new TempDirectory();
            var assetsPath = Path.Combine(temp.Path, "mesh_scene.assets");
            File.WriteAllBytes(assetsPath, sfBytes);

            using var manager = new AssetsManager();
            manager.LoadFiles(assetsPath);

            // 1) Read verification: all 5 objects consume exact byteSize and Mesh geometry unpacks accurately
            var sf = Assert.Single(manager.assetsFileList);
            AssertAllObjectsConsumeExactByteSize(sf, verifyTypeTreeRead: false);

            var go = Assert.Single(sf.Objects.OfType<GameObject>());
            var mesh = Assert.Single(sf.Objects.OfType<Mesh>());
            Assert.NotNull(go.m_Transform);
            Assert.NotNull(go.m_MeshFilter);
            Assert.NotNull(go.m_MeshRenderer);

            mesh.EnsureProcessed();
            Assert.Equal("CorpusTriangle", mesh.m_Name);
            Assert.Equal(3, mesh.m_VertexCount);
            Assert.Equal(new uint[] { 0, 1, 2 }, mesh.m_Indices);
            Assert.NotNull(mesh.m_Vertices);
            Assert.Equal(9, mesh.m_Vertices!.Length);
            Assert.Equal(1.0f, mesh.m_Vertices[3], 4); // v1.x = 1
            Assert.Equal(1.0f, mesh.m_Vertices[7], 4); // v2.y = 1

            // 2) Export content verification: OBJ output
            var objPath = Path.Combine(temp.Path, "CorpusTriangle.obj");
            Assert.True(AssetExportService.ExportMeshToObj(mesh, objPath));
            var objLines = File.ReadAllLines(objPath, Encoding.UTF8);
            Assert.Contains("g CorpusTriangle", objLines);
            Assert.Equal(3, objLines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
            Assert.Equal(3, objLines.Count(l => l.StartsWith("vt ", StringComparison.Ordinal)));
            Assert.Equal(3, objLines.Count(l => l.StartsWith("vn ", StringComparison.Ordinal)));
            Assert.Equal(1, objLines.Count(l => l.StartsWith("f ", StringComparison.Ordinal)));

            // 3) Export content verification: GLB output validated by Gltf2StructuralValidator
            var glbPath = Path.Combine(temp.Path, "CorpusTriangle.glb");
            var converter = new ModelConverter(go, ImageFormat.Png);
            ModelExporter.ExportGltf(glbPath, converter, binary: true);

            var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
            Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
            Assert.Equal(1, validation.MeshCount);
            Assert.True(validation.NodeCount >= 1);

            var glbBytes = File.ReadAllBytes(glbPath);
            Assert.True(Gltf2StructuralValidator.TryExtractGlbParts(glbBytes, out var gltfJson, out _));
            using var doc = JsonDocument.Parse(gltfJson);
            var prim = doc.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0];
            var attrs = prim.GetProperty("attributes");
            Assert.True(attrs.TryGetProperty("POSITION", out _));
            Assert.True(attrs.TryGetProperty("NORMAL", out _));
            Assert.True(attrs.TryGetProperty("TEXCOORD_0", out _));
        }


        // =========================================================================
        // Platform Texture Fixture Definitions (Deterministic Encoded Blocks & Expected Pixels)
        // =========================================================================

        private sealed record PlatformTextureSpec(
            string Name,
            int Width,
            int Height,
            TextureFormat Format,
            byte[] EncodedBytes,
            byte[] ExpectedRgbaPixels);

        private static PlatformTextureSpec[] GetPlatformTextureSpecs(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 => new[]
            {
                BuildRgba32Spec("win_rgba32"),
                BuildDxt1Spec("win_dxt1"),
                BuildDxt5Spec("win_dxt5")
            },
            BuildTarget.Android => new[]
            {
                BuildEtc2RgbSpec("android_etc2_rgb"),
                BuildEtc2Rgba8Spec("android_etc2_rgba8"),
                BuildAstcRgba4x4Spec("android_astc_4x4")
            },
            BuildTarget.iOS => new[]
            {
                BuildPvrtcRgba4Spec("ios_pvrtc_rgba4"),
                BuildAstcRgba4x4Spec("ios_astc_4x4"),
                BuildRgba32Spec("ios_rgba32")
            },
            BuildTarget.WebGL => new[]
            {
                BuildDxt5Spec("webgl_dxt5"),
                BuildEtc2Rgba8Spec("webgl_etc2_rgba8"),
                BuildRgba32Spec("webgl_rgba32")
            },
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
        };

        private static byte[] BuildPlatformTextureSerializedFile(
            string unityVersion,
            BuildTarget target,
            PlatformTextureSpec[] specs)
        {
            var version = ParseVersion(unityVersion);
            var objects = specs
                .Select((spec, i) => new SyntheticObjectSpec(
                    PathId: 100 + i,
                    ClassId: (int)ClassIDType.Texture2D,
                    Payload: BuildTexture2DData(version, spec.Name, spec.Width, spec.Height, spec.Format, spec.EncodedBytes)))
                .ToArray();

            return BuildSerializedFile(
                unityVersion,
                SerializedFileFormatVersion.LargeFilesSupport,
                target,
                enableTypeTree: false,
                objects);
        }

        private static PlatformTextureSpec BuildRgba32Spec(string name)
        {
            var pixels = BuildDistinctRgba4x4Pixels();
            return new PlatformTextureSpec(name, 4, 4, TextureFormat.RGBA32, pixels, pixels);
        }

        private static PlatformTextureSpec BuildDxt1Spec(string name)
        {
            // 4x4 BC1 block: c0=red(255,0,0), c1=blue(0,0,255), c2=(170,0,85), c3=(85,0,170)
            byte[] block = { 0x00, 0xF8, 0x1F, 0x00, 0xE4, 0x00, 0x55, 0xAA };
            var expected = new byte[4 * 4 * 4];
            void Set(int idx, byte r, byte g, byte b, byte a)
            {
                expected[idx * 4 + 0] = r;
                expected[idx * 4 + 1] = g;
                expected[idx * 4 + 2] = b;
                expected[idx * 4 + 3] = a;
            }
            Set(0, 255, 0, 0, 255);
            Set(1, 0, 0, 255, 255);
            Set(2, 170, 0, 85, 255);
            Set(3, 85, 0, 170, 255);
            for (int i = 4; i < 8; i++) Set(i, 255, 0, 0, 255);
            for (int i = 8; i < 12; i++) Set(i, 0, 0, 255, 255);
            for (int i = 12; i < 16; i++) Set(i, 170, 0, 85, 255);

            return new PlatformTextureSpec(name, 4, 4, TextureFormat.DXT1, block, expected);
        }

        private static PlatformTextureSpec BuildDxt5Spec(string name)
        {
            // 4x4 BC3 block:
            //   Alpha block: a0=200, a1=80, all 3-bit indices=0 -> constant alpha 200
            //   Color block: c0=0x07E0 (R=0,G=255,B=0), c1=0x001F (R=0,G=0,B=255); rows 0-1 use c0, rows 2-3 use c1
            byte[] block =
            {
                200, 80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0xE0, 0x07, 0x1F, 0x00, 0x00, 0x00, 0x55, 0x55
            };
            var expected = new byte[4 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int o = (y * 4 + x) * 4;
                    expected[o + 0] = 0;
                    expected[o + 1] = y < 2 ? (byte)255 : (byte)0;
                    expected[o + 2] = y < 2 ? (byte)0 : (byte)255;
                    expected[o + 3] = 200;
                }
            }
            return new PlatformTextureSpec(name, 4, 4, TextureFormat.DXT5, block, expected);
        }

        private static PlatformTextureSpec BuildEtc2RgbSpec(string name)
        {
            // Individual mode ETC2 RGB block (diff=0, flip=0 -> left 2 cols subblock 0, right 2 cols subblock 1)
            // code[0]=0, code[1]=0 -> modifier[0] = +2; all pixel selectors = 0 (+2)
            // subblock 0 base = (0xCC, 0x88, 0x44) + 2 = (206, 138, 70)
            // subblock 1 base = (0x44, 0x22, 0xEE) + 2 = (70, 36, 240)
            byte[] block = { 0xC4, 0x82, 0x4E, 0x00, 0x00, 0x00, 0x00, 0x00 };
            var expected = BuildEtc2ExpectedPixels(alpha: 255);
            return new PlatformTextureSpec(name, 4, 4, TextureFormat.ETC2_RGB, block, expected);
        }

        private static PlatformTextureSpec BuildEtc2Rgba8Spec(string name = "etc2_rgba8")
        {
            // 8-byte alpha block (base=180, multiplier=0 -> constant alpha 180) + 8-byte ETC2 RGB block
            byte[] block =
            {
                180, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0xC4, 0x82, 0x4E, 0x00, 0x00, 0x00, 0x00, 0x00
            };
            var expected = BuildEtc2ExpectedPixels(alpha: 180);
            return new PlatformTextureSpec(name, 4, 4, TextureFormat.ETC2_RGBA8, block, expected);
        }

        private static byte[] BuildEtc2ExpectedPixels(byte alpha)
        {
            var expected = new byte[4 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int o = (y * 4 + x) * 4;
                    if (x < 2)
                    {
                        expected[o + 0] = 206;
                        expected[o + 1] = 138;
                        expected[o + 2] = 70;
                    }
                    else
                    {
                        expected[o + 0] = 70;
                        expected[o + 1] = 36;
                        expected[o + 2] = 240;
                    }
                    expected[o + 3] = alpha;
                }
            }
            return expected;
        }

        private static PlatformTextureSpec BuildAstcRgba4x4Spec(string name)
        {
            // Valid ASTC 4x4 void-extent constant color block -> exact RGBA (36, 153, 210, 204)
            var block = new byte[16];
            block[0] = 0xFC;
            block[1] = 0xFD;
            block[9] = 36;
            block[11] = 153;
            block[13] = 210;
            block[15] = 204;
            var expected = BuildSolidRgba4x4Pixels(36, 153, 210, 204);
            return new PlatformTextureSpec(name, 4, 4, TextureFormat.ASTC_RGBA_4x4, block, expected);
        }

        private static PlatformTextureSpec BuildPvrtcRgba4Spec(string name)
        {
            // 8x8 PVRTC 4bpp (2x2 blocks = 32 bytes). All 4 blocks carry translucent ca = cb = 0x5F80, mod_mode = 0, weights = 0:
            //   a.r = 31 -> 255, a.g = 17 -> 140, a.b = 0 -> 0, a.a = 10 -> 170
            byte[] singleBlock = { 0x00, 0x00, 0x00, 0x00, 0x80, 0x5F, 0x80, 0x5F };
            var data = new byte[32];
            for (int b = 0; b < 4; b++)
            {
                Buffer.BlockCopy(singleBlock, 0, data, b * 8, 8);
            }

            var expected = new byte[8 * 8 * 4];
            for (int i = 0; i < 64; i++)
            {
                expected[i * 4 + 0] = 255;
                expected[i * 4 + 1] = 140;
                expected[i * 4 + 2] = 0;
                expected[i * 4 + 3] = 170;
            }
            return new PlatformTextureSpec(name, 8, 8, TextureFormat.PVRTC_RGBA4, data, expected);
        }

        // =========================================================================
        // Deterministic Unity Binary Builders (SerializedFile, Objects, Bundles, FSB5, LZMA)
        // =========================================================================

        private static SyntheticObjectSpec[] BuildGenerationSampleObjects(int[] version, string textPayload, byte[] rgbaPixels, bool enableTypeTree)
        {
            var list = new List<SyntheticObjectSpec>
            {
                new(10, (int)ClassIDType.TextAsset, BuildTextAssetData("gen_notes", textPayload), enableTypeTree ? BuildTextAssetTypeTree() : null),
                new(20, (int)ClassIDType.Texture2D, BuildTexture2DData(version, "gen_rgba32", 4, 4, TextureFormat.RGBA32, rgbaPixels))
            };
            if (enableTypeTree)
            {
                var versionTag = $"{version[0]}.{version[1]}.{version[2]}f{version[3]}";
                list.Add(new SyntheticObjectSpec(
                    30,
                    (int)ClassIDType.MonoBehaviour,
                    BuildMonoBehaviourData("gen_config", $"Config_{versionTag}", 42, 2.5f, new[] { 10, 20, 30 }),
                    BuildMonoBehaviourTypeTree()));
            }
            return list.ToArray();
        }

        private static byte[] BuildSerializedFile(
            string unityVersion,
            SerializedFileFormatVersion formatVersion,
            BuildTarget targetPlatform,
            bool enableTypeTree,
            IReadOnlyList<SyntheticObjectSpec> objects)
        {
            bool isLargeFormat = formatVersion >= SerializedFileFormatVersion.LargeFilesSupport;
            int headerSize = isLargeFormat ? 48 : 20;

            // Group distinct types (preserving first-seen order; each MonoBehaviour gets its own type entry)
            var typeSpecs = new List<(int ClassId, IReadOnlyList<TypeTreeNodeSpec>? Nodes)>();
            var typeIndexByObject = new int[objects.Count];
            for (int i = 0; i < objects.Count; i++)
            {
                var obj = objects[i];
                int existing = obj.ClassId == (int)ClassIDType.MonoBehaviour
                    ? -1
                    : typeSpecs.FindIndex(t => t.ClassId == obj.ClassId);
                if (existing < 0)
                {
                    existing = typeSpecs.Count;
                    typeSpecs.Add((obj.ClassId, obj.TypeTreeNodes));
                }
                typeIndexByObject[i] = existing;
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)targetPlatform);
            bw.Write(enableTypeTree);

            // Types
            bw.Write(typeSpecs.Count);
            foreach (var (classId, nodes) in typeSpecs)
            {
                bw.Write(classId);
                bw.Write(false); // m_IsStrippedType
                bw.Write((short)-1); // m_ScriptTypeIndex
                if (classId == (int)ClassIDType.MonoBehaviour)
                {
                    bw.Write(new byte[16]); // m_ScriptID
                }
                bw.Write(new byte[16]); // m_OldTypeHash

                if (enableTypeTree)
                {
                    WriteTypeTreeBlob32(bw, nodes ?? Array.Empty<TypeTreeNodeSpec>());
                    bw.Write(0); // m_TypeDependencies count (format >= 21)
                }
            }

            // Objects
            bw.Write(objects.Count);
            long relativeOffset = 0;
            for (int i = 0; i < objects.Count; i++)
            {
                AlignStream(bw, 4);
                bw.Write(objects[i].PathId);
                if (isLargeFormat)
                {
                    bw.Write(relativeOffset);
                }
                else
                {
                    bw.Write(checked((uint)relativeOffset));
                }
                bw.Write((uint)objects[i].Payload.Length);
                bw.Write(typeIndexByObject[i]);
                relativeOffset += (objects[i].Payload.Length + 7L) & ~7L;
            }

            bw.Write(0); // m_ScriptTypes
            bw.Write(0); // m_Externals
            bw.Write(0); // m_RefTypes (format >= 20)
            bw.Write((byte)0); // userInformation

            uint metadataSize = (uint)(ms.Position - headerSize);
            AlignStream(bw, 16);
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
            if (isLargeFormat)
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)formatVersion);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
                BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
                BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), metadataSize);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4, 4), (uint)bytes.Length);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)formatVersion);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12, 4), (uint)dataOffset);
            }
            return bytes;
        }

        private static void WriteTypeTreeBlob32(BinaryWriter bw, IReadOnlyList<TypeTreeNodeSpec> nodes)
        {
            var strings = new List<string>();
            var offsets = new Dictionary<string, uint>(StringComparer.Ordinal);
            uint GetOffset(string s)
            {
                if (!offsets.TryGetValue(s, out var offset))
                {
                    offset = (uint)strings.Sum(x => Encoding.ASCII.GetByteCount(x) + 1);
                    offsets[s] = offset;
                    strings.Add(s);
                }
                return offset;
            }

            var nodeBuffer = new MemoryStream();
            using (var nbw = new BinaryWriter(nodeBuffer, Encoding.UTF8, leaveOpen: true))
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    nbw.Write((ushort)1);
                    nbw.Write((byte)n.Level);
                    nbw.Write(n.TypeFlags);
                    nbw.Write(GetOffset(n.Type));
                    nbw.Write(GetOffset(n.Name));
                    nbw.Write(n.ByteSize);
                    nbw.Write(i);
                    nbw.Write(n.MetaFlag);
                    nbw.Write(0UL); // m_RefTypeHash (format >= 19)
                }
            }

            var stringBuffer = Encoding.ASCII.GetBytes(string.Concat(strings.Select(s => s + "\0")));
            bw.Write(nodes.Count);
            bw.Write(stringBuffer.Length);
            bw.Write(nodeBuffer.ToArray());
            bw.Write(stringBuffer);
        }

        private static TypeTreeNodeSpec[] BuildTextAssetTypeTree() => new[]
        {
            new TypeTreeNodeSpec(0, "TextAsset", "Base", -1, 0, 0x8000),
            new TypeTreeNodeSpec(1, "string", "m_Name", -1, 0, 0x8000),
            new TypeTreeNodeSpec(2, "Array", "Array", -1, 1, 0x4000),
            new TypeTreeNodeSpec(3, "int", "size", 4, 0, 0),
            new TypeTreeNodeSpec(3, "char", "data", 1, 0, 0),
            new TypeTreeNodeSpec(1, "string", "m_Script", -1, 0, 0x8000),
            new TypeTreeNodeSpec(2, "Array", "Array", -1, 1, 0x4000),
            new TypeTreeNodeSpec(3, "int", "size", 4, 0, 0),
            new TypeTreeNodeSpec(3, "char", "data", 1, 0, 0)
        };

        private static TypeTreeNodeSpec[] BuildMonoBehaviourTypeTree() => new[]
        {
            new TypeTreeNodeSpec(0, "MonoBehaviour", "Base", -1, 0, 0),
            new TypeTreeNodeSpec(1, "PPtr<GameObject>", "m_GameObject", 12, 0, 0),
            new TypeTreeNodeSpec(2, "int", "m_FileID", 4, 0, 0),
            new TypeTreeNodeSpec(2, "SInt64", "m_PathID", 8, 0, 0),
            new TypeTreeNodeSpec(1, "UInt8", "m_Enabled", 1, 0, 0x4000),
            new TypeTreeNodeSpec(1, "PPtr<MonoScript>", "m_Script", 12, 0, 0),
            new TypeTreeNodeSpec(2, "int", "m_FileID", 4, 0, 0),
            new TypeTreeNodeSpec(2, "SInt64", "m_PathID", 8, 0, 0),
            new TypeTreeNodeSpec(1, "string", "m_Name", -1, 0, 0),
            new TypeTreeNodeSpec(2, "Array", "Array", -1, 1, 0x4000),
            new TypeTreeNodeSpec(3, "int", "size", 4, 0, 0),
            new TypeTreeNodeSpec(3, "char", "data", 1, 0, 0),
            new TypeTreeNodeSpec(1, "string", "m_Title", -1, 0, 0),
            new TypeTreeNodeSpec(2, "Array", "Array", -1, 1, 0x4000),
            new TypeTreeNodeSpec(3, "int", "size", 4, 0, 0),
            new TypeTreeNodeSpec(3, "char", "data", 1, 0, 0),
            new TypeTreeNodeSpec(1, "int", "m_Level", 4, 0, 0),
            new TypeTreeNodeSpec(1, "float", "m_Weight", 4, 0, 0),
            new TypeTreeNodeSpec(1, "vector", "m_Scores", -1, 0, 0),
            new TypeTreeNodeSpec(2, "Array", "Array", -1, 1, 0),
            new TypeTreeNodeSpec(3, "int", "size", 4, 0, 0),
            new TypeTreeNodeSpec(3, "int", "data", 4, 0, 0)
        };

        private static byte[] BuildTextAssetData(string name, string text)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, text);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildMonoBehaviourData(string name, string title, int level, float weight, int[] scores)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(0); // m_GameObject.m_FileID
            bw.Write(0L); // m_GameObject.m_PathID
            bw.Write((byte)1); // m_Enabled
            AlignStream(bw, 4);
            bw.Write(0); // m_Script.m_FileID
            bw.Write(0L); // m_Script.m_PathID
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, title);
            bw.Write(level);
            bw.Write(weight);
            bw.Write(scores.Length);
            foreach (var s in scores)
            {
                bw.Write(s);
            }
            bw.Flush();
            return ms.ToArray();
        }

        private static string WriteEmptyStructVectorMonoBehaviour(string directory)
        {
            var payload = BuildMonoBehaviourData("EmptyStructVector", string.Empty, level: 0, weight: 0f, scores: []);
            int collectionOffset = payload.Length;
            Array.Resize(ref payload, collectionOffset + 2 * sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(collectionOffset), EmptyStructCollectionCount);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(collectionOffset + sizeof(int)), 73);

            var tree = BuildMonoBehaviourTypeTree().Concat(new TypeTreeNodeSpec[]
            {
                new(1, "vector", "m_EmptyItems", -1, 0, 0),
                new(2, "Array", "Array", -1, 1, 0),
                new(3, "int", "size", 4, 0, 0),
                new(3, "EmptyStruct", "data", 0, 0, 0),
                new(1, "int", "m_Following", 4, 0, 0),
            }).ToArray();
            var bytes = BuildSerializedFile(
                "2022.3.42f1",
                SerializedFileFormatVersion.LargeFilesSupport,
                BuildTarget.StandaloneWindows64,
                enableTypeTree: true,
                [new SyntheticObjectSpec(50, (int)ClassIDType.MonoBehaviour, payload, tree)]);
            string path = Path.Combine(directory, "empty_struct_vector.assets");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static void AssertEmptyStructVectorJson(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var items = doc.RootElement.GetProperty("m_EmptyItems");
            Assert.Equal(EmptyStructCollectionCount, items.GetArrayLength());
            Assert.All(items.EnumerateArray(), item => Assert.Empty(item.EnumerateObject()));
            Assert.Equal(73, doc.RootElement.GetProperty("m_Following").GetInt32());
        }

        private static byte[] BuildTexture2DData(
            int[] version,
            string name,
            int width,
            int height,
            TextureFormat format,
            byte[] embeddedImageData,
            string? streamPath = null,
            long streamOffset = 0,
            uint streamSize = 0)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);

            // Texture base (2017.3+)
            if (version[0] < 2023 || (version[0] == 2023 && version[1] < 2))
            {
                bw.Write(4); // m_ForcedFallbackFormat
                bw.Write(false); // m_DownscaleFallback
            }
            if (version[0] > 2020 || (version[0] == 2020 && version[1] >= 2))
            {
                bw.Write(false); // m_IsAlphaChannelOptional
            }
            AlignStream(bw, 4);

            int completeImageSize = streamPath != null ? (int)streamSize : embeddedImageData.Length;
            bw.Write(width);
            bw.Write(height);
            bw.Write(completeImageSize);
            if (version[0] >= 2020)
            {
                bw.Write(0); // m_MipsStripped
            }
            bw.Write((int)format);
            bw.Write(1); // m_MipCount
            bw.Write(true); // m_IsReadable
            if (version[0] >= 2020)
            {
                bw.Write(false); // m_IsPreProcessed
            }
            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 2))
            {
                bw.Write(false); // m_IgnoreMipmapLimit
                AlignStream(bw, 4);
                WriteAlignedString(bw, string.Empty); // m_MipmapLimitGroupName
            }
            else if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3))
            {
                bw.Write(false); // m_IgnoreMasterTextureLimit
            }

            bw.Write(false); // m_StreamingMipmaps
            AlignStream(bw, 4);
            bw.Write(0); // m_StreamingMipmapsPriority
            bw.Write(1); // m_ImageCount
            bw.Write(2); // m_TextureDimension (Tex2D)

            // GLTextureSettings (2017+)
            bw.Write(1); // m_FilterMode
            bw.Write(1); // m_Aniso
            bw.Write(0f); // m_MipBias
            bw.Write(0); // m_WrapU
            bw.Write(0); // m_WrapV
            bw.Write(0); // m_WrapW

            bw.Write(0); // m_LightmapFormat
            bw.Write(1); // m_ColorSpace (Linear)

            if (version[0] > 2020 || (version[0] == 2020 && version[1] >= 2))
            {
                bw.Write(0); // m_PlatformBlob.size = 0
                AlignStream(bw, 4);
            }

            if (streamPath != null)
            {
                bw.Write(0); // image_data_size = 0 -> read StreamingInfo
                WriteStreamingInfo(bw, version, streamOffset, streamSize, streamPath);
            }
            else
            {
                bw.Write(embeddedImageData.Length);
                bw.Write(embeddedImageData);
                AlignStream(bw, 4);
                WriteStreamingInfo(bw, version, 0, 0, string.Empty);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildAudioClipData(
            string name,
            int channels,
            int frequency,
            float lengthSeconds,
            string sourcePath,
            long offset,
            long size,
            AudioCompressionFormat compressionFormat)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);
            bw.Write(0); // m_LoadType (DecompressOnLoad)
            bw.Write(channels);
            bw.Write(frequency);
            bw.Write(16); // m_BitsPerSample
            bw.Write(lengthSeconds);
            bw.Write(false); // m_IsTrackerFormat
            AlignStream(bw, 4);
            bw.Write(0); // m_SubsoundIndex
            bw.Write(true); // m_PreloadAudioData
            bw.Write(false); // m_LoadInBackground
            bw.Write(false); // m_Legacy3D
            AlignStream(bw, 4);
            WriteAlignedString(bw, sourcePath);
            bw.Write(offset);
            bw.Write(size);
            bw.Write((int)compressionFormat);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildGameObjectData(string name, long[] componentPathIds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(componentPathIds.Length);
            foreach (var pathId in componentPathIds)
            {
                bw.Write(0);
                bw.Write(pathId);
            }
            bw.Write(0); // m_Layer
            WriteAlignedString(bw, name);
            bw.Write((ushort)0); // m_Tag
            bw.Write(true); // m_IsActive
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildTransformData(long gameObjectPathId)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(0);
            bw.Write(gameObjectPathId);
            bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f); // m_LocalRotation
            bw.Write(0f); bw.Write(0f); bw.Write(0f); // m_LocalPosition
            bw.Write(1f); bw.Write(1f); bw.Write(1f); // m_LocalScale
            bw.Write(0); // m_Children.size
            bw.Write(0); bw.Write(0L); // m_Father
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildMeshFilterData(long gameObjectPathId, long meshPathId)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(0); bw.Write(gameObjectPathId);
            bw.Write(0); bw.Write(meshPathId);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildMeshRendererData(int[] version, long gameObjectPathId)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(0); bw.Write(gameObjectPathId); // m_GameObject
            bw.Write(true); // m_Enabled
            bw.Write((byte)1); // m_CastShadows
            bw.Write((byte)1); // m_ReceiveShadows
            bw.Write((byte)1); // m_DynamicOccludee (2017.2+)
            if (version[0] >= 2021) bw.Write((byte)0); // m_StaticShadowCaster
            bw.Write((byte)1); // m_MotionVectors
            bw.Write((byte)1); // m_LightProbeUsage
            bw.Write((byte)1); // m_ReflectionProbeUsage
            if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3)) bw.Write((byte)0); // m_RayTracingMode
            if (version[0] >= 2020) bw.Write((byte)0); // m_RayTraceProcedural
            if (version[0] > 2023 || (version[0] == 2023 && version[1] >= 2))
            {
                bw.Write((byte)0); // m_RayTracingAccelStructBuildFlagsOverride
                bw.Write((byte)0); // m_RayTracingAccelStructBuildFlags
            }
            if (version[0] >= 6000) bw.Write((byte)0); // m_SmallMeshCulling
            AlignStream(bw, 4);

            bw.Write(1u); // m_RenderingLayerMask (2018+)
            bw.Write(0); // m_RendererPriority (2018.3+)
            bw.Write((ushort)0xFFFF); // m_LightmapIndex
            bw.Write((ushort)0xFFFF); // m_LightmapIndexDynamic
            for (int i = 0; i < 8; i++) bw.Write(0f); // m_LightmapTilingOffset + Dynamic
            bw.Write(0); // m_Materials.size = 0
            bw.Write((ushort)0); bw.Write((ushort)0); // m_StaticBatchInfo
            bw.Write(0); bw.Write(0L); // m_StaticBatchRoot
            bw.Write(0); bw.Write(0L); // m_ProbeAnchor
            bw.Write(0); bw.Write(0L); // m_LightProbeVolumeOverride
            bw.Write(0u); // m_SortingLayerID
            bw.Write((short)0); // m_SortingLayer
            bw.Write((short)0); // m_SortingOrder
            AlignStream(bw, 4);

            bw.Write(0); bw.Write(0L); // m_AdditionalVertexStreams
            if (version[0] >= 2020)
            {
                bw.Write(0); bw.Write(0L); // m_EnlightenVertexStream
            }
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildTriangleMeshData(int[] version, string name)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);

            // m_SubMeshes (1 triangle)
            bw.Write(1);
            bw.Write(0u); // firstByte
            bw.Write(3u); // indexCount
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(0u); // baseVertex (2017.3+)
            bw.Write(0u); // firstVertex
            bw.Write(3u); // vertexCount
            bw.Write(0.5f); bw.Write(0.5f); bw.Write(0f); // localAABB center
            bw.Write(0.5f); bw.Write(0.5f); bw.Write(0.1f); // localAABB extent

            // m_Shapes (empty BlendShapeData)
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);

            bw.Write(0); // m_BindPose
            bw.Write(0); // m_BoneNameHashes
            bw.Write(0u); // m_RootBoneNameHash
            bw.Write(0); // m_BonesAABB (2019+)
            bw.Write(0); // m_VariableBoneCountWeights (2019+)

            bw.Write((byte)0); // m_MeshCompression
            bw.Write(true); // m_IsReadable
            bw.Write(true); // m_KeepVertices
            bw.Write(true); // m_KeepIndices
            AlignStream(bw, 4);

            bw.Write(0); // m_IndexFormat = 16-bit
            bw.Write(6); // m_IndexBuffer byte length (3 * uint16)
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            AlignStream(bw, 4);

            // m_VertexData (3 vertices: position + normal + UV0 = 32 bytes/vertex)
            bw.Write(3u); // m_VertexCount
            bw.Write(14); // 14 channels (2018+)
            // Channel 0: Position (Float32 x3 @ offset 0)
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);
            // Channel 1: Normal (Float32 x3 @ offset 12)
            bw.Write((byte)0); bw.Write((byte)12); bw.Write((byte)0); bw.Write((byte)3);
            // Channels 2..3: unused
            for (int c = 2; c <= 3; c++) bw.Write(0u);
            // Channel 4: UV0 (Float32 x2 @ offset 24)
            bw.Write((byte)0); bw.Write((byte)24); bw.Write((byte)0); bw.Write((byte)2);
            // Channels 5..13: unused
            for (int c = 5; c < 14; c++) bw.Write(0u);

            bw.Write(3 * 32); // m_DataSize byte length
            // v0: (0, 0, 0), n=(0, 0, -1), uv=(0, 0)
            WriteVertex(bw, 0f, 0f, 0f, 0f, 0f, -1f, 0f, 0f);
            // v1: (1, 0, 0), n=(0, 0, -1), uv=(1, 0)
            WriteVertex(bw, 1f, 0f, 0f, 0f, 0f, -1f, 1f, 0f);
            // v2: (0, 1, 0), n=(0, 0, -1), uv=(0, 1)
            WriteVertex(bw, 0f, 1f, 0f, 0f, 0f, -1f, 0f, 1f);
            AlignStream(bw, 4);

            // m_CompressedMesh (empty)
            WriteEmptyPackedFloatVector(bw); // m_Vertices
            WriteEmptyPackedFloatVector(bw); // m_UV
            WriteEmptyPackedFloatVector(bw); // m_Normals
            WriteEmptyPackedFloatVector(bw); // m_Tangents
            WriteEmptyPackedIntVector(bw);   // m_Weights
            WriteEmptyPackedIntVector(bw);   // m_NormalSigns
            WriteEmptyPackedIntVector(bw);   // m_TangentSigns
            WriteEmptyPackedFloatVector(bw); // m_FloatColors
            WriteEmptyPackedIntVector(bw);   // m_BoneIndices
            WriteEmptyPackedIntVector(bw);   // m_Triangles
            bw.Write(0u);                    // m_UVInfo

            // m_LocalAABB
            bw.Write(0.5f); bw.Write(0.5f); bw.Write(0f);
            bw.Write(0.5f); bw.Write(0.5f); bw.Write(0.1f);

            bw.Write(0); // m_MeshUsageFlags
            if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 1))
            {
                bw.Write(0); // m_CookingOptions
            }
            bw.Write(0); // m_BakedConvexCollisionMesh
            bw.Write(0); // m_BakedTriangleCollisionMesh
            bw.Write(1f); bw.Write(1f); // m_MeshMetrics (2018.2+)
            AlignStream(bw, 4);
            WriteStreamingInfo(bw, version, 0, 0, string.Empty);

            bw.Flush();
            return ms.ToArray();

            static void WriteVertex(BinaryWriter w, float x, float y, float z, float nx, float ny, float nz, float u, float v)
            {
                w.Write(x); w.Write(y); w.Write(z);
                w.Write(nx); w.Write(ny); w.Write(nz);
                w.Write(u); w.Write(v);
            }

            static void WriteEmptyPackedFloatVector(BinaryWriter w)
            {
                w.Write(0u); w.Write(0f); w.Write(0f); w.Write(0); w.Write((byte)0); AlignStream(w, 4);
            }

            static void WriteEmptyPackedIntVector(BinaryWriter w)
            {
                w.Write(0u); w.Write(0); w.Write((byte)0); AlignStream(w, 4);
            }
        }

        private static byte[] BuildUnityFsBundle(string nodePath, byte[] payload, string unityRevision, string compressionKind)
        {
            (int blockCompId, int blocksInfoCompId, Func<byte[], byte[]> blockCompressor, Func<byte[], byte[]> infoCompressor) = compressionKind switch
            {
                "None" => ((int)CompressionType.None, (int)CompressionType.None, (Func<byte[], byte[]>)(b => b), (Func<byte[], byte[]>)(b => b)),
                "LZ4" => ((int)CompressionType.Lz4, (int)CompressionType.Lz4, CompressLz4, CompressLz4),
                "LZMA" => ((int)CompressionType.Lzma, (int)CompressionType.None, CompressLzmaLiteral, (Func<byte[], byte[]>)(b => b)),
                "Zstd" => (CustomZstdCompressionId, CustomZstdCompressionId, CompressZstd, CompressZstd),
                _ => throw new ArgumentOutOfRangeException(nameof(compressionKind), compressionKind, null)
            };

            var compressedBlock = blockCompressor(payload);

            byte[] uncompressedBlocksInfo;
            using (var bi = new MemoryStream())
            {
                bi.Write(new byte[16]); // uncompressedDataHash
                WriteInt32BE(bi, 1); // 1 storage block
                WriteUInt32BE(bi, (uint)payload.Length);
                WriteUInt32BE(bi, (uint)compressedBlock.Length);
                WriteUInt16BE(bi, (ushort)blockCompId);
                WriteInt32BE(bi, 1); // 1 directory node
                WriteInt64BE(bi, 0L);
                WriteInt64BE(bi, payload.Length);
                WriteUInt32BE(bi, 4u); // serialized file flag
                bi.Write(Encoding.UTF8.GetBytes(nodePath));
                bi.WriteByte(0);
                uncompressedBlocksInfo = bi.ToArray();
            }

            var storedBlocksInfo = infoCompressor(uncompressedBlocksInfo);
            var archiveFlags = (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined | (uint)blocksInfoCompId;

            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            WriteUInt32BE(ms, 6u);
            ms.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
            ms.Write(Encoding.ASCII.GetBytes(unityRevision + "\0"));
            var sizePos = ms.Position;
            ms.Write(new byte[8]);
            WriteUInt32BE(ms, (uint)storedBlocksInfo.Length);
            WriteUInt32BE(ms, (uint)uncompressedBlocksInfo.Length);
            WriteUInt32BE(ms, archiveFlags);
            ms.Write(storedBlocksInfo);
            ms.Write(compressedBlock);

            var result = ms.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(result.AsSpan((int)sizePos, 8), result.Length);
            return result;
        }

        private static byte[] CompressLz4(byte[] data)
        {
            var dst = new byte[LZ4Codec.MaximumOutputSize(data.Length)];
            int written = LZ4Codec.Encode(data, 0, data.Length, dst, 0, dst.Length, LZ4Level.L00_FAST);
            Assert.True(written > 0);
            return dst.AsSpan(0, written).ToArray();
        }

        private static byte[] CompressZstd(byte[] data)
        {
            var dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(data.Length))];
            Assert.True(ZstandardEncoder.TryCompress(data, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
            return dst.AsSpan(0, written).ToArray();
        }

        // Standard-compliant literal-mode LZMA encoder (lc=3, lp=0, pb=2 -> 0x5D, matching Unity's LZMA properties)
        // compatible with SevenZip.Compression.LZMA.Decoder.
        private static byte[] CompressLzmaLiteral(byte[] input)
        {
            using var output = new MemoryStream(input.Length + 64);
            // 5-byte LZMA properties: prop0 = 0x5D (lc=3, lp=0, pb=2), dictSize = 4096
            output.Write(new byte[] { 0x5D, 0x00, 0x10, 0x00, 0x00 });

            ulong low = 0;
            uint range = 0xFFFFFFFFu;
            uint cacheSize = 1;
            byte cache = 0;

            void ShiftLow()
            {
                uint lowHi = (uint)(low >> 32);
                if (lowHi != 0 || low < 0xFF000000UL)
                {
                    byte temp = cache;
                    do
                    {
                        output.WriteByte((byte)(temp + lowHi));
                        temp = 0xFF;
                    } while (--cacheSize != 0);
                    cache = (byte)((uint)low >> 24);
                }
                cacheSize++;
                low = (uint)low << 8;
            }

            void EncodeBit(ref uint prob, uint bit)
            {
                uint newBound = (range >> 11) * prob;
                if (bit == 0)
                {
                    range = newBound;
                    prob += (2048u - prob) >> 5;
                }
                else
                {
                    low += newBound;
                    range -= newBound;
                    prob -= prob >> 5;
                }
                while (range < (1u << 24))
                {
                    range <<= 8;
                    ShiftLow();
                }
            }

            var isMatchProbs = new uint[4];
            Array.Fill(isMatchProbs, 1024u);
            var litProbs = new uint[8][];
            for (int i = 0; i < 8; i++)
            {
                litProbs[i] = new uint[0x100];
                Array.Fill(litProbs[i], 1024u);
            }

            byte prevByte = 0;
            for (int pos = 0; pos < input.Length; pos++)
            {
                int posState = pos & 3;
                EncodeBit(ref isMatchProbs[posState], 0u);

                var coder = litProbs[prevByte >> 5];
                byte b = input[pos];
                uint symbol = 1u;
                for (int bitIndex = 7; bitIndex >= 0; bitIndex--)
                {
                    uint bit = (uint)((b >> bitIndex) & 1);
                    EncodeBit(ref coder[symbol], bit);
                    symbol = (symbol << 1) | bit;
                }
                prevByte = b;
            }

            for (int i = 0; i < 5; i++)
            {
                ShiftLow();
            }

            return output.ToArray();
        }

        private static byte[] BuildSingleSampleFsb5Pcm16(uint sampleRateId, int channels, short[] samples)
        {
            var payload = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(i * 2, 2), samples[i]);
            }

            uint chBits = channels switch { 1 => 0u, 2 => 1u, 6 => 2u, 8 => 3u, _ => 0u };
            var data = new byte[68 + payload.Length];
            Encoding.ASCII.GetBytes("FSB5").CopyTo(data, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), 8u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20, 4), (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), (uint)UnityAudioCodec.Pcm16);

            ulong meta = ((ulong)(sampleRateId & 0xFu) << 1)
                | ((ulong)(chBits & 0x3u) << 5)
                | ((ulong)((uint)samples.Length & 0x3FFFFFFFu) << 34);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(60, 8), meta);
            Buffer.BlockCopy(payload, 0, data, 68, payload.Length);
            return data;
        }

        private static byte[] BuildExpectedPcm16Wav(int sampleRate, int channels, short[] samples)
        {
            int dataBytes = samples.Length * 2;
            var wav = new byte[44 + dataBytes];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
            Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
            Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), (short)channels);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * 2);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * 2));
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
            Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
            for (int i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2, 2), samples[i]);
            }
            return wav;
        }

        private static byte[] BuildPaddedResourceBlob(int offset, byte[] payload)
        {
            var blob = new byte[offset + payload.Length + 16];
            Array.Fill(blob, (byte)0xA5);
            Buffer.BlockCopy(payload, 0, blob, offset, payload.Length);
            return blob;
        }

        private static byte[] BuildDistinctRgba4x4Pixels()
        {
            var pixels = new byte[4 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    int o = (y * 4 + x) * 4;
                    pixels[o + 0] = (byte)(30 + x * 60);
                    pixels[o + 1] = (byte)(20 + y * 70);
                    pixels[o + 2] = (byte)(220 - (x + y) * 25);
                    pixels[o + 3] = (byte)(180 + ((x * 11 + y * 17) & 0x3F));
                }
            }
            return pixels;
        }

        private static byte[] BuildSolidRgba4x4Pixels(byte r, byte g, byte b, byte a)
        {
            var pixels = new byte[4 * 4 * 4];
            for (int i = 0; i < 16; i++)
            {
                pixels[i * 4 + 0] = r;
                pixels[i * 4 + 1] = g;
                pixels[i * 4 + 2] = b;
                pixels[i * 4 + 3] = a;
            }
            return pixels;
        }

        // =========================================================================
        // Assertion & Stream Helpers
        // =========================================================================

        private static AssetItem CreateExportItem(Object obj, string name) => new(obj) { Name = name };


        private static void AssertAllObjectsConsumeExactByteSize(SerializedFile sf, bool verifyTypeTreeRead)
        {
            Assert.NotEmpty(sf.m_Objects);
            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                if (reader.type != ClassIDType.MonoBehaviour)
                {
                    Assert.Equal(info.byteSize, consumed);
                }
                else
                {
                    Assert.True(consumed <= info.byteSize);
                }

                if (verifyTypeTreeRead && info.serializedType?.m_Type != null && info.serializedType.m_Type.m_Nodes.Count > 0)
                {
                    reader.Reset();
                    TypeTreeHelper.ReadType(info.serializedType.m_Type, reader);
                    Assert.Equal(info.byteSize, reader.Position - info.byteStart);
                }
            }
        }

        private static void AssertBgraBufferMatchesRgbaPixels(byte[] bgra, int width, int height, byte[] expectedRgba)
        {
            Assert.Equal(width * height * 4, bgra.Length);
            Assert.Equal(width * height * 4, expectedRgba.Length);
            for (int i = 0; i < width * height; i++)
            {
                int o = i * 4;
                Assert.Equal(expectedRgba[o + 2], bgra[o + 0]); // B
                Assert.Equal(expectedRgba[o + 1], bgra[o + 1]); // G
                Assert.Equal(expectedRgba[o + 0], bgra[o + 2]); // R
                Assert.Equal(expectedRgba[o + 3], bgra[o + 3]); // A
            }
        }

        private static void AssertPngMatchesRgbaPixels(byte[] pngBytes, int width, int height, byte[] expectedRgba)
        {
            using var bitmap = ImageExtensions.DecodeBgraUnpremul(pngBytes);
            Assert.NotNull(bitmap);
            Assert.Equal(width, bitmap!.Width);
            Assert.Equal(height, bitmap.Height);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    var px = bitmap.GetPixel(x, y);
                    int o = (y * width + x) * 4;
                    Assert.Equal(expectedRgba[o + 0], px.Red);
                    Assert.Equal(expectedRgba[o + 1], px.Green);
                    Assert.Equal(expectedRgba[o + 2], px.Blue);
                    Assert.Equal(expectedRgba[o + 3], px.Alpha);
                }
            }
        }

        private static void AssertGridMeshObjMatchesTruth(Mesh gridMesh, string truthGridPath, string tempDir, string contextLabel)
        {
            gridMesh.EnsureProcessed();
            Assert.Equal("fixture_grid", gridMesh.m_Name);
            Assert.Equal(25, gridMesh.m_VertexCount);
            Assert.Equal(2, gridMesh.m_SubMeshes.Length);

            var expectedVertices = new List<(float X, float Y, float Z)>();
            var expectedSubmeshes = new List<int[]>();
            foreach (var rawLine in File.ReadAllLines(truthGridPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("v ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    Assert.Equal(4, parts.Length);
                    expectedVertices.Add((
                        ParseTruthFloat(parts[1]),
                        ParseTruthFloat(parts[2]),
                        ParseTruthFloat(parts[3])));
                }
                else if (line.StartsWith("submesh ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    expectedSubmeshes.Add(parts.Skip(2).Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray());
                }
            }

            Assert.Equal(25, expectedVertices.Count);
            Assert.Equal(2, expectedSubmeshes.Count);

            var objPath = Path.Combine(tempDir, "fixture_grid.obj");
            Assert.True(AssetExportService.ExportMeshToObj(gridMesh, objPath), $"{contextLabel}: ExportMeshToObj failed.");

            var actualVertices = new List<(float X, float Y, float Z)>();
            var actualUvs = 0;
            var actualNormals = 0;
            var actualSubmeshIndices = new List<List<int>>();
            List<int>? currentSubmesh = null;

            foreach (var rawLine in File.ReadAllLines(objPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("v ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    actualVertices.Add((
                        float.Parse(parts[1], CultureInfo.InvariantCulture),
                        float.Parse(parts[2], CultureInfo.InvariantCulture),
                        float.Parse(parts[3], CultureInfo.InvariantCulture)));
                }
                else if (line.StartsWith("vt ", StringComparison.Ordinal))
                {
                    actualUvs++;
                }
                else if (line.StartsWith("vn ", StringComparison.Ordinal))
                {
                    actualNormals++;
                }
                else if (line.StartsWith("g fixture_grid_", StringComparison.Ordinal))
                {
                    currentSubmesh = new List<int>();
                    actualSubmeshIndices.Add(currentSubmesh);
                }
                else if (line.StartsWith("f ", StringComparison.Ordinal))
                {
                    Assert.NotNull(currentSubmesh);
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    Assert.Equal(4, parts.Length);
                    // ExportMeshToObj reverses winding (i2, i1, i0) and uses 1-based vertex indices.
                    int f0 = int.Parse(parts[1].Split('/')[0], CultureInfo.InvariantCulture) - 1;
                    int f1 = int.Parse(parts[2].Split('/')[0], CultureInfo.InvariantCulture) - 1;
                    int f2 = int.Parse(parts[3].Split('/')[0], CultureInfo.InvariantCulture) - 1;
                    currentSubmesh!.Add(f2);
                    currentSubmesh.Add(f1);
                    currentSubmesh.Add(f0);
                }
            }

            Assert.Equal(expectedVertices.Count, actualVertices.Count);
            Assert.Equal(expectedVertices.Count, actualUvs);
            Assert.Equal(expectedVertices.Count, actualNormals);

            for (int i = 0; i < expectedVertices.Count; i++)
            {
                // ExportMeshToObj negates X when converting Unity left-handed coords to OBJ right-handed coords.
                Assert.Equal(-expectedVertices[i].X, actualVertices[i].X, 4);
                Assert.Equal(expectedVertices[i].Y, actualVertices[i].Y, 4);
                Assert.Equal(expectedVertices[i].Z, actualVertices[i].Z, 4);
            }

            Assert.Equal(expectedSubmeshes.Count, actualSubmeshIndices.Count);
            for (int s = 0; s < expectedSubmeshes.Count; s++)
            {
                Assert.Equal(expectedSubmeshes[s], actualSubmeshIndices[s].ToArray());
            }
        }

        private static float ParseTruthFloat(string token) =>
            float.Parse(token.Replace(',', '.'), CultureInfo.InvariantCulture);

        private static void AssertTextureMatchesTruthPng(Texture2D tex, string truthPngPath)
        {
            using var exportedStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false);
            Assert.NotNull(exportedStream);
            using var actual = ImageExtensions.DecodeBgraUnpremul(exportedStream!.ToArray());
            using var expected = ImageExtensions.DecodeBgraUnpremul(File.ReadAllBytes(truthPngPath));
            Assert.NotNull(actual);
            Assert.NotNull(expected);
            Assert.Equal(expected!.Width, actual!.Width);
            Assert.Equal(expected.Height, actual.Height);
            for (int y = 0; y < expected.Height; y++)
            {
                for (int x = 0; x < expected.Width; x++)
                {
                    Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
                }
            }
        }

        private static void WriteStreamingInfo(BinaryWriter bw, int[] version, long offset, uint size, string path)
        {
            if (version[0] >= 2020)
            {
                bw.Write(offset);
                bw.Write(size);
            }
            else
            {
                bw.Write(checked((uint)offset));
                bw.Write(size);
            }
            WriteAlignedString(bw, path);
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            if (bytes.Length > 0)
            {
                bw.Write(bytes);
                AlignStream(bw, 4);
            }
        }

        private static void AlignStream(BinaryWriter bw, int alignment)
        {
            long mod = bw.BaseStream.Position % alignment;
            if (mod != 0)
            {
                for (int i = 0; i < alignment - mod; i++)
                {
                    bw.Write((byte)0);
                }
            }
        }

        private static int[] ParseVersion(string unityVersion)
        {
            var parts = unityVersion.Split('.', 'f', 'p', 'b', 'a');
            return new[]
            {
                int.Parse(parts[0], CultureInfo.InvariantCulture),
                int.Parse(parts[1], CultureInfo.InvariantCulture),
                int.Parse(parts[2], CultureInfo.InvariantCulture),
                parts.Length > 3 && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var patch) ? patch : 1
            };
        }

        private static void WriteUInt16BE(Stream s, ushort v)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, v);
            s.Write(buf);
        }

        private static void WriteInt32BE(Stream s, int v)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buf, v);
            s.Write(buf);
        }

        private static void WriteUInt32BE(Stream s, uint v)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, v);
            s.Write(buf);
        }

        private static void WriteInt64BE(Stream s, long v)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(buf, v);
            s.Write(buf);
        }

        private static void AssertDecodedPatternBitmap(
            SKBitmap? decoded,
            SKBitmap expectedTruth,
            bool isExactLosslessSource,
            bool allowLossyTolerance,
            string context)
        {
            Assert.NotNull(decoded);
            Assert.Equal(expectedTruth.Width, decoded!.Width);
            Assert.Equal(expectedTruth.Height, decoded.Height);

            // Top-left 6x6 region is pure white in Truth/pattern64.png
            var corner = decoded.GetPixel(1, 1);
            Assert.True(corner.Red >= 240 && corner.Green >= 240 && corner.Blue >= 240,
                $"{context}: expected near-white top-left corner, got RGBA({corner.Red},{corner.Green},{corner.Blue},{corner.Alpha}).");

            if (isExactLosslessSource && !allowLossyTolerance)
            {
                for (int y = 0; y < expectedTruth.Height; y++)
                {
                    for (int x = 0; x < expectedTruth.Width; x++)
                    {
                        Assert.Equal(expectedTruth.GetPixel(x, y), decoded.GetPixel(x, y));
                    }
                }
                return;
            }

            long sumAbsRgbErr = 0;
            int minR = 255, maxR = 0, minG = 255, maxG = 0;
            for (int y = 0; y < expectedTruth.Height; y++)
            {
                for (int x = 0; x < expectedTruth.Width; x++)
                {
                    var e = expectedTruth.GetPixel(x, y);
                    var a = decoded.GetPixel(x, y);
                    sumAbsRgbErr += Math.Abs(e.Red - a.Red) + Math.Abs(e.Green - a.Green) + Math.Abs(e.Blue - a.Blue);
                    if (a.Red < minR) minR = a.Red;
                    if (a.Red > maxR) maxR = a.Red;
                    if (a.Green < minG) minG = a.Green;
                    if (a.Green > maxG) maxG = a.Green;
                }
            }

            double meanChannelErr = sumAbsRgbErr / (double)(expectedTruth.Width * expectedTruth.Height * 3);
            Assert.True(meanChannelErr < 15.0, $"{context}: mean RGB error {meanChannelErr:F2} exceeded threshold.");
            Assert.True(maxR - minR >= 200 && maxG - minG >= 200,
                $"{context}: expected full gradient color spread, got R=[{minR}..{maxR}], G=[{minG}..{maxG}].");
        }

        private static void AssertFloatRgbaMatchesTruth(
            float[] rgbaFloats,
            SKBitmap expectedTruth,
            bool isSrgb,
            bool isExactLosslessSource,
            float tolerance,
            string context)
        {
            static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

            Assert.Equal(expectedTruth.Width * expectedTruth.Height * 4, rgbaFloats.Length);
            int cornerIdx = (1 * expectedTruth.Width + 1) * 4;
            Assert.True(rgbaFloats[cornerIdx] >= 0.85f && rgbaFloats[cornerIdx + 1] >= 0.85f && rgbaFloats[cornerIdx + 2] >= 0.85f,
                $"{context}: expected near-white top-left float corner, got ({rgbaFloats[cornerIdx]:F3},{rgbaFloats[cornerIdx + 1]:F3},{rgbaFloats[cornerIdx + 2]:F3},{rgbaFloats[cornerIdx + 3]:F3}).");

            if (isExactLosslessSource)
            {
                for (int y = 0; y < expectedTruth.Height; y++)
                {
                    for (int x = 0; x < expectedTruth.Width; x++)
                    {
                        var e = expectedTruth.GetPixel(x, y);
                        float expR = isSrgb ? SrgbToLinear(e.Red / 255f) : e.Red / 255f;
                        float expG = isSrgb ? SrgbToLinear(e.Green / 255f) : e.Green / 255f;
                        float expB = isSrgb ? SrgbToLinear(e.Blue / 255f) : e.Blue / 255f;
                        float expA = e.Alpha / 255f;
                        int o = (y * expectedTruth.Width + x) * 4;
                        Assert.True(MathF.Abs(rgbaFloats[o + 0] - expR) <= tolerance, $"{context}: R mismatch at ({x},{y}) expected={expR:F5} actual={rgbaFloats[o + 0]:F5}");
                        Assert.True(MathF.Abs(rgbaFloats[o + 1] - expG) <= tolerance, $"{context}: G mismatch at ({x},{y}) expected={expG:F5} actual={rgbaFloats[o + 1]:F5}");
                        Assert.True(MathF.Abs(rgbaFloats[o + 2] - expB) <= tolerance, $"{context}: B mismatch at ({x},{y}) expected={expB:F5} actual={rgbaFloats[o + 2]:F5}");
                        Assert.True(MathF.Abs(rgbaFloats[o + 3] - expA) <= tolerance, $"{context}: A mismatch at ({x},{y}) expected={expA:F5} actual={rgbaFloats[o + 3]:F5}");
                    }
                }
            }
            else
            {
                double sumErr = 0;
                for (int y = 0; y < expectedTruth.Height; y++)
                {
                    for (int x = 0; x < expectedTruth.Width; x++)
                    {
                        var e = expectedTruth.GetPixel(x, y);
                        double expR = isSrgb ? SrgbToLinear(e.Red / 255f) : e.Red / 255.0;
                        double expG = isSrgb ? SrgbToLinear(e.Green / 255f) : e.Green / 255.0;
                        double expB = isSrgb ? SrgbToLinear(e.Blue / 255f) : e.Blue / 255.0;
                        int o = (y * expectedTruth.Width + x) * 4;
                        sumErr += Math.Abs(rgbaFloats[o + 0] - expR)
                                + Math.Abs(rgbaFloats[o + 1] - expG)
                                + Math.Abs(rgbaFloats[o + 2] - expB);
                    }
                }
                double meanErr = sumErr / (expectedTruth.Width * expectedTruth.Height * 3.0);
                Assert.True(meanErr < 0.06, $"{context}: mean float RGB error {meanErr:F4} exceeded threshold.");
            }
        }

        private static float[] ValidateAndReadFloat32Tiff(byte[] bytes, int expectedWidth, int expectedHeight, string context)
        {
            Assert.True(bytes.Length >= 176, $"{context}: TIFF too short.");
            Assert.Equal((byte)'I', bytes[0]);
            Assert.Equal((byte)'I', bytes[1]);
            Assert.Equal((ushort)42, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2, 2)));
            uint ifdOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
            ushort entryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)ifdOffset, 2));
            Assert.Equal(12, entryCount);

            var tags = new Dictionary<ushort, uint>();
            int prevTag = -1;
            for (int i = 0; i < entryCount; i++)
            {
                int pos = (int)ifdOffset + 2 + i * 12;
                ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(pos, 2));
                uint valOrOff = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 8, 4));
                Assert.True(tag > prevTag, $"{context}: TIFF IFD tags not strictly ascending.");
                prevTag = tag;
                tags[tag] = valOrOff;
            }

            Assert.Equal((uint)expectedWidth, tags[256]);
            Assert.Equal((uint)expectedHeight, tags[257]);
            Assert.Equal(1u, tags[259] & 0xFFFFu); // Compression = None
            Assert.Equal(2u, tags[262] & 0xFFFFu); // Photometric = RGB
            Assert.Equal(4u, tags[277] & 0xFFFFu); // SamplesPerPixel = 4
            Assert.Equal(2u, tags[338] & 0xFFFFu); // ExtraSamples = Unassociated alpha

            uint bpsOffset = tags[258];
            uint sfOffset = tags[339];
            for (int c = 0; c < 4; c++)
            {
                Assert.Equal((ushort)32, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)bpsOffset + c * 2, 2)));
                Assert.Equal((ushort)3, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)sfOffset + c * 2, 2)));
            }

            uint stripOffset = tags[273];
            uint stripBytes = tags[279];
            int floatCount = expectedWidth * expectedHeight * 4;
            Assert.Equal((uint)(floatCount * 4), stripBytes);
            Assert.True(bytes.Length >= (int)(stripOffset + stripBytes));

            var floats = new float[floatCount];
            for (int i = 0; i < floatCount; i++)
            {
                floats[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan((int)stripOffset + i * 4, 4));
            }
            return floats;
        }

        private sealed class ParsedBinaryFbxSummary
        {
            public int Version { get; set; }
            public int ObjectsWithDoubleColonCount { get; set; }
            public bool HasTakesNode { get; set; }
            public Dictionary<string, int> DefinitionCounts { get; } = new(StringComparer.Ordinal);
            public List<string> ObjectNames { get; } = new();
            public HashSet<string> ClusterModes { get; } = new(StringComparer.Ordinal);
            public List<int[]> ClusterIndices { get; } = new();
            public List<double[]> ShapeVertices { get; } = new();
        }

        private static ParsedBinaryFbxSummary ParseBinaryFbxStrict(string path, string context)
        {
            var info = new ParsedBinaryFbxSummary();
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs, Encoding.UTF8);

            Assert.True(fs.Length > 27, $"{context}: FBX file too small ({fs.Length} bytes).");
            string magic = Encoding.ASCII.GetString(br.ReadBytes(23));
            Assert.Equal("Kaydara FBX Binary  \0\u001a\0", magic);
            info.Version = br.ReadInt32();
            Assert.True(info.Version >= 7100, $"{context}: unexpected FBX version {info.Version}.");

            bool use64Bit = info.Version >= 7500;
            while (fs.Position < fs.Length)
            {
                if (!ReadBinaryFbxNode(br, info, use64Bit, parentName: null, depth: 0, contextObjType: null))
                {
                    break;
                }
            }

            return info;
        }

        private static bool ReadBinaryFbxNode(
            BinaryReader br,
            ParsedBinaryFbxSummary info,
            bool use64Bit,
            string? parentName,
            int depth,
            string? contextObjType)
        {
            ulong endOffset = use64Bit ? br.ReadUInt64() : br.ReadUInt32();
            ulong numProps = use64Bit ? br.ReadUInt64() : br.ReadUInt32();
            ulong propListLen = use64Bit ? br.ReadUInt64() : br.ReadUInt32();
            byte nameLen = br.ReadByte();
            if (endOffset == 0 && numProps == 0 && propListLen == 0 && nameLen == 0)
            {
                return false;
            }

            string name = Encoding.UTF8.GetString(br.ReadBytes(nameLen));
            var props = new List<object>();

            for (ulong p = 0; p < numProps; p++)
            {
                char tc = (char)br.ReadByte();
                switch (tc)
                {
                    case 'C': props.Add(br.ReadByte() != 0); break;
                    case 'Y': props.Add(br.ReadInt16()); break;
                    case 'I': props.Add(br.ReadInt32()); break;
                    case 'L': props.Add(br.ReadInt64()); break;
                    case 'F': props.Add(br.ReadSingle()); break;
                    case 'D': props.Add(br.ReadDouble()); break;
                    case 'S':
                    {
                        int len = br.ReadInt32();
                        props.Add(Encoding.UTF8.GetString(br.ReadBytes(len)));
                        break;
                    }
                    case 'R':
                    {
                        int len = br.ReadInt32();
                        props.Add(br.ReadBytes(len));
                        break;
                    }
                    case 'd':
                    case 'f':
                    case 'i':
                    case 'l':
                    case 'b':
                    {
                        int elemCount = br.ReadInt32();
                        int enc = br.ReadInt32();
                        int compLen = br.ReadInt32();
                        byte[] raw = br.ReadBytes(compLen);
                        if (enc == 1)
                        {
                            using var ms = new MemoryStream(raw);
                            using var z = new ZLibStream(ms, CompressionMode.Decompress);
                            using var outMs = new MemoryStream();
                            z.CopyTo(outMs);
                            raw = outMs.ToArray();
                        }
                        if (tc == 'd')
                        {
                            var arr = new double[elemCount];
                            Buffer.BlockCopy(raw, 0, arr, 0, elemCount * sizeof(double));
                            props.Add(arr);
                        }
                        else if (tc == 'i')
                        {
                            var arr = new int[elemCount];
                            Buffer.BlockCopy(raw, 0, arr, 0, elemCount * sizeof(int));
                            props.Add(arr);
                        }
                        else
                        {
                            props.Add(raw);
                        }
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Unknown FBX property type '{tc}' in node '{name}'.");
                }
            }

            if (depth == 0 && name == "Takes")
            {
                info.HasTakesNode = true;
            }

            string? childContext = contextObjType;
            if (parentName == "Definitions" && name == "ObjectType" && props.Count > 0 && props[0] is string otName)
            {
                childContext = "Def:" + otName;
            }
            else if (contextObjType != null && contextObjType.StartsWith("Def:", StringComparison.Ordinal) && name == "Count" && props.Count > 0 && props[0] is int otCount)
            {
                info.DefinitionCounts[contextObjType.Substring(4)] = otCount;
            }

            if (parentName == "Objects")
            {
                if (props.Count >= 2 && props[1] is string objName)
                {
                    info.ObjectNames.Add(objName);
                    if (!objName.Contains("\0\u0001", StringComparison.Ordinal) && objName.Contains("::", StringComparison.Ordinal))
                    {
                        info.ObjectsWithDoubleColonCount++;
                    }
                }
                if (name == "Geometry" && props.Count >= 3 && props[2] as string == "Shape")
                {
                    childContext = "Shape";
                }
                else if (name == "Deformer" && props.Count >= 3 && props[2] as string == "Cluster")
                {
                    childContext = "Cluster";
                }
            }

            if (contextObjType == "Shape" && name == "Vertices" && props.Count > 0 && props[0] is double[] shapeV)
            {
                info.ShapeVertices.Add(shapeV);
            }
            if (contextObjType == "Cluster")
            {
                if (name == "Mode" && props.Count > 0 && props[0] is string mode)
                    info.ClusterModes.Add(mode);
                else if (name == "Indexes" && props.Count > 0 && props[0] is int[] cIdx)
                    info.ClusterIndices.Add(cIdx);
            }

            while ((ulong)br.BaseStream.Position < endOffset)
            {
                if (!ReadBinaryFbxNode(br, info, use64Bit, name, depth + 1, childContext))
                {
                    break;
                }
            }

            Assert.Equal(endOffset, (ulong)br.BaseStream.Position);
            return true;
        }

        private static Dictionary<string, (string Guid, byte[] AssetBytes, byte[] MetaBytes)> ReadUnityPackageTarEntries(string packagePath)
        {
            var rawEntries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            using (var gzip = new GZipStream(File.OpenRead(packagePath), CompressionMode.Decompress))
            using (var tar = new System.Formats.Tar.TarReader(gzip))
            {
                while (tar.GetNextEntry() is { } entry)
                {
                    if (entry.DataStream == null)
                    {
                        continue;
                    }
                    using var ms = new MemoryStream();
                    entry.DataStream.CopyTo(ms);
                    var normalizedName = entry.Name.Replace('\\', '/').TrimStart('.', '/');
                    rawEntries[normalizedName] = ms.ToArray();
                }
            }

            var result = new Dictionary<string, (string Guid, byte[] AssetBytes, byte[] MetaBytes)>(StringComparer.Ordinal);
            foreach (var guid in rawEntries.Keys.Select(k => k.Split('/')[0]).Distinct(StringComparer.Ordinal))
            {
                Assert.True(rawEntries.TryGetValue(guid + "/pathname", out var pathnameBytes), $"Missing pathname for GUID '{guid}'.");
                Assert.True(rawEntries.TryGetValue(guid + "/asset.meta", out var metaBytes), $"Missing asset.meta for GUID '{guid}'.");
                var assetPath = Encoding.UTF8.GetString(pathnameBytes!).Split('\n')[0].Trim();
                if (rawEntries.TryGetValue(guid + "/asset", out var assetBytes))
                {
                    result[assetPath] = (guid, assetBytes, metaBytes!);
                }
            }

            return result;
        }

        private static void ValidateOggVorbisStream(
            byte[] oggBytes,
            int expectedChannels,
            int expectedSampleRate,
            long minGranuleSamples,
            string context)
        {
            Assert.True(oggBytes.Length > 64, $"{context}: Ogg stream too short ({oggBytes.Length} bytes).");
            int pos = 0;
            int pageCount = 0;
            bool sawBos = false;
            bool sawEos = false;
            bool sawIdent = false;
            bool sawComment = false;
            bool sawSetup = false;
            long maxGranule = 0;

            while (pos < oggBytes.Length)
            {
                Assert.True(pos + 27 <= oggBytes.Length, $"{context}: truncated Ogg page header at {pos}.");
                Assert.Equal("OggS", Encoding.ASCII.GetString(oggBytes, pos, 4));
                Assert.Equal(0, oggBytes[pos + 4]); // Ogg version 0
                byte headerType = oggBytes[pos + 5];
                long granule = BinaryPrimitives.ReadInt64LittleEndian(oggBytes.AsSpan(pos + 6, 8));
                byte segmentCount = oggBytes[pos + 26];
                Assert.True(pos + 27 + segmentCount <= oggBytes.Length, $"{context}: truncated Ogg segment table at page {pageCount}.");

                int bodyLen = 0;
                for (int s = 0; s < segmentCount; s++)
                {
                    bodyLen += oggBytes[pos + 27 + s];
                }
                int bodyStart = pos + 27 + segmentCount;
                Assert.True(bodyStart + bodyLen <= oggBytes.Length, $"{context}: truncated Ogg page payload at page {pageCount}.");

                if (pageCount == 0)
                {
                    Assert.True((headerType & 0x02) != 0, $"{context}: first Ogg page missing BOS flag.");
                    sawBos = true;
                    Assert.True(bodyLen >= 30, $"{context}: Vorbis identification packet too short.");
                    Assert.Equal(0x01, oggBytes[bodyStart]);
                    Assert.Equal("vorbis", Encoding.ASCII.GetString(oggBytes, bodyStart + 1, 6));
                    uint vorbisVersion = BinaryPrimitives.ReadUInt32LittleEndian(oggBytes.AsSpan(bodyStart + 7, 4));
                    byte channels = oggBytes[bodyStart + 11];
                    uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(oggBytes.AsSpan(bodyStart + 12, 4));
                    Assert.Equal(0u, vorbisVersion);
                    Assert.Equal((byte)expectedChannels, channels);
                    Assert.Equal((uint)expectedSampleRate, sampleRate);
                    sawIdent = true;
                }
                else
                {
                    var bodySpan = oggBytes.AsSpan(bodyStart, bodyLen);
                    if (bodySpan.IndexOf(new byte[] { 0x03, (byte)'v', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'s' }) >= 0)
                    {
                        sawComment = true;
                    }
                    if (bodySpan.IndexOf(new byte[] { 0x05, (byte)'v', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'s' }) >= 0)
                    {
                        sawSetup = true;
                    }
                }

                if ((headerType & 0x04) != 0)
                {
                    sawEos = true;
                }
                if (granule > maxGranule)
                {
                    maxGranule = granule;
                }

                pos = bodyStart + bodyLen;
                pageCount++;
            }

            Assert.True(sawBos && sawIdent, $"{context}: missing Vorbis BOS/identification header.");
            Assert.True(sawComment, $"{context}: missing Vorbis comment header.");
            Assert.True(sawSetup, $"{context}: missing Vorbis setup header.");
            Assert.True(sawEos, $"{context}: missing Ogg EOS page.");
            Assert.True(pageCount >= 3, $"{context}: expected at least 3 Ogg pages, got {pageCount}.");
            Assert.True(maxGranule >= minGranuleSamples, $"{context}: granule position {maxGranule} < expected {minGranuleSamples}.");
        }

        private static void ValidateDecodedSineWav(
            byte[] wavBytes,
            int expectedChannels,
            int expectedSampleRate,
            double expectedFreqHz,
            string context)
        {
            Assert.True(wavBytes.Length > 44, $"{context}: WAV too short ({wavBytes.Length} bytes).");
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wavBytes, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(wavBytes, 8, 4));
            Assert.Equal("fmt ", Encoding.ASCII.GetString(wavBytes, 12, 4));
            Assert.Equal((short)1, BinaryPrimitives.ReadInt16LittleEndian(wavBytes.AsSpan(20, 2))); // PCM
            Assert.Equal((short)expectedChannels, BinaryPrimitives.ReadInt16LittleEndian(wavBytes.AsSpan(22, 2)));
            Assert.Equal(expectedSampleRate, BinaryPrimitives.ReadInt32LittleEndian(wavBytes.AsSpan(24, 4)));
            Assert.Equal((short)16, BinaryPrimitives.ReadInt16LittleEndian(wavBytes.AsSpan(34, 2))); // 16-bit
            Assert.Equal("data", Encoding.ASCII.GetString(wavBytes, 36, 4));
            int dataBytes = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.AsSpan(40, 4));
            Assert.True(dataBytes >= 40000 && wavBytes.Length >= 44 + dataBytes,
                $"{context}: unexpected WAV data chunk size {dataBytes} (total {wavBytes.Length}).");

            int sampleCount = dataBytes / 2;
            int peak = 0;
            double sumSq = 0;
            int zeroCrossings = 0;
            short prev = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(wavBytes.AsSpan(44 + i * 2, 2));
                int abs = Math.Abs((int)sample);
                if (abs > peak) peak = abs;
                sumSq += (double)sample * sample;
                if (i > 0 && ((prev < 0 && sample >= 0) || (prev >= 0 && sample < 0)))
                {
                    zeroCrossings++;
                }
                prev = sample;
            }

            double rms = Math.Sqrt(sumSq / sampleCount);
            double durationSec = sampleCount / (double)(expectedSampleRate * expectedChannels);
            double estFreqHz = zeroCrossings / (2.0 * durationSec);
            Assert.True(peak >= 5000, $"{context}: decoded ADPCM WAV appears silent (peak={peak}).");
            Assert.InRange(rms, 4000.0, 12000.0);
            Assert.InRange(estFreqHz, expectedFreqHz * 0.85, expectedFreqHz * 1.15);
        }

        private sealed class TempDirectory : IDisposable
        {
            public TempDirectory()
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AssetStudio_Corpus_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path);
            }

            public string Path { get; }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }
}

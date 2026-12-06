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
using K4os.Compression.LZ4;
using SkiaSharp;
using Xunit;
using ZstdSharp;

namespace AssetStudio.Tests
{
    public sealed class MultiGenerationUnityCorpusTests
    {
        private const int CustomZstdCompressionId = 5;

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
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", null, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", null, "2021.3.45f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", null, "2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", null, "6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null, "6000.3.18f1", SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/fixture/Android/lz4/fixture", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.Android)]
        [InlineData("6000.5/player-mono/sharedassets0.assets", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/StandaloneWindows64/sprites", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64)]
        [InlineData("6000.5/Android/sprites", null, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.Android)]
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
                ClassIDType.TextAsset,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.AnimatorController,
                ClassIDType.Sprite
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
        }

        [Theory]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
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
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", null, false, true)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", null, false, true)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null, false, true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null, false, true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", null, false, true)]
        [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, false, false)]
        [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", false, true)]
        [InlineData("6000.5/fixture/Android/lz4/fixture", null, true, true)]
        public void RealUnity6000_3And6000_5Fixtures_ExportContentVerification(
            string fixtureRelativePath,
            string? typeTreeArchiveRelativePath,
            bool isAndroidBundle,
            bool expectMonoBehaviourJson)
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
                    Assert.Contains("int side = 11", fixtureDataDump!, StringComparison.Ordinal);

                    var fixtureBehaviour = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name != "fixture_data");
                    var behaviourDump = fixtureBehaviour.Dump();
                    Assert.NotNull(behaviourDump);
                    Assert.Contains("string label = \"main\"", behaviourDump!, StringComparison.Ordinal);
                    Assert.Contains("int side = 3", behaviourDump!, StringComparison.Ordinal);
                    Assert.Contains("string label = \"small\"", behaviourDump!, StringComparison.Ordinal);
                }
            }
        }

        [Theory]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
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
            Assert.True(File.Exists(Path.Combine(temp.Path, "AudioClip", "sine_vorbis.ogg")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_rgba32.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_dxt1.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_dxt5.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_bc7.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_mips.png")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Texture2D", "tex_npot.png")));
            Assert.Equal(3, Directory.GetFiles(Path.Combine(temp.Path, "Texture2DArray"), "*.png").Length);
            Assert.Equal(6, Directory.GetFiles(Path.Combine(temp.Path, "Cubemap"), "*.png").Length);
            Assert.True(File.Exists(Path.Combine(temp.Path, "Mesh", "fixture_grid.obj")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "Mesh", "fixture_skinned.obj")));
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
            using var compressor = new Compressor(3);
            var dst = new byte[Compressor.GetCompressBound(data.Length)];
            int written = compressor.Wrap(data, 0, data.Length, dst, 0, dst.Length);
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

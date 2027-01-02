using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public class UnityFixtureCorpusTests
    {
        [Fact]
        public void UnitySeven_ReadsPaddedBlocksAndSharedTypeTrees()
        {
            using var manager = new AssetsManager { LazyLoading = true, ReportInputFailures = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
            var file = Assert.Single(manager.assetsFileList);
            Assert.Equal(SerializedFileFormatVersion.SharedTypeTrees, file.header.m_Version);
            Assert.Equal(42, file.m_Objects.Count);
            var handle = Assert.Single(manager.ProjectIndex.GetHandles(), h => h.Name == "fixture_data");
            var script = Assert.IsType<MonoBehaviour>(manager.ResolveHandle(handle));
            Assert.Contains("int side = 11", script.Dump());
            var fields = script.ToType()!;
            Assert.Equal("fixture data", fields["title"]);
            var registry = Assert.IsType<System.Collections.Specialized.OrderedDictionary>(fields["references"]);
            Assert.Equal(3, registry["version"]);
            var notes = Assert.Single(manager.ProjectIndex.GetHandles(), h => h.Name == "notes");
            var text = Assert.IsType<TextAsset>(manager.ResolveHandle(notes));
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")), text.m_Script);
        }

        [Fact]
        public void UnitySeven_PreparesBuiltInShaderPassesForTheInterface()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
            var shaders = manager.ProjectIndex.GetHandles().Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h))).ToArray();
            Assert.Equal(2, shaders.Length);
            foreach (var shader in shaders)
            {
                var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                    manager.ResolveHandle, default);
                var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
                Assert.NotEmpty(draws);
                foreach (var draw in draws)
                {
                    Assert.True(draw.Pass.Vertex.Bytecode.AsSpan().StartsWith("DXBC"u8));
                    Assert.True(draw.Pass.Fragment.Bytecode.AsSpan().StartsWith("DXBC"u8));
                    Assert.NotEmpty(draw.Pass.Vertex.Buffers);
                }
            }
        }

        [Fact]
        public void UnitySeven_FontMaterialUsesGlyphsFromItsEmbeddedFont()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
            var handles = manager.ProjectIndex.GetHandles().ToArray();
            var atlas = Assert.IsType<Texture2D>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Texture")));
            var material = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Material")));
            var other = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "fixture_mat")));
            Assert.Throws<InvalidDataException>(() => DynamicFontMaterialPreview.FindOwner(other, atlas, manager.ResolveHandle, default));
            var owner = DynamicFontMaterialPreview.FindOwner(material, atlas, manager.ResolveHandle, default);
            Assert.Equal("fixture_font", owner.m_Name);
            var sample = DynamicFontMaterialPreview.CreateSample(owner);
            Assert.Equal(sample.Width * sample.Height, sample.Pixels.Length);
            Assert.Contains((byte)0, sample.Pixels);
            Assert.Contains((byte)255, sample.Pixels);
            Assert.Equal((0, 0, 0), (atlas.m_Width, atlas.m_Height, atlas.image_data.Size));
        }

        [Fact]
        public void UnitySeven_InterfaceResolvesPreviewsAndExportsTypedAssets()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
            var items = manager.ProjectIndex.GetHandles().Select(handle => new AssetItem(handle)).ToArray();
            Assert.Equal(42, items.Length);
            foreach (var item in items)
            {
                Assert.NotNull(item.Asset);
                Assert.False(string.IsNullOrEmpty(item.Asset.Dump()), item.TypeString);
            }
            var clip = Assert.IsType<AnimationClip>(Assert.Single(items, i => i.Type == ClassIDType.AnimationClip).Asset);
            Assert.Equal(60f, clip.m_SampleRate);
            Assert.Equal(1f, clip.m_MuscleClip!.m_StopTime);
            Assert.Equal(6u, clip.m_MuscleClip.m_Clip.m_StreamedClip.curveCount);
            var skinned = Assert.IsType<SkinnedMeshRenderer>(Assert.Single(items, i => i.Type == ClassIDType.SkinnedMeshRenderer).Asset);
            Assert.True(skinned.m_Mesh.TryGet(out var skin));
            Assert.Equal(2, skin.m_BindPose!.Length);
            var cube = Assert.IsType<Cubemap>(Assert.Single(items, i => i.Type == ClassIDType.Cubemap).Asset);
            Assert.Equal(6, cube.Image.m_ImageCount);
            var output = Directory.CreateTempSubdirectory("AssetStudio-Unity7-UI-");
            try
            {
                var context = new ExportConversionContext(manager.assetsFileList);
                var options = new ExportOptionsState();
                var exportedMeshes = 0;
                foreach (var item in items.Where(i => i.Type is ClassIDType.Shader or ClassIDType.AnimationClip or
                             ClassIDType.Mesh or ClassIDType.TextAsset or ClassIDType.AudioClip or ClassIDType.Font or ClassIDType.Texture2D or ClassIDType.Texture2DArray or ClassIDType.Cubemap))
                {
                    if (item.Type == ClassIDType.Shader && !OperatingSystem.IsWindows())
                    {
                        Assert.Throws<PlatformNotSupportedException>(() =>
                            AssetExportService.ExportStandardConvertedAsset(item, output.FullName, context, options));
                        continue;
                    }
                    if (item.Name == "Font Texture")
                    {
                        var atlas = Assert.IsType<Texture2D>(item.Asset);
                        Assert.Equal((0, 0), (atlas.m_Width, atlas.m_Height));
                        Assert.False(AssetExportService.ExportStandardConvertedAsset(item, output.FullName, context, options));
                        continue;
                    }
                    if (item.Type == ClassIDType.Mesh)
                    {
                        if (AssetExportService.ExportStandardConvertedAsset(item, output.FullName, context, options))
                        {
                            exportedMeshes++;
                        }
                        continue;
                    }
                    Assert.True(AssetExportService.ExportStandardConvertedAsset(item, output.FullName, context, options), item.Name);
                }
                if (OperatingSystem.IsWindows())
                {
                    foreach (var shaderName in new[] { "Fixture_Unlit.shader", "Standard.shader" })
                    {
                        var assembly = File.ReadAllText(Path.Combine(output.FullName, shaderName));
                        Assert.Contains("vs_4_0", assembly);
                        Assert.Contains("ps_4_0", assembly);
                        Assert.Contains("sample", assembly);
                        Assert.DoesNotContain("disassembly not supported", assembly);
                    }
                }
                Assert.Equal(1, exportedMeshes);
                Assert.Equal("FixtureRoot.glb", Assert.Single(output.GetFiles("*.glb")).Name);
                Assert.Equal("FixtureRoot.glb.meta", Assert.Single(output.GetFiles("*.glb.meta")).Name);
                Assert.Empty(output.GetFiles("*.obj"));
                Assert.Equal(15, output.GetFiles("*.png").Length);
                Assert.Equal(4, output.GetFiles("*.wav").Length);
                var anim = File.ReadAllText(Assert.Single(output.GetFiles("*.anim")).FullName);
                Assert.Contains("m_SampleRate: 60", anim);
                Assert.Contains("m_StopTime: 1", anim);
                Assert.Contains("value: {x: 2.5, y: 2, z: 0}", anim);
                Assert.Contains("value: {x: 0, y: 0, z: 90}", anim);
                Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")),
                    File.ReadAllBytes(Assert.Single(output.GetFiles("notes.txt")).FullName));

                var cliOutput = Path.Combine(output.FullName, "cli");
                using var errors = new StringWriter();
                var types = "AnimationClip,Mesh,TextAsset,AudioClip,Font,Texture2D,Texture2DArray,Cubemap";
                if (OperatingSystem.IsWindows()) types += ",Shader";
                int exit = CLI.CliRunner.Run(["export", manager.assetsFileList.Single().originalPath,
                    "--type", types,
                    "--output", cliOutput, "--no-local-profiles", "--no-decompression-cache", "--format", "json"],
                    TextWriter.Null, errors);
                Assert.True(exit == 0, errors.ToString());
                foreach (var extension in new[] { "*.glb", "*.glb.meta", "*.shader", "*.anim", "*.png", "*.txt", "*.bytes", "*.ttf", "*.wav", "*.ogg" })
                {
                    static string Hash(FileInfo file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.FullName)));
                    Assert.Equal(output.GetFiles(extension).Select(Hash).Order(),
                        new DirectoryInfo(cliOutput).GetFiles(extension, SearchOption.AllDirectories).Select(Hash).Order());
                }
            }
            finally
            {
                output.Delete(recursive: true);
            }
        }

        [Fact]
        public void Manifest_ListsEveryCorpusFile_WithMatchingSizeAndSha256()
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(UnityFixtureCorpus.File("manifest.json")));
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                var relativePath = entry.GetProperty("path").GetString()!;
                var bytes = File.ReadAllBytes(UnityFixtureCorpus.File(relativePath));
                Assert.Equal(entry.GetProperty("size").GetInt64(), bytes.LongLength);
                Assert.Equal(entry.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
                Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("unity").GetString()), relativePath);
                Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("build").GetString()), relativePath);
                Assert.True(listed.Add(relativePath), $"Listed twice: {relativePath}");
            }

            var unlisted = Directory.EnumerateFiles(UnityFixtureCorpus.Root, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(UnityFixtureCorpus.Root, p).Replace('\\', '/'))
                .Where(p => p is not ("manifest.json" or "FONT-OFL.txt") && !listed.Contains(p))
                .ToList();
            Assert.Empty(unlisted);
            Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", File.ReadAllText(UnityFixtureCorpus.File("FONT-OFL.txt")), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", null)]
        [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null)]
        [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin")]
        [InlineData("6000.5/fixture/Android/lz4/fixture", null)]
        [InlineData("6000.5/fixture/WebGL/lz4/fixture", null)]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("2022.3/fixture/Android/lz4/fixture", null)]
        [InlineData("2022.3/fixture/iOS/lz4/fixture", null)]
        [InlineData("2022.3/fixture/StandaloneLinux64/lz4/fixture", null)]
        [InlineData("2022.3/fixture/StandaloneOSX/lz4/fixture", null)]
        [InlineData("2022.3/fixture/WebGL/lz4/fixture", null)]
        [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", null)]
        [InlineData("5.6/fixture/StandaloneWindows64/lzma/fixture", null)]
        [InlineData("5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", null)]
        public void EmbeddedFont_IsTheFreelyLicensedFiraCode(string bundle, string? typeTreeArchive)
        {
            var files = typeTreeArchive == null
                ? new[] { UnityFixtureCorpus.File(bundle) }
                : new[] { UnityFixtureCorpus.File(bundle), UnityFixtureCorpus.File(typeTreeArchive) };
            using var manager = new AssetsManager();
            manager.LoadFiles(files);

            var font = Assert.Single(manager.assetsFileList.SelectMany(f => f.Objects).OfType<Font>());
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont), font.m_FontData);
        }
    }
}

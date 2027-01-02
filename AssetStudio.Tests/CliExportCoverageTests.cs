using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public class CliExportCoverageTests
    {
        [Fact]
        public void Export_TypeAll_ExportsSyntheticTextAssets()
        {
            using var temp = new TempDir();
            var input = Path.Combine(temp.Path, "level0");
            File.WriteAllBytes(input, SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (1, "readme", "hello"), (2, "config", "a=1") }, out _));
            var output = Path.Combine(temp.Path, "out");

            var (exit, stdout, stderr) = Run("export", input, "--output", output, "--type", "all");

            Assert.True(exit == CliRunner.ExitSuccess, stderr);
            Assert.Contains("Export complete: 2 exported, 0 skipped.", stdout, StringComparison.Ordinal);
            Assert.Equal("hello", File.ReadAllText(Path.Combine(output, "TextAsset", "readme.txt")));
            Assert.Equal("a=1", File.ReadAllText(Path.Combine(output, "TextAsset", "config.txt")));
        }

        [Fact]
        public void Export_UnknownType_ListsEverySupportedType()
        {
            var (exit, _, stderr) = Run("export", Path.GetTempPath(), "--output", Path.GetTempPath(), "--type", "Banana");

            Assert.Equal(CliRunner.ExitInvalidArguments, exit);
            foreach (var type in new[] { "Sprite", "AudioClip", "Font", "Shader", "MonoBehaviour", "VideoClip", "AnimationClip", "Animator", "all" })
            {
                Assert.Contains(type, stderr, StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData("Sprite")]
        [InlineData("audioclip")]
        [InlineData("ANIMATOR")]
        [InlineData("MATERIAL")]
        [InlineData("avatar")]
        [InlineData("animatorcontroller")]
        [InlineData("animatoroverridecontroller")]
        [InlineData("monoscript")]
        public void Export_AdditionalTypes_AreAcceptedCaseInsensitively(string type)
        {
            using var temp = new TempDir();
            var input = Path.Combine(temp.Path, "level0");
            File.WriteAllBytes(input, SyntheticSerializedFile.BuildTextAssets(new (long, string, string)[] { (1, "readme", "hello") }, out _));

            var (exit, stdout, stderr) = Run("export", input, "--output", Path.Combine(temp.Path, "out"), "--type", type, "--dry-run");

            Assert.True(exit == CliRunner.ExitSuccess, stderr);
            Assert.Contains("Dry-run complete: 0 planned", stdout, StringComparison.Ordinal);
        }

        [Fact]
        public void Export_InvalidModelFormat_IsRejected()
        {
            var (exit, _, stderr) = Run("export", Path.GetTempPath(), "--output", Path.GetTempPath(), "--model-format", "blend");

            Assert.Equal(CliRunner.ExitInvalidArguments, exit);
            Assert.Contains("Supported: glb, gltf, fbx", stderr, StringComparison.Ordinal);
        }

        [Fact]
        public void Help_DescribesExportTypesModelFormatAndAssemblies()
        {
            var (exit, stdout, _) = Run("--help");

            Assert.Equal(CliRunner.ExitSuccess, exit);
            Assert.Contains("--model-format glb|gltf|fbx", stdout, StringComparison.Ordinal);
            Assert.Contains("--audio-mode wav|preserve", stdout, StringComparison.Ordinal);
            Assert.Contains("--assemblies <Managed folder>", stdout, StringComparison.Ordinal);
            foreach (string type in new[] { "Material", "Avatar", "AnimatorController", "AnimatorOverrideController", "MonoScript" })
            {
                Assert.Contains(type, stdout, StringComparison.Ordinal);
            }
            Assert.Contains("--file <serialized file name> --path-id <id>", stdout, StringComparison.Ordinal);
        }

        [Fact]
        public void Export_FileAndPathId_SelectsOnlyTheMatchingAsset()
        {
            using var temp = new TempDir();
            var input = Directory.CreateDirectory(Path.Combine(temp.Path, "input")).FullName;
            foreach (string name in new[] { "level0", "level1" })
                File.WriteAllBytes(Path.Combine(input, name), SyntheticSerializedFile.BuildTextAssets(
                    new[] { (-7L, "ReadMe", name), (8L, "other", "other") }, out _));
            string output = Path.Combine(temp.Path, "out");
            var (exit, _, stderr) = Run("export", input, "--output", output, "--file", "LEVEL1", "--path-id", "-7", "--filter", "eadM");
            Assert.True(exit == CliRunner.ExitSuccess, stderr);
            Assert.Equal("level1", File.ReadAllText(Assert.Single(Directory.GetFiles(output, "*", SearchOption.AllDirectories))));

            Assert.Equal(CliRunner.ExitRuntimeError, Run("export", input, "--output", output, "--file", "level", "--path-id", "-7").Exit);
            Assert.Equal(CliRunner.ExitRuntimeError, Run("export", input, "--output", output, "--filter", "missing").Exit);
            Assert.Equal(CliRunner.ExitInvalidArguments, Run("export", input, "--output", output, "--path-id", "-7").Exit);
            Assert.Equal(CliRunner.ExitInvalidArguments, Run("export", input, "--output", output, "--file", "level1").Exit);
        }

        [Fact]
        public void Export_FilterSelectsMaterialWithoutTypeAndSupportsDryRun()
        {
            var bundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            using var temp = new TempDir();
            var (planned, stdout, stderr) = Run("export", bundle, "--output", temp.Path, "--filter", "FIXTURE_MAT", "--dry-run");
            Assert.True(planned == CliRunner.ExitSuccess, stderr);
            Assert.Contains("fixture_mat.mat", stdout, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(temp.Path));

            var result = Run("export", bundle, "--output", temp.Path, "--filter", "FIXTURE_MAT");
            Assert.True(result.Exit == CliRunner.ExitSuccess, result.Stderr);
            var material = Assert.Single(Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories));
            Assert.Contains("Material:", File.ReadAllText(material), StringComparison.Ordinal);
        }

        [Fact]
        public void Export_AllWritesAvatarAndOverrideControllerThroughSharedConverters()
        {
            using var temp = new TempDir();
            var input = Path.Combine(temp.Path, "rig.assets");
            var output = Path.Combine(temp.Path, "export");
            using var avatar = new MemoryStream();
            using var writer = new BinaryWriter(avatar);
            writer.Write(4);
            writer.Write("Hero"u8);
            // Unity 2018.4 AvatarConstant with empty skeletons, poses and bone arrays.
            const int avatarSize = 204;
            writer.Write(avatarSize);
            writer.Write(new byte[avatarSize]);
            writer.Write(0); // bone path table

            using var controller = new MemoryStream();
            using var controllerWriter = new BinaryWriter(controller);
            controllerWriter.Write(4);
            controllerWriter.Write("Idle"u8);
            controllerWriter.Write(0);  // base controller file ID
            controllerWriter.Write(0L); // base controller PathID
            controllerWriter.Write(0);  // clip overrides

            File.WriteAllBytes(input, FormatsAndCliTests.BuildSerializedFileWithObjects("2018.4.36f1", new[]
            {
                (1L, (int)ClassIDType.Avatar, avatar.ToArray(), false),
                (2L, (int)ClassIDType.AnimatorOverrideController, controller.ToArray(), false)
            }));
            var result = Run("export", input, "--output", output, "--type", "all");
            Assert.True(result.Exit == CliRunner.ExitSuccess, result.Stderr);
            Assert.Contains("m_AvatarSkeleton:", File.ReadAllText(Path.Combine(output, "Avatar", "Hero.asset")), StringComparison.Ordinal);
            Assert.Contains("AnimatorOverrideController:", File.ReadAllText(Path.Combine(output, "AnimatorOverrideController", "Idle.overrideController")), StringComparison.Ordinal);
        }

        [Fact]
        public void Export_RealUnity6000_5Bundle_DefaultTypes_MatchTheSourceFiles()
        {
            var bundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var truth = Path.GetDirectoryName(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt"))!;

            using var temp = new TempDir();
            var (exit, stdout, stderr) = Run("export", bundle, "--output", temp.Path);

            Assert.True(exit == CliRunner.ExitSuccess, stderr);
            Assert.DoesNotContain("failed", stdout, StringComparison.Ordinal);
            Assert.Equal(File.ReadAllBytes(Path.Combine(truth, "sine_mono.wav")), File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "sine_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(truth, "sine_stereo.wav")), File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "stereo_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(truth, "notes.txt")), File.ReadAllBytes(Path.Combine(temp.Path, "TextAsset", "notes.txt")));
            var vorbisWav = File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "sine_vorbis.wav"));
            Assert.Equal("RIFF"u8.ToArray(), vorbisWav.Take(4).ToArray());
            Assert.Equal("WAVE"u8.ToArray(), vorbisWav.Skip(8).Take(4).ToArray());
            Assert.Contains("TextureImporter:", File.ReadAllText(Path.Combine(temp.Path, "Texture2D", "tex_rgba32.png.meta")), StringComparison.Ordinal);
            Assert.Contains("Class: FixtureBehaviour", File.ReadAllText(Path.Combine(temp.Path, "MonoScript", "FixtureBehaviour.txt")), StringComparison.Ordinal);
            Assert.Contains("\"intValue\": 42", File.ReadAllText(Path.Combine(temp.Path, "MonoBehaviour", "FixtureBehaviour.json")), StringComparison.Ordinal);
            Assert.True(new FileInfo(Path.Combine(temp.Path, "Font", "fixture_font.ttf")).Length > 0);
            Assert.True(File.Exists(Path.Combine(temp.Path, "Shader", "Fixture_Unlit.shader")));
            Assert.Contains("Material:", File.ReadAllText(Path.Combine(temp.Path, "Material", "fixture_mat.mat")), StringComparison.Ordinal);
            Assert.Contains("AnimatorController:", File.ReadAllText(Path.Combine(temp.Path, "AnimatorController", "fixture_ctrl.controller")), StringComparison.Ordinal);
            var fixtureGlbBytes = File.ReadAllBytes(Path.Combine(temp.Path, "Animator", "FixtureRoot.glb"));
            Assert.Equal("glTF"u8.ToArray(), fixtureGlbBytes.Take(4).ToArray());
            var fixtureGlbJson = ReadGlbJsonChunk(fixtureGlbBytes);
            Assert.Contains("\"meshes\"", fixtureGlbJson, StringComparison.Ordinal);
            Assert.Contains("\"child\"", fixtureGlbJson, StringComparison.Ordinal);
            Assert.Contains("path: child", File.ReadAllText(Path.Combine(temp.Path, "AnimationClip", "fixture_move.anim")), StringComparison.Ordinal);
            Assert.Contains("\"title\": \"fixture data\"", File.ReadAllText(Path.Combine(temp.Path, "MonoBehaviour", "fixture_data.json")), StringComparison.Ordinal);
        }

        [Fact]
        public void Export_PreserveAudio_PlansAndWritesTheVorbisStream()
        {
            var bundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            using var temp = new TempDir();
            string output = Path.Combine(temp.Path, "export");
            string[] args = ["export", bundle, "--output", output, "--type", "AudioClip", "--filter", "sine_vorbis", "--audio-mode", "preserve"];

            var planned = Run([.. args, "--dry-run"]);
            Assert.True(planned.Exit == CliRunner.ExitSuccess, planned.Stderr);
            Assert.Contains("sine_vorbis.ogg", planned.Stdout, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));

            var exported = Run(args);
            Assert.True(exported.Exit == CliRunner.ExitSuccess, exported.Stderr);
            string path = Assert.Single(Directory.GetFiles(output, "*", SearchOption.AllDirectories));
            Assert.EndsWith("sine_vorbis.ogg", path, StringComparison.Ordinal);
            Assert.Equal("OggS"u8.ToArray(), File.ReadAllBytes(path).Take(4).ToArray());
        }

        [Fact]
        public void Export_Sprite_IncludesImporterMetadataAndCountsOneImage()
        {
            var bundle = UnityFixtureCorpus.File("6000.5/StandaloneWindows64/sprites");
            using var temp = new TempDir();
            var result = Run("export", bundle, "--output", temp.Path, "--type", "Sprite", "--filter", "bar_l");

            Assert.True(result.Exit == CliRunner.ExitSuccess, result.Stderr);
            Assert.Contains("Export complete: 1 exported, 0 skipped.", result.Stdout, StringComparison.Ordinal);
            string path = Path.Combine(temp.Path, "Sprite", "bar_l.png");
            Assert.True(File.Exists(path));
            Assert.Contains("spritePixelsToUnits:", File.ReadAllText(path + ".meta"), StringComparison.Ordinal);
        }

        [Fact]
        public void ModelConverter_InLazyMode_HydratesAnimatorAndGameObjectHierarchies()
        {
            var bundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

            // 1. Animator-only lazy resolution (matches CLI `export --type Animator` and GUI lazy export)
            var animatorManager = new AssetsManager { LazyLoading = true };
            animatorManager.LoadFiles(bundle);
            var animatorHandle = Assert.Single(animatorManager.ProjectIndex.GetHandles(), h => h.Type == ClassIDType.Animator);
            var animator = Assert.IsType<Animator>(animatorManager.ResolveHandle(animatorHandle));

            var animatorConverter = new ModelConverter(animator, ImageFormat.Png);
            Assert.NotEmpty(animatorConverter.MeshList);
            Assert.True(animatorConverter.RootFrame.Count > 0, "Expected hydrated child frames under lazy Animator root.");

            using var temp = new TempDir();
            var glbPath = Path.Combine(temp.Path, "lazy_animator.glb");
            ModelExporter.ExportGltfWithStats(glbPath, animatorConverter, binary: true, skins: true, animation: false, blendShape: true, scaleFactor: 1f);
            var glbJson = ReadGlbJsonChunk(File.ReadAllBytes(glbPath));
            Assert.Contains("\"meshes\"", glbJson, StringComparison.Ordinal);
            Assert.Contains("\"FixtureRoot\"", glbJson, StringComparison.Ordinal);

            // 2. Single GameObject and merged GameObject-list lazy constructors
            var goManager = new AssetsManager { LazyLoading = true };
            goManager.LoadFiles(bundle);
            var rootGoHandle = Assert.Single(goManager.ProjectIndex.GetHandles(), h => h.Type == ClassIDType.GameObject && h.Name == "FixtureRoot");
            var rootGo = Assert.IsType<GameObject>(goManager.ResolveHandle(rootGoHandle));
            Assert.Null(rootGo.m_Transform); // confirm not pre-hydrated before ModelConverter runs

            var singleGoConverter = new ModelConverter(rootGo, ImageFormat.Png);
            Assert.NotEmpty(singleGoConverter.MeshList);

            var listManager = new AssetsManager { LazyLoading = true };
            listManager.LoadFiles(bundle);
            var listRootHandle = Assert.Single(listManager.ProjectIndex.GetHandles(), h => h.Type == ClassIDType.GameObject && h.Name == "FixtureRoot");
            var listRootGo = Assert.IsType<GameObject>(listManager.ResolveHandle(listRootHandle));

            var mergedConverter = new ModelConverter("Merged", new List<GameObject> { listRootGo }, ImageFormat.Png);
            Assert.NotEmpty(mergedConverter.MeshList);
        }

        [Fact]
        public void BuildBonePathHash_AndCliAnimationClipExport_SucceedUnderLruEviction()
        {
            using var temp = new TempDir();
            var inputDir = Directory.CreateDirectory(Path.Combine(temp.Path, "input")).FullName;
            var manyBonesPath = Path.Combine(inputDir, "many_bones.assets");

            // 600 GameObject + 600 Transform pairs (1,200 objects) exceeds the 500-entry AssetLruCache capacity,
            // forcing AddObject/RemoveObject mutations on SerializedFile.Objects during PPtr.TryGet resolution.
            const int nodeCount = 600;
            const int parentIndex = nodeCount - 2;
            const int childIndex = nodeCount - 1;
            var objects = new List<(long PathId, int ClassId, byte[] Data, bool IsStripped)>(nodeCount * 2);
            for (int i = 0; i < nodeCount; i++)
            {
                long goId = 1000 + i;
                long trId = 10000 + i;
                long fatherTrId = i == childIndex ? 10000 + parentIndex : 0;
                long[] childTrIds = i == parentIndex ? new[] { 10000L + childIndex } : Array.Empty<long>();

                objects.Add((goId, (int)ClassIDType.GameObject, BuildSyntheticGameObject($"Node_{i}", trId), false));
                objects.Add((trId, (int)ClassIDType.Transform, BuildSyntheticTransform(goId, fatherTrId, childTrIds), false));
            }
            File.WriteAllBytes(manyBonesPath, FormatsAndCliTests.BuildSerializedFileWithObjects("2018.4.36f1", objects.ToArray()));

            // 1. Direct BuildBonePathHash under active LazyLoading + LRU eviction (previously threw Collection was modified)
            var lazyManager = new AssetsManager { LazyLoading = true };
            lazyManager.LoadFiles(manyBonesPath);
            foreach (var trHandle in lazyManager.ProjectIndex.GetHandles().Where(h => h.Type == ClassIDType.Transform))
            {
                lazyManager.ResolveHandle(trHandle);
            }

            var boneHash = AssetExportHelper.BuildBonePathHash(lazyManager.assetsFileList);
            Assert.NotEmpty(boneHash);
            Assert.Contains($"Node_{parentIndex}/Node_{childIndex}", boneHash.Values);

            // 2. CLI AnimationClip export combining the 1,200-object file with the real Unity 6000.5 fixture bundle
            File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), Path.Combine(inputDir, "fixture.bundle"));
            var outputDir = Path.Combine(temp.Path, "out");
            var (exit, stdout, stderr) = Run("export", inputDir, "--output", outputDir, "--type", "AnimationClip");

            Assert.True(exit == CliRunner.ExitSuccess, stderr);
            Assert.DoesNotContain("Collection was modified", stderr, StringComparison.Ordinal);
            Assert.Contains("Export complete: 1 exported, 0 skipped.", stdout, StringComparison.Ordinal);
            Assert.Contains("path: child", File.ReadAllText(Path.Combine(outputDir, "AnimationClip", "fixture_move.anim")), StringComparison.Ordinal);
        }

        private static string ReadGlbJsonChunk(byte[] glbBytes)
        {
            Assert.True(glbBytes.Length >= 20, $"GLB too small ({glbBytes.Length} bytes).");
            int jsonChunkLength = BitConverter.ToInt32(glbBytes, 12);
            Assert.True(jsonChunkLength > 0 && 20 + jsonChunkLength <= glbBytes.Length);
            return Encoding.UTF8.GetString(glbBytes, 20, jsonChunkLength);
        }

        private static byte[] BuildSyntheticGameObject(string name, long transformPathId)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            writer.Write(1); // m_Component.size
            writer.Write(0); // m_FileID
            writer.Write(transformPathId);
            writer.Write(0); // m_Layer
            var nameBytes = Encoding.UTF8.GetBytes(name);
            writer.Write(nameBytes.Length);
            writer.Write(nameBytes);
            int pad = (4 - (nameBytes.Length % 4)) % 4;
            for (int i = 0; i < pad; i++) writer.Write((byte)0);
            writer.Write((ushort)0); // m_Tag
            writer.Write((byte)1);   // m_IsActive
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticTransform(long gameObjectPathId, long fatherTransformPathId, long[] childTransformPathIds)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            writer.Write(0); // m_GameObject.m_FileID
            writer.Write(gameObjectPathId);
            writer.Write(0f); writer.Write(0f); writer.Write(0f); writer.Write(1f); // m_LocalRotation
            writer.Write(0f); writer.Write(0f); writer.Write(0f);                   // m_LocalPosition
            writer.Write(1f); writer.Write(1f); writer.Write(1f);                   // m_LocalScale
            writer.Write(childTransformPathIds.Length);
            foreach (var childId in childTransformPathIds)
            {
                writer.Write(0);
                writer.Write(childId);
            }
            writer.Write(0); // m_Father.m_FileID
            writer.Write(fatherTransformPathId);
            return ms.ToArray();
        }

        private static (int Exit, string Stdout, string Stderr) Run(params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CliRunner.Run(args, stdout, stderr);
            return (exit, stdout.ToString(), stderr.ToString());
        }

        private sealed class TempDir : IDisposable
        {
            public TempDir()
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AssetStudio_CliExport_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path);
            }

            public string Path { get; }

            public void Dispose()
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}

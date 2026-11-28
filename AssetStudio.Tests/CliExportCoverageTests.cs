using System;
using System.IO;
using System.Linq;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests
{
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
            Assert.Contains("--assemblies <Managed folder>", stdout, StringComparison.Ordinal);
            Assert.Contains("Material, Avatar, AnimatorController, AnimatorOverrideController, all", stdout, StringComparison.Ordinal);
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
        public void Export_RealUnity6000_5Bundle_AllTypes_MatchTheSourceFiles()
        {
            var bundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var truth = Path.GetDirectoryName(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt"))!;

            using var temp = new TempDir();
            var (exit, stdout, stderr) = Run("export", bundle, "--output", temp.Path, "--type", "all");

            Assert.True(exit == CliRunner.ExitSuccess, stderr);
            Assert.DoesNotContain("failed", stdout, StringComparison.Ordinal);
            Assert.Equal(File.ReadAllBytes(Path.Combine(truth, "sine_mono.wav")), File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "sine_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(truth, "sine_stereo.wav")), File.ReadAllBytes(Path.Combine(temp.Path, "AudioClip", "stereo_pcm.wav")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(truth, "notes.txt")), File.ReadAllBytes(Path.Combine(temp.Path, "TextAsset", "notes.txt")));
            Assert.True(File.Exists(Path.Combine(temp.Path, "AudioClip", "sine_vorbis.ogg")));
            Assert.True(new FileInfo(Path.Combine(temp.Path, "Font", "fixture_font.ttf")).Length > 0);
            Assert.True(File.Exists(Path.Combine(temp.Path, "Shader", "Fixture_Unlit.shader")));
            Assert.Contains("Material:", File.ReadAllText(Path.Combine(temp.Path, "Material", "fixture_mat.mat")), StringComparison.Ordinal);
            Assert.Contains("AnimatorController:", File.ReadAllText(Path.Combine(temp.Path, "AnimatorController", "fixture_ctrl.controller")), StringComparison.Ordinal);
            Assert.Equal("glTF"u8.ToArray(), File.ReadAllBytes(Path.Combine(temp.Path, "Animator", "FixtureRoot.glb")).Take(4).ToArray());
            Assert.Contains("path: child", File.ReadAllText(Path.Combine(temp.Path, "AnimationClip", "fixture_move.anim")), StringComparison.Ordinal);
            Assert.Contains("\"title\": \"fixture data\"", File.ReadAllText(Path.Combine(temp.Path, "MonoBehaviour", "fixture_data.json")), StringComparison.Ordinal);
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

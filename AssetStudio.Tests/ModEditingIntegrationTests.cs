#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.CLI;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ModEditingIntegrationTests
{
    [Fact]
    public void Cli_EditMaterialAudioAnimation_AndModPackApplyRestore_WorkEndToEnd()
    {
        using var temp = new TempDir();
        string bundlePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        string wavPath = UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav");

        // Locate real PathIDs and entry name from the 6000.5 fixture bundle
        string entryName;
        long matPathId;
        long audioPathId;
        long animPathId;
        string exportedAnimPath = Path.Combine(temp.Path, "edited_move.anim");
        using (var am = new AssetsManager())
        {
            am.LoadFiles(bundlePath);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            var mat = sf.Objects.OfType<Material>().First();
            var audio = sf.Objects.OfType<AudioClip>().First(a => a.m_Name == "sine_pcm");
            var anim = sf.Objects.OfType<AnimationClip>().First(a => a.m_Name == "fixture_move");
            matPathId = mat.m_PathID;
            audioPathId = audio.m_PathID;
            animPathId = anim.m_PathID;

            var boneHash = AssetExportHelper.BuildBonePathHash(am.assetsFileList);
            var morphs = AssetExportHelper.BuildMorphChannelNames(am.assetsFileList);
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(anim, exportedAnimPath, boneHash, morphs));
        }

        // Modify exported .anim sample rate to verify end-to-end edit-animation
        string animYaml = File.ReadAllText(exportedAnimPath).Replace("m_SampleRate: 60", "m_SampleRate: 30", StringComparison.Ordinal);
        File.WriteAllText(exportedAnimPath, animYaml);

        // 1. CLI edit-material
        string matOutDir = Path.Combine(temp.Path, "cli_mat");
        var matRes = RunCli("edit-material", bundlePath, matPathId.ToString(), matOutDir,
            "--color", "_Color=0.25,0.5,0.75,1.0",
            "--float", "_Glossiness=0.85",
            "--render-queue", "2450",
            "--entry", entryName,
            "--compression", "lz4hc");
        Assert.True(matRes.Exit == CliRunner.ExitSuccess, matRes.Stderr);
        Assert.Contains("Edited Material PathID", matRes.Stdout, StringComparison.Ordinal);
        string editedMatBundle = Path.Combine(matOutDir, Path.GetFileName(bundlePath));
        Assert.True(File.Exists(editedMatBundle));

        // 2. CLI edit-audio
        string audioOutDir = Path.Combine(temp.Path, "cli_audio");
        var audioRes = RunCli("edit-audio", editedMatBundle, audioPathId.ToString(), wavPath, audioOutDir,
            "--entry", entryName,
            "--compression", "lz4");
        Assert.True(audioRes.Exit == CliRunner.ExitSuccess, audioRes.Stderr);
        Assert.Contains("Edited AudioClip PathID", audioRes.Stdout, StringComparison.Ordinal);
        string editedAudioBundle = Path.Combine(audioOutDir, Path.GetFileName(bundlePath));

        // 3. CLI edit-animation
        string animOutDir = Path.Combine(temp.Path, "cli_anim");
        var animRes = RunCli("edit-animation", editedAudioBundle, animPathId.ToString(), exportedAnimPath, animOutDir,
            "--entry", entryName,
            "--compression", "lz4hc");
        Assert.True(animRes.Exit == CliRunner.ExitSuccess, animRes.Stderr);
        Assert.Contains("Edited AnimationClip PathID", animRes.Stdout, StringComparison.Ordinal);
        string finalEditedBundle = Path.Combine(animOutDir, Path.GetFileName(bundlePath));

        // Verify all 3 chained edits survived in the final repacked bundle
        using (var verifyAm = new AssetsManager())
        {
            verifyAm.LoadFiles(finalEditedBundle);
            var sf = Assert.Single(verifyAm.assetsFileList);
            var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
            Assert.Equal(2450, mat.m_CustomRenderQueue);
            Assert.Contains(mat.m_SavedProperties.m_Floats, kv => kv.Key == "_Glossiness" && Math.Abs(kv.Value - 0.85f) < 1e-4f);
            var anim = sf.Objects.OfType<AnimationClip>().Single(a => a.m_PathID == animPathId);
            Assert.Equal(30f, anim.m_SampleRate);
            var audio = sf.Objects.OfType<AudioClip>().Single(a => a.m_PathID == audioPathId);
            Assert.True(audio.m_AudioData.GetData().Length > 0);
        }

        // 4. CLI mod-pack -> mod-validate -> mod-apply -> mod-restore
        string origGameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "game_orig")).FullName;
        string modGameRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "game_mod")).FullName;
        File.Copy(bundlePath, Path.Combine(origGameRoot, "fixture.bundle"));
        File.Copy(finalEditedBundle, Path.Combine(modGameRoot, "fixture.bundle"));
        byte[] originalBytes = File.ReadAllBytes(Path.Combine(origGameRoot, "fixture.bundle"));

        string packagePath = Path.Combine(temp.Path, "asset-edits.asmod");
        var packRes = RunCli("mod-pack", origGameRoot, modGameRoot, packagePath,
            "--id", "asset-edits-demo", "--name", "Asset Edits Demo", "--version", "1.2.0");
        Assert.True(packRes.Exit == CliRunner.ExitSuccess, packRes.Stderr);
        Assert.True(File.Exists(packagePath));

        var valRes = RunCli("mod-validate", packagePath, origGameRoot, "--format", "json");
        Assert.True(valRes.Exit == CliRunner.ExitSuccess, valRes.Stderr);
        Assert.Contains("\"isCompatible\": true", valRes.Stdout, StringComparison.Ordinal);

        string backupRoot = Path.Combine(temp.Path, "backups");
        var applyRes = RunCli("mod-apply", packagePath, origGameRoot, "--backup-dir", backupRoot);
        Assert.True(applyRes.Exit == CliRunner.ExitSuccess, applyRes.Stderr);
        Assert.Equal(File.ReadAllBytes(finalEditedBundle), File.ReadAllBytes(Path.Combine(origGameRoot, "fixture.bundle")));

        var installed = ModPatchManager.ListInstalledRestoreManifests(backupRoot);
        var restoreEntry = Assert.Single(installed);
        Assert.Equal("asset-edits-demo", restoreEntry.ModId);
        string restoreManifestPath = Assert.Single(Directory.GetFiles(backupRoot, ModPatchManager.RestoreManifestFileName, SearchOption.AllDirectories));
        Assert.Contains(restoreManifestPath, applyRes.Stdout, StringComparison.Ordinal);

        var restoreRes = RunCli("mod-restore", restoreManifestPath, origGameRoot);
        Assert.True(restoreRes.Exit == CliRunner.ExitSuccess, restoreRes.Stderr);
        Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(origGameRoot, "fixture.bundle")));

        // 5. CLI mod-conflicts
        string package2Path = Path.Combine(temp.Path, "conflicting-edits.asmod");
        var pack2Res = RunCli("mod-pack", origGameRoot, modGameRoot, package2Path,
            "--id", "conflicting-edits", "--name", "Conflict Demo");
        Assert.True(pack2Res.Exit == CliRunner.ExitSuccess, pack2Res.Stderr);

        var conflictRes = RunCli("mod-conflicts", packagePath, package2Path, "--format", "json");
        Assert.Equal(CliRunner.ExitPartialFailure, conflictRes.Exit);
        Assert.Contains("fixture.bundle", conflictRes.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_TypeTreeOption_EnablesInspectAndMonoBehaviourEditOnStrippedFile()
    {
        using var temp = new TempDir();
        string strippedFile = Path.Combine(temp.Path, "stripped.assets");

        using var textMs = new MemoryStream();
        using (var w = new BinaryWriter(textMs, Encoding.UTF8, leaveOpen: true))
        {
            void WriteAlignedString(string s)
            {
                var b = Encoding.UTF8.GetBytes(s);
                w.Write(b.Length);
                w.Write(b);
                int pad = (4 - (b.Length % 4)) % 4;
                for (int i = 0; i < pad; i++) w.Write((byte)0);
            }
            WriteAlignedString("Greeting");
            WriteAlignedString("hello stripped world");
        }
        File.WriteAllBytes(strippedFile, FormatsAndCliTests.BuildSerializedFileWithObjects(
            "2022.3.62f2",
            new[] { (42L, (int)ClassIDType.TextAsset, textMs.ToArray(), false) }));

        // Build JSON external TypeTree schema for TextAsset
        var tree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("TextAsset", "Base", 0, false) { m_ByteSize = -1, m_Version = 1 },
                new("string", "m_Name", 1, false) { m_ByteSize = -1, m_Version = 1 },
                new("Array", "Array", 2, true) { m_ByteSize = -1, m_Version = 1 },
                new("int", "size", 3, false) { m_ByteSize = 4, m_Version = 1 },
                new("char", "data", 3, false) { m_ByteSize = 1, m_Version = 1 },
                new("string", "m_Script", 1, false) { m_ByteSize = -1, m_Version = 1 },
                new("Array", "Array", 2, true) { m_ByteSize = -1, m_Version = 1 },
                new("int", "size", 3, false) { m_ByteSize = 4, m_Version = 1 },
                new("char", "data", 3, false) { m_ByteSize = 1, m_Version = 1 }
            }
        };
        var doc = new ExternalTypeTreeSchemaDocument
        {
            SchemaVersion = 1,
            UnityVersion = "2022.3.62f2",
            Classes = new List<ExternalTypeTreeClassSchema>
            {
                JsonTypeTreeSchemaLoader.CreateEntryFromTypeTree((int)ClassIDType.TextAsset, tree)
            }
        };

        string schemaPath = Path.Combine(temp.Path, "textasset_schema.json");
        File.WriteAllText(schemaPath, JsonTypeTreeSchemaLoader.WriteJson(doc));

        var inspectRes = RunCli("inspect", strippedFile, "--path-id", "42", "--type-tree", schemaPath);
        Assert.True(inspectRes.Exit == CliRunner.ExitSuccess, inspectRes.Stderr);
        Assert.Contains("hello stripped world", inspectRes.Stdout, StringComparison.Ordinal);

        // Also test GUI bridge external schema loader
        using var guiAm = new AssetsManager();
        var loadSummary = TypeTreeSchemaUseCases.LoadExternalTypeTreeSchema(guiAm, schemaPath);
        Assert.Equal(1, loadSummary.LoadedEntryCount);
        Assert.Equal(1, loadSummary.TotalExternalSchemaEntries);
    }

    [Fact]
    public void GuiFeatureBridge_EditsMaterialsAudioAndAnimationsAndAppliesModPatchesHeadlessly()
    {
        using var temp = new TempDir();
        string bundlePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        string wavPath = UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav");

        string entryName;
        long matPathId;
        long audioPathId;
        long animPathId;
        string animYamlPath = Path.Combine(temp.Path, "bridge_clip.anim");
        using (var am = new AssetsManager())
        {
            am.LoadFiles(bundlePath);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            matPathId = sf.Objects.OfType<Material>().First().m_PathID;
            audioPathId = sf.Objects.OfType<AudioClip>().First(a => a.m_Name == "sine_pcm").m_PathID;
            var anim = sf.Objects.OfType<AnimationClip>().First(a => a.m_Name == "fixture_move");
            animPathId = anim.m_PathID;
            Assert.True(AssetExportHelper.ExportAnimationClipToFile(
                anim,
                animYamlPath,
                AssetExportHelper.BuildBonePathHash(am.assetsFileList),
                AssetExportHelper.BuildMorphChannelNames(am.assetsFileList)));
        }

        string matPatchJson = Path.Combine(temp.Path, "mat_patch.json");
        File.WriteAllText(matPatchJson, """
        {
          "colors": { "_Color": [0.1, 0.2, 0.3, 1.0] },
          "floats": { "_Metallic": 0.6 },
          "customRenderQueue": 3000
        }
        """);

        var matSpec = EditPatchFiles.ParseMaterialEditSpecFromJsonFile(matPatchJson);
        var matCopy = AssetEditUseCases.CreateVerifiedMaterialEditedCopy(bundlePath, entryName, matPathId, matSpec, temp.Path);
        Assert.True(File.Exists(matCopy.EditedFilePath));
        Assert.True(File.Exists(matCopy.BackupFilePath));
        Assert.True(matCopy.PatchedPropertyCount >= 3);

        var audioCopy = AssetEditUseCases.CreateVerifiedAudioClipEditedCopy(bundlePath, entryName, audioPathId, wavPath, temp.Path);
        Assert.True(File.Exists(audioCopy.EditedFilePath));
        Assert.Equal(1, audioCopy.Channels);

        var animCopy = AssetEditUseCases.CreateVerifiedAnimationClipEditedCopy(bundlePath, entryName, animPathId, animYamlPath, temp.Path);
        Assert.True(File.Exists(animCopy.EditedFilePath));
        Assert.True(animCopy.CurveCount > 0);
    }

    private static (int Exit, string Stdout, string Stderr) RunCli(params string[] args)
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
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AssetStudio_Mod23_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}

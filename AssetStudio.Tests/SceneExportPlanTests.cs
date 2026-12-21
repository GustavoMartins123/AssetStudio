using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.BatchExport;
using AssetStudio.CLI;
using AssetStudio.Interchange;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SceneExportPlanTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    public void ProjectMaterializationSelectsOnlyRequestedFamilies(
        bool clips, bool lights, bool ui, bool particles)
    {
        var required = SceneExportPlan.RequiredTypes(clips, lights, true, true, ui, particles, false);
        Assert.Equal(clips, required.Contains(ClassIDType.AnimationClip));
        Assert.Equal(lights, required.Contains(ClassIDType.Light));
        Assert.Equal(lights, required.Contains(ClassIDType.Camera));
        Assert.Equal(ui, required.Contains(ClassIDType.Canvas));
        Assert.Equal(particles, required.Contains(ClassIDType.ParticleSystem));
        Assert.Contains(ClassIDType.MeshCollider, required);
        Assert.Contains(ClassIDType.MonoScript, required);
        Assert.DoesNotContain(ClassIDType.Texture2D, required);

        var gui = SceneExportCoordinator.BuildRequiredUnitySceneObjectTypes(clips, lights, true, true);
        var headless = SceneExportPlan.RequiredTypes(clips, lights, true, true, true, true, false);
        Assert.True(gui.Remove(ClassIDType.Texture2D));
        Assert.True(headless.SetEquals(gui));
    }

    [Theory]
    [InlineData(SceneLodExportMode.Lod0Only, false, false, true, false)]
    [InlineData(SceneLodExportMode.AllLods, true, false, true, true)]
    [InlineData(SceneLodExportMode.Lod0Only, true, true, true, false)]
    [InlineData(SceneLodExportMode.AllLods, false, false, false, true)]
    public void SameSceneSettingsMapToBothTargets(SceneLodExportMode lod, bool inactive, bool packageOnly, bool manifest, bool throwOnCancellation)
    {
        var options = new SceneExportOptions
        {
            LodMode = lod, IncludeInactive = inactive, WriteManifest = manifest,
            ExportCamerasAndLights = false, PreferredStagePresetName = "performance"
        };
        var materials = Array.Empty<Material>();
        var textures = Array.Empty<Texture2D>();
        var plan = new SceneExportPlan("Level", "level0", options, inactive)
        {
            ResolvedDependencies = ["CAB-a"], MissingDependencies = ["CAB-b"],
            AdditionalSceneNames = ["Level2"], Materials = materials, Textures = textures,
            ThrowOnCancellation = throwOnCancellation
        };
        var gltf = new SceneGlbExportOptions(plan, false) { OutputPath = "scene.gltf" };
        var project = new UnityProjectExportOptions(plan, true, "test.unitypackage", packageOnly)
        {
            OutputDirectory = "Project"
        };
        var typed = SceneGlbExportOptions.FromSceneExportOptions("scene.GLTF", "Level", options, "level0");
        Assert.Equal(typed.Binary, gltf.Binary);
        Assert.Equal(typed.LodMode, gltf.LodMode);
        Assert.Equal(typed.PreferredStagePresetName, gltf.PreferredStagePresetName);
        Assert.Equal(typed.ExportCamerasAndLights, gltf.ExportCamerasAndLights);
        Assert.Equal(typed.IncludeInactive, project.IncludeInactive);
        Assert.Equal(gltf.SceneName, project.SceneName);
        Assert.Equal(gltf.ScenePath, project.ScenePath);
        Assert.Equal(lod == SceneLodExportMode.Lod0Only ? (int?)0 : null, project.TargetLodLevel);
        Assert.Equal(manifest, gltf.WriteManifest);
        Assert.Equal(manifest && !packageOnly, project.WriteManifest);
        Assert.Same(gltf.ResolvedDependencies, project.ResolvedDependencies);
        Assert.Same(gltf.MissingDependencies, project.MissingDependencies);
        Assert.Same(gltf.AdditionalSceneNames, project.AdditionalSceneNames);
        Assert.Same(materials, project.SelectedMaterials);
        Assert.Same(textures, project.SelectedTextures);
        Assert.Equal(throwOnCancellation, project.ThrowOnCancellation);
        Assert.Equal(throwOnCancellation, gltf.ThrowOnCancellation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationBeforeWritingDoesNotRemoveAnExistingOutput(bool throwOnCancellation)
    {
        var dir = Directory.CreateTempSubdirectory("scene-cancel-");
        try
        {
            string output = Path.Combine(dir.FullName, "old.glb");
            string manifest = SceneGlbExporter.GetManifestPathForOutput(output);
            File.WriteAllText(output, "model");
            File.WriteAllText(manifest, "manifest");
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            var options = new SceneGlbExportOptions { OutputPath = output, ThrowOnCancellation = throwOnCancellation };
            SceneGlbExportResult Export() => new SceneGlbExporter().ExportScene([go], options,
                cancellationToken: new CancellationToken(canceled: true));
            if (throwOnCancellation)
                Assert.ThrowsAny<OperationCanceledException>(() => Export());
            else
                Assert.Equal(ExportOutcomeStatus.Cancelled, Export().Status);
            Assert.Equal("model", File.ReadAllText(output));
            Assert.Equal("manifest", File.ReadAllText(manifest));
            Assert.Equal(2, Directory.GetFiles(dir.FullName).Length);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData("--scale", "NaN")]
    [InlineData("--lod", "invalid")]
    [InlineData("--terrain-mode", "invalid")]
    [InlineData("--script-recovery-mode", "invalid")]
    [InlineData("--render-pipeline", "invalid")]
    [InlineData("--format", "invalid")]
    [InlineData("--image-format", "invalid")]
    [InlineData("--mode", "invalid")]
    [InlineData("--root", "file")]
    [InlineData("--clip", "file")]
    [InlineData("--material", "file")]
    [InlineData("--texture", "file")]
    public void BadArgumentsAreRejectedBeforeLoading(string option, string value)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int status = CliSceneExport.Run(["missing", "-o", "scene", option, value], stdout, stderr,
            useDecompressionCache: false, CancellationToken.None);
        Assert.Equal(CliRunner.ExitInvalidArguments, status);
        Assert.Contains(option, stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(stdout.ToString());
    }

    [Fact]
    public void InvalidModelFormatNeverSelectsAnotherWriter()
    {
        var unknown = (ModelExportFormat)int.MaxValue;
        Assert.Throws<ArgumentOutOfRangeException>(() => ModelExporter.GetModelFileExtension(unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModelOutputValidation.Inspect("missing", unknown));
        var invalid = BatchExportEngine.ValidateModelFile("missing", unknown);
        Assert.False(invalid.IsValid);
        Assert.Single(invalid.Errors);
    }

    [Fact]
    public void FileIntegrityHonorsCancellationAndRejectsMissingOutput()
    {
        var root = Directory.CreateTempSubdirectory("model-integrity-");
        try
        {
            var path = Path.Combine(root.FullName, "data.bin");
            Assert.Throws<FileNotFoundException>(() => ExportFileIntegrity.Read(path));
            File.WriteAllBytes(path, "abc"u8.ToArray());
            var integrity = ExportFileIntegrity.Read(path);
            Assert.Equal(3L, integrity.Length);
            Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD",
                Convert.ToHexString(integrity.Digest));
            Assert.Equal(Convert.ToHexStringLower(integrity.Digest), BatchExportManifest.ComputeFileSha256(path));
            Assert.ThrowsAny<OperationCanceledException>(() => ExportFileIntegrity.Read(path, new CancellationToken(true)));
            Assert.Single(Directory.GetFiles(root.FullName));
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            root.Delete(true);
        }
    }
}

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class CliConsolidationAndAutomationTests : IDisposable
{
    private const string FixtureCab = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const string FixtureRootPathId = "1937407742484253533";
    private const string FixtureNotesPathId = "6536223139857824099";

    private static string Unity60005Fixture =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    private readonly string _tempRoot =
        Directory.CreateTempSubdirectory("assetstudio-cli-consolidation-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // Unified GUI & CLI Export Services Parity
    // =========================================================================

    [Fact]
    public void ExportScene_GlbGltfAndFbx_UseSharedCoreServicesAndEmitStandardizedReports()
    {
        string glbFile = Path.Combine(_tempRoot, "scene_glb", "fixture.glb");
        string glbReport = Path.Combine(_tempRoot, "scene_glb", "report.json");
        var glbRes = RunCli(
            "export-scene", Unity60005Fixture,
            "--mode", "glb",
            "--output", glbFile,
            "--json",
            "--report", glbReport);

        Assert.True(glbRes.ExitCode == CliRunner.ExitSuccess, glbRes.StdErr);
        Assert.True(File.Exists(glbFile));
        Assert.Equal("glTF", Encoding.ASCII.GetString(File.ReadAllBytes(glbFile), 0, 4));
        using (var stdoutDoc = JsonDocument.Parse(glbRes.StdOut))
        using (var reportDoc = JsonDocument.Parse(File.ReadAllText(glbReport)))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Completed", reportDoc.RootElement.GetProperty("status").GetString());
            Assert.True(stdoutDoc.RootElement.GetProperty("exportedCount").GetInt32() >= 1);
        }

        // Filtered selection glTF via --filter
        string gltfFile = Path.Combine(_tempRoot, "scene_gltf", "selected.gltf");
        string gltfReport = Path.Combine(_tempRoot, "scene_gltf", "report.json");
        var gltfRes = RunCli(
            "export-scene", Unity60005Fixture,
            "--mode", "gltf",
            "--filter", "FixtureRoot",
            "--output", gltfFile,
            "--json",
            "--report", gltfReport);

        Assert.True(gltfRes.ExitCode == CliRunner.ExitSuccess, gltfRes.StdErr);
        Assert.True(File.Exists(gltfFile));
        using (var gltfDoc = JsonDocument.Parse(File.ReadAllText(gltfFile)))
        {
            Assert.True(gltfDoc.RootElement.GetProperty("nodes").GetArrayLength() >= 1);
            Assert.True(gltfDoc.RootElement.GetProperty("meshes").GetArrayLength() >= 1);
        }
        using (var stdoutDoc = JsonDocument.Parse(gltfRes.StdOut))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
        }

        // Binary FBX via FbxSharpieExporter
        string fbxBinFile = Path.Combine(_tempRoot, "scene_fbx", "fixture_bin.fbx");
        string fbxBinReport = Path.Combine(_tempRoot, "scene_fbx", "bin_report.json");
        var fbxBinRes = RunCli(
            "export-scene", Unity60005Fixture,
            "--mode", "fbx",
            "--path-id", FixtureRootPathId,
            "--output", fbxBinFile,
            "--json",
            "--report", fbxBinReport);

        Assert.True(fbxBinRes.ExitCode == CliRunner.ExitSuccess, fbxBinRes.StdErr);
        Assert.True(File.Exists(fbxBinFile));
        Assert.StartsWith("Kaydara FBX Binary", Encoding.ASCII.GetString(File.ReadAllBytes(fbxBinFile), 0, 18), StringComparison.Ordinal);
        using (var stdoutDoc = JsonDocument.Parse(fbxBinRes.StdOut))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
        }

        // ASCII FBX via FbxSharpieExporter
        string fbxAsciiFile = Path.Combine(_tempRoot, "scene_fbx", "fixture_ascii.fbx");
        var fbxAsciiRes = RunCli(
            "export-scene", Unity60005Fixture,
            "--mode", "fbx",
            "--ascii",
            "--filter", "FixtureRoot",
            "--output", fbxAsciiFile,
            "--json");

        Assert.True(fbxAsciiRes.ExitCode == CliRunner.ExitSuccess, fbxAsciiRes.StdErr);
        Assert.True(File.Exists(fbxAsciiFile));
        string asciiText = File.ReadAllText(fbxAsciiFile);
        Assert.Contains("Objects:", asciiText, StringComparison.Ordinal);
        Assert.Contains("FixtureRoot", asciiText, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportScene_UnityProjectPrefabAndUnityPackage_PreserveUiCanvasAndParticleSystems()
    {
        string syntheticFile = Path.Combine(_tempRoot, "ui_particles.assets");
        File.WriteAllBytes(syntheticFile, BuildSyntheticUiAndParticleSceneFile());

        // 1. Unity Project + --also-package
        string projectDir = Path.Combine(_tempRoot, "unity_project");
        string projectReport = Path.Combine(_tempRoot, "unity_project_report.json");
        string alsoPkgPath = Path.Combine(_tempRoot, "combined.unitypackage");
        var projRes = RunCli(
            "export-scene", syntheticFile,
            "--mode", "unity-project",
            "--scene-name", "SyntheticUiFxScene",
            "--also-package", alsoPkgPath,
            "--output", projectDir,
            "--json",
            "--report", projectReport);

        Assert.True(projRes.ExitCode == CliRunner.ExitSuccess, projRes.StdErr);
        using (var stdoutDoc = JsonDocument.Parse(projRes.StdOut))
        using (var reportDoc = JsonDocument.Parse(File.ReadAllText(projectReport)))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Completed", reportDoc.RootElement.GetProperty("status").GetString());
        }

        string sceneYamlPath = Path.Combine(projectDir, "Assets", "Scenes", "SyntheticUiFxScene.unity");
        string manifestPath = Path.Combine(projectDir, "ExportManifest.json");
        Assert.True(File.Exists(sceneYamlPath), "Expected Unity scene YAML.");
        Assert.True(File.Exists(sceneYamlPath + ".meta"), "Expected Unity scene .meta.");
        Assert.True(File.Exists(Path.Combine(projectDir, "ProjectSettings", "ProjectVersion.txt")));
        Assert.True(File.Exists(manifestPath));

        string sceneYaml = File.ReadAllText(sceneYamlPath);
        Assert.Contains("HudCanvas", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("SparksFx", sceneYaml, StringComparison.Ordinal);
        Assert.Contains("!u!223", sceneYaml, StringComparison.Ordinal); // Canvas
        Assert.Contains("!u!225", sceneYaml, StringComparison.Ordinal); // CanvasGroup
        Assert.Contains("!u!222", sceneYaml, StringComparison.Ordinal); // CanvasRenderer
        Assert.Contains("!u!198", sceneYaml, StringComparison.Ordinal); // ParticleSystem
        Assert.Contains("!u!199", sceneYaml, StringComparison.Ordinal); // ParticleSystemRenderer

        using (var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath)))
        {
            var stats = manifestDoc.RootElement.GetProperty("statistics");
            Assert.True(stats.GetProperty("canvases").GetInt32() >= 1);
            Assert.True(stats.GetProperty("canvasGroups").GetInt32() >= 1);
            Assert.True(stats.GetProperty("canvasRenderers").GetInt32() >= 1);
            Assert.True(stats.GetProperty("particleSystems").GetInt32() >= 1);
            Assert.True(stats.GetProperty("particleSystemRenderers").GetInt32() >= 1);
        }

        Assert.True(File.Exists(alsoPkgPath));
        var pkgInspect = UnityPackageExporterService.InspectUnityPackage(alsoPkgPath);
        Assert.True(pkgInspect.IsValid, pkgInspect.ErrorMessage);
        Assert.Contains(pkgInspect.Pathnames, p => p.EndsWith("SyntheticUiFxScene.unity", StringComparison.Ordinal));

        // 2. Standalone Prefab export selected by Canvas component PathID (resolves owner GameObject!)
        string prefabDir = Path.Combine(_tempRoot, "hud_prefab");
        string prefabReport = Path.Combine(_tempRoot, "hud_prefab_report.json");
        var prefabRes = RunCli(
            "export-scene", syntheticFile,
            "--mode", "prefab",
            "--path-id", "103", // Canvas component PathID -> resolves owner HudCanvas GameObject
            "--output", prefabDir,
            "--json",
            "--report", prefabReport);

        Assert.True(prefabRes.ExitCode == CliRunner.ExitSuccess, prefabRes.StdErr);
        string prefabFile = Assert.Single(Directory.GetFiles(prefabDir, "*.prefab", SearchOption.AllDirectories));
        string prefabYaml = File.ReadAllText(prefabFile);
        Assert.Contains("HudCanvas", prefabYaml, StringComparison.Ordinal);
        Assert.Contains("!u!223", prefabYaml, StringComparison.Ordinal);

        // 3. Direct Unity project directory -> .unitypackage packing via UnityPackageExporterService
        string repackedPkg = Path.Combine(_tempRoot, "repacked.unitypackage");
        string repackedReport = Path.Combine(_tempRoot, "repacked_report.json");
        var packRes = RunCli(
            "export-scene", projectDir,
            "--mode", "unitypackage",
            "--output", repackedPkg,
            "--json",
            "--report", repackedReport);

        Assert.True(packRes.ExitCode == CliRunner.ExitSuccess, packRes.StdErr);
        Assert.True(File.Exists(repackedPkg));
        var repackedInspect = UnityPackageExporterService.InspectUnityPackage(repackedPkg);
        Assert.True(repackedInspect.IsValid, repackedInspect.ErrorMessage);
        using (var stdoutDoc = JsonDocument.Parse(packRes.StdOut))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
        }
    }

    [Fact]
    public void ExportObject_AndExtractBundle_EmitStandardizedReportsAndSupportMultiTargetBatch()
    {
        // Multi-target export-object via ObjectExportService.ExportBatchWithReport
        string syntheticFile = Path.Combine(_tempRoot, "multi.assets");
        File.WriteAllBytes(syntheticFile, SyntheticSerializedFile.BuildTextAssets(
            new (long, string, string)[] { (11, "alpha", "one"), (12, "beta", "two") }, out _));

        string batchObjDir = Path.Combine(_tempRoot, "obj_batch");
        string batchObjReport = Path.Combine(_tempRoot, "obj_batch_report.json");
        var batchObjRes = RunCli(
            "export-object", syntheticFile, "raw",
            "--file", "multi.assets", "--path-id", "11",
            "--target", "multi.assets", "12",
            "--output", batchObjDir,
            "--json",
            "--report", batchObjReport);

        Assert.True(batchObjRes.ExitCode == CliRunner.ExitSuccess, batchObjRes.StdErr);
        Assert.Equal(2, Directory.GetFiles(batchObjDir, "object.bin", SearchOption.AllDirectories).Length);
        using (var stdoutDoc = JsonDocument.Parse(batchObjRes.StdOut))
        using (var reportDoc = JsonDocument.Parse(File.ReadAllText(batchObjReport)))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(2, stdoutDoc.RootElement.GetProperty("exportedCount").GetInt32());
            Assert.Equal(2, reportDoc.RootElement.GetProperty("exportedCount").GetInt32());
        }

        // extract-bundle with --json and --report
        string bundleOutDir = Path.Combine(_tempRoot, "bundle_extract");
        string bundleReport = Path.Combine(_tempRoot, "bundle_report.json");
        var extractRes = RunCli(
            "extract-bundle", Unity60005Fixture,
            "--output", bundleOutDir,
            "--json",
            "--report", bundleReport);

        Assert.True(extractRes.ExitCode == CliRunner.ExitSuccess, extractRes.StdErr);
        Assert.True(File.Exists(Path.Combine(bundleOutDir, "fixture_unpacked", FixtureCab)));
        using (var stdoutDoc = JsonDocument.Parse(extractRes.StdOut))
        using (var reportDoc = JsonDocument.Parse(File.ReadAllText(bundleReport)))
        {
            Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", stdoutDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("BundleExtraction", reportDoc.RootElement.GetProperty("operation").GetString());
            Assert.True(reportDoc.RootElement.GetProperty("exportedCount").GetInt32() >= 1);
        }
    }

    [Theory]
    [InlineData("glb")]
    [InlineData("fbx")]
    [InlineData("unity-project")]
    public void ExportScene_MissingExternalDependency_ReportsPartialNeverCompletedAndKeepsJsonStdoutPure(string mode)
    {
        string sceneWithMissingDep = Path.Combine(_tempRoot, $"missing_dep_{mode}.assets");
        File.WriteAllBytes(sceneWithMissingDep, BuildSceneFileWithMissingExternalDependency("missing_shared.assets"));

        string outTarget = Path.Combine(_tempRoot, $"out_missing_{mode}");
        string reportPath = Path.Combine(_tempRoot, $"report_missing_{mode}.json");
        var res = RunCli(
            "export-scene", sceneWithMissingDep,
            "--mode", mode,
            "--output", outTarget,
            "--json",
            "--report", reportPath);

        // Must report Partial (exit 3), NEVER Completed (exit 0)!
        Assert.Equal(CliRunner.ExitPartialFailure, res.ExitCode);
        Assert.Contains("missing_shared.assets", res.StdErr, StringComparison.OrdinalIgnoreCase);

        // Stdout MUST remain strictly valid single JSON despite warning routed to stderr
        using var stdoutDoc = JsonDocument.Parse(res.StdOut);
        using var reportDoc = JsonDocument.Parse(File.ReadAllText(reportPath));
        foreach (var root in new[] { stdoutDoc.RootElement, reportDoc.RootElement })
        {
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Partial", root.GetProperty("status").GetString());
            Assert.Contains(
                root.GetProperty("missingDependencies").EnumerateArray().Select(e => e.GetString()),
                dep => string.Equals(dep, "missing_shared.assets", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void ExportObject_MissingExternalDependency_ReportsPartialNeverCompleted()
    {
        string sceneWithMissingDep = Path.Combine(_tempRoot, "obj_missing_dep.assets");
        File.WriteAllBytes(sceneWithMissingDep, BuildSceneFileWithMissingExternalDependency("missing_ext_dep.assets"));

        string outDir = Path.Combine(_tempRoot, "obj_missing_out");
        string reportPath = Path.Combine(_tempRoot, "obj_missing_report.json");
        var res = RunCli(
            "export-object", sceneWithMissingDep, "scene-glb",
            "--file", "obj_missing_dep.assets",
            "--path-id", "10",
            "--output", outDir,
            "--json",
            "--report", reportPath);

        Assert.Equal(CliRunner.ExitPartialFailure, res.ExitCode);
        Assert.Contains("missing_ext_dep.assets", res.StdErr, StringComparison.OrdinalIgnoreCase);
        using var stdoutDoc = JsonDocument.Parse(res.StdOut);
        Assert.Equal(1, stdoutDoc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Partial", stdoutDoc.RootElement.GetProperty("status").GetString());
        Assert.Contains(
            stdoutDoc.RootElement.GetProperty("missingDependencies").EnumerateArray().Select(e => e.GetString()),
            dep => string.Equals(dep, "missing_ext_dep.assets", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // Stable Automation Contract (SchemaVersion, Stdout Purity, Exit Codes)
    // =========================================================================

    [Fact]
    public void JsonContract_ScanListInspectExportAndBatchExport_AllSupportJsonShorthandWithSchemaVersion()
    {
        string syntheticFile = Path.Combine(_tempRoot, "contract.assets");
        File.WriteAllBytes(syntheticFile, SyntheticSerializedFile.BuildTextAssets(
            new (long, string, string)[] { (100, "doc_a", "hello"), (101, "doc_b", "world") }, out _));

        // scan --json
        var scanRes = RunCli("scan", syntheticFile, "--json");
        Assert.True(scanRes.ExitCode == CliRunner.ExitSuccess, scanRes.StdErr);
        Assert.Equal(string.Empty, scanRes.StdErr.Trim());
        using (var doc = JsonDocument.Parse(scanRes.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("serializedFileCount").GetInt32());
        }

        // list --json
        var listRes = RunCli("list", syntheticFile, "--json");
        Assert.True(listRes.ExitCode == CliRunner.ExitSuccess, listRes.StdErr);
        Assert.Equal(string.Empty, listRes.StdErr.Trim());
        using (var doc = JsonDocument.Parse(listRes.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
        }

        // inspect --json
        var inspectRes = RunCli("inspect", syntheticFile, "--path-id", "100", "--json");
        Assert.True(inspectRes.ExitCode == CliRunner.ExitSuccess, inspectRes.StdErr);
        Assert.Equal(string.Empty, inspectRes.StdErr.Trim());
        using (var doc = JsonDocument.Parse(inspectRes.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(100L, doc.RootElement.GetProperty("pathId").GetInt64());
        }

        // export --json (with --json before positional <path> to also test CliDecryption switch handling!)
        string exportOut = Path.Combine(_tempRoot, "contract_export");
        var exportRes = RunCli("export", "--json", syntheticFile, "--output", exportOut, "--type", "TextAsset");
        Assert.True(exportRes.ExitCode == CliRunner.ExitSuccess, exportRes.StdErr);
        using (var doc = JsonDocument.Parse(exportRes.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("exportedCount").GetInt32());
        }

        // deps --json
        var depsRes = RunCli("deps", "--input", syntheticFile, "--json");
        Assert.True(depsRes.ExitCode == (int)CliExitCode.Success, depsRes.StdErr);
        using (var doc = JsonDocument.Parse(depsRes.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("deps", doc.RootElement.GetProperty("command").GetString());
        }
    }

    [Fact]
    public void ExitCodeAndJsonContract_CompletedPartialInvalidArgsFailedAndCancelled_AreDeterministic()
    {
        string syntheticFile = Path.Combine(_tempRoot, "exit_codes.assets");
        File.WriteAllBytes(syntheticFile, SyntheticSerializedFile.BuildTextAssets(
            new (long, string, string)[] { (1, "blocked", "a"), (2, "ok", "b") }, out _));

        // 1. InvalidArgs -> 2 across all export commands
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("export", syntheticFile).ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("export-scene", syntheticFile, "--mode", "invalid-mode", "--output", _tempRoot).ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("export-object", syntheticFile, "invalid-mode").ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("batch-export", syntheticFile, "--layout", "invalid", "--output", _tempRoot).ExitCode);

        // 2. Failed (missing input path) -> 1 + valid Failed JSON + --report written
        string missingInput = Path.Combine(_tempRoot, "nonexistent.assets");
        string failedExportReport = Path.Combine(_tempRoot, "failed_export_report.json");
        var failExport = RunCli("export", missingInput, "--output", Path.Combine(_tempRoot, "f1"), "--json", "--report", failedExportReport);
        Assert.Equal(CliRunner.ExitRuntimeError, failExport.ExitCode);
        Assert.NotEmpty(failExport.StdErr);
        using (var doc = JsonDocument.Parse(failExport.StdOut))
        using (var rdoc = JsonDocument.Parse(File.ReadAllText(failedExportReport)))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Failed", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Failed", rdoc.RootElement.GetProperty("status").GetString());
        }

        string failedSceneReport = Path.Combine(_tempRoot, "failed_scene_report.json");
        var failScene = RunCli("export-scene", missingInput, "--output", Path.Combine(_tempRoot, "f2"), "--json", "--report", failedSceneReport);
        Assert.Equal(CliRunner.ExitRuntimeError, failScene.ExitCode);
        using (var doc = JsonDocument.Parse(failScene.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Failed", doc.RootElement.GetProperty("status").GetString());
        }

        string failedBatchReport = Path.Combine(_tempRoot, "failed_batch_report.json");
        var failBatch = RunCli("batch-export", missingInput, "--output", Path.Combine(_tempRoot, "f3"), "--json", "--report", failedBatchReport);
        Assert.Equal(CliRunner.ExitRuntimeError, failBatch.ExitCode);
        using (var doc = JsonDocument.Parse(failBatch.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Failed", doc.RootElement.GetProperty("status").GetString());
        }

        // 3. Partial -> 3 + pure valid JSON on stdout + diagnostics on stderr
        string partialOut = Path.Combine(_tempRoot, "partial_batch_out");
        string partialReport = Path.Combine(_tempRoot, "partial_batch_report.json");
        Directory.CreateDirectory(Path.Combine(partialOut, "TextAsset", "blocked.txt"));

        var partialBatch = RunCli(
            "batch-export", syntheticFile,
            "--output", partialOut,
            "--type", "TextAsset",
            "--overwrite", "overwrite-all",
            "--no-resume",
            "--json",
            "--report", partialReport);

        Assert.Equal(CliRunner.ExitPartialFailure, partialBatch.ExitCode);
        Assert.NotEmpty(partialBatch.StdErr);
        using (var doc = JsonDocument.Parse(partialBatch.StdOut))
        using (var rdoc = JsonDocument.Parse(File.ReadAllText(partialReport)))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Partial", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Partial", doc.RootElement.GetProperty("outcomeStatus").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("exportedCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());

            Assert.Equal(1, rdoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Partial", rdoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, rdoc.RootElement.GetProperty("exportedCount").GetInt32());
            Assert.Equal(1, rdoc.RootElement.GetProperty("failedCount").GetInt32());
        }

        // Determinism check: repeat batch-export and confirm identical entry ordering
        var partialBatch2 = RunCli(
            "batch-export", syntheticFile,
            "--output", partialOut,
            "--type", "TextAsset",
            "--overwrite", "overwrite-all",
            "--no-resume",
            "--json");
        Assert.Equal(CliRunner.ExitPartialFailure, partialBatch2.ExitCode);
        using (var d1 = JsonDocument.Parse(partialBatch.StdOut))
        using (var d2 = JsonDocument.Parse(partialBatch2.StdOut))
        {
            var ids1 = d1.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("pathId").GetInt64()).ToArray();
            var ids2 = d2.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("pathId").GetInt64()).ToArray();
            Assert.Equal(ids1, ids2);
        }

        // 4. Cancelled -> 130 across export-scene, export-object, and batch-export
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        string cancelSceneReport = Path.Combine(_tempRoot, "cancel_scene_report.json");
        var cancelScene = RunCliWithToken(cts.Token, "export-scene", Unity60005Fixture, "--output", Path.Combine(_tempRoot, "c1"), "--json", "--report", cancelSceneReport);
        Assert.Equal(CliRunner.ExitCancelled, cancelScene.ExitCode);
        using (var doc = JsonDocument.Parse(cancelScene.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Cancelled", doc.RootElement.GetProperty("status").GetString());
        }

        string cancelBatchReport = Path.Combine(_tempRoot, "cancel_batch_report.json");
        var cancelBatch = RunCliWithToken(cts.Token, "batch-export", syntheticFile, "--output", Path.Combine(_tempRoot, "c2"), "--json", "--report", cancelBatchReport);
        Assert.Equal(CliRunner.ExitCancelled, cancelBatch.ExitCode);
        using (var doc = JsonDocument.Parse(cancelBatch.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Cancelled", doc.RootElement.GetProperty("status").GetString());
        }
    }

    // =========================================================================
    // Release Packaging & Smoke Test Verification
    // =========================================================================

    [Fact]
    public void ReleaseWorkflowAndPackagingScripts_BundleNativeDecodersVerifyChecksumsAndSmokeTest()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string releaseYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
        string winPublish = File.ReadAllText(Path.Combine(repoRoot, "scripts", "publish-cli-windows.ps1"));
        string linuxPublish = File.ReadAllText(Path.Combine(repoRoot, "scripts", "publish-cli-linux.sh"));
        string winSmoke = File.ReadAllText(Path.Combine(repoRoot, "scripts", "smoke-test-cli.ps1"));
        string linuxSmoke = File.ReadAllText(Path.Combine(repoRoot, "scripts", "smoke-test-cli.sh"));

        // Linux shell scripts must use LF-only line endings so bash never fails on Linux runners
        Assert.DoesNotContain("\r\n", linuxPublish, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", linuxSmoke, StringComparison.Ordinal);

        // release.yml invokes dedicated CLI packaging scripts, validates Linux scripts, bundles native decoders, and verifies checksums
        Assert.Contains("scripts/publish-cli-windows.ps1", releaseYml, StringComparison.Ordinal);
        Assert.Contains("scripts/publish-cli-linux.sh", releaseYml, StringComparison.Ordinal);
        Assert.Contains("bash -n scripts/publish-linux.sh scripts/package-linux.sh scripts/publish-cli-linux.sh scripts/smoke-test-cli.sh", releaseYml, StringComparison.Ordinal);
        Assert.Contains("AssetStudio.Tests/Fixtures/Unity/6000.5/fixture/StandaloneWindows64/lz4/fixture", releaseYml, StringComparison.Ordinal);
        Assert.Contains("SHA256SUMS-win-x64.txt", releaseYml, StringComparison.Ordinal);
        Assert.Contains("SHA256SUMS-linux-x64.txt", releaseYml, StringComparison.Ordinal);
        Assert.Contains("sha256sum -c SHA256SUMS.txt", releaseYml, StringComparison.Ordinal);

        // Packaging scripts bundle x64 native decoders, run smoke tests, and self-verify SHA-256 checksums
        Assert.Contains("Texture2DDecoderNative.dll", winPublish, StringComparison.Ordinal);
        Assert.Contains("smoke-test-cli.ps1", winPublish, StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", winPublish, StringComparison.Ordinal);
        Assert.Contains("SHA-256 mismatch", winPublish, StringComparison.Ordinal);

        Assert.Contains("libTexture2DDecoderNative.so", linuxPublish, StringComparison.Ordinal);
        Assert.Contains("smoke-test-cli.sh", linuxPublish, StringComparison.Ordinal);
        Assert.Contains("sha256sum -c", linuxPublish, StringComparison.Ordinal);

        // Smoke scripts verify --help, list, export, partial exit code 3, schemaVersion, and native fixture decoding
        foreach (string smokeScript in new[] { winSmoke, linuxSmoke })
        {
            Assert.Contains("--help", smokeScript, StringComparison.Ordinal);
            Assert.Contains("list", smokeScript, StringComparison.Ordinal);
            Assert.Contains("export-scene", smokeScript, StringComparison.Ordinal);
            Assert.Contains("batch-export", smokeScript, StringComparison.Ordinal);
            Assert.Contains("schemaVersion", smokeScript, StringComparison.Ordinal);
            Assert.Contains("Partial", smokeScript, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SmokeTestScript_RunsEndToEndAgainstBuiltCliBinaryAndPasses()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string cliBin = Path.Combine(
            AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "AssetStudio.CLI.exe" : "AssetStudio.CLI");
        Assert.True(File.Exists(cliBin), $"Built CLI binary not found at '{cliBin}'.");

        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            string smokeScript = Path.Combine(repoRoot, "scripts", "smoke-test-cli.ps1");
            string shellExe = FindWindowsPowerShellExecutable();
            psi = new ProcessStartInfo(shellExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(smokeScript);
            psi.ArgumentList.Add("-CliExecutable");
            psi.ArgumentList.Add(cliBin);
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "x64", "Texture2DDecoderNative.dll")))
            {
                psi.ArgumentList.Add("-RequireNativeDecoder");
                psi.ArgumentList.Add("-FixturePath");
                psi.ArgumentList.Add(Unity60005Fixture);
            }
        }
        else
        {
            string smokeScript = Path.Combine(repoRoot, "scripts", "smoke-test-cli.sh");
            psi = new ProcessStartInfo("bash")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(smokeScript);
            psi.ArgumentList.Add(cliBin);
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "x64", "libTexture2DDecoderNative.so")))
            {
                psi.ArgumentList.Add("--require-native-decoder");
                psi.ArgumentList.Add("--fixture");
                psi.ArgumentList.Add(Unity60005Fixture);
            }
        }

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        Assert.True(proc.ExitCode == 0, $"Smoke test script exited with {proc.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.Contains("All AssetStudio.CLI smoke checks passed!", stdout, StringComparison.Ordinal);
    }

    // =========================================================================
    // Helpers & Synthetic Unity Serialized File Builders
    // =========================================================================

    private static string FindWindowsPowerShellExecutable()
    {
        foreach (string candidate in new[] { "pwsh.exe", "powershell.exe" })
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv))
            {
                continue;
            }
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string full = Path.Combine(dir.Trim(), candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }
        return "powershell.exe";
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args) =>
        RunCliWithToken(CancellationToken.None, args);

    private static (int ExitCode, string StdOut, string StdErr) RunCliWithToken(CancellationToken token, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var fullArgs = args.Concat(new[] { "--no-local-profiles", "--no-decompression-cache" }).ToArray();
        int exit = CliRunner.Run(fullArgs, stdout, stderr, token);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static byte[] BuildSyntheticUiAndParticleSceneFile()
    {
        // Unity 2022.3.20f1 serialized file WITH embedded TypeTrees for UI Canvas & ParticleSystem components:
        // - HudCanvas (GameObject 101) + RectTransform (102) + Canvas (103) + CanvasGroup (104) + CanvasRenderer (105)
        // - SparksFx (GameObject 201) + Transform (202) + ParticleSystem (203) + ParticleSystemRenderer (204)
        var objects = new (long PathId, int ClassId, byte[] Data, bool IsStripped)[]
        {
            (101, (int)ClassIDType.GameObject, EncodeGameObject("HudCanvas", new long[] { 102, 103, 104, 105 }), false),
            (102, (int)ClassIDType.RectTransform, EncodeRectTransform(101, 0, Array.Empty<long>()), false),
            (103, (int)ClassIDType.Canvas, EncodeCanvasComponent(101, enabled: true, renderMode: 0, sortingOrder: 5), false),
            (104, (int)ClassIDType.CanvasGroup, EncodeCanvasGroupComponent(101, alpha: 0.9f), false),
            (105, (int)ClassIDType.CanvasRenderer, EncodeCanvasRendererComponent(101, cullTransparentMesh: true), false),

            (201, (int)ClassIDType.GameObject, EncodeGameObject("SparksFx", new long[] { 202, 203, 204 }), false),
            (202, (int)ClassIDType.Transform, EncodeTransform(201, 0, Array.Empty<long>()), false),
            (203, (int)ClassIDType.ParticleSystem, EncodeParticleSystemComponent(201, lengthInSec: 3.5f, looping: true), false),
            (204, (int)ClassIDType.ParticleSystemRenderer, EncodeParticleSystemRendererComponent(201, enabled: true, renderMode: 0), false)
        };

        var typeTrees = new Dictionary<int, (string TypeName, string Name, int Level, int ByteSize, int MetaFlag)[]>
        {
            [(int)ClassIDType.Canvas] = new[]
            {
                ("Canvas", "Base", 0, -1, 0),
                ("PPtr<GameObject>", "m_GameObject", 1, 12, 0),
                ("int", "m_FileID", 2, 4, 0),
                ("SInt64", "m_PathID", 2, 8, 0),
                ("UInt8", "m_Enabled", 1, 1, 0x4000),
                ("int", "m_RenderMode", 1, 4, 0),
                ("SInt16", "m_SortingOrder", 1, 2, 0x4000)
            },
            [(int)ClassIDType.CanvasGroup] = new[]
            {
                ("CanvasGroup", "Base", 0, -1, 0),
                ("PPtr<GameObject>", "m_GameObject", 1, 12, 0),
                ("int", "m_FileID", 2, 4, 0),
                ("SInt64", "m_PathID", 2, 8, 0),
                ("float", "m_Alpha", 1, 4, 0)
            },
            [(int)ClassIDType.CanvasRenderer] = new[]
            {
                ("CanvasRenderer", "Base", 0, -1, 0),
                ("PPtr<GameObject>", "m_GameObject", 1, 12, 0),
                ("int", "m_FileID", 2, 4, 0),
                ("SInt64", "m_PathID", 2, 8, 0),
                ("bool", "m_CullTransparentMesh", 1, 1, 0x4000)
            },
            [(int)ClassIDType.ParticleSystem] = new[]
            {
                ("ParticleSystem", "Base", 0, -1, 0),
                ("PPtr<GameObject>", "m_GameObject", 1, 12, 0),
                ("int", "m_FileID", 2, 4, 0),
                ("SInt64", "m_PathID", 2, 8, 0),
                ("float", "lengthInSec", 1, 4, 0),
                ("bool", "looping", 1, 1, 0x4000)
            },
            [(int)ClassIDType.ParticleSystemRenderer] = new[]
            {
                ("ParticleSystemRenderer", "Base", 0, -1, 0),
                ("PPtr<GameObject>", "m_GameObject", 1, 12, 0),
                ("int", "m_FileID", 2, 4, 0),
                ("SInt64", "m_PathID", 2, 8, 0),
                ("bool", "m_Enabled", 1, 1, 0x4000),
                ("UInt16", "m_RenderMode", 1, 2, 0x4000)
            }
        };

        return BuildFormat22SerializedFile("2022.3.20f1", objects, externals: Array.Empty<string>(), typeTrees);
    }

    private static byte[] EncodeCanvasComponent(long gameObjectPathId, bool enabled, int renderMode, short sortingOrder)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write((byte)(enabled ? 1 : 0));
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // align 4
        bw.Write(renderMode);
        bw.Write(sortingOrder);
        bw.Write((byte)0); bw.Write((byte)0); // align 4
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeCanvasGroupComponent(long gameObjectPathId, float alpha)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write(alpha);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeCanvasRendererComponent(long gameObjectPathId, bool cullTransparentMesh)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write((byte)(cullTransparentMesh ? 1 : 0));
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeParticleSystemComponent(long gameObjectPathId, float lengthInSec, bool looping)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write(lengthInSec);
        bw.Write((byte)(looping ? 1 : 0));
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeParticleSystemRendererComponent(long gameObjectPathId, bool enabled, ushort renderMode)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write((byte)(enabled ? 1 : 0));
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        bw.Write(renderMode);
        bw.Write((byte)0); bw.Write((byte)0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSceneFileWithMissingExternalDependency(string missingExternalFileName)
    {
        var objects = new (long PathId, int ClassId, byte[] Data, bool IsStripped)[]
        {
            (10, (int)ClassIDType.GameObject, EncodeGameObject("SceneRoot", new long[] { 11 }), false),
            (11, (int)ClassIDType.Transform, EncodeTransform(10, 0, Array.Empty<long>()), false)
        };

        return BuildFormat22SerializedFile("2022.3.20f1", objects, externals: new[] { missingExternalFileName });
    }

    private static byte[] EncodeGameObject(string name, long[] componentPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(componentPathIds.Length);
        foreach (long compId in componentPathIds)
        {
            bw.Write(0); // m_FileID
            bw.Write(compId);
        }
        bw.Write(0); // m_Layer
        WriteAlignedString(bw, ms, name);
        bw.Write((ushort)0); // m_Tag
        bw.Write((byte)1);   // m_IsActive
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTransform(long gameObjectPathId, long fatherPathId, long[] children)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f); // m_LocalRotation
        bw.Write(0f); bw.Write(0f); bw.Write(0f);               // m_LocalPosition
        bw.Write(1f); bw.Write(1f); bw.Write(1f);               // m_LocalScale
        bw.Write(children.Length);
        foreach (long child in children)
        {
            bw.Write(0);
            bw.Write(child);
        }
        bw.Write(0);
        bw.Write(fatherPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeRectTransform(long gameObjectPathId, long fatherPathId, long[] children)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(EncodeTransform(gameObjectPathId, fatherPathId, children));
        bw.Write(0f); bw.Write(0f);       // m_AnchorMin
        bw.Write(1f); bw.Write(1f);       // m_AnchorMax
        bw.Write(0f); bw.Write(0f);       // m_AnchoredPosition
        bw.Write(1280f); bw.Write(720f);  // m_SizeDelta
        bw.Write(0.5f); bw.Write(0.5f);   // m_Pivot
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeGenericComponent(long gameObjectPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write((byte)1); // m_Enabled
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        while ((ms.Position % 4) != 0)
        {
            bw.Write((byte)0);
        }
    }

    private static byte[] BuildFormat22SerializedFile(
        string unityVersion,
        IReadOnlyList<(long PathId, int ClassId, byte[] Data, bool IsStripped)> objects,
        IReadOnlyList<string> externals,
        IReadOnlyDictionary<int, (string TypeName, string Name, int Level, int ByteSize, int MetaFlag)[]>? typeTrees = null)
    {
        const int headerSize = 48;
        bool enableTypeTree = typeTrees != null && typeTrees.Count > 0;
        var distinctClassIds = objects.Select(o => o.ClassId).Distinct().ToList();
        var typeIndexByClassId = new Dictionary<int, int>();
        for (int i = 0; i < distinctClassIds.Count; i++)
        {
            typeIndexByClassId[distinctClassIds[i]] = i;
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write(19);             // StandaloneWindows64
        bw.Write(enableTypeTree); // enableTypeTree

        bw.Write(distinctClassIds.Count);
        foreach (int cid in distinctClassIds)
        {
            bw.Write(cid);
            bw.Write(false);       // isStripped
            bw.Write((short)-1);   // scriptTypeIndex
            bw.Write(new byte[16]); // oldTypeHash
            if (enableTypeTree)
            {
                if (typeTrees!.TryGetValue(cid, out var nodes) && nodes.Length > 0)
                {
                    WriteTypeTreeBlob(bw, nodes);
                }
                else
                {
                    bw.Write(0); // numberOfNodes
                    bw.Write(0); // stringBufferSize
                }
                bw.Write(0); // typeDependencies count
            }
        }

        bw.Write(objects.Count);
        long relOffset = 0;
        foreach (var obj in objects)
        {
            while ((ms.Position % 4) != 0) bw.Write((byte)0);
            bw.Write(obj.PathId);
            bw.Write(relOffset);
            bw.Write((uint)obj.Data.Length);
            bw.Write(typeIndexByClassId[obj.ClassId]);
            relOffset += (obj.Data.Length + 7L) & ~7L;
        }

        bw.Write(0); // script types
        bw.Write(externals.Count);
        foreach (string ext in externals)
        {
            bw.Write((byte)0); // tempEmpty
            bw.Write(new byte[16]); // guid
            bw.Write(0); // type
            bw.Write(Encoding.UTF8.GetBytes(ext + "\0"));
        }

        bw.Write(0); // ref types
        bw.Write((byte)0); // userInformation

        uint metadataSize = (uint)(ms.Position - headerSize);
        while ((ms.Position % 16) != 0) bw.Write((byte)0);
        long dataOffset = ms.Position;
        foreach (var obj in objects)
        {
            bw.Write(obj.Data);
            while (((ms.Position - dataOffset) % 8) != 0) bw.Write((byte)0);
        }

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
        return bytes;
    }

    private static void WriteTypeTreeBlob(
        BinaryWriter bw,
        IReadOnlyList<(string TypeName, string Name, int Level, int ByteSize, int MetaFlag)> nodes)
    {
        using var stringBuf = new MemoryStream();
        var offsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint Intern(string value)
        {
            if (offsets.TryGetValue(value, out uint existing))
            {
                return existing;
            }
            uint offset = (uint)stringBuf.Position;
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            stringBuf.Write(utf8, 0, utf8.Length);
            stringBuf.WriteByte(0);
            offsets[value] = offset;
            return offset;
        }

        var encodedNodes = new (uint TypeOffset, uint NameOffset, byte Level, int ByteSize, int Index, int MetaFlag)[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            encodedNodes[i] = (Intern(n.TypeName), Intern(n.Name), (byte)n.Level, n.ByteSize, i, n.MetaFlag);
        }

        byte[] strBytes = stringBuf.ToArray();
        bw.Write(encodedNodes.Length);
        bw.Write(strBytes.Length);
        for (int i = 0; i < encodedNodes.Length; i++)
        {
            var en = encodedNodes[i];
            bw.Write((ushort)1);     // m_Version
            bw.Write(en.Level);      // m_Level
            bw.Write((byte)0);       // m_TypeFlags
            bw.Write(en.TypeOffset); // m_TypeStrOffset
            bw.Write(en.NameOffset); // m_NameStrOffset
            bw.Write(en.ByteSize);   // m_ByteSize
            bw.Write(en.Index);      // m_Index
            bw.Write(en.MetaFlag);   // m_MetaFlag
            bw.Write(0UL);           // m_RefTypeHash (Format >= 19)
        }
        bw.Write(strBytes);
    }
}

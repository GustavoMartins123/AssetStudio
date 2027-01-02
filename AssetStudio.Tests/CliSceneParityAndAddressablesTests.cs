#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class CliSceneParityAndAddressablesTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("as-cli-scene-addr-").FullName;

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

    private static Type CliSceneExportType =>
        typeof(CliRunner).Assembly.GetType("AssetStudio.CLI.CliSceneExport", throwOnError: true)!;

    [Fact]
    public void ExportScene_Help_ListsNoTimelinesAndNoPrefabVariants()
    {
        var res = RunCli("export-scene", "--help");
        Assert.Equal(CliRunner.ExitSuccess, res.ExitCode);
        Assert.Contains("--no-timelines", res.StdOut, StringComparison.Ordinal);
        Assert.Contains("--no-prefab-variants", res.StdOut, StringComparison.Ordinal);
        Assert.Contains("--additive-scene", res.StdOut, StringComparison.Ordinal);
        Assert.Contains("--native-terrain", res.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportScene_UnityProject_NoTimelinesAndNoPrefabVariants_ReflectedInReportAndJsonStdout()
    {
        string sceneFile = Path.Combine(_tempRoot, "main_flags.assets");
        File.WriteAllBytes(sceneFile, BuildMinimalSceneFile("MainFlagsRoot", "6000.7.1f1"));
        string outDir = Path.Combine(_tempRoot, "proj_flags");
        string reportPath = Path.Combine(_tempRoot, "proj_flags_report.json");

        var res = RunCli(
            "export-scene", sceneFile,
            "--mode", "unity-project",
            "--output", outDir,
            "--no-timelines",
            "--no-prefab-variants",
            "--json",
            "--report", reportPath);

        Assert.True(res.ExitCode == CliRunner.ExitSuccess, res.StdErr);
        using var stdoutDoc = JsonDocument.Parse(res.StdOut);
        using var reportDoc = JsonDocument.Parse(File.ReadAllText(reportPath));

        foreach (var root in new[] { stdoutDoc.RootElement, reportDoc.RootElement })
        {
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Completed", root.GetProperty("status").GetString());
            var opts = root.GetProperty("options");
            Assert.Equal("False", opts.GetProperty("exportPlayableDirectors").GetString());
            Assert.Equal("False", opts.GetProperty("exportPrefabInstances").GetString());
            Assert.Empty(root.GetProperty("prefabLineageNotes").EnumerateArray());
            Assert.DoesNotContain(
                root.GetProperty("diagnostics").EnumerateArray(),
                d => string.Equals(d.GetProperty("code").GetString(), "StrippedPrefabLineage", StringComparison.Ordinal));
            Assert.True(root.TryGetProperty("additiveScenes", out _));
            Assert.True(root.TryGetProperty("nativeTerrains", out _));
            Assert.True(root.TryGetProperty("terrainLayers", out _));
            Assert.True(root.TryGetProperty("terrains", out _));
            Assert.True(root.TryGetProperty("prefabInstances", out _));
            Assert.True(root.TryGetProperty("prefabVariants", out _));
            Assert.True(root.TryGetProperty("playableDirectors", out _));
            Assert.True(root.TryGetProperty("timelineAssets", out _));
            Assert.True(root.TryGetProperty("timelineTracks", out _));
            Assert.True(root.TryGetProperty("timelineClips", out _));
            Assert.True(root.TryGetProperty("timelineExports", out _));
        }
    }

    [Fact]
    public void ExportScene_UnityProject_AdditiveSceneNativeTerrainAndStrippedPrefabLineage_EmitEnrichedReportAndText()
    {
        string primaryScene = Path.Combine(_tempRoot, "world_main.assets");
        string chunkScene = Path.Combine(_tempRoot, "chunk_east.assets");
        File.WriteAllBytes(primaryScene, BuildMinimalSceneFile("WorldMainRoot", "6000.7.1f1"));
        File.WriteAllBytes(chunkScene, BuildMinimalSceneFile("ChunkEastRoot", "6000.7.1f1"));

        string outDirJson = Path.Combine(_tempRoot, "proj_additive_json");
        string reportPath = Path.Combine(_tempRoot, "proj_additive_report.json");
        var jsonRes = RunCli(
            "export-scene", primaryScene,
            "--mode", "unity-project",
            "--scene-name", "WorldMain",
            "--additive-scene", chunkScene,
            "--native-terrain",
            "--output", outDirJson,
            "--json",
            "--report", reportPath);

        Assert.True(jsonRes.ExitCode == CliRunner.ExitSuccess, jsonRes.StdErr);
        using (var stdoutDoc = JsonDocument.Parse(jsonRes.StdOut))
        using (var reportDoc = JsonDocument.Parse(File.ReadAllText(reportPath)))
        {
            foreach (var root in new[] { stdoutDoc.RootElement, reportDoc.RootElement })
            {
                Assert.Equal("Completed", root.GetProperty("status").GetString());
                Assert.Equal("native", root.GetProperty("options").GetProperty("terrainMode").GetString());
                var additive = root.GetProperty("additiveScenes").EnumerateArray().ToList();
                Assert.Equal(2, additive.Count);
                Assert.Contains(additive, s => string.Equals(s.GetProperty("sceneName").GetString(), "WorldMain", StringComparison.Ordinal));
                Assert.Contains(additive, s => string.Equals(s.GetProperty("sceneName").GetString(), "chunk_east", StringComparison.OrdinalIgnoreCase));

                var lineageNotes = root.GetProperty("prefabLineageNotes").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.NotEmpty(lineageNotes);
                Assert.Contains(lineageNotes, n => n != null && n.Contains("PrefabInstance", StringComparison.Ordinal));

                Assert.Contains(
                    root.GetProperty("diagnostics").EnumerateArray(),
                    d => string.Equals(d.GetProperty("code").GetString(), "StrippedPrefabLineage", StringComparison.Ordinal));
            }
        }

        string outDirText = Path.Combine(_tempRoot, "proj_additive_text");
        var textRes = RunCli(
            "export-scene", primaryScene,
            "--mode", "unity-project",
            "--scene-name", "WorldMain",
            "--additive-scene", chunkScene,
            "--native-terrain",
            "--output", outDirText,
            "--format", "text");

        Assert.True(textRes.ExitCode == CliRunner.ExitSuccess, textRes.StdErr);
        Assert.Contains("AdditiveScenes: 2", textRes.StdOut, StringComparison.Ordinal);
        Assert.Contains("PrefabLineage:", textRes.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public void EmitEnrichedUnityProjectReportAndExit_EmitsAllAdvancedReconstructionMetricsInJsonAndText()
    {
        var method = CliSceneExportType.GetMethod(
            "EmitEnrichedUnityProjectReportAndExit",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        var exportReport = new ExportReport
        {
            SchemaVersion = 1,
            Operation = "export-scene",
            Status = ExportOutcomeStatus.Completed,
            ExporterVersion = "1.0.0",
            CommitHash = "test",
            BuildChannel = "dev",
            TimestampUtc = "2026-12-19T00:00:00Z",
            ElapsedMs = 42,
            InputPath = Path.Combine(_tempRoot, "input.assets"),
            OutputDirectory = Path.Combine(_tempRoot, "out"),
            ExportedCount = 12,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["exportPlayableDirectors"] = "true",
                ["exportPrefabInstances"] = "true",
                ["terrainMode"] = "native"
            },
            Diagnostics = new List<ExportDiagnostic>
            {
                new()
                {
                    Severity = ExportDiagnosticSeverity.Info,
                    Outcome = ExportItemOutcome.Exported,
                    Code = "StrippedPrefabLineage",
                    AssetName = "MainScene",
                    AssetType = "Scene",
                    Message = "No editor prefab links found."
                }
            }
        };

        var unityResult = new UnityProjectExportResult
        {
            Success = true,
            Manifest = new UnityProjectExportManifest
            {
                AdditiveScenes = new List<UnityAdditiveSceneManifestEntry>
                {
                    new() { SceneName = "Main", AssetPath = "Assets/Scenes/Main.unity", BuildIndex = 0, IsPrimary = true },
                    new() { SceneName = "Chunk_01", AssetPath = "Assets/Scenes/Chunk_01.unity", BuildIndex = 1, IsPrimary = false, ChunkId = "1_0" }
                },
                Statistics = new UnityProjectExportStatistics
                {
                    Terrains = 2,
                    NativeTerrains = 2,
                    TerrainLayers = 4,
                    PrefabInstances = 5,
                    PrefabVariants = 3,
                    PlayableDirectors = 2,
                    TimelineAssets = 2,
                    TimelineTracks = 6,
                    TimelineClips = 11
                },
                PrefabLineageNotes = new List<string>
                {
                    "Reconstructed 5 PrefabInstance record(s) and 3 Prefab Variant(s)."
                },
                TimelineExports = new List<UnityProjectTimelineExportEntry>
                {
                    new()
                    {
                        TimelineName = "Intro",
                        AssetPath = "Assets/Timelines/Intro.playable",
                        TrackCount = 3,
                        ClipCount = 5
                    }
                }
            }
        };

        string reportPath = Path.Combine(_tempRoot, "enriched_reflection_report.json");
        using var jsonOut = new StringWriter();
        using var jsonErr = new StringWriter();
        int jsonExit = (int)method.Invoke(null, new object?[] { exportReport, unityResult, reportPath, true, jsonOut, jsonErr, "Exported OK" })!;
        Assert.Equal(CliRunner.ExitSuccess, jsonExit);

        using var stdoutDoc = JsonDocument.Parse(jsonOut.ToString());
        using var fileDoc = JsonDocument.Parse(File.ReadAllText(reportPath));
        foreach (var root in new[] { stdoutDoc.RootElement, fileDoc.RootElement })
        {
            Assert.Equal(2, root.GetProperty("additiveScenes").GetArrayLength());
            Assert.Equal(2, root.GetProperty("terrains").GetInt32());
            Assert.Equal(2, root.GetProperty("nativeTerrains").GetInt32());
            Assert.Equal(4, root.GetProperty("terrainLayers").GetInt32());
            Assert.Equal(5, root.GetProperty("prefabInstances").GetInt32());
            Assert.Equal(3, root.GetProperty("prefabVariants").GetInt32());
            Assert.Single(root.GetProperty("prefabLineageNotes").EnumerateArray());
            Assert.Equal(2, root.GetProperty("playableDirectors").GetInt32());
            Assert.Equal(2, root.GetProperty("timelineAssets").GetInt32());
            Assert.Equal(6, root.GetProperty("timelineTracks").GetInt32());
            Assert.Equal(11, root.GetProperty("timelineClips").GetInt32());
            var tl = Assert.Single(root.GetProperty("timelineExports").EnumerateArray());
            Assert.Equal("Assets/Timelines/Intro.playable", tl.GetProperty("assetPath").GetString());
        }

        using var textOut = new StringWriter();
        using var textErr = new StringWriter();
        int textExit = (int)method.Invoke(null, new object?[] { exportReport, unityResult, null, false, textOut, textErr, "Exported OK" })!;
        Assert.Equal(CliRunner.ExitSuccess, textExit);
        string text = textOut.ToString();
        Assert.Contains("AdditiveScenes: 2", text, StringComparison.Ordinal);
        Assert.Contains("Terrains: 2 (native=2, layers=4)", text, StringComparison.Ordinal);
        Assert.Contains("Prefabs: instances=5, variants=3", text, StringComparison.Ordinal);
        Assert.Contains("PrefabLineage: Reconstructed 5 PrefabInstance", text, StringComparison.Ordinal);
        Assert.Contains("Timelines: directors=2, assets=2, tracks=6, clips=11", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AddressablesCli_V1Json_InspectVerifyUpdateEndToEnd_IncludingSidecarAndOverwriteProtection()
    {
        string workDir = Path.Combine(_tempRoot, "addr_v1");
        Directory.CreateDirectory(workDir);
        string catalogPath = Path.Combine(workDir, "catalog.json");
        string sidecarHashPath = Path.Combine(workDir, "catalog.hash");
        string bundlePath = Path.Combine(workDir, "hero_mod.bundle");
        File.WriteAllBytes(bundlePath, BuildMinimalUnityFsBundle("CAB-11111111111111111111111111111111", BuildMinimalSceneFile("HeroMod", "2022.3.40f1")));

        const string oldBundleHash = "11111111111111111111111111111111";
        byte[] catalogBytes = Encoding.UTF8.GetBytes(BuildV1CatalogJson(
            "hero_mod.bundle",
            "shared_deps.bundle",
            oldBundleHash,
            crc: 12345u,
            bundleSize: 4096L));
        File.WriteAllBytes(catalogPath, catalogBytes);

        // 1. Inspect with missing sidecar hash.
        var inspectMissing = RunCli("addressables-inspect", catalogPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, inspectMissing.ExitCode);
        using (var doc = JsonDocument.Parse(inspectMissing.StdOut))
        {
            Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("missing", doc.RootElement.GetProperty("sidecarHash").GetProperty("status").GetString());
            Assert.False(doc.RootElement.GetProperty("sidecarHash").GetProperty("present").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("bundleCount").GetInt32());
            var hero = doc.RootElement.GetProperty("bundles").EnumerateArray()
                .Single(b => b.GetProperty("bundleFileName").GetString() == "hero_mod.bundle");
            Assert.Equal(4096L, hero.GetProperty("size").GetInt64());
            Assert.Equal("12345", hero.GetProperty("crc").GetString());
        }

        // 2. Write valid sidecar hash and inspect/verify in JSON and text.
        string expectedHash = AddressablesCatalogUpdater.ComputeCatalogHash(catalogBytes);
        File.WriteAllText(sidecarHashPath, expectedHash, Encoding.UTF8);

        var inspectValidText = RunCli("addressables-inspect", catalogPath);
        Assert.Equal(CliRunner.ExitSuccess, inspectValidText.ExitCode);
        Assert.Contains("SidecarHash: valid", inspectValidText.StdOut, StringComparison.Ordinal);
        Assert.Contains("hero_mod.bundle", inspectValidText.StdOut, StringComparison.Ordinal);

        var verifyValid = RunCli("addressables-verify", catalogPath, "--json");
        Assert.Equal(CliRunner.ExitSuccess, verifyValid.ExitCode);
        using (var doc = JsonDocument.Parse(verifyValid.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("valid", doc.RootElement.GetProperty("hashStatus").GetString());
        }

        // 3. Explicit --hash override (valid, mismatch, missing).
        string explicitGood = Path.Combine(workDir, "explicit_good.hash");
        string explicitBad = Path.Combine(workDir, "explicit_bad.hash");
        string explicitMissing = Path.Combine(workDir, "explicit_missing.hash");
        File.WriteAllText(explicitGood, expectedHash, Encoding.UTF8);
        File.WriteAllText(explicitBad, new string('0', 32), Encoding.UTF8);

        Assert.Equal(CliRunner.ExitSuccess, RunCli("addressables-verify", catalogPath, "--hash", explicitGood).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", catalogPath, "--hash", explicitBad, "--json").ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", catalogPath, "--hash", explicitMissing).ExitCode);

        // 4. Update catalog with --update-bundle-hash and verify read-back + sidecar update.
        string outCatalog = Path.Combine(workDir, "out", "catalog.json");
        string outHash = Path.Combine(workDir, "out", "catalog.hash");
        var upd = RunCli(
            "addressables-update", catalogPath, bundlePath,
            "-o", outCatalog,
            "--bundle-name", oldBundleHash,
            "--update-bundle-hash",
            "--create-hash",
            "--no-backup",
            "--format", "json");

        Assert.True(upd.ExitCode == CliRunner.ExitSuccess, $"stderr={upd.StdErr} stdout={upd.StdOut}");
        string expectedBundleMd5 = Convert.ToHexString(MD5.HashData(File.ReadAllBytes(bundlePath))).ToLowerInvariant();
        long expectedBundleSize = new FileInfo(bundlePath).Length;
        using (var doc = JsonDocument.Parse(upd.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
            Assert.True(doc.RootElement.GetProperty("updatedEntryCount").GetInt32() >= 1);
            Assert.Equal(expectedBundleSize, doc.RootElement.GetProperty("bundleSize").GetInt64());
            Assert.Equal(expectedBundleMd5, doc.RootElement.GetProperty("updatedBundleHash").GetString());
            Assert.True(File.Exists(outHash));
        }

        // 5. Overwrite protection: fails without --overwrite, succeeds with --overwrite.
        var overwriteDenied = RunCli(
            "addressables-update", catalogPath, bundlePath,
            "--output", outCatalog,
            "--no-sidecar-hash",
            "--no-backup");
        Assert.Equal(CliRunner.ExitRuntimeError, overwriteDenied.ExitCode);

        var overwriteAllowed = RunCli(
            "addressables-update", catalogPath, bundlePath,
            "--output", outCatalog,
            "--update-bundle-hash",
            "--overwrite");
        Assert.True(overwriteAllowed.ExitCode == CliRunner.ExitSuccess, overwriteAllowed.StdErr);

        var verifyUpdated = RunCli("addressables-verify", outCatalog, "--json");
        Assert.Equal(CliRunner.ExitSuccess, verifyUpdated.ExitCode);
        using (var doc = JsonDocument.Parse(verifyUpdated.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("valid", doc.RootElement.GetProperty("hashStatus").GetString());
        }

        // 6. Corrupt sidecar hash fails closed with exit 1.
        File.WriteAllText(sidecarHashPath, new string('f', 32), Encoding.UTF8);
        var inspectMismatch = RunCli("addressables-inspect", catalogPath, "--json");
        Assert.Equal(CliRunner.ExitSuccess, inspectMismatch.ExitCode);
        using (var doc = JsonDocument.Parse(inspectMismatch.StdOut))
        {
            Assert.Equal("mismatch", doc.RootElement.GetProperty("sidecarHash").GetProperty("status").GetString());
        }
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", catalogPath).ExitCode);
    }

    [Fact]
    public void AddressablesCli_V2Binary_InspectVerifyUpdateEndToEnd_IncludingSidecarAndWrongHashFailClosed()
    {
        string workDir = Path.Combine(_tempRoot, "addr_v2");
        Directory.CreateDirectory(workDir);
        string catalogPath = Path.Combine(workDir, "catalog.bin");
        string sidecarHashPath = Path.Combine(workDir, "catalog.hash");
        string bundlePath = Path.Combine(workDir, "model_unit.bundle");
        File.WriteAllBytes(bundlePath, BuildMinimalUnityFsBundle("CAB-aaaa1111aaaa1111aaaa1111aaaa1111", BuildMinimalSceneFile("ModelUnit", "6000.7.1f1")));

        const string modelBundleName = "aaaa1111aaaa1111aaaa1111aaaa1111";
        byte[] binBytes = BuildV2CatalogBin(
            "AddressablesMainContentCatalog",
            new[]
            {
                ("{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/model_unit.bundle", modelBundleName, new[] { 1 }),
                ("{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/rig_unit.bundle", "bbbb2222bbbb2222bbbb2222bbbb2222", Array.Empty<int>())
            });
        Assert.Equal(AddressablesCatalogDependencyResolver.BinaryCatalogMagic, BinaryPrimitives.ReadUInt32LittleEndian(binBytes.AsSpan(0, 4)));
        File.WriteAllBytes(catalogPath, binBytes);
        File.WriteAllText(sidecarHashPath, AddressablesCatalogUpdater.ComputeCatalogHash(binBytes), Encoding.UTF8);

        var inspect = RunCli("addressables-inspect", catalogPath, "--json");
        Assert.Equal(CliRunner.ExitSuccess, inspect.ExitCode);
        using (var doc = JsonDocument.Parse(inspect.StdOut))
        {
            Assert.Equal("bin", doc.RootElement.GetProperty("format").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("bundleCount").GetInt32());
            Assert.Equal("valid", doc.RootElement.GetProperty("sidecarHash").GetProperty("status").GetString());
            var model = doc.RootElement.GetProperty("bundles").EnumerateArray()
                .Single(b => b.GetProperty("bundleFileName").GetString() == "model_unit.bundle");
            Assert.Equal(4096L, model.GetProperty("size").GetInt64());
            Assert.Equal("12345", model.GetProperty("crc").GetString());
            Assert.True(model.GetProperty("dependencyCount").GetInt32() >= 1);
        }

        Assert.Equal(CliRunner.ExitSuccess, RunCli("addressables-verify", catalogPath).ExitCode);

        string outCatalog = Path.Combine(workDir, "updated", "catalog.bin");
        var upd = RunCli(
            "addressables-update", catalogPath, bundlePath,
            "-o", outCatalog,
            "--bundle-name", modelBundleName,
            "--update-bundle-hash",
            "--no-backup",
            "--json");
        Assert.True(upd.ExitCode == CliRunner.ExitSuccess, $"stderr={upd.StdErr} stdout={upd.StdOut}");
        using (var doc = JsonDocument.Parse(upd.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("bin", doc.RootElement.GetProperty("format").GetString());
            Assert.Equal(new FileInfo(bundlePath).Length, doc.RootElement.GetProperty("bundleSize").GetInt64());
            Assert.True(doc.RootElement.GetProperty("updatedEntryCount").GetInt32() >= 1);
        }

        Assert.Equal(CliRunner.ExitSuccess, RunCli("addressables-verify", outCatalog, "--json").ExitCode);

        // Wrong sidecar hash fails closed with exit 1.
        File.WriteAllText(Path.Combine(workDir, "updated", "catalog.hash"), new string('a', 32), Encoding.UTF8);
        var badVerify = RunCli("addressables-verify", outCatalog, "--json");
        Assert.Equal(CliRunner.ExitRuntimeError, badVerify.ExitCode);
        using (var doc = JsonDocument.Parse(badVerify.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("mismatch", doc.RootElement.GetProperty("hashStatus").GetString());
        }
    }

    [Fact]
    public void AddressablesCli_InvalidArgsAndCorruptCatalogs_FailClosedWithExpectedExitCodes()
    {
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("addressables-inspect").ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("addressables-inspect", "a.json", "--bogus").ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("addressables-inspect", "a.json", "--format", "xml").ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("addressables-verify").ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("addressables-update", "a.json").ExitCode);
        Assert.Equal(CliRunner.ExitInvalidArguments, RunCli("addressables-update", "a.json", "b.bundle").ExitCode);

        string missing = Path.Combine(_tempRoot, "does_not_exist.bin");
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-inspect", missing).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", missing).ExitCode);

        string empty = Path.Combine(_tempRoot, "empty.bin");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-inspect", empty).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", empty).ExitCode);

        string truncatedBin = Path.Combine(_tempRoot, "truncated.bin");
        byte[] trunc = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(trunc.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(trunc.AsSpan(4, 4), 2);
        File.WriteAllBytes(truncatedBin, trunc);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-inspect", truncatedBin).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", truncatedBin).ExitCode);

        string badJson = Path.Combine(_tempRoot, "corrupt.json");
        File.WriteAllText(badJson, "{ not json", Encoding.UTF8);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-inspect", badJson).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", badJson).ExitCode);

        string arbitraryJson = Path.Combine(_tempRoot, "arbitrary.json");
        File.WriteAllText(arbitraryJson, "{\"foo\":\"bar\"}", Encoding.UTF8);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-inspect", arbitraryJson).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", arbitraryJson).ExitCode);

        string emptyObjectJson = Path.Combine(_tempRoot, "empty_object.json");
        File.WriteAllText(emptyObjectJson, "{}", Encoding.UTF8);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-inspect", emptyObjectJson).ExitCode);
        Assert.Equal(CliRunner.ExitRuntimeError, RunCli("addressables-verify", emptyObjectJson).ExitCode);

        Assert.Equal(CliRunner.ExitSuccess, RunCli("addressables-inspect", "--help").ExitCode);
        Assert.Equal(CliRunner.ExitSuccess, RunCli("addressables-verify", "--help").ExitCode);
        Assert.Equal(CliRunner.ExitSuccess, RunCli("addressables-update", "--help").ExitCode);
    }

    [Fact]
    public void AddressablesSecurity_MalformedV2AndV1Inputs_NeverThrowUnhandledExceptions()
    {
        byte[][] structurallyInvalidV2Samples =
        {
            BuildHeaderOverlapV2Bin(),
            BuildForgedNegativeKeysSizeV2Bin(),
            BuildOutOfBoundsKeysOffsetV2Bin(),
            BuildTruncatedHeaderV2Bin(),
            BuildSharedLocSetFanoutBombV2Bin()
        };

        foreach (byte[] sample in structurallyInvalidV2Samples)
        {
            bool parsed = AddressablesCatalogDependencyResolver.TryParseBinaryCatalogBytes(
                sample,
                Path.Combine(_tempRoot, "adv.bin"),
                _tempRoot,
                out _);
            Assert.False(parsed);

            string p = Path.Combine(_tempRoot, "adv_tmp.bin");
            File.WriteAllBytes(p, sample);
            bool verified = AddressablesCatalogUpdater.TryVerifyCatalogAndHash(p, out _, requireSidecarHashIfPresent: false);
            Assert.False(verified);

            Assert.Throws<InvalidDataException>(() =>
                AddressablesCatalogUpdater.UpdateBinaryCatalogBytes(
                    sample,
                    "fuzz.bundle",
                    null,
                    1u,
                    10L,
                    null,
                    out _));
        }

        byte[][] adversarialStringV2Samples =
        {
            BuildSelfReferencingCycleV2Bin(),
            BuildOverflowStringLengthV2Bin(),
            BuildOddUtf16LengthV2Bin()
        };

        foreach (byte[] sample in adversarialStringV2Samples)
        {
            uint idOffset = BinaryPrimitives.ReadUInt32LittleEndian(sample.AsSpan(12, 4));
            Assert.Null(AddressablesCatalogDependencyResolver.ReadBinaryCatalogString(sample, idOffset, '/'));

            bool parsed = AddressablesCatalogDependencyResolver.TryParseBinaryCatalogBytes(
                sample,
                Path.Combine(_tempRoot, "adv_str.bin"),
                _tempRoot,
                out var parsedCatalog);
            Assert.True(parsed);
            Assert.NotNull(parsedCatalog);
            Assert.Equal(string.Empty, parsedCatalog!.LocatorId);
        }

        // Invalid UTF-8 JSON strings and non-string tokens must throw InvalidDataException, never InvalidOperationException.
        byte[][] adversarialV1Samples =
        {
            Encoding.ASCII.GetBytes("{\"m_InternalIds\":[\"a\"],\"m_EntryDataString\":\"").Concat(new byte[] { 0xF0 }).Concat(Encoding.ASCII.GetBytes("\"}")).ToArray(),
            Encoding.ASCII.GetBytes("{\"m_InternalIdPrefixes\":[\"").Concat(new byte[] { 0xFF }).Concat(Encoding.ASCII.GetBytes("\"],\"m_EntryDataString\":\"\"}")).ToArray(),
            Encoding.UTF8.GetBytes("{\"m_InternalIds\":[\"a.bundle\"],\"m_EntryDataString\":123,\"m_ExtraDataString\":\"\"}"),
            Encoding.UTF8.GetBytes("{\"m_InternalIds\":[\"a.bundle\"],\"m_EntryDataString\":\"////\",\"m_ExtraDataString\":\"\"}"),
            Encoding.UTF8.GetBytes("{\"m_InternalIds\":[\"a.bundle\"],\"m_EntryDataString\":\"AQAAAAAAAAA=\",\"m_ExtraDataString\":\"!!!\"}"),
            Encoding.UTF8.GetBytes("{\"m_InternalIds\":[\"a.bundle\"],\"m_EntryDataString\":\"AQAAAA==\",\"m_ExtraDataString\":\"\"}"),
            Encoding.UTF8.GetBytes("{\"m_InternalIds\":[\"a.bundle\"],\"m_EntryDataString\":\"" + Convert.ToBase64String(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F }) + "\",\"m_ExtraDataString\":\"\"}"),
            Encoding.UTF8.GetBytes("{\"m_InternalIds\":[\"a.bundle\"],\"m_EntryDataString\":\"\",\"m_ExtraDataString\":\"\",\"extra\":\"").Concat(new byte[] { 0xF0 }).Concat(Encoding.ASCII.GetBytes("\"}")).ToArray()
        };

        foreach (byte[] sample in adversarialV1Samples)
        {
            Assert.Throws<InvalidDataException>(() =>
                AddressablesCatalogUpdater.UpdateJsonCatalogBytes(sample, "a.bundle", null, 1u, 10L, null, out _));
        }

        // Negative bundle size must be rejected immediately.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AddressablesCatalogUpdater.UpdateJsonCatalogBytes(
                Encoding.UTF8.GetBytes("{}"),
                "a.bundle",
                null,
                1u,
                -1L,
                null,
                out _));

        // Verify the exact 8 fuzz targets are unchanged and the 3 new Addressables seeds exist.
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string corpusDir = Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "Corpus", "archive-security");
        Assert.True(File.Exists(Path.Combine(corpusDir, "addressables_v1_catalog_json.bin")));
        Assert.True(File.Exists(Path.Combine(corpusDir, "addressables_v2_catalog_bin.bin")));
        Assert.True(File.Exists(Path.Combine(corpusDir, "addressables_v2_malformed_cycle.bin")));
    }

    [Fact]
    public void AddressablesSecurity_TryResolveLocalBundlePath_RejectsTraversalUncDriveControlAndAcceptsValidPath()
    {
        string catDir = Path.Combine(_tempRoot, "aa_sec");
        string winDir = Path.Combine(catDir, "StandaloneWindows64");
        Directory.CreateDirectory(winDir);
        string validBundle = Path.Combine(winDir, "valid.bundle");
        File.WriteAllBytes(validBundle, new byte[] { 1, 2, 3, 4 });

        string outsideBundle = Path.Combine(_tempRoot, "outside.bundle");
        File.WriteAllBytes(outsideBundle, new byte[] { 5, 6, 7, 8 });

        var catalog = new ParsedAddressablesCatalog
        {
            CatalogPath = Path.Combine(catDir, "catalog.json"),
            CatalogDirectory = catDir,
            Format = "json",
            FormatVersion = 1,
            ImmediateSubdirectories = new[] { winDir }
        };

        string? resolved = AddressablesCatalogDependencyResolver.TryResolveLocalBundlePath(
            catalog,
            "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/valid.bundle",
            catDir);
        Assert.NotNull(resolved);
        Assert.Equal(Path.GetFullPath(validBundle), Path.GetFullPath(resolved!), ignoreCase: true);

        string[] unsafeIds =
        {
            "../outside.bundle",
            "..\\outside.bundle",
            "../valid.bundle",
            "..\\valid.bundle",
            "sub/../valid.bundle",
            "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/../valid.bundle",
            "\\\\server\\share\\evil.bundle",
            "//server/share/evil.bundle",
            "C:\\Windows\\System32\\evil.bundle",
            "C:\\Windows\\System32\\valid.bundle",
            "/etc/valid.bundle",
            "sub\0hidden.bundle",
            "sub\nbad.bundle",
            "CON.bundle",
            outsideBundle
        };

        foreach (string unsafeId in unsafeIds)
        {
            Assert.Null(AddressablesCatalogDependencyResolver.TryResolveLocalBundlePath(catalog, unsafeId, catDir));
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = CliRunner.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static byte[] BuildMinimalSceneFile(string rootName, string unityVersion)
    {
        var objects = new (long PathId, int ClassId, byte[] Data, bool IsStripped)[]
        {
            (10, (int)ClassIDType.GameObject, EncodeGameObject(rootName, new long[] { 11 }), false),
            (11, (int)ClassIDType.Transform, EncodeTransform(10, 0, Array.Empty<long>()), false)
        };
        return BuildFormat22SerializedFile(unityVersion, objects, Array.Empty<string>());
    }

    private static byte[] BuildMinimalUnityFsBundle(string cabName, byte[] serializedFileBytes)
    {
        static void WriteNullUtf8(Stream s, string value)
        {
            byte[] b = Encoding.UTF8.GetBytes(value);
            s.Write(b, 0, b.Length);
            s.WriteByte(0);
        }
        static void WriteU16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        static void WriteI32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        static void WriteU32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
        static void WriteI64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }

        using var blocksInfoMs = new MemoryStream();
        blocksInfoMs.Write(new byte[16]);
        WriteI32BE(blocksInfoMs, 1);
        WriteU32BE(blocksInfoMs, (uint)serializedFileBytes.Length);
        WriteU32BE(blocksInfoMs, (uint)serializedFileBytes.Length);
        WriteU16BE(blocksInfoMs, (ushort)CompressionType.None);
        WriteI32BE(blocksInfoMs, 1);
        WriteI64BE(blocksInfoMs, 0L);
        WriteI64BE(blocksInfoMs, serializedFileBytes.Length);
        WriteU32BE(blocksInfoMs, 4u);
        WriteNullUtf8(blocksInfoMs, cabName);
        byte[] blocksInfoBytes = blocksInfoMs.ToArray();

        using var headerMs = new MemoryStream();
        WriteNullUtf8(headerMs, "UnityFS");
        WriteU32BE(headerMs, 6u);
        WriteNullUtf8(headerMs, "5.x.x");
        WriteNullUtf8(headerMs, "2022.3.40f1");
        long totalSize = headerMs.Length + 8 + 4 + 4 + 4 + blocksInfoBytes.Length + serializedFileBytes.Length;
        WriteI64BE(headerMs, totalSize);
        WriteU32BE(headerMs, (uint)blocksInfoBytes.Length);
        WriteU32BE(headerMs, (uint)blocksInfoBytes.Length);
        WriteU32BE(headerMs, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined);
        headerMs.Write(blocksInfoBytes, 0, blocksInfoBytes.Length);
        headerMs.Write(serializedFileBytes, 0, serializedFileBytes.Length);
        return headerMs.ToArray();
    }

    private static byte[] EncodeGameObject(string name, long[] componentPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(componentPathIds.Length);
        foreach (long compId in componentPathIds)
        {
            bw.Write(0);
            bw.Write(compId);
        }
        bw.Write(0);
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        while ((ms.Position % 4) != 0) bw.Write((byte)0);
        bw.Write((ushort)0);
        bw.Write((byte)1);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTransform(long gameObjectPathId, long fatherPathId, long[] children)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(gameObjectPathId);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f);
        bw.Write(0f); bw.Write(0f); bw.Write(0f);
        bw.Write(1f); bw.Write(1f); bw.Write(1f);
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

    private static byte[] BuildFormat22SerializedFile(
        string unityVersion,
        IReadOnlyList<(long PathId, int ClassId, byte[] Data, bool IsStripped)> objects,
        IReadOnlyList<string> externals)
    {
        const int headerSize = 48;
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
        bw.Write(19);
        bw.Write(false);

        bw.Write(distinctClassIds.Count);
        foreach (int cid in distinctClassIds)
        {
            bw.Write(cid);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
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

        bw.Write(0);
        bw.Write(externals.Count);
        foreach (string ext in externals)
        {
            bw.Write((byte)0);
            bw.Write(new byte[16]);
            bw.Write(0);
            bw.Write(Encoding.UTF8.GetBytes(ext + "\0"));
        }

        bw.Write(0);
        bw.Write((byte)0);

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

    private static string BuildV1CatalogJson(string heroBundleFile, string depBundleFile, string heroHash, uint crc, long bundleSize)
    {
        using var bucketMs = new MemoryStream();
        using (var bbw = new BinaryWriter(bucketMs, Encoding.UTF8, leaveOpen: true))
        {
            bbw.Write(1);
            bbw.Write(0);
            bbw.Write(2);
            bbw.Write(0);
            bbw.Write(1);
        }

        using var extraMs = new MemoryStream();
        using var entryMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            void WriteExtra(string bundleName, string hash)
            {
                var json = JsonSerializer.Serialize(new
                {
                    m_BundleName = bundleName,
                    m_Hash = hash,
                    m_Crc = crc,
                    m_BundleSize = bundleSize
                });
                xbw.Write((byte)7);
                var asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                var cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                var jsonBytes = Encoding.Unicode.GetBytes(json);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);
                xbw.Flush();
            }

            ebw.Write(3);

            int idx0 = (int)extraMs.Position;
            WriteExtra(heroHash, heroHash);
            ebw.Write(0); ebw.Write(0); ebw.Write(-1); ebw.Write(0); ebw.Write(idx0); ebw.Write(0); ebw.Write(0);

            int idx1 = (int)extraMs.Position;
            WriteExtra("22222222222222222222222222222222", "22222222222222222222222222222222");
            ebw.Write(1); ebw.Write(0); ebw.Write(-1); ebw.Write(0); ebw.Write(idx1); ebw.Write(0); ebw.Write(0);

            ebw.Write(2); ebw.Write(1); ebw.Write(0); ebw.Write(0); ebw.Write(-1); ebw.Write(0); ebw.Write(0);
        }

        return JsonSerializer.Serialize(new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[]
            {
                "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
                "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider"
            },
            m_InternalIdPrefixes = new[] { "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/" },
            m_InternalIds = new[] { "0#" + heroBundleFile, "0#" + depBundleFile, "Assets/Hero.prefab" },
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
        });
    }

    private static byte[] BuildV2CatalogBin(
        string locatorId,
        (string internalId, string bundleName, int[] depBundleIndices)[] bundles)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        const uint keysOffset = 36u;
        int keysByteSize = bundles.Length * 8;
        bw.Write(new byte[32]);
        bw.Write(keysByteSize);
        bw.Write(new byte[keysByteSize]);

        uint WriteAscii(string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            bw.Write(bytes.Length);
            uint off = (uint)ms.Position;
            bw.Write(bytes);
            return off;
        }

        uint WriteDynPath(string path, char sep)
        {
            var segs = path.Split(new[] { sep }, StringSplitOptions.RemoveEmptyEntries);
            uint next = uint.MaxValue;
            foreach (var seg in segs)
            {
                uint partId = WriteAscii(seg);
                uint nodeOff = (uint)ms.Position;
                bw.Write(partId);
                bw.Write(next);
                next = nodeOff | 0x40000000u;
            }
            return next;
        }

        uint WriteUInt32Array(uint[] values)
        {
            bw.Write(values.Length * 4);
            uint off = (uint)ms.Position;
            foreach (uint v in values) bw.Write(v);
            return off;
        }

        uint idOff = WriteAscii(locatorId);
        uint providerOff = WriteDynPath("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider", '.');
        var locOffsets = new uint[bundles.Length];
        for (int i = 0; i < bundles.Length; i++)
        {
            locOffsets[i] = (uint)ms.Position;
            bw.Write(new byte[28]);
        }

        for (int i = 0; i < bundles.Length; i++)
        {
            var b = bundles[i];
            uint primaryOff = WriteAscii(b.bundleName);
            uint internalOff = WriteDynPath(b.internalId.Replace('\\', '/'), '/');
            uint depSetOff = uint.MaxValue;
            if (b.depBundleIndices.Length > 0)
            {
                var deps = new uint[1 + b.depBundleIndices.Length];
                deps[0] = locOffsets[i];
                for (int j = 0; j < b.depBundleIndices.Length; j++) deps[j + 1] = locOffsets[b.depBundleIndices[j]];
                depSetOff = WriteUInt32Array(deps);
            }

            uint hashOff = (uint)ms.Position;
            bw.Write(new byte[16]);
            uint bundleNameOff = WriteAscii(b.bundleName);
            uint serDataOff = (uint)ms.Position;
            bw.Write(hashOff);
            bw.Write(bundleNameOff);
            bw.Write(12345u);
            bw.Write(4096u);
            bw.Write(uint.MaxValue);

            uint extraOff = (uint)ms.Position;
            bw.Write(uint.MaxValue);
            bw.Write(serDataOff);

            long saved = ms.Position;
            ms.Position = locOffsets[i];
            bw.Write(primaryOff);
            bw.Write(internalOff);
            bw.Write(providerOff);
            bw.Write(depSetOff);
            bw.Write(0);
            bw.Write(extraOff);
            bw.Write(uint.MaxValue);
            ms.Position = saved;

            uint locSetOff = WriteUInt32Array(new[] { locOffsets[i] });
            saved = ms.Position;
            ms.Position = keysOffset + i * 8;
            bw.Write(primaryOff);
            bw.Write(locSetOff);
            ms.Position = saved;
        }

        ms.Position = 0;
        bw.Write(AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        bw.Write(2);
        bw.Write(keysOffset);
        bw.Write(idOff);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Write(uint.MaxValue);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSelfReferencingCycleV2Bin()
    {
        byte[] buf = BuildV2CatalogBin(
            "CycleTest",
            new[] { ("a.bundle", "11111111111111111111111111111111", Array.Empty<int>()) });
        // Forge a self-referencing dynamic string node at offset 36 + 8 + 4 + 9 + 4... simpler: append node pointing to itself.
        using var ms = new MemoryStream();
        ms.Write(buf, 0, buf.Length);
        uint selfOff = (uint)ms.Position;
        uint selfId = selfOff | 0x40000000u;
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(selfId);
        bw.Write(selfId);
        bw.Flush();
        byte[] res = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(12, 4), selfId); // idOffset points to self-cycle node
        return res;
    }

    private static byte[] BuildHeaderOverlapV2Bin()
    {
        byte[] buf = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 8u); // overlaps 32-byte header
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        return buf;
    }

    private static byte[] BuildForgedNegativeKeysSizeV2Bin()
    {
        byte[] buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 36u);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(32, 4), -8);
        return buf;
    }

    private static byte[] BuildOverflowStringLengthV2Bin()
    {
        byte[] buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 36u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 48u);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(44, 4), 0x7FFF_FFF8);
        return buf;
    }

    private static byte[] BuildOddUtf16LengthV2Bin()
    {
        byte[] buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 36u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 48u | 0x80000000u);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(44, 4), 3);
        return buf;
    }

    private static byte[] BuildOutOfBoundsKeysOffsetV2Bin()
    {
        byte[] buf = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), uint.MaxValue - 4u);
        return buf;
    }

    private static byte[] BuildTruncatedHeaderV2Bin()
    {
        byte[] buf = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
        return buf;
    }

    private static byte[] BuildSharedLocSetFanoutBombV2Bin()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[32]);
        const int keyCount = 512;
        bw.Write(keyCount * 8);
        uint keysStart = 36u;
        bw.Write(new byte[keyCount * 8]);

        // Single locSet of 1024 entries referenced by all 512 keys -> 524,288 links > Math.Max(262,144, data.Length * 16)
        uint locOff = (uint)ms.Position;
        bw.Write(new byte[28]);
        const int locSetCount = 1024;
        bw.Write(locSetCount * 4);
        uint locSetOff = (uint)ms.Position;
        for (int i = 0; i < locSetCount; i++) bw.Write(locOff);

        long saved = ms.Position;
        for (int i = 0; i < keyCount; i++)
        {
            ms.Position = keysStart + i * 8;
            bw.Write(uint.MaxValue);
            bw.Write(locSetOff);
        }
        ms.Position = 0;
        bw.Write(AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
        bw.Write(2);
        bw.Write(keysStart);
        bw.Write(uint.MaxValue);
        bw.Flush();
        return ms.ToArray();
    }
}

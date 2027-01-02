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
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class CliStructuredAutomationTests
    {
        [Fact]
        public async Task Deps_RealUnity6000_5And2022_3Fixtures_EmitsValidJsonJsonlModesAndTargetPaths()
        {
            string fixture6000_5 = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            string fixture2022_3 = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");

            // 1. Full graph JSON on real Unity 6000.5 fixture (strictly valid JSON on stdout, zero noise)
            var fullRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture6000_5, "--format", "json");

            Assert.True(fullRes.ExitCode == (int)CliExitCode.Success, fullRes.StdErr);
            Assert.Equal(string.Empty, fullRes.StdErr.Trim());

            string sourceKey;
            string destKey;
            using (var doc = JsonDocument.Parse(fullRes.StdOut))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("deps", root.GetProperty("command").GetString());
                Assert.Equal("Completed", root.GetProperty("status").GetString());
                Assert.Equal("full", root.GetProperty("mode").GetString());

                var summary = root.GetProperty("summary");
                Assert.True(summary.GetProperty("fileCount").GetInt32() >= 1);
                Assert.True(summary.GetProperty("nodeCount").GetInt32() > 5);
                Assert.True(summary.GetProperty("edgeCount").GetInt32() > 0);
                Assert.True(summary.GetProperty("provenEdgeCount").GetInt32() > 0);

                // Find a real proven edge (source -> target) to exercise --target and --to queries
                var provenEdge = root.GetProperty("edges").EnumerateArray()
                    .First(e => e.GetProperty("isProven").GetBoolean()
                        && e.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String);
                sourceKey = provenEdge.GetProperty("source").GetString()!;
                destKey = provenEdge.GetProperty("target").GetString()!;
            }

            // 2. Target query with direct/transitive deps, consumers, and reference paths
            var targetRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture6000_5, "--target", sourceKey, "--format", "json");
            Assert.True(targetRes.ExitCode == (int)CliExitCode.Success, targetRes.StdErr);
            using (var doc = JsonDocument.Parse(targetRes.StdOut))
            {
                var root = doc.RootElement;
                Assert.Equal("target", root.GetProperty("mode").GetString());
                Assert.Equal(sourceKey, root.GetProperty("target").GetProperty("key").GetString());
                Assert.True(root.GetProperty("directDependencies").GetArrayLength() > 0);
                Assert.True(root.GetProperty("transitiveDependencies").GetArrayLength() > 0);
                Assert.True(root.GetProperty("referencePaths").GetArrayLength() > 0);
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("referencePaths")[0].GetProperty("explanation").GetString()));
            }

            // 3. Explicit --target + --to reference path explanation
            var pathRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture6000_5, "--target", sourceKey, "--to", destKey, "--format", "json");
            Assert.True(pathRes.ExitCode == (int)CliExitCode.Success, pathRes.StdErr);
            using (var doc = JsonDocument.Parse(pathRes.StdOut))
            {
                var paths = doc.RootElement.GetProperty("referencePaths");
                Assert.True(paths.GetArrayLength() >= 1);
                Assert.Equal(sourceKey, paths[0].GetProperty("from").GetString());
                Assert.Equal(destKey, paths[0].GetProperty("to").GetString());
            }

            // 4. JSONL output on real Unity 2022.3 fixture (every line strictly valid compact JSON)
            var jsonlRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture2022_3, "--format", "jsonl");
            Assert.True(jsonlRes.ExitCode == (int)CliExitCode.Success, jsonlRes.StdErr);
            Assert.Equal(string.Empty, jsonlRes.StdErr.Trim());

            var lines = SplitNonEmptyLines(jsonlRes.StdOut);
            Assert.True(lines.Length > 3);
            var recordTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                using var lineDoc = JsonDocument.Parse(line);
                Assert.Equal(1, lineDoc.RootElement.GetProperty("schemaVersion").GetInt32());
                recordTypes.Add(lineDoc.RootElement.GetProperty("recordType").GetString()!);
            }
            Assert.Contains("summary", recordTypes);
            Assert.Contains("node", recordTypes);
            Assert.Contains("edge", recordTypes);

            // 5. Inspect specialized modes: orphans, shared, broken, groupings
            foreach (var mode in new[] { "orphans", "shared", "broken", "groupings" })
            {
                var modeRes = await RunCliSubprocessAsync(
                    "deps", "--no-local-profiles", "--no-decompression-cache",
                    "--input", fixture6000_5, "--mode", mode, "--format", "json");
                Assert.True(modeRes.ExitCode == (int)CliExitCode.Success, $"mode={mode}: {modeRes.StdErr}");
                using var modeDoc = JsonDocument.Parse(modeRes.StdOut);
                Assert.Equal(mode, modeDoc.RootElement.GetProperty("mode").GetString());
            }
        }

        [Fact]
        public async Task Impact_AllOperations_SeparatesProvenConsumersFromHeuristicsAndEmitsSelectiveClosure()
        {
            using var temp = new TempDirectory();
            string packDir = Path.Combine(temp.Path, "pack_a");
            string sceneDir = Path.Combine(temp.Path, "scene_a");
            Directory.CreateDirectory(packDir);
            Directory.CreateDirectory(sceneDir);

            // pack_a/shared.assets: Texture2D "hero_tex" (PathId 100) + unreferenced Texture2D "mat_hero_albedo" (PathId 105)
            File.WriteAllBytes(Path.Combine(packDir, "shared.assets"), BuildSyntheticSerializedFile(
                new[]
                {
                    new SyntheticObj(100, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("hero_tex")),
                    new SyntheticObj(105, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("mat_hero_albedo"))
                }));

            // scene_a/scene.assets:
            // - Material "mat_hero" (PathId 200) -> external shared.assets#100 (_MainTex)
            // - MeshRenderer (PathId 201) -> mat_hero (PathId 200)
            // - GameObject "HeroObj" (PathId 202) -> MeshRenderer (PathId 201)
            File.WriteAllBytes(Path.Combine(sceneDir, "scene.assets"), BuildSyntheticSerializedFile(
                new[]
                {
                    new SyntheticObj(200, (int)ClassIDType.Material, EncodeMinimalMaterial("mat_hero", new[] { ("_MainTex", 1, 100L) })),
                    new SyntheticObj(201, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(202, new[] { 200L })),
                    new SyntheticObj(202, (int)ClassIDType.GameObject, EncodeGameObject("HeroObj", new[] { 201L }))
                },
                externals: new[] { "shared.assets" }));

            // 1. Modify on Texture2D target (external proven direct + transitive consumers + affected external files)
            var modifyRes = await RunCliSubprocessAsync(
                "impact", "--no-local-profiles", "--no-decompression-cache",
                "--input", temp.Path, "--target", "pack_a/shared.assets#100",
                "--operation", "modify", "--include-heuristics", "--format", "json");
            Assert.True(modifyRes.ExitCode == (int)CliExitCode.Success, modifyRes.StdErr);
            using (var doc = JsonDocument.Parse(modifyRes.StdOut))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("Modify", root.GetProperty("operation").GetString());
                var directKeys = root.GetProperty("provenDirectConsumers").EnumerateArray()
                    .Select(n => n.GetProperty("key").GetString()).ToList();
                var transitiveKeys = root.GetProperty("provenTransitiveConsumers").EnumerateArray()
                    .Select(n => n.GetProperty("key").GetString()).ToList();
                var affectedFiles = root.GetProperty("affectedExternalFiles").EnumerateArray()
                    .Select(e => e.GetString()).ToList();

                Assert.Single(directKeys, k => k == "scene_a/scene.assets#200");
                Assert.Contains("scene_a/scene.assets#200", transitiveKeys);
                Assert.Contains("scene_a/scene.assets#201", transitiveKeys);
                Assert.Contains("scene_a/scene.assets#202", transitiveKeys);
                Assert.Contains("scene_a/scene.assets", affectedFiles);
            }

            // 2. Replace on Material "mat_hero" via --name / --type with --include-heuristics:
            //    proven consumers (MeshRenderer) and selective export closure (mat_hero + hero_tex)
            //    must remain strictly separated from heuristic match (mat_hero_albedo)!
            var replaceRes = await RunCliSubprocessAsync(
                "impact", "--no-local-profiles", "--no-decompression-cache",
                "--input", temp.Path, "--name", "mat_hero", "--type", "Material",
                "--operation", "replace", "--include-heuristics", "--format", "json");
            Assert.True(replaceRes.ExitCode == (int)CliExitCode.Success, replaceRes.StdErr);
            using (var doc = JsonDocument.Parse(replaceRes.StdOut))
            {
                var root = doc.RootElement;
                Assert.Equal("Replace", root.GetProperty("operation").GetString());

                var provenDirect = root.GetProperty("provenDirectConsumers").EnumerateArray()
                    .Select(n => n.GetProperty("key").GetString()).ToList();
                var heuristics = root.GetProperty("heuristicAssociations").EnumerateArray().ToList();
                var closure = root.GetProperty("selectiveExportClosure").EnumerateArray()
                    .Select(n => n.GetProperty("key").GetString()).ToList();

                Assert.Contains("scene_a/scene.assets#201", provenDirect);
                Assert.DoesNotContain("pack_a/shared.assets#105", provenDirect);

                Assert.NotEmpty(heuristics);
                Assert.All(heuristics, h => Assert.Equal("HeuristicMatch", h.GetProperty("evidenceKind").GetString()));
                Assert.Contains(heuristics, h => h.GetProperty("target").GetString() == "pack_a/shared.assets#105");

                Assert.Contains("scene_a/scene.assets#200", closure);
                Assert.Contains("pack_a/shared.assets#100", closure);
                Assert.DoesNotContain("pack_a/shared.assets#105", closure);
            }

            // 3. Remove -> DanglingReferenceRisk warning
            var removeRes = await RunCliSubprocessAsync(
                "impact", "--no-local-profiles", "--no-decompression-cache",
                "--input", temp.Path, "--target", "pack_a/shared.assets#100",
                "--operation", "remove", "--format", "json");
            Assert.True(removeRes.ExitCode == (int)CliExitCode.Success, removeRes.StdErr);
            using (var doc = JsonDocument.Parse(removeRes.StdOut))
            {
                var warnings = doc.RootElement.GetProperty("ambiguousOrBrokenWarnings").EnumerateArray()
                    .Select(w => w.GetProperty("kind").GetString()).ToList();
                Assert.Contains("DanglingReferenceRisk", warnings);
            }

            // 4. ChangeIdentity in JSONL -> IdentityRemapRequired warning & valid compact JSON lines
            var remapRes = await RunCliSubprocessAsync(
                "impact", "--no-local-profiles", "--no-decompression-cache",
                "--input", temp.Path, "--target", "pack_a/shared.assets#100",
                "--operation", "change-identity", "--format", "jsonl");
            Assert.True(remapRes.ExitCode == (int)CliExitCode.Success, remapRes.StdErr);
            var jsonlLines = SplitNonEmptyLines(remapRes.StdOut);
            Assert.True(jsonlLines.Length >= 4);
            bool foundRemapWarning = false;
            foreach (var line in jsonlLines)
            {
                using var lineDoc = JsonDocument.Parse(line);
                Assert.Equal(1, lineDoc.RootElement.GetProperty("schemaVersion").GetInt32());
                if (lineDoc.RootElement.GetProperty("recordType").GetString() == "warning"
                    && lineDoc.RootElement.GetProperty("data").GetProperty("kind").GetString() == "IdentityRemapRequired")
                {
                    foundRemapWarning = true;
                }
            }
            Assert.True(foundRemapWarning);
        }

        [Fact]
        public async Task Snapshot_CreateMetadataHashesIncremental_VerifyValidAndTampered_AndOverwriteSafety()
        {
            using var temp = new TempDirectory();
            string buildDir = Path.Combine(temp.Path, "player-mono");
            Directory.CreateDirectory(buildDir);
            foreach (var name in new[] { "sharedassets0.assets", "sharedassets0.assets.resS", "sharedassets0.resource" })
            {
                File.Copy(UnityFixtureCorpus.File("6000.5/player-mono/" + name), Path.Combine(buildDir, name));
            }

            string metaSnap = Path.Combine(temp.Path, "meta.snapshot.json");
            string fullSnap1 = Path.Combine(temp.Path, "full1.snapshot.json");
            string fullSnap2 = Path.Combine(temp.Path, "full2.snapshot.json");

            // 1. Metadata-only snapshot create
            var metaRes = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", buildDir, "--output", metaSnap, "--format", "json");
            Assert.True(metaRes.ExitCode == (int)CliExitCode.Success, metaRes.StdErr);
            using (var doc = JsonDocument.Parse(metaRes.StdOut))
            {
                Assert.False(doc.RootElement.GetProperty("includesContentHashes").GetBoolean());
                Assert.Equal(3, doc.RootElement.GetProperty("fileCount").GetInt32());
                Assert.True(doc.RootElement.GetProperty("assetCount").GetInt32() > 0);
            }
            string metaText = File.ReadAllText(metaSnap);
            Assert.DoesNotContain(temp.Path, metaText, StringComparison.OrdinalIgnoreCase);

            // 2. Overwrite protection: re-creating over existing file without --allow-overwrite returns exit 5
            var blockedRes = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", buildDir, "--output", metaSnap);
            Assert.Equal((int)CliExitCode.OverwriteOrPolicyBlocked, blockedRes.ExitCode);
            Assert.Contains("--allow-overwrite", blockedRes.StdErr, StringComparison.Ordinal);
            Assert.Equal(metaText, File.ReadAllText(metaSnap));

            // 3. Content-hashes snapshot create
            var fullRes1 = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", buildDir, "--output", fullSnap1, "--content-hashes", "--format", "json");
            Assert.True(fullRes1.ExitCode == (int)CliExitCode.Success, fullRes1.StdErr);
            string fullId1;
            using (var doc = JsonDocument.Parse(fullRes1.StdOut))
            {
                Assert.True(doc.RootElement.GetProperty("includesContentHashes").GetBoolean());
                fullId1 = doc.RootElement.GetProperty("snapshotId").GetString()!;
                Assert.Equal(64, fullId1.Length);
            }

            // 4. Incremental snapshot create reusing unchanged files from fullSnap1
            var incRes = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", buildDir, "--output", fullSnap2, "--content-hashes",
                "--incremental", fullSnap1, "--format", "json");
            Assert.True(incRes.ExitCode == (int)CliExitCode.Success, incRes.StdErr);
            using (var doc = JsonDocument.Parse(incRes.StdOut))
            {
                Assert.Equal(fullId1, doc.RootElement.GetProperty("snapshotId").GetString());
                var incStats = doc.RootElement.GetProperty("incrementalStats");
                Assert.Equal(3, incStats.GetProperty("reusedFilesCount").GetInt32());
                Assert.Equal(0, incStats.GetProperty("recomputedFilesCount").GetInt32());
            }

            // 5. Explicit --allow-overwrite replaces existing file cleanly
            var overwriteRes = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", buildDir, "--output", fullSnap2, "--content-hashes",
                "--allow-overwrite", "--format", "json");
            Assert.True(overwriteRes.ExitCode == (int)CliExitCode.Success, overwriteRes.StdErr);

            // 6. snapshot verify on valid snapshot -> exit 0
            var verifyOk = await RunCliSubprocessAsync(
                "snapshot", "verify", "--input", fullSnap1, "--format", "json");
            Assert.True(verifyOk.ExitCode == (int)CliExitCode.Success, verifyOk.StdErr);
            using (var doc = JsonDocument.Parse(verifyOk.StdOut))
            {
                Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
                Assert.Equal(0, doc.RootElement.GetProperty("errorCount").GetInt32());
                Assert.Equal(fullId1, doc.RootElement.GetProperty("snapshotId").GetString());
            }

            // 7. snapshot verify on tampered snapshot -> non-zero exit code + structured errors
            string tamperedSnap = Path.Combine(temp.Path, "tampered.snapshot.json");
            string fullText = File.ReadAllText(fullSnap1);
            string tamperedText = fullText.Replace(fullId1, new string('0', 64), StringComparison.Ordinal);
            File.WriteAllText(tamperedSnap, tamperedText);

            var verifyTampered = await RunCliSubprocessAsync(
                "snapshot", "verify", "--input", tamperedSnap, "--format", "json");
            Assert.Equal((int)CliExitCode.RuntimeError, verifyTampered.ExitCode);
            using (var doc = JsonDocument.Parse(verifyTampered.StdOut))
            {
                Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("errorCount").GetInt32() > 0);
                Assert.Contains(
                    doc.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!),
                    err => err.Contains("SnapshotId", StringComparison.Ordinal));
            }

            // 8. snapshot verify on absolute-path snapshot -> non-zero exit code + path validation error
            string absPathSnap = Path.Combine(temp.Path, "abs-path.snapshot.json");
            string absText = fullText.Replace("\"sharedassets0.assets\"", "\"/etc/sharedassets0.assets\"", StringComparison.Ordinal);
            File.WriteAllText(absPathSnap, absText);

            var verifyAbs = await RunCliSubprocessAsync(
                "snapshot", "verify", "--input", absPathSnap, "--format", "json");
            Assert.Equal((int)CliExitCode.RuntimeError, verifyAbs.ExitCode);
            using (var doc = JsonDocument.Parse(verifyAbs.StdOut))
            {
                Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
                Assert.Contains(
                    doc.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!),
                    err => err.Contains("absolute", StringComparison.OrdinalIgnoreCase));
            }
        }

        [Fact]
        public async Task SingleFileSnapshotIncremental_RecomputesWhenExternalResourceMayChange()
        {
            using var temp = new TempDirectory();
            string inputDir = Path.Combine(temp.Path, "player-mono");
            Directory.CreateDirectory(inputDir);
            foreach (var name in new[] { "sharedassets0.assets", "sharedassets0.assets.resS", "sharedassets0.resource" })
            {
                File.Copy(UnityFixtureCorpus.File("6000.5/player-mono/" + name), Path.Combine(inputDir, name));
            }

            string inputFile = Path.Combine(inputDir, "sharedassets0.assets");
            string baselinePath = Path.Combine(temp.Path, "baseline.snapshot.json");
            string incrementalPath = Path.Combine(temp.Path, "incremental.snapshot.json");
            string fullPath = Path.Combine(temp.Path, "full.snapshot.json");

            var baselineResult = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", inputFile, "--output", baselinePath, "--content-hashes", "--format", "json");
            Assert.Equal((int)CliExitCode.Success, baselineResult.ExitCode);

            string resourcePath = Path.Combine(inputDir, "sharedassets0.assets.resS");
            byte[] resourceBytes = File.ReadAllBytes(resourcePath);
            Assert.True(resourceBytes.Length > 2048, "The fixture must contain streamed resource data for this regression.");
            resourceBytes[2048] ^= 0x5A;
            File.WriteAllBytes(resourcePath, resourceBytes);

            var incrementalResult = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", inputFile, "--output", incrementalPath, "--content-hashes",
                "--incremental", baselinePath, "--format", "json");
            Assert.True(incrementalResult.ExitCode == (int)CliExitCode.Success, incrementalResult.StdErr);

            var fullResult = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", inputFile, "--output", fullPath, "--content-hashes", "--format", "json");
            Assert.True(fullResult.ExitCode == (int)CliExitCode.Success, fullResult.StdErr);

            using var incrementalJson = JsonDocument.Parse(incrementalResult.StdOut);
            using var fullJson = JsonDocument.Parse(fullResult.StdOut);
            Assert.Equal(
                fullJson.RootElement.GetProperty("snapshotId").GetString(),
                incrementalJson.RootElement.GetProperty("snapshotId").GetString());
            var stats = incrementalJson.RootElement.GetProperty("incrementalStats");
            Assert.Equal(0, stats.GetProperty("reusedFilesCount").GetInt32());
            Assert.Equal(1, stats.GetProperty("recomputedFilesCount").GetInt32());

            var baseline = PortableBuildSnapshotBuilder.FromJson(File.ReadAllText(baselinePath));
            var full = PortableBuildSnapshotBuilder.FromJson(File.ReadAllText(fullPath));
            Assert.NotEqual(baseline.SnapshotId, full.SnapshotId);
            var baselineByKey = baseline.Assets.ToDictionary(
                static asset => (asset.RelativeFilePath, asset.SerializedFileName, asset.PathId));
            Assert.Contains(full.Assets, asset =>
                baselineByKey.TryGetValue((asset.RelativeFilePath, asset.SerializedFileName, asset.PathId), out var old)
                && !string.Equals(old.ContentHash, asset.ContentHash, StringComparison.Ordinal));
        }

        [Fact]
        public async Task Compare_BuildWithAnOpenPlayerLog_UsesOnlyAssetInputs()
        {
            using var temp = new TempDirectory();
            File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"),
                Path.Combine(temp.Path, "fixture"));
            using var playerLog = File.Open(Path.Combine(temp.Path, "Player.log"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None);

            var result = await RunCliSubprocessAsync(
                "compare", "--no-local-profiles", "--no-decompression-cache",
                "--baseline", temp.Path, "--target", temp.Path, "--format", "json");

            Assert.True(result.ExitCode == (int)CliExitCode.Success, result.StdErr);
            using var report = JsonDocument.Parse(result.StdOut);
            var summary = report.RootElement.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("unchangedFilesCount").GetInt32());
            Assert.True(summary.GetProperty("unchangedMetadataOnlyCount").GetInt32() > 0);
        }

        [Fact]
        public async Task Compare_DirectoryAndSnapshotInputs_RealUnity6000_5Lz4VsLzmaAnd2022_3Vs6000_0_AllFormats()
        {
            using var temp = new TempDirectory();
            string lz4Dir = Path.GetDirectoryName(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"))!;
            string lzmaDir = Path.GetDirectoryName(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture"))!;
            string unity2022Dir = Path.GetDirectoryName(UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"))!;
            string unity6000Dir = Path.GetDirectoryName(UnityFixtureCorpus.File("6000.0/fixture/StandaloneWindows64/lz4/fixture"))!;

            // 1. Directory-vs-directory compare on Unity 6000.5 LZ4 vs LZMA (--format json)
            var dirCompare = await RunCliSubprocessAsync(
                "compare", "--no-local-profiles", "--no-decompression-cache",
                "--baseline", lz4Dir, "--target", lzmaDir,
                "--content-hashes", "--format", "json");
            Assert.True(dirCompare.ExitCode == (int)CliExitCode.Success, dirCompare.StdErr);
            using (var doc = JsonDocument.Parse(dirCompare.StdOut))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("compare", root.GetProperty("command").GetString());
                var summary = root.GetProperty("summary");
                Assert.True(summary.GetProperty("repackagedCount").GetInt32() > 0);
                Assert.Equal(0, summary.GetProperty("addedCount").GetInt32());
                Assert.Equal(0, summary.GetProperty("removedCount").GetInt32());
                Assert.Equal(0, summary.GetProperty("modifiedCount").GetInt32());
            }

            // 2. Alias 'diff' with --only-changes --change-kind Repackaged --format jsonl
            var diffJsonl = await RunCliSubprocessAsync(
                "diff", "--no-local-profiles", "--no-decompression-cache",
                "--baseline", lz4Dir, "--target", lzmaDir,
                "--content-hashes", "--only-changes", "--change-kind", "Repackaged",
                "--format", "jsonl");
            Assert.True(diffJsonl.ExitCode == (int)CliExitCode.Success, diffJsonl.StdErr);
            var jsonlLines = SplitNonEmptyLines(diffJsonl.StdOut);
            Assert.True(jsonlLines.Length >= 2);
            int assetDiffCount = 0;
            foreach (var line in jsonlLines)
            {
                using var lineDoc = JsonDocument.Parse(line);
                if (lineDoc.RootElement.GetProperty("recordType").GetString() == "assetDiff")
                {
                    assetDiffCount++;
                    Assert.Equal("Repackaged", lineDoc.RootElement.GetProperty("data").GetProperty("changeKind").GetString());
                }
            }
            Assert.True(assetDiffCount > 0);

            // 3. CSV output to file + overwrite protection
            string csvPath = Path.Combine(temp.Path, "lz4-vs-lzma.csv");
            var diffCsv = await RunCliSubprocessAsync(
                "compare", "--no-local-profiles", "--no-decompression-cache",
                "--baseline", lz4Dir, "--target", lzmaDir,
                "--content-hashes", "--only-changes", "--format", "csv",
                "--output", csvPath);
            Assert.True(diffCsv.ExitCode == (int)CliExitCode.Success, diffCsv.StdErr);
            Assert.Equal(string.Empty, diffCsv.StdOut.Trim());
            var csvLines = File.ReadAllLines(csvPath);
            Assert.StartsWith("changeKind,confidence,type,", csvLines[0], StringComparison.Ordinal);
            Assert.True(csvLines.Length > 1);
            Assert.Contains(csvLines.Skip(1), l => l.StartsWith("Repackaged,ProvenContentHash,", StringComparison.Ordinal));

            var csvBlocked = await RunCliSubprocessAsync(
                "compare", "--no-local-profiles", "--no-decompression-cache",
                "--baseline", lz4Dir, "--target", lzmaDir,
                "--format", "csv", "--output", csvPath);
            Assert.Equal((int)CliExitCode.OverwriteOrPolicyBlocked, csvBlocked.ExitCode);

            // 4. Snapshot-vs-snapshot compare across Unity 2022.3 vs Unity 6000.0
            string snap2022 = Path.Combine(temp.Path, "unity2022.snapshot.json");
            string snap6000 = Path.Combine(temp.Path, "unity6000.snapshot.json");

            var s1 = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", unity2022Dir, "--output", snap2022, "--content-hashes");
            var s2 = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", unity6000Dir, "--output", snap6000, "--content-hashes");
            Assert.True(s1.ExitCode == (int)CliExitCode.Success, s1.StdErr);
            Assert.True(s2.ExitCode == (int)CliExitCode.Success, s2.StdErr);

            var multiGenRes = await RunCliSubprocessAsync(
                "compare", "--baseline", snap2022, "--target", snap6000, "--format", "json");
            Assert.True(multiGenRes.ExitCode == (int)CliExitCode.Success, multiGenRes.StdErr);
            using (var doc = JsonDocument.Parse(multiGenRes.StdOut))
            {
                var root = doc.RootElement;
                Assert.StartsWith("2022.3.", root.GetProperty("baselineEngineVersion").GetString(), StringComparison.Ordinal);
                Assert.StartsWith("6000.0.", root.GetProperty("targetEngineVersion").GetString(), StringComparison.Ordinal);
                Assert.True(root.GetProperty("summary").GetProperty("totalAssetDiffCount").GetInt32() > 0);
            }
        }

        [Fact]
        public async Task ManifestOut_ExitCodes_ContinueOnError_Cancellation_AndHelpContracts()
        {
            using var temp = new TempDirectory();
            string fixture6000_5 = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            string outputJson = Path.Combine(temp.Path, "deps.json");
            string manifestPath = Path.Combine(temp.Path, "run-manifest.json");

            // 1. --manifest-out roundtrip verifying input/output SHA-256 hashes & metadata
            var runRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture6000_5, "--format", "json",
                "--output", outputJson, "--manifest-out", manifestPath);
            Assert.True(runRes.ExitCode == (int)CliExitCode.Success, runRes.StdErr);
            Assert.Equal(string.Empty, runRes.StdOut.Trim());
            Assert.True(File.Exists(outputJson));
            Assert.True(File.Exists(manifestPath));

            string expectedFixtureSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(fixture6000_5)));
            string expectedOutSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(outputJson)));

            using (var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath)))
            {
                var root = manifestDoc.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("deps", root.GetProperty("command").GetString());
                Assert.Equal(0, root.GetProperty("exitCode").GetInt32());
                Assert.Equal("Success", root.GetProperty("exitCodeName").GetString());
                Assert.Equal("AssetStudio.CLI", root.GetProperty("tool").GetProperty("name").GetString());
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("tool").GetProperty("version").GetString()));
                Assert.Contains(
                    root.GetProperty("inputs").EnumerateArray(),
                    i => i.GetProperty("sha256").GetString() == expectedFixtureSha);
                Assert.Contains(
                    root.GetProperty("outputs").EnumerateArray(),
                    o => o.GetProperty("sha256").GetString() == expectedOutSha);
                Assert.True(root.GetProperty("counts").GetProperty("nodes").GetInt64() > 0);
            }

            // 2. Overwrite guard on --manifest-out -> exit 5
            var manifestBlocked = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture6000_5, "--format", "json",
                "--manifest-out", manifestPath);
            Assert.Equal((int)CliExitCode.OverwriteOrPolicyBlocked, manifestBlocked.ExitCode);

            // 3. Invalid arguments -> exit 2
            Assert.Equal((int)CliExitCode.InvalidArguments, (await RunCliSubprocessAsync("deps", "--unknown-flag")).ExitCode);
            Assert.Equal((int)CliExitCode.InvalidArguments, (await RunCliSubprocessAsync("impact", "--input", fixture6000_5)).ExitCode);
            Assert.Equal((int)CliExitCode.InvalidArguments, (await RunCliSubprocessAsync("snapshot", "unknown-sub")).ExitCode);
            Assert.Equal((int)CliExitCode.InvalidArguments, (await RunCliSubprocessAsync("compare", "--baseline", fixture6000_5)).ExitCode);
            Assert.Equal((int)CliExitCode.InvalidArguments, (await RunCliSubprocessAsync("compare", "--baseline", fixture6000_5, "--target", fixture6000_5, "--continue-on-error")).ExitCode);

            // 4. Input not found -> exit 3
            string missingPath = Path.Combine(temp.Path, "does-not-exist.bundle");
            Assert.Equal((int)CliExitCode.InputNotFound, (await RunCliSubprocessAsync("deps", "--no-local-profiles", "--input", missingPath)).ExitCode);
            Assert.Equal((int)CliExitCode.InputNotFound, (await RunCliSubprocessAsync("snapshot", "verify", "--input", missingPath)).ExitCode);
            Assert.Equal((int)CliExitCode.InputNotFound, (await RunCliSubprocessAsync("compare", "--baseline", missingPath, "--target", fixture6000_5)).ExitCode);

            // 5. Partial failure with --continue-on-error -> exit 4, partial JSON on stdout, diagnostics on stderr & manifest
            string corruptFile = Path.Combine(temp.Path, "corrupt.assets");
            File.WriteAllBytes(corruptFile, Encoding.ASCII.GetBytes("NOT_A_UNITY_FILE_CORRUPTED"));
            string partialManifest = Path.Combine(temp.Path, "partial-manifest.json");

            var partialRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", fixture6000_5, "--input", missingPath, "--input", corruptFile,
                "--continue-on-error", "--format", "json", "--manifest-out", partialManifest);

            Assert.Equal((int)CliExitCode.PartialFailure, partialRes.ExitCode);
            Assert.Contains("Error:", partialRes.StdErr, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(partialRes.StdOut))
            {
                Assert.Equal("Partial", doc.RootElement.GetProperty("status").GetString());
                Assert.True(doc.RootElement.GetProperty("summary").GetProperty("nodeCount").GetInt32() > 0);
                Assert.Equal(2, doc.RootElement.GetProperty("summary").GetProperty("failedInputCount").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("diagnostics").GetArrayLength());
            }
            using (var pManifest = JsonDocument.Parse(File.ReadAllText(partialManifest)))
            {
                Assert.Equal(4, pManifest.RootElement.GetProperty("exitCode").GetInt32());
                Assert.Equal("PartialFailure", pManifest.RootElement.GetProperty("exitCodeName").GetString());
            }

            // 6. Help output: global --help and per-command --help
            var globalHelp = await RunCliSubprocessAsync("--help");
            Assert.Equal((int)CliExitCode.Success, globalHelp.ExitCode);
            Assert.Equal(string.Empty, globalHelp.StdErr);
            Assert.Contains("deps", globalHelp.StdOut, StringComparison.Ordinal);
            Assert.Contains("impact", globalHelp.StdOut, StringComparison.Ordinal);
            Assert.Contains("snapshot create", globalHelp.StdOut, StringComparison.Ordinal);
            Assert.Contains("snapshot verify", globalHelp.StdOut, StringComparison.Ordinal);
            Assert.Contains("compare|diff", globalHelp.StdOut, StringComparison.Ordinal);
            Assert.Contains("OverwriteOrPolicyBlocked", globalHelp.StdOut, StringComparison.Ordinal);

            foreach (var helpArgs in new[]
            {
                new[] { "deps", "--help" },
                new[] { "impact", "--help" },
                new[] { "snapshot", "--help" },
                new[] { "snapshot", "create", "--help" },
                new[] { "snapshot", "verify", "--help" },
                new[] { "compare", "--help" },
                new[] { "diff", "--help" }
            })
            {
                var cmdHelp = await RunCliSubprocessAsync(helpArgs);
                Assert.Equal((int)CliExitCode.Success, cmdHelp.ExitCode);
                Assert.Equal(string.Empty, cmdHelp.StdErr);
                Assert.Contains("Standardized exit codes", cmdHelp.StdOut, StringComparison.Ordinal);
            }

            // 7. Cancellation token contract -> exit 130
            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            using (var swOut = new StringWriter())
            using (var swErr = new StringWriter())
            {
                int cancelExit = CliRunner.Run(
                    new[] { "deps", "--no-local-profiles", "--no-decompression-cache", "--input", fixture6000_5, "--format", "json" },
                    swOut,
                    swErr,
                    cancelledCts.Token);
                Assert.Equal((int)CliExitCode.Cancelled, cancelExit);
            }

            // 8. Verify headless isolation: AssetStudio.CLI references zero Avalonia GUI assemblies
            var cliRefs = typeof(CliRunner).Assembly.GetReferencedAssemblies();
            Assert.DoesNotContain(cliRefs, r => r.Name != null && r.Name.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task SingleFileSnapshotsCompare_ForceAlias_AndDirectoryCorruptFileContinueOnError()
        {
            using var temp = new TempDirectory();
            string lz4File = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            string lzmaFile = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture");

            // 1. Single-file snapshot create + --force overwrite alias + snapshot verify summary
            string singleSnap = Path.Combine(temp.Path, "single.snapshot.json");
            var createRes = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", lz4File, "--output", singleSnap, "--content-hashes");
            Assert.True(createRes.ExitCode == (int)CliExitCode.Success, createRes.StdErr);
            Assert.Contains("SnapshotId:", createRes.StdOut, StringComparison.Ordinal);

            var forceRes = await RunCliSubprocessAsync(
                "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
                "--input", lz4File, "--output", singleSnap, "--content-hashes", "--force");
            Assert.True(forceRes.ExitCode == (int)CliExitCode.Success, forceRes.StdErr);

            var verifySummary = await RunCliSubprocessAsync("snapshot", "verify", "--input", singleSnap, "--format", "summary");
            Assert.True(verifySummary.ExitCode == (int)CliExitCode.Success, verifySummary.StdErr);
            Assert.Contains("VALID", verifySummary.StdOut, StringComparison.Ordinal);

            // 2. Single-file vs single-file compare
            var fileCompare = await RunCliSubprocessAsync(
                "compare", "--no-local-profiles", "--no-decompression-cache",
                "--baseline", lz4File, "--target", lzmaFile, "--content-hashes", "--format", "json");
            Assert.True(fileCompare.ExitCode == (int)CliExitCode.Success, fileCompare.StdErr);
            using (var doc = JsonDocument.Parse(fileCompare.StdOut))
            {
                Assert.True(doc.RootElement.GetProperty("summary").GetProperty("repackagedCount").GetInt32() > 0);
            }

            // 3. Single directory with a valid bundle AND a truncated corrupt UnityFS bundle:
            //    fails without --continue-on-error, returns partial results + exit 4 with --continue-on-error!
            string mixedDir = Path.Combine(temp.Path, "mixed-dir");
            Directory.CreateDirectory(mixedDir);
            File.Copy(lz4File, Path.Combine(mixedDir, "healthy.bundle"));
            // Truncated UnityFS header triggers a real read/decompress failure inside AssetsManager.LoadFolder
            byte[] truncatedBundle = File.ReadAllBytes(lz4File).Take(64).ToArray();
            File.WriteAllBytes(Path.Combine(mixedDir, "broken.bundle"), truncatedBundle);

            var strictDirRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", mixedDir, "--format", "json");
            Assert.Equal((int)CliExitCode.RuntimeError, strictDirRes.ExitCode);

            var partialDirRes = await RunCliSubprocessAsync(
                "deps", "--no-local-profiles", "--no-decompression-cache",
                "--input", mixedDir, "--continue-on-error", "--format", "json");
            Assert.Equal((int)CliExitCode.PartialFailure, partialDirRes.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(partialDirRes.StdErr));
            using (var doc = JsonDocument.Parse(partialDirRes.StdOut))
            {
                Assert.Equal("Partial", doc.RootElement.GetProperty("status").GetString());
                Assert.True(doc.RootElement.GetProperty("summary").GetProperty("nodeCount").GetInt32() > 0);
                Assert.True(doc.RootElement.GetProperty("summary").GetProperty("failedInputCount").GetInt32() >= 1);
            }
        }

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliSubprocessAsync(params string[] args)
        {
            string exeName = OperatingSystem.IsWindows() ? "AssetStudio.CLI.exe" : "AssetStudio.CLI";
            string exePath = Path.Combine(AppContext.BaseDirectory, exeName);
            string dllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.CLI.dll");

            ProcessStartInfo start;
            if (File.Exists(exePath))
            {
                start = new ProcessStartInfo(exePath);
            }
            else
            {
                Assert.True(File.Exists(dllPath), $"AssetStudio.CLI executable not found at '{exePath}' or '{dllPath}'.");
                start = new ProcessStartInfo("dotnet");
                start.ArgumentList.Add(dllPath);
            }

            start.UseShellExecute = false;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.CreateNoWindow = true;
            start.StandardOutputEncoding = Encoding.UTF8;
            start.StandardErrorEncoding = Encoding.UTF8;

            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start '{start.FileName}'.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await process.WaitForExitAsync(timeoutCts.Token);

            return (process.ExitCode, await stdoutTask, await stderrTask);
        }

        private static string[] SplitNonEmptyLines(string text) =>
            text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

        private sealed record SyntheticObj(long PathId, int ClassId, byte[] Payload);

        private static byte[] BuildSyntheticSerializedFile(
            IReadOnlyList<SyntheticObj> objects,
            IReadOnlyList<string>? externals = null)
        {
            const int headerSize = 48;
            var typeSpecs = new List<int>();
            var objTypeIndices = new int[objects.Count];

            for (int i = 0; i < objects.Count; i++)
            {
                int idx = typeSpecs.IndexOf(objects[i].ClassId);
                if (idx < 0)
                {
                    idx = typeSpecs.Count;
                    typeSpecs.Add(objects[i].ClassId);
                }
                objTypeIndices[i] = idx;
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);

            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("2022.3.42f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // enableTypeTree

            bw.Write(typeSpecs.Count);
            for (int t = 0; t < typeSpecs.Count; t++)
            {
                bw.Write(typeSpecs[t]);
                bw.Write(false);
                bw.Write((short)-1);
                bw.Write(new byte[16]);
            }

            bw.Write(objects.Count);
            long dataStart = 0;
            for (int i = 0; i < objects.Count; i++)
            {
                Align4(bw, ms);
                bw.Write(objects[i].PathId);
                bw.Write(dataStart);
                bw.Write((uint)objects[i].Payload.Length);
                bw.Write(objTypeIndices[i]);
                dataStart += (objects[i].Payload.Length + 7) & ~7;
            }

            bw.Write(0); // m_ScriptTypes

            int extCount = externals?.Count ?? 0;
            bw.Write(extCount);
            for (int e = 0; e < extCount; e++)
            {
                bw.Write((byte)0);
                bw.Write(new byte[16]);
                bw.Write(0);
                bw.Write(Encoding.UTF8.GetBytes(externals![e]));
                bw.Write((byte)0);
            }

            bw.Write(0); // m_RefTypes
            bw.Write((byte)0); // userInformation

            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0)
            {
                bw.Write((byte)0);
            }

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
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), (uint)SerializedFileFormatVersion.LargeFilesSupport);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;
        }

        private static byte[] EncodeMinimalTexture2D(string name)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WriteAlignedString(bw, ms, name);
            bw.Write(0);
            bw.Write(false);
            bw.Write(false);
            Align4(bw, ms);
            bw.Write(2);
            bw.Write(2);
            bw.Write(16);
            bw.Write(0);
            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1);
            bw.Write(false);
            bw.Write(false);
            bw.Write(false);
            Align4(bw, ms);
            WriteAlignedString(bw, ms, string.Empty);
            bw.Write(false);
            Align4(bw, ms);
            bw.Write(0);
            bw.Write(1);
            bw.Write(2);
            bw.Write(0);
            bw.Write(1);
            bw.Write(0f);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(1);
            bw.Write(0);
            bw.Write(16);
            bw.Write(new byte[16]);
            bw.Write(0UL);
            bw.Write(0U);
            WriteAlignedString(bw, ms, string.Empty);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeMinimalMaterial(string name, IReadOnlyList<(string Key, int FileId, long PathId)> texEnvs)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WriteAlignedString(bw, ms, name);
            WritePPtr(bw, 0, 0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0U);
            bw.Write(false);
            bw.Write(false);
            Align4(bw, ms);
            bw.Write(2000);
            bw.Write(0);
            bw.Write(0);
            bw.Write(texEnvs.Count);
            for (int i = 0; i < texEnvs.Count; i++)
            {
                WriteAlignedString(bw, ms, texEnvs[i].Key);
                WritePPtr(bw, texEnvs[i].FileId, texEnvs[i].PathId);
                bw.Write(1f); bw.Write(1f);
                bw.Write(0f); bw.Write(0f);
            }
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeMinimalMeshRenderer(long gameObjectPathId, IReadOnlyList<long> materialPathIds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WritePPtr(bw, 0, gameObjectPathId);
            bw.Write(true);
            bw.Write((byte)1);
            bw.Write((byte)1);
            bw.Write((byte)1);
            bw.Write((byte)0);
            bw.Write((byte)1);
            bw.Write((byte)1);
            bw.Write((byte)1);
            bw.Write((byte)0);
            bw.Write((byte)0);
            Align4(bw, ms);
            bw.Write(1U);
            bw.Write(0);
            bw.Write((ushort)0xFFFF);
            bw.Write((ushort)0xFFFF);
            bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(materialPathIds.Count);
            for (int i = 0; i < materialPathIds.Count; i++)
            {
                WritePPtr(bw, 0, materialPathIds[i]);
            }
            bw.Write((ushort)0); bw.Write((ushort)0);
            WritePPtr(bw, 0, 0);
            WritePPtr(bw, 0, 0);
            WritePPtr(bw, 0, 0);
            bw.Write(0U);
            bw.Write((short)0);
            bw.Write((short)0);
            WritePPtr(bw, 0, 0);
            WritePPtr(bw, 0, 0);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeGameObject(string name, IReadOnlyList<long> componentPathIds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(componentPathIds.Count);
            for (int i = 0; i < componentPathIds.Count; i++)
            {
                WritePPtr(bw, 0, componentPathIds[i]);
            }
            bw.Write(0);
            WriteAlignedString(bw, ms, name);
            bw.Write((ushort)0);
            bw.Write(true);
            Align4(bw, ms);
            bw.Flush();
            return ms.ToArray();
        }

        private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
        {
            bw.Write(fileId);
            bw.Write(pathId);
        }

        private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
        {
            var raw = Encoding.UTF8.GetBytes(value);
            bw.Write(raw.Length);
            bw.Write(raw);
            Align4(bw, ms);
        }

        private static void Align4(BinaryWriter bw, MemoryStream ms)
        {
            while (ms.Position % 4 != 0)
            {
                bw.Write((byte)0);
            }
        }

        private sealed class TempDirectory : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "AssetStudio_CliStructured_" + Guid.NewGuid().ToString("N"));

            public TempDirectory()
            {
                Directory.CreateDirectory(Path);
            }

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

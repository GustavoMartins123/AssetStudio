#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.CLI;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Profiles;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class CliRecipesProfilesPluginsTests
{
    private sealed record BenchmarkRow(
        long PathId,
        string Type,
        int ClassId,
        string Name,
        string Container,
        string SourceFile,
        long ByteSize,
        string UnityVersion);

    [Fact]
    public void StreamingNdjsonWriter_50000Records_OutperformsBufferedSerializationInMemoryAndRetainsNearZeroHeap()
    {
        const int recordCount = 50_000;

        // Warmup JIT for both paths so timing and allocation measurements are stable.
        RunBufferedBaseline(500);
        RunStreamingAfter(500);

        // Measure baseline: materializing all rows into a List<> and serializing via JsonSerializer.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long beforeHeapStart = GC.GetTotalMemory(forceFullCollection: true);
        long beforeAllocStart = GC.GetAllocatedBytesForCurrentThread();
        var swBefore = Stopwatch.StartNew();

        (long beforeBytes, long beforePeakHeap, long beforeRetainedHeap) = RunBufferedBaseline(recordCount);

        swBefore.Stop();
        long beforeAllocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAllocStart;
        long beforePeakDelta = Math.Max(0L, beforePeakHeap - beforeHeapStart);
        long beforeRetainedDelta = Math.Max(0L, beforeRetainedHeap - beforeHeapStart);

        // Measure streaming: O(1)-memory CliNdjsonWriter directly to a counting Stream.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long afterHeapStart = GC.GetTotalMemory(forceFullCollection: true);
        long afterAllocStart = GC.GetAllocatedBytesForCurrentThread();
        var swAfter = Stopwatch.StartNew();

        (long afterBytes, long afterRecords, long afterPeakHeap, long afterRetainedHeap) = RunStreamingAfter(recordCount);

        swAfter.Stop();
        long afterAllocBytes = GC.GetAllocatedBytesForCurrentThread() - afterAllocStart;
        long afterPeakDelta = Math.Max(0L, afterPeakHeap - afterHeapStart);
        long afterRetainedDelta = Math.Max(0L, afterRetainedHeap - afterHeapStart);

        Assert.Equal(recordCount + 1, afterRecords);
        Assert.True(beforeBytes > 1_000_000);
        Assert.True(afterBytes > 1_000_000);

        // Streaming writer must allocate significantly less memory than materializing a 50k list + full JSON string.
        Assert.True(
            afterAllocBytes < beforeAllocBytes,
            $"Expected streaming allocation ({afterAllocBytes} B) < buffered allocation ({beforeAllocBytes} B).");
        Assert.True(
            afterRetainedDelta < beforeRetainedDelta / 10,
            $"Expected streaming retained heap ({afterRetainedDelta} B) << buffered retained heap ({beforeRetainedDelta} B).");

        // Persist benchmark telemetry under gitignored scratch/benchmarks/cli-ndjson/.
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string scratchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "cli-ndjson");
        Directory.CreateDirectory(scratchDir);
        string benchJsonPath = Path.Combine(scratchDir, "ndjson-50k-benchmark.json");

        double beforeRecPerSec = recordCount / Math.Max(0.001, swBefore.Elapsed.TotalSeconds);
        double afterRecPerSec = recordCount / Math.Max(0.001, swAfter.Elapsed.TotalSeconds);
        double allocReductionPct = beforeAllocBytes > 0
            ? (1.0 - (double)afterAllocBytes / beforeAllocBytes) * 100.0
            : 0.0;
        double peakReductionPct = beforePeakDelta > 0
            ? (1.0 - (double)afterPeakDelta / beforePeakDelta) * 100.0
            : 0.0;
        double retainedReductionPct = beforeRetainedDelta > 0
            ? (1.0 - (double)afterRetainedDelta / beforeRetainedDelta) * 100.0
            : 0.0;

        var report = new
        {
            timestampUtc = DateTimeOffset.UtcNow,
            recordCount,
            before = new
            {
                mode = "BufferedListAndJsonSerialize",
                elapsedMs = Math.Round(swBefore.Elapsed.TotalMilliseconds, 2),
                recordsPerSecond = Math.Round(beforeRecPerSec, 1),
                allocatedBytes = beforeAllocBytes,
                peakManagedHeapDeltaBytes = beforePeakDelta,
                retainedManagedHeapDeltaBytes = beforeRetainedDelta,
                outputBytes = beforeBytes
            },
            after = new
            {
                mode = "StreamingCliNdjsonWriter",
                elapsedMs = Math.Round(swAfter.Elapsed.TotalMilliseconds, 2),
                recordsPerSecond = Math.Round(afterRecPerSec, 1),
                allocatedBytes = afterAllocBytes,
                peakManagedHeapDeltaBytes = afterPeakDelta,
                retainedManagedHeapDeltaBytes = afterRetainedDelta,
                outputBytes = afterBytes,
                linesWritten = afterRecords
            },
            delta = new
            {
                allocatedBytesReductionPercent = Math.Round(allocReductionPct, 2),
                peakHeapDeltaReductionPercent = Math.Round(peakReductionPct, 2),
                retainedHeapDeltaReductionPercent = Math.Round(retainedReductionPct, 2)
            }
        };

        File.WriteAllText(
            benchJsonPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    [Fact]
    public void HeadlessCommands_NdjsonParityAndExitCodes_AcrossListDepsImpactSnapshotAndCompare()
    {
        using var sandbox = new TempSandbox();
        string fixture6000 = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        string fixture2022 = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");

        // 1. list --format json vs --format ndjson
        (int listJsonExit, string listJsonOut, string listJsonErr) = RunCli(
            "list", "--no-local-profiles", "--no-decompression-cache", fixture6000, "--format", "json");
        Assert.Equal((int)CliExitCode.Success, listJsonExit);
        Assert.Equal(string.Empty, listJsonErr.Trim());

        int expectedAssetCount;
        using (var doc = JsonDocument.Parse(listJsonOut))
        {
            expectedAssetCount = doc.RootElement.GetProperty("count").GetInt32();
        }
        Assert.True(expectedAssetCount > 5);

        (int listNdExit, string listNdOut, string listNdErr) = RunCli(
            "list", "--no-local-profiles", "--no-decompression-cache", fixture6000, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, listNdExit);
        Assert.Equal(string.Empty, listNdErr.Trim());

        string[] listLines = AssertValidNdjsonEnvelopeStream(listNdOut, "list", expectedExitCode: 0);
        int streamedAssetCount = listLines.Count(l => ReadRecordType(l) == "asset");
        Assert.Equal(expectedAssetCount, streamedAssetCount);

        // 2. deps --format json vs --format ndjson
        (int depsJsonExit, string depsJsonOut, _) = RunCli(
            "deps", "--no-local-profiles", "--no-decompression-cache", "--input", fixture6000, "--format", "json");
        Assert.Equal((int)CliExitCode.Success, depsJsonExit);

        int expectedNodes;
        int expectedEdges;
        string targetKey;
        using (var doc = JsonDocument.Parse(depsJsonOut))
        {
            expectedNodes = doc.RootElement.GetProperty("nodes").GetArrayLength();
            expectedEdges = doc.RootElement.GetProperty("edges").GetArrayLength();
            targetKey = doc.RootElement.GetProperty("nodes")[0].GetProperty("key").GetString()!;
        }

        string depsNdFile = Path.Combine(sandbox.RootPath, "deps.ndjson");
        (int depsNdExit, string depsNdStdout, _) = RunCli(
            "deps", "--no-local-profiles", "--no-decompression-cache",
            "--input", fixture6000, "--format", "ndjson", "--output", depsNdFile);
        Assert.Equal((int)CliExitCode.Success, depsNdExit);
        Assert.Equal(string.Empty, depsNdStdout.Trim());

        string[] depsLines = AssertValidNdjsonEnvelopeStream(File.ReadAllText(depsNdFile, Encoding.UTF8), "deps", expectedExitCode: 0);
        Assert.Equal(expectedNodes, depsLines.Count(l => ReadRecordType(l) == "node"));
        Assert.Equal(expectedEdges, depsLines.Count(l => ReadRecordType(l) == "edge"));

        // Overwrite protection check -> exit code 5
        (int depsOverwriteExit, _, _) = RunCli(
            "deps", "--no-local-profiles", "--no-decompression-cache",
            "--input", fixture6000, "--format", "ndjson", "--output", depsNdFile);
        Assert.Equal((int)CliExitCode.OverwriteOrPolicyBlocked, depsOverwriteExit);

        // 3. impact --format ndjson
        (int impactNdExit, string impactNdOut, _) = RunCli(
            "impact", "--no-local-profiles", "--no-decompression-cache",
            "--input", fixture6000, "--target", targetKey, "--operation", "modify", "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, impactNdExit);
        string[] impactLines = AssertValidNdjsonEnvelopeStream(impactNdOut, "impact", expectedExitCode: 0);
        Assert.Contains(impactLines, l => ReadRecordType(l) == "target");

        // 4. snapshot create & verify --format ndjson
        string snapA = Path.Combine(sandbox.RootPath, "snap-6000.json");
        string snapB = Path.Combine(sandbox.RootPath, "snap-2022.json");

        (int snapCreateExit, string snapCreateNd, _) = RunCli(
            "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
            "--input", fixture6000, "--output", snapA, "--content-hashes", "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, snapCreateExit);
        string[] snapCreateLines = AssertValidNdjsonEnvelopeStream(snapCreateNd, "snapshot create", expectedExitCode: 0);
        Assert.Contains(snapCreateLines, l => ReadRecordType(l) == "file");
        Assert.Contains(snapCreateLines, l => ReadRecordType(l) == "asset");

        (int snapBExit, _, _) = RunCli(
            "snapshot", "create", "--no-local-profiles", "--no-decompression-cache",
            "--input", fixture2022, "--output", snapB, "--content-hashes", "--format", "json");
        Assert.Equal((int)CliExitCode.Success, snapBExit);

        (int snapVerifyExit, string snapVerifyNd, _) = RunCli(
            "snapshot", "verify", "--input", snapA, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, snapVerifyExit);
        AssertValidNdjsonEnvelopeStream(snapVerifyNd, "snapshot verify", expectedExitCode: 0);

        // 5. compare & diff --format ndjson
        (int cmpExit, string cmpNd, _) = RunCli(
            "diff", "--no-local-profiles", "--no-decompression-cache",
            "--baseline", snapA, "--target", snapB, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, cmpExit);
        string[] cmpLines = AssertValidNdjsonEnvelopeStream(cmpNd, "compare", expectedExitCode: 0);
        Assert.Contains(cmpLines, l => ReadRecordType(l) == "fileDiff");
        Assert.Contains(cmpLines, l => ReadRecordType(l) == "assetDiff");

        // Missing input -> standardized InputNotFound exit code (3)
        (int missingExit, _, _) = RunCli(
            "deps", "--no-local-profiles", "--no-decompression-cache",
            "--input", Path.Combine(sandbox.RootPath, "does-not-exist.bundle"), "--format", "ndjson");
        Assert.Equal((int)CliExitCode.InputNotFound, missingExit);
    }

    [Fact]
    public void RecipeRunner_ValidateDryRunExecuteAndDeterministicResume_OnRealUnityFixtures()
    {
        using var sandbox = new TempSandbox();
        string workDir = sandbox.RootPath;

        // Copy real Unity fixtures into sandbox so we can verify deterministic resume AND tamper re-execution.
        string inputDir = Path.Combine(workDir, "inputs");
        Directory.CreateDirectory(inputDir);
        string bundleA = Path.Combine(inputDir, "fixture-a.bundle");
        string bundleB = Path.Combine(inputDir, "fixture-b.bundle");
        File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), bundleA);
        File.Copy(UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"), bundleB);

        var recipe = new CliRecipeDocument
        {
            SchemaVersion = CliRecipeDocument.CurrentSchemaVersion,
            Id = "ci.fixture.audit",
            Name = "Fixture Audit Pipeline",
            Description = "Validates multi-step list, deps, snapshot, verify, compare, and mod-simulate pipeline.",
            Steps = new List<CliRecipeStep>
            {
                new()
                {
                    Id = "step-list",
                    Action = "list",
                    Inputs = new List<string> { "inputs/fixture-a.bundle" },
                    Outputs = new List<string> { "out/assets.ndjson" },
                    Options = new Dictionary<string, string> { ["format"] = "ndjson" }
                },
                new()
                {
                    Id = "step-deps",
                    Action = "deps",
                    DependsOn = new List<string> { "step-list" },
                    Inputs = new List<string> { "inputs/fixture-a.bundle" },
                    Outputs = new List<string> { "out/deps.ndjson" },
                    Options = new Dictionary<string, string> { ["format"] = "ndjson" }
                },
                new()
                {
                    Id = "step-snap-a",
                    Action = "snapshot",
                    Inputs = new List<string> { "inputs/fixture-a.bundle" },
                    Outputs = new List<string> { "out/snap-a.json" },
                    Options = new Dictionary<string, string> { ["subcommand"] = "create", ["contentHashes"] = "true" }
                },
                new()
                {
                    Id = "step-snap-b",
                    Action = "snapshot",
                    Inputs = new List<string> { "inputs/fixture-b.bundle" },
                    Outputs = new List<string> { "out/snap-b.json" },
                    Options = new Dictionary<string, string> { ["subcommand"] = "create", ["contentHashes"] = "true" }
                },
                new()
                {
                    Id = "step-verify-a",
                    Action = "validate",
                    DependsOn = new List<string> { "step-snap-a" },
                    Inputs = new List<string> { "out/snap-a.json" },
                    Outputs = new List<string> { "out/verify-a.json" },
                    Options = new Dictionary<string, string> { ["kind"] = "snapshot", ["format"] = "json" }
                },
                new()
                {
                    Id = "step-compare",
                    Action = "compare",
                    DependsOn = new List<string> { "step-snap-a", "step-snap-b" },
                    Inputs = new List<string> { "out/snap-a.json", "out/snap-b.json" },
                    Outputs = new List<string> { "out/compare.ndjson" },
                    Options = new Dictionary<string, string> { ["format"] = "ndjson" }
                },
                new()
                {
                    Id = "step-probe",
                    Action = "mod-simulate",
                    DependsOn = new List<string> { "step-verify-a" },
                    Inputs = new List<string> { "inputs/fixture-a.bundle" },
                    Outputs = new List<string> { "out/probe.json" },
                    Options = new Dictionary<string, string> { ["mode"] = "probe", ["format"] = "json" }
                }
            }
        };

        string recipePath = Path.Combine(workDir, "pipeline.recipe.json");
        File.WriteAllText(recipePath, recipe.ToJson(), new UTF8Encoding(false));

        // 1. recipe validate (JSON + NDJSON)
        (int valExit, string valJson, string valErr) = RunCli("recipe", "validate", recipePath, "--format", "json");
        Assert.Equal((int)CliExitCode.Success, valExit);
        Assert.Equal(string.Empty, valErr.Trim());
        using (var doc = JsonDocument.Parse(valJson))
        {
            Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
            Assert.Equal(7, doc.RootElement.GetProperty("executionOrder").GetArrayLength());
        }

        (int valNdExit, string valNd, _) = RunCli("recipe", "validate", recipePath, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, valNdExit);
        AssertValidNdjsonEnvelopeStream(valNd, "recipe validate", expectedExitCode: 0);

        // 2. recipe run --dry-run must NOT mutate disk (no out/ dir and no manifest written)
        string manifestPath = Path.Combine(workDir, "run-manifest.json");
        (int dryExit, string dryJson, _) = RunCli(
            "recipe", "run", recipePath, "--dry-run", "--manifest", manifestPath, "--format", "json");
        Assert.Equal((int)CliExitCode.Success, dryExit);
        Assert.False(Directory.Exists(Path.Combine(workDir, "out")));
        Assert.False(File.Exists(manifestPath));
        using (var doc = JsonDocument.Parse(dryJson))
        {
            Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(7, doc.RootElement.GetProperty("plannedSteps").GetInt32());
        }

        // 3. Full recipe run with NDJSON streaming and manifest output
        (int runExit, string runNd, string runErr) = RunCli(
            "recipe", "run", recipePath, "--manifest", manifestPath, "--format", "ndjson");
        Assert.True(runExit == (int)CliExitCode.Success, runErr);
        string[] runLines = AssertValidNdjsonEnvelopeStream(runNd, "recipe run", expectedExitCode: 0);
        Assert.Equal(7, runLines.Count(l => ReadRecordType(l) == "step"));
        Assert.True(File.Exists(manifestPath));

        CliRecipeRunManifest firstManifest = CliRecipeRunManifest.FromJson(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.Equal(7, firstManifest.SucceededSteps);
        Assert.Equal(0, firstManifest.SkippedResumedSteps);
        Assert.All(firstManifest.Steps, s =>
        {
            Assert.Equal(CliRecipeStepStatus.Succeeded, s.Status);
            Assert.False(string.IsNullOrWhiteSpace(s.StepDefinitionSha256));
            Assert.NotEmpty(s.InputHashes);
            Assert.NotEmpty(s.OutputHashes);
            Assert.True(s.ManagedMemoryBeforeBytes > 0);
            Assert.True(s.ManagedMemoryAfterBytes > 0);
        });

        // 4. Deterministic resume with untouched inputs/outputs -> ALL 7 steps SkippedResumed
        string manifest2Path = Path.Combine(workDir, "run-manifest-2.json");
        (int resumeExit, string resumeJson, string resumeErr) = RunCli(
            "recipe", "run", recipePath, "--resume", manifestPath, "--manifest", manifest2Path, "--format", "json");
        Assert.True(resumeExit == (int)CliExitCode.Success, resumeErr);

        CliRecipeRunManifest secondManifest = CliRecipeRunManifest.FromJson(resumeJson);
        Assert.Equal(0, secondManifest.SucceededSteps);
        Assert.Equal(7, secondManifest.SkippedResumedSteps);
        Assert.All(secondManifest.Steps, s =>
        {
            Assert.Equal(CliRecipeStepStatus.SkippedResumed, s.Status);
            Assert.True(s.ResumedFromManifest);
            Assert.Equal("resumed-exact-sha256-match", s.ResumeReason);
        });

        // 5. Tamper with bundleB (replace with 6000.5 copy so input SHA-256 changes for step-snap-b only).
        File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), bundleB, overwrite: true);

        string manifest3Path = Path.Combine(workDir, "run-manifest-3.json");
        (int tamperResumeExit, string tamperResumeJson, string tamperResumeErr) = RunCli(
            "recipe", "run", recipePath, "--resume", manifest2Path, "--manifest", manifest3Path, "--format", "json");
        Assert.True(tamperResumeExit == (int)CliExitCode.Success, tamperResumeErr);

        CliRecipeRunManifest thirdManifest = CliRecipeRunManifest.FromJson(tamperResumeJson);
        var byId = thirdManifest.Steps.ToDictionary(static s => s.StepId, StringComparer.Ordinal);

        // Steps depending only on untouched bundleA remain deterministically skipped.
        Assert.Equal(CliRecipeStepStatus.SkippedResumed, byId["step-list"].Status);
        Assert.Equal(CliRecipeStepStatus.SkippedResumed, byId["step-deps"].Status);
        Assert.Equal(CliRecipeStepStatus.SkippedResumed, byId["step-snap-a"].Status);
        Assert.Equal(CliRecipeStepStatus.SkippedResumed, byId["step-verify-a"].Status);
        Assert.Equal(CliRecipeStepStatus.SkippedResumed, byId["step-probe"].Status);

        // step-snap-b detects tampered input SHA-256 and re-runs; step-compare detects updated snap-b.json and re-runs.
        Assert.Equal(CliRecipeStepStatus.Succeeded, byId["step-snap-b"].Status);
        Assert.Equal("input-hash-mismatch", byId["step-snap-b"].ResumeReason);
        Assert.Equal(CliRecipeStepStatus.Succeeded, byId["step-compare"].Status);
        Assert.Equal("input-hash-mismatch", byId["step-compare"].ResumeReason);

        // 6. Fail-closed schema validation: cycle and path traversal are rejected.
        var badRecipe = new CliRecipeDocument
        {
            SchemaVersion = 1,
            Id = "ci.invalid.recipe",
            Name = "Invalid Recipe",
            Steps = new List<CliRecipeStep>
            {
                new()
                {
                    Id = "a",
                    Action = "list",
                    DependsOn = new List<string> { "b" },
                    Inputs = new List<string> { "../escape.bundle" },
                    Outputs = new List<string> { "../escape.ndjson" }
                },
                new()
                {
                    Id = "b",
                    Action = "list",
                    DependsOn = new List<string> { "a" },
                    Inputs = new List<string> { "inputs/fixture-a.bundle" }
                }
            }
        };
        string badRecipePath = Path.Combine(workDir, "bad.recipe.json");
        File.WriteAllText(badRecipePath, badRecipe.ToJson(), new UTF8Encoding(false));

        (int badValExit, string badValJson, _) = RunCli("recipe", "validate", badRecipePath, "--format", "json");
        Assert.Equal((int)CliExitCode.RuntimeError, badValExit);
        using (var doc = JsonDocument.Parse(badValJson))
        {
            Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
            string[] codes = doc.RootElement.GetProperty("diagnostics").EnumerateArray()
                .Select(d => d.GetProperty("code").GetString()!)
                .ToArray();
            Assert.Contains("RECIPE_DEPENDENCY_CYCLE", codes);
            Assert.Contains("RECIPE_UNSAFE_INPUT_PATH", codes);
            Assert.Contains("RECIPE_UNSAFE_OUTPUT_PATH", codes);
        }
    }

    [Fact]
    public void ExternalVariantProfiles_SecurityValidationAndStreamingRoundTripProbe_OnRealUnityBundle()
    {
        using var sandbox = new TempSandbox();
        string profilesDir = Path.Combine(sandbox.RootPath, "profiles");
        Directory.CreateDirectory(profilesDir);

        // 1. Prepare a real UnityFS bundle and create a synthetic obfuscated copy with:
        //    - 16-byte arbitrary prefix (offsetShift = 16)
        //    - repeating 4-byte XOR key (A5 5A 3C C3)
        //    - leading 64-byte raw HeaderMask applied post-cipher (so we mask first, then XOR, then prepend 16B)
        string realBundlePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        byte[] originalBytes = File.ReadAllBytes(realBundlePath);
        byte[] xorKey = { 0xA5, 0x5A, 0x3C, 0xC3 };
        byte[] headerMask = new byte[64];
        for (int i = 0; i < headerMask.Length; i++)
        {
            headerMask[i] = (byte)((i * 37 + 19) & 0xFF);
        }

        byte[] obfuscatedPayload = (byte[])originalBytes.Clone();
        // Forward obfuscation order (reverse of decryption order):
        // Decryption does: offsetShift -> XOR -> post-cipher HeaderMask
        // So encryption does: HeaderMask -> XOR -> prepend 16B prefix
        int maskLen = Math.Min(headerMask.Length, obfuscatedPayload.Length);
        for (int i = 0; i < maskLen; i++)
        {
            obfuscatedPayload[i] ^= headerMask[i];
        }
        UnityHeaderProbe.XorBytesRepeating(obfuscatedPayload, 0, xorKey);

        byte[] prefix = Encoding.ASCII.GetBytes("SYNTH_WRAP_0001!");
        byte[] maskedBundleBytes = new byte[prefix.Length + obfuscatedPayload.Length];
        Buffer.BlockCopy(prefix, 0, maskedBundleBytes, 0, prefix.Length);
        Buffer.BlockCopy(obfuscatedPayload, 0, maskedBundleBytes, prefix.Length, obfuscatedPayload.Length);

        string maskedBundlePath = Path.Combine(sandbox.RootPath, "masked-fixture.bin");
        File.WriteAllBytes(maskedBundlePath, maskedBundleBytes);
        string preTestSha256 = ExtensionPackageVerifier.ComputeFileSha256Hex(maskedBundlePath);

        // Create a valid relative TypeTree override placeholder inside profilesDir
        Directory.CreateDirectory(Path.Combine(profilesDir, "schemas"));
        File.WriteAllText(Path.Combine(profilesDir, "schemas", "custom.json"), "{}", Encoding.UTF8);

        var validProfile = new ExternalVariantProfile
        {
            SchemaVersion = ExternalVariantProfile.CurrentSchemaVersion,
            Id = "synthetic.xor-masked-bundle",
            Name = "Synthetic Offset XOR Masked Bundle",
            Version = "1.0.0",
            Description = "Generic declarative stream profile for offset-shifted XOR and header-masked bundles.",
            Priority = 50,
            StreamTransform = new ExternalVariantStreamTransform
            {
                OffsetShift = 16,
                Algorithm = "xor",
                XorKeyHex = Convert.ToHexString(xorKey),
                HeaderMask = new ExternalVariantHeaderMask
                {
                    Type = "raw",
                    Length = headerMask.Length,
                    DataHex = Convert.ToHexString(headerMask),
                    ApplyBeforeCipher = false
                },
                ValidateUnityHeader = true
            },
            CompressionRules = new ExternalVariantCompressionRules
            {
                DefaultBlockHint = "lz4",
                CompressionTypeMap = new Dictionary<string, string>
                {
                    ["2"] = "lz4",
                    ["3"] = "lz4hc"
                }
            },
            TypeTreeOverrides = new List<string> { "schemas/custom.json" },
            AddressablesCatalog = new ExternalVariantAddressablesHint
            {
                LayoutHint = "json",
                BundlePathPrefix = "bundles"
            }
        };

        string validProfilePath = Path.Combine(profilesDir, "synthetic-valid.json");
        File.WriteAllText(validProfilePath, validProfile.ToJson(), new UTF8Encoding(false));

        // 2. CLI profiles validate / list / inspect / test (JSON + NDJSON)
        (int valExit, string valJson, string valErr) = RunCli("profiles", "validate", validProfilePath, "--format", "json");
        Assert.Equal((int)CliExitCode.Success, valExit);
        Assert.Equal(string.Empty, valErr.Trim());
        using (var doc = JsonDocument.Parse(valJson))
        {
            Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
            Assert.Equal("synthetic.xor-masked-bundle", doc.RootElement.GetProperty("profileId").GetString());
        }

        (int listExit, string listNd, _) = RunCli("profiles", "list", "--dir", profilesDir, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, listExit);
        string[] listLines = AssertValidNdjsonEnvelopeStream(listNd, "profiles list", expectedExitCode: 0);
        Assert.Single(listLines, l => ReadRecordType(l) == "profile");

        (int inspectExit, string inspectJson, _) = RunCli(
            "profiles", "inspect", "synthetic.xor-masked-bundle", "--dir", profilesDir, "--format", "json");
        Assert.Equal((int)CliExitCode.Success, inspectExit);
        using (var doc = JsonDocument.Parse(inspectJson))
        {
            Assert.Equal("synthetic.xor-masked-bundle", doc.RootElement.GetProperty("id").GetString());
            Assert.True(doc.RootElement.GetProperty("streamTransform").GetProperty("hasKey").GetBoolean());
        }

        // 3. CLI profiles test verifies streaming read-only probe matches UnityFS header without mutating input.
        (int testExit, string testJson, string testErr) = RunCli(
            "profiles", "test", validProfilePath, "--input", maskedBundlePath, "--format", "json");
        Assert.True(testExit == (int)CliExitCode.Success, testErr);
        using (var doc = JsonDocument.Parse(testJson))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("matched").GetBoolean());
            Assert.Equal("UnityBundle", root.GetProperty("headerKind").GetString());
            Assert.Equal("UnityFS", root.GetProperty("bundleSignature").GetString());
            Assert.Equal(originalBytes.Length, root.GetProperty("transformedLength").GetInt64());
            string[] stages = root.GetProperty("appliedStages").EnumerateArray().Select(s => s.GetString()!).ToArray();
            Assert.Contains("offset-shift:16", stages);
            Assert.Contains("xor:4B", stages);
            Assert.Contains("header-mask:raw(post)", stages);
        }

        (int testNdExit, string testNd, _) = RunCli(
            "profiles", "test", validProfilePath, "--input", maskedBundlePath, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.Success, testNdExit);
        AssertValidNdjsonEnvelopeStream(testNd, "profiles test", expectedExitCode: 0);

        // Input file MUST remain completely unmodified (read-only guarantee).
        Assert.Equal(preTestSha256, ExtensionPackageVerifier.ComputeFileSha256Hex(maskedBundlePath));

        // 4. Streaming full-file transform round-trip via ExternalVariantProfileRegistry matches original byte-for-byte.
        var registry = new ExternalVariantProfileRegistry();
        Assert.True(registry.LoadFromFile(validProfilePath).IsValid);
        IStreamTransformProvider provider = registry.CreateStreamTransformProvider();
        using (var rawFs = new FileStream(maskedBundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            byte[] headerBuf = new byte[Math.Min(4096, maskedBundleBytes.Length)];
            int headerRead = rawFs.Read(headerBuf, 0, headerBuf.Length);
            rawFs.Position = 0;

            using Stream? transformed = provider.TryTransform(rawFs, maskedBundlePath, headerBuf.AsSpan(0, headerRead));
            Assert.NotNull(transformed);
            using var decodedMs = new MemoryStream();
            transformed!.CopyTo(decodedMs);
            Assert.Equal(originalBytes, decodedMs.ToArray());
        }

        // 5. Security validation rejections: path traversal, unbounded mask, executable payload & forbidden JSON keys.
        string unsafeJson = """
        {
          "schemaVersion": 1,
          "id": "unsafe.profile.test",
          "name": "Unsafe Profile",
          "version": "1.0.0",
          "command": "calc.exe",
          "streamTransform": {
            "algorithm": "xor",
            "xorKeyHex": "AA",
            "headerMask": {
              "type": "xorshift32",
              "length": 1000000,
              "seed": "0x12345678"
            }
          },
          "typeTreeOverrides": [
            "../outside.tpk",
            "payload.dll"
          ],
          "addressablesCatalog": {
            "catalogPath": "../../etc/passwd"
          }
        }
        """;
        string unsafeProfilePath = Path.Combine(sandbox.RootPath, "unsafe-profile.json");
        File.WriteAllText(unsafeProfilePath, unsafeJson, new UTF8Encoding(false));

        (int unsafeExit, string unsafeOut, _) = RunCli("profiles", "validate", unsafeProfilePath, "--format", "json");
        Assert.Equal((int)CliExitCode.RuntimeError, unsafeExit);
        using (var doc = JsonDocument.Parse(unsafeOut))
        {
            Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
            string[] codes = doc.RootElement.GetProperty("diagnostics").EnumerateArray()
                .Select(d => d.GetProperty("code").GetString()!)
                .ToArray();
            Assert.Contains("PROFILE_EXECUTABLE_PAYLOAD_REJECTED", codes);
            Assert.Contains("PROFILE_INVALID_HEADER_MASK", codes);
            Assert.Contains("PROFILE_UNSAFE_PATH", codes);
        }

        // Disguised PE executable (MZ header inside a .tpk file) must also be rejected.
        string peDisguisedPath = Path.Combine(profilesDir, "schemas", "fake.tpk");
        File.WriteAllBytes(peDisguisedPath, new byte[] { (byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00 });
        var peProfile = new ExternalVariantProfile
        {
            SchemaVersion = 1,
            Id = "pe.disguised.test",
            Name = "Disguised Executable Test",
            Version = "1.0.0",
            TypeTreeOverrides = new List<string> { "schemas/fake.tpk" }
        };
        ExternalVariantProfileValidationResult peResult = peProfile.Validate(profilesDir);
        Assert.False(peResult.IsValid);
        Assert.Contains(peResult.Diagnostics, d => d.Code == "PROFILE_EXECUTABLE_PAYLOAD_REJECTED");
    }

    [Fact]
    public async Task IsolatedPlugins_CapabilityGatingTamperRejectionTimeoutContainmentAndCollectibleUnload()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");
        string inputFile = Path.Combine(sandbox.RootPath, "sample.bin");
        string exportOutDir = Path.Combine(sandbox.RootPath, "export-out");
        File.WriteAllBytes(inputFile, Encoding.UTF8.GetBytes("isolated-plugin-test-payload"));

        // 1. Strict Capability Allowlist Gating:
        //    DualCapabilityTestPlugin implements both IExtensionAnalyzer and IExtensionAssetExporter,
        //    while its manifest only declares Analyzer. Invoking exporter fails closed with EXT_CAPABILITY_DENIED.
        string dualPkgDir = CreatePluginPackage(
            pluginsRoot,
            "analyzer-only-pkg",
            new ExtensionManifest
            {
                SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
                Id = AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
                Name = "Analyzer Only Manifest Plugin",
                Version = "1.0.0",
                MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                MaxApiVersion = "1.99.99",
                EntryAssembly = "AnalyzerOnlyPlugin.dll",
                EntryType = typeof(AnalyzerOnlyDeclaredDualPlugin).FullName!,
                IsolationMode = ExtensionIsolationMode.TrustedInProcess,
                Capabilities = new[]
                {
                    new ExtensionManifestCapability
                    {
                        CapabilityKind = ExtensionCapabilityKind.Analyzer,
                        FormatIds = new[] { "dual-fmt" },
                        SupportedExtensions = new[] { ".bin" },
                        Priority = 10,
                        ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                        IsReadOnly = true
                    }
                },
                RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
                Publisher = "Test Suite",
                LicenseSpdx = "MIT"
            },
            typeof(AnalyzerOnlyDeclaredDualPlugin).Assembly.Location);

        // CLI: analyzer succeeds and emits structured JSON + NDJSON telemetry
        (int okExit, string okJson, string okErr) = RunCli(
            "plugins", "run", AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
            "--capability", "analyzer", "--input", inputFile, "--format-id", "dual-fmt",
            "--dir", pluginsRoot, "--config", configPath, "--trust-in-process", "--format", "json");
        Assert.True(okExit == (int)CliExitCode.Success, okErr);
        using (var doc = JsonDocument.Parse(okJson))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("isSuccess").GetBoolean());
            Assert.Equal("TrustedInProcess", root.GetProperty("isolationMode").GetString());
            Assert.True(root.GetProperty("elapsedMs").GetInt64() >= 0);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("errorCode").ValueKind);
        }

        // CLI: exporter on analyzer-only manifest fails closed with EXT_CAPABILITY_DENIED (JSON + NDJSON).
        (int deniedExit, string deniedJson, _) = RunCli(
            "plugins", "run", AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
            "--capability", "exporter", "--input", inputFile, "--format-id", "dual-fmt",
            "-o", exportOutDir, "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal((int)CliExitCode.RuntimeError, deniedExit);
        using (var doc = JsonDocument.Parse(deniedJson))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("isSuccess").GetBoolean());
            Assert.Equal("EXT_CAPABILITY_DENIED", root.GetProperty("errorCode").GetString());
            Assert.Equal("TrustedInProcess", root.GetProperty("isolationMode").GetString());
            Assert.Equal("exporter", root.GetProperty("capability").GetString());
        }

        (int deniedNdExit, string deniedNd, _) = RunCli(
            "plugins", "run", AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
            "--capability", "exporter", "--input", inputFile, "--format-id", "dual-fmt",
            "-o", exportOutDir, "--dir", pluginsRoot, "--config", configPath, "--format", "ndjson");
        Assert.Equal((int)CliExitCode.RuntimeError, deniedNdExit);
        string[] deniedLines = AssertValidNdjsonEnvelopeStream(deniedNd, "plugins run", expectedExitCode: (int)CliExitCode.RuntimeError);
        Assert.Contains(deniedLines, l => ReadRecordType(l) == "telemetry" && l.Contains("EXT_CAPABILITY_DENIED", StringComparison.Ordinal));

        // 2. Timeout enforcement (--timeout-ms) + Exception containment + Post-load SHA-256 tamper rejection:
        string guardPluginsRoot = Path.Combine(sandbox.RootPath, "GuardPlugins");
        string guardConfigPath = Path.Combine(sandbox.RootPath, "guard-config.json");

        CreatePluginPackage(
            guardPluginsRoot,
            "hung-plugin",
            CreateSingleAnalyzerManifest(HangingBlockingTestPlugin.ExtensionId, "HungPlugin.dll", typeof(HangingBlockingTestPlugin).FullName!),
            typeof(HangingBlockingTestPlugin).Assembly.Location);

        CreatePluginPackage(
            guardPluginsRoot,
            "faulty-plugin",
            CreateSingleAnalyzerManifest(ThrowingTestPlugin.ExtensionId, "FaultyPlugin.dll", typeof(ThrowingTestPlugin).FullName!),
            typeof(ThrowingTestPlugin).Assembly.Location);

        // Hung blocking plugin invoked via CLI with --timeout-ms 150 fails closed promptly with EXT_INPROCESS_TIMEOUT.
        var timeoutSw = Stopwatch.StartNew();
        (int timeoutExit, string timeoutJson, _) = RunCli(
            "plugins", "run", HangingBlockingTestPlugin.ExtensionId,
            "--capability", "analyzer", "--input", inputFile, "--format-id", "guard-fmt",
            "--timeout-ms", "150", "--dir", guardPluginsRoot, "--config", guardConfigPath,
            "--trust-in-process", "--format", "json");
        timeoutSw.Stop();

        Assert.Equal((int)CliExitCode.RuntimeError, timeoutExit);
        Assert.True(timeoutSw.ElapsedMilliseconds < 4000, $"Expected fast fail-closed timeout, took {timeoutSw.ElapsedMilliseconds} ms.");
        using (var doc = JsonDocument.Parse(timeoutJson))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("isSuccess").GetBoolean());
            Assert.Equal("TimedOut", root.GetProperty("status").GetString());
            Assert.Equal("EXT_INPROCESS_TIMEOUT", root.GetProperty("errorCode").GetString());
        }

        // Faulting plugin throws exception -> contained as Faulted without crashing host; sibling stays healthy.
        (int faultExit, string faultJson, _) = RunCli(
            "plugins", "run", ThrowingTestPlugin.ExtensionId,
            "--capability", "analyzer", "--input", inputFile, "--format-id", "guard-fmt",
            "--dir", guardPluginsRoot, "--config", guardConfigPath, "--trust-in-process", "--format", "json");
        Assert.Equal((int)CliExitCode.RuntimeError, faultExit);
        using (var doc = JsonDocument.Parse(faultJson))
        {
            Assert.Equal("Faulted", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("EXT_INPROCESS_FAULT", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Non-cooperative synchronous blocking plugin (ignores CancellationToken) fails closed promptly.
        CreatePluginPackage(
            guardPluginsRoot,
            "sync-hung-plugin",
            CreateSingleAnalyzerManifest(SyncBlockingTestPlugin.ExtensionId, "SyncHungPlugin.dll", typeof(SyncBlockingTestPlugin).FullName!),
            typeof(SyncBlockingTestPlugin).Assembly.Location);

        var syncTimeoutSw = Stopwatch.StartNew();
        (int syncTimeoutExit, string syncTimeoutJson, _) = RunCli(
            "plugins", "run", SyncBlockingTestPlugin.ExtensionId,
            "--capability", "analyzer", "--input", inputFile, "--format-id", "guard-fmt",
            "--timeout-ms", "120", "--dir", guardPluginsRoot, "--config", guardConfigPath,
            "--trust-in-process", "--format", "json");
        syncTimeoutSw.Stop();

        Assert.Equal((int)CliExitCode.RuntimeError, syncTimeoutExit);
        Assert.True(syncTimeoutSw.ElapsedMilliseconds < 2500, $"Expected fast non-cooperative timeout, took {syncTimeoutSw.ElapsedMilliseconds} ms.");
        using (var doc = JsonDocument.Parse(syncTimeoutJson))
        {
            Assert.Equal("TimedOut", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("EXT_INPROCESS_TIMEOUT", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // 3. Post-load SHA-256 tamper rejection on active manager and collectible ALC unloadability verification.
        WeakReference? alcWeakRef = await ExecuteAndUnloadIsolatedPluginAsync(
            dualPkgDir,
            pluginsRoot,
            configPath,
            inputFile);

        Assert.NotNull(alcWeakRef);
        for (int attempt = 0; attempt < 15 && alcWeakRef!.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(alcWeakRef!.IsAlive, "Collectible PluginAssemblyLoadContext was not collected after unload/disable.");
    }

    [Fact]
    public void RecipeRunner_ExecutesImpactExportProfileTestAndPluginRunStepsEndToEnd()
    {
        using var sandbox = new TempSandbox();
        string workDir = sandbox.RootPath;
        string inputDir = Path.Combine(workDir, "inputs");
        string pluginsDir = Path.Combine(workDir, "plugins");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(pluginsDir);

        string bundlePath = Path.Combine(inputDir, "fixture.bundle");
        File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), bundlePath);

        // Create a synthetic XOR-masked bundle + declarative profile for profile-test step.
        byte[] origBytes = File.ReadAllBytes(bundlePath);
        byte[] xorKey = { 0x33, 0xCC };
        byte[] masked = (byte[])origBytes.Clone();
        UnityHeaderProbe.XorBytesRepeating(masked, 0, xorKey);
        File.WriteAllBytes(Path.Combine(inputDir, "masked.bin"), masked);

        var profile = new ExternalVariantProfile
        {
            SchemaVersion = 1,
            Id = "recipe.xor.profile",
            Name = "Recipe XOR Profile",
            Version = "1.0.0",
            StreamTransform = new ExternalVariantStreamTransform
            {
                Algorithm = "xor",
                XorKeyHex = Convert.ToHexString(xorKey),
                ValidateUnityHeader = true
            }
        };
        File.WriteAllText(Path.Combine(inputDir, "xor-profile.json"), profile.ToJson(), new UTF8Encoding(false));

        // Create an analyzer plugin package for plugin-run step.
        CreatePluginPackage(
            pluginsDir,
            "recipe-analyzer",
            new ExtensionManifest
            {
                SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
                Id = AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
                Name = "Recipe Analyzer Plugin",
                Version = "1.0.0",
                MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                MaxApiVersion = "1.99.99",
                EntryAssembly = "RecipeAnalyzer.dll",
                EntryType = typeof(AnalyzerOnlyDeclaredDualPlugin).FullName!,
                IsolationMode = ExtensionIsolationMode.TrustedInProcess,
                Capabilities = new[]
                {
                    new ExtensionManifestCapability
                    {
                        CapabilityKind = ExtensionCapabilityKind.Analyzer,
                        FormatIds = new[] { "dual-fmt" },
                        SupportedExtensions = new[] { ".bundle" },
                        Priority = 10,
                        ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                        IsReadOnly = true
                    }
                },
                RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
                Publisher = "Test Suite",
                LicenseSpdx = "MIT"
            },
            typeof(AnalyzerOnlyDeclaredDualPlugin).Assembly.Location);

        var recipe = new CliRecipeDocument
        {
            SchemaVersion = 1,
            Id = "ci.full-actions.recipe",
            Name = "Full Action Coverage Recipe",
            Steps = new List<CliRecipeStep>
            {
                new()
                {
                    Id = "step-impact",
                    Action = "impact",
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Outputs = new List<string> { "out/impact.ndjson" },
                    Options = new Dictionary<string, string>
                    {
                        ["type"] = "Texture2D",
                        ["operation"] = "modify",
                        ["format"] = "ndjson"
                    }
                },
                new()
                {
                    Id = "step-export",
                    Action = "export",
                    DependsOn = new List<string> { "step-impact" },
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Outputs = new List<string> { "out/export-report.json" },
                    Options = new Dictionary<string, string>
                    {
                        ["output"] = "out/exported",
                        ["type"] = "TextAsset",
                        ["report"] = "out/export-report.json",
                        ["dryRun"] = "true",
                        ["format"] = "json"
                    }
                },
                new()
                {
                    Id = "step-profile-test",
                    Action = "profile-test",
                    Inputs = new List<string> { "inputs/xor-profile.json", "inputs/masked.bin" },
                    Outputs = new List<string> { "out/profile-probe.json" },
                    Options = new Dictionary<string, string>
                    {
                        ["format"] = "json"
                    }
                },
                new()
                {
                    Id = "step-plugin-run",
                    Action = "plugin-run",
                    DependsOn = new List<string> { "step-profile-test" },
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Outputs = new List<string> { "out/plugin-analysis.json" },
                    Options = new Dictionary<string, string>
                    {
                        ["pluginId"] = AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
                        ["capability"] = "analyzer",
                        ["formatId"] = "dual-fmt",
                        ["pluginDir"] = "plugins",
                        ["config"] = "inputs/plugins-config.json",
                        ["trustInProcess"] = "true",
                        ["timeoutMs"] = "5000",
                        ["format"] = "json"
                    }
                }
            }
        };

        string recipePath = Path.Combine(workDir, "full-actions.recipe.json");
        string manifestPath = Path.Combine(workDir, "full-actions.manifest.json");
        File.WriteAllText(recipePath, recipe.ToJson(), new UTF8Encoding(false));

        (int exitCode, string outJson, string errText) = RunCli(
            "recipe", "run", recipePath, "--manifest", manifestPath, "--format", "json");
        Assert.True(exitCode == (int)CliExitCode.Success, errText);

        CliRecipeRunManifest manifest = CliRecipeRunManifest.FromJson(outJson);
        Assert.Equal(4, manifest.SucceededSteps);
        Assert.True(File.Exists(Path.Combine(workDir, "out", "impact.ndjson")));
        Assert.True(File.Exists(Path.Combine(workDir, "out", "export-report.json")));
        Assert.True(File.Exists(Path.Combine(workDir, "out", "profile-probe.json")));
        Assert.True(File.Exists(Path.Combine(workDir, "out", "plugin-analysis.json")));

        using (var probeDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(workDir, "out", "profile-probe.json"), Encoding.UTF8)))
        {
            Assert.True(probeDoc.RootElement.GetProperty("matched").GetBoolean());
        }
        using (var pluginDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(workDir, "out", "plugin-analysis.json"), Encoding.UTF8)))
        {
            Assert.True(pluginDoc.RootElement.GetProperty("isSuccess").GetBoolean());
        }
    }

    [Fact]
    public void RecipeRunner_RejectsUnsafeOptionDirArgsFlagsCompareHashTargetAndStdoutOverwrite()
    {
        using var sandbox = new TempSandbox();
        string workDir = sandbox.RootPath;
        string inputDir = Path.Combine(workDir, "inputs");
        string outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outDir);

        string bundlePath = Path.Combine(inputDir, "fixture.bundle");
        File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), bundlePath);

        var unsafeRecipe = new CliRecipeDocument
        {
            SchemaVersion = 1,
            Id = "ci.security-guards.recipe",
            Name = "Security Guards Recipe",
            Steps = new List<CliRecipeStep>
            {
                new()
                {
                    Id = "step-dir-escape",
                    Action = "plugin-run",
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Options = new Dictionary<string, string>
                    {
                        ["pluginId"] = "test.plugin",
                        ["dir"] = "../outside-plugins"
                    }
                },
                new()
                {
                    Id = "step-args-output",
                    Action = "list",
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Args = new List<string> { "--output", "../escape.ndjson" }
                },
                new()
                {
                    Id = "step-args-inline-report",
                    Action = "list",
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Args = new List<string> { "--report=out/injected.json" }
                },
                new()
                {
                    Id = "step-compare-hash-escape",
                    Action = "compare",
                    Options = new Dictionary<string, string>
                    {
                        ["baseline"] = "inputs/fixture.bundle",
                        ["target"] = "../outside#snap.json"
                    }
                },
                new()
                {
                    Id = "step-impact-asset-key",
                    Action = "impact",
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Options = new Dictionary<string, string>
                    {
                        ["target"] = "fixture.assets#1001"
                    }
                }
            }
        };

        string unsafeRecipePath = Path.Combine(workDir, "unsafe-guards.recipe.json");
        File.WriteAllText(unsafeRecipePath, unsafeRecipe.ToJson(), new UTF8Encoding(false));

        (int valExit, string valJson, _) = RunCli("recipe", "validate", unsafeRecipePath, "--format", "json");
        Assert.Equal((int)CliExitCode.RuntimeError, valExit);
        using (var doc = JsonDocument.Parse(valJson))
        {
            Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
            var diagnostics = doc.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();

            Assert.Contains(diagnostics, d =>
                d.GetProperty("code").GetString() == "RECIPE_UNSAFE_INPUT_PATH"
                && d.GetProperty("stepId").GetString() == "step-dir-escape");
            Assert.Contains(diagnostics, d =>
                d.GetProperty("code").GetString() == "RECIPE_UNSAFE_ARG"
                && d.GetProperty("stepId").GetString() == "step-args-output");
            Assert.Contains(diagnostics, d =>
                d.GetProperty("code").GetString() == "RECIPE_UNSAFE_ARG"
                && d.GetProperty("stepId").GetString() == "step-args-inline-report");
            Assert.Contains(diagnostics, d =>
                d.GetProperty("code").GetString() == "RECIPE_UNSAFE_INPUT_PATH"
                && d.GetProperty("stepId").GetString() == "step-compare-hash-escape");
            Assert.DoesNotContain(diagnostics, d =>
                d.GetProperty("stepId").GetString() == "step-impact-asset-key");
        }

        // Stdout-captured step must refuse to overwrite an existing output file unless allowOverwrite is enabled.
        string existingOutputPath = Path.Combine(outDir, "existing-list.ndjson");
        const string sentinelContent = "{\"sentinel\":\"do-not-overwrite\"}\n";
        File.WriteAllText(existingOutputPath, sentinelContent, new UTF8Encoding(false));

        var overwriteRecipe = new CliRecipeDocument
        {
            SchemaVersion = 1,
            Id = "ci.overwrite-guard.recipe",
            Name = "Stdout Overwrite Guard Recipe",
            Steps = new List<CliRecipeStep>
            {
                new()
                {
                    Id = "step-list-existing",
                    Action = "list",
                    Inputs = new List<string> { "inputs/fixture.bundle" },
                    Outputs = new List<string> { "out/existing-list.ndjson" },
                    Options = new Dictionary<string, string> { ["format"] = "ndjson" }
                }
            }
        };

        string overwriteRecipePath = Path.Combine(workDir, "overwrite-guard.recipe.json");
        File.WriteAllText(overwriteRecipePath, overwriteRecipe.ToJson(), new UTF8Encoding(false));

        (int blockedExit, string blockedJson, _) = RunCli("recipe", "run", overwriteRecipePath, "--format", "json");
        Assert.Equal((int)CliExitCode.OverwriteOrPolicyBlocked, blockedExit);
        Assert.Equal(sentinelContent, File.ReadAllText(existingOutputPath, Encoding.UTF8));
        using (var doc = JsonDocument.Parse(blockedJson))
        {
            Assert.Equal((int)CliExitCode.OverwriteOrPolicyBlocked, doc.RootElement.GetProperty("exitCode").GetInt32());
        }

        (int allowedExit, _, string allowedErr) = RunCli(
            "recipe", "run", overwriteRecipePath, "--allow-overwrite", "--format", "json");
        Assert.True(allowedExit == (int)CliExitCode.Success, allowedErr);
        Assert.NotEqual(sentinelContent, File.ReadAllText(existingOutputPath, Encoding.UTF8));
    }

    [Fact]
    public void ExternalVariantProfiles_FailedMidPipelineTransform_LeavesSourceStreamOpenAndRestored()
    {
        byte[] rawPayload = Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJKLMN");
        using var source = new MemoryStream(rawPayload, writable: false);
        source.Position = 4;

        var failingProfile = new ExternalVariantProfile
        {
            SchemaVersion = 1,
            Id = "synthetic.failing-iv-prefix",
            Name = "Failing IV Prefix Profile",
            Version = "1.0.0",
            Priority = 10,
            StreamTransform = new ExternalVariantStreamTransform
            {
                OffsetShift = 10,
                Algorithm = "aes-cbc",
                KeyHex = "00112233445566778899AABBCCDDEEFF",
                IvFromStreamPrefix = true,
                ValidateUnityHeader = false
            }
        };

        bool created = ExternalVariantProfileRegistry.TryCreateTransformedStream(
            failingProfile,
            source,
            leaveSourceOpen: false,
            out Stream? failedStream,
            out _,
            out string? err);

        Assert.False(created);
        Assert.Null(failedStream);
        Assert.False(string.IsNullOrWhiteSpace(err));
        Assert.True(source.CanRead);
        Assert.True(source.CanSeek);
        Assert.Equal(4, source.Position);

        // Provider iteration across a failing profile followed by a valid profile must not dispose the caller stream.
        byte[] xorKey = { 0x5A };
        byte[] xoredPayload = (byte[])rawPayload.Clone();
        UnityHeaderProbe.XorBytesRepeating(xoredPayload, 0, xorKey);

        var validFallbackProfile = new ExternalVariantProfile
        {
            SchemaVersion = 1,
            Id = "synthetic.fallback-xor",
            Name = "Fallback XOR Profile",
            Version = "1.0.0",
            Priority = 20,
            StreamTransform = new ExternalVariantStreamTransform
            {
                Algorithm = "xor",
                XorKeyHex = "5A",
                ValidateUnityHeader = false
            }
        };

        var registry = new ExternalVariantProfileRegistry();
        Assert.True(registry.Register(failingProfile).IsValid);
        Assert.True(registry.Register(validFallbackProfile).IsValid);
        IStreamTransformProvider provider = registry.CreateStreamTransformProvider();

        using var providerSource = new MemoryStream(xoredPayload, writable: false);
        Stream? transformed = provider.TryTransform(providerSource, "sample.bin", xoredPayload);
        Assert.NotNull(transformed);

        using (var decoded = new MemoryStream())
        {
            transformed!.CopyTo(decoded);
            Assert.Equal(rawPayload, decoded.ToArray());
        }

        // Disposing the returned owned-source stream disposes the underlying source stream on success.
        transformed!.Dispose();
        Assert.False(providerSource.CanRead);
    }

    [Fact]
    public void ExternalVariantProfiles_AlgorithmNone_ValidatesKeyUtf8BoundAndBuildsHmacHeaderMask()
    {
        var oversizedProfile = new ExternalVariantProfile
        {
            SchemaVersion = 1,
            Id = "synthetic.none-oversized-keyutf8",
            Name = "Oversized UTF-8 Key Test",
            Version = "1.0.0",
            StreamTransform = new ExternalVariantStreamTransform
            {
                Algorithm = "none",
                KeyUtf8 = new string('K', ExternalVariantProfile.MaxKeyBytes + 1)
            }
        };

        ExternalVariantProfileValidationResult oversizedResult = oversizedProfile.Validate();
        Assert.False(oversizedResult.IsValid);
        Assert.Contains(oversizedResult.Diagnostics, d => d.Code == "PROFILE_INVALID_KEY");

        string realBundlePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        byte[] originalBytes = File.ReadAllBytes(realBundlePath);
        const string hmacSecret = "cli-profile-hmac-mask-secret";

        var hmacProfile = new ExternalVariantProfile
        {
            SchemaVersion = 1,
            Id = "synthetic.none-hmac-mask",
            Name = "Algorithm None HMAC Header Mask",
            Version = "1.0.0",
            StreamTransform = new ExternalVariantStreamTransform
            {
                Algorithm = "none",
                KeyUtf8 = hmacSecret,
                HeaderMask = new ExternalVariantHeaderMask
                {
                    Type = "hmac-sha256-counter",
                    Length = 64,
                    ApplyBeforeCipher = false
                },
                ValidateUnityHeader = true
            }
        };

        ExternalVariantProfileValidationResult validResult = hmacProfile.Validate();
        Assert.True(validResult.IsValid);

        byte[] maskBytes = HeaderMasks.HmacSha256Counter(
            Encoding.UTF8.GetBytes(hmacSecret),
            64,
            hmacProfile.StreamTransform.HeaderMask.BlockLength);

        byte[] maskedBundle = (byte[])originalBytes.Clone();
        for (int i = 0; i < maskBytes.Length && i < maskedBundle.Length; i++)
        {
            maskedBundle[i] ^= maskBytes[i];
        }

        using var ms = new MemoryStream(maskedBundle, writable: false);
        ExternalVariantProfileProbeResult probe = ExternalVariantProfileRegistry.ProbeStream(hmacProfile, ms, "hmac-masked.bundle");
        Assert.True(probe.Matched);
        Assert.Equal("UnityBundle", probe.HeaderKind);
        Assert.Equal("UnityFS", probe.BundleSignature);
    }

    [Fact]
    public async Task IsolatedPlugins_PostLoadDeletedDllAndOutOfProcessTamper_FailClosedBeforeExecution()
    {
        using var sandbox = new TempSandbox();
        string inProcRoot = Path.Combine(sandbox.RootPath, "InProcPlugins");
        string inProcConfig = Path.Combine(sandbox.RootPath, "inproc-config.json");
        string oopRoot = Path.Combine(sandbox.RootPath, "OopPlugins");
        string oopConfig = Path.Combine(sandbox.RootPath, "oop-config.json");

        string inProcPkgDir = CreatePluginPackage(
            inProcRoot,
            "delete-after-load",
            CreateSingleAnalyzerManifest(AnalyzerOnlyDeclaredDualPlugin.ExtensionId, "DeleteAfterLoad.dll", typeof(AnalyzerOnlyDeclaredDualPlugin).FullName!),
            typeof(AnalyzerOnlyDeclaredDualPlugin).Assembly.Location);

        using (var inProcManager = new PluginRuntimeManager(
            configurationPath: inProcConfig,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { inProcRoot }))
        {
            inProcManager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            PluginOperationResult enabled = inProcManager.EnablePlugin(
                AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
                grantInProcessConsent: true,
                requireIntegrityCheck: true);
            Assert.True(enabled.Success);

            byte[] payload = Encoding.UTF8.GetBytes("integrity-check-payload");
            using OwnedBufferLease lease = OwnedBufferLease.CopyFrom(payload);
            var asset = new ExtensionAssetDescriptor("a1", "sample.bin", "File", "guard-fmt", payload.Length);

            ExtensionResult<ExtensionAnalysisReport> first = await inProcManager.InvokeAnalyzerAsync(
                AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
                asset,
                lease);
            Assert.True(first.IsSuccess);

            File.Delete(Path.Combine(inProcPkgDir, "DeleteAfterLoad.dll"));

            ExtensionResult<ExtensionAnalysisReport> afterDelete = await inProcManager.InvokeAnalyzerAsync(
                AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
                asset,
                lease);
            Assert.False(afterDelete.IsSuccess);
            Assert.Contains(afterDelete.Diagnostics, d => d.Code == "EXT_INTEGRITY_FILE_MISSING");
            Assert.Equal("EXT_INTEGRITY_FILE_MISSING", inProcManager.LastInvocationTelemetry?.ErrorCode);
            Assert.Null(inProcManager.GetLoadContextWeakReference(AnalyzerOnlyDeclaredDualPlugin.ExtensionId));
        }

        var countingRunner = new CountingOutOfProcessRunner();
        const string oopTamperId = "test.oop.tamper-guard";
        const string oopMissingId = "test.oop.missing-guard";

        string oopTamperDir = CreatePluginPackage(
            oopRoot,
            "oop-tamper",
            new ExtensionManifest
            {
                SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
                Id = oopTamperId,
                Name = "OOP Tamper Guard",
                Version = "1.0.0",
                MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                MaxApiVersion = "1.99.99",
                EntryAssembly = "OopTamperWorker.dll",
                EntryType = "Test.OopWorker",
                IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
                Capabilities = new[]
                {
                    new ExtensionManifestCapability
                    {
                        CapabilityKind = ExtensionCapabilityKind.Analyzer,
                        FormatIds = new[] { "oop-fmt" },
                        SupportedExtensions = new[] { ".bin" },
                        Priority = 10,
                        ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                        IsReadOnly = true
                    }
                },
                RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
                Publisher = "Test Suite",
                LicenseSpdx = "MIT"
            },
            typeof(AnalyzerOnlyDeclaredDualPlugin).Assembly.Location);

        string oopMissingDir = CreatePluginPackage(
            oopRoot,
            "oop-missing",
            new ExtensionManifest
            {
                SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
                Id = oopMissingId,
                Name = "OOP Missing Guard",
                Version = "1.0.0",
                MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                MaxApiVersion = "1.99.99",
                EntryAssembly = "OopMissingWorker.dll",
                EntryType = "Test.OopWorker",
                IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
                Capabilities = new[]
                {
                    new ExtensionManifestCapability
                    {
                        CapabilityKind = ExtensionCapabilityKind.Analyzer,
                        FormatIds = new[] { "oop-fmt" },
                        SupportedExtensions = new[] { ".bin" },
                        Priority = 10,
                        ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                        IsReadOnly = true
                    }
                },
                RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
                Publisher = "Test Suite",
                LicenseSpdx = "MIT"
            },
            typeof(AnalyzerOnlyDeclaredDualPlugin).Assembly.Location);

        using var oopManager = new PluginRuntimeManager(
            configurationPath: oopConfig,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            outOfProcessRunner: countingRunner,
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { oopRoot });

        oopManager.DiscoverAndLoadAll(requireIntegrityCheck: true);

        OutOfProcessInvocationResponse okOop = await oopManager.InvokeOutOfProcessAsync(oopTamperId, "analyze", "{}");
        Assert.Equal(ExtensionOperationStatus.Succeeded, okOop.Status);
        Assert.Equal(1, countingRunner.InvocationCount);

        using (var fs = new FileStream(Path.Combine(oopTamperDir, "OopTamperWorker.dll"), FileMode.Append, FileAccess.Write, FileShare.None))
        {
            fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
        }

        OutOfProcessInvocationResponse tamperedOop = await oopManager.InvokeOutOfProcessAsync(oopTamperId, "analyze", "{}");
        Assert.Equal(ExtensionOperationStatus.Failed, tamperedOop.Status);
        Assert.Contains(tamperedOop.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");
        Assert.Equal("EXT_INTEGRITY_MISMATCH", oopManager.LastInvocationTelemetry?.ErrorCode);
        Assert.Equal(1, countingRunner.InvocationCount);

        File.Delete(Path.Combine(oopMissingDir, "OopMissingWorker.dll"));

        OutOfProcessInvocationResponse missingOop = await oopManager.InvokeOutOfProcessAsync(oopMissingId, "analyze", "{}");
        Assert.Equal(ExtensionOperationStatus.Failed, missingOop.Status);
        Assert.Contains(missingOop.Diagnostics, d => d.Code == "EXT_INTEGRITY_FILE_MISSING");
        Assert.Equal("EXT_INTEGRITY_FILE_MISSING", oopManager.LastInvocationTelemetry?.ErrorCode);
        Assert.Equal(1, countingRunner.InvocationCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference?> ExecuteAndUnloadIsolatedPluginAsync(
        string dualPkgDir,
        string pluginsRoot,
        string configPath,
        string inputFile)
    {
        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        PluginOperationResult enabled = manager.EnablePlugin(
            AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
            grantInProcessConsent: true,
            requireIntegrityCheck: true);
        Assert.True(enabled.Success);

        WeakReference? alcRef = manager.GetLoadContextWeakReference(AnalyzerOnlyDeclaredDualPlugin.ExtensionId);
        Assert.NotNull(alcRef);
        Assert.True(alcRef!.IsAlive);

        // Healthy invocation works before tampering.
        byte[] payloadBytes = File.ReadAllBytes(inputFile);
        using OwnedBufferLease lease = OwnedBufferLease.CopyFrom(payloadBytes);
        var asset = new ExtensionAssetDescriptor("a1", "sample.bin", "File", "dual-fmt", payloadBytes.Length);

        ExtensionResult<ExtensionAnalysisReport> okRes = await manager.InvokeAnalyzerAsync(
            AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
            asset,
            lease);
        Assert.True(okRes.IsSuccess);
        Assert.NotNull(manager.LastInvocationTelemetry);
        Assert.Equal("analyzer", manager.LastInvocationTelemetry!.Capability);
        Assert.Null(manager.LastInvocationTelemetry.ErrorCode);

        // Tamper the private plugin DLL on disk after loading so pre-invocation SHA-256 guard rejects and unloads it.
        string dllPath = Path.Combine(dualPkgDir, "AnalyzerOnlyPlugin.dll");
        using (var fs = new FileStream(dllPath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            fs.Write(new byte[] { 0xBA, 0xAD, 0xF0, 0x0D });
        }

        ExtensionResult<ExtensionAnalysisReport> tamperRes = await manager.InvokeAnalyzerAsync(
            AnalyzerOnlyDeclaredDualPlugin.ExtensionId,
            asset,
            lease);
        Assert.False(tamperRes.IsSuccess);
        Assert.Contains(tamperRes.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");
        Assert.Equal("EXT_INTEGRITY_MISMATCH", manager.LastInvocationTelemetry!.ErrorCode);
        Assert.Null(manager.GetLoadContextWeakReference(AnalyzerOnlyDeclaredDualPlugin.ExtensionId));

        return alcRef;
    }

    private static readonly JsonSerializerOptions BenchmarkCompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static (long OutputBytes, long PeakHeap, long RetainedHeap) RunBufferedBaseline(int recordCount)
    {
        var list = new List<BenchmarkRow>(recordCount);
        for (int i = 0; i < recordCount; i++)
        {
            list.Add(new BenchmarkRow(
                PathId: 1000L + i,
                Type: "Texture2D",
                ClassId: 28,
                Name: $"asset_tex_{i:D6}",
                Container: $"assets/textures/chunk_{i & 31}/asset_tex_{i:D6}.png",
                SourceFile: $"sharedassets{i & 7}.assets",
                ByteSize: 4096 + (i & 255),
                UnityVersion: "6000.5.0f1"));
        }

        var sb = new StringBuilder(recordCount * 160);
        for (int i = 0; i < list.Count; i++)
        {
            sb.AppendLine(JsonSerializer.Serialize(list[i], BenchmarkCompactJsonOptions));
        }

        long peakHeap = GC.GetTotalMemory(forceFullCollection: false);
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        long retainedHeap = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(list);
        GC.KeepAlive(sb);
        GC.KeepAlive(bytes);
        return (bytes.Length, peakHeap, retainedHeap);
    }

    private static (long OutputBytes, long LinesWritten, long PeakHeap, long RetainedHeap) RunStreamingAfter(int recordCount)
    {
        using var sink = new CountingNullStream();
        long peakHeap = 0;
        long lines;
        using (var writer = new CliNdjsonWriter(sink, leaveOpen: true, autoFlush: false))
        {
            for (int i = 0; i < recordCount; i++)
            {
                writer.WriteRecord("asset", new BenchmarkRow(
                    PathId: 1000L + i,
                    Type: "Texture2D",
                    ClassId: 28,
                    Name: $"asset_tex_{i:D6}",
                    Container: $"assets/textures/chunk_{i & 31}/asset_tex_{i:D6}.png",
                    SourceFile: $"sharedassets{i & 7}.assets",
                    ByteSize: 4096 + (i & 255),
                    UnityVersion: "6000.5.0f1"));

                if ((i & 8191) == 0)
                {
                    long cur = GC.GetTotalMemory(forceFullCollection: false);
                    if (cur > peakHeap) peakHeap = cur;
                }
            }

            writer.WriteSummary(new { count = recordCount }, command: "list", status: "Completed", exitCode: 0);
            writer.Flush();
            lines = writer.RecordsWritten;
        }

        long finalHeap = GC.GetTotalMemory(forceFullCollection: false);
        if (finalHeap > peakHeap) peakHeap = finalHeap;
        long retainedHeap = GC.GetTotalMemory(forceFullCollection: true);
        return (sink.BytesWritten, lines, peakHeap, retainedHeap);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exitCode = CliRunner.Run(args, stdout, stderr, CancellationToken.None);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string[] AssertValidNdjsonEnvelopeStream(string ndjsonText, string expectedCommand, int expectedExitCode)
    {
        string[] lines = ndjsonText
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(lines);

        for (int i = 0; i < lines.Length; i++)
        {
            using var doc = JsonDocument.Parse(lines[i]);
            JsonElement root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(i + 1, root.GetProperty("seq").GetInt64());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("recordType").GetString()));
            Assert.True(root.TryGetProperty("payload", out _));
        }

        using (var lastDoc = JsonDocument.Parse(lines[^1]))
        {
            JsonElement summary = lastDoc.RootElement;
            Assert.Equal("summary", summary.GetProperty("recordType").GetString());
            Assert.Equal(expectedCommand, summary.GetProperty("command").GetString());
            Assert.Equal(expectedExitCode, summary.GetProperty("exitCode").GetInt32());
        }

        return lines;
    }

    private static string ReadRecordType(string jsonLine)
    {
        using var doc = JsonDocument.Parse(jsonLine);
        return doc.RootElement.GetProperty("recordType").GetString() ?? string.Empty;
    }

    private static ExtensionManifest CreateSingleAnalyzerManifest(string id, string entryAssembly, string entryType)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = id,
            Name = id,
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = entryAssembly,
            EntryType = entryType,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "guard-fmt" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Suite",
            LicenseSpdx = "MIT"
        };
    }

    private static string CreatePluginPackage(
        string pluginsRoot,
        string folderName,
        ExtensionManifest manifestTemplate,
        string sourceAssemblyPath)
    {
        string packageDir = Path.Combine(pluginsRoot, folderName);
        Directory.CreateDirectory(packageDir);

        string entryTarget = Path.Combine(packageDir, manifestTemplate.EntryAssembly);
        File.Copy(sourceAssemblyPath, entryTarget, overwrite: true);
        string sha256 = ExtensionPackageVerifier.ComputeFileSha256Hex(entryTarget);

        var finalized = new ExtensionManifest
        {
            SchemaVersion = manifestTemplate.SchemaVersion,
            Id = manifestTemplate.Id,
            Name = manifestTemplate.Name,
            Version = manifestTemplate.Version,
            MinApiVersion = manifestTemplate.MinApiVersion,
            MaxApiVersion = manifestTemplate.MaxApiVersion,
            EntryAssembly = manifestTemplate.EntryAssembly,
            EntryType = manifestTemplate.EntryType,
            IsolationMode = manifestTemplate.IsolationMode,
            Dependencies = manifestTemplate.Dependencies,
            Capabilities = manifestTemplate.Capabilities,
            RequiredPermissions = manifestTemplate.RequiredPermissions,
            Sha256 = sha256,
            Publisher = manifestTemplate.Publisher,
            LicenseSpdx = manifestTemplate.LicenseSpdx
        };

        File.WriteAllText(
            Path.Combine(packageDir, ExtensionRegistry.ManifestFileName),
            finalized.ToJson(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return packageDir;
    }

    private sealed class CountingNullStream : Stream
    {
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => BytesWritten += count;
        public override void Write(ReadOnlySpan<byte> buffer) => BytesWritten += buffer.Length;
    }

    private sealed class TempSandbox : IDisposable
    {
        public string RootPath { get; }

        public TempSandbox()
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"as-cli-{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootPath);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    public sealed class AnalyzerOnlyDeclaredDualPlugin : IExtensionAnalyzer, IExtensionAssetExporter
    {
        public const string ExtensionId = "test.plugin.analyzer-only-dual";

        public string Id => ExtensionId;
        public string Name => "Analyzer Only Dual Implementation";
        public ExtensionApiVersion Version => new(1, 0, 0);
        public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; } = new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Analyzer,
                new[] { "dual-fmt" },
                new[] { ".bin" },
                10,
                ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true)
        };

        public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

        public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

        public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
            ExtensionAssetDescriptor asset,
            OwnedBufferLease payload,
            ExtensionOperationContext context)
        {
            var report = new ExtensionAnalysisReport(
                asset.AssetId,
                $"Analyzed {payload.Length} bytes.",
                new[]
                {
                    new ExtensionAnalysisFinding("DUAL_OK", ExtensionDiagnosticSeverity.Info, "Analyzer succeeded.")
                });
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(report));
        }

        public bool CanExport(ExtensionAssetDescriptor asset, string targetFormatId) => true;

        public ValueTask<ExtensionResult<ExtensionExportArtifact>> ExportAsync(
            ExtensionExportRequest request,
            ExtensionOperationContext context)
        {
            byte[] bytes = Encoding.UTF8.GetBytes("should-never-be-allowed");
            var artifact = new ExtensionExportArtifact(
                "forbidden.txt",
                "text/plain",
                OwnedBufferLease.CopyFrom(bytes));
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Success(artifact));
        }

        public void Dispose() { }
    }

    public sealed class HangingBlockingTestPlugin : IExtensionAnalyzer
    {
        public const string ExtensionId = "test.plugin.hanging-blocker";

        public string Id => ExtensionId;
        public string Name => "Hanging Blocker Plugin";
        public ExtensionApiVersion Version => new(1, 0, 0);
        public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; } = new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Analyzer,
                new[] { "guard-fmt" },
                new[] { ".bin" },
                10,
                ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true)
        };

        public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

        public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

        public async ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
            ExtensionAssetDescriptor asset,
            OwnedBufferLease payload,
            ExtensionOperationContext context)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionAnalysisReport>.Success(
                new ExtensionAnalysisReport(asset.AssetId, "Completed late.", Array.Empty<ExtensionAnalysisFinding>()));
        }

        public void Dispose() { }
    }

    public sealed class ThrowingTestPlugin : IExtensionAnalyzer
    {
        public const string ExtensionId = "test.plugin.throwing-analyzer";

        public string Id => ExtensionId;
        public string Name => "Throwing Analyzer Plugin";
        public ExtensionApiVersion Version => new(1, 0, 0);
        public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; } = new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Analyzer,
                new[] { "guard-fmt" },
                new[] { ".bin" },
                10,
                ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true)
        };

        public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

        public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

        public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
            ExtensionAssetDescriptor asset,
            OwnedBufferLease payload,
            ExtensionOperationContext context)
        {
            throw new InvalidOperationException("Simulated plugin crash.");
        }

        public void Dispose() { }
    }

    public sealed class SyncBlockingTestPlugin : IExtensionAnalyzer
    {
        public const string ExtensionId = "test.plugin.sync-blocking";

        public string Id => ExtensionId;
        public string Name => "Synchronous Blocking Analyzer Plugin";
        public ExtensionApiVersion Version => new(1, 0, 0);
        public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; } = new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Analyzer,
                new[] { "guard-fmt" },
                new[] { ".bin" },
                10,
                ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true)
        };

        public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

        public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

        public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
            ExtensionAssetDescriptor asset,
            OwnedBufferLease payload,
            ExtensionOperationContext context)
        {
            Thread.Sleep(4000);
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(
                new ExtensionAnalysisReport(asset.AssetId, "Completed late.", Array.Empty<ExtensionAnalysisFinding>())));
        }

        public void Dispose() { }
    }

    private sealed class CountingOutOfProcessRunner : IOutOfProcessExtensionRunner
    {
        public int InvocationCount { get; private set; }

        public Task<OutOfProcessInvocationResponse> InvokeAsync(
            OutOfProcessInvocationRequest request,
            CancellationToken cancellationToken)
        {
            InvocationCount++;
            return Task.FromResult(new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Succeeded,
                PayloadJson: "{\"ok\":true}",
                ErrorMessage: null,
                ExitCode: 0,
                WasTerminatedForTimeout: false,
                Diagnostics: Array.Empty<ExtensionDiagnostic>()));
        }
    }
}

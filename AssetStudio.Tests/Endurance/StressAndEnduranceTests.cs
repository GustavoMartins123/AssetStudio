#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using Xunit;

namespace AssetStudio.Tests.Endurance;

[Collection("ProjectCloseMemoryRelease")]
public sealed class StressAndEnduranceTests
{
    private static void AssertVerdictPassed(EnduranceScenarioResult result)
    {
        Assert.True(
            result.Verdict.Passed,
            $"Scenario '{result.ScenarioName}' failed ({result.Verdict.OverallClassification}): " +
            string.Join(" | ", result.Verdict.FailureReasons));
        Assert.Empty(result.Verdict.SurvivingWeakReferences);
    }

    [Fact]
    public async Task ProjectOpenClose_100Cycles_ReleasesObjectsUnlocksDirectoriesAndStaysStable()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunProjectOpenCloseStressAsync(cycles: 100);
        Assert.Equal(100, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.SqliteResidualWalShmFiles);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task TabSwitch_1000Cycles_MaintainsStableEventsAndReleasesClosedTabScopes()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunTabSwitchStressAsync(cycles: 1000);
        Assert.Equal(1000, result.CompletedIterations);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task AssetSelection_10000Cycles_MaintainsStableHeapAndPendingRequests()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunAssetSelectionStressAsync(cycles: 10000);
        Assert.Equal(10000, result.CompletedIterations);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task FilterChange_10000Cycles_MaintainsStableHeapAndSearchState()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunFilterChangeStressAsync(cycles: 10000);
        Assert.Equal(10000, result.CompletedIterations);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task GalleryNavigation_ContinuousSlidingWindow_TrimsCleanlyWithZeroWalResiduals()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunGalleryNavigationStressAsync(cycles: 250);
        Assert.Equal(250, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.SqliteResidualWalShmFiles);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task HierarchyExpandCollapse_RepeatedCycles_ReleasesSubscriptionsCleanly()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunHierarchyExpandCollapseStressAsync(cycles: 200);
        Assert.Equal(200, result.CompletedIterations);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task AnimationPlayback_ContinuousTicks_DisposesConvertersAndCachesCleanly()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunAnimationPlaybackStressAsync(ticks: 600);
        Assert.Equal(600, result.CompletedIterations);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task ModelSwitching_RealUnityBundles_CollectsDisposedConverters()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunModelSwitchingStressAsync(cycles: 60);
        Assert.Equal(60, result.CompletedIterations);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task MaterialSwitching_RealShadersAndMaterials_ReturnsCachesToBaseline()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunMaterialSwitchingStressAsync(cycles: 120);
        Assert.Equal(120, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.ShaderCacheTextureCount);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task SceneSwitching_EphemeralBundles_ReleasesHandlesAndCachesCleanly()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunSceneSwitchingStressAsync(cycles: 40);
        Assert.Equal(40, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.ShaderCacheTextureCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task AudioPlayback_SilentHeadlessSwitching_DisposesSinksWithZeroTempResiduals()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunAudioPlaybackStressAsync(cycles: 80);
        Assert.Equal(80, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task VideoPlayback_HeadlessSwitching_ReturnsPooledBuffersAndDrainsTeardownQueue()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunVideoPlaybackStressAsync(cycles: 60);
        Assert.Equal(60, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.BufferRetainedBytes);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task Cancellation_RepeatedAcrossSubsystems_LeavesZeroLeakedTasksOrScopes()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunCancellationStressAsync(cycles: 100);
        Assert.Equal(100, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.CoordinatorQueuedTasks);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task ConsecutiveExports_RealFixtures_LeavesZeroTempResiduals()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunConsecutiveExportsStressAsync(cycles: 25);
        Assert.Equal(25, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task ConsecutiveEdits_CommitAndRollbackTransactions_PreservesDiskIntegrity()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunConsecutiveEditsStressAsync(cycles: 40);
        Assert.Equal(40, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Fact]
    public async Task IndexRebuildAndReopen_ConsecutiveCycles_UnlocksDirectoriesWithZeroWalResiduals()
    {
        EnduranceScenarioResult result = await EnduranceScenarioCatalog.RunIndexRebuildAndReopenStressAsync(cycles: 25);
        Assert.Equal(25, result.CompletedIterations);
        Assert.Equal(0, result.PostCleanupSample.SqliteResidualWalShmFiles);
        Assert.Equal(0, result.PostCleanupSample.TempFileCount);
        AssertVerdictPassed(result);
    }

    [Trait("Category", "Endurance")]
    [Theory]
    [InlineData("15m", EnduranceDurationProfile.Minutes15, 15, 1)]
    [InlineData("1h", EnduranceDurationProfile.Hours1, 60, 1)]
    [InlineData("4h", EnduranceDurationProfile.Hours4, 240, 1)]
    [InlineData("8h", EnduranceDurationProfile.Hours8, 480, 2)]
    [InlineData("12h", EnduranceDurationProfile.Hours12, 720, 3)]
    public void EnduranceDurationProfiles_ParseAndSegmentAcrossAllSupportedProfiles(
        string token,
        EnduranceDurationProfile expectedProfile,
        int expectedMinutes,
        int expectedSegmentsForFourHourWindow)
    {
        Assert.True(EnduranceDurationProfiles.TryParse(token, out EnduranceDurationProfile parsed));
        Assert.Equal(expectedProfile, parsed);
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), EnduranceDurationProfiles.GetDuration(parsed));
        Assert.Equal(
            expectedSegmentsForFourHourWindow,
            EnduranceDurationProfiles.GetRecommendedSegmentCount(parsed, TimeSpan.FromHours(4)));
    }

    [Trait("Category", "Endurance")]
    [Fact]
    public void EnduranceCheckpoint_RoundTripsAcrossSegmentedProfiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"as_endur_ckpt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string checkpointPath = Path.Combine(tempDir, "checkpoint.json");
            EnduranceResourceSample sample = EnduranceResourceMonitor.CaptureSample(3, "segment-check");
            var state = new EnduranceCheckpointState(
                SchemaVersion: EnduranceCheckpointStore.CurrentSchemaVersion,
                Seed: 1337,
                ProfileName: EnduranceDurationProfile.Hours8.ToString(),
                AccumulatedElapsedSeconds: 14400.5,
                TotalCompletedIterations: 420,
                ScenarioIterations: new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
                {
                    [EnduranceScenarioCatalog.ProjectOpenCloseName] = 20,
                    [EnduranceScenarioCatalog.TabSwitchName] = 400
                },
                Samples: new List<EnduranceResourceSample> { sample },
                SavedUtc: DateTimeOffset.UtcNow);

            EnduranceCheckpointStore.Save(checkpointPath, state);
            Assert.True(EnduranceCheckpointStore.TryLoad(checkpointPath, out EnduranceCheckpointState? loaded));
            Assert.NotNull(loaded);
            Assert.Equal(state.Seed, loaded!.Seed);
            Assert.Equal(state.ProfileName, loaded.ProfileName);
            Assert.Equal(state.AccumulatedElapsedSeconds, loaded.AccumulatedElapsedSeconds);
            Assert.Equal(state.TotalCompletedIterations, loaded.TotalCompletedIterations);
            Assert.Equal(state.ScenarioIterations[EnduranceScenarioCatalog.TabSwitchName], loaded.ScenarioIterations[EnduranceScenarioCatalog.TabSwitchName]);
            Assert.Single(loaded.Samples);
            Assert.Equal(sample.StepIndex, loaded.Samples[0].StepIndex);
            EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(tempDir);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Trait("Category", "Endurance")]
    [Fact]
    public async Task EnduranceSoak_ConfigurableDurationProfile_MaintainsStabilityAcrossAllScenarios()
    {
        EnduranceOptions options = EnduranceOptions.FromEnvironment();
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;

        string scratchDir = Path.Combine(Path.GetTempPath(), $"as_endur_soak_{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchDir);
        try
        {
            string reportDir = !string.IsNullOrWhiteSpace(options.ReportDirectory)
                ? Path.GetFullPath(options.ReportDirectory!)
                : Path.Combine(scratchDir, "reports");
            Directory.CreateDirectory(reportDir);

            bool hasExplicitCheckpointPath = !string.IsNullOrWhiteSpace(options.CheckpointPath);
            string checkpointPath = hasExplicitCheckpointPath
                ? Path.GetFullPath(options.CheckpointPath!)
                : Path.Combine(reportDir, "endurance-checkpoint.json");

            string soakTempRoot = Path.Combine(scratchDir, "temp");
            Directory.CreateDirectory(soakTempRoot);

            using var gpuTelemetryHub = new GpuMemoryTelemetryHub();
            using var previewDevicePool = new SharedPreviewDevicePool();
            previewDevicePool.AttachTelemetryHub(gpuTelemetryHub);
            var soakMonitorContext = new EnduranceMonitorContext
            {
                IsolatedTempRoot = soakTempRoot,
                BufferBytesProvider = static () => BigArrayPool<byte>.RetainedLargeBufferBytes,
                VramProvider = () => EnduranceScenarioCatalog.ReadGpuTelemetrySnapshot(gpuTelemetryHub),
                GraphicsProvider = () => (
                    previewDevicePool.ActiveLeaseCount,
                    previewDevicePool.PooledDeviceCount,
                    previewDevicePool.DeviceDiscardCount,
                    ShaderPreviewSceneCache.Shared.TextureCount,
                    ShaderPreviewSceneCache.Shared.TextureBytes)
            };

            int seed = options.Seed;
            double priorElapsedSeconds = 0.0;
            long totalIterations = 0;
            var scenarioIterations = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var allSamples = new List<EnduranceResourceSample>();
            var segmentSamples = new List<EnduranceResourceSample>();
            bool resumedFromCheckpoint = false;

            if (hasExplicitCheckpointPath
                && EnduranceCheckpointStore.TryLoad(checkpointPath, out EnduranceCheckpointState? existing)
                && existing != null)
            {
                resumedFromCheckpoint = true;
                seed = existing.Seed;
                priorElapsedSeconds = existing.AccumulatedElapsedSeconds;
                totalIterations = existing.TotalCompletedIterations;
                foreach (KeyValuePair<string, long> kvp in existing.ScenarioIterations)
                {
                    scenarioIterations[kvp.Key] = kvp.Value;
                }

                allSamples.AddRange(existing.Samples);
            }

            IReadOnlyList<string> enabledScenarios = ResolveEnabledScenarios(options.ScenarioFilter);
            Assert.NotEmpty(enabledScenarios);

            TimeSpan profileDuration = options.DurationOverride
                ?? EnduranceDurationProfiles.GetDuration(options.Profile);
            TimeSpan targetDuration = profileDuration > TimeSpan.Zero ? profileDuration : TimeSpan.FromSeconds(3);
            TimeSpan remainingTotal = targetDuration - TimeSpan.FromSeconds(priorElapsedSeconds);
            TimeSpan segmentCap = options.SegmentDuration.HasValue && options.SegmentDuration.Value > TimeSpan.Zero
                ? options.SegmentDuration.Value
                : targetDuration;
            TimeSpan thisRunBudget = remainingTotal <= TimeSpan.Zero
                ? TimeSpan.Zero
                : (remainingTotal < segmentCap ? remainingTotal : segmentCap);

            var tracker = new EnduranceOwnershipTracker();
            int runSeed = unchecked(options.Seed + (int)totalIterations + (resumedFromCheckpoint ? 7919 : 0));
            var rng = new Random(runSeed);

            // Warm up all enabled subsystems once in a cold process before capturing the steady-state baseline.
            for (int i = 0; i < enabledScenarios.Count; i++)
            {
                string warmupName = enabledScenarios[i];
                int warmupIterations = Math.Max(1, EnduranceScenarioCatalog.GetDefaultSoakSliceIterations(warmupName) / 4);
                EnduranceScenarioResult warmupResult = await EnduranceScenarioCatalog.RunByNameAsync(
                    warmupName,
                    warmupIterations,
                    rng.Next(),
                    tracker);
                Assert.True(warmupResult.CompletedIterations > 0);
            }

            ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);
            BigArrayPool<byte>.TrimLargeBuffers();
            Assert.Empty(tracker.VerifyAndPruneCollectedAfterGc());

            var runWatch = Stopwatch.StartNew();
            int stepIndex = allSamples.Count;
            EnduranceResourceSample baselineSample = EnduranceResourceMonitor.CaptureSample(
                stepIndex++,
                "soak-baseline",
                soakMonitorContext,
                forceFullGc: true);
            segmentSamples.Add(baselineSample);
            allSamples.Add(baselineSample);

            bool completedAtLeastOneRound = false;
            int roundNumber = 0;
            while (!completedAtLeastOneRound || runWatch.Elapsed < thisRunBudget)
            {
                string[] ordered = enabledScenarios.OrderBy(_ => rng.Next()).ToArray();
                for (int i = 0; i < ordered.Length; i++)
                {
                    string name = ordered[i];
                    int sliceIterations = EnduranceScenarioCatalog.GetDefaultSoakSliceIterations(name);
                    EnduranceScenarioResult sliceResult = await EnduranceScenarioCatalog.RunByNameAsync(
                        name,
                        sliceIterations,
                        rng.Next(),
                        tracker);
                    AssertVerdictPassed(sliceResult);

                    totalIterations += sliceResult.CompletedIterations;
                    scenarioIterations[name] = scenarioIterations.TryGetValue(name, out long prev)
                        ? prev + sliceResult.CompletedIterations
                        : sliceResult.CompletedIterations;
                }

                completedAtLeastOneRound = true;
                roundNumber++;
                IReadOnlyList<string> roundSurvivors = tracker.VerifyAndPruneCollectedAfterGc();
                Assert.Empty(roundSurvivors);

                EnduranceResourceSample roundSample = EnduranceResourceMonitor.CaptureSample(
                    stepIndex++,
                    $"soak-round-{roundNumber}",
                    soakMonitorContext);
                segmentSamples.Add(roundSample);
                allSamples.Add(roundSample);

                EnduranceCheckpointStore.Save(
                    checkpointPath,
                    new EnduranceCheckpointState(
                        SchemaVersion: EnduranceCheckpointStore.CurrentSchemaVersion,
                        Seed: seed,
                        ProfileName: options.Profile.ToString(),
                        AccumulatedElapsedSeconds: priorElapsedSeconds + runWatch.Elapsed.TotalSeconds,
                        TotalCompletedIterations: totalIterations,
                        ScenarioIterations: new Dictionary<string, long>(scenarioIterations, StringComparer.OrdinalIgnoreCase),
                        Samples: new List<EnduranceResourceSample>(allSamples),
                        SavedUtc: DateTimeOffset.UtcNow));

                if (runWatch.Elapsed >= thisRunBudget)
                {
                    break;
                }
            }

            IReadOnlyList<string> survivingWeakRefs = tracker.VerifyAndPruneCollectedAfterGc();
            EnduranceResourceSample postCleanup = EnduranceResourceMonitor.CaptureSample(
                stepIndex,
                "soak-post-cleanup",
                soakMonitorContext,
                forceFullGc: true);
            EnduranceStabilityVerdict overallVerdict = EnduranceLeakClassifier.Analyze(
                segmentSamples,
                postCleanup,
                survivingWeakRefs);

            var report = new EnduranceRunReport(
                SchemaVersion: EnduranceReportWriter.CurrentSchemaVersion,
                StartedUtc: startedUtc,
                FinishedUtc: DateTimeOffset.UtcNow,
                ProfileName: options.Profile.ToString(),
                Seed: seed,
                TotalIterations: totalIterations,
                ScenarioIterations: scenarioIterations,
                Verdict: overallVerdict,
                Samples: allSamples);

            string reportJsonPath = Path.Combine(reportDir, "endurance-report.json");
            string reportSummaryPath = Path.Combine(reportDir, "endurance-summary.md");
            EnduranceReportWriter.WriteJson(reportJsonPath, report);
            EnduranceReportWriter.WriteSummary(reportSummaryPath, report);
            Assert.True(File.Exists(reportJsonPath));
            Assert.True(File.Exists(reportSummaryPath));
            Assert.True(File.Exists(checkpointPath));
            string summary = File.ReadAllText(reportSummaryPath);
            Assert.Contains("AssetStudio Endurance Report", summary, StringComparison.Ordinal);

            Assert.True(
                overallVerdict.Passed,
                $"Endurance soak failed ({overallVerdict.OverallClassification}): {string.Join(" | ", overallVerdict.FailureReasons)}");
            Assert.Empty(overallVerdict.SurvivingWeakReferences);
        }
        finally
        {
            if (Directory.Exists(scratchDir))
            {
                Directory.Delete(scratchDir, recursive: true);
            }
        }
    }

    private static IReadOnlyList<string> ResolveEnabledScenarios(string? scenarioFilter)
    {
        if (string.IsNullOrWhiteSpace(scenarioFilter)
            || string.Equals(scenarioFilter.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            return EnduranceScenarioCatalog.AllScenarioNames;
        }

        string[] requested = scenarioFilter
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var set = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        return EnduranceScenarioCatalog.AllScenarioNames
            .Where(set.Contains)
            .ToArray();
    }
}

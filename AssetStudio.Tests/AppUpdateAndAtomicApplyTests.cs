#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using AssetStudio.Updates;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AppUpdateAndAtomicApplyTests
{
    [Fact]
    public void SemanticVersion_ParsesAndComparesStableAndPrereleaseCorrectly()
    {
        Assert.True(SemanticVersion.TryParse("v0.24.0", out var v0240));
        Assert.True(SemanticVersion.TryParse("0.25.0-rc.1+abc123", out var rc1));
        Assert.True(SemanticVersion.TryParse("0.25.0-rc.2", out var rc2));
        Assert.True(SemanticVersion.TryParse("0.25.0", out var v0250));

        Assert.Equal("0.24.0", v0240!.NormalizedString);
        Assert.Equal("v0.24.0", v0240.PrefixedString);
        Assert.True(v0240 < rc1!);
        Assert.True(rc1 < rc2!);
        Assert.True(rc2 < v0250!);
        Assert.Equal(0, SemanticVersion.Parse("0.25.0+meta1").CompareTo(SemanticVersion.Parse("v0.25.0+meta2")));

        Assert.False(SemanticVersion.TryParse("", out _));
        Assert.False(SemanticVersion.TryParse("not-a-version", out _));
        Assert.False(SemanticVersion.TryParse("1.2.3-", out _));
    }

    [Fact]
    public void Sha256SumsParser_ParsesValidEntriesAndIgnoresMalformedLines()
    {
        var hashA = new string('a', 64);
        var hashB = new string('B', 64);
        var text = $"""
            # comment line
            {hashA}  AssetStudio-linux-x64-0.25.0.tar.gz
            {hashB} *./AssetStudio-win-x64-0.25.0.zip
            short123  ignored.zip
            nothexzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz  bad.zip
            """;

        var parsed = Sha256SumsParser.Parse(text);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(hashA, parsed["AssetStudio-linux-x64-0.25.0.tar.gz"]);
        Assert.Equal(hashB.ToLowerInvariant(), parsed["AssetStudio-win-x64-0.25.0.zip"]);
    }

    [Fact]
    public async Task GitHubReleaseClient_ParsesReleasesEnforcesHttpsAndFiltersPrereleasesAndDrafts()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/releases/tags/v0.25.0", StringComparison.Ordinal))
            {
                const string tagJson = """
                {
                  "tag_name": "v0.25.0",
                  "name": "AssetStudio v0.25.0",
                  "body": "Tagged release",
                  "html_url": "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.25.0",
                  "prerelease": false,
                  "draft": false,
                  "published_at": "2026-12-10T10:00:00Z",
                  "assets": []
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tagJson, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/releases/tags/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                const string latestJson = """
                {
                  "tag_name": "v0.25.0",
                  "name": "AssetStudio v0.25.0",
                  "body": "### Highlights\n- In-app updates",
                  "html_url": "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.25.0",
                  "prerelease": false,
                  "draft": false,
                  "published_at": "2026-12-10T10:00:00Z",
                  "assets": [
                    {
                      "name": "AssetStudio-linux-x64-0.25.0.tar.gz",
                      "browser_download_url": "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.25.0/AssetStudio-linux-x64-0.25.0.tar.gz",
                      "size": 12345,
                      "content_type": "application/gzip"
                    },
                    {
                      "name": "SHA256SUMS.txt",
                      "browser_download_url": "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.25.0/SHA256SUMS.txt",
                      "size": 256,
                      "content_type": "text/plain"
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(latestJson, Encoding.UTF8, "application/json")
                };
            }

            const string allReleasesJson = """
            [
              {
                "tag_name": "v0.27.0",
                "name": "Draft release",
                "draft": true,
                "prerelease": false,
                "html_url": "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.27.0",
                "assets": []
              },
              {
                "tag_name": "v0.26.0-rc.1",
                "name": "AssetStudio v0.26.0-rc.1",
                "draft": false,
                "prerelease": true,
                "html_url": "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.26.0-rc.1",
                "assets": []
              },
              {
                "tag_name": "v0.25.0",
                "name": "AssetStudio v0.25.0",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.25.0",
                "assets": []
              }
            ]
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(allReleasesJson, Encoding.UTF8, "application/json")
            };
        });

        using var client = new GitHubReleaseClient("0.24.0", handler: handler);

        var stable = await client.GetLatestReleaseAsync(includePrereleases: false);
        Assert.NotNull(stable);
        Assert.Equal("0.25.0", stable!.Version.NormalizedString);
        Assert.Equal(2, stable.Assets.Count);

        var withPre = await client.GetLatestReleaseAsync(includePrereleases: true);
        Assert.NotNull(withPre);
        Assert.Equal("0.26.0-rc.1", withPre!.Version.NormalizedString);
        Assert.True(withPre.IsPrerelease);

        var byTag = await client.GetReleaseByTagAsync("0.25.0");
        Assert.NotNull(byTag);
        Assert.Equal("v0.25.0", byTag!.TagName);

        var missingTag = await client.GetReleaseByTagAsync("0.99.9");
        Assert.Null(missingTag);

        // Enforce HTTPS and trusted hosts for download calls.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadTextAsync("http://github.com/GustavoMartins123/AssetStudio/releases/download/v0.25.0/SHA256SUMS.txt"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadTextAsync("https://evil.example.com/SHA256SUMS.txt"));
    }

    [Fact]
    public void EnvironmentDetectorAndAssetSelection_HandlesAllInstallKindsSafely()
    {
        var tempRoot = CreateTempDirectory("env_detect");
        try
        {
            var release = BuildSyntheticRelease("0.25.0");
            var updatesRoot = Path.Combine(tempRoot, "Updates");

            var winEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                Path.Combine(tempRoot, "WinInstall"),
                Path.Combine(tempRoot, "WinInstall", "AssetStudio.Avalonia.exe"),
                appImagePath: null,
                updatesRoot,
                isWindows: true,
                isLinux: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);
            Assert.Equal(AppUpdateInstallKind.WindowsPortableZip, winEnv.InstallKind);
            var winSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, winEnv);
            Assert.True(winSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio-win-x64-0.25.0.zip", winSel.TargetAsset!.Name);

            var appImageEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                Path.Combine(tempRoot, "mount"),
                Path.Combine(tempRoot, "mount", "AssetStudio.Avalonia"),
                appImagePath: Path.Combine(tempRoot, "AssetStudio-0.24.0-x86_64.AppImage"),
                updatesRoot,
                isWindows: false,
                isLinux: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);
            Assert.Equal(AppUpdateInstallKind.LinuxAppImage, appImageEnv.InstallKind);
            var appImgSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, appImageEnv);
            Assert.True(appImgSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio-0.25.0-x86_64.AppImage", appImgSel.TargetAsset!.Name);

            var debEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                "/usr/lib/assetstudio",
                "/usr/lib/assetstudio/AssetStudio.Avalonia",
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: false);
            Assert.Equal(AppUpdateInstallKind.LinuxDebianPackage, debEnv.InstallKind);
            var debSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, debEnv);
            Assert.False(debSel.CanSelfUpdateInPlace);
            Assert.Equal("assetstudio_0.25.0_amd64.deb", debSel.TargetAsset!.Name);

            var devEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                Path.Combine(tempRoot, "repo", "AssetStudio.Avalonia", "bin", "Release", "net11.0"),
                Path.Combine(tempRoot, "repo", "AssetStudio.Avalonia", "bin", "Release", "net11.0", "AssetStudio.Avalonia"),
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: true,
                isWritableOverride: true);
            Assert.Equal(AppUpdateInstallKind.DevelopmentBuild, devEnv.InstallKind);
            Assert.False(AppUpdatePackageManager.SelectAssetForEnvironment(release, devEnv).CanSelfUpdateInPlace);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task PackageManager_RejectsSha256MismatchAndZipSlipWithoutTouchingLiveInstall()
    {
        var tempRoot = CreateTempDirectory("pkg_security");
        try
        {
            var installDir = Path.Combine(tempRoot, "Install");
            Directory.CreateDirectory(installDir);
            var liveExe = Path.Combine(installDir, "AssetStudio.Avalonia.exe");
            File.WriteAllText(liveExe, "LIVE-V0.24.0");

            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                installDir,
                liveExe,
                appImagePath: null,
                Path.Combine(tempRoot, "Updates"),
                isWindows: true,
                isLinux: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            // 1. Checksum mismatch must fail and leave liveExe untouched.
            var goodZipBytes = BuildZipBytes(new Dictionary<string, string>
            {
                ["AssetStudio.Avalonia.exe"] = "NEW-V0.25.0"
            });
            var badChecksums = $"{new string('0', 64)}  AssetStudio-win-x64-0.25.0.zip\n";
            var fakeClient = new FakeReleaseClient(
                BuildSyntheticRelease("0.25.0"),
                badChecksums,
                goodZipBytes);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AppUpdatePackageManager.DownloadAndStageUpdateAsync(fakeClient, fakeClient.Release!, env));

            Assert.Equal("LIVE-V0.24.0", File.ReadAllText(liveExe));
            Assert.False(File.Exists(env.PendingManifestPath));

            // 2. Zip-slip entry must fail even when SHA-256 matches!
            var evilZipBytes = BuildZipBytes(new Dictionary<string, string>
            {
                ["../../escape.txt"] = "pwned",
                ["AssetStudio.Avalonia.exe"] = "NEW-V0.25.0"
            });
            var evilSha = Convert.ToHexStringLower(SHA256.HashData(evilZipBytes));
            var evilClient = new FakeReleaseClient(
                BuildSyntheticRelease("0.25.0"),
                $"{evilSha}  AssetStudio-win-x64-0.25.0.zip\n",
                evilZipBytes);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AppUpdatePackageManager.DownloadAndStageUpdateAsync(evilClient, evilClient.Release!, env));

            Assert.Equal("LIVE-V0.24.0", File.ReadAllText(liveExe));
            Assert.False(File.Exists(Path.Combine(tempRoot, "escape.txt")));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task Coordinator_AutoDownloadStagesWithoutOverwritingLiveInstance_AndManualModeTriggersPopup()
    {
        var tempRoot = CreateTempDirectory("coord_modes");
        try
        {
            var installDir = Path.Combine(tempRoot, "Install");
            Directory.CreateDirectory(installDir);
            var liveExe = Path.Combine(installDir, "AssetStudio.Avalonia.exe");
            File.WriteAllText(liveExe, "LIVE-INSTANCE-0.24.0");

            var zipBytes = BuildZipBytes(new Dictionary<string, string>
            {
                ["AssetStudio-win-x64-0.25.0/AssetStudio.Avalonia.exe"] = "NEW-BINARY-0.25.0",
                ["AssetStudio-win-x64-0.25.0/AssetStudio.dll"] = "NEW-DLL-0.25.0"
            });
            var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            var release = BuildSyntheticRelease("0.25.0");
            var fakeClient = new FakeReleaseClient(release, $"{sha}  AssetStudio-win-x64-0.25.0.zip\n", zipBytes);

            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                installDir,
                liveExe,
                appImagePath: null,
                Path.Combine(tempRoot, "Updates"),
                isWindows: true,
                isLinux: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            // A) Manual mode (AutoDownloadUpdates = false): raises popup, does NOT download or touch live files!
            var manualSettings = new AppSettings
            {
                CheckForUpdatesOnStartup = true,
                AutoDownloadUpdates = false
            };
            var popupCount = 0;
            using (var manualCoordinator = new AppUpdateCoordinator(
                fakeClient,
                env,
                () => manualSettings,
                s => manualSettings = s))
            {
                manualCoordinator.StartupUpdatePromptRequested += _ => popupCount++;
                var res = await manualCoordinator.RunStartupCheckOnceAsync();
                Assert.NotNull(res);
                Assert.Equal(AppUpdateCheckStatus.UpdateAvailable, res!.Status);
                Assert.Equal(1, popupCount);
                Assert.Equal(0, fakeClient.FileDownloadCount);
                Assert.Equal(AppUpdateSessionStage.UpdateAvailable, manualCoordinator.GetSnapshot().Stage);

                // Skipping version prevents popup on next startup check, while manual check still finds it.
                manualCoordinator.SkipAvailableVersion();
                Assert.Equal("0.25.0", manualSettings.SkippedUpdateVersion);
            }

            // B) Auto-download mode (AutoDownloadUpdates = true, unskipped): stages silently in background,
            // NEVER overwrites running instance, NEVER launches applier until explicit user Restart & Update!
            manualSettings.SkippedUpdateVersion = string.Empty;
            manualSettings.AutoDownloadUpdates = true;
            var launcher = new RecordingProcessLauncher();
            var shutdownPrepared = false;
            var shutdownRequested = false;

            using var autoCoordinator = new AppUpdateCoordinator(
                fakeClient,
                env,
                () => manualSettings,
                s => manualSettings = s,
                launcher);

            var autoPopupCount = 0;
            autoCoordinator.StartupUpdatePromptRequested += _ => autoPopupCount++;

            var autoRes = await autoCoordinator.RunStartupCheckOnceAsync();
            Assert.NotNull(autoRes);
            Assert.Equal(0, autoPopupCount);
            Assert.Equal(1, fakeClient.FileDownloadCount);
            Assert.Equal(AppUpdateSessionStage.StagedPendingRestart, autoCoordinator.GetSnapshot().Stage);
            Assert.Empty(launcher.LaunchedProcesses);

            // Running instance MUST still be untouched v0.24.0!
            Assert.Equal("LIVE-INSTANCE-0.24.0", File.ReadAllText(liveExe));

            // ViewModel reflects staged restart-ready state cleanly.
            using var vm = new AppUpdateViewModel(autoCoordinator, () => manualSettings);
            Assert.True(vm.IsUpdateStaged);
            Assert.True(vm.IsRestartBannerVisible);
            Assert.Contains("v0.25.0", vm.RestartBannerText);
            Assert.True(vm.AutoDownloadUpdates);

            // Explicit user click on Restart & Update flushes DBs, generates Windows PowerShell update script, and requests shutdown!
            var plan = await autoCoordinator.RequestRestartAndApplyAsync(
                prepareForShutdownAsync: () => { shutdownPrepared = true; return Task.CompletedTask; },
                shutdownApplication: () => shutdownRequested = true);

            Assert.True(shutdownPrepared);
            Assert.True(shutdownRequested);
            Assert.Single(launcher.LaunchedProcesses);
            Assert.True(File.Exists(plan.ScriptPath));
            var psScript = File.ReadAllText(plan.ScriptPath);
            Assert.Contains("Move-Item -LiteralPath $TargetDir -Destination $BackupDir", psScript);
            Assert.Contains("Move-Item -LiteralPath $NewDir -Destination $TargetDir", psScript);
            Assert.Contains("Write-UpdateState 'RolledBack'", psScript);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LinuxAtomicApplier_RealTarGzSwapAndSimulatedFailureRollback_WorkEndToEnd()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var tempRoot = CreateTempDirectory("linux_atomic_swap");
        try
        {
            var installDir = Path.Combine(tempRoot, "AssetStudioApp");
            Directory.CreateDirectory(installDir);
            var exePath = Path.Combine(installDir, "AssetStudio.Avalonia");
            File.WriteAllText(exePath, "#!/bin/sh\necho v0.24.0\n");
            File.WriteAllText(Path.Combine(installDir, "old-only.txt"), "old-marker");

            var tarGzBytes = BuildTarGzBytes(new Dictionary<string, string>
            {
                ["AssetStudio-linux-x64-0.25.0/AssetStudio.Avalonia"] = "#!/bin/sh\necho v0.25.0\n",
                ["AssetStudio-linux-x64-0.25.0/new-file.txt"] = "v0.25.0-payload"
            });
            var sha = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
            var release = BuildSyntheticRelease("0.25.0");
            var fakeClient = new FakeReleaseClient(release, $"{sha}  AssetStudio-linux-x64-0.25.0.tar.gz\n", tarGzBytes);

            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var envV24 = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: true,
                processId: 0, // already exited
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            // 1. Stage update -> verify live install is untouched!
            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(fakeClient, release, envV24);
            Assert.Contains("v0.24.0", File.ReadAllText(exePath));
            Assert.True(File.Exists(Path.Combine(installDir, "old-only.txt")));

            // 2. First test SIMULATED SWAP FAILURE -> must roll back cleanly to v0.24.0!
            var failPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, envV24, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            var failExitCode = RunScriptSync(failPlan.ScriptPath, new Dictionary<string, string>
            {
                ["ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL"] = "1"
            });
            Assert.NotEqual(0, failExitCode);

            // Original v0.24.0 installation is 100% restored!
            Assert.Contains("v0.24.0", File.ReadAllText(exePath));
            Assert.True(File.Exists(Path.Combine(installDir, "old-only.txt")));
            Assert.False(File.Exists(Path.Combine(installDir, "new-file.txt")));

            var failReconcile = AtomicUpdateApplier.ReconcileStartupState(envV24);
            Assert.True(failReconcile.PreviousUpdateFailedOrRolledBack);
            Assert.NotNull(failReconcile.PendingStagedUpdate);

            // 3. Now execute REAL SWAP -> replaces directory cleanly and writes Applied state!
            var okPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, envV24, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            var okExitCode = RunScriptSync(okPlan.ScriptPath);
            Assert.Equal(0, okExitCode);

            Assert.Contains("v0.25.0", File.ReadAllText(exePath));
            Assert.Equal("v0.25.0-payload", File.ReadAllText(Path.Combine(installDir, "new-file.txt")));
            Assert.False(File.Exists(Path.Combine(installDir, "old-only.txt")));
            Assert.True(Directory.Exists(okPlan.BackupPath));

            // 4. Startup reconciliation on v0.25.0 confirms update and cleans up old backup!
            var envV25 = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.0"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: true,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            var okReconcile = AtomicUpdateApplier.ReconcileStartupState(envV25);
            Assert.True(okReconcile.JustUpdated);
            Assert.False(okReconcile.PreviousUpdateFailedOrRolledBack);
            Assert.True(okReconcile.CleanedBackup);
            Assert.False(Directory.Exists(okPlan.BackupPath));
            Assert.Null(okReconcile.PendingStagedUpdate);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LinuxAppImageAtomicApplier_ReplacesExecutableAtomicallyAndRollsBackOnFailure()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var tempRoot = CreateTempDirectory("linux_appimage_swap");
        try
        {
            var appImagePath = Path.Combine(tempRoot, "AssetStudio-0.24.0-x86_64.AppImage");
            File.WriteAllText(appImagePath, "#!/bin/sh\necho appimage-v0.24.0\n");

            var newAppImageBytes = Encoding.UTF8.GetBytes("#!/bin/sh\necho appimage-v0.25.0\n");
            var sha = Convert.ToHexStringLower(SHA256.HashData(newAppImageBytes));
            var release = BuildSyntheticRelease("0.25.0");
            var fakeClient = new FakeReleaseClient(release, $"{sha}  AssetStudio-0.25.0-x86_64.AppImage\n", newAppImageBytes);

            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                Path.Combine(tempRoot, "mount"),
                Path.Combine(tempRoot, "mount", "AssetStudio.Avalonia"),
                appImagePath: appImagePath,
                updatesRoot,
                isWindows: false,
                isLinux: true,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(fakeClient, release, env);
            Assert.Contains("appimage-v0.24.0", File.ReadAllText(appImagePath));

            // Simulate swap failure -> rolls back intact.
            var failPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, env, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            Assert.NotEqual(0, RunScriptSync(failPlan.ScriptPath, new Dictionary<string, string> { ["ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL"] = "1" }));
            Assert.Contains("appimage-v0.24.0", File.ReadAllText(appImagePath));

            // Real swap succeeds and sets executable bit.
            var okPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, env, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            Assert.Equal(0, RunScriptSync(okPlan.ScriptPath));
            Assert.Contains("appimage-v0.25.0", File.ReadAllText(appImagePath));
            var mode = File.GetUnixFileMode(appImagePath);
            Assert.True((mode & UnixFileMode.UserExecute) != 0);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LinuxAtomicApplier_RefusesToOverwriteWhileTargetPidIsStillRunning()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var tempRoot = CreateTempDirectory("linux_pid_guard");
        Process? sleeper = null;
        try
        {
            sleeper = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/sleep",
                Arguments = "30",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(sleeper);

            var appImagePath = Path.Combine(tempRoot, "AssetStudio.AppImage");
            File.WriteAllText(appImagePath, "RUNNING-V0.24.0");

            var newBytes = Encoding.UTF8.GetBytes("NEW-V0.25.0");
            var sha = Convert.ToHexStringLower(SHA256.HashData(newBytes));
            var release = BuildSyntheticRelease("0.25.0");
            var fakeClient = new FakeReleaseClient(release, $"{sha}  AssetStudio-0.25.0-x86_64.AppImage\n", newBytes);

            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                Path.Combine(tempRoot, "mount"),
                Path.Combine(tempRoot, "mount", "AssetStudio.Avalonia"),
                appImagePath: appImagePath,
                Path.Combine(tempRoot, "Updates"),
                isWindows: false,
                isLinux: true,
                processId: sleeper!.Id,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(fakeClient, release, env);
            var plan = AtomicUpdateApplier.PrepareApplyScript(manifest, env, relaunchAfterApply: false, waitTimeoutSeconds: 1);

            // Override WAIT_TIMEOUT=1 so test finishes quickly (~1s) while verifying PID guard.
            var scriptText = File.ReadAllText(plan.ScriptPath).Replace("WAIT_TIMEOUT=5", "WAIT_TIMEOUT=1", StringComparison.Ordinal);
            File.WriteAllText(plan.ScriptPath, scriptText);

            var exitCode = RunScriptSync(plan.ScriptPath);
            Assert.NotEqual(0, exitCode);
            Assert.Equal("RUNNING-V0.24.0", File.ReadAllText(appImagePath));
        }
        finally
        {
            if (sleeper != null)
            {
                try
                {
                    if (!sleeper.HasExited)
                    {
                        sleeper.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
                sleeper.Dispose();
            }

            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void AppUpdateDialogAxaml_UsesCompiledBindingsAndZeroClickHandlers()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AppUpdateDialog.axaml")))
            {
                repoRoot = current.FullName;
                break;
            }
            current = current.Parent;
        }

        Assert.NotNull(repoRoot);
        var content = File.ReadAllText(Path.Combine(repoRoot!, "AssetStudio.Avalonia", "AppUpdateDialog.axaml"));
        Assert.Contains("x:CompileBindings=\"True\"", content, StringComparison.Ordinal);
        Assert.Contains("x:DataType=\"vm:AppUpdateViewModel\"", content, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\bClick\s*=", content);
    }

    [Fact]
    public async Task Coordinator_StartupCheckDisabled_MakesZeroNetworkCallsAndRestoresExistingStagedManifest()
    {
        var tempRoot = CreateTempDirectory("startup_disabled");
        try
        {
            var installDir = Path.Combine(tempRoot, "Install");
            Directory.CreateDirectory(installDir);
            var exePath = Path.Combine(installDir, "AssetStudio.Avalonia.exe");
            File.WriteAllText(exePath, "V0.24.0");

            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.24.0"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: true,
                isLinux: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true);

            // Pre-stage a valid v0.25.0 manifest from an earlier session.
            var zipBytes = BuildZipBytes(new Dictionary<string, string> { ["AssetStudio.Avalonia.exe"] = "V0.25.0" });
            var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            var stageClient = new FakeReleaseClient(BuildSyntheticRelease("0.25.0"), $"{sha}  AssetStudio-win-x64-0.25.0.zip\n", zipBytes);
            await AppUpdatePackageManager.DownloadAndStageUpdateAsync(stageClient, stageClient.Release!, env);

            var networkClient = new FakeReleaseClient(BuildSyntheticRelease("0.26.0"), string.Empty, Array.Empty<byte>());
            var settings = new AppSettings { CheckForUpdatesOnStartup = false, AutoDownloadUpdates = true };
            using var coordinator = new AppUpdateCoordinator(networkClient, env, () => settings, s => settings = s);

            var res = await coordinator.RunStartupCheckOnceAsync();
            Assert.Null(res);
            Assert.Equal(0, networkClient.GetLatestCallCount);
            Assert.Equal(0, networkClient.FileDownloadCount);

            // Previously staged update is still surfaced so the user can restart to finish applying it!
            var snap = coordinator.GetSnapshot();
            Assert.Equal(AppUpdateSessionStage.StagedPendingRestart, snap.Stage);
            Assert.NotNull(snap.StagedManifest);
            Assert.Equal("0.25.0", snap.StagedManifest!.TargetVersion);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void TarGzExtractor_RejectsPathTraversalAndEscapingSymlinks()
    {
        var tempRoot = CreateTempDirectory("tar_security");
        try
        {
            var destDir = Path.Combine(tempRoot, "dest");

            // 1. Traversal entry
            var badTraversalPath = Path.Combine(tempRoot, "bad_traversal.tar.gz");
            File.WriteAllBytes(badTraversalPath, BuildTarGzBytes(new Dictionary<string, string>
            {
                ["../outside.txt"] = "evil"
            }));
            Assert.Throws<InvalidDataException>(() => AppUpdatePackageManager.ExtractTarGzWithPathConfinement(badTraversalPath, destDir));
            Assert.False(File.Exists(Path.Combine(tempRoot, "outside.txt")));

            // 2. Escaping symlink entry
            var badSymlinkPath = Path.Combine(tempRoot, "bad_symlink.tar.gz");
            using (var fs = File.Create(badSymlinkPath))
            using (var gzip = new GZipStream(fs, CompressionMode.Compress))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
            {
                var link = new PaxTarEntry(TarEntryType.SymbolicLink, "evil_link")
                {
                    LinkName = "../../etc/passwd"
                };
                tar.WriteEntry(link);
            }
            Assert.Throws<InvalidDataException>(() => AppUpdatePackageManager.ExtractTarGzWithPathConfinement(badSymlinkPath, destDir));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static GitHubReleaseInfo BuildSyntheticRelease(string version)
    {
        return new GitHubReleaseInfo(
            TagName: $"v{version}",
            Version: SemanticVersion.Parse(version),
            Name: $"AssetStudio v{version}",
            Body: "Synthetic test release notes.",
            HtmlUrl: $"https://github.com/GustavoMartins123/AssetStudio/releases/tag/v{version}",
            IsPrerelease: false,
            IsDraft: false,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Assets: new[]
            {
                new GitHubReleaseAsset($"AssetStudio-win-x64-{version}.zip", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-win-x64-{version}.zip", 1024, "application/zip"),
                new GitHubReleaseAsset($"AssetStudio-linux-x64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-linux-x64-{version}.tar.gz", 1024, "application/gzip"),
                new GitHubReleaseAsset($"AssetStudio-{version}-x86_64.AppImage", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-{version}-x86_64.AppImage", 1024, "application/octet-stream"),
                new GitHubReleaseAsset($"assetstudio_{version}_amd64.deb", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/assetstudio_{version}_amd64.deb", 1024, "application/vnd.debian.binary-package"),
                new GitHubReleaseAsset("SHA256SUMS.txt", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/SHA256SUMS.txt", 256, "text/plain")
            });
    }

    private static byte[] BuildZipBytes(IReadOnlyDictionary<string, string> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }

    private static byte[] BuildTarGzBytes(IReadOnlyDictionary<string, string> entries)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(bytes),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                };
                tar.WriteEntry(entry);
            }
        }

        return ms.ToArray();
    }

    private static int RunScriptSync(string scriptPath, IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        if (extraEnv != null)
        {
            foreach (var (k, v) in extraEnv)
            {
                psi.Environment[k] = v;
            }
        }

        using var proc = Process.Start(psi)!;
        Assert.True(proc.WaitForExit(15000), "Update apply script did not exit within 15s.");
        return proc.ExitCode;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class FakeReleaseClient : IGitHubReleaseClient
    {
        private readonly string _checksums;
        private readonly byte[] _assetPayload;

        public FakeReleaseClient(GitHubReleaseInfo? release, string checksums, byte[] assetPayload)
        {
            Release = release;
            _checksums = checksums;
            _assetPayload = assetPayload;
        }

        public GitHubReleaseInfo? Release { get; }
        public int GetLatestCallCount { get; private set; }
        public int FileDownloadCount { get; private set; }

        public Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
        {
            GetLatestCallCount++;
            return Task.FromResult(Release);
        }

        public Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
        {
            GetLatestCallCount++;
            if (Release != null
                && SemanticVersion.TryParse(tagOrVersion, out var parsed)
                && parsed != null
                && parsed == Release.Version)
            {
                return Task.FromResult<GitHubReleaseInfo?>(Release);
            }

            return Task.FromResult<GitHubReleaseInfo?>(null);
        }

        public Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromResult(_checksums);

        public async Task DownloadFileAsync(
            string url,
            string destinationFilePath,
            IProgress<AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            FileDownloadCount++;
            progress?.Report(new AppUpdateDownloadProgress(_assetPayload.Length, _assetPayload.Length, "Downloading..."));
            await File.WriteAllBytesAsync(destinationFilePath, _assetPayload, cancellationToken);
        }
    }

    private sealed class RecordingProcessLauncher : IAtomicUpdateProcessLauncher
    {
        public List<ProcessStartInfo> LaunchedProcesses { get; } = new();

        public void LaunchDetached(ProcessStartInfo startInfo)
        {
            LaunchedProcesses.Add(startInfo);
        }
    }
}

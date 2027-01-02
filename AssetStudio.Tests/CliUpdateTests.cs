#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.CLI;
using AssetStudio.Updates;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class CliUpdateTests
{
    [Fact]
    public void CliUpdateHelp_IsAvailableWithoutNetworkAccess()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = CliRunner.Run(new[] { "update", "--help" }, stdout, stderr);

        Assert.Equal(CliRunner.ExitSuccess, exitCode);
        var text = stdout.ToString();
        Assert.Contains("AssetStudio.CLI update", text, StringComparison.Ordinal);
        Assert.Contains("--check", text, StringComparison.Ordinal);
        Assert.Contains("--status", text, StringComparison.Ordinal);
        Assert.Contains("--apply", text, StringComparison.Ordinal);
        Assert.Contains("--prerelease", text, StringComparison.Ordinal);
        Assert.Contains("--version", text, StringComparison.Ordinal);
        Assert.Contains("--repo", text, StringComparison.Ordinal);
        Assert.Contains("--ndjson", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void CliUpdateStatus_WorksOfflineAndProducesPureJson()
    {
        var root = CreateTempDirectory("cli_update_status");
        try
        {
            var installDir = Path.Combine(root, "AssetStudio.CLI");
            Directory.CreateDirectory(installDir);
            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDir,
                Path.Combine(installDir, "AssetStudio.CLI"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates"),
                isWindows: false,
                isLinux: true,
                isX64: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);

            var clientCreated = false;
            var deps = new CliUpdateDependencies
            {
                ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                DetectEnvironment = _ => env,
                CreateReleaseClient = (_, _, _) =>
                {
                    clientCreated = true;
                    throw new InvalidOperationException("Network client must not be created for --status.");
                }
            };

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var rc = CliUpdateCommand.Run(new[] { "--status", "--json" }, stdout, stderr, CancellationToken.None, deps);

            Assert.Equal(CliRunner.ExitSuccess, rc);
            Assert.False(clientCreated);
            Assert.Equal(string.Empty, stderr.ToString());

            using var doc = JsonDocument.Parse(stdout.ToString());
            var payload = doc.RootElement;
            Assert.Equal(1, payload.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("status", payload.GetProperty("status").GetString());
            Assert.Equal("v0.25.1", payload.GetProperty("currentVersion").GetString());
            Assert.Equal("linux-x64", payload.GetProperty("runtimeIdentifier").GetString());
            Assert.True(payload.GetProperty("canSelfUpdate").GetBoolean());
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("unexpected-arg")]
    [InlineData("--check", "--apply")]
    [InlineData("--check", "--yes")]
    [InlineData("--status", "--check")]
    [InlineData("--status", "--prerelease")]
    [InlineData("--status", "--version", "v0.26.0")]
    [InlineData("--status", "--repo", "owner/repo")]
    [InlineData("--format", "yaml")]
    [InlineData("--format")]
    [InlineData("--format", "   ")]
    [InlineData("--format=")]
    [InlineData("--version", "")]
    [InlineData("--tag", "  ")]
    [InlineData("--repo", "")]
    [InlineData("--repo", "invalid-no-slash")]
    [InlineData("--repo", "../evil")]
    [InlineData("--repo", "a/b/c")]
    [InlineData("--version", "../v0.26.0")]
    [InlineData("--version", "v0.26.0/extra")]
    public void CliUpdateArgumentValidation_RejectsInvalidAndConflictingFlags(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var fullArgs = new string[args.Length + 1];
        fullArgs[0] = "update";
        Array.Copy(args, 0, fullArgs, 1, args.Length);

        var exitCode = CliRunner.Run(fullArgs, stdout, stderr);

        Assert.Equal(CliRunner.ExitInvalidArguments, exitCode);
        Assert.Equal(string.Empty, stdout.ToString());
        Assert.Contains("Error:", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CliUpdatePackageSelection_CoversAllPublishedRuntimeIdentifiers()
    {
        var root = CreateTempDirectory("cli_update_rids");
        try
        {
            var release = BuildRelease("0.26.0");
            var cases = new[]
            {
                ("win-x64", true, false, false, true, Architecture.X64, AppUpdateInstallKind.WindowsPortableZip),
                ("win-arm64", true, false, false, false, Architecture.Arm64, AppUpdateInstallKind.WindowsPortableTarGz),
                ("linux-x64", false, true, false, true, Architecture.X64, AppUpdateInstallKind.LinuxPortableTarGz),
                ("linux-arm64", false, true, false, false, Architecture.Arm64, AppUpdateInstallKind.LinuxPortableTarGz),
                ("osx-x64", false, false, true, true, Architecture.X64, AppUpdateInstallKind.MacOsPortableTarGz),
                ("osx-arm64", false, false, true, false, Architecture.Arm64, AppUpdateInstallKind.MacOsPortableTarGz)
            };

            foreach (var (rid, isWindows, isLinux, isMacOS, isX64, architecture, installKind) in cases)
            {
                var installDirectory = Path.Combine(root, rid, "AssetStudio.CLI");
                Directory.CreateDirectory(installDirectory);
                var executable = Path.Combine(installDirectory, isWindows ? "AssetStudio.CLI.exe" : "AssetStudio.CLI");
                var environment = AppUpdateEnvironmentDetector.Detect(
                    SemanticVersion.Parse("0.25.1"),
                    installDirectory,
                    executable,
                    appImagePath: isLinux ? Path.Combine(root, "ShouldBeIgnored.AppImage") : null,
                    updatesRootDirectory: Path.Combine(root, rid, "updates"),
                    isWindows: isWindows,
                    isLinux: isLinux,
                    isX64: isX64,
                    isDevelopmentBuildOverride: false,
                    isWritableOverride: true,
                    productKind: AppUpdateProductKind.Cli,
                    architecture: architecture,
                    isMacOS: isMacOS);

                var selection = AppUpdatePackageManager.SelectAssetForEnvironment(release, environment);

                Assert.Equal(installKind, environment.InstallKind);
                Assert.Equal(rid, environment.RuntimeIdentifier);
                Assert.Null(environment.AppImagePath);
                Assert.Null(environment.AppBundlePath);
                Assert.True(environment.SupportsAtomicSelfUpdate);
                Assert.True(selection.CanSelfUpdateInPlace);
                Assert.Equal($"AssetStudio.CLI-{rid}-0.26.0{(rid == "win-x64" ? ".zip" : ".tar.gz")}", selection.TargetAsset!.Name);
                Assert.NotNull(selection.ChecksumsAsset);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void ExistingCliCommands_DoNotDispatchTheUpdateCommand()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = CliRunner.Run(new[] { "--version" }, stdout, stderr);

        Assert.Equal(CliRunner.ExitSuccess, exitCode);
        Assert.StartsWith("AssetStudio.CLI v", stdout.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void CliUpdateCheck_OnDevBuildAndReadOnlyInstall_ReportsAvailableWithCanSelfUpdateFalse_AndApplyRefuses()
    {
        var root = CreateTempDirectory("cli_update_guards");
        try
        {
            var release = BuildRelease("0.26.0");
            foreach (var (isDev, isWritable, expectedKind) in new[]
            {
                (true, true, AppUpdateInstallKind.DevelopmentBuild),
                (false, false, AppUpdateInstallKind.ReadOnlyInstallation)
            })
            {
                var installDir = Path.Combine(root, expectedKind.ToString());
                Directory.CreateDirectory(installDir);
                var env = AppUpdateEnvironmentDetector.Detect(
                    SemanticVersion.Parse("0.25.1"),
                    installDir,
                    Path.Combine(installDir, "AssetStudio.CLI"),
                    appImagePath: null,
                    updatesRootDirectory: Path.Combine(root, "updates", expectedKind.ToString()),
                    isWindows: false,
                    isLinux: true,
                    isX64: true,
                    isDevelopmentBuildOverride: isDev,
                    isWritableOverride: isWritable,
                    productKind: AppUpdateProductKind.Cli,
                    architecture: Architecture.X64);

                Assert.Equal(expectedKind, env.InstallKind);

                var fakeClient = new FakeReleaseClient(release, string.Empty, Array.Empty<byte>());
                var launcher = new RecordingProcessLauncher();
                var deps = new CliUpdateDependencies
                {
                    ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                    DetectEnvironment = _ => env,
                    CreateReleaseClient = (_, _, _) => fakeClient,
                    ProcessLauncher = launcher
                };

                // --check succeeds (exit 0) and reports updateAvailable with canSelfUpdate=false.
                using (var stdout = new StringWriter())
                using (var stderr = new StringWriter())
                {
                    var checkRc = CliUpdateCommand.Run(new[] { "--check", "--json" }, stdout, stderr, CancellationToken.None, deps);
                    Assert.Equal(CliRunner.ExitSuccess, checkRc);
                    Assert.Equal(string.Empty, stderr.ToString());

                    using var doc = JsonDocument.Parse(stdout.ToString());
                    Assert.Equal("updateAvailable", doc.RootElement.GetProperty("status").GetString());
                    Assert.Equal("v0.26.0", doc.RootElement.GetProperty("latestVersion").GetString());
                    Assert.False(doc.RootElement.GetProperty("canSelfUpdate").GetBoolean());
                    Assert.Equal("AssetStudio.CLI-linux-x64-0.26.0.tar.gz", doc.RootElement.GetProperty("assetName").GetString());
                }

                // Applying in-place refuses cleanly (exit 1) without downloading or launching applier.
                using (var stdout = new StringWriter())
                using (var stderr = new StringWriter())
                {
                    var applyRc = CliUpdateCommand.Run(new[] { "--apply", "--json" }, stdout, stderr, CancellationToken.None, deps);
                    Assert.Equal(CliRunner.ExitRuntimeError, applyRc);
                    Assert.Contains("Error:", stderr.ToString(), StringComparison.Ordinal);

                    using var doc = JsonDocument.Parse(stdout.ToString());
                    Assert.Equal("unsupported", doc.RootElement.GetProperty("status").GetString());
                    Assert.False(doc.RootElement.GetProperty("updateScheduled").GetBoolean());
                }

                Assert.Equal(0, fakeClient.FileDownloadCount);
                Assert.Empty(launcher.LaunchedProcesses);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void CliUpdate_SupportsPrereleaseVersionTagRepoAndDowngradeGuard()
    {
        var root = CreateTempDirectory("cli_update_flags");
        try
        {
            var installDir = Path.Combine(root, "AssetStudio.CLI");
            Directory.CreateDirectory(installDir);
            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDir,
                Path.Combine(installDir, "AssetStudio.CLI"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates"),
                isWindows: false,
                isLinux: true,
                isX64: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);

            var prerelease = BuildRelease("0.26.0-rc.1", isPrerelease: true);
            var olderRelease = BuildRelease("0.24.0");
            string? seenOwner = null;
            string? seenRepo = null;
            bool? seenIncludePrereleases = null;
            string? seenTag = null;

            var deps = new CliUpdateDependencies
            {
                ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                DetectEnvironment = _ => env,
                CreateReleaseClient = (_, owner, repo) =>
                {
                    seenOwner = owner;
                    seenRepo = repo;
                    return new FakeReleaseClient(
                        latestHandler: includePre =>
                        {
                            seenIncludePrereleases = includePre;
                            return includePre ? prerelease : BuildRelease("0.25.1");
                        },
                        tagHandler: tag =>
                        {
                            seenTag = tag;
                            return tag is "v0.26.0-rc.1" or "0.26.0-rc.1"
                                ? prerelease
                                : (tag is "v0.24.0" or "0.24.0" ? olderRelease : null);
                        });
                }
            };

            // 1. --prerelease --repo CustomOwner/CustomRepo --check --json
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(
                    new[] { "--check", "--prerelease", "--repo", "CustomOwner/CustomRepo", "--json" },
                    stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.Equal("CustomOwner", seenOwner);
                Assert.Equal("CustomRepo", seenRepo);
                Assert.True(seenIncludePrereleases);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("updateAvailable", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.26.0-rc.1", doc.RootElement.GetProperty("latestVersion").GetString());
                Assert.True(doc.RootElement.GetProperty("includePrereleases").GetBoolean());
            }

            // 2. --version=0.26.0-rc.1 --check --json
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(
                    new[] { "--check", "--version=0.26.0-rc.1", "--json" },
                    stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.Equal("0.26.0-rc.1", seenTag);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("updateAvailable", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.26.0-rc.1", doc.RootElement.GetProperty("latestVersion").GetString());
            }

            // 3. --version 0.24.0 (older than current) -> downgrade blocked (exit 1)
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(
                    new[] { "--version", "0.24.0", "--json" },
                    stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitRuntimeError, rc);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("unsupported", doc.RootElement.GetProperty("status").GetString());
                Assert.Contains("downgrade", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            }

            // 4. --version v9.9.9 -> notFound (exit 1)
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(
                    new[] { "--version", "v9.9.9", "--json" },
                    stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitRuntimeError, rc);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("notFound", doc.RootElement.GetProperty("status").GetString());
            }

            // 5. Up to date on stable channel -> exit 0
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(
                    new[] { "--check", "--json" },
                    stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.False(seenIncludePrereleases);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("upToDate", doc.RootElement.GetProperty("status").GetString());
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void CliUpdate_EndToEndApplyWithNdjson_ReusesValidStagedManifestAndUpgradesWhenNewerReleaseAppears()
    {
        var root = CreateTempDirectory("cli_update_ndjson_stage");
        try
        {
            var installDir = Path.Combine(root, "AssetStudio.CLI");
            Directory.CreateDirectory(installDir);
            var exePath = Path.Combine(installDir, "AssetStudio.CLI");
            File.WriteAllText(exePath, "#!/bin/sh\necho old\n");

            var updatesRoot = Path.Combine(root, "updates");
            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRootDirectory: updatesRoot,
                isWindows: false,
                isLinux: true,
                isX64: true,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);

            var payload26 = BuildTarGz(new Dictionary<string, string>
            {
                ["AssetStudio.CLI-linux-x64-0.26.0/AssetStudio.CLI"] = "#!/bin/sh\necho v0.26.0\n"
            });
            var sha26 = Convert.ToHexStringLower(SHA256.HashData(payload26));
            var release26 = BuildRelease("0.26.0");

            var payload27 = BuildTarGz(new Dictionary<string, string>
            {
                ["AssetStudio.CLI-linux-x64-0.27.0/AssetStudio.CLI"] = "#!/bin/sh\necho v0.27.0\n"
            });
            var sha27 = Convert.ToHexStringLower(SHA256.HashData(payload27));
            var release27 = BuildRelease("0.27.0");

            var activeRelease = release26;
            var activeChecksums = $"{sha26}  AssetStudio.CLI-linux-x64-0.26.0.tar.gz\n";
            var activePayload = payload26;
            var downloads = 0;

            var launcher = new RecordingProcessLauncher();
            var deps = new CliUpdateDependencies
            {
                ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                DetectEnvironment = _ => env,
                CreateReleaseClient = (_, _, _) => new FakeReleaseClient(
                    latestHandler: _ => activeRelease,
                    tagHandler: _ => activeRelease,
                    checksumsProvider: () => activeChecksums,
                    payloadProvider: () =>
                    {
                        downloads++;
                        return activePayload;
                    }),
                ProcessLauncher = launcher
            };

            // 1. First run downloads v0.26.0, streams NDJSON progress + summary, and launches detached applier.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(new[] { "--yes", "--ndjson" }, stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.Equal(string.Empty, stderr.ToString());
                Assert.Equal(1, downloads);
                Assert.Single(launcher.LaunchedProcesses);

                var lines = stdout.ToString()
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                Assert.True(lines.Length >= 2, $"Expected progress and summary NDJSON lines, got {lines.Length}.");

                var progressSeen = false;
                var summarySeen = false;
                foreach (var line in lines)
                {
                    using var doc = JsonDocument.Parse(line);
                    Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
                    var recordType = doc.RootElement.GetProperty("recordType").GetString();
                    if (recordType == "progress")
                    {
                        progressSeen = true;
                    }
                    else if (recordType == "summary")
                    {
                        summarySeen = true;
                        Assert.Equal("update", doc.RootElement.GetProperty("command").GetString());
                        Assert.Equal("updateScheduled", doc.RootElement.GetProperty("status").GetString());
                        Assert.Equal(0, doc.RootElement.GetProperty("exitCode").GetInt32());
                        var payload = doc.RootElement.GetProperty("payload");
                        Assert.Equal("v0.26.0", payload.GetProperty("latestVersion").GetString());
                        Assert.True(payload.GetProperty("updateScheduled").GetBoolean());
                    }
                }

                Assert.True(progressSeen);
                Assert.True(summarySeen);
            }

            // 2. Second run while v0.26.0 is still latest reuses staged manifest without re-downloading!
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(new[] { "--json" }, stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.Equal(1, downloads);
                Assert.Equal(2, launcher.LaunchedProcesses.Count);

                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("updateScheduled", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.26.0", doc.RootElement.GetProperty("latestVersion").GetString());
                Assert.Contains("already verified", doc.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
            }

            // 3. When v0.27.0 is published, stale v0.26.0 staged manifest is NOT blindly applied — v0.27.0 is downloaded!
            activeRelease = release27;
            activeChecksums = $"{sha27}  AssetStudio.CLI-linux-x64-0.27.0.tar.gz\n";
            activePayload = payload27;

            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(new[] { "--json" }, stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.Equal(2, downloads);
                Assert.Equal(3, launcher.LaunchedProcesses.Count);

                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("updateScheduled", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.27.0", doc.RootElement.GetProperty("latestVersion").GetString());
            }

            // 4. Same version from a different --repo (different ReleaseUrl) must NOT reuse the other repo's staged payload!
            var forkRelease27 = release27 with
            {
                HtmlUrl = "https://github.com/OtherOrg/AssetStudio/releases/tag/v0.27.0"
            };
            activeRelease = forkRelease27;

            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(new[] { "--repo", "OtherOrg/AssetStudio", "--json" }, stdout, stderr, CancellationToken.None, deps);
                Assert.Equal(CliRunner.ExitSuccess, rc);
                Assert.Equal(3, downloads);
                Assert.Equal(4, launcher.LaunchedProcesses.Count);

                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("updateScheduled", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("https://github.com/OtherOrg/AssetStudio/releases/tag/v0.27.0", doc.RootElement.GetProperty("releaseUrl").GetString());
            }

            // 5. A different install directory sharing updatesRoot must NOT match the staged manifest from installDir.
            var otherInstallDir = Path.Combine(root, "OtherInstall");
            Directory.CreateDirectory(otherInstallDir);
            var otherEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                otherInstallDir,
                Path.Combine(otherInstallDir, "AssetStudio.CLI"),
                appImagePath: null,
                updatesRootDirectory: updatesRoot,
                isWindows: false,
                isLinux: true,
                isX64: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);
            Assert.Null(AppUpdatePackageManager.TryLoadValidStagedManifest(otherEnv));

            // 6. Corrupt staged manifest with empty TargetInstallPath must be rejected.
            var corruptManifest = AppUpdatePackageManager.TryLoadValidStagedManifest(env);
            Assert.NotNull(corruptManifest);
            corruptManifest!.TargetInstallPath = "   ";
            File.WriteAllText(env.PendingManifestPath, JsonSerializer.Serialize(corruptManifest));
            Assert.Null(AppUpdatePackageManager.TryLoadValidStagedManifest(env));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void CliUpdate_PreservesCurrentVersionAndInstallKindOnCancellationAndErrors()
    {
        var root = CreateTempDirectory("cli_update_errors");
        try
        {
            var installDir = Path.Combine(root, "AssetStudio.CLI");
            Directory.CreateDirectory(installDir);
            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDir,
                Path.Combine(installDir, "AssetStudio.CLI"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates"),
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.Arm64,
                isMacOS: true);

            // 1. Pre-cancelled token -> exit 130 with real version, RID, and installKind
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                var deps = new CliUpdateDependencies
                {
                    ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                    DetectEnvironment = _ => env,
                    CreateReleaseClient = (_, _, _) => new FakeReleaseClient(BuildRelease("0.26.0"), string.Empty, Array.Empty<byte>())
                };

                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var rc = CliUpdateCommand.Run(new[] { "--check", "--json" }, stdout, stderr, cts.Token, deps);
                Assert.Equal(CliRunner.ExitCancelled, rc);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("cancelled", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.25.1", doc.RootElement.GetProperty("currentVersion").GetString());
                Assert.Equal("osx-arm64", doc.RootElement.GetProperty("runtimeIdentifier").GetString());
                Assert.Contains("Apple Silicon", doc.RootElement.GetProperty("installKind").GetString(), StringComparison.Ordinal);
            }

            // 1b. Mid-operation cancellation -> exit 130 with real version, RID, and installKind
            var midCancelDeps = new CliUpdateDependencies
            {
                ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                DetectEnvironment = _ => env,
                CreateReleaseClient = (_, _, _) => new ThrowingReleaseClient(new OperationCanceledException("Cancelled during HTTP request"))
            };

            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(new[] { "--check", "--json" }, stdout, stderr, CancellationToken.None, midCancelDeps);
                Assert.Equal(CliRunner.ExitCancelled, rc);
                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("cancelled", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.25.1", doc.RootElement.GetProperty("currentVersion").GetString());
                Assert.Equal("osx-arm64", doc.RootElement.GetProperty("runtimeIdentifier").GetString());
                Assert.Contains("Apple Silicon", doc.RootElement.GetProperty("installKind").GetString(), StringComparison.Ordinal);
            }

            // 2. Network/client error -> exit 1 with real version, RID, and installKind
            var failingDeps = new CliUpdateDependencies
            {
                ResolveCurrentVersion = () => SemanticVersion.Parse("0.25.1"),
                DetectEnvironment = _ => env,
                CreateReleaseClient = (_, _, _) => new ThrowingReleaseClient(new HttpRequestException("Network unreachable"))
            };

            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var rc = CliUpdateCommand.Run(new[] { "--check", "--json" }, stdout, stderr, CancellationToken.None, failingDeps);
                Assert.Equal(CliRunner.ExitRuntimeError, rc);
                Assert.Contains("Network unreachable", stderr.ToString(), StringComparison.Ordinal);

                using var doc = JsonDocument.Parse(stdout.ToString());
                Assert.Equal("error", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("v0.25.1", doc.RootElement.GetProperty("currentVersion").GetString());
                Assert.Equal("osx-arm64", doc.RootElement.GetProperty("runtimeIdentifier").GetString());
                Assert.Contains("Apple Silicon", doc.RootElement.GetProperty("installKind").GetString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task PosixCliUpdate_StagesChecksummedArchiveRollsBackAppliesAndReconciles()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var root = CreateTempDirectory("cli_update_apply");
        try
        {
            // Include 't' in folder name to verify BSD/GNU sed json_escape safety.
            var installDirectory = Path.Combine(root, "test-target-cli", "AssetStudio.CLI");
            Directory.CreateDirectory(installDirectory);
            var executable = Path.Combine(installDirectory, "AssetStudio.CLI");
            File.WriteAllText(executable, "#!/bin/sh\necho old\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var payload = BuildTarGz(new Dictionary<string, string>
            {
                ["AssetStudio.CLI-linux-x64-0.26.0/AssetStudio.CLI"] = "#!/bin/sh\necho new\n"
            });
            var checksum = Convert.ToHexStringLower(SHA256.HashData(payload));
            var release = BuildRelease("0.26.0");
            var client = new FakeReleaseClient(
                release,
                $"{checksum}  AssetStudio.CLI-linux-x64-0.26.0.tar.gz\n",
                payload);
            var updatesRoot = Path.Combine(root, "updates");
            var environment = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDirectory,
                executable,
                appImagePath: null,
                updatesRootDirectory: updatesRoot,
                isWindows: false,
                isLinux: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64,
                processId: 0);

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(client, release, environment);

            Assert.Equal(AppUpdateInstallKind.LinuxPortableTarGz, manifest.InstallKind);
            Assert.Equal("AssetStudio.CLI", manifest.ExecutableRelativePath);
            Assert.Contains("old", File.ReadAllText(executable), StringComparison.Ordinal);

            var failPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, environment, relaunchAfterApply: false, waitTimeoutSeconds: 2);
            var failScript = File.ReadAllText(failPlan.ScriptPath);
            Assert.Contains("cp -pPR \"$STAGED_DIR\" \"$NEW_DIR\"", failScript, StringComparison.Ordinal);
            Assert.Contains("trap '' HUP", failScript, StringComparison.Ordinal);
            Assert.Contains("exec </dev/null >/dev/null 2>&1", failScript, StringComparison.Ordinal);

            Assert.NotEqual(0, RunScript(failPlan.ScriptPath, "ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL", "1"));
            Assert.Contains("old", File.ReadAllText(executable), StringComparison.Ordinal);

            var failState = AtomicUpdateApplier.TryReadApplyState(environment);
            Assert.NotNull(failState);
            Assert.Equal(AppUpdateApplyStatus.RolledBack, failState!.Status);
            Assert.Contains("test-target-cli", failState.BackupPath, StringComparison.Ordinal);

            var applyPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, environment, relaunchAfterApply: false, waitTimeoutSeconds: 2);
            Assert.Equal(0, RunScript(applyPlan.ScriptPath));
            Assert.Contains("new", File.ReadAllText(executable), StringComparison.Ordinal);

            var updatedEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.26.0"),
                installDirectory,
                executable,
                appImagePath: null,
                updatesRootDirectory: updatesRoot,
                isWindows: false,
                isLinux: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64,
                processId: 0);

            var reconcile = AtomicUpdateApplier.ReconcileStartupState(updatedEnv);
            Assert.True(reconcile.JustUpdated);
            Assert.True(reconcile.CleanedBackup);
            Assert.Contains("AssetStudio.CLI", reconcile.NoticeMessage, StringComparison.Ordinal);
            Assert.False(Directory.Exists(applyPlan.BackupPath));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task WindowsCliUpdates_ZipAndArm64TarGz_StageAndGenerateNonRelaunchPowerShellScripts()
    {
        var root = CreateTempDirectory("cli_update_windows");
        try
        {
            var release = BuildRelease("0.26.0");

            // 1. win-x64 (.zip)
            var x64Dir = Path.Combine(root, "win-x64", "AssetStudio.CLI");
            Directory.CreateDirectory(x64Dir);
            var x64Zip = BuildZip(new Dictionary<string, string>
            {
                ["AssetStudio.CLI.exe"] = "NEW-WIN-X64"
            });
            var x64Sha = Convert.ToHexStringLower(SHA256.HashData(x64Zip));
            var x64Client = new FakeReleaseClient(release, $"{x64Sha}  AssetStudio.CLI-win-x64-0.26.0.zip\n", x64Zip);
            var x64Env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                x64Dir,
                Path.Combine(x64Dir, "AssetStudio.CLI.exe"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates-x64"),
                isWindows: true,
                isLinux: false,
                isX64: true,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);

            var x64Manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(x64Client, release, x64Env);
            Assert.Equal(AppUpdateInstallKind.WindowsPortableZip, x64Manifest.InstallKind);
            Assert.Equal("AssetStudio.CLI.exe", x64Manifest.ExecutableRelativePath);

            var x64Plan = AtomicUpdateApplier.PrepareApplyScript(x64Manifest, x64Env, relaunchAfterApply: false);
            var x64Script = File.ReadAllText(x64Plan.ScriptPath);
            Assert.Contains("$Relaunch = $false", x64Script, StringComparison.Ordinal);
            Assert.Contains("installKind = 'WindowsPortableZip'", x64Script, StringComparison.Ordinal);

            // 2. win-arm64 (.tar.gz)
            var armDir = Path.Combine(root, "win-arm64", "AssetStudio.CLI");
            Directory.CreateDirectory(armDir);
            var armTarGz = BuildTarGz(new Dictionary<string, string>
            {
                ["AssetStudio.CLI.exe"] = "NEW-WIN-ARM64"
            });
            var armSha = Convert.ToHexStringLower(SHA256.HashData(armTarGz));
            var armClient = new FakeReleaseClient(release, $"{armSha}  AssetStudio.CLI-win-arm64-0.26.0.tar.gz\n", armTarGz);
            var armEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                armDir,
                Path.Combine(armDir, "AssetStudio.CLI.exe"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates-arm64"),
                isWindows: true,
                isLinux: false,
                isX64: false,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.Arm64);

            var armManifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(armClient, release, armEnv);
            Assert.Equal(AppUpdateInstallKind.WindowsPortableTarGz, armManifest.InstallKind);
            Assert.Equal("AssetStudio.CLI.exe", armManifest.ExecutableRelativePath);

            var armPlan = AtomicUpdateApplier.PrepareApplyScript(armManifest, armEnv, relaunchAfterApply: false);
            var armScript = File.ReadAllText(armPlan.ScriptPath);
            Assert.Contains("$Relaunch = $false", armScript, StringComparison.Ordinal);
            Assert.Contains("installKind = 'WindowsPortableTarGz'", armScript, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void LooksLikeDevelopmentBuild_DetectsDeepRepoAndArtifactsOutputLayouts_WithoutFalsePositiveOnPortableBinDir()
    {
        var root = CreateTempDirectory("dev_detect");
        try
        {
            var repoRoot = Path.Combine(root, "repo");
            Directory.CreateDirectory(repoRoot);
            File.WriteAllText(Path.Combine(repoRoot, "AssetStudio.sln"), string.Empty);

            // Deeply nested (> 6 levels) output inside the repository tree must still be detected as DevelopmentBuild.
            var deepDir = Path.Combine(repoRoot, "a", "b", "c", "d", "e", "f", "g", "out");
            Directory.CreateDirectory(deepDir);
            Assert.True(AppUpdateEnvironmentDetector.LooksLikeDevelopmentBuild(deepDir));

            var deepEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                deepDir,
                Path.Combine(deepDir, "AssetStudio.CLI.exe"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates"),
                isWindows: true,
                isLinux: false,
                isX64: true,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);
            Assert.Equal(AppUpdateInstallKind.DevelopmentBuild, deepEnv.InstallKind);
            Assert.False(deepEnv.SupportsAtomicSelfUpdate);

            // SDK UseArtifactsOutput=true paths outside a repo must still be treated as dev outputs.
            var artifactsOut = Path.Combine(root, "artifacts", "bin", "AssetStudio.CLI", "release");
            Directory.CreateDirectory(artifactsOut);
            Assert.True(AppUpdateEnvironmentDetector.LooksLikeDevelopmentBuild(artifactsOut));

            var objOut = Path.Combine(root, "sandbox", "obj", "verify", "out");
            Directory.CreateDirectory(objOut);
            Assert.True(AppUpdateEnvironmentDetector.LooksLikeDevelopmentBuild(objOut));

            // A genuine portable install placed under a user's tools/bin folder must remain self-updatable.
            var portableBin = Path.Combine(root, "tools", "bin", "AssetStudio.CLI");
            Directory.CreateDirectory(portableBin);
            Assert.False(AppUpdateEnvironmentDetector.LooksLikeDevelopmentBuild(portableBin));

            var portableEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                portableBin,
                Path.Combine(portableBin, "AssetStudio.CLI.exe"),
                appImagePath: null,
                updatesRootDirectory: Path.Combine(root, "updates"),
                isWindows: true,
                isLinux: false,
                isX64: true,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.X64);
            Assert.Equal(AppUpdateInstallKind.WindowsPortableZip, portableEnv.InstallKind);
            Assert.True(portableEnv.SupportsAtomicSelfUpdate);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static GitHubReleaseInfo BuildRelease(string version, bool isPrerelease = false)
    {
        var assets = new List<GitHubReleaseAsset>
        {
            new("SHA256SUMS.txt", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/SHA256SUMS.txt", 128, "text/plain"),
            new($"AssetStudio.CLI-win-x64-{version}.zip", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-win-x64-{version}.zip", 1024, "application/zip"),
            new($"AssetStudio.CLI-win-arm64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-win-arm64-{version}.tar.gz", 1024, "application/gzip"),
            new($"AssetStudio.CLI-linux-x64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-linux-x64-{version}.tar.gz", 1024, "application/gzip"),
            new($"AssetStudio.CLI-linux-arm64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-linux-arm64-{version}.tar.gz", 1024, "application/gzip"),
            new($"AssetStudio.CLI-osx-x64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-osx-x64-{version}.tar.gz", 1024, "application/gzip"),
            new($"AssetStudio.CLI-osx-arm64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-osx-arm64-{version}.tar.gz", 1024, "application/gzip")
        };

        return new GitHubReleaseInfo(
            TagName: $"v{version}",
            Version: SemanticVersion.Parse(version),
            Name: $"AssetStudio v{version}",
            Body: "CLI update test release.",
            HtmlUrl: $"https://github.com/GustavoMartins123/AssetStudio/releases/tag/v{version}",
            IsPrerelease: isPrerelease,
            IsDraft: false,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Assets: assets);
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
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

    private static byte[] BuildZip(IReadOnlyDictionary<string, string> entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        return output.ToArray();
    }

    private static byte[] BuildTarGz(IReadOnlyDictionary<string, string> entries)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                };
                tar.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    private static int RunScript(string scriptPath, string? environmentName = null, string? environmentValue = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(scriptPath);
        if (environmentName != null && environmentValue != null)
        {
            startInfo.Environment[environmentName] = environmentValue;
        }

        using var process = Process.Start(startInfo)!;
        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15000), "CLI update apply script did not exit within 15 seconds.");
        return process.ExitCode;
    }

    private sealed class RecordingProcessLauncher : IAtomicUpdateProcessLauncher
    {
        public List<ProcessStartInfo> LaunchedProcesses { get; } = new();

        public void LaunchDetached(ProcessStartInfo startInfo)
        {
            LaunchedProcesses.Add(startInfo);
        }
    }

    private sealed class ThrowingReleaseClient : IGitHubReleaseClient
    {
        private readonly Exception _exception;

        public ThrowingReleaseClient(Exception exception)
        {
            _exception = exception;
        }

        public Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
            => Task.FromException<GitHubReleaseInfo?>(_exception);

        public Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
            => Task.FromException<GitHubReleaseInfo?>(_exception);

        public Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromException<string>(_exception);

        public Task DownloadFileAsync(string url, string destinationFilePath, IProgress<AppUpdateDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromException(_exception);
    }

    private sealed class FakeReleaseClient : IGitHubReleaseClient
    {
        private readonly Func<bool, GitHubReleaseInfo?> _latestHandler;
        private readonly Func<string, GitHubReleaseInfo?> _tagHandler;
        private readonly Func<string> _checksumsProvider;
        private readonly Func<byte[]> _payloadProvider;

        public FakeReleaseClient(GitHubReleaseInfo release, string checksums, byte[] payload)
            : this(
                _ => release,
                tag => SemanticVersion.TryParse(tag, out var parsed) && parsed == release.Version ? release : null,
                () => checksums,
                () => payload)
        {
        }

        public FakeReleaseClient(
            Func<bool, GitHubReleaseInfo?> latestHandler,
            Func<string, GitHubReleaseInfo?> tagHandler,
            Func<string>? checksumsProvider = null,
            Func<byte[]>? payloadProvider = null)
        {
            _latestHandler = latestHandler;
            _tagHandler = tagHandler;
            _checksumsProvider = checksumsProvider ?? (() => string.Empty);
            _payloadProvider = payloadProvider ?? Array.Empty<byte>;
        }

        public int FileDownloadCount { get; private set; }

        public Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
            => Task.FromResult(_latestHandler(includePrereleases));

        public Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
            => Task.FromResult(_tagHandler(tagOrVersion));

        public Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromResult(_checksumsProvider());

        public async Task DownloadFileAsync(
            string url,
            string destinationFilePath,
            IProgress<AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            FileDownloadCount++;
            var payload = _payloadProvider();
            progress?.Report(new AppUpdateDownloadProgress(payload.Length / 2, payload.Length, "Downloading update package..."));
            await File.WriteAllBytesAsync(destinationFilePath, payload, cancellationToken);
            progress?.Report(new AppUpdateDownloadProgress(payload.Length, payload.Length, "Download complete."));
        }
    }
}

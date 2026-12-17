#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Updates;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AppUpdateMacOsTests
{
    [Fact]
    public void EnvironmentDetector_DetectsMacOsAppBundlesPortableAndCliInstalls()
    {
        var tempRoot = CreateTempDirectory("macos_env_detect");
        try
        {
            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var release = BuildMacOsRelease("0.26.0");

            // 1. Apple Silicon .app bundle
            var armBundle = Path.Combine(tempRoot, "Applications", "AssetStudio.app");
            var armMacOsDir = Path.Combine(armBundle, "Contents", "MacOS");
            var armBundleEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                armMacOsDir,
                Path.Combine(armMacOsDir, "AssetStudio.Avalonia"),
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);

            Assert.Equal(AppUpdateInstallKind.MacOsAppBundle, armBundleEnv.InstallKind);
            Assert.Equal("osx-arm64", armBundleEnv.RuntimeIdentifier);
            Assert.Equal(armBundle, armBundleEnv.AppBundlePath);
            Assert.True(armBundleEnv.SupportsAtomicSelfUpdate);
            Assert.Contains("Apple Silicon", armBundleEnv.InstallKindDisplayName, StringComparison.Ordinal);

            var armBundleSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, armBundleEnv);
            Assert.True(armBundleSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio-osx-arm64-0.26.0.app.tar.gz", armBundleSel.TargetAsset!.Name);

            // 2. Intel x64 .app bundle
            var x64BundleEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                armMacOsDir,
                Path.Combine(armMacOsDir, "AssetStudio.Avalonia"),
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.X64);

            Assert.Equal(AppUpdateInstallKind.MacOsAppBundle, x64BundleEnv.InstallKind);
            Assert.Equal("osx-x64", x64BundleEnv.RuntimeIdentifier);
            Assert.Contains("Intel", x64BundleEnv.InstallKindDisplayName, StringComparison.Ordinal);

            var x64BundleSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, x64BundleEnv);
            Assert.True(x64BundleSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio-osx-x64-0.26.0.app.tar.gz", x64BundleSel.TargetAsset!.Name);

            // 3. Apple Silicon portable .tar.gz (must NOT select .app.tar.gz or CLI)
            var armPortableDir = Path.Combine(tempRoot, "AssetStudio-osx-arm64");
            var armPortableEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                armPortableDir,
                Path.Combine(armPortableDir, "AssetStudio.Avalonia"),
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);

            Assert.Equal(AppUpdateInstallKind.MacOsPortableTarGz, armPortableEnv.InstallKind);
            Assert.Null(armPortableEnv.AppBundlePath);
            Assert.True(armPortableEnv.SupportsAtomicSelfUpdate);

            var armPortableSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, armPortableEnv);
            Assert.True(armPortableSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio-osx-arm64-0.26.0.tar.gz", armPortableSel.TargetAsset!.Name);

            // 4. Intel portable .tar.gz
            var x64PortableEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                Path.Combine(tempRoot, "AssetStudio-osx-x64"),
                Path.Combine(tempRoot, "AssetStudio-osx-x64", "AssetStudio.Avalonia"),
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: true,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.X64);

            var x64PortableSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, x64PortableEnv);
            Assert.True(x64PortableSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio-osx-x64-0.26.0.tar.gz", x64PortableSel.TargetAsset!.Name);

            // 5. Read-only /Applications bundle & App Translocation
            var readOnlyBundleEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                "/Applications/AssetStudio.app/Contents/MacOS",
                "/Applications/AssetStudio.app/Contents/MacOS/AssetStudio.Avalonia",
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: false,
                isMacOS: true,
                architecture: Architecture.Arm64);
            Assert.Equal(AppUpdateInstallKind.ReadOnlyInstallation, readOnlyBundleEnv.InstallKind);
            Assert.False(readOnlyBundleEnv.SupportsAtomicSelfUpdate);

            var translocatedEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                "/private/var/folders/xx/AppTranslocation/12345/d/AssetStudio.app/Contents/MacOS",
                "/private/var/folders/xx/AppTranslocation/12345/d/AssetStudio.app/Contents/MacOS/AssetStudio.Avalonia",
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);
            Assert.Equal(AppUpdateInstallKind.ReadOnlyInstallation, translocatedEnv.InstallKind);

            // 6. macOS CLI self-update detection (arm64 & x64) + AppTranslocation guard
            var cliArmEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                Path.Combine(tempRoot, "cli-arm64"),
                Path.Combine(tempRoot, "cli-arm64", "AssetStudio.CLI"),
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.Arm64,
                isMacOS: true);
            Assert.Equal(AppUpdateInstallKind.MacOsPortableTarGz, cliArmEnv.InstallKind);
            Assert.True(cliArmEnv.SupportsAtomicSelfUpdate);
            var cliArmSel = AppUpdatePackageManager.SelectAssetForEnvironment(release, cliArmEnv);
            Assert.True(cliArmSel.CanSelfUpdateInPlace);
            Assert.Equal("AssetStudio.CLI-osx-arm64-0.26.0.tar.gz", cliArmSel.TargetAsset!.Name);

            var translocatedCliEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                "/private/var/folders/xx/AppTranslocation/99999/d/AssetStudio.CLI",
                "/private/var/folders/xx/AppTranslocation/99999/d/AssetStudio.CLI/AssetStudio.CLI",
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.Arm64,
                isMacOS: true);
            Assert.Equal(AppUpdateInstallKind.ReadOnlyInstallation, translocatedCliEnv.InstallKind);
            Assert.False(translocatedCliEnv.SupportsAtomicSelfUpdate);

            var cliX64Asset = AppUpdatePackageManager.SelectCliAsset(release, "osx-x64");
            Assert.NotNull(cliX64Asset);
            Assert.Equal("AssetStudio.CLI-osx-x64-0.26.0.tar.gz", cliX64Asset!.Name);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void SelectAssetForEnvironment_PortableNeverPicksAppBundleArchiveWhenPortableMissing()
    {
        var releaseOnlyBundle = new GitHubReleaseInfo(
            TagName: "v0.26.0",
            Version: SemanticVersion.Parse("0.26.0"),
            Name: "AssetStudio v0.26.0",
            Body: "Notes",
            HtmlUrl: "https://github.com/GustavoMartins123/AssetStudio/releases/tag/v0.26.0",
            IsPrerelease: false,
            IsDraft: false,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Assets: new[]
            {
                new GitHubReleaseAsset("AssetStudio-osx-arm64-0.26.0.app.tar.gz", "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.26.0/AssetStudio-osx-arm64-0.26.0.app.tar.gz", 1024, "application/gzip"),
                new GitHubReleaseAsset("AssetStudio.CLI-osx-arm64-0.26.0.tar.gz", "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.26.0/AssetStudio.CLI-osx-arm64-0.26.0.tar.gz", 1024, "application/gzip"),
                new GitHubReleaseAsset("SHA256SUMS.txt", "https://github.com/GustavoMartins123/AssetStudio/releases/download/v0.26.0/SHA256SUMS.txt", 128, "text/plain")
            });

        var tempRoot = CreateTempDirectory("macos_no_cross_match");
        try
        {
            var portableEnv = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                Path.Combine(tempRoot, "AssetStudio-osx-arm64"),
                Path.Combine(tempRoot, "AssetStudio-osx-arm64", "AssetStudio.Avalonia"),
                appImagePath: null,
                Path.Combine(tempRoot, "Updates"),
                isWindows: false,
                isLinux: false,
                isX64: false,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);

            var selection = AppUpdatePackageManager.SelectAssetForEnvironment(releaseOnlyBundle, portableEnv);
            Assert.False(selection.CanSelfUpdateInPlace);
            Assert.Null(selection.TargetAsset);
            Assert.Contains("AssetStudio-osx-arm64-0.26.0.tar.gz", selection.GuidanceMessage, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MacOsAppBundle_StageRejectsMissingInfoPlist()
    {
        var tempRoot = CreateTempDirectory("macos_missing_plist");
        try
        {
            var bundleDir = Path.Combine(tempRoot, "AssetStudio.app");
            var macOsDir = Path.Combine(bundleDir, "Contents", "MacOS");
            Directory.CreateDirectory(macOsDir);
            File.WriteAllText(Path.Combine(macOsDir, "AssetStudio.Avalonia"), "v0.25.1");

            var env = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                macOsDir,
                Path.Combine(macOsDir, "AssetStudio.Avalonia"),
                appImagePath: null,
                Path.Combine(tempRoot, "Updates"),
                isWindows: false,
                isLinux: false,
                isX64: false,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);

            var brokenBundleTar = BuildTarGzBytes(new Dictionary<string, string>
            {
                ["AssetStudio.app/Contents/MacOS/AssetStudio.Avalonia"] = "v0.26.0"
            });
            var sha = Convert.ToHexStringLower(SHA256.HashData(brokenBundleTar));
            var release = BuildMacOsRelease("0.26.0");
            var client = new FakeReleaseClient(release, $"{sha}  AssetStudio-osx-arm64-0.26.0.app.tar.gz\n", brokenBundleTar);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AppUpdatePackageManager.DownloadAndStageUpdateAsync(client, release, env));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MacOsAppBundle_AtomicSwapRollbackAndStartupReconciliation_WorkEndToEnd()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var tempRoot = CreateTempDirectory("macos_bundle_atomic");
        try
        {
            // Intentionally include 't' characters in path to ensure BSD/GNU sed json_escape preserves paths.
            var appsDir = Path.Combine(tempRoot, "test-target-apps");
            var bundleDir = Path.Combine(appsDir, "AssetStudio.app");
            var macOsDir = Path.Combine(bundleDir, "Contents", "MacOS");
            Directory.CreateDirectory(macOsDir);
            var exePath = Path.Combine(macOsDir, "AssetStudio.Avalonia");
            var plistPath = Path.Combine(bundleDir, "Contents", "Info.plist");
            File.WriteAllText(exePath, "#!/bin/sh\necho macos-v0.25.1\n");
            File.WriteAllText(plistPath, "<plist><string>0.25.1</string></plist>");
            File.WriteAllText(Path.Combine(macOsDir, "old-marker.txt"), "old");

            var tarGzBytes = BuildTarGzBytes(new Dictionary<string, string>
            {
                ["AssetStudio.app/Contents/Info.plist"] = "<plist><string>0.26.0</string></plist>",
                ["AssetStudio.app/Contents/MacOS/AssetStudio.Avalonia"] = "#!/bin/sh\necho macos-v0.26.0\n",
                ["AssetStudio.app/Contents/MacOS/arm64/libTexture2DDecoderNative.dylib"] = "fake-arm64-dylib"
            });
            var sha = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
            var release = BuildMacOsRelease("0.26.0");
            var client = new FakeReleaseClient(release, $"{sha}  AssetStudio-osx-arm64-0.26.0.app.tar.gz\n", tarGzBytes);

            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var envOld = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                macOsDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(client, release, envOld);
            Assert.Equal(AppUpdateInstallKind.MacOsAppBundle, manifest.InstallKind);
            Assert.Equal(bundleDir, manifest.TargetInstallPath);
            Assert.Equal("Contents/MacOS/AssetStudio.Avalonia", manifest.ExecutableRelativePath);
            Assert.Contains("0.25.1", File.ReadAllText(plistPath), StringComparison.Ordinal);

            // 1. Simulated swap failure rolls back cleanly without corrupting live bundle.
            var failPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, envOld, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            var scriptBody = File.ReadAllText(failPlan.ScriptPath);
            Assert.Contains("open -n \"$TARGET_DIR\"", scriptBody, StringComparison.Ordinal);
            Assert.Contains("cp -pPR \"$STAGED_DIR\" \"$NEW_DIR\"", scriptBody, StringComparison.Ordinal);
            Assert.Contains("codesign --verify --deep --strict \"$NEW_DIR\"", scriptBody, StringComparison.Ordinal);
            Assert.Contains("codesign --force --sign - \"$NEW_DIR\"", scriptBody, StringComparison.Ordinal);

            var failRc = RunScriptSync(failPlan.ScriptPath, new Dictionary<string, string>
            {
                ["ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL"] = "1"
            });
            Assert.NotEqual(0, failRc);
            Assert.Contains("0.25.1", File.ReadAllText(plistPath), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(macOsDir, "old-marker.txt")));

            var failStateJson = File.ReadAllText(envOld.ApplyStatePath);
            var parsedFailState = JsonSerializer.Deserialize<AppUpdateApplyState>(failStateJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(parsedFailState);
            Assert.Equal(AppUpdateApplyStatus.RolledBack, parsedFailState!.Status);
            Assert.Contains("test-target-apps", parsedFailState.BackupPath, StringComparison.Ordinal);

            // 2. Real swap replaces AssetStudio.app atomically.
            var okPlan = AtomicUpdateApplier.PrepareApplyScript(manifest, envOld, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            var okRc = RunScriptSync(okPlan.ScriptPath);
            Assert.Equal(0, okRc);

            Assert.Contains("0.26.0", File.ReadAllText(plistPath), StringComparison.Ordinal);
            Assert.Contains("macos-v0.26.0", File.ReadAllText(exePath), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(macOsDir, "arm64", "libTexture2DDecoderNative.dylib")));
            Assert.False(File.Exists(Path.Combine(macOsDir, "old-marker.txt")));

            // 3. Startup reconciliation on v0.26.0 removes backup directory and reports update success.
            var envNew = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.26.0"),
                macOsDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.Arm64);

            var reconcile = AtomicUpdateApplier.ReconcileStartupState(envNew);
            Assert.True(reconcile.JustUpdated);
            Assert.True(reconcile.CleanedBackup);
            Assert.False(Directory.Exists(okPlan.BackupPath));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MacOsPortableTarGz_AtomicSwapAndReconciliation_WorkEndToEnd()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var tempRoot = CreateTempDirectory("macos_portable_atomic");
        try
        {
            var installDir = Path.Combine(tempRoot, "AssetStudio-osx-x64");
            Directory.CreateDirectory(installDir);
            var exePath = Path.Combine(installDir, "AssetStudio.Avalonia");
            File.WriteAllText(exePath, "#!/bin/sh\necho portable-v0.25.1\n");

            var tarGzBytes = BuildTarGzBytes(new Dictionary<string, string>
            {
                ["AssetStudio-osx-x64/AssetStudio.Avalonia"] = "#!/bin/sh\necho portable-v0.26.0\n",
                ["AssetStudio-osx-x64/x64/libTexture2DDecoderNative.dylib"] = "fake-x64-dylib"
            });
            var sha = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
            var release = BuildMacOsRelease("0.26.0");
            var client = new FakeReleaseClient(release, $"{sha}  AssetStudio-osx-x64-0.26.0.tar.gz\n", tarGzBytes);

            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var envOld = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: true,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.X64);

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(client, release, envOld);
            var plan = AtomicUpdateApplier.PrepareApplyScript(manifest, envOld, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            var scriptBody = File.ReadAllText(plan.ScriptPath);
            Assert.Contains("codesign --verify --strict \"$NEW_DIR/$EXEC_REL\"", scriptBody, StringComparison.Ordinal);
            Assert.Equal(0, RunScriptSync(plan.ScriptPath));
            Assert.Contains("portable-v0.26.0", File.ReadAllText(exePath), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(installDir, "x64", "libTexture2DDecoderNative.dylib")));

            var envNew = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.26.0"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: true,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                isMacOS: true,
                architecture: Architecture.X64);

            var reconcile = AtomicUpdateApplier.ReconcileStartupState(envNew);
            Assert.True(reconcile.JustUpdated);
            Assert.True(reconcile.CleanedBackup);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MacOsCliArm64TarGz_AtomicSwapAndReconciliation_WorkEndToEnd()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var tempRoot = CreateTempDirectory("macos_cli_arm64_atomic");
        try
        {
            var installDir = Path.Combine(tempRoot, "test-cli-arm64", "AssetStudio.CLI-osx-arm64");
            Directory.CreateDirectory(installDir);
            var exePath = Path.Combine(installDir, "AssetStudio.CLI");
            File.WriteAllText(exePath, "#!/bin/sh\necho cli-osx-arm64-v0.25.1\n");

            var tarGzBytes = BuildTarGzBytes(new Dictionary<string, string>
            {
                ["AssetStudio.CLI-osx-arm64/AssetStudio.CLI"] = "#!/bin/sh\necho cli-osx-arm64-v0.26.0\n",
                ["AssetStudio.CLI-osx-arm64/arm64/libTexture2DDecoderNative.dylib"] = "fake-arm64-cli-dylib"
            });
            var sha = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
            var release = BuildMacOsRelease("0.26.0");
            var client = new FakeReleaseClient(release, $"{sha}  AssetStudio.CLI-osx-arm64-0.26.0.tar.gz\n", tarGzBytes);

            var updatesRoot = Path.Combine(tempRoot, "Updates");
            var envOld = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.25.1"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.Arm64,
                isMacOS: true);

            var manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(client, release, envOld);
            Assert.Equal(AppUpdateInstallKind.MacOsPortableTarGz, manifest.InstallKind);
            Assert.Equal("AssetStudio.CLI", manifest.ExecutableRelativePath);

            var plan = AtomicUpdateApplier.PrepareApplyScript(manifest, envOld, relaunchAfterApply: false, waitTimeoutSeconds: 5);
            Assert.Equal(0, RunScriptSync(plan.ScriptPath));
            Assert.Contains("cli-osx-arm64-v0.26.0", File.ReadAllText(exePath), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(installDir, "arm64", "libTexture2DDecoderNative.dylib")));

            var envNew = AppUpdateEnvironmentDetector.Detect(
                SemanticVersion.Parse("0.26.0"),
                installDir,
                exePath,
                appImagePath: null,
                updatesRoot,
                isWindows: false,
                isLinux: false,
                isX64: false,
                processId: 0,
                isDevelopmentBuildOverride: false,
                isWritableOverride: true,
                productKind: AppUpdateProductKind.Cli,
                architecture: Architecture.Arm64,
                isMacOS: true);

            var reconcile = AtomicUpdateApplier.ReconcileStartupState(envNew);
            Assert.True(reconcile.JustUpdated);
            Assert.True(reconcile.CleanedBackup);
            Assert.Contains("AssetStudio.CLI", reconcile.NoticeMessage, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static GitHubReleaseInfo BuildMacOsRelease(string version)
    {
        return new GitHubReleaseInfo(
            TagName: $"v{version}",
            Version: SemanticVersion.Parse(version),
            Name: $"AssetStudio v{version}",
            Body: "Synthetic macOS test release.",
            HtmlUrl: $"https://github.com/GustavoMartins123/AssetStudio/releases/tag/v{version}",
            IsPrerelease: false,
            IsDraft: false,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Assets: new[]
            {
                new GitHubReleaseAsset($"AssetStudio-osx-arm64-{version}.app.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-osx-arm64-{version}.app.tar.gz", 2048, "application/gzip"),
                new GitHubReleaseAsset($"AssetStudio-osx-arm64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-osx-arm64-{version}.tar.gz", 2048, "application/gzip"),
                new GitHubReleaseAsset($"AssetStudio-osx-x64-{version}.app.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-osx-x64-{version}.app.tar.gz", 2048, "application/gzip"),
                new GitHubReleaseAsset($"AssetStudio-osx-x64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio-osx-x64-{version}.tar.gz", 2048, "application/gzip"),
                new GitHubReleaseAsset($"AssetStudio.CLI-osx-arm64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-osx-arm64-{version}.tar.gz", 1024, "application/gzip"),
                new GitHubReleaseAsset($"AssetStudio.CLI-osx-x64-{version}.tar.gz", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/AssetStudio.CLI-osx-x64-{version}.tar.gz", 1024, "application/gzip"),
                new GitHubReleaseAsset("SHA256SUMS.txt", $"https://github.com/GustavoMartins123/AssetStudio/releases/download/v{version}/SHA256SUMS.txt", 256, "text/plain")
            });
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

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start /bin/sh.");
        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15000), "Atomic update script timed out.");
        return process.ExitCode;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"assetstudio_{prefix}_{Guid.NewGuid():N}");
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

    private sealed class FakeReleaseClient : IGitHubReleaseClient
    {
        private readonly string _checksumsContent;
        private readonly byte[] _assetPayload;

        public FakeReleaseClient(GitHubReleaseInfo? release, string checksumsContent, byte[] assetPayload)
        {
            Release = release;
            _checksumsContent = checksumsContent;
            _assetPayload = assetPayload;
        }

        public GitHubReleaseInfo? Release { get; }

        public Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Release);
        }

        public Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
        {
            if (Release != null
                && SemanticVersion.TryParse(tagOrVersion, out var parsed)
                && parsed == Release.Version)
            {
                return Task.FromResult<GitHubReleaseInfo?>(Release);
            }

            return Task.FromResult<GitHubReleaseInfo?>(null);
        }

        public Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_checksumsContent);
        }

        public async Task DownloadFileAsync(
            string url,
            string destinationFilePath,
            IProgress<AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            await File.WriteAllBytesAsync(destinationFilePath, _assetPayload, cancellationToken).ConfigureAwait(false);
            progress?.Report(new AppUpdateDownloadProgress(_assetPayload.Length, _assetPayload.Length, "Downloading..."));
        }
    }
}

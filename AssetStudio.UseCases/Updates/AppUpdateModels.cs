#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace AssetStudio.Updates;

public enum AppUpdateInstallKind
{
    WindowsPortableZip,
    WindowsPortableTarGz,
    LinuxAppImage,
    LinuxPortableTarGz,
    LinuxDebianPackage,
    MacOsAppBundle,
    MacOsPortableTarGz,
    ReadOnlyInstallation,
    DevelopmentBuild,
    Unsupported
}

public enum AppUpdateProductKind
{
    Avalonia,
    Cli
}

public enum AppUpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    UpdateAvailableSkipped,
    UpdateStagedPendingRestart,
    Error
}

public sealed record GitHubReleaseAsset(
    string Name,
    string DownloadUrl,
    long SizeBytes,
    string ContentType);

public sealed record GitHubReleaseInfo(
    string TagName,
    SemanticVersion Version,
    string Name,
    string Body,
    string HtmlUrl,
    bool IsPrerelease,
    bool IsDraft,
    DateTimeOffset? PublishedAtUtc,
    IReadOnlyList<GitHubReleaseAsset> Assets);

public sealed record AppUpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    string StageDescription)
{
    public double? PercentComplete =>
        TotalBytes.HasValue && TotalBytes.Value > 0
            ? Math.Clamp(BytesReceived * 100.0 / TotalBytes.Value, 0.0, 100.0)
            : null;
}

public sealed record AppUpdateAssetSelection(
    AppUpdateInstallKind InstallKind,
    bool CanSelfUpdateInPlace,
    GitHubReleaseAsset? TargetAsset,
    GitHubReleaseAsset? ChecksumsAsset,
    string GuidanceMessage);

public sealed class AppUpdateEnvironment
{
    public AppUpdateProductKind ProductKind { get; init; } = AppUpdateProductKind.Avalonia;
    public bool IsCli => ProductKind == AppUpdateProductKind.Cli;
    public required SemanticVersion CurrentVersion { get; init; }
    public required string InstallDirectory { get; init; }
    public required string ExecutablePath { get; init; }
    public string? AppImagePath { get; init; }
    public string? AppBundlePath { get; init; }
    public required string UpdatesRootDirectory { get; init; }
    public required AppUpdateInstallKind InstallKind { get; init; }
    public bool IsWindows { get; init; }
    public bool IsLinux { get; init; }
    public bool IsMacOS { get; init; }
    public Architecture ProcessArchitecture { get; init; } = Architecture.X64;
    public int CurrentProcessId { get; init; }

    public string? RuntimeIdentifier =>
        AppUpdateEnvironmentDetector.ResolveRuntimeIdentifier(IsWindows, IsLinux, IsMacOS, ProcessArchitecture);

    public bool SupportsAtomicSelfUpdate =>
        InstallKind is AppUpdateInstallKind.WindowsPortableZip
            or AppUpdateInstallKind.WindowsPortableTarGz
            or AppUpdateInstallKind.LinuxAppImage
            or AppUpdateInstallKind.LinuxPortableTarGz
            or AppUpdateInstallKind.MacOsAppBundle
            or AppUpdateInstallKind.MacOsPortableTarGz;

    public string? EffectiveTargetInstallPath => InstallKind switch
    {
        AppUpdateInstallKind.LinuxAppImage => AppImagePath,
        AppUpdateInstallKind.MacOsAppBundle => AppBundlePath,
        _ => InstallDirectory
    };

    public string PendingManifestPath => Path.Combine(UpdatesRootDirectory, "pending-update.json");
    public string ApplyStatePath => Path.Combine(UpdatesRootDirectory, "update-state.json");
    public string StagingRootDirectory => Path.Combine(UpdatesRootDirectory, "staging");
    public string ApplyScriptsDirectory => Path.Combine(UpdatesRootDirectory, "apply");
    public string BackupsRootDirectory => Path.Combine(UpdatesRootDirectory, "backups");

    public string InstallKindDisplayName => InstallKind switch
    {
        AppUpdateInstallKind.WindowsPortableZip => "Windows Portable",
        AppUpdateInstallKind.WindowsPortableTarGz => "Windows Portable (ARM64)",
        AppUpdateInstallKind.LinuxAppImage => "Linux AppImage",
        AppUpdateInstallKind.LinuxPortableTarGz => ProcessArchitecture == Architecture.Arm64
            ? "Linux Portable (ARM64)"
            : "Linux Portable",
        AppUpdateInstallKind.LinuxDebianPackage => "Linux Debian Package (.deb)",
        AppUpdateInstallKind.MacOsAppBundle => ProcessArchitecture == Architecture.Arm64
            ? "macOS App Bundle (Apple Silicon)"
            : "macOS App Bundle (Intel)",
        AppUpdateInstallKind.MacOsPortableTarGz => ProcessArchitecture == Architecture.Arm64
            ? "macOS Portable (Apple Silicon)"
            : "macOS Portable (Intel)",
        AppUpdateInstallKind.ReadOnlyInstallation => "Read-only Installation",
        AppUpdateInstallKind.DevelopmentBuild => "Development Build",
        _ => "Unsupported Platform"
    };
}

public sealed class StagedUpdateManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("targetVersion")]
    public string TargetVersion { get; set; } = string.Empty;

    [JsonPropertyName("previousVersion")]
    public string PreviousVersion { get; set; } = string.Empty;

    [JsonPropertyName("installKind")]
    public AppUpdateInstallKind InstallKind { get; set; }

    [JsonPropertyName("assetName")]
    public string AssetName { get; set; } = string.Empty;

    [JsonPropertyName("expectedSha256")]
    public string ExpectedSha256 { get; set; } = string.Empty;

    [JsonPropertyName("stagedPayloadPath")]
    public string StagedPayloadPath { get; set; } = string.Empty;

    [JsonPropertyName("targetInstallPath")]
    public string TargetInstallPath { get; set; } = string.Empty;

    [JsonPropertyName("executableRelativePath")]
    public string ExecutableRelativePath { get; set; } = string.Empty;

    [JsonPropertyName("releaseUrl")]
    public string ReleaseUrl { get; set; } = string.Empty;

    [JsonPropertyName("releaseTitle")]
    public string ReleaseTitle { get; set; } = string.Empty;

    [JsonPropertyName("releaseNotes")]
    public string ReleaseNotes { get; set; } = string.Empty;

    [JsonPropertyName("stagedAtUtc")]
    public DateTimeOffset StagedAtUtc { get; set; }
}

public static class AppUpdateApplyStatus
{
    public const string PendingApply = "PendingApply";
    public const string Applied = "Applied";
    public const string Completed = "Completed";
    public const string RolledBack = "RolledBack";
    public const string Failed = "Failed";
}

public sealed class AppUpdateApplyState
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("fromVersion")]
    public string FromVersion { get; set; } = string.Empty;

    [JsonPropertyName("toVersion")]
    public string ToVersion { get; set; } = string.Empty;

    [JsonPropertyName("installKind")]
    public string InstallKind { get; set; } = string.Empty;

    [JsonPropertyName("backupPath")]
    public string BackupPath { get; set; } = string.Empty;

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }
}

public sealed record AppUpdateCheckResult(
    AppUpdateCheckStatus Status,
    SemanticVersion CurrentVersion,
    GitHubReleaseInfo? LatestRelease,
    AppUpdateAssetSelection? AssetSelection,
    StagedUpdateManifest? StagedManifest,
    string? ErrorMessage = null);

public sealed record AppUpdateStartupReconciliation(
    bool JustUpdated,
    bool PreviousUpdateFailedOrRolledBack,
    string? NoticeTitle,
    string? NoticeMessage,
    StagedUpdateManifest? PendingStagedUpdate,
    bool CleanedBackup);

public static class AppUpdateEnvironmentDetector
{
    public const string DefaultRepositoryOwner = "GustavoMartins123";
    public const string DefaultRepositoryName = "AssetStudio";

    public static AppUpdateEnvironment DetectCurrent(string currentVersionText)
        => DetectCurrent(currentVersionText, AppUpdateProductKind.Avalonia);

    public static AppUpdateEnvironment DetectCurrent(
        string currentVersionText,
        AppUpdateProductKind productKind)
    {
        var currentVersion = SemanticVersion.TryParse(currentVersionText, out var parsed) && parsed != null
            ? parsed
            : new SemanticVersion(0, 25, 1);

        var isWindows = OperatingSystem.IsWindows();
        var isLinux = OperatingSystem.IsLinux();
        var isMacOS = OperatingSystem.IsMacOS();
        var architecture = RuntimeInformation.ProcessArchitecture;
        var baseDir = TrimTrailingSeparators(AppContext.BaseDirectory);
        var defaultExecutableName = productKind == AppUpdateProductKind.Cli
            ? (isWindows ? "AssetStudio.CLI.exe" : "AssetStudio.CLI")
            : (isWindows ? "AssetStudio.Avalonia.exe" : "AssetStudio.Avalonia");
        var exePath = Environment.ProcessPath ?? Path.Combine(baseDir, defaultExecutableName);
        var appImageEnv = isLinux && productKind != AppUpdateProductKind.Cli
            ? Environment.GetEnvironmentVariable("APPIMAGE")
            : null;
        var appBundlePath = isMacOS && productKind == AppUpdateProductKind.Avalonia
            ? TryResolveMacOsAppBundlePath(baseDir, exePath)
            : null;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            localAppData = !string.IsNullOrWhiteSpace(userProfile)
                ? Path.Combine(userProfile, ".local", "share")
                : Path.GetTempPath();
        }

        var updatesRoot = Path.Combine(
            localAppData,
            productKind == AppUpdateProductKind.Cli ? "AssetStudio.CLI" : "AssetStudio",
            "Updates");

        return Detect(
            currentVersion: currentVersion,
            installDirectory: baseDir,
            executablePath: exePath,
            appImagePath: appImageEnv,
            updatesRootDirectory: updatesRoot,
            isWindows: isWindows,
            isLinux: isLinux,
            isX64: architecture == Architecture.X64,
            processId: Environment.ProcessId,
            productKind: productKind,
            architecture: architecture,
            isMacOS: isMacOS,
            appBundlePath: appBundlePath);
    }

    public static AppUpdateEnvironment Detect(
        SemanticVersion currentVersion,
        string installDirectory,
        string executablePath,
        string? appImagePath,
        string updatesRootDirectory,
        bool isWindows,
        bool isLinux,
        bool isX64 = true,
        int? processId = null,
        bool? isDevelopmentBuildOverride = null,
        bool? isWritableOverride = null,
        AppUpdateProductKind productKind = AppUpdateProductKind.Avalonia,
        Architecture? architecture = null,
        bool isMacOS = false,
        string? appBundlePath = null)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        var resolvedArchitecture = architecture ?? (isX64 ? Architecture.X64 : Architecture.X86);
        var targetIsUnix = isLinux || isMacOS;
        var normalizedInstallDir = NormalizeTargetPath(installDirectory, targetIsUnix);
        var normalizedUpdatesRoot = Path.GetFullPath(updatesRootDirectory);

        // The CLI is distributed as a standalone portable archive, never as an AppImage, .deb, or .app bundle.
        // Do not let a parent GUI launch environment redirect CLI updates to the GUI package.
        var normalizedAppImage = productKind == AppUpdateProductKind.Cli || string.IsNullOrWhiteSpace(appImagePath)
            ? null
            : NormalizeTargetPath(appImagePath, targetIsUnix);

        var defaultExeName = productKind == AppUpdateProductKind.Cli
            ? (isWindows ? "AssetStudio.CLI.exe" : "AssetStudio.CLI")
            : (isWindows ? "AssetStudio.Avalonia.exe" : "AssetStudio.Avalonia");
        var normalizedExecutablePath = string.IsNullOrWhiteSpace(executablePath)
            ? Path.Combine(normalizedInstallDir, defaultExeName)
            : NormalizeTargetPath(executablePath, targetIsUnix);

        var rawAppBundle = isMacOS && productKind == AppUpdateProductKind.Avalonia
            ? (!string.IsNullOrWhiteSpace(appBundlePath)
                ? appBundlePath
                : TryResolveMacOsAppBundlePath(normalizedInstallDir, normalizedExecutablePath))
            : null;
        var normalizedAppBundle = string.IsNullOrWhiteSpace(rawAppBundle)
            ? null
            : NormalizeTargetPath(rawAppBundle, targetIsUnix);

        var isDevBuild = isDevelopmentBuildOverride ?? LooksLikeDevelopmentBuild(normalizedInstallDir);
        var installKind = ResolveInstallKind(
            normalizedInstallDir,
            normalizedAppImage,
            normalizedAppBundle,
            isWindows,
            isLinux,
            isMacOS,
            resolvedArchitecture,
            productKind,
            isDevBuild,
            isWritableOverride);

        return new AppUpdateEnvironment
        {
            ProductKind = productKind,
            CurrentVersion = currentVersion,
            InstallDirectory = normalizedInstallDir,
            ExecutablePath = normalizedExecutablePath,
            AppImagePath = normalizedAppImage,
            AppBundlePath = normalizedAppBundle,
            UpdatesRootDirectory = normalizedUpdatesRoot,
            InstallKind = installKind,
            IsWindows = isWindows,
            IsLinux = isLinux,
            IsMacOS = isMacOS,
            ProcessArchitecture = resolvedArchitecture,
            CurrentProcessId = processId ?? Environment.ProcessId
        };
    }

    public static string? ResolveRuntimeIdentifier(bool isWindows, bool isLinux, bool isMacOS, Architecture architecture)
    {
        if (isMacOS)
        {
            return architecture switch
            {
                Architecture.Arm64 => "osx-arm64",
                Architecture.X64 => "osx-x64",
                _ => null
            };
        }

        if (isLinux)
        {
            return architecture switch
            {
                Architecture.X64 => "linux-x64",
                Architecture.Arm64 => "linux-arm64",
                _ => null
            };
        }

        if (isWindows)
        {
            return architecture switch
            {
                Architecture.X64 => "win-x64",
                Architecture.Arm64 => "win-arm64",
                _ => null
            };
        }

        return null;
    }

    internal static string? TryResolveMacOsAppBundlePath(string installDirectory, string? executablePath)
    {
        var fromDir = ExtractMacOsAppBundleRoot(installDirectory);
        if (!string.IsNullOrWhiteSpace(fromDir))
        {
            return fromDir;
        }

        return string.IsNullOrWhiteSpace(executablePath)
            ? null
            : ExtractMacOsAppBundleRoot(executablePath);
    }

    private static string? ExtractMacOsAppBundleRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = TrimTrailingSeparators(path.Replace('\\', '/'));
        const string marker = ".app/Contents/MacOS";
        var idx = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx <= 0)
        {
            return null;
        }

        var endOfBundle = idx + 4; // include ".app"
        var afterMarker = idx + marker.Length;
        if (afterMarker < normalized.Length && normalized[afterMarker] != '/')
        {
            return null;
        }

        return normalized[..endOfBundle];
    }

    private static bool LooksLikeReadOnlyMacOsLocation(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase);
    }

    private static AppUpdateInstallKind ResolveInstallKind(
        string installDirectory,
        string? appImagePath,
        string? appBundlePath,
        bool isWindows,
        bool isLinux,
        bool isMacOS,
        Architecture architecture,
        AppUpdateProductKind productKind,
        bool isDevBuild,
        bool? isWritableOverride)
    {
        if (!isWindows && !isLinux && !isMacOS)
        {
            return AppUpdateInstallKind.Unsupported;
        }

        if (productKind == AppUpdateProductKind.Cli)
        {
            if (ResolveRuntimeIdentifier(isWindows, isLinux, isMacOS, architecture) == null)
            {
                return AppUpdateInstallKind.Unsupported;
            }

            if (isDevBuild)
            {
                return AppUpdateInstallKind.DevelopmentBuild;
            }

            if (isMacOS && LooksLikeReadOnlyMacOsLocation(installDirectory))
            {
                return AppUpdateInstallKind.ReadOnlyInstallation;
            }

            var cliParent = Path.GetDirectoryName(installDirectory);
            var canSwapCliDir = isWritableOverride ?? (CanWriteToDirectory(installDirectory) && !string.IsNullOrEmpty(cliParent) && CanWriteToDirectory(cliParent));
            if (!canSwapCliDir)
            {
                return AppUpdateInstallKind.ReadOnlyInstallation;
            }

            return isWindows
                ? (architecture == Architecture.Arm64
                    ? AppUpdateInstallKind.WindowsPortableTarGz
                    : AppUpdateInstallKind.WindowsPortableZip)
                : isLinux
                    ? AppUpdateInstallKind.LinuxPortableTarGz
                    : AppUpdateInstallKind.MacOsPortableTarGz;
        }

        if (isMacOS)
        {
            if (architecture is not (Architecture.Arm64 or Architecture.X64))
            {
                return AppUpdateInstallKind.Unsupported;
            }

            if (isDevBuild)
            {
                return AppUpdateInstallKind.DevelopmentBuild;
            }

            if (!string.IsNullOrWhiteSpace(appBundlePath))
            {
                if (LooksLikeReadOnlyMacOsLocation(appBundlePath))
                {
                    return AppUpdateInstallKind.ReadOnlyInstallation;
                }

                var bundleParent = Path.GetDirectoryName(appBundlePath);
                var canSwapBundle = isWritableOverride ?? (CanWriteToDirectory(appBundlePath) && !string.IsNullOrEmpty(bundleParent) && CanWriteToDirectory(bundleParent));
                return canSwapBundle ? AppUpdateInstallKind.MacOsAppBundle : AppUpdateInstallKind.ReadOnlyInstallation;
            }

            if (LooksLikeReadOnlyMacOsLocation(installDirectory))
            {
                return AppUpdateInstallKind.ReadOnlyInstallation;
            }

            var macParent = Path.GetDirectoryName(installDirectory);
            var canSwapMacDir = isWritableOverride ?? (CanWriteToDirectory(installDirectory) && !string.IsNullOrEmpty(macParent) && CanWriteToDirectory(macParent));
            return canSwapMacDir ? AppUpdateInstallKind.MacOsPortableTarGz : AppUpdateInstallKind.ReadOnlyInstallation;
        }

        if (architecture != Architecture.X64)
        {
            return AppUpdateInstallKind.Unsupported;
        }

        if (isLinux && !string.IsNullOrWhiteSpace(appImagePath))
        {
            var appImageDir = Path.GetDirectoryName(appImagePath);
            var writable = isWritableOverride ?? (!string.IsNullOrEmpty(appImageDir) && CanWriteToDirectory(appImageDir));
            return writable ? AppUpdateInstallKind.LinuxAppImage : AppUpdateInstallKind.ReadOnlyInstallation;
        }

        if (isDevBuild)
        {
            return AppUpdateInstallKind.DevelopmentBuild;
        }

        if (isLinux && LooksLikeDebianPackageInstall(installDirectory))
        {
            return AppUpdateInstallKind.LinuxDebianPackage;
        }

        var parentDir = Path.GetDirectoryName(installDirectory);
        var canSwapInstallDir = isWritableOverride ?? (CanWriteToDirectory(installDirectory) && !string.IsNullOrEmpty(parentDir) && CanWriteToDirectory(parentDir));
        if (!canSwapInstallDir)
        {
            return AppUpdateInstallKind.ReadOnlyInstallation;
        }

        return isWindows
            ? AppUpdateInstallKind.WindowsPortableZip
            : AppUpdateInstallKind.LinuxPortableTarGz;
    }

    internal static bool LooksLikeDevelopmentBuild(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return false;
        }

        var normalized = installDirectory.Replace('\\', '/').TrimEnd('/');
        if (normalized.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/bin/Debug", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/bin/Release", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Detect SDK UseArtifactsOutput=true layouts such as .../bin/AssetStudio.CLI/release.
        if ((normalized.EndsWith("/debug", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith("/release", StringComparison.OrdinalIgnoreCase))
            && normalized.Contains("/bin/AssetStudio.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            for (var current = new DirectoryInfo(installDirectory); current != null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia.csproj"))
                    || File.Exists(Path.Combine(current.FullName, "AssetStudio.CLI.csproj"))
                    || File.Exists(Path.Combine(current.FullName, "AssetStudio.sln")))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool LooksLikeDebianPackageInstall(string installDirectory)
    {
        var normalized = installDirectory.Replace('\\', '/');
        return normalized.StartsWith("/usr/lib/assetstudio", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/usr/share/assetstudio", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/opt/assetstudio", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanWriteToDirectory(string directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return false;
            }

            var probe = Path.Combine(directory, $".assetstudio-write-probe-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0);
            }

            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeTargetPath(string path, bool targetIsUnix)
    {
        if (targetIsUnix && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && path.StartsWith('/'))
        {
            return TrimTrailingSeparators(path.Replace('\\', '/'));
        }

        return TrimTrailingSeparators(Path.GetFullPath(path));
    }

    private static string TrimTrailingSeparators(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }
}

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
    LinuxAppImage,
    LinuxPortableTarGz,
    LinuxDebianPackage,
    ReadOnlyInstallation,
    DevelopmentBuild,
    Unsupported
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
    public required SemanticVersion CurrentVersion { get; init; }
    public required string InstallDirectory { get; init; }
    public required string ExecutablePath { get; init; }
    public string? AppImagePath { get; init; }
    public required string UpdatesRootDirectory { get; init; }
    public required AppUpdateInstallKind InstallKind { get; init; }
    public bool IsWindows { get; init; }
    public bool IsLinux { get; init; }
    public int CurrentProcessId { get; init; }

    public bool SupportsAtomicSelfUpdate =>
        InstallKind is AppUpdateInstallKind.WindowsPortableZip
            or AppUpdateInstallKind.LinuxAppImage
            or AppUpdateInstallKind.LinuxPortableTarGz;

    public string PendingManifestPath => Path.Combine(UpdatesRootDirectory, "pending-update.json");
    public string ApplyStatePath => Path.Combine(UpdatesRootDirectory, "update-state.json");
    public string StagingRootDirectory => Path.Combine(UpdatesRootDirectory, "staging");
    public string ApplyScriptsDirectory => Path.Combine(UpdatesRootDirectory, "apply");
    public string BackupsRootDirectory => Path.Combine(UpdatesRootDirectory, "backups");

    public string InstallKindDisplayName => InstallKind switch
    {
        AppUpdateInstallKind.WindowsPortableZip => "Windows Portable",
        AppUpdateInstallKind.LinuxAppImage => "Linux AppImage",
        AppUpdateInstallKind.LinuxPortableTarGz => "Linux Portable",
        AppUpdateInstallKind.LinuxDebianPackage => "Linux Debian Package (.deb)",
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
    {
        var currentVersion = SemanticVersion.TryParse(currentVersionText, out var parsed) && parsed != null
            ? parsed
            : new SemanticVersion(0, 24, 0);

        var isWindows = OperatingSystem.IsWindows();
        var isLinux = OperatingSystem.IsLinux();
        var baseDir = TrimTrailingSeparators(AppContext.BaseDirectory);
        var exePath = Environment.ProcessPath ?? Path.Combine(baseDir, isWindows ? "AssetStudio.Avalonia.exe" : "AssetStudio.Avalonia");
        var appImageEnv = isLinux ? Environment.GetEnvironmentVariable("APPIMAGE") : null;
        var updatesRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AssetStudio",
            "Updates");

        return Detect(
            currentVersion: currentVersion,
            installDirectory: baseDir,
            executablePath: exePath,
            appImagePath: appImageEnv,
            updatesRootDirectory: updatesRoot,
            isWindows: isWindows,
            isLinux: isLinux,
            isX64: RuntimeInformation.ProcessArchitecture == Architecture.X64,
            processId: Environment.ProcessId);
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
        bool? isWritableOverride = null)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        var normalizedInstallDir = NormalizeTargetPath(installDirectory, isLinux);
        var normalizedUpdatesRoot = Path.GetFullPath(updatesRootDirectory);
        var normalizedAppImage = string.IsNullOrWhiteSpace(appImagePath)
            ? null
            : NormalizeTargetPath(appImagePath, isLinux);

        var isDevBuild = isDevelopmentBuildOverride ?? LooksLikeDevelopmentBuild(normalizedInstallDir);
        var installKind = ResolveInstallKind(
            normalizedInstallDir,
            normalizedAppImage,
            isWindows,
            isLinux,
            isX64,
            isDevBuild,
            isWritableOverride);

        return new AppUpdateEnvironment
        {
            CurrentVersion = currentVersion,
            InstallDirectory = normalizedInstallDir,
            ExecutablePath = string.IsNullOrWhiteSpace(executablePath)
                ? Path.Combine(normalizedInstallDir, isWindows ? "AssetStudio.Avalonia.exe" : "AssetStudio.Avalonia")
                : NormalizeTargetPath(executablePath, isLinux),
            AppImagePath = normalizedAppImage,
            UpdatesRootDirectory = normalizedUpdatesRoot,
            InstallKind = installKind,
            IsWindows = isWindows,
            IsLinux = isLinux,
            CurrentProcessId = processId ?? Environment.ProcessId
        };
    }

    private static AppUpdateInstallKind ResolveInstallKind(
        string installDirectory,
        string? appImagePath,
        bool isWindows,
        bool isLinux,
        bool isX64,
        bool isDevBuild,
        bool? isWritableOverride)
    {
        if (!isX64 || (!isWindows && !isLinux))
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

        var normalized = installDirectory.Replace('\\', '/');
        if (normalized.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var current = new DirectoryInfo(installDirectory);
            for (var depth = 0; depth < 6 && current != null; depth++, current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia.csproj"))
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

    private static string NormalizeTargetPath(string path, bool targetIsLinux)
    {
        if (targetIsLinux && !OperatingSystem.IsLinux() && path.StartsWith('/'))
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

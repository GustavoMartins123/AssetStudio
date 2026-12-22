#nullable enable
using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Updates;

public static class Sha256SumsParser
{
    public static IReadOnlyDictionary<string, string> Parse(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content))
        {
            return map;
        }

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            var splitIdx = -1;
            for (var i = 0; i < trimmed.Length; i++)
            {
                if (char.IsWhiteSpace(trimmed[i]))
                {
                    splitIdx = i;
                    break;
                }
            }

            if (splitIdx <= 0)
            {
                continue;
            }

            var hash = trimmed[..splitIdx].Trim();
            if (!IsValidSha256Hex(hash))
            {
                continue;
            }

            var fileToken = trimmed[splitIdx..].Trim();
            if (fileToken.StartsWith('*'))
            {
                fileToken = fileToken[1..].TrimStart();
            }

            if (fileToken.StartsWith("./", StringComparison.Ordinal))
            {
                fileToken = fileToken[2..];
            }

            var fileName = Path.GetFileName(fileToken.Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                map[fileName] = hash.ToLowerInvariant();
            }
        }

        return map;
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var isHex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Selects platform-appropriate GitHub Release packages, verifies SHA-256 digests against
/// <c>SHA256SUMS.txt</c>, extracts payloads with strict path-confinement validation, and writes
/// staging manifests without ever mutating the running installation.
/// </summary>
public static class AppUpdatePackageManager
{
    private const int CurrentManifestSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppUpdateAssetSelection SelectAssetForEnvironment(
        GitHubReleaseInfo release,
        AppUpdateEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(environment);

        var version = release.Version.NormalizedString;
        var checksumsAsset = release.Assets.FirstOrDefault(static a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        if (environment.ProductKind == AppUpdateProductKind.Cli)
        {
            return SelectCliAssetForEnvironment(release, environment, checksumsAsset);
        }

        switch (environment.InstallKind)
        {
            case AppUpdateInstallKind.WindowsPortableZip:
            {
                var exact = $"AssetStudio-win-x64-{version}.zip";
                var asset = FindAsset(release.Assets, exact, static name =>
                    name.StartsWith("AssetStudio-win-x64-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                return asset != null
                    ? new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: true,
                        TargetAsset: asset,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: "Ready to download and stage Windows portable update.")
                    : new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: false,
                        TargetAsset: null,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Release {release.TagName} does not contain a Windows x64 portable package ({exact}).");
            }

            case AppUpdateInstallKind.LinuxAppImage:
            {
                var exact = $"AssetStudio-{version}-x86_64.AppImage";
                var asset = FindAsset(release.Assets, exact, static name =>
                    name.StartsWith("AssetStudio-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase));
                return asset != null
                    ? new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: true,
                        TargetAsset: asset,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: "Ready to download and stage Linux AppImage update.")
                    : new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: false,
                        TargetAsset: null,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Release {release.TagName} does not contain a Linux AppImage package ({exact}).");
            }

            case AppUpdateInstallKind.LinuxPortableTarGz:
            {
                var exact = $"AssetStudio-linux-x64-{version}.tar.gz";
                var asset = FindAsset(release.Assets, exact, static name =>
                    name.StartsWith("AssetStudio-linux-x64-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase));
                return asset != null
                    ? new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: true,
                        TargetAsset: asset,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: "Ready to download and stage Linux portable update.")
                    : new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: false,
                        TargetAsset: null,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Release {release.TagName} does not contain a Linux x64 portable package ({exact}).");
            }

            case AppUpdateInstallKind.MacOsAppBundle:
            {
                var rid = environment.RuntimeIdentifier ?? "osx-arm64";
                var exact = $"AssetStudio-{rid}-{version}.app.tar.gz";
                var prefix = $"AssetStudio-{rid}-";
                var asset = FindAsset(release.Assets, exact, name =>
                    name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".app.tar.gz", StringComparison.OrdinalIgnoreCase));
                return asset != null
                    ? new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: true,
                        TargetAsset: asset,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Ready to download and stage macOS app bundle update ({rid}).")
                    : new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: false,
                        TargetAsset: null,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Release {release.TagName} does not contain a macOS {rid} app bundle package ({exact}).");
            }

            case AppUpdateInstallKind.MacOsPortableTarGz:
            {
                var rid = environment.RuntimeIdentifier ?? "osx-arm64";
                var exact = $"AssetStudio-{rid}-{version}.tar.gz";
                var prefix = $"AssetStudio-{rid}-";
                var asset = FindAsset(release.Assets, exact, name =>
                    name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".app.tar.gz", StringComparison.OrdinalIgnoreCase));
                return asset != null
                    ? new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: true,
                        TargetAsset: asset,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Ready to download and stage macOS portable update ({rid}).")
                    : new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: false,
                        TargetAsset: null,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Release {release.TagName} does not contain a macOS {rid} portable package ({exact}).");
            }

            case AppUpdateInstallKind.LinuxDebianPackage:
            {
                var exact = $"assetstudio_{version}_amd64.deb";
                var debAsset = FindAsset(release.Assets, exact, static name =>
                    name.StartsWith("assetstudio_", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".deb", StringComparison.OrdinalIgnoreCase));
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: debAsset,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: "AssetStudio is installed as a system Debian package (.deb). Open the GitHub release to install the new .deb with your package manager (sudo apt install ./assetstudio_*.deb).");
            }

            case AppUpdateInstallKind.DevelopmentBuild:
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: null,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: "Running from a local development/build directory. Self-update is disabled to protect your workspace; open the GitHub release page to inspect or download builds.");

            case AppUpdateInstallKind.ReadOnlyInstallation:
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: null,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: "The installation directory is not writable by the current user. Open the GitHub release page to update manually or use a writable AppImage/portable installation.");

            default:
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: null,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: "Automatic in-place update is not supported on this platform. Please download the update from the GitHub release page.");
        }
    }

    public static GitHubReleaseAsset? SelectCliAsset(
        GitHubReleaseInfo release,
        string? runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (string.IsNullOrWhiteSpace(runtimeIdentifier))
        {
            return null;
        }

        var rid = runtimeIdentifier.Trim().ToLowerInvariant();
        var version = release.Version.NormalizedString;
        var extension = rid == "win-x64" ? ".zip" : ".tar.gz";
        var exact = $"AssetStudio.CLI-{rid}-{version}{extension}";
        var versionedPrefix = $"AssetStudio.CLI-{rid}-";
        var unversionedExact = $"AssetStudio.CLI-{rid}{extension}";

        return FindAsset(release.Assets, exact, name =>
            (name.StartsWith(versionedPrefix, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            || string.Equals(name, unversionedExact, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<StagedUpdateManifest> DownloadAndStageUpdateAsync(
        IGitHubReleaseClient releaseClient,
        GitHubReleaseInfo release,
        AppUpdateEnvironment environment,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(releaseClient);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(environment);

        if (release.Version <= environment.CurrentVersion)
        {
            throw new InvalidOperationException(
                $"Release {release.Version.PrefixedString} is not newer than current version {environment.CurrentVersion.PrefixedString}.");
        }

        var selection = SelectAssetForEnvironment(release, environment);
        if (!selection.CanSelfUpdateInPlace || selection.TargetAsset == null)
        {
            throw new InvalidOperationException(selection.GuidanceMessage);
        }

        if (selection.ChecksumsAsset == null)
        {
            throw new InvalidDataException(
                $"Release {release.TagName} is missing SHA256SUMS.txt; refusing to stage an unverified update package.");
        }

        progress?.Report(new AppUpdateDownloadProgress(0, null, "Fetching release checksums (SHA256SUMS.txt)..."));
        var checksumsContent = await releaseClient.DownloadTextAsync(selection.ChecksumsAsset.DownloadUrl, cancellationToken).ConfigureAwait(false);
        var checksumMap = Sha256SumsParser.Parse(checksumsContent);
        if (!checksumMap.TryGetValue(selection.TargetAsset.Name, out var expectedSha256)
            || !Sha256SumsParser.IsValidSha256Hex(expectedSha256))
        {
            throw new InvalidDataException(
                $"SHA256SUMS.txt does not contain a valid SHA-256 entry for '{selection.TargetAsset.Name}'.");
        }

        var versionToken = SanitizePathToken(release.Version.NormalizedString);
        var stagingVersionDir = Path.Combine(environment.StagingRootDirectory, versionToken);
        var tempWorkDir = Path.Combine(environment.StagingRootDirectory, $".work-{versionToken}-{Guid.NewGuid():N}");
        var downloadedFilePath = Path.Combine(tempWorkDir, selection.TargetAsset.Name);
        var extractedRootDir = Path.Combine(tempWorkDir, "payload");

        Directory.CreateDirectory(tempWorkDir);

        try
        {
            await releaseClient.DownloadFileAsync(
                selection.TargetAsset.DownloadUrl,
                downloadedFilePath,
                progress,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new AppUpdateDownloadProgress(
                selection.TargetAsset.SizeBytes,
                selection.TargetAsset.SizeBytes > 0 ? selection.TargetAsset.SizeBytes : null,
                "Verifying SHA-256 package integrity..."));

            var actualSha256 = await ComputeFileSha256Async(downloadedFilePath, cancellationToken).ConfigureAwait(false);
            if (!FixedTimeHexEquals(actualSha256, expectedSha256))
            {
                throw new InvalidDataException(
                    $"SHA-256 verification failed for '{selection.TargetAsset.Name}'. Expected {expectedSha256}, got {actualSha256}.");
            }

            progress?.Report(new AppUpdateDownloadProgress(
                selection.TargetAsset.SizeBytes,
                selection.TargetAsset.SizeBytes > 0 ? selection.TargetAsset.SizeBytes : null,
                "Staging update payload safely..."));

            string stagedPayloadRelativeOrFinal;
            string executableRelativePath;
            string targetInstallPath;

            if (environment.InstallKind == AppUpdateInstallKind.LinuxAppImage)
            {
                Directory.CreateDirectory(extractedRootDir);
                var stagedAppImagePath = Path.Combine(extractedRootDir, selection.TargetAsset.Name);
                File.Move(downloadedFilePath, stagedAppImagePath, overwrite: true);
                EnsureUnixExecutablePermission(stagedAppImagePath);

                stagedPayloadRelativeOrFinal = Path.Combine(stagingVersionDir, "payload", selection.TargetAsset.Name);
                executableRelativePath = selection.TargetAsset.Name;
                targetInstallPath = environment.AppImagePath
                    ?? throw new InvalidOperationException("AppImage path is unavailable for LinuxAppImage update.");
            }
            else if (environment.InstallKind == AppUpdateInstallKind.WindowsPortableZip)
            {
                ExtractZipWithPathConfinement(downloadedFilePath, extractedRootDir, cancellationToken);
                var expectedExecutableName = GetExpectedExecutableName(environment);
                UnwrapSingleTopLevelDirectoryIfNeeded(extractedRootDir, expectedExecutableName);
                var exePath = LocateRequiredExecutable(extractedRootDir, expectedExecutableName);
                executableRelativePath = Path.GetRelativePath(extractedRootDir, exePath);
                stagedPayloadRelativeOrFinal = Path.Combine(stagingVersionDir, "payload");
                targetInstallPath = environment.InstallDirectory;
            }
            else if (environment.InstallKind is AppUpdateInstallKind.WindowsPortableTarGz
                or AppUpdateInstallKind.LinuxPortableTarGz
                or AppUpdateInstallKind.MacOsPortableTarGz)
            {
                ExtractTarGzWithPathConfinement(downloadedFilePath, extractedRootDir, cancellationToken);
                var expectedExecutableName = GetExpectedExecutableName(environment);
                UnwrapSingleTopLevelDirectoryIfNeeded(extractedRootDir, expectedExecutableName);
                var exePath = LocateRequiredExecutable(extractedRootDir, expectedExecutableName);
                EnsureUnixExecutablePermission(exePath);
                if (!environment.IsCli)
                {
                    EnsureUnixExecutableIfExists(Path.Combine(extractedRootDir, "launch-assetstudio.sh"));
                }

                var relativeExe = Path.GetRelativePath(extractedRootDir, exePath);
                executableRelativePath = environment.IsWindows ? relativeExe : relativeExe.Replace('\\', '/');
                stagedPayloadRelativeOrFinal = Path.Combine(stagingVersionDir, "payload");
                targetInstallPath = environment.InstallDirectory;
            }
            else if (environment.InstallKind == AppUpdateInstallKind.MacOsAppBundle)
            {
                ExtractTarGzWithPathConfinement(downloadedFilePath, extractedRootDir, cancellationToken);
                UnwrapMacOsAppBundleIfNeeded(extractedRootDir);
                var infoPlistPath = Path.Combine(extractedRootDir, "Contents", "Info.plist");
                if (!File.Exists(infoPlistPath))
                {
                    throw new InvalidDataException("Staged macOS .app bundle archive is missing 'Contents/Info.plist'.");
                }

                var exePath = LocateRequiredExecutable(extractedRootDir, Path.Combine("Contents", "MacOS", "AssetStudio.Avalonia"));
                EnsureUnixExecutablePermission(exePath);
                EnsureUnixExecutableIfExists(Path.Combine(extractedRootDir, "Contents", "MacOS", "launch-assetstudio.sh"));
                executableRelativePath = Path.GetRelativePath(extractedRootDir, exePath).Replace('\\', '/');
                stagedPayloadRelativeOrFinal = Path.Combine(stagingVersionDir, "payload");
                targetInstallPath = environment.AppBundlePath
                    ?? throw new InvalidOperationException("macOS .app bundle path is unavailable for MacOsAppBundle update.");
            }
            else
            {
                throw new InvalidOperationException($"Unsupported self-update install kind: {environment.InstallKind}.");
            }

            // Replace any previous staging directory for this version cleanly.
            TryDeleteDirectoryQuietly(stagingVersionDir);
            Directory.CreateDirectory(stagingVersionDir);
            var finalPayloadDir = Path.Combine(stagingVersionDir, "payload");
            Directory.Move(extractedRootDir, finalPayloadDir);

            // Clean up archive & temp workspace after staging payload is in place.
            TryDeleteDirectoryQuietly(tempWorkDir);

            var manifest = new StagedUpdateManifest
            {
                SchemaVersion = CurrentManifestSchemaVersion,
                TargetVersion = release.Version.NormalizedString,
                PreviousVersion = environment.CurrentVersion.NormalizedString,
                InstallKind = environment.InstallKind,
                AssetName = selection.TargetAsset.Name,
                ExpectedSha256 = expectedSha256,
                StagedPayloadPath = stagedPayloadRelativeOrFinal,
                TargetInstallPath = targetInstallPath,
                ExecutableRelativePath = executableRelativePath,
                ReleaseUrl = release.HtmlUrl,
                ReleaseTitle = release.Name,
                ReleaseNotes = release.Body,
                StagedAtUtc = DateTimeOffset.UtcNow
            };

            WriteJsonAtomically(environment.PendingManifestPath, manifest);
            PruneStaleStagingDirectories(environment.StagingRootDirectory, keepDirectoryName: versionToken);

            progress?.Report(new AppUpdateDownloadProgress(
                selection.TargetAsset.SizeBytes,
                selection.TargetAsset.SizeBytes > 0 ? selection.TargetAsset.SizeBytes : null,
                environment.IsCli
                    ? $"Update {release.Version.PrefixedString} staged and verified."
                    : $"Update {release.Version.PrefixedString} staged and verified. Ready to restart."));

            return manifest;
        }
        catch
        {
            TryDeleteDirectoryQuietly(tempWorkDir);
            throw;
        }
    }

    public static StagedUpdateManifest? TryLoadValidStagedManifest(AppUpdateEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!File.Exists(environment.PendingManifestPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(environment.PendingManifestPath);
            var manifest = JsonSerializer.Deserialize<StagedUpdateManifest>(json, JsonOptions);
            if (manifest == null)
            {
                return null;
            }

            if (manifest.SchemaVersion > CurrentManifestSchemaVersion)
            {
                Logger.Warning($"Ignoring staged update manifest '{environment.PendingManifestPath}' with unsupported future schemaVersion {manifest.SchemaVersion} (max supported {CurrentManifestSchemaVersion}).");
                return null;
            }

            if (manifest.SchemaVersion <= 0)
            {
                manifest.SchemaVersion = CurrentManifestSchemaVersion;
            }

            if (!SemanticVersion.TryParse(manifest.TargetVersion, out var targetVer)
                || targetVer == null
                || targetVer <= environment.CurrentVersion)
            {
                return null;
            }

            if (manifest.InstallKind != environment.InstallKind)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(manifest.TargetInstallPath))
            {
                return null;
            }

            var expectedTargetPath = environment.EffectiveTargetInstallPath;
            if (!string.IsNullOrWhiteSpace(expectedTargetPath))
            {
                var pathComparison = environment.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var normalizedExpected = expectedTargetPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var normalizedManifest = manifest.TargetInstallPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(normalizedExpected, normalizedManifest, pathComparison))
                {
                    return null;
                }
            }

            if (manifest.InstallKind == AppUpdateInstallKind.LinuxAppImage)
            {
                if (!File.Exists(manifest.StagedPayloadPath))
                {
                    return null;
                }
            }
            else
            {
                if (!Directory.Exists(manifest.StagedPayloadPath))
                {
                    return null;
                }

                var expectedExe = Path.Combine(manifest.StagedPayloadPath, manifest.ExecutableRelativePath);
                if (!File.Exists(expectedExe))
                {
                    return null;
                }

                if (manifest.InstallKind == AppUpdateInstallKind.MacOsAppBundle
                    && !File.Exists(Path.Combine(manifest.StagedPayloadPath, "Contents", "Info.plist")))
                {
                    return null;
                }
            }

            return manifest;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load staged update manifest '{environment.PendingManifestPath}': {ex.Message}");
            return null;
        }
    }

    public static void ClearPendingManifest(AppUpdateEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        try
        {
            if (File.Exists(environment.PendingManifestPath))
            {
                File.Delete(environment.PendingManifestPath);
            }
        }
        catch
        {
        }
    }

    public static void ExtractZipWithPathConfinement(string zipFilePath, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var fullRoot = Path.GetFullPath(destinationDirectory);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var targetPath = ResolveConfinedArchivePath(fullRoot, rootWithSep, entry.FullName);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using var src = entry.Open();
            using var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
        }
    }

    public static void ExtractTarGzWithPathConfinement(string tarGzFilePath, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var fullRoot = Path.GetFullPath(destinationDirectory);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        using var fileStream = new FileStream(tarGzFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var tarReader = new TarReader(gzipStream);

        TarEntry? entry;
        while ((entry = tarReader.GetNextEntry(copyData: false)) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                continue;
            }

            var normalizedName = entry.Name.Replace('\\', '/');
            while (normalizedName.StartsWith("./", StringComparison.Ordinal))
            {
                normalizedName = normalizedName[2..];
            }

            if (string.IsNullOrWhiteSpace(normalizedName) || normalizedName == ".")
            {
                continue;
            }

            var targetPath = ResolveConfinedArchivePath(fullRoot, rootWithSep, normalizedName);

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    break;

                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                {
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    using (var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        entry.DataStream?.CopyTo(dst);
                    }

                    ApplyUnixFileModeIfSupported(targetPath, entry.Mode);
                    break;
                }

                case TarEntryType.SymbolicLink:
                {
                    if (string.IsNullOrWhiteSpace(entry.LinkName) || Path.IsPathRooted(entry.LinkName))
                    {
                        throw new InvalidDataException($"Refusing unsafe symbolic link target '{entry.LinkName}' in update archive.");
                    }

                    var linkParent = Path.GetDirectoryName(targetPath) ?? fullRoot;
                    var resolvedLinkTarget = Path.GetFullPath(Path.Combine(linkParent, entry.LinkName));
                    if (!resolvedLinkTarget.StartsWith(rootWithSep, comparison)
                        && !string.Equals(resolvedLinkTarget, fullRoot, comparison))
                    {
                        throw new InvalidDataException($"Refusing symbolic link escaping staging root: '{entry.Name}' -> '{entry.LinkName}'.");
                    }

                    Directory.CreateDirectory(linkParent);
                    if (File.Exists(targetPath) || new FileInfo(targetPath).LinkTarget != null)
                    {
                        File.Delete(targetPath);
                    }

                    File.CreateSymbolicLink(targetPath, entry.LinkName);
                    break;
                }

                case TarEntryType.GlobalExtendedAttributes:
                case TarEntryType.ExtendedAttributes:
                    break;

                default:
                    throw new InvalidDataException($"Refusing unsupported tar entry type '{entry.EntryType}' ('{entry.Name}') in update archive.");
            }
        }
    }

    internal static void WriteJsonAtomically<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(value, JsonOptions);
        var tempPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }

    internal static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static bool FixedTimeHexEquals(string left, string right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        var leftBytes = Encoding.ASCII.GetBytes(left.ToLowerInvariant());
        var rightBytes = Encoding.ASCII.GetBytes(right.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string ResolveConfinedArchivePath(string fullRoot, string rootWithSep, string rawEntryPath)
    {
        var normalized = rawEntryPath.Replace('\\', '/');
        if (Path.IsPathRooted(normalized) || normalized.StartsWith('/'))
        {
            throw new InvalidDataException($"Refusing rooted path entry '{rawEntryPath}' in update archive.");
        }

        foreach (var segment in normalized.Split('/'))
        {
            if (segment == "..")
            {
                throw new InvalidDataException($"Refusing path traversal entry '{rawEntryPath}' in update archive.");
            }
        }

        var combined = Path.GetFullPath(Path.Combine(fullRoot, normalized));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, comparison) && !string.Equals(combined, fullRoot, comparison))
        {
            throw new InvalidDataException($"Archive entry '{rawEntryPath}' escapes destination directory.");
        }

        return combined;
    }

    private static void UnwrapSingleTopLevelDirectoryIfNeeded(string extractedRoot, string expectedExecutableName)
    {
        if (File.Exists(Path.Combine(extractedRoot, expectedExecutableName)))
        {
            return;
        }

        var topFiles = Directory.GetFiles(extractedRoot);
        var topDirs = Directory.GetDirectories(extractedRoot);
        if (topFiles.Length == 0 && topDirs.Length == 1)
        {
            var singleDir = topDirs[0];
            if (File.Exists(Path.Combine(singleDir, expectedExecutableName)))
            {
                var tempMove = extractedRoot + $".unwrap.{Guid.NewGuid():N}";
                Directory.Move(singleDir, tempMove);
                TryDeleteDirectoryQuietly(extractedRoot);
                Directory.Move(tempMove, extractedRoot);
            }
        }
    }

    private static void UnwrapMacOsAppBundleIfNeeded(string extractedRoot)
    {
        var bundleExeRelative = Path.Combine("Contents", "MacOS", "AssetStudio.Avalonia");
        for (var depth = 0; depth < 2; depth++)
        {
            if (File.Exists(Path.Combine(extractedRoot, bundleExeRelative)))
            {
                return;
            }

            var topFiles = Directory.GetFiles(extractedRoot);
            var topDirs = Directory.GetDirectories(extractedRoot);
            if (topFiles.Length != 0 || topDirs.Length != 1)
            {
                return;
            }

            var singleDir = topDirs[0];
            var hasDirectBundle = File.Exists(Path.Combine(singleDir, bundleExeRelative));
            var nestedDirs = Directory.GetDirectories(singleDir);
            var hasNestedBundle = nestedDirs.Length == 1
                && Directory.GetFiles(singleDir).Length == 0
                && File.Exists(Path.Combine(nestedDirs[0], bundleExeRelative));
            if (!hasDirectBundle && !hasNestedBundle)
            {
                return;
            }

            var tempMove = extractedRoot + $".unwrap.{Guid.NewGuid():N}";
            Directory.Move(singleDir, tempMove);
            TryDeleteDirectoryQuietly(extractedRoot);
            Directory.Move(tempMove, extractedRoot);
        }
    }

    private static void EnsureUnixExecutableIfExists(string filePath)
    {
        if (File.Exists(filePath))
        {
            EnsureUnixExecutablePermission(filePath);
        }
    }

    private static string LocateRequiredExecutable(string extractedRoot, string expectedExecutableName)
    {
        var direct = Path.Combine(extractedRoot, expectedExecutableName);
        if (File.Exists(direct))
        {
            return direct;
        }

        throw new InvalidDataException(
            $"Staged update archive does not contain expected executable '{expectedExecutableName}'.");
    }

    private static string GetExpectedExecutableName(AppUpdateEnvironment environment)
    {
        if (environment.ProductKind == AppUpdateProductKind.Cli)
        {
            return environment.IsWindows ? "AssetStudio.CLI.exe" : "AssetStudio.CLI";
        }

        return environment.IsWindows ? "AssetStudio.Avalonia.exe" : "AssetStudio.Avalonia";
    }

    private static GitHubReleaseAsset? FindAsset(
        IReadOnlyList<GitHubReleaseAsset> assets,
        string exactName,
        Func<string, bool> fallbackPredicate)
    {
        var exact = assets.FirstOrDefault(a => string.Equals(a.Name, exactName, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        return assets.FirstOrDefault(a => fallbackPredicate(a.Name));
    }

    private static AppUpdateAssetSelection SelectCliAssetForEnvironment(
        GitHubReleaseInfo release,
        AppUpdateEnvironment environment,
        GitHubReleaseAsset? checksumsAsset)
    {
        var rid = environment.RuntimeIdentifier;
        var matchedAsset = rid != null ? SelectCliAsset(release, rid) : null;

        switch (environment.InstallKind)
        {
            case AppUpdateInstallKind.DevelopmentBuild:
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: matchedAsset,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: "Running from a local development/build directory. Self-update is disabled to protect your workspace; download a packaged CLI archive from the GitHub release page or rebuild from source.");

            case AppUpdateInstallKind.ReadOnlyInstallation:
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: matchedAsset,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: "The CLI installation directory is not writable by the current user (or is running from a read-only/translocated location). Move AssetStudio.CLI to a writable folder or download the update manually from the GitHub release page.");

            case AppUpdateInstallKind.WindowsPortableZip:
            case AppUpdateInstallKind.WindowsPortableTarGz:
            case AppUpdateInstallKind.LinuxPortableTarGz:
            case AppUpdateInstallKind.MacOsPortableTarGz:
            {
                var expectedExtension = environment.InstallKind == AppUpdateInstallKind.WindowsPortableZip
                    ? ".zip"
                    : ".tar.gz";
                var expectedName = $"AssetStudio.CLI-{rid}-{release.Version.NormalizedString}{expectedExtension}";
                var asset = matchedAsset != null && matchedAsset.Name.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase)
                    ? matchedAsset
                    : null;

                return asset != null
                    ? new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: true,
                        TargetAsset: asset,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Ready to download and stage AssetStudio.CLI {rid} update.")
                    : new AppUpdateAssetSelection(
                        environment.InstallKind,
                        CanSelfUpdateInPlace: false,
                        TargetAsset: null,
                        ChecksumsAsset: checksumsAsset,
                        GuidanceMessage: $"Release {release.TagName} does not contain the CLI package '{expectedName}'.");
            }

            default:
                return new AppUpdateAssetSelection(
                    environment.InstallKind,
                    CanSelfUpdateInPlace: false,
                    TargetAsset: matchedAsset,
                    ChecksumsAsset: checksumsAsset,
                    GuidanceMessage: $"Automatic in-place CLI update is not supported on this platform ({rid ?? "unknown"}). Download a matching AssetStudio.CLI package from the GitHub release page.");
        }
    }

    private static void EnsureUnixExecutablePermission(string filePath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var mode = File.GetUnixFileMode(filePath);
            mode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(filePath, mode);
        }
        catch
        {
        }
    }

    private static void ApplyUnixFileModeIfSupported(string filePath, UnixFileMode mode)
    {
        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) || mode == UnixFileMode.None)
        {
            return;
        }

        try
        {
            var sanitized = mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
            sanitized |= UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(filePath, sanitized);
        }
        catch
        {
        }
    }

    private static string SanitizePathToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        return sb.Length == 0 ? "update" : sb.ToString();
    }

    private static void PruneStaleStagingDirectories(string stagingRoot, string keepDirectoryName)
    {
        try
        {
            if (!Directory.Exists(stagingRoot))
            {
                return;
            }

            foreach (var dir in Directory.GetDirectories(stagingRoot))
            {
                var name = Path.GetFileName(dir);
                if (!string.Equals(name, keepDirectoryName, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectoryQuietly(dir);
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectoryQuietly(string path)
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
}

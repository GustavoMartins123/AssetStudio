#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Updates;

[assembly: InternalsVisibleTo("AssetStudio.Tests")]

namespace AssetStudio.CLI;

internal sealed class CliUpdateDependencies
{
    public Func<SemanticVersion>? ResolveCurrentVersion { get; init; }
    public Func<SemanticVersion, AppUpdateEnvironment>? DetectEnvironment { get; init; }
    public Func<string, string, string, IGitHubReleaseClient>? CreateReleaseClient { get; init; }
    public IAtomicUpdateProcessLauncher? ProcessLauncher { get; init; }
}

public static class CliUpdateCommand
{
    public const string Usage =
        "update [--check | --apply] [--status] [--yes] [--prerelease] [--version <tag>] [--repo <owner/name>] [--format text|json|ndjson] [--json] [--ndjson]";

    private enum UpdateOutputFormat
    {
        Text,
        Json,
        Ndjson
    }

    private sealed record UpdateProgressEvent(
        string Stage,
        long BytesReceived,
        long? TotalBytes,
        double? PercentComplete);

    private sealed record UpdateOutput(
        int SchemaVersion,
        string Status,
        string CurrentVersion,
        string? LatestVersion,
        string? RuntimeIdentifier,
        string? AssetName,
        string? ReleaseUrl,
        string InstallKind,
        bool CanSelfUpdate,
        bool CheckOnly,
        bool IncludePrereleases,
        bool UpdateScheduled,
        string? StagedVersion,
        string? LastApplyStatus,
        string? ReconciliationNotice,
        string Message);

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        exitCode = CliRunner.ExitSuccess;
        if (!string.Equals(command, "update", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        exitCode = Run(subArgs, stdout, stderr, cancellationToken, dependencies: null);
        return true;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        if (!string.Equals(command, "update", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        PrintHelp(stdout);
        return true;
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI update - Check and install AssetStudio.CLI releases");
        writer.WriteLine("Usage:");
        writer.WriteLine($"  AssetStudio.CLI {Usage}");
        writer.WriteLine("Options:");
        writer.WriteLine("  --check                    Check GitHub Releases without downloading or installing.");
        writer.WriteLine("  --apply, --yes, -y         Download, verify, and schedule applying the update (default).");
        writer.WriteLine("  --status                   Show local install kind and pending/last update state offline.");
        writer.WriteLine("  --prerelease               Include prerelease tags when resolving the latest release.");
        writer.WriteLine("  --version <tag>            Target a specific release version or tag (alias: --tag).");
        writer.WriteLine("  --repo <owner/name>        Override the GitHub repository (default: GustavoMartins123/AssetStudio).");
        writer.WriteLine("  --format text|json|ndjson  Select output format (default: text).");
        writer.WriteLine("  --json                     Write one machine-readable JSON result to stdout.");
        writer.WriteLine("  --ndjson                   Stream NDJSON progress and summary records to stdout.");
        writer.WriteLine("  -h, --help                 Show this help.");
        writer.WriteLine("Security & safety:");
        writer.WriteLine("  Downloads are verified against SHA256SUMS.txt, extracted with path confinement,");
        writer.WriteLine("  and swapped atomically with rollback after AssetStudio.CLI exits.");
        writer.WriteLine("Exit codes: 0=completed, 1=error/unsupported/not-found, 2=invalid arguments, 130=cancelled.");
    }

    internal static int Run(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        CliUpdateDependencies? dependencies = null)
    {
        bool checkOnly = false;
        bool explicitApply = false;
        bool statusOnly = false;
        bool includePrereleases = false;
        string? requestedVersion = null;
        string repoOwner = AppUpdateEnvironmentDetector.DefaultRepositoryOwner;
        string repoName = AppUpdateEnvironmentDetector.DefaultRepositoryName;
        bool hasCustomRepo = false;
        var outputFormat = UpdateOutputFormat.Text;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (IsHelpToken(arg))
            {
                PrintHelp(stdout);
                return CliRunner.ExitSuccess;
            }
            else if (string.Equals(arg, "--check", StringComparison.Ordinal))
            {
                checkOnly = true;
            }
            else if (string.Equals(arg, "--apply", StringComparison.Ordinal)
                || string.Equals(arg, "--yes", StringComparison.Ordinal)
                || string.Equals(arg, "-y", StringComparison.Ordinal))
            {
                explicitApply = true;
            }
            else if (string.Equals(arg, "--status", StringComparison.Ordinal))
            {
                statusOnly = true;
            }
            else if (string.Equals(arg, "--prerelease", StringComparison.Ordinal)
                || string.Equals(arg, "--pre-release", StringComparison.Ordinal))
            {
                includePrereleases = true;
            }
            else if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                outputFormat = UpdateOutputFormat.Json;
            }
            else if (string.Equals(arg, "--ndjson", StringComparison.Ordinal))
            {
                outputFormat = UpdateOutputFormat.Ndjson;
            }
            else if (TryReadOption(args, ref i, "--format", stderr, out var formatValue, out var matchedFormat))
            {
                if (!matchedFormat)
                {
                    return CliRunner.ExitInvalidArguments;
                }

                if (!TryParseOutputFormat(formatValue!, out outputFormat))
                {
                    return CliRunner.InvalidArg(stderr, "unsupported update format. Supported: text, json, ndjson.");
                }
            }
            else if (TryReadOption(args, ref i, "--version", stderr, out var verValue, out var matchedVer)
                || TryReadOption(args, ref i, "--tag", stderr, out verValue, out matchedVer))
            {
                if (!matchedVer)
                {
                    return CliRunner.ExitInvalidArguments;
                }

                requestedVersion = verValue!.Trim();
                if (!IsSafeVersionToken(requestedVersion))
                {
                    return CliRunner.InvalidArg(stderr, $"invalid release version or tag '{requestedVersion}'.");
                }
            }
            else if (TryReadOption(args, ref i, "--repo", stderr, out var repoValue, out var matchedRepo))
            {
                if (!matchedRepo)
                {
                    return CliRunner.ExitInvalidArguments;
                }

                if (!TryParseRepository(repoValue!, out repoOwner, out repoName))
                {
                    return CliRunner.InvalidArg(stderr, $"invalid repository '{repoValue}'. Expected '<owner>/<name>'.");
                }

                hasCustomRepo = true;
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for 'update'.");
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'update'.");
            }
        }

        if (checkOnly && explicitApply)
        {
            return CliRunner.InvalidArg(stderr, "--check cannot be combined with --apply or --yes.");
        }

        if (statusOnly && (checkOnly || explicitApply || includePrereleases || requestedVersion != null || hasCustomRepo))
        {
            return CliRunner.InvalidArg(stderr, "--status runs offline and cannot be combined with --check, --apply, --prerelease, --version, or --repo.");
        }

        var ndjsonWriter = outputFormat == UpdateOutputFormat.Ndjson
            ? new CliNdjsonWriter(stdout, leaveOpen: true)
            : null;

        SemanticVersion? resolvedCurrentVersion = null;
        AppUpdateEnvironment? resolvedEnvironment = null;
        string? reconciliationNotice = null;
        string? lastApplyStatus = null;

        try
        {
            return RunAsync(
                checkOnly,
                statusOnly,
                includePrereleases,
                requestedVersion,
                repoOwner,
                repoName,
                outputFormat,
                ndjsonWriter,
                stdout,
                stderr,
                dependencies,
                version => resolvedCurrentVersion = version,
                env => resolvedEnvironment = env,
                notice => reconciliationNotice = notice,
                applyStatus => lastApplyStatus = applyStatus,
                cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            var cancelled = new UpdateOutput(
                SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                Status: "cancelled",
                CurrentVersion: resolvedCurrentVersion?.PrefixedString ?? "unknown",
                LatestVersion: null,
                RuntimeIdentifier: resolvedEnvironment?.RuntimeIdentifier,
                AssetName: null,
                ReleaseUrl: null,
                InstallKind: resolvedEnvironment?.InstallKindDisplayName ?? "unknown",
                CanSelfUpdate: resolvedEnvironment?.SupportsAtomicSelfUpdate ?? false,
                CheckOnly: checkOnly,
                IncludePrereleases: includePrereleases,
                UpdateScheduled: false,
                StagedVersion: null,
                LastApplyStatus: lastApplyStatus,
                ReconciliationNotice: reconciliationNotice,
                Message: "Update cancelled.");
            WriteResult(cancelled, CliRunner.ExitCancelled, outputFormat, ndjsonWriter, stdout, stderr);
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            var result = new UpdateOutput(
                SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                Status: "error",
                CurrentVersion: resolvedCurrentVersion?.PrefixedString ?? "unknown",
                LatestVersion: null,
                RuntimeIdentifier: resolvedEnvironment?.RuntimeIdentifier,
                AssetName: null,
                ReleaseUrl: null,
                InstallKind: resolvedEnvironment?.InstallKindDisplayName ?? "unknown",
                CanSelfUpdate: resolvedEnvironment?.SupportsAtomicSelfUpdate ?? false,
                CheckOnly: checkOnly,
                IncludePrereleases: includePrereleases,
                UpdateScheduled: false,
                StagedVersion: null,
                LastApplyStatus: lastApplyStatus,
                ReconciliationNotice: reconciliationNotice,
                Message: ex.Message);
            WriteResult(result, CliRunner.ExitRuntimeError, outputFormat, ndjsonWriter, stdout, stderr);
            return CliRunner.ExitRuntimeError;
        }
        finally
        {
            ndjsonWriter?.Dispose();
        }
    }

    private static async Task<int> RunAsync(
        bool checkOnly,
        bool statusOnly,
        bool includePrereleases,
        string? requestedVersion,
        string repoOwner,
        string repoName,
        UpdateOutputFormat outputFormat,
        CliNdjsonWriter? ndjsonWriter,
        TextWriter stdout,
        TextWriter stderr,
        CliUpdateDependencies? dependencies,
        Action<SemanticVersion> onVersionResolved,
        Action<AppUpdateEnvironment> onEnvironmentResolved,
        Action<string?> onReconciliationNotice,
        Action<string?> onLastApplyStatus,
        CancellationToken cancellationToken)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
        SemanticVersion currentVersion;
        if (dependencies?.ResolveCurrentVersion != null)
        {
            currentVersion = dependencies.ResolveCurrentVersion();
        }
        else if (SemanticVersion.TryParse(identity.Version, out var parsedCurrent) && parsedCurrent != null)
        {
            currentVersion = parsedCurrent;
        }
        else
        {
            throw new InvalidOperationException($"The current CLI version '{identity.Version}' is not a valid semantic version.");
        }

        onVersionResolved(currentVersion);

        var environment = dependencies?.DetectEnvironment != null
            ? dependencies.DetectEnvironment(currentVersion)
            : AppUpdateEnvironmentDetector.DetectCurrent(currentVersion.NormalizedString, AppUpdateProductKind.Cli);
        onEnvironmentResolved(environment);

        cancellationToken.ThrowIfCancellationRequested();

        if (statusOnly)
        {
            var stagedOffline = AppUpdatePackageManager.TryLoadValidStagedManifest(environment);
            var applyState = AtomicUpdateApplier.TryReadApplyState(environment);
            onLastApplyStatus(applyState?.Status);

            var stagedVersionPrefixed = FormatPrefixedVersion(stagedOffline?.TargetVersion);
            var statusMessage = BuildStatusMessage(currentVersion, environment, stagedVersionPrefixed, applyState);
            var statusOutput = new UpdateOutput(
                SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                Status: "status",
                CurrentVersion: currentVersion.PrefixedString,
                LatestVersion: stagedVersionPrefixed,
                RuntimeIdentifier: environment.RuntimeIdentifier,
                AssetName: stagedOffline?.AssetName,
                ReleaseUrl: stagedOffline?.ReleaseUrl,
                InstallKind: environment.InstallKindDisplayName,
                CanSelfUpdate: environment.SupportsAtomicSelfUpdate,
                CheckOnly: true,
                IncludePrereleases: false,
                UpdateScheduled: false,
                StagedVersion: stagedVersionPrefixed,
                LastApplyStatus: applyState?.Status,
                ReconciliationNotice: null,
                Message: statusMessage);
            WriteResult(statusOutput, CliRunner.ExitSuccess, outputFormat, ndjsonWriter, stdout, stderr);
            return CliRunner.ExitSuccess;
        }

        AppUpdateStartupReconciliation? reconciliation = null;
        StagedUpdateManifest? pending;
        string? lastApplyStatus;
        if (checkOnly)
        {
            pending = AppUpdatePackageManager.TryLoadValidStagedManifest(environment);
            lastApplyStatus = AtomicUpdateApplier.TryReadApplyState(environment)?.Status;
        }
        else
        {
            reconciliation = AtomicUpdateApplier.ReconcileStartupState(environment);
            pending = reconciliation.PendingStagedUpdate;
            lastApplyStatus = AtomicUpdateApplier.TryReadApplyState(environment)?.Status;
            onReconciliationNotice(reconciliation.NoticeMessage);
        }

        onLastApplyStatus(lastApplyStatus);
        var pendingVersionPrefixed = FormatPrefixedVersion(pending?.TargetVersion);

        var client = dependencies?.CreateReleaseClient != null
            ? dependencies.CreateReleaseClient(identity.DisplayVersion, repoOwner, repoName)
            : new GitHubReleaseClient(identity.DisplayVersion, repoOwner, repoName);

        try
        {
            GitHubReleaseInfo? targetRelease;
            if (!string.IsNullOrWhiteSpace(requestedVersion))
            {
                targetRelease = await client.GetReleaseByTagAsync(requestedVersion, cancellationToken).ConfigureAwait(false);
                if (targetRelease == null)
                {
                    var notFound = new UpdateOutput(
                        SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                        Status: "notFound",
                        CurrentVersion: currentVersion.PrefixedString,
                        LatestVersion: null,
                        RuntimeIdentifier: environment.RuntimeIdentifier,
                        AssetName: null,
                        ReleaseUrl: null,
                        InstallKind: environment.InstallKindDisplayName,
                        CanSelfUpdate: environment.SupportsAtomicSelfUpdate,
                        CheckOnly: checkOnly,
                        IncludePrereleases: includePrereleases,
                        UpdateScheduled: false,
                        StagedVersion: pendingVersionPrefixed,
                        LastApplyStatus: lastApplyStatus,
                        ReconciliationNotice: reconciliation?.NoticeMessage,
                        Message: $"Release '{requestedVersion}' was not found in {repoOwner}/{repoName}.");
                    WriteResult(notFound, CliRunner.ExitRuntimeError, outputFormat, ndjsonWriter, stdout, stderr);
                    return CliRunner.ExitRuntimeError;
                }
            }
            else
            {
                targetRelease = await client.GetLatestReleaseAsync(includePrereleases, cancellationToken).ConfigureAwait(false);
                if (targetRelease == null)
                {
                    var noRelease = new UpdateOutput(
                        SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                        Status: "upToDate",
                        CurrentVersion: currentVersion.PrefixedString,
                        LatestVersion: null,
                        RuntimeIdentifier: environment.RuntimeIdentifier,
                        AssetName: null,
                        ReleaseUrl: null,
                        InstallKind: environment.InstallKindDisplayName,
                        CanSelfUpdate: environment.SupportsAtomicSelfUpdate,
                        CheckOnly: checkOnly,
                        IncludePrereleases: includePrereleases,
                        UpdateScheduled: false,
                        StagedVersion: pendingVersionPrefixed,
                        LastApplyStatus: lastApplyStatus,
                        ReconciliationNotice: reconciliation?.NoticeMessage,
                        Message: includePrereleases
                            ? "No published release was found."
                            : "No published stable release was found.");
                    WriteResult(noRelease, CliRunner.ExitSuccess, outputFormat, ndjsonWriter, stdout, stderr);
                    return CliRunner.ExitSuccess;
                }
            }

            if (targetRelease.Version == currentVersion)
            {
                var upToDate = BuildUpToDateOutput(
                    currentVersion,
                    targetRelease,
                    environment,
                    checkOnly,
                    includePrereleases,
                    pendingVersionPrefixed,
                    lastApplyStatus,
                    reconciliation?.NoticeMessage);
                WriteResult(upToDate, CliRunner.ExitSuccess, outputFormat, ndjsonWriter, stdout, stderr);
                return CliRunner.ExitSuccess;
            }

            if (targetRelease.Version < currentVersion)
            {
                if (!string.IsNullOrWhiteSpace(requestedVersion))
                {
                    var downgradeBlocked = new UpdateOutput(
                        SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                        Status: "unsupported",
                        CurrentVersion: currentVersion.PrefixedString,
                        LatestVersion: targetRelease.Version.PrefixedString,
                        RuntimeIdentifier: environment.RuntimeIdentifier,
                        AssetName: null,
                        ReleaseUrl: targetRelease.HtmlUrl,
                        InstallKind: environment.InstallKindDisplayName,
                        CanSelfUpdate: false,
                        CheckOnly: checkOnly,
                        IncludePrereleases: includePrereleases,
                        UpdateScheduled: false,
                        StagedVersion: pendingVersionPrefixed,
                        LastApplyStatus: lastApplyStatus,
                        ReconciliationNotice: reconciliation?.NoticeMessage,
                        Message: $"Target release {targetRelease.Version.PrefixedString} is older than current version {currentVersion.PrefixedString}; in-place downgrade is not supported.");
                    WriteResult(downgradeBlocked, CliRunner.ExitRuntimeError, outputFormat, ndjsonWriter, stdout, stderr);
                    return CliRunner.ExitRuntimeError;
                }

                var ahead = BuildUpToDateOutput(
                    currentVersion,
                    targetRelease,
                    environment,
                    checkOnly,
                    includePrereleases,
                    pendingVersionPrefixed,
                    lastApplyStatus,
                    reconciliation?.NoticeMessage);
                WriteResult(ahead, CliRunner.ExitSuccess, outputFormat, ndjsonWriter, stdout, stderr);
                return CliRunner.ExitSuccess;
            }

            var selection = AppUpdatePackageManager.SelectAssetForEnvironment(targetRelease, environment);

            if (checkOnly)
            {
                var availableMessage = selection.CanSelfUpdateInPlace && selection.TargetAsset != null
                    ? $"AssetStudio.CLI {targetRelease.Version.PrefixedString} is available ({selection.TargetAsset.Name})."
                    : $"AssetStudio.CLI {targetRelease.Version.PrefixedString} is available. {selection.GuidanceMessage}";
                var available = new UpdateOutput(
                    SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                    Status: "updateAvailable",
                    CurrentVersion: currentVersion.PrefixedString,
                    LatestVersion: targetRelease.Version.PrefixedString,
                    RuntimeIdentifier: environment.RuntimeIdentifier,
                    AssetName: selection.TargetAsset?.Name,
                    ReleaseUrl: targetRelease.HtmlUrl,
                    InstallKind: environment.InstallKindDisplayName,
                    CanSelfUpdate: selection.CanSelfUpdateInPlace,
                    CheckOnly: true,
                    IncludePrereleases: includePrereleases,
                    UpdateScheduled: false,
                    StagedVersion: pendingVersionPrefixed,
                    LastApplyStatus: lastApplyStatus,
                    ReconciliationNotice: reconciliation?.NoticeMessage,
                    Message: availableMessage);
                WriteResult(available, CliRunner.ExitSuccess, outputFormat, ndjsonWriter, stdout, stderr);
                return CliRunner.ExitSuccess;
            }

            if (!selection.CanSelfUpdateInPlace || selection.TargetAsset == null)
            {
                var unsupported = new UpdateOutput(
                    SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                    Status: "unsupported",
                    CurrentVersion: currentVersion.PrefixedString,
                    LatestVersion: targetRelease.Version.PrefixedString,
                    RuntimeIdentifier: environment.RuntimeIdentifier,
                    AssetName: selection.TargetAsset?.Name,
                    ReleaseUrl: targetRelease.HtmlUrl,
                    InstallKind: environment.InstallKindDisplayName,
                    CanSelfUpdate: false,
                    CheckOnly: false,
                    IncludePrereleases: includePrereleases,
                    UpdateScheduled: false,
                    StagedVersion: pendingVersionPrefixed,
                    LastApplyStatus: lastApplyStatus,
                    ReconciliationNotice: reconciliation?.NoticeMessage,
                    Message: selection.GuidanceMessage);
                WriteResult(unsupported, CliRunner.ExitRuntimeError, outputFormat, ndjsonWriter, stdout, stderr);
                return CliRunner.ExitRuntimeError;
            }

            StagedUpdateManifest manifest;
            bool reusedStaged = false;
            if (pending != null
                && SemanticVersion.TryParse(pending.TargetVersion, out var pendingVersion)
                && pendingVersion != null
                && pendingVersion == targetRelease.Version
                && string.Equals(pending.AssetName, selection.TargetAsset.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pending.ReleaseUrl ?? string.Empty, targetRelease.HtmlUrl ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                manifest = pending;
                reusedStaged = true;
            }
            else
            {
                var progress = CreateProgressReporter(outputFormat, ndjsonWriter, stderr);
                manifest = await AppUpdatePackageManager.DownloadAndStageUpdateAsync(
                    client,
                    targetRelease,
                    environment,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            }

            AtomicUpdateApplier.LaunchAtomicApply(
                manifest,
                environment,
                launcher: dependencies?.ProcessLauncher,
                relaunchAfterApply: false);

            var targetPrefixed = FormatPrefixedVersion(manifest.TargetVersion) ?? targetRelease.Version.PrefixedString;
            var scheduledMessage = reusedStaged
                ? $"AssetStudio.CLI {targetPrefixed} was already verified and will be installed after this process exits."
                : $"AssetStudio.CLI {targetPrefixed} was verified and will be installed after this process exits.";
            var scheduled = new UpdateOutput(
                SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
                Status: "updateScheduled",
                CurrentVersion: currentVersion.PrefixedString,
                LatestVersion: targetPrefixed,
                RuntimeIdentifier: environment.RuntimeIdentifier,
                AssetName: manifest.AssetName,
                ReleaseUrl: string.IsNullOrWhiteSpace(manifest.ReleaseUrl) ? targetRelease.HtmlUrl : manifest.ReleaseUrl,
                InstallKind: environment.InstallKindDisplayName,
                CanSelfUpdate: true,
                CheckOnly: false,
                IncludePrereleases: includePrereleases,
                UpdateScheduled: true,
                StagedVersion: targetPrefixed,
                LastApplyStatus: lastApplyStatus,
                ReconciliationNotice: reconciliation?.NoticeMessage,
                Message: scheduledMessage);
            WriteResult(scheduled, CliRunner.ExitSuccess, outputFormat, ndjsonWriter, stdout, stderr);
            return CliRunner.ExitSuccess;
        }
        finally
        {
            if (client is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private static IProgress<AppUpdateDownloadProgress>? CreateProgressReporter(
        UpdateOutputFormat outputFormat,
        CliNdjsonWriter? ndjsonWriter,
        TextWriter stderr)
    {
        if (outputFormat == UpdateOutputFormat.Json)
        {
            return null;
        }

        string? lastStage = null;
        int lastPercentBucket = -1;

        return new SyncProgress<AppUpdateDownloadProgress>(value =>
        {
            var stageChanged = !string.Equals(lastStage, value.StageDescription, StringComparison.Ordinal);
            int percentBucket = value.PercentComplete.HasValue
                ? (int)(Math.Floor(value.PercentComplete.Value / 10.0) * 10)
                : -1;

            if (!stageChanged && (percentBucket < 0 || percentBucket == lastPercentBucket))
            {
                return;
            }

            lastStage = value.StageDescription;
            lastPercentBucket = percentBucket;

            if (outputFormat == UpdateOutputFormat.Ndjson && ndjsonWriter != null)
            {
                ndjsonWriter.WriteRecord("progress", new UpdateProgressEvent(
                    Stage: value.StageDescription,
                    BytesReceived: value.BytesReceived,
                    TotalBytes: value.TotalBytes,
                    PercentComplete: value.PercentComplete.HasValue
                        ? Math.Round(value.PercentComplete.Value, 1)
                        : null));
            }
            else if (outputFormat == UpdateOutputFormat.Text)
            {
                if (value.PercentComplete.HasValue && value.BytesReceived > 0 && value.TotalBytes.HasValue && value.BytesReceived < value.TotalBytes.Value)
                {
                    stderr.WriteLine($"Update: {value.StageDescription} ({value.PercentComplete.Value:F0}%)");
                }
                else
                {
                    stderr.WriteLine($"Update: {value.StageDescription}");
                }
            }
        });
    }

    private static string BuildStatusMessage(
        SemanticVersion currentVersion,
        AppUpdateEnvironment environment,
        string? stagedVersionPrefixed,
        AppUpdateApplyState? applyState)
    {
        var ridPart = string.IsNullOrWhiteSpace(environment.RuntimeIdentifier)
            ? "unknown runtime"
            : environment.RuntimeIdentifier;
        var baseText = $"AssetStudio.CLI {currentVersion.PrefixedString} ({environment.InstallKindDisplayName}, {ridPart}; self-update {(environment.SupportsAtomicSelfUpdate ? "enabled" : "disabled")}).";
        if (!string.IsNullOrWhiteSpace(stagedVersionPrefixed))
        {
            return $"{baseText} Pending verified update: {stagedVersionPrefixed}.";
        }

        if (applyState != null && !string.IsNullOrWhiteSpace(applyState.Status))
        {
            return $"{baseText} Last update status: {applyState.Status}.";
        }

        return baseText;
    }

    private static UpdateOutput BuildUpToDateOutput(
        SemanticVersion currentVersion,
        GitHubReleaseInfo latest,
        AppUpdateEnvironment environment,
        bool checkOnly,
        bool includePrereleases,
        string? stagedVersionPrefixed,
        string? lastApplyStatus,
        string? reconciliationNotice)
    {
        return new UpdateOutput(
            SchemaVersion: CliStructuredJson.CurrentSchemaVersion,
            Status: "upToDate",
            CurrentVersion: currentVersion.PrefixedString,
            LatestVersion: latest.Version.PrefixedString,
            RuntimeIdentifier: environment.RuntimeIdentifier,
            AssetName: null,
            ReleaseUrl: latest.HtmlUrl,
            InstallKind: environment.InstallKindDisplayName,
            CanSelfUpdate: environment.SupportsAtomicSelfUpdate,
            CheckOnly: checkOnly,
            IncludePrereleases: includePrereleases,
            UpdateScheduled: false,
            StagedVersion: stagedVersionPrefixed,
            LastApplyStatus: lastApplyStatus,
            ReconciliationNotice: reconciliationNotice,
            Message: $"AssetStudio.CLI is up to date at {currentVersion.PrefixedString}.");
    }

    private static void WriteResult(
        UpdateOutput result,
        int exitCode,
        UpdateOutputFormat outputFormat,
        CliNdjsonWriter? ndjsonWriter,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (outputFormat == UpdateOutputFormat.Json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(result, CliRunner.JsonIndentedOptions));
            if (exitCode != CliRunner.ExitSuccess)
            {
                stderr.WriteLine($"Error: {result.Message}");
            }
            return;
        }

        if (outputFormat == UpdateOutputFormat.Ndjson && ndjsonWriter != null)
        {
            ndjsonWriter.WriteSummary(
                result,
                command: "update",
                status: result.Status,
                exitCode: exitCode);
            if (exitCode != CliRunner.ExitSuccess)
            {
                stderr.WriteLine($"Error: {result.Message}");
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(result.ReconciliationNotice))
        {
            stderr.WriteLine($"Note: {result.ReconciliationNotice}");
        }

        if (exitCode == CliRunner.ExitSuccess)
        {
            stdout.WriteLine(result.Message);
            if (result.Status == "updateAvailable" && !string.IsNullOrWhiteSpace(result.ReleaseUrl))
            {
                stdout.WriteLine($"Release page: {result.ReleaseUrl}");
            }
        }
        else if (result.Status == "cancelled")
        {
            stderr.WriteLine(result.Message);
        }
        else
        {
            stderr.WriteLine($"Error: {result.Message}");
            if (!string.IsNullOrWhiteSpace(result.ReleaseUrl))
            {
                stderr.WriteLine($"Release page: {result.ReleaseUrl}");
            }
        }
    }

    private static bool TryReadOption(
        string[] args,
        ref int index,
        string optionName,
        TextWriter stderr,
        out string? value,
        out bool valid)
    {
        var arg = args[index];
        if (string.Equals(arg, optionName, StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, optionName, stderr, out value))
            {
                valid = false;
                return true;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                CliRunner.InvalidArg(stderr, $"missing value for {optionName}.");
                valid = false;
                return true;
            }

            valid = true;
            return true;
        }

        var prefix = optionName + "=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = arg[prefix.Length..];
            if (string.IsNullOrWhiteSpace(value))
            {
                CliRunner.InvalidArg(stderr, $"missing value for {optionName}.");
                valid = false;
                return true;
            }

            valid = true;
            return true;
        }

        value = null;
        valid = false;
        return false;
    }

    private static bool TryParseOutputFormat(string raw, out UpdateOutputFormat format)
    {
        if (string.Equals(raw, "text", StringComparison.OrdinalIgnoreCase))
        {
            format = UpdateOutputFormat.Text;
            return true;
        }

        if (string.Equals(raw, "json", StringComparison.OrdinalIgnoreCase))
        {
            format = UpdateOutputFormat.Json;
            return true;
        }

        if (string.Equals(raw, "ndjson", StringComparison.OrdinalIgnoreCase))
        {
            format = UpdateOutputFormat.Ndjson;
            return true;
        }

        format = UpdateOutputFormat.Text;
        return false;
    }

    private static bool TryParseRepository(string raw, out string owner, out string name)
    {
        owner = string.Empty;
        name = string.Empty;
        var trimmed = raw.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash <= 0 || slash != trimmed.LastIndexOf('/') || slash == trimmed.Length - 1)
        {
            return false;
        }

        var candidateOwner = trimmed[..slash];
        var candidateName = trimmed[(slash + 1)..];
        if (!IsSafeRepoSegment(candidateOwner) || !IsSafeRepoSegment(candidateName))
        {
            return false;
        }

        owner = candidateOwner;
        name = candidateName;
        return true;
    }

    private static bool IsSafeRepoSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            var ok = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || c is '.' or '-' or '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeVersionToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < token.Length; i++)
        {
            var c = token[i];
            var ok = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || c is '.' or '-' or '_' or '+';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static string? FormatPrefixedVersion(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText))
        {
            return null;
        }

        return SemanticVersion.TryParse(versionText, out var parsed) && parsed != null
            ? parsed.PrefixedString
            : (versionText.StartsWith('v') || versionText.StartsWith('V') ? versionText : "v" + versionText);
    }

    private static bool IsHelpToken(string arg)
    {
        return string.Equals(arg, "--help", StringComparison.Ordinal)
            || string.Equals(arg, "-h", StringComparison.Ordinal)
            || string.Equals(arg, "-?", StringComparison.Ordinal);
    }

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;

        public SyncProgress(Action<T> onReport)
        {
            _onReport = onReport;
        }

        public void Report(T value) => _onReport(value);
    }
}

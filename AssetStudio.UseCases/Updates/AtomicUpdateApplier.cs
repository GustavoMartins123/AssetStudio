#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AssetStudio.Updates;

public interface IAtomicUpdateProcessLauncher
{
    void LaunchDetached(ProcessStartInfo startInfo);
}

public sealed class DefaultAtomicUpdateProcessLauncher : IAtomicUpdateProcessLauncher
{
    public static DefaultAtomicUpdateProcessLauncher Shared { get; } = new();

    public void LaunchDetached(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        using var process = Process.Start(startInfo);
        if (process == null)
        {
            throw new InvalidOperationException($"Failed to launch update applier process '{startInfo.FileName}'.");
        }
    }
}

public sealed record AtomicUpdateLaunchPlan(
    string ScriptPath,
    string BackupPath,
    ProcessStartInfo StartInfo);

/// <summary>
/// Generates and launches detached, out-of-process swap scripts for restart-time updates,
/// guaranteeing that a running AssetStudio instance is never overwritten in place and that any
/// replacement failure rolls back cleanly to the previous installation.
/// </summary>
public static class AtomicUpdateApplier
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AtomicUpdateLaunchPlan PrepareApplyScript(
        StagedUpdateManifest manifest,
        AppUpdateEnvironment environment,
        bool relaunchAfterApply = true,
        int waitTimeoutSeconds = 30)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(environment);

        if (!environment.SupportsAtomicSelfUpdate)
        {
            throw new InvalidOperationException($"Install kind '{environment.InstallKind}' does not support self-update.");
        }

        Directory.CreateDirectory(environment.ApplyScriptsDirectory);
        Directory.CreateDirectory(environment.BackupsRootDirectory);

        var timestamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
        var safeVersion = SanitizeToken(manifest.TargetVersion);

        if (manifest.InstallKind is AppUpdateInstallKind.WindowsPortableZip
            or AppUpdateInstallKind.WindowsPortableTarGz)
        {
            var targetParent = Path.GetDirectoryName(manifest.TargetInstallPath)
                ?? throw new InvalidOperationException("Cannot determine parent directory for Windows installation.");
            var backupDir = Path.Combine(targetParent, $".AssetStudio.backup.{SanitizeToken(manifest.PreviousVersion)}.{timestamp}");
            var scriptPath = Path.Combine(environment.ApplyScriptsDirectory, $"apply-update-{safeVersion}-{timestamp}.ps1");

            var script = BuildWindowsPowerShellScript(
                waitPid: environment.CurrentProcessId,
                waitTimeoutSeconds: Math.Max(5, waitTimeoutSeconds),
                stagedPayloadDir: manifest.StagedPayloadPath,
                targetInstallDir: manifest.TargetInstallPath,
                backupDir: backupDir,
                executableRelativePath: manifest.ExecutableRelativePath,
                fromVersion: manifest.PreviousVersion,
                toVersion: manifest.TargetVersion,
                stateJsonPath: environment.ApplyStatePath,
                pendingManifestPath: environment.PendingManifestPath,
                installKind: manifest.InstallKind.ToString(),
                relaunchAfterApply: relaunchAfterApply);

            File.WriteAllText(scriptPath, script, Utf8NoBom);

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = environment.ApplyScriptsDirectory
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-WindowStyle");
            startInfo.ArgumentList.Add("Hidden");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(scriptPath);

            return new AtomicUpdateLaunchPlan(scriptPath, backupDir, startInfo);
        }

        if (manifest.InstallKind == AppUpdateInstallKind.LinuxAppImage)
        {
            var backupFile = Path.Combine(
                environment.BackupsRootDirectory,
                $"{Path.GetFileName(manifest.TargetInstallPath)}.{SanitizeToken(manifest.PreviousVersion)}.{timestamp}.bak");
            var scriptPath = Path.Combine(environment.ApplyScriptsDirectory, $"apply-update-{safeVersion}-{timestamp}.sh");

            var script = BuildLinuxAppImageShellScript(
                waitPid: environment.CurrentProcessId,
                waitTimeoutSeconds: Math.Max(5, waitTimeoutSeconds),
                stagedAppImagePath: manifest.StagedPayloadPath,
                targetAppImagePath: manifest.TargetInstallPath,
                backupFilePath: backupFile,
                fromVersion: manifest.PreviousVersion,
                toVersion: manifest.TargetVersion,
                stateJsonPath: environment.ApplyStatePath,
                pendingManifestPath: environment.PendingManifestPath,
                installKind: manifest.InstallKind.ToString(),
                relaunchAfterApply: relaunchAfterApply);

            File.WriteAllText(scriptPath, script, Utf8NoBom);
            SetExecutableBit(scriptPath);

            var startInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = environment.ApplyScriptsDirectory
            };
            startInfo.ArgumentList.Add(scriptPath);

            return new AtomicUpdateLaunchPlan(scriptPath, backupFile, startInfo);
        }

        if (manifest.InstallKind is AppUpdateInstallKind.LinuxPortableTarGz
            or AppUpdateInstallKind.MacOsPortableTarGz
            or AppUpdateInstallKind.MacOsAppBundle)
        {
            var isMacOsAppBundle = manifest.InstallKind == AppUpdateInstallKind.MacOsAppBundle;
            var isMacOsPortable = manifest.InstallKind == AppUpdateInstallKind.MacOsPortableTarGz;
            var targetParent = Path.GetDirectoryName(manifest.TargetInstallPath)
                ?? throw new InvalidOperationException($"Cannot determine parent directory for {manifest.InstallKind} installation.");
            var backupPrefix = isMacOsAppBundle ? ".AssetStudio.app.backup." : ".AssetStudio.backup.";
            var backupDir = Path.Combine(targetParent, $"{backupPrefix}{SanitizeToken(manifest.PreviousVersion)}.{timestamp}");
            var scriptPath = Path.Combine(environment.ApplyScriptsDirectory, $"apply-update-{safeVersion}-{timestamp}.sh");

            var script = BuildPosixDirectorySwapShellScript(
                installKindName: manifest.InstallKind.ToString(),
                isMacOsAppBundle: isMacOsAppBundle,
                isMacOsPortable: isMacOsPortable,
                waitPid: environment.CurrentProcessId,
                waitTimeoutSeconds: Math.Max(5, waitTimeoutSeconds),
                stagedPayloadDir: manifest.StagedPayloadPath,
                targetInstallDir: manifest.TargetInstallPath,
                backupDir: backupDir,
                executableRelativePath: manifest.ExecutableRelativePath,
                fromVersion: manifest.PreviousVersion,
                toVersion: manifest.TargetVersion,
                stateJsonPath: environment.ApplyStatePath,
                pendingManifestPath: environment.PendingManifestPath,
                relaunchAfterApply: relaunchAfterApply);

            File.WriteAllText(scriptPath, script, Utf8NoBom);
            SetExecutableBit(scriptPath);

            var startInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = environment.ApplyScriptsDirectory
            };
            startInfo.ArgumentList.Add(scriptPath);

            return new AtomicUpdateLaunchPlan(scriptPath, backupDir, startInfo);
        }

        throw new InvalidOperationException($"Unsupported update install kind: {manifest.InstallKind}.");
    }

    public static AtomicUpdateLaunchPlan LaunchAtomicApply(
        StagedUpdateManifest manifest,
        AppUpdateEnvironment environment,
        IAtomicUpdateProcessLauncher? launcher = null,
        bool relaunchAfterApply = true,
        int waitTimeoutSeconds = 30)
    {
        var plan = PrepareApplyScript(manifest, environment, relaunchAfterApply, waitTimeoutSeconds);
        (launcher ?? DefaultAtomicUpdateProcessLauncher.Shared).LaunchDetached(plan.StartInfo);
        return plan;
    }

    public static AppUpdateApplyState? TryReadApplyState(AppUpdateEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!File.Exists(environment.ApplyStatePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(environment.ApplyStatePath);
            return JsonSerializer.Deserialize<AppUpdateApplyState>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static AppUpdateStartupReconciliation ReconcileStartupState(AppUpdateEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var productName = environment.IsCli ? "AssetStudio.CLI" : "AssetStudio";
        var justUpdated = false;
        var failedOrRolledBack = false;
        string? noticeTitle = null;
        string? noticeMessage = null;
        var cleanedBackup = false;

        if (File.Exists(environment.ApplyStatePath))
        {
            try
            {
                var json = File.ReadAllText(environment.ApplyStatePath);
                var state = JsonSerializer.Deserialize<AppUpdateApplyState>(json, JsonOptions);
                if (state != null)
                {
                    if (string.Equals(state.Status, AppUpdateApplyStatus.Applied, StringComparison.OrdinalIgnoreCase))
                    {
                        if (SemanticVersion.TryParse(state.ToVersion, out var targetVer)
                            && targetVer != null
                            && environment.CurrentVersion >= targetVer)
                        {
                            justUpdated = true;
                            noticeTitle = $"Updated to {environment.CurrentVersion.PrefixedString}";
                            noticeMessage = $"{productName} was updated from v{state.FromVersion} to {environment.CurrentVersion.PrefixedString}.";

                            if (!string.IsNullOrWhiteSpace(state.BackupPath))
                            {
                                cleanedBackup = TryDeletePathQuietly(state.BackupPath);
                            }

                            state.Status = AppUpdateApplyStatus.Completed;
                            state.UpdatedAtUtc = DateTimeOffset.UtcNow;
                            AppUpdatePackageManager.WriteJsonAtomically(environment.ApplyStatePath, state);
                        }
                    }
                    else if (string.Equals(state.Status, AppUpdateApplyStatus.RolledBack, StringComparison.OrdinalIgnoreCase)
                             || string.Equals(state.Status, AppUpdateApplyStatus.Failed, StringComparison.OrdinalIgnoreCase))
                    {
                        failedOrRolledBack = true;
                        var wasRolledBack = string.Equals(state.Status, AppUpdateApplyStatus.RolledBack, StringComparison.OrdinalIgnoreCase);
                        noticeTitle = wasRolledBack ? "Update Rolled Back Safely" : "Update Could Not Be Applied";
                        noticeMessage = string.IsNullOrWhiteSpace(state.ErrorMessage)
                            ? (wasRolledBack
                                ? $"Updating to v{state.ToVersion} failed and {productName} automatically restored v{state.FromVersion}."
                                : $"Updating to v{state.ToVersion} could not complete while files were locked.")
                            : state.ErrorMessage;

                        state.Status = AppUpdateApplyStatus.Completed;
                        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        AppUpdatePackageManager.WriteJsonAtomically(environment.ApplyStatePath, state);
                    }
                }
            }
            catch
            {
            }
        }

        var pending = AppUpdatePackageManager.TryLoadValidStagedManifest(environment);
        if (pending == null && File.Exists(environment.PendingManifestPath))
        {
            AppUpdatePackageManager.ClearPendingManifest(environment);
        }

        return new AppUpdateStartupReconciliation(
            JustUpdated: justUpdated,
            PreviousUpdateFailedOrRolledBack: failedOrRolledBack,
            NoticeTitle: noticeTitle,
            NoticeMessage: noticeMessage,
            PendingStagedUpdate: pending,
            CleanedBackup: cleanedBackup);
    }

    private static string BuildLinuxAppImageShellScript(
        int waitPid,
        int waitTimeoutSeconds,
        string stagedAppImagePath,
        string targetAppImagePath,
        string backupFilePath,
        string fromVersion,
        string toVersion,
        string stateJsonPath,
        string pendingManifestPath,
        string installKind,
        bool relaunchAfterApply)
    {
        var targetDir = Path.GetDirectoryName(targetAppImagePath) ?? ".";
        var targetName = Path.GetFileName(targetAppImagePath);
        var stagingVersionDir = Path.GetDirectoryName(Path.GetDirectoryName(stagedAppImagePath) ?? string.Empty) ?? string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("#!/bin/sh");
        sb.AppendLine("set -eu");
        sb.AppendLine("trap '' HUP");
        sb.AppendLine("exec </dev/null >/dev/null 2>&1");
        sb.AppendLine();
        sb.AppendLine($"WAIT_PID={waitPid}");
        sb.AppendLine($"WAIT_TIMEOUT={waitTimeoutSeconds}");
        sb.AppendLine($"STAGED_FILE={ShellQuote(stagedAppImagePath)}");
        sb.AppendLine($"TARGET_FILE={ShellQuote(targetAppImagePath)}");
        sb.AppendLine($"TARGET_DIR={ShellQuote(targetDir)}");
        sb.AppendLine($"BACKUP_FILE={ShellQuote(backupFilePath)}");
        sb.AppendLine($"STATE_JSON={ShellQuote(stateJsonPath)}");
        sb.AppendLine($"PENDING_JSON={ShellQuote(pendingManifestPath)}");
        sb.AppendLine($"STAGING_VERSION_DIR={ShellQuote(stagingVersionDir)}");
        sb.AppendLine($"FROM_VERSION={ShellQuote(fromVersion)}");
        sb.AppendLine($"TO_VERSION={ShellQuote(toVersion)}");
        sb.AppendLine($"RELAUNCH={(relaunchAfterApply ? "1" : "0")}");
        sb.AppendLine($"TMP_NEW=\"$TARGET_DIR/.{SanitizeToken(targetName)}.update.$$.tmp\"");
        sb.AppendLine();
        AppendShellJsonStateHelper(sb, installKind);
        AppendShellWaitForPidHelper(sb);
        sb.AppendLine("if ! wait_for_pid \"$WAIT_PID\" \"$WAIT_TIMEOUT\"; then");
        sb.AppendLine("  write_state \"Failed\" \"Previous AssetStudio instance (PID $WAIT_PID) did not exit before timeout; live installation was left untouched.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("if [ ! -f \"$STAGED_FILE\" ]; then");
        sb.AppendLine("  write_state \"Failed\" \"Staged AppImage payload was not found.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("write_state \"PendingApply\" \"\"");
        sb.AppendLine("mkdir -p \"$(dirname \"$BACKUP_FILE\")\"");
        sb.AppendLine("if [ -f \"$TARGET_FILE\" ]; then");
        sb.AppendLine("  cp -p \"$TARGET_FILE\" \"$BACKUP_FILE\"");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("cp -p \"$STAGED_FILE\" \"$TMP_NEW\"");
        sb.AppendLine("chmod +x \"$TMP_NEW\"");
        sb.AppendLine();
        sb.AppendLine("if [ \"${ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL:-0}\" = \"1\" ] || ! mv -f \"$TMP_NEW\" \"$TARGET_FILE\"; then");
        sb.AppendLine("  rm -f \"$TMP_NEW\"");
        sb.AppendLine("  if [ -f \"$BACKUP_FILE\" ]; then");
        sb.AppendLine("    cp -p \"$BACKUP_FILE\" \"$TARGET_FILE\" || true");
        sb.AppendLine("    chmod +x \"$TARGET_FILE\" || true");
        sb.AppendLine("  fi");
        sb.AppendLine("  write_state \"RolledBack\" \"AppImage replacement failed and the previous version was restored.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("write_state \"Applied\" \"\"");
        sb.AppendLine("rm -f \"$PENDING_JSON\" || true");
        sb.AppendLine("if [ -n \"$STAGING_VERSION_DIR\" ] && [ -d \"$STAGING_VERSION_DIR\" ]; then rm -rf \"$STAGING_VERSION_DIR\" || true; fi");
        sb.AppendLine("if [ \"$RELAUNCH\" = \"1\" ]; then");
        sb.AppendLine("  nohup \"$TARGET_FILE\" >/dev/null 2>&1 &");
        sb.AppendLine("fi");
        return sb.ToString();
    }

    private static string BuildPosixDirectorySwapShellScript(
        string installKindName,
        bool isMacOsAppBundle,
        bool isMacOsPortable,
        int waitPid,
        int waitTimeoutSeconds,
        string stagedPayloadDir,
        string targetInstallDir,
        string backupDir,
        string executableRelativePath,
        string fromVersion,
        string toVersion,
        string stateJsonPath,
        string pendingManifestPath,
        bool relaunchAfterApply)
    {
        var targetParent = Path.GetDirectoryName(targetInstallDir) ?? ".";
        var stagingVersionDir = Path.GetDirectoryName(stagedPayloadDir) ?? string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("#!/bin/sh");
        sb.AppendLine("set -eu");
        sb.AppendLine("trap '' HUP");
        sb.AppendLine("exec </dev/null >/dev/null 2>&1");
        sb.AppendLine();
        sb.AppendLine($"WAIT_PID={waitPid}");
        sb.AppendLine($"WAIT_TIMEOUT={waitTimeoutSeconds}");
        sb.AppendLine($"STAGED_DIR={ShellQuote(stagedPayloadDir)}");
        sb.AppendLine($"TARGET_DIR={ShellQuote(targetInstallDir)}");
        sb.AppendLine($"TARGET_PARENT={ShellQuote(targetParent)}");
        sb.AppendLine($"BACKUP_DIR={ShellQuote(backupDir)}");
        sb.AppendLine($"EXEC_REL={ShellQuote(executableRelativePath)}");
        sb.AppendLine($"STATE_JSON={ShellQuote(stateJsonPath)}");
        sb.AppendLine($"PENDING_JSON={ShellQuote(pendingManifestPath)}");
        sb.AppendLine($"STAGING_VERSION_DIR={ShellQuote(stagingVersionDir)}");
        sb.AppendLine($"FROM_VERSION={ShellQuote(fromVersion)}");
        sb.AppendLine($"TO_VERSION={ShellQuote(toVersion)}");
        sb.AppendLine($"RELAUNCH={(relaunchAfterApply ? "1" : "0")}");
        sb.AppendLine($"NEW_DIR=\"$TARGET_PARENT/.AssetStudio.new.{SanitizeToken(toVersion)}.$$\"");
        sb.AppendLine();
        AppendShellJsonStateHelper(sb, installKindName);
        AppendShellWaitForPidHelper(sb);
        sb.AppendLine("if ! wait_for_pid \"$WAIT_PID\" \"$WAIT_TIMEOUT\"; then");
        sb.AppendLine("  write_state \"Failed\" \"Previous AssetStudio instance (PID $WAIT_PID) did not exit before timeout; live installation was left untouched.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("if [ ! -d \"$STAGED_DIR\" ] || [ ! -f \"$STAGED_DIR/$EXEC_REL\" ]; then");
        sb.AppendLine("  write_state \"Failed\" \"Staged update payload directory or executable is missing.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        if (isMacOsAppBundle)
        {
            sb.AppendLine("if [ ! -f \"$STAGED_DIR/Contents/Info.plist\" ]; then");
            sb.AppendLine("  write_state \"Failed\" \"Staged macOS .app bundle is missing Contents/Info.plist.\"");
            sb.AppendLine("  exit 1");
            sb.AppendLine("fi");
        }
        sb.AppendLine();
        sb.AppendLine("write_state \"PendingApply\" \"\"");
        sb.AppendLine("rm -rf \"$NEW_DIR\"");
        sb.AppendLine("cp -pPR \"$STAGED_DIR\" \"$NEW_DIR\"");
        sb.AppendLine("chmod +x \"$NEW_DIR/$EXEC_REL\" || true");
        sb.AppendLine("if [ ! -f \"$NEW_DIR/$EXEC_REL\" ]; then");
        sb.AppendLine("  rm -rf \"$NEW_DIR\" || true");
        sb.AppendLine("  write_state \"Failed\" \"Staged copy verification failed before swap.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        if (isMacOsAppBundle)
        {
            sb.AppendLine("if command -v codesign >/dev/null 2>&1; then");
            sb.AppendLine("  if ! codesign --verify --deep --strict \"$NEW_DIR\" >/dev/null 2>&1; then");
            sb.AppendLine("    find \"$NEW_DIR\" -type f \\( -name '*.dylib' -o -name 'createdump' \\) -exec codesign --force --sign - {} \\; >/dev/null 2>&1 || true");
            sb.AppendLine("    codesign --force --sign - \"$NEW_DIR\" >/dev/null 2>&1 || true");
            sb.AppendLine("  fi");
            sb.AppendLine("fi");
        }
        else if (isMacOsPortable)
        {
            sb.AppendLine("if command -v codesign >/dev/null 2>&1; then");
            sb.AppendLine("  if ! codesign --verify --strict \"$NEW_DIR/$EXEC_REL\" >/dev/null 2>&1; then");
            sb.AppendLine("    find \"$NEW_DIR\" -type f \\( -name '*.dylib' -o -name 'createdump' \\) -exec codesign --force --sign - {} \\; >/dev/null 2>&1 || true");
            sb.AppendLine("    codesign --force --sign - \"$NEW_DIR/$EXEC_REL\" >/dev/null 2>&1 || true");
            sb.AppendLine("  fi");
            sb.AppendLine("fi");
        }
        sb.AppendLine();
        sb.AppendLine("if ! mv \"$TARGET_DIR\" \"$BACKUP_DIR\"; then");
        sb.AppendLine("  rm -rf \"$NEW_DIR\" || true");
        sb.AppendLine("  write_state \"Failed\" \"Could not move current installation aside; installation remained untouched.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("if [ \"${ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL:-0}\" = \"1\" ] || ! mv \"$NEW_DIR\" \"$TARGET_DIR\"; then");
        sb.AppendLine("  mv \"$BACKUP_DIR\" \"$TARGET_DIR\" || true");
        sb.AppendLine("  rm -rf \"$NEW_DIR\" || true");
        sb.AppendLine("  write_state \"RolledBack\" \"Directory swap failed; previous installation was restored cleanly.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("write_state \"Applied\" \"\"");
        sb.AppendLine("rm -f \"$PENDING_JSON\" || true");
        sb.AppendLine("if [ -n \"$STAGING_VERSION_DIR\" ] && [ -d \"$STAGING_VERSION_DIR\" ]; then rm -rf \"$STAGING_VERSION_DIR\" || true; fi");
        sb.AppendLine("if [ \"$RELAUNCH\" = \"1\" ]; then");
        if (isMacOsAppBundle)
        {
            sb.AppendLine("  if command -v open >/dev/null 2>&1; then");
            sb.AppendLine("    open -n \"$TARGET_DIR\" >/dev/null 2>&1 &");
            sb.AppendLine("  else");
            sb.AppendLine("    nohup \"$TARGET_DIR/$EXEC_REL\" >/dev/null 2>&1 &");
            sb.AppendLine("  fi");
        }
        else
        {
            sb.AppendLine("  nohup \"$TARGET_DIR/$EXEC_REL\" >/dev/null 2>&1 &");
        }
        sb.AppendLine("fi");
        return sb.ToString();
    }

    private static string BuildWindowsPowerShellScript(
        int waitPid,
        int waitTimeoutSeconds,
        string stagedPayloadDir,
        string targetInstallDir,
        string backupDir,
        string executableRelativePath,
        string fromVersion,
        string toVersion,
        string stateJsonPath,
        string pendingManifestPath,
        string installKind,
        bool relaunchAfterApply)
    {
        var targetParent = Path.GetDirectoryName(targetInstallDir) ?? ".";
        var stagingVersionDir = Path.GetDirectoryName(stagedPayloadDir) ?? string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$WaitPid = {waitPid}");
        sb.AppendLine($"$WaitTimeoutSeconds = {waitTimeoutSeconds}");
        sb.AppendLine($"$StagedDir = {PowerShellQuote(stagedPayloadDir)}");
        sb.AppendLine($"$TargetDir = {PowerShellQuote(targetInstallDir)}");
        sb.AppendLine($"$TargetParent = {PowerShellQuote(targetParent)}");
        sb.AppendLine($"$BackupDir = {PowerShellQuote(backupDir)}");
        sb.AppendLine($"$ExecRel = {PowerShellQuote(executableRelativePath)}");
        sb.AppendLine($"$StateJson = {PowerShellQuote(stateJsonPath)}");
        sb.AppendLine($"$PendingJson = {PowerShellQuote(pendingManifestPath)}");
        sb.AppendLine($"$StagingVersionDir = {PowerShellQuote(stagingVersionDir)}");
        sb.AppendLine($"$FromVersion = {PowerShellQuote(fromVersion)}");
        sb.AppendLine($"$ToVersion = {PowerShellQuote(toVersion)}");
        sb.AppendLine($"$Relaunch = {(relaunchAfterApply ? "$true" : "$false")}");
        sb.AppendLine($"$NewDir = Join-Path $TargetParent ('.AssetStudio.new.' + {PowerShellQuote(SanitizeToken(toVersion))} + '.' + $PID)");
        sb.AppendLine();
        sb.AppendLine("function Write-UpdateState([string]$status, [string]$errorMessage) {");
        sb.AppendLine("  $stateDir = Split-Path -Parent $StateJson");
        sb.AppendLine("  if ($stateDir -and -not (Test-Path $stateDir)) { New-Item -ItemType Directory -Path $stateDir -Force | Out-Null }");
        sb.AppendLine("  $payload = @{");
        sb.AppendLine("    status = $status");
        sb.AppendLine("    fromVersion = $FromVersion");
        sb.AppendLine("    toVersion = $ToVersion");
        sb.AppendLine($"    installKind = {PowerShellQuote(installKind)}");
        sb.AppendLine("    backupPath = $BackupDir");
        sb.AppendLine("    updatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')");
        sb.AppendLine("    errorMessage = $errorMessage");
        sb.AppendLine("  } | ConvertTo-Json -Depth 4");
        sb.AppendLine("  $tmp = $StateJson + '.' + $PID + '.tmp'");
        sb.AppendLine("  [System.IO.File]::WriteAllText($tmp, $payload, [System.Text.UTF8Encoding]::new($false))");
        sb.AppendLine("  Move-Item -LiteralPath $tmp -Destination $StateJson -Force");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("$deadline = (Get-Date).AddSeconds($WaitTimeoutSeconds)");
        sb.AppendLine("while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("  if ($WaitPid -le 0 -or -not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("  Start-Sleep -Milliseconds 200");
        sb.AppendLine("}");
        sb.AppendLine("if ($WaitPid -gt 0 -and (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) {");
        sb.AppendLine("  Write-UpdateState 'Failed' \"Previous AssetStudio instance (PID $WaitPid) did not exit before timeout; live installation was left untouched.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("$movedTargetToBackup = $false");
        sb.AppendLine("try {");
        sb.AppendLine("  if (-not (Test-Path -LiteralPath (Join-Path $StagedDir $ExecRel))) {");
        sb.AppendLine("    throw 'Staged update payload directory or executable is missing.'");
        sb.AppendLine("  }");
        sb.AppendLine("  Write-UpdateState 'PendingApply' ''");
        sb.AppendLine("  if (Test-Path -LiteralPath $NewDir) { Remove-Item -LiteralPath $NewDir -Recurse -Force }");
        sb.AppendLine("  Copy-Item -LiteralPath $StagedDir -Destination $NewDir -Recurse -Force");
        sb.AppendLine("  if (-not (Test-Path -LiteralPath (Join-Path $NewDir $ExecRel))) {");
        sb.AppendLine("    throw 'Copied staging verification failed before swap.'");
        sb.AppendLine("  }");
        sb.AppendLine("  for ($attempt = 0; $attempt -lt 10; $attempt++) {");
        sb.AppendLine("    try {");
        sb.AppendLine("      Move-Item -LiteralPath $TargetDir -Destination $BackupDir");
        sb.AppendLine("      $movedTargetToBackup = $true");
        sb.AppendLine("      break");
        sb.AppendLine("    } catch {");
        sb.AppendLine("      if ($attempt -ge 9) { throw }");
        sb.AppendLine("      Start-Sleep -Milliseconds 250");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("  if ($env:ASSETSTUDIO_UPDATE_SIMULATE_SWAP_FAIL -eq '1') { throw 'Simulated swap failure' }");
        sb.AppendLine("  Move-Item -LiteralPath $NewDir -Destination $TargetDir");
        sb.AppendLine("  Write-UpdateState 'Applied' ''");
        sb.AppendLine("  if (Test-Path -LiteralPath $PendingJson) { Remove-Item -LiteralPath $PendingJson -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("  if ($StagingVersionDir -and (Test-Path -LiteralPath $StagingVersionDir)) { Remove-Item -LiteralPath $StagingVersionDir -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("  if ($Relaunch) { Start-Process -FilePath (Join-Path $TargetDir $ExecRel) -WorkingDirectory $TargetDir }");
        sb.AppendLine("} catch {");
        sb.AppendLine("  $errMsg = $_.Exception.Message");
        sb.AppendLine("  if ($movedTargetToBackup -and (Test-Path -LiteralPath $BackupDir) -and -not (Test-Path -LiteralPath $TargetDir)) {");
        sb.AppendLine("    try { Move-Item -LiteralPath $BackupDir -Destination $TargetDir } catch {}");
        sb.AppendLine("    if (Test-Path -LiteralPath $NewDir) { Remove-Item -LiteralPath $NewDir -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("    Write-UpdateState 'RolledBack' (\"Update failed and previous installation was restored: \" + $errMsg)");
        sb.AppendLine("  } else {");
        sb.AppendLine("    if (Test-Path -LiteralPath $NewDir) { Remove-Item -LiteralPath $NewDir -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("    Write-UpdateState 'Failed' (\"Update could not be applied; current installation remained untouched: \" + $errMsg)");
        sb.AppendLine("  }");
        sb.AppendLine("  exit 1");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendShellJsonStateHelper(StringBuilder sb, string installKind)
    {
        sb.AppendLine("json_escape() {");
        sb.AppendLine("  tab_char=\"$(printf '\\t')\"");
        sb.AppendLine("  printf '%s' \"$1\" | sed \"s/\\\\\\\\/\\\\\\\\\\\\\\\\/g; s/\\\"/\\\\\\\\\\\"/g; s/${tab_char}/\\\\\\\\t/g\" | tr '\\n' ' '");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("write_state() {");
        sb.AppendLine("  status=\"$1\"");
        sb.AppendLine("  errmsg=\"$2\"");
        sb.AppendLine("  mkdir -p \"$(dirname \"$STATE_JSON\")\"");
        sb.AppendLine("  now_utc=\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\"");
        sb.AppendLine("  tmp_state=\"$STATE_JSON.$$.tmp\"");
        sb.AppendLine("  backup_escaped=\"$(json_escape \"${BACKUP_FILE:-${BACKUP_DIR:-}}\")\"");
        sb.AppendLine("  err_escaped=\"$(json_escape \"$errmsg\")\"");
        sb.AppendLine("  cat > \"$tmp_state\" <<EOF");
        sb.AppendLine("{");
        sb.AppendLine("  \"status\": \"$status\",");
        sb.AppendLine("  \"fromVersion\": \"$FROM_VERSION\",");
        sb.AppendLine("  \"toVersion\": \"$TO_VERSION\",");
        sb.AppendLine($"  \"installKind\": \"{installKind}\",");
        sb.AppendLine("  \"backupPath\": \"$backup_escaped\",");
        sb.AppendLine("  \"updatedAtUtc\": \"$now_utc\",");
        sb.AppendLine("  \"errorMessage\": \"$err_escaped\"");
        sb.AppendLine("}");
        sb.AppendLine("EOF");
        sb.AppendLine("  mv -f \"$tmp_state\" \"$STATE_JSON\"");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void AppendShellWaitForPidHelper(StringBuilder sb)
    {
        sb.AppendLine("wait_for_pid() {");
        sb.AppendLine("  pid=\"$1\"");
        sb.AppendLine("  timeout_sec=\"$2\"");
        sb.AppendLine("  if [ -z \"$pid\" ] || [ \"$pid\" -le 0 ] 2>/dev/null; then return 0; fi");
        sb.AppendLine("  i=0");
        sb.AppendLine("  max_ticks=$((timeout_sec * 5))");
        sb.AppendLine("  while [ \"$i\" -lt \"$max_ticks\" ]; do");
        sb.AppendLine("    if ! kill -0 \"$pid\" 2>/dev/null; then return 0; fi");
        sb.AppendLine("    sleep 0.2");
        sb.AppendLine("    i=$((i + 1))");
        sb.AppendLine("  done");
        sb.AppendLine("  if kill -0 \"$pid\" 2>/dev/null; then return 1; fi");
        sb.AppendLine("  return 0");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static string ShellQuote(string value)
    {
        return "'" + value.Replace("'", "'\"'\"'") + "'";
    }

    private static string PowerShellQuote(string value)
    {
        return "'" + value.Replace("'", "''") + "'";
    }

    private static string SanitizeToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        return sb.Length == 0 ? "update" : sb.ToString();
    }

    private static void SetExecutableBit(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
        }
    }

    private static bool TryDeletePathQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                return true;
            }

            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }
}

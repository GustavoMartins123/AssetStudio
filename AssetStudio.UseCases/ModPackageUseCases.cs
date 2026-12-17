#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Editing;

namespace AssetStudio.UseCases;

public static class ModPackageUseCases
{
    public static ModPatchManifest CreateModPatchPackageFromDiff(
        string originalRootDirectory,
        string modifiedRootDirectory,
        ModPatchMetadata metadata,
        string outputPackagePath,
        bool asZipArchive = true)
        => ModPatchPackage.CreatePackageFromDirectoryDiff(originalRootDirectory, modifiedRootDirectory, metadata, outputPackagePath, asZipArchive);

    public static ModCompatibilityReport ValidateModPatchPackage(string packagePath, string targetGameRoot)
        => ModPatchManager.ValidateCompatibility(packagePath, targetGameRoot);

    public static ModApplyResult ApplyModPatchPackage(
        string packagePath,
        string targetGameRoot,
        string backupRootDirectory,
        bool allowOriginalHashMismatch = false,
        ModHistoryStore? historyStore = null)
    {
        var result = ModPatchManager.Apply(packagePath, targetGameRoot, backupRootDirectory, allowOriginalHashMismatch);
        try
        {
            (historyStore ?? ModHistoryStore.Default).RecordModInstall(result, packagePath);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to record applied mod in history: {ex.Message}");
        }
        return result;
    }

    public static ModRestoreResult RestoreModPatchPackage(
        string restoreManifestPath,
        string targetGameRoot,
        bool deleteBackupAfterRestore = false,
        ModHistoryStore? historyStore = null)
    {
        var result = ModPatchManager.Restore(restoreManifestPath, targetGameRoot, deleteBackupAfterRestore);
        try
        {
            (historyStore ?? ModHistoryStore.Default).MarkModRestored(restoreManifestPath);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to mark mod restore in history: {ex.Message}");
        }
        return result;
    }

    public static ModPatchDependencyResolutionResult ResolveModInstallOrder(
        IReadOnlyList<string> packagePaths,
        IReadOnlyCollection<string>? alreadyInstalledPackageIds = null,
        IReadOnlyDictionary<string, string>? alreadyInstalledPackageVersions = null)
    {
        ArgumentNullException.ThrowIfNull(packagePaths);
        var manifests = packagePaths.Select(ModPatchPackage.ReadManifest).ToArray();
        return ModPatchConflictAnalyzer.ResolveInstallOrder(
            manifests,
            alreadyInstalledPackageIds,
            alreadyInstalledPackageVersions);
    }

    public static ModFieldLevelConflictAnalysis AnalyzeModFieldLevelConflicts(IReadOnlyList<string> packagePaths)
    {
        ArgumentNullException.ThrowIfNull(packagePaths);
        var manifests = packagePaths.Select(ModPatchPackage.ReadManifest).ToArray();
        return ModPatchConflictAnalyzer.AnalyzeFieldLevelConflicts(manifests);
    }

    public static ModBatchInstallPlan PlanModBatchInstall(
        IReadOnlyList<string> packagePaths,
        string targetGameRoot,
        ModPatchApplyOptions? options = null)
        => ModPatchManager.PlanBatchApply(packagePaths, targetGameRoot, options);

    public static ModBatchApplyResult ApplyModPatchPackages(
        IReadOnlyList<string> packagePaths,
        string targetGameRoot,
        string backupRootDirectory,
        ModPatchApplyOptions? options = null,
        ModHistoryStore? historyStore = null)
    {
        var plan = ModPatchManager.PlanBatchApply(packagePaths, targetGameRoot, options);
        var result = ModPatchManager.ApplyBatch(packagePaths, targetGameRoot, backupRootDirectory, options);

        var store = historyStore ?? ModHistoryStore.Default;
        for (int i = 0; i < result.AppliedPackages.Count; i++)
        {
            string sourcePath = i < plan.OrderedPackagePaths.Count ? plan.OrderedPackagePaths[i] : string.Empty;
            try
            {
                store.RecordModInstall(result.AppliedPackages[i], sourcePath);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to record applied mod '{result.AppliedPackages[i].Manifest.ModId}' in history: {ex.Message}");
            }
        }

        return result;
    }

    public static ModBatchRestoreResult UninstallModPatchPackages(
        IReadOnlyList<string> restoreManifestPaths,
        string targetGameRoot,
        ModPatchRestoreOptions? options = null,
        ModHistoryStore? historyStore = null)
    {
        var result = ModPatchManager.UninstallBatch(restoreManifestPaths, targetGameRoot, options);
        var store = historyStore ?? ModHistoryStore.Default;
        foreach (var restored in result.RestoredPackages)
        {
            try
            {
                store.MarkModRestored(restored.RestoreManifestPath);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to mark mod restore '{restored.RestoreManifestPath}' in history: {ex.Message}");
            }
        }
        return result;
    }

    public static WriteJournalRecoveryReport RecoverPendingWriteTransactions(string journalDirectory)
        => TransactionalWriteJournal.RecoverPendingTransactions(journalDirectory);

    public static ModHistoryDocument LoadModHistory(ModHistoryStore? store = null)
        => (store ?? ModHistoryStore.Default).LoadSnapshot();

    public static ModInstallLiveVerification VerifyModInstallOnDisk(ModInstallHistoryEntry entry, ModHistoryStore? store = null)
        => (store ?? ModHistoryStore.Default).VerifyInstallOnDisk(entry);

    public static int ImportModBackupsFromDirectory(string directory, ModHistoryStore? store = null)
        => (store ?? ModHistoryStore.Default).ImportBackupsFromDirectory(directory);

    public static IReadOnlyList<ModPackageConflict> DetectModPackageConflicts(IReadOnlyList<string> packagePaths)
        => ModPatchManager.DetectPackageConflicts(packagePaths);
}

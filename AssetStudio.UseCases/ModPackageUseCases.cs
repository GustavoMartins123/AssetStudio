#nullable enable
using System;
using System.Collections.Generic;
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

    public static ModHistoryDocument LoadModHistory(ModHistoryStore? store = null)
        => (store ?? ModHistoryStore.Default).LoadSnapshot();

    public static ModInstallLiveVerification VerifyModInstallOnDisk(ModInstallHistoryEntry entry, ModHistoryStore? store = null)
        => (store ?? ModHistoryStore.Default).VerifyInstallOnDisk(entry);

    public static int ImportModBackupsFromDirectory(string directory, ModHistoryStore? store = null)
        => (store ?? ModHistoryStore.Default).ImportBackupsFromDirectory(directory);

    public static IReadOnlyList<ModPackageConflict> DetectModPackageConflicts(IReadOnlyList<string> packagePaths)
        => ModPatchManager.DetectPackageConflicts(packagePaths);
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Modding
{
    internal static class ProjectIndexInputs
    {
        internal static List<string> ResolveColdIndexFiles(
            string folderPath,
            ProjectScanResult? scanResult,
            Action<string>? mergeSplitAssets = null,
            Func<string, string[]>? enumerateFiles = null)
        {
            var mergeAction = mergeSplitAssets ?? (static path => ImportHelper.MergeSplitAssets(path, true));

            if (scanResult != null && scanResult.Files.Count > 0)
            {
                var hasSplitFiles = false;
                var scannedPaths = new string[scanResult.Files.Count];
                for (var i = 0; i < scanResult.Files.Count; i++)
                {
                    var filePath = scanResult.Files[i].Path;
                    scannedPaths[i] = filePath;
                    if (!hasSplitFiles && filePath.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSplitFiles = true;
                    }
                }

                if (!hasSplitFiles)
                {
                    return ImportHelper.ProcessingSplitFiles(scannedPaths).ToList();
                }
            }

            // Only physical discovery needs a system path. Reject an invalid root before
            // invoking a split merger that could otherwise modify part of the input.
            if (enumerateFiles == null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
                if (folderPath.Contains('\0'))
                    throw new ArgumentException("Folder paths cannot contain a null character.", nameof(folderPath));
            }
            mergeAction(folderPath);
            return enumerateFiles == null
                ? AssetInputDiscovery.EnumerateFolder(folderPath, default).ToList()
                : ImportHelper.ProcessingSplitFiles(enumerateFiles(folderPath)).ToList();
        }

        /// <summary>
        /// Selective cold-index planner: when an existing v16 cache has unchanged bundles,
        /// hydrates unchanged handles directly from SQLite into <paramref name="targetIndex"/> and returns
        /// ONLY added/modified files to parse. Falls back to full <see cref="ResolveColdIndexFiles"/> otherwise.
        /// </summary>
        internal static List<string> ResolveSelectiveColdIndexFiles(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? scanResult,
            ProjectIndex targetIndex,
            out SQLiteProjectIndexCache.IncrementalProjectDeltaPlan? deltaPlan,
            out List<SourceFileMetadata>? unchangedSourceFiles,
            double maxDirtyRatio = 1.0)
        {
            deltaPlan = null;
            unchangedSourceFiles = null;

            if (sqliteCache != null
                && scanResult != null
                && scanResult.Files.Count > 0
                && !string.IsNullOrWhiteSpace(folderPath)
                && targetIndex != null)
            {
                var hasSplitFiles = false;
                for (var i = 0; i < scanResult.Files.Count; i++)
                {
                    if (scanResult.Files[i].Path.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSplitFiles = true;
                        break;
                    }
                }

                if (!hasSplitFiles)
                {
                    var plan = sqliteCache.PlanIncrementalDelta(folderPath, scanResult);
                    if (plan.CanApplyIncremental && plan.DirtyRatio <= maxDirtyRatio)
                    {
                        // Refuse a zero-file incremental commit when the folder signature drifted
                        // (for example, added/modified/removed .resS/.resource files or decryption drift).
                        var currentSignature = sqliteCache.GetFolderSignature(scanResult);
                        var hasUnexplainedSignatureDrift = plan.HasUnmappedResourceChanges
                            || (plan.FilesToReindex.Count == 0
                                && plan.DeletedFilePaths.Count == 0
                                && (plan.HasResourceFileChanges
                                    || !string.Equals(plan.PreviousSignature, currentSignature, StringComparison.Ordinal)));
                        if (hasUnexplainedSignatureDrift)
                        {
                            Logger.Warning(
                                $"Folder signature changed for '{folderPath}' with no dirty serialized/bundle files; falling back to full index rebuild to avoid stale previews or dependents.");
                            return ResolveColdIndexFiles(folderPath, scanResult);
                        }

                        if (sqliteCache.TryLoadUnchangedAssetsForIncrementalUpdate(folderPath, plan, targetIndex, out var loadedSources))
                        {
                            deltaPlan = plan;
                            unchangedSourceFiles = loadedSources;
                            return plan.FilesToReindex.ToList();
                        }
                    }
                }
            }

            return ResolveColdIndexFiles(folderPath, scanResult);
        }
    }
}

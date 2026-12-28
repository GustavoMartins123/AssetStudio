using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class CatalogDependencyLoader(AssetsManager manager, AssetLoadQueue queue)
{
    internal async System.Threading.Tasks.Task ResolveAndLoadAutoDependenciesAsync(
        string[] initialFiles,
        LoadContext context,
        bool highPriority,
        int configuredThreadCount,
        Func<int> incrementCompletedCount)
    {
        int maxDeps = Math.Max(0, manager.MaxAutoLoadCatalogDependencies);
        if (maxDeps == 0 || initialFiles == null || initialFiles.Length == 0)
        {
            return;
        }

        var existingImports = new HashSet<string>(
            context.ImportFiles.Select(NormalizeInputPathKey),
            StringComparer.OrdinalIgnoreCase);

        var currentSeedFiles = initialFiles;
        int totalAutoLoaded = 0;
        Action checkCancellation = () => manager.ThrowIfCanceledOrSuperseded(context);

        while (totalAutoLoaded < maxDeps && !manager.EffectiveShouldStopLoading && !manager.IsCanceledOrSuperseded(context))
        {
            int remainingBudget = maxDeps - totalAutoLoaded;
            HashSet<string> loadedFileNames;
            string? catalogProjectRoot;
            lock (manager.loadLock)
            {
                loadedFileNames = manager.assetsFileList.Select(file => file.fileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                // File opens infer ProjectRoot for version detection. Catalog searches use the configured boundary.
                catalogProjectRoot = manager.CatalogProjectRoot;
            }
            foreach (var skippedExternal in context.SkippedExternalFiles.Keys)
            {
                loadedFileNames.Add(skippedExternal);
            }
            var resolvedDeps = AddressablesCatalogDependencyResolver.ResolveDependenciesForLoadedFiles(
                currentSeedFiles,
                context.LoadedAssetsFiles.ToArray(),
                loadedFileNames,
                remainingBudget,
                catalogProjectRoot,
                checkCancellation);

            if (resolvedDeps.Count == 0 || manager.EffectiveShouldStopLoading)
            {
                break;
            }

            var enqueuedWave = new List<string>(resolvedDeps.Count);
            foreach (var depPath in resolvedDeps)
            {
                checkCancellation();
                if (totalAutoLoaded + enqueuedWave.Count >= maxDeps)
                {
                    break;
                }

                string fullDepPath;
                try
                {
                    fullDepPath = Path.GetFullPath(depPath);
                }
                catch
                {
                    continue;
                }

                var depFileName = Path.GetFileName(fullDepPath);
                if (string.IsNullOrEmpty(depFileName)
                    || context.SkippedExternalFiles.ContainsKey(depFileName)
                    || existingImports.Contains(fullDepPath)
                    || !context.ImportFilesHash.TryAdd(depFileName, 0))
                {
                    continue;
                }

                existingImports.Add(fullDepPath);
                context.ImportFiles.Add(fullDepPath);
                context.Queue.Enqueue(fullDepPath);
                System.Threading.Interlocked.Increment(ref context.TotalCount);
                enqueuedWave.Add(fullDepPath);
            }

            if (enqueuedWave.Count == 0)
            {
                break;
            }

            totalAutoLoaded += enqueuedWave.Count;
            await queue.DrainLoadQueueAsync(context, highPriority, configuredThreadCount, incrementCompletedCount).ConfigureAwait(false);
            currentSeedFiles = enqueuedWave.ToArray();
        }

        if (totalAutoLoaded > 0)
        {
            manager.LogInfo($"Auto-resolved {totalAutoLoaded} dependency bundle(s) via Addressables catalog/externals.", context);
        }
    }
}

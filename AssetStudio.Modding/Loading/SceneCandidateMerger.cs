using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using static AssetStudio.Modding.SceneDiscoveryRules;
using SceneDiscoveryResult = AssetStudio.Modding.ProjectLoadingService.SceneDiscoveryResult;

namespace AssetStudio.Modding
{
    internal sealed class SceneCandidateMerger
    {
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        private readonly List<IndexedSceneRecord> mergedScenes = new();
        private readonly HashSet<string> coveredFileNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> coveredScenePaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> coveredOrigPaths = new(PathComparer);

        private readonly SceneSourceIndex sources;

        internal SceneCandidateMerger(SceneSourceIndex sources)
        {
            this.sources = sources;
        }

        internal void Merge(
            SceneMetadata metadata,
            IReadOnlyList<ParsedAddressablesCatalog> catalogs,
            string? folderPath,
            SceneDiscoveryResult result)
        {
            // Each stage claims the files and paths it resolves before subsequent sources are considered.
            AddBuildSettings(metadata);
            AddBundleScenes(metadata);
            AddAddressables(catalogs, folderPath);
            AddStreamedScenes();
            AddSceneCandidates(metadata);
            AddLevelFiles();
            AssignSceneIds(result);
            SceneCompanionMatcher.Match(sources, coveredFileNames, result);
        }

        private string ResolveBestSceneSerializedFileName(string? candidateSfName, string? originalPath)
        {
            var current = candidateSfName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(originalPath))
            {
                return current;
            }

            var normalizedOrig = SafeNormalizePath(originalPath);
            if (!sources.PrimaryFileByOriginalPath.TryGetValue(normalizedOrig, out var preferred) || preferred.Priority <= 0)
            {
                return current;
            }

            // Retarget empty names, .sharedAssets metadata companions, or 0-GameObject metadata CABs
            // to the sibling scene SerializedFile in the same bundle (e.g. CAB-<hash> instead of CAB-<hash>.sharedAssets).
            var shouldRetarget = string.IsNullOrWhiteSpace(current)
                || IsSharedAssetsCompanionName(current)
                || (sources.TryGetFileStats(current, originalPath, out var curStats)
                    && curStats.GameObjectCount == 0
                    && !curStats.HasRenderSettings);

            return shouldRetarget ? preferred.SerializedFileName : current;
        }

        private void MarkSceneCovered(string? rawSfName, string? resolvedSfName, string? scenePath, string? origPath)
        {
            if (!string.IsNullOrEmpty(rawSfName))
            {
                coveredFileNames.Add(BuildSceneFileStatsKey(rawSfName, origPath));
            }
            if (!string.IsNullOrEmpty(resolvedSfName))
            {
                coveredFileNames.Add(BuildSceneFileStatsKey(resolvedSfName, origPath));
            }
            if (!string.IsNullOrEmpty(scenePath))
            {
                coveredScenePaths.Add(PlayerSceneKey(scenePath, origPath));
            }
            if (!string.IsNullOrWhiteSpace(origPath))
            {
                coveredOrigPaths.Add(SafeNormalizePath(origPath));
            }
        }

        private void AddBuildSettings(SceneMetadata metadata)
        {
            var seenBuildIndices = new HashSet<string>(PathComparer);
            foreach (var mapping in metadata.BuildSettingsMappings
                .OrderBy(static m => m.BuildIndex)
                .ThenBy(static m => m.SourceOriginalPath, PathComparer))
            {
                var siblingDir = !string.IsNullOrWhiteSpace(mapping.SourceOriginalPath)
                    ? Path.GetDirectoryName(mapping.SourceOriginalPath)
                    : null;
                var normSiblingDir = !string.IsNullOrWhiteSpace(siblingDir)
                    ? SafeNormalizePath(siblingDir)
                    : string.Empty;
                var buildIndexKey = $"{normSiblingDir}\u001f{mapping.BuildIndex.ToString(CultureInfo.InvariantCulture)}";
                if (string.IsNullOrWhiteSpace(mapping.ScenePath) || !seenBuildIndices.Add(buildIndexKey))
                {
                    continue;
                }

                var normalizedPath = NormalizeScenePath(mapping.ScenePath);
                var displayName = BuildSettings.ExtractSceneDisplayName(normalizedPath);
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = mapping.LevelFileName;
                }

                var entrySfName = mapping.LevelFileName;
                var entryOrigPath = string.Empty;
                if (!string.IsNullOrEmpty(siblingDir))
                {
                    var candidate = Path.Combine(siblingDir, mapping.LevelFileName);
                    var normCandidate = SafeNormalizePath(candidate);
                    if (sources.SourceByOriginalPath.TryGetValue(normCandidate, out var matchedSibling))
                    {
                        entrySfName = matchedSibling.SerializedFileName;
                        entryOrigPath = matchedSibling.OriginalPath;
                    }
                    else if (File.Exists(candidate))
                    {
                        entryOrigPath = candidate;
                    }
                }

                if (string.IsNullOrEmpty(entryOrigPath)
                    && sources.TryGetBuildSource(mapping.LevelFileName, mapping.SourceOriginalPath, out var matchedSource))
                {
                    entrySfName = matchedSource.SerializedFileName;
                    entryOrigPath = matchedSource.OriginalPath;
                }

                if (string.IsNullOrEmpty(entryOrigPath) && UnityPlayerScope.GetDataDirectory(mapping.SourceOriginalPath) != null)
                {
                    Logger.Warning($"Scene '{normalizedPath}' has no unambiguous source '{mapping.LevelFileName}' in '{siblingDir}'.");
                    continue;
                }

                mergedScenes.Add(new IndexedSceneRecord
                {
                    Name = displayName,
                    ScenePath = normalizedPath,
                    BuildIndex = mapping.BuildIndex,
                    EntrySerializedFileName = entrySfName,
                    EntryOriginalPath = entryOrigPath,
                    ContainerKey = string.Empty,
                    SourceKind = "BuildSettings"
                });

                MarkSceneCovered(mapping.LevelFileName, entrySfName, normalizedPath, entryOrigPath);
            }
        }

        private void AddBundleScenes(SceneMetadata metadata)
        {
            for (var i = 0; i < metadata.BundleScenes.Count; i++)
            {
                var scene = metadata.BundleScenes[i];
                if (scene == null)
                {
                    continue;
                }

                var normalizedPath = NormalizeScenePath(scene.ScenePath);
                if (!string.IsNullOrEmpty(normalizedPath) && coveredScenePaths.Contains(PlayerSceneKey(normalizedPath, scene.EntryOriginalPath)))
                {
                    continue;
                }

                var resolvedSfName = ResolveBestSceneSerializedFileName(scene.EntrySerializedFileName, scene.EntryOriginalPath);
                mergedScenes.Add(new IndexedSceneRecord
                {
                    Name = string.IsNullOrWhiteSpace(scene.Name)
                        ? BuildSettings.ExtractSceneDisplayName(normalizedPath)
                        : scene.Name,
                    ScenePath = normalizedPath,
                    BuildIndex = scene.BuildIndex,
                    EntrySerializedFileName = resolvedSfName,
                    EntryOriginalPath = scene.EntryOriginalPath,
                    ContainerKey = string.IsNullOrWhiteSpace(scene.ContainerKey) ? normalizedPath : scene.ContainerKey,
                    SourceKind = "AssetBundle"
                });

                MarkSceneCovered(scene.EntrySerializedFileName, resolvedSfName, normalizedPath, scene.EntryOriginalPath);
            }
        }

        private void AddAddressables(IReadOnlyList<ParsedAddressablesCatalog> catalogs, string? folderPath)
        {
            for (var c = 0; c < catalogs.Count; c++)
            {
                var catalog = catalogs[c];
                if (catalog?.SceneEntries == null)
                {
                    continue;
                }

                for (var s = 0; s < catalog.SceneEntries.Count; s++)
                {
                    var entry = catalog.SceneEntries[s];
                    if (entry == null)
                    {
                        continue;
                    }

                    var rawScenePath = !string.IsNullOrWhiteSpace(entry.InternalId) ? entry.InternalId : entry.PrimaryKey;
                    var normalizedPath = NormalizeScenePath(rawScenePath);
                    var catalogSource = string.IsNullOrEmpty(catalog.CatalogPath) ? catalog.CatalogDirectory : catalog.CatalogPath;
                    if (!string.IsNullOrEmpty(normalizedPath) && coveredScenePaths.Contains(PlayerSceneKey(normalizedPath, catalogSource)))
                        continue;

                    var resolvedBundlePath = SceneDiscovery.ResolveCatalogBundle(catalog, entry, folderPath);
                    if (string.IsNullOrEmpty(resolvedBundlePath) && UnityPlayerScope.GetDataDirectory(catalogSource) != null)
                    {
                        Logger.Warning($"Scene '{normalizedPath}' has no local bundle in catalog '{catalogSource}'.");
                        continue;
                    }

                    var entrySfName = string.Empty;
                    if (!string.IsNullOrEmpty(resolvedBundlePath))
                    {
                        var normBundlePath = SafeNormalizePath(resolvedBundlePath);
                        if (sources.PrimaryFileByOriginalPath.TryGetValue(normBundlePath, out var preferredSf) && preferredSf.Priority > 0)
                        {
                            entrySfName = preferredSf.SerializedFileName;
                        }
                        else if (sources.SourceByOriginalPath.TryGetValue(normBundlePath, out var mappedSf))
                        {
                            entrySfName = mappedSf.SerializedFileName;
                        }
                    }

                    if (string.IsNullOrEmpty(entrySfName) && !string.IsNullOrWhiteSpace(entry.PrimaryBundleFileName))
                    {
                        entrySfName = entry.PrimaryBundleFileName;
                    }

                    var displayName = BuildSettings.ExtractSceneDisplayName(normalizedPath);
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = !string.IsNullOrWhiteSpace(entry.PrimaryKey) ? entry.PrimaryKey : entrySfName;
                    }

                    mergedScenes.Add(new IndexedSceneRecord
                    {
                        Name = displayName,
                        ScenePath = normalizedPath,
                        BuildIndex = -1,
                        EntrySerializedFileName = entrySfName,
                        EntryOriginalPath = resolvedBundlePath ?? string.Empty,
                        ContainerKey = !string.IsNullOrWhiteSpace(entry.PrimaryKey) ? entry.PrimaryKey : normalizedPath,
                        SourceKind = "Addressables"
                    });

                    MarkSceneCovered(entry.PrimaryBundleFileName, entrySfName, normalizedPath, resolvedBundlePath);
                }
            }
        }

        private void AddStreamedScenes()
        {
            var renderSettingsCountByOrigPath = new Dictionary<string, int>(PathComparer);
            foreach (var kvp in sources.SourceFilesWithRenderSettings)
            {
                var (_, origPath) = kvp.Value;
                if (!string.IsNullOrWhiteSpace(origPath))
                {
                    var normOrig = SafeNormalizePath(origPath);
                    renderSettingsCountByOrigPath.TryGetValue(normOrig, out var c);
                    renderSettingsCountByOrigPath[normOrig] = c + 1;
                }
            }

            foreach (var kvp in sources.SourceFilesWithRenderSettings)
            {
                var (sfName, origPath) = kvp.Value;
                if (string.IsNullOrWhiteSpace(sfName) || IsSharedAssetsCompanionName(sfName))
                {
                    continue;
                }

                var normOrig = !string.IsNullOrWhiteSpace(origPath) ? SafeNormalizePath(origPath) : string.Empty;
                var hasMultipleScenesInSameBundle = normOrig.Length > 0
                    && renderSettingsCountByOrigPath.TryGetValue(normOrig, out var rsCount)
                    && rsCount > 1;

                if (coveredFileNames.Contains(kvp.Key)
                    || (!hasMultipleScenesInSameBundle && normOrig.Length > 0 && coveredOrigPaths.Contains(normOrig)))
                {
                    continue;
                }

                var bestGoName = sources.TryGetFileStats(sfName, origPath, out var stats) ? stats.BestGoName : string.Empty;
                var buildIdx = TryParseLevelBuildIndex(sfName);
                var isLevelFile = buildIdx >= 0 || string.Equals(sfName, "mainData", StringComparison.OrdinalIgnoreCase);
                var displayName = isLevelFile
                    ? sfName
                    : BuildStreamedSceneDisplayName(sfName, origPath, bestGoName);

                mergedScenes.Add(new IndexedSceneRecord
                {
                    Name = displayName,
                    ScenePath = sfName,
                    BuildIndex = buildIdx,
                    EntrySerializedFileName = sfName,
                    EntryOriginalPath = origPath,
                    ContainerKey = string.Empty,
                    SourceKind = isLevelFile ? "Heuristic" : "SceneBundle"
                });

                MarkSceneCovered(sfName, sfName, sfName, origPath);
            }
        }

        private void AddSceneCandidates(SceneMetadata metadata)
        {
            foreach (var heuristic in metadata.HeuristicScenes)
            {
                if (heuristic == null)
                {
                    continue;
                }

                var sfName = heuristic.EntrySerializedFileName;
                if (IsSharedAssetsCompanionName(sfName))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(sfName) && coveredFileNames.Contains(BuildSceneFileStatsKey(sfName, heuristic.EntryOriginalPath)))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(heuristic.EntryOriginalPath)
                    && coveredOrigPaths.Contains(SafeNormalizePath(heuristic.EntryOriginalPath)))
                {
                    continue;
                }

                var normalizedPath = NormalizeScenePath(heuristic.ScenePath);
                if (!string.IsNullOrEmpty(normalizedPath) && coveredScenePaths.Contains(PlayerSceneKey(normalizedPath, heuristic.EntryOriginalPath)))
                {
                    continue;
                }

                var finalRecord = heuristic;
                if (string.Equals(heuristic.SourceKind, "SceneBundle", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(sfName)
                    && string.Equals(heuristic.Name, sfName, StringComparison.OrdinalIgnoreCase)
                    && sources.TryGetFileStats(sfName, heuristic.EntryOriginalPath, out var hStats)
                    && !string.IsNullOrWhiteSpace(hStats.BestGoName))
                {
                    finalRecord = new IndexedSceneRecord
                    {
                        Name = BuildStreamedSceneDisplayName(sfName, heuristic.EntryOriginalPath, hStats.BestGoName),
                        ScenePath = heuristic.ScenePath,
                        BuildIndex = heuristic.BuildIndex,
                        EntrySerializedFileName = heuristic.EntrySerializedFileName,
                        EntryOriginalPath = heuristic.EntryOriginalPath,
                        ContainerKey = heuristic.ContainerKey,
                        SourceKind = heuristic.SourceKind
                    };
                }

                mergedScenes.Add(finalRecord);
                MarkSceneCovered(sfName, sfName, normalizedPath, heuristic.EntryOriginalPath);
            }
        }

        private void AddLevelFiles()
        {
            foreach (var kvp in sources.SourceFilesWithGameObjects)
            {
                var (sfName, origPath) = kvp.Value;
                if (IsSharedAssetsCompanionName(sfName) || !IsFallbackSceneSourceName(sfName, origPath))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(sfName) && coveredFileNames.Contains(kvp.Key))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(origPath) && coveredOrigPaths.Contains(SafeNormalizePath(origPath)))
                {
                    continue;
                }

                var displayName = !string.IsNullOrWhiteSpace(sfName)
                    ? sfName
                    : Path.GetFileNameWithoutExtension(origPath);
                mergedScenes.Add(new IndexedSceneRecord
                {
                    Name = displayName,
                    ScenePath = sfName,
                    BuildIndex = TryParseLevelBuildIndex(sfName),
                    EntrySerializedFileName = sfName,
                    EntryOriginalPath = origPath,
                    ContainerKey = string.Empty,
                    SourceKind = "Heuristic"
                });

                MarkSceneCovered(sfName, sfName, sfName, origPath);
            }
        }

        private void AssignSceneIds(SceneDiscoveryResult result)
        {
            var orderedScenes = mergedScenes
                .OrderBy(static s => s.BuildIndex >= 0 ? 0 : 1)
                .ThenBy(static s => s.BuildIndex)
                .ThenBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static s => s.ScenePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static s => s.EntryOriginalPath, PathComparer)
                .ToList();

            for (var i = 0; i < orderedScenes.Count; i++)
            {
                var s = orderedScenes[i];
                var goCount = s.GameObjectCount;
                var rendererCount = s.RendererCount;
                if (TryGetSceneFileStats(result.SceneFileStats, s.EntrySerializedFileName, s.EntryOriginalPath, out var sceneStats))
                {
                    goCount = sceneStats.GameObjectCount;
                    rendererCount = sceneStats.RendererCount;
                }

                result.Scenes.Add(new IndexedSceneRecord
                {
                    SceneId = i + 1,
                    Name = s.Name,
                    ScenePath = s.ScenePath,
                    BuildIndex = s.BuildIndex,
                    EntrySourceFileId = s.EntrySourceFileId,
                    EntrySerializedFileName = s.EntrySerializedFileName,
                    EntryOriginalPath = s.EntryOriginalPath,
                    ContainerKey = s.ContainerKey,
                    SourceKind = s.SourceKind,
                    GameObjectCount = goCount,
                    RendererCount = rendererCount
                });
            }
        }
    }
}

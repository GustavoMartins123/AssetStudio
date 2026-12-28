using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using static AssetStudio.Modding.SceneDiscoveryRules;
using SceneIndexingMetadataCollector = AssetStudio.Modding.ProjectLoadingService.SceneIndexingMetadataCollector;
using SceneDiscoveryResult = AssetStudio.Modding.ProjectLoadingService.SceneDiscoveryResult;

namespace AssetStudio.Modding
{
    internal static class SceneDiscovery
    {
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        private static readonly ConditionalWeakTable<AssetsManager, SceneIndexingMetadataCollector> SceneMetadataCollectors = new();

        internal static SceneIndexingMetadataCollector GetOrCreateSceneMetadataCollector(AssetsManager assetsManager)
        {
            ArgumentNullException.ThrowIfNull(assetsManager);
            return SceneMetadataCollectors.GetOrCreateValue(assetsManager);
        }

        internal static SceneIndexingMetadataCollector ResetSceneMetadataCollector(AssetsManager assetsManager)
        {
            var collector = GetOrCreateSceneMetadataCollector(assetsManager);
            collector.Clear();
            return collector;
        }

        internal static SceneDiscoveryResult DiscoverScenesAndExternals(
            AssetsManager? assetsManager,
            string? folderPath,
            IReadOnlyList<AssetHandle>? handles = null,
            SceneIndexingMetadataCollector? collectorOverride = null,
            IReadOnlyList<ParsedAddressablesCatalog>? catalogsOverride = null)
        {
            var result = new SceneDiscoveryResult();
            var metadata = new SceneMetadata();
            var collector = collectorOverride;
            if (collector == null && assetsManager != null)
            {
                SceneMetadataCollectors.TryGetValue(assetsManager, out collector);
            }
            metadata.Append(collector);
            var sources = new SceneSourceIndex();
            sources.Collect(assetsManager, handles, metadata, result);

            if (sources.BuildSettingsFilesToProbe.Count > 0)
            {
                foreach (var mapping in metadata.BuildSettingsMappings)
                    sources.BuildSettingsFilesToProbe.Remove(mapping.SourceOriginalPath);
                if (sources.BuildSettingsFilesToProbe.Count > 0)
                    ProbeHeaders(assetsManager, sources.BuildSettingsFilesToProbe, metadata);
            }

            var catalogs = catalogsOverride
                ?? (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath)
                    ? AddressablesCatalogDependencyResolver.LoadCatalogsForFiles(Array.Empty<string>(), folderPath)
                    : (IReadOnlyList<ParsedAddressablesCatalog>)Array.Empty<ParsedAddressablesCatalog>());
            if (catalogs.Count > 0)
            {
                ProbeMultiSceneBundles(assetsManager, folderPath, catalogs, metadata);
            }

            CollectUnityContainers(sources, metadata);
            DeduplicateExternals(metadata, result);
            var merger = new SceneCandidateMerger(sources);
            merger.Merge(metadata, catalogs, folderPath, result);
            return result;
        }

        private static void ProbeHeaders(AssetsManager? assetsManager, IEnumerable<string> paths, SceneMetadata metadata)
        {
            var collector = new SceneIndexingMetadataCollector();
            foreach (var path in paths)
            {
                SceneMetadataReader.TryCollectHeaderExternalsAndScenesFromFile(
                    path, assetsManager?.DecompressionCache, assetsManager?.SpecifyUnityVersion, collector);
            }
            metadata.Append(collector);
        }

        internal static string? ResolveCatalogBundle(
            ParsedAddressablesCatalog catalog, CatalogAssetEntry entry, string? folderPath)
        {
            var catalogSource = string.IsNullOrEmpty(catalog.CatalogPath) ? catalog.CatalogDirectory : catalog.CatalogPath;
            var bundleId = string.IsNullOrWhiteSpace(entry.PrimaryBundleInternalId)
                ? entry.PrimaryBundleFileName
                : entry.PrimaryBundleInternalId;
            var path = AddressablesCatalogDependencyResolver.TryResolveLocalBundlePath(catalog, bundleId, folderPath);
            return path != null && (UnityPlayerScope.IsSamePlayer(catalogSource, path)
                || UnityPlayerScope.MatchesReference(catalogSource, bundleId, path)) ? path : null;
        }

        private static void ProbeMultiSceneBundles(
            AssetsManager? assetsManager,
            string? folderPath,
            IReadOnlyList<ParsedAddressablesCatalog> catalogs,
            SceneMetadata metadata)
        {
            var addressablesScenesPerBundle = new Dictionary<string, int>(PathComparer);
            var existingBundleScenePaths = new HashSet<string>(
                metadata.BundleScenes.Select(static s => PlayerSceneKey(NormalizeScenePath(s.ScenePath), s.EntryOriginalPath)),
                StringComparer.OrdinalIgnoreCase);
            var multiSceneBundlesToProbe = new HashSet<string>(PathComparer);

            for (var c = 0; c < catalogs.Count; c++)
            {
                var cat = catalogs[c];
                if (cat?.SceneEntries == null) continue;
                for (var s = 0; s < cat.SceneEntries.Count; s++)
                {
                    var entry = cat.SceneEntries[s];
                    if (entry == null) continue;
                    var resolvedBundle = ResolveCatalogBundle(cat, entry, folderPath);

                    if (!string.IsNullOrEmpty(resolvedBundle) && File.Exists(resolvedBundle))
                    {
                        var normScene = NormalizeScenePath(!string.IsNullOrWhiteSpace(entry.InternalId) ? entry.InternalId : entry.PrimaryKey);
                        addressablesScenesPerBundle.TryGetValue(resolvedBundle, out var prevCount);
                        var nextCount = prevCount + 1;
                        addressablesScenesPerBundle[resolvedBundle] = nextCount;
                        if (nextCount > 1 && !existingBundleScenePaths.Contains(PlayerSceneKey(normScene, resolvedBundle)))
                        {
                            multiSceneBundlesToProbe.Add(resolvedBundle);
                        }
                    }
                }
            }

            if (multiSceneBundlesToProbe.Count > 0)
            {
                ProbeHeaders(assetsManager, multiSceneBundlesToProbe, metadata);
            }
        }

        private static void CollectUnityContainers(SceneSourceIndex sources, SceneMetadata metadata)
        {
            foreach (var kvp in sources.BundleContainerFilesByPath)
            {
                var scenePath = kvp.Value.ScenePath;
                var displayName = BuildSettings.ExtractSceneDisplayName(scenePath);
                metadata.BundleScenes.Add(new IndexedSceneRecord
                {
                    Name = string.IsNullOrWhiteSpace(displayName) ? kvp.Value.SerializedFileName : displayName,
                    ScenePath = scenePath,
                    BuildIndex = -1,
                    EntrySerializedFileName = kvp.Value.SerializedFileName,
                    EntryOriginalPath = kvp.Value.OriginalPath,
                    ContainerKey = scenePath,
                    SourceKind = "AssetBundle"
                });
            }
        }

        private static void DeduplicateExternals(SceneMetadata metadata, SceneDiscoveryResult result)
        {
            var seenExternalKeys = new HashSet<string>(PathComparer);
            for (var i = 0; i < metadata.Externals.Count; i++)
            {
                var ext = metadata.Externals[i];
                if (ext == null)
                {
                    continue;
                }

                var dedupKey = $"{ext.SourceSerializedFileName}\u001f{ext.SourceOriginalPath}\u001f{ext.ExternalIndex.ToString(CultureInfo.InvariantCulture)}";
                if (seenExternalKeys.Add(dedupKey))
                {
                    result.Externals.Add(ext);
                }
            }
        }

        internal static void DiscoverAndPersistScenesAndExternals(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager? assetsManager,
            string folderPath,
            string signature,
            IReadOnlyList<AssetHandle>? handles = null)
        {
            _ = TryDiscoverAndPersistScenesAndExternals(
                sqliteCache,
                assetsManager,
                folderPath,
                signature,
                handles,
                incrementalReindexedPaths: null);
        }

        internal static bool TryDiscoverAndPersistScenesAndExternals(
            SQLiteProjectIndexCache sqliteCache,
            AssetsManager? assetsManager,
            string folderPath,
            string signature,
            IReadOnlyList<AssetHandle>? handles = null,
            IReadOnlySet<string>? incrementalReindexedPaths = null)
        {
            if (sqliteCache == null || string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return true;
            }

            SceneIndexingMetadataCollector? collector = null;
            if (assetsManager != null)
            {
                SceneMetadataCollectors.TryGetValue(assetsManager, out collector);
            }

            if (incrementalReindexedPaths != null && incrementalReindexedPaths.Count == 0)
            {
                collector?.Clear();
                return true;
            }

            var reindexedBuilds = new HashSet<string>(PathComparer);
            if (incrementalReindexedPaths != null && collector != null)
            {
                var bsMappings = new List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>();
                collector.CopyTo(
                    new List<SourceFileExternalRecord>(),
                    new List<IndexedSceneRecord>(),
                    new List<IndexedSceneRecord>(),
                    bsMappings);
                for (var i = 0; i < bsMappings.Count; i++)
                {
                    if (IsPathInSet(bsMappings[i].SourceOriginalPath, incrementalReindexedPaths))
                    {
                        reindexedBuilds.Add(BuildDirectory(bsMappings[i].SourceOriginalPath));
                    }
                }
            }

            var discovered = DiscoverScenesAndExternals(assetsManager, folderPath, handles);
            var succeeded = true;

            if (incrementalReindexedPaths == null)
            {
                if (discovered.Externals.Count > 0)
                {
                    succeeded &= sqliteCache.SaveSourceFileExternals(folderPath, signature, discovered.Externals, replaceExisting: true);
                }

                if (discovered.Scenes.Count > 0)
                {
                    succeeded &= sqliteCache.SaveScenes(folderPath, signature, discovered.Scenes, replaceExisting: true);
                }
            }
            else
            {
                var externalsToSave = new List<SourceFileExternalRecord>();
                for (var i = 0; i < discovered.Externals.Count; i++)
                {
                    var ext = discovered.Externals[i];
                    if (ext != null && IsPathInSet(ext.SourceOriginalPath, incrementalReindexedPaths))
                    {
                        externalsToSave.Add(ext);
                    }
                }

                if (externalsToSave.Count > 0)
                {
                    succeeded &= sqliteCache.SaveSourceFileExternals(folderPath, signature, externalsToSave, replaceExisting: false);
                }

                var reindexedScenes = new List<IndexedSceneRecord>();
                for (var i = 0; i < discovered.Scenes.Count; i++)
                {
                    var scene = discovered.Scenes[i];
                    if (scene == null)
                    {
                        continue;
                    }

                    if (IsPathInSet(scene.EntryOriginalPath, incrementalReindexedPaths)
                        || (string.Equals(scene.SourceKind, "BuildSettings", StringComparison.OrdinalIgnoreCase)
                            && reindexedBuilds.Contains(BuildDirectory(scene.EntryOriginalPath))))
                    {
                        reindexedScenes.Add(new IndexedSceneRecord
                        {
                            SceneId = 0,
                            Name = scene.Name,
                            ScenePath = scene.ScenePath,
                            BuildIndex = scene.BuildIndex,
                            EntrySourceFileId = scene.EntrySourceFileId,
                            EntrySerializedFileName = scene.EntrySerializedFileName,
                            EntryOriginalPath = scene.EntryOriginalPath,
                            ContainerKey = scene.ContainerKey,
                            SourceKind = scene.SourceKind,
                            GameObjectCount = scene.GameObjectCount,
                            RendererCount = scene.RendererCount
                        });
                    }
                }

                if (reindexedScenes.Count > 0)
                {
                    var existingScenes = sqliteCache.GetIndexedScenes(folderPath, signature);
                    var mergedScenes = MergeIncrementalScenes(
                        existingScenes,
                        reindexedScenes,
                        incrementalReindexedPaths,
                        reindexedBuilds);
                    succeeded &= sqliteCache.SaveScenes(folderPath, signature, mergedScenes, replaceExisting: true);
                }
            }

            if (succeeded)
            {
                collector?.Clear();
            }

            return succeeded;
        }

        private static string BuildDirectory(string? path) =>
            UnityPlayerScope.GetDataDirectory(path) ?? NormalizeSceneStatsPath(Path.GetDirectoryName(path));

        private static List<IndexedSceneRecord> MergeIncrementalScenes(
            IReadOnlyList<IndexedSceneRecord> existingScenes,
            IReadOnlyList<IndexedSceneRecord> reindexedScenes,
            IReadOnlySet<string> reindexedPaths,
            IReadOnlySet<string> reindexedBuilds)
        {
            var supersededPathAndOrig = new HashSet<string>(PathComparer);
            var supersededPathContainerKind = new HashSet<string>(PathComparer);

            for (var i = 0; i < reindexedScenes.Count; i++)
            {
                var s = reindexedScenes[i];
                var normScene = NormalizeScenePath(s.ScenePath);
                if (normScene.Length > 0 && !string.IsNullOrWhiteSpace(s.EntryOriginalPath))
                {
                    supersededPathAndOrig.Add($"{normScene}\u001f{NormalizeSceneStatsPath(s.EntryOriginalPath)}");
                }
                if (normScene.Length > 0 && !string.IsNullOrWhiteSpace(s.ContainerKey))
                {
                    supersededPathContainerKind.Add(PlayerSceneKey($"{normScene}\u001f{s.ContainerKey}\u001f{s.SourceKind}", s.EntryOriginalPath));
                }
            }

            var merged = new List<IndexedSceneRecord>(existingScenes.Count + reindexedScenes.Count);
            for (var i = 0; i < existingScenes.Count; i++)
            {
                var existing = existingScenes[i];
                if (existing == null)
                {
                    continue;
                }

                if (IsPathInSet(existing.EntryOriginalPath, reindexedPaths))
                {
                    continue;
                }

                var normScene = NormalizeScenePath(existing.ScenePath);
                if (normScene.Length > 0
                    && !string.IsNullOrWhiteSpace(existing.EntryOriginalPath)
                    && supersededPathAndOrig.Contains($"{normScene}\u001f{NormalizeSceneStatsPath(existing.EntryOriginalPath)}"))
                {
                    continue;
                }

                if (normScene.Length > 0
                    && !string.IsNullOrWhiteSpace(existing.ContainerKey)
                    && supersededPathContainerKind.Contains(PlayerSceneKey($"{normScene}\u001f{existing.ContainerKey}\u001f{existing.SourceKind}", existing.EntryOriginalPath)))
                {
                    continue;
                }

                if (string.Equals(existing.SourceKind, "BuildSettings", StringComparison.OrdinalIgnoreCase)
                    && reindexedBuilds.Contains(BuildDirectory(existing.EntryOriginalPath)))
                {
                    continue;
                }

                merged.Add(existing);
            }

            for (var i = 0; i < reindexedScenes.Count; i++)
            {
                merged.Add(reindexedScenes[i]);
            }

            return merged;
        }

        private static bool IsPathInSet(string? path, IReadOnlySet<string> pathSet)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            if (pathSet.Contains(path))
            {
                return true;
            }

            try
            {
                return pathSet.Contains(Path.GetFullPath(path));
            }
            catch
            {
                return false;
            }
        }
    }
}

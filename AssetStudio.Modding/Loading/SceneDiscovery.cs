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

            if (metadata.BuildSettingsMappings.Count == 0 && sources.BuildSettingsFilesToProbe.Count > 0)
            {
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
            var path = !string.IsNullOrWhiteSpace(entry.PrimaryBundleInternalId)
                ? AddressablesCatalogDependencyResolver.TryResolveLocalBundlePath(catalog, entry.PrimaryBundleInternalId, folderPath)
                : null;
            if (string.IsNullOrEmpty(path) && !string.IsNullOrWhiteSpace(entry.PrimaryBundleFileName))
            {
                path = AddressablesCatalogDependencyResolver.TryResolveLocalBundlePath(catalog, entry.PrimaryBundleFileName, folderPath);
            }
            return path;
        }

        private static void ProbeMultiSceneBundles(
            AssetsManager? assetsManager,
            string? folderPath,
            IReadOnlyList<ParsedAddressablesCatalog> catalogs,
            SceneMetadata metadata)
        {
            var addressablesScenesPerBundle = new Dictionary<string, int>(PathComparer);
            var existingBundleScenePaths = new HashSet<string>(
                metadata.BundleScenes.Select(static s => NormalizeScenePath(s.ScenePath)).Where(static p => p.Length > 0),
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
                        if (nextCount > 1 && !existingBundleScenePaths.Contains(normScene))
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
                var scenePath = kvp.Key;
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
            if (sqliteCache == null || string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return;
            }

            var discovered = DiscoverScenesAndExternals(assetsManager, folderPath, handles);
            if (discovered.Externals.Count > 0)
            {
                sqliteCache.SaveSourceFileExternals(folderPath, signature, discovered.Externals, replaceExisting: true);
            }

            if (discovered.Scenes.Count > 0)
            {
                sqliteCache.SaveScenes(folderPath, signature, discovered.Scenes, replaceExisting: true);
            }

            if (assetsManager != null && SceneMetadataCollectors.TryGetValue(assetsManager, out var collector))
            {
                collector.Clear();
            }
        }
    }
}

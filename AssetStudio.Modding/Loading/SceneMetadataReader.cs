using System;
using System.Collections.Generic;
using System.IO;
using static AssetStudio.Modding.SceneDiscoveryRules;
using SceneIndexingMetadataCollector = AssetStudio.Modding.ProjectLoadingService.SceneIndexingMetadataCollector;

namespace AssetStudio.Modding
{
    internal static class SceneMetadataReader
    {
        internal static void RecordFromLazyIndexedSerializedFile(
            SerializedFile sf,
            AssetBundle? bundle,
            BuildSettings? buildSettings,
            bool hasGameObjects,
            SceneIndexingMetadataCollector collector)
        {
            if (sf == null || collector == null)
            {
                return;
            }

            var origPath = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : (sf.fullName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(origPath))
            {
                return;
            }

            List<SourceFileExternalRecord>? externals = null;
            if (sf.m_Externals != null && sf.m_Externals.Count > 0)
            {
                externals = new List<SourceFileExternalRecord>(sf.m_Externals.Count);
                RecordSerializedFileExternals(sf, origPath, externals);
            }

            List<IndexedSceneRecord>? bundleScenes = null;
            if (bundle != null
                && ((bundle.m_Container != null && bundle.m_Container.Length > 0)
                    || (bundle.m_SceneHashes != null && bundle.m_SceneHashes.Length > 0)))
            {
                bundleScenes = new List<IndexedSceneRecord>();
                ExtractAssetBundleUnityScenes(bundle, sf.fileName, origPath, bundleScenes);
            }

            List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>? buildSettingsMappings = null;
            if (buildSettings != null)
            {
                buildSettingsMappings = new List<(string, int, string, string)>();
                CollectBuildSettings(buildSettings, origPath, buildSettingsMappings);
            }

            var candidate = IdentifyScene(sf.fileName, origPath, hasGameObjects, HasRenderSettingsObject(sf));
            List<IndexedSceneRecord>? heuristicScenes = candidate == null ? null : new(1) { candidate };

            if ((externals != null && externals.Count > 0)
                || (bundleScenes != null && bundleScenes.Count > 0)
                || (heuristicScenes != null && heuristicScenes.Count > 0)
                || (buildSettingsMappings != null && buildSettingsMappings.Count > 0))
            {
                collector.AppendFile(origPath, externals, bundleScenes, heuristicScenes, buildSettingsMappings);
            }
        }

        /// <summary>
        /// Reads ONLY <see cref="SerializedFile"/> headers (<c>m_Externals</c>) plus tiny <see cref="BuildSettings"/>
        /// and <see cref="AssetBundle"/> objects (zero full-object deserialization, skipping <c>.resS</c> payloads)
        /// so scene metadata and cross-file dependencies persist into Schema v16 without bloating memory.
        /// </summary>
        internal static void TryCollectHeaderExternalsAndScenesFromFile(
            string filePath,
            DecompressedBundleCache? decompressionCache,
            string? specifyUnityVersion,
            SceneIndexingMetadataCollector collector)
        {
            if (collector == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return;
            }

            try
            {
                var externals = new List<SourceFileExternalRecord>();
                var bundleScenes = new List<IndexedSceneRecord>();
                var heuristicScenes = new List<IndexedSceneRecord>();
                var buildSettingsMappings = new List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)>();

                using var reader = AssetInputReader.Open(filePath);
                if (reader.FileType == FileType.AssetsFile)
                {
                    CollectFromSerializedFileHeader(
                        reader,
                        originalPath: filePath,
                        specifyUnityVersion: specifyUnityVersion,
                        externals: externals,
                        bundleScenes: bundleScenes,
                        heuristicScenes: heuristicScenes,
                        buildSettingsMappings: buildSettingsMappings);
                }
                else if (reader.FileType == FileType.BundleFile)
                {
                    using var bundleFile = new BundleFile(
                        reader,
                        decompressionCache,
                        allowParallelDecompression: false,
                        lowMemoryThresholdOverride: null,
                        serializedFilesOnly: true,
                        lazyBlockDecompression: decompressionCache == null);

                    CollectFromBundleNodes(bundleFile);

                    // Further bundles stored back to back in the same file belong to the same source file.
                    foreach (var segment in BundleFile.FindFollowingSegments(reader.BaseStream, bundleFile))
                    {
                        using var segmentReader = BundleFile.OpenSegmentReader(reader, segment);
                        if (segmentReader.FileType != FileType.BundleFile)
                        {
                            break;
                        }

                        using var segmentBundle = new BundleFile(
                            segmentReader,
                            decompressionCache: null,
                            allowParallelDecompression: false,
                            lowMemoryThresholdOverride: null,
                            serializedFilesOnly: true,
                            lazyBlockDecompression: true);
                        CollectFromBundleNodes(segmentBundle);
                    }
                }
                else
                {
                    return;
                }

                if (externals.Count > 0 || bundleScenes.Count > 0 || heuristicScenes.Count > 0 || buildSettingsMappings.Count > 0)
                {
                    collector.RecordFile(filePath, externals, bundleScenes, heuristicScenes, buildSettingsMappings);
                }

                void CollectFromBundleNodes(BundleFile bundle)
                {
                    if (bundle.fileList != null)
                    {
                        for (var i = 0; i < bundle.fileList.Length; i++)
                        {
                            var streamFile = bundle.fileList[i];
                            if (streamFile?.stream == null || string.IsNullOrWhiteSpace(streamFile.path))
                            {
                                continue;
                            }

                            var leaf = SQLiteProjectIndexCache.NormalizeExternalLeafName(streamFile.path);
                            if (leaf.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                                || leaf.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            try
                            {
                                streamFile.stream.Position = 0;
                                using var subReader = AssetInputReader.OpenOwned(streamFile.path, streamFile.stream);
                                if (subReader.FileType == FileType.AssetsFile)
                                {
                                    CollectFromSerializedFileHeader(
                                        subReader,
                                        originalPath: filePath,
                                        specifyUnityVersion: specifyUnityVersion,
                                        externals: externals,
                                        bundleScenes: bundleScenes,
                                        heuristicScenes: heuristicScenes,
                                        buildSettingsMappings: buildSettingsMappings);
                                }
                            }
                            catch
                            {
                                // Skip non-serialized or truncated bundle entries safely.
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Header scene/external metadata scan skipped '{Path.GetFileName(filePath)}': {ex.Message}");
            }
        }

        private static void CollectFromSerializedFileHeader(
            FileReader reader,
            string originalPath,
            string? specifyUnityVersion,
            List<SourceFileExternalRecord> externals,
            List<IndexedSceneRecord> bundleScenes,
            List<IndexedSceneRecord> heuristicScenes,
            List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> buildSettingsMappings)
        {
            reader.Position = 0;
            var sf = new SerializedFile(reader, null!)
            {
                originalPath = originalPath
            };

            if (sf.IsVersionStripped && !string.IsNullOrWhiteSpace(specifyUnityVersion))
            {
                sf.SetVersion(specifyUnityVersion);
            }

            RecordSerializedFileExternals(sf, originalPath, externals);

            var hasGameObjects = false;
            var hasRenderSettings = false;
            if (sf.m_Objects != null)
            {
                for (var i = 0; i < sf.m_Objects.Count; i++)
                {
                    var objInfo = sf.m_Objects[i];
                    if (objInfo == null)
                    {
                        continue;
                    }

                    if (objInfo.classID == (int)ClassIDType.GameObject || objInfo.classID == (int)ClassIDType.SceneAsset)
                    {
                        hasGameObjects = true;
                    }
                    else if (objInfo.classID == (int)ClassIDType.RenderSettings)
                    {
                        hasRenderSettings = true;
                    }
                    else if (objInfo.classID == (int)ClassIDType.BuildSettings)
                    {
                        try
                        {
                            var objReader = new ObjectReader(reader, sf, objInfo);
                            var bs = new BuildSettings(objReader);
                            CollectBuildSettings(bs, originalPath, buildSettingsMappings);
                        }
                        catch
                        {
                            // Malformed/truncated BuildSettings ignored safely.
                        }
                    }
                    else if (objInfo.classID == (int)ClassIDType.AssetBundle)
                    {
                        try
                        {
                            var objReader = new ObjectReader(reader, sf, objInfo);
                            var bundle = new AssetBundle(objReader);
                            ExtractAssetBundleUnityScenes(bundle, sf.fileName, originalPath, bundleScenes);
                        }
                        catch
                        {
                            // Malformed/truncated AssetBundle ignored safely.
                        }
                    }
                }
            }

            if (IdentifyScene(sf.fileName, originalPath, hasGameObjects, hasRenderSettings) is { } candidate)
            {
                heuristicScenes.Add(candidate);
            }
        }

        internal static void CollectFromLoadedSerializedFile(
            SerializedFile sf,
            List<SourceFileExternalRecord> externals,
            List<IndexedSceneRecord> bundleScenes,
            List<IndexedSceneRecord> heuristicScenes,
            List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> buildSettingsMappings)
        {
            var origPath = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : (sf.fullName ?? string.Empty);
            RecordSerializedFileExternals(sf, origPath, externals);

            var hasGameObjects = false;
            var hasRenderSettings = false;
            var objectsSnapshot = sf.SnapshotObjects();

            for (var i = 0; i < objectsSnapshot.Length; i++)
            {
                var obj = objectsSnapshot[i];
                switch (obj)
                {
                    case BuildSettings bs:
                        CollectBuildSettings(bs, origPath, buildSettingsMappings);
                        break;
                    case AssetBundle bundle:
                        ExtractAssetBundleUnityScenes(bundle, sf.fileName, origPath, bundleScenes);
                        break;
                    case GameObject:
                        hasGameObjects = true;
                        break;
                    default:
                        if (obj != null && obj.type == ClassIDType.RenderSettings)
                        {
                            hasRenderSettings = true;
                        }
                        break;
                }
            }

            if ((!hasGameObjects || !hasRenderSettings) && sf.m_Objects != null)
            {
                for (var i = 0; i < sf.m_Objects.Count; i++)
                {
                    var info = sf.m_Objects[i];
                    if (info == null)
                    {
                        continue;
                    }

                    if (info.classID == (int)ClassIDType.GameObject || info.classID == (int)ClassIDType.SceneAsset)
                    {
                        hasGameObjects = true;
                    }
                    else if (info.classID == (int)ClassIDType.RenderSettings)
                    {
                        hasRenderSettings = true;
                    }

                    if (hasGameObjects && hasRenderSettings)
                    {
                        break;
                    }
                }
            }

            if (IdentifyScene(sf.fileName, origPath, hasGameObjects, hasRenderSettings) is { } candidate)
            {
                heuristicScenes.Add(candidate);
            }
        }

        private static void RecordSerializedFileExternals(
            SerializedFile sf,
            string originalPath,
            List<SourceFileExternalRecord> externals)
        {
            if (sf?.m_Externals == null || sf.m_Externals.Count == 0)
            {
                return;
            }

            for (var i = 0; i < sf.m_Externals.Count; i++)
            {
                var ext = sf.m_Externals[i];
                if (ext == null)
                {
                    continue;
                }

                var extPath = ext.pathName ?? string.Empty;
                var extFile = !string.IsNullOrWhiteSpace(ext.fileName)
                    ? ext.fileName
                    : SQLiteProjectIndexCache.NormalizeExternalLeafName(extPath);
                if (string.IsNullOrWhiteSpace(extFile) && string.IsNullOrWhiteSpace(extPath))
                {
                    continue;
                }

                externals.Add(new SourceFileExternalRecord
                {
                    SourceSerializedFileName = sf.fileName ?? string.Empty,
                    SourceOriginalPath = originalPath,
                    ExternalIndex = i,
                    ExternalFileName = extFile,
                    ExternalPathName = extPath,
                    ExternalGuid = ext.guid == Guid.Empty ? string.Empty : ext.guid.ToString("N")
                });
            }
        }

        private static void ExtractAssetBundleUnityScenes(
            AssetBundle bundle,
            string serializedFileName,
            string originalPath,
            List<IndexedSceneRecord> bundleScenes)
        {
            if (bundle == null)
            {
                return;
            }

            var cabByNormalizedPath = new Dictionary<string, (string OriginalScenePath, string CabName)>(StringComparer.OrdinalIgnoreCase);
            var cabByLeafName = new Dictionary<string, (string OriginalScenePath, string CabName)>(StringComparer.OrdinalIgnoreCase);
            if (bundle.m_SceneHashes != null && bundle.m_SceneHashes.Length > 0)
            {
                for (var i = 0; i < bundle.m_SceneHashes.Length; i++)
                {
                    var (hashKey, cabName) = (bundle.m_SceneHashes[i].Key, bundle.m_SceneHashes[i].Value);
                    if (string.IsNullOrWhiteSpace(hashKey) || string.IsNullOrWhiteSpace(cabName))
                    {
                        continue;
                    }

                    var normHashKey = NormalizeScenePath(hashKey);
                    cabByNormalizedPath.TryAdd(normHashKey, (normHashKey, cabName));
                    var leaf = BuildSettings.ExtractSceneDisplayName(normHashKey);
                    if (!string.IsNullOrWhiteSpace(leaf))
                    {
                        cabByLeafName.TryAdd(leaf, (normHashKey, cabName));
                    }
                }
            }

            var addedScenePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (bundle.m_Container != null && bundle.m_Container.Length > 0)
            {
                for (var i = 0; i < bundle.m_Container.Length; i++)
                {
                    var key = bundle.m_Container[i].Key;
                    if (string.IsNullOrWhiteSpace(key) || !key.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var normalizedPath = NormalizeScenePath(key);
                    var displayName = BuildSettings.ExtractSceneDisplayName(normalizedPath);
                    var targetSfName = serializedFileName ?? string.Empty;
                    if (cabByNormalizedPath.TryGetValue(normalizedPath, out var exactMatch))
                    {
                        targetSfName = exactMatch.CabName;
                        if (exactMatch.OriginalScenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        {
                            normalizedPath = exactMatch.OriginalScenePath;
                            displayName = BuildSettings.ExtractSceneDisplayName(normalizedPath);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(displayName) && cabByLeafName.TryGetValue(displayName, out var leafMatch))
                    {
                        targetSfName = leafMatch.CabName;
                        if (leafMatch.OriginalScenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        {
                            normalizedPath = leafMatch.OriginalScenePath;
                            displayName = BuildSettings.ExtractSceneDisplayName(normalizedPath);
                        }
                    }

                    addedScenePaths.Add(normalizedPath);
                    bundleScenes.Add(new IndexedSceneRecord
                    {
                        Name = string.IsNullOrWhiteSpace(displayName) ? targetSfName : displayName,
                        ScenePath = normalizedPath,
                        BuildIndex = -1,
                        EntrySerializedFileName = targetSfName,
                        EntryOriginalPath = originalPath ?? string.Empty,
                        ContainerKey = key,
                        SourceKind = "AssetBundle"
                    });
                }
            }

            if (bundle.m_SceneHashes != null && bundle.m_SceneHashes.Length > 0)
            {
                for (var i = 0; i < bundle.m_SceneHashes.Length; i++)
                {
                    var (hashKey, cabName) = (bundle.m_SceneHashes[i].Key, bundle.m_SceneHashes[i].Value);
                    if (string.IsNullOrWhiteSpace(hashKey)
                        || string.IsNullOrWhiteSpace(cabName)
                        || !hashKey.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var normalizedPath = NormalizeScenePath(hashKey);
                    if (!addedScenePaths.Add(normalizedPath))
                    {
                        continue;
                    }

                    var displayName = BuildSettings.ExtractSceneDisplayName(normalizedPath);
                    bundleScenes.Add(new IndexedSceneRecord
                    {
                        Name = string.IsNullOrWhiteSpace(displayName) ? cabName : displayName,
                        ScenePath = normalizedPath,
                        BuildIndex = -1,
                        EntrySerializedFileName = cabName,
                        EntryOriginalPath = originalPath ?? string.Empty,
                        ContainerKey = hashKey,
                        SourceKind = "AssetBundle"
                    });
                }
            }
        }

        private static void CollectBuildSettings(
            BuildSettings settings,
            string originalPath,
            List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> mappings)
        {
            foreach (var (levelName, buildIdx, scenePath) in settings.GetLevelSceneMappings())
            {
                if (!string.IsNullOrWhiteSpace(scenePath))
                {
                    mappings.Add((levelName, buildIdx, scenePath, originalPath));
                }
            }
        }

        internal static IndexedSceneRecord? IdentifyScene(
            string? fileName, string originalPath, bool hasGameObjects, bool hasRenderSettings)
        {
            if (IsSharedAssetsCompanionName(fileName))
            {
                return null;
            }

            var level = hasGameObjects && IsFallbackSceneSourceName(fileName, originalPath);
            if (!level && !hasRenderSettings)
            {
                return null;
            }

            return new IndexedSceneRecord
            {
                Name = !string.IsNullOrWhiteSpace(fileName) ? fileName : Path.GetFileNameWithoutExtension(originalPath),
                ScenePath = fileName ?? string.Empty,
                BuildIndex = TryParseLevelBuildIndex(fileName),
                EntrySerializedFileName = fileName ?? string.Empty,
                EntryOriginalPath = originalPath,
                ContainerKey = string.Empty,
                SourceKind = level ? "Heuristic" : "SceneBundle"
            };
        }
    }
}

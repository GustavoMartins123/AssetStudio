using System;
using System.Collections.Generic;
using System.IO;
using static AssetStudio.Modding.SceneDiscoveryRules;
using SceneDiscoveryResult = AssetStudio.Modding.ProjectLoadingService.SceneDiscoveryResult;

namespace AssetStudio.Modding
{
    internal sealed class SceneSourceIndex
    {
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        private static readonly StringComparer OsPathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private sealed class FileOriginTupleComparer(StringComparer comparer)
            : IEqualityComparer<(string SerializedFileName, string OriginalPath)>
        {
            public bool Equals((string SerializedFileName, string OriginalPath) x, (string SerializedFileName, string OriginalPath) y) =>
                comparer.Equals(x.SerializedFileName, y.SerializedFileName)
                && comparer.Equals(x.OriginalPath, y.OriginalPath);

            public int GetHashCode((string SerializedFileName, string OriginalPath) obj) =>
                HashCode.Combine(
                    comparer.GetHashCode(obj.SerializedFileName ?? string.Empty),
                    comparer.GetHashCode(obj.OriginalPath ?? string.Empty));
        }

        internal readonly Dictionary<(string SerializedFileName, string OriginalPath), HashSet<string>> PresetNamesByFile = new(new FileOriginTupleComparer(OsPathComparer));

        private readonly Dictionary<string, (string SerializedFileName, string OriginalPath)?> sourceByFileName = new(OsPathComparer);
        internal readonly Dictionary<string, (string SerializedFileName, string OriginalPath)> SourceFilesWithGameObjects = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, (string SerializedFileName, string OriginalPath)> SourceFilesWithRenderSettings = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> BuildSettingsFilesToProbe = new(PathComparer);
        internal readonly Dictionary<string, (string ScenePath, string SerializedFileName, string OriginalPath)> BundleContainerFilesByPath = new(OsPathComparer);
        internal readonly Dictionary<string, (string SerializedFileName, string OriginalPath)> SourceByOriginalPath = new(PathComparer);
        internal readonly Dictionary<string, (string SerializedFileName, int Priority)> PrimaryFileByOriginalPath = new(PathComparer);

        private readonly Dictionary<string, (string SerializedFileName, int GameObjectCount, int RendererCount, bool HasRenderSettings, string OriginalPath, string BestGoName, int BestGoScore)> fileStatsByKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> uniqueStatsKeyBySfName = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> seenRawOrigPaths = new(PathComparer);

        private readonly Dictionary<string, (string SerializedFileName, int GameObjectCount, int RendererCount, bool HasRenderSettings, bool HasSceneAsset, string OriginalPath, string BestGoName, int BestGoScore, ulong BestGoPathRank)> indexStatsByKey = new(StringComparer.OrdinalIgnoreCase);

        internal void Collect(
            AssetsManager? assetsManager,
            IReadOnlyList<AssetHandle>? handles,
            SceneMetadata metadata,
            SceneDiscoveryResult result)
        {
            if (assetsManager != null)
            {
                CollectLoadedFiles(assetsManager, metadata);
            }

            if (handles != null)
            {
                CollectHandles(handles);
            }
            else if (assetsManager?.ProjectIndex?.Count > 0)
            {
                CollectArena(assetsManager.ProjectIndex.Arena);
            }

            MergeIndexStats();
            PublishStats(result);
        }

        private void CollectLoadedFiles(AssetsManager assetsManager, SceneMetadata metadata)
        {
            var loadedFileStats = new Dictionary<string, (string SerializedFileName, int GameObjectCount, int RendererCount, bool HasRenderSettings, string OriginalPath)>(StringComparer.OrdinalIgnoreCase);

            var loadedSnapshot = assetsManager.SnapshotAssetsFiles();

            for (var i = 0; i < loadedSnapshot.Length; i++)
            {
                var sf = loadedSnapshot[i];
                if (sf == null)
                {
                    continue;
                }

                metadata.ReadLoadedFile(sf);

                if (!string.IsNullOrWhiteSpace(sf.fileName))
                {
                    var (goCount, rendererCount, hasRs) = CountSceneObjectsInSerializedFile(sf);
                    var orig = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : (sf.fullName ?? string.Empty);
                    var statsKey = BuildSceneFileStatsKey(sf.fileName, orig);
                    loadedFileStats[statsKey] = (sf.fileName, goCount, rendererCount, hasRs, orig);

                    if (!hasRs && rendererCount > 0)
                    {
                        var objs = sf.SnapshotObjects();

                        for (var o = 0; o < objs.Length; o++)
                        {
                            if (objs[o] is MonoBehaviour mb && (mb.m_GameObject == null || mb.m_GameObject.IsNull))
                            {
                                RecordCandidatePresetMonoBehaviourName(sf.fileName, orig, mb.m_Name);
                            }
                        }
                    }
                }
            }

            foreach (var kvp in loadedFileStats)
            {
                var sfName = kvp.Value.SerializedFileName;
                var origPath = kvp.Value.OriginalPath;
                fileStatsByKey[kvp.Key] = (sfName, kvp.Value.GameObjectCount, kvp.Value.RendererCount, kvp.Value.HasRenderSettings, origPath, string.Empty, 0);
                RecordSourceOrigin(sfName, origPath);

                UpdateScenePrimaryForOrigPath(origPath, sfName, kvp.Value.GameObjectCount, kvp.Value.HasRenderSettings);
                if (kvp.Value.HasRenderSettings && !IsSharedAssetsCompanionName(sfName))
                {
                    SourceFilesWithRenderSettings.TryAdd(kvp.Key, (sfName, origPath));
                }
                if (kvp.Value.GameObjectCount > 0)
                {
                    SourceFilesWithGameObjects.TryAdd(kvp.Key, (sfName, origPath));
                }
            }
        }

        private void RecordCandidatePresetMonoBehaviourName(string? sfName, string originalPath, string? mbName)
        {
            if (string.IsNullOrWhiteSpace(sfName)
                || string.IsNullOrWhiteSpace(mbName)
                || mbName.Length < 7
                || mbName.StartsWith("Unnamed_", StringComparison.OrdinalIgnoreCase)
                || mbName.IndexOf('_') < 0)
            {
                return;
            }

            if (!PresetNamesByFile.TryGetValue((sfName, originalPath), out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                PresetNamesByFile[(sfName, originalPath)] = set;
            }

            set.Add(mbName);
        }

        internal bool TryGetFileStats(
            string? sfName,
            string? origPath,
            out (string SerializedFileName, int GameObjectCount, int RendererCount, bool HasRenderSettings, string OriginalPath, string BestGoName, int BestGoScore) stats)
        {
            stats = default;
            if (string.IsNullOrWhiteSpace(sfName))
            {
                return false;
            }

            var trimmedSf = sfName.Trim();
            if (!string.IsNullOrWhiteSpace(origPath))
            {
                var compositeKey = BuildSceneFileStatsKey(trimmedSf, origPath);
                if (fileStatsByKey.TryGetValue(compositeKey, out stats))
                    return true;
                if (UnityPlayerScope.GetDataDirectory(origPath) != null)
                    return false;
            }

            if (fileStatsByKey.TryGetValue(trimmedSf, out stats))
            {
                return true;
            }

            if (uniqueStatsKeyBySfName.TryGetValue(trimmedSf, out var uniqueKey)
                && fileStatsByKey.TryGetValue(uniqueKey, out stats))
            {
                return true;
            }

            return false;
        }

        private void UpdateScenePrimaryForOrigPath(string origPath, string sfName, int goCount, bool hasRenderSettings)
        {
            if (string.IsNullOrWhiteSpace(origPath) || string.IsNullOrWhiteSpace(sfName))
            {
                return;
            }

            var isShared = IsSharedAssetsCompanionName(sfName);
            var priority = (hasRenderSettings && !isShared) ? 4
                : (goCount > 0 && !isShared) ? 3
                : hasRenderSettings ? 2
                : goCount > 0 ? 1
                : 0;
            var normalizedOrig = SafeNormalizePath(origPath);
            if (!PrimaryFileByOriginalPath.TryGetValue(normalizedOrig, out var existing) || priority > existing.Priority)
            {
                PrimaryFileByOriginalPath[normalizedOrig] = (sfName, priority);
            }
        }

        internal bool TryGetBuildSource(string name, string source, out (string SerializedFileName, string OriginalPath) target)
        {
            if (sourceByFileName.TryGetValue(PlayerSceneKey(name, source), out var match) && match.HasValue)
            {
                target = match.Value;
                return true;
            }
            target = default;
            return false;
        }

        private void RecordSourceOrigin(string sfName, string origPath)
        {
            if (sfName.Length == 0)
                return;

            var key = PlayerSceneKey(sfName, origPath);
            if (!sourceByFileName.TryAdd(key, (sfName, origPath))
                && sourceByFileName[key] is { } existing && !PathComparer.Equals(existing.OriginalPath, origPath))
                sourceByFileName[key] = null;

            if (origPath.Length > 0 && seenRawOrigPaths.Add(origPath))
                SourceByOriginalPath.TryAdd(SafeNormalizePath(origPath), (sfName, origPath));
        }

        private void AccumulateIndexStats(
            string sfName,
            string origPath,
            int goCount,
            int rendererCount,
            bool hasRenderSettings,
            bool hasSceneAsset,
            string? bestGoName,
            int bestGoScore,
            ulong bestGoPathRank)
        {
            if (string.IsNullOrEmpty(sfName))
            {
                return;
            }

            var orig = origPath ?? string.Empty;
            var statsKey = BuildSceneFileStatsKey(sfName, orig);
            if (indexStatsByKey.TryGetValue(statsKey, out var prev))
            {
                var totalGo = prev.GameObjectCount + goCount;
                var totalRend = prev.RendererCount + rendererCount;
                var totalRs = prev.HasRenderSettings || hasRenderSettings;
                var totalSceneAsset = prev.HasSceneAsset || hasSceneAsset;
                var takeNewBest = bestGoScore > prev.BestGoScore
                    || (bestGoScore == prev.BestGoScore && bestGoScore > 0 && bestGoPathRank < prev.BestGoPathRank);
                var bestName = takeNewBest ? (bestGoName ?? string.Empty) : prev.BestGoName;
                var bestScore = takeNewBest ? bestGoScore : prev.BestGoScore;
                var bestRank = takeNewBest ? bestGoPathRank : prev.BestGoPathRank;
                var bestOrig = !string.IsNullOrEmpty(prev.OriginalPath) ? prev.OriginalPath : orig;
                indexStatsByKey[statsKey] = (sfName, totalGo, totalRend, totalRs, totalSceneAsset, bestOrig, bestName, bestScore, bestRank);
            }
            else
            {
                indexStatsByKey[statsKey] = (sfName, goCount, rendererCount, hasRenderSettings, hasSceneAsset, orig, bestGoName ?? string.Empty, bestGoScore, bestGoPathRank);
            }
        }

        private void CollectHandles(IReadOnlyList<AssetHandle> handles)
        {
            string? lastSfName = null;
            string? lastOrigPath = null;
            var runGoCount = 0;
            var runRendererCount = 0;
            var runHasRenderSettings = false;
            var runHasSceneAsset = false;
            string? runBestGoName = null;
            var runBestGoScore = 0;
            var runBestGoPathRank = ulong.MaxValue;

            void FlushCurrentSfRun()
            {
                // A missing source has no stats key. Its counters must still be reset before the next file.
                AccumulateIndexStats(
                    lastSfName ?? string.Empty,
                    lastOrigPath ?? string.Empty,
                    runGoCount,
                    runRendererCount,
                    runHasRenderSettings,
                    runHasSceneAsset,
                    runBestGoName,
                    runBestGoScore,
                    runBestGoPathRank);

                runGoCount = 0;
                runRendererCount = 0;
                runHasRenderSettings = false;
                runHasSceneAsset = false;
                runBestGoName = null;
                runBestGoScore = 0;
                runBestGoPathRank = ulong.MaxValue;
            }

            for (var i = 0; i < handles.Count; i++)
            {
                var h = handles[i];
                if (h == null)
                {
                    continue;
                }

                var sfName = h.SerializedFileName ?? string.Empty;
                var origPath = h.OriginalPath ?? string.Empty;
                if (!ReferenceEquals(sfName, lastSfName) || !ReferenceEquals(origPath, lastOrigPath))
                {
                    if (!string.Equals(sfName, lastSfName, StringComparison.OrdinalIgnoreCase)
                        || !PathComparer.Equals(origPath, lastOrigPath))
                    {
                        FlushCurrentSfRun();
                    }

                    lastSfName = sfName;
                    lastOrigPath = origPath;
                }

                var handleType = h.Type;
                if (handleType == ClassIDType.GameObject)
                {
                    runGoCount++;
                    if (ArenaOriginSceneStats.TryPromoteName(
                        h.PathID, ScoreSceneGameObjectName(h.Name), ref runBestGoScore, ref runBestGoPathRank))
                    {
                        runBestGoName = h.Name;
                    }
                }
                else if (ArenaOriginSceneStats.IsGeometryRenderer(handleType))
                {
                    runRendererCount++;
                }
                else if (handleType == ClassIDType.RenderSettings)
                {
                    runHasRenderSettings = true;
                }
                else if (handleType == ClassIDType.SceneAsset)
                {
                    runHasSceneAsset = true;
                }
                else if (handleType == ClassIDType.MonoBehaviour)
                {
                    RecordCandidatePresetMonoBehaviourName(sfName, origPath, h.Name);
                }
                else if (handleType == ClassIDType.BuildSettings && origPath.Length > 0 && !BuildSettingsFilesToProbe.Contains(origPath) && File.Exists(origPath))
                {
                    BuildSettingsFilesToProbe.Add(origPath);
                }

                var container = h.Container;
                if (container != null
                    && container.Length >= 6
                    && (container[container.Length - 1] == 'y' || container[container.Length - 1] == 'Y')
                    && container.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    var normalizedContainer = NormalizeScenePath(container);
                    BundleContainerFilesByPath.TryAdd(PlayerSceneKey(normalizedContainer, origPath), (normalizedContainer, sfName, origPath));
                }
            }

            FlushCurrentSfRun();
        }

        private void CollectArena(AssetIndexArena arena)
        {
            var originStats = arena.CollectOriginSceneStatsWithPaths(
                scoreGameObjectName: ScoreSceneGameObjectName,
                onCandidateMonoBehaviour: RecordCandidatePresetMonoBehaviourName,
                onUnityContainer: (container, sfName, origPath) =>
                {
                    var normalizedContainer = NormalizeScenePath(container);
                    BundleContainerFilesByPath.TryAdd(PlayerSceneKey(normalizedContainer, origPath), (normalizedContainer, sfName, origPath));
                });

            for (var i = 0; i < originStats.Count; i++)
            {
                var s = originStats[i];
                var sfName = s.SerializedFileName ?? string.Empty;
                var origPath = s.OriginalPath ?? string.Empty;

                if (s.HasBuildSettings && origPath.Length > 0 && !BuildSettingsFilesToProbe.Contains(origPath) && File.Exists(origPath))
                {
                    BuildSettingsFilesToProbe.Add(origPath);
                }

                AccumulateIndexStats(
                    sfName,
                    origPath,
                    s.GameObjectCount,
                    s.RendererCount,
                    s.HasRenderSettings,
                    s.HasSceneAsset,
                    s.BestGameObjectName,
                    s.BestGameObjectScore,
                    s.BestGameObjectPathRank);
            }
        }

        private void MergeIndexStats()
        {
            foreach (var kvp in indexStatsByKey)
            {
                var statsKey = kvp.Key;
                var idx = kvp.Value;
                RecordSourceOrigin(idx.SerializedFileName, idx.OriginalPath);
                if (fileStatsByKey.TryGetValue(statsKey, out var prev))
                {
                    // File was already counted from loadedFileStats; avoid double-counting by taking the max
                    // while still enriching RenderSettings, SceneAsset, and best GameObject display name.
                    var totalGo = Math.Max(prev.GameObjectCount, idx.GameObjectCount);
                    var totalRend = Math.Max(prev.RendererCount, idx.RendererCount);
                    var totalRs = prev.HasRenderSettings || idx.HasRenderSettings;
                    var bestName = idx.BestGoScore > prev.BestGoScore ? idx.BestGoName : prev.BestGoName;
                    var bestScore = Math.Max(prev.BestGoScore, idx.BestGoScore);
                    var bestOrig = !string.IsNullOrEmpty(prev.OriginalPath) ? prev.OriginalPath : idx.OriginalPath;
                    fileStatsByKey[statsKey] = (idx.SerializedFileName, totalGo, totalRend, totalRs, bestOrig, bestName, bestScore);
                    UpdateScenePrimaryForOrigPath(bestOrig, idx.SerializedFileName, totalGo, totalRs);
                    if (totalRs && !IsSharedAssetsCompanionName(idx.SerializedFileName))
                    {
                        SourceFilesWithRenderSettings.TryAdd(statsKey, (idx.SerializedFileName, bestOrig));
                    }
                    if (totalGo > 0 || idx.HasSceneAsset)
                    {
                        SourceFilesWithGameObjects.TryAdd(statsKey, (idx.SerializedFileName, bestOrig));
                    }
                }
                else
                {
                    fileStatsByKey[statsKey] = (idx.SerializedFileName, idx.GameObjectCount, idx.RendererCount, idx.HasRenderSettings, idx.OriginalPath, idx.BestGoName, idx.BestGoScore);
                    UpdateScenePrimaryForOrigPath(idx.OriginalPath, idx.SerializedFileName, idx.GameObjectCount, idx.HasRenderSettings);
                    if (idx.HasRenderSettings && !IsSharedAssetsCompanionName(idx.SerializedFileName))
                    {
                        SourceFilesWithRenderSettings.TryAdd(statsKey, (idx.SerializedFileName, idx.OriginalPath));
                    }
                    if (idx.GameObjectCount > 0 || idx.HasSceneAsset)
                    {
                        SourceFilesWithGameObjects.TryAdd(statsKey, (idx.SerializedFileName, idx.OriginalPath));
                    }
                }
            }
        }

        private void PublishStats(SceneDiscoveryResult result)
        {
            var statsCountBySfName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in fileStatsByKey)
            {
                statsCountBySfName.TryGetValue(kvp.Value.SerializedFileName, out var cnt);
                statsCountBySfName[kvp.Value.SerializedFileName] = cnt + 1;
            }

            foreach (var kvp in fileStatsByKey)
            {
                var stats = (kvp.Value.GameObjectCount, kvp.Value.RendererCount);
                result.SceneFileStats[kvp.Key] = stats;

                // Keep bare SerializedFileName lookup only when there is a single unique entry for that filename
                // (or when OriginalPath is empty, in which case kvp.Key is already the bare filename).
                if (statsCountBySfName.TryGetValue(kvp.Value.SerializedFileName, out var count)
                    && count == 1
                    && !string.Equals(kvp.Key, kvp.Value.SerializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    result.SceneFileStats[kvp.Value.SerializedFileName] = stats;
                    uniqueStatsKeyBySfName[kvp.Value.SerializedFileName] = kvp.Key;
                }
            }
        }
    }
}

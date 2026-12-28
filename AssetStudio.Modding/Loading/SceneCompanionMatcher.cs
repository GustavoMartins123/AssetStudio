using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Modding.SceneDiscoveryRules;
using SceneDiscoveryResult = AssetStudio.Modding.ProjectLoadingService.SceneDiscoveryResult;

namespace AssetStudio.Modding
{
    internal static class SceneCompanionMatcher
    {
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        internal static void Match(
            SceneSourceIndex sources, HashSet<string> coveredFileNames, SceneDiscoveryResult result)
        {
            if (result.Scenes.Count == 0 || sources.PresetNamesByFile.Count == 0)
            {
                return;
            }

            var scenesByStageStem = new Dictionary<string, List<(string SerializedFileName, string OriginalPath)>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < result.Scenes.Count; i++)
            {
                var scene = result.Scenes[i];
                if (string.IsNullOrWhiteSpace(scene.EntrySerializedFileName))
                {
                    continue;
                }

                var bestGo = sources.TryGetFileStats(scene.EntrySerializedFileName, scene.EntryOriginalPath, out var st) ? st.BestGoName : null;
                var stem = ExtractSceneStageStem(scene.Name, bestGo);
                if (stem.Length < 6)
                {
                    continue;
                }

                if (!scenesByStageStem.TryGetValue(stem, out var sfList))
                {
                    sfList = new List<(string, string)>(1);
                    scenesByStageStem[stem] = sfList;
                }

                var sceneEntryOrig = scene.EntryOriginalPath ?? string.Empty;
                if (!sfList.Any(x => string.Equals(x.SerializedFileName, scene.EntrySerializedFileName, StringComparison.OrdinalIgnoreCase)
                    && PathComparer.Equals(x.OriginalPath, sceneEntryOrig)))
                {
                    sfList.Add((scene.EntrySerializedFileName, sceneEntryOrig));
                }
            }

            if (scenesByStageStem.Count == 0)
            {
                return;
            }

            var matchedCountPerStemInComp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var ((compSfName, compPath), mbNames) in sources.PresetNamesByFile)
            {
                if (IsSharedAssetsCompanionName(compSfName)
                    || coveredFileNames.Contains(BuildSceneFileStatsKey(compSfName, compPath))
                    || !sources.TryGetFileStats(compSfName, compPath, out var compStats)
                    || compStats.HasRenderSettings
                    || compStats.RendererCount <= 0)
                {
                    continue;
                }

                matchedCountPerStemInComp.Clear();
                foreach (var mbName in mbNames)
                {
                    for (var u = 6; u < mbName.Length - 1; u++)
                    {
                        if (mbName[u] != '_')
                        {
                            continue;
                        }

                        var candidateStem = mbName.Substring(0, u);
                        if (scenesByStageStem.ContainsKey(candidateStem))
                        {
                            matchedCountPerStemInComp.TryGetValue(candidateStem, out var prevCnt);
                            matchedCountPerStemInComp[candidateStem] = prevCnt + 1;
                        }
                    }
                }

                foreach (var (matchedStem, presetCount) in matchedCountPerStemInComp)
                {
                    var estGo = Math.Max(1, compStats.GameObjectCount / Math.Max(1, presetCount));
                    var estRend = Math.Max(1, compStats.RendererCount / Math.Max(1, presetCount));

                    foreach (var (sceneSfName, sceneOrigPath) in scenesByStageStem[matchedStem])
                    {
                        if (!UnityPlayerScope.IsSamePlayer(sceneOrigPath, compPath)
                            || string.Equals(sceneSfName, compSfName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var key = PlayerSceneKey(sceneSfName, sceneOrigPath);
                        if (!result.CompanionStageFilesBySceneSf.TryGetValue(key, out var compList))
                        {
                            compList = new List<(string, string)>();
                            result.CompanionStageFilesBySceneSf[key] = compList;
                        }

                        if (!compList.Any(x => string.Equals(x.SerializedFileName, compSfName, StringComparison.OrdinalIgnoreCase)
                            && PathComparer.Equals(x.OriginalPath, compPath)))
                        {
                            compList.Add((compSfName, compStats.OriginalPath));
                            AddCounts(result, sceneSfName, sceneOrigPath, estGo, estRend);
                        }
                    }
                }
            }
        }

        private static void AddCounts(
            SceneDiscoveryResult result, string sceneSfName, string sceneOrigPath, int estGo, int estRend)
        {
            var compositeSceneKey = BuildSceneFileStatsKey(sceneSfName, sceneOrigPath);
            if (!string.IsNullOrEmpty(compositeSceneKey)
                && result.SceneFileStats.TryGetValue(compositeSceneKey, out var curCompositeStats))
            {
                result.SceneFileStats[compositeSceneKey] = (
                    Math.Max(0, curCompositeStats.GameObjectCount) + estGo,
                    Math.Max(0, curCompositeStats.RendererCount) + estRend);
            }

            if (result.SceneFileStats.TryGetValue(sceneSfName, out var curSceneStats))
            {
                if (!string.Equals(compositeSceneKey, sceneSfName, StringComparison.OrdinalIgnoreCase))
                {
                    result.SceneFileStats[sceneSfName] = (
                        Math.Max(0, curSceneStats.GameObjectCount) + estGo,
                        Math.Max(0, curSceneStats.RendererCount) + estRend);
                }
            }
        }
    }
}

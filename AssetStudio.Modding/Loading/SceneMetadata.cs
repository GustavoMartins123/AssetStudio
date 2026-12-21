using System.Collections.Generic;
using SceneIndexingMetadataCollector = AssetStudio.Modding.ProjectLoadingService.SceneIndexingMetadataCollector;

namespace AssetStudio.Modding
{
    internal sealed class SceneMetadata
    {
        internal readonly List<SourceFileExternalRecord> Externals = new();
        internal readonly List<IndexedSceneRecord> BundleScenes = new();
        internal readonly List<IndexedSceneRecord> HeuristicScenes = new();
        internal readonly List<(string LevelFileName, int BuildIndex, string ScenePath, string SourceOriginalPath)> BuildSettingsMappings = new();

        internal void Append(SceneIndexingMetadataCollector? collector) =>
            collector?.CopyTo(Externals, BundleScenes, HeuristicScenes, BuildSettingsMappings);

        internal void ReadLoadedFile(SerializedFile file) =>
            SceneMetadataReader.CollectFromLoadedSerializedFile(
                file, Externals, BundleScenes, HeuristicScenes, BuildSettingsMappings);
    }
}

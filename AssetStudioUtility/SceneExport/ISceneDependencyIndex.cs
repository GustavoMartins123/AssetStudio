using System.Collections.Generic;

namespace AssetStudio;

public interface ISceneDependencyIndex
{
    List<string> GetTransitiveExternalFileNames(string folderPath, string signature, IEnumerable<string> seedSourceFiles, int maxDepth);
    Dictionary<string, string> GetSourceFilePathsByNames(string folderPath, string signature, IEnumerable<string> serializedFileNames);
}

public interface IScopedSceneDependencyIndex : ISceneDependencyIndex
{
    ISceneDependencyIndex ForSource(string sourcePath);
}

internal static class SceneDependencyScope
{
    public static string Origin(SerializedFile file) =>
        string.IsNullOrWhiteSpace(file.originalPath) ? file.fullName ?? string.Empty : file.originalPath;

    public static void ValidateSeeds(IReadOnlyList<SerializedFile> files, string origin)
    {
        for (int i = 1; i < files.Count; i++)
        {
            if (!UnityPlayerScope.IsSamePlayer(origin, Origin(files[i])))
                throw new System.IO.InvalidDataException("Scene entry files belong to different Unity players.");
        }
    }
}

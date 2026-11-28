using System.Collections.Generic;

namespace AssetStudio;

public interface ISceneDependencyIndex
{
    List<string> GetTransitiveExternalFileNames(string folderPath, string signature, IEnumerable<string> seedSourceFiles, int maxDepth);
    Dictionary<string, string> GetSourceFilePathsByNames(string folderPath, string signature, IEnumerable<string> serializedFileNames);
}

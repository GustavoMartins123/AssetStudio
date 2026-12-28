using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services;

public sealed class SceneGlbExportService : SceneGlbExporter
{
    protected override SceneScriptSpawnAnalysisResult AnalyzeScriptSpawns(
        IReadOnlyList<GameObject> roots, SceneScriptSpawnAnalysisOptions options, CancellationToken token) =>
        new SceneScriptSpawnAnalyzer().AnalyzeScene(roots, options, token);

    public static List<GameObject> CollectRootGameObjectsFromSceneNode(GameObjectNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        var roots = new List<GameObject>();
        var seen = new HashSet<GameObject>();

        if (node.GameObject != null)
        {
            roots.Add(node.GameObject);
            return roots;
        }

        foreach (var child in node.Children)
        {
            if (child.GameObject != null && seen.Add(child.GameObject))
            {
                roots.Add(child.GameObject);
            }
        }

        return roots;
    }

    public static GameObjectNode FindSceneRootNode(GameObjectNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var current = node;
        while (current.Parent != null && current.Parent is not AssetStudio.Avalonia.ViewModels.SceneProjectGroup)
        {
            current = current.Parent;
        }
        return current;
    }
}

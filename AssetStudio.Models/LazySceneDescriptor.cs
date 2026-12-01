using System;
using System.Collections.Generic;
using System.Globalization;

namespace AssetStudio.Models;

public sealed class LazySceneDescriptor
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ScenePath { get; init; } = string.Empty;
    public int BuildIndex { get; init; } = -1;
    public string SourceKind { get; init; } = string.Empty;
    public string SerializedFileName { get; init; } = string.Empty;
    public string OriginalPath { get; init; } = string.Empty;
    public string ContainerKey { get; init; } = string.Empty;
    public int GameObjectCount { get; init; } = -1;
    public int RendererCount { get; init; } = -1;
    public IReadOnlyList<(string SerializedFileName, string OriginalPath)> CompanionStageFiles { get; init; }
        = Array.Empty<(string SerializedFileName, string OriginalPath)>();

    public string FormatStatsSubtitle()
    {
        if (GameObjectCount >= 0 || RendererCount >= 0)
        {
            var goCount = Math.Max(0, GameObjectCount);
            var rendererCount = Math.Max(0, RendererCount);
            var goLabel = goCount == 1 ? "object" : "objects";
            var rendLabel = rendererCount == 1 ? "renderer" : "renderers";
            return rendererCount == 0 && GameObjectCount >= 0
                ? string.Create(CultureInfo.InvariantCulture, $"({goCount:N0} {goLabel}, 0 {rendLabel} • shell)")
                : string.Create(CultureInfo.InvariantCulture, $"({goCount:N0} {goLabel}, {rendererCount:N0} {rendLabel})");
        }

        return !string.IsNullOrWhiteSpace(SourceKind) ? $"({SourceKind})" : string.Empty;
    }
}

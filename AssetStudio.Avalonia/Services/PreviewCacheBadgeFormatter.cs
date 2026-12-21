#nullable enable
using System;

namespace AssetStudio.Avalonia.Services;

public static class PreviewCacheBadgeFormatter
{
    public static string Format(
        bool fromCache,
        string? sourceKind,
        bool materialsLoading = false)
    {
        var label = NormalizeSourceKind(sourceKind);

        if (fromCache)
        {
            var cachePrefix = label != null ? $"Cached {label}" : "Cached";
            return materialsLoading
                ? $"{cachePrefix} • Loading materials..."
                : cachePrefix;
        }

        if (materialsLoading)
        {
            return label != null
                ? $"{label} • Loading materials..."
                : "Loading materials...";
        }

        return string.Empty;
    }

    public static bool ShouldShow(bool fromCache, bool materialsLoading = false)
    {
        return fromCache || materialsLoading;
    }

    public static string? NormalizeSourceKind(string? sourceKind)
    {
        if (string.IsNullOrWhiteSpace(sourceKind))
        {
            return null;
        }

        var trimmed = sourceKind.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "mesh" or "mesh-geometry" => "Mesh",
            "texture" or "texture2d" or "texture-thumbnail-png" => "Texture",
            "model-group" or "modelgroup" => "Model Group",
            "material" => "Material",
            "sprite" => "Sprite",
            "avatar" => "Avatar",
            "bundle" => "Bundle",
            _ => trimmed
        };
    }
}

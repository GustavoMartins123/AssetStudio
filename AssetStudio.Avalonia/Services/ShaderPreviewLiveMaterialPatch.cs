#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static class ShaderPreviewLiveMaterialPatch
{
    internal static ShaderPreviewScene Apply(
        ShaderPreviewScene source,
        MaterialLivePreviewOverride? liveOverride)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (liveOverride == null)
        {
            return source;
        }
        if (source.HdrpLitPreview is { } preview)
            return source with { HdrpLitPreview = preview with { LiveOverride = liveOverride } };

        var values = new Dictionary<string, NumericsVector4>(source.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in liveOverride.ShaderPropertyVectors)
        {
            values[name] = value;
        }
        foreach (var (name, value) in liveOverride.ShaderPropertyFloats)
        {
            values[name] = new NumericsVector4(value, 0f, 0f, 0f);
        }
        foreach (var (name, value) in liveOverride.ShaderTextureTransforms)
        {
            values[name] = value;
        }

        var textures = new Dictionary<string, ShaderPreviewTexture>(source.Textures, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, payload) in liveOverride.ShaderTextureOverrides)
        {
            ApplyTextureOverride(textures, name, payload);
            foreach (var operation in source.Operations.OfType<ShaderPreviewProgramOperation>())
            {
                if (operation.TextureSources?.TryGetValue(name, out var sourceName) == true)
                {
                    ApplyTextureOverride(textures, sourceName, payload);
                }
            }
        }

        var operations = new List<ShaderPreviewOperation>(source.Operations.Count);
        foreach (var operation in source.Operations)
        {
            operations.Add(operation is ShaderPreviewProgramOperation program
                ? program with { Values = MergeValues(program.Values, values) }
                : operation);
        }

        return source with
        {
            Values = values,
            Textures = textures,
            Operations = operations
        };
    }

    private static void ApplyTextureOverride(
        Dictionary<string, ShaderPreviewTexture> textures,
        string name,
        MaterialLiveTexturePayload? payload)
    {
        if (payload == null)
        {
            textures.Remove(name);
            return;
        }

        if (payload.Width <= 0 || payload.Height <= 0 || payload.RgbaBytes.Length != checked(payload.Width * payload.Height * 4))
        {
            throw new InvalidOperationException($"Live shader texture '{name}' has invalid RGBA dimensions.");
        }

        textures[name] = new ShaderPreviewTexture(
            payload.Width,
            payload.Height,
            1,
            PreviewTextureFormat.Rgba8Unorm,
            4,
            false,
            payload.RgbaBytes,
            1,
            1,
            1,
            0f);
    }

    private static IReadOnlyDictionary<string, NumericsVector4>? MergeValues(
        IReadOnlyDictionary<string, NumericsVector4>? operationValues,
        IReadOnlyDictionary<string, NumericsVector4> patchedValues)
    {
        if (operationValues == null || operationValues.Count == 0)
        {
            return patchedValues;
        }

        var merged = operationValues == null
            ? new Dictionary<string, NumericsVector4>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, NumericsVector4>(operationValues, StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in patchedValues)
        {
            merged[name] = value;
        }
        return merged;
    }
}

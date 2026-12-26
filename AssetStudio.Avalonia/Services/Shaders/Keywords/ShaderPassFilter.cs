using System;
using System.Globalization;
using System.Linq;

namespace AssetStudio.Avalonia.Services.Shaders.Keywords;

/// <summary>
/// Shared pass filtering, LightMode matching, disabled-pass checks, and render-queue parsing
/// used consistently across preparation stages and pipeline providers.
/// </summary>
internal static class ShaderPassFilter
{
    internal static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    internal static bool IsMode(LegacyShaderPreviewPass pass, string mode) =>
        pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    internal static bool IsPrimaryUniversalForwardMode(string lightMode) =>
        lightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSecondarySrpDefaultUnlit(ShaderPreviewDraw draw) =>
        draw.Pass.LightMode.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase);

    internal static bool IsShaderPassDisabled(Material? material, string passName)
    {
        var disabled = material?.disabledShaderPasses;
        if (disabled is null or { Length: 0 })
        {
            return false;
        }
        for (int i = 0; i < disabled.Length; i++)
        {
            if (string.Equals(disabled[i], passName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsPassDisabledByMaterial(Material? material, ShaderPreviewPassDefinition pass)
    {
        var disabled = material?.disabledShaderPasses;
        if (disabled is null or { Length: 0 })
        {
            return false;
        }
        for (int i = 0; i < disabled.Length; i++)
        {
            if (string.Equals(disabled[i], pass.Name, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(pass.LightMode) && string.Equals(disabled[i], pass.LightMode, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsShadowCasterPass(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass)
    {
        if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
        {
            return false;
        }
        if (IsMode(pass, "ShadowCaster"))
        {
            return true;
        }
        if (IsMode(pass, "Always"))
        {
            bool any = false;
            foreach (var variant in reader.GetVariantKeywords(pass, vertex: true))
            {
                any = true;
                if (!variant.Contains("SHADOWS_DEPTH") && !variant.Contains("SHADOWS_CUBE"))
                {
                    return false;
                }
            }
            return any;
        }
        return false;
    }

    internal static int ResolveRenderQueue(Material? material, ShaderPreviewSubShader subShader) =>
        ResolveRenderQueue(material, subShader, values: null);

    internal static int ResolveRenderQueue(
        Material? material,
        ShaderPreviewSubShader subShader,
        System.Collections.Generic.IReadOnlyDictionary<string, System.Numerics.Vector4>? values)
    {
        if (material != null && material.m_CustomRenderQueue >= 0)
        {
            return material.m_CustomRenderQueue;
        }

        int queueOffset = ResolveQueueOffset(material, values);
        if (!subShader.Tags.TryGetValue("Queue", out string? queue) || queue.Length == 0)
        {
            return 2000 + queueOffset;
        }

        int offsetIndex = queue.IndexOfAny(['+', '-']);
        string baseName = offsetIndex >= 0 ? queue[..offsetIndex] : queue;
        int offset = offsetIndex >= 0 && int.TryParse(queue[offsetIndex..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        int baseQueue = baseName.Trim().ToLowerInvariant() switch
        {
            "background" => 1000,
            "geometry" => 2000,
            "alphatest" => 2450,
            "transparent" => 3000,
            "overlay" => 4000,
            var other => int.TryParse(other, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 2000
        };
        return baseQueue + offset + queueOffset;
    }

    private static int ResolveQueueOffset(
        Material? material,
        System.Collections.Generic.IReadOnlyDictionary<string, System.Numerics.Vector4>? values)
    {
        if (values != null && values.TryGetValue("_QueueOffset", out var vecVal) && float.IsFinite(vecVal.X))
        {
            return (int)MathF.Round(vecVal.X);
        }

        var floats = material?.m_SavedProperties?.m_Floats;
        if (floats != null)
        {
            for (int i = 0; i < floats.Length; i++)
            {
                if (string.Equals(floats[i].Key, "_QueueOffset", StringComparison.OrdinalIgnoreCase) && float.IsFinite(floats[i].Value))
                {
                    return (int)MathF.Round(floats[i].Value);
                }
            }
        }

        var ints = material?.m_SavedProperties?.m_Ints;
        if (ints != null)
        {
            for (int i = 0; i < ints.Length; i++)
            {
                if (string.Equals(ints[i].Key, "_QueueOffset", StringComparison.OrdinalIgnoreCase))
                {
                    return ints[i].Value;
                }
            }
        }

        return 0;
    }

    internal static string? GetFogKeyword(int fogMode) => fogMode switch
    {
        1 => "FOG_LINEAR",
        2 => "FOG_EXP",
        3 => "FOG_EXP2",
        _ => null
    };

    internal static T WithReaderLock<T>(ShaderPreviewReader reader, Func<T> func)
    {
        if (reader is LegacyShaderPreview)
        {
            lock (reader)
            {
                return func();
            }
        }
        return func();
    }
}

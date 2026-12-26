using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// Shader Graph classification and shared keyword inference rules used across URP and HDRP:
/// Shader Graph detection, default-off blend/refraction multi_compile keyword injection,
/// stage-invariant custom keyword discovery, and structural surface keyword inference.
/// </summary>
internal static class ShaderGraphRules
{
    internal static bool IsShaderGraphShader(string? shaderName, Shader? shader = null)
    {
        if (!string.IsNullOrWhiteSpace(shaderName)
            && (shaderName.StartsWith("Shader Graphs/", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("ShaderGraph", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var props = shader?.m_ParsedForm?.m_PropInfo?.m_Props;
        if (props is { Length: > 0 })
        {
            for (int i = 0; i < props.Length; i++)
            {
                if (IsGuidPropertyName(props[i].m_Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsShaderGraphReader(ShaderPreviewReader reader, Shader? shader = null)
    {
        if (IsShaderGraphShader(reader.Name, shader))
        {
            return true;
        }
        foreach (string key in reader.TextureDefaults.Keys)
        {
            if (IsGuidPropertyName(key))
            {
                return true;
            }
        }
        foreach (string key in reader.Values.Keys)
        {
            if (IsGuidPropertyName(key))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsGuidPropertyName(string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return false;
        }

        int underscore = propertyName.LastIndexOf('_');
        if (underscore <= 0 || propertyName.Length - underscore - 1 != 32)
        {
            return false;
        }

        ReadOnlySpan<char> prefix = propertyName.AsSpan(0, underscore);
        if (!prefix.Equals("Texture2D", StringComparison.Ordinal)
            && !prefix.Equals("Color", StringComparison.Ordinal)
            && !prefix.Equals("Vector1", StringComparison.Ordinal)
            && !prefix.Equals("Vector2", StringComparison.Ordinal)
            && !prefix.Equals("Vector3", StringComparison.Ordinal)
            && !prefix.Equals("Vector4", StringComparison.Ordinal)
            && !prefix.Equals("Boolean", StringComparison.Ordinal)
            && !prefix.Equals("Cubemap", StringComparison.Ordinal)
            && !prefix.Equals("Texture3D", StringComparison.Ordinal)
            && !prefix.Equals("Texture2DArray", StringComparison.Ordinal)
            && !prefix.Equals("Matrix2", StringComparison.Ordinal)
            && !prefix.Equals("Matrix3", StringComparison.Ordinal)
            && !prefix.Equals("Matrix4", StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> suffix = propertyName.AsSpan(underscore + 1);
        for (int i = 0; i < suffix.Length; i++)
        {
            char c = suffix[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }
        return true;
    }

    internal static void ApplyDefaultOffBlendAndRefractionKeywords(
        IReadOnlySet<string> declared,
        HashSet<string> active)
    {
        if (declared.Contains("_BLENDMODE_OFF")
            && !active.Contains("_BLENDMODE_ALPHA")
            && !active.Contains("_BLENDMODE_ADD")
            && !active.Contains("_BLENDMODE_PRE_MULTIPLY"))
        {
            active.Add("_BLENDMODE_OFF");
        }
        if (declared.Contains("_REFRACTION_OFF")
            && !active.Contains("_REFRACTION_PLANE")
            && !active.Contains("_REFRACTION_SPHERE")
            && !active.Contains("_REFRACTION_THIN"))
        {
            active.Add("_REFRACTION_OFF");
        }
    }

    internal static void AddStageInvariantCustomKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        HashSet<string> active,
        Func<string, bool> isControlledKeyword)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        int kwCount = index.Keywords.Length;
        if (kwCount == 0)
        {
            return;
        }

        Span<int> vsCounts = kwCount <= 256 ? stackalloc int[kwCount] : new int[kwCount];
        Span<int> psCounts = kwCount <= 256 ? stackalloc int[kwCount] : new int[kwCount];
        vsCounts.Clear();
        psCounts.Clear();

        for (int i = 0; i < index.VertexVariants.Length; i++)
        {
            var ids = index.VertexVariants[i].KeywordIds;
            for (int j = 0; j < ids.Length; j++)
            {
                vsCounts[ids[j]]++;
            }
        }
        for (int i = 0; i < index.PixelVariants.Length; i++)
        {
            var ids = index.PixelVariants[i].KeywordIds;
            for (int j = 0; j < ids.Length; j++)
            {
                psCounts[ids[j]]++;
            }
        }

        int vsTotal = index.VertexVariants.Length;
        int psTotal = index.PixelVariants.Length;
        for (int id = 0; id < kwCount; id++)
        {
            bool invariantVs = vsTotal > 0 && vsCounts[id] == vsTotal;
            bool invariantPs = psTotal > 0 && psCounts[id] == psTotal;
            if (!invariantVs && !invariantPs)
            {
                continue;
            }
            string kw = index.Keywords[id];
            if (!isControlledKeyword(kw) && !RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(kw))
            {
                active.Add(kw);
            }
        }
    }

    internal static void InferStructuralSurfaceKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values) =>
        InferStructuralSurfaceKeywords(reader, subShader, material, enabledKeywords, values, shader: null);

    internal static void InferStructuralSurfaceKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Shader? shader)
    {
        bool wantsAlphaTest =
            (values.TryGetValue("_AlphaClip", out var alphaClip) && alphaClip.X >= 0.5f)
            || IsCutoutRenderType(subShader, material);
        TryAddDeclaredKeyword(reader, subShader, material, enabledKeywords, "_ALPHATEST_ON", wantsAlphaTest);

        bool wantsTransparent =
            (values.TryGetValue("_Surface", out var surface) && surface.X >= 0.5f)
            || (values.TryGetValue("_SurfaceType", out var surfaceType) && surfaceType.X >= 0.5f);
        TryAddDeclaredKeyword(reader, subShader, material, enabledKeywords, "_SURFACE_TYPE_TRANSPARENT", wantsTransparent);

        if (wantsTransparent && values.TryGetValue("_Blend", out var blend) && MathF.Abs(blend.X - 1f) < 0.25f)
        {
            TryAddDeclaredKeyword(reader, subShader, material, enabledKeywords, "_ALPHAPREMULTIPLY_ON", true);
        }

        bool isShaderGraph = IsShaderGraphReader(reader, shader);
        if (material != null && isShaderGraph)
        {
            bool hasNormalMap = HasBoundTexture(material, "_BumpMap") || HasBoundTexture(material, "_NormalMap");
            if (hasNormalMap)
            {
                TryAddDeclaredKeyword(reader, subShader, material, enabledKeywords, "_NORMALMAP", true);
            }

            bool hasMetallicGloss = HasBoundTexture(material, "_MetallicGlossMap");
            if (hasMetallicGloss)
            {
                TryAddDeclaredKeyword(reader, subShader, material, enabledKeywords, "_METALLICSPECGLOSSMAP", true);
            }

            bool hasEmission = HasBoundTexture(material, "_EmissionMap")
                || (values.TryGetValue("_EmissionColor", out var emission)
                    && MathF.Max(emission.X, MathF.Max(emission.Y, emission.Z)) > 0f);
            if (hasEmission)
            {
                TryAddDeclaredKeyword(reader, subShader, material, enabledKeywords, "_EMISSION", true);
            }
        }
    }

    private static void TryAddDeclaredKeyword(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        string keyword,
        bool condition)
    {
        if (condition
            && !HasInvalidKeyword(material, keyword)
            && !enabledKeywords.Contains(keyword)
            && SubShaderDeclaresKeyword(reader, subShader, keyword))
        {
            enabledKeywords.Add(keyword);
        }
    }

    private static bool HasBoundTexture(Material material, string slotName)
    {
        var texEnvs = material.m_SavedProperties?.m_TexEnvs;
        if (texEnvs == null)
        {
            return false;
        }
        foreach (var kv in texEnvs)
        {
            if (string.Equals(kv.Key, slotName, StringComparison.Ordinal) && kv.Value != null && !kv.Value.m_Texture.IsNull)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasInvalidKeyword(Material? material, string keyword)
    {
        var invalid = material?.m_InvalidKeywords;
        if (invalid is null or { Length: 0 })
        {
            return false;
        }
        for (int i = 0; i < invalid.Length; i++)
        {
            if (string.Equals(invalid[i], keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsCutoutRenderType(ShaderPreviewSubShader subShader, Material? material)
    {
        if (material?.stringTagMap is { Length: > 0 } tagMap)
        {
            for (int i = 0; i < tagMap.Length; i++)
            {
                if (string.Equals(tagMap[i].Key, "RenderType", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(tagMap[i].Value))
                {
                    return string.Equals(tagMap[i].Value.Trim(), "TransparentCutout", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return subShader.Tags.TryGetValue("RenderType", out string? renderType)
            && string.Equals(renderType.Trim(), "TransparentCutout", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SubShaderDeclaresKeyword(ShaderPreviewReader reader, ShaderPreviewSubShader subShader, string keyword)
    {
        foreach (var pass in subShader.Passes)
        {
            if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
            {
                continue;
            }
            if (reader.GetDeclaredKeywords(pass).Contains(keyword))
            {
                return true;
            }
        }
        return false;
    }
}

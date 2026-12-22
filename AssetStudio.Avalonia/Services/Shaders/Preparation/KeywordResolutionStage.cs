using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 7: Material keyword assembly (with dual <c>m_InvalidKeywords</c> subtraction before and after
/// provider configuration), terrain/skybox/camera/lighting keyword injection, and strict-vs-relaxed
/// declared-keyword validation.
/// </summary>
internal static class KeywordResolutionStage
{
    internal static void Execute(ShaderPreparationContext ctx)
    {
        var material = ctx.Material;
        var reader = ctx.Reader;
        var pipelineProvider = ctx.PipelineProvider;

        var materialKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        var invalidMaterialKeywords = new HashSet<string>(material?.m_InvalidKeywords ?? [], StringComparer.Ordinal);
        materialKeywords.ExceptWith(invalidMaterialKeywords);

        var enabled = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        if (material == null)
        {
            enabled.UnionWith(reader.DefaultKeywords);
        }

        pipelineProvider.ConfigureKeywords(reader, ctx.SubShader, material, enabled, ctx.Values, ctx.TextureSlots);
        // Material m_InvalidKeywords always overrides provider defaults.
        enabled.ExceptWith(invalidMaterialKeywords);

        if (ctx.SceneOptions?.TerrainLayers is { } layerGroup)
        {
            foreach (var (name, texture) in layerGroup.Textures)
            {
                ctx.Textures[name] = texture;
            }
            foreach (var (name, value) in layerGroup.Values)
            {
                ctx.Values[name] = value;
            }
            if (pipelineProvider.Kind == RenderPipelineKind.Hdrp)
            {
                HdrpTerrainLit.ConfigureKeywords(layerGroup, enabled);
            }
            else
            {
                if (layerGroup.HasNormals) enabled.Add("_NORMALMAP");
                if (layerGroup.HasMasks) enabled.Add("_MASKMAP");
                if (layerGroup.LayerCount > 4) enabled.Remove("_TERRAIN_BLEND_HEIGHT");
                enabled.Remove("_TERRAIN_INSTANCED_PERPIXEL_NORMAL");
            }
            // The uploaded patches already contain heightmap positions and normals.
            enabled.Remove("INSTANCING_ON");
        }

        if (ctx.ForceLinearSkybox)
        {
            enabled.Remove("UNITY_COLORSPACE_GAMMA");
        }
        if (ctx.CameraPreview?.SceneKeyword is { } sceneKeyword)
        {
            enabled.Add(sceneKeyword);
        }
        if (ctx.TerrainMesh != null && ctx.Textures.ContainsKey("_Normal0"))
        {
            enabled.Add("_NORMALMAP");
        }
        if (ctx.LightingPass == BuiltInLightingPass.CollectShadows)
        {
            enabled.Remove("SHADOWS_OFF");
            enabled.UnionWith(["SHADOWS_NATIVE", "SHADOWS_SINGLE_CASCADE"]);
        }
        else if (ctx.LightingPass == BuiltInLightingPass.DeferredLighting)
        {
            enabled.Add("UNITY_HDR_ON");
        }

        var known = new HashSet<string>(StringComparer.Ordinal);
        var passes = ctx.Passes;
        for (int i = 0; i < passes.Length; i++)
        {
            var item = passes[i];
            if (item.Pass.Type == PassType.Normal && item.Pass.HasGraphicsProgram)
            {
                var declared = ShaderPassFilter.WithReaderLock(item.Reader, () => item.Reader.GetDeclaredKeywords(item.Pass));
                known.UnionWith(declared);
            }
        }

        // Unity's keyword list belongs to the material. A program observes only the keywords its shader declares.
        List<string>? unusedList = null;
        List<string>? missingList = null;
        foreach (var keyword in materialKeywords)
        {
            if (known.Contains(keyword))
            {
                continue;
            }
            (unusedList ??= new List<string>()).Add(keyword);
            if (reader.PropertyKeywords.Contains(keyword))
            {
                (missingList ??= new List<string>()).Add(keyword);
            }
        }

        string[] unusedKeywords;
        if (unusedList == null)
        {
            unusedKeywords = Array.Empty<string>();
        }
        else
        {
            unusedKeywords = unusedList.ToArray();
            Array.Sort(unusedKeywords, StringComparer.Ordinal);
        }

        if (missingList != null)
        {
            if (missingList.Count > 1)
            {
                missingList.Sort(StringComparer.Ordinal);
            }
            if (!pipelineProvider.AllowRelaxedKeywordMatching)
            {
                throw new NotSupportedException($"There is no compiled D3D11 variant for declared material keywords [{string.Join(", ", missingList)}].");
            }
            string note = $"Relaxed keyword match (missing compiled variant keywords: {string.Join(", ", missingList)})";
            ctx.Diagnostics.RecordFallbackNote(note);
            ctx.Diagnostics.RecordDiagnostic("RelaxedKeywordMatch", "KeywordResolution", note, ShaderPreparationDiagnosticSeverity.Warning);
        }

        ctx.MaterialKeywords = materialKeywords;
        ctx.EnabledKeywords = enabled;
        ctx.UnusedKeywords = unusedKeywords;
    }
}

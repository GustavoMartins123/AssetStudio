using System;
using System.Collections.Generic;
using System.Diagnostics;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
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
        long startTicks = Stopwatch.GetTimestamp();
        try
        {
            ExecuteCore(ctx);
        }
        finally
        {
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.KeywordResolution,
                Stopwatch.GetTimestamp() - startTicks);
        }
    }

    private static void ExecuteCore(ShaderPreparationContext ctx)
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

        pipelineProvider.ConfigureKeywords(reader, ctx.SubShader, material, enabled, ctx.Values, ctx.TextureSlots, ctx.LinearColorSpace);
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
                if (layerGroup.HasNormals)
                {
                    enabled.Add("_NORMALMAP");
                    AddIfDeclared(ctx.Reader, ctx.SubShader, "_TERRAIN_NORMAL_MAP", enabled);
                }
                if (layerGroup.HasMasks) enabled.Add("_MASKMAP");
                if (layerGroup.LayerCount > 4) enabled.Remove("_TERRAIN_BLEND_HEIGHT");
                enabled.Remove("_TERRAIN_INSTANCED_PERPIXEL_NORMAL");
            }
            // The uploaded patches already contain heightmap positions and normals.
            enabled.Remove("INSTANCING_ON");
        }

        if (ctx.LinearColorSpace || ctx.ForceLinearSkybox)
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
            AddIfDeclared(ctx.Reader, ctx.SubShader, "_TERRAIN_NORMAL_MAP", enabled);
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
        if (materialKeywords.Count > 0)
        {
            var unresolved = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
            var passes = ctx.Passes;
            var cameraPreview = ctx.CameraPreview;
            var enabledPassDefinitions = ctx.EnabledPassDefinitions;
            var lightingPass = ctx.LightingPass;
            var lightsCount = ctx.Lights.Count;
            var urpSettings = ctx.SceneOptions?.UrpSettings;
            List<int>? deferredNonColorPassIndices = null;

            for (int i = 0; i < passes.Length && unresolved.Count > 0; i++)
            {
                if (cameraPreview != null && !cameraPreview.PassIndices.Contains(i))
                {
                    continue;
                }

                var item = passes[i];
                if (item.Pass.Type != PassType.Normal || !item.Pass.HasGraphicsProgram)
                {
                    continue;
                }

                if (ShaderPassFilter.IsShaderPassDisabled(material, item.Pass.Name)
                    || ShaderPassFilter.IsShaderPassDisabled(material, item.Pass.LightMode))
                {
                    continue;
                }

                bool isColorPass = ctx.HdrpColorPass != null ? ReferenceEquals(item.Pass, ctx.HdrpColorPass)
                    : ctx.UrpDecalPass != null ? ReferenceEquals(item.Pass, ctx.UrpDecalPass)
                    : ctx.Rendering2D ? ReferenceEquals(item.Pass, ctx.Renderer2DPass)
                    : ShaderPassFilter.WithReaderLock(item.Reader, () =>
                        pipelineProvider is UrpRenderPipelineProvider urp
                            ? urp.IsColorPass(item.Reader, item.Pass, enabledPassDefinitions, lightingPass, lightsCount,
                                urpSettings, ctx.UrpTransparent)
                            : pipelineProvider.IsColorPass(item.Reader, item.Pass, enabledPassDefinitions, lightingPass, lightsCount));

                if (!isColorPass)
                {
                    (deferredNonColorPassIndices ??= new List<int>()).Add(i);
                    continue;
                }

                var declared = ShaderPassFilter.WithReaderLock(item.Reader, () => item.Reader.GetDeclaredKeywords(item.Pass));
                known.UnionWith(declared);
                unresolved.ExceptWith(declared);
            }

            // Only inspect enabled non-color passes if an active material keyword was not declared by any color pass.
            if (unresolved.Count > 0 && deferredNonColorPassIndices != null)
            {
                for (int d = 0; d < deferredNonColorPassIndices.Count && unresolved.Count > 0; d++)
                {
                    var item = passes[deferredNonColorPassIndices[d]];
                    var declared = ShaderPassFilter.WithReaderLock(item.Reader, () => item.Reader.GetDeclaredKeywords(item.Pass));
                    known.UnionWith(declared);
                    unresolved.ExceptWith(declared);
                }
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

    private static void AddIfDeclared(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        string keyword,
        HashSet<string> enabled)
    {
        if (enabled.Contains(keyword))
        {
            return;
        }

        for (int i = 0; i < subShader.Passes.Count; i++)
        {
            var pass = subShader.Passes[i];
            if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
            {
                continue;
            }

            var declared = ShaderPassFilter.WithReaderLock(reader, () => reader.GetDeclaredKeywords(pass));
            if (declared.Contains(keyword))
            {
                enabled.Add(keyword);
                return;
            }
        }
    }
}

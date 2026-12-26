using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 3: Shader/material property merging, texture scale/offset synthesis, sRGB-to-Linear color
/// conversion (strictly prior to provider default injection), preview geometry resolution, and
/// deferred HDRP reflected <c>ShaderVectors</c> injection.
/// </summary>
internal static class PropertyResolutionStage
{
    internal static void MergeInitialProperties(ShaderPreparationContext ctx)
    {
        var reader = ctx.Reader;
        var material = ctx.Material;
        var values = new Dictionary<string, NumericsVector4>(reader.Values, StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);

        ApplyMaterialSavedProperties(material, values, textureSlots, ctx.IntValues);

        if (ctx.SceneOptions is { ShaderVectors: { } shaderVectors, ScenePipeline: not RenderPipelineKind.Hdrp })
        {
            foreach (var (name, value) in shaderVectors)
            {
                values.TryAdd(name, value);
            }
        }

        if (ctx.Serialized)
        {
            UnityChanToonPreview.SetGlobals(reader, values);
        }

        PopulateTextureTransforms(reader.Name, ctx.Serialized, reader.TextureDefaults.Keys, textureSlots, values);

        ctx.Values = values;
        ctx.TextureSlots = textureSlots;
    }

    internal static void ApplyColorSpaceAndGeometry(ShaderPreparationContext ctx)
    {
        // Color-space conversion MUST run after pipeline detection and before provider default injection.
        if (ctx.LinearColorSpace)
        {
            ConvertMaterialColorsToLinear(ctx.Shader, ctx.Values);
        }

        ctx.EffectivePassPredicate = ctx.IsPassCompatible
            ?? (ctx.SceneOptions != null && !ctx.ForceLinearSkybox ? CompatibilityAndFallbackStage.IsSceneCompatiblePass : null);

        var reader = ctx.Reader;
        var subShader = ctx.SubShader;
        var geometry = ctx.ForceLinearSkybox ? ShaderPreviewGeometry.Skybox :
            ctx.LightingPass != BuiltInLightingPass.None ? ShaderPreviewGeometry.ScreenQuad :
            subShader.Tags.GetValueOrDefault("PreviewType", "sphere").ToLowerInvariant() switch
            {
                "sphere" or "plane" when reader.Name.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase) ||
                    reader.Name.Contains("/Particles/", StringComparison.OrdinalIgnoreCase) => ShaderPreviewGeometry.Particles,
                "sphere" when reader.Name.Equals("Hidden/FogVolume", StringComparison.Ordinal) => ShaderPreviewGeometry.Volume,
                "sphere" when ctx.WindowParallax || subShader.Tags.ContainsKey("WaterMode") ||
                    reader.Name.StartsWith("UI/", StringComparison.Ordinal) => ShaderPreviewGeometry.Plane,
                "sphere" => ShaderPreviewGeometry.Sphere,
                "plane" or "quad" => ShaderPreviewGeometry.Plane,
                "skybox" => ShaderPreviewGeometry.Skybox,
                "terrain" => ShaderPreviewGeometry.Terrain,
                "particles" or "particle" => ShaderPreviewGeometry.Particles,
                _ when ctx.SceneOptions != null => ShaderPreviewGeometry.Sphere,
                var type => throw new NotSupportedException($"Unsupported ShaderLab PreviewType '{type}'.")
            };

        ctx.PipelineProvider.ConfigureInitialValues(reader, subShader, ctx.Material, ctx.Values);

        if (!ctx.ForceLinearSkybox)
        {
            if (ctx.TextShader)
            {
                geometry = ShaderPreviewGeometry.Text;
                TextMeshProShaderPreview.SetDrawProperties(ctx.Values);
            }
            if (ctx.GuiShader)
            {
                geometry = ShaderPreviewGeometry.Plane;
                SerializedGuiShaderPreview.SetProperties(reader.Name, ctx.Values);
            }
            if (ctx.UiElements)
            {
                geometry = ShaderPreviewGeometry.UiElements;
            }
            if (ctx.TextShader || reader.Name.StartsWith("UI/", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Values.TryAdd("unity_GUIZTestMode", new NumericsVector4(8, 0, 0, 0));
            }
        }

        ctx.Geometry = geometry;
    }

    internal static void InjectHdrpReflectedShaderVectors(ShaderPreparationContext ctx)
    {
        if (ctx.SceneOptions is not { ScenePipeline: RenderPipelineKind.Hdrp, ShaderVectors.Count: > 0 })
        {
            return;
        }

        var shaderVectors = ctx.SceneOptions.ShaderVectors;
        var values = ctx.Values;
        foreach (var draw in ctx.PreparedDraws)
        {
            InjectStageParameters(draw.Pass.Stages, shaderVectors, values);
            if (draw.InstancedPass != null && !ReferenceEquals(draw.InstancedPass, draw.Pass))
            {
                InjectStageParameters(draw.InstancedPass.Stages, shaderVectors, values);
            }
        }

        static void InjectStageParameters(
            IEnumerable<ShaderPreviewStage> stages,
            IReadOnlyDictionary<string, NumericsVector4> shaderVectors,
            Dictionary<string, NumericsVector4> values)
        {
            foreach (var stage in stages)
            {
                foreach (var buffer in stage.Buffers)
                {
                    foreach (var parameter in buffer.Parameters)
                    {
                        if (shaderVectors.TryGetValue(parameter.Name, out var value))
                        {
                            values.TryAdd(parameter.Name, value);
                        }
                    }
                }
            }
        }
    }

    internal static void ApplyMaterialSavedProperties(
        Material? material,
        Dictionary<string, NumericsVector4> values,
        Dictionary<string, UnityTexEnv> textureSlots) =>
        ApplyMaterialSavedProperties(material, values, textureSlots, intValues: null);

    internal static void ApplyMaterialSavedProperties(
        Material? material,
        Dictionary<string, NumericsVector4> values,
        Dictionary<string, UnityTexEnv> textureSlots,
        Dictionary<string, int>? intValues)
    {
        if (material == null)
        {
            return;
        }
        foreach (var (name, value) in material.m_SavedProperties.m_Floats)
        {
            values[name] = new NumericsVector4(value, 0, 0, 0);
            intValues?.Remove(name);
        }
        foreach (var (name, value) in material.m_SavedProperties.m_Ints)
        {
            values[name] = new NumericsVector4(value, 0, 0, 0);
            if (intValues != null)
            {
                intValues[name] = value;
            }
        }
        foreach (var (name, value) in material.m_SavedProperties.m_Colors)
        {
            values[name] = new NumericsVector4(value.R, value.G, value.B, value.A);
            intValues?.Remove(name);
        }
        foreach (var (name, slot) in material.m_SavedProperties.m_TexEnvs)
        {
            textureSlots[name] = slot;
        }
    }

    internal static void PopulateTextureTransforms(
        string shaderName,
        bool serialized,
        IEnumerable<string> defaultTextureNames,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots,
        Dictionary<string, NumericsVector4> values)
    {
        foreach (string name in defaultTextureNames.Concat(textureSlots.Keys).Distinct(StringComparer.Ordinal))
        {
            string uniform = serialized ? name + "_ST" : Unity53ShaderPasses.TextureTransform(shaderName, name);
            values[uniform] = textureSlots.TryGetValue(name, out var slot)
                ? BuildTextureScaleOffset(slot)
                : new NumericsVector4(1, 1, 0, 0);
        }
    }

    internal static NumericsVector4 BuildTextureScaleOffset(UnityTexEnv slot)
    {
        float scaleX = float.IsFinite(slot.m_Scale.X) && MathF.Abs(slot.m_Scale.X) > 1e-6f ? slot.m_Scale.X : 1f;
        float scaleY = float.IsFinite(slot.m_Scale.Y) && MathF.Abs(slot.m_Scale.Y) > 1e-6f ? slot.m_Scale.Y : 1f;
        float offsetX = float.IsFinite(slot.m_Offset.X) ? slot.m_Offset.X : 0f;
        float offsetY = float.IsFinite(slot.m_Offset.Y) ? slot.m_Offset.Y : 0f;
        return new NumericsVector4(scaleX, scaleY, offsetX, offsetY);
    }

    internal static void ConvertMaterialColorsToLinear(Shader? shader, Dictionary<string, NumericsVector4> values)
    {
        var props = shader?.m_ParsedForm?.m_PropInfo?.m_Props;
        if (props is null or { Length: 0 })
        {
            return;
        }

        int[]? version = shader?.version ?? shader?.assetsFile?.version;
        bool isPre2018 = version is { Length: > 0 } && version[0] > 0 && version[0] < 2018;

        for (int i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            bool hasHdr = (prop.m_Flags & (uint)SerializedPropertyFlag.HDR) != 0
                || (prop.m_Attributes is { Length: > 0 } hdrAttrs && HasAttribute(hdrAttrs, "HDR"));
            bool hasGamma = (prop.m_Flags & (uint)SerializedPropertyFlag.Gamma) != 0
                || (prop.m_Attributes is { Length: > 0 } gammaAttrs && HasAttribute(gammaAttrs, "Gamma"));

            if (prop.m_Type == SerializedPropertyType.Color)
            {
                if (hasGamma)
                {
                    continue;
                }
                if (hasHdr && !isPre2018)
                {
                    continue;
                }
                if (values.TryGetValue(prop.m_Name, out var srgb))
                {
                    values[prop.m_Name] = new NumericsVector4(
                        SoftUniformDefaults.SrgbToLinear(srgb.X),
                        SoftUniformDefaults.SrgbToLinear(srgb.Y),
                        SoftUniformDefaults.SrgbToLinear(srgb.Z),
                        srgb.W);
                }
            }
            else if (prop.m_Type is SerializedPropertyType.Float or SerializedPropertyType.Range && hasGamma)
            {
                if (values.TryGetValue(prop.m_Name, out var scalar))
                {
                    values[prop.m_Name] = new NumericsVector4(
                        SoftUniformDefaults.SrgbToLinear(scalar.X),
                        scalar.Y,
                        scalar.Z,
                        scalar.W);
                }
            }
        }

        static bool HasAttribute(string[] attributes, string target)
        {
            for (int i = 0; i < attributes.Length; i++)
            {
                if (attributes[i].Equals(target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }
}

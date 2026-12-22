using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stages 10 and 12: Direct D3D12/DXIL bytecode extraction and stage reflection handoff for Vulkan routing,
/// reusing shared property/texture resolution and <see cref="DxilStageReflector"/>.
/// </summary>
internal static class BytecodeExtractionStage
{
    internal static ShaderPreviewScene PrepareD3d12DxilScene(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights,
        ShaderPreviewSceneCache cache)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lights ??= ShaderIdentificationStage.DefaultPreviewLights;
        if (lights.Count == 0 || lights.Count > 8)
        {
            throw new ArgumentException("The preview scene requires between one and eight directional lights.", nameof(lights));
        }

        var extracted = MultiIrShaderExtractor.Extract(shader, ShaderCompilerPlatform.D3D12);
        ExtractedMultiIrProgram? candidate = null;
        for (int i = 0; i < extracted.Count; i++)
        {
            var p = extracted[i];
            if (p.Vertex != null && p.Fragment != null)
            {
                candidate = p;
                break;
            }
        }
        if (candidate == null)
        {
            throw new NotSupportedException($"'{shader.DisplayName}' has no executable D3D12 vertex/pixel shader pass for Vulkan routing.");
        }

        var vsStage = DxilStageReflector.BuildMergedD3d12Stage(candidate.Vertex!, ShaderPreviewProgramKind.Vertex);
        var psStage = DxilStageReflector.BuildMergedD3d12Stage(candidate.Fragment!, ShaderPreviewProgramKind.Pixel);

        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        var textureDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
        if (shader.m_ParsedForm?.m_PropInfo?.m_Props is { } props)
        {
            foreach (var prop in props)
            {
                if (prop.m_Type == SerializedPropertyType.Texture)
                {
                    textureDefaults[prop.m_Name] = prop.m_DefTexture?.m_DefaultName ?? "white";
                }
                else if (prop.m_DefValue is { Length: >= 4 })
                {
                    values[prop.m_Name] = prop.m_Type is SerializedPropertyType.Color or SerializedPropertyType.Vector
                        ? new NumericsVector4(prop.m_DefValue[0], prop.m_DefValue[1], prop.m_DefValue[2], prop.m_DefValue[3])
                        : new NumericsVector4(prop.m_DefValue[0], 0f, 0f, 0f);
                }
            }
        }

        PropertyResolutionStage.ApplyMaterialSavedProperties(material, values, textureSlots);
        PropertyResolutionStage.PopulateTextureTransforms(shader.DisplayName, serialized: true, textureDefaults.Keys, textureSlots, values);

        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        BindStageTextures(vsStage.Textures);
        BindStageTextures(psStage.Textures);

        void BindStageTextures(IReadOnlyList<ShaderPreviewTextureBinding> bindings)
        {
            for (int i = 0; i < bindings.Count; i++)
            {
                var binding = bindings[i];
                if (textures.ContainsKey(binding.Name))
                {
                    continue;
                }
                if (material != null && textureSlots.TryGetValue(binding.Name, out var slot) && !slot.m_Texture.IsNull)
                {
                    var texAsset = ShaderPreviewService.ResolveReference(slot.m_Texture, material.assetsFile, loadExternalSources, resolveAsset, cancellationToken);
                    textures[binding.Name] = ShaderTextureDecoder.ReadTexture(texAsset, binding.Dimension, linearColorSpace: false, cache: cache);
                }
                else
                {
                    string defName = textureDefaults.GetValueOrDefault(binding.Name, "white");
                    textures[binding.Name] = ShaderDefaultTextureResolver.CreateDeclaredTexture(
                        binding.Name, defName, binding.Dimension, linearColorSpace: false,
                        BuiltInRenderPipelineProvider.Instance, reversedZ: false);
                }
            }
        }

        var pass = new LegacyShaderPreviewPass(
            shader.DisplayName,
            candidate.PassName,
            string.IsNullOrEmpty(candidate.LightMode) ? "Always" : candidate.LightMode,
            candidate.Keywords,
            new ShaderPreviewState(),
            vsStage,
            psStage);

        return new ShaderPreviewScene(
            shader.DisplayName,
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [new ShaderPreviewDraw(pass, lights[0])],
            ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear,
            lights,
            values,
            textures,
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true
        };
    }
}

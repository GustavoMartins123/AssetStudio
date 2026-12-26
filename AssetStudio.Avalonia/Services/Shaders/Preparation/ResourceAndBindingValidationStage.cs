using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stages 13, 15, and 16: Camera texture discovery, noise resource loading, sequential operation
/// graph validation (Grab/CopyMip/PresentSlice/Dispatch/Draw), input binding validation, and
/// 11-tier texture resolution.
/// </summary>
internal static class ResourceAndBindingValidationStage
{
    internal static void Execute(ShaderPreparationContext ctx)
    {
        DiscoverCameraTextures(ctx);
        LoadNoiseResources(ctx);

        var operations = ctx.Operations;
        for (int opIndex = 0; opIndex < operations.Count; opIndex++)
        {
            _ = operations[opIndex] switch
            {
                ShaderPreviewGrab grab => ctx.Captures.Add(grab.TextureName),
                ShaderPreviewCopyMip copy => PrepareCopyMip(ctx, copy),
                ShaderPreviewPresentSlice present => PreparePresentSlice(ctx, present),
                ShaderPreviewDispatch dispatch => ComputeShaderRules.ValidateDispatch(
                    dispatch,
                    (op, output) => PrepareInputs(ctx, op, output),
                    ctx.RenderedTargets,
                    ctx.WrittenBuffers,
                    ShaderPreviewService.RenderSize),
                ShaderPreviewDraw draw => PrepareDraw(ctx, draw, opIndex)
            };
        }
    }

    internal static ShaderPreviewDraw EnsureInstancedDrawInputs(
        ShaderPreparationContext ctx,
        ShaderPreviewDraw targetDraw,
        string stageName)
    {
        if (targetDraw.InstancedPass == null || ReferenceEquals(targetDraw.InstancedPass, targetDraw.Pass))
        {
            return targetDraw;
        }
        try
        {
            PrepareInputs(ctx, targetDraw with { Pass = targetDraw.InstancedPass }, output: null);
            return targetDraw;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                "InstancedPassInputsSkipped",
                stageName,
                $"Skipped instanced variant for '{targetDraw.InstancedPass.PassName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                targetDraw.InstancedPass.PassName);
            return targetDraw with { InstancedPass = null };
        }
    }

    internal static void PrepareInputs(
        ShaderPreparationContext ctx,
        ShaderPreviewProgramOperation operation,
        ShaderPreviewRenderTarget? output)
    {
        foreach (var stage in operation.Stages)
        {
            var stageTextures = stage.Textures;
            for (int t = 0; t < stageTextures.Length; t++)
            {
                var binding = stageTextures[t];
                if (ctx.DepthBlitSamples != 0 && binding.Name == ImageEffectPreview.MainTexture)
                {
                    continue;
                }
                if (operation.Inputs?.TryGetValue(binding.Name, out var target) == true)
                {
                    if (binding.Dimension != target.Dimension || target == output || !ctx.RenderedTargets.Contains(target))
                    {
                        throw new InvalidDataException($"Render target '{target.Name}' is incompatible or unavailable for '{binding.Name}'.");
                    }
                    continue;
                }
                PrepareTexture(ctx, operation.TextureSource(binding.Name), binding.Dimension);
            }
        }

        ComputeShaderRules.ValidateStructuredBufferInputs(operation, ctx.WrittenBuffers);
    }

    private static void DiscoverCameraTextures(ShaderPreparationContext ctx)
    {
        var cameraTextures = ctx.CameraTextures;
        var imageEffect = ctx.ImageEffect;
        var operations = ctx.Operations;

        if (ctx.Geometry == ShaderPreviewGeometry.ScreenQuad && !ImageEffectPreview.HasAnimatedInput(imageEffect))
        {
            for (int opIndex = 0; opIndex < operations.Count; opIndex++)
            {
                if (operations[opIndex] is not ShaderPreviewProgramOperation operation)
                {
                    continue;
                }
                foreach (var stage in operation.Stages)
                {
                    var stageTextures = stage.Textures;
                    for (int t = 0; t < stageTextures.Length; t++)
                    {
                        string name = operation.TextureSource(stageTextures[t].Name);
                        if (BuiltInLightingPreview.IsSurfaceTexture(name) || name == BuiltInLightingPreview.CameraDepth ||
                            (imageEffect == ImageEffectPass.TargetHighlight && name == ScenePostProcessingPreview.HighlightMask) ||
                            (imageEffect == ImageEffectPass.Bokeh && name == ImageEffectPreview.BokehBlurredColor) ||
                            (imageEffect == ImageEffectPass.MotionBlur && name == MotionPreview.MotionTexture) ||
                            (MotionPreview.UsesUnityMotionTexture(imageEffect) && name == MotionPreview.UnityMotionTexture) ||
                            (imageEffect == ImageEffectPass.ScreenSpaceReflection && name == ScreenSpaceReflectionPreview.CameraReflections) ||
                            (imageEffect == ImageEffectPass.SkinDeformation && MotionPreview.IsSkinTexture(name)) ||
                            (ctx.LightingPass == BuiltInLightingPass.CollectShadows && name == BuiltInLightingPreview.ShadowMap))
                        {
                            cameraTextures.Add(name);
                        }
                    }
                }
            }

            bool needsCameraColor = ctx.CameraPreview?.UsesCameraColor
                ?? (imageEffect.HasValue && imageEffect != ImageEffectPass.SkinDeformation);
            if (needsCameraColor && (imageEffect is ImageEffectPass.Bokeh or ImageEffectPass.ExposureHistogram or ImageEffectPass.TemporalAntialiasing
                || !ctx.TextureSlots.TryGetValue(ImageEffectPreview.MainTexture, out var source) || source.m_Texture.IsNull))
            {
                cameraTextures.Add(ImageEffectPreview.MainTexture);
            }
        }

        if (ctx.SceneCameraTextures && !ctx.IsBuiltInPipeline)
        {
            bool isHdrp = ctx.PipelineProvider.Kind == RenderPipelineKind.Hdrp;
            for (int opIndex = 0; opIndex < operations.Count; opIndex++)
            {
                if (operations[opIndex] is not ShaderPreviewDraw draw)
                {
                    continue;
                }
                foreach (var stage in draw.Pass.Stages)
                {
                    var stageTextures = stage.Textures;
                    for (int t = 0; t < stageTextures.Length; t++)
                    {
                        var binding = stageTextures[t];
                        if (draw.Inputs?.ContainsKey(binding.Name) == true)
                        {
                            continue;
                        }

                        string name = draw.TextureSource(binding.Name);
                        if (ctx.Textures.ContainsKey(name))
                        {
                            continue;
                        }

                        if (isHdrp)
                        {
                            if (binding.Dimension is ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Texture2DArray
                                && IsHdrpSceneCameraResource(name))
                            {
                                cameraTextures.Add(name);
                            }
                        }
                        else if (binding.Dimension == ShaderPreviewTextureDimension.Texture2D
                            && (UrpPipelineRules.IsCameraDepthInput(name) || UrpPipelineRules.IsCameraColorInput(name, ctx.TextureSlots, ctx.Reader)))
                        {
                            cameraTextures.Add(name);
                        }
                    }
                }
            }
        }
    }

    private static void LoadNoiseResources(ShaderPreparationContext ctx)
    {
        if (ctx.Shader != null && ctx.ImageEffect == ImageEffectPass.Noise)
        {
            var noise = NoisePreview.Read(ctx.Shader, ctx.Resolve<Texture>, ctx.CancellationToken);
            ctx.NoiseSettings = noise.Settings;
            ctx.Textures.Add(NoisePreview.GrainTexture, ShaderTextureDecoder.ReadTexture(noise.Grain, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false, cache: ctx.Cache));
            ctx.Textures.Add(NoisePreview.ScratchTexture, ShaderTextureDecoder.ReadTexture(noise.Scratch, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false, cache: ctx.Cache));
        }
    }

    private static bool PrepareCopyMip(ShaderPreparationContext ctx, ShaderPreviewCopyMip copy)
    {
        if (!ctx.RenderedTargets.Contains(copy.Source) || copy.Source == copy.Destination ||
            copy.Source.ArraySize != 1 || copy.Destination.ArraySize != 1 || copy.Source.Format != copy.Destination.Format ||
            copy.Destination.Size is <= 0 or > ShaderPreviewService.RenderSize || copy.Destination.Height != copy.Destination.Size ||
            copy.Source.Height != copy.Source.Size ||
            copy.Destination.MipLevels < 2 ||
            copy.Destination.MipLevels > 1 + BitOperations.Log2((uint)copy.Destination.Size) ||
            (uint)copy.Mip >= (uint)copy.Destination.MipLevels || copy.Source.Size != copy.Destination.Size >> copy.Mip)
        {
            throw new InvalidDataException($"Invalid mip copy to '{copy.Destination.Name}'.");
        }
        if (!ctx.CopiedMips.TryGetValue(copy.Destination, out var mips))
        {
            mips = [];
            ctx.CopiedMips.Add(copy.Destination, mips);
        }
        mips.Add(copy.Mip);
        if (mips.Count == copy.Destination.MipLevels)
        {
            ctx.RenderedTargets.Add(copy.Destination);
        }
        return true;
    }

    private static bool PreparePresentSlice(ShaderPreparationContext ctx, ShaderPreviewPresentSlice present)
    {
        var source = present.Source;
        if (!ctx.RenderedTargets.Contains(source) ||
            source is not { ArraySize: > 1, MipLevels: 1, Size: ShaderPreviewService.RenderSize, Height: ShaderPreviewService.RenderSize, Format: PreviewTextureFormat.Rgba8Unorm } ||
            (uint)present.Slice >= (uint)source.ArraySize)
        {
            throw new InvalidDataException($"Render target slice '{source.Name}[{present.Slice}]' cannot be displayed.");
        }
        return true;
    }

    private static bool PrepareDraw(ShaderPreparationContext ctx, ShaderPreviewDraw draw, int operationIndex)
    {
        var pass = draw.Pass;
        try
        {
            PrepareInputs(ctx, draw, draw.Output);
            PrepareTexelSizeCompanions(ctx, draw, pass);

            if (draw.InstancedPass != null && !ReferenceEquals(draw.InstancedPass, pass))
            {
                try
                {
                    var instDraw = draw with { Pass = draw.InstancedPass };
                    PrepareInputs(ctx, instDraw, draw.Output);
                    PrepareTexelSizeCompanions(ctx, draw, draw.InstancedPass);
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    ctx.Diagnostics.RecordDiagnostic(
                        "InstancedPassInputsSkipped",
                        "ResourceAndBindingValidation",
                        $"Skipped instanced variant for '{draw.InstancedPass.PassName}': {error.Message}",
                        ShaderPreparationDiagnosticSeverity.Info,
                        draw.InstancedPass.PassName);
                    ctx.Operations[operationIndex] = draw with { InstancedPass = null };
                }
            }

            if (draw.Output is { } output)
            {
                ValidateOutputTarget(ctx, draw, pass, output);
                ctx.RenderedTargets.Add(output);
            }
            if (draw.AdditionalOutputs is { Count: > 0 } extraOutputs)
            {
                foreach (var extra in extraOutputs)
                {
                    ValidateOutputTarget(ctx, draw, pass, extra);
                    ctx.RenderedTargets.Add(extra);
                }
            }
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException)
        {
            throw new NotSupportedException($"{pass.ShaderName} · {pass.LightMode} {pass.PassName}. {error.Message}", error);
        }
        return true;
    }

    private static void PrepareTexelSizeCompanions(ShaderPreparationContext ctx, ShaderPreviewDraw draw, LegacyShaderPreviewPass pass)
    {
        foreach (var stage in pass.Stages)
        {
            var buffers = stage.Buffers;
            for (int b = 0; b < buffers.Length; b++)
            {
                var parameters = buffers[b].Parameters;
                for (int p = 0; p < parameters.Length; p++)
                {
                    string name = parameters[p].Name;
                    if (!name.EndsWith("_TexelSize", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string slot = name[..^"_TexelSize".Length];
                    string textureName = draw.TextureSource(slot);
                    if (draw.Inputs?.ContainsKey(slot) != true && !ctx.Textures.ContainsKey(textureName) && !ctx.Captures.Contains(textureName) &&
                        (ctx.Reader.TextureDefaults.ContainsKey(textureName) || ctx.TextureSlots.ContainsKey(textureName)))
                    {
                        PrepareTexture(ctx, textureName, ShaderPreviewTextureDimension.Texture2D);
                    }
                }
            }
        }
    }

    private static void ValidateOutputTarget(
        ShaderPreparationContext ctx,
        ShaderPreviewDraw draw,
        LegacyShaderPreviewPass pass,
        ShaderPreviewRenderTarget target)
    {
        int maxSize = target.ArraySize == 1 ? ShaderPreviewService.MaxDrawTargetSize : ShaderPreviewService.RenderSize;
        bool depthIndependent = draw.UseSceneDepthForOutput ||
            (pass.State.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off && pass.State.Stencil == null);
        if ((!depthIndependent && ((draw.Geometry ?? ctx.Geometry) != ShaderPreviewGeometry.ScreenQuad || pass.State.ZWrite)) ||
            target.Size <= 0 || target.Size > maxSize || target.Height <= 0 || target.Height > maxSize ||
            target.MipLevels != 1 || target.ArraySize <= 0 ||
            (target.ArraySize > 1 && !depthIndependent))
        {
            throw new NotSupportedException($"Unsupported state for render target '{target.Name}'.");
        }
    }

    private static void PrepareTexture(ShaderPreparationContext ctx, string name, ShaderPreviewTextureDimension dimension)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        bool image = dimension == ShaderPreviewTextureDimension.Texture2D;
        var pipelineProvider = ctx.PipelineProvider;
        var reader = ctx.Reader;
        var material = ctx.Material;
        var cameraTextures = ctx.CameraTextures;
        var textures = ctx.Textures;
        var textureSlots = ctx.TextureSlots;

        if (ctx.SceneCameraTextures && pipelineProvider.Kind == RenderPipelineKind.Hdrp && IsHdrpSceneCameraResource(name))
        {
            // TEXTURE2D_X can be a single-slice texture array even in a mono player.
            if (!image && dimension != ShaderPreviewTextureDimension.Texture2DArray)
            {
                throw new NotSupportedException($"HDRP camera resource '{name}' cannot bind to a {dimension} texture.");
            }
            cameraTextures.Add(name);
            return;
        }
        if (cameraTextures.Contains(name) || ImageEffectPreview.ProvidesTexture(ctx.ImageEffect, name) ||
            ctx.ImageEffect == ImageEffectPass.TemporalAntialiasing && name == TemporalAntialiasingPreview.HistoryTexture)
        {
            var required = name == ImageEffectPreview.MainTexture && ctx.CameraPreview?.StereoLayout == ShaderPreviewStereoLayout.TextureArray
                ? ShaderPreviewTextureDimension.Texture2DArray : ShaderPreviewTextureDimension.Texture2D;
            if (dimension != required)
            {
                throw new InvalidDataException($"The preview's camera texture '{name}' requires a {required} binding.");
            }
            return;
        }
        if (ctx.Captures.Contains(name))
        {
            if (!image)
            {
                throw new InvalidDataException($"GrabPass texture '{name}' must be a 2D resource.");
            }
            return;
        }
        if (textures.TryGetValue(name, out var prepared))
        {
            if (prepared.Dimension != dimension)
            {
                throw new InvalidDataException($"Conflicting texture dimensions for '{name}'.");
            }
            return;
        }

        bool hasBoundMaterialTexture = material != null && textureSlots.TryGetValue(name, out var boundSlot) && !boundSlot.m_Texture.IsNull;
        if (ctx.SceneCameraTextures && !ctx.IsBuiltInPipeline && pipelineProvider.Kind != RenderPipelineKind.Hdrp && image && !hasBoundMaterialTexture &&
            (UrpPipelineRules.IsCameraDepthInput(name) || UrpPipelineRules.IsCameraColorInput(name, textureSlots, reader) || name == "_ColorPyramidTexture"))
        {
            cameraTextures.Add(name);
            return;
        }

        bool slotLinear = ctx.LinearColorSpace && !ShaderTextureDecoder.IsDataTextureSlot(name);
        ShaderPreviewTexture? texture = null;
        if (hasBoundMaterialTexture && material != null && textureSlots.TryGetValue(name, out var slot))
        {
            if (ShaderDefaultTextureResolver.IsRuntimeRenderTextureReference(slot.m_Texture, material.assetsFile, ctx.LoadExternalSources, ctx.CancellationToken))
            {
                texture = dimension == ShaderPreviewTextureDimension.Texture2D
                    ? ShaderDefaultTextureResolver.CreateSolidTexture([0, 0, 0, 255], 1)
                    : (reader.TextureDefaults.TryGetValue(name, out string? rtDeclared)
                        ? ShaderDefaultTextureResolver.CreateDeclaredTexture(name, rtDeclared, dimension, slotLinear, pipelineProvider, ctx.SceneCameraTextures)
                        : SoftUniformDefaults.CreateDefaultTexture(name, dimension, ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear, ctx.SceneCameraTextures));
                ctx.Diagnostics.RecordFallbackNote($"Substituted neutral fallback texture for runtime RenderTexture slot '{name}'");
            }
            else
            {
                try
                {
                    var asset = ctx.Resolve(material.assetsFile, slot.m_Texture);
                    if ((reader.Name is "GUI/Text Shader" or "Font") && image && name == "_MainTex" &&
                        asset is Texture2D { m_Width: 0, m_Height: 0, image_data.Size: 0 } atlas)
                    {
                        try
                        {
                            var font = DynamicFontMaterialPreview.FindOwner(material, atlas, ctx.ResolveAsset, ctx.CancellationToken);
                            texture = DynamicFontMaterialPreview.CreateSample(font);
                            ctx.SampleFontName = font.m_Name;
                            ctx.Geometry = ShaderPreviewGeometry.Plane;
                        }
                        catch (Exception fontEx) when (fontEx is InvalidDataException or NotSupportedException or IOException)
                        {
                            texture = ShaderDefaultTextureResolver.CreateSolidTexture([255, 255, 255, 255], 1);
                            string fontDetail = $"Dynamic font atlas '{atlas.m_Name}' has no baked pixels ({fontEx.GetType().Name}: {fontEx.Message}); bound neutral fallback texture";
                            ctx.Diagnostics.RecordFallbackNote(fontDetail);
                            ctx.Diagnostics.RecordDiagnostic("DynamicFontAtlasFallback", "ResourceAndBindingValidation", fontDetail, ShaderPreparationDiagnosticSeverity.Warning);
                            ctx.Diagnostics.RecordIncompatibility(new ShaderVariantIncompatibility(
                                ShaderResourceIncompatibilityKind.MissingTextureBinding,
                                name,
                                Stage: "Pixel",
                                Detail: fontDetail));
                        }
                    }
                    else
                    {
                        texture = ShaderTextureDecoder.ReadTexture(asset, dimension, linearColorSpace: slotLinear, cache: ctx.Cache);
                    }
                }
                catch (Exception ex) when (ctx.SceneCameraTextures && ex is IOException or InvalidDataException or NotSupportedException)
                {
                    throw new Scene3DMaterialTextureException(
                        $"Material '{material.m_Name}', texture '{name}' (FileID {slot.m_Texture.m_FileID}, PathID {slot.m_Texture.m_PathID}): {ex.Message}", ex);
                }
                catch (Exception ex) when (pipelineProvider.Kind != RenderPipelineKind.Hdrp
                    && ex is NotSupportedException or InvalidDataException
                    && (pipelineProvider.AllowSoftUniformFallbacks || !ShaderDefaultTextureResolver.IsPrimaryColorTexture(name)))
                {
                    string decodeDetail = $"Texture slot '{name}' could not be decoded ({ex.GetType().Name}: {ex.Message}); bound fallback default";
                    Logger.Warning($"Material texture '{name}' could not be read for the shader view: {ex.Message}");
                    ctx.Diagnostics.RecordFallbackNote(decodeDetail);
                    ctx.Diagnostics.RecordDiagnostic("TextureDecodeFallback", "ResourceAndBindingValidation", decodeDetail, ShaderPreparationDiagnosticSeverity.Warning);
                    ctx.Diagnostics.RecordIncompatibility(new ShaderVariantIncompatibility(
                        ShaderResourceIncompatibilityKind.MissingTextureBinding,
                        name,
                        Stage: "Pixel",
                        Detail: decodeDetail));
                }
            }
        }

        bool useReversedZDefaults = ctx.SceneCameraTextures;
        if (texture != null)
        {
            // Resolved from material slot.
        }
        else if (ctx.CameraPreview?.CreateSceneTexture(name, dimension) is { } sceneTexture)
        {
            texture = sceneTexture;
        }
        else if (reader.TextureDefaults.TryGetValue(name, out string? declared))
        {
            texture = ShaderDefaultTextureResolver.CreateDeclaredTexture(name, declared, dimension, slotLinear, pipelineProvider, useReversedZDefaults);
        }
        else if (pipelineProvider.TryProvideDefaultTexture(name, dimension, ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear, useReversedZDefaults, ctx.LinearColorSpace) is { } pipelineTexture)
        {
            texture = pipelineTexture;
            if (image && name == "_GUIClipTexture")
            {
                ctx.Values.TryAdd("_Color", NumericsVector4.One);
            }
        }
        else if (image && ctx.ImageEffect == ImageEffectPass.Bokeh && name == ImageEffectPreview.BokehAperture)
        {
            texture = material != null && textureSlots.TryGetValue(ImageEffectPreview.MainTexture, out var aperture) && !aperture.m_Texture.IsNull
                ? ShaderTextureDecoder.ReadTexture(ctx.Resolve(material.assetsFile, aperture.m_Texture), dimension, linearColorSpace: false, cache: ctx.Cache)
                : ImageEffectPreview.CreateBokehAperture();
        }
        else if (pipelineProvider.Kind != RenderPipelineKind.Hdrp && (pipelineProvider.AllowSoftUniformFallbacks
            || ctx.SceneCameraTextures
            || (hasBoundMaterialTexture && !ShaderDefaultTextureResolver.IsPrimaryColorTexture(name))))
        {
            texture = SoftUniformDefaults.CreateDefaultTexture(name, dimension, ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear, useReversedZDefaults);
            ctx.Diagnostics.RecordFallbackNote($"Substituted neutral default texture for unbound slot '{name}'");
        }
        else
        {
            throw new NotSupportedException($"No material texture or scene resource is available for '{name}'.");
        }

        textures.Add(name, texture);
    }

    private static bool IsHdrpSceneCameraResource(string name) =>
        HdrpPipelineRules.IsHdrpCameraResourceInput(name) || name == "_DepthPyramidTexture";
}

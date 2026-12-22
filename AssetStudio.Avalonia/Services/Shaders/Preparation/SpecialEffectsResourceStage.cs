using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 16 (Special Effects &amp; Pipeline Operation Post-Processing): isolated terrain resource loading,
/// TMP/UIElements atlases, Camera/PostFX v1 &amp; v2, Volumetric, SplashShadow, LegacyLightEffects,
/// CustomRenderTexture, TreeBillboard, Always-only image-effect selection, RainRipple, and
/// <see cref="IRenderPipelineProvider.PostProcessOperations"/>.
/// </summary>
internal static class SpecialEffectsResourceStage
{
    internal static void PrepareIsolatedTerrain(ShaderPreparationContext ctx)
    {
        if (ctx.Shader != null && ctx.TerrainPass is { } terrain)
        {
            ctx.TerrainMesh = TerrainShaderPreview.Prepare(
                ctx.Shader,
                terrain,
                ctx.Values,
                ctx.Textures,
                ctx.ResolveAsset,
                ctx.Resolve<AssetStudio.Object>,
                ctx.Resolve<Texture>,
                ctx.CancellationToken,
                out var terrainArrays);
            ctx.TerrainArrays = terrainArrays;
            if (ctx.TerrainMesh != null)
            {
                ctx.Geometry = ShaderPreviewGeometry.Terrain;
            }
        }
    }

    internal static void RewriteOperationsAndPostProcess(ShaderPreparationContext ctx)
    {
        var shader = ctx.Shader;
        var reader = ctx.Reader;
        var material = ctx.Material;
        var values = ctx.Values;
        var textures = ctx.Textures;
        var operations = ctx.Operations;
        var lights = ctx.Lights;
        var cameraPreview = ctx.CameraPreview;
        int renderSize = ShaderPreviewService.RenderSize;

        if (ctx.TextShader && material == null)
        {
            textures.Add(ImageEffectPreview.MainTexture, TextMeshProShaderPreview.CreateGlyphAtlas(values));
        }
        if (ctx.UiElements)
        {
            SerializedGuiShaderPreview.PrepareUiElements(values, textures, renderSize);
        }

        ImageEffectPass? imageEffect = null;
        if (cameraPreview != null && shader != null)
        {
            operations = [.. cameraPreview.Prepare(operations, values, textures, renderSize)];
            if (ctx.SceneEffect != null)
            {
                operations = [.. ScenePostProcessingPreview.Prepare(shader, reader.Name, operations, values, textures,
                    ctx.ResolveAsset, ctx.Resolve<Texture>, renderSize, ctx.CancellationToken)];
            }
            if (ctx.VolumetricEffect != null)
            {
                operations = [.. VolumetricCameraPreview.Prepare(shader, reader.Name, operations, textures,
                    renderSize, ctx.CancellationToken)];
            }
            if (ctx.TerrainArrays != null)
            {
                operations = [SingleDraw(operations) with { VectorArrays = ctx.TerrainArrays }];
            }
            PostProcessingV2Preview.LoadResources(reader.Name, shader, values, textures, renderSize,
                ctx.ResolveAsset, ctx.Resolve<MonoScript>, ctx.Resolve<Texture>, ctx.CancellationToken);
            if (PostProcessingV2MonitorPreview.Handles(reader.Name))
            {
                operations = [.. PostProcessingV2MonitorPreview.Prepare(shader, reader.Name, SingleDraw(operations),
                    ctx.ResolvePostProcessingResources(), renderSize, ctx.Resolve<AssetStudio.Object>, ctx.Resolve<Shader>,
                    copy => ShaderPreviewService.Prepare(copy, null, ctx.LoadExternalSources, ctx.ResolveAsset, ctx.CancellationToken, lights))];
            }
            else if (reader.Name == PostProcessingV2ReflectionPreview.Name)
            {
                operations = [.. PostProcessingV2ReflectionPreview.Prepare(shader, ExtractDrawsArray(operations),
                    ctx.ResolvePostProcessingResources(), values, textures, renderSize, ctx.Resolve<AssetStudio.Object>, ctx.Resolve<Texture>)];
            }
            else if (reader.Name == PostProcessingV2MultiScalePreview.Name)
            {
                operations = [.. PostProcessingV2MultiScalePreview.Prepare(shader, ExtractDrawsArray(operations),
                    ctx.ResolvePostProcessingResources(), renderSize, ctx.Resolve<AssetStudio.Object>)];
            }
            ctx.Geometry = ShaderPreviewGeometry.ScreenQuad;
            imageEffect = cameraPreview.Effect;
        }
        else if (shader != null && SplashShadowPreview.IsShadowEffect(reader.Name))
        {
            operations = [.. SplashShadowPreview.Prepare(shader, reader.Name, CastDrawsArray(operations), lights[0], renderSize, ctx.CancellationToken)];
        }
        else if (shader != null && LegacyLightEffectsPreview.IsLightEffect(reader.Name))
        {
            var effect = LegacyLightEffectsPreview.Prepare(shader, reader.Name, CastSingleDraw(operations),
                ctx.ResolveAsset, ctx.Resolve<AssetStudio.Object>, ctx.Resolve<Texture>, ctx.CancellationToken);
            textures.Add(effect.TextureName, effect.Texture);
            operations = [.. effect.Draws];
            ctx.Geometry = ShaderPreviewGeometry.ScreenQuad;
        }
        else if (operations is [ShaderPreviewDraw update] && CustomRenderTexturePreview.UsesUpdateZones(update))
        {
            operations = [CustomRenderTexturePreview.Prepare(update, renderSize)];
            ctx.Geometry = ShaderPreviewGeometry.ScreenQuad;
        }
        else if (shader != null && material == null && reader.Name == TreeBillboardPreview.ShaderName)
        {
            TreeBillboardPreview.Prepare(shader, values, textures, ctx.Resolve<Shader>, ctx.Resolve<Texture>, ctx.CancellationToken);
        }
        else if (ctx.PipelineProvider.Kind != RenderPipelineKind.Hdrp
            && ctx.Geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
            && AreAllAlwaysModeDraws(operations))
        {
            // An image effect chooses a pass for its blit. Its passes are not successive draws on the material sphere.
            var draws = CastDrawsArray(operations);
            var cameraPasses = new List<ShaderPreviewDraw>(draws.Length);
            for (int i = 0; i < draws.Length; i++)
            {
                var texturesInPass = draws[i].Pass.Fragment.Textures;
                for (int t = 0; t < texturesInPass.Length; t++)
                {
                    if (BuiltInLightingPreview.IsSurfaceTexture(texturesInPass[t].Name))
                    {
                        cameraPasses.Add(draws[i]);
                        break;
                    }
                }
            }
            if (cameraPasses.Count > 0)
            {
                // The legacy light prepass has separate encoded and linear accumulation passes.
                // The preview displays the linear light buffer.
                ShaderPreviewDraw? draw = cameraPasses.Count == 1 ? cameraPasses[0] : null;
                if (draw == null)
                {
                    for (int i = 0; i < cameraPasses.Count; i++)
                    {
                        var candidate = cameraPasses[i];
                        if (ContainsKeyword(candidate.Pass.Keywords, "DIRECTIONAL") && candidate.Pass.State is
                            { Blend: true, Source: ShaderPreviewBlend.One, Destination: ShaderPreviewBlend.One })
                        {
                            draw = candidate;
                            break;
                        }
                    }
                }
                if (draw == null)
                {
                    throw new NotSupportedException($"'{reader.Name}' requires a camera driver to choose its fullscreen pass.");
                }
                ctx.Geometry = ShaderPreviewGeometry.ScreenQuad;
                operations = [draw];
            }
            else
            {
                var (effectDraws, effectPass) = ImageEffectPreview.SelectDraws(draws, renderSize);
                if (effectDraws != null && effectPass is { } selected)
                {
                    imageEffect = selected;
                    ctx.Geometry = selected == ImageEffectPass.ObjectMotion ? ShaderPreviewGeometry.Sphere : ShaderPreviewGeometry.ScreenQuad;
                    operations = [.. effectDraws];
                    ImageEffectPreview.SetParameters(selected, values, renderSize);
                }
            }
        }

        if (shader != null && ctx.Unity2019_3 && RainRipplePreview.Handles(reader.Name))
        {
            RainRipplePreview.AddRipplePass(shader, material, operations, textures,
                ctx.LoadExternalSources, ctx.ResolveAsset, ctx.CancellationToken);
        }

        ctx.ImageEffect = imageEffect;
        ctx.Operations = [.. ctx.PipelineProvider.PostProcessOperations(reader, ctx.SubShader, operations, lights, values, textures, renderSize)];
    }

    private static bool AreAllAlwaysModeDraws(List<ShaderPreviewOperation> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not ShaderPreviewDraw draw || !draw.Pass.LightMode.Equals("Always", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static ShaderPreviewDraw SingleDraw(List<ShaderPreviewOperation> operations)
    {
        ShaderPreviewDraw? found = null;
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is ShaderPreviewDraw draw)
            {
                if (found != null)
                {
                    throw new InvalidOperationException("Sequence contains more than one matching element.");
                }
                found = draw;
            }
        }
        return found ?? throw new InvalidOperationException("Sequence contains no matching element.");
    }

    private static ShaderPreviewDraw CastSingleDraw(List<ShaderPreviewOperation> operations)
    {
        if (operations.Count != 1)
        {
            throw new InvalidOperationException("Sequence does not contain exactly one element.");
        }
        return (ShaderPreviewDraw)operations[0];
    }

    private static ShaderPreviewDraw[] CastDrawsArray(List<ShaderPreviewOperation> operations)
    {
        var draws = new ShaderPreviewDraw[operations.Count];
        for (int i = 0; i < operations.Count; i++)
        {
            draws[i] = (ShaderPreviewDraw)operations[i];
        }
        return draws;
    }

    private static ShaderPreviewDraw[] ExtractDrawsArray(List<ShaderPreviewOperation> operations)
    {
        var draws = new List<ShaderPreviewDraw>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is ShaderPreviewDraw draw)
            {
                draws.Add(draw);
            }
        }
        return draws.Count == 0 ? [] : draws.ToArray();
    }

    private static bool ContainsKeyword(IReadOnlyList<string> keywords, string target)
    {
        for (int i = 0; i < keywords.Count; i++)
        {
            if (string.Equals(keywords[i], target, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}

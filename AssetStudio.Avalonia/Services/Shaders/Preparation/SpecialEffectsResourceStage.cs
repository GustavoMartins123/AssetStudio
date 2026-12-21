using System;
using System.Linq;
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
                operations = [operations.OfType<ShaderPreviewDraw>().Single() with { VectorArrays = ctx.TerrainArrays }];
            }
            PostProcessingV2Preview.LoadResources(reader.Name, shader, values, textures, renderSize,
                ctx.ResolveAsset, ctx.Resolve<MonoScript>, ctx.Resolve<Texture>, ctx.CancellationToken);
            if (PostProcessingV2MonitorPreview.Handles(reader.Name))
            {
                operations = [.. PostProcessingV2MonitorPreview.Prepare(shader, reader.Name, operations.OfType<ShaderPreviewDraw>().Single(),
                    ctx.ResolvePostProcessingResources(), renderSize, ctx.Resolve<AssetStudio.Object>, ctx.Resolve<Shader>,
                    copy => ShaderPreviewService.Prepare(copy, null, ctx.LoadExternalSources, ctx.ResolveAsset, ctx.CancellationToken, lights))];
            }
            else if (reader.Name == PostProcessingV2ReflectionPreview.Name)
            {
                operations = [.. PostProcessingV2ReflectionPreview.Prepare(shader, operations.OfType<ShaderPreviewDraw>().ToArray(),
                    ctx.ResolvePostProcessingResources(), values, textures, renderSize, ctx.Resolve<AssetStudio.Object>, ctx.Resolve<Texture>)];
            }
            else if (reader.Name == PostProcessingV2MultiScalePreview.Name)
            {
                operations = [.. PostProcessingV2MultiScalePreview.Prepare(shader, operations.OfType<ShaderPreviewDraw>().ToArray(),
                    ctx.ResolvePostProcessingResources(), renderSize, ctx.Resolve<AssetStudio.Object>)];
            }
            ctx.Geometry = ShaderPreviewGeometry.ScreenQuad;
            imageEffect = cameraPreview.Effect;
        }
        else if (shader != null && SplashShadowPreview.IsShadowEffect(reader.Name))
        {
            operations = [.. SplashShadowPreview.Prepare(shader, reader.Name, operations.Cast<ShaderPreviewDraw>().ToArray(), lights[0], renderSize, ctx.CancellationToken)];
        }
        else if (shader != null && LegacyLightEffectsPreview.IsLightEffect(reader.Name))
        {
            var effect = LegacyLightEffectsPreview.Prepare(shader, reader.Name, operations.Cast<ShaderPreviewDraw>().Single(),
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
            && operations.All(operation => operation is ShaderPreviewDraw draw && draw.Pass.LightMode.Equals("Always", StringComparison.OrdinalIgnoreCase)))
        {
            // An image effect chooses a pass for its blit. Its passes are not successive draws on the material sphere.
            var draws = operations.Cast<ShaderPreviewDraw>();
            var cameraPasses = draws.Where(draw => draw.Pass.Fragment.Textures.Any(texture =>
                BuiltInLightingPreview.IsSurfaceTexture(texture.Name))).ToArray();
            if (cameraPasses.Length > 0)
            {
                // The legacy light prepass has separate encoded and linear accumulation passes.
                // The preview displays the linear light buffer.
                var draw = cameraPasses.Length == 1 ? cameraPasses[0] : cameraPasses.FirstOrDefault(candidate =>
                    candidate.Pass.Keywords.Contains("DIRECTIONAL") && candidate.Pass.State is
                        { Blend: true, Source: ShaderPreviewBlend.One, Destination: ShaderPreviewBlend.One });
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
}

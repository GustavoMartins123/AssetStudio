using System;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 1: Shader identification, Unity version and light count validation, and special archetype classification
/// (PostProcessing, Volumetric, Camera, Terrain, TextMeshPro, GUI, UIElements, Shader Graph).
/// </summary>
internal static class ShaderIdentificationStage
{
    internal static readonly ShaderPreviewLight[] DefaultPreviewLights =
    [
        new(NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.7f, 0.65f)), new NumericsVector3(0.82f))
    ];

    internal static void Execute(ShaderPreparationContext ctx)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();

        ctx.Unity2019_3 = ctx.Shader?.version is [2019, 3, ..];
        ctx.WindowParallax = ctx.Unity2019_3 && ctx.Reader.Name == EffectPreviewAssets.WindowShader;

        var lights = ctx.RequestedLights ?? DefaultPreviewLights;
        if (lights.Count == 0 || lights.Count > 8)
        {
            throw new ArgumentException("The preview scene requires between one and eight directional lights.", nameof(lights));
        }
        ctx.Lights = lights;

        bool serialized = ctx.Reader is not LegacyShaderPreview;
        ctx.Serialized = serialized;

        var sceneEffect = ctx.Unity2019_3 ? ScenePostProcessingPreview.Find(ctx.Reader.Name) : null;
        var volumetricEffect = ctx.Unity2019_3 ? VolumetricCameraPreview.Find(ctx.Reader.Name) : null;
        var cameraPreview = sceneEffect ?? volumetricEffect ?? (ctx.Shader != null && serialized ? SerializedCameraShaderPreview.Find(ctx.Reader.Name) : null);
        var terrainPass = ctx.SceneOptions == null && SupportsBuiltInTerrainPreview(ctx.Shader) ? TerrainShaderPreview.Find(ctx.Reader.Name) : null;
        if (terrainPass is TerrainPreviewPass.Basemap or TerrainPreviewPass.Normalmap or TerrainPreviewPass.HeightCopy or TerrainPreviewPass.LayerChannel)
        {
            cameraPreview = new SerializedCameraShaderPreview(ctx.Reader.Name, [0], false);
        }

        ctx.SceneEffect = sceneEffect;
        ctx.VolumetricEffect = volumetricEffect;
        ctx.CameraPreview = cameraPreview;
        ctx.TerrainPass = terrainPass;
        ctx.DepthBlitSamples = cameraPreview?.DepthBlitSamples ?? 0;
        ctx.TextShader = serialized && TextMeshProShaderPreview.IsTextShader(ctx.Reader.Name);
        ctx.GuiShader = serialized && SerializedGuiShaderPreview.IsGuiDraw(ctx.Reader.Name);
        ctx.UiElements = ctx.Unity2019_3 && ctx.Reader.Name == SerializedGuiShaderPreview.UiElements;
        ctx.IsShaderGraph = ShaderGraphRules.IsShaderGraphShader(ctx.Reader.Name, ctx.Shader);
    }

    private static bool SupportsBuiltInTerrainPreview(Shader? shader) =>
        shader?.version is [> 5, ..] or [5, >= 5, ..];
}

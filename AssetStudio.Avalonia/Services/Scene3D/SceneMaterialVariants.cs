#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

// A retired wave retains its own key space even while the renderer starts another scene.
internal sealed class SceneMaterialVariants
{
    public readonly record struct EffectiveVariantPipelineOptions(
        int RendererIndex = -1,
        RenderPathKind RenderingPath = RenderPathKind.Unknown,
        int QualityLevel = -1,
        BuildTarget Platform = BuildTarget.NoTarget,
        bool IsLwrp = false,
        int SupportedLitShaderMode = -1,
        Scene3DUrpRendererSettings? UrpSettings = null,
        Scene3DHdrpFrameSettings? HdrpSettings = null,
        string EffectivePipelineSignature = "")
    {
        public static readonly EffectiveVariantPipelineOptions Default = new();
    }

    private readonly record struct VariantKey(
        Scene3DRealMaterialVariantKey BaseVariant,
        int FogMode,
        bool EnableShadows,
        bool EnableAdditionalLights,
        ShaderPreviewBackendKind? BackendKind,
        Scene3DUrpRendererSettings? UrpSettings,
        Scene3DHdrpFrameSettings? HdrpSettings);

    private readonly ConcurrentDictionary<VariantKey, int> _keys = new();
    private int _next;

    public SceneMaterialVariants(int initialKey = 0)
    {
        _next = initialKey;
    }

    public int CurrentKey => Volatile.Read(ref _next);

    public int ReserveKey() => Interlocked.Increment(ref _next);

    public static bool IsSpriteFallbackRenderItem(Scene3DRenderItem item) =>
        item != null
        && item.MaterialPathId == 0
        && string.IsNullOrEmpty(item.MaterialSourceFileName)
        && string.Equals(item.MaterialName, "Sprite", StringComparison.Ordinal)
        && item.IsUnlit
        && item.IsDoubleSided;

    public static int ResolveEffectiveFogMode(Scene3DPreviewSnapshot? snapshot) =>
        snapshot?.Environment is { FogEnabled: true, FogMode: > 0 } env
            ? env.FogMode
            : 0;

    public static (int FogMode, bool EnableShadows, bool EnableAdditionalLights, ShaderPreviewBackendKind? BackendKind) ResolveVariantKeyOptions(
        Scene3DPreviewSnapshot? snapshot,
        int? effectiveFogMode = null,
        ShaderPreviewBackendKind? backendKind = null) =>
        (
            effectiveFogMode ?? ResolveEffectiveFogMode(snapshot),
            Scene3DShaderWavePlanner.HasShadowCastingSceneLight(snapshot?.SceneLights),
            Scene3DShaderWavePlanner.CountSceneAdditionalLights(snapshot?.SceneLights) > 0,
            backendKind ?? ShaderPreviewRendererFactory.Default.PreferredBackend);

    public static EffectiveVariantPipelineOptions ResolveEffectivePipelineOptions(
        Scene3DPreviewSnapshot? snapshot,
        Scene3DCameraInfo? activeCamera = null,
        int? qualityLevelOverride = null)
    {
        var env = snapshot?.Environment;
        if (env == null)
        {
            return activeCamera == null && !qualityLevelOverride.HasValue
                ? EffectiveVariantPipelineOptions.Default
                : new EffectiveVariantPipelineOptions(
                    RendererIndex: activeCamera?.RendererIndex ?? -1,
                    RenderingPath: activeCamera?.RenderingPath ?? RenderPathKind.Unknown,
                    QualityLevel: qualityLevelOverride ?? -1,
                    SupportedLitShaderMode: Scene3DShaderPrepareOptions.ResolveEffectiveHdrpLitShaderMode(null, activeCamera?.Hdrp));
        }

        var descriptor = env.PipelineDescriptor;
        int rendererIndex = activeCamera is { RendererIndex: >= 0 } cam
            ? cam.RendererIndex
            : descriptor?.DefaultRendererIndex ?? -1;
        var renderingPath = env.ResolveRenderingPathForCamera(activeCamera);
        int qualityLevel = qualityLevelOverride ?? (descriptor != null ? descriptor.ActiveQualityLevelIndex : -1);
        var platform = descriptor?.Platform ?? BuildTarget.NoTarget;
        bool isLwrp = descriptor?.Family == RenderPipelineFamily.Lwrp
            || string.Equals(env.ActiveRenderPipeline, PlayerRenderPipelineSettings.Lightweight, StringComparison.OrdinalIgnoreCase);
        var urpSettings = env.ResolveUrpSettingsForCamera(activeCamera);
        var hdrpSettings = Scene3DShaderPrepareOptions.ResolveHdrpSettingsForCamera(env.HdrpSettings, activeCamera?.Hdrp);
        int supportedLitShaderMode = Scene3DShaderPrepareOptions.ResolveEffectiveHdrpLitShaderMode(hdrpSettings ?? env.HdrpSettings, activeCamera?.Hdrp);
        string signature = env.ComputeEffectivePipelineSignature(activeCamera, qualityLevelOverride);

        return new EffectiveVariantPipelineOptions(
            RendererIndex: rendererIndex,
            RenderingPath: renderingPath,
            QualityLevel: qualityLevel,
            Platform: platform,
            IsLwrp: isLwrp,
            SupportedLitShaderMode: supportedLitShaderMode,
            UrpSettings: urpSettings,
            HdrpSettings: hdrpSettings,
            EffectivePipelineSignature: signature);
    }

    public bool TryGetRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask)
    {
        var defaults = ResolveVariantKeyOptions(snapshot: null);
        return TryGetRealMaterialKey(
            item,
            declaredLightmaps,
            uses2DRenderer,
            defaults.FogMode,
            defaults.EnableShadows,
            defaults.EnableAdditionalLights,
            defaults.BackendKind,
            EffectiveVariantPipelineOptions.Default,
            out key,
            out isLightmapped,
            out hasDirLightmap,
            out hasShadowMask);
    }

    public bool TryGetRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        int fogMode,
        bool enableShadows,
        bool enableAdditionalLights,
        ShaderPreviewBackendKind? backendKind,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask) =>
        TryGetRealMaterialKey(
            item,
            declaredLightmaps,
            uses2DRenderer,
            fogMode,
            enableShadows,
            enableAdditionalLights,
            backendKind,
            EffectiveVariantPipelineOptions.Default,
            out key,
            out isLightmapped,
            out hasDirLightmap,
            out hasShadowMask);

    public bool TryGetRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        int fogMode,
        bool enableShadows,
        bool enableAdditionalLights,
        ShaderPreviewBackendKind? backendKind,
        EffectiveVariantPipelineOptions pipelineOptions,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask)
    {
        key = 0;
        isLightmapped = false;
        hasDirLightmap = false;
        hasShadowMask = false;
        if (IsSpriteFallbackRenderItem(item)) return false;
        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0) return false;

        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var baseKey = item.MaterialPathId != 0
            ? (string.IsNullOrEmpty(item.MaterialAssetId)
                ? Scene3DEditKey.Create(materialFile, item.MaterialPathId)
                : new Scene3DEditKey(item.MaterialAssetId, item.MaterialPathId))
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);

        isLightmapped = declaredLightmaps.TryGetValue(item.LightmapIndex, out var lightmap);
        hasDirLightmap = lightmap?.DirLightmap.IsValid == true;
        hasShadowMask = lightmap?.ShadowMask.IsValid == true;

        var variantKey = new Scene3DRealMaterialVariantKey(
            baseKey,
            item.TerrainDataId,
            uses2DRenderer,
            isLightmapped,
            hasDirLightmap,
            hasShadowMask,
            pipelineOptions.RendererIndex,
            pipelineOptions.RenderingPath,
            pipelineOptions.QualityLevel,
            pipelineOptions.Platform,
            pipelineOptions.IsLwrp,
            pipelineOptions.SupportedLitShaderMode,
            pipelineOptions.EffectivePipelineSignature ?? string.Empty);
        var fullKey = new VariantKey(
            variantKey,
            fogMode,
            enableShadows,
            enableAdditionalLights,
            backendKind,
            pipelineOptions.UrpSettings,
            pipelineOptions.HdrpSettings);
        key = _keys.GetOrAdd(fullKey, static (_, variants) => variants.ReserveKey(), this);
        return true;
    }

}

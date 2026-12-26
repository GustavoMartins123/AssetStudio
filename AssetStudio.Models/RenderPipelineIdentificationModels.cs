#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;

namespace AssetStudio.Models;

public enum SettingProvenance : byte
{
    Default = 0,
    Inferred = 1,
    SerializedProven = 2
}

public readonly record struct ProvenancedValue<T>(T Value, SettingProvenance Provenance, string? Source = null);

public enum RenderPipelineFamily : byte
{
    Unknown = 0,
    BuiltIn = 1,
    Lwrp = 2,
    Urp = 3,
    Hdrp = 4,
    CustomSrp = 5
}

public enum RenderPathKind : byte
{
    Unknown = 0,
    VertexLit = 1,
    Forward = 2,
    ForwardPlus = 3,
    DeferredLegacy = 4,
    Deferred = 5,
    DeferredPlus = 6,
    Both = 7,
    Renderer2D = 8,
    Custom = 9
}

public enum GraphicsTierLevel : byte
{
    Tier1 = 0,
    Tier2 = 1,
    Tier3 = 2
}

public sealed record ResolvedQualityLevelInfo(
    int Index,
    string Name,
    bool HasCustomRenderPipeline,
    string? CustomRenderPipelineName,
    int PixelLightCount,
    int Shadows,
    int ShadowResolution,
    int ShadowCascades,
    float ShadowDistance,
    int AntiAliasing,
    float LodBias,
    int MaximumLodLevel,
    SettingProvenance Provenance);

public sealed record ResolvedGraphicsTierInfo(
    BuildTarget Platform,
    GraphicsTierLevel Tier,
    RenderPathKind RenderingPath,
    bool UseHdr,
    bool UseCascadedShadowMaps,
    bool UseReflectionProbeBlending,
    bool UseReflectionProbeBoxProjection,
    SettingProvenance Provenance);

public sealed record ResolvedRendererDescriptor(
    int Index,
    string Name,
    string ScriptClassName,
    RenderPathKind RenderingPath,
    bool Is2D,
    bool DecalsEnabled,
    int DecalTechnique,
    bool SsaoEnabled,
    bool AccurateGbufferNormals,
    bool IntermediateTextureMode,
    IReadOnlyList<string> FeatureClassNames,
    SettingProvenance Provenance)
{
    public IReadOnlyList<Scene3DRendererFeatureDescriptor> RendererFeatures { get; init; } = Array.Empty<Scene3DRendererFeatureDescriptor>();
}

public sealed record ResolvedPipelineConflict(
    string Category,
    string Message,
    string? ChosenSource = null,
    string? IgnoredSource = null);

public sealed record RenderPipelineDescriptor
{
    public RenderPipelineFamily Family { get; init; } = RenderPipelineFamily.Unknown;
    public string DisplayName { get; init; } = "Unknown";
    public string Generation { get; init; } = string.Empty;
    public RenderPathKind RenderingPath { get; init; } = RenderPathKind.Unknown;
    public string ColorSpace { get; init; } = "Unknown";
    public BuildTarget Platform { get; init; } = BuildTarget.NoTarget;
    public GraphicsTierLevel GraphicsTier { get; init; } = GraphicsTierLevel.Tier3;
    public int ActiveQualityLevelIndex { get; init; }
    public string ActiveQualityLevelName { get; init; } = string.Empty;
    public bool QualityOverrideActive { get; init; }
    public string? PipelineAssetName { get; init; }
    public string? PipelineScriptClassName { get; init; }
    public string? GlobalSettingsName { get; init; }
    public string? DefaultVolumeProfileName { get; init; }
    public int DefaultRendererIndex { get; init; }
    public IReadOnlyList<ResolvedRendererDescriptor> Renderers { get; init; } = Array.Empty<ResolvedRendererDescriptor>();
    public IReadOnlyList<ResolvedQualityLevelInfo> QualityLevels { get; init; } = Array.Empty<ResolvedQualityLevelInfo>();
    public IReadOnlyList<ResolvedGraphicsTierInfo> GraphicsTiers { get; init; } = Array.Empty<ResolvedGraphicsTierInfo>();
    public IReadOnlyList<string> RecoveredCustomFeatures { get; init; } = Array.Empty<string>();
    public IReadOnlyList<ResolvedPipelineConflict> Conflicts { get; init; } = Array.Empty<ResolvedPipelineConflict>();
    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SignatureFiles { get; init; } = Array.Empty<string>();

    public string FormatSummaryLabel()
    {
        var parts = new List<string>(5);
        string title = string.IsNullOrWhiteSpace(DisplayName) ? Family.ToString() : DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(Generation)
            && !title.Contains(Generation.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            title = $"{title} {Generation.Trim()}";
        }
        parts.Add(title);

        if (RenderingPath != RenderPathKind.Unknown)
        {
            parts.Add(RenderPathKindMapping.FormatDisplayName(RenderingPath));
        }

        if (!string.IsNullOrWhiteSpace(ColorSpace)
            && !string.Equals(ColorSpace, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(ColorSpace.Trim());
        }

        if (Family == RenderPipelineFamily.BuiltIn || GraphicsTiers.Count > 0)
        {
            parts.Add(GraphicsTier switch
            {
                GraphicsTierLevel.Tier1 => "Tier 1",
                GraphicsTierLevel.Tier2 => "Tier 2",
                _ => "Tier 3"
            });
        }

        if (!string.IsNullOrWhiteSpace(ActiveQualityLevelName))
        {
            parts.Add(ActiveQualityLevelName.Trim());
        }

        return string.Join(" • ", parts);
    }

    public string ComputeResolutionSignature()
    {
        var sb = new StringBuilder(512);
        RenderPipelineSignature.AppendByte(sb, (byte)Family);
        RenderPipelineSignature.AppendString(sb, Generation);
        RenderPipelineSignature.AppendByte(sb, (byte)RenderingPath);
        RenderPipelineSignature.AppendInt(sb, (int)Platform);
        RenderPipelineSignature.AppendByte(sb, (byte)GraphicsTier);
        RenderPipelineSignature.AppendInt(sb, ActiveQualityLevelIndex);
        RenderPipelineSignature.AppendString(sb, ActiveQualityLevelName);
        RenderPipelineSignature.AppendBool(sb, QualityOverrideActive);
        RenderPipelineSignature.AppendInt(sb, DefaultRendererIndex);
        RenderPipelineSignature.AppendString(sb, ColorSpace);
        RenderPipelineSignature.AppendString(sb, PipelineAssetName);
        RenderPipelineSignature.AppendString(sb, PipelineScriptClassName);
        RenderPipelineSignature.AppendString(sb, GlobalSettingsName);
        RenderPipelineSignature.AppendString(sb, DefaultVolumeProfileName);
        RenderPipelineSignature.AppendInt(sb, Renderers.Count);
        for (int i = 0; i < Renderers.Count; i++)
        {
            var r = Renderers[i];
            RenderPipelineSignature.AppendInt(sb, r.Index);
            RenderPipelineSignature.AppendString(sb, r.Name);
            RenderPipelineSignature.AppendString(sb, r.ScriptClassName);
            RenderPipelineSignature.AppendByte(sb, (byte)r.RenderingPath);
            RenderPipelineSignature.AppendBool(sb, r.Is2D);
            RenderPipelineSignature.AppendBool(sb, r.DecalsEnabled);
            RenderPipelineSignature.AppendInt(sb, r.DecalTechnique);
            RenderPipelineSignature.AppendBool(sb, r.SsaoEnabled);
            RenderPipelineSignature.AppendBool(sb, r.AccurateGbufferNormals);
            RenderPipelineSignature.AppendBool(sb, r.IntermediateTextureMode);
            RenderPipelineSignature.AppendByte(sb, (byte)r.Provenance);
            RenderPipelineSignature.AppendInt(sb, r.FeatureClassNames.Count);
            for (int f = 0; f < r.FeatureClassNames.Count; f++)
            {
                RenderPipelineSignature.AppendString(sb, r.FeatureClassNames[f]);
            }
            RenderPipelineSignature.AppendInt(sb, r.RendererFeatures.Count);
            for (int f = 0; f < r.RendererFeatures.Count; f++)
            {
                var feat = r.RendererFeatures[f];
                RenderPipelineSignature.AppendString(sb, feat.Name);
                RenderPipelineSignature.AppendString(sb, feat.ClassName);
                RenderPipelineSignature.AppendString(sb, feat.AssemblyName);
                RenderPipelineSignature.AppendInt(sb, (int)feat.Kind);
                RenderPipelineSignature.AppendBool(sb, feat.IsActive);
                RenderPipelineSignature.AppendInt(sb, feat.RenderPassEvent);
                RenderPipelineSignature.AppendInt(sb, feat.OrderIndex);
                RenderPipelineSignature.AppendInt(sb, (int)feat.SupportKind);
                RenderPipelineSignature.AppendString(sb, feat.Detail);
                RenderPipelineSignature.AppendInt(sb, unchecked((int)feat.LayerMask));
                RenderPipelineSignature.AppendInt(sb, feat.RenderQueueType);
                RenderPipelineSignature.AppendBool(sb, feat.OverrideDepthState);
                RenderPipelineSignature.AppendBool(sb, feat.WriteDepth);
                RenderPipelineSignature.AppendInt(sb, feat.DepthCompareFunction);
                RenderPipelineSignature.AppendBool(sb, feat.OverrideStencil);
                RenderPipelineSignature.AppendInt(sb, feat.StencilRef);
                RenderPipelineSignature.AppendInt(sb, feat.FullScreenRequirements);
                RenderPipelineSignature.AppendString(sb, feat.OverrideMaterial.EffectiveUniqueId);
                RenderPipelineSignature.AppendInt(sb, feat.FullScreenPassIndex);
            }
        }
        RenderPipelineSignature.AppendInt(sb, QualityLevels.Count);
        for (int i = 0; i < QualityLevels.Count; i++)
        {
            var q = QualityLevels[i];
            RenderPipelineSignature.AppendInt(sb, q.Index);
            RenderPipelineSignature.AppendString(sb, q.Name);
            RenderPipelineSignature.AppendBool(sb, q.HasCustomRenderPipeline);
            RenderPipelineSignature.AppendString(sb, q.CustomRenderPipelineName);
            RenderPipelineSignature.AppendInt(sb, q.PixelLightCount);
            RenderPipelineSignature.AppendInt(sb, q.Shadows);
            RenderPipelineSignature.AppendInt(sb, q.ShadowResolution);
            RenderPipelineSignature.AppendInt(sb, q.ShadowCascades);
            RenderPipelineSignature.AppendInt(sb, BitConverter.SingleToInt32Bits(q.ShadowDistance));
            RenderPipelineSignature.AppendInt(sb, q.AntiAliasing);
            RenderPipelineSignature.AppendInt(sb, BitConverter.SingleToInt32Bits(q.LodBias));
            RenderPipelineSignature.AppendInt(sb, q.MaximumLodLevel);
            RenderPipelineSignature.AppendByte(sb, (byte)q.Provenance);
        }
        RenderPipelineSignature.AppendInt(sb, GraphicsTiers.Count);
        for (int i = 0; i < GraphicsTiers.Count; i++)
        {
            var t = GraphicsTiers[i];
            RenderPipelineSignature.AppendInt(sb, (int)t.Platform);
            RenderPipelineSignature.AppendByte(sb, (byte)t.Tier);
            RenderPipelineSignature.AppendByte(sb, (byte)t.RenderingPath);
            RenderPipelineSignature.AppendBool(sb, t.UseHdr);
            RenderPipelineSignature.AppendBool(sb, t.UseCascadedShadowMaps);
            RenderPipelineSignature.AppendBool(sb, t.UseReflectionProbeBlending);
            RenderPipelineSignature.AppendBool(sb, t.UseReflectionProbeBoxProjection);
            RenderPipelineSignature.AppendByte(sb, (byte)t.Provenance);
        }
        RenderPipelineSignature.AppendInt(sb, RecoveredCustomFeatures.Count);
        for (int i = 0; i < RecoveredCustomFeatures.Count; i++)
        {
            RenderPipelineSignature.AppendString(sb, RecoveredCustomFeatures[i]);
        }
        return RenderPipelineSignature.ComputeSha256Hex(sb);
    }
}

public static class RenderPathKindMapping
{
    public static RenderPathKind FromBuiltInCameraRenderingPath(int cameraRenderingPath) => cameraRenderingPath switch
    {
        0 => RenderPathKind.VertexLit,
        1 => RenderPathKind.Forward,
        2 => RenderPathKind.DeferredLegacy,
        3 => RenderPathKind.Deferred,
        _ => RenderPathKind.Unknown
    };

    public static RenderPathKind FromTierSettingsRenderingPath(int tierRenderingPath) => tierRenderingPath switch
    {
        0 => RenderPathKind.VertexLit,
        1 => RenderPathKind.Forward,
        2 => RenderPathKind.DeferredLegacy,
        3 => RenderPathKind.Deferred,
        _ => RenderPathKind.Unknown
    };

    public static RenderPathKind FromUrpRenderingMode(int urpRenderingMode) => urpRenderingMode switch
    {
        0 => RenderPathKind.Forward,
        1 => RenderPathKind.Deferred,
        2 => RenderPathKind.ForwardPlus,
        3 => RenderPathKind.DeferredPlus,
        _ => RenderPathKind.Unknown
    };

    public static RenderPathKind FromHdrpSupportedLitShaderMode(int supportedLitShaderMode) => supportedLitShaderMode switch
    {
        0 => RenderPathKind.Forward,
        1 => RenderPathKind.Deferred,
        2 => RenderPathKind.Both,
        _ => RenderPathKind.Unknown
    };

    public static RenderPathKind ResolveBuiltInEffectivePath(int cameraRenderingPath, RenderPathKind tierRenderingPath)
    {
        var cameraPath = FromBuiltInCameraRenderingPath(cameraRenderingPath);
        return cameraPath != RenderPathKind.Unknown ? cameraPath : tierRenderingPath;
    }

    public static RenderPathKind ResolveHdrpCameraPath(int cameraLitShaderMode, int assetSupportedLitShaderMode)
    {
        var assetPath = FromHdrpSupportedLitShaderMode(assetSupportedLitShaderMode);
        if (assetPath == RenderPathKind.Both)
        {
            var cameraPath = FromHdrpSupportedLitShaderMode(cameraLitShaderMode);
            return cameraPath != RenderPathKind.Unknown ? cameraPath : RenderPathKind.Both;
        }

        return assetPath != RenderPathKind.Unknown
            ? assetPath
            : FromHdrpSupportedLitShaderMode(cameraLitShaderMode);
    }

    public static string FormatDisplayName(RenderPathKind path) => path switch
    {
        RenderPathKind.VertexLit => "VertexLit",
        RenderPathKind.Forward => "Forward",
        RenderPathKind.ForwardPlus => "Forward+",
        RenderPathKind.DeferredLegacy => "Deferred (Legacy)",
        RenderPathKind.Deferred => "Deferred",
        RenderPathKind.DeferredPlus => "Deferred+",
        RenderPathKind.Both => "Forward / Deferred",
        RenderPathKind.Renderer2D => "2D Renderer",
        RenderPathKind.Custom => "Custom",
        _ => "Unknown"
    };
}

internal static class RenderPipelineSignature
{
    internal static void AppendBool(StringBuilder sb, bool value)
    {
        sb.Append(value ? '1' : '0').Append('|');
    }

    internal static void AppendNullableBool(StringBuilder sb, bool? value)
    {
        sb.Append(value.HasValue ? (value.Value ? '1' : '0') : '?').Append('|');
    }

    internal static void AppendByte(StringBuilder sb, byte value)
    {
        sb.Append(value.ToString(CultureInfo.InvariantCulture)).Append('|');
    }

    internal static void AppendInt(StringBuilder sb, int value)
    {
        sb.Append(value.ToString(CultureInfo.InvariantCulture)).Append('|');
    }

    internal static void AppendSingle(StringBuilder sb, float value)
    {
        sb.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('|');
    }

    internal static void AppendString(StringBuilder sb, string? value)
    {
        if (value == null)
        {
            sb.Append("-1|");
            return;
        }

        sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('|');
    }

    internal static string ComputeSha256Hex(StringBuilder sb)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

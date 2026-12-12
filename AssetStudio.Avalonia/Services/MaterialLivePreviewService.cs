#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using AssetStudio;
using SkiaSharp;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

public enum LiveTextureOverrideMode
{
    KeepOriginal = 0,
    Clear = 1,
    Replace = 2
}

public sealed record MaterialLiveTexturePayload(
    int Width,
    int Height,
    byte[] RgbaBytes,
    bool HasAlpha);

public sealed class MaterialLivePreviewOverride
{
    public string MaterialSourceFileName { get; init; } = string.Empty;
    public long MaterialPathId { get; init; }
    public string MaterialName { get; init; } = string.Empty;
    public MaterialPbrSurface Surface { get; init; } = new();
    public System.Numerics.Vector4 Tint { get; init; } = new(1f, 1f, 1f, 1f);
    public System.Numerics.Vector4 UvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public float Metallic { get; init; }
    public float Roughness { get; init; } = 0.5f;
    public float AlphaCutoff { get; init; } = 0.5f;
    public int AlphaMode { get; init; } // 0=Opaque, 1=Mask, 2=Blend
    public bool IsUnlit { get; init; }
    public bool IsDoubleSided { get; init; }
    public bool IsToon { get; init; }
    public float NormalScale { get; init; } = 1f;
    public int MaskPackingKind { get; init; }
    public Scene3DShadingMode ShadingMode { get; init; } = Scene3DShadingMode.PbrApproximation;
    public System.Numerics.Vector3 EmissionColor { get; init; }

    public LiveTextureOverrideMode BaseColorTextureMode { get; init; } = LiveTextureOverrideMode.KeepOriginal;
    public MaterialLiveTexturePayload? BaseColorTexture { get; init; }
    public LiveTextureOverrideMode NormalTextureMode { get; init; } = LiveTextureOverrideMode.KeepOriginal;
    public MaterialLiveTexturePayload? NormalTexture { get; init; }
    public LiveTextureOverrideMode MaskTextureMode { get; init; } = LiveTextureOverrideMode.KeepOriginal;
    public MaterialLiveTexturePayload? MaskTexture { get; init; }
    public LiveTextureOverrideMode EmissionTextureMode { get; init; } = LiveTextureOverrideMode.KeepOriginal;
    public MaterialLiveTexturePayload? EmissionTexture { get; init; }
    public IReadOnlyDictionary<string, NumericsVector4> ShaderPropertyVectors { get; init; }
        = new Dictionary<string, NumericsVector4>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, float> ShaderPropertyFloats { get; init; }
        = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, MaterialLiveTexturePayload?> ShaderTextureOverrides { get; init; }
        = new Dictionary<string, MaterialLiveTexturePayload?>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, NumericsVector4> ShaderTextureTransforms { get; init; }
        = new Dictionary<string, NumericsVector4>(StringComparer.OrdinalIgnoreCase);
}

public static class MaterialLivePreviewService
{
    private static readonly string[] PreferredBaseColorTexSlotNames =
    {
        "_BaseMap",
        "_BaseColorMap",
        "_MainTex",
        "_UnlitColorMap",
        "_BaseColorMap0",
        "_AlbedoMap",
        "_Albedo",
        "_BaseColorTexture",
        "_Diffuse",
        "_DiffuseMap",
        "_DiffuseTex",
        "_MainTexture",
        "_BaseColorTex",
        "_AlbedoTex",
        "_Texture"
    };

    public static MaterialLivePreviewOverride BuildFromMergedProperties(
        string materialSourceFileName,
        long materialPathId,
        string materialName,
        string? shaderName,
        Dictionary<string, Color>? colors,
        Dictionary<string, float>? floats,
        Dictionary<string, UnityTexEnv>? texEnvs,
        HashSet<string>? keywords,
        Dictionary<string, string>? tags = null,
        int renderQueue = 0,
        LiveTextureOverrideMode baseMode = LiveTextureOverrideMode.KeepOriginal,
        MaterialLiveTexturePayload? baseTexture = null,
        LiveTextureOverrideMode normalMode = LiveTextureOverrideMode.KeepOriginal,
        MaterialLiveTexturePayload? normalTexture = null,
        LiveTextureOverrideMode maskMode = LiveTextureOverrideMode.KeepOriginal,
        MaterialLiveTexturePayload? maskTexture = null,
        LiveTextureOverrideMode emissionMode = LiveTextureOverrideMode.KeepOriginal,
        MaterialLiveTexturePayload? emissionTexture = null,
        ShaderPropertyMetadata? shaderMetadata = null,
        IReadOnlyDictionary<string, MaterialLiveTexturePayload?>? shaderTextureOverrides = null)
    {
        var normalizedColors = EnsureIgnoreCaseDictionary(colors);
        var normalizedFloats = EnsureIgnoreCaseDictionary(floats);
        var normalizedTexEnvs = EnsureIgnoreCaseDictionary(texEnvs);
        var normalizedKeywords = EnsureIgnoreCaseHashSet(keywords);
        var normalizedTags = EnsureIgnoreCaseDictionary(tags);

        var surface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            materialName ?? string.Empty,
            shaderName,
            normalizedColors,
            normalizedFloats,
            normalizedTexEnvs,
            normalizedKeywords,
            normalizedTags,
            renderQueue,
            shaderMetadata: shaderMetadata);

        var uvScaleOffset = ResolveUvScaleOffset(surface, normalizedTexEnvs);

        bool hasReplacedBaseTexture = baseMode == LiveTextureOverrideMode.Replace && baseTexture != null;
        if (hasReplacedBaseTexture || !AreUvTransformsClose(surface, uvScaleOffset))
        {
            surface = CloneSurfaceForLivePreview(surface, uvScaleOffset, forceRenderable: hasReplacedBaseTexture);
        }

        var tint = new System.Numerics.Vector4(
            Clamp01OrFallback(surface.BaseColor.X, 1f),
            Clamp01OrFallback(surface.BaseColor.Y, 1f),
            Clamp01OrFallback(surface.BaseColor.Z, 1f),
            Clamp01OrFallback(surface.BaseColor.W, 1f));

        float metallic = Clamp01OrFallback(surface.Metallic, 0f);
        float roughness = Clamp01OrFallback(surface.Roughness, 0.5f);
        float alphaCutoff = Clamp01OrFallback(surface.AlphaCutoff, 0.5f);
        int alphaMode = surface.AlphaMode switch
        {
            MaterialPbrAlphaMode.Mask => 1,
            MaterialPbrAlphaMode.Blend => 2,
            _ => 0
        };

        bool isUnlit = surface.IsUnlit || surface.Workflow == MaterialPbrWorkflow.Unlit;
        bool isDoubleSided = surface.IsDoubleSided
            || (normalizedFloats.TryGetValue("_RenderFace", out var renderFace) && float.IsFinite(renderFace) && renderFace < 0.5f);

        string effectiveShaderName = !string.IsNullOrWhiteSpace(shaderName)
            ? shaderName.Trim()
            : surface.ShaderName;

        bool isToon = !isUnlit && (
            surface.SubFamily == ShaderPreviewSubFamily.CustomToon
            || surface.Workflow == MaterialPbrWorkflow.ToonApproximation
            || HasToonShaderHint(effectiveShaderName));

        float normalScale = float.IsFinite(surface.NormalScale)
            ? Math.Clamp(surface.NormalScale, 0f, 4f)
            : 1f;

        int maskPackingKind = Scene3DSceneBuilder.MapMaskPackingKind(
            surface.MaskPacking,
            surface.MetallicRoughnessOrMaskSlot?.PropertyName);
        if (maskMode == LiveTextureOverrideMode.Replace && maskTexture != null && maskPackingKind == 0)
        {
            maskPackingKind = surface.Workflow == MaterialPbrWorkflow.HdrpMaskMap
                || MaterialPbrApproximationResolver.IsHdrpSubFamily(surface.SubFamily)
                ? 2
                : 1;
        }
        else if (maskMode == LiveTextureOverrideMode.Clear)
        {
            maskPackingKind = 0;
        }

        var emissionColor = new System.Numerics.Vector3(
            SanitizeNonNegative(surface.EmissionColor.X),
            SanitizeNonNegative(surface.EmissionColor.Y),
            SanitizeNonNegative(surface.EmissionColor.Z));

        var shadingMode = isUnlit
            ? Scene3DShadingMode.Unlit
            : (isToon ? Scene3DShadingMode.ToonApproximation : Scene3DShadingMode.PbrApproximation);

        return new MaterialLivePreviewOverride
        {
            MaterialSourceFileName = materialSourceFileName ?? string.Empty,
            MaterialPathId = materialPathId,
            MaterialName = materialName ?? string.Empty,
            Surface = surface,
            Tint = tint,
            UvScaleOffset = uvScaleOffset,
            Metallic = metallic,
            Roughness = roughness,
            AlphaCutoff = alphaCutoff,
            AlphaMode = alphaMode,
            IsUnlit = isUnlit,
            IsDoubleSided = isDoubleSided,
            IsToon = isToon,
            NormalScale = normalScale,
            MaskPackingKind = maskPackingKind,
            ShadingMode = shadingMode,
            EmissionColor = emissionColor,
            BaseColorTextureMode = baseMode,
            BaseColorTexture = baseMode == LiveTextureOverrideMode.Replace ? baseTexture : null,
            NormalTextureMode = normalMode,
            NormalTexture = normalMode == LiveTextureOverrideMode.Replace ? normalTexture : null,
            MaskTextureMode = maskMode,
            MaskTexture = maskMode == LiveTextureOverrideMode.Replace ? maskTexture : null,
            EmissionTextureMode = emissionMode,
            EmissionTexture = emissionMode == LiveTextureOverrideMode.Replace ? emissionTexture : null,
            ShaderPropertyVectors = BuildShaderPropertyVectors(normalizedColors),
            ShaderPropertyFloats = new Dictionary<string, float>(normalizedFloats, StringComparer.OrdinalIgnoreCase),
            ShaderTextureOverrides = shaderTextureOverrides == null
                ? new Dictionary<string, MaterialLiveTexturePayload?>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, MaterialLiveTexturePayload?>(shaderTextureOverrides, StringComparer.OrdinalIgnoreCase),
            ShaderTextureTransforms = BuildShaderTextureTransforms(normalizedTexEnvs)
        };
    }

    private static Dictionary<string, NumericsVector4> BuildShaderPropertyVectors(
        IReadOnlyDictionary<string, Color> colors)
    {
        var result = new Dictionary<string, NumericsVector4>(colors.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, color) in colors)
        {
            result[name] = new NumericsVector4(color.R, color.G, color.B, color.A);
        }
        return result;
    }

    private static Dictionary<string, NumericsVector4> BuildShaderTextureTransforms(
        IReadOnlyDictionary<string, UnityTexEnv> texEnvs)
    {
        var result = new Dictionary<string, NumericsVector4>(texEnvs.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, env) in texEnvs)
        {
            result[name + "_ST"] = new NumericsVector4(
                env.m_Scale.X,
                env.m_Scale.Y,
                env.m_Offset.X,
                env.m_Offset.Y);
        }
        return result;
    }

    public static bool MatchesSceneItem(Scene3DRenderItem? item, MaterialLivePreviewOverride? liveOverride)
    {
        if (item == null || liveOverride == null)
        {
            return false;
        }

        if (liveOverride.MaterialPathId != 0)
        {
            if (item.MaterialPathId != liveOverride.MaterialPathId)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(liveOverride.MaterialSourceFileName)
                || string.IsNullOrWhiteSpace(item.MaterialSourceFileName))
            {
                return true;
            }

            return string.Equals(
                GetFileNameCrossPlatform(item.MaterialSourceFileName),
                GetFileNameCrossPlatform(liveOverride.MaterialSourceFileName),
                StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(liveOverride.MaterialName)
            && string.Equals(item.MaterialName, liveOverride.MaterialName, StringComparison.OrdinalIgnoreCase);
    }

    public static MaterialLiveTexturePayload? TryDecodeImageFileToLivePayload(string imageFilePath, int maxDimension = 1024)
    {
        if (string.IsNullOrWhiteSpace(imageFilePath) || !File.Exists(imageFilePath))
        {
            return null;
        }

        try
        {
            using var decoded = SKBitmap.Decode(imageFilePath);
            return FromSkBitmap(decoded, maxDimension);
        }
        catch
        {
            return null;
        }
    }

    public static MaterialLiveTexturePayload? FromSkBitmap(SKBitmap? bitmap, int maxDimension = 1024)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        int clampedMax = Math.Max(1, maxDimension);
        SKBitmap source = bitmap;
        SKBitmap? resized = null;
        try
        {
            if (bitmap.Width > clampedMax || bitmap.Height > clampedMax)
            {
                ComputeBoundedDimensions(bitmap.Width, bitmap.Height, clampedMax, out int targetWidth, out int targetHeight);
                var resizedInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                resized = bitmap.Resize(resizedInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized == null || resized.Width <= 0 || resized.Height <= 0)
                {
                    return null;
                }
                source = resized;
            }

            int width = source.Width;
            int height = source.Height;
            var rgba = new byte[checked(width * height * 4)];
            source.CopyBgraPixelsTo(rgba);

            bool unpremultiply = source.AlphaType == SKAlphaType.Premul;
            bool hasAlpha = false;
            for (int i = 0; i + 3 < rgba.Length; i += 4)
            {
                byte b = rgba[i];
                byte g = rgba[i + 1];
                byte r = rgba[i + 2];
                byte a = rgba[i + 3];

                if (unpremultiply && a > 0 && a < byte.MaxValue)
                {
                    int half = a / 2;
                    r = (byte)Math.Min(255, (r * 255 + half) / a);
                    g = (byte)Math.Min(255, (g * 255 + half) / a);
                    b = (byte)Math.Min(255, (b * 255 + half) / a);
                }

                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = a;

                if (a < 250)
                {
                    hasAlpha = true;
                }
            }

            return new MaterialLiveTexturePayload(width, height, rgba, hasAlpha);
        }
        catch
        {
            return null;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    public static byte[]? EncodeSkBitmapToPngThumbnail(SKBitmap? bitmap, int maxSize = 72)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        int clampedMax = Math.Max(1, maxSize);
        SKBitmap source = bitmap;
        SKBitmap? resized = null;
        try
        {
            if (bitmap.Width > clampedMax || bitmap.Height > clampedMax)
            {
                ComputeBoundedDimensions(bitmap.Width, bitmap.Height, clampedMax, out int targetWidth, out int targetHeight);
                var resizedInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                resized = bitmap.Resize(resizedInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized == null || resized.Width <= 0 || resized.Height <= 0)
                {
                    return null;
                }
                source = resized;
            }

            using var image = SKImage.FromBitmap(source);
            using var encoded = image?.Encode(SKEncodedImageFormat.Png, 85);
            return encoded?.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    public static byte[]? TryEncodeImageFileToPngThumbnail(
        string imageFilePath,
        out int originalWidth,
        out int originalHeight)
        => TryEncodeImageFileToPngThumbnail(imageFilePath, 72, out originalWidth, out originalHeight);

    public static byte[]? TryEncodeImageFileToPngThumbnail(
        string imageFilePath,
        int maxSize,
        out int originalWidth,
        out int originalHeight)
    {
        originalWidth = 0;
        originalHeight = 0;
        if (string.IsNullOrWhiteSpace(imageFilePath) || !File.Exists(imageFilePath))
        {
            return null;
        }

        try
        {
            using var decoded = SKBitmap.Decode(imageFilePath);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                return null;
            }

            originalWidth = decoded.Width;
            originalHeight = decoded.Height;
            return EncodeSkBitmapToPngThumbnail(decoded, maxSize);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, T> EnsureIgnoreCaseDictionary<T>(Dictionary<string, T>? source)
    {
        if (source == null || source.Count == 0)
        {
            return new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        }

        if (ReferenceEquals(source.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return source;
        }

        var copy = new Dictionary<string, T>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in source)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
            {
                copy[kv.Key] = kv.Value;
            }
        }
        return copy;
    }

    private static HashSet<string> EnsureIgnoreCaseHashSet(HashSet<string>? source)
    {
        if (source == null || source.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        if (ReferenceEquals(source.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return source;
        }

        return new HashSet<string>(source, StringComparer.OrdinalIgnoreCase);
    }

    private static System.Numerics.Vector4 ResolveUvScaleOffset(
        MaterialPbrSurface surface,
        Dictionary<string, UnityTexEnv> texEnvs)
    {
        if (surface.BaseColorSlot != null)
        {
            return SanitizeUvScaleOffset(
                surface.BaseColorScale.X,
                surface.BaseColorScale.Y,
                surface.BaseColorOffset.X,
                surface.BaseColorOffset.Y);
        }

        foreach (var slotName in PreferredBaseColorTexSlotNames)
        {
            if (texEnvs.TryGetValue(slotName, out var env) && env != null)
            {
                return SanitizeUvScaleOffset(env.m_Scale.X, env.m_Scale.Y, env.m_Offset.X, env.m_Offset.Y);
            }
        }

        foreach (var kv in texEnvs)
        {
            if (kv.Value != null && !string.IsNullOrWhiteSpace(kv.Key) && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(kv.Key))
            {
                return SanitizeUvScaleOffset(kv.Value.m_Scale.X, kv.Value.m_Scale.Y, kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
            }
        }

        return SanitizeUvScaleOffset(
            surface.BaseColorScale.X,
            surface.BaseColorScale.Y,
            surface.BaseColorOffset.X,
            surface.BaseColorOffset.Y);
    }

    private static System.Numerics.Vector4 SanitizeUvScaleOffset(float sx, float sy, float ox, float oy)
    {
        float safeSx = float.IsFinite(sx) && MathF.Abs(sx) > 1e-5f ? sx : 1f;
        float safeSy = float.IsFinite(sy) && MathF.Abs(sy) > 1e-5f ? sy : 1f;
        float safeOx = float.IsFinite(ox) ? ox : 0f;
        float safeOy = float.IsFinite(oy) ? oy : 0f;
        return new System.Numerics.Vector4(safeSx, safeSy, safeOx, safeOy);
    }

    private static bool AreUvTransformsClose(MaterialPbrSurface surface, System.Numerics.Vector4 uvScaleOffset)
        => MathF.Abs(surface.BaseColorScale.X - uvScaleOffset.X) <= 1e-5f
            && MathF.Abs(surface.BaseColorScale.Y - uvScaleOffset.Y) <= 1e-5f
            && MathF.Abs(surface.BaseColorOffset.X - uvScaleOffset.Z) <= 1e-5f
            && MathF.Abs(surface.BaseColorOffset.Y - uvScaleOffset.W) <= 1e-5f;

    private static MaterialPbrSurface CloneSurfaceForLivePreview(
        MaterialPbrSurface source,
        System.Numerics.Vector4 uvScaleOffset,
        bool forceRenderable)
    {
        var baseSlot = source.BaseColorSlot;
        if (forceRenderable && baseSlot == null)
        {
            baseSlot = new MaterialPbrTextureSlot
            {
                PropertyName = "_BaseMap",
                Scale = new System.Numerics.Vector2(uvScaleOffset.X, uvScaleOffset.Y),
                Offset = new System.Numerics.Vector2(uvScaleOffset.Z, uvScaleOffset.W),
                HasAssignedTexture = true
            };
        }

        return new MaterialPbrSurface
        {
            MaterialName = source.MaterialName,
            ShaderName = source.ShaderName,
            ShaderFamily = source.ShaderFamily,
            SubFamily = source.SubFamily,
            SubFamilyLabel = source.SubFamilyLabel,
            Workflow = source.Workflow,
            AlphaMode = source.AlphaMode,
            IsUnlit = source.IsUnlit,
            IsDoubleSided = source.IsDoubleSided,
            IsFromShaderDefaults = source.IsFromShaderDefaults,
            CanRenderVisualPreview = forceRenderable || source.CanRenderVisualPreview,
            VisualPreviewUnavailableReason = forceRenderable ? null : source.VisualPreviewUnavailableReason,
            BaseColor = source.BaseColor,
            BaseColorScale = new System.Numerics.Vector2(uvScaleOffset.X, uvScaleOffset.Y),
            BaseColorOffset = new System.Numerics.Vector2(uvScaleOffset.Z, uvScaleOffset.W),
            Metallic = source.Metallic,
            Roughness = source.Roughness,
            Smoothness = source.Smoothness,
            MetallicRemapMin = source.MetallicRemapMin,
            MetallicRemapMax = source.MetallicRemapMax,
            SmoothnessRemapMin = source.SmoothnessRemapMin,
            SmoothnessRemapMax = source.SmoothnessRemapMax,
            AoRemapMin = source.AoRemapMin,
            AoRemapMax = source.AoRemapMax,
            NormalScale = source.NormalScale,
            OcclusionStrength = source.OcclusionStrength,
            EmissionColor = source.EmissionColor,
            AlphaCutoff = source.AlphaCutoff,
            ClearCoat = source.ClearCoat,
            ClearCoatRoughness = source.ClearCoatRoughness,
            SpecularColor = source.SpecularColor,
            Transmission = source.Transmission,
            Ior = source.Ior,
            MaskPacking = source.MaskPacking,
            BaseColorSlot = baseSlot,
            NormalSlot = source.NormalSlot,
            MetallicRoughnessOrMaskSlot = source.MetallicRoughnessOrMaskSlot,
            OcclusionSlot = source.OcclusionSlot,
            EmissionSlot = source.EmissionSlot,
            SpecularSlot = source.SpecularSlot,
            PreservedVisualChannels = source.PreservedVisualChannels,
            ApproximatedFeatures = source.ApproximatedFeatures,
            UnsupportedFeatures = source.UnsupportedFeatures,
            UnmappedTextureSlots = source.UnmappedTextureSlots
        };
    }

    private static bool HasToonShaderHint(string? shaderName)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return false;
        }

        return shaderName.Contains("toon", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("cel", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("mtoon", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("liltoon", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetFileNameCrossPlatform(string path)
    {
        var trimmed = path.Trim();
        int lastSlash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        return lastSlash >= 0 ? trimmed.Substring(lastSlash + 1) : trimmed;
    }

    private static void ComputeBoundedDimensions(int srcWidth, int srcHeight, int maxDim, out int dstWidth, out int dstHeight)
    {
        double scale = Math.Min((double)maxDim / srcWidth, (double)maxDim / srcHeight);
        dstWidth = Math.Max(1, (int)Math.Round(srcWidth * scale));
        dstHeight = Math.Max(1, (int)Math.Round(srcHeight * scale));
    }

    private static float Clamp01OrFallback(float value, float fallback)
        => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : fallback;

    private static float SanitizeNonNegative(float value)
        => float.IsFinite(value) ? Math.Max(0f, value) : 0f;
}

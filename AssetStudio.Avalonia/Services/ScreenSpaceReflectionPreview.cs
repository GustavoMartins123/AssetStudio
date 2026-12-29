#nullable enable
using System;
using System.Collections.Generic;
using NumericsMatrix = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct ScreenSpaceReflectionHiZDesc(
    int BaseWidth,
    int BaseHeight,
    int MipCount,
    bool ReversedZ)
{
    public static ScreenSpaceReflectionHiZDesc Create(int width, int height, bool reversedZ = true)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        int mips = 1;
        int dim = Math.Max(w, h);
        while (dim > 1)
        {
            dim >>= 1;
            mips++;
        }
        return new ScreenSpaceReflectionHiZDesc(w, h, mips, reversedZ);
    }
}

internal readonly record struct ScreenSpaceReflectionSceneInputs(
    GpuTextureHandle NormalRoughnessTexture,
    bool HasSceneNormalRoughness,
    float ResolvedDefaultSmoothness,
    bool UsedMaterialRoughness,
    GpuTextureHandle HiZDepthTexture,
    ScreenSpaceReflectionHiZDesc HiZDesc,
    GpuTextureHandle TemporalHistoryTexture,
    bool HasTemporalHistory,
    float TemporalStabilityWeight,
    NumericsMatrix PreviousViewProj,
    GpuTextureHandle PrevDepthTexture = default);

internal static class ScreenSpaceReflectionPreview
{
    internal const string CameraReflections = "_CameraReflectionsTexture";
    internal const float NeutralSmoothnessFallback = 0.5f;

    internal static ShaderPreviewDraw[] Prepare(ShaderPreviewDraw[] passes, IDictionary<string, NumericsVector4> values, int size)
    {
        // The Post Processing Stack v1 default uses five reflection levels at half resolution.
        int resolution = size / 2;
        values.TryAdd("_ReflectionBufferSize", new NumericsVector4(resolution, resolution, 0, 0));
        values.TryAdd("_ScreenSize", new NumericsVector4(size, size, 0, 0));
        values.TryAdd("_RayStepSize", new NumericsVector4(3));
        values.TryAdd("_LayerThickness", new NumericsVector4(0.5f));
        values.TryAdd("_ScreenEdgeFading", new NumericsVector4(0.03f));
        values.TryAdd("_MaxRayTraceDistance", new NumericsVector4(100));
        values.TryAdd("_FadeDistance", new NumericsVector4(100));
        values.TryAdd("_MaxSteps", new NumericsVector4(256));
        foreach (string name in new[] { "_TraceBehindObjects", "_BilateralUpsampling", "_HalfResolution", "_SSRMultiplier", "_FresnelFade", "_FresnelFadePower", "_ReflectionBlur" })
        {
            values.TryAdd(name, NumericsVector4.One);
        }
        foreach (string name in new[] { "_TreatBackfaceHitAsMiss", "_AllowBackwardsRays", "_AdditiveReflection", "_HighlightSuppression" })
        {
            values.TryAdd(name, NumericsVector4.Zero);
        }

        var normalAndRoughness = new ShaderPreviewRenderTarget("Reflection normals and roughness", size, Filter: 0);
        var hit = new ShaderPreviewRenderTarget("Reflection ray hit", resolution);
        var filtered = new ShaderPreviewRenderTarget("Reflection color at hit", resolution, Filter: 0);
        var resolved = new ShaderPreviewRenderTarget("Resolved reflection", resolution, Filter: 0);
        var levels = new ShaderPreviewRenderTarget[5];
        levels[0] = new ShaderPreviewRenderTarget("Reflection level 0", resolution);
        var draws = new List<ShaderPreviewDraw>
        {
            passes[5] with { Output = normalAndRoughness },
            passes[0] with { Output = hit },
            passes[4] with { Output = filtered, Inputs = new Dictionary<string, ShaderPreviewRenderTarget> { ["_HitPointTexture"] = hit } },
            SerializedCameraShaderPreview.WithInput(passes[6], filtered) with { Output = levels[0] }
        };
        for (int level = 1; level < levels.Length; level++)
        {
            int width = resolution >> level;
            var horizontal = new ShaderPreviewRenderTarget($"Reflection horizontal blur {level}", width);
            levels[level] = new ShaderPreviewRenderTarget($"Reflection level {level}", width);
            draws.Add(Blur(levels[level - 1], horizontal, NumericsVector4.UnitX));
            draws.Add(Blur(horizontal, levels[level], NumericsVector4.UnitY));
        }
        var resolveInputs = new Dictionary<string, ShaderPreviewRenderTarget>
        {
            ["_NormalAndRoughnessTexture"] = normalAndRoughness,
            ["_HitPointTexture"] = hit
        };
        for (int level = 0; level < levels.Length; level++)
        {
            resolveInputs.Add("_ReflectionTexture" + level, levels[level]);
        }
        draws.Add(passes[3] with { Output = resolved, Inputs = resolveInputs });
        draws.Add(passes[1] with { Inputs = new Dictionary<string, ShaderPreviewRenderTarget> { ["_FinalReflectionTexture"] = resolved } });
        return draws.ToArray();

        ShaderPreviewDraw Blur(ShaderPreviewRenderTarget source, ShaderPreviewRenderTarget target, NumericsVector4 axis) =>
            passes[2] with
            {
                Output = target,
                Inputs = new Dictionary<string, ShaderPreviewRenderTarget>
                {
                    [ImageEffectPreview.MainTexture] = source,
                    ["_NormalAndRoughnessTexture"] = normalAndRoughness
                },
                Values = new Dictionary<string, NumericsVector4> { ["_Axis"] = axis }
            };
    }

    internal static float ResolveSceneSmoothness(float? authoredRoughness, float? authoredSmoothness, float minSmoothness)
    {
        if (authoredSmoothness.HasValue && float.IsFinite(authoredSmoothness.Value))
        {
            return Math.Clamp(authoredSmoothness.Value, 0f, 1f);
        }

        if (authoredRoughness.HasValue && float.IsFinite(authoredRoughness.Value))
        {
            return Math.Clamp(1f - authoredRoughness.Value, 0f, 1f);
        }

        return Math.Clamp(MathF.Max(NeutralSmoothnessFallback, minSmoothness), 0f, 1f);
    }

    internal static float ComputeTemporalBlendWeight(
        bool hasHistory,
        bool cameraCut,
        float smoothness,
        float screenMotionPixels)
    {
        if (!hasHistory || cameraCut)
        {
            return 0f;
        }

        float roughWeight = Math.Clamp(0.88f - (1f - Math.Clamp(smoothness, 0f, 1f)) * 0.2f, 0.55f, 0.92f);
        float motionDecay = Math.Clamp(1f - MathF.Max(0f, screenMotionPixels) * 0.06f, 0.25f, 1f);
        return roughWeight * motionDecay;
    }

    internal static void DownsampleHiZDepthMip(
        ReadOnlySpan<float> srcDepth,
        int srcWidth,
        int srcHeight,
        Span<float> dstDepth,
        int dstWidth,
        int dstHeight,
        bool reversedZ = true)
    {
        for (int y = 0; y < dstHeight; y++)
        {
            int sy0 = Math.Min(srcHeight - 1, y * 2);
            int sy1 = Math.Min(srcHeight - 1, sy0 + 1);
            int row0 = sy0 * srcWidth;
            int row1 = sy1 * srcWidth;
            int dstRow = y * dstWidth;

            for (int x = 0; x < dstWidth; x++)
            {
                int sx0 = Math.Min(srcWidth - 1, x * 2);
                int sx1 = Math.Min(srcWidth - 1, sx0 + 1);
                float d00 = srcDepth[row0 + sx0];
                float d10 = srcDepth[row0 + sx1];
                float d01 = srcDepth[row1 + sx0];
                float d11 = srcDepth[row1 + sx1];

                // Conservative closest depth for hierarchical ray marching: max for Reversed-Z, min for Standard-Z.
                dstDepth[dstRow + x] = reversedZ
                    ? MathF.Max(MathF.Max(d00, d10), MathF.Max(d01, d11))
                    : MathF.Min(MathF.Min(d00, d10), MathF.Min(d01, d11));
            }
        }
    }

    internal static NumericsVector4 ResolveSsrTemporalPixel(
        NumericsVector4 currentReflection,
        NumericsVector4 historyReflection,
        NumericsVector4 neighborhoodMin,
        NumericsVector4 neighborhoodMax,
        float temporalWeight)
    {
        if (temporalWeight <= 0f)
        {
            return currentReflection;
        }

        var clampedHistory = NumericsVector4.Clamp(historyReflection, neighborhoodMin, neighborhoodMax);
        return NumericsVector4.Lerp(currentReflection, clampedHistory, Math.Clamp(temporalWeight, 0f, 0.95f));
    }

    internal static NumericsMatrix ProjectToPixel(NumericsMatrix projection, int size) =>
        projection * NumericsMatrix.CreateScale(size / 2f, size / 2f, 1) * NumericsMatrix.CreateTranslation(size / 2f, size / 2f, 0);

    internal static NumericsVector4 ProjectionInfo(NumericsMatrix projection, int size) =>
        new(-2 / (size * projection.M11), -2 / (size * projection.M22), 1 / projection.M11, 1 / projection.M22);
}

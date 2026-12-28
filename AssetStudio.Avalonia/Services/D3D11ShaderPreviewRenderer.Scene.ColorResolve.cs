#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal static float AcesToneMap(float x)
    {
        if (!float.IsFinite(x) || x <= 0f)
        {
            return 0f;
        }
        float mapped = (x * (2.51f * x + 0.03f)) / MathF.Max(x * (2.43f * x + 0.59f) + 0.14f, 1e-5f);
        return Math.Clamp(mapped, 0f, 1f);
    }

    internal static NumericsVector3 AcesCgToneMap(NumericsVector3 color)
    {
        float r = float.IsFinite(color.X) && color.X > 0f ? color.X : 0f;
        float g = float.IsFinite(color.Y) && color.Y > 0f ? color.Y : 0f;
        float b = float.IsFinite(color.Z) && color.Z > 0f ? color.Z : 0f;
        float ap1R = r * 0.613097f + g * 0.339523f + b * 0.047379f;
        float ap1G = r * 0.070194f + g * 0.916354f + b * 0.013452f;
        float ap1B = r * 0.020616f + g * 0.109570f + b * 0.869815f;

        float rrtR = MathF.Max((ap1R * (ap1R + 0.0245786f) - 0.000090537f) / MathF.Max(ap1R * (0.983729f * ap1R + 0.4329510f) + 0.238081f, 1e-6f), 0f);
        float rrtG = MathF.Max((ap1G * (ap1G + 0.0245786f) - 0.000090537f) / MathF.Max(ap1G * (0.983729f * ap1G + 0.4329510f) + 0.238081f, 1e-6f), 0f);
        float rrtB = MathF.Max((ap1B * (ap1B + 0.0245786f) - 0.000090537f) / MathF.Max(ap1B * (0.983729f * ap1B + 0.4329510f) + 0.238081f, 1e-6f), 0f);

        float outR = rrtR * 1.704859f - rrtG * 0.621716f - rrtB * 0.083299f;
        float outG = -rrtR * 0.130077f + rrtG * 1.140736f - rrtB * 0.010560f;
        float outB = -rrtR * 0.023964f - rrtG * 0.128976f + rrtB * 1.153014f;
        return new NumericsVector3(Math.Clamp(outR, 0f, 1f), Math.Clamp(outG, 0f, 1f), Math.Clamp(outB, 0f, 1f));
    }

    internal static float NeutralToneMap(float x)
    {
        if (!float.IsFinite(x) || x <= 0f)
        {
            return 0f;
        }
        static float Curve(float v) =>
            ((v * (0.2f * v + 0.24f * 0.29f) + 0.272f * 0.02f) / (v * (0.2f * v + 0.29f) + 0.272f * 0.3f)) - 0.02f / 0.3f;
        float whiteScale = 1f / MathF.Max(Curve(5.3f), 1e-6f);
        return MathF.Max(Curve(x) * whiteScale, 0f);
    }

    internal static float LinearToSrgbChannel(float linear)
    {
        if (!float.IsFinite(linear) || linear <= 0f)
        {
            return 0f;
        }
        if (linear >= 1f)
        {
            return 1f;
        }
        return linear <= 0.0031308f
            ? 12.92f * linear
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    internal static float LinearToSrgbExtendedChannel(float linear)
    {
        if (!float.IsFinite(linear) || linear <= 0f)
        {
            return 0f;
        }
        return linear <= 0.0031308f
            ? 12.92f * linear
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    internal static float SrgbToLinearChannel(float srgb)
    {
        if (!float.IsFinite(srgb) || srgb <= 0f)
        {
            return 0f;
        }
        return srgb <= 0.04045f
            ? srgb / 12.92f
            : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    internal static byte[] ResolveHdrToRgba8(
        ReadOnlySpan<Half> hdrRgba,
        int pixelCount,
        bool transparent,
        ReadOnlySpan<float> unblendedDepth = default)
    {
        var output = GC.AllocateUninitializedArray<byte>(checked(pixelCount * 4));
        ResolveHdrToRgba8(hdrRgba, pixelCount, transparent, output, unblendedDepth);
        return output;
    }

    internal static void ResolveHdrToRgba8(
        ReadOnlySpan<Half> hdrRgba,
        int pixelCount,
        bool transparent,
        Span<byte> destination,
        ReadOnlySpan<float> unblendedDepth = default)
    {
        int requiredBytes = checked(pixelCount * 4);
        if (destination.Length < requiredBytes)
        {
            throw new ArgumentException($"HDR resolve requires {requiredBytes} bytes.", nameof(destination));
        }

        int count = Math.Min(pixelCount, hdrRgba.Length / 4);
        bool hasUnblendedMask = transparent && unblendedDepth.Length >= count;

        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            float r = (float)hdrRgba[o];
            float g = (float)hdrRgba[o + 1];
            float b = (float)hdrRgba[o + 2];
            float a = (float)hdrRgba[o + 3];
            if (!float.IsFinite(r)) r = 0f;
            if (!float.IsFinite(g)) g = 0f;
            if (!float.IsFinite(b)) b = 0f;
            if (!float.IsFinite(a)) a = 0f;

            if (!transparent)
            {
                destination[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                destination[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                destination[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                destination[o + 3] = ToByte(Math.Clamp(a, 0f, 1f));
                continue;
            }

            // unblendedDepth comes from SceneFrameReadback.ReadDepthPixels ([0 = near, 1 = far]).
            bool isUnblendedPixel = hasUnblendedMask && unblendedDepth[i] < 1f
                && (r > 1e-6f || g > 1e-6f || b > 1e-6f || a > 1e-6f);
            if (isUnblendedPixel)
            {
                destination[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                destination[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                destination[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                destination[o + 3] = 255;
            }
            else
            {
                // Decompose premultiplied HDR into coverage-bounded straight alpha and additive excess
                // so faint/zero alpha preserves additive radiance continuously with no discontinuity.
                float alphaClamped = Math.Clamp(a, 0f, 1f);
                float rPos = r > 0f ? r : 0f;
                float gPos = g > 0f ? g : 0f;
                float bPos = b > 0f ? b : 0f;
                float sr;
                float sg;
                float sb;
                if (alphaClamped > 0f)
                {
                    float invA = 1f / alphaClamped;
                    float covR = MathF.Min(rPos, alphaClamped);
                    float covG = MathF.Min(gPos, alphaClamped);
                    float covB = MathF.Min(bPos, alphaClamped);
                    float excR = rPos - covR;
                    float excG = gPos - covG;
                    float excB = bPos - covB;
                    sr = LinearToSrgbChannel(AcesToneMap(covR * invA)) * alphaClamped + LinearToSrgbChannel(AcesToneMap(excR));
                    sg = LinearToSrgbChannel(AcesToneMap(covG * invA)) * alphaClamped + LinearToSrgbChannel(AcesToneMap(excG));
                    sb = LinearToSrgbChannel(AcesToneMap(covB * invA)) * alphaClamped + LinearToSrgbChannel(AcesToneMap(excB));
                }
                else
                {
                    sr = LinearToSrgbChannel(AcesToneMap(rPos));
                    sg = LinearToSrgbChannel(AcesToneMap(gPos));
                    sb = LinearToSrgbChannel(AcesToneMap(bPos));
                }
                destination[o] = ToByte(sr);
                destination[o + 1] = ToByte(sg);
                destination[o + 2] = ToByte(sb);
                destination[o + 3] = ToByte(alphaClamped);
            }
        }

        if (count < pixelCount)
        {
            destination.Slice(count * 4, (pixelCount - count) * 4).Clear();
        }
    }

    private static byte ToByte(float value) =>
        (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);

    internal static ShaderPreviewState AdjustTransparentOverlayBlend(ShaderPreviewState state) =>
        AdjustTransparentOverlayBlend(state, hasExplicitSeparateAlpha: HasExplicitSeparateAlphaBlend(state));

    internal static ShaderPreviewState AdjustTransparentOverlayBlend(ShaderPreviewState state, bool hasExplicitSeparateAlpha)
    {
        if (!state.Blend || hasExplicitSeparateAlpha)
        {
            return state;
        }

        var adjusted = AdjustPrimaryAlphaBlend(state);
        if (adjusted.SourceAlpha == state.SourceAlpha
            && adjusted.DestinationAlpha == state.DestinationAlpha
            && adjusted.AlphaOperation == state.AlphaOperation)
        {
            return state;
        }

        if (state.ColorTargetBlends is { Count: > 0 } blends && blends[0].Blend)
        {
            var updated = new PreviewRenderTargetBlendDesc[blends.Count];
            for (int i = 0; i < blends.Count; i++)
            {
                updated[i] = blends[i];
            }
            updated[0] = updated[0] with
            {
                SourceAlpha = adjusted.SourceAlpha,
                DestinationAlpha = adjusted.DestinationAlpha,
                AlphaOperation = adjusted.AlphaOperation
            };
            return adjusted with { ColorTargetBlends = updated };
        }

        return adjusted;
    }

    private static ShaderPreviewState AdjustPrimaryAlphaBlend(ShaderPreviewState state)
    {
        if (state.Operation != ShaderPreviewBlendOp.Add)
        {
            if (state.Operation is ShaderPreviewBlendOp.Max or ShaderPreviewBlendOp.Min)
            {
                return state with
                {
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.One,
                    AlphaOperation = state.Operation
                };
            }

            return state with
            {
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        if ((state.Source == ShaderPreviewBlend.SrcAlpha || state.Source == ShaderPreviewBlend.One)
            && state.Destination == ShaderPreviewBlend.OneMinusSrcAlpha)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        if (state.Destination == ShaderPreviewBlend.One)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.Zero,
                DestinationAlpha = ShaderPreviewBlend.One,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        if ((state.Source == ShaderPreviewBlend.DstColor && state.Destination is ShaderPreviewBlend.Zero or ShaderPreviewBlend.OneMinusSrcAlpha)
            || (state.Source == ShaderPreviewBlend.Zero && state.Destination == ShaderPreviewBlend.SrcColor))
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        return state;
    }

    private static bool HasExplicitSeparateAlphaBlend(ShaderPreviewState state)
    {
        if (state.HasExplicitSeparateAlphaBlend)
        {
            return true;
        }

        bool matchesColor = state.SourceAlpha == state.Source
            && state.DestinationAlpha == state.Destination
            && state.AlphaOperation == state.Operation;
        if (matchesColor)
        {
            return false;
        }

        // Default uninitialized ShaderPreviewState alpha values (One, Zero, Add) are kept eligible
        // for overlay alpha synthesis; authored explicit separate alpha modes are preserved as-is.
        bool isDefaultAlpha = state.SourceAlpha == ShaderPreviewBlend.One
            && state.DestinationAlpha == ShaderPreviewBlend.Zero
            && state.AlphaOperation == ShaderPreviewBlendOp.Add;
        return !isDefaultAlpha;
    }

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth) =>
        PromoteUnblendedTransparentAlpha(rgbaPixels, transparentDepth, promotePartialAlpha: false);

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth, bool promotePartialAlpha)
    {
        int pixelCount = Math.Min(rgbaPixels.Length / 4, transparentDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            if (transparentDepth[i] < 1f
                && (promotePartialAlpha ? rgbaPixels[o + 3] < 255 : rgbaPixels[o + 3] == 0)
                && (rgbaPixels[o] != 0 || rgbaPixels[o + 1] != 0 || rgbaPixels[o + 2] != 0 || (promotePartialAlpha && rgbaPixels[o + 3] != 0)))
            {
                rgbaPixels[o + 3] = 255;
            }
        }
    }

    internal static void CullOccludedTransparentDepth(float[] transparentDepth, float[] opaqueDepth)
    {
        // Both depth buffers come from SceneFrameReadback.ReadDepthPixels ([0 = near, 1 = far]).
        int pixelCount = Math.Min(transparentDepth.Length, opaqueDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            float td = transparentDepth[i];
            if (td < 1f && td > opaqueDepth[i] + 1e-5f)
            {
                transparentDepth[i] = 1f;
            }
        }
    }
}

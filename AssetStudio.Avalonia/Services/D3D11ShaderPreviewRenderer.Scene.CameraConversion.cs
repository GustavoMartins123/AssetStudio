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
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal static bool HasColorBlending(ShaderPreviewState state) =>
        state.Blend && (state.Source != ShaderPreviewBlend.One
            || state.Destination != ShaderPreviewBlend.Zero
            || state.Operation != ShaderPreviewBlendOp.Add);

    internal static bool RequiresDestinationColorBlend(ShaderPreviewState state) =>
        HasColorBlending(state) && (
            state.Source is ShaderPreviewBlend.DstColor
                or ShaderPreviewBlend.OneMinusDstColor
                or ShaderPreviewBlend.DstAlpha
                or ShaderPreviewBlend.OneMinusDstAlpha
            || state.Destination is ShaderPreviewBlend.SrcColor
                or ShaderPreviewBlend.OneMinusSrcColor
            || state.Operation != ShaderPreviewBlendOp.Add);

    internal static bool HasAnyBlending(ShaderPreviewState state) =>
        HasColorBlending(state)
        || (state.Blend && (state.SourceAlpha != ShaderPreviewBlend.One
            || state.DestinationAlpha != ShaderPreviewBlend.Zero
            || state.AlphaOperation != ShaderPreviewBlendOp.Add));

    internal static bool IsMirroredTransform(in NumericsMatrix4x4 world)
    {
        float det3 = world.M11 * (world.M22 * world.M33 - world.M23 * world.M32)
            - world.M12 * (world.M21 * world.M33 - world.M23 * world.M31)
            + world.M13 * (world.M21 * world.M32 - world.M22 * world.M31);
        return det3 < 0f;
    }

    internal static bool IsReversedZProjection(in NumericsMatrix4x4 projection)
    {
        if (PipelineUniformContext.IsOrthographic(projection))
        {
            return projection.M33 > 0f && !(projection.M33 == 1f && projection.M43 == 0f);
        }

        // Along any visible ray from the eye in perspective space (M34 != 0, M44 == 0),
        // clip.W scales linearly with positive ray distance lambda > 0, so ndcZ(lambda) = const + M43 / (w0 * lambda).
        // Therefore d(ndcZ)/d(lambda) = -M43 / (w0 * lambda^2), which is strictly negative (Reversed-Z) iff M43 > 0.
        if (MathF.Abs(projection.M34) > 1e-6f && MathF.Abs(projection.M44) <= 1e-6f)
        {
            return projection.M43 > 0f;
        }

        return projection.M33 >= 0f && projection.M43 > 0f;
    }

    internal static (int X, int Y, int Width, int Height, bool IsSubRect) ResolveCameraViewport(
        Scene3DEffectiveLighting? sceneLighting,
        int targetWidth,
        int targetHeight)
    {
        int safeW = Math.Max(1, targetWidth);
        int safeH = Math.Max(1, targetHeight);
        if (sceneLighting?.Camera is { } cam)
        {
            return cam.ComputePixelViewportTopLeft(safeW, safeH);
        }
        return (0, 0, safeW, safeH, false);
    }

    internal static (float Near, float Far) ResolveProjectionNearFar(
        in NumericsMatrix4x4 projection,
        float? explicitNear = null,
        float? explicitFar = null)
    {
        bool hasExplicitNear = explicitNear.HasValue && float.IsFinite(explicitNear.Value) && explicitNear.Value > 0f;
        bool hasExplicitFar = explicitFar.HasValue && float.IsFinite(explicitFar.Value) && explicitFar.Value > 0f;
        if (hasExplicitNear && hasExplicitFar && explicitFar!.Value > explicitNear!.Value)
        {
            return (explicitNear.Value, explicitFar.Value);
        }

        if (PipelineUniformContext.IsOrthographic(projection))
        {
            if (MathF.Abs(projection.M33) <= 1e-9f)
            {
                float fallbackNear = hasExplicitNear ? explicitNear!.Value : ShaderPreviewCamera.Near;
                float fallbackFar = hasExplicitFar ? explicitFar!.Value : MathF.Max(fallbackNear + 1f, ShaderPreviewCamera.Far);
                return (fallbackNear, fallbackFar);
            }
            double atZero = (double)projection.M43 / projection.M33;
            double atOne = ((double)projection.M43 - 1.0) / projection.M33;
            float orthoNear = (float)Math.Min(atZero, atOne);
            float orthoFar = (float)Math.Max(atZero, atOne);
            if (!float.IsFinite(orthoNear) || !float.IsFinite(orthoFar) || orthoFar <= orthoNear)
            {
                orthoNear = hasExplicitNear ? explicitNear!.Value : ShaderPreviewCamera.Near;
                orthoFar = hasExplicitFar ? explicitFar!.Value : MathF.Max(orthoNear + 1f, ShaderPreviewCamera.Far);
            }
            return (orthoNear, orthoFar);
        }

        double extractedNear;
        double extractedFar;
        if (projection.M13 != 0f || projection.M23 != 0f || MathF.Abs(MathF.Abs(projection.M34) - 1f) > 1e-3f)
        {
            extractedNear = double.NaN;
            extractedFar = double.NaN;
            if (NumericsMatrix4x4.Invert(projection, out var invProj))
            {
                var atZero = NumericsVector4.Transform(new NumericsVector4(0f, 0f, 0f, 1f), invProj);
                var atOne = NumericsVector4.Transform(new NumericsVector4(0f, 0f, 1f, 1f), invProj);
                bool validZero = MathF.Abs(atZero.W) > 1e-7f;
                bool validOne = MathF.Abs(atOne.W) > 1e-7f;
                if (validZero && validOne)
                {
                    double d0 = Math.Abs((double)atZero.Z / atZero.W);
                    double d1 = Math.Abs((double)atOne.Z / atOne.W);
                    extractedNear = Math.Min(d0, d1);
                    extractedFar = Math.Max(d0, d1);
                }
                else if (validOne)
                {
                    extractedNear = Math.Abs((double)atOne.Z / atOne.W);
                }
                else if (validZero)
                {
                    extractedNear = Math.Abs((double)atZero.Z / atZero.W);
                }
            }
        }
        else if (IsReversedZProjection(in projection))
        {
            double m33Plus1 = (double)projection.M33 + 1.0;
            extractedNear = Math.Abs(m33Plus1) > 1e-9
                ? (double)projection.M43 / m33Plus1
                : ShaderPreviewCamera.Near;
            extractedFar = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : extractedNear * 10000.0;
        }
        else
        {
            extractedNear = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : ShaderPreviewCamera.Near;
            double m33Plus1 = (double)projection.M33 + 1.0;
            extractedFar = Math.Abs(m33Plus1) > 1e-7
                ? (double)projection.M43 / m33Plus1
                : extractedNear * 10000.0;
        }

        float near = hasExplicitNear
            ? explicitNear!.Value
            : (double.IsFinite(extractedNear) && extractedNear > 0.0 ? (float)extractedNear : ShaderPreviewCamera.Near);
        float far = hasExplicitFar
            ? explicitFar!.Value
            : (double.IsFinite(extractedFar) && extractedFar > near ? (float)extractedFar : MathF.Max(near * 1000f, ShaderPreviewCamera.Far));
        if (!float.IsFinite(far) || far <= near)
        {
            far = MathF.Max(near * 1000f, near + 1f);
        }

        return (near, far);
    }

    internal static float ReconstructLinear01Depth(
        float rawDepth,
        float near,
        float far,
        bool isOrthographic,
        bool isReversedZ,
        bool isOpenGlMinusOneToOne = false)
    {
        double d = isOpenGlMinusOneToOne ? (double)rawDepth * 0.5 + 0.5 : rawDepth;
        if (!double.IsFinite(d))
        {
            return isReversedZ ? 1f : 0f;
        }

        if (isOrthographic)
        {
            double ortho01 = isReversedZ ? 1.0 - d : d;
            return (float)Math.Clamp(ortho01, 0.0, 1.0);
        }

        double n = Math.Max(1e-5, double.IsFinite(near) ? near : ShaderPreviewCamera.Near);
        double f = Math.Max(n + 1e-4, double.IsFinite(far) ? far : Math.Max(n + 1.0, ShaderPreviewCamera.Far));
        double range = f - n;
        double denom = isReversedZ ? n + d * range : f - d * range;
        if (denom <= 1e-9)
        {
            return 1f;
        }
        return (float)Math.Clamp(n / denom, 0.0, 1.0);
    }

    internal static float ReconstructLinearEyeDepth(
        float rawDepth,
        float near,
        float far,
        bool isOrthographic,
        bool isReversedZ,
        bool isOpenGlMinusOneToOne = false)
    {
        double d = isOpenGlMinusOneToOne ? (double)rawDepth * 0.5 + 0.5 : rawDepth;
        double n = double.IsFinite(near) ? near : ShaderPreviewCamera.Near;
        double f = double.IsFinite(far) && far > n ? far : n + 1.0;
        if (!double.IsFinite(d))
        {
            return (float)f;
        }

        if (isOrthographic)
        {
            double t = isReversedZ ? 1.0 - d : d;
            return (float)(n + t * (f - n));
        }

        double pn = Math.Max(1e-5, n);
        double pf = Math.Max(pn + 1e-4, f);
        double range = pf - pn;
        double denom = isReversedZ ? pn + d * range : pf - d * range;
        if (denom <= 1e-9)
        {
            return (float)pf;
        }
        return (float)((pn * pf) / denom);
    }

    internal static NumericsVector3 ReconstructWorldPositionFromDepth(
        NumericsVector2 uvTopLeft,
        float rawDepth,
        in NumericsMatrix4x4 invViewProj,
        bool isOpenGlMinusOneToOne = false)
    {
        float ndcX = uvTopLeft.X * 2f - 1f;
        float ndcY = 1f - uvTopLeft.Y * 2f;
        float ndcZ = isOpenGlMinusOneToOne ? rawDepth * 2f - 1f : rawDepth;
        var world = NumericsVector4.Transform(new NumericsVector4(ndcX, ndcY, ndcZ, 1f), invViewProj);
        if (MathF.Abs(world.W) > 1e-7f)
        {
            float invW = 1f / world.W;
            return new NumericsVector3(world.X * invW, world.Y * invW, world.Z * invW);
        }
        return new NumericsVector3(world.X, world.Y, world.Z);
    }

    internal static NumericsMatrix4x4 ConvertProjectionToReversedZ(
        NumericsMatrix4x4 projection,
        float? cameraNear = null,
        float? cameraFar = null)
    {
        if (IsReversedZProjection(in projection))
        {
            return projection;
        }

        // For standard perspective projections with explicit (near, far), construct reversed-Z directly in double
        // precision to eliminate catastrophic cancellation in (-1 - M33) when far/near is very large.
        if (cameraNear.HasValue && cameraFar.HasValue
            && float.IsFinite(cameraNear.Value) && float.IsFinite(cameraFar.Value)
            && cameraNear.Value > 0f && cameraFar.Value > cameraNear.Value
            && MathF.Abs(projection.M34 + 1f) < 1e-5f
            && MathF.Abs(projection.M44) < 1e-5f
            && projection.M13 == 0f
            && projection.M23 == 0f)
        {
            double extractedNear = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : cameraNear.Value;
            if (Math.Abs(extractedNear - cameraNear.Value) <= Math.Max(1e-4, cameraNear.Value * 0.05))
            {
                double n = cameraNear.Value;
                double f = cameraFar.Value;
                double range = f - n;
                var exact = projection;
                exact.M33 = (float)(n / range);
                exact.M43 = (float)((n * f) / range);
                return exact;
            }
        }

        // General z_rev = w - z transform (column 3 becomes column 4 - column 3).
        var reversed = projection;
        reversed.M13 = (float)((double)projection.M14 - projection.M13);
        reversed.M23 = (float)((double)projection.M24 - projection.M23);
        reversed.M33 = (float)((double)projection.M34 - projection.M33);
        reversed.M43 = (float)((double)projection.M44 - projection.M43);
        return reversed;
    }

    internal static NumericsVector4 ReversedDepthParameters(float near, float far)
    {
        double n = Math.Max(1e-5, near);
        double f = Math.Max(n + 1e-4, far);
        double x = f / n - 1.0;
        return new NumericsVector4((float)x, 1f, (float)(x / f), (float)(1.0 / f));
    }

    internal static ShaderPreviewDepth InvertDepthTestForReversedZ(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Less => ShaderPreviewDepth.Greater,
        ShaderPreviewDepth.LEqual => ShaderPreviewDepth.GEqual,
        ShaderPreviewDepth.Greater => ShaderPreviewDepth.Less,
        ShaderPreviewDepth.GEqual => ShaderPreviewDepth.LEqual,
        _ => depth
    };

    internal static ShaderPreviewState AdaptStateForReversedZ(ShaderPreviewState state)
    {
        var invertedTest = InvertDepthTestForReversedZ(state.ZTest);
        float invertedFactor = state.OffsetFactor == 0f ? 0f : -state.OffsetFactor;
        int invertedUnits = state.OffsetUnits == int.MinValue ? int.MaxValue : -state.OffsetUnits;
        if (invertedTest == state.ZTest && invertedFactor == state.OffsetFactor && invertedUnits == state.OffsetUnits)
        {
            return state;
        }

        return state with
        {
            ZTest = invertedTest,
            OffsetFactor = invertedFactor,
            OffsetUnits = invertedUnits
        };
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCamera(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded)
    {
        var mirror = NumericsMatrix4x4.CreateScale(-1f, 1f, 1f);
        var depthRemap = NumericsMatrix4x4.Identity;
        depthRemap.M33 = 0.5f;
        depthRemap.M43 = 0.5f;
        return (mirror * viewRightHanded, openGlProjection * depthRemap, new NumericsVector3(-eyeRightHanded.X, eyeRightHanded.Y, eyeRightHanded.Z));
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCameraReversedZ(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded,
        float? cameraNear = null,
        float? cameraFar = null)
    {
        var (view, forwardProjection, eye) = ConvertSceneCamera(viewRightHanded, openGlProjection, eyeRightHanded);
        return (view, ConvertProjectionToReversedZ(forwardProjection, cameraNear, cameraFar), eye);
    }
}

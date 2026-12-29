#nullable enable
using System;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Lighting;

public readonly record struct ShadowCascadeSettings(
    float ShadowDistance,
    int CascadeCount,
    float Cascade2Split,
    Vec3 Cascade4Split,
    float CascadeBorder,
    int ShadowMapSize,
    bool ReversedZ = true,
    bool SoftShadows = true,
    float ShadowStrength = 1f)
{
    public int NormalizedCascadeCount => Math.Clamp(CascadeCount, 1, 4);
    public int NormalizedMapSize => Math.Max(1, ShadowMapSize);
}

public readonly record struct ShadowCascadeSlice(
    int Index,
    float SplitNear,
    float SplitFar,
    Vec3 SphereCenterWorldLH,
    float SphereRadius,
    float SphereRadiusSq,
    Mat4 LightView,
    Mat4 LightOrtho,
    Mat4 WorldToShadow,
    float HalfExtent,
    float WorldTexelSize,
    float NearWorldZ,
    float FarWorldZ,
    float LightNearPlane,
    float LightFarPlane,
    Vec4 AtlasRectNormalized,
    Vec3 LightBasisX,
    Vec3 LightBasisY,
    Vec3 LightBasisZ,
    float OrthoMinX,
    float OrthoMaxX,
    float OrthoMinY,
    float OrthoMaxY);

public readonly record struct ShadowCascadeResult(
    int CascadeCount,
    float EffectiveShadowDistance,
    ShadowCascadeSlice[] Cascades,
    Mat4 WorldToShadow0,
    Mat4 WorldToShadow1,
    Mat4 WorldToShadow2,
    Mat4 WorldToShadow3,
    Mat4 WorldToShadow4OutOfBounds,
    Vec4 SplitSphere0,
    Vec4 SplitSphere1,
    Vec4 SplitSphere2,
    Vec4 SplitSphere3,
    Vec4 SplitSqRadii,
    Vec4 LightSplitsNear,
    Vec4 LightSplitsFar,
    Vec4 CascadeBorders,
    Vec4 MainLightShadowParams,
    Vec4 ShadowFadeParams,
    float ShadowFadeScale,
    float ShadowFadeBias);

internal static class ShadowCascadeMath
{
    private const float LightNearPlane = 0.5f;
    private const float MinZSpan = 2f;

    internal static readonly Mat4 ShadowNdcToTextureMatrix = new(
        0.5f, 0f, 0f, 0f,
        0f, -0.5f, 0f, 0f,
        0f, 0f, 1f, 0f,
        0.5f, 0.5f, 0f, 1f);

    public static void BuildLightBasis(Vec3 directionToLightLH, out Vec3 xAxis, out Vec3 yAxis, out Vec3 zAxis)
    {
        zAxis = NormalizeOrDefault(directionToLightLH, Vec3.Normalize(new Vec3(-0.45f, 0.78f, 0.42f)));
        var upRef = MathF.Abs(zAxis.Y) > 0.96f ? Vec3.UnitZ : Vec3.UnitY;
        var xAxisRh = Vec3.Normalize(Vec3.Cross(upRef, zAxis));
        yAxis = Vec3.Cross(zAxis, xAxisRh);
        xAxis = -xAxisRh;
    }

    public static int ComputeCascadeSplits(
        float cameraNear,
        float effectiveShadowDistance,
        int cascadeCount,
        float cascade2Split,
        Vec3 cascade4Split,
        Span<float> outSplits)
    {
        if (cascadeCount is < 1 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(cascadeCount), "Unity supports one to four shadow cascades.");
        }
        int count = cascadeCount;
        if (outSplits.Length < count + 1)
        {
            throw new ArgumentException($"Expected split span of length at least {count + 1}.", nameof(outSplits));
        }

        if (!float.IsFinite(cameraNear) || cameraNear < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(cameraNear));
        }
        if (!float.IsFinite(effectiveShadowDistance) || effectiveShadowDistance <= cameraNear)
        {
            throw new ArgumentOutOfRangeException(nameof(effectiveShadowDistance), "Shadow distance must exceed the camera near plane.");
        }

        double span = (double)effectiveShadowDistance - cameraNear;
        outSplits[0] = cameraNear;
        for (int i = 1; i < count; i++)
        {
            float ratio = count == 2 ? cascade2Split : cascade4Split[i - 1];
            float distance = (float)(cameraNear + ratio * span);
            if (!(ratio > 0f && ratio < 1f && distance > outSplits[i - 1] && distance < effectiveShadowDistance))
            {
                throw new ArgumentOutOfRangeException(count == 2 ? nameof(cascade2Split) : nameof(cascade4Split),
                    $"Shadow split {i} must define a distinct, increasing distance inside the clipping range.");
            }
            outSplits[i] = distance;
        }
        outSplits[count] = effectiveShadowDistance;

        return count;
    }

    /// <summary>
    /// Computes a rotation-invariant minimum bounding sphere for a perspective camera frustum slice
    /// (falling back to the exact 8-corner frustum bounding sphere for orthographic or oblique projections).
    /// </summary>
    public static void ComputeFrustumSliceBoundingSphere(
        in Mat4 cameraView,
        in Mat4 cameraProjection,
        float sliceNear,
        float sliceFar,
        out Vec3 centerWorldLH,
        out float radius)
    {
        if (!float.IsFinite(sliceNear) || !float.IsFinite(sliceFar) || sliceNear < 0f || sliceFar <= sliceNear)
        {
            throw new ArgumentOutOfRangeException(nameof(sliceFar), "A shadow cascade must have a finite, increasing depth range.");
        }
        float zNear = sliceNear;
        float zFar = sliceFar;

        bool isSymmetricPerspective = MathF.Abs(cameraProjection.M34) > 0.5f
            && MathF.Abs(cameraProjection.M11) > 1e-5f
            && MathF.Abs(cameraProjection.M22) > 1e-5f
            && MathF.Abs(cameraProjection.M31) <= 1e-4f
            && MathF.Abs(cameraProjection.M32) <= 1e-4f;

        if (isSymmetricPerspective && Mat4.Invert(cameraView, out var invView))
        {
            float tanHalfFovX = 1f / MathF.Abs(cameraProjection.M11);
            float tanHalfFovY = 1f / MathF.Abs(cameraProjection.M22);
            float kSq = tanHalfFovX * tanHalfFovX + tanHalfFovY * tanHalfFovY;
            float farRadSq = kSq * zFar * zFar;

            float centerDist = 0.5f * (zFar + zNear) * (1f + kSq);
            if (centerDist <= zFar)
            {
                float dz = zFar - centerDist;
                radius = MathF.Sqrt(MathF.Max(0f, dz * dz + farRadSq));
            }
            else
            {
                centerDist = zFar;
                radius = MathF.Sqrt(MathF.Max(0f, farRadSq));
            }

            var eyeWorld = invView.Translation;
            var forwardWorld = NormalizeOrDefault(new Vec3(-invView.M31, -invView.M32, -invView.M33), -Vec3.UnitZ);
            centerWorldLH = eyeWorld + forwardWorld * centerDist;
            return;
        }

        // Compute rotation-invariant bounding spheres in view space for orthographic and oblique projections.
        if (Mat4.Invert(cameraView, out var invViewFallback))
        {
            var eyeWorld = invViewFallback.Translation;
            var rightWorld = NormalizeOrDefault(new Vec3(invViewFallback.M11, invViewFallback.M12, invViewFallback.M13), Vec3.UnitX);
            var upWorld = NormalizeOrDefault(new Vec3(invViewFallback.M21, invViewFallback.M22, invViewFallback.M23), Vec3.UnitY);
            var forwardWorld = NormalizeOrDefault(new Vec3(-invViewFallback.M31, -invViewFallback.M32, -invViewFallback.M33), -Vec3.UnitZ);
            bool isOrtho = MathF.Abs(cameraProjection.M34) < 1e-4f && MathF.Abs(cameraProjection.M44 - 1f) < 1e-4f;
            float signedInvM11 = 1f / (MathF.Abs(cameraProjection.M11) > 1e-5f ? cameraProjection.M11 : (cameraProjection.M11 < 0f ? -1e-5f : 1e-5f));
            float signedInvM22 = 1f / (MathF.Abs(cameraProjection.M22) > 1e-5f ? cameraProjection.M22 : (cameraProjection.M22 < 0f ? -1e-5f : 1e-5f));
            if (isOrtho)
            {
                float centerDist = 0.5f * (zNear + zFar);
                float halfDepth = 0.5f * (zFar - zNear);
                float shiftX = -cameraProjection.M41 * signedInvM11;
                float shiftY = -cameraProjection.M42 * signedInvM22;
                centerWorldLH = eyeWorld + rightWorld * shiftX + upWorld * shiftY + forwardWorld * centerDist;
                radius = MathF.Sqrt(signedInvM11 * signedInvM11 + signedInvM22 * signedInvM22 + halfDepth * halfDepth);
                return;
            }

            float m34Sign = cameraProjection.M34 < 0f ? -1f : 1f;
            Span<Vec3> viewCorners = stackalloc Vec3[8];
            int idx = 0;
            var viewAvg = Vec3.Zero;
            for (int ix = 0; ix < 2; ix++)
            {
                float nx = ix == 0 ? -1f : 1f;
                for (int iy = 0; iy < 2; iy++)
                {
                    float ny = iy == 0 ? -1f : 1f;
                    for (int iz = 0; iz < 2; iz++)
                    {
                        float d = iz == 0 ? zNear : zFar;
                        float vx = (nx - m34Sign * cameraProjection.M31) * d * signedInvM11;
                        float vy = (ny - m34Sign * cameraProjection.M32) * d * signedInvM22;
                        var vc = new Vec3(vx, vy, d);
                        viewCorners[idx++] = vc;
                        viewAvg += vc;
                    }
                }
            }
            viewAvg *= 0.125f;
            float maxDistSq = 0f;
            for (int i = 0; i < 8; i++)
            {
                float dSq = Vec3.DistanceSquared(viewAvg, viewCorners[i]);
                if (dSq > maxDistSq) maxDistSq = dSq;
            }
            centerWorldLH = eyeWorld + rightWorld * viewAvg.X + upWorld * viewAvg.Y + forwardWorld * viewAvg.Z;
            radius = MathF.Sqrt(maxDistSq);
            return;
        }

        centerWorldLH = Vec3.Zero;
        radius = MathF.Max(zFar * 0.5f, 1f);
    }

    public static void ComputeBorderAndDistanceFade(
        float shadowDistance,
        float cascadeBorder,
        out float fadeScale,
        out float fadeBias,
        out Vec4 fadeParams)
    {
        if (!float.IsFinite(shadowDistance) || shadowDistance <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(shadowDistance));
        }
        if (!(cascadeBorder >= 0f && cascadeBorder <= 1f))
        {
            throw new ArgumentOutOfRangeException(nameof(cascadeBorder));
        }
        float maxDist = shadowDistance;
        float border = cascadeBorder;
        float maxDistSq = maxDist * maxDist;

        if (border == 0f)
        {
            fadeScale = 1000f;
            fadeBias = -maxDistSq * 1000f;
            fadeParams = new Vec4(fadeScale, fadeBias, -1000f, maxDist * 1000f);
            return;
        }

        double b = 1d - border;
        double squaredSpan = (double)maxDist * maxDist * border * (2d - border);
        fadeScale = (float)(1d / squaredSpan);
        fadeBias = (float)(-b * b / (border * (2d - border)));
        float invLinearSpan = (float)(1d / ((double)maxDist * border));
        fadeParams = new Vec4(fadeScale, fadeBias, -invLinearSpan, maxDist * invLinearSpan);
    }

    public static Mat4 BuildOutOfBoundsShadowMatrix() => default;

    public static Mat4 ConvertProjectionToReversedZ(in Mat4 proj)
    {
        var rev = proj;
        rev.M13 = proj.M14 - proj.M13;
        rev.M23 = proj.M24 - proj.M23;
        rev.M33 = proj.M34 - proj.M33;
        rev.M43 = proj.M44 - proj.M43;
        return rev;
    }

    public static ShadowCascadeResult ComputeCascades(
        in Mat4 cameraView,
        in Mat4 cameraProjection,
        float cameraNear,
        float cameraFar,
        Vec3 directionToLightLH,
        Vec3 castersMinWorldLH,
        Vec3 castersMaxWorldLH,
        in ShadowCascadeSettings settings,
        bool packIntoAtlas = true,
        int atlasGuardTexels = 4,
        Vec3? receiversMinWorldLH = null,
        Vec3? receiversMaxWorldLH = null)
    {
        BuildLightBasis(directionToLightLH, out var xAxis, out var yAxis, out var zAxis);

        int cascadeCount = settings.CascadeCount;
        int tileSize = settings.ShadowMapSize;
        if (tileSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Shadow map size must be positive.");
        }
        float effShadowDist = MathF.Min(cameraFar, settings.ShadowDistance);

        Span<float> splits = stackalloc float[5];
        ComputeCascadeSplits(cameraNear, effShadowDist, cascadeCount, settings.Cascade2Split, settings.Cascade4Split, splits);

        bool hasCasters = IsFiniteAabb(castersMinWorldLH, castersMaxWorldLH);
        bool hasReceivers = receiversMinWorldLH.HasValue && receiversMaxWorldLH.HasValue
            && IsFiniteAabb(receiversMinWorldLH.Value, receiversMaxWorldLH.Value);

        float casterMinZ = 0f, casterMaxZ = 0f;
        if (hasCasters)
        {
            ProjectAabbZ(castersMinWorldLH, castersMaxWorldLH, zAxis, out casterMinZ, out casterMaxZ);
        }

        float receiverMinZ = casterMinZ;
        if (hasReceivers)
        {
            ProjectAabbZ(receiversMinWorldLH!.Value, receiversMaxWorldLH!.Value, zAxis, out receiverMinZ, out _);
        }

        var slices = new ShadowCascadeSlice[cascadeCount];
        Span<Mat4> worldToShadow = stackalloc Mat4[4];
        worldToShadow.Clear();
        Span<Vec4> splitSpheres = stackalloc Vec4[4];
        splitSpheres.Clear();
        Span<float> splitSqRadiiArr = stackalloc float[4];
        splitSqRadiiArr.Clear();
        Span<float> nearSplitsArr = stackalloc float[4];
        nearSplitsArr.Fill(float.PositiveInfinity);
        Span<float> farSplitsArr = stackalloc float[4];
        farSplitsArr.Clear();

        int atlasCols = cascadeCount >= 2 ? 2 : 1;
        int atlasRows = cascadeCount >= 3 ? 2 : 1;
        float tileScaleX = packIntoAtlas ? 1f / atlasCols : 1f;
        float tileScaleY = packIntoAtlas ? 1f / atlasRows : 1f;
        float guardPad = Math.Max(0, atlasGuardTexels) * 2f;

        for (int c = 0; c < cascadeCount; c++)
        {
            float sNear = splits[c];
            float sFar = splits[c + 1];
            nearSplitsArr[c] = sNear;
            farSplitsArr[c] = sFar;

            ComputeFrustumSliceBoundingSphere(in cameraView, in cameraProjection, sNear, sFar, out var centerWS, out float radius);
            if (!(radius > 0f) || !float.IsFinite(radius))
            {
                throw new ArgumentOutOfRangeException(nameof(cameraProjection), "The projected shadow cascade has an invalid radius.");
            }
            float radiusSq = radius * radius;
            splitSpheres[c] = new Vec4(centerWS, radiusSq);
            splitSqRadiiArr[c] = radiusSq;

            float halfExtent = packIntoAtlas && cascadeCount > 1
                ? radius * (tileSize / MathF.Max(1f, tileSize - guardPad))
                : radius;
            float worldTexelSize = (2f * halfExtent) / tileSize;

            // Snap orthographic center in absolute world light-basis space with Round to eliminate swimming.
            float cx = MathF.Round(Vec3.Dot(centerWS, xAxis) / worldTexelSize) * worldTexelSize;
            float cy = MathF.Round(Vec3.Dot(centerWS, yAxis) / worldTexelSize) * worldTexelSize;

            float sphereCenterZ = Vec3.Dot(centerWS, zAxis);
            float sphereMinZ = sphereCenterZ - radius;
            float sphereMaxZ = sphereCenterZ + radius;
            float zPad = MathF.Max(radius * 0.25f, 4f);

            // Pull the light near plane back strictly to cover all actual scene casters (no arbitrary distance ceiling).
            float nearWorldZ = (hasCasters ? MathF.Max(sphereMaxZ, casterMaxZ) : sphereMaxZ) + zPad;
            float minRelevantZ = hasCasters
                ? (hasReceivers ? MathF.Min(sphereMinZ, MathF.Min(casterMinZ, receiverMinZ)) : MathF.Min(sphereMinZ, casterMinZ))
                : (hasReceivers ? MathF.Min(sphereMinZ, receiverMinZ) : sphereMinZ);
            float farWorldZ = minRelevantZ - zPad;

            float zSpan = MathF.Max(nearWorldZ - farWorldZ, MinZSpan);
            float lightFarPlane = LightNearPlane + zSpan;
            float zShift = -(nearWorldZ + LightNearPlane);

            var lightView = new Mat4(
                xAxis.X, yAxis.X, zAxis.X, 0f,
                xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                0f, 0f, zShift, 1f);

            var orthoForward = Mat4.CreateOrthographicOffCenter(
                cx - halfExtent,
                cx + halfExtent,
                cy - halfExtent,
                cy + halfExtent,
                LightNearPlane,
                lightFarPlane);
            var lightOrtho = settings.ReversedZ ? ConvertProjectionToReversedZ(orthoForward) : orthoForward;

            int col = packIntoAtlas ? (c % atlasCols) : 0;
            int row = packIntoAtlas ? (c / atlasCols) : 0;
            float offsetX = col * tileScaleX;
            float offsetY = row * tileScaleY;
            var atlasRect = new Vec4(offsetX, offsetY, tileScaleX, tileScaleY);

            var atlasMatrix = packIntoAtlas && cascadeCount > 1
                ? new Mat4(
                    tileScaleX, 0f, 0f, 0f,
                    0f, tileScaleY, 0f, 0f,
                    0f, 0f, 1f, 0f,
                    offsetX, offsetY, 0f, 1f)
                : Mat4.Identity;

            var w2s = lightView * lightOrtho * ShadowNdcToTextureMatrix * atlasMatrix;
            worldToShadow[c] = w2s;

            slices[c] = new ShadowCascadeSlice(
                Index: c,
                SplitNear: sNear,
                SplitFar: sFar,
                SphereCenterWorldLH: centerWS,
                SphereRadius: radius,
                SphereRadiusSq: radiusSq,
                LightView: lightView,
                LightOrtho: lightOrtho,
                WorldToShadow: w2s,
                HalfExtent: halfExtent,
                WorldTexelSize: worldTexelSize,
                NearWorldZ: nearWorldZ,
                FarWorldZ: farWorldZ,
                LightNearPlane: LightNearPlane,
                LightFarPlane: lightFarPlane,
                AtlasRectNormalized: atlasRect,
                LightBasisX: xAxis,
                LightBasisY: yAxis,
                LightBasisZ: zAxis,
                OrthoMinX: cx - halfExtent,
                OrthoMaxX: cx + halfExtent,
                OrthoMinY: cy - halfExtent,
                OrthoMaxY: cy + halfExtent);
        }

        ComputeBorderAndDistanceFade(effShadowDist, settings.CascadeBorder, out float fadeScale, out float fadeBias, out var fadeParams);

        float border = settings.CascadeBorder;
        var borders = new Vec4(
            cascadeCount > 1 ? border : 0f,
            cascadeCount > 2 ? border : 0f,
            cascadeCount > 3 ? border : 0f,
            border);

        float clampedStrength = float.IsFinite(settings.ShadowStrength) ? Math.Clamp(settings.ShadowStrength, 0f, 1f) : 0f;
        var shadowParams = clampedStrength > 0f
            ? new Vec4(clampedStrength, settings.SoftShadows ? 1f : 0f, fadeScale, fadeBias)
            : Vec4.Zero;

        return new ShadowCascadeResult(
            CascadeCount: cascadeCount,
            EffectiveShadowDistance: effShadowDist,
            Cascades: slices,
            WorldToShadow0: worldToShadow[0],
            WorldToShadow1: worldToShadow[1],
            WorldToShadow2: worldToShadow[2],
            WorldToShadow3: worldToShadow[3],
            WorldToShadow4OutOfBounds: BuildOutOfBoundsShadowMatrix(),
            SplitSphere0: splitSpheres[0],
            SplitSphere1: splitSpheres[1],
            SplitSphere2: splitSpheres[2],
            SplitSphere3: splitSpheres[3],
            SplitSqRadii: new Vec4(splitSqRadiiArr[0], splitSqRadiiArr[1], splitSqRadiiArr[2], splitSqRadiiArr[3]),
            LightSplitsNear: new Vec4(nearSplitsArr[0], nearSplitsArr[1], nearSplitsArr[2], nearSplitsArr[3]),
            LightSplitsFar: new Vec4(farSplitsArr[0], farSplitsArr[1], farSplitsArr[2], farSplitsArr[3]),
            CascadeBorders: borders,
            MainLightShadowParams: shadowParams,
            ShadowFadeParams: fadeParams,
            ShadowFadeScale: fadeScale,
            ShadowFadeBias: fadeBias);
    }

    private static bool IsFiniteAabb(Vec3 min, Vec3 max) =>
        float.IsFinite(min.X) && float.IsFinite(min.Y) && float.IsFinite(min.Z)
        && float.IsFinite(max.X) && float.IsFinite(max.Y) && float.IsFinite(max.Z)
        && min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z;

    private static void ProjectAabbZ(Vec3 min, Vec3 max, Vec3 zAxis, out float minZ, out float maxZ)
    {
        minZ = float.PositiveInfinity;
        maxZ = float.NegativeInfinity;
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vec3(
                (i & 1) == 0 ? min.X : max.X,
                (i & 2) == 0 ? min.Y : max.Y,
                (i & 4) == 0 ? min.Z : max.Z);
            float z = Vec3.Dot(corner, zAxis);
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }
    }

    private static Vec3 NormalizeOrDefault(Vec3 v, Vec3 fallback)
    {
        float lenSq = v.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }
}

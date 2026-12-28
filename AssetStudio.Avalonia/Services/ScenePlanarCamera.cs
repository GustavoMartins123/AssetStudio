#nullable enable
using System;
using System.Collections.Generic;
using Matrix = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct ScenePlanarReflectionCamera(
    Vec3 PlaneOrigin,
    Vec3 PlaneNormal,
    Vec4 ClipPlaneWorld,
    Matrix ReflectionMatrix,
    Matrix ReflectedView,
    Matrix ReflectedProjection,
    Matrix ReflectedViewProj,
    Matrix ReflectedInvViewProj,
    Vec3 ReflectedEye,
    float ClipPlaneBias,
    bool SupportsTransparentReflections,
    bool InvertCulling)
{
    public bool ShouldIncludeBounds(Vec3 worldMin, Vec3 worldMax, bool isMirrorSurface = false)
    {
        if (isMirrorSurface)
        {
            return false;
        }

        var center = (worldMin + worldMax) * 0.5f;
        var extent = (worldMax - worldMin) * 0.5f;
        float signedCenter = Vec3.Dot(center - PlaneOrigin, PlaneNormal);
        float projectedExtent = MathF.Abs(PlaneNormal.X) * extent.X
            + MathF.Abs(PlaneNormal.Y) * extent.Y
            + MathF.Abs(PlaneNormal.Z) * extent.Z;
        return (signedCenter + projectedExtent) > ClipPlaneBias;
    }

    public bool IsPointOnReflectiveSide(Vec3 worldPos) =>
        Vec3.Dot(worldPos - PlaneOrigin, PlaneNormal) >= -ClipPlaneBias;
}

internal sealed class ScenePlanarCamera
{
    public Vec3 Eye { get; private set; }
    public float HalfHeight { get; private set; } = 1;
    public const float Near = 0.01f;
    public float Far { get; private set; } = 100;
    public Scene3DCameraInfo? Source { get; private set; }

    // The scene mesh conversion mirrors Unity X. Looking along +Z keeps Unity X to the right.
    public Matrix View => Matrix.CreateLookTo(Eye, Vec3.UnitZ, Vec3.UnitY);
    public Matrix Projection(float aspect) => Scene3DCameraInfo.OrthographicProjection(aspect, HalfHeight, Near, Far);

    public void Frame(Vec3 min, Vec3 max, Vec3 fullMin, Vec3 fullMax, float aspect, Scene3DCameraInfo? source)
    {
        Source = source;
        var center = (min + max) * 0.5f;
        var size = max - min;
        HalfHeight = MathF.Max(0.1f, 0.55f * MathF.Max(size.Y, size.X / aspect));
        if (source != null)
        {
            float distance = MathF.Max(source.NearClip, Vec3.Dot(center - source.PositionRH, source.ForwardRH));
            center = source.PositionRH + distance * source.ForwardRH;
            HalfHeight = source.OrthographicSize ?? distance * MathF.Tan(source.FieldOfView * (MathF.PI / 360f));
        }
        float padding = MathF.Max(1f, (fullMax.Z - fullMin.Z) * 0.01f);
        Eye = new(center.X, center.Y, fullMin.Z - padding);
        Far = fullMax.Z - Eye.Z + padding;
    }

    public void Pan(float dx, float dy, float viewportHeight) =>
        Eye += new Vec3(-dx, -dy, 0) * (2f * HalfHeight / viewportHeight);

    public void Zoom(float wheelDelta) => HalfHeight = Math.Clamp(HalfHeight * MathF.Pow(0.86f, wheelDelta), 0.001f, 1e7f);

    internal static Matrix ReflectViewProjection(in Matrix viewProjectionRh, Vec3 originUnity, Vec3 normalUnity)
    {
        var origin = new Vec3(-originUnity.X, originUnity.Y, originUnity.Z);
        var normal = new Vec3(-normalUnity.X, normalUnity.Y, normalUnity.Z);
        return Pipelines.Scene3DPlanarReflectionProbe.ComputeReflectionMatrix(origin, normal) * viewProjectionRh;
    }

    public static ScenePlanarReflectionCamera BuildMirroredReflectionCamera(
        in Matrix mainView,
        in Matrix mainProjection,
        Vec3 mainEye,
        Vec3 planeOrigin,
        Vec3 planeNormal,
        float clipPlaneOffset = 0.01f,
        bool includeTransparents = true,
        bool usesZeroToOneDepth = true)
    {
        float lenSq = planeNormal.LengthSquared();
        var n = float.IsFinite(lenSq) && lenSq > 1e-8f ? planeNormal / MathF.Sqrt(lenSq) : Vec3.UnitY;

        // Flip normal if camera is on the negative side so mirror plane always faces viewer.
        if (Vec3.Dot(mainEye - planeOrigin, n) < 0f)
        {
            n = -n;
        }

        float d = -Vec3.Dot(n, planeOrigin);
        var reflectionMatrix = new Matrix(
            1f - 2f * n.X * n.X, -2f * n.X * n.Y, -2f * n.X * n.Z, 0f,
            -2f * n.Y * n.X, 1f - 2f * n.Y * n.Y, -2f * n.Y * n.Z, 0f,
            -2f * n.Z * n.X, -2f * n.Z * n.Y, 1f - 2f * n.Z * n.Z, 0f,
            -2f * d * n.X, -2f * d * n.Y, -2f * d * n.Z, 1f);

        var reflectedEye = mainEye - 2f * Vec3.Dot(mainEye - planeOrigin, n) * n;
        var reflectedView = reflectionMatrix * mainView;
        // Mirror-X in clip space preserves front-face winding without modifying every material pipeline state.
        var reflectedProjection = mainProjection * Matrix.CreateScale(-1f, 1f, 1f);
        float bias = float.IsFinite(clipPlaneOffset) ? MathF.Max(0f, clipPlaneOffset) : 0f;
        var clipPlaneWorld = new Vec4(n, d);
        if (float.IsFinite(lenSq) && lenSq > 1e-8f)
        {
            var obliquePlaneWorld = new Vec4(n, d + bias);
            reflectedProjection = ApplyObliqueNearPlaneClip(
                in reflectedView,
                in reflectedProjection,
                in obliquePlaneWorld,
                usesZeroToOneDepth);
        }

        var reflectedVp = reflectedView * reflectedProjection;
        var reflectedInvVp = Matrix.Invert(reflectedVp, out var inv) ? inv : Matrix.Identity;
        float mainVpDet = (mainView * mainProjection).GetDeterminant();
        float reflectedVpDet = reflectedVp.GetDeterminant();
        bool invertCulling = float.IsFinite(mainVpDet)
            && float.IsFinite(reflectedVpDet)
            && MathF.Abs(mainVpDet) > 0f
            && MathF.Abs(reflectedVpDet) > 0f
            && (reflectedVpDet < 0f) != (mainVpDet < 0f);

        return new ScenePlanarReflectionCamera(
            PlaneOrigin: planeOrigin,
            PlaneNormal: n,
            ClipPlaneWorld: clipPlaneWorld,
            ReflectionMatrix: reflectionMatrix,
            ReflectedView: reflectedView,
            ReflectedProjection: reflectedProjection,
            ReflectedViewProj: reflectedVp,
            ReflectedInvViewProj: reflectedInvVp,
            ReflectedEye: reflectedEye,
            ClipPlaneBias: bias,
            SupportsTransparentReflections: includeTransparents,
            InvertCulling: invertCulling);
    }

    private static Matrix ApplyObliqueNearPlaneClip(
        in Matrix view,
        in Matrix projection,
        in Vec4 clipPlaneWorld,
        bool usesZeroToOneDepth)
    {
        if (!Matrix.Invert(view, out var invView) || !Matrix.Invert(projection, out var invProj))
        {
            return projection;
        }

        var clipPlaneView = Vec4.Transform(clipPlaneWorld, Matrix.Transpose(invView));
        if (!IsFinite(clipPlaneView) || clipPlaneView.W >= -1e-4f)
        {
            return projection;
        }

        bool isReversedZ = D3D11ShaderPreviewRenderer.IsReversedZProjection(in projection);
        var r0 = new Vec4(invProj.M11, invProj.M12, invProj.M13, invProj.M14);
        var r1 = new Vec4(invProj.M21, invProj.M22, invProj.M23, invProj.M24);
        float qx = SignOrOne(Vec4.Dot(clipPlaneView, r0));
        float qy = SignOrOne(Vec4.Dot(clipPlaneView, r1));
        float qz = isReversedZ ? 0f : 1f;
        var qView = Vec4.Transform(new Vec4(qx, qy, qz, 1f), invProj);

        float denom = Vec4.Dot(clipPlaneView, qView);
        if (!float.IsFinite(denom) || denom <= 1e-5f)
        {
            return projection;
        }

        float scale = (isReversedZ || usesZeroToOneDepth) ? (1f / denom) : (2f / denom);
        var c = clipPlaneView * scale;
        if (!IsFinite(c))
        {
            return projection;
        }

        var result = projection;
        if (isReversedZ)
        {
            result.M13 = result.M14 - c.X;
            result.M23 = result.M24 - c.Y;
            result.M33 = result.M34 - c.Z;
            result.M43 = result.M44 - c.W;
        }
        else if (usesZeroToOneDepth)
        {
            result.M13 = c.X;
            result.M23 = c.Y;
            result.M33 = c.Z;
            result.M43 = c.W;
        }
        else
        {
            result.M13 = c.X - result.M14;
            result.M23 = c.Y - result.M24;
            result.M33 = c.Z - result.M34;
            result.M43 = c.W - result.M44;
        }

        return IsFinite(result) ? result : projection;
    }

    private static float SignOrOne(float value) => value < 0f ? -1f : 1f;

    private static bool IsFinite(in Vec4 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);

    private static bool IsFinite(in Matrix m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
        && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
        && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
        && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    public static void FilterReflectionDraws<T>(
        in ScenePlanarReflectionCamera camera,
        IReadOnlyList<T> sourceDraws,
        Func<T, (Vec3 Min, Vec3 Max, bool IsMirror, bool IsTransparent)> describe,
        List<T> outOpaqueDraws,
        List<T> outTransparentDraws)
    {
        outOpaqueDraws.Clear();
        outTransparentDraws.Clear();
        for (int i = 0; i < sourceDraws.Count; i++)
        {
            var draw = sourceDraws[i];
            var (min, max, isMirror, isTransparent) = describe(draw);
            if (!camera.ShouldIncludeBounds(min, max, isMirror))
            {
                continue;
            }

            if (isTransparent)
            {
                if (camera.SupportsTransparentReflections)
                {
                    outTransparentDraws.Add(draw);
                }
            }
            else
            {
                outOpaqueDraws.Add(draw);
            }
        }
    }
}

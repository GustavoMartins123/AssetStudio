#nullable enable
using System;
using System.Numerics;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

public enum Scene3DGizmoMode
{
    Translate = 0,
    Rotate = 1,
    Scale = 2
}

public enum Scene3DGizmoAxis
{
    None = 0,
    X = 1,
    Y = 2,
    Z = 3,
    Uniform = 4
}

public enum Scene3DGizmoSpace
{
    World = 0,
    Local = 1
}

/// <summary>
/// Pure math & hit-testing utilities for interactive 3D Transform gizmos (Translate arrows, Rotate rings, Scale handles)
/// and parent-world anchoring between Unity left-handed Transforms and the right-handed OpenGL Scene 3D viewport.
/// </summary>
public static class Scene3DGizmoMath
{
    private const float MatrixMatchTolerance = 0.01f;

    /// <summary>
    /// Converts a right-handed OpenGL world matrix back into Unity left-handed space (S_x * M * S_x where S_x = diag(-1, 1, 1)).
    /// Because S_x is its own inverse, this is identical to <see cref="Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded"/>.
    /// </summary>
    public static Matrix4x4 ConvertRightHandedMatrixToLeftHanded(Matrix4x4 rh)
        => Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(rh);

    /// <summary>
    /// Guarantees that <c>BuildLocalMatrixLH(initPos, initRot, initScale) * parentWorldLH == ConvertRHToLH(itemWorldRH)</c>
    /// so opening the Transform editor or dragging a 3D gizmo NEVER teleports the object even if ancestor Transforms
    /// were not retained in memory (e.g. streaming Scene 3D mode).
    /// </summary>
    public static Matrix4x4 AnchorParentWorldMatrixLH(
        Matrix4x4 itemWorldRH,
        Vector3 initialLocalPos,
        Quaternion initialLocalRot,
        Vector3 initialLocalScale,
        Matrix4x4? resolvedParentWorldLH = null)
    {
        var itemWorldLH = ConvertRightHandedMatrixToLeftHanded(itemWorldRH);
        var localLH = BuildUnityLocalMatrixLH(initialLocalPos, initialLocalRot, initialLocalScale);

        if (resolvedParentWorldLH.HasValue)
        {
            var expectedLH = localLH * resolvedParentWorldLH.Value;
            if (MatricesApproximatelyEqual(expectedLH, itemWorldLH, MatrixMatchTolerance))
            {
                return resolvedParentWorldLH.Value;
            }
        }

        if (Matrix4x4.Invert(localLH, out var invLocal))
        {
            var anchored = invLocal * itemWorldLH;
            if (IsFiniteMatrix(anchored))
            {
                return anchored;
            }
        }

        return resolvedParentWorldLH ?? Matrix4x4.Identity;
    }

    public static Matrix4x4 BuildUnityLocalMatrixLH(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        var q = rot.LengthSquared() > 1e-12f ? Quaternion.Normalize(rot) : Quaternion.Identity;
        return Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(q)
            * Matrix4x4.CreateTranslation(pos);
    }

    public static bool TryDecomposeRightHandedToUnityLocalTrs(
        Matrix4x4 worldRH,
        out Vector3 posLH,
        out Quaternion rotLH,
        out Vector3 scaleLH)
    {
        var worldLH = ConvertRightHandedMatrixToLeftHanded(worldRH);
        if (Matrix4x4.Decompose(worldLH, out var s, out var q, out var t))
        {
            posLH = SanitizeVec3(t, Vector3.Zero);
            rotLH = q.LengthSquared() > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
            scaleLH = SanitizeVec3(s, Vector3.One);
            return true;
        }

        posLH = SanitizeVec3(worldLH.Translation, Vector3.Zero);
        rotLH = Quaternion.Identity;
        scaleLH = Vector3.One;
        return false;
    }

    public static void ComputeGizmoBasisRH(
        Matrix4x4 liveWorldRH,
        Scene3DGizmoSpace space,
        out Vector3 pivotRH,
        out Vector3 axisX,
        out Vector3 axisY,
        out Vector3 axisZ)
        => ComputeGizmoBasisRH(liveWorldRH, space, Scene3DGizmoMode.Translate, out pivotRH, out axisX, out axisY, out axisZ);

    public static void ComputeGizmoBasisRH(
        Matrix4x4 liveWorldRH,
        Scene3DGizmoSpace space,
        Scene3DGizmoMode mode,
        out Vector3 pivotRH,
        out Vector3 axisX,
        out Vector3 axisY,
        out Vector3 axisZ)
    {
        pivotRH = SanitizeVec3(liveWorldRH.Translation, Vector3.Zero);
        // Just like Unity, Scale handles always align with the Transform's Local axes because
        // Unity Transforms store scale strictly in local space. Move & Rotate obey Global/Local space.
        Scene3DGizmoSpace effectiveSpace = mode == Scene3DGizmoMode.Scale ? Scene3DGizmoSpace.Local : space;
        if (effectiveSpace == Scene3DGizmoSpace.World)
        {
            axisX = Vector3.UnitX;
            axisY = Vector3.UnitY;
            axisZ = Vector3.UnitZ;
            return;
        }

        var rx = new Vector3(liveWorldRH.M11, liveWorldRH.M12, liveWorldRH.M13);
        var ry = new Vector3(liveWorldRH.M21, liveWorldRH.M22, liveWorldRH.M23);
        var rz = new Vector3(liveWorldRH.M31, liveWorldRH.M32, liveWorldRH.M33);

        axisX = rx.LengthSquared() > 1e-8f ? Vector3.Normalize(rx) : Vector3.UnitX;
        axisY = ry.LengthSquared() > 1e-8f ? Vector3.Normalize(ry) : Vector3.UnitY;
        axisZ = rz.LengthSquared() > 1e-8f ? Vector3.Normalize(rz) : Vector3.UnitZ;
    }

    public static Quaternion ExtractParentWorldRotationLH(Matrix4x4 parentWorldLH)
    {
        if (Matrix4x4.Decompose(parentWorldLH, out _, out var qParent, out _) && qParent.LengthSquared() > 1e-12f)
        {
            return Quaternion.Normalize(qParent);
        }

        return Quaternion.Identity;
    }

    public static Vector3 LocalPositionLHToWorldPositionLH(Vector3 localPosLH, Matrix4x4 parentWorldLH)
    {
        var world = Vector3.Transform(localPosLH, parentWorldLH);
        return SanitizeVec3(world, localPosLH);
    }

    public static Vector3 WorldPositionLHToLocalPositionLH(Vector3 worldPosLH, Matrix4x4 parentWorldLH)
    {
        if (Matrix4x4.Invert(parentWorldLH, out var invParent))
        {
            var local = Vector3.Transform(worldPosLH, invParent);
            return SanitizeVec3(local, worldPosLH);
        }

        return worldPosLH;
    }

    public static Quaternion LocalRotationLHToWorldRotationLH(Quaternion localRotLH, Matrix4x4 parentWorldLH)
    {
        var qLocal = localRotLH.LengthSquared() > 1e-12f ? Quaternion.Normalize(localRotLH) : Quaternion.Identity;
        var qParent = ExtractParentWorldRotationLH(parentWorldLH);
        var rWorld = Matrix4x4.CreateFromQuaternion(qLocal) * Matrix4x4.CreateFromQuaternion(qParent);
        var qWorld = Quaternion.CreateFromRotationMatrix(rWorld);
        return qWorld.LengthSquared() > 1e-12f ? Quaternion.Normalize(qWorld) : qLocal;
    }

    public static Quaternion WorldRotationLHToLocalRotationLH(Quaternion worldRotLH, Matrix4x4 parentWorldLH)
    {
        var qWorld = worldRotLH.LengthSquared() > 1e-12f ? Quaternion.Normalize(worldRotLH) : Quaternion.Identity;
        var qParent = ExtractParentWorldRotationLH(parentWorldLH);
        var rParentInv = Matrix4x4.Transpose(Matrix4x4.CreateFromQuaternion(qParent));
        var rLocal = Matrix4x4.CreateFromQuaternion(qWorld) * rParentInv;
        var qLocal = Quaternion.CreateFromRotationMatrix(rLocal);
        return qLocal.LengthSquared() > 1e-12f ? Quaternion.Normalize(qLocal) : qWorld;
    }

    public static float ComputeGizmoWorldScale(Vector3 pivotRH, Vector3 cameraPosRH)
    {
        float dist = Vector3.Distance(pivotRH, cameraPosRH);
        if (!float.IsFinite(dist) || dist < 1e-3f)
        {
            return 1f;
        }

        return Math.Clamp(dist * 0.16f, 0.05f, 500f);
    }

    public static Vector3 GetAxisDirection(Scene3DGizmoAxis axis, Vector3 axisX, Vector3 axisY, Vector3 axisZ) => axis switch
    {
        Scene3DGizmoAxis.X => axisX,
        Scene3DGizmoAxis.Y => axisY,
        Scene3DGizmoAxis.Z => axisZ,
        _ => Vector3.UnitY
    };

    public static Scene3DGizmoAxis HitTestGizmo(
        Vector3 rayOrigin,
        Vector3 rayDir,
        Vector3 pivot,
        Vector3 axisX,
        Vector3 axisY,
        Vector3 axisZ,
        float gizmoScale,
        Scene3DGizmoMode mode)
    {
        if (gizmoScale <= 1e-6f || rayDir.LengthSquared() <= 1e-8f)
        {
            return Scene3DGizmoAxis.None;
        }

        var dir = Vector3.Normalize(rayDir);

        if (mode == Scene3DGizmoMode.Rotate)
        {
            return HitTestRotationRings(rayOrigin, dir, pivot, axisX, axisY, axisZ, gizmoScale);
        }

        // In Scale mode, check the center uniform-scale cube first
        if (mode == Scene3DGizmoMode.Scale)
        {
            float centerRadius = gizmoScale * 0.14f;
            float dCenter = DistanceRayToPoint(rayOrigin, dir, pivot, out float tCenter);
            if (tCenter > 0f && dCenter <= centerRadius)
            {
                return Scene3DGizmoAxis.Uniform;
            }
        }

        float bestScore = float.PositiveInfinity;
        var bestAxis = Scene3DGizmoAxis.None;
        float pickThreshold = gizmoScale * 0.12f;
        float segStart = gizmoScale * 0.10f;
        float segEnd = gizmoScale * 1.18f;

        void TestAxis(Scene3DGizmoAxis axis, Vector3 axisDir)
        {
            var p0 = pivot + axisDir * segStart;
            var p1 = pivot + axisDir * segEnd;
            float dist = DistanceRayToSegment(rayOrigin, dir, p0, p1, out float rayT);
            if (rayT > 0f && dist <= pickThreshold)
            {
                // Favor closer hit distance to the ray centerline, breaking ties by camera depth
                float score = dist + rayT * 1e-4f;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestAxis = axis;
                }
            }
        }

        TestAxis(Scene3DGizmoAxis.X, axisX);
        TestAxis(Scene3DGizmoAxis.Y, axisY);
        TestAxis(Scene3DGizmoAxis.Z, axisZ);
        return bestAxis;
    }

    private static Scene3DGizmoAxis HitTestRotationRings(
        Vector3 rayOrigin,
        Vector3 rayDir,
        Vector3 pivot,
        Vector3 axisX,
        Vector3 axisY,
        Vector3 axisZ,
        float gizmoScale)
    {
        float radius = gizmoScale * 0.95f;
        float bandTolerance = gizmoScale * 0.14f;
        float bestDist = float.PositiveInfinity;
        var bestAxis = Scene3DGizmoAxis.None;

        void TestRing(Scene3DGizmoAxis axis, Vector3 normal, Vector3 u, Vector3 v)
        {
            // 1) Analytic plane intersection when ray is not edge-on
            float denom = Vector3.Dot(rayDir, normal);
            if (MathF.Abs(denom) > 0.12f)
            {
                float t = Vector3.Dot(pivot - rayOrigin, normal) / denom;
                if (t > 0f)
                {
                    var hit = rayOrigin + rayDir * t;
                    float radialErr = MathF.Abs(Vector3.Distance(hit, pivot) - radius);
                    if (radialErr <= bandTolerance && radialErr < bestDist)
                    {
                        bestDist = radialErr;
                        bestAxis = axis;
                        return;
                    }
                }
            }

            // 2) Polyline segment fallback for edge-on / grazing viewing angles
            const int segments = 32;
            float step = MathF.Tau / segments;
            var prev = pivot + u * radius;
            for (int i = 1; i <= segments; i++)
            {
                float ang = i * step;
                var cur = pivot + (u * MathF.Cos(ang) + v * MathF.Sin(ang)) * radius;
                float d = DistanceRayToSegment(rayOrigin, rayDir, prev, cur, out float rayT);
                if (rayT > 0f && d <= bandTolerance * 0.85f && d < bestDist)
                {
                    bestDist = d;
                    bestAxis = axis;
                }
                prev = cur;
            }
        }

        TestRing(Scene3DGizmoAxis.X, axisX, axisY, axisZ);
        TestRing(Scene3DGizmoAxis.Y, axisY, axisZ, axisX);
        TestRing(Scene3DGizmoAxis.Z, axisZ, axisX, axisY);
        return bestAxis;
    }

    /// <summary>
    /// Solves for the parameter <paramref name="tAxis"/> of the point on the 3D axis line
    /// <c>lineOrigin + lineDir * tAxis</c> closest to the camera ray <c>(rayOrigin, rayDir)</c>.
    /// </summary>
    public static bool ComputeClosestPointOnAxisRay(
        Vector3 rayOrigin,
        Vector3 rayDir,
        Vector3 lineOrigin,
        Vector3 lineDir,
        out float tAxis)
    {
        tAxis = 0f;
        if (rayDir.LengthSquared() < 1e-8f || lineDir.LengthSquared() < 1e-8f)
        {
            return false;
        }

        var d1 = Vector3.Normalize(lineDir);
        var d2 = Vector3.Normalize(rayDir);
        var r = lineOrigin - rayOrigin;
        float b = Vector3.Dot(d1, d2);
        float c = Vector3.Dot(d1, r);
        float f = Vector3.Dot(d2, r);
        float denom = 1f - b * b;
        if (denom < 1e-5f)
        {
            return false;
        }

        tAxis = (b * f - c) / denom;
        return float.IsFinite(tAxis);
    }

    /// <summary>
    /// Intersects a camera ray with the rotation plane through <paramref name="pivot"/> perpendicular to
    /// <paramref name="planeNormal"/> and returns the signed angle in radians in the <c>(refU, refV)</c> basis.
    /// </summary>
    public static bool TryComputePlaneAngleRadians(
        Vector3 rayOrigin,
        Vector3 rayDir,
        Vector3 pivot,
        Vector3 planeNormal,
        Vector3 refU,
        Vector3 refV,
        out float angleRadians)
    {
        angleRadians = 0f;
        float denom = Vector3.Dot(rayDir, planeNormal);
        if (MathF.Abs(denom) < 0.08f)
        {
            return false;
        }

        float t = Vector3.Dot(pivot - rayOrigin, planeNormal) / denom;
        if (t <= 0f || !float.IsFinite(t))
        {
            return false;
        }

        var offset = (rayOrigin + rayDir * t) - pivot;
        if (offset.LengthSquared() < 1e-8f)
        {
            return false;
        }

        float u = Vector3.Dot(offset, refU);
        float v = Vector3.Dot(offset, refV);
        angleRadians = MathF.Atan2(v, u);
        return float.IsFinite(angleRadians);
    }

    public static Vector3 WorldPositionRHToLocalPositionLH(Vector3 worldPosRH, Matrix4x4 parentWorldLH)
    {
        var worldPosLH = new Vector3(-worldPosRH.X, worldPosRH.Y, worldPosRH.Z);
        if (Matrix4x4.Invert(parentWorldLH, out var invParent))
        {
            var local = Vector3.Transform(worldPosLH, invParent);
            return SanitizeVec3(local, worldPosLH);
        }

        return worldPosLH;
    }

    /// <summary>
    /// Applies an incremental right-handed viewport rotation around <paramref name="worldAxisRH"/>
    /// by <paramref name="angleRadiansRH"/> onto <paramref name="startLocalRotLH"/>, returning the
    /// exact updated Unity left-handed local quaternion.
    /// </summary>
    public static Quaternion ApplyWorldRotationDeltaRHToLocalLH(
        Quaternion startLocalRotLH,
        Matrix4x4 parentWorldLH,
        Vector3 worldAxisRH,
        float angleRadiansRH)
    {
        if (worldAxisRH.LengthSquared() < 1e-8f || MathF.Abs(angleRadiansRH) < 1e-7f)
        {
            return startLocalRotLH;
        }

        var axisNorm = Vector3.Normalize(worldAxisRH);
        // Right-handed viewport rotation delta R_rh = CreateFromAxisAngle(axisRH, angleRH)
        // Conjugated into Unity LH by S_x = diag(-1, 1, 1): S_x * R_rh * S_x
        var deltaRH = Matrix4x4.CreateFromAxisAngle(axisNorm, angleRadiansRH);
        var deltaLH = ConvertRightHandedMatrixToLeftHanded(deltaRH);
        var qDeltaWorldLH = Quaternion.CreateFromRotationMatrix(deltaLH);

        // Extract pure parent world rotation in LH (handling non-uniform/negative parent scales gracefully)
        Quaternion qParentLH = Quaternion.Identity;
        if (Matrix4x4.Decompose(parentWorldLH, out _, out var decomposedParentQ, out _) && decomposedParentQ.LengthSquared() > 1e-12f)
        {
            qParentLH = Quaternion.Normalize(decomposedParentQ);
        }

        // Row-vector convention: R_world_new = R_local_new * R_parent = (R_local_start * R_parent) * R_deltaWorld
        // => R_local_new = R_local_start * R_parent * R_deltaWorld * inv(R_parent)
        // Note: in System.Numerics.Quaternion, (q1 * q2) corresponds to applying q2 then q1 for row-vector matrices:
        // CreateFromQuaternion(q1 * q2) == CreateFromQuaternion(q2) * CreateFromQuaternion(q1) -> wait, verify via matrices!
        var rLocalStart = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(startLocalRotLH));
        var rParent = Matrix4x4.CreateFromQuaternion(qParentLH);
        var rParentInv = Matrix4x4.Transpose(rParent);
        var rLocalNew = rLocalStart * rParent * Matrix4x4.CreateFromQuaternion(qDeltaWorldLH) * rParentInv;
        var qNew = Quaternion.CreateFromRotationMatrix(rLocalNew);
        return qNew.LengthSquared() > 1e-12f ? Quaternion.Normalize(qNew) : startLocalRotLH;
    }

    public static float DistanceRayToPoint(Vector3 rayOrigin, Vector3 rayDir, Vector3 point, out float rayT)
    {
        var diff = point - rayOrigin;
        rayT = MathF.Max(0f, Vector3.Dot(diff, rayDir));
        var closest = rayOrigin + rayDir * rayT;
        return Vector3.Distance(closest, point);
    }

    public static float DistanceRayToSegment(
        Vector3 rayOrigin,
        Vector3 rayDir,
        Vector3 segA,
        Vector3 segB,
        out float rayT)
    {
        var u = rayDir;
        var v = segB - segA;
        var w = rayOrigin - segA;
        float a = Vector3.Dot(u, u);
        float b = Vector3.Dot(u, v);
        float c = Vector3.Dot(v, v);
        float d = Vector3.Dot(u, w);
        float e = Vector3.Dot(v, w);
        float denom = a * c - b * b;

        float sc;
        float tc;
        if (denom < 1e-7f)
        {
            sc = 0f;
            tc = c > 1e-7f ? Math.Clamp(e / c, 0f, 1f) : 0f;
        }
        else
        {
            sc = (b * e - c * d) / denom;
            tc = (a * e - b * d) / denom;

            if (tc < 0f)
            {
                tc = 0f;
                sc = MathF.Max(0f, -d / a);
            }
            else if (tc > 1f)
            {
                tc = 1f;
                sc = MathF.Max(0f, (-d + b) / a);
            }
            else if (sc < 0f)
            {
                sc = 0f;
                tc = c > 1e-7f ? Math.Clamp(e / c, 0f, 1f) : 0f;
            }
        }

        rayT = sc;
        var pRay = rayOrigin + u * sc;
        var pSeg = segA + v * tc;
        return Vector3.Distance(pRay, pSeg);
    }

    private static bool MatricesApproximatelyEqual(Matrix4x4 a, Matrix4x4 b, float tol)
    {
        return MathF.Abs(a.M11 - b.M11) <= tol && MathF.Abs(a.M12 - b.M12) <= tol && MathF.Abs(a.M13 - b.M13) <= tol && MathF.Abs(a.M14 - b.M14) <= tol
            && MathF.Abs(a.M21 - b.M21) <= tol && MathF.Abs(a.M22 - b.M22) <= tol && MathF.Abs(a.M23 - b.M23) <= tol && MathF.Abs(a.M24 - b.M24) <= tol
            && MathF.Abs(a.M31 - b.M31) <= tol && MathF.Abs(a.M32 - b.M32) <= tol && MathF.Abs(a.M33 - b.M33) <= tol && MathF.Abs(a.M34 - b.M34) <= tol
            && MathF.Abs(a.M41 - b.M41) <= tol && MathF.Abs(a.M42 - b.M42) <= tol && MathF.Abs(a.M43 - b.M43) <= tol && MathF.Abs(a.M44 - b.M44) <= tol;
    }

    private static bool IsFiniteMatrix(Matrix4x4 m)
    {
        return float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
            && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
            && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
            && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
    }

    private static Vector3 SanitizeVec3(Vector3 v, Vector3 fallback) => new(
        float.IsFinite(v.X) ? v.X : fallback.X,
        float.IsFinite(v.Y) ? v.Y : fallback.Y,
        float.IsFinite(v.Z) ? v.Z : fallback.Z);
}

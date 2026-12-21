using System;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static class SceneVisibility
{
    internal static bool TryProjectBoxToNdc(
        Vec3 low, Vec3 high, in System.Numerics.Matrix4x4 matrix, bool reversedZ, bool zClip,
        out float minX, out float maxX, out float minY, out float maxY, out float minZ, out float maxZ)
    {
        if (!IsFiniteVec3(low) || !IsFiniteVec3(high))
        {
            minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
            return true;
        }

        var extent = high - low;
        var c0 = Vec4.Transform(new Vec4(low, 1f), matrix);
        var dx = new Vec4(matrix.M11, matrix.M12, matrix.M13, matrix.M14) * extent.X;
        var dy = new Vec4(matrix.M21, matrix.M22, matrix.M23, matrix.M24) * extent.Y;
        var dz = new Vec4(matrix.M31, matrix.M32, matrix.M33, matrix.M34) * extent.Z;

        Span<Vec4> corners = stackalloc Vec4[8];
        corners[0] = c0;
        corners[1] = c0 + dx;
        corners[2] = c0 + dy;
        corners[3] = corners[2] + dx;
        corners[4] = c0 + dz;
        corners[5] = corners[4] + dx;
        corners[6] = corners[4] + dy;
        corners[7] = corners[6] + dx;

        int outMask = 0x7F;
        bool anyNearCross = false;
        for (int i = 0; i < 8; i++)
        {
            var c = corners[i];
            if (!IsFiniteVec4(c))
            {
                minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                return true;
            }

            int m = 0;
            if (c.X < -c.W) m |= 1;
            if (c.X > c.W) m |= 2;
            if (c.Y < -c.W) m |= 4;
            if (c.Y > c.W) m |= 8;
            if (c.W <= 0f) m |= 16;
            if (c.Z < 0f) m |= 32;
            if (c.Z > c.W) m |= 64;
            outMask &= m;

            float nearDist = reversedZ ? (c.W - c.Z) : c.Z;
            if (nearDist < 0f || c.W <= 1e-6f) anyNearCross = true;
        }

        int rejectMask = zClip ? 0x7F : 0x1F;
        if ((outMask & rejectMask) != 0)
        {
            minX = maxX = minY = maxY = minZ = maxZ = 0f;
            return false;
        }

        minX = float.PositiveInfinity; maxX = float.NegativeInfinity;
        minY = float.PositiveInfinity; maxY = float.NegativeInfinity;
        minZ = float.PositiveInfinity; maxZ = float.NegativeInfinity;

        if (!anyNearCross)
        {
            for (int i = 0; i < 8; i++)
            {
                var c = corners[i];
                float invW = 1f / c.W;
                AccumulateNdc(c.X * invW, c.Y * invW, c.Z * invW,
                    ref minX, ref maxX, ref minY, ref maxY, ref minZ, ref maxZ);
            }
        }
        else
        {
            if (!zClip)
            {
                minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                return true;
            }

            int kept = 0;
            for (int i = 0; i < 8; i++)
            {
                var c = corners[i];
                float d = reversedZ ? (c.W - c.Z) : c.Z;
                if (d >= 0f)
                {
                    if (c.W <= 1e-6f)
                    {
                        minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                        return true;
                    }
                    float invW = 1f / c.W;
                    AccumulateNdc(c.X * invW, c.Y * invW, c.Z * invW,
                        ref minX, ref maxX, ref minY, ref maxY, ref minZ, ref maxZ);
                    kept++;
                }
            }

            ReadOnlySpan<byte> edges =
            [
                0, 1, 2, 3, 4, 5, 6, 7,
                0, 2, 1, 3, 4, 6, 5, 7,
                0, 4, 1, 5, 2, 6, 3, 7
            ];
            for (int e = 0; e < 24; e += 2)
            {
                var a = corners[edges[e]];
                var b = corners[edges[e + 1]];
                double da = reversedZ ? ((double)a.W - a.Z) : a.Z;
                double db = reversedZ ? ((double)b.W - b.Z) : b.Z;
                if ((da < 0.0) != (db < 0.0))
                {
                    double t = da / (da - db);
                    double s = 1.0 - t;
                    double pw = a.W * s + b.W * t;
                    if (pw <= 1e-6 || !double.IsFinite(pw))
                    {
                        minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                        return true;
                    }
                    double invW = 1.0 / pw;
                    float nx = (float)((a.X * s + b.X * t) * invW);
                    float ny = (float)((a.Y * s + b.Y * t) * invW);
                    float nz = (float)((a.Z * s + b.Z * t) * invW);
                    if (!float.IsFinite(nx) || !float.IsFinite(ny) || !float.IsFinite(nz))
                    {
                        minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                        return true;
                    }
                    AccumulateNdc(nx, ny, nz, ref minX, ref maxX, ref minY, ref maxY, ref minZ, ref maxZ);
                    kept++;
                }
            }

            if (kept == 0)
            {
                minX = maxX = minY = maxY = minZ = maxZ = 0f;
                return false;
            }
        }

        if (maxX < -1f || minX > 1f || maxY < -1f || minY > 1f)
        {
            return false;
        }
        if (zClip && (reversedZ ? maxZ < 0f : minZ > 1f))
        {
            return false;
        }

        minX = MathF.Max(-1f, minX);
        maxX = MathF.Min(1f, maxX);
        minY = MathF.Max(-1f, minY);
        maxY = MathF.Min(1f, maxY);
        minZ = Math.Clamp(minZ, 0f, 1f);
        maxZ = Math.Clamp(maxZ, 0f, 1f);
        return true;

        static void AccumulateNdc(float nx, float ny, float nz,
            ref float loX, ref float hiX, ref float loY, ref float hiY, ref float loZ, ref float hiZ)
        {
            if (nx < loX) loX = nx;
            if (nx > hiX) hiX = nx;
            if (ny < loY) loY = ny;
            if (ny > hiY) hiY = ny;
            if (nz < loZ) loZ = nz;
            if (nz > hiZ) hiZ = nz;
        }

        static bool IsFiniteVec3(Vec3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        static bool IsFiniteVec4(Vec4 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);
    }

    internal static void ExtractFrustumPlanes6(in Mat4 vp, bool reversedZ, Span<Vec4> planes)
    {
        var c0 = new Vec4(vp.M11, vp.M21, vp.M31, vp.M41);
        var c1 = new Vec4(vp.M12, vp.M22, vp.M32, vp.M42);
        var c2 = new Vec4(vp.M13, vp.M23, vp.M33, vp.M43);
        var c3 = new Vec4(vp.M14, vp.M24, vp.M34, vp.M44);
        planes[0] = c3 + c0;
        planes[1] = c3 - c0;
        planes[2] = c3 + c1;
        planes[3] = c3 - c1;
        planes[4] = reversedZ ? c3 - c2 : c2;
        planes[5] = reversedZ ? c2 : c3 - c2;
    }

    internal static bool AabbIntersectsFrustum(Vec3 min, Vec3 max, ReadOnlySpan<Vec4> planes)
    {
        for (int i = 0; i < 6; i++)
        {
            var p = planes[i];
            float px = p.X >= 0f ? max.X : min.X;
            float py = p.Y >= 0f ? max.Y : min.Y;
            float pz = p.Z >= 0f ? max.Z : min.Z;
            if (p.X * px + p.Y * py + p.Z * pz + p.W < 0f)
            {
                return false;
            }
        }
        return true;
    }

    internal static bool AabbIntersectsSphereSq(Vec3 min, Vec3 max, Vec3 center, float radiusSq)
    {
        var clamped = Vec3.Clamp(center, min, max);
        return Vec3.DistanceSquared(clamped, center) <= radiusSq;
    }
}

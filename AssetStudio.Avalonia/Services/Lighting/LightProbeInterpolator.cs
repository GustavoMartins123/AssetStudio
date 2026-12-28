#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Lighting;

public readonly record struct ProbeTetrahedron(
    int Index0,
    int Index1,
    int Index2,
    int Index3,
    int Neighbor0,
    int Neighbor1,
    int Neighbor2,
    int Neighbor3,
    Mat4 Matrix3x4)
{
    public bool IsOuterHullTetrahedron => Index3 < 0;

    public int GetVertexIndex(int corner) => corner switch
    {
        0 => Index0,
        1 => Index1,
        2 => Index2,
        _ => Index3
    };

    public int GetNeighborIndex(int face) => face switch
    {
        0 => Neighbor0,
        1 => Neighbor1,
        2 => Neighbor2,
        _ => Neighbor3
    };

    public static bool TryComputeBarycentricMatrix(
        Vec3 p0,
        Vec3 p1,
        Vec3 p2,
        Vec3 p3,
        out Mat4 matrix3x4)
    {
        var e0 = p0 - p3;
        var e1 = p1 - p3;
        var e2 = p2 - p3;

        var c0 = Vec3.Cross(e1, e2);
        var c1 = Vec3.Cross(e2, e0);
        var c2 = Vec3.Cross(e0, e1);
        float det = Vec3.Dot(e0, c0);
        if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-12f)
        {
            matrix3x4 = default;
            return false;
        }

        float invDet = 1f / det;
        var r0 = c0 * invDet;
        var r1 = c1 * invDet;
        var r2 = c2 * invDet;

        matrix3x4 = new Mat4(
            r0.X, r0.Y, r0.Z, -Vec3.Dot(r0, p3),
            r1.X, r1.Y, r1.Z, -Vec3.Dot(r1, p3),
            r2.X, r2.Y, r2.Z, -Vec3.Dot(r2, p3),
            0f, 0f, 0f, 1f);
        return true;
    }

    public Vec4 ComputeBarycentric(Vec3 worldPos)
    {
        float w0 = Matrix3x4.M11 * worldPos.X + Matrix3x4.M12 * worldPos.Y + Matrix3x4.M13 * worldPos.Z + Matrix3x4.M14;
        float w1 = Matrix3x4.M21 * worldPos.X + Matrix3x4.M22 * worldPos.Y + Matrix3x4.M23 * worldPos.Z + Matrix3x4.M24;
        float w2 = Matrix3x4.M31 * worldPos.X + Matrix3x4.M32 * worldPos.Y + Matrix3x4.M33 * worldPos.Z + Matrix3x4.M34;
        float w3 = 1f - w0 - w1 - w2;
        return new Vec4(w0, w1, w2, w3);
    }
}

public readonly record struct LightProbeEvaluationResult(
    UnityShaderShVectors Sh,
    Vec4 ProbesOcclusion,
    bool UsedTetrahedralWalk,
    bool UsedHullExtrapolation,
    int TetraIndex);

public readonly record struct LppvVolumeDescriptor(
    Vec3 Origin,
    Vec3 Size,
    Mat4 WorldToLocal,
    int ResolutionX,
    int ResolutionY,
    int ResolutionZ,
    bool TransformToLocal = true,
    bool HighPrecisionFloat = false);

internal sealed record LppvVolumeTextureData(
    int TextureWidth,
    int TextureHeight,
    int TextureDepth,
    int CellResolutionX,
    int CellResolutionY,
    int CellResolutionZ,
    bool HighPrecisionFloat,
    byte[] Pixels,
    Vec4 ProbeVolumeParams,
    Mat4 WorldToObject,
    Vec4 ProbeVolumeMin,
    Vec4 ProbeVolumeSizeInv,
    bool HasOcclusion);

internal sealed class LightProbeField
{
    private const int CoeffCount = SphericalHarmonicsL2.CoefficientCount;
    private const float InsideEpsilon = -1e-4f;
    private const float DistanceEpsilonSq = 1e-4f;
    private const int DefaultNeighborCount = 4;

    private readonly Vec3[] _positions;
    private readonly float[] _coefficients;
    private readonly Vec4[]? _occlusion;
    private readonly ProbeTetrahedron[] _tetrahedra;
    private readonly Vec3[] _hullRays;
    private readonly Vec3 _boundsMin;
    private readonly Vec3 _boundsMax;
    private readonly float _cellSize;
    private readonly float _invCellSize;
    private readonly Dictionary<CellKey, int[]> _spatialGrid;
    private readonly int[] _tetraGridHint;
    private readonly Dictionary<CellKey, int> _tetraSpatialHints;

    public int ProbeCount => _positions.Length;
    public int TetrahedronCount => _tetrahedra.Length;
    public bool HasTetrahedralization => _tetrahedra.Length > 0;
    public bool HasOcclusion => _occlusion != null && _occlusion.Length == _positions.Length;
    public Vec3 BoundsMin => _boundsMin;
    public Vec3 BoundsMax => _boundsMax;

    private readonly record struct CellKey(int X, int Y, int Z);

    private LightProbeField(
        Vec3[] positions,
        float[] coefficients,
        Vec4[]? occlusion,
        ProbeTetrahedron[] tetrahedra,
        Vec3[] hullRays)
    {
        _positions = positions;
        _coefficients = coefficients;
        _occlusion = occlusion;
        _tetrahedra = tetrahedra;
        _hullRays = hullRays;

        if (positions.Length == 0)
        {
            _boundsMin = Vec3.Zero;
            _boundsMax = Vec3.Zero;
            _cellSize = 1f;
            _invCellSize = 1f;
            _spatialGrid = new Dictionary<CellKey, int[]>();
            _tetraGridHint = Array.Empty<int>();
            _tetraSpatialHints = new Dictionary<CellKey, int>();
            return;
        }

        var min = new Vec3(float.PositiveInfinity);
        var max = new Vec3(float.NegativeInfinity);
        for (int i = 0; i < positions.Length; i++)
        {
            min = Vec3.Min(min, positions[i]);
            max = Vec3.Max(max, positions[i]);
        }
        _boundsMin = min;
        _boundsMax = max;

        var extent = max - min;
        float volume = MathF.Max(extent.X, 1e-3f) * MathF.Max(extent.Y, 1e-3f) * MathF.Max(extent.Z, 1e-3f);
        float maxSpan = MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z));
        float estSpacing = positions.Length > 1
            ? MathF.Cbrt(volume / positions.Length)
            : MathF.Max(maxSpan, 1f);
        _cellSize = float.IsFinite(estSpacing) && estSpacing > 1e-3f ? estSpacing : 1f;
        _invCellSize = 1f / _cellSize;

        var tempBuckets = new Dictionary<CellKey, List<int>>();
        for (int i = 0; i < positions.Length; i++)
        {
            var key = ToCellKey(positions[i]);
            if (!tempBuckets.TryGetValue(key, out var list))
            {
                list = new List<int>(4);
                tempBuckets[key] = list;
            }
            list.Add(i);
        }

        _spatialGrid = new Dictionary<CellKey, int[]>(tempBuckets.Count);
        foreach (var pair in tempBuckets)
        {
            _spatialGrid[pair.Key] = pair.Value.ToArray();
        }

        _tetraSpatialHints = new Dictionary<CellKey, int>();
        _tetraGridHint = new int[positions.Length];
        Array.Fill(_tetraGridHint, -1);
        for (int t = 0; t < tetrahedra.Length; t++)
        {
            ref readonly var tet = ref tetrahedra[t];
            if (tet.IsOuterHullTetrahedron)
            {
                continue;
            }

            if ((uint)tet.Index0 < (uint)positions.Length) _tetraGridHint[tet.Index0] = t;
            if ((uint)tet.Index1 < (uint)positions.Length) _tetraGridHint[tet.Index1] = t;
            if ((uint)tet.Index2 < (uint)positions.Length) _tetraGridHint[tet.Index2] = t;
            if ((uint)tet.Index3 < (uint)positions.Length) _tetraGridHint[tet.Index3] = t;

            if (TryGetTetraVertices(in tet, out var p0, out var p1, out var p2, out var p3))
            {
                var centroid = (p0 + p1 + p2 + p3) * 0.25f;
                _tetraSpatialHints.TryAdd(ToCellKey(centroid), t);
            }
        }
    }

    public static LightProbeField FromLightProbes(LightProbes probes)
    {
        ArgumentNullException.ThrowIfNull(probes);

        ProbeTetrahedron[]? convertedTets = null;
        if (probes.m_Tetrahedra is { Length: > 0 } srcTets)
        {
            convertedTets = new ProbeTetrahedron[srcTets.Length];
            for (int t = 0; t < srcTets.Length; t++)
            {
                var src = srcTets[t];
                if (src == null)
                {
                    convertedTets[t] = new ProbeTetrahedron(-1, -1, -1, -1, -1, -1, -1, -1, default);
                    continue;
                }

                var indices = src.indices;
                var neighbors = src.neighbors;
                var matrix = src.matrix;
                int i0 = indices is { Length: > 0 } ? indices[0] : -1;
                int i1 = indices is { Length: > 1 } ? indices[1] : -1;
                int i2 = indices is { Length: > 2 } ? indices[2] : -1;
                int i3 = indices is { Length: > 3 } ? indices[3] : -1;
                int n0 = neighbors is { Length: > 0 } ? neighbors[0] : -1;
                int n1 = neighbors is { Length: > 1 } ? neighbors[1] : -1;
                int n2 = neighbors is { Length: > 2 } ? neighbors[2] : -1;
                int n3 = neighbors is { Length: > 3 } ? neighbors[3] : -1;
                Mat4 mat = matrix is { Length: >= 12 }
                    ? new Mat4(
                        Sanitize(matrix[0]), Sanitize(matrix[1]), Sanitize(matrix[2]), Sanitize(matrix[3]),
                        Sanitize(matrix[4]), Sanitize(matrix[5]), Sanitize(matrix[6]), Sanitize(matrix[7]),
                        Sanitize(matrix[8]), Sanitize(matrix[9]), Sanitize(matrix[10]), Sanitize(matrix[11]),
                        0f, 0f, 0f, 1f)
                    : default;
                convertedTets[t] = new ProbeTetrahedron(i0, i1, i2, i3, n0, n1, n2, n3, mat);
            }
        }

        Vec3[]? convertedRays = null;
        if (probes.m_HullRays is { Length: > 0 } srcRays)
        {
            convertedRays = new Vec3[srcRays.Length];
            for (int i = 0; i < srcRays.Length; i++)
            {
                convertedRays[i] = new Vec3(Sanitize(srcRays[i].X), Sanitize(srcRays[i].Y), Sanitize(srcRays[i].Z));
            }
        }

        return CreateFieldFromProbes(probes, convertedTets ?? [], convertedRays ?? []);
    }

    public static LightProbeField FromLightProbes(
        LightProbes probes,
        ReadOnlySpan<ProbeTetrahedron> tetrahedra,
        ReadOnlySpan<Vec3> hullRays = default)
    {
        ArgumentNullException.ThrowIfNull(probes);
        return CreateFieldFromProbes(probes, tetrahedra.ToArray(), hullRays.ToArray());
    }

    private static LightProbeField CreateFieldFromProbes(
        LightProbes probes,
        ProbeTetrahedron[] tetrahedra,
        Vec3[] hullRays)
    {
        if (probes.IsTruncated || probes.m_Positions.Length != probes.m_BakedCoefficients.Length)
        {
            throw new InvalidDataException("Incomplete light probe data or mismatched positions and SH coefficients.");
        }
        int count = Math.Min(probes.m_Positions.Length, probes.m_BakedCoefficients.Length);
        if (count <= 0)
        {
            return new LightProbeField(Array.Empty<Vec3>(), Array.Empty<float>(), null, Array.Empty<ProbeTetrahedron>(), Array.Empty<Vec3>());
        }

        var positions = new Vec3[count];
        var coeffs = new float[checked(count * CoeffCount)];
        for (int i = 0; i < count; i++)
        {
            var srcPos = probes.m_Positions[i];
            positions[i] = new Vec3(Sanitize(srcPos.X), Sanitize(srcPos.Y), Sanitize(srcPos.Z));
            var sh = probes.m_BakedCoefficients[i];
            int dstBase = i * CoeffCount;
            for (int c = 0; c < CoeffCount; c++)
            {
                coeffs[dstBase + c] = Sanitize(sh[c]);
            }
        }

        Vec4[]? occlusion = null;
        if (probes.m_BakedLightOcclusion.Length >= count)
        {
            occlusion = new Vec4[count];
            for (int i = 0; i < count; i++)
            {
                occlusion[i] = ConvertProbeOcclusion(probes.m_BakedLightOcclusion[i]);
            }
        }

        return CreateNormalizedField(positions, coeffs, occlusion, tetrahedra, hullRays);
    }

    public static LightProbeField FromArrays(
        ReadOnlySpan<Vec3> positions,
        ReadOnlySpan<SphericalHarmonicsL2> bakedCoefficients,
        ReadOnlySpan<Vec4> bakedOcclusion = default,
        ReadOnlySpan<ProbeTetrahedron> tetrahedra = default,
        ReadOnlySpan<Vec3> hullRays = default)
    {
        int count = Math.Min(positions.Length, bakedCoefficients.Length);
        if (count <= 0)
        {
            return new LightProbeField(Array.Empty<Vec3>(), Array.Empty<float>(), null, Array.Empty<ProbeTetrahedron>(), Array.Empty<Vec3>());
        }

        var posCopy = new Vec3[count];
        var coeffCopy = new float[checked(count * CoeffCount)];
        for (int i = 0; i < count; i++)
        {
            posCopy[i] = SanitizeVec3(positions[i]);
            var sh = bakedCoefficients[i];
            int dstBase = i * CoeffCount;
            for (int c = 0; c < CoeffCount; c++)
            {
                coeffCopy[dstBase + c] = Sanitize(sh[c]);
            }
        }

        Vec4[]? occCopy = null;
        if (bakedOcclusion.Length >= count)
        {
            occCopy = new Vec4[count];
            for (int i = 0; i < count; i++)
            {
                occCopy[i] = SanitizeOcclusion(bakedOcclusion[i]);
            }
        }

        return CreateNormalizedField(posCopy, coeffCopy, occCopy, tetrahedra.ToArray(), hullRays.ToArray());
    }

    public static LightProbeField FromFlatCoefficients(
        ReadOnlySpan<Vec3> positions,
        ReadOnlySpan<float> bakedCoefficients27PerProbe,
        ReadOnlySpan<Vec4> bakedOcclusion = default,
        ReadOnlySpan<ProbeTetrahedron> tetrahedra = default,
        ReadOnlySpan<Vec3> hullRays = default)
    {
        int maxFromCoeffs = bakedCoefficients27PerProbe.Length / CoeffCount;
        int count = Math.Min(positions.Length, maxFromCoeffs);
        if (count <= 0)
        {
            return new LightProbeField(Array.Empty<Vec3>(), Array.Empty<float>(), null, Array.Empty<ProbeTetrahedron>(), Array.Empty<Vec3>());
        }

        var posCopy = new Vec3[count];
        var coeffCopy = new float[checked(count * CoeffCount)];
        for (int i = 0; i < count; i++)
        {
            posCopy[i] = SanitizeVec3(positions[i]);
            int baseIdx = i * CoeffCount;
            for (int c = 0; c < CoeffCount; c++)
            {
                coeffCopy[baseIdx + c] = Sanitize(bakedCoefficients27PerProbe[baseIdx + c]);
            }
        }

        Vec4[]? occCopy = null;
        if (bakedOcclusion.Length >= count)
        {
            occCopy = new Vec4[count];
            for (int i = 0; i < count; i++)
            {
                occCopy[i] = SanitizeOcclusion(bakedOcclusion[i]);
            }
        }

        return CreateNormalizedField(posCopy, coeffCopy, occCopy, tetrahedra.ToArray(), hullRays.ToArray());
    }

    public static Vec4 ConvertProbeOcclusion(LightProbeOcclusion? occ)
    {
        if (occ == null)
        {
            return Vec4.One;
        }

        float r = 1f, g = 1f, b = 1f, a = 1f;
        int len = Math.Min(occ.m_Occlusion.Length, occ.m_OcclusionMaskChannel.Length);
        for (int i = 0; i < len; i++)
        {
            sbyte channel = occ.m_OcclusionMaskChannel[i];
            float value = Sanitize(occ.m_Occlusion[i]);
            value = Math.Clamp(value, 0f, 1f);
            switch (channel)
            {
                case 0: r = value; break;
                case 1: g = value; break;
                case 2: b = value; break;
                case 3: a = value; break;
            }
        }

        return new Vec4(r, g, b, a);
    }

    public LightProbeEvaluationResult Evaluate(Vec3 worldPosUnity)
    {
        int hint = -1;
        return Evaluate(worldPosUnity, ref hint);
    }

    public LightProbeEvaluationResult Evaluate(Vec3 worldPosUnity, ref int lastTetraIndex)
    {
        if (_positions.Length == 0)
        {
            return new LightProbeEvaluationResult(default, Vec4.One, false, false, -1);
        }

        var pos = SanitizeVec3(worldPosUnity);
        if (_positions.Length == 1)
        {
            Span<float> single = stackalloc float[CoeffCount];
            _coefficients.AsSpan(0, CoeffCount).CopyTo(single);
            var singleOcc = _occlusion != null ? _occlusion[0] : Vec4.One;
            return new LightProbeEvaluationResult(SphericalHarmonicsL2.ToUnityShaderVectors(single), singleOcc, false, false, -1);
        }

        if (_tetrahedra.Length > 0)
        {
            if (!TryEvaluateTetrahedral(pos, ref lastTetraIndex, out var tetResult))
            {
                throw new InvalidDataException("Light probe tetrahedralization has an invalid or cyclic neighborhood.");
            }
            return tetResult;
        }

        lastTetraIndex = -1;
        return EvaluateInverseDistanceWeighted(pos);
    }

    private bool TryEvaluateTetrahedral(Vec3 pos, ref int lastTetraIndex, out LightProbeEvaluationResult result)
    {
        result = default;
        int tetCount = _tetrahedra.Length;
        int current = lastTetraIndex;
        // A hull triangle only describes extrapolation outside a face. It cannot locate the next sample.
        if ((uint)current >= (uint)tetCount || _tetrahedra[current].IsOuterHullTetrahedron)
        {
            current = FindStartingTetrahedron(pos);
            if ((uint)current >= (uint)tetCount)
            {
                return false;
            }
        }

        // Brent's cycle detection keeps the walk local, without clearing a field-sized bitset per voxel.
        int checkpoint = current;
        int sinceCheckpoint = 0;
        long interval = 1;
        for (int iter = 0; iter < tetCount; iter++)
        {
            ref readonly var tet = ref _tetrahedra[current];
            if (tet.IsOuterHullTetrahedron)
            {
                return TryEvaluateOuterHullTriangle(pos, in tet, current, out result);
            }

            var bary = tet.ComputeBarycentric(pos);
            if (!float.IsFinite(bary.X) || !float.IsFinite(bary.Y) || !float.IsFinite(bary.Z) || !float.IsFinite(bary.W))
            {
                return false;
            }

            if (bary.X >= InsideEpsilon && bary.Y >= InsideEpsilon && bary.Z >= InsideEpsilon && bary.W >= InsideEpsilon)
            {
                lastTetraIndex = current;
                result = InterpolateTetrahedron(in tet, bary, usedHullExtrapolation: false, current);
                return true;
            }

            int exitFace = FindMostNegativeComponent(bary);
            int next = tet.GetNeighborIndex(exitFace);
            if (next < 0)
            {
                lastTetraIndex = current;
                return TryExtrapolateAcrossHullFace(pos, in tet, exitFace, current, out result);
            }

            if (next >= tetCount || next == checkpoint)
            {
                return false;
            }

            if (++sinceCheckpoint == interval)
            {
                checkpoint = next;
                sinceCheckpoint = 0;
                interval *= 2;
            }
            current = next;
        }

        return false;
    }

    private int FindStartingTetrahedron(Vec3 pos)
    {
        var key = ToCellKey(pos);
        if (_tetraSpatialHints.TryGetValue(key, out int cellHint))
        {
            return cellHint;
        }

        int nearestProbe = FindNearestProbeIndex(pos);
        if ((uint)nearestProbe < (uint)_tetraGridHint.Length && _tetraGridHint[nearestProbe] >= 0)
        {
            return _tetraGridHint[nearestProbe];
        }

        for (int t = 0; t < _tetrahedra.Length; t++)
        {
            if (!_tetrahedra[t].IsOuterHullTetrahedron)
            {
                return t;
            }
        }

        return 0;
    }

    private bool TryEvaluateOuterHullTriangle(
        Vec3 pos,
        in ProbeTetrahedron tet,
        int tetIndex,
        out LightProbeEvaluationResult result)
    {
        result = default;
        if ((uint)tet.Index0 >= (uint)_positions.Length
            || (uint)tet.Index1 >= (uint)_positions.Length
            || (uint)tet.Index2 >= (uint)_positions.Length)
        {
            return false;
        }

        var mat3x4 = tet.Matrix3x4;
        if (!HasFiniteNonZeroMatrix(in mat3x4))
        {
            return TryProjectOntoTriangle(pos, tet.Index0, tet.Index1, tet.Index2, tetIndex, out result);
        }

        var raw = tet.ComputeBarycentric(pos);
        float u = raw.X;
        float v = raw.Y;
        float w = 1f - u - v;
        if (!float.IsFinite(u) || !float.IsFinite(v) || !float.IsFinite(w))
        {
            return TryProjectOntoTriangle(pos, tet.Index0, tet.Index1, tet.Index2, tetIndex, out result);
        }

        var weights = ClampTriangleBarycentric(u, v, w);
        result = InterpolateTriangle(tet.Index0, tet.Index1, tet.Index2, weights, tetIndex);
        return true;
    }

    private bool TryExtrapolateAcrossHullFace(
        Vec3 pos,
        in ProbeTetrahedron tet,
        int exitFace,
        int tetIndex,
        out LightProbeEvaluationResult result)
    {
        result = default;
        int i0 = exitFace == 0 ? tet.Index1 : tet.Index0;
        int i1 = exitFace <= 1 ? tet.Index2 : tet.Index1;
        int i2 = exitFace == 3 ? tet.Index2 : tet.Index3;
        if ((uint)i0 >= (uint)_positions.Length || (uint)i1 >= (uint)_positions.Length || (uint)i2 >= (uint)_positions.Length)
        {
            return false;
        }

        // If hull rays are present, project onto the outer triangle along the averaged vertex hull ray before clamping.
        var ray = Vec3.Zero;
        if (_hullRays.Length > 0)
        {
            if ((uint)i0 < (uint)_hullRays.Length) ray += _hullRays[i0];
            if ((uint)i1 < (uint)_hullRays.Length) ray += _hullRays[i1];
            if ((uint)i2 < (uint)_hullRays.Length) ray += _hullRays[i2];
        }

        var p0 = _positions[i0];
        var p1 = _positions[i1];
        var p2 = _positions[i2];
        var edge1 = p1 - p0;
        var edge2 = p2 - p0;
        var faceNormal = Vec3.Cross(edge1, edge2);
        float normalLenSq = faceNormal.LengthSquared();
        if (!float.IsFinite(normalLenSq) || normalLenSq <= 1e-10f)
        {
            return false;
        }

        Vec3 projPoint;
        float rayDenom = Vec3.Dot(ray, faceNormal);
        if (ray.LengthSquared() > 1e-8f && MathF.Abs(rayDenom) > 1e-6f)
        {
            float t = Vec3.Dot(p0 - pos, faceNormal) / rayDenom;
            projPoint = pos + ray * t;
        }
        else
        {
            float invLenSq = 1f / normalLenSq;
            float dist = Vec3.Dot(pos - p0, faceNormal) * invLenSq;
            projPoint = pos - faceNormal * dist;
        }

        return TryProjectOntoTriangle(projPoint, i0, i1, i2, tetIndex, out result);
    }

    private bool TryProjectOntoTriangle(
        Vec3 point,
        int i0,
        int i1,
        int i2,
        int tetIndex,
        out LightProbeEvaluationResult result)
    {
        var p0 = _positions[i0];
        var p1 = _positions[i1];
        var p2 = _positions[i2];
        var v0 = p1 - p0;
        var v1 = p2 - p0;
        var v2 = point - p0;

        float d00 = Vec3.Dot(v0, v0);
        float d01 = Vec3.Dot(v0, v1);
        float d11 = Vec3.Dot(v1, v1);
        float d20 = Vec3.Dot(v2, v0);
        float d21 = Vec3.Dot(v2, v1);
        float denom = d00 * d11 - d01 * d01;
        if (!float.IsFinite(denom) || MathF.Abs(denom) <= 1e-10f)
        {
            result = default;
            return false;
        }

        float invDenom = 1f / denom;
        float w1 = (d11 * d20 - d01 * d21) * invDenom;
        float w2 = (d00 * d21 - d01 * d20) * invDenom;
        float w0 = 1f - w1 - w2;
        var weights = ClampTriangleBarycentric(w0, w1, w2);
        result = InterpolateTriangle(i0, i1, i2, weights, tetIndex);
        return true;
    }

    private LightProbeEvaluationResult InterpolateTetrahedron(
        in ProbeTetrahedron tet,
        Vec4 bary,
        bool usedHullExtrapolation,
        int tetIndex)
    {
        float w0 = MathF.Max(0f, bary.X);
        float w1 = MathF.Max(0f, bary.Y);
        float w2 = MathF.Max(0f, bary.Z);
        float w3 = MathF.Max(0f, bary.W);
        float sum = w0 + w1 + w2 + w3;
        if (sum > 1e-6f)
        {
            float inv = 1f / sum;
            w0 *= inv;
            w1 *= inv;
            w2 *= inv;
            w3 *= inv;
        }
        else
        {
            w0 = 0.25f; w1 = 0.25f; w2 = 0.25f; w3 = 0.25f;
        }

        Span<float> sh = stackalloc float[CoeffCount];
        int b0 = tet.Index0 * CoeffCount;
        int b1 = tet.Index1 * CoeffCount;
        int b2 = tet.Index2 * CoeffCount;
        int b3 = tet.Index3 * CoeffCount;
        for (int c = 0; c < CoeffCount; c++)
        {
            sh[c] = _coefficients[b0 + c] * w0
                + _coefficients[b1 + c] * w1
                + _coefficients[b2 + c] * w2
                + _coefficients[b3 + c] * w3;
        }

        Vec4 occ = _occlusion != null
            ? _occlusion[tet.Index0] * w0
                + _occlusion[tet.Index1] * w1
                + _occlusion[tet.Index2] * w2
                + _occlusion[tet.Index3] * w3
            : Vec4.One;

        return new LightProbeEvaluationResult(
            SphericalHarmonicsL2.ToUnityShaderVectors(sh),
            SanitizeOcclusion(occ),
            UsedTetrahedralWalk: true,
            UsedHullExtrapolation: usedHullExtrapolation,
            TetraIndex: tetIndex);
    }

    private LightProbeEvaluationResult InterpolateTriangle(
        int i0,
        int i1,
        int i2,
        Vec3 weights,
        int tetIndex)
    {
        Span<float> sh = stackalloc float[CoeffCount];
        int b0 = i0 * CoeffCount;
        int b1 = i1 * CoeffCount;
        int b2 = i2 * CoeffCount;
        for (int c = 0; c < CoeffCount; c++)
        {
            sh[c] = _coefficients[b0 + c] * weights.X
                + _coefficients[b1 + c] * weights.Y
                + _coefficients[b2 + c] * weights.Z;
        }

        Vec4 occ = _occlusion != null
            ? _occlusion[i0] * weights.X
                + _occlusion[i1] * weights.Y
                + _occlusion[i2] * weights.Z
            : Vec4.One;

        return new LightProbeEvaluationResult(
            SphericalHarmonicsL2.ToUnityShaderVectors(sh),
            SanitizeOcclusion(occ),
            UsedTetrahedralWalk: true,
            UsedHullExtrapolation: true,
            TetraIndex: tetIndex);
    }

    private LightProbeEvaluationResult EvaluateInverseDistanceWeighted(Vec3 pos)
    {
        int k = Math.Min(DefaultNeighborCount, _positions.Length);
        Span<int> bestIndices = stackalloc int[DefaultNeighborCount];
        Span<float> bestDistSq = stackalloc float[DefaultNeighborCount];
        int found = 0;

        var centerKey = ToCellKey(pos);
        int maxRadius = ComputeGridMaxSpan();
        int searchRadius = 0;
        long visitedCells = 0;
        bool satisfiedBound = false;

        while (searchRadius <= maxRadius)
        {
            long outerSide = 2L * searchRadius + 1L;
            long innerSide = searchRadius == 0 ? 0L : 2L * searchRadius - 1L;
            long shellCells = outerSide * outerSide * outerSide - innerSide * innerSide * innerSide;
            if (visitedCells + shellCells > _positions.Length)
            {
                break;
            }
            visitedCells += shellCells;

            GatherRingCandidates(centerKey, searchRadius, pos, bestIndices, bestDistSq, k, ref found);
            if (found >= k)
            {
                float maxFoundDistSq = bestDistSq[found - 1];
                float minBoundaryDist = MathF.Max(0f, searchRadius * _cellSize);
                if (maxFoundDistSq <= minBoundaryDist * minBoundaryDist)
                {
                    satisfiedBound = true;
                    break;
                }
            }
            searchRadius++;
        }

        if (!satisfiedBound)
        {
            found = 0;
            for (int i = 0; i < _positions.Length; i++)
            {
                float dSq = Vec3.DistanceSquared(pos, _positions[i]);
                InsertNeighbor(i, dSq, bestIndices, bestDistSq, k, ref found);
            }
        }

        if (found == 0)
        {
            return new LightProbeEvaluationResult(default, Vec4.One, false, false, -1);
        }

        Span<float> sh = stackalloc float[CoeffCount];
        sh.Clear();
        var occ = Vec4.Zero;
        float wSum = 0f;

        if (bestDistSq[0] <= 1e-8f)
        {
            int exactIdx = bestIndices[0];
            _coefficients.AsSpan(exactIdx * CoeffCount, CoeffCount).CopyTo(sh);
            occ = _occlusion != null ? _occlusion[exactIdx] : Vec4.One;
            return new LightProbeEvaluationResult(
                SphericalHarmonicsL2.ToUnityShaderVectors(sh),
                SanitizeOcclusion(occ),
                UsedTetrahedralWalk: false,
                UsedHullExtrapolation: false,
                TetraIndex: -1);
        }

        // Normalize by the nearest weight first so a far-away sample retains its irradiance.
        float weightScale = bestDistSq[0] + DistanceEpsilonSq;
        for (int n = 0; n < found; n++)
        {
            int idx = bestIndices[n];
            float w = weightScale / (bestDistSq[n] + DistanceEpsilonSq);
            int baseIdx = idx * CoeffCount;
            for (int c = 0; c < CoeffCount; c++)
            {
                sh[c] += _coefficients[baseIdx + c] * w;
            }
            occ += (_occlusion != null ? _occlusion[idx] : Vec4.One) * w;
            wSum += w;
        }

        if (wSum > 1e-8f)
        {
            float inv = 1f / wSum;
            for (int c = 0; c < CoeffCount; c++)
            {
                sh[c] *= inv;
            }
            occ *= inv;
        }
        else
        {
            occ = Vec4.One;
        }

        return new LightProbeEvaluationResult(
            SphericalHarmonicsL2.ToUnityShaderVectors(sh),
            SanitizeOcclusion(occ),
            UsedTetrahedralWalk: false,
            UsedHullExtrapolation: false,
            TetraIndex: -1);
    }

    private void GatherRingCandidates(
        CellKey center,
        int radius,
        Vec3 pos,
        Span<int> bestIndices,
        Span<float> bestDistSq,
        int k,
        ref int found)
    {
        for (int dz = -radius; dz <= radius; dz++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (radius > 0 && Math.Abs(dx) != radius && Math.Abs(dy) != radius && Math.Abs(dz) != radius)
                    {
                        continue;
                    }

                    if (!_spatialGrid.TryGetValue(new CellKey(center.X + dx, center.Y + dy, center.Z + dz), out var bucket))
                    {
                        continue;
                    }

                    for (int b = 0; b < bucket.Length; b++)
                    {
                        int idx = bucket[b];
                        float dSq = Vec3.DistanceSquared(pos, _positions[idx]);
                        InsertNeighbor(idx, dSq, bestIndices, bestDistSq, k, ref found);
                    }
                }
            }
        }
    }

    private int FindNearestProbeIndex(Vec3 pos)
    {
        var center = ToCellKey(pos);
        int bestIdx = -1;
        float bestDistSq = float.PositiveInfinity;
        if (_spatialGrid.TryGetValue(center, out var local))
        {
            for (int i = 0; i < local.Length; i++)
            {
                int idx = local[i];
                float dSq = Vec3.DistanceSquared(pos, _positions[idx]);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestIdx = idx;
                }
            }
            if (bestIdx >= 0)
            {
                return bestIdx;
            }
        }

        for (int i = 0; i < _positions.Length; i++)
        {
            float dSq = Vec3.DistanceSquared(pos, _positions[i]);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    /// <summary>
    /// Packs Unity's <c>unity_ProbeVolumeSH</c> 3D texture atlas (<c>Width = 4 * ResolutionX</c>,
    /// horizontal quarters storing <c>SHAr</c>, <c>SHAg</c>, <c>SHAb</c>, and <c>ProbesOcclusion</c>).
    /// </summary>
    public static LppvVolumeTextureData BuildLppvVolumeTexture(
        in LppvVolumeDescriptor descriptor,
        LightProbeField probeField)
    {
        if (probeField is not { ProbeCount: > 0 })
        {
            throw new InvalidDataException("The light probe proxy volume has no source probes.");
        }
        int resX = descriptor.ResolutionX;
        int resY = descriptor.ResolutionY;
        int resZ = descriptor.ResolutionZ;
        var size = descriptor.Size;
        if (resX <= 0 || resY <= 0 || resZ <= 0
            || size.X <= 0f || size.Y <= 0f || size.Z <= 0f
            || !float.IsFinite(size.X) || !float.IsFinite(size.Y) || !float.IsFinite(size.Z)
            || !float.IsFinite(descriptor.Origin.X) || !float.IsFinite(descriptor.Origin.Y) || !float.IsFinite(descriptor.Origin.Z))
        {
            throw new InvalidDataException("Invalid light probe proxy volume bounds or resolution.");
        }
        var minBounds = descriptor.Origin - size * 0.5f;
        var sizeInv = new Vec3(1f / size.X, 1f / size.Y, 1f / size.Z);

        bool transformToLocal = descriptor.TransformToLocal;
        Mat4 worldToObj = transformToLocal ? descriptor.WorldToLocal : Mat4.Identity;
        Mat4 objToWorld = Mat4.Identity;
        bool hasObjToWorld = false;
        if (transformToLocal)
        {
            if (Mat4.Invert(worldToObj, out var inverted) && HasFiniteNonZeroMatrix(in inverted))
            {
                objToWorld = inverted;
                hasObjToWorld = true;
            }
            else
            {
                throw new InvalidDataException("The light probe proxy volume world-to-local matrix is singular.");
            }
        }

        int texWidth = checked(resX * 4);
        int texHeight = resY;
        int texDepth = resZ;
        bool highPrecisionFloat = descriptor.HighPrecisionFloat;
        int bytesPerTexel = highPrecisionFloat ? 16 : 8;
        int totalTexels = checked(texWidth * texHeight * texDepth);
        var pixels = new byte[checked(totalTexels * bytesPerTexel)];

        bool hasOcclusion = probeField.HasOcclusion;
        int tetraHint = -1;

        float invResX = 1f / resX;
        float invResY = 1f / resY;
        float invResZ = 1f / resZ;

        if (highPrecisionFloat)
        {
            var dst = MemoryMarshal.Cast<byte, float>(pixels.AsSpan());
            for (int z = 0; z < resZ; z++)
            {
                float lz = minBounds.Z + (z + 0.5f) * invResZ * size.Z;
                for (int y = 0; y < resY; y++)
                {
                    float ly = minBounds.Y + (y + 0.5f) * invResY * size.Y;
                    int rowBase = (z * texHeight + y) * texWidth * 4;
                    for (int x = 0; x < resX; x++)
                    {
                        float lx = minBounds.X + (x + 0.5f) * invResX * size.X;
                        var samplePos = new Vec3(lx, ly, lz);
                        if (hasObjToWorld)
                        {
                            samplePos = Vec3.Transform(samplePos, objToWorld);
                        }

                        var eval = probeField.Evaluate(samplePos, ref tetraHint);
                        var sh = eval.Sh;
                        var occ = eval.ProbesOcclusion;

                        WriteFloat4(dst, rowBase + x * 4, sh.ShAr);
                        WriteFloat4(dst, rowBase + (resX + x) * 4, sh.ShAg);
                        WriteFloat4(dst, rowBase + (resX * 2 + x) * 4, sh.ShAb);
                        WriteFloat4(dst, rowBase + (resX * 3 + x) * 4, occ);
                    }
                }
            }
        }
        else
        {
            var dst = MemoryMarshal.Cast<byte, Half>(pixels.AsSpan());
            for (int z = 0; z < resZ; z++)
            {
                float lz = minBounds.Z + (z + 0.5f) * invResZ * size.Z;
                for (int y = 0; y < resY; y++)
                {
                    float ly = minBounds.Y + (y + 0.5f) * invResY * size.Y;
                    int rowBase = (z * texHeight + y) * texWidth * 4;
                    for (int x = 0; x < resX; x++)
                    {
                        float lx = minBounds.X + (x + 0.5f) * invResX * size.X;
                        var samplePos = new Vec3(lx, ly, lz);
                        if (hasObjToWorld)
                        {
                            samplePos = Vec3.Transform(samplePos, objToWorld);
                        }

                        var eval = probeField.Evaluate(samplePos, ref tetraHint);
                        var sh = eval.Sh;
                        var occ = eval.ProbesOcclusion;

                        WriteHalf4(dst, rowBase + x * 4, sh.ShAr);
                        WriteHalf4(dst, rowBase + (resX + x) * 4, sh.ShAg);
                        WriteHalf4(dst, rowBase + (resX * 2 + x) * 4, sh.ShAb);
                        WriteHalf4(dst, rowBase + (resX * 3 + x) * 4, occ);
                    }
                }
            }
        }

        var probeVolumeParams = new Vec4(1f, transformToLocal ? 1f : 0f, 1f / texWidth, hasOcclusion ? 1f : 0f);
        return new LppvVolumeTextureData(
            TextureWidth: texWidth,
            TextureHeight: texHeight,
            TextureDepth: texDepth,
            CellResolutionX: resX,
            CellResolutionY: resY,
            CellResolutionZ: resZ,
            HighPrecisionFloat: highPrecisionFloat,
            Pixels: pixels,
            ProbeVolumeParams: probeVolumeParams,
            WorldToObject: worldToObj,
            ProbeVolumeMin: new Vec4(minBounds, 0f),
            ProbeVolumeSizeInv: new Vec4(sizeInv, 0f),
            HasOcclusion: hasOcclusion);
    }

    public static Vec3 SampleLppvL0L1(
        LppvVolumeTextureData lppv,
        Vec3 worldPos,
        Vec3 worldNormal,
        out Vec4 occlusion)
    {
        ArgumentNullException.ThrowIfNull(lppv);

        var pos = lppv.ProbeVolumeParams.Y >= 0.5f
            ? Vec3.Transform(worldPos, lppv.WorldToObject)
            : worldPos;
        var minBounds = new Vec3(lppv.ProbeVolumeMin.X, lppv.ProbeVolumeMin.Y, lppv.ProbeVolumeMin.Z);
        var sizeInv = new Vec3(lppv.ProbeVolumeSizeInv.X, lppv.ProbeVolumeSizeInv.Y, lppv.ProbeVolumeSizeInv.Z);
        var uvw = (pos - minBounds) * sizeInv;
        float texelSizeX = lppv.ProbeVolumeParams.Z;

        float ux = Math.Clamp(uvw.X * 0.25f, 0.5f * texelSizeX, 0.25f - 0.5f * texelSizeX);
        float uy = Math.Clamp(uvw.Y, 0f, 1f);
        float uz = Math.Clamp(uvw.Z, 0f, 1f);

        var shAr = SampleTex3D(lppv, ux, uy, uz);
        var shAg = SampleTex3D(lppv, ux + 0.25f, uy, uz);
        var shAb = SampleTex3D(lppv, ux + 0.50f, uy, uz);
        occlusion = SampleTex3D(lppv, ux + 0.75f, uy, uz);

        var n4 = new Vec4(worldNormal, 1f);
        return new Vec3(Vec4.Dot(shAr, n4), Vec4.Dot(shAg, n4), Vec4.Dot(shAb, n4));
    }

    private static Vec4 SampleTex3D(LppvVolumeTextureData lppv, float u, float v, float w)
    {
        float fx = Math.Clamp(u * lppv.TextureWidth - 0.5f, 0f, lppv.TextureWidth - 1);
        float fy = Math.Clamp(v * lppv.TextureHeight - 0.5f, 0f, lppv.TextureHeight - 1);
        float fz = Math.Clamp(w * lppv.TextureDepth - 0.5f, 0f, lppv.TextureDepth - 1);

        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int z0 = (int)MathF.Floor(fz);
        int x1 = Math.Min(x0 + 1, lppv.TextureWidth - 1);
        int y1 = Math.Min(y0 + 1, lppv.TextureHeight - 1);
        int z1 = Math.Min(z0 + 1, lppv.TextureDepth - 1);
        float tx = fx - x0;
        float ty = fy - y0;
        float tz = fz - z0;

        var c000 = ReadTexel(lppv, x0, y0, z0);
        var c100 = ReadTexel(lppv, x1, y0, z0);
        var c010 = ReadTexel(lppv, x0, y1, z0);
        var c110 = ReadTexel(lppv, x1, y1, z0);
        var c001 = ReadTexel(lppv, x0, y0, z1);
        var c101 = ReadTexel(lppv, x1, y0, z1);
        var c011 = ReadTexel(lppv, x0, y1, z1);
        var c111 = ReadTexel(lppv, x1, y1, z1);

        var c00 = Vec4.Lerp(c000, c100, tx);
        var c10 = Vec4.Lerp(c010, c110, tx);
        var c01 = Vec4.Lerp(c001, c101, tx);
        var c11 = Vec4.Lerp(c011, c111, tx);
        return Vec4.Lerp(Vec4.Lerp(c00, c10, ty), Vec4.Lerp(c01, c11, ty), tz);
    }

    private static Vec4 ReadTexel(LppvVolumeTextureData lppv, int x, int y, int z)
    {
        int idx = ((z * lppv.TextureHeight + y) * lppv.TextureWidth + x) * 4;
        if (lppv.HighPrecisionFloat)
        {
            var src = MemoryMarshal.Cast<byte, float>(lppv.Pixels.AsSpan());
            return new Vec4(src[idx], src[idx + 1], src[idx + 2], src[idx + 3]);
        }

        var halfSrc = MemoryMarshal.Cast<byte, Half>(lppv.Pixels.AsSpan());
        return new Vec4((float)halfSrc[idx], (float)halfSrc[idx + 1], (float)halfSrc[idx + 2], (float)halfSrc[idx + 3]);
    }

    private static LightProbeField CreateNormalizedField(
        Vec3[] positions,
        float[] coefficients,
        Vec4[]? occlusion,
        ProbeTetrahedron[] tetrahedra,
        Vec3[] hullRays)
    {
        for (int t = 0; t < tetrahedra.Length; t++)
        {
            ref var tet = ref tetrahedra[t];
            if ((uint)tet.Index0 >= (uint)positions.Length
                || (uint)tet.Index1 >= (uint)positions.Length
                || (uint)tet.Index2 >= (uint)positions.Length
                || (!tet.IsOuterHullTetrahedron && (uint)tet.Index3 >= (uint)positions.Length))
            {
                throw new InvalidDataException($"Tetrahedron {t} references a missing light probe.");
            }
            if (tet.IsOuterHullTetrahedron || HasFiniteNonZeroMatrix(tet.Matrix3x4))
            {
                continue;
            }
            if (!ProbeTetrahedron.TryComputeBarycentricMatrix(
                positions[tet.Index0],
                positions[tet.Index1],
                positions[tet.Index2],
                positions[tet.Index3],
                out var computed))
            {
                throw new InvalidDataException($"Tetrahedron {t} has degenerate light probe positions.");
            }
            tet = tet with { Matrix3x4 = computed };
        }

        return new LightProbeField(positions, coefficients, occlusion, tetrahedra, hullRays);
    }

    private bool TryGetTetraVertices(
        in ProbeTetrahedron tet,
        out Vec3 p0,
        out Vec3 p1,
        out Vec3 p2,
        out Vec3 p3)
    {
        if ((uint)tet.Index0 < (uint)_positions.Length
            && (uint)tet.Index1 < (uint)_positions.Length
            && (uint)tet.Index2 < (uint)_positions.Length
            && (uint)tet.Index3 < (uint)_positions.Length)
        {
            p0 = _positions[tet.Index0];
            p1 = _positions[tet.Index1];
            p2 = _positions[tet.Index2];
            p3 = _positions[tet.Index3];
            return true;
        }

        p0 = p1 = p2 = p3 = default;
        return false;
    }

    private int ComputeGridMaxSpan()
    {
        var ext = _boundsMax - _boundsMin;
        float maxExt = MathF.Max(ext.X, MathF.Max(ext.Y, ext.Z));
        return Math.Max(0, (int)MathF.Ceiling(maxExt * _invCellSize));
    }

    private CellKey ToCellKey(Vec3 p) => new(
        (int)MathF.Floor(p.X * _invCellSize),
        (int)MathF.Floor(p.Y * _invCellSize),
        (int)MathF.Floor(p.Z * _invCellSize));

    private static void InsertNeighbor(
        int idx,
        float distSq,
        Span<int> bestIndices,
        Span<float> bestDistSq,
        int k,
        ref int found)
    {
        if (found < k)
        {
            int insertAt = found++;
            while (insertAt > 0 && bestDistSq[insertAt - 1] > distSq)
            {
                bestDistSq[insertAt] = bestDistSq[insertAt - 1];
                bestIndices[insertAt] = bestIndices[insertAt - 1];
                insertAt--;
            }
            bestDistSq[insertAt] = distSq;
            bestIndices[insertAt] = idx;
        }
        else if (distSq < bestDistSq[k - 1])
        {
            int insertAt = k - 1;
            while (insertAt > 0 && bestDistSq[insertAt - 1] > distSq)
            {
                bestDistSq[insertAt] = bestDistSq[insertAt - 1];
                bestIndices[insertAt] = bestIndices[insertAt - 1];
                insertAt--;
            }
            bestDistSq[insertAt] = distSq;
            bestIndices[insertAt] = idx;
        }
    }

    private static int FindMostNegativeComponent(Vec4 bary)
    {
        int minIdx = 0;
        float minVal = bary.X;
        if (bary.Y < minVal) { minVal = bary.Y; minIdx = 1; }
        if (bary.Z < minVal) { minVal = bary.Z; minIdx = 2; }
        if (bary.W < minVal) { minIdx = 3; }
        return minIdx;
    }

    private static Vec3 ClampTriangleBarycentric(float w0, float w1, float w2)
    {
        float c0 = MathF.Max(0f, Sanitize(w0));
        float c1 = MathF.Max(0f, Sanitize(w1));
        float c2 = MathF.Max(0f, Sanitize(w2));
        float sum = c0 + c1 + c2;
        if (sum > 1e-6f)
        {
            float inv = 1f / sum;
            return new Vec3(c0 * inv, c1 * inv, c2 * inv);
        }
        return new Vec3(1f / 3f, 1f / 3f, 1f / 3f);
    }

    private static bool HasFiniteNonZeroMatrix(in Mat4 m)
    {
        return float.IsFinite(m.M11) && float.IsFinite(m.M22) && float.IsFinite(m.M33)
            && (MathF.Abs(m.M11) + MathF.Abs(m.M12) + MathF.Abs(m.M13)
                + MathF.Abs(m.M21) + MathF.Abs(m.M22) + MathF.Abs(m.M23)
                + MathF.Abs(m.M31) + MathF.Abs(m.M32) + MathF.Abs(m.M33)) > 1e-8f;
    }

    private static void WriteFloat4(Span<float> dst, int offset, Vec4 v)
    {
        dst[offset + 0] = Sanitize(v.X);
        dst[offset + 1] = Sanitize(v.Y);
        dst[offset + 2] = Sanitize(v.Z);
        dst[offset + 3] = Sanitize(v.W);
    }

    private static void WriteHalf4(Span<Half> dst, int offset, Vec4 v)
    {
        dst[offset + 0] = (Half)Math.Clamp(Sanitize(v.X), (float)Half.MinValue, (float)Half.MaxValue);
        dst[offset + 1] = (Half)Math.Clamp(Sanitize(v.Y), (float)Half.MinValue, (float)Half.MaxValue);
        dst[offset + 2] = (Half)Math.Clamp(Sanitize(v.Z), (float)Half.MinValue, (float)Half.MaxValue);
        dst[offset + 3] = (Half)Math.Clamp(Sanitize(v.W), (float)Half.MinValue, (float)Half.MaxValue);
    }

    private static Vec3 SanitizeVec3(Vec3 v) => new(Sanitize(v.X), Sanitize(v.Y), Sanitize(v.Z));

    private static Vec4 SanitizeOcclusion(Vec4 v) => new(
        Math.Clamp(Sanitize(v.X), 0f, 1f),
        Math.Clamp(Sanitize(v.Y), 0f, 1f),
        Math.Clamp(Sanitize(v.Z), 0f, 1f),
        Math.Clamp(Sanitize(v.W), 0f, 1f));

    private static float Sanitize(float v) => float.IsFinite(v) ? v : 0f;
}

#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal readonly record struct Scene3DDualReflectionProbeWeights(
    int PrimaryIndex,
    int SecondaryIndex,
    float PrimaryWeight,
    float SecondaryWeight,
    float SkyWeight);

internal static class SceneReflectionProbes
{
    // TextureUsageMode describes the stored pixels. ReflectionProbe.hdr only controls the camera
    // used when baking, and a custom cubemap can have a different encoding entirely.
    internal static bool IsHdrCubemap(TextureFormat format, ShaderPreviewTexture cubemap) =>
        UrpRenderPipelineProvider.IsHdrTextureFormat(format) || cubemap.IsRgbmEncoded;

    public static Scene3DReflectionProbeGpuEntry ConvertReflectionProbeToGpuEntry(
        Scene3DReflectionProbeInfo probe,
        ShaderPreviewTexture cubemap,
        TextureFormat sourceFormat,
        out Scene3DReflectionProbeBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(cubemap);

        var worldPosUnity = new Vector3(-probe.WorldPositionRH.X, probe.WorldPositionRH.Y, probe.WorldPositionRH.Z);
        var boxOffsetUnity = new Vector3(-probe.BoxOffsetRH.X, probe.BoxOffsetRH.Y, probe.BoxOffsetRH.Z);
        var halfSize = Vector3.Abs(probe.BoxSize) * 0.5f;
        var boxCenterUnity = worldPosUnity + boxOffsetUnity;
        var boxMinUnity = boxCenterUnity - halfSize;
        var boxMaxUnity = boxCenterUnity + halfSize;

        var q = probe.WorldToProbeRotationUnity;
        if (q.LengthSquared() <= 1e-8f)
        {
            q = Quaternion.Identity;
        }
        bounds = new Scene3DReflectionProbeBounds(boxMinUnity, boxMaxUnity, worldPosUnity, probe.Importance, q, probe.BlendDistance);
        return new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: worldPosUnity,
            BoxMinUnity: boxMinUnity,
            BoxMaxUnity: boxMaxUnity,
            Intensity: probe.Intensity,
            BlendDistance: probe.BlendDistance,
            BoxProjection: probe.BoxProjection,
            Importance: probe.Importance,
            IsHdr: IsHdrCubemap(sourceFormat, cubemap),
            Cubemap: cubemap,
            SourceFormat: sourceFormat)
        {
            WorldToProbeRotationUnity = new Vector4(q.X, q.Y, q.Z, q.W),
            LightLayerMask = probe.LightLayerMask,
            ProbeWeight = probe.ProbeWeight,
            IsSphereInfluence = probe.IsSphereInfluence,
            SphereRadius = probe.SphereRadius,
            IsHdrpProbe = probe.IsHdrpProbe,
            SourceProbeInfo = probe
        };
    }

    public static int SelectReflectionProbeIndex(
        Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return -1;
        }

        int bestIndex = -1;
        int bestImportance = int.MinValue;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var point = worldCenterUnity;
            if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
            {
                point = Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
            }

            if (point.X < probe.BoxMinUnity.X || point.X > probe.BoxMaxUnity.X
                || point.Y < probe.BoxMinUnity.Y || point.Y > probe.BoxMaxUnity.Y
                || point.Z < probe.BoxMinUnity.Z || point.Z > probe.BoxMaxUnity.Z)
            {
                continue;
            }

            float distSq = Vector3.DistanceSquared(worldCenterUnity, boxCenter);
            if (probe.Importance > bestImportance || (probe.Importance == bestImportance && distSq < bestDistSq))
            {
                bestImportance = probe.Importance;
                bestDistSq = distSq;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    public static Scene3DDualReflectionProbeSelection SelectDualReflectionProbes(
        Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        var weights = SelectDualReflectionProbesWithSkyFallback(worldCenterUnity, probes, useProbeRotation);
        return new Scene3DDualReflectionProbeSelection(weights.PrimaryIndex, weights.SecondaryIndex,
            weights.PrimaryIndex < 0 ? 1f : weights.PrimaryWeight);
    }

    private readonly record struct ProbeRank(int Index, int Importance, float Shell, float Volume, float DistSq)
    {
        public static readonly ProbeRank Empty = new(-1, int.MinValue, -1f, float.PositiveInfinity, float.PositiveInfinity);

        public bool IsBetterThan(in ProbeRank other)
        {
            if (Importance != other.Importance) return Importance > other.Importance;
            if (MathF.Abs(Shell - other.Shell) > 1e-4f) return Shell > other.Shell;
            if (MathF.Abs(Volume - other.Volume) > 1e-3f) return Volume < other.Volume;
            return DistSq < other.DistSq;
        }
    }

    private static bool TryEvaluateDualProbeCandidate(
        int index,
        Scene3DReflectionProbeBounds probe,
        Vector3 worldCenterUnity,
        bool useProbeRotation,
        out ProbeRank rank)
    {
        var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
        var point = worldCenterUnity;
        if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
        {
            point = Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
        }

        float blendDist = float.IsFinite(probe.BlendDistance) && probe.BlendDistance > 1e-4f
            ? probe.BlendDistance
            : 0f;
        var pad = new Vector3(blendDist);
        var expMin = probe.BoxMinUnity - pad;
        var expMax = probe.BoxMaxUnity + pad;
        if (point.X < expMin.X || point.X > expMax.X
            || point.Y < expMin.Y || point.Y > expMax.Y
            || point.Z < expMin.Z || point.Z > expMax.Z)
        {
            rank = default;
            return false;
        }

        float shellWeight;
        if (blendDist <= 1e-4f)
        {
            shellWeight = 1f;
        }
        else
        {
            var dLow = point - expMin;
            var dHigh = expMax - point;
            float minEdge = MathF.Min(
                MathF.Min(dLow.X, dHigh.X),
                MathF.Min(MathF.Min(dLow.Y, dHigh.Y), MathF.Min(dLow.Z, dHigh.Z)));
            float t = Math.Clamp(minEdge / blendDist, 0f, 1f);
            shellWeight = t * t * (3f - 2f * t);
        }

        var size = probe.BoxMaxUnity - probe.BoxMinUnity;
        float vol = MathF.Abs(size.X * size.Y * size.Z);
        float distSq = Vector3.DistanceSquared(worldCenterUnity, boxCenter);
        rank = new ProbeRank(index, probe.Importance, shellWeight, vol, distSq);
        return true;
    }

    public static Scene3DDualReflectionProbeWeights SelectDualReflectionProbesWithSkyFallback(
        Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return new Scene3DDualReflectionProbeWeights(-1, -1, 0f, 0f, 1f);
        }

        var best0 = ProbeRank.Empty;
        var best1 = ProbeRank.Empty;

        for (int i = 0; i < probes.Count; i++)
        {
            if (!TryEvaluateDualProbeCandidate(i, probes[i], worldCenterUnity, useProbeRotation, out var candidate))
            {
                continue;
            }

            if (candidate.IsBetterThan(best0))
            {
                best1 = best0;
                best0 = candidate;
            }
            else if (candidate.IsBetterThan(best1))
            {
                best1 = candidate;
            }
        }

        if (best0.Index < 0)
        {
            return new Scene3DDualReflectionProbeWeights(-1, -1, 0f, 0f, 1f);
        }

        if (best1.Index < 0)
        {
            float w0 = Math.Clamp(best0.Shell, 0f, 1f);
            return new Scene3DDualReflectionProbeWeights(best0.Index, -1, w0, 0f, Math.Clamp(1f - w0, 0f, 1f));
        }

        ComputeDualProbeWeightsWithSky(best0, best1, out float p0, out float p1, out float sky);
        return new Scene3DDualReflectionProbeWeights(best0.Index, best1.Index, p0, p1, sky);
    }

    public static Scene3DDualReflectionProbeWeights SelectDualReflectionProbesWithSkyFallback(
        Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeInfo>? probes,
        uint renderingLayerMask = uint.MaxValue)
    {
        if (probes == null || probes.Count == 0)
        {
            return new Scene3DDualReflectionProbeWeights(-1, -1, 0f, 0f, 1f);
        }

        var best0 = ProbeRank.Empty;
        var best1 = ProbeRank.Empty;

        for (int i = 0; i < probes.Count; i++)
        {
            var info = probes[i];
            if (info == null || !info.IsEnabled || info.ProbeType != 0 || (info.LightLayerMask & renderingLayerMask) == 0u)
            {
                continue;
            }
            if (!TryEvaluateProbeInfoCandidate(i, info, worldCenterUnity, out var candidate))
            {
                continue;
            }
            if (candidate.IsBetterThan(best0))
            {
                best1 = best0;
                best0 = candidate;
            }
            else if (candidate.IsBetterThan(best1))
            {
                best1 = candidate;
            }
        }

        if (best0.Index < 0)
        {
            return new Scene3DDualReflectionProbeWeights(-1, -1, 0f, 0f, 1f);
        }

        if (best1.Index < 0)
        {
            float w0 = Math.Clamp(best0.Shell, 0f, 1f);
            return new Scene3DDualReflectionProbeWeights(best0.Index, -1, w0, 0f, Math.Clamp(1f - w0, 0f, 1f));
        }

        ComputeDualProbeWeightsWithSky(best0, best1, out float p0, out float p1, out float sky);
        return new Scene3DDualReflectionProbeWeights(best0.Index, best1.Index, p0, p1, sky);
    }

    internal static void GetHdrpInwardBlendDistances(
        bool isSphereInfluence,
        float sphereBlendDistance,
        bool isHdrpProbe,
        float blendDistance,
        Vector3 blendDistancePositive,
        Vector3 blendDistanceNegative,
        out Vector3 blendPos,
        out Vector3 blendNeg)
    {
        if (isSphereInfluence)
        {
            float sb = float.IsFinite(sphereBlendDistance) && sphereBlendDistance > 0f
                ? sphereBlendDistance
                : (float.IsFinite(blendDistance) ? MathF.Max(blendDistance, 0f) : 0f);
            float safeSb = MathF.Max(sb, 1e-4f);
            blendPos = new Vector3(safeSb, safeSb, safeSb);
            blendNeg = blendPos;
        }
        else if (isHdrpProbe)
        {
            bool hasAsym = (float.IsFinite(blendDistancePositive.X) && blendDistancePositive.X > 1e-5f)
                || (float.IsFinite(blendDistancePositive.Y) && blendDistancePositive.Y > 1e-5f)
                || (float.IsFinite(blendDistancePositive.Z) && blendDistancePositive.Z > 1e-5f)
                || (float.IsFinite(blendDistanceNegative.X) && blendDistanceNegative.X > 1e-5f)
                || (float.IsFinite(blendDistanceNegative.Y) && blendDistanceNegative.Y > 1e-5f)
                || (float.IsFinite(blendDistanceNegative.Z) && blendDistanceNegative.Z > 1e-5f);
            if (hasAsym)
            {
                blendPos = new Vector3(
                    float.IsFinite(blendDistancePositive.X) ? MathF.Max(blendDistancePositive.X, 1e-4f) : 1e-4f,
                    float.IsFinite(blendDistancePositive.Y) ? MathF.Max(blendDistancePositive.Y, 1e-4f) : 1e-4f,
                    float.IsFinite(blendDistancePositive.Z) ? MathF.Max(blendDistancePositive.Z, 1e-4f) : 1e-4f);
                blendNeg = new Vector3(
                    float.IsFinite(blendDistanceNegative.X) ? MathF.Max(blendDistanceNegative.X, 1e-4f) : 1e-4f,
                    float.IsFinite(blendDistanceNegative.Y) ? MathF.Max(blendDistanceNegative.Y, 1e-4f) : 1e-4f,
                    float.IsFinite(blendDistanceNegative.Z) ? MathF.Max(blendDistanceNegative.Z, 1e-4f) : 1e-4f);
            }
            else
            {
                float b = float.IsFinite(blendDistance) ? MathF.Max(blendDistance, 1e-4f) : 1e-4f;
                blendPos = new Vector3(b, b, b);
                blendNeg = blendPos;
            }
        }
        else
        {
            float b = float.IsFinite(blendDistance) ? MathF.Max(blendDistance, 1e-4f) : 1e-4f;
            blendPos = new Vector3(b, b, b);
            blendNeg = blendPos;
        }
    }

    internal static float EvaluateHdrpProbeInfluenceWeight(
        Vector3 worldPointUnity,
        Vector3 boxCenterUnity,
        Vector3 halfExtents,
        Quaternion worldToProbeRotationUnity,
        bool isSphereInfluence,
        float sphereRadius,
        bool isHdrpProbe,
        float blendDistance,
        Vector3 blendDistancePositive,
        Vector3 blendDistanceNegative,
        float sphereBlendDistance,
        float probeWeight,
        out bool inside)
    {
        var delta = worldPointUnity - boxCenterUnity;
        var q = worldToProbeRotationUnity.LengthSquared() > 1e-8f
            ? Quaternion.Normalize(worldToProbeRotationUnity)
            : Quaternion.Identity;
        float w;
        if (isSphereInfluence)
        {
            float r = float.IsFinite(sphereRadius) ? MathF.Max(sphereRadius, 0f) : 0f;
            float dist = delta.Length();
            if (r <= 1e-4f || dist >= r)
            {
                inside = false;
                return 0f;
            }
            GetHdrpInwardBlendDistances(true, sphereBlendDistance, isHdrpProbe, blendDistance,
                blendDistancePositive, blendDistanceNegative, out var bp, out _);
            w = Math.Clamp((r - dist) / bp.X, 0f, 1f);
        }
        else
        {
            var local = Vector3.Transform(delta, q);
            if (halfExtents.X <= 1e-4f || halfExtents.Y <= 1e-4f || halfExtents.Z <= 1e-4f
                || MathF.Abs(local.X) >= halfExtents.X
                || MathF.Abs(local.Y) >= halfExtents.Y
                || MathF.Abs(local.Z) >= halfExtents.Z)
            {
                inside = false;
                return 0f;
            }
            GetHdrpInwardBlendDistances(false, sphereBlendDistance, isHdrpProbe, blendDistance,
                blendDistancePositive, blendDistanceNegative, out var bp, out var bn);
            float dpx = (halfExtents.X - local.X) / bp.X;
            float dpy = (halfExtents.Y - local.Y) / bp.Y;
            float dpz = (halfExtents.Z - local.Z) / bp.Z;
            float dnx = (halfExtents.X + local.X) / bn.X;
            float dny = (halfExtents.Y + local.Y) / bn.Y;
            float dnz = (halfExtents.Z + local.Z) / bn.Z;
            w = Math.Clamp(MathF.Min(MathF.Min(dpx, MathF.Min(dpy, dpz)), MathF.Min(dnx, MathF.Min(dny, dnz))), 0f, 1f);
        }

        inside = true;
        float clampedWeight = float.IsFinite(probeWeight) ? Math.Clamp(probeWeight, 0f, 1f) : 1f;
        return w * w * (3f - 2f * w) * clampedWeight;
    }

    private static bool TryEvaluateProbeInfoCandidate(
        int index,
        Scene3DReflectionProbeInfo info,
        Vector3 worldCenterUnity,
        out ProbeRank rank)
    {
        var centerRh = info.WorldPositionRH + info.BoxOffsetRH;
        var boxCenterUnity = new Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
        var halfExt = Vector3.Abs(info.BoxSize) * 0.5f;
        float weight;
        float vol;
        if (info.IsHdrpProbe)
        {
            weight = EvaluateHdrpProbeInfluenceWeight(
                worldCenterUnity, boxCenterUnity, halfExt, info.WorldToProbeRotationUnity,
                info.IsSphereInfluence, info.SphereRadius, info.IsHdrpProbe,
                info.BlendDistance, info.BlendDistancePositive, info.BlendDistanceNegative,
                info.SphereBlendDistance, info.ProbeWeight, out bool inside);
            if (!inside || weight <= 1e-4f)
            {
                rank = default;
                return false;
            }
            vol = info.IsSphereInfluence
                ? (4f / 3f) * MathF.PI * info.SphereRadius * info.SphereRadius * info.SphereRadius
                : 8f * halfExt.X * halfExt.Y * halfExt.Z;
        }
        else
        {
            var boxMin = boxCenterUnity - halfExt;
            var boxMax = boxCenterUnity + halfExt;
            var bounds = new Scene3DReflectionProbeBounds(
                boxMin, boxMax, new Vector3(-info.WorldPositionRH.X, info.WorldPositionRH.Y, info.WorldPositionRH.Z),
                info.Importance, info.WorldToProbeRotationUnity, info.BlendDistance);
            return TryEvaluateDualProbeCandidate(index, bounds, worldCenterUnity, useProbeRotation: true, out rank);
        }

        float distSq = Vector3.DistanceSquared(worldCenterUnity, boxCenterUnity);
        rank = new ProbeRank(index, info.Importance, weight, vol, distSq);
        return true;
    }

    private static void ComputeDualProbeWeightsWithSky(
        in ProbeRank best0,
        in ProbeRank best1,
        out float primaryWeight,
        out float secondaryWeight,
        out float skyWeight)
    {
        float w0 = Math.Clamp(best0.Shell, 0f, 1f);
        float w1 = Math.Clamp(best1.Shell, 0f, 1f);
        if (best0.Importance > best1.Importance)
        {
            primaryWeight = w0;
            secondaryWeight = MathF.Min(w1, MathF.Max(0f, 1f - primaryWeight));
        }
        else
        {
            float s0 = MathF.Max(w0, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best0.DistSq)) + 0.05f);
            float s1 = MathF.Max(w1, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best1.DistSq)) + 0.05f);
            float ratio = Math.Clamp(s0 / MathF.Max(s0 + s1, 1e-5f), 0f, 1f);
            float coverage = MathF.Min(1f, w0 + w1);
            primaryWeight = coverage * ratio;
            secondaryWeight = coverage - primaryWeight;
        }
        skyWeight = Math.Clamp(1f - primaryWeight - secondaryWeight, 0f, 1f);
    }

}

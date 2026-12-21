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

internal static class SceneReflectionProbes
{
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
            IsHdr: probe.IsHdr,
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
        if (probes == null || probes.Count == 0)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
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
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        if (best1.Index < 0)
        {
            return new Scene3DDualReflectionProbeSelection(best0.Index, -1, 1f);
        }

        float blendWeight = ComputeDualProbeBlendWeight(best0, best1);
        return new Scene3DDualReflectionProbeSelection(best0.Index, best1.Index, blendWeight);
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
            shellWeight = Math.Clamp(minEdge / blendDist, 0f, 1f);
        }

        var size = probe.BoxMaxUnity - probe.BoxMinUnity;
        float vol = MathF.Abs(size.X * size.Y * size.Z);
        float distSq = Vector3.DistanceSquared(worldCenterUnity, boxCenter);
        rank = new ProbeRank(index, probe.Importance, shellWeight, vol, distSq);
        return true;
    }

    private static float ComputeDualProbeBlendWeight(in ProbeRank best0, in ProbeRank best1)
    {
        if (best0.Importance > best1.Importance)
        {
            return Math.Clamp(best0.Shell, 0f, 1f);
        }

        float s0 = MathF.Max(best0.Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best0.DistSq)) + 0.05f);
        float s1 = MathF.Max(best1.Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best1.DistSq)) + 0.05f);
        return Math.Clamp(s0 / MathF.Max(s0 + s1, 1e-5f), 0f, 1f);
    }
}

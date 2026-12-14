#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AssetStudio.Live2D
{
    public sealed record CubismMotionCurve(
        string Target,
        string Id,
        double[] Segments,
        int SegmentCount,
        int PointCount,
        double? FadeInTime = null,
        double? FadeOutTime = null);

    public sealed record CubismMotionUserData(double Time, string Value);

    /// <summary>
    /// Converts Unity AnimationClip Cubism curves into standard Cubism Version 3 .motion3.json files.
    /// Supports Linear (0), Bezier (1), Stepped (2), and InverseStepped (3) segment encodings,
    /// plus accurate Meta curve/segment/point/user-data statistics.
    /// </summary>
    public static class CubismMotion3Converter
    {
        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            WriteIndented = true
        };

        public static bool TryConvertAnimationClip(
            AnimationClip clip,
            IReadOnlyDictionary<uint, string>? pathHashLookup,
            out string motion3Json,
            out string? error)
        {
            motion3Json = string.Empty;
            error = null;

            if (clip == null)
            {
                error = "AnimationClip is null.";
                return false;
            }

            float fps = clip.m_SampleRate > 0f ? clip.m_SampleRate : 30f;
            bool loop = clip.m_MuscleClip?.m_LoopTime == true || clip.m_WrapMode == 2;
            var curves = new List<CubismMotionCurve>();
            double maxDuration = 0.0;

            if (clip.m_FloatCurves != null)
            {
                foreach (var fc in clip.m_FloatCurves)
                {
                    if (fc?.curve?.m_Curve == null || fc.curve.m_Curve.Length == 0)
                    {
                        continue;
                    }

                    if (!TryResolveCubismTarget(fc.path, fc.attribute, out string target, out string id))
                    {
                        continue;
                    }

                    var keys = fc.curve.m_Curve
                        .OrderBy(k => k.time)
                        .Select(k => new MotionKey(k.time, k.value, k.inSlope, k.outSlope))
                        .ToArray();
                    if (keys.Length == 0) continue;

                    double lastTime = keys[^1].Time;
                    if (lastTime > maxDuration) maxDuration = lastTime;

                    var built = BuildSegments(keys);
                    curves.Add(new CubismMotionCurve(target, id, built.Segments, built.SegmentCount, built.PointCount));
                }
            }

            // Also inspect stream/dense muscle clip curves when pathHashLookup maps CRC hashes to Parameters/<id> or Parts/<id>
            if (curves.Count == 0 && pathHashLookup != null && clip.m_ClipBindingConstant?.genericBindings != null && clip.m_MuscleClip?.m_Clip != null)
            {
                double stopTime = clip.m_MuscleClip.m_StopTime;
                if (stopTime > maxDuration) maxDuration = stopTime;
                ExtractGenericMuscleCurves(clip, pathHashLookup, curves, ref maxDuration);
            }

            if (curves.Count == 0)
            {
                error = $"AnimationClip '{clip.m_Name}' contains no recognizable Cubism parameter/part curves.";
                return false;
            }

            var userData = new List<CubismMotionUserData>();
            if (clip.m_Events != null)
            {
                foreach (var ev in clip.m_Events.OrderBy(e => e.time))
                {
                    if (ev == null) continue;
                    string payload = !string.IsNullOrEmpty(ev.data) ? ev.data : (ev.functionName ?? string.Empty);
                    if (string.IsNullOrEmpty(payload)) continue;
                    userData.Add(new CubismMotionUserData(ev.time, payload));
                    if (ev.time > maxDuration) maxDuration = ev.time;
                }
            }

            motion3Json = SerializeMotion3Json(maxDuration, fps, loop, curves, userData);
            return true;
        }

        public static string SerializeMotion3Json(
            double duration,
            double fps,
            bool loop,
            IReadOnlyList<CubismMotionCurve> curves,
            IReadOnlyList<CubismMotionUserData>? userData = null)
        {
            userData ??= Array.Empty<CubismMotionUserData>();
            int totalSegmentCount = 0;
            int totalPointCount = 0;

            var curvesArray = new JsonArray();
            foreach (var c in curves)
            {
                totalSegmentCount += c.SegmentCount;
                totalPointCount += c.PointCount;

                var segArray = new JsonArray();
                foreach (var v in c.Segments)
                {
                    segArray.Add(Math.Round(v, 6));
                }

                var curveObj = new JsonObject
                {
                    ["Target"] = c.Target,
                    ["Id"] = c.Id
                };
                if (c.FadeInTime.HasValue) curveObj["FadeInTime"] = Math.Round(c.FadeInTime.Value, 4);
                if (c.FadeOutTime.HasValue) curveObj["FadeOutTime"] = Math.Round(c.FadeOutTime.Value, 4);
                curveObj["Segments"] = segArray;
                curvesArray.Add(curveObj);
            }

            int totalUserDataSize = 0;
            var userDataArray = new JsonArray();
            foreach (var u in userData)
            {
                totalUserDataSize += Encoding.UTF8.GetByteCount(u.Value);
                userDataArray.Add(new JsonObject
                {
                    ["Time"] = Math.Round(u.Time, 6),
                    ["Value"] = u.Value
                });
            }

            var metaObj = new JsonObject
            {
                ["Duration"] = Math.Round(Math.Max(0.0, duration), 6),
                ["Fps"] = Math.Round(fps > 0 ? fps : 30.0, 2),
                ["Loop"] = loop,
                ["AreBeziersRestricted"] = true,
                ["CurveCount"] = curves.Count,
                ["TotalSegmentCount"] = totalSegmentCount,
                ["TotalPointCount"] = totalPointCount,
                ["UserDataCount"] = userData.Count,
                ["TotalUserDataSize"] = totalUserDataSize
            };

            var root = new JsonObject
            {
                ["Version"] = 3,
                ["Meta"] = metaObj,
                ["Curves"] = curvesArray
            };

            if (userData.Count > 0)
            {
                root["UserData"] = userDataArray;
            }

            return root.ToJsonString(WriteOptions);
        }

        public static bool TryResolveCubismTarget(string? path, string? attribute, out string target, out string id)
        {
            target = string.Empty;
            id = string.Empty;
            if (string.IsNullOrWhiteSpace(path))
            {
                if (string.Equals(attribute, "Opacity", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(attribute, "EyeBlink", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(attribute, "LipSync", StringComparison.OrdinalIgnoreCase))
                {
                    target = "Model";
                    id = attribute!;
                    return true;
                }
                return false;
            }

            var normalized = path.Replace('\\', '/').Trim('/');
            int paramIdx = normalized.IndexOf("Parameters/", StringComparison.OrdinalIgnoreCase);
            if (paramIdx >= 0)
            {
                string paramId = normalized.Substring(paramIdx + "Parameters/".Length);
                int slash = paramId.IndexOf('/');
                if (slash >= 0) paramId = paramId.Substring(0, slash);
                if (!string.IsNullOrWhiteSpace(paramId))
                {
                    target = "Parameter";
                    id = paramId;
                    return true;
                }
            }

            int partIdx = normalized.IndexOf("Parts/", StringComparison.OrdinalIgnoreCase);
            if (partIdx >= 0)
            {
                string partId = normalized.Substring(partIdx + "Parts/".Length);
                int slash = partId.IndexOf('/');
                if (slash >= 0) partId = partId.Substring(0, slash);
                if (!string.IsNullOrWhiteSpace(partId))
                {
                    target = "PartOpacity";
                    id = partId;
                    return true;
                }
            }

            return false;
        }

        private readonly record struct MotionKey(float Time, float Value, float InSlope, float OutSlope);

        private readonly struct PrevStreamedKey
        {
            public readonly float Time;
            public readonly float C0;
            public readonly float C1;
            public readonly float OutSlope;
            public readonly float Value;
            public readonly bool HasValue;

            public PrevStreamedKey(float time, float c0, float c1, float outSlope, float value)
            {
                Time = time;
                C0 = c0;
                C1 = c1;
                OutSlope = outSlope;
                Value = value;
                HasValue = true;
            }
        }

        private static (double[] Segments, int SegmentCount, int PointCount) BuildSegments(MotionKey[] keys)
        {
            var segs = new List<double>(keys.Length * 4);
            segs.Add(keys[0].Time);
            segs.Add(keys[0].Value);

            int segmentCount = 0;
            int pointCount = 1; // initial point

            for (int i = 0; i < keys.Length - 1; i++)
            {
                var k0 = keys[i];
                var k1 = keys[i + 1];
                double dt = k1.Time - k0.Time;
                if (dt <= 1e-7)
                {
                    continue;
                }

                if (float.IsInfinity(k0.OutSlope))
                {
                    // Stepped (2)
                    segs.Add(2.0);
                    segs.Add(k1.Time);
                    segs.Add(k1.Value);
                    segmentCount++;
                    pointCount += 1;
                }
                else if (float.IsInfinity(k1.InSlope))
                {
                    // InverseStepped (3)
                    segs.Add(3.0);
                    segs.Add(k1.Time);
                    segs.Add(k1.Value);
                    segmentCount++;
                    pointCount += 1;
                }
                else
                {
                    double linearSlope = (k1.Value - k0.Value) / dt;
                    bool isLinear = Math.Abs(k0.OutSlope - linearSlope) < 1e-3 && Math.Abs(k1.InSlope - linearSlope) < 1e-3;
                    if (isLinear)
                    {
                        // Linear (0)
                        segs.Add(0.0);
                        segs.Add(k1.Time);
                        segs.Add(k1.Value);
                        segmentCount++;
                        pointCount += 1;
                    }
                    else
                    {
                        // Cubic Bezier (1): 2 control points + endpoint
                        double p1t = k0.Time + dt / 3.0;
                        double p1v = k0.Value + (k0.OutSlope * dt) / 3.0;
                        double p2t = k1.Time - dt / 3.0;
                        double p2v = k1.Value - (k1.InSlope * dt) / 3.0;
                        segs.Add(1.0);
                        segs.Add(p1t);
                        segs.Add(p1v);
                        segs.Add(p2t);
                        segs.Add(p2v);
                        segs.Add(k1.Time);
                        segs.Add(k1.Value);
                        segmentCount++;
                        pointCount += 3;
                    }
                }
            }

            return (segs.ToArray(), segmentCount, pointCount);
        }

        private static void ExtractGenericMuscleCurves(
            AnimationClip clip,
            IReadOnlyDictionary<uint, string> pathHashLookup,
            List<CubismMotionCurve> curves,
            ref double maxDuration)
        {
            var bindingConstant = clip.m_ClipBindingConstant;
            var muscleClip = clip.m_MuscleClip?.m_Clip;
            if (bindingConstant == null || muscleClip == null)
            {
                return;
            }

            var streamedClip = muscleClip.m_StreamedClip;
            var constantClip = muscleClip.m_ConstantClip;
            var denseClip = muscleClip.m_DenseClip;
            if (streamedClip?.data == null && constantClip?.data == null && denseClip?.m_SampleArray == null)
            {
                return;
            }

            int streamCount = (int)(streamedClip?.curveCount ?? 0);
            int denseCount = (int)(denseClip?.m_CurveCount ?? 0);
            int constOffset = streamCount + denseCount;

            var genericBindings = bindingConstant.genericBindings;
            if (genericBindings == null || genericBindings.Length == 0)
            {
                return;
            }

            // Pre-filter Cubism MonoBehaviour bindings before scanning StreamedClip so non-Cubism curves
            // (often thousands of Transform/BlendShape curves) are skipped with zero allocations.
            var resolvedBindings = new List<(int BindingIndex, string Target, string Id, int StreamSlot)>();
            int maxNeededStreamCurve = -1;
            int neededStreamCount = 0;

            for (int bIdx = 0; bIdx < genericBindings.Length; bIdx++)
            {
                var binding = genericBindings[bIdx];
                if (binding.typeID != ClassIDType.MonoBehaviour)
                {
                    continue;
                }

                if (!pathHashLookup.TryGetValue(binding.path, out string? path)
                    || !TryResolveCubismTarget(path, "Value", out string target, out string id))
                {
                    continue;
                }

                int streamSlot = -1;
                if (bIdx < streamCount && streamedClip?.data != null && streamedClip.data.Length > 0)
                {
                    streamSlot = neededStreamCount++;
                    if (bIdx > maxNeededStreamCurve)
                    {
                        maxNeededStreamCurve = bIdx;
                    }
                }

                resolvedBindings.Add((bIdx, target, id, streamSlot));
            }

            if (resolvedBindings.Count == 0)
            {
                return;
            }

            List<MotionKey>[]? streamedBySlot = null;
            if (neededStreamCount > 0 && streamedClip != null && streamedClip.TryValidateFrameLayout(out int frameCount))
            {
                int[]? curveToSlotArray = null;
                Dictionary<int, int>? curveToSlotDict = null;
                if (maxNeededStreamCurve < 131_072)
                {
                    curveToSlotArray = new int[maxNeededStreamCurve + 1];
                    Array.Fill(curveToSlotArray, -1);
                    for (int i = 0; i < resolvedBindings.Count; i++)
                    {
                        var rb = resolvedBindings[i];
                        if (rb.StreamSlot >= 0)
                        {
                            curveToSlotArray[rb.BindingIndex] = rb.StreamSlot;
                        }
                    }
                }
                else
                {
                    curveToSlotDict = new Dictionary<int, int>(neededStreamCount);
                    for (int i = 0; i < resolvedBindings.Count; i++)
                    {
                        var rb = resolvedBindings[i];
                        if (rb.StreamSlot >= 0)
                        {
                            curveToSlotDict[rb.BindingIndex] = rb.StreamSlot;
                        }
                    }
                }

                streamedBySlot = new List<MotionKey>[neededStreamCount];
                bool computeInSlopes = frameCount > 3;
                PrevStreamedKey[]? lastKeys = computeInSlopes ? new PrevStreamedKey[neededStreamCount] : null;
                PrevStreamedKey[]? pendingKeys = computeInSlopes ? new PrevStreamedKey[neededStreamCount] : null;
                int[]? pendingStamp = null;
                List<int>? pendingSlots = null;
                if (computeInSlopes)
                {
                    pendingStamp = new int[neededStreamCount];
                    Array.Fill(pendingStamp, -1);
                    pendingSlots = new List<int>(neededStreamCount);
                }

                var raw = streamedClip.data;
                int pos = 0;
                for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
                {
                    streamedClip.TryReadNextFrame(ref pos, out var header);
                    float frameTime = header.Time;
                    bool isFiniteTime = !float.IsInfinity(frameTime) && !float.IsNaN(frameTime);
                    bool isSlopeFrame = computeInSlopes && frameIndex >= 2 && frameIndex < frameCount - 1;
                    bool updatesPrev = computeInSlopes && frameIndex < frameCount - 1;

                    // Skip final sentinel frame (+Infinity) or any non-finite frame that cannot seed prev keys
                    if (!isFiniteTime && !updatesPrev)
                    {
                        continue;
                    }

                    pendingSlots?.Clear();
                    int keyPos = header.KeyOffset;
                    int numKeys = header.KeyCount;
                    for (int k = 0; k < numKeys; k++, keyPos += 5)
                    {
                        int curveIdx = unchecked((int)raw[keyPos]);
                        int slot;
                        if (curveToSlotArray != null)
                        {
                            if ((uint)curveIdx >= (uint)curveToSlotArray.Length)
                            {
                                continue;
                            }
                            slot = curveToSlotArray[curveIdx];
                            if (slot < 0)
                            {
                                continue;
                            }
                        }
                        else if (!curveToSlotDict!.TryGetValue(curveIdx, out slot))
                        {
                            continue;
                        }

                        float c2 = BitConverter.UInt32BitsToSingle(raw[keyPos + 3]);
                        float c3 = BitConverter.UInt32BitsToSingle(raw[keyPos + 4]);
                        float inSlope = 0f;
                        if (isSlopeFrame && lastKeys![slot].HasValue)
                        {
                            ref readonly var prev = ref lastKeys[slot];
                            inSlope = StreamedClip.CalculateNextInSlope(prev.C0, prev.C1, prev.OutSlope, prev.Value, frameTime - prev.Time, c3);
                        }

                        if (isFiniteTime)
                        {
                            var list = streamedBySlot[slot];
                            if (list == null)
                            {
                                list = new List<MotionKey>();
                                streamedBySlot[slot] = list;
                            }
                            list.Add(new MotionKey(frameTime, c3, inSlope, c2));
                        }

                        // Record ONLY the first occurrence of this curve index in this frame (matching ReadData's reverse pass)
                        if (updatesPrev && pendingStamp![slot] != frameIndex)
                        {
                            float c0 = BitConverter.UInt32BitsToSingle(raw[keyPos + 1]);
                            float c1 = BitConverter.UInt32BitsToSingle(raw[keyPos + 2]);
                            pendingStamp[slot] = frameIndex;
                            pendingKeys![slot] = new PrevStreamedKey(frameTime, c0, c1, c2, c3);
                            pendingSlots!.Add(slot);
                        }
                    }

                    if (pendingSlots != null && pendingSlots.Count > 0)
                    {
                        for (int p = 0; p < pendingSlots.Count; p++)
                        {
                            int s = pendingSlots[p];
                            lastKeys![s] = pendingKeys![s];
                        }
                    }
                }
            }

            for (int rIdx = 0; rIdx < resolvedBindings.Count; rIdx++)
            {
                var (bIdx, target, id, streamSlot) = resolvedBindings[rIdx];

                if (streamSlot >= 0 && streamedBySlot != null && streamedBySlot[streamSlot] is { Count: > 0 } streamKeys)
                {
                    var ordered = streamKeys.OrderBy(k => k.Time).ToArray();
                    if (ordered[^1].Time > maxDuration) maxDuration = ordered[^1].Time;
                    var built = BuildSegments(ordered);
                    curves.Add(new CubismMotionCurve(target, id, built.Segments, built.SegmentCount, built.PointCount));
                }
                else if (bIdx >= streamCount && bIdx < streamCount + denseCount && denseClip != null && denseClip.m_FrameCount > 0)
                {
                    int localIdx = bIdx - streamCount;
                    var keys = new MotionKey[denseClip.m_FrameCount];
                    float invRate = denseClip.m_SampleRate > 0f ? 1f / denseClip.m_SampleRate : 1f / 30f;
                    for (int f = 0; f < denseClip.m_FrameCount; f++)
                    {
                        float t = denseClip.m_BeginTime + f * invRate;
                        int sampleIndex = f * denseCount + localIdx;
                        float val = sampleIndex < denseClip.m_SampleArray.Length ? denseClip.m_SampleArray[sampleIndex] : 0f;
                        keys[f] = new MotionKey(t, val, 0f, 0f);
                        if (t > maxDuration) maxDuration = t;
                    }
                    // Assign linear slopes between dense samples so consecutive linear runs encode cleanly
                    for (int f = 0; f < keys.Length - 1; f++)
                    {
                        float dt = keys[f + 1].Time - keys[f].Time;
                        float slope = dt > 1e-6f ? (keys[f + 1].Value - keys[f].Value) / dt : 0f;
                        keys[f] = keys[f] with { OutSlope = slope };
                        keys[f + 1] = keys[f + 1] with { InSlope = slope };
                    }
                    var built = BuildSegments(keys);
                    curves.Add(new CubismMotionCurve(target, id, built.Segments, built.SegmentCount, built.PointCount));
                }
                else if (bIdx >= constOffset && constantClip?.data != null)
                {
                    int localIdx = bIdx - constOffset;
                    if (localIdx >= 0 && localIdx < constantClip.data.Length)
                    {
                        float val = constantClip.data[localIdx];
                        double endT = Math.Max(0.0, clip.m_MuscleClip?.m_StopTime ?? 0.0);
                        var segs = endT > 0.0 ? new[] { 0.0, val, 0.0, endT, val } : new[] { 0.0, val };
                        curves.Add(new CubismMotionCurve(target, id, segs, endT > 0.0 ? 1 : 0, endT > 0.0 ? 2 : 1));
                    }
                }
            }
        }
    }
}

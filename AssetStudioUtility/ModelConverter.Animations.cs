using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    public partial class ModelConverter
    {
        private void ConvertAnimations()
        {
            foreach (var animationClip in animationClipHashSet)
            {
                var iAnim = new ImportedKeyframedAnimation();
                var name = animationClip.m_Name;
                if (AnimationList.Exists(x => x.Name == name))
                {
                    for (int i = 1; ; i++)
                    {
                        var fixName = name + $"_{i}";
                        if (!AnimationList.Exists(x => x.Name == fixName))
                        {
                            name = fixName;
                            break;
                        }
                    }
                }
                iAnim.Name = name;
                iAnim.SampleRate = animationClip.m_SampleRate;
                iAnim.TrackList = new List<ImportedAnimationKeyframedTrack>();
                AnimationList.Add(iAnim);
                if (animationClip.m_Legacy)
                {
                    foreach (var m_CompressedRotationCurve in animationClip.m_CompressedRotationCurves ?? Array.Empty<CompressedAnimationCurve>())
                    {
                        var track = iAnim.FindTrack(FixBonePath(animationClip, m_CompressedRotationCurve.m_Path));

                        var numKeys = m_CompressedRotationCurve.m_Times.m_NumItems;
                        var data = m_CompressedRotationCurve.m_Times.UnpackInts();
                        var times = new float[numKeys];
                        int t = 0;
                        for (int i = 0; i < numKeys; i++)
                        {
                            t += data[i];
                            times[i] = t * 0.01f;
                        }
                        var quats = m_CompressedRotationCurve.m_Values.UnpackQuats();

                        for (int i = 0; i < numKeys; i++)
                        {
                            var quat = quats[i];
                            var value = QuaternionToEuler(new Quaternion(quat.X, -quat.Y, -quat.Z, quat.W));
                            track.Rotations.Add(new ImportedKeyframe<Vector3>(times[i], value));
                        }
                    }
                    foreach (var m_RotationCurve in animationClip.m_RotationCurves ?? Array.Empty<QuaternionCurve>())
                    {
                        var track = iAnim.FindTrack(FixBonePath(animationClip, m_RotationCurve.path));
                        foreach (var m_Curve in m_RotationCurve.curve.m_Curve)
                        {
                            bool isStepped = float.IsInfinity(m_Curve.outSlope.X) || float.IsInfinity(m_Curve.outSlope.Y) || float.IsInfinity(m_Curve.outSlope.Z) || float.IsInfinity(m_Curve.outSlope.W);
                            var value = QuaternionToEuler(new Quaternion(m_Curve.value.X, -m_Curve.value.Y, -m_Curve.value.Z, m_Curve.value.W));
                            track.Rotations.Add(new ImportedKeyframe<Vector3>(m_Curve.time, value, isStepped));
                        }
                    }
                    foreach (var m_PositionCurve in animationClip.m_PositionCurves ?? Array.Empty<Vector3Curve>())
                    {
                        var track = iAnim.FindTrack(FixBonePath(animationClip, m_PositionCurve.path));
                        foreach (var m_Curve in m_PositionCurve.curve.m_Curve)
                        {
                            bool isStepped = float.IsInfinity(m_Curve.outSlope.X) || float.IsInfinity(m_Curve.outSlope.Y) || float.IsInfinity(m_Curve.outSlope.Z);
                            track.Translations.Add(new ImportedKeyframe<Vector3>(m_Curve.time, new Vector3(-m_Curve.value.X, m_Curve.value.Y, m_Curve.value.Z), isStepped));
                        }
                    }
                    foreach (var m_ScaleCurve in animationClip.m_ScaleCurves ?? Array.Empty<Vector3Curve>())
                    {
                        var track = iAnim.FindTrack(FixBonePath(animationClip, m_ScaleCurve.path));
                        foreach (var m_Curve in m_ScaleCurve.curve.m_Curve)
                        {
                            bool isStepped = float.IsInfinity(m_Curve.outSlope.X) || float.IsInfinity(m_Curve.outSlope.Y) || float.IsInfinity(m_Curve.outSlope.Z);
                            track.Scalings.Add(new ImportedKeyframe<Vector3>(m_Curve.time, new Vector3(m_Curve.value.X, m_Curve.value.Y, m_Curve.value.Z), isStepped));
                        }
                    }
                    if (animationClip.m_EulerCurves != null)
                    {
                        foreach (var m_EulerCurve in animationClip.m_EulerCurves)
                        {
                            var track = iAnim.FindTrack(FixBonePath(animationClip, m_EulerCurve.path));
                            int rotOrder = m_EulerCurve.curve.m_RotationOrder;
                            foreach (var m_Curve in m_EulerCurve.curve.m_Curve)
                            {
                                bool isStepped = float.IsInfinity(m_Curve.outSlope.X) || float.IsInfinity(m_Curve.outSlope.Y) || float.IsInfinity(m_Curve.outSlope.Z);
                                var qU = HumanoidMuscleDecoder.UnityEulerDegreesToQuaternion(m_Curve.value.X, m_Curve.value.Y, m_Curve.value.Z, rotOrder);
                                var qF = new Quaternion(qU.X, -qU.Y, -qU.Z, qU.W);
                                track.Rotations.Add(new ImportedKeyframe<Vector3>(m_Curve.time, QuaternionToEuler(qF), isStepped));
                            }
                        }
                    }
                    foreach (var m_FloatCurve in animationClip.m_FloatCurves ?? Array.Empty<FloatCurve>())
                    {
                        if (m_FloatCurve.classID == ClassIDType.SkinnedMeshRenderer) //BlendShape
                        {
                            var channelName = NormalizeBlendShapeChannelName(m_FloatCurve.attribute);
                            var path = ResolveBlendShapeTrackPath(animationClip, m_FloatCurve.path, channelName);
                            var track = iAnim.FindTrack(path);
                            var blendShape = track.FindOrCreateBlendShape(channelName);
                            foreach (var m_Curve in m_FloatCurve.curve.m_Curve)
                            {
                                blendShape.Keyframes.Add(new ImportedKeyframe<float>(m_Curve.time, m_Curve.value, float.IsInfinity(m_Curve.outSlope)));
                            }
                        }
                        else if (m_FloatCurve.classID == ClassIDType.GameObject
                            && string.Equals(m_FloatCurve.attribute, "m_IsActive", StringComparison.Ordinal))
                        {
                            var path = FixBonePath(animationClip, m_FloatCurve.path);
                            var track = iAnim.FindTrack(path);
                            foreach (var m_Curve in m_FloatCurve.curve.m_Curve)
                            {
                                track.Visibilities.Add(new ImportedKeyframe<float>(m_Curve.time, m_Curve.value >= 0.5f ? 1.0f : 0.0f, isStepped: true));
                            }
                        }
                    }
                }
                else if (animationClip.m_MuscleClip?.m_Clip != null)
                {
                    var m_Clip = animationClip.m_MuscleClip.m_Clip;
                    var m_ClipBindingConstant = animationClip.m_ClipBindingConstant ?? m_Clip.ConvertValueArrayToGenericBinding();
                    float clipSampleRate = animationClip.m_SampleRate > 0f && float.IsFinite(animationClip.m_SampleRate)
                        ? animationClip.m_SampleRate
                        : 30f;

                    // 1. StreamedClip: decode directly from StreamedClip.data with curve pre-filtering
                    //    (zero ReadData()/StreamedCurveKey/float[4] intermediate allocations), skipping sentinels
                    //    0 and Count-1, preserving stepped segments, and subdividing curved Hermite spans.
                    uint streamCount = m_Clip.m_StreamedClip?.curveCount ?? 0;
                    if (m_Clip.m_StreamedClip != null
                        && streamCount > 0
                        && m_Clip.m_StreamedClip.data != null
                        && m_Clip.m_StreamedClip.data.Length > 0
                        && m_ClipBindingConstant.genericBindings != null)
                    {
                        int streamLimit = (int)Math.Min(streamCount, int.MaxValue);
                        var curveFilter = BuildNeededStreamedCurveFilter(m_ClipBindingConstant.genericBindings, streamLimit);
                        if (curveFilter != null)
                        {
                            var streamedEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(m_Clip.m_StreamedClip, curveFilter);
                            if (streamedEval.HasAnyKeys)
                            {
                                ReadStreamedClipCurves(iAnim, animationClip, m_ClipBindingConstant, streamedEval, streamLimit, clipSampleRate);
                            }
                        }
                    }

                    // DenseClip (with sample-rate > 0 guard)
                    var m_DenseClip = m_Clip.m_DenseClip;
                    if (m_DenseClip != null && m_DenseClip.m_FrameCount > 0 && m_DenseClip.m_CurveCount > 0 && m_DenseClip.m_SampleArray != null)
                    {
                        float denseSampleRate = m_DenseClip.m_SampleRate > 0f && float.IsFinite(m_DenseClip.m_SampleRate)
                            ? m_DenseClip.m_SampleRate
                            : clipSampleRate;
                        float beginTime = float.IsFinite(m_DenseClip.m_BeginTime) ? m_DenseClip.m_BeginTime : 0f;
                        var denseBindings = ResolveClipCurveBindings(iAnim, animationClip, m_ClipBindingConstant, streamCount, (int)m_DenseClip.m_CurveCount);
                        if (denseBindings.Length > 0)
                        {
                            var samples = m_DenseClip.m_SampleArray;
                            long curveStride = m_DenseClip.m_CurveCount;
                            for (int frameIndex = 0; frameIndex < m_DenseClip.m_FrameCount; frameIndex++)
                            {
                                var time = beginTime + frameIndex / denseSampleRate;
                                if (time < 0f) time = 0f;
                                long frameOffset = frameIndex * curveStride;
                                if (frameOffset >= samples.Length) break;
                                EmitResolvedCurveSamples(denseBindings, time, samples, (int)frameOffset);
                            }
                        }
                    }

                    // ConstantClip (honor m_StartTime, avoid duplicate t=0 key when m_StopTime <= m_StartTime)
                    if (m_Clip.m_ConstantClip?.data != null && m_Clip.m_ConstantClip.data.Length > 0)
                    {
                        var m_ConstantClip = m_Clip.m_ConstantClip;
                        var denseCount = m_Clip.m_DenseClip?.m_CurveCount ?? 0;
                        float startTime = float.IsFinite(animationClip.m_MuscleClip.m_StartTime) && animationClip.m_MuscleClip.m_StartTime > 0f
                            ? animationClip.m_MuscleClip.m_StartTime
                            : 0f;
                        float stopTime = float.IsFinite(animationClip.m_MuscleClip.m_StopTime) && animationClip.m_MuscleClip.m_StopTime > startTime
                            ? animationClip.m_MuscleClip.m_StopTime
                            : startTime;
                        int passCount = stopTime > startTime + 1e-6f ? 2 : 1;
                        var constantBindings = ResolveClipCurveBindings(iAnim, animationClip, m_ClipBindingConstant, (long)streamCount + denseCount, m_ConstantClip.data.Length);
                        if (constantBindings.Length > 0)
                        {
                            for (int i = 0; i < passCount; i++)
                            {
                                float time2 = i == 0 ? startTime : stopTime;
                                EmitResolvedCurveSamples(constantBindings, time2, m_ConstantClip.data, 0);
                            }
                        }
                    }

                    // 4. Humanoid MuscleClip decoding
                    if (avatar != null)
                    {
                        ReadHumanoidMuscleCurves(iAnim, animationClip);
                    }
                }

                FinalizeAnimationTracks(iAnim);
            }
        }

        private void ReadStreamedClipCurves(
            ImportedKeyframedAnimation iAnim,
            AnimationClip animationClip,
            AnimationClipBindingConstant? m_ClipBindingConstant,
            HumanoidMuscleDecoder.StreamedCurveEvaluator evaluator,
            int streamCount,
            float clipSampleRate)
        {
            if (m_ClipBindingConstant?.genericBindings == null || !evaluator.HasAnyKeys || streamCount <= 0)
            {
                return;
            }

            float dtStep = 1f / Math.Clamp(clipSampleRate, 1f, 120f);
            var tempValues = new float[4];
            var bindingTimes = new List<float>();

            int slotCursor = 0;
            var bindings = m_ClipBindingConstant.genericBindings;
            for (int bIdx = 0; bIdx < bindings.Length; bIdx++)
            {
                var binding = bindings[bIdx];
                int width = GetGenericBindingCurveWidth(binding);
                int startSlot = slotCursor;
                slotCursor += width;

                if (startSlot >= streamCount)
                {
                    break;
                }

                bool isSupportedTransform = binding.typeID == ClassIDType.Transform && binding.attribute is 1 or 2 or 3 or 4;
                bool isBlendShape = binding.typeID == ClassIDType.SkinnedMeshRenderer;
                bool isVisibility = binding.typeID == ClassIDType.GameObject && binding.attribute == 2086281974;
                if (!isSupportedTransform && !isBlendShape && !isVisibility)
                {
                    continue;
                }

                // Collect union of key times across all component curves of this binding
                bindingTimes.Clear();
                int activeComponents = 0;
                for (int c = 0; c < width; c++)
                {
                    if (startSlot + c >= streamCount)
                    {
                        break;
                    }
                    if (evaluator.TryGetCurveKeys(startSlot + c, out var keys) && keys.Count > 0)
                    {
                        activeComponents++;
                        for (int k = 0; k < keys.Count; k++)
                        {
                            bindingTimes.Add(keys[k].Time);
                        }
                    }
                }

                if (activeComponents == 0 || bindingTimes.Count == 0)
                {
                    continue;
                }

                bindingTimes.Sort();
                int uniqueCount = 0;
                for (int i = 0; i < bindingTimes.Count; i++)
                {
                    if (uniqueCount == 0 || bindingTimes[i] - bindingTimes[uniqueCount - 1] > 1e-6f)
                    {
                        bindingTimes[uniqueCount++] = bindingTimes[i];
                    }
                }

                // Resolve target track & blendshape channel once per binding
                ImportedAnimationKeyframedTrack? track = null;
                ImportedBlendShape? blendShape = null;
                if (isBlendShape)
                {
                    var channelName = GetChannelNameFromHash(binding.attribute);
                    if (string.IsNullOrEmpty(channelName))
                    {
                        continue;
                    }
                    channelName = NormalizeBlendShapeChannelName(channelName);
                    var bPath = ResolveBlendShapeTrackPath(animationClip, GetPathFromHash(binding.path), channelName);
                    track = iAnim.FindTrack(bPath);
                    blendShape = track.FindOrCreateBlendShape(channelName);
                }
                else
                {
                    var path = FixBonePath(animationClip, GetPathFromHash(binding.path));
                    track = iAnim.FindTrack(path);
                }

                float curvatureTol = binding.typeID == ClassIDType.Transform && binding.attribute == 4 ? 0.05f : 1e-3f;

                void EmitSample(float sampleTime, bool stepped)
                {
                    for (int c = 0; c < width; c++)
                    {
                        float fallback = (binding.typeID == ClassIDType.Transform && binding.attribute == 3)
                            ? 1f
                            : (binding.typeID == ClassIDType.Transform && binding.attribute == 2 && c == 3 ? 1f : 0f);
                        tempValues[c] = evaluator.EvaluateOrDefault(startSlot + c, sampleTime, fallback);
                    }

                    if (isBlendShape && blendShape != null)
                    {
                        blendShape.Keyframes.Add(new ImportedKeyframe<float>(sampleTime, tempValues[0], stepped));
                    }
                    else if (isVisibility)
                    {
                        track.Visibilities.Add(new ImportedKeyframe<float>(sampleTime, tempValues[0] >= 0.5f ? 1.0f : 0.0f, isStepped: true));
                    }
                    else if (isSupportedTransform)
                    {
                        switch (binding.attribute)
                        {
                            case 1:
                                track.Translations.Add(new ImportedKeyframe<Vector3>(
                                    sampleTime,
                                    new Vector3(-tempValues[0], tempValues[1], tempValues[2]),
                                    stepped));
                                break;
                            case 2:
                                var eulerFromQuat = QuaternionToEuler(new Quaternion(tempValues[0], -tempValues[1], -tempValues[2], tempValues[3]));
                                track.Rotations.Add(new ImportedKeyframe<Vector3>(sampleTime, eulerFromQuat, stepped));
                                break;
                            case 3:
                                track.Scalings.Add(new ImportedKeyframe<Vector3>(
                                    sampleTime,
                                    new Vector3(tempValues[0], tempValues[1], tempValues[2]),
                                    stepped));
                                break;
                            case 4:
                                var qU = HumanoidMuscleDecoder.UnityEulerDegreesToQuaternion(tempValues[0], tempValues[1], tempValues[2], 4);
                                var qF = new Quaternion(qU.X, -qU.Y, -qU.Z, qU.W);
                                track.Rotations.Add(new ImportedKeyframe<Vector3>(sampleTime, QuaternionToEuler(qF), stepped));
                                break;
                        }
                    }
                }

                for (int i = 0; i < uniqueCount; i++)
                {
                    float t0 = bindingTimes[i];
                    bool segStepped = isVisibility;
                    if (!segStepped)
                    {
                        segStepped = true;
                        for (int c = 0; c < width; c++)
                        {
                            if (evaluator.TryEvaluate(startSlot + c, t0, out _, out bool compStepped) && !compStepped)
                            {
                                segStepped = false;
                                break;
                            }
                        }
                    }

                    EmitSample(t0, segStepped);

                    // Adaptively subdivide non-stepped Hermite segments whose cubic midpoint diverges from linear
                    if (!segStepped && i + 1 < uniqueCount)
                    {
                        float t1 = bindingTimes[i + 1];
                        float span = t1 - t0;
                        if (span > dtStep * 1.25f)
                        {
                            float tMid = 0.5f * (t0 + t1);
                            bool needsSubdivision = false;
                            for (int c = 0; c < width; c++)
                            {
                                float v0 = evaluator.EvaluateOrDefault(startSlot + c, t0, 0f);
                                float v1 = evaluator.EvaluateOrDefault(startSlot + c, t1, 0f);
                                float vMid = evaluator.EvaluateOrDefault(startSlot + c, tMid, 0f);
                                if (MathF.Abs(vMid - 0.5f * (v0 + v1)) > curvatureTol)
                                {
                                    needsSubdivision = true;
                                    break;
                                }
                            }

                            if (needsSubdivision)
                            {
                                int subSteps = Math.Max(2, (int)MathF.Ceiling(span / dtStep));
                                for (int s = 1; s < subSteps; s++)
                                {
                                    float ts = t0 + span * s / subSteps;
                                    EmitSample(ts, stepped: false);
                                }
                            }
                        }
                    }
                }
            }
        }

        private Func<int, bool>? BuildNeededStreamedCurveFilter(GenericBinding[] bindings, int streamCount)
        {
            if (bindings.Length == 0 || streamCount <= 0)
            {
                return null;
            }

            int maxNeededSlot = -1;
            int slotCursor = 0;
            for (int bIdx = 0; bIdx < bindings.Length; bIdx++)
            {
                var binding = bindings[bIdx];
                int width = GetGenericBindingCurveWidth(binding);
                int startSlot = slotCursor;
                slotCursor += width;

                if (startSlot >= streamCount)
                {
                    break;
                }

                if (!IsSupportedStreamedBinding(binding))
                {
                    continue;
                }

                int endSlot = Math.Min(startSlot + width, streamCount) - 1;
                if (endSlot > maxNeededSlot)
                {
                    maxNeededSlot = endSlot;
                }
            }

            if (maxNeededSlot < 0)
            {
                return null;
            }

            if (maxNeededSlot < 131_072)
            {
                var mask = new bool[maxNeededSlot + 1];
                slotCursor = 0;
                for (int bIdx = 0; bIdx < bindings.Length; bIdx++)
                {
                    var binding = bindings[bIdx];
                    int width = GetGenericBindingCurveWidth(binding);
                    int startSlot = slotCursor;
                    slotCursor += width;

                    if (startSlot >= streamCount)
                    {
                        break;
                    }

                    if (!IsSupportedStreamedBinding(binding))
                    {
                        continue;
                    }

                    int endSlot = Math.Min(startSlot + width, streamCount);
                    for (int s = startSlot; s < endSlot; s++)
                    {
                        mask[s] = true;
                    }
                }

                return idx => (uint)idx < (uint)mask.Length && mask[idx];
            }

            var neededSet = new HashSet<int>();
            slotCursor = 0;
            for (int bIdx = 0; bIdx < bindings.Length; bIdx++)
            {
                var binding = bindings[bIdx];
                int width = GetGenericBindingCurveWidth(binding);
                int startSlot = slotCursor;
                slotCursor += width;

                if (startSlot >= streamCount)
                {
                    break;
                }

                if (!IsSupportedStreamedBinding(binding))
                {
                    continue;
                }

                int endSlot = Math.Min(startSlot + width, streamCount);
                for (int s = startSlot; s < endSlot; s++)
                {
                    neededSet.Add(s);
                }
            }

            return neededSet.Contains;
        }

        private bool IsSupportedStreamedBinding(GenericBinding binding)
        {
            if (binding.typeID == ClassIDType.Transform && binding.attribute is 1 or 2 or 3 or 4)
            {
                return true;
            }

            if (binding.typeID == ClassIDType.SkinnedMeshRenderer)
            {
                return !string.IsNullOrEmpty(GetChannelNameFromHash(binding.attribute));
            }

            return binding.typeID == ClassIDType.GameObject && binding.attribute == 2086281974;
        }

        private static int GetGenericBindingCurveWidth(GenericBinding binding)
        {
            if (binding.typeID != ClassIDType.Transform)
            {
                return 1;
            }
            return binding.attribute switch
            {
                1 => 3,
                2 => 4,
                3 => 3,
                4 => 3,
                _ => 1
            };
        }

        private string? ResolveBlendShapeTrackPath(AnimationClip animationClip, string? rawPath, string channelName)
        {
            var resolved = FixBonePath(animationClip, rawPath);
            if (!string.IsNullOrEmpty(resolved) && HasMorphWithPath(resolved))
            {
                return resolved;
            }

            var byChannel = GetPathByChannelName(channelName);
            if (!string.IsNullOrEmpty(byChannel))
            {
                return byChannel;
            }

            return resolved;
        }

        private bool HasMorphWithPath(string path)
        {
            var norm = NormalizeFramePath(path);
            for (int i = 0; i < MorphList.Count; i++)
            {
                if (string.Equals(NormalizeFramePath(MorphList[i].Path), norm, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private enum ResolvedCurveKind : byte
        {
            BlendShape = 0,
            TransformPosition = 1,
            TransformRotation = 2,
            TransformScale = 3,
            TransformEuler = 4,
            Visibility = 5
        }

        private readonly struct ResolvedCurveBinding
        {
            public readonly int CurveOffset;
            public readonly ResolvedCurveKind Kind;
            public readonly ImportedAnimationKeyframedTrack Track;
            public readonly ImportedBlendShape? BlendShape;

            public ResolvedCurveBinding(
                int curveOffset,
                ResolvedCurveKind kind,
                ImportedAnimationKeyframedTrack track,
                ImportedBlendShape? blendShape = null)
            {
                CurveOffset = curveOffset;
                Kind = kind;
                Track = track;
                BlendShape = blendShape;
            }
        }

        private ResolvedCurveBinding[] ResolveClipCurveBindings(
            ImportedKeyframedAnimation iAnim,
            AnimationClip animationClip,
            AnimationClipBindingConstant m_ClipBindingConstant,
            long baseSlot,
            int curveCount)
        {
            var bindingLookup = m_ClipBindingConstant.BuildBindingLookup();
            var resolved = new List<ResolvedCurveBinding>();
            for (int curveIndex = 0; curveIndex < curveCount;)
            {
                long slot = baseSlot + curveIndex;
                if (slot > int.MaxValue)
                {
                    break;
                }

                var binding = bindingLookup.FindBinding((int)slot);
                if (binding == null)
                {
                    curveIndex++;
                    continue;
                }

                if (binding.typeID == ClassIDType.SkinnedMeshRenderer)
                {
                    var channelName = GetChannelNameFromHash(binding.attribute);
                    if (string.IsNullOrEmpty(channelName))
                    {
                        curveIndex++;
                        continue;
                    }
                    channelName = NormalizeBlendShapeChannelName(channelName);

                    var bPath = ResolveBlendShapeTrackPath(animationClip, GetPathFromHash(binding.path), channelName);
                    var bTrack = iAnim.FindTrack(bPath);
                    var blendShape = bTrack.FindOrCreateBlendShape(channelName);
                    resolved.Add(new ResolvedCurveBinding(curveIndex, ResolvedCurveKind.BlendShape, bTrack, blendShape));
                    curveIndex++;
                }
                else if (binding.typeID == ClassIDType.Transform)
                {
                    var path = FixBonePath(animationClip, GetPathFromHash(binding.path));
                    var track = iAnim.FindTrack(path);

                    switch (binding.attribute)
                    {
                        case 1:
                            resolved.Add(new ResolvedCurveBinding(curveIndex, ResolvedCurveKind.TransformPosition, track));
                            curveIndex += 3;
                            break;
                        case 2:
                            resolved.Add(new ResolvedCurveBinding(curveIndex, ResolvedCurveKind.TransformRotation, track));
                            curveIndex += 4;
                            break;
                        case 3:
                            resolved.Add(new ResolvedCurveBinding(curveIndex, ResolvedCurveKind.TransformScale, track));
                            curveIndex += 3;
                            break;
                        case 4:
                            resolved.Add(new ResolvedCurveBinding(curveIndex, ResolvedCurveKind.TransformEuler, track));
                            curveIndex += 3;
                            break;
                        default:
                            curveIndex++;
                            break;
                    }
                }
                else if (binding.typeID == ClassIDType.GameObject && binding.attribute == 2086281974)
                {
                    var path = FixBonePath(animationClip, GetPathFromHash(binding.path));
                    var track = iAnim.FindTrack(path);
                    resolved.Add(new ResolvedCurveBinding(curveIndex, ResolvedCurveKind.Visibility, track));
                    curveIndex++;
                }
                else
                {
                    curveIndex++;
                }
            }

            return resolved.Count > 0 ? resolved.ToArray() : Array.Empty<ResolvedCurveBinding>();
        }

        private static void EmitResolvedCurveSamples(ResolvedCurveBinding[] bindings, float time, float[] data, int offset)
        {
            uint dataLen = (uint)data.Length;
            for (int i = 0; i < bindings.Length; i++)
            {
                ref readonly var entry = ref bindings[i];
                int idx = entry.CurveOffset + offset;
                switch (entry.Kind)
                {
                    case ResolvedCurveKind.BlendShape:
                        if ((uint)idx < dataLen)
                        {
                            entry.BlendShape!.Keyframes.Add(new ImportedKeyframe<float>(time, data[idx]));
                        }
                        break;
                    case ResolvedCurveKind.TransformPosition:
                        if ((uint)(idx + 2) < dataLen)
                        {
                            entry.Track.Translations.Add(new ImportedKeyframe<Vector3>(time, new Vector3(
                                -data[idx],
                                data[idx + 1],
                                data[idx + 2])));
                        }
                        break;
                    case ResolvedCurveKind.TransformRotation:
                        if ((uint)(idx + 3) < dataLen)
                        {
                            var value = QuaternionToEuler(new Quaternion(
                                data[idx],
                                -data[idx + 1],
                                -data[idx + 2],
                                data[idx + 3]));
                            entry.Track.Rotations.Add(new ImportedKeyframe<Vector3>(time, value));
                        }
                        break;
                    case ResolvedCurveKind.TransformScale:
                        if ((uint)(idx + 2) < dataLen)
                        {
                            entry.Track.Scalings.Add(new ImportedKeyframe<Vector3>(time, new Vector3(
                                data[idx],
                                data[idx + 1],
                                data[idx + 2])));
                        }
                        break;
                    case ResolvedCurveKind.TransformEuler:
                        if ((uint)(idx + 2) < dataLen)
                        {
                            var qU = HumanoidMuscleDecoder.UnityEulerDegreesToQuaternion(
                                data[idx],
                                data[idx + 1],
                                data[idx + 2],
                                rotationOrder: 4);
                            var qF = new Quaternion(qU.X, -qU.Y, -qU.Z, qU.W);
                            entry.Track.Rotations.Add(new ImportedKeyframe<Vector3>(time, QuaternionToEuler(qF)));
                        }
                        break;
                    case ResolvedCurveKind.Visibility:
                        if ((uint)idx < dataLen)
                        {
                            entry.Track.Visibilities.Add(new ImportedKeyframe<float>(time, data[idx] >= 0.5f ? 1.0f : 0.0f, isStepped: true));
                        }
                        break;
                }
            }
        }

        private static void FinalizeAnimationTracks(ImportedKeyframedAnimation iAnim)
        {
            if (iAnim.TrackList == null)
            {
                return;
            }

            for (int i = 0; i < iAnim.TrackList.Count; i++)
            {
                var track = iAnim.TrackList[i];
                SortAndDeduplicateVector3Keyframes(track.Translations);
                SortAndDeduplicateVector3Keyframes(track.Rotations);
                SortAndDeduplicateVector3Keyframes(track.Scalings);
                SortAndDeduplicateFloatKeyframes(track.Visibilities);

                if (track.BlendShapes != null)
                {
                    for (int b = 0; b < track.BlendShapes.Count; b++)
                    {
                        SortAndDeduplicateFloatKeyframes(track.BlendShapes[b].Keyframes);
                    }
                }

                HumanoidMuscleDecoder.UnwrapEulerKeyframes(track.Rotations);
            }
        }

        private static void SortAndDeduplicateVector3Keyframes(List<ImportedKeyframe<Vector3>> keyframes)
        {
            if (keyframes == null || keyframes.Count == 0)
            {
                return;
            }

            keyframes.RemoveAll(k => !float.IsFinite(k.time) || !float.IsFinite(k.value.X) || !float.IsFinite(k.value.Y) || !float.IsFinite(k.value.Z));
            if (keyframes.Count <= 1)
            {
                if (keyframes.Count == 1 && keyframes[0].time < 0f)
                {
                    keyframes[0].time = 0f;
                }
                return;
            }

            keyframes.Sort((a, b) => a.time.CompareTo(b.time));
            int write = 0;
            for (int i = 0; i < keyframes.Count; i++)
            {
                var k = keyframes[i];
                if (k.time < 0f) k.time = 0f;
                if (write > 0 && MathF.Abs(k.time - keyframes[write - 1].time) <= 1e-6f)
                {
                    keyframes[write - 1] = k;
                }
                else
                {
                    keyframes[write++] = k;
                }
            }
            if (write < keyframes.Count)
            {
                keyframes.RemoveRange(write, keyframes.Count - write);
            }
        }

        private static void SortAndDeduplicateFloatKeyframes(List<ImportedKeyframe<float>> keyframes)
        {
            if (keyframes == null || keyframes.Count == 0)
            {
                return;
            }

            keyframes.RemoveAll(k => !float.IsFinite(k.time) || !float.IsFinite(k.value));
            if (keyframes.Count <= 1)
            {
                if (keyframes.Count == 1 && keyframes[0].time < 0f)
                {
                    keyframes[0].time = 0f;
                }
                return;
            }

            keyframes.Sort((a, b) => a.time.CompareTo(b.time));
            int write = 0;
            for (int i = 0; i < keyframes.Count; i++)
            {
                var k = keyframes[i];
                if (k.time < 0f) k.time = 0f;
                if (write > 0 && MathF.Abs(k.time - keyframes[write - 1].time) <= 1e-6f)
                {
                    keyframes[write - 1] = k;
                }
                else
                {
                    keyframes[write++] = k;
                }
            }
            if (write < keyframes.Count)
            {
                keyframes.RemoveRange(write, keyframes.Count - write);
            }
        }

        private bool TryResolveBonePathFromHash(uint hash, [NotNullWhen(true)] out string? resolvedPath)
        {
            resolvedPath = null;
            if (hash == 0)
            {
                return false;
            }

            if (bonePathHash.TryGetValue(hash, out var boneName) && !string.IsNullOrEmpty(boneName))
            {
                var frame = RootFrame?.FindFrameByPath(boneName);
                resolvedPath = frame?.Path ?? boneName;
                return !string.IsNullOrEmpty(resolvedPath);
            }

            if (avatar != null)
            {
                boneName = avatar.FindBonePath(hash);
                if (!string.IsNullOrEmpty(boneName))
                {
                    var frame = RootFrame?.FindFrameByPath(boneName);
                    resolvedPath = frame?.Path ?? boneName;
                    return !string.IsNullOrEmpty(resolvedPath);
                }
            }

            return false;
        }

        private string GetPathFromHash(uint hash)
        {
            if (hash == 0)
            {
                return !string.IsNullOrEmpty(animatorRootPath)
                    ? animatorRootPath
                    : (RootFrame?.Path ?? string.Empty);
            }
            if (bonePathHash.TryGetValue(hash, out var boneName))
            {
                return boneName;
            }
            if (avatar != null)
            {
                boneName = avatar.FindBonePath(hash);
                if (boneName != null)
                {
                    return boneName;
                }
            }
            return $"Bone_{hash}";
        }

        private void CreateBonePathHash(Transform? m_Transform)
        {
            CreateBonePathHash(m_Transform, new HashSet<Transform>());
        }

        private void CreateBonePathHash(Transform? m_Transform, HashSet<Transform> visited)
        {
            if (m_Transform == null || !visited.Add(m_Transform))
            {
                return;
            }
            var fullFramePath = GetTransformPath(m_Transform);
            var fatherPath = GetTransformPathByFather(m_Transform);
            var canonicalPath = !string.IsNullOrEmpty(fullFramePath) ? fullFramePath : fatherPath;

            RegisterPathAndSuffixHashes(fatherPath, canonicalPath, overwriteExact: true);
            if (!string.IsNullOrEmpty(fullFramePath) && !string.Equals(fullFramePath, fatherPath, StringComparison.Ordinal))
            {
                RegisterPathAndSuffixHashes(fullFramePath, canonicalPath, overwriteExact: true);
            }

            foreach (var pptr in m_Transform.m_Children)
            {
                if (pptr.TryGet(out var child))
                    CreateBonePathHash(child, visited);
            }
        }

        private void RegisterPathAndSuffixHashes(string? pathToHash, string canonicalFramePath, bool overwriteExact)
        {
            if (string.IsNullOrEmpty(pathToHash) || string.IsNullOrEmpty(canonicalFramePath))
            {
                return;
            }

            var exactCrc = ComputeCrc32(pathToHash);
            if (overwriteExact || !bonePathHash.ContainsKey(exactCrc))
            {
                bonePathHash[exactCrc] = canonicalFramePath;
            }

            var suffix = pathToHash;
            int index;
            while ((index = suffix.IndexOf("/", StringComparison.Ordinal)) >= 0)
            {
                suffix = suffix.Substring(index + 1);
                if (string.IsNullOrEmpty(suffix))
                {
                    break;
                }
                var suffixCrc = ComputeCrc32(suffix);
                if (!bonePathHash.ContainsKey(suffixCrc))
                {
                    bonePathHash[suffixCrc] = canonicalFramePath;
                }
            }
        }

        private void DeoptimizeTransformHierarchy()
        {
            if (avatar == null)
                throw new Exception("Transform hierarchy has been optimized, but can't find Avatar to deoptimize.");

            var skeleton = avatar.m_Avatar.m_AvatarSkeleton;
            var skeletonPose = avatar.m_Avatar.m_DefaultPose?.m_X is { Length: > 0 }
                ? avatar.m_Avatar.m_DefaultPose
                : avatar.m_Avatar.m_AvatarSkeletonPose;
            var nodes = skeleton?.m_Node;

            if (skeleton == null || nodes == null || nodes.Length == 0 || skeleton.m_ID == null)
                return;

            BuildSkeletonFramesFromDefaultPose(skeleton, skeletonPose, fallbackMeshes: null, preserveExistingTransformFrames: false);
        }

        private void BuildSkeletonFramesFromDefaultPose(Skeleton skeleton, SkeletonPose? skeletonPose, IReadOnlyList<Mesh>? fallbackMeshes, bool preserveExistingTransformFrames)
        {
            var nodes = skeleton.m_Node;
            var skelIds = skeleton.m_ID;
            if (nodes == null || nodes.Length == 0 || skelIds == null || RootFrame == null)
                return;

            var skelCount = nodes.Length;
            bool hasDefaultPose = skeletonPose?.m_X != null && skeletonPose.m_X.Length >= skelCount;

            // Only fall back to m_BindPose decomposition when m_DefaultPose is absent/empty
            int[]? skelNodeToMeshBone = null;
            int[]? meshParentIndices = null;
            System.Numerics.Matrix4x4[]? bindPoseInverses = null;
            System.Numerics.Matrix4x4[]? bindPoses = null;
            bool useBindPoseFallback = false;

            if (!hasDefaultPose)
            {
                Mesh? fallbackMesh = null;
                int bestBoneCount = 0;
                if (fallbackMeshes != null)
                {
                    for (int i = 0; i < fallbackMeshes.Count; i++)
                    {
                        var m = fallbackMeshes[i];
                        if (m == null) continue;
                        using var meshLease = m.AcquireProcessedDataLease();
                        if (m.m_BoneNameHashes != null && m.m_BindPose != null
                            && m.m_BoneNameHashes.Length == m.m_BindPose.Length
                            && m.m_BoneNameHashes.Length > bestBoneCount)
                        {
                            bestBoneCount = m.m_BoneNameHashes.Length;
                            fallbackMesh = m;
                        }
                    }
                }

                if (fallbackMesh != null && fallbackMesh.m_BindPose != null && fallbackMesh.m_BoneNameHashes != null && bestBoneCount > 0)
                {
                    skelNodeToMeshBone = new int[skelCount];
                    for (int i = 0; i < skelCount; i++) skelNodeToMeshBone[i] = -1;

                    var meshBoneHashToIdx = new Dictionary<uint, int>(bestBoneCount);
                    for (int j = 0; j < bestBoneCount; j++)
                    {
                        meshBoneHashToIdx[fallbackMesh.m_BoneNameHashes[j]] = j;
                    }

                    var meshBoneToSkelNode = new int[bestBoneCount];
                    for (int j = 0; j < bestBoneCount; j++) meshBoneToSkelNode[j] = -1;

                    for (int i = 0; i < skelCount && i < skelIds.Length; i++)
                    {
                        if (meshBoneHashToIdx.TryGetValue(skelIds[i], out int mbIdx))
                        {
                            skelNodeToMeshBone[i] = mbIdx;
                            meshBoneToSkelNode[mbIdx] = i;
                        }
                    }

                    meshParentIndices = new int[bestBoneCount];
                    for (int mb = 0; mb < bestBoneCount; mb++)
                    {
                        meshParentIndices[mb] = -1;
                        int skelIdx = meshBoneToSkelNode[mb];
                        if (skelIdx < 0) continue;

                        int parentId = nodes[skelIdx].m_ParentId;
                        if (parentId >= 0 && parentId < skelCount && skelNodeToMeshBone[parentId] >= 0)
                        {
                            meshParentIndices[mb] = skelNodeToMeshBone[parentId];
                        }
                    }

                    bindPoseInverses = new System.Numerics.Matrix4x4[bestBoneCount];
                    bindPoses = new System.Numerics.Matrix4x4[bestBoneCount];
                    useBindPoseFallback = true;
                    for (int j = 0; j < bestBoneCount; j++)
                    {
                        var bp = Mesh.BindPoseToRowVectorNumerics(fallbackMesh.m_BindPose[j]);
                        bindPoseInverses[j] = bp;
                        bindPoses[j] = System.Numerics.Matrix4x4.Invert(bp, out var inv)
                            ? inv
                            : System.Numerics.Matrix4x4.Identity;
                    }
                }
            }

            var existingTransformFrames = new HashSet<ImportedFrame>(transformDictionary.Values);
            var frames = new ImportedFrame[skelCount];
            for (int i = 0; i < skelCount; i++)
            {
                int parentId = nodes[i].m_ParentId;
                uint nodeId = i < skelIds.Length ? skelIds[i] : (uint)i;
                var fullPath = avatar?.FindBonePath(nodeId);

                // Root node (m_ParentId < 0 with empty bone path / ID == 0) represents RootFrame itself
                if (parentId < 0 && string.IsNullOrEmpty(fullPath))
                {
                    frames[i] = RootFrame;
                    bonePathHash[nodeId] = RootFrame.Path;
                    continue;
                }

                string name;
                if (string.IsNullOrEmpty(fullPath))
                {
                    name = $"Bone_{nodeId}";
                }
                else
                {
                    var lastSlash = fullPath.LastIndexOf('/');
                    name = lastSlash >= 0 ? fullPath.Substring(lastSlash + 1) : fullPath;
                }

                var xform = (skeletonPose?.m_X != null && i < skeletonPose.m_X.Length) ? skeletonPose.m_X[i] : null;
                var tVec = xform?.t ?? Vector3.Zero;
                var qQuat = xform?.q ?? new Quaternion(0, 0, 0, 1);
                var sVec = xform?.s ?? Vector3.One;

                if (useBindPoseFallback && skelNodeToMeshBone != null && meshParentIndices != null && bindPoses != null && bindPoseInverses != null)
                {
                    int mb = skelNodeToMeshBone[i];
                    if (mb >= 0)
                    {
                        int pMb = meshParentIndices[mb];
                        var localMat = pMb >= 0 ? bindPoses[mb] * bindPoseInverses[pMb] : bindPoses[mb];
                        if (System.Numerics.Matrix4x4.Decompose(localMat, out var s, out var q, out var t))
                        {
                            tVec = new Vector3(t.X, t.Y, t.Z);
                            qQuat = new Quaternion(q.X, q.Y, q.Z, q.W);
                            sVec = new Vector3(s.X, s.Y, s.Z);
                        }
                    }
                }

                ImportedFrame parentFrame = (parentId >= 0 && parentId < i && frames[parentId] != null)
                    ? frames[parentId]
                    : RootFrame;

                ImportedFrame? frame = null;
                if (!string.IsNullOrEmpty(fullPath))
                {
                    frame = RootFrame.FindRelativeFrameWithPath(fullPath) ?? RootFrame.FindFrameByPath(fullPath);
                }
                frame ??= parentFrame.FindChild(name, recursive: false) ?? RootFrame.FindChild(name, recursive: false);

                if (frame != null && !ReferenceEquals(frame, RootFrame))
                {
                    // Preserve real scene Transform pose & parenting when building Avatar fallback frames on an unoptimized hierarchy.
                    // For DeoptimizeTransformHierarchy (m_HasTransformHierarchy == false), exposed transforms were flattened under RootFrame
                    // by Unity and MUST be reparented back into the Avatar skeleton.
                    if (!preserveExistingTransformFrames || !existingTransformFrames.Contains(frame))
                    {
                        SetFrame(frame, tVec, qQuat, sVec);
                        if (!ReferenceEquals(frame.Parent, parentFrame))
                        {
                            parentFrame.AddChild(frame);
                        }
                    }
                }
                else
                {
                    frame = CreateFrame(name, tVec, qQuat, sVec);
                    parentFrame.AddChild(frame);
                }

                frames[i] = frame;
            }

            // Connect any out-of-order parent edges and register bone path hashes (full path + relative suffixes)
            for (int i = 0; i < skelCount; i++)
            {
                var frame = frames[i];
                if (frame == null || ReferenceEquals(frame, RootFrame))
                {
                    continue;
                }

                int parentId = nodes[i].m_ParentId;
                var parentFrame = (parentId >= 0 && parentId < frames.Length && frames[parentId] != null && parentId != i)
                    ? frames[parentId]
                    : RootFrame;
                if (frame.Parent == null)
                {
                    parentFrame.AddChild(frame);
                }

                if (i < skelIds.Length)
                {
                    var fullFramePath = frame.Path;
                    bonePathHash[skelIds[i]] = fullFramePath;
                    RegisterPathAndSuffixHashes(fullFramePath, fullFramePath, overwriteExact: true);
                }
            }

            // Register additional Avatar m_TOS hashes (e.g. non-skeleton transform paths used by animation bindings)
            if (avatar?.m_TOS != null)
            {
                for (int i = 0; i < avatar.m_TOS.Length; i++)
                {
                    var entry = avatar.m_TOS[i];
                    if (entry.Key == 0 || string.IsNullOrEmpty(entry.Value) || bonePathHash.ContainsKey(entry.Key))
                    {
                        continue;
                    }

                    var matched = RootFrame.FindRelativeFrameWithPath(entry.Value) ?? RootFrame.FindFrameByPath(entry.Value);
                    if (matched != null)
                    {
                        bonePathHash[entry.Key] = matched.Path;
                    }
                }
            }
        }

        private string? GetPathByChannelName(string channelName)
        {
            foreach (var morph in MorphList)
            {
                foreach (var channel in morph.Channels)
                {
                    if (channel.Name == channelName)
                    {
                        return morph.Path;
                    }
                }
            }
            return null;
        }

        private string? GetChannelNameFromHash(uint attribute)
        {
            if (morphChannelNames.TryGetValue(attribute, out var name))
            {
                return name;
            }
            else
            {
                return null;
            }
        }

        private Avatar? FindAvatar(GameObject? go)
        {
            if (go == null) return null;
            if (go.m_Animator != null && go.m_Animator.m_Avatar != null && go.m_Animator.m_Avatar.TryGet(out var av1))
                return av1;

            var trans = go.m_Transform;
            if (trans != null)
            {
                var visited = new HashSet<Transform>();
                var queue = new Queue<Transform>();
                queue.Enqueue(trans);
                visited.Add(trans);
                while (queue.Count > 0)
                {
                    var curr = queue.Dequeue();
                    if (curr.m_GameObject.TryGet(out var childGo) && childGo.m_Animator != null)
                    {
                        if (childGo.m_Animator.m_Avatar != null && childGo.m_Animator.m_Avatar.TryGet(out var av2))
                            return av2;
                    }
                    foreach (var childPtr in curr.m_Children)
                    {
                        if (childPtr.TryGet(out var childTrans) && visited.Add(childTrans))
                            queue.Enqueue(childTrans);
                    }
                }
            }

            if (go.assetsFile?.assetsManager != null)
            {
                // Match ONLY via genuine skeleton bone-hash overlap or explicit non-contradicting name match.
                // NEVER fall back blindly to an unrelated Avatar in the bundle.
                var cleanName = go.m_Name.Replace("_Model", "").Replace("Model", "").Trim();
                int nonZeroHierarchyHashes = 0;
                foreach (var key in bonePathHash.Keys)
                {
                    if (key != 0) nonZeroHierarchyHashes++;
                }

                Avatar? bestByBoneOverlap = null;
                int bestOverlap = 0;
                Avatar? bestByName = null;

                foreach (var sf in SnapshotAssetsFiles(go.assetsFile.assetsManager))
                {
                    foreach (var obj in sf.SnapshotObjects())
                    {
                        if (obj is not Avatar candidate)
                        {
                            continue;
                        }

                        int overlap = CountAvatarBoneHashOverlap(candidate);
                        if (overlap > bestOverlap)
                        {
                            bestOverlap = overlap;
                            bestByBoneOverlap = candidate;
                        }

                        if (bestByName == null
                            && cleanName.Length >= 3
                            && IsStrongAvatarNameMatch(candidate.m_Name, cleanName)
                            && (nonZeroHierarchyHashes == 0 || overlap > 0))
                        {
                            bestByName = candidate;
                        }
                    }
                }

                int minRequiredOverlap = nonZeroHierarchyHashes >= 3 ? 3 : Math.Max(1, nonZeroHierarchyHashes);
                if (bestByBoneOverlap != null && bestOverlap >= minRequiredOverlap)
                {
                    return bestByBoneOverlap;
                }

                if (bestByName != null)
                {
                    return bestByName;
                }
            }

            return null;
        }

        private int CountAvatarBoneHashOverlap(Avatar candidate)
        {
            if (bonePathHash.Count == 0)
            {
                return 0;
            }

            int overlap = 0;
            var counted = new HashSet<uint>();
            var skelIds = candidate.m_Avatar?.m_AvatarSkeleton?.m_ID;
            if (skelIds != null)
            {
                for (int i = 0; i < skelIds.Length; i++)
                {
                    uint id = skelIds[i];
                    if (id != 0 && counted.Add(id) && bonePathHash.ContainsKey(id))
                    {
                        overlap++;
                    }
                }
            }

            if (candidate.m_TOS != null)
            {
                for (int i = 0; i < candidate.m_TOS.Length; i++)
                {
                    uint id = candidate.m_TOS[i].Key;
                    if (id != 0 && counted.Add(id) && bonePathHash.ContainsKey(id))
                    {
                        overlap++;
                    }
                }
            }

            return overlap;
        }

        private static bool IsStrongAvatarNameMatch(string? avatarName, string cleanName)
        {
            if (string.IsNullOrWhiteSpace(avatarName))
            {
                return false;
            }
            var trimmed = avatarName.Trim();
            if (string.Equals(trimmed, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (trimmed.EndsWith("Avatar", StringComparison.OrdinalIgnoreCase))
            {
                var stem = trimmed.Substring(0, trimmed.Length - "Avatar".Length).TrimEnd('_', ' ', '-');
                if (string.Equals(stem, cleanName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private void ReadHumanoidMuscleCurves(ImportedKeyframedAnimation iAnim, AnimationClip animationClip)
        {
            if (avatar == null)
            {
                return;
            }

            var decodedTracks = HumanoidMuscleDecoder.DecodeHumanoidClip(animationClip, avatar, out var sharedStreamedEval);
            for (int i = 0; i < decodedTracks.Count; i++)
            {
                var decoded = decodedTracks[i];
                if (string.IsNullOrEmpty(decoded.BonePath))
                {
                    continue;
                }

                string fixedPath = ResolveHumanoidFramePath(animationClip, decoded.AvatarNodeIndex, decoded.BonePath);
                var track = iAnim.FindTrack(fixedPath);

                if (track.Translations.Count == 0 && decoded.Translations.Count > 0)
                {
                    for (int k = 0; k < decoded.Translations.Count; k++)
                    {
                        var kf = decoded.Translations[k];
                        track.Translations.Add(new ImportedKeyframe<Vector3>(
                            kf.time,
                            new Vector3(-kf.value.X, kf.value.Y, kf.value.Z),
                            kf.isStepped));
                    }
                }

                if (track.Rotations.Count == 0 && decoded.Rotations.Count > 0)
                {
                    for (int k = 0; k < decoded.Rotations.Count; k++)
                    {
                        var kf = decoded.Rotations[k];
                        var qFbx = new Quaternion(kf.value.X, -kf.value.Y, -kf.value.Z, kf.value.W);
                        track.Rotations.Add(new ImportedKeyframe<Vector3>(
                            kf.time,
                            QuaternionToEuler(qFbx),
                            kf.isStepped));
                    }
                }
            }

            ReadHumanoidTdofAndRootMotionCurves(iAnim, animationClip, sharedStreamedEval);
        }

        private string ResolveHumanoidFramePath(AnimationClip animationClip, int avatarNodeIndex, string rawBonePath)
        {
            var skelIds = avatar?.m_Avatar?.m_AvatarSkeleton?.m_ID;
            if (skelIds != null && avatarNodeIndex >= 0 && avatarNodeIndex < skelIds.Length)
            {
                if (bonePathHash.TryGetValue(skelIds[avatarNodeIndex], out var hashedPath)
                    && !string.IsNullOrEmpty(hashedPath))
                {
                    var fixedHashed = FixBonePath(animationClip, hashedPath);
                    if (!string.IsNullOrEmpty(fixedHashed))
                    {
                        return fixedHashed;
                    }
                }
            }

            if (RootFrame != null && !string.IsNullOrEmpty(rawBonePath))
            {
                var matchedFrame = RootFrame.FindRelativeFrameWithPath(rawBonePath) ?? RootFrame.FindFrameByPath(rawBonePath);
                if (matchedFrame != null && !string.IsNullOrEmpty(matchedFrame.Path))
                {
                    return matchedFrame.Path;
                }
            }

            return FixBonePath(animationClip, rawBonePath) ?? rawBonePath;
        }

        private void ReadHumanoidTdofAndRootMotionCurves(
            ImportedKeyframedAnimation iAnim,
            AnimationClip animationClip,
            HumanoidMuscleDecoder.StreamedCurveEvaluator? sharedStreamedEval = null)
        {
            var avConst = avatar?.m_Avatar;
            var human = avConst?.m_Human;
            var avSkel = avConst?.m_AvatarSkeleton;
            var hIdxArr = avConst?.m_HumanSkeletonIndexArray;
            var muscleClip = animationClip.m_MuscleClip;
            var innerClip = muscleClip?.m_Clip;
            var indexArray = muscleClip?.m_IndexArray;

            if (avatar == null || human == null || avSkel?.m_ID == null || hIdxArr == null
                || human.m_HumanBoneIndex == null || human.m_HumanBoneIndex.Length == 0
                || muscleClip == null || innerClip == null || indexArray == null || indexArray.Length == 0)
            {
                return;
            }

            bool isLegacyClip92 = AnimationClipHumanoidSlots.IsLegacy92MuscleClip(animationClip);
            bool isLegacyAvatar24 = human.m_HumanBoneIndex.Length < 25;
            int tdofBase = isLegacyClip92 ? AnimationClipHumanoidSlots.TdofSlotOffsetLegacy : AnimationClipHumanoidSlots.TdofSlotOffsetModern;
            var tdofBones = isLegacyClip92 ? AnimationClipHumanoidSlots.LegacyTdofBones : AnimationClipHumanoidSlots.ModernTdofBones;

            bool hasRootT = HasAnyValidSlot(indexArray, AnimationClipHumanoidSlots.RootSlotOffset, 3);
            bool hasRootQ = HasAnyValidSlot(indexArray, AnimationClipHumanoidSlots.RootSlotOffset + 3, 4);
            bool needsMotionT = !hasRootT && HasAnyValidSlot(indexArray, AnimationClipHumanoidSlots.MotionSlotOffset, 3);
            bool needsMotionQ = !hasRootQ && HasAnyValidSlot(indexArray, AnimationClipHumanoidSlots.MotionSlotOffset + 3, 4);

            var activeTdofBones = new List<(int AvNodeIdx, int SlotBase, Vector3 RestLocalT, Quaternion TdofToParentLocalQ)>();
            var defPose = avConst!.m_DefaultPose?.m_X ?? avConst.m_AvatarSkeletonPose?.m_X;
            var avPose = avConst.m_AvatarSkeletonPose?.m_X ?? defPose;
            var hSkel = human.m_Skeleton;
            var hPose = human.m_SkeletonPose?.m_X;

            for (int i = 0; i < tdofBones.Length; i++)
            {
                int slotBase = tdofBase + i * 3;
                if (!HasAnyValidSlot(indexArray, slotBase, 3))
                {
                    continue;
                }

                // Select Avatar m_HumanBoneIndex slot using Avatar layout (24 vs 25 bones), independent of clip muscle layout.
                int bodyIdx = tdofBones[i].GetBodyBoneIndex(isLegacyAvatar24);
                if (bodyIdx < 0 || bodyIdx >= human.m_HumanBoneIndex.Length)
                {
                    continue;
                }

                int hSkelIdx = human.m_HumanBoneIndex[bodyIdx];
                if (hSkelIdx < 0 || hSkelIdx >= hIdxArr.Length)
                {
                    continue;
                }

                int avNode = hIdxArr[hSkelIdx];
                if (avNode < 0 || avNode >= avSkel.m_ID.Length)
                {
                    continue;
                }

                Vector3 restT = (defPose != null && avNode < defPose.Length)
                    ? defPose[avNode].t
                    : ((hPose != null && hSkelIdx < hPose.Length) ? hPose[hSkelIdx].t : Vector3.Zero);
                var tdofToParentLocalQ = ComputeTdofToDirectParentLocalQ(avSkel, avPose, hSkel, hIdxArr, hSkelIdx, avNode);
                activeTdofBones.Add((avNode, slotBase, restT, tdofToParentLocalQ));
            }

            if (activeTdofBones.Count == 0 && !needsMotionT && !needsMotionQ)
            {
                return;
            }

            var streamedClip = innerClip.m_StreamedClip;
            var denseClip = innerClip.m_DenseClip;
            var constantClip = innerClip.m_ConstantClip;
            uint streamCount = streamedClip?.curveCount ?? 0;
            uint denseCount = denseClip?.m_CurveCount ?? 0;
            bool hasDense = denseClip != null && denseClip.m_FrameCount > 0 && denseCount > 0 && denseClip.m_SampleArray != null && denseClip.m_SampleArray.Length > 0;

            // Reuse StreamedCurveEvaluator decoded for humanoid muscles; only parse locally if absent.
            HumanoidMuscleDecoder.StreamedCurveEvaluator? streamedEval = sharedStreamedEval;
            if (streamedEval == null && streamedClip != null && streamCount > 0 && streamedClip.data != null && streamedClip.data.Length > 0)
            {
                var neededCurveIndices = new HashSet<int>();
                if (needsMotionT) AddValidStreamCurves(indexArray, AnimationClipHumanoidSlots.MotionSlotOffset, 3, streamCount, neededCurveIndices);
                if (needsMotionQ) AddValidStreamCurves(indexArray, AnimationClipHumanoidSlots.MotionSlotOffset + 3, 4, streamCount, neededCurveIndices);
                for (int b = 0; b < activeTdofBones.Count; b++)
                {
                    AddValidStreamCurves(indexArray, activeTdofBones[b].SlotBase, 3, streamCount, neededCurveIndices);
                }
                if (neededCurveIndices.Count > 0)
                {
                    streamedEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamedClip, neededCurveIndices.Contains);
                }
            }

            float clipSampleRate = animationClip.m_SampleRate > 0f && float.IsFinite(animationClip.m_SampleRate) ? animationClip.m_SampleRate : 30f;
            float denseSampleRate = hasDense && denseClip!.m_SampleRate > 0f && float.IsFinite(denseClip.m_SampleRate) ? denseClip.m_SampleRate : clipSampleRate;
            var sampleTimes = BuildHumanoidExtraSampleTimes(muscleClip, denseClip, hasDense, denseSampleRate, clipSampleRate, streamedEval);
            if (sampleTimes.Length == 0)
            {
                return;
            }

            float humanScale = HumanoidMuscleDecoder.ResolveHumanScale(avatar);

            bool TryEvalSlot(int slot, float time, out float value, out bool isStepped)
            {
                value = 0f;
                isStepped = false;
                if (slot < 0 || slot >= indexArray.Length) return false;
                int curveIdx = indexArray[slot];
                if (curveIdx < 0) return false;

                if (curveIdx < streamCount)
                {
                    return streamedEval != null && streamedEval.TryEvaluate(curveIdx, time, out value, out isStepped);
                }
                if (curveIdx < streamCount + denseCount)
                {
                    if (!hasDense) return false;
                    int denseIdx = (int)(curveIdx - streamCount);
                    float fPos = Math.Clamp((time - denseClip!.m_BeginTime) * denseSampleRate, 0f, Math.Max(0, denseClip.m_FrameCount - 1));
                    int f0 = (int)MathF.Floor(fPos);
                    int f1 = Math.Min(f0 + 1, denseClip.m_FrameCount - 1);
                    float frac = fPos - f0;
                    int off0 = f0 * (int)denseCount + denseIdx;
                    int off1 = f1 * (int)denseCount + denseIdx;
                    var samples = denseClip.m_SampleArray!;
                    if ((uint)off0 >= (uint)samples.Length) return false;
                    float v0 = samples[off0];
                    if (f0 == f1 || (uint)off1 >= (uint)samples.Length)
                    {
                        value = float.IsFinite(v0) ? v0 : 0f;
                        return true;
                    }
                    float v1 = samples[off1];
                    float interp = v0 + (v1 - v0) * frac;
                    value = float.IsFinite(interp) ? interp : (float.IsFinite(v0) ? v0 : 0f);
                    return true;
                }
                int constIdx = (int)(curveIdx - (streamCount + denseCount));
                if (constantClip?.data != null && (uint)constIdx < (uint)constantClip.data.Length)
                {
                    float v = constantClip.data[constIdx];
                    value = float.IsFinite(v) ? v : 0f;
                    return true;
                }
                return false;
            }

            // 1. Apply TDoF bone translations as delta offsets from restT on mapped body bones without explicit translation curves.
            for (int b = 0; b < activeTdofBones.Count; b++)
            {
                var (avNode, slotBase, restT, tdofToParentLocalQ) = activeTdofBones[b];
                string rawPath = avatar.FindBonePath(avSkel.m_ID[avNode]) ?? $"Bone_{avSkel.m_ID[avNode]}";
                string fixedPath = ResolveHumanoidFramePath(animationClip, avNode, rawPath);
                var track = iAnim.FindTrack(fixedPath);
                if (track.Translations.Count > 0)
                {
                    continue;
                }

                for (int f = 0; f < sampleTimes.Length; f++)
                {
                    float time = sampleTimes[f];
                    bool hasX = TryEvalSlot(slotBase, time, out float tx, out bool stepX);
                    bool hasY = TryEvalSlot(slotBase + 1, time, out float ty, out bool stepY);
                    bool hasZ = TryEvalSlot(slotBase + 2, time, out float tz, out bool stepZ);
                    if (!hasX && !hasY && !hasZ)
                    {
                        continue;
                    }

                    // Unity Humanoid TDoF channels store delta offsets around (0,0,0) in meters * (1 / m_Scale).
                    var tdofDelta = new Vector3(
                        hasX ? tx * humanScale : 0f,
                        hasY ? ty * humanScale : 0f,
                        hasZ ? tz * humanScale : 0f);
                    var localDelta = HumanoidMuscleDecoder.RotateVec(tdofToParentLocalQ, tdofDelta);
                    var finalT = restT + localDelta;
                    bool stepped = (!hasX || stepX) && (!hasY || stepY) && (!hasZ || stepZ);
                    track.Translations.Add(new ImportedKeyframe<Vector3>(time, new Vector3(-finalT.X, finalT.Y, finalT.Z), stepped));
                }
            }

            // 2. MotionT / MotionQ root-motion fallback when RootT / RootQ are absent.
            if (needsMotionT || needsMotionQ)
            {
                int pelvisHSkel = human.m_HumanBoneIndex[0];
                int pelvisAvNode = (pelvisHSkel >= 0 && pelvisHSkel < hIdxArr.Length) ? hIdxArr[pelvisHSkel] : -1;
                bool targetsPelvis = pelvisAvNode >= 0 && pelvisAvNode < avSkel.m_ID.Length;
                string rootPath;
                if (targetsPelvis)
                {
                    string rawPelvisPath = avatar.FindBonePath(avSkel.m_ID[pelvisAvNode]) ?? $"Bone_{avSkel.m_ID[pelvisAvNode]}";
                    rootPath = ResolveHumanoidFramePath(animationClip, pelvisAvNode, rawPelvisPath);
                }
                else
                {
                    rootPath = !string.IsNullOrEmpty(animatorRootPath) ? animatorRootPath : (RootFrame?.Path ?? string.Empty);
                }

                var rootTrack = iAnim.FindTrack(rootPath);
                bool emitT = needsMotionT && rootTrack.Translations.Count == 0;
                bool emitQ = needsMotionQ && rootTrack.Rotations.Count == 0;

                if (emitT || emitQ)
                {
                    Vector3 parentAvT = Vector3.Zero;
                    Quaternion parentAvQ = new Quaternion(0f, 0f, 0f, 1f);
                    Vector3 parentAvS = Vector3.One;
                    Quaternion parentAvQInv = new Quaternion(0f, 0f, 0f, 1f);
                    Vector3 pelvisRestAvatarT = Vector3.Zero;
                    Quaternion pelvisHumanQ = new Quaternion(0f, 0f, 0f, 1f);

                    if (targetsPelvis)
                    {
                        ComputeAncestorAvatarTransform(avSkel, defPose, pelvisAvNode, out parentAvT, out parentAvQ, out parentAvS);
                        parentAvQInv = HumanoidMuscleDecoder.ConjugateQuat(parentAvQ);

                        Vector3 pelvisRestLocalT = (defPose != null && pelvisAvNode < defPose.Length)
                            ? defPose[pelvisAvNode].t
                            : ((hPose != null && pelvisHSkel >= 0 && pelvisHSkel < hPose.Length) ? hPose[pelvisHSkel].t : Vector3.Zero);
                        Quaternion pelvisRestLocalQ = (defPose != null && pelvisAvNode < defPose.Length)
                            ? HumanoidMuscleDecoder.NormalizeQuat(defPose[pelvisAvNode].q)
                            : new Quaternion(0f, 0f, 0f, 1f);

                        var scaledRestLocalT = new Vector3(
                            pelvisRestLocalT.X * parentAvS.X,
                            pelvisRestLocalT.Y * parentAvS.Y,
                            pelvisRestLocalT.Z * parentAvS.Z);
                        pelvisRestAvatarT = parentAvT + HumanoidMuscleDecoder.RotateVec(parentAvQ, scaledRestLocalT);

                        pelvisHumanQ = (hPose != null && pelvisHSkel >= 0 && pelvisHSkel < hPose.Length)
                            ? HumanoidMuscleDecoder.NormalizeQuat(hPose[pelvisHSkel].q)
                            : HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(parentAvQ, pelvisRestLocalQ));
                        if (human.m_RootX != null)
                        {
                            var rootXqInv = HumanoidMuscleDecoder.ConjugateQuat(HumanoidMuscleDecoder.NormalizeQuat(human.m_RootX.q));
                            pelvisHumanQ = HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(rootXqInv, pelvisHumanQ));
                        }
                    }

                    for (int f = 0; f < sampleTimes.Length; f++)
                    {
                        float time = sampleTimes[f];
                        if (emitT)
                        {
                            bool hx = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset, time, out float mx, out bool sx);
                            bool hy = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset + 1, time, out float my, out bool sy);
                            bool hz = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset + 2, time, out float mz, out bool sz);
                            if (hx || hy || hz)
                            {
                                var motionDeltaAvatarT = new Vector3(
                                    hx ? mx * humanScale : 0f,
                                    hy ? my * humanScale : 0f,
                                    hz ? mz * humanScale : 0f);
                                Vector3 tLocal;
                                if (targetsPelvis)
                                {
                                    var pelvisAvatarT = pelvisRestAvatarT + motionDeltaAvatarT;
                                    var deltaInParent = HumanoidMuscleDecoder.RotateVec(parentAvQInv, pelvisAvatarT - parentAvT);
                                    tLocal = new Vector3(
                                        MathF.Abs(parentAvS.X) > 1e-6f ? deltaInParent.X / parentAvS.X : deltaInParent.X,
                                        MathF.Abs(parentAvS.Y) > 1e-6f ? deltaInParent.Y / parentAvS.Y : deltaInParent.Y,
                                        MathF.Abs(parentAvS.Z) > 1e-6f ? deltaInParent.Z / parentAvS.Z : deltaInParent.Z);
                                }
                                else
                                {
                                    tLocal = motionDeltaAvatarT;
                                }

                                bool stepped = (!hx || sx) && (!hy || sy) && (!hz || sz);
                                rootTrack.Translations.Add(new ImportedKeyframe<Vector3>(
                                    time,
                                    new Vector3(-tLocal.X, tLocal.Y, tLocal.Z),
                                    stepped));
                            }
                        }

                        if (emitQ)
                        {
                            bool hqx = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset + 3, time, out float qx, out bool sqx);
                            bool hqy = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset + 4, time, out float qy, out bool sqy);
                            bool hqz = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset + 5, time, out float qz, out bool sqz);
                            bool hqw = TryEvalSlot(AnimationClipHumanoidSlots.MotionSlotOffset + 6, time, out float qw, out bool sqw);
                            if (hqx || hqy || hqz || hqw)
                            {
                                var motionQ = HumanoidMuscleDecoder.NormalizeQuat(new Quaternion(
                                    hqx ? qx : 0f,
                                    hqy ? qy : 0f,
                                    hqz ? qz : 0f,
                                    hqw ? qw : 1f));
                                Quaternion qLocal = targetsPelvis
                                    ? HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(
                                        parentAvQInv,
                                        HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(motionQ, pelvisHumanQ))))
                                    : motionQ;
                                var qFbx = new Quaternion(qLocal.X, -qLocal.Y, -qLocal.Z, qLocal.W);
                                bool stepped = (!hqx || sqx) && (!hqy || sqy) && (!hqz || sqz) && (!hqw || sqw);
                                rootTrack.Rotations.Add(new ImportedKeyframe<Vector3>(time, QuaternionToEuler(qFbx), stepped));
                            }
                        }
                    }

                    if (emitQ && rootTrack.Rotations.Count > 1)
                    {
                        HumanoidMuscleDecoder.UnwrapEulerKeyframes(rootTrack.Rotations);
                    }
                }
            }
        }

        private static Quaternion ComputeTdofToDirectParentLocalQ(
            Skeleton avSkel,
            XForm[]? avPose,
            Skeleton? hSkel,
            int[] hIdxArr,
            int hSkelIdx,
            int avNode)
        {
            var identity = new Quaternion(0f, 0f, 0f, 1f);
            if (hSkel?.m_Node == null || hSkelIdx < 0 || hSkelIdx >= hSkel.m_Node.Length)
            {
                return identity;
            }

            int hParent = hSkel.m_Node[hSkelIdx].m_ParentId;
            if (hParent < 0 || hParent >= hSkel.m_Node.Length)
            {
                return identity;
            }

            // Transform from human parent's canonical frame (postQ) into human parent's local bone frame.
            Quaternion parentPostQ = identity;
            int parentAxesId = hSkel.m_Node[hParent].m_AxesId;
            if (hSkel.m_AxesArray != null && parentAxesId >= 0 && parentAxesId < hSkel.m_AxesArray.Length)
            {
                var p = hSkel.m_AxesArray[parentAxesId].m_PostQ;
                parentPostQ = HumanoidMuscleDecoder.NormalizeQuat(new Quaternion(p.X, p.Y, p.Z, p.W));
            }

            // Compensate for any intermediate unmapped bones between humanParentAvNode and avNode.
            Quaternion interInvQ = identity;
            if (avPose != null && avSkel.m_Node != null && hParent < hIdxArr.Length && avNode >= 0 && avNode < avSkel.m_Node.Length)
            {
                int humanParentAvNode = hIdxArr[hParent];
                int directParentAvNode = avSkel.m_Node[avNode].m_ParentId;
                if (directParentAvNode >= 0 && directParentAvNode != humanParentAvNode)
                {
                    Span<int> stackChain = stackalloc int[64];
                    int[]? pooledChain = null;
                    Span<int> chain = stackChain;
                    int chainCount = 0;
                    try
                    {
                        int nodeCount = avSkel.m_Node.Length;
                        int cur = directParentAvNode;
                        int guard = 0;
                        while (cur >= 0 && cur < nodeCount && cur != humanParentAvNode && guard++ < nodeCount)
                        {
                            if (chainCount >= chain.Length)
                            {
                                var grown = ArrayPool<int>.Shared.Rent(chain.Length * 2);
                                chain.Slice(0, chainCount).CopyTo(grown);
                                if (pooledChain != null)
                                {
                                    ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                                }
                                pooledChain = grown;
                                chain = grown;
                            }
                            chain[chainCount++] = cur;
                            cur = avSkel.m_Node[cur].m_ParentId;
                        }
                        if (cur == humanParentAvNode && chainCount > 0)
                        {
                            var qInter = identity;
                            for (int i = chainCount - 1; i >= 0; i--)
                            {
                                int idx = chain[i];
                                if (idx >= 0 && idx < avPose.Length)
                                {
                                    qInter = HumanoidMuscleDecoder.NormalizeQuat(
                                        HumanoidMuscleDecoder.MultiplyQuat(qInter, HumanoidMuscleDecoder.NormalizeQuat(avPose[idx].q)));
                                }
                            }
                            interInvQ = HumanoidMuscleDecoder.ConjugateQuat(qInter);
                        }
                    }
                    finally
                    {
                        if (pooledChain != null)
                        {
                            ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                        }
                    }
                }
            }

            return HumanoidMuscleDecoder.NormalizeQuat(HumanoidMuscleDecoder.MultiplyQuat(interInvQ, parentPostQ));
        }

        private static void ComputeAncestorAvatarTransform(
            Skeleton avSkel,
            XForm[]? pose,
            int targetNode,
            out Vector3 parentT,
            out Quaternion parentQ,
            out Vector3 parentS)
        {
            parentT = Vector3.Zero;
            parentQ = new Quaternion(0f, 0f, 0f, 1f);
            parentS = Vector3.One;

            if (pose == null || avSkel.m_Node == null || targetNode < 0 || targetNode >= avSkel.m_Node.Length)
            {
                return;
            }

            Span<int> stackChain = stackalloc int[64];
            int[]? pooledChain = null;
            Span<int> chain = stackChain;
            int chainCount = 0;
            try
            {
                int nodeCount = avSkel.m_Node.Length;
                int cur = avSkel.m_Node[targetNode].m_ParentId;
                int guard = 0;
                while (cur >= 0 && cur < nodeCount && guard++ < nodeCount)
                {
                    if (chainCount >= chain.Length)
                    {
                        var grown = ArrayPool<int>.Shared.Rent(chain.Length * 2);
                        chain.Slice(0, chainCount).CopyTo(grown);
                        if (pooledChain != null)
                        {
                            ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                        }
                        pooledChain = grown;
                        chain = grown;
                    }
                    chain[chainCount++] = cur;
                    cur = avSkel.m_Node[cur].m_ParentId;
                }

                for (int i = chainCount - 1; i >= 0; i--)
                {
                    int idx = chain[i];
                    if (idx < 0 || idx >= pose.Length)
                    {
                        continue;
                    }
                    var xf = pose[idx];
                    var scaledT = new Vector3(xf.t.X * parentS.X, xf.t.Y * parentS.Y, xf.t.Z * parentS.Z);
                    parentT += HumanoidMuscleDecoder.RotateVec(parentQ, scaledT);
                    parentQ = HumanoidMuscleDecoder.NormalizeQuat(
                        HumanoidMuscleDecoder.MultiplyQuat(parentQ, HumanoidMuscleDecoder.NormalizeQuat(xf.q)));
                    float sx = (float.IsFinite(xf.s.X) && MathF.Abs(xf.s.X) > 1e-6f) ? xf.s.X : 1f;
                    float sy = (float.IsFinite(xf.s.Y) && MathF.Abs(xf.s.Y) > 1e-6f) ? xf.s.Y : 1f;
                    float sz = (float.IsFinite(xf.s.Z) && MathF.Abs(xf.s.Z) > 1e-6f) ? xf.s.Z : 1f;
                    parentS = new Vector3(parentS.X * sx, parentS.Y * sy, parentS.Z * sz);
                }
            }
            finally
            {
                if (pooledChain != null)
                {
                    ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                }
            }
        }

        private static bool HasAnyValidSlot(int[] indexArray, int offset, int count)
        {
            int end = Math.Min(indexArray.Length, offset + count);
            for (int i = offset; i < end; i++)
            {
                if (indexArray[i] >= 0) return true;
            }
            return false;
        }

        private static void AddValidStreamCurves(int[] indexArray, int offset, int count, uint streamCount, HashSet<int> sink)
        {
            int end = Math.Min(indexArray.Length, offset + count);
            for (int i = offset; i < end; i++)
            {
                int cIdx = indexArray[i];
                if (cIdx >= 0 && (uint)cIdx < streamCount)
                {
                    sink.Add(cIdx);
                }
            }
        }

        private static float[] BuildHumanoidExtraSampleTimes(
            ClipMuscleConstant muscleClip,
            DenseClip? denseClip,
            bool hasDense,
            float denseSampleRate,
            float clipSampleRate,
            HumanoidMuscleDecoder.StreamedCurveEvaluator? streamedEval)
        {
            if (hasDense && denseClip != null)
            {
                var times = new float[denseClip.m_FrameCount];
                float begin = float.IsFinite(denseClip.m_BeginTime) ? denseClip.m_BeginTime : 0f;
                for (int f = 0; f < times.Length; f++)
                {
                    float t = begin + f / denseSampleRate;
                    times[f] = t < 0f ? 0f : t;
                }
                return times;
            }

            float start = float.IsFinite(muscleClip.m_StartTime) && muscleClip.m_StartTime > 0f ? muscleClip.m_StartTime : 0f;
            float stop = float.IsFinite(muscleClip.m_StopTime) && muscleClip.m_StopTime > start ? muscleClip.m_StopTime : start;

            if (streamedEval != null && streamedEval.InteriorTimes.Count > 0)
            {
                float sMin = streamedEval.InteriorTimes[0];
                float sMax = streamedEval.InteriorTimes[^1];
                if (stop <= start)
                {
                    start = sMin;
                    stop = sMax;
                }
                else
                {
                    start = Math.Min(start, sMin);
                    stop = Math.Max(stop, sMax);
                }

                float span = stop - start;
                if (span <= 1e-6f)
                {
                    return new[] { start };
                }

                float rate = Math.Clamp(clipSampleRate, 1f, 120f);
                int steps = Math.Max(1, (int)MathF.Ceiling(span * rate));
                var merged = new List<float>(steps + 1 + streamedEval.InteriorTimes.Count);
                for (int i = 0; i <= steps; i++)
                {
                    float t = i == steps ? stop : start + i / rate;
                    if (t > stop) t = stop;
                    merged.Add(t);
                }
                for (int i = 0; i < streamedEval.InteriorTimes.Count; i++)
                {
                    float st = streamedEval.InteriorTimes[i];
                    if (st >= start - 1e-5f && st <= stop + 1e-5f)
                    {
                        merged.Add(Math.Clamp(st, start, stop));
                    }
                }
                merged.Sort();

                var dedup = new List<float>(merged.Count);
                for (int i = 0; i < merged.Count; i++)
                {
                    if (dedup.Count == 0 || merged[i] - dedup[^1] > 1e-5f)
                    {
                        dedup.Add(merged[i]);
                    }
                }
                return dedup.ToArray();
            }

            return stop > start + 1e-6f ? new[] { start, stop } : new[] { start };
        }
    }
}

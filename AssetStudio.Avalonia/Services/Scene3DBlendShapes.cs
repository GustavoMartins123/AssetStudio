#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct Scene3DBlendShapeChannelInfo(
    int Index,
    string Name,
    float BaseWeight,
    float MinWeight,
    float MaxWeight);

internal sealed class Scene3DBlendShapes
{
    private const string PropertyPrefix = "blendShape.";
    private readonly BlendShapeVertex[] _vertices;
    private readonly Dictionary<string, Channel> _channels;
    private readonly List<Channel> _orderedChannels;
    private readonly List<Scene3DBlendShapeChannelInfo> _channelInfos;
    private readonly Dictionary<uint, string> _channelNamesByHash;

    private sealed record Channel(string DisplayName, float BaseWeight, ShapeFrame[] Frames, AnimationScalarTrack Track);
    private readonly record struct ShapeFrame(float Weight, MeshBlendShape? Shape);

    private Scene3DBlendShapes(
        Mesh mesh,
        BlendShapeVertex[] vertices,
        Dictionary<string, Channel> channels,
        List<Channel> orderedChannels,
        List<Scene3DBlendShapeChannelInfo> channelInfos)
    {
        _vertices = vertices;
        _channels = channels;
        _orderedChannels = orderedChannels;
        _channelInfos = channelInfos;
        _channelNamesByHash = new Dictionary<uint, string>();
        AssetExportHelper.CollectMorphChannelNames(mesh, _channelNamesByHash);
    }

    public int ChannelCount => _orderedChannels.Count;
    public IReadOnlyList<Scene3DBlendShapeChannelInfo> Channels => _channelInfos;
    public bool HasAnimatedWeights => _orderedChannels.Any(static channel => channel.Track.HasSamples);
    public bool HasBaseWeights => _orderedChannels.Any(static channel => channel.BaseWeight != 0f);
    public float EndTime => _orderedChannels.Count > 0 ? _orderedChannels.Max(static channel => channel.Track.EndTime) : 0f;

    public long EstimateMemoryBytes()
    {
        long bytes = 128L;
        if (_vertices != null)
        {
            // BlendShapeVertex is a reference type holding 3 Vector3s (36 B) + uint index (4 B) + header/ref overhead (~24 B).
            bytes += 24L + (long)_vertices.Length * 64L;
        }

        bytes += (long)_channels.Count * 32L;
        bytes += (long)_channelInfos.Count * 48L;
        bytes += (long)_channelNamesByHash.Count * 24L;

        for (int i = 0; i < _orderedChannels.Count; i++)
        {
            var ch = _orderedChannels[i];
            bytes += 64L + (long)ch.DisplayName.Length * 2L;
            bytes += 24L + (long)ch.Frames.Length * 16L;
            bytes += ch.Track.EstimateMemoryBytes();
        }

        return bytes;
    }

    public static Scene3DBlendShapes? Create(Mesh mesh, float[]? weights = null)
    {
        if (mesh.m_Shapes is not { channels.Length: > 0, vertices.Length: > 0 } shapes)
        {
            return null;
        }

        var channels = new Dictionary<string, Channel>(StringComparer.Ordinal);
        var orderedChannels = new List<Channel>(shapes.channels.Length);
        var channelInfos = new List<Scene3DBlendShapeChannelInfo>(shapes.channels.Length);
        int frameLimit = Math.Min(shapes.fullWeights.Length, shapes.shapes.Length);
        for (int i = 0; i < shapes.channels.Length; i++)
        {
            var channel = shapes.channels[i];
            int first = channel.frameIndex;
            int count = channel.frameCount;
            if (string.IsNullOrEmpty(channel.name) || first < 0 || count <= 0 || count > frameLimit - first)
            {
                continue;
            }

            var frames = new List<ShapeFrame>(count + 1);
            for (int f = first; f < first + count; f++)
            {
                float weight = shapes.fullWeights[f];
                var shape = shapes.shapes[f];
                if (!float.IsFinite(weight) || (ulong)shape.firstVertex + shape.vertexCount > (ulong)shapes.vertices.Length
                    || (frames.Count > 0 && frames[^1].Weight >= weight))
                {
                    break;
                }

                frames.Add(new ShapeFrame(weight, shape));
            }

            if (frames.Count != count)
            {
                continue;
            }

            int zeroIndex = frames.FindIndex(static frame => frame.Weight >= 0f);
            if (zeroIndex < 0)
            {
                frames.Add(new ShapeFrame(0f, null));
            }
            else if (frames[zeroIndex].Weight != 0f)
            {
                frames.Insert(zeroIndex, new ShapeFrame(0f, null));
            }

            float baseWeight = weights != null && i < weights.Length && float.IsFinite(weights[i]) ? weights[i] : 0f;
            var frameArray = frames.ToArray();
            var normalized = NormalizeName(channel.name);
            var created = new Channel(channel.name, baseWeight, frameArray, new AnimationScalarTrack());
            if (channels.TryAdd(normalized, created))
            {
                float minWeight = Math.Min(0f, frameArray[0].Weight);
                float maxWeight = Math.Max(100f, frameArray[^1].Weight);
                channelInfos.Add(new Scene3DBlendShapeChannelInfo(orderedChannels.Count, channel.name, baseWeight, minWeight, maxWeight));
                orderedChannels.Add(created);
            }
        }

        return orderedChannels.Count > 0
            ? new Scene3DBlendShapes(mesh, shapes.vertices, channels, orderedChannels, channelInfos)
            : null;
    }

    public static Scene3DBlendShapes? ExtractFromClip(
        Mesh mesh,
        AnimationClip clip,
        float[]? baseWeights = null,
        string? rendererPath = null)
    {
        if (mesh == null || clip == null)
        {
            return null;
        }

        var blendShapes = Create(mesh, baseWeights);
        if (blendShapes == null)
        {
            return null;
        }

        string normalizedRendererPath = !string.IsNullOrWhiteSpace(rendererPath)
            ? MeshPreviewSkeletonBuilder.NormalizeAnimationPath(rendererPath)
            : string.Empty;
        uint rendererPathHash = !string.IsNullOrEmpty(normalizedRendererPath)
            ? AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(normalizedRendererPath)
            : 0u;

        // First try strict path match when rendererPath is known, then fall back to channel-hash matching
        // for standalone Mesh + AnimationClip previews where no full scene hierarchy path exists.
        bool TryExtractCurves(bool strictPathMatch)
        {
            var muscleClip = clip.m_MuscleClip;
            var innerClip = muscleClip?.m_Clip;
            if (innerClip != null)
            {
                var bindings = clip.m_ClipBindingConstant;
                if (bindings == null && innerClip.m_Binding != null)
                {
                    bindings = innerClip.ConvertValueArrayToGenericBinding();
                }

                if (bindings?.genericBindings != null)
                {
                    var dummyTracks = new AnimationTrackSet();
                    MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                        innerClip,
                        bindings,
                        muscleClip?.m_StopTime,
                        (GenericBinding _, out int idx) => { idx = -1; return false; },
                        static _ => false,
                        dummyTracks,
                        resolveScalarTrack: binding =>
                        {
                            if (binding.typeID != ClassIDType.SkinnedMeshRenderer || binding.isPPtrCurve != 0 || binding.isIntCurve != 0)
                            {
                                return null;
                            }

                            if (strictPathMatch && rendererPathHash != 0 && binding.path != rendererPathHash)
                            {
                                return null;
                            }

                            return blendShapes.FindTrack(binding.attribute);
                        });
                }
            }

            foreach (var curve in clip.m_FloatCurves ?? Array.Empty<FloatCurve>())
            {
                if (curve is not { classID: ClassIDType.SkinnedMeshRenderer, attribute: { } attribute, curve.m_Curve: { Length: > 0 } keys })
                {
                    continue;
                }

                if (strictPathMatch && !string.IsNullOrEmpty(normalizedRendererPath))
                {
                    var curvePath = MeshPreviewSkeletonBuilder.NormalizeAnimationPath(curve.path);
                    if (!string.Equals(curvePath, normalizedRendererPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                blendShapes.FindTrack(attribute)?.SetKeyframes(keys);
            }

            return blendShapes.HasAnimatedWeights;
        }

        if (!string.IsNullOrEmpty(normalizedRendererPath))
        {
            if (!TryExtractCurves(strictPathMatch: true))
            {
                TryExtractCurves(strictPathMatch: false);
            }
        }
        else
        {
            TryExtractCurves(strictPathMatch: false);
        }

        return blendShapes.HasAnimatedWeights || blendShapes.HasBaseWeights ? blendShapes : null;
    }

    public static Scene3DBlendShapes?[] ExtractFromClipBatch(
        AnimationClip clip,
        IReadOnlyList<(Mesh Mesh, float[]? BaseWeights, string? RendererPath)> parts)
    {
        if (parts == null || parts.Count == 0)
        {
            return Array.Empty<Scene3DBlendShapes?>();
        }

        var results = new Scene3DBlendShapes?[parts.Count];
        if (clip == null)
        {
            return results;
        }

        var activeParts = new List<(int PartIndex, Scene3DBlendShapes BlendShapes, string NormalizedPath, uint PathHash)>(parts.Count);
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Mesh == null)
            {
                continue;
            }

            var bs = Create(part.Mesh, part.BaseWeights);
            if (bs == null)
            {
                continue;
            }

            string normalizedPath = !string.IsNullOrWhiteSpace(part.RendererPath)
                ? MeshPreviewSkeletonBuilder.NormalizeAnimationPath(part.RendererPath)
                : string.Empty;
            uint pathHash = !string.IsNullOrEmpty(normalizedPath)
                ? AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(normalizedPath)
                : 0u;

            activeParts.Add((i, bs, normalizedPath, pathHash));
        }

        if (activeParts.Count == 0)
        {
            return results;
        }

        // Collect all valid BlendShape attribute hashes across all active parts so m_StreamedClip
        // is decoded AT MOST ONCE for the entire batch (covering both strict and non-strict fallback).
        var unionAttrHashes = new HashSet<uint>();
        for (int i = 0; i < activeParts.Count; i++)
        {
            var bs = activeParts[i].BlendShapes;
            foreach (var attrHash in bs._channelNamesByHash.Keys)
            {
                if (bs.FindTrack(attrHash) != null)
                {
                    unionAttrHashes.Add(attrHash);
                }
            }
        }

        var muscleClip = clip.m_MuscleClip;
        var innerClip = muscleClip?.m_Clip;
        AnimationClipBindingConstant? bindings = null;
        if (innerClip != null)
        {
            bindings = clip.m_ClipBindingConstant;
            if (bindings == null && innerClip.m_Binding != null)
            {
                bindings = innerClip.ConvertValueArrayToGenericBinding();
            }
        }

        List<(int Slot, uint PathHash, uint AttributeHash)>? smrBindings = null;
        int streamLimit = 0;
        long streamCount = 0;
        long denseCount = 0;
        HumanoidMuscleDecoder.StreamedCurveEvaluator? streamedEval = null;
        Dictionary<int, (float EndTime, Func<float, float> Evaluator)>? singleCurveEvalCache = null;

        if (innerClip != null && bindings?.genericBindings is { Length: > 0 } genericBindings)
        {
            static int GetBindingCurveWidth(GenericBinding binding)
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

            var totalCurveSlots = 0;
            for (int i = 0; i < genericBindings.Length; i++)
            {
                var b = genericBindings[i];
                if (b.typeID == ClassIDType.SkinnedMeshRenderer
                    && b.isPPtrCurve == 0
                    && b.isIntCurve == 0
                    && unionAttrHashes.Contains(b.attribute))
                {
                    smrBindings ??= new List<(int, uint, uint)>();
                    smrBindings.Add((totalCurveSlots, b.path, b.attribute));
                }

                totalCurveSlots += GetBindingCurveWidth(b);
            }

            streamCount = innerClip.m_StreamedClip?.curveCount ?? 0;
            denseCount = innerClip.m_DenseClip?.m_CurveCount ?? 0;

            if (smrBindings != null
                && innerClip.m_StreamedClip != null
                && streamCount > 0
                && totalCurveSlots > 0
                && innerClip.m_StreamedClip.data != null
                && innerClip.m_StreamedClip.data.Length > 0)
            {
                streamLimit = (int)Math.Min(streamCount, (long)totalCurveSlots);
                if (streamLimit > 0)
                {
                    bool[]? neededStreamCurves = null;
                    for (int i = 0; i < smrBindings.Count; i++)
                    {
                        int slot = smrBindings[i].Slot;
                        if (slot >= streamLimit)
                        {
                            break;
                        }

                        neededStreamCurves ??= new bool[streamLimit];
                        neededStreamCurves[slot] = true;
                    }

                    if (neededStreamCurves != null)
                    {
                        var evaluator = new HumanoidMuscleDecoder.StreamedCurveEvaluator(
                            innerClip.m_StreamedClip,
                            idx => (uint)idx < (uint)neededStreamCurves.Length && neededStreamCurves[idx]);
                        if (evaluator.HasAnyKeys)
                        {
                            streamedEval = evaluator;
                            singleCurveEvalCache = new Dictionary<int, (float, Func<float, float>)>();
                        }
                    }
                }
            }
        }

        List<(string NormalizedPath, string Attribute, Keyframe<float>[] Keys)>? smrFloatCurves = null;
        if (clip.m_FloatCurves is { Length: > 0 } floatCurves)
        {
            for (int i = 0; i < floatCurves.Length; i++)
            {
                var curve = floatCurves[i];
                if (curve is not { classID: ClassIDType.SkinnedMeshRenderer, attribute: { } attribute, curve.m_Curve: { Length: > 0 } keys })
                {
                    continue;
                }

                smrFloatCurves ??= new List<(string, string, Keyframe<float>[])>();
                smrFloatCurves.Add((MeshPreviewSkeletonBuilder.NormalizeAnimationPath(curve.path), attribute, keys));
            }
        }

        var dense = innerClip?.m_DenseClip;
        bool hasDense = dense != null && dense.m_FrameCount > 0 && dense.m_CurveCount > 0 && dense.m_SampleArray is { Length: > 0 };
        float denseSampleRate = hasDense && dense!.m_SampleRate > 0f && float.IsFinite(dense.m_SampleRate)
            ? dense.m_SampleRate
            : 30f;

        var constant = innerClip?.m_ConstantClip;
        bool hasConstant = constant?.data is { Length: > 0 };
        long constStart = streamCount + denseCount;
        long constEnd = hasConstant ? constStart + constant!.data.Length : constStart;
        float constantStopTime = muscleClip?.m_StopTime is float s && float.IsFinite(s) && s > 1e-6f ? s : 0.0f;
        int constantPasses = constantStopTime > 1e-6f ? 2 : 1;

        List<(int Index, AnimationScalarTrack Track)>? matchedDense = null;
        List<(int Index, AnimationScalarTrack Track)>? matchedConst = null;

        void ApplyToPart(Scene3DBlendShapes bs, string normPath, uint pathHash, bool strictPathMatch)
        {
            if (smrBindings != null)
            {
                if (streamedEval != null && singleCurveEvalCache != null)
                {
                    for (int i = 0; i < smrBindings.Count; i++)
                    {
                        var b = smrBindings[i];
                        if (b.Slot >= streamLimit)
                        {
                            break;
                        }

                        if (strictPathMatch && pathHash != 0 && b.PathHash != pathHash)
                        {
                            continue;
                        }

                        var track = bs.FindTrack(b.AttributeHash);
                        if (track == null)
                        {
                            continue;
                        }

                        if (!singleCurveEvalCache.TryGetValue(b.Slot, out var cached))
                        {
                            if (!streamedEval.TryGetCurveKeys(b.Slot, out var scalarKeys) || scalarKeys.Count == 0)
                            {
                                continue;
                            }

                            var singleEval = streamedEval.CreateSingleCurveEvaluator(b.Slot);
                            if (singleEval == null)
                            {
                                continue;
                            }

                            cached = (scalarKeys[^1].Time, singleEval);
                            singleCurveEvalCache[b.Slot] = cached;
                        }

                        track.SetCurve(cached.EndTime, cached.Evaluator);
                    }
                }

                if (hasDense)
                {
                    matchedDense?.Clear();
                    for (int i = 0; i < smrBindings.Count; i++)
                    {
                        var b = smrBindings[i];
                        if (b.Slot < streamCount)
                        {
                            continue;
                        }

                        if (b.Slot >= constStart)
                        {
                            break;
                        }

                        if (strictPathMatch && pathHash != 0 && b.PathHash != pathHash)
                        {
                            continue;
                        }

                        var track = bs.FindTrack(b.AttributeHash);
                        if (track != null)
                        {
                            matchedDense ??= new List<(int, AnimationScalarTrack)>();
                            matchedDense.Add(((int)(b.Slot - streamCount), track));
                        }
                    }

                    if (matchedDense is { Count: > 0 })
                    {
                        var samples = dense!.m_SampleArray;
                        var curveCountLong = (long)dense.m_CurveCount;
                        for (int frameIndex = 0; frameIndex < dense.m_FrameCount; frameIndex++)
                        {
                            float time = dense.m_BeginTime + frameIndex / denseSampleRate;
                            int frameOffset = (int)(frameIndex * curveCountLong);
                            for (int m = 0; m < matchedDense.Count; m++)
                            {
                                int sampleIndex = frameOffset + matchedDense[m].Index;
                                if ((uint)sampleIndex < (uint)samples.Length)
                                {
                                    matchedDense[m].Track.AddSample(time, samples[sampleIndex]);
                                }
                            }
                        }
                    }
                }

                if (hasConstant)
                {
                    matchedConst?.Clear();
                    for (int i = 0; i < smrBindings.Count; i++)
                    {
                        var b = smrBindings[i];
                        if (b.Slot < constStart)
                        {
                            continue;
                        }

                        if (b.Slot >= constEnd)
                        {
                            break;
                        }

                        if (strictPathMatch && pathHash != 0 && b.PathHash != pathHash)
                        {
                            continue;
                        }

                        var track = bs.FindTrack(b.AttributeHash);
                        if (track != null)
                        {
                            matchedConst ??= new List<(int, AnimationScalarTrack)>();
                            matchedConst.Add(((int)(b.Slot - constStart), track));
                        }
                    }

                    if (matchedConst is { Count: > 0 })
                    {
                        var constData = constant!.data;
                        for (int pass = 0; pass < constantPasses; pass++)
                        {
                            float time = pass == 0 ? 0.0f : constantStopTime;
                            for (int m = 0; m < matchedConst.Count; m++)
                            {
                                int constIdx = matchedConst[m].Index;
                                if ((uint)constIdx < (uint)constData.Length)
                                {
                                    matchedConst[m].Track.AddSample(time, constData[constIdx]);
                                }
                            }
                        }
                    }
                }
            }

            if (smrFloatCurves != null)
            {
                for (int i = 0; i < smrFloatCurves.Count; i++)
                {
                    var fc = smrFloatCurves[i];
                    if (strictPathMatch && !string.IsNullOrEmpty(normPath)
                        && !string.Equals(fc.NormalizedPath, normPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bs.FindTrack(fc.Attribute)?.SetKeyframes(fc.Keys);
                }
            }
        }

        for (int i = 0; i < activeParts.Count; i++)
        {
            var (partIndex, bs, normPath, pathHash) = activeParts[i];
            if (!string.IsNullOrEmpty(normPath))
            {
                ApplyToPart(bs, normPath, pathHash, strictPathMatch: true);
                if (!bs.HasAnimatedWeights)
                {
                    ApplyToPart(bs, normPath, pathHash, strictPathMatch: false);
                }
            }
            else
            {
                ApplyToPart(bs, normPath, pathHash, strictPathMatch: false);
            }

            results[partIndex] = bs.HasAnimatedWeights || bs.HasBaseWeights ? bs : null;
        }

        return results;
    }

    public AnimationScalarTrack? FindTrack(string attribute) => attribute.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase)
        && _channels.TryGetValue(NormalizeName(attribute), out var channel) ? channel.Track : null;

    public AnimationScalarTrack? FindTrack(uint attributeHash) =>
        _channelNamesByHash.TryGetValue(attributeHash, out var name) ? FindTrack(name) : null;

    public void Apply(float time, float[] positions, float[]? normals)
    {
        int vertexCount = positions.Length / 3;
        for (int c = 0; c < _orderedChannels.Count; c++)
        {
            var channel = _orderedChannels[c];
            float weight = channel.Track.HasSamples ? channel.Track.Sample(time) : channel.BaseWeight;
            ApplyChannelWeight(channel.Frames, weight, vertexCount, positions, normals);
        }
    }

    public void ApplyWeights(IReadOnlyList<float> weights, float[] positions, float[]? normals)
    {
        int vertexCount = positions.Length / 3;
        int count = Math.Min(_orderedChannels.Count, weights.Count);
        for (int c = 0; c < count; c++)
        {
            ApplyChannelWeight(_orderedChannels[c].Frames, weights[c], vertexCount, positions, normals);
        }
    }

    public void ApplyAtTimeToVector3(
        float time,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals)
    {
        int vertexCount = positions.Length;
        for (int c = 0; c < _orderedChannels.Count; c++)
        {
            var channel = _orderedChannels[c];
            float weight = channel.Track.HasSamples ? channel.Track.Sample(time) : channel.BaseWeight;
            ApplyChannelWeightVector3(channel.Frames, weight, vertexCount, positions, normals);
        }
    }

    private void ApplyChannelWeight(ShapeFrame[] frames, float weight, int vertexCount, float[] positions, float[]? normals)
    {
        if (!float.IsFinite(weight))
        {
            return;
        }

        if (weight == 0f || frames.Length == 1)
        {
            int zeroIndex = Array.FindIndex(frames, static frame => frame.Weight == 0f);
            if (zeroIndex >= 0)
            {
                ApplyFrame(frames[zeroIndex].Shape, 1f, vertexCount, positions, normals);
            }
            return;
        }

        int upper = 1;
        while (upper < frames.Length - 1 && frames[upper].Weight < weight)
        {
            upper++;
        }

        var from = frames[upper - 1];
        var to = frames[upper];
        float span = to.Weight - from.Weight;
        if (MathF.Abs(span) < 1e-7f)
        {
            ApplyFrame(to.Shape, 1f, vertexCount, positions, normals);
            return;
        }

        float factor = (weight - from.Weight) / span;
        ApplyFrame(from.Shape, 1f - factor, vertexCount, positions, normals);
        ApplyFrame(to.Shape, factor, vertexCount, positions, normals);
    }

    private void ApplyFrame(MeshBlendShape? shape, float factor, int vertexCount, float[] positions, float[]? normals)
    {
        if (shape == null || factor == 0f)
        {
            return;
        }

        uint end = shape.firstVertex + shape.vertexCount;
        for (uint i = shape.firstVertex; i < end; i++)
        {
            var delta = _vertices[i];
            if (delta.index >= (uint)vertexCount)
            {
                continue;
            }

            int offset = (int)delta.index * 3;
            positions[offset] += delta.vertex.X * factor;
            positions[offset + 1] += delta.vertex.Y * factor;
            positions[offset + 2] += delta.vertex.Z * factor;
            if (normals != null && shape.hasNormals)
            {
                normals[offset] += delta.normal.X * factor;
                normals[offset + 1] += delta.normal.Y * factor;
                normals[offset + 2] += delta.normal.Z * factor;
            }
        }
    }

    private void ApplyChannelWeightVector3(
        ShapeFrame[] frames,
        float weight,
        int vertexCount,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals)
    {
        if (!float.IsFinite(weight))
        {
            return;
        }

        if (weight == 0f || frames.Length == 1)
        {
            int zeroIndex = Array.FindIndex(frames, static frame => frame.Weight == 0f);
            if (zeroIndex >= 0)
            {
                ApplyFrameVector3(frames[zeroIndex].Shape, 1f, vertexCount, positions, normals);
            }
            return;
        }

        int upper = 1;
        while (upper < frames.Length - 1 && frames[upper].Weight < weight)
        {
            upper++;
        }

        var from = frames[upper - 1];
        var to = frames[upper];
        float span = to.Weight - from.Weight;
        if (MathF.Abs(span) < 1e-7f)
        {
            ApplyFrameVector3(to.Shape, 1f, vertexCount, positions, normals);
            return;
        }

        float factor = (weight - from.Weight) / span;
        ApplyFrameVector3(from.Shape, 1f - factor, vertexCount, positions, normals);
        ApplyFrameVector3(to.Shape, factor, vertexCount, positions, normals);
    }

    private void ApplyFrameVector3(
        MeshBlendShape? shape,
        float factor,
        int vertexCount,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals)
    {
        if (shape == null || factor == 0f)
        {
            return;
        }

        uint end = shape.firstVertex + shape.vertexCount;
        for (uint i = shape.firstVertex; i < end; i++)
        {
            var delta = _vertices[i];
            if (delta.index >= (uint)vertexCount)
            {
                continue;
            }

            int idx = (int)delta.index;
            var pos = positions[idx];
            positions[idx] = new global::OpenTK.Mathematics.Vector3(
                pos.X + delta.vertex.X * factor,
                pos.Y + delta.vertex.Y * factor,
                pos.Z + delta.vertex.Z * factor);

            if (normals != null && shape.hasNormals && idx < normals.Length)
            {
                var n = normals[idx];
                normals[idx] = new global::OpenTK.Mathematics.Vector3(
                    n.X + delta.normal.X * factor,
                    n.Y + delta.normal.Y * factor,
                    n.Z + delta.normal.Z * factor);
            }
        }
    }

    private static string NormalizeName(string name) => name.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase)
        ? name[PropertyPrefix.Length..]
        : name;
}

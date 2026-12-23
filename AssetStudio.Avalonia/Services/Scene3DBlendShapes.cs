#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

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

    private readonly uint[] _deltaVertexIndices;
    private readonly float[] _deltaPos;
    private readonly float[]? _deltaNorm;
    private readonly float[]? _deltaTan;
    private readonly Dictionary<string, Channel> _channels;
    private readonly List<Channel> _orderedChannels;
    private readonly List<Scene3DBlendShapeChannelInfo> _channelInfos;
    private readonly Dictionary<uint, string> _channelNamesByHash;
    private readonly bool _hasBaseWeights;
    private readonly bool _hasTangents;
    private bool _hasAnimatedWeights;
    private float _endTime;
    private bool _hasExposedMutableTrack;

    private sealed record Channel(
        string DisplayName,
        float BaseWeight,
        ShapeFrame[] Frames,
        int ZeroFrameIndex,
        AnimationScalarTrack Track);

    private readonly record struct ShapeFrame(
        float Weight,
        uint FirstVertex,
        uint VertexCount,
        bool HasNormals,
        bool HasTangents);

    private ref struct DirtyVertexTracker
    {
        private Span<ulong> _bits;
        private ulong[]? _rentedBits;
        private Span<int> _sparseIndices;
        private int _sparseCount;
        private int _minWord;
        private int _maxWord;
        private bool _overflowed;
        private bool _enabled;

        public DirtyVertexTracker(Span<ulong> inlineBits, Span<int> inlineSparse, int vertexCount, bool enabled)
        {
            _enabled = enabled && vertexCount > 0;
            _rentedBits = null;
            _sparseIndices = inlineSparse;
            _sparseCount = 0;
            _minWord = int.MaxValue;
            _maxWord = -1;
            _overflowed = false;

            if (!_enabled)
            {
                _bits = Span<ulong>.Empty;
                return;
            }

            int wordCount = (vertexCount + 63) >> 6;
            if (wordCount <= inlineBits.Length)
            {
                _bits = inlineBits.Slice(0, wordCount);
                _bits.Clear();
            }
            else
            {
                _rentedBits = ArrayPool<ulong>.Shared.Rent(wordCount);
                Array.Clear(_rentedBits, 0, wordCount);
                _bits = _rentedBits.AsSpan(0, wordCount);
            }
        }

        public readonly bool HasAny => _maxWord >= 0;
        public readonly bool IsSparse => !_overflowed;
        public readonly ReadOnlySpan<int> SparseIndices => _sparseIndices.Slice(0, _sparseCount);
        public readonly ReadOnlySpan<ulong> Bits => _bits;
        public readonly int MinWord => _minWord;
        public readonly int MaxWord => _maxWord;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Mark(int vertexIndex)
        {
            if (!_enabled)
            {
                return;
            }

            int word = vertexIndex >> 6;
            ulong mask = 1UL << (vertexIndex & 63);
            if ((_bits[word] & mask) != 0)
            {
                return;
            }

            _bits[word] |= mask;
            if (word < _minWord) _minWord = word;
            if (word > _maxWord) _maxWord = word;

            if (!_overflowed)
            {
                if (_sparseCount < _sparseIndices.Length)
                {
                    _sparseIndices[_sparseCount++] = vertexIndex;
                }
                else
                {
                    _overflowed = true;
                }
            }
        }

        public void Dispose()
        {
            if (_rentedBits != null)
            {
                ArrayPool<ulong>.Shared.Return(_rentedBits);
                _rentedBits = null;
            }
        }
    }

    private Scene3DBlendShapes(
        Mesh mesh,
        uint[] deltaVertexIndices,
        float[] deltaPos,
        float[]? deltaNorm,
        float[]? deltaTan,
        Dictionary<string, Channel> channels,
        List<Channel> orderedChannels,
        List<Scene3DBlendShapeChannelInfo> channelInfos)
    {
        _deltaVertexIndices = deltaVertexIndices;
        _deltaPos = deltaPos;
        _deltaNorm = deltaNorm;
        _deltaTan = deltaTan;
        _channels = channels;
        _orderedChannels = orderedChannels;
        _channelInfos = channelInfos;
        _channelNamesByHash = new Dictionary<uint, string>();
        AssetExportHelper.CollectMorphChannelNames(mesh, _channelNamesByHash);

        bool hasBase = false;
        bool hasTangents = false;
        for (int c = 0; c < orderedChannels.Count; c++)
        {
            var ch = orderedChannels[c];
            if (ch.BaseWeight != 0f)
            {
                hasBase = true;
            }

            if (!hasTangents)
            {
                var frames = ch.Frames;
                for (int f = 0; f < frames.Length; f++)
                {
                    if (frames[f].HasTangents && frames[f].VertexCount > 0)
                    {
                        hasTangents = true;
                        break;
                    }
                }
            }
        }

        _hasBaseWeights = hasBase;
        _hasTangents = hasTangents;
        RefreshTrackMetadata();
    }

    public int ChannelCount => _orderedChannels.Count;
    public IReadOnlyList<Scene3DBlendShapeChannelInfo> Channels => _channelInfos;

    public bool HasAnimatedWeights
    {
        get
        {
            if (_hasExposedMutableTrack)
            {
                for (int i = 0; i < _orderedChannels.Count; i++)
                {
                    if (_orderedChannels[i].Track.HasSamples)
                    {
                        return true;
                    }
                }

                return false;
            }

            return _hasAnimatedWeights;
        }
    }

    public bool HasBaseWeights => _hasBaseWeights;
    public bool HasTangents => _hasTangents;

    public float EndTime
    {
        get
        {
            if (_hasExposedMutableTrack)
            {
                float maxEnd = 0f;
                for (int i = 0; i < _orderedChannels.Count; i++)
                {
                    float end = _orderedChannels[i].Track.EndTime;
                    if (end > maxEnd)
                    {
                        maxEnd = end;
                    }
                }

                return maxEnd;
            }

            return _endTime;
        }
    }

    private void RefreshTrackMetadata()
    {
        bool hasAnimated = false;
        float maxEnd = 0f;
        for (int i = 0; i < _orderedChannels.Count; i++)
        {
            var track = _orderedChannels[i].Track;
            if (track.HasSamples)
            {
                hasAnimated = true;
            }

            float end = track.EndTime;
            if (end > maxEnd)
            {
                maxEnd = end;
            }
        }

        _hasAnimatedWeights = hasAnimated;
        _endTime = maxEnd;
    }

    public long EstimateMemoryBytes()
    {
        long bytes = 128L;
        bytes += 24L + (long)_deltaVertexIndices.Length * sizeof(uint);
        bytes += 24L + (long)_deltaPos.Length * sizeof(float);
        if (_deltaNorm != null)
        {
            bytes += 24L + (long)_deltaNorm.Length * sizeof(float);
        }

        if (_deltaTan != null)
        {
            bytes += 24L + (long)_deltaTan.Length * sizeof(float);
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

        var sourceVertices = shapes.vertices;
        var channels = new Dictionary<string, Channel>(StringComparer.Ordinal);
        var orderedChannels = new List<Channel>(shapes.channels.Length);
        var channelInfos = new List<Scene3DBlendShapeChannelInfo>(shapes.channels.Length);
        int frameLimit = Math.Min(shapes.fullWeights.Length, shapes.shapes.Length);

        int totalDeltas = 0;
        bool anyHasNormals = false;
        bool anyHasTangents = false;

        for (int i = 0; i < shapes.channels.Length; i++)
        {
            var channel = shapes.channels[i];
            int first = channel.frameIndex;
            int count = channel.frameCount;
            if (string.IsNullOrEmpty(channel.name) || first < 0 || count <= 0 || count > frameLimit - first)
            {
                continue;
            }

            var normalized = NormalizeName(channel.name);
            if (channels.ContainsKey(normalized))
            {
                continue;
            }

            var frames = new List<ShapeFrame>(count + 1);
            int channelDeltas = 0;
            bool channelHasNormals = false;
            bool channelHasTangents = false;

            for (int f = first; f < first + count; f++)
            {
                float weight = shapes.fullWeights[f];
                var shape = shapes.shapes[f];
                if (!float.IsFinite(weight) || (ulong)shape.firstVertex + shape.vertexCount > (ulong)sourceVertices.Length
                    || (frames.Count > 0 && frames[^1].Weight >= weight))
                {
                    break;
                }

                frames.Add(new ShapeFrame(weight, shape.firstVertex, shape.vertexCount, shape.hasNormals, shape.hasTangents));
                if (shape.vertexCount > 0)
                {
                    channelDeltas += checked((int)shape.vertexCount);
                    if (shape.hasNormals) channelHasNormals = true;
                    if (shape.hasTangents) channelHasTangents = true;
                }
            }

            if (frames.Count != count)
            {
                continue;
            }

            int zeroIndex = -1;
            for (int z = 0; z < frames.Count; z++)
            {
                if (frames[z].Weight >= 0f)
                {
                    zeroIndex = z;
                    break;
                }
            }

            if (zeroIndex < 0)
            {
                zeroIndex = frames.Count;
                frames.Add(new ShapeFrame(0f, 0u, 0u, false, false));
            }
            else if (frames[zeroIndex].Weight != 0f)
            {
                frames.Insert(zeroIndex, new ShapeFrame(0f, 0u, 0u, false, false));
            }

            float baseWeight = weights != null && i < weights.Length && float.IsFinite(weights[i]) ? weights[i] : 0f;
            var frameArray = frames.ToArray();
            var created = new Channel(channel.name, baseWeight, frameArray, zeroIndex, new AnimationScalarTrack());
            if (channels.TryAdd(normalized, created))
            {
                float minWeight = Math.Min(0f, frameArray[0].Weight);
                float maxWeight = Math.Max(100f, frameArray[^1].Weight);
                channelInfos.Add(new Scene3DBlendShapeChannelInfo(orderedChannels.Count, channel.name, baseWeight, minWeight, maxWeight));
                orderedChannels.Add(created);
                totalDeltas = checked(totalDeltas + channelDeltas);
                anyHasNormals |= channelHasNormals;
                anyHasTangents |= channelHasTangents;
            }
        }

        if (orderedChannels.Count == 0)
        {
            return null;
        }

        var deltaVertexIndices = totalDeltas > 0 ? new uint[totalDeltas] : Array.Empty<uint>();
        var deltaPos = totalDeltas > 0 ? new float[checked(totalDeltas * 3)] : Array.Empty<float>();
        var deltaNorm = totalDeltas > 0 && anyHasNormals ? new float[checked(totalDeltas * 3)] : null;
        var deltaTan = totalDeltas > 0 && anyHasTangents ? new float[checked(totalDeltas * 3)] : null;

        int writeVertex = 0;
        for (int c = 0; c < orderedChannels.Count; c++)
        {
            var frames = orderedChannels[c].Frames;
            for (int f = 0; f < frames.Length; f++)
            {
                var frame = frames[f];
                if (frame.VertexCount == 0)
                {
                    continue;
                }

                uint srcStart = frame.FirstVertex;
                uint count = frame.VertexCount;
                int dstStart = writeVertex;
                for (uint j = 0; j < count; j++)
                {
                    var delta = sourceVertices[srcStart + j];
                    int dst = dstStart + (int)j;
                    int dst3 = dst * 3;
                    deltaVertexIndices[dst] = delta.index;
                    deltaPos[dst3] = delta.vertex.X;
                    deltaPos[dst3 + 1] = delta.vertex.Y;
                    deltaPos[dst3 + 2] = delta.vertex.Z;
                    if (deltaNorm != null && frame.HasNormals)
                    {
                        deltaNorm[dst3] = delta.normal.X;
                        deltaNorm[dst3 + 1] = delta.normal.Y;
                        deltaNorm[dst3 + 2] = delta.normal.Z;
                    }
                    if (deltaTan != null && frame.HasTangents)
                    {
                        deltaTan[dst3] = delta.tangent.X;
                        deltaTan[dst3 + 1] = delta.tangent.Y;
                        deltaTan[dst3 + 2] = delta.tangent.Z;
                    }
                }

                frames[f] = frame with { FirstVertex = (uint)dstStart };
                writeVertex += (int)count;
            }
        }

        return new Scene3DBlendShapes(mesh, deltaVertexIndices, deltaPos, deltaNorm, deltaTan, channels, orderedChannels, channelInfos);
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

        return ExtractFromClipBatch(clip, [(mesh, baseWeights, rendererPath)])[0];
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

        var unionAttrHashes = new HashSet<uint>();
        for (int i = 0; i < activeParts.Count; i++)
        {
            var bs = activeParts[i].BlendShapes;
            foreach (var attrHash in bs._channelNamesByHash.Keys)
            {
                if (bs.FindTrackCore(attrHash) != null)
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

                        var track = bs.FindTrackCore(b.AttributeHash);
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

                        var track = bs.FindTrackCore(b.AttributeHash);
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

                        var track = bs.FindTrackCore(b.AttributeHash);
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

                    bs.FindTrackCore(fc.Attribute)?.SetKeyframes(fc.Keys);
                }
            }
        }

        for (int i = 0; i < activeParts.Count; i++)
        {
            var (partIndex, bs, normPath, pathHash) = activeParts[i];
            if (!string.IsNullOrEmpty(normPath))
            {
                ApplyToPart(bs, normPath, pathHash, strictPathMatch: true);
                bs.RefreshTrackMetadata();
                if (!bs._hasAnimatedWeights)
                {
                    ApplyToPart(bs, normPath, pathHash, strictPathMatch: false);
                    bs.RefreshTrackMetadata();
                }
            }
            else
            {
                ApplyToPart(bs, normPath, pathHash, strictPathMatch: false);
                bs.RefreshTrackMetadata();
            }

            results[partIndex] = bs._hasAnimatedWeights || bs._hasBaseWeights ? bs : null;
        }

        return results;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AnimationScalarTrack? FindTrackCore(string attribute) =>
        attribute.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase)
        && _channels.TryGetValue(NormalizeName(attribute), out var channel)
            ? channel.Track
            : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AnimationScalarTrack? FindTrackCore(uint attributeHash) =>
        _channelNamesByHash.TryGetValue(attributeHash, out var name) ? FindTrackCore(name) : null;

    public AnimationScalarTrack? FindTrack(string attribute)
    {
        var track = FindTrackCore(attribute);
        if (track != null)
        {
            _hasExposedMutableTrack = true;
        }

        return track;
    }

    public AnimationScalarTrack? FindTrack(uint attributeHash)
    {
        var track = FindTrackCore(attributeHash);
        if (track != null)
        {
            _hasExposedMutableTrack = true;
        }

        return track;
    }

    public void Apply(float time, float[] positions, float[]? normals) =>
        Apply(time, positions, normals, tangents: null, reorthogonalizeTangents: false);

    public void Apply(
        float time,
        float[] positions,
        float[]? normals,
        float[]? tangents,
        bool reorthogonalizeTangents = true,
        bool forceScalar = false)
    {
        int vertexCount = positions.Length / 3;
        bool trackDirty = tangents != null && reorthogonalizeTangents;
        Span<ulong> inlineBits = trackDirty ? stackalloc ulong[64] : Span<ulong>.Empty;
        Span<int> inlineSparse = trackDirty ? stackalloc int[256] : Span<int>.Empty;
        var tracker = new DirtyVertexTracker(inlineBits, inlineSparse, vertexCount, trackDirty);

        try
        {
            bool anyDeformed = false;
            bool anyNormalOrTangentDeformed = false;
            for (int c = 0; c < _orderedChannels.Count; c++)
            {
                var channel = _orderedChannels[c];
                float weight = channel.Track.HasSamples ? channel.Track.Sample(time) : channel.BaseWeight;
                if (ApplyChannelWeight(channel, weight, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar))
                {
                    anyDeformed = true;
                }
            }

            if (anyDeformed && tangents != null && reorthogonalizeTangents && anyNormalOrTangentDeformed && tracker.HasAny)
            {
                ReorthogonalizeDirtyTangents(normals, tangents, vertexCount, in tracker);
            }
        }
        finally
        {
            tracker.Dispose();
        }
    }

    public void ApplyWeights(IReadOnlyList<float> weights, float[] positions, float[]? normals) =>
        ApplyWeights(weights, positions, normals, tangents: null, reorthogonalizeTangents: false);

    public void ApplyWeights(
        IReadOnlyList<float> weights,
        float[] positions,
        float[]? normals,
        float[]? tangents,
        bool reorthogonalizeTangents = true,
        bool forceScalar = false)
    {
        int vertexCount = positions.Length / 3;
        int count = Math.Min(_orderedChannels.Count, weights.Count);
        bool trackDirty = tangents != null && reorthogonalizeTangents;
        Span<ulong> inlineBits = trackDirty ? stackalloc ulong[64] : Span<ulong>.Empty;
        Span<int> inlineSparse = trackDirty ? stackalloc int[256] : Span<int>.Empty;
        var tracker = new DirtyVertexTracker(inlineBits, inlineSparse, vertexCount, trackDirty);

        try
        {
            bool anyDeformed = false;
            bool anyNormalOrTangentDeformed = false;
            for (int c = 0; c < count; c++)
            {
                if (ApplyChannelWeight(_orderedChannels[c], weights[c], vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar))
                {
                    anyDeformed = true;
                }
            }

            if (anyDeformed && tangents != null && reorthogonalizeTangents && anyNormalOrTangentDeformed && tracker.HasAny)
            {
                ReorthogonalizeDirtyTangents(normals, tangents, vertexCount, in tracker);
            }
        }
        finally
        {
            tracker.Dispose();
        }
    }

    public void ApplyAtTimeToVector3(
        float time,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals) =>
        ApplyAtTimeToVector3(time, positions, normals, tangents: null, reorthogonalizeTangents: false);

    public void ApplyAtTimeToVector3(
        float time,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals,
        global::OpenTK.Mathematics.Vector4[]? tangents,
        bool reorthogonalizeTangents = true,
        bool forceScalar = false)
    {
        int vertexCount = positions.Length;
        bool trackDirty = tangents != null && reorthogonalizeTangents;
        Span<ulong> inlineBits = trackDirty ? stackalloc ulong[64] : Span<ulong>.Empty;
        Span<int> inlineSparse = trackDirty ? stackalloc int[256] : Span<int>.Empty;
        var tracker = new DirtyVertexTracker(inlineBits, inlineSparse, vertexCount, trackDirty);

        try
        {
            bool anyDeformed = false;
            bool anyNormalOrTangentDeformed = false;
            for (int c = 0; c < _orderedChannels.Count; c++)
            {
                var channel = _orderedChannels[c];
                float weight = channel.Track.HasSamples ? channel.Track.Sample(time) : channel.BaseWeight;
                if (ApplyChannelWeightVector3(channel, weight, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar))
                {
                    anyDeformed = true;
                }
            }

            if (anyDeformed && tangents != null && reorthogonalizeTangents && anyNormalOrTangentDeformed && tracker.HasAny)
            {
                ReorthogonalizeDirtyTangents(normals, tangents, in tracker);
            }
        }
        finally
        {
            tracker.Dispose();
        }
    }

    public static void ReorthogonalizeTangents(
        float[]? normals,
        float[] tangents,
        int vertexCount,
        bool forceScalar = false)
    {
        int count = Math.Min(vertexCount, tangents.Length / 4);
        bool hasNormals = normals != null && normals.Length >= count * 3;
        int i = 0;

        if (!forceScalar && hasNormals && Vector256.IsHardwareAccelerated && count >= 8)
        {
            var minN = Vector256.Create(1e-12f);
            var minT = Vector256.Create(1e-10f);
            var one = Vector256.Create(1f);
            var negOne = Vector256.Create(-1f);
            var zero = Vector256<float>.Zero;
            var posInf = Vector256.Create(float.PositiveInfinity);

            Span<float> sNx = stackalloc float[8];
            Span<float> sNy = stackalloc float[8];
            Span<float> sNz = stackalloc float[8];
            Span<float> sTx = stackalloc float[8];
            Span<float> sTy = stackalloc float[8];
            Span<float> sTz = stackalloc float[8];
            Span<float> sTw = stackalloc float[8];

            for (; i + 7 < count; i += 8)
            {
                for (int k = 0; k < 8; k++)
                {
                    int nOff = (i + k) * 3;
                    int tOff = (i + k) * 4;
                    sNx[k] = normals![nOff];
                    sNy[k] = normals[nOff + 1];
                    sNz[k] = normals[nOff + 2];
                    sTx[k] = tangents[tOff];
                    sTy[k] = tangents[tOff + 1];
                    sTz[k] = tangents[tOff + 2];
                    sTw[k] = tangents[tOff + 3];
                }

                var vNx = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sNx));
                var vNy = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sNy));
                var vNz = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sNz));
                var vTx = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sTx));
                var vTy = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sTy));
                var vTz = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sTz));
                var vTw = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(sTw));

                var nLenSq = vNx * vNx + vNy * vNy + vNz * vNz;
                var nValid = Vector256.GreaterThan(nLenSq, minN) & Vector256.LessThan(Vector256.Abs(nLenSq), posInf);
                var tFinite = Vector256.LessThan(Vector256.Abs(vTx), posInf)
                    & Vector256.LessThan(Vector256.Abs(vTy), posInf)
                    & Vector256.LessThan(Vector256.Abs(vTz), posInf);

                if (Vector256.ExtractMostSignificantBits(nValid & tFinite) == 0xFFu)
                {
                    var invN = one / Vector256.Sqrt(nLenSq);
                    vNx *= invN;
                    vNy *= invN;
                    vNz *= invN;

                    var dot = vNx * vTx + vNy * vTy + vTz * vNz;
                    vTx -= vNx * dot;
                    vTy -= vNy * dot;
                    vTz -= vNz * dot;

                    var tLenSq = vTx * vTx + vTy * vTy + vTz * vTz;
                    var tValid = Vector256.GreaterThan(tLenSq, minT) & Vector256.LessThan(Vector256.Abs(tLenSq), posInf);
                    if (Vector256.ExtractMostSignificantBits(tValid) == 0xFFu)
                    {
                        var invT = one / Vector256.Sqrt(tLenSq);
                        vTx *= invT;
                        vTy *= invT;
                        vTz *= invT;

                        var negMask = Vector256.LessThan(vTw, zero) & Vector256.LessThan(Vector256.Abs(vTw), posInf);
                        var vHanded = Vector256.ConditionalSelect(negMask, negOne, one);

                        vNx.StoreUnsafe(ref MemoryMarshal.GetReference(sNx));
                        vNy.StoreUnsafe(ref MemoryMarshal.GetReference(sNy));
                        vNz.StoreUnsafe(ref MemoryMarshal.GetReference(sNz));
                        vTx.StoreUnsafe(ref MemoryMarshal.GetReference(sTx));
                        vTy.StoreUnsafe(ref MemoryMarshal.GetReference(sTy));
                        vTz.StoreUnsafe(ref MemoryMarshal.GetReference(sTz));
                        vHanded.StoreUnsafe(ref MemoryMarshal.GetReference(sTw));

                        for (int k = 0; k < 8; k++)
                        {
                            int nOff = (i + k) * 3;
                            int tOff = (i + k) * 4;
                            normals![nOff] = sNx[k];
                            normals[nOff + 1] = sNy[k];
                            normals[nOff + 2] = sNz[k];
                            tangents[tOff] = sTx[k];
                            tangents[tOff + 1] = sTy[k];
                            tangents[tOff + 2] = sTz[k];
                            tangents[tOff + 3] = sTw[k];
                        }
                        continue;
                    }
                }

                for (int k = 0; k < 8; k++)
                {
                    ReorthogonalizeTangentAt(normals, tangents, hasNormals, i + k);
                }
            }
        }
        else if (!forceScalar && hasNormals && Vector128.IsHardwareAccelerated && count >= 4)
        {
            var minN = Vector128.Create(1e-12f);
            var minT = Vector128.Create(1e-10f);
            var one = Vector128.Create(1f);
            var negOne = Vector128.Create(-1f);
            var zero = Vector128<float>.Zero;
            var posInf = Vector128.Create(float.PositiveInfinity);

            Span<float> sNx = stackalloc float[4];
            Span<float> sNy = stackalloc float[4];
            Span<float> sNz = stackalloc float[4];
            Span<float> sTx = stackalloc float[4];
            Span<float> sTy = stackalloc float[4];
            Span<float> sTz = stackalloc float[4];
            Span<float> sTw = stackalloc float[4];

            for (; i + 3 < count; i += 4)
            {
                for (int k = 0; k < 4; k++)
                {
                    int nOff = (i + k) * 3;
                    int tOff = (i + k) * 4;
                    sNx[k] = normals![nOff];
                    sNy[k] = normals[nOff + 1];
                    sNz[k] = normals[nOff + 2];
                    sTx[k] = tangents[tOff];
                    sTy[k] = tangents[tOff + 1];
                    sTz[k] = tangents[tOff + 2];
                    sTw[k] = tangents[tOff + 3];
                }

                var vNx = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sNx));
                var vNy = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sNy));
                var vNz = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sNz));
                var vTx = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTx));
                var vTy = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTy));
                var vTz = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTz));
                var vTw = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTw));

                var nLenSq = vNx * vNx + vNy * vNy + vNz * vNz;
                var nValid = Vector128.GreaterThan(nLenSq, minN) & Vector128.LessThan(Vector128.Abs(nLenSq), posInf);
                var tFinite = Vector128.LessThan(Vector128.Abs(vTx), posInf)
                    & Vector128.LessThan(Vector128.Abs(vTy), posInf)
                    & Vector128.LessThan(Vector128.Abs(vTz), posInf);

                if (Vector128.ExtractMostSignificantBits(nValid & tFinite) == 0xFu)
                {
                    var invN = one / Vector128.Sqrt(nLenSq);
                    vNx *= invN;
                    vNy *= invN;
                    vNz *= invN;

                    var dot = vNx * vTx + vNy * vTy + vTz * vNz;
                    vTx -= vNx * dot;
                    vTy -= vNy * dot;
                    vTz -= vNz * dot;

                    var tLenSq = vTx * vTx + vTy * vTy + vTz * vTz;
                    var tValid = Vector128.GreaterThan(tLenSq, minT) & Vector128.LessThan(Vector128.Abs(tLenSq), posInf);
                    if (Vector128.ExtractMostSignificantBits(tValid) == 0xFu)
                    {
                        var invT = one / Vector128.Sqrt(tLenSq);
                        vTx *= invT;
                        vTy *= invT;
                        vTz *= invT;

                        var negMask = Vector128.LessThan(vTw, zero) & Vector128.LessThan(Vector128.Abs(vTw), posInf);
                        var vHanded = Vector128.ConditionalSelect(negMask, negOne, one);

                        vNx.StoreUnsafe(ref MemoryMarshal.GetReference(sNx));
                        vNy.StoreUnsafe(ref MemoryMarshal.GetReference(sNy));
                        vNz.StoreUnsafe(ref MemoryMarshal.GetReference(sNz));
                        vTx.StoreUnsafe(ref MemoryMarshal.GetReference(sTx));
                        vTy.StoreUnsafe(ref MemoryMarshal.GetReference(sTy));
                        vTz.StoreUnsafe(ref MemoryMarshal.GetReference(sTz));
                        vHanded.StoreUnsafe(ref MemoryMarshal.GetReference(sTw));

                        for (int k = 0; k < 4; k++)
                        {
                            int nOff = (i + k) * 3;
                            int tOff = (i + k) * 4;
                            normals![nOff] = sNx[k];
                            normals[nOff + 1] = sNy[k];
                            normals[nOff + 2] = sNz[k];
                            tangents[tOff] = sTx[k];
                            tangents[tOff + 1] = sTy[k];
                            tangents[tOff + 2] = sTz[k];
                            tangents[tOff + 3] = sTw[k];
                        }
                        continue;
                    }
                }

                for (int k = 0; k < 4; k++)
                {
                    ReorthogonalizeTangentAt(normals, tangents, hasNormals, i + k);
                }
            }
        }

        for (; i < count; i++)
        {
            ReorthogonalizeTangentAt(normals, tangents, hasNormals, i);
        }
    }

    private static void ReorthogonalizeDirtyTangents(
        float[]? normals,
        float[] tangents,
        int vertexCount,
        in DirtyVertexTracker tracker)
    {
        int count = Math.Min(vertexCount, tangents.Length / 4);
        bool hasNormals = normals != null && normals.Length >= count * 3;
        if (tracker.IsSparse)
        {
            var indices = tracker.SparseIndices;
            for (int k = 0; k < indices.Length; k++)
            {
                int idx = indices[k];
                if ((uint)idx < (uint)count)
                {
                    ReorthogonalizeTangentAt(normals, tangents, hasNormals, idx);
                }
            }
            return;
        }

        var bits = tracker.Bits;
        int minWord = tracker.MinWord;
        int maxWord = Math.Min(tracker.MaxWord, bits.Length - 1);
        for (int w = minWord; w <= maxWord; w++)
        {
            ulong word = bits[w];
            int baseIdx = w << 6;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                int idx = baseIdx + bit;
                if (idx >= count)
                {
                    return;
                }

                ReorthogonalizeTangentAt(normals, tangents, hasNormals, idx);
                word &= word - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReorthogonalizeTangentAt(float[]? normals, float[] tangents, bool hasNormals, int i)
    {
        int tOff = i * 4;
        float tx = tangents[tOff];
        float ty = tangents[tOff + 1];
        float tz = tangents[tOff + 2];
        float tw = tangents[tOff + 3];
        float handedness = float.IsFinite(tw) && tw < 0f ? -1f : 1f;

        if (!float.IsFinite(tx) || !float.IsFinite(ty) || !float.IsFinite(tz))
        {
            tx = 1f;
            ty = 0f;
            tz = 0f;
        }

        if (hasNormals)
        {
            int nOff = i * 3;
            float nx = normals![nOff];
            float ny = normals[nOff + 1];
            float nz = normals[nOff + 2];
            float nLenSq = nx * nx + ny * ny + nz * nz;
            if (float.IsFinite(nLenSq) && nLenSq > 1e-12f)
            {
                float invN = 1f / MathF.Sqrt(nLenSq);
                nx *= invN;
                ny *= invN;
                nz *= invN;
                normals[nOff] = nx;
                normals[nOff + 1] = ny;
                normals[nOff + 2] = nz;

                float dot = nx * tx + ny * ty + nz * tz;
                tx -= nx * dot;
                ty -= ny * dot;
                tz -= nz * dot;

                float tLenSq = tx * tx + ty * ty + tz * tz;
                if (tLenSq > 1e-10f)
                {
                    float invT = 1f / MathF.Sqrt(tLenSq);
                    tangents[tOff] = tx * invT;
                    tangents[tOff + 1] = ty * invT;
                    tangents[tOff + 2] = tz * invT;
                    tangents[tOff + 3] = handedness;
                    return;
                }

                BuildFallbackOrthogonalTangent(nx, ny, nz, out tx, out ty, out tz);
                tangents[tOff] = tx;
                tangents[tOff + 1] = ty;
                tangents[tOff + 2] = tz;
                tangents[tOff + 3] = handedness;
                return;
            }
        }

        float lenSq = tx * tx + ty * ty + tz * tz;
        if (lenSq > 1e-10f)
        {
            float inv = 1f / MathF.Sqrt(lenSq);
            tangents[tOff] = tx * inv;
            tangents[tOff + 1] = ty * inv;
            tangents[tOff + 2] = tz * inv;
        }
        else
        {
            tangents[tOff] = 1f;
            tangents[tOff + 1] = 0f;
            tangents[tOff + 2] = 0f;
        }
        tangents[tOff + 3] = handedness;
    }

    public static void ReorthogonalizeTangents(
        global::OpenTK.Mathematics.Vector3[]? normals,
        global::OpenTK.Mathematics.Vector4[] tangents,
        bool forceScalar = false)
    {
        bool hasNormals = normals != null && normals.Length >= tangents.Length;
        int i = 0;

        if (!forceScalar && hasNormals && Vector128.IsHardwareAccelerated && tangents.Length >= 4)
        {
            var minN = Vector128.Create(1e-12f);
            var minT = Vector128.Create(1e-10f);
            var one = Vector128.Create(1f);
            var negOne = Vector128.Create(-1f);
            var zero = Vector128<float>.Zero;
            var posInf = Vector128.Create(float.PositiveInfinity);

            Span<float> sNx = stackalloc float[4];
            Span<float> sNy = stackalloc float[4];
            Span<float> sNz = stackalloc float[4];
            Span<float> sTx = stackalloc float[4];
            Span<float> sTy = stackalloc float[4];
            Span<float> sTz = stackalloc float[4];
            Span<float> sTw = stackalloc float[4];

            for (; i + 3 < tangents.Length; i += 4)
            {
                for (int k = 0; k < 4; k++)
                {
                    var n = normals![i + k];
                    var t = tangents[i + k];
                    sNx[k] = n.X;
                    sNy[k] = n.Y;
                    sNz[k] = n.Z;
                    sTx[k] = t.X;
                    sTy[k] = t.Y;
                    sTz[k] = t.Z;
                    sTw[k] = t.W;
                }

                var vNx = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sNx));
                var vNy = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sNy));
                var vNz = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sNz));
                var vTx = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTx));
                var vTy = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTy));
                var vTz = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTz));
                var vTw = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(sTw));

                var nLenSq = vNx * vNx + vNy * vNy + vNz * vNz;
                var nValid = Vector128.GreaterThan(nLenSq, minN) & Vector128.LessThan(Vector128.Abs(nLenSq), posInf);
                var tFinite = Vector128.LessThan(Vector128.Abs(vTx), posInf)
                    & Vector128.LessThan(Vector128.Abs(vTy), posInf)
                    & Vector128.LessThan(Vector128.Abs(vTz), posInf);

                if (Vector128.ExtractMostSignificantBits(nValid & tFinite) == 0xFu)
                {
                    var invN = one / Vector128.Sqrt(nLenSq);
                    vNx *= invN;
                    vNy *= invN;
                    vNz *= invN;

                    var dot = vNx * vTx + vNy * vTy + vTz * vNz;
                    vTx -= vNx * dot;
                    vTy -= vNy * dot;
                    vTz -= vNz * dot;

                    var tLenSq = vTx * vTx + vTy * vTy + vTz * vTz;
                    var tValid = Vector128.GreaterThan(tLenSq, minT) & Vector128.LessThan(Vector128.Abs(tLenSq), posInf);
                    if (Vector128.ExtractMostSignificantBits(tValid) == 0xFu)
                    {
                        var invT = one / Vector128.Sqrt(tLenSq);
                        vTx *= invT;
                        vTy *= invT;
                        vTz *= invT;

                        var negMask = Vector128.LessThan(vTw, zero) & Vector128.LessThan(Vector128.Abs(vTw), posInf);
                        var vHanded = Vector128.ConditionalSelect(negMask, negOne, one);

                        vNx.StoreUnsafe(ref MemoryMarshal.GetReference(sNx));
                        vNy.StoreUnsafe(ref MemoryMarshal.GetReference(sNy));
                        vNz.StoreUnsafe(ref MemoryMarshal.GetReference(sNz));
                        vTx.StoreUnsafe(ref MemoryMarshal.GetReference(sTx));
                        vTy.StoreUnsafe(ref MemoryMarshal.GetReference(sTy));
                        vTz.StoreUnsafe(ref MemoryMarshal.GetReference(sTz));
                        vHanded.StoreUnsafe(ref MemoryMarshal.GetReference(sTw));

                        for (int k = 0; k < 4; k++)
                        {
                            normals![i + k] = new global::OpenTK.Mathematics.Vector3(sNx[k], sNy[k], sNz[k]);
                            tangents[i + k] = new global::OpenTK.Mathematics.Vector4(sTx[k], sTy[k], sTz[k], sTw[k]);
                        }
                        continue;
                    }
                }

                for (int k = 0; k < 4; k++)
                {
                    ReorthogonalizeTangentVector3At(normals, tangents, hasNormals, i + k);
                }
            }
        }

        for (; i < tangents.Length; i++)
        {
            ReorthogonalizeTangentVector3At(normals, tangents, hasNormals, i);
        }
    }

    private static void ReorthogonalizeDirtyTangents(
        global::OpenTK.Mathematics.Vector3[]? normals,
        global::OpenTK.Mathematics.Vector4[] tangents,
        in DirtyVertexTracker tracker)
    {
        bool hasNormals = normals != null && normals.Length >= tangents.Length;
        if (tracker.IsSparse)
        {
            var indices = tracker.SparseIndices;
            for (int k = 0; k < indices.Length; k++)
            {
                int idx = indices[k];
                if ((uint)idx < (uint)tangents.Length)
                {
                    ReorthogonalizeTangentVector3At(normals, tangents, hasNormals, idx);
                }
            }
            return;
        }

        var bits = tracker.Bits;
        int minWord = tracker.MinWord;
        int maxWord = Math.Min(tracker.MaxWord, bits.Length - 1);
        for (int w = minWord; w <= maxWord; w++)
        {
            ulong word = bits[w];
            int baseIdx = w << 6;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                int idx = baseIdx + bit;
                if (idx >= tangents.Length)
                {
                    return;
                }

                ReorthogonalizeTangentVector3At(normals, tangents, hasNormals, idx);
                word &= word - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReorthogonalizeTangentVector3At(
        global::OpenTK.Mathematics.Vector3[]? normals,
        global::OpenTK.Mathematics.Vector4[] tangents,
        bool hasNormals,
        int i)
    {
        var t = tangents[i];
        float handedness = float.IsFinite(t.W) && t.W < 0f ? -1f : 1f;
        float tx = float.IsFinite(t.X) ? t.X : 1f;
        float ty = float.IsFinite(t.Y) ? t.Y : 0f;
        float tz = float.IsFinite(t.Z) ? t.Z : 0f;

        if (hasNormals)
        {
            var n = normals![i];
            float nLenSq = n.X * n.X + n.Y * n.Y + n.Z * n.Z;
            if (float.IsFinite(nLenSq) && nLenSq > 1e-12f)
            {
                float invN = 1f / MathF.Sqrt(nLenSq);
                float nx = n.X * invN;
                float ny = n.Y * invN;
                float nz = n.Z * invN;
                normals[i] = new global::OpenTK.Mathematics.Vector3(nx, ny, nz);

                float dot = nx * tx + ny * ty + nz * tz;
                tx -= nx * dot;
                ty -= ny * dot;
                tz -= nz * dot;

                float tLenSq = tx * tx + ty * ty + tz * tz;
                if (tLenSq > 1e-10f)
                {
                    float invT = 1f / MathF.Sqrt(tLenSq);
                    tangents[i] = new global::OpenTK.Mathematics.Vector4(tx * invT, ty * invT, tz * invT, handedness);
                    return;
                }

                BuildFallbackOrthogonalTangent(nx, ny, nz, out tx, out ty, out tz);
                tangents[i] = new global::OpenTK.Mathematics.Vector4(tx, ty, tz, handedness);
                return;
            }
        }

        float lenSq = tx * tx + ty * ty + tz * tz;
        if (lenSq > 1e-10f)
        {
            float inv = 1f / MathF.Sqrt(lenSq);
            tangents[i] = new global::OpenTK.Mathematics.Vector4(tx * inv, ty * inv, tz * inv, handedness);
        }
        else
        {
            tangents[i] = new global::OpenTK.Mathematics.Vector4(1f, 0f, 0f, handedness);
        }
    }

    internal static void BuildFallbackOrthogonalTangent(float nx, float ny, float nz, out float tx, out float ty, out float tz)
    {
        float ax = MathF.Abs(nx) < 0.9f ? 1f : 0f;
        float ay = MathF.Abs(nx) < 0.9f ? 0f : 1f;
        const float az = 0f;
        // cross(axis, n)
        tx = ay * nz - az * ny;
        ty = az * nx - ax * nz;
        tz = ax * ny - ay * nx;
        float lenSq = tx * tx + ty * ty + tz * tz;
        if (lenSq > 1e-12f)
        {
            float inv = 1f / MathF.Sqrt(lenSq);
            tx *= inv;
            ty *= inv;
            tz *= inv;
        }
        else
        {
            tx = 1f;
            ty = 0f;
            tz = 0f;
        }
    }

    private bool ApplyChannelWeight(
        Channel channel,
        float weight,
        int vertexCount,
        float[] positions,
        float[]? normals,
        float[]? tangents,
        ref DirtyVertexTracker tracker,
        ref bool anyNormalOrTangentDeformed,
        bool forceScalar)
    {
        if (!float.IsFinite(weight))
        {
            return false;
        }

        var frames = channel.Frames;
        if (weight == 0f || frames.Length == 1)
        {
            int zeroIndex = channel.ZeroFrameIndex;
            if (zeroIndex >= 0 && zeroIndex < frames.Length)
            {
                return ApplyFrame(in frames[zeroIndex], 1f, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
            }
            return false;
        }

        int upper = 1;
        while (upper < frames.Length - 1 && frames[upper].Weight < weight)
        {
            upper++;
        }

        ref readonly var from = ref frames[upper - 1];
        ref readonly var to = ref frames[upper];
        float span = to.Weight - from.Weight;
        if (MathF.Abs(span) < 1e-7f)
        {
            return ApplyFrame(in to, 1f, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
        }

        float factor = (weight - from.Weight) / span;
        float invFactor = 1f - factor;
        if (!float.IsFinite(factor) || !float.IsFinite(invFactor))
        {
            return false;
        }

        bool a = ApplyFrame(in from, invFactor, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
        bool b = ApplyFrame(in to, factor, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
        return a || b;
    }

    private bool ApplyFrame(
        in ShapeFrame shape,
        float factor,
        int vertexCount,
        float[] positions,
        float[]? normals,
        float[]? tangents,
        ref DirtyVertexTracker tracker,
        ref bool anyNormalOrTangentDeformed,
        bool forceScalar)
    {
        if (shape.VertexCount == 0 || factor == 0f || !float.IsFinite(factor))
        {
            return false;
        }

        bool applyNormals = normals != null && _deltaNorm != null && shape.HasNormals;
        bool applyTangents = tangents != null && _deltaTan != null && shape.HasTangents;
        int normalCapacity = normals != null ? normals.Length / 3 : 0;
        int tangentCapacity = tangents != null ? tangents.Length / 4 : 0;
        bool markDirty = applyNormals || applyTangents;
        if (markDirty)
        {
            anyNormalOrTangentDeformed = true;
        }

        uint start = shape.FirstVertex;
        uint end = start + shape.VertexCount;

        if (!forceScalar && Vector128.IsHardwareAccelerated)
        {
            var vFactor = Vector128.Create(factor);
            ref uint idxRef = ref MemoryMarshal.GetArrayDataReference(_deltaVertexIndices);
            ref float dPosRef = ref MemoryMarshal.GetArrayDataReference(_deltaPos);
            ref float posRef = ref MemoryMarshal.GetArrayDataReference(positions);

            if (!applyNormals && !applyTangents)
            {
                for (uint i = start; i < end; i++)
                {
                    uint vIdx = Unsafe.Add(ref idxRef, (nint)i);
                    if (vIdx >= (uint)vertexCount)
                    {
                        continue;
                    }

                    int dOff = (int)i * 3;
                    int pOff = (int)vIdx * 3;
                    var delta = Vector128.Create(
                        Unsafe.Add(ref dPosRef, dOff),
                        Unsafe.Add(ref dPosRef, dOff + 1),
                        Unsafe.Add(ref dPosRef, dOff + 2),
                        0f);
                    var scaled = Fma.IsSupported
                        ? Fma.MultiplyAdd(delta, vFactor, Vector128.Create(Unsafe.Add(ref posRef, pOff), Unsafe.Add(ref posRef, pOff + 1), Unsafe.Add(ref posRef, pOff + 2), 0f))
                        : Vector128.Create(Unsafe.Add(ref posRef, pOff), Unsafe.Add(ref posRef, pOff + 1), Unsafe.Add(ref posRef, pOff + 2), 0f) + delta * vFactor;
                    Unsafe.Add(ref posRef, pOff) = scaled.GetElement(0);
                    Unsafe.Add(ref posRef, pOff + 1) = scaled.GetElement(1);
                    Unsafe.Add(ref posRef, pOff + 2) = scaled.GetElement(2);
                }

                return true;
            }

            ref float dNormRef = ref applyNormals ? ref MemoryMarshal.GetArrayDataReference(_deltaNorm!) : ref dPosRef;
            ref float normRef = ref applyNormals ? ref MemoryMarshal.GetArrayDataReference(normals!) : ref posRef;
            ref float dTanRef = ref applyTangents ? ref MemoryMarshal.GetArrayDataReference(_deltaTan!) : ref dPosRef;
            ref float tanRef = ref applyTangents ? ref MemoryMarshal.GetArrayDataReference(tangents!) : ref posRef;

            for (uint i = start; i < end; i++)
            {
                uint vIdx = Unsafe.Add(ref idxRef, (nint)i);
                if (vIdx >= (uint)vertexCount)
                {
                    continue;
                }

                int dOff = (int)i * 3;
                int pOff = (int)vIdx * 3;
                var dp = Vector128.Create(Unsafe.Add(ref dPosRef, dOff), Unsafe.Add(ref dPosRef, dOff + 1), Unsafe.Add(ref dPosRef, dOff + 2), 0f);
                var sp = Fma.IsSupported
                    ? Fma.MultiplyAdd(dp, vFactor, Vector128.Create(Unsafe.Add(ref posRef, pOff), Unsafe.Add(ref posRef, pOff + 1), Unsafe.Add(ref posRef, pOff + 2), 0f))
                    : Vector128.Create(Unsafe.Add(ref posRef, pOff), Unsafe.Add(ref posRef, pOff + 1), Unsafe.Add(ref posRef, pOff + 2), 0f) + dp * vFactor;
                Unsafe.Add(ref posRef, pOff) = sp.GetElement(0);
                Unsafe.Add(ref posRef, pOff + 1) = sp.GetElement(1);
                Unsafe.Add(ref posRef, pOff + 2) = sp.GetElement(2);

                if (applyNormals && (int)vIdx < normalCapacity)
                {
                    var dn = Vector128.Create(Unsafe.Add(ref dNormRef, dOff), Unsafe.Add(ref dNormRef, dOff + 1), Unsafe.Add(ref dNormRef, dOff + 2), 0f);
                    var sn = Fma.IsSupported
                        ? Fma.MultiplyAdd(dn, vFactor, Vector128.Create(Unsafe.Add(ref normRef, pOff), Unsafe.Add(ref normRef, pOff + 1), Unsafe.Add(ref normRef, pOff + 2), 0f))
                        : Vector128.Create(Unsafe.Add(ref normRef, pOff), Unsafe.Add(ref normRef, pOff + 1), Unsafe.Add(ref normRef, pOff + 2), 0f) + dn * vFactor;
                    Unsafe.Add(ref normRef, pOff) = sn.GetElement(0);
                    Unsafe.Add(ref normRef, pOff + 1) = sn.GetElement(1);
                    Unsafe.Add(ref normRef, pOff + 2) = sn.GetElement(2);
                }

                if (applyTangents && (int)vIdx < tangentCapacity)
                {
                    int tOff = (int)vIdx * 4;
                    var dt = Vector128.Create(Unsafe.Add(ref dTanRef, dOff), Unsafe.Add(ref dTanRef, dOff + 1), Unsafe.Add(ref dTanRef, dOff + 2), 0f);
                    var curT = Vector128.Create(Unsafe.Add(ref tanRef, tOff), Unsafe.Add(ref tanRef, tOff + 1), Unsafe.Add(ref tanRef, tOff + 2), 0f);
                    var st = Fma.IsSupported ? Fma.MultiplyAdd(dt, vFactor, curT) : curT + dt * vFactor;
                    Unsafe.Add(ref tanRef, tOff) = st.GetElement(0);
                    Unsafe.Add(ref tanRef, tOff + 1) = st.GetElement(1);
                    Unsafe.Add(ref tanRef, tOff + 2) = st.GetElement(2);
                }

                tracker.Mark((int)vIdx);
            }

            return true;
        }

        for (uint i = start; i < end; i++)
        {
            uint vIdx = _deltaVertexIndices[i];
            if (vIdx >= (uint)vertexCount)
            {
                continue;
            }

            int dOff = (int)i * 3;
            int offset = (int)vIdx * 3;
            positions[offset] += _deltaPos[dOff] * factor;
            positions[offset + 1] += _deltaPos[dOff + 1] * factor;
            positions[offset + 2] += _deltaPos[dOff + 2] * factor;
            if (applyNormals && (int)vIdx < normalCapacity)
            {
                normals![offset] += _deltaNorm![dOff] * factor;
                normals[offset + 1] += _deltaNorm[dOff + 1] * factor;
                normals[offset + 2] += _deltaNorm[dOff + 2] * factor;
            }
            if (applyTangents && (int)vIdx < tangentCapacity)
            {
                int tOffset = (int)vIdx * 4;
                tangents![tOffset] += _deltaTan![dOff] * factor;
                tangents[tOffset + 1] += _deltaTan[dOff + 1] * factor;
                tangents[tOffset + 2] += _deltaTan[dOff + 2] * factor;
            }
            if (markDirty)
            {
                tracker.Mark((int)vIdx);
            }
        }

        return true;
    }

    private bool ApplyChannelWeightVector3(
        Channel channel,
        float weight,
        int vertexCount,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals,
        global::OpenTK.Mathematics.Vector4[]? tangents,
        ref DirtyVertexTracker tracker,
        ref bool anyNormalOrTangentDeformed,
        bool forceScalar)
    {
        if (!float.IsFinite(weight))
        {
            return false;
        }

        var frames = channel.Frames;
        if (weight == 0f || frames.Length == 1)
        {
            int zeroIndex = channel.ZeroFrameIndex;
            if (zeroIndex >= 0 && zeroIndex < frames.Length)
            {
                return ApplyFrameVector3(in frames[zeroIndex], 1f, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
            }
            return false;
        }

        int upper = 1;
        while (upper < frames.Length - 1 && frames[upper].Weight < weight)
        {
            upper++;
        }

        ref readonly var from = ref frames[upper - 1];
        ref readonly var to = ref frames[upper];
        float span = to.Weight - from.Weight;
        if (MathF.Abs(span) < 1e-7f)
        {
            return ApplyFrameVector3(in to, 1f, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
        }

        float factor = (weight - from.Weight) / span;
        float invFactor = 1f - factor;
        if (!float.IsFinite(factor) || !float.IsFinite(invFactor))
        {
            return false;
        }

        bool a = ApplyFrameVector3(in from, invFactor, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
        bool b = ApplyFrameVector3(in to, factor, vertexCount, positions, normals, tangents, ref tracker, ref anyNormalOrTangentDeformed, forceScalar);
        return a || b;
    }

    private bool ApplyFrameVector3(
        in ShapeFrame shape,
        float factor,
        int vertexCount,
        global::OpenTK.Mathematics.Vector3[] positions,
        global::OpenTK.Mathematics.Vector3[]? normals,
        global::OpenTK.Mathematics.Vector4[]? tangents,
        ref DirtyVertexTracker tracker,
        ref bool anyNormalOrTangentDeformed,
        bool forceScalar)
    {
        if (shape.VertexCount == 0 || factor == 0f || !float.IsFinite(factor))
        {
            return false;
        }

        bool applyNormals = normals != null && _deltaNorm != null && shape.HasNormals;
        bool applyTangents = tangents != null && _deltaTan != null && shape.HasTangents;
        bool markDirty = applyNormals || applyTangents;
        if (markDirty)
        {
            anyNormalOrTangentDeformed = true;
        }

        uint start = shape.FirstVertex;
        uint end = start + shape.VertexCount;

        if (!forceScalar && Vector128.IsHardwareAccelerated)
        {
            var vFactor = Vector128.Create(factor);
            ref uint idxRef = ref MemoryMarshal.GetArrayDataReference(_deltaVertexIndices);
            ref float dPosRef = ref MemoryMarshal.GetArrayDataReference(_deltaPos);
            ref float dNormRef = ref applyNormals ? ref MemoryMarshal.GetArrayDataReference(_deltaNorm!) : ref dPosRef;
            ref float dTanRef = ref applyTangents ? ref MemoryMarshal.GetArrayDataReference(_deltaTan!) : ref dPosRef;

            for (uint i = start; i < end; i++)
            {
                uint vIdx = Unsafe.Add(ref idxRef, (nint)i);
                if (vIdx >= (uint)vertexCount)
                {
                    continue;
                }

                int idx = (int)vIdx;
                int dOff = (int)i * 3;
                var pos = positions[idx];
                var dp = Vector128.Create(Unsafe.Add(ref dPosRef, dOff), Unsafe.Add(ref dPosRef, dOff + 1), Unsafe.Add(ref dPosRef, dOff + 2), 0f);
                var sp = Fma.IsSupported
                    ? Fma.MultiplyAdd(dp, vFactor, Vector128.Create(pos.X, pos.Y, pos.Z, 0f))
                    : Vector128.Create(pos.X, pos.Y, pos.Z, 0f) + dp * vFactor;
                positions[idx] = new global::OpenTK.Mathematics.Vector3(sp.GetElement(0), sp.GetElement(1), sp.GetElement(2));

                if (applyNormals && idx < normals!.Length)
                {
                    var n = normals[idx];
                    var dn = Vector128.Create(Unsafe.Add(ref dNormRef, dOff), Unsafe.Add(ref dNormRef, dOff + 1), Unsafe.Add(ref dNormRef, dOff + 2), 0f);
                    var sn = Fma.IsSupported
                        ? Fma.MultiplyAdd(dn, vFactor, Vector128.Create(n.X, n.Y, n.Z, 0f))
                        : Vector128.Create(n.X, n.Y, n.Z, 0f) + dn * vFactor;
                    normals[idx] = new global::OpenTK.Mathematics.Vector3(sn.GetElement(0), sn.GetElement(1), sn.GetElement(2));
                }

                if (applyTangents && idx < tangents!.Length)
                {
                    var t = tangents[idx];
                    var dt = Vector128.Create(Unsafe.Add(ref dTanRef, dOff), Unsafe.Add(ref dTanRef, dOff + 1), Unsafe.Add(ref dTanRef, dOff + 2), 0f);
                    var curT = Vector128.Create(t.X, t.Y, t.Z, 0f);
                    var st = Fma.IsSupported ? Fma.MultiplyAdd(dt, vFactor, curT) : curT + dt * vFactor;
                    tangents[idx] = new global::OpenTK.Mathematics.Vector4(st.GetElement(0), st.GetElement(1), st.GetElement(2), t.W);
                }

                if (markDirty)
                {
                    tracker.Mark(idx);
                }
            }

            return true;
        }

        for (uint i = start; i < end; i++)
        {
            uint vIdx = _deltaVertexIndices[i];
            if (vIdx >= (uint)vertexCount)
            {
                continue;
            }

            int idx = (int)vIdx;
            int dOff = (int)i * 3;
            var pos = positions[idx];
            positions[idx] = new global::OpenTK.Mathematics.Vector3(
                pos.X + _deltaPos[dOff] * factor,
                pos.Y + _deltaPos[dOff + 1] * factor,
                pos.Z + _deltaPos[dOff + 2] * factor);

            if (applyNormals && idx < normals!.Length)
            {
                var n = normals[idx];
                normals[idx] = new global::OpenTK.Mathematics.Vector3(
                    n.X + _deltaNorm![dOff] * factor,
                    n.Y + _deltaNorm[dOff + 1] * factor,
                    n.Z + _deltaNorm[dOff + 2] * factor);
            }

            if (applyTangents && idx < tangents!.Length)
            {
                var t = tangents[idx];
                tangents[idx] = new global::OpenTK.Mathematics.Vector4(
                    t.X + _deltaTan![dOff] * factor,
                    t.Y + _deltaTan[dOff + 1] * factor,
                    t.Z + _deltaTan[dOff + 2] * factor,
                    t.W);
            }

            if (markDirty)
            {
                tracker.Mark(idx);
            }
        }

        return true;
    }

    private static string NormalizeName(string name) => name.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase)
        ? name[PropertyPrefix.Length..]
        : name;
}

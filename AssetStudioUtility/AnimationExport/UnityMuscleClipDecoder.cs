using System;
using System.Collections.Generic;

namespace AssetStudio.AnimationExport;

// All three storage layouts address one contiguous binding table. Streamed frames carry
// sparse global slot indices while dense and constant samples use their section offsets.
internal sealed class UnityMuscleClipDecoder
{
    private readonly ClipMuscleConstant muscle;
    private readonly AnimationClipBindingConstant.BindingLookupTable lookup;
    private readonly UnityClipBindings bindings;
    private readonly float denseRate;
    private readonly float start;
    private readonly float stop;
    private readonly int constantPasses;
    private readonly uint streamCount;
    private readonly uint denseCount;
    private Clip Source => muscle.m_Clip;

    internal UnityMuscleClipDecoder(AnimationClip clip, ClipMuscleConstant muscle,
        Dictionary<uint, string> bonePaths, Dictionary<uint, string> morphChannels)
    {
        this.muscle = muscle;
        var table = clip.m_ClipBindingConstant ?? Source.ConvertValueArrayToGenericBinding();
        lookup = table.BuildBindingLookup();
        bindings = new UnityClipBindings(clip, lookup.BindingCount, bonePaths, morphChannels);
        streamCount = Source.m_StreamedClip?.curveCount ?? 0;
        denseCount = Source.m_DenseClip?.m_CurveCount ?? 0;
        float rate = Source.m_DenseClip?.m_SampleRate ?? 0f;
        denseRate = rate > 0f && float.IsFinite(rate)
            ? rate
            : (clip.m_SampleRate > 0f && float.IsFinite(clip.m_SampleRate) ? clip.m_SampleRate : 30f);
        start = float.IsFinite(muscle.m_StartTime) && muscle.m_StartTime > 0f ? muscle.m_StartTime : 0f;
        stop = float.IsFinite(muscle.m_StopTime) && muscle.m_StopTime > start ? muscle.m_StopTime : start;
        constantPasses = stop > start + 1e-6f ? 2 : 1;
    }

    internal void AppendTo(UnityAnimationCurves curves)
    {
        var stream = Source.m_StreamedClip;
        int frameCount = 0;
        if (stream?.TryValidateFrameLayout(out frameCount) == true && frameCount >= 3)
            DecodeStreamed(stream, frameCount);
        DecodeDense();
        DecodeConstants();

        // Preserve first-encounter ordering. Extra humanoid channels follow every generic binding.
        if (bindings.FindUnboundSlots(muscle.m_IndexArray) is { } slots)
        {
            var indexed = new IndexedChannels(bindings, slots);
            if (stream != null && streamCount > 0 && frameCount >= 3)
                DecodeStreamed(stream, frameCount, indexed);
            DecodeIndexedDense(indexed);
            DecodeIndexedConstants(indexed);
        }
        bindings.AppendTo(curves);
    }

    private void DecodeDense()
    {
        var dense = Source.m_DenseClip;
        if (dense?.m_SampleArray is not { Length: > 0 } sampleArray || denseCount == 0 || dense.m_FrameCount <= 0)
            return;
        for (int frame = 0; frame < dense.m_FrameCount; frame++)
        {
            long frameOffset = (long)frame * denseCount;
            if (frameOffset >= sampleArray.Length)
                break;
            float time = dense.m_BeginTime + frame / denseRate;
            var samples = new Samples(sampleArray, (int)frameOffset);
            for (long i = 0; i < denseCount;)
            {
                long slot = (long)streamCount + i;
                if (slot > int.MaxValue || i > int.MaxValue)
                    break;
                int step = AppendSample(samples, (int)i, (int)slot, time);
                if (step <= 0)
                    break;
                i += step;
            }
        }
    }

    private void DecodeConstants()
    {
        if (Source.m_ConstantClip?.data is not { Length: > 0 } data)
            return;
        var samples = new Samples(data, 0);
        long baseSlot = (long)streamCount + denseCount;
        for (int pass = 0; pass < constantPasses; pass++)
        {
            float time = pass == 0 ? start : stop;
            for (int i = 0; i < data.Length;)
            {
                long slot = baseSlot + i;
                if (slot > int.MaxValue)
                    break;
                int step = AppendSample(samples, i, (int)slot, time);
                if (step <= 0)
                    break;
                i += step;
            }
        }
    }

    private void DecodeStreamed(StreamedClip stream, int frameCount, IndexedChannels? indexed = null)
    {
        var slopes = new StreamSlopes();
        int position = 0;
        stream.TryReadNextFrame(ref position, out _);
        for (int frame = 1; frame < frameCount - 1; frame++)
        {
            stream.TryReadNextFrame(ref position, out var header);
            var samples = new Samples(stream.data, header);
            if (indexed == null)
            {
                for (int i = 0; i < header.KeyCount;)
                    i += AppendSample(samples, i, samples.Slot(i), header.Time, slopes);
                continue;
            }

            float time = header.Time < 0f ? 0f : header.Time;
            for (int i = 0; i < header.KeyCount; i++)
            {
                int slot = samples.Slot(i);
                if (indexed.ByIndex.TryGetValue(slot, out var targets) && float.IsFinite(samples[i]))
                    indexed.Add(targets, slopes.Read(samples, i, slot, time));
            }
        }
    }

    private int AppendSample(Samples samples, int index, int slot, float time, StreamSlopes? slopes = null)
    {
        int id = lookup.FindBindingIndex(slot);
        if (id < 0)
            return 1;
        var binding = lookup.GetBinding(id);
        if (binding.typeID == ClassIDType.Transform)
        {
            int width = lookup.GetWidth(id);
            if (width == 3)
            {
                var keys = bindings.Vector(id, binding);
                if (samples.Contains(index + 2))
                    keys.Add(new ClipKey<Vector3>(time, new Vector3(samples[index], samples[index + 1], samples[index + 2])));
            }
            else if (width == 4)
            {
                var keys = bindings.Rotation(id, binding);
                if (samples.Contains(index + 3))
                    keys.Add(new ClipKey<Quaternion>(time,
                        new Quaternion(samples[index], samples[index + 1], samples[index + 2], samples[index + 3])));
            }
            else
            {
                bindings.RegisterTransform(binding.path);
            }
            return width;
        }

        bool visibility = binding.typeID == ClassIDType.GameObject && binding.attribute == UnityClipBindings.IsActive;
        if (visibility || binding.typeID is ClassIDType.SkinnedMeshRenderer or ClassIDType.Animator)
        {
            var keys = bindings.Float(id, binding, slot);
            if (samples.Contains(index))
            {
                if (slopes != null && binding.typeID == ClassIDType.Animator)
                    keys.Add(slopes.Read(samples, index, slot, time));
                else
                {
                    float value = samples[index];
                    if (visibility)
                        value = value >= 0.5f ? 1f : 0f;
                    keys.Add(new ClipKey<float>(time, value));
                }
            }
        }
        return 1;
    }

    private void DecodeIndexedDense(IndexedChannels channels)
    {
        var dense = Source.m_DenseClip;
        if (dense?.m_SampleArray == null || denseCount == 0 || dense.m_FrameCount <= 0)
            return;
        long denseEnd = (long)streamCount + denseCount;
        foreach (var (index, targets) in channels.ByIndex)
        {
            if (index < streamCount || index >= denseEnd)
                continue;
            long local = index - streamCount;
            for (int frame = 0; frame < dense.m_FrameCount; frame++)
            {
                long sample = (long)frame * denseCount + local;
                if (sample < 0 || sample >= dense.m_SampleArray.Length)
                    continue;
                float time = dense.m_BeginTime + frame / denseRate;
                channels.Add(targets, new ClipKey<float>(time < 0f ? 0f : time, dense.m_SampleArray[sample]));
            }
        }
    }

    private void DecodeIndexedConstants(IndexedChannels channels)
    {
        if (Source.m_ConstantClip?.data is not { Length: > 0 } data)
            return;
        long constantBase = (long)streamCount + denseCount;
        foreach (var (index, targets) in channels.ByIndex)
        {
            long local = index - constantBase;
            if (local < 0 || local >= data.Length)
                continue;
            for (int pass = 0; pass < constantPasses; pass++)
                channels.Add(targets, new ClipKey<float>(pass == 0 ? start : stop, data[local]));
        }
    }

    private sealed class IndexedChannels(UnityClipBindings bindings, Dictionary<int, List<int>> slots)
    {
        internal Dictionary<int, List<int>> ByIndex { get; } = slots;
        private readonly Dictionary<int, List<ClipKey<float>>> keys = new(slots.Count);

        internal void Add(List<int> targets, ClipKey<float> key)
        {
            foreach (int slot in targets)
            {
                if (!keys.TryGetValue(slot, out var list))
                    keys.Add(slot, list = bindings.IndexedTrack(slot));
                list.Add(key);
            }
        }
    }

    // A view over existing storage. A streamed key consists of its slot, three cubic
    // coefficients and the value. Restrict reads to the current frame, excluding sentinels.
    private readonly ref struct Samples
    {
        private readonly ReadOnlySpan<uint> stream;
        private readonly ReadOnlySpan<float> data;
        private readonly int offset;

        internal Samples(uint[] raw, StreamedClip.StreamedFrameHeader header) =>
            stream = raw.AsSpan(header.KeyOffset, header.KeyCount * 5);

        internal Samples(float[] data, int offset)
        {
            ArgumentNullException.ThrowIfNull(data);
            this.data = data;
            this.offset = offset;
        }

        internal int Slot(int index) => unchecked((int)stream[index * 5]);
        internal float Coefficient(int index, int component) =>
            BitConverter.UInt32BitsToSingle(stream[index * 5 + 1 + component]);

        internal bool Contains(int index) => index >= 0 && (stream.IsEmpty
            ? (long)offset + index < data.Length
            : index < stream.Length / 5);

        internal float this[int index] => stream.IsEmpty ? data[offset + index] : Coefficient(index, 3);
    }

    private sealed class StreamSlopes
    {
        private Dictionary<int, (float Time, float C0, float C1, float OutSlope, float Value)>? previous;

        internal ClipKey<float> Read(Samples samples, int index, int slot, float time)
        {
            previous ??= [];
            float value = samples[index];
            float outSlope = samples.Coefficient(index, 2);
            if (float.IsNaN(outSlope))
                outSlope = 0f;
            float inSlope = 0f;
            if (previous.TryGetValue(slot, out var prev))
            {
                float slope = StreamedClip.CalculateNextInSlope(prev.C0, prev.C1, prev.OutSlope, prev.Value,
                    time - prev.Time, value);
                inSlope = float.IsNaN(slope) ? 0f : slope;
            }
            previous[slot] = (time, samples.Coefficient(index, 0), samples.Coefficient(index, 1), outSlope, value);
            return new ClipKey<float>(time, value, inSlope, outSlope);
        }
    }
}

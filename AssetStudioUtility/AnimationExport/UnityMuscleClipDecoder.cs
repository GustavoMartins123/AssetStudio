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
    private readonly bool isLegacy92;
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
        isLegacy92 = AnimationClipHumanoidSlots.IsLegacy92MuscleClip(clip);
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
        var candidateStreamSlots = BuildCandidateStreamSlots();
        List<(int Slot, ClipKey<float> Key)>? bufferedIndexedStreamKeys = null;
        if (stream?.TryValidateFrameLayout(out int frameCount) == true && frameCount >= 3)
            DecodeStreamed(stream, frameCount, candidateStreamSlots, out bufferedIndexedStreamKeys);
        DecodeDense();
        DecodeConstants();

        // Preserve first-encounter ordering. Extra humanoid channels follow every generic binding.
        if (bindings.FindUnboundSlots(muscle.m_IndexArray) is { } slots)
        {
            var indexed = new IndexedChannels(bindings, slots);
            if (bufferedIndexedStreamKeys is { Count: > 0 })
            {
                for (int i = 0; i < bufferedIndexedStreamKeys.Count; i++)
                {
                    var entry = bufferedIndexedStreamKeys[i];
                    if (slots.TryGetValue(entry.Slot, out var targets))
                        indexed.Add(targets, entry.Key);
                }
            }
            DecodeIndexedDense(indexed);
            DecodeIndexedConstants(indexed);
        }
        bindings.AppendTo(curves);
    }

    private HashSet<int>? BuildCandidateStreamSlots()
    {
        var indices = muscle.m_IndexArray;
        if (indices == null || streamCount == 0)
            return null;
        HashSet<int>? result = null;
        for (int slot = 0; slot < indices.Length; slot++)
        {
            int index = indices[slot];
            if (index < 0 || (uint)index >= streamCount
                || !AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out _))
                continue;
            result ??= [];
            result.Add(index);
        }
        return result;
    }

    private enum ResolvedKind : byte
    {
        TransformVector = 0,
        TransformRotation = 1,
        TransformEmpty = 2,
        Float = 3,
        Visibility = 4,
        Skip = 5
    }

    private struct ResolvedSectionBinding
    {
        public int LocalIndex;
        public int Slot;
        public int BindingId;
        public int Width;
        public ResolvedKind Kind;
        public List<ClipKey<Vector3>>? VecKeys;
        public List<ClipKey<Quaternion>>? QuatKeys;
        public List<ClipKey<float>>? FloatKeys;
        public bool Registered;
    }

    private ResolvedSectionBinding[] ResolveSectionBindings(long baseSlot, int curveCount)
    {
        var list = new List<ResolvedSectionBinding>(Math.Min(curveCount, lookup.BindingCount + 1));
        for (int i = 0; i < curveCount;)
        {
            long slot = baseSlot + i;
            if (slot > int.MaxValue)
                break;
            int id = lookup.FindBindingIndex((int)slot);
            if (id < 0)
            {
                i++;
                continue;
            }

            var binding = lookup.GetBinding(id);
            if (binding.typeID == ClassIDType.Transform)
            {
                int width = lookup.GetWidth(id);
                var kind = width == 3 ? ResolvedKind.TransformVector
                    : width == 4 ? ResolvedKind.TransformRotation
                    : ResolvedKind.TransformEmpty;
                list.Add(new ResolvedSectionBinding
                {
                    LocalIndex = i,
                    Slot = (int)slot,
                    BindingId = id,
                    Width = width,
                    Kind = kind
                });
                i += width > 0 ? width : 1;
                continue;
            }

            bool visibility = binding.typeID == ClassIDType.GameObject && binding.attribute == UnityClipBindings.IsActive;
            if (visibility || binding.typeID is ClassIDType.SkinnedMeshRenderer or ClassIDType.Animator)
            {
                list.Add(new ResolvedSectionBinding
                {
                    LocalIndex = i,
                    Slot = (int)slot,
                    BindingId = id,
                    Width = 1,
                    Kind = visibility ? ResolvedKind.Visibility : ResolvedKind.Float
                });
            }
            i++;
        }

        return list.Count > 0 ? list.ToArray() : Array.Empty<ResolvedSectionBinding>();
    }

    private void AppendResolvedSectionSample(ResolvedSectionBinding[] resolved, float[] sampleArray, int frameOffset, float time)
    {
        int len = sampleArray.Length;
        for (int b = 0; b < resolved.Length; b++)
        {
            ref var entry = ref resolved[b];
            int idx = frameOffset + entry.LocalIndex;
            switch (entry.Kind)
            {
                case ResolvedKind.TransformVector:
                    var vKeys = entry.VecKeys ??= bindings.Vector(entry.BindingId, lookup.GetBinding(entry.BindingId));
                    if ((uint)(idx + 2) < (uint)len)
                        vKeys.Add(new ClipKey<Vector3>(time, new Vector3(sampleArray[idx], sampleArray[idx + 1], sampleArray[idx + 2])));
                    break;
                case ResolvedKind.TransformRotation:
                    var rKeys = entry.QuatKeys ??= bindings.Rotation(entry.BindingId, lookup.GetBinding(entry.BindingId));
                    if ((uint)(idx + 3) < (uint)len)
                        rKeys.Add(new ClipKey<Quaternion>(time, new Quaternion(sampleArray[idx], sampleArray[idx + 1], sampleArray[idx + 2], sampleArray[idx + 3])));
                    break;
                case ResolvedKind.TransformEmpty:
                    if (!entry.Registered)
                    {
                        entry.Registered = true;
                        bindings.RegisterTransform(lookup.GetBinding(entry.BindingId).path);
                    }
                    break;
                case ResolvedKind.Float:
                    var fKeys = entry.FloatKeys ??= bindings.Float(entry.BindingId, lookup.GetBinding(entry.BindingId), entry.Slot);
                    if ((uint)idx < (uint)len)
                        fKeys.Add(new ClipKey<float>(time, sampleArray[idx]));
                    break;
                case ResolvedKind.Visibility:
                    var visKeys = entry.FloatKeys ??= bindings.Float(entry.BindingId, lookup.GetBinding(entry.BindingId), entry.Slot);
                    if ((uint)idx < (uint)len)
                        visKeys.Add(new ClipKey<float>(time, sampleArray[idx] >= 0.5f ? 1f : 0f));
                    break;
            }
        }
    }

    private void DecodeDense()
    {
        var dense = Source.m_DenseClip;
        if (dense?.m_SampleArray is not { Length: > 0 } sampleArray || denseCount == 0 || dense.m_FrameCount <= 0)
            return;
        if (denseCount > int.MaxValue)
            return;
        var resolved = ResolveSectionBindings(streamCount, (int)denseCount);
        if (resolved.Length == 0)
            return;
        for (int frame = 0; frame < dense.m_FrameCount; frame++)
        {
            long frameOffset = (long)frame * denseCount;
            if (frameOffset >= sampleArray.Length)
                break;
            float time = dense.m_BeginTime + frame / denseRate;
            AppendResolvedSectionSample(resolved, sampleArray, (int)frameOffset, time);
        }
    }

    private void DecodeConstants()
    {
        if (Source.m_ConstantClip?.data is not { Length: > 0 } data)
            return;
        var resolved = ResolveSectionBindings((long)streamCount + denseCount, data.Length);
        if (resolved.Length == 0)
            return;
        for (int pass = 0; pass < constantPasses; pass++)
        {
            float time = pass == 0 ? start : stop;
            AppendResolvedSectionSample(resolved, data, 0, time);
        }
    }

    private void DecodeStreamed(
        StreamedClip stream,
        int frameCount,
        HashSet<int>? candidateStreamSlots,
        out List<(int Slot, ClipKey<float> Key)>? bufferedIndexedKeys)
    {
        var slopes = new StreamSlopes();
        StreamSlopes? indexedSlopes = candidateStreamSlots != null ? new StreamSlopes() : null;
        bufferedIndexedKeys = candidateStreamSlots != null ? new List<(int, ClipKey<float>)>() : null;
        int position = 0;
        stream.TryReadNextFrame(ref position, out _);
        for (int frame = 1; frame < frameCount - 1; frame++)
        {
            stream.TryReadNextFrame(ref position, out var header);
            var samples = new Samples(stream.data, header);
            if (candidateStreamSlots == null)
            {
                for (int i = 0; i < header.KeyCount;)
                    i += AppendSample(samples, i, samples.Slot(i), header.Time, slopes);
                continue;
            }

            float clampedTime = header.Time < 0f ? 0f : header.Time;
            int nextGenericIdx = 0;
            for (int i = 0; i < header.KeyCount; i++)
            {
                int slot = samples.Slot(i);
                if (i == nextGenericIdx)
                {
                    int step = AppendSample(samples, i, slot, header.Time, slopes);
                    nextGenericIdx += step > 0 ? step : 1;
                }

                if (candidateStreamSlots.Contains(slot) && float.IsFinite(samples[i]))
                    bufferedIndexedKeys!.Add((slot, indexedSlopes!.Read(samples, i, slot, clampedTime)));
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
        if (dense?.m_SampleArray is not { Length: > 0 } sampleArray || denseCount == 0 || dense.m_FrameCount <= 0)
            return;
        long denseEnd = (long)streamCount + denseCount;
        var active = new List<(int LocalOffset, List<ClipKey<float>>[] Targets)>();
        foreach (var (index, targets) in channels.ByIndex)
        {
            if (index < streamCount || index >= denseEnd)
                continue;
            long local = index - streamCount;
            if (local < 0 || local >= sampleArray.Length || local > int.MaxValue)
                continue;
            active.Add(((int)local, channels.GetOrCreateLists(targets)));
        }

        if (active.Count == 0)
            return;

        int activeCount = active.Count;
        for (int frame = 0; frame < dense.m_FrameCount; frame++)
        {
            long frameOffset = (long)frame * denseCount;
            if (frameOffset >= sampleArray.Length)
                break;
            float rawTime = dense.m_BeginTime + frame / denseRate;
            float time = rawTime < 0f ? 0f : rawTime;
            for (int k = 0; k < activeCount; k++)
            {
                var (local, lists) = active[k];
                long sample = frameOffset + local;
                if (sample >= sampleArray.Length)
                    continue;
                var key = new ClipKey<float>(time, sampleArray[sample]);
                for (int t = 0; t < lists.Length; t++)
                    lists[t].Add(key);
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

        internal List<ClipKey<float>>[] GetOrCreateLists(List<int> targets)
        {
            var result = new List<ClipKey<float>>[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                int slot = targets[i];
                if (!keys.TryGetValue(slot, out var list))
                    keys.Add(slot, list = bindings.IndexedTrack(slot));
                result[i] = list;
            }
            return result;
        }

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

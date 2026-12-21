using System;
using System.Collections.Generic;
using System.Text;

namespace AssetStudio.AnimationExport;

internal static class UnityBindingHash
{
    internal static uint Compute(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return 0;

        int length = Encoding.UTF8.GetByteCount(value);
        Span<byte> bytes = length <= 512 ? stackalloc byte[length] : new byte[length];
        Encoding.UTF8.GetBytes(value, bytes);
        return SevenZip.CRC.CalculateDigest(bytes);
    }
}

// Cache by binding, but create tracks on first sample to retain Unity's encounter order.
internal sealed class UnityClipBindings
{
    internal const uint IsActive = 2086281974;

    private sealed class Track
    {
        internal readonly List<ClipKey<Vector3>> Positions = [];
        internal readonly List<ClipKey<Quaternion>> Rotations = [];
        internal readonly List<ClipKey<Vector3>> EulerAngles = [];
        internal readonly List<ClipKey<Vector3>> Scales = [];
        internal readonly Dictionary<(ClassIDType, byte, uint, string), ClipCurve<float>> Floats = [];
    }

    private readonly Dictionary<string, Track> tracks = [];
    private readonly Dictionary<uint, string>? bonePaths;
    private readonly Dictionary<uint, string>? morphChannels;
    private readonly Dictionary<int, int> humanoidSlots;
    private readonly HashSet<int>? coveredSlots;
    private readonly bool isLegacy92;
    private readonly List<ClipKey<Vector3>>?[] vectors;
    private readonly List<ClipKey<Quaternion>>?[] rotations;
    private readonly List<ClipKey<float>>?[] floats;
    private bool hasGenericRootTransform;
    private bool hasMotionFloatCurves;

    internal UnityClipBindings(AnimationClip clip, int count, Dictionary<uint, string>? bonePaths,
        Dictionary<uint, string>? morphChannels)
    {
        this.bonePaths = bonePaths;
        this.morphChannels = morphChannels;
        isLegacy92 = AnimationClipHumanoidSlots.IsLegacy92MuscleClip(clip);
        humanoidSlots = AnimationClipHumanoidSlots.BuildCurveIndexToSlotMap(clip.m_MuscleClip);
        coveredSlots = humanoidSlots.Count > 0 ? [] : null;
        vectors = new List<ClipKey<Vector3>>?[count];
        rotations = new List<ClipKey<Quaternion>>?[count];
        floats = new List<ClipKey<float>>?[count];
    }

    private string GetPath(uint hash)
    {
        if (hash == 0)
            return string.Empty;
        return bonePaths != null && bonePaths.TryGetValue(hash, out string? path) ? path : "unknown_" + hash;
    }

    private Track GetTrack(string path)
    {
        if (!tracks.TryGetValue(path, out var track))
            tracks.Add(path, track = new Track());
        return track;
    }

    internal void RegisterTransform(uint path) => GetTrack(GetPath(path));

    private Track GetTransform(GenericBinding binding)
    {
        string path = GetPath(binding.path);
        if (string.IsNullOrEmpty(path))
            hasGenericRootTransform = true;
        return GetTrack(path);
    }

    internal List<ClipKey<Vector3>> Vector(int index, GenericBinding binding)
    {
        if (vectors[index] is { } cached)
            return cached;
        var track = GetTransform(binding);
        return vectors[index] = binding.attribute switch
        {
            1 => track.Positions,
            3 => track.Scales,
            4 => track.EulerAngles,
            _ => throw new ArgumentOutOfRangeException(nameof(binding))
        };
    }

    internal List<ClipKey<Quaternion>> Rotation(int index, GenericBinding binding) =>
        rotations[index] ??= GetTransform(binding).Rotations;

    private List<ClipKey<float>> FloatTrack(string path, string attribute, ClassIDType type, byte customType, uint binding)
    {
        var byBinding = GetTrack(path).Floats;
        var key = (type, customType, binding, attribute);
        if (!byBinding.TryGetValue(key, out var curve))
        {
            curve = new ClipCurve<float>(path, [])
            {
                Attribute = attribute,
                ClassId = type,
                CustomType = customType,
                BindingAttribute = binding
            };
            byBinding.Add(key, curve);
        }
        return curve.Keys;
    }

    internal List<ClipKey<float>> Float(int index, GenericBinding binding, int curveIndex)
    {
        if (floats[index] is { } cached)
            return cached;
        string path = GetPath(binding.path);
        if (binding.typeID == ClassIDType.GameObject && binding.attribute == IsActive)
            return floats[index] = FloatTrack(path, "m_IsActive", ClassIDType.GameObject, 0, IsActive);
        if (binding.typeID == ClassIDType.Animator)
            return floats[index] = AnimatorTrack(path, binding, curveIndex);

        string attribute = morphChannels != null && morphChannels.TryGetValue(binding.attribute, out var name)
            ? name : "blendShape.unknown_" + binding.attribute;
        return floats[index] = FloatTrack(path, attribute, binding.typeID, binding.customType, binding.attribute);
    }

    private List<ClipKey<float>> AnimatorTrack(string path, GenericBinding binding, int curveIndex)
    {
        int slot;
        string attribute;
        if (binding.customType == 8)
        {
            slot = unchecked((int)binding.attribute);
            if (!AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out attribute))
                attribute = $"muscle_{binding.attribute}";
        }
        else if (!(humanoidSlots.TryGetValue(curveIndex, out slot)
                   && AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out attribute))
                 && !AnimationClipHumanoidSlots.TryGetSlotFromAttributeCrc(binding.attribute, isLegacy92, out slot, out attribute))
        {
            return FloatTrack(path, $"animator_{binding.attribute}", ClassIDType.Animator, binding.customType, binding.attribute);
        }

        if (slot >= 0)
            coveredSlots?.Add(slot);
        return HumanoidTrack(path, slot, attribute);
    }

    private List<ClipKey<float>> HumanoidTrack(string path, int slot, string attribute)
    {
        if (AnimationClipHumanoidSlots.IsMotionSlot(slot))
            hasMotionFloatCurves = true;
        return FloatTrack(path, attribute, ClassIDType.Animator, 8, unchecked((uint)slot));
    }

    internal List<ClipKey<float>> IndexedTrack(int slot)
    {
        AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out var attribute);
        return HumanoidTrack(string.Empty, slot, attribute);
    }

    // m_IndexArray can bind multiple humanoid slots to a single sample independently of genericBindings.
    internal Dictionary<int, List<int>>? FindUnboundSlots(int[]? indices)
    {
        Dictionary<int, List<int>>? result = null;
        if (indices == null)
            return null;
        for (int slot = 0; slot < indices.Length; slot++)
        {
            int index = indices[slot];
            if (index < 0 || coveredSlots?.Contains(slot) == true
                || !AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out _))
                continue;
            result ??= [];
            if (!result.TryGetValue(index, out var slots))
                result.Add(index, slots = new List<int>(1));
            slots.Add(slot);
        }
        return result;
    }

    internal void AppendTo(UnityAnimationCurves curves)
    {
        curves.HasGenericRootTransform |= hasGenericRootTransform;
        curves.HasMotionFloatCurves |= hasMotionFloatCurves;
        foreach (var (path, track) in tracks)
        {
            if (track.Positions.Count != 0)
                curves.Positions.Add(new ClipCurve<Vector3>(path, track.Positions));
            if (track.Rotations.Count != 0)
                curves.Rotations.Add(new ClipCurve<Quaternion>(path, track.Rotations));
            if (track.EulerAngles.Count != 0)
                curves.EulerAngles.Add(new ClipCurve<Vector3>(path, track.EulerAngles));
            if (track.Scales.Count != 0)
                curves.Scales.Add(new ClipCurve<Vector3>(path, track.Scales));
            foreach (var curve in track.Floats.Values)
                if (curve.Keys.Count != 0)
                    curves.Floats.Add(curve);
        }
    }
}

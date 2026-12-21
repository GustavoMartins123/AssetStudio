using System;
using System.Collections.Generic;

namespace AssetStudio.AnimationExport;

internal readonly record struct ClipKey<T>(float Time, T Value, float InSlope = 0f, float OutSlope = 0f);

internal sealed class ClipCurve<T>(string path, List<ClipKey<T>> keys)
{
    internal string Path { get; } = path;
    internal List<ClipKey<T>> Keys { get; set; } = keys;
    internal string Attribute { get; init; } = string.Empty;
    internal ClassIDType ClassId { get; init; }
    internal byte CustomType { get; init; }
    internal uint? BindingAttribute { get; init; }
}

// Keys are owned by the export. Writing can release each buffer without touching the source clip.
internal sealed class UnityAnimationCurves
{
    internal readonly List<ClipCurve<Vector3>> Positions = [];
    internal readonly List<ClipCurve<Quaternion>> Rotations = [];
    internal readonly List<ClipCurve<Vector3>> EulerAngles = [];
    internal readonly List<ClipCurve<Vector3>> Scales = [];
    internal readonly List<ClipCurve<float>> Floats = [];
    internal bool HasGenericRootTransform;
    internal bool HasMotionFloatCurves;

    internal static UnityAnimationCurves Convert(AnimationClip clip,
        Dictionary<uint, string> bonePaths, Dictionary<uint, string> morphChannels)
    {
        var result = new UnityAnimationCurves
        {
            HasGenericRootTransform = clip.m_HasGenericRootTransform,
            HasMotionFloatCurves = clip.m_HasMotionFloatCurves
        };
        AddVectors(clip.m_PositionCurves, result.Positions);
        result.AddRotations(clip);
        AddVectors(clip.m_EulerCurves, result.EulerAngles);
        AddVectors(clip.m_ScaleCurves, result.Scales);
        result.AddFloats(clip.m_FloatCurves);

        if (clip.m_MuscleClip?.m_Clip != null)
        {
            var decoder = new UnityMuscleClipDecoder(clip, clip.m_MuscleClip, bonePaths, morphChannels);
            decoder.AppendTo(result);
        }

        return result;
    }

    private static ClipCurve<T> CopyCurve<T>(string path, Keyframe<T>[] frames) where T : struct
    {
        var keys = new List<ClipKey<T>>(frames.Length);
        foreach (var frame in frames)
            keys.Add(new ClipKey<T>(frame.time, frame.value));
        return new ClipCurve<T>(path, keys);
    }

    private static void AddVectors(Vector3Curve[]? curves, List<ClipCurve<Vector3>> target)
    {
        if (curves == null)
            return;
        foreach (var curve in curves)
        {
            if (curve?.curve?.m_Curve == null)
                continue;
            target.Add(CopyCurve(curve.path, curve.curve.m_Curve));
        }
    }

    private void AddRotations(AnimationClip clip)
    {
        if (clip.m_RotationCurves != null)
        {
            foreach (var curve in clip.m_RotationCurves)
            {
                if (curve?.curve?.m_Curve == null)
                    continue;
                Rotations.Add(CopyCurve(curve.path, curve.curve.m_Curve));
            }
        }

        if (clip.m_CompressedRotationCurves == null)
            return;
        foreach (var curve in clip.m_CompressedRotationCurves)
        {
            if (curve?.m_Times == null || curve.m_Values == null)
                continue;
            var deltas = curve.m_Times.UnpackInts();
            var values = curve.m_Values.UnpackQuats();
            int count = Math.Min(deltas.Length, values.Length);
            var keys = new List<ClipKey<Quaternion>>(count);
            int time = 0;
            for (int i = 0; i < count; i++)
            {
                checked
                {
                    time += deltas[i];
                }
                keys.Add(new ClipKey<Quaternion>(time * 0.01f, values[i]));
            }
            Rotations.Add(new ClipCurve<Quaternion>(curve.m_Path, keys));
        }
    }

    private void AddFloats(FloatCurve[]? curves)
    {
        if (curves == null)
            return;
        foreach (var curve in curves)
        {
            if (curve?.curve?.m_Curve == null)
                continue;
            var keys = new List<ClipKey<float>>(curve.curve.m_Curve.Length);
            foreach (var key in curve.curve.m_Curve)
                keys.Add(new ClipKey<float>(key.time, key.value, key.inSlope, key.outSlope));
            Floats.Add(new ClipCurve<float>(curve.path, keys)
            {
                Attribute = curve.attribute,
                ClassId = curve.classID != 0 ? curve.classID : ClassIDType.SkinnedMeshRenderer
            });
        }
    }
}

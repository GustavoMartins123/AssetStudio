using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.AnimationExport;

internal sealed class ImportedAnimationClipWriter(TextWriter writer)
{
    private readonly UnityAnimationYaml yaml = new(writer, UnityClipLayout.Imported);
    private readonly List<(uint Path, uint Attribute, int Type, int CustomType)> bindings = [];
    private float stopTime;
    private bool hasRoot;

    internal void Write(ImportedKeyframedAnimation animation, string? rootFrameName)
    {
        string? root = !string.IsNullOrWhiteSpace(rootFrameName)
            ? NormalizePath(rootFrameName) : InferCommonRootPrefix(animation.TrackList);
        yaml.Header(animation.Name, legacy: false, compressed: false, highQuality: true);

        WriteTransforms(animation.TrackList, root, "  m_RotationCurves:", 2);
        writer.WriteLine("  m_CompressedRotationCurves: []");
        writer.WriteLine("  m_EulerCurves: []");
        WriteTransforms(animation.TrackList, root, "  m_PositionCurves:", 1);
        WriteTransforms(animation.TrackList, root, "  m_ScaleCurves:", 3);
        WriteScalars(animation.TrackList, root);

        writer.WriteLine("  m_PPtrCurves: []");
        yaml.Number("  m_SampleRate: ", animation.SampleRate > 0f ? animation.SampleRate : 30f);
        writer.WriteLine("  m_WrapMode: 0");
        writer.WriteLine("  m_Bounds:");
        writer.WriteLine("    m_Center: {x: 0, y: 0, z: 0}");
        writer.WriteLine("    m_Extent: {x: 0, y: 0, z: 0}");
        yaml.BeginBindings(bindings.Count > 0);
        foreach (var binding in bindings)
            yaml.Binding(binding.Path, binding.Attribute, binding.Type, binding.CustomType);
        writer.WriteLine("    pptrCurveMapping: []");
        yaml.Settings(null, stopTime, hasRoot, hasMotionFloatCurves: false);
        writer.WriteLine("  m_Events: []");
    }

    private void WriteTransforms(List<ImportedAnimationKeyframedTrack>? tracks, string? root, string section,
        uint attribute)
    {
        bool started = false;
        if (tracks != null)
        {
            foreach (var track in tracks)
            {
                if (track == null)
                    continue;
                var keys = attribute switch
                {
                    1 => track.Translations,
                    2 => track.Rotations,
                    3 => track.Scalings,
                    _ => throw new ArgumentOutOfRangeException(nameof(attribute))
                };
                if (keys is not { Count: > 0 })
                    continue;
                if (!started)
                {
                    writer.WriteLine(section);
                    started = true;
                }

                string path = RelativePath(track.Path, root);
                hasRoot |= path.Length == 0;
                bindings.Add((UnityBindingHash.Compute(path), attribute, (int)ClassIDType.Transform, 0));
                yaml.BeginCurve();
                if (attribute == 2)
                    WriteRotations(keys);
                else
                    WriteVectors(keys, translate: attribute == 1);
                yaml.EndTransform(path);
            }
        }
        if (!started)
        {
            writer.Write(section);
            writer.WriteLine(" []");
        }
    }

    private void WriteRotations(List<ImportedKeyframe<Vector3>> keys)
    {
        Quaternion? previous = null;
        foreach (var key in keys)
        {
            if (key.time > stopTime)
                stopTime = key.time;
            var q = HumanoidMuscleDecoder.FbxEulerXYZDegreesToUnityQuaternion(key.value);
            // Keep adjacent quaternions in the same hemisphere during Unity interpolation.
            if (previous is { } p && p.X * q.X + p.Y * q.Y + p.Z * q.Z + p.W * q.W < 0f)
                q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
            previous = q;
            yaml.RotationKey(key.time, q);
        }
    }

    private void WriteVectors(List<ImportedKeyframe<Vector3>> keys, bool translate)
    {
        foreach (var key in keys)
        {
            if (key.time > stopTime)
                stopTime = key.time;
            var value = key.value;
            if (translate)
            {
                float x = -value.X;
                value = new Vector3(MathF.Abs(x) < 1e-12f ? 0f : x, value.Y, value.Z);
            }
            yaml.VectorKey(key.time, value);
        }
    }

    private void WriteScalars(List<ImportedAnimationKeyframedTrack>? tracks, string? root)
    {
        int firstScalar = bindings.Count;
        if (tracks != null)
        {
            foreach (var track in tracks)
            {
                if (track == null)
                    continue;
                string path = RelativePath(track.Path, root);
                if (track.BlendShapes != null)
                {
                    foreach (var channel in track.BlendShapes)
                    {
                        if (channel?.Keyframes is not { Count: > 0 } || string.IsNullOrEmpty(channel.ChannelName))
                            continue;
                        const string prefix = "blendShape.";
                        string name = channel.ChannelName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            ? channel.ChannelName[prefix.Length..] : channel.ChannelName;
                        WriteFloatCurve(path, prefix + name, ClassIDType.SkinnedMeshRenderer, UnityBindingHash.Compute(name),
                            20, channel.Keyframes, firstScalar);
                    }
                }
                if (track.Visibilities is { Count: > 0 })
                    WriteFloatCurve(path, "m_IsActive", ClassIDType.GameObject, UnityClipBindings.IsActive, 0,
                        track.Visibilities, firstScalar);
            }
        }
        if (bindings.Count == firstScalar)
            writer.WriteLine("  m_FloatCurves: []");
    }

    private void WriteFloatCurve(string path, string attribute, ClassIDType type, uint hash, int customType,
        List<ImportedKeyframe<float>> keys, int firstScalar)
    {
        if (bindings.Count == firstScalar)
            writer.WriteLine("  m_FloatCurves:");
        bindings.Add((UnityBindingHash.Compute(path), hash, (int)type, customType));
        yaml.BeginCurve(scalar: true);
        foreach (var key in keys)
        {
            if (key.time > stopTime)
                stopTime = key.time;
            yaml.ScalarKey(key.time, key.value, 0f, 0f, key.isStepped);
        }
        yaml.EndScalar(path, attribute, type);
    }

    private static string NormalizePath(string? path) => (path ?? string.Empty).Replace('\\', '/').Trim('/');

    private static string RelativePath(string? raw, string? root)
    {
        string path = NormalizePath(raw);
        if (string.IsNullOrEmpty(root) || path.Length == 0)
            return path;
        if (string.Equals(path, root, StringComparison.Ordinal))
            return string.Empty;
        return path.Length > root.Length && path[root.Length] == '/' && path.StartsWith(root, StringComparison.Ordinal)
            ? path[(root.Length + 1)..] : path;
    }

    private static string? InferCommonRootPrefix(List<ImportedAnimationKeyframedTrack>? tracks)
    {
        if (tracks is not { Count: >= 2 })
            return null;
        string? candidate = null;
        foreach (var track in tracks)
        {
            string path = NormalizePath(track?.Path);
            if (path.Length == 0)
                return null;
            int slash = path.IndexOf('/');
            string segment = slash >= 0 ? path[..slash] : path;
            if (candidate == null)
                candidate = segment;
            else if (!string.Equals(candidate, segment, StringComparison.Ordinal))
                return null;
        }
        return candidate;
    }
}

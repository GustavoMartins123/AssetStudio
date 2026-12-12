#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Avalonia.Services;

internal sealed class Scene3DBlendShapes
{
    private const string PropertyPrefix = "blendShape.";
    private readonly BlendShapeVertex[] _vertices;
    private readonly Dictionary<string, Channel> _channels;
    private readonly Dictionary<uint, string> _channelNamesByHash;

    private sealed record Channel(float BaseWeight, ShapeFrame[] Frames, AnimationScalarTrack Track);
    private readonly record struct ShapeFrame(float Weight, MeshBlendShape? Shape);

    private Scene3DBlendShapes(Mesh mesh, BlendShapeVertex[] vertices, Dictionary<string, Channel> channels)
    {
        _vertices = vertices;
        _channels = channels;
        _channelNamesByHash = new Dictionary<uint, string>();
        AssetExportHelper.CollectMorphChannelNames(mesh, _channelNamesByHash);
    }

    public bool HasAnimatedWeights => _channels.Values.Any(static channel => channel.Track.HasSamples);
    public bool HasBaseWeights => _channels.Values.Any(static channel => channel.BaseWeight != 0f);
    public float EndTime => _channels.Values.Max(static channel => channel.Track.EndTime);

    public static Scene3DBlendShapes? Create(Mesh mesh, float[]? weights)
    {
        if (mesh.m_Shapes is not { channels.Length: > 0, vertices.Length: > 0 } shapes)
        {
            return null;
        }

        var channels = new Dictionary<string, Channel>(StringComparer.Ordinal);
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
            channels.TryAdd(NormalizeName(channel.name), new Channel(baseWeight, frames.ToArray(), new AnimationScalarTrack()));
        }

        return channels.Count > 0 ? new Scene3DBlendShapes(mesh, shapes.vertices, channels) : null;
    }

    public AnimationScalarTrack? FindTrack(string attribute) => attribute.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase)
        && _channels.TryGetValue(NormalizeName(attribute), out var channel) ? channel.Track : null;

    public AnimationScalarTrack? FindTrack(uint attributeHash) =>
        _channelNamesByHash.TryGetValue(attributeHash, out var name) ? FindTrack(name) : null;

    public void Apply(float time, float[] positions, float[]? normals)
    {
        int vertexCount = positions.Length / 3;
        foreach (var channel in _channels.Values)
        {
            float weight = channel.Track.HasSamples ? channel.Track.Sample(time) : channel.BaseWeight;
            if (!float.IsFinite(weight))
            {
                continue;
            }

            var frames = channel.Frames;
            if (weight == 0f || frames.Length == 1)
            {
                int zeroIndex = Array.FindIndex(frames, static frame => frame.Weight == 0f);
                ApplyFrame(frames[zeroIndex].Shape, 1f);
                continue;
            }

            int upper = 1;
            while (upper < frames.Length - 1 && frames[upper].Weight < weight)
            {
                upper++;
            }

            var from = frames[upper - 1];
            var to = frames[upper];
            float factor = (weight - from.Weight) / (to.Weight - from.Weight);
            ApplyFrame(from.Shape, 1f - factor);
            ApplyFrame(to.Shape, factor);
        }

        void ApplyFrame(MeshBlendShape? shape, float factor)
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
    }

    private static string NormalizeName(string name) => name.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase)
        ? name[PropertyPrefix.Length..]
        : name;
}

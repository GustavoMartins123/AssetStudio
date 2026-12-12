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

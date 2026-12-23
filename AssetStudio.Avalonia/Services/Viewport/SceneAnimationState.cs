#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>CPU animation publication. Mutated under the viewport upload lock.
/// Previously published arrays remain immutable for asynchronous shader consumers.</summary>
internal sealed class SceneAnimationState
{
    private static readonly IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> Empty =
        new Dictionary<int, Scene3DAnimatedMeshFrame>();
    private Scene3DLiveTransformOverride[]? _session, _merged;
    internal Scene3DLiveTransformOverride[] Transforms { get; private set; } = Array.Empty<Scene3DLiveTransformOverride>();
    internal IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> Meshes { get; private set; } = Empty;
    internal int Version { get; private set; }
    internal bool Pending { get; set; }

    internal void Publish(Scene3DAnimationFrame? frame)
    {
        var transforms = frame?.Transforms;
        bool transformsEqual;
        if (transforms == null || transforms.Count == 0)
        {
            transformsEqual = Transforms.Length == 0;
            if (!transformsEqual)
            {
                Transforms = Array.Empty<Scene3DLiveTransformOverride>();
                _session = _merged = null;
            }
        }
        else
        {
            var current = Transforms;
            transformsEqual = transforms.Count == current.Length;
            if (transformsEqual)
            {
                if (transforms is Scene3DLiveTransformOverride[] arr)
                {
                    transformsEqual = arr.AsSpan().SequenceEqual(current);
                }
                else
                {
                    for (int i = 0; i < current.Length; i++)
                    {
                        if (!Equals(transforms[i], current[i]))
                        {
                            transformsEqual = false;
                            break;
                        }
                    }
                }
            }

            if (!transformsEqual)
            {
                var copy = new Scene3DLiveTransformOverride[transforms.Count];
                for (int i = 0; i < copy.Length; i++) copy[i] = transforms[i];
                Transforms = copy;
                _session = _merged = null;
            }
        }

        var next = frame?.Meshes ?? Empty;
        if (!transformsEqual || (!ReferenceEquals(next, Meshes) && (next.Count != 0 || Meshes.Count != 0)))
        {
            Version++;
        }
        Meshes = next;
        Pending = true;
    }

    internal void Clear()
    {
        Transforms = Array.Empty<Scene3DLiveTransformOverride>();
        _session = _merged = null;
        if (Meshes.Count != 0) Version++;
        Meshes = Empty;
        Pending = false;
    }

    internal Scene3DLiveTransformOverride[] Effective(Scene3DLiveTransformOverride[] session)
    {
        if (Transforms.Length == 0) return session;
        if (session.Length == 0)
        {
            _session = _merged = null;
            return Transforms;
        }
        if (ReferenceEquals(_session, session) && _merged != null) return _merged;
        var merged = new Scene3DLiveTransformOverride[Transforms.Length + session.Length];
        Array.Copy(Transforms, merged, Transforms.Length);
        Array.Copy(session, 0, merged, Transforms.Length, session.Length);
        _session = session;
        return _merged = merged;
    }
}

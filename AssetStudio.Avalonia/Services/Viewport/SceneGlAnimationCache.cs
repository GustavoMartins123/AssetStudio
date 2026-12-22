#nullable enable
using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>GL-thread animation slots. Only topology or vertex-count changes
/// allocate a new VAO. Vertex-only frames update the existing buffer in place.</summary>
internal sealed class SceneGlAnimationCache
{
    private const int SceneVertexFloatStride = 8;
    private readonly Dictionary<int, SceneAnimationMeshSlot> _slots = new();
    private readonly List<int> _removed = new();
    private readonly Dictionary<int, int> _indices = new();
    private SceneUniqueGpuMesh[]? _effective;
    private SceneUniqueGpuMesh[]? _baseMeshes;
    private int _baseRevision;
    private bool _dirty;

    private sealed class SceneAnimationMeshSlot
    {
        public SceneAnimationMeshSlot(SceneUniqueGpuMesh mesh, Scene3DAnimatedMeshFrame frame)
        {
            Mesh = mesh;
            Vertices = new WeakReference<float[]>(frame.Vertices);
            Indices = new WeakReference<int[]>(frame.Indices);
            VertexLength = frame.Vertices.Length;
        }

        public SceneUniqueGpuMesh Mesh { get; }
        public WeakReference<float[]> Vertices { get; private set; }
        public WeakReference<int[]> Indices { get; }
        public int VertexLength { get; }

        public bool MatchesTopology(Scene3DAnimatedMeshFrame frame) =>
            VertexLength == frame.Vertices.Length
            && Indices.TryGetTarget(out var currentIndices)
            && ReferenceEquals(frame.Indices, currentIndices);

        public bool MatchesVertices(float[] vertices) =>
            Vertices.TryGetTarget(out var currentVertices)
            && ReferenceEquals(currentVertices, vertices);

        public void SetVerticesToken(float[] vertices) => Vertices.SetTarget(vertices);
    }

    internal void Sync(IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> desired, SceneGlMeshStore meshes, bool isGles)
    {
        try
        {
            _removed.Clear();
            foreach (var (itemIndex, slot) in _slots)
            {
                if (!desired.TryGetValue(itemIndex, out var frame) || !slot.MatchesTopology(frame))
                {
                    _removed.Add(itemIndex);
                }
            }
            foreach (int itemIndex in _removed)
            {
                SceneGlMeshStore.Delete(_slots[itemIndex].Mesh);
                _slots.Remove(itemIndex);
                _dirty = true;
            }

            foreach (var (itemIndex, frame) in desired)
            {
                if (frame.Vertices.Length < SceneVertexFloatStride * 3 || frame.Indices.Length < 3)
                {
                    continue;
                }

                if (!_slots.TryGetValue(itemIndex, out var slot))
                {
                    _dirty = true;
                    _slots[itemIndex] = new SceneAnimationMeshSlot(meshes.Create(frame.Vertices, frame.Indices, isGles), frame);
                    continue;
                }

                if (!slot.MatchesVertices(frame.Vertices))
                {
                    GL.BindBuffer(BufferTarget.ArrayBuffer, slot.Mesh.VertexVbo);
                    GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(frame.Vertices.Length * sizeof(float)), frame.Vertices);
                    slot.SetVerticesToken(frame.Vertices);
                }
            }
        }
        finally
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);
        }
    }

    internal SceneUniqueGpuMesh[]? Compose(SceneUniqueGpuMesh[]? gpuMeshes, int baseRevision,
        out Dictionary<int, int>? animatedItemMeshIndices)
    {
        if (_slots.Count == 0 || gpuMeshes == null)
        {
            _baseMeshes = _effective = null;
            _indices.Clear();
            animatedItemMeshIndices = null;
            return gpuMeshes;
        }
        animatedItemMeshIndices = _indices;
        if (!_dirty && _baseRevision == baseRevision && ReferenceEquals(_baseMeshes, gpuMeshes))
            return _effective;

        int length = gpuMeshes.Length + _slots.Count;
        if (_effective == null || _effective.Length != length) _effective = new SceneUniqueGpuMesh[length];
        Array.Copy(gpuMeshes, _effective, gpuMeshes.Length);
        _indices.Clear();
        int nextIndex = gpuMeshes.Length;
        foreach (var (itemIndex, slot) in _slots)
        {
            _effective[nextIndex] = slot.Mesh;
            _indices[itemIndex] = nextIndex++;
        }
        _baseMeshes = gpuMeshes;
        _baseRevision = baseRevision;
        _dirty = false;
        return _effective;
    }

    internal void Release()
    {
        foreach (var slot in _slots.Values) SceneGlMeshStore.Delete(slot.Mesh);
        _slots.Clear();
        _indices.Clear();
        _baseMeshes = _effective = null;
        _dirty = true;
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    public partial class MeshPreviewControl
    {
        private Scene3DLiveTransformOverride[] activeSceneAnimationTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
        private IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> desiredSceneAnimationMeshes = new Dictionary<int, Scene3DAnimatedMeshFrame>();
        private bool pendingSceneAnimationMeshSync;
        private readonly Dictionary<int, SceneAnimationMeshSlot> sceneAnimationMeshSlots = new();

        private sealed class SceneAnimationMeshSlot
        {
            public SceneAnimationMeshSlot(SceneUniqueGpuMesh mesh, Scene3DAnimatedMeshFrame frame)
            {
                Mesh = mesh;
                Frame = frame;
            }

            public SceneUniqueGpuMesh Mesh { get; }
            public Scene3DAnimatedMeshFrame Frame { get; set; }
        }

        public void SetScene3DAnimationFrame(Scene3DAnimationFrame frame)
        {
            ArgumentNullException.ThrowIfNull(frame);
            lock (scene3DUploadLock)
            {
                activeSceneAnimationTransformOverrides = frame.Transforms.Count == 0
                    ? Array.Empty<Scene3DLiveTransformOverride>()
                    : new List<Scene3DLiveTransformOverride>(frame.Transforms).ToArray();
                desiredSceneAnimationMeshes = frame.Meshes;
                pendingSceneAnimationMeshSync = true;
            }

            RequestNextFrameRendering();
        }

        public void ClearScene3DAnimationFrame()
        {
            lock (scene3DUploadLock)
            {
                activeSceneAnimationTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
                desiredSceneAnimationMeshes = new Dictionary<int, Scene3DAnimatedMeshFrame>();
                pendingSceneAnimationMeshSync = true;
            }

            RequestNextFrameRendering();
        }

        private Scene3DLiveTransformOverride[] EffectiveSceneTransformOverridesLocked()
        {
            var animation = activeSceneAnimationTransformOverrides;
            var session = activeSceneLiveTransformOverrides;
            if (animation.Length == 0)
            {
                return session;
            }

            if (session.Length == 0)
            {
                return animation;
            }

            var merged = new Scene3DLiveTransformOverride[animation.Length + session.Length];
            Array.Copy(animation, merged, animation.Length);
            Array.Copy(session, 0, merged, animation.Length, session.Length);
            return merged;
        }

        private void ResetSceneAnimationLocked()
        {
            activeSceneAnimationTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
            desiredSceneAnimationMeshes = new Dictionary<int, Scene3DAnimatedMeshFrame>();
            pendingSceneAnimationMeshSync = true;
        }

        private void SyncSceneAnimationMeshGpu()
        {
            if (sceneInstanceVbo == 0)
            {
                return;
            }

            IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame>? desired = null;
            lock (scene3DUploadLock)
            {
                if (pendingSceneAnimationMeshSync)
                {
                    desired = desiredSceneAnimationMeshes;
                    pendingSceneAnimationMeshSync = false;
                }
            }

            if (desired == null)
            {
                return;
            }

            foreach (var meshIndex in new List<int>(sceneAnimationMeshSlots.Keys))
            {
                var slot = sceneAnimationMeshSlots[meshIndex];
                if (!desired.TryGetValue(meshIndex, out var frame) || !ReferenceEquals(frame.Indices, slot.Frame.Indices)
                    || frame.Vertices.Length != slot.Frame.Vertices.Length)
                {
                    DeleteSceneGpuMesh(slot.Mesh);
                    sceneAnimationMeshSlots.Remove(meshIndex);
                }
            }

            foreach (var (meshIndex, frame) in desired)
            {
                if (frame.Vertices.Length < SceneVertexFloatStride * 3 || frame.Indices.Length < 3)
                {
                    continue;
                }

                if (!sceneAnimationMeshSlots.TryGetValue(meshIndex, out var slot))
                {
                    sceneAnimationMeshSlots[meshIndex] = new SceneAnimationMeshSlot(CreateSceneGpuMesh(frame.Vertices, frame.Indices), frame);
                    continue;
                }

                if (!ReferenceEquals(slot.Frame.Vertices, frame.Vertices))
                {
                    GL.BindBuffer(BufferTarget.ArrayBuffer, slot.Mesh.VertexVbo);
                    GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(frame.Vertices.Length * sizeof(float)), frame.Vertices);
                    slot.Frame = frame;
                }
            }

            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);
        }

        private SceneUniqueGpuMesh[]? ApplySceneAnimationMeshes(SceneUniqueGpuMesh[]? gpuMeshes)
        {
            if (sceneAnimationMeshSlots.Count == 0 || gpuMeshes == null)
            {
                return gpuMeshes;
            }

            var effective = (SceneUniqueGpuMesh[])gpuMeshes.Clone();
            foreach (var (meshIndex, slot) in sceneAnimationMeshSlots)
            {
                if ((uint)meshIndex < (uint)effective.Length && effective[meshIndex] != null)
                {
                    effective[meshIndex] = slot.Mesh;
                }
            }

            return effective;
        }

        private void CleanupSceneAnimationMeshes()
        {
            foreach (var slot in sceneAnimationMeshSlots.Values)
            {
                DeleteSceneGpuMesh(slot.Mesh);
            }

            sceneAnimationMeshSlots.Clear();
            lock (scene3DUploadLock)
            {
                pendingSceneAnimationMeshSync = desiredSceneAnimationMeshes.Count > 0;
            }
        }

        private static void DeleteSceneGpuMesh(SceneUniqueGpuMesh mesh)
        {
            if (mesh.Vao != 0) GL.DeleteVertexArray(mesh.Vao);
            if (mesh.VertexVbo != 0) GL.DeleteBuffer(mesh.VertexVbo);
            if (mesh.ElementEbo != 0) GL.DeleteBuffer(mesh.ElementEbo);
            if (mesh.WireframeEbo != 0) GL.DeleteBuffer(mesh.WireframeEbo);
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        private const int InstanceFloatStride = 20; // 16 floats mat4 + 4 floats tint
        private const int InstanceByteStride = InstanceFloatStride * sizeof(float); // 80 bytes

        private sealed class PreparedUniqueMeshCpu
        {
            public float[] InterleavedPosNorm = Array.Empty<float>(); // [px,py,pz, nx,ny,nz] * vCount
            public int[] Indices = Array.Empty<int>();
        }

        private sealed class SceneUniqueGpuMesh
        {
            public int Vao;
            public int VertexVbo;
            public int ElementEbo;
            public int IndexCount;
        }

        private readonly object scene3DUploadLock = new();
        private bool isScene3DMode;
        private bool hasPendingScene3DUpload;
        private PreparedUniqueMeshCpu[]? pendingScene3DCpuMeshes;
        private SceneUniqueGpuMesh[]? sceneUniqueGpuMeshes;
        private int sceneInstanceVbo;
        private float[] sceneInstanceScratch = Array.Empty<float>();
        private List<Scene3DRenderItem>[]? opaqueBucketsScratch;
        private List<Scene3DRenderItem>[]? overlayBucketsScratch;

        private Scene3DPreviewSnapshot? activeSceneSnapshot;
        private Scene3DPreviewViewModel? activeSceneViewModel;
        private readonly FreeFlyCameraState sceneFreeCamera = new();
        private int lastReportedVisible = -1;
        private int lastReportedFrustumCulled = -1;
        private int lastReportedFilterCulled = -1;
        private int scene3DLoadCounter;

        // Orbit-mode angles when Free Cam checkbox is unchecked
        private float sceneOrbitYaw = 0.65f;
        private float sceneOrbitPitch = 0.42f;
        private float sceneOrbitDistance = 25f;
        private System.Numerics.Vector3 sceneOrbitTarget = System.Numerics.Vector3.Zero;

        internal bool IsFreeCameraActive => isScene3DMode && (activeSceneViewModel?.IsFreeCameraEnabled ?? true);

        public void LoadFullScene3D(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(viewModel);

            StopSceneFlyTimer();
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: true);

            activeSceneSnapshot = snapshot;
            activeSceneViewModel = viewModel;
            isScene3DMode = true;
            lastReportedVisible = -1;
            lastReportedFrustumCulled = -1;
            lastReportedFilterCulled = -1;

            ApplySceneCameraFocus(snapshot, viewModel);

            int loadId = ++scene3DLoadCounter;
            ++meshLoadCounter;

            // Prepare ONLY unique meshes (deduplicated ~100-300 instead of 2,200+ instances!) on background thread
            System.Threading.Tasks.Task.Run(() =>
            {
                var uniqueList = snapshot.UniqueMeshes;
                var prepared = new PreparedUniqueMeshCpu[uniqueList.Count];

                for (int u = 0; u < uniqueList.Count; u++)
                {
                    if (loadId != scene3DLoadCounter) return;
                    prepared[u] = BuildUniqueMeshCpuPayload(uniqueList[u]);
                }

                if (loadId != scene3DLoadCounter) return;

                lock (scene3DUploadLock)
                {
                    pendingScene3DCpuMeshes = prepared;
                    hasPendingScene3DUpload = true;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (loadId != scene3DLoadCounter || !isScene3DMode) return;
                    RequestNextFrameRendering();
                    MeshGeometryLoaded?.Invoke(false);
                });
            });
        }

        private void ApplySceneCameraFocus(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            var fMin = snapshot.FocusBoundsMin;
            var fMax = snapshot.FocusBoundsMax;
            if ((fMax - fMin).LengthSquared() < 1e-6f)
            {
                fMin = snapshot.BoundsMin;
                fMax = snapshot.BoundsMax;
            }

            sceneFreeCamera.FocusBounds(fMin, fMax, snapshot.BoundsMin, snapshot.BoundsMax);
            sceneOrbitTarget = (fMin + fMax) * 0.5f;
            float radius = MathF.Max(1f, (fMax - fMin).Length() * 0.5f);
            sceneOrbitDistance = Math.Clamp(radius * 1.5f, 3f, 400f);
            sceneOrbitYaw = 0.65f;
            sceneOrbitPitch = 0.42f;

            viewModel.CameraMoveSpeed = sceneFreeCamera.MoveSpeed;
            viewModel.UpdateCameraReadout(sceneFreeCamera.Position);
        }

        public void ResetSceneFreeCamera()
        {
            if (activeSceneSnapshot != null && activeSceneViewModel != null)
            {
                ApplySceneCameraFocus(activeSceneSnapshot, activeSceneViewModel);
                RequestNextFrameRendering();
            }
        }

        public void SyncScene3DSettingsFromViewModel()
        {
            if (!isScene3DMode || activeSceneViewModel == null) return;
            sceneFreeCamera.MoveSpeed = (float)activeSceneViewModel.CameraMoveSpeed;
            RequestNextFrameRendering();
        }

        internal void ClearScene3DMode()
        {
            StopSceneFlyTimer();
            isScene3DMode = false;
            activeSceneSnapshot = null;
            activeSceneViewModel = null;
            ++scene3DLoadCounter;
            lock (scene3DUploadLock)
            {
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
            }
        }

        private void CleanupScene3DGpuResources()
        {
            if (sceneUniqueGpuMeshes != null)
            {
                for (int i = 0; i < sceneUniqueGpuMeshes.Length; i++)
                {
                    var m = sceneUniqueGpuMeshes[i];
                    if (m == null) continue;
                    if (m.Vao != 0) GL.DeleteVertexArray(m.Vao);
                    if (m.VertexVbo != 0) GL.DeleteBuffer(m.VertexVbo);
                    if (m.ElementEbo != 0) GL.DeleteBuffer(m.ElementEbo);
                }
                sceneUniqueGpuMeshes = null;
            }

            if (sceneInstanceVbo != 0)
            {
                GL.DeleteBuffer(sceneInstanceVbo);
                sceneInstanceVbo = 0;
            }
        }

        private void TryUploadPendingScene3DMeshes()
        {
            PreparedUniqueMeshCpu[]? cpuMeshes = null;
            lock (scene3DUploadLock)
            {
                if (!hasPendingScene3DUpload) return;
                cpuMeshes = pendingScene3DCpuMeshes;
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
            }

            CleanupScene3DGpuResources();
            if (cpuMeshes == null || cpuMeshes.Length == 0) return;

            GL.GenBuffers(1, out sceneInstanceVbo);
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(1024 * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);

            var gpuMeshes = new SceneUniqueGpuMesh[cpuMeshes.Length];
            for (int i = 0; i < cpuMeshes.Length; i++)
            {
                var cpu = cpuMeshes[i];
                if (cpu.InterleavedPosNorm.Length == 0 || cpu.Indices.Length < 3)
                {
                    continue;
                }

                int meshVao = GL.GenVertexArray();
                GL.BindVertexArray(meshVao);

                int vbo = GL.GenBuffer();
                GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(cpu.InterleavedPosNorm.Length * sizeof(float)), cpu.InterleavedPosNorm, BufferUsageHint.StaticDraw);
                const int vertStride = 6 * sizeof(float);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, vertStride, 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, vertStride, 3 * sizeof(float));

                int ebo = GL.GenBuffer();
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(cpu.Indices.Length * sizeof(int)), cpu.Indices, BufferUsageHint.StaticDraw);

                // Enable per-instance attribute slots (4..8) on this VAO with divisor = 1
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
                for (int col = 0; col < 4; col++)
                {
                    int loc = 4 + col;
                    GL.EnableVertexAttribArray(loc);
                    GL.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstanceByteStride, col * 16);
                    GL.VertexAttribDivisor(loc, 1);
                }
                GL.EnableVertexAttribArray(8);
                GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 64);
                GL.VertexAttribDivisor(8, 1);

                gpuMeshes[i] = new SceneUniqueGpuMesh
                {
                    Vao = meshVao,
                    VertexVbo = vbo,
                    ElementEbo = ebo,
                    IndexCount = cpu.Indices.Length
                };
            }

            GL.BindVertexArray(0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            sceneUniqueGpuMeshes = gpuMeshes;
        }

        private void RenderFullScene3DInstancedPass()
        {
            var gpuMeshes = sceneUniqueGpuMeshes;
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            if (gpuMeshes == null || snapshot == null || vm == null || pgmSceneInstancedID == 0 || sceneInstanceVbo == 0)
            {
                return;
            }

            float width = (float)Math.Max(1.0, Bounds.Width);
            float height = (float)Math.Max(1.0, Bounds.Height);
            float aspect = width / height;

            System.Numerics.Matrix4x4 sysView;
            System.Numerics.Matrix4x4 sysProj;
            System.Numerics.Vector3 activeCamPos;

            if (vm.IsFreeCameraEnabled)
            {
                sceneFreeCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
                sysView = sceneFreeCamera.ComputeViewMatrix();
                sysProj = sceneFreeCamera.ComputeProjectionMatrix(aspect);
                activeCamPos = sceneFreeCamera.Position;
            }
            else
            {
                float cosP = MathF.Cos(sceneOrbitPitch);
                var eye = sceneOrbitTarget + new System.Numerics.Vector3(
                    MathF.Sin(sceneOrbitYaw) * cosP * sceneOrbitDistance,
                    MathF.Sin(sceneOrbitPitch) * sceneOrbitDistance,
                    MathF.Cos(sceneOrbitYaw) * cosP * sceneOrbitDistance);
                sysView = System.Numerics.Matrix4x4.CreateLookAt(eye, sceneOrbitTarget, System.Numerics.Vector3.UnitY);
                sysProj = sceneFreeCamera.ComputeProjectionMatrix(aspect);
                activeCamPos = eye;
            }

            ViewFrustum? frustum = vm.EnableFrustumCulling
                ? ViewFrustum.FromViewProjection(sysView * sysProj)
                : null;

            int meshCount = gpuMeshes.Length;
            EnsureSceneBucketScratch(meshCount);
            var opaqueBuckets = opaqueBucketsScratch!;
            var overlayBuckets = overlayBucketsScratch!;
            for (int m = 0; m < meshCount; m++)
            {
                opaqueBuckets[m].Clear();
                overlayBuckets[m].Clear();
            }

            var filters = vm.CreateFilterOptions();
            var items = snapshot.Items;
            int visibleOpaque = 0;
            int visibleOverlay = 0;
            int culledFrustum = 0;
            int culledFilter = 0;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                int meshIdx = item.MeshIndex;
                if ((uint)meshIdx >= (uint)meshCount || gpuMeshes[meshIdx] == null)
                {
                    continue;
                }

                if (!Scene3DSceneBuilder.PassesFilter(item, filters))
                {
                    culledFilter++;
                    continue;
                }

                if (frustum.HasValue && !frustum.Value.IntersectsAabb(item.WorldMin, item.WorldMax))
                {
                    culledFrustum++;
                    continue;
                }

                if (item.IsCollider || !item.IsActive || item.Tint.W < 0.95f)
                {
                    overlayBuckets[meshIdx].Add(item);
                    visibleOverlay++;
                }
                else
                {
                    opaqueBuckets[meshIdx].Add(item);
                    visibleOpaque++;
                }
            }

            int visibleTotal = visibleOpaque + visibleOverlay;
            if (visibleTotal != lastReportedVisible || culledFrustum != lastReportedFrustumCulled || culledFilter != lastReportedFilterCulled)
            {
                lastReportedVisible = visibleTotal;
                lastReportedFrustumCulled = culledFrustum;
                lastReportedFilterCulled = culledFilter;
                var camPosCopy = activeCamPos;
                Dispatcher.UIThread.Post(() =>
                {
                    vm.UpdateTelemetry(visibleTotal, culledFrustum, culledFilter);
                    vm.UpdateCameraReadout(camPosCopy);
                }, DispatcherPriority.Background);
            }

            if (visibleTotal == 0)
            {
                return;
            }

            // Pack ALL visible instance matrices + tints into a single contiguous buffer -> 1 GPU upload!
            int requiredFloats = visibleTotal * InstanceFloatStride;
            if (sceneInstanceScratch.Length < requiredFloats)
            {
                sceneInstanceScratch = new float[Math.Max(requiredFloats, sceneInstanceScratch.Length * 2)];
            }

            int writeCursor = 0;
            var opaqueSpans = new List<(int MeshIndex, int BaseInstance, int Count)>();
            for (int m = 0; m < meshCount; m++)
            {
                var bucket = opaqueBuckets[m];
                if (bucket.Count == 0) continue;
                int baseInst = writeCursor;
                for (int k = 0; k < bucket.Count; k++)
                {
                    WriteInstanceToBuffer(bucket[k], sceneInstanceScratch, writeCursor * InstanceFloatStride);
                    writeCursor++;
                }
                opaqueSpans.Add((m, baseInst, bucket.Count));
            }

            var overlaySpans = new List<(int MeshIndex, int BaseInstance, int Count)>();
            for (int m = 0; m < meshCount; m++)
            {
                var bucket = overlayBuckets[m];
                if (bucket.Count == 0) continue;
                int baseInst = writeCursor;
                for (int k = 0; k < bucket.Count; k++)
                {
                    WriteInstanceToBuffer(bucket[k], sceneInstanceScratch, writeCursor * InstanceFloatStride);
                    writeCursor++;
                }
                overlaySpans.Add((m, baseInst, bucket.Count));
            }

            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(writeCursor * InstanceByteStride), sceneInstanceScratch, BufferUsageHint.StreamDraw);

            // Disable backface culling so left-handed / negative-scale mirrored Unity meshes never vanish
            GL.Disable(EnableCap.CullFace);
            GL.UseProgram(pgmSceneInstancedID);

            var glView = ToOpenTkMatrix(sysView);
            var glProj = ToOpenTkMatrix(sysProj);
            GL.UniformMatrix4(uniformViewMatrixSceneInstanced, false, ref glView);
            GL.UniformMatrix4(uniformProjMatrixSceneInstanced, false, ref glProj);

            // 1) Opaque instanced pass (1 GL.DrawElementsInstanced call per unique visible mesh!)
            GL.DepthMask(true);
            for (int i = 0; i < opaqueSpans.Count; i++)
            {
                var span = opaqueSpans[i];
                DrawInstancedMeshSpan(gpuMeshes[span.MeshIndex], span.BaseInstance, span.Count);
            }

            // 2) Translucent colliders / inactive overlays pass
            if (overlaySpans.Count > 0)
            {
                GL.DepthMask(false);
                GL.Enable(EnableCap.PolygonOffsetFill);
                GL.PolygonOffset(-1.5f, -1.5f);
                for (int i = 0; i < overlaySpans.Count; i++)
                {
                    var span = overlaySpans[i];
                    DrawInstancedMeshSpan(gpuMeshes[span.MeshIndex], span.BaseInstance, span.Count);
                }
                GL.Disable(EnableCap.PolygonOffsetFill);
                GL.DepthMask(true);
            }

            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void DrawInstancedMeshSpan(SceneUniqueGpuMesh gpuMesh, int baseInstance, int instanceCount)
        {
            GL.BindVertexArray(gpuMesh.Vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            IntPtr baseByteOffset = (IntPtr)(baseInstance * InstanceByteStride);
            GL.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 0);
            GL.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 16);
            GL.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 32);
            GL.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 48);
            GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 64);

            GL.DrawElementsInstanced(PrimitiveType.Triangles, gpuMesh.IndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero, instanceCount);
        }

        private void EnsureSceneBucketScratch(int meshCount)
        {
            if (opaqueBucketsScratch == null || opaqueBucketsScratch.Length < meshCount)
            {
                opaqueBucketsScratch = new List<Scene3DRenderItem>[meshCount];
                overlayBucketsScratch = new List<Scene3DRenderItem>[meshCount];
                for (int i = 0; i < meshCount; i++)
                {
                    opaqueBucketsScratch[i] = new List<Scene3DRenderItem>(4);
                    overlayBucketsScratch[i] = new List<Scene3DRenderItem>(2);
                }
            }
        }

        private static void WriteInstanceToBuffer(Scene3DRenderItem item, float[] dst, int offset)
        {
            var m = item.WorldMatrix;
            // Row-vector System.Numerics.Matrix4x4 memory layout matches GLSL column-major mat4 directly
            dst[offset + 0] = m.M11; dst[offset + 1] = m.M12; dst[offset + 2] = m.M13; dst[offset + 3] = m.M14;
            dst[offset + 4] = m.M21; dst[offset + 5] = m.M22; dst[offset + 6] = m.M23; dst[offset + 7] = m.M24;
            dst[offset + 8] = m.M31; dst[offset + 9] = m.M32; dst[offset + 10] = m.M33; dst[offset + 11] = m.M34;
            dst[offset + 12] = m.M41; dst[offset + 13] = m.M42; dst[offset + 14] = m.M43; dst[offset + 15] = m.M44;

            var t = item.Tint;
            dst[offset + 16] = t.X;
            dst[offset + 17] = t.Y;
            dst[offset + 18] = t.Z;
            dst[offset + 19] = t.W;
        }

        private static PreparedUniqueMeshCpu BuildUniqueMeshCpuPayload(Scene3DUniqueMesh unique)
        {
            if (unique.SourceMesh != null)
            {
                var mesh = unique.SourceMesh;
                mesh.EnsureProcessed();
                if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
                {
                    return new PreparedUniqueMeshCpu();
                }

                int vCount = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / 3);
                bool hasNormals = mesh.m_Normals != null && mesh.m_Normals.Length >= vCount * 3;
                var verts = new float[vCount * 6];
                for (int v = 0; v < vCount; v++)
                {
                    verts[v * 6 + 0] = mesh.m_Vertices[v * 3 + 0];
                    verts[v * 6 + 1] = mesh.m_Vertices[v * 3 + 1];
                    verts[v * 6 + 2] = mesh.m_Vertices[v * 3 + 2];
                    if (hasNormals)
                    {
                        verts[v * 6 + 3] = mesh.m_Normals![v * 3 + 0];
                        verts[v * 6 + 4] = mesh.m_Normals[v * 3 + 1];
                        verts[v * 6 + 5] = mesh.m_Normals[v * 3 + 2];
                    }
                    else
                    {
                        verts[v * 6 + 3] = 0f;
                        verts[v * 6 + 4] = 1f;
                        verts[v * 6 + 5] = 0f;
                    }
                }

                int[] indices = ExtractMeshSubMeshIndices(mesh, unique.FirstSubMesh, unique.SubMeshCount, vCount);
                if (!hasNormals && indices.Length >= 3)
                {
                    ComputeSmoothNormalsInPlace(verts, indices);
                }

                return new PreparedUniqueMeshCpu
                {
                    InterleavedPosNorm = verts,
                    Indices = indices
                };
            }

            if (unique.ColliderGeometry != null)
            {
                var geom = unique.ColliderGeometry;
                int vCount = geom.Positions.Length;
                if (vCount == 0 || geom.TriangleIndices.Length < 3)
                {
                    return new PreparedUniqueMeshCpu();
                }

                var verts = new float[vCount * 6];
                for (int v = 0; v < vCount; v++)
                {
                    verts[v * 6 + 0] = geom.Positions[v].X;
                    verts[v * 6 + 1] = geom.Positions[v].Y;
                    verts[v * 6 + 2] = geom.Positions[v].Z;
                    if (v < geom.Normals.Length)
                    {
                        verts[v * 6 + 3] = geom.Normals[v].X;
                        verts[v * 6 + 4] = geom.Normals[v].Y;
                        verts[v * 6 + 5] = geom.Normals[v].Z;
                    }
                    else
                    {
                        verts[v * 6 + 3] = 0f;
                        verts[v * 6 + 4] = 1f;
                        verts[v * 6 + 5] = 0f;
                    }
                }

                var validIndices = new List<int>(geom.TriangleIndices.Length);
                for (int i = 0; i + 2 < geom.TriangleIndices.Length; i += 3)
                {
                    int i0 = geom.TriangleIndices[i + 0];
                    int i1 = geom.TriangleIndices[i + 1];
                    int i2 = geom.TriangleIndices[i + 2];
                    if ((uint)i0 < (uint)vCount && (uint)i1 < (uint)vCount && (uint)i2 < (uint)vCount)
                    {
                        validIndices.Add(i0);
                        validIndices.Add(i1);
                        validIndices.Add(i2);
                    }
                }

                return new PreparedUniqueMeshCpu
                {
                    InterleavedPosNorm = verts,
                    Indices = validIndices.ToArray()
                };
            }

            return new PreparedUniqueMeshCpu();
        }

        private static int[] ExtractMeshSubMeshIndices(Mesh mesh, int firstSubMesh, int subMeshCount, int vertexCount)
        {
            var src = mesh.m_Indices;
            if (src == null || src.Count < 3) return Array.Empty<int>();

            if (subMeshCount > 0 && mesh.m_SubMeshes != null && firstSubMesh < mesh.m_SubMeshes.Length)
            {
                // Sum triangle offsets before firstSubMesh and copy ONLY [firstSubMesh .. firstSubMesh + subMeshCount)
                int indexCursor = 0;
                int endSub = Math.Min(mesh.m_SubMeshes.Length, firstSubMesh + subMeshCount);
                var sliced = new List<int>();
                for (int s = 0; s < endSub; s++)
                {
                    int count = (int)(mesh.m_SubMeshes[s].indexCount / 3) * 3;
                    if (s >= firstSubMesh)
                    {
                        int limit = Math.Min(src.Count, indexCursor + count);
                        for (int i = indexCursor; i + 2 < limit; i += 3)
                        {
                            uint i0 = src[i + 0];
                            uint i1 = src[i + 1];
                            uint i2 = src[i + 2];
                            if (i0 < (uint)vertexCount && i1 < (uint)vertexCount && i2 < (uint)vertexCount)
                            {
                                sliced.Add((int)i0);
                                sliced.Add((int)i1);
                                sliced.Add((int)i2);
                            }
                        }
                    }
                    indexCursor += count;
                }
                if (sliced.Count >= 3) return sliced.ToArray();
            }

            var all = new List<int>(src.Count);
            for (int i = 0; i + 2 < src.Count; i += 3)
            {
                uint i0 = src[i + 0];
                uint i1 = src[i + 1];
                uint i2 = src[i + 2];
                if (i0 < (uint)vertexCount && i1 < (uint)vertexCount && i2 < (uint)vertexCount)
                {
                    all.Add((int)i0);
                    all.Add((int)i1);
                    all.Add((int)i2);
                }
            }
            return all.ToArray();
        }

        private static void ComputeSmoothNormalsInPlace(float[] interleaved, int[] indices)
        {
            int vCount = interleaved.Length / 6;
            for (int v = 0; v < vCount; v++)
            {
                interleaved[v * 6 + 3] = 0f;
                interleaved[v * 6 + 4] = 0f;
                interleaved[v * 6 + 5] = 0f;
            }

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i] * 6;
                int b = indices[i + 1] * 6;
                int c = indices[i + 2] * 6;

                float e1x = interleaved[b] - interleaved[a];
                float e1y = interleaved[b + 1] - interleaved[a + 1];
                float e1z = interleaved[b + 2] - interleaved[a + 2];
                float e2x = interleaved[c] - interleaved[a];
                float e2y = interleaved[c + 1] - interleaved[a + 1];
                float e2z = interleaved[c + 2] - interleaved[a + 2];

                float nx = e1y * e2z - e1z * e2y;
                float ny = e1z * e2x - e1x * e2z;
                float nz = e1x * e2y - e1y * e2x;

                interleaved[a + 3] += nx; interleaved[a + 4] += ny; interleaved[a + 5] += nz;
                interleaved[b + 3] += nx; interleaved[b + 4] += ny; interleaved[b + 5] += nz;
                interleaved[c + 3] += nx; interleaved[c + 4] += ny; interleaved[c + 5] += nz;
            }

            for (int v = 0; v < vCount; v++)
            {
                int o = v * 6 + 3;
                float x = interleaved[o], y = interleaved[o + 1], z = interleaved[o + 2];
                float len = MathF.Sqrt(x * x + y * y + z * z);
                if (len > 1e-6f)
                {
                    interleaved[o] = x / len;
                    interleaved[o + 1] = y / len;
                    interleaved[o + 2] = z / len;
                }
                else
                {
                    interleaved[o] = 0f;
                    interleaved[o + 1] = 1f;
                    interleaved[o + 2] = 0f;
                }
            }
        }

        private static Matrix4 ToOpenTkMatrix(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }
}

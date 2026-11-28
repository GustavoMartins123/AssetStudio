#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Vector2 = OpenTK.Mathematics.Vector2;
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        private sealed record SceneGpuBatch(
            Scene3DRenderItem Item,
            int IndexOffsetElements,
            int IndexCount);

        private bool isScene3DMode;
        private SceneGpuBatch[]? sceneGpuBatches;
        private Scene3DPreviewSnapshot? activeSceneSnapshot;
        private Scene3DPreviewViewModel? activeSceneViewModel;
        private readonly FreeFlyCameraState sceneFreeCamera = new();
        private int lastReportedVisible = -1;
        private int lastReportedFrustumCulled = -1;
        private int lastReportedFilterCulled = -1;

        internal bool IsFreeCameraActive => isScene3DMode && (activeSceneViewModel?.IsFreeCameraEnabled ?? true);

        public void LoadFullScene3D(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(viewModel);

            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: true);

            activeSceneSnapshot = snapshot;
            activeSceneViewModel = viewModel;
            isScene3DMode = true;
            lastReportedVisible = -1;
            lastReportedFrustumCulled = -1;
            lastReportedFilterCulled = -1;

            sceneFreeCamera.FocusBounds(snapshot.BoundsMin, snapshot.BoundsMax);
            viewModel.CameraMoveSpeed = sceneFreeCamera.MoveSpeed;
            viewModel.UpdateCameraReadout(sceneFreeCamera.Position);

            int currentLoadId = ++meshLoadCounter;

            System.Threading.Tasks.Task.Run(() =>
            {
                var positions = new List<Vector3>();
                var normals = new List<Vector3>();
                var colors = new List<Vector4>();
                var indices = new List<int>();
                var batches = new List<SceneGpuBatch>(snapshot.Items.Count);

                foreach (var item in snapshot.Items)
                {
                    if (currentLoadId != meshLoadCounter) return;

                    int baseVertex = positions.Count;
                    int indexStart = indices.Count;
                    var world = item.WorldMatrix;
                    System.Numerics.Matrix4x4.Invert(world, out var invWorld);
                    var normalMat = System.Numerics.Matrix4x4.Transpose(invWorld);
                    var color = new Vector4(item.Tint.X, item.Tint.Y, item.Tint.Z, item.Tint.W);

                    if (!item.IsCollider && item.SourceMesh != null)
                    {
                        var mesh = item.SourceMesh;
                        mesh.EnsureProcessed();
                        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
                            continue;

                        int vCount = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / 3);
                        bool hasNorm = mesh.m_Normals != null && mesh.m_Normals.Length >= vCount * 3;
                        for (int v = 0; v < vCount; v++)
                        {
                            var lp = new System.Numerics.Vector3(
                                mesh.m_Vertices[v * 3 + 0],
                                mesh.m_Vertices[v * 3 + 1],
                                mesh.m_Vertices[v * 3 + 2]);
                            var wp = System.Numerics.Vector3.Transform(lp, world);
                            positions.Add(new Vector3(wp.X, wp.Y, wp.Z));

                            System.Numerics.Vector3 wn;
                            if (hasNorm)
                            {
                                var ln = new System.Numerics.Vector3(
                                    mesh.m_Normals![v * 3 + 0],
                                    mesh.m_Normals[v * 3 + 1],
                                    mesh.m_Normals[v * 3 + 2]);
                                wn = System.Numerics.Vector3.TransformNormal(ln, normalMat);
                                wn = wn.LengthSquared() > 1e-8f ? System.Numerics.Vector3.Normalize(wn) : System.Numerics.Vector3.UnitY;
                            }
                            else
                            {
                                wn = System.Numerics.Vector3.UnitY;
                            }
                            normals.Add(new Vector3(wn.X, wn.Y, wn.Z));
                            colors.Add(color);
                        }

                        for (int i = 0; i + 2 < mesh.m_Indices.Count; i += 3)
                        {
                            uint i0 = mesh.m_Indices[i + 0];
                            uint i1 = mesh.m_Indices[i + 1];
                            uint i2 = mesh.m_Indices[i + 2];
                            if (i0 < (uint)vCount && i1 < (uint)vCount && i2 < (uint)vCount)
                            {
                                indices.Add(baseVertex + (int)i0);
                                indices.Add(baseVertex + (int)i1);
                                indices.Add(baseVertex + (int)i2);
                            }
                        }
                    }
                    else if (item.IsCollider && item.ColliderGeometry != null)
                    {
                        var geom = item.ColliderGeometry;
                        for (int v = 0; v < geom.Positions.Length; v++)
                        {
                            var lp = new System.Numerics.Vector3(geom.Positions[v].X, geom.Positions[v].Y, geom.Positions[v].Z);
                            var wp = System.Numerics.Vector3.Transform(lp, world);
                            positions.Add(new Vector3(wp.X, wp.Y, wp.Z));

                            var ln = v < geom.Normals.Length
                                ? new System.Numerics.Vector3(geom.Normals[v].X, geom.Normals[v].Y, geom.Normals[v].Z)
                                : System.Numerics.Vector3.UnitY;
                            var wn = System.Numerics.Vector3.TransformNormal(ln, normalMat);
                            wn = wn.LengthSquared() > 1e-8f ? System.Numerics.Vector3.Normalize(wn) : System.Numerics.Vector3.UnitY;
                            normals.Add(new Vector3(wn.X, wn.Y, wn.Z));
                            colors.Add(color);
                        }

                        for (int i = 0; i + 2 < geom.TriangleIndices.Length; i += 3)
                        {
                            int i0 = geom.TriangleIndices[i + 0];
                            int i1 = geom.TriangleIndices[i + 1];
                            int i2 = geom.TriangleIndices[i + 2];
                            if ((uint)i0 < (uint)geom.Positions.Length && (uint)i1 < (uint)geom.Positions.Length && (uint)i2 < (uint)geom.Positions.Length)
                            {
                                indices.Add(baseVertex + i0);
                                indices.Add(baseVertex + i1);
                                indices.Add(baseVertex + i2);
                            }
                        }
                    }

                    int addedIndices = indices.Count - indexStart;
                    if (addedIndices >= 3)
                    {
                        batches.Add(new SceneGpuBatch(item, indexStart, addedIndices));
                    }
                }

                var posArr = positions.ToArray();
                var normArr = normals.ToArray();
                var colArr = colors.ToArray();
                var idxArr = indices.ToArray();
                var batchArr = batches.ToArray();
                var calcNormals = idxArr.Length > 0 ? BuildCalculatedNormals(posArr, idxArr) : Array.Empty<Vector3>();
                var orbitModelMat = posArr.Length > 0
                    ? CreatePreviewModelMatrix(
                        new Vector3(snapshot.BoundsMin.X, snapshot.BoundsMin.Y, snapshot.BoundsMin.Z),
                        new Vector3(snapshot.BoundsMax.X, snapshot.BoundsMax.Y, snapshot.BoundsMax.Z))
                    : Matrix4.Identity;

                Dispatcher.UIThread.Post(() =>
                {
                    if (currentLoadId != meshLoadCounter) return;

                    vertexData = posArr;
                    normalData = normArr;
                    normal2Data = calcNormals;
                    colorData = colArr;
                    uvData = null;
                    indiceData = idxArr;
                    previewSubMeshIndexCounts = null;
                    sceneGpuBatches = batchArr;
                    SetInitialPreviewFrame(CreateUnityAutoViewMatrix(), orbitModelMat);
                    vao = 0;
                    vaoWireframe = 0;
                    RequestNextFrameRendering();
                    MeshGeometryLoaded?.Invoke(false);
                });
            });
        }

        public void ResetSceneFreeCamera()
        {
            if (activeSceneSnapshot != null)
            {
                sceneFreeCamera.FocusBounds(activeSceneSnapshot.BoundsMin, activeSceneSnapshot.BoundsMax);
                if (activeSceneViewModel != null)
                {
                    activeSceneViewModel.CameraMoveSpeed = sceneFreeCamera.MoveSpeed;
                    activeSceneViewModel.UpdateCameraReadout(sceneFreeCamera.Position);
                }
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
            isScene3DMode = false;
            sceneGpuBatches = null;
            activeSceneSnapshot = null;
            activeSceneViewModel = null;
        }

        private void RenderFullScene3DPass()
        {
            var batches = sceneGpuBatches;
            var vm = activeSceneViewModel;
            if (batches == null || vm == null || indiceData == null || indiceData.Length == 0)
            {
                return;
            }

            float width = (float)Math.Max(1.0, Bounds.Width);
            float height = (float)Math.Max(1.0, Bounds.Height);
            float aspect = width / height;

            Matrix4 savedModel = modelMatrixData;
            Matrix4 savedView = viewMatrixData;
            Matrix4 savedProj = projMatrixData;

            try
            {
                ViewFrustum? frustum = null;
                if (vm.IsFreeCameraEnabled)
                {
                    sceneFreeCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
                    var sysView = sceneFreeCamera.ComputeViewMatrix();
                    var sysProj = sceneFreeCamera.ComputeProjectionMatrix(aspect);
                    modelMatrixData = Matrix4.Identity;
                    viewMatrixData = ToOpenTkMatrix(sysView);
                    projMatrixData = ToOpenTkMatrix(sysProj);
                    if (vm.EnableFrustumCulling)
                    {
                        frustum = ViewFrustum.FromViewProjection(sysView * sysProj);
                    }
                }
                else if (vm.EnableFrustumCulling)
                {
                    var mvp = ToSystemMatrix(modelMatrixData) * ToSystemMatrix(viewMatrixData) * ToSystemMatrix(projMatrixData);
                    frustum = ViewFrustum.FromViewProjection(mvp);
                }

                var filters = vm.CreateFilterOptions();
                var opaqueBatches = new List<SceneGpuBatch>(batches.Length);
                var overlayBatches = new List<SceneGpuBatch>();
                int culledFrustum = 0;
                int culledFilter = 0;

                for (int i = 0; i < batches.Length; i++)
                {
                    var batch = batches[i];
                    if (!Scene3DSceneBuilder.PassesFilter(batch.Item, filters))
                    {
                        culledFilter++;
                        continue;
                    }

                    if (frustum.HasValue && !frustum.Value.IntersectsAabb(batch.Item.WorldMin, batch.Item.WorldMax))
                    {
                        culledFrustum++;
                        continue;
                    }

                    if (batch.Item.IsCollider || !batch.Item.IsActive)
                    {
                        overlayBatches.Add(batch);
                    }
                    else
                    {
                        opaqueBatches.Add(batch);
                    }
                }

                int visibleTotal = opaqueBatches.Count + overlayBatches.Count;
                if (visibleTotal != lastReportedVisible || culledFrustum != lastReportedFrustumCulled || culledFilter != lastReportedFilterCulled)
                {
                    lastReportedVisible = visibleTotal;
                    lastReportedFrustumCulled = culledFrustum;
                    lastReportedFilterCulled = culledFilter;
                    var camPos = sceneFreeCamera.Position;
                    Dispatcher.UIThread.Post(() =>
                    {
                        vm.UpdateTelemetry(visibleTotal, culledFrustum, culledFilter);
                        vm.UpdateCameraReadout(camPos);
                    }, DispatcherPriority.Background);
                }

                GL.BindVertexArray(vao);

                // 1. Opaque scene renderers
                GL.DepthMask(true);
                for (int i = 0; i < opaqueBatches.Count; i++)
                {
                    var b = opaqueBatches[i];
                    var tint = new Vector4(b.Item.Tint.X, b.Item.Tint.Y, b.Item.Tint.Z, b.Item.Tint.W);
                    BindMeshShaderProgram(0, tint);
                    GL.DrawElements(PrimitiveType.Triangles, b.IndexCount, DrawElementsType.UnsignedInt, (IntPtr)(b.IndexOffsetElements * 4));
                }

                // 2. Translucent colliders / inactive overlays
                if (overlayBatches.Count > 0)
                {
                    GL.DepthMask(false);
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    GL.PolygonOffset(-1.5f, -1.5f);
                    for (int i = 0; i < overlayBatches.Count; i++)
                    {
                        var b = overlayBatches[i];
                        var tint = new Vector4(b.Item.Tint.X, b.Item.Tint.Y, b.Item.Tint.Z, b.Item.Tint.W);
                        BindMeshShaderProgram(0, tint);
                        GL.DrawElements(PrimitiveType.Triangles, b.IndexCount, DrawElementsType.UnsignedInt, (IntPtr)(b.IndexOffsetElements * 4));
                    }
                    GL.Disable(EnableCap.PolygonOffsetFill);
                    GL.DepthMask(true);
                }
            }
            finally
            {
                modelMatrixData = savedModel;
                viewMatrixData = savedView;
                projMatrixData = savedProj;
            }
        }

        private static Matrix4 ToOpenTkMatrix(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);

        private static System.Numerics.Matrix4x4 ToSystemMatrix(Matrix4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        // --- HDRP 14 DecalProjector Pipeline (_DecalPrepassTexture + DBufferProjector + ForwardEmissive) ---

        private readonly record struct VisibleHdrpProjector(
            int OriginalIndex,
            int MaterialKey,
            Scene3DHdrpDecalProjectorInfo Projector,
            Mat4 NormalToWorld,
            float DrawOrder,
            bool HasEmissive);

        private static readonly Comparison<VisibleHdrpProjector> VisibleHdrpProjectorComparison = static (a, b) =>
        {
            int cmp = a.DrawOrder.CompareTo(b.DrawOrder);
            return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        };

        private Scene3DHdrpDecalProjectorDraw[] _hdrpDecalProjectors = [];
        private readonly List<VisibleHdrpProjector> _visibleHdrpProjectorsScratch = new();
        private bool _anyVisibleHdrpEmissiveProjector;
        private SceneMesh _hdrpDecalCubeMesh;
        private bool _hdrpDecalCubeInitialized;
        private GpuTextureHandle _hdrpDecalPrepassTexture;
        private int _hdrpDecalPrepassWidth;
        private int _hdrpDecalPrepassHeight;

        public void SetHdrpDecalProjectors(IReadOnlyList<Scene3DHdrpDecalProjectorDraw>? projectors)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (projectors == null || projectors.Count == 0)
            {
                _hdrpDecalProjectors = [];
                return;
            }

            var copy = new Scene3DHdrpDecalProjectorDraw[projectors.Count];
            for (int i = 0; i < projectors.Count; i++)
            {
                copy[i] = projectors[i];
            }
            _hdrpDecalProjectors = copy;
        }

        private void EnsureHdrpDecalCubeMesh()
        {
            if (_hdrpDecalCubeInitialized)
            {
                return;
            }

            // Unit cube [-0.5, +0.5]^3 with outward-facing Unity LH winding (so Cull=Front draws backfaces)
            // and COLOR0 = (1, 1, 1, 1) for shader dissolve compatibility.
            const float h = 0.5f;
            Vec3[] corners =
            [
                new(-h, -h, -h), new( h, -h, -h), new( h,  h, -h), new(-h,  h, -h),
                new(-h, -h,  h), new( h, -h,  h), new( h,  h,  h), new(-h,  h,  h)
            ];
            var vertices = new ShaderPreviewRenderer.Vertex[8];
            for (int i = 0; i < 8; i++)
            {
                var p = corners[i];
                vertices[i] = new ShaderPreviewRenderer.Vertex(
                    new Vec4(p, 1f),
                    new Vec4(Vec3.Normalize(p), 0f),
                    new Vec4(1f, 0f, 0f, 1f),
                    Vec4.One,
                    Vec4.Zero,
                    BlendWeights: Vec4.UnitX);
            }
            uint[] indices =
            [
                0, 1, 2, 0, 2, 3,
                4, 6, 5, 4, 7, 6,
                0, 4, 5, 0, 5, 1,
                3, 2, 6, 3, 6, 7,
                0, 3, 7, 0, 7, 4,
                1, 5, 6, 1, 6, 2
            ];

            _hdrpDecalCubeMesh = CreateSceneMesh(vertices, indices, new Vec3(-h), new Vec3(h));
            _hdrpDecalCubeInitialized = true;
        }

        private void EnsureHdrpDecalPrepassTexture(int width, int height)
        {
            if (_hdrpDecalPrepassTexture.IsValid && _hdrpDecalPrepassWidth == width && _hdrpDecalPrepassHeight == height)
            {
                return;
            }

            ReleaseTexture(_hdrpDecalPrepassTexture);
            _hdrpDecalPrepassTexture = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                ArraySize: 1));
            _hdrpDecalPrepassWidth = width;
            _hdrpDecalPrepassHeight = height;
        }

        private void CollectVisibleHdrpDecalProjectors(SceneFrameContext frame, Scene3DHdrpFrameSettings? hdrpSettings)
        {
            _visibleHdrpProjectorsScratch.Clear();
            _anyVisibleHdrpEmissiveProjector = false;
            var projectors = _hdrpDecalProjectors;
            if (projectors.Length == 0)
            {
                return;
            }

            if (hdrpSettings is { Decals: false })
            {
                return;
            }

            float globalDrawDist = hdrpSettings is { DecalDrawDistance: > 0f } s ? s.DecalDrawDistance : 1000f;
            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);

            for (int i = 0; i < projectors.Length; i++)
            {
                var entry = projectors[i];
                if (entry.Projector == null
                    || !TryGetMaterial(entry.MaterialKey, out var mat)
                    || !mat.IsHdrpDecalProjector)
                {
                    continue;
                }

                var proj = entry.Projector;
                if (!SceneVisibility.AabbIntersectsFrustum(proj.WorldBoundsMinLH, proj.WorldBoundsMaxLH, frustumPlanes))
                {
                    continue;
                }

                float matBlend = mat.Scene.Values.TryGetValue("_DecalBlend", out var dbv) ? dbv.X : 1f;
                if (!HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
                    in proj, frame.Eye, globalDrawDist, matBlend, out var normalToWorld, out _))
                {
                    continue;
                }

                float drawOrder = mat.Scene.Values.TryGetValue("_DrawOrder", out var ov) ? ov.X : 0f;
                bool hasEmissive = mat.HdrpDecalEmissivePass != null;
                _anyVisibleHdrpEmissiveProjector |= hasEmissive;
                _visibleHdrpProjectorsScratch.Add(new VisibleHdrpProjector(
                    i, entry.MaterialKey, proj, normalToWorld, drawOrder, hasEmissive));
            }

            if (_visibleHdrpProjectorsScratch.Count > 1)
            {
                _visibleHdrpProjectorsScratch.Sort(VisibleHdrpProjectorComparison);
            }
        }

        private readonly List<int> _hdrpDecalPrepassIndicesScratch = new();

        private void DrawHdrpDecalBufferPrepass(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool writeDecalBuffer,
            ReadOnlySpan<Vec4> frustumPlanes,
            bool useRayBoxCull,
            Vec3 unionRayMin,
            Vec3 unionRayMax)
        {
            if (items.Count == 0)
            {
                return;
            }

            var span = CollectionsMarshal.AsSpan(items);
            _hdrpDecalPrepassIndicesScratch.Clear();
            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var item = ref span[i];
                if (item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                bool useWdb = writeDecalBuffer && material.HdrpDecalBufferDepthPass != null;
                var compiledPass = useWdb ? material.HdrpDecalBufferDepthPass : material.HdrpDepthPass;
                if (compiledPass == null) continue;

                ComputeDrawWorldAabb(in item, out var low, out var high);
                if (!SceneVisibility.AabbIntersectsFrustum(low, high, frustumPlanes))
                {
                    continue;
                }
                if (useRayBoxCull && !material.RequiresHdrpDepthPrepass
                    && (high.X < unionRayMin.X || low.X > unionRayMax.X
                        || high.Y < unionRayMin.Y || low.Y > unionRayMax.Y
                        || high.Z < unionRayMin.Z || low.Z > unionRayMax.Z))
                {
                    continue;
                }
                _hdrpDecalPrepassIndicesScratch.Add(i);
            }

            if (_hdrpDecalPrepassIndicesScratch.Count == 0)
            {
                return;
            }

            var idxSpan = CollectionsMarshal.AsSpan(_hdrpDecalPrepassIndicesScratch);
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;

            for (int ci = 0; ci < idxSpan.Length; ci++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[idxSpan[ci]];
                var material = GetMaterialByKey(item.MaterialKey);
                bool useWdb = writeDecalBuffer && material.HdrpDecalBufferDepthPass != null;
                var compiledPass = (useWdb ? material.HdrpDecalBufferDepthPass : material.HdrpDepthPass)!;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                long drawSeq = ++_drawSeq;

                if (allowInstancing && compiledPass.InstancedPass is { MaxBatchInstances: >= 2 } instPass)
                {
                    int batchCount = 1;
                    while (ci + batchCount < idxSpan.Length
                        && batchCount < instPass.MaxBatchInstances
                        && CanBatchRealDepthItems(in item, in span[idxSpan[ci + batchCount]], isMirrored, instPass))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        try
                        {
                            int unusedSlice = 0;
                            DrawInstancedRealBatchCore(
                                colorTarget: useWdb ? _hdrpDecalPrepassTexture : default,
                                material,
                                instPass,
                                in mesh,
                                span,
                                ci,
                                batchCount,
                                isMirrored,
                                ref bindState,
                                frameCtx,
                                ref drawCtx,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: default,
                                additionalColorTargets: null,
                                drawSeq: drawSeq,
                                depthOnly: !useWdb,
                                useRingSlices: false,
                                ref unusedSlice,
                                indexMap: idxSpan);
                            ci += batchCount - 1;
                            continue;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, useWdb ? "HdrpDecalBufferDepth" : "HdrpDepthPrepass")))
                            {
                                Logger.Warning($"HDRP decal prepass skipped: {ex.Message}");
                            }
                        }
                    }
                }

                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                try
                {
                    DrawRealObject(
                        colorTarget: useWdb ? _hdrpDecalPrepassTexture : default,
                        material,
                        compiledPass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        drawSeq: drawSeq,
                        depthOnly: !useWdb);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((item.MaterialKey, useWdb ? "HdrpDecalBufferDepth" : "HdrpDepthPrepass")))
                    {
                        Logger.Warning($"HDRP decal prepass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void DrawVisibleHdrpDecalProjectors(SceneFrameContext frameCtx, CancellationToken token)
        {
            int count = _visibleHdrpProjectorsScratch.Count;
            if (count == 0)
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var vis = _visibleHdrpProjectorsScratch[i];
                var material = GetMaterialByKey(vis.MaterialKey);
                var compiledPass = material.Passes[0];

                var drawCtx = default(DrawContext);
                drawCtx.HdrpDecalNormalToWorld = vis.NormalToWorld;
                drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                var matrixCache = new DrawMatrixCache
                {
                    World = vis.Projector.DecalToWorldLH,
                    IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                };
                long drawSeq = ++_drawSeq;

                try
                {
                    DrawRealObject(
                        _hdrpDBuffer[0],
                        material,
                        compiledPass,
                        in _hdrpDecalCubeMesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        secondaryColorTarget: _hdrpDBuffer[1],
                        additionalColorTargets: _hdrpDecalExtra,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((vis.MaterialKey, "DBufferProjector")))
                    {
                        Logger.Warning($"HDRP DecalProjector pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void DrawHdrpDecalProjectorEmissive(SceneFrameContext frameCtx, CancellationToken token)
        {
            bool hasProjectors = _visibleHdrpProjectorsScratch.Count > 0 && _anyVisibleHdrpEmissiveProjector;
            bool hasMeshDecals = false;
            for (int i = 0; i < _hdrpDecals.Count; i++)
            {
                var item = _hdrpDecals[i];
                if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out var mat) && mat.HdrpDecalEmissivePass != null)
                {
                    hasMeshDecals = true;
                    break;
                }
            }

            if (!hasProjectors && !hasMeshDecals)
            {
                return;
            }

            _device.ClearBindings();
            CopyCameraDepth(CameraDepthViews.Texture2DArray);
            _device.ClearBindings();

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            if (hasProjectors)
            {
                EnsureHdrpDecalCubeMesh();
                for (int i = 0; i < _visibleHdrpProjectorsScratch.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var vis = _visibleHdrpProjectorsScratch[i];
                    if (!vis.HasEmissive) continue;
                    var material = GetMaterialByKey(vis.MaterialKey);
                    var emissivePass = material.HdrpDecalEmissivePass;
                    if (emissivePass == null) continue;

                    var drawCtx = default(DrawContext);
                    drawCtx.HdrpDecalNormalToWorld = vis.NormalToWorld;
                    drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                    var matrixCache = new DrawMatrixCache
                    {
                        World = vis.Projector.DecalToWorldLH,
                        IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                    };
                    long drawSeq = ++_drawSeq;

                    try
                    {
                        DrawRealObject(
                            _target,
                            material,
                            emissivePass,
                            in _hdrpDecalCubeMesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: drawSeq,
                            depthOnly: false);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((vis.MaterialKey, "DecalProjectorForwardEmissive")))
                        {
                            Logger.Warning($"HDRP DecalProjectorForwardEmissive pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            if (hasMeshDecals)
            {
                for (int i = 0; i < _hdrpDecals.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = _hdrpDecals[i];
                    if (item.IsFallbackPbr || !TryGetMaterial(item.MaterialKey, out var material) || material.HdrpDecalEmissivePass is not { } emissivePass)
                    {
                        continue;
                    }

                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = IsMirroredTransform(item.WorldUnity)
                    };
                    long drawSeq = ++_drawSeq;

                    try
                    {
                        DrawRealObject(
                            _target,
                            material,
                            emissivePass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: drawSeq,
                            depthOnly: false);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, "DecalMeshForwardEmissive")))
                        {
                            Logger.Warning($"HDRP DecalMeshForwardEmissive pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            _device.ClearBindings();
        }
    }
}

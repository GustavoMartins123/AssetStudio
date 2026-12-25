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
        // --- URP DepthNormals Prepass, DBuffer (MRT1/2/3), ForwardEmissive & Screen-Space Decals ---

        private readonly record struct VisibleUrpProjector(
            int SourceIndex,
            int MaterialKey,
            Scene3DHdrpDecalProjectorInfo Projector,
            PackedUrpDecalDrawUniforms Uniforms,
            float DrawOrder,
            bool IsDBuffer,
            bool IsScreenSpace,
            bool HasEmissive,
            bool IsEmissiveOnly);

        private static readonly Comparison<VisibleUrpProjector> VisibleUrpProjectorComparison = static (a, b) =>
        {
            int order = a.DrawOrder.CompareTo(b.DrawOrder);
            return order != 0 ? order : a.SourceIndex.CompareTo(b.SourceIndex);
        };

        private Scene3DHdrpDecalProjectorDraw[] _urpDecalProjectors = [];
        private readonly List<VisibleUrpProjector> _visibleUrpProjectorsScratch = new();
        private readonly List<int> _urpDepthNormalsIndicesScratch = new();
        private bool _anyVisibleUrpDBufferProjector;
        private bool _anyVisibleUrpScreenSpaceProjector;
        private bool _anyVisibleUrpEmissiveProjector;
        private readonly GpuTextureHandle[] _urpDBuffer = new GpuTextureHandle[3];
        private GpuTextureHandle[] _urpDBufferExtra = [];
        private int _urpDBufferWidth;
        private int _urpDBufferHeight;
        private int _urpDBufferCount;
        private bool _urpDBufferDirty;
        private GpuTextureHandle _urpCameraNormalsTexture;
        private int _urpCameraNormalsWidth;
        private int _urpCameraNormalsHeight;
        private GpuTextureHandle _urpRenderingLayersTexture;
        private int _urpRenderingLayersWidth;
        private int _urpRenderingLayersHeight;

        public void SetUrpDecalProjectors(IReadOnlyList<Scene3DHdrpDecalProjectorDraw>? projectors)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (projectors == null || projectors.Count == 0)
            {
                _urpDecalProjectors = [];
                return;
            }

            var copy = new Scene3DHdrpDecalProjectorDraw[projectors.Count];
            for (int i = 0; i < projectors.Count; i++)
            {
                copy[i] = projectors[i];
            }
            _urpDecalProjectors = copy;
        }

        private void EnsureUrpDBuffer(int width, int height, int mrtCount)
        {
            int count = Math.Clamp(mrtCount, 1, 3);
            if (_urpDBuffer[0].IsValid
                && _urpDBufferWidth == width
                && _urpDBufferHeight == height
                && _urpDBufferCount >= count)
            {
                return;
            }

            for (int i = 0; i < _urpDBuffer.Length; i++)
            {
                ReleaseTexture(_urpDBuffer[i]);
                _urpDBuffer[i] = default;
            }

            _device.ClearBindings();
            for (int i = 0; i < count; i++)
            {
                _urpDBuffer[i] = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Srgb: i == 0));
                _device.ClearColor(_urpDBuffer[i], UrpDBufferClear[i]);
            }

            _urpDBufferExtra = count >= 3 ? [_urpDBuffer[2]] : [];
            _urpDBufferWidth = width;
            _urpDBufferHeight = height;
            _urpDBufferCount = count;
            _urpDBufferDirty = false;
        }

        private void EnsureUrpDepthNormalsTargets(int width, int height, bool withRenderingLayers)
        {
            if (!_urpCameraNormalsTexture.IsValid || _urpCameraNormalsWidth != width || _urpCameraNormalsHeight != height)
            {
                ReleaseTexture(_urpCameraNormalsTexture);
                _urpCameraNormalsTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _urpCameraNormalsWidth = width;
                _urpCameraNormalsHeight = height;
            }

            if (withRenderingLayers && (!_urpRenderingLayersTexture.IsValid || _urpRenderingLayersWidth != width || _urpRenderingLayersHeight != height))
            {
                ReleaseTexture(_urpRenderingLayersTexture);
                _urpRenderingLayersTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.R8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _urpRenderingLayersWidth = width;
                _urpRenderingLayersHeight = height;
            }
        }

        private void CollectVisibleUrpDecalProjectors(SceneFrameContext frame, Scene3DUrpRendererSettings? urpSettings)
        {
            _visibleUrpProjectorsScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpEmissiveProjector = false;

            var projectors = _urpDecalProjectors;
            if (projectors.Length == 0)
            {
                return;
            }

            float globalDrawDist = urpSettings is { DecalMaxDrawDistance: > 0f } s ? s.DecalMaxDrawDistance : 1000f;
            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);

            for (int i = 0; i < projectors.Length; i++)
            {
                var entry = projectors[i];
                if (entry.Projector == null
                    || !TryGetMaterial(entry.MaterialKey, out var mat)
                    || !mat.IsUrpDecalProjector)
                {
                    continue;
                }

                var proj = entry.Projector;
                if (!SceneVisibility.AabbIntersectsFrustum(proj.WorldBoundsMinLH, proj.WorldBoundsMaxLH, frustumPlanes))
                {
                    continue;
                }

                float matBlend = mat.Scene.Values.TryGetValue("_DecalBlend", out var dbv) ? dbv.X : 1f;
                if (!UrpRenderPipelineProvider.ComputeDecalProjectorDrawParams(
                    in proj, frame.Eye, globalDrawDist, matBlend, out var uniforms))
                {
                    continue;
                }

                float drawOrder = mat.Scene.Values.TryGetValue("_DrawOrder", out var ov) ? ov.X : 0f;
                bool isDBuffer = mat.IsUrpDBufferDecalProjector;
                bool isScreenSpace = mat.IsUrpScreenSpaceDecalProjector;
                bool isEmissiveOnly = mat.IsUrpEmissiveOnlyDecalProjector;
                bool hasEmissive = isEmissiveOnly || mat.UrpDecalEmissivePass != null;

                _anyVisibleUrpDBufferProjector |= isDBuffer;
                _anyVisibleUrpScreenSpaceProjector |= isScreenSpace;
                _anyVisibleUrpEmissiveProjector |= hasEmissive;

                _visibleUrpProjectorsScratch.Add(new VisibleUrpProjector(
                    i, entry.MaterialKey, proj, uniforms, drawOrder, isDBuffer, isScreenSpace, hasEmissive, isEmissiveOnly));
            }

            if (_visibleUrpProjectorsScratch.Count > 1)
            {
                _visibleUrpProjectorsScratch.Sort(VisibleUrpProjectorComparison);
            }
        }

        private void RenderUrpPrepass(
            List<Scene3DShaderDraw> opaqueLinear,
            List<Scene3DShaderDraw> opaqueDeferred,
            SceneFrameContext frameCtx,
            bool anyUrpDepthNormalsMaterial,
            bool anyUrpSamplesCameraNormals,
            CancellationToken token,
            List<Scene3DShaderDraw>? opaqueGamma = null)
        {
            frameCtx.UrpDepthNormalsReady = false;
            frameCtx.UrpRenderingLayersReady = false;
            frameCtx.UrpSsaoReady = false;
            frameCtx.UrpSsaoDirectLightingStrength = 0f;

            if (frameCtx.IsHdrpScene)
            {
                _visibleUrpProjectorsScratch.Clear();
                _anyVisibleUrpDBufferProjector = false;
                _anyVisibleUrpScreenSpaceProjector = false;
                _anyVisibleUrpEmissiveProjector = false;
                return;
            }

            var urpSettings = frameCtx.SceneLighting?.Environment?.UrpSettings;
            CollectVisibleUrpDecalProjectors(frameCtx, urpSettings);

            int requiredDBufferCount = 0;
            if (urpSettings is { UsesDBufferDecals: true })
            {
                requiredDBufferCount = urpSettings.Value.DBufferSurfaceData switch
                {
                    1 => 2,
                    2 => 3,
                    _ => 1
                };
            }
            if (_decalInputs.Contains(DynamicTextureKind.UrpDBuffer2)) requiredDBufferCount = Math.Max(requiredDBufferCount, 3);
            else if (_decalInputs.Contains(DynamicTextureKind.UrpDBuffer1)) requiredDBufferCount = Math.Max(requiredDBufferCount, 2);
            else if (_decalInputs.Contains(DynamicTextureKind.UrpDBuffer0)) requiredDBufferCount = Math.Max(requiredDBufferCount, 1);

            if (_anyVisibleUrpDBufferProjector)
            {
                requiredDBufferCount = Math.Max(requiredDBufferCount, 1);
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.IsDBuffer) continue;
                    var kw = GetMaterialByKey(vis.MaterialKey).Passes[0].Operation.Pass.Keywords;
                    for (int ki = 0; ki < kw.Count; ki++)
                    {
                        if (string.Equals(kw[ki], "_DBUFFER_MRT3", StringComparison.Ordinal)) { requiredDBufferCount = Math.Max(requiredDBufferCount, 3); break; }
                        if (string.Equals(kw[ki], "_DBUFFER_MRT2", StringComparison.Ordinal)) requiredDBufferCount = Math.Max(requiredDBufferCount, 2);
                    }
                }
            }

            if (requiredDBufferCount > 0)
            {
                EnsureUrpDBuffer(frameCtx.Width, frameCtx.Height, requiredDBufferCount);
                if (_urpDBufferDirty)
                {
                    _device.ClearBindings();
                    for (int i = 0; i < _urpDBufferCount; i++)
                    {
                        _device.ClearColor(_urpDBuffer[i], UrpDBufferClear[i]);
                    }
                    _urpDBufferDirty = false;
                }
            }

            bool ssaoEnabled = urpSettings is { SsaoEnabled: true, SsaoIntensity: > 0.001f };
            bool needsDepthNormals = anyUrpDepthNormalsMaterial
                && (ssaoEnabled
                    || _visibleUrpProjectorsScratch.Count > 0
                    || anyUrpSamplesCameraNormals
                    || urpSettings is { RequiresDepthNormalsPrepass: true });

            if (needsDepthNormals)
            {
                bool writeRenderingLayers = urpSettings is { DecalLayers: true };
                EnsureUrpDepthNormalsTargets(frameCtx.Width, frameCtx.Height, writeRenderingLayers);
                _device.ClearBindings();
                _device.ClearColor(_urpCameraNormalsTexture, Vec4.Zero);
                if (writeRenderingLayers)
                {
                    _device.ClearColor(_urpRenderingLayersTexture, Vec4.Zero);
                }

                Span<Vec4> frustumPlanes = stackalloc Vec4[6];
                SceneVisibility.ExtractFrustumPlanes6(in frameCtx.ViewProj, IsReversedZProjection(in frameCtx.RenderProjection), frustumPlanes);
                DrawUrpDepthNormalsPrepass(opaqueLinear, frameCtx, token, writeRenderingLayers, frustumPlanes);
                DrawUrpDepthNormalsPrepass(opaqueDeferred, frameCtx, token, writeRenderingLayers, frustumPlanes);
                if (opaqueGamma is { Count: > 0 })
                {
                    DrawUrpDepthNormalsPrepass(opaqueGamma, frameCtx, token, writeRenderingLayers, frustumPlanes);
                }
                _device.ClearBindings();

                frameCtx.UrpDepthNormalsReady = true;
                frameCtx.UrpRenderingLayersReady = writeRenderingLayers;
            }

            if (ssaoEnabled || _anyVisibleUrpDBufferProjector)
            {
                // Populate depth for opaque URP materials that do not have a DepthNormals pass so
                // both SSAO and DBuffer decals reconstruct depth accurately on every real opaque mesh.
                DrawDepthPrePassForBuiltIn(opaqueLinear, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                DrawDepthPrePassForBuiltIn(opaqueDeferred, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                if (opaqueGamma is { Count: > 0 })
                {
                    DrawDepthPrePassForBuiltIn(opaqueGamma, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                }
                _device.ClearBindings();
            }

            if (ssaoEnabled && urpSettings.HasValue)
            {
                RenderUrpSsao(frameCtx, urpSettings.Value);
            }

            if (_anyVisibleUrpDBufferProjector)
            {
                _device.ClearBindings();
                CopyCameraDepth(CameraDepthViews.Texture2D);
                _device.ClearBindings();

                _urpDBufferDirty = true;
                DrawVisibleUrpDBufferDecalProjectors(frameCtx, token, requiredDBufferCount);
                _device.ClearBindings();
            }
        }

        private void DrawUrpDepthNormalsPrepass(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool writeRenderingLayers,
            ReadOnlySpan<Vec4> frustumPlanes)
        {
            if (items.Count == 0)
            {
                return;
            }

            var span = CollectionsMarshal.AsSpan(items);
            _urpDepthNormalsIndicesScratch.Clear();
            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var item = ref span[i];
                if (item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (material.UrpDepthNormalsPass == null) continue;

                ComputeDrawWorldAabb(in item, out var low, out var high);
                if (!SceneVisibility.AabbIntersectsFrustum(low, high, frustumPlanes))
                {
                    continue;
                }
                _urpDepthNormalsIndicesScratch.Add(i);
            }

            if (_urpDepthNormalsIndicesScratch.Count == 0)
            {
                return;
            }

            var idxSpan = CollectionsMarshal.AsSpan(_urpDepthNormalsIndicesScratch);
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
                var compiledPass = material.UrpDepthNormalsPass!;
                GpuTextureHandle secondaryTarget = writeRenderingLayers && material.UrpDepthNormalsWritesRenderingLayers
                    ? _urpRenderingLayersTexture
                    : default;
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
                                colorTarget: _urpCameraNormalsTexture,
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
                                secondaryColorTarget: secondaryTarget,
                                additionalColorTargets: null,
                                drawSeq: drawSeq,
                                depthOnly: false,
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
                            if (_warnedPassErrors.Add((item.MaterialKey, "UrpDepthNormals")))
                            {
                                Logger.Warning($"URP DepthNormals pass skipped: {ex.Message}");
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
                        colorTarget: _urpCameraNormalsTexture,
                        material,
                        compiledPass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        secondaryColorTarget: secondaryTarget,
                        additionalColorTargets: null,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((item.MaterialKey, "UrpDepthNormals")))
                    {
                        Logger.Warning($"URP DepthNormals pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void DrawVisibleUrpDBufferDecalProjectors(SceneFrameContext frameCtx, CancellationToken token, int mrtCount)
        {
            int count = _visibleUrpProjectorsScratch.Count;
            if (count == 0)
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            GpuTextureHandle secondary = mrtCount >= 2 ? _urpDBuffer[1] : default;
            IReadOnlyList<GpuTextureHandle>? additional = mrtCount >= 3 ? _urpDBufferExtra : null;

            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var vis = _visibleUrpProjectorsScratch[i];
                if (!vis.IsDBuffer) continue;

                var material = GetMaterialByKey(vis.MaterialKey);
                var compiledPass = material.Passes[0];

                var drawCtx = default(DrawContext);
                drawCtx.HdrpDecalNormalToWorld = vis.Uniforms.NormalToWorld;
                drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                drawCtx.HasUrpLightIndices = true;
                drawCtx.UrpLightData = vis.Uniforms.UnityLightData;

                var matrixCache = new DrawMatrixCache
                {
                    World = vis.Projector.DecalToWorldLH,
                    IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                };
                long drawSeq = ++_drawSeq;

                try
                {
                    DrawRealObject(
                        colorTarget: _urpDBuffer[0],
                        material,
                        compiledPass,
                        in _hdrpDecalCubeMesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        secondaryColorTarget: secondary,
                        additionalColorTargets: additional,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDBufferProjector")))
                    {
                        Logger.Warning($"URP DBuffer DecalProjector pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void RenderUrpPostOpaqueDecals(SceneFrameContext frameCtx, CancellationToken token)
        {
            if (frameCtx.IsHdrpScene
                || _visibleUrpProjectorsScratch.Count == 0
                || (!_anyVisibleUrpScreenSpaceProjector && !_anyVisibleUrpEmissiveProjector))
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            _device.ClearBindings();
            CopyCameraDepth(CameraDepthViews.Texture2D);
            _device.ClearBindings();

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            if (_anyVisibleUrpScreenSpaceProjector)
            {
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.IsScreenSpace) continue;

                    var material = GetMaterialByKey(vis.MaterialKey);
                    var compiledPass = material.Passes[0];

                    var drawCtx = default(DrawContext);
                    drawCtx.HdrpDecalNormalToWorld = vis.Uniforms.NormalToWorld;
                    drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                    drawCtx.HasUrpLightIndices = true;
                    drawCtx.UrpLightData = vis.Uniforms.UnityLightData;

                    var matrixCache = new DrawMatrixCache
                    {
                        World = vis.Projector.DecalToWorldLH,
                        IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                    };
                    long drawSeq = ++_drawSeq;

                    try
                    {
                        DrawRealObject(
                            colorTarget: _target,
                            material,
                            compiledPass,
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
                        if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDecalScreenSpaceProjector")))
                        {
                            Logger.Warning($"URP Screen-Space DecalProjector pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            if (_anyVisibleUrpEmissiveProjector)
            {
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.HasEmissive) continue;

                    var material = GetMaterialByKey(vis.MaterialKey);
                    var emissivePass = vis.IsEmissiveOnly ? material.Passes[0] : material.UrpDecalEmissivePass;
                    if (emissivePass == null) continue;

                    var drawCtx = default(DrawContext);
                    drawCtx.HdrpDecalNormalToWorld = vis.Uniforms.NormalToWorld;
                    drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                    drawCtx.HasUrpLightIndices = true;
                    drawCtx.UrpLightData = vis.Uniforms.UnityLightData;

                    var matrixCache = new DrawMatrixCache
                    {
                        World = vis.Projector.DecalToWorldLH,
                        IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                    };
                    long drawSeq = ++_drawSeq;

                    try
                    {
                        DrawRealObject(
                            colorTarget: _target,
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
                        if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDecalProjectorForwardEmissive")))
                        {
                            Logger.Warning($"URP DecalProjectorForwardEmissive pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            _device.ClearBindings();
        }
    }
}

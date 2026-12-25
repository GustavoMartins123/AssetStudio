#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void DrawDepthPrePassForBuiltIn(
            List<Scene3DShaderDraw> builtInOpaques,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool skipUrpDepthNormals = false)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            var span = CollectionsMarshal.AsSpan(builtInOpaques);

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                if (item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (skipUrpDepthNormals && material.UrpDepthNormalsPass != null) continue;
                if (material.Passes.Length == 0) continue;
                var compiledPass = material.Passes[0];
                var pass = compiledPass.Operation.Pass;
                if (!pass.State.ZWrite || material.IsDepthPrepassAlphaTested) continue;

                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);

                if (allowInstancing && compiledPass.InstancedPass is { MaxBatchInstances: >= 2 } instPass)
                {
                    int batchCount = 1;
                    while (i + batchCount < span.Length
                        && batchCount < instPass.MaxBatchInstances
                        && CanBatchRealDepthItems(in item, in span[i + batchCount], isMirrored, instPass))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        var instLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, instPass.Gpu.CanUseSplitDepth20);
                        var instDepthPipe = GetDepthOnlyPipeline(instPass.Operation.Pass, instPass.Gpu, frontCounterClockwise: !isMirrored, instLayout);
                        byte instStencilRef = instPass.Operation.Pass.State.Stencil?.Reference ?? 0;
                        if (!bindState.HasPipeline || bindState.LastPipeline != instDepthPipe || bindState.LastStencilRef != instStencilRef)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _depthTexture,
                                Pipeline: instDepthPipe,
                                ViewportX: vpX,
                                ViewportY: vpY,
                                ViewportWidth: vpW,
                                ViewportHeight: vpH,
                                StencilReference: instStencilRef));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = instDepthPipe;
                            bindState.LastStencilRef = instStencilRef;
                        }
                        BindMeshGeometry(in mesh, instLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                        var instDummyCtx = default(DrawContext);
                        if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in instDummyCtx, ref bindState);
                            if (instPass.Geometry != null)
                            {
                                BindCompiledStageResources(material, instPass, instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in instDummyCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = instPass;
                        }

                        PopulateInstancedBatchMatrixCaches(span, i, batchCount, isMirrored);
                        long instDepthSeq = ++_drawSeq;
                        if (instPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, span, i, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref instDummyCtx, material.IsLinear, ref bindState, trackBindState: true, instDepthSeq);
                        }
                        if (instPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                        {
                            UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry, span, i, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref instDummyCtx, material.IsLinear, ref bindState, trackBindState: true, instDepthSeq);
                        }

                        _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                        LastFrameDrawCallCount++;
                        LastFrameInstancedDrawCallCount++;
                        LastFrameInstancedInstanceCount += batchCount;
                        i += batchCount - 1;
                        continue;
                    }
                }

                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, compiledPass.Gpu.CanUseSplitDepth20);
                var depthPipe = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored, layout);
                byte stencilRef = pass.State.Stencil?.Reference ?? 0;

                if (!bindState.HasPipeline || bindState.LastPipeline != depthPipe || bindState.LastStencilRef != stencilRef)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: _depthTexture,
                        Pipeline: depthPipe,
                        ViewportX: vpX,
                        ViewportY: vpY,
                        ViewportWidth: vpW,
                        ViewportHeight: vpH,
                        StencilReference: stencilRef));
                    bindState.HasPipeline = true;
                    bindState.LastPipeline = depthPipe;
                    bindState.LastStencilRef = stencilRef;
                }

                var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                BindMeshGeometry(in mesh, layout, topology, ref bindState);

                var dummyDrawCtx = default(DrawContext);
                if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                {
                    EnsureMaterialFrameValues(material, frameCtx);
                    BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    if (compiledPass.Hull != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    if (compiledPass.Domain != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    if (compiledPass.Geometry != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    bindState.LastMaterialPass = compiledPass;
                }

                if (compiledPass.Vertex.PerDrawBuffers.Length > 0
                    || (compiledPass.Hull?.PerDrawBuffers.Length > 0)
                    || (compiledPass.Domain?.PerDrawBuffers.Length > 0)
                    || (compiledPass.Geometry?.PerDrawBuffers.Length > 0))
                {
                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    long depthDrawSeq = ++_drawSeq;
                    if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hullStage)
                    {
                        UpdateStagePerDrawBuffers(hullStage, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } domainStage)
                    {
                        UpdateStagePerDrawBuffers(domainStage, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } geometryStage)
                    {
                        UpdateStagePerDrawBuffers(geometryStage, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                }

                _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                LastFrameDrawCallCount++;
            }
        }

        private void DrawBuiltInForwardAddBatch(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass forwardAddPass,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            in SceneMesh mesh,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot)
        {
            if (UsesInstancedDrawing
                && forwardAddPass.InstancedPass is { MaxBatchInstances: >= 2 } instAddPass
                && batchCount <= instAddPass.MaxBatchInstances
                && additionalLights.Count <= MaxBuiltInForwardAddLightsPerDraw)
            {
                bool canBatchAllLights = true;
                int activeLightCount = 0;
                for (int li = 0; li < additionalLights.Count; li++)
                {
                    var light = additionalLights[li];
                    if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                        || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                    {
                        continue;
                    }
                    var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                    float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                    int inRangeCount = 0;
                    for (int b = 0; b < batchCount; b++)
                    {
                        ComputeDrawWorldAabb(in items[startIndex + b], out var minW, out var maxW);
                        float dist = NumericsVector3.Distance(0.5f * (minW + maxW), posLH);
                        if (dist <= range + 0.5f * NumericsVector3.Distance(minW, maxW))
                        {
                            inRangeCount++;
                        }
                    }
                    if (inRangeCount != 0 && inRangeCount != batchCount)
                    {
                        canBatchAllLights = false;
                        break;
                    }
                    if (inRangeCount == batchCount) activeLightCount++;
                }

                if (canBatchAllLights)
                {
                    if (activeLightCount == 0) return;

                    var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, instAddPass.Gpu.CanUseSplitDepth20);
                    var addPipe = GetForwardAddPipeline(instAddPass.Operation.Pass, instAddPass.Gpu, frontCounterClockwise: !isMirrored, addLayout);
                    byte addStencilRef = instAddPass.Operation.Pass.State.Stencil?.Reference ?? 0;
                    if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != addStencilRef)
                    {
                        var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: colorTarget,
                            DepthTarget: _depthTexture,
                            Pipeline: addPipe,
                            ViewportX: vpX,
                            ViewportY: vpY,
                            ViewportWidth: vpW,
                            ViewportHeight: vpH,
                            StencilReference: addStencilRef));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = addPipe;
                        bindState.LastStencilRef = addStencilRef;
                    }
                    BindMeshGeometry(in mesh, addLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                    var drawCtx = default(DrawContext);
                    drawCtx.IsForwardAddPass = true;
                    if (!ReferenceEquals(bindState.LastMaterialPass, instAddPass))
                    {
                        EnsureMaterialFrameValues(material, frameCtx);
                        BindCompiledStageResources(material, instAddPass, instAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            instAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                        BindCompiledStageResources(material, instAddPass, instAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                        if (instAddPass.Geometry != null)
                        {
                            BindCompiledStageResources(material, instAddPass, instAddPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                        }
                        bindState.LastMaterialPass = instAddPass;
                    }

                    PopulateInstancedBatchMatrixCaches(items, startIndex, batchCount, isMirrored);
                    for (int li = 0; li < additionalLights.Count; li++)
                    {
                        var light = additionalLights[li];
                        if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                            || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                        {
                            continue;
                        }
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        ComputeDrawWorldAabb(in items[startIndex], out var minW0, out var maxW0);
                        if (NumericsVector3.Distance(0.5f * (minW0 + maxW0), posLH) > range + 0.5f * NumericsVector3.Distance(minW0, maxW0))
                        {
                            continue;
                        }

                        float intensity = MathF.Max(0f, light.Intensity);
                        var lightColor = material.IsLinear ? SrgbVectorToLinear(light.EffectiveColorRgb) : light.EffectiveColorRgb;
                        drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                        drawCtx.ForwardAddLightColor = new NumericsVector4(lightColor * intensity, 1f);
                        drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                        long addSeq = ++_drawSeq;

                        if (instAddPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                        {
                            UpdateInstancedStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, addSeq);
                        }

                        _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                        LastFrameDrawCallCount++;
                        LastFrameInstancedDrawCallCount++;
                        LastFrameInstancedInstanceCount += batchCount;
                    }
                    return;
                }
            }

            for (int b = 0; b < batchCount; b++)
            {
                ref readonly var addItem = ref items[startIndex + b];
                var matCache = new DrawMatrixCache
                {
                    World = addItem.WorldUnity,
                    IsMirrored = isMirrored
                };
                DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in addItem, in mesh, ref matCache, ref bindState, frameCtx, additionalLights, rebindPerDrawCbSlot);
            }
        }

        private void DrawBuiltInForwardAddPasses(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass forwardAddPass,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot,
            GpuIndirectBufferHandle indirectArgs = default,
            int argByteOffset = 0)
        {
            ComputeDrawWorldAabb(in item, out var minW, out var maxW);
            var centerLH = 0.5f * (minW + maxW);
            float drawRadius = 0.5f * NumericsVector3.Distance(minW, maxW);

            _forwardAddLightsScratch.Clear();
            Span<float> bestScores = stackalloc float[MaxBuiltInForwardAddLightsPerDraw];
            for (int i = 0; i < additionalLights.Count; i++)
            {
                var light = additionalLights[i];
                if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                    || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                {
                    continue;
                }

                var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                float dist = NumericsVector3.Distance(centerLH, posLH);
                if (dist > range + drawRadius)
                {
                    continue;
                }

                float score = light.Intensity / (1f + dist * dist);
                if (_forwardAddLightsScratch.Count < MaxBuiltInForwardAddLightsPerDraw)
                {
                    int insertAt = _forwardAddLightsScratch.Count;
                    _forwardAddLightsScratch.Add(light);
                    while (insertAt > 0 && bestScores[insertAt - 1] < score)
                    {
                        bestScores[insertAt] = bestScores[insertAt - 1];
                        _forwardAddLightsScratch[insertAt] = _forwardAddLightsScratch[insertAt - 1];
                        insertAt--;
                    }
                    bestScores[insertAt] = score;
                    _forwardAddLightsScratch[insertAt] = light;
                }
                else if (score > bestScores[MaxBuiltInForwardAddLightsPerDraw - 1])
                {
                    int insertAt = MaxBuiltInForwardAddLightsPerDraw - 1;
                    while (insertAt > 0 && bestScores[insertAt - 1] < score)
                    {
                        bestScores[insertAt] = bestScores[insertAt - 1];
                        _forwardAddLightsScratch[insertAt] = _forwardAddLightsScratch[insertAt - 1];
                        insertAt--;
                    }
                    bestScores[insertAt] = score;
                    _forwardAddLightsScratch[insertAt] = light;
                }
            }

            if (_forwardAddLightsScratch.Count == 0)
            {
                return;
            }

            var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, forwardAddPass.Gpu.CanUseSplitDepth20);
            var addPipe = GetForwardAddPipeline(forwardAddPass.Operation.Pass, forwardAddPass.Gpu, frontCounterClockwise: !matrixCache.IsMirrored, addLayout);
            byte addStencilRef = forwardAddPass.Operation.Pass.State.Stencil?.Reference ?? 0;
            if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != addStencilRef)
            {
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: addPipe,
                    ViewportX: vpX,
                    ViewportY: vpY,
                    ViewportWidth: vpW,
                    ViewportHeight: vpH,
                    StencilReference: addStencilRef));
                bindState.HasPipeline = true;
                bindState.LastPipeline = addPipe;
                bindState.LastStencilRef = addStencilRef;
            }

            var topology = forwardAddPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, addLayout, topology, ref bindState);

            var drawCtx = default(DrawContext);
            drawCtx.IsForwardAddPass = true;
            if (!ReferenceEquals(bindState.LastMaterialPass, forwardAddPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    forwardAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                if (forwardAddPass.Geometry != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (forwardAddPass.Hull != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (forwardAddPass.Domain != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                bindState.LastMaterialPass = forwardAddPass;
            }

            for (int li = 0; li < _forwardAddLightsScratch.Count; li++)
            {
                var light = _forwardAddLightsScratch[li];
                var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                float intensity = MathF.Max(0f, light.Intensity);
                var lightColor = material.IsLinear ? SrgbVectorToLinear(light.EffectiveColorRgb) : light.EffectiveColorRgb;
                drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                drawCtx.ForwardAddLightColor = new NumericsVector4(lightColor * intensity, 1f);
                drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                long addDrawSeq = ++_drawSeq;

                if (forwardAddPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                {
                    UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                {
                    UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
                }

                if (indirectArgs.IsValid)
                {
                    _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
                    LastIndirectDrawCount++;
                }
                else
                {
                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                }
                LastFrameDrawCallCount++;
            }
        }
    }
}

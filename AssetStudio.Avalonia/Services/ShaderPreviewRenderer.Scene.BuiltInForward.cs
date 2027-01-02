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

internal sealed partial class ShaderPreviewRenderer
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
                var compiledPass = material.DepthOnlyPass ?? (material.Passes.Length > 0 ? material.Passes[0] : null);
                if (compiledPass == null) continue;
                var pass = compiledPass.Operation.Pass;
                bool depthPassAlphaTested = material.IsDepthPrepassAlphaTested
                    || (material.DepthOnlyPass != null && (pass.State.AlphaToMask
                        || pass.Keywords.Contains("_ALPHATEST_ON", StringComparer.Ordinal)
                        || compiledPass.NeedsFragmentInDepth));
                if (!pass.State.ZWrite || depthPassAlphaTested) continue;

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

        private ShaderPreviewRenderer.GpuTexture EnsureDefaultSpotCookieTexture()
        {
            if (_defaultSpotCookieTex.Image.IsValid)
            {
                return _defaultSpotCookieTex;
            }
            var cookie = BuiltInRenderPipelineProvider.CreateDefaultSpotCookieTexture();
            _defaultSpotCookieTex = GetOrUploadSharedTexture(cookie, "__builtin_spot_cookie", generateMips: false, retainReferenceCache: false);
            return _defaultSpotCookieTex;
        }

        private ShaderPreviewRenderer.GpuTexture EnsureDefaultPointLightLutTexture()
        {
            if (_defaultPointLightLutTex.Image.IsValid)
            {
                return _defaultPointLightLutTex;
            }
            const int width = 64;
            var pixels = new byte[width * 4];
            for (int i = 0; i < width; i++)
            {
                float t = (i + 0.5f) / width;
                float atten = 1f / (1f + 25f * t);
                float fade = Math.Clamp((1f - t) / 0.2f, 0f, 1f);
                byte v = (byte)Math.Clamp((int)MathF.Round(atten * fade * 255f), 0, 255);
                int o = i * 4;
                pixels[o] = v;
                pixels[o + 1] = v;
                pixels[o + 2] = v;
                pixels[o + 3] = v;
            }
            var lut = new ShaderPreviewTexture(
                width,
                1,
                MipCount: 1,
                PreviewTextureFormat.Rgba8Unorm,
                BytesPerBlock: 4,
                BlockCompressed: false,
                pixels,
                Filter: 1,
                Wrap: 1,
                Anisotropy: 1,
                MipBias: 0f);
            _defaultPointLightLutTex = GetOrUploadSharedTexture(lut, "__builtin_point_lut", generateMips: false, retainReferenceCache: false);
            return _defaultPointLightLutTex;
        }

        private static bool IsEligibleBuiltInForwardAddLight(
            Scene3DLightInfo? light,
            int drawLayer = 0,
            uint drawRenderingLayerMask = uint.MaxValue,
            int drawLightmapIndex = -1) =>
            light != null
            && light.IsRealtimeContributor
            && light.Kind is LightType.Point or LightType.Spot or LightType.Directional
            && ((uint)drawLayer >= 32u || (light.CullingMask & (1u << drawLayer)) != 0u)
            && !(light.IsSubtractive && drawLightmapIndex >= 0);

        private static readonly Comparison<(float Score, int OriginalIndex, Scene3DLightInfo Light)> ForwardAddLightComparison =
            static (a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
            };

        private static CompiledPass? SelectBuiltInForwardAddPass(SceneMaterial material, LightType kind, out bool useSpotProjection)
        {
            if (kind == LightType.Spot)
            {
                if (material.ForwardAddSpotPass is { } spotPass)
                {
                    useSpotProjection = true;
                    return spotPass;
                }
                useSpotProjection = false;
                return material.ForwardAddPass;
            }
            useSpotProjection = false;
            return kind == LightType.Directional ? material.ForwardAddDirectionalPass : material.ForwardAddPass;
        }

        private void PopulateForwardAddLightContext(
            Scene3DLightInfo light,
            bool isLinear,
            bool useSpotProjection,
            bool usePointCookie,
            ref DrawContext drawCtx)
        {
            float intensity = MathF.Max(0f, light.Intensity);
            var lightColor = isLinear ? light.EffectiveColorLinear : light.EffectiveColorRgb;
            drawCtx.IsForwardAddPass = true;
            drawCtx.ForwardAddLightColor = new NumericsVector4(lightColor * intensity, 1f);

            var cookieRef = light.CookieRef.IsValid ? light.CookieRef : (light.Hdrp?.CookieTextureRef ?? Scene3DAssetRef.Empty);
            var requiredCookieDimension = light.Kind == LightType.Point
                ? ShaderPreviewTextureDimension.Cube
                : ShaderPreviewTextureDimension.Texture2D;
            bool hasAuthoredCookie = TryGetLightCookieTexture(cookieRef, requiredCookieDimension, out var authoredCookie);

            if (light.Kind == LightType.Directional)
            {
                var fwdLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(light.EffectiveDirectionRH, -NumericsVector3.UnitY);
                drawCtx.ForwardAddLightPos = new NumericsVector4(-fwdLH, 0f);
                if (hasAuthoredCookie && (light.CookieSize2D.X > 1e-4f || light.CookieSize2D.Y > 1e-4f))
                {
                    var refUp = MathF.Abs(fwdLH.Y) > 0.99f ? NumericsVector3.UnitZ : NumericsVector3.UnitY;
                    var right = NumericsVector3.Normalize(NumericsVector3.Cross(refUp, fwdLH));
                    var up = NumericsVector3.Cross(fwdLH, right);
                    float sx = light.CookieSize2D.X > 1e-4f ? 1f / light.CookieSize2D.X : 1f;
                    float sy = light.CookieSize2D.Y > 1e-4f ? 1f / light.CookieSize2D.Y : 1f;
                    drawCtx.ForwardAddWorldToLight = new NumericsMatrix4x4(
                        right.X * sx, up.X * sy, fwdLH.X, 0f,
                        right.Y * sx, up.Y * sy, fwdLH.Y, 0f,
                        right.Z * sx, up.Z * sy, fwdLH.Z, 0f,
                        0.5f, 0.5f, 0f, 1f);
                }
                else
                {
                    drawCtx.ForwardAddWorldToLight = NumericsMatrix4x4.Identity;
                }
                drawCtx.ForwardAddSpotDirection = new NumericsVector4(0f, 0f, 1f, 0f);
                drawCtx.ForwardAddSpotCookie = hasAuthoredCookie ? authoredCookie : default;
                drawCtx.ForwardAddRadialLut = default;
                return;
            }

            var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
            float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
            drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
            drawCtx.ForwardAddRadialLut = EnsureDefaultPointLightLutTexture();

            if (light.Kind == LightType.Spot && useSpotProjection)
            {
                float spotAngle = float.IsFinite(light.SpotAngle) && light.SpotAngle > 0f
                    ? Math.Clamp(light.SpotAngle, 1f, 179f)
                    : 45f;
                var fwdLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(light.EffectiveDirectionRH, -NumericsVector3.UnitZ);
                drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildSpotWorldToLightMatrix(
                    light.DirectionOrPositionRH,
                    light.EffectiveDirectionRH,
                    range,
                    spotAngle);
                drawCtx.ForwardAddSpotDirection = new NumericsVector4(-fwdLH, 0f);
                drawCtx.ForwardAddSpotCookie = hasAuthoredCookie ? authoredCookie : EnsureDefaultSpotCookieTexture();
            }
            else
            {
                drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                drawCtx.ForwardAddSpotDirection = new NumericsVector4(0f, 0f, 1f, 0f);
                drawCtx.ForwardAddSpotCookie = usePointCookie && hasAuthoredCookie ? authoredCookie : default;
            }
        }

        private void DrawBuiltInForwardAddBatch(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            in SceneMesh mesh,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot,
            bool transparentAlphaAdd = false)
        {
            if (UsesInstancedDrawing
                && material.ForwardAddPass is { InstancedPass: { MaxBatchInstances: >= 2 } instAddPass }
                && material.AdditionalForwardAddPasses is not { Length: > 0 }
                && batchCount <= instAddPass.MaxBatchInstances)
            {
                bool canBatchAllLights = true;
                int activeLightCount = 0;
                for (int li = 0; li < additionalLights.Count; li++)
                {
                    var light = additionalLights[li];
                    if (light == null
                        || !light.IsRealtimeContributor
                        || light.Kind is not (LightType.Point or LightType.Spot or LightType.Directional))
                    {
                        continue;
                    }
                    int eligibleCount = 0;
                    for (int b = 0; b < batchCount; b++)
                    {
                        ref readonly var bi = ref items[startIndex + b];
                        if (IsEligibleBuiltInForwardAddLight(light, bi.Layer, bi.RenderingLayerMask, bi.LightmapIndex))
                        {
                            eligibleCount++;
                        }
                    }
                    if (eligibleCount == 0)
                    {
                        continue;
                    }
                    if (eligibleCount != batchCount)
                    {
                        canBatchAllLights = false;
                        break;
                    }
                    if (light.Kind != LightType.Point)
                    {
                        canBatchAllLights = false;
                        break;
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
                    var addPipe = GetForwardAddPipeline(instAddPass.Operation.Pass, instAddPass.Gpu, frontCounterClockwise: !isMirrored, addLayout, transparentAlphaAdd);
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
                    drawCtx.ForwardAddRadialLut = EnsureDefaultPointLightLutTexture();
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
                        ref readonly var firstItem = ref items[startIndex];
                        if (!IsEligibleBuiltInForwardAddLight(light, firstItem.Layer, firstItem.RenderingLayerMask, firstItem.LightmapIndex) || light.Kind != LightType.Point)
                        {
                            continue;
                        }
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        ComputeDrawWorldAabb(in firstItem, out var minW0, out var maxW0);
                        if (NumericsVector3.Distance(0.5f * (minW0 + maxW0), posLH) > range + 0.5f * NumericsVector3.Distance(minW0, maxW0))
                        {
                            continue;
                        }

                        bool usePointCookie = instAddPass.Operation.Pass.Keywords.Contains("POINT_COOKIE", StringComparer.Ordinal);
                        PopulateForwardAddLightContext(light, material.IsLinear, useSpotProjection: false, usePointCookie: usePointCookie, ref drawCtx);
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
                DrawBuiltInForwardAddPasses(colorTarget, material, in addItem, in mesh, ref matCache, ref bindState, frameCtx, additionalLights, rebindPerDrawCbSlot, transparentAlphaAdd);
            }
        }

        private void DrawBuiltInForwardAddPasses(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot,
            bool transparentAlphaAdd = false,
            GpuIndirectBufferHandle indirectArgs = default,
            int argByteOffset = 0)
        {
            ComputeDrawWorldAabb(in item, out var minW, out var maxW);
            var centerLH = 0.5f * (minW + maxW);
            float drawRadius = 0.5f * NumericsVector3.Distance(minW, maxW);

            _forwardAddSortScratch.Clear();
            try
            {
                for (int i = 0; i < additionalLights.Count; i++)
                {
                    var light = additionalLights[i];
                    if (!IsEligibleBuiltInForwardAddLight(light, item.Layer, item.RenderingLayerMask, item.LightmapIndex))
                    {
                        continue;
                    }

                    float score;
                    if (light.Kind == LightType.Directional)
                    {
                        score = float.MaxValue;
                    }
                    else
                    {
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        float dist = NumericsVector3.Distance(centerLH, posLH);
                        if (dist > range + drawRadius)
                        {
                            continue;
                        }
                        score = light.Intensity / (1f + dist * dist);
                    }

                    _forwardAddSortScratch.Add((score, i, light));
                }

                if (_forwardAddSortScratch.Count == 0)
                {
                    return;
                }

                if (_forwardAddSortScratch.Count > 1)
                {
                    CollectionsMarshal.AsSpan(_forwardAddSortScratch).Sort(ForwardAddLightComparison);
                }

                var drawCtx = default(DrawContext);
                for (int li = 0; li < _forwardAddSortScratch.Count; li++)
                {
                    var light = _forwardAddSortScratch[li].Light;
                    var selectedPass = SelectBuiltInForwardAddPass(material, light.Kind, out bool useSpotProjection);
                    if (selectedPass == null)
                    {
                        continue;
                    }

                    bool usePointCookie = light.Kind == LightType.Point
                        && selectedPass.Operation.Pass.Keywords.Contains("POINT_COOKIE", StringComparer.Ordinal);
                    PopulateForwardAddLightContext(light, material.IsLinear, useSpotProjection, usePointCookie, ref drawCtx);
                    IssueSingleBuiltInForwardAddPass(
                        colorTarget,
                        material,
                        selectedPass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        rebindPerDrawCbSlot,
                        transparentAlphaAdd,
                        indirectArgs,
                        argByteOffset);

                    if (material.TypedAdditionalForwardAddPasses is { Length: > 0 } typedExtraPasses)
                    {
                        for (int ep = 0; ep < typedExtraPasses.Length; ep++)
                        {
                            var extra = typedExtraPasses[ep];
                            if (extra.Kind == light.Kind && (light.Kind != LightType.Spot || useSpotProjection))
                            {
                                IssueSingleBuiltInForwardAddPass(
                                    colorTarget,
                                    material,
                                    extra.Pass,
                                    in mesh,
                                    ref matrixCache,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    rebindPerDrawCbSlot,
                                    transparentAlphaAdd,
                                    indirectArgs,
                                    argByteOffset);
                            }
                        }
                    }
                    else if (material.AdditionalForwardAddPasses is { Length: > 0 } extraPasses)
                    {
                        for (int ep = 0; ep < extraPasses.Length; ep++)
                        {
                            IssueSingleBuiltInForwardAddPass(
                                colorTarget,
                                material,
                                extraPasses[ep],
                                in mesh,
                                ref matrixCache,
                                ref bindState,
                                frameCtx,
                                ref drawCtx,
                                rebindPerDrawCbSlot,
                                transparentAlphaAdd,
                                indirectArgs,
                                argByteOffset);
                        }
                    }
                }
            }
            finally
            {
                _forwardAddSortScratch.Clear();
            }
        }

        private readonly record struct DeferredForwardAddEntry(
            int PipelineId,
            byte StencilRef,
            int MaterialSlot,
            int PassSlot,
            int LightIndex,
            int MeshKey,
            int SpanStart,
            int BatchCount,
            int OriginalOrder,
            bool IsMirrored,
            bool IsInstancedBatch,
            bool UseSpotProjection,
            bool UsePointCookie,
            SceneMaterial Material,
            CompiledPass Pass,
            int IndirectCount = 0);

        private readonly List<DeferredForwardAddEntry> _deferredForwardAddScratch = new();

        private static readonly Comparison<DeferredForwardAddEntry> DeferredForwardAddComparison =
            static (a, b) =>
            {
                int cmp = a.PipelineId.CompareTo(b.PipelineId);
                if (cmp != 0) return cmp;
                cmp = a.StencilRef.CompareTo(b.StencilRef);
                if (cmp != 0) return cmp;
                cmp = a.MaterialSlot.CompareTo(b.MaterialSlot);
                if (cmp != 0) return cmp;
                cmp = a.PassSlot.CompareTo(b.PassSlot);
                if (cmp != 0) return cmp;
                cmp = a.LightIndex.CompareTo(b.LightIndex);
                if (cmp != 0) return cmp;
                cmp = a.MeshKey.CompareTo(b.MeshKey);
                if (cmp != 0) return cmp;
                return a.OriginalOrder.CompareTo(b.OriginalOrder);
            };

        private static bool CanDeferBuiltInForwardAddPass(CompiledPass passToDraw)
        {
            var state = passToDraw.Operation.Pass.State;
            if (state.Stencil != null)
            {
                return false;
            }
            if (!HasColorBlending(state))
            {
                return true;
            }
            return state.Operation == ShaderPreviewBlendOp.Add
                && state.Destination == ShaderPreviewBlend.One
                && state.Source is ShaderPreviewBlend.One or ShaderPreviewBlend.SrcAlpha;
        }

        private static bool ShouldFlushDeferredForwardAddBeforeFallback(FallbackSceneMaterial fbMat) =>
            !fbMat.PipelineStateKey.ZWrite || fbMat.PipelineStateKey.BlendEnabled;

        private static bool ShouldFlushDeferredForwardAddBeforeReal(SceneMaterial material)
        {
            for (int p = 0; p < material.Passes.Length; p++)
            {
                var state = material.Passes[p].Operation.Pass.State;
                if (!state.ZWrite
                    || HasColorBlending(state)
                    || state.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less)
                    || state.OffsetFactor != 0f
                    || state.OffsetUnits != 0f)
                {
                    return true;
                }
            }
            return false;
        }

        private static int ResolveForwardAddPassSlot(SceneMaterial material, CompiledPass pass)
        {
            if (ReferenceEquals(pass, material.ForwardAddPass)) return 0;
            if (ReferenceEquals(pass, material.ForwardAddSpotPass)) return 1;
            if (ReferenceEquals(pass, material.ForwardAddDirectionalPass)) return 2;
            if (material.ForwardAddPass != null && ReferenceEquals(pass, material.ForwardAddPass.InstancedPass)) return -1;
            if (material.TypedAdditionalForwardAddPasses is { Length: > 0 } typedExtras)
            {
                for (int i = 0; i < typedExtras.Length; i++)
                {
                    if (ReferenceEquals(pass, typedExtras[i].Pass)) return 10 + i;
                }
            }
            else if (material.AdditionalForwardAddPasses is { Length: > 0 } extras)
            {
                for (int i = 0; i < extras.Length; i++)
                {
                    if (ReferenceEquals(pass, extras[i])) return 10 + i;
                }
            }
            return 9;
        }

        private bool TryQueueBuiltInForwardAddBatch(
            SceneMaterial material,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            in SceneMesh mesh,
            IReadOnlyList<Scene3DLightInfo> additionalLights)
        {
            int savedCount = _deferredForwardAddScratch.Count;
            if (UsesInstancedDrawing
                && material.ForwardAddPass is { InstancedPass: { MaxBatchInstances: >= 2 } instAddPass }
                && material.AdditionalForwardAddPasses is not { Length: > 0 }
                && batchCount <= instAddPass.MaxBatchInstances
                && CanDeferBuiltInForwardAddPass(instAddPass))
            {
                bool canBatchAllLights = true;
                int activeLightCount = 0;
                for (int li = 0; li < additionalLights.Count; li++)
                {
                    var light = additionalLights[li];
                    if (light == null
                        || !light.IsRealtimeContributor
                        || light.Kind is not (LightType.Point or LightType.Spot or LightType.Directional))
                    {
                        continue;
                    }
                    int eligibleCount = 0;
                    for (int b = 0; b < batchCount; b++)
                    {
                        ref readonly var bi = ref items[startIndex + b];
                        if (IsEligibleBuiltInForwardAddLight(light, bi.Layer, bi.RenderingLayerMask, bi.LightmapIndex))
                        {
                            eligibleCount++;
                        }
                    }
                    if (eligibleCount == 0)
                    {
                        continue;
                    }
                    if (eligibleCount != batchCount || light.Kind != LightType.Point)
                    {
                        canBatchAllLights = false;
                        break;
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
                    if (activeLightCount == 0) return true;

                    var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, instAddPass.Gpu.CanUseSplitDepth20);
                    var addPipe = GetForwardAddPipeline(instAddPass.Operation.Pass, instAddPass.Gpu, frontCounterClockwise: !isMirrored, addLayout, transparentAlphaAdd: false);
                    byte addStencilRef = instAddPass.Operation.Pass.State.Stencil?.Reference ?? 0;
                    bool usePointCookie = instAddPass.Operation.Pass.Keywords.Contains("POINT_COOKIE", StringComparer.Ordinal);
                    ref readonly var firstItem = ref items[startIndex];
                    ComputeDrawWorldAabb(in firstItem, out var minW0, out var maxW0);
                    var center0 = 0.5f * (minW0 + maxW0);
                    float radius0 = 0.5f * NumericsVector3.Distance(minW0, maxW0);

                    for (int li = 0; li < additionalLights.Count; li++)
                    {
                        var light = additionalLights[li];
                        if (!IsEligibleBuiltInForwardAddLight(light, firstItem.Layer, firstItem.RenderingLayerMask, firstItem.LightmapIndex) || light.Kind != LightType.Point)
                        {
                            continue;
                        }
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        if (NumericsVector3.Distance(center0, posLH) > range + radius0)
                        {
                            continue;
                        }
                        _deferredForwardAddScratch.Add(new DeferredForwardAddEntry(
                            addPipe.Id,
                            addStencilRef,
                            material.DenseSlot,
                            -1,
                            li,
                            firstItem.MeshKey,
                            startIndex,
                            batchCount,
                            _deferredForwardAddScratch.Count,
                            isMirrored,
                            IsInstancedBatch: true,
                            UseSpotProjection: false,
                            UsePointCookie: usePointCookie,
                            material,
                            instAddPass));
                    }
                    return true;
                }
            }

            for (int b = 0; b < batchCount; b++)
            {
                if (!TryQueueBuiltInForwardAddSingle(material, items, startIndex + b, isMirrored, in mesh, additionalLights))
                {
                    _deferredForwardAddScratch.RemoveRange(savedCount, _deferredForwardAddScratch.Count - savedCount);
                    return false;
                }
            }
            return true;
        }

        private bool TryQueueBuiltInForwardAddSingle(
            SceneMaterial material,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int itemSpanIndex,
            bool isMirrored,
            in SceneMesh mesh,
            IReadOnlyList<Scene3DLightInfo> additionalLights)
        {
            int savedCount = _deferredForwardAddScratch.Count;
            ref readonly var item = ref items[itemSpanIndex];
            bool boundsComputed = false;
            NumericsVector3 centerLH = default;
            float drawRadius = 0f;

            for (int li = 0; li < additionalLights.Count; li++)
            {
                var light = additionalLights[li];
                if (!IsEligibleBuiltInForwardAddLight(light, item.Layer, item.RenderingLayerMask, item.LightmapIndex))
                {
                    continue;
                }

                if (light.Kind != LightType.Directional)
                {
                    if (!boundsComputed)
                    {
                        ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                        centerLH = 0.5f * (minW + maxW);
                        drawRadius = 0.5f * NumericsVector3.Distance(minW, maxW);
                        boundsComputed = true;
                    }
                    var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                    float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                    if (NumericsVector3.Distance(centerLH, posLH) > range + drawRadius)
                    {
                        continue;
                    }
                }

                var selectedPass = SelectBuiltInForwardAddPass(material, light.Kind, out bool useSpotProjection);
                if (selectedPass == null)
                {
                    continue;
                }
                if (!CanDeferBuiltInForwardAddPass(selectedPass))
                {
                    _deferredForwardAddScratch.RemoveRange(savedCount, _deferredForwardAddScratch.Count - savedCount);
                    return false;
                }

                bool usePointCookie = light.Kind == LightType.Point
                    && selectedPass.Operation.Pass.Keywords.Contains("POINT_COOKIE", StringComparer.Ordinal);
                var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, selectedPass.Gpu.CanUseSplitDepth20);
                var addPipe = GetForwardAddPipeline(selectedPass.Operation.Pass, selectedPass.Gpu, frontCounterClockwise: !isMirrored, addLayout, transparentAlphaAdd: false);
                byte addStencilRef = selectedPass.Operation.Pass.State.Stencil?.Reference ?? 0;
                _deferredForwardAddScratch.Add(new DeferredForwardAddEntry(
                    addPipe.Id,
                    addStencilRef,
                    material.DenseSlot,
                    ResolveForwardAddPassSlot(material, selectedPass),
                    li,
                    item.MeshKey,
                    itemSpanIndex,
                    1,
                    _deferredForwardAddScratch.Count,
                    isMirrored,
                    IsInstancedBatch: false,
                    useSpotProjection,
                    usePointCookie,
                    material,
                    selectedPass));

                if (material.TypedAdditionalForwardAddPasses is { Length: > 0 } typedExtraPasses)
                {
                    for (int ep = 0; ep < typedExtraPasses.Length; ep++)
                    {
                        var extra = typedExtraPasses[ep];
                        if (extra.Kind == light.Kind && (light.Kind != LightType.Spot || useSpotProjection))
                        {
                            if (!CanDeferBuiltInForwardAddPass(extra.Pass))
                            {
                                _deferredForwardAddScratch.RemoveRange(savedCount, _deferredForwardAddScratch.Count - savedCount);
                                return false;
                            }
                            var extraLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, extra.Pass.Gpu.CanUseSplitDepth20);
                            var extraPipe = GetForwardAddPipeline(extra.Pass.Operation.Pass, extra.Pass.Gpu, frontCounterClockwise: !isMirrored, extraLayout, transparentAlphaAdd: false);
                            byte extraStencilRef = extra.Pass.Operation.Pass.State.Stencil?.Reference ?? 0;
                            _deferredForwardAddScratch.Add(new DeferredForwardAddEntry(
                                extraPipe.Id,
                                extraStencilRef,
                                material.DenseSlot,
                                10 + ep,
                                li,
                                item.MeshKey,
                                itemSpanIndex,
                                1,
                                _deferredForwardAddScratch.Count,
                                isMirrored,
                                IsInstancedBatch: false,
                                useSpotProjection,
                                usePointCookie,
                                material,
                                extra.Pass));
                        }
                    }
                }
                else if (material.AdditionalForwardAddPasses is { Length: > 0 } extraPasses)
                {
                    for (int ep = 0; ep < extraPasses.Length; ep++)
                    {
                        var extraPass = extraPasses[ep];
                        if (!CanDeferBuiltInForwardAddPass(extraPass))
                        {
                            _deferredForwardAddScratch.RemoveRange(savedCount, _deferredForwardAddScratch.Count - savedCount);
                            return false;
                        }
                        var extraLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, extraPass.Gpu.CanUseSplitDepth20);
                        var extraPipe = GetForwardAddPipeline(extraPass.Operation.Pass, extraPass.Gpu, frontCounterClockwise: !isMirrored, extraLayout, transparentAlphaAdd: false);
                        byte extraStencilRef = extraPass.Operation.Pass.State.Stencil?.Reference ?? 0;
                        _deferredForwardAddScratch.Add(new DeferredForwardAddEntry(
                            extraPipe.Id,
                            extraStencilRef,
                            material.DenseSlot,
                            10 + ep,
                            li,
                            item.MeshKey,
                            itemSpanIndex,
                            1,
                            _deferredForwardAddScratch.Count,
                            isMirrored,
                            IsInstancedBatch: false,
                            useSpotProjection,
                            usePointCookie,
                            material,
                            extraPass));
                    }
                }
            }
            return true;
        }

        private int PrepareDeferredForwardAddMdi(
            ReadOnlySpan<Scene3DShaderDraw> span,
            SceneFrameContext frameCtx,
            CancellationToken token)
        {
            uint limit = _device.Capabilities.MaxMultiDrawIndirectCount;
            if (limit < 2) return 0;

            var entries = CollectionsMarshal.AsSpan(_deferredForwardAddScratch);
            int commands = 0;
            for (int start = 0; start + 1 < entries.Length; start++)
            {
                token.ThrowIfCancellationRequested();
                ref var head = ref entries[start];
                // Only the point-light path in TryQueueBuiltInForwardAddBatch can enqueue
                // instanced entries. It checks light masks and range for the entire batch.
                var pass = head.Pass;
                if (!head.IsInstancedBatch || head.Material.Transparent || head.UsePointCookie
                    || head.Material.TypedAdditionalForwardAddPasses is { Length: > 0 }
                    || pass.Operation.Pass.State.ZWrite || pass.UsesDynamicPerDrawTextures
                    || !CanUseMdiForInstancedRealPass(pass, includeFragment: true))
                {
                    continue;
                }

                ref readonly var first = ref span[head.SpanStart];
                ref readonly var mesh = ref GetMeshByKey(head.MeshKey);
                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, pass.Gpu.CanUseSplitDepth20);
                int instances = head.BatchCount;
                int end = start + 1;
                while (end < entries.Length && (uint)(end - start) < limit)
                {
                    ref readonly var next = ref entries[end];
                    if (!next.IsInstancedBatch || next.LightIndex != head.LightIndex
                        || next.PipelineId != head.PipelineId || next.StencilRef != head.StencilRef
                        || next.IsMirrored != head.IsMirrored || !ReferenceEquals(next.Pass, pass)
                        || !ReferenceEquals(next.Material, head.Material)
                        || next.MeshKey == entries[end - 1].MeshKey
                        || next.SpanStart != head.SpanStart + instances
                        || next.BatchCount > pass.MaxBatchInstances - instances)
                    {
                        break;
                    }

                    ref readonly var candidate = ref GetMeshByKey(next.MeshKey);
                    var nextLayout = ResolveMeshVertexLayout(in candidate, depthOrShadowPass: false, pass.Gpu.CanUseSplitDepth20);
                    if (!SameSharedGeometryBuffers(in mesh, in candidate, layout, nextLayout)) break;

                    // ForwardAdd may bind per-object data that ForwardBase did not consume.
                    int check = end == start + 1 ? head.SpanStart + 1 : next.SpanStart;
                    int stop = next.SpanStart + next.BatchCount;
                    while (check < stop && CanBatchRealColorItems(in first, in span[check], head.IsMirrored, pass, frameCtx, requireSameMesh: false))
                        check++;
                    if (check < stop) break;
                    instances += next.BatchCount;
                    end++;
                }

                int count = end - start;
                if (count < 2) continue;
                int words = checked((commands + count) * 5);
                EnsureArrayCapacity(ref _cpuMdiCommands, words, words);
                int firstInstance = 0;
                for (int j = start; j < end; j++)
                {
                    ref readonly var entry = ref entries[j];
                    ref readonly var subMesh = ref GetMeshByKey(entry.MeshKey);
                    WriteInstancedMdiCommand(commands++, subMesh.Count, entry.BatchCount, subMesh.StartIndex, firstInstance);
                    firstInstance += entry.BatchCount;
                }
                head = head with { BatchCount = instances, IndirectCount = count };
                start = end - 1;
            }
            return commands == 0 ? 0 : UploadVulkanMdiCommandsArena(commands);
        }

        private void FlushDeferredBuiltInForwardAdd(
            GpuTextureHandle colorTarget,
            ReadOnlySpan<Scene3DShaderDraw> span,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo>? additionalLights,
            ref PassBindState bindState,
            bool rebindPerDrawCbSlot,
            CancellationToken token,
            bool allowMdi = false)
        {
            if (_deferredForwardAddScratch.Count == 0)
            {
                return;
            }
            try
            {
                if (additionalLights is not { Count: > 0 })
                {
                    return;
                }
                if (_deferredForwardAddScratch.Count > 1)
                {
                    CollectionsMarshal.AsSpan(_deferredForwardAddScratch).Sort(DeferredForwardAddComparison);
                }
                int indirectOffset = allowMdi && _deferredForwardAddScratch.Count > 1
                    ? PrepareDeferredForwardAddMdi(span, frameCtx, token)
                    : 0;
                if (bindState.IsFallbackBound)
                {
                    bindState.IsFallbackBound = false;
                    bindState.InvalidateConstantBuffers();
                }

                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                var drawCtx = default(DrawContext);
                for (int idx = 0; idx < _deferredForwardAddScratch.Count; idx++)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = _deferredForwardAddScratch[idx];
                    var light = additionalLights[entry.LightIndex];
                    if (light == null)
                    {
                        continue;
                    }

                    ref readonly var item = ref span[entry.SpanStart];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    drawCtx = default;
                    PopulateForwardAddLightContext(light, entry.Material.IsLinear, entry.UseSpotProjection, entry.UsePointCookie, ref drawCtx);

                    if (entry.IsInstancedBatch)
                    {
                        var instAddPass = entry.Pass;
                        var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, instAddPass.Gpu.CanUseSplitDepth20);
                        var addPipe = new GpuGraphicsPipelineHandle(entry.PipelineId);
                        if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != entry.StencilRef)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: colorTarget,
                                DepthTarget: _depthTexture,
                                Pipeline: addPipe,
                                ViewportX: vpX,
                                ViewportY: vpY,
                                ViewportWidth: vpW,
                                ViewportHeight: vpH,
                                StencilReference: entry.StencilRef));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = addPipe;
                            bindState.LastStencilRef = entry.StencilRef;
                        }
                        if (entry.IndirectCount > 0)
                            BindMeshGeometryZeroIndexOffset(in mesh, addLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);
                        else
                            BindMeshGeometry(in mesh, addLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, instAddPass))
                        {
                            EnsureMaterialFrameValues(entry.Material, frameCtx);
                            BindCompiledStageResources(entry.Material, instAddPass, instAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                instAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                            BindCompiledStageResources(entry.Material, instAddPass, instAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                            if (instAddPass.Geometry != null)
                            {
                                BindCompiledStageResources(entry.Material, instAddPass, instAddPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = instAddPass;
                        }
                        else if (instAddPass.UsesDynamicPerDrawTextures)
                        {
                            RebindDynamicPerDrawTextures(instAddPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                            RebindDynamicPerDrawTextures(instAddPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                            if (instAddPass.Geometry != null) RebindDynamicPerDrawTextures(instAddPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                        }

                        PopulateInstancedBatchMatrixCaches(span, entry.SpanStart, entry.BatchCount, entry.IsMirrored);
                        long addSeq = ++_drawSeq;
                        if (instAddPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Vertex, ShaderPreviewProgramKind.Vertex, span, entry.SpanStart, entry.BatchCount, entry.IsMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, entry.Material.IsLinear, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Fragment, ShaderPreviewProgramKind.Pixel, span, entry.SpanStart, entry.BatchCount, entry.IsMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, entry.Material.IsLinear, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                        {
                            UpdateInstancedStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry, span, entry.SpanStart, entry.BatchCount, entry.IsMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, entry.Material.IsLinear, ref bindState, trackBindState: true, addSeq);
                        }

                        if (entry.IndirectCount > 0)
                        {
                            _device.MultiDrawIndexedIndirect(_vkMdiIndirectBuffer, checked(indirectOffset * 20), entry.IndirectCount);
                            RecordVulkanMdiTelemetry(entry.BatchCount, bindlessActive: false, indirectCountActive: false, commandCount: entry.IndirectCount);
                            indirectOffset += entry.IndirectCount;
                            idx += entry.IndirectCount - 1;
                        }
                        else
                        {
                            _device.DrawIndexedInstanced(mesh.Count, entry.BatchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                        }
                        LastFrameDrawCallCount++;
                        LastFrameInstancedDrawCallCount++;
                        LastFrameInstancedInstanceCount += entry.BatchCount;
                        continue;
                    }

                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = entry.IsMirrored
                    };
                    IssueSingleBuiltInForwardAddPass(
                        colorTarget,
                        entry.Material,
                        entry.Pass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        rebindPerDrawCbSlot,
                        transparentAlphaAdd: false,
                        indirectArgs: default,
                        argByteOffset: 0);
                }
            }
            finally
            {
                _deferredForwardAddScratch.Clear();
            }
        }

        private void IssueSingleBuiltInForwardAddPass(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass passToDraw,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool rebindPerDrawCbSlot,
            bool transparentAlphaAdd,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            var addLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, passToDraw.Gpu.CanUseSplitDepth20);
            var addPipe = GetForwardAddPipeline(passToDraw.Operation.Pass, passToDraw.Gpu, frontCounterClockwise: !matrixCache.IsMirrored, addLayout, transparentAlphaAdd);
            byte addStencilRef = passToDraw.Operation.Pass.State.Stencil?.Reference ?? 0;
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

            var topology = passToDraw.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, addLayout, topology, ref bindState);

            if (!ReferenceEquals(bindState.LastMaterialPass, passToDraw))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, passToDraw, passToDraw.Vertex, ShaderPreviewProgramKind.Vertex,
                    passToDraw.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                BindCompiledStageResources(material, passToDraw, passToDraw.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                if (passToDraw.Geometry != null)
                {
                    BindCompiledStageResources(material, passToDraw, passToDraw.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (passToDraw.Hull != null)
                {
                    BindCompiledStageResources(material, passToDraw, passToDraw.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (passToDraw.Domain != null)
                {
                    BindCompiledStageResources(material, passToDraw, passToDraw.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                bindState.LastMaterialPass = passToDraw;
            }
            else if (passToDraw.UsesDynamicPerDrawTextures)
            {
                RebindDynamicPerDrawTextures(passToDraw.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                RebindDynamicPerDrawTextures(passToDraw.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                if (passToDraw.Geometry != null) RebindDynamicPerDrawTextures(passToDraw.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                if (passToDraw.Hull != null) RebindDynamicPerDrawTextures(passToDraw.Hull, ShaderPreviewProgramKind.Hull, frameCtx, in drawCtx);
                if (passToDraw.Domain != null) RebindDynamicPerDrawTextures(passToDraw.Domain, ShaderPreviewProgramKind.Domain, frameCtx, in drawCtx);
            }

            long addDrawSeq = ++_drawSeq;
            if (passToDraw.Vertex.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(passToDraw.Vertex, ShaderPreviewProgramKind.Vertex,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
            }
            if (passToDraw.Fragment.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(passToDraw.Fragment, ShaderPreviewProgramKind.Pixel,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
            }
            if (passToDraw.Geometry is { PerDrawBuffers.Length: > 0 } gs)
            {
                UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
            }
            if (passToDraw.Hull is { PerDrawBuffers.Length: > 0 } hs)
            {
                UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, addDrawSeq);
            }
            if (passToDraw.Domain is { PerDrawBuffers.Length: > 0 } ds)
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

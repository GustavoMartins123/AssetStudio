using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private bool IsHdrpCutoutShadowEvicted(SceneMaterial mat)
        {
            if (!mat.HasAlphaTestShadowFallback)
            {
                return false;
            }
            if (!mat.AlphaTestShadowBaseMap.Image.IsValid
                && mat.AlphaTestShadowMapEvicted
                && mat.AlphaTestShadowTextureName != null
                && mat.Textures.TryGetValue(mat.AlphaTestShadowTextureName, out var dictTex)
                && dictTex.Image.IsValid)
            {
                mat.AlphaTestShadowBaseMap = dictTex;
                mat.AlphaTestShadowMapEvicted = false;
                _warnedPassErrors.Remove((mat.Key, "AlphaTestShadowEvicted"));
            }
            return mat.AlphaTestShadowMapEvicted || !mat.AlphaTestShadowBaseMap.Image.IsValid;
        }

        private static int CountHdrpPbrShadowInstances(
            ReadOnlySpan<Scene3DShaderDraw> casters, ReadOnlySpan<int> indices, int start, bool mirrored, bool twoSided)
        {
            ref readonly var first = ref casters[indices[start]];
            int count = 1;
            while (start + count < indices.Length && count < ShadowCasterInstanceCb.MaxInstances
                && CanBatchFallbackShadowItems(in first, in casters[indices[start + count]], mirrored, twoSided))
                count++;
            return count;
        }

        private void RenderHdrpShadowTile(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            Vec3 shadowOriginWS,
            float tileNear,
            float tileFar,
            Vec3 dirToLightLH,
            float slopeBias,
            SceneFrameContext frameCtx,
            List<int> casterIndices,
            CancellationToken token)
        {
            if (casterIndices.Count == 0)
            {
                return;
            }

            long passFrameId = -(++_hdrpShadowPassSeq);
            var screen = new Vec4(tileSize, tileSize, 1f + 1f / tileSize, 1f + 1f / tileSize);
            _sharedHdrpShadowCasterFrameValues["_ScreenParams"] = screen;
            _sharedHdrpShadowCasterFrameValues["_ScaledScreenParams"] = screen;
            _sharedHdrpShadowCasterFrameValues["_ScreenSize"] = new Vec4(tileSize, tileSize, 1f / tileSize, 1f / tileSize);
            _sharedHdrpShadowCasterFrameValues["_ProjectionParams"] = new Vec4(-1f, tileNear, tileFar, 1f / MathF.Max(tileFar, 1e-4f));
            _sharedHdrpShadowCasterFrameValues["_ShadowBias"] = Vec4.Zero;
            _sharedHdrpShadowCasterFrameValues["_LightDirection"] = new Vec4(dirToLightLH, 0f);

            var fallbackLvp = Mat4.CreateTranslation(-shadowOriginWS) * lightViewPureRot * lightProjRev;
            if (EnsureCbRingBuffer())
            {
                RenderHdrpShadowTileRingBuffered(
                    atlasTarget, viewportX, viewportY, tileSize,
                    in lightViewPureRot, in lightProjRev, in fallbackLvp, shadowOriginWS,
                    dirToLightLH, slopeBias, frameCtx, passFrameId, casterIndices, token);
                return;
            }

            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            GpuTextureHandle lastFallbackAlphaTex = default;
            var castersSpan = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            var indicesSpan = CollectionsMarshal.AsSpan(casterIndices);

            for (int ci = 0; ci < indicesSpan.Length; ci++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref castersSpan[indicesSpan[ci]];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                bool frontCcw = !isMirrored;
                bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                bool drewReal = false;
                SceneMaterial? mat = null;
                if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out mat) && IsHdrpCutoutShadowEvicted(mat))
                {
                    continue;
                }
                if (!item.IsFallbackPbr && mat != null && mat.ShadowCasterPass is { } shadowPass)
                {
                    bool hasExtraPasses = mat.AdditionalShadowCasterPasses is { Length: > 0 };
                    if (allowInstancing && !hasExtraPasses && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                    {
                        int batchCount = 1;
                        while (ci + batchCount < indicesSpan.Length
                            && batchCount < instShadowPass.MaxBatchInstances
                            && CanBatchRealShadowItems(in item, in castersSpan[indicesSpan[ci + batchCount]], isMirrored, twoSided))
                        {
                            batchCount++;
                        }
                        if (batchCount >= 2)
                        {
                            try
                            {
                                var cull = twoSided ? ShaderPreviewCull.Off : instShadowPass.Operation.Pass.State.Cull;
                                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                                var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(instShadowPass.Operation.Pass, instShadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                                if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                                {
                                    _device.SetRenderPass(new PreviewRenderPassDesc(
                                        ColorTarget: default,
                                        DepthTarget: atlasTarget,
                                        Pipeline: pipe,
                                        ViewportX: viewportX,
                                        ViewportY: viewportY,
                                        ViewportWidth: tileSize,
                                        ViewportHeight: tileSize));
                                    bindState.HasPipeline = true;
                                    bindState.LastPipeline = pipe;
                                    bindState.LastMaterialPass = null;
                                    bindState.InvalidateConstantBuffers();
                                }

                                var topology = instShadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                                BindMeshGeometry(in mesh, layout, topology, ref bindState);

                                var shadowDrawCtx = default(DrawContext);
                                shadowDrawCtx.Draw = item;
                                if (!ReferenceEquals(bindState.LastMaterialPass, instShadowPass))
                                {
                                    BindCompiledStageResources(mat, instShadowPass, instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                        instShadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                        tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                    if (keepFragment)
                                    {
                                        BindCompiledStageResources(mat, instShadowPass, instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                            unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                    }
                                    if (instShadowPass.Geometry != null)
                                    {
                                        BindCompiledStageResources(mat, instShadowPass, instShadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                            null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                    }
                                    bindState.LastMaterialPass = instShadowPass;
                                }

                                PopulateInstancedBatchMatrixCaches(castersSpan, ci, batchCount, isMirrored, indexMap: indicesSpan);
                                long drawSeq = ++_drawSeq;
                                if (instShadowPass.Vertex.PerDrawBuffers.Length > 0)
                                {
                                    UpdateInstancedStagePerDrawBuffers(instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                        castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                        frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap: indicesSpan);
                                }
                                if (keepFragment && instShadowPass.Fragment.PerDrawBuffers.Length > 0)
                                {
                                    UpdateInstancedStagePerDrawBuffers(instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                        frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap: indicesSpan);
                                }
                                if (instShadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                                {
                                    UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry,
                                        castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                        frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: indicesSpan);
                                }

                                _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                                LastFrameHdrpShadowDrawCount++;
                                LastFrameDrawCallCount++;
                                LastFrameInstancedDrawCallCount++;
                                LastFrameInstancedInstanceCount += batchCount;
                                ci += batchCount - 1;
                                continue;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                            {
                                bindState = default;
                                lastFallbackAlphaTex = default;
                                if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                                {
                                    Logger.Warning($"HDRP shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                                }
                            }
                        }
                    }

                    try
                    {
                        var cull = twoSided ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                        var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: atlasTarget,
                                Pipeline: pipe,
                                ViewportX: viewportX,
                                ViewportY: viewportY,
                                ViewportWidth: tileSize,
                                ViewportHeight: tileSize));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                            bindState.InvalidateConstantBuffers();
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        var shadowDrawCtx = default(DrawContext);
                        shadowDrawCtx.Draw = item;
                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                            if (keepFragment)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                    unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                            }
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = shadowPass;
                        }

                        var matrixCache = new DrawMatrixCache
                        {
                            World = item.WorldUnity,
                            IsMirrored = isMirrored
                        };
                        long drawSeq = ++_drawSeq;
                        if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateStagePerDrawBuffers(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                        }
                        if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateStagePerDrawBuffers(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                        }
                        if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                        {
                            UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                                ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                        }
                        if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                        {
                            UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                                ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                        }
                        if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                        {
                            UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                                ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                        }

                        _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                        LastFrameHdrpShadowDrawCount++;
                        LastFrameDrawCallCount++;
                        drewReal = true;

                        if (hasExtraPasses)
                        {
                            DrawHdrpAdditionalShadowCasterPasses(
                                atlasTarget, viewportX, viewportY, tileSize,
                                mat, in item, in mesh, isMirrored, twoSided,
                                in lightViewPureRot, in lightProjRev, shadowOriginWS,
                                slopeBias, frameCtx, passFrameId, rebindPerDrawCbSlot, ref bindState);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        lastFallbackAlphaTex = default;
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                        }
                    }
                }

                if (!drewReal)
                {
                    EnsureShadowCommonResources();
                    if (allowInstancing && mat?.ShadowCasterPass == null)
                    {
                        int count = CountHdrpPbrShadowInstances(castersSpan, indicesSpan, ci, isMirrored, twoSided);
                        if (count > 1)
                        {
                            if (DrawFallbackShadowCasterInstancedBatch(
                                atlasTarget, viewportX, viewportY, tileSize, tileSize,
                                castersSpan, indicesSpan, ci, count, in mesh, isMirrored, twoSided,
                                fallbackLvp, dirToLightLH, Vec4.Zero, false,
                                ref bindState, ref lastFallbackAlphaTex, default, default))
                                LastFrameHdrpShadowDrawCount++;
                            ci += count - 1;
                            continue;
                        }
                    }
                    if (DrawFallbackShadowCasterItem(
                        atlasTarget, viewportX, viewportY, tileSize, tileSize,
                        in item, in mesh, isMirrored, twoSided, fallbackLvp, dirToLightLH, Vec4.Zero,
                        ref bindState, ref lastFallbackAlphaTex, ringSlice: default))
                    {
                        LastFrameHdrpShadowDrawCount++;
                        LastFrameDrawCallCount++;
                    }
                }
            }
        }

        private void DrawHdrpAdditionalShadowCasterPasses(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            SceneMaterial mat,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSided,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            Vec3 shadowOriginWS,
            float slopeBias,
            SceneFrameContext frameCtx,
            long passFrameId,
            bool rebindPerDrawCbSlot,
            ref PassBindState bindState)
        {
            if (mat.AdditionalShadowCasterPasses is not { Length: > 0 } extraPasses)
            {
                return;
            }

            bool frontCcw = !isMirrored;
            var matrixCache = new DrawMatrixCache
            {
                World = item.WorldUnity,
                IsMirrored = isMirrored
            };
            var shadowDrawCtx = default(DrawContext);
            shadowDrawCtx.Draw = item;

            for (int ep = 0; ep < extraPasses.Length; ep++)
            {
                var extraPass = extraPasses[ep];
                try
                {
                    var cull = twoSided ? ShaderPreviewCull.Off : extraPass.Operation.Pass.State.Cull;
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, extraPass.Gpu.CanUseSplitDepth20);
                    var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(extraPass.Operation.Pass, extraPass.Gpu, cull, frontCcw, slopeBias, layout);
                    if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: default,
                            DepthTarget: atlasTarget,
                            Pipeline: pipe,
                            ViewportX: viewportX,
                            ViewportY: viewportY,
                            ViewportWidth: tileSize,
                            ViewportHeight: tileSize));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipe;
                        bindState.LastMaterialPass = null;
                        bindState.InvalidateConstantBuffers();
                    }

                    var topology = extraPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                    BindMeshGeometry(in mesh, layout, topology, ref bindState);

                    if (!ReferenceEquals(bindState.LastMaterialPass, extraPass))
                    {
                        BindCompiledStageResources(mat, extraPass, extraPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            extraPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        if (keepFragment)
                        {
                            BindCompiledStageResources(mat, extraPass, extraPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (extraPass.Geometry != null)
                        {
                            BindCompiledStageResources(mat, extraPass, extraPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (extraPass.Hull != null)
                        {
                            BindCompiledStageResources(mat, extraPass, extraPass.Hull, ShaderPreviewProgramKind.Hull,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (extraPass.Domain != null)
                        {
                            BindCompiledStageResources(mat, extraPass, extraPass.Domain, ShaderPreviewProgramKind.Domain,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        bindState.LastMaterialPass = extraPass;
                    }

                    long drawSeq = ++_drawSeq;
                    if (extraPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(extraPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (keepFragment && extraPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(extraPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (extraPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                    {
                        UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (extraPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                    {
                        UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (extraPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                    {
                        UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    LastFrameHdrpShadowDrawCount++;
                    LastFrameDrawCallCount++;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    if (_warnedPassErrors.Add((item.MaterialKey, $"HdrpShadowCaster:{ep + 1}")))
                    {
                        Logger.Warning($"Additional HDRP shadow caster pass {ep + 1} failed and was skipped: {ex.Message}");
                    }
                }
            }
        }

        private void RenderHdrpShadowTileRingBuffered(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            in Mat4 fallbackLvp,
            Vec3 shadowOriginWS,
            Vec3 dirToLightLH,
            float slopeBias,
            SceneFrameContext frameCtx,
            long passFrameId,
            List<int> casterIndices,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            GpuTextureHandle lastFallbackAlphaTex = default;
            int shadowCbAlignedBytes = AlignCbRingSize(System.Runtime.CompilerServices.Unsafe.SizeOf<ShadowCasterCb>());
            var castersSpan = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            var indicesSpan = CollectionsMarshal.AsSpan(casterIndices);
            int totalCount = indicesSpan.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < totalCount)
                {
                    EnsureChunkCapacity(chunkCount + 1);
                    int casterIdx = indicesSpan[cursor];
                    ref readonly var item = ref castersSpan[casterIdx];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    bool frontCcw = !isMirrored;
                    bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                    SceneMaterial? mat = null;
                    if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out mat) && IsHdrpCutoutShadowEvicted(mat))
                    {
                        _chunkItemIndices[chunkCount] = cursor;
                        _chunkBatchCounts[chunkCount] = 1;
                        _chunkDrawFlags[chunkCount] = ChunkFlagFallback | ChunkFlagSkipped;
                        chunkCount++;
                        cursor++;
                        continue;
                    }
                    bool useReal = !item.IsFallbackPbr && mat != null && mat.ShadowCasterPass != null;

                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    byte flags = 0;
                    int itemBytes;
                    if (useReal)
                    {
                        var shadowPass = mat!.ShadowCasterPass!;
                        bool hasExtraPasses = mat.AdditionalShadowCasterPasses is { Length: > 0 };
                        if (allowInstancing && !hasExtraPasses && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < instShadowPass.MaxBatchInstances
                                && CanBatchRealShadowItems(in item, in castersSpan[indicesSpan[cursor + batchCount]], isMirrored, twoSided))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }

                        var targetPass = isInstancedBatch ? shadowPass.InstancedPass! : shadowPass;
                        var cull = twoSided ? ShaderPreviewCull.Off : targetPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);

                        bool keepFragment = false;
                        try
                        {
                            (_, keepFragment) = GetHdrpShadowCasterPipeline(targetPass.Operation.Pass, targetPass.Gpu, cull, frontCcw, slopeBias, layout);
                            EnsurePassPerDrawBaseDataFresh(mat, targetPass, includeFragment: keepFragment,
                                lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            useReal = false;
                            batchCount = 1;
                            isInstancedBatch = false;
                            if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                            {
                                Logger.Warning($"HDRP shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                            }
                        }

                        if (useReal)
                        {
                            flags = isInstancedBatch ? ChunkFlagInstanced : (byte)0;
                            if (keepFragment) flags |= ChunkFlagIncludeFragment;
                            itemBytes = isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(targetPass, includeFragment: keepFragment, batchCount)
                                : MeasurePassCbRingBytes(targetPass, includeFragment: keepFragment);
                        }
                        else
                        {
                            flags = ChunkFlagFallback;
                            itemBytes = shadowCbAlignedBytes;
                        }
                    }
                    else
                    {
                        flags = ChunkFlagFallback;
                        itemBytes = shadowCbAlignedBytes;
                        if (allowInstancing)
                        {
                            batchCount = CountHdrpPbrShadowInstances(castersSpan, indicesSpan, cursor, isMirrored, twoSided);
                            if (batchCount > 1)
                            {
                                flags |= ChunkFlagInstanced;
                                itemBytes += MeasureFallbackShadowInstancesCbRingBytes(batchCount);
                            }
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > _cbRingCapacity)
                    {
                        break;
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    drawCtx.Draw = item;
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    if ((flags & ChunkFlagFallback) != 0)
                    {
                        EnsureShadowCommonResources();
                        ResolveFallbackShadowCasterMaterial(in item, twoSided,
                            out _, out _, out var uvSt, out float cutoff, out float alphaScale, out _, out bool skipEvicted);
                        if (skipEvicted)
                        {
                            flags |= ChunkFlagSkipped;
                        }
                        else
                        {
                            _chunkShadowCbs[chunkCount] = new ShadowCasterCb
                            {
                                LightViewProj = fallbackLvp,
                                ObjectToWorld = item.WorldUnity,
                                ShadowBias = Vec4.Zero,
                                LightDir = new Vec4(dirToLightLH, 0f),
                                UvScaleOffset = uvSt,
                                Cutoff = new Vec4(cutoff, alphaScale, 0f, 0f)
                            };
                        }
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                if (chunkCount == 0)
                {
                    break;
                }

                _chunkSliceCount = 0;
                if (chunkNeededBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(chunkNeededBytes, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            _chunkFirstSlice[k] = _chunkSliceCount;
                            byte flags = _chunkDrawFlags[k];
                            if ((flags & ChunkFlagSkipped) != 0)
                            {
                                continue;
                            }

                            int startCursor = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            if ((flags & ChunkFlagFallback) != 0)
                            {
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in _chunkShadowCbs[k]));
                                if ((flags & ChunkFlagInstanced) != 0)
                                    AppendChunkSlice(PackFallbackShadowInstancesToRing(mappedBase, ref writeOffset, castersSpan, indicesSpan, startCursor, batchCount));
                                continue;
                            }

                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            bool keepFragment = (flags & ChunkFlagIncludeFragment) != 0;
                            ref readonly var item = ref castersSpan[indicesSpan[startCursor]];
                            var mat = GetMaterialByKey(item.MaterialKey);
                            if (isInstanced)
                            {
                                PackInstancedPassToRing(mappedBase, ref writeOffset, mat.ShadowCasterPass!.InstancedPass!, includeFragment: keepFragment,
                                    castersSpan, startCursor, batchCount, _chunkMatrixCaches[k].IsMirrored, lightViewPureRot, lightProjRev,
                                    frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, indexMap: indicesSpan);
                            }
                            else
                            {
                                var shadowPass = mat.ShadowCasterPass!;
                                int seenShared = 0;
                                PackPassPerDrawToRing(mappedBase, ref writeOffset, shadowPass, includeFragment: keepFragment,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev,
                                    frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref seenShared);
                            }
                        }
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                }
                else
                {
                    for (int k = 0; k < chunkCount; k++)
                    {
                        _chunkFirstSlice[k] = 0;
                    }
                }

                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0)
                    {
                        continue;
                    }

                    int startCursor = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    ref readonly var item = ref castersSpan[indicesSpan[startCursor]];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                    bool frontCcw = !isMirrored;
                    bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;
                    int sliceCursor = _chunkFirstSlice[k];

                    if ((flags & ChunkFlagFallback) != 0)
                    {
                        if ((flags & ChunkFlagInstanced) != 0)
                        {
                            if (DrawFallbackShadowCasterInstancedBatch(
                                atlasTarget, viewportX, viewportY, tileSize, tileSize,
                                castersSpan, indicesSpan, startCursor, batchCount, in mesh, isMirrored, twoSided,
                                fallbackLvp, dirToLightLH, Vec4.Zero, false, ref bindState, ref lastFallbackAlphaTex,
                                _chunkSlices[sliceCursor], _chunkSlices[sliceCursor + 1]))
                                LastFrameHdrpShadowDrawCount++;
                        }
                        else if (DrawFallbackShadowCasterItem(
                            atlasTarget, viewportX, viewportY, tileSize, tileSize,
                            in item, in mesh, isMirrored, twoSided, fallbackLvp, dirToLightLH, Vec4.Zero,
                            ref bindState, ref lastFallbackAlphaTex, _chunkSlices[sliceCursor]))
                        {
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                        }
                        continue;
                    }

                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    var mat = GetMaterialByKey(item.MaterialKey);
                    var shadowPass = isInstanced ? mat.ShadowCasterPass!.InstancedPass! : mat.ShadowCasterPass!;
                    bool drewReal = false;

                    try
                    {
                        var cull = twoSided ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                        var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: atlasTarget,
                                Pipeline: pipe,
                                ViewportX: viewportX,
                                ViewportY: viewportY,
                                ViewportWidth: tileSize,
                                ViewportHeight: tileSize));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                            bindState.InvalidateConstantBuffers();
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            if (keepFragment)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                    unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            bindState.LastMaterialPass = shadowPass;
                        }

                        long drawSeq = ++_drawSeq;
                        if (isInstanced)
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(igs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                        }
                        else
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                            {
                                BindStagePerDrawBuffersFromRing(sgs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                            {
                                BindStagePerDrawBuffersFromRing(shs, ShaderPreviewProgramKind.Hull, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                            {
                                BindStagePerDrawBuffersFromRing(sds, ShaderPreviewProgramKind.Domain, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;

                            if (mat.AdditionalShadowCasterPasses is { Length: > 0 })
                            {
                                DrawHdrpAdditionalShadowCasterPasses(
                                    atlasTarget, viewportX, viewportY, tileSize,
                                    mat, in item, in mesh, isMirrored, twoSided,
                                    in lightViewPureRot, in lightProjRev, shadowOriginWS,
                                    slopeBias, frameCtx, passFrameId, rebindPerDrawCbSlot, ref bindState);
                            }
                        }
                        drewReal = true;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        lastFallbackAlphaTex = default;
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                        }
                    }

                    if (!drewReal)
                    {
                        EnsureShadowCommonResources();
                        for (int b = 0; b < batchCount; b++)
                        {
                            ref readonly var fbItem = ref castersSpan[indicesSpan[startCursor + b]];
                            if (DrawFallbackShadowCasterItem(
                                atlasTarget, viewportX, viewportY, tileSize, tileSize,
                                in fbItem, in mesh, isMirrored, twoSided, fallbackLvp, dirToLightLH, Vec4.Zero,
                                ref bindState, ref lastFallbackAlphaTex, ringSlice: default))
                            {
                                LastFrameHdrpShadowDrawCount++;
                                LastFrameDrawCallCount++;
                            }
                        }
                    }
                }
            }
        }
    }
}

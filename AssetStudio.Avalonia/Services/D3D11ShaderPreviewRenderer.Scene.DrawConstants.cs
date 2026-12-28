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
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            var unusedBindState = default(PassBindState);
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref unusedBindState, trackBindState: false, drawSeq: 0);
        }

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            long drawSeq = 0) =>
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref bindState, trackBindState: true, drawSeq: drawSeq);

        private void UpdateStagePerDrawBuffersCore(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                UpdateSinglePerDrawBufferCore(perDraw[i], kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private void UpdateSinglePerDrawBufferCore(
            CompiledConstantBuffer cb,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            if (cb.SharedShadowLayer is { } slGroup)
            {
                byte shadowState = cb.HasMainLightShadowParams
                    ? (!frameCtx.Options.UnifiedMode
                        ? (byte)0
                        : (frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0 ? (byte)2 : (byte)1))
                    : (byte)0;
                uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                bool requiresPerFrame = cb.NeedsFrameRefresh || cb.HasMainLightShadowParams;
                // Each shadow cascade packs a different light view and projection within the same frame.
                long uploadId = cb.NeedsFrameRefresh ? slGroup.BaseLastUpdatedFrameId : frameCtx.FrameId;
                var variantKey = (shadowState, layerMask);
                GpuBufferHandle boundHandle;
                bool uploaded = false;

                if (slGroup.Variants.TryGetValue(variantKey, out var variant))
                {
                    bool valid = requiresPerFrame
                        ? variant.LastUploadedFrameId == uploadId
                        : variant.HasUploadedStaticState;
                    if (!valid)
                    {
                        var slDest = slGroup.ScratchData.AsSpan();
                        slGroup.BaseData.AsSpan().CopyTo(slDest);
                        if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                        {
                            for (int s = 0; s < slVectors.Length; s++)
                            {
                                PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                            }
                        }
                        _device.UpdateBuffer<byte>(variant.GpuBuffer, slDest);
                        variant.LastUploadedFrameId = uploadId;
                        variant.HasUploadedStaticState = true;
                        uploaded = true;
                    }
                    boundHandle = variant.GpuBuffer;
                }
                else
                {
                    var slDest = slGroup.ScratchData.AsSpan();
                    slGroup.BaseData.AsSpan().CopyTo(slDest);
                    if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                    {
                        for (int s = 0; s < slVectors.Length; s++)
                        {
                            PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }
                    var gpuBuf = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                    var created = new SharedShadowLayerVariant(gpuBuf)
                    {
                        LastUploadedFrameId = uploadId,
                        HasUploadedStaticState = true
                    };
                    slGroup.Variants.Add(variantKey, created);
                    boundHandle = gpuBuf;
                    uploaded = true;
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, boundHandle, forceRebind: rebindSlot && uploaded);
                return;
            }

            if (cb.SharedPerDraw is { } sharedPerDraw)
            {
                if (drawSeq != 0 && sharedPerDraw.LastUploadedDrawSeq == drawSeq)
                {
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                    }
                    return;
                }

                var spDest = sharedPerDraw.ScratchData.AsSpan();
                sharedPerDraw.BaseData.AsSpan().CopyTo(spDest);

                if (sharedPerDraw.MergedPerDrawMatrices is { Length: > 0 } spMatrixSlots)
                {
                    for (int s = 0; s < spMatrixSlots.Length; s++)
                    {
                        var slot = spMatrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind switch
                        {
                            PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                            PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                            PerDrawMatrixKind.ProbeVolumeWorldToObject => drawCtx.Lppv is { } spLppv ? spLppv.WorldToObject : NumericsMatrix4x4.Identity,
                            _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                        };
                        WriteMatrixInto(spDest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                    }
                }

                if (sharedPerDraw.MergedPerDrawVectors is { Length: > 0 } spVectorSlots)
                {
                    for (int s = 0; s < spVectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(spDest, in spVectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                    }
                }

                PatchPerDrawPreviousMatrices(spDest, sharedPerDraw.MergedBuffer, ref cache, in drawCtx);

                _device.UpdateBuffer<byte>(sharedPerDraw.GpuBuffer, spDest);
                sharedPerDraw.LastUploadedDrawSeq = drawSeq;
                if (rebindSlot)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                }
                return;
            }

            if (cb.IsShadowOrLayerOnly)
            {
                byte shadowState = (cb.HasMainLightShadowParams && frameCtx.Options.UnifiedMode && frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0)
                    ? (byte)2
                    : (byte)1;
                uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                long uploadId = cb.NeedsFrameRefresh ? cb.LastUpdatedFrameId : frameCtx.FrameId;
                bool frameValid = !(cb.NeedsFrameRefresh || cb.HasMainLightShadowParams)
                    ? cb.HasUploadedStaticState
                    : cb.LastUploadedStateFrameId == uploadId;
                if (frameValid
                    && (!cb.HasMainLightShadowParams || cb.LastUploadedShadowState == shadowState)
                    && (!cb.HasRenderingLayer || cb.LastUploadedRenderingLayerMask == layerMask))
                {
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
                    }
                    return;
                }
                cb.HasUploadedStaticState = true;
                cb.LastUploadedStateFrameId = uploadId;
                cb.LastUploadedShadowState = shadowState;
                cb.LastUploadedRenderingLayerMask = layerMask;
            }

            var dest = cb.ScratchData!.AsSpan();
            cb.BaseData!.AsSpan().CopyTo(dest);

            if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
            {
                for (int s = 0; s < matrixSlots.Length; s++)
                {
                    var slot = matrixSlots[s];
                    NumericsMatrix4x4 matrix = slot.Kind switch
                    {
                        PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                        PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                        PerDrawMatrixKind.ProbeVolumeWorldToObject => drawCtx.Lppv is { } lppv ? lppv.WorldToObject : NumericsMatrix4x4.Identity,
                        _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                    };
                    WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                }
            }

            if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
            {
                for (int s = 0; s < vectorSlots.Length; s++)
                {
                    var slot = vectorSlots[s];
                    PatchPerDrawVector(dest, in slot, in cache, frameCtx, ref drawCtx, isLinear);
                }
            }

            PatchPerDrawPreviousMatrices(dest, cb.Buffer, ref cache, in drawCtx);

            _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
            if (rebindSlot)
            {
                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
            }
        }

        private void PatchPerDrawVector(
            Span<byte> dest,
            in PerDrawVectorSlot slot,
            in DrawMatrixCache cache,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            switch (slot.Kind)
            {
                case PerDrawVectorKind.MainLightShadowParams:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        var shadowParams = frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0
                            ? frameCtx.PackedShadows.ShadowParams
                            : NumericsVector4.Zero;
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, shadowParams);
                    }
                    break;
                case PerDrawVectorKind.RenderingLayer:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Draw.RenderingLayerMask);
                    break;
                case PerDrawVectorKind.WorldTransformParams:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, new NumericsVector4(0f, 0f, 0f, cache.IsMirrored ? -1f : 1f));
                    break;
                case PerDrawVectorKind.LightmapST:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.LightmapST);
                    break;
                case PerDrawVectorKind.LightmapHdr:
                    if (drawCtx.Lightmap != null)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.Lightmap.HdrLinear : drawCtx.Lightmap.HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.DynamicLightmapST:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns,
                        drawCtx.DynamicLightmap != null ? drawCtx.DynamicLightmapST : new NumericsVector4(1f, 1f, 0f, 0f));
                    break;
                case PerDrawVectorKind.DynamicLightmapHdr:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns,
                        drawCtx.DynamicLightmap != null
                            ? (isLinear ? drawCtx.DynamicLightmap.HdrLinear : drawCtx.DynamicLightmap.HdrGamma)
                            : new NumericsVector4(1f, 1f, 0f, 0f));
                    break;
                case PerDrawVectorKind.ShAr:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShAr : frameCtx.AmbientSh.ShAr);
                    break;
                case PerDrawVectorKind.ShAg:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShAg : frameCtx.AmbientSh.ShAg);
                    break;
                case PerDrawVectorKind.ShAb:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShAb : frameCtx.AmbientSh.ShAb);
                    break;
                case PerDrawVectorKind.ShBr:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShBr : frameCtx.AmbientSh.ShBr);
                    break;
                case PerDrawVectorKind.ShBg:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShBg : frameCtx.AmbientSh.ShBg);
                    break;
                case PerDrawVectorKind.ShBb:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShBb : frameCtx.AmbientSh.ShBb);
                    break;
                case PerDrawVectorKind.ShC:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HasProbeSh ? drawCtx.ProbeSh.ShC : frameCtx.AmbientSh.ShC);
                    break;
                case PerDrawVectorKind.ProbesOcclusion:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.OcclusionMaskSelector != default ? drawCtx.ProbesOcclusion : NumericsVector4.One);
                    break;
                case PerDrawVectorKind.OcclusionMaskSelector:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.OcclusionMaskSelector != default ? drawCtx.OcclusionMaskSelector : NumericsVector4.UnitX);
                    break;
                case PerDrawVectorKind.ProbeVolumeParams:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Lppv is { } pvParams ? pvParams.ProbeVolumeParams : NumericsVector4.Zero);
                    break;
                case PerDrawVectorKind.ProbeVolumeMin:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Lppv is { } pvMin ? pvMin.ProbeVolumeMin : NumericsVector4.Zero);
                    break;
                case PerDrawVectorKind.ProbeVolumeSizeInv:
                    if (frameCtx.Options.UnifiedMode)
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Lppv is { } pvSize ? pvSize.ProbeVolumeSizeInv : NumericsVector4.One);
                    break;
                case PerDrawVectorKind.LightData:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightData);
                    break;
                case PerDrawVectorKind.LightIndices:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightIndices0);
                    if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, drawCtx.UrpLightIndices1);
                    break;
                case PerDrawVectorKind.SpecCube0Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCubeHdrLinear : drawCtx.SpecCubeHdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube0BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMin);
                    break;
                case PerDrawVectorKind.SpecCube0BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMax);
                    break;
                case PerDrawVectorKind.SpecCube0ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeProbePos);
                    break;
                case PerDrawVectorKind.SpecCube0Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeRotation);
                    break;
                case PerDrawVectorKind.SpecCube1Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCube1HdrLinear : drawCtx.SpecCube1HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube1BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1BoxMin);
                    break;
                case PerDrawVectorKind.SpecCube1BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1BoxMax);
                    break;
                case PerDrawVectorKind.SpecCube1ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1ProbePos);
                    break;
                case PerDrawVectorKind.SpecCube1Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1Rotation);
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosX0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosX0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosY0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosY0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosZ0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosZ0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightAtten0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightAtten0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColorArray:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        var vl = drawCtx.BuiltInVertexLights;
                        if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, vl.LightColor0);
                        if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, vl.LightColor1);
                        if (slot.ArraySize >= 3) WriteVectorRaw(dest, slot.Offset + 32, slot.Columns, vl.LightColor2);
                        if (slot.ArraySize >= 4) WriteVectorRaw(dest, slot.Offset + 48, slot.Columns, vl.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor0:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor1:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor1);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor2:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor2);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor3:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.ForwardAddLightPos:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightPos);
                    break;
                case PerDrawVectorKind.ForwardAddLightColor:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightColor);
                    break;
                case PerDrawVectorKind.ForwardAddSpotDirection:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddSpotDirection);
                    break;
                case PerDrawVectorKind.ForwardAddFogColor:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, NumericsVector4.Zero);
                    break;
                case PerDrawVectorKind.HdrpDecalLayerMask:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HdrpDecalLayerMask);
                    break;
            }
        }

        private void EnsureUrpPerObjectLightIndices(SceneFrameContext frameCtx, ref DrawContext drawCtx)
        {
            if (drawCtx.HasUrpLightIndices) return;
            if (frameCtx.PackedAdditionalLinear.Count <= 0 || !drawCtx.SpecCube.Image.IsValid)
            {
                drawCtx.UrpLightData = new NumericsVector4(0f, 0f, 1f, 0f);
                drawCtx.UrpLightIndices0 = NumericsVector4.Zero;
                drawCtx.UrpLightIndices1 = NumericsVector4.Zero;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            int itemIndex = drawCtx.Draw.ItemIndex;
            if (_perObjectLightIndicesCache.TryGetValue(itemIndex, out var cached)
                && cached.WorldCenterLH == drawCtx.WorldCenterLH)
            {
                drawCtx.UrpLightData = cached.LightData;
                drawCtx.UrpLightIndices0 = cached.LightIndices0;
                drawCtx.UrpLightIndices1 = cached.LightIndices1;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                drawCtx.WorldCenterLH,
                out drawCtx.UrpLightData,
                out drawCtx.UrpLightIndices0,
                out drawCtx.UrpLightIndices1);
            _perObjectLightIndicesCache[itemIndex] = new CachedPerObjectLightIndices(
                drawCtx.WorldCenterLH,
                drawCtx.UrpLightData,
                drawCtx.UrpLightIndices0,
                drawCtx.UrpLightIndices1);
            drawCtx.HasUrpLightIndices = true;
        }

        private static void EnsureBuiltInVertexLights(SceneFrameContext frameCtx, ref DrawContext drawCtx, bool isLinear)
        {
            if (drawCtx.HasBuiltInVertexLights) return;
            drawCtx.BuiltInVertexLights = BuiltInRenderPipelineProvider.PackVertexLights(
                frameCtx.SceneLighting?.AdditionalLights,
                drawCtx.WorldCenterLH,
                linearColorSpace: isLinear);
            drawCtx.HasBuiltInVertexLights = true;
        }

        private static NumericsMatrix4x4 ResolvePerDrawMatrix(
            PerDrawMatrixKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection)
        {
            switch (kind)
            {
                case PerDrawMatrixKind.ObjectToWorld:
                    return cache.World;
                case PerDrawMatrixKind.WorldToObject:
                    if (!cache.HasInverseWorld)
                    {
                        cache.InverseWorld = NumericsMatrix4x4.Invert(cache.World, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.HasInverseWorld = true;
                    }
                    return cache.InverseWorld;
                case PerDrawMatrixKind.ModelView:
                    if (!cache.HasModelView)
                    {
                        cache.ModelView = cache.World * view;
                        cache.HasModelView = true;
                    }
                    return cache.ModelView;
                case PerDrawMatrixKind.TransposeModelView:
                    if (!cache.HasModelView)
                    {
                        cache.ModelView = cache.World * view;
                        cache.HasModelView = true;
                    }
                    return NumericsMatrix4x4.Transpose(cache.ModelView);
                case PerDrawMatrixKind.ModelViewProjection:
                    if (!cache.HasModelViewProjection)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        cache.ModelViewProjection = cache.ModelView * projection;
                        cache.HasModelViewProjection = true;
                    }
                    return cache.ModelViewProjection;
                case PerDrawMatrixKind.InverseTransposeModelView:
                    if (!cache.HasInverseTransposeModelView)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        var invMv = NumericsMatrix4x4.Invert(cache.ModelView, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.InverseTransposeModelView = NumericsMatrix4x4.Transpose(invMv);
                        cache.HasInverseTransposeModelView = true;
                    }
                    return cache.InverseTransposeModelView;
                default:
                    return NumericsMatrix4x4.Identity;
            }
        }

        private GpuBufferHandle GetOrCreateSharedDynamicPerDrawBuffer(ShaderPreviewProgramKind stageKind, int slot, int alignedSize)
        {
            var key = (stageKind, slot, alignedSize);
            if (!_sharedDynamicPerDrawBuffers.TryGetValue(key, out var handle))
            {
                handle = _device.CreateBuffer<byte>(new byte[alignedSize], PreviewBufferKind.Constant, mutable: true);
                _sharedDynamicPerDrawBuffers.Add(key, handle);
            }
            return handle;
        }
    }
}

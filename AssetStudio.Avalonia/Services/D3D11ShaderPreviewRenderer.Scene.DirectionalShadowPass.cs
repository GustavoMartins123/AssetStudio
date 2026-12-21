#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void ExecuteDirectionalShadowPass(
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            LastFrameDirShadowDrawCount = 0;
            LastFrameDirShadowCacheHit = false;

            bool hasWalkCaster = HasActiveWalkAvatarShadowCaster;
            if (!frameCtx.Options.EnableShadows
                || frameCtx.MainLightShadowStrength <= 1e-4f
                || (_shadowCastersScratch.Count == 0 && !hasWalkCaster))
            {
                var identity = NumericsMatrix4x4.Identity;
                frameCtx.ShadowActive = false;
                frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                    in identity,
                    NumericsVector3.Zero,
                    0f,
                    0f,
                    softShadows: false,
                    ShadowMapSize);
                return;
            }

            int casterCount = _shadowCastersScratch.Count;
            if (_dirShadowMinsScratch.Length < casterCount)
            {
                int cap = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)casterCount));
                _dirShadowMinsScratch = new NumericsVector3[cap];
                _dirShadowMaxsScratch = new NumericsVector3[cap];
            }

            // Compute per-caster world AABBs, union bounds, and deterministic caster-set hash.
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var castersMin = new NumericsVector3(float.PositiveInfinity);
            var castersMax = new NumericsVector3(float.NegativeInfinity);
            ulong allCastersHash = 14695981039346656037UL;
            for (int i = 0; i < casterCount; i++)
            {
                ref readonly var item = ref castersSpan[i];
                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
                ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                _dirShadowMinsScratch[i] = minW;
                _dirShadowMaxsScratch[i] = maxW;
                castersMin = NumericsVector3.Min(castersMin, minW);
                castersMax = NumericsVector3.Max(castersMax, maxW);
                allCastersHash = HashShadowCaster(allCastersHash, in item);
            }

            if (casterCount == 0 && hasWalkCaster)
            {
                ComputeWalkAvatarShadowBounds(out castersMin, out castersMax);
            }

            var receiversSpan = CollectionsMarshal.AsSpan(_visibleScratch);
            var receiversMin = new NumericsVector3(float.PositiveInfinity);
            var receiversMax = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < receiversSpan.Length; i++)
            {
                ref readonly var item = ref receiversSpan[i];
                if (item.ReceiveShadows == 0)
                {
                    continue;
                }
                ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                receiversMin = NumericsVector3.Min(receiversMin, minW);
                receiversMax = NumericsVector3.Max(receiversMax, maxW);
            }
            bool hasReceivers = float.IsFinite(receiversMin.X) && float.IsFinite(receiversMax.X);

            if (!float.IsFinite(castersMin.X) || !float.IsFinite(castersMax.X))
            {
                var identity = NumericsMatrix4x4.Identity;
                frameCtx.ShadowActive = false;
                frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                    in identity,
                    NumericsVector3.Zero,
                    0f,
                    0f,
                    softShadows: false,
                    ShadowMapSize);
                return;
            }

            EnsureShadowResources();

            ComputeDirectionalShadowMatricesCore(
                in frameCtx.View,
                in frameCtx.RenderProjection,
                frameCtx.Eye,
                frameCtx.Near,
                frameCtx.Far,
                frameCtx.MainLightDirLH,
                castersMin,
                castersMax,
                ShadowMapSize,
                out var lightView,
                out var lightOrthoRev,
                out var worldToShadow0,
                out var splitCenter,
                out float splitRadiusSq,
                out float texelWorldSize,
                out float fadeScale,
                out float fadeBias,
                out var orthoXAxis,
                out var orthoYAxis,
                out var orthoZAxis,
                out float orthoMinX,
                out float orthoMaxX,
                out float orthoMinY,
                out float orthoMaxY,
                out float orthoFarWorldZ,
                out _,
                hasReceivers ? receiversMin : null,
                hasReceivers ? receiversMax : null);

            float urpDepthBias = -Math.Clamp(frameCtx.MainLightShadowBias, 0f, 0.25f) * MathF.Max(texelWorldSize * 1.5f, 0.005f);
            float urpNormalBias = -Math.Clamp(frameCtx.MainLightShadowNormalBias, 0f, 2f) * texelWorldSize;
            var urpBiasVec = new NumericsVector4(urpDepthBias, urpNormalBias, 0f, 0f);
            var builtInBiasVec = new NumericsVector4(
                -Math.Clamp(frameCtx.MainLightShadowBias * 0.04f, 0.0005f, 0.01f),
                1f,
                Math.Clamp(frameCtx.MainLightShadowNormalBias, 0f, 2f) * texelWorldSize,
                0f);

            frameCtx.ShadowActive = true;
            frameCtx.LightView = lightView;
            frameCtx.LightOrthoRev = lightOrthoRev;
            frameCtx.LightViewProj = lightView * lightOrthoRev;
            frameCtx.WorldToShadow0 = worldToShadow0;
            frameCtx.ShadowBiasUrp = urpBiasVec;
            frameCtx.ShadowBiasBuiltIn = builtInBiasVec;
            frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                in worldToShadow0,
                splitCenter,
                splitRadiusSq,
                frameCtx.MainLightShadowStrength,
                frameCtx.MainLightSoftShadows,
                ShadowMapSize,
                fadeScale,
                fadeBias);

            // Cull casters intersecting the directional orthographic frustum via flat LBVH (rebuild only on caster-set change).
            _dirShadowCulledIndices.Clear();
            if (ForceBruteForceShadowCulling)
            {
                for (int i = 0; i < casterCount; i++)
                {
                    _dirShadowCulledIndices.Add(i);
                }
            }
            else
            {
                if (_dirShadowLbvhCount != casterCount || _dirShadowLbvhHash != allCastersHash)
                {
                    _dirShadowLbvh.Rebuild(
                        _dirShadowMinsScratch.AsSpan(0, casterCount),
                        _dirShadowMaxsScratch.AsSpan(0, casterCount));
                    _dirShadowLbvhCount = casterCount;
                    _dirShadowLbvhHash = allCastersHash;
                }

                // Pad XY conservatively for normal-bias vertex offsets so zero border casters are ever missed.
                float xyPad = MathF.Max(texelWorldSize * 4f, 0.25f);
                _dirShadowLbvh.QueryOrthoBox(
                    orthoXAxis,
                    orthoYAxis,
                    orthoZAxis,
                    orthoMinX - xyPad,
                    orthoMaxX + xyPad,
                    orthoMinY - xyPad,
                    orthoMaxY + xyPad,
                    orthoFarWorldZ - 1e-3f,
                    float.PositiveInfinity,
                    _dirShadowCulledIndices,
                    out _);
                if (_dirShadowCulledIndices.Count > 1)
                {
                    _dirShadowCulledIndices.Sort();
                }
            }

            int culledCount = _dirShadowCulledIndices.Count;
            ulong culledHash = 14695981039346656037UL;
            bool anyAnimatedCulled = false;
            var culledSpan = CollectionsMarshal.AsSpan(_dirShadowCulledIndices);
            for (int i = 0; i < culledCount; i++)
            {
                ref readonly var item = ref castersSpan[culledSpan[i]];
                culledHash = HashShadowCaster(culledHash, in item);
                if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out var mat) && mat.Scene.IsAnimated)
                {
                    anyAnimatedCulled = true;
                }
            }

            var cacheKey = new DirectionalShadowCacheKey(
                lightView,
                lightOrthoRev,
                urpBiasVec,
                builtInBiasVec,
                frameCtx.MainLightDirLH,
                culledHash,
                culledCount);
            if (!ForceDisableShadowCache
                && _dirShadowCached
                && _dirShadowCacheKey == cacheKey
                && (!anyAnimatedCulled || _dirShadowLastTime == frameCtx.Time))
            {
                LastFrameDirShadowCacheHit = true;
                if (hasWalkCaster)
                {
                    ulong walkKey = ComputeWalkAvatarShadowKey(frameCtx, urpBiasVec);
                    if (!_staticShadowMapValid && !_shadowMapContainsWalkAvatar)
                    {
                        EnsureStaticShadowMap();
                        _device.CopySubresource(_shadowMap, 0, 0, _staticShadowMap, 0, 0);
                        _staticShadowMapValid = true;
                    }

                    if (_staticShadowMapValid && (!_shadowMapContainsWalkAvatar || walkKey != _lastWalkAvatarShadowKey))
                    {
                        _device.CopySubresource(_staticShadowMap, 0, 0, _shadowMap, 0, 0);
                        DrawWalkAvatarShadowPass(frameCtx, urpBiasVec);
                        _shadowMapContainsWalkAvatar = true;
                        _lastWalkAvatarShadowKey = walkKey;
                    }
                }
                else if (_shadowMapContainsWalkAvatar && _staticShadowMapValid)
                {
                    _device.CopySubresource(_staticShadowMap, 0, 0, _shadowMap, 0, 0);
                    _shadowMapContainsWalkAvatar = false;
                    _lastWalkAvatarShadowKey = 0;
                }
                return;
            }

            _device.ClearBindings();
            _device.ClearDepth(_shadowMap, 0f, clearStencil: false);

            if (culledCount > 0)
            {
                if (EnsureCbRingBuffer())
                {
                    DrawDirectionalShadowCastersRingBuffered(frameCtx, lightView, lightOrthoRev, urpBiasVec, token);
                }
                else
                {
                    DrawDirectionalShadowCastersLegacy(frameCtx, lightView, lightOrthoRev, urpBiasVec, token);
                }
            }

            if (hasWalkCaster)
            {
                EnsureStaticShadowMap();
                _device.CopySubresource(_shadowMap, 0, 0, _staticShadowMap, 0, 0);
                _staticShadowMapValid = true;
                DrawWalkAvatarShadowPass(frameCtx, urpBiasVec);
                _shadowMapContainsWalkAvatar = true;
                _lastWalkAvatarShadowKey = ComputeWalkAvatarShadowKey(frameCtx, urpBiasVec);
            }
            else
            {
                _staticShadowMapValid = false;
                _shadowMapContainsWalkAvatar = false;
                _lastWalkAvatarShadowKey = 0;
            }

            _device.ClearBindings();
            _dirShadowCacheKey = cacheKey;
            _dirShadowCached = true;
            _dirShadowLastTime = frameCtx.Time;
        }

        private void EnsureStaticShadowMap()
        {
            if (_staticShadowMap.IsValid)
            {
                return;
            }

            _staticShadowMap = _device.CreateTexture(new PreviewTextureDesc(
                Width: ShadowMapSize,
                Height: ShadowMapSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
        }

        private void ExecuteScreenSpaceShadowCollector(SceneFrameContext frameCtx)
        {
            if (!frameCtx.ShadowActive)
            {
                frameCtx.ScreenSpaceShadowReady = false;
                return;
            }

            EnsureShadowResources();
            EnsureScreenSpaceShadowResources(frameCtx.Width, frameCtx.Height);

            _device.ClearBindings();
            _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);

            var cb = new ScreenSpaceShadowCb
            {
                InvViewProj = frameCtx.InvViewProj,
                MainLightWorldToShadow = frameCtx.WorldToShadow0,
                CameraPos = new NumericsVector4(frameCtx.Eye, 1f),
                MainLightShadowParams = frameCtx.PackedShadows.ShadowParams,
                MainLightShadowmapSize = frameCtx.PackedShadows.ShadowmapSize
            };
            _device.UpdateBuffer(_screenSpaceShadowCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _screenSpaceShadowTarget,
                DepthTarget: default,
                Pipeline: _screenSpaceShadowPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ScreenSpaceShadowCb.Slot, _screenSpaceShadowCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceDepthTexSlot, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpacePointSamplerSlot, _depthCopy.Sampler);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceShadowMapSlot, _shadowMap);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceShadowCmpSamplerSlot, _shadowComparisonSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.ScreenSpaceShadowReady = true;
        }

        private void EnsureShadowCasterFrameValues(SceneMaterial material, SceneFrameContext frameCtx)
        {
            if (material.ShadowCasterFrameValues == null)
            {
                return;
            }

            if (material.LastShadowFrameValuesId == frameCtx.FrameId)
            {
                return;
            }

            material.LastShadowFrameValuesId = frameCtx.FrameId;
            var values = material.ShadowCasterFrameValues;
            var screen = new NumericsVector4(ShadowMapSize, ShadowMapSize, 1f + 1f / ShadowMapSize, 1f + 1f / ShadowMapSize);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(ShadowMapSize, ShadowMapSize, 1f / ShadowMapSize, 1f / ShadowMapSize);
            values["_ProjectionParams"] = new NumericsVector4(-1f, 0.5f, 1000f, 1f / 1000f);
            values["_ShadowBias"] = frameCtx.ShadowBiasUrp;
            values["_LightDirection"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_LightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["unity_LightShadowBias"] = frameCtx.ShadowBiasBuiltIn;
        }

        private ulong HashShadowCaster(ulong h, in Scene3DShaderDraw item)
        {
            const ulong prime = 1099511628211UL;
            ulong materialRevision = item.IsFallbackPbr
                ? GetFallbackMaterialByKey(item.MaterialKey).ShadowRevision
                : GetMaterialByKey(item.MaterialKey).ShadowRevision;
            h = (h ^ unchecked((uint)item.ItemIndex)) * prime;
            h = (h ^ materialRevision) * prime;
            h = (h ^ GetMeshByKey(item.MeshKey).ShadowRevision) * prime;
            h = (h ^ item.CastShadows) * prime;
            var world = item.WorldUnity;
            var floats = MemoryMarshal.Cast<NumericsMatrix4x4, uint>(MemoryMarshal.CreateReadOnlySpan(in world, 1));
            for (int f = 0; f < floats.Length; f++)
            {
                h = (h ^ floats[f]) * prime;
            }
            return h;
        }

        private void ComputeDrawWorldAabb(in Scene3DShaderDraw draw, out NumericsVector3 minW, out NumericsVector3 maxW)
        {
            if (draw.WorldBoundsExtentUnity != default
                && float.IsFinite(draw.WorldBoundsExtentUnity.X)
                && float.IsFinite(draw.WorldBoundsExtentUnity.Y)
                && float.IsFinite(draw.WorldBoundsExtentUnity.Z))
            {
                var ext = new NumericsVector3(
                    MathF.Abs(draw.WorldBoundsExtentUnity.X),
                    MathF.Abs(draw.WorldBoundsExtentUnity.Y),
                    MathF.Abs(draw.WorldBoundsExtentUnity.Z));
                minW = draw.WorldCenterUnity - ext;
                maxW = draw.WorldCenterUnity + ext;
                return;
            }

            ref readonly var mesh = ref GetMeshByKey(draw.MeshKey);
            minW = new NumericsVector3(float.PositiveInfinity);
            maxW = new NumericsVector3(float.NegativeInfinity);
            for (int c = 0; c < 8; c++)
            {
                var local = new NumericsVector3(
                    (c & 1) != 0 ? mesh.LocalMax.X : mesh.LocalMin.X,
                    (c & 2) != 0 ? mesh.LocalMax.Y : mesh.LocalMin.Y,
                    (c & 4) != 0 ? mesh.LocalMax.Z : mesh.LocalMin.Z);
                var world = NumericsVector3.Transform(local, draw.WorldUnity);
                minW = NumericsVector3.Min(minW, world);
                maxW = NumericsVector3.Max(maxW, world);
            }
        }
    }
}

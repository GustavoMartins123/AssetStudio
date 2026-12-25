using System;
using System.Collections.Generic;
using System.IO;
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
        private GpuTextureHandle _planarReflColor;
        private GpuTextureHandle _planarReflDepth;
        private int _planarReflSize;
        private bool _planarHasMips;
        private GpuTextureHandle _planarGbuffer0, _planarGbuffer1, _planarGbuffer2, _planarGbuffer3, _planarHdrpLightLayer;
        private int _planarGbufferSize;
        private GpuTextureHandle _planarGammaTarget;
        private int _planarGammaSize;
        private GpuGraphicsPipelineHandle _planarDepthPipeline;
        private GpuGraphicsPipelineHandle _advPlanarCompositePipeline;
        private GpuBufferHandle _advPlanarCompositeCb;
        private bool _advPlanarInitialized;
        private readonly List<Scene3DShaderDraw> _planarDrawsScratch = new();
        private readonly List<Scene3DShaderDraw> _planarUrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _planarBuiltinDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _planarHdrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _planarGammaScratch = new();
        private readonly List<Scene3DShaderDraw> _planarTransparentScratch = new();
        private readonly BitsetReadOnlySet _planarRenderedScratch = new();

        private bool _planarReflHasStencil;

        private void EnsurePlanarReflectionResources(int resolution, bool rough)
        {
            int maxDim = ShaderPreviewService.MaxDrawTargetSize * 2;
            int size = Math.Clamp(resolution, 64, maxDim);
            bool needStencil = NeedsD3D11DepthStencil();
            if (!_planarReflColor.IsValid || _planarReflSize != size || (rough && !_planarHasMips))
            {
                ReleaseTexture(_planarReflColor);
                _planarReflColor = _device.CreateTexture(new PreviewTextureDesc(
                    Width: size,
                    Height: size,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    GenerateMips: rough));
                _device.TagTextureCategory(_planarReflColor, GpuMemoryCategory.ReflectionResources);
                _planarHasMips = rough;
            }
            if (!_planarReflDepth.IsValid || _planarReflSize != size || _planarReflHasStencil != needStencil)
            {
                ReleaseTexture(_planarReflDepth);
                _planarReflDepth = _device.CreateTexture(new PreviewTextureDesc(
                    Width: size,
                    Height: size,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: needStencil));
                _device.TagTextureCategory(_planarReflDepth, GpuMemoryCategory.ReflectionResources);
                _planarReflSize = size;
                _planarReflHasStencil = needStencil;
            }
        }

        private void ReleasePlanarReflectionTargets()
        {
            ReleaseTexture(_planarReflColor);
            ReleaseTexture(_planarReflDepth);
            ReleaseTexture(_planarGbuffer0);
            ReleaseTexture(_planarGbuffer1);
            ReleaseTexture(_planarGbuffer2);
            ReleaseTexture(_planarGbuffer3);
            ReleaseTexture(_planarHdrpLightLayer);
            ReleaseTexture(_planarGammaTarget);
            _planarReflColor = default;
            _planarReflDepth = default;
            _planarReflSize = 0;
            _planarHasMips = false;
            _planarReflHasStencil = false;
            _planarGbuffer0 = default;
            _planarGbuffer1 = default;
            _planarGbuffer2 = default;
            _planarGbuffer3 = default;
            _planarHdrpLightLayer = default;
            _planarGbufferSize = 0;
            _planarGammaTarget = default;
            _planarGammaSize = 0;
        }

        private void GatherPlanarDraws(
            List<Scene3DShaderDraw> source,
            List<Scene3DShaderDraw> dest,
            in ScenePlanarReflectionCamera mirrorCam,
            SceneFrameContext frameCtx,
            Scene3DPlanarReflectionProbe probe,
            ref bool filterPlanar)
        {
            dest.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                var d = source[i];
                ComputeDrawWorldAabb(in d, out var low, out var high);
                if (!filterPlanar && frameCtx.HasHdrpLitDraws)
                    filterPlanar = IsRoughPlanarReceiver(in d, low, high, probe);
                if (mirrorCam.ShouldIncludeBounds(low, high))
                {
                    dest.Add(d);
                }
            }
        }

        private void RenderPlanarReflectionPass(SceneFrameContext frameCtx, CancellationToken token)
        {
            frameCtx.PlanarReflectionReady = false;
            frameCtx.ActivePlanarProbe = null;
            frameCtx.PlanarReflViewProj = Mat4.Identity;

            uint lightLayers = frameCtx.SceneLighting?.Camera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue;
            if (!TrySelectActivePlanarProbe(frameCtx.Eye, lightLayers, out var probe))
            {
                return;
            }

            var origin = probe.PlaneOriginUnity;
            var normal = probe.PlaneNormalUnity;
            float clipBias = MathF.Max(0.01f, probe.ClipPlaneOffset) + 0.02f;
            var mirrorCam = ScenePlanarCamera.BuildMirroredReflectionCamera(
                in frameCtx.View,
                in frameCtx.RenderProjection,
                frameCtx.Eye,
                origin,
                normal,
                clipPlaneOffset: clipBias,
                includeTransparents: true);

            var viewRefl = mirrorCam.ReflectedView;
            var projRefl = mirrorCam.ReflectedProjection;
            var vpRefl = mirrorCam.ReflectedViewProj;
            var invVpRefl = mirrorCam.ReflectedInvViewProj;
            var eyeRefl = mirrorCam.ReflectedEye;

            // Filter draws that extend onto the positive (reflective) side of the mirror plane across all pipelines.
            bool filterPlanar = false;
            GatherPlanarDraws(_opaqueLinearScratch, _planarDrawsScratch, in mirrorCam, frameCtx, probe, ref filterPlanar);
            GatherPlanarDraws(_opaqueDeferredScratch, _planarUrpDeferredScratch, in mirrorCam, frameCtx, probe, ref filterPlanar);
            GatherPlanarDraws(_builtinDeferredScratch, _planarBuiltinDeferredScratch, in mirrorCam, frameCtx, probe, ref filterPlanar);
            GatherPlanarDraws(_hdrpDeferredScratch, _planarHdrpDeferredScratch, in mirrorCam, frameCtx, probe, ref filterPlanar);
            GatherPlanarDraws(_opaqueGammaScratch, _planarGammaScratch, in mirrorCam, frameCtx, probe, ref filterPlanar);
            GatherPlanarDraws(_transparentScratch, _planarTransparentScratch, in mirrorCam, frameCtx, probe, ref filterPlanar);

            EnsurePlanarReflectionResources(probe.Resolution, filterPlanar);
            bool anyDeferredInPlanar = _planarUrpDeferredScratch.Count > 0
                || _planarBuiltinDeferredScratch.Count > 0
                || _planarHdrpDeferredScratch.Count > 0;
            bool anyGammaInPlanar = _planarGammaScratch.Count > 0;

            var savedFrameId = frameCtx.FrameId;
            var savedWidth = frameCtx.Width;
            var savedHeight = frameCtx.Height;
            var savedView = frameCtx.View;
            var savedProj = frameCtx.RenderProjection;
            var savedVp = frameCtx.ViewProj;
            var savedInvVp = frameCtx.InvViewProj;
            var savedEye = frameCtx.Eye;
            var savedSceneLighting = frameCtx.SceneLighting;
            var savedTarget = _target;
            var savedDepth = _depthTexture;
            var savedOpaqueCopy = _opaqueCopy;
            var savedHdrpSsaoReady = frameCtx.HdrpSsaoReady;
            var savedUrpSsaoReady = frameCtx.UrpSsaoReady;
            var savedG0 = _gbuffer0;
            var savedG1 = _gbuffer1;
            var savedG2 = _gbuffer2;
            var savedG3 = _gbuffer3;
            var savedLightLayer = _hdrpLightLayerTarget;
            var savedGWidth = _gbufferWidth;
            var savedGHeight = _gbufferHeight;
            var savedGammaTarget = _builtinGammaTarget;
            var savedGammaWidth = _builtinGammaWidth;
            var savedGammaHeight = _builtinGammaHeight;
            bool anyFallbackInPlanar = false;
            for (int i = 0; i < _planarDrawsScratch.Count; i++)
            {
                if (_planarDrawsScratch[i].IsFallbackPbr) { anyFallbackInPlanar = true; break; }
            }
            if (!anyFallbackInPlanar)
            {
                for (int i = 0; i < _planarTransparentScratch.Count; i++)
                {
                    if (_planarTransparentScratch[i].IsFallbackPbr) { anyFallbackInPlanar = true; break; }
                }
            }

            bool anyPlanarGammaTransparent = false;
            for (int i = 0; i < _planarTransparentScratch.Count; i++)
            {
                if (!_planarTransparentScratch[i].IsFallbackPbr
                    && !GetMaterialByKey(_planarTransparentScratch[i].MaterialKey).IsLinear)
                {
                    anyPlanarGammaTransparent = true;
                    break;
                }
            }
            bool swappedPlanarGammaTarget = anyGammaInPlanar || anyPlanarGammaTransparent;

            try
            {
                _target = _planarReflColor;
                _depthTexture = _planarReflDepth;
                _opaqueCopy = default;
                if (swappedPlanarGammaTarget)
                {
                    if (_planarGammaSize != _planarReflSize)
                    {
                        ReleaseTexture(_planarGammaTarget);
                        _planarGammaTarget = default;
                        _planarGammaSize = _planarReflSize;
                    }
                    _builtinGammaTarget = _planarGammaTarget;
                    _builtinGammaWidth = _planarGammaTarget.IsValid ? _planarGammaSize : 0;
                    _builtinGammaHeight = _planarGammaTarget.IsValid ? _planarGammaSize : 0;
                }
                frameCtx.FrameId = ++_frameId;
                frameCtx.Width = _planarReflSize;
                frameCtx.Height = _planarReflSize;
                frameCtx.View = viewRefl;
                frameCtx.RenderProjection = projRefl;
                frameCtx.ViewProj = vpRefl;
                frameCtx.InvViewProj = invVpRefl;
                frameCtx.Eye = eyeRefl;
                if (savedSceneLighting?.Camera is { } planarCam && planarCam.GetClampedNormalizedViewportRect().IsSubRect)
                {
                    frameCtx.SceneLighting = savedSceneLighting with
                    {
                        Camera = planarCam with { ViewportRect = new Vec4(0f, 0f, 1f, 1f) }
                    };
                }
                frameCtx.HdrpSsaoReady = false;
                frameCtx.UrpSsaoReady = false;

                _device.ClearBindings();
                _device.ClearDepth(_planarReflDepth, 0f, clearStencil: _planarReflHasStencil);
                _device.ClearColor(_planarReflColor, new Vec4(0f, 0f, 0f, 1f));

                if (anyFallbackInPlanar)
                {
                    PrepareFallbackSceneFrameCb(frameCtx);
                }

                _planarRenderedScratch.Reset();
                if (_planarDrawsScratch.Count > 0)
                {
                    DrawUnifiedList(_planarReflColor, _planarDrawsScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: false, token);
                }

                if (anyDeferredInPlanar)
                {
                    if (_planarGbufferSize != _planarReflSize)
                    {
                        ReleaseTexture(_planarGbuffer0);
                        ReleaseTexture(_planarGbuffer1);
                        ReleaseTexture(_planarGbuffer2);
                        ReleaseTexture(_planarGbuffer3);
                        ReleaseTexture(_planarHdrpLightLayer);
                        _planarGbuffer0 = default;
                        _planarGbuffer1 = default;
                        _planarGbuffer2 = default;
                        _planarGbuffer3 = default;
                        _planarHdrpLightLayer = default;
                        _planarGbufferSize = _planarReflSize;
                    }
                    _gbuffer0 = _planarGbuffer0;
                    _gbuffer1 = _planarGbuffer1;
                    _gbuffer2 = _planarGbuffer2;
                    _gbuffer3 = _planarGbuffer3;
                    _hdrpLightLayerTarget = _planarHdrpLightLayer;
                    _gbufferExtraTargets[0] = _gbuffer2;
                    _gbufferExtraTargets[1] = _gbuffer3;
                    _hdrpGBufferExtra[0] = _gbuffer2;
                    _hdrpGBufferExtra[1] = _gbuffer3;
                    _hdrpGBufferExtra[2] = _hdrpLightLayerTarget;
                    _gbufferWidth = _planarGbuffer0.IsValid ? _planarGbufferSize : 0;
                    _gbufferHeight = _planarGbuffer0.IsValid ? _planarGbufferSize : 0;
                    try
                    {
                        DrawDeferredOpaques(frameCtx, _planarRenderedScratch, token,
                            _planarUrpDeferredScratch, _planarBuiltinDeferredScratch, _planarHdrpDeferredScratch);
                    }
                    finally
                    {
                        _planarGbuffer0 = _gbuffer0;
                        _planarGbuffer1 = _gbuffer1;
                        _planarGbuffer2 = _gbuffer2;
                        _planarGbuffer3 = _gbuffer3;
                        _planarHdrpLightLayer = _hdrpLightLayerTarget;
                    }
                }

                if (anyGammaInPlanar)
                {
                    EnsureBuiltinGammaTarget(_planarReflSize, _planarReflSize);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, Vec4.Zero);
                    DrawUnifiedList(_builtinGammaTarget, _planarGammaScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: false, token);
                    ExecuteBuiltinGammaMergePass(_planarReflColor, _planarReflSize, _planarReflSize);
                }

                // Draw reflected skybox into uncovered pixels with Reversed-Z depth test.
                if (frameCtx.IsHdrpScene)
                {
                    DrawHdrpSkyBackdrop(_planarReflColor, _planarReflDepth, frameCtx);
                }
                else
                {
                    bool skyRendered = false;
                    if (frameCtx.Options.EnableSkybox && _skyboxMaterial != null)
                    {
                        skyRendered = DrawRealSkybox(_planarReflColor, _planarReflDepth, frameCtx, token);
                    }
                    if (!skyRendered)
                    {
                        DrawSkyBackdrop(viewRefl, projRefl, _planarReflSize, _planarReflSize, frameCtx.SceneLighting, linearOutput: true, depthTarget: _planarReflDepth);
                    }
                }

                if (_planarTransparentScratch.Count > 0)
                {
                    DrawUnifiedList(_planarReflColor, _planarTransparentScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: true, token);
                }
                _device.ClearBindings();
                if (filterPlanar)
                    FilterPlanarReflection();
            }
            finally
            {
                if (swappedPlanarGammaTarget)
                {
                    _planarGammaTarget = _builtinGammaTarget;
                }
                _target = savedTarget;
                _depthTexture = savedDepth;
                _opaqueCopy = savedOpaqueCopy;
                _gbuffer0 = savedG0;
                _gbuffer1 = savedG1;
                _gbuffer2 = savedG2;
                _gbuffer3 = savedG3;
                _hdrpLightLayerTarget = savedLightLayer;
                _gbufferExtraTargets[0] = savedG2;
                _gbufferExtraTargets[1] = savedG3;
                _hdrpGBufferExtra[0] = savedG2;
                _hdrpGBufferExtra[1] = savedG3;
                _hdrpGBufferExtra[2] = savedLightLayer;
                _gbufferWidth = savedGWidth;
                _gbufferHeight = savedGHeight;
                _builtinGammaTarget = savedGammaTarget;
                _builtinGammaWidth = savedGammaWidth;
                _builtinGammaHeight = savedGammaHeight;
                frameCtx.FrameId = savedFrameId;
                frameCtx.Width = savedWidth;
                frameCtx.Height = savedHeight;
                frameCtx.View = savedView;
                frameCtx.RenderProjection = savedProj;
                frameCtx.ViewProj = savedVp;
                frameCtx.InvViewProj = savedInvVp;
                frameCtx.Eye = savedEye;
                frameCtx.SceneLighting = savedSceneLighting;
                frameCtx.HdrpSsaoReady = savedHdrpSsaoReady;
                frameCtx.UrpSsaoReady = savedUrpSsaoReady;
            }

            frameCtx.ActivePlanarProbe = probe;
            frameCtx.PlanarReflViewProj = vpRefl;
            frameCtx.PlanarReflectionReady = true;
            LastFramePlanarReflectionActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        private bool IsDrawAbovePlanarMirror(in Scene3DShaderDraw draw, Vec3 origin, Vec3 normal, float clipBias)
        {
            ComputeDrawWorldAabb(in draw, out var low, out var high);
            var center = (low + high) * 0.5f;
            var extent = (high - low) * 0.5f;
            float signedCenter = Vec3.Dot(center - origin, normal);
            float projectedExtent = MathF.Abs(normal.X) * extent.X
                + MathF.Abs(normal.Y) * extent.Y
                + MathF.Abs(normal.Z) * extent.Z;
            return (signedCenter + projectedExtent) > clipBias;
        }

        private void RenderPlanarReflectionCompositePass(SceneFrameContext frameCtx)
        {
            if (!frameCtx.PlanarReflectionReady || frameCtx.ActivePlanarProbe is not { } probe || !_planarReflColor.IsValid)
            {
                return;
            }

            if (!_advPlanarInitialized)
            {
                _advPlanarCompositePipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedPlanarReflectionCompositePsBytecode);
                _advPlanarCompositeCb = _device.CreateBuffer<AdvancedPlanarCompositeCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_advPlanarCompositeCb, GpuMemoryCategory.ConstantBuffers);
                _advPlanarInitialized = true;
            }
            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            var normal = probe.PlaneNormalUnity;
            float nLenSq = normal.LengthSquared();
            normal = float.IsFinite(nLenSq) && nLenSq > 1e-8f ? normal / MathF.Sqrt(nLenSq) : Vec3.UnitY;

            var right = probe.PlaneRightUnity;
            float rLenSq = right.LengthSquared();
            right = float.IsFinite(rLenSq) && rLenSq > 1e-8f ? right / MathF.Sqrt(rLenSq) : Vec3.UnitX;

            var fwd = probe.PlaneForwardUnity;
            float fLenSq = fwd.LengthSquared();
            fwd = float.IsFinite(fLenSq) && fLenSq > 1e-8f ? fwd / MathF.Sqrt(fLenSq) : Vec3.UnitZ;

            var cb = new AdvancedPlanarCompositeCb
            {
                InvViewProj = frameCtx.InvViewProj,
                PlanarReflViewProj = frameCtx.PlanarReflViewProj,
                OriginAndThickness = new Vec4(probe.PlaneOriginUnity, MathF.Max(0.05f, probe.PlaneThickness)),
                NormalAndIntensity = new Vec4(normal, float.IsFinite(probe.Intensity * probe.Weight) ? MathF.Max(0f, probe.Intensity * probe.Weight) : 0f),
                RightAndExtentX = new Vec4(right, MathF.Max(0.05f, probe.HalfExtents.X)),
                ForwardAndExtentZ = new Vec4(fwd, MathF.Max(0.05f, probe.HalfExtents.Y)),
                CameraAndBlend = new Vec4(frameCtx.Eye, MathF.Max(0.05f, probe.BlendDistance)),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height)
            };
            _device.UpdateBuffer<AdvancedPlanarCompositeCb>(_advPlanarCompositeCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advPlanarCompositePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedPlanarCompositeCb.Slot, _advPlanarCompositeCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _planarReflColor);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }
    }
}

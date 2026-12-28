using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ScenePlanarCompositeCb
        {
            public const int Slot = 0;
            public Mat4 InvViewProj;
            public Mat4 PlanarReflViewProj;
            public Vec4 OriginAndThickness;
            public Vec4 NormalAndIntensity;
            public Vec4 RightAndExtentX;
            public Vec4 ForwardAndExtentZ;
            public Vec4 CameraAndBlend;
            public Vec4 ScreenSize;
            public Vec4 ExtraParams;
            public Vec4 SurfaceFlags;
            public Vec4 HdrpParams;
        }

        private struct PlanarProbeRenderSlot
        {
            public GpuTextureHandle Color;
            public GpuTextureHandle Depth;
            public GpuTextureHandle Gbuffer0, Gbuffer1, Gbuffer2, Gbuffer3, HdrpLightLayer;
            public int GbufferSize;
            public GpuTextureHandle GammaTarget;
            public int GammaSize;
            public int Size;
            public bool HasMips;
            public bool HasStencil;
            public Mat4 ViewProj;
            public Scene3DPlanarReflectionProbe? Probe;
            public float Score;
            public int MipCount;
        }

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
        private readonly List<PlanarProbeRenderSlot> _planarProbeSlots = new();
        private readonly List<(Scene3DPlanarReflectionProbe Probe, float Score)> _planarCandidatesScratch = new();
        private int _activePlanarProbeCount;
        private readonly List<Scene3DShaderDraw> _planarDrawsScratch = new();
        private readonly List<Scene3DShaderDraw> _planarOnlyScratch = new();
        private readonly List<Scene3DShaderDraw> _planarUrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _planarBuiltinDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _planarHdrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _planarGammaScratch = new();
        private readonly List<Scene3DShaderDraw> _planarTransparentScratch = new();
        private readonly BitsetReadOnlySet _planarRenderedScratch = new();

        private bool _planarReflHasStencil;

        internal int ActivePlanarProbeCount => _activePlanarProbeCount;

        internal GpuTextureHandle GetActivePlanarProbeColor(int index) =>
            (uint)index < (uint)_activePlanarProbeCount ? _planarProbeSlots[index].Color : default;

        private void EnsurePlanarReflectionResources(int resolution, bool rough)
        {
            int size = resolution > 0 ? resolution : 256;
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

        private void EnsurePlanarSlotResources(int slotIndex, int resolution, bool rough, out PlanarProbeRenderSlot slot)
        {
            int size = resolution > 0 ? resolution : 256;
            bool needStencil = NeedsD3D11DepthStencil();

            if (slotIndex == 0)
            {
                EnsurePlanarReflectionResources(size, rough);
                slot = new PlanarProbeRenderSlot
                {
                    Color = _planarReflColor,
                    Depth = _planarReflDepth,
                    Gbuffer0 = _planarGbuffer0,
                    Gbuffer1 = _planarGbuffer1,
                    Gbuffer2 = _planarGbuffer2,
                    Gbuffer3 = _planarGbuffer3,
                    HdrpLightLayer = _planarHdrpLightLayer,
                    GbufferSize = _planarGbufferSize,
                    GammaTarget = _planarGammaTarget,
                    GammaSize = _planarGammaSize,
                    Size = _planarReflSize,
                    HasMips = _planarHasMips,
                    HasStencil = _planarReflHasStencil,
                    MipCount = _planarHasMips ? PreviewTextureFormatInfo.ComputeFullMipCount(_planarReflSize, _planarReflSize) : 1
                };
                if (_planarProbeSlots.Count == 0)
                    _planarProbeSlots.Add(slot);
                else
                    _planarProbeSlots[0] = slot;
                return;
            }

            while (_planarProbeSlots.Count <= slotIndex)
                _planarProbeSlots.Add(default);

            slot = _planarProbeSlots[slotIndex];
            if (!slot.Color.IsValid || slot.Size != size || (rough && !slot.HasMips))
            {
                ReleaseTexture(slot.Color);
                slot.Color = _device.CreateTexture(new PreviewTextureDesc(
                    Width: size,
                    Height: size,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    GenerateMips: rough));
                _device.TagTextureCategory(slot.Color, GpuMemoryCategory.ReflectionResources);
                slot.HasMips = rough;
            }
            if (!slot.Depth.IsValid || slot.Size != size || slot.HasStencil != needStencil)
            {
                ReleaseTexture(slot.Depth);
                slot.Depth = _device.CreateTexture(new PreviewTextureDesc(
                    Width: size,
                    Height: size,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: needStencil));
                _device.TagTextureCategory(slot.Depth, GpuMemoryCategory.ReflectionResources);
                slot.Size = size;
                slot.HasStencil = needStencil;
            }
            slot.MipCount = slot.HasMips ? PreviewTextureFormatInfo.ComputeFullMipCount(size, size) : 1;
            _planarProbeSlots[slotIndex] = slot;
        }

        private void ReleasePlanarReflectionTargets()
        {
            for (int i = 1; i < _planarProbeSlots.Count; i++)
            {
                ReleaseTexture(_planarProbeSlots[i].Color);
                ReleaseTexture(_planarProbeSlots[i].Depth);
                ReleaseTexture(_planarProbeSlots[i].Gbuffer0);
                ReleaseTexture(_planarProbeSlots[i].Gbuffer1);
                ReleaseTexture(_planarProbeSlots[i].Gbuffer2);
                ReleaseTexture(_planarProbeSlots[i].Gbuffer3);
                ReleaseTexture(_planarProbeSlots[i].HdrpLightLayer);
                ReleaseTexture(_planarProbeSlots[i].GammaTarget);
            }
            _planarProbeSlots.Clear();
            _planarCandidatesScratch.Clear();
            _activePlanarProbeCount = 0;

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

        internal void DisposeMultiPlanarResources()
        {
            ReleasePlanarReflectionTargets();
            ReleaseBuffer(_advPlanarCompositeCb);
            ReleaseGraphicsPipeline(_planarDepthPipeline);
            ReleaseGraphicsPipeline(_advPlanarCompositePipeline);
            _advPlanarCompositeCb = default;
            _planarDepthPipeline = default;
            _advPlanarCompositePipeline = default;
            _advPlanarInitialized = false;
        }

        private void GatherPlanarDraws(
            List<Scene3DShaderDraw> source,
            List<Scene3DShaderDraw> dest,
            in ScenePlanarReflectionCamera mirrorCam,
            Scene3DPlanarReflectionProbe probe,
            ref bool filterPlanar)
        {
            dest.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                var d = source[i];
                ComputeDrawWorldAabb(in d, out var low, out var high);
                if (!filterPlanar)
                    filterPlanar = IsRoughPlanarReceiver(in d, low, high, probe);
                if (mirrorCam.ShouldIncludeBounds(low, high))
                {
                    dest.Add(d with { ViewDepth = MathF.Abs(Vec3.Transform((low + high) * 0.5f, mirrorCam.ReflectedView).Z) });
                }
            }
        }

        private void CollectActivePlanarCandidates(Vec3 eyeUnity, uint lightLayers)
        {
            _planarCandidatesScratch.Clear();
            var source = _planarReflectionProbes.Count > 0 ? _planarReflectionProbes : _autoPlanarReflectionProbes;
            for (int i = 0; i < source.Count; i++)
            {
                var candidate = source[i];
                float w = Scene3DPlanarReflectionProbe.EvaluateWeight(candidate, eyeUnity, lightLayers);
                if (w <= 0f)
                {
                    continue;
                }
                float distSq = Vec3.DistanceSquared(eyeUnity, candidate.PlaneOriginUnity);
                float score = w / (1f + MathF.Sqrt(MathF.Max(0f, distSq)) * 0.05f);
                _planarCandidatesScratch.Add((candidate, score));
            }

            if (_planarCandidatesScratch.Count > 1)
            {
                _planarCandidatesScratch.Sort(static (a, b) => b.Score.CompareTo(a.Score));
            }
        }

        private void RenderPlanarReflectionPass(SceneFrameContext frameCtx, CancellationToken token)
        {
            frameCtx.PlanarReflectionReady = false;
            frameCtx.ActivePlanarProbe = null;
            frameCtx.PlanarReflViewProj = Mat4.Identity;
            _activePlanarProbeCount = 0;

            uint lightLayers = frameCtx.SceneLighting?.Camera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue;
            CollectActivePlanarCandidates(frameCtx.Eye, lightLayers);
            if (_planarCandidatesScratch.Count == 0)
            {
                return;
            }

            bool usesZeroToOneDepth = _device.Capabilities.SupportsClipControlZeroToOne;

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

            try
            {
                for (int probeIdx = 0; probeIdx < _planarCandidatesScratch.Count; probeIdx++)
                {
                    token.ThrowIfCancellationRequested();
                    var (probe, score) = _planarCandidatesScratch[probeIdx];
                    var origin = probe.PlaneOriginUnity;
                    var normal = probe.PlaneNormalUnity;
                    float clipBias = float.IsFinite(probe.ClipPlaneOffset) ? MathF.Max(0f, probe.ClipPlaneOffset) : 0f;
                    var mirrorCam = ScenePlanarCamera.BuildMirroredReflectionCamera(
                        in savedView,
                        in savedProj,
                        savedEye,
                        origin,
                        normal,
                        clipPlaneOffset: clipBias,
                        includeTransparents: true,
                        usesZeroToOneDepth: usesZeroToOneDepth);

                    var viewRefl = mirrorCam.ReflectedView;
                    var projRefl = mirrorCam.ReflectedProjection;
                    var vpRefl = mirrorCam.ReflectedViewProj;
                    var invVpRefl = mirrorCam.ReflectedInvViewProj;
                    var eyeRefl = mirrorCam.ReflectedEye;

                    bool filterPlanar = false;
                    GatherPlanarDraws(_opaqueLinearScratch, _planarDrawsScratch, in mirrorCam, probe, ref filterPlanar);
                    GatherPlanarDraws(_opaqueDeferredScratch, _planarUrpDeferredScratch, in mirrorCam, probe, ref filterPlanar);
                    GatherPlanarDraws(_builtinDeferredScratch, _planarBuiltinDeferredScratch, in mirrorCam, probe, ref filterPlanar);
                    GatherPlanarDraws(_hdrpDeferredScratch, _planarHdrpDeferredScratch, in mirrorCam, probe, ref filterPlanar);
                    GatherPlanarDraws(_opaqueGammaScratch, _planarGammaScratch, in mirrorCam, probe, ref filterPlanar);
                    GatherPlanarDraws(_transparentScratch, _planarTransparentScratch, in mirrorCam, probe, ref filterPlanar);
                    foreach (var reflected in _planarOnlyScratch)
                    {
                        ComputeDrawWorldAabb(in reflected, out var low, out var high);
                        if (!mirrorCam.ShouldIncludeBounds(low, high)) continue;
                        List<Scene3DShaderDraw> dest;
                        if (reflected.IsFallbackPbr)
                        {
                            if (!TryGetFallbackMaterial(reflected.MaterialKey, out var material)) continue;
                            dest = material.Transparent ? _planarTransparentScratch : _planarDrawsScratch;
                        }
                        else
                        {
                            if (!TryGetMaterial(reflected.MaterialKey, out var material)
                                || material.IsHdrpDistortionOnly || material.IsHdrpMeshDecal || material.IsUrpMeshDecal)
                                continue;
                            dest = material.Transparent ? _planarTransparentScratch
                                : !material.IsDeferredGBuffer ? (material.IsLinear ? _planarDrawsScratch : _planarGammaScratch)
                                : material.Scene.PipelineKind == RenderPipelineKind.Hdrp ? _planarHdrpDeferredScratch
                                : material.Scene.PipelineKind == RenderPipelineKind.BuiltIn ? _planarBuiltinDeferredScratch
                                : _planarUrpDeferredScratch;
                        }
                        dest.Add(reflected with { ViewDepth = MathF.Abs(Vec3.Transform((low + high) * 0.5f, viewRefl).Z) });
                    }
                    if (_planarTransparentScratch.Count > 1)
                        _planarTransparentScratch.Sort(_transparentSortComparison);

                    EnsurePlanarSlotResources(_activePlanarProbeCount, probe.Resolution, filterPlanar, out var slot);
                    int slotSize = slot.Size;

                    bool anyDeferredInPlanar = _planarUrpDeferredScratch.Count > 0
                        || _planarBuiltinDeferredScratch.Count > 0
                        || _planarHdrpDeferredScratch.Count > 0;
                    bool anyGammaInPlanar = _planarGammaScratch.Count > 0;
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

                    _target = slot.Color;
                    _depthTexture = slot.Depth;
                    _opaqueCopy = default;
                    if (swappedPlanarGammaTarget)
                    {
                        if (slot.GammaSize != slotSize)
                        {
                            ReleaseTexture(slot.GammaTarget);
                            slot.GammaTarget = default;
                            slot.GammaSize = slotSize;
                        }
                        _builtinGammaTarget = slot.GammaTarget;
                        _builtinGammaWidth = slot.GammaTarget.IsValid ? slot.GammaSize : 0;
                        _builtinGammaHeight = slot.GammaTarget.IsValid ? slot.GammaSize : 0;
                    }

                    frameCtx.FrameId = ++_frameId;
                    frameCtx.Width = slotSize;
                    frameCtx.Height = slotSize;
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
                    bool reversedZ = IsReversedZProjection(in projRefl);
                    _device.ClearDepth(slot.Depth, reversedZ ? 0f : 1f, clearStencil: slot.HasStencil);
                    _device.ClearColor(slot.Color, new Vec4(0f, 0f, 0f, 1f));

                    if (anyFallbackInPlanar)
                    {
                        PrepareFallbackSceneFrameCb(frameCtx);
                    }

                    _planarRenderedScratch.Reset();
                    if (_planarDrawsScratch.Count > 0)
                    {
                        DrawUnifiedList(slot.Color, _planarDrawsScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: false, token);
                    }

                    if (anyDeferredInPlanar)
                    {
                        if (slot.GbufferSize != slotSize)
                        {
                            ReleaseTexture(slot.Gbuffer0);
                            ReleaseTexture(slot.Gbuffer1);
                            ReleaseTexture(slot.Gbuffer2);
                            ReleaseTexture(slot.Gbuffer3);
                            ReleaseTexture(slot.HdrpLightLayer);
                            slot.Gbuffer0 = default;
                            slot.Gbuffer1 = default;
                            slot.Gbuffer2 = default;
                            slot.Gbuffer3 = default;
                            slot.HdrpLightLayer = default;
                            slot.GbufferSize = slotSize;
                        }
                        _gbuffer0 = slot.Gbuffer0;
                        _gbuffer1 = slot.Gbuffer1;
                        _gbuffer2 = slot.Gbuffer2;
                        _gbuffer3 = slot.Gbuffer3;
                        _hdrpLightLayerTarget = slot.HdrpLightLayer;
                        _gbufferExtraTargets[0] = _gbuffer2;
                        _gbufferExtraTargets[1] = _gbuffer3;
                        _hdrpGBufferExtra[0] = _gbuffer2;
                        _hdrpGBufferExtra[1] = _gbuffer3;
                        _hdrpGBufferExtra[2] = _hdrpLightLayerTarget;
                        _gbufferWidth = slot.Gbuffer0.IsValid ? slot.GbufferSize : 0;
                        _gbufferHeight = slot.Gbuffer0.IsValid ? slot.GbufferSize : 0;
                        try
                        {
                            DrawDeferredOpaques(frameCtx, _planarRenderedScratch, token,
                                _planarUrpDeferredScratch, _planarBuiltinDeferredScratch, _planarHdrpDeferredScratch);
                        }
                        finally
                        {
                            slot.Gbuffer0 = _gbuffer0;
                            slot.Gbuffer1 = _gbuffer1;
                            slot.Gbuffer2 = _gbuffer2;
                            slot.Gbuffer3 = _gbuffer3;
                            slot.HdrpLightLayer = _hdrpLightLayerTarget;
                            if (_activePlanarProbeCount == 0)
                            {
                                _planarGbuffer0 = slot.Gbuffer0;
                                _planarGbuffer1 = slot.Gbuffer1;
                                _planarGbuffer2 = slot.Gbuffer2;
                                _planarGbuffer3 = slot.Gbuffer3;
                                _planarHdrpLightLayer = slot.HdrpLightLayer;
                                _planarGbufferSize = slot.GbufferSize;
                            }
                        }
                    }

                    if (anyGammaInPlanar)
                    {
                        EnsureBuiltinGammaTarget(slotSize, slotSize);
                        _device.ClearBindings();
                        _device.ClearColor(_builtinGammaTarget, Vec4.Zero);
                        DrawUnifiedList(_builtinGammaTarget, _planarGammaScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: false, token);
                        ExecuteBuiltinGammaMergePass(slot.Color, slotSize, slotSize);
                    }

                    if (swappedPlanarGammaTarget)
                    {
                        slot.GammaTarget = _builtinGammaTarget;
                        slot.GammaSize = slotSize;
                        if (_activePlanarProbeCount == 0)
                        {
                            _planarGammaTarget = slot.GammaTarget;
                            _planarGammaSize = slot.GammaSize;
                        }
                    }
                    _planarProbeSlots[_activePlanarProbeCount] = slot;

                    if (frameCtx.IsHdrpScene)
                    {
                        DrawHdrpSkyBackdrop(slot.Color, slot.Depth, frameCtx);
                    }
                    else
                    {
                        bool skyRendered = false;
                        if (frameCtx.Options.EnableSkybox && _skyboxMaterial != null)
                        {
                            skyRendered = DrawRealSkybox(slot.Color, slot.Depth, frameCtx, token);
                        }
                        if (!skyRendered)
                        {
                            DrawSkyBackdrop(viewRefl, projRefl, slotSize, slotSize, frameCtx.SceneLighting, linearOutput: true, depthTarget: slot.Depth);
                        }
                    }

                    if (_planarTransparentScratch.Count > 0)
                    {
                        DrawUnifiedList(slot.Color, _planarTransparentScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: true, token);
                    }
                    _device.ClearBindings();
                    if (filterPlanar)
                    {
                        FilterPlanarReflection(slot.Color, slot.Depth, slotSize);
                    }

                    slot.ViewProj = vpRefl;
                    slot.Probe = probe;
                    slot.Score = score;
                    _planarProbeSlots[_activePlanarProbeCount] = slot;
                    _activePlanarProbeCount++;
                    LastFrameAdvancedPostFxPassCount++;
                }
            }
            finally
            {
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

            if (_activePlanarProbeCount > 0)
            {
                var primary = _planarProbeSlots[0];
                frameCtx.ActivePlanarProbe = primary.Probe;
                frameCtx.PlanarReflViewProj = primary.ViewProj;
                frameCtx.PlanarReflectionReady = true;
                LastFramePlanarReflectionActive = true;
            }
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
            if (!frameCtx.PlanarReflectionReady || _activePlanarProbeCount <= 0)
            {
                return;
            }

            if (!_advPlanarInitialized)
            {
                _advPlanarCompositePipeline = CreateFullscreenEffectPipeline(ReadSceneShaderBytecode("ScenePlanarComposite.dxbc"));
                _advPlanarCompositeCb = _device.CreateBuffer<ScenePlanarCompositeCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_advPlanarCompositeCb, GpuMemoryCategory.ConstantBuffers);
                _advPlanarInitialized = true;
            }

            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            float gbufferLayout = 0f;
            GpuTextureHandle normalRoughnessTex;
            if (_hasOpaqueReflectionSurface)
            {
                normalRoughnessTex = _reflectionNormalTex;
                gbufferLayout = 2f;
            }
            else if (frameCtx.IsHdrpScene && _gbuffer1.IsValid)
            {
                normalRoughnessTex = _gbuffer1;
                gbufferLayout = 1f;
            }
            else if (frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid)
            {
                normalRoughnessTex = _urpCameraNormalsTexture;
                gbufferLayout = 2f;
            }
            else if (_gbuffer2.IsValid)
            {
                normalRoughnessTex = _gbuffer2;
                gbufferLayout = 2f;
            }
            else
            {
                normalRoughnessTex = EnsureHdrpBlack2D();
            }

            bool isHdrpGBuffer = gbufferLayout == 1f;
            bool hasAlbedoOrG0 = _hasOpaqueReflectionSurface || (frameCtx.IsHdrpScene && _gbuffer0.IsValid);
            var albedoOrG0Tex = _hasOpaqueReflectionSurface ? _refractionTintTex : hasAlbedoOrG0 ? _gbuffer0 : EnsureHdrpBlack2D();
            bool hasSpecularOrG2 = isHdrpGBuffer && _gbuffer2.IsValid;
            var specularOrG2Tex = hasSpecularOrG2 ? _gbuffer2 : EnsureHdrpBlack2D();
            int hdrpGen = frameCtx.IsHdrpScene ? ResolveHdrpGeneration(frameCtx) : 14;

            // Composite back-to-front by score so the highest-priority planar probe refines overlapping regions cleanly.
            for (int i = _activePlanarProbeCount - 1; i >= 0; i--)
            {
                var slot = _planarProbeSlots[i];
                if (slot.Probe is not { } probe || !slot.Color.IsValid)
                {
                    continue;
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

                float intensity = float.IsFinite(probe.Intensity) ? MathF.Max(0f, probe.Intensity) : 0f;
                float weight = float.IsFinite(probe.Weight) ? Math.Clamp(probe.Weight, 0f, 1f) : 0f;
                float maxMip = slot.HasMips ? MathF.Max(0f, slot.MipCount - 1) : 0f;
                float minExtent = MathF.Min(MathF.Max(probe.HalfExtents.X, 1e-4f), MathF.Max(probe.HalfExtents.Y, 1e-4f));
                float blendDist = MathF.Max(0f, probe.BlendDistance);
                float edgeFadeDist = blendDist > 0f ? Math.Clamp(blendDist / (minExtent * 2f), 0f, 0.5f) : 0f;

                var cb = new ScenePlanarCompositeCb
                {
                    InvViewProj = frameCtx.InvViewProj,
                    PlanarReflViewProj = slot.ViewProj,
                    OriginAndThickness = new Vec4(probe.PlaneOriginUnity, MathF.Max(0f, probe.PlaneThickness)),
                    NormalAndIntensity = new Vec4(normal, intensity),
                    RightAndExtentX = new Vec4(right, MathF.Max(0f, probe.HalfExtents.X)),
                    ForwardAndExtentZ = new Vec4(fwd, MathF.Max(0f, probe.HalfExtents.Y)),
                    CameraAndBlend = new Vec4(frameCtx.Eye, blendDist),
                    ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                    ExtraParams = new Vec4(reversedZ ? 1f : 0f, slot.HasMips ? 1f : 0f, maxMip, slot.HasMips ? 0.5f : 1f),
                    SurfaceFlags = new Vec4(gbufferLayout, hasAlbedoOrG0 ? 1f : 0f, weight, edgeFadeDist),
                    HdrpParams = new Vec4(hdrpGen, hasSpecularOrG2 ? 1f : 0f, 0f, 0f)
                };
                _device.UpdateBuffer<ScenePlanarCompositeCb>(_advPlanarCompositeCb, [cb]);

                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: default,
                    Pipeline: _advPlanarCompositePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ScenePlanarCompositeCb.Slot, _advPlanarCompositeCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, slot.Color);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, normalRoughnessTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, albedoOrG0Tex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, specularOrG2Tex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
                LastFrameAdvancedPostFxPassCount++;
            }
        }
    }
}

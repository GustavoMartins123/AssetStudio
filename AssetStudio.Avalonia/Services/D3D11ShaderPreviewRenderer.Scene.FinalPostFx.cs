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
        private GpuGraphicsPipelineHandle _advDofPipeline;
        private GpuBufferHandle _advDofCb;
        private bool _advDofInitialized;

        private GpuGraphicsPipelineHandle _advMotionBlurPipeline;
        private GpuBufferHandle _advMotionBlurCb;
        private bool _advMotionBlurInitialized;

        private GpuGraphicsPipelineHandle _advSplitToningPipeline;
        private GpuBufferHandle _advSplitToningCb;
        private bool _advSplitToningInitialized;

        private GpuGraphicsPipelineHandle _advFinalPostFxPipeline;
        private GpuBufferHandle _advFinalPostFxCb;
        private GpuTextureHandle _advPostFxLdrScratch;
        private int _advPostFxLdrWidth;
        private int _advPostFxLdrHeight;
        private bool _advFinalPostFxInitialized;

        // --- 5E. Depth of Field (Gaussian, Physical Bokeh, HDRP Manual) ---

        private void EnsureAdvancedDofResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advDofInitialized)
            {
                return;
            }
            _advDofPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedDofPsBytecode);
            _advDofCb = _device.CreateBuffer<AdvancedDofCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advDofInitialized = true;
        }

        private void RenderAdvancedDofPass(SceneFrameContext frameCtx)
        {
            var dof = frameCtx.AdvancedPostFx.DepthOfField;
            if (!dof.IsActive)
            {
                return;
            }

            EnsureAdvancedDofResources();
            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            Vec4 params0;
            Vec4 params2 = default;
            Vec4 params4 = new(0f, 0f, isOrtho ? 1f : 0f, 0f);

            if (dof.Mode == AdvancedDofMode.Gaussian)
            {
                float start = MathF.Max(0f, dof.GaussianStart);
                float end = MathF.Max(start + 1e-3f, dof.GaussianEnd);
                float maxBlurPx = Math.Clamp(dof.GaussianMaxRadius * 8f, 0.5f, 32f);
                params0 = new Vec4(1f, start, 1f / (end - start), maxBlurPx);
            }
            else if (dof.Mode == AdvancedDofMode.Bokeh)
            {
                float focus = MathF.Max(0.05f, dof.FocusDistance);
                float fMeters = Math.Clamp(dof.FocalLength, 1f, 300f) * 0.001f;
                float aperture = Math.Clamp(dof.Aperture, 0.5f, 32f);
                float cocScale = Math.Clamp((fMeters * fMeters) / (aperture * MathF.Max(focus - fMeters, 0.05f) * 0.024f) * 6f, 0.1f, 8f);
                float maxBlurPx = Math.Clamp(12f * MathF.Min(cocScale, 2f), 2f, 28f);
                params0 = new Vec4(2f, focus, cocScale, maxBlurPx);
            }
            else
            {
                float nearMax = Math.Clamp(dof.NearMaxBlur, 0f, 32f);
                float farMax = Math.Clamp(dof.FarMaxBlur, 0f, 32f);
                params0 = new Vec4(3f, 0f, 0f, MathF.Max(nearMax, farMax));
                params2 = new Vec4(dof.NearFocusStart, dof.NearFocusEnd, dof.FarFocusStart, dof.FarFocusEnd);
                params4 = new Vec4(nearMax, farMax, isOrtho ? 1f : 0f, 0f);
            }

            var cb = new AdvancedDofCb
            {
                Params0 = params0,
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, frameCtx.Near, frameCtx.Far),
                Params2 = params2,
                ZBufferParams = ReversedDepthParameters(frameCtx.Near, frameCtx.Far),
                Params4 = params4
            };
            _device.UpdateBuffer(_advDofCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advDofPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedDofCb.Slot, _advDofCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5F. Camera Velocity Motion Blur ---

        private void EnsureAdvancedMotionBlurResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advMotionBlurInitialized)
            {
                return;
            }
            _advMotionBlurPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedMotionBlurPsBytecode);
            _advMotionBlurCb = _device.CreateBuffer<AdvancedMotionBlurCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advMotionBlurInitialized = true;
        }

        private void RenderAdvancedMotionBlurPass(SceneFrameContext frameCtx)
        {
            var mb = frameCtx.AdvancedPostFx.MotionBlur;
            if (!mb.IsActive)
            {
                return;
            }

            bool hasExplicit = mb.ExplicitScreenVelocity.LengthSquared() > 1e-8f;
            var camMotion = _motionTracker.ActiveCamera;
            bool hasMotionHistory = (camMotion.HasValidHistory && !camMotion.WasCutThisFrame && camMotion.FramesSinceReset > 0) || _hasPrevFrameViewProj;
            if (!hasMotionHistory && !hasExplicit)
            {
                return;
            }

            // Skip camera-reprojection velocity on cuts/resizes/teleports unless explicit velocity is provided.
            Mat4 prevVp = camMotion.HasValidHistory && !camMotion.WasCutThisFrame && camMotion.FramesSinceReset > 0
                ? camMotion.PreviousViewProj
                : (_hasPrevFrameViewProj && Vec3.DistanceSquared(frameCtx.Eye, _prevFrameEye) < 10000f
                    ? _prevFrameViewProj
                    : frameCtx.ViewProj);

            if (!hasExplicit && prevVp == frameCtx.ViewProj)
            {
                return;
            }

            EnsureAdvancedMotionBlurResources();
            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            var cb = new AdvancedMotionBlurCb
            {
                InvViewProj = frameCtx.InvViewProj,
                PrevViewProj = prevVp,
                Params0 = new Vec4(
                    Math.Clamp(mb.Intensity, 0f, 4f),
                    Math.Clamp(mb.Clamp, 1e-4f, 0.25f),
                    9f,
                    Math.Clamp(mb.MinimumVelocity, 0f, 0.1f)),
                Params1 = new Vec4(
                    1f / frameCtx.Width,
                    1f / frameCtx.Height,
                    Math.Clamp(mb.ExplicitScreenVelocity.X, -0.25f, 0.25f),
                    Math.Clamp(mb.ExplicitScreenVelocity.Y, -0.25f, 0.25f))
            };
            _device.UpdateBuffer(_advMotionBlurCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advMotionBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedMotionBlurCb.Slot, _advMotionBlurCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5G. Split Toning (URP + HDRP Parity) ---

        private void EnsureAdvancedSplitToningResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advSplitToningInitialized)
            {
                return;
            }
            _advSplitToningPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedSplitToningPsBytecode);
            _advSplitToningCb = _device.CreateBuffer<AdvancedSplitToningCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advSplitToningInitialized = true;
        }

        private void RenderAdvancedSplitToningPass(SceneFrameContext frameCtx)
        {
            var st = frameCtx.AdvancedPostFx.SplitToning;
            if (!st.IsActive)
            {
                return;
            }

            EnsureAdvancedSplitToningResources();
            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            var cb = new AdvancedSplitToningCb
            {
                ShadowsAndBalance = new Vec4(
                    Vec3.Max(st.ShadowsColor, Vec3.Zero),
                    Math.Clamp(st.Balance * 0.01f, -1f, 1f)),
                HighlightsAndFlag = new Vec4(
                    Vec3.Max(st.HighlightsColor, Vec3.Zero),
                    1f)
            };
            _device.UpdateBuffer(_advSplitToningCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advSplitToningPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedSplitToningCb.Slot, _advSplitToningCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5H. Final Secondary Uber PostFX (Lens Distortion + Chromatic Aberration + Film Grain) ---

        private void EnsureAdvancedFinalPostFxResources(int width, int height)
        {
            EnsureFullscreenPostPipelines();
            if (!_advFinalPostFxInitialized)
            {
                _advFinalPostFxPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedFinalPostFxPsBytecode);
                _advFinalPostFxCb = _device.CreateBuffer<AdvancedFinalPostFxCb>([default], PreviewBufferKind.Constant, mutable: true);
                _advFinalPostFxInitialized = true;
            }
            if (!_advPostFxLdrScratch.IsValid || _advPostFxLdrWidth != width || _advPostFxLdrHeight != height)
            {
                ReleaseTexture(_advPostFxLdrScratch);
                _advPostFxLdrScratch = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _advPostFxLdrWidth = width;
                _advPostFxLdrHeight = height;
            }
        }

        private void RunAdvancedFinalPostFxPass(
            GpuTextureHandle ldrSource,
            GpuTextureHandle presentDestination,
            int width,
            int height,
            SceneFrameContext frameCtx)
        {
            var ld = frameCtx.AdvancedPostFx.LensDistortion;
            var ca = frameCtx.AdvancedPostFx.ChromaticAberration;
            var fg = frameCtx.AdvancedPostFx.FilmGrain;

            float intensity100 = ld.IsActive ? Math.Clamp(ld.Intensity, -1f, 1f) * 100f : 0f;
            float amount = 1.6f * MathF.Max(MathF.Abs(intensity100), 1f);
            float theta = (MathF.PI / 180f) * MathF.Min(160f, amount);
            float sigma = 2f * MathF.Tan(theta * 0.5f);
            float invScale = 1f / Math.Clamp(ld.Scale, 0.01f, 5f);
            float lensP2X = intensity100 >= 0f ? theta : (1f / MathF.Max(theta, 1e-5f));

            float cx = float.IsFinite(ld.Center.X) ? ld.Center.X * 2f - 1f : 0f;
            float cy = float.IsFinite(ld.Center.Y) ? ld.Center.Y * 2f - 1f : 0f;
            float xMult = Math.Clamp(ld.XMultiplier, 0f, 1f);
            float yMult = Math.Clamp(ld.YMultiplier, 0f, 1f);
            float seed = float.IsFinite(frameCtx.Time) ? MathF.Floor(frameCtx.Time * 24f) * 0.137f : 0f;

            var cb = new AdvancedFinalPostFxCb
            {
                LensP1 = new Vec4(cx, cy, MathF.Max(xMult, 1e-4f), MathF.Max(yMult, 1e-4f)),
                LensP2 = new Vec4(lensP2X, sigma, invScale, intensity100),
                CaAndGrain0 = new Vec4(
                    ca.IsActive ? Math.Clamp(ca.Intensity, 0f, 2f) : 0f,
                    fg.IsActive ? Math.Clamp(fg.Intensity, 0f, 2f) : 0f,
                    Math.Clamp(fg.Response, 0f, 1f),
                    fg.GrainScalePixels),
                ScreenAndSeed = new Vec4(width, height, seed, ld.IsActive ? 1f : 0f)
            };
            _device.UpdateBuffer(_advFinalPostFxCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: presentDestination,
                DepthTarget: default,
                Pipeline: _advFinalPostFxPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedFinalPostFxCb.Slot, _advFinalPostFxCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, ldrSource);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private byte[] ExecuteGpuTonemapWithFinalPostFxAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            bool useUrpExtendedPostFx,
            Scene3DCameraColor? urpEvaluatedColor,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureAdvancedFinalPostFxResources(width, height);

            // Route tonemap -> final post-fx intermediate target through the shared Scene3DRenderGraph
            // so transient LDR targets alias across passes without pinning redundant dedicated textures.
            var rg = SceneRenderGraph;
            rg.BeginFrame();
            try
            {
                var ldrDesc = new RenderGraphTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
                var hdrImport = rg.ImportTexture("SceneHdrColor", hdrTarget, new RenderGraphTextureDesc(
                    width, height, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                var ldrTransient = rg.CreateTransientTexture("TonemapLdrTransient", ldrDesc);
                rg.AddPass("TonemapResolve", [hdrImport], [ldrTransient], null);
                rg.AddPass("FinalPostFxConsume", [ldrTransient], [], null);
                rg.Compile();
                var ldrScratch = rg.ResolveTexture(ldrTransient);
                if (!ldrScratch.IsValid)
                {
                    ldrScratch = _advPostFxLdrScratch;
                }

                if (frameCtx.HasHdrpVolumeState)
                {
                    EnsureHdrpTonemapPipeline();
                    var cb = BuildHdrpTonemapCb(frameCtx, width, height, out var bloomTex, out var autoExpTex);
                    if (!HdrpCameraColorCbEquals(in cb, in _hdrpCameraColorLast))
                    {
                        _device.UpdateBuffer(_hdrpCameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(in cb, 1));
                        _hdrpCameraColorLast = cb;
                    }
                    RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, ldrScratch, width, height);
                }
                else if (useUrpExtendedPostFx && urpEvaluatedColor.HasValue)
                {
                    EnsureHdrpTonemapPipeline();
                    var cb = BuildUrpTonemapCb(frameCtx, urpEvaluatedColor.Value, width, height, out var bloomTex, out var autoExpTex);
                    if (!HdrpCameraColorCbEquals(in cb, in _hdrpCameraColorLast))
                    {
                        _device.UpdateBuffer(_hdrpCameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(in cb, 1));
                        _hdrpCameraColorLast = cb;
                    }
                    RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, ldrScratch, width, height);
                }
                else
                {
                    EnsureFullscreenPostPipelines();
                    var parameters = urpEvaluatedColor?.ShaderParameters ?? default;
                    var resolveOptions = new System.Numerics.Vector4(options.PreserveOutputAlpha ? 1f : 0f, 0f, 0f, 0f);
                    if (parameters != _cameraColorParameters || resolveOptions != _cameraColorOptions)
                    {
                        Span<System.Numerics.Vector4> resolveCb = [parameters, resolveOptions];
                        _device.UpdateBuffer<System.Numerics.Vector4>(_cameraColorBuffer, resolveCb);
                        _cameraColorParameters = parameters;
                        _cameraColorOptions = resolveOptions;
                    }
                    RunAcesTonemapPass(hdrTarget, ldrScratch, width, height);
                }

                using var target = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
                RunAdvancedFinalPostFxPass(ldrScratch, target.Texture, width, height, frameCtx);
                RenderWalkAvatarOverlayIfActive(target.Texture, width, height, frameCtx);
                sharedHandle = target.SharedHandle;
                presentSlotIndex = target.Slot;
                return options.RequireCpuReadback
                    ? _readback.ReadPresentPixels(target.Texture, width, height, options.ReuseReadbackBuffer)
                    : Array.Empty<byte>();
            }
            finally
            {
                rg.EndFrame();
            }
        }
    }
}

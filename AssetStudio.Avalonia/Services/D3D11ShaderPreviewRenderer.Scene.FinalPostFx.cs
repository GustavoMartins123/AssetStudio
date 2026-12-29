#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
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
        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxPaniniCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 32;
            public Vec4 Params0;
            public Vec4 Params1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxLensDistortionCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 32;
            public Vec4 LensP1;
            public Vec4 LensP2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxCaCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 48;
            public Vec4 CaParams;
            public Vec4 LensP1;
            public Vec4 LensP2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxMotionBlurCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 192;
            public Mat4 InvViewProj;
            public Mat4 PrevViewProj;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 Params2;
            public Vec4 Params3;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxDofCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 96;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 Params2;
            public Vec4 ZBufferParams;
            public Vec4 Params4;
            public Vec4 BokehParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxFinalLdrCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 64;
            public Vec4 GrainParams0;
            public Vec4 GrainParams1;
            public Vec4 GrainParams2;
            public Vec4 OutputParams;
        }

        private readonly record struct PostFxTextureKey(string Key, bool LinearColorSpace);

        private readonly record struct PostFxTextureEntry(
            ShaderPreviewRenderer.GpuTexture Gpu,
            int Width,
            int Height,
            int Depth,
            ShaderPreviewTextureDimension Dimension);

        private Dictionary<PostFxTextureKey, PostFxTextureEntry>? _postFxTextures;
        private readonly HashSet<(Scene3DAssetRef Texture, string Effect)> _missingPostFxTextures = new();
        private PostFxIsolationMask _postFxIsolationMask = PostFxIsolationMask.All;
        private bool _capturePreTonemapHdrEnabled;
        private bool _bloomActiveLastFrame;
        private bool _autoExposureActiveLastFrame;
        private bool _dofActiveLastFrame;
        private bool _motionBlurActiveLastFrame;

        private GpuTextureHandle _postFxWhite2D;
        private GpuTextureHandle _postFxNeutralLut2D;
        private GpuTextureHandle _postFxNeutralLut3D;
        private GpuTextureHandle _postFxNeutralCurvesTex;
        private GpuTextureHandle _postFxColorCurvesTex;
        private Scene3DColorCurvesState? _postFxCachedColorCurves;
        private Vec4[] _postFxCurvesScratch = Array.Empty<Vec4>();

        private GpuGraphicsPipelineHandle _postFxStopNaNPipeline;
        private GpuGraphicsPipelineHandle _advDofPipeline;
        private GpuBufferHandle _advDofCb;
        private bool _advDofInitialized;

        private GpuGraphicsPipelineHandle _advMotionBlurPipeline;
        private GpuBufferHandle _advMotionBlurCb;
        private bool _advMotionBlurInitialized;

        private GpuGraphicsPipelineHandle _postFxPaniniPipeline;
        private GpuBufferHandle _postFxPaniniCb;

        private GpuGraphicsPipelineHandle _postFxLensDistortionPipeline;
        private GpuBufferHandle _postFxLensDistortionCb;

        private GpuGraphicsPipelineHandle _postFxChromaticAberrationPipeline;
        private GpuBufferHandle _postFxChromaticAberrationCb;

        private GpuGraphicsPipelineHandle _advFinalPostFxPipeline;
        private GpuBufferHandle _advFinalPostFxCb;
        private bool _advFinalPostFxInitialized;

        private GpuTextureHandle _postFxHdrScratchA;
        private GpuTextureHandle _postFxHdrScratchB;
        private GpuTextureHandle _postFxLinearScratch;
        private GpuTextureHandle _postFxDofOutput;
        private GpuTextureHandle _postFxMotionBlurOutput;
        private GpuTextureHandle _preTonemapHdrTarget;
        private int _postFxScratchWidth;
        private int _postFxScratchHeight;
        private int _postFxDofWidth;
        private int _postFxDofHeight;
        private int _postFxMbWidth;
        private int _postFxMbHeight;
        private int _preTonemapHdrWidth;
        private int _preTonemapHdrHeight;
        private bool _hdrpMotionVectorsReadyLastFrame;

        private static byte[] ReadPostFxBytecode(string resourceName)
        {
            using var stream = typeof(SceneRenderer).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidDataException($"Missing post-FX shader resource '{resourceName}'.");
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }

        internal void SetPostFxIsolationMask(PostFxIsolationMask mask) => _postFxIsolationMask = mask;

        internal void SetCapturePreTonemapHdr(bool enabled) => _capturePreTonemapHdrEnabled = enabled;

        private bool _preTonemapHdrReady;
        internal GpuTextureHandle PreTonemapHdrTarget => _preTonemapHdrReady ? _preTonemapHdrTarget : default;

        internal void SetPostFxTexture(Scene3DAssetRef textureRef, ShaderPreviewTexture texture) =>
            SetPostFxTexture(textureRef, texture, linearColorSpace: !texture.Srgb);

        internal void SetPostFxTexture(Scene3DAssetRef textureRef, ShaderPreviewTexture texture, bool linearColorSpace)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(texture);
            if (!textureRef.IsValid)
                throw new ArgumentException("A post-processing texture requires an asset reference.", nameof(textureRef));
            string primaryKey = textureRef.EffectiveUniqueId;

            using (_device.EnterContextScope())
            {
                var gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, $"postfx_{primaryKey}", mutable: false, generateMips: false);
                if (!gpu.Image.IsValid)
                {
                    if (gpu.Sampler.IsValid)
                    {
                        ReleaseSampler(gpu.Sampler);
                    }
                    throw new InvalidDataException($"Could not upload post-processing texture '{primaryKey}'.");
                }
                _device.TagTextureCategory(gpu.Image, GpuMemoryCategory.Textures);
                _postFxTextures ??= new();
                var key = new PostFxTextureKey(primaryKey, linearColorSpace);
                if (_postFxTextures.TryGetValue(key, out var previous))
                {
                    ReleaseTexture(previous.Gpu.Image);
                    ReleaseSampler(previous.Gpu.Sampler);
                }
                _postFxTextures[key] = new PostFxTextureEntry(gpu, texture.Width, texture.Height, texture.VolumeDepth, texture.Dimension);
            }
        }

        internal void ClearPostFxTextures()
        {
            _missingPostFxTextures.Clear();
            if (_postFxTextures == null || _postFxTextures.Count == 0)
                return;

            using (_device.EnterContextScope())
            {
                foreach (var owned in _postFxTextures.Values)
                {
                    ReleaseTexture(owned.Gpu.Image);
                    ReleaseSampler(owned.Gpu.Sampler);
                }
                _postFxTextures.Clear();
            }
        }

        private bool TryGetPostFxTexture(
            Scene3DAssetRef textureRef, bool linearColorSpace, string effect,
            out PostFxTextureEntry entry, bool lut = false, bool volumeMask = false)
        {
            if (textureRef.IsValid && _postFxTextures != null
                && _postFxTextures.TryGetValue(new PostFxTextureKey(textureRef.EffectiveUniqueId, linearColorSpace), out entry)
                && entry.Gpu.Image.IsValid
                && (lut ? entry.Height >= 2 && (entry.Dimension == ShaderPreviewTextureDimension.Texture3D
                    ? entry.Width == entry.Height && entry.Depth == entry.Height
                    : entry.Dimension == ShaderPreviewTextureDimension.Texture2D && entry.Width == (long)entry.Height * entry.Height)
                    : entry.Dimension == (volumeMask ? ShaderPreviewTextureDimension.Texture3D : ShaderPreviewTextureDimension.Texture2D)))
            {
                return true;
            }
            if (_missingPostFxTextures.Add((textureRef, effect)))
                Logger.Warning($"Cannot apply {effect}. Texture '{textureRef.EffectiveUniqueId}' is missing or incompatible.");
            entry = default;
            return false;
        }

        private GpuTextureHandle EnsurePostFxWhite2D()
        {
            if (_postFxWhite2D.IsValid)
            {
                return _postFxWhite2D;
            }
            var white = SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]);
            _postFxWhite2D = GetOrUploadSharedTexture(white, "__postfx_white_2d", generateMips: false, retainReferenceCache: false).Image;
            return _postFxWhite2D;
        }

        private GpuTextureHandle EnsurePostFxNeutralLut2D()
        {
            if (_postFxNeutralLut2D.IsValid)
            {
                return _postFxNeutralLut2D;
            }
            var neutral = SoftUniformDefaults.CreateSolid2D([128, 128, 128, 255]);
            _postFxNeutralLut2D = GetOrUploadSharedTexture(neutral, "__postfx_neutral_lut_2d", generateMips: false, retainReferenceCache: false).Image;
            return _postFxNeutralLut2D;
        }

        private GpuTextureHandle EnsurePostFxNeutralLut3D()
        {
            if (_postFxNeutralLut3D.IsValid)
            {
                return _postFxNeutralLut3D;
            }
            Span<float> neutral = [0.5f, 0.5f, 0.5f, 1f];
            var sub = new PreviewTextureSubresource(0, 16, 16, 16);
            _postFxNeutralLut3D = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: 1),
                MemoryMarshal.AsBytes(neutral),
                [sub]);
            _device.TagTextureCategory(_postFxNeutralLut3D, GpuMemoryCategory.ComputeResources);
            return _postFxNeutralLut3D;
        }

        private GpuTextureHandle EnsurePostFxNeutralCurvesTex()
        {
            if (_postFxNeutralCurvesTex.IsValid)
            {
                return _postFxNeutralCurvesTex;
            }
            Span<Vec4> data = [new Vec4(0f, 0f, 0f, 0f), new Vec4(1f, 1f, 1f, 1f), new Vec4(0.5f, 0.5f, 0.5f, 0.5f), new Vec4(0.5f, 0.5f, 0.5f, 0.5f)];
            var sub = new PreviewTextureSubresource(0, 64, 32, 64);
            _postFxNeutralCurvesTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 2,
                    Height: 2,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1),
                MemoryMarshal.AsBytes(data),
                [sub]);
            _device.TagTextureCategory(_postFxNeutralCurvesTex, GpuMemoryCategory.ComputeResources);
            return _postFxNeutralCurvesTex;
        }

        private GpuTextureHandle EnsurePostFxColorCurvesTexture(Scene3DColorCurvesState? curves)
        {
            if (curves is not { HasAnyCurve: true })
            {
                return EnsurePostFxNeutralCurvesTex();
            }
            if (_postFxColorCurvesTex.IsValid && Equals(_postFxCachedColorCurves, curves))
            {
                return _postFxColorCurvesTex;
            }

            const int lutWidth = 256;
            int totalVecs = lutWidth * 2;
            if (_postFxCurvesScratch.Length < totalVecs)
            {
                _postFxCurvesScratch = new Vec4[totalVecs];
            }
            var span = _postFxCurvesScratch.AsSpan(0, totalVecs);
            curves.BakeLut(span, lutWidth);

            int rowPitch = lutWidth * 16;
            int slicePitch = rowPitch * 2;
            var sub = new PreviewTextureSubresource(0, slicePitch, rowPitch, slicePitch);
            var tex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: lutWidth,
                    Height: 2,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1),
                MemoryMarshal.AsBytes(span),
                [sub]);
            _device.TagTextureCategory(tex, GpuMemoryCategory.ComputeResources);
            ReleaseTexture(_postFxColorCurvesTex);
            _postFxColorCurvesTex = tex;
            _postFxCachedColorCurves = curves;
            return _postFxColorCurvesTex;
        }

        private void EnsurePostFxScratchTargets(int width, int height)
        {
            if (_postFxHdrScratchA.IsValid && _postFxScratchWidth == width && _postFxScratchHeight == height)
            {
                return;
            }
            ReleaseTexture(_postFxHdrScratchA);
            ReleaseTexture(_postFxHdrScratchB);
            ReleaseTexture(_postFxLinearScratch);
            _postFxHdrScratchA = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            _postFxHdrScratchB = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            _postFxLinearScratch = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _device.TagTextureCategory(_postFxHdrScratchA, GpuMemoryCategory.RenderTargets);
            _device.TagTextureCategory(_postFxHdrScratchB, GpuMemoryCategory.RenderTargets);
            _device.TagTextureCategory(_postFxLinearScratch, GpuMemoryCategory.RenderTargets);
            _postFxScratchWidth = width;
            _postFxScratchHeight = height;
        }

        private void EnsurePostFxDofAndMbOutputs(int width, int height)
        {
            if (!_postFxDofOutput.IsValid || _postFxDofWidth != width || _postFxDofHeight != height)
            {
                ReleaseTexture(_postFxDofOutput);
                _postFxDofOutput = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
                _device.TagTextureCategory(_postFxDofOutput, GpuMemoryCategory.RenderTargets);
                _postFxDofWidth = width;
                _postFxDofHeight = height;
            }
            if (!_postFxMotionBlurOutput.IsValid || _postFxMbWidth != width || _postFxMbHeight != height)
            {
                ReleaseTexture(_postFxMotionBlurOutput);
                _postFxMotionBlurOutput = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
                _device.TagTextureCategory(_postFxMotionBlurOutput, GpuMemoryCategory.RenderTargets);
                _postFxMbWidth = width;
                _postFxMbHeight = height;
            }
        }

        private void CapturePreTonemapHdrTargetIfRequested(GpuTextureHandle sourceHdr, int width, int height)
        {
            if (!_capturePreTonemapHdrEnabled)
            {
                return;
            }
            EnsurePreTonemapHdrTarget(width, height);
            _device.ClearBindings();
            _device.CopyColor(sourceHdr, _preTonemapHdrTarget, resolveMultisample: false);
            _preTonemapHdrReady = true;
        }

        private void EnsurePreTonemapHdrTarget(int width, int height)
        {
            if (!_preTonemapHdrTarget.IsValid || _preTonemapHdrWidth != width || _preTonemapHdrHeight != height)
            {
                ReleaseTexture(_preTonemapHdrTarget);
                _preTonemapHdrTarget = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
                _device.TagTextureCategory(_preTonemapHdrTarget, GpuMemoryCategory.RenderTargets);
                _preTonemapHdrWidth = width;
                _preTonemapHdrHeight = height;
            }
        }

        internal Half[]? CapturePreTonemapHdrCopy(int width, int height)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using (_device.EnterContextScope())
            {
                if (!_preTonemapHdrReady || !_preTonemapHdrTarget.IsValid || _preTonemapHdrWidth != width || _preTonemapHdrHeight != height)
                {
                    return null;
                }
                _device.ClearBindings();
                return _readback.ReadRawHdrPixelsCopy(_preTonemapHdrTarget, width, height);
            }
        }

        private void EnsurePostFxStopNaNResources()
        {
            EnsureFullscreenPostPipelines();
            if (!_postFxStopNaNPipeline.IsValid)
            {
                _postFxStopNaNPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxStopNaN.dxbc"));
            }
        }

        private void RenderPostFxStopNaNPass(SceneFrameContext frameCtx)
        {
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.StopNaN))
            {
                return;
            }
            EnsurePostFxStopNaNResources();
            EnsurePostFxScratchTargets(frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            _device.CopyColor(_target, _postFxHdrScratchA, resolveMultisample: false);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _postFxStopNaNPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _postFxHdrScratchA);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private void EnsureAdvancedDofResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advDofInitialized)
            {
                return;
            }
            _advDofPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxDof.dxbc"));
            _advDofCb = _device.CreateBuffer<PostFxDofCb>([default], PreviewBufferKind.Constant, mutable: true);
            _device.TagBufferCategory(_advDofCb, GpuMemoryCategory.ConstantBuffers);
            _advDofInitialized = true;
        }

        private void RenderPostFxDofPass(SceneFrameContext frameCtx)
        {
            var dof = frameCtx.AdvancedPostFx.DepthOfField;
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.DepthOfField) || !dof.IsActive)
            {
                return;
            }

            EnsureAdvancedDofResources();
            EnsurePostFxScratchTargets(frameCtx.Width, frameCtx.Height);
            EnsurePostFxDofAndMbOutputs(frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            _device.CopyColor(_target, _postFxHdrScratchA, resolveMultisample: false);

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            bool isReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            Vec4 params0;
            Vec4 params2 = default;
            Vec4 params4 = new(0f, 0f, isOrtho ? 1f : 0f, isReversedZ ? 1f : 0f);

            if (dof.Mode == AdvancedDofMode.Gaussian)
            {
                float start = MathF.Max(0f, float.IsFinite(dof.GaussianStart) ? dof.GaussianStart : 10f);
                float end = MathF.Max(start + 1e-4f, float.IsFinite(dof.GaussianEnd) ? dof.GaussianEnd : 30f);
                float maxBlurPx = MathF.Max(0f, float.IsFinite(dof.GaussianMaxRadius) ? dof.GaussianMaxRadius * 8f : 0f);
                params0 = new Vec4(1f, start, 1f / (end - start), maxBlurPx);
            }
            else if (dof.Mode == AdvancedDofMode.Bokeh)
            {
                float focus = MathF.Max(1e-4f, float.IsFinite(dof.FocusDistance) ? dof.FocusDistance : 10f);
                float fMeters = MathF.Max(1e-4f, (float.IsFinite(dof.FocalLength) ? dof.FocalLength : 50f) * 0.001f);
                float aperture = MathF.Max(1e-3f, float.IsFinite(dof.Aperture) ? dof.Aperture : 5.6f);
                float lensDenom = MathF.Max(focus - fMeters, fMeters * 0.1f);
                float cocScale = (fMeters * fMeters) / (aperture * lensDenom * 0.024f) * 6f;
                float viewportCap = MathF.Max(1f, MathF.Min(frameCtx.Width, frameCtx.Height) * 0.125f);
                float maxBlurPx = MathF.Min(12f * MathF.Max(cocScale, 0f), viewportCap);
                params0 = new Vec4(2f, focus, cocScale, maxBlurPx);
            }
            else
            {
                float nearMax = MathF.Max(0f, float.IsFinite(dof.NearMaxBlur) ? dof.NearMaxBlur : 0f);
                float farMax = MathF.Max(0f, float.IsFinite(dof.FarMaxBlur) ? dof.FarMaxBlur : 0f);
                params0 = new Vec4(3f, 0f, 0f, MathF.Max(nearMax, farMax));
                params2 = new Vec4(dof.NearFocusStart, dof.NearFocusEnd, dof.FarFocusStart, dof.FarFocusEnd);
                params4 = new Vec4(nearMax, farMax, isOrtho ? 1f : 0f, isReversedZ ? 1f : 0f);
            }

            var cb = new PostFxDofCb
            {
                Params0 = params0,
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, frameCtx.Near, frameCtx.Far),
                Params2 = params2,
                ZBufferParams = ReversedDepthParameters(frameCtx.Near, frameCtx.Far),
                Params4 = params4,
                BokehParams = new Vec4(
                    Math.Max(3, dof.BladeCount),
                    float.IsFinite(dof.BladeCurvature) ? Math.Clamp(dof.BladeCurvature, 0f, 1f) : 1f,
                    float.IsFinite(dof.BladeRotation) ? dof.BladeRotation * (MathF.PI / 180f) : 0f,
                    dof.HighQualitySampling ? 1f : 0f)
            };
            _device.UpdateBuffer(_advDofCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _postFxDofOutput,
                DepthTarget: default,
                Pipeline: _advDofPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxDofCb.Slot, _advDofCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _postFxHdrScratchA);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            _device.CopyColor(_postFxDofOutput, _target, resolveMultisample: false);
            _dofActiveLastFrame = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        private void EnsureAdvancedMotionBlurResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advMotionBlurInitialized)
            {
                return;
            }
            _advMotionBlurPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxMotionBlur.dxbc"));
            _advMotionBlurCb = _device.CreateBuffer<PostFxMotionBlurCb>([default], PreviewBufferKind.Constant, mutable: true);
            _device.TagBufferCategory(_advMotionBlurCb, GpuMemoryCategory.ConstantBuffers);
            _advMotionBlurInitialized = true;
        }

        private void RenderPostFxMotionBlurPass(SceneFrameContext frameCtx)
        {
            var mb = frameCtx.AdvancedPostFx.MotionBlur;
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.MotionBlur) || !mb.IsActive)
            {
                return;
            }

            var camMotion = _motionTracker.ActiveCamera;
            bool hasCameraHistory = _hasPrevFrameViewProj && camMotion.HasValidHistory
                && !camMotion.WasCutThisFrame && camMotion.FramesSinceReset > 0;
            bool hasPerObjectMv = hasCameraHistory && frameCtx.HdrpMotionVectorsReady && _hdrpMotionVectorsTexture.IsValid;
            _hdrpMotionVectorsReadyLastFrame = hasPerObjectMv;
            bool hasExplicit = mb.ExplicitScreenVelocity.LengthSquared() > 1e-8f;
            if (!hasCameraHistory && !hasExplicit)
                return;

            Mat4 prevVp = camMotion.PreviousNonJitteredViewProj;
            if (!hasExplicit && !hasPerObjectMv && prevVp == frameCtx.ViewProj)
            {
                return;
            }

            EnsureAdvancedMotionBlurResources();
            EnsurePostFxScratchTargets(frameCtx.Width, frameCtx.Height);
            EnsurePostFxDofAndMbOutputs(frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            _device.CopyColor(_target, _postFxHdrScratchA, resolveMultisample: false);

            int sampleCount = mb.Quality switch
            {
                <= 0 => 5,
                1 => 9,
                _ => 15
            };
            float shutterScale = float.IsFinite(mb.ShutterAngle) && mb.ShutterAngle > 0f ? mb.ShutterAngle / 180f : 1f;
            float maxVel = mb.MaximumVelocity > 0f && float.IsFinite(mb.MaximumVelocity)
                ? mb.MaximumVelocity
                : (mb.Clamp > 0f && float.IsFinite(mb.Clamp) ? mb.Clamp : 0f);
            bool isReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.UnjitteredProjection);
            float uvSign = (!isOrtho && frameCtx.UnjitteredProjection.M34 < 0f) ? -1f : 1f;

            var cb = new PostFxMotionBlurCb
            {
                InvViewProj = frameCtx.InvViewProj,
                PrevViewProj = prevVp,
                Params0 = new Vec4(
                    float.IsFinite(mb.Intensity) ? MathF.Max(0f, mb.Intensity) : 0f,
                    maxVel,
                    sampleCount,
                    float.IsFinite(mb.MinimumVelocity) ? MathF.Max(0f, mb.MinimumVelocity) : 0f),
                Params1 = new Vec4(
                    1f / frameCtx.Width,
                    1f / frameCtx.Height,
                    mb.ExplicitScreenVelocity.X,
                    mb.ExplicitScreenVelocity.Y),
                Params2 = new Vec4(
                    hasPerObjectMv ? 1f : 0f,
                    isReversedZ ? 1f : 0f,
                    shutterScale,
                    hasCameraHistory ? 1f : 0f),
                Params3 = new Vec4(
                    uvSign * frameCtx.CurrentJitterUv.X,
                    -uvSign * frameCtx.CurrentJitterUv.Y,
                    0f,
                    0f)
            };
            _device.UpdateBuffer(_advMotionBlurCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            var mvTex = hasPerObjectMv ? _hdrpMotionVectorsTexture : EnsureHdrpBlack2D();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _postFxMotionBlurOutput,
                DepthTarget: default,
                Pipeline: _advMotionBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxMotionBlurCb.Slot, _advMotionBlurCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _postFxHdrScratchA);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, mvTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            _device.CopyColor(_postFxMotionBlurOutput, _target, resolveMultisample: false);
            _motionBlurActiveLastFrame = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        private void EnsurePostFxPaniniResources()
        {
            EnsureFullscreenPostPipelines();
            if (!_postFxPaniniPipeline.IsValid)
            {
                _postFxPaniniPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxPanini.dxbc"));
                _postFxPaniniCb = _device.CreateBuffer<PostFxPaniniCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_postFxPaniniCb, GpuMemoryCategory.ConstantBuffers);
            }
        }

        private void RenderPostFxPaniniPass(
            SceneFrameContext frameCtx,
            GpuTextureHandle sourceHdr,
            GpuTextureHandle destHdr,
            Scene3DPaniniProjectionState panini)
        {
            EnsurePostFxPaniniResources();
            float d = float.IsFinite(panini.Distance) ? MathF.Max(0f, panini.Distance) : 0f;
            float crop = float.IsFinite(panini.CropToFit) ? Math.Clamp(panini.CropToFit, 0f, 1f) : 1f;
            float invTanY = MathF.Abs(frameCtx.RenderProjection.M22);
            float tanHalfFovY = invTanY > 1e-4f ? 1f / invTanY : MathF.Tan(30f * MathF.PI / 180f);
            float aspect = frameCtx.Height > 0 ? (float)frameCtx.Width / frameCtx.Height : 1f;
            float extX = tanHalfFovY * aspect;
            float extY = tanHalfFovY;
            float k = (extX * extX) / MathF.Max((d + 1f) * (d + 1f), 1e-6f);
            float dscr = k * k * d * d - (k + 1f) * (k * d * d - 1f);
            float clon = (-k * d + MathF.Sqrt(MathF.Max(dscr, 0f))) / MathF.Max(k + 1f, 1e-6f);
            float fullScale = (d + 1f) / MathF.Max(d + clon, 1e-6f);
            float cropScale = float.Lerp(1f, fullScale, crop);

            var cb = new PostFxPaniniCb
            {
                Params0 = new Vec4(d, cropScale, 0f, invTanY),
                Params1 = new Vec4(extX, extY, aspect, crop > 0f ? 1f : 0f)
            };
            _device.UpdateBuffer(_postFxPaniniCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: destHdr,
                DepthTarget: default,
                Pipeline: _postFxPaniniPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxPaniniCb.Slot, _postFxPaniniCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceHdr);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private void EnsurePostFxLensDistortionResources()
        {
            EnsureFullscreenPostPipelines();
            if (!_postFxLensDistortionPipeline.IsValid)
            {
                _postFxLensDistortionPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxLensDistortion.dxbc"));
                _postFxLensDistortionCb = _device.CreateBuffer<PostFxLensDistortionCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_postFxLensDistortionCb, GpuMemoryCategory.ConstantBuffers);
            }
        }

        private static PostFxLensDistortionCb BuildLensParameters(EvaluatedAdvancedLensDistortion ld)
        {
            float intensity100 = Math.Clamp(float.IsFinite(ld.Intensity) ? ld.Intensity : 0f, -1f, 1f) * 100f;
            float amount = 1.6f * MathF.Max(MathF.Abs(intensity100), 1f);
            float theta = (MathF.PI / 180f) * MathF.Min(160f, amount);
            float sigma = 2f * MathF.Tan(theta * 0.5f);
            float safeScale = float.IsFinite(ld.Scale) && ld.Scale > 0f ? ld.Scale : 1f;
            float invScale = 1f / safeScale;
            float lensP2X = intensity100 >= 0f ? theta : (1f / MathF.Max(theta, 1e-5f));
            float cx = float.IsFinite(ld.Center.X) ? ld.Center.X * 2f - 1f : 0f;
            float cy = float.IsFinite(ld.Center.Y) ? ld.Center.Y * 2f - 1f : 0f;
            float xMult = float.IsFinite(ld.XMultiplier) ? MathF.Max(ld.XMultiplier, 0f) : 1f;
            float yMult = float.IsFinite(ld.YMultiplier) ? MathF.Max(ld.YMultiplier, 0f) : 1f;

            return new PostFxLensDistortionCb
            {
                LensP1 = new Vec4(cx, cy, MathF.Max(xMult, 1e-4f), MathF.Max(yMult, 1e-4f)),
                LensP2 = new Vec4(lensP2X, sigma, invScale, intensity100)
            };
        }

        private void RenderPostFxLensDistortionPass(
            SceneFrameContext frameCtx,
            GpuTextureHandle sourceHdr,
            GpuTextureHandle destHdr,
            EvaluatedAdvancedLensDistortion ld)
        {
            EnsurePostFxLensDistortionResources();
            var cb = BuildLensParameters(ld);
            _device.UpdateBuffer(_postFxLensDistortionCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: destHdr,
                DepthTarget: default,
                Pipeline: _postFxLensDistortionPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxLensDistortionCb.Slot, _postFxLensDistortionCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceHdr);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private void EnsurePostFxChromaticAberrationResources()
        {
            EnsureFullscreenPostPipelines();
            if (!_postFxChromaticAberrationPipeline.IsValid)
            {
                _postFxChromaticAberrationPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxChromaticAberration.dxbc"));
                _postFxChromaticAberrationCb = _device.CreateBuffer<PostFxCaCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_postFxChromaticAberrationCb, GpuMemoryCategory.ConstantBuffers);
            }
        }

        private void RenderPostFxChromaticAberrationPass(
            SceneFrameContext frameCtx,
            GpuTextureHandle sourceHdr,
            GpuTextureHandle destHdr,
            EvaluatedAdvancedChromaticAberration ca,
            GpuTextureHandle spectralTex,
            bool useUrpChannels,
            PostFxLensDistortionCb lens)
        {
            EnsurePostFxChromaticAberrationResources();
            var cb = new PostFxCaCb
            {
                CaParams = new Vec4(
                    float.IsFinite(ca.Intensity) ? MathF.Max(0f, ca.Intensity) : 0f,
                    Math.Max(3, ca.MaxSamples),
                    ca.SpectralLut.IsValid ? 1f : 0f,
                    useUrpChannels ? 1f : 0f),
                LensP1 = lens.LensP1,
                LensP2 = lens.LensP2
            };
            _device.UpdateBuffer(_postFxChromaticAberrationCb, MemoryMarshal.CreateReadOnlySpan(in cb, 1));

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: destHdr,
                DepthTarget: default,
                Pipeline: _postFxChromaticAberrationPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxCaCb.Slot, _postFxChromaticAberrationCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceHdr);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, spectralTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private static EvaluatedAdvancedLensDistortion ResolvePostFxLens(SceneFrameContext frameCtx, Scene3DCameraColor? color)
        {
            var ld = frameCtx.AdvancedPostFx.LensDistortion;
            return !ld.IsActive && color?.LensDistortionState is { IsActive: true } state
                ? new EvaluatedAdvancedLensDistortion(state.Intensity, state.XMultiplier, state.YMultiplier, state.Center, state.Scale)
                : ld;
        }

        private GpuTextureHandle RenderPostFxPreTonemapSpatialPasses(
            SceneFrameContext frameCtx,
            GpuTextureHandle inputHdr,
            Scene3DCameraColor? evaluatedColor,
            bool lensBeforeChromatic,
            bool allowLensDistortion,
            bool allowChromaticAberration)
        {
            var mask = _postFxIsolationMask;
            var ld = ResolvePostFxLens(frameCtx, evaluatedColor);
            var ca = frameCtx.AdvancedPostFx.ChromaticAberration;
            if (!ca.IsActive && evaluatedColor?.ChromaticAberrationState is { IsActive: true } cas)
            {
                ca = new EvaluatedAdvancedChromaticAberration(cas.Intensity, cas.MaxSamples) { SpectralLut = cas.SpectralLut };
            }

            bool runLd = allowLensDistortion && mask.IsEnabled(PostFxEffectFlags.LensDistortion) && ld.IsActive;
            bool runCa = allowChromaticAberration && mask.IsEnabled(PostFxEffectFlags.ChromaticAberration) && ca.IsActive;
            GpuTextureHandle spectrum = default;
            if (runCa)
            {
                if (!ca.SpectralLut.IsValid)
                    spectrum = EnsurePostFxWhite2D();
                else if (TryGetPostFxTexture(ca.SpectralLut, true, "chromatic aberration", out var spectral))
                    spectrum = spectral.Gpu.Image;
                else
                    runCa = false;
            }
            if (!runLd && !runCa)
            {
                return inputHdr;
            }

            EnsurePostFxScratchTargets(frameCtx.Width, frameCtx.Height);
            GpuTextureHandle current = inputHdr;
            GpuTextureHandle NextTarget(GpuTextureHandle src) => src == _postFxHdrScratchA ? _postFxHdrScratchB : _postFxHdrScratchA;

            if (runCa && frameCtx.PipelineKind == RenderPipelineKind.Urp && !frameCtx.IsLightweightPipeline && !ca.SpectralLut.IsValid)
            {
                var dst = NextTarget(current);
                RenderPostFxChromaticAberrationPass(frameCtx, current, dst, ca, spectrum, true, runLd ? BuildLensParameters(ld) : default);
                return dst;
            }

            if (lensBeforeChromatic)
            {
                if (runLd)
                {
                    var dst = NextTarget(current);
                    RenderPostFxLensDistortionPass(frameCtx, current, dst, ld);
                    current = dst;
                }
                if (runCa)
                {
                    var dst = NextTarget(current);
                    RenderPostFxChromaticAberrationPass(frameCtx, current, dst, ca, spectrum, false, default);
                    current = dst;
                }
            }
            else
            {
                if (runCa)
                {
                    var dst = NextTarget(current);
                    RenderPostFxChromaticAberrationPass(frameCtx, current, dst, ca, spectrum, false, default);
                    current = dst;
                }
                if (runLd)
                {
                    var dst = NextTarget(current);
                    RenderPostFxLensDistortionPass(frameCtx, current, dst, ld);
                    current = dst;
                }
            }

            return current;
        }

        private void EnsureAdvancedFinalPostFxResources()
        {
            EnsureFullscreenPostPipelines();
            if (!_advFinalPostFxInitialized)
            {
                _advFinalPostFxPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxFinalLdr.dxbc"));
                _advFinalPostFxCb = _device.CreateBuffer<PostFxFinalLdrCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_advFinalPostFxCb, GpuMemoryCategory.ConstantBuffers);
                _advFinalPostFxInitialized = true;
            }
        }

        private void RunPostFxFinalLdrPass(
            GpuTextureHandle sourceTex,
            GpuTextureHandle presentDestination,
            int width,
            int height,
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            bool inputIsLinear,
            bool passThroughGamma,
            bool preserveOutputAlpha,
            bool keepLinear = false,
            bool transferOnly = false)
        {
            EnsureAdvancedFinalPostFxResources();
            var mask = _postFxIsolationMask;

            EvaluatedAdvancedFilmGrain fg = frameCtx.AdvancedPostFx.FilmGrain;
            if (!fg.IsActive && cameraColor?.FilmGrainState is { IsActive: true } fgs)
            {
                fg = new EvaluatedAdvancedFilmGrain((AdvancedFilmGrainType)Math.Clamp(fgs.LookupType, 0, 10), fgs.Intensity, fgs.Response)
                {
                    CustomTexture = fgs.CustomTexture,
                    Size = fgs.Size,
                    Colored = fgs.Colored
                };
            }
            bool grainActive = !transferOnly && mask.IsEnabled(PostFxEffectFlags.FilmGrain) && fg.IsActive;
            bool hasCustomGrainTex = grainActive && fg.Type == AdvancedFilmGrainType.Custom;
            var grainTex = EnsurePostFxWhite2D();
            float grainWidth = 1f, grainHeight = 1f;
            if (hasCustomGrainTex)
            {
                if (TryGetPostFxTexture(fg.CustomTexture, false, "custom film grain", out var grain))
                {
                    grainTex = grain.Gpu.Image;
                    grainWidth = grain.Width;
                    grainHeight = grain.Height;
                }
                else
                {
                    grainActive = false;
                    hasCustomGrainTex = false;
                }
            }
            float seed = float.IsFinite(frameCtx.Time) ? MathF.Floor(frameCtx.Time * 24f) * 0.137f : 0f;
            bool dithering = !keepLinear && mask.IsEnabled(PostFxEffectFlags.Dithering)
                && (frameCtx.AdvancedPostFx.Dithering || cameraColor is { Dithering: true });

            var cb = new PostFxFinalLdrCb
            {
                GrainParams0 = new Vec4(
                    grainActive ? MathF.Max(0f, fg.Intensity) : 0f,
                    float.IsFinite(fg.Response) ? Math.Clamp(fg.Response, 0f, 1f) : 0.8f,
                    MathF.Max(0.25f, fg.GrainScalePixels),
                    fg.Colored ? 1f : 0f),
                GrainParams1 = new Vec4(width, height, seed, grainActive ? 1f : 0f),
                GrainParams2 = new Vec4((int)fg.Type, hasCustomGrainTex ? 1f : 0f, dithering ? 1f : 0f, passThroughGamma ? 1f : 0f),
                OutputParams = new Vec4(preserveOutputAlpha ? 1f : 0f, keepLinear ? 2f : inputIsLinear ? 1f : 0f, grainWidth, grainHeight)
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
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxFinalLdrCb.Slot, _advFinalPostFxCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, grainTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _fallbackLinearWrapSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        internal void DisposePostFxResources()
        {
            ReleaseTexture(_postFxNeutralLut3D);
            ReleaseTexture(_postFxNeutralCurvesTex);
            ReleaseTexture(_postFxColorCurvesTex);
            ReleaseTexture(_postFxHdrScratchA);
            ReleaseTexture(_postFxHdrScratchB);
            ReleaseTexture(_postFxLinearScratch);
            ReleaseTexture(_postFxDofOutput);
            ReleaseTexture(_postFxMotionBlurOutput);
            ReleaseTexture(_preTonemapHdrTarget);
            ReleaseHdrpAutoExposureCurveResources();
            ReleaseGraphicsPipeline(_postFxStopNaNPipeline);
            ReleaseGraphicsPipeline(_postFxPaniniPipeline);
            ReleaseGraphicsPipeline(_postFxLensDistortionPipeline);
            ReleaseGraphicsPipeline(_postFxChromaticAberrationPipeline);
            ReleaseGraphicsPipeline(_postFxGradingPipeline);
            ReleaseBuffer(_postFxPaniniCb);
            ReleaseBuffer(_postFxLensDistortionCb);
            ReleaseBuffer(_postFxChromaticAberrationCb);
            ReleaseBuffer(_postFxGradingCb);

            _postFxWhite2D = default;
            _postFxNeutralLut2D = default;
            _postFxNeutralLut3D = default;
            _postFxNeutralCurvesTex = default;
            _postFxColorCurvesTex = default;
            _postFxCachedColorCurves = null;
            _postFxHdrScratchA = default;
            _postFxHdrScratchB = default;
            _postFxLinearScratch = default;
            _postFxDofOutput = default;
            _postFxMotionBlurOutput = default;
            _preTonemapHdrTarget = default;
            _preTonemapHdrReady = false;
            _postFxScratchWidth = 0;
            _postFxScratchHeight = 0;
            _postFxDofWidth = 0;
            _postFxDofHeight = 0;
            _postFxMbWidth = 0;
            _postFxMbHeight = 0;
            _preTonemapHdrWidth = 0;
            _preTonemapHdrHeight = 0;
            _postFxStopNaNPipeline = default;
            _postFxPaniniPipeline = default;
            _postFxLensDistortionPipeline = default;
            _postFxChromaticAberrationPipeline = default;
            _postFxGradingPipeline = default;
            _postFxPaniniCb = default;
            _postFxLensDistortionCb = default;
            _postFxChromaticAberrationCb = default;
            _postFxGradingCb = default;
            _postFxGradingInitialized = false;
            ClearPostFxTextures();
            _activeBloomDirtTexture = Scene3DAssetRef.Empty;
            _activeBloomDirtIntensity = 0f;
            _hdrpMotionVectorsReadyLastFrame = false;
            _bloomActiveLastFrame = false;
            _autoExposureActiveLastFrame = false;
            _dofActiveLastFrame = false;
            _motionBlurActiveLastFrame = false;
        }
    }
}

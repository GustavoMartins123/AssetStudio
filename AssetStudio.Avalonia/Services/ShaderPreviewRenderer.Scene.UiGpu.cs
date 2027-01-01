#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Scene3D;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly record struct UiPipelineKey(
            PreviewTextureFormat ColorFormat,
            bool DepthTestEnabled,
            bool DepthWriteEnabled,
            bool ReversedZ,
            bool UseStencil,
            Scene3DUiStencilCommandKind StencilCommand,
            bool WriteColor);

        private static readonly PreviewVertexAttribute[] UiVertexAttributes =
        [
            new("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 0, 12, 2, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 1, 20, 2, PreviewVertexAttributeFormat.Float, 0),
            new("COLOR", 0, 28, 4, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 2, 44, 4, PreviewVertexAttributeFormat.Float, 0)
        ];

        private static readonly int UiVertexStride = Unsafe.SizeOf<Scene3DUiGpuVertex>();
        private static readonly Lazy<byte[]> UiVsBytecode = new(() => ReadEmbeddedShaderBytecode("SceneUiVs.dxbc"));
        private static readonly Lazy<byte[]> UiPsBytecode = new(() => ReadEmbeddedShaderBytecode("SceneUiPs.dxbc"));

        private readonly record struct UiOverlayRun(
            int Start,
            int Count,
            int SortingOrder,
            int SortingLayerID,
            int SubmissionOrder);

        private Scene3DGpuUiBatchSet? _gpuUiBatches;
        private bool _ownsGpuUiBatches;
        private readonly Dictionary<(string Key, bool Srgb), GpuTextureHandle> _uiUploadedTextures = new();
        private readonly Dictionary<UiPipelineKey, GpuGraphicsPipelineHandle> _uiPipelines = new();
        private readonly List<Scene3DGpuUiBatch> _uiOverlayMergedScratch = new();
        private readonly List<Scene3DGpuUiBatch> _uiOverlayOrderedScratch = new();
        private readonly List<UiOverlayRun> _uiOverlayRunsScratch = new();

        private GpuBufferHandle _uiVertexBuffer;
        private int _uiVertexCapacityBytes;
        private GpuBufferHandle _uiIndexBuffer;
        private int _uiIndexCapacityBytes;
        private GpuBufferHandle _uiConstantBuffer;
        private GpuSamplerHandle _uiLinearClampSampler;
        private GpuTextureHandle _uiWhiteTexture;
        private GpuTextureHandle _uiOverlayStencilTex;
        private int _uiOverlayStencilWidth;
        private int _uiOverlayStencilHeight;
        private bool _uiResourcesInitialized;
        private bool _uiBuffersUploadedThisFrame;
        private int _uiUploadedVertexCount;
        private int _uiUploadedIndexCount;
        private bool _uiTexturesDirty = true;

        public void SetGpuUiBatches(Scene3DGpuUiBatchSet? batches, bool takeOwnership = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(_gpuUiBatches, batches))
            {
                if (_ownsGpuUiBatches)
                {
                    _gpuUiBatches?.Dispose();
                }
                _gpuUiBatches = batches;
                _ownsGpuUiBatches = takeOwnership && batches != null;
                ReleaseUiUploadedTextures();
                _uiTexturesDirty = true;
            }
            else
            {
                _ownsGpuUiBatches = takeOwnership && batches != null;
                ReleaseUiUploadedTextures();
                _uiTexturesDirty = true;
            }
            _uiBuffersUploadedThisFrame = false;
        }

        private bool HasActiveGpuUiBatches() =>
            _gpuUiBatches != null && _gpuUiBatches.Batches.Count > 0 && _gpuUiBatches.Vertices.Count > 0 && _gpuUiBatches.Indices.Count >= 3;

        private bool NeedsSceneDepthStencilForGpuUi()
        {
            var set = _gpuUiBatches;
            if (set == null || set.Batches.Count == 0 || set.MaxStencilDepthUsed <= 0)
            {
                return false;
            }

            for (int i = 0; i < set.Batches.Count; i++)
            {
                var b = set.Batches[i];
                if (b.Bucket is Scene3DUiCanvasBucket.WorldSpace or Scene3DUiCanvasBucket.ScreenSpaceCamera
                    && (b.StencilCommand != Scene3DUiStencilCommandKind.None || b.StencilRef > 0))
                {
                    return true;
                }
            }
            return false;
        }

        private bool HasActiveOverlayGpuUiBatches()
        {
            var set = _gpuUiBatches;
            if (set == null || set.Batches.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < set.Batches.Count; i++)
            {
                if (set.Batches[i].Bucket is Scene3DUiCanvasBucket.ScreenSpaceOverlay or Scene3DUiCanvasBucket.UiToolkitOverlay)
                {
                    return true;
                }
            }
            return false;
        }

        private void EnsureUiCommonResources()
        {
            if (_uiResourcesInitialized)
            {
                return;
            }

            _uiConstantBuffer = _device.CreateBuffer<Scene3DUiConstants>(
                [default],
                PreviewBufferKind.Constant,
                mutable: true);
            _device.TagBufferCategory(_uiConstantBuffer, GpuMemoryCategory.ConstantBuffers);
            _uiLinearClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));

            ReadOnlySpan<byte> whitePx = [255, 255, 255, 255];
            _uiWhiteTexture = _device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                whitePx,
                [new PreviewTextureSubresource(0, 4, 4, 4)]);
            _device.TagTextureCategory(_uiWhiteTexture, GpuMemoryCategory.Textures);

            _uiResourcesInitialized = true;
        }

        private void EnsureUiOverlayStencilTarget(int width, int height)
        {
            if (_uiOverlayStencilTex.IsValid && _uiOverlayStencilWidth == width && _uiOverlayStencilHeight == height)
            {
                return;
            }

            ReleaseTexture(_uiOverlayStencilTex);
            _uiOverlayStencilTex = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil,
                IncludeStencil: true)
            {
                OptimizedClearDepth = 1f,
                OptimizedClearStencil = 0
            });
            _device.TagTextureCategory(_uiOverlayStencilTex, GpuMemoryCategory.RenderTargets);
            _uiOverlayStencilWidth = width;
            _uiOverlayStencilHeight = height;
        }

        private void PrepareGpuUiFrameBuffers()
        {
            _uiBuffersUploadedThisFrame = false;
            var batchSet = _gpuUiBatches;
            if (batchSet == null || batchSet.Batches.Count == 0 || batchSet.Vertices.Count == 0 || batchSet.Indices.Count < 3)
            {
                _uiUploadedVertexCount = 0;
                _uiUploadedIndexCount = 0;
                return;
            }

            EnsureUiCommonResources();

            var vertSpan = CollectionsMarshal.AsSpan(batchSet.Vertices);
            var idxSpan = CollectionsMarshal.AsSpan(batchSet.Indices);
            int reqVertBytes = checked(vertSpan.Length * UiVertexStride);
            int reqIdxBytes = checked(idxSpan.Length * sizeof(int));

            if (!_uiVertexBuffer.IsValid || reqVertBytes > _uiVertexCapacityBytes)
            {
                ReleaseBuffer(_uiVertexBuffer);
                int newCap = Math.Max(reqVertBytes, Math.Max(_uiVertexCapacityBytes * 2, UiVertexStride * 512));
                byte[] initial = new byte[newCap];
                MemoryMarshal.AsBytes(vertSpan).CopyTo(initial);
                _uiVertexBuffer = _device.CreateBuffer(initial, PreviewBufferKind.Vertex, mutable: true);
                _device.TagBufferCategory(_uiVertexBuffer, GpuMemoryCategory.VertexBuffers);
                _uiVertexCapacityBytes = newCap;
            }
            else
            {
                _device.UpdateBuffer(_uiVertexBuffer, MemoryMarshal.AsBytes(vertSpan));
            }

            if (!_uiIndexBuffer.IsValid || reqIdxBytes > _uiIndexCapacityBytes)
            {
                ReleaseBuffer(_uiIndexBuffer);
                int newCap = Math.Max(reqIdxBytes, Math.Max(_uiIndexCapacityBytes * 2, sizeof(int) * 768));
                byte[] initial = new byte[newCap];
                MemoryMarshal.AsBytes(idxSpan).CopyTo(initial);
                _uiIndexBuffer = _device.CreateBuffer(initial, PreviewBufferKind.Index, mutable: true);
                _device.TagBufferCategory(_uiIndexBuffer, GpuMemoryCategory.IndexBuffers);
                _uiIndexCapacityBytes = newCap;
            }
            else
            {
                _device.UpdateBuffer(_uiIndexBuffer, MemoryMarshal.AsBytes(idxSpan));
            }

            if (_uiTexturesDirty)
            {
                foreach (var tex in _uiUploadedTextures.Values)
                {
                    ReleaseTexture(tex);
                }
                _uiUploadedTextures.Clear();
                _uiTexturesDirty = false;
            }

            _uiUploadedVertexCount = vertSpan.Length;
            _uiUploadedIndexCount = idxSpan.Length;
            _uiBuffersUploadedThisFrame = true;
        }

        private GpuTextureHandle ResolveUiTexture(Scene3DGpuUiBatch batch, bool srgb)
        {
            bool effectiveSrgb = srgb && !batch.TextureIsSdfAlpha8;
            if (!string.IsNullOrEmpty(batch.TextureKey))
            {
                var cacheKey = (batch.TextureKey, effectiveSrgb);
                if (_uiUploadedTextures.TryGetValue(cacheKey, out var cached) && cached.IsValid)
                {
                    return cached;
                }
                if (_gpuUiBatches != null)
                {
                    if (_gpuUiBatches.DynamicTextures.TryGetValue(batch.TextureKey, out var dynBmp) && dynBmp != null)
                    {
                        var uploaded = UploadParticleSkBitmap(dynBmp, effectiveSrgb);
                        _uiUploadedTextures[cacheKey] = uploaded;
                        return uploaded;
                    }
                    if (_gpuUiBatches.BorrowedTextures.TryGetValue(batch.TextureKey, out var borrowedBmp) && borrowedBmp != null)
                    {
                        var uploaded = UploadParticleSkBitmap(borrowedBmp, effectiveSrgb);
                        _uiUploadedTextures[cacheKey] = uploaded;
                        return uploaded;
                    }
                }
            }

            return _uiWhiteTexture;
        }

        private GpuGraphicsPipelineHandle GetOrCreateUiPipeline(UiPipelineKey key)
        {
            if (_uiPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            ShaderPreviewStencil? stencil = null;
            if (key.UseStencil)
            {
                var face = key.StencilCommand switch
                {
                    Scene3DUiStencilCommandKind.PushMaskWrite => new ShaderPreviewStencilFace(
                        ShaderPreviewDepth.Equal,
                        ShaderPreviewStencilOp.IncrSat,
                        ShaderPreviewStencilOp.Keep,
                        ShaderPreviewStencilOp.Keep),
                    Scene3DUiStencilCommandKind.PopMaskDecrement => new ShaderPreviewStencilFace(
                        ShaderPreviewDepth.Equal,
                        ShaderPreviewStencilOp.DecrSat,
                        ShaderPreviewStencilOp.Keep,
                        ShaderPreviewStencilOp.Keep),
                    Scene3DUiStencilCommandKind.ResetStencil => new ShaderPreviewStencilFace(
                        ShaderPreviewDepth.Always,
                        ShaderPreviewStencilOp.Zero,
                        ShaderPreviewStencilOp.Zero,
                        ShaderPreviewStencilOp.Zero),
                    _ => new ShaderPreviewStencilFace(
                        ShaderPreviewDepth.Equal,
                        ShaderPreviewStencilOp.Keep,
                        ShaderPreviewStencilOp.Keep,
                        ShaderPreviewStencilOp.Keep)
                };
                stencil = new ShaderPreviewStencil(0, 255, 255, face, face);
            }

            var zTest = key.DepthTestEnabled
                ? (key.ReversedZ ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual)
                : ShaderPreviewDepth.Always;

            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = zTest,
                ZWrite = key.DepthWriteEnabled,
                ZClip = key.DepthTestEnabled,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                Operation = ShaderPreviewBlendOp.Add,
                AlphaOperation = ShaderPreviewBlendOp.Add,
                ColorMask = key.WriteColor ? (byte)15 : (byte)0,
                Stencil = stencil
            };

            var pipe = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(UiVsBytecode.Value),
                Fragment: SceneRendererBuiltinShaders.CreateStage(UiPsBytecode.Value),
                State: state,
                VertexAttributes: UiVertexAttributes,
                VertexStride: UiVertexStride,
                DepthOnly: false,
                ColorTargetCount: 1,
                ColorTargetFormats: [key.ColorFormat],
                FrontCounterClockwise: true));
            _uiPipelines[key] = pipe;
            return pipe;
        }

        private void DrawGpuUiBatch(
            Scene3DGpuUiBatch batch,
            GpuTextureHandle colorTarget,
            GpuTextureHandle depthTarget,
            PreviewTextureFormat colorFormat,
            bool reversedZ,
            bool allowDepthTest,
            int vpX,
            int vpY,
            int vpW,
            int vpH)
        {
            if (!_uiBuffersUploadedThisFrame
                || batch.IndexCount < 3
                || batch.StartIndex < 0
                || batch.StartIndex + batch.IndexCount > _uiUploadedIndexCount
                || _uiUploadedVertexCount == 0
                || !_uiVertexBuffer.IsValid
                || !_uiIndexBuffer.IsValid
                || !colorTarget.IsValid)
            {
                return;
            }

            bool hasDepthStencilTarget = depthTarget.IsValid;
            bool useDepthTest = allowDepthTest && hasDepthStencilTarget && batch.DepthTestEnabled;
            bool useDepthWrite = useDepthTest && batch.DepthWriteEnabled;
            bool useStencil = hasDepthStencilTarget
                && (batch.StencilCommand != Scene3DUiStencilCommandKind.None || batch.StencilRef > 0);
            bool writeColor = batch.StencilCommand is Scene3DUiStencilCommandKind.PopMaskDecrement or Scene3DUiStencilCommandKind.ResetStencil
                ? false
                : batch.WriteColorEnabled;

            byte stencilRef = batch.StencilCommand switch
            {
                Scene3DUiStencilCommandKind.PushMaskWrite => (byte)Math.Clamp(batch.StencilRef - 1, 0, 255),
                Scene3DUiStencilCommandKind.PopMaskDecrement => (byte)Math.Clamp(batch.StencilRef + 1, 0, 255),
                Scene3DUiStencilCommandKind.ResetStencil => 0,
                _ => (byte)Math.Clamp(batch.StencilRef, 0, 255)
            };

            var constants = batch.Constants;
            if (allowDepthTest && batch.Bucket == Scene3DUiCanvasBucket.WorldSpace)
            {
                constants.WorldViewProj = _frameContext.ViewProj;
            }
            else if (allowDepthTest && batch.Bucket == Scene3DUiCanvasBucket.ScreenSpaceCamera)
            {
                constants.WorldViewProj = batch.WorldMatrix * _frameContext.ViewProj;
            }
            _device.UpdateBuffer(_uiConstantBuffer, MemoryMarshal.CreateReadOnlySpan(in constants, 1));

            var pipe = GetOrCreateUiPipeline(new UiPipelineKey(
                colorFormat,
                useDepthTest,
                useDepthWrite,
                reversedZ,
                useStencil,
                batch.StencilCommand,
                writeColor));

            var tex = ResolveUiTexture(batch, srgb: colorFormat == PreviewTextureFormat.Rgba16Float);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTarget,
                DepthTarget: depthTarget,
                Pipeline: pipe,
                ViewportX: vpX,
                ViewportY: vpY,
                ViewportWidth: vpW,
                ViewportHeight: vpH,
                StencilReference: stencilRef));
            _device.SetGeometry(_uiVertexBuffer, _uiIndexBuffer, UiVertexStride, PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, _uiConstantBuffer);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _uiConstantBuffer);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _uiLinearClampSampler);
            _device.DrawIndexed(batch.IndexCount, batch.StartIndex);
            LastFrameDrawCallCount++;
        }

        private void RenderScreenSpaceCameraUiPass(
            GpuTextureHandle hdrTarget,
            PreviewTextureFormat colorFormat,
            SceneFrameContext frameCtx,
            int vpX,
            int vpY,
            int vpW,
            int vpH)
        {
            var set = _gpuUiBatches;
            if (set == null || !_uiBuffersUploadedThisFrame)
            {
                return;
            }

            var ordered = set.GetOrderedBatches(Scene3DUiCanvasBucket.ScreenSpaceCamera);
            if (ordered.Count == 0)
            {
                return;
            }

            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            _device.ClearBindings();
            for (int i = 0; i < ordered.Count; i++)
            {
                DrawGpuUiBatch(
                    ordered[i],
                    hdrTarget,
                    _depthTexture,
                    colorFormat,
                    reversedZ,
                    allowDepthTest: true,
                    vpX,
                    vpY,
                    vpW,
                    vpH);
            }
            _device.ClearBindings();
        }

        private void RenderGpuUiOverlayPassIfActive(
            GpuTextureHandle presentTarget,
            int width,
            int height,
            SceneFrameContext frameCtx)
        {
            var set = _gpuUiBatches;
            if (set == null || !presentTarget.IsValid || width <= 0 || height <= 0 || !HasActiveOverlayGpuUiBatches())
            {
                return;
            }

            if (!_uiBuffersUploadedThisFrame)
            {
                PrepareGpuUiFrameBuffers();
            }
            if (!_uiBuffersUploadedThisFrame)
            {
                return;
            }

            _uiOverlayMergedScratch.Clear();
            _uiOverlayOrderedScratch.Clear();
            _uiOverlayRunsScratch.Clear();
            for (int i = 0; i < set.Batches.Count; i++)
            {
                var b = set.Batches[i];
                if (b.Bucket is Scene3DUiCanvasBucket.ScreenSpaceOverlay or Scene3DUiCanvasBucket.UiToolkitOverlay)
                {
                    _uiOverlayMergedScratch.Add(b);
                }
            }
            if (_uiOverlayMergedScratch.Count == 0)
            {
                return;
            }

            // Preserve submission order within each canvas and keep Push..Pop stencil brackets atomic.
            _uiOverlayMergedScratch.Sort(static (a, b) =>
            {
                int cmp = a.Bucket.CompareTo(b.Bucket);
                if (cmp != 0) return cmp;
                cmp = a.CanvasPathId.CompareTo(b.CanvasPathId);
                if (cmp != 0) return cmp;
                return a.SubmissionOrder.CompareTo(b.SubmissionOrder);
            });

            int runStart = 0;
            int stencilDepth = 0;
            for (int i = 0; i < _uiOverlayMergedScratch.Count; i++)
            {
                var b = _uiOverlayMergedScratch[i];
                if (b.StencilCommand == Scene3DUiStencilCommandKind.PushMaskWrite)
                {
                    stencilDepth++;
                }
                else if (b.StencilCommand == Scene3DUiStencilCommandKind.PopMaskDecrement)
                {
                    stencilDepth = Math.Max(0, stencilDepth - 1);
                }
                else if (b.StencilCommand == Scene3DUiStencilCommandKind.ResetStencil)
                {
                    stencilDepth = 0;
                }

                bool nextDiffCanvas = i + 1 < _uiOverlayMergedScratch.Count
                    && (_uiOverlayMergedScratch[i + 1].CanvasPathId != b.CanvasPathId
                        || _uiOverlayMergedScratch[i + 1].Bucket != b.Bucket);
                if (stencilDepth == 0 || nextDiffCanvas || i + 1 == _uiOverlayMergedScratch.Count)
                {
                    var head = _uiOverlayMergedScratch[runStart];
                    _uiOverlayRunsScratch.Add(new UiOverlayRun(
                        runStart,
                        i - runStart + 1,
                        head.SortingOrder,
                        head.SortingLayerID,
                        head.SubmissionOrder));
                    runStart = i + 1;
                    stencilDepth = 0;
                }
            }

            _uiOverlayRunsScratch.Sort(static (a, b) =>
            {
                int cmp = a.SortingOrder.CompareTo(b.SortingOrder);
                if (cmp != 0) return cmp;
                cmp = a.SortingLayerID.CompareTo(b.SortingLayerID);
                if (cmp != 0) return cmp;
                return a.SubmissionOrder.CompareTo(b.SubmissionOrder);
            });

            for (int r = 0; r < _uiOverlayRunsScratch.Count; r++)
            {
                var run = _uiOverlayRunsScratch[r];
                for (int k = 0; k < run.Count; k++)
                {
                    _uiOverlayOrderedScratch.Add(_uiOverlayMergedScratch[run.Start + k]);
                }
            }

            bool needStencil = set.MaxStencilDepthUsed > 0;
            GpuTextureHandle overlayDepthStencil = default;
            if (needStencil)
            {
                EnsureUiOverlayStencilTarget(width, height);
                _device.ClearDepth(_uiOverlayStencilTex, 1f, clearStencil: true);
                overlayDepthStencil = _uiOverlayStencilTex;
            }

            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
            _device.ClearBindings();
            for (int i = 0; i < _uiOverlayOrderedScratch.Count; i++)
            {
                DrawGpuUiBatch(
                    _uiOverlayOrderedScratch[i],
                    presentTarget,
                    overlayDepthStencil,
                    PreviewTextureFormat.Rgba8Unorm,
                    reversedZ: false,
                    allowDepthTest: false,
                    vpX,
                    vpY,
                    vpW,
                    vpH);
            }
            _device.ClearBindings();
        }

        private void CollectUiProtectedTextureIds(HashSet<int> ids)
        {
            AddTextureId(ids, _uiWhiteTexture);
            AddTextureId(ids, _uiOverlayStencilTex);
            foreach (var tex in _uiUploadedTextures.Values)
            {
                AddTextureId(ids, tex);
            }
        }

        private void ReleaseUiUploadedTextures()
        {
            if (_uiUploadedTextures.Count == 0)
            {
                return;
            }
            using (_device.EnterContextScope())
            {
                foreach (var tex in _uiUploadedTextures.Values)
                {
                    ReleaseTexture(tex);
                }
            }
            _uiUploadedTextures.Clear();
        }

        private void ResetUiGpuResources(bool releasePipelines)
        {
            foreach (var tex in _uiUploadedTextures.Values)
            {
                ReleaseTexture(tex);
            }
            _uiUploadedTextures.Clear();
            ReleaseTexture(_uiOverlayStencilTex);
            _uiOverlayStencilTex = default;
            _uiOverlayStencilWidth = 0;
            _uiOverlayStencilHeight = 0;
            _uiTexturesDirty = true;
            _uiBuffersUploadedThisFrame = false;
            _uiUploadedVertexCount = 0;
            _uiUploadedIndexCount = 0;
            _uiOverlayMergedScratch.Clear();
            _uiOverlayOrderedScratch.Clear();
            _uiOverlayRunsScratch.Clear();
            if (_ownsGpuUiBatches)
            {
                _gpuUiBatches?.Dispose();
                _ownsGpuUiBatches = false;
            }
            _gpuUiBatches = null;

            if (!releasePipelines)
            {
                return;
            }

            foreach (var pipe in _uiPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipe);
            }
            _uiPipelines.Clear();
            ReleaseBuffer(_uiVertexBuffer);
            ReleaseBuffer(_uiIndexBuffer);
            ReleaseBuffer(_uiConstantBuffer);
            ReleaseSampler(_uiLinearClampSampler);
            ReleaseTexture(_uiWhiteTexture);
            _uiVertexBuffer = default;
            _uiVertexCapacityBytes = 0;
            _uiIndexBuffer = default;
            _uiIndexCapacityBytes = 0;
            _uiConstantBuffer = default;
            _uiLinearClampSampler = default;
            _uiWhiteTexture = default;
            _uiResourcesInitialized = false;
        }
    }
}

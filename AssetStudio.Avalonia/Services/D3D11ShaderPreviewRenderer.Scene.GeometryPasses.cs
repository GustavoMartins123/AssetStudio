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
        private const byte ChunkFlagVulkanMdi = 16;
        private const byte ChunkFlagVulkanBindless = 32;

        [StructLayout(LayoutKind.Sequential)]
        private struct FallbackMdiDrawData
        {
            public const int SizeInBytes = 272;

            public FallbackObjectCb ObjectCb;
            public uint BaseMapIdx;
            public uint NormalMapIdx;
            public uint MaskMapIdx;
            public uint EmissionMapIdx;
            public uint LightmapIdx;
            public uint LightmapDirIdx;
            public uint ShadowMaskIdx;
            public uint Pad;
        }

        // Vulkan Bindless + Multi-Draw Indirect state (disposed via DisposeVulkanMdiResources)
        private byte[]? _vkFallbackMdiVsSpirV;
        private readonly Dictionary<(PbrPass Pass, bool Bindless), byte[]> _vkFallbackMdiPsSpirV = new();
        private readonly Dictionary<(bool DoubleSided, bool Transparent, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _vkFallbackMdiBindlessPipelines = new();
        private readonly Dictionary<(bool DoubleSided, bool Transparent, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _vkFallbackMdiNonBindlessPipelines = new();
        private readonly Dictionary<GpuTextureHandle, uint> _vkBindlessSlotByHandle = new();
        private readonly List<GpuTextureHandle> _vkBindlessSlots = new();
        private GpuTextureHandle[] _vkBindlessBindScratch = Array.Empty<GpuTextureHandle>();
        private int _vkBindlessPipelineCapacity;

        // Reusable per-frame Vulkan MDI SSBO & indirect command arenas (zero mid-frame flushes)
        private GpuBufferHandle _vkMdiDrawDataBuffer;
        private int _vkMdiDrawCapacity;
        private int _vkMdiDrawCursor;
        private GpuIndirectBufferHandle _vkMdiIndirectBuffer;
        private int _vkMdiCmdCapacity;
        private int _vkMdiCmdCursor;
        private long _vkMdiArenaFrameSeq = -1;

        private FallbackMdiDrawData[] _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
        private uint[] _cpuMdiCommands = Array.Empty<uint>();
        private readonly int[] _chunkMdiCmdOffsets = new int[CbRingChunkMaxDraws];
        private readonly int[] _chunkMdiCmdCounts = new int[CbRingChunkMaxDraws];
        private readonly int[] _chunkMdiDrawBases = new int[CbRingChunkMaxDraws];

        // Per-frame Vulkan MDI/Bindless telemetry (auto-reset on _renderCallSeq change without touching Scene.cs)
        private long _vkMdiTelemetrySeq = -1;
        private int _lastFrameMdiCallCount;
        private int _lastFrameMdiDrawCount;
        private int _lastFrameMdiCommandCount;
        private bool _lastFrameBindlessActive;
        private bool _lastFrameMdiCountActive;

        internal int LastFrameMdiCallCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameMdiCallCount : 0;
        internal int LastFrameMdiDrawCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameMdiDrawCount : 0;
        internal int LastFrameMdiCommandCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameMdiCommandCount : 0;
        internal bool LastFrameBindlessActive => _vkMdiTelemetrySeq == _renderCallSeq && _lastFrameBindlessActive;
        internal bool LastFrameMdiCountActive => _vkMdiTelemetrySeq == _renderCallSeq && _lastFrameMdiCountActive;

        private void RecordVulkanMdiTelemetry(int submittedDrawCount, bool bindlessActive, bool indirectCountActive, int? commandCount = null)
        {
            if (_vkMdiTelemetrySeq != _renderCallSeq)
            {
                _vkMdiTelemetrySeq = _renderCallSeq;
                _lastFrameMdiCallCount = 0;
                _lastFrameMdiDrawCount = 0;
                _lastFrameMdiCommandCount = 0;
                _lastFrameBindlessActive = false;
                _lastFrameMdiCountActive = false;
            }
            _lastFrameMdiCallCount++;
            _lastFrameMdiDrawCount += submittedDrawCount;
            _lastFrameMdiCommandCount += commandCount ?? submittedDrawCount;
            _lastFrameBindlessActive |= bindlessActive;
            _lastFrameMdiCountActive |= indirectCountActive;
        }

        private const int VulkanMdiArenaRingMultiplier = 3;

        private void BeginVulkanMdiArenaFrame()
        {
            if (_vkMdiArenaFrameSeq != _renderCallSeq)
            {
                _vkMdiArenaFrameSeq = _renderCallSeq;
                // Keep _vkMdiDrawCursor and _vkMdiCmdCursor advancing monotonically across frames
                // so in-flight Vulkan frames never collide at offset 0 (noOverwrite stays true until wrap).
            }
        }

        private void BindMeshGeometryZeroIndexOffset(
            in SceneMesh mesh,
            PreviewVertexLayoutKind layout,
            PreviewPrimitiveTopology topology,
            ref PassBindState bindState)
        {
            var primaryVb = layout == PreviewVertexLayoutKind.Monolithic240 ? mesh.MonolithicVertices : mesh.Stream0;
            if (bindState.HasVertexBinding
                && bindState.LastVertexBuffer == primaryVb
                && bindState.LastIndexBuffer == mesh.Indices
                && bindState.LastIndexByteOffset == 0
                && bindState.LastVertexLayout == layout
                && bindState.LastTopology == topology)
            {
                return;
            }

            if (layout == PreviewVertexLayoutKind.Monolithic240)
            {
                _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
            }
            else
            {
                EnsureDefaultVertexStreamBuffer();
                if (layout == PreviewVertexLayoutKind.SplitDepth20)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                else if (layout == PreviewVertexLayoutKind.SplitCompact64)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                else
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(mesh.Stream2, ShaderPreviewRenderer.ExtendedVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                _device.SetTopology(topology);
            }

            bindState.HasVertexBinding = true;
            bindState.LastVertexBuffer = primaryVb;
            bindState.LastIndexBuffer = mesh.Indices;
            bindState.LastIndexByteOffset = 0;
            bindState.LastVertexLayout = layout;
            bindState.LastTopology = topology;
        }

        private bool TryRegisterVulkanBindlessTexture(VulkanPreviewDevice vkDevice, GpuTextureHandle texture, out uint slotIndex)
        {
            if (_vkBindlessSlotByHandle.TryGetValue(texture, out slotIndex))
            {
                return true;
            }
            int maxAllowed = vkDevice.Capabilities.MaxBindlessTextures;
            if (_vkBindlessSlots.Count >= maxAllowed)
            {
                slotIndex = 0u;
                return false;
            }
            slotIndex = (uint)_vkBindlessSlots.Count;
            _vkBindlessSlots.Add(texture);
            _vkBindlessSlotByHandle.Add(texture, slotIndex);
            if (_vkBindlessPipelineCapacity > 0 && _vkBindlessSlots.Count > _vkBindlessPipelineCapacity)
            {
                InvalidateVulkanBindlessPipelines(vkDevice);
            }
            return true;
        }

        private void SeedVulkanBindlessDefaultTextures(VulkanPreviewDevice vkDevice)
        {
            EnsureFallbackPbrResources();
            if (_vkBindlessSlots.Count == 0)
            {
                _ = TryRegisterVulkanBindlessTexture(vkDevice, _fallbackWhiteTex.Image, out _);
                _ = TryRegisterVulkanBindlessTexture(vkDevice, _fallbackNormalTex.Image, out _);
                _ = TryRegisterVulkanBindlessTexture(vkDevice, _fallbackDirLightmapTex.Image, out _);
            }
        }

        private void InvalidateVulkanBindlessPipelines(VulkanPreviewDevice vkDevice)
        {
            foreach (var handle in _vkFallbackMdiBindlessPipelines.Values)
            {
                if (handle.IsValid)
                {
                    vkDevice.DestroyGraphicsPipeline(handle);
                }
            }
            _vkFallbackMdiBindlessPipelines.Clear();
            _vkBindlessPipelineCapacity = 0;
        }

        private void BindVulkanBindlessTextureTable(VulkanPreviewDevice vkDevice)
        {
            int count = _vkBindlessSlots.Count;
            if (count == 0)
            {
                return;
            }

            if (vkDevice.Capabilities.SupportsPartiallyBoundDescriptors)
            {
                vkDevice.SetTextures(
                    ShaderPreviewProgramKind.Pixel,
                    VulkanPreviewDevice.PackDescriptorSlot(1, 0),
                    CollectionsMarshal.AsSpan(_vkBindlessSlots));
                return;
            }

            int fullCap = Math.Max(count, _vkBindlessPipelineCapacity);
            if (_vkBindlessBindScratch.Length < fullCap)
            {
                _vkBindlessBindScratch = new GpuTextureHandle[fullCap];
            }
            CollectionsMarshal.AsSpan(_vkBindlessSlots).CopyTo(_vkBindlessBindScratch);
            var fallbackWhite = _fallbackWhiteTex.Image;
            for (int i = count; i < fullCap; i++)
            {
                _vkBindlessBindScratch[i] = fallbackWhite;
            }
            vkDevice.SetTextures(
                ShaderPreviewProgramKind.Pixel,
                VulkanPreviewDevice.PackDescriptorSlot(1, 0),
                _vkBindlessBindScratch.AsSpan(0, fullCap));
        }

        private GpuGraphicsPipelineHandle GetVulkanFallbackMdiPipeline(
            VulkanPreviewDevice vkDevice,
            bool doubleSided,
            bool transparent,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            bool bindless,
            PbrPass pass, bool ssr)
        {
            var cache = bindless ? _vkFallbackMdiBindlessPipelines : _vkFallbackMdiNonBindlessPipelines;
            if (bindless && _vkBindlessPipelineCapacity < _vkBindlessSlots.Count)
            {
                InvalidateVulkanBindlessPipelines(vkDevice);
            }

            var key = (doubleSided, transparent, frontCounterClockwise, vertexLayout, pass, ssr);
            if (cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (_vkFallbackMdiVsSpirV == null)
            {
                var vsProg = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrVs);
                _vkFallbackMdiVsSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    vsProg, vkDevice.ShaderTargetProfile, bindless: false);
            }
            var fragment = GetPbrFragment(pass);
            if (!_vkFallbackMdiPsSpirV.TryGetValue((pass, bindless), out var psSpirV))
            {
                psSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    DxbcParser.Parse(fragment.Bytecode), vkDevice.ShaderTargetProfile, bindless);
                _vkFallbackMdiPsSpirV.Add((pass, bindless), psSpirV);
            }
            int runtimeTexCount = 0;
            if (bindless)
            {
                if (_vkBindlessPipelineCapacity == 0)
                {
                    int minNeeded = Math.Max(64, _vkBindlessSlots.Count);
                    int rounded = (int)BitOperations.RoundUpToPowerOf2((uint)minNeeded);
                    _vkBindlessPipelineCapacity = Math.Min(vkDevice.Capabilities.MaxBindlessTextures, Math.Max(_vkBindlessSlots.Count, Math.Max(256, rounded)));
                }
                runtimeTexCount = _vkBindlessPipelineCapacity;
            }

            var state = transparent
                ? new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = false,
                    ZClip = true,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                    Operation = ShaderPreviewBlendOp.Add,
                    AlphaOperation = ShaderPreviewBlendOp.Add
                }
                : new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = true,
                    ZClip = true,
                    Blend = false
                };

            var desc = new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: fragment,
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                ColorTargetCount: PbrTargetFormats(pass, ssr).Length,
                ColorTargetFormats: PbrTargetFormats(pass, ssr),
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout);

            var pipeline = vkDevice.CreatePretranslatedDxbcGraphicsPipeline(desc, _vkFallbackMdiVsSpirV, psSpirV, runtimeTexCount);
            cache.Add(key, pipeline);
            return pipeline;
        }

        private unsafe int UploadVulkanMdiDrawDataArena(ReadOnlySpan<FallbackMdiDrawData> draws)
        {
            BeginVulkanMdiArenaFrame();
            int count = draws.Length;
            if (count <= 0)
            {
                return 0;
            }

            int desiredMinCap = checked(count * VulkanMdiArenaRingMultiplier);
            bool needNewBuffer = !_vkMdiDrawDataBuffer.IsValid || desiredMinCap > _vkMdiDrawCapacity;
            if (needNewBuffer)
            {
                int newCap = GrowCapacity(_vkMdiDrawCapacity, desiredMinCap, 1024 * VulkanMdiArenaRingMultiplier);
                ReleaseBuffer(_vkMdiDrawDataBuffer);
                _vkMdiDrawDataBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * FallbackMdiDrawData.SizeInBytes)],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: FallbackMdiDrawData.SizeInBytes);
                _vkMdiDrawCapacity = newCap;
                _vkMdiDrawCursor = 0;
            }

            bool noOverwrite = _vkMdiDrawCursor > 0 && _vkMdiDrawCursor + count <= _vkMdiDrawCapacity;
            if (!noOverwrite)
            {
                _vkMdiDrawCursor = 0;
            }

            int baseIdx = _vkMdiDrawCursor;
            nint mapped = _device.MapDynamicBuffer(_vkMdiDrawDataBuffer, noOverwrite);
            try
            {
                var dst = new Span<FallbackMdiDrawData>((FallbackMdiDrawData*)mapped + baseIdx, count);
                draws.CopyTo(dst);
            }
            finally
            {
                _device.UnmapDynamicBuffer(_vkMdiDrawDataBuffer);
            }
            _vkMdiDrawCursor = baseIdx + count;
            return baseIdx;
        }

        private int UploadVulkanMdiCommandsArena(VulkanPreviewDevice vkDevice, ReadOnlySpan<uint> commandWords)
        {
            BeginVulkanMdiArenaFrame();
            int cmdCount = commandWords.Length / 5;
            if (cmdCount <= 0)
            {
                return 0;
            }

            int desiredMinCap = checked(cmdCount * VulkanMdiArenaRingMultiplier);
            if (!_vkMdiIndirectBuffer.IsValid || desiredMinCap > _vkMdiCmdCapacity)
            {
                int newCap = GrowCapacity(_vkMdiCmdCapacity, desiredMinCap, 1024 * VulkanMdiArenaRingMultiplier);
                if (_vkMdiIndirectBuffer.IsValid)
                {
                    vkDevice.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
                }
                _vkMdiIndirectBuffer = vkDevice.CreateIndirectArgumentsBuffer(newCap);
                _vkMdiCmdCapacity = newCap;
                _vkMdiCmdCursor = 0;
            }

            bool noOverwrite = _vkMdiCmdCursor > 0 && _vkMdiCmdCursor + cmdCount <= _vkMdiCmdCapacity;
            if (!noOverwrite)
            {
                _vkMdiCmdCursor = 0;
            }

            int baseCmd = _vkMdiCmdCursor;
            vkDevice.UpdateIndirectArgumentsBufferRange(_vkMdiIndirectBuffer, baseCmd, commandWords, noOverwrite);
            _vkMdiCmdCursor = baseCmd + cmdCount;
            return baseCmd;
        }

        private bool TryBuildFallbackMdiDrawData(
            VulkanPreviewDevice vkDevice,
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool isMirrored,
            bool bindless,
            out FallbackMdiDrawData data)
        {
            data = new FallbackMdiDrawData
            {
                ObjectCb = BuildFallbackObjectCb(in draw, material, frameCtx, in drawCtx, isMirrored)
            };
            if (!bindless)
            {
                return true;
            }

            var baseTex = material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image;
            var normTex = material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image;
            var maskTex = material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image;
            var emisTex = material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image;
            var lm = drawCtx.Lightmap;
            var lmColorTex = lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image;
            var lmDirTex = lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image;
            var lmShadowTex = lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image;

            if (!TryRegisterVulkanBindlessTexture(vkDevice, baseTex, out data.BaseMapIdx)
                || !TryRegisterVulkanBindlessTexture(vkDevice, normTex, out data.NormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(vkDevice, maskTex, out data.MaskMapIdx)
                || !TryRegisterVulkanBindlessTexture(vkDevice, emisTex, out data.EmissionMapIdx)
                || !TryRegisterVulkanBindlessTexture(vkDevice, lmColorTex, out data.LightmapIdx)
                || !TryRegisterVulkanBindlessTexture(vkDevice, lmDirTex, out data.LightmapDirIdx)
                || !TryRegisterVulkanBindlessTexture(vkDevice, lmShadowTex, out data.ShadowMaskIdx))
            {
                return false;
            }
            return true;
        }

        private bool CanMergeFallbackMdiDraw(
            in Scene3DShaderDraw first,
            FallbackSceneMaterial firstMat,
            in SceneMesh firstMesh,
            PreviewVertexLayoutKind firstLayout,
            GpuSamplerHandle firstSampler,
            GpuTextureHandle firstSpecImg,
            in DrawContext firstDrawCtx,
            int firstLmIdx,
            bool firstIsMirrored,
            in Scene3DShaderDraw candidate,
            SceneFrameContext frameCtx,
            bool bindless,
            out FallbackSceneMaterial candMat,
            out DrawContext candDrawCtx)
        {
            candMat = null!;
            candDrawCtx = default;
            if (!candidate.IsFallbackPbr
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            candMat = GetFallbackMaterialByKey(candidate.MaterialKey);
            if (!ReferenceEquals(candMat.HdrpLit, firstMat.HdrpLit))
                return false;
            if (candMat.DoubleSided != firstMat.DoubleSided || candMat.Transparent != firstMat.Transparent
                || UsesHdrpLit(frameCtx, candMat) != UsesHdrpLit(frameCtx, firstMat))
            {
                return false;
            }
            var candSampler = candMat.MaterialSampler.IsValid ? candMat.MaterialSampler : _fallbackLinearWrapSampler;
            if (candSampler != firstSampler)
            {
                return false;
            }
            ref readonly var candMesh = ref GetMeshByKey(candidate.MeshKey);
            var candLayout = ResolveMeshVertexLayout(in candMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            if (!SameSharedGeometryBuffers(in firstMesh, in candMesh, firstLayout, candLayout))
            {
                return false;
            }
            if (!bindless && candidate.MaterialKey != first.MaterialKey)
            {
                return false;
            }

            ResolvePerDrawEnvironment(in candidate, frameCtx, ref candDrawCtx);
            var candSpecImg = candDrawCtx.SpecCube.Image.IsValid ? candDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            if (candSpecImg != firstSpecImg || candDrawCtx.SpecCubeHdrFallback != firstDrawCtx.SpecCubeHdrFallback
                || candDrawCtx.HdrpFirstProbe != firstDrawCtx.HdrpFirstProbe || candDrawCtx.HdrpSecondProbe != firstDrawCtx.HdrpSecondProbe)
            {
                return false;
            }
            if (!bindless && (candDrawCtx.Lightmap?.Index ?? -1) != firstLmIdx)
            {
                return false;
            }
            return true;
        }

        private void DrawFallbackPbrVulkanMdiGroup(
            VulkanPreviewDevice vkDevice,
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw firstDraw,
            FallbackSceneMaterial firstMat,
            in SceneMesh firstMesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            bool isMirrored,
            bool bindless,
            GpuIndirectBufferHandle indirectBuffer,
            int indirectCmdOffset,
            int drawCount,
            int itemCount,
            GpuComputeBufferHandle countBuffer,
            int countWordOffset,
            ref PassBindState bindState,
            ref bool vkBindlessBound)
        {
            EnsureFallbackPbrResources();

            var layout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, firstMat, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !firstMat.Transparent && pass != PbrPass.Standard;
            var pipeline = GetVulkanFallbackMdiPipeline(vkDevice, firstMat.DoubleSided, firstMat.Transparent,
                frontCounterClockwise: !isMirrored, layout, bindless, pass, ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != 0;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = 0;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometryZeroIndexOffset(in firstMesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            var matSampler = firstMat.MaterialSampler.IsValid ? firstMat.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, firstMat);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
            }
            else
            {
                if (bindState.LastFallbackSampler != matSampler)
                {
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                    bindState.LastFallbackSampler = matSampler;
                }
                if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
                {
                    BindCurrentFallbackFrameCb(ref bindState);
                }
            }

            var specImg = firstDrawCtx.SpecCube.Image.IsValid ? firstDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, firstMat, in firstDrawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }
            if (firstMat.HdrpLit is { } lit) BindHdrpLitMaterial(frameCtx, lit);

            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot, _vkMdiDrawDataBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot, _vkMdiDrawDataBuffer);

            if (bindless)
            {
                if (!vkBindlessBound)
                {
                    BindVulkanBindlessTextureTable(vkDevice);
                    vkBindlessBound = true;
                }
            }
            else
            {
                if (bindState.LastFallbackMaterialKey != firstDraw.MaterialKey)
                {
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot,
                        firstMat.BaseMap.Image.IsValid ? firstMat.BaseMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot,
                        firstMat.NormalMap.Image.IsValid ? firstMat.NormalMap.Image : _fallbackNormalTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot,
                        firstMat.MaskMap.Image.IsValid ? firstMat.MaskMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot,
                        firstMat.EmissionMap.Image.IsValid ? firstMat.EmissionMap.Image : _fallbackWhiteTex.Image);
                    bindState.LastFallbackMaterialKey = firstDraw.MaterialKey;
                }
                int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
                if (bindState.LastLightmapIndex != effectiveLmIdx)
                {
                    var lm = firstDrawCtx.Lightmap;
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                        lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                        lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                        lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                    bindState.LastLightmapIndex = effectiveLmIdx;
                }
            }

            if (countBuffer.IsValid)
            {
                vkDevice.MultiDrawIndexedIndirectCount(
                    indirectBuffer,
                    checked(indirectCmdOffset * 20),
                    countBuffer,
                    checked(countWordOffset * sizeof(uint)),
                    drawCount);
                RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: true, commandCount: drawCount);
            }
            else
            {
                vkDevice.MultiDrawIndexedIndirect(indirectBuffer, checked(indirectCmdOffset * 20), drawCount);
                RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: false, commandCount: drawCount);
            }
            LastFrameDrawCallCount++;
        }

        private void ResetVulkanMdiSceneBuffers()
        {
            if (_device is VulkanPreviewDevice vkDevice && _vkMdiIndirectBuffer.IsValid)
            {
                vkDevice.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
            }
            ReleaseBuffer(_vkMdiDrawDataBuffer);

            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();

            _vkMdiDrawDataBuffer = default;
            _vkMdiDrawCapacity = 0;
            _vkMdiDrawCursor = 0;
            _vkMdiIndirectBuffer = default;
            _vkMdiCmdCapacity = 0;
            _vkMdiCmdCursor = 0;
            _vkMdiArenaFrameSeq = -1;
            _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
            _cpuMdiCommands = Array.Empty<uint>();
        }

        private void DisposeVulkanMdiResources()
        {
            if (_device is VulkanPreviewDevice vkDevice)
            {
                foreach (var handle in _vkFallbackMdiBindlessPipelines.Values)
                {
                    if (handle.IsValid) vkDevice.DestroyGraphicsPipeline(handle);
                }
                foreach (var handle in _vkFallbackMdiNonBindlessPipelines.Values)
                {
                    if (handle.IsValid) vkDevice.DestroyGraphicsPipeline(handle);
                }
                if (_vkMdiIndirectBuffer.IsValid)
                {
                    vkDevice.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
                }
            }
            ReleaseBuffer(_vkMdiDrawDataBuffer);

            _vkFallbackMdiBindlessPipelines.Clear();
            _vkFallbackMdiNonBindlessPipelines.Clear();
            _vkFallbackMdiVsSpirV = null;
            _vkFallbackMdiPsSpirV.Clear();
            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();
            _vkBindlessBindScratch = Array.Empty<GpuTextureHandle>();
            _vkBindlessPipelineCapacity = 0;

            _vkMdiDrawDataBuffer = default;
            _vkMdiDrawCapacity = 0;
            _vkMdiDrawCursor = 0;
            _vkMdiIndirectBuffer = default;
            _vkMdiCmdCapacity = 0;
            _vkMdiCmdCursor = 0;
            _vkMdiArenaFrameSeq = -1;
            _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
            _cpuMdiCommands = Array.Empty<uint>();
        }

        private void PrepareSceneVegetationAndVfxForCamera(
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DVegetationPrototype>? vegetationPrototypes,
            IReadOnlyList<Scene3DVegetationSourceInstance>? vegetationInstances,
            ReadOnlySpan<byte> terrainHoleMask,
            int holeCellsX,
            int holeCellsZ,
            IReadOnlyList<Scene3DVfxDrawElement>? vfxElements)
        {
            PrepareSceneVegetationAndVfx(
                in frameCtx.ViewProj,
                in frameCtx.RenderProjection,
                frameCtx.Eye,
                frameCtx.MainLightDirLH,
                frameCtx.MainLightColorLinear,
                frameCtx.AmbientEquatorLinear,
                vegetationPrototypes,
                vegetationInstances,
                terrainHoleMask,
                holeCellsX,
                holeCellsZ,
                vfxElements);
        }

        internal void PrepareSceneVegetationAndVfx(
            in NumericsMatrix4x4 viewProj,
            in NumericsMatrix4x4 renderProjection,
            NumericsVector3 eye,
            NumericsVector3 mainLightDirLH,
            NumericsVector3 mainLightColorLinear,
            NumericsVector3 ambientEquatorLinear,
            IReadOnlyList<Scene3DVegetationPrototype>? vegetationPrototypes,
            IReadOnlyList<Scene3DVegetationSourceInstance>? vegetationInstances,
            ReadOnlySpan<byte> terrainHoleMask,
            int holeCellsX,
            int holeCellsZ,
            IReadOnlyList<Scene3DVfxDrawElement>? vfxElements)
        {
            if (vegetationPrototypes is { Count: > 0 } && vegetationInstances is { Count: > 0 })
            {
                Span<NumericsVector4> planes = stackalloc NumericsVector4[6];
                ExtractFrustumPlanes6(in viewProj, IsReversedZProjection(in renderProjection), planes);
                _vegetationBatcher.BuildVisibleBatches(
                    vegetationPrototypes,
                    vegetationInstances,
                    planes,
                    eye,
                    terrainHoleMask,
                    holeCellsX,
                    holeCellsZ);
            }

            if (vfxElements is { Count: > 0 })
            {
                _sceneVfxIntegrator.IntegrateAndSortForSceneCamera(
                    vfxElements,
                    eye,
                    mainLightDirLH,
                    mainLightColorLinear,
                    ambientEquatorLinear);
            }
        }

        private void DrawUnifiedList(
            GpuTextureHandle colorTarget,
            List<Scene3DShaderDraw> list,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool unifiedTransparentPass,
            CancellationToken token,
            Range? range = null)
        {
            var span = CollectionsMarshal.AsSpan(list);
            if (range.HasValue)
                span = span[range.Value];
            if (span.IsEmpty)
                return;

            if (EnsureCbRingBuffer())
            {
                DrawUnifiedListRingBuffered(colorTarget, span, frameCtx, rendered, unifiedTransparentPass, token);
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing && !unifiedTransparentPass;

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);

                if (item.IsFallbackPbr)
                {
                    var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                    if (allowInstancing)
                    {
                        bool firstMirrored = IsMirroredTransform(item.WorldUnity);
                        int batchCount = 1;
                        while (i + batchCount < span.Length
                            && batchCount < FallbackInstanceData.MaxInstances
                            && CanBatchFallbackPbrItems(in item, in span[i + batchCount], firstMirrored))
                        {
                            batchCount++;
                        }
                        if (batchCount >= 2)
                        {
                            DrawFallbackPbrInstancedBatch(colorTarget, span, i, batchCount, fbMat, in mesh, frameCtx, in drawCtx, ref bindState, default, default);
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[i + b].ItemIndex);
                            }
                            i += batchCount - 1;
                            continue;
                        }
                    }

                    DrawFallbackPbrObject(colorTarget, in item, fbMat, in mesh, frameCtx, in drawCtx, ref bindState);
                    rendered.Add(item.ItemIndex);
                    continue;
                }

                var material = GetMaterialByKey(item.MaterialKey);

                // Built-in gamma transparent shaders output sRGB; render contiguous non-GrabPass runs into
                // _builtinGammaTarget and merge them via premultiplied sRGB-to-linear alpha blending so they are never
                // double-gamma-encoded. Materials that sample camera/grab textures (_opaqueCopy is linear HDR) render
                // directly into linear colorTarget to avoid double-linearizing refracted backgrounds.
                if (unifiedTransparentPass && !material.IsLinear && !material.HasCameraTextures)
                {
                    EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    var gammaBindState = default(PassBindState);
                    gammaBindState.LastLightmapIndex = int.MinValue;
                    gammaBindState.LastFallbackMaterialKey = int.MinValue;

                    int runEnd = i;
                    while (runEnd < span.Length)
                    {
                        token.ThrowIfCancellationRequested();
                        var runItem = span[runEnd];
                        if (runItem.IsFallbackPbr)
                        {
                            break;
                        }
                        var runMat = GetMaterialByKey(runItem.MaterialKey);
                        if (runMat.IsLinear || runMat.HasCameraTextures)
                        {
                            break;
                        }

                        ref readonly var runMesh = ref GetMeshByKey(runItem.MeshKey);
                        var runDrawCtx = default(DrawContext);
                        ResolvePerDrawEnvironment(in runItem, frameCtx, ref runDrawCtx);
                        var runMatrixCache = new DrawMatrixCache
                        {
                            World = runItem.WorldUnity,
                            IsMirrored = IsMirroredTransform(runItem.WorldUnity)
                        };
                        bool runDrawn = false;
                        long runDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < runMat.Passes.Length; passIdx++)
                        {
                            var compiledPass = runMat.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    _builtinGammaTarget,
                                    runMat,
                                    compiledPass,
                                    in runMesh,
                                    ref runMatrixCache,
                                    ref gammaBindState,
                                    frameCtx,
                                    ref runDrawCtx,
                                    useOverlayTransparentBlend: true,
                                    rebindPerDrawCbSlot,
                                    drawSeq: runDrawSeq);
                                runDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                gammaBindState = default;
                                gammaBindState.LastLightmapIndex = int.MinValue;
                                gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((runItem.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (runDrawn)
                        {
                            rendered.Add(runItem.ItemIndex);
                        }
                        runEnd++;
                    }

                    ExecuteBuiltinGammaTransparentMergePass(colorTarget, frameCtx.Width, frameCtx.Height);
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    i = runEnd - 1;
                    continue;
                }

                if (bindState.IsFallbackBound)
                {
                    bindState.IsFallbackBound = false;
                    bindState.InvalidateConstantBuffers();
                }

                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                if (allowInstancing && TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                {
                    int batchCount = 1;
                    while (i + batchCount < span.Length
                        && batchCount < maxBatch
                        && CanBatchAllMaterialPasses(material, in item, in span[i + batchCount], isMirrored, frameCtx))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        bool batchDrawn = false;
                        long batchDrawSeq = ++_drawSeq;
                        int unusedSlice = 0;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var instPass = material.Passes[passIdx].InstancedPass!;
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instPass,
                                    in mesh,
                                    span,
                                    i,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: default,
                                    additionalColorTargets: null,
                                    drawSeq: batchDrawSeq,
                                    depthOnly: false,
                                    useRingSlices: false,
                                    ref unusedSlice);
                                batchDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (batchDrawn && !material.IsLinear && material.ForwardAddPass is { } batchAddPass
                            && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } batchAddLights)
                        {
                            DrawBuiltInForwardAddBatch(colorTarget, material, batchAddPass, span, i, batchCount, isMirrored, in mesh, ref bindState, frameCtx, batchAddLights, rebindPerDrawCbSlot);
                        }

                        if (batchDrawn)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[i + b].ItemIndex);
                            }
                        }
                        i += batchCount - 1;
                        continue;
                    }
                }

                bool drawn = false;
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                long itemDrawSeq = ++_drawSeq;
                for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                {
                    var compiledPass = material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: itemDrawSeq);
                        drawn = true;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                // Built-in ForwardAdd additive passes for up to 4 nearest point/spot lights.
                if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } forwardAddPass
                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                {
                    DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in item, in mesh, ref matrixCache, ref bindState, frameCtx, addLights, rebindPerDrawCbSlot);
                }

                if (drawn)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawUnifiedListRingBuffered(
            GpuTextureHandle colorTarget,
            Span<Scene3DShaderDraw> span,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool unifiedTransparentPass,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing && !unifiedTransparentPass;
            var vkDevice = _device as VulkanPreviewDevice;
            bool useVulkanMdi = !unifiedTransparentPass && vkDevice != null && UsesVulkanMdi;
            bool useVulkanBindless = useVulkanMdi && !frameCtx.InstanceByMaterial && UsesVulkanBindlessMdi;
            bool hasBuiltInAddLights = frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 };
            bool vkBindlessBound = false;
            if (useVulkanBindless)
            {
                SeedVulkanBindlessDefaultTextures(vkDevice!);
            }
            int fbSliceAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<FallbackObjectCb>());
            int frameCbHeadroomBytes = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>()) * 4;
            int chunkRingBudget = Math.Max(CbRingMaxSliceBytes, _cbRingCapacity - frameCbHeadroomBytes);
            int totalCount = span.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();

                // Check if starting a contiguous built-in gamma transparent run (renders into _builtinGammaTarget + merge).
                bool isGammaTransparentRun = false;
                if (unifiedTransparentPass && !span[cursor].IsFallbackPbr)
                {
                    var firstMat = GetMaterialByKey(span[cursor].MaterialKey);
                    isGammaTransparentRun = !firstMat.IsLinear && !firstMat.HasCameraTextures;
                }

                int chunkCount = 0;
                int chunkNeededBytes = 0;
                int chunkMdiDrawCount = 0;
                int chunkMdiCmdCount = 0;
                while (cursor < totalCount && chunkCount < CbRingChunkMaxDraws)
                {
                    ref readonly var item = ref span[cursor];
                    bool itemIsGammaTrans = false;
                    SceneMaterial? mat = null;
                    if (!item.IsFallbackPbr)
                    {
                        mat = GetMaterialByKey(item.MaterialKey);
                        itemIsGammaTrans = unifiedTransparentPass && !mat.IsLinear && !mat.HasCameraTextures;
                    }
                    if (itemIsGammaTrans != isGammaTransparentRun)
                    {
                        break;
                    }

                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    bool isVulkanMdiBatch = false;
                    bool isVulkanBindlessBatch = false;
                    int mdiCmdOffsetLocal = 0;
                    int mdiCmdCountLocal = 0;
                    int mdiDrawBaseLocal = 0;
                    int itemBytes;
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);

                    if (item.IsFallbackPbr)
                    {
                        var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                        if (useVulkanMdi && !frameCtx.InstanceByMaterial)
                        {
                            ref readonly var firstMesh = ref GetMeshByKey(item.MeshKey);
                            var firstLayout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                            var firstSampler = fbMat.MaterialSampler.IsValid ? fbMat.MaterialSampler : _fallbackLinearWrapSampler;
                            var firstSpecImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
                            int firstLmIdx = drawCtx.Lightmap?.Index ?? -1;
                            int maxMdi = (int)Math.Min(vkDevice!.Capabilities.MaxMultiDrawIndirectCount, 65536u);

                            bool tryBindless = useVulkanBindless;
                            int savedMdiDraws = chunkMdiDrawCount;
                            int savedMdiCmds = chunkMdiCmdCount;
                            if (TryBuildFallbackMdiDrawData(vkDevice, in item, fbMat, frameCtx, in drawCtx, isMirrored, tryBindless, out var firstMdiData))
                            {
                                EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                EnsureArrayCapacity(ref _cpuMdiCommands, (chunkMdiCmdCount + 1) * 5, 1280);
                                _cpuFallbackMdiDraws[chunkMdiDrawCount] = firstMdiData;
                                int cmdW0 = chunkMdiCmdCount * 5;
                                _cpuMdiCommands[cmdW0] = checked((uint)firstMesh.Count);
                                _cpuMdiCommands[cmdW0 + 1] = 1u;
                                _cpuMdiCommands[cmdW0 + 2] = checked((uint)firstMesh.StartIndex);
                                _cpuMdiCommands[cmdW0 + 3] = 0u;
                                _cpuMdiCommands[cmdW0 + 4] = checked((uint)chunkMdiDrawCount);
                                chunkMdiDrawCount++;
                                chunkMdiCmdCount++;

                                while (cursor + batchCount < totalCount && batchCount < maxMdi)
                                {
                                    ref readonly var cand = ref span[cursor + batchCount];
                                    if (!CanMergeFallbackMdiDraw(in item, fbMat, in firstMesh, firstLayout, firstSampler, firstSpecImg, in drawCtx, firstLmIdx, isMirrored,
                                        in cand, frameCtx, tryBindless, out var candMat, out var candDrawCtx))
                                    {
                                        break;
                                    }
                                    if (!TryBuildFallbackMdiDrawData(vkDevice, in cand, candMat, frameCtx, in candDrawCtx, isMirrored, tryBindless, out var candMdiData))
                                    {
                                        break;
                                    }
                                    ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                    EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                    _cpuFallbackMdiDraws[chunkMdiDrawCount] = candMdiData;
                                    // InstanceIndex includes firstInstance and addresses the per-object data.
                                    int previous = (chunkMdiCmdCount - 1) * 5;
                                    if (allowInstancing && _cpuMdiCommands[previous] == candMesh.Count &&
                                        _cpuMdiCommands[previous + 2] == candMesh.StartIndex)
                                    {
                                        _cpuMdiCommands[previous + 1]++;
                                    }
                                    else
                                    {
                                        EnsureArrayCapacity(ref _cpuMdiCommands, (chunkMdiCmdCount + 1) * 5, 1280);
                                        int cw = chunkMdiCmdCount * 5;
                                        _cpuMdiCommands[cw] = checked((uint)candMesh.Count);
                                        _cpuMdiCommands[cw + 1] = 1u;
                                        _cpuMdiCommands[cw + 2] = checked((uint)candMesh.StartIndex);
                                        _cpuMdiCommands[cw + 3] = 0u;
                                        _cpuMdiCommands[cw + 4] = checked((uint)chunkMdiDrawCount);
                                        chunkMdiCmdCount++;
                                    }
                                    chunkMdiDrawCount++;
                                    batchCount++;
                                }

                                if (batchCount >= 2)
                                {
                                    isVulkanMdiBatch = true;
                                    isVulkanBindlessBatch = tryBindless;
                                    mdiDrawBaseLocal = savedMdiDraws;
                                    mdiCmdOffsetLocal = savedMdiCmds;
                                    mdiCmdCountLocal = chunkMdiCmdCount - savedMdiCmds;
                                }
                                else
                                {
                                    chunkMdiDrawCount = savedMdiDraws;
                                    chunkMdiCmdCount = savedMdiCmds;
                                    batchCount = 1;
                                }
                            }
                        }

                        if (!isVulkanMdiBatch && allowInstancing)
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < FallbackInstanceData.MaxInstances
                                && CanBatchFallbackPbrItems(in item, in span[cursor + batchCount], isMirrored))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        itemBytes = isVulkanMdiBatch
                            ? 0
                            : isInstancedBatch
                                ? fbSliceAlignedBytes + MeasureFallbackInstancesCbRingBytes(batchCount)
                                : fbSliceAlignedBytes;
                    }
                    else
                    {
                        bool disableMdiForForwardAdd = !mat!.IsLinear && mat.ForwardAddPass != null && hasBuiltInAddLights;
                        if (useVulkanMdi && allowInstancing && !disableMdiForForwardAdd
                            && TryGetBatchableInstancedColorInfo(mat, out int maxMdiInstBatch)
                            && CanUseMdiForInstancedRealMaterial(mat))
                        {
                            ref readonly var firstMesh = ref GetMeshByKey(item.MeshKey);
                            var firstLayout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, mat.Passes[0].InstancedPass!.Gpu.CanUseSplitDepth20);
                            int scanCount = 1;
                            int subRunCount = 1;
                            int prevMeshKey = item.MeshKey;
                            int maxSubRuns = (int)Math.Min(vkDevice!.Capabilities.MaxMultiDrawIndirectCount, (uint)maxMdiInstBatch);

                            while (cursor + scanCount < totalCount && scanCount < maxMdiInstBatch)
                            {
                                ref readonly var cand = ref span[cursor + scanCount];
                                if (!CanBatchAllMaterialPasses(mat, in item, in cand, isMirrored, frameCtx, requireSameMesh: false))
                                {
                                    break;
                                }
                                ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                var candLayout = ResolveMeshVertexLayout(in candMesh, depthOrShadowPass: false, mat.Passes[0].InstancedPass!.Gpu.CanUseSplitDepth20);
                                if (!SameSharedGeometryBuffers(in firstMesh, in candMesh, firstLayout, candLayout))
                                {
                                    break;
                                }
                                if (cand.MeshKey != prevMeshKey)
                                {
                                    if (subRunCount >= maxSubRuns)
                                    {
                                        break;
                                    }
                                    subRunCount++;
                                    prevMeshKey = cand.MeshKey;
                                }
                                scanCount++;
                            }

                            if (subRunCount >= 2)
                            {
                                batchCount = scanCount;
                                isInstancedBatch = true;
                                isVulkanMdiBatch = true;
                                mdiCmdOffsetLocal = chunkMdiCmdCount;
                                mdiCmdCountLocal = subRunCount;
                                EnsureArrayCapacity(ref _cpuMdiCommands, (chunkMdiCmdCount + subRunCount) * 5, 1280);

                                int localInst = 0;
                                while (localInst < scanCount)
                                {
                                    int subMeshKey = span[cursor + localInst].MeshKey;
                                    int subStart = localInst;
                                    localInst++;
                                    while (localInst < scanCount && span[cursor + localInst].MeshKey == subMeshKey)
                                    {
                                        localInst++;
                                    }
                                    ref readonly var subMesh = ref GetMeshByKey(subMeshKey);
                                    int cw = chunkMdiCmdCount * 5;
                                    _cpuMdiCommands[cw] = checked((uint)subMesh.Count);
                                    _cpuMdiCommands[cw + 1] = checked((uint)(localInst - subStart));
                                    _cpuMdiCommands[cw + 2] = checked((uint)subMesh.StartIndex);
                                    _cpuMdiCommands[cw + 3] = 0u;
                                    _cpuMdiCommands[cw + 4] = checked((uint)subStart);
                                    chunkMdiCmdCount++;
                                }
                            }
                        }

                        if (!isVulkanMdiBatch && allowInstancing && TryGetBatchableInstancedColorInfo(mat, out int maxBatch))
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < maxBatch
                                && CanBatchAllMaterialPasses(mat, in item, in span[cursor + batchCount], isMirrored, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }

                        itemBytes = 0;
                        for (int p = 0; p < mat.Passes.Length; p++)
                        {
                            itemBytes += isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(mat.Passes[p].InstancedPass!, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(mat.Passes[p], includeFragment: true);
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > chunkRingBudget)
                    {
                        if (isVulkanMdiBatch)
                        {
                            chunkMdiCmdCount = mdiCmdOffsetLocal;
                            if (item.IsFallbackPbr) chunkMdiDrawCount = mdiDrawBaseLocal;
                        }
                        break;
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    _chunkMdiCmdOffsets[chunkCount] = mdiCmdOffsetLocal;
                    _chunkMdiCmdCounts[chunkCount] = mdiCmdCountLocal;
                    _chunkMdiDrawBases[chunkCount] = mdiDrawBaseLocal;
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    byte flags = (byte)((isInstancedBatch ? ChunkFlagInstanced : 0)
                        | (isVulkanMdiBatch ? ChunkFlagVulkanMdi : 0)
                        | (isVulkanBindlessBatch ? ChunkFlagVulkanBindless : 0));
                    if (item.IsFallbackPbr)
                    {
                        flags |= ChunkFlagFallback;
                        if (!isVulkanMdiBatch)
                        {
                            var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                            _chunkFallbackCbs[chunkCount] = BuildFallbackObjectCb(in item, fbMat, frameCtx, in _chunkDrawContexts[chunkCount], isMirrored);
                        }
                    }
                    else
                    {
                        EnsureMaterialFrameValues(mat!, frameCtx);
                        for (int p = 0; p < mat!.Passes.Length; p++)
                        {
                            var cp = isInstancedBatch ? mat.Passes[p].InstancedPass! : mat.Passes[p];
                            try
                            {
                                EnsurePassPerDrawBaseDataFresh(mat, cp, includeFragment: true,
                                    frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                flags |= ChunkFlagSkipped;
                                if (_warnedPassErrors.Add((item.MaterialKey, cp.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{cp.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                // Upload all Vulkan MDI draw data and indirect commands for this chunk BEFORE issuing any draws (zero mid-frame flushes).
                int chunkMdiCmdBase = 0;
                if (chunkMdiDrawCount > 0)
                {
                    int drawArenaBase = UploadVulkanMdiDrawDataArena(_cpuFallbackMdiDraws.AsSpan(0, chunkMdiDrawCount));
                    if (drawArenaBase != 0)
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            byte f = _chunkDrawFlags[k];
                            if ((f & (ChunkFlagFallback | ChunkFlagVulkanMdi)) == (ChunkFlagFallback | ChunkFlagVulkanMdi))
                            {
                                int cStart = _chunkMdiCmdOffsets[k];
                                int cEnd = cStart + _chunkMdiCmdCounts[k];
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    _cpuMdiCommands[c * 5 + 4] += checked((uint)drawArenaBase);
                                }
                            }
                        }
                    }
                }
                if (chunkMdiCmdCount > 0)
                {
                    chunkMdiCmdBase = UploadVulkanMdiCommandsArena(vkDevice!, _cpuMdiCommands.AsSpan(0, chunkMdiCmdCount * 5));
                }

                // Pack all per-draw and instanced CB slices for this chunk in ONE Map/Unmap.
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
                            int firstIdx = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            if ((flags & ChunkFlagFallback) != 0)
                            {
                                if ((flags & ChunkFlagVulkanMdi) != 0)
                                {
                                    continue;
                                }
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in _chunkFallbackCbs[k]));
                                if (isInstanced)
                                {
                                    AppendChunkSlice(PackFallbackInstancesToRing(mappedBase, ref writeOffset, span, firstIdx, batchCount, frameCtx));
                                }
                            }
                            else
                            {
                                ref readonly var item = ref span[firstIdx];
                                var mat = GetMaterialByKey(item.MaterialKey);
                                if (isInstanced)
                                {
                                    bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                                    for (int p = 0; p < mat.Passes.Length; p++)
                                    {
                                        PackInstancedPassToRing(mappedBase, ref writeOffset, mat.Passes[p].InstancedPass!, includeFragment: true,
                                            span, firstIdx, batchCount, isMirrored, frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref _chunkDrawContexts[k], mat.IsLinear);
                                    }
                                }
                                else
                                {
                                    int seenShared = 0;
                                    for (int p = 0; p < mat.Passes.Length; p++)
                                    {
                                        PackPassPerDrawToRing(mappedBase, ref writeOffset, mat.Passes[p], includeFragment: true,
                                            ref _chunkMatrixCaches[k], frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref seenShared);
                                    }
                                }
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

                // Issue draws for this chunk.
                if (isGammaTransparentRun)
                {
                    EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    var gammaBindState = default(PassBindState);
                    gammaBindState.LastLightmapIndex = int.MinValue;
                    gammaBindState.LastFallbackMaterialKey = int.MinValue;

                    for (int k = 0; k < chunkCount; k++)
                    {
                        token.ThrowIfCancellationRequested();
                        if ((_chunkDrawFlags[k] & ChunkFlagSkipped) != 0) continue;
                        ref readonly var runItem = ref span[_chunkItemIndices[k]];
                        var runMat = GetMaterialByKey(runItem.MaterialKey);
                        ref readonly var runMesh = ref GetMeshByKey(runItem.MeshKey);
                        int sliceCursor = _chunkFirstSlice[k];
                        bool runDrawn = false;
                        long runDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < runMat.Passes.Length; passIdx++)
                        {
                            var compiledPass = runMat.Passes[passIdx];
                            try
                            {
                                DrawRealObjectCore(
                                    _builtinGammaTarget,
                                    runMat,
                                    compiledPass,
                                    in runMesh,
                                    ref _chunkMatrixCaches[k],
                                    ref gammaBindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    useOverlayTransparentBlend: true,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: default,
                                    additionalColorTargets: null,
                                    drawSeq: runDrawSeq,
                                    depthOnly: false,
                                    useRingSlices: true,
                                    ref sliceCursor);
                                runDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                gammaBindState = default;
                                gammaBindState.LastLightmapIndex = int.MinValue;
                                gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((runItem.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }
                        if (runDrawn)
                        {
                            rendered.Add(runItem.ItemIndex);
                        }
                    }

                    ExecuteBuiltinGammaTransparentMergePass(colorTarget, frameCtx.Width, frameCtx.Height);
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    continue;
                }

                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0) continue;
                    int firstIdx = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref span[firstIdx];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    int sliceCursor = _chunkFirstSlice[k];

                    if ((flags & ChunkFlagFallback) != 0)
                    {
                        var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                        if ((flags & ChunkFlagVulkanMdi) != 0)
                        {
                            bool isBindless = (flags & ChunkFlagVulkanBindless) != 0;
                            DrawFallbackPbrVulkanMdiGroup(
                                vkDevice!,
                                colorTarget,
                                in item,
                                fbMat,
                                in mesh,
                                frameCtx,
                                in _chunkDrawContexts[k],
                                _chunkMatrixCaches[k].IsMirrored,
                                isBindless,
                                _vkMdiIndirectBuffer,
                                chunkMdiCmdBase + _chunkMdiCmdOffsets[k],
                                _chunkMdiCmdCounts[k],
                                batchCount,
                                countBuffer: default,
                                countWordOffset: 0,
                                ref bindState,
                                ref vkBindlessBound);
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                            continue;
                        }
                        var objSlice = _chunkSlices[sliceCursor];
                        if (isInstanced)
                        {
                            var instSlice = _chunkSlices[sliceCursor + 1];
                            DrawFallbackPbrInstancedBatch(colorTarget, span, firstIdx, batchCount, fbMat, in mesh, frameCtx, in _chunkDrawContexts[k], ref bindState, objSlice, instSlice);
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        else
                        {
                            DrawFallbackPbrObject(colorTarget, in item, fbMat, in mesh, frameCtx, in _chunkDrawContexts[k], ref bindState, objSlice);
                            rendered.Add(item.ItemIndex);
                        }
                        continue;
                    }

                    var material = GetMaterialByKey(item.MaterialKey);
                    if (bindState.IsFallbackBound)
                    {
                        bindState.IsFallbackBound = false;
                        bindState.InvalidateConstantBuffers();
                    }

                    bool drawn = false;
                    long itemDrawSeq = ++_drawSeq;
                    if (isInstanced)
                    {
                        bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                        bool isRealMdi = (flags & ChunkFlagVulkanMdi) != 0;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var instPass = material.Passes[passIdx].InstancedPass!;
                            try
                            {
                                if (isRealMdi)
                                {
                                    DrawInstancedRealMdiBatchCore(
                                        vkDevice!,
                                        colorTarget,
                                        material,
                                        instPass,
                                        in mesh,
                                        span,
                                        firstIdx,
                                        batchCount,
                                        isMirrored,
                                        ref bindState,
                                        frameCtx,
                                        ref _chunkDrawContexts[k],
                                        rebindPerDrawCbSlot,
                                        secondaryColorTarget: default,
                                        additionalColorTargets: null,
                                        drawSeq: itemDrawSeq,
                                        depthOnly: false,
                                        useRingSlices: true,
                                        ref sliceCursor,
                                        _vkMdiIndirectBuffer,
                                        chunkMdiCmdBase + _chunkMdiCmdOffsets[k],
                                        _chunkMdiCmdCounts[k]);
                                }
                                else
                                {
                                    DrawInstancedRealBatchCore(
                                        colorTarget,
                                        material,
                                        instPass,
                                        in mesh,
                                        span,
                                        firstIdx,
                                        batchCount,
                                        isMirrored,
                                        ref bindState,
                                        frameCtx,
                                        ref _chunkDrawContexts[k],
                                        rebindPerDrawCbSlot,
                                        secondaryColorTarget: default,
                                        additionalColorTargets: null,
                                        drawSeq: itemDrawSeq,
                                        depthOnly: false,
                                        useRingSlices: true,
                                        ref sliceCursor);
                                }
                                drawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } batchAddPass
                            && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } batchAddLights)
                        {
                            DrawBuiltInForwardAddBatch(colorTarget, material, batchAddPass, span, firstIdx, batchCount, isMirrored, in mesh, ref bindState, frameCtx, batchAddLights, rebindPerDrawCbSlot);
                        }

                        if (drawn)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        continue;
                    }

                    for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                    {
                        var compiledPass = material.Passes[passIdx];
                        try
                        {
                            DrawRealObjectCore(
                                colorTarget,
                                material,
                                compiledPass,
                                in mesh,
                                ref _chunkMatrixCaches[k],
                                ref bindState,
                                frameCtx,
                                ref _chunkDrawContexts[k],
                                useOverlayTransparentBlend: false,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: default,
                                additionalColorTargets: null,
                                drawSeq: itemDrawSeq,
                                depthOnly: false,
                                useRingSlices: true,
                                ref sliceCursor);
                            drawn = true;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } forwardAddPass
                        && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                    {
                        DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in item, in mesh, ref _chunkMatrixCaches[k], ref bindState, frameCtx, addLights, rebindPerDrawCbSlot);
                    }

                    if (drawn)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
            }
        }

        private void DrawDepthPrePassForBuiltIn(
            List<Scene3DShaderDraw> builtInOpaques,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool skipUrpDepthNormals = false)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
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
                if (!pass.State.ZWrite) continue;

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
                        if (!bindState.HasPipeline || bindState.LastPipeline != instDepthPipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _depthTexture,
                                Pipeline: instDepthPipe,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: frameCtx.Width,
                                ViewportHeight: frameCtx.Height));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = instDepthPipe;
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

                if (!bindState.HasPipeline || bindState.LastPipeline != depthPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: _depthTexture,
                        Pipeline: depthPipe,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: frameCtx.Width,
                        ViewportHeight: frameCtx.Height));
                    bindState.HasPipeline = true;
                    bindState.LastPipeline = depthPipe;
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
                    if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != 0)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: colorTarget,
                            DepthTarget: _depthTexture,
                            Pipeline: addPipe,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: frameCtx.Width,
                            ViewportHeight: frameCtx.Height));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = addPipe;
                        bindState.LastStencilRef = 0;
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

                        float intensity = Math.Clamp(light.Intensity, 0f, 16f);
                        drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                        drawCtx.ForwardAddLightColor = new NumericsVector4(light.EffectiveColorRgb * intensity, 1f);
                        drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                        long addSeq = ++_drawSeq;

                        if (instAddPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateInstancedStagePerDrawBuffers(instAddPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, trackBindState: true, addSeq);
                        }
                        if (instAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                        {
                            UpdateInstancedStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry, items, startIndex, batchCount, isMirrored,
                                frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, trackBindState: true, addSeq);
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
            if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != 0)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: addPipe,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                bindState.HasPipeline = true;
                bindState.LastPipeline = addPipe;
                bindState.LastStencilRef = 0;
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
                float intensity = Math.Clamp(light.Intensity, 0f, 16f);
                drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                drawCtx.ForwardAddLightColor = new NumericsVector4(light.EffectiveColorRgb * intensity, 1f);
                drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                long addDrawSeq = ++_drawSeq;

                if (forwardAddPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                {
                    UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                {
                    UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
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

        private Scene3DShaderFrame RenderLegacyOverlay(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            using (_device.EnterContextScope())
            {
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                UpdateReadbackStorage(width, height, options);
                EnsureTargets(width, height, unifiedMode: false);
                long frameId = ++_frameId;

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);
                bool useHdrTarget = _linearTargets && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;

                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _hdrpDecals.Clear();
                _hdrpDistortionScratch.Clear();
                _hdrpDecalSettings = null;
                _hasHdrpForwardDepthEqual = false;
                _hasHdrpDeferredDepthEqual = false;
                _hasHdrpDeferredRequiresPrepass = false;
                _hdrpSinglePassGBufferActive = false;
                LastFrameSkippedHdrpDepthPrepass = false;
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltinOpaque = false;
                bool anyHdrpMaterial = false;
                var depthViews = CameraDepthViews.None;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var mat) && TryGetMeshSlot(d.MeshKey, out _))
                    {
                        if (d.HeightFog != null)
                        {
                            if (!options.EnableFog)
                            {
                                continue;
                            }
                            if (d.HeightFog.CameraRelativeBasis is { } fogBasis)
                            {
                                d = PlaceHeightFog(in d, fogBasis, eye, far);
                            }
                        }
                        _visibleScratch.Add(d);
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                        depthViews |= mat.DepthViews;
                        if (!mat.Transparent && mat.RequiresHdrpDepthPrepass)
                        {
                            if (mat.CanUseSinglePassHdrpGBuffer)
                                _hasHdrpDeferredDepthEqual = true;
                            else if (mat.IsDeferredGBuffer)
                                _hasHdrpDeferredRequiresPrepass = true;
                            else
                                _hasHdrpForwardDepthEqual = true;
                        }
                        _hdrpDecalSettings ??= mat.HdrpDBufferSettings;
                if (mat.IsHdrpDistortionOnly)
                {
                    _hdrpDistortionScratch.Add(d);
                }
                else
                {
                    if (mat.HdrpDistortionPass != null) _hdrpDistortionScratch.Add(d);
                    if (mat.IsHdrpMeshDecal)
                        _hdrpDecals.Add(d);
                    else if (mat.Transparent)
                    {
                        _transparentScratch.Add(d);
                        if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                    }
                    else if (mat.IsDeferredGBuffer)
                    {
                        var deferredTargetList = mat.Scene.PipelineKind == RenderPipelineKind.Hdrp
                            ? _hdrpDeferredScratch
                            : mat.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                                ? _builtinDeferredScratch
                                : _opaqueDeferredScratch;
                        deferredTargetList.Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                    }
                    else
                    {
                        _opaqueScratch.Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                        if (!mat.IsLinear) anyBuiltinOpaque = true;
                    }
                }
                    }
                }

                SortOpaqueDrawsRadix(_opaqueScratch);
                SortOpaqueDrawsRadix(_opaqueDeferredScratch);
                SortOpaqueDrawsRadix(_builtinDeferredScratch);
                SortOpaqueDrawsRadix(_hdrpDeferredScratch);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                frameCtx.FrameId = frameId;
                frameCtx.Width = width;
                frameCtx.Height = height;
                frameCtx.Near = near;
                frameCtx.Far = far;
                frameCtx.Time = time;
                frameCtx.DeltaTime = deltaTime;
                frameCtx.View = view;
                frameCtx.RenderProjection = renderProjection;
                frameCtx.ViewProj = view * renderProjection;
                frameCtx.InvViewProj = NumericsMatrix4x4.Invert(frameCtx.ViewProj, out var invVp) ? invVp : NumericsMatrix4x4.Identity;
                frameCtx.Eye = eye;
                frameCtx.SceneLighting = sceneLighting;
                frameCtx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
                frameCtx.Options = options;
                frameCtx.ShadowActive = false;
                frameCtx.ScreenSpaceShadowReady = false;
                frameCtx.MainLightShadowStrength = 0f;
                frameCtx.MainLightSoftShadows = false;
                frameCtx.MainLightShadowBias = 0.05f;
                frameCtx.MainLightShadowNormalBias = 0.4f;
                frameCtx.WorldToShadow0 = NumericsMatrix4x4.Identity;
                frameCtx.PackedShadows = default;
                frameCtx.HasDynamicAdditionalLights = false;
                frameCtx.ReflectionAtlas = null;
                frameCtx.PackedAdditionalLinear = SceneFrameContext.EmptyUrpLights;
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                frameCtx.ActiveFogMode = 0;
                frameCtx.FogColorLinear = NumericsVector4.Zero;
                frameCtx.FogParamsLinear = NumericsVector4.Zero;
                frameCtx.DefaultSpecCube = default;
                frameCtx.DefaultSpecCubeHdrLinear = NumericsVector4.Zero;
                frameCtx.AdvancedPostFx = EvaluatedAdvancedPostFxState.Disabled;
                frameCtx.HasAdvancedPostFx = false;
                frameCtx.PlanarReflectionReady = false;
                frameCtx.ActivePlanarProbe = null;
                frameCtx.PlanarReflViewProj = NumericsMatrix4x4.Identity;
                frameCtx.ApvActive = false;
                frameCtx.ApvBaseSh = default;
                frameCtx.MainLightDirLH = sceneLighting != null
                    ? NormalizeDirectionOrDefault(
                        new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                        NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f)))
                    : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
                frameCtx.MainLightColorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.KeyLightColor * (sceneLighting.UsingSceneLights ? 1f : 0.55f), maxChannel: 4f)
                    : new NumericsVector3(1.1f, 1.06f, 0.98f);
                frameCtx.MainLightColorGamma = ToSrgbVector(SanitizeColor(frameCtx.MainLightColorLinear, maxChannel: 1f));
                frameCtx.AmbientEquatorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.AmbientColor, maxChannel: 2f)
                    : new NumericsVector3(0.28f, 0.30f, 0.34f);
                frameCtx.AmbientSkyLinear = frameCtx.AmbientEquatorLinear;
                frameCtx.AmbientGroundLinear = frameCtx.AmbientEquatorLinear;

                bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
                frameCtx.IsHdrpScene = isHdrp;
                frameCtx.HasHdrpMaterials = isHdrp;
                frameCtx.HasHdrpLitDraws = false;
                if (isHdrp)
                {
                    PrepareHdrpDirectionalLights(frameCtx);
                    ResolveHdrpFrameEnvironment(frameCtx, token);
                }
                else
                {
                    frameCtx.HdrpDirectionalLightCount = 0;
                    frameCtx.HasHdrpVolumeState = false;
                    frameCtx.HdrpExposureMultiplier = 1f;
                    frameCtx.HdrpInverseExposureMultiplier = 1f;
                    frameCtx.HasHdrpSky = false;
                    frameCtx.HasHdrpLightingIbl = false;
                    frameCtx.HdrpDeferredIblCube = default;
                    frameCtx.HdrpDeferredIblIntensity = 0f;
                }

                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);

                bool drawSkyBackdrop = (anyTransparentSamplesCamera || anyOpaqueSamplesCamera)
                    && sceneLighting?.Environment?.ActiveRenderPipeline != PlayerRenderPipelineSettings.HighDefinition;
                if (drawSkyBackdrop)
                {
                    DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, _linearTargets);
                }
                else
                {
                    _device.ClearColor(_target, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
                }
                if (anyOpaqueSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }

                var rendered = AcquireRenderedSet();
                RenderHdrpPrepass(_opaqueScratch, frameCtx, rendered, token);
                byte[] opaqueColors;
                float[] opaqueDepth;

                if (useHdrTarget && anyBuiltinOpaque)
                {
                    for (int i = 0; i < _opaqueScratch.Count; i++)
                    {
                        var d = _opaqueScratch[i];
                        if (GetMaterialByKey(d.MaterialKey).IsLinear) _opaqueLinearScratch.Add(d);
                        else _opaqueGammaScratch.Add(d);
                    }

                    DrawLegacyList(_opaqueLinearScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    int pixelCount = checked(width * height);
                    var srpHdr = ReadRawHdrPixelsCopy(_target, width, height);
                    var srpDepth = ReadDepthPixels(_depthTexture, width, height);
                    opaqueColors = ResolveHdrToRgba8(srpHdr, pixelCount, transparent: false);

                    _device.ClearColor(_target, NumericsVector4.Zero);
                    DrawLegacyList(_opaqueGammaScratch, transparentPass: false);
                    _device.ClearBindings();

                    var builtinHdr = ReadRawHdrPixelsView(_target, width, height);
                    opaqueDepth = ReadDepthPixels(_depthTexture, width, height);

                    for (int i = 0; i < pixelCount; i++)
                    {
                        if (opaqueDepth[i] < srpDepth[i] - 1e-6f)
                        {
                            int o = i * 4;
                            float r = Math.Clamp((float)builtinHdr[o], 0f, 1f);
                            float g = Math.Clamp((float)builtinHdr[o + 1], 0f, 1f);
                            float b = Math.Clamp((float)builtinHdr[o + 2], 0f, 1f);
                            float a = Math.Clamp((float)builtinHdr[o + 3], 0f, 1f);
                            opaqueColors[o] = ToByte(r);
                            opaqueColors[o + 1] = ToByte(g);
                            opaqueColors[o + 2] = ToByte(b);
                            opaqueColors[o + 3] = ToByte(a);

                            if (anyTransparentSamplesCamera)
                            {
                                srpHdr[o] = (Half)SrgbToLinearChannel(r);
                                srpHdr[o + 1] = (Half)SrgbToLinearChannel(g);
                                srpHdr[o + 2] = (Half)SrgbToLinearChannel(b);
                                srpHdr[o + 3] = (Half)1f;
                            }
                        }
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.UpdateTexture2D(_opaqueCopy.Image, MemoryMarshal.AsBytes(srpHdr.AsSpan()), checked(width * 8));
                        CopyCameraDepth(depthViews);
                    }

                    if (_transparentScratch.Count == 0)
                    {
                        return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered);
                    }
                }
                else
                {
                    DrawLegacyList(_opaqueScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    if (_transparentScratch.Count == 0)
                    {
                        var colors = useHdrTarget
                            ? ReadHdrColorPixels(_target, width, height, transparent: false)
                            : _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        var depth = ReadDepthPixels(_depthTexture, width, height);
                        return new Scene3DShaderFrame(width, height, colors, depth, rendered);
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                        CopyCameraDepth(depthViews);
                    }

                    opaqueColors = useHdrTarget
                        ? ReadHdrColorPixels(_target, width, height, transparent: false)
                        : _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                    opaqueDepth = ReadDepthPixels(_depthTexture, width, height);
                }

                _device.ClearBindings();
                _device.ClearColor(_target, NumericsVector4.Zero);
                DrawLegacyList(_transparentScratch, transparentPass: true);

                byte[]? transparentColors = null;
                float[]? transparentDepth = null;
                if (_drawnTransparentsScratch.Count > 0)
                {
                    bool anyLinearTransparent = false;
                    bool anyUnblendedSkipsDepth = false;
                    bool anyTransparentSkipsDepth = false;

                    for (int i = 0; i < _drawnTransparentsScratch.Count; i++)
                    {
                        var entry = _drawnTransparentsScratch[i];
                        var state = entry.Pass.Operation.Pass.State;
                        bool skipsDepth = state.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off;
                        anyLinearTransparent |= entry.Material.IsLinear;
                        anyTransparentSkipsDepth |= skipsDepth;

                        if (!HasColorBlending(state))
                        {
                            _drawnUnblendedTransparentsScratch.Add(entry);
                            anyUnblendedSkipsDepth |= skipsDepth;
                        }
                        else
                        {
                            _drawnBlendedTransparentsScratch.Add(entry);
                        }
                    }

                    _device.ClearBindings();
                    _device.ClearDepth(_transparentDepthTexture, 0f);

                    float[]? unblendedDepth = null;
                    if (_drawnUnblendedTransparentsScratch.Count > 0)
                    {
                        DrawTransparentDepthOnly(_drawnUnblendedTransparentsScratch);
                        _device.ClearBindings();
                        unblendedDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyUnblendedSkipsDepth) CullOccludedTransparentDepth(unblendedDepth, opaqueDepth);

                        if (_drawnBlendedTransparentsScratch.Count > 0)
                        {
                            DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                            _device.ClearBindings();
                            transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                            if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                        }
                        else
                        {
                            transparentDepth = unblendedDepth;
                        }
                    }
                    else
                    {
                        DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                        _device.ClearBindings();
                        transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                    }

                    if (useHdrTarget)
                    {
                        if (anyLinearTransparent)
                        {
                            transparentColors = ReadHdrColorPixels(_target, width, height, transparent: true, unblendedDepth: unblendedDepth);
                        }
                        else
                        {
                            var gammaHdr = ReadRawHdrPixelsView(_target, width, height);
                            int pixelCount = checked(width * height);
                            transparentColors = new byte[checked(pixelCount * 4)];
                            for (int i = 0; i < pixelCount; i++)
                            {
                                int o = i * 4;
                                transparentColors[o] = ToByte((float)gammaHdr[o]);
                                transparentColors[o + 1] = ToByte((float)gammaHdr[o + 1]);
                                transparentColors[o + 2] = ToByte((float)gammaHdr[o + 2]);
                                transparentColors[o + 3] = ToByte((float)gammaHdr[o + 3]);
                            }
                            if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                        }
                    }
                    else
                    {
                        transparentColors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                    }
                }

                return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered, transparentColors, transparentDepth);

                void DrawLegacyList(List<Scene3DShaderDraw> list, bool transparentPass)
                {
                    var bindState = default(PassBindState);
                    bindState.LastLightmapIndex = int.MinValue;
                    bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

                    for (int i = 0; i < list.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = list[i];
                        var material = GetMaterialByKey(item.MaterialKey);
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        bool drawn = false;
                        var matrixCache = new DrawMatrixCache
                        {
                            World = item.WorldUnity,
                            IsMirrored = IsMirroredTransform(item.WorldUnity)
                        };
                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        drawCtx.LightmapST = new NumericsVector4(1f, 1f, 0f, 0f);

                        long legacyDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var compiledPass = material.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    _target,
                                    material,
                                    compiledPass,
                                    in mesh,
                                    ref matrixCache,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    useOverlayTransparentBlend: transparentPass,
                                    rebindPerDrawCbSlot,
                                    drawSeq: legacyDrawSeq);
                                drawn = true;
                                if (transparentPass)
                                {
                                    _drawnTransparentsScratch.Add((item, material, compiledPass));
                                }
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn)
                        {
                            rendered.Add(item.ItemIndex);
                        }
                    }
                }

                void DrawTransparentDepthOnly(List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> drawnOperations)
                {
                    var bindState = default(PassBindState);
                    bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

                    for (int i = 0; i < drawnOperations.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var (item, material, compiledPass) = drawnOperations[i];
                        var pass = compiledPass.Operation.Pass;
                        bool isMirrored = IsMirroredTransform(item.WorldUnity);
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var depthLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, compiledPass.Gpu.CanUseSplitDepth20);
                        var depthPipeline = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored, depthLayout);

                        if (!bindState.HasPipeline || bindState.LastPipeline != depthPipeline)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _transparentDepthTexture,
                                Pipeline: depthPipeline,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: width,
                                ViewportHeight: height));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = depthPipeline;
                        }

                        var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, depthLayout, topology, ref bindState);

                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                compiledPass.Gpu.UnusedVertexParameter, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            if (compiledPass.Hull != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Domain != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Geometry != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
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
                            long transDepthDrawSeq = ++_drawSeq;
                            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                            {
                                UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                            {
                                UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                            {
                                UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                        }

                        _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    }
                }
            }
        }

        private void DrawRealObject(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool useOverlayTransparentBlend,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget = default,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets = null,
            long drawSeq = 0, bool depthOnly = false)
        {
            int unusedCursor = 0;
            DrawRealObjectCore(
                colorTarget, material, compiledPass, in mesh, ref matrixCache, ref bindState, frameCtx, ref drawCtx,
                useOverlayTransparentBlend, rebindPerDrawCbSlot, secondaryColorTarget, additionalColorTargets,
                drawSeq, depthOnly, useRingSlices: false, ref unusedCursor);
        }

        private void DrawRealObjectCore(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool useOverlayTransparentBlend,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool useRingSlices,
            ref int ringSliceCursor)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: depthOnly, compiledPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(compiledPass, frontCounterClockwise, layout);
            }
            else if (!useOverlayTransparentBlend
                && _hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = useOverlayTransparentBlend
                    ? GetTransparentPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout)
                    : GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, layout, topology, ref bindState);

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);

                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                if (bindFragment)
                    BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                if (compiledPass.Geometry != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                }
                if (compiledPass.Hull != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                }
                if (compiledPass.Domain != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, useRingSlices);
                }
                bindState.LastMaterialPass = compiledPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = drawCtx.SpecCube1.Image;
            }
            else if (compiledPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx
                    || bindState.LastSpecCubeImage != drawCtx.SpecCube.Image
                    || bindState.LastSpecCube1Image != drawCtx.SpecCube1.Image))
            {
                RebindDynamicPerDrawTextures(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                if (bindFragment)
                    RebindDynamicPerDrawTextures(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                if (compiledPass.Geometry != null) RebindDynamicPerDrawTextures(compiledPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                if (compiledPass.Hull != null) RebindDynamicPerDrawTextures(compiledPass.Hull, ShaderPreviewProgramKind.Hull, frameCtx, in drawCtx);
                if (compiledPass.Domain != null) RebindDynamicPerDrawTextures(compiledPass.Domain, ShaderPreviewProgramKind.Domain, frameCtx, in drawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
                bindState.LastSpecCube1Image = drawCtx.SpecCube1.Image;
            }

            if (useRingSlices)
            {
                if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    BindStagePerDrawBuffersFromRing(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    BindStagePerDrawBuffersFromRing(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } rgs)
                {
                    BindStagePerDrawBuffersFromRing(rgs, ShaderPreviewProgramKind.Geometry, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } rhs)
                {
                    BindStagePerDrawBuffersFromRing(rhs, ShaderPreviewProgramKind.Hull, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
                if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } rds)
                {
                    BindStagePerDrawBuffersFromRing(rds, ShaderPreviewProgramKind.Domain, ref ringSliceCursor,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
            else
            {
                if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                {
                    UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
                if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                {
                    UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
                }
            }

            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            LastFrameDrawCallCount++;
        }

        private void DrawDeferredOpaques(SceneFrameContext frame, BitsetReadOnlySet rendered, CancellationToken token)
        {
            if (_opaqueDeferredScratch.Count > 0)
            {
                DrawAndResolveUrpDeferredOpaques(frame, rendered, token);
            }
            if (_builtinDeferredScratch.Count > 0)
            {
                DrawDeferredGBufferList(_builtinDeferredScratch, frame, rendered, token);
                ResolveBuiltInGBuffer(frame);
            }
            if (_hdrpDeferredScratch.Count > 0)
            {
                bool prevSsaoReady = frame.HdrpSsaoReady;
                frame.HdrpSsaoReady = false;
                DrawDeferredGBufferList(_hdrpDeferredScratch, frame, rendered, token);
                frame.HdrpSsaoReady = prevSsaoReady;
                if (IsHdrpSsaoActive(frame) && !frame.HdrpSsaoReady)
                {
                    RenderHdrpSsao(frame);
                }
                ResolveHdrpGBuffer(frame);
            }
        }

        private (bool UsesOctNormals, bool NeedsFallbackIbl) ClassifyUrpDeferredMaterial(SceneMaterial mat)
        {
            bool usesOct = false;
            bool writesBakedGi = false;
            var passes = mat.Passes;
            for (int i = 0; i < passes.Length; i++)
            {
                var pass = passes[i].Operation.Pass;
                if (UrpDeferredLighting.UsesOctahedralNormals(pass))
                {
                    usesOct = true;
                }
                if (UrpDeferredLighting.WritesBakedGiOrIbl(pass))
                {
                    writesBakedGi = true;
                }
            }
            return (usesOct, !writesBakedGi);
        }

        private void DrawAndResolveUrpDeferredOpaques(SceneFrameContext frame, BitsetReadOnlySet rendered, CancellationToken token)
        {
            var firstKey = ClassifyUrpDeferredMaterial(GetMaterialByKey(_opaqueDeferredScratch[0].MaterialKey));
            bool mixed = false;
            for (int i = 1; i < _opaqueDeferredScratch.Count; i++)
            {
                if (ClassifyUrpDeferredMaterial(GetMaterialByKey(_opaqueDeferredScratch[i].MaterialKey)) != firstKey)
                {
                    mixed = true;
                    break;
                }
            }

            if (!mixed)
            {
                DrawDeferredGBufferList(_opaqueDeferredScratch, frame, rendered, token);
                ResolveUrpGBuffer(frame, firstKey.UsesOctNormals, firstKey.NeedsFallbackIbl);
                return;
            }

            // Mixed URP deferred scenes (e.g., _GBUFFER_NORMALS_OCT materials alongside non-oct or custom GBuffer shaders)
            // partition cleanly by (UsesOctNormals, NeedsFallbackIbl). Shared reversed-Z depth ensures occluded pixels are
            // rejected and GBuffer2 (-2 sentinel) discards untouched pixels during each resolve pass.
            Span<(bool UsesOct, bool NeedsFallback)> groups =
            [
                (false, false),
                (false, true),
                (true, false),
                (true, true)
            ];
            for (int g = 0; g < groups.Length; g++)
            {
                var targetKey = groups[g];
                _urpDeferredBatchScratch.Clear();
                for (int i = 0; i < _opaqueDeferredScratch.Count; i++)
                {
                    var draw = _opaqueDeferredScratch[i];
                    if (ClassifyUrpDeferredMaterial(GetMaterialByKey(draw.MaterialKey)) == targetKey)
                    {
                        _urpDeferredBatchScratch.Add(draw);
                    }
                }
                if (_urpDeferredBatchScratch.Count == 0)
                {
                    continue;
                }

                DrawDeferredGBufferList(_urpDeferredBatchScratch, frame, rendered, token);
                ResolveUrpGBuffer(frame, targetKey.UsesOct, targetKey.NeedsFallback);
            }
            _urpDeferredBatchScratch.Clear();
        }

        private void DrawDeferredGBufferList(
            List<Scene3DShaderDraw> deferredOpaques,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            bool layers = ReferenceEquals(deferredOpaques, _hdrpDeferredScratch) &&
                GetMaterialByKey(deferredOpaques[0].MaterialKey).Scene.HdrpSettings is { LightLayers: true };
            EnsureGBufferTargets(frameCtx.Width, frameCtx.Height, layers);
            _device.ClearBindings();
            _device.ClearColor(_gbuffer0, NumericsVector4.Zero);
            _device.ClearColor(_gbuffer1, NumericsVector4.Zero);
            // Both lighting passes discard untouched pixels marked in the floating-point RT2.
            _device.ClearColor(_gbuffer2, new NumericsVector4(-2f, -2f, -2f, -2f));
            _device.ClearColor(_gbuffer3, NumericsVector4.Zero);
            if (layers)
            {
                bool isHdrp17 = ResolveHdrpGeneration(frameCtx) >= 17;
                _device.ClearColor(_hdrpLightLayerTarget, isHdrp17
                    ? new NumericsVector4(0f, 1f / 255f, 0.5f, 0.5f)
                    : new NumericsVector4(0f, 0f, 0f, 1f / 255f));
            }
            if (IsGpuOcclusionCullingActive(frameCtx.Options))
            {
                DrawOpaqueListGpuCulled(_gbuffer0, deferredOpaques, frameCtx, rendered, token,
                    secondary: _gbuffer1, extra: layers ? _hdrpGBufferExtra : _gbufferExtraTargets);
            }
            else
            {
                DrawGeometryList(deferredOpaques, frameCtx, rendered, token, _gbuffer0, _gbuffer1,
                    layers ? _hdrpGBufferExtra : _gbufferExtraTargets);
            }
        }

        private void DrawGeometryList(List<Scene3DShaderDraw> items, SceneFrameContext frameCtx, BitsetReadOnlySet rendered,
            CancellationToken token, GpuTextureHandle colorTarget, GpuTextureHandle secondary = default,
            IReadOnlyList<GpuTextureHandle>? extra = null, bool depthOnly = false)
        {
            if (items.Count == 0)
            {
                return;
            }

            if (EnsureCbRingBuffer())
            {
                DrawGeometryListRingBuffered(items, frameCtx, rendered, token, colorTarget, secondary, extra, depthOnly);
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var span = CollectionsMarshal.AsSpan(items);

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                if (depthOnly && item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx)) continue;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);

                if (allowInstancing)
                {
                    if (depthOnly)
                    {
                        if (material.HdrpDepthPass?.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass)
                        {
                            int batchCount = 1;
                            while (i + batchCount < span.Length
                                && batchCount < instDepthPass.MaxBatchInstances
                                && !span[i + batchCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[i + batchCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[i + batchCount], material, frameCtx))
                            {
                                batchCount++;
                            }
                            if (batchCount >= 2)
                            {
                                int unusedSlice = 0;
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instDepthPass,
                                    in mesh,
                                    span,
                                    i,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondary,
                                    additionalColorTargets: extra,
                                    drawSeq: ++_drawSeq,
                                    depthOnly: true,
                                    useRingSlices: false,
                                    ref unusedSlice);
                                i += batchCount - 1;
                                continue;
                            }
                        }
                    }
                    else if (TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                    {
                        int batchCount = 1;
                        while (i + batchCount < span.Length
                            && batchCount < maxBatch
                            && CanBatchAllMaterialPasses(material, in item, in span[i + batchCount], isMirrored, frameCtx))
                        {
                            batchCount++;
                        }
                        if (batchCount >= 2)
                        {
                            bool batchDrawn = false;
                            long batchSeq = ++_drawSeq;
                            int unusedSlice = 0;
                            for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                            {
                                var instPass = material.Passes[passIdx].InstancedPass!;
                                try
                                {
                                    DrawInstancedRealBatchCore(
                                        colorTarget,
                                        material,
                                        instPass,
                                        in mesh,
                                        span,
                                        i,
                                        batchCount,
                                        isMirrored,
                                        ref bindState,
                                        frameCtx,
                                        ref drawCtx,
                                        rebindPerDrawCbSlot,
                                        secondaryColorTarget: secondary,
                                        additionalColorTargets: extra,
                                        drawSeq: batchSeq,
                                        depthOnly: false,
                                        useRingSlices: false,
                                        ref unusedSlice);
                                    batchDrawn = true;
                                }
                                catch (Exception ex) when (!material.IsHdrpMeshDecal &&
                                    ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                                {
                                    bindState = default;
                                    bindState.LastLightmapIndex = int.MinValue;
                                    bindState.LastFallbackMaterialKey = int.MinValue;
                                    if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                    {
                                        Logger.Warning($"Scene deferred pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                    }
                                }
                            }
                            if (batchDrawn)
                            {
                                for (int b = 0; b < batchCount; b++)
                                {
                                    rendered.Add(span[i + b].ItemIndex);
                                }
                            }
                            i += batchCount - 1;
                            continue;
                        }
                    }
                }

                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                bool drawn = false;
                long deferredDrawSeq = ++_drawSeq;
                int passCount = depthOnly ? 1 : material.Passes.Length;
                for (int passIdx = 0; passIdx < passCount; passIdx++)
                {
                    var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            secondaryColorTarget: secondary,
                            additionalColorTargets: extra,
                            drawSeq: deferredDrawSeq, depthOnly: depthOnly);
                        drawn = true;
                    }
                    catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                        ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                if (drawn && !depthOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawGeometryListRingBuffered(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            GpuTextureHandle colorTarget,
            GpuTextureHandle secondary,
            IReadOnlyList<GpuTextureHandle>? extra,
            bool depthOnly)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            int frameCbHeadroomBytes = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>()) * 4;
            int chunkRingBudget = Math.Max(CbRingMaxSliceBytes, _cbRingCapacity - frameCbHeadroomBytes);
            var span = CollectionsMarshal.AsSpan(items);
            int totalCount = span.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < totalCount && chunkCount < CbRingChunkMaxDraws)
                {
                    ref readonly var item = ref span[cursor];
                    if (depthOnly && item.IsFallbackPbr)
                    {
                        cursor++;
                        continue;
                    }
                    var material = GetMaterialByKey(item.MaterialKey);
                    if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx))
                    {
                        cursor++;
                        continue;
                    }

                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int passCount = depthOnly ? 1 : material.Passes.Length;
                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    bool includeFrag = true;
                    int itemBytes = 0;

                    if (depthOnly)
                    {
                        var depthPass = material.HdrpDepthPass!;
                        if (allowInstancing && depthPass.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass)
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < instDepthPass.MaxBatchInstances
                                && !span[cursor + batchCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[cursor + batchCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[cursor + batchCount], material, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        var targetPass = isInstancedBatch ? depthPass.InstancedPass! : depthPass;
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);
                        (_, includeFrag) = GetHdrpDepthPipeline(targetPass, !isMirrored, layout);
                        itemBytes = isInstancedBatch
                            ? MeasureInstancedPassCbRingBytes(targetPass, includeFrag, batchCount)
                            : MeasurePassCbRingBytes(targetPass, includeFrag);
                    }
                    else
                    {
                        if (allowInstancing && TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < maxBatch
                                && CanBatchAllMaterialPasses(material, in item, in span[cursor + batchCount], isMirrored, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        for (int p = 0; p < passCount; p++)
                        {
                            itemBytes += isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(material.Passes[p].InstancedPass!, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(material.Passes[p], includeFragment: true);
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > chunkRingBudget)
                    {
                        break;
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    byte flags = (byte)((includeFrag ? ChunkFlagIncludeFragment : 0) | (isInstancedBatch ? ChunkFlagInstanced : 0));
                    EnsureMaterialFrameValues(material, frameCtx);
                    for (int p = 0; p < passCount; p++)
                    {
                        var baseCp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                        var cp = isInstancedBatch ? baseCp.InstancedPass! : baseCp;
                        try
                        {
                            EnsurePassPerDrawBaseDataFresh(material, cp, includeFrag,
                                frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                        }
                        catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            flags |= ChunkFlagSkipped;
                            if (_warnedPassErrors.Add((item.MaterialKey, cp.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene deferred pass '{cp.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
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
                            if ((flags & ChunkFlagSkipped) != 0) continue;
                            int firstIdx = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            ref readonly var item = ref span[firstIdx];
                            var material = GetMaterialByKey(item.MaterialKey);
                            bool includeFrag = (flags & ChunkFlagIncludeFragment) != 0;
                            int passCount = depthOnly ? 1 : material.Passes.Length;
                            if (isInstanced)
                            {
                                bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var instCp = (depthOnly ? material.HdrpDepthPass! : material.Passes[p]).InstancedPass!;
                                    PackInstancedPassToRing(mappedBase, ref writeOffset, instCp, includeFrag,
                                        span, firstIdx, batchCount, isMirrored, frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref _chunkDrawContexts[k], material.IsLinear);
                                }
                            }
                            else
                            {
                                int seenShared = 0;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var cp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                                    PackPassPerDrawToRing(mappedBase, ref writeOffset, cp, includeFrag,
                                        ref _chunkMatrixCaches[k], frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref _chunkDrawContexts[k], material.IsLinear, ref seenShared);
                                }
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
                    if ((flags & ChunkFlagSkipped) != 0) continue;
                    int firstIdx = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref span[firstIdx];
                    var material = GetMaterialByKey(item.MaterialKey);
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    int sliceCursor = _chunkFirstSlice[k];
                    bool drawn = false;
                    long deferredDrawSeq = ++_drawSeq;
                    int passCount = depthOnly ? 1 : material.Passes.Length;

                    if (isInstanced)
                    {
                        bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                        for (int passIdx = 0; passIdx < passCount; passIdx++)
                        {
                            var instPass = (depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx]).InstancedPass!;
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instPass,
                                    in mesh,
                                    span,
                                    firstIdx,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondary,
                                    additionalColorTargets: extra,
                                    drawSeq: deferredDrawSeq,
                                    depthOnly: depthOnly,
                                    useRingSlices: true,
                                    ref sliceCursor);
                                drawn = true;
                            }
                            catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                                ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene deferred pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn && !depthOnly)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        continue;
                    }

                    for (int passIdx = 0; passIdx < passCount; passIdx++)
                    {
                        var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                        try
                        {
                            DrawRealObjectCore(
                                colorTarget,
                                material,
                                compiledPass,
                                in mesh,
                                ref _chunkMatrixCaches[k],
                                ref bindState,
                                frameCtx,
                                ref _chunkDrawContexts[k],
                                useOverlayTransparentBlend: false,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: secondary,
                                additionalColorTargets: extra,
                                drawSeq: deferredDrawSeq,
                                depthOnly: depthOnly,
                                useRingSlices: true,
                                ref sliceCursor);
                            drawn = true;
                        }
                        catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    if (drawn && !depthOnly)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
            }
        }

        private void ResolveUrpGBuffer(SceneFrameContext frame, bool usesOctahedralNormals, bool needsFallbackIbl)
        {
            EnsureUrpDeferredResolveResources();
            EnsureFallbackPbrResources();

            bool shadowActive = frame.ShadowActive && _shadowMap.IsValid && frame.MainLightShadowStrength > 1e-4f;
            bool ssaoActive = frame.UrpSsaoReady && _urpAoTexture.IsValid;
            bool hasSpecCube = frame.DefaultSpecCube.Image.IsValid;
            int additionalCount = frame.PackedAdditionalLinear.Count;
            int fogMode = UrpDeferredLighting.ComputeFogMode(frame.ActiveFogMode, frame.Options.EnableFog);
            float ssaoDirectStrength = frame.UrpSsaoReady
                ? frame.UrpSsaoDirectLightingStrength
                : (frame.SceneLighting?.Environment?.UrpSettings?.SsaoDirectLightingStrength ?? 0.25f);

            Span<NumericsVector4> cb = stackalloc NumericsVector4[UrpDeferredLighting.SceneConstantVectorCount];
            UrpDeferredLighting.WriteSceneResolveConstants(
                cb,
                in frame.InvViewProj,
                in frame.WorldToShadow0,
                frame.Eye,
                frame.MainLightDirLH,
                frame.MainLightColorLinear,
                frame.MainLightShadowStrength,
                frame.MainLightSoftShadows,
                frame.MainLightShadowNormalBias,
                shadowActive,
                frame.PackedShadows.ShadowmapSize,
                frame.AmbientSkyLinear,
                frame.AmbientGroundLinear,
                frame.AmbientEquatorLinear,
                needsFallbackIbl ? 1f : 0f,
                ssaoActive,
                ssaoDirectStrength,
                usesOctahedralNormals
                    ? UrpDeferredLighting.NormalEncodingOctahedral888
                    : UrpDeferredLighting.NormalEncodingRawSigned,
                additionalCount,
                frame.FogColorLinear,
                frame.FogParamsLinear,
                fogMode,
                frame.DefaultSpecCubeHdrLinear,
                hasSpecCube);
            _device.UpdateBuffer<NumericsVector4>(_urpGbufferResolveCb, cb);

            var shadowTex = shadowActive ? _shadowMap : _fallbackEmptyShadowMap;
            var shadowCmp = shadowActive && _shadowComparisonSampler.IsValid
                ? _shadowComparisonSampler
                : _fallbackShadowCmpSampler;
            var ssaoTex = ssaoActive ? _urpAoTexture : EnsureHdrpWhite2D();
            var specCubeTex = hasSpecCube ? frame.DefaultSpecCube.Image : EnsureHdrpBlackCube();
            var additionalLightsSb = GetOrUpdateDynamicAdditionalLightsBuffer(
                frame, UrpRenderPipelineProvider.AdditionalLightStructBytesLegacy);

            ReadOnlySpan<GpuTextureHandle> inputs =
            [
                _gbuffer0,
                _gbuffer1,
                _gbuffer2,
                _gbuffer3,
                _depthTexture,
                shadowTex,
                ssaoTex,
                specCubeTex
            ];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured = [(8, additionalLightsSb)];
            DrawDeferredResolve(
                frame,
                _urpGbufferResolvePipeline,
                _urpGbufferResolveCb,
                inputs,
                sampler: _urpGbufferResolveSampler,
                structuredInputs: structured,
                secondarySampler: shadowCmp);
        }

        private void ResolveBuiltInGBuffer(SceneFrameContext frame)
        {
            EnsureSceneDeferredResolveResources();
            if (!_builtinGbufferResolvePipeline.IsValid)
            {
                _builtinGbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(BuiltInSceneDeferredResolvePsBytecode.Value));
                _builtinGbufferResolveCb = _device.CreateBuffer<NumericsVector4>([default, default, default, default], PreviewBufferKind.Constant, mutable: true);
            }
            bool targetIsLinear = frame.Options.UnifiedMode || _linearTargets;
            bool firstIsGamma = _builtinDeferredScratch.Count > 0 && !GetMaterialByKey(_builtinDeferredScratch[0].MaterialKey).IsLinear;
            bool convertGammaToLinear = targetIsLinear && firstIsGamma;
            var lightColor = targetIsLinear ? frame.MainLightColorLinear : frame.MainLightColorGamma;
            var ambient = targetIsLinear ? frame.AmbientEquatorLinear : ToSrgbVector(frame.AmbientEquatorLinear);
            ReadOnlySpan<NumericsVector4> cb =
            [
                new(frame.MainLightDirLH, 0f),
                new(lightColor, 1f),
                new(ambient, 1f),
                new(convertGammaToLinear ? 1f : 0f, convertGammaToLinear ? 0f : 1f, 0f, 0f)
            ];
            _device.UpdateBuffer<NumericsVector4>(_builtinGbufferResolveCb, cb);
            DrawDeferredResolve(frame, _builtinGbufferResolvePipeline, _builtinGbufferResolveCb,
                [_gbuffer0, _gbuffer2, _gbuffer3], _gbufferResolveSampler);
        }

        private GpuTextureHandle _hdrpLtcLutImage;
        private GpuTextureHandle _hdrpFgdLutImage;

        private GpuTextureHandle GetHdrpFgdLut()
        {
            if (!_hdrpFgdLutImage.IsValid)
                _hdrpFgdLutImage = GetOrUploadSharedTexture(HdrpDeferredLighting.PreintegratedFgd, "__hdrp_fgd_lut").Image;
            return _hdrpFgdLutImage;
        }

        private void ResolveHdrpGBuffer(SceneFrameContext frame)
        {
            var lightColor = frame.MainLightColorLinear;
            if (frame.SceneLighting is { UseSceneLights: true } lighting)
            {
                lightColor = lighting.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } sun
                    ? SrgbVectorToLinear(sun.EffectiveColorRgb) * sun.Intensity : NumericsVector3.Zero;
            }
            Span<NumericsVector4> cb = stackalloc NumericsVector4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            cb[0] = new(frame.MainLightDirLH, HdrpRenderPipelineProvider.DirectionalMinRoughness(
                frame.SceneLighting?.MainLightInfo?.Hdrp?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter));
            cb[1] = new(lightColor, 1);
            HdrpDeferredLighting.WriteCamera(cb, frame.View, frame.RenderProjection, frame.Width, frame.Height);
            bool layers = GetMaterialByKey(_hdrpDeferredScratch[0].MaterialKey).Scene.HdrpSettings is { LightLayers: true };
            int hdrpGen = ResolveHdrpGeneration(frame);
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);
            uint lightMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? 0xFFFFu;
            uint tileWords = PrepareHdrpLightTiles(frame);
            cb[8] = new(Bits(lightMask & 0xFFFFu), Bits(tileWords), Bits(layers ? 1u : 0u), Bits(HdrpLobes(frame.SceneLighting?.MainLightInfo?.Hdrp)));
            bool hasIbl = frame.HdrpDeferredIblCube.IsValid && frame.HdrpDeferredIblIntensity > 0f;
            cb[9] = new(
                frame.HdrpAutoExposureActive ? -1f : frame.HdrpExposureMultiplier,
                hasIbl ? frame.HdrpDeferredIblIntensity : 0f,
                hasIbl ? frame.HdrpDeferredIblMaxMip : 0f,
                Bits(frame.HdrpDeferredIblLayers & 0xFFFFu));
            cb[10] = frame.HdrpCascadeShadowAtlasSize;
            cb[11] = frame.HdrpShadowAtlasSize;
            cb[12] = new(frame.HdrpDirectionalShadowTintLinear, frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f);
            cb[13] = new(
                Bits(unchecked((uint)(frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowIndex : -1))),
                Bits(frame.HdrpDirectionalShadowActive ? frame.HdrpCascadeShadowCount : 0u),
                frame.HdrpDirectionalShadowPenumbraTint,
                Bits((uint)hdrpGen));
            var camHdrp = frame.SceneLighting?.Camera?.Hdrp;
            FillHdrpFogAndExtraResolveCb(cb, frame, skyOnlyPass: false,
                skySolidColor: camHdrp?.ClearColorMode == Scene3DHdrpClearColorMode.Color,
                skyBackgroundHdr: camHdrp?.BackgroundColorHdr ?? NumericsVector4.Zero);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<NumericsVector4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<NumericsVector4>(_hdrpResolveCb, cb);

            EnsureCubemapBakeResources();
            EnsureHdrpShadowBaseResources();
            if (!_hdrpDiffusionProfilesCb.IsValid)
                UpdateHdrpDiffusionProfiles(frame.SceneLighting?.Environment?.HdrpVolumes?.DiffusionProfiles, frame);
            if (!_hdrpLtcLutImage.IsValid)
                _hdrpLtcLutImage = GetOrUploadSharedTexture(HdrpLtcLut.Texture, "__hdrp_ltc_lut").Image;
            var fgd = GetHdrpFgdLut();

            var envCube = hasIbl ? frame.HdrpDeferredIblCube : EnsureHdrpBlackCube();
            var cascadeAtlas = frame.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                ? _hdrpCascadeShadowAtlas : _hdrpShadowDummyDepth;
            var punctualAtlas = frame.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                ? _hdrpPunctualShadowAtlas : _hdrpShadowDummyDepth;
            var cookieAtlas = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? _hdrpCookieAtlas : EnsureHdrpWhite2D();
            var probeCubes = frame.HdrpActiveProbeCount > 0 && _hdrpActiveProbeCubeArray.IsValid
                ? _hdrpActiveProbeCubeArray : EnsureHdrpBlackCubeArray();
            var aoTex = frame.HdrpSsaoReady && _hdrpAoTexture.IsValid
                ? _hdrpAoTexture : EnsureHdrpBlack2DArray();
            var expTex = _hdrpExposureTexture.IsValid
                ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();

            ReadOnlySpan<GpuTextureHandle> inputs = [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, _hdrpLightLayerTarget];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredAll =
                [(6, _hdrpLightBuffer), (7, _hdrpTileBuffer), (11, _hdrpDirectionalShadowDataBuffer), (12, _hdrpShadowDatasBuffer), (16, _hdrpActiveProbesBuffer)];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured = tileWords == 0 ? structuredAll[2..] : structuredAll;
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
                [(8, envCube), (9, cascadeAtlas), (10, punctualAtlas), (13, _hdrpLtcLutImage), (14, fgd), (15, cookieAtlas), (17, probeCubes), (18, aoTex), (19, expTex)];
            DrawDeferredResolve(frame, _hdrpResolvePipeline, _hdrpResolveCb, layers ? inputs : inputs[..5],
                sampler: _cubemapLinearClampSampler,
                structuredInputs: structured,
                extraTextures: extraTextures,
                secondarySampler: _hdrpShadowComparisonSampler,
                secondaryConstants: _hdrpDiffusionProfilesCb);
        }

        private void DrawDeferredResolve(SceneFrameContext frame, GpuGraphicsPipelineHandle pipeline, GpuBufferHandle constants,
            ReadOnlySpan<GpuTextureHandle> inputs, GpuSamplerHandle sampler = default,
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredInputs = default,
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures = default,
            GpuSamplerHandle secondarySampler = default,
            GpuBufferHandle secondaryConstants = default)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frame.Width,
                ViewportHeight: frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, constants);
            if (secondaryConstants.IsValid)
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, secondaryConstants);
            for (int slot = 0; slot < inputs.Length; slot++)
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, inputs[slot]);
            foreach (var (slot, texture) in extraTextures)
            {
                if (texture.IsValid) _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, texture);
            }
            foreach (var (slot, buffer) in structuredInputs)
            {
                if (buffer.IsValid) _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, slot, buffer);
            }
            if (sampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            if (secondarySampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, secondarySampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private static byte[] BuildSceneDeferredResolvePsDxbc()
        {
            // Pixel shader matching SceneRendererBuiltinShaders.FullscreenVs output (SV_Position + TEXCOORD0 float2):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal; cleared to -2 sentinel)
            //   r3.x = lt(r1.x, -1.5)
            //   discard_nz r3.x                      // preserve skybox & forward opaques
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (albedo)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (GI / emission)
            //   r3.x = dp3(r1.xyz, cb0[0].xyz)      // NdotL
            //   r3.x = max(r3.x, 0.0)
            //   r3.xyz = mad(cb0[1].xyz, r3.xxx, cb0[2].xyz) // MainLightColor * NdotL + Ambient
            //   o0.xyz = mad(r0.xyz, r3.xyz, r2.xyz)
            //   o0.w = mov(1.0)
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[3], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 3u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private static byte[] BuildBuiltInSceneDeferredResolvePsDxbc()
        {
            // Built-in Deferred GBuffer resolve (matches SceneRendererBuiltinShaders.FullscreenVs):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal * 0.5 + 0.5; cleared to -2 sentinel)
            //   discard if r1.x < -1.5
            //   r1.xyz = normalize(r1.xyz * 2 - 1)
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (diffuse rgb, occlusion a)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (emission / GI rgb)
            //   Optional exact UnityCG GammaToLinearSpace polynomial on r0 & r2 when cb0[3].x == 1.0
            //   ndotl = max(dot(r1.xyz, cb0[0].xyz), 0.0)
            //   o0.xyz = r0.xyz * (cb0[1].xyz * ndotl + cb0[2].xyz * r0.a) + r2.xyz
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint twoF = BitConverter.SingleToUInt32Bits(2.0f);
            uint negOneF = BitConverter.SingleToUInt32Bits(-1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);
            uint epsF = BitConverter.SingleToUInt32Bits(1e-6f);
            uint g0F = BitConverter.SingleToUInt32Bits(0.305306011f);
            uint g1F = BitConverter.SingleToUInt32Bits(0.682171111f);
            uint g2F = BitConverter.SingleToUInt32Bits(0.012522878f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[4], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 4u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 5
                (2u << 24) | 104u, 5u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // mad r1.xyz, r1.xyzx, l(2, 2, 2, 0), l(-1, -1, -1, 0)
                (15u << 24) | 50u, EncodeDst(0, 0x7), 1u, EncodeSrc(0, 0x24), 1u, (2u << 0) | (4u << 12), twoF, twoF, twoF, zeroF, (2u << 0) | (4u << 12), negOneF, negOneF, negOneF, zeroF,
                // dp3 r3.x, r1.xyzx, r1.xyzx; max r3.x, r3.x, l(1e-6); rsq r3.x, r3.x; mul r1.xyz, r1.xyzx, r3.xxxx
                (7u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeSrc(0, 0x24), 1u,
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), epsF,
                (5u << 24) | 68u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u,
                (7u << 24) | 56u, EncodeDst(0, 0x7), 1u, EncodeSrc(0, 0x24), 1u, EncodeSrc(0, 0x00), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // Optional sRGB->linear on r0.xyz via cb0[3].x (1=toLinear) / cb0[3].y (1=keep):
                // max r0.xyz, r0.xyzx, l(0,0,0,0)
                (10u << 24) | 52u, EncodeDst(0, 0x7), 0u, EncodeSrc(0, 0x24), 0u, (2u << 0) | (4u << 12), zeroF, zeroF, zeroF, zeroF,
                // mad r4.xyz, r0.xyzx, l(g0), l(g1)
                (15u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 0u, (2u << 0) | (4u << 12), g0F, g0F, g0F, zeroF, (2u << 0) | (4u << 12), g1F, g1F, g1F, zeroF,
                // mad r4.xyz, r0.xyzx, r4.xyzx, l(g2)
                (12u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 4u, (2u << 0) | (4u << 12), g2F, g2F, g2F, zeroF,
                // mul r4.xyz, r0.xyzx, r4.xyzx
                (7u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 4u,
                // mul r4.xyz, r4.xyzx, cb0[3].xxxx
                (8u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 4u, EncodeCbSrc(0x00), 0u, 3u,
                // mad r0.xyz, r0.xyzx, cb0[3].yyyy, r4.xyzx
                (10u << 24) | 50u, EncodeDst(0, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeCbSrc(0x55), 0u, 3u, EncodeSrc(0, 0x24), 4u,
                // Optional sRGB->linear on r2.xyz (emission / GI):
                (10u << 24) | 52u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0x24), 2u, (2u << 0) | (4u << 12), zeroF, zeroF, zeroF, zeroF,
                (15u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 2u, (2u << 0) | (4u << 12), g0F, g0F, g0F, zeroF, (2u << 0) | (4u << 12), g1F, g1F, g1F, zeroF,
                (12u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 4u, (2u << 0) | (4u << 12), g2F, g2F, g2F, zeroF,
                (7u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 4u,
                (8u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 4u, EncodeCbSrc(0x00), 0u, 3u,
                (10u << 24) | 50u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0x24), 2u, EncodeCbSrc(0x55), 0u, 3u, EncodeSrc(0, 0x24), 4u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;
            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;
            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;
            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;
            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private void CopyCameraDepth(CameraDepthViews views)
        {
            if ((views & CameraDepthViews.Texture2D) != 0)
                _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
            if ((views & CameraDepthViews.Texture2DArray) == 0) return;

            if (!_depthArrayCopy.IsValid)
            {
                _depthArrayCopy = _device.CreateTexture(new PreviewTextureDesc(_targetWidth, _targetHeight,
                    PreviewTextureFormat.Depth32Float, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, IncludeStencil: _depthTargetHasStencil));
                _targetTextures.Add(_depthArrayCopy);
            }
            _device.CopyColor(_depthTexture, _depthArrayCopy, resolveMultisample: false);
        }
    }
}

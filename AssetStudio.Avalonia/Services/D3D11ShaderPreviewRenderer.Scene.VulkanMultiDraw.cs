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
using AssetStudio.Avalonia.Services.Shaders.Caching;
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
        private readonly Dictionary<(FallbackPbrPipelineStateKey State, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _vkFallbackMdiBindlessPipelines = new();
        private readonly Dictionary<(FallbackPbrPipelineStateKey State, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _vkFallbackMdiNonBindlessPipelines = new();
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
            FallbackPbrPipelineStateKey stateKey,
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

            var key = (stateKey, frontCounterClockwise, vertexLayout, pass, ssr);
            if (cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (_vkFallbackMdiVsSpirV == null)
            {
                var vsBytes = SceneRendererBuiltinShaders.FallbackPbrVs;
                var vsProg = DxbcProgramCache.GetOrParse(ShaderArtifactShareHub.Default, vsBytes, GetShaderContentDigest(vsBytes));
                _vkFallbackMdiVsSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    vsProg, vkDevice.ShaderTargetProfile, bindless: false);
            }
            var fragment = GetPbrFragment(pass);
            if (!_vkFallbackMdiPsSpirV.TryGetValue((pass, bindless), out var psSpirV))
            {
                var psProg = DxbcProgramCache.GetOrParse(
                    ShaderArtifactShareHub.Default,
                    fragment.Bytecode,
                    GetShaderContentDigest(fragment.Bytecode));
                psSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    psProg, vkDevice.ShaderTargetProfile, bindless);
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

            var state = BuildFallbackPbrState(stateKey);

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
                int byteCount = checked(newCap * FallbackMdiDrawData.SizeInBytes);
                byte[] zeros = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    zeros.AsSpan(0, byteCount).Clear();
                    _vkMdiDrawDataBuffer = _device.CreateBuffer(
                        zeros.AsSpan(0, byteCount),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: true,
                        structureStride: FallbackMdiDrawData.SizeInBytes);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(zeros);
                }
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

        private const FallbackSurfaceFlags ExtendedMdiBypassFlags =
            FallbackSurfaceFlags.SpecularWorkflow
            | FallbackSurfaceFlags.HasDetailAlbedoMap
            | FallbackSurfaceFlags.HasDetailNormalMap
            | FallbackSurfaceFlags.HasHeightMap
            | FallbackSurfaceFlags.HasClearCoat
            | FallbackSurfaceFlags.HasAnisotropy
            | FallbackSurfaceFlags.HasTransmission
            | FallbackSurfaceFlags.HasSubsurface;

        private static bool RequiresExtendedFallbackBinding(FallbackSceneMaterial material) =>
            material.OwnsExtendedCbBuffer
            || (material.StaticFlags & ExtendedMdiBypassFlags) != 0
            || material.Data.Stencil != null
            || material.DetailAlbedoMap.Image.IsValid
            || material.DetailNormalMap.Image.IsValid
            || material.HeightMap.Image.IsValid;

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
            if (RequiresExtendedFallbackBinding(material))
            {
                data = default;
                return false;
            }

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
            if (RequiresExtendedFallbackBinding(candMat))
            {
                return false;
            }
            if (!ReferenceEquals(candMat.HdrpLit, firstMat.HdrpLit))
                return false;
            if (candMat.PipelineStateKey != firstMat.PipelineStateKey || candMat.Transparent != firstMat.Transparent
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
            if (candSpecImg != firstSpecImg
                || candDrawCtx.SpecCube1.Image != firstDrawCtx.SpecCube1.Image
                || candDrawCtx.SpecCubeBoxMin != firstDrawCtx.SpecCubeBoxMin
                || candDrawCtx.SpecCubeBoxMax != firstDrawCtx.SpecCubeBoxMax
                || candDrawCtx.SpecCubeProbePos != firstDrawCtx.SpecCubeProbePos
                || candDrawCtx.SpecCubeRotation != firstDrawCtx.SpecCubeRotation
                || candDrawCtx.SpecCube1BoxMin != firstDrawCtx.SpecCube1BoxMin
                || candDrawCtx.SpecCube1BoxMax != firstDrawCtx.SpecCube1BoxMax
                || candDrawCtx.SpecCube1ProbePos != firstDrawCtx.SpecCube1ProbePos
                || candDrawCtx.SpecCube1Rotation != firstDrawCtx.SpecCube1Rotation
                || candDrawCtx.Draw.HasProbeAnchor != firstDrawCtx.Draw.HasProbeAnchor
                || candDrawCtx.SpecCubeHdrLinear != firstDrawCtx.SpecCubeHdrLinear
                || candDrawCtx.SpecCube1HdrLinear != firstDrawCtx.SpecCube1HdrLinear
                || candDrawCtx.SpecCubeHdrFallback != firstDrawCtx.SpecCubeHdrFallback
                || candDrawCtx.HdrpFirstProbe != firstDrawCtx.HdrpFirstProbe
                || candDrawCtx.HdrpSecondProbe != firstDrawCtx.HdrpSecondProbe)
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
            var pipeline = GetVulkanFallbackMdiPipeline(vkDevice, firstMat.PipelineStateKey,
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
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightSamplerSlot, matSampler);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoMapSlot, _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalMapSlot, _fallbackNormalTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightMapSlot, _fallbackWhiteTex.Image);
                if (_fallbackDefaultExtendedCb.IsValid)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackExtendedCb.Slot, _fallbackDefaultExtendedCb);
                }
                BindHdrpLitTexture(frameCtx, firstMat);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
                bindState.LastSpecCube1Image = default;
            }
            else
            {
                if (bindState.LastFallbackSampler != matSampler)
                {
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalSamplerSlot, matSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskSamplerSlot, matSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionSamplerSlot, matSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoSamplerSlot, matSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalSamplerSlot, matSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightSamplerSlot, matSampler);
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
    }
}

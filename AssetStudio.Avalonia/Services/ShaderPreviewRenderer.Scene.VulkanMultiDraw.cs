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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const byte ChunkFlagVulkanMdi = 16;
        private const byte ChunkFlagVulkanBindless = 32;
        private const byte ChunkFlagVulkanMdiExtended = 64;
        private const byte ChunkFlagVulkanMdiStatic = 128;
        private const int VulkanBindlessSet1Slot0 = 1 << 16;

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

        [StructLayout(LayoutKind.Sequential)]
        private struct FallbackMdiExtendedDrawData
        {
            public const int SizeInBytes = 464;

            public FallbackObjectCb ObjectCb;
            public uint BaseMapIdx;
            public uint NormalMapIdx;
            public uint MaskMapIdx;
            public uint EmissionMapIdx;
            public uint LightmapIdx;
            public uint LightmapDirIdx;
            public uint ShadowMaskIdx;
            public uint DetailAlbedoMapIdx;
            public uint DetailNormalMapIdx;
            public uint HeightMapIdx;
            public uint Pad0;
            public uint Pad1;
            public FallbackExtendedCb ExtendedCb;
        }

        private readonly record struct VulkanMdiPipelineKey(
            FallbackPbrPipelineStateKey State,
            bool FrontCcw,
            PreviewVertexLayoutKind Layout,
            PbrPass Pass,
            bool Ssr,
            bool Extended,
            ShaderPreviewStencil? Stencil);

        // Vulkan Bindless + Multi-Draw Indirect state (disposed via DisposeVulkanMdiResources)
        private readonly Dictionary<bool, byte[]> _vkFallbackMdiVsSpirV = new();
        private readonly Dictionary<(PbrPass Pass, bool Bindless, bool Extended), byte[]> _vkFallbackMdiPsSpirV = new();
        private readonly Dictionary<VulkanMdiPipelineKey, GpuGraphicsPipelineHandle> _vkFallbackMdiBindlessPipelines = new();
        private readonly Dictionary<VulkanMdiPipelineKey, GpuGraphicsPipelineHandle> _vkFallbackMdiNonBindlessPipelines = new();
        private readonly Dictionary<GpuTextureHandle, uint> _vkBindlessSlotByHandle = new();
        private readonly List<GpuTextureHandle> _vkBindlessSlots = new();
        private readonly Queue<(uint Slot, long RetiredSeq)> _vkBindlessRetiredSlots = new();
        private GpuTextureHandle[] _vkBindlessBindScratch = Array.Empty<GpuTextureHandle>();
        private int _vkBindlessPipelineCapacity;
        private int _vkBindlessLastBoundCount = -1;
        private long _vkBindlessLastBoundSeq = -1;
        private long _vkBindlessMutationVersion;

        // Static cross-frame Vulkan MDI cache (eliminates per-frame Matrix4x4.Invert, dict lookups & SSBO uploads)
        private readonly record struct StaticVulkanMdiCacheKey(
            long UnifiedCacheVersion,
            long? DrawListRevision,
            ulong ResourceRevision,
            ulong EnvironmentResourceRevision,
            long BindlessMutationVersion,
            int ListKind,
            bool UseBindless,
            bool AllowInstancing,
            bool ShadowActive,
            bool UseBuiltInStandard,
            bool HdrpLitContactShadows,
            bool HdrpLitSsr,
            bool IsHdrpScene,
            int ActiveFogMode,
            int DefaultSpecCubeId,
            NumericsVector4 DefaultSpecCubeHdrFallback,
            NumericsVector4 DefaultSpecCubeHdrLinear,
            int HdrpSceneReflectionId,
            NumericsVector4 HdrpSceneReflectionParams,
            int ReflectionProbeCount,
            int LightmapCount,
            int MainLightHash,
            int DrawListCount);

        private readonly record struct StaticVulkanMdiRun(
            int FirstItemIndex,
            int BatchCount,
            int CmdOffset,
            int CmdCount,
            bool IsBindless,
            bool IsExtended,
            bool IsMirrored,
            DrawContext DrawCtx);

        private readonly record struct StaticVulkanCullMdiRun(
            int FirstItemIndex,
            int BatchCount,
            int MdiInstanceStart,
            int MdiOutCmdBase,
            int MdiGroupCounterSlot,
            bool IsBindless,
            bool IsExtended,
            bool IsMirrored,
            DrawContext DrawCtx);

        private StaticVulkanMdiCacheKey _vkStaticMdiKey;
        private bool _vkStaticMdiValid;
        private GpuBufferHandle _vkStaticMdiStdBuffer;
        private GpuBufferHandle _vkStaticMdiExtBuffer;
        private GpuIndirectBufferHandle _vkStaticMdiIndirectBuffer;
        private readonly List<StaticVulkanMdiRun> _vkStaticMdiRuns = new();

        private StaticVulkanMdiCacheKey _vkStaticCullMdiKey;
        private bool _vkStaticCullMdiValid;
        private GpuBufferHandle _vkStaticCullStdBuffer;
        private GpuBufferHandle _vkStaticCullExtBuffer;
        private GpuBufferHandle _vkStaticCullTemplateBuffer;
        private readonly List<StaticVulkanCullMdiRun> _vkStaticCullMdiRuns = new();

        // Reusable per-frame Vulkan MDI SSBO & indirect command arenas (zero mid-frame flushes)
        private GpuBufferHandle _vkMdiDrawDataBuffer;
        private int _vkMdiDrawCapacity;
        private int _vkMdiDrawCursor;
        private GpuBufferHandle _vkMdiExtendedDrawDataBuffer;
        private int _vkMdiExtDrawCapacity;
        private int _vkMdiExtDrawCursor;
        private GpuIndirectBufferHandle _vkMdiIndirectBuffer;
        private int _vkMdiCmdCapacity;
        private int _vkMdiCmdCursor;
        private long _vkMdiArenaFrameSeq = -1;

        private FallbackMdiDrawData[] _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
        private FallbackMdiExtendedDrawData[] _cpuFallbackMdiExtendedDraws = Array.Empty<FallbackMdiExtendedDrawData>();
        private uint[] _cpuMdiCommands = Array.Empty<uint>();
        private int[] _chunkMdiCmdOffsets = new int[CbRingChunkMaxDraws];
        private int[] _chunkMdiCmdCounts = new int[CbRingChunkMaxDraws];
        private int[] _chunkMdiDrawBases = new int[CbRingChunkMaxDraws];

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

        private bool TryRegisterVulkanBindlessTexture(GpuTextureHandle texture, out uint slotIndex)
        {
            if (_vkBindlessSlotByHandle.TryGetValue(texture, out slotIndex))
            {
                return true;
            }
            while (_vkBindlessRetiredSlots.TryPeek(out var retired)
                && _renderCallSeq - retired.RetiredSeq >= VulkanMdiArenaRingMultiplier)
            {
                _vkBindlessRetiredSlots.Dequeue();
                slotIndex = retired.Slot;
                _vkBindlessSlots[(int)slotIndex] = texture;
                _vkBindlessSlotByHandle.Add(texture, slotIndex);
                _vkBindlessLastBoundCount = -1;
                _vkBindlessMutationVersion++;
                return true;
            }
            int maxAllowed = _device.Capabilities.MaxBindlessTextures;
            if (_vkBindlessSlots.Count >= maxAllowed)
            {
                slotIndex = 0u;
                return false;
            }
            slotIndex = (uint)_vkBindlessSlots.Count;
            _vkBindlessSlots.Add(texture);
            _vkBindlessSlotByHandle.Add(texture, slotIndex);
            _vkBindlessLastBoundCount = -1;
            _vkBindlessMutationVersion++;
            if (_vkBindlessPipelineCapacity > 0 && _vkBindlessSlots.Count > _vkBindlessPipelineCapacity)
            {
                InvalidateVulkanBindlessPipelines();
            }
            return true;
        }

        private void RetireVulkanBindlessTexture(GpuTextureHandle handle)
        {
            if (!handle.IsValid || !_vkBindlessSlotByHandle.Remove(handle, out uint slot))
            {
                return;
            }

            if (slot < (uint)_vkBindlessSlots.Count)
            {
                _vkBindlessSlots[(int)slot] = _fallbackWhiteTex.Image;
            }
            _vkBindlessRetiredSlots.Enqueue((slot, _renderCallSeq));
            _vkBindlessLastBoundCount = -1;
            _vkBindlessMutationVersion++;
        }

        private StaticVulkanMdiCacheKey BuildStaticVulkanMdiCacheKey(
            SceneFrameContext frameCtx,
            int drawListCount,
            bool useBindless,
            bool allowInstancing,
            int listKind)
        {
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            var hash = new HashCode();
            hash.Add(BitConverter.SingleToInt32Bits(ResolveFallbackHdrpExposureScale(frameCtx)));
            hash.Add(frameCtx.HasHdrpLitLightTiles);
            hash.Add((frameCtx.ResolvedHdrpFrameSettings ?? frameCtx.SceneLighting?.Environment?.HdrpSettings)?.LightLayers ?? false);
            hash.Add(frameCtx.ResolvedUrpSettings?.LightLayers ?? false);
            if (mainInfo != null)
            {
                hash.Add(mainInfo.OcclusionMaskChannel);
                hash.Add(mainInfo.OcclusionProbeChannels);
                hash.Add(mainInfo.IsSubtractive);
                hash.Add(mainInfo.CullingMask);
                hash.Add(mainInfo.RenderingLayerMask);
            }
            return new StaticVulkanMdiCacheKey(
                UnifiedCacheVersion: _unifiedCacheVersion,
                DrawListRevision: _unifiedCacheDrawListRevision,
                ResourceRevision: _shadowResourceRevision,
                EnvironmentResourceRevision: _environmentResourceRevision,
                BindlessMutationVersion: _vkBindlessMutationVersion,
                ListKind: listKind,
                UseBindless: useBindless,
                AllowInstancing: allowInstancing,
                ShadowActive: frameCtx.ShadowActive,
                UseBuiltInStandard: frameCtx.UseBuiltInStandard,
                HdrpLitContactShadows: frameCtx.HdrpLitContactShadows,
                HdrpLitSsr: frameCtx.HdrpLitSsr,
                IsHdrpScene: frameCtx.IsHdrpScene,
                ActiveFogMode: frameCtx.ActiveFogMode,
                DefaultSpecCubeId: frameCtx.DefaultSpecCube.Image.Id,
                DefaultSpecCubeHdrFallback: frameCtx.DefaultSpecCubeHdrFallback,
                DefaultSpecCubeHdrLinear: frameCtx.DefaultSpecCubeHdrLinear,
                HdrpSceneReflectionId: frameCtx.HdrpSceneReflection.Image.Id,
                HdrpSceneReflectionParams: frameCtx.HdrpSceneReflectionParams,
                ReflectionProbeCount: _reflectionProbes.Count,
                LightmapCount: _lightmaps.Count,
                MainLightHash: hash.ToHashCode(),
                DrawListCount: drawListCount);
        }

        private void ReleaseStaticVulkanMdiBuffers()
        {
            ReleaseBuffer(_vkStaticMdiStdBuffer);
            ReleaseBuffer(_vkStaticMdiExtBuffer);
            if (_vkStaticMdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkStaticMdiIndirectBuffer);
            }
            _vkStaticMdiStdBuffer = default;
            _vkStaticMdiExtBuffer = default;
            _vkStaticMdiIndirectBuffer = default;
            _vkStaticMdiRuns.Clear();
            _vkStaticMdiValid = false;
            _vkStaticMdiKey = default;
        }

        private void ReleaseStaticVulkanCullMdiBuffers()
        {
            ReleaseBuffer(_vkStaticCullStdBuffer);
            ReleaseBuffer(_vkStaticCullExtBuffer);
            ReleaseBuffer(_vkStaticCullTemplateBuffer);
            _vkStaticCullStdBuffer = default;
            _vkStaticCullExtBuffer = default;
            _vkStaticCullTemplateBuffer = default;
            _vkStaticCullMdiRuns.Clear();
            _vkStaticCullMdiValid = false;
            _vkStaticCullMdiKey = default;
        }

        private void CommitStaticVulkanMdiSnapshot(
            in StaticVulkanMdiCacheKey key,
            int stdDrawCount,
            int extDrawCount,
            int cmdCount,
            int chunkCount,
            ReadOnlySpan<int> chunkItemIndices,
            ReadOnlySpan<int> chunkBatchCounts,
            ReadOnlySpan<int> chunkMdiCmdOffsets,
            ReadOnlySpan<int> chunkMdiCmdCounts,
            ReadOnlySpan<byte> chunkFlags,
            ReadOnlySpan<DrawContext> chunkDrawContexts,
            ReadOnlySpan<DrawMatrixCache> chunkMatrixCaches)
        {
            ReleaseStaticVulkanMdiBuffers();
            if (cmdCount <= 0 || (stdDrawCount <= 0 && extDrawCount <= 0))
            {
                return;
            }
            if (stdDrawCount > 0)
            {
                _vkStaticMdiStdBuffer = _device.CreateBuffer(
                    MemoryMarshal.AsBytes(_cpuFallbackMdiDraws.AsSpan(0, stdDrawCount)),
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: false,
                    structureStride: FallbackMdiDrawData.SizeInBytes);
            }
            if (extDrawCount > 0)
            {
                _vkStaticMdiExtBuffer = _device.CreateBuffer(
                    MemoryMarshal.AsBytes(_cpuFallbackMdiExtendedDraws.AsSpan(0, extDrawCount)),
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: false,
                    structureStride: FallbackMdiExtendedDrawData.SizeInBytes);
            }
            _vkStaticMdiIndirectBuffer = _device.CreateIndirectArgumentsBuffer(cmdCount);
            _device.UpdateIndirectArgumentsBuffer(_vkStaticMdiIndirectBuffer, _cpuMdiCommands.AsSpan(0, cmdCount * 5));
            for (int k = 0; k < chunkCount; k++)
            {
                byte f = chunkFlags[k];
                if ((f & (ChunkFlagFallback | ChunkFlagVulkanMdi)) == (ChunkFlagFallback | ChunkFlagVulkanMdi)
                    && (f & ChunkFlagSkipped) == 0)
                {
                    _vkStaticMdiRuns.Add(new StaticVulkanMdiRun(
                        FirstItemIndex: chunkItemIndices[k],
                        BatchCount: chunkBatchCounts[k],
                        CmdOffset: chunkMdiCmdOffsets[k],
                        CmdCount: chunkMdiCmdCounts[k],
                        IsBindless: (f & ChunkFlagVulkanBindless) != 0,
                        IsExtended: (f & ChunkFlagVulkanMdiExtended) != 0,
                        IsMirrored: chunkMatrixCaches[k].IsMirrored,
                        DrawCtx: chunkDrawContexts[k]));
                }
            }
            _vkStaticMdiKey = key;
            _vkStaticMdiValid = _vkStaticMdiRuns.Count > 0;
        }

        private void CommitStaticVulkanCullMdiSnapshot(
            in StaticVulkanMdiCacheKey key,
            int stdDrawCount,
            int extDrawCount,
            int instanceCount,
            int batchCount)
        {
            ReleaseStaticVulkanCullMdiBuffers();
            if (instanceCount <= 0 || (stdDrawCount <= 0 && extDrawCount <= 0))
            {
                return;
            }
            if (stdDrawCount > 0)
            {
                _vkStaticCullStdBuffer = _device.CreateBuffer(
                    MemoryMarshal.AsBytes(_cpuFallbackMdiDraws.AsSpan(0, stdDrawCount)),
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: false,
                    structureStride: FallbackMdiDrawData.SizeInBytes);
            }
            if (extDrawCount > 0)
            {
                _vkStaticCullExtBuffer = _device.CreateBuffer(
                    MemoryMarshal.AsBytes(_cpuFallbackMdiExtendedDraws.AsSpan(0, extDrawCount)),
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: false,
                    structureStride: FallbackMdiExtendedDrawData.SizeInBytes);
            }
            _vkStaticCullTemplateBuffer = _device.CreateBuffer(
                MemoryMarshal.AsBytes(_cpuGpuCullMdiTemplates.AsSpan(0, instanceCount * 5)),
                PreviewBufferKind.StructuredShaderResource,
                mutable: false,
                structureStride: sizeof(uint));
            for (int b = 0; b < batchCount; b++)
            {
                ref readonly var rec = ref _cpuBatchRecords[b];
                if (!rec.Skipped && rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                {
                    _vkStaticCullMdiRuns.Add(new StaticVulkanCullMdiRun(
                        FirstItemIndex: rec.FirstItemIndex,
                        BatchCount: rec.BatchCount,
                        MdiInstanceStart: rec.MdiInstanceStart,
                        MdiOutCmdBase: rec.MdiOutCmdBase,
                        MdiGroupCounterSlot: rec.MdiGroupCounterSlot,
                        IsBindless: rec.MdiBindless,
                        IsExtended: rec.MdiExtended,
                        IsMirrored: rec.IsMirrored,
                        DrawCtx: rec.DrawCtx));
                }
            }
            _vkStaticCullMdiKey = key;
            _vkStaticCullMdiValid = _vkStaticCullMdiRuns.Count > 0;
        }

        private void SeedVulkanBindlessDefaultTextures()
        {
            EnsureFallbackPbrResources();
            if (_vkBindlessSlots.Count == 0)
            {
                _ = TryRegisterVulkanBindlessTexture(_fallbackWhiteTex.Image, out _);
                _ = TryRegisterVulkanBindlessTexture(_fallbackNormalTex.Image, out _);
                _ = TryRegisterVulkanBindlessTexture(_fallbackDirLightmapTex.Image, out _);
            }
        }

        private void InvalidateVulkanBindlessPipelines()
        {
            foreach (var handle in _vkFallbackMdiBindlessPipelines.Values)
            {
                if (handle.IsValid)
                {
                    _device.DestroyGraphicsPipeline(handle);
                }
            }
            _vkFallbackMdiBindlessPipelines.Clear();
            _vkBindlessPipelineCapacity = 0;
        }

        private void BindVulkanBindlessTextureTable()
        {
            int count = _vkBindlessSlots.Count;
            if (count == 0)
            {
                return;
            }

            if (_device.Capabilities.SupportsPartiallyBoundDescriptors)
            {
                _device.SetTextures(
                    ShaderPreviewProgramKind.Pixel,
                    VulkanBindlessSet1Slot0,
                    CollectionsMarshal.AsSpan(_vkBindlessSlots));
                _vkBindlessLastBoundCount = count;
                _vkBindlessLastBoundSeq = _renderCallSeq;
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
            _device.SetTextures(
                ShaderPreviewProgramKind.Pixel,
                VulkanBindlessSet1Slot0,
                _vkBindlessBindScratch.AsSpan(0, fullCap));
            _vkBindlessLastBoundCount = count;
            _vkBindlessLastBoundSeq = _renderCallSeq;
        }

        private GpuGraphicsPipelineHandle GetVulkanFallbackMdiPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            bool bindless,
            bool extended,
            ShaderPreviewStencil? stencil,
            PbrPass pass,
            bool ssr)
        {
            var cache = bindless ? _vkFallbackMdiBindlessPipelines : _vkFallbackMdiNonBindlessPipelines;
            if (bindless && _vkBindlessPipelineCapacity < _vkBindlessSlots.Count)
            {
                InvalidateVulkanBindlessPipelines();
            }

            var key = new VulkanMdiPipelineKey(stateKey, frontCounterClockwise, vertexLayout, pass, ssr, extended, stencil);
            if (cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var targetProfile = _device is VulkanPreviewDevice vkProfile
                ? vkProfile.ShaderTargetProfile
                : throw new NotSupportedException($"Pretranslated Vulkan MDI pipelines require Vulkan target profile ({_device.BackendName}).");
            var layoutMode = extended ? FallbackMdiLayoutMode.Extended : FallbackMdiLayoutMode.Standard;

            if (!_vkFallbackMdiVsSpirV.TryGetValue(extended, out var vsSpirV))
            {
                var vsBytes = SceneRendererBuiltinShaders.FallbackPbrVs;
                var vsProg = DxbcProgramCache.GetOrParse(ShaderArtifactShareHub.Default, vsBytes, GetShaderContentDigest(vsBytes));
                vsSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    vsProg, targetProfile, bindless: false, layoutMode);
                _vkFallbackMdiVsSpirV.Add(extended, vsSpirV);
            }
            var fragment = GetPbrFragment(pass);
            if (!_vkFallbackMdiPsSpirV.TryGetValue((pass, bindless, extended), out var psSpirV))
            {
                var psProg = DxbcProgramCache.GetOrParse(
                    ShaderArtifactShareHub.Default,
                    fragment.Bytecode,
                    GetShaderContentDigest(fragment.Bytecode));
                psSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    psProg, targetProfile, bindless, layoutMode);
                _vkFallbackMdiPsSpirV.Add((pass, bindless, extended), psSpirV);
            }
            int runtimeTexCount = 0;
            if (bindless)
            {
                if (_vkBindlessPipelineCapacity == 0)
                {
                    int minNeeded = Math.Max(64, _vkBindlessSlots.Count);
                    int rounded = (int)BitOperations.RoundUpToPowerOf2((uint)minNeeded);
                    _vkBindlessPipelineCapacity = Math.Min(_device.Capabilities.MaxBindlessTextures, Math.Max(_vkBindlessSlots.Count, Math.Max(256, rounded)));
                }
                runtimeTexCount = _vkBindlessPipelineCapacity;
            }

            var state = BuildFallbackPbrState(stateKey, stencil);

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

            var pipeline = _device.CreatePretranslatedGraphicsPipeline(desc, vsSpirV, psSpirV, runtimeTexCount);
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

        private unsafe int UploadVulkanMdiExtendedDrawDataArena(ReadOnlySpan<FallbackMdiExtendedDrawData> draws)
        {
            BeginVulkanMdiArenaFrame();
            int count = draws.Length;
            if (count <= 0)
            {
                return 0;
            }

            int desiredMinCap = checked(count * VulkanMdiArenaRingMultiplier);
            bool needNewBuffer = !_vkMdiExtendedDrawDataBuffer.IsValid || desiredMinCap > _vkMdiExtDrawCapacity;
            if (needNewBuffer)
            {
                int newCap = GrowCapacity(_vkMdiExtDrawCapacity, desiredMinCap, 256 * VulkanMdiArenaRingMultiplier);
                ReleaseBuffer(_vkMdiExtendedDrawDataBuffer);
                int byteCount = checked(newCap * FallbackMdiExtendedDrawData.SizeInBytes);
                byte[] zeros = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    zeros.AsSpan(0, byteCount).Clear();
                    _vkMdiExtendedDrawDataBuffer = _device.CreateBuffer(
                        zeros.AsSpan(0, byteCount),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: true,
                        structureStride: FallbackMdiExtendedDrawData.SizeInBytes);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(zeros);
                }
                _vkMdiExtDrawCapacity = newCap;
                _vkMdiExtDrawCursor = 0;
            }

            bool noOverwrite = _vkMdiExtDrawCursor > 0 && _vkMdiExtDrawCursor + count <= _vkMdiExtDrawCapacity;
            if (!noOverwrite)
            {
                _vkMdiExtDrawCursor = 0;
            }

            int baseIdx = _vkMdiExtDrawCursor;
            nint mapped = _device.MapDynamicBuffer(_vkMdiExtendedDrawDataBuffer, noOverwrite);
            try
            {
                var dst = new Span<FallbackMdiExtendedDrawData>((FallbackMdiExtendedDrawData*)mapped + baseIdx, count);
                draws.CopyTo(dst);
            }
            finally
            {
                _device.UnmapDynamicBuffer(_vkMdiExtendedDrawDataBuffer);
            }
            _vkMdiExtDrawCursor = baseIdx + count;
            return baseIdx;
        }

        private int UploadVulkanMdiCommandsArena(ReadOnlySpan<uint> commandWords)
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
                    _device.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
                }
                _vkMdiIndirectBuffer = _device.CreateIndirectArgumentsBuffer(newCap);
                _vkMdiCmdCapacity = newCap;
                _vkMdiCmdCursor = 0;
            }

            bool noOverwrite = _vkMdiCmdCursor > 0 && _vkMdiCmdCursor + cmdCount <= _vkMdiCmdCapacity;
            if (!noOverwrite)
            {
                _vkMdiCmdCursor = 0;
            }

            int baseCmd = _vkMdiCmdCursor;
            _device.UpdateIndirectArgumentsBufferRange(_vkMdiIndirectBuffer, baseCmd, commandWords, noOverwrite);
            _vkMdiCmdCursor = baseCmd + cmdCount;
            return baseCmd;
        }

        private const FallbackSurfaceFlags ExtendedMdiFlags =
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
            || (material.StaticFlags & ExtendedMdiFlags) != 0
            || material.DetailAlbedoMap.Image.IsValid
            || material.DetailNormalMap.Image.IsValid
            || material.HeightMap.Image.IsValid;

        private GpuSamplerHandle ResolveEffectiveFallbackSampler(GpuSamplerHandle handle, GpuSamplerHandle baseFallback) =>
            handle.IsValid ? handle : baseFallback;

        private bool SameFallbackMaterialSamplers(FallbackSceneMaterial firstMat, FallbackSceneMaterial candMat)
        {
            var fb0 = ResolveEffectiveFallbackSampler(firstMat.MaterialSampler, _fallbackLinearWrapSampler);
            var fb1 = ResolveEffectiveFallbackSampler(candMat.MaterialSampler, _fallbackLinearWrapSampler);
            return fb0 == fb1
                && ResolveEffectiveFallbackSampler(firstMat.NormalSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.NormalSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.MaskSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.MaskSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.EmissionSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.EmissionSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.DetailAlbedoSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.DetailAlbedoSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.DetailNormalSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.DetailNormalSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.HeightSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.HeightSampler, fb1);
        }

        private bool TryBuildFallbackMdiDrawData(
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

            if (!TryRegisterVulkanBindlessTexture(baseTex, out data.BaseMapIdx)
                || !TryRegisterVulkanBindlessTexture(normTex, out data.NormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(maskTex, out data.MaskMapIdx)
                || !TryRegisterVulkanBindlessTexture(emisTex, out data.EmissionMapIdx)
                || !TryRegisterVulkanBindlessTexture(lmColorTex, out data.LightmapIdx)
                || !TryRegisterVulkanBindlessTexture(lmDirTex, out data.LightmapDirIdx)
                || !TryRegisterVulkanBindlessTexture(lmShadowTex, out data.ShadowMaskIdx))
            {
                return false;
            }
            return true;
        }

        private bool TryBuildFallbackMdiExtendedDrawData(
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool isMirrored,
            bool bindless,
            out FallbackMdiExtendedDrawData data)
        {
            data = new FallbackMdiExtendedDrawData
            {
                ObjectCb = BuildFallbackObjectCb(in draw, material, frameCtx, in drawCtx, isMirrored),
                ExtendedCb = material.OwnsExtendedCbBuffer ? material.ExtendedCb : FallbackExtendedCb.CreateDefault()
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
            var detailAlbedoTex = material.DetailAlbedoMap.Image.IsValid ? material.DetailAlbedoMap.Image : _fallbackWhiteTex.Image;
            var detailNormalTex = material.DetailNormalMap.Image.IsValid ? material.DetailNormalMap.Image : _fallbackNormalTex.Image;
            var heightTex = material.HeightMap.Image.IsValid ? material.HeightMap.Image : _fallbackWhiteTex.Image;

            if (!TryRegisterVulkanBindlessTexture(baseTex, out data.BaseMapIdx)
                || !TryRegisterVulkanBindlessTexture(normTex, out data.NormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(maskTex, out data.MaskMapIdx)
                || !TryRegisterVulkanBindlessTexture(emisTex, out data.EmissionMapIdx)
                || !TryRegisterVulkanBindlessTexture(lmColorTex, out data.LightmapIdx)
                || !TryRegisterVulkanBindlessTexture(lmDirTex, out data.LightmapDirIdx)
                || !TryRegisterVulkanBindlessTexture(lmShadowTex, out data.ShadowMaskIdx)
                || !TryRegisterVulkanBindlessTexture(detailAlbedoTex, out data.DetailAlbedoMapIdx)
                || !TryRegisterVulkanBindlessTexture(detailNormalTex, out data.DetailNormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(heightTex, out data.HeightMapIdx))
            {
                return false;
            }
            return true;
        }

        private bool CanMergeFallbackMdiDraw(
            in Scene3DShaderDraw first,
            FallbackSceneMaterial firstMat,
            bool firstIsExtended,
            in SceneMesh firstMesh,
            PreviewVertexLayoutKind firstLayout,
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
            if (RequiresExtendedFallbackBinding(candMat) != firstIsExtended)
            {
                return false;
            }
            if (!ReferenceEquals(candMat.HdrpLit, firstMat.HdrpLit))
                return false;
            if (candMat.PipelineStateKey != firstMat.PipelineStateKey
                || candMat.Data.Stencil != firstMat.Data.Stencil
                || candMat.Transparent != firstMat.Transparent
                || UsesHdrpLit(frameCtx, candMat) != UsesHdrpLit(frameCtx, firstMat))
            {
                return false;
            }
            if (!SameFallbackMaterialSamplers(firstMat, candMat))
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
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw firstDraw,
            FallbackSceneMaterial firstMat,
            in SceneMesh firstMesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            bool isMirrored,
            bool bindless,
            bool extended,
            GpuIndirectBufferHandle indirectBuffer,
            int indirectCmdOffset,
            int drawCount,
            int itemCount,
            GpuComputeBufferHandle countBuffer,
            int countWordOffset,
            ref PassBindState bindState,
            ref bool vkBindlessBound,
            GpuBufferHandle drawDataBufferOverride = default)
        {
            EnsureFallbackPbrResources();

            var layout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, firstMat, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !firstMat.Transparent && pass != PbrPass.Standard;
            var stencil = firstMat.Data.Stencil;
            byte stencilRef = stencil?.Reference ?? 0;
            var pipeline = GetVulkanFallbackMdiPipeline(
                firstMat.PipelineStateKey,
                frontCounterClockwise: !isMirrored,
                layout,
                bindless,
                extended,
                stencil,
                pass,
                ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr) with
                {
                    StencilReference = stencilRef
                });
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometryZeroIndexOffset(in firstMesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            var matSampler = ResolveEffectiveFallbackSampler(firstMat.MaterialSampler, _fallbackLinearWrapSampler);
            var normSampler = ResolveEffectiveFallbackSampler(firstMat.NormalSampler, matSampler);
            var maskSampler = ResolveEffectiveFallbackSampler(firstMat.MaskSampler, matSampler);
            var emisSampler = ResolveEffectiveFallbackSampler(firstMat.EmissionSampler, matSampler);
            var detailAlbedoSampler = ResolveEffectiveFallbackSampler(firstMat.DetailAlbedoSampler, matSampler);
            var detailNormalSampler = ResolveEffectiveFallbackSampler(firstMat.DetailNormalSampler, matSampler);
            var heightSampler = ResolveEffectiveFallbackSampler(firstMat.HeightSampler, matSampler);

            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                if (!extended && _fallbackDefaultExtendedCb.IsValid)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackExtendedCb.Slot, _fallbackDefaultExtendedCb);
                }
                BindHdrpLitTexture(frameCtx, firstMat);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = default;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
                bindState.LastSpecCube1Image = default;
            }
            else if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalSamplerSlot, normSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskSamplerSlot, maskSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionSamplerSlot, emisSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoSamplerSlot, detailAlbedoSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalSamplerSlot, detailNormalSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightSamplerSlot, heightSampler);
            bindState.LastFallbackSampler = matSampler;

            var specImg = firstDrawCtx.SpecCube.Image.IsValid ? firstDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, firstMat, in firstDrawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }
            if (firstMat.HdrpLit is { } lit) BindHdrpLitMaterial(frameCtx, lit);

            var drawDataBuffer = drawDataBufferOverride.IsValid
                ? drawDataBufferOverride
                : (extended ? _vkMdiExtendedDrawDataBuffer : _vkMdiDrawDataBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot, drawDataBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot, drawDataBuffer);

            if (bindless)
            {
                if (!vkBindlessBound
                    || _vkBindlessLastBoundCount != _vkBindlessSlots.Count
                    || _vkBindlessLastBoundSeq != _renderCallSeq)
                {
                    BindVulkanBindlessTextureTable();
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
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoMapSlot,
                        extended && firstMat.DetailAlbedoMap.Image.IsValid ? firstMat.DetailAlbedoMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalMapSlot,
                        extended && firstMat.DetailNormalMap.Image.IsValid ? firstMat.DetailNormalMap.Image : _fallbackNormalTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightMapSlot,
                        extended && firstMat.HeightMap.Image.IsValid ? firstMat.HeightMap.Image : _fallbackWhiteTex.Image);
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
                _device.MultiDrawIndexedIndirectCount(
                    indirectBuffer,
                    checked(indirectCmdOffset * 20),
                    countBuffer,
                    checked(countWordOffset * sizeof(uint)),
                    drawCount);
                RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: true, commandCount: drawCount);
            }
            else
            {
                _device.MultiDrawIndexedIndirect(indirectBuffer, checked(indirectCmdOffset * 20), drawCount);
                RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: false, commandCount: drawCount);
            }
            LastFrameDrawCallCount++;
        }

        private void ResetVulkanMdiSceneBuffers()
        {
            ReleaseStaticVulkanMdiBuffers();
            ReleaseStaticVulkanCullMdiBuffers();
            if (_vkMdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
            }
            ReleaseBuffer(_vkMdiDrawDataBuffer);
            ReleaseBuffer(_vkMdiExtendedDrawDataBuffer);

            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();
            _vkBindlessRetiredSlots.Clear();
            _vkBindlessLastBoundCount = -1;
            _vkBindlessLastBoundSeq = -1;

            _vkMdiDrawDataBuffer = default;
            _vkMdiDrawCapacity = 0;
            _vkMdiDrawCursor = 0;
            _vkMdiExtendedDrawDataBuffer = default;
            _vkMdiExtDrawCapacity = 0;
            _vkMdiExtDrawCursor = 0;
            _vkMdiIndirectBuffer = default;
            _vkMdiCmdCapacity = 0;
            _vkMdiCmdCursor = 0;
            _vkMdiArenaFrameSeq = -1;
            _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
            _cpuFallbackMdiExtendedDraws = Array.Empty<FallbackMdiExtendedDrawData>();
            _cpuMdiCommands = Array.Empty<uint>();
        }

        private void DisposeVulkanMdiResources()
        {
            ReleaseStaticVulkanMdiBuffers();
            ReleaseStaticVulkanCullMdiBuffers();
            foreach (var handle in _vkFallbackMdiBindlessPipelines.Values)
            {
                if (handle.IsValid) _device.DestroyGraphicsPipeline(handle);
            }
            foreach (var handle in _vkFallbackMdiNonBindlessPipelines.Values)
            {
                if (handle.IsValid) _device.DestroyGraphicsPipeline(handle);
            }
            if (_vkMdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
            }
            ReleaseBuffer(_vkMdiDrawDataBuffer);
            ReleaseBuffer(_vkMdiExtendedDrawDataBuffer);

            _vkFallbackMdiBindlessPipelines.Clear();
            _vkFallbackMdiNonBindlessPipelines.Clear();
            _vkFallbackMdiVsSpirV.Clear();
            _vkFallbackMdiPsSpirV.Clear();
            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();
            _vkBindlessRetiredSlots.Clear();
            _vkBindlessBindScratch = Array.Empty<GpuTextureHandle>();
            _vkBindlessPipelineCapacity = 0;
            _vkBindlessLastBoundCount = -1;
            _vkBindlessLastBoundSeq = -1;

            _vkMdiDrawDataBuffer = default;
            _vkMdiDrawCapacity = 0;
            _vkMdiDrawCursor = 0;
            _vkMdiExtendedDrawDataBuffer = default;
            _vkMdiExtDrawCapacity = 0;
            _vkMdiExtDrawCursor = 0;
            _vkMdiIndirectBuffer = default;
            _vkMdiCmdCapacity = 0;
            _vkMdiCmdCursor = 0;
            _vkMdiArenaFrameSeq = -1;
            _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
            _cpuFallbackMdiExtendedDraws = Array.Empty<FallbackMdiExtendedDrawData>();
            _cpuMdiCommands = Array.Empty<uint>();
        }
    }
}

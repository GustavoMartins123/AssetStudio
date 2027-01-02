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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private D3D12PreviewDevice.ParallelDrawPacket[] _parallelScenePackets = [];
        private int[] _parallelSceneItemIndices = [];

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
                SceneVisibility.ExtractFrustumPlanes6(in viewProj, IsReversedZProjection(in renderProjection), planes);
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

        private enum GammaTransparentRunMode : byte
        {
            None = 0,
            TransparentMerge = 1,
            OpaqueMerge = 2
        }

        private static GammaTransparentRunMode ResolveGammaTransparentRunMode(SceneMaterial material, bool unifiedTransparentPass)
        {
            if (!unifiedTransparentPass || material.IsLinear)
            {
                return GammaTransparentRunMode.None;
            }
            if (!material.HasColorBlend)
            {
                return GammaTransparentRunMode.OpaqueMerge;
            }
            if (material.HasDestinationDependentBlend)
            {
                return GammaTransparentRunMode.None;
            }
            return GammaTransparentRunMode.TransparentMerge;
        }

        private void FlushGammaTransparentRun(GammaTransparentRunMode mode, GpuTextureHandle colorTarget, int width, int height)
        {
            if (mode == GammaTransparentRunMode.OpaqueMerge)
            {
                ExecuteBuiltinGammaMergePass(colorTarget, width, height);
            }
            else if (mode == GammaTransparentRunMode.TransparentMerge)
            {
                ExecuteBuiltinGammaTransparentMergePass(colorTarget, width, height);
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
                int rangeStart = range.HasValue ? range.Value.GetOffsetAndLength(list.Count).Offset : 0;
                int staticMdiListKind = 0;
                if (!unifiedTransparentPass && rangeStart == 0)
                {
                    if (ReferenceEquals(list, _opaqueLinearScratch)) staticMdiListKind = 1;
                    else if (ReferenceEquals(list, _opaqueLinearRegularScratch)) staticMdiListKind = 2;
                    else if (ReferenceEquals(list, _opaqueLinearStaticRegularScratch)) staticMdiListKind = 3;
                }
                DrawUnifiedListRingBuffered(colorTarget, span, frameCtx, rendered, unifiedTransparentPass, staticMdiListKind, token);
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

                // Built-in/URP gamma shaders in the transparent queue output sRGB; render contiguous runs into
                // _builtinGammaTarget and merge them into linear HDR _target via opaque overwrite (for unblended
                // RenderQueue > 2500 passes) or premultiplied extended sRGB-to-linear alpha blending. Destination-
                // dependent blends (e.g. multiplicative) render directly against _target.
                var gammaRunMode = ResolveGammaTransparentRunMode(material, unifiedTransparentPass);
                if (gammaRunMode != GammaTransparentRunMode.None)
                {
                    EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                    var savedOpaqueCopy = _opaqueCopy;
                    bool preparedGammaOpaqueCopy = false;
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    var gammaBindState = default(PassBindState);
                    gammaBindState.LastLightmapIndex = int.MinValue;
                    gammaBindState.LastFallbackMaterialKey = int.MinValue;
                    bool useOverlayBlend = gammaRunMode == GammaTransparentRunMode.TransparentMerge;

                    int runEnd = i;
                    try
                    {
                        while (runEnd < span.Length)
                        {
                            token.ThrowIfCancellationRequested();
                            var runItem = span[runEnd];
                            if (runItem.IsFallbackPbr)
                            {
                                break;
                            }
                            var runMat = GetMaterialByKey(runItem.MaterialKey);
                            if (ResolveGammaTransparentRunMode(runMat, unifiedTransparentPass) != gammaRunMode)
                            {
                                break;
                            }
                            if (runMat.HasCameraTextures && !preparedGammaOpaqueCopy && savedOpaqueCopy.Image.IsValid)
                            {
                                _opaqueCopy = PrepareBuiltinGammaOpaqueCopy(frameCtx.Width, frameCtx.Height, out bool ranCopy);
                                preparedGammaOpaqueCopy = true;
                                if (ranCopy)
                                {
                                    gammaBindState = default;
                                    gammaBindState.LastLightmapIndex = int.MinValue;
                                    gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                }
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
                                        useOverlayTransparentBlend: useOverlayBlend,
                                        rebindPerDrawCbSlot,
                                        drawSeq: runDrawSeq);
                                    runDrawn = true;
                                }
                                catch (Exception ex) when (IsRecoverablePassException(ex))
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
                                if (runMat.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                                    && runMat.HasAnyForwardAddPass
                                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } gammaAddLights)
                                {
                                    DrawBuiltInForwardAddPasses(_builtinGammaTarget, runMat, in runItem, in runMesh, ref runMatrixCache, ref gammaBindState, frameCtx, gammaAddLights, rebindPerDrawCbSlot, transparentAlphaAdd: true);
                                }
                                rendered.Add(runItem.ItemIndex);
                            }
                            runEnd++;
                        }
                    }
                    finally
                    {
                        _opaqueCopy = savedOpaqueCopy;
                    }

                    FlushGammaTransparentRun(gammaRunMode, colorTarget, frameCtx.Width, frameCtx.Height);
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
                            catch (Exception ex) when (IsRecoverablePassException(ex))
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

                        if (batchDrawn && material.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                            && material.HasAnyForwardAddPass
                            && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } batchAddLights)
                        {
                            DrawBuiltInForwardAddBatch(colorTarget, material, span, i, batchCount, isMirrored, in mesh, ref bindState, frameCtx, batchAddLights, rebindPerDrawCbSlot, transparentAlphaAdd: false);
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
                    catch (Exception ex) when (IsRecoverablePassException(ex))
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

                if (drawn && material.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                    && material.HasAnyForwardAddPass
                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                {
                    DrawBuiltInForwardAddPasses(colorTarget, material, in item, in mesh, ref matrixCache, ref bindState, frameCtx, addLights, rebindPerDrawCbSlot, transparentAlphaAdd: unifiedTransparentPass);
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
            int staticMdiListKind,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing && !unifiedTransparentPass;
            bool hasFallbackDraws = !_unifiedCacheValid || _unifiedCacheAnyFallbackDraw;
            bool useRealMdi = UsesMultiDrawIndirect;
            bool useFallbackMdi = hasFallbackDraws && UsesFallbackMdi;
            bool useD3D12FallbackMdi = useFallbackMdi && UsesD3D12RootConstantMdi;
            bool useVulkanBindless = useFallbackMdi
                && (unifiedTransparentPass || !(frameCtx.InstanceByMaterial && !frameCtx.MultiplePbrMeshes))
                && UsesBindlessMdi;
            bool hasHdrpDynamicProbes = frameCtx.HasHdrpLitDraws && _reflectionProbes.Count > 0;
            bool useStaticMdiCache = useFallbackMdi && !unifiedTransparentPass && staticMdiListKind != 0 && !hasHdrpDynamicProbes;
            bool hasBuiltInAddLights = frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 };
            bool vkBindlessBound = false;
            bool bindlessSeeded = false;
            int fbSliceAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<FallbackObjectCb>());
            int frameCbHeadroomBytes = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>()) * 4;
            int chunkRingBudget = Math.Max(CbRingMaxSliceBytes, _cbRingCapacity - frameCbHeadroomBytes);
            int totalCount = span.Length;
            int cursor = 0;
            StaticVulkanMdiCacheKey staticMdiKey = default;
            bool staticMdiHit = false;
            int nextStaticMdiRun = 0;
            if (useStaticMdiCache && totalCount > 0)
            {
                staticMdiKey = BuildStaticVulkanMdiCacheKey(frameCtx, totalCount, useVulkanBindless, allowInstancing, staticMdiListKind);
                if (_vkStaticMdiValid && _vkStaticMdiKey == staticMdiKey)
                {
                    staticMdiHit = TrySyncPersistentMdiSceneBuffers(span, frameCtx, isCullCache: false);
                }
            }
            int staticChunkIndex = 0;
            var activeGammaRunMode = GammaTransparentRunMode.None;
            var gammaBindState = default(PassBindState);
            gammaBindState.LastLightmapIndex = int.MinValue;
            gammaBindState.LastFallbackMaterialKey = int.MinValue;
            var addLightsForPass = frameCtx.SceneLighting?.AdditionalLights;
            _deferredForwardAddScratch.Clear();
            try
            {
            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();

                // Check if starting a contiguous gamma run in the transparent queue (renders into _builtinGammaTarget + merge).
                var chunkGammaRunMode = GammaTransparentRunMode.None;
                if (unifiedTransparentPass && !span[cursor].IsFallbackPbr)
                {
                    var firstMat = GetMaterialByKey(span[cursor].MaterialKey);
                    chunkGammaRunMode = ResolveGammaTransparentRunMode(firstMat, unifiedTransparentPass);
                }

                if (activeGammaRunMode != GammaTransparentRunMode.None && activeGammaRunMode != chunkGammaRunMode)
                {
                    FlushGammaTransparentRun(activeGammaRunMode, colorTarget, frameCtx.Width, frameCtx.Height);
                    activeGammaRunMode = GammaTransparentRunMode.None;
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    vkBindlessBound = false;
                    _vkBindlessLastBoundSeq = -1;
                }

                bool isGammaRun = chunkGammaRunMode != GammaTransparentRunMode.None;
                int chunkCount = 0;
                int chunkNeededBytes = 0;
                int chunkMdiDrawCount = 0;
                int chunkMdiExtDrawCount = 0;
                int chunkMdiCmdCount = 0;
                int chunkD3d12FallbackCmdCount = 0;
                int chunkStaticRunCursor = nextStaticMdiRun;
                while (cursor < totalCount)
                {
                    EnsureChunkCapacity(chunkCount + 1);
                    ref readonly var item = ref span[cursor];
                    var itemGammaRunMode = GammaTransparentRunMode.None;
                    SceneMaterial? mat = null;
                    if (!item.IsFallbackPbr)
                    {
                        mat = GetMaterialByKey(item.MaterialKey);
                        itemGammaRunMode = ResolveGammaTransparentRunMode(mat, unifiedTransparentPass);
                    }
                    if (itemGammaRunMode != chunkGammaRunMode)
                    {
                        break;
                    }

                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    bool isVulkanMdiBatch = false;
                    bool isVulkanBindlessBatch = false;
                    bool isVulkanMdiExtendedBatch = false;
                    bool isVulkanMdiStaticBatch = false;
                    int mdiCmdOffsetLocal = 0;
                    int mdiCmdCountLocal = 0;
                    int mdiDrawBaseLocal = 0;
                    int itemBytes;
                    var drawCtx = default(DrawContext);

                    if (staticMdiHit
                        && nextStaticMdiRun < _vkStaticMdiRuns.Count
                        && _vkStaticMdiRuns[nextStaticMdiRun].FirstItemIndex == cursor)
                    {
                        var cachedRun = _vkStaticMdiRuns[nextStaticMdiRun++];
                        if (cachedRun.IsBindless && !bindlessSeeded)
                        {
                            SeedVulkanBindlessDefaultTextures();
                            bindlessSeeded = true;
                        }
                        batchCount = cachedRun.BatchCount;
                        isVulkanMdiBatch = true;
                        isVulkanBindlessBatch = cachedRun.IsBindless;
                        isVulkanMdiExtendedBatch = cachedRun.IsExtended;
                        isVulkanMdiStaticBatch = true;
                        mdiCmdOffsetLocal = cachedRun.CmdOffset;
                        mdiCmdCountLocal = cachedRun.CmdCount;
                        drawCtx = cachedRun.DrawCtx;
                        itemBytes = 0;
                        isMirrored = cachedRun.IsMirrored;
                    }
                    else if (item.IsFallbackPbr)
                    {
                        if (useVulkanBindless && !bindlessSeeded)
                        {
                            SeedVulkanBindlessDefaultTextures();
                            bindlessSeeded = true;
                        }
                        ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                        var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                        ref readonly var firstMesh = ref GetMeshByKey(item.MeshKey);
                        bool preferInstancingForBatch = !unifiedTransparentPass && frameCtx.InstanceByMaterial && !frameCtx.MultiplePbrMeshes;
                        if (useFallbackMdi && !preferInstancingForBatch && CanUseFallbackMdiForMaterial(frameCtx, fbMat))
                        {
                            var firstLayout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                            var firstSpecImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
                            int firstLmIdx = drawCtx.Lightmap?.Index ?? -1;
                            uint deviceMaxMdi = _device.Capabilities.MaxMultiDrawIndirectCount;
                            int maxMdi = deviceMaxMdi > 0u ? (int)Math.Min(deviceMaxMdi, (uint)int.MaxValue) : totalCount;

                            bool tryBindless = useVulkanBindless;
                            bool firstIsExtended = RequiresExtendedFallbackBinding(fbMat);
                            int savedMdiDraws = firstIsExtended ? chunkMdiExtDrawCount : chunkMdiDrawCount;
                            int savedMdiCmds = useD3D12FallbackMdi ? chunkD3d12FallbackCmdCount : chunkMdiCmdCount;
                            bool builtFirst;
                            if (firstIsExtended)
                            {
                                builtFirst = TryBuildFallbackMdiExtendedDrawData(in item, fbMat, frameCtx, in drawCtx, isMirrored, tryBindless, out var firstExtData);
                                if (builtFirst)
                                {
                                    EnsureArrayCapacity(ref _cpuFallbackMdiExtendedDraws, chunkMdiExtDrawCount + 1, 128);
                                    _cpuFallbackMdiExtendedDraws[chunkMdiExtDrawCount] = firstExtData;
                                }
                            }
                            else
                            {
                                builtFirst = TryBuildFallbackMdiDrawData(in item, fbMat, frameCtx, in drawCtx, isMirrored, tryBindless, out var firstMdiData);
                                if (builtFirst)
                                {
                                    EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                    _cpuFallbackMdiDraws[chunkMdiDrawCount] = firstMdiData;
                                }
                            }
                            if (builtFirst)
                            {
                                uint firstDrawSlot = checked((uint)(firstIsExtended ? chunkMdiExtDrawCount : chunkMdiDrawCount));
                                if (useD3D12FallbackMdi)
                                {
                                    const int s6 = D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
                                    EnsureArrayCapacity(ref _cpuD3d12MdiCommands, (chunkD3d12FallbackCmdCount + 1) * s6, 1536);
                                    int cmdW0 = chunkD3d12FallbackCmdCount * s6;
                                    _cpuD3d12MdiCommands[cmdW0] = firstDrawSlot;
                                    _cpuD3d12MdiCommands[cmdW0 + 1] = checked((uint)firstMesh.Count);
                                    _cpuD3d12MdiCommands[cmdW0 + 2] = 1u;
                                    _cpuD3d12MdiCommands[cmdW0 + 3] = checked((uint)firstMesh.StartIndex);
                                    _cpuD3d12MdiCommands[cmdW0 + 4] = 0u;
                                    _cpuD3d12MdiCommands[cmdW0 + 5] = 0u;
                                    chunkD3d12FallbackCmdCount++;
                                }
                                else
                                {
                                    // PBR batches append and patch instance counts and draw-data bases in place.
                                    _residentVulkanCommands = default;
                                    EnsureArrayCapacity(ref _cpuMdiCommands, (chunkMdiCmdCount + 1) * 5, 1280);
                                    int cmdW0 = chunkMdiCmdCount * 5;
                                    _cpuMdiCommands[cmdW0] = checked((uint)firstMesh.Count);
                                    _cpuMdiCommands[cmdW0 + 1] = 1u;
                                    _cpuMdiCommands[cmdW0 + 2] = checked((uint)firstMesh.StartIndex);
                                    _cpuMdiCommands[cmdW0 + 3] = 0u;
                                    _cpuMdiCommands[cmdW0 + 4] = firstDrawSlot;
                                    chunkMdiCmdCount++;
                                }
                                if (firstIsExtended) chunkMdiExtDrawCount++;
                                else chunkMdiDrawCount++;

                                while (cursor + batchCount < totalCount && batchCount < maxMdi)
                                {
                                    ref readonly var cand = ref span[cursor + batchCount];
                                    if (!CanMergeFallbackMdiDraw(in item, fbMat, firstIsExtended, in firstMesh, firstLayout, firstSpecImg, in drawCtx, firstLmIdx, isMirrored,
                                        in cand, frameCtx, tryBindless, out var candMat, out var candDrawCtx))
                                    {
                                        break;
                                    }
                                    int currentDrawSlot;
                                    if (firstIsExtended)
                                    {
                                        if (!TryBuildFallbackMdiExtendedDrawData(in cand, candMat, frameCtx, in candDrawCtx, isMirrored, tryBindless, out var candExtData))
                                        {
                                            break;
                                        }
                                        EnsureArrayCapacity(ref _cpuFallbackMdiExtendedDraws, chunkMdiExtDrawCount + 1, 128);
                                        _cpuFallbackMdiExtendedDraws[chunkMdiExtDrawCount] = candExtData;
                                        currentDrawSlot = chunkMdiExtDrawCount;
                                    }
                                    else
                                    {
                                        if (!TryBuildFallbackMdiDrawData(in cand, candMat, frameCtx, in candDrawCtx, isMirrored, tryBindless, out var candMdiData))
                                        {
                                            break;
                                        }
                                        EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                        _cpuFallbackMdiDraws[chunkMdiDrawCount] = candMdiData;
                                        currentDrawSlot = chunkMdiDrawCount;
                                    }
                                    ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                    if (useD3D12FallbackMdi)
                                    {
                                        const int s6 = D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
                                        int prev6 = (chunkD3d12FallbackCmdCount - 1) * s6;
                                        if (UsesInstancedDrawing && _cpuD3d12MdiCommands[prev6 + 1] == candMesh.Count &&
                                            _cpuD3d12MdiCommands[prev6 + 3] == candMesh.StartIndex)
                                        {
                                            _cpuD3d12MdiCommands[prev6 + 2]++;
                                        }
                                        else
                                        {
                                            EnsureArrayCapacity(ref _cpuD3d12MdiCommands, (chunkD3d12FallbackCmdCount + 1) * s6, 1536);
                                            int cw = chunkD3d12FallbackCmdCount * s6;
                                            _cpuD3d12MdiCommands[cw] = checked((uint)currentDrawSlot);
                                            _cpuD3d12MdiCommands[cw + 1] = checked((uint)candMesh.Count);
                                            _cpuD3d12MdiCommands[cw + 2] = 1u;
                                            _cpuD3d12MdiCommands[cw + 3] = checked((uint)candMesh.StartIndex);
                                            _cpuD3d12MdiCommands[cw + 4] = 0u;
                                            _cpuD3d12MdiCommands[cw + 5] = 0u;
                                            chunkD3d12FallbackCmdCount++;
                                        }
                                    }
                                    else
                                    {
                                        int previous = (chunkMdiCmdCount - 1) * 5;
                                        if (UsesInstancedDrawing && _cpuMdiCommands[previous] == candMesh.Count &&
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
                                            _cpuMdiCommands[cw + 4] = checked((uint)currentDrawSlot);
                                            chunkMdiCmdCount++;
                                        }
                                    }
                                    if (firstIsExtended) chunkMdiExtDrawCount++;
                                    else chunkMdiDrawCount++;
                                    batchCount++;
                                }

                                if (batchCount >= 2)
                                {
                                    isVulkanMdiBatch = true;
                                    isVulkanBindlessBatch = tryBindless;
                                    isVulkanMdiExtendedBatch = firstIsExtended;
                                    mdiDrawBaseLocal = savedMdiDraws;
                                    mdiCmdOffsetLocal = savedMdiCmds;
                                    mdiCmdCountLocal = (useD3D12FallbackMdi ? chunkD3d12FallbackCmdCount : chunkMdiCmdCount) - savedMdiCmds;
                                }
                                else
                                {
                                    if (firstIsExtended) chunkMdiExtDrawCount = savedMdiDraws;
                                    else chunkMdiDrawCount = savedMdiDraws;
                                    if (useD3D12FallbackMdi) chunkD3d12FallbackCmdCount = savedMdiCmds;
                                    else chunkMdiCmdCount = savedMdiCmds;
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
                        var realMat = mat!;
                        ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                        bool allowRealInstancing = allowInstancing && !isGammaRun;
                        bool hasSameMatNext = allowRealInstancing
                            && cursor + 1 < totalCount
                            && !span[cursor + 1].IsFallbackPbr
                            && span[cursor + 1].MaterialKey == item.MaterialKey;
                        if (hasSameMatNext && TryGetBatchableInstancedColorInfo(realMat, out int maxBatch))
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < maxBatch
                                && CanBatchAllMaterialPasses(realMat, in item, in span[cursor + batchCount], isMirrored, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;

                            // Keep the per-mesh batches until light eligibility is known for every instance.
                            bool preservePerMeshLightSelection = realMat.Scene.PipelineKind == RenderPipelineKind.BuiltIn && realMat.HasAnyForwardAddPass && hasBuiltInAddLights;
                            if (useRealMdi && !preservePerMeshLightSelection && cursor + batchCount < totalCount && batchCount < maxBatch)
                            {
                                ref readonly var nextAfterSame = ref span[cursor + batchCount];
                                if (!nextAfterSame.IsFallbackPbr
                                    && nextAfterSame.MaterialKey == item.MaterialKey
                                    && nextAfterSame.MeshKey != item.MeshKey
                                    && CanUseMdiForInstancedRealMaterial(realMat)
                                    && CanBatchAllMaterialPasses(realMat, in item, in nextAfterSame, isMirrored, frameCtx, requireSameMesh: false))
                                {
                                    ref readonly var firstMesh = ref GetMeshByKey(item.MeshKey);
                                    var firstLayout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, realMat.Passes[0].InstancedPass!.Gpu.CanUseSplitDepth20);
                                    ref readonly var nextMesh = ref GetMeshByKey(nextAfterSame.MeshKey);
                                    var nextLayout = ResolveMeshVertexLayout(in nextMesh, depthOrShadowPass: false, realMat.Passes[0].InstancedPass!.Gpu.CanUseSplitDepth20);
                                    int maxSubRuns = (int)Math.Min(_device.Capabilities.MaxMultiDrawIndirectCount, (uint)maxBatch);
                                    if (maxSubRuns >= 2 && SameSharedGeometryBuffers(in firstMesh, in nextMesh, firstLayout, nextLayout))
                                    {
                                        int scanCount = batchCount + 1;
                                        int subRunCount = 2;
                                        int prevMeshKey = nextAfterSame.MeshKey;

                                        while (cursor + scanCount < totalCount && scanCount < maxBatch)
                                        {
                                            ref readonly var cand = ref span[cursor + scanCount];
                                            if (!CanBatchAllMaterialPasses(realMat, in item, in cand, isMirrored, frameCtx, requireSameMesh: false))
                                            {
                                                break;
                                            }
                                            ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                            var candLayout = ResolveMeshVertexLayout(in candMesh, depthOrShadowPass: false, realMat.Passes[0].InstancedPass!.Gpu.CanUseSplitDepth20);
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
                                            WriteInstancedMdiCommand(chunkMdiCmdCount, subMesh.Count, localInst - subStart, subMesh.StartIndex, subStart);
                                            chunkMdiCmdCount++;
                                        }
                                    }
                                }
                            }
                        }

                        itemBytes = 0;
                        for (int p = 0; p < realMat.Passes.Length; p++)
                        {
                            itemBytes += isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(realMat.Passes[p].InstancedPass!, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(realMat.Passes[p], includeFragment: true);
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > chunkRingBudget)
                    {
                        if (isVulkanMdiBatch)
                        {
                            if (item.IsFallbackPbr && useD3D12FallbackMdi)
                            {
                                chunkD3d12FallbackCmdCount = mdiCmdOffsetLocal;
                            }
                            else
                            {
                                chunkMdiCmdCount = mdiCmdOffsetLocal;
                            }
                            if (item.IsFallbackPbr)
                            {
                                if (isVulkanMdiExtendedBatch) chunkMdiExtDrawCount = mdiDrawBaseLocal;
                                else chunkMdiDrawCount = mdiDrawBaseLocal;
                            }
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
                        | (isVulkanBindlessBatch ? ChunkFlagVulkanBindless : 0)
                        | (isVulkanMdiExtendedBatch ? ChunkFlagVulkanMdiExtended : 0)
                        | (isVulkanMdiStaticBatch ? ChunkFlagVulkanMdiStatic : 0));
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
                            catch (Exception ex) when (IsRecoverablePassException(ex))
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

                // Upload all MDI draw data and indirect commands for this chunk BEFORE issuing any draws (zero mid-frame flushes).
                int chunkMdiCmdBase = 0;
                int chunkD3d12FallbackCmdBase = 0;
                if (useStaticMdiCache && !staticMdiHit && staticChunkIndex == 0 && cursor == totalCount
                    && (chunkMdiDrawCount > 0 || chunkMdiExtDrawCount > 0))
                {
                    bool chunkHasRealMdi = false;
                    for (int k = 0; k < chunkCount; k++)
                    {
                        if ((_chunkDrawFlags[k] & (ChunkFlagFallback | ChunkFlagVulkanMdi)) == ChunkFlagVulkanMdi)
                        {
                            chunkHasRealMdi = true;
                            break;
                        }
                    }
                    if (!chunkHasRealMdi)
                    {
                        CommitStaticVulkanMdiSnapshot(
                            in staticMdiKey,
                            span,
                            chunkMdiDrawCount,
                            chunkMdiExtDrawCount,
                            useD3D12FallbackMdi ? chunkD3d12FallbackCmdCount : chunkMdiCmdCount,
                            chunkCount,
                            _chunkItemIndices.AsSpan(0, chunkCount),
                            _chunkBatchCounts.AsSpan(0, chunkCount),
                            _chunkMdiCmdOffsets.AsSpan(0, chunkCount),
                            _chunkMdiCmdCounts.AsSpan(0, chunkCount),
                            _chunkMdiDrawBases.AsSpan(0, chunkCount),
                            _chunkDrawFlags.AsSpan(0, chunkCount),
                            _chunkDrawContexts.AsSpan(0, chunkCount),
                            _chunkMatrixCaches.AsSpan(0, chunkCount));
                        if (_vkStaticMdiValid)
                        {
                            for (int k = 0; k < chunkCount; k++)
                            {
                                if ((_chunkDrawFlags[k] & (ChunkFlagFallback | ChunkFlagVulkanMdi)) == (ChunkFlagFallback | ChunkFlagVulkanMdi))
                                {
                                    _chunkDrawFlags[k] |= ChunkFlagVulkanMdiStatic;
                                }
                            }
                            chunkMdiDrawCount = 0;
                            chunkMdiExtDrawCount = 0;
                            chunkMdiCmdCount = 0;
                            chunkD3d12FallbackCmdCount = 0;
                        }
                    }
                }
                staticChunkIndex++;
                if (chunkMdiDrawCount > 0)
                {
                    int drawArenaBase = UploadVulkanMdiDrawDataArena(_cpuFallbackMdiDraws.AsSpan(0, chunkMdiDrawCount));
                    if (drawArenaBase != 0)
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            byte f = _chunkDrawFlags[k];
                            if ((f & (ChunkFlagFallback | ChunkFlagVulkanMdi | ChunkFlagVulkanMdiExtended | ChunkFlagVulkanMdiStatic)) == (ChunkFlagFallback | ChunkFlagVulkanMdi))
                            {
                                int cStart = _chunkMdiCmdOffsets[k];
                                int cEnd = cStart + _chunkMdiCmdCounts[k];
                                if (useD3D12FallbackMdi)
                                {
                                    const int s6 = D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
                                    for (int c = cStart; c < cEnd; c++)
                                    {
                                        _cpuD3d12MdiCommands[c * s6] += checked((uint)drawArenaBase);
                                    }
                                }
                                else
                                {
                                    for (int c = cStart; c < cEnd; c++)
                                    {
                                        _cpuMdiCommands[c * 5 + 4] += checked((uint)drawArenaBase);
                                    }
                                }
                            }
                        }
                    }
                }
                if (chunkMdiExtDrawCount > 0)
                {
                    int extDrawArenaBase = UploadVulkanMdiExtendedDrawDataArena(_cpuFallbackMdiExtendedDraws.AsSpan(0, chunkMdiExtDrawCount));
                    if (extDrawArenaBase != 0)
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            byte f = _chunkDrawFlags[k];
                            if ((f & (ChunkFlagFallback | ChunkFlagVulkanMdi | ChunkFlagVulkanMdiExtended | ChunkFlagVulkanMdiStatic)) == (ChunkFlagFallback | ChunkFlagVulkanMdi | ChunkFlagVulkanMdiExtended))
                            {
                                int cStart = _chunkMdiCmdOffsets[k];
                                int cEnd = cStart + _chunkMdiCmdCounts[k];
                                if (useD3D12FallbackMdi)
                                {
                                    const int s6 = D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
                                    for (int c = cStart; c < cEnd; c++)
                                    {
                                        _cpuD3d12MdiCommands[c * s6] += checked((uint)extDrawArenaBase);
                                    }
                                }
                                else
                                {
                                    for (int c = cStart; c < cEnd; c++)
                                    {
                                        _cpuMdiCommands[c * 5 + 4] += checked((uint)extDrawArenaBase);
                                    }
                                }
                            }
                        }
                    }
                }
                if (chunkMdiCmdCount > 0)
                {
                    chunkMdiCmdBase = UploadVulkanMdiCommandsArena(chunkMdiCmdCount);
                }
                if (chunkD3d12FallbackCmdCount > 0)
                {
                    chunkD3d12FallbackCmdBase = UploadD3D12MdiCommandsArena(
                        _cpuD3d12MdiCommands.AsSpan(0, checked(chunkD3d12FallbackCmdCount * D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride)));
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
                        EndCbRingChunkMap(startOffset, writeOffset);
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
                if (isGammaRun)
                {
                    if (activeGammaRunMode != chunkGammaRunMode)
                    {
                        EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                        _device.ClearBindings();
                        _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                        gammaBindState = default;
                        gammaBindState.LastLightmapIndex = int.MinValue;
                        gammaBindState.LastFallbackMaterialKey = int.MinValue;
                        vkBindlessBound = false;
                        _vkBindlessLastBoundSeq = -1;
                        activeGammaRunMode = chunkGammaRunMode;
                    }
                    var savedOpaqueCopy = _opaqueCopy;
                    bool preparedGammaOpaqueCopy = false;
                    bool useOverlayBlend = chunkGammaRunMode == GammaTransparentRunMode.TransparentMerge;

                    try
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            token.ThrowIfCancellationRequested();
                            if ((_chunkDrawFlags[k] & ChunkFlagSkipped) != 0) continue;
                            ref readonly var runItem = ref span[_chunkItemIndices[k]];
                            var runMat = GetMaterialByKey(runItem.MaterialKey);
                            if (runMat.HasCameraTextures && !preparedGammaOpaqueCopy && savedOpaqueCopy.Image.IsValid)
                            {
                                _opaqueCopy = PrepareBuiltinGammaOpaqueCopy(frameCtx.Width, frameCtx.Height, out bool ranCopy);
                                preparedGammaOpaqueCopy = true;
                                if (ranCopy)
                                {
                                    gammaBindState = default;
                                    gammaBindState.LastLightmapIndex = int.MinValue;
                                    gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                    vkBindlessBound = false;
                                    _vkBindlessLastBoundSeq = -1;
                                }
                            }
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
                                        useOverlayTransparentBlend: useOverlayBlend,
                                        rebindPerDrawCbSlot,
                                        secondaryColorTarget: default,
                                        additionalColorTargets: null,
                                        drawSeq: runDrawSeq,
                                        depthOnly: false,
                                        useRingSlices: true,
                                        ref sliceCursor);
                                    runDrawn = true;
                                }
                                catch (Exception ex) when (IsRecoverablePassException(ex))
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
                                if (runMat.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                                    && runMat.HasAnyForwardAddPass
                                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } ringGammaAddLights)
                                {
                                    DrawBuiltInForwardAddPasses(_builtinGammaTarget, runMat, in runItem, in runMesh, ref _chunkMatrixCaches[k], ref gammaBindState, frameCtx, ringGammaAddLights, rebindPerDrawCbSlot, transparentAlphaAdd: true);
                                }
                                rendered.Add(runItem.ItemIndex);
                            }
                        }
                    }
                    finally
                    {
                        _opaqueCopy = savedOpaqueCopy;
                    }

                    continue;
                }

                D3D12PreviewDevice? parallelD3d12 = !unifiedTransparentPass
                    && _device is D3D12PreviewDevice dxParallel
                    && dxParallel.ParallelRecordingEnabled
                    && chunkCount >= D3D12PreviewDevice.ParallelRecordingMinDraws
                    && dxParallel.ComputeAdaptiveWorkerCount(chunkCount) >= 2
                    ? dxParallel
                    : null;

                int serialRunBypassUntil = 0;
                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0) continue;

                    if (parallelD3d12 != null
                        && k >= serialRunBypassUntil
                        && IsChunkItemParallelOpaqueEligible(k, span, hasBuiltInAddLights, parallelD3d12))
                    {
                        int runEnd = k + 1;
                        while (runEnd < chunkCount
                            && IsChunkItemParallelOpaqueEligible(runEnd, span, hasBuiltInAddLights, parallelD3d12))
                        {
                            runEnd++;
                        }
                        int runLength = runEnd - k;
                        if (runLength >= D3D12PreviewDevice.ParallelRecordingMinDraws
                            && parallelD3d12.ComputeAdaptiveWorkerCount(runLength) >= 2)
                        {
                            if (_deferredForwardAddScratch.Count > 0)
                            {
                                FlushDeferredBuiltInForwardAdd(colorTarget, span, frameCtx, addLightsForPass, ref bindState, rebindPerDrawCbSlot, token);
                            }
                            if (bindState.IsFallbackBound)
                            {
                                bindState.IsFallbackBound = false;
                                bindState.InvalidateConstantBuffers();
                            }
                            DrawRealOpaqueRunParallelD3D12(
                                parallelD3d12,
                                colorTarget,
                                span,
                                k,
                                runEnd,
                                frameCtx,
                                rendered,
                                rebindPerDrawCbSlot,
                                ref bindState,
                                token);
                            k = runEnd - 1;
                            continue;
                        }
                        serialRunBypassUntil = runEnd;
                    }

                    int firstIdx = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref span[firstIdx];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    int sliceCursor = _chunkFirstSlice[k];

                    if ((flags & ChunkFlagFallback) != 0)
                    {
                        var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                        if (!unifiedTransparentPass && _deferredForwardAddScratch.Count > 0 && ShouldFlushDeferredForwardAddBeforeFallback(fbMat))
                        {
                            FlushDeferredBuiltInForwardAdd(colorTarget, span, frameCtx, addLightsForPass, ref bindState, rebindPerDrawCbSlot, token);
                        }
                        if ((flags & ChunkFlagVulkanMdi) != 0)
                        {
                            bool isBindless = (flags & ChunkFlagVulkanBindless) != 0;
                            bool isExtended = (flags & ChunkFlagVulkanMdiExtended) != 0;
                            bool isStatic = (flags & ChunkFlagVulkanMdiStatic) != 0;
                            DirectMdiBypassCommand? singleDirectCmd = null;
                            if (useD3D12FallbackMdi && _chunkMdiCmdCounts[k] == 1)
                            {
                                if (isStatic && chunkStaticRunCursor < _vkStaticMdiRuns.Count)
                                {
                                    singleDirectCmd = _vkStaticMdiRuns[chunkStaticRunCursor].SingleDirectCmd;
                                }
                                else if (!isStatic)
                                {
                                    int w = _chunkMdiCmdOffsets[k] * D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
                                    singleDirectCmd = new DirectMdiBypassCommand(
                                        DrawDataBase: _cpuD3d12MdiCommands[w],
                                        IndexCount: checked((int)_cpuD3d12MdiCommands[w + 1]),
                                        InstanceCount: checked((int)_cpuD3d12MdiCommands[w + 2]),
                                        StartIndex: checked((int)_cpuD3d12MdiCommands[w + 3]),
                                        BaseVertex: unchecked((int)_cpuD3d12MdiCommands[w + 4]));
                                }
                            }
                            if (isStatic && chunkStaticRunCursor < _vkStaticMdiRuns.Count)
                            {
                                chunkStaticRunCursor++;
                            }
                            var mdiIndirectBuf = isStatic
                                ? _vkStaticMdiIndirectBuffer
                                : (useD3D12FallbackMdi ? _d3d12MdiIndirectBuffer : _vkMdiIndirectBuffer);
                            int mdiCmdOffsetFinal = isStatic
                                ? _chunkMdiCmdOffsets[k]
                                : (useD3D12FallbackMdi ? chunkD3d12FallbackCmdBase : chunkMdiCmdBase) + _chunkMdiCmdOffsets[k];
                            DrawFallbackPbrVulkanMdiGroup(
                                colorTarget,
                                in item,
                                fbMat,
                                in mesh,
                                frameCtx,
                                in _chunkDrawContexts[k],
                                _chunkMatrixCaches[k].IsMirrored,
                                isBindless,
                                isExtended,
                                mdiIndirectBuf,
                                mdiCmdOffsetFinal,
                                _chunkMdiCmdCounts[k],
                                batchCount,
                                countBuffer: default,
                                countWordOffset: 0,
                                ref bindState,
                                ref vkBindlessBound,
                                isStatic ? (isExtended ? _vkStaticMdiExtBuffer : _vkStaticMdiStdBuffer) : default,
                                singleDirectCmd);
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
                    if (!unifiedTransparentPass && _deferredForwardAddScratch.Count > 0 && ShouldFlushDeferredForwardAddBeforeReal(material))
                    {
                        FlushDeferredBuiltInForwardAdd(colorTarget, span, frameCtx, addLightsForPass, ref bindState, rebindPerDrawCbSlot, token);
                    }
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
                            catch (Exception ex) when (IsRecoverablePassException(ex))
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

                        if (drawn && material.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                            && material.HasAnyForwardAddPass
                            && addLightsForPass is { Count: > 0 } batchAddLights)
                        {
                            if (unifiedTransparentPass
                                || !TryQueueBuiltInForwardAddBatch(material, span, firstIdx, batchCount, isMirrored, in mesh, batchAddLights))
                            {
                                if (!unifiedTransparentPass && _deferredForwardAddScratch.Count > 0)
                                {
                                    FlushDeferredBuiltInForwardAdd(colorTarget, span, frameCtx, addLightsForPass, ref bindState, rebindPerDrawCbSlot, token);
                                }
                                DrawBuiltInForwardAddBatch(colorTarget, material, span, firstIdx, batchCount, isMirrored, in mesh, ref bindState, frameCtx, batchAddLights, rebindPerDrawCbSlot, transparentAlphaAdd: unifiedTransparentPass);
                            }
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
                        catch (Exception ex) when (IsRecoverablePassException(ex))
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

                    if (drawn && material.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                        && material.HasAnyForwardAddPass
                        && addLightsForPass is { Count: > 0 } addLights)
                    {
                        if (unifiedTransparentPass
                            || !TryQueueBuiltInForwardAddSingle(material, span, firstIdx, _chunkMatrixCaches[k].IsMirrored, in mesh, addLights))
                        {
                            if (!unifiedTransparentPass && _deferredForwardAddScratch.Count > 0)
                            {
                                FlushDeferredBuiltInForwardAdd(colorTarget, span, frameCtx, addLightsForPass, ref bindState, rebindPerDrawCbSlot, token);
                            }
                            DrawBuiltInForwardAddPasses(colorTarget, material, in item, in mesh, ref _chunkMatrixCaches[k], ref bindState, frameCtx, addLights, rebindPerDrawCbSlot, transparentAlphaAdd: unifiedTransparentPass);
                        }
                    }

                    if (drawn)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
            }

            if (!unifiedTransparentPass && _deferredForwardAddScratch.Count > 0)
            {
                // Earlier flushes can still have pending draws referencing this chunk's indirect arena.
                FlushDeferredBuiltInForwardAdd(colorTarget, span, frameCtx, addLightsForPass, ref bindState, rebindPerDrawCbSlot, token,
                    allowMdi: useRealMdi && _device.BackendKind == ShaderPreviewBackendKind.Vulkan);
            }
            }
            finally
            {
                _deferredForwardAddScratch.Clear();
            }

            if (activeGammaRunMode != GammaTransparentRunMode.None)
            {
                FlushGammaTransparentRun(activeGammaRunMode, colorTarget, frameCtx.Width, frameCtx.Height);
            }
        }

        private static bool IsRecoverablePassException(Exception ex)
        {
            if (ex is InvalidDataException or NotSupportedException)
            {
                return true;
            }
            if (ex is InvalidOperationException ioe
                && ex is not ObjectDisposedException
                && ex is not D3D11SharedPresentBusyException
                && ex is not VulkanPresentBusyException
                && ex is not OpenGl.OpenGlPreviewDevice.OpenGlPresentBusyException)
            {
                string msg = ioe.Message ?? string.Empty;
                if (msg.Contains("device", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("removed", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("lost", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("context", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("out of memory", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return true;
            }
            return false;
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

        private bool IsChunkItemParallelOpaqueEligible(
            int chunkIndex,
            ReadOnlySpan<Scene3DShaderDraw> span,
            bool hasBuiltInAddLights,
            D3D12PreviewDevice d3d12)
        {
            byte flags = _chunkDrawFlags[chunkIndex];
            if ((flags & (ChunkFlagSkipped | ChunkFlagFallback | ChunkFlagInstanced | ChunkFlagVulkanMdi)) != 0)
            {
                return false;
            }
            ref readonly var item = ref span[_chunkItemIndices[chunkIndex]];
            var material = GetMaterialByKey(item.MaterialKey);
            if (material.Transparent
                || material.UsesStencil
                || material.IsHdrpMeshDecal
                || material.IsUrpMeshDecal
                || material.IsHdrpDecalProjector
                || material.IsUrpDecalProjector
                || material.IsHdrpDistortionOnly)
            {
                return false;
            }
            if (material.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                && material.HasAnyForwardAddPass
                && hasBuiltInAddLights)
            {
                return false;
            }
            var passes = material.Passes;
            if (passes.Length == 0)
            {
                return false;
            }
            for (int p = 0; p < passes.Length; p++)
            {
                var compiledPass = passes[p];
                var state = compiledPass.Operation.Pass.State;
                if (state.Stencil != null || state.ZTest == ShaderPreviewDepth.Equal)
                {
                    return false;
                }
                if (compiledPass.Gpu.Pipeline.IsValid && d3d12.GraphicsPipelineHasUavs(compiledPass.Gpu.Pipeline))
                {
                    return false;
                }
            }
            return true;
        }

        private static int EstimateCompiledPassViews(CompiledPass compiledPass, D3D12PreviewDevice d3d12)
        {
            var gpuPipe = compiledPass.Gpu.Pipeline;
            if (gpuPipe.IsValid)
                return Math.Max(4, d3d12.GetGraphicsPipelineViewCount(gpuPipe));
            int stageResources = compiledPass.Vertex.Textures.Length + compiledPass.Fragment.Textures.Length
                + compiledPass.Vertex.Buffers.Length + compiledPass.Fragment.Buffers.Length
                + compiledPass.Vertex.StructuredBuffers.Length + compiledPass.Fragment.StructuredBuffers.Length;
            if (compiledPass.Geometry != null)
                stageResources += compiledPass.Geometry.Textures.Length + compiledPass.Geometry.Buffers.Length + compiledPass.Geometry.StructuredBuffers.Length;
            if (compiledPass.Hull != null)
                stageResources += compiledPass.Hull.Textures.Length + compiledPass.Hull.Buffers.Length + compiledPass.Hull.StructuredBuffers.Length;
            if (compiledPass.Domain != null)
                stageResources += compiledPass.Domain.Textures.Length + compiledPass.Domain.Buffers.Length + compiledPass.Domain.StructuredBuffers.Length;
            return Math.Max(16, stageResources + 8);
        }

        private static int EstimateCompiledPassSamplers(CompiledPass compiledPass, D3D12PreviewDevice d3d12)
        {
            var gpuPipe = compiledPass.Gpu.Pipeline;
            if (gpuPipe.IsValid)
                return d3d12.GetGraphicsPipelineSamplerCount(gpuPipe);
            int stageTextures = compiledPass.Vertex.Textures.Length + compiledPass.Fragment.Textures.Length;
            if (compiledPass.Geometry != null) stageTextures += compiledPass.Geometry.Textures.Length;
            if (compiledPass.Hull != null) stageTextures += compiledPass.Hull.Textures.Length;
            if (compiledPass.Domain != null) stageTextures += compiledPass.Domain.Textures.Length;
            return Math.Max(4, stageTextures);
        }

        private void DrawRealChunkItemsSerially(
            GpuTextureHandle colorTarget,
            Span<Scene3DShaderDraw> span,
            int startIndex,
            int endIndex,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool rebindPerDrawCbSlot,
            ref PassBindState bindState,
            CancellationToken token)
        {
            for (int k = startIndex; k < endIndex; k++)
            {
                token.ThrowIfCancellationRequested();
                int firstIdx = _chunkItemIndices[k];
                ref readonly var item = ref span[firstIdx];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var material = GetMaterialByKey(item.MaterialKey);
                int sliceCursor = _chunkFirstSlice[k];
                long itemDrawSeq = ++_drawSeq;
                bool drawn = false;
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
                    catch (Exception ex) when (IsRecoverablePassException(ex))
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
                if (drawn)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawRealOpaqueRunParallelD3D12(
            D3D12PreviewDevice d3d12,
            GpuTextureHandle colorTarget,
            Span<Scene3DShaderDraw> span,
            int runStart,
            int runEnd,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool rebindPerDrawCbSlot,
            ref PassBindState bindState,
            CancellationToken token)
        {
            int subStart = runStart;
            while (subStart < runEnd)
            {
                token.ThrowIfCancellationRequested();
                int remainingItems = runEnd - subStart;
                if (remainingItems < D3D12PreviewDevice.ParallelRecordingMinDraws
                    || d3d12.ComputeAdaptiveWorkerCount(remainingItems) < 2)
                {
                    DrawRealChunkItemsSerially(colorTarget, span, subStart, runEnd, frameCtx, rendered, rebindPerDrawCbSlot, ref bindState, token);
                    return;
                }

                int viewBudget = d3d12.MaxTransientViewsPerParallelBatch;
                int subEnd = subStart;
                int estimatedPackets = 0;
                int estimatedViews = 0;
                int estimatedSamplers = 0;
                while (subEnd < runEnd)
                {
                    var mat = GetMaterialByKey(span[_chunkItemIndices[subEnd]].MaterialKey);
                    int itemViews = 0;
                    int itemSamplers = 0;
                    for (int p = 0; p < mat.Passes.Length; p++)
                    {
                        itemViews += EstimateCompiledPassViews(mat.Passes[p], d3d12);
                        itemSamplers += EstimateCompiledPassSamplers(mat.Passes[p], d3d12);
                    }
                    if (subEnd > subStart && estimatedViews + itemViews > viewBudget)
                    {
                        break;
                    }
                    if (itemViews > viewBudget)
                    {
                        break;
                    }
                    estimatedPackets += mat.Passes.Length;
                    estimatedViews += itemViews;
                    estimatedSamplers += itemSamplers;
                    subEnd++;
                }

                int subLength = subEnd - subStart;
                if (subLength < D3D12PreviewDevice.ParallelRecordingMinDraws
                    || estimatedPackets <= 0
                    || d3d12.ComputeAdaptiveWorkerCount(subLength) < 2)
                {
                    int serialEnd = Math.Max(subStart + 1, subEnd);
                    DrawRealChunkItemsSerially(colorTarget, span, subStart, serialEnd, frameCtx, rendered, rebindPerDrawCbSlot, ref bindState, token);
                    subStart = serialEnd;
                    continue;
                }

                if (_parallelScenePackets.Length < estimatedPackets)
                {
                    int next = _parallelScenePackets.Length == 0 ? Math.Max(128, estimatedPackets) : _parallelScenePackets.Length;
                    while (next < estimatedPackets) next = checked(next * 2);
                    _parallelScenePackets = new D3D12PreviewDevice.ParallelDrawPacket[next];
                }
                if (_parallelSceneItemIndices.Length < subLength)
                {
                    int next = _parallelSceneItemIndices.Length == 0 ? Math.Max(128, subLength) : _parallelSceneItemIndices.Length;
                    while (next < subLength) next = checked(next * 2);
                    _parallelSceneItemIndices = new int[next];
                }

                bindState = default;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastFallbackMaterialKey = int.MinValue;

                d3d12.BeginParallelPacketCapture(
                    estimatedPacketCount: 1,
                    estimatedViewsPerPacket: Math.Max(1, estimatedViews),
                    estimatedSamplers: Math.Max(16, estimatedSamplers));
                int packetCount = 0;
                int renderedCount = 0;
                int nextSubStart = subEnd;
                try
                {
                    for (int k = subStart; k < subEnd; k++)
                    {
                        token.ThrowIfCancellationRequested();
                        int firstIdx = _chunkItemIndices[k];
                        ref readonly var item = ref span[firstIdx];
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var material = GetMaterialByKey(item.MaterialKey);
                        int sliceCursor = _chunkFirstSlice[k];
                        long itemDrawSeq = ++_drawSeq;
                        bool itemCaptured = false;
                        bool brokeForSerialFallback = false;

                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var compiledPass = material.Passes[passIdx];
                            int passSliceStart = sliceCursor;
                            GpuGraphicsPipelineHandle pipeline;
                            try
                            {
                                pipeline = PrepareRealObjectStateCore(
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
                            }
                            catch (Exception ex) when (IsRecoverablePassException(ex))
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                                continue;
                            }

                            int requiredViews = d3d12.GetGraphicsPipelineViewCount(pipeline);
                            int requiredSamplers = d3d12.GetGraphicsPipelineSamplerCount(pipeline);
                            bool ineligibleBeforeCapture = d3d12.GraphicsPipelineHasUavs(pipeline)
                                || !d3d12.HasParallelCaptureHeadroomForViews(requiredViews)
                                || !d3d12.HasParallelCaptureHeadroomForSamplers(requiredSamplers);
                            if (ineligibleBeforeCapture)
                            {
                                if (packetCount > 0)
                                {
                                    d3d12.RecordDrawPacketsParallel(_parallelScenePackets.AsSpan(0, packetCount), cancellationToken: token);
                                    LastFrameDrawCallCount += packetCount;
                                    for (int r = 0; r < renderedCount; r++)
                                    {
                                        rendered.Add(_parallelSceneItemIndices[r]);
                                    }
                                    packetCount = 0;
                                    renderedCount = 0;
                                }
                                else
                                {
                                    d3d12.AbortParallelPacketCapture();
                                }

                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                int fallbackCursor = passSliceStart;
                                bool fallbackDrawn = itemCaptured;
                                for (int remPass = passIdx; remPass < material.Passes.Length; remPass++)
                                {
                                    var remCompiled = material.Passes[remPass];
                                    try
                                    {
                                        DrawRealObjectCore(
                                            colorTarget,
                                            material,
                                            remCompiled,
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
                                            ref fallbackCursor);
                                        fallbackDrawn = true;
                                    }
                                    catch (Exception ex) when (IsRecoverablePassException(ex))
                                    {
                                        bindState = default;
                                        bindState.LastLightmapIndex = int.MinValue;
                                        bindState.LastFallbackMaterialKey = int.MinValue;
                                        if (_warnedPassErrors.Add((item.MaterialKey, remCompiled.Operation.Pass.PassName)))
                                        {
                                            Logger.Warning($"Scene shader pass '{remCompiled.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                        }
                                    }
                                }
                                if (fallbackDrawn)
                                {
                                    rendered.Add(item.ItemIndex);
                                }
                                nextSubStart = k + 1;
                                brokeForSerialFallback = true;
                                break;
                            }

                            D3D12PreviewDevice.ParallelDrawPacket pkt;
                            try
                            {
                                pkt = d3d12.CaptureCurrentDrawPacket(
                                    indexed: true,
                                    count: mesh.Count,
                                    instanceCount: 1,
                                    startIndex: ResolveDrawStartIndex(in mesh));
                            }
                            catch (Exception ex) when (IsRecoverablePassException(ex))
                            {
                                // Parallel capture could not accommodate a mid-batch state/heap transition;
                                // abort the unsubmitted capture cleanly and replay [subStart..k] serially with zero dropped draws.
                                d3d12.AbortParallelPacketCapture();
                                packetCount = 0;
                                renderedCount = 0;
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                DrawRealChunkItemsSerially(colorTarget, span, subStart, k + 1, frameCtx, rendered, rebindPerDrawCbSlot, ref bindState, token);
                                nextSubStart = k + 1;
                                brokeForSerialFallback = true;
                                break;
                            }

                            if (packetCount >= _parallelScenePackets.Length)
                            {
                                Array.Resize(ref _parallelScenePackets, checked(_parallelScenePackets.Length * 2));
                            }
                            _parallelScenePackets[packetCount++] = pkt;
                            itemCaptured = true;
                        }

                        if (brokeForSerialFallback)
                        {
                            break;
                        }
                        if (itemCaptured)
                        {
                            _parallelSceneItemIndices[renderedCount++] = item.ItemIndex;
                        }
                    }

                    if (packetCount > 0)
                    {
                        d3d12.RecordDrawPacketsParallel(_parallelScenePackets.AsSpan(0, packetCount), cancellationToken: token);
                        LastFrameDrawCallCount += packetCount;
                        for (int r = 0; r < renderedCount; r++)
                        {
                            rendered.Add(_parallelSceneItemIndices[r]);
                        }
                    }
                    else
                    {
                        d3d12.AbortParallelPacketCapture();
                    }
                }
                catch
                {
                    d3d12.AbortParallelPacketCapture();
                    throw;
                }
                finally
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                }

                subStart = nextSubStart;
            }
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
            _ = PrepareRealObjectStateCore(
                colorTarget,
                material,
                compiledPass,
                in mesh,
                ref matrixCache,
                ref bindState,
                frameCtx,
                ref drawCtx,
                useOverlayTransparentBlend,
                rebindPerDrawCbSlot,
                secondaryColorTarget,
                additionalColorTargets,
                drawSeq,
                depthOnly,
                useRingSlices,
                ref ringSliceCursor);

            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            LastFrameDrawCallCount++;
        }

        private GpuGraphicsPipelineHandle PrepareRealObjectStateCore(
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
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: vpX,
                    ViewportY: vpY,
                    ViewportWidth: vpW,
                    ViewportHeight: vpH,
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

            return pipeline;
        }

        private void CopyCameraDepth(CameraDepthViews views)
        {
            if ((views & CameraDepthViews.Texture2D) != 0)
                _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
            if ((views & CameraDepthViews.Texture2DArray) == 0) return;

            _frameTargets.CopyArrayDepth(_depthTexture);
        }
    }
}

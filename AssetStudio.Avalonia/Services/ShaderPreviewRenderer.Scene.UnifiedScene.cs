#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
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
        private enum UnifiedPrimaryBucket : byte
        {
            None = 0,
            OpaqueLinear = 1,
            OpaqueDeferred = 2,
            BuiltinDeferred = 3,
            HdrpDeferred = 4,
            OpaqueGamma = 5,
            Transparent = 6,
            HdrpDecal = 7,
            UrpDBufferMeshDecal = 8,
            UrpGBufferMeshDecal = 9,
            UrpScreenSpaceMeshDecal = 10,
            UrpEmissiveMeshDecal = 11,
            PlanarOnly = 12
        }

        private struct UnifiedSourceSlotMap
        {
            public UnifiedPrimaryBucket PrimaryBucket;
            public bool UsesCameraRelativePlacement;
            public int PrimarySlot;
            public int ShadowCasterSlot;
            public int HdrpShadowCasterSlot;
            public int VisibleSlot;
            public int UrpPostDeferredAddSlot;
            public int HdrpDistortionSlot;
            public int ResidencyMaterialSlot;
        }

        private bool _unifiedCacheValid;
        private long _unifiedCacheVersion;
        private long _unifiedTransformUpdateSeq;
        private long _adaptiveOcclusionBypassedCacheVersion = -1;
        private bool _unifiedIncrementalKeyMapValid;
        private UnifiedSourceSlotMap[] _unifiedSourceSlots = Array.Empty<UnifiedSourceSlotMap>();
        private readonly List<int> _opaqueLinearSrcIdxScratch = new();
        private readonly List<int> _opaqueDeferredSrcIdxScratch = new();
        private readonly List<int> _builtinDeferredSrcIdxScratch = new();
        private readonly List<int> _hdrpDeferredSrcIdxScratch = new();
        private readonly List<int> _opaqueGammaSrcIdxScratch = new();
        private readonly List<int> _shadowCastersSrcIdxScratch = new();
        private readonly List<int> _hdrpShadowCastersSrcIdxScratch = new();
        private readonly List<int> _transparentSrcIdxScratch = new();
        private readonly List<int> _hdrpDecalsSrcIdxScratch = new();
        private TransparentOrder[] _transparentOrder = [];
        private readonly List<(Scene3DShaderDraw Draw, int SrcIdx)> _hdrpDecalSortPairsScratch = new();
        private readonly List<int> _unifiedCameraRelativeFogSourceIndices = new();
        private readonly List<(int Source, bool TransformChanged)> _unifiedDirtySources = new();
        private HdrpAuxiliaryTextureMask _unifiedCacheHdrpAuxTextures;
        private HdrpShadowBufferVariants _unifiedCacheHdrpShadowVariants;
        internal long UnifiedIncrementalUpdateAttempts { get; private set; }
        internal long UnifiedIncrementalUpdateHits { get; private set; }
        internal long UnifiedIncrementalRejectionsCacheInvalid { get; private set; }
        internal long UnifiedIncrementalRejectionsNonTransformChange { get; private set; }
        internal long UnifiedIncrementalRejectionsHandednessFlip { get; private set; }
        internal long UnifiedIncrementalRejectionsMapUnavailable { get; private set; }
        internal UnifiedDrawListCacheMode LastFrameUnifiedDrawListCacheMode { get; private set; }
        internal bool LastFrameUsedIncrementalSceneUpdate { get; private set; }
        private bool _unifiedCacheHasAnimatedOpaque;
        private bool _unifiedCacheHasAnimatedDeferredOpaque;
        private IReadOnlyList<Scene3DShaderDraw>? _unifiedCacheSourceRef;
        private long? _unifiedCacheDrawListRevision;
        private Scene3DShaderDraw[] _unifiedCacheDraws = Array.Empty<Scene3DShaderDraw>();
        private int _unifiedCacheDrawCount;
        private ulong _unifiedCacheResourceRevision;
        private bool _unifiedCacheEnableShadows;
        private bool _unifiedCacheEnableFog;
        private bool _unifiedCacheEnableGpuCull;
        private bool _unifiedCacheUsesMultiDrawIndirect;
        private bool _unifiedCacheUsesFallbackMdi;
        private bool _unifiedCacheUsesBindlessMdi;
        private bool _unifiedCacheUsesInstancing;
        private bool _unifiedCacheHasCameraRelativeFog;
        private bool _rebuildResidencyDistances;
        private bool _residencyMinimaChanged;
        private NumericsVector3 _unifiedCacheEye;
        private float _unifiedCacheFar;
        private bool _unifiedCacheAnyOpaqueSamplesCamera;
        private bool _unifiedCacheAnyLinearOpaqueSamplesCamera;
        private bool _unifiedCacheAnyGammaOpaqueSamplesCamera;
        private bool _unifiedCacheAnyNonSplittableOpaqueSamplesCamera;
        private readonly List<Scene3DShaderDraw> _opaqueLinearRegularScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearCamTexScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaRegularScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaCamTexScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearStaticRegularScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearAnimRegularScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearStaticCamTexScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearAnimCamTexScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaStaticRegularScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaAnimRegularScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaStaticCamTexScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaAnimCamTexScratch = new();
        private long _urpSplitCacheVersion = -1;
        private long _staticAnimSplitCacheVersion = -1;
        private long _staticAnimSplitForUrpSplitVersion = -1;
        private int _urpLinearRegularNativeCount;
        private bool _urpCamTexLinearUsesOpaque;
        private bool _urpCamTexGammaUsesOpaque;
        private CameraDepthViews _urpCamTexLinearDepthViews;
        private CameraDepthViews _urpCamTexGammaDepthViews;
        private bool _unifiedCacheAnyTransparentSamplesCamera;
        private bool _unifiedCacheAnyRefractiveDraw;
        private bool _unifiedCacheAnyBuiltInScreenSpaceShadow;
        private bool _unifiedCacheAnyBuiltInLinearScreenSpaceShadow;
        private bool _unifiedCacheAnyUrpScreenSpaceShadow;
        private bool _unifiedCacheAnyHdrpForwardAo;
        private bool _unifiedCacheAnyUrpDepthNormalsMaterial;
        private bool _unifiedCacheAnyUrpSamplesCameraNormals;
        private CameraDepthViews _unifiedCacheDepthViews;
        private bool _unifiedCacheAnyForwardPlusMaterial;
        private bool _unifiedCacheAnyHdrpMaterial;
        private bool _unifiedCacheHdrpEnvironment;
        private bool _unifiedCacheAnySrpMaterial;
        private bool _unifiedCacheNeedsProbeAtlas;
        private bool _unifiedCacheAnyFallbackDraw;
        private bool _unifiedCacheAnyNonHdrpLitFallbackDraw;
        private bool _unifiedCacheAnyLitDraw;
        private bool _unifiedCacheAnyOpaqueLit;
        private int _unifiedCacheNativeLinearCount;
        private bool _unifiedCacheInstanceByMaterial;
        private bool _unifiedCacheMultiplePbrMeshes;
        private long[] _unifiedNonSharedMaterialFrames = Array.Empty<long>();
        private bool _unifiedCacheHasHdrpForwardDepthEqual;
        private bool _unifiedCacheHasHdrpDeferredDepthEqual;
        private bool _unifiedCacheHasHdrpDeferredRequiresPrepass;
        private Scene3DHdrpFrameSettings? _unifiedCacheHdrpDecalSettings;
        private enum StageCEntryKind : byte
        {
            TransparentDraw = 0,
            ParticleBatch = 1,
            WorldSpaceUi = 2
        }

        private readonly record struct StageCEntry(
            StageCEntryKind Kind,
            int Index,
            int Count,
            int SortingLayerOrder,
            int SortingOrder,
            int RenderQueue,
            int RendererPriority,
            float SortDepth,
            int TieOrder);

        private static readonly Comparison<StageCEntry> StageCEntryComparison = static (a, b) =>
        {
            int cmp = a.SortingLayerOrder.CompareTo(b.SortingLayerOrder);
            if (cmp != 0) return cmp;
            cmp = a.SortingOrder.CompareTo(b.SortingOrder);
            if (cmp != 0) return cmp;
            cmp = a.RenderQueue.CompareTo(b.RenderQueue);
            if (cmp != 0) return cmp;
            cmp = a.RendererPriority.CompareTo(b.RendererPriority);
            if (cmp != 0) return cmp;
            bool finiteA = float.IsFinite(a.SortDepth);
            bool finiteB = float.IsFinite(b.SortDepth);
            if (finiteA != finiteB) return finiteA ? -1 : 1;
            if (finiteA)
            {
                cmp = b.SortDepth.CompareTo(a.SortDepth);
                if (cmp != 0) return cmp;
            }
            cmp = a.Kind.CompareTo(b.Kind);
            if (cmp != 0) return cmp;
            return a.TieOrder.CompareTo(b.TieOrder);
        };

        private readonly List<StageCEntry> _stageCEntriesScratch = new();
        private readonly List<Scene3DShaderDraw> _stageCTransparentRunScratch = new();
        private readonly List<Scene3D.Scene3DGpuUiBatch> _stageCWorldUiScratch = new();
        private Scene3D.SceneSortingLayerRegistry? _activeSortingLayerRegistry;

        internal void SetSortingLayerRegistry(Scene3D.SceneSortingLayerRegistry? registry)
        {
            _activeSortingLayerRegistry = registry;
        }

        private void RenderStageCTransparentsParticlesAndWorldUi(
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool hasActiveGpuParticles,
            bool hasActiveWorldUi,
            PreviewTextureFormat colorFormat,
            CancellationToken token)
        {
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);

            if (!hasActiveGpuParticles && !hasActiveWorldUi)
            {
                if (_transparentScratch.Count > 0)
                {
                    if (frameCtx.IsHdrpScene)
                    {
                        DrawHdrpTransparentAuxPasses(frameCtx, rendered, token, stage: 0);
                        DrawHdrpTransparentAuxPasses(frameCtx, rendered, token, stage: 1);
                    }
                    DrawUnifiedList(_target, _transparentScratch, frameCtx, rendered, unifiedTransparentPass: true, token);
                    if (frameCtx.IsHdrpScene)
                    {
                        DrawHdrpTransparentAuxPasses(frameCtx, rendered, token, stage: 2);
                    }
                }
                return;
            }

            _stageCEntriesScratch.Clear();
            var sortingRegistry = _activeSortingLayerRegistry;

            for (int i = 0; i < _transparentScratch.Count; i++)
            {
                var d = _transparentScratch[i];
                _stageCEntriesScratch.Add(new StageCEntry(
                    StageCEntryKind.TransparentDraw,
                    i,
                    1,
                    d.SortingLayerOrder,
                    d.SortingOrder,
                    GetDrawRenderQueue(in d),
                    d.RendererPriority,
                    d.ViewDepth + d.SortingFudge,
                    i));
            }

            var particleSet = hasActiveGpuParticles ? ResolveActiveGpuParticleBatches() : null;
            if (particleSet != null)
            {
                for (int i = 0; i < particleSet.Batches.Count; i++)
                {
                    var b = particleSet.Batches[i];
                    int layerOrder = sortingRegistry != null
                        ? sortingRegistry.ResolveLayerOrder(b.SortingLayerID)
                        : unchecked((int)b.SortingLayerID);
                    float dist = float.IsFinite(b.CameraDistanceSquared) && b.CameraDistanceSquared > 0f
                        ? MathF.Sqrt(b.CameraDistanceSquared)
                        : 0f;
                    _stageCEntriesScratch.Add(new StageCEntry(
                        StageCEntryKind.ParticleBatch,
                        i,
                        1,
                        layerOrder,
                        b.SortingOrder,
                        b.RenderQueue,
                        0,
                        dist + b.SortingFudge,
                        i));
                }
            }

            _stageCWorldUiScratch.Clear();
            if (hasActiveWorldUi && _gpuUiBatches != null)
            {
                var srcBatches = _gpuUiBatches.Batches;
                for (int i = 0; i < srcBatches.Count; i++)
                {
                    if (srcBatches[i].Bucket == Scene3D.Scene3DUiCanvasBucket.WorldSpace)
                    {
                        _stageCWorldUiScratch.Add(srcBatches[i]);
                    }
                }
                _stageCWorldUiScratch.Sort(static (a, b) =>
                {
                    int cmp = a.CanvasPathId.CompareTo(b.CanvasPathId);
                    if (cmp != 0) return cmp;
                    return a.SubmissionOrder.CompareTo(b.SubmissionOrder);
                });

                int runStart = 0;
                int stencilDepth = 0;
                for (int i = 0; i < _stageCWorldUiScratch.Count; i++)
                {
                    var b = _stageCWorldUiScratch[i];
                    if (b.StencilCommand == Scene3D.Scene3DUiStencilCommandKind.PushMaskWrite)
                    {
                        stencilDepth++;
                    }
                    else if (b.StencilCommand == Scene3D.Scene3DUiStencilCommandKind.PopMaskDecrement)
                    {
                        stencilDepth = Math.Max(0, stencilDepth - 1);
                    }
                    else if (b.StencilCommand == Scene3D.Scene3DUiStencilCommandKind.ResetStencil)
                    {
                        stencilDepth = 0;
                    }

                    bool nextDiffCanvas = i + 1 < _stageCWorldUiScratch.Count
                        && _stageCWorldUiScratch[i + 1].CanvasPathId != b.CanvasPathId;
                    if (stencilDepth == 0 || nextDiffCanvas || i + 1 == _stageCWorldUiScratch.Count)
                    {
                        var head = _stageCWorldUiScratch[runStart];
                        int layerOrder = sortingRegistry != null
                            ? sortingRegistry.ResolveLayerOrder(unchecked((uint)head.SortingLayerID))
                            : head.SortingLayerID;
                        float dist = NumericsVector3.Distance(frameCtx.Eye, head.WorldAnchorPosition);
                        _stageCEntriesScratch.Add(new StageCEntry(
                            StageCEntryKind.WorldSpaceUi,
                            runStart,
                            i - runStart + 1,
                            layerOrder,
                            head.SortingOrder,
                            3000,
                            0,
                            dist,
                            head.SubmissionOrder));
                        runStart = i + 1;
                        stencilDepth = 0;
                    }
                }
            }

            if (_stageCEntriesScratch.Count == 0)
            {
                return;
            }

            _stageCEntriesScratch.Sort(StageCEntryComparison);

            if (frameCtx.IsHdrpScene && _transparentScratch.Count > 0)
            {
                DrawHdrpTransparentAuxPasses(frameCtx, rendered, token, stage: 0);
                DrawHdrpTransparentAuxPasses(frameCtx, rendered, token, stage: 1);
            }

            _stageCTransparentRunScratch.Clear();
            for (int i = 0; i < _stageCEntriesScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var entry = _stageCEntriesScratch[i];
                switch (entry.Kind)
                {
                    case StageCEntryKind.TransparentDraw:
                        _stageCTransparentRunScratch.Add(_transparentScratch[entry.Index]);
                        break;
                    case StageCEntryKind.ParticleBatch:
                        FlushStageCTransparentRun(frameCtx, rendered, token);
                        _device.ClearBindings();
                        DrawGpuParticleBatch(particleSet!.Batches[entry.Index], _target, colorFormat, frameCtx, vpX, vpY, vpW, vpH);
                        break;
                    case StageCEntryKind.WorldSpaceUi:
                        FlushStageCTransparentRun(frameCtx, rendered, token);
                        _device.ClearBindings();
                        for (int k = 0; k < entry.Count; k++)
                        {
                            DrawGpuUiBatch(_stageCWorldUiScratch[entry.Index + k], _target, _depthTexture, colorFormat, reversedZ, allowDepthTest: true, vpX, vpY, vpW, vpH);
                        }
                        break;
                }
            }
            FlushStageCTransparentRun(frameCtx, rendered, token);
            _device.ClearBindings();

            if (frameCtx.IsHdrpScene && _transparentScratch.Count > 0)
            {
                DrawHdrpTransparentAuxPasses(frameCtx, rendered, token, stage: 2);
            }
        }

        private void FlushStageCTransparentRun(SceneFrameContext frameCtx, BitsetReadOnlySet rendered, CancellationToken token)
        {
            if (_stageCTransparentRunScratch.Count == 0)
            {
                return;
            }
            DrawUnifiedList(_target, _stageCTransparentRunScratch, frameCtx, rendered, unifiedTransparentPass: true, token);
            _stageCTransparentRunScratch.Clear();
        }

        private bool HasGpuUiBucket(Scene3D.Scene3DUiCanvasBucket bucket)
        {
            var set = _gpuUiBatches;
            if (set == null || set.Vertices.Count == 0 || set.Indices.Count < 3)
            {
                return false;
            }

            var batches = set.Batches;
            for (int i = 0; i < batches.Count; i++)
            {
                if (batches[i].Bucket == bucket)
                {
                    return true;
                }
            }
            return false;
        }

        private GpuTextureHandle _initializedUnifiedTarget;

        private bool _frameHiZProducerSigCacheValid;
        private long _frameHiZProducerSigCacheVersion = -1;
        private long _frameHiZProducerSigTransformSeq = -1;
        private long _frameHiZProducerSigUrpSplitVersion = -1;
        private long _frameHiZProducerSigStaticAnimCacheVersion = -1;
        private long _frameHiZProducerSigStaticAnimForUrpVersion = -1;
        private int _frameHiZProducerSigKeyFlags;
        private int _frameHiZProducerSigLinearCount;
        private int _frameHiZProducerSigLinearListCount;
        private int _frameHiZProducerSigGammaListCount;
        private int _frameHiZProducerSigLinearCamTexCount;
        private int _frameHiZProducerSigGammaCamTexCount;
        private int _frameHiZProducerSigOpaqueDeferredCount;
        private int _frameHiZProducerSigBuiltinDeferredCount;
        private int _frameHiZProducerSigHdrpDeferredCount;
        private List<Scene3DShaderDraw>? _frameHiZProducerSigLinearListRef;
        private List<Scene3DShaderDraw>? _frameHiZProducerSigGammaListRef;
        private List<Scene3DShaderDraw>? _frameHiZProducerSigLinearCamTexListRef;
        private List<Scene3DShaderDraw>? _frameHiZProducerSigGammaCamTexListRef;
        private (ulong H1, ulong H2, int PassCount, int TotalDraws) _frameHiZProducerSigCached;

        private void InvalidateUnifiedDrawListCache()
        {
            _unifiedCacheValid = false;
            _frameHiZProducerSigCacheValid = false;
            _frameHiZProducerSigLinearListRef = null;
            _frameHiZProducerSigGammaListRef = null;
            _frameHiZProducerSigLinearCamTexListRef = null;
            _frameHiZProducerSigGammaCamTexListRef = null;
            _adaptiveOcclusionBypassedCacheVersion = -1;
            _unifiedIncrementalKeyMapValid = false;
            _opaqueLinearSrcIdxScratch.Clear();
            _opaqueDeferredSrcIdxScratch.Clear();
            _builtinDeferredSrcIdxScratch.Clear();
            _hdrpDeferredSrcIdxScratch.Clear();
            _opaqueGammaSrcIdxScratch.Clear();
            _shadowCastersSrcIdxScratch.Clear();
            _hdrpShadowCastersSrcIdxScratch.Clear();
            _transparentSrcIdxScratch.Clear();
            _hdrpDecalsSrcIdxScratch.Clear();
            _unifiedCameraRelativeFogSourceIndices.Clear();
            _unifiedDirtySources.Clear();
            _unifiedCacheHdrpAuxTextures = HdrpAuxiliaryTextureMask.None;
            _unifiedCacheHdrpShadowVariants = HdrpShadowBufferVariants.None;
            _unifiedCacheDrawCount = 0;
            _unifiedCacheSourceRef = null;
            _unifiedCacheDrawListRevision = null;
            _urpSplitCacheVersion = -1;
            _staticAnimSplitCacheVersion = -1;
            _staticAnimSplitForUrpSplitVersion = -1;
        }

        private static bool IsTransformOrViewDepthOnlyChange(
            in Scene3DShaderDraw prev,
            in Scene3DShaderDraw next,
            out bool transformChanged,
            out bool handednessFlipped)
        {
            handednessFlipped = false;
            transformChanged = prev.WorldUnity != next.WorldUnity
                || prev.WorldCenterUnity != next.WorldCenterUnity
                || prev.WorldBoundsExtentUnity != next.WorldBoundsExtentUnity
                || prev.LightmapScaleOffset != next.LightmapScaleOffset
                || prev.DynamicLightmapScaleOffset != next.DynamicLightmapScaleOffset;

            if (prev.ItemIndex != next.ItemIndex
                || prev.MaterialKey != next.MaterialKey
                || prev.MeshKey != next.MeshKey
                || prev.IsFallbackPbr != next.IsFallbackPbr
                || prev.ShadowPassOnly != next.ShadowPassOnly
                || prev.PlanarPassOnly != next.PlanarPassOnly
                || prev.CastShadows != next.CastShadows
                || prev.ReceiveShadows != next.ReceiveShadows
                || prev.LightmapIndex != next.LightmapIndex
                || prev.DynamicLightmapIndex != next.DynamicLightmapIndex
                || prev.ReflectionProbeIndex != next.ReflectionProbeIndex
                || prev.SecondaryReflectionProbeIndex != next.SecondaryReflectionProbeIndex
                || prev.ReflectionProbeBlendWeight != next.ReflectionProbeBlendWeight
                || prev.UseHdrpProbeVolumes != next.UseHdrpProbeVolumes
                || prev.Layer != next.Layer
                || prev.RenderingLayerMask != next.RenderingLayerMask
                || prev.StaticShadowCaster != next.StaticShadowCaster
                || prev.HasProbeAnchor != next.HasProbeAnchor
                || prev.ProbeAnchorWorldUnity != next.ProbeAnchorWorldUnity
                || prev.LightProbeVolumeOverridePathId != next.LightProbeVolumeOverridePathId
                || prev.LightProbeVolumeOverrideSourceFileName != next.LightProbeVolumeOverrideSourceFileName
                || prev.LightProbeUsage != next.LightProbeUsage
                || prev.ReflectionProbeUsage != next.ReflectionProbeUsage
                || prev.SortingLayerOrder != next.SortingLayerOrder
                || prev.SortingOrder != next.SortingOrder
                || prev.RendererPriority != next.RendererPriority
                || prev.SortingFudge != next.SortingFudge
                || prev.StableInstanceKey != next.StableInstanceKey
                || !ReferenceEquals(prev.HeightFog, next.HeightFog))
            {
                return false;
            }

            if (transformChanged && IsMirroredTransform(prev.WorldUnity) != IsMirroredTransform(next.WorldUnity))
            {
                handednessFlipped = true;
                return false;
            }
            return true;
        }

        internal readonly record struct TransparentOrder(int Previous, int Source, int Queue);

        private readonly struct TransparentComparer(List<Scene3DShaderDraw> draws) : IComparer<TransparentOrder>
        {
            public int Compare(TransparentOrder a, TransparentOrder b)
            {
                var data = CollectionsMarshal.AsSpan(draws);
                int order = CompareTransparentDraws(in data[a.Previous], a.Queue, in data[b.Previous], b.Queue);
                return order != 0 ? order : a.Source.CompareTo(b.Source);
            }
        }

        private void SortTransparentScratchWithSourceIndices()
        {
            int count = _transparentScratch.Count;
            if (count <= 1) return;
            if (_transparentOrder.Length < count)
                Array.Resize(ref _transparentOrder, Math.Max(count, (int)Math.Min(Array.MaxLength, _transparentOrder.Length * 2L)));
            var order = _transparentOrder.AsSpan(0, count);
            var draws = CollectionsMarshal.AsSpan(_transparentScratch);
            var sources = CollectionsMarshal.AsSpan(_transparentSrcIdxScratch);
            for (int i = 0; i < count; i++)
                order[i] = new TransparentOrder(i, sources[i], GetDrawRenderQueue(in draws[i]));
            SortTransparentOrder(_transparentScratch, sources, order);
            for (int i = 0; i < count; i++)
                _unifiedSourceSlots[sources[i]].PrimarySlot = i;
        }

        internal static void SortTransparentOrder(List<Scene3DShaderDraw> items, Span<int> sources, Span<TransparentOrder> order)
        {
            var comparer = new TransparentComparer(items);
            int first = 1;
            while (first < order.Length && comparer.Compare(order[first - 1], order[first]) <= 0)
                first++;
            if (first >= order.Length) return;

            // Compare small indices against immutable draw data, then move each
            // affected payload only once along its permutation cycle.
            order.Sort(comparer);
            var draws = CollectionsMarshal.AsSpan(items);
            for (int i = 0; i < order.Length; i++)
            {
                if (order[i].Previous == i) continue;
                var saved = draws[i];
                int destination = i;
                while (true)
                {
                    var entry = order[destination];
                    int from = entry.Previous;
                    sources[destination] = entry.Source;
                    order[destination] = entry with { Previous = destination };
                    if (from == i)
                    {
                        draws[destination] = saved;
                        break;
                    }
                    draws[destination] = draws[from];
                    destination = from;
                }
            }
        }

        private void SortHdrpDecalsWithSourceIndices()
        {
            int count = _hdrpDecals.Count;
            if (count <= 1)
            {
                return;
            }

            _hdrpDecalSortPairsScratch.Clear();
            if (_hdrpDecalSortPairsScratch.Capacity < count)
            {
                _hdrpDecalSortPairsScratch.Capacity = count;
            }
            for (int i = 0; i < count; i++)
            {
                _hdrpDecalSortPairsScratch.Add((_hdrpDecals[i], _hdrpDecalsSrcIdxScratch[i]));
            }
            _hdrpDecalSortPairsScratch.Sort((a, b) =>
            {
                int cmp = CompareDecals(a.Draw, b.Draw);
                return cmp != 0 ? cmp : a.SrcIdx.CompareTo(b.SrcIdx);
            });
            for (int i = 0; i < count; i++)
            {
                var pair = _hdrpDecalSortPairsScratch[i];
                _hdrpDecals[i] = pair.Draw;
                _hdrpDecalsSrcIdxScratch[i] = pair.SrcIdx;
                _unifiedSourceSlots[pair.SrcIdx].PrimarySlot = i;
            }
            _hdrpDecalSortPairsScratch.Clear();
        }

        private void RebuildUnifiedIncrementalKeyMaps()
        {
            _unifiedIncrementalKeyMapValid = false;
            ApplyPrimarySlots(_opaqueLinearSrcIdxScratch);
            ApplyPrimarySlots(_opaqueDeferredSrcIdxScratch);
            ApplyPrimarySlots(_builtinDeferredSrcIdxScratch);
            ApplyPrimarySlots(_hdrpDeferredSrcIdxScratch);
            ApplyPrimarySlots(_opaqueGammaSrcIdxScratch);
            ApplyPrimarySlots(_transparentSrcIdxScratch);
            ApplyPrimarySlots(_hdrpDecalsSrcIdxScratch);

            var shadowSrc = CollectionsMarshal.AsSpan(_shadowCastersSrcIdxScratch);
            for (int i = 0; i < shadowSrc.Length; i++)
            {
                _unifiedSourceSlots[shadowSrc[i]].ShadowCasterSlot = i;
            }
            var hdrpShadowSrc = CollectionsMarshal.AsSpan(_hdrpShadowCastersSrcIdxScratch);
            for (int i = 0; i < hdrpShadowSrc.Length; i++)
            {
                _unifiedSourceSlots[hdrpShadowSrc[i]].HdrpShadowCasterSlot = i;
            }
            _unifiedIncrementalKeyMapValid = true;

            void ApplyPrimarySlots(List<int> srcList)
            {
                var span = CollectionsMarshal.AsSpan(srcList);
                for (int i = 0; i < span.Length; i++)
                {
                    _unifiedSourceSlots[span[i]].PrimarySlot = i;
                }
            }
        }

        private void PatchUnifiedSlotLists(
            int srcIdx,
            in Scene3DShaderDraw origNext,
            in Scene3DShaderDraw placedNext,
            bool transformChanged,
            ref bool anyOpaqueOrShadowTransformChanged,
            ref bool anyTransparentChanged)
        {
            ref readonly var slots = ref _unifiedSourceSlots[srcIdx];
            int primarySlot = slots.PrimarySlot;
            if (primarySlot >= 0)
            {
                switch (slots.PrimaryBucket)
                {
                    case UnifiedPrimaryBucket.OpaqueLinear:
                        _opaqueLinearScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.OpaqueDeferred:
                        _opaqueDeferredScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.BuiltinDeferred:
                        _builtinDeferredScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.HdrpDeferred:
                        _hdrpDeferredScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.OpaqueGamma:
                        _opaqueGammaScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.Transparent:
                        // All other transparency sort keys were checked when validating the change.
                        anyTransparentChanged |= !_transparentScratch[primarySlot].ViewDepth.Equals(placedNext.ViewDepth);
                        _transparentScratch[primarySlot] = placedNext;
                        break;
                    case UnifiedPrimaryBucket.HdrpDecal:
                        _hdrpDecals[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.UrpDBufferMeshDecal:
                        _urpDBufferMeshDecalsScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.UrpGBufferMeshDecal:
                        _urpGBufferMeshDecalsScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.UrpScreenSpaceMeshDecal:
                        _urpScreenSpaceMeshDecalsScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.UrpEmissiveMeshDecal:
                        _urpEmissiveMeshDecalsScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                    case UnifiedPrimaryBucket.PlanarOnly:
                        _planarOnlyScratch[primarySlot] = placedNext;
                        if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
                        break;
                }
            }

            if (slots.ShadowCasterSlot >= 0)
            {
                _shadowCastersScratch[slots.ShadowCasterSlot] = origNext;
                if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
            }
            if (slots.HdrpShadowCasterSlot >= 0)
            {
                _hdrpShadowCastersScratch[slots.HdrpShadowCasterSlot] = origNext;
                if (transformChanged) anyOpaqueOrShadowTransformChanged = true;
            }
            if (slots.VisibleSlot >= 0)
            {
                _visibleScratch[slots.VisibleSlot] = placedNext;
            }
            if (slots.UrpPostDeferredAddSlot >= 0)
            {
                _urpPostDeferredAddScratch[slots.UrpPostDeferredAddSlot] = placedNext;
            }
            if (slots.HdrpDistortionSlot >= 0)
            {
                _hdrpDistortionScratch[slots.HdrpDistortionSlot] = placedNext;
            }
        }

        private bool ApplyCameraRelativeFogIncrementalUpdate(
            NumericsVector3 eye,
            float far)
        {
            if (!_unifiedIncrementalKeyMapValid)
            {
                UnifiedIncrementalRejectionsMapUnavailable++;
                return false;
            }
            if (MathF.Sign(_unifiedCacheFar - 1f) != MathF.Sign(far - 1f))
            {
                UnifiedIncrementalRejectionsHandednessFlip++;
                return false;
            }

            bool anyOpaqueOrShadowTransformChanged = false;
            bool anyTransparentChanged = false;
            var fogSpan = CollectionsMarshal.AsSpan(_unifiedCameraRelativeFogSourceIndices);
            for (int f = 0; f < fogSpan.Length; f++)
            {
                int srcIdx = fogSpan[f];
                ref readonly var orig = ref _unifiedCacheDraws[srcIdx];
                if (orig.HeightFog?.CameraRelativeBasis is not { } fogBasis)
                {
                    continue;
                }
                var placed = PlaceHeightFog(in orig, fogBasis, eye, far);
                PatchUnifiedSlotLists(srcIdx, in orig, in placed, transformChanged: true,
                    ref anyOpaqueOrShadowTransformChanged, ref anyTransparentChanged);
            }

            if (anyTransparentChanged && _transparentScratch.Count > 1)
            {
                long sortStart = Stopwatch.GetTimestamp();
                SortTransparentScratchWithSourceIndices();
                LastFrameSortAndBatchMilliseconds = Stopwatch.GetElapsedTime(sortStart).TotalMilliseconds;
            }
            if (anyOpaqueOrShadowTransformChanged)
            {
                _urpSplitCacheVersion = -1;
                _staticAnimSplitCacheVersion = -1;
                _staticAnimSplitForUrpSplitVersion = -1;
                _unifiedTransformUpdateSeq++;
            }
            _unifiedCacheEye = eye;
            _unifiedCacheFar = far;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref readonly Scene3DShaderDraw ReadUnifiedDraw(
            IReadOnlyList<Scene3DShaderDraw> draws, ReadOnlySpan<Scene3DShaderDraw> contiguous,
            int index, ref Scene3DShaderDraw value)
        {
            if (!contiguous.IsEmpty) return ref contiguous[index];
            value = draws[index];
            return ref value;
        }

        private bool TryCollectUnifiedDrawChanges(
            IReadOnlyList<Scene3DShaderDraw> draws,
            ReadOnlySpan<Scene3DShaderDraw> contiguous,
            float far,
            bool camRelFogDirty)
        {
            _unifiedDirtySources.Clear();
            var cached = _unifiedCacheDraws.AsSpan(0, _unifiedCacheDrawCount);
            Scene3DShaderDraw value = default;
            // Validate the entire list before changing any slot, including when a
            // material or handedness change follows a long sequence of transforms.
            for (int i = 0; i < cached.Length; i++)
            {
                ref readonly var next = ref ReadUnifiedDraw(draws, contiguous, i, ref value);
                ref readonly var prev = ref cached[i];
                if (next.Equals(prev)) continue;
                if (_unifiedDirtySources.Count == 0)
                {
                    UnifiedIncrementalUpdateAttempts++;
                    if (!_unifiedIncrementalKeyMapValid)
                    {
                        UnifiedIncrementalRejectionsMapUnavailable++;
                        return false;
                    }
                    if (camRelFogDirty && MathF.Sign(_unifiedCacheFar - 1f) != MathF.Sign(far - 1f))
                    {
                        UnifiedIncrementalRejectionsHandednessFlip++;
                        return false;
                    }
                }
                if (!IsTransformOrViewDepthOnlyChange(in prev, in next, out bool transformChanged, out bool handednessFlipped))
                {
                    _unifiedDirtySources.Clear();
                    if (handednessFlipped)
                        UnifiedIncrementalRejectionsHandednessFlip++;
                    else
                        UnifiedIncrementalRejectionsNonTransformChange++;
                    return false;
                }
                _unifiedDirtySources.Add((i, transformChanged));
            }
            return true;
        }

        private void ApplyIncrementalUnifiedTransformUpdate(
            IReadOnlyList<Scene3DShaderDraw> draws,
            ReadOnlySpan<Scene3DShaderDraw> contiguous,
            long? drawListRevision,
            bool enableFog,
            NumericsVector3 eye,
            float far,
            bool camRelFogDirty)
        {
            bool anyOpaqueOrShadowTransformChanged = false;
            bool anyTransparentChanged = false;
            Scene3DShaderDraw value = default;
            foreach (var (srcIdx, transformChanged) in CollectionsMarshal.AsSpan(_unifiedDirtySources))
            {
                ref readonly var origNext = ref ReadUnifiedDraw(draws, contiguous, srcIdx, ref value);
                if (transformChanged && !_rebuildResidencyDistances)
                    UpdateResidencyDistance(srcIdx, in _unifiedCacheDraws[srcIdx], in origNext, eye);
                if (enableFog && _unifiedSourceSlots[srcIdx].UsesCameraRelativePlacement &&
                    origNext.HeightFog?.CameraRelativeBasis is { } basis)
                {
                    // When the eye changes, the loop below places every relative fog draw
                    // once using its updated source transform.
                    if (!camRelFogDirty)
                    {
                        var placed = PlaceHeightFog(in origNext, basis, eye, far);
                        PatchUnifiedSlotLists(srcIdx, in origNext, in placed, transformChanged,
                            ref anyOpaqueOrShadowTransformChanged, ref anyTransparentChanged);
                    }
                }
                else
                {
                    PatchUnifiedSlotLists(srcIdx, in origNext, in origNext, transformChanged,
                        ref anyOpaqueOrShadowTransformChanged, ref anyTransparentChanged);
                }
                _unifiedCacheDraws[srcIdx] = origNext;
            }

            if (camRelFogDirty)
            {
                var fogSpan = CollectionsMarshal.AsSpan(_unifiedCameraRelativeFogSourceIndices);
                for (int f = 0; f < fogSpan.Length; f++)
                {
                    int srcIdx = fogSpan[f];
                    ref readonly var orig = ref _unifiedCacheDraws[srcIdx];
                    if (orig.HeightFog?.CameraRelativeBasis is not { } fogBasis)
                    {
                        continue;
                    }
                    var placed = PlaceHeightFog(in orig, fogBasis, eye, far);
                    PatchUnifiedSlotLists(srcIdx, in orig, in placed, transformChanged: true,
                        ref anyOpaqueOrShadowTransformChanged, ref anyTransparentChanged);
                }
            }

            if (anyTransparentChanged && _transparentScratch.Count > 1)
            {
                long sortStart = Stopwatch.GetTimestamp();
                SortTransparentScratchWithSourceIndices();
                LastFrameSortAndBatchMilliseconds = Stopwatch.GetElapsedTime(sortStart).TotalMilliseconds;
            }

            if (anyOpaqueOrShadowTransformChanged)
            {
                _urpSplitCacheVersion = -1;
                _staticAnimSplitCacheVersion = -1;
                _staticAnimSplitForUrpSplitVersion = -1;
                _unifiedTransformUpdateSeq++;
            }

            _unifiedCacheEye = eye;
            _unifiedCacheFar = far;
            _unifiedCacheDrawListRevision = drawListRevision;
            _unifiedCacheSourceRef = draws;
            UnifiedIncrementalUpdateHits++;
            LastFrameUnifiedDrawListCacheMode = UnifiedDrawListCacheMode.IncrementalUpdate;
            LastFrameUsedIncrementalSceneUpdate = true;
        }

        private static NumericsVector3 ResidencyCenter(in Scene3DShaderDraw d) =>
            d.WorldCenterUnity != default || d.WorldBoundsExtentUnity != default
                ? d.WorldCenterUnity
                : new NumericsVector3(d.WorldUnity.M41, d.WorldUnity.M42, d.WorldUnity.M43);

        private void UpdateResidencyDistance(int source, in Scene3DShaderDraw previous, in Scene3DShaderDraw next, NumericsVector3 eye)
        {
            int slot = _unifiedSourceSlots[source].ResidencyMaterialSlot;
            if (slot < 0) return;
            var before = ResidencyCenter(in previous);
            var after = ResidencyCenter(in next);
            if (before == after) return;
            float oldDistance = NumericsVector3.DistanceSquared(eye, before);
            float newDistance = NumericsVector3.DistanceSquared(eye, after);
            var materials = next.IsFallbackPbr ? _frameActiveFallbackMatMinDistSq : _frameActiveRealMatMinDistSq;
            if (!float.IsFinite(oldDistance) || !float.IsFinite(newDistance) ||
                !_frameActiveMeshMinDistSq.TryGetValue(next.MeshKey, out float meshMin) ||
                !materials.TryGetValue(slot, out float materialMin) ||
                (newDistance > oldDistance && (oldDistance <= meshMin || oldDistance <= materialMin)))
            {
                _rebuildResidencyDistances = true;
                return;
            }

            if (newDistance < meshMin || newDistance < materialMin)
            {
                RecordResidencyDistance(next.MeshKey, next.IsFallbackPbr, slot, newDistance);
                _residencyMinimaChanged = true;
            }
        }

        private void RefreshDrawResidency(NumericsVector3 eye)
        {
            // The nearest instance can move away, so an old minimum cannot be updated in place.
            _frameActiveMeshMinDistSq.Clear();
            _frameActiveRealMatMinDistSq.Clear();
            _frameActiveFallbackMatMinDistSq.Clear();
            for (int i = 0; i < _unifiedCacheDrawCount; i++)
            {
                int slot = _unifiedSourceSlots[i].ResidencyMaterialSlot;
                if (slot < 0) continue;
                ref readonly var d = ref _unifiedCacheDraws[i];
                var center = ResidencyCenter(in d);
                RecordResidencyDistance(d.MeshKey, d.IsFallbackPbr, slot, NumericsVector3.DistanceSquared(eye, center));
            }
        }

        private bool IsAnimatedOpaqueDraw(in Scene3DShaderDraw draw)
        {
            if (draw.HeightFog != null)
            {
                return true;
            }
            if (draw.IsFallbackPbr)
            {
                return TryGetMeshSlot(draw.MeshKey, out int pbrMeshSlot) && _denseMeshes[pbrMeshSlot].IsMutableVertexStreams;
            }
            if (!TryGetMaterial(draw.MaterialKey, out var mat))
            {
                return false;
            }
            if (mat.Scene.IsAnimated || mat.Scene.Geometry == ShaderPreviewGeometry.Particles)
            {
                return true;
            }
            return TryGetMeshSlot(draw.MeshKey, out int meshSlot) && _denseMeshes[meshSlot].IsMutableVertexStreams;
        }

        private void PartitionStaticAndAnimated(
            List<Scene3DShaderDraw> source,
            List<Scene3DShaderDraw> staticDest,
            List<Scene3DShaderDraw> animDest)
        {
            staticDest.Clear();
            animDest.Clear();
            var span = CollectionsMarshal.AsSpan(source);
            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var d = ref span[i];
                if (IsAnimatedOpaqueDraw(in d))
                {
                    animDest.Add(d);
                }
                else
                {
                    staticDest.Add(d);
                }
            }
        }

        private void EnsureStaticAnimatedOpaqueSplit(bool useUrpCamTexSplit)
        {
            long urpKey = useUrpCamTexSplit ? _urpSplitCacheVersion : -2L;
            if (_staticAnimSplitCacheVersion == _unifiedCacheVersion && _staticAnimSplitForUrpSplitVersion == urpKey)
            {
                return;
            }

            var linearRegSource = useUrpCamTexSplit ? _opaqueLinearRegularScratch : _opaqueLinearScratch;
            var gammaRegSource = useUrpCamTexSplit ? _opaqueGammaRegularScratch : _opaqueGammaScratch;
            PartitionStaticAndAnimated(linearRegSource, _opaqueLinearStaticRegularScratch, _opaqueLinearAnimRegularScratch);
            PartitionStaticAndAnimated(gammaRegSource, _opaqueGammaStaticRegularScratch, _opaqueGammaAnimRegularScratch);

            if (useUrpCamTexSplit && _opaqueLinearCamTexScratch.Count > 0)
            {
                PartitionStaticAndAnimated(_opaqueLinearCamTexScratch, _opaqueLinearStaticCamTexScratch, _opaqueLinearAnimCamTexScratch);
            }
            else
            {
                _opaqueLinearStaticCamTexScratch.Clear();
                _opaqueLinearAnimCamTexScratch.Clear();
            }

            if (useUrpCamTexSplit && _opaqueGammaCamTexScratch.Count > 0)
            {
                PartitionStaticAndAnimated(_opaqueGammaCamTexScratch, _opaqueGammaStaticCamTexScratch, _opaqueGammaAnimCamTexScratch);
            }
            else
            {
                _opaqueGammaStaticCamTexScratch.Clear();
                _opaqueGammaAnimCamTexScratch.Clear();
            }

            _staticAnimSplitCacheVersion = _unifiedCacheVersion;
            _staticAnimSplitForUrpSplitVersion = urpKey;
        }

        private (ulong H1, ulong H2, int PassCount, int TotalDraws) ComputeFrameHiZProducerSignature(
            bool urpDeferredFirst,
            bool skipCameraGeometry,
            bool separateLit,
            int linearCount,
            List<Scene3DShaderDraw> linearStaticList,
            List<Scene3DShaderDraw> gammaStaticList,
            bool includeCamTexSplit,
            List<Scene3DShaderDraw> linearCamTexList,
            List<Scene3DShaderDraw> gammaCamTexList)
        {
            (ulong H1, ulong H2, int PassCount, int TotalDraws) sig = default;
            if (skipCameraGeometry)
            {
                return sig;
            }
            int keyFlags = (urpDeferredFirst ? 1 : 0)
                | (separateLit ? 2 : 0)
                | (includeCamTexSplit ? 4 : 0);
            if (_frameHiZProducerSigCacheValid
                && _frameHiZProducerSigCacheVersion == _unifiedCacheVersion
                && _frameHiZProducerSigTransformSeq == _unifiedTransformUpdateSeq
                && _frameHiZProducerSigUrpSplitVersion == _urpSplitCacheVersion
                && _frameHiZProducerSigStaticAnimCacheVersion == _staticAnimSplitCacheVersion
                && _frameHiZProducerSigStaticAnimForUrpVersion == _staticAnimSplitForUrpSplitVersion
                && _frameHiZProducerSigKeyFlags == keyFlags
                && _frameHiZProducerSigLinearCount == linearCount
                && _frameHiZProducerSigLinearListCount == linearStaticList.Count
                && _frameHiZProducerSigGammaListCount == gammaStaticList.Count
                && _frameHiZProducerSigLinearCamTexCount == linearCamTexList.Count
                && _frameHiZProducerSigGammaCamTexCount == gammaCamTexList.Count
                && _frameHiZProducerSigOpaqueDeferredCount == _opaqueDeferredScratch.Count
                && _frameHiZProducerSigBuiltinDeferredCount == _builtinDeferredScratch.Count
                && _frameHiZProducerSigHdrpDeferredCount == _hdrpDeferredScratch.Count
                && ReferenceEquals(_frameHiZProducerSigLinearListRef, linearStaticList)
                && ReferenceEquals(_frameHiZProducerSigGammaListRef, gammaStaticList)
                && ReferenceEquals(_frameHiZProducerSigLinearCamTexListRef, linearCamTexList)
                && ReferenceEquals(_frameHiZProducerSigGammaCamTexListRef, gammaCamTexList))
            {
                return _frameHiZProducerSigCached;
            }
            if (urpDeferredFirst && _opaqueDeferredScratch.Count > 0)
            {
                sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(_opaqueDeferredScratch)));
            }
            if (linearCount > 0)
            {
                var linSpan = CollectionsMarshal.AsSpan(linearStaticList);
                if (linearCount < linSpan.Length) linSpan = linSpan[..linearCount];
                sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(linSpan));
            }
            if (urpDeferredFirst)
            {
                if (_builtinDeferredScratch.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(_builtinDeferredScratch)));
                if (_hdrpDeferredScratch.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(_hdrpDeferredScratch)));
            }
            else
            {
                if (_opaqueDeferredScratch.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(_opaqueDeferredScratch)));
                if (_builtinDeferredScratch.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(_builtinDeferredScratch)));
                if (_hdrpDeferredScratch.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(_hdrpDeferredScratch)));
            }
            if (gammaStaticList.Count > 0)
            {
                sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(gammaStaticList)));
            }
            if (separateLit && linearCount < linearStaticList.Count)
            {
                sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(linearStaticList)[linearCount..]));
            }
            if (includeCamTexSplit)
            {
                if (linearCamTexList.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(linearCamTexList)));
                if (gammaCamTexList.Count > 0)
                    sig = CombineProducerPassSignature(sig, ComputeOpaqueDrawsSignature(CollectionsMarshal.AsSpan(gammaCamTexList)));
            }
            _frameHiZProducerSigCacheValid = true;
            _frameHiZProducerSigCacheVersion = _unifiedCacheVersion;
            _frameHiZProducerSigTransformSeq = _unifiedTransformUpdateSeq;
            _frameHiZProducerSigUrpSplitVersion = _urpSplitCacheVersion;
            _frameHiZProducerSigStaticAnimCacheVersion = _staticAnimSplitCacheVersion;
            _frameHiZProducerSigStaticAnimForUrpVersion = _staticAnimSplitForUrpSplitVersion;
            _frameHiZProducerSigKeyFlags = keyFlags;
            _frameHiZProducerSigLinearCount = linearCount;
            _frameHiZProducerSigLinearListCount = linearStaticList.Count;
            _frameHiZProducerSigGammaListCount = gammaStaticList.Count;
            _frameHiZProducerSigLinearCamTexCount = linearCamTexList.Count;
            _frameHiZProducerSigGammaCamTexCount = gammaCamTexList.Count;
            _frameHiZProducerSigOpaqueDeferredCount = _opaqueDeferredScratch.Count;
            _frameHiZProducerSigBuiltinDeferredCount = _builtinDeferredScratch.Count;
            _frameHiZProducerSigHdrpDeferredCount = _hdrpDeferredScratch.Count;
            _frameHiZProducerSigLinearListRef = linearStaticList;
            _frameHiZProducerSigGammaListRef = gammaStaticList;
            _frameHiZProducerSigLinearCamTexListRef = linearCamTexList;
            _frameHiZProducerSigGammaCamTexListRef = gammaCamTexList;
            _frameHiZProducerSigCached = sig;
            return sig;
        }

        private void EnsureUrpCameraTextureOpaqueSplit()
        {
            if (_urpSplitCacheVersion == _unifiedCacheVersion)
            {
                return;
            }

            _opaqueLinearRegularScratch.Clear();
            _opaqueLinearCamTexScratch.Clear();
            _opaqueGammaRegularScratch.Clear();
            _opaqueGammaCamTexScratch.Clear();
            _urpCamTexLinearUsesOpaque = false;
            _urpCamTexGammaUsesOpaque = false;
            _urpCamTexLinearDepthViews = CameraDepthViews.None;
            _urpCamTexGammaDepthViews = CameraDepthViews.None;
            _urpLinearRegularNativeCount = 0;

            var linearSpan = CollectionsMarshal.AsSpan(_opaqueLinearScratch);
            for (int i = 0; i < linearSpan.Length; i++)
            {
                ref readonly var d = ref linearSpan[i];
                if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var mat) && mat.HasCameraTextures)
                {
                    _opaqueLinearCamTexScratch.Add(d);
                    _urpCamTexLinearUsesOpaque |= MaterialUsesCameraOpaque(mat);
                    _urpCamTexLinearDepthViews |= mat.DepthViews;
                }
                else
                {
                    _opaqueLinearRegularScratch.Add(d);
                    if (i < _unifiedCacheNativeLinearCount)
                    {
                        _urpLinearRegularNativeCount++;
                    }
                }
            }

            var gammaSpan = CollectionsMarshal.AsSpan(_opaqueGammaScratch);
            for (int i = 0; i < gammaSpan.Length; i++)
            {
                ref readonly var d = ref gammaSpan[i];
                if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var mat) && mat.HasCameraTextures)
                {
                    _opaqueGammaCamTexScratch.Add(d);
                    _urpCamTexGammaUsesOpaque |= MaterialUsesCameraOpaque(mat);
                    _urpCamTexGammaDepthViews |= mat.DepthViews;
                }
                else
                {
                    _opaqueGammaRegularScratch.Add(d);
                }
            }

            _urpSplitCacheVersion = _unifiedCacheVersion;
        }

        internal readonly record struct PreparationStages(bool CacheHit, double ProfilerMs,
            double TargetsAndViewMs, double CacheValidationAndPatchMs, double ListsAndResidencyMs, double ContextMs);
        internal bool MeasurePreparationStages { get; set; }
        internal PreparationStages LastPreparationStages { get; private set; }

        private bool MatchesUnifiedDrawListCache(
            IReadOnlyList<Scene3DShaderDraw> draws,
            Scene3DShaderRenderOptions options,
            NumericsVector3 eye,
            float far,
            long? drawListRevision,
            CancellationToken token)
        {
            if (!_unifiedCacheValid
                || _unifiedCacheDrawCount != draws.Count
                || _unifiedCacheResourceRevision != _shadowResourceRevision
                || _unifiedCacheEnableShadows != options.EnableShadows
                || _unifiedCacheEnableFog != options.EnableFog
                || _unifiedCacheEnableGpuCull != options.EnableGpuOcclusionCulling
                || _unifiedCacheUsesMultiDrawIndirect != UsesMultiDrawIndirect
                || _unifiedCacheUsesFallbackMdi != UsesFallbackMdi
                || _unifiedCacheUsesBindlessMdi != UsesBindlessMdi
                || _unifiedCacheUsesInstancing != UsesInstancedDrawing)
            {
                if (_unifiedCacheValid)
                {
                    UnifiedIncrementalRejectionsCacheInvalid++;
                }
                return false;
            }

            bool camRelFogDirty = _unifiedCacheHasCameraRelativeFog
                && (_unifiedCacheEye != eye || _unifiedCacheFar != far);

            bool sameRevision = drawListRevision.HasValue
                && _unifiedCacheDrawListRevision.HasValue
                && drawListRevision.Value == _unifiedCacheDrawListRevision.Value
                && ReferenceEquals(draws, _unifiedCacheSourceRef);
            if (!sameRevision)
            {
                ReadOnlySpan<Scene3DShaderDraw> contiguous = draws switch
                {
                    Scene3DShaderDraw[] array => array,
                    List<Scene3DShaderDraw> list => CollectionsMarshal.AsSpan(list),
                    _ => default
                };
                bool valid = TryCollectUnifiedDrawChanges(draws, contiguous, far, camRelFogDirty);
                token.ThrowIfCancellationRequested();
                if (!valid) return false;
                if (_unifiedDirtySources.Count != 0)
                {
                    ApplyIncrementalUnifiedTransformUpdate(draws, contiguous, drawListRevision, options.EnableFog, eye, far, camRelFogDirty);
                    return true;
                }
            }

            if (camRelFogDirty)
            {
                token.ThrowIfCancellationRequested();
                UnifiedIncrementalUpdateAttempts++;
                if (!ApplyCameraRelativeFogIncrementalUpdate(eye, far)) return false;
                UnifiedIncrementalUpdateHits++;
                LastFrameUnifiedDrawListCacheMode = UnifiedDrawListCacheMode.IncrementalUpdate;
                LastFrameUsedIncrementalSceneUpdate = true;
            }
            else
            {
                LastFrameUnifiedDrawListCacheMode = UnifiedDrawListCacheMode.ExactCacheHit;
            }
            if (!sameRevision)
            {
                _unifiedCacheDrawListRevision = drawListRevision;
                _unifiedCacheSourceRef = draws;
            }
            return true;
        }

        private Scene3DShaderFrame RenderUnifiedScene(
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
            Scene3DShaderRenderOptions options,
            long? drawListRevision)
        {
            using (_device.EnterContextScope())
            {
                SwitchTimingPhase(FrameTimingPhase.Preparation);
                long preparationStart = Stopwatch.GetTimestamp();
                LastPreparationStages = default;
                options = options with
                {
                    EnableFog = options.EnableFog && _postFxIsolationMask.IsEnabled(PostFxEffectFlags.Fog),
                    EnableVolumetricFog = options.EnableFog && _postFxIsolationMask.IsEnabled(PostFxEffectFlags.VolumetricFog)
                };
                GpuFrameProfiler? profiler = null;
                if (options.MeasureGpuTime)
                {
                    if (_gpuProfiler == null)
                    {
                        _gpuProfiler = GpuFrameProfiler.Create(_device);
                        _gpuProfiler.RetainCompletedSamples = _retainCompletedGpuSamples;
                        _gpuProfiler.PerFrameCalibration = _gpuPerFrameCalibration;
                    }
                    profiler = _gpuProfiler.Begin();
                }
                long afterProfiler = MeasurePreparationStages ? Stopwatch.GetTimestamp() : 0;
                using var measurement = new FrameMeasurement(profiler);
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                _readback.UpdateReadbackStorage(width, height, options);
                EnsureTargets(width, height, unifiedMode: true);
                if (options.Highlights is not { Count: > 0 })
                    TickHighlightIdleRetention();
                bool unifiedTargetWasUninitialized = _initializedUnifiedTarget != _target;
                _initializedUnifiedTarget = _target;
                var (vpX, vpY, vpW, vpH, isSubRect) = ResolveCameraViewport(sceneLighting, width, height);
                var activeCam = sceneLighting?.Camera;
                int activeViewportCamId = ResolveActiveCameraId(activeCam);
                var activeViewportRect = (vpX, vpY, vpW, vpH);
                if (_cameraViewportRects.TryGetValue(activeViewportCamId, out var prevViewportRect))
                {
                    if (prevViewportRect != activeViewportRect)
                    {
                        NotifyViewportResize(vpX, vpY, vpW, vpH, activeViewportCamId);
                    }
                }
                else
                {
                    _cameraViewportRects[activeViewportCamId] = activeViewportRect;
                }
                uint clearFlags = activeCam?.ClearFlags ?? Scene3DCameraInfo.ClearFlagsSkybox;
                bool isOverlayPass = options.IsOverlayPass;
                bool preserveColorTarget = isOverlayPass || options.PreserveColorTarget;
                bool skipCameraGeometry = activeCam != null && activeCam.CullingMask == 0;
                bool allowSkyboxForCamera = !isOverlayPass && (activeCam == null || (options.EnableSkybox && clearFlags == Scene3DCameraInfo.ClearFlagsSkybox));
                long frameId = ++_frameId;
                LastFrameId = frameId;
                profiler?.SetFrameId(unchecked((ulong)frameId));
                TryRebindRestoredTextures();

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);

                bool anyOpaqueSamplesCamera = false;
                bool anyLinearOpaqueSamplesCamera = false;
                bool anyGammaOpaqueSamplesCamera = false;
                bool anyNonSplittableOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyRefractiveDraw = false;
                bool anyBuiltInScreenSpaceShadow = false;
                bool anyBuiltInLinearScreenSpaceShadow = false;
                bool anyUrpScreenSpaceShadow = false;
                bool anyHdrpForwardAo = false;
                bool anyUrpDepthNormalsMaterial = false;
                bool anyUrpSamplesCameraNormals = false;
                var depthViews = CameraDepthViews.None;
                bool anyForwardPlusMaterial = false;
                bool anyHdrpMaterial = false;
                bool anySrpMaterial = false;
                bool needsProbeAtlas = false;
                bool anyFallbackDraw = false;
                bool anyNonHdrpLitFallbackDraw = false;
                bool anyLitDraw = false;
                bool anyOpaqueLit = false;
                int nativeLinearCount = 0;
                bool instanceByMaterial;
                bool multiplePbrMeshes = false;
                bool hasCameraRelativeFog = false;
                var hdrpAuxTextures = HdrpAuxiliaryTextureMask.None;
                var hdrpShadowVariants = HdrpShadowBufferVariants.None;

                bool hdrpEnvironment = sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
                _residencyMinimaChanged = false;
                _rebuildResidencyDistances = _unifiedCacheEye != eye;
                long beforeMatch = MeasurePreparationStages ? Stopwatch.GetTimestamp() : 0;
                bool matches = _unifiedCacheHdrpEnvironment == hdrpEnvironment
                    && MatchesUnifiedDrawListCache(draws, options, eye, far, drawListRevision, token);
                long afterMatch = MeasurePreparationStages ? Stopwatch.GetTimestamp() : 0;
                if (matches)
                {
                    anyOpaqueSamplesCamera = _unifiedCacheAnyOpaqueSamplesCamera;
                    anyLinearOpaqueSamplesCamera = _unifiedCacheAnyLinearOpaqueSamplesCamera;
                    anyGammaOpaqueSamplesCamera = _unifiedCacheAnyGammaOpaqueSamplesCamera;
                    anyNonSplittableOpaqueSamplesCamera = _unifiedCacheAnyNonSplittableOpaqueSamplesCamera;
                    anyTransparentSamplesCamera = _unifiedCacheAnyTransparentSamplesCamera;
                    anyRefractiveDraw = _unifiedCacheAnyRefractiveDraw;
                    anyBuiltInScreenSpaceShadow = _unifiedCacheAnyBuiltInScreenSpaceShadow;
                    anyBuiltInLinearScreenSpaceShadow = _unifiedCacheAnyBuiltInLinearScreenSpaceShadow;
                    anyUrpScreenSpaceShadow = _unifiedCacheAnyUrpScreenSpaceShadow;
                    anyHdrpForwardAo = _unifiedCacheAnyHdrpForwardAo;
                    anyUrpDepthNormalsMaterial = _unifiedCacheAnyUrpDepthNormalsMaterial;
                    anyUrpSamplesCameraNormals = _unifiedCacheAnyUrpSamplesCameraNormals;
                    depthViews = _unifiedCacheDepthViews;
                    anyForwardPlusMaterial = _unifiedCacheAnyForwardPlusMaterial;
                    anyHdrpMaterial = _unifiedCacheAnyHdrpMaterial;
                    anySrpMaterial = _unifiedCacheAnySrpMaterial;
                    needsProbeAtlas = _unifiedCacheNeedsProbeAtlas;
                    anyFallbackDraw = _unifiedCacheAnyFallbackDraw;
                    anyNonHdrpLitFallbackDraw = _unifiedCacheAnyNonHdrpLitFallbackDraw;
                    anyLitDraw = _unifiedCacheAnyLitDraw;
                    anyOpaqueLit = _unifiedCacheAnyOpaqueLit;
                    nativeLinearCount = _unifiedCacheNativeLinearCount;
                    instanceByMaterial = _unifiedCacheInstanceByMaterial;
                    multiplePbrMeshes = _unifiedCacheMultiplePbrMeshes;
                    hdrpAuxTextures = _unifiedCacheHdrpAuxTextures;
                    hdrpShadowVariants = _unifiedCacheHdrpShadowVariants;
                    _hasHdrpForwardDepthEqual = _unifiedCacheHasHdrpForwardDepthEqual;
                    _hasHdrpDeferredDepthEqual = _unifiedCacheHasHdrpDeferredDepthEqual;
                    _hasHdrpDeferredRequiresPrepass = _unifiedCacheHasHdrpDeferredRequiresPrepass;
                    _hdrpDecalSettings = _unifiedCacheHdrpDecalSettings;
                    _hdrpSinglePassGBufferActive = false;
                    LastFrameSkippedHdrpDepthPrepass = false;
                    if (_rebuildResidencyDistances)
                    {
                        RefreshDrawResidency(eye);
                        _unifiedCacheEye = eye;
                    }
                    CommitFrameResidencySignals(cacheHit: !_rebuildResidencyDistances && !_residencyMinimaChanged);
                }
                else
                {
                    if (_unifiedCacheValid && _unifiedCacheHdrpEnvironment != hdrpEnvironment)
                    {
                        UnifiedIncrementalRejectionsCacheInvalid++;
                    }
                    LastFrameUnifiedDrawListCacheMode = UnifiedDrawListCacheMode.FullRebuild;
                    long materialPrepStart = Stopwatch.GetTimestamp();
                    BeginFrameResidencyTracking();
                    _visibleScratch.Clear();
                    _shadowCastersScratch.Clear();
                    _hdrpShadowCastersScratch.Clear();
                    _opaqueLinearScratch.Clear();
                    _opaqueDeferredScratch.Clear();
                    _builtinDeferredScratch.Clear();
                    _hdrpDeferredScratch.Clear();
                    _urpPostDeferredAddScratch.Clear();
                    _urpDBufferMeshDecalsScratch.Clear();
                    _urpGBufferMeshDecalsScratch.Clear();
                    _urpScreenSpaceMeshDecalsScratch.Clear();
                    _urpEmissiveMeshDecalsScratch.Clear();
                    _hdrpDecals.Clear();
                    _hdrpDistortionScratch.Clear();
                    _opaqueLinearSrcIdxScratch.Clear();
                    _opaqueDeferredSrcIdxScratch.Clear();
                    _builtinDeferredSrcIdxScratch.Clear();
                    _hdrpDeferredSrcIdxScratch.Clear();
                    _opaqueGammaSrcIdxScratch.Clear();
                    _shadowCastersSrcIdxScratch.Clear();
                    _hdrpShadowCastersSrcIdxScratch.Clear();
                    _transparentSrcIdxScratch.Clear();
                    _hdrpDecalsSrcIdxScratch.Clear();
                    _unifiedCameraRelativeFogSourceIndices.Clear();
                    _hdrpDecalSettings = null;
                    _hasHdrpForwardDepthEqual = false;
                    _hasHdrpDeferredDepthEqual = false;
                    _hasHdrpDeferredRequiresPrepass = false;
                    _hdrpSinglePassGBufferActive = false;
                    LastFrameSkippedHdrpDepthPrepass = false;
                    _opaqueGammaScratch.Clear();
                    _opaqueLinearRegularScratch.Clear();
                    _opaqueLinearCamTexScratch.Clear();
                    _opaqueGammaRegularScratch.Clear();
                    _opaqueGammaCamTexScratch.Clear();
                    _opaqueLinearStaticRegularScratch.Clear();
                    _opaqueLinearAnimRegularScratch.Clear();
                    _opaqueLinearStaticCamTexScratch.Clear();
                    _opaqueLinearAnimCamTexScratch.Clear();
                    _opaqueGammaStaticRegularScratch.Clear();
                    _opaqueGammaAnimRegularScratch.Clear();
                    _opaqueGammaStaticCamTexScratch.Clear();
                    _opaqueGammaAnimCamTexScratch.Clear();
                    _urpSplitCacheVersion = -1;
                    _staticAnimSplitCacheVersion = -1;
                    _staticAnimSplitForUrpSplitVersion = -1;
                    _transparentScratch.Clear();
                    _planarOnlyScratch.Clear();

                    bool canInstanceByMaterial = UsesFallbackMdi && UsesInstancedDrawing && !options.EnableGpuOcclusionCulling;
                    bool hasAnimatedOpaque = false;
                    bool hasAnimatedDeferredOpaque = false;
                    int firstPbrMeshSlot = -1;
                    int visiblePbrMaterials = 0;
                    int totalPbrOpaqueCount = 0;
                    int nonSharedVisiblePbrMaterials = 0;
                    int nonSharedOpaqueCount = 0;
                    var pbrCasters = hdrpEnvironment ? _hdrpShadowCastersScratch : _shadowCastersScratch;
                    var pbrCasterSrcIndices = hdrpEnvironment ? _hdrpShadowCastersSrcIdxScratch : _shadowCastersSrcIdxScratch;

                    if (_unifiedCacheDraws.Length < draws.Count)
                    {
                        Array.Resize(ref _unifiedCacheDraws, GrowCapacity(_unifiedCacheDraws.Length, draws.Count, 128));
                    }
                    if (_unifiedSourceSlots.Length < draws.Count)
                    {
                        Array.Resize(ref _unifiedSourceSlots, GrowCapacity(_unifiedSourceSlots.Length, draws.Count, 128));
                    }

                    for (int i = 0; i < draws.Count; i++)
                    {
                        var origDraw = draws[i];
                        _unifiedCacheDraws[i] = origDraw;
                        ref var srcSlot = ref _unifiedSourceSlots[i];
                        srcSlot = new UnifiedSourceSlotMap
                        {
                            PrimaryBucket = UnifiedPrimaryBucket.None,
                            PrimarySlot = -1,
                            ShadowCasterSlot = -1,
                            HdrpShadowCasterSlot = -1,
                            VisibleSlot = -1,
                            UrpPostDeferredAddSlot = -1,
                            ResidencyMaterialSlot = -1,
                            HdrpDistortionSlot = -1
                        };
                        var d = origDraw;
                        if (!TryGetMeshSlot(d.MeshKey, out int meshSlot))
                        {
                            continue;
                        }

                        if (d.PlanarPassOnly)
                        {
                            srcSlot.PrimaryBucket = UnifiedPrimaryBucket.PlanarOnly;
                            srcSlot.PrimarySlot = _planarOnlyScratch.Count;
                            _planarOnlyScratch.Add(d);
                            continue;
                        }

                        if (d.IsFallbackPbr)
                        {
                            if (!TryGetFallbackMaterial(d.MaterialKey, out var fbMat))
                            {
                                continue;
                            }

                            var fbCenter = ResidencyCenter(in d);
                            float fbDistSq = NumericsVector3.DistanceSquared(eye, fbCenter);
                            srcSlot.ResidencyMaterialSlot = fbMat.DenseSlot;
                            RecordFrameDrawResidency(d.MeshKey, d.MaterialKey, isFallbackPbr: true, fbMat.DenseSlot, fbDistSq);

                            if (options.EnableShadows && d.CastShadows != 0 && (!fbMat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                            {
                                pbrCasters.Add(d);
                                pbrCasterSrcIndices.Add(i);
                            }

                            if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                            {
                                continue;
                            }

                            anyFallbackDraw = true;
                            anyNonHdrpLitFallbackDraw |= fbMat.HdrpLit == null && !fbMat.IsLit;
                            anyLitDraw |= fbMat.IsLit;
                            anyRefractiveDraw |= fbMat.Transparent && IsRefractiveFallbackMaterial(fbMat);
                            if (options.EnableShadows && d.ReceiveShadows != 0)
                            {
                                srcSlot.VisibleSlot = _visibleScratch.Count;
                                _visibleScratch.Add(d);
                            }
                            if (fbMat.Transparent)
                            {
                                srcSlot.PrimaryBucket = UnifiedPrimaryBucket.Transparent;
                                _transparentScratch.Add(d);
                                _transparentSrcIdxScratch.Add(i);
                            }
                            else
                            {
                                if (canInstanceByMaterial)
                                {
                                    totalPbrOpaqueCount++;
                                    if (fbMat.LastOpaqueFrame != frameId)
                                    {
                                        fbMat.LastOpaqueFrame = frameId;
                                        visiblePbrMaterials++;
                                    }
                                    if (firstPbrMeshSlot < 0)
                                        firstPbrMeshSlot = meshSlot;
                                    multiplePbrMeshes |= firstPbrMeshSlot != meshSlot;

                                    if (_denseMeshes[meshSlot].SharedBuffers == null)
                                    {
                                        nonSharedOpaqueCount++;
                                        if (fbMat.DenseSlot >= _unifiedNonSharedMaterialFrames.Length)
                                        {
                                            Array.Resize(ref _unifiedNonSharedMaterialFrames, GrowCapacity(_unifiedNonSharedMaterialFrames.Length, fbMat.DenseSlot + 1, 64));
                                        }
                                        if (_unifiedNonSharedMaterialFrames[fbMat.DenseSlot] != frameId)
                                        {
                                            _unifiedNonSharedMaterialFrames[fbMat.DenseSlot] = frameId;
                                            nonSharedVisiblePbrMaterials++;
                                        }
                                    }
                                }
                                anyOpaqueLit |= fbMat.IsLit;
                                hasAnimatedOpaque |= d.HeightFog != null || _denseMeshes[meshSlot].IsMutableVertexStreams;
                                srcSlot.PrimaryBucket = UnifiedPrimaryBucket.OpaqueLinear;
                                _opaqueLinearScratch.Add(d);
                                _opaqueLinearSrcIdxScratch.Add(i);
                            }
                        }
                        else
                        {
                            if (!TryGetMaterial(d.MaterialKey, out var mat))
                            {
                                continue;
                            }

                            var matCenter = ResidencyCenter(in d);
                            float matDistSq = NumericsVector3.DistanceSquared(eye, matCenter);
                            srcSlot.ResidencyMaterialSlot = mat.DenseSlot;
                            RecordFrameDrawResidency(d.MeshKey, d.MaterialKey, isFallbackPbr: false, mat.DenseSlot, matDistSq);

                            if (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp)
                            {
                                if (options.EnableShadows
                                    && d.CastShadows != 0
                                    && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                                {
                                    _hdrpShadowCastersScratch.Add(d);
                                    _hdrpShadowCastersSrcIdxScratch.Add(i);
                                }
                            }
                            else if (options.EnableShadows && d.CastShadows != 0 && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                            {
                                _shadowCastersScratch.Add(d);
                                _shadowCastersSrcIdxScratch.Add(i);
                            }

                            if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                            {
                                continue;
                            }

                            if (mat.IsUnconfiguredVolumetricFogProxy)
                            {
                                continue;
                            }

                            if (d.HeightFog != null)
                            {
                                if (!options.EnableFog)
                                {
                                    continue;
                                }
                                if (d.HeightFog.CameraRelativeBasis is { } fogBasis)
                                {
                                    d = PlaceHeightFog(in d, fogBasis, eye, far);
                                    srcSlot.UsesCameraRelativePlacement = true;
                                hasCameraRelativeFog = true;
                                _unifiedCameraRelativeFogSourceIndices.Add(i);
                                }
                            }
                            else if (mat.RequiresHeightFogController)
                            {
                                continue;
                            }

                            if (options.EnableShadows && d.ReceiveShadows != 0)
                            {
                                srcSlot.VisibleSlot = _visibleScratch.Count;
                                _visibleScratch.Add(d);
                            }
                            anyForwardPlusMaterial |= mat.UsesForwardPlusBuffers;
                            anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                            anySrpMaterial |= mat.Scene.UniversalPipeline || mat.Scene.PipelineKind != RenderPipelineKind.BuiltIn;
                            anyUrpDepthNormalsMaterial |= !mat.Transparent && mat.UrpDepthNormalsPass != null;
                            anyUrpSamplesCameraNormals |= mat.UsesUrpCameraNormals;
                            depthViews |= mat.DepthViews;
                            needsProbeAtlas |= mat.UsesProbeAtlas;
                            hdrpAuxTextures |= mat.HdrpAuxiliaryTextures;
                            hdrpShadowVariants |= mat.HdrpShadowVariants;
                            if (!mat.IsHdrpDistortionOnly && !mat.Transparent && mat.RequiresHdrpDepthPrepass)
                            {
                                if (mat.CanUseSinglePassHdrpGBuffer)
                                    _hasHdrpDeferredDepthEqual = true;
                                else if (mat.IsDeferredGBuffer)
                                    _hasHdrpDeferredRequiresPrepass = true;
                                else
                                    _hasHdrpForwardDepthEqual = true;
                            }
                            _hdrpDecalSettings ??= mat.HdrpDBufferSettings;
                            anyRefractiveDraw |= mat.IsHdrpDistortionOnly
                                || mat.HdrpDistortionPass != null
                                || (mat.Transparent && mat.HasCameraTextures);
                            if (mat.IsHdrpDistortionOnly)
                            {
                                srcSlot.HdrpDistortionSlot = _hdrpDistortionScratch.Count;
                                _hdrpDistortionScratch.Add(d);
                            }
                            else
                            {
                                if (mat.HdrpDistortionPass != null)
                                {
                                    srcSlot.HdrpDistortionSlot = _hdrpDistortionScratch.Count;
                                    _hdrpDistortionScratch.Add(d);
                                }
                                if (mat.IsHdrpMeshDecal)
                                {
                                    srcSlot.PrimaryBucket = UnifiedPrimaryBucket.HdrpDecal;
                                    _hdrpDecals.Add(d);
                                    _hdrpDecalsSrcIdxScratch.Add(i);
                                }
                                else if (mat.IsUrpMeshDecal)
                                {
                                    if (mat.IsUrpDBufferMeshDecal)
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.UrpDBufferMeshDecal;
                                        srcSlot.PrimarySlot = _urpDBufferMeshDecalsScratch.Count;
                                        _urpDBufferMeshDecalsScratch.Add(d);
                                    }
                                    else if (mat.IsUrpGBufferMeshDecal)
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.UrpGBufferMeshDecal;
                                        srcSlot.PrimarySlot = _urpGBufferMeshDecalsScratch.Count;
                                        _urpGBufferMeshDecalsScratch.Add(d);
                                    }
                                    else if (mat.IsUrpScreenSpaceMeshDecal)
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.UrpScreenSpaceMeshDecal;
                                        srcSlot.PrimarySlot = _urpScreenSpaceMeshDecalsScratch.Count;
                                        _urpScreenSpaceMeshDecalsScratch.Add(d);
                                    }
                                    else if (mat.IsUrpEmissiveOnlyMeshDecal)
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.UrpEmissiveMeshDecal;
                                        srcSlot.PrimarySlot = _urpEmissiveMeshDecalsScratch.Count;
                                        _urpEmissiveMeshDecalsScratch.Add(d);
                                    }
                                    if (mat.HasCameraTextures)
                                    {
                                        anyOpaqueSamplesCamera = true;
                                        anyNonSplittableOpaqueSamplesCamera = true;
                                    }
                                }
                                else if (mat.Transparent)
                                {
                                    srcSlot.PrimaryBucket = UnifiedPrimaryBucket.Transparent;
                                    _transparentScratch.Add(d);
                                    _transparentSrcIdxScratch.Add(i);
                                    if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                                }
                                else if (mat.IsDeferredGBuffer)
                                {
                                    bool isAnimDef = d.HeightFog != null || mat.Scene.IsAnimated || _denseMeshes[meshSlot].IsMutableVertexStreams || mat.Scene.Geometry == ShaderPreviewGeometry.Particles;
                                    hasAnimatedOpaque |= isAnimDef;
                                    hasAnimatedDeferredOpaque |= isAnimDef;
                                    if (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp)
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.HdrpDeferred;
                                        _hdrpDeferredScratch.Add(d);
                                        _hdrpDeferredSrcIdxScratch.Add(i);
                                    }
                                    else if (mat.Scene.PipelineKind == RenderPipelineKind.BuiltIn)
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.BuiltinDeferred;
                                        _builtinDeferredScratch.Add(d);
                                        _builtinDeferredSrcIdxScratch.Add(i);
                                    }
                                    else
                                    {
                                        srcSlot.PrimaryBucket = UnifiedPrimaryBucket.OpaqueDeferred;
                                        _opaqueDeferredScratch.Add(d);
                                        _opaqueDeferredSrcIdxScratch.Add(i);
                                    }
                                    if (mat.Scene.PipelineKind == RenderPipelineKind.Urp && mat.PostDeferredAddPasses is { Length: > 0 })
                                    {
                                        srcSlot.UrpPostDeferredAddSlot = _urpPostDeferredAddScratch.Count;
                                        _urpPostDeferredAddScratch.Add(d);
                                    }
                                    if (mat.HasCameraTextures)
                                    {
                                        anyOpaqueSamplesCamera = true;
                                        anyNonSplittableOpaqueSamplesCamera = true;
                                    }
                                    if (mat.UsesScreenSpaceShadow && mat.Scene.PipelineKind == RenderPipelineKind.Urp)
                                    {
                                        anyUrpScreenSpaceShadow = true;
                                    }
                                }
                                else if (mat.IsLinear)
                                {
                                    hasAnimatedOpaque |= d.HeightFog != null || mat.Scene.IsAnimated || _denseMeshes[meshSlot].IsMutableVertexStreams || mat.Scene.Geometry == ShaderPreviewGeometry.Particles;
                                    srcSlot.PrimaryBucket = UnifiedPrimaryBucket.OpaqueLinear;
                                    _opaqueLinearScratch.Add(d);
                                    _opaqueLinearSrcIdxScratch.Add(i);
                                    nativeLinearCount++;
                                    anyHdrpForwardAo |= mat.UsesHdrpAmbientOcclusion;
                                    if (mat.HasCameraTextures)
                                    {
                                        anyOpaqueSamplesCamera = true;
                                        anyLinearOpaqueSamplesCamera = true;
                                    }
                                    if (mat.UsesScreenSpaceShadow && mat.Scene.PipelineKind == RenderPipelineKind.BuiltIn)
                                    {
                                        anyBuiltInScreenSpaceShadow = true;
                                        anyBuiltInLinearScreenSpaceShadow = true;
                                    }
                                    else if (mat.UsesScreenSpaceShadow && mat.Scene.PipelineKind == RenderPipelineKind.Urp)
                                    {
                                        anyUrpScreenSpaceShadow = true;
                                    }
                                }
                                else
                                {
                                    hasAnimatedOpaque |= d.HeightFog != null || mat.Scene.IsAnimated || _denseMeshes[meshSlot].IsMutableVertexStreams || mat.Scene.Geometry == ShaderPreviewGeometry.Particles;
                                    srcSlot.PrimaryBucket = UnifiedPrimaryBucket.OpaqueGamma;
                                    _opaqueGammaScratch.Add(d);
                                    _opaqueGammaSrcIdxScratch.Add(i);
                                    if (mat.HasCameraTextures)
                                    {
                                        anyOpaqueSamplesCamera = true;
                                        anyGammaOpaqueSamplesCamera = true;
                                    }
                                    if (mat.UsesScreenSpaceShadow)
                                    {
                                        if (mat.Scene.PipelineKind == RenderPipelineKind.Urp)
                                            anyUrpScreenSpaceShadow = true;
                                        else
                                            anyBuiltInScreenSpaceShadow = true;
                                    }
                                }
                            }
                        }
                    }

                    if (!hdrpEnvironment && anyHdrpMaterial)
                    {
                        // The material can identify HDRP even when the scene has no pipeline metadata.
                        var shadowCastersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
                        var shadowSrcSpan = CollectionsMarshal.AsSpan(_shadowCastersSrcIdxScratch);
                        for (int sc = 0; sc < shadowCastersSpan.Length; sc++)
                        {
                            if (shadowCastersSpan[sc].IsFallbackPbr)
                            {
                                _hdrpShadowCastersScratch.Add(shadowCastersSpan[sc]);
                                _hdrpShadowCastersSrcIdxScratch.Add(shadowSrcSpan[sc]);
                            }
                        }
                    }
                    LastFrameMaterialPrepMilliseconds = Stopwatch.GetElapsedTime(materialPrepStart).TotalMilliseconds;
                    long sortBatchStart = Stopwatch.GetTimestamp();
                    SortOpaqueDrawsRadix(_shadowCastersScratch, isShadowPass: true, srcIndices: _shadowCastersSrcIdxScratch);
                    SortOpaqueDrawsRadix(_hdrpShadowCastersScratch, isShadowPass: true, srcIndices: _hdrpShadowCastersSrcIdxScratch);
                    // Compare per-object data with the transform table and one constant buffer per material.
                    long instancedOpaqueCount = multiplePbrMeshes ? nonSharedOpaqueCount : totalPbrOpaqueCount;
                    long instancedVisibleMaterials = multiplePbrMeshes ? nonSharedVisiblePbrMaterials : visiblePbrMaterials;
                    instanceByMaterial = canInstanceByMaterial &&
                        instancedOpaqueCount * (FallbackMdiDrawData.SizeInBytes - FallbackInstanceData.SizeInBytes) >
                        instancedVisibleMaterials * AlignCbRingSize(FallbackObjectCb.SizeInBytes);
                    SortOpaqueDrawsRadix(_opaqueLinearScratch, instanceByMaterial: instanceByMaterial && !multiplePbrMeshes, srcIndices: _opaqueLinearSrcIdxScratch);
                    SortOpaqueDrawsRadix(_opaqueDeferredScratch, srcIndices: _opaqueDeferredSrcIdxScratch);
                    SortOpaqueDrawsRadix(_builtinDeferredScratch, srcIndices: _builtinDeferredSrcIdxScratch);
                    SortOpaqueDrawsRadix(_hdrpDeferredScratch, srcIndices: _hdrpDeferredSrcIdxScratch);
                    SortOpaqueDrawsRadix(_opaqueGammaScratch, srcIndices: _opaqueGammaSrcIdxScratch);
                    SortTransparentScratchWithSourceIndices();
                    SortHdrpDecalsWithSourceIndices();
                    LastFrameSortAndBatchMilliseconds = Stopwatch.GetElapsedTime(sortBatchStart).TotalMilliseconds;

                    _unifiedCacheDrawCount = draws.Count;
                    _unifiedCacheSourceRef = draws;
                    _unifiedCacheDrawListRevision = drawListRevision;
                    _unifiedCacheResourceRevision = _shadowResourceRevision;
                    _unifiedCacheEnableShadows = options.EnableShadows;
                    _unifiedCacheEnableFog = options.EnableFog;
                    _unifiedCacheEnableGpuCull = options.EnableGpuOcclusionCulling;
                    _unifiedCacheUsesMultiDrawIndirect = UsesMultiDrawIndirect;
                    _unifiedCacheUsesFallbackMdi = UsesFallbackMdi;
                    _unifiedCacheUsesBindlessMdi = UsesBindlessMdi;
                    _unifiedCacheUsesInstancing = UsesInstancedDrawing;
                    _unifiedCacheHasCameraRelativeFog = hasCameraRelativeFog;
                    _unifiedCacheEye = eye;
                    _unifiedCacheFar = far;
                    _unifiedCacheAnyOpaqueSamplesCamera = anyOpaqueSamplesCamera;
                    _unifiedCacheAnyLinearOpaqueSamplesCamera = anyLinearOpaqueSamplesCamera;
                    _unifiedCacheAnyGammaOpaqueSamplesCamera = anyGammaOpaqueSamplesCamera;
                    _unifiedCacheAnyNonSplittableOpaqueSamplesCamera = anyNonSplittableOpaqueSamplesCamera;
                    _unifiedCacheAnyTransparentSamplesCamera = anyTransparentSamplesCamera;
                    _unifiedCacheAnyRefractiveDraw = anyRefractiveDraw;
                    _unifiedCacheAnyBuiltInScreenSpaceShadow = anyBuiltInScreenSpaceShadow;
                    _unifiedCacheAnyBuiltInLinearScreenSpaceShadow = anyBuiltInLinearScreenSpaceShadow;
                    _unifiedCacheAnyUrpScreenSpaceShadow = anyUrpScreenSpaceShadow;
                    _unifiedCacheAnyHdrpForwardAo = anyHdrpForwardAo;
                    _unifiedCacheAnyUrpDepthNormalsMaterial = anyUrpDepthNormalsMaterial;
                    _unifiedCacheAnyUrpSamplesCameraNormals = anyUrpSamplesCameraNormals;
                    _unifiedCacheDepthViews = depthViews;
                    _unifiedCacheAnyForwardPlusMaterial = anyForwardPlusMaterial;
                    _unifiedCacheAnyHdrpMaterial = anyHdrpMaterial;
                    _unifiedCacheHdrpEnvironment = hdrpEnvironment;
                    _unifiedCacheAnySrpMaterial = anySrpMaterial;
                    _unifiedCacheNeedsProbeAtlas = needsProbeAtlas;
                    _unifiedCacheAnyFallbackDraw = anyFallbackDraw;
                    _unifiedCacheAnyNonHdrpLitFallbackDraw = anyNonHdrpLitFallbackDraw;
                    _unifiedCacheAnyLitDraw = anyLitDraw;
                    _unifiedCacheAnyOpaqueLit = anyOpaqueLit;
                    _unifiedCacheNativeLinearCount = nativeLinearCount;
                    _unifiedCacheInstanceByMaterial = instanceByMaterial;
                    _unifiedCacheMultiplePbrMeshes = multiplePbrMeshes;
                    _unifiedCacheHdrpAuxTextures = hdrpAuxTextures;
                    _unifiedCacheHdrpShadowVariants = hdrpShadowVariants;
                    _unifiedCacheHasHdrpForwardDepthEqual = _hasHdrpForwardDepthEqual;
                    _unifiedCacheHasHdrpDeferredDepthEqual = _hasHdrpDeferredDepthEqual;
                    _unifiedCacheHasHdrpDeferredRequiresPrepass = _hasHdrpDeferredRequiresPrepass;
                    _unifiedCacheHdrpDecalSettings = _hdrpDecalSettings;
                    _unifiedCacheHasAnimatedOpaque = hasAnimatedOpaque;
                    _unifiedCacheHasAnimatedDeferredOpaque = hasAnimatedDeferredOpaque;
                    _unifiedCacheVersion++;
                    _unifiedTransformUpdateSeq++;
                    _unifiedCacheValid = true;
                    RebuildUnifiedIncrementalKeyMaps();
                    CommitFrameResidencySignals(cacheHit: false);
                }

                long beforeContext = MeasurePreparationStages ? Stopwatch.GetTimestamp() : 0;
                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                frameCtx.HasHdrpLitDraws = anyLitDraw && sceneLighting is { UseSceneLights: true };
                frameCtx.InstanceByMaterial = instanceByMaterial;
                frameCtx.MultiplePbrMeshes = multiplePbrMeshes;
                PopulateSceneFrameContext(frameCtx, frameId, view, renderProjection, eye, width, height, near, far, time, deltaTime,
                    sceneLighting, options, anyForwardPlusMaterial, anyHdrpMaterial, needsProbeAtlas, token);
                var environment = sceneLighting?.Environment;
                frameCtx.UseBuiltInStandard = !anySrpMaterial && environment?.UsesUniversalPipeline != true
                    && frameCtx.ResolvedHdrpFrameSettings == null
                    && (string.IsNullOrWhiteSpace(environment?.ActiveRenderPipeline)
                        || (RenderPipelineDetector.TryParseProjectPipelineHint(environment.ActiveRenderPipeline, out var kind)
                            && kind == RenderPipelineKind.BuiltIn));
                long prepared = Stopwatch.GetTimestamp();
                LastFramePreparationMilliseconds = Stopwatch.GetElapsedTime(preparationStart, prepared).TotalMilliseconds;
                if (MeasurePreparationStages)
                    LastPreparationStages = new PreparationStages(matches,
                        Stopwatch.GetElapsedTime(preparationStart, afterProfiler).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(afterProfiler, beforeMatch).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(beforeMatch, afterMatch).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(afterMatch, beforeContext).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(beforeContext, prepared).TotalMilliseconds);

                var rendered = _readback.AcquireViewportIndices() ?? AcquireRenderedSet();
                SwitchTimingPhase(FrameTimingPhase.CommandRecord);
                long drawStart = Stopwatch.GetTimestamp();
                profiler?.BeginDraw();

                // 1. Real-Time Shadow Pass (HDRP CSM + Punctual Atlases vs URP/Built-in 2048x2048 D32F)
                if (frameCtx.IsHdrpScene)
                {
                    ExecuteHdrpShadowPass(frameCtx, rendered, token);
                }
                else
                {
                    ExecuteDirectionalShadowPass(frameCtx, rendered, token);
                }

                // Reset per-frame post-FX diagnostic readiness flags before any pass executes.
                _bloomActiveLastFrame = false;
                _autoExposureActiveLastFrame = false;
                _dofActiveLastFrame = false;
                _motionBlurActiveLastFrame = false;
                LastFrameRefractionActive = false;
                _hasOpaqueReflectionSurface = false;

                bool ssaoAllowed = _postFxIsolationMask.IsEnabled(PostFxEffectFlags.Ssao);
                var activeEnvForPlan = frameCtx.SceneLighting?.Environment;
                bool hasExplicitNonPlanarPipeline = activeEnvForPlan != null
                    && (frameCtx.IsLightweightPipeline
                        || activeEnvForPlan.PipelineDescriptor?.Family is RenderPipelineFamily.BuiltIn or RenderPipelineFamily.Lwrp
                        || (activeEnvForPlan.CameraVolumes?.PipelineFamilyName is { Length: > 0 } pfn
                            && (pfn.Contains("BuiltIn", StringComparison.OrdinalIgnoreCase)
                                || pfn.Contains("Built-in", StringComparison.OrdinalIgnoreCase))));
                bool planarAllowed = !hasExplicitNonPlanarPipeline
                    && _postFxIsolationMask.IsEnabled(PostFxEffectFlags.PlanarReflections);
                bool ssrAllowed = _postFxIsolationMask.IsEnabled(PostFxEffectFlags.ScreenSpaceReflections);
                bool refractionAllowed = _postFxIsolationMask.IsEnabled(PostFxEffectFlags.Refraction);

                if (planarAllowed && HasAnyPlanarReflectionProbe())
                {
                    RenderPlanarReflectionPass(frameCtx, token);
                }

                // Clear depth (& color unless preserving the base camera target for an overlay stack pass)
                var urpSettingsForFrame = frameCtx.IsHdrpScene ? null : frameCtx.ResolvedUrpSettings;
                var urpFeaturesForFrame = frameCtx.IsHdrpScene ? null : frameCtx.ResolvedUrpFeatures;
                bool urpNeedsDepthTexture = !frameCtx.IsHdrpScene
                    && (activeCam?.RequiresDepthTextureOption switch
                    {
                        1 => true,
                        0 => false,
                        _ => urpSettingsForFrame is { RequireDepthTexture: true }
                    } || HasUrpFullScreenRequirement(urpFeaturesForFrame, 1));
                bool urpNeedsOpaqueTexture = !frameCtx.IsHdrpScene
                    && (activeCam?.RequiresOpaqueTextureOption switch
                    {
                        1 => true,
                        0 => false,
                        _ => urpSettingsForFrame is { RequireOpaqueTexture: true }
                    } || HasUrpFullScreenRequirement(urpFeaturesForFrame, 4));
                bool urpNeedsNormalsTexture = !frameCtx.IsHdrpScene
                    && (anyUrpSamplesCameraNormals
                        || HasUrpFullScreenRequirement(urpFeaturesForFrame, 2));

                bool drawSkyboxEarly = anyOpaqueSamplesCamera && !isOverlayPass;
                if (preserveColorTarget)
                {
                    bool shouldClearDepth = isOverlayPass
                        ? (options.OverlayClearDepth || unifiedTargetWasUninitialized)
                        : (clearFlags != Scene3DCameraInfo.ClearFlagsNothing || unifiedTargetWasUninitialized);
                    if (shouldClearDepth)
                    {
                        _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);
                    }
                    if (unifiedTargetWasUninitialized)
                    {
                        _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                    }
                    if (anyOpaqueSamplesCamera)
                    {
                        _device.ClearBindings();
                        CopyTargetToOpaqueCopy();
                        CopyCameraDepth(depthViews);
                    }
                }
                else if (activeCam == null)
                {
                    _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);

                    if (drawSkyboxEarly)
                    {
                        bool skyRendered = false;
                        if (frameCtx.IsHdrpScene)
                        {
                            skyRendered = DrawHdrpSkyBackdrop(_target, default, frameCtx);
                        }
                        else
                        {
                            if (options.EnableSkybox && _skyboxMaterial != null)
                            {
                                skyRendered = DrawRealSkybox(_target, default, frameCtx, token);
                            }
                            if (!skyRendered)
                            {
                                DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, linearOutput: true, depthTarget: default);
                                skyRendered = true;
                            }
                        }
                        if (!skyRendered)
                        {
                            _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                        }

                        _device.ClearBindings();
                        CopyTargetToOpaqueCopy();
                        CopyCameraDepth(depthViews);
                    }
                    else
                    {
                        _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                    }
                }
                else
                {
                    bool shouldClearDepth = clearFlags != Scene3DCameraInfo.ClearFlagsNothing || unifiedTargetWasUninitialized;
                    if (shouldClearDepth)
                    {
                        _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);
                    }

                    if (clearFlags is Scene3DCameraInfo.ClearFlagsDepth or Scene3DCameraInfo.ClearFlagsNothing)
                    {
                        if (unifiedTargetWasUninitialized)
                        {
                            _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                        }
                    }
                    else
                    {
                        var camClearLinear = activeCam.ComputeClearColor(linearColorSpace: true);
                        var opaqueCamClear = new NumericsVector4(camClearLinear.X, camClearLinear.Y, camClearLinear.Z, 1f);
                        if (isSubRect)
                        {
                            _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                            DrawSkyBackdrop(
                                view,
                                renderProjection,
                                width,
                                height,
                                sceneLighting,
                                linearOutput: true,
                                depthTarget: default,
                                solidColorOverride: opaqueCamClear,
                                viewportX: vpX,
                                viewportY: vpY,
                                viewportWidth: vpW,
                                viewportHeight: vpH);
                        }
                        else
                        {
                            _device.ClearColor(_target, opaqueCamClear);
                        }

                        bool allowHdrpEarlyBackdrop = !isOverlayPass && frameCtx.IsHdrpScene;
                        if (drawSkyboxEarly && (allowSkyboxForCamera || allowHdrpEarlyBackdrop))
                        {
                            bool skyRendered = false;
                            if (frameCtx.IsHdrpScene)
                            {
                                skyRendered = DrawHdrpSkyBackdrop(_target, default, frameCtx);
                            }
                            else
                            {
                                if (_skyboxMaterial != null)
                                {
                                    skyRendered = DrawRealSkybox(_target, default, frameCtx, token);
                                }
                                if (!skyRendered && !(activeCam != null && ShouldPreserveCameraClearOnBlackFallbackSky(sceneLighting)))
                                {
                                    DrawSkyBackdrop(
                                        view,
                                        renderProjection,
                                        width,
                                        height,
                                        sceneLighting,
                                        linearOutput: true,
                                        depthTarget: default,
                                        solidColorOverride: null,
                                        viewportX: vpX,
                                        viewportY: vpY,
                                        viewportWidth: vpW,
                                        viewportHeight: vpH);
                                }
                            }
                        }
                    }

                    if (drawSkyboxEarly)
                    {
                        _device.ClearBindings();
                        CopyTargetToOpaqueCopy();
                        CopyCameraDepth(depthViews);
                    }
                }

                // 3. Prepare Fallback PBR Frame CB once if any fallback draw exists
                if (anyFallbackDraw)
                {
                    using (BeginTimingPhase(FrameTimingPhase.BufferUpload))
                    {
                        PrepareFallbackSceneFrameCb(frameCtx);
                    }
                }

                bool gpuCullActive = IsGpuOcclusionCullingActive(options);
                if (gpuCullActive && options.EnableAdaptiveOcclusionGating)
                {
                    int totalOpaqueCandidates = _opaqueLinearScratch.Count
                        + _opaqueGammaScratch.Count
                        + _opaqueDeferredScratch.Count
                        + _builtinDeferredScratch.Count
                        + _hdrpDeferredScratch.Count;
                    // A single opaque draw cannot occlude another draw; if the prior frame submitted
                    // <= 1 GPU-culled draw for this exact scene version, bypass occlusion culling
                    // until the scene changes.
                    if (totalOpaqueCandidates <= 1 || _adaptiveOcclusionBypassedCacheVersion == _unifiedCacheVersion)
                    {
                        gpuCullActive = false;
                        RecordGpuOcclusionAdaptiveBypass();
                    }
                }
                if (gpuCullActive)
                {
                    BeginGpuOcclusionFrame(frameCtx);
                }
                else
                {
                    InvalidateGpuOcclusionHistory();
                }

                bool litAo = ssaoAllowed && frameCtx.HasHdrpLitDraws && IsHdrpSsaoActive(frameCtx);
                frameCtx.HdrpLitContactShadows = frameCtx.HasHdrpLitDraws && options.EnableShadows
                    && frameCtx.HasHdrpVolumeState
                    && frameCtx.HdrpVolumeState.ContactShadows is { Enable: true, Opacity: > 1e-4f, Length: > 1e-4f };
                bool forwardAo = litAo || (ssaoAllowed && anyHdrpForwardAo && IsHdrpSsaoActive(frameCtx));
                bool needPostPrepassFullDepth = forwardAo || frameCtx.HdrpLitContactShadows;
                bool renderedForwardFullDepth = false;
                bool renderedDeferredFullDepth = false;

                if (frameCtx.IsHdrpScene)
                {
                    LastUrpDepthPrepassRan = false;
                    frameCtx.UrpDepthPrepassReady = false;
                    frameCtx.UrpSplitCameraTextureOpaques = false;
                    ExecuteHdrpCustomPassesAtPoint(0, frameCtx, rendered, token);
                    RenderHdrpPrepass(_opaqueLinearScratch, frameCtx, rendered, token,
                        needPostPrepassFullDepth, out renderedForwardFullDepth, out renderedDeferredFullDepth);
                }
                else
                {
                    RenderUrpPrepass(_opaqueLinearScratch, _opaqueDeferredScratch, frameCtx,
                        anyUrpDepthNormalsMaterial, anyUrpSamplesCameraNormals, anyUrpScreenSpaceShadow,
                        anyOpaqueSamplesCamera, anySrpMaterial, urpNeedsDepthTexture, urpNeedsNormalsTexture,
                        depthViews, token, _opaqueGammaScratch, skipCameraGeometry,
                        anyNonSplittableOpaqueSamplesCamera, anyLinearOpaqueSamplesCamera, anyGammaOpaqueSamplesCamera);
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRendering,
                        (int)UrpRenderPassEvent.BeforeRenderingOpaques,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                if (needPostPrepassFullDepth)
                {
                    bool needRemainingForward = !renderedForwardFullDepth && _opaqueLinearScratch.Count > 0;
                    bool needRemainingDeferred = !renderedDeferredFullDepth && _hdrpDeferredScratch.Count > 0;
                    if (needRemainingForward || needRemainingDeferred)
                    {
                        bool prevFullPrepass = _hdrpDecalFullPrepass;
                        _hdrpDecalFullPrepass = true;
                        try
                        {
                            if (gpuCullActive)
                            {
                                if (needRemainingForward)
                                    DrawOpaqueListGpuCulled(default, _opaqueLinearScratch, frameCtx, rendered, token, depthOnly: true);
                                if (needRemainingDeferred)
                                    DrawOpaqueListGpuCulled(default, _hdrpDeferredScratch, frameCtx, rendered, token, depthOnly: true);
                            }
                            else
                            {
                                if (needRemainingForward)
                                    DrawGeometryList(_opaqueLinearScratch, frameCtx, rendered, token, default, depthOnly: true);
                                if (needRemainingDeferred)
                                    DrawGeometryList(_hdrpDeferredScratch, frameCtx, rendered, token, default, depthOnly: true);
                            }
                            LastFrameHdrpDepthPrepassCount++;
                        }
                        finally
                        {
                            _hdrpDecalFullPrepass = prevFullPrepass;
                        }
                    }
                    if (frameCtx.HasHdrpLitDraws)
                        DrawHdrpLitDepth(frameCtx, token);
                    if (forwardAo)
                        RenderHdrpSsao(frameCtx);
                    if (frameCtx.HdrpLitContactShadows)
                    {
                        _device.ClearBindings();
                        CopyCameraDepth(CameraDepthViews.Texture2D);
                    }
                }
                bool ssrConfigured = ssrAllowed && frameCtx.AdvancedPostFx.HasSsr;
                frameCtx.HdrpLitSsr = ssrConfigured && anyOpaqueLit && frameCtx.HasHdrpLitDraws;
                if (frameCtx.HdrpLitSsr)
                    PrepareLitSsr(frameCtx);
                else if (!ssrConfigured)
                {
                    if (_litSsrTargets != null || _ssrDepthLevels != null)
                        ReleaseLitSsrTargets();
                }
                else
                    TickLitSsrIdleRetention();
                if (litAo || frameCtx.HdrpLitContactShadows || (frameCtx.HasHdrpLitDraws &&
                    (frameCtx.HdrpFog.Enabled || frameCtx.HdrpAutoExposureActive || frameCtx.PlanarReflectionReady || frameCtx.HdrpLitSsr)))
                    PrepareHdrpLitScreen(frameCtx);

                bool splitLinearCamTex = false;
                bool splitGammaCamTex = false;
                if (!frameCtx.IsHdrpScene && !skipCameraGeometry && frameCtx.UrpSplitCameraTextureOpaques)
                {
                    EnsureUrpCameraTextureOpaqueSplit();
                    splitLinearCamTex = _opaqueLinearCamTexScratch.Count > 0;
                    splitGammaCamTex = _opaqueGammaCamTexScratch.Count > 0;
                }
                var linearOpaqueList = splitLinearCamTex ? _opaqueLinearRegularScratch : _opaqueLinearScratch;
                var gammaOpaqueList = splitGammaCamTex ? _opaqueGammaRegularScratch : _opaqueGammaScratch;

                // Finish native opaque shading before Lit so that a surface receives each effect once.
                bool hasNativeOpaque = nativeLinearCount != 0 || _hdrpDeferredScratch.Count != 0
                    || _opaqueDeferredScratch.Count != 0 || _builtinDeferredScratch.Count != 0 || _opaqueGammaScratch.Count != 0;
                bool separateLit = hasNativeOpaque && (frameCtx.HdrpLitApv || frameCtx.HdrpLitSsr ||
                    (frameCtx.HasHdrpLitDraws && frameCtx.PlanarReflectionReady));
                int linearCount = separateLit
                    ? (splitLinearCamTex ? _urpLinearRegularNativeCount : nativeLinearCount)
                    : linearOpaqueList.Count;
                bool ranBuiltInLinearDepthPrePass = false;
                if (frameCtx.ShadowActive && anyBuiltInLinearScreenSpaceShadow && _opaqueLinearScratch.Count > 0)
                {
                    if (gpuCullActive)
                    {
                        DrawOpaqueListGpuCulled(default, _opaqueLinearScratch, frameCtx, rendered, token, isBuiltInDepthPrePass: true);
                        if (_opaqueGammaScratch.Count > 0)
                        {
                            DrawOpaqueListGpuCulled(default, _opaqueGammaScratch, frameCtx, rendered, token, isBuiltInDepthPrePass: true);
                        }
                        long hiZBuildStart = Stopwatch.GetTimestamp();
                        BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height,
                            IsReversedZProjection(in frameCtx.RenderProjection));
                        AddCullingMilliseconds(Stopwatch.GetElapsedTime(hiZBuildStart).TotalMilliseconds);
                        ExecuteScreenSpaceShadowCollector(frameCtx);
                        ranBuiltInLinearDepthPrePass = true;
                    }
                    else
                    {
                        DrawDepthPrePassForBuiltIn(_opaqueLinearScratch, frameCtx, token, skipUrpDepthNormals: true);
                        if (_opaqueGammaScratch.Count > 0)
                        {
                            DrawDepthPrePassForBuiltIn(_opaqueGammaScratch, frameCtx, token);
                        }
                        ExecuteScreenSpaceShadowCollector(frameCtx);
                    }
                }
                bool hasPreOpaqueHiZDepth = ranBuiltInLinearDepthPrePass;
                if (!hasPreOpaqueHiZDepth && gpuCullActive)
                {
                    bool preOpaqueDepthPopulated = !frameCtx.IsHdrpScene
                        ? frameCtx.UrpDepthPrepassReady
                        : (forwardAo || frameCtx.HdrpLitContactShadows
                            || (!LastFrameSkippedHdrpDepthPrepass && _visibleHdrpProjectorsScratch.Count == 0 && _hasHdrpForwardDepthEqual));
                    if (preOpaqueDepthPopulated)
                    {
                        long hiZPreOpaqueStart = Stopwatch.GetTimestamp();
                        BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height,
                            IsReversedZProjection(in frameCtx.RenderProjection));
                        AddCullingMilliseconds(Stopwatch.GetElapsedTime(hiZPreOpaqueStart).TotalMilliseconds);
                        hasPreOpaqueHiZDepth = true;
                    }
                }
                bool urpDeferredFirst = !frameCtx.IsHdrpScene && _opaqueDeferredScratch.Count > 0;
                bool separateAnimatedForHiZ = gpuCullActive
                    && !separateLit
                    && !hasPreOpaqueHiZDepth
                    && !skipCameraGeometry
                    && _unifiedCacheHasAnimatedOpaque
                    && !_unifiedCacheHasAnimatedDeferredOpaque
                    && !(frameCtx.ShadowActive && anyBuiltInScreenSpaceShadow && !frameCtx.ScreenSpaceShadowReady);
                if (separateAnimatedForHiZ)
                {
                    EnsureStaticAnimatedOpaqueSplit(splitLinearCamTex || splitGammaCamTex);
                    bool anyStaticRegular = _opaqueLinearStaticRegularScratch.Count > 0
                        || _opaqueGammaStaticRegularScratch.Count > 0
                        || _opaqueDeferredScratch.Count > 0
                        || _builtinDeferredScratch.Count > 0
                        || _hdrpDeferredScratch.Count > 0;
                    if (!anyStaticRegular)
                    {
                        separateAnimatedForHiZ = false;
                    }
                }

                if (gpuCullActive)
                {
                    long hiZSigStart = Stopwatch.GetTimestamp();
                    var hiZLinearList = separateAnimatedForHiZ ? _opaqueLinearStaticRegularScratch : linearOpaqueList;
                    var hiZGammaList = separateAnimatedForHiZ ? _opaqueGammaStaticRegularScratch : gammaOpaqueList;
                    int hiZLinearCount = separateAnimatedForHiZ ? _opaqueLinearStaticRegularScratch.Count : linearCount;
                    var producerSig = ComputeFrameHiZProducerSignature(
                        urpDeferredFirst,
                        skipCameraGeometry,
                        separateLit,
                        hiZLinearCount,
                        hiZLinearList,
                        hiZGammaList,
                        includeCamTexSplit: !separateAnimatedForHiZ && (splitLinearCamTex || splitGammaCamTex),
                        _opaqueLinearCamTexScratch,
                        _opaqueGammaCamTexScratch);
                    bool hasAnimInHiZ = !separateAnimatedForHiZ && _unifiedCacheHasAnimatedOpaque;
                    SetFrameHiZProducerSignature(frameCtx, producerSig, vpX, vpY, vpW, vpH, hasAnimInHiZ);
                    AddCullingMilliseconds(Stopwatch.GetElapsedTime(hiZSigStart).TotalMilliseconds);
                }

                if (!skipCameraGeometry && urpDeferredFirst)
                {
                    _lastDeferredGBufferLayout = DeferredGBufferLayout.None;
                    _lastDeferredGBufferLayouts = DeferredGBufferLayouts.None;
                    DrawDeferredOpaques(frameCtx, rendered, token,
                        urpDeferredOverride: _opaqueDeferredScratch,
                        builtinDeferredOverride: EmptyDrawList,
                        hdrpDeferredOverride: EmptyDrawList,
                        isMainCamera: true);
                    DrawUrpPostDeferredAddPasses(frameCtx, rendered, token);
                }

                if (!skipCameraGeometry)
                {
                    if (separateAnimatedForHiZ)
                    {
                        if (_opaqueLinearStaticRegularScratch.Count > 0)
                        {
                            DrawOpaqueListGpuCulled(_target, _opaqueLinearStaticRegularScratch, frameCtx, rendered, token,
                                useCurrentDepthHiZSinglePass: false);
                        }
                    }
                    else if (linearCount > 0)
                    {
                        if (gpuCullActive)
                            DrawOpaqueListGpuCulled(_target, linearOpaqueList, frameCtx, rendered, token,
                                useCurrentDepthHiZSinglePass: hasPreOpaqueHiZDepth, range: ..linearCount);
                        else
                            DrawUnifiedList(_target, linearOpaqueList, frameCtx, rendered, unifiedTransparentPass: false, token, ..linearCount);
                    }
                }

                if (!skipCameraGeometry)
                {
                    if (urpDeferredFirst)
                    {
                        if (_builtinDeferredScratch.Count > 0 || _hdrpDeferredScratch.Count > 0)
                        {
                            DrawDeferredOpaques(frameCtx, rendered, token,
                                urpDeferredOverride: EmptyDrawList,
                                builtinDeferredOverride: _builtinDeferredScratch,
                                hdrpDeferredOverride: _hdrpDeferredScratch,
                                isMainCamera: true);
                        }
                    }
                    else
                    {
                        _lastDeferredGBufferLayout = DeferredGBufferLayout.None;
                        _lastDeferredGBufferLayouts = DeferredGBufferLayouts.None;
                        DrawDeferredOpaques(frameCtx, rendered, token);
                    }
                }

                bool ranGammaInStaticPhase = false;
                if (separateAnimatedForHiZ && _opaqueGammaStaticRegularScratch.Count > 0)
                {
                    if (frameCtx.ShadowActive && anyBuiltInScreenSpaceShadow && !frameCtx.ScreenSpaceShadowReady)
                    {
                        DrawOpaqueListGpuCulled(default, _opaqueGammaScratch, frameCtx, rendered, token, isBuiltInDepthPrePass: true);
                        long hiZStaticGammaStart = Stopwatch.GetTimestamp();
                        BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height,
                            IsReversedZProjection(in frameCtx.RenderProjection));
                        AddCullingMilliseconds(Stopwatch.GetElapsedTime(hiZStaticGammaStart).TotalMilliseconds);
                        ExecuteScreenSpaceShadowCollector(frameCtx);
                    }
                    EnsureBuiltinGammaTarget(width, height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    DrawOpaqueListGpuCulled(_builtinGammaTarget, _opaqueGammaStaticRegularScratch, frameCtx, rendered, token);
                    ExecuteBuiltinGammaMergePass(_target, width, height);
                    ranGammaInStaticPhase = true;
                }

                if (separateAnimatedForHiZ)
                {
                    // Snapshot Hi-Z before animated opaques write depth so static cameras never trigger rescue on Time advance.
                    CaptureStaticOnlyHiZSnapshot(frameCtx);
                    if (_opaqueLinearAnimRegularScratch.Count > 0)
                    {
                        DrawUnifiedList(_target, _opaqueLinearAnimRegularScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                    }
                }

                bool urpSplitDepthCopyStale = false;
                bool urpSplitOpaqueCopyStale = false;
                if (splitLinearCamTex)
                {
                    _device.ClearBindings();
                    CopyCameraDepth(_urpCamTexLinearDepthViews | CameraDepthViews.Texture2D);
                    if (_urpCamTexLinearUsesOpaque)
                    {
                        CopyTargetToOpaqueCopy();
                    }
                    _device.ClearBindings();
                    if (gpuCullActive)
                    {
                        if (separateAnimatedForHiZ)
                        {
                            if (_opaqueLinearStaticCamTexScratch.Count > 0)
                            {
                                DrawOpaqueListGpuCulled(_target, _opaqueLinearStaticCamTexScratch, frameCtx, rendered, token,
                                    useCurrentDepthHiZSinglePass: true);
                            }
                            if (_opaqueLinearAnimCamTexScratch.Count > 0)
                            {
                                DrawUnifiedList(_target, _opaqueLinearAnimCamTexScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                            }
                        }
                        else
                        {
                            DrawOpaqueListGpuCulled(_target, _opaqueLinearCamTexScratch, frameCtx, rendered, token);
                        }
                    }
                    else
                    {
                        DrawUnifiedList(_target, _opaqueLinearCamTexScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                    }
                    urpSplitDepthCopyStale = true;
                    urpSplitOpaqueCopyStale = true;
                }

                if (ssaoAllowed && IsHdrpSsaoActive(frameCtx) && !frameCtx.HdrpSsaoReady)
                {
                    RenderHdrpSsao(frameCtx);
                }

                bool copiedUrpDepthBeforeGamma = false;
                if (!frameCtx.IsHdrpScene)
                {
                    if (ssaoAllowed && urpSettingsForFrame is { } urpAfterOp && IsUrpSsaoActive(urpAfterOp, urpFeaturesForFrame) && IsUrpSsaoAfterOpaque(urpAfterOp, urpFeaturesForFrame) && !frameCtx.UrpSsaoReady)
                    {
                        RenderUrpSsao(frameCtx, urpAfterOp);
                    }
                    bool hasPreSkyboxFeatures = HasUrpFeaturesInWindow(urpFeaturesForFrame, (int)UrpRenderPassEvent.BeforeRenderingOpaques + 1, (int)UrpRenderPassEvent.BeforeRenderingSkybox - 1);
                    if (hasPreSkyboxFeatures)
                    {
                        if ((urpNeedsDepthTexture && !frameCtx.UrpDepthPrepassReady) || urpSplitDepthCopyStale)
                        {
                            _device.ClearBindings();
                            CopyCameraDepth(depthViews | CameraDepthViews.Texture2D);
                            copiedUrpDepthBeforeGamma = true;
                            urpSplitDepthCopyStale = false;
                        }
                        if (urpSplitOpaqueCopyStale && urpNeedsOpaqueTexture)
                        {
                            _device.ClearBindings();
                            CopyTargetToOpaqueCopy();
                            urpSplitOpaqueCopyStale = false;
                        }
                    }
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRenderingOpaques + 1,
                        (int)UrpRenderPassEvent.BeforeRenderingSkybox - 1,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                // 5. Built-in Gamma Opaque Pass (+ optional Screen-Space Shadow Collector + ForwardAdd + GPU Merge into _hdrTarget)
                if (!skipCameraGeometry && _opaqueGammaScratch.Count > 0)
                {
                    bool ranBuiltInDepthPrePass = false;
                    if (!ranGammaInStaticPhase && frameCtx.ShadowActive && anyBuiltInScreenSpaceShadow && !frameCtx.ScreenSpaceShadowReady)
                    {
                        if (gpuCullActive)
                        {
                            DrawOpaqueListGpuCulled(default, _opaqueGammaScratch, frameCtx, rendered, token, isBuiltInDepthPrePass: true);
                            long hiZGammaStart = Stopwatch.GetTimestamp();
                            BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height,
                                IsReversedZProjection(in frameCtx.RenderProjection));
                            AddCullingMilliseconds(Stopwatch.GetElapsedTime(hiZGammaStart).TotalMilliseconds);
                            ExecuteScreenSpaceShadowCollector(frameCtx);
                            ranBuiltInDepthPrePass = true;
                        }
                        else
                        {
                            DrawDepthPrePassForBuiltIn(_opaqueGammaScratch, frameCtx, token);
                            ExecuteScreenSpaceShadowCollector(frameCtx);
                        }
                    }

                    if (separateAnimatedForHiZ)
                    {
                        if (_opaqueGammaAnimRegularScratch.Count > 0)
                        {
                            EnsureBuiltinGammaTarget(width, height);
                            _device.ClearBindings();
                            _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                            DrawUnifiedList(_builtinGammaTarget, _opaqueGammaAnimRegularScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                            ExecuteBuiltinGammaMergePass(_target, width, height);
                        }
                    }
                    else if (gammaOpaqueList.Count > 0)
                    {
                        EnsureBuiltinGammaTarget(width, height);
                        _device.ClearBindings();
                        _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                        if (gpuCullActive)
                        {
                            DrawOpaqueListGpuCulled(_builtinGammaTarget, gammaOpaqueList, frameCtx, rendered, token,
                                useCurrentDepthHiZSinglePass: ranBuiltInDepthPrePass || hasPreOpaqueHiZDepth);
                        }
                        else
                        {
                            DrawUnifiedList(_builtinGammaTarget, gammaOpaqueList, frameCtx, rendered, unifiedTransparentPass: false, token);
                        }
                        ExecuteBuiltinGammaMergePass(_target, width, height);
                    }

                    if (splitGammaCamTex)
                    {
                        _device.ClearBindings();
                        CopyCameraDepth(_urpCamTexGammaDepthViews | CameraDepthViews.Texture2D);
                        if (_urpCamTexGammaUsesOpaque)
                        {
                            CopyTargetToOpaqueCopy();
                        }
                        _device.ClearBindings();
                        EnsureBuiltinGammaTarget(width, height);
                        _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                        if (gpuCullActive)
                        {
                            if (separateAnimatedForHiZ)
                            {
                                if (_opaqueGammaStaticCamTexScratch.Count > 0)
                                {
                                    DrawOpaqueListGpuCulled(_builtinGammaTarget, _opaqueGammaStaticCamTexScratch, frameCtx, rendered, token,
                                        useCurrentDepthHiZSinglePass: true);
                                }
                                if (_opaqueGammaAnimCamTexScratch.Count > 0)
                                {
                                    DrawUnifiedList(_builtinGammaTarget, _opaqueGammaAnimCamTexScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                                }
                            }
                            else
                            {
                                DrawOpaqueListGpuCulled(_builtinGammaTarget, _opaqueGammaCamTexScratch, frameCtx, rendered, token);
                            }
                        }
                        else
                        {
                            DrawUnifiedList(_builtinGammaTarget, _opaqueGammaCamTexScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                        }
                        ExecuteBuiltinGammaMergePass(_target, width, height);
                        urpSplitDepthCopyStale = true;
                        urpSplitOpaqueCopyStale = true;
                    }
                }

                if (separateLit)
                {
                    _device.ClearBindings();
                    CopyCameraDepth(CameraDepthViews.Texture2D);
                    if (frameCtx.HdrpLitApv)
                        RenderAdaptiveProbeVolumePass(frameCtx);
                    if (frameCtx.PlanarReflectionReady)
                        RenderPlanarReflectionCompositePass(frameCtx);
                    if (frameCtx.HdrpLitSsr)
                        RenderAdvancedSsrPass(frameCtx);
                    var litTailList = splitLinearCamTex ? _opaqueLinearRegularScratch : _opaqueLinearScratch;
                    int litTailStart = splitLinearCamTex ? _urpLinearRegularNativeCount : nativeLinearCount;
                    if (litTailStart < litTailList.Count)
                    {
                        if (gpuCullActive)
                            DrawOpaqueListGpuCulled(_target, litTailList, frameCtx, rendered, token, range: litTailStart..);
                        else
                            DrawUnifiedList(_target, litTailList, frameCtx, rendered, unifiedTransparentPass: false, token, litTailStart..);
                    }
                }

                if (gpuCullActive)
                {
                    EndGpuOcclusionOpaquePasses(frameCtx);
                    if (options.EnableAdaptiveOcclusionGating)
                    {
                        int totalGpuCulledDraws = LastIndirectDrawCount + LastFrameMdiDrawCount;
                        if (totalGpuCulledDraws <= 1)
                        {
                            _adaptiveOcclusionBypassedCacheVersion = _unifiedCacheVersion;
                        }
                    }
                }

                var stageColorFormat = (options.UnifiedMode || _frameTargets.Linear)
                    ? PreviewTextureFormat.Rgba16Float
                    : PreviewTextureFormat.Rgba8Unorm;
                if (!skipCameraGeometry && HasActiveWalkAvatar)
                {
                    RenderWalkAvatarOpaquePass(_target, stageColorFormat, width, height, frameCtx);
                }

                if (!frameCtx.IsHdrpScene)
                {
                    bool hasPreTransparentFeatures = HasUrpFeaturesInWindow(urpFeaturesForFrame, (int)UrpRenderPassEvent.BeforeRenderingSkybox, (int)UrpRenderPassEvent.BeforeRenderingTransparents - 1);
                    bool skyReadsCameraTextures = options.EnableSkybox && _skyboxMaterial is { Scene.CameraTextures.Count: > 0 };
                    if (hasPreTransparentFeatures || skyReadsCameraTextures)
                    {
                        if (urpSplitDepthCopyStale
                            || (urpNeedsDepthTexture && !frameCtx.UrpDepthPrepassReady && (!copiedUrpDepthBeforeGamma || _opaqueGammaScratch.Count > 0)))
                        {
                            _device.ClearBindings();
                            CopyCameraDepth(depthViews | CameraDepthViews.Texture2D);
                            urpSplitDepthCopyStale = false;
                        }
                        if (urpSplitOpaqueCopyStale
                            && ((skyReadsCameraTextures && _skyboxMaterial != null && SkyboxUsesCameraOpaque(_skyboxMaterial))
                                || (urpNeedsOpaqueTexture && hasPreTransparentFeatures)))
                        {
                            _device.ClearBindings();
                            CopyTargetToOpaqueCopy();
                            urpSplitOpaqueCopyStale = false;
                        }
                    }
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRenderingSkybox,
                        (int)UrpRenderPassEvent.BeforeRenderingSkybox,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                // Render real scene skybox (or gradient backdrop) after opaques with Reversed-Z GEqual + ZWrite=false
                bool allowHdrpLateBackdrop = !isOverlayPass && frameCtx.IsHdrpScene;
                if (!drawSkyboxEarly && (allowSkyboxForCamera || allowHdrpLateBackdrop))
                {
                    if (frameCtx.IsHdrpScene)
                    {
                        DrawHdrpSkyBackdrop(_target, _depthTexture, frameCtx);
                    }
                    else
                    {
                        bool skyRendered = false;
                        if (options.EnableSkybox && _skyboxMaterial != null)
                        {
                            skyRendered = DrawRealSkybox(_target, _depthTexture, frameCtx, token);
                        }
                        if (!skyRendered && !(activeCam != null && ShouldPreserveCameraClearOnBlackFallbackSky(sceneLighting)))
                        {
                            DrawSkyBackdrop(
                                view,
                                renderProjection,
                                width,
                                height,
                                sceneLighting,
                                linearOutput: true,
                                depthTarget: _depthTexture,
                                solidColorOverride: null,
                                viewportX: vpX,
                                viewportY: vpY,
                                viewportWidth: vpW,
                                viewportHeight: vpH);
                        }
                    }
                }

                if (!frameCtx.IsHdrpScene)
                {
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRenderingSkybox + 1,
                        (int)UrpRenderPassEvent.BeforeRenderingTransparents - 1,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                // Post-opaque decal passes (HDRP ForwardEmissive; URP Screen-Space + ForwardEmissive projectors & mesh decals)
                if (frameCtx.IsHdrpScene)
                {
                    DrawHdrpDecalProjectorEmissive(frameCtx, token);
                }
                else if (!skipCameraGeometry)
                {
                    RenderUrpPostOpaqueDecals(frameCtx, token);
                }

                if (frameCtx.HdrpSubsurfaceActive)
                    RenderHdrpSubsurface(frameCtx);
                else
                    TickSubsurfaceIdleRetention();

                // 5.7 Optional Post-Opaque Advanced Effects: APV Spatial SH, Planar Reflection Composite, SSR, Volumetric Fog
                bool needPostOpaqueApv = frameCtx.ApvActive
                    && !frameCtx.HdrpLitApv
                    && _adaptiveProbeVolume is { IsValid: true, HasSpatialVariation: true }
                    && HasUnlightmappedOpaqueDraws();
                bool needPostOpaquePlanar = planarAllowed && frameCtx.PlanarReflectionReady && !frameCtx.HasHdrpLitDraws;
                bool needPostOpaqueSsr = ssrAllowed && frameCtx.AdvancedPostFx.HasSsr;
                bool needPostOpaqueVolumetricFog = options.EnableVolumetricFog && frameCtx.AdvancedPostFx.HasVolumetricFog;
                bool hasWalkTransparent = !skipCameraGeometry && HasActiveWalkAvatarTransparentBatches;
                bool deferVolumetricCompositeForTransparents = needPostOpaqueVolumetricFog && !skipCameraGeometry && (_transparentScratch.Count > 0 || hasWalkTransparent);
                bool copiedDepthForAdvanced = false;
                if (needPostOpaqueApv || needPostOpaquePlanar || needPostOpaqueSsr || needPostOpaqueVolumetricFog)
                {
                    _device.ClearBindings();
                    if (needPostOpaqueApv || needPostOpaquePlanar || (needPostOpaqueSsr && !frameCtx.HdrpLitSsr) || needPostOpaqueVolumetricFog)
                    {
                        CopyCameraDepth(CameraDepthViews.Texture2D);
                        copiedDepthForAdvanced = true;
                    }
                    if (needPostOpaqueApv)
                    {
                        RenderAdaptiveProbeVolumePass(frameCtx);
                    }
                    if (!frameCtx.IsHdrpScene && (needPostOpaquePlanar || needPostOpaqueSsr))
                        RenderReflectionSurfaces(frameCtx, transmission: false, token);
                    if (needPostOpaquePlanar)
                    {
                        RenderPlanarReflectionCompositePass(frameCtx);
                    }
                    if (needPostOpaqueSsr)
                    {
                        if (frameCtx.HdrpLitSsr)
                            RenderLitSsr(frameCtx);
                        else
                            RenderAdvancedSsrPass(frameCtx);
                    }
                    if (needPostOpaqueVolumetricFog)
                    {
                        RenderVolumetricFogPass(frameCtx, skipApply: deferVolumetricCompositeForTransparents);
                    }
                }
                if (!needPostOpaqueSsr && !(separateLit && frameCtx.HdrpLitSsr))
                {
                    _ssrHistoryValid = false;
                }
                if (!needPostOpaqueVolumetricFog)
                {
                    _volumetricFroxelHistoryValid = false;
                    _volumetricFogHasWrittenCurrent = false;
                    _volumetricFogHasPrevMedium = false;
                }

                // Optional GPU copy for refractive transparents/water, HDRP pyramids/normal buffer/motion vectors, or explicit URP opaque/depth texture requirements
                if (frameCtx.IsHdrpScene)
                {
                    var activeHdrpAux = hdrpAuxTextures | CollectActiveHdrpCustomPassAuxiliaryTextures(frameCtx, afterOpaqueOnly: true);
                    bool needNormal2D = (activeHdrpAux & HdrpAuxiliaryTextureMask.NormalBuffer2D) != 0;
                    bool needNormalArray = (activeHdrpAux & HdrpAuxiliaryTextureMask.NormalBufferArray) != 0;
                    if (needNormal2D || needNormalArray)
                    {
                        BuildHdrpNormalBuffer(frameCtx, needArray: needNormalArray);
                    }

                    bool needDepth2D = (activeHdrpAux & HdrpAuxiliaryTextureMask.DepthPyramid2D) != 0;
                    bool needDepthArray = (activeHdrpAux & HdrpAuxiliaryTextureMask.DepthPyramidArray) != 0;
                    if (needDepth2D || needDepthArray)
                    {
                        BuildHdrpDepthPyramid(frameCtx, needArray: needDepthArray);
                    }

                    RenderHdrpMotionVectors(frameCtx, token);
                    ExecuteHdrpCustomPassesAtPoint(5, frameCtx, rendered, token);

                    bool needColor2D = (activeHdrpAux & HdrpAuxiliaryTextureMask.ColorPyramid2D) != 0;
                    bool needColorArray = (activeHdrpAux & HdrpAuxiliaryTextureMask.ColorPyramidArray) != 0;
                    if (needColor2D || needColorArray)
                    {
                        BuildHdrpColorPyramid(frameCtx, needArray: needColorArray);
                    }

                    ExecuteHdrpCustomPassesAtPoint(7, frameCtx, rendered, token);
                    ExecuteHdrpCustomPassesAtPoint(6, frameCtx, rendered, token);
                    ExecuteHdrpCustomPassesAtPoint(4, frameCtx, rendered, token);
                }

                bool hasActiveGpuParticles = !skipCameraGeometry && HasActiveGpuParticleBatches();
                bool hasActiveWorldUi = !skipCameraGeometry && HasGpuUiBucket(Scene3D.Scene3DUiCanvasBucket.WorldSpace);
                bool hasActiveCameraUi = !skipCameraGeometry && HasGpuUiBucket(Scene3D.Scene3DUiCanvasBucket.ScreenSpaceCamera);
                if (hasActiveGpuParticles)
                {
                    PrepareGpuParticleFrameBuffers();
                }
                if (hasActiveWorldUi || hasActiveCameraUi)
                {
                    PrepareGpuUiFrameBuffers();
                }

                if (hasActiveGpuParticles || anyTransparentSamplesCamera || urpNeedsOpaqueTexture || urpNeedsDepthTexture)
                {
                    _device.ClearBindings();
                    if (hasActiveGpuParticles || anyTransparentSamplesCamera || urpNeedsOpaqueTexture)
                    {
                        CopyTargetToOpaqueCopy();
                    }
                    if (hasActiveGpuParticles || anyTransparentSamplesCamera || urpNeedsDepthTexture)
                    {
                        CopyCameraDepth(depthViews | ((hasActiveGpuParticles || urpNeedsDepthTexture) ? CameraDepthViews.Texture2D : CameraDepthViews.None));
                        if (hasActiveGpuParticles)
                        {
                            copiedDepthForAdvanced = true;
                        }
                    }
                }

                if (refractionAllowed && anyRefractiveDraw && RenderReflectionSurfaces(frameCtx, transmission: true, token))
                {
                    RenderScreenSpaceRefractionPass(frameCtx);
                }

                if (frameCtx.IsHdrpScene)
                {
                    ExecuteHdrpCustomPassesAtPoint(1, frameCtx, rendered, token);
                }
                else
                {
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRenderingTransparents,
                        (int)UrpRenderPassEvent.BeforeRenderingTransparents,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                if (!skipCameraGeometry && (_transparentScratch.Count > 0 || hasActiveGpuParticles || hasActiveWorldUi || hasWalkTransparent))
                {
                    if (_transparentScratch.Count > 0 || hasActiveGpuParticles || hasActiveWorldUi)
                    {
                        RenderStageCTransparentsParticlesAndWorldUi(frameCtx, rendered, hasActiveGpuParticles, hasActiveWorldUi, stageColorFormat, token);
                    }
                    if (hasWalkTransparent)
                    {
                        RenderWalkAvatarTransparentPass(_target, stageColorFormat, width, height, frameCtx);
                    }
                    if (deferVolumetricCompositeForTransparents && LastFrameVolumetricFogActive)
                    {
                        CompositeVolumetricFogOnTransparents(frameCtx, _target);
                    }
                }

                if (!frameCtx.IsHdrpScene)
                {
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRenderingTransparents + 1,
                        (int)UrpRenderPassEvent.BeforeRenderingPostProcessing - 1,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                // HDRP DistortionVectors (AccumulateDistortion + ApplyDistortion)
                if (frameCtx.IsHdrpScene && refractionAllowed)
                {
                    RenderHdrpDistortion(frameCtx, rendered, token);
                }

                if (hasActiveCameraUi)
                {
                    var (camUiX, camUiY, camUiW, camUiH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
                    RenderScreenSpaceCameraUiPass(_target, stageColorFormat, frameCtx, camUiX, camUiY, camUiW, camUiH);
                }

                LastFrameDrawMilliseconds = Stopwatch.GetElapsedTime(drawStart).TotalMilliseconds;
                long postProcessingStart = Stopwatch.GetTimestamp();
                profiler?.BeginPostProcessing();

                _preTonemapHdrReady = false;
                Half[]? prePostProcessingHdrRgba = null;
                bool capturePrePostHdr = options.CapturePrePostProcessingHdr
                    || options.DiagnosticMode == Scene3DDiagnosticBufferMode.PrePostProcessing;
                bool hasDiagnosticRequest = options.DiagnosticMode != Scene3DDiagnosticBufferMode.None || options.CaptureIdBuffers;
                if (!hasDiagnosticRequest && !capturePrePostHdr && _diagResourcesAllocated)
                {
                    ReleaseDiagnosticResources();
                }
                if (capturePrePostHdr)
                {
                    prePostProcessingHdrRgba = CaptureDiagnosticPrePostProcessing(width, height, options);
                }
                else if (_diagPrePostTarget.IsValid)
                {
                    ReleaseDiagnosticPrePostTarget();
                }

                if (options.SkipPostProcessing)
                {
                    CapturePreTonemapHdrTargetIfRequested(_target, width, height);
                    LastFramePostProcessingMilliseconds = Stopwatch.GetElapsedTime(postProcessingStart).TotalMilliseconds;
                    long skipCopyStart = Stopwatch.GetTimestamp();
                    profiler?.BeginOutput();
                    Half[]? skippedHdr = null;
                    if (options.CaptureHdrPixels)
                    {
                        using (BeginTimingPhase(FrameTimingPhase.ReadbackCopy))
                        {
                            skippedHdr = _readback.ReadRawHdrPixelsCopy(_target, width, height);
                        }
                    }
                    nint skippedSharedHandle = 0;
                    int skippedSlot = -1;
                    byte[] skippedPixels = Array.Empty<byte>();
                    OpenGlPreviewDevice.PresentSlot? skippedGlSlot = null;
                    if (!options.HasFollowingOverlay && (options.RequireCpuReadback || options.UseSharedPresent || HasExternalPresentTarget))
                    {
                        if (options.UseSharedPresent && _device is OpenGlPreviewDevice glSkip)
                        {
                            if (options.RequireCpuReadback)
                                throw new InvalidOperationException("Shared OpenGL presentation cannot request a CPU copy.");
                            skippedGlSlot = glSkip.AcquirePresentation(width, height);
                            SetExternalPresentTarget(skippedGlSlot.Target);
                        }
                        skippedPixels = ExecuteGpuAcesTonemapAndPresent(
                            _target,
                            width,
                            height,
                            frameId,
                            options,
                            frameCtx,
                            new Scene3DCameraColor(0f, 0f, 0f, Scene3DTonemapping.None, HdrGrading: false),
                            out skippedSharedHandle,
                            out skippedSlot,
                            passThroughGamma: false);
                        if (profiler is { NeedsOutputEnd: true })
                        {
                            profiler.EndOutputWithoutTransfer();
                        }
                    }
                    else
                    {
                        if (profiler is { NeedsOutputEnd: true })
                        {
                            profiler.EndOutputWithoutTransfer();
                        }
                        using (BeginTimingPhase(FrameTimingPhase.Submit))
                        {
                            if (_device is D3D11PreviewDevice d3d11Skip && LastFrameInstancedInstanceCount > FallbackInstanceData.MaxInstances)
                                d3d11Skip.Flush();
                            else
                                _device.SubmitOffscreenFrame();
                        }
                    }
                    LastFrameFinalCopyMilliseconds = Stopwatch.GetElapsedTime(skipCopyStart).TotalMilliseconds;
                    LastFrameGpuMetrics = profiler?.Complete();
                    FinalizeFrameTimingBreakdown(profiler);
                    return new Scene3DShaderFrame(
                        Width: width,
                        Height: height,
                        RgbaPixels: skippedPixels,
                        Depth: CaptureDiagnosticDepthBufferIfRequested(frameCtx, in projection, options),
                        RenderedItemIndices: rendered,
                        TransparentRgbaPixels: null,
                        TransparentDepth: null,
                        SharedPresentHandle: skippedSharedHandle,
                        PresentSlotIndex: skippedSlot,
                        IsUnifiedSceneFrame: true,
                        HdrRgbaPixels: skippedHdr,
                        ObjectIdBuffer: null,
                        MaterialIdBuffer: null,
                        PrePostProcessingHdrRgba: prePostProcessingHdrRgba,
                        ActiveDiagnosticMode: options.DiagnosticMode,
                        IsPreExposedHdr: frameCtx.IsHdrpScene)
                    {
                        ViewportBuffer = options.RetainViewportPixels ? _readback.FindViewportBuffer(skippedPixels) : null,
                        OpenGlPresentPacket = skippedGlSlot?.Publish()
                    };
                }

                if (!frameCtx.IsHdrpScene)
                {
                    ExecuteUrpRendererFeaturesForWindow(
                        (int)UrpRenderPassEvent.BeforeRenderingPostProcessing,
                        (int)UrpRenderPassEvent.BeforeRenderingPostProcessing,
                        frameCtx,
                        anyUrpDepthNormalsMaterial,
                        skipCameraGeometry,
                        token);
                }

                frameCtx.HdrpBloomTexture = default;
                _activeBloomDirtTexture = Scene3DAssetRef.Empty;
                _activeBloomDirtIntensity = 0f;
                if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.AutoExposure))
                {
                    frameCtx.HdrpAutoExposureActive = false;
                    frameCtx.HdrpAutoExposureStateTex = default;
                }

                Scene3DCameraColor? urpEvaluatedColor = null;
                Scene3DCameraColor? effectiveColor;
                if (frameCtx.HasHdrpVolumeState)
                {
                    effectiveColor = frameCtx.HdrpVolumeState.ToCameraColor(hdrGrading: true);
                }
                else
                {
                    urpEvaluatedColor = sceneLighting?.Environment?.EvaluateCameraColor(eye, sceneLighting.Camera);
                    // A serialized Unity camera without a post-processing stack resolves linear light
                    // directly to the output color space, even when its scene target is HDR.
                    if (urpEvaluatedColor == null && activeCam?.Source.IsValid == true)
                        urpEvaluatedColor = default(Scene3DCameraColor);
                    if (frameCtx.AdvancedPostFx.HasHdrpExtendedColorGrading)
                    {
                        var baseColor = urpEvaluatedColor ?? new Scene3DCameraColor(0f, 0f, 0f, Scene3DTonemapping.Aces, HdrGrading: true);
                        urpEvaluatedColor = baseColor with
                        {
                            WhiteBalanceState = frameCtx.AdvancedPostFx.WhiteBalance ?? baseColor.WhiteBalanceState,
                            LiftGammaGainState = frameCtx.AdvancedPostFx.LiftGammaGain ?? baseColor.LiftGammaGainState,
                            ShadowsMidtonesHighlightsState = frameCtx.AdvancedPostFx.ShadowsMidtonesHighlights ?? baseColor.ShadowsMidtonesHighlightsState,
                            ColorCurvesState = frameCtx.AdvancedPostFx.ColorCurves ?? baseColor.ColorCurvesState,
                            ChannelMixerState = frameCtx.AdvancedPostFx.ChannelMixer ?? baseColor.ChannelMixerState,
                            ColorLookupState = frameCtx.AdvancedPostFx.ColorLookup ?? baseColor.ColorLookupState,
                            PaniniProjectionState = frameCtx.AdvancedPostFx.PaniniProjection ?? baseColor.PaniniProjectionState
                        };
                    }
                    effectiveColor = urpEvaluatedColor;
                }

                PostFxEffectFlags availablePostFx = PostFxEffectFlags.Tonemapping | PostFxEffectFlags.ColorAdjustments;
                if (activeCam?.StopNaN == true || activeCam?.Hdrp?.StopNaNs == true || effectiveColor?.StopNaN == true || frameCtx.AdvancedPostFx.StopNaN)
                    availablePostFx |= PostFxEffectFlags.StopNaN;
                if (frameCtx.HdrpSsaoReady || frameCtx.UrpSsaoReady)
                    availablePostFx |= PostFxEffectFlags.Ssao;
                if (frameCtx.PlanarReflectionReady)
                    availablePostFx |= PostFxEffectFlags.PlanarReflections;
                if (frameCtx.AdvancedPostFx.HasSsr)
                    availablePostFx |= PostFxEffectFlags.ScreenSpaceReflections;
                if (frameCtx.AdvancedPostFx.HasVolumetricFog && options.EnableVolumetricFog)
                    availablePostFx |= PostFxEffectFlags.VolumetricFog;
                if (options.EnableFog && (frameCtx.ActiveFogMode != 0 || frameCtx.HdrpFog.Enabled))
                    availablePostFx |= PostFxEffectFlags.Fog;
                if (anyRefractiveDraw || _hdrpDistortionScratch.Count > 0)
                    availablePostFx |= PostFxEffectFlags.Refraction;
                if (frameCtx.AdvancedPostFx.HasMotionBlur || effectiveColor?.MotionBlurState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.MotionBlur;
                if (frameCtx.AdvancedPostFx.HasDof || effectiveColor?.DepthOfFieldState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.DepthOfField;
                if (frameCtx.HdrpAutoExposureActive || effectiveColor?.ExposureState is { IsAutoExposure: true })
                    availablePostFx |= PostFxEffectFlags.AutoExposure;
                if ((frameCtx.HasHdrpVolumeState && frameCtx.HdrpVolumeState.Bloom.Intensity > 0f) || effectiveColor?.Bloom is { Enabled: true, Intensity: > 0f })
                    availablePostFx |= PostFxEffectFlags.Bloom;
                if ((frameCtx.HasHdrpVolumeState && frameCtx.HdrpVolumeState.PaniniProjection is { IsActive: true })
                    || frameCtx.AdvancedPostFx.PaniniProjection is { IsActive: true }
                    || effectiveColor?.PaniniProjectionState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.PaniniProjection;
                if (frameCtx.AdvancedPostFx.LensDistortion.IsActive || effectiveColor?.LensDistortionState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.LensDistortion;
                if (frameCtx.AdvancedPostFx.ChromaticAberration.IsActive || effectiveColor?.ChromaticAberrationState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.ChromaticAberration;
                if (frameCtx.AdvancedPostFx.WhiteBalance.HasValue || effectiveColor?.WhiteBalanceState.HasValue == true)
                    availablePostFx |= PostFxEffectFlags.WhiteBalance;
                if (frameCtx.AdvancedPostFx.ChannelMixer is { IsIdentity: false } || effectiveColor?.ChannelMixerState is { IsIdentity: false })
                    availablePostFx |= PostFxEffectFlags.ChannelMixer;
                if (frameCtx.AdvancedPostFx.LiftGammaGain.HasValue || effectiveColor?.LiftGammaGainState.HasValue == true)
                    availablePostFx |= PostFxEffectFlags.LiftGammaGain;
                if (frameCtx.AdvancedPostFx.ShadowsMidtonesHighlights.HasValue || effectiveColor?.ShadowsMidtonesHighlightsState.HasValue == true)
                    availablePostFx |= PostFxEffectFlags.ShadowsMidtonesHighlights;
                if (frameCtx.AdvancedPostFx.HasSplitToning || effectiveColor?.SplitToningState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.SplitToning;
                if (frameCtx.AdvancedPostFx.ColorCurves is { HasAnyCurve: true } || effectiveColor?.ColorCurvesState is { HasAnyCurve: true })
                    availablePostFx |= PostFxEffectFlags.ColorCurves;
                if (frameCtx.AdvancedPostFx.ColorLookup is { IsActive: true } || effectiveColor?.ColorLookupState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.ColorLookup;
                if (HasActiveVignette(effectiveColor))
                    availablePostFx |= PostFxEffectFlags.Vignette;
                if (frameCtx.AdvancedPostFx.FilmGrain.IsActive || effectiveColor?.FilmGrainState is { IsActive: true })
                    availablePostFx |= PostFxEffectFlags.FilmGrain;
                if (frameCtx.AdvancedPostFx.Dithering || effectiveColor?.Dithering == true)
                    availablePostFx |= PostFxEffectFlags.Dithering;

                var postFxPlan = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(
                    frameCtx.PipelineKind,
                    frameCtx.PipelineMajorVersion,
                    frameCtx.PipelineMinorVersion,
                    frameCtx.IsPostProcessingV1,
                    availablePostFx,
                    _postFxIsolationMask,
                    frameCtx.IsLightweightPipeline);
                bool allowLensDistortion = false;
                bool allowChromaticAberration = false;
                int ldPlanIndex = -1;
                int caPlanIndex = -1;
                for (int pi = 0; pi < postFxPlan.Count; pi++)
                {
                    switch (postFxPlan[pi].PassId)
                    {
                        case SrpPostProcessPassId.LensDistortion:
                            allowLensDistortion = true;
                            ldPlanIndex = pi;
                            break;
                        case SrpPostProcessPassId.ChromaticAberration:
                            allowChromaticAberration = true;
                            caPlanIndex = pi;
                            break;
                    }
                }
                bool lensBeforeChromatic = ldPlanIndex < caPlanIndex;

                if (frameCtx.IsHdrpScene)
                {
                    ExecuteHdrpCustomPassesAtPoint((int)HdrpCustomPassInjectionPoint.BeforePostProcess, frameCtx, rendered, token);
                }

                bool copiedDepthForPostFx = copiedDepthForAdvanced && _transparentScratch.Count == 0 && !hasActiveGpuParticles && !hasActiveWorldUi && !hasActiveCameraUi;
                for (int pi = 0; pi < postFxPlan.Count; pi++)
                {
                    switch (postFxPlan[pi].PassId)
                    {
                        case SrpPostProcessPassId.StopNaN:
                            RenderPostFxStopNaNPass(frameCtx);
                            break;
                        case SrpPostProcessPassId.MotionBlur:
                            if (!copiedDepthForPostFx)
                            {
                                _device.ClearBindings();
                                CopyCameraDepth(CameraDepthViews.Texture2D);
                                copiedDepthForPostFx = true;
                            }
                            RenderPostFxMotionBlurPass(frameCtx);
                            break;
                        case SrpPostProcessPassId.DepthOfField:
                            if (!copiedDepthForPostFx)
                            {
                                _device.ClearBindings();
                                CopyCameraDepth(CameraDepthViews.Texture2D);
                                copiedDepthForPostFx = true;
                            }
                            RenderPostFxDofPass(frameCtx);
                            break;
                        case SrpPostProcessPassId.PaniniProjection:
                            var panini = (frameCtx.HasHdrpVolumeState ? frameCtx.HdrpVolumeState.PaniniProjection : null)
                                ?? frameCtx.AdvancedPostFx.PaniniProjection
                                ?? effectiveColor?.PaniniProjectionState;
                            if (panini is { IsActive: true } projectionState)
                            {
                                EnsurePostFxScratchTargets(width, height);
                                RenderPostFxPaniniPass(frameCtx, _target, _postFxHdrScratchA, projectionState);
                                _device.CopyColor(_postFxHdrScratchA, _target, resolveMultisample: false);
                            }
                            break;
                        case SrpPostProcessPassId.AutoExposure:
                            if (frameCtx.HasHdrpVolumeState)
                            {
                                RenderHdrpAutoExposure(frameCtx);
                            }
                            else if (urpEvaluatedColor?.ExposureState is { IsAutoExposure: true } expState)
                            {
                                RenderPostFxAutoExposureForVolume(frameCtx, expState);
                            }
                            break;
                        case SrpPostProcessPassId.Bloom:
                            if (frameCtx.HasHdrpVolumeState)
                            {
                                RenderHdrpBloom(frameCtx);
                            }
                            else if (urpEvaluatedColor is { Bloom.Enabled: true, Bloom.Intensity: > 0f } urpBloomColor)
                            {
                                // A camera's HDR target is independent of its grading LUT. Camera-less
                                // inspection renders use the dynamic range requested by the inspection stack.
                                bool ldrTarget = activeCam == null ? !urpBloomColor.HdrGrading : activeCam.AllowHdr == false;
                                RenderUrpBloom(frameCtx, urpBloomColor.Bloom, ldrTarget);
                            }
                            break;
                    }
                }

                _autoExposureActiveLastFrame = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
                _bloomActiveLastFrame = frameCtx.HdrpBloomTexture.IsValid;

                bool useUrpExtendedPostFx = !frameCtx.HasHdrpVolumeState
                    && (effectiveColor is { HasExtendedPostFx: true } || frameCtx.HdrpAutoExposureActive);

                var spatialHdr = RenderPostFxPreTonemapSpatialPasses(
                    frameCtx,
                    _target,
                    effectiveColor,
                    lensBeforeChromatic,
                    allowLensDistortion,
                    allowChromaticAberration);

                LastFramePostProcessingMilliseconds = Stopwatch.GetElapsedTime(postProcessingStart).TotalMilliseconds;
                long finalCopyStart = Stopwatch.GetTimestamp();
                profiler?.BeginOutput();

                Half[]? hdrPixels = null;
                if (options.CaptureHdrPixels)
                {
                    _device.ClearBindings();
                    using (BeginTimingPhase(FrameTimingPhase.ReadbackCopy))
                    {
                        hdrPixels = _readback.ReadRawHdrPixelsCopy(spatialHdr, width, height);
                    }
                }

                OpenGlPreviewDevice.PresentSlot? openGlSlot = null;
                if (!options.HasFollowingOverlay && options.UseSharedPresent && _device is OpenGlPreviewDevice gl)
                {
                    if (options.RequireCpuReadback)
                        throw new InvalidOperationException("Shared OpenGL presentation cannot request a CPU copy.");
                    openGlSlot = gl.AcquirePresentation(width, height);
                    SetExternalPresentTarget(openGlSlot.Target);
                }

                // Resolve the camera color after transparents into the shared or readback present target.
                nint sharedHandle;
                int presentSlotIndex;
                byte[] presentPixels;
                bool presentDiagnosticOverride = options.DiagnosticMode != Scene3DDiagnosticBufferMode.None
                    && options.DiagnosticMode != Scene3DDiagnosticBufferMode.PostPostProcessing;
                bool anyLinearTransparent = false;
                for (int ti = 0; ti < _transparentScratch.Count; ti++)
                {
                    var td = _transparentScratch[ti];
                    if (td.IsFallbackPbr || GetMaterialByKey(td.MaterialKey).IsLinear)
                    {
                        anyLinearTransparent = true;
                        break;
                    }
                }
                bool pureGammaNoTonemap = !frameCtx.IsHdrpScene
                    && !frameCtx.HasHdrpVolumeState
                    && !useUrpExtendedPostFx
                    && !frameCtx.AdvancedPostFx.HasAnyActiveEffect
                    && spatialHdr == _target
                    && _postFxIsolationMask.Equals(PostFxIsolationMask.All)
                    && !anyFallbackDraw
                    && !anyLinearTransparent
                    && nativeLinearCount == 0
                    && _opaqueDeferredScratch.Count == 0
                    && _hdrpDeferredScratch.Count == 0
                    && _opaqueGammaScratch.Count > 0
                    && !HasActiveWalkAvatar
                    && effectiveColor is not { Tonemapping: not Scene3DTonemapping.None };

                if (presentDiagnosticOverride)
                {
                    if (_capturePreTonemapHdrEnabled)
                    {
                        RunPostFxGradingTonemapPass(spatialHdr, default, width, height, frameCtx, effectiveColor,
                            options.PreserveOutputAlpha, outputLinearForFinalLdr: true, pureGammaNoTonemap, captureOnly: true);
                    }
                    presentPixels = ExecuteDiagnosticModeAndPresent(
                        frameCtx,
                        in projection,
                        frameId,
                        options,
                        token,
                        out sharedHandle,
                        out presentSlotIndex);
                }
                else if (options.HasFollowingOverlay || HasAfterPostProcessingPasses(frameCtx))
                {
                    // Later custom draws use the camera target. Keep linear color through those draws,
                    // then transfer it to the display without applying grading a second time.
                    EnsurePostFxScratchTargets(width, height);
                    RunPostFxGradingTonemapPass(spatialHdr, _postFxLinearScratch, width, height, frameCtx,
                        effectiveColor, options.PreserveOutputAlpha, outputLinearForFinalLdr: true, pureGammaNoTonemap);
                    if (_postFxIsolationMask.IsEnabled(PostFxEffectFlags.FilmGrain)
                        && (frameCtx.AdvancedPostFx.FilmGrain.IsActive || effectiveColor?.FilmGrainState is { IsActive: true }))
                    {
                        RunPostFxFinalLdrPass(_postFxLinearScratch, _target, width, height, frameCtx, effectiveColor,
                            inputIsLinear: true, pureGammaNoTonemap, options.PreserveOutputAlpha, keepLinear: true);
                    }
                    else
                    {
                        _device.CopyColor(_postFxLinearScratch, _target, resolveMultisample: false);
                    }
                    if (frameCtx.IsHdrpScene)
                    {
                        ExecuteHdrpCustomPassesAtPoint((int)HdrpCustomPassInjectionPoint.AfterPostProcess, frameCtx, rendered, token);
                    }
                    else
                    {
                        ExecuteUrpRendererFeaturesForWindow(
                            (int)UrpRenderPassEvent.BeforeRenderingPostProcessing + 1,
                            int.MaxValue, frameCtx, anyUrpDepthNormalsMaterial, skipCameraGeometry, token);
                    }

                    if (options.HasFollowingOverlay)
                    {
                        sharedHandle = 0;
                        presentSlotIndex = -1;
                        presentPixels = Array.Empty<byte>();
                    }
                    else
                    {
                        using var finalTarget = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
                        RunPostFxFinalLdrPass(_target, finalTarget.Texture, width, height, frameCtx, effectiveColor,
                            inputIsLinear: true, pureGammaNoTonemap, options.PreserveOutputAlpha, transferOnly: true);
                        RenderGpuUiOverlayPassIfActive(finalTarget.Texture, width, height, frameCtx);
                        sharedHandle = finalTarget.SharedHandle;
                        presentSlotIndex = finalTarget.Slot;
                        presentPixels = CompletePresentationTimed(finalTarget.Texture, width, height, options);
                    }
                }
                else
                {
                    presentPixels = frameCtx.HasHdrpVolumeState
                        ? ExecuteGpuHdrpTonemapAndPresent(
                            spatialHdr,
                            width,
                            height,
                            frameId,
                            options,
                            frameCtx,
                            out sharedHandle,
                            out presentSlotIndex)
                        : useUrpExtendedPostFx
                            ? ExecuteGpuUrpPostFxTonemapAndPresent(
                                spatialHdr,
                                width,
                                height,
                                frameId,
                                options,
                                frameCtx,
                                effectiveColor!.Value,
                                out sharedHandle,
                                out presentSlotIndex)
                            : ExecuteGpuAcesTonemapAndPresent(
                                spatialHdr,
                                width,
                                height,
                                frameId,
                                options,
                                frameCtx,
                                effectiveColor,
                                out sharedHandle,
                                out presentSlotIndex,
                                passThroughGamma: pureGammaNoTonemap);
                }
                float[] depthBuffer = CaptureDiagnosticDepthBufferIfRequested(frameCtx, in projection, options);
                int[]? objectIdBuffer = null;
                int[]? materialIdBuffer = null;
                if (hasDiagnosticRequest)
                {
                    CaptureDiagnosticIdBuffersIfRequested(frameCtx, options, token, out objectIdBuffer, out materialIdBuffer);
                }
                // Readback and shared presentation already submit the frame to the driver.
                if (!options.RequireCpuReadback && !options.UseSharedPresent && !HasExternalPresentTarget)
                {
                    if (profiler is { NeedsOutputEnd: true })
                    {
                        profiler.EndOutputWithoutTransfer();
                    }
                    using (BeginTimingPhase(FrameTimingPhase.Submit))
                    {
                        if (_device is D3D11PreviewDevice d3d11 && LastFrameInstancedInstanceCount > FallbackInstanceData.MaxInstances)
                            d3d11.Flush();
                        else
                            _device.SubmitOffscreenFrame();
                    }
                }
                else if (profiler is { NeedsOutputEnd: true })
                {
                    profiler.EndOutputWithoutTransfer();
                }
                LastFrameFinalCopyMilliseconds = Stopwatch.GetElapsedTime(finalCopyStart).TotalMilliseconds;
                LastFrameGpuMetrics = profiler?.Complete();
                FinalizeFrameTimingBreakdown(profiler);

                _prevFrameViewProj = frameCtx.ViewProj;
                _prevFrameEye = frameCtx.Eye;
                _hasPrevFrameViewProj = true;
                RecordWalkAvatarPrevFrameState();
                UpdateHasUnconvergedTemporalState(frameCtx);

                return new Scene3DShaderFrame(
                    Width: width,
                    Height: height,
                    RgbaPixels: presentPixels,
                    Depth: depthBuffer,
                    RenderedItemIndices: rendered,
                    TransparentRgbaPixels: null,
                    TransparentDepth: null,
                    SharedPresentHandle: sharedHandle,
                    PresentSlotIndex: presentSlotIndex,
                    IsUnifiedSceneFrame: true,
                    HdrRgbaPixels: hdrPixels,
                    ObjectIdBuffer: objectIdBuffer,
                    MaterialIdBuffer: materialIdBuffer,
                    PrePostProcessingHdrRgba: prePostProcessingHdrRgba,
                    ActiveDiagnosticMode: options.DiagnosticMode,
                    IsPreExposedHdr: frameCtx.IsHdrpScene)
                {
                    ViewportBuffer = options.RetainViewportPixels ? _readback.FindViewportBuffer(presentPixels) : null,
                    IsGpuOcclusionActive = LastGpuHiZBuildActive,
                    OpenGlPresentPacket = openGlSlot?.Publish()
                };
            }
        }

        private static bool SkyboxUsesCameraOpaque(CompiledSkyboxMaterial skybox)
        {
            var camTex = skybox.Scene.CameraTextures;
            foreach (string name in camTex)
            {
                if (name.Contains("Opaque", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Grab", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Color", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ShouldPreserveCameraClearOnBlackFallbackSky(Scene3DEffectiveLighting? sceneLighting)
        {
            if (sceneLighting is not { UsingSceneLights: true, Environment: { HasRenderSettings: true, SkyboxMaterial.IsValid: false } env })
            {
                return false;
            }
            if (sceneLighting.AmbientColor.LengthSquared() > 1e-6f)
            {
                return false;
            }
            if (env.AmbientMode is 1 or 3 && env.AmbientSkyColor.LengthSquared() > 1e-6f)
            {
                return false;
            }
            if (env.AmbientMode == 1
                && (env.AmbientEquatorColor.LengthSquared() > 1e-6f || env.AmbientGroundColor.LengthSquared() > 1e-6f))
            {
                return false;
            }
            if (env.AmbientProbeSh is { Length: > 0 } sh)
            {
                for (int i = 0; i < sh.Length; i++)
                {
                    if (float.IsFinite(sh[i]) && MathF.Abs(sh[i]) > 1e-3f)
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }
}

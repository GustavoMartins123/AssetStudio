using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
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
        // --- HDRP 14 Real-Time Shadow Atlases (Directional CSM + Punctual Spot/Point) ---

        private const int HdrpPunctualAtlasSize = 2048;
        private const int HdrpPunctualTileSize = 512;
        private const int HdrpPunctualGridDim = HdrpPunctualAtlasSize / HdrpPunctualTileSize;
        private const int HdrpMaxPunctualTiles = HdrpPunctualGridDim * HdrpPunctualGridDim;
        private const int HdrpMaxPointShadowLights = 2;
        private const int HdrpMaxTotalShadowSlots = 4 + HdrpMaxPunctualTiles;

        private static readonly Vec3[] HdrpPointFaceForwards =
        [
            new(1f, 0f, 0f),
            new(-1f, 0f, 0f),
            new(0f, 1f, 0f),
            new(0f, -1f, 0f),
            new(0f, 0f, 1f),
            new(0f, 0f, -1f)
        ];

        private readonly record struct HdrpCasterBounds(
            Vec3 Min,
            Vec3 Max,
            Vec3 Center,
            Vec3 Extent,
            bool IsAnimated);

        private readonly record struct HdrpPunctualCandidate(
            int VisibleIndex,
            int SourceIndex,
            Scene3DLightInfo Light,
            Vec3 PositionWS,
            Vec3 ForwardLH,
            float Score,
            bool IsPoint);

        private readonly record struct HdrpAllocatedPunctualShadow(
            int VisibleIndex,
            int SourceIndex,
            int TileBaseIndex,
            int ShadowSlotBase,
            int TileCount,
            Scene3DLightInfo Light,
            Vec3 PositionWS,
            Vec3 ForwardLH,
            float FovDeg,
            float NearPlane,
            float FarPlane,
            float NormalBias,
            float SlopeBias,
            ulong IntersectingCasterHash,
            bool AnyAnimatedCaster);

        private readonly record struct HdrpDirectionalShadowCacheKey(
            Mat4 View,
            Mat4 Projection,
            Vec3 Eye,
            Vec3 LightForwardLH,
            int TileSize,
            float NormalBias,
            float SlopeBias,
            EvaluatedHdrpShadowSettings Settings,
            ulong StaticCasterHash,
            int StaticCasterCount);

        private struct HdrpPunctualTileSlot
        {
            public bool Valid;
            public int SourceLightIndex;
            public int FaceIndex;
            public bool IsPoint;
            public Vec3 PositionWS;
            public Vec3 ForwardLH;
            public float FovDeg;
            public float NearPlane;
            public float FarPlane;
            public float SlopeBias;
            public ulong IntersectingCasterHash;
            public bool AnyAnimatedCaster;
            public float LastTime;
            public long LastUsedFrameId;
        }

        private struct HdrpCascadeCacheEntry
        {
            public bool Valid;
            public Vec3 LightForwardLH;
            public int TileSize;
            public float SlopeBias;
            public float HalfExtent;
            public float Cx;
            public float Cy;
            public float RawCasterMaxZ;
            public float NearWorldZ;
            public float FarWorldZ;
            public Vec3 OriginWS;
            public Mat4 OrthoRev;
            public ulong StaticCastersHash;
            public int StaticCasterCount;
            public ulong DynamicCastersHash;
            public int DynamicCasterCount;
            public bool HasStaticBackup;
            public float LastTime;
        }

        private static List<int>[] CreatePunctualIndexLists()
        {
            var lists = new List<int>[HdrpMaxPunctualTiles];
            for (int i = 0; i < lists.Length; i++)
            {
                lists[i] = new List<int>();
            }
            return lists;
        }

        private readonly List<Scene3DShaderDraw> _hdrpShadowCastersScratch = new();
        private HdrpCasterBounds[] _hdrpCasterBoundsScratch = [];
        private Vec3[] _hdrpShadowMinsScratch = [];
        private Vec3[] _hdrpShadowMaxsScratch = [];
        private CachedShadowCasterState[] _hdrpShadowCasterCache = [];
        private int[] _hdrpShadowDirtyIndicesScratch = [];
        private Vec3[] _hdrpShadowDirtyMinsScratch = [];
        private Vec3[] _hdrpShadowDirtyMaxsScratch = [];
        private readonly Scene3DFlatLbvh _hdrpShadowLbvh = new();
        private int _hdrpShadowLbvhCount;
        private ulong _hdrpShadowLbvhHash;
        private readonly List<int>[] _hdrpCascadeCulledIndices = [new(), new(), new(), new()];
        private readonly List<int>[] _hdrpCascadeStaticIndices = [new(), new(), new(), new()];
        private readonly List<int>[] _hdrpCascadeDynamicIndices = [new(), new(), new(), new()];
        private readonly List<int>[] _hdrpPunctualSphereIndices = CreatePunctualIndexLists();
        private readonly List<int> _hdrpPunctualFaceIndices = new();
        private readonly HdrpCascadeCacheEntry[] _hdrpCascadeCache = new HdrpCascadeCacheEntry[4];
        private readonly bool[] _hdrpCascadeCacheHitScratch = new bool[4];
        private readonly bool[] _hdrpCascadeDynamicOnlyScratch = new bool[4];
        private readonly ulong[] _hdrpCascadeStaticHashScratch = new ulong[4];
        private readonly ulong[] _hdrpCascadeDynamicHashScratch = new ulong[4];
        private readonly float[] _hdrpCascadeCxScratch = new float[4];
        private readonly float[] _hdrpCascadeCyScratch = new float[4];
        private readonly float[] _hdrpCascadeHalfExtentScratch = new float[4];
        private readonly float[] _hdrpCascadeTexelSizeScratch = new float[4];
        private readonly float[] _hdrpCascadeRawMaxZScratch = new float[4];
        private readonly float[] _hdrpCascadeNearZScratch = new float[4];
        private readonly float[] _hdrpCascadeFarZScratch = new float[4];
        private readonly float[] _hdrpCascadeLightFarScratch = new float[4];
        private readonly Vec3[] _hdrpCascadeOriginScratch = new Vec3[4];
        private readonly Mat4[] _hdrpCascadeOrthoRevScratch = new Mat4[4];
        internal int LastFrameHdrpShadowCascadeRedraws { get; private set; }
        internal int LastFrameHdrpShadowCascadeCacheHits { get; private set; }
        internal int LastFrameHdrpShadowDrawCount { get; private set; }
        private readonly Dictionary<string, Vec4> _sharedHdrpShadowCasterFrameValues = new(StringComparer.Ordinal);
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, int SlopeBiasQuarter, PreviewVertexLayoutKind Layout), (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment)> _hdrpShadowCasterPipelines = new();
        private readonly List<HdrpPunctualCandidate> _hdrpPunctualCandidatesScratch = new();
        private readonly List<HdrpAllocatedPunctualShadow> _hdrpAllocatedPunctualScratch = new();
        private readonly HdrpPunctualTileSlot[] _hdrpPunctualTileSlots = new HdrpPunctualTileSlot[HdrpMaxPunctualTiles];
        private readonly int[] _hdrpPunctualAssignedTile = new int[HdrpMaxPunctualTiles];
        private readonly bool[] _hdrpPunctualTileNeedsRender = new bool[HdrpMaxPunctualTiles];
        private static readonly Comparison<HdrpPunctualCandidate> HdrpPunctualCandidateComparison = static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.SourceIndex.CompareTo(b.SourceIndex);
        };

        private GpuSamplerHandle _hdrpShadowComparisonSampler;
        private GpuTextureHandle _hdrpShadowDummyDepth;
        private GpuGraphicsPipelineHandle _hdrpShadowTileClearPipeline;
        private GpuTextureHandle _hdrpCascadeShadowAtlas;
        private GpuTextureHandle _hdrpStaticCascadeShadowAtlas;
        private int _hdrpCascadeAtlasWidth;
        private int _hdrpCascadeAtlasHeight;
        private GpuTextureHandle _hdrpPunctualShadowAtlas;
        private GpuBufferHandle _hdrpDirectionalShadowDataBuffer;
        private int _hdrpDirectionalShadowDataBufferBytes;
        private GpuBufferHandle _hdrpDirectionalShadowDataBuffer104;
        private int _hdrpDirectionalShadowDataBuffer104Bytes;
        private long _hdrpDirShadowDataVersion;
        private long _hdrpDirShadowData104Version = -1;
        private readonly byte[] _hdrpDirectionalShadowDataScratch = new byte[HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14];
        private GpuBufferHandle _hdrpShadowDatasBuffer;
        private int _hdrpShadowDatasBufferBytes;
        private GpuBufferHandle _hdrpShadowDatasBuffer240;
        private int _hdrpShadowDatasBuffer240Bytes;
        private int _hdrpShadowDatasSlotCount;
        private long _hdrpShadowDatasVersion;
        private long _hdrpShadowDatas240Version = -1;
        private readonly byte[] _hdrpShadowDatasScratch = new byte[HdrpMaxTotalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStride];
        private readonly byte[] _hdrpShadowDatasScratch240 = new byte[HdrpMaxTotalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17];

        private GpuBufferHandle GetOrUpdateHdrpDirectionalShadowDataBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
            {
                return _hdrpDirectionalShadowDataBuffer;
            }
            if (_hdrpDirectionalShadowDataBuffer104.IsValid && _hdrpDirShadowData104Version == _hdrpDirShadowDataVersion)
            {
                return _hdrpDirectionalShadowDataBuffer104;
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalShadowDataBuffer104,
                ref _hdrpDirectionalShadowDataBuffer104Bytes,
                _hdrpDirectionalShadowDataScratch,
                HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14);
            _hdrpDirShadowData104Version = _hdrpDirShadowDataVersion;
            return _hdrpDirectionalShadowDataBuffer104;
        }

        private GpuBufferHandle GetOrUpdateHdrpShadowDatasBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
            {
                return _hdrpShadowDatasBuffer;
            }
            if (_hdrpShadowDatasBuffer240.IsValid && _hdrpShadowDatas240Version == _hdrpShadowDatasVersion)
            {
                return _hdrpShadowDatasBuffer240;
            }
            int slots = Math.Clamp(_hdrpShadowDatasSlotCount, 1, HdrpMaxTotalShadowSlots);
            const int s208 = HdrpRenderPipelineProvider.HdShadowDataStride;
            const int s240 = HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17;
            for (int i = 0; i < slots; i++)
            {
                var src = _hdrpShadowDatasScratch.AsSpan(i * s208, s208);
                var dst = _hdrpShadowDatasScratch240.AsSpan(i * s240, s240);
                src.Slice(0, 128).CopyTo(dst.Slice(0, 128));
                dst.Slice(128, 32).Clear();
                src.Slice(128, 80).CopyTo(dst.Slice(160, 80));
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpShadowDatasBuffer240,
                ref _hdrpShadowDatasBuffer240Bytes,
                _hdrpShadowDatasScratch240.AsSpan(0, slots * s240),
                s240);
            _hdrpShadowDatas240Version = _hdrpShadowDatasVersion;
            return _hdrpShadowDatasBuffer240;
        }
        private bool _hdrpShadowBaseInitialized;
        private long _hdrpShadowPassSeq;
        private HdrpDirectionalShadowCacheKey _hdrpDirShadowCacheKey;
        private bool _hdrpDirShadowCached;
        private float _hdrpDirShadowLastTime;
        private ulong _hdrpDirShadowDynamicHash;
        private int _hdrpDirShadowDynamicCount;

        private void EnsureHdrpShadowBaseResources()
        {
            if (_hdrpShadowBaseInitialized)
            {
                return;
            }

            _hdrpShadowComparisonSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 1,
                Anisotropy: 1,
                MipBias: 0f,
                Comparison: true,
                ComparisonFunc: ShaderPreviewDepth.GEqual,
                BorderZero: true));

            _hdrpShadowDummyDepth = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_hdrpShadowDummyDepth, GpuMemoryCategory.ShadowMaps);
            _device.ClearDepth(_hdrpShadowDummyDepth, 0f, clearStencil: false);

            _hdrpShadowTileClearPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: null,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = true,
                    Blend = false,
                    ColorMask = 0
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0,
                DepthOnly: true));

            _hdrpDirectionalShadowDataScratch.AsSpan().Clear();
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalShadowDataBuffer,
                ref _hdrpDirectionalShadowDataBufferBytes,
                _hdrpDirectionalShadowDataScratch,
                HdrpRenderPipelineProvider.DirectionalShadowDataStride);

            _hdrpShadowDatasScratch.AsSpan(0, HdrpRenderPipelineProvider.HdShadowDataStride).Clear();
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpShadowDatasBuffer,
                ref _hdrpShadowDatasBufferBytes,
                _hdrpShadowDatasScratch.AsSpan(0, HdrpRenderPipelineProvider.HdShadowDataStride),
                HdrpRenderPipelineProvider.HdShadowDataStride);

            _hdrpShadowBaseInitialized = true;
        }

        private void EnsureHdrpCascadeShadowAtlas(int width, int height)
        {
            if (_hdrpCascadeShadowAtlas.IsValid && _hdrpCascadeAtlasWidth == width && _hdrpCascadeAtlasHeight == height)
            {
                return;
            }

            ReleaseTexture(_hdrpCascadeShadowAtlas);
            ReleaseTexture(_hdrpStaticCascadeShadowAtlas);
            _hdrpStaticCascadeShadowAtlas = default;
            _hdrpCascadeShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_hdrpCascadeShadowAtlas, GpuMemoryCategory.ShadowMaps);
            _hdrpCascadeAtlasWidth = width;
            _hdrpCascadeAtlasHeight = height;
            _hdrpDirShadowCached = false;
            Array.Clear(_hdrpCascadeCache);
        }

        private void EnsureHdrpStaticCascadeShadowAtlas()
        {
            if (_hdrpStaticCascadeShadowAtlas.IsValid)
            {
                return;
            }
            _hdrpStaticCascadeShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: _hdrpCascadeAtlasWidth,
                Height: _hdrpCascadeAtlasHeight,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_hdrpStaticCascadeShadowAtlas, GpuMemoryCategory.ShadowMaps);
        }

        private void EnsureHdrpPunctualShadowAtlas()
        {
            if (_hdrpPunctualShadowAtlas.IsValid)
            {
                return;
            }

            _hdrpPunctualShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpPunctualAtlasSize,
                Height: HdrpPunctualAtlasSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_hdrpPunctualShadowAtlas, GpuMemoryCategory.ShadowMaps);
            _device.ClearDepth(_hdrpPunctualShadowAtlas, 0f, clearStencil: false);
            Array.Clear(_hdrpPunctualTileSlots);
        }

        private void ClearHdrpShadowAtlasTile(GpuTextureHandle atlasTarget, int viewportX, int viewportY, int tileSize)
        {
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: default,
                DepthTarget: atlasTarget,
                Pipeline: _hdrpShadowTileClearPipeline,
                ViewportX: viewportX,
                ViewportY: viewportY,
                ViewportWidth: tileSize,
                ViewportHeight: tileSize));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.DrawVertices(3);
        }

        private (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment) GetHdrpShadowCasterPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            ShaderPreviewCull cullOverride,
            bool frontCounterClockwise,
            float slopeBias,
            PreviewVertexLayoutKind vertexLayout)
        {
            int slopeBiasQuarter = (int)MathF.Round(Math.Clamp(slopeBias, 0f, 4f) * 4f);
            var key = (pass, cullOverride, frontCounterClockwise, slopeBiasQuarter, vertexLayout);
            if (_hdrpShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            bool keepFragment = pass.State.AlphaToMask || ShaderPreviewRenderer.NeedsFragmentInDepthPass(pass.Fragment.Bytecode);
            float effectiveSlope = slopeBiasQuarter * 0.25f;
            // GetOrCreateGraphicsPipeline calls AdaptStateForReversedZ, flipping LEqual->GEqual and negating depth bias.
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                OffsetFactor = effectiveSlope > 0f ? MathF.Max(effectiveSlope * 2f, 1f) : 0f,
                OffsetUnits = effectiveSlope > 0f ? 2 : 0
            };
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                state,
                gpu.VertexAttributes,
                depthOnly: true,
                frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: keepFragment,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                vertexLayout: vertexLayout);
            var entry = (pipeline, keepFragment);
            _hdrpShadowCasterPipelines.Add(key, entry);
            return entry;
        }
    }
}

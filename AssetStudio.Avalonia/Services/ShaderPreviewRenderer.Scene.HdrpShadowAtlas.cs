using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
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
            int Layer,
            bool IsAnimated,
            bool IsTimeAnimated);

        private readonly record struct HdrpPunctualCandidate(
            int VisibleIndex,
            int SourceIndex,
            Scene3DLightInfo Light,
            int GpuType,
            Vec3 PositionWS,
            Vec3 ForwardLH,
            float Score,
            bool IsPoint,
            bool IsArea,
            float LightRadiusWS,
            int TileCount,
            float FovDeg,
            float NearPlane,
            float FarPlane,
            float NormalBias,
            float SlopeBias);

        private readonly record struct HdrpAllocatedPunctualShadow(
            int VisibleIndex,
            int SourceIndex,
            int FlatBaseIndex,
            int ShadowSlotBase,
            int TileCount,
            int GpuType,
            Scene3DLightInfo Light,
            Vec3 PositionWS,
            Vec3 ForwardLH,
            float FovDeg,
            float NearPlane,
            float FarPlane,
            float NormalBias,
            float SlopeBias,
            float LightRadiusWS);

        private readonly record struct HdrpDirectionalShadowCacheKey(
            Mat4 View,
            Mat4 Projection,
            Vec3 Eye,
            Vec3 LightForwardLH,
            int TileSize,
            float NormalBias,
            float SlopeBias,
            float AngularDiameterDeg,
            uint CullingMask,
            uint? RenderingLayers,
            EvaluatedHdrpShadowSettings Settings,
            ulong StaticCasterHash,
            int StaticCasterCount);

        private struct HdrpPunctualTileSlot
        {
            public bool Valid;
            public int SourceLightIndex;
            public int FaceIndex;
            public bool IsPoint;
            public int TileSize;
            public uint CullingMask;
            public Vec3 PositionWS;
            public Vec3 ForwardLH;
            public float FovDeg;
            public float NearPlane;
            public float FarPlane;
            public float SlopeBias;
            public ulong StaticCasterHash;
            public int StaticCasterCount;
            public ulong DynamicCasterHash;
            public int DynamicCasterCount;
            public bool DynamicHasTimeAnimated;
            public bool HasStaticBackup;
            public bool ContainsWalkAvatar;
            public ulong WalkAvatarKey;
            public float LastTime;
            public long LastUsedFrameId;
        }

        private struct HdrpCascadeCacheEntry
        {
            public bool Valid;
            public Vec3 LightForwardLH;
            public int TileSize;
            public float SlopeBias;
            public uint CullingMask;
            public uint? RenderingLayers;
            public float HalfExtent;
            public float Cx;
            public float Cy;
            public float NearWorldZ;
            public float FarWorldZ;
            public Vec3 OriginWS;
            public Mat4 OrthoRev;
            public ulong StaticCastersHash;
            public int StaticCasterCount;
            public ulong DynamicCastersHash;
            public int DynamicCasterCount;
            public bool DynamicHasTimeAnimated;
            public bool HasStaticBackup;
            public bool ContainsWalkAvatar;
            public ulong WalkAvatarKey;
            public float LastTime;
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
        private List<int>[] _hdrpPunctualSphereIndices = [];
        private List<int>[] _hdrpPunctualFaceStaticIndices = [];
        private List<int>[] _hdrpPunctualFaceDynamicIndices = [];
        private ulong[] _hdrpPunctualFaceStaticHashes = [];
        private ulong[] _hdrpPunctualFaceDynamicHashes = [];
        private ulong[] _hdrpPunctualFaceWalkKeys = [];
        private Mat4[] _hdrpPunctualFaceViewRots = [];
        private Mat4[] _hdrpPunctualFaceProjs = [];
        private Vec3[] _hdrpPunctualFaceXAxes = [];
        private Vec3[] _hdrpPunctualFaceYAxes = [];
        private Vec3[] _hdrpPunctualFaceZAxes = [];
        private bool[] _hdrpPunctualTileHasDynamic = [];
        private bool[] _hdrpPunctualTileNeedsStatic = [];
        private bool[] _hdrpPunctualTileCacheHit = [];
        private readonly List<int> _hdrpPunctualFaceIndices = new();
        private readonly HdrpCascadeCacheEntry[] _hdrpCascadeCache = new HdrpCascadeCacheEntry[4];
        private readonly bool[] _hdrpCascadeCacheHitScratch = new bool[4];
        private readonly bool[] _hdrpCascadeDynamicOnlyScratch = new bool[4];
        private readonly bool[] _hdrpCascadeDynamicTimeAnimatedScratch = new bool[4];
        private readonly ulong[] _hdrpCascadeStaticHashScratch = new ulong[4];
        private readonly ulong[] _hdrpCascadeDynamicHashScratch = new ulong[4];
        private readonly ulong[] _hdrpCascadeWalkKeyScratch = new ulong[4];
        private readonly float[] _hdrpCascadeCxScratch = new float[4];
        private readonly float[] _hdrpCascadeCyScratch = new float[4];
        private readonly float[] _hdrpCascadeHalfExtentScratch = new float[4];
        private readonly float[] _hdrpCascadeTexelSizeScratch = new float[4];
        private readonly float[] _hdrpCascadeNearZScratch = new float[4];
        private readonly float[] _hdrpCascadeFarZScratch = new float[4];
        private readonly float[] _hdrpCascadeLightFarScratch = new float[4];
        private readonly Vec3[] _hdrpCascadeOriginScratch = new Vec3[4];
        private readonly Mat4[] _hdrpCascadeOrthoRevScratch = new Mat4[4];
        internal int LastFrameHdrpShadowCascadeRedraws { get; private set; }
        internal int LastFrameHdrpShadowCascadeCacheHits { get; private set; }
        internal int LastFrameHdrpShadowDrawCount { get; private set; }
        internal int LastFrameHdrpPunctualTileCacheHits { get; private set; }
        internal int LastFrameHdrpPunctualStaticRedraws { get; private set; }
        internal HdrpShadowBufferVariants LastFrameHdrpShadowBufferUploadMask { get; private set; }
        internal int LastFrameHdrpShadowBufferUploadCount { get; private set; }
        private bool[] _hdrpPunctualTileDynamicTimeAnimated = [];
        private readonly Dictionary<string, Vec4> _sharedHdrpShadowCasterFrameValues = new(StringComparer.Ordinal);
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, int SlopeBiasQuarter, PreviewVertexLayoutKind Layout), (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment)> _hdrpShadowCasterPipelines = new();
        private readonly List<HdrpPunctualCandidate> _hdrpPunctualCandidatesScratch = new();
        private readonly List<HdrpAllocatedPunctualShadow> _hdrpAllocatedPunctualScratch = new();
        private HdrpPunctualTileSlot[] _hdrpPunctualTileSlots = [];
        private int[] _hdrpPunctualAssignedTile = [];
        private readonly Dictionary<(int Source, int Face), int> _hdrpPunctualTileLookup = new();
        private readonly PriorityQueue<int, (long LastFrame, int Index)> _hdrpAvailableShadowTiles = new();
        private int _hdrpPunctualAtlasSize;
        private int _hdrpPunctualTileSize;
        private int _hdrpPunctualGridDim;
        private int _hdrpPunctualSlotCapacity;
        private bool _hdrpPunctualStaticMapValid;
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
        private GpuTextureHandle _hdrpStaticPunctualShadowAtlas;
        private GpuBufferHandle _hdrpDirectionalShadowDataBuffer;
        private int _hdrpDirectionalShadowDataBufferBytes;
        private GpuBufferHandle _hdrpDirectionalShadowDataBuffer104;
        private int _hdrpDirectionalShadowDataBuffer104Bytes;
        private long _hdrpDirShadowDataVersion;
        private long _hdrpDirShadowData80Version = -1;
        private long _hdrpDirShadowData104Version = -1;
        private ulong _hdrpDirShadowDataUploadedHash;
        private int _hdrpDirShadowDataUploadedBytes;
        private readonly byte[] _hdrpDirectionalShadowDataScratch = new byte[HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14];
        private GpuBufferHandle _hdrpShadowDatasBuffer;
        private int _hdrpShadowDatasBufferBytes;
        private GpuBufferHandle _hdrpShadowDatasBuffer240;
        private int _hdrpShadowDatasBuffer240Bytes;
        private int _hdrpShadowDatasSlotCount;
        private long _hdrpShadowDatasVersion;
        private long _hdrpShadowDatas208Version = -1;
        private long _hdrpShadowDatas240Version = -1;
        private ulong _hdrpShadowDatasUploadedHash;
        private int _hdrpShadowDatasUploadedBytes;
        private byte[] _hdrpShadowDatasScratch = new byte[16 * HdrpRenderPipelineProvider.HdShadowDataStride];
        private byte[] _hdrpShadowDatasScratch240 = new byte[16 * HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17];

        private static ulong ComputeBufferFnv1a64(ReadOnlySpan<byte> bytes)
        {
            const ulong fnvPrime = 1099511628211UL;
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash = (hash ^ bytes[i]) * fnvPrime;
            }
            return hash;
        }

        private void PreUploadHdrpShadowBuffers(bool hasDirShadow, int totalShadowSlots, HdrpShadowBufferVariants requiredVariants)
        {
            if (hasDirShadow)
            {
                ulong dirHash = ComputeBufferFnv1a64(_hdrpDirectionalShadowDataScratch);
                bool dirChanged = _hdrpDirShadowDataUploadedBytes != _hdrpDirectionalShadowDataScratch.Length
                    || _hdrpDirShadowDataUploadedHash != dirHash;
                if (dirChanged)
                {
                    _hdrpDirShadowDataUploadedHash = dirHash;
                    _hdrpDirShadowDataUploadedBytes = _hdrpDirectionalShadowDataScratch.Length;
                    _hdrpDirShadowDataVersion++;
                }

                if ((requiredVariants & HdrpShadowBufferVariants.Directional80) != 0)
                {
                    _ = GetOrUpdateHdrpDirectionalShadowDataBuffer(HdrpRenderPipelineProvider.DirectionalShadowDataStride);
                }
                if ((requiredVariants & HdrpShadowBufferVariants.Directional104) != 0)
                {
                    _ = GetOrUpdateHdrpDirectionalShadowDataBuffer(HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14);
                }
            }

            if (totalShadowSlots > 0)
            {
                int byteCount = totalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStride;
                var shadowSpan = _hdrpShadowDatasScratch.AsSpan(0, byteCount);
                ulong shadowHash = ComputeBufferFnv1a64(shadowSpan);
                bool shadowChanged = _hdrpShadowDatasSlotCount != totalShadowSlots
                    || _hdrpShadowDatasUploadedBytes != byteCount
                    || _hdrpShadowDatasUploadedHash != shadowHash;
                if (shadowChanged)
                {
                    _hdrpShadowDatasSlotCount = totalShadowSlots;
                    _hdrpShadowDatasUploadedHash = shadowHash;
                    _hdrpShadowDatasUploadedBytes = byteCount;
                    _hdrpShadowDatasVersion++;
                }

                if ((requiredVariants & HdrpShadowBufferVariants.ShadowDatas208) != 0)
                {
                    _ = GetOrUpdateHdrpShadowDatasBuffer(HdrpRenderPipelineProvider.HdShadowDataStride);
                }
                if ((requiredVariants & HdrpShadowBufferVariants.ShadowDatas240) != 0)
                {
                    _ = GetOrUpdateHdrpShadowDatasBuffer(HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17);
                }
            }
        }

        private void EnsureHdrpShadowDataCapacity(int requiredSlots)
        {
            int min208 = Math.Max(1, requiredSlots) * HdrpRenderPipelineProvider.HdShadowDataStride;
            if (_hdrpShadowDatasScratch.Length < min208)
            {
                int newSlots = Math.Max(requiredSlots, (_hdrpShadowDatasScratch.Length / HdrpRenderPipelineProvider.HdShadowDataStride) * 2);
                Array.Resize(ref _hdrpShadowDatasScratch, newSlots * HdrpRenderPipelineProvider.HdShadowDataStride);
            }
            int min240 = Math.Max(1, requiredSlots) * HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17;
            if (_hdrpShadowDatasScratch240.Length < min240)
            {
                int newSlots = Math.Max(requiredSlots, (_hdrpShadowDatasScratch240.Length / HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17) * 2);
                Array.Resize(ref _hdrpShadowDatasScratch240, newSlots * HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17);
            }
        }

        private void EnsureHdrpPunctualSlotCapacity(int requiredSlots)
        {
            if (_hdrpPunctualSlotCapacity >= requiredSlots)
            {
                return;
            }

            int oldCap = _hdrpPunctualTileSlots.Length;
            int newCap = Math.Max(4, requiredSlots);
            Array.Resize(ref _hdrpPunctualTileSlots, newCap);
            Array.Resize(ref _hdrpPunctualSphereIndices, newCap);
            Array.Resize(ref _hdrpPunctualFaceStaticIndices, newCap);
            Array.Resize(ref _hdrpPunctualFaceDynamicIndices, newCap);
            for (int i = oldCap; i < newCap; i++)
            {
                _hdrpPunctualSphereIndices[i] = new List<int>();
                _hdrpPunctualFaceStaticIndices[i] = new List<int>();
                _hdrpPunctualFaceDynamicIndices[i] = new List<int>();
            }
            Array.Resize(ref _hdrpPunctualFaceStaticHashes, newCap);
            Array.Resize(ref _hdrpPunctualFaceDynamicHashes, newCap);
            Array.Resize(ref _hdrpPunctualFaceWalkKeys, newCap);
            Array.Resize(ref _hdrpPunctualFaceViewRots, newCap);
            Array.Resize(ref _hdrpPunctualFaceProjs, newCap);
            Array.Resize(ref _hdrpPunctualFaceXAxes, newCap);
            Array.Resize(ref _hdrpPunctualFaceYAxes, newCap);
            Array.Resize(ref _hdrpPunctualFaceZAxes, newCap);
            Array.Resize(ref _hdrpPunctualAssignedTile, newCap);
            Array.Resize(ref _hdrpPunctualTileHasDynamic, newCap);
            Array.Resize(ref _hdrpPunctualTileDynamicTimeAnimated, newCap);
            Array.Resize(ref _hdrpPunctualTileNeedsStatic, newCap);
            Array.Resize(ref _hdrpPunctualTileCacheHit, newCap);
            _hdrpPunctualSlotCapacity = newCap;
        }

        private GpuBufferHandle GetOrUpdateHdrpDirectionalShadowDataBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
            {
                if (_hdrpDirectionalShadowDataBuffer.IsValid && _hdrpDirShadowData80Version == _hdrpDirShadowDataVersion)
                {
                    return _hdrpDirectionalShadowDataBuffer;
                }
                var dirSpan = _hdrpDirectionalShadowDataScratch.AsSpan(0, HdrpRenderPipelineProvider.DirectionalShadowDataStride);
                UploadOrResizeMutableStructuredBuffer(
                    ref _hdrpDirectionalShadowDataBuffer,
                    ref _hdrpDirectionalShadowDataBufferBytes,
                    dirSpan,
                    HdrpRenderPipelineProvider.DirectionalShadowDataStride);
                _hdrpDirShadowData80Version = _hdrpDirShadowDataVersion;
                LastFrameHdrpShadowBufferUploadMask |= HdrpShadowBufferVariants.Directional80;
                LastFrameHdrpShadowBufferUploadCount++;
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
            LastFrameHdrpShadowBufferUploadMask |= HdrpShadowBufferVariants.Directional104;
            LastFrameHdrpShadowBufferUploadCount++;
            return _hdrpDirectionalShadowDataBuffer104;
        }

        private GpuBufferHandle GetOrUpdateHdrpShadowDatasBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
            {
                if (_hdrpShadowDatasBuffer.IsValid && _hdrpShadowDatas208Version == _hdrpShadowDatasVersion)
                {
                    return _hdrpShadowDatasBuffer;
                }
                int count208 = Math.Max(1, _hdrpShadowDatasSlotCount);
                EnsureHdrpShadowDataCapacity(count208);
                UploadOrResizeMutableStructuredBuffer(
                    ref _hdrpShadowDatasBuffer,
                    ref _hdrpShadowDatasBufferBytes,
                    _hdrpShadowDatasScratch.AsSpan(0, count208 * HdrpRenderPipelineProvider.HdShadowDataStride),
                    HdrpRenderPipelineProvider.HdShadowDataStride);
                _hdrpShadowDatas208Version = _hdrpShadowDatasVersion;
                LastFrameHdrpShadowBufferUploadMask |= HdrpShadowBufferVariants.ShadowDatas208;
                LastFrameHdrpShadowBufferUploadCount++;
                return _hdrpShadowDatasBuffer;
            }
            if (_hdrpShadowDatasBuffer240.IsValid && _hdrpShadowDatas240Version == _hdrpShadowDatasVersion)
            {
                return _hdrpShadowDatasBuffer240;
            }
            int slots = Math.Max(1, _hdrpShadowDatasSlotCount);
            EnsureHdrpShadowDataCapacity(slots);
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
            LastFrameHdrpShadowBufferUploadMask |= HdrpShadowBufferVariants.ShadowDatas240;
            LastFrameHdrpShadowBufferUploadCount++;
            return _hdrpShadowDatasBuffer240;
        }

        private bool _hdrpShadowBaseInitialized;
        private long _hdrpShadowPassSeq;
        private HdrpDirectionalShadowCacheKey _hdrpDirShadowCacheKey;
        private bool _hdrpDirShadowCached;
        private float _hdrpDirShadowLastTime;
        private ulong _hdrpDirShadowDynamicHash;
        private int _hdrpDirShadowDynamicCount;
        private bool _hdrpDirShadowDynamicHasTimeAnimated;
        private bool _hdrpDirShadowCachedHasWalkAvatar;
        private ulong _hdrpDirShadowCachedWalkAvatarKey;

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
                _hdrpDirectionalShadowDataScratch.AsSpan(0, HdrpRenderPipelineProvider.DirectionalShadowDataStride),
                HdrpRenderPipelineProvider.DirectionalShadowDataStride);
            _hdrpDirShadowData80Version = _hdrpDirShadowDataVersion;

            _hdrpShadowDatasScratch.AsSpan(0, HdrpRenderPipelineProvider.HdShadowDataStride).Clear();
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpShadowDatasBuffer,
                ref _hdrpShadowDatasBufferBytes,
                _hdrpShadowDatasScratch.AsSpan(0, HdrpRenderPipelineProvider.HdShadowDataStride),
                HdrpRenderPipelineProvider.HdShadowDataStride);
            _hdrpShadowDatas208Version = _hdrpShadowDatasVersion;

            _hdrpShadowBaseInitialized = true;
        }

        private void EnsureHdrpCascadeShadowAtlas(int width, int height)
        {
            if (_hdrpCascadeShadowAtlas.IsValid && _hdrpCascadeAtlasWidth == width && _hdrpCascadeAtlasHeight == height)
            {
                return;
            }

            ReleaseTexture(_hdrpCascadeShadowAtlas);
            _hdrpCascadeShadowAtlas = default;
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

        private void EnsureHdrpPunctualShadowAtlas(int tileSize, int neededGridDim)
        {
            int maxAtlasDim = GetMaxShadowAtlasDimension();
            if (tileSize <= 0 || neededGridDim <= 0 || tileSize > maxAtlasDim / neededGridDim)
            {
                throw new ArgumentOutOfRangeException(nameof(tileSize),
                    $"HDRP requires a {neededGridDim}x{neededGridDim} grid of {tileSize}px shadow tiles on a device supporting {maxAtlasDim}px textures.");
            }
            if (_hdrpPunctualShadowAtlas.IsValid
                && _hdrpPunctualTileSize == tileSize
                && _hdrpPunctualGridDim >= neededGridDim)
            {
                return;
            }

            int atlasSize = tileSize * neededGridDim;
            ReleaseTexture(_hdrpPunctualShadowAtlas);
            _hdrpPunctualShadowAtlas = default;
            ReleaseTexture(_hdrpStaticPunctualShadowAtlas);
            _hdrpStaticPunctualShadowAtlas = default;
            _hdrpPunctualStaticMapValid = false;

            _hdrpPunctualShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: atlasSize,
                Height: atlasSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_hdrpPunctualShadowAtlas, GpuMemoryCategory.ShadowMaps);
            _device.ClearDepth(_hdrpPunctualShadowAtlas, 0f, clearStencil: false);
            _hdrpPunctualAtlasSize = atlasSize;
            _hdrpPunctualTileSize = tileSize;
            _hdrpPunctualGridDim = neededGridDim;
            EnsureHdrpPunctualSlotCapacity(neededGridDim * neededGridDim);
            Array.Clear(_hdrpPunctualTileSlots);
        }

        private void EnsureHdrpStaticPunctualShadowAtlas()
        {
            if (_hdrpStaticPunctualShadowAtlas.IsValid && _hdrpPunctualStaticMapValid)
            {
                return;
            }
            if (!_hdrpStaticPunctualShadowAtlas.IsValid)
            {
                _hdrpStaticPunctualShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                    Width: _hdrpPunctualAtlasSize,
                    Height: _hdrpPunctualAtlasSize,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: false));
                _device.TagTextureCategory(_hdrpStaticPunctualShadowAtlas, GpuMemoryCategory.ShadowMaps);
            }
            _hdrpPunctualStaticMapValid = true;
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

            bool keepFragment = pass.State.AlphaToMask || ShaderPreviewRenderer.NeedsFragmentInDepthPass(pass.Fragment);
            float effectiveSlope = slopeBiasQuarter * 0.25f;
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                AlphaToMask = pass.State.AlphaToMask,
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

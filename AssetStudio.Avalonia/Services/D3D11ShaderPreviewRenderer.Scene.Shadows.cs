#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        internal const int ShadowMapSize = 2048;

        private static readonly NumericsMatrix4x4 ShadowNdcToTextureMatrix = new(
            0.5f, 0f, 0f, 0f,
            0f, -0.5f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0.5f, 0.5f, 0f, 1f);

        private static readonly NumericsVector3[] ShadowPointFaceForwards =
        [
            new(1f, 0f, 0f),
            new(-1f, 0f, 0f),
            new(0f, 1f, 0f),
            new(0f, -1f, 0f),
            new(0f, 0f, 1f),
            new(0f, 0f, -1f)
        ];

        private struct ShadowCasterMotionEntry
        {
            public NumericsMatrix4x4 LastWorldUnity;
            public ulong LastMeshRevision;
            public bool HasSeen;
            public bool MarkedDynamic;
        }

        private readonly record struct DirectionalShadowCacheKey(
            NumericsMatrix4x4 LightView,
            NumericsMatrix4x4 LightOrthoRev,
            NumericsVector4 ShadowBiasUrp,
            NumericsVector4 ShadowBiasBuiltIn,
            NumericsVector3 MainLightDirLH,
            uint MainCullingMask,
            int CascadeCount,
            int AtlasWidth,
            int AtlasHeight,
            ulong CulledCasterHash,
            int CulledCasterCount);

        private readonly record struct CachedShadowCasterState(
            int ItemIndex,
            ulong MaterialRevision,
            ulong MeshRevision,
            byte CastShadows,
            bool StaticShadowCaster,
            int Layer,
            uint RenderingLayerMask,
            bool IsAnimated,
            bool IsFallbackPbr,
            int MaterialKey,
            int MeshKey,
            NumericsMatrix4x4 WorldUnity,
            NumericsVector3 WorldCenterUnity,
            NumericsVector3 WorldBoundsExtentUnity,
            NumericsVector3 MinW,
            NumericsVector3 MaxW,
            ulong Hash);

        private struct DirCascadeCacheEntry
        {
            public bool Valid;
            public NumericsMatrix4x4 LightView;
            public NumericsMatrix4x4 LightOrthoRev;
            public NumericsVector4 ShadowBiasUrp;
            public NumericsVector4 ShadowBiasBuiltIn;
            public NumericsVector3 MainLightDirLH;
            public uint MainCullingMask;
            public int TileSize;
            public ulong StaticCulledHash;
            public int StaticCasterCount;
            public ulong DynamicCulledHash;
            public int DynamicCasterCount;
            public bool HasStaticBackup;
            public bool ContainsWalkAvatar;
            public ulong WalkAvatarKey;
            public float LastTime;
        }

        private readonly record struct AdditionalShadowCandidate(
            int PackedLightIndex,
            int SourceIndex,
            Scene3DLightInfo Light,
            NumericsVector3 PositionWS,
            NumericsVector3 ForwardLH,
            bool IsPoint,
            int TileCount,
            float FovDeg,
            float NearPlane,
            float FarPlane,
            float SlopeBias,
            float NormalBias,
            float ShadowStrength,
            bool SoftShadows,
            int RequestedTileSize);

        private struct AdditionalShadowTileSlot
        {
            public bool Valid;
            public int SourceLightIndex;
            public int FaceIndex;
            public bool IsPoint;
            public int TileSize;
            public uint CullingMask;
            public NumericsVector3 PositionWS;
            public NumericsVector3 ForwardLH;
            public float FovDeg;
            public float NearPlane;
            public float FarPlane;
            public float SlopeBias;
            public float NormalBias;
            public ulong StaticCasterHash;
            public int StaticCasterCount;
            public ulong DynamicCasterHash;
            public int DynamicCasterCount;
            public bool HasStaticBackup;
            public bool ContainsWalkAvatar;
            public ulong WalkAvatarKey;
            public float LastTime;
        }

        private readonly List<Scene3DShaderDraw> _shadowCastersScratch = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _realShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout, bool CameraDepth), GpuGraphicsPipelineHandle> _fallbackShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _fallbackShadowCasterInstancedPipelines = new();
        private readonly Scene3DFlatLbvh _dirShadowLbvh = new();
        private readonly Dictionary<int, ShadowCasterMotionEntry> _dirShadowMotionState = new();
        private readonly Dictionary<int, ShadowCasterMotionEntry> _hdrpShadowMotionState = new();
        private NumericsVector3[] _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
        private NumericsVector3[] _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
        private CachedShadowCasterState[] _dirShadowCasterCache = Array.Empty<CachedShadowCasterState>();
        private int[] _dirShadowDirtyIndicesScratch = Array.Empty<int>();
        private NumericsVector3[] _dirShadowDirtyMinsScratch = Array.Empty<NumericsVector3>();
        private NumericsVector3[] _dirShadowDirtyMaxsScratch = Array.Empty<NumericsVector3>();
        private readonly List<int> _dirShadowCulledIndices = new();
        private readonly List<int> _dirShadowStaticCulledIndices = new();
        private readonly List<int> _dirShadowDynamicCulledIndices = new();
        private readonly List<int>[] _dirCascadeCulledIndices = [new(), new(), new(), new()];
        private readonly List<int>[] _dirCascadeStaticIndices = [new(), new(), new(), new()];
        private readonly List<int>[] _dirCascadeDynamicIndices = [new(), new(), new(), new()];
        private readonly DirCascadeCacheEntry[] _dirCascadeCache = new DirCascadeCacheEntry[4];
        private readonly bool[] _dirCascadeCacheHitScratch = new bool[4];
        private readonly bool[] _dirCascadeDynamicOnlyScratch = new bool[4];
        private readonly ulong[] _dirCascadeStaticHashScratch = new ulong[4];
        private readonly ulong[] _dirCascadeDynamicHashScratch = new ulong[4];
        private readonly ulong[] _dirCascadeWalkKeyScratch = new ulong[4];
        private readonly NumericsVector4[] _dirCascadeUrpBiasScratch = new NumericsVector4[4];
        private readonly NumericsVector4[] _dirCascadeBuiltInBiasScratch = new NumericsVector4[4];
        private ulong _dirShadowLbvhHash;
        private int _dirShadowLbvhCount;
        private DirectionalShadowCacheKey _dirShadowCacheKey;
        private ulong _dirShadowDynamicHash;
        private float _dirShadowLastTime;
        private bool _shadowMapContainsDynamic;
        private long _dirShadowPassSeq;
        internal int LastFrameDirShadowDrawCount { get; private set; }
        internal bool LastFrameDirShadowCacheHit { get; private set; }

        private GpuTextureHandle _shadowMap;
        private int _shadowMapWidth;
        private int _shadowMapHeight;
        private GpuTextureHandle _staticShadowMap;
        private int _staticShadowMapWidth;
        private int _staticShadowMapHeight;
        private bool _staticShadowMapValid;
        private bool _shadowMapContainsWalkAvatar;
        private ulong _lastWalkAvatarShadowKey;
        private GpuGraphicsPipelineHandle _dirShadowTileClearPipeline;
        private GpuSamplerHandle _shadowComparisonSampler;
        private GpuSamplerHandle _shadowLinearWrapSampler;
        private GpuBufferHandle _fallbackShadowCasterCb;
        private GpuBufferHandle _fallbackShadowInstanceCb;
        private NumericsMatrix4x4[]? _fallbackShadowInstancePackScratch;
        private ShaderPreviewRenderer.GpuTexture _shadowFallbackWhiteTex;
        private bool _shadowResourcesInitialized;

        private GpuTextureHandle _additionalShadowAtlas;
        private GpuTextureHandle _staticAdditionalShadowAtlas;
        private int _additionalShadowAtlasSize;
        private int _additionalShadowTileSize;
        private int _additionalShadowGridDim;
        private int _additionalShadowSlotCapacity;
        private bool _additionalShadowStaticMapValid;
        private AdditionalShadowTileSlot[] _additionalShadowSlots = Array.Empty<AdditionalShadowTileSlot>();
        private readonly List<Scene3DLightInfo> _additionalShadowOrderedLights = new();
        private readonly List<AdditionalShadowCandidate> _additionalShadowCandidates = new();
        private readonly List<int> _additionalShadowSphereQueryScratch = new();
        private List<int>[] _additionalShadowFaceStaticIndices = Array.Empty<List<int>>();
        private List<int>[] _additionalShadowFaceDynamicIndices = Array.Empty<List<int>>();
        private ulong[] _additionalShadowFaceStaticHashes = Array.Empty<ulong>();
        private ulong[] _additionalShadowFaceDynamicHashes = Array.Empty<ulong>();
        private ulong[] _additionalShadowFaceWalkKeys = Array.Empty<ulong>();
        private NumericsMatrix4x4[] _additionalShadowFaceViews = Array.Empty<NumericsMatrix4x4>();
        private NumericsMatrix4x4[] _additionalShadowFaceProjs = Array.Empty<NumericsMatrix4x4>();
        private NumericsVector3[] _additionalShadowFaceLightDirs = Array.Empty<NumericsVector3>();
        private bool[] _additionalShadowTileNeedsStatic = Array.Empty<bool>();
        private bool[] _additionalShadowTileHasDynamic = Array.Empty<bool>();
        private NumericsMatrix4x4[] _additionalShadowWorldToShadowScratch = Array.Empty<NumericsMatrix4x4>();
        private int[] _additionalShadowSlicesScratch = Array.Empty<int>();
        private float[] _additionalShadowStrengthsScratch = Array.Empty<float>();
        private bool[] _additionalShadowSoftScratch = Array.Empty<bool>();

        private GpuGraphicsPipelineHandle _screenSpaceShadowPipeline;
        private GpuBufferHandle _screenSpaceShadowCb;
        private bool _screenSpaceShadowPipelineInitialized;
        private GpuTextureHandle _screenSpaceShadowTarget;
        private GpuSamplerHandle _screenSpaceShadowSampler;
        private int _screenSpaceShadowWidth;
        private int _screenSpaceShadowHeight;

        private ShaderPreviewRenderer.GpuTexture ShadowMapTextureWithComparisonSampler =>
            new(_shadowMap, _shadowComparisonSampler);

        private ShaderPreviewRenderer.GpuTexture ScreenSpaceShadowTexture =>
            new(_screenSpaceShadowTarget, _screenSpaceShadowSampler);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetMaxShadowAtlasDimension()
        {
            int cap = _device.Capabilities.MaxTexture2DDimension;
            return cap > 0 ? cap : throw new InvalidOperationException("The graphics device did not report a valid maximum texture dimension.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShadowCasterMatchesLight(uint cullingMask, uint? renderingLayers, in CachedShadowCasterState caster) =>
            (uint)caster.Layer < 32u
            && (cullingMask & (1u << caster.Layer)) != 0u
            && (!renderingLayers.HasValue || (renderingLayers.Value & caster.RenderingLayerMask) != 0u);

        private static int MapUnityShadowResolutionTier(int tier, bool directional) => tier switch
        {
            0 => directional ? 512 : 256,
            1 => directional ? 1024 : 512,
            2 => directional ? 2048 : 1024,
            3 => directional ? 4096 : 2048,
            _ => directional ? ShadowMapSize : 512
        };

        internal static bool TryReserveShadowTiles(int maxDimension, int requestedSize, int faceCount, ref int tileSize, ref int tileCount)
        {
            if (requestedSize <= 0 || faceCount <= 0 || maxDimension <= 0)
            {
                return false;
            }

            int largestSize = Math.Max(tileSize, requestedSize);
            int tilesPerSide = maxDimension / largestSize;
            long required = (long)tileCount + faceCount;
            if (required > (long)tilesPerSide * tilesPerSide || required > int.MaxValue)
            {
                return false;
            }
            tileSize = largestSize;
            tileCount = (int)required;
            return true;
        }

        private int ResolveDirectionalShadowTileSize(
            Scene3DLightInfo? mainLight,
            Scene3DShadowSettingsInfo? shadowSettings,
            int cascadeCount,
            out int atlasCols,
            out int atlasRows,
            out int atlasWidth,
            out int atlasHeight)
        {
            int count = Math.Clamp(cascadeCount, 1, 4);
            atlasCols = count >= 2 ? 2 : 1;
            atlasRows = count >= 3 ? 2 : 1;

            int requestedAtlasRes;
            if (mainLight is { ShadowCustomResolution: > 0 })
            {
                requestedAtlasRes = mainLight.ShadowCustomResolution;
            }
            else if (mainLight is { ShadowResolution: >= 0 })
            {
                requestedAtlasRes = MapUnityShadowResolutionTier(mainLight.ShadowResolution, directional: true);
            }
            else if (shadowSettings is { MainLightShadowResolution: > 0 })
            {
                requestedAtlasRes = shadowSettings.MainLightShadowResolution;
            }
            else
            {
                requestedAtlasRes = ShadowMapSize;
            }

            int maxAtlasDim = GetMaxShadowAtlasDimension();
            if (requestedAtlasRes > maxAtlasDim || requestedAtlasRes < atlasCols || requestedAtlasRes % atlasCols != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(shadowSettings),
                    $"Cannot divide a {requestedAtlasRes}px shadow atlas into {atlasCols} columns on a device supporting {maxAtlasDim}px textures.");
            }
            int tileSize = requestedAtlasRes / atlasCols;
            atlasWidth = tileSize * atlasCols;
            atlasHeight = tileSize * atlasRows;
            return tileSize;
        }

        private static int ResolveAdditionalLightRequestedTileSize(
            Scene3DLightInfo light,
            Scene3DShadowSettingsInfo? shadowSettings,
            int gridDim)
        {
            if (light.ShadowCustomResolution > 0)
            {
                return light.ShadowCustomResolution;
            }
            if (light.ShadowResolution >= 0)
            {
                return MapUnityShadowResolutionTier(light.ShadowResolution, directional: false);
            }
            int baseAtlas = shadowSettings is { AdditionalLightShadowResolution: > 0 }
                ? shadowSettings.AdditionalLightShadowResolution
                : 1024;
            return baseAtlas / gridDim;
        }

        private static bool ClassifyShadowCasterDynamic(
            Dictionary<int, ShadowCasterMotionEntry> motionState,
            in Scene3DShaderDraw item,
            bool isMutableVertexStreams,
            bool isAnimatedMaterial,
            ulong meshRev)
        {
            if (isMutableVertexStreams || isAnimatedMaterial)
            {
                ref var mutableEntry = ref CollectionsMarshal.GetValueRefOrAddDefault(motionState, item.ItemIndex, out _);
                mutableEntry.LastWorldUnity = item.WorldUnity;
                mutableEntry.LastMeshRevision = meshRev;
                mutableEntry.HasSeen = true;
                mutableEntry.MarkedDynamic = true;
                return true;
            }

            if (item.StaticShadowCaster)
            {
                return false;
            }

            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(motionState, item.ItemIndex, out bool exists);
            if (!exists || !entry.HasSeen)
            {
                entry = new ShadowCasterMotionEntry
                {
                    LastWorldUnity = item.WorldUnity,
                    LastMeshRevision = meshRev,
                    HasSeen = true,
                    MarkedDynamic = false
                };
                return false;
            }

            if (entry.LastWorldUnity != item.WorldUnity || entry.LastMeshRevision != meshRev)
            {
                entry.LastWorldUnity = item.WorldUnity;
                entry.LastMeshRevision = meshRev;
                entry.MarkedDynamic = true;
            }

            return entry.MarkedDynamic;
        }

        private ulong ComputeWalkAvatarShadowKeyForMatrix(in NumericsMatrix4x4 lightViewProj, NumericsVector4 biasVec)
        {
            var payload = _activeWalkAvatar;
            if (payload == null)
            {
                return 0UL;
            }

            const ulong prime = 1099511628211UL;
            ulong h = 14695981039346656037UL;
            h = (h ^ unchecked((uint)payload.GeometryVersion)) * prime;
            h = (h ^ unchecked((uint)payload.SkinPoseHash)) * prime;
            h = (h ^ (payload.SkinMatrices is { Length: > 0 } ? 1UL : 0UL)) * prime;

            var world = payload.WorldUnity;
            var worldWords = MemoryMarshal.Cast<NumericsMatrix4x4, uint>(MemoryMarshal.CreateReadOnlySpan(in world, 1));
            for (int i = 0; i < worldWords.Length; i++)
            {
                h = (h ^ worldWords[i]) * prime;
            }

            var lvpWords = MemoryMarshal.Cast<NumericsMatrix4x4, uint>(MemoryMarshal.CreateReadOnlySpan(in lightViewProj, 1));
            for (int i = 0; i < lvpWords.Length; i++)
            {
                h = (h ^ lvpWords[i]) * prime;
            }

            var biasWords = MemoryMarshal.Cast<NumericsVector4, uint>(MemoryMarshal.CreateReadOnlySpan(in biasVec, 1));
            for (int i = 0; i < biasWords.Length; i++)
            {
                h = (h ^ biasWords[i]) * prime;
            }

            return h == 0UL ? 1UL : h;
        }

        private unsafe void DrawWalkAvatarShadowToTarget(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            in NumericsMatrix4x4 lightViewProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 biasVec,
            bool countAsDirShadowDraw)
        {
            var payload = _activeWalkAvatar;
            if (payload == null || !depthTarget.IsValid)
            {
                return;
            }

            EnsureWalkAvatarGeometryUploaded(payload);
            var batches = _walkAvatarGpuBatches;
            var materials = _walkAvatarGpuMaterials;
            if (!_walkAvatarVertexBuffer.IsValid || batches == null || materials == null)
            {
                return;
            }

            SyncWalkAvatarSkinCbBeforePass(payload, out bool hasSkinning);

            float lLenSq = lightDirLH.LengthSquared();
            var lightDir = lLenSq > 1e-8f ? lightDirLH / MathF.Sqrt(lLenSq) : NumericsVector3.UnitY;

            bool useRing = EnsureCbRingBuffer();
            CbRingSlice skinSlice = default;
            int shadowCbBaseSlice = 0;
            if (useRing)
            {
                int skinAligned = AlignCbRingSize(WalkAvatarBuiltinShaders.MaxSkinJoints * Unsafe.SizeOf<NumericsMatrix4x4>());
                int shadowCbAligned = AlignCbRingSize(Unsafe.SizeOf<WalkAvatarShadowCb>());
                int totalBytes = checked(skinAligned + materials.Length * shadowCbAligned);
                _chunkSliceCount = 0;
                nint mapped = BeginCbRingChunkMap(totalBytes, out int startOffset);
                int writeOffset = startOffset;
                try
                {
                    skinSlice = PackWalkAvatarSkinToRing(mapped, ref writeOffset);
                    shadowCbBaseSlice = _chunkSliceCount;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        var mat = materials[i];
                        var shadowCb = new WalkAvatarShadowCb
                        {
                            LightViewProj = lightViewProj,
                            ObjectToWorld = payload.WorldUnity,
                            ShadowBias = new NumericsVector4(biasVec.X, biasVec.Y, hasSkinning ? 1f : 0f, 0f),
                            LightDir = new NumericsVector4(lightDir, 0f),
                            Cutoff = new NumericsVector4(
                                Math.Clamp(mat.Data.AlphaCutoff, 0f, 1f),
                                Math.Clamp(mat.Data.BaseColorFactor.W, 0f, 1f),
                                mat.Data.BaseColorMap != null ? 1f : 0f,
                                0f)
                        };
                        AppendChunkSlice(PackStructToRing(mapped, ref writeOffset, in shadowCb));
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
                for (int i = 0; i < materials.Length; i++)
                {
                    var mat = materials[i];
                    var shadowCb = new WalkAvatarShadowCb
                    {
                        LightViewProj = lightViewProj,
                        ObjectToWorld = payload.WorldUnity,
                        ShadowBias = new NumericsVector4(biasVec.X, biasVec.Y, hasSkinning ? 1f : 0f, 0f),
                        LightDir = new NumericsVector4(lightDir, 0f),
                        Cutoff = new NumericsVector4(
                            Math.Clamp(mat.Data.AlphaCutoff, 0f, 1f),
                            Math.Clamp(mat.Data.BaseColorFactor.W, 0f, 1f),
                            mat.Data.BaseColorMap != null ? 1f : 0f,
                            0f)
                    };
                    _device.UpdateBuffer(mat.ShadowCb, MemoryMarshal.CreateReadOnlySpan(ref shadowCb, 1));
                }
            }

            bool isMirrored = IsMirroredTransform(payload.WorldUnity);
            bool frontCcw = !isMirrored;
            GpuGraphicsPipelineHandle lastPipe = default;
            GpuTextureHandle lastAlphaTex = default;

            for (int i = 0; i < batches.Length; i++)
            {
                var batch = batches[i];
                if (batch.IndexCount < 3 || !batch.IndexBuffer.IsValid)
                {
                    continue;
                }

                var mat = materials[batch.MaterialIndex];
                if (mat.Data.AlphaMode == 2)
                {
                    continue;
                }

                bool alphaClip = mat.Data.AlphaMode == 1;
                var pipe = GetWalkAvatarShadowPipeline(alphaClip, mat.Data.DoubleSided || alphaClip, frontCcw);
                if (pipe != lastPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: depthTarget,
                        Pipeline: pipe,
                        ViewportX: viewportX,
                        ViewportY: viewportY,
                        ViewportWidth: viewportWidth,
                        ViewportHeight: viewportHeight));
                    if (useRing)
                    {
                        _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinCbSlot, _cbRingBuffer, skinSlice.ByteOffset, skinSlice.ByteSize);
                    }
                    else
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinCbSlot, _walkAvatarSkinCb);
                    }
                    lastPipe = pipe;
                    lastAlphaTex = default;
                }

                _device.SetGeometry(_walkAvatarVertexBuffer, batch.IndexBuffer, WalkAvatarBuiltinShaders.VertexStride, PreviewPrimitiveTopology.TriangleList);
                if (useRing)
                {
                    var slice = _chunkSlices[shadowCbBaseSlice + batch.MaterialIndex];
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarShadowCb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    if (alphaClip)
                    {
                        _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarShadowCb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    }
                }
                else
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarShadowCb.Slot, mat.ShadowCb);
                    if (alphaClip)
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarShadowCb.Slot, mat.ShadowCb);
                    }
                }
                if (alphaClip && mat.BaseColorMap != lastAlphaTex)
                {
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.BaseColorMapSlot, mat.BaseColorMap);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.LinearWrapSamplerSlot, _walkAvatarLinearWrapSampler);
                    lastAlphaTex = mat.BaseColorMap;
                }

                _device.DrawIndexed(batch.IndexCount, 0);
                if (countAsDirShadowDraw)
                {
                    LastFrameDirShadowDrawCount++;
                }
                else
                {
                    LastFrameHdrpShadowDrawCount++;
                }
                LastFrameDrawCallCount++;
            }
        }

        internal static void ComputeDirectionalShadowMatrices(
            in NumericsMatrix4x4 cameraView,
            in NumericsMatrix4x4 cameraReversedProjection,
            NumericsVector3 cameraEyeLH,
            float cameraNear,
            float cameraFar,
            NumericsVector3 mainLightDirLH,
            NumericsVector3 castersMinLH,
            NumericsVector3 castersMaxLH,
            int shadowMapSize,
            out NumericsMatrix4x4 lightView,
            out NumericsMatrix4x4 lightOrthoRev,
            out NumericsMatrix4x4 worldToShadow0,
            out NumericsVector3 splitSphereCenterLH,
            out float splitSphereRadiusSq,
            out float texelWorldSize,
            out float shadowFadeScale,
            out float shadowFadeBias,
            NumericsVector3? receiversMinLH = null,
            NumericsVector3? receiversMaxLH = null) =>
            ComputeDirectionalShadowMatricesCore(
                in cameraView,
                in cameraReversedProjection,
                cameraEyeLH,
                cameraNear,
                cameraFar,
                mainLightDirLH,
                castersMinLH,
                castersMaxLH,
                shadowMapSize,
                out lightView,
                out lightOrthoRev,
                out worldToShadow0,
                out splitSphereCenterLH,
                out splitSphereRadiusSq,
                out texelWorldSize,
                out shadowFadeScale,
                out shadowFadeBias,
                out _, out _, out _, out _, out _, out _, out _, out _, out _,
                receiversMinLH,
                receiversMaxLH);

        private static void ComputeDirectionalShadowMatricesCore(
            in NumericsMatrix4x4 cameraView,
            in NumericsMatrix4x4 cameraReversedProjection,
            NumericsVector3 cameraEyeLH,
            float cameraNear,
            float cameraFar,
            NumericsVector3 mainLightDirLH,
            NumericsVector3 castersMinLH,
            NumericsVector3 castersMaxLH,
            int shadowMapSize,
            out NumericsMatrix4x4 lightView,
            out NumericsMatrix4x4 lightOrthoRev,
            out NumericsMatrix4x4 worldToShadow0,
            out NumericsVector3 splitSphereCenterLH,
            out float splitSphereRadiusSq,
            out float texelWorldSize,
            out float shadowFadeScale,
            out float shadowFadeBias,
            out NumericsVector3 orthoXAxis,
            out NumericsVector3 orthoYAxis,
            out NumericsVector3 orthoZAxis,
            out float orthoMinX,
            out float orthoMaxX,
            out float orthoMinY,
            out float orthoMaxY,
            out float orthoFarWorldZ,
            out float orthoNearWorldZ,
            NumericsVector3? receiversMinLH = null,
            NumericsVector3? receiversMaxLH = null)
        {
            ShadowCascadeMath.BuildLightBasis(mainLightDirLH, out var xAxis, out var yAxis, out var dirToLight);

            bool hasReceivers = receiversMinLH.HasValue && receiversMaxLH.HasValue
                && float.IsFinite(receiversMinLH.Value.X) && float.IsFinite(receiversMaxLH.Value.X);
            var sceneMinLH = hasReceivers ? NumericsVector3.Min(castersMinLH, receiversMinLH!.Value) : castersMinLH;
            var sceneMaxLH = hasReceivers ? NumericsVector3.Max(castersMaxLH, receiversMaxLH!.Value) : castersMaxLH;

            float sceneRadius = 0.5f * NumericsVector3.Distance(sceneMinLH, sceneMaxLH);
            float shadowDist = MathF.Max(sceneRadius * 2.5f, 15f);
            float effShadowDist = MathF.Min(MathF.Max(cameraFar, cameraNear + 1f), shadowDist);

            NumericsVector3 fitMin = sceneMinLH;
            NumericsVector3 fitMax = sceneMaxLH;
            var viewProj = cameraView * cameraReversedProjection;
            if (NumericsMatrix4x4.Invert(viewProj, out var invViewProj))
            {
                var farClip = NumericsVector4.Transform(new NumericsVector4(0f, 0f, -effShadowDist, 1f), cameraReversedProjection);
                float zFarSub = MathF.Abs(farClip.W) > 1e-6f ? Math.Clamp(farClip.Z / farClip.W, 0f, 1f) : 0f;

                var frustumMin = new NumericsVector3(float.PositiveInfinity);
                var frustumMax = new NumericsVector3(float.NegativeInfinity);
                Span<float> ndcX = [-1f, 1f];
                Span<float> ndcY = [-1f, 1f];
                Span<float> ndcZ = [1f, zFarSub];
                for (int ix = 0; ix < 2; ix++)
                {
                    for (int iy = 0; iy < 2; iy++)
                    {
                        for (int iz = 0; iz < 2; iz++)
                        {
                            var worldH = NumericsVector4.Transform(new NumericsVector4(ndcX[ix], ndcY[iy], ndcZ[iz], 1f), invViewProj);
                            if (MathF.Abs(worldH.W) > 1e-6f)
                            {
                                var p = new NumericsVector3(worldH.X, worldH.Y, worldH.Z) / worldH.W;
                                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                                {
                                    frustumMin = NumericsVector3.Min(frustumMin, p);
                                    frustumMax = NumericsVector3.Max(frustumMax, p);
                                }
                            }
                        }
                    }
                }

                if (float.IsFinite(frustumMin.X) && float.IsFinite(frustumMax.X))
                {
                    var interMin = NumericsVector3.Max(frustumMin, sceneMinLH);
                    var interMax = NumericsVector3.Min(frustumMax, sceneMaxLH);
                    if (interMin.X <= interMax.X && interMin.Y <= interMax.Y && interMin.Z <= interMax.Z)
                    {
                        fitMin = interMin;
                        fitMax = interMax;
                    }
                    else
                    {
                        var clampRadius = new NumericsVector3(effShadowDist);
                        var eyeMin = cameraEyeLH - clampRadius;
                        var eyeMax = cameraEyeLH + clampRadius;
                        var clampedMin = NumericsVector3.Max(sceneMinLH, eyeMin);
                        var clampedMax = NumericsVector3.Min(sceneMaxLH, eyeMax);
                        if (clampedMin.X <= clampedMax.X && clampedMin.Y <= clampedMax.Y && clampedMin.Z <= clampedMax.Z)
                        {
                            fitMin = clampedMin;
                            fitMax = clampedMax;
                        }
                    }
                }
            }

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            ProjectAabbOntoLightBasis(fitMin, fitMax, xAxis, yAxis, dirToLight, ref minX, ref maxX, ref minY, ref maxY, out float fitMinZ, out float fitMaxZ);

            float dummyMinX = float.PositiveInfinity, dummyMaxX = float.NegativeInfinity;
            float dummyMinY = float.PositiveInfinity, dummyMaxY = float.NegativeInfinity;
            ProjectAabbOntoLightBasis(castersMinLH, castersMaxLH, xAxis, yAxis, dirToLight,
                ref dummyMinX, ref dummyMaxX, ref dummyMinY, ref dummyMaxY, out float casterMinZ, out float casterMaxZ);

            float extentX = MathF.Max(maxX - minX, 0.5f);
            float extentY = MathF.Max(maxY - minY, 0.5f);
            float orthoExtent = MathF.Max(MathF.Max(extentX, extentY), 1f) * 1.08f;
            int safeMapSize = Math.Max(1, shadowMapSize);
            texelWorldSize = orthoExtent / safeMapSize;

            float centerX = MathF.Round((0.5f * (minX + maxX)) / texelWorldSize) * texelWorldSize;
            float centerY = MathF.Round((0.5f * (minY + maxY)) / texelWorldSize) * texelWorldSize;
            float halfExtent = 0.5f * orthoExtent;

            float zPad = MathF.Max(orthoExtent * 0.15f, 4f);
            float lightNearPlane = 0.5f;
            float nearWorldZ = MathF.Max(casterMaxZ, fitMaxZ) + zPad;
            float farWorldZ = MathF.Min(casterMinZ, fitMinZ) - zPad;
            float zSpan = MathF.Max(nearWorldZ - farWorldZ, 2f);
            float lightFarPlane = lightNearPlane + zSpan;
            float zShift = -(nearWorldZ + lightNearPlane);

            lightView = new NumericsMatrix4x4(
                xAxis.X, yAxis.X, dirToLight.X, 0f,
                xAxis.Y, yAxis.Y, dirToLight.Y, 0f,
                xAxis.Z, yAxis.Z, dirToLight.Z, 0f,
                0f, 0f, zShift, 1f);

            var orthoForward = NumericsMatrix4x4.CreateOrthographicOffCenter(
                centerX - halfExtent,
                centerX + halfExtent,
                centerY - halfExtent,
                centerY + halfExtent,
                lightNearPlane,
                lightFarPlane);
            lightOrthoRev = ConvertProjectionToReversedZ(orthoForward);
            worldToShadow0 = lightView * lightOrthoRev * ShadowNdcToTextureMatrix;

            splitSphereCenterLH = 0.5f * (fitMin + fitMax);
            float splitRadius = 0.5f * NumericsVector3.Distance(fitMin, fitMax) * 1.15f + 1f;
            splitSphereRadiusSq = splitRadius * splitRadius;

            ShadowCascadeMath.ComputeBorderAndDistanceFade(effShadowDist, 0.15f, out shadowFadeScale, out shadowFadeBias, out _);
            orthoXAxis = xAxis;
            orthoYAxis = yAxis;
            orthoZAxis = dirToLight;
            orthoMinX = centerX - halfExtent;
            orthoMaxX = centerX + halfExtent;
            orthoMinY = centerY - halfExtent;
            orthoMaxY = centerY + halfExtent;
            orthoFarWorldZ = farWorldZ;
            orthoNearWorldZ = nearWorldZ;
        }

        private static void ProjectAabbOntoLightBasis(
            NumericsVector3 min,
            NumericsVector3 max,
            NumericsVector3 xAxis,
            NumericsVector3 yAxis,
            NumericsVector3 zAxis,
            ref float minX,
            ref float maxX,
            ref float minY,
            ref float maxY,
            out float minZ,
            out float maxZ)
        {
            minZ = float.PositiveInfinity;
            maxZ = float.NegativeInfinity;
            for (int c = 0; c < 8; c++)
            {
                var corner = new NumericsVector3(
                    (c & 1) != 0 ? max.X : min.X,
                    (c & 2) != 0 ? max.Y : min.Y,
                    (c & 4) != 0 ? max.Z : min.Z);
                float lx = NumericsVector3.Dot(corner, xAxis);
                float ly = NumericsVector3.Dot(corner, yAxis);
                float lz = NumericsVector3.Dot(corner, zAxis);
                if (lx < minX) minX = lx;
                if (lx > maxX) maxX = lx;
                if (ly < minY) minY = ly;
                if (ly > maxY) maxY = ly;
                if (lz < minZ) minZ = lz;
                if (lz > maxZ) maxZ = lz;
            }
        }

        private void EnsureShadowResources() => EnsureShadowResources(ShadowMapSize, ShadowMapSize);

        private void EnsureShadowCommonResources()
        {
            if (_shadowResourcesInitialized)
            {
                return;
            }

            _shadowComparisonSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 1,
                Anisotropy: 1,
                MipBias: 0f,
                Comparison: true,
                ComparisonFunc: ShaderPreviewDepth.GEqual,
                BorderZero: true));
            _shadowLinearWrapSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 0));
            _fallbackShadowCasterCb = _device.CreateBuffer<ShadowCasterCb>(
                [ShadowCasterCb.CreateDefault()],
                PreviewBufferKind.Constant,
                mutable: true);
            _device.TagBufferCategory(_fallbackShadowCasterCb, GpuMemoryCategory.ConstantBuffers);
            _shadowFallbackWhiteTex = CreateSolidInternalTexture2D(255, 255, 255, 255, wrapMode: 0);
            _dirShadowTileClearPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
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
            _shadowResourcesInitialized = true;
        }

        private void EnsureShadowResources(int width, int height)
        {
            EnsureShadowCommonResources();
            if (_shadowMap.IsValid && _shadowMapWidth == width && _shadowMapHeight == height)
            {
                return;
            }

            ReleaseTexture(_shadowMap);
            _shadowMap = default;
            ReleaseTexture(_staticShadowMap);
            _staticShadowMap = default;
            _staticShadowMapWidth = 0;
            _staticShadowMapHeight = 0;
            _staticShadowMapValid = false;
            _shadowMapContainsDynamic = false;
            _shadowMapContainsWalkAvatar = false;
            _lastWalkAvatarShadowKey = 0;
            Array.Clear(_dirCascadeCache);

            _shadowMap = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_shadowMap, GpuMemoryCategory.ShadowMaps);
            _shadowMapWidth = width;
            _shadowMapHeight = height;
        }

        private bool CanAllocateStaticShadowBackup(int width, int height)
        {
            var budget = _device.QueryMemoryBudget();
            if (!budget.BudgetQuerySupported || budget.LocalBudgetBytes <= 0L)
            {
                return true;
            }

            long neededBytes = (long)Math.Max(1, width) * Math.Max(1, height) * 4L;
            long availableBytes = Math.Max(0L, budget.LocalBudgetBytes - budget.LocalUsageBytes);
            return availableBytes >= neededBytes;
        }

        private void EnsureStaticShadowMap(int width, int height)
        {
            int safeW = Math.Max(1, width);
            int safeH = Math.Max(1, height);
            if (_staticShadowMap.IsValid && _staticShadowMapWidth == safeW && _staticShadowMapHeight == safeH)
            {
                return;
            }

            ReleaseTexture(_staticShadowMap);
            _staticShadowMap = _device.CreateTexture(new PreviewTextureDesc(
                Width: safeW,
                Height: safeH,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_staticShadowMap, GpuMemoryCategory.ShadowMaps);
            _staticShadowMapWidth = safeW;
            _staticShadowMapHeight = safeH;
            _staticShadowMapValid = false;
        }

        private void EnsureAdditionalShadowAtlas(int atlasSize, int tileSize, int gridDim)
        {
            EnsureShadowCommonResources();
            if (_additionalShadowAtlas.IsValid
                && _additionalShadowAtlasSize == atlasSize
                && _additionalShadowTileSize == tileSize
                && _additionalShadowGridDim == gridDim)
            {
                return;
            }

            ReleaseTexture(_additionalShadowAtlas);
            _additionalShadowAtlas = default;
            ReleaseTexture(_staticAdditionalShadowAtlas);
            _staticAdditionalShadowAtlas = default;
            _additionalShadowStaticMapValid = false;

            _additionalShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: atlasSize,
                Height: atlasSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(_additionalShadowAtlas, GpuMemoryCategory.ShadowMaps);
            _device.ClearDepth(_additionalShadowAtlas, 0f, clearStencil: false);

            _additionalShadowAtlasSize = atlasSize;
            _additionalShadowTileSize = tileSize;
            _additionalShadowGridDim = gridDim;
            int capacity = gridDim * gridDim;
            EnsureAdditionalShadowSlotCapacity(capacity);
            Array.Clear(_additionalShadowSlots);
        }

        private void EnsureStaticAdditionalShadowAtlas(int atlasSize)
        {
            if (_staticAdditionalShadowAtlas.IsValid && _additionalShadowAtlasSize == atlasSize && _additionalShadowStaticMapValid)
            {
                return;
            }
            if (!_staticAdditionalShadowAtlas.IsValid)
            {
                _staticAdditionalShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                    Width: atlasSize,
                    Height: atlasSize,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: false));
                _device.TagTextureCategory(_staticAdditionalShadowAtlas, GpuMemoryCategory.ShadowMaps);
            }
            _additionalShadowStaticMapValid = true;
        }

        private void EnsureAdditionalShadowSlotCapacity(int requiredSlots)
        {
            if (_additionalShadowSlotCapacity >= requiredSlots)
            {
                return;
            }

            int oldCap = _additionalShadowSlots.Length;
            int newCap = Math.Max(4, requiredSlots);
            Array.Resize(ref _additionalShadowSlots, newCap);
            Array.Resize(ref _additionalShadowFaceStaticIndices, newCap);
            Array.Resize(ref _additionalShadowFaceDynamicIndices, newCap);
            for (int i = oldCap; i < newCap; i++)
            {
                _additionalShadowFaceStaticIndices[i] = new List<int>();
                _additionalShadowFaceDynamicIndices[i] = new List<int>();
            }
            Array.Resize(ref _additionalShadowFaceStaticHashes, newCap);
            Array.Resize(ref _additionalShadowFaceDynamicHashes, newCap);
            Array.Resize(ref _additionalShadowFaceWalkKeys, newCap);
            Array.Resize(ref _additionalShadowFaceViews, newCap);
            Array.Resize(ref _additionalShadowFaceProjs, newCap);
            Array.Resize(ref _additionalShadowFaceLightDirs, newCap);
            Array.Resize(ref _additionalShadowTileNeedsStatic, newCap);
            Array.Resize(ref _additionalShadowTileHasDynamic, newCap);
            _additionalShadowSlotCapacity = newCap;
        }

        private void ClearShadowAtlasTile(GpuTextureHandle atlasTarget, int viewportX, int viewportY, int tileWidth, int tileHeight)
        {
            EnsureShadowCommonResources();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: default,
                DepthTarget: atlasTarget,
                Pipeline: _dirShadowTileClearPipeline,
                ViewportX: viewportX,
                ViewportY: viewportY,
                ViewportWidth: tileWidth,
                ViewportHeight: tileHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.DrawVertices(3);
        }

        private void EnsureScreenSpaceShadowResources(int width, int height)
        {
            if (!_screenSpaceShadowPipelineInitialized)
            {
                _screenSpaceShadowPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ScreenSpaceShadowCollectPs),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false
                    },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _screenSpaceShadowCb = _device.CreateBuffer<ScreenSpaceShadowCb>(
                    [ScreenSpaceShadowCb.CreateDefault()],
                    PreviewBufferKind.Constant,
                    mutable: true);
                _device.TagBufferCategory(_screenSpaceShadowCb, GpuMemoryCategory.ConstantBuffers);
                _screenSpaceShadowPipelineInitialized = true;
            }

            if (_screenSpaceShadowTarget.IsValid && _screenSpaceShadowWidth == width && _screenSpaceShadowHeight == height)
            {
                return;
            }

            ReleaseTexture(_screenSpaceShadowTarget);
            ReleaseSampler(_screenSpaceShadowSampler);

            _screenSpaceShadowTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.R8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _device.TagTextureCategory(_screenSpaceShadowTarget, GpuMemoryCategory.ShadowMaps);
            _screenSpaceShadowSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            _screenSpaceShadowWidth = width;
            _screenSpaceShadowHeight = height;
        }

        private GpuGraphicsPipelineHandle GetFallbackShadowCasterPipeline(
            bool alphaClip,
            ShaderPreviewCull cull,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            bool cameraDepth = false)
        {
            var key = (alphaClip, cull, frontCounterClockwise, vertexLayout, cameraDepth);
            if (_fallbackShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = new ShaderPreviewState
            {
                Cull = cull,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = true,
                ZClip = true,
                Blend = false,
                OffsetFactor = cameraDepth ? 0f : -1.5f,
                OffsetUnits = cameraDepth ? 0 : -2
            };
            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(alphaClip
                    ? SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs
                    : SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: true,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetFallbackShadowCasterInstancedPipeline(
            bool alphaClip,
            ShaderPreviewCull cull,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (alphaClip, cull, frontCounterClockwise, vertexLayout);
            if (_fallbackShadowCasterInstancedPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = new ShaderPreviewState
            {
                Cull = cull,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = true,
                ZClip = true,
                Blend = false,
                OffsetFactor = -1.5f,
                OffsetUnits = -2
            };
            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterInstancedVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(alphaClip
                    ? SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs
                    : SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: true,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackShadowCasterInstancedPipelines.Add(key, pipeline);
            return pipeline;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int MeasureFallbackShadowInstancesCbRingBytes(int instanceCount) =>
            AlignCbRingSize(instanceCount * ShadowCasterInstanceCb.ElementSizeInBytes);

        private unsafe CbRingSlice PackFallbackShadowInstancesToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            ReadOnlySpan<Scene3DShaderDraw> castersSpan,
            ReadOnlySpan<int> indexMap,
            int startCursor,
            int instanceCount)
        {
            int byteLen = instanceCount * ShadowCasterInstanceCb.ElementSizeInBytes;
            int alignedLen = AlignCbRingSize(byteLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;

            var destPtr = (NumericsMatrix4x4*)(mappedBase + offset);
            for (int i = 0; i < instanceCount; i++)
            {
                destPtr[i] = castersSpan[indexMap[startCursor + i]].WorldUnity;
            }

            if (alignedLen > byteLen)
            {
                new Span<byte>((byte*)(mappedBase + offset + byteLen), alignedLen - byteLen).Clear();
            }

            LastFrameCbRingSliceCount++;
            return new CbRingSlice(offset, alignedLen);
        }

        private GpuGraphicsPipelineHandle GetRealShadowCasterPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            ShaderPreviewCull cullOverride,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (pass, cullOverride, frontCounterClockwise, vertexLayout);
            if (_realShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            bool useDefaultBias = pass.State.OffsetFactor == 0f && pass.State.OffsetUnits == 0;
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                AlphaToMask = pass.State.AlphaToMask,
                OffsetFactor = useDefaultBias ? 1.5f : pass.State.OffsetFactor,
                OffsetUnits = useDefaultBias ? 2 : pass.State.OffsetUnits
            };
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                state,
                gpu.VertexAttributes,
                depthOnly: true,
                frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                vertexLayout: vertexLayout);
            _realShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private void ResetShadowSceneState()
        {
            ReleaseTexture(_screenSpaceShadowTarget);
            _screenSpaceShadowTarget = default;
            _screenSpaceShadowWidth = 0;
            _screenSpaceShadowHeight = 0;
            ReleaseTexture(_additionalShadowAtlas);
            ReleaseTexture(_staticAdditionalShadowAtlas);
            _additionalShadowAtlas = default;
            _staticAdditionalShadowAtlas = default;
            _additionalShadowAtlasSize = 0;
            _additionalShadowTileSize = 0;
            _additionalShadowGridDim = 0;
            _additionalShadowStaticMapValid = false;
            Array.Clear(_additionalShadowSlots);
            _additionalShadowOrderedLights.Clear();
            _additionalShadowCandidates.Clear();
            _additionalShadowSphereQueryScratch.Clear();
            _staticShadowMapValid = false;
            _shadowMapContainsDynamic = false;
            _shadowMapContainsWalkAvatar = false;
            _lastWalkAvatarShadowKey = 0;
            _shadowCastersScratch.Clear();
            _dirShadowMotionState.Clear();
            _hdrpShadowMotionState.Clear();
            _dirShadowCulledIndices.Clear();
            _dirShadowStaticCulledIndices.Clear();
            _dirShadowDynamicCulledIndices.Clear();
            for (int c = 0; c < _dirCascadeCulledIndices.Length; c++)
            {
                _dirCascadeCulledIndices[c].Clear();
                _dirCascadeStaticIndices[c].Clear();
                _dirCascadeDynamicIndices[c].Clear();
            }
            Array.Clear(_dirCascadeCache);
            _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowCasterCache = Array.Empty<CachedShadowCasterState>();
            _dirShadowDirtyIndicesScratch = Array.Empty<int>();
            _dirShadowDirtyMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowDirtyMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowLbvhCount = 0;
            _dirShadowLbvhHash = 0;
            _dirShadowDynamicHash = 0;
            foreach (var pipeline in _realShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _realShadowCasterPipelines.Clear();
        }

        private void DisposeShadowResources()
        {
            ReleaseTexture(_shadowMap);
            ReleaseTexture(_staticShadowMap);
            ReleaseTexture(_additionalShadowAtlas);
            ReleaseTexture(_staticAdditionalShadowAtlas);
            ReleaseFallbackLightingAndUrpShadowBuffers();
            ReleaseGraphicsPipeline(_dirShadowTileClearPipeline);
            ReleaseSampler(_shadowComparisonSampler);
            ReleaseSampler(_shadowLinearWrapSampler);
            ReleaseBuffer(_fallbackShadowCasterCb);
            ReleaseBuffer(_fallbackShadowInstanceCb);
            _fallbackShadowInstanceCb = default;
            _fallbackShadowInstancePackScratch = null;
            ReleaseTexture(_shadowFallbackWhiteTex.Image);
            ReleaseSampler(_shadowFallbackWhiteTex.Sampler);
            ReleaseBuffer(_screenSpaceShadowCb);
            ReleaseTexture(_screenSpaceShadowTarget);
            ReleaseSampler(_screenSpaceShadowSampler);

            _shadowMap = default;
            _shadowMapWidth = 0;
            _shadowMapHeight = 0;
            _staticShadowMap = default;
            _staticShadowMapWidth = 0;
            _staticShadowMapHeight = 0;
            _additionalShadowAtlas = default;
            _staticAdditionalShadowAtlas = default;
            _dirShadowTileClearPipeline = default;
            _additionalShadowAtlasSize = 0;
            _additionalShadowTileSize = 0;
            _additionalShadowGridDim = 0;
            _additionalShadowSlotCapacity = 0;
            _additionalShadowStaticMapValid = false;
            _additionalShadowSlots = Array.Empty<AdditionalShadowTileSlot>();
            _additionalShadowOrderedLights.Clear();
            _additionalShadowCandidates.Clear();
            _additionalShadowSphereQueryScratch.Clear();
            _additionalShadowFaceStaticIndices = Array.Empty<List<int>>();
            _additionalShadowFaceDynamicIndices = Array.Empty<List<int>>();
            _additionalShadowFaceStaticHashes = Array.Empty<ulong>();
            _additionalShadowFaceDynamicHashes = Array.Empty<ulong>();
            _additionalShadowFaceWalkKeys = Array.Empty<ulong>();
            _additionalShadowFaceViews = Array.Empty<NumericsMatrix4x4>();
            _additionalShadowFaceProjs = Array.Empty<NumericsMatrix4x4>();
            _additionalShadowFaceLightDirs = Array.Empty<NumericsVector3>();
            _additionalShadowTileNeedsStatic = Array.Empty<bool>();
            _additionalShadowTileHasDynamic = Array.Empty<bool>();
            _additionalShadowWorldToShadowScratch = Array.Empty<NumericsMatrix4x4>();
            _additionalShadowSlicesScratch = Array.Empty<int>();
            _additionalShadowStrengthsScratch = Array.Empty<float>();
            _additionalShadowSoftScratch = Array.Empty<bool>();
            _staticShadowMapValid = false;
            _shadowMapContainsDynamic = false;
            _shadowMapContainsWalkAvatar = false;
            _lastWalkAvatarShadowKey = 0;
            _shadowComparisonSampler = default;
            _shadowLinearWrapSampler = default;
            _fallbackShadowCasterCb = default;
            _shadowFallbackWhiteTex = default;
            _screenSpaceShadowCb = default;
            _screenSpaceShadowTarget = default;
            _screenSpaceShadowSampler = default;
            _screenSpaceShadowWidth = 0;
            _screenSpaceShadowHeight = 0;
            _shadowResourcesInitialized = false;
            _screenSpaceShadowPipelineInitialized = false;
            ReleaseGraphicsPipeline(_screenSpaceShadowPipeline);
            _screenSpaceShadowPipeline = default;
            _shadowCastersScratch.Clear();
            _dirShadowMotionState.Clear();
            _hdrpShadowMotionState.Clear();
            _dirShadowCulledIndices.Clear();
            _dirShadowStaticCulledIndices.Clear();
            _dirShadowDynamicCulledIndices.Clear();
            for (int c = 0; c < _dirCascadeCulledIndices.Length; c++)
            {
                _dirCascadeCulledIndices[c].Clear();
                _dirCascadeStaticIndices[c].Clear();
                _dirCascadeDynamicIndices[c].Clear();
            }
            Array.Clear(_dirCascadeCache);
            _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowCasterCache = Array.Empty<CachedShadowCasterState>();
            _dirShadowDirtyIndicesScratch = Array.Empty<int>();
            _dirShadowDirtyMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowDirtyMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowLbvhCount = 0;
            _dirShadowLbvhHash = 0;
            _dirShadowDynamicHash = 0;
            foreach (var pipeline in _realShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _realShadowCasterPipelines.Clear();
            foreach (var pipeline in _fallbackShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackShadowCasterPipelines.Clear();
            foreach (var pipeline in _fallbackShadowCasterInstancedPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackShadowCasterInstancedPipelines.Clear();
        }
    }
}

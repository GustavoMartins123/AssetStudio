#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private sealed class WalkAvatarTextureKeyComparer : IEqualityComparer<(ShaderPreviewTexture Texture, bool Srgb)>
        {
            public static readonly WalkAvatarTextureKeyComparer Instance = new();

            public bool Equals((ShaderPreviewTexture Texture, bool Srgb) x, (ShaderPreviewTexture Texture, bool Srgb) y)
                => x.Srgb == y.Srgb && ReferenceEquals(x.Texture, y.Texture);

            public int GetHashCode((ShaderPreviewTexture Texture, bool Srgb) obj)
                => HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Texture), obj.Srgb);
        }

        private sealed class WalkAvatarGpuMaterial(
            Scene3DWalkAvatarMaterialData data,
            GpuBufferHandle materialCb,
            GpuBufferHandle shadowCb,
            GpuTextureHandle baseColorMap,
            GpuTextureHandle metallicRoughnessMap,
            GpuTextureHandle normalMap,
            bool ownsBaseColorMap,
            bool ownsMetallicRoughnessMap,
            bool ownsNormalMap)
        {
            public Scene3DWalkAvatarMaterialData Data { get; } = data;
            public GpuBufferHandle MaterialCb { get; } = materialCb;
            public GpuBufferHandle ShadowCb { get; } = shadowCb;
            public GpuTextureHandle BaseColorMap { get; } = baseColorMap;
            public GpuTextureHandle MetallicRoughnessMap { get; } = metallicRoughnessMap;
            public GpuTextureHandle NormalMap { get; } = normalMap;
            public bool OwnsBaseColorMap { get; } = ownsBaseColorMap;
            public bool OwnsMetallicRoughnessMap { get; } = ownsMetallicRoughnessMap;
            public bool OwnsNormalMap { get; } = ownsNormalMap;
        }

        private readonly record struct WalkAvatarGpuBatch(
            int MaterialIndex,
            GpuBufferHandle IndexBuffer,
            int IndexCount,
            NumericsVector3 LocalCentroid);

        private readonly record struct WalkAvatarTransparentBatchSortEntry(
            int BatchIndex,
            float DistanceSq);

        private static readonly Comparison<WalkAvatarTransparentBatchSortEntry> WalkAvatarTransparentSortComparison =
            static (a, b) => b.DistanceSq.CompareTo(a.DistanceSq);

        private Scene3DWalkAvatarGpuPayload? _activeWalkAvatar;
        private int _walkAvatarUploadedGeometryVersion = -1;
        private int _walkAvatarUploadedMorphHash;
        private bool _walkAvatarVertexBufferMutable;
        private int _walkAvatarVertexBufferCount;
        private GpuBufferHandle _walkAvatarVertexBuffer;
        private WalkAvatarGpuBatch[]? _walkAvatarGpuBatches;
        private WalkAvatarGpuMaterial[]? _walkAvatarGpuMaterials;
        private readonly List<GpuTextureHandle> _walkAvatarOwnedTextures = new();
        private readonly List<WalkAvatarTransparentBatchSortEntry> _walkAvatarTransparentOrderScratch = new();

        private GpuBufferHandle _walkAvatarFrameCb;
        private GpuBufferHandle _walkAvatarObjectCb;
        private GpuBufferHandle _walkAvatarSkinSb;
        private int _walkAvatarSkinSbBytes;
        private GpuBufferHandle _walkAvatarPrevSkinSb;
        private int _walkAvatarPrevSkinSbBytes;
        private GpuBufferHandle _walkAvatarLocalLightsSb;
        private int _walkAvatarLocalLightsSbBytes;
        private WalkAvatarLocalLightGpu[] _walkAvatarLocalLightsScratch = [];
        private GpuBufferHandle _walkAvatarContactShadowCb;
        private GpuBufferHandle _walkAvatarContactShadowVb;
        private GpuBufferHandle _walkAvatarContactShadowIb;
        private GpuSamplerHandle _walkAvatarLinearWrapSampler;
        private GpuTextureHandle _walkAvatarWhiteTex;
        private GpuTextureHandle _walkAvatarNormalTex;
        private GpuTextureHandle _walkAvatarDummyShadowTex;
        private GpuSamplerHandle _walkAvatarShadowCmpSampler;
        private bool _walkAvatarCommonInitialized;

        private bool _walkAvatarSkinIdentityUploaded;
        private bool _walkAvatarHasUploadedSkin;
        private int _walkAvatarUploadedSkinVersion = -1;
        private int _walkAvatarUploadedSkinPoseHash;
        private int _walkAvatarUploadedSkinCount;
        private NumericsMatrix4x4[] _walkAvatarPrevSkinScratch = [];
        private int _walkAvatarPrevSkinCount;
        private bool _walkAvatarPrevHasSkin;
        private NumericsMatrix4x4 _walkAvatarPrevWorldUnity = NumericsMatrix4x4.Identity;
        private int _walkAvatarPrevGeometryVersion = -1;
        private bool _walkAvatarHasPrevFrame;
        private bool _walkAvatarCurrSkinHasHistoryCopy;
        private NumericsMatrix4x4[] _walkAvatarCurrSkinSnapshotScratch = [];
        private int _walkAvatarCurrSkinSnapshotCount;

        private readonly Dictionary<(bool DoubleSided, bool AlphaBlend, bool FrontCcw, PreviewTextureFormat ColorFormat), GpuGraphicsPipelineHandle> _walkAvatarMainPipelines = new();
        private readonly Dictionary<(bool FrontCcw, PreviewTextureFormat ColorFormat), GpuGraphicsPipelineHandle> _walkAvatarOutlinePipelines = new();
        private readonly Dictionary<(bool AlphaClip, bool DoubleSided, bool FrontCcw), GpuGraphicsPipelineHandle> _walkAvatarShadowPipelines = new();
        private readonly Dictionary<(bool DoubleSided, bool FrontCcw, PreviewTextureFormat ColorFormat), GpuGraphicsPipelineHandle> _walkAvatarMotionPipelines = new();
        private readonly Dictionary<PreviewTextureFormat, GpuGraphicsPipelineHandle> _walkAvatarContactShadowPipelines = new();

        internal bool HasActiveWalkAvatar => _activeWalkAvatar != null;

        internal bool HasActiveWalkAvatarShadowCaster =>
            _activeWalkAvatar is { Batches.Length: > 0, Materials.Length: > 0 };

        internal bool HasActiveWalkAvatarTransparentBatches
        {
            get
            {
                var payload = _activeWalkAvatar;
                if (payload == null || payload.Batches.Length == 0 || payload.Materials.Length == 0)
                {
                    return false;
                }
                for (int i = 0; i < payload.Batches.Length; i++)
                {
                    int mi = payload.Batches[i].MaterialIndex;
                    if ((uint)mi < (uint)payload.Materials.Length && payload.Materials[mi].AlphaMode == 2)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        internal void SetWalkAvatar(Scene3DWalkAvatarGpuPayload? payload)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(_activeWalkAvatar, payload)
                && _activeWalkAvatar != null
                && payload != null
                && _activeWalkAvatar.GeometryVersion != payload.GeometryVersion)
            {
                _walkAvatarHasPrevFrame = false;
            }
            _activeWalkAvatar = payload;
        }

        internal void ClearWalkAvatar()
        {
            _activeWalkAvatar = null;
            _walkAvatarHasPrevFrame = false;
            _walkAvatarPrevGeometryVersion = -1;
        }

        internal void ComputeWalkAvatarShadowBounds(out NumericsVector3 minW, out NumericsVector3 maxW)
        {
            var payload = _activeWalkAvatar;
            if (payload == null)
            {
                minW = default;
                maxW = default;
                return;
            }
            minW = payload.WorldCenterUnity - payload.WorldBoundsExtentUnity;
            maxW = payload.WorldCenterUnity + payload.WorldBoundsExtentUnity;
        }

        private ulong ComputeWalkAvatarShadowKey(SceneFrameContext frameCtx, NumericsVector4 urpBiasVec)
            => ComputeWalkAvatarShadowKeyForMatrix(in frameCtx.LightViewProj, urpBiasVec);

        private void EnsureWalkAvatarCommonResources()
        {
            if (_walkAvatarCommonInitialized)
            {
                return;
            }

            _walkAvatarFrameCb = _device.CreateBuffer<WalkAvatarFrameCb>(
                [default],
                PreviewBufferKind.Constant,
                mutable: true);
            _walkAvatarObjectCb = _device.CreateBuffer<WalkAvatarObjectCb>(
                [default],
                PreviewBufferKind.Constant,
                mutable: true);
            _walkAvatarContactShadowCb = _device.CreateBuffer<WalkAvatarContactShadowCb>(
                [default],
                PreviewBufferKind.Constant,
                mutable: true);

            NumericsMatrix4x4 identity = NumericsMatrix4x4.Identity;
            UploadOrResizeMutableStructuredBuffer(
                ref _walkAvatarSkinSb,
                ref _walkAvatarSkinSbBytes,
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref identity, 1)),
                Unsafe.SizeOf<NumericsMatrix4x4>());
            UploadOrResizeMutableStructuredBuffer(
                ref _walkAvatarPrevSkinSb,
                ref _walkAvatarPrevSkinSbBytes,
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref identity, 1)),
                Unsafe.SizeOf<NumericsMatrix4x4>());
            WalkAvatarLocalLightGpu emptyLight = default;
            UploadOrResizeMutableStructuredBuffer(
                ref _walkAvatarLocalLightsSb,
                ref _walkAvatarLocalLightsSbBytes,
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref emptyLight, 1)),
                Unsafe.SizeOf<WalkAvatarLocalLightGpu>());
            _walkAvatarSkinIdentityUploaded = true;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarUploadedSkinCount = 0;

            // Static ground contact quad converted from RH to LH (X negated + winding flipped),
            // preserving original RH localXZ in zw for exact foot-sole alignment.
            NumericsVector4[] quadVerts =
            [
                new( 1f, -1f, -1f, -1f),
                new(-1f,  1f,  1f,  1f),
                new(-1f, -1f,  1f, -1f),
                new( 1f,  1f, -1f,  1f)
            ];
            uint[] quadIndices = [0, 1, 2, 0, 3, 1];
            _walkAvatarContactShadowVb = _device.CreateBuffer<NumericsVector4>(quadVerts, PreviewBufferKind.Vertex);
            _walkAvatarContactShadowIb = _device.CreateBuffer<uint>(quadIndices, PreviewBufferKind.Index);

            _walkAvatarLinearWrapSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 2,
                WrapMode: 0,
                Anisotropy: 8));
            _walkAvatarShadowCmpSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 1,
                Comparison: true,
                ComparisonFunc: ShaderPreviewDepth.GEqual));
            _walkAvatarWhiteTex = CreateWalkAvatarSolidTexture(255, 255, 255, 255);
            _walkAvatarNormalTex = CreateWalkAvatarSolidTexture(128, 128, 255, 255);
            _walkAvatarDummyShadowTex = CreateWalkAvatarDummyShadowTexture();
            _walkAvatarCommonInitialized = true;
        }

        private GpuTextureHandle CreateWalkAvatarSolidTexture(byte r, byte g, byte b, byte a)
        {
            byte[] data = [r, g, b, a];
            var sub = new PreviewTextureSubresource(Offset: 0, Length: 4, RowPitch: 4, SlicePitch: 4);
            return _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1),
                data,
                [sub]);
        }

        private GpuTextureHandle CreateWalkAvatarDummyShadowTexture()
        {
            var tex = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.TagTextureCategory(tex, GpuMemoryCategory.ShadowMaps);
            _device.ClearDepth(tex, 0f, clearStencil: false);
            return tex;
        }

        private void EnsureWalkAvatarGeometryUploaded(Scene3DWalkAvatarGpuPayload payload)
        {
            EnsureWalkAvatarCommonResources();
            if (_walkAvatarUploadedGeometryVersion == payload.GeometryVersion
                && _walkAvatarVertexBuffer.IsValid
                && _walkAvatarGpuBatches != null
                && _walkAvatarGpuMaterials != null)
            {
                if (payload.MorphStateHash != _walkAvatarUploadedMorphHash
                    && _walkAvatarVertexBufferCount == payload.Vertices.Length
                    && payload.Vertices.Length > 0)
                {
                    if (!_walkAvatarVertexBufferMutable)
                    {
                        ReleaseBuffer(_walkAvatarVertexBuffer);
                        _walkAvatarVertexBuffer = _device.CreateBuffer<WalkAvatarVertex>(payload.Vertices, PreviewBufferKind.Vertex, mutable: true);
                        _walkAvatarVertexBufferMutable = true;
                    }
                    else
                    {
                        _device.UpdateBuffer<WalkAvatarVertex>(_walkAvatarVertexBuffer, payload.Vertices);
                    }
                    _walkAvatarUploadedMorphHash = payload.MorphStateHash;
                }
                return;
            }

            ReleaseWalkAvatarGeometryResources();

            if (payload.Vertices.Length == 0 || payload.Batches.Length == 0 || payload.Materials.Length == 0)
            {
                return;
            }

            bool mutableVerts = payload.MorphStateHash != 0;
            _walkAvatarVertexBuffer = _device.CreateBuffer<WalkAvatarVertex>(payload.Vertices, PreviewBufferKind.Vertex, mutable: mutableVerts);
            _walkAvatarVertexBufferMutable = mutableVerts;
            _walkAvatarVertexBufferCount = payload.Vertices.Length;
            _walkAvatarUploadedMorphHash = payload.MorphStateHash;

            var uploadedCache = new Dictionary<(ShaderPreviewTexture Texture, bool Srgb), GpuTextureHandle>(WalkAvatarTextureKeyComparer.Instance);
            var gpuMaterials = new WalkAvatarGpuMaterial[payload.Materials.Length];
            for (int i = 0; i < payload.Materials.Length; i++)
            {
                var mat = payload.Materials[i];
                var (baseTex, ownsBase) = UploadWalkAvatarTextureIfPresent(mat.BaseColorMap, srgb: true, uploadedCache);
                var (mrTex, ownsMr) = UploadWalkAvatarTextureIfPresent(mat.MetallicRoughnessMap, srgb: false, uploadedCache);
                var (normalTex, ownsNormal) = UploadWalkAvatarTextureIfPresent(mat.NormalMap, srgb: false, uploadedCache);

                var matCbData = new WalkAvatarMaterialCb
                {
                    BaseColorFactor = mat.BaseColorFactor,
                    MaterialParams = new NumericsVector4(
                        Math.Clamp(mat.MetallicFactor, 0f, 1f),
                        Math.Clamp(mat.RoughnessFactor, 0.04f, 1f),
                        Math.Clamp(mat.AlphaCutoff, 0f, 1f),
                        (float)mat.Region),
                    MaterialFlags = new NumericsVector4(
                        baseTex.IsValid ? 1f : 0f,
                        mrTex.IsValid ? 1f : 0f,
                        normalTex.IsValid ? 1f : 0f,
                        mat.AlphaMode)
                };
                var matCb = _device.CreateBuffer<WalkAvatarMaterialCb>([matCbData], PreviewBufferKind.Constant, mutable: false);
                var shadowCb = _device.CreateBuffer<WalkAvatarShadowCb>([default], PreviewBufferKind.Constant, mutable: true);

                gpuMaterials[i] = new WalkAvatarGpuMaterial(
                    mat,
                    matCb,
                    shadowCb,
                    baseTex.IsValid ? baseTex : _walkAvatarWhiteTex,
                    mrTex.IsValid ? mrTex : _walkAvatarWhiteTex,
                    normalTex.IsValid ? normalTex : _walkAvatarNormalTex,
                    ownsBase,
                    ownsMr,
                    ownsNormal);
            }

            var gpuBatches = new WalkAvatarGpuBatch[payload.Batches.Length];
            for (int i = 0; i < payload.Batches.Length; i++)
            {
                var batch = payload.Batches[i];
                if ((uint)batch.MaterialIndex >= (uint)gpuMaterials.Length)
                {
                    throw new InvalidDataException($"Walk avatar batch {i} references missing material {batch.MaterialIndex}.");
                }
                if (batch.Indices.Length < 3)
                {
                    continue;
                }
                var ib = _device.CreateBuffer<uint>(batch.Indices, PreviewBufferKind.Index);
                var centroid = batch.LocalCentroid;
                if (centroid == default && gpuMaterials[batch.MaterialIndex].Data.AlphaMode == 2)
                {
                    centroid = ComputeBatchCentroid(payload.Vertices, batch.Indices);
                }
                gpuBatches[i] = new WalkAvatarGpuBatch(batch.MaterialIndex, ib, batch.Indices.Length, centroid);
            }

            _walkAvatarGpuMaterials = gpuMaterials;
            _walkAvatarGpuBatches = gpuBatches;
            _walkAvatarUploadedGeometryVersion = payload.GeometryVersion;
            _walkAvatarHasUploadedSkin = false;
        }

        private static NumericsVector3 ComputeBatchCentroid(WalkAvatarVertex[] vertices, uint[] indices)
        {
            if (vertices.Length == 0 || indices.Length == 0)
            {
                return NumericsVector3.Zero;
            }
            var min = new NumericsVector3(float.PositiveInfinity);
            var max = new NumericsVector3(float.NegativeInfinity);
            bool any = false;
            for (int i = 0; i < indices.Length; i++)
            {
                uint vi = indices[i];
                if (vi < (uint)vertices.Length)
                {
                    var vp = vertices[vi].Position;
                    var p = new NumericsVector3(vp.X, vp.Y, vp.Z);
                    min = NumericsVector3.Min(min, p);
                    max = NumericsVector3.Max(max, p);
                    any = true;
                }
            }
            return any ? (min + max) * 0.5f : NumericsVector3.Zero;
        }

        private (GpuTextureHandle Handle, bool Owns) UploadWalkAvatarTextureIfPresent(
            ShaderPreviewTexture? texture,
            bool srgb,
            Dictionary<(ShaderPreviewTexture Texture, bool Srgb), GpuTextureHandle> cache)
        {
            if (texture == null || texture.Width <= 0 || texture.Height <= 0 || texture.Pixels.Length == 0)
            {
                return (default, false);
            }

            var key = (texture, srgb);
            if (cache.TryGetValue(key, out var existing))
            {
                return (existing, false);
            }

            int rowPitch = checked(texture.Width * 4);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: texture.Pixels.Length, RowPitch: rowPitch, SlicePitch: rowPitch * texture.Height);
            var texHandle = _device.CreateTexture(new PreviewTextureDesc(
                Width: texture.Width,
                Height: texture.Height,
                Format: texture.Format,
                Usage: PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1,
                Srgb: srgb,
                GenerateMips: texture.Width > 1 || texture.Height > 1),
                texture.Pixels,
                [sub]);
            cache.Add(key, texHandle);
            _walkAvatarOwnedTextures.Add(texHandle);
            return (texHandle, true);
        }

        private void SyncWalkAvatarSkinBufferBeforePass(
            Scene3DWalkAvatarGpuPayload payload,
            out bool hasSkinning,
            out int jointCount)
        {
            var skin = payload.SkinMatrices;
            hasSkinning = skin is { Length: > 0 };
            jointCount = hasSkinning ? skin!.Length : 0;

            if (!hasSkinning)
            {
                if (!_walkAvatarSkinIdentityUploaded)
                {
                    NumericsMatrix4x4 identity = NumericsMatrix4x4.Identity;
                    UploadOrResizeMutableStructuredBuffer(
                        ref _walkAvatarSkinSb,
                        ref _walkAvatarSkinSbBytes,
                        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref identity, 1)),
                        Unsafe.SizeOf<NumericsMatrix4x4>());
                    _walkAvatarSkinIdentityUploaded = true;
                    _walkAvatarHasUploadedSkin = false;
                    _walkAvatarUploadedSkinCount = 0;
                }
                return;
            }

            if (!_walkAvatarHasUploadedSkin
                || _walkAvatarUploadedSkinVersion != payload.GeometryVersion
                || _walkAvatarUploadedSkinPoseHash != payload.SkinPoseHash
                || _walkAvatarUploadedSkinCount != jointCount)
            {
                UploadOrResizeMutableStructuredBuffer(
                    ref _walkAvatarSkinSb,
                    ref _walkAvatarSkinSbBytes,
                    MemoryMarshal.AsBytes(skin.AsSpan()),
                    Unsafe.SizeOf<NumericsMatrix4x4>());
                _walkAvatarSkinIdentityUploaded = false;
                _walkAvatarHasUploadedSkin = true;
                _walkAvatarUploadedSkinVersion = payload.GeometryVersion;
                _walkAvatarUploadedSkinPoseHash = payload.SkinPoseHash;
                _walkAvatarUploadedSkinCount = jointCount;
            }

            if (_walkAvatarCurrSkinSnapshotScratch.Length < jointCount)
            {
                Array.Resize(ref _walkAvatarCurrSkinSnapshotScratch, jointCount);
            }
            Array.Copy(skin!, 0, _walkAvatarCurrSkinSnapshotScratch, 0, jointCount);
            _walkAvatarCurrSkinSnapshotCount = jointCount;
            _walkAvatarCurrSkinHasHistoryCopy = true;
        }

        private void RecordWalkAvatarPrevFrameState()
        {
            var payload = _activeWalkAvatar;
            if (payload == null)
            {
                _walkAvatarHasPrevFrame = false;
                _walkAvatarPrevGeometryVersion = -1;
                return;
            }

            _walkAvatarPrevWorldUnity = payload.WorldUnity;
            _walkAvatarPrevGeometryVersion = payload.GeometryVersion;
            if (payload.SkinMatrices is { Length: > 0 } skin)
            {
                int count = skin.Length;
                if (_walkAvatarPrevSkinScratch.Length < count)
                {
                    Array.Resize(ref _walkAvatarPrevSkinScratch, count);
                }
                if (_walkAvatarCurrSkinHasHistoryCopy && _walkAvatarCurrSkinSnapshotCount == count)
                {
                    Array.Copy(_walkAvatarCurrSkinSnapshotScratch, 0, _walkAvatarPrevSkinScratch, 0, count);
                }
                else
                {
                    Array.Copy(skin, 0, _walkAvatarPrevSkinScratch, 0, count);
                }
                _walkAvatarPrevSkinCount = count;
                _walkAvatarPrevHasSkin = true;
                UploadOrResizeMutableStructuredBuffer(
                    ref _walkAvatarPrevSkinSb,
                    ref _walkAvatarPrevSkinSbBytes,
                    MemoryMarshal.AsBytes(_walkAvatarPrevSkinScratch.AsSpan(0, count)),
                    Unsafe.SizeOf<NumericsMatrix4x4>());
            }
            else
            {
                _walkAvatarPrevSkinCount = 0;
                _walkAvatarPrevHasSkin = false;
            }
            _walkAvatarHasPrevFrame = true;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarMainPipeline(
            bool doubleSided,
            bool alphaBlend,
            bool frontCcw,
            PreviewTextureFormat colorFormat)
        {
            var key = (doubleSided, alphaBlend, frontCcw, colorFormat);
            if (_walkAvatarMainPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = alphaBlend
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

            var pipe = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarMainVs),
                Fragment: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarMainPs),
                ColorTargetCount: 1,
                ColorTargetFormats: [colorFormat],
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCcw));
            _walkAvatarMainPipelines.Add(key, pipe);
            return pipe;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarOutlinePipeline(bool frontCcw, PreviewTextureFormat colorFormat)
        {
            var key = (frontCcw, colorFormat);
            if (_walkAvatarOutlinePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Front,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = true,
                ZClip = true,
                Blend = false
            };

            var pipe = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarOutlineVs),
                Fragment: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarOutlinePs),
                ColorTargetCount: 1,
                ColorTargetFormats: [colorFormat],
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCcw));
            _walkAvatarOutlinePipelines.Add(key, pipe);
            return pipe;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarMotionPipeline(
            bool doubleSided,
            bool frontCcw,
            PreviewTextureFormat colorFormat)
        {
            var key = (doubleSided, frontCcw, colorFormat);
            if (_walkAvatarMotionPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = new ShaderPreviewState
            {
                Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = false,
                ZClip = true,
                Blend = false
            };

            var pipe = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarMotionVs),
                Fragment: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarMotionPs),
                ColorTargetCount: 1,
                ColorTargetFormats: [colorFormat],
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCcw));
            _walkAvatarMotionPipelines.Add(key, pipe);
            return pipe;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarContactShadowPipeline(PreviewTextureFormat colorFormat)
        {
            if (_walkAvatarContactShadowPipelines.TryGetValue(colorFormat, out var cached))
            {
                return cached;
            }

            var canonicalForwardZState = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = false,
                ZClip = true,
                OffsetUnits = -2,
                OffsetFactor = -2f,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                Operation = ShaderPreviewBlendOp.Add,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
            var reversedZState = AdaptStateForReversedZ(canonicalForwardZState);

            var pipe = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarContactShadowVs),
                Fragment: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarContactShadowPs),
                ColorTargetCount: 1,
                ColorTargetFormats: [colorFormat],
                State: reversedZState,
                VertexAttributes: WalkAvatarBuiltinShaders.ContactShadowVertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.ContactShadowVertexStride,
                DepthOnly: false,
                FrontCounterClockwise: false));
            _walkAvatarContactShadowPipelines.Add(colorFormat, pipe);
            return pipe;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarShadowPipeline(bool alphaClip, bool doubleSided, bool frontCcw)
        {
            var key = (alphaClip, doubleSided, frontCcw);
            if (_walkAvatarShadowPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = new ShaderPreviewState
            {
                Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = true,
                ZClip = true,
                Blend = false
            };

            var pipe = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarShadowVs),
                Fragment: WalkAvatarBuiltinShaders.CreateStage(
                    alphaClip
                        ? WalkAvatarBuiltinShaders.WalkAvatarShadowAlphaClipPs
                        : WalkAvatarBuiltinShaders.WalkAvatarShadowOpaquePs),
                ColorTargetCount: 0,
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                DepthOnly: true,
                FrontCounterClockwise: frontCcw));
            _walkAvatarShadowPipelines.Add(key, pipe);
            return pipe;
        }

        private unsafe void DrawWalkAvatarShadowPass(SceneFrameContext frameCtx, NumericsVector4 urpBiasVec)
            => DrawWalkAvatarShadowToTarget(
                _shadowMap,
                0,
                0,
                ShadowMapSize,
                ShadowMapSize,
                in frameCtx.LightViewProj,
                frameCtx.MainLightDirLH,
                urpBiasVec,
                countAsDirShadowDraw: true);

        private void PrepareWalkAvatarDrawBuffers(
            Scene3DWalkAvatarGpuPayload payload,
            SceneFrameContext frameCtx,
            PreviewTextureFormat colorFormat,
            out bool hasSkinning,
            out int jointCount,
            out float outlineWidth,
            out bool isMirrored,
            out bool usePrevPose,
            out GpuTextureHandle shadowMapTex,
            out GpuSamplerHandle shadowCmpSampler,
            out bool useRing,
            out CbRingSlice frameSlice,
            out CbRingSlice objSlice,
            out CbRingSlice csSlice,
            out bool drawContactShadow,
            bool forMotionVectors = false)
        {
            SyncWalkAvatarSkinBufferBeforePass(payload, out hasSkinning, out jointCount);
            ResolveEffectiveWalkAvatarLighting(
                payload,
                frameCtx,
                out var lightDir,
                out var lightColor,
                out var ambSky,
                out var ambEquator,
                out var ambGround,
                out var sh,
                out bool hasSh);

            bool isHdrp = frameCtx.IsHdrpScene;
            float exposure = isHdrp ? frameCtx.HdrpExposureMultiplier : 1f;
            if (isHdrp && exposure != 1f)
            {
                lightColor *= exposure;
                ambSky *= exposure;
                ambEquator *= exposure;
                ambGround *= exposure;
                if (hasSh)
                {
                    sh = ScaleShVectors(sh, exposure);
                }
            }

            int localLightCount = SyncWalkAvatarLocalLightsBuffer(payload, frameCtx.Eye, isHdrp ? exposure : 1f);

            usePrevPose = _walkAvatarHasPrevFrame
                && _walkAvatarPrevGeometryVersion == payload.GeometryVersion
                && !_motionTracker.ActiveCamera.WasCutThisFrame
                && !_motionTracker.DidSwitchCameraThisFrame;
            var currViewProj = forMotionVectors ? frameCtx.UnjitteredViewProj : frameCtx.ViewProj;
            var rwsViewProj = TranslateViewProjToRws(in currViewProj, frameCtx.Eye);
            var prevViewProj = usePrevPose ? frameCtx.PrevUnjitteredViewProj : frameCtx.UnjitteredViewProj;
            var rwsPrevViewProj = TranslateViewProjToRws(in prevViewProj, frameCtx.Eye);
            var camForward = new NumericsVector3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33);
            float camFwdLenSq = camForward.LengthSquared();
            camForward = camFwdLenSq > 1e-8f ? camForward / MathF.Sqrt(camFwdLenSq) : NumericsVector3.UnitZ;
            bool outputLinearHdr = colorFormat == PreviewTextureFormat.Rgba16Float || _frameTargets.Linear;
            bool useRadialFog = ResolveUseRadialFog(frameCtx, frameCtx.UseBuiltInStandard);

            var frameCb = new WalkAvatarFrameCb
            {
                ViewProj = rwsViewProj,
                PrevViewProj = rwsPrevViewProj,
                CameraPos = new NumericsVector4(frameCtx.Eye, exposure),
                LightDir = new NumericsVector4(lightDir, (float)payload.ShadingMode),
                LightColor = new NumericsVector4(lightColor, isHdrp ? 1f : 0f),
                AmbientSky = new NumericsVector4(ambSky, localLightCount),
                AmbientGround = new NumericsVector4(ambGround, frameCtx.ActiveFogMode),
                FogParams = frameCtx.FogParamsLinear,
                FogColor = new NumericsVector4(
                    frameCtx.FogColorLinear.X,
                    frameCtx.FogColorLinear.Y,
                    frameCtx.FogColorLinear.Z,
                    useRadialFog ? 1f : 0f),
                CameraForward = new NumericsVector4(camForward, outputLinearHdr ? 1f : 0f),
                SHAr = sh.ShAr,
                SHAg = sh.ShAg,
                SHAb = sh.ShAb,
                SHBr = sh.ShBr,
                SHBg = sh.ShBg,
                SHBb = sh.ShBb,
                SHC = new NumericsVector4(sh.ShC.X, sh.ShC.Y, sh.ShC.Z, hasSh ? 1f : 0f)
            };

            PopulateWalkAvatarShadowState(frameCtx, ref frameCb, ambEquator, out shadowMapTex, out shadowCmpSampler);

            var objWorldUnity = payload.WorldUnity;
            var objWorldRws = TranslateMatrixToRws(in objWorldUnity, frameCtx.Eye);
            if (!NumericsMatrix4x4.Invert(objWorldRws, out var invWorldRws))
            {
                invWorldRws = NumericsMatrix4x4.Identity;
            }
            var prevWorld = usePrevPose ? _walkAvatarPrevWorldUnity : objWorldUnity;
            var prevWorldRws = TranslateMatrixToRws(in prevWorld, frameCtx.Eye);
            bool prevHasSkin = usePrevPose ? _walkAvatarPrevHasSkin : hasSkinning;
            int prevJointCount = usePrevPose ? _walkAvatarPrevSkinCount : jointCount;

            isMirrored = IsMirroredTransform(objWorldUnity);
            outlineWidth = payload.ShadingMode == WalkCharacterShadingMode.Toon
                ? MathF.Max(0f, float.IsFinite(payload.OutlineWidthMeters) ? payload.OutlineWidthMeters : 0f)
                : 0f;
            var objCb = new WalkAvatarObjectCb
            {
                ObjectToWorld = objWorldRws,
                WorldToObject = invWorldRws,
                PrevObjectToWorld = prevWorldRws,
                ObjectFlags = new NumericsVector4(hasSkinning ? 1f : 0f, outlineWidth, isMirrored ? -1f : 1f, jointCount),
                PrevObjectFlags = new NumericsVector4(prevHasSkin ? 1f : 0f, prevJointCount, 0f, 0f)
            };

            drawContactShadow = payload.ContactShadow is { Opacity: > 0.001f }
                && _walkAvatarContactShadowVb.IsValid
                && _walkAvatarContactShadowIb.IsValid;
            WalkAvatarContactShadowCb csCb = default;
            if (drawContactShadow)
            {
                var shadow = payload.ContactShadow!;
                var shadowWorldUnity = shadow.WorldUnity;
                var shadowWorldRws = TranslateMatrixToRws(in shadowWorldUnity, frameCtx.Eye);
                csCb = new WalkAvatarContactShadowCb
                {
                    ModelViewProj = shadowWorldRws * rwsViewProj,
                    ShadowParams = new NumericsVector4(shadow.Opacity, 0f, 0f, 0f),
                    FeetPos = new NumericsVector4(
                        shadow.LeftFootLocalXZ.X,
                        shadow.LeftFootLocalXZ.Y,
                        shadow.RightFootLocalXZ.X,
                        shadow.RightFootLocalXZ.Y),
                    FootStrengths = new NumericsVector4(shadow.LeftFootStrength, shadow.RightFootStrength, 0f, 0f)
                };
            }

            useRing = EnsureCbRingBuffer();
            frameSlice = default;
            objSlice = default;
            csSlice = default;
            if (useRing)
            {
                int totalBytes = AlignCbRingSize(Unsafe.SizeOf<WalkAvatarFrameCb>())
                    + AlignCbRingSize(Unsafe.SizeOf<WalkAvatarObjectCb>())
                    + (drawContactShadow ? AlignCbRingSize(Unsafe.SizeOf<WalkAvatarContactShadowCb>()) : 0);
                nint mapped = BeginCbRingChunkMap(totalBytes, out int startOffset);
                int writeOffset = startOffset;
                try
                {
                    frameSlice = PackStructToRing(mapped, ref writeOffset, in frameCb);
                    objSlice = PackStructToRing(mapped, ref writeOffset, in objCb);
                    if (drawContactShadow)
                    {
                        csSlice = PackStructToRing(mapped, ref writeOffset, in csCb);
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
                _device.UpdateBuffer(_walkAvatarFrameCb, MemoryMarshal.CreateReadOnlySpan(ref frameCb, 1));
                _device.UpdateBuffer(_walkAvatarObjectCb, MemoryMarshal.CreateReadOnlySpan(ref objCb, 1));
                if (drawContactShadow)
                {
                    _device.UpdateBuffer(_walkAvatarContactShadowCb, MemoryMarshal.CreateReadOnlySpan(ref csCb, 1));
                }
            }
        }

        private void BindWalkAvatarCommonBindings(
            bool useRing,
            in CbRingSlice frameSlice,
            in CbRingSlice objSlice,
            bool includePrevSkin,
            GpuTextureHandle shadowMapTex,
            GpuSamplerHandle shadowCmpSampler,
            bool bindMainPsResources,
            bool prevSkinUseCurrent = false)
        {
            if (useRing)
            {
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, _cbRingBuffer, objSlice.ByteOffset, objSlice.ByteSize);
            }
            else
            {
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, _walkAvatarObjectCb);
            }
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinBufferSlot, _walkAvatarSkinSb);
            if (includePrevSkin)
            {
                _device.SetStructuredBuffer(
                    ShaderPreviewProgramKind.Vertex,
                    WalkAvatarBuiltinShaders.PrevSkinBufferSlot,
                    prevSkinUseCurrent ? _walkAvatarSkinSb : _walkAvatarPrevSkinSb);
            }
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.LinearWrapSamplerSlot, _walkAvatarLinearWrapSampler);
            if (bindMainPsResources)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.ShadowMapSlot, shadowMapTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.ShadowCmpSamplerSlot, shadowCmpSampler);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.LocalLightsBufferSlot, _walkAvatarLocalLightsSb);
            }
        }

        private void RenderWalkAvatarOpaquePass(
            GpuTextureHandle colorTarget,
            PreviewTextureFormat colorFormat,
            int width,
            int height,
            SceneFrameContext frameCtx)
        {
            var payload = _activeWalkAvatar;
            if (payload == null || !colorTarget.IsValid || !_depthTexture.IsValid || width <= 0 || height <= 0)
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

            PrepareWalkAvatarDrawBuffers(
                payload,
                frameCtx,
                colorFormat,
                out _,
                out _,
                out float outlineWidth,
                out bool isMirrored,
                out _,
                out var shadowMapTex,
                out var shadowCmpSampler,
                out bool useRing,
                out var frameSlice,
                out var objSlice,
                out var csSlice,
                out bool drawContactShadow);

            bool frontCcw = !isMirrored;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);

            if (drawContactShadow)
            {
                var csPipe = GetWalkAvatarContactShadowPipeline(colorFormat);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: csPipe,
                    ViewportX: vpX,
                    ViewportY: vpY,
                    ViewportWidth: vpW,
                    ViewportHeight: vpH));
                _device.SetGeometry(_walkAvatarContactShadowVb, _walkAvatarContactShadowIb, WalkAvatarBuiltinShaders.ContactShadowVertexStride, PreviewPrimitiveTopology.TriangleList);
                if (useRing)
                {
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarContactShadowCb.Slot, _cbRingBuffer, csSlice.ByteOffset, csSlice.ByteSize);
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarContactShadowCb.Slot, _cbRingBuffer, csSlice.ByteOffset, csSlice.ByteSize);
                }
                else
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarContactShadowCb.Slot, _walkAvatarContactShadowCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarContactShadowCb.Slot, _walkAvatarContactShadowCb);
                }
                _device.DrawIndexed(6, 0);
                LastFrameDrawCallCount++;
            }

            if (outlineWidth > 1e-5f)
            {
                var outlinePipe = GetWalkAvatarOutlinePipeline(frontCcw, colorFormat);
                bool outlinePassBound = false;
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

                    if (!outlinePassBound)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: colorTarget,
                            DepthTarget: _depthTexture,
                            Pipeline: outlinePipe,
                            ViewportX: vpX,
                            ViewportY: vpY,
                            ViewportWidth: vpW,
                            ViewportHeight: vpH));
                        BindWalkAvatarCommonBindings(useRing, in frameSlice, in objSlice, includePrevSkin: false, shadowMapTex, shadowCmpSampler, bindMainPsResources: false);
                        outlinePassBound = true;
                    }

                    _device.SetGeometry(_walkAvatarVertexBuffer, batch.IndexBuffer, WalkAvatarBuiltinShaders.VertexStride, PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.BaseColorMapSlot, mat.BaseColorMap);
                    _device.DrawIndexed(batch.IndexCount, 0);
                    LastFrameDrawCallCount++;
                }
            }

            GpuGraphicsPipelineHandle lastPipe = default;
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

                var pipe = GetWalkAvatarMainPipeline(mat.Data.DoubleSided, alphaBlend: false, frontCcw, colorFormat);
                if (pipe != lastPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: colorTarget,
                        DepthTarget: _depthTexture,
                        Pipeline: pipe,
                        ViewportX: vpX,
                        ViewportY: vpY,
                        ViewportWidth: vpW,
                        ViewportHeight: vpH));
                    BindWalkAvatarCommonBindings(useRing, in frameSlice, in objSlice, includePrevSkin: false, shadowMapTex, shadowCmpSampler, bindMainPsResources: true);
                    lastPipe = pipe;
                }

                _device.SetGeometry(_walkAvatarVertexBuffer, batch.IndexBuffer, WalkAvatarBuiltinShaders.VertexStride, PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.BaseColorMapSlot, mat.BaseColorMap);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.MetallicRoughnessMapSlot, mat.MetallicRoughnessMap);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.NormalMapSlot, mat.NormalMap);
                _device.DrawIndexed(batch.IndexCount, 0);
                LastFrameDrawCallCount++;
            }

            _device.ClearBindings();
        }

        private void RenderWalkAvatarTransparentPass(
            GpuTextureHandle colorTarget,
            PreviewTextureFormat colorFormat,
            int width,
            int height,
            SceneFrameContext frameCtx)
        {
            var payload = _activeWalkAvatar;
            if (payload == null || !colorTarget.IsValid || !_depthTexture.IsValid || width <= 0 || height <= 0)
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

            _walkAvatarTransparentOrderScratch.Clear();
            for (int i = 0; i < batches.Length; i++)
            {
                var batch = batches[i];
                if (batch.IndexCount < 3 || !batch.IndexBuffer.IsValid)
                {
                    continue;
                }
                if (materials[batch.MaterialIndex].Data.AlphaMode == 2)
                {
                    var worldCentroid = NumericsVector3.Transform(batch.LocalCentroid, payload.WorldUnity);
                    float distSq = NumericsVector3.DistanceSquared(worldCentroid, frameCtx.Eye);
                    _walkAvatarTransparentOrderScratch.Add(new WalkAvatarTransparentBatchSortEntry(i, distSq));
                }
            }
            if (_walkAvatarTransparentOrderScratch.Count == 0)
            {
                return;
            }
            if (_walkAvatarTransparentOrderScratch.Count > 1)
            {
                _walkAvatarTransparentOrderScratch.Sort(WalkAvatarTransparentSortComparison);
            }

            PrepareWalkAvatarDrawBuffers(
                payload,
                frameCtx,
                colorFormat,
                out _,
                out _,
                out _,
                out bool isMirrored,
                out _,
                out var shadowMapTex,
                out var shadowCmpSampler,
                out bool useRing,
                out var frameSlice,
                out var objSlice,
                out _,
                out _);

            bool frontCcw = !isMirrored;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
            GpuGraphicsPipelineHandle lastPipe = default;
            for (int s = 0; s < _walkAvatarTransparentOrderScratch.Count; s++)
            {
                var batch = batches[_walkAvatarTransparentOrderScratch[s].BatchIndex];
                var mat = materials[batch.MaterialIndex];
                var pipe = GetWalkAvatarMainPipeline(mat.Data.DoubleSided, alphaBlend: true, frontCcw, colorFormat);
                if (pipe != lastPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: colorTarget,
                        DepthTarget: _depthTexture,
                        Pipeline: pipe,
                        ViewportX: vpX,
                        ViewportY: vpY,
                        ViewportWidth: vpW,
                        ViewportHeight: vpH));
                    BindWalkAvatarCommonBindings(useRing, in frameSlice, in objSlice, includePrevSkin: false, shadowMapTex, shadowCmpSampler, bindMainPsResources: true);
                    lastPipe = pipe;
                }

                _device.SetGeometry(_walkAvatarVertexBuffer, batch.IndexBuffer, WalkAvatarBuiltinShaders.VertexStride, PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.BaseColorMapSlot, mat.BaseColorMap);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.MetallicRoughnessMapSlot, mat.MetallicRoughnessMap);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.NormalMapSlot, mat.NormalMap);
                _device.DrawIndexed(batch.IndexCount, 0);
                LastFrameDrawCallCount++;
            }

            _device.ClearBindings();
        }

        private void DrawWalkAvatarMotionVectorsPass(
            GpuTextureHandle motionTarget,
            SceneFrameContext frameCtx)
        {
            var payload = _activeWalkAvatar;
            if (payload == null || !motionTarget.IsValid || !_depthTexture.IsValid)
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

            const PreviewTextureFormat motionFormat = PreviewTextureFormat.Rgba16Float;
            PrepareWalkAvatarDrawBuffers(
                payload,
                frameCtx,
                motionFormat,
                out _,
                out _,
                out _,
                out bool isMirrored,
                out bool usePrevPose,
                out var shadowMapTex,
                out var shadowCmpSampler,
                out bool useRing,
                out var frameSlice,
                out var objSlice,
                out _,
                out _,
                forMotionVectors: true);

            bool frontCcw = !isMirrored;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            GpuGraphicsPipelineHandle lastPipe = default;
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

                var pipe = GetWalkAvatarMotionPipeline(mat.Data.DoubleSided, frontCcw, motionFormat);
                if (pipe != lastPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: motionTarget,
                        DepthTarget: _depthTexture,
                        Pipeline: pipe,
                        ViewportX: vpX,
                        ViewportY: vpY,
                        ViewportWidth: vpW,
                        ViewportHeight: vpH));
                    BindWalkAvatarCommonBindings(
                        useRing,
                        in frameSlice,
                        in objSlice,
                        includePrevSkin: true,
                        shadowMapTex,
                        shadowCmpSampler,
                        bindMainPsResources: false,
                        prevSkinUseCurrent: !usePrevPose);
                    lastPipe = pipe;
                }

                _device.SetGeometry(_walkAvatarVertexBuffer, batch.IndexBuffer, WalkAvatarBuiltinShaders.VertexStride, PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarMaterialCb.Slot, mat.MaterialCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.BaseColorMapSlot, mat.BaseColorMap);
                _device.DrawIndexed(batch.IndexCount, 0);
                LastFrameDrawCallCount++;
            }
        }

        private int SyncWalkAvatarLocalLightsBuffer(Scene3DWalkAvatarGpuPayload payload, NumericsVector3 eye, float exposure)
        {
            int count = payload.LocalLights != null
                ? Math.Min(payload.LocalLightCount, payload.LocalLights.Length)
                : 0;
            if (count <= 0)
            {
                WalkAvatarLocalLightGpu empty = default;
                if (!_walkAvatarLocalLightsSb.IsValid)
                {
                    UploadOrResizeMutableStructuredBuffer(
                        ref _walkAvatarLocalLightsSb,
                        ref _walkAvatarLocalLightsSbBytes,
                        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref empty, 1)),
                        Unsafe.SizeOf<WalkAvatarLocalLightGpu>());
                }
                return 0;
            }

            if (_walkAvatarLocalLightsScratch.Length < count)
            {
                Array.Resize(ref _walkAvatarLocalLightsScratch, count);
            }

            var src = payload.LocalLights!;
            for (int i = 0; i < count; i++)
            {
                var l = src[i];
                var posRws = l.PositionLH - eye;
                float isSpot = l.Kind == LightType.Spot ? 2f : 1f;
                _walkAvatarLocalLightsScratch[i] = new WalkAvatarLocalLightGpu
                {
                    PosRange = new NumericsVector4(posRws, l.Range),
                    ColorType = new NumericsVector4(l.Color * exposure, isSpot),
                    SpotDirCosOuter = new NumericsVector4(l.DirectionToLightLH, l.CosOuter),
                    SpotParams = new NumericsVector4(l.InvCosRange, 0f, 0f, 0f)
                };
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _walkAvatarLocalLightsSb,
                ref _walkAvatarLocalLightsSbBytes,
                MemoryMarshal.AsBytes(_walkAvatarLocalLightsScratch.AsSpan(0, count)),
                Unsafe.SizeOf<WalkAvatarLocalLightGpu>());
            return count;
        }

        private void PopulateWalkAvatarShadowState(
            SceneFrameContext frameCtx,
            ref WalkAvatarFrameCb frameCb,
            NumericsVector3 ambEquator,
            out GpuTextureHandle shadowMapTex,
            out GpuSamplerHandle shadowCmpSampler)
        {
            frameCb.AmbientEquator = new NumericsVector4(ambEquator, 0f);
            shadowMapTex = _hdrpShadowDummyDepth.IsValid ? _hdrpShadowDummyDepth : _walkAvatarDummyShadowTex;
            shadowCmpSampler = _fallbackShadowCmpSampler.IsValid ? _fallbackShadowCmpSampler : _walkAvatarShadowCmpSampler;

            if (!frameCtx.Options.EnableShadows)
            {
                return;
            }

            if (frameCtx.IsHdrpScene && frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid && frameCtx.HdrpCascadeShadowCount > 0)
            {
                int cascadeCount = (int)Math.Min(4u, frameCtx.HdrpCascadeShadowCount);
                float atlasW = frameCtx.HdrpCascadeShadowAtlasSize.X > 0f ? frameCtx.HdrpCascadeShadowAtlasSize.X : 1f;
                float atlasH = frameCtx.HdrpCascadeShadowAtlasSize.Y > 0f ? frameCtx.HdrpCascadeShadowAtlasSize.Y : 1f;
                float invW = frameCtx.HdrpCascadeShadowAtlasSize.Z > 0f ? frameCtx.HdrpCascadeShadowAtlasSize.Z : 1f / atlasW;
                float invH = frameCtx.HdrpCascadeShadowAtlasSize.W > 0f ? frameCtx.HdrpCascadeShadowAtlasSize.W : 1f / atlasH;

                ReadOnlySpan<byte> dirBytes = _hdrpDirectionalShadowDataScratch;
                NumericsVector4 sp0 = MemoryMarshal.Read<NumericsVector4>(dirBytes[0..16]);
                NumericsVector4 sp1 = MemoryMarshal.Read<NumericsVector4>(dirBytes[16..32]);
                NumericsVector4 sp2 = MemoryMarshal.Read<NumericsVector4>(dirBytes[32..48]);
                NumericsVector4 sp3 = MemoryMarshal.Read<NumericsVector4>(dirBytes[48..64]);
                NumericsVector4 borders = MemoryMarshal.Read<NumericsVector4>(dirBytes[80..96]);
                float fadeScale = dirBytes.Length >= 100 ? MemoryMarshal.Read<float>(dirBytes[96..100]) : 0f;
                float fadeBias = dirBytes.Length >= 104 ? MemoryMarshal.Read<float>(dirBytes[100..104]) : 0f;

                frameCb.CascadeSplitSphere0 = sp0;
                frameCb.CascadeSplitSphere1 = sp1;
                frameCb.CascadeSplitSphere2 = sp2;
                frameCb.CascadeSplitSphere3 = sp3;
                frameCb.CascadeSplitSqRadii = new NumericsVector4(sp0.W, sp1.W, sp2.W, sp3.W);
                frameCb.CascadeBorders = borders;
                frameCb.CascadeParams = new NumericsVector4(cascadeCount, fadeScale, fadeBias, 0f);
                frameCb.ShadowMapSize = new NumericsVector4(invW, invH, atlasW, atlasH);
                frameCb.ShadowTint = new NumericsVector4(frameCtx.HdrpDirectionalShadowTintLinear, frameCtx.HdrpDirectionalShadowPenumbraTint);
                frameCb.AmbientEquator = new NumericsVector4(ambEquator, 3f);

                float avgNormalBias = 0f;
                float c0AbsProjZ = 0f;
                for (int c = 0; c < cascadeCount; c++)
                {
                    int off = c * HdrpRenderPipelineProvider.HdShadowDataStride;
                    if (off + 104 > _hdrpShadowDatasScratch.Length)
                    {
                        break;
                    }
                    ReadOnlySpan<byte> s = _hdrpShadowDatasScratch.AsSpan(off);
                    var r0 = MemoryMarshal.Read<NumericsVector3>(s[0..12]);
                    var r1 = MemoryMarshal.Read<NumericsVector3>(s[12..24]);
                    var r2 = MemoryMarshal.Read<NumericsVector3>(s[24..36]);
                    var pos = MemoryMarshal.Read<NumericsVector3>(s[36..48]);
                    var proj = MemoryMarshal.Read<NumericsVector4>(s[48..64]);
                    var atlasOffset = MemoryMarshal.Read<NumericsVector2>(s[64..72]);
                    float worldTexelSize = MemoryMarshal.Read<float>(s[72..76]);
                    float normalBias = MemoryMarshal.Read<float>(s[76..80]);
                    var tileSize = MemoryMarshal.Read<NumericsVector2>(s[96..104]);

                    if (c == 0)
                    {
                        avgNormalBias = normalBias * worldTexelSize;
                        c0AbsProjZ = MathF.Abs(proj.Z);
                    }

                    float scaleX = tileSize.X * invW;
                    float scaleY = tileSize.Y * invH;
                    var tileRect = new NumericsVector4(atlasOffset.X, atlasOffset.Y, atlasOffset.X + scaleX, atlasOffset.Y + scaleY);

                    var viewRws = new NumericsMatrix4x4(
                        r0.X, r1.X, r2.X, 0f,
                        r0.Y, r1.Y, r2.Y, 0f,
                        r0.Z, r1.Z, r2.Z, 0f,
                        pos.X, pos.Y, pos.Z, 1f);
                    var ortho = new NumericsMatrix4x4(
                        proj.X, 0f, 0f, 0f,
                        0f, -proj.Y, 0f, 0f,
                        0f, 0f, proj.Z, 0f,
                        0f, 0f, proj.W, 1f);
                    var ndcToTex = new NumericsMatrix4x4(
                        0.5f * scaleX, 0f, 0f, 0f,
                        0f, -0.5f * scaleY, 0f, 0f,
                        0f, 0f, 1f, 0f,
                        atlasOffset.X + 0.5f * scaleX, atlasOffset.Y + 0.5f * scaleY, 0f, 1f);
                    var rwsToShadow = viewRws * ortho * ndcToTex;

                    switch (c)
                    {
                        case 0: frameCb.ShadowTileRect0 = tileRect; frameCb.WorldToShadow0 = rwsToShadow; break;
                        case 1: frameCb.ShadowTileRect1 = tileRect; frameCb.WorldToShadow1 = rwsToShadow; break;
                        case 2: frameCb.ShadowTileRect2 = tileRect; frameCb.WorldToShadow2 = rwsToShadow; break;
                        case 3: frameCb.ShadowTileRect3 = tileRect; frameCb.WorldToShadow3 = rwsToShadow; break;
                    }
                }

                frameCb.ShadowParams = new NumericsVector4(
                    Math.Clamp(frameCtx.HdrpDirectionalShadowDimmer, 0f, 1f),
                    frameCtx.MainLightSoftShadows ? 1f : 0f,
                    MathF.Max(0f, avgNormalBias),
                    MathF.Max(0f, frameCtx.MainLightShadowBias) * c0AbsProjZ);
                shadowMapTex = _hdrpCascadeShadowAtlas;
                shadowCmpSampler = _hdrpShadowComparisonSampler.IsValid ? _hdrpShadowComparisonSampler : shadowCmpSampler;
                return;
            }

            if (frameCtx.ShadowActive && _shadowMap.IsValid)
            {
                bool useCascades = frameCtx.HasMainShadowCascades && frameCtx.MainShadowCascades.CascadeCount > 1;
                float worldTexelSize = frameCtx.HasMainShadowCascades && frameCtx.MainShadowCascades.Cascades.Length > 0
                    ? frameCtx.MainShadowCascades.Cascades[0].WorldTexelSize
                    : 0.01f;
                float normalBias = frameCtx.MainLightShadowNormalBias * worldTexelSize;
                float depthBias = frameCtx.MainLightShadowBias * 0.001f;

                frameCb.ShadowMapSize = frameCtx.PackedShadows.ShadowmapSize;
                frameCb.ShadowParams = new NumericsVector4(
                    Math.Clamp(frameCtx.MainLightShadowStrength, 0f, 1f),
                    frameCtx.MainLightSoftShadows ? 1f : 0f,
                    MathF.Max(0f, normalBias),
                    depthBias);
                frameCb.ShadowTint = NumericsVector4.One;

                if (useCascades)
                {
                    var cascades = frameCtx.MainShadowCascades;
                    frameCb.AmbientEquator = new NumericsVector4(ambEquator, 2f);
                    frameCb.CascadeSplitSphere0 = ShiftSphereToRws(cascades.SplitSphere0, frameCtx.Eye);
                    frameCb.CascadeSplitSphere1 = ShiftSphereToRws(cascades.SplitSphere1, frameCtx.Eye);
                    frameCb.CascadeSplitSphere2 = ShiftSphereToRws(cascades.SplitSphere2, frameCtx.Eye);
                    frameCb.CascadeSplitSphere3 = ShiftSphereToRws(cascades.SplitSphere3, frameCtx.Eye);
                    frameCb.CascadeSplitSqRadii = cascades.SplitSqRadii;
                    frameCb.CascadeBorders = cascades.CascadeBorders;
                    frameCb.CascadeParams = new NumericsVector4(cascades.CascadeCount, cascades.ShadowFadeScale, cascades.ShadowFadeBias, 0f);
                    var w0 = cascades.WorldToShadow0;
                    var w1 = cascades.WorldToShadow1;
                    var w2 = cascades.WorldToShadow2;
                    var w3 = cascades.WorldToShadow3;
                    frameCb.WorldToShadow0 = TranslateViewProjToRws(in w0, frameCtx.Eye);
                    frameCb.WorldToShadow1 = TranslateViewProjToRws(in w1, frameCtx.Eye);
                    frameCb.WorldToShadow2 = TranslateViewProjToRws(in w2, frameCtx.Eye);
                    frameCb.WorldToShadow3 = TranslateViewProjToRws(in w3, frameCtx.Eye);
                    for (int c = 0; c < cascades.Cascades.Length && c < 4; c++)
                    {
                        var r = cascades.Cascades[c].AtlasRectNormalized;
                        var rect = new NumericsVector4(r.X, r.Y, r.X + r.Z, r.Y + r.W);
                        switch (c)
                        {
                            case 0: frameCb.ShadowTileRect0 = rect; break;
                            case 1: frameCb.ShadowTileRect1 = rect; break;
                            case 2: frameCb.ShadowTileRect2 = rect; break;
                            case 3: frameCb.ShadowTileRect3 = rect; break;
                        }
                    }
                }
                else
                {
                    frameCb.AmbientEquator = new NumericsVector4(ambEquator, 1f);
                    frameCb.CascadeParams = new NumericsVector4(1f, 0f, 0f, 0f);
                    frameCb.WorldToShadow0 = TranslateViewProjToRws(in frameCtx.WorldToShadow0, frameCtx.Eye);
                    frameCb.ShadowTileRect0 = new NumericsVector4(0f, 0f, 1f, 1f);
                }

                shadowMapTex = _shadowMap;
                shadowCmpSampler = _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : shadowCmpSampler;
            }
        }

        private static NumericsVector4 ShiftSphereToRws(NumericsVector4 sphere, NumericsVector3 eye)
            => new(sphere.X - eye.X, sphere.Y - eye.Y, sphere.Z - eye.Z, sphere.W);

        private static NumericsMatrix4x4 TranslateMatrixToRws(in NumericsMatrix4x4 world, NumericsVector3 eye)
        {
            var r = world;
            r.M41 = (float)((double)world.M41 - eye.X);
            r.M42 = (float)((double)world.M42 - eye.Y);
            r.M43 = (float)((double)world.M43 - eye.Z);
            return r;
        }

        private static NumericsMatrix4x4 TranslateViewProjToRws(in NumericsMatrix4x4 vp, NumericsVector3 eye)
        {
            double ex = eye.X;
            double ey = eye.Y;
            double ez = eye.Z;
            var r = vp;
            r.M41 = (float)(ex * vp.M11 + ey * vp.M21 + ez * vp.M31 + vp.M41);
            r.M42 = (float)(ex * vp.M12 + ey * vp.M22 + ez * vp.M32 + vp.M42);
            r.M43 = (float)(ex * vp.M13 + ey * vp.M23 + ez * vp.M33 + vp.M43);
            r.M44 = (float)(ex * vp.M14 + ey * vp.M24 + ez * vp.M34 + vp.M44);
            return r;
        }

        private static void ResolveEffectiveWalkAvatarLighting(
            Scene3DWalkAvatarGpuPayload payload,
            SceneFrameContext frameCtx,
            out NumericsVector3 lightDir,
            out NumericsVector3 lightColor,
            out NumericsVector3 ambientSky,
            out NumericsVector3 ambientEquator,
            out NumericsVector3 ambientGround,
            out UnityShaderShVectors sh,
            out bool hasSh)
        {
            if (payload.HasExplicitLighting)
            {
                var d = payload.LightDirUnity;
                float lenSq = d.LengthSquared();
                lightDir = lenSq > 1e-8f ? d / MathF.Sqrt(lenSq) : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.80f, 0.40f));
                lightColor = payload.LightColor;
                ambientSky = payload.AmbientSky;
                ambientGround = payload.AmbientGround;
                ambientEquator = payload.HasAmbientEquator
                    ? payload.AmbientEquator
                    : (ambientSky + ambientGround) * 0.5f;
                sh = default;
                hasSh = false;
                return;
            }

            var fallbackDir = frameCtx.MainLightDirLH;
            float fl = fallbackDir.LengthSquared();
            lightDir = fl > 1e-8f ? fallbackDir / MathF.Sqrt(fl) : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.80f, 0.40f));
            lightColor = frameCtx.MainLightColorLinear;
            ambientSky = frameCtx.AmbientSkyLinear;
            ambientEquator = frameCtx.AmbientEquatorLinear;
            ambientGround = frameCtx.AmbientGroundLinear;
            sh = frameCtx.AmbientSh;
            hasSh = sh.ShAr.LengthSquared() > 1e-10f
                || sh.ShAg.LengthSquared() > 1e-10f
                || sh.ShAb.LengthSquared() > 1e-10f;
        }

        private void ReleaseWalkAvatarGeometryResources()
        {
            ReleaseBuffer(_walkAvatarVertexBuffer);
            _walkAvatarVertexBuffer = default;
            _walkAvatarVertexBufferMutable = false;
            _walkAvatarVertexBufferCount = 0;

            if (_walkAvatarGpuBatches != null)
            {
                for (int i = 0; i < _walkAvatarGpuBatches.Length; i++)
                {
                    ReleaseBuffer(_walkAvatarGpuBatches[i].IndexBuffer);
                }
                _walkAvatarGpuBatches = null;
            }

            if (_walkAvatarGpuMaterials != null)
            {
                for (int i = 0; i < _walkAvatarGpuMaterials.Length; i++)
                {
                    ReleaseBuffer(_walkAvatarGpuMaterials[i].MaterialCb);
                    ReleaseBuffer(_walkAvatarGpuMaterials[i].ShadowCb);
                }
                _walkAvatarGpuMaterials = null;
            }

            for (int i = 0; i < _walkAvatarOwnedTextures.Count; i++)
            {
                ReleaseTexture(_walkAvatarOwnedTextures[i]);
            }
            _walkAvatarOwnedTextures.Clear();

            _walkAvatarUploadedGeometryVersion = -1;
            _walkAvatarUploadedMorphHash = 0;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarHasPrevFrame = false;
            _walkAvatarPrevGeometryVersion = -1;
        }

        private void ResetWalkAvatarSceneState()
        {
            _activeWalkAvatar = null;
            ReleaseWalkAvatarGeometryResources();
            _walkAvatarSkinIdentityUploaded = false;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarUploadedSkinVersion = -1;
            _walkAvatarUploadedSkinPoseHash = 0;
            _walkAvatarUploadedSkinCount = 0;
            _walkAvatarPrevSkinCount = 0;
            _walkAvatarPrevHasSkin = false;
            _walkAvatarHasPrevFrame = false;
            _walkAvatarCurrSkinHasHistoryCopy = false;
            _walkAvatarCurrSkinSnapshotCount = 0;
        }

        private void DisposeWalkAvatarResources()
        {
            _activeWalkAvatar = null;
            ReleaseWalkAvatarGeometryResources();
            ReleaseBuffer(_walkAvatarFrameCb);
            ReleaseBuffer(_walkAvatarObjectCb);
            ReleaseBuffer(_walkAvatarSkinSb);
            ReleaseBuffer(_walkAvatarPrevSkinSb);
            ReleaseBuffer(_walkAvatarLocalLightsSb);
            ReleaseBuffer(_walkAvatarContactShadowCb);
            ReleaseBuffer(_walkAvatarContactShadowVb);
            ReleaseBuffer(_walkAvatarContactShadowIb);
            ReleaseSampler(_walkAvatarLinearWrapSampler);
            ReleaseSampler(_walkAvatarShadowCmpSampler);
            ReleaseTexture(_walkAvatarWhiteTex);
            ReleaseTexture(_walkAvatarNormalTex);
            ReleaseTexture(_walkAvatarDummyShadowTex);
            _walkAvatarFrameCb = default;
            _walkAvatarObjectCb = default;
            _walkAvatarSkinSb = default;
            _walkAvatarSkinSbBytes = 0;
            _walkAvatarPrevSkinSb = default;
            _walkAvatarPrevSkinSbBytes = 0;
            _walkAvatarLocalLightsSb = default;
            _walkAvatarLocalLightsSbBytes = 0;
            _walkAvatarContactShadowCb = default;
            _walkAvatarContactShadowVb = default;
            _walkAvatarContactShadowIb = default;
            _walkAvatarLinearWrapSampler = default;
            _walkAvatarShadowCmpSampler = default;
            _walkAvatarWhiteTex = default;
            _walkAvatarNormalTex = default;
            _walkAvatarDummyShadowTex = default;
            foreach (var pipeline in _walkAvatarMainPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _walkAvatarMainPipelines.Clear();
            foreach (var pipeline in _walkAvatarOutlinePipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _walkAvatarOutlinePipelines.Clear();
            foreach (var pipeline in _walkAvatarMotionPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _walkAvatarMotionPipelines.Clear();
            foreach (var pipeline in _walkAvatarShadowPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _walkAvatarShadowPipelines.Clear();
            foreach (var pipeline in _walkAvatarContactShadowPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _walkAvatarContactShadowPipelines.Clear();
            _walkAvatarCommonInitialized = false;
            _walkAvatarSkinIdentityUploaded = false;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarUploadedSkinVersion = -1;
            _walkAvatarUploadedSkinPoseHash = 0;
            _walkAvatarUploadedSkinCount = 0;
            _walkAvatarPrevSkinCount = 0;
            _walkAvatarPrevHasSkin = false;
            _walkAvatarHasPrevFrame = false;
            _walkAvatarCurrSkinHasHistoryCopy = false;
            _walkAvatarCurrSkinSnapshotCount = 0;
        }
    }
}

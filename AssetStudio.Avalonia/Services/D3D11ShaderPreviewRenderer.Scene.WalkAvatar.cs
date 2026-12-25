#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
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

        private static readonly PreviewTextureFormat[] WalkAvatarColorTargetFormats = [PreviewTextureFormat.Rgba8Unorm];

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
            int IndexCount);

        private Scene3DWalkAvatarGpuPayload? _activeWalkAvatar;
        private int _walkAvatarUploadedGeometryVersion = -1;
        private GpuBufferHandle _walkAvatarVertexBuffer;
        private WalkAvatarGpuBatch[]? _walkAvatarGpuBatches;
        private WalkAvatarGpuMaterial[]? _walkAvatarGpuMaterials;
        private readonly List<GpuTextureHandle> _walkAvatarOwnedTextures = new();

        private GpuBufferHandle _walkAvatarFrameCb;
        private GpuBufferHandle _walkAvatarObjectCb;
        private GpuBufferHandle _walkAvatarSkinCb;
        private GpuBufferHandle _walkAvatarContactShadowCb;
        private GpuBufferHandle _walkAvatarContactShadowVb;
        private GpuBufferHandle _walkAvatarContactShadowIb;
        private GpuSamplerHandle _walkAvatarLinearWrapSampler;
        private GpuTextureHandle _walkAvatarWhiteTex;
        private GpuTextureHandle _walkAvatarNormalTex;
        private bool _walkAvatarCommonInitialized;

        private readonly NumericsMatrix4x4[] _walkAvatarSkinScratch = new NumericsMatrix4x4[WalkAvatarBuiltinShaders.MaxSkinJoints];
        private bool _walkAvatarSkinIdentityUploaded;
        private bool _walkAvatarHasUploadedSkin;
        private int _walkAvatarUploadedSkinVersion = -1;
        private int _walkAvatarUploadedSkinPoseHash;

        private readonly Dictionary<(bool DoubleSided, bool AlphaBlend, bool FrontCcw), GpuGraphicsPipelineHandle> _walkAvatarMainPipelines = new();
        private readonly Dictionary<bool, GpuGraphicsPipelineHandle> _walkAvatarOutlinePipelines = new();
        private readonly Dictionary<(bool AlphaClip, bool DoubleSided, bool FrontCcw), GpuGraphicsPipelineHandle> _walkAvatarShadowPipelines = new();
        private GpuGraphicsPipelineHandle _walkAvatarContactShadowPipeline;

        internal bool HasActiveWalkAvatar => _activeWalkAvatar != null;

        internal bool HasActiveWalkAvatarShadowCaster =>
            _activeWalkAvatar is { Batches.Length: > 0, Materials.Length: > 0 };

        internal void SetWalkAvatar(Scene3DWalkAvatarGpuPayload? payload)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeWalkAvatar = payload;
        }

        internal void ClearWalkAvatar()
        {
            _activeWalkAvatar = null;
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

            var lvp = frameCtx.LightViewProj;
            var lvpWords = MemoryMarshal.Cast<NumericsMatrix4x4, uint>(MemoryMarshal.CreateReadOnlySpan(in lvp, 1));
            for (int i = 0; i < lvpWords.Length; i++)
            {
                h = (h ^ lvpWords[i]) * prime;
            }

            var biasWords = MemoryMarshal.Cast<NumericsVector4, uint>(MemoryMarshal.CreateReadOnlySpan(in urpBiasVec, 1));
            for (int i = 0; i < biasWords.Length; i++)
            {
                h = (h ^ biasWords[i]) * prime;
            }

            return h == 0UL ? 1UL : h;
        }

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
            Array.Fill(_walkAvatarSkinScratch, NumericsMatrix4x4.Identity);
            _walkAvatarSkinCb = _device.CreateBuffer<NumericsMatrix4x4>(
                _walkAvatarSkinScratch,
                PreviewBufferKind.Constant,
                mutable: true);
            _walkAvatarSkinIdentityUploaded = true;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarContactShadowCb = _device.CreateBuffer<WalkAvatarContactShadowCb>(
                [default],
                PreviewBufferKind.Constant,
                mutable: true);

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
            _walkAvatarWhiteTex = CreateWalkAvatarSolidTexture(255, 255, 255, 255);
            _walkAvatarNormalTex = CreateWalkAvatarSolidTexture(128, 128, 255, 255);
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

        private void EnsureWalkAvatarGeometryUploaded(Scene3DWalkAvatarGpuPayload payload)
        {
            EnsureWalkAvatarCommonResources();
            if (_walkAvatarUploadedGeometryVersion == payload.GeometryVersion
                && _walkAvatarVertexBuffer.IsValid
                && _walkAvatarGpuBatches != null
                && _walkAvatarGpuMaterials != null)
            {
                return;
            }

            ReleaseWalkAvatarGeometryResources();

            if (payload.Vertices.Length == 0 || payload.Batches.Length == 0 || payload.Materials.Length == 0)
            {
                return;
            }

            _walkAvatarVertexBuffer = _device.CreateBuffer<WalkAvatarVertex>(payload.Vertices, PreviewBufferKind.Vertex);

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
                        Math.Clamp(mat.RoughnessFactor, 0.08f, 1f),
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
                gpuBatches[i] = new WalkAvatarGpuBatch(batch.MaterialIndex, ib, batch.Indices.Length);
            }

            _walkAvatarGpuMaterials = gpuMaterials;
            _walkAvatarGpuBatches = gpuBatches;
            _walkAvatarUploadedGeometryVersion = payload.GeometryVersion;
            _walkAvatarHasUploadedSkin = false;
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

        private void SyncWalkAvatarSkinCbBeforePass(
            Scene3DWalkAvatarGpuPayload payload,
            out bool hasSkinning)
        {
            var skin = payload.SkinMatrices;
            hasSkinning = skin is { Length: > 0 };

            if (!hasSkinning)
            {
                if (!_walkAvatarSkinIdentityUploaded)
                {
                    Array.Fill(_walkAvatarSkinScratch, NumericsMatrix4x4.Identity);
                    if (!_deviceSupportsCbRing)
                    {
                        _device.UpdateBuffer<NumericsMatrix4x4>(_walkAvatarSkinCb, _walkAvatarSkinScratch);
                    }
                    _walkAvatarSkinIdentityUploaded = true;
                    _walkAvatarHasUploadedSkin = false;
                }
                return;
            }

            if (!_walkAvatarHasUploadedSkin
                || _walkAvatarUploadedSkinVersion != payload.GeometryVersion
                || _walkAvatarUploadedSkinPoseHash != payload.SkinPoseHash)
            {
                int count = Math.Min(skin!.Length, WalkAvatarBuiltinShaders.MaxSkinJoints);
                Array.Copy(skin, 0, _walkAvatarSkinScratch, 0, count);
                for (int i = count; i < WalkAvatarBuiltinShaders.MaxSkinJoints; i++)
                {
                    _walkAvatarSkinScratch[i] = NumericsMatrix4x4.Identity;
                }
                if (!_deviceSupportsCbRing)
                {
                    _device.UpdateBuffer<NumericsMatrix4x4>(_walkAvatarSkinCb, _walkAvatarSkinScratch.AsSpan(0, WalkAvatarBuiltinShaders.MaxSkinJoints));
                }
                _walkAvatarSkinIdentityUploaded = false;
                _walkAvatarHasUploadedSkin = true;
                _walkAvatarUploadedSkinVersion = payload.GeometryVersion;
                _walkAvatarUploadedSkinPoseHash = payload.SkinPoseHash;
            }
        }

        private unsafe CbRingSlice PackWalkAvatarSkinToRing(nint mappedBase, ref int ringWriteOffset)
        {
            int rawLen = WalkAvatarBuiltinShaders.MaxSkinJoints * Unsafe.SizeOf<NumericsMatrix4x4>();
            int alignedLen = AlignCbRingSize(rawLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;
            var dst = new Span<NumericsMatrix4x4>((void*)(mappedBase + offset), WalkAvatarBuiltinShaders.MaxSkinJoints);
            _walkAvatarSkinScratch.AsSpan(0, WalkAvatarBuiltinShaders.MaxSkinJoints).CopyTo(dst);
            if (alignedLen > rawLen)
            {
                new Span<byte>((byte*)(mappedBase + offset + rawLen), alignedLen - rawLen).Clear();
            }
            _gpuProfiler?.RecordUpload(rawLen);
            LastFrameCbRingSliceCount++;
            return new CbRingSlice(offset, alignedLen);
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarMainPipeline(bool doubleSided, bool alphaBlend, bool frontCcw)
        {
            var key = (doubleSided, alphaBlend, frontCcw);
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
                ColorTargetFormats: WalkAvatarColorTargetFormats,
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCcw));
            _walkAvatarMainPipelines.Add(key, pipe);
            return pipe;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarOutlinePipeline(bool frontCcw)
        {
            if (_walkAvatarOutlinePipelines.TryGetValue(frontCcw, out var cached))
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
                ColorTargetFormats: WalkAvatarColorTargetFormats,
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCcw));
            _walkAvatarOutlinePipelines.Add(frontCcw, pipe);
            return pipe;
        }

        private GpuGraphicsPipelineHandle GetWalkAvatarContactShadowPipeline()
        {
            if (_walkAvatarContactShadowPipeline.IsValid)
            {
                return _walkAvatarContactShadowPipeline;
            }

            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = false,
                ZClip = true,
                OffsetUnits = 2,
                OffsetFactor = 2f,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                Operation = ShaderPreviewBlendOp.Add,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };

            _walkAvatarContactShadowPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarContactShadowVs),
                Fragment: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarContactShadowPs),
                ColorTargetCount: 1,
                ColorTargetFormats: WalkAvatarColorTargetFormats,
                State: state,
                VertexAttributes: WalkAvatarBuiltinShaders.ContactShadowVertexAttributes,
                VertexStride: WalkAvatarBuiltinShaders.ContactShadowVertexStride,
                DepthOnly: false,
                FrontCounterClockwise: false));
            return _walkAvatarContactShadowPipeline;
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
        {
            var payload = _activeWalkAvatar;
            if (payload == null || !_shadowMap.IsValid)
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

            // Pre-upload skin matrix buffer and all per-material shadow CBs BEFORE starting the render pass
            // using the shared dynamic CB ring when available (zero render-pass breaks on Vulkan, zero WRITE_DISCARD on DX11).
            SyncWalkAvatarSkinCbBeforePass(payload, out bool hasSkinning);

            var lightDir = frameCtx.MainLightDirLH;
            float lLenSq = lightDir.LengthSquared();
            lightDir = lLenSq > 1e-8f ? lightDir / MathF.Sqrt(lLenSq) : NumericsVector3.UnitY;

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
                            LightViewProj = frameCtx.LightViewProj,
                            ObjectToWorld = payload.WorldUnity,
                            ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, hasSkinning ? 1f : 0f, 0f),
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
                        LightViewProj = frameCtx.LightViewProj,
                        ObjectToWorld = payload.WorldUnity,
                        ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, hasSkinning ? 1f : 0f, 0f),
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
                        DepthTarget: _shadowMap,
                        Pipeline: pipe,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: ShadowMapSize,
                        ViewportHeight: ShadowMapSize));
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
                LastFrameDirShadowDrawCount++;
                LastFrameDrawCallCount++;
            }
            _device.ClearBindings();
        }

        private unsafe void RenderWalkAvatarOverlayIfActive(
            GpuTextureHandle presentTarget,
            int width,
            int height,
            SceneFrameContext frameCtx)
        {
            var payload = _activeWalkAvatar;
            if (payload == null || !presentTarget.IsValid || !_depthTexture.IsValid || width <= 0 || height <= 0)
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

            // Upload ALL mutable constant buffers BEFORE starting any render pass using the shared CB ring
            // when available (zero Vulkan render-pass breaks / ALL_COMMANDS barriers, zero DX11 WRITE_DISCARD).
            SyncWalkAvatarSkinCbBeforePass(payload, out bool hasSkinning);
            ResolveEffectiveWalkAvatarLighting(payload, frameCtx, out var lightDir, out var lightColor, out var ambSky, out var ambGround);

            int safeLocalCount = payload.LocalLights != null
                ? Math.Min(Math.Min(payload.LocalLightCount, payload.LocalLights.Length), 4)
                : 0;
            var frameCb = new WalkAvatarFrameCb
            {
                ViewProj = frameCtx.ViewProj,
                CameraPos = new NumericsVector4(frameCtx.Eye, 1f),
                LightDir = new NumericsVector4(lightDir, (float)payload.ShadingMode),
                LightColor = new NumericsVector4(lightColor, 0f),
                AmbientSky = new NumericsVector4(ambSky, safeLocalCount),
                AmbientGround = new NumericsVector4(ambGround, frameCtx.ActiveFogMode),
                FogParams = frameCtx.FogParamsLinear,
                FogColor = frameCtx.FogColorLinear
            };
            PopulateWalkAvatarLocalLights(payload, safeLocalCount, ref frameCb);

            if (!NumericsMatrix4x4.Invert(payload.WorldUnity, out var invWorld))
            {
                invWorld = NumericsMatrix4x4.Identity;
            }
            bool isMirrored = IsMirroredTransform(payload.WorldUnity);
            float outlineWidth = payload.ShadingMode == WalkCharacterShadingMode.Toon
                ? Math.Clamp(payload.OutlineWidthMeters, 0f, 0.008f)
                : 0f;
            var objCb = new WalkAvatarObjectCb
            {
                ObjectToWorld = payload.WorldUnity,
                WorldToObject = invWorld,
                ObjectFlags = new NumericsVector4(hasSkinning ? 1f : 0f, outlineWidth, isMirrored ? -1f : 1f, 0f)
            };

            bool drawContactShadow = payload.ContactShadow is { Opacity: > 0.001f } cs
                && _walkAvatarContactShadowVb.IsValid
                && _walkAvatarContactShadowIb.IsValid;
            WalkAvatarContactShadowCb csCb = default;
            if (drawContactShadow)
            {
                var shadow = payload.ContactShadow!;
                csCb = new WalkAvatarContactShadowCb
                {
                    ModelViewProj = shadow.WorldUnity * frameCtx.ViewProj,
                    ShadowParams = new NumericsVector4(shadow.Opacity, 0f, 0f, 0f),
                    FeetPos = new NumericsVector4(
                        shadow.LeftFootLocalXZ.X,
                        shadow.LeftFootLocalXZ.Y,
                        shadow.RightFootLocalXZ.X,
                        shadow.RightFootLocalXZ.Y),
                    FootStrengths = new NumericsVector4(shadow.LeftFootStrength, shadow.RightFootStrength, 0f, 0f)
                };
            }

            bool useRing = EnsureCbRingBuffer();
            CbRingSlice skinSlice = default;
            CbRingSlice frameSlice = default;
            CbRingSlice objSlice = default;
            CbRingSlice csSlice = default;
            if (useRing)
            {
                int totalBytes = AlignCbRingSize(WalkAvatarBuiltinShaders.MaxSkinJoints * Unsafe.SizeOf<NumericsMatrix4x4>())
                    + AlignCbRingSize(Unsafe.SizeOf<WalkAvatarFrameCb>())
                    + AlignCbRingSize(Unsafe.SizeOf<WalkAvatarObjectCb>())
                    + (drawContactShadow ? AlignCbRingSize(Unsafe.SizeOf<WalkAvatarContactShadowCb>()) : 0);
                nint mapped = BeginCbRingChunkMap(totalBytes, out int startOffset);
                int writeOffset = startOffset;
                try
                {
                    skinSlice = PackWalkAvatarSkinToRing(mapped, ref writeOffset);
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

            bool frontCcw = !isMirrored;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);

            // 1. Ground contact shadow (alpha-blended, depth-tested against Reversed-Z scene depth, ZWrite off)
            if (drawContactShadow)
            {
                var csPipe = GetWalkAvatarContactShadowPipeline();
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: presentTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: csPipe,
                    ViewportX: vpX,
                    ViewportY: vpY,
                    ViewportWidth: vpW,
                    ViewportHeight: vpH));
                _device.SetGeometry(_walkAvatarContactShadowVb, _walkAvatarContactShadowIb, WalkAvatarBuiltinShaders.ContactShadowVertexStride, PreviewPrimitiveTopology.TriangleList);
                if (useRing)
                {
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarContactShadowCb.Slot, _cbRingBuffer, csSlice.ByteOffset, csSlice.ByteSize);
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarContactShadowCb.Slot, _cbRingBuffer, csSlice.ByteOffset, csSlice.ByteSize);
                }
                else
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarContactShadowCb.Slot, _walkAvatarContactShadowCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarContactShadowCb.Slot, _walkAvatarContactShadowCb);
                }
                _device.DrawIndexed(6, 0);
                LastFrameDrawCallCount++;
            }

            // 2. Inverted-hull Toon outline (skipped in PBR mode, width == 0, or AlphaMode == 2)
            if (outlineWidth > 1e-5f)
            {
                var outlinePipe = GetWalkAvatarOutlinePipeline(frontCcw);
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
                            ColorTarget: presentTarget,
                            DepthTarget: _depthTexture,
                            Pipeline: outlinePipe,
                            ViewportX: vpX,
                            ViewportY: vpY,
                            ViewportWidth: vpW,
                            ViewportHeight: vpH));
                        if (useRing)
                        {
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, _cbRingBuffer, objSlice.ByteOffset, objSlice.ByteSize);
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinCbSlot, _cbRingBuffer, skinSlice.ByteOffset, skinSlice.ByteSize);
                        }
                        else
                        {
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, _walkAvatarObjectCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinCbSlot, _walkAvatarSkinCb);
                        }
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.LinearWrapSamplerSlot, _walkAvatarLinearWrapSampler);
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

            // 3. Main surface: opaque / alpha-clip first, then alpha-blend batches
            GpuGraphicsPipelineHandle lastPipe = default;
            for (int blendPass = 0; blendPass < 2; blendPass++)
            {
                bool wantBlend = blendPass == 1;
                for (int i = 0; i < batches.Length; i++)
                {
                    var batch = batches[i];
                    if (batch.IndexCount < 3 || !batch.IndexBuffer.IsValid)
                    {
                        continue;
                    }
                    var mat = materials[batch.MaterialIndex];
                    bool isBlend = mat.Data.AlphaMode == 2;
                    if (isBlend != wantBlend)
                    {
                        continue;
                    }

                    var pipe = GetWalkAvatarMainPipeline(mat.Data.DoubleSided, isBlend, frontCcw);
                    if (pipe != lastPipe)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: presentTarget,
                            DepthTarget: _depthTexture,
                            Pipeline: pipe,
                            ViewportX: vpX,
                            ViewportY: vpY,
                            ViewportWidth: vpW,
                            ViewportHeight: vpH));
                        if (useRing)
                        {
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _cbRingBuffer, frameSlice.ByteOffset, frameSlice.ByteSize);
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, _cbRingBuffer, objSlice.ByteOffset, objSlice.ByteSize);
                            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinCbSlot, _cbRingBuffer, skinSlice.ByteOffset, skinSlice.ByteSize);
                        }
                        else
                        {
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarFrameCb.Slot, _walkAvatarFrameCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, _walkAvatarObjectCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinCbSlot, _walkAvatarSkinCb);
                        }
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.LinearWrapSamplerSlot, _walkAvatarLinearWrapSampler);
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
            }

            _device.ClearBindings();
        }

        private static void ResolveEffectiveWalkAvatarLighting(
            Scene3DWalkAvatarGpuPayload payload,
            SceneFrameContext frameCtx,
            out NumericsVector3 lightDir,
            out NumericsVector3 lightColor,
            out NumericsVector3 ambientSky,
            out NumericsVector3 ambientGround)
        {
            if (payload.HasExplicitLighting)
            {
                var d = payload.LightDirUnity;
                float lenSq = d.LengthSquared();
                lightDir = lenSq > 1e-8f ? d / MathF.Sqrt(lenSq) : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.80f, 0.40f));
                lightColor = payload.LightColor;
                ambientSky = payload.AmbientSky;
                ambientGround = payload.AmbientGround;
                return;
            }

            var fallbackDir = frameCtx.MainLightDirLH;
            float fl = fallbackDir.LengthSquared();
            lightDir = fl > 1e-8f ? fallbackDir / MathF.Sqrt(fl) : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.80f, 0.40f));
            var mainCol = frameCtx.MainLightColorLinear;
            lightColor = (mainCol.X + mainCol.Y + mainCol.Z) > 0.05f
                ? mainCol
                : new NumericsVector3(1.55f, 1.50f, 1.42f);
            ambientSky = new NumericsVector3(0.52f, 0.58f, 0.68f);
            ambientGround = new NumericsVector3(0.24f, 0.22f, 0.20f);
        }

        private static void PopulateWalkAvatarLocalLights(Scene3DWalkAvatarGpuPayload payload, int count, ref WalkAvatarFrameCb cb)
        {
            var lights = payload.LocalLights;
            if (lights == null || count <= 0)
            {
                return;
            }
            if (count > 0)
            {
                cb.LocalLightPosRange.L0 = new NumericsVector4(lights[0].PositionLH, lights[0].Range);
                cb.LocalLightColor.L0 = new NumericsVector4(lights[0].Color, 0f);
            }
            if (count > 1)
            {
                cb.LocalLightPosRange.L1 = new NumericsVector4(lights[1].PositionLH, lights[1].Range);
                cb.LocalLightColor.L1 = new NumericsVector4(lights[1].Color, 0f);
            }
            if (count > 2)
            {
                cb.LocalLightPosRange.L2 = new NumericsVector4(lights[2].PositionLH, lights[2].Range);
                cb.LocalLightColor.L2 = new NumericsVector4(lights[2].Color, 0f);
            }
            if (count > 3)
            {
                cb.LocalLightPosRange.L3 = new NumericsVector4(lights[3].PositionLH, lights[3].Range);
                cb.LocalLightColor.L3 = new NumericsVector4(lights[3].Color, 0f);
            }
        }

        private void ReleaseWalkAvatarGeometryResources()
        {
            ReleaseBuffer(_walkAvatarVertexBuffer);
            _walkAvatarVertexBuffer = default;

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
            _walkAvatarHasUploadedSkin = false;
        }

        private void ResetWalkAvatarSceneState()
        {
            _activeWalkAvatar = null;
            ReleaseWalkAvatarGeometryResources();
            _walkAvatarSkinIdentityUploaded = false;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarUploadedSkinVersion = -1;
            _walkAvatarUploadedSkinPoseHash = 0;
        }

        private void DisposeWalkAvatarResources()
        {
            _activeWalkAvatar = null;
            ReleaseWalkAvatarGeometryResources();
            ReleaseBuffer(_walkAvatarFrameCb);
            ReleaseBuffer(_walkAvatarObjectCb);
            ReleaseBuffer(_walkAvatarSkinCb);
            ReleaseBuffer(_walkAvatarContactShadowCb);
            ReleaseBuffer(_walkAvatarContactShadowVb);
            ReleaseBuffer(_walkAvatarContactShadowIb);
            ReleaseSampler(_walkAvatarLinearWrapSampler);
            ReleaseTexture(_walkAvatarWhiteTex);
            ReleaseTexture(_walkAvatarNormalTex);
            _walkAvatarFrameCb = default;
            _walkAvatarObjectCb = default;
            _walkAvatarSkinCb = default;
            _walkAvatarContactShadowCb = default;
            _walkAvatarContactShadowVb = default;
            _walkAvatarContactShadowIb = default;
            _walkAvatarLinearWrapSampler = default;
            _walkAvatarWhiteTex = default;
            _walkAvatarNormalTex = default;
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
            foreach (var pipeline in _walkAvatarShadowPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _walkAvatarShadowPipelines.Clear();
            ReleaseGraphicsPipeline(_walkAvatarContactShadowPipeline);
            _walkAvatarContactShadowPipeline = default;
            _walkAvatarCommonInitialized = false;
            _walkAvatarSkinIdentityUploaded = false;
            _walkAvatarHasUploadedSkin = false;
            _walkAvatarUploadedSkinVersion = -1;
            _walkAvatarUploadedSkinPoseHash = 0;
        }
    }
}

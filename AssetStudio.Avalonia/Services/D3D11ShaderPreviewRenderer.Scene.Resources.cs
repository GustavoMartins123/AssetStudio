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
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        public readonly record struct SharedMeshSliceDesc(
            int MeshKey,
            int StartIndex,
            int IndexCount,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax);

        private sealed class SharedGpuMeshBuffers(
            GpuBufferHandle stream0,
            GpuBufferHandle stream1,
            GpuBufferHandle stream2,
            GpuBufferHandle monolithicVertices,
            GpuBufferHandle sharedIndices,
            int initialRefCount)
        {
            private int _refCount = initialRefCount;

            public GpuBufferHandle Stream0 { get; } = stream0;
            public GpuBufferHandle Stream1 { get; } = stream1;
            public GpuBufferHandle Stream2 { get; } = stream2;
            public GpuBufferHandle MonolithicVertices { get; } = monolithicVertices;
            public GpuBufferHandle SharedIndices { get; } = sharedIndices;

            public bool ReleaseRef() => Interlocked.Decrement(ref _refCount) == 0;
        }

        private readonly record struct SceneMesh(
            GpuBufferHandle Stream0,
            GpuBufferHandle Stream1,
            GpuBufferHandle Stream2,
            GpuBufferHandle MonolithicVertices,
            bool IsExtended,
            bool HasUv0Zw,
            GpuBufferHandle Indices,
            int Count,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax,
            int StartIndex = 0,
            bool IsIndex16 = false,
            SharedGpuMeshBuffers? SharedBuffers = null)
        {
            public ulong ShadowRevision { get; init; }
            public int IndexByteOffset => StartIndex * (IsIndex16 ? sizeof(ushort) : sizeof(uint));
        }

        private readonly record struct SceneGpuPass(
            GpuGraphicsPipelineHandle Pipeline,
            PreviewVertexAttribute[] VertexAttributes,
            ShaderPreviewParameter? UnusedVertexParameter,
            (int Slot, int Stride)[] VertexStructuredDecls,
            (int Slot, int Stride)[] FragmentStructuredDecls,
            (int Slot, int Stride)[] GeometryStructuredDecls,
            (int Slot, int Stride)[] HullStructuredDecls,
            (int Slot, int Stride)[] DomainStructuredDecls,
            PreviewTextureFormat[]? ColorTargetFormats = null,
            bool CanUseSplitDepth20 = false,
            PreviewVertexLayoutKind DefaultVertexLayout = PreviewVertexLayoutKind.Monolithic240,
            int PipelineSortId = 0);

        private readonly record struct BytecodeDigest(int Length, ulong H0, ulong H1, ulong H2, ulong H3)
        {
            public static BytecodeDigest Compute(byte[]? bytecode)
            {
                if (bytecode == null || bytecode.Length == 0)
                {
                    return default;
                }

                Span<byte> digest = stackalloc byte[32];
                SHA256.TryHashData(bytecode, digest, out _);
                return new BytecodeDigest(
                    bytecode.Length,
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]));
            }
        }

        private readonly record struct PipelineCacheKey(
            ShaderPreviewState State,
            BytecodeDigest Vertex,
            BytecodeDigest Fragment,
            BytecodeDigest Geometry,
            BytecodeDigest Hull,
            BytecodeDigest Domain,
            bool DepthOnly,
            bool FrontCounterClockwise,
            PreviewTextureFormat[]? ColorTargetFormats,
            SharedTextureSlots? SharedFragmentTextures,
            PreviewVertexLayoutKind VertexLayout = PreviewVertexLayoutKind.Monolithic240);

        internal readonly record struct SharedTextureKey(
            string? AssetCacheKey,
            int Width,
            int Height,
            int MipCount,
            PreviewTextureFormat Format,
            int BytesPerBlock,
            bool BlockCompressed,
            int Filter,
            int Wrap,
            int WrapV,
            int WrapW,
            int Anisotropy,
            int MipBiasBits,
            int ArraySize,
            bool Comparison,
            int VolumeDepth,
            ShaderPreviewTextureDimension Dimension,
            bool Srgb,
            bool GenerateMips,
            int PixelByteLength,
            ulong ContentHash0,
            ulong ContentHash1,
            ulong ContentHash2,
            ulong ContentHash3)
        {
            public static SharedTextureKey Create(ShaderPreviewTexture texture, bool generateMips = false)
            {
                string? assetCacheKey = string.IsNullOrEmpty(texture.AssetCacheKey) ? null : texture.AssetCacheKey;
                ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
                if (assetCacheKey == null)
                {
                    Span<byte> digest = stackalloc byte[32];
                    SHA256.TryHashData(texture.Pixels, digest, out _);
                    h0 = BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]);
                    h1 = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]);
                    h2 = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]);
                    h3 = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]);
                }

                return new SharedTextureKey(
                    AssetCacheKey: assetCacheKey,
                    Width: texture.Width,
                    Height: texture.Height,
                    MipCount: texture.MipCount,
                    Format: texture.Format,
                    BytesPerBlock: texture.BytesPerBlock,
                    BlockCompressed: texture.BlockCompressed,
                    Filter: texture.Filter,
                    Wrap: texture.Wrap,
                    WrapV: texture.EffectiveWrapV,
                    WrapW: texture.EffectiveWrapW,
                    Anisotropy: texture.Anisotropy,
                    MipBiasBits: BitConverter.SingleToInt32Bits(texture.MipBias),
                    ArraySize: texture.ArraySize,
                    Comparison: texture.Comparison,
                    VolumeDepth: texture.VolumeDepth,
                    Dimension: texture.Dimension,
                    Srgb: texture.Srgb,
                    GenerateMips: generateMips,
                    PixelByteLength: texture.EffectivePixelByteLength,
                    ContentHash0: h0,
                    ContentHash1: h1,
                    ContentHash2: h2,
                    ContentHash3: h3);
            }
        }

        private sealed class SceneMaterial
        {
            public SceneMaterial(
                ShaderPreviewScene scene,
                CompiledPass[] passes,
                CompiledPass? shadowCasterPass,
                Dictionary<string, NumericsVector4>? shadowCasterFrameValues,
                CompiledPass? forwardAddPass,
                bool transparent,
                bool isLinear,
                bool isDeferredGBuffer,
                bool usesScreenSpaceShadow,
                bool hasAlphaTestShadowFallback,
                ShaderPreviewRenderer.GpuTexture alphaTestShadowBaseMap,
                NumericsVector4 alphaTestShadowUvST,
                float alphaTestShadowCutoff,
                float alphaTestShadowAlphaScale,
                IReadOnlySet<string> grabTextures,
                SharedFrameValuesEntry sharedFrameValues,
                List<GpuBufferHandle> ownedConstantBuffers)
            {
                Scene = scene;
                Passes = passes;
                ShadowCasterPass = shadowCasterPass;
                ShadowCasterFrameValues = shadowCasterFrameValues;
                ForwardAddPass = forwardAddPass;
                Transparent = transparent;
                IsLinear = isLinear;
                IsDeferredGBuffer = isDeferredGBuffer;
                IsHdrpMeshDecal = scene.PipelineKind == RenderPipelineKind.Hdrp && passes[0].Operation.Pass.LightMode == "DBufferMesh";
                IsHdrpDecalProjector = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes[0].Operation.Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase);
                string primaryLightMode = passes[0].Operation.Pass.LightMode;
                IsUrpDBufferDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalDBufferProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpScreenSpaceDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DecalScreenSpaceProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalScreenSpaceProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpEmissiveOnlyDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && primaryLightMode.Equals("DecalProjectorForwardEmissive", StringComparison.OrdinalIgnoreCase);
                IsUrpDecalProjector = IsUrpDBufferDecalProjector || IsUrpScreenSpaceDecalProjector || IsUrpEmissiveOnlyDecalProjector;
                UsesUrpCameraNormals = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpCameraNormals));
                UsesUrpScreenSpaceOcclusion = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpScreenSpaceOcclusion));
                UsesUrpDBuffer = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpDBuffer0, DynamicTextureKind.UrpDBuffer2));
                IsHdrpDistortionOnly = scene.PipelineKind == RenderPipelineKind.Hdrp && scene.IsHdrpDistortionOnly;
                UsesHdrpAmbientOcclusion = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpAmbientOcclusion, DynamicTextureKind.HdrpAmbientOcclusion));
                if (scene.HdrpSettings is { Decals: true } settings && (IsHdrpMeshDecal || IsHdrpDecalProjector ||
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpDBuffer0, DynamicTextureKind.HdrpDBuffer3))))
                    HdrpDBufferSettings = settings;
                RequiresHdrpDepthPrepass = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
                UsesScreenSpaceShadow = usesScreenSpaceShadow;
                HasAlphaTestShadowFallback = hasAlphaTestShadowFallback;
                AlphaTestShadowBaseMap = alphaTestShadowBaseMap;
                AlphaTestShadowUvST = alphaTestShadowUvST;
                AlphaTestShadowCutoff = alphaTestShadowCutoff;
                AlphaTestShadowAlphaScale = alphaTestShadowAlphaScale;
                GrabTextures = grabTextures;
                SharedFrameValues = sharedFrameValues;
                HasOwnPassValues = passes.Any(static p => p.OwnValuesTarget != null);
                OwnedConstantBuffers = ownedConstantBuffers;
                HasCameraTextures = scene.CameraTextures.Count > 0 || grabTextures.Count > 0;
                if (scene.CameraTextures.Count > 0)
                {
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepth))) DepthViews |= CameraDepthViews.Texture2D;
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepthArray))) DepthViews |= CameraDepthViews.Texture2DArray;
                }
                UsesDynamicPerDrawTextures = passes.Any(static p => p.UsesDynamicPerDrawTextures);
                UsesPerDrawSpecCube = passes.Any(static p => p.UsesPerDrawSpecCube);
                UsesPerDrawLightmap = passes.Any(static p => p.UsesPerDrawLightmap);
                UsesForwardPlusBuffers = passes.Any(static p => p.UsesForwardPlusBuffers);
                UsesProbeRotation = passes.Any(static p => p.Operation.Pass.Keywords.Contains("REFLECTION_PROBE_ROTATION", StringComparer.Ordinal));
                UsesProbeAtlas = passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.ReflectionProbeAtlas));
                PrimaryPipelineSortId = passes.Length > 0 ? passes[0].Gpu.PipelineSortId : 0;
                PrimaryCull = passes.Length > 0 ? passes[0].Operation.Pass.State.Cull : ShaderPreviewCull.Back;
                PrimaryTwoSided = PrimaryCull == ShaderPreviewCull.Off;
                UsesStencil = passes.Any(static p => p.Operation.Pass.State.Stencil != null)
                    || (forwardAddPass?.Operation.Pass.State.Stencil != null);
                SmoothnessEstimate = ResolveMaterialSmoothnessEstimate(scene);
                RequiresHeightFogController = DetectRequiresHeightFogController(scene, passes);
                IsUnconfiguredVolumetricFogProxy = DetectUnconfiguredVolumetricFogProxy(scene, passes, transparent, PrimaryCull);
            }

            private static float ResolveMaterialSmoothnessEstimate(ShaderPreviewScene scene)
            {
                if (scene.Values == null)
                {
                    return float.NaN;
                }
                if (scene.Values.TryGetValue("_Smoothness", out var smVal) && float.IsFinite(smVal.X))
                {
                    return Math.Clamp(smVal.X, 0f, 1f);
                }
                if (scene.Values.TryGetValue("_Glossiness", out var glVal) && float.IsFinite(glVal.X))
                {
                    return Math.Clamp(glVal.X, 0f, 1f);
                }
                if (scene.Values.TryGetValue("_Roughness", out var rgVal) && float.IsFinite(rgVal.X))
                {
                    return Math.Clamp(1f - rgVal.X, 0f, 1f);
                }
                return float.NaN;
            }

            private static bool DetectRequiresHeightFogController(ShaderPreviewScene scene, CompiledPass[] passes)
            {
                if (scene.Values.ContainsKey("AHF_FogIntensity") || scene.Values.ContainsKey("AHF_FogColorStart"))
                {
                    return false;
                }
                if (scene.ShaderName.Contains("BOXOPHOBIC/Atmospherics/Height Fog", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return FragmentDeclaresParameter(passes, "AHF_FogColorStart")
                    && FragmentDeclaresParameter(passes, "AHF_FogIntensity");
            }

            private static bool DetectUnconfiguredVolumetricFogProxy(
                ShaderPreviewScene scene,
                CompiledPass[] passes,
                bool transparent,
                ShaderPreviewCull primaryCull)
            {
                if (scene.Values.ContainsKey("_VFRTSize"))
                {
                    return false;
                }
                if (scene.ShaderName.StartsWith("VolumetricFog2/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return transparent
                    && primaryCull == ShaderPreviewCull.Front
                    && FragmentDeclaresParameter(passes, "_VFRTSize")
                    && FragmentDeclaresParameter(passes, "_RayMarchSettings");
            }

            private static bool FragmentDeclaresParameter(CompiledPass[] passes, string parameterName)
            {
                for (int i = 0; i < passes.Length; i++)
                {
                    var buffers = passes[i].Operation.Pass.Fragment.Buffers;
                    for (int b = 0; b < buffers.Length; b++)
                    {
                        var parameters = buffers[b].Parameters;
                        for (int p = 0; p < parameters.Length; p++)
                        {
                            if (string.Equals(parameters[p].Name, parameterName, StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }
                    }
                }
                return false;
            }

            public ShaderPreviewScene Scene { get; }
            public int DenseSlot { get; set; }
            public ulong ShadowRevision { get; set; }
            public int PrimaryPipelineSortId { get; }
            public ShaderPreviewCull PrimaryCull { get; }
            public bool PrimaryTwoSided { get; }
            public bool UsesStencil { get; }
            public float SmoothnessEstimate { get; }
            public CompiledPass[] Passes { get; }
            public CompiledPass? ShadowCasterPass { get; }
            public Dictionary<string, NumericsVector4>? ShadowCasterFrameValues { get; }
            public CompiledPass? ForwardAddPass { get; }
            public CompiledPass? HdrpDepthPass { get; init; }
            public CompiledPass? HdrpDecalBufferDepthPass { get; init; }
            public CompiledPass? HdrpDecalEmissivePass { get; init; }
            public CompiledPass? HdrpDistortionPass { get; init; }
            public CompiledPass? UrpDepthNormalsPass { get; init; }
            public bool UrpDepthNormalsWritesRenderingLayers { get; init; }
            public CompiledPass? UrpDecalEmissivePass { get; init; }
            public bool Transparent { get; }
            public bool IsLinear { get; }
            public bool IsDeferredGBuffer { get; }
            public bool IsHdrpMeshDecal { get; }
            public bool IsHdrpDecalProjector { get; }
            public bool IsUrpDecalProjector { get; }
            public bool IsUrpDBufferDecalProjector { get; }
            public bool IsUrpScreenSpaceDecalProjector { get; }
            public bool IsUrpEmissiveOnlyDecalProjector { get; }
            public bool UsesUrpCameraNormals { get; }
            public bool UsesUrpScreenSpaceOcclusion { get; }
            public bool UsesUrpDBuffer { get; }
            public bool IsHdrpDistortionOnly { get; }
            public bool RequiresHeightFogController { get; }
            public bool IsUnconfiguredVolumetricFogProxy { get; }
            public bool UsesHdrpAmbientOcclusion { get; }
            public Scene3DHdrpFrameSettings? HdrpDBufferSettings { get; }
            public bool RequiresHdrpDepthPrepass { get; }
            public bool CanUseSinglePassHdrpGBuffer { get; init; }
            public bool HasCameraTextures { get; }
            public CameraDepthViews DepthViews { get; }
            public bool UsesScreenSpaceShadow { get; }
            public bool UsesProbeAtlas { get; }
            public bool UsesProbeRotation { get; }
            public bool UsesDynamicPerDrawTextures { get; }
            public bool UsesPerDrawSpecCube { get; }
            public bool UsesPerDrawLightmap { get; }
            public bool UsesForwardPlusBuffers { get; }
            public bool HasAlphaTestShadowFallback { get; }
            public ShaderPreviewRenderer.GpuTexture AlphaTestShadowBaseMap { get; }
            public NumericsVector4 AlphaTestShadowUvST { get; }
            public float AlphaTestShadowCutoff { get; }
            public float AlphaTestShadowAlphaScale { get; }
            public IReadOnlySet<string> GrabTextures { get; }
            public SharedFrameValuesEntry SharedFrameValues { get; }
            public Dictionary<string, NumericsVector4> FrameValues => SharedFrameValues.Values;
            public bool HasOwnPassValues { get; }
            public List<GpuBufferHandle> OwnedConstantBuffers { get; }
            public Dictionary<string, ShaderPreviewRenderer.GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
            public long LastFrameValuesId;
            public long LastShadowFrameValuesId;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMaterialSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _materialDirectSlots[key];
                return slot >= 0;
            }
            return _materialOverflowSlots.TryGetValue(key, out slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMaterial(int key, out SceneMaterial material)
        {
            if (TryGetMaterialSlot(key, out int slot))
            {
                material = _denseMaterials[slot]!;
                return true;
            }
            material = null!;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SceneMaterial GetMaterialByKey(int key)
        {
            if ((uint)key < DirectTableLimit)
            {
                int slot = _materialDirectSlots[key];
                if (slot >= 0)
                {
                    return _denseMaterials[slot]!;
                }
            }
            else if (_materialOverflowSlots.TryGetValue(key, out int slot))
            {
                return _denseMaterials[slot]!;
            }
            throw new KeyNotFoundException($"Material key {key} was not found.");
        }

        private void SetMaterialEntry(int key, SceneMaterial material)
        {
            material.ShadowRevision = ++_shadowResourceRevision;
            if (TryGetMaterialSlot(key, out int existingSlot))
            {
                if (_denseMaterials[existingSlot] is { UsesStencil: true })
                {
                    _stencilMaterialCount = Math.Max(0, _stencilMaterialCount - 1);
                }
                if (material.UsesStencil)
                {
                    _stencilMaterialCount++;
                }
                material.DenseSlot = existingSlot;
                _denseMaterials[existingSlot] = material;
                return;
            }

            int slot = _freeMaterialSlots.Count > 0 ? _freeMaterialSlots.Pop() : _materialSlotHighWater++;
            if (slot >= _denseMaterials.Length)
            {
                Array.Resize(ref _denseMaterials, _denseMaterials.Length * 2);
            }
            material.DenseSlot = slot;
            _denseMaterials[slot] = material;
            if (material.UsesStencil)
            {
                _stencilMaterialCount++;
            }
            if ((uint)key < DirectTableLimit)
            {
                _materialDirectSlots[key] = slot;
            }
            else
            {
                _materialOverflowSlots[key] = slot;
            }
            _materialCount++;
        }

        private bool RemoveMaterialEntry(int key, out SceneMaterial previous)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _materialDirectSlots[key];
                if (slot < 0)
                {
                    previous = null!;
                    return false;
                }
                _materialDirectSlots[key] = -1;
            }
            else if (!_materialOverflowSlots.Remove(key, out slot))
            {
                previous = null!;
                return false;
            }

            previous = _denseMaterials[slot]!;
            if (previous.UsesStencil)
            {
                _stencilMaterialCount = Math.Max(0, _stencilMaterialCount - 1);
            }
            _denseMaterials[slot] = null;
            _freeMaterialSlots.Push(slot);
            _materialCount--;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMeshSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _meshDirectSlots[key];
                return slot >= 0;
            }
            return _meshOverflowSlots.TryGetValue(key, out slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMesh(int key, out SceneMesh mesh)
        {
            if (TryGetMeshSlot(key, out int slot))
            {
                mesh = _denseMeshes[slot];
                return true;
            }
            mesh = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref readonly SceneMesh GetMeshByKey(int key)
        {
            if ((uint)key < DirectTableLimit)
            {
                int slot = _meshDirectSlots[key];
                if (slot >= 0)
                {
                    return ref _denseMeshes[slot];
                }
            }
            else if (_meshOverflowSlots.TryGetValue(key, out int slot))
            {
                return ref _denseMeshes[slot];
            }
            throw new KeyNotFoundException($"Mesh key {key} was not found.");
        }

        private void SetMeshEntry(int key, in SceneMesh mesh)
        {
            var entry = mesh with { ShadowRevision = ++_shadowResourceRevision };
            if (TryGetMeshSlot(key, out int existingSlot))
            {
                _denseMeshes[existingSlot] = entry;
                _denseMeshOccupied[existingSlot] = true;
                return;
            }

            int slot = _freeMeshSlots.Count > 0 ? _freeMeshSlots.Pop() : _meshSlotHighWater++;
            if (slot >= _denseMeshes.Length)
            {
                int newLen = _denseMeshes.Length * 2;
                Array.Resize(ref _denseMeshes, newLen);
                Array.Resize(ref _denseMeshOccupied, newLen);
            }
            _denseMeshes[slot] = entry;
            _denseMeshOccupied[slot] = true;
            if ((uint)key < DirectTableLimit)
            {
                _meshDirectSlots[key] = slot;
            }
            else
            {
                _meshOverflowSlots[key] = slot;
            }
            _meshCount++;
        }

        private bool RemoveMeshEntry(int key, out SceneMesh previous)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _meshDirectSlots[key];
                if (slot < 0)
                {
                    previous = default;
                    return false;
                }
                _meshDirectSlots[key] = -1;
            }
            else if (!_meshOverflowSlots.Remove(key, out slot))
            {
                previous = default;
                return false;
            }

            previous = _denseMeshes[slot];
            _denseMeshes[slot] = default;
            _denseMeshOccupied[slot] = false;
            _freeMeshSlots.Push(slot);
            _meshCount--;
            return true;
        }

        internal int Index16MeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].IsIndex16)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal int SharedBufferMeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].SharedBuffers != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal int DistinctSharedBufferGroupCount
        {
            get
            {
                HashSet<SharedGpuMeshBuffers>? groups = null;
                for (int i = 0; i < _meshSlotHighWater; i++)
                {
                    if (_denseMeshOccupied[i] && _denseMeshes[i].SharedBuffers is { } shared)
                    {
                        groups ??= new HashSet<SharedGpuMeshBuffers>(ReferenceEqualityComparer.Instance);
                        groups.Add(shared);
                    }
                }
                return groups?.Count ?? 0;
            }
        }

        private void EnsureDefaultVertexStreamBuffer()
        {
            if (!_defaultVertexStreamBuffer.IsValid)
            {
                _defaultVertexStreamBuffer = ShaderPreviewRenderer.CreateDefaultVertexStreamBuffer(_device);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PreviewVertexLayoutKind ResolveMeshVertexLayout(in SceneMesh mesh, bool depthOrShadowPass, bool canUseSplitDepth20)
        {
            if (mesh.MonolithicVertices.IsValid)
            {
                return PreviewVertexLayoutKind.Monolithic240;
            }
            if (depthOrShadowPass && canUseSplitDepth20 && !mesh.HasUv0Zw)
            {
                return PreviewVertexLayoutKind.SplitDepth20;
            }
            return mesh.IsExtended ? PreviewVertexLayoutKind.SplitExtended240 : PreviewVertexLayoutKind.SplitCompact64;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ResolveDrawStartIndex(in SceneMesh mesh) =>
            _deviceSupportsIndexBufferOffset ? 0 : mesh.StartIndex;

        internal static bool CanPackIndices16(ReadOnlySpan<uint> indices, int vertexCount)
        {
            if (vertexCount <= 0 || vertexCount > 65535)
            {
                return false;
            }
            for (int i = 0; i < indices.Length; i++)
            {
                if (indices[i] >= 65535u)
                {
                    return false;
                }
            }
            return true;
        }

        private GpuBufferHandle CreateIndexBuffer(ReadOnlySpan<uint> indices, int vertexCount, out bool isIndex16)
        {
            if (UsesIndex16Buffers && CanPackIndices16(indices, vertexCount))
            {
                // Keep pooled scratch strictly below the 85 KB LOH threshold so large shared IBs never pin TLS pool buckets.
                const int MaxPooledIndex16Length = 32768;
                ushort[]? rented = indices.Length <= MaxPooledIndex16Length
                    ? ArrayPool<ushort>.Shared.Rent(indices.Length)
                    : null;
                var packed = rented ?? new ushort[indices.Length];
                try
                {
                    for (int i = 0; i < indices.Length; i++)
                    {
                        packed[i] = (ushort)indices[i];
                    }
                    isIndex16 = true;
                    return _device.CreateBuffer<ushort>(packed.AsSpan(0, indices.Length), PreviewBufferKind.Index16);
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<ushort>.Shared.Return(rented);
                    }
                }
            }

            isIndex16 = false;
            return _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
        }

        private void BindMeshGeometry(
            in SceneMesh mesh,
            PreviewVertexLayoutKind layout,
            PreviewPrimitiveTopology topology,
            ref PassBindState bindState)
        {
            var primaryVb = layout == PreviewVertexLayoutKind.Monolithic240 ? mesh.MonolithicVertices : mesh.Stream0;
            int indexByteOffset = _deviceSupportsIndexBufferOffset ? mesh.IndexByteOffset : 0;
            if (bindState.HasVertexBinding
                && bindState.LastVertexBuffer == primaryVb
                && bindState.LastIndexBuffer == mesh.Indices
                && bindState.LastIndexByteOffset == indexByteOffset
                && bindState.LastVertexLayout == layout
                && bindState.LastTopology == topology)
            {
                return;
            }

            if (layout == PreviewVertexLayoutKind.Monolithic240)
            {
                if (indexByteOffset == 0)
                {
                    _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                }
                else
                {
                    _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology, indexByteOffset);
                }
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
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                else if (layout == PreviewVertexLayoutKind.SplitCompact64)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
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
                    if (indexByteOffset == 0)
                    {
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        _device.SetVertexStreams(streams, mesh.Indices, indexByteOffset);
                    }
                }
                _device.SetTopology(topology);
            }

            bindState.HasVertexBinding = true;
            bindState.LastVertexBuffer = primaryVb;
            bindState.LastIndexBuffer = mesh.Indices;
            bindState.LastIndexByteOffset = indexByteOffset;
            bindState.LastVertexLayout = layout;
            bindState.LastTopology = topology;
        }

        private SceneMesh CreateSceneMesh(ShaderPreviewRenderer.Vertex[] vertices, uint[] indices, NumericsVector3 min, NumericsVector3 max)
        {
            if (UsesSplitVertexStreams)
            {
                ShaderPreviewRenderer.PackSplitStreams(vertices, out var stream0, out var stream1, out var stream2, out bool isExtended);
                bool hasUv0Zw = false;
                if (isExtended)
                {
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        var uv = vertices[i].Uv;
                        if (uv.Z != 0f || uv.W != 0f)
                        {
                            hasUv0Zw = true;
                            break;
                        }
                    }
                }
                var vb0 = _device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, PreviewBufferKind.Vertex);
                var vb1 = _device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, PreviewBufferKind.Vertex);
                var vb2 = isExtended && stream2 != null
                    ? _device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2, PreviewBufferKind.Vertex)
                    : default;
                var ib = CreateIndexBuffer(indices, stream0.Length, out bool isIndex16);
                return new SceneMesh(vb0, vb1, vb2, default, isExtended, hasUv0Zw, ib, indices.Length, min, max, StartIndex: 0, IsIndex16: isIndex16);
            }

            var monoIb = CreateIndexBuffer(indices, vertices.Length, out bool monoIsIndex16);
            return new SceneMesh(
                Stream0: default,
                Stream1: default,
                Stream2: default,
                MonolithicVertices: _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex),
                IsExtended: false,
                HasUv0Zw: false,
                Indices: monoIb,
                Count: indices.Length,
                LocalMin: min,
                LocalMax: max,
                StartIndex: 0,
                IsIndex16: monoIsIndex16);
        }

        private void ReleaseSceneMesh(in SceneMesh mesh)
        {
            if (mesh.SharedBuffers is { } shared)
            {
                if (mesh.Indices.IsValid && mesh.Indices != shared.SharedIndices)
                {
                    ReleaseBuffer(mesh.Indices);
                }
                if (shared.ReleaseRef())
                {
                    ReleaseBuffer(shared.Stream0);
                    ReleaseBuffer(shared.Stream1);
                    ReleaseBuffer(shared.Stream2);
                    ReleaseBuffer(shared.MonolithicVertices);
                    ReleaseBuffer(shared.SharedIndices);
                }
                return;
            }

            ReleaseBuffer(mesh.Stream0);
            ReleaseBuffer(mesh.Stream1);
            ReleaseBuffer(mesh.Stream2);
            ReleaseBuffer(mesh.MonolithicVertices);
            ReleaseBuffer(mesh.Indices);
        }

        public long DeviceAdapterLuid => _device is D3D11PreviewDevice d3d11 ? d3d11.AdapterLuid : 0L;

        public int MaterialCount => _materialCount;

        public int MeshCount => _meshCount;

        public int CachedTextureCount => _sharedTextures.Count + (_terrainLayers?.Values.Count(static layer => layer.Layer == 0) ?? 0);

        public int CachedPipelineCount => _pipelines.Count;

        internal int SharedPerFrameBufferCount => _sharedPerFrameBuffers.Count;

        internal int SharedPerDrawBaseCount => _sharedPerDrawBuffers.Values.Sum(static list => list.Count);

        internal int SharedShadowLayerGroupCount => _sharedShadowLayerGroups.Count;

        internal int SharedFrameValuesCacheCount => _sharedFrameValues.Count;

        internal int TotalOwnedMaterialConstantBufferCount
        {
            get
            {
                int total = 0;
                for (int s = 0; s < _materialSlotHighWater; s++)
                {
                    if (_denseMaterials[s] is { } mat)
                    {
                        total += mat.OwnedConstantBuffers.Count;
                    }
                }
                return total;
            }
        }

        public bool HasMaterial(int key) => TryGetMaterialSlot(key, out _);

        public bool HasMesh(int key) => TryGetMeshSlot(key, out _);

        internal bool UsesProbeRotation(int key) => TryGetMaterial(key, out var mat) && mat.UsesProbeRotation;

        internal bool IsMaterialTransparent(int key) => TryGetMaterial(key, out var mat) && mat.Transparent;

        private int GetDrawRenderQueue(in Scene3DShaderDraw draw)
        {
            if (draw.HeightFog != null) return draw.HeightFog.RenderQueue;
            if (draw.IsFallbackPbr)
            {
                return TryGetFallbackMaterial(draw.MaterialKey, out var fb) ? fb.RenderQueue : 3000;
            }
            return TryGetMaterial(draw.MaterialKey, out var mat) ? mat.Scene.RenderQueue : 3000;
        }

        public void AddMaterial(int key, ShaderPreviewScene scene)
        {
            ArgumentNullException.ThrowIfNull(scene);
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null
                || scene.DepthBlitSamples != 0 || scene.NoiseSettings != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                throw new NotSupportedException("the shader needs camera or post-processing inputs");
            }

            if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
                or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                or ShaderPreviewGeometry.Skybox))
            {
                throw new NotSupportedException($"the shader draws {scene.Geometry} geometry");
            }

            if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out string extractReason))
            {
                throw new NotSupportedException(extractReason);
            }

            bool isLinear = isSrp || scene.LinearColorSpace;
            // Terrain paints extra layers additively over a surface that already wrote depth.
            bool blendedSurface = draws.Any(static d => !d.IsTerrainLayerAddPass && HasColorBlending(d.Pass.State));
            bool transparent = !isDeferredGBuffer && (blendedSurface || (isSrp ? scene.RenderQueue > 2500 : grabTextures.Count > 0));
            var sharedFrameValues = GetOrCreateSharedFrameValues(isLinear, scene.CameraTextures, grabTextures);
            var frameValues = sharedFrameValues.Values;
            _probeFrameValuesScratch.Clear();
            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Count];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);
            bool usesScreenSpaceShadow = false;
            CompiledPass? hdrpDepthPass = null;
            CompiledPass? hdrpDecalBufferDepthPass = null;
            CompiledPass? hdrpDecalEmissivePass = null;
            CompiledPass? hdrpDistortionPass = null;
            CompiledPass? urpDepthNormalsPass = null;
            bool urpDepthNormalsWritesRenderingLayers = false;
            CompiledPass? urpDecalEmissivePass = null;
            CompiledPass? shadowCasterPass = null;
            Dictionary<string, NumericsVector4>? shadowCasterFrameValues = null;
            CompiledPass? forwardAddPass = null;
            PreviewTextureFormat[]? targetFormats;
            if (isDeferredGBuffer)
            {
                targetFormats = scene.HdrpSettings is { LightLayers: true } ? HdrpLightLayerFormats : SceneGBufferFormats;
            }
            else if (scene.IsHdrpDistortionOnly)
            {
                targetFormats = HdrpDistortionFormats;
            }
            else if (scene.PipelineKind == RenderPipelineKind.Urp
                && (draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalDBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalDBufferMesh", StringComparison.OrdinalIgnoreCase)))
            {
                int surfaceData = scene.UrpSettings?.DBufferSurfaceData ?? -1;
                if (surfaceData < 0)
                {
                    if (draws[0].Pass.Keywords.Contains("_DBUFFER_MRT3", StringComparer.Ordinal)) surfaceData = 2;
                    else if (draws[0].Pass.Keywords.Contains("_DBUFFER_MRT2", StringComparer.Ordinal)) surfaceData = 1;
                    else if (draws[0].Pass.State.ColorTargetBlends is { Count: >= 3 }) surfaceData = 2;
                    else if (draws[0].Pass.State.ColorTargetBlends is { Count: 2 }) surfaceData = 1;
                    else surfaceData = 0;
                }
                targetFormats = surfaceData switch
                {
                    2 => UrpDBuffer3Formats,
                    1 => UrpDBuffer2Formats,
                    _ => UrpDBuffer1Formats
                };
            }
            else if (draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                || draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase))
            {
                targetFormats = scene.HdrpSettings is { DecalBufferCount: 3 or 4 } hdrp
                    ? DecalFormats(hdrp)
                    : draws[0].Pass.State.ColorTargetBlends?.Count == 3 ? Decal3 : Decal4;
            }
            else
            {
                targetFormats = null;
            }

            try
            {
                using (_device.EnterContextScope())
                {
                    for (int drawIndex = 0; drawIndex < draws.Count; drawIndex++)
                        compiledPasses[drawIndex] = CompileCameraPass(draws[drawIndex], depthOnly: false);
                    if (scene.IsHdrpDistortionOnly)
                    {
                        hdrpDistortionPass = compiledPasses[0];
                    }
                    else if (scene.HdrpDistortionDraw is { } distortionDraw)
                    {
                        try
                        {
                            hdrpDistortionPass = CompileCameraPass(distortionDraw, depthOnly: false, targetFormatsOverride: HdrpDistortionFormats);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDistortionPass = null;
                        }
                    }
                    if (scene.HdrpDepthDraw is { } depthDraw)
                        hdrpDepthPass = CompileCameraPass(depthDraw, depthOnly: true);
                    if (scene.HdrpDecalBufferDepthDraw is { } decalDepthDraw)
                    {
                        try
                        {
                            hdrpDecalBufferDepthPass = CompileCameraPass(decalDepthDraw, depthOnly: false, targetFormatsOverride: HdrpDecalPrepassFormats, forceColorWriteMask: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDecalBufferDepthPass = null;
                        }
                    }
                    if (scene.HdrpDecalEmissiveDraw is { } decalEmissiveDraw)
                    {
                        try
                        {
                            hdrpDecalEmissivePass = CompileCameraPass(decalEmissiveDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDecalEmissivePass = null;
                        }
                    }
                    if (scene.UrpDepthNormalsDraw is { } urpDepthNormalsDraw)
                    {
                        try
                        {
                            urpDepthNormalsWritesRenderingLayers =
                                urpDepthNormalsDraw.Pass.Keywords.Contains("_WRITE_RENDERING_LAYERS", StringComparer.Ordinal)
                                || scene.UrpSettings is { DecalLayers: true };
                            var dnFormats = urpDepthNormalsWritesRenderingLayers
                                ? UrpDepthNormalsWithLayersFormats
                                : UrpDepthNormalsFormats;
                            urpDepthNormalsPass = CompileCameraPass(urpDepthNormalsDraw, depthOnly: false, targetFormatsOverride: dnFormats);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            urpDepthNormalsPass = null;
                            urpDepthNormalsWritesRenderingLayers = false;
                        }
                    }
                    if (scene.UrpDecalEmissiveDraw is { } urpDecalEmissiveDraw)
                    {
                        try
                        {
                            urpDecalEmissivePass = CompileCameraPass(urpDecalEmissiveDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            urpDecalEmissivePass = null;
                        }
                    }

                    CompiledPass CompileCameraPass(ShaderPreviewDraw draw, bool depthOnly, PreviewTextureFormat[]? targetFormatsOverride = null, bool forceColorWriteMask = false, bool clearTargetFormats = false)
                    {
                        if ((!isDeferredGBuffer && draw.Output != null) || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                            || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                            || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0)
                        {
                            throw new NotSupportedException($"pass '{draw.Pass.PassName}' needs a special preview setup");
                        }

                        if (HasUnsupportedScenePassVariant(draw.Pass, out string variantReason))
                        {
                            throw new NotSupportedException(variantReason);
                        }

                        if (!isSrp && draw.Pass.Keywords.Contains("SHADOWS_SCREEN", StringComparer.Ordinal))
                        {
                            usesScreenSpaceShadow = true;
                        }
                        else if (isSrp && draw.Pass.Keywords.Contains("_MAIN_LIGHT_SHADOWS_SCREEN", StringComparer.Ordinal))
                        {
                            usesScreenSpaceShadow = true;
                        }

                        bool isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
                        var effectiveFormats = clearTargetFormats ? null : (targetFormatsOverride != null || forceColorWriteMask ? targetFormatsOverride : targetFormats);
                        if (forceColorWriteMask && draw.Pass.State.ColorMask == 0)
                        {
                            draw = draw with { Pass = draw.Pass with { State = draw.Pass.State with { ColorMask = 15, Blend = false } } };
                        }
                        if (!depthOnly && _device is OpenGlPreviewDevice gl &&
                            draw.Pass.ShaderName == HdrpTerrainLit.ShaderName)
                            draw = PrepareTerrainLayerTextures(gl, scene, draw, grabTextures, materialTextures);
                        var gpu = depthOnly ? GetDepthPassMeta(draw.Pass) : GetPass(draw.Pass, effectiveFormats);
                        Dictionary<string, NumericsVector4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues = frameValues;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues = _probeFrameValuesScratch;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, NumericsVector4>(_probeFrameValuesScratch, StringComparer.Ordinal);
                            foreach (var (vName, vVal) in ownValues)
                            {
                                ownValuesTarget[vName] = vVal;
                            }
                            effectiveFrameValues = ownValuesTarget;
                            effectiveProbeValues = ownValuesTarget;
                        }

                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = draw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };

                        var compiledVertex = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Vertex,
                            gpu.UnusedVertexParameter,
                            gpu.VertexStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Vertex,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledFragment = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Fragment,
                            unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Pixel,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledGeometry = draw.Pass.Geometry != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Geometry, null, gpu.GeometryStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledHull = draw.Pass.Hull != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Hull, null, gpu.HullStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledDomain = draw.Pass.Domain != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Domain, null, gpu.DomainStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;

                        var mainPass = new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment,
                            compiledGeometry,
                            compiledHull,
                            compiledDomain);

                        if (!transparent
                            && !scene.IsHdrpDistortionOnly
                            && targetFormatsOverride != HdrpDistortionFormats
                            && draw.InstancedPass is { } rawInstPass
                            && !HasUnsupportedScenePassVariant(rawInstPass, out _))
                        {
                            var instPassToCompile = forceColorWriteMask && rawInstPass.State.ColorMask == 0
                                ? rawInstPass with { State = rawInstPass.State with { ColorMask = 15, Blend = false } }
                                : rawInstPass;
                            mainPass.InstancedPass = TryCompileInstancedCompanionPass(
                                scene,
                                draw,
                                instPassToCompile,
                                ownValuesTarget,
                                effectiveFrameValues,
                                effectiveProbeValues,
                                materialTextures,
                                ownedConstantBuffers,
                                isSrp,
                                isForwardBase,
                                isForwardAdd: false,
                                isLinear,
                                depthOnly,
                                effectiveFormats,
                                grabTextures,
                                PerFramePassDomain.MainCamera);
                        }

                        return mainPass;
                    }

                    // Optional real ShadowCasterDraw pass compilation (best-effort; falls back to built-in ShadowCaster if unsupported).
                    if (scene.ShadowCasterDraw is { } rawShadowDraw
                        && !HasUnsupportedScenePassVariant(rawShadowDraw.Pass, out _))
                    {
                        var shadowCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, Array.Empty<string>(), isLinear, ShadowMapSize, ShadowMapSize, 0.5f, 1000f, sceneLighting: null);
                            var scFrameValues = scene.PipelineKind == RenderPipelineKind.Hdrp
                                ? _sharedHdrpShadowCasterFrameValues
                                : _sharedShadowCasterFrameValues;
                            var shadowFrameDraw = rawShadowDraw with { Values = scFrameValues };
                            var shadowProbeDraw = rawShadowDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var shadowGpu = GetDepthPassMeta(rawShadowDraw.Pass);
                            var sv = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Vertex,
                                shadowGpu.UnusedVertexParameter, shadowGpu.VertexStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sf = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Fragment,
                                null, shadowGpu.FragmentStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sg = rawShadowDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Geometry, null, shadowGpu.GeometryStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sh = rawShadowDraw.Pass.Hull != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Hull, null, shadowGpu.HullStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sd = rawShadowDraw.Pass.Domain != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Domain, null, shadowGpu.DomainStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            shadowCasterPass = new CompiledPass(rawShadowDraw, shadowFrameDraw, null, shadowGpu, sv, sf, sg, sh, sd);
                            if (rawShadowDraw.InstancedPass is { } rawInstShadow
                                && !HasUnsupportedScenePassVariant(rawInstShadow, out _))
                            {
                                shadowCasterPass.InstancedPass = TryCompileInstancedCompanionPass(
                                    scene,
                                    rawShadowDraw,
                                    rawInstShadow,
                                    ownValuesTarget: null,
                                    scFrameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    shadowCbs,
                                    isSrp,
                                    isForwardBase: false,
                                    isForwardAdd: false,
                                    isLinear,
                                    depthOnly: true,
                                    effectiveFormats: null,
                                    grabTextures: null,
                                    PerFramePassDomain.ShadowCaster);
                            }
                            shadowCasterFrameValues = scFrameValues;
                            ownedConstantBuffers.AddRange(shadowCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            foreach (var cb in shadowCbs) ReleaseBuffer(cb);
                            shadowCasterPass = null;
                            shadowCasterFrameValues = null;
                        }
                    }

                    // Optional Built-in ForwardAddDraw pass compilation (best-effort for up to 4 nearest punctual lights).
                    if (!isSrp && scene.ForwardAddDraw is { } rawAddDraw
                        && !HasUnsupportedScenePassVariant(rawAddDraw.Pass, out _))
                    {
                        var addCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                            var addFrameDraw = rawAddDraw with { Values = frameValues };
                            var addProbeDraw = rawAddDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var addGpu = GetPass(rawAddDraw.Pass);
                            var av = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Vertex,
                                addGpu.UnusedVertexParameter, addGpu.VertexStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var af = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Fragment,
                                null, addGpu.FragmentStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var ag = rawAddDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Geometry, null, addGpu.GeometryStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ah = rawAddDraw.Pass.Hull != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Hull, null, addGpu.HullStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ad = rawAddDraw.Pass.Domain != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Domain, null, addGpu.DomainStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            forwardAddPass = new CompiledPass(rawAddDraw, addFrameDraw, null, addGpu, av, af, ag, ah, ad);
                            if (rawAddDraw.InstancedPass is { } rawInstAdd
                                && !HasUnsupportedScenePassVariant(rawInstAdd, out _))
                            {
                                forwardAddPass.InstancedPass = TryCompileInstancedCompanionPass(
                                    scene,
                                    rawAddDraw,
                                    rawInstAdd,
                                    ownValuesTarget: null,
                                    frameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    addCbs,
                                    isSrp: false,
                                    isForwardBase: false,
                                    isForwardAdd: true,
                                    isLinear,
                                    depthOnly: false,
                                    effectiveFormats: null,
                                    grabTextures: grabTextures,
                                    PerFramePassDomain.MainCamera);
                            }
                            ownedConstantBuffers.AddRange(addCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            foreach (var cb in addCbs) ReleaseBuffer(cb);
                            forwardAddPass = null;
                        }
                    }

                    if (TryGetMaterial(key, out var previousMaterial))
                    {
                        foreach (var oldCb in previousMaterial.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(oldCb);
                        }
                    }
                }
            }
            catch
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in ownedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
                throw;
            }

            // Detect cutout fallback metadata for built-in shadow caster if ShadowCasterPass is unavailable.
            bool hasAlphaTest = draws.Any(static d =>
                d.Pass.Keywords.Contains("_ALPHATEST_ON", StringComparer.Ordinal));
            ShaderPreviewRenderer.GpuTexture alphaTestTex = default;
            var alphaTestUvSt = new NumericsVector4(1f, 1f, 0f, 0f);
            float alphaTestCutoff = 0.5f;
            float alphaTestAlphaScale = 1f;
            if (hasAlphaTest)
            {
                if (materialTextures.TryGetValue("_BaseMap", out var baseMapTex))
                {
                    alphaTestTex = baseMapTex;
                    if (scene.Values.TryGetValue("_BaseMap_ST", out var st)) alphaTestUvSt = st;
                }
                else if (materialTextures.TryGetValue("_MainTex", out var mainTex))
                {
                    alphaTestTex = mainTex;
                    if (scene.Values.TryGetValue("_MainTex_ST", out var st)) alphaTestUvSt = st;
                }
                if (scene.Values.TryGetValue("_Cutoff", out var cut)) alphaTestCutoff = Math.Clamp(cut.X, 0f, 1f);
                if (scene.Values.TryGetValue("_BaseColor", out var bc) && bc.W > 0f) alphaTestAlphaScale = bc.W;
                else if (scene.Values.TryGetValue("_Color", out var c) && c.W > 0f) alphaTestAlphaScale = c.W;
            }

            var strippedScene = StripUploadedTexturePixels(scene);
            bool requiresHdrpDepthPrepass = strippedScene.PipelineKind == RenderPipelineKind.Hdrp
                && compiledPasses.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
            var material = new SceneMaterial(
                strippedScene,
                compiledPasses,
                shadowCasterPass,
                shadowCasterFrameValues,
                forwardAddPass,
                transparent,
                isLinear,
                isDeferredGBuffer,
                usesScreenSpaceShadow,
                hasAlphaTest,
                alphaTestTex,
                alphaTestUvSt,
                alphaTestCutoff,
                alphaTestAlphaScale,
                grabTextures,
                sharedFrameValues,
                ownedConstantBuffers)
            {
                HdrpDepthPass = hdrpDepthPass,
                HdrpDecalBufferDepthPass = hdrpDecalBufferDepthPass,
                HdrpDecalEmissivePass = hdrpDecalEmissivePass,
                HdrpDistortionPass = hdrpDistortionPass,
                UrpDepthNormalsPass = urpDepthNormalsPass,
                UrpDepthNormalsWritesRenderingLayers = urpDepthNormalsWritesRenderingLayers,
                UrpDecalEmissivePass = urpDecalEmissivePass,
                CanUseSinglePassHdrpGBuffer = ComputeCanUseSinglePassHdrpGBuffer(
                    isDeferredGBuffer,
                    requiresHdrpDepthPrepass,
                    compiledPasses,
                    hdrpDepthPass)
            };
            foreach (var kv in materialTextures)
            {
                material.Textures.Add(kv.Key, kv.Value);
            }

            SetMaterialEntry(key, material);
            _linearMaterials |= isLinear;
        }

        private static bool ComputeCanUseSinglePassHdrpGBuffer(
            bool isDeferredGBuffer,
            bool requiresHdrpDepthPrepass,
            CompiledPass[] passes,
            CompiledPass? hdrpDepthPass)
        {
            if (!isDeferredGBuffer || !requiresHdrpDepthPrepass || hdrpDepthPass == null || passes.Length != 1)
            {
                return false;
            }

            var gbufPass = passes[0].Operation.Pass;
            var depthPass = hdrpDepthPass.Operation.Pass;
            var gbufState = gbufPass.State;
            var depthState = depthPass.State;

            if (!gbufState.ZWrite
                || !depthState.ZWrite
                || depthState.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less)
                || gbufState.Cull != depthState.Cull
                || gbufState.ZClip != depthState.ZClip
                || gbufState.OffsetFactor != depthState.OffsetFactor
                || gbufState.OffsetUnits != depthState.OffsetUnits
                || gbufState.AlphaToMask != depthState.AlphaToMask)
            {
                return false;
            }

            // If DepthOnly performs fragment discard, custom depth output, or UAV writes,
            // GBuffer must also perform fragment discard/depth logic to match the authored depth mask.
            if (ShaderPreviewRenderer.NeedsFragmentInDepthPass(depthPass.Fragment.Bytecode)
                && !ShaderPreviewRenderer.NeedsFragmentInDepthPass(gbufPass.Fragment.Bytecode))
            {
                return false;
            }

            if (passes[0].InstancedPass is { } instGbuf && hdrpDepthPass.InstancedPass is { } instDepth
                && ShaderPreviewRenderer.NeedsFragmentInDepthPass(instDepth.Operation.Pass.Fragment.Bytecode)
                && !ShaderPreviewRenderer.NeedsFragmentInDepthPass(instGbuf.Operation.Pass.Fragment.Bytecode))
            {
                return false;
            }

            return true;
        }

        public void RemoveMaterial(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RemoveMaterialEntry(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in previous.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
                InvalidateGpuOcclusionHistory();
            }
        }

        public void AddMesh(int key, float[] interleavedRightHanded, int[] indicesRightHanded)
        {
            ArgumentNullException.ThrowIfNull(interleavedRightHanded);
            ArgumentNullException.ThrowIfNull(indicesRightHanded);
            ObjectDisposedException.ThrowIf(_disposed, this);

            int vertexCount = interleavedRightHanded.Length / 8;
            var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * 8;
                vertices[v] = new ShaderPreviewRenderer.Vertex(
                    new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                    new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                    new NumericsVector4(1f, 0f, 0f, 1f),
                    NumericsVector4.One,
                    new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }

            var indices = ConvertSceneIndices(indicesRightHanded);
            SynthesizeUvSpaceTangents(vertices, indices);
            AddMesh(key, vertices, indices);
        }

        public void AddMesh(int key, ShaderPreviewRenderer.Vertex[] vertices, uint[] indices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (vertices.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }

            var min = new NumericsVector3(float.PositiveInfinity);
            var max = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i].Position;
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                {
                    var v = new NumericsVector3(p.X, p.Y, p.Z);
                    min = NumericsVector3.Min(min, v);
                    max = NumericsVector3.Max(max, v);
                }
            }
            if (!float.IsFinite(min.X) || !float.IsFinite(max.X))
            {
                min = new NumericsVector3(-0.5f);
                max = new NumericsVector3(0.5f);
            }

            using (_device.EnterContextScope())
            {
                var mesh = CreateSceneMesh(vertices, indices, min, max);
                bool replacing = TryGetMesh(key, out var previous);
                SetMeshEntry(key, in mesh);
                if (replacing)
                {
                    ReleaseSceneMesh(in previous);
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        public void AddPrepackedMesh(
            int key,
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] indices,
            NumericsVector3 localMin,
            NumericsVector3 localMax)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(indices);
            if (stream0.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            if (stream2 != null && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            if (!float.IsFinite(localMin.X) || !float.IsFinite(localMin.Y) || !float.IsFinite(localMin.Z)
                || !float.IsFinite(localMax.X) || !float.IsFinite(localMax.Y) || !float.IsFinite(localMax.Z))
            {
                localMin = new NumericsVector3(float.PositiveInfinity);
                localMax = new NumericsVector3(float.NegativeInfinity);
                for (int i = 0; i < stream0.Length; i++)
                {
                    var p = stream0[i].Position;
                    if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                    {
                        localMin = NumericsVector3.Min(localMin, p);
                        localMax = NumericsVector3.Max(localMax, p);
                    }
                }
                if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
                {
                    localMin = new NumericsVector3(-0.5f);
                    localMax = new NumericsVector3(0.5f);
                }
            }

            using (_device.EnterContextScope())
            {
                SceneMesh mesh;
                if (UsesSplitVertexStreams)
                {
                    bool isExtended = stream2 != null;
                    bool hasUv0Zw = false;
                    if (isExtended)
                    {
                        for (int i = 0; i < stream2!.Length; i++)
                        {
                            var uv = stream2[i].Uv0Ext;
                            if (uv.Z != 0f || uv.W != 0f)
                            {
                                hasUv0Zw = true;
                                break;
                            }
                        }
                    }
                    var vb0 = _device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, PreviewBufferKind.Vertex);
                    var vb1 = _device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, PreviewBufferKind.Vertex);
                    var vb2 = isExtended
                        ? _device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2!, PreviewBufferKind.Vertex)
                        : default;
                    var ib = CreateIndexBuffer(indices, stream0.Length, out bool isIndex16);
                    mesh = new SceneMesh(vb0, vb1, vb2, default, isExtended, hasUv0Zw, ib, indices.Length, localMin, localMax, StartIndex: 0, IsIndex16: isIndex16);
                }
                else
                {
                    var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                    mesh = CreateSceneMesh(vertices, indices, localMin, localMax);
                }

                bool replacing = TryGetMesh(key, out var previous);
                SetMeshEntry(key, in mesh);
                if (replacing)
                {
                    ReleaseSceneMesh(in previous);
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        public void AddSharedVertexMeshSlices(
            ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
            ShaderPreviewRenderer.ShadingVertex[] stream1,
            ShaderPreviewRenderer.ExtendedVertex[]? stream2,
            uint[] combinedIndices,
            IReadOnlyList<SharedMeshSliceDesc> slices)
        {
            ArgumentNullException.ThrowIfNull(stream0);
            ArgumentNullException.ThrowIfNull(stream1);
            ArgumentNullException.ThrowIfNull(combinedIndices);
            AddSharedVertexMeshSlices(
                stream0.AsSpan(),
                stream1.AsSpan(),
                stream2 != null ? stream2.AsSpan() : ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex>.Empty,
                combinedIndices.AsSpan(),
                slices);
        }

        internal void AddSharedVertexMeshSlices(
            ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> stream0,
            ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> stream1,
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> stream2,
            ReadOnlySpan<uint> combinedIndices,
            IReadOnlyList<SharedMeshSliceDesc> slices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(slices);
            if (stream0.Length == 0 || combinedIndices.Length < 3 || slices.Count == 0)
            {
                throw new InvalidDataException("The shared scene mesh has no triangles.");
            }
            if (stream1.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 1 vertex count must match stream 0 vertex count.", nameof(stream1));
            }
            bool hasStream2 = !stream2.IsEmpty;
            if (hasStream2 && stream2.Length != stream0.Length)
            {
                throw new ArgumentException("Stream 2 vertex count must match stream 0 vertex count.", nameof(stream2));
            }

            for (int i = 0; i < slices.Count; i++)
            {
                var s = slices[i];
                if (s.StartIndex < 0 || s.IndexCount < 3 || (long)s.StartIndex + s.IndexCount > combinedIndices.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(slices),
                        $"Slice {i} range [{s.StartIndex}, {s.StartIndex + s.IndexCount}) is outside combined index buffer length {combinedIndices.Length}.");
                }
            }

            using (_device.EnterContextScope())
            {
                GpuBufferHandle vb0 = default;
                GpuBufferHandle vb1 = default;
                GpuBufferHandle vb2 = default;
                GpuBufferHandle monolithicVb = default;
                bool isExtended = false;
                bool hasUv0Zw = false;

                if (UsesSplitVertexStreams)
                {
                    isExtended = hasStream2;
                    if (isExtended)
                    {
                        for (int i = 0; i < stream2.Length; i++)
                        {
                            var uv = stream2[i].Uv0Ext;
                            if (uv.Z != 0f || uv.W != 0f)
                            {
                                hasUv0Zw = true;
                                break;
                            }
                        }
                    }
                    vb0 = _device.CreateBuffer<ShaderPreviewRenderer.PositionUv0Vertex>(stream0, PreviewBufferKind.Vertex);
                    vb1 = _device.CreateBuffer<ShaderPreviewRenderer.ShadingVertex>(stream1, PreviewBufferKind.Vertex);
                    vb2 = isExtended
                        ? _device.CreateBuffer<ShaderPreviewRenderer.ExtendedVertex>(stream2, PreviewBufferKind.Vertex)
                        : default;
                }
                else
                {
                    var vertices = UnpackSplitStreamsToMonolithic(stream0, stream1, stream2);
                    monolithicVb = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex);
                }

                bool canShareIndexBuffer = _deviceSupportsIndexBufferOffset || !_deviceSupportsIndirectDrawing;
                GpuBufferHandle sharedIb = default;
                bool sharedIsIndex16 = false;
                if (canShareIndexBuffer)
                {
                    sharedIb = CreateIndexBuffer(combinedIndices, stream0.Length, out sharedIsIndex16);
                }

                var sharedGroup = new SharedGpuMeshBuffers(vb0, vb1, vb2, monolithicVb, sharedIb, initialRefCount: slices.Count);

                for (int i = 0; i < slices.Count; i++)
                {
                    var slice = slices[i];
                    var localMin = slice.LocalMin;
                    var localMax = slice.LocalMax;
                    if (!float.IsFinite(localMin.X) || !float.IsFinite(localMin.Y) || !float.IsFinite(localMin.Z)
                        || !float.IsFinite(localMax.X) || !float.IsFinite(localMax.Y) || !float.IsFinite(localMax.Z))
                    {
                        localMin = new NumericsVector3(float.PositiveInfinity);
                        localMax = new NumericsVector3(float.NegativeInfinity);
                        int end = slice.StartIndex + slice.IndexCount;
                        for (int idx = slice.StartIndex; idx < end; idx++)
                        {
                            uint vi = combinedIndices[idx];
                            if (vi < (uint)stream0.Length)
                            {
                                var p = stream0[(int)vi].Position;
                                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                                {
                                    localMin = NumericsVector3.Min(localMin, p);
                                    localMax = NumericsVector3.Max(localMax, p);
                                }
                            }
                        }
                        if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
                        {
                            localMin = new NumericsVector3(-0.5f);
                            localMax = new NumericsVector3(0.5f);
                        }
                    }

                    GpuBufferHandle sliceIb;
                    int sliceStart;
                    bool sliceIsIndex16;
                    if (canShareIndexBuffer)
                    {
                        sliceIb = sharedIb;
                        sliceStart = slice.StartIndex;
                        sliceIsIndex16 = sharedIsIndex16;
                    }
                    else
                    {
                        sliceIb = CreateIndexBuffer(combinedIndices.Slice(slice.StartIndex, slice.IndexCount), stream0.Length, out sliceIsIndex16);
                        sliceStart = 0;
                    }

                    var mesh = new SceneMesh(
                        Stream0: vb0,
                        Stream1: vb1,
                        Stream2: vb2,
                        MonolithicVertices: monolithicVb,
                        IsExtended: isExtended,
                        HasUv0Zw: hasUv0Zw,
                        Indices: sliceIb,
                        Count: slice.IndexCount,
                        LocalMin: localMin,
                        LocalMax: localMax,
                        StartIndex: sliceStart,
                        IsIndex16: sliceIsIndex16,
                        SharedBuffers: sharedGroup);

                    bool replacing = TryGetMesh(slice.MeshKey, out var previous);
                    SetMeshEntry(slice.MeshKey, in mesh);
                    if (replacing)
                    {
                        ReleaseSceneMesh(in previous);
                    }
                }
            }
            InvalidateGpuOcclusionHistory();
        }

        private static ShaderPreviewRenderer.Vertex[] UnpackSplitStreamsToMonolithic(
            ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> stream0,
            ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> stream1,
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> stream2)
        {
            const float inv255 = 1f / 255f;
            bool hasStream2 = !stream2.IsEmpty;
            var vertices = new ShaderPreviewRenderer.Vertex[stream0.Length];
            for (int i = 0; i < stream0.Length; i++)
            {
                ref readonly var s0 = ref stream0[i];
                ref readonly var s1 = ref stream1[i];
                if (hasStream2)
                {
                    ref readonly var s2 = ref stream2[i];
                    var bi = s2.BoneIndices;
                    var blendIndicesBits = new NumericsVector4(
                        BitConverter.UInt32BitsToSingle(bi.X),
                        BitConverter.UInt32BitsToSingle(bi.Y),
                        BitConverter.UInt32BitsToSingle(bi.Z),
                        BitConverter.UInt32BitsToSingle(bi.W));
                    var blendIndicesFloat = new NumericsVector4(bi.X, bi.Y, bi.Z, bi.W);
                    vertices[i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(s0.Position, 1f),
                        new NumericsVector4(s1.Normal, 0f),
                        s1.Tangent,
                        s2.ColorHdr,
                        s2.Uv0Ext,
                        s2.Uv1Ext,
                        s2.Uv2,
                        s2.Uv3,
                        s2.Uv4,
                        s2.Uv5,
                        s2.Uv6,
                        s2.Uv7,
                        s2.BoneWeights,
                        blendIndicesBits,
                        blendIndicesFloat);
                }
                else
                {
                    uint rgba = s1.ColorRgba8;
                    var color = new NumericsVector4(
                        (rgba & 0xFFu) * inv255,
                        ((rgba >> 8) & 0xFFu) * inv255,
                        ((rgba >> 16) & 0xFFu) * inv255,
                        ((rgba >> 24) & 0xFFu) * inv255);
                    vertices[i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(s0.Position, 1f),
                        new NumericsVector4(s1.Normal, 0f),
                        s1.Tangent,
                        color,
                        new NumericsVector4(s0.Uv0.X, s0.Uv0.Y, 0f, 0f),
                        new NumericsVector4(s1.Uv1.X, s1.Uv1.Y, 0f, 0f),
                        BlendWeights: NumericsVector4.UnitX);
                }
            }
            return vertices;
        }

        public void RemoveMesh(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RemoveMeshEntry(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseSceneMesh(in previous);
                }
                InvalidateGpuOcclusionHistory();
            }
        }

        private GpuGraphicsPipelineHandle GetOpaquePipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            if (frontCounterClockwise && vertexLayout == gpu.DefaultVertexLayout && gpu.Pipeline.IsValid)
            {
                return gpu.Pipeline;
            }

            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_opaquePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _opaquePipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetSinglePassHdrpGBufferPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_singlePassHdrpGBufferPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var singlePassState = pass.State with
            {
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, singlePassState, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _singlePassHdrpGBufferPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetTransparentPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_transparentPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var adjusted = AdjustTransparentOverlayBlend(pass.State);
            var pipeline = frontCounterClockwise && vertexLayout == gpu.DefaultVertexLayout && adjusted == pass.State && gpu.Pipeline.IsValid
                ? gpu.Pipeline
                : GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, adjusted, gpu.VertexAttributes,
                    depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                    geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                    targetFormats: gpu.ColorTargetFormats,
                    vertexLayout: vertexLayout);
            _transparentPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetForwardAddPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_forwardAddPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = pass.State with
            {
                ZWrite = false,
                ZTest = ShaderPreviewDepth.LEqual,
                Blend = true,
                Source = HasColorBlending(pass.State) ? pass.State.Source : ShaderPreviewBlend.One,
                Destination = HasColorBlending(pass.State) ? pass.State.Destination : ShaderPreviewBlend.One,
                Operation = ShaderPreviewBlendOp.Add
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, state, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            _forwardAddPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetDepthOnlyPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_depthOnlyPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var depthState = new ShaderPreviewState
            {
                Cull = pass.State.Cull,
                ZWrite = true,
                ZTest = ShaderPreviewDepth.LEqual,
                ZClip = pass.State.ZClip,
                OffsetFactor = pass.State.OffsetFactor,
                OffsetUnits = pass.State.OffsetUnits
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, fragment: null, depthState, gpu.VertexAttributes,
                depthOnly: true, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            _depthOnlyPipelines.Add(key, pipeline);
            return pipeline;
        }

        public ShaderPreviewTexture? TryGetUploadedTextureStub(
            string assetCacheKey,
            bool srgb,
            ShaderPreviewTextureDimension? dimension)
        {
            if (_disposed || string.IsNullOrEmpty(assetCacheKey))
            {
                return null;
            }

            if (dimension.HasValue)
            {
                if (_residentTextureStubs.TryGetValue((assetCacheKey, srgb, dimension.Value), out var stub) && !_disposed)
                {
                    return stub;
                }
                return null;
            }

            for (int i = 0; i < ResidentStubProbeDimensions.Length; i++)
            {
                if (_residentTextureStubs.TryGetValue((assetCacheKey, srgb, ResidentStubProbeDimensions[i]), out var stub) && !_disposed)
                {
                    return stub;
                }
            }

            return null;
        }

        private static ShaderPreviewScene StripUploadedTexturePixels(ShaderPreviewScene scene)
        {
            if (scene.Textures.Count == 0)
            {
                return scene;
            }

            bool anyPixels = false;
            foreach (var tex in scene.Textures.Values)
            {
                if (tex.Pixels.Length > 0)
                {
                    anyPixels = true;
                    break;
                }
            }
            if (!anyPixels)
            {
                return scene;
            }

            var stripped = new Dictionary<string, ShaderPreviewTexture>(scene.Textures.Count, StringComparer.Ordinal);
            foreach (var (name, tex) in scene.Textures)
            {
                stripped[name] = tex.Pixels.Length > 0 ? tex.ToGpuResidentStub() : tex;
            }
            return scene with { Textures = stripped };
        }

        private Dictionary<SharedTextureKey, (ShaderPreviewRenderer.GpuTexture Array, int Layer)>? _terrainLayers;

        private ShaderPreviewDraw PrepareTerrainLayerTextures(OpenGlPreviewDevice gl, ShaderPreviewScene scene,
            ShaderPreviewDraw draw, HashSet<string> grabTextures, Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures)
        {
            if (!gl.ContextCapabilities.SupportsGl43 || !draw.Pass.Fragment.Bytecode.AsSpan().StartsWith("DXBC"u8))
                return HdrpTerrainLit.ShareLayerTextures(draw, scene.Textures);

            var candidates = HdrpTerrainLit.GetArrayCandidates(draw, scene, grabTextures);
            var groups = candidates
                .Where(map => !materialTextures.ContainsKey(map.Name) && gl.CanUploadLayerArray(map.Texture))
                .Select(map => (Map: map, Key: SharedTextureKey.Create(map.Texture)))
                .GroupBy(entry => (entry.Map.Family, entry.Map.Sampler, Layout: entry.Key with { AssetCacheKey = null }));
            Dictionary<int, (int Source, int Layer)>? slots = null;
            foreach (var group in groups)
            {
                var pending = group.Where(entry => entry.Map.Texture.Pixels.Length > 0
                        && !_sharedTextures.ContainsKey(entry.Key) && _terrainLayers?.ContainsKey(entry.Key) != true)
                    .DistinctBy(entry => entry.Key).ToArray();
                if (pending.Length > 1)
                {
                    var layers = pending.Select(entry => entry.Map.Texture).ToArray();
                    var array = CreateTerrainTexture(gl, layers[0], gl.UploadLayerArray(layers));
                    _terrainLayers ??= new();
                    for (int i = 0; i < layers.Length; i++)
                    {
                        var texture = layers[i];
                        _terrainLayers.Add(pending[i].Key, (array, i));
                        _residentTextureStubs.TryAdd((texture.AssetCacheKey!, texture.Srgb, texture.Dimension),
                            texture.ToGpuResidentStub());
                    }
                }

                if (_terrainLayers == null) continue;
                var sources = new Dictionary<GpuTextureHandle, int>();
                foreach (var (map, key) in group)
                {
                    if (!_terrainLayers.TryGetValue(key, out var layer)) continue;
                    sources.TryAdd(layer.Array.Image, map.Slot);
                    (slots ??= []).Add(map.Slot, (sources[layer.Array.Image], layer.Layer));
                    materialTextures[map.Name] = layer.Array;
                }
            }
            return HdrpTerrainLit.ShareLayerTextures(draw, scene.Textures, slots);
        }

        private static ShaderPreviewRenderer.GpuTexture CreateTerrainTexture(OpenGlPreviewDevice gl,
            ShaderPreviewTexture texture, GpuTextureHandle image)
        {
            try
            {
                return new(image, gl.CreateSampler(new PreviewSamplerDesc(texture.Filter, texture.Wrap,
                    texture.Anisotropy, texture.MipBias, WrapV: texture.WrapV, WrapW: texture.WrapW)));
            }
            catch
            {
                gl.DestroyTexture(image);
                throw;
            }
        }

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(
            ShaderPreviewTexture texture,
            string name,
            bool generateMips = false,
            bool retainReferenceCache = true)
        {
            bool effectiveGenMips = generateMips
                && texture.Dimension == ShaderPreviewTextureDimension.Texture2D
                && texture.MipCount == 1
                && !texture.BlockCompressed
                && texture.Width > 1
                && texture.Height > 1;
            UploadedTextureRefEntry? refEntry = null;
            if (retainReferenceCache && _texturesByReference.TryGetValue(texture, out refEntry))
            {
                if (effectiveGenMips && refEntry.HasGenerateMips)
                {
                    return refEntry.GenerateMips;
                }
                if (!effectiveGenMips && refEntry.HasDirect)
                {
                    return refEntry.Direct;
                }
            }

            var key = SharedTextureKey.Create(texture, effectiveGenMips);
            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                if (_terrainLayers != null && _terrainLayers.TryGetValue(key, out var layer))
                {
                    var gl = (OpenGlPreviewDevice)_device;
                    gpu = CreateTerrainTexture(gl, texture, gl.CreateLayerView(layer.Array.Image, layer.Layer));
                }
                else if (texture.IsGpuResidentStub)
                {
                    throw new InvalidOperationException(
                        $"GPU-resident texture stub '{texture.AssetCacheKey}' ('{name}') was not found in the active renderer's shared texture cache.");
                }
                else
                {
                    gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, name, mutable: false, generateMips: effectiveGenMips);
                }
                _sharedTextures.Add(key, gpu);
            }

            if (!generateMips
                && !effectiveGenMips
                && retainReferenceCache
                && !string.IsNullOrEmpty(texture.AssetCacheKey)
                && !_disposed)
            {
                var stubKey = (texture.AssetCacheKey, texture.Srgb, texture.Dimension);
                if (!_residentTextureStubs.ContainsKey(stubKey))
                {
                    _residentTextureStubs.TryAdd(stubKey, texture.ToGpuResidentStub());
                }
            }

            if (retainReferenceCache)
            {
                refEntry ??= _texturesByReference.GetOrCreateValue(texture);
                if (effectiveGenMips)
                {
                    refEntry.GenerateMips = gpu;
                    refEntry.HasGenerateMips = true;
                }
                else
                {
                    refEntry.Direct = gpu;
                    refEntry.HasDirect = true;
                }
            }
            return gpu;
        }

        private GpuBufferHandle GetOrCreateNamedStructuredBuffer(string name, ShaderPreviewStructuredBufferData data, int declaredStride)
        {
            int stride = declaredStride > 0 ? declaredStride : Math.Max(4, data.Stride);
            string key = $"{name}@{stride}";
            if (!_namedStructuredBuffers.TryGetValue(key, out var handle))
            {
                byte[] payload = data.Data;
                if (payload.Length == 0 || payload.Length % stride != 0)
                {
                    int alignedBytes = Math.Max(stride, ((payload.Length + stride - 1) / stride) * stride);
                    var padded = new byte[alignedBytes];
                    payload.AsSpan(0, Math.Min(payload.Length, alignedBytes)).CopyTo(padded);
                    payload = padded;
                }
                handle = _device.CreateBuffer(payload, PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: stride);
                _namedStructuredBuffers.Add(key, handle);
            }
            return handle;
        }

        private GpuBufferHandle GetOrCreateDefaultStructuredBuffer(int stride)
        {
            int normalizedStride = Math.Max(4, (stride + 3) & ~3);
            if (!_defaultStructuredBuffers.TryGetValue(normalizedStride, out var handle))
            {
                handle = _device.CreateBuffer(new byte[checked(64 * normalizedStride)], PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: normalizedStride);
                _defaultStructuredBuffers.Add(normalizedStride, handle);
            }
            return handle;
        }

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass, PreviewTextureFormat[]? targetFormats = null)
        {
            var defaultLayout = UsesSplitVertexStreams
                ? PreviewVertexLayoutKind.SplitCompact64
                : PreviewVertexLayoutKind.Monolithic240;
            if (_passes.TryGetValue(pass, out var gpu) && gpu.ColorTargetFormats == targetFormats && gpu.Pipeline.IsValid && gpu.DefaultVertexLayout == defaultLayout)
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                pass.State,
                attributes,
                depthOnly: false,
                frontCounterClockwise: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: targetFormats,
                vertexLayout: defaultLayout);
            if (!_pipelineSortIds.TryGetValue(pipeline.Id, out int sortId))
            {
                sortId = _nextPipelineSortId++;
                _pipelineSortIds.Add(pipeline.Id, sortId);
            }
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                pipeline,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                targetFormats,
                CanUseSplitDepth20: ShaderPreviewRenderer.CanUseSplitDepth20(attributes),
                DefaultVertexLayout: defaultLayout,
                PipelineSortId: sortId);
            _passes[pass] = gpu;
            return gpu;
        }

        private SceneGpuPass GetDepthPassMeta(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                default,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                CanUseSplitDepth20: ShaderPreviewRenderer.CanUseSplitDepth20(attributes));
            _passes.Add(pass, gpu);
            return gpu;
        }

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipeline(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewState state,
            PreviewVertexAttribute[] attributes,
            bool depthOnly,
            bool frontCounterClockwise = true,
            bool keepFragmentForDepthOnly = false,
            ShaderPreviewStage? geometry = null,
            ShaderPreviewStage? hull = null,
            ShaderPreviewStage? domain = null,
            PreviewTextureFormat[]? targetFormats = null,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var reversedState = AdaptStateForReversedZ(state);
            bool includeFragment = !depthOnly || (keepFragmentForDepthOnly && fragment != null);
            var key = new PipelineCacheKey(
                reversedState,
                BytecodeDigest.Compute(vertex.Bytecode),
                includeFragment ? BytecodeDigest.Compute(fragment?.Bytecode) : default,
                BytecodeDigest.Compute(geometry?.Bytecode),
                BytecodeDigest.Compute(hull?.Bytecode),
                BytecodeDigest.Compute(domain?.Bytecode),
                depthOnly,
                frontCounterClockwise,
                targetFormats,
                includeFragment ? fragment?.SharedTextures : null,
                vertexLayout);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: includeFragment ? fragment : null,
                State: reversedState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                Geometry: geometry,
                Hull: hull,
                Domain: domain,
                DepthOnly: depthOnly,
                ColorTargetCount: depthOnly ? 0 : targetFormats?.Length ?? 1,
                ColorTargetFormats: targetFormats,
                ColorTargetBlends: depthOnly ? null : state.ColorTargetBlends,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }

        private readonly GpuTextureHandle[] _gbufferExtraTargets = new GpuTextureHandle[2];
        private GpuGraphicsPipelineHandle _urpGbufferResolvePipeline;
        private GpuBufferHandle _urpGbufferResolveCb;
        private GpuSamplerHandle _urpGbufferResolveSampler;
        private bool _urpGbufferResolveInitialized;
        private readonly List<Scene3DShaderDraw> _urpDeferredBatchScratch = new();

        private void EnsureGBufferTargets(int width, int height, bool lightLayers)
        {
            if (_gbuffer0.IsValid && _gbufferWidth == width && _gbufferHeight == height)
            {
                if (lightLayers && !_hdrpLightLayerTarget.IsValid) AllocateLightLayerTarget(width, height);
                return;
            }

            ReleaseGBufferTargets();
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource;
            _gbuffer0 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[0], usage));
            _gbuffer1 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[1], usage));
            _gbuffer2 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[2], usage));
            _gbuffer3 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[3], usage));
            _gbufferExtraTargets[0] = _gbuffer2;
            _gbufferExtraTargets[1] = _gbuffer3;
            if (lightLayers) AllocateLightLayerTarget(width, height);
            _gbufferWidth = width;
            _gbufferHeight = height;
        }

        private void ReleaseGBufferTargets()
        {
            ReleaseTexture(_gbuffer0);
            ReleaseTexture(_gbuffer1);
            ReleaseTexture(_gbuffer2);
            ReleaseTexture(_gbuffer3);
            ReleaseTexture(_hdrpLightLayerTarget);
            _hdrpLightLayerTarget = default;
            _gbuffer0 = default;
            _gbuffer1 = default;
            _gbuffer2 = default;
            _gbuffer3 = default;
            _gbufferExtraTargets[0] = default;
            _gbufferExtraTargets[1] = default;
            _gbufferWidth = 0;
            _gbufferHeight = 0;
        }

        private void EnsureSceneDeferredResolveResources()
        {
            if (_gbufferResolveInitialized)
            {
                return;
            }

            _gbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(SceneDeferredResolvePsBytecode.Value));
            _gbufferResolveCb = _device.CreateBuffer<NumericsVector4>([default, default, default], PreviewBufferKind.Constant, mutable: true);
            _gbufferResolveSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            _gbufferResolveInitialized = true;
        }

        private void EnsureUrpDeferredResolveResources()
        {
            if (_urpGbufferResolveInitialized)
            {
                return;
            }

            _urpGbufferResolvePipeline = CreateDeferredResolvePipeline(UrpDeferredLighting.SceneFragment.Value);
            _urpGbufferResolveCb = _device.CreateBuffer<NumericsVector4>(
                stackalloc NumericsVector4[UrpDeferredLighting.SceneConstantVectorCount],
                PreviewBufferKind.Constant,
                mutable: true);
            _urpGbufferResolveSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            _urpGbufferResolveInitialized = true;
        }

        private GpuGraphicsPipelineHandle CreateDeferredResolvePipeline(ShaderPreviewStage fragment) =>
            _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: fragment,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

        private bool NeedsD3D11DepthStencil() =>
            _device.BackendKind == ShaderPreviewBackendKind.Direct3D11 && _stencilMaterialCount > 0;

        private void EnsureTargets(int width, int height, bool unifiedMode)
        {
            bool effectiveLinear = unifiedMode || _linearMaterials;
            bool needStencil = NeedsD3D11DepthStencil();
            if (width == _targetWidth && height == _targetHeight && _linearTargets == effectiveLinear
                && _targetsUnified == unifiedMode && _depthTargetHasStencil == needStencil && _target.IsValid)
            {
                EnsureDecalTargets();
                return;
            }

            foreach (var texture in _targetTextures)
            {
                ReleaseTexture(texture);
            }
            foreach (var sampler in _targetSamplers)
            {
                ReleaseSampler(sampler);
            }

            _targetTextures.Clear();
            _depthArrayCopy = default;
            _decalTargets.Clear();
            _targetSamplers.Clear();
            InvalidateGpuOcclusionHistory();
            _targetWidth = width;
            _targetHeight = height;
            _linearTargets = effectiveLinear;
            _targetsUnified = unifiedMode;
            _depthTargetHasStencil = needStencil;

            bool isD3D11 = _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            bool useHdrTarget = unifiedMode || (_linearTargets && isD3D11);
            var colorFormat = useHdrTarget ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm;
            bool colorSrgb = _linearTargets && !useHdrTarget;

            var colorUsage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource
                | (unifiedMode ? PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination : PreviewTextureUsage.None);

            _target = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: colorUsage,
                Srgb: colorSrgb)));
            _depthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource,
                IncludeStencil: needStencil)));

            if (!unifiedMode)
            {
                _transparentDepthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)));
            }
            else
            {
                _transparentDepthTexture = default;
            }

            var opaque = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: unifiedMode ? colorUsage : PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                Srgb: colorSrgb)));
            _opaqueCopy = new ShaderPreviewRenderer.GpuTexture(opaque, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(1, 1, 1, 0))));

            var depthCopy = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                IncludeStencil: needStencil)));
            _depthCopy = new ShaderPreviewRenderer.GpuTexture(depthCopy, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(0, 1, 1, 0))));
            EnsureDecalTargets();

            GpuTextureHandle TrackTexture(GpuTextureHandle handle)
            {
                _targetTextures.Add(handle);
                return handle;
            }

            GpuSamplerHandle TrackSampler(GpuSamplerHandle handle)
            {
                _targetSamplers.Add(handle);
                return handle;
            }
        }

        private void EnsureDecalTargets()
        {
            // URP loads its DBuffer at integer screen coordinates. Untouched pixels retain
            // the render pass clear values, even when the frame contains no decal draws.
            int maxUrpDBufferCount = 0;
            foreach (var kind in _decalInputs)
            {
                if (kind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                {
                    int required = (int)kind - (int)DynamicTextureKind.UrpDBuffer0 + 1;
                    if (required > maxUrpDBufferCount)
                    {
                        maxUrpDBufferCount = required;
                    }
                    continue;
                }
                if (_decalTargets.ContainsKey(kind)) continue;
                var image = _device.CreateTexture(new PreviewTextureDesc(_targetWidth, _targetHeight,
                    PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget));
                _targetTextures.Add(image);
                _device.ClearColor(image, kind == DynamicTextureKind.DecalNormal
                    ? new NumericsVector4(0.5f, 0.5f, 0.5f, 1) : NumericsVector4.UnitW);
                _decalTargets.Add(kind, image);
            }

            if (maxUrpDBufferCount > 0)
            {
                EnsureUrpDBuffer(_targetWidth, _targetHeight, Math.Max(_urpDBufferCount, maxUrpDBufferCount));
            }
        }

        private void EnsureSkyBackdropResources()
        {
            if (_skyInitialized)
            {
                return;
            }

            var (vsBytes, psBytes) = SkyBackdropBytecode.Value;
            var vsStage = new ShaderPreviewStage(vsBytes, [], []);
            var psStage = new ShaderPreviewStage(psBytes, [], []);
            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };
            PreviewVertexAttribute[] attributes =
            [
                new("POSITION", 0, 0, 4),
                new("TEXCOORD", 0, 64, 4)
            ];

            _skyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: state,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));
            var depthState = state with { ZTest = ShaderPreviewDepth.GEqual };
            _skyDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: depthState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));

            ShaderPreviewRenderer.Vertex[] vertices =
            [
                new(new(-1f, -1f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(-1f, -1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
                new(new(3f, -1f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(3f, -1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
                new(new(-1f, 3f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(-1f, 3f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
            ];
            uint[] indices = [0, 1, 2];
            _skyVertexBuffer = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex);
            _skyIndexBuffer = _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
            _skyConstantBuffer = _device.CreateBuffer<NumericsVector4>(stackalloc NumericsVector4[5], PreviewBufferKind.Constant, mutable: true);
            _skyInitialized = true;
        }

        private void DrawSkyBackdrop(
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            int width,
            int height,
            Scene3DEffectiveLighting? sceneLighting,
            bool linearOutput,
            GpuTextureHandle depthTarget = default)
        {
            EnsureSkyBackdropResources();

            float invM11 = MathF.Abs(projection.M11) > 1e-5f ? 1f / projection.M11 : 1f;
            float invM22 = MathF.Abs(projection.M22) > 1e-5f ? 1f / projection.M22 : 1f;

            var ambientTint = sceneLighting != null
                ? SanitizeColor(sceneLighting.AmbientColor, maxChannel: 1.5f)
                : new NumericsVector3(0.34f, 0.38f, 0.44f);
            float ambientScale = Math.Clamp((ambientTint.X + ambientTint.Y + ambientTint.Z) / 1.16f, 0.55f, 1.45f);
            var zenith = new NumericsVector3(0.14f, 0.30f, 0.62f) * ambientScale;
            var horizon = new NumericsVector3(0.48f, 0.58f, 0.72f) * ambientScale;
            var ground = new NumericsVector3(0.14f, 0.16f, 0.19f) * ambientScale;

            if (!linearOutput)
            {
                zenith = ToSrgbVector(new NumericsVector3(AcesToneMap(zenith.X), AcesToneMap(zenith.Y), AcesToneMap(zenith.Z)));
                horizon = ToSrgbVector(new NumericsVector3(AcesToneMap(horizon.X), AcesToneMap(horizon.Y), AcesToneMap(horizon.Z)));
                ground = ToSrgbVector(new NumericsVector3(AcesToneMap(ground.X), AcesToneMap(ground.Y), AcesToneMap(ground.Z)));
            }

            Span<NumericsVector4> cb = stackalloc NumericsVector4[5];
            cb[0] = new NumericsVector4(invM11, invM22, 0f, 0f);
            cb[1] = new NumericsVector4(view.M21, view.M22, view.M23, 0f);
            cb[2] = new NumericsVector4(horizon, 1f);
            cb[3] = new NumericsVector4(zenith - horizon, 0f);
            cb[4] = new NumericsVector4(ground - horizon, 0f);

            _device.UpdateBuffer<NumericsVector4>(_skyConstantBuffer, cb);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: depthTarget,
                Pipeline: depthTarget.IsValid ? _skyDepthPipeline : _skyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetGeometry(_skyVertexBuffer, _skyIndexBuffer, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _skyConstantBuffer);
            _device.DrawVertices(3);
        }

        private static (byte[] Vertex, byte[] Pixel) BuildSkyBackdropDxbc()
        {
            byte[] vsIsgn = BuildSkySignatureChunk([("POSITION", 0, 0, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            byte[] vsOsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            uint[] vsWords =
            [
                ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
                (3u << 24) | 95u, EncodeDst(1, 0xF), 0u,
                (3u << 24) | 95u, EncodeDst(1, 0xF), 1u,
                (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
                (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
                (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(1, 0xE4), 0u,
                (5u << 24) | 54u, EncodeDst(2, 0xF), 1u, EncodeSrc(1, 0xE4), 1u,
                (1u << 24) | 62u
            ];
            vsWords[1] = (uint)vsWords.Length;
            byte[] vs = PackSkyDxbc([("ISGN", vsIsgn), ("OSGN", vsOsgn), ("SHDR", ToBytes(vsWords))]);

            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint negOneF = BitConverter.SingleToUInt32Bits(-1.0f);
            uint skyScaleF = BitConverter.SingleToUInt32Bits(1.6f);
            uint gndScaleF = BitConverter.SingleToUInt32Bits(-2.2f);
            const uint satBit = 1u << 13;

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 5u,
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                (2u << 24) | 104u, 4u,
                (8u << 24) | 56u, EncodeDst(0, 0x3), 0u, EncodeSrc(1, 0x04), 1u, EncodeCbSrc(0x04), 0u, 0u,
                (5u << 24) | 54u, EncodeDst(0, 0x4), 0u, (1u << 0) | (4u << 12), negOneF,
                (7u << 24) | 16u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 0u,
                (5u << 24) | 68u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x00), 1u,
                (8u << 24) | 16u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x24), 0u, EncodeCbSrc(0x24), 0u, 1u,
                (7u << 24) | 56u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x55), 1u, EncodeSrc(0, 0x00), 1u,
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x4), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), skyScaleF,
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x8), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), gndScaleF,
                (11u << 24) | 50u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0xAA), 1u, EncodeCbSrc(0x24), 0u, 3u, EncodeCbSrc(0x24), 0u, 2u,
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeSrc(0, 0xFF), 1u, EncodeCbSrc(0x24), 0u, 4u, EncodeCbSrc(0x24), 0u, 2u,
                (7u << 24) | 29u, EncodeDst(0, 0x1), 0u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), zeroF,
                (9u << 24) | 55u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x00), 0u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 3u,
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            byte[] ps = PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            return (vs, ps);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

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

        private static byte[] BuildSkySignatureChunk((string Semantic, uint Index, uint SysVal, uint CompType, uint Reg, byte Mask)[] entries)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write((uint)entries.Length);
            bw.Write(8u);
            int stringBase = 8 + entries.Length * 24;
            var strings = new List<byte>();
            var offsets = new uint[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = (uint)(stringBase + strings.Count);
                strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
                strings.Add(0);
            }
            for (int i = 0; i < entries.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(entries[i].Index);
                bw.Write(entries[i].SysVal);
                bw.Write(entries[i].CompType);
                bw.Write(entries[i].Reg);
                bw.Write(entries[i].Mask);
                bw.Write(entries[i].Mask);
                bw.Write((ushort)0);
            }
            bw.Write(strings.ToArray());
            while (ms.Length % 4 != 0)
            {
                bw.Write((byte)0);
            }
            return ms.ToArray();
        }

        private static byte[] PackSkyDxbc((string FourCc, byte[] Data)[] chunks)
        {
            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
            var bytes = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
            int offset = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
                chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
                offset += 8 + chunks[i].Data.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(bytes, bytes.AsSpan(4, 16));
            return bytes;
        }

        private void ReleaseBuffer(GpuBufferHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyBuffer(handle);
            }
        }

        private void ReleaseTexture(GpuTextureHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyTexture(handle);
            }
        }

        private void ReleaseSampler(GpuSamplerHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroySampler(handle);
            }
        }

        /// <summary>
        /// Releases 100% of scene-scoped GPU and CPU-mirror resources (meshes, materials, textures,
        /// terrain layers, lightmaps, reflection probes, skybox, decal projectors, scene-compiled
        /// pipelines, per-scene buffers, walk avatar geometry, shadow caches, and occlusion history)
        /// while keeping the underlying graphics device, pipeline cache, builtin pipelines, viewport
        /// targets, constant-buffer ring, and shared present slots warm for instant scene switching.
        /// </summary>
        internal void ResetScene()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _residentTextureStubs.Clear();

            using (_device.EnterContextScope())
            {
                if (_device is D3D11PreviewDevice d3d11)
                {
                    d3d11.ResetDeviceBindingsFull();
                }
                else
                {
                    _device.ClearBindings();
                }

                for (int s = 0; s < _meshSlotHighWater; s++)
                {
                    if (_denseMeshOccupied[s])
                    {
                        ReleaseSceneMesh(in _denseMeshes[s]);
                    }
                }
                Array.Clear(_denseMeshes, 0, _meshSlotHighWater);
                Array.Clear(_denseMeshOccupied, 0, _meshSlotHighWater);
                Array.Fill(_meshDirectSlots, -1);
                _meshOverflowSlots.Clear();
                _freeMeshSlots.Clear();
                _meshSlotHighWater = 0;
                _meshCount = 0;

                for (int s = 0; s < _materialSlotHighWater; s++)
                {
                    if (_denseMaterials[s] is { } material)
                    {
                        foreach (var cb in material.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(cb);
                        }
                    }
                }
                Array.Clear(_denseMaterials, 0, _materialSlotHighWater);
                Array.Fill(_materialDirectSlots, -1);
                _materialOverflowSlots.Clear();
                _freeMaterialSlots.Clear();
                _materialSlotHighWater = 0;
                _materialCount = 0;
                _stencilMaterialCount = 0;
                _linearMaterials = false;

                foreach (var pipeline in _pipelines.Values)
                {
                    if (pipeline.IsValid)
                    {
                        _device.DestroyGraphicsPipeline(pipeline);
                    }
                }
                _pipelines.Clear();
                _pipelineSortIds.Clear();
                _nextPipelineSortId = 1;
                _passes.Clear();
                _expandedInstancedStages.Clear();
                _expandedInstancedPasses.Clear();
                _opaquePipelines.Clear();
                _singlePassHdrpGBufferPipelines.Clear();
                _transparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _forwardAddPipelines.Clear();

                if (_skyboxMaterial != null)
                {
                    foreach (var cb in _skyboxMaterial.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                    _skyboxMaterial = null;
                }
                InvalidateProbeAtlas();
                ReleaseTexture(_skyboxRawCubemap);
                ReleaseTexture(_bakedSkyboxCubemap);
                _skyboxRawCubemap = default;
                _bakedSkyboxCubemap = default;
                _skyboxCubemapBaked = false;
                _bakedSkyboxGeneration = -1;
                _customEnvReflection = null;
                _defaultEnvSpecCube = default;
                _skyboxPipelines.Clear();
                _reflectionProbes.Clear();
                _planarReflectionProbes.Clear();
                _autoPlanarReflectionProbes.Clear();
                _adaptiveProbeVolume = null;
                _adaptiveProbeVolumeGeneration++;
                _hdrpProbeInfos = [];
                _lightmaps.Clear();

                ResetFallbackPbrSceneState();
                ResetWalkAvatarSceneState();
                ResetShadowSceneState();
                ResetGpuCullingSceneBuffers();
                ResetHdrpSceneState();
                ResetHdrpPostFxSceneState();

                foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                {
                    ReleaseBuffer(entry.Handle);
                }
                _dynamicAdditionalLightsByStride.Clear();
                ReleaseBuffer(_dynamicForwardPlusZBinSb);
                _dynamicForwardPlusZBinSb = default;
                _dynamicForwardPlusZBinSbByteLen = 0;
                ReleaseBuffer(_dynamicForwardPlusTileSb);
                _dynamicForwardPlusTileSb = default;
                _dynamicForwardPlusTileSbByteLen = 0;

                foreach (var sharedCb in _sharedPerFrameBuffers.Values)
                {
                    ReleaseBuffer(sharedCb.GpuBuffer);
                }
                _sharedPerFrameBuffers.Clear();
                foreach (var bucket in _sharedPerDrawBuffers.Values)
                {
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        ReleaseBuffer(bucket[i].GpuBuffer);
                    }
                }
                _sharedPerDrawBuffers.Clear();
                foreach (var slGroup in _sharedShadowLayerGroups.Values)
                {
                    foreach (var variant in slGroup.Variants.Values)
                    {
                        ReleaseBuffer(variant.GpuBuffer);
                    }
                    ReleaseBuffer(slGroup.FallbackGpuBuffer);
                }
                _sharedShadowLayerGroups.Clear();
                foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                {
                    ReleaseBuffer(dynCb);
                }
                _sharedDynamicPerDrawBuffers.Clear();
                foreach (var sb in _namedStructuredBuffers.Values)
                {
                    ReleaseBuffer(sb);
                }
                _namedStructuredBuffers.Clear();
                foreach (var sb in _defaultStructuredBuffers.Values)
                {
                    ReleaseBuffer(sb);
                }
                _defaultStructuredBuffers.Clear();
                foreach (var sampler in _inlineSamplers.Values)
                {
                    ReleaseSampler(sampler);
                }
                _inlineSamplers.Clear();

                foreach (var gpu in _sharedTextures.Values)
                {
                    ReleaseTexture(gpu.Image);
                    ReleaseSampler(gpu.Sampler);
                }
                _sharedTextures.Clear();
                _texturesByReference.Clear();
                _residentTextureStubs.Clear();
                if (_terrainLayers != null)
                {
                    foreach (var layer in _terrainLayers.Values)
                    {
                        if (layer.Layer == 0)
                        {
                            ReleaseTexture(layer.Array.Image);
                            ReleaseSampler(layer.Array.Sampler);
                        }
                    }
                    _terrainLayers.Clear();
                }

                _hdrpLtcLutImage = default;
                _hdrpFgdLutImage = default;
                _decalInputs.Clear();

                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedAdditionalLightsClusterCamera = null;
                _cachedAdditionalLightsClusterAtlas = null;
                _cachedPackedAdditionalLinear = null;

                _advancedPostFxStack = null;
                _advancedPostFxOverride = null;
                _hasLastFrameTime = false;
                _hasPrevFrameViewProj = false;

                for (int i = 0; i < _renderedSetRing.Length; i++)
                {
                    _renderedSetRing[i].Reset();
                }
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();
                _forwardAddLightsScratch.Clear();
                _urpDeferredBatchScratch.Clear();
                _warnedPassErrors.Clear();

                if (_device is VulkanPreviewDevice vkDevice)
                {
                    vkDevice.TrimUnusedMemory();
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _residentTextureStubs.Clear();
            try
            {
                using (_device.EnterContextScope())
                {
                    _gpuProfiler?.Dispose();
                    DisposeShadowResources();
                    DisposeEnvironmentResources();
                    DisposeFallbackPbrResources();
                    DisposeWalkAvatarResources();
                    DisposePickResources();
                    DisposeGpuCullingResources();
                    ReleaseGBufferTargets();
                    ReleaseHdrpDBuffer();
                    ReleaseBuffer(_gbufferResolveCb);
                    ReleaseBuffer(_urpGbufferResolveCb);
                    ReleaseBuffer(_builtinGbufferResolveCb);
                    ReleaseBuffer(_hdrpResolveCb);
                    ReleaseBuffer(_hdrpLightBuffer);
                    ReleaseBuffer(_hdrpTileBuffer);
                    ReleaseHdrpDirectionalLights();
                    DisposeHdrpShadowAndDecalProjectorResources();
                    DisposeHdrpSkyAndPostResources();
                    _hdrpLtcLutImage = default;
                    _hdrpFgdLutImage = default;
                    ReleaseSampler(_gbufferResolveSampler);
                    ReleaseSampler(_urpGbufferResolveSampler);

                    foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                    {
                        ReleaseBuffer(entry.Handle);
                    }
                    ReleaseBuffer(_dynamicForwardPlusZBinSb);
                    ReleaseBuffer(_dynamicForwardPlusTileSb);
                    ReleaseBuffer(_skyVertexBuffer);
                    ReleaseBuffer(_skyIndexBuffer);
                    ReleaseBuffer(_skyConstantBuffer);

                    foreach (var gpu in _sharedTextures.Values)
                    {
                        ReleaseTexture(gpu.Image);
                        ReleaseSampler(gpu.Sampler);
                    }
                    if (_terrainLayers != null)
                        foreach (var layer in _terrainLayers.Values)
                            if (layer.Layer == 0)
                            {
                                ReleaseTexture(layer.Array.Image);
                                ReleaseSampler(layer.Array.Sampler);
                            }
                    ReleaseBuffer(_defaultVertexStreamBuffer);
                    _defaultVertexStreamBuffer = default;
                    ReleaseBuffer(_cbRingBuffer);
                    _cbRingBuffer = default;
                    _cbRingOffset = 0;
                    _cbRingCapacity = 0;
                    _cbRingAllocatedBytes = 0;
                    for (int s = 0; s < _meshSlotHighWater; s++)
                    {
                        if (_denseMeshOccupied[s])
                        {
                            ReleaseSceneMesh(in _denseMeshes[s]);
                        }
                    }
                    for (int s = 0; s < _materialSlotHighWater; s++)
                    {
                        if (_denseMaterials[s] is { } material)
                        {
                            foreach (var cb in material.OwnedConstantBuffers)
                            {
                                ReleaseBuffer(cb);
                            }
                        }
                    }
                    foreach (var sharedCb in _sharedPerFrameBuffers.Values)
                    {
                        ReleaseBuffer(sharedCb.GpuBuffer);
                    }
                    foreach (var bucket in _sharedPerDrawBuffers.Values)
                    {
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            ReleaseBuffer(bucket[i].GpuBuffer);
                        }
                    }
                    foreach (var slGroup in _sharedShadowLayerGroups.Values)
                    {
                        foreach (var variant in slGroup.Variants.Values)
                        {
                            ReleaseBuffer(variant.GpuBuffer);
                        }
                        ReleaseBuffer(slGroup.FallbackGpuBuffer);
                    }
                    foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                    {
                        ReleaseBuffer(dynCb);
                    }
                    foreach (var sb in _namedStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sb in _defaultStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sampler in _inlineSamplers.Values)
                    {
                        ReleaseSampler(sampler);
                    }
                    foreach (var texture in _targetTextures)
                    {
                        ReleaseTexture(texture);
                    }
                    foreach (var sampler in _targetSamplers)
                    {
                        ReleaseSampler(sampler);
                    }
                }
            }
            finally
            {
                _residentTextureStubs.Clear();
                _terrainLayers?.Clear();
                _sharedTextures.Clear();
                _texturesByReference.Clear();
                Array.Clear(_denseMaterials, 0, _materialSlotHighWater);
                Array.Fill(_materialDirectSlots, -1);
                _materialOverflowSlots.Clear();
                _freeMaterialSlots.Clear();
                _materialSlotHighWater = 0;
                _materialCount = 0;
                _stencilMaterialCount = 0;
                _depthTargetHasStencil = false;
                Array.Clear(_denseMeshes, 0, _meshSlotHighWater);
                Array.Clear(_denseMeshOccupied, 0, _meshSlotHighWater);
                Array.Fill(_meshDirectSlots, -1);
                _meshOverflowSlots.Clear();
                _freeMeshSlots.Clear();
                _meshSlotHighWater = 0;
                _meshCount = 0;
                for (int i = 0; i < _renderedSetRing.Length; i++)
                {
                    _renderedSetRing[i].Reset();
                }
                Array.Clear(_readbackBufferRing, 0, _readbackBufferRing.Length);
                _instancedFallbackPackScratch = null;
                _sortEntriesA = Array.Empty<DrawSortEntry>();
                _sortEntriesB = Array.Empty<DrawSortEntry>();
                _passes.Clear();
                _expandedInstancedStages.Clear();
                _expandedInstancedPasses.Clear();
                _pipelines.Clear();
                _pipelineSortIds.Clear();
                _opaquePipelines.Clear();
                _singlePassHdrpGBufferPipelines.Clear();
                _transparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _forwardAddPipelines.Clear();
                _inlineSamplers.Clear();
                _sharedPerFrameBuffers.Clear();
                _sharedPerDrawBuffers.Clear();
                _sharedShadowLayerGroups.Clear();
                _sharedDynamicPerDrawBuffers.Clear();
                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedPackedAdditionalLinear = null;
                _namedStructuredBuffers.Clear();
                _defaultStructuredBuffers.Clear();
                _targetTextures.Clear();
                _targetSamplers.Clear();
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _opaqueGammaScratch.Clear();
                _dynamicAdditionalLightsByStride.Clear();
                _gbufferResolveCb = default;
                _urpGbufferResolveCb = default;
                _urpGbufferResolvePipeline = default;
                _urpGbufferResolveSampler = default;
                _urpGbufferResolveInitialized = false;
                _urpDeferredBatchScratch.Clear();
                _builtinGbufferResolveCb = default;
                _builtinGbufferResolvePipeline = default;
                _gbufferResolveSampler = default;
                _gbufferResolveInitialized = false;
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();
                _forwardAddLightsScratch.Clear();
                _warnedPassErrors.Clear();
                _hdrReadbackScratch = null;
                _device.Dispose();
            }
        }
    }
}

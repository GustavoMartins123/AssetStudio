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
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private enum BufferUpdateFrequency : byte
        {
            Static,
            PerFrame,
            PerDraw
        }

        private enum PerFramePassDomain : byte
        {
            Private = 0,
            MainCamera = 1,
            ShadowCaster = 2
        }

        private readonly record struct SharedBufferParamSpec(
            string Name,
            int Offset,
            int Type,
            int Rows,
            int Columns,
            bool IsMatrix,
            int ArraySize,
            bool IsCameraOrGrabTexParam);

        private sealed class SharedPerFrameBufferKey : IEquatable<SharedPerFrameBufferKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly SharedBufferParamSpec[] _parameters;
            private readonly int _hashCode;

            public SharedPerFrameBufferKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights,
                SharedBufferParamSpec[] parameters)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;
                _parameters = parameters;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                hc.Add(_parameters.Length);
                for (int i = 0; i < _parameters.Length; i++)
                {
                    hc.Add(_parameters[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerFrameBufferKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || _parameters.Length != other._parameters.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                for (int i = 0; i < _parameters.Length; i++)
                {
                    if (_parameters[i] != other._parameters[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerFrameBufferKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerDrawBucketKey : IEquatable<SharedPerDrawBucketKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly int _hashCode;

            public SharedPerDrawBucketKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerDrawBucketKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerDrawBucketKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerFrameBufferEntry(GpuBufferHandle gpuBuffer, byte[] scratchData)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[] ScratchData { get; } = scratchData;
            public long LastUpdatedFrameId;
        }

        private readonly record struct SharedPerDrawParamEntry(
            SharedBufferParamSpec Spec,
            ShaderPreviewParameter Param,
            int Start,
            int End,
            PerDrawMatrixSlot? MatrixSlot,
            PerDrawVectorSlot? VectorSlot,
            FramePatchSlot? FramePatchSlot,
            bool IsFramePatched);

        private sealed class SharedPerDrawBufferEntry
        {
            private readonly string _bufferName;
            private readonly int _bufferSlot;
            private readonly int _alignedSize;
            private readonly List<SharedPerDrawParamEntry> _entries;

            public byte[] BaseData { get; }
            public byte[] ScratchData { get; }
            public GpuBufferHandle GpuBuffer { get; set; }
            public bool CanMerge { get; }
            public bool NeedsFrameRefresh;
            public long BaseLastUpdatedFrameId;
            public long LastUploadedDrawSeq;
            public ShaderPreviewBuffer MergedBuffer = null!;
            public ShaderPreviewBuffer? MergedUnifiedBindBuffer;
            public PerDrawMatrixSlot[]? MergedPerDrawMatrices;
            public PerDrawVectorSlot[]? MergedPerDrawVectors;
            public FramePatchSlot[]? MergedFramePatches;

            public SharedPerDrawBufferEntry(
                string bufferName,
                int bufferSlot,
                int alignedSize,
                byte[] baseData,
                byte[] scratchData,
                GpuBufferHandle gpuBuffer,
                bool canMerge,
                bool needsFrameRefresh,
                List<SharedPerDrawParamEntry> entries)
            {
                _bufferName = bufferName;
                _bufferSlot = bufferSlot;
                _alignedSize = alignedSize;
                BaseData = baseData;
                ScratchData = scratchData;
                GpuBuffer = gpuBuffer;
                CanMerge = canMerge;
                NeedsFrameRefresh = needsFrameRefresh;
                _entries = entries;
                RebuildMergedDescriptors();
            }

            public bool HasExactSpecs(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (_entries.Count != incoming.Count) return false;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Spec != incoming[i].Spec) return false;
                }
                return true;
            }

            public bool IsCompatibleWith(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (!CanMerge) return false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        var ex = _entries[j];
                        if (inc.Start < ex.End && ex.Start < inc.End)
                        {
                            if (inc.Spec != ex.Spec
                                || inc.MatrixSlot != ex.MatrixSlot
                                || inc.VectorSlot != ex.VectorSlot
                                || inc.FramePatchSlot != ex.FramePatchSlot
                                || inc.IsFramePatched != ex.IsFramePatched)
                            {
                                return false;
                            }
                        }
                    }
                }
                return true;
            }

            public bool MergeFrom(IReadOnlyList<SharedPerDrawParamEntry> incoming, bool incomingNeedsFrameRefresh)
            {
                bool added = false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    bool exists = false;
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        if (_entries[j].Spec == inc.Spec)
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        _entries.Add(inc);
                        added = true;
                    }
                }
                bool refreshChanged = !NeedsFrameRefresh && incomingNeedsFrameRefresh;
                if (refreshChanged)
                {
                    NeedsFrameRefresh = true;
                }
                if (added)
                {
                    RebuildMergedDescriptors();
                }
                return added || refreshChanged;
            }

            private void RebuildMergedDescriptors()
            {
                var allParams = new ShaderPreviewParameter[_entries.Count];
                List<PerDrawMatrixSlot>? matrices = null;
                List<PerDrawVectorSlot>? vectors = null;
                List<FramePatchSlot>? patches = null;
                List<ShaderPreviewParameter>? unpatched = null;
                bool anyPatched = false;

                for (int i = 0; i < _entries.Count; i++)
                {
                    var e = _entries[i];
                    allParams[i] = e.Param;
                    if (e.MatrixSlot is { } ms)
                    {
                        matrices ??= [];
                        matrices.Add(ms);
                    }
                    if (e.VectorSlot is { } vs)
                    {
                        vectors ??= [];
                        vectors.Add(vs);
                    }
                    if (e.FramePatchSlot is { } fp)
                    {
                        patches ??= [];
                        patches.Add(fp);
                    }
                    if (e.IsFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatched = new List<ShaderPreviewParameter>(_entries.Count);
                            for (int prev = 0; prev < i; prev++)
                            {
                                unpatched.Add(_entries[prev].Param);
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatched!.Add(e.Param);
                    }
                }

                MergedBuffer = new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize, allParams);
                MergedUnifiedBindBuffer = anyPatched
                    ? new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize,
                        unpatched!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatched.ToArray())
                    : null;
                MergedPerDrawMatrices = matrices?.ToArray();
                MergedPerDrawVectors = vectors?.ToArray();
                MergedFramePatches = patches?.ToArray();
            }
        }

        private readonly record struct CachedPerObjectLightIndices(
            NumericsVector3 WorldCenterLH,
            NumericsVector4 LightData,
            NumericsVector4 LightIndices0,
            NumericsVector4 LightIndices1);

        private sealed class SharedShadowLayerVariant(GpuBufferHandle gpuBuffer)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public long LastUploadedFrameId;
            public bool HasUploadedStaticState;
        }

        private sealed class SharedShadowLayerBufferGroup(byte[] baseData, byte[] scratchData)
        {
            public const int MaxCachedVariants = 16;
            public byte[] BaseData { get; } = baseData;
            public byte[] ScratchData { get; } = scratchData;
            public long BaseLastUpdatedFrameId;
            public Dictionary<(byte ShadowState, uint LayerMask), SharedShadowLayerVariant> Variants { get; } = new();
            public GpuBufferHandle FallbackGpuBuffer;
        }

        private sealed class SharedFrameValuesEntry(
            bool isLinear,
            string[] cameraAndGrabTextures,
            Dictionary<string, NumericsVector4> values)
        {
            public bool IsLinear { get; } = isLinear;
            public string[] CameraAndGrabTextures { get; } = cameraAndGrabTextures;
            public Dictionary<string, NumericsVector4> Values { get; } = values;
            public long LastUpdatedFrameId;
            public bool LastUnifiedMode;
        }

        [InlineArray(16)]
        private struct BoundCbSlots
        {
            private int _element0;
        }

        private enum PerDrawMatrixKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldToLight,
            HdrpDecalNormalToWorld
        }

        private enum PerDrawVectorKind : byte
        {
            WorldTransformParams,
            MainLightShadowParams,
            RenderingLayer,
            LightmapST,
            LightmapHdr,
            LightData,
            LightIndices,
            SpecCube0Hdr,
            SpecCube0BoxMin,
            SpecCube0BoxMax,
            SpecCube0ProbePosition,
            SpecCube0Rotation,
            SpecCube1Hdr,
            SpecCube1BoxMin,
            SpecCube1BoxMax,
            SpecCube1ProbePosition,
            SpecCube1Rotation,
            BuiltIn4LightPosX0,
            BuiltIn4LightPosY0,
            BuiltIn4LightPosZ0,
            BuiltIn4LightAtten0,
            BuiltInLightColorArray,
            BuiltInLightColor0,
            BuiltInLightColor1,
            BuiltInLightColor2,
            BuiltInLightColor3,
            ForwardAddLightPos,
            ForwardAddLightColor,
            HdrpDecalLayerMask
        }

        private enum FramePatchKind : byte
        {
            MainLightWorldToShadow,
            BuiltInWorldToShadow,
            BuiltInWorld2Shadow0,
            MainLightLayerMask,
            AdditionalLightsPosition,
            AdditionalLightsColor,
            AdditionalLightsAttenuation,
            AdditionalLightsSpotDir,
            AdditionalLightsOcclusionProbes,
            AdditionalLightsLayerMasks,
            ForwardPlusZBins,
            ForwardPlusTiles,
            ProbeBoxMin,
            ProbeBoxMax,
            ProbePosition,
            ProbeMipScaleOffset,
            ProbeRotation,
            ProbeCount,
            FpParams0,
            FpParams1,
            FpParams2,
            HeightFog,
            HdrpDirectionalLightCount,
            HdrpWorldDirectionalLightCount,
            HdrpIndirectDiffuseMultiplier,
            HdrpIndirectDiffuseLayers,
            HdrpReflectionMultiplier,
            HdrpReflectionLayers,
            HdrpEnvLightSkyEnabled,
            HdrpEnableSkyReflection,
            HdrpCascadeShadowAtlasSize,
            HdrpShadowAtlasSize,
            HdrpCascadeShadowCount,
            HdrpDirectionalShadowIndex,
            HdrpEnableDecalLayers,
            HdrpFogEnabled,
            HdrpFogColorMode,
            HdrpFogColor,
            HdrpHeightFogBaseHeight,
            HdrpHeightFogExponents,
            HdrpHeightFogBaseExtinction,
            HdrpHeightFogBaseScattering,
            HdrpMaxFogDistance,
            HdrpMipFogParameters,
            HdrpShapeParamsAndMaxScatterDists,
            HdrpTransmissionTintsAndFresnel0,
            HdrpWorldScalesAndThicknessRemaps,
            HdrpDualLobeAndDiffusePower,
            HdrpDiffusionProfileHashTable,
            HdrpDiffusionProfileCount,
            HdrpTexturingModeFlags,
            HdrpTransmissionFlags,
            HdrpCookieAtlasSize,
            HdrpCookieAtlasData,
            HdrpAmbientOcclusionParam
        }

        private enum DynamicTextureKind : byte
        {
            None = 0,
            CameraOpaque = 1,
            CameraDepth = 2,
            MainLightShadowMap = 3,
            ScreenSpaceShadowMap = 4,
            SpecCube0 = 5,
            Lightmap = 6,
            LightmapDir = 7,
            ShadowMask = 8,
            GlossyEnvironmentCube = 9,
            ReflectionProbeAtlas = 10,
            DecalColor,
            DecalNormal,
            CameraDepthArray,
            HdrpDBuffer0, HdrpDBuffer1, HdrpDBuffer2, HdrpDBuffer3,
            HdrpExposure,
            HdrpSkyCubeArray,
            HdrpSkyCube,
            HdrpCascadeShadowAtlas,
            HdrpPunctualShadowAtlas,
            HdrpDecalPrepass,
            HdrpCookieAtlas,
            HdrpAmbientOcclusion,
            SpecCube1,
            UrpDBuffer0, UrpDBuffer1, UrpDBuffer2,
            UrpCameraNormals,
            UrpRenderingLayers,
            UrpScreenSpaceOcclusion
        }

        [Flags]
        private enum CameraDepthViews : byte { None = 0, Texture2D = 1, Texture2DArray = 2 }

        private enum DynamicStructuredKind : byte
        {
            None = 0,
            AdditionalLights = 1,
            ForwardPlusZBins = 2,
            ForwardPlusTiles = 3,
            HdrpDirectionalLights = 4,
            HdrpDirectionalShadowData = 5,
            HdrpShadowDatas = 6,
            HdrpPunctualLights = 7
        }

        private readonly record struct PerDrawMatrixSlot(int Offset, byte Rows, byte Columns, PerDrawMatrixKind Kind);
        private readonly record struct PerDrawVectorSlot(int Offset, byte Columns, int ArraySize, PerDrawVectorKind Kind);
        private readonly record struct FramePatchSlot(int Offset, byte Rows, byte Columns, int ArraySize, FramePatchKind Kind, int ParamType = 0, string? Name = null)
        {
            internal FramePatchSlot(ShaderPreviewParameter p, FramePatchKind kind) : this(p.Offset, (byte)p.Rows, (byte)p.Columns,
                p.ArraySize, kind, p.Type, kind == FramePatchKind.HeightFog ? p.Name : null) { }
        }

        private readonly record struct CompiledTextureBinding(
            int Slot,
            int SamplerSlot,
            DynamicTextureKind DynamicKind,
            ShaderPreviewRenderer.GpuTexture StaticTexture);

        private readonly record struct CompiledSamplerBinding(int Slot, GpuSamplerHandle Sampler);

        private readonly record struct CompiledStructuredBinding(
            int Slot,
            int DeclaredStride,
            DynamicStructuredKind DynamicKind,
            GpuBufferHandle StaticBuffer);

        private sealed class CompiledConstantBuffer(
            ShaderPreviewBuffer buffer,
            int slot,
            BufferUpdateFrequency frequency,
            bool needsFrameRefresh,
            GpuBufferHandle gpuBuffer,
            byte[]? baseData,
            byte[]? scratchData,
            PerDrawMatrixSlot[]? perDrawMatrices,
            PerDrawVectorSlot[]? perDrawVectors,
            FramePatchSlot[]? framePatches,
            bool needsInverseWorld,
            bool needsModelView,
            bool needsInverseTransposeModelView,
            ShaderPreviewBuffer? unifiedBindBuffer = null,
            SharedPerFrameBufferEntry? sharedPerFrame = null,
            SharedPerDrawBufferEntry? sharedPerDraw = null,
            SharedShadowLayerBufferGroup? sharedShadowLayer = null,
            CompiledInstancedArrayPlan[]? instancedArrays = null,
            CompiledInstancedArrayPlan[]? uniformInstancedArrays = null,
            DrawCallInstanceCountSlot? instanceCountSlot = null,
            int instancedAlignedSize = 0,
            int instancedStaticPrefixEnd = 0,
            int maxBatchInstances = 0)
        {
            public ShaderPreviewBuffer Buffer { get; } = buffer;
            public ShaderPreviewBuffer? UnifiedBindBuffer { get; } = unifiedBindBuffer;
            public int Slot { get; } = slot;
            public BufferUpdateFrequency Frequency { get; } = frequency;
            public bool NeedsFrameRefresh { get; } = needsFrameRefresh;
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[]? BaseData { get; } = baseData;
            public byte[]? ScratchData { get; } = scratchData;
            public PerDrawMatrixSlot[]? PerDrawMatrices { get; } = perDrawMatrices;
            public PerDrawVectorSlot[]? PerDrawVectors { get; } = perDrawVectors;
            public FramePatchSlot[]? FramePatches { get; } = framePatches;
            public SharedPerFrameBufferEntry? SharedPerFrame { get; } = sharedPerFrame;
            public SharedPerDrawBufferEntry? SharedPerDraw { get; } = sharedPerDraw;
            public SharedShadowLayerBufferGroup? SharedShadowLayer { get; } = sharedShadowLayer;
            public CompiledInstancedArrayPlan[]? InstancedArrays { get; } = instancedArrays;
            public CompiledInstancedArrayPlan[]? UniformInstancedArrays { get; } = uniformInstancedArrays;
            public DrawCallInstanceCountSlot? InstanceCountSlot { get; } = instanceCountSlot;
            public int InstancedAlignedSize { get; } = instancedAlignedSize;
            public int InstancedStaticPrefixEnd { get; } = instancedStaticPrefixEnd;
            public int MaxBatchInstances { get; } = maxBatchInstances;
            public bool HasInstancedDynamicArrays => InstancedArrays is { Length: > 0 };
            public bool HasUniformInstancedArrays => UniformInstancedArrays is { Length: > 0 };
            public bool HasInstancedBatchUpdates => HasInstancedDynamicArrays || InstanceCountSlot.HasValue;
            public bool NeedsInverseWorld { get; } = needsInverseWorld;
            public bool NeedsModelView { get; } = needsModelView;
            public bool NeedsInverseTransposeModelView { get; } = needsInverseTransposeModelView;
            public bool HasMainLightShadowParams { get; } =
                perDrawVectors != null && perDrawVectors.Any(static v => v.Kind == PerDrawVectorKind.MainLightShadowParams);
            public bool HasRenderingLayer { get; } =
                perDrawVectors != null && perDrawVectors.Any(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
            public bool IsShadowOrLayerOnly { get; } =
                (perDrawMatrices == null || perDrawMatrices.Length == 0)
                && perDrawVectors is { Length: > 0 }
                && perDrawVectors.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
            public long LastUpdatedFrameId;
            public long LastUploadedStateFrameId;
            public byte LastUploadedShadowState;
            public uint LastUploadedRenderingLayerMask;
            public bool HasUploadedStaticState;
        }

        private sealed class CompiledStage(
            CompiledConstantBuffer[] buffers,
            CompiledConstantBuffer[] perDrawBuffers,
            CompiledTextureBinding[] textures,
            CompiledSamplerBinding[] inlineSamplers,
            CompiledStructuredBinding[] structuredBuffers,
            bool anyNeedsFrameRefresh,
            bool anyNeedsInverseWorld,
            bool anyNeedsModelView,
            bool anyNeedsInverseTransposeModelView,
            bool usesDynamicPerDrawTextures,
            bool usesForwardPlusBuffers)
        {
            public CompiledConstantBuffer[] Buffers { get; } = buffers;
            public CompiledConstantBuffer[] PerDrawBuffers { get; } = perDrawBuffers;
            public CompiledTextureBinding[] Textures { get; } = textures;
            public CompiledSamplerBinding[] InlineSamplers { get; } = inlineSamplers;
            public CompiledStructuredBinding[] StructuredBuffers { get; } = structuredBuffers;
            public bool AnyNeedsFrameRefresh { get; } = anyNeedsFrameRefresh;
            public bool AnyNeedsInverseWorld { get; } = anyNeedsInverseWorld;
            public bool AnyNeedsModelView { get; } = anyNeedsModelView;
            public bool AnyNeedsInverseTransposeModelView { get; } = anyNeedsInverseTransposeModelView;
            public bool UsesDynamicPerDrawTextures { get; } = usesDynamicPerDrawTextures;
            public bool UsesForwardPlusBuffers { get; } = usesForwardPlusBuffers;
        }

        private sealed class CompiledPass(
            ShaderPreviewDraw operation,
            ShaderPreviewDraw frameDraw,
            Dictionary<string, NumericsVector4>? ownValuesTarget,
            SceneGpuPass gpu,
            CompiledStage vertex,
            CompiledStage fragment,
            CompiledStage? geometry = null,
            CompiledStage? hull = null,
            CompiledStage? domain = null)
        {
            public ShaderPreviewDraw Operation { get; } = operation;
            public ShaderPreviewDraw FrameDraw { get; } = frameDraw;
            public Dictionary<string, NumericsVector4>? OwnValuesTarget { get; } = ownValuesTarget;
            public SceneGpuPass Gpu { get; } = gpu;
            public CompiledStage Vertex { get; } = vertex;
            public CompiledStage Fragment { get; } = fragment;
            public CompiledStage? Geometry { get; } = geometry;
            public CompiledStage? Hull { get; } = hull;
            public CompiledStage? Domain { get; } = domain;
            public bool HasTessellation => Hull != null && Domain != null;
            public bool AnyNeedsFrameRefresh { get; } = vertex.AnyNeedsFrameRefresh || fragment.AnyNeedsFrameRefresh
                || (geometry?.AnyNeedsFrameRefresh ?? false) || (hull?.AnyNeedsFrameRefresh ?? false) || (domain?.AnyNeedsFrameRefresh ?? false);
            public bool AnyNeedsInverseWorld { get; } = vertex.AnyNeedsInverseWorld || fragment.AnyNeedsInverseWorld
                || (geometry?.AnyNeedsInverseWorld ?? false) || (hull?.AnyNeedsInverseWorld ?? false) || (domain?.AnyNeedsInverseWorld ?? false);
            public bool AnyNeedsModelView { get; } = vertex.AnyNeedsModelView || fragment.AnyNeedsModelView
                || (geometry?.AnyNeedsModelView ?? false) || (hull?.AnyNeedsModelView ?? false) || (domain?.AnyNeedsModelView ?? false);
            public bool AnyNeedsInverseTransposeModelView { get; } = vertex.AnyNeedsInverseTransposeModelView || fragment.AnyNeedsInverseTransposeModelView
                || (geometry?.AnyNeedsInverseTransposeModelView ?? false) || (hull?.AnyNeedsInverseTransposeModelView ?? false) || (domain?.AnyNeedsInverseTransposeModelView ?? false);
            public bool UsesDynamicPerDrawTextures { get; } = vertex.UsesDynamicPerDrawTextures || fragment.UsesDynamicPerDrawTextures
                || (geometry?.UsesDynamicPerDrawTextures ?? false) || (hull?.UsesDynamicPerDrawTextures ?? false) || (domain?.UsesDynamicPerDrawTextures ?? false);
            public bool UsesForwardPlusBuffers { get; } = vertex.UsesForwardPlusBuffers || fragment.UsesForwardPlusBuffers
                || (geometry?.UsesForwardPlusBuffers ?? false) || (hull?.UsesForwardPlusBuffers ?? false) || (domain?.UsesForwardPlusBuffers ?? false);
            public bool UsesPerDrawSpecCube { get; } =
                StageUsesPerDrawSpecCube(vertex) || StageUsesPerDrawSpecCube(fragment)
                || (geometry != null && StageUsesPerDrawSpecCube(geometry))
                || (hull != null && StageUsesPerDrawSpecCube(hull))
                || (domain != null && StageUsesPerDrawSpecCube(domain));
            public bool UsesPerDrawLightmap { get; } =
                StageUsesPerDrawLightmap(vertex) || StageUsesPerDrawLightmap(fragment)
                || (geometry != null && StageUsesPerDrawLightmap(geometry))
                || (hull != null && StageUsesPerDrawLightmap(hull))
                || (domain != null && StageUsesPerDrawLightmap(domain));
            public bool UsesReceiveShadows { get; } =
                StageUsesReceiveShadows(vertex) || StageUsesReceiveShadows(fragment)
                || (geometry != null && StageUsesReceiveShadows(geometry))
                || (hull != null && StageUsesReceiveShadows(hull))
                || (domain != null && StageUsesReceiveShadows(domain));
            public CompiledPass? InstancedPass { get; set; }
            public int MaxBatchInstances { get; init; }
            public bool HasPerInstanceRenderingLayer { get; init; }
            public bool HasPerInstanceLightmapST { get; init; }
            public bool RequiresSameRenderingLayer { get; init; }
            public bool RequiresSameLightmapST { get; init; }
            public bool HasScalarUrpLightIndices { get; init; }
            public bool HasScalarBuiltInVertexLights { get; init; }

            private static bool StageUsesPerDrawSpecCube(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1) return true;
                }
                var perDraw = stage.PerDrawBuffers;
                for (int i = 0; i < perDraw.Length; i++)
                {
                    var vectors = perDraw[i].PerDrawVectors;
                    if (vectors == null) continue;
                    for (int v = 0; v < vectors.Length; v++)
                    {
                        if (vectors[v].Kind is PerDrawVectorKind.SpecCube0Hdr or PerDrawVectorKind.SpecCube0BoxMin
                            or PerDrawVectorKind.SpecCube0BoxMax or PerDrawVectorKind.SpecCube0ProbePosition
                            or PerDrawVectorKind.SpecCube0Rotation
                            or PerDrawVectorKind.SpecCube1Hdr or PerDrawVectorKind.SpecCube1BoxMin
                            or PerDrawVectorKind.SpecCube1BoxMax or PerDrawVectorKind.SpecCube1ProbePosition
                            or PerDrawVectorKind.SpecCube1Rotation)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            private static bool StageUsesPerDrawLightmap(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind is DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        return true;
                    }
                }
                var perDraw = stage.PerDrawBuffers;
                for (int i = 0; i < perDraw.Length; i++)
                {
                    var vectors = perDraw[i].PerDrawVectors;
                    if (vectors == null) continue;
                    for (int v = 0; v < vectors.Length; v++)
                    {
                        if (vectors[v].Kind is PerDrawVectorKind.LightmapST or PerDrawVectorKind.LightmapHdr)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            private static bool StageUsesReceiveShadows(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind == DynamicTextureKind.ScreenSpaceShadowMap) return true;
                }
                var perDraw = stage.PerDrawBuffers;
                for (int i = 0; i < perDraw.Length; i++)
                {
                    if (perDraw[i].HasMainLightShadowParams) return true;
                }
                return false;
            }

            public bool AnyTextureHasKind(DynamicTextureKind kind) => AnyTextureHasKind(kind, kind);

            public bool AnyTextureHasKind(DynamicTextureKind first, DynamicTextureKind last)
            {
                return HasKind(Vertex) || HasKind(Fragment) || (Geometry != null && HasKind(Geometry)) ||
                    (Hull != null && HasKind(Hull)) || (Domain != null && HasKind(Domain));

                bool HasKind(CompiledStage stage)
                {
                    var textures = stage.Textures;
                    for (int i = 0; i < textures.Length; i++)
                    {
                        if (textures[i].DynamicKind >= first && textures[i].DynamicKind <= last) return true;
                    }
                    return false;
                }
            }
        }

        private static bool TryGetParamByteRange(in SharedBufferParamSpec spec, int alignedSize, out int start, out int end)
        {
            start = spec.Offset;
            if (start < 0 || spec.ArraySize < 1 || spec.Columns is < 1 or > 4 || spec.Rows is < 1 or > 4)
            {
                end = start;
                return false;
            }

            if (spec.IsMatrix)
            {
                int strideBytes = spec.Rows * 16;
                long lastByte = (long)start + (long)strideBytes * (spec.ArraySize - 1) + (spec.Rows - 1) * 16L + spec.Columns * 4L;
                if (lastByte > alignedSize)
                {
                    end = alignedSize;
                    return false;
                }
                end = (int)lastByte;
                return true;
            }

            long vecEnd = (long)start + 16L * (spec.ArraySize - 1) + spec.Columns * 4L;
            if (vecEnd > alignedSize)
            {
                end = alignedSize;
                return false;
            }
            end = (int)vecEnd;
            return true;
        }

        private static bool TryExtractPureGlobalSpecs(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            IReadOnlySet<string>? grabTextures,
            out SharedBufferParamSpec[] specs,
            out bool hasCameraOrGrabTexParam,
            out bool hasUnusedVertexParam)
        {
            specs = Array.Empty<SharedBufferParamSpec>();
            hasCameraOrGrabTexParam = false;
            hasUnusedVertexParam = false;

            if (passDomain == PerFramePassDomain.Private)
            {
                return false;
            }
            if (draw.Matrices is { Count: > 0 }
                || draw.Values is { Count: > 0 }
                || draw.VectorArrays is { Count: > 0 }
                || draw.Inputs is { Count: > 0 }
                || draw.Output != null
                || draw.Geometry != null
                || scene.NoiseSettings != null
                || scene.ImageEffect != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                return false;
            }

            var parameters = buffer.Parameters;
            var specList = new List<SharedBufferParamSpec>(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var param = parameters[i];
                if (ReferenceEquals(param, unusedVertexParameter))
                {
                    hasUnusedVertexParam = true;
                    continue;
                }

                ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out _);
                if (scene.Values.ContainsKey(param.Name) || scene.Values.ContainsKey(canonicalName))
                {
                    return false;
                }

                if (canonicalName is "_TextureSampleAdd" or "_HalfOverCutoff" or "_WaveScale4" or "_WaveOffset" or "_EnvMatrix")
                {
                    return false;
                }

                bool isCamOrGrabTexParam = false;
                if (canonicalName.EndsWith("_TexelSize", StringComparison.Ordinal))
                {
                    string slot = canonicalName[..^"_TexelSize".Length];
                    string texName = draw.TextureSource(slot);
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(texName)
                        || (grabTextures != null && grabTextures.Contains(texName));
                    if (!isCamOrGrabTexParam)
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_ST", StringComparison.Ordinal))
                {
                    string baseName = canonicalName[..^3];
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(baseName)
                        || (grabTextures != null && grabTextures.Contains(baseName));
                    if (!isCamOrGrabTexParam && scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_HDR", StringComparison.Ordinal)
                    && canonicalName is not ("unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" or "_GlossyEnvironmentCubeMap_HDR" or "unity_Lightmap_HDR"))
                {
                    string baseName = canonicalName[..^4];
                    if (scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }

                hasCameraOrGrabTexParam |= isCamOrGrabTexParam;
                specList.Add(new SharedBufferParamSpec(
                    param.Name,
                    param.Offset,
                    param.Type,
                    param.Rows,
                    param.Columns,
                    param.IsMatrix,
                    param.ArraySize,
                    isCamOrGrabTexParam));
            }

            specs = specList.ToArray();
            return true;
        }

        private static SharedPerFrameBufferKey? TryBuildPureGlobalKey(
            ShaderPreviewBuffer buffer,
            int alignedSize,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            bool isLinear,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            if (!TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                out var specs, out _, out _))
            {
                return null;
            }

            var lightsArray = scene.Lights.Count == 0
                ? Array.Empty<ShaderPreviewLight>()
                : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();

            return new SharedPerFrameBufferKey(
                passDomain,
                buffer.Name,
                alignedSize,
                scene.PipelineKind,
                scene.PipelineProvider?.GetType(),
                scene.Geometry,
                scene.UniversalPipeline,
                isLinear,
                scene.SerializedShader,
                isForwardBase,
                isForwardAdd,
                allowSoft,
                scene.AmbientLinear,
                draw.Light,
                lightsArray,
                specs);
        }

        private CompiledStage CompileStage(
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewDraw probeDraw,
            ShaderPreviewStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            (int Slot, int Stride)[] declaredStructured,
            bool isSrp,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> ownedConstantBuffers,
            bool isForwardBase,
            bool isForwardAdd = false,
            IReadOnlySet<string>? grabTextures = null,
            ShaderPreviewProgramKind stageKind = ShaderPreviewProgramKind.Vertex,
            PerFramePassDomain passDomain = PerFramePassDomain.Private,
            bool? isLinear = null)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                throw new NotSupportedException($"pass '{draw.Pass.PassName}' reads structured buffers");
            }

            bool effectiveLinear = isLinear ?? (isSrp || scene.LinearColorSpace);
            var activeCaptures = grabTextures ?? NoCapturedTextures;
            var compiledBuffers = new CompiledConstantBuffer[stage.Buffers.Length];
            var perDrawList = new List<CompiledConstantBuffer>();
            bool anyNeedsFrameRefresh = false;
            bool anyNeedsInverseWorld = false;
            bool anyNeedsModelView = false;
            bool anyNeedsItmv = false;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;

            for (int i = 0; i < stage.Buffers.Length; i++)
            {
                var buffer = stage.Buffers[i];
                int alignedSize = (buffer.Size + 15) & ~15;
                List<PerDrawMatrixSlot>? matrixSlots = null;
                List<PerDrawVectorSlot>? vectorSlots = null;
                List<FramePatchSlot>? framePatchSlots = null;
                List<ShaderPreviewParameter>? unpatchedParams = null;
                bool anyPatched = false;
                bool needsFrameRefresh = false;
                bool needsInverseWorld = false;
                bool needsModelView = false;
                bool needsItmv = false;

                var bufferParams = buffer.Parameters;
                for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                {
                    var param = bufferParams[pIdx];
                    if (ReferenceEquals(param, unusedVertexParameter))
                    {
                        continue;
                    }

                    bool isFramePatched = false;
                    if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matrixKind))
                    {
                        matrixSlots ??= [];
                        matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                        needsInverseWorld |= matrixKind == PerDrawMatrixKind.WorldToObject;
                        needsModelView |= matrixKind is PerDrawMatrixKind.ModelView or PerDrawMatrixKind.ModelViewProjection or PerDrawMatrixKind.InverseTransposeModelView;
                        needsItmv |= matrixKind == PerDrawMatrixKind.InverseTransposeModelView;
                    }
                    else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vectorKind))
                    {
                        vectorSlots ??= [];
                        vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vectorKind));
                    }
                    else
                    {
                        if (TryClassifyFramePatch(param, alignedSize, scene, out var patchKind))
                        {
                            framePatchSlots ??= [];
                            framePatchSlots.Add(new FramePatchSlot(param, patchKind));
                            needsFrameRefresh = true;
                            isFramePatched = true;
                        }
                        else if (IsFrameDependentParameter(param, scene, draw, grabTextures))
                        {
                            needsFrameRefresh = true;
                        }
                    }

                    if (isFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatchedParams = new List<ShaderPreviewParameter>(bufferParams.Length);
                            for (int prev = 0; prev < pIdx; prev++)
                            {
                                if (!ReferenceEquals(bufferParams[prev], unusedVertexParameter))
                                {
                                    unpatchedParams.Add(bufferParams[prev]);
                                }
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatchedParams!.Add(param);
                    }
                }

                ShaderPreviewBuffer? unifiedBindBuffer = anyPatched
                    ? buffer with { Parameters = unpatchedParams!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatchedParams.ToArray() }
                    : null;

                CompiledConstantBuffer compiled;
                if (matrixSlots is { Count: > 0 } || vectorSlots is { Count: > 0 })
                {
                    var matrixSlotArray = matrixSlots?.ToArray();
                    var vectorSlotArray = vectorSlots?.ToArray();
                    var framePatchArray = framePatchSlots?.ToArray();
                    bool isShadowOrLayerOnly = (matrixSlotArray == null || matrixSlotArray.Length == 0)
                        && vectorSlotArray is { Length: > 0 }
                        && vectorSlotArray.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
                    var pureGlobalKey = isShadowOrLayerOnly
                        ? TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                            passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures)
                        : null;

                    if (isShadowOrLayerOnly && pureGlobalKey != null)
                    {
                        if (!_sharedShadowLayerGroups.TryGetValue(pureGlobalKey, out var slGroup))
                        {
                            var slBase = new byte[alignedSize];
                            var slScratch = new byte[alignedSize];
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    slBase,
                                    scene,
                                    probeDraw,
                                    buffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter);
                            }
                            slGroup = new SharedShadowLayerBufferGroup(slBase, slScratch);
                            _sharedShadowLayerGroups.Add(pureGlobalKey, slGroup);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuffer: default,
                            slGroup.BaseData,
                            slGroup.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedShadowLayer: slGroup);
                        perDrawList.Add(compiled);
                    }
                    else if (!isShadowOrLayerOnly && TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                        out var spSpecs, out bool spHasCamOrGrabTex, out bool spHasUnusedVertex))
                    {
                        var lightsArray = scene.Lights.Count == 0
                            ? Array.Empty<ShaderPreviewLight>()
                            : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();
                        var bucketKey = new SharedPerDrawBucketKey(
                            passDomain,
                            buffer.Name,
                            alignedSize,
                            scene.PipelineKind,
                            scene.PipelineProvider?.GetType(),
                            scene.Geometry,
                            scene.UniversalPipeline,
                            effectiveLinear,
                            scene.SerializedShader,
                            isForwardBase,
                            isForwardAdd,
                            allowSoft,
                            scene.AmbientLinear,
                            draw.Light,
                            lightsArray);

                        bool canMergeSubsets = !spHasCamOrGrabTex && !spHasUnusedVertex;
                        var paramEntries = new List<SharedPerDrawParamEntry>(spSpecs.Length);
                        int specIdx = 0;
                        for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                        {
                            var param = bufferParams[pIdx];
                            if (ReferenceEquals(param, unusedVertexParameter))
                            {
                                continue;
                            }
                            var spec = spSpecs[specIdx++];
                            if (!TryGetParamByteRange(in spec, alignedSize, out int pStart, out int pEnd))
                            {
                                canMergeSubsets = false;
                            }
                            PerDrawMatrixSlot? pMatrix = null;
                            PerDrawVectorSlot? pVector = null;
                            FramePatchSlot? pPatch = null;
                            bool pIsPatched = false;
                            if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var mKind))
                            {
                                pMatrix = new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, mKind);
                            }
                            else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vKind))
                            {
                                pVector = new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vKind);
                            }
                            else if (TryClassifyFramePatch(param, alignedSize, scene, out var fpKind))
                            {
                                pPatch = new FramePatchSlot(param, fpKind);
                                pIsPatched = true;
                            }

                            if (canMergeSubsets)
                            {
                                for (int prev = 0; prev < paramEntries.Count; prev++)
                                {
                                    var prevEntry = paramEntries[prev];
                                    if (pStart < prevEntry.End && prevEntry.Start < pEnd && spec != prevEntry.Spec)
                                    {
                                        canMergeSubsets = false;
                                        break;
                                    }
                                }
                            }
                            paramEntries.Add(new SharedPerDrawParamEntry(spec, param, pStart, pEnd, pMatrix, pVector, pPatch, pIsPatched));
                        }

                        if (!_sharedPerDrawBuffers.TryGetValue(bucketKey, out var bucketList))
                        {
                            bucketList = [];
                            _sharedPerDrawBuffers.Add(bucketKey, bucketList);
                        }

                        SharedPerDrawBufferEntry? sharedPerDraw = null;
                        if (canMergeSubsets)
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (bucketList[bIdx].IsCompatibleWith(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }
                        else
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (!bucketList[bIdx].CanMerge && bucketList[bIdx].HasExactSpecs(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }

                        if (sharedPerDraw != null)
                        {
                            if (canMergeSubsets && sharedPerDraw.MergeFrom(paramEntries, needsFrameRefresh))
                            {
                                sharedPerDraw.LastUploadedDrawSeq = 0;
                                if (sharedPerDraw.NeedsFrameRefresh)
                                {
                                    sharedPerDraw.BaseLastUpdatedFrameId = 0;
                                }
                                else
                                {
                                    ShaderPreviewService.BindConstantsInto(
                                        sharedPerDraw.BaseData,
                                        scene,
                                        probeDraw,
                                        sharedPerDraw.MergedBuffer,
                                        NumericsMatrix4x4.Identity,
                                        ProbeProjection,
                                        NumericsVector3.Zero,
                                        ProbeTargetSize,
                                        activeCaptures,
                                        0f,
                                        0f,
                                        null,
                                        null,
                                        null,
                                        null,
                                        unusedVertexParameter: null);
                                }
                            }
                        }
                        else
                        {
                            var spBase = new byte[alignedSize];
                            var spScratch = new byte[alignedSize];
                            sharedPerDraw = new SharedPerDrawBufferEntry(
                                buffer.Name,
                                buffer.Slot,
                                alignedSize,
                                spBase,
                                spScratch,
                                gpuBuffer: default,
                                canMergeSubsets,
                                needsFrameRefresh,
                                paramEntries);
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    spBase,
                                    scene,
                                    probeDraw,
                                    sharedPerDraw.MergedBuffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter: null);
                            }
                            sharedPerDraw.GpuBuffer = _device.CreateBuffer<byte>(spBase, PreviewBufferKind.Constant, mutable: true);
                            bucketList.Add(sharedPerDraw);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            sharedPerDraw.GpuBuffer,
                            sharedPerDraw.BaseData,
                            sharedPerDraw.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedPerDraw: sharedPerDraw);
                        perDrawList.Add(compiled);
                    }
                    else
                    {
                        var baseData = new byte[alignedSize];
                        if (!needsFrameRefresh)
                        {
                            ShaderPreviewService.BindConstantsInto(
                                baseData,
                                scene,
                                probeDraw,
                                buffer,
                                NumericsMatrix4x4.Identity,
                                ProbeProjection,
                                NumericsVector3.Zero,
                                ProbeTargetSize,
                                activeCaptures,
                                0f,
                                0f,
                                null,
                                null,
                                null,
                                null,
                                unusedVertexParameter);
                        }

                        var scratchData = new byte[alignedSize];
                        bool isPureRenderingLayerOnly = !needsFrameRefresh
                            && (matrixSlotArray == null || matrixSlotArray.Length == 0)
                            && vectorSlotArray is { Length: > 0 }
                            && vectorSlotArray.All(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
                        if (isPureRenderingLayerOnly)
                        {
                            for (int s = 0; s < vectorSlotArray!.Length; s++)
                            {
                                WriteUInt32VectorRaw(baseData, vectorSlotArray[s].Offset, vectorSlotArray[s].Columns, 1u);
                            }
                        }

                        GpuBufferHandle gpuBuf;
                        if (!isShadowOrLayerOnly && passDomain != PerFramePassDomain.Private)
                        {
                            gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                        }
                        else
                        {
                            gpuBuf = _device.CreateBuffer<byte>(baseData, PreviewBufferKind.Constant, mutable: true);
                            ownedConstantBuffers.Add(gpuBuf);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuf,
                            baseData,
                            scratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer);
                        if (isPureRenderingLayerOnly)
                        {
                            compiled.HasUploadedStaticState = true;
                            compiled.LastUploadedRenderingLayerMask = 1u;
                        }
                        perDrawList.Add(compiled);
                    }
                }
                else if (needsFrameRefresh)
                {
                    var pureGlobalKey = TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                        passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures);
                    if (pureGlobalKey != null)
                    {
                        if (!_sharedPerFrameBuffers.TryGetValue(pureGlobalKey, out var sharedEntry))
                        {
                            var scratchData = new byte[alignedSize];
                            var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                            sharedEntry = new SharedPerFrameBufferEntry(gpuBuf, scratchData);
                            _sharedPerFrameBuffers.Add(pureGlobalKey, sharedEntry);
                        }
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            sharedEntry.GpuBuffer,
                            baseData: null,
                            sharedEntry.ScratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchSlots?.ToArray(),
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer,
                            sharedPerFrame: sharedEntry);
                    }
                    else
                    {
                        var scratchData = new byte[alignedSize];
                        var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                        ownedConstantBuffers.Add(gpuBuf);
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            gpuBuf,
                            baseData: null,
                            scratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchSlots?.ToArray(),
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer);
                    }
                }
                else
                {
                    var staticData = ShaderPreviewService.BindConstants(
                        scene,
                        probeDraw,
                        buffer,
                        NumericsMatrix4x4.Identity,
                        ProbeProjection,
                        NumericsVector3.Zero,
                        ProbeTargetSize,
                        activeCaptures,
                        0f,
                        0f,
                        null,
                        null,
                        null,
                        null,
                        unusedVertexParameter);
                    var gpuBuf = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
                    ownedConstantBuffers.Add(gpuBuf);
                    compiled = new CompiledConstantBuffer(
                        buffer,
                        buffer.Slot,
                        BufferUpdateFrequency.Static,
                        needsFrameRefresh: false,
                        gpuBuf,
                        baseData: null,
                        scratchData: null,
                        perDrawMatrices: null,
                        perDrawVectors: null,
                        framePatches: null,
                        needsInverseWorld: false,
                        needsModelView: false,
                        needsInverseTransposeModelView: false);
                }

                compiledBuffers[i] = compiled;
                anyNeedsFrameRefresh |= needsFrameRefresh;
                anyNeedsInverseWorld |= needsInverseWorld;
                anyNeedsModelView |= needsModelView;
                anyNeedsItmv |= needsItmv;
            }

            bool usesDynamicPerDrawTextures = false;
            var compiledTextures = new CompiledTextureBinding[stage.Textures.Length];
            for (int i = 0; i < stage.Textures.Length; i++)
            {
                var binding = stage.Textures[i];
                string name = draw.TextureSource(binding.Name);
                if (grabTextures != null && grabTextures.Contains(name))
                {
                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        DynamicTextureKind.CameraOpaque,
                        StaticTexture: default);
                }
                else if (scene.CameraTextures.Contains(name))
                {
                    if (!isSrp)
                    {
                        throw new NotSupportedException($"texture '{binding.Name}' is provided by the camera");
                    }
                    var kind = !ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraOpaque
                        : binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray ? DynamicTextureKind.CameraDepthArray
                        : DynamicTextureKind.CameraDepth;
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.HdrpSettings is { Decals: true } && binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray
                    && name is "_DBufferTexture0" or "_DBufferTexture1" or "_DBufferTexture2" or "_DBufferTexture3")
                {
                    var kind = (DynamicTextureKind)((int)DynamicTextureKind.HdrpDBuffer0 + name[^1] - '0');
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.UniversalPipeline && TryMapUrpStageTexture(name, binding.Dimension, out var urpDynKind))
                {
                    if (urpDynKind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                    {
                        _decalInputs.Add(urpDynKind);
                        compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, urpDynKind, default);
                    }
                    else
                    {
                        ShaderPreviewRenderer.GpuTexture gpuTex = default;
                        if (materialTextures.TryGetValue(name, out var existingTex))
                        {
                            gpuTex = existingTex;
                        }
                        else if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        if (urpDynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1)
                        {
                            usesDynamicPerDrawTextures = true;
                        }
                        compiledTextures[i] = new CompiledTextureBinding(
                            binding.Slot,
                            binding.SamplerSlot,
                            urpDynKind,
                            StaticTexture: gpuTex);
                    }
                }
                else
                {
                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind);
                    ShaderPreviewRenderer.GpuTexture gpuTex = default;
                    if (!materialTextures.TryGetValue(name, out gpuTex))
                    {
                        if (scene.Textures.TryGetValue(name, out var texture))
                        {
                            gpuTex = GetOrUploadSharedTexture(texture, name);
                            materialTextures.Add(name, gpuTex);
                        }
                        else if (dynKind is not DynamicTextureKind.SpecCube1)
                        {
                            throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                        }
                    }

                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                        or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        usesDynamicPerDrawTextures = true;
                    }

                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        dynKind,
                        StaticTexture: gpuTex);
                }
            }

            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    // Reversed-Z scene rendering requires GEqual + BorderZero for shadow comparison samplers.
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter,
                        binding.Wrap,
                        Comparison: binding.IsComparison,
                        ComparisonFunc: binding.IsComparison ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                        BorderZero: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }
                compiledSamplers[i] = new CompiledSamplerBinding(binding.Slot, sampler);
            }

            bool usesForwardPlusBuffers = false;
            var structuredList = new List<CompiledStructuredBinding>(stage.StructuredBuffers.Length + declaredStructured.Length);
            HashSet<int>? boundSbSlots = null;
            for (int i = 0; i < stage.StructuredBuffers.Length; i++)
            {
                var binding = stage.StructuredBuffers[i];
                boundSbSlots ??= [];
                if (!boundSbSlots.Add(binding.Slot))
                {
                    continue;
                }

                int declaredStride = FindStructuredStride(declaredStructured, binding.Slot);
                GpuBufferHandle sbHandle;
                if ((draw.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                     scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                    sbData != null)
                {
                    sbHandle = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                }
                else
                {
                    sbHandle = GetOrCreateDefaultStructuredBuffer(declaredStride > 0 ? declaredStride : 16);
                }

                var dynSbKind = ClassifyDynamicStructuredBuffer(binding.Name, scene.PipelineKind, declaredStride);
                if (dynSbKind is DynamicStructuredKind.AdditionalLights
                    or DynamicStructuredKind.ForwardPlusZBins
                    or DynamicStructuredKind.ForwardPlusTiles)
                {
                    usesForwardPlusBuffers = true;
                }

                structuredList.Add(new CompiledStructuredBinding(binding.Slot, declaredStride, dynSbKind, sbHandle));
            }

            if (isSrp && declaredStructured.Length > 0)
            {
                for (int i = 0; i < declaredStructured.Length; i++)
                {
                    var decl = declaredStructured[i];
                    boundSbSlots ??= [];
                    if (boundSbSlots.Add(decl.Slot))
                    {
                        structuredList.Add(new CompiledStructuredBinding(
                            decl.Slot,
                            decl.Stride,
                            DynamicStructuredKind.None,
                            GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16)));
                    }
                }
            }

            return new CompiledStage(
                compiledBuffers,
                perDrawList.ToArray(),
                compiledTextures,
                compiledSamplers,
                structuredList.ToArray(),
                anyNeedsFrameRefresh,
                anyNeedsInverseWorld,
                anyNeedsModelView,
                anyNeedsItmv,
                usesDynamicPerDrawTextures,
                usesForwardPlusBuffers);
        }

        private static bool TryMapUrpStageTexture(
            string name,
            ShaderPreviewTextureDimension dimension,
            out DynamicTextureKind kind)
        {
            kind = ShaderPreviewService.ClassifyUrpDynamicTexture(name, dimension) switch
            {
                UrpDynamicTextureKind.UrpDBuffer0 => DynamicTextureKind.UrpDBuffer0,
                UrpDynamicTextureKind.UrpDBuffer1 => DynamicTextureKind.UrpDBuffer1,
                UrpDynamicTextureKind.UrpDBuffer2 => DynamicTextureKind.UrpDBuffer2,
                UrpDynamicTextureKind.CameraNormalsTexture => DynamicTextureKind.UrpCameraNormals,
                UrpDynamicTextureKind.RenderingLayersTexture => DynamicTextureKind.UrpRenderingLayers,
                UrpDynamicTextureKind.ScreenSpaceOcclusion => DynamicTextureKind.UrpScreenSpaceOcclusion,
                UrpDynamicTextureKind.SpecCube0 => DynamicTextureKind.SpecCube0,
                UrpDynamicTextureKind.SpecCube1 => DynamicTextureKind.SpecCube1,
                UrpDynamicTextureKind.GlossyEnvironmentCube => DynamicTextureKind.GlossyEnvironmentCube,
                UrpDynamicTextureKind.ReflectionProbeAtlas => DynamicTextureKind.ReflectionProbeAtlas,
                _ => DynamicTextureKind.None
            };
            return kind != DynamicTextureKind.None;
        }

        private static DynamicTextureKind ClassifyDynamicTexture(
            string name,
            ShaderPreviewTextureDimension dimension,
            RenderPipelineKind pipelineKind)
        {
            if (pipelineKind == RenderPipelineKind.Hdrp)
            {
                if (dimension == ShaderPreviewTextureDimension.Texture2D
                    && name is "_ExposureTexture" or "_PrevExposureTexture")
                {
                    return DynamicTextureKind.HdrpExposure;
                }
                if (dimension == ShaderPreviewTextureDimension.TextureCubeArray
                    && name is "_SkyTexture" or "_EnvCubemapTextures")
                {
                    return DynamicTextureKind.HdrpSkyCubeArray;
                }
                if (dimension == ShaderPreviewTextureDimension.Cube && name == "_SkyTexture")
                {
                    return DynamicTextureKind.HdrpSkyCube;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_ShadowmapCascadeAtlas")
                {
                    return DynamicTextureKind.HdrpCascadeShadowAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_ShadowmapAtlas")
                {
                    return DynamicTextureKind.HdrpPunctualShadowAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2DArray && name == HdrpRenderPipelineProvider.DecalPrepassTextureName)
                {
                    return DynamicTextureKind.HdrpDecalPrepass;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_CookieAtlas")
                {
                    return DynamicTextureKind.HdrpCookieAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2DArray && name == "_AmbientOcclusionTexture")
                {
                    return DynamicTextureKind.HdrpAmbientOcclusion;
                }
            }
            else if (pipelineKind == RenderPipelineKind.Urp && TryMapUrpStageTexture(name, dimension, out var urpKind))
            {
                return urpKind;
            }

            if (dimension == ShaderPreviewTextureDimension.Cube)
            {
                return name switch
                {
                    "unity_SpecCube0" => DynamicTextureKind.SpecCube0,
                    "unity_SpecCube1" => DynamicTextureKind.SpecCube1,
                    "_GlossyEnvironmentCubeMap" => DynamicTextureKind.GlossyEnvironmentCube,
                    _ => DynamicTextureKind.None
                };
            }

            if (dimension == ShaderPreviewTextureDimension.Texture2D)
            {
                return name switch
                {
                    "urp_ReflProbes_Atlas" => DynamicTextureKind.ReflectionProbeAtlas,
                    "_MainLightShadowmapTexture" => DynamicTextureKind.MainLightShadowMap,
                    "_ShadowMapTexture" or "_ScreenSpaceShadowmapTexture" => DynamicTextureKind.ScreenSpaceShadowMap,
                    "unity_Lightmap" => DynamicTextureKind.Lightmap,
                    "unity_LightmapInd" => DynamicTextureKind.LightmapDir,
                    "unity_ShadowMask" => DynamicTextureKind.ShadowMask,
                    _ => DynamicTextureKind.None
                };
            }

            return DynamicTextureKind.None;
        }

        private static DynamicStructuredKind ClassifyDynamicStructuredBuffer(
            string name,
            RenderPipelineKind pipelineKind,
            int declaredStride) => name switch
        {
            "_AdditionalLightsBuffer" => DynamicStructuredKind.AdditionalLights,
            "urp_ZBinBuffer" => DynamicStructuredKind.ForwardPlusZBins,
            "urp_TileBuffer" => DynamicStructuredKind.ForwardPlusTiles,
            "_DirectionalLightDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17
                => DynamicStructuredKind.HdrpDirectionalLights,
            "_HDDirectionalShadowData" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14
                => DynamicStructuredKind.HdrpDirectionalShadowData,
            "_HDShadowDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17
                => DynamicStructuredKind.HdrpShadowDatas,
            "_LightDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride
                => DynamicStructuredKind.HdrpPunctualLights,
            _ => DynamicStructuredKind.None
        };

        private static bool TryClassifyPerDrawMatrix(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool allowSoft,
            bool isForwardAdd,
            out PerDrawMatrixKind kind)
        {
            kind = default;
            if (!param.IsMatrix || param.ArraySize < 1 || param.Type is not (0 or 3))
            {
                return false;
            }
            if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4 ||
                (!allowSoft && (param.Rows != 4 || param.Columns != 4)))
            {
                return false;
            }
            int strideBytes = param.Rows * 16;
            if (param.Offset < 0 || param.Offset > alignedBufferSize - strideBytes)
            {
                return false;
            }

            // Support both non-instanced per-draw matrices and 1-instance INSTANCING_ON arrays / unfolded structs at element [0].
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out bool isStructElement0);
            if (!isStructElement0)
            {
                return false;
            }

            switch (canonicalName)
            {
                case "_Object2World":
                case "unity_ObjectToWorld":
                case "unity_MatrixPreviousM":
                    kind = PerDrawMatrixKind.ObjectToWorld;
                    return true;
                case "_World2Object":
                case "unity_WorldToObject":
                case "unity_MatrixPreviousMI":
                    kind = PerDrawMatrixKind.WorldToObject;
                    return true;
                case "glstate_matrix_modelview0":
                case "unity_MatrixMV":
                    kind = PerDrawMatrixKind.ModelView;
                    return true;
                case "glstate_matrix_mvp":
                case "unity_MatrixMVP":
                    kind = PerDrawMatrixKind.ModelViewProjection;
                    return true;
                case "glstate_matrix_invtrans_modelview0":
                case "unity_MatrixITMV":
                    kind = PerDrawMatrixKind.InverseTransposeModelView;
                    return true;
                case "unity_WorldToLight" when isForwardAdd && param.ArraySize == 1:
                case "_LightMatrix0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawMatrixKind.WorldToLight;
                    return true;
                case HdrpRenderPipelineProvider.NormalToWorldUniform when param.ArraySize == 1:
                    kind = PerDrawMatrixKind.HdrpDecalNormalToWorld;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryClassifyPerDrawVector(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            out PerDrawVectorKind kind)
        {
            kind = default;
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out bool isStructElement0);
            if (!isStructElement0)
            {
                return false;
            }

            bool isRenderingLayer = canonicalName is "unity_RenderingLayer" or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform;
            if (param.IsMatrix || (param.Type is not (0 or 3) && !(isRenderingLayer && param.Type is 1 or 5))
                || param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int byteLength = param.Columns * sizeof(float);
            if (param.Offset < 0 || param.ArraySize < 1 || param.Offset + byteLength > alignedBufferSize)
            {
                return false;
            }

            if (param.ArraySize > 1)
            {
                if (isSrp && canonicalName == "unity_LightIndices" && param.ArraySize == 2
                    && param.Offset + (param.ArraySize - 1) * 16 + byteLength <= alignedBufferSize)
                {
                    kind = PerDrawVectorKind.LightIndices;
                    return true;
                }
                if (!isSrp && isForwardBase && canonicalName == "unity_LightColor" && param.ArraySize >= 4
                    && param.Offset + 3 * 16 + byteLength <= alignedBufferSize)
                {
                    kind = PerDrawVectorKind.BuiltInLightColorArray;
                    return true;
                }
            }

            // Element [0] per-draw vectors (covers scalar params and INSTANCING_ON arrays at index 0).
            switch (canonicalName)
            {
                case "_MainLightShadowParams" when isSrp && param.ArraySize == 1:
                    kind = PerDrawVectorKind.MainLightShadowParams;
                    return true;
                case "unity_RenderingLayer" when isSrp:
                    kind = PerDrawVectorKind.RenderingLayer;
                    return true;
                case HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform when isSrp:
                    kind = PerDrawVectorKind.HdrpDecalLayerMask;
                    return true;
                case "unity_WorldTransformParams":
                    kind = PerDrawVectorKind.WorldTransformParams;
                    return true;
                case "unity_LightmapST":
                    kind = PerDrawVectorKind.LightmapST;
                    return true;
                case "unity_Lightmap_HDR":
                    kind = PerDrawVectorKind.LightmapHdr;
                    return true;
                case "unity_LightData" when isSrp:
                    kind = PerDrawVectorKind.LightData;
                    return true;
                case "unity_SpecCube0_HDR":
                    kind = PerDrawVectorKind.SpecCube0Hdr;
                    return true;
                case "unity_SpecCube0_BoxMin":
                    kind = PerDrawVectorKind.SpecCube0BoxMin;
                    return true;
                case "unity_SpecCube0_BoxMax":
                    kind = PerDrawVectorKind.SpecCube0BoxMax;
                    return true;
                case "unity_SpecCube0_ProbePosition":
                    kind = PerDrawVectorKind.SpecCube0ProbePosition;
                    return true;
                case "unity_SpecCube0_Rotation":
                case "unity_SpecCube0_ProbeRotation":
                    kind = PerDrawVectorKind.SpecCube0Rotation;
                    return true;
                case "unity_SpecCube1_HDR":
                    kind = PerDrawVectorKind.SpecCube1Hdr;
                    return true;
                case "unity_SpecCube1_BoxMin":
                    kind = PerDrawVectorKind.SpecCube1BoxMin;
                    return true;
                case "unity_SpecCube1_BoxMax":
                    kind = PerDrawVectorKind.SpecCube1BoxMax;
                    return true;
                case "unity_SpecCube1_ProbePosition":
                    kind = PerDrawVectorKind.SpecCube1ProbePosition;
                    return true;
                case "unity_SpecCube1_Rotation":
                case "unity_SpecCube1_ProbeRotation":
                    kind = PerDrawVectorKind.SpecCube1Rotation;
                    return true;
                case "unity_4LightPosX0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosX0;
                    return true;
                case "unity_4LightPosY0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosY0;
                    return true;
                case "unity_4LightPosZ0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosZ0;
                    return true;
                case "unity_4LightAtten0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightAtten0;
                    return true;
                case "unity_LightColor0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor0;
                    return true;
                case "unity_LightColor1" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor1;
                    return true;
                case "unity_LightColor2" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor2;
                    return true;
                case "unity_LightColor3" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor3;
                    return true;
                case "_WorldSpaceLightPos0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddLightPos;
                    return true;
                case "_LightColor0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddLightColor;
                    return true;
            }

            return false;
        }

        private static bool TryClassifyFramePatch(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            ShaderPreviewScene scene,
            out FramePatchKind kind)
        {
            kind = default;
            if (param.Offset < 0 || param.ArraySize < 1)
            {
                return false;
            }

            if (param.IsMatrix)
            {
                if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4)
                {
                    return false;
                }
                int totalBytes = param.ArraySize * param.Rows * 16;
                if (param.Offset + totalBytes > alignedBufferSize)
                {
                    return false;
                }

                switch (param.Name)
                {
                    case "_MainLightWorldToShadow":
                        kind = FramePatchKind.MainLightWorldToShadow;
                        return true;
                    case "unity_WorldToShadow":
                        kind = FramePatchKind.BuiltInWorldToShadow;
                        return true;
                    case "unity_World2Shadow0" when param.ArraySize == 1:
                        kind = FramePatchKind.BuiltInWorld2Shadow0;
                        return true;
                    default:
                        return false;
                }
            }

            if (param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int vecBytes = (param.ArraySize - 1) * 16 + param.Columns * sizeof(float);
            if (param.Offset + vecBytes > alignedBufferSize)
            {
                return false;
            }

            switch (param.Name)
            {
                case var name when scene.HasHeightFogVolumes && param.ArraySize == 1 && name.StartsWith("AHF_", StringComparison.Ordinal):
                    kind = FramePatchKind.HeightFog;
                    return true;
                case "_MainLightLayerMask" when param.ArraySize == 1:
                    kind = FramePatchKind.MainLightLayerMask;
                    return true;
                case "_AdditionalLightsPosition" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsPosition;
                    return true;
                case "_AdditionalLightsColor" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsColor;
                    return true;
                case "_AdditionalLightsAttenuation" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsAttenuation;
                    return true;
                case "_AdditionalLightsSpotDir" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsSpotDir;
                    return true;
                case "_AdditionalLightsOcclusionProbes" when param.ArraySize > 1:
                case "_AdditionalLightsOcclusionProbeChannels" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsOcclusionProbes;
                    return true;
                case "_AdditionalLightsLayerMasks" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsLayerMasks;
                    return true;
                case "urp_ZBins" when param.ArraySize > 1:
                case "URP_ZBins" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusZBins;
                    return true;
                case "urp_Tiles" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusTiles;
                    return true;
                case "urp_ReflProbes_BoxMin":
                    kind = FramePatchKind.ProbeBoxMin;
                    return true;
                case "urp_ReflProbes_BoxMax":
                    kind = FramePatchKind.ProbeBoxMax;
                    return true;
                case "urp_ReflProbes_ProbePosition":
                    kind = FramePatchKind.ProbePosition;
                    return true;
                case "urp_ReflProbes_MipScaleOffset":
                    kind = FramePatchKind.ProbeMipScaleOffset;
                    return true;
                case "urp_ReflProbes_Rotation":
                    kind = FramePatchKind.ProbeRotation;
                    return true;
                case "urp_ReflProbes_Count" when param.ArraySize == 1:
                    kind = FramePatchKind.ProbeCount;
                    return true;
                case "_FPParams0" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams0;
                    return true;
                case "_FPParams1" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams1;
                    return true;
                case "_FPParams2" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams2;
                    return true;
                case "_DirectionalLightCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDirectionalLightCount;
                    return true;
                case "_WorldDirectionalLightCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpWorldDirectionalLightCount;
                    return true;
                case "_IndirectDiffuseLightingMultiplier" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpIndirectDiffuseMultiplier;
                    return true;
                case "_IndirectDiffuseLightingLayers" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpIndirectDiffuseLayers;
                    return true;
                case "_ReflectionLightingMultiplier" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpReflectionMultiplier;
                    return true;
                case "_ReflectionLightingLayers" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpReflectionLayers;
                    return true;
                case "_EnvLightSkyEnabled" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnvLightSkyEnabled;
                    return true;
                case "_EnableSkyReflection" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnableSkyReflection;
                    return true;
                case HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCascadeShadowAtlasSize;
                    return true;
                case HdrpRenderPipelineProvider.ShadowAtlasSizeUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpShadowAtlasSize;
                    return true;
                case HdrpRenderPipelineProvider.CascadeShadowCountUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCascadeShadowCount;
                    return true;
                case HdrpRenderPipelineProvider.DirectionalShadowIndexUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDirectionalShadowIndex;
                    return true;
                case HdrpRenderPipelineProvider.EnableDecalLayersUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnableDecalLayers;
                    return true;
                case "_FogEnabled" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogEnabled;
                    return true;
                case "_FogColorMode" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogColorMode;
                    return true;
                case "_FogColor" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogColor;
                    return true;
                case "_HeightFogBaseHeight" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseHeight;
                    return true;
                case "_HeightFogExponents" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogExponents;
                    return true;
                case "_HeightFogBaseExtinction" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseExtinction;
                    return true;
                case "_HeightFogBaseScattering" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseScattering;
                    return true;
                case "_MaxFogDistance" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpMaxFogDistance;
                    return true;
                case "_MipFogParameters" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpMipFogParameters;
                    return true;
                case "_ShapeParamsAndMaxScatterDists" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpShapeParamsAndMaxScatterDists;
                    return true;
                case "_TransmissionTintsAndFresnel0" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpTransmissionTintsAndFresnel0;
                    return true;
                case "_WorldScalesAndFilterRadiiAndThicknessRemaps" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpWorldScalesAndThicknessRemaps;
                    return true;
                case "_DualLobeAndDiffusePower" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpDualLobeAndDiffusePower;
                    return true;
                case "_DiffusionProfileHashTable" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpDiffusionProfileHashTable;
                    return true;
                case "_DiffusionProfileCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDiffusionProfileCount;
                    return true;
                case "_TexturingModeFlags" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpTexturingModeFlags;
                    return true;
                case "_TransmissionFlags" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpTransmissionFlags;
                    return true;
                case "_CookieAtlasSize" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCookieAtlasSize;
                    return true;
                case "_CookieAtlasData" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCookieAtlasData;
                    return true;
                case "_AmbientOcclusionParam" when scene.PipelineKind is RenderPipelineKind.Hdrp or RenderPipelineKind.Urp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpAmbientOcclusionParam;
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsFrameDependentParameter(
            ShaderPreviewParameter param,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            IReadOnlySet<string>? grabTextures = null)
        {
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string name, out _);
            if (param.IsMatrix)
            {
                return name is not (
                    "unity_ProbeVolumeWorldToObject"
                    or "_MainLightWorldToLight"
                    or "_MainLightCookieMatrix"
                    or "_GUIClipTextureMatrix"
                    or "unity_GUIClipTextureMatrix"
                    or "unity_MatrixPreviousM"
                    or "unity_MatrixPreviousMI");
            }

            if (name is
                "_WorldSpaceCameraPos"
                or "_ScreenParams"
                or "_ScaledScreenParams"
                or "_ScreenSize"
                or "_ProjectionParams"
                or "_ZBufferParams"
                or "unity_OrthoParams"
                or "_MainLightPosition"
                or "_MainLightColor"
                or "_MainLightLayerMask"
                or "_MainLightOcclusionProbes"
                or "_MainLightOcclusionProbesChannel"
                or "_MainLightShadowParams"
                or "_MainLightShadowmapSize"
                or "_MainLightShadowOffset0"
                or "_MainLightShadowOffset1"
                or "_MainLightShadowOffset2"
                or "_MainLightShadowOffset3"
                or "_CascadeShadowSplitSpheres0"
                or "_CascadeShadowSplitSpheres1"
                or "_CascadeShadowSplitSpheres2"
                or "_CascadeShadowSplitSpheres3"
                or "_CascadeShadowSplitSphereRadii"
                or "_ShadowBias"
                or "_LightDirection"
                or "_LightPosition"
                or "unity_LightShadowBias"
                or "_LightShadowData"
                or "unity_ShadowFadeCenterAndType"
                or "_LightSplitsNear"
                or "_LightSplitsFar"
                or "_SubtractiveShadowColor"
                or "_AdditionalLightsCount"
                or "_AdditionalLightsPosition"
                or "_AdditionalLightsColor"
                or "_AdditionalLightsAttenuation"
                or "_AdditionalLightsSpotDir"
                or "_AdditionalLightsOcclusionProbes"
                or "_AdditionalLightsOcclusionProbeChannels"
                or "_AdditionalLightsLayerMasks"
                or "_FPParams0"
                or "_FPParams1"
                or "_FPParams2"
                or "urp_ZBins"
                or "URP_ZBins"
                or "urp_Tiles"
                or "urp_ReflProbes_BoxMin"
                or "urp_ReflProbes_BoxMax"
                or "urp_ReflProbes_ProbePosition"
                or "urp_ReflProbes_MipScaleOffset"
                or "urp_ReflProbes_Rotation"
                or "urp_ReflProbes_Count"
                or "unity_RenderingLayer"
                or "unity_LightData"
                or "unity_LightIndices"
                or "unity_4LightPosX0"
                or "unity_4LightPosY0"
                or "unity_4LightPosZ0"
                or "unity_4LightAtten0"
                or "unity_FogParams"
                or "unity_FogColor"
                or "unity_SpecCube0_HDR"
                or "unity_SpecCube0_BoxMin"
                or "unity_SpecCube0_BoxMax"
                or "unity_SpecCube0_ProbePosition"
                or "unity_SpecCube0_Rotation"
                or "unity_SpecCube0_ProbeRotation"
                or "unity_SpecCube1_HDR"
                or "unity_SpecCube1_BoxMin"
                or "unity_SpecCube1_BoxMax"
                or "unity_SpecCube1_ProbePosition"
                or "unity_SpecCube1_Rotation"
                or "unity_SpecCube1_ProbeRotation"
                or "_GlossyEnvironmentCubeMap_HDR"
                or "unity_Lightmap_HDR"
                or "unity_LightmapST"
                or "unity_LightmapFade"
                or "_WorldSpaceLightPos0"
                or "_LightColor0"
                or "unity_SHAr"
                or "unity_SHAg"
                or "unity_SHAb"
                or "unity_SHBr"
                or "unity_SHBg"
                or "unity_SHBb"
                or "unity_SHC"
                or "unity_AmbientSky"
                or "unity_AmbientEquator"
                or "unity_AmbientGround"
                or "glstate_lightmodel_ambient"
                or "UNITY_LIGHTMODEL_AMBIENT"
                or "_GlossyEnvironmentColor"
                or "glossyEnvironmentColor"
                or "unity_IndirectSpecColor"
                or "_Time"
                or "_TimeParameters"
                or "_LastTimeParameters"
                or "_SinTime"
                or "_CosTime"
                or "unity_DeltaTime"
                or "_WaveOffset"
                or "_WaveAndDistance"
                or "_CameraPosition"
                or "_CameraDirection"
                or "_CameraRight"
                or "_CameraUp"
                or "_TreeBillboardCameraRight"
                or "_TreeBillboardCameraUp"
                or "_TreeBillboardCameraFront"
                or "_TreeBillboardCameraPos"
                or "_CameraWS"
                or "_HeightParams"
                or "_SunPosition"
                or "_SunColor"
                or "_SunColor1"
                or "_SunDir"
                or "_SunDirection"
                or "_CurveParams"
                or "_Screen"
                or "_Phase"
                or "_ProjInfo"
                or "_PixelsPerMeterAtOneMeter"
                or "CameraFoward")
            {
                return true;
            }

            if (name.StartsWith("unity_LightPosition", StringComparison.Ordinal)
                || name.StartsWith("unity_LightColor", StringComparison.Ordinal))
            {
                return true;
            }

            if (scene.PipelineKind is RenderPipelineKind.Hdrp or RenderPipelineKind.Urp && name == "_AmbientOcclusionParam")
            {
                return true;
            }

            if (scene.PipelineKind == RenderPipelineKind.Hdrp && name is
                "_ViewForward"
                or "_FrustumPlanes"
                or "_ShadowFrustumPlanes"
                or "_DirectionalLightCount"
                or "_WorldDirectionalLightCount"
                or "_IndirectDiffuseLightingMultiplier"
                or "_IndirectDiffuseLightingLayers"
                or "_ReflectionLightingMultiplier"
                or "_ReflectionLightingLayers"
                or "_EnvLightSkyEnabled"
                or "_EnableSkyReflection"
                or HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform
                or HdrpRenderPipelineProvider.ShadowAtlasSizeUniform
                or HdrpRenderPipelineProvider.CascadeShadowCountUniform
                or HdrpRenderPipelineProvider.DirectionalShadowIndexUniform
                or HdrpRenderPipelineProvider.EnableDecalLayersUniform
                or "_FogEnabled"
                or "_FogColorMode"
                or "_FogColor"
                or "_HeightFogBaseHeight"
                or "_HeightFogExponents"
                or "_HeightFogBaseExtinction"
                or "_HeightFogBaseScattering"
                or "_MaxFogDistance"
                or "_MipFogParameters"
                or "_ShapeParamsAndMaxScatterDists"
                or "_TransmissionTintsAndFresnel0"
                or "_WorldScalesAndFilterRadiiAndThicknessRemaps"
                or "_DualLobeAndDiffusePower"
                or "_DiffusionProfileHashTable"
                or "_DiffusionProfileCount"
                or "_TexturingModeFlags"
                or "_TransmissionFlags"
                or "_CookieAtlasSize"
                or "_CookieAtlasData"
                or "_NumTileFtplX"
                or "_NumTileFtplY"
                or "_NumTileClusteredX"
                or "_NumTileClusteredY"
                or "_PostProcessScreenSize"
                or "_CoarseStencilBufferSize")
            {
                return true;
            }

            if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            {
                string slot = name[..^"_TexelSize".Length];
                string textureName = draw.TextureSource(slot);
                if (scene.CameraTextures.Contains(textureName) || (grabTextures != null && grabTextures.Contains(textureName)))
                {
                    return true;
                }
            }

            if (name.EndsWith("_ST", StringComparison.Ordinal))
            {
                string baseName = name[..^3];
                if (scene.CameraTextures.Contains(baseName) || (grabTextures != null && grabTextures.Contains(baseName)))
                {
                    return true;
                }
            }

            if (scene.PipelineKind is RenderPipelineKind.CustomSrp or RenderPipelineKind.Hdrp &&
                !scene.Values.ContainsKey(name) &&
                (name.Contains("Camera", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("EyePos", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("ViewPos", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Screen", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Time", StringComparison.OrdinalIgnoreCase)
                 || name.EndsWith("_TexelSize", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static (int Slot, int Stride)[] ExtractStructuredBufferStrides(byte[] bytecode)
        {
            ReadOnlySpan<byte> span = bytecode;
            if (span.Length < 32 || !span[..4].SequenceEqual("DXBC"u8))
            {
                return [];
            }

            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
            if (totalSize != (uint)span.Length)
            {
                return [];
            }

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(span[28..]);
            if (count > 64 || count * 4 > (uint)(span.Length - 32))
            {
                return [];
            }

            ReadOnlySpan<byte> program = default;
            for (uint i = 0; i < count; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(span[(int)(32 + i * 4)..]);
                if (offset < 32 + count * 4 || offset > (uint)(span.Length - 8))
                {
                    return [];
                }
                var chunk = span[(int)offset..];
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (len > (uint)(chunk.Length - 8))
                {
                    return [];
                }
                if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
                {
                    program = chunk.Slice(8, (int)len);
                    break;
                }
            }

            if (program.Length < 8 || (program.Length & 3) != 0)
            {
                return [];
            }

            List<(int Slot, int Stride)>? decls = null;
            int pos = 8;
            while (pos + 4 <= program.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = opcode == 53u
                    ? (pos + 8 <= program.Length ? BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]) : 0u)
                    : (token >> 24) & 0x7Fu;
                if (words == 0 || words > (uint)((program.Length - pos) / 4))
                {
                    break;
                }

                if (opcode == 162u && words == 4u && (token & 0x80000000u) == 0)
                {
                    uint operand = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]);
                    if (((operand >> 20) & 3u) == 1u && (operand & 0x9FC00000u) == 0)
                    {
                        uint slot = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 8)..]);
                        uint stride = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 12)..]);
                        if (slot < 128u && stride is >= 4u and <= 4096u && (stride & 3u) == 0)
                        {
                            decls ??= [];
                            decls.Add(((int)slot, (int)stride));
                        }
                    }
                }

                pos += (int)words * 4;
            }

            return decls is { Count: > 0 } ? decls.ToArray() : [];
        }

        private static int FindStructuredStride((int Slot, int Stride)[] decls, int slot)
        {
            for (int i = 0; i < decls.Length; i++)
            {
                if (decls[i].Slot == slot)
                {
                    return decls[i].Stride;
                }
            }
            return 0;
        }
    }
}

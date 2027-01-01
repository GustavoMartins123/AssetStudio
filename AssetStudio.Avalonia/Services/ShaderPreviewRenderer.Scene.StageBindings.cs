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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        internal readonly record struct BoundCbSlot(int BufferId, int ByteOffset, int ByteSize);

        [InlineArray(16)]
        private struct BoundCbSlots
        {
            private BoundCbSlot _element0;
        }

        private enum PerDrawMatrixKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            TransposeModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldToLight,
            HdrpDecalNormalToWorld,
            ProbeVolumeWorldToObject
        }

        private enum PerDrawVectorKind : byte
        {
            WorldTransformParams,
            MainLightShadowParams,
            RenderingLayer,
            LightmapST,
            LightmapHdr,
            DynamicLightmapST,
            DynamicLightmapHdr,
            ShAr,
            ShAg,
            ShAb,
            ShBr,
            ShBg,
            ShBb,
            ShC,
            ProbesOcclusion,
            OcclusionMaskSelector,
            ProbeVolumeParams,
            ProbeVolumeMin,
            ProbeVolumeSizeInv,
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
            ForwardAddSpotDirection,
            ForwardAddFogColor,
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
            HdrpAmbientOcclusionParam,
            HdrpColorPyramidScale,
            HdrpColorPyramidUvScaleAndLimitCurrent,
            HdrpColorPyramidUvScaleAndLimitPrev,
            HdrpDepthPyramidScale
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
            HdrpCharlieFgd,
            HdrpColorPyramid,
            HdrpColorPyramidArray,
            HdrpDepthPyramid,
            HdrpDepthPyramidArray,
            HdrpNormalBuffer,
            HdrpNormalBufferArray,
            HdrpMotionVectors,
            HdrpMotionVectorsArray,
            SpecCube1,
            UrpDBuffer0, UrpDBuffer1, UrpDBuffer2,
            UrpCameraNormals,
            UrpRenderingLayers,
            UrpScreenSpaceOcclusion,
            BuiltInCameraDepthNormals,
            ForwardAddLightCookie,
            ForwardAddRadialLut,
            DynamicLightmap,
            DynamicLightmapDir,
            ProbeVolumeSH,
            ApvResIndex,
            ApvResCellIndices,
            ApvResL0L1Rx,
            ApvResL1GL1Ry,
            ApvResL1BL1Rz,
            ApvResValidity,
            ApvResSkyOcclusion,
            ApvResSkyShadingDirectionIndices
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

        [Flags]
        private enum HdrpAuxiliaryTextureMask : byte
        {
            None = 0,
            NormalBuffer2D = 1 << 0,
            NormalBufferArray = 1 << 1,
            DepthPyramid2D = 1 << 2,
            DepthPyramidArray = 1 << 3,
            ColorPyramid2D = 1 << 4,
            ColorPyramidArray = 1 << 5
        }

        [Flags]
        internal enum HdrpShadowBufferVariants : byte
        {
            None = 0,
            Directional80 = 1 << 0,
            Directional104 = 1 << 1,
            ShadowDatas208 = 1 << 2,
            ShadowDatas240 = 1 << 3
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
            private bool? _needsFragmentInDepth;
            public bool NeedsFragmentInDepth => _needsFragmentInDepth ??=
                ShaderPreviewRenderer.NeedsFragmentInDepthPass(Operation.Pass.Fragment);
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
            public bool UsesPerDrawLightProbes { get; } =
                StageUsesPerDrawLightProbes(vertex) || StageUsesPerDrawLightProbes(fragment)
                || (geometry != null && StageUsesPerDrawLightProbes(geometry))
                || (hull != null && StageUsesPerDrawLightProbes(hull))
                || (domain != null && StageUsesPerDrawLightProbes(domain));
            public bool UsesReceiveShadows { get; } =
                StageUsesReceiveShadows(vertex) || StageUsesReceiveShadows(fragment)
                || (geometry != null && StageUsesReceiveShadows(geometry))
                || (hull != null && StageUsesReceiveShadows(hull))
                || (domain != null && StageUsesReceiveShadows(domain));
            public CompiledPass? InstancedPass { get; set; }
            public int MaxBatchInstances { get; init; }
            public bool HasPerInstanceRenderingLayer { get; init; }
            public bool HasPerInstanceLightmapST { get; init; }
            public bool HasPerInstanceDynamicLightmapST { get; init; }
            public bool HasPerInstanceLightProbeSh { get; init; }
            public bool RequiresSameRenderingLayer { get; init; }
            public bool RequiresSameLightmapST { get; init; }
            public bool RequiresSameDynamicLightmapST { get; init; }
            public bool HasScalarProbeSh { get; init; }
            public bool HasScalarProbesOcclusion { get; init; }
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
                    if (textures[i].DynamicKind is DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask
                        or DynamicTextureKind.DynamicLightmap or DynamicTextureKind.DynamicLightmapDir)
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
                        if (vectors[v].Kind is PerDrawVectorKind.LightmapST or PerDrawVectorKind.LightmapHdr
                            or PerDrawVectorKind.DynamicLightmapST or PerDrawVectorKind.DynamicLightmapHdr)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            private static bool StageUsesPerDrawLightProbes(CompiledStage stage)
            {
                var textures = stage.Textures;
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i].DynamicKind == DynamicTextureKind.ProbeVolumeSH)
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
                        if (vectors[v].Kind is PerDrawVectorKind.ShAr or PerDrawVectorKind.ShAg or PerDrawVectorKind.ShAb
                            or PerDrawVectorKind.ShBr or PerDrawVectorKind.ShBg or PerDrawVectorKind.ShBb or PerDrawVectorKind.ShC
                            or PerDrawVectorKind.ProbesOcclusion or PerDrawVectorKind.OcclusionMaskSelector
                            or PerDrawVectorKind.ProbeVolumeParams or PerDrawVectorKind.ProbeVolumeMin or PerDrawVectorKind.ProbeVolumeSizeInv)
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

            public HdrpAuxiliaryTextureMask CollectHdrpAuxiliaryTextures()
            {
                var mask = HdrpAuxiliaryTextureMask.None;
                AccumulateStage(Vertex, ref mask);
                AccumulateStage(Fragment, ref mask);
                if (Geometry != null) AccumulateStage(Geometry, ref mask);
                if (Hull != null) AccumulateStage(Hull, ref mask);
                if (Domain != null) AccumulateStage(Domain, ref mask);
                return mask;

                static void AccumulateStage(CompiledStage stage, ref HdrpAuxiliaryTextureMask acc)
                {
                    var textures = stage.Textures;
                    for (int i = 0; i < textures.Length; i++)
                    {
                        switch (textures[i].DynamicKind)
                        {
                            case DynamicTextureKind.HdrpNormalBuffer:
                                acc |= HdrpAuxiliaryTextureMask.NormalBuffer2D;
                                break;
                            case DynamicTextureKind.HdrpNormalBufferArray:
                                acc |= HdrpAuxiliaryTextureMask.NormalBufferArray;
                                break;
                            case DynamicTextureKind.HdrpDepthPyramid:
                                acc |= HdrpAuxiliaryTextureMask.DepthPyramid2D;
                                break;
                            case DynamicTextureKind.HdrpDepthPyramidArray:
                                acc |= HdrpAuxiliaryTextureMask.DepthPyramidArray;
                                break;
                            case DynamicTextureKind.HdrpColorPyramid:
                                acc |= HdrpAuxiliaryTextureMask.ColorPyramid2D;
                                break;
                            case DynamicTextureKind.HdrpColorPyramidArray:
                                acc |= HdrpAuxiliaryTextureMask.ColorPyramidArray;
                                break;
                        }
                    }
                }
            }

            public HdrpShadowBufferVariants CollectHdrpShadowBufferVariants()
            {
                var mask = HdrpShadowBufferVariants.None;
                AccumulateStage(Vertex, ref mask);
                AccumulateStage(Fragment, ref mask);
                if (Geometry != null) AccumulateStage(Geometry, ref mask);
                if (Hull != null) AccumulateStage(Hull, ref mask);
                if (Domain != null) AccumulateStage(Domain, ref mask);
                return mask;

                static void AccumulateStage(CompiledStage stage, ref HdrpShadowBufferVariants acc)
                {
                    var buffers = stage.StructuredBuffers;
                    for (int i = 0; i < buffers.Length; i++)
                    {
                        ref readonly var sb = ref buffers[i];
                        if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalShadowData)
                        {
                            acc |= sb.DeclaredStride == HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14
                                ? HdrpShadowBufferVariants.Directional104
                                : HdrpShadowBufferVariants.Directional80;
                        }
                        else if (sb.DynamicKind == DynamicStructuredKind.HdrpShadowDatas)
                        {
                            acc |= sb.DeclaredStride == HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17
                                ? HdrpShadowBufferVariants.ShadowDatas240
                                : HdrpShadowBufferVariants.ShadowDatas208;
                        }
                    }
                }
            }
        }
    }
}

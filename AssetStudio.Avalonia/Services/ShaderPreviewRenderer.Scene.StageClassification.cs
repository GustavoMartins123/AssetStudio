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
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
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
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_PreIntegratedFGD_CharlieAndFabric")
                {
                    return DynamicTextureKind.HdrpCharlieFgd;
                }
                if (name == "_ColorPyramidTexture")
                {
                    return dimension == ShaderPreviewTextureDimension.Texture2DArray
                        ? DynamicTextureKind.HdrpColorPyramidArray
                        : DynamicTextureKind.HdrpColorPyramid;
                }
                if (name is "_DepthTexture" or "_DepthPyramidTexture")
                {
                    return dimension == ShaderPreviewTextureDimension.Texture2DArray
                        ? DynamicTextureKind.HdrpDepthPyramidArray
                        : DynamicTextureKind.HdrpDepthPyramid;
                }
                if (name == "_NormalBufferTexture")
                {
                    return dimension == ShaderPreviewTextureDimension.Texture2DArray
                        ? DynamicTextureKind.HdrpNormalBufferArray
                        : DynamicTextureKind.HdrpNormalBuffer;
                }
                if (name == "_CameraMotionVectorsTexture")
                {
                    return dimension == ShaderPreviewTextureDimension.Texture2DArray
                        ? DynamicTextureKind.HdrpMotionVectorsArray
                        : DynamicTextureKind.HdrpMotionVectors;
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

            if (dimension == ShaderPreviewTextureDimension.Texture3D)
            {
                return name switch
                {
                    "unity_ProbeVolumeSH" => DynamicTextureKind.ProbeVolumeSH,
                    "_APVResIndex" => DynamicTextureKind.ApvResIndex,
                    "_APVResL0_L1Rx" => DynamicTextureKind.ApvResL0L1Rx,
                    "_APVResL1G_L1Ry" => DynamicTextureKind.ApvResL1GL1Ry,
                    "_APVResL1B_L1Rz" => DynamicTextureKind.ApvResL1BL1Rz,
                    "_APVResValidity" => DynamicTextureKind.ApvResValidity,
                    "_SkyOcclusionTexL0L1" => DynamicTextureKind.ApvResSkyOcclusion,
                    "_SkyShadingDirectionIndicesTex" => DynamicTextureKind.ApvResSkyShadingDirectionIndices,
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
                    "unity_DynamicLightmap" => DynamicTextureKind.DynamicLightmap,
                    "unity_DynamicDirectionality" => DynamicTextureKind.DynamicLightmapDir,
                    "_APVResCellIndices" => DynamicTextureKind.ApvResCellIndices,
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
            if (param.IsRowMajor || (param.ElementStrideBytes > 0 && param.ElementStrideBytes != param.Rows * 16))
            {
                return false;
            }
            if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4 ||
                (!allowSoft && (param.Rows != 4 || param.Columns != 4)))
            {
                return false;
            }
            int strideBytes = param.ElementStrideBytes > 0 ? param.ElementStrideBytes : param.Rows * 16;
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
                case "glstate_matrix_transpose_modelview0":
                case "unity_MatrixT_MV":
                    kind = PerDrawMatrixKind.TransposeModelView;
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
                case "unity_ProbeVolumeWorldToObject":
                    kind = PerDrawMatrixKind.ProbeVolumeWorldToObject;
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
                case "unity_DynamicLightmapST":
                    kind = PerDrawVectorKind.DynamicLightmapST;
                    return true;
                case "unity_DynamicLightmap_HDR":
                    kind = PerDrawVectorKind.DynamicLightmapHdr;
                    return true;
                case "unity_SHAr":
                    kind = PerDrawVectorKind.ShAr;
                    return true;
                case "unity_SHAg":
                    kind = PerDrawVectorKind.ShAg;
                    return true;
                case "unity_SHAb":
                    kind = PerDrawVectorKind.ShAb;
                    return true;
                case "unity_SHBr":
                    kind = PerDrawVectorKind.ShBr;
                    return true;
                case "unity_SHBg":
                    kind = PerDrawVectorKind.ShBg;
                    return true;
                case "unity_SHBb":
                    kind = PerDrawVectorKind.ShBb;
                    return true;
                case "unity_SHC":
                    kind = PerDrawVectorKind.ShC;
                    return true;
                case "unity_ProbesOcclusion":
                    kind = PerDrawVectorKind.ProbesOcclusion;
                    return true;
                case "unity_OcclusionMaskSelector":
                    kind = PerDrawVectorKind.OcclusionMaskSelector;
                    return true;
                case "unity_ProbeVolumeParams":
                    kind = PerDrawVectorKind.ProbeVolumeParams;
                    return true;
                case "unity_ProbeVolumeMin":
                    kind = PerDrawVectorKind.ProbeVolumeMin;
                    return true;
                case "unity_ProbeVolumeSizeInv":
                    kind = PerDrawVectorKind.ProbeVolumeSizeInv;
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
                case "unity_SpotDirection" when !isSrp && isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddSpotDirection;
                    return true;
                case "unity_FogColor" when !isSrp && isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddFogColor;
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
                case "_ColorPyramidScale" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpColorPyramidScale;
                    return true;
                case "_ColorPyramidUvScaleAndLimitCurrentFrame" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpColorPyramidUvScaleAndLimitCurrent;
                    return true;
                case "_ColorPyramidUvScaleAndLimitPrevFrame" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpColorPyramidUvScaleAndLimitPrev;
                    return true;
                case "_DepthPyramidScale" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDepthPyramidScale;
                    return true;
                default:
                    return false;
            }
        }

        private static readonly ConditionalWeakTable<ShaderPreviewStage, ShaderPreviewBuffer[]> RdefEnrichedBuffersCache = new();

        private static ShaderPreviewBuffer[] GetRdefEnrichedBuffers(ShaderPreviewStage stage)
        {
            if (stage.Buffers.Length == 0 || stage.Bytecode == null || stage.Bytecode.Length < 32)
            {
                return stage.Buffers;
            }
            if (RdefEnrichedBuffersCache.TryGetValue(stage, out var cached))
            {
                return cached;
            }

            var enriched = TryEnrichBuffersFromDxbcRdef(stage.Bytecode, stage.Buffers) ?? stage.Buffers;
            RdefEnrichedBuffersCache.AddOrUpdate(stage, enriched);
            return enriched;
        }

        private static ShaderPreviewBuffer[]? TryEnrichBuffersFromDxbcRdef(ReadOnlySpan<byte> bytecode, ShaderPreviewBuffer[] buffers)
        {
            if (bytecode.Length < 32 || !bytecode[..4].SequenceEqual("DXBC"u8))
            {
                return null;
            }
            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[24..]);
            if (totalSize != (uint)bytecode.Length)
            {
                return null;
            }
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[28..]);
            if (chunkCount == 0 || (ulong)chunkCount * 4UL > (ulong)(bytecode.Length - 32))
            {
                return null;
            }

            DxbcRdefInfo? rdef = null;
            ulong minOffset = 32UL + (ulong)chunkCount * 4UL;
            for (uint i = 0; i < chunkCount; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[(int)(32 + i * 4)..]);
                if (offset < minOffset || offset > (uint)(bytecode.Length - 8))
                {
                    return null;
                }
                var chunk = bytecode[(int)offset..];
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (len > (uint)(chunk.Length - 8))
                {
                    return null;
                }
                if (chunk[..4].SequenceEqual("RDEF"u8))
                {
                    try
                    {
                        rdef = DxbcRdefParser.TryParse(chunk.Slice(8, (int)len));
                    }
                    catch (InvalidDataException)
                    {
                        return null;
                    }
                    break;
                }
            }

            if (rdef == null || rdef.ConstantBuffers.Count == 0)
            {
                return null;
            }

            ShaderPreviewBuffer[]? updatedBuffers = null;
            for (int b = 0; b < buffers.Length; b++)
            {
                var buffer = buffers[b];
                DxbcRdefConstantBuffer? rdefCb = null;
                for (int r = 0; r < rdef.ConstantBuffers.Count; r++)
                {
                    if (string.Equals(rdef.ConstantBuffers[r].Name, buffer.Name, StringComparison.Ordinal))
                    {
                        rdefCb = rdef.ConstantBuffers[r];
                        break;
                    }
                }
                if (rdefCb == null || rdefCb.Fields.Count == 0)
                {
                    continue;
                }

                ShaderPreviewParameter[]? updatedParams = null;
                for (int p = 0; p < buffer.Parameters.Length; p++)
                {
                    var param = buffer.Parameters[p];
                    if (param.ElementStrideBytes > 0 && param.IsMatrix)
                    {
                        continue;
                    }

                    DxbcRdefConstantBufferField? matchedField = null;
                    for (int f = 0; f < rdefCb.Fields.Count; f++)
                    {
                        var field = rdefCb.Fields[f];
                        if (field.ByteOffset == param.Offset && string.Equals(field.Name, param.Name, StringComparison.Ordinal))
                        {
                            matchedField = field;
                            break;
                        }
                    }
                    if (matchedField == null || !matchedField.IsMatrix)
                    {
                        continue;
                    }

                    int elemCount = Math.Max(1, matchedField.ElementCount);
                    int elemStride;
                    if (elemCount > 1)
                    {
                        int majorRegs = matchedField.IsRowMajor ? matchedField.Rows : matchedField.Columns;
                        int alignedRegStride = majorRegs * 16;
                        if (matchedField.ByteSize > 0)
                        {
                            int roundedStride = ((matchedField.ByteSize / elemCount) + 15) & ~15;
                            elemStride = roundedStride == alignedRegStride ? alignedRegStride : roundedStride;
                        }
                        else
                        {
                            elemStride = alignedRegStride;
                        }
                    }
                    else
                    {
                        elemStride = matchedField.ByteSize > 0 ? matchedField.ByteSize : param.ElementStrideBytes;
                    }
                    if (matchedField.Rows != param.Rows
                        || matchedField.Columns != param.Columns
                        || (elemStride > 0 && elemStride != param.ElementStrideBytes)
                        || elemCount != param.ArraySize)
                    {
                        updatedParams ??= (ShaderPreviewParameter[])buffer.Parameters.Clone();
                        updatedParams[p] = param with
                        {
                            Rows = matchedField.Rows,
                            Columns = matchedField.Columns,
                            ElementStrideBytes = elemStride,
                            ArraySize = elemCount
                        };
                    }
                }

                if (updatedParams != null)
                {
                    updatedBuffers ??= (ShaderPreviewBuffer[])buffers.Clone();
                    updatedBuffers[b] = buffer with { Parameters = updatedParams };
                }
            }

            return updatedBuffers;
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
                or "unity_ShadowSplitSpheres0"
                or "unity_ShadowSplitSpheres1"
                or "unity_ShadowSplitSpheres2"
                or "unity_ShadowSplitSpheres3"
                or "unity_ShadowSplitSqRadii"
                or "_MainLightShadowFadeParams"
                or "_ShadowBias"
                or "_LightDirection"
                or "_LightPosition"
                or "unity_LightShadowBias"
                or "_LightShadowData"
                or "unity_ShadowFadeCenterAndType"
                or "_LightSplitsNear"
                or "_LightSplitsFar"
                or "_SubtractiveShadowColor"
                or "unity_ShadowColor"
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
                or "unity_DynamicLightmap_HDR"
                or "unity_DynamicLightmapST"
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
                or "unity_ProbesOcclusion"
                or "unity_OcclusionMaskSelector"
                or "unity_ProbeVolumeParams"
                or "unity_ProbeVolumeMin"
                or "unity_ProbeVolumeSizeInv"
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
    }
}

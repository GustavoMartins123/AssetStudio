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
        private void ApplyFramePatches(Span<byte> dest, FramePatchSlot[] patches, SceneFrameContext frameCtx, bool isLinear = true)
        {
            var packedAdd = frameCtx.PackedAdditionalLinear;
            PackedUrpAdditionalLights? packedAddColor = isLinear ? packedAdd : null;
            var defaultPos = new NumericsVector4(0f, 1f, 0f, 0f);
            var defaultColor = NumericsVector4.Zero;
            var defaultAtten = new NumericsVector4(0f, 1f, 0f, 1f);
            var defaultSpot = new NumericsVector4(0f, 0f, 1f, 0f);
            var defaultOcc = new NumericsVector4(-1f, 0f, 0f, 0f);
            var defaultLayerMask = new NumericsVector4(BitConverter.UInt32BitsToSingle(uint.MaxValue), 0f, 0f, 0f);

            for (int i = 0; i < patches.Length; i++)
            {
                var p = patches[i];
                switch (p.Kind)
                {
                    case FramePatchKind.HeightFog:
                    {
                        string name = p.Name!;
                        if (!frameCtx.Options.EnableFog && name == "AHF_FogIntensity")
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, NumericsVector4.Zero);
                            break;
                        }
                        var value = frameCtx.SceneLighting!.Environment!.ShaderVectors[name];
                        if (frameCtx.HeightFog.Volume?.Values.TryGetValue(name, out var local) == true)
                            value = NumericsVector4.Lerp(value, local, frameCtx.HeightFog.Weight);
                        WriteVectorRaw(dest, p.Offset, p.Columns, value);
                        break;
                    }
                    case FramePatchKind.MainLightWorldToShadow:
                    case FramePatchKind.BuiltInWorldToShadow:
                    {
                        bool hasCascades = frameCtx.HasMainShadowCascades && frameCtx.ShadowActive;
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        int stride = p.Rows * 16;
                        for (int elem = 0; elem < p.ArraySize; elem++)
                        {
                            NumericsMatrix4x4 mat = elem switch
                            {
                                0 => hasCascades ? frameCtx.MainShadowCascades.WorldToShadow0 : m0,
                                1 => hasCascades ? frameCtx.MainShadowCascades.WorldToShadow1 : default,
                                2 => hasCascades ? frameCtx.MainShadowCascades.WorldToShadow2 : default,
                                3 => hasCascades ? frameCtx.MainShadowCascades.WorldToShadow3 : default,
                                _ => default
                            };
                            WriteMatrixInto(dest, p.Offset + elem * stride, p.Rows, p.Columns, in mat);
                        }
                        break;
                    }
                    case FramePatchKind.BuiltInWorld2Shadow0:
                    {
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        WriteMatrixInto(dest, p.Offset, p.Rows, p.Columns, in m0);
                        break;
                    }
                    case FramePatchKind.MainLightLayerMask:
                    {
                        uint mask = frameCtx.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? uint.MaxValue;
                        WriteUInt32VectorRaw(dest, p.Offset, p.Columns, mask);
                        break;
                    }
                    case FramePatchKind.AdditionalLightsPosition:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Positions, defaultPos);
                        break;
                    case FramePatchKind.AdditionalLightsColor:
                        packedAddColor ??= GetPackedAdditionalLights(frameCtx, isLinear: false);
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAddColor.Colors, defaultColor);
                        break;
                    case FramePatchKind.AdditionalLightsAttenuation:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Attenuations, defaultAtten);
                        break;
                    case FramePatchKind.AdditionalLightsSpotDir:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.SpotDirections, defaultSpot);
                        break;
                    case FramePatchKind.AdditionalLightsOcclusionProbes:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.OcclusionProbes, defaultOcc);
                        break;
                    case FramePatchKind.AdditionalLightsLayerMasks:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.LayerMasks, defaultLayerMask);
                        break;
                    case FramePatchKind.ForwardPlusZBins:
                    {
                        int maxBytes = Math.Min(p.ArraySize * 16, dest.Length - p.Offset);
                        if (maxBytes > 0)
                        {
                            dest.Slice(p.Offset, maxBytes).Clear();
                            int copyLen = Math.Min(maxBytes, packedAdd.ZBinBufferBytes.Length);
                            packedAdd.ZBinBufferBytes.AsSpan(0, copyLen).CopyTo(dest.Slice(p.Offset, copyLen));
                        }
                        break;
                    }
                    case FramePatchKind.ForwardPlusTiles:
                    {
                        int maxBytes = Math.Min(p.ArraySize * 16, dest.Length - p.Offset);
                        if (maxBytes > 0)
                        {
                            dest.Slice(p.Offset, maxBytes).Clear();
                            int copyLen = Math.Min(maxBytes, packedAdd.TileBufferBytes.Length);
                            packedAdd.TileBufferBytes.AsSpan(0, copyLen).CopyTo(dest.Slice(p.Offset, copyLen));
                        }
                        break;
                    }
                    case FramePatchKind.ProbeBoxMin:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.BoxMin ?? [], default);
                        break;
                    case FramePatchKind.ProbeBoxMax:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.BoxMax ?? [], default);
                        break;
                    case FramePatchKind.ProbePosition:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.Position ?? [], default);
                        break;
                    case FramePatchKind.ProbeMipScaleOffset:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.ScaleOffsets ?? [], default);
                        break;
                    case FramePatchKind.ProbeRotation:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.Rotation ?? [], NumericsVector4.UnitW);
                        break;
                    case FramePatchKind.ProbeCount:
                    {
                        int probeCount = frameCtx.ReflectionAtlas?.Position.Length ?? 0;
                        if (p.ParamType is 0 or 3)
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(probeCount, 0f, 0f, 0f));
                        }
                        else
                        {
                            WriteUInt32VectorRaw(dest, p.Offset, p.Columns, (uint)probeCount);
                        }
                        break;
                    }
                    case FramePatchKind.FpParams0:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams0);
                        break;
                    case FramePatchKind.FpParams1:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams1);
                        break;
                    case FramePatchKind.FpParams2:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams2);
                        break;
                    case FramePatchKind.HdrpDirectionalLightCount:
                    case FramePatchKind.HdrpWorldDirectionalLightCount:
                        if (p.ParamType is 0 or 3)
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpDirectionalLightCount, 0f, 0f, 0f));
                        }
                        else
                        {
                            WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDirectionalLightCount);
                        }
                        break;
                    case FramePatchKind.HdrpIndirectDiffuseMultiplier:
                    {
                        float mult = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.IndirectDiffuseMultiplier
                            : 1f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mult, 0f, 0f, 0f));
                        break;
                    }
                    case FramePatchKind.HdrpIndirectDiffuseLayers:
                    {
                        uint layers = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.IndirectDiffuseLayers
                            : 255u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(layers, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, layers);
                        break;
                    }
                    case FramePatchKind.HdrpReflectionMultiplier:
                    {
                        float mult = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLightingMultiplier
                            : 1f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mult, 0f, 0f, 0f));
                        break;
                    }
                    case FramePatchKind.HdrpReflectionLayers:
                    {
                        uint layers = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLayers
                            : 255u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(layers, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, layers);
                        break;
                    }
                    case FramePatchKind.HdrpEnvLightSkyEnabled:
                    {
                        uint enabled = frameCtx.HasHdrpLightingIbl ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpEnableSkyReflection:
                    {
                        uint enabled = frameCtx.HasHdrpLightingIbl ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpCascadeShadowAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCascadeShadowAtlasSize);
                        break;
                    case FramePatchKind.HdrpShadowAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpShadowAtlasSize);
                        break;
                    case FramePatchKind.HdrpCascadeShadowCount:
                    {
                        uint count = frameCtx.HdrpDirectionalShadowActive ? frameCtx.HdrpCascadeShadowCount : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(count, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, count);
                        break;
                    }
                    case FramePatchKind.HdrpDirectionalShadowIndex:
                    {
                        int idx = frameCtx.HdrpDirectionalShadowActive ? frameCtx.HdrpDirectionalShadowIndex : -1;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(idx, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, unchecked((uint)idx));
                        break;
                    }
                    case FramePatchKind.HdrpEnableDecalLayers:
                    {
                        uint enabled = frameCtx.HdrpDecalPrepassActive ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpFogEnabled:
                    {
                        uint enabled = frameCtx.HdrpFog.Enabled ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpFogColorMode:
                    {
                        int mode = frameCtx.HdrpFog.ColorMode;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mode, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, unchecked((uint)mode));
                        break;
                    }
                    case FramePatchKind.HdrpFogColor:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.FogColor);
                        break;
                    case FramePatchKind.HdrpHeightFogBaseHeight:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.HeightFogBaseHeightRWS, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpHeightFogExponents:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.HeightFogExponents);
                        break;
                    case FramePatchKind.HdrpHeightFogBaseExtinction:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.HeightFogBaseExtinction, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpHeightFogBaseScattering:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.HeightFogBaseScattering);
                        break;
                    case FramePatchKind.HdrpMaxFogDistance:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.MaxFogDistance, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpMipFogParameters:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.MipFogParameters);
                        break;
                    case FramePatchKind.HdrpShapeParamsAndMaxScatterDists:
                        if (frameCtx.HdrpDpShapeParams != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpShapeParams, new NumericsVector4(16777216f, 16777216f, 16777216f, 0f));
                        break;
                    case FramePatchKind.HdrpTransmissionTintsAndFresnel0:
                        if (frameCtx.HdrpDpTransmissionTints != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpTransmissionTints, new NumericsVector4(0f, 0f, 0f, 0.04f));
                        break;
                    case FramePatchKind.HdrpWorldScalesAndThicknessRemaps:
                        if (frameCtx.HdrpDpWorldScales != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpWorldScales, new NumericsVector4(1f, 0f, 0f, 1f));
                        break;
                    case FramePatchKind.HdrpDualLobeAndDiffusePower:
                        if (frameCtx.HdrpDpDualLobe != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpDualLobe, new NumericsVector4(1f, 1f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpDiffusionProfileHashTable:
                        if (frameCtx.HdrpDpHashTable != null)
                            WriteUInt32Array(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpHashTable);
                        break;
                    case FramePatchKind.HdrpDiffusionProfileCount:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpDpCount, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpCount);
                        break;
                    case FramePatchKind.HdrpTexturingModeFlags:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(BitConverter.UInt32BitsToSingle(frameCtx.HdrpDpTexturingModeFlags), 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpTexturingModeFlags);
                        break;
                    case FramePatchKind.HdrpTransmissionFlags:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(BitConverter.UInt32BitsToSingle(frameCtx.HdrpDpTransmissionFlags), 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpTransmissionFlags);
                        break;
                    case FramePatchKind.HdrpCookieAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCookieAtlasSize);
                        break;
                    case FramePatchKind.HdrpCookieAtlasData:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCookieAtlasData);
                        break;
                    case FramePatchKind.HdrpAmbientOcclusionParam:
                    {
                        float directStrength = frameCtx.IsHdrpScene
                            ? (frameCtx.HdrpSsaoReady && frameCtx.HasHdrpVolumeState
                                ? Math.Clamp(frameCtx.HdrpVolumeState.AmbientOcclusion.DirectLightingStrength, 0f, 1f)
                                : 0f)
                            : (frameCtx.UrpSsaoReady
                                ? Math.Clamp(frameCtx.UrpSsaoDirectLightingStrength, 0f, 1f)
                                : 0f);
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(0f, 0f, 0f, directStrength));
                        break;
                    }
                    case FramePatchKind.HdrpColorPyramidScale:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpColorPyramidScale);
                        break;
                    case FramePatchKind.HdrpColorPyramidUvScaleAndLimitCurrent:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpColorPyramidUvScaleAndLimitCurrent);
                        break;
                    case FramePatchKind.HdrpColorPyramidUvScaleAndLimitPrev:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpColorPyramidUvScaleAndLimitPrev);
                        break;
                    case FramePatchKind.HdrpDepthPyramidScale:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDepthPyramidScale);
                        break;
                }
            }
        }

        private static void WriteUInt32Array(Span<byte> dest, int offset, byte columns, int arraySize, uint[] source)
        {
            if (offset < 0 || offset >= dest.Length || arraySize <= 0 || columns == 0)
            {
                return;
            }
            int elemBytes = columns * sizeof(uint);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + elem * 16;
                if (pos + elemBytes > dest.Length) break;
                dest.Slice(pos, elemBytes).Clear();
                uint val = (uint)elem < (uint)source.Length ? source[elem] : 0u;
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(pos, sizeof(uint)), val);
            }
        }

        private static void WriteUInt32VectorRaw(Span<byte> dest, int offset, byte columns, uint x)
        {
            int byteLength = columns * sizeof(uint);
            if (offset >= 0 && offset + byteLength <= dest.Length && columns >= 1)
            {
                dest.Slice(offset, byteLength).Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(offset, sizeof(uint)), x);
            }
        }

        internal static void WriteVectorArray(
            Span<byte> dest,
            int offset,
            byte columns,
            int arraySize,
            NumericsVector4[] source,
            NumericsVector4 fallback)
        {
            if (offset < 0 || offset >= dest.Length || arraySize <= 0 || columns == 0)
            {
                return;
            }

            if (columns == 4)
            {
                int maxElems = Math.Min(arraySize, (dest.Length - offset) >> 4);
                if (maxElems <= 0)
                {
                    return;
                }

                int copyElems = Math.Min(maxElems, source.Length);
                if (copyElems > 0)
                {
                    MemoryMarshal.AsBytes(source.AsSpan(0, copyElems)).CopyTo(dest.Slice(offset, copyElems << 4));
                }

                int tailElems = maxElems - copyElems;
                if (tailElems > 0)
                {
                    var tailBytes = dest.Slice(offset + (copyElems << 4), tailElems << 4);
                    if (fallback == NumericsVector4.Zero)
                    {
                        tailBytes.Clear();
                    }
                    else
                    {
                        MemoryMarshal.Cast<byte, NumericsVector4>(tailBytes).Fill(fallback);
                    }
                }
                return;
            }

            int byteLength = columns * sizeof(float);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + (elem << 4);
                if (pos + byteLength > dest.Length) break;
                var v = elem < source.Length ? source[elem] : fallback;
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in v, 1))[..byteLength].CopyTo(dest.Slice(pos, byteLength));
            }
        }

        private static void WriteVectorRaw(Span<byte> dest, int offset, byte columns, NumericsVector4 value)
        {
            int byteLength = columns * sizeof(float);
            if (offset >= 0 && offset + byteLength <= dest.Length)
            {
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in value, 1))[..byteLength].CopyTo(dest.Slice(offset, byteLength));
            }
        }

        private static void WriteMatrixInto(Span<byte> dest, int offset, byte rows, byte columns, in NumericsMatrix4x4 matrix)
        {
            if (offset < 0 || offset + rows * 16 > dest.Length)
            {
                return;
            }
            if (rows == 4 && columns == 4)
            {
                MemoryMarshal.Write(dest[offset..], in matrix);
            }
            else
            {
                var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                int rowBytes = columns * sizeof(float);
                for (int r = 0; r < rows; r++)
                {
                    matrixBytes.Slice(r * 16, rowBytes).CopyTo(dest.Slice(offset + r * 16, rowBytes));
                }
            }
        }
    }
}

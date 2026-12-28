using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AssetStudio.Avalonia.Services.Shaders.Textures;

/// <summary>
/// Direct GPU format mapping and decoding for 2D, Cubemap, 2DArray, and 3D Unity textures.
/// </summary>
internal static class ShaderTextureDecoder
{
    private static readonly FrozenSet<string> KnownDataTextureSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "_BumpMap", "_Bump", "_BumpSpecMap", "_DetailBumpMap",
        "_NormalMap", "_Normal", "_DetailNormalMap", "_DetailNormal", "_SecondaryNormalMap", "_BentNormalMap", "_BentNormalMapOS",
        "_ParallaxMap", "_Parallax", "_HeightMap", "_Height", "_DisplacementMap",
        "_MaskMap", "_DetailMask", "_CoatMaskMap", "_CoatMask", "_ClearCoatMap", "_ClearCoatMask", "_ClearCoatSmoothnessMap",
        "_MetallicGlossMap", "_MetallicMap", "_RoughnessMap", "_SmoothnessMap", "_GlossMap",
        "_OcclusionMap", "_AO", "_AOMap", "_AmbientOcclusion", "_AmbientOcclusionMap",
        "_ThicknessMap", "_SubsurfaceMaskMap", "_TransmissionMaskMap", "_AnisotropyMap", "_TangentMap", "_TangentMapOS",
        "_SheenMaskMap", "_IridescenceMaskMap", "_IridescenceThicknessMap", "_OpacityMask", "_AlphaMask", "_ClipMask",
        "_FlowMap", "_DistortionMap", "_NoiseMap", "_DissolveMap",
        "_Lut", "_Lut2D", "_Lut3D", "_InternalLut", "_UserLut", "_DFG", "_BRDF", "_PreIntegratedFGD", "_BlueNoise", "_Dither",
        "_CameraDepthTexture", "_DepthTexture", "_CameraDepthAttachment", "_CameraNormalsTexture",
        "_MotionVectorTexture", "_CameraMotionVectorsTexture", "_ScreenSpaceOcclusionTexture",
        "_RenderingLayersTexture", "_CameraRenderingLayersTexture",
        "_DBufferTexture1", "_DBufferTexture2",
        "_MainLightShadowmapTexture", "_AdditionalLightsShadowmapTexture", "_ShadowMapTexture",
        "unity_LightmapInd", "unity_ShadowMask", "_DirLightmap", "_DirLightmapTexture", "_ShadowMask", "_ShadowMaskTexture",
        "unity_DynamicLightmapInd", "unity_DynamicDirectionality", "unity_DynamicNormal",
        "_Control", "_Control0", "_Control1", "_Control2", "_Control3", "_SplatAlpha",
        "_DataTex", "_IdMap", "_SdfTex", "_SignedDistanceField"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsDataTextureSlot(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        if (KnownDataTextureSlots.Contains(propertyName))
        {
            return true;
        }

        if (propertyName.Length >= 6 && propertyName[^1] is >= '0' and <= '7')
        {
            ReadOnlySpan<char> prefix = propertyName.AsSpan(0, propertyName.Length - 1);
            if (prefix.Equals("_Normal", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("_Mask", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("_Control", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return propertyName.EndsWith("NormalMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("BumpMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("HeightMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("ParallaxMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("DisplacementMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("MaskMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("MetallicGlossMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("MetallicMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("RoughnessMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("SmoothnessMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("OcclusionMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("DetailMask", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("ThicknessMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("AnisotropyMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("TangentMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("FlowMap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("DepthTexture", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("ShadowMask", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("LightmapInd", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("DirLightmap", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("Lut", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("Lut2D", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("Lut3D", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("_Lut", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSrgbAuthoredTexture(Texture asset) => asset switch
    {
        Cubemap cubemap => cubemap.Image?.m_ColorSpace == 1,
        Texture2D texture2D => texture2D.m_ColorSpace == 1,
        Texture2DArray array => array.m_GraphicsFormat != 0
            ? Texture2DArray.IsSrgbGraphicsFormat(array.m_GraphicsFormat)
            : array.m_ColorSpace == 1,
        Texture3D volume => volume.m_GraphicsFormat != 0
            ? Texture2DArray.IsSrgbGraphicsFormat(volume.m_GraphicsFormat)
            : volume.m_ColorSpace == 1,
        _ => false
    };

    internal static ShaderPreviewTexture ReadTexture(
        Texture asset,
        ShaderPreviewTextureDimension dimension,
        bool linearColorSpace = false,
        ShaderPreviewSceneCache? cache = null) =>
        (cache ?? ShaderPreviewSceneCache.Shared).GetOrAddTexture(asset, dimension, linearColorSpace);

    internal static void ValidateTextureDimension(Texture asset, ShaderPreviewTextureDimension dimension)
    {
        if ((asset, dimension) is not (
            (Texture2D, ShaderPreviewTextureDimension.Texture2D)
            or (Cubemap, ShaderPreviewTextureDimension.Cube)
            or (Texture2DArray, ShaderPreviewTextureDimension.Texture2DArray)
            or (Texture3D, ShaderPreviewTextureDimension.Texture3D)))
        {
            throw new NotSupportedException($"Texture '{asset.m_Name}' does not match the required {dimension} resource.");
        }
    }

    internal static bool ComputeExpectedTextureSrgb(Texture asset, bool effectiveLinear)
    {
        if (!effectiveLinear)
        {
            return false;
        }

        bool isSrgbAuthored;
        TextureFormat unityFormat;
        bool isSwitch;
        bool is2DOrCube;

        switch (asset)
        {
            case Cubemap cubemap:
                var img = cubemap.Image;
                if (img == null)
                {
                    return false;
                }
                isSrgbAuthored = img.m_ColorSpace == 1;
                unityFormat = img.m_TextureFormat;
                isSwitch = img.platform == BuildTarget.Switch;
                is2DOrCube = true;
                break;
            case Texture2D texture2D:
                isSrgbAuthored = texture2D.m_ColorSpace == 1;
                unityFormat = texture2D.m_TextureFormat;
                isSwitch = texture2D.platform == BuildTarget.Switch;
                is2DOrCube = true;
                break;
            case Texture2DArray array:
                isSrgbAuthored = array.m_GraphicsFormat != 0
                    ? Texture2DArray.IsSrgbGraphicsFormat(array.m_GraphicsFormat)
                    : array.m_ColorSpace == 1;
                if (array.m_GraphicsFormat != 0 && Texture2DArray.IsSignedGraphicsFormat(array.m_GraphicsFormat))
                {
                    return false;
                }
                unityFormat = array.m_TextureFormat;
                if (unityFormat == default && array.m_Format != 0 &&
                    Texture2DArray.TryMapGraphicsFormatToTextureFormat(array.m_Format, out var mappedArrayFormat))
                {
                    unityFormat = mappedArrayFormat;
                }
                isSwitch = array.platform == BuildTarget.Switch;
                is2DOrCube = false;
                break;
            case Texture3D volume:
                isSrgbAuthored = volume.m_GraphicsFormat != 0
                    ? Texture2DArray.IsSrgbGraphicsFormat(volume.m_GraphicsFormat)
                    : volume.m_ColorSpace == 1;
                if (volume.m_GraphicsFormat != 0 && Texture2DArray.IsSignedGraphicsFormat(volume.m_GraphicsFormat))
                {
                    return false;
                }
                unityFormat = volume.m_TextureFormat;
                if (unityFormat == default && volume.m_Format != 0)
                {
                    if (Texture2DArray.TryMapGraphicsFormatToTextureFormat(volume.m_Format, out var mappedVolFormat))
                    {
                        unityFormat = mappedVolFormat;
                    }
                    else if (Enum.IsDefined(typeof(TextureFormat), volume.m_Format))
                    {
                        unityFormat = (TextureFormat)volume.m_Format;
                    }
                }
                isSwitch = volume.platform == BuildTarget.Switch;
                is2DOrCube = false;
                break;
            default:
                return false;
        }

        if (!isSrgbAuthored)
        {
            return false;
        }

        if (!isSwitch
            && (is2DOrCube || unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched
                or TextureFormat.ETC_RGB4Crunched or TextureFormat.ETC2_RGBA8Crunched))
            && TryMapDirectTextureFormat(unityFormat, out var format, out _, out _, out _))
        {
            return IsSrgbCapableDirectFormat(format);
        }

        return !ShaderTextureFallbackDecoder.IsLinearOnlyTextureFormat(unityFormat);
    }

    internal static ShaderPreviewTexture ReadTextureUncached(
        Texture asset,
        ShaderPreviewTextureDimension dimension,
        bool linearColorSpace,
        string? assetCacheKey,
        bool allowDirectMobileCompressed = true)
    {
        if (asset is Texture2DArray textureArray && dimension == ShaderPreviewTextureDimension.Texture2DArray)
        {
            return ReadTexture2DArrayUncached(textureArray, linearColorSpace, assetCacheKey, allowDirectMobileCompressed);
        }
        if (asset is Texture3D texture3D && dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            return ReadTexture3DUncached(texture3D, linearColorSpace, assetCacheKey);
        }

        Texture2D texture = (asset, dimension) switch
        {
            (Texture2D image, ShaderPreviewTextureDimension.Texture2D) => image,
            (Cubemap cubemap, ShaderPreviewTextureDimension.Cube) => cubemap.Image,
            _ => throw new NotSupportedException($"Texture '{asset.m_Name}' does not match the required {dimension} resource.")
        };
        GLTextureSettings? settings = texture.m_TextureSettings;
        int width = texture.m_Width;
        int height = texture.m_Height;
        int mips = texture.m_MipCount;
        int faces = dimension == ShaderPreviewTextureDimension.Cube ? 6 : 1;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            mips < 1 || mips > 1 + BitOperations.Log2((uint)Math.Max(width, height)) ||
            (faces == 6 && (width != height || texture.m_ImageCount != faces || texture.m_TextureDimension is not (2 or 4))) ||
            texture.image_data.Size <= 0 || texture.image_data.Size > Array.MaxLength)
        {
            throw new InvalidDataException($"Invalid texture dimensions or mip data for '{texture.m_Name}'.");
        }
        var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) = ClampTextureSettings(settings);

        int effectiveMips = mips;
        bool isSwitch = texture.platform == BuildTarget.Switch;
        if (!isSwitch && TryMapDirectTextureFormat(texture.m_TextureFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out bool allowFallbackOnSizeMismatch, allowDirectMobileCompressed))
        {
            byte[] data = texture.image_data.GetData();
            if (texture.m_TextureFormat is TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched
                or TextureFormat.ETC_RGB4Crunched or TextureFormat.ETC2_RGBA8Crunched)
            {
                if (faces != 1)
                {
                    throw new NotSupportedException($"Crunch cubemap '{texture.m_Name}' is not a supported preview texture.");
                }
                if (texture.m_TextureFormat is TextureFormat.ETC_RGB4Crunched or TextureFormat.ETC2_RGBA8Crunched
                    || ShaderTextureFallbackDecoder.IsUnityCrunchVersion(texture.version ?? texture.assetsFile?.version))
                {
                    data = ShaderTextureFallbackDecoder.UnpackUnityCrunchedMips(texture.m_Name, data, width, height, mips, bytesPerBlock);
                    effectiveMips = mips;
                }
                else
                {
                    data = ShaderTextureFallbackDecoder.UnpackCrunchedMips(texture.m_Name, data, width, height, mips, bytesPerBlock);
                }
            }
            else if (texture.m_TextureFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, texture.m_Name);
            }
            else if (texture.m_TextureFormat == TextureFormat.ARGB32)
            {
                data = ConvertArgb32ToRgba32(data, texture.m_Name);
            }

            if (!allowFallbackOnSizeMismatch || data.Length == ComputeExpectedTextureBytes(width, height, effectiveMips, faces, format, bytesPerBlock, blockCompressed))
            {
                bool srgb = linearColorSpace && texture.m_ColorSpace == 1 && IsSrgbCapableDirectFormat(format);
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, data,
                    filterMode, wrapU, aniso, mipBias, faces, Dimension: dimension, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
                {
                    UnityTextureUsage = texture.m_LightmapFormat,
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        if (ShaderTextureFallbackDecoder.TryReadHighPrecisionFallback(texture, mips, faces, dimension, filterMode, wrapU, wrapV, wrapW, aniso, mipBias, assetCacheKey, out var highPrecision))
        {
            return highPrecision;
        }
        return ShaderTextureFallbackDecoder.DecodeFallbackTextureToRgba8(
            texture, width, height, faces, dimension, filterMode, wrapU, wrapV, wrapW, aniso, mipBias, linearColorSpace, assetCacheKey);
    }

    internal static (int FilterMode, int WrapU, int WrapV, int WrapW, int Aniso, float MipBias) ClampTextureSettings(GLTextureSettings? settings)
    {
        if (settings == null)
        {
            return (1, 0, 0, 0, 1, 0f);
        }
        int filterMode = Math.Clamp(settings.m_FilterMode, 0, 2);
        int wrapU = Math.Clamp(settings.m_WrapMode, 0, 3);
        int wrapV = Math.Clamp(settings.m_WrapV, 0, 3);
        int wrapW = Math.Clamp(settings.m_WrapW, 0, 3);
        int aniso = Math.Clamp(settings.m_Aniso, 0, 16);
        float mipBias = float.IsFinite(settings.m_MipBias) ? Math.Clamp(settings.m_MipBias, -16f, 16f) : 0f;
        return (filterMode, wrapU, wrapV, wrapW, aniso, mipBias);
    }

    private static byte[] ConvertRgb24ToRgba32(byte[] data, string name)
    {
        if (data.Length % 3 != 0)
        {
            throw new InvalidDataException($"Invalid RGB24 data on '{name}'.");
        }
        var rgba = new byte[checked(data.Length / 3 * 4)];
        int source = 0;
        int destination = 0;
        if (Vector128.IsHardwareAccelerated && data.Length >= 16)
        {
            var shuffleMask = Vector128.Create((byte)0, 1, 2, 0, 3, 4, 5, 0, 6, 7, 8, 0, 9, 10, 11, 0);
            var rgbMask = Vector128.Create((byte)255, 255, 255, 0, 255, 255, 255, 0, 255, 255, 255, 0, 255, 255, 255, 0);
            var alphaMask = Vector128.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(data);
            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(rgba);
            int simdLimit = data.Length - 16;
            while (source <= simdLimit)
            {
                var vec = Vector128.LoadUnsafe(ref srcRef, (nuint)source);
                var packed = (Vector128.Shuffle(vec, shuffleMask) & rgbMask) | alphaMask;
                packed.StoreUnsafe(ref dstRef, (nuint)destination);
                source += 12;
                destination += 16;
            }
        }
        for (; source < data.Length; source += 3, destination += 4)
        {
            rgba[destination] = data[source];
            rgba[destination + 1] = data[source + 1];
            rgba[destination + 2] = data[source + 2];
            rgba[destination + 3] = 255;
        }
        return rgba;
    }

    private static byte[] ConvertArgb32ToRgba32(byte[] data, string name)
    {
        if (data.Length % 4 != 0)
        {
            throw new InvalidDataException($"Invalid ARGB32 data on '{name}'.");
        }
        var rgba = new byte[data.Length];
        int i = 0;
        if (Vector256.IsHardwareAccelerated && data.Length >= 32)
        {
            var mask256 = Vector256.Create(
                (byte)1, 2, 3, 0, 5, 6, 7, 4, 9, 10, 11, 8, 13, 14, 15, 12,
                17, 18, 19, 16, 21, 22, 23, 20, 25, 26, 27, 24, 29, 30, 31, 28);
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(data);
            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(rgba);
            int simdLimit = data.Length - 32;
            while (i <= simdLimit)
            {
                Vector256.Shuffle(Vector256.LoadUnsafe(ref srcRef, (nuint)i), mask256)
                    .StoreUnsafe(ref dstRef, (nuint)i);
                i += 32;
            }
        }
        if (Vector128.IsHardwareAccelerated && i <= data.Length - 16)
        {
            var mask128 = Vector128.Create((byte)1, 2, 3, 0, 5, 6, 7, 4, 9, 10, 11, 8, 13, 14, 15, 12);
            ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(data);
            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(rgba);
            int simdLimit = data.Length - 16;
            while (i <= simdLimit)
            {
                Vector128.Shuffle(Vector128.LoadUnsafe(ref srcRef, (nuint)i), mask128)
                    .StoreUnsafe(ref dstRef, (nuint)i);
                i += 16;
            }
        }
        for (; i < data.Length; i += 4)
        {
            rgba[i] = data[i + 1];
            rgba[i + 1] = data[i + 2];
            rgba[i + 2] = data[i + 3];
            rgba[i + 3] = data[i];
        }
        return rgba;
    }

    private static ShaderPreviewTexture ReadTexture2DArrayUncached(
        Texture2DArray array,
        bool linearColorSpace,
        string? assetCacheKey,
        bool allowDirectMobileCompressed = true)
    {
        int width = array.m_Width;
        int height = array.m_Height;
        int slices = array.m_Depth;
        int mips = array.m_MipCount > 0 ? array.m_MipCount : 1;
        int maxMips = width > 0 && height > 0 ? 1 + BitOperations.Log2((uint)Math.Max(width, height)) : 0;

        ResourceReader? dataReader = array.image_data;
        if ((dataReader == null || dataReader.Size <= 0)
            && array.m_StreamData is { size: > 0 } stream
            && !string.IsNullOrEmpty(stream.path)
            && array.assetsFile != null)
        {
            dataReader = new ResourceReader(stream.path, array.assetsFile, stream.offset, stream.size);
        }

        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            slices is <= 0 or > 2048 || mips < 1 || mips > maxMips ||
            dataReader == null || dataReader.Size <= 0 || dataReader.Size > Array.MaxLength)
        {
            throw new InvalidDataException($"Invalid Texture2DArray dimensions or mip data for '{array.m_Name}'.");
        }

        TextureFormat unityFormat = array.m_TextureFormat;
        if (unityFormat == default && array.m_Format != 0 &&
            Texture2DArray.TryMapGraphicsFormatToTextureFormat(array.m_Format, out var mappedFormat))
        {
            unityFormat = mappedFormat;
        }
        if (unityFormat == default)
        {
            throw new NotSupportedException($"Unsupported Texture2DArray format ({array.m_Format}) on '{array.m_Name}'.");
        }

        var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) = ClampTextureSettings(array.m_TextureSettings);
        bool isSwitch = array.platform == BuildTarget.Switch;
        bool isSrgbAuthored = IsSrgbAuthoredTexture(array);
        bool isSignedBc6h = unityFormat == TextureFormat.BC6H && array.m_GraphicsFormat == 107;
        bool isSignedSnorm8 = array.m_GraphicsFormat != 0 && ShaderTextureFallbackDecoder.IsSignedSnorm8GraphicsFormat(array.m_GraphicsFormat);

        if (!isSwitch
            && !isSignedBc6h
            && !isSignedSnorm8
            && unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched
                or TextureFormat.ETC_RGB4Crunched or TextureFormat.ETC2_RGBA8Crunched)
            && TryMapDirectTextureFormat(unityFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out _, allowDirectMobileCompressed))
        {
            byte[] data = dataReader.GetData();
            if (unityFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, array.m_Name);
            }
            else if (unityFormat == TextureFormat.ARGB32)
            {
                data = ConvertArgb32ToRgba32(data, array.m_Name);
            }

            long expectedTotal = ComputeExpectedTextureBytes(width, height, mips, slices, format, bytesPerBlock, blockCompressed);
            long expectedMip0Total = ComputeExpectedTextureBytes(width, height, 1, slices, format, bytesPerBlock, blockCompressed);
            int effectiveMips = mips;
            byte[]? uploadBytes = null;

            if (data.Length == expectedTotal)
            {
                uploadBytes = data;
            }
            else if (mips > 1 && data.Length == expectedMip0Total)
            {
                effectiveMips = 1;
                uploadBytes = data;
            }
            else if (data.Length > expectedTotal && data.Length % slices == 0)
            {
                long sliceStride = data.Length / slices;
                long expectedPerSlice = expectedTotal / slices;
                if (sliceStride >= expectedPerSlice && expectedTotal <= int.MaxValue)
                {
                    uploadBytes = new byte[(int)expectedTotal];
                    for (int s = 0; s < slices; s++)
                    {
                        Buffer.BlockCopy(data, (int)(s * sliceStride), uploadBytes, (int)(s * expectedPerSlice), (int)expectedPerSlice);
                    }
                }
            }

            if (uploadBytes != null)
            {
                bool srgb = linearColorSpace && isSrgbAuthored && IsSrgbCapableDirectFormat(format);
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, uploadBytes,
                    filterMode, wrapU, aniso, mipBias, ArraySize: slices, Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: srgb,
                    WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        if (ShaderTextureFallbackDecoder.TryReadHighPrecisionTexture2DArray(
                array, dataReader!, unityFormat, width, height, slices, mips,
                filterMode, wrapU, wrapV, wrapW, aniso, mipBias, assetCacheKey, out var highPrecisionArray))
        {
            return highPrecisionArray;
        }

        // Fallback CPU decode per slice and mip via Texture2DConverter -> tightly packed RGBA8 Texture2DArray.
        long totalRgbaBytesLong = 0;
        for (int level = 0; level < mips; level++)
        {
            totalRgbaBytesLong = checked(totalRgbaBytesLong + (long)Math.Max(1, width >> level) * Math.Max(1, height >> level) * 4 * slices);
        }
        if (totalRgbaBytesLong <= 0 || totalRgbaBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"Decoded Texture2DArray '{array.m_Name}' exceeds the maximum managed buffer length.");
        }

        var decoded = new byte[(int)totalRgbaBytesLong];

        var decodeArray = array;
        if (!ReferenceEquals(array.image_data, dataReader))
        {
            decodeArray = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
            decodeArray.m_Name = array.m_Name;
            decodeArray.m_Width = width;
            decodeArray.m_Height = height;
            decodeArray.m_Depth = slices;
            decodeArray.m_MipCount = mips;
            decodeArray.m_TextureFormat = unityFormat;
            decodeArray.version = array.version ?? [2022, 3, 0];
            decodeArray.platform = array.platform;
            decodeArray.image_data = dataReader!;
        }

        int offset = 0;
        for (int slice = 0; slice < slices; slice++)
        {
            for (int level = 0; level < mips; level++)
            {
                int mipWidth = Math.Max(1, width >> level);
                int mipHeight = Math.Max(1, height >> level);
                int mipBytes = checked(mipWidth * mipHeight * 4);
                var converter = Texture2DConverter.CreateForTexture2DArraySlice(decodeArray, slice, level);
                if (!converter.CanDecode())
                {
                    throw new NotSupportedException($"Unsupported preview Texture2DArray format {unityFormat} on '{array.m_Name}'.");
                }
                if (!ShaderTextureFallbackDecoder.TryDecodeTexture2D(converter, decoded.AsSpan(offset, mipBytes), unityFormat, array.m_Name))
                {
                    throw new InvalidDataException($"Failed to decode slice {slice} of {unityFormat} Texture2DArray '{array.m_Name}' mip {level}.");
                }
                offset += mipBytes;
            }
        }

        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);
        bool decodedSrgb = linearColorSpace && isSrgbAuthored && !ShaderTextureFallbackDecoder.IsLinearOnlyTextureFormat(unityFormat);
        return new ShaderPreviewTexture(width, height, MipCount: mips, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso, mipBias,
            ArraySize: slices, Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: decodedSrgb,
            WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
    }

    private static ShaderPreviewTexture ReadTexture3DUncached(
        Texture3D volume,
        bool linearColorSpace,
        string? assetCacheKey)
    {
        int width = volume.m_Width;
        int height = volume.m_Height;
        int depth = volume.m_Depth;
        int mips = volume.m_MipCount > 0 ? volume.m_MipCount : 1;
        int maxMips = width > 0 && height > 0 && depth > 0
            ? 1 + BitOperations.Log2((uint)Math.Max(Math.Max(width, height), depth))
            : 0;

        ResourceReader? dataReader = volume.image_data;
        if ((dataReader == null || dataReader.Size <= 0)
            && volume.m_StreamData is { size: > 0 } stream
            && !string.IsNullOrEmpty(stream.path)
            && volume.assetsFile != null)
        {
            dataReader = new ResourceReader(stream.path, volume.assetsFile, stream.offset, stream.size);
        }

        if (width is <= 0 or > 2048 || height is <= 0 or > 2048 || depth is <= 0 or > 2048 ||
            mips < 1 || mips > maxMips ||
            dataReader == null || dataReader.Size <= 0 || dataReader.Size > Array.MaxLength)
        {
            throw new InvalidDataException($"Invalid Texture3D dimensions or mip data for '{volume.m_Name}'.");
        }

        TextureFormat unityFormat = volume.m_TextureFormat;
        if (unityFormat == default && volume.m_Format != 0)
        {
            if (Texture2DArray.TryMapGraphicsFormatToTextureFormat(volume.m_Format, out var mappedFormat))
            {
                unityFormat = mappedFormat;
            }
            else if (Enum.IsDefined(typeof(TextureFormat), volume.m_Format))
            {
                unityFormat = (TextureFormat)volume.m_Format;
            }
        }
        if (unityFormat == default)
        {
            throw new NotSupportedException($"Unsupported Texture3D format ({volume.m_Format}) on '{volume.m_Name}'.");
        }

        var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) = ClampTextureSettings(volume.m_TextureSettings);
        bool isSwitch = volume.platform == BuildTarget.Switch;
        bool isSrgbAuthored = IsSrgbAuthoredTexture(volume);
        bool isSignedBc6h = unityFormat == TextureFormat.BC6H && volume.m_GraphicsFormat == 107;
        bool isSignedSnorm8 = volume.m_GraphicsFormat != 0 && ShaderTextureFallbackDecoder.IsSignedSnorm8GraphicsFormat(volume.m_GraphicsFormat);

        if (!isSwitch
            && !isSignedBc6h
            && !isSignedSnorm8
            && unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched
                or TextureFormat.ETC_RGB4Crunched or TextureFormat.ETC2_RGBA8Crunched)
            && TryMapDirectTextureFormat(unityFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out _)
            && !PreviewTextureFormatInfo.IsEtc2OrEac(format)
            && !PreviewTextureFormatInfo.IsAstcLdr(format))
        {
            byte[] data = dataReader.GetData();
            if (unityFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, volume.m_Name);
            }
            else if (unityFormat == TextureFormat.ARGB32)
            {
                data = ConvertArgb32ToRgba32(data, volume.m_Name);
            }

            long expectedTotal = ComputeExpectedTexture3DBytes(width, height, depth, mips, format, bytesPerBlock, blockCompressed);
            long expectedMip0Total = ComputeExpectedTexture3DBytes(width, height, depth, 1, format, bytesPerBlock, blockCompressed);
            int effectiveMips = mips;
            byte[]? uploadBytes = null;

            if (data.Length == expectedTotal)
            {
                uploadBytes = data;
            }
            else if (mips > 1 && data.Length == expectedMip0Total)
            {
                effectiveMips = 1;
                uploadBytes = data;
            }
            else if (data.Length > expectedTotal && expectedTotal <= int.MaxValue)
            {
                uploadBytes = new byte[(int)expectedTotal];
                Buffer.BlockCopy(data, 0, uploadBytes, 0, (int)expectedTotal);
            }
            else if (mips > 1 && data.Length > expectedMip0Total && expectedMip0Total <= int.MaxValue)
            {
                effectiveMips = 1;
                uploadBytes = new byte[(int)expectedMip0Total];
                Buffer.BlockCopy(data, 0, uploadBytes, 0, (int)expectedMip0Total);
            }

            if (uploadBytes != null)
            {
                bool srgb = linearColorSpace && isSrgbAuthored && IsSrgbCapableDirectFormat(format);
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, uploadBytes,
                    filterMode, wrapU, aniso, mipBias, ArraySize: 1, VolumeDepth: depth,
                    Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        if (ShaderTextureFallbackDecoder.TryReadHighPrecisionTexture3D(
                volume, dataReader!, unityFormat, width, height, depth, mips,
                filterMode, wrapU, wrapV, wrapW, aniso, mipBias, assetCacheKey, out var highPrecision3D))
        {
            return highPrecision3D;
        }

        ShaderTextureFallbackDecoder.TryReadHighPrecisionTexture3DMipChainToRgba8(
            volume, dataReader!, unityFormat, width, height, depth, mips,
            filterMode, wrapU, wrapV, wrapW, aniso, mipBias, linearColorSpace, isSrgbAuthored, assetCacheKey,
            out var decoded3D);
        return decoded3D;
    }

    private static bool IsSrgbCapableDirectFormat(PreviewTextureFormat format) => format is
        PreviewTextureFormat.Bc1Unorm or
        PreviewTextureFormat.Bc2Unorm or
        PreviewTextureFormat.Bc3Unorm or
        PreviewTextureFormat.Bc7Unorm or
        PreviewTextureFormat.Etc2Rgb8Unorm or
        PreviewTextureFormat.Etc2Rgb8A1Unorm or
        PreviewTextureFormat.Etc2Rgba8Unorm or
        PreviewTextureFormat.Astc4x4Unorm or
        PreviewTextureFormat.Astc5x5Unorm or
        PreviewTextureFormat.Astc6x6Unorm or
        PreviewTextureFormat.Astc8x8Unorm or
        PreviewTextureFormat.Astc10x10Unorm or
        PreviewTextureFormat.Astc12x12Unorm or
        PreviewTextureFormat.Rgba8Unorm or
        PreviewTextureFormat.Bgra8Unorm;

    private static long ComputeExpectedTexture3DBytes(int width, int height, int depth, int mips, PreviewTextureFormat format, int bytesPerBlock, bool blockCompressed)
    {
        long bw = blockCompressed ? PreviewTextureFormatInfo.GetBlockWidth(format) : 1L;
        long bh = blockCompressed ? PreviewTextureFormatInfo.GetBlockHeight(format) : 1L;
        long total = 0;
        for (int mip = 0; mip < mips; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            int d = Math.Max(1, depth >> mip);
            long cols = blockCompressed ? (w + bw - 1) / bw : w;
            long rows = blockCompressed ? (h + bh - 1) / bh : h;
            total += cols * rows * bytesPerBlock * d;
        }
        return total;
    }

    private static bool TryMapDirectTextureFormat(
        TextureFormat unityFormat,
        out PreviewTextureFormat format,
        out int bytesPerBlock,
        out bool blockCompressed,
        out bool allowFallbackOnSizeMismatch,
        bool allowDirectMobileCompressed = true)
    {
        allowFallbackOnSizeMismatch = false;
        switch (unityFormat)
        {
            case TextureFormat.DXT1 or TextureFormat.DXT1Crunched:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc1Unorm, 8, true);
                return true;
            case TextureFormat.DXT3:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc2Unorm, 16, true);
                return true;
            case TextureFormat.DXT5 or TextureFormat.DXT5Crunched:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc3Unorm, 16, true);
                return true;
            case TextureFormat.BC4:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc4Unorm, 8, true);
                return true;
            case TextureFormat.BC5:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc5Unorm, 16, true);
                return true;
            case TextureFormat.BC6H:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc6hUf16, 16, true);
                return true;
            case TextureFormat.BC7:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc7Unorm, 16, true);
                return true;
            case TextureFormat.ETC_RGB4 or TextureFormat.ETC2_RGB or TextureFormat.ETC_RGB4Crunched when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Etc2Rgb8Unorm, 8, true, true);
                return true;
            case TextureFormat.ETC2_RGBA1 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Etc2Rgb8A1Unorm, 8, true, true);
                return true;
            case TextureFormat.ETC2_RGBA8 or TextureFormat.ETC2_RGBA8Crunched when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Etc2Rgba8Unorm, 16, true, true);
                return true;
            case TextureFormat.EAC_R when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.EacR11Unorm, 8, true, true);
                return true;
            case TextureFormat.EAC_R_SIGNED when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.EacR11Snorm, 8, true, true);
                return true;
            case TextureFormat.EAC_RG when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.EacRg11Unorm, 16, true, true);
                return true;
            case TextureFormat.EAC_RG_SIGNED when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.EacRg11Snorm, 16, true, true);
                return true;
            case TextureFormat.ASTC_RGB_4x4 or TextureFormat.ASTC_RGBA_4x4 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Astc4x4Unorm, 16, true, true);
                return true;
            case TextureFormat.ASTC_RGB_5x5 or TextureFormat.ASTC_RGBA_5x5 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Astc5x5Unorm, 16, true, true);
                return true;
            case TextureFormat.ASTC_RGB_6x6 or TextureFormat.ASTC_RGBA_6x6 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Astc6x6Unorm, 16, true, true);
                return true;
            case TextureFormat.ASTC_RGB_8x8 or TextureFormat.ASTC_RGBA_8x8 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Astc8x8Unorm, 16, true, true);
                return true;
            case TextureFormat.ASTC_RGB_10x10 or TextureFormat.ASTC_RGBA_10x10 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Astc10x10Unorm, 16, true, true);
                return true;
            case TextureFormat.ASTC_RGB_12x12 or TextureFormat.ASTC_RGBA_12x12 when allowDirectMobileCompressed:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Astc12x12Unorm, 16, true, true);
                return true;
            case TextureFormat.Alpha8:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.A8Unorm, 1, false);
                return true;
            case TextureFormat.RGB565:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.B5G6R5Unorm, 2, false);
                return true;
            case TextureFormat.ARGB4444:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.B4G4R4A4Unorm, 2, false);
                return true;
            case TextureFormat.BGRA32:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bgra8Unorm, 4, false);
                return true;
            case TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.RGB24:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Rgba8Unorm, 4, false);
                return true;
            case TextureFormat.R8:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R8Unorm, 1, false, true);
                return true;
            case TextureFormat.R16:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R16Unorm, 2, false, true);
                return true;
            case TextureFormat.RG16:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rg8Unorm, 2, false, true);
                return true;
            case TextureFormat.RHalf:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R16Float, 2, false, true);
                return true;
            case TextureFormat.RGHalf:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rg16Float, 4, false, true);
                return true;
            case TextureFormat.RGBAHalf:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rgba16Float, 8, false, true);
                return true;
            case TextureFormat.RFloat:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.R32Float, 4, false, true);
                return true;
            case TextureFormat.RGBAFloat:
                (format, bytesPerBlock, blockCompressed, allowFallbackOnSizeMismatch) = (PreviewTextureFormat.Rgba32Float, 16, false, true);
                return true;
            default:
                format = default;
                bytesPerBlock = 0;
                blockCompressed = false;
                return false;
        }
    }

    private static long ComputeExpectedTextureBytes(int width, int height, int mips, int faces, PreviewTextureFormat format, int bytesPerBlock, bool blockCompressed)
    {
        long bw = blockCompressed ? PreviewTextureFormatInfo.GetBlockWidth(format) : 1L;
        long bh = blockCompressed ? PreviewTextureFormatInfo.GetBlockHeight(format) : 1L;
        long perFace = 0;
        for (int mip = 0; mip < mips; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            long cols = blockCompressed ? (w + bw - 1) / bw : w;
            long rows = blockCompressed ? (h + bh - 1) / bh : h;
            perFace += cols * rows * bytesPerBlock;
        }
        return perFace * faces;
    }
}

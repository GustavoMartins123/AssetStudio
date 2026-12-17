using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Texture2DDecoder;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal static UrpDynamicTextureKind ClassifyUrpDynamicTexture(string name, ShaderPreviewTextureDimension dimension)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube)
        {
            return name switch
            {
                "unity_SpecCube0" => UrpDynamicTextureKind.SpecCube0,
                "unity_SpecCube1" => UrpDynamicTextureKind.SpecCube1,
                "_GlossyEnvironmentCubeMap" => UrpDynamicTextureKind.GlossyEnvironmentCube,
                _ => UrpDynamicTextureKind.None
            };
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D)
        {
            return name switch
            {
                "_DBufferTexture0" => UrpDynamicTextureKind.UrpDBuffer0,
                "_DBufferTexture1" => UrpDynamicTextureKind.UrpDBuffer1,
                "_DBufferTexture2" => UrpDynamicTextureKind.UrpDBuffer2,
                "_CameraNormalsTexture" => UrpDynamicTextureKind.CameraNormalsTexture,
                "_RenderingLayersTexture" or "_CameraRenderingLayersTexture" => UrpDynamicTextureKind.RenderingLayersTexture,
                "_ScreenSpaceOcclusionTexture" => UrpDynamicTextureKind.ScreenSpaceOcclusion,
                "urp_ReflProbes_Atlas" => UrpDynamicTextureKind.ReflectionProbeAtlas,
                _ => UrpDynamicTextureKind.None
            };
        }

        return UrpDynamicTextureKind.None;
    }

    internal static bool IsRuntimeRenderTextureReference(
        PPtr<Texture> reference,
        SerializedFile? source,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        CancellationToken token)
    {
        if (reference.IsNull || source == null)
            return false;

        if (!reference.TryGetAssetsFile(out var target) && source.assetsManager?.LazyLoading == true)
        {
            loadExternalSources(source, token);
            reference.ResetCache();
            reference.TryGetAssetsFile(out target);
        }

        if (target == null)
            return false;

        if (target.ObjectInfoDic != null
            && target.ObjectInfoDic.TryGetValue(reference.m_PathID, out var info)
            && info != null
            && (ClassIDType)info.classID is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture)
        {
            return true;
        }

        if (target.TryGetObject(reference.m_PathID, out var obj)
            && obj != null
            && obj.type is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture)
        {
            return true;
        }

        var handle = source.assetsManager?.ProjectIndex.GetHandle(target, reference.m_PathID);
        return handle?.Type is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture;
    }

    internal static ShaderPreviewTexture CreateDeclaredTexture(
        string name,
        string? declared,
        ShaderPreviewTextureDimension dimension,
        bool linearColorSpace = false,
        IRenderPipelineProvider? pipelineProvider = null,
        bool reversedZ = false)
    {
        bool cube = dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray;
        string normalized = (declared ?? string.Empty).Trim().ToLowerInvariant();
        if (dimension == ShaderPreviewTextureDimension.Cube && normalized == "_skybox")
        {
            return CreateReflectionProbe(PreviewAmbientLinear, srgb: linearColorSpace);
        }
        if (dimension == ShaderPreviewTextureDimension.TextureCubeArray && normalized == "_skybox")
        {
            return SoftUniformDefaults.CreateReflectionProbeCubeArray(PreviewAmbientLinear, srgb: linearColorSpace);
        }

        byte[]? value = normalized switch
        {
            "" when cube => [128, 128, 128, 255],
            "white" or "" => [255, 255, 255, 255],
            "black" => [0, 0, 0, 255],
            "gray" or "grey" or "lineargray" or "lineargrey" or "mask" => [128, 128, 128, 255],
            "red" => [255, 0, 0, 255],
            "green" => [0, 255, 0, 255],
            "blue" => [0, 0, 255, 255],
            "bump" or "normal" when !cube => [128, 128, 255, 255],
            _ => null
        };

        if (value == null)
        {
            if (pipelineProvider?.TryProvideDefaultTexture(name, dimension, PreviewAmbientLinear, reversedZ) is { } pipelineDefault)
            {
                return pipelineDefault;
            }
            if (pipelineProvider?.Kind == RenderPipelineKind.Hdrp)
                throw new NotSupportedException($"Unknown HDRP texture default '{declared}' for '{name}'.");
            // Unity's official ShaderLab fallback for unrecognized default texture names:
            // neutral gray (0.5, 0.5, 0.5, 1) for 2D/3D/2DArray and neutral black for Cube.
            value = cube ? [0, 0, 0, 255] : [128, 128, 128, 255];
        }

        return dimension switch
        {
            ShaderPreviewTextureDimension.Cube => CreateSolidTexture(value, 6),
            ShaderPreviewTextureDimension.TextureCubeArray => SoftUniformDefaults.CreateSolidCubeArray(value, cubeCount: 1),
            ShaderPreviewTextureDimension.Texture2DArray => SoftUniformDefaults.CreateSolid2DArray(value, arraySize: 2),
            ShaderPreviewTextureDimension.Texture3D => SoftUniformDefaults.CreateSolid3D(value),
            _ => CreateSolidTexture(value, 1)
        };
    }

    private static ShaderPreviewTexture CreateDeclaredTexture(string name, string declared, bool cube, bool linearColorSpace = false) =>
        CreateDeclaredTexture(
            name,
            declared,
            cube ? ShaderPreviewTextureDimension.Cube : ShaderPreviewTextureDimension.Texture2D,
            linearColorSpace);

    internal static ShaderPreviewTexture CreateClipMask()
    {
        const int size = 32;
        var pixels = new byte[size * size * 4];
        for (int y = 1; y < size - 1; y++)
        {
            pixels.AsSpan((y * size + 1) * 4, (size - 2) * 4).Fill(255);
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0);
    }

    private static ShaderPreviewTexture CreateSolidTexture(byte[] color, int faces)
    {
        var pixels = new byte[4 * faces];
        for (int face = 0; face < faces; face++)
        {
            color.CopyTo(pixels, face * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 0, 1, 1, 0, faces,
            Dimension: faces == 6 ? ShaderPreviewTextureDimension.Cube : ShaderPreviewTextureDimension.Texture2D);
    }

    private static ShaderPreviewTexture CreateReflectionProbe(NumericsVector3 ambient, bool srgb = true) =>
        SoftUniformDefaults.CreateReflectionProbe(ambient, srgb);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension) =>
        ReadTexture(asset, dimension, linearColorSpace: false, cache: null);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace) =>
        ReadTexture(asset, dimension, linearColorSpace, cache: null);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace, ShaderPreviewSceneCache? cache) =>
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

        int colorSpace;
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
                colorSpace = img.m_ColorSpace;
                unityFormat = img.m_TextureFormat;
                isSwitch = img.platform == BuildTarget.Switch;
                is2DOrCube = true;
                break;
            case Texture2D texture2D:
                colorSpace = texture2D.m_ColorSpace;
                unityFormat = texture2D.m_TextureFormat;
                isSwitch = texture2D.platform == BuildTarget.Switch;
                is2DOrCube = true;
                break;
            case Texture2DArray array:
                colorSpace = array.m_ColorSpace;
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
                colorSpace = volume.m_ColorSpace;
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

        if (colorSpace != 1)
        {
            return false;
        }

        if (!isSwitch
            && (is2DOrCube || unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched))
            && TryMapDirectTextureFormat(unityFormat, out var format, out _, out _, out _))
        {
            return format is PreviewTextureFormat.Bc1Unorm
                or PreviewTextureFormat.Bc3Unorm
                or PreviewTextureFormat.Bc7Unorm
                or PreviewTextureFormat.Rgba8Unorm
                or PreviewTextureFormat.Bgra8Unorm;
        }

        return !IsLinearOnlyTextureFormat(unityFormat);
    }

    internal static ShaderPreviewTexture ReadTextureUncached(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace, string? assetCacheKey)
    {
        if (asset is Texture2DArray textureArray && dimension == ShaderPreviewTextureDimension.Texture2DArray)
        {
            return ReadTexture2DArrayUncached(textureArray, linearColorSpace, assetCacheKey);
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
        if (!isSwitch && TryMapDirectTextureFormat(texture.m_TextureFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out bool allowFallbackOnSizeMismatch))
        {
            byte[] data = texture.image_data.GetData();
            if (texture.m_TextureFormat is TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            {
                if (faces != 1)
                {
                    throw new NotSupportedException($"Crunch cubemap '{texture.m_Name}' is not a supported preview texture.");
                }
                if (IsUnityCrunchVersion(texture.version ?? texture.assetsFile?.version))
                {
                    data = UnpackUnityCrunchedMips(texture.m_Name, data, width, height, mips, bytesPerBlock);
                    effectiveMips = mips;
                }
                else
                {
                    data = UnpackCrunchedMips(texture.m_Name, data, width, height, mips, bytesPerBlock);
                }
            }
            else if (texture.m_TextureFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, texture.m_Name);
            }
            else if (texture.m_TextureFormat == TextureFormat.ARGB32)
            {
                ConvertArgb32ToRgba32InPlace(data, texture.m_Name);
            }

            if (!allowFallbackOnSizeMismatch || data.Length == ComputeExpectedTextureBytes(width, height, effectiveMips, faces, bytesPerBlock, blockCompressed))
            {
                bool srgb = linearColorSpace && texture.m_ColorSpace == 1 && format is
                    PreviewTextureFormat.Bc1Unorm or PreviewTextureFormat.Bc3Unorm or PreviewTextureFormat.Bc7Unorm or
                    PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, data,
                    filterMode, wrapU, aniso, mipBias, faces, Dimension: dimension, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D
            && TryReadHighPrecisionFallback(texture, mips, filterMode, wrapU, wrapV, wrapW, aniso, mipBias, assetCacheKey, out var highPrecision))
        {
            return highPrecision;
        }
        return DecodeFallbackTextureToRgba8(texture, width, height, faces, dimension, filterMode, wrapU, wrapV, wrapW, aniso, mipBias, linearColorSpace, assetCacheKey);
    }

    private static (int FilterMode, int WrapU, int WrapV, int WrapW, int Aniso, float MipBias) ClampTextureSettings(GLTextureSettings? settings)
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
        var rgba = new byte[data.Length / 3 * 4];
        for (int source = 0, destination = 0; source < data.Length; source += 3, destination += 4)
        {
            data.AsSpan(source, 3).CopyTo(rgba.AsSpan(destination, 3));
            rgba[destination + 3] = 255;
        }
        return rgba;
    }

    private static void ConvertArgb32ToRgba32InPlace(byte[] data, string name)
    {
        if (data.Length % 4 != 0)
        {
            throw new InvalidDataException($"Invalid ARGB32 data on '{name}'.");
        }
        for (int i = 0; i < data.Length; i += 4)
        {
            (data[i], data[i + 1], data[i + 2], data[i + 3]) = (data[i + 1], data[i + 2], data[i + 3], data[i]);
        }
    }

    private static ShaderPreviewTexture ReadTexture2DArrayUncached(
        Texture2DArray array,
        bool linearColorSpace,
        string? assetCacheKey)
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

        if (!isSwitch
            && unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            && TryMapDirectTextureFormat(unityFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out _))
        {
            byte[] data = dataReader.GetData();
            if (unityFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, array.m_Name);
            }
            else if (unityFormat == TextureFormat.ARGB32)
            {
                ConvertArgb32ToRgba32InPlace(data, array.m_Name);
            }

            long expectedTotal = ComputeExpectedTextureBytes(width, height, mips, slices, bytesPerBlock, blockCompressed);
            long expectedMip0Total = ComputeExpectedTextureBytes(width, height, 1, slices, bytesPerBlock, blockCompressed);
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
                bool srgb = linearColorSpace && array.m_ColorSpace == 1 && format is
                    PreviewTextureFormat.Bc1Unorm or PreviewTextureFormat.Bc3Unorm or PreviewTextureFormat.Bc7Unorm or
                    PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, uploadBytes,
                    filterMode, wrapU, aniso, mipBias, ArraySize: slices, Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: srgb,
                    WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        // Fallback CPU decode per slice and mip via Texture2DConverter -> tightly packed RGBA8 Texture2DArray.
        long totalRgbaBytesLong = 0;
        for (int level = 0; level < mips; level++)
            totalRgbaBytesLong = checked(totalRgbaBytesLong + (long)Math.Max(1, width >> level) * Math.Max(1, height >> level) * 4 * slices);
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
                    throw new NotSupportedException($"Unsupported preview Texture2DArray format {unityFormat} on '{array.m_Name}'.");
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(offset, mipBytes), unityFormat, array.m_Name))
                    throw new InvalidDataException($"Failed to decode slice {slice} of {unityFormat} Texture2DArray '{array.m_Name}' mip {level}.");
                offset += mipBytes;
            }
        }

        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);
        bool decodedSrgb = linearColorSpace && array.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(unityFormat);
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

        if (!isSwitch
            && unityFormat is not (TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            && TryMapDirectTextureFormat(unityFormat, out var format, out int bytesPerBlock, out bool blockCompressed, out _))
        {
            byte[] data = dataReader.GetData();
            if (unityFormat == TextureFormat.RGB24)
            {
                data = ConvertRgb24ToRgba32(data, volume.m_Name);
            }
            else if (unityFormat == TextureFormat.ARGB32)
            {
                ConvertArgb32ToRgba32InPlace(data, volume.m_Name);
            }

            long expectedTotal = ComputeExpectedTexture3DBytes(width, height, depth, mips, bytesPerBlock, blockCompressed);
            long expectedMip0Total = ComputeExpectedTexture3DBytes(width, height, depth, 1, bytesPerBlock, blockCompressed);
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
                bool srgb = linearColorSpace && volume.m_ColorSpace == 1 && format is
                    PreviewTextureFormat.Bc1Unorm or PreviewTextureFormat.Bc3Unorm or PreviewTextureFormat.Bc7Unorm or
                    PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
                return new ShaderPreviewTexture(width, height, effectiveMips, format, bytesPerBlock, blockCompressed, uploadBytes,
                    filterMode, wrapU, aniso, mipBias, ArraySize: 1, VolumeDepth: depth,
                    Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
                {
                    AssetCacheKey = assetCacheKey
                };
            }
        }

        // Fallback CPU decode per depth slice (mip 0) via Texture2DConverter -> tightly packed RGBA8 Texture3D.
        long sliceRgbaBytesLong = (long)width * height * 4;
        long totalRgbaBytesLong = sliceRgbaBytesLong * depth;
        if (sliceRgbaBytesLong <= 0 || totalRgbaBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"Decoded Texture3D '{volume.m_Name}' exceeds the maximum managed buffer length.");
        }

        byte[] raw = dataReader.GetData();
        if (raw.Length < depth || raw.Length % depth != 0)
        {
            throw new InvalidDataException($"Invalid {depth}-slice Texture3D layout on '{volume.m_Name}' ({unityFormat}).");
        }

        int sliceRgbaBytes = (int)sliceRgbaBytesLong;
        int rawSliceStride = raw.Length / depth;
        var decoded = new byte[(int)totalRgbaBytesLong];

        for (int slice = 0; slice < depth; slice++)
        {
            var sliceBytes = new byte[rawSliceStride];
            Buffer.BlockCopy(raw, slice * rawSliceStride, sliceBytes, 0, rawSliceStride);
            var sliceTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            sliceTex.m_Name = volume.m_Name;
            sliceTex.m_Width = width;
            sliceTex.m_Height = height;
            sliceTex.m_TextureFormat = unityFormat;
            sliceTex.version = volume.version ?? [2022, 3, 0];
            sliceTex.platform = volume.platform;
            sliceTex.image_data = new ResourceReader(sliceBytes);

            var converter = new Texture2DConverter(sliceTex);
            if (!converter.CanDecode())
            {
                throw new NotSupportedException($"Unsupported preview Texture3D format {unityFormat} on '{volume.m_Name}'.");
            }
            if (!TryDecodeTexture2D(converter, decoded.AsSpan(slice * sliceRgbaBytes, sliceRgbaBytes), unityFormat, volume.m_Name))
            {
                throw new InvalidDataException($"Failed to decode slice {slice} of {unityFormat} Texture3D '{volume.m_Name}'.");
            }
        }

        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);
        bool decodedSrgb = linearColorSpace && volume.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(unityFormat);
        return new ShaderPreviewTexture(width, height, MipCount: 1, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso, mipBias,
            ArraySize: 1, VolumeDepth: depth, Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: decodedSrgb,
            WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
    }

    private static long ComputeExpectedTexture3DBytes(int width, int height, int depth, int mips, int bytesPerBlock, bool blockCompressed)
    {
        long total = 0;
        for (int mip = 0; mip < mips; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            int d = Math.Max(1, depth >> mip);
            long cols = blockCompressed ? (w + 3) / 4 : w;
            long rows = blockCompressed ? (h + 3) / 4 : h;
            total += cols * rows * bytesPerBlock * d;
        }
        return total;
    }

    private static bool TryMapDirectTextureFormat(
        TextureFormat unityFormat,
        out PreviewTextureFormat format,
        out int bytesPerBlock,
        out bool blockCompressed,
        out bool allowFallbackOnSizeMismatch)
    {
        allowFallbackOnSizeMismatch = false;
        switch (unityFormat)
        {
            case TextureFormat.DXT1 or TextureFormat.DXT1Crunched:
                (format, bytesPerBlock, blockCompressed) = (PreviewTextureFormat.Bc1Unorm, 8, true);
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
            // Native uncompressed single/dual/HDR float formats supported directly by D3D11, OpenGL, and Vulkan.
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

    private static long ComputeExpectedTextureBytes(int width, int height, int mips, int faces, int bytesPerBlock, bool blockCompressed)
    {
        long perFace = 0;
        for (int mip = 0; mip < mips; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            long cols = blockCompressed ? (w + 3) / 4 : w;
            long rows = blockCompressed ? (h + 3) / 4 : h;
            perFace += cols * rows * bytesPerBlock;
        }
        return perFace * faces;
    }

    private static ShaderPreviewTexture DecodeFallbackTextureToRgba8(
        Texture2D texture,
        int width,
        int height,
        int faces,
        ShaderPreviewTextureDimension dimension,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        bool linearColorSpace,
        string? assetCacheKey)
    {
        long faceRgbaBytesLong = (long)width * height * 4;
        long totalRgbaBytesLong = faceRgbaBytesLong * faces;
        int decodedMipCount = faces == 1 ? Math.Max(1, texture.m_MipCount) : 1;
        if (faces == 1 && decodedMipCount > 1)
        {
            totalRgbaBytesLong = 0;
            for (int level = 0; level < decodedMipCount; level++)
                totalRgbaBytesLong = checked(totalRgbaBytesLong + (long)Math.Max(1, width >> level) * Math.Max(1, height >> level) * 4);
        }
        if (faceRgbaBytesLong <= 0 || totalRgbaBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"Decoded texture '{texture.m_Name}' exceeds the maximum managed buffer length.");
        }

        int faceRgbaBytes = (int)faceRgbaBytesLong;
        var decoded = new byte[(int)totalRgbaBytesLong];

        if (faces == 1)
        {
            int offset = 0;
            for (int level = 0; level < decodedMipCount; level++)
            {
                int mipWidth = Math.Max(1, width >> level);
                int mipHeight = Math.Max(1, height >> level);
                var converter = Texture2DConverter.CreateForMipLevel(texture, level);
                if (!converter.CanDecode())
                    throw new NotSupportedException($"Unsupported preview texture format {texture.m_TextureFormat} on '{texture.m_Name}'.");
                int mipBytes = checked(mipWidth * mipHeight * 4);
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(offset, mipBytes), texture.m_TextureFormat, texture.m_Name))
                    throw new InvalidDataException($"Failed to decode {texture.m_TextureFormat} texture '{texture.m_Name}' mip {level}.");
                offset += mipBytes;
            }
        }
        else
        {
            byte[] raw = texture.image_data.GetData();
            if (raw.Length < faces || raw.Length % faces != 0)
            {
                throw new InvalidDataException($"Invalid {faces}-face texture layout on '{texture.m_Name}' ({texture.m_TextureFormat}).");
            }
            int faceStride = raw.Length / faces;
            for (int face = 0; face < faces; face++)
            {
                var faceSlice = new byte[faceStride];
                Buffer.BlockCopy(raw, face * faceStride, faceSlice, 0, faceStride);
                var faceTexture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                faceTexture.m_Name = texture.m_Name;
                faceTexture.m_Width = width;
                faceTexture.m_Height = height;
                faceTexture.m_TextureFormat = texture.m_TextureFormat;
                faceTexture.version = texture.version ?? [2022, 3, 0];
                faceTexture.platform = texture.platform;
                faceTexture.m_PlatformBlob = texture.m_PlatformBlob;
                faceTexture.image_data = new ResourceReader(faceSlice);

                var converter = new Texture2DConverter(faceTexture);
                if (!converter.CanDecode())
                {
                    throw new NotSupportedException($"Unsupported preview cubemap format {texture.m_TextureFormat} on '{texture.m_Name}'.");
                }
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(face * faceRgbaBytes, faceRgbaBytes), texture.m_TextureFormat, texture.m_Name))
                {
                    throw new InvalidDataException($"Failed to decode face {face} of {texture.m_TextureFormat} cubemap '{texture.m_Name}'.");
                }
            }
        }

        // Texture2DConverter outputs BGRA32 in Unity's native bottom-up row layout (no Y-flip);
        // swizzle in-place to RGBA8 to match PreviewTextureFormat.Rgba8Unorm.
        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);

        bool srgb = linearColorSpace && texture.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(texture.m_TextureFormat);
        return new ShaderPreviewTexture(width, height, MipCount: decodedMipCount, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso,
            mipBias, faces, Dimension: dimension, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
    }

    private static bool TryDecodeTexture2D(Texture2DConverter converter, Span<byte> destination, TextureFormat format, string name)
    {
        try
        {
            return converter.DecodeTexture2D(destination);
        }
        catch (DllNotFoundException ex)
        {
            throw new NotSupportedException($"Native texture decoder is unavailable for {format} on '{name}'.", ex);
        }
        catch (TypeInitializationException ex) when (ex.InnerException is DllNotFoundException)
        {
            throw new NotSupportedException($"Native texture decoder is unavailable for {format} on '{name}'.", ex);
        }
    }

    private static bool IsLinearOnlyTextureFormat(TextureFormat format) => format is
        TextureFormat.R8 or TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RG32 or
        TextureFormat.RGB48 or TextureFormat.RGBA64 or
        TextureFormat.RHalf or TextureFormat.RGHalf or TextureFormat.RGBAHalf or
        TextureFormat.RFloat or TextureFormat.RGFloat or TextureFormat.RGBFloat or TextureFormat.RGBAFloat or
        TextureFormat.ARGBFloat or TextureFormat.RGB9e5Float or
        TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED or
        TextureFormat.ASTC_HDR_4x4 or TextureFormat.ASTC_HDR_5x5 or TextureFormat.ASTC_HDR_6x6 or
        TextureFormat.ASTC_HDR_8x8 or TextureFormat.ASTC_HDR_10x10 or TextureFormat.ASTC_HDR_12x12;

    internal static bool IsUnityCrunchVersion(int[]? version) =>
        version != null && (
            (version.Length > 0 && version[0] > 2017) ||
            (version.Length >= 2 && version[0] == 2017 && version[1] >= 3));

    private static byte[] UnpackUnityCrunchedMips(string name, byte[] data, int width, int height, int mips, int bytesPerBlock)
    {
        var mipLengths = new int[mips];
        long total = 0;
        for (int level = 0; level < mips; level++)
        {
            long columns = ((long)Math.Max(1, width >> level) + 3L) / 4L;
            long rows = ((long)Math.Max(1, height >> level) + 3L) / 4L;
            long mipLen = checked(columns * rows * bytesPerBlock);
            if (mipLen <= 0 || mipLen > Array.MaxLength)
            {
                throw new InvalidDataException($"UnityCrunch texture '{name}' mip {level} exceeds the maximum managed buffer length.");
            }
            mipLengths[level] = (int)mipLen;
            total = checked(total + mipLen);
        }
        if (total <= 0 || total > Array.MaxLength)
        {
            throw new InvalidDataException($"UnityCrunch texture '{name}' exceeds the maximum managed buffer length.");
        }
        var result = new byte[(int)total];
        int offset = 0;
        for (int level = 0; level < mipLengths.Length; level++)
        {
            byte[]? mip = TextureDecoder.UnpackUnityCrunch(data, (uint)level);
            if (mip == null || mip.Length != mipLengths[level])
            {
                throw new InvalidDataException($"Could not unpack UnityCrunch texture '{name}' at mip {level}.");
            }
            mip.CopyTo(result, offset);
            offset += mip.Length;
        }
        return result;
    }

    private static bool TryReadHighPrecisionFallback(
        Texture2D texture,
        int mips,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        string? assetCacheKey,
        out ShaderPreviewTexture result)
    {
        result = default!;
        if (texture.m_TextureFormat is not (
            TextureFormat.ARGBFloat or TextureFormat.RGBFloat or TextureFormat.RGB9e5Float or TextureFormat.BC6H
            or TextureFormat.RG32 or TextureFormat.RGB48 or TextureFormat.RGBA64))
        {
            return false;
        }
        long totalBytes = 0;
        for (int level = 0; level < mips; level++)
        {
            int expectedW = Math.Max(1, texture.m_Width >> level);
            int expectedH = Math.Max(1, texture.m_Height >> level);
            totalBytes = checked(totalBytes + (long)expectedW * expectedH * 16L);
        }
        if (totalBytes <= 0 || totalBytes > Array.MaxLength)
        {
            throw new InvalidDataException($"High-precision texture '{texture.m_Name}' exceeds the maximum managed buffer length.");
        }

        var pixels = new byte[(int)totalBytes];
        int offset = 0;
        for (int level = 0; level < mips; level++)
        {
            int expectedW = Math.Max(1, texture.m_Width >> level);
            int expectedH = Math.Max(1, texture.m_Height >> level);
            int mipBytes = checked(expectedW * expectedH * 16);
            Span<float> mipFloats = MemoryMarshal.Cast<byte, float>(pixels.AsSpan(offset, mipBytes));
            if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(texture, mipFloats, out int w, out int h, flipVertical: false, mipLevel: level))
            {
                throw new InvalidDataException($"Could not preserve precision for '{texture.m_Name}' at mip {level}.");
            }
            if (w != expectedW || h != expectedH)
            {
                throw new InvalidDataException($"Unexpected decoded mip dimensions for '{texture.m_Name}' at mip {level}.");
            }
            offset += mipBytes;
        }
        result = new ShaderPreviewTexture(
            texture.m_Width,
            texture.m_Height,
            mips,
            PreviewTextureFormat.Rgba32Float,
            16,
            false,
            pixels,
            filterMode,
            wrapU,
            aniso,
            mipBias,
            Dimension: ShaderPreviewTextureDimension.Texture2D,
            Srgb: false,
            WrapV: wrapV,
            WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
        return true;
    }

    private static byte[] UnpackCrunchedMips(string name, byte[] data, int width, int height, int mips, int bytesPerBlock)
    {
        var mipLengths = new int[mips];
        long total = 0;
        for (int level = 0; level < mips; level++)
        {
            long columns = ((long)Math.Max(1, width >> level) + 3L) / 4L;
            long rows = ((long)Math.Max(1, height >> level) + 3L) / 4L;
            long mipLen = checked(columns * rows * bytesPerBlock);
            if (mipLen <= 0 || mipLen > Array.MaxLength)
            {
                throw new InvalidDataException($"Crunch texture '{name}' mip {level} exceeds the maximum managed buffer length.");
            }
            mipLengths[level] = (int)mipLen;
            total = checked(total + mipLen);
        }
        if (total <= 0 || total > Array.MaxLength)
        {
            throw new InvalidDataException($"Crunch texture '{name}' exceeds the maximum managed buffer length.");
        }
        var result = new byte[(int)total];
        int offset = 0;
        for (int level = 0; level < mipLengths.Length; level++)
        {
            byte[]? mip = TextureDecoder.UnpackCrunchMip(data, (uint)level);
            if (mip == null || mip.Length != mipLengths[level])
            {
                throw new InvalidDataException($"Could not unpack Crunch texture '{name}' at mip {level}.");
            }
            mip.CopyTo(result, offset);
            offset += mip.Length;
        }
        return result;
    }
}

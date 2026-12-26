using System;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services.Shaders.Textures;

/// <summary>
/// Resolves declared default textures, neutral fallbacks, clip masks, URP dynamic texture classification,
/// and runtime RenderTexture slot detection.
/// </summary>
internal static class ShaderDefaultTextureResolver
{
    internal static readonly NumericsVector3 DefaultPreviewAmbientLinear = new(0.045f, 0.05f, 0.06f);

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
        {
            return false;
        }

        if (!reference.TryGetAssetsFile(out var target) && source.assetsManager?.LazyLoading == true)
        {
            loadExternalSources(source, token);
            reference.ResetCache();
            reference.TryGetAssetsFile(out target);
        }

        if (target == null)
        {
            return false;
        }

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
            return CreateReflectionProbe(DefaultPreviewAmbientLinear, srgb: linearColorSpace);
        }
        if (dimension == ShaderPreviewTextureDimension.TextureCubeArray && normalized == "_skybox")
        {
            return SoftUniformDefaults.CreateReflectionProbeCubeArray(DefaultPreviewAmbientLinear, srgb: linearColorSpace);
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
            if (pipelineProvider?.TryProvideDefaultTexture(name, dimension, DefaultPreviewAmbientLinear, reversedZ, linearColorSpace) is { } pipelineDefault)
            {
                return pipelineDefault;
            }
            if (pipelineProvider?.Kind == RenderPipelineKind.Hdrp)
            {
                string message = $"Unknown HDRP texture default '{declared}' for '{name}' ({dimension}).";
                Logger.Warning(message);
                throw new NotSupportedException(message);
            }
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

    internal static ShaderPreviewTexture CreateSolidTexture(byte[] color, int faces)
    {
        var pixels = new byte[4 * faces];
        for (int face = 0; face < faces; face++)
        {
            color.CopyTo(pixels, face * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 0, 1, 1, 0, faces,
            Dimension: faces == 6 ? ShaderPreviewTextureDimension.Cube : ShaderPreviewTextureDimension.Texture2D);
    }

    internal static ShaderPreviewTexture CreateReflectionProbe(NumericsVector3 ambient, bool srgb = true) =>
        SoftUniformDefaults.CreateReflectionProbe(ambient, srgb);

    internal static ShaderPreviewTexture CreateFarDepthTexture(bool reversedZ = true) =>
        new(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, BitConverter.GetBytes(reversedZ ? 0f : 1f), 0, 1, 1, 0);

    internal static byte[] ResolveNeutralUniversalFallbackColor(string texturePropertyName)
    {
        if (string.IsNullOrWhiteSpace(texturePropertyName))
        {
            return [255, 255, 255, 255];
        }

        if (texturePropertyName.Contains("Normal", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("Bump", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("_Nrm", StringComparison.OrdinalIgnoreCase))
        {
            return [128, 128, 255, 255];
        }

        if (texturePropertyName.Contains("Emission", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("Emissive", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("GlowMap", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("GlowTex", StringComparison.OrdinalIgnoreCase))
        {
            return [0, 0, 0, 255];
        }

        if (string.Equals(texturePropertyName, "_MaskMap", StringComparison.OrdinalIgnoreCase))
        {
            return [0, 255, 0, 128];
        }

        if (string.Equals(texturePropertyName, "_MetallicGlossMap", StringComparison.OrdinalIgnoreCase))
        {
            return [0, 0, 0, 128];
        }

        if (string.Equals(texturePropertyName, "_DetailMask", StringComparison.OrdinalIgnoreCase))
        {
            return [0, 0, 0, 255];
        }

        return [255, 255, 255, 255];
    }

    internal static bool IsPrimaryColorTexture(string name) =>
        name is "_MainTex" or "_BaseMap" or "_BaseColorMap" or "_BASE_COLOR_MAP" or "_Base_Color_Map"
            or "_Albedo" or "_AlbedoMap" or "_Diffuse" or "_DiffuseMap"
            or "_MainTexture" or "_BaseTexture" or "_Tex_Color" or "_Tex_ColorA_HairSpecMap"
            or "_ColorTex" or "_LeafTex" or "_LeavesMap" or "_FoliageMap";
}

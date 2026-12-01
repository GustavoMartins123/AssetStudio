using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal const string CameraOpaqueTexture = "_CameraOpaqueTexture";
    internal const string CameraColorTexture = "_CameraColorTexture";
    internal const string CameraDepthTexture = "_CameraDepthTexture";

    internal static bool IsCameraDepthInput(string name) => name is CameraDepthTexture or "_DepthTexture";

    internal static bool IsCameraColorInput(string name, IReadOnlyDictionary<string, UnityTexEnv> textureSlots, ShaderPreviewReader reader) =>
        name is CameraOpaqueTexture or CameraColorTexture or "_GrabTexture"
        || (!textureSlots.ContainsKey(name) && !reader.TextureDefaults.ContainsKey(name)
            && (name.Contains("Opaque", StringComparison.OrdinalIgnoreCase) || name.Contains("Refraction", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PlaneReflection", StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] UniversalColorModes = ["SRPDefaultUnlit", "Always", "UniversalForward", "UniversalForwardOnly"];

    private static readonly string[] UnsupportedUniversalKeywords =
    [
        "INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON", "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON",
        "UNITY_SINGLE_PASS_STEREO", "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "PROBE_VOLUMES_L1", "PROBE_VOLUMES_L2",
        "_LIGHT_LAYERS", "_DBUFFER_MRT1", "_DBUFFER_MRT2", "_DBUFFER_MRT3", "_LIGHT_COOKIES", "_WRITE_RENDERING_LAYERS",
        "_SPOT", "_POINT"
    ];

    internal static bool HasUniversalSubShader(Shader shader)
    {
        try
        {
            return ShaderPreviewReader.SupportsVersion(shader.version)
                && ShaderPreviewSceneCache.Shared.GetOrAddReader(shader).SubShaders.Any(IsUniversal);
        }
        catch (Exception ex) when (ex is NotSupportedException or System.IO.InvalidDataException)
        {
            return false;
        }
    }

    internal static ShaderPreviewScene PrepareUniversal(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, bool sceneCameraTextures, ShaderPreviewSceneCache? cache = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        if (reader is LegacyShaderPreview)
        {
            throw new NotSupportedException($"'{reader.Name}' is not a Scriptable Render Pipeline shader.");
        }

        var subShader = reader.SubShaders.FirstOrDefault(sub => IsUniversal(sub) && sub.Passes.Any(pass => pass.HasDirect3D11))
            ?? throw new NotSupportedException($"'{reader.Name}' has no D3D11 Universal Render Pipeline SubShader.");

        var values = new Dictionary<string, NumericsVector4>(reader.Values, StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        if (material != null)
        {
            foreach (var (name, value) in material.m_SavedProperties.m_Floats)
            {
                values[name] = new NumericsVector4(value, 0, 0, 0);
            }
            foreach (var (name, value) in material.m_SavedProperties.m_Ints)
            {
                values[name] = new NumericsVector4(value, 0, 0, 0);
            }
            foreach (var (name, value) in material.m_SavedProperties.m_Colors)
            {
                values[name] = new NumericsVector4(value.R, value.G, value.B, value.A);
            }
            foreach (var (name, slot) in material.m_SavedProperties.m_TexEnvs)
            {
                textureSlots[name] = slot;
            }
        }

        foreach (string name in reader.TextureDefaults.Keys.Concat(textureSlots.Keys).Distinct(StringComparer.Ordinal))
        {
            values[name + "_ST"] = textureSlots.TryGetValue(name, out var slot)
                ? new NumericsVector4(slot.m_Scale.X, slot.m_Scale.Y, slot.m_Offset.X, slot.m_Offset.Y)
                : new NumericsVector4(1, 1, 0, 0);
        }

        var materialKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        if (material == null)
        {
            materialKeywords.UnionWith(reader.DefaultKeywords);
        }

        var light = PreviewLights[0];
        var operations = new List<ShaderPreviewOperation>();
        var errors = new List<string>();
        foreach (var mode in UniversalColorModes)
        {
            foreach (var definition in subShader.Passes.Where(pass => pass.Type == PassType.Normal && pass.HasDirect3D11 && IsMode(pass, mode)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var enabled = ChooseUniversalKeywords(reader, definition, materialKeywords);
                    operations.Add(new ShaderPreviewDraw(reader.PreparePass(subShader, definition, enabled, values), light));
                }
                catch (Exception error) when (error is NotSupportedException or System.IO.InvalidDataException)
                {
                    errors.Add($"{definition.DisplayName}: {error.Message}");
                }
            }
        }

        if (operations.Count == 0)
        {
            throw new NotSupportedException(errors.Count == 0
                ? $"'{reader.Name}' has no Universal Render Pipeline color pass."
                : $"'{reader.Name}' has no usable Universal color pass. {string.Join(" ", errors)}");
        }

        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var cameraTextures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var draw in operations.OfType<ShaderPreviewDraw>())
        {
            foreach (var binding in draw.Pass.Stages.SelectMany(stage => stage.Textures))
            {
                string name = draw.TextureSource(binding.Name);
                if (textures.ContainsKey(name) || cameraTextures.Contains(name))
                {
                    continue;
                }

                bool depthInput = IsCameraDepthInput(name);
                if ((depthInput || IsCameraColorInput(name, textureSlots, reader)) && binding.Dimension == ShaderPreviewTextureDimension.Texture2D)
                {
                    if (sceneCameraTextures)
                    {
                        cameraTextures.Add(name);
                        continue;
                    }

                    textures.Add(name, depthInput ? CreateFarDepthTexture() : CreateSolidTexture([46, 46, 46, 255], 1));
                    continue;
                }

                textures.Add(name, CreateUniversalTexture(name, binding.Dimension, material, textureSlots, reader, loadExternalSources, resolveAsset, effectiveCache, cancellationToken));
            }
        }

        bool animated = operations.OfType<ShaderPreviewDraw>().Any(draw => draw.Pass.Stages.SelectMany(stage => stage.Buffers)
            .SelectMany(buffer => buffer.Parameters).Any(parameter => parameter.Name is "_Time" or "_TimeParameters" or "_SinTime" or "_CosTime"));
        var structuredBuffers = UrpRenderPipelineProvider.Instance.CreateStructuredBuffers(PreviewLights, RenderSize);
        return new ShaderPreviewScene(reader.Name, ShaderPreviewGeometry.Sphere, animated, operations, PreviewAmbientLinear, PreviewLights,
            values, textures, Array.Empty<string>(), BuiltInLightingPass.None, null, cameraTextures)
        {
            SerializedShader = true,
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            RenderQueue = ResolveRenderQueue(material, subShader)
        };
    }

    private static bool IsUniversal(ShaderPreviewSubShader subShader) =>
        subShader.Tags.TryGetValue("RenderPipeline", out string? pipeline) && pipeline.Contains("Universal", StringComparison.OrdinalIgnoreCase);

    internal static int ResolveRenderQueue(Material? material, ShaderPreviewSubShader subShader)
    {
        if (material != null && material.m_CustomRenderQueue >= 0)
        {
            return material.m_CustomRenderQueue;
        }

        if (!subShader.Tags.TryGetValue("Queue", out string? queue) || queue.Length == 0)
        {
            return 2000;
        }

        int offsetIndex = queue.IndexOfAny(['+', '-']);
        string baseName = offsetIndex >= 0 ? queue[..offsetIndex] : queue;
        int offset = offsetIndex >= 0 && int.TryParse(queue[offsetIndex..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        int baseQueue = baseName.Trim().ToLowerInvariant() switch
        {
            "background" => 1000,
            "geometry" => 2000,
            "alphatest" => 2450,
            "transparent" => 3000,
            "overlay" => 4000,
            var other => int.TryParse(other, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 2000
        };
        return baseQueue + offset;
    }

    internal static IReadOnlySet<string> ChooseUniversalKeywords(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass, IReadOnlySet<string> materialKeywords)
    {
        var vertexSets = reader.GetVariantKeywords(pass, vertex: true).Select(set => new HashSet<string>(set, StringComparer.Ordinal)).ToList();
        var pixelSets = reader.GetVariantKeywords(pass, vertex: false).Select(set => new HashSet<string>(set, StringComparer.Ordinal)).ToList();
        if (vertexSets.Count == 0 || pixelSets.Count == 0)
        {
            throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 variants.");
        }

        var vertexKnown = new HashSet<string>(vertexSets.SelectMany(set => set), StringComparer.Ordinal);
        var pixelKnown = new HashSet<string>(pixelSets.SelectMany(set => set), StringComparer.Ordinal);
        var known = new HashSet<string>(vertexKnown.Concat(pixelKnown), StringComparer.Ordinal);
        var wanted = new HashSet<string>(materialKeywords.Where(known.Contains), StringComparer.Ordinal);

        foreach (var pixel in pixelSets.Distinct(HashSet<string>.CreateSetComparer()).OrderBy(set => ScoreUniversalVariant(set, wanted)).ThenBy(set => set.Count))
        {
            foreach (var enabled in new[] { new HashSet<string>(pixel.Concat(wanted), StringComparer.Ordinal), new HashSet<string>(pixel, StringComparer.Ordinal) })
            {
                var pixelExpected = new HashSet<string>(pixelKnown.Where(enabled.Contains), StringComparer.Ordinal);
                var vertexExpected = new HashSet<string>(vertexKnown.Where(enabled.Contains), StringComparer.Ordinal);
                if (pixelExpected.SetEquals(pixel) && vertexSets.Any(set => set.SetEquals(vertexExpected)))
                {
                    return enabled;
                }
            }
        }

        throw new NotSupportedException($"Pass '{pass.DisplayName}' has no matching Direct3D 11 vertex and pixel variant pair.");
    }

    private static int ScoreUniversalVariant(IReadOnlySet<string> keywords, IReadOnlySet<string> wanted)
    {
        int score = wanted.Count(keyword => !keywords.Contains(keyword)) * 100;
        foreach (string keyword in keywords)
        {
            if (wanted.Contains(keyword))
            {
                continue;
            }

            score += UnsupportedUniversalKeywords.Contains(keyword, StringComparer.Ordinal) ? 1000
                : keyword is "LIGHTMAP_ON" or "DYNAMICLIGHTMAP_ON" or "DIRLIGHTMAP_COMBINED" ? 5 : 1;
        }

        return score;
    }

    private static ShaderPreviewTexture CreateUniversalTexture(string name, ShaderPreviewTextureDimension dimension, Material? material,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots, ShaderPreviewReader reader,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache, CancellationToken cancellationToken)
    {
        if (material != null && textureSlots.TryGetValue(name, out var slot) && !slot.m_Texture.IsNull)
        {
            try
            {
                var asset = ResolveReference(slot.m_Texture, material.assetsFile, loadExternalSources, resolveAsset, cancellationToken);
                return ReadTexture(asset, dimension, linearColorSpace: true, cache: cache);
            }
            catch (Exception ex) when (ex is NotSupportedException or System.IO.InvalidDataException)
            {
                Logger.Warning($"Material texture '{name}' could not be read for the shader view: {ex.Message}");
            }
        }

        bool cube = dimension == ShaderPreviewTextureDimension.Cube;
        if (reader.TextureDefaults.TryGetValue(name, out string? declared) && dimension is ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube)
        {
            try
            {
                return CreateDeclaredTexture(name, declared, cube);
            }
            catch (NotSupportedException)
            {
            }
        }

        if (name.Contains("Shadowmap", StringComparison.OrdinalIgnoreCase) && dimension == ShaderPreviewTextureDimension.Texture2D)
        {
            return CreateFarDepthTexture() with { Comparison = true };
        }

        return dimension switch
        {
            ShaderPreviewTextureDimension.Cube => CreateReflectionProbe(PreviewAmbientLinear),
            ShaderPreviewTextureDimension.Texture3D => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255], 1, 1, 1, 0,
                VolumeDepth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D),
            ShaderPreviewTextureDimension.Texture2DArray => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255, 255, 255, 255, 255], 1, 1, 1, 0,
                ArraySize: 2, Dimension: ShaderPreviewTextureDimension.Texture2DArray),
            _ => CreateSolidTexture(name.Contains("Normal", StringComparison.OrdinalIgnoreCase) || name.Contains("Bump", StringComparison.OrdinalIgnoreCase)
                ? [128, 128, 255, 255] : [255, 255, 255, 255], 1)
        };
    }

    private static ShaderPreviewTexture CreateFarDepthTexture() =>
        new(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, BitConverter.GetBytes(1f), 0, 1, 1, 0);

    private static NumericsMatrix4x4 ResolveUniversalMatrix(string name, int arraySize, NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        if (arraySize != 1)
        {
            return default;
        }

        var viewProjection = view * projection;
        return name switch
        {
            "unity_MatrixV" or "glstate_matrix_modelview0" or "unity_WorldToCamera" or "_ViewMatrix" => view,
            "unity_MatrixInvV" or "unity_CameraToWorld" or "_InvViewMatrix" => Inverse(view),
            "unity_MatrixP" or "glstate_matrix_projection" or "unity_CameraProjection" or "_ProjMatrix" => projection,
            "unity_MatrixInvP" or "unity_CameraInvProjection" or "_InvProjMatrix" => Inverse(projection),
            "unity_MatrixVP" or "glstate_matrix_mvp" or "unity_MatrixMVP" or "_ViewProjMatrix" or "_NonJitteredViewProjMatrix" or "_PrevViewProjMatrix" => viewProjection,
            "unity_MatrixInvVP" or "_InvViewProjMatrix" => Inverse(viewProjection),
            _ => NumericsMatrix4x4.Identity
        };
    }

    private static NumericsVector4? ResolveUniversalVector(string name, ShaderPreviewScene scene, ShaderPreviewLight light, int size, float time)
    {
        return name switch
        {
            "_MainLightPosition" => new NumericsVector4(light.Direction, 0),
            "_MainLightColor" => new NumericsVector4(light.Color, 1),
            "unity_LightData" => new NumericsVector4(0, 0, 1, 0),
            "_AdditionalLightsCount" => NumericsVector4.Zero,
            "_GlossyEnvironmentColor" => new NumericsVector4(scene.AmbientLinear, 1),
            "_GlossyEnvironmentCubeMap_HDR" or "unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" => new NumericsVector4(1, 1, 0, 0),
            "_TimeParameters" => new NumericsVector4(time, MathF.Sin(time), MathF.Cos(time), 0),
            "_ScaledScreenParams" => new NumericsVector4(size, size, 1f + 1f / size, 1f + 1f / size),
            "_ScreenSize" => new NumericsVector4(size, size, 1f / size, 1f / size),
            "_RTHandleScale" => NumericsVector4.One,
            "unity_RenderingLayer" => new NumericsVector4(AllLayers, AllLayers, AllLayers, AllLayers),
            "_MainLightLayerMask" => new NumericsVector4(AllLayers, 0, 0, 0),
            "unity_WorldTransformParams" => new NumericsVector4(0, 0, 0, 1),
            "_ZBufferParams" => DepthParameters(ShaderPreviewCamera.Near, ShaderPreviewCamera.Far),
            _ => null
        };
    }

    private const float AllLayers = 65535f;

    internal static NumericsVector4 DepthParameters(float near, float far)
    {
        float x = 1f - far / near;
        float y = far / near;
        return new NumericsVector4(x, y, x / far, y / far);
    }
}

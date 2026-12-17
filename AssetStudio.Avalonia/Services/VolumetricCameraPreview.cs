#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Threading;
using NumericsMatrix = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct VolumetricLocalLightSample(
    NumericsVector3 PositionWorld,
    NumericsVector3 ColorLinear,
    float Range,
    bool IsSpot,
    NumericsVector3 SpotDirection,
    float SpotInnerCos,
    float SpotOuterCos,
    float ShadowAttenuation = 1f);

internal readonly record struct VolumetricFroxelParams(
    int GridWidth,
    int GridHeight,
    int GridDepth,
    float NearClip,
    float DepthExtent,
    float SliceUniformity,
    float BaseExtinction,
    float BaseHeight,
    float MaximumHeight,
    float Anisotropy,
    NumericsVector3 AlbedoLinear,
    NumericsVector3 MainLightDirToLight,
    NumericsVector3 MainLightColorLinear,
    float MainLightShadowAttenuation,
    NumericsVector3 AmbientColorLinear,
    float TemporalBlendWeight,
    bool TemporalHistoryValid);

internal static class VolumetricFroxelIntegrator
{
    internal static float SliceToLinearDepth(int sliceIndex, int gridDepth, float nearClip, float depthExtent, float uniformity)
    {
        float t = (sliceIndex + 0.5f) / Math.Max(1, gridDepth);
        float nearD = MathF.Max(0.05f, nearClip);
        float farD = MathF.Max(nearD + 0.5f, depthExtent);
        float linearD = nearD + (farD - nearD) * t;
        float expD = nearD * MathF.Pow(farD / nearD, t);
        return expD + (linearD - expD) * Math.Clamp(uniformity, 0f, 1f);
    }

    internal static float EvaluateHeightDensity(float worldY, float baseExtinction, float baseHeight, float maximumHeight)
    {
        float span = MathF.Max(maximumHeight - baseHeight, 0.01f);
        float falloff = 4f / span;
        float h = MathF.Max(0f, worldY - baseHeight);
        return MathF.Max(0f, baseExtinction) * MathF.Exp(-h * falloff);
    }

    internal static NumericsVector3 EvaluateLocalLightInscattering(
        NumericsVector3 froxelWorldPos,
        NumericsVector3 viewDirToCamera,
        float anisotropy,
        ReadOnlySpan<VolumetricLocalLightSample> localLights)
    {
        NumericsVector3 total = NumericsVector3.Zero;
        for (int i = 0; i < localLights.Length; i++)
        {
            ref readonly var light = ref localLights[i];
            if (light.Range <= 1e-4f || light.ShadowAttenuation <= 0f)
            {
                continue;
            }

            var toLight = light.PositionWorld - froxelWorldPos;
            float distSq = toLight.LengthSquared();
            float rangeSq = light.Range * light.Range;
            if (distSq >= rangeSq || distSq <= 1e-8f)
            {
                continue;
            }

            float dist = MathF.Sqrt(distSq);
            var lightDir = toLight / dist;
            float ratio = distSq / rangeSq;
            float smoothWindow = MathF.Max(0f, 1f - ratio * ratio);
            float atten = (smoothWindow * smoothWindow) / (1f + distSq);

            if (light.IsSpot)
            {
                float spotCos = NumericsVector3.Dot(-lightDir, light.SpotDirection);
                float denom = MathF.Max(light.SpotInnerCos - light.SpotOuterCos, 1e-4f);
                float spotFactor = Math.Clamp((spotCos - light.SpotOuterCos) / denom, 0f, 1f);
                atten *= spotFactor * spotFactor;
                if (atten <= 1e-6f)
                {
                    continue;
                }
            }

            float cosTheta = NumericsVector3.Dot(-viewDirToCamera, lightDir);
            float phase = VolumetricCameraPreview.EvaluateHenyeyGreensteinNormalized(cosTheta, anisotropy);
            total += light.ColorLinear * (atten * phase * Math.Clamp(light.ShadowAttenuation, 0f, 1f));
        }

        return total;
    }

    internal static void IntegrateFroxelGrid(
        in VolumetricFroxelParams p,
        in NumericsMatrix invViewProj,
        in NumericsMatrix prevViewProj,
        NumericsVector3 cameraEye,
        ReadOnlySpan<VolumetricLocalLightSample> localLights,
        ReadOnlySpan<NumericsVector4> previousFroxelHistory,
        Span<NumericsVector4> outputScatteringTransmittance,
        Func<NumericsVector3, float>? directionalShadowEvaluator = null)
    {
        int w = Math.Max(1, p.GridWidth);
        int h = Math.Max(1, p.GridHeight);
        int d = Math.Max(1, p.GridDepth);
        int total = checked(w * h * d);
        if (outputScatteringTransmittance.Length < total)
        {
            throw new ArgumentException("Froxel output buffer is smaller than grid dimensions.", nameof(outputScatteringTransmittance));
        }

        bool useHistory = p.TemporalHistoryValid && previousFroxelHistory.Length >= total && p.TemporalBlendWeight > 0f;
        float blend = Math.Clamp(p.TemporalBlendWeight, 0f, 0.92f);
        float nearD = MathF.Max(0.05f, p.NearClip);
        float farD = MathF.Max(nearD + 0.5f, p.DepthExtent);
        float logRange = MathF.Log(farD / nearD);

        for (int y = 0; y < h; y++)
        {
            float ndcY = 1f - ((y + 0.5f) / h) * 2f;
            for (int x = 0; x < w; x++)
            {
                float ndcX = ((x + 0.5f) / w) * 2f - 1f;
                var farClip = NumericsVector4.Transform(new NumericsVector4(ndcX, ndcY, 0.0001f, 1f), invViewProj);
                NumericsVector3 rayTarget = MathF.Abs(farClip.W) > 1e-6f
                    ? new NumericsVector3(farClip.X, farClip.Y, farClip.Z) / farClip.W
                    : cameraEye + NumericsVector3.UnitZ;
                var rayDir = rayTarget - cameraEye;
                float rayLenSq = rayDir.LengthSquared();
                rayDir = rayLenSq > 1e-8f ? rayDir / MathF.Sqrt(rayLenSq) : NumericsVector3.UnitZ;
                var viewDirToCam = -rayDir;

                float dirCos = NumericsVector3.Dot(rayDir, p.MainLightDirToLight);
                float dirPhase = VolumetricCameraPreview.EvaluateHenyeyGreensteinNormalized(dirCos, p.Anisotropy);

                NumericsVector3 accumScatter = NumericsVector3.Zero;
                float transmittance = 1f;
                float prevDepth = nearD;

                for (int z = 0; z < d; z++)
                {
                    float sliceDepth = SliceToLinearDepth(z, d, nearD, farD, p.SliceUniformity);
                    float stepLen = MathF.Max(0.01f, sliceDepth - prevDepth);
                    float midDepth = 0.5f * (prevDepth + sliceDepth);
                    prevDepth = sliceDepth;

                    var worldPos = cameraEye + rayDir * midDepth;
                    float extinction = EvaluateHeightDensity(worldPos.Y, p.BaseExtinction, p.BaseHeight, p.MaximumHeight);
                    float dirShadow = directionalShadowEvaluator != null
                        ? Math.Clamp(directionalShadowEvaluator(worldPos), 0f, 1f)
                        : Math.Clamp(p.MainLightShadowAttenuation, 0f, 1f);

                    NumericsVector3 directLight = p.MainLightColorLinear * (dirPhase * dirShadow);
                    NumericsVector3 localLight = localLights.Length > 0
                        ? EvaluateLocalLightInscattering(worldPos, viewDirToCam, p.Anisotropy, localLights)
                        : NumericsVector3.Zero;

                    NumericsVector3 voxelScatter = (directLight + localLight + p.AmbientColorLinear) * p.AlbedoLinear * extinction;
                    var currentVoxel = new NumericsVector4(voxelScatter, extinction);

                    if (useHistory)
                    {
                        var prevClip = NumericsVector4.Transform(new NumericsVector4(worldPos, 1f), prevViewProj);
                        if (prevClip.W > 1e-4f)
                        {
                            float pu = (prevClip.X / prevClip.W) * 0.5f + 0.5f;
                            float pv = 0.5f - (prevClip.Y / prevClip.W) * 0.5f;
                            float prevLinearZ = MathF.Max(nearD, (worldPos - cameraEye).Length());
                            float pzNorm = logRange > 1e-4f ? MathF.Log(Math.Clamp(prevLinearZ, nearD, farD) / nearD) / logRange : 0f;
                            if (pu >= 0f && pu <= 1f && pv >= 0f && pv <= 1f && pzNorm >= 0f && pzNorm <= 1f)
                            {
                                int hx = Math.Clamp((int)(pu * w), 0, w - 1);
                                int hy = Math.Clamp((int)(pv * h), 0, h - 1);
                                int hz = Math.Clamp((int)(pzNorm * d), 0, d - 1);
                                var histVoxel = previousFroxelHistory[(hz * h + hy) * w + hx];
                                currentVoxel = NumericsVector4.Lerp(currentVoxel, histVoxel, blend);
                            }
                        }
                    }

                    float sliceExt = MathF.Max(0f, currentVoxel.W);
                    float sliceTrans = MathF.Exp(-sliceExt * stepLen);
                    NumericsVector3 sliceScatter = new NumericsVector3(currentVoxel.X, currentVoxel.Y, currentVoxel.Z)
                        * ((1f - sliceTrans) / MathF.Max(sliceExt, 1e-5f));
                    accumScatter += transmittance * sliceScatter;
                    transmittance *= sliceTrans;

                    outputScatteringTransmittance[(z * h + y) * w + x] = new NumericsVector4(accumScatter, transmittance);
                }
            }
        }
    }
}

internal static class VolumetricCameraPreview
{
    private const string Downscale = "Hidden/HxVolumetricDownscaleDepth";
    private const string Directional = "Hidden/HxVolumetricDirectionalLight";
    private const string Blur = "Hidden/HxVolumetricDepthAwareBlur";
    private const string Apply = "Hidden/HxVolumetricApply";
    private const string ApplyDirect = "Hidden/HxVolumetricApplyDirect";
    private const string ApplyQueue = "Hidden/HxVolumetricApplyRenderQueue";
    private const string Depth = "VolumetricDepth";
    private const string Volume = "VolumetricTexture";
    private const string Source = ImageEffectPreview.MainTexture;

    internal static SerializedCameraShaderPreview? Find(string name) => name switch
    {
        Directional => new(name, [0], false, ImageEffectPass.VolumetricCamera),
        Blur => new(name, [0, 2], false, ImageEffectPass.VolumetricCamera),
        Apply => new(name, [0, 1], true, ImageEffectPass.VolumetricCamera),
        ApplyDirect or ApplyQueue => new(name, [0], false, ImageEffectPass.VolumetricCamera),
        _ => null
    };

    internal static IReadOnlyList<ShaderPreviewOperation> Prepare(Shader shader, string name,
        IReadOnlyList<ShaderPreviewOperation> selected, IDictionary<string, ShaderPreviewTexture> textures,
        int size, CancellationToken token)
    {
        var settings = Find(name) ?? throw new ArgumentOutOfRangeException(nameof(name));
        var assets = ReadShaderGroup(shader, token);
        var programs = new Dictionary<string, ShaderPreviewReader>(StringComparer.Ordinal);
        var light = ((ShaderPreviewDraw)selected[0]).Light;
        // These passes implement a half-resolution camera and one unshadowed directional light.
        var depth = new ShaderPreviewRenderTarget(Depth, size / 2, Filter: 0);
        var rays = new ShaderPreviewRenderTarget("Directional scattering", size / 2);
        var horizontal = new ShaderPreviewRenderTarget("Horizontal volume blur", size / 2);
        var vertical = new ShaderPreviewRenderTarget("Vertical volume blur", size / 2);
        var upsampled = new ShaderPreviewRenderTarget(Volume, size);
        var ops = new List<ShaderPreviewOperation> { Draw(Downscale, 1) with { Output = depth } };
        textures.Add("Tile5x5", CreateDitherTile());
        const int densityVolumeSlots = 10;
        var volumeSettings = new NumericsVector4[densityVolumeSlots];
        Array.Fill(volumeSettings, new NumericsVector4(0, -1, 0, 0));
        var lightColor = new NumericsVector4(light.Color, 0);
        var directional = Draw(Directional, 0);
        var lightValues = new Dictionary<string, NumericsVector4>
        {
            ["Density"] = new(0.613f, 8, 0, 0.01f),
            ["SunSize"] = new(0, 1, 0, 0),
            ["MaxRayDistance"] = new(64, 64, 0, 0),
            ["_SpotLightParams"] = new(-light.Direction, 0),
            ["LightColour"] = lightColor,
            ["LightColour2"] = lightColor,
            ["TintPercent"] = NumericsVector4.Zero,
            ["ExtinctionEffect"] = NumericsVector4.Zero,
            ["AmbientStrength"] = new(0.5f),
            ["AmbientSkyColor"] = NumericsVector4.One,
            ["hxRayOffset"] = NumericsVector4.Zero,
            ["HxTileSize"] = new(5),
            ["VolumeScale"] = new(name == Directional ? 1 : 0.5f),
            ["FirstLight"] = NumericsVector4.One,
            ["ShadowBias"] = NumericsVector4.Zero
        };
        BindScattering(directional.Pass, lightValues);
        ops.Add(directional with
        {
            Output = name == Directional ? null : rays,
            Inputs = new Dictionary<string, ShaderPreviewRenderTarget> { [Depth] = depth },
            VectorArrays = new Dictionary<string, NumericsVector4[]> { ["hxVolumeSettingsOld"] = volumeSettings },
            Values = lightValues
        });
        if (name == Directional)
        {
            return ops;
        }
        ops.Add(BlurPass(0, rays, horizontal));
        ops.Add(BlurPass(2, horizontal, name == Blur ? null : vertical));
        if (name == Blur)
        {
            return ops;
        }

        ops.Add(Draw(name == ApplyDirect ? ApplyDirect : Apply, 0) with
        {
            Output = name == ApplyDirect ? null : upsampled,
            Inputs = new Dictionary<string, ShaderPreviewRenderTarget> { [Depth] = depth, [Source] = vertical },
            Values = new Dictionary<string, NumericsVector4> { ["DepthThreshold"] = new(0.06f) }
        });
        if (name != ApplyDirect)
        {
            ops.Add(Draw(name == Apply ? Apply : ApplyQueue, name == Apply ? 1 : 0) with
            {
                Inputs = new Dictionary<string, ShaderPreviewRenderTarget> { [Volume] = upsampled }
            });
        }
        return ops;

        ShaderPreviewDraw BlurPass(int index, ShaderPreviewRenderTarget input, ShaderPreviewRenderTarget? output) => Draw(Blur, index) with
        {
            Output = output,
            Inputs = new Dictionary<string, ShaderPreviewRenderTarget> { [Depth] = depth, [Source] = input },
            Values = new Dictionary<string, NumericsVector4> { ["BlurDepthFalloff"] = new(5) }
        };

        ShaderPreviewDraw Draw(string source, int index)
        {
            if (source == name)
            {
                return (ShaderPreviewDraw)selected[Array.IndexOf(settings.PassIndices, index)];
            }
            if (!programs.TryGetValue(source, out var reader))
            {
                if (!assets.TryGetValue(source, out var asset))
                {
                    throw new InvalidDataException($"The volumetric preview requires '{source}' in '{shader.assetsFile.fileName}'.");
                }
                reader = ShaderPreviewReader.Read(asset);
                programs.Add(source, reader);
            }
            if (reader.SubShaders is not [var subShader] || index >= subShader.Passes.Count)
            {
                throw new NotSupportedException($"The volumetric preview cannot select pass {index} of '{source}'.");
            }
            var keywords = new HashSet<string>(StringComparer.Ordinal) { "SHADOWS_OFF", "UNITY_COLORSPACE_GAMMA" };
            return new ShaderPreviewDraw(reader.PreparePass(subShader, subShader.Passes[index], keywords, reader.Values), light);
        }
    }

    private static Dictionary<string, Shader> ReadShaderGroup(Shader selected, CancellationToken token)
    {
        var file = selected.assetsFile;
        using var stream = file.reader.Clone();
        var shaders = new Dictionary<string, Shader>(StringComparer.Ordinal);
        foreach (var info in file.m_Objects)
        {
            token.ThrowIfCancellationRequested();
            if (info.classID != (int)ClassIDType.Shader)
            {
                continue;
            }
            var shader = info.m_PathID == selected.m_PathID ? selected : new Shader(new ObjectReader(stream, file, info));
            string name = ShaderPreviewReader.ReadName(shader);
            if ((name == Downscale || Find(name) != null) && !shaders.TryAdd(name, shader))
            {
                throw new InvalidDataException($"The volumetric shader '{name}' appears more than once in '{file.fileName}'.");
            }
        }
        return shaders;
    }

    internal static NumericsVector4 ComputeHenyeyGreensteinPhase(float anisotropy)
    {
        float g = float.IsFinite(anisotropy) ? Math.Clamp(anisotropy, -0.9999f, 0.9999f) : 0f;
        float g2 = g * g;
        return new NumericsVector4(1f / (4f * MathF.PI), 1f - g2, 1f + g2, 2f * g);
    }

    internal static float EvaluateHenyeyGreensteinNormalized(float cosTheta, float anisotropy)
    {
        float g = float.IsFinite(anisotropy) ? Math.Clamp(anisotropy, -0.92f, 0.92f) : 0f;
        float g2 = g * g;
        float c = float.IsFinite(cosTheta) ? Math.Clamp(cosTheta, -1f, 1f) : 0f;
        float denom = MathF.Max(1f + g2 - 2f * g * c, 1e-3f);
        return (1f - g2) / MathF.Pow(denom, 1.5f);
    }

    private static void BindScattering(LegacyShaderPreviewPass pass, Dictionary<string, NumericsVector4> values)
    {
        // Hx exposes one Henyey–Greenstein coefficient vector per lobe. The first has no ordinal.
        const string uniform = "Phase";
        ReadOnlySpan<float> anisotropies = [0.277f, 0.9999f];
        foreach (var stage in pass.Stages)
        foreach (var buffer in stage.Buffers)
        foreach (var parameter in buffer.Parameters)
        {
            if (!parameter.Name.StartsWith(uniform, StringComparison.Ordinal)) continue;
            var suffix = parameter.Name.AsSpan(uniform.Length);
            int lobe = 1;
            if (!suffix.IsEmpty && !int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out lobe)) continue;
            if (lobe < 1 || lobe > anisotropies.Length)
                throw new NotSupportedException($"Unknown scattering lobe '{parameter.Name}' in '{pass.ShaderName}'.");
            values[parameter.Name] = ComputeHenyeyGreensteinPhase(anisotropies[lobe - 1]);
        }
    }

    private static ShaderPreviewTexture CreateDitherTile()
    {
        // Hx CreateTileTexture writes the normalized values of Tile5x5int to R.
        ReadOnlySpan<byte> order = [8, 18, 22, 0, 13, 4, 14, 9, 19, 21, 16, 23, 1, 12, 6, 10, 7, 15, 24, 3, 20, 2, 11, 5, 17];
        var pixels = new byte[order.Length];
        for (int i = 0; i < order.Length; i++)
        {
            pixels[i] = (byte)MathF.Round(order[i] * (255f / 25));
        }
        return new ShaderPreviewTexture(5, 5, 1, PreviewTextureFormat.R8Unorm, 1, false, pixels, 0, 0, 1, 0);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

public enum RenderPipelineKind
{
    BuiltIn,
    Urp,
    Hdrp,
    CustomSrp
}

internal sealed record ShaderPreviewStructuredBufferData(int Stride, byte[] Data);

internal readonly struct PipelineUniformContext
{
    internal PipelineUniformContext(
        ShaderPreviewScene scene,
        ShaderPreviewDraw draw,
        NumericsMatrix4x4 view,
        NumericsMatrix4x4 projection,
        NumericsVector3 eye,
        int size,
        float time,
        float deltaTime,
        BuiltInLightingPreview? lighting,
        MotionPreviewFrame? motion,
        NumericsMatrix4x4? billboardTransform)
    {
        Scene = scene;
        Draw = draw;
        View = view;
        Projection = projection;
        Eye = eye;
        Size = size;
        Time = time;
        DeltaTime = deltaTime;
        Lighting = lighting;
        Motion = motion;
        BillboardTransform = billboardTransform;
    }

    internal ShaderPreviewScene Scene { get; }
    internal ShaderPreviewDraw Draw { get; }
    internal NumericsMatrix4x4 View { get; }
    internal NumericsMatrix4x4 Projection { get; }
    internal NumericsVector3 Eye { get; }
    internal int Size { get; }
    internal float Time { get; }
    internal float DeltaTime { get; }
    internal BuiltInLightingPreview? Lighting { get; }
    internal MotionPreviewFrame? Motion { get; }
    internal NumericsMatrix4x4? BillboardTransform { get; }
    internal bool ReversedZ => Scene.SerializedShader;

    internal static NumericsMatrix4x4 SafeInverse(NumericsMatrix4x4 matrix) =>
        NumericsMatrix4x4.Invert(matrix, out var inverted) ? inverted : NumericsMatrix4x4.Identity;
}

internal interface IRenderPipelineProvider
{
    RenderPipelineKind Kind { get; }
    string DisplayName { get; }
    int Priority { get; }
    bool AllowRelaxedKeywordMatching { get; }
    bool AllowSoftUniformFallbacks { get; }

    bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader);
    ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter);

    bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount);

    void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values);

    void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots);

    ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ);

    IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights,
        int renderSize);

    bool TryResolveMatrix(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsMatrix4x4 value);

    bool TryResolveVector(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsVector4 value);

    IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values,
        Dictionary<string, ShaderPreviewTexture> textures,
        int renderSize);
}

internal static class RenderPipelineDetector
{
    internal static RenderPipelineKind Detect(ShaderPreviewSubShader subShader, string? shaderName = null)
    {
        ArgumentNullException.ThrowIfNull(subShader);

        if (subShader.Tags.TryGetValue("RenderPipeline", out string? tag) && !string.IsNullOrWhiteSpace(tag))
        {
            string trimmed = tag.Trim();
            if (trimmed.Equals("UniversalPipeline", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("LightweightPipeline", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Urp;
            }
            if (trimmed.Equals("HDRenderPipeline", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Hdrp;
            }
            return RenderPipelineKind.CustomSrp;
        }

        // SubShaders without an explicit RenderPipeline tag can still identify URP/HDRP by LightMode or shader name.
        foreach (var pass in subShader.Passes)
        {
            if (pass.Type != PassType.Normal)
            {
                continue;
            }
            if (pass.LightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("UniversalGBuffer", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("LightweightForward", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("Universal2D", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Urp;
            }
            if (pass.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("DepthForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                pass.LightMode.Equals("TransparentBackface", StringComparison.OrdinalIgnoreCase))
            {
                return RenderPipelineKind.Hdrp;
            }
        }

        if (!string.IsNullOrWhiteSpace(shaderName))
        {
            if (ShaderConversionClassifier.IsUrpShader(shaderName))
            {
                return RenderPipelineKind.Urp;
            }
            if (ShaderConversionClassifier.IsHdrpShader(shaderName))
            {
                return RenderPipelineKind.Hdrp;
            }
        }

        return RenderPipelineKind.BuiltIn;
    }

    internal static RenderPipelineKind Detect(ShaderPreviewReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        foreach (var sub in reader.SubShaders)
        {
            if (sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasDirect3D11))
            {
                return Detect(sub, reader.Name);
            }
        }

        return reader.SubShaders.Count > 0
            ? Detect(reader.SubShaders[0], reader.Name)
            : RenderPipelineKind.BuiltIn;
    }
}

internal sealed class RenderPipelineRegistry
{
    private readonly IReadOnlyList<IRenderPipelineProvider> _providers;

    internal static RenderPipelineRegistry Default { get; } = new([
        BuiltInRenderPipelineProvider.Instance,
        UrpRenderPipelineProvider.Instance,
        CustomSrpFallbackProvider.Default
    ]);

    internal RenderPipelineRegistry(IEnumerable<IRenderPipelineProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.OrderBy(provider => provider.Priority).ToArray();
    }

    internal static RenderPipelineRegistry WithCustomProfile(SrpPipelineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var custom = new CustomSrpFallbackProvider(profile, priority: 50);
        return new RenderPipelineRegistry([
            custom,
            BuiltInRenderPipelineProvider.Instance,
            UrpRenderPipelineProvider.Instance,
            CustomSrpFallbackProvider.Default
        ]);
    }

    internal IRenderPipelineProvider Resolve(
        ShaderPreviewReader reader,
        string? shadowFilter,
        out ShaderPreviewSubShader subShader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        foreach (var provider in _providers)
        {
            var candidate = provider.SelectSubShader(reader, shadowFilter);
            if (candidate != null)
            {
                subShader = candidate;
                return provider;
            }
        }

        throw new NotSupportedException($"'{reader.Name}' has no executable D3D11 SubShader for any registered render pipeline.");
    }
}

internal static class RenderPipelineKeywordMatcher
{
    private static readonly HashSet<string> PenalizedKeywords = new(StringComparer.Ordinal)
    {
        "INSTANCING_ON",
        "PROCEDURAL_INSTANCING_ON",
        "DOTS_INSTANCING_ON",
        "STEREO_INSTANCING_ON",
        "STEREO_MULTIVIEW_ON",
        "UNITY_SINGLE_PASS_STEREO",
        "EDITOR_VISUALIZATION",
        "DEBUG_DISPLAY",
        "LIGHTMAP_ON",
        "DIRLIGHTMAP_COMBINED",
        "DYNAMICLIGHTMAP_ON",
        "LIGHTMAP_SHADOW_MIXING",
        "SHADOWS_SHADOWMASK",
        "FOG_LINEAR",
        "FOG_EXP",
        "FOG_EXP2",
        "LOD_FADE_CROSSFADE",
        "USE_LEGACY_LIGHTMAPS",
        "EVALUATE_SH_MIXED",
        "EVALUATE_SH_VERTEX",
        "_WRITE_RENDERING_LAYERS",
        "_LIGHT_LAYERS",
        "_DBUFFER_MRT1",
        "_DBUFFER_MRT2",
        "_DBUFFER_MRT3",
        "_RENDER_PASS_ENABLED",
        "PROBE_VOLUMES_L1",
        "PROBE_VOLUMES_L2",
        "_MAIN_LIGHT_SHADOWS",
        "_MAIN_LIGHT_SHADOWS_CASCADE",
        "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHT_SHADOWS",
        "_SHADOWS_SOFT",
        "_SHADOWS_SOFT_LOW",
        "_SHADOWS_SOFT_MEDIUM",
        "_SHADOWS_SOFT_HIGH",
        "_LIGHT_COOKIES",
        "SHADOWS_DEPTH",
        "SHADOWS_CUBE",
        "SHADOWS_SCREEN"
    };

    internal static LegacyShaderPreviewPass PreparePassBestMatch(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> desiredKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        bool allowRelaxed)
    {
        try
        {
            return reader.PreparePass(subShader, pass, desiredKeywords, values);
        }
        catch (NotSupportedException) when (allowRelaxed)
        {
            return PrepareRelaxed(reader, subShader, pass, desiredKeywords, values);
        }
    }

    private static LegacyShaderPreviewPass PrepareRelaxed(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> desiredKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values)
    {
        var vertexVariants = DeduplicateVariants(reader.GetVariantKeywords(pass, vertex: true));
        var pixelVariants = DeduplicateVariants(reader.GetVariantKeywords(pass, vertex: false));

        if (vertexVariants.Count == 0 || pixelVariants.Count == 0)
        {
            return reader.PreparePass(subShader, pass, desiredKeywords, values);
        }

        var allVertexKeywords = new HashSet<string>(vertexVariants.SelectMany(v => v), StringComparer.Ordinal);
        var allPixelKeywords = new HashSet<string>(pixelVariants.SelectMany(p => p), StringComparer.Ordinal);
        var sharedKeywords = new HashSet<string>(allVertexKeywords, StringComparer.Ordinal);
        sharedKeywords.IntersectWith(allPixelKeywords);

        var scoredCandidates = new List<(int Score, HashSet<string> Keywords)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Rank vertex and pixel variants individually first to keep combinatorial cost bounded on large uber-shaders.
        var topVertex = vertexVariants
            .Select(v => (Set: v, Score: ScoreVariant(v, desiredKeywords)))
            .OrderByDescending(item => item.Score)
            .Take(24)
            .ToArray();
        var topPixel = pixelVariants
            .Select(p => (Set: p, Score: ScoreVariant(p, desiredKeywords)))
            .OrderByDescending(item => item.Score)
            .Take(24)
            .ToArray();

        foreach (var v in topVertex)
        {
            foreach (var p in topPixel)
            {
                if (!AreCompatible(v.Set, p.Set, sharedKeywords))
                {
                    continue;
                }
                var combined = new HashSet<string>(v.Set, StringComparer.Ordinal);
                combined.UnionWith(p.Set);
                string key = string.Join('\0', combined.Order(StringComparer.Ordinal));
                if (seen.Add(key))
                {
                    scoredCandidates.Add((v.Score + p.Score, combined));
                }
            }
        }

        // If the top-24 heuristic missed a shared-keyword match, scan all pairs conservatively.
        if (scoredCandidates.Count == 0)
        {
            foreach (var v in vertexVariants)
            {
                int vScore = ScoreVariant(v, desiredKeywords);
                foreach (var p in pixelVariants)
                {
                    if (!AreCompatible(v, p, sharedKeywords))
                    {
                        continue;
                    }
                    var combined = new HashSet<string>(v, StringComparer.Ordinal);
                    combined.UnionWith(p);
                    string key = string.Join('\0', combined.Order(StringComparer.Ordinal));
                    if (seen.Add(key))
                    {
                        scoredCandidates.Add((vScore + ScoreVariant(p, desiredKeywords), combined));
                    }
                }
            }
        }

        scoredCandidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        Exception? lastError = null;
        foreach (var candidate in scoredCandidates)
        {
            try
            {
                return reader.PreparePass(subShader, pass, candidate.Keywords, values);
            }
            catch (NotSupportedException ex)
            {
                lastError = ex;
            }
            catch (InvalidDataException ex)
            {
                lastError = ex;
            }
        }

        if (lastError != null)
        {
            throw new NotSupportedException(
                $"Pass '{pass.DisplayName}' has no compatible D3D11 variant after relaxed keyword matching. {lastError.Message}",
                lastError);
        }

        return reader.PreparePass(subShader, pass, desiredKeywords, values);
    }

    private static List<HashSet<string>> DeduplicateVariants(IEnumerable<IReadOnlyList<string>> variants)
    {
        var result = new List<HashSet<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in variants)
        {
            var set = new HashSet<string>(list, StringComparer.Ordinal);
            string key = string.Join('\0', set.Order(StringComparer.Ordinal));
            if (seen.Add(key))
            {
                result.Add(set);
            }
        }
        return result;
    }

    private static bool AreCompatible(HashSet<string> vertex, HashSet<string> pixel, HashSet<string> sharedKeywords)
    {
        foreach (string kw in sharedKeywords)
        {
            if (vertex.Contains(kw) != pixel.Contains(kw))
            {
                return false;
            }
        }
        return true;
    }

    private static int ScoreVariant(HashSet<string> variant, IReadOnlySet<string> desired)
    {
        int score = 0;
        foreach (string kw in variant)
        {
            if (desired.Contains(kw))
            {
                score += 25;
            }
            else if (PenalizedKeywords.Contains(kw))
            {
                score -= 1000;
            }
            else
            {
                score -= 3;
            }
        }
        return score;
    }
}

internal static class SoftUniformDefaults
{
    internal static NumericsMatrix4x4 ResolveMatrix(string name, in PipelineUniformContext ctx)
    {
        if (ContainsIgnoreCase(name, "MVP") || ContainsIgnoreCase(name, "ModelViewProj"))
        {
            return ctx.View * ctx.Projection;
        }
        if (ContainsIgnoreCase(name, "InvVP") || ContainsIgnoreCase(name, "InverseViewProj") || ContainsIgnoreCase(name, "InvViewProj"))
        {
            return PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
        }
        if (ContainsIgnoreCase(name, "MatrixVP") || ContainsIgnoreCase(name, "ViewProj") || name.EndsWith("VP", StringComparison.OrdinalIgnoreCase))
        {
            return ctx.View * ctx.Projection;
        }
        if (ContainsIgnoreCase(name, "InvV") || ContainsIgnoreCase(name, "CameraToWorld") || ContainsIgnoreCase(name, "InverseView"))
        {
            return PipelineUniformContext.SafeInverse(ctx.View);
        }
        if (ContainsIgnoreCase(name, "InvP") || ContainsIgnoreCase(name, "InvProj") || ContainsIgnoreCase(name, "InverseProj"))
        {
            return PipelineUniformContext.SafeInverse(ctx.Projection);
        }
        if (ContainsIgnoreCase(name, "MatrixV") || ContainsIgnoreCase(name, "ViewMatrix") || ContainsIgnoreCase(name, "WorldToCamera") || ContainsIgnoreCase(name, "ModelView"))
        {
            return ctx.View;
        }
        if (ContainsIgnoreCase(name, "MatrixP") || ContainsIgnoreCase(name, "ProjMatrix") || ContainsIgnoreCase(name, "Projection"))
        {
            return ctx.Projection;
        }
        return NumericsMatrix4x4.Identity;
    }

    internal static NumericsVector4 ResolveVector(string name, in PipelineUniformContext ctx)
    {
        if (name.EndsWith("_ST", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1, 1, 0, 0);
        }
        if (name.EndsWith("_TexelSize", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1f / ctx.Size, 1f / ctx.Size, ctx.Size, ctx.Size);
        }
        if (name.EndsWith("_HDR", StringComparison.OrdinalIgnoreCase))
        {
            return new NumericsVector4(1, 1, 0, 0);
        }
        if (ContainsIgnoreCase(name, "LightDir") || ContainsIgnoreCase(name, "MainLightPos") || ContainsIgnoreCase(name, "SunDir"))
        {
            return new NumericsVector4(ctx.Draw.Light.Direction, 0);
        }
        if (ContainsIgnoreCase(name, "LightColor") || ContainsIgnoreCase(name, "SunColor"))
        {
            return new NumericsVector4(ctx.Draw.Light.Color, 1);
        }
        if (ContainsIgnoreCase(name, "CameraPos") || ContainsIgnoreCase(name, "EyePos") || ContainsIgnoreCase(name, "ViewPos"))
        {
            return new NumericsVector4(ctx.Eye, 1);
        }
        if (ContainsIgnoreCase(name, "Ambient") || ContainsIgnoreCase(name, "SkyColor"))
        {
            return new NumericsVector4(ctx.Scene.AmbientLinear, 1);
        }
        if (ContainsIgnoreCase(name, "ScreenParams") || ContainsIgnoreCase(name, "ScreenSize") || ContainsIgnoreCase(name, "Resolution"))
        {
            return new NumericsVector4(ctx.Size, ctx.Size, 1f / ctx.Size, 1f / ctx.Size);
        }
        if (ContainsIgnoreCase(name, "SinTime"))
        {
            return new NumericsVector4(MathF.Sin(ctx.Time / 8f), MathF.Sin(ctx.Time / 4f), MathF.Sin(ctx.Time / 2f), MathF.Sin(ctx.Time));
        }
        if (ContainsIgnoreCase(name, "CosTime"))
        {
            return new NumericsVector4(MathF.Cos(ctx.Time / 8f), MathF.Cos(ctx.Time / 4f), MathF.Cos(ctx.Time / 2f), MathF.Cos(ctx.Time));
        }
        if (ContainsIgnoreCase(name, "Time"))
        {
            return new NumericsVector4(ctx.Time / 20f, ctx.Time, ctx.Time * 2f, ctx.Time * 3f);
        }
        if (ContainsIgnoreCase(name, "Exposure") ||
            ContainsIgnoreCase(name, "Scale") ||
            ContainsIgnoreCase(name, "Intensity") ||
            ContainsIgnoreCase(name, "Alpha") ||
            ContainsIgnoreCase(name, "Opacity") ||
            ContainsIgnoreCase(name, "Strength") ||
            ContainsIgnoreCase(name, "Brightness") ||
            ContainsIgnoreCase(name, "Gain") ||
            ContainsIgnoreCase(name, "Weight") ||
            ContainsIgnoreCase(name, "Factor") ||
            ContainsIgnoreCase(name, "Multiplier") ||
            ContainsIgnoreCase(name, "Color") ||
            ContainsIgnoreCase(name, "Tint") ||
            ContainsIgnoreCase(name, "Albedo") ||
            ContainsIgnoreCase(name, "Diffuse"))
        {
            return NumericsVector4.One;
        }
        return NumericsVector4.Zero;
    }

    internal static ShaderPreviewTexture CreateDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ,
        string? explicitHint = null)
    {
        if (dimension == ShaderPreviewTextureDimension.Cube)
        {
            return CreateReflectionProbe(ambientLinear);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            return ContainsIgnoreCase(name, "ProbeVolume")
                ? CreateProbeVolume(ambientLinear)
                : CreateSolid3D([128, 128, 128, 255]);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2DArray)
        {
            byte[] arrayColor = SelectRgbaHintColor(name, explicitHint);
            return CreateSolid2DArray(arrayColor, arraySize: 1);
        }

        string hint = explicitHint ?? string.Empty;
        if (hint.Equals("exposure", StringComparison.OrdinalIgnoreCase) || ContainsIgnoreCase(name, "Exposure"))
        {
            return CreateExposureTexture();
        }
        if (hint.Equals("depth", StringComparison.OrdinalIgnoreCase) || ContainsIgnoreCase(name, "Depth"))
        {
            return CreateDepthTexture(reversedZ ? 0f : 1f);
        }
        if (hint.Equals("shadow", StringComparison.OrdinalIgnoreCase) || ContainsIgnoreCase(name, "Shadowmap"))
        {
            return CreateShadowTexture();
        }

        byte[] color = SelectRgbaHintColor(name, explicitHint);
        return CreateSolid2D(color);
    }

    internal static byte[] SelectRgbaHintColor(string name, string? explicitHint = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitHint))
        {
            return explicitHint.Trim().ToLowerInvariant() switch
            {
                "white" => [255, 255, 255, 255],
                "black" => [0, 0, 0, 255],
                "gray" or "grey" => [128, 128, 128, 255],
                "normal" or "bump" => [128, 128, 255, 128],
                "worldnormal" => [128, 255, 128, 255],
                "opaque" or "backdrop" => [115, 122, 132, 255],
                _ => [255, 255, 255, 255]
            };
        }

        if (ContainsIgnoreCase(name, "Normal") || ContainsIgnoreCase(name, "Bump"))
        {
            return ContainsIgnoreCase(name, "CameraNormal")
                ? [128, 255, 128, 255]
                : [128, 128, 255, 128];
        }
        if (ContainsIgnoreCase(name, "Occlusion") || ContainsIgnoreCase(name, "SSAO") || ContainsIgnoreCase(name, "_AO"))
        {
            return [255, 255, 255, 255];
        }
        if (ContainsIgnoreCase(name, "Emission") || ContainsIgnoreCase(name, "Emissive") || ContainsIgnoreCase(name, "Glow"))
        {
            return [0, 0, 0, 255];
        }
        if (ContainsIgnoreCase(name, "Opaque") || ContainsIgnoreCase(name, "CameraColor") || ContainsIgnoreCase(name, "Blit"))
        {
            return [115, 122, 132, 255];
        }
        if (ContainsIgnoreCase(name, "Mask") ||
            ContainsIgnoreCase(name, "Metallic") ||
            ContainsIgnoreCase(name, "Roughness") ||
            ContainsIgnoreCase(name, "Smoothness") ||
            ContainsIgnoreCase(name, "Spec") ||
            ContainsIgnoreCase(name, "Noise") ||
            ContainsIgnoreCase(name, "Ramp") ||
            ContainsIgnoreCase(name, "Lut") ||
            ContainsIgnoreCase(name, "FGD"))
        {
            return [128, 128, 128, 255];
        }
        return [255, 255, 255, 255];
    }

    internal static ShaderPreviewTexture CreateSolid2D(byte[] rgba) =>
        new(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])rgba.Clone(), 1, 1, 1, 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D);

    internal static ShaderPreviewTexture CreateSolid2DArray(byte[] rgba, int arraySize)
    {
        var pixels = new byte[4 * arraySize];
        for (int i = 0; i < arraySize; i++)
        {
            rgba.CopyTo(pixels, i * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 1, 1, 1, 0,
            ArraySize: arraySize, Dimension: ShaderPreviewTextureDimension.Texture2DArray);
    }

    internal static ShaderPreviewTexture CreateSolid3D(byte[] rgba) =>
        new(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])rgba.Clone(), 1, 1, 1, 0,
            ArraySize: 1, VolumeDepth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D);

    internal static ShaderPreviewTexture CreateDepthTexture(float depthValue)
    {
        var bytes = new byte[sizeof(float)];
        BinaryPrimitives.WriteSingleLittleEndian(bytes, depthValue);
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, bytes, 0, 1, 1, 0);
    }

    internal static ShaderPreviewTexture CreateShadowTexture()
    {
        var bytes = new byte[sizeof(float)];
        BinaryPrimitives.WriteSingleLittleEndian(bytes, 1f);
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, bytes, 1, 1, 1, 0,
            ArraySize: 1, Comparison: true, Dimension: ShaderPreviewTextureDimension.Texture2D);
    }

    internal static ShaderPreviewTexture CreateExposureTexture()
    {
        // HDRP _ExposureTexture expects (exposureMultiplier, inverseExposureMultiplier, ...) = (1, 1, 1, 1).
        float[] floats = [1f, 1f, 1f, 1f];
        byte[] bytes = MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba32Float, 16, false, bytes, 0, 1, 1, 0,
            ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture2D);
    }

    internal static ShaderPreviewTexture CreateReflectionProbe(NumericsVector3 ambient)
    {
        static byte Encode(float value) => (byte)Math.Clamp(MathF.Round(MathF.Pow(Math.Max(0f, value), 1f / 2.2f) * 255f), 0, 255);
        byte[] color = [Encode(ambient.X), Encode(ambient.Y), Encode(ambient.Z), 255];
        var pixels = new byte[4 * 6];
        for (int face = 0; face < 6; face++)
        {
            color.CopyTo(pixels, face * 4);
        }
        return new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 0, 1, 1, 0,
            ArraySize: 6, Dimension: ShaderPreviewTextureDimension.Cube);
    }

    internal static ShaderPreviewTexture CreateProbeVolume(NumericsVector3 ambient)
    {
        float[] coefficients = [0, 0, 0, ambient.X, 0, 0, 0, ambient.Y, 0, 0, 0, ambient.Z, 1, 1, 1, 1];
        return new ShaderPreviewTexture(4, 1, 1, PreviewTextureFormat.Rgba32Float, 16, false,
            MemoryMarshal.AsBytes(coefficients.AsSpan()).ToArray(), 1, 1, 1, 0, VolumeDepth: 1,
            Dimension: ShaderPreviewTextureDimension.Texture3D);
    }

    internal static bool ContainsIgnoreCase(string text, string value) =>
        text.Contains(value, StringComparison.OrdinalIgnoreCase);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

/// <summary>
/// Declarative JSON-serializable profile describing a custom render pipeline's
/// pass priority, global uniform defaults/aliases, and default texture hints.
/// </summary>
public sealed class SrpPipelineProfile
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Name { get; init; } = "CustomSRP";
    public string? RenderPipelineTag { get; init; }
    public List<string> ShaderNamePrefixes { get; init; } = [];
    public List<string> PreferredLightModes { get; init; } =
    [
        "Forward",
        "ForwardOnly",
        "UniversalForward",
        "ForwardBase",
        "SRPDefaultUnlit",
        "Always",
        "GBuffer"
    ];
    public List<string> IgnoredLightModes { get; init; } =
    [
        "ShadowCaster",
        "DepthOnly",
        "DepthNormals",
        "DepthForwardOnly",
        "Meta",
        "MotionVectors",
        "SceneSelectionPass",
        "ScenePickingPass",
        "Picking",
        "FullScreenDebug"
    ];
    public List<string> DefaultKeywords { get; init; } = [];
    public Dictionary<string, float[]> VectorUniformDefaults { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> VectorUniformAliases { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> MatrixUniformAliases { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> TextureHints { get; init; } = new(StringComparer.Ordinal);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static SrpPipelineProfile FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<SrpPipelineProfile>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize SrpPipelineProfile JSON.");
    }
}

/// <summary>
/// Applies the configured pass and resource conventions of a custom scriptable render pipeline.
/// </summary>
internal sealed class CustomSrpFallbackProvider : IRenderPipelineProvider
{
    private readonly SrpPipelineProfile _profile;
    private readonly bool _isCatchAll;

    internal static CustomSrpFallbackProvider Default { get; } = new(new SrpPipelineProfile(), priority: 1000, isCatchAll: true);

    internal CustomSrpFallbackProvider(SrpPipelineProfile profile, int priority = 500, bool isCatchAll = false)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        Priority = priority;
        _isCatchAll = isCatchAll;
    }

    public RenderPipelineKind Kind => RenderPipelineKind.CustomSrp;
    public string DisplayName => _profile.Name;
    public int Priority { get; }
    public bool AllowRelaxedKeywordMatching => true;
    public bool AllowSoftUniformFallbacks => true;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader)
    {
        if (RenderPipelineDetector.Detect(subShader, reader.Name) == RenderPipelineKind.Hdrp) return false;
        if (!_isCatchAll)
        {
            bool tagMatch = !string.IsNullOrWhiteSpace(_profile.RenderPipelineTag) &&
                subShader.Tags.TryGetValue("RenderPipeline", out string? tag) &&
                tag.Equals(_profile.RenderPipelineTag, StringComparison.OrdinalIgnoreCase);
            bool prefixMatch = _profile.ShaderNamePrefixes.Any(prefix =>
                !string.IsNullOrWhiteSpace(prefix) &&
                reader.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return tagMatch || prefixMatch;
        }
        return true;
    }

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter) =>
        reader.SubShaders.FirstOrDefault(sub =>
            CanHandle(reader, sub) &&
            sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasGraphicsProgram));

    public bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount)
    {
        if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
        {
            return false;
        }

        if (_profile.IgnoredLightModes.Any(mode => pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Select the highest-priority preferred LightMode that exists among executable passes.
        foreach (string preferred in _profile.PreferredLightModes)
        {
            if (allPasses.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram &&
                p.LightMode.Equals(preferred, StringComparison.OrdinalIgnoreCase)))
            {
                return pass.LightMode.Equals(preferred, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Fallback: accept the first non-ignored executable pass.
        var firstExecutable = allPasses.FirstOrDefault(p =>
            p.Type == PassType.Normal && p.HasGraphicsProgram &&
            !_profile.IgnoredLightModes.Any(mode => p.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase)));
        return ReferenceEquals(pass, firstExecutable);
    }

    public void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values)
    {
        foreach (var (name, raw) in _profile.VectorUniformDefaults)
        {
            values.TryAdd(name, ToVector4(raw));
        }
        values.TryAdd("_BaseColor", NumericsVector4.One);
        values.TryAdd("_Color", NumericsVector4.One);
        values.TryAdd("_ExposureMultiplier", NumericsVector4.One);
        values.TryAdd("_RTHandleScale", NumericsVector4.One);
    }

    public void ConfigureKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        HashSet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots)
    {
        foreach (string kw in _profile.DefaultKeywords)
        {
            enabledKeywords.Add(kw);
        }
    }

    public ShaderPreviewTexture? TryProvideDefaultTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear,
        bool reversedZ)
    {
        if (_profile.TextureHints.TryGetValue(name, out string? customHint))
        {
            return SoftUniformDefaults.CreateDefaultTexture(name, dimension, ambientLinear, reversedZ, customHint);
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D &&
            name is "_ExposureTexture" or "_PrevExposureTexture")
        {
            return SoftUniformDefaults.CreateExposureTexture();
        }

        if (UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(name, dimension, ambientLinear, reversedZ) is { } urpDefault)
        {
            return urpDefault;
        }

        return SoftUniformDefaults.CreateDefaultTexture(name, dimension, ambientLinear, reversedZ);
    }

    public IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights,
        int renderSize) =>
        UrpRenderPipelineProvider.Instance.CreateStructuredBuffers(lights, renderSize);

    public bool TryResolveMatrix(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsMatrix4x4 value)
    {
        string targetName = _profile.MatrixUniformAliases.TryGetValue(name, out string? alias) ? alias : name;

        if (arraySize == 1)
        {
            // Custom SRP camera matrices use the absolute world-space view.
            switch (targetName)
            {
                case "_ViewMatrix":
                case "_CameraViewMatrix":
                    value = ctx.View;
                    return true;
                case "_InvViewMatrix":
                case "_CameraInvViewMatrix":
                    value = PipelineUniformContext.SafeInverse(ctx.View);
                    return true;
                case "_ProjMatrix":
                case "_CameraProjMatrix":
                    value = ctx.Projection;
                    return true;
                case "_InvProjMatrix":
                case "_CameraInvProjMatrix":
                    value = PipelineUniformContext.SafeInverse(ctx.Projection);
                    return true;
                case "_ViewProjMatrix":
                case "_NonJitteredViewProjMatrix":
                case "_PrevViewProjMatrix":
                    value = (ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad
                        ? NumericsMatrix4x4.Identity
                        : ctx.View * ctx.Projection;
                    return true;
                case "_InvViewProjMatrix":
                case "_PrevInvViewProjMatrix":
                    value = (ctx.Draw.Geometry ?? ctx.Scene.Geometry) == ShaderPreviewGeometry.ScreenQuad
                        ? NumericsMatrix4x4.Identity
                        : PipelineUniformContext.SafeInverse(ctx.View * ctx.Projection);
                    return true;
            }
        }

        if (UrpRenderPipelineProvider.Instance.TryResolveMatrix(targetName, arraySize, element, ctx, out value))
        {
            return true;
        }

        value = SoftUniformDefaults.ResolveMatrix(targetName, ctx);
        return true;
    }

    public bool TryResolveVector(
        string name,
        int arraySize,
        int element,
        in PipelineUniformContext ctx,
        out NumericsVector4 value)
    {
        if (arraySize == 1 && _profile.VectorUniformDefaults.TryGetValue(name, out float[]? profileDefault))
        {
            value = ToVector4(profileDefault);
            return true;
        }

        string targetName = _profile.VectorUniformAliases.TryGetValue(name, out string? alias) ? alias : name;

        if (arraySize == 1)
        {
            switch (targetName)
            {
                // HDRP camera-relative & global exposure/RT defaults
                case "_WorldSpaceCameraPos_Internal":
                    value = new NumericsVector4(ctx.Eye, 1);
                    return true;
                case "_ExposureMultiplier":
                case "_RTHandleScale":
                case "_RTHandleScaleHistory":
                case "_ColorPyramidUvScaleAndLimitPrevFrame":
                    value = NumericsVector4.One;
                    return true;
                case "_GlobalMipBias":
                    value = NumericsVector4.Zero;
                    return true;
                case "_DirectionalLightCount":
                    value = new NumericsVector4(ctx.Scene.Lights.Count, 0, 0, 0);
                    return true;
                case "_PunctualLightCount":
                case "_AreaLightCount":
                case "_EnvLightCount":
                    value = NumericsVector4.Zero;
                    return true;
            }
        }

        if (UrpRenderPipelineProvider.Instance.TryResolveVector(targetName, arraySize, element, ctx, out value))
        {
            return true;
        }

        value = SoftUniformDefaults.ResolveVector(targetName, ctx);
        return true;
    }

    public IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        IReadOnlyList<ShaderPreviewOperation> operations,
        IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values,
        Dictionary<string, ShaderPreviewTexture> textures,
        int renderSize) => operations;

    private static NumericsVector4 ToVector4(float[] values)
    {
        float x = values.Length > 0 ? values[0] : 0f;
        float y = values.Length > 1 ? values[1] : 0f;
        float z = values.Length > 2 ? values[2] : 0f;
        float w = values.Length > 3 ? values[3] : 0f;
        return new NumericsVector4(x, y, z, w);
    }
}

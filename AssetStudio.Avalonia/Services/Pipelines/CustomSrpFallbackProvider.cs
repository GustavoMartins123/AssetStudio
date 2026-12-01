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
/// Declarative JSON-serializable profile describing a Custom SRP or HDRP render pipeline's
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

    public static SrpPipelineProfile CreateHdrpDefault() => new()
    {
        Name = "HDRP (Best-Effort)",
        RenderPipelineTag = "HDRenderPipeline",
        ShaderNamePrefixes = ["HDRP/", "High Definition Render Pipeline/"],
        PreferredLightModes = ["Forward", "ForwardOnly", "SRPDefaultUnlit", "TransparentBackface", "Always", "GBuffer"],
        IgnoredLightModes = ["ShadowCaster", "DepthOnly", "DepthForwardOnly", "Meta", "MotionVectors", "SceneSelectionPass", "ScenePickingPass", "FullScreenDebug"],
        VectorUniformDefaults = new Dictionary<string, float[]>(StringComparer.Ordinal)
        {
            ["_ExposureMultiplier"] = [1f, 1f, 1f, 1f],
            ["_RTHandleScale"] = [1f, 1f, 1f, 1f],
            ["_RTHandleScaleHistory"] = [1f, 1f, 1f, 1f],
            ["_ColorPyramidUvScaleAndLimitPrevFrame"] = [1f, 1f, 1f, 1f],
            ["_GlobalMipBias"] = [0f, 0f, 0f, 0f],
            ["_DirectionalLightCount"] = [1f, 0f, 0f, 0f]
        },
        TextureHints = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["_ExposureTexture"] = "exposure",
            ["_PrevExposureTexture"] = "exposure",
            ["_CameraDepthTexture"] = "depth",
            ["_ColorPyramidTexture"] = "opaque",
            ["_NormalBufferTexture"] = "worldnormal",
            ["_AmbientOcclusionTexture"] = "white"
        }
    };
}

/// <summary>
/// Reflection-driven best-effort render pipeline provider for Custom SRPs and early HDRP shaders.
/// Evaluates declarative <see cref="SrpPipelineProfile"/> rules, supplies camera-relative HDRP
/// safety defaults (such as <c>_ExposureTexture = (1, 1)</c>), and gracefully resolves unknown
/// uniforms and textures via <see cref="SoftUniformDefaults"/> so preview never crashes.
/// </summary>
internal sealed class CustomSrpFallbackProvider : IRenderPipelineProvider
{
    private readonly SrpPipelineProfile _profile;
    private readonly SrpPipelineProfile _hdrpProfile = SrpPipelineProfile.CreateHdrpDefault();
    private readonly bool _isCatchAll;

    internal static CustomSrpFallbackProvider Default { get; } = new(new SrpPipelineProfile(), priority: 1000, isCatchAll: true);

    internal CustomSrpFallbackProvider(SrpPipelineProfile profile, int priority = 500, bool isCatchAll = false)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        Priority = priority;
        _isCatchAll = isCatchAll;
    }

    public RenderPipelineKind Kind =>
        string.Equals(_profile.RenderPipelineTag, "HDRenderPipeline", StringComparison.OrdinalIgnoreCase)
            ? RenderPipelineKind.Hdrp
            : RenderPipelineKind.CustomSrp;

    public string DisplayName => _profile.Name;
    public int Priority { get; }
    public bool AllowRelaxedKeywordMatching => true;
    public bool AllowSoftUniformFallbacks => true;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader)
    {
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
            sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasDirect3D11));

    public bool IsColorPass(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses,
        BuiltInLightingPass lightingPass,
        int lightCount)
    {
        if (pass.Type != PassType.Normal || !pass.HasDirect3D11)
        {
            return false;
        }

        var activeProfile = GetEffectiveProfile(reader, allPasses);
        if (activeProfile.IgnoredLightModes.Any(mode => pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Select the highest-priority preferred LightMode that exists among executable passes.
        foreach (string preferred in activeProfile.PreferredLightModes)
        {
            if (allPasses.Any(p => p.Type == PassType.Normal && p.HasDirect3D11 &&
                p.LightMode.Equals(preferred, StringComparison.OrdinalIgnoreCase)))
            {
                return pass.LightMode.Equals(preferred, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Fallback: accept the first non-ignored executable pass.
        var firstExecutable = allPasses.FirstOrDefault(p =>
            p.Type == PassType.Normal && p.HasDirect3D11 &&
            !activeProfile.IgnoredLightModes.Any(mode => p.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase)));
        return ReferenceEquals(pass, firstExecutable);
    }

    public void ConfigureInitialValues(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        Material? material,
        Dictionary<string, NumericsVector4> values)
    {
        var activeProfile = SelectProfileForSubShader(reader, subShader);
        foreach (var (name, raw) in activeProfile.VectorUniformDefaults)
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
        var activeProfile = SelectProfileForSubShader(reader, subShader);
        foreach (string kw in activeProfile.DefaultKeywords)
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

        if (_hdrpProfile.TextureHints.TryGetValue(name, out string? hdrpHint))
        {
            return SoftUniformDefaults.CreateDefaultTexture(name, dimension, ambientLinear, reversedZ, hdrpHint);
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
            // HDRP ShaderVariablesGlobal & common Custom SRP camera-relative matrix names.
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

    private SrpPipelineProfile SelectProfileForSubShader(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        _isCatchAll && RenderPipelineDetector.Detect(subShader, reader.Name) == RenderPipelineKind.Hdrp
            ? _hdrpProfile
            : _profile;

    private SrpPipelineProfile GetEffectiveProfile(ShaderPreviewReader reader, IReadOnlyList<ShaderPreviewPassDefinition> allPasses)
    {
        if (!_isCatchAll)
        {
            return _profile;
        }
        bool isHdrp = ShaderConversionClassifier.IsHdrpShader(reader.Name) ||
            allPasses.Any(p => p.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase) ||
                p.LightMode.Equals("DepthForwardOnly", StringComparison.OrdinalIgnoreCase));
        return isHdrp ? _hdrpProfile : _profile;
    }

    private static NumericsVector4 ToVector4(float[] values)
    {
        float x = values.Length > 0 ? values[0] : 0f;
        float y = values.Length > 1 ? values[1] : 0f;
        float z = values.Length > 2 ? values[2] : 0f;
        float w = values.Length > 3 ? values[3] : 0f;
        return new NumericsVector4(x, y, z, w);
    }
}

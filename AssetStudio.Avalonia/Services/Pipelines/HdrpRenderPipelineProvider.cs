using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Matrix = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal sealed class HdrpRenderPipelineProvider : IRenderPipelineProvider
{
    internal static HdrpRenderPipelineProvider Instance { get; } = new();

    public RenderPipelineKind Kind => RenderPipelineKind.Hdrp;
    public string DisplayName => "High Definition Render Pipeline";
    public int Priority => 0;
    public bool AllowRelaxedKeywordMatching => false;
    public bool AllowSoftUniformFallbacks => false;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        RenderPipelineDetector.Detect(subShader, reader.Name) == Kind;

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter)
    {
        var first = reader.SubShaders.FirstOrDefault(HasExecutablePass);
        return first != null && CanHandle(reader, first) ? first : null;
    }

    internal ShaderPreviewSubShader? SelectSceneSubShader(ShaderPreviewReader reader) =>
        reader.SubShaders.FirstOrDefault(sub => RenderPipelineDetector.Detect(sub, reader.Name) switch
        {
            RenderPipelineKind.Hdrp => HasExecutablePass(sub),
            RenderPipelineKind.BuiltIn => sub.Passes.Any(IsDefaultUnlit),
            _ => false
        });

    private static bool HasExecutablePass(ShaderPreviewSubShader sub) =>
        sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasDirect3D11);

    internal static ShaderPreviewPassDefinition SelectColorPass(string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes, IReadOnlyDictionary<string, NumericsVector4> values, int renderQueue)
    {
        bool opaque = values.TryGetValue("_SurfaceType", out var surface) ? surface.X == 0 : renderQueue <= 2500;
        if (opaque && passes.FirstOrDefault(pass => IsMode(pass, "GBuffer")) is { } gbuffer)
        {
            // HDRP 14 Lit material IDs 1 and 4 use the Standard and Specular Color GBuffer layout.
            if (values.TryGetValue("_MaterialID", out var id) && id.X is not (1 or 4))
                throw new NotSupportedException($"'{shaderName}' uses unsupported HDRP Lit material type {id.X}.");
            if (values.TryGetValue("_CoatMask", out var coat) && coat.X > 0)
                throw new NotSupportedException($"'{shaderName}' uses HDRP clear coat lighting.");
            return gbuffer;
        }
        return passes.FirstOrDefault(pass => IsMode(pass, "ForwardOnly"))
            ?? passes.FirstOrDefault(pass => IsMode(pass, "Forward"))
            ?? passes.FirstOrDefault(IsDefaultUnlit)
            ?? throw new NotSupportedException($"'{shaderName}' has no executable HDRP forward color pass.");
    }

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.Type == PassType.Normal && pass.HasDirect3D11 && pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsDefaultUnlit(ShaderPreviewPassDefinition pass) =>
        pass.Type == PassType.Normal && pass.HasDirect3D11 &&
        (!pass.HasLightModeTag || pass.LightMode.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase));

    public bool IsColorPass(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses, BuiltInLightingPass lightingPass, int lightCount) =>
        IsMode(pass, "GBuffer") || IsMode(pass, "Forward") || IsMode(pass, "ForwardOnly") || IsDefaultUnlit(pass);

    internal static LegacyShaderPreviewPass PrepareColorPass(ShaderPreviewReader reader, ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass, IReadOnlySet<string> materialKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        if (declared.Contains("PROBE_VOLUMES_OFF")) active.Add("PROBE_VOLUMES_OFF");
        // A stripped build can retain a single DBuffer layout even with decal sampling disabled.
        if (declared.Contains("DECALS_OFF")) active.Add("DECALS_OFF");
        else
        {
            bool threeTargets = declared.Contains("DECALS_3RT");
            bool fourTargets = declared.Contains("DECALS_4RT");
            if (threeTargets && fourTargets)
                throw new NotSupportedException($"HDRP pass '{pass.DisplayName}' requires the active DBuffer layout.");
            if (threeTargets || fourTargets)
                active.Add(threeTargets ? "DECALS_3RT" : "DECALS_4RT");
        }
        var result = reader.PreparePass(sub, pass, active, values);
        if (compatible != null && !compatible(result))
            throw new NotSupportedException($"HDRP pass '{pass.DisplayName}' requires unsupported GPU features.");
        return result;
    }

    public void ConfigureInitialValues(ShaderPreviewReader reader, ShaderPreviewSubShader subShader,
        Material? material, Dictionary<string, NumericsVector4> values)
    {
        values.TryAdd("_ProbeExposureScale", NumericsVector4.One);
        values.TryAdd("_ExposureMultiplier", NumericsVector4.One);
        values.TryAdd("_IndirectDiffuseLightingMultiplier", NumericsVector4.One);
    }

    public void ConfigureKeywords(ShaderPreviewReader reader, ShaderPreviewSubShader subShader, Material? material,
        HashSet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots) { }

    public ShaderPreviewTexture? TryProvideDefaultTexture(string name, ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear, bool reversedZ) => (name, dimension) switch
    {
        ("_ExposureTexture" or "_PrevExposureTexture", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateExposureTexture(),
        ("_PreIntegratedFGD_GGXDisneyDiffuse", ShaderPreviewTextureDimension.Texture2D) => HdrpDeferredLighting.PreintegratedFgd,
        ("unity_ProbeVolumeSH", ShaderPreviewTextureDimension.Texture3D) => SoftUniformDefaults.CreateSolid3D([0, 0, 0, 0]),
        ("_DBufferTexture0" or "_DBufferTexture2" or "_DBufferTexture3", ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([0, 0, 0, 255], 1),
        ("_DBufferTexture1", ShaderPreviewTextureDimension.Texture2DArray) => SoftUniformDefaults.CreateSolid2DArray([128, 128, 128, 255], 1),
        _ => null
    };

    public IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights, int renderSize) => ReadOnlyDictionary<string, ShaderPreviewStructuredBufferData>.Empty;

    public bool TryResolveMatrix(string name, int arraySize, int element, in PipelineUniformContext ctx, out Matrix value)
    {
        value = default;
        if (arraySize != 1) return false;
        // HDRP's vertex shader subtracts the absolute camera position from unity_ObjectToWorld itself.
        var view = HdrpDeferredLighting.RelativeView(ctx.View);
        switch (name)
        {
            case "_ViewMatrix": value = view; return true;
            case "_InvViewMatrix": return Matrix.Invert(view, out value);
            case "_ProjMatrix": value = ctx.Projection; return true;
            case "_InvProjMatrix": return Matrix.Invert(ctx.Projection, out value);
            case "_ViewProjMatrix":
            case "_NonJitteredViewProjMatrix": value = view * ctx.Projection; return true;
            case "_InvViewProjMatrix": return Matrix.Invert(view * ctx.Projection, out value);
            default: return false;
        }
    }

    public bool TryResolveVector(string name, int arraySize, int element, in PipelineUniformContext ctx, out NumericsVector4 value)
    {
        value = default;
        if (arraySize != 1) return false;
        switch (name)
        {
            // A standalone material is on the default layer. Scene draws overwrite this with their renderer mask.
            case "unity_RenderingLayer": value = new(BitConverter.UInt32BitsToSingle(1), 0, 0, 0); return true;
            case "_WorldSpaceCameraPos_Internal": value = new(ctx.Eye, 1); return true;
            case "_ViewForward": value = HdrpDeferredLighting.ViewForward(ctx.View, ctx.Projection); return true;
            case "unity_OrthoParams": value = PipelineUniformContext.OrthographicParameters(ctx.Projection); return true;
            case "_ScreenSize": value = new(ctx.Width, ctx.Height, 1f / ctx.Width, 1f / ctx.Height); return true;
            case "_RTHandleScale":
            case "_RTHandleScaleHistory": value = NumericsVector4.One; return true;
            case "_GlobalMipBiasPow2":
            case "_DeExposureMultiplier":
            case "_OffScreenDownsampleFactor": value = NumericsVector4.One; return true;
            case "_TimeParameters": value = new(ctx.Time, MathF.Sin(ctx.Time), MathF.Cos(ctx.Time), 0); return true;
            case "_IndirectDiffuseLightingLayers": value = new(255, 0, 0, 0); return true;
            case "_EnableRecursiveRayTracing":
            case "_IndirectDiffuseMode":
            case "_GlobalMipBias":
            case "_OffScreenRendering":
            case "_ReflectionsMode":
            case "_EnableLightLayers":
            case "_ReplaceDiffuseForIndirect":
            case "_EnableDecals": return true;
            default: return false;
        }
    }

    public IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader, IReadOnlyList<ShaderPreviewOperation> operations, IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values, Dictionary<string, ShaderPreviewTexture> textures, int renderSize) =>
        HdrpDeferredLighting.AddResolve(operations, lights[0], renderSize);
}
